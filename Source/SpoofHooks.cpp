// Pathwinder device fingerprint spoofing hooks.
// Pathwinder core responsibility is filesystem path redirection via the kernel Nt* API layer.
// These hooks are an enhancement feature: they intercept identity-related Windows API calls and
// return spoofed values loaded from [VirtualDevice] in Pathwinder.ini. Every field is applied to
// every managed program, and each interception is logged so the caller can verify what a target
// application actually reads.

// winsock2.h must precede windows.h so that the older winsock.h is not pulled in.
#define NOMINMAX
#include <winsock2.h>

#include <Windows.h>

#include <ws2tcpip.h>

#include <iphlpapi.h>

#include "Hooks.h"

#include <cstring>
#include <cwchar>
#include <string>

#include <Infra/Core/Message.h>

namespace Pathwinder
{
  namespace Hooks
  {
    // -------------------- VirtualDevice global state --------------------

    // Non-owning pointer to the settings struct. Set during Initialize() before hooks are
    // installed. nullptr means "virtual device spoofing is not enabled".
    static const VirtualDeviceSettings* g_virtualDevice = nullptr;

    // Diagnostic logging quotas. An application can poll these APIs in a tight loop, so verbose
    // diagnostics are capped instead of being allowed to flood the log file.
    static constexpr unsigned int kMaxDiagnosticHitsPerApi = 20;

    static unsigned int g_computerNameHits = 0;
    static unsigned int g_adapterHits = 0;
    static unsigned int g_deviceIoControlHits = 0;

    void SetVirtualDevice(const VirtualDeviceSettings* settings)
    {
      g_virtualDevice = settings;
    }

    const VirtualDeviceSettings* GetVirtualDevice()
    {
      return g_virtualDevice;
    }

    static bool TakeDiagnosticQuota(unsigned int& counter)
    {
      if (counter >= kMaxDiagnosticHitsPerApi) return false;

      ++counter;
      return true;
    }

    // -------------------- Helpers --------------------

    // Writes a null-terminated UTF-16 string into the caller's output buffer, honoring the
    // caller's buffer size. Sets lpType=REG_SZ and lpcbData to the required size.
    // Returns ERROR_SUCCESS on fit / ERROR_INSUFFICIENT_BUFFER when caller's buffer is too small.
    static LONG WriteSpoofedString(
        const std::wstring& spoofed,
        LPDWORD lpType,
        LPBYTE lpData,
        LPDWORD lpcbData)
    {
      const DWORD spoofedSize = static_cast<DWORD>((spoofed.size() + 1) * sizeof(wchar_t));

      if (lpType != nullptr)
      {
        *lpType = REG_SZ;
      }

      if (lpcbData != nullptr)
      {
        const DWORD callerSize = *lpcbData;

        if (callerSize < spoofedSize)
        {
          *lpcbData = spoofedSize;
          return ERROR_INSUFFICIENT_BUFFER;
        }

        *lpcbData = spoofedSize;
      }

      if (lpData != nullptr)
      {
        std::memcpy(lpData, spoofed.c_str(), spoofedSize);
      }

      return ERROR_SUCCESS;
    }

    /// Resolves the spoofed value that should answer a registry read of the given value name.
    /// @return Pointer to the spoofed string, or `nullptr` when the value has no spoofed
    /// counterpart or spoofing is disabled.
    static const std::wstring* ResolveRegistryValueSpoof(const wchar_t* const valueName)
    {
      if (nullptr == g_virtualDevice || nullptr == valueName) return nullptr;

      if (0 == _wcsicmp(valueName, L"MachineGuid") && g_virtualDevice->HasMachineGuid())
      {
        return &g_virtualDevice->MachineGuid;
      }

      // ComputerHardwareId is documented as a GUID, so answer it with the spoofed machine GUID
      // rather than the computer name in order to keep the value format valid.
      if (0 == _wcsicmp(valueName, L"ComputerHardwareId") && g_virtualDevice->HasMachineGuid())
      {
        return &g_virtualDevice->MachineGuid;
      }

      return nullptr;
    }

    /// Same as ResolveRegistryValueSpoof, but for the counted UNICODE_STRING used by Nt* APIs.
    static const std::wstring* ResolveRegistryValueSpoof(const UNICODE_STRING* const valueName)
    {
      if (nullptr == g_virtualDevice || nullptr == valueName) return nullptr;
      if (nullptr == valueName->Buffer || 0 == valueName->Length) return nullptr;

      static constexpr wchar_t kMachineGuidName[] = L"MachineGuid";
      static constexpr wchar_t kComputerHardwareIdName[] = L"ComputerHardwareId";

      const size_t lengthInCharacters = valueName->Length / sizeof(wchar_t);

      if ((lengthInCharacters == wcslen(kMachineGuidName)) &&
          (0 == _wcsnicmp(valueName->Buffer, kMachineGuidName, lengthInCharacters)))
      {
        return g_virtualDevice->HasMachineGuid() ? &g_virtualDevice->MachineGuid : nullptr;
      }

      if ((lengthInCharacters == wcslen(kComputerHardwareIdName)) &&
          (0 == _wcsnicmp(valueName->Buffer, kComputerHardwareIdName, lengthInCharacters)))
      {
        return g_virtualDevice->HasMachineGuid() ? &g_virtualDevice->MachineGuid : nullptr;
      }

      return nullptr;
    }

    /// Parses a MAC address such as "BE:6E:6E:0E:22:28" or "BE-6E-6E-0E-22-28" into raw octets.
    /// @return `true` on success, with octetCount set to the number of parsed octets.
    static bool ParseMacAddress(
        const std::wstring& text,
        BYTE (&octets)[8],
        ULONG& octetCount)
    {
      unsigned int currentValue = 0;
      unsigned int nibbleCount = 0;
      ULONG count = 0;

      for (const wchar_t character : text)
      {
        if ((character == L':') || (character == L'-') || (character == L'.'))
        {
          if (0 == nibbleCount) continue;
          if (nibbleCount != 2 || count >= _countof(octets)) return false;

          octets[count++] = static_cast<BYTE>(currentValue);
          currentValue = 0;
          nibbleCount = 0;
          continue;
        }

        unsigned int digit = 0;

        if (character >= L'0' && character <= L'9')
        {
          digit = static_cast<unsigned int>(character - L'0');
        }
        else if (character >= L'a' && character <= L'f')
        {
          digit = static_cast<unsigned int>(character - L'a') + 10;
        }
        else if (character >= L'A' && character <= L'F')
        {
          digit = static_cast<unsigned int>(character - L'A') + 10;
        }
        else
        {
          return false;
        }

        currentValue = (currentValue << 4) | digit;
        if (++nibbleCount > 2) return false;
      }

      if (nibbleCount == 2)
      {
        if (count >= _countof(octets)) return false;
        octets[count++] = static_cast<BYTE>(currentValue);
      }
      else if (nibbleCount != 0)
      {
        return false;
      }

      if (0 == count) return false;

      octetCount = count;
      return true;
    }

    /// Writes a spoofed computer name into a caller-supplied buffer using the same output contract
    /// as GetComputerNameW/GetComputerNameExW.
    static BOOL WriteComputerName(
        const std::wstring& name,
        LPWSTR const buffer,
        LPDWORD const size)
    {
      if (nullptr == size)
      {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
      }

      const DWORD requiredSize = static_cast<DWORD>(name.size()) + 1;

      if (nullptr == buffer || *size < requiredSize)
      {
        *size = requiredSize;
        SetLastError(ERROR_BUFFER_OVERFLOW);
        return FALSE;
      }

      std::memcpy(buffer, name.c_str(), requiredSize * sizeof(wchar_t));
      *size = requiredSize - 1;
      return TRUE;
    }

  } // namespace Hooks
} // namespace Pathwinder

// -------------------- RegQueryValueExW hook --------------------
// Hook definitions live outside the namespace block with a full qualifier, matching the style used
// by Hooks.cpp and ExtHooks.cpp.

LONG WINAPI Pathwinder::Hooks::DynamicHook_RegQueryValueExW::Hook(
    HKEY hKey,
    LPCWSTR lpValueName,
    DWORD Reserved,
    LPDWORD lpType,
    LPBYTE lpData,
    LPDWORD lpcbData)
{
  using namespace Pathwinder::Hooks;

  const std::wstring* const spoofed = ResolveRegistryValueSpoof(lpValueName);

  if (nullptr != spoofed)
  {
    Infra::Message::OutputFormatted(
        Infra::Message::ESeverity::Info,
        L"[VirtualDevice] RegQueryValueExW 命中 %s -> 返回 %s",
        lpValueName,
        spoofed->c_str());

    return WriteSpoofedString(*spoofed, lpType, lpData, lpcbData);
  }

  return Original(hKey, lpValueName, Reserved, lpType, lpData, lpcbData);
}

// -------------------- RegGetValueW hook --------------------

LONG WINAPI Pathwinder::Hooks::DynamicHook_RegGetValueW::Hook(
    HKEY hkey,
    LPCWSTR lpSubKey,
    LPCWSTR lpValue,
    DWORD dwFlags,
    LPDWORD pdwType,
    PVOID pvData,
    LPDWORD pcbData)
{
  using namespace Pathwinder::Hooks;

  const std::wstring* const spoofed = ResolveRegistryValueSpoof(lpValue);

  if (nullptr != spoofed)
  {
    const DWORD requiredSize = static_cast<DWORD>((spoofed->size() + 1) * sizeof(wchar_t));

    Infra::Message::OutputFormatted(
        Infra::Message::ESeverity::Info,
        L"[VirtualDevice] RegGetValueW 命中 %s -> 返回 %s",
        lpValue,
        spoofed->c_str());

    if (nullptr != pdwType) *pdwType = REG_SZ;

    if (nullptr == pvData)
    {
      if (nullptr != pcbData) *pcbData = requiredSize;
      return ERROR_SUCCESS;
    }

    if (nullptr == pcbData) return ERROR_INVALID_PARAMETER;

    if (*pcbData < requiredSize)
    {
      *pcbData = requiredSize;
      return ERROR_MORE_DATA;
    }

    std::memcpy(pvData, spoofed->c_str(), requiredSize);
    *pcbData = requiredSize;
    return ERROR_SUCCESS;
  }

  return Original(hkey, lpSubKey, lpValue, dwFlags, pdwType, pvData, pcbData);
}

// -------------------- NtQueryValueKey hook --------------------
// KeyValuePartialInformation is the only information class rewritten here; every other class falls
// through to the original implementation.

NTSTATUS Pathwinder::Hooks::DynamicHook_NtQueryValueKey::Hook(
    HANDLE KeyHandle,
    PUNICODE_STRING ValueName,
    ULONG KeyValueInformationClass,
    PVOID KeyValueInformation,
    ULONG Length,
    PULONG ResultLength)
{
  using namespace Pathwinder::Hooks;

  // KEY_VALUE_INFORMATION_CLASS value for KeyValuePartialInformation.
  static constexpr ULONG kKeyValuePartialInformationClass = 2;

  const std::wstring* const spoofed = ResolveRegistryValueSpoof(ValueName);

  if ((nullptr != spoofed) && (KeyValueInformationClass == kKeyValuePartialInformationClass))
  {
    // KEY_VALUE_PARTIAL_INFORMATION: TitleIndex, Type, DataLength, then the data bytes.
    static constexpr ULONG kDataOffset = 3 * sizeof(ULONG);

    const ULONG dataSize = static_cast<ULONG>((spoofed->size() + 1) * sizeof(wchar_t));
    const ULONG requiredLength = kDataOffset + dataSize;

    if (nullptr != ResultLength) *ResultLength = requiredLength;

    if ((nullptr == KeyValueInformation) || (Length < requiredLength))
    {
      return Pathwinder::NtStatus::kBufferTooSmall;
    }

    auto* const base = static_cast<BYTE*>(KeyValueInformation);

    *reinterpret_cast<ULONG*>(base + 0) = 0;          // TitleIndex
    *reinterpret_cast<ULONG*>(base + sizeof(ULONG)) = REG_SZ;  // Type
    *reinterpret_cast<ULONG*>(base + (2 * sizeof(ULONG))) = dataSize;  // DataLength
    std::memcpy(base + kDataOffset, spoofed->c_str(), dataSize);

    return Pathwinder::NtStatus::kSuccess;
  }

  return Original(
      KeyHandle,
      ValueName,
      KeyValueInformationClass,
      KeyValueInformation,
      Length,
      ResultLength);
}

// -------------------- GetComputerNameW hook --------------------

BOOL WINAPI Pathwinder::Hooks::DynamicHook_GetComputerNameW::Hook(
    LPWSTR lpBuffer,
    LPDWORD nSize)
{
  using namespace Pathwinder::Hooks;

  if ((nullptr != g_virtualDevice) && g_virtualDevice->HasComputerName())
  {
    const BOOL written = WriteComputerName(g_virtualDevice->ComputerName, lpBuffer, nSize);

    if ((TRUE == written) && TakeDiagnosticQuota(g_computerNameHits))
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"[VirtualDevice] GetComputerNameW 命中 -> 返回 %s",
          g_virtualDevice->ComputerName.c_str());
    }

    return written;
  }

  return Original(lpBuffer, nSize);
}

// -------------------- GetComputerNameExW hook --------------------
// Only host name formats are spoofed; domain formats are left to the original implementation.

BOOL WINAPI Pathwinder::Hooks::DynamicHook_GetComputerNameExW::Hook(
    COMPUTER_NAME_FORMAT NameType,
    LPWSTR lpBuffer,
    LPDWORD nSize)
{
  using namespace Pathwinder::Hooks;

  // Domain 类型（独立字段）
  const bool isDomainFormat =
      (NameType == ComputerNameDnsDomain) ||
      (NameType == ComputerNamePhysicalDnsDomain);

  if (isDomainFormat && (nullptr != g_virtualDevice) && g_virtualDevice->HasDomain())
  {
    const BOOL written = WriteComputerName(g_virtualDevice->Domain, lpBuffer, nSize);
    if ((TRUE == written) && TakeDiagnosticQuota(g_computerNameHits))
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"[VirtualDevice] GetComputerNameExW(Domain) 命中 -> 返回 %s",
          g_virtualDevice->Domain.c_str());
    }
    return written;
  }

  // HostName 类型（全部用同一 ComputerName 字段伪造，包括 FQDN）
  const bool isHostNameFormat =
      (NameType == ComputerNameNetBIOS) || (NameType == ComputerNameDnsHostname) ||
      (NameType == ComputerNamePhysicalNetBIOS) ||
      (NameType == ComputerNamePhysicalDnsHostname) ||
      (NameType == ComputerNameDnsFullyQualified) ||
      (NameType == ComputerNamePhysicalDnsFullyQualified);

  if (isHostNameFormat && (nullptr != g_virtualDevice) && g_virtualDevice->HasComputerName())
  {
    const BOOL written = WriteComputerName(g_virtualDevice->ComputerName, lpBuffer, nSize);

    if ((TRUE == written) && TakeDiagnosticQuota(g_computerNameHits))
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"[VirtualDevice] GetComputerNameExW 命中 -> 返回 %s",
          g_virtualDevice->ComputerName.c_str());
    }

    return written;
  }

  return Original(NameType, lpBuffer, nSize);
}

// -------------------- GetAdaptersInfo hook --------------------

ULONG WINAPI Pathwinder::Hooks::DynamicHook_GetAdaptersInfo::Hook(
    PVOID AdapterInfo,
    PULONG SizePointer)
{
  using namespace Pathwinder::Hooks;

  const ULONG result = Original(AdapterInfo, SizePointer);

  if ((ERROR_SUCCESS == result) && (nullptr != AdapterInfo) && (nullptr != g_virtualDevice) &&
      g_virtualDevice->HasMacAddress())
  {
    BYTE octets[8] = {};
    ULONG octetCount = 0;

    if (ParseMacAddress(g_virtualDevice->MacAddress, octets, octetCount))
    {
      for (PIP_ADAPTER_INFO adapter = static_cast<PIP_ADAPTER_INFO>(AdapterInfo);
           nullptr != adapter;
           adapter = adapter->Next)
      {
        if (0 == adapter->AddressLength) continue;

        std::memcpy(adapter->Address, octets, octetCount);
        adapter->AddressLength = octetCount;
      }

      if (TakeDiagnosticQuota(g_adapterHits))
      {
        Infra::Message::OutputFormatted(
            Infra::Message::ESeverity::Info,
            L"[VirtualDevice] GetAdaptersInfo 命中 -> 返回 %s",
            g_virtualDevice->MacAddress.c_str());
      }
    }
  }

  return result;
}

// -------------------- GetAdaptersAddresses hook --------------------

ULONG WINAPI Pathwinder::Hooks::DynamicHook_GetAdaptersAddresses::Hook(
    ULONG Family,
    ULONG Flags,
    PVOID Reserved,
    PVOID AdapterAddresses,
    PULONG SizePointer)
{
  using namespace Pathwinder::Hooks;

  const ULONG result = Original(Family, Flags, Reserved, AdapterAddresses, SizePointer);

  if ((ERROR_SUCCESS == result) && (nullptr != AdapterAddresses) &&
      (nullptr != g_virtualDevice) && g_virtualDevice->HasMacAddress())
  {
    BYTE octets[8] = {};
    ULONG octetCount = 0;

    if (ParseMacAddress(g_virtualDevice->MacAddress, octets, octetCount))
    {
      for (PIP_ADAPTER_ADDRESSES adapter = static_cast<PIP_ADAPTER_ADDRESSES>(AdapterAddresses);
           nullptr != adapter;
           adapter = adapter->Next)
      {
        if (0 == adapter->PhysicalAddressLength) continue;

        const ULONG copyLength =
            (octetCount < MAX_ADAPTER_ADDRESS_LENGTH) ? octetCount : MAX_ADAPTER_ADDRESS_LENGTH;

        std::memcpy(adapter->PhysicalAddress, octets, copyLength);
        adapter->PhysicalAddressLength = copyLength;
      }

      if (TakeDiagnosticQuota(g_adapterHits))
      {
        Infra::Message::OutputFormatted(
            Infra::Message::ESeverity::Info,
            L"[VirtualDevice] GetAdaptersAddresses 命中 -> 返回 %s",
            g_virtualDevice->MacAddress.c_str());
      }
    }
  }

  return result;
}

// -------------------- DeviceIoControl hook --------------------
// Only storage descriptor queries are inspected; every other control code is untouched.

BOOL WINAPI Pathwinder::Hooks::DynamicHook_DeviceIoControl::Hook(
    HANDLE hDevice,
    DWORD dwIoControlCode,
    LPVOID lpInBuffer,
    DWORD nInBufferSize,
    LPVOID lpOutBuffer,
    DWORD nOutBufferSize,
    LPDWORD lpBytesReturned,
    LPOVERLAPPED lpOverlapped)
{
  using namespace Pathwinder::Hooks;

  const BOOL result = Original(
      hDevice,
      dwIoControlCode,
      lpInBuffer,
      nInBufferSize,
      lpOutBuffer,
      nOutBufferSize,
      lpBytesReturned,
      lpOverlapped);

  if ((TRUE != result) || (nullptr == g_virtualDevice) || !g_virtualDevice->HasDiskSerial())
  {
    return result;
  }

  if ((dwIoControlCode != IOCTL_STORAGE_QUERY_PROPERTY) || (nullptr == lpInBuffer) ||
      (nInBufferSize < sizeof(STORAGE_PROPERTY_QUERY)) || (nullptr == lpOutBuffer) ||
      (nOutBufferSize < sizeof(STORAGE_DEVICE_DESCRIPTOR)))
  {
    return result;
  }

  const auto* const query = static_cast<const STORAGE_PROPERTY_QUERY*>(lpInBuffer);

  if (query->PropertyId != StorageDeviceProperty) return result;

  auto* const descriptor = static_cast<STORAGE_DEVICE_DESCRIPTOR*>(lpOutBuffer);

  if ((0 == descriptor->SerialNumberOffset) ||
      (descriptor->SerialNumberOffset >= nOutBufferSize))
  {
    return result;
  }

  auto* const serialNumber =
      reinterpret_cast<char*>(lpOutBuffer) + descriptor->SerialNumberOffset;
  const size_t availableSize = nOutBufferSize - descriptor->SerialNumberOffset;

  char narrowSerial[128] = {};
  const int narrowLength = WideCharToMultiByte(
      CP_ACP,
      0,
      g_virtualDevice->DiskSerial.c_str(),
      -1,
      narrowSerial,
      static_cast<int>(sizeof(narrowSerial) - 1),
      nullptr,
      nullptr);

  if (narrowLength <= 1) return result;

  const size_t copyLength =
      (static_cast<size_t>(narrowLength - 1) < (availableSize - 1))
          ? static_cast<size_t>(narrowLength - 1)
          : (availableSize - 1);

  std::memcpy(serialNumber, narrowSerial, copyLength);
  serialNumber[copyLength] = '\0';

  if (TakeDiagnosticQuota(g_deviceIoControlHits))
  {
    Infra::Message::OutputFormatted(
        Infra::Message::ESeverity::Info,
        L"[VirtualDevice] DeviceIoControl 磁盘序列号命中 -> 返回 %s",
        g_virtualDevice->DiskSerial.c_str());
  }

  return result;
}
