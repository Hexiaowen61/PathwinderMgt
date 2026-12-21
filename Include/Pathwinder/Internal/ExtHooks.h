/***************************************************************************************************
 * Pathwinder
 *   Path redirection for files, directories, and registry entries.
 ***************************************************************************************************
 * @file ExtHooks.h
 *   Declarations for the Windows API hooks added by this fork. They live here rather than in
 *   Hooks.h so that the upstream header stays untouched and upstream changes merge cleanly.
 **************************************************************************************************/

#pragma once

#include "Hooks.h"

namespace Pathwinder
{
  namespace Hooks
  {
    // https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-createprocessw
    // Executables located in redirected directories cannot be launched without this hook because
    // the kernel resolves the image path itself, without involving any of the file hooks above.
    // The hook is placed here rather than at the underlying `NtCreateUserProcess` because the
    // caller holds locks during that system call that make even routine work (rule lookup, file
    // queries, logging) deadlock.
    PROTECTED_HOOKSHOT_DYNAMIC_HOOK_FROM_TYPESPEC(
        CreateProcessW,
        BOOL(__stdcall)(
            LPCWSTR,
            LPWSTR,
            LPSECURITY_ATTRIBUTES,
            LPSECURITY_ATTRIBUTES,
            BOOL,
            DWORD,
            LPVOID,
            LPCWSTR,
            LPSTARTUPINFOW,
            LPPROCESS_INFORMATION));

    // kernelbase!CreateProcessInternalW is the undocumented function underneath CreateProcessW.
    // Chromium/CEF sandboxes (e.g. AcroCEF.exe) call it directly to spawn child processes, which
    // bypasses Hookshot's own CreateProcessW/A hooks and leaves those children uninjected; they
    // then write to origin paths and defeat redirection. Hooking here closes that gap.
    //
    // This hook is deliberately placed at CreateProcessInternalW and NOT at the lower-level
    // NtCreateUserProcess: the caller of the latter holds locks during the system call that make
    // even routine work (rule lookup, file queries, logging) deadlock. At this level the same
    // work that CreateProcessW already performs is safe.
    //
    // Undocumented 12-parameter signature (Windows 7 through Windows 11):
    // https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-createprocessw
    PROTECTED_HOOKSHOT_DYNAMIC_HOOK_FROM_TYPESPEC(
        CreateProcessInternalW,
        BOOL(__stdcall)(
            HANDLE, // hToken
            LPCWSTR, // lpApplicationName
            LPWSTR, // lpCommandLine
            LPSECURITY_ATTRIBUTES, // lpProcessAttributes
            LPSECURITY_ATTRIBUTES, // lpThreadAttributes
            BOOL, // bInheritHandles
            DWORD, // dwCreationFlags
            LPVOID, // lpEnvironment
            LPCWSTR, // lpCurrentDirectory
            LPSTARTUPINFOW, // lpStartupInfo
            LPPROCESS_INFORMATION, // lpProcessInformation
            PHANDLE)); // hNewToken

    // AdobeCollabSync/AcroCEF/Acrobat import advapi32!CreateProcessAsUserW and use it to spawn,
    // for example, the collab-renderer child. Hooking this higher-level Win32 entry point is an
    // independent alternative to the CreateProcessInternalW hook above: it is controlled by its
    // own [CreateProcessAsUserInjection] setting and installed only when explicitly enabled.
    HOOKSHOT_DYNAMIC_HOOK_FROM_TYPESPEC(
        CreateProcessAsUserW,
        BOOL(__stdcall)(
            HANDLE, // hToken
            LPCWSTR, // lpApplicationName
            LPWSTR, // lpCommandLine
            LPSECURITY_ATTRIBUTES, // lpProcessAttributes
            LPSECURITY_ATTRIBUTES, // lpThreadAttributes
            BOOL, // bInheritHandles
            DWORD, // dwCreationFlags
            LPVOID, // lpEnvironment
            LPCWSTR, // lpCurrentDirectory
            LPSTARTUPINFOW, // lpStartupInfo
            LPPROCESS_INFORMATION)); // lpProcessInformation

    /// Supplies the Hookshot interface pointer to the extension hooks. Called once from the hook
    /// module entry point, before hooks are installed. The version-2 interface is cached so that
    /// the CreateProcessInternalW hook can inject processes that bypass Hookshot's own
    /// CreateProcessW/A hooks (e.g. Chromium/CEF sandboxes).
    /// @param [in] hookshot Hookshot interface supplied to the hook module entry point.
    void InitializeHookshotInterface(Hookshot::IHookshot* hookshot);

    // Shell identifiers are parsed from a path before the shell is asked to act on them, and the
    // resulting identifier is interpreted by Explorer in its own process. Creating it from the
    // redirected path keeps the two processes looking at the same files.
    HOOKSHOT_DYNAMIC_HOOK_FROM_FUNCTION(SHCreateItemFromParsingName);
    HOOKSHOT_DYNAMIC_HOOK_FROM_FUNCTION(SHOpenFolderAndSelectItems);

    // An application that hands a path to the shell through the shell namespace rather than through
    // ShellExecute parses it into an identifier first. That parse is the last point inside this
    // process at which the path is still a plain string, so it is the only place where an origin-
    // drive path can be replaced with its redirected target before it leaves the process.
    HOOKSHOT_DYNAMIC_HOOK_FROM_FUNCTION(SHParseDisplayName);
    HOOKSHOT_DYNAMIC_HOOK_FROM_FUNCTION(ILCreateFromPathW);

    // A redirected file is actually stored on a different volume, and the system reports that
    // volume to anything that asks. An application that canonicalizes a path before acting on it
    // therefore sees a location that does not match the path it recorded, and stops before
    // reaching the shell, which is why opening a redirected file silently does nothing. Reporting
    // the origin path and volume keeps the application's view of the filesystem consistent.
    HOOKSHOT_DYNAMIC_HOOK_FROM_FUNCTION(GetFinalPathNameByHandleW);
    HOOKSHOT_DYNAMIC_HOOK_FROM_FUNCTION(GetVolumePathNameW);

  } // namespace Hooks
} // namespace Pathwinder
