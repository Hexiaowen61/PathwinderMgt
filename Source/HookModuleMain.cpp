/***************************************************************************************************
 * Pathwinder
 *   Path redirection for files, directories, and registry entries.
 ***************************************************************************************************
 * Authored by Samuel Grossman
 * Copyright (c) 2022-2025
 ***********************************************************************************************//**
 * @file HookModuleMain.cpp
 *   Entry point when injecting Pathwinder as a hook module.
 **************************************************************************************************/

#include <cwchar>

#include <Hookshot/Hookshot.h>
#include <Infra/Core/Message.h>
#include <Infra/Core/ProcessInfo.h>

#include "ApiWindows.h"
#include "ExtHooks.h"
#include "Globals.h"
#include "Hooks.h"
#include "Strings.h"

/// Convenience wrapper for instantiating a hook record structure for a protected hook the given
/// named Windows API function.
#define PROTECTED_HOOK_RECORD(windowsApiFunctionName)                                              \
  {.protectedHookSetFunc =                                                                         \
       ::Pathwinder::Hooks::ProtectedDependency::##windowsApiFunctionName::SetHook,                \
   .hookProxy = HOOKSHOT_DYNAMIC_HOOK_PROXY(windowsApiFunctionName)}

/// Convenience wrapper for instantiating a hook record structure for an unprotected hook given the
/// named Windows API function.
#define UNPROTECTED_HOOK_RECORD(windowsApiFunctionName)                                            \
  {.unprotectedHookOriginalAddress =                                                               \
       GetInternalWindowsApiFunctionAddress(#windowsApiFunctionName),                              \
   .hookProxy = HOOKSHOT_DYNAMIC_HOOK_PROXY(windowsApiFunctionName)}

/// Convenience wrapper for instantiating a hook record structure for an unprotected hook using a
/// static address that the linker resolves.
#define UNPROTECTED_STATIC_HOOK_RECORD(windowsApiFunctionName)                                     \
  {.unprotectedHookOriginalAddress = &windowsApiFunctionName,                                      \
   .hookProxy = HOOKSHOT_DYNAMIC_HOOK_PROXY(windowsApiFunctionName)}

/// Convenience wrapper for an unprotected hook whose target lives in a DLL that the hook module
/// does not statically import (for example iphlpapi.dll). The DLL is loaded on demand so the
/// hook module does not gain a permanent import dependency for an enhancement feature.
#define UNPROTECTED_LOADED_HOOK_RECORD(moduleName, windowsApiFunctionName)                           \
  {.unprotectedHookOriginalAddress =                                                                \
       Pathwinder::Hooks::ResolveLoadedApiAddress(moduleName, #windowsApiFunctionName),             \
   .hookProxy = HOOKSHOT_DYNAMIC_HOOK_PROXY(windowsApiFunctionName)}

namespace Pathwinder
{
  namespace Hooks
  {
    /// Resolves the address of a Windows API function inside a module that is loaded on demand.
    /// Used by device-fingerprint spoofing hooks so the hook module keeps its static import set
    /// unchanged.
    /// @param [in] moduleName Module to load, for example L"iphlpapi.dll".
    /// @param [in] functionName Exported function name to resolve.
    /// @return Function address, or `nullptr` if the module or export cannot be found.
    static void* ResolveLoadedApiAddress(const wchar_t* const moduleName, const char* const functionName)
    {
      const HMODULE module = LoadLibraryW(moduleName);

      if (nullptr == module) return nullptr;

      return reinterpret_cast<void*>(GetProcAddress(module, functionName));
    }

    /// Holds together all of the information needed to attempt to set a Hookshot dynamic hook.
    struct DynamicHookRecord
    {
      /// Address of the function that will be invoked to set the hook. Used by protected
      /// hooks only, as unprotected hooks are set via the hook proxy.
      Hookshot::EResult (*protectedHookSetFunc)(Hookshot::IHookshot*);

      /// Address of the original function to be hooked. Used by unprotected hooks only and
      /// passed to the hook proxy.
      void* unprotectedHookOriginalAddress;

      /// Proxy object for the dynamic hook object itself.
      Hookshot::DynamicHookProxy hookProxy;
    };

    /// Attempts to set all required Hookshot hooks.
    /// Terminates this process if any hook fails to be set.
    static void SetAllHooksOrDie(Hookshot::IHookshot* hookshot)
    {
      // References the hooks declared in "Hooks.h" and must contain all of them.
      const DynamicHookRecord hookRecords[] = {
          PROTECTED_HOOK_RECORD(NtClose),
          PROTECTED_HOOK_RECORD(NtCreateFile),
          PROTECTED_HOOK_RECORD(CreateProcessW),
          PROTECTED_HOOK_RECORD(CreateProcessInternalW),
          UNPROTECTED_LOADED_HOOK_RECORD(L"advapi32.dll", CreateProcessAsUserW),
          PROTECTED_HOOK_RECORD(NtDeleteFile),
          PROTECTED_HOOK_RECORD(NtOpenFile),
          PROTECTED_HOOK_RECORD(NtQueryDirectoryFile),
          PROTECTED_HOOK_RECORD(NtQueryDirectoryFileEx),
          PROTECTED_HOOK_RECORD(NtQueryInformationByName),
          PROTECTED_HOOK_RECORD(NtQueryInformationFile),
          PROTECTED_HOOK_RECORD(NtSetInformationFile),
          UNPROTECTED_HOOK_RECORD(NtQueryAttributesFile),
          UNPROTECTED_HOOK_RECORD(NtQueryFullAttributesFile),
          UNPROTECTED_STATIC_HOOK_RECORD(ShellExecuteA),
          UNPROTECTED_STATIC_HOOK_RECORD(ShellExecuteW),
          UNPROTECTED_STATIC_HOOK_RECORD(ShellExecuteExA),
          UNPROTECTED_STATIC_HOOK_RECORD(ShellExecuteExW),
          UNPROTECTED_STATIC_HOOK_RECORD(SHCreateItemFromParsingName),
          UNPROTECTED_STATIC_HOOK_RECORD(SHOpenFolderAndSelectItems),
          UNPROTECTED_STATIC_HOOK_RECORD(SHParseDisplayName),
          UNPROTECTED_STATIC_HOOK_RECORD(ILCreateFromPathW),
          UNPROTECTED_HOOK_RECORD(GetFinalPathNameByHandleW),
          UNPROTECTED_HOOK_RECORD(GetVolumePathNameW),
          UNPROTECTED_STATIC_HOOK_RECORD(RegQueryValueExW),
          UNPROTECTED_STATIC_HOOK_RECORD(RegGetValueW),
          UNPROTECTED_LOADED_HOOK_RECORD(L"ntdll.dll", NtQueryValueKey),
          UNPROTECTED_STATIC_HOOK_RECORD(GetComputerNameW),
          UNPROTECTED_STATIC_HOOK_RECORD(GetComputerNameExW),
          UNPROTECTED_STATIC_HOOK_RECORD(DeviceIoControl),
          UNPROTECTED_LOADED_HOOK_RECORD(L"iphlpapi.dll", GetAdaptersInfo),
          UNPROTECTED_LOADED_HOOK_RECORD(L"iphlpapi.dll", GetAdaptersAddresses),
      };

      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Debug,
          L"Attempting to hook %u Windows API function(s).",
          static_cast<unsigned int>(_countof(hookRecords)));

      for (const auto& hookRecord : hookRecords)
      {
        // The CreateProcessInternalW ("CPIW strong injection") hook is opt-in per program via
        // the [ChildProcessInjection] ini section. When disabled (the default), skip installing
        // it entirely so this build behaves exactly like the version before the hook existed.
        const wchar_t* const functionName = hookRecord.hookProxy.GetFunctionName();
        if ((nullptr != functionName) &&
            (0 == std::wcscmp(functionName, L"CreateProcessInternalW")))
        {
          const auto* cpiwSettings = Globals::GetChildProcessInjectionSettings();
          if ((nullptr == cpiwSettings) || (false == cpiwSettings->Enabled))
          {
            Infra::Message::OutputFormatted(
                Infra::Message::ESeverity::Info,
                L"Skipping CreateProcessInternalW hook: ChildProcessInjection is disabled.");
            continue;
          }
        }

        if ((nullptr != functionName) &&
            (0 == std::wcscmp(functionName, L"CreateProcessAsUserW")))
        {
          const auto* cauSettings = Globals::GetCreateProcessAsUserInjectionSettings();
          if ((nullptr == cauSettings) || (false == cauSettings->Enabled))
          {
            Infra::Message::OutputFormatted(
                Infra::Message::ESeverity::Info,
                L"Skipping CreateProcessAsUserW hook: CreateProcessAsUserInjection is disabled.");
            continue;
          }
        }

        if (nullptr != hookRecord.protectedHookSetFunc)
        {
          // Hook is protected.
          // Setting it must succeed in order for Pathwinder to function correctly.

          const Hookshot::EResult setHookResult = hookRecord.protectedHookSetFunc(hookshot);

          if (false == Hookshot::SuccessfulResult(setHookResult))
          {
            Infra::Message::OutputFormatted(
                Infra::Message::ESeverity::ForcedInteractiveError,
                L"%.*s failed to set a hook for the Windows API function \"%s\" and cannot function without it.\n\nHookshot::EResult = %u",
                static_cast<int>(Infra::ProcessInfo::GetProductName().length()),
                Infra::ProcessInfo::GetProductName().data(),
                hookRecord.hookProxy.GetFunctionName(),
                static_cast<unsigned int>(setHookResult));
            TerminateProcess(Infra::ProcessInfo::GetCurrentProcessHandle(), (UINT)-1);
          }
        }
        else
        {
          // Hook is unprotected.
          // Setting it successfully is considered optional.

          const Hookshot::EResult setHookResult =
              hookRecord.hookProxy.SetHook(hookshot, hookRecord.unprotectedHookOriginalAddress);

          if (false == Hookshot::SuccessfulResult(setHookResult))
          {
            Infra::Message::OutputFormatted(
                Infra::Message::ESeverity::Warning,
                L"Failed to hook the \"%s\" Windows API function (Hookshot::EResult = %u).",
                hookRecord.hookProxy.GetFunctionName(),
                static_cast<unsigned int>(setHookResult));
            continue;
          }
        }

        Infra::Message::OutputFormatted(
            Infra::Message::ESeverity::Debug,
            L"Successfully hooked the \"%s\" Windows API function.",
            hookRecord.hookProxy.GetFunctionName());
      }
    }
  } // namespace Hooks
} // namespace Pathwinder

HOOKSHOT_HOOK_MODULE_ENTRY(hookshot)
{
  Pathwinder::Globals::Initialize();

  // Cache the Hookshot v2 interface before any hook can fire. The CreateProcessInternalW hook
  // needs IHookshot2::InjectNewSuspendedProcess to inject children created through code paths
  // (Chromium/CEF sandboxes) that bypass Hookshot's own CreateProcessW/A hooks.
  Pathwinder::Hooks::InitializeHookshotInterface(hookshot);

  Pathwinder::Hooks::SetAllHooksOrDie(hookshot);
  Pathwinder::Hooks::ReinitializeCurrentDirectory();
}
