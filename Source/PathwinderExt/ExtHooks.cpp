/***************************************************************************************************
 * Pathwinder
 *   Path redirection for files, directories, and registry entries.
 ***************************************************************************************************
 * @file ExtHooks.cpp
 *   Implementations of the Windows API hooks added by this fork. The code lives here rather than
 *   in the upstream files so that upstream changes merge with minimal conflicts.
 ***********************************************************************************************/

#include <atomic>
#include <cwchar>
#include <functional>
#include <new>
#include <optional>
#include <string>

#include <Hookshot/DynamicHook.h>
#include <Hookshot/HookshotInterface.h>
#include <Infra/Core/DebugAssert.h>
#include <Infra/Core/Message.h>
#include <Infra/Core/Strings.h>
#include <Infra/Core/TemporaryBuffer.h>

#include "ApiWindows.h"
#include "ExtInternal.h"
#include "Globals.h"
#include "FileInformationStruct.h"
#include "FilesystemDirector.h"
#include "FilesystemExecutor.h"
#include "FilesystemInstruction.h"
#include "FilesystemOperations.h"
#include "ExtHooks.h"
#include "OpenHandleStore.h"
#include "Strings.h"

using Pathwinder::Hooks::Ext::FilesystemDirectorInstance;
using Pathwinder::Hooks::Ext::GetRequestIdentifier;
using Pathwinder::Hooks::Ext::OpenHandleStoreInstance;

namespace
{
  // Cached version-2 Hookshot interface. IHookshot2::InjectNewSuspendedProcess is what lets the
  // CreateProcessInternalW hook inject a process created through a path that Hookshot's own
  // CreateProcessW/A hooks do not cover (Chromium/CEF sandboxes). The pointer is owned by Hookshot
  // and remains valid for the lifetime of the process. Initializes to null; when null the
  // CreateProcessInternalW hook falls back to a plain pass-through so an old Hookshot that only
  // exposes v1 can never break process creation.
  Hookshot::IHookshot2* hookshotInterface2 = nullptr;

  // Set after InjectNewSuspendedProcess raises a native exception. The Hookshot call may have
  // left its internal state unusable, so this process stops attempting further CPIW injections
  // and lets later children run uninjected instead of risking another fault or a hang.
  std::atomic<bool> cpiwInjectionDisabledAfterFault{false};

  // Thread-local re-entrancy guards.
  //  - `insideCreateProcessW` is set while the CreateProcessW hook is running. Because the real
  //    CreateProcessW calls CreateProcessInternalW before returning, our InternalW hook would
  //    otherwise observe that call and try to inject the same child a second time. Hookshot's
  //    internal CreateProcessW hook has already injected it by then, so the InternalW hook must
  //    become a pass-through whenever this flag is set. Double-injection wedges the child.
  //  - `injectingSuspendedProcess` is set while InjectNewSuspendedProcess is executing. That API
  //    creates a helper Hookshot process via CreateProcess, which can re-enter either of our
  //    process-creation hooks on this thread; both must pass straight through while it is set.
  // Thread-local storage is used deliberately instead of a shared lock: the hooks can be entered
  // re-entrantly on the same thread, and taking a process-wide lock here is precisely the kind of
  // lock-holding-during-a-system-call that deadlocks the lower-level NtCreateUserProcess hook.
  thread_local bool insideCreateProcessW = false;
  thread_local bool insideCreateProcessAsUserW = false;
  thread_local bool injectingSuspendedProcess = false;

  // RAII helper that sets a thread-local bool for the current scope and restores it afterwards,
  // including on early return. Keeping this exception- and return-safe is important because the
  // guarded hooks have multiple early-exit paths.
  struct ScopedThreadLocalFlag
  {
    bool& flag;
    bool previous;

    explicit ScopedThreadLocalFlag(bool& flagRef) : flag(flagRef), previous(flagRef)
    {
      flag = true;
    }

    ~ScopedThreadLocalFlag(void)
    {
      flag = previous;
    }

    ScopedThreadLocalFlag(const ScopedThreadLocalFlag&) = delete;
    ScopedThreadLocalFlag& operator=(const ScopedThreadLocalFlag&) = delete;
  };

  /// Output buffer used to smuggle the std::wstring_view returned by InjectNewSuspendedProcess
  /// across the SEH boundary. std::wstring_view is trivially copyable (a pointer plus a length),
  /// so copying it byte-for-byte into this POD and back is well-defined. This avoids constructing
  /// or destroying any C++ object inside an __try block, which MSVC forbids.
  struct InjectionErrorBuffer
  {
    const wchar_t* data;
    size_t length;
  };

  /// Invokes IHookshot2::InjectNewSuspendedProcess inside a structured-exception boundary.
  /// The virtual method lives in the prebuilt Hookshot DLL and performs a cross-process remote
  /// injection; for some CEF host processes it can raise a native access violation. Containing
  /// it here turns that into a clean fail-open signal instead of an unhandled "Windows -
  /// Application Error" dialog.
  /// @param [in] hookshot2 Valid IHookshot2 interface pointer (checked by the caller).
  /// @param [in] processInfo PROCESS_INFORMATION of the suspended child to inject.
  /// @param [out] error Receives the returned error view on success.
  /// @return true if the virtual call completed without an SEH exception; false otherwise.
  static bool TryInjectNewSuspendedProcess(
      Hookshot::IHookshot2* hookshot2,
      const PROCESS_INFORMATION* processInfo,
      std::wstring_view& error)
  {
    InjectionErrorBuffer buffer = {nullptr, 0};
    bool completed = false;

    __try
    {
      const std::wstring_view result = hookshot2->InjectNewSuspendedProcess(*processInfo);
      buffer.data = result.data();
      buffer.length = result.length();
      completed = true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
      completed = false;
    }

    if (true == completed)
    {
      error = std::wstring_view(buffer.data, buffer.length);
    }
    return completed;
  }

  /// Resumes a child created with our temporary CREATE_SUSPENDED flag when the caller did not
  /// request a suspended process. InjectNewSuspendedProcess itself leaves the target suspended.
  /// ResumeThread is checked here because silently returning a still-suspended child makes the
  /// parent wait forever with no diagnostic. If the original thread handle is no longer usable,
  /// retry once through a freshly opened handle for the same thread id.
  static void ResumeChildIfCallerExpectedRunning(
      const PROCESS_INFORMATION* processInfo,
      bool callerRequestedSuspended,
      const wchar_t* functionName,
      unsigned int requestIdentifier)
  {
    if (true == callerRequestedSuspended) return;

    DWORD resumeResult = ResumeThread(processInfo->hThread);
    if ((DWORD)-1 != resumeResult) return;

    DWORD resumeError = GetLastError();
    HANDLE reopenedThread = OpenThread(THREAD_SUSPEND_RESUME, FALSE, processInfo->dwThreadId);
    if (nullptr != reopenedThread)
    {
      resumeResult = ResumeThread(reopenedThread);
      if ((DWORD)-1 == resumeResult) resumeError = GetLastError();
      CloseHandle(reopenedThread);
      if ((DWORD)-1 != resumeResult) return;
    }

    Infra::Message::OutputFormatted(
        Infra::Message::ESeverity::Warning,
        L"%s(%u): failed to resume child process %lu (thread %lu, lastError=%lu); the child may remain suspended.",
        functionName,
        requestIdentifier,
        processInfo->dwProcessId,
        processInfo->dwThreadId,
        resumeError);
  }
} // namespace

void Pathwinder::Hooks::InitializeHookshotInterface(Hookshot::IHookshot* hookshot)
{
  // Cache the v2 interface if the loaded Hookshot supports it. A null result simply disables the
  // extra injection path rather than being fatal, so this fork stays compatible with v1.
  hookshotInterface2 =
      Hookshot::RequestNewerHookshotInterface<Hookshot::IHookshot2>(hookshot);

  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"InitializeHookshotInterface: v2 interface %s.",
      (nullptr != hookshotInterface2) ? L"available" : L"unavailable");
}

/// Determines if the specified file exists and is not a directory.
/// Used to decide whether an overlay-mode image path redirection is safe to apply. The Win32 call
/// updates the calling thread's last error value, which belongs to the caller, so it is preserved
/// across this function in order to leave no trace on the invoking application.
/// @param [in] path Absolute path to check.
/// @return `true` if a file exists at the specified path, `false` otherwise.
[[maybe_unused]] static bool FileExists(std::wstring_view path)
{
  const DWORD lastError = GetLastError();

  const std::wstring nullTerminatedPath(path.begin(), path.end());
  const DWORD attributes = GetFileAttributesW(nullTerminatedPath.c_str());

  SetLastError(lastError);

  return (INVALID_FILE_ATTRIBUTES != attributes) &&
      (0 == (attributes & FILE_ATTRIBUTE_DIRECTORY));
}

/// Determines the path that should be used when a path is about to leave this process, applying a
/// redirection rule when one matches. Everything that receives a path this way (a newly created
/// process, Explorer, an associated application, or a shell identifier) runs outside of this
/// process and therefore sees the real filesystem rather than the illusion that Pathwinder presents
/// here. An origin-drive path handed over unchanged points at a location where nothing exists,
/// which is why opening a redirected file or its containing folder silently does nothing.
/// @param [in] path Absolute path as requested by the caller.
/// @return Redirected path without a Windows namespace prefix, or no value if the path is not
/// an absolute drive-letter path, does not match any rule, or is not a file system path at all.
static std::optional<std::wstring> LookupRedirectedTargetPath(std::wstring_view path)
{
  // Only drive-letter paths take part in redirection. This also filters out URLs, bare file names,
  // and shell namespace identifiers such as "shell:AppsFolder".
  if ((path.size() < 3) || (0 == iswalpha(path[0])) || (L':' != path[1]) ||
      ((L'\\' != path[2]) && (L'/' != path[2])))
  {
    return std::nullopt;
  }

  const Pathwinder::FileOperationInstruction instruction =
      FilesystemDirectorInstance().GetInstructionForFileOperation(
          path,
          Pathwinder::FileAccessMode::ReadOnly(),
          Pathwinder::CreateDisposition::OpenExistingFile());

  if (false == instruction.HasRedirectedFilename()) return std::nullopt;

  // The redirected filename carries a Windows namespace prefix, but both process creation and
  // shell APIs expect a plain absolute path, so the prefix is removed.
  std::wstring_view redirectedPath = instruction.GetRedirectedFilename();
  redirectedPath.remove_prefix(
      Pathwinder::Strings::PathGetWindowsNamespacePrefix(redirectedPath).length());

  return std::wstring(redirectedPath);
}

/// Rewrites every absolute path that appears as a standalone token inside an argument string.
/// Argument strings are received verbatim, either by a newly created process or by the shell, and
/// neither is redirected, so every path that would otherwise point at an origin directory has to
/// be replaced with its redirected target.
/// @param [in] original Argument string as supplied by the caller.
/// @param [in] functionName Name of the hook function, used for logging.
/// @param [in] requestIdentifier Identifier for this hook invocation, used for logging.
/// @param [out] firstTokenRedirected Set to `true` if a path at the first token was redirected.
/// @return Rebuilt argument string if any path was redirected, otherwise no value.
static std::optional<std::wstring> RewriteEmbeddedPaths(
    std::wstring_view original,
    const wchar_t* functionName,
    unsigned int requestIdentifier,
    bool& firstTokenRedirected)
{
  // The first token holds the executable image or the shell target. It may be preceded by
  // whitespace and wrapped in quotes, so its index is not necessarily zero.
  size_t firstTokenIndex = 0;

  while ((firstTokenIndex < original.size()) && (L' ' == original[firstTokenIndex]))
  {
    ++firstTokenIndex;
  }

  if ((firstTokenIndex < original.size()) && (L'"' == original[firstTokenIndex]))
  {
    ++firstTokenIndex;
  }

  std::wstring rebuilt;
  rebuilt.reserve(original.size() + 256);

  size_t copiedUpTo = 0;
  size_t index = 0;

  while ((index + 2) < original.size())
  {
    const bool startsArgument =
        (0 == index) || (L'"' == original[index - 1]) || (L'=' == original[index - 1]) ||
        (L',' == original[index - 1]) || (L' ' == original[index - 1]);

    if ((true == startsArgument) && (0 != iswalpha(original[index])) &&
        (L':' == original[index + 1]) && (L'\\' == original[index + 2]))
    {
      size_t pathEnd = index;

      while ((pathEnd < original.size()) && (L'"' != original[pathEnd]) &&
             (L' ' != original[pathEnd]))
      {
        ++pathEnd;
      }

      const std::wstring_view path(original.data() + index, pathEnd - index);
      const std::optional<std::wstring> redirectedPath = LookupRedirectedTargetPath(path);

      if (true == redirectedPath.has_value())
      {
        rebuilt.append(original.substr(copiedUpTo, index - copiedUpTo));
        rebuilt.append(*redirectedPath);
        copiedUpTo = pathEnd;

        if (firstTokenIndex == index) firstTokenRedirected = true;

        Infra::Message::OutputFormatted(
            Infra::Message::ESeverity::Info,
            L"%s(%u): Redirecting embedded path from \"%.*s\" to \"%s\".",
            functionName,
            requestIdentifier,
            static_cast<int>(path.length()),
            path.data(),
            redirectedPath->c_str());
      }

      index = pathEnd;
    }
    else
    {
      ++index;
    }
  }

  if (copiedUpTo > 0)
  {
    rebuilt.append(original.substr(copiedUpTo));
    return rebuilt;
  }

  return std::nullopt;
}

/// Extracts the process image path from a command line, which is the first token. Surrounding
/// quotes are removed, as is any leading whitespace.
/// @param [in] commandLine Command line as supplied by the caller.
/// @return Image path token, or an empty view if the command line contains no token.
static std::wstring_view FirstCommandLineToken(std::wstring_view commandLine)
{
  size_t tokenBegin = 0;

  while ((tokenBegin < commandLine.size()) && (L' ' == commandLine[tokenBegin]))
  {
    ++tokenBegin;
  }

  if (tokenBegin >= commandLine.size()) return std::wstring_view();

  size_t tokenEnd = tokenBegin;

  if (L'"' == commandLine[tokenBegin])
  {
    ++tokenBegin;
    tokenEnd = tokenBegin;

    while ((tokenEnd < commandLine.size()) && (L'"' != commandLine[tokenEnd]))
    {
      ++tokenEnd;
    }
  }
  else
  {
    while ((tokenEnd < commandLine.size()) && (L' ' != commandLine[tokenEnd]))
    {
      ++tokenEnd;
    }
  }

  return commandLine.substr(tokenBegin, tokenEnd - tokenBegin);
}

/// Creates the marker that Hookshot requires before it will inject a child process. A child whose
/// executable lives inside a redirection target directory belongs to the redirected application
/// and runs outside of this process, so without the marker it would see origin-drive paths that do
/// not exist and silently fail. Application updates replace the contents of their own directories,
/// which removes any marker placed there previously, so the marker is re-created every time such a
/// child is started. Both the executable-specific marker and the directory-wide fallback are
/// created, mirroring what the manager does for rejected child processes.
///
/// Metadata is written into the marker file so that every .hookshot in the system is attributable
/// to either this kernel (CreateProcessW hook) or the PathwinderMgt manager (C# side). Hookshot
/// only checks File.Exists so overwriting a pre-existing zero-byte marker is a no-op for it but
/// gives us full auditability.
///
/// @param [in] imagePath Absolute path of the child process executable.
static void EnsureChildProcessInjectionAuthorized(std::wstring_view imagePath)
{
  if (imagePath.empty()) return;

  const DWORD lastError = GetLastError();

  // Build metadata payload. Uses ANSI ("A") versions of date/time APIs to keep ASCII text.
  wchar_t dateBuf[16] = {};
  wchar_t timeBuf[16] = {};
  SYSTEMTIME st = {};
  GetLocalTime(&st);
  GetDateFormatW(LOCALE_USER_DEFAULT, 0, &st, L"yyyy-MM-dd", dateBuf, sizeof(dateBuf) / sizeof(wchar_t));
  GetTimeFormatW(LOCALE_USER_DEFAULT, 0, &st, L"HH:mm:ss", timeBuf, sizeof(timeBuf) / sizeof(wchar_t));

  wchar_t parentPidBuf[16] = {};
  swprintf_s(parentPidBuf, L"%lu", GetCurrentProcessId());

  // imagePath as a wstring for interpolation into the metadata header.
  std::wstring imagePathStr(imagePath);

  // Compose the metadata text (ASCII comment lines, UTF-16LE without BOM). Hookshot ignores content.
  std::wstring metadata =
      L"# Pathwinder Hookshot Authorization Marker (C++ Kernel)\r\n"
      L"# ======================================================\r\n"
      L"# Created by:    Pathwinder C++ Kernel (CreateProcessW hook)\r\n"
      L"# Child Image:   " + imagePathStr + L"\r\n"
      L"# Parent PID:    " + parentPidBuf + L"\r\n"
      L"# Created:       " + dateBuf + L" " + timeBuf + L"\r\n"
      L"#\r\n"
      L"# This file tells Hookshot v2 to inject DLLs into any process starting\r\n"
      L"# from this directory (or the specific exe if this is <exe>.hookshot).\r\n"
      L"# Hookshot only checks File.Exists — content is for human readability.\r\n";

  auto writeMetadata = [&](const std::wstring& markerPath, bool& created) -> bool
  {
    // If the file already carries Pathwinder metadata (written by C# manager or by this kernel),
    // skip — preserve the original creation timestamp and context.
    const HANDLE hExisting = CreateFileW(
        markerPath.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (INVALID_HANDLE_VALUE != hExisting)
    {
      char firstLine[64] = {};
      DWORD bytesRead = 0;
      BOOL ok = ReadFile(hExisting, firstLine, sizeof(firstLine) - 1, &bytesRead, nullptr);
      CloseHandle(hExisting);
      if (ok && bytesRead >= 12)
      {
        // C# manager writes "# PathwinderMgt Hookshot", this kernel writes "# Pathwinder Hookshot".
        // Both start with "# Pathwinder" — that's the canonical prefix.
        if (strncmp(firstLine, "# Pathwinder", 12) == 0) return true;  // already ours, skip
      }
      // Either unreadable or not Pathwinder-created (zero-byte / Hookshot v2 / manual) → overwrite.
    }
    // File doesn't exist or not ours → create / overwrite with metadata.
    const HANDLE marker = CreateFileW(
        markerPath.c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (INVALID_HANDLE_VALUE == marker) return false;

    // Convert UTF-16LE wstring to UTF-8 for a clean, readable marker file.
    const int utf8Len = WideCharToMultiByte(CP_UTF8, 0, metadata.c_str(),
                                           static_cast<int>(metadata.length()), nullptr, 0, nullptr, nullptr);
    std::string utf8;
    utf8.resize(static_cast<size_t>(utf8Len));
    WideCharToMultiByte(CP_UTF8, 0, metadata.c_str(), static_cast<int>(metadata.length()),
                       &utf8[0], utf8Len, nullptr, nullptr);

    DWORD written = 0;
    const BOOL writeOk = WriteFile(marker, utf8.data(), static_cast<DWORD>(utf8.size()), &written, nullptr);
    CloseHandle(marker);

    if (writeOk && written > 0) { created = true; return true; }
    return false;
  };

  std::wstring executableMarkerPath(imagePath);
  executableMarkerPath.append(L".hookshot");

  bool markerCreated = false;

  if (true == writeMetadata(executableMarkerPath, markerCreated))
  {
    if (true == markerCreated)
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"EnsureChildProcessInjectionAuthorized: Created \"%s\" so that child process \"%.*s\" "
          L"is injected and sees redirected paths.",
          executableMarkerPath.c_str(),
          static_cast<int>(imagePath.length()),
          imagePath.data());
    }

    SetLastError(lastError);
    return;
  }

  // Fallback: a marker that covers every executable in the same directory, for situations where
  // the executable-specific file cannot be created.
  const size_t lastSeparator = imagePath.find_last_of(L"\\/");
  if (std::wstring_view::npos != lastSeparator)
  {
    std::wstring directoryMarkerPath(imagePath.substr(0, lastSeparator));
    directoryMarkerPath.append(L"\\.hookshot");
    writeMetadata(directoryMarkerPath, markerCreated);
  }

  SetLastError(lastError);
}

/// Determines the path that an executable should actually be launched from, applying a redirection
/// rule when one matches and the redirected file exists.
/// @param [in] imagePath Absolute path of the executable as requested by the caller.
/// @return Redirected path if one should be used, otherwise no value.
static std::optional<std::wstring> LookupRedirectedImagePath(std::wstring_view imagePath)
{
  std::optional<std::wstring> redirectedPath = LookupRedirectedTargetPath(imagePath);

  if (false == redirectedPath.has_value()) return std::nullopt;

  // Process creation cannot fall back to another path when the redirected path is unusable: the
  // kernel resolves the image file itself and fails the entire call, and the caller does not retry
  // with the original path. Rewriting the image path to a file that does not exist would therefore
  // turn a launch that works today into a failure, so the redirected file is always checked for
  // existence first and the original path is retained when it is absent.
  if (false == FileExists(*redirectedPath)) return std::nullopt;

  return redirectedPath;
}

/// Converts a narrow character string supplied to an ANSI Windows API function into wide
/// characters. ANSI entry points are legacy but still common, and the redirection rules are always
/// expressed in wide characters.
/// @param [in] str Null-terminated narrow character string to convert.
/// @return Converted string, or an empty string on failure.
static std::wstring ConvertAnsiStringToWide(const char* str)
{
  const int length = MultiByteToWideChar(CP_ACP, 0, str, -1, nullptr, 0);

  if (length <= 1) return std::wstring();

  std::wstring converted(static_cast<size_t>(length - 1), L'\0');

  if (0 == MultiByteToWideChar(CP_ACP, 0, str, -1, converted.data(), length))
  {
    return std::wstring();
  }

  return converted;
}

/// Converts a wide character string into the ANSI code page used by an ANSI Windows API function.
/// @param [in] str String to convert.
/// @return Converted string, or no value on failure.
static std::optional<std::string> ConvertWideStringToAnsi(std::wstring_view str)
{
  const int length = WideCharToMultiByte(
      CP_ACP,
      0,
      str.data(),
      static_cast<int>(str.size()),
      nullptr,
      0,
      nullptr,
      nullptr);

  if (length <= 0) return std::nullopt;

  std::string converted(static_cast<size_t>(length), '\0');

  if (0 == WideCharToMultiByte(
               CP_ACP,
               0,
               str.data(),
               static_cast<int>(str.size()),
               converted.data(),
               length,
               nullptr,
               nullptr))
  {
    return std::nullopt;
  }

  return converted;
}

/// ANSI version of LookupRedirectedTargetPath.
/// @param [in] path Null-terminated narrow character path as requested by the caller.
/// @return Redirected path in narrow characters, or no value if no redirection applies.
static std::optional<std::string> LookupRedirectedAnsiPath(const char* path)
{
  const std::wstring widePath = ConvertAnsiStringToWide(path);

  if (true == widePath.empty()) return std::nullopt;

  const std::optional<std::wstring> redirectedPath = LookupRedirectedTargetPath(widePath);

  if (false == redirectedPath.has_value()) return std::nullopt;

  return ConvertWideStringToAnsi(*redirectedPath);
}

/// ANSI version of RewriteEmbeddedPaths.
/// @param [in] original Null-terminated narrow character argument string.
/// @param [in] functionName Name of the hook function, used for logging.
/// @param [in] requestIdentifier Identifier for this hook invocation, used for logging.
/// @return Rebuilt narrow character argument string, or no value if no path was redirected.
static std::optional<std::string> RewriteEmbeddedAnsiPaths(
    const char* original, const wchar_t* functionName, unsigned int requestIdentifier)
{
  const std::wstring wideOriginal = ConvertAnsiStringToWide(original);

  if (true == wideOriginal.empty()) return std::nullopt;

  bool unusedFirstTokenRedirected = false;

  const std::optional<std::wstring> rebuilt = RewriteEmbeddedPaths(
      wideOriginal, functionName, requestIdentifier, unusedFirstTokenRedirected);

  if (false == rebuilt.has_value()) return std::nullopt;

  return ConvertWideStringToAnsi(*rebuilt);
}

/// Owns every replacement string produced while redirecting a CreateProcess-family call. It is
/// returned by #RedirectCreateProcessArguments and must stay alive until the corresponding
/// CreateProcess call has been made, because the rewritten argument pointers refer into these
/// strings. Keeping the strings in one object also guarantees they are destroyed together.
struct CreateProcessRedirectionState
{
  std::optional<std::wstring> applicationNameReplacement;
  std::optional<std::wstring> commandLineReplacement;
  std::optional<std::wstring> currentDirectoryReplacement;
  std::wstring rebuiltEnvironmentBlock;
  LPVOID environmentToUse = nullptr;
  bool imageRedirected = false;
};

/// Applies filesystem redirection to the path-bearing arguments of a CreateProcess-family call.
/// This is shared verbatim by the CreateProcessW hook and the CreateProcessInternalW hook so both
/// entry points keep identical redirection semantics.
///
/// All of the work here (rule lookup, file existence queries, logging) is deliberately performed
/// before the original process-creation function is invoked. No Pathwinder lock is held while the
/// Windows process-creation machinery runs, which is what keeps the CreateProcessInternalW hook
/// free of the lock-inversion deadlock that plagues hooking at NtCreateUserProcess.
/// @param [in] functionName Name of the calling hook, used only for logging.
/// @param [in] requestIdentifier Invocation identifier, used only for logging.
/// @param [in,out] lpApplicationName Executable path, replaced in place when redirected.
/// @param [in,out] lpCommandLine Command line, replaced in place when redirected.
/// @param [in,out] lpEnvironment Environment block, replaced in place when redirected.
/// @param [in,out] lpCurrentDirectory Current directory, replaced in place when redirected.
/// @return State object that owns all replacement storage for the lifetime of the call.
static CreateProcessRedirectionState RedirectCreateProcessArguments(
    const wchar_t* functionName,
    unsigned int requestIdentifier,
    LPCWSTR& lpApplicationName,
    LPWSTR& lpCommandLine,
    LPVOID& lpEnvironment,
    LPCWSTR& lpCurrentDirectory)
{
  CreateProcessRedirectionState state;
  state.environmentToUse = lpEnvironment;

  // The executable path is supplied either directly as `lpApplicationName`, or as the first token
  // of `lpCommandLine` when the former is null. Both forms are redirected so that the two remain
  // consistent. The caller's buffers are never modified: replacement strings are owned by the
  // returned state and merely passed to the original function.
  if (nullptr != lpApplicationName)
  {
    state.applicationNameReplacement = LookupRedirectedImagePath(lpApplicationName);

    if (true == state.applicationNameReplacement.has_value())
    {
      state.imageRedirected = true;

      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"%s(%u): Redirecting process image path from \"%s\" to \"%s\".",
          functionName,
          requestIdentifier,
          lpApplicationName,
          state.applicationNameReplacement->c_str());

      lpApplicationName = state.applicationNameReplacement->c_str();
    }
  }

  // Every path that appears on the command line has to be redirected, not just the executable.
  // Programs such as the WeChat plugin host receive directories through arguments like
  // "--flue-runtime-dir=<path>" and open them directly, without going through any hook, so leaving
  // them pointing at an origin directory that does not exist on this machine makes the child
  // process abort right after it starts. This must run regardless of whether `lpApplicationName`
  // was supplied, because callers that pass an explicit application name may still embed
  // origin-drive paths (e.g. crashpad's "--database=<path>") in the command line.
  if (nullptr != lpCommandLine)
  {
    // A path at the first token is the executable image (when lpApplicationName is null), and it
    // is what identifies this process image as redirected.
    state.commandLineReplacement = RewriteEmbeddedPaths(
        lpCommandLine, functionName, requestIdentifier, state.imageRedirected);

    if (true == state.commandLineReplacement.has_value())
    {
      lpCommandLine = const_cast<LPWSTR>(state.commandLineReplacement->c_str());
    }
  }

  // The current directory is redirected as well. The kernel applies it while creating the process,
  // before any of this process' hooks can intercept the lookup, so an origin directory that is
  // absent on this machine makes the whole call fail even when the executable was redirected
  // successfully. Unlike an image path, a directory is a valid target here, so its existence check
  // does not exclude directories.
  if (nullptr != lpCurrentDirectory)
  {
    const Pathwinder::FileOperationInstruction instruction =
        FilesystemDirectorInstance().GetInstructionForFileOperation(
            lpCurrentDirectory,
            Pathwinder::FileAccessMode::ReadOnly(),
            Pathwinder::CreateDisposition::OpenExistingFile());

    if (true == instruction.HasRedirectedFilename())
    {
      std::wstring_view redirectedPath = instruction.GetRedirectedFilename();
      redirectedPath.remove_prefix(
          Pathwinder::Strings::PathGetWindowsNamespacePrefix(redirectedPath).length());

      std::wstring redirectedDirectory(redirectedPath);

      const DWORD lastError = GetLastError();
      const DWORD attributes = GetFileAttributesW(redirectedDirectory.c_str());
      SetLastError(lastError);

      if (INVALID_FILE_ATTRIBUTES != attributes)
      {
        Infra::Message::OutputFormatted(
            Infra::Message::ESeverity::Info,
            L"%s(%u): Redirecting current directory from \"%s\" to \"%s\".",
            functionName,
            requestIdentifier,
            lpCurrentDirectory,
            redirectedDirectory.c_str());

        state.currentDirectoryReplacement = std::move(redirectedDirectory);
        lpCurrentDirectory = state.currentDirectoryReplacement->c_str();
      }
    }
  }

  // Rewrite the environment block so that child processes which derive data paths from
  // environment variables (e.g. %APPDATA%, %LOCALAPPDATA%, %USERPROFILE%, %TEMP%) also see
  // the redirected locations. This is only done when the child process image itself was
  // redirected, so unrelated applications do not inherit another application's data store.
  if (true == state.imageRedirected)
  {
    LPWCH envBlock = nullptr;
    bool mustFreeEnvBlock = false;

    if (nullptr == lpEnvironment)
    {
      envBlock = GetEnvironmentStringsW();
      mustFreeEnvBlock = true;
    }
    else
    {
      envBlock = reinterpret_cast<LPWCH>(lpEnvironment);
    }

    if (nullptr != envBlock)
    {
      state.rebuiltEnvironmentBlock.reserve(32768);
      bool rewroteAny = false;

      for (LPWSTR entry = envBlock; L'\0' != *entry;)
      {
        const std::wstring_view entryView(entry);
        const auto eqPos = entryView.find(L'=');

        if ((std::wstring_view::npos != eqPos) && (eqPos > 0))
        {
          const std::wstring_view value = entryView.substr(eqPos + 1);

          if (value.size() >= 3 && 0 != iswalpha(value[0]) && L':' == value[1] &&
              (L'\\' == value[2] || L'/' == value[2]))
          {
            const Pathwinder::FileOperationInstruction instruction =
                FilesystemDirectorInstance().GetInstructionForFileOperation(
                    value,
                    Pathwinder::FileAccessMode::ReadOnly(),
                    Pathwinder::CreateDisposition::OpenExistingFile());

            if (true == instruction.HasRedirectedFilename())
            {
              std::wstring_view redirectedPath = instruction.GetRedirectedFilename();
              redirectedPath.remove_prefix(
                  Pathwinder::Strings::PathGetWindowsNamespacePrefix(redirectedPath).length());

              state.rebuiltEnvironmentBlock.append(entryView.substr(0, eqPos + 1));
              state.rebuiltEnvironmentBlock.append(redirectedPath);
              state.rebuiltEnvironmentBlock.push_back(L'\0');
              rewroteAny = true;

              Infra::Message::OutputFormatted(
                  Infra::Message::ESeverity::Info,
                  L"%s(%u): Redirecting environment variable \"%.*s\" from \"%.*s\" to \"%s\".",
                  functionName,
                  requestIdentifier,
                  static_cast<int>(eqPos),
                  entryView.data(),
                  static_cast<int>(value.length()),
                  value.data(),
                  redirectedPath.data());

              entry += entryView.size() + 1;
              continue;
            }
          }
        }

        state.rebuiltEnvironmentBlock.append(entryView);
        state.rebuiltEnvironmentBlock.push_back(L'\0');
        entry += entryView.size() + 1;
      }

      state.rebuiltEnvironmentBlock.push_back(L'\0');

      if (mustFreeEnvBlock)
      {
        FreeEnvironmentStringsW(envBlock);
      }

      if (rewroteAny)
      {
        state.environmentToUse = state.rebuiltEnvironmentBlock.data();
      }
    }
  }

  return state;
}

/// Ensures the child process described by the (already redirected) arguments carries an
/// authorization marker so Hookshot is willing to inject it. Shared by both process-creation
/// hooks. @param [in] lpApplicationName Explicit application name, if any. @param [in] lpCommandLine
/// Command line, used for the image path when the application name is null.
static void EnsureChildInjectionAuthorized(LPCWSTR lpApplicationName, LPWSTR lpCommandLine)
{
  std::wstring_view childImagePath;

  if (nullptr != lpApplicationName)
  {
    childImagePath = lpApplicationName;
  }
  else if (nullptr != lpCommandLine)
  {
    childImagePath = FirstCommandLineToken(lpCommandLine);
  }

  if ((false == childImagePath.empty()) &&
      (true == FilesystemDirectorInstance().IsPathWithinTargetDirectory(childImagePath)))
  {
    EnsureChildProcessInjectionAuthorized(childImagePath);
  }
}

/// Determines whether Hookshot is authorized to inject a process whose image is at the given path.
/// Hookshot checks for either an application-specific <exe>.hookshot marker or a directory-wide
/// .hookshot marker. The CreateProcessInternalW hook uses this to decide whether a child that was
/// created outside Hookshot's CreateProcessW/A hooks needs Pathwinder to inject it explicitly.
/// @param [in] imagePath Absolute path of the child process executable.
/// @return true if an authorization marker exists for this image.
static bool HasInjectionAuthorization(std::wstring_view imagePath)
{
  if (imagePath.empty()) return false;

  const DWORD lastError = GetLastError();

  std::wstring applicationMarker(imagePath);
  applicationMarker.append(L".hookshot");
  const DWORD appAttrs = GetFileAttributesW(applicationMarker.c_str());

  if (INVALID_FILE_ATTRIBUTES != appAttrs)
  {
    SetLastError(lastError);
    return true;
  }

  const size_t lastSeparator = imagePath.find_last_of(L"\\/");

  if (std::wstring_view::npos != lastSeparator)
  {
    std::wstring directoryMarker(imagePath.substr(0, lastSeparator));
    directoryMarker.append(L"\\.hookshot");
    const DWORD dirAttrs = GetFileAttributesW(directoryMarker.c_str());

    if (INVALID_FILE_ATTRIBUTES != dirAttrs)
    {
      SetLastError(lastError);
      return true;
    }
  }

  SetLastError(lastError);
  return false;
}

BOOL Pathwinder::Hooks::DynamicHook_CreateProcessW::Hook(
    LPCWSTR lpApplicationName,
    LPWSTR lpCommandLine,
    LPSECURITY_ATTRIBUTES lpProcessAttributes,
    LPSECURITY_ATTRIBUTES lpThreadAttributes,
    BOOL bInheritHandles,
    DWORD dwCreationFlags,
    LPVOID lpEnvironment,
    LPCWSTR lpCurrentDirectory,
    LPSTARTUPINFOW lpStartupInfo,
    LPPROCESS_INFORMATION lpProcessInformation)
{
  // While InjectNewSuspendedProcess runs, Hookshot spawns its own helper process. Let that
  // creation pass straight through so we neither redirect it nor attempt to inject it.
  if (true == injectingSuspendedProcess)
  {
    return Original(
        lpApplicationName,
        lpCommandLine,
        lpProcessAttributes,
        lpThreadAttributes,
        bInheritHandles,
        dwCreationFlags,
        lpEnvironment,
        lpCurrentDirectory,
        lpStartupInfo,
        lpProcessInformation);
  }

  // Mark the thread for the duration of this call. The real CreateProcessW (reached via Original)
  // calls CreateProcessInternalW before returning; our InternalW hook must become a pass-through
  // for that nested call, otherwise the child would be injected twice and hang.
  ScopedThreadLocalFlag guard(insideCreateProcessW);

  // The executable path is supplied either directly as `lpApplicationName`, or as the first token
  // of `lpCommandLine` when the former is null. Both forms are redirected so that the two remain
  // consistent. The caller's buffers are never modified.
  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s(%u): lpApplicationName=\"%s\", lpCommandLine=\"%s\", lpCurrentDirectory=\"%s\".",
      GetFunctionName(),
      GetRequestIdentifier(),
      (nullptr != lpApplicationName) ? lpApplicationName : L"<null>",
      (nullptr != lpCommandLine) ? lpCommandLine : L"<null>",
      (nullptr != lpCurrentDirectory) ? lpCurrentDirectory : L"<null>");

  // Owns all replacement strings until after Original returns.
  const CreateProcessRedirectionState state = RedirectCreateProcessArguments(
      GetFunctionName(),
      GetRequestIdentifier(),
      lpApplicationName,
      lpCommandLine,
      lpEnvironment,
      lpCurrentDirectory);

  // A redirected application may start helper processes from inside a redirection target
  // directory. Ensure such a child has the authorization marker Hookshot needs before it is
  // created and before Hookshot's own hook attempts injection.
  EnsureChildInjectionAuthorized(lpApplicationName, lpCommandLine);

  const BOOL callSucceeded = Original(
      lpApplicationName,
      lpCommandLine,
      lpProcessAttributes,
      lpThreadAttributes,
      bInheritHandles,
      dwCreationFlags,
      state.environmentToUse,
      lpCurrentDirectory,
      lpStartupInfo,
      lpProcessInformation);

  const DWORD lastError = GetLastError();

  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s(%u): CreateProcessW returned %s (lastError=%lu, processId=%lu).",
      GetFunctionName(),
      GetRequestIdentifier(),
      (TRUE == callSucceeded) ? L"TRUE" : L"FALSE",
      lastError,
      ((TRUE == callSucceeded) && (nullptr != lpProcessInformation))
          ? lpProcessInformation->dwProcessId
          : 0UL);

  return callSucceeded;
}

BOOL Pathwinder::Hooks::DynamicHook_CreateProcessInternalW::Hook(
    HANDLE hToken,
    LPCWSTR lpApplicationName,
    LPWSTR lpCommandLine,
    LPSECURITY_ATTRIBUTES lpProcessAttributes,
    LPSECURITY_ATTRIBUTES lpThreadAttributes,
    BOOL bInheritHandles,
    DWORD dwCreationFlags,
    LPVOID lpEnvironment,
    LPCWSTR lpCurrentDirectory,
    LPSTARTUPINFOW lpStartupInfo,
    LPPROCESS_INFORMATION lpProcessInformation,
    PHANDLE hNewToken)
{
  // Pass straight through in two situations:
  //  1. An outer CreateProcessW hook is already handling this call. The real CreateProcessW calls
  //     CreateProcessInternalW, and Hookshot's own CreateProcessW hook has already arranged
  //     injection for that child. Injecting again here would hang the child.
  //  2. We are inside our own InjectNewSuspendedProcess call, whose helper process creation must
  //     not recurse back into either process-creation hook.
  if ((true == insideCreateProcessW) || (true == injectingSuspendedProcess))
  {
    return Original(
        hToken,
        lpApplicationName,
        lpCommandLine,
        lpProcessAttributes,
        lpThreadAttributes,
        bInheritHandles,
        dwCreationFlags,
        lpEnvironment,
        lpCurrentDirectory,
        lpStartupInfo,
        lpProcessInformation,
        hNewToken);
  }

  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s(%u): Direct CreateProcessInternalW call: lpApplicationName=\"%s\", lpCommandLine=\"%s\".",
      GetFunctionName(),
      GetRequestIdentifier(),
      (nullptr != lpApplicationName) ? lpApplicationName : L"<null>",
      (nullptr != lpCommandLine) ? lpCommandLine : L"<null>");

  // Check exclusions before doing any redirection, environment rebuilding or marker work. An
  // excluded child must be a true pass-through: the original CPW path left compute-only renderers
  // stable, while running the CPIW pre-processing on them was followed by repeat ACE.dll crashes.
  // None of those changes can help an uninjected process anyway, and a partial rewrite is not
  // "untouched".
  if (nullptr != lpCommandLine)
  {
    const auto* cpiwSettings = Pathwinder::Globals::GetChildProcessInjectionSettings();
    if ((nullptr != cpiwSettings) &&
        (true == cpiwSettings->IsExcluded(std::wstring_view(lpCommandLine))))
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"%s(%u): Child command line matched a ChildProcessInjection exclusion; passing through without injection: \"%s\".",
          GetFunctionName(),
          GetRequestIdentifier(),
          lpCommandLine);
      return Original(
          hToken,
          lpApplicationName,
          lpCommandLine,
          lpProcessAttributes,
          lpThreadAttributes,
          bInheritHandles,
          dwCreationFlags,
          lpEnvironment,
          lpCurrentDirectory,
          lpStartupInfo,
          lpProcessInformation,
          hNewToken);
    }
  }

  // Apply exactly the same redirection as the CreateProcessW hook, including marker creation for
  // helper binaries. All heavy work happens here, before Original is invoked, so no Pathwinder
  // lock is held while the process-creation system call runs.
  const CreateProcessRedirectionState state = RedirectCreateProcessArguments(
      GetFunctionName(),
      GetRequestIdentifier(),
      lpApplicationName,
      lpCommandLine,
      lpEnvironment,
      lpCurrentDirectory);

  EnsureChildInjectionAuthorized(lpApplicationName, lpCommandLine);

  // Determine the child image path after redirection. Injection is only meaningful when Hookshot
  // has been authorized to act on that image (the manager or this kernel placed a marker there).
  // For an unauthorized image we must NOT force CREATE_SUSPENDED, otherwise a failed injection
  // would leave an unrelated process permanently suspended.
  std::wstring_view childImagePath;

  if (nullptr != lpApplicationName)
  {
    childImagePath = lpApplicationName;
  }
  else if (nullptr != lpCommandLine)
  {
    childImagePath = FirstCommandLineToken(lpCommandLine);
  }

  // A child that the caller created with CREATE_SUSPENDED is still eligible for explicit injection.
  // Hookshot's InjectNewSuspendedProcess resumes the target thread only to run its payload and
  // leaves it suspended again when it returns; Pathwinder then preserves the caller's suspend
  // request. Skipping all caller-suspended children fixed an injection-retry storm in one process
  // but left identity/sync renderers (for example AdobeCollabSync's collab-renderer) uninjected,
  // so their writes went to the real source directory. That is worse: the child that cannot be
  // synchronized is allowed to run normally, and after one reported injection failure the latch
  // below turns off further explicit attempts only for this process. Later children then pass
  // through once instead of every retry repeating a failing remote injection.
  const bool callerRequestedSuspended = (0 != (dwCreationFlags & CREATE_SUSPENDED));
  const auto* injectionSettings = Pathwinder::Globals::GetChildProcessInjectionSettings();
  const bool needsExplicitInjection =
      (nullptr != hookshotInterface2) &&
      (nullptr != injectionSettings) &&
      (false == cpiwInjectionDisabledAfterFault.load(std::memory_order_acquire)) &&
      injectionSettings->Enabled &&
      HasInjectionAuthorization(childImagePath);

  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s(%u): CPIW decision: flags=0x%08lX suspended=%d interface=%d settings=%d fault=%d "
      L"enabled=%d auth=%d excluded=%d -> inject=%d child=\"%.*s\".",
      GetFunctionName(),
      GetRequestIdentifier(),
      static_cast<unsigned long>(dwCreationFlags),
      static_cast<int>(callerRequestedSuspended),
      static_cast<int>(nullptr != hookshotInterface2),
      static_cast<int>(nullptr != injectionSettings),
      static_cast<int>(cpiwInjectionDisabledAfterFault.load(std::memory_order_acquire)),
      static_cast<int>((nullptr != injectionSettings) && injectionSettings->Enabled),
      static_cast<int>(HasInjectionAuthorization(childImagePath)),
      static_cast<int>((nullptr != injectionSettings) &&
                       (nullptr != lpCommandLine) &&
                       injectionSettings->IsExcluded(std::wstring_view(lpCommandLine))),
      static_cast<int>(needsExplicitInjection),
      static_cast<int>(childImagePath.size()),
      childImagePath.data());

  // CREATE_SUSPENDED is required so the child cannot execute any code (and therefore cannot write
  // through a redirected path) before Hookshot has injected it. Preserve the caller's own request
  // so a caller that intentionally wanted a suspended process stays suspended after injection.
  const DWORD creationFlagsToUse =
      (true == needsExplicitInjection) ? (dwCreationFlags | CREATE_SUSPENDED) : dwCreationFlags;

  const BOOL callSucceeded = Original(
      hToken,
      lpApplicationName,
      lpCommandLine,
      lpProcessAttributes,
      lpThreadAttributes,
      bInheritHandles,
      creationFlagsToUse,
      state.environmentToUse,
      lpCurrentDirectory,
      lpStartupInfo,
      lpProcessInformation,
      hNewToken);

  const DWORD lastError = GetLastError();

  if (FALSE == callSucceeded)
  {
    Infra::Message::OutputFormatted(
        Infra::Message::ESeverity::Info,
        L"%s(%u): CreateProcessInternalW returned FALSE (lastError=%lu).",
        GetFunctionName(),
        GetRequestIdentifier(),
        lastError);
    SetLastError(lastError);
    return FALSE;
  }

  // Nothing to inject: hand the successfully created (and possibly still suspended, exactly as the
  // caller asked) process straight back.
  if (false == needsExplicitInjection)
  {
    SetLastError(lastError);
    return TRUE;
  }

  // Set the guard so any process creation performed inside InjectNewSuspendedProcess passes
  // through both hooks untouched.
  ScopedThreadLocalFlag guard(injectingSuspendedProcess);

  // IHookshot2::InjectNewSuspendedProcess is a virtual method implemented inside the prebuilt
  // Hookshot DLL. It performs a cross-process remote injection into a freshly suspended child,
  // which for certain Chromium/CEF host processes can raise a native access violation (for
  // example reading address -1). An uncaught SEH exception escaping this hook surfaces as a
  // "Windows - Application Error" dialog and can also tear down the parent. Isolate the call in
  // an SEH boundary so any such violation is contained: on failure we fail open (resume and hand
  // the process back unchanged) instead of crashing or terminating it. The successful path is
  // byte-for-byte identical to before.
  std::wstring_view injectionError;
  if (false == TryInjectNewSuspendedProcess(hookshotInterface2, lpProcessInformation, injectionError))
  {
    Infra::Message::OutputFormatted(
        Infra::Message::ESeverity::Warning,
        L"%s(%u): InjectNewSuspendedProcess raised a native exception for child %lu; "
        L"failing open (leaving the process uninjected but running).",
        GetFunctionName(),
        GetRequestIdentifier(),
        lpProcessInformation->dwProcessId);

    // Do not call into Hookshot again in this process: the fault may have interrupted it while
    // it held internal state. Later direct-CPIW children will take the normal pass-through path.
    cpiwInjectionDisabledAfterFault.store(true, std::memory_order_release);
    ResumeChildIfCallerExpectedRunning(
        lpProcessInformation, callerRequestedSuspended, GetFunctionName(), GetRequestIdentifier());
    SetLastError(lastError);
    return TRUE;
  }

  if (false == injectionError.empty())
  {
    Infra::Message::OutputFormatted(
        Infra::Message::ESeverity::Warning,
        L"%s(%u): Failed to inject suspended child process %lu: \"%.*s\". Failing open (uninjected).",
        GetFunctionName(),
        GetRequestIdentifier(),
        lpProcessInformation->dwProcessId,
        static_cast<int>(injectionError.length()),
        injectionError.data());

    // A reported injection failure is not known to be recoverable in the target: Hookshot may
    // already have half-installed its payload. Retrying on every child launched by the parent
    // turns one damaged child into a CPU-consuming spawn storm (the AcroCEF fault repeated the
    // same error hundreds of times). Latch this process into the same fail-open state used for
    // an SEH fault so later children are passed through untouched.
    cpiwInjectionDisabledAfterFault.store(true, std::memory_order_release);

    // Keep the child alive. Killing it here turns a recoverable failed injection into an
    // application-visible crash/restart loop. The failure may leave that child unredirected, but
    // process creation still succeeds and the normal caller semantics remain intact.
    ResumeChildIfCallerExpectedRunning(
        lpProcessInformation, callerRequestedSuspended, GetFunctionName(), GetRequestIdentifier());
    SetLastError(lastError);
    return TRUE;
  }

  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s(%u): Injected suspended child process %lu successfully.",
      GetFunctionName(),
      GetRequestIdentifier(),
      lpProcessInformation->dwProcessId);

  // Only resume a process the caller expected to be running. A caller that requested
  // CREATE_SUSPENDED still gets a suspended (now injected) process.
  ResumeChildIfCallerExpectedRunning(
      lpProcessInformation, callerRequestedSuspended, GetFunctionName(), GetRequestIdentifier());

  SetLastError(lastError);
  return TRUE;
}

BOOL Pathwinder::Hooks::DynamicHook_CreateProcessAsUserW::Hook(
    HANDLE hToken,
    LPCWSTR lpApplicationName,
    LPWSTR lpCommandLine,
    LPSECURITY_ATTRIBUTES lpProcessAttributes,
    LPSECURITY_ATTRIBUTES lpThreadAttributes,
    BOOL bInheritHandles,
    DWORD dwCreationFlags,
    LPVOID lpEnvironment,
    LPCWSTR lpCurrentDirectory,
    LPSTARTUPINFOW lpStartupInfo,
    LPPROCESS_INFORMATION lpProcessInformation)
{
  // Pass straight through in two situations:
  //  1. An outer CreateProcessW hook is already handling this call. The real CreateProcessW calls
  //     CreateProcessInternalW, and Hookshot's own CreateProcessW hook has already arranged
  //     injection for that child. Injecting again here would hang the child.
  //  2. We are inside our own InjectNewSuspendedProcess call, whose helper process creation must
  //     not recurse back into either process-creation hook.
  if ((true == insideCreateProcessAsUserW) || (true == injectingSuspendedProcess))
  {
    return Original(
        hToken,
        lpApplicationName,
        lpCommandLine,
        lpProcessAttributes,
        lpThreadAttributes,
        bInheritHandles,
        dwCreationFlags,
        lpEnvironment,
        lpCurrentDirectory,
        lpStartupInfo,
        lpProcessInformation);
  }

  // Any CAUW call made below through our own original call / injection helper must not reenter
  // this hook recursively. The flag is restored automatically on every return path.
  ScopedThreadLocalFlag insideGuard(insideCreateProcessAsUserW);

  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s(%u): Direct CreateProcessAsUserW call: lpApplicationName=\"%s\", lpCommandLine=\"%s\".",
      GetFunctionName(),
      GetRequestIdentifier(),
      (nullptr != lpApplicationName) ? lpApplicationName : L"<null>",
      (nullptr != lpCommandLine) ? lpCommandLine : L"<null>");

  // Check exclusions before doing any redirection, environment rebuilding or marker work. An
  // excluded child must be a true pass-through: the original CPW path left compute-only renderers
  // stable, while running the CPIW pre-processing on them was followed by repeat ACE.dll crashes.
  // None of those changes can help an uninjected process anyway, and a partial rewrite is not
  // "untouched".
  if (nullptr != lpCommandLine)
  {
    const auto* cauSettings = Pathwinder::Globals::GetCreateProcessAsUserInjectionSettings();
    if ((nullptr != cauSettings) &&
        (true == cauSettings->IsExcluded(std::wstring_view(lpCommandLine))))
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"%s(%u): Child command line matched a CreateProcessAsUserInjection exclusion; passing through without injection: \"%s\".",
          GetFunctionName(),
          GetRequestIdentifier(),
          lpCommandLine);
      return Original(
          hToken,
          lpApplicationName,
          lpCommandLine,
          lpProcessAttributes,
          lpThreadAttributes,
          bInheritHandles,
          dwCreationFlags,
          lpEnvironment,
          lpCurrentDirectory,
          lpStartupInfo,
          lpProcessInformation);
    }
  }

  // Apply exactly the same redirection as the CreateProcessW hook, including marker creation for
  // helper binaries. All heavy work happens here, before Original is invoked, so no Pathwinder
  // lock is held while the process-creation system call runs.
  const CreateProcessRedirectionState state = RedirectCreateProcessArguments(
      GetFunctionName(),
      GetRequestIdentifier(),
      lpApplicationName,
      lpCommandLine,
      lpEnvironment,
      lpCurrentDirectory);

  EnsureChildInjectionAuthorized(lpApplicationName, lpCommandLine);

  // Determine the child image path after redirection. Injection is only meaningful when Hookshot
  // has been authorized to act on that image (the manager or this kernel placed a marker there).
  // For an unauthorized image we must NOT force CREATE_SUSPENDED, otherwise a failed injection
  // would leave an unrelated process permanently suspended.
  std::wstring_view childImagePath;

  if (nullptr != lpApplicationName)
  {
    childImagePath = lpApplicationName;
  }
  else if (nullptr != lpCommandLine)
  {
    childImagePath = FirstCommandLineToken(lpCommandLine);
  }

  // A child that the caller created with CREATE_SUSPENDED is still eligible for explicit injection.
  // Hookshot's InjectNewSuspendedProcess resumes the target thread only to run its payload and
  // leaves it suspended again when it returns; Pathwinder then preserves the caller's suspend
  // request. Skipping all caller-suspended children fixed an injection-retry storm in one process
  // but left identity/sync renderers (for example AdobeCollabSync's collab-renderer) uninjected,
  // so their writes went to the real source directory. That is worse: the child that cannot be
  // synchronized is allowed to run normally, and after one reported injection failure the latch
  // below turns off further explicit attempts only for this process. Later children then pass
  // through once instead of every retry repeating a failing remote injection.
  const bool callerRequestedSuspended = (0 != (dwCreationFlags & CREATE_SUSPENDED));
  const auto* injectionSettings = Pathwinder::Globals::GetCreateProcessAsUserInjectionSettings();
  const bool needsExplicitInjection =
      (nullptr != hookshotInterface2) &&
      (nullptr != injectionSettings) &&
      (false == cpiwInjectionDisabledAfterFault.load(std::memory_order_acquire)) &&
      injectionSettings->Enabled &&
      HasInjectionAuthorization(childImagePath);

  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s(%u): CAUW decision: flags=0x%08lX suspended=%d interface=%d settings=%d fault=%d "
      L"enabled=%d auth=%d excluded=%d -> inject=%d child=\"%.*s\".",
      GetFunctionName(),
      GetRequestIdentifier(),
      static_cast<unsigned long>(dwCreationFlags),
      static_cast<int>(callerRequestedSuspended),
      static_cast<int>(nullptr != hookshotInterface2),
      static_cast<int>(nullptr != injectionSettings),
      static_cast<int>(cpiwInjectionDisabledAfterFault.load(std::memory_order_acquire)),
      static_cast<int>((nullptr != injectionSettings) && injectionSettings->Enabled),
      static_cast<int>(HasInjectionAuthorization(childImagePath)),
      static_cast<int>((nullptr != injectionSettings) &&
                       (nullptr != lpCommandLine) &&
                       injectionSettings->IsExcluded(std::wstring_view(lpCommandLine))),
      static_cast<int>(needsExplicitInjection),
      static_cast<int>(childImagePath.size()),
      childImagePath.data());

  // CREATE_SUSPENDED is required so the child cannot execute any code (and therefore cannot write
  // through a redirected path) before Hookshot has injected it. Preserve the caller's own request
  // so a caller that intentionally wanted a suspended process stays suspended after injection.
  const DWORD creationFlagsToUse =
      (true == needsExplicitInjection) ? (dwCreationFlags | CREATE_SUSPENDED) : dwCreationFlags;

  const BOOL callSucceeded = Original(
      hToken,
      lpApplicationName,
      lpCommandLine,
      lpProcessAttributes,
      lpThreadAttributes,
      bInheritHandles,
      creationFlagsToUse,
      state.environmentToUse,
      lpCurrentDirectory,
      lpStartupInfo,
      lpProcessInformation);

  const DWORD lastError = GetLastError();

  if (FALSE == callSucceeded)
  {
    Infra::Message::OutputFormatted(
        Infra::Message::ESeverity::Info,
        L"%s(%u): CreateProcessAsUserW returned FALSE (lastError=%lu).",
        GetFunctionName(),
        GetRequestIdentifier(),
        lastError);
    SetLastError(lastError);
    return FALSE;
  }

  // Nothing to inject: hand the successfully created (and possibly still suspended, exactly as the
  // caller asked) process straight back.
  if (false == needsExplicitInjection)
  {
    SetLastError(lastError);
    return TRUE;
  }

  // Set the guard so any process creation performed inside InjectNewSuspendedProcess passes
  // through both hooks untouched.
  ScopedThreadLocalFlag guard(injectingSuspendedProcess);

  // IHookshot2::InjectNewSuspendedProcess is a virtual method implemented inside the prebuilt
  // Hookshot DLL. It performs a cross-process remote injection into a freshly suspended child,
  // which for certain Chromium/CEF host processes can raise a native access violation (for
  // example reading address -1). An uncaught SEH exception escaping this hook surfaces as a
  // "Windows - Application Error" dialog and can also tear down the parent. Isolate the call in
  // an SEH boundary so any such violation is contained: on failure we fail open (resume and hand
  // the process back unchanged) instead of crashing or terminating it. The successful path is
  // byte-for-byte identical to before.
  std::wstring_view injectionError;
  if (false == TryInjectNewSuspendedProcess(hookshotInterface2, lpProcessInformation, injectionError))
  {
    Infra::Message::OutputFormatted(
        Infra::Message::ESeverity::Warning,
        L"%s(%u): InjectNewSuspendedProcess raised a native exception for child %lu; "
        L"failing open (leaving the process uninjected but running).",
        GetFunctionName(),
        GetRequestIdentifier(),
        lpProcessInformation->dwProcessId);

    // Do not call into Hookshot again in this process: the fault may have interrupted it while
    // it held internal state. Later direct-CreateProcessAsUserW children will take the normal pass-through path.
    cpiwInjectionDisabledAfterFault.store(true, std::memory_order_release);
    ResumeChildIfCallerExpectedRunning(
        lpProcessInformation, callerRequestedSuspended, GetFunctionName(), GetRequestIdentifier());
    SetLastError(lastError);
    return TRUE;
  }

  if (false == injectionError.empty())
  {
    Infra::Message::OutputFormatted(
        Infra::Message::ESeverity::Warning,
        L"%s(%u): Failed to inject suspended child process %lu: \"%.*s\". Failing open (uninjected).",
        GetFunctionName(),
        GetRequestIdentifier(),
        lpProcessInformation->dwProcessId,
        static_cast<int>(injectionError.length()),
        injectionError.data());

    // A reported injection failure is not known to be recoverable in the target: Hookshot may
    // already have half-installed its payload. Retrying on every child launched by the parent
    // turns one damaged child into a CPU-consuming spawn storm (the AcroCEF fault repeated the
    // same error hundreds of times). Latch this process into the same fail-open state used for
    // an SEH fault so later children are passed through untouched.
    cpiwInjectionDisabledAfterFault.store(true, std::memory_order_release);

    // Keep the child alive. Killing it here turns a recoverable failed injection into an
    // application-visible crash/restart loop. The failure may leave that child unredirected, but
    // process creation still succeeds and the normal caller semantics remain intact.
    ResumeChildIfCallerExpectedRunning(
        lpProcessInformation, callerRequestedSuspended, GetFunctionName(), GetRequestIdentifier());
    SetLastError(lastError);
    return TRUE;
  }

  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s(%u): Injected suspended child process %lu successfully.",
      GetFunctionName(),
      GetRequestIdentifier(),
      lpProcessInformation->dwProcessId);

  // Only resume a process the caller expected to be running. A caller that requested
  // CREATE_SUSPENDED still gets a suspended (now injected) process.
  ResumeChildIfCallerExpectedRunning(
      lpProcessInformation, callerRequestedSuspended, GetFunctionName(), GetRequestIdentifier());

  SetLastError(lastError);
  return TRUE;
}

HINSTANCE Pathwinder::Hooks::DynamicHook_ShellExecuteA::Hook(
    HWND hwnd,
    LPCSTR lpOperation,
    LPCSTR lpFile,
    LPCSTR lpParameters,
    LPCSTR lpDirectory,
    INT nShowCmd)
{
  std::optional<std::string> fileReplacement;
  std::optional<std::string> parametersReplacement;
  std::optional<std::string> directoryReplacement;

  if (nullptr != lpFile)
  {
    fileReplacement = LookupRedirectedAnsiPath(lpFile);

    if (true == fileReplacement.has_value())
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"%s: Redirecting shell target from \"%s\" to \"%s\".",
          GetFunctionName(),
          lpFile,
          fileReplacement->c_str());

      lpFile = fileReplacement->c_str();
    }
  }

  if (nullptr != lpParameters)
  {
    parametersReplacement =
        RewriteEmbeddedAnsiPaths(lpParameters, GetFunctionName(), GetRequestIdentifier());

    if (true == parametersReplacement.has_value())
    {
      lpParameters = parametersReplacement->c_str();
    }
  }

  if (nullptr != lpDirectory)
  {
    directoryReplacement = LookupRedirectedAnsiPath(lpDirectory);

    if (true == directoryReplacement.has_value())
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"%s: Redirecting shell directory from \"%s\" to \"%s\".",
          GetFunctionName(),
          lpDirectory,
          directoryReplacement->c_str());

      lpDirectory = directoryReplacement->c_str();
    }
  }

  return Original(hwnd, lpOperation, lpFile, lpParameters, lpDirectory, nShowCmd);
}

HINSTANCE Pathwinder::Hooks::DynamicHook_ShellExecuteW::Hook(
    HWND hwnd,
    LPCWSTR lpOperation,
    LPCWSTR lpFile,
    LPCWSTR lpParameters,
    LPCWSTR lpDirectory,
    INT nShowCmd)
{
  std::optional<std::wstring> fileReplacement;
  std::optional<std::wstring> parametersReplacement;
  std::optional<std::wstring> directoryReplacement;

  // Diagnostic: record every shell handoff attempt so the exact arguments can be inspected.
  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s: Entry with file \"%s\", parameters \"%s\", directory \"%s\".",
      GetFunctionName(),
      (nullptr != lpFile) ? lpFile : L"<null>",
      (nullptr != lpParameters) ? lpParameters : L"<null>",
      (nullptr != lpDirectory) ? lpDirectory : L"<null>");

  if (nullptr != lpFile)
  {
    fileReplacement = LookupRedirectedTargetPath(lpFile);

    if (true == fileReplacement.has_value())
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"%s: Redirecting shell target from \"%s\" to \"%s\".",
          GetFunctionName(),
          lpFile,
          fileReplacement->c_str());

      lpFile = fileReplacement->c_str();
    }
  }

  if (nullptr != lpParameters)
  {
    bool unusedFirstTokenRedirected = false;

    parametersReplacement = RewriteEmbeddedPaths(
        lpParameters, GetFunctionName(), GetRequestIdentifier(), unusedFirstTokenRedirected);

    if (true == parametersReplacement.has_value())
    {
      lpParameters = parametersReplacement->c_str();
    }
  }

  if (nullptr != lpDirectory)
  {
    directoryReplacement = LookupRedirectedTargetPath(lpDirectory);

    if (true == directoryReplacement.has_value())
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"%s: Redirecting shell directory from \"%s\" to \"%s\".",
          GetFunctionName(),
          lpDirectory,
          directoryReplacement->c_str());

      lpDirectory = directoryReplacement->c_str();
    }
  }

  return Original(hwnd, lpOperation, lpFile, lpParameters, lpDirectory, nShowCmd);
}

BOOL Pathwinder::Hooks::DynamicHook_ShellExecuteExA::Hook(SHELLEXECUTEINFOA* pExecInfo)
{
  if (nullptr == pExecInfo) return Original(pExecInfo);

  // The shell consumes the arguments during the call, so the caller's own strings are swapped
  // temporarily and restored afterwards. The redirection therefore stays internal and the caller
  // keeps seeing the origin-drive path it supplied.
  const LPCSTR originalFile = pExecInfo->lpFile;
  const LPCSTR originalParameters = pExecInfo->lpParameters;
  const LPCSTR originalDirectory = pExecInfo->lpDirectory;

  std::optional<std::string> fileReplacement;
  std::optional<std::string> parametersReplacement;
  std::optional<std::string> directoryReplacement;

  if (nullptr != pExecInfo->lpFile)
  {
    fileReplacement = LookupRedirectedAnsiPath(pExecInfo->lpFile);

    if (true == fileReplacement.has_value())
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"%s: Redirecting shell target from \"%s\" to \"%s\".",
          GetFunctionName(),
          pExecInfo->lpFile,
          fileReplacement->c_str());

      pExecInfo->lpFile = fileReplacement->c_str();
    }
  }

  if (nullptr != pExecInfo->lpParameters)
  {
    parametersReplacement = RewriteEmbeddedAnsiPaths(
        pExecInfo->lpParameters, GetFunctionName(), GetRequestIdentifier());

    if (true == parametersReplacement.has_value())
    {
      pExecInfo->lpParameters = parametersReplacement->c_str();
    }
  }

  if (nullptr != pExecInfo->lpDirectory)
  {
    directoryReplacement = LookupRedirectedAnsiPath(pExecInfo->lpDirectory);

    if (true == directoryReplacement.has_value())
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"%s: Redirecting shell directory from \"%s\" to \"%s\".",
          GetFunctionName(),
          pExecInfo->lpDirectory,
          directoryReplacement->c_str());

      pExecInfo->lpDirectory = directoryReplacement->c_str();
    }
  }

  const BOOL callSucceeded = Original(pExecInfo);

  pExecInfo->lpFile = originalFile;
  pExecInfo->lpParameters = originalParameters;
  pExecInfo->lpDirectory = originalDirectory;

  return callSucceeded;
}

BOOL Pathwinder::Hooks::DynamicHook_ShellExecuteExW::Hook(SHELLEXECUTEINFOW* pExecInfo)
{
  if (nullptr == pExecInfo) return Original(pExecInfo);

  // The shell consumes the arguments during the call, so the caller's own strings are swapped
  // temporarily and restored afterwards. The redirection therefore stays internal and the caller
  // keeps seeing the origin-drive path it supplied.
  const LPCWSTR originalFile = pExecInfo->lpFile;
  const LPCWSTR originalParameters = pExecInfo->lpParameters;
  const LPCWSTR originalDirectory = pExecInfo->lpDirectory;

  // Diagnostic: record every shell handoff attempt so the exact arguments can be inspected.
  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s: Entry with mask=0x%08X, file \"%s\", parameters \"%s\", directory \"%s\", idList=%s.",
      GetFunctionName(),
      static_cast<unsigned int>(pExecInfo->fMask),
      (nullptr != originalFile) ? originalFile : L"<null>",
      (nullptr != originalParameters) ? originalParameters : L"<null>",
      (nullptr != originalDirectory) ? originalDirectory : L"<null>",
      (nullptr != pExecInfo->lpIDList) ? L"<present>" : L"<null>");

  std::optional<std::wstring> fileReplacement;
  std::optional<std::wstring> parametersReplacement;
  std::optional<std::wstring> directoryReplacement;

  if (nullptr != pExecInfo->lpFile)
  {
    fileReplacement = LookupRedirectedTargetPath(pExecInfo->lpFile);

    if (true == fileReplacement.has_value())
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"%s: Redirecting shell target from \"%s\" to \"%s\".",
          GetFunctionName(),
          pExecInfo->lpFile,
          fileReplacement->c_str());

      pExecInfo->lpFile = fileReplacement->c_str();
    }
  }

  if (nullptr != pExecInfo->lpParameters)
  {
    bool unusedFirstTokenRedirected = false;

    parametersReplacement = RewriteEmbeddedPaths(
        pExecInfo->lpParameters,
        GetFunctionName(),
        GetRequestIdentifier(),
        unusedFirstTokenRedirected);

    if (true == parametersReplacement.has_value())
    {
      pExecInfo->lpParameters = parametersReplacement->c_str();
    }
  }

  if (nullptr != pExecInfo->lpDirectory)
  {
    directoryReplacement = LookupRedirectedTargetPath(pExecInfo->lpDirectory);

    if (true == directoryReplacement.has_value())
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"%s: Redirecting shell directory from \"%s\" to \"%s\".",
          GetFunctionName(),
          pExecInfo->lpDirectory,
          directoryReplacement->c_str());

      pExecInfo->lpDirectory = directoryReplacement->c_str();
    }
  }

  const BOOL callSucceeded = Original(pExecInfo);

  pExecInfo->lpFile = originalFile;
  pExecInfo->lpParameters = originalParameters;
  pExecInfo->lpDirectory = originalDirectory;

  return callSucceeded;
}

HRESULT Pathwinder::Hooks::DynamicHook_SHCreateItemFromParsingName::Hook(
    PCWSTR pszPath, IBindCtx* pbc, REFIID riid, void** ppv)
{
  // Diagnostic: record every shell item creation so the exact path can be inspected.
  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s: Entry with path \"%s\".",
      GetFunctionName(),
      (nullptr != pszPath) ? pszPath : L"<null>");

  std::optional<std::wstring> pathReplacement;

  if (nullptr != pszPath)
  {
    // The resulting shell item is used outside of this process, so it has to be created from the
    // redirected path; an item built from an origin-drive path points at a location that does not
    // exist for Explorer and for any application the shell starts.
    pathReplacement = LookupRedirectedTargetPath(pszPath);

    if (true == pathReplacement.has_value())
    {
      Infra::Message::OutputFormatted(
          Infra::Message::ESeverity::Info,
          L"%s: Redirecting shell item path from \"%s\" to \"%s\".",
          GetFunctionName(),
          pszPath,
          pathReplacement->c_str());

      pszPath = pathReplacement->c_str();
    }
  }

  return Original(pszPath, pbc, riid, ppv);
}

HRESULT Pathwinder::Hooks::DynamicHook_SHOpenFolderAndSelectItems::Hook(
    PCIDLIST_ABSOLUTE pidlFolder, UINT cidl, PCUITEMID_CHILD_ARRAY apidl, DWORD dwFlags)
{
  std::optional<std::wstring> folderReplacement;
  std::wstring originalFolderPath;

  // Diagnostic: record every shell reveal attempt so the exact arguments can be inspected.
  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s: Entry with folder=%s, cidl=%u, flags=0x%08X.",
      GetFunctionName(),
      (nullptr != pidlFolder) ? L"<present>" : L"<null>",
      static_cast<unsigned int>(cidl),
      static_cast<unsigned int>(dwFlags));

  if (nullptr != pidlFolder)
  {
    // A shell identifier that does not refer to a file system location (a virtual folder, for
    // example) has no path to redirect and is passed through untouched.
    wchar_t folderPath[MAX_PATH];
    const DWORD lastError = GetLastError();

    if (FALSE != SHGetPathFromIDListW(pidlFolder, folderPath))
    {
      originalFolderPath.assign(folderPath);
      folderReplacement = LookupRedirectedTargetPath(originalFolderPath);
    }

    SetLastError(lastError);
  }

  if (false == folderReplacement.has_value())
  {
    return Original(pidlFolder, cidl, apidl, dwFlags);
  }

  // Child identifiers are relative to the folder, and redirection rules preserve the directory
  // hierarchy, so the children keep resolving correctly inside the redirected folder.
  PIDLIST_ABSOLUTE redirectedPidlFolder = ILCreateFromPathW(folderReplacement->c_str());

  if (nullptr == redirectedPidlFolder)
  {
    return Original(pidlFolder, cidl, apidl, dwFlags);
  }

  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s: Redirecting shell folder from \"%s\" to \"%s\".",
      GetFunctionName(),
      originalFolderPath.c_str(),
      folderReplacement->c_str());

  const HRESULT result = Original(redirectedPidlFolder, cidl, apidl, dwFlags);

  ILFree(redirectedPidlFolder);

  return result;
}

HRESULT Pathwinder::Hooks::DynamicHook_SHParseDisplayName::Hook(
    PCWSTR pszName, IBindCtx* pbc, PIDLIST_ABSOLUTE* ppidl, SFGAOF sfgaoIn, SFGAOF* psfgaoOut)
{
  if (nullptr == pszName) return Original(pszName, pbc, ppidl, sfgaoIn, psfgaoOut);

  // The identifier produced here is consumed by Explorer and by any application the shell starts,
  // neither of which is redirected, so it has to refer to the redirected location.
  std::optional<std::wstring> pathReplacement = LookupRedirectedTargetPath(pszName);

  if (true == pathReplacement.has_value())
  {
    Infra::Message::OutputFormatted(
        Infra::Message::ESeverity::Info,
        L"%s: Redirecting shell namespace path from \"%s\" to \"%s\".",
        GetFunctionName(),
        pszName,
        pathReplacement->c_str());

    pszName = pathReplacement->c_str();
  }

  const HRESULT result = Original(pszName, pbc, ppidl, sfgaoIn, psfgaoOut);

  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s: Parsed \"%s\" with bind context %s, result 0x%08X.",
      GetFunctionName(),
      pszName,
      (nullptr != pbc) ? L"present" : L"null",
      static_cast<unsigned int>(result));

  // A name that is not a full path is resolved by the shell against the folder carried by the bind
  // context, so the identifier can end up referring to an origin-drive location even though the
  // name itself was never a path. The identifier is what leaves this process, so it has to be
  // re-created from the redirected location to keep both sides of the handoff on the same file.
  if ((S_OK == result) && (nullptr != ppidl) && (nullptr != *ppidl))
  {
    wchar_t parsedPathBuffer[1024];

    if (FALSE != SHGetPathFromIDListW(*ppidl, parsedPathBuffer))
    {
      std::optional<std::wstring> parsedPathReplacement =
          LookupRedirectedTargetPath(parsedPathBuffer);

      if (true == parsedPathReplacement.has_value())
      {
        Infra::Message::OutputFormatted(
            Infra::Message::ESeverity::Info,
            L"%s: Redirecting parsed shell identifier from \"%s\" to \"%s\".",
            GetFunctionName(),
            parsedPathBuffer,
            parsedPathReplacement->c_str());

        ILFree(*ppidl);
        *ppidl = nullptr;

        return Original(parsedPathReplacement->c_str(), nullptr, ppidl, sfgaoIn, psfgaoOut);
      }
    }
  }

  return result;
}

PIDLIST_ABSOLUTE Pathwinder::Hooks::DynamicHook_ILCreateFromPathW::Hook(PCWSTR pszPath)
{
  if (nullptr == pszPath) return Original(pszPath);

  // Diagnostic: record every identifier creation so the exact path can be inspected.
  Infra::Message::OutputFormatted(
      Infra::Message::ESeverity::Info,
      L"%s: Entry with path \"%s\".",
      GetFunctionName(),
      pszPath);

  // Same boundary as SHParseDisplayName: the identifier leaves this process and is interpreted by
  // a component that sees the real filesystem.
  std::optional<std::wstring> pathReplacement = LookupRedirectedTargetPath(pszPath);

  if (true == pathReplacement.has_value())
  {
    Infra::Message::OutputFormatted(
        Infra::Message::ESeverity::Info,
        L"%s: Redirecting shell identifier path from \"%s\" to \"%s\".",
        GetFunctionName(),
        pszPath,
        pathReplacement->c_str());

    pszPath = pathReplacement->c_str();
  }

  return Original(pszPath);
}

/// Determines if the specified string is an absolute drive-letter path, which is the only form
/// that takes part in redirection.
/// @param [in] path Path to check.
/// @return `true` if the path begins with a drive letter and a directory separator, `false`
/// otherwise.
static bool IsAbsoluteDriveLetterPath(std::wstring_view path)
{
  return ((path.size() >= 3) && (0 != iswalpha(path[0])) && (L':' == path[1]) &&
          ((L'\\' == path[2]) || (L'/' == path[2])));
}

/// Builds a string that removes the Windows namespace prefix that internally associated paths
/// carry, leaving a plain absolute path.
/// @param [in] path Path to convert, possibly prefixed.
/// @return Path without a Windows namespace prefix.
static std::wstring_view StripWindowsNamespacePrefix(std::wstring_view path)
{
  path.remove_prefix(Pathwinder::Strings::PathGetWindowsNamespacePrefix(path).length());
  return path;
}

DWORD Pathwinder::Hooks::DynamicHook_GetFinalPathNameByHandleW::Hook(
    HANDLE hFile, LPWSTR lpszFilePath, DWORD cchFilePath, DWORD dwFlags)
{
  const DWORD callResult = Original(hFile, lpszFilePath, cchFilePath, dwFlags);

  // Handles opened through the file hooks are stored together with both the path that the
  // application asked for and the path that was actually opened. Only the second one leaking
  // out of this process is a problem, so handles without a difference are passed through.
  const std::optional<Pathwinder::OpenHandleStore::SHandleDataView> handleData =
      OpenHandleStoreInstance().GetDataForHandle(hFile);

  if (false == handleData.has_value()) return callResult;
  if (handleData->associatedPath == handleData->realOpenedPath) return callResult;

  const std::wstring_view associatedPath =
      StripWindowsNamespacePrefix(handleData->associatedPath);

  // The requested form is part of the result, and only the DOS form can be produced from the
  // associated path alone: a volume identifier or an NT device name would require information
  // about the origin volume that is not available here.
  if (0 != (dwFlags & (VOLUME_NAME_GUID | VOLUME_NAME_NT))) return callResult;

  std::wstring replacement;

  if (0 != (dwFlags & VOLUME_NAME_NONE))
  {
    // Without a volume name the result starts at the root directory, so the drive letter and
    // the colon are dropped and the separator is retained.
    replacement.assign(associatedPath.substr(2));
  }
  else
  {
    // The DOS form carries the Windows namespace prefix, which is what the associated path
    // already uses internally, just written differently.
    replacement.append(L"\\\\?\\");
    replacement.append(associatedPath.substr(0, 2));
    replacement.append(associatedPath.substr(2));
  }

  // The caller is expected to retry with a larger buffer, whose required size is reported here.
  if ((nullptr == lpszFilePath) || (cchFilePath <= replacement.length()))
    return static_cast<DWORD>(replacement.length() + 1);

  wmemcpy(lpszFilePath, replacement.data(), replacement.length());
  lpszFilePath[replacement.length()] = L'\0';

  return static_cast<DWORD>(replacement.length());
}

BOOL Pathwinder::Hooks::DynamicHook_GetVolumePathNameW::Hook(
    LPCWSTR lpszFileName, LPWSTR lpszVolumePathName, DWORD cchBufferLength)
{
  const DWORD callerLastError = GetLastError();

  const BOOL callResult = Original(lpszFileName, lpszVolumePathName, cchBufferLength);
  const DWORD callLastError = GetLastError();

  if ((nullptr == lpszFileName) || (false == IsAbsoluteDriveLetterPath(lpszFileName)))
  {
    SetLastError(callLastError);
    return callResult;
  }

  const std::optional<std::wstring> redirectedPath = LookupRedirectedTargetPath(lpszFileName);

  if (false == redirectedPath.has_value())
  {
    SetLastError(callLastError);
    return callResult;
  }

  // The file lives on the origin drive as far as this process is concerned, so the volume that
  // contains it is the origin volume and not the one that actually stores the data.
  std::wstring originVolumeRoot(lpszFileName, 3);

  if (L'/' == originVolumeRoot[2]) originVolumeRoot[2] = L'\\';

  if ((nullptr == lpszVolumePathName) || (cchBufferLength <= originVolumeRoot.length()))
  {
    SetLastError(ERROR_INSUFFICIENT_BUFFER);
    return FALSE;
  }

  wmemcpy(lpszVolumePathName, originVolumeRoot.data(), originVolumeRoot.length());
  lpszVolumePathName[originVolumeRoot.length()] = L'\0';

  SetLastError(callerLastError);

  return TRUE;
}
