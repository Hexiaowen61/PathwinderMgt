/***************************************************************************************************
 * Pathwinder
 *   Path redirection for files, directories, and registry entries.
 ***************************************************************************************************
 * Authored by Samuel Grossman
 * Copyright (c) 2022-2025
 ***********************************************************************************************//**
 * @file Strings.h
 *   Declaration of common strings and functions to manipulate them.
 **************************************************************************************************/

#pragma once

#include <sal.h>

#include <cstddef>
#include <cstdint>
#include <limits>
#include <optional>
#include <string_view>

#include <Infra/Core/TemporaryBuffer.h>

#include "ApiWindows.h"

namespace Pathwinder
{
  namespace Strings
  {
    /// Resolver domain for configured definitions.
    constexpr std::wstring_view kStrReferenceDomainConfigDefinition = L"CONF";

    /// Resolver domain for configured definitions with a default value if undefined.
    constexpr std::wstring_view kStrReferenceDomainConfigOptionalDefinition = L"CONF?";

    /// Configuration file setting for enabling and specifying the verbosity of output to the
    /// log file.
    inline constexpr std::wstring_view kStrConfigurationSettingLogLevel = L"LogLevel";

    /// Configuration file section for defining variables.
    inline constexpr std::wstring_view kStrConfigurationSectionDefinitions = L"Definitions";

    /// Configuration file section for virtual device (spoofed fingerprint) settings.
    inline constexpr std::wstring_view kStrConfigurationSectionVirtualDevice = L"VirtualDevice";

    /// Configuration file section controlling the optional CreateProcessInternalW hook ("CPIW
    /// strong injection"). Absent or disabled by default; when disabled the hook is not installed
    /// at all so behavior matches the version before the hook was introduced.
inline constexpr std::wstring_view kStrConfigurationSectionChildProcessInjection =
L"ChildProcessInjection";

/// Configuration file section controlling the optional CreateProcessAsUserW hook. This is a
/// separate, independent mechanism from the CreateProcessInternalW hook above: the latter is
/// not installed while this one is enabled. Absent or disabled by default.
inline constexpr std::wstring_view kStrConfigurationSectionCreateProcessAsUserInjection =
L"CreateProcessAsUserInjection";

    /// Boolean setting: whether to install the CreateProcessInternalW hook for this program.
    inline constexpr std::wstring_view kStrConfigurationSettingChildProcessInjectionEnabled =
        L"Enabled";

    /// Multi-value setting: child command lines containing any of these substrings are passed
    /// through untouched (no forced suspend/inject). Used to exclude renderer/gpu/utility
    /// processes (e.g. "--type=").
    inline constexpr std::wstring_view kStrConfigurationSettingChildProcessInjectionExclude =
        L"ExcludeSubstring";

    /// Configuration file setting for spoofing the MachineGuid registry value.
    inline constexpr std::wstring_view kStrConfigurationSettingVirtualDeviceMachineGuid =
        L"MachineGuid";

    /// Configuration file setting for spoofing the computer name returned by GetComputerNameExW.
    inline constexpr std::wstring_view kStrConfigurationSettingVirtualDeviceComputerName =
        L"ComputerName";

    /// Configuration file setting for spoofing the first valid MAC address.
    inline constexpr std::wstring_view kStrConfigurationSettingVirtualDeviceMacAddress =
        L"MacAddress";

    /// Configuration file setting for spoofing the disk serial number from DeviceIoControl.
    inline constexpr std::wstring_view kStrConfigurationSettingVirtualDeviceDiskSerial =
        L"DiskSerial";

    /// Configuration file setting for spoofing the domain name returned by GetComputerNameExW.
    /// Separate from ComputerName because Domain is a distinct field
    /// (e.g. "home.local" vs host "DESKTOP-WK4LTS91").
    inline constexpr std::wstring_view kStrConfigurationSettingVirtualDeviceDomain =
        L"Domain";

    /// Prefix for configuration file sections that define filesystem rules.
    inline constexpr std::wstring_view kStrConfigurationSectionFilesystemRulePrefix =
        L"FilesystemRule:";

    /// Configuration file setting for identifying the origin directory of a filesystem rule.
    inline constexpr std::wstring_view kStrConfigurationSettingFilesystemRuleOriginDirectory =
        L"OriginDirectory";

    /// Configuration file setting for identifying the target directory of a filesystem rule.
    inline constexpr std::wstring_view kStrConfigurationSettingFilesystemRuleTargetDirectory =
        L"TargetDirectory";

    /// Configuration file setting for specifying a redirection mode for a filesystem rule.
    inline constexpr std::wstring_view kStrConfigurationSettingFilesystemRuleRedirectMode =
        L"RedirectMode";

    /// Configuration file setting for specifying a file pattern for a filesystem rule.
    inline constexpr std::wstring_view kStrConfigurationSettingFilesystemRuleFilePattern =
        L"FilePattern";

    /// Configuration file setting for marking a filesystem rule as an exclusion rule, meaning that
    /// anything it matches is not redirected at all.
    inline constexpr std::wstring_view kStrConfigurationSettingFilesystemRuleExclude = L"Exclude";

    /// Determines if the specified filename matches the specified file pattern. An empty file
    /// pattern is presumed to match everything. Input filename must not contain any backslash
    /// separators, as it is intended to represent a file within a directory rather than a path.
    /// Input file pattern must be in upper-case due to an implementation quirk in the
    /// underlying Windows API that implements pattern matching.
    /// @param [in] fileName Filename to check.
    /// @param [in] filePatternUpperCase File pattern to be used for comparison with the file
    /// name.
    /// @return `true` if the file name matches the supplied pattern or if it is entirely empty,
    /// `false` otherwise.
    bool FileNameMatchesPattern(std::wstring_view fileName, std::wstring_view filePatternUpperCase);

    /// Retrieves and return the path of the temporary directory, without a trailing backslash.
    /// @return Temporary directory path.
    std::wstring_view GetTempDirectory(void);

    /// Copies the specified absolute path and prepends it with an appropriate Windows namespace
    /// prefix for identifying file paths to Windows system calls. Invoke this function with an
    /// empty string as the input parameter to return a new string object filled with just the
    /// prefix.
    /// @param [in] absolutePath Absolute path to be prepended with a prefix.
    /// @return Absolute path with a prefix inserted in front of it.
    Infra::TemporaryString PathAddWindowsNamespacePrefix(std::wstring_view absolutePath);

    /// Generates a string representation of the specified access mask.
    /// @param [in] accessMask Access mask, typically received from an application when creating or
    /// opening a file.
    /// @return String representation of the access mask.
    Infra::TemporaryString NtAccessMaskToString(ACCESS_MASK accessMask);

    /// Generates a string representation of the specified create disposition value.
    /// @param [in] createDisposition Creation disposition options, typically received from an
    /// application when creating or opening a file.
    /// @return String representation of the create disposition.
    Infra::TemporaryString NtCreateDispositionToString(ULONG createDisposition);

    /// Generates a string representation of the specified create/open options flags.
    /// @param [in] createOrOpenOptions Create or open options flags.
    /// @return String representation of the create or open options flags.
    Infra::TemporaryString NtCreateOrOpenOptionsToString(ULONG createOrOpenOptions);

    /// Generates a string representation of the specified share access flags.
    /// @param [in] shareAccess Share access flags, typically received from an application when
    /// creating or opening a file.
    /// @return String representation of the share access flags.
    Infra::TemporaryString NtShareAccessToString(ULONG shareAccess);

    /// Converts a standard string view to a Windows internal Unicode string view.
    /// @param [in] strView Standard string view to convert.
    /// @return Resulting Windows internal Unicode string view.
    UNICODE_STRING NtConvertStringViewToUnicodeString(std::wstring_view strView);

    /// Converts a Windows internal Unicode string view to a standard string view.
    /// @param [in] unicodeStr Unicode string view to convert.
    /// @return Resulting standard string view.
    inline std::wstring_view NtConvertUnicodeStringToStringView(const UNICODE_STRING& unicodeStr)
    {
      return std::wstring_view(unicodeStr.Buffer, (unicodeStr.Length / sizeof(wchar_t)));
    }

    /// Determines if the specified absolute path begins with a drive letter. A valid drive letter
    /// prefix consists of a letter, a colon, and a backslash.
    /// @param [in] absolutePath Absolute path to check, with or without any Windows namespace
    /// prefixes.
    /// @return `true` if the path begins with a drive letter, `false` otherwise.
    bool PathBeginsWithDriveLetter(std::wstring_view absolutePath);

    /// Trims the specified path at the last backslash to obtain the parent directory.
    /// @param [in] path Path to check, absolute or relative, and with or without any Windows
    /// namespace prefixes.
    /// @return View of the specified path that consists of its parent directory, without a trailing
    /// backslash, or an empty view if the path is already a filesystem root and no parent exists.
    std::wstring_view PathGetParentDirectory(std::wstring_view path);

    /// Returns a view of the Windows namespace prefix from the supplied absolute path, if it is
    /// present.
    /// @param [in] absolutePath Absolute path to check for a prefix.
    /// @return View within the input absolute path containing the Windows namespace prefix, or
    /// an empty view if the input absolute path does not contain such a prefix.
    std::wstring_view PathGetWindowsNamespacePrefix(std::wstring_view absolutePath);

    /// Determines if the provided absolute path contains a prefix identifying a Windows
    /// namespace.
    /// @param [in] absolutePath Absolute path to check for a prefix.
    /// @return `true` if the supplied absolute path contains a prefix, `false` otherwise.
    inline bool PathHasWindowsNamespacePrefix(std::wstring_view absolutePath)
    {
      return (0 != PathGetWindowsNamespacePrefix(absolutePath).length());
    }

    /// Determines if the provided path is a volume root, meaning that it identifies a volume (in a
    /// way that Pathwinder recognizes) but does not contain any other path information.
    /// @param [in] absolutePath Absolute path to check.
    /// @return Whether or not the supplied absolute path is a volume root path.
    bool PathIsVolumeRoot(std::wstring_view absolutePath);

    /// Generates a new unique temporary directory path each invocation.
    /// @return Unique temporary directory path, or an empty string if the base temporary directory
    /// path cannot be determined.
    Infra::TemporaryString UniqueTemporaryDirectory(void);
  } // namespace Strings
} // namespace Pathwinder
