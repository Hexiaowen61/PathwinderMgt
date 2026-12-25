using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PathwinderMgt.Models;

namespace PathwinderMgt.Services
{
    // ===================== 错误码（文档第 10 节）=====================

    public enum PwCode
    {
        WorkspaceLocked = 1,    // PW001 工作区目录被占用
        HardLinkFailed = 2,     // PW002 硬链接创建失败
        ShortcutRewrite = 3,    // PW003 快捷方式改写失败
        IniWrite = 4,           // PW004 INI 写入失败
        BackupRestore = 5,      // PW005 备份恢复失败
        NoPermission = 6,       // PW006 无权限
        PeDetectFailed = 7,     // PW007 位数检测失败
        Arm64Unsupported = 8,   // PW008 ARM64 不支持
        RuleInvalid = 9,        // PW009 规则校验失败
        ConfigCorrupted = 10    // PW010 config.json 损坏
    }

    public class PwException : Exception
    {
        public PwCode Code { get; }
        public PwException(PwCode code, string detail) : base(detail) => Code = code;

        public string UserMessage => ErrorMessages.Text(Code, Message);
    }

    public static class ErrorMessages
    {
        public static string Text(PwCode code, string detail = null)
        {
            string baseText = code switch
            {
                PwCode.WorkspaceLocked => Loc.T("L_Err_WorkspaceLocked"),
                PwCode.HardLinkFailed => Loc.T("L_Err_HardLinkFailed"),
                PwCode.ShortcutRewrite => Loc.T("L_Err_ShortcutRewrite"),
                PwCode.IniWrite => Loc.T("L_Err_IniWrite"),
                PwCode.BackupRestore => Loc.T("L_Err_BackupRestore"),
                PwCode.NoPermission => Loc.T("L_Err_NoPermission"),
                PwCode.PeDetectFailed => Loc.T("L_Err_PeDetectFailed"),
                PwCode.Arm64Unsupported => Loc.T("L_Err_Arm64Unsupported"),
                PwCode.RuleInvalid => Loc.T("L_Err_RuleInvalid"),
                PwCode.ConfigCorrupted => Loc.T("L_Err_ConfigCorrupted"),
                _ => Loc.T("L_Err_Unknown")
            };
            return string.IsNullOrEmpty(detail) ? baseText : Loc.T("L_Err_WithDetail", baseText, detail);
        }
    }

    // ===================== Win32 互操作 =====================

    internal static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFileW(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
            uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetFileInformationByHandle(IntPtr hFile, out ByHandleFileInformation lpFileInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        /// <summary>替换目标文件。与 MoveFileEx + MOVEFILE_REPLACE_EXISTING 的关键区别：
        /// ReplaceFile 不需要先 DeleteFile 目标，因此目标即使被其他进程 LoadLibrary 映射也能成功。
        /// 这是 Windows 专为"替换正在被使用的文件"设计的 API。</summary>
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReplaceFile(
            string lpReplacedFileName,
            string lpReplacementFileName,
            IntPtr lpBackupFileName,
            int dwReplaceFlags,
            IntPtr lpExclude,
            IntPtr lpReserved);

        public const int ReplaceFileIgnoreMergeErrors = 0x00000002;
        public const int ReplaceFileIgnoreAclErrors  = 0x00000004;

        public const long InvalidHandleValue = -1;
        public const uint FileReadAttributes = 0x0080;
        public const uint FileShareRead = 0x00000001;
        public const uint FileShareWrite = 0x00000002;
        public const uint FileShareDelete = 0x00000004;
        public const uint OpenExisting = 3;
        public const uint FileFlagBackupSemantics = 0x02000000;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    /// <summary>文件硬链接身份：卷序列号 + 文件索引（文档 5.3.1 断链检测）</summary>
    internal readonly struct FileIdentity : IEquatable<FileIdentity>
    {
        public uint Volume { get; }
        public long Index { get; }

        public FileIdentity(uint volume, long index) { Volume = volume; Index = index; }

        public bool Equals(FileIdentity other) => Volume == other.Volume && Index == other.Index;
        public override bool Equals(object obj) => obj is FileIdentity other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Volume, Index);
    }

    // ===================== PE 位数检测（文档 4.3）=====================

    public static class PeDetector
    {
        public const string X86 = "x86";
        public const string X64 = "x64";
        public const string Arm64 = "arm64";
        public const string Unknown = "unknown";

        /// <summary>读 PE 头 Machine 字段：0x014c=x86，0x8664=x64，0xAA64=arm64；无法判定返回 unknown。</summary>
        public static string Detect(string exePath)
        {
            try
            {
                using var fs = File.OpenRead(exePath);
                using var br = new BinaryReader(fs);
                if (fs.Length < 0x40) return Unknown;
                fs.Position = 0x3C;
                int peOffset = br.ReadInt32();
                if (peOffset <= 0 || peOffset + 6 > fs.Length) return Unknown;
                fs.Position = peOffset + 4; // 跳过 "PE\0\0"
                ushort machine = br.ReadUInt16();
                return machine switch
                {
                    0x014C => X86,
                    0x8664 => X64,
                    0xAA64 => Arm64,
                    _ => Unknown
                };
            }
            catch
            {
                return Unknown;
            }
        }
    }

    // ===================== 硬链接（文档 4.1 / 5.3.1）=====================

    public static class HardLinkHelper
    {
        /// <summary>创建硬链接；失败抛 PW002。调用方负责处理"目标已存在且被占用"的情况（ReplaceWithHardLink 有 4 次退避重试）。</summary>
        public static void Create(string source, string target)
        {
            if (!File.Exists(source))
                throw new PwException(PwCode.HardLinkFailed, $"payload 中缺少源文件：{Path.GetFileName(source)}");
            // 注意：不在这里 File.Delete(target) —— 交给 ReplaceWithHardLink 用 File.Move(new, old, overwrite:true)
            // 原子覆盖，避免"删了之后 CreateHardLinkW 又失败"的空窗；并且 File.Move 的失败会进入其 4 次重试路径。
            string dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (!NativeMethods.CreateHardLinkW(target, source, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                throw new PwException(PwCode.HardLinkFailed, $"Win32 错误 {err}：{Path.GetFileName(target)}");
            }
        }

        /// <summary>读取文件（卷序列号 + 文件索引）；文件不存在返回 null。</summary>
        internal static FileIdentity? ReadIdentity(string path)
        {
            IntPtr handle = NativeMethods.CreateFileW(
                path,
                NativeMethods.FileReadAttributes,
                NativeMethods.FileShareRead | NativeMethods.FileShareWrite | NativeMethods.FileShareDelete,
                IntPtr.Zero, NativeMethods.OpenExisting,
                NativeMethods.FileFlagBackupSemantics, IntPtr.Zero);
            if ((long)handle == NativeMethods.InvalidHandleValue) return null;
            try
            {
                if (!NativeMethods.GetFileInformationByHandle(handle, out var info)) return null;
                long index = ((long)info.FileIndexHigh << 32) | info.FileIndexLow;
                return new FileIdentity(info.VolumeSerialNumber, index);
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        /// <summary>硬链接是否与真身一致（同一 FileIndex）。</summary>
        public static bool IsLinkedTo(string linkPath, string sourcePath)
        {
            var a = ReadIdentity(linkPath);
            var b = ReadIdentity(sourcePath);
            return a != null && b != null && a.Value.Equals(b.Value);
        }
    }

    // ===================== 快捷方式：自写 IShellLinkW + IPersistFile（文档第 7 节）=====================

    public static class ShortcutManager
    {
        public class ShortcutInfo
        {
            public string TargetPath = "";
            public string Arguments = "";
            public string WorkingDirectory = "";
            public string IconLocation = "";
        }

        /// <summary>
        /// 读取快捷方式（递归解析）。普通快捷方式直接取 TargetPath；
        /// 对 Shell API 无法解析的复合快捷方式（UWP 开始菜单宿主生成的"快捷方式的快捷方式"、
        /// 含虚拟 PIDL 的 MSI/UWP 链接），从 .lnk 二进制 UTF-16 内容中提取真实路径，
        /// 必要时沿 .lnk 链继续递归（最多 4 层）。
        /// </summary>
        public static ShortcutInfo Read(string lnkPath) => ReadResolved(lnkPath, 0);

        private const int MaxResolveDepth = 4;
        private static readonly HashSet<string> ExecutableExts =
            new(StringComparer.OrdinalIgnoreCase) { ".exe", ".bat", ".cmd", ".com", ".msc" };

        private static ShortcutInfo ReadResolved(string lnkPath, int depth)
        {
            var info = ReadCom(lnkPath);
            if (!string.IsNullOrWhiteSpace(info.TargetPath) || depth >= MaxResolveDepth)
                return info;

            // Shell API 取不到 TargetPath（复合/虚拟 PIDL）：扫描二进制内嵌的 UTF-16 路径
            var candidates = ScanEmbeddedPaths(lnkPath);

            // 优先沿"快捷方式 → 快捷方式"链递归（可顺带取得真实工作目录/图标/参数）
            foreach (var candidate in candidates)
            {
                if (!candidate.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(candidate, lnkPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!File.Exists(candidate)) continue;
                var inner = ReadResolved(candidate, depth + 1);
                if (string.IsNullOrWhiteSpace(inner.TargetPath)) continue;
                info.TargetPath = inner.TargetPath;
                if (string.IsNullOrWhiteSpace(info.Arguments)) info.Arguments = inner.Arguments;
                if (string.IsNullOrWhiteSpace(info.WorkingDirectory)) info.WorkingDirectory = inner.WorkingDirectory;
                if (string.IsNullOrWhiteSpace(info.IconLocation)) info.IconLocation = inner.IconLocation;
                return info;
            }

            // 否则取内嵌的可执行文件路径
            foreach (var candidate in candidates)
            {
                string ext = Path.GetExtension(candidate);
                if (!ExecutableExts.Contains(ext) || !File.Exists(candidate)) continue;
                info.TargetPath = candidate;
                if (string.IsNullOrWhiteSpace(info.WorkingDirectory))
                    info.WorkingDirectory = Path.GetDirectoryName(candidate);
                return info;
            }

            return info;
        }

        /// <summary>
        /// 从 .lnk 二进制中提取 UTF-16LE 明文盘符路径（按出现顺序去重）。
        /// PIDL 段中的字符串可能落在奇数偏移，必须按奇/偶两种对齐各解码一次，否则会错位成乱码。
        /// </summary>
        private static List<string> ScanEmbeddedPaths(string lnkPath)
        {
            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                byte[] bytes = File.ReadAllBytes(lnkPath);
                for (int offset = 0; offset <= 1; offset++)
                {
                    if (offset >= bytes.Length) continue;
                    string text = Encoding.Unicode.GetString(bytes, offset, bytes.Length - offset);
                    foreach (Match m in Regex.Matches(text, @"[A-Za-z]:\\[^\u0000-\u001F\*""<>|?]{2,260}"))
                    {
                        string v = m.Value.TrimEnd().TrimEnd(' ', '.');
                        if (v.Length < 4 || seen.Contains(v)) continue;
                        seen.Add(v);
                        results.Add(v);
                    }
                }
            }
            catch { /* 读取失败时返回空列表，由调用方按"无目标"处理 */ }
            return results;
        }

        private static ShortcutInfo ReadCom(string lnkPath)
        {
            var link = CreateLink();
            try
            {
                ((IPersistFile)link).Load(lnkPath, 0);
                TryResolve(link);

                var pathSb = new StringBuilder(4096);
                var argsSb = new StringBuilder(4096);
                var dirSb = new StringBuilder(4096);
                var iconSb = new StringBuilder(4096);
                var ffd = new Win32FindData();

                ((IShellLinkW)link).GetPath(pathSb, pathSb.Capacity, ref ffd, 0);
                ((IShellLinkW)link).GetArguments(argsSb, argsSb.Capacity);
                ((IShellLinkW)link).GetWorkingDirectory(dirSb, dirSb.Capacity);
                ((IShellLinkW)link).GetIconLocation(iconSb, iconSb.Capacity, out _);

                return new ShortcutInfo
                {
                    TargetPath = pathSb.ToString(),
                    Arguments = argsSb.ToString(),
                    WorkingDirectory = dirSb.ToString(),
                    IconLocation = iconSb.ToString()
                };
            }
            finally
            {
                Marshal.ReleaseComObject(link);
            }
        }

        public static void Write(string lnkPath, ShortcutInfo info)
        {
            var link = CreateLink();
            try
            {
                var sl = (IShellLinkW)link;
                sl.SetPath(info.TargetPath);
                sl.SetArguments(info.Arguments ?? "");
                sl.SetWorkingDirectory(info.WorkingDirectory ?? "");
                if (!string.IsNullOrEmpty(info.IconLocation))
                {
                    // IconLocation 形如 "C:\path\app.exe,0"
                    int comma = info.IconLocation.LastIndexOf(',');
                    string iconPath = comma > 0 ? info.IconLocation.Substring(0, comma) : info.IconLocation;
                    int iconIndex = comma > 0 && int.TryParse(info.IconLocation.Substring(comma + 1), out var idx) ? idx : 0;
                    sl.SetIconLocation(iconPath, iconIndex);
                }
                ((IPersistFile)link).Save(lnkPath, true);
            }
            catch (PwException) { throw; }
            catch (Exception ex)
            {
                throw new PwException(PwCode.ShortcutRewrite, ex.Message);
            }
            finally
            {
                Marshal.ReleaseComObject(link);
            }
        }

        /// <summary>为 exe 创建快捷方式（拖入 exe 时在桌面生成，文档 5.1.1）</summary>
        public static void CreateFromExe(string lnkPath, string exePath, string arguments = "", string workingDir = "")
        {
            string dir = Path.GetDirectoryName(lnkPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            Write(lnkPath, new ShortcutInfo
            {
                TargetPath = exePath,
                Arguments = arguments,
                WorkingDirectory = string.IsNullOrEmpty(workingDir) ? Path.GetDirectoryName(exePath) : workingDir
            });
        }

        /// <summary>
        /// 判断快捷方式是否已含 Pathwinder 指令：TargetPath 位于 runtime\ 下，文件名为 Hookshot.32/64.exe，
        /// 其父目录名即程序 ID（文档 5.1.1）。
        /// </summary>
        public static bool IsManaged(string lnkPath, string runtimeRoot, out string programId)
        {
            programId = null;
            try
            {
                var info = Read(lnkPath);
                if (string.IsNullOrEmpty(info.TargetPath) || !File.Exists(info.TargetPath)) return false; // 断链先不算受管
                string name = Path.GetFileName(info.TargetPath);
                if (!name.Equals("Hookshot.32.exe", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("Hookshot.64.exe", StringComparison.OrdinalIgnoreCase)) return false;

                string targetDir = Path.GetFullPath(Path.GetDirectoryName(info.TargetPath));
                string root = Path.GetFullPath(runtimeRoot).TrimEnd(Path.DirectorySeparatorChar);
                if (!targetDir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return false;

                string hash = Path.GetFileName(targetDir);
                if (string.IsNullOrEmpty(hash)) return false;
                programId = hash;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static object CreateLink() => new ShellLinkCoclass();

        private static void TryResolve(object link)
        {
            try { ((IShellLinkW)link).Resolve(IntPtr.Zero, SlrNoUi); } catch { }
        }

        private const uint SlrNoUi = 0x00000001;

        // ---- COM 声明 ----

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        internal class ShellLinkCoclass { }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        internal struct Win32FindData
        {
            public uint FileAttributes;
            public long CreationTime;
            public long LastAccessTime;
            public long LastWriteTime;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint Reserved0;
            public uint Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string FileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateFileName;
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
        internal interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch,
                         ref Win32FindData pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out ushort pwHotkey);
            void SetHotkey(ushort wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010B-0000-0000-C000-000000000046")]
        internal interface IPersistFile
        {
            void GetClassID(out Guid pClassID);
            void IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
        }
    }

    // ===================== 快捷方式恢复（独立工具，不涉及主列表与配置）=====================

    /// <summary>
    /// 把受管快捷方式还原为普通快捷方式：解析原程序路径与参数，在桌面生成去前缀的 .lnk 并删除旧文件。
    /// 识别规则：目标指向 runtime\Hookshot（IsManaged），或文件名以当前前缀/旧版 [PW] 前缀开头
    /// （后者覆盖 Hookshot 目标断链的场景）。纯文件操作，不读写 config.json。
    /// </summary>
    public static class ShortcutRestorer
    {
        public sealed class RestoreResult
        {
            public bool Ok { get; init; }
            public string NewPath { get; init; }
            public string Error { get; init; }
            public string Warning { get; init; }
        }

        public static RestoreResult Restore(string lnkPath, string prefix)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(lnkPath) || !File.Exists(lnkPath))
                    return Fail("文件不存在");
                if (!string.Equals(Path.GetExtension(lnkPath), ".lnk", StringComparison.OrdinalIgnoreCase))
                    return Fail("不是快捷方式（.lnk）文件");

                var info = ShortcutManager.Read(lnkPath);
                string fileName = Path.GetFileNameWithoutExtension(lnkPath);
                bool managedByTarget = ShortcutManager.IsManaged(lnkPath, AppPaths.RuntimeRoot, out _);
                if (!managedByTarget && !FileNameHasPrefix(fileName, prefix))
                    return Fail("非受管快捷方式（目标未指向 Hookshot 且文件名无前缀）");

                // 受管参数格式为 "原exe" 原参数；仅文件名带前缀而内容未被改写时，目标本身就是原程序
                string exe = ExtractFirstQuoted(info.Arguments, out string restArgs);
                if (string.IsNullOrEmpty(exe))
                {
                    if (!managedByTarget && !string.IsNullOrEmpty(info.TargetPath))
                    {
                        exe = info.TargetPath;
                        restArgs = "";
                    }
                    else
                        return Fail("无法从快捷方式解析原程序路径");
                }

                // 输出到桌面（不覆盖同名文件，避免误伤无关快捷方式）
                string baseName = StripPrefix(fileName, prefix);
                string newPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), baseName + ".lnk");
                if (File.Exists(newPath))
                    return Fail($"桌面已存在同名快捷方式：{baseName}.lnk");

                ShortcutManager.Write(newPath, new ShortcutManager.ShortcutInfo
                {
                    TargetPath = exe,
                    Arguments = restArgs,
                    WorkingDirectory = info.WorkingDirectory,
                    IconLocation = info.IconLocation
                });

                string warning = null;
                try { File.Delete(lnkPath); }
                catch (Exception ex) { warning = $"旧文件删除失败（可手动删除）：{ex.Message}"; }

                return new RestoreResult { Ok = true, NewPath = newPath, Warning = warning };
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        private static RestoreResult Fail(string error) =>
            new() { Ok = false, Error = error };

        private static bool FileNameHasPrefix(string name, string prefix) =>
            (!string.IsNullOrEmpty(prefix) && name.StartsWith(prefix, StringComparison.Ordinal)) ||
            name.StartsWith(ConfigManager.LegacyPrefix, StringComparison.Ordinal);

        private static string StripPrefix(string name, string prefix)
        {
            if (!string.IsNullOrEmpty(prefix) && name.StartsWith(prefix, StringComparison.Ordinal))
                name = name.Substring(prefix.Length);
            else if (name.StartsWith(ConfigManager.LegacyPrefix, StringComparison.Ordinal))
                name = name.Substring(ConfigManager.LegacyPrefix.Length);
            return name.Trim();
        }

        /// <summary>提取参数首段引号内容（原 exe 路径），其余作为 rest 返回；无引号段返回空串。</summary>
        private static string ExtractFirstQuoted(string arguments, out string rest)
        {
            rest = "";
            if (string.IsNullOrWhiteSpace(arguments)) return "";
            arguments = arguments.Trim();
            if (arguments[0] != '"') return "";
            int end = arguments.IndexOf('"', 1);
            if (end < 0) return "";
            rest = arguments.Substring(end + 1).Trim();
            return arguments.Substring(1, end - 1);
        }
    }

    // ===================== 规则校验（文档 5.2.4 / 1.3）=====================

    public static class RuleValidator
    {
        public static string Validate(Rule r)
        {
            if (string.IsNullOrWhiteSpace(r.Name)) return Loc.T("L_Rule_NameRequired");
            if (string.IsNullOrWhiteSpace(r.OriginDirectory)) return Loc.T("L_Rule_OriginRequired", r.Name);
            if (!Path.IsPathRooted(r.OriginDirectory)) return Loc.T("L_Rule_OriginAbsolute", r.Name);
            if (r.OriginDirectory.TrimEnd('\\').Equals(Path.GetPathRoot(r.OriginDirectory)?.TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))
                return Loc.T("L_Rule_OriginRoot", r.Name);
            // 排除规则只校验源目录：不校验目标目录/模式/通配（ini 中不写这些键）
            if (r.Exclude) return null;
            if (string.IsNullOrWhiteSpace(r.TargetDirectory)) return Loc.T("L_Rule_TargetRequired", r.Name);
            if (!Path.IsPathRooted(r.TargetDirectory)) return Loc.T("L_Rule_TargetAbsolute", r.Name);
            if (r.TargetDirectory.TrimEnd('\\').Equals(Path.GetPathRoot(r.TargetDirectory)?.TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))
                return Loc.T("L_Rule_TargetRoot", r.Name);
            if (r.FilePatterns != null)
            {
                foreach (var p in r.FilePatterns)
                {
                    if (p != null && p.Contains('\\'))
                        return Loc.T("L_Rule_PatternNoSlash", r.Name, p);
                }
            }
            return null;
        }

        /// <summary>校验同一 INI 内的规则集：名称唯一(大小写敏感)、Origin 不重复、Target 互不嵌套、Target≠任何 Origin。排除规则只校验源目录。</summary>
        public static string ValidateList(List<Rule> rules)
        {
            var names = new HashSet<string>(StringComparer.Ordinal); // 规则名大小写敏感
            var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targets = new List<string>();

            for (int i = 0; i < rules.Count; i++)
            {
                var r = rules[i];
                string err = Validate(r);
                if (err != null) return err;

                if (!names.Add(r.Name.Trim())) return Loc.T("L_Rule_DuplicateName", r.Name);
                if (!origins.Add(r.OriginDirectory.TrimEnd('\\')))
                    return Loc.T("L_Rule_DuplicateOrigin", r.Name);

                // 排除规则：只参与源目录重复校验，不参与目标目录重复/嵌套校验。
                // 源目录不存在不判错：引擎支持该状态，且用户常在程序首次运行前就预先配置。
                if (r.Exclude) continue;

                for (int j = 0; j < targets.Count; j++)
                {
                    if (IsNested(r.TargetDirectory, targets[j]))
                        return Loc.T("L_Rule_NestedTarget", r.Name);
                }
                foreach (var o in origins)
                {
                    if (r.TargetDirectory.TrimEnd('\\').Equals(o, StringComparison.OrdinalIgnoreCase))
                        return Loc.T("L_Rule_TargetIsOrigin", r.Name);
                }
                targets.Add(r.TargetDirectory.TrimEnd('\\'));
            }
            return null;
        }

        /// <summary>
        /// 逐字段校验（规则编辑即时提示用）：返回各输入框对应的错误文案，空串表示该字段无错。
        /// <paramref name="others"/> 为同一规则集里的其它规则（不含当前编辑项）。
        /// </summary>
        public static RuleFieldErrors ValidateFields(Rule r, IEnumerable<Rule> others)
        {
            var result = new RuleFieldErrors();
            var rest = others?.ToList() ?? new List<Rule>();

            if (string.IsNullOrWhiteSpace(r.Name))
                result.Name = Loc.T("L_Rule_NameRequired");
            else if (rest.Any(o => string.Equals(o.Name?.Trim(), r.Name.Trim(), StringComparison.Ordinal)))
                result.Name = Loc.T("L_Rule_DuplicateName", r.Name.Trim());

            if (string.IsNullOrWhiteSpace(r.OriginDirectory))
            {
                result.Origin = Loc.T("L_Rule_OriginRequired", r.Name);
            }
            else if (!Path.IsPathRooted(r.OriginDirectory))
            {
                result.Origin = Loc.T("L_Rule_OriginAbsolute", r.Name);
            }
            else if (r.OriginDirectory.TrimEnd('\\').Equals(Path.GetPathRoot(r.OriginDirectory)?.TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))
            {
                result.Origin = Loc.T("L_Rule_OriginRoot", r.Name);
            }
            else if (!Directory.Exists(r.OriginDirectory))
            {
                // 源目录不存在是引擎明确支持的合法状态：FilesystemDirectorBuilder 的约束是
                // “要么不存在，要么是真实目录”，只有“存在但不是文件夹”才会在加载时被拒绝。
                // 因此不存在只给黄色提醒（不阻断保存），存在但不是文件夹才判错。
                if (File.Exists(r.OriginDirectory.TrimEnd('\\')))
                    result.Origin = Loc.T("L_Rule_OriginIsFile", r.Name);
                else
                    result.OriginWarning = Loc.T("L_Rule_OriginMissingWarn");
            }
            else if (rest.Any(o => string.Equals(o.OriginDirectory?.TrimEnd('\\'),
                r.OriginDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
            {
                result.Origin = Loc.T("L_Rule_DuplicateOrigin", r.Name);
            }

            // 排除规则不需要目标目录
            if (r.Exclude) return result;

            if (string.IsNullOrWhiteSpace(r.TargetDirectory))
            {
                result.Target = Loc.T("L_Rule_TargetRequired", r.Name);
                return result;
            }
            if (!Path.IsPathRooted(r.TargetDirectory))
            {
                result.Target = Loc.T("L_Rule_TargetAbsolute", r.Name);
                return result;
            }
            if (r.TargetDirectory.TrimEnd('\\').Equals(Path.GetPathRoot(r.TargetDirectory)?.TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))
            {
                result.Target = Loc.T("L_Rule_TargetRoot", r.Name);
                return result;
            }
            string target = r.TargetDirectory.TrimEnd('\\');
            foreach (var o in rest)
            {
                // 与其它规则的目标目录重复或存在祖先/后代关系（双向检查）
                if (!string.IsNullOrWhiteSpace(o.TargetDirectory) && !o.Exclude)
                {
                    string other = o.TargetDirectory.TrimEnd('\\');
                    if (IsNested(target, other) || IsNested(other, target))
                    {
                        result.Target = Loc.T("L_Rule_NestedTarget", r.Name);
                        return result;
                    }
                }
                if (string.Equals(o.OriginDirectory?.TrimEnd('\\'), target, StringComparison.OrdinalIgnoreCase))
                {
                    result.Target = Loc.T("L_Rule_TargetIsOrigin", r.Name);
                    return result;
                }
            }
            return result;
        }

        /// <summary>b 是否为 a 本身或 a 的祖先目录（大小写不敏感）。</summary>
        public static bool IsNested(string a, string b)
        {
            a = a.TrimEnd('\\');
            b = b.TrimEnd('\\');
            if (a.Equals(b, StringComparison.OrdinalIgnoreCase)) return true;
            return a.StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase);
        }
    }

    // ===================== 清空源目录（释放源盘空间）=====================

    /// <summary>清空前的源目录快照：顶层条目名用于与目标目录比对差异。</summary>
    public class SourceSnapshot
    {
        public List<string> TopLevel { get; } = new List<string>();
        public long FileCount { get; set; }
        public long Bytes { get; set; }
        /// <summary>达到统计上限后停止统计，文件数与体积只是下限值。</summary>
        public bool Truncated { get; set; }
    }

    /// <summary>删除源目录的执行结果。</summary>
    public class DeleteResult
    {
        /// <summary>源目录文件夹是否已从原位置消失。</summary>
        public bool DirectoryRemoved { get; set; }
        /// <summary>是否已成功移入回收站（可从回收站还原）。</summary>
        public bool Recycled { get; set; }
        /// <summary>失败原因（Recycled 为 false 时有效）。</summary>
        public string Error { get; set; }
    }

    /// <summary>
    /// 「删除源目录」的结构守卫与执行。重定向生效后源目录中的数据通常是冗余的，
    /// 但用户可能选中很高级的目录（如 C:\Users），误删会破坏系统数据，
    /// 因此执行前必须先通过守卫，并由调用方做二次确认。删除走回收站，可随时还原。
    /// </summary>
    public static class OriginCleaner
    {
        /// <summary>单次统计的文件数上限：防止在超大目录上统计耗时过长。</summary>
        private const int MaxCountedEntries = 200000;

        /// <summary>
        /// 清空前检查：返回 null 表示允许清空，否则返回拒绝原因（已本地化）。
        /// <paramref name="allRules"/> 应包含当前规则在内的全部规则（含列表中的草稿）。
        /// </summary>
        public static string BlockReason(Rule rule, IEnumerable<Rule> allRules)
        {
            string origin = Normalize(rule?.OriginDirectory);
            if (rule == null || origin.Length == 0) return Loc.T("L_Clean_NotExist");
            if (rule.Exclude) return Loc.T("L_Clean_BlockExclude");
            if (!Directory.Exists(origin)) return Loc.T("L_Clean_NotExist");

            // 盘符根（含 UNC 根）
            if (string.Equals(origin, Normalize(Path.GetPathRoot(origin)), StringComparison.OrdinalIgnoreCase))
                return Loc.T("L_Clean_BlockRoot");

            // 系统与用户目录本身，以及它们的任何上级（C:\Users 由此命中用户主目录的上级）
            foreach (string protectedDir in ProtectedDirectories())
            {
                if (IsSameOrAncestor(origin, protectedDir))
                    return Loc.T("L_Clean_BlockProtected", protectedDir);
            }

            // 管理器自身安装目录：清空会破坏程序本体
            if (IsSameOrAncestor(origin, AppPaths.AppDir) || IsSameOrAncestor(AppPaths.AppDir, origin))
                return Loc.T("L_Clean_BlockInstall", AppPaths.AppDir);

            var rules = allRules?.Where(r => r != null).ToList() ?? new List<Rule>();

            // 是其它规则的源目录或其上级：会连带清掉别的规则的数据来源。
            // 源目录与自身相同时也视为「自己」，否则草稿副本会被误判成另一条规则。
            string ownOrigin = Normalize(rule.OriginDirectory);
            foreach (var other in rules)
            {
                if (ReferenceEquals(other, rule)) continue;
                string otherOrigin = Normalize(other.OriginDirectory);
                if (otherOrigin.Length == 0) continue;
                if (string.Equals(otherOrigin, ownOrigin, StringComparison.OrdinalIgnoreCase)) continue;
                if (IsSameOrAncestor(origin, otherOrigin))
                    return Loc.T("L_Clean_BlockOtherOrigin", other.Name, otherOrigin);
            }

            // 任何规则（含本条）的目标目录位于源目录内部时，清空会把重定向数据一起删掉
            foreach (var other in rules)
            {
                if (other.Exclude) continue;
                string target = Normalize(other.TargetDirectory);
                if (target.Length == 0) continue;
                if (IsSameOrAncestor(origin, target))
                    return Loc.T("L_Clean_BlockTarget", other.Name, target);
            }

            return null;
        }

        /// <summary>
        /// 统计源目录的顶层条目名、文件数与总体积（重解析点不进入，超上限即停止）。
        /// 传入 <paramref name="cancellationToken"/> 时可在遍历中随时中止（用户关掉确认框即取消）。
        /// </summary>
        public static SourceSnapshot Measure(string directory, CancellationToken cancellationToken = default)
        {
            var snapshot = new SourceSnapshot();
            string dir = Normalize(directory);
            if (dir.Length == 0 || !Directory.Exists(dir)) return snapshot;

            try
            {
                foreach (var info in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    snapshot.TopLevel.Add(info.Name);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* 权限不足时按空列表处理，实际删除阶段会逐项报错 */ }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                // 跳过 junction/符号链接：既不统计到别的盘上，也不会形成目录环
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            try
            {
                foreach (var info in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (info is FileInfo file)
                    {
                        snapshot.FileCount++;
                        snapshot.Bytes += file.Length;
                    }
                    if (snapshot.FileCount >= MaxCountedEntries)
                    {
                        snapshot.Truncated = true;
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* 常见于访问被拒绝，已统计部分照常返回 */ }

            return snapshot;
        }

        /// <summary>返回只存在于源目录、目标目录里没有的顶层条目（清空后会彻底丢失）。</summary>
        public static List<string> MissingInTarget(SourceSnapshot snapshot, string targetDirectory)
        {
            var missing = new List<string>();
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string target = Normalize(targetDirectory);
            if (target.Length > 0 && Directory.Exists(target))
            {
                try
                {
                    foreach (var info in new DirectoryInfo(target).EnumerateFileSystemInfos())
                        existing.Add(info.Name);
                }
                catch { /* 读不到目标目录时按“目标为空”处理，让用户看到全部差异 */ }
            }
            foreach (string name in snapshot?.TopLevel ?? new List<string>())
            {
                if (!existing.Contains(name)) missing.Add(name);
            }
            return missing;
        }

        /// <summary>
        /// 把源目录整体移入回收站（可从回收站还原），不做永久删除。
        /// 回收站不可用或文件被占用时直接失败并返回原因，绝不退化成永久删除。
        /// </summary>
        public static DeleteResult DeleteOrigin(string directory)
        {
            var result = new DeleteResult();
            string dir = Normalize(directory);
            if (dir.Length == 0 || !Directory.Exists(dir)) return result;

            // SHFileOperation 要求 STA 线程；放在独立 STA 线程里跑，避免阻塞 UI 线程
            int shieldResult = 0;
            var worker = new Thread(() => shieldResult = RecycleOnce(dir));
            worker.SetApartmentState(ApartmentState.STA);
            worker.IsBackground = true;
            worker.Start();
            worker.Join();

            if (shieldResult == 0)
            {
                result.DirectoryRemoved = !Directory.Exists(dir);
                result.Recycled = result.DirectoryRemoved;
                if (!result.DirectoryRemoved) result.Error = Loc.T("L_Clean_StillPresent");
                return result;
            }

            result.Error = DescribeShellError(shieldResult);
            return result;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCTW
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            public int fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        private const uint FO_DELETE = 0x0003;

        /// <summary>允许撤销＝移入回收站。</summary>
        private const ushort FOF_ALLOWUNDO = 0x0040;

        /// <summary>不显示进度框（本程序已用遮罩提示）。</summary>
        private const ushort FOF_SILENT = 0x0004;

        /// <summary>不弹系统错误框，错误码由本程序翻译后提示。</summary>
        private const ushort FOF_NOERRORUI = 0x0400;

        /// <summary>
        /// 若某项无法进入回收站、即将被永久删除，则弹系统警告让用户决定。
        /// 该标志优先于“全部确认”，确保绝不静默永久删除。
        /// </summary>
        private const ushort FOF_WANTNUKEWARNING = 0x4000;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
        private static extern int SHFileOperation(ref SHFILEOPSTRUCTW lpFileOp);

        /// <summary>调用 Shell 把单个路径移入回收站；返回 0 表示成功。</summary>
        private static int RecycleOnce(string path)
        {
            var operation = new SHFILEOPSTRUCTW
            {
                wFunc = FO_DELETE,
                // pFrom 必须是双 null 结尾的多字符串
                pFrom = path + "\0\0",
                fFlags = FOF_ALLOWUNDO | FOF_SILENT | FOF_NOERRORUI | FOF_WANTNUKEWARNING
            };
            try
            {
                return SHFileOperation(ref operation);
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>把 Shell 的 DE_* 错误码翻译成可读原因。</summary>
        private static string DescribeShellError(int code)
        {
            switch (code)
            {
                case 0x71: return Loc.T("L_Clean_ErrSameFile");
                case 0x74: return Loc.T("L_Clean_ErrRoot");
                case 0x75: return Loc.T("L_Clean_ErrCancelled");
                case 0x78: return Loc.T("L_Clean_ErrAccessDenied");
                case 0x7C: return Loc.T("L_Clean_ErrInvalid");
                case 0x81: return Loc.T("L_Clean_ErrNameTooLong");
                default: return Loc.T("L_Clean_ErrGeneric", "0x" + code.ToString("X"));
            }
        }

        /// <summary>系统与用户目录清单：它们本身及其上级都不允许清空。</summary>
        private static IEnumerable<string> ProtectedDirectories()
        {
            var folders = new[]
            {
                Environment.SpecialFolder.Windows,
                Environment.SpecialFolder.System,
                Environment.SpecialFolder.SystemX86,
                Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.CommonProgramFiles,
                Environment.SpecialFolder.CommonProgramFilesX86,
                Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolder.Desktop,
                Environment.SpecialFolder.DesktopDirectory,
                Environment.SpecialFolder.MyDocuments,
                Environment.SpecialFolder.MyMusic,
                Environment.SpecialFolder.MyPictures,
                Environment.SpecialFolder.MyVideos,
                Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.CommonDocuments,
                Environment.SpecialFolder.CommonDesktopDirectory,
                Environment.SpecialFolder.StartMenu,
                Environment.SpecialFolder.CommonStartMenu,
                Environment.SpecialFolder.Startup,
                Environment.SpecialFolder.CommonStartup,
                Environment.SpecialFolder.Favorites,
                Environment.SpecialFolder.Templates,
                Environment.SpecialFolder.CommonTemplates,
                Environment.SpecialFolder.SendTo,
                Environment.SpecialFolder.Recent,
                Environment.SpecialFolder.InternetCache,
                Environment.SpecialFolder.Cookies,
                Environment.SpecialFolder.History,
                Environment.SpecialFolder.Fonts,
            };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in folders)
            {
                string path = null;
                try { path = Environment.GetFolderPath(folder); } catch { }
                path = Normalize(path);
                if (path.Length > 0 && seen.Add(path)) yield return path;
            }
        }

        /// <summary>
        /// 规范化路径：展开为绝对路径。盘符根统一带上反斜杠（<c>D:\</c>），
        /// 否则 <c>D:</c> 会被 Path 相关 API 当成「D 盘当前目录」而解析到别处。
        /// </summary>
        private static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            string p = path.Trim();
            try
            {
                if (p.Length == 2 && p[1] == ':') p += "\\";
                p = Path.GetFullPath(p);
            }
            catch { }
            p = p.TrimEnd('\\');
            return p.Length == 2 && p[1] == ':' ? p + "\\" : p;
        }

        /// <summary>ancestor 是否为 descendant 本身或其上级目录（大小写不敏感）。</summary>
        private static bool IsSameOrAncestor(string ancestor, string descendant)
        {
            string a = Normalize(ancestor);
            string d = Normalize(descendant);
            if (a.Length == 0 || d.Length == 0) return false;
            if (string.Equals(a, d, StringComparison.OrdinalIgnoreCase)) return true;
            string prefix = a.EndsWith("\\") ? a : a + "\\";
            return d.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>规则编辑的逐字段错误文案（字段为 null/空串表示该字段无错）。</summary>
    public class RuleFieldErrors
    {
        public string Name { get; set; }
        public string Origin { get; set; }
        public string Target { get; set; }

        /// <summary>黄色提醒（不阻断保存）：例如源目录不存在，属于引擎支持的合法状态。</summary>
        public string OriginWarning { get; set; }

        public bool HasError =>
            !string.IsNullOrEmpty(Name) || !string.IsNullOrEmpty(Origin) || !string.IsNullOrEmpty(Target);
    }

    // ===================== Pathwinder.ini（文档 5.2.3）=====================

    public static class IniWriter
    {
        public const int MaxCpiwExcludeSubstringLength = 256;

        /// <summary>校验一条 CPIW 子进程命令行排除子串。换行/控制字符会破坏 ini 的行结构，必须拒绝。</summary>
        public static bool TryNormalizeCpiwExcludeSubstring(string value, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrWhiteSpace(value)) return false;
            string candidate = value.Trim();
            if (candidate.Length > MaxCpiwExcludeSubstringLength) return false;
            foreach (char c in candidate)
                if (char.IsControl(c)) return false;
            normalized = candidate;
            return true;
        }

        /// <summary>过滤无效值、去首尾空白并按大小写不敏感去重，供生成器与配置迁移共用。</summary>
        public static List<string> NormalizeCpiwExcludeSubstrings(IEnumerable<string> values)
        {
            var result = new List<string>();
            if (values == null) return result;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in values)
            {
                if (!TryNormalizeCpiwExcludeSubstring(raw, out string value)) continue;
                if (seen.Add(value)) result.Add(value);
            }
            return result;
        }

        /// <param name="redirectMode">程序级重定向模式（ProgramEntry.RedirectMode*），规则未设独立模式时使用；Simple 省略该行（内核缺省即 Simple）。</param>
        /// <param name="virtualDevice">虚拟设备指纹配置；非 null 且 Enabled=true 时在 ini 中追加 [VirtualDevice] 节。</param>
        /// <param name="cpiwEnabled">是否启用 CPIW 强注入钩子；true 时在 ini 中追加 [ChildProcessInjection] 节。</param>
        /// <param name="cpiwExcludes">CPIW 子进程命令行排除子串；逐条写成 ExcludeSubstring 行。</param>
        public static void Write(string iniPath, List<Rule> rules, string redirectMode,
            VirtualDeviceSettings virtualDevice = null, bool diagnosticLogEnabled = false,
            bool cpiwEnabled = false, List<string> cpiwExcludes = null,
            bool cauEnabled = false, List<string> cauExcludes = null)
        {
            try
            {
                File.WriteAllText(iniPath, Build(rules, redirectMode, virtualDevice, diagnosticLogEnabled,
                    cpiwEnabled, cpiwExcludes, cauEnabled, cauExcludes));
            }
            catch (Exception ex)
            {
                Log.Error($"写入 ini 失败：{iniPath}：{ex.Message}");
                throw new PwException(PwCode.IniWrite, ex.Message);
            }
        }

        /// <summary>生成 ini 文本（写入与实际内容比对/诊断共用同一份生成逻辑）。</summary>
        public static string Build(List<Rule> rules, string redirectMode,
            VirtualDeviceSettings virtualDevice = null, bool diagnosticLogEnabled = false,
            bool cpiwEnabled = false, List<string> cpiwExcludes = null,
            bool cauEnabled = false, List<string> cauExcludes = null)
        {
            var sb = new StringBuilder();
            if (diagnosticLogEnabled)
            {
                sb.AppendLine("LogLevel = 5");
                sb.AppendLine();
            }
            if (rules != null)
            {
                foreach (var r in rules)
                {
                    // 停用的规则只保留在列表中，不写入 ini，因此对该程序不生效
                    if (!r.Enabled) continue;
                    sb.AppendLine($"[FilesystemRule:{Sanitize(r.Name)}]");
                    sb.AppendLine($"OriginDirectory = {r.OriginDirectory.Trim()}");
                    // 排除规则：只写源目录与 Exclude = true，不写目标/模式/通配（表示该目录直通、不重定向）
                    if (r.Exclude)
                    {
                        sb.AppendLine("Exclude = true");
                        sb.AppendLine();
                        continue;
                    }
                    // 规则级独立模式（自定义）优先，否则跟随程序级；Simple 省略该行，与上游默认配置兼容
                    string modeLine = (r.RedirectMode ?? redirectMode) switch
                    {
                        ProgramEntry.RedirectModeSimplePro => "RedirectMode = Simple Pro",
                        ProgramEntry.RedirectModeOverlay => "RedirectMode = Overlay",
                        _ => null
                    };
                    sb.AppendLine($"TargetDirectory = {r.TargetDirectory.Trim()}");
                    if (modeLine != null) sb.AppendLine(modeLine);
                    if (r.FilePatterns != null)
                    {
                        foreach (var p in r.FilePatterns)
                        {
                            if (!string.IsNullOrWhiteSpace(p))
                                sb.AppendLine($"FilePattern = {p.Trim()}");
                        }
                    }
                    sb.AppendLine();
                }
            }

            // 虚拟设备指纹配置：启用且至少一项非空时写出节
            if (virtualDevice != null && virtualDevice.Enabled && !virtualDevice.IsAllEmpty)
            {
                sb.AppendLine("[VirtualDevice]");
                if (!string.IsNullOrWhiteSpace(virtualDevice.MachineGuid))
                    sb.AppendLine($"MachineGuid = {virtualDevice.MachineGuid.Trim()}");
                if (!string.IsNullOrWhiteSpace(virtualDevice.ComputerName))
                    sb.AppendLine($"ComputerName = {virtualDevice.ComputerName.Trim()}");
                if (!string.IsNullOrWhiteSpace(virtualDevice.MacAddress))
                    sb.AppendLine($"MacAddress = {virtualDevice.MacAddress.Trim()}");
                if (!string.IsNullOrWhiteSpace(virtualDevice.DiskSerial))
                    sb.AppendLine($"DiskSerial = {virtualDevice.DiskSerial.Trim()}");
                if (!string.IsNullOrWhiteSpace(virtualDevice.Domain))
                    sb.AppendLine($"Domain = {virtualDevice.Domain.Trim()}");
                sb.AppendLine();
            }

            // CPIW 强注入钩子配置：仅启用时写出。启用时始终写 Enabled = true，
            // 并把每条排除子串写成一行 ExcludeSubstring（内核按大小写无关子串匹配）。
            if (cpiwEnabled)
            {
                sb.AppendLine("[ChildProcessInjection]");
                sb.AppendLine("Enabled = true");
                if (cpiwExcludes != null)
                {
                    foreach (var ex in NormalizeCpiwExcludeSubstrings(cpiwExcludes))
                        sb.AppendLine($"ExcludeSubstring = {ex}");
                }
                sb.AppendLine();
            }

            // Independent non-CPIW CreateProcessAsUserW injection hook. Only written when its own
            // switch is enabled; it never affects the ChildProcessInjection section above.
            if (cauEnabled)
            {
                sb.AppendLine("[CreateProcessAsUserInjection]");
                sb.AppendLine("Enabled = true");
                if (cauExcludes != null)
                {
                    foreach (var ex in NormalizeCpiwExcludeSubstrings(cauExcludes))
                        sb.AppendLine($"ExcludeSubstring = {ex}");
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }

        private static readonly char[] InvalidSectionChars = { '[', ']', '\r', '\n' };

        /// <summary>替换 INI section 名中的非法字符（[ ] 回车 换行），单次遍历避免多次字符串分配。</summary>
        private static string Sanitize(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append(Array.IndexOf(InvalidSectionChars, c) >= 0 ? '_' : c);
            return sb.ToString();
        }
    }

    // ===================== 检查更新（GitHub Releases）=====================

    /// <summary>Release 附件（安装包）：下载地址、文件名与字节数。</summary>
    public sealed class UpdateAsset
    {
        public string Name { get; init; }
        public string Url { get; init; }
        public long Size { get; init; }
    }

    /// <summary>
    /// 简易 SemVer 版本号：Major.Minor.Patch[-PreRelease]。
    /// 比较规则遵循 SemVer 2.0：数字段相同的情况下，无后缀（正式版）> 有后缀（预发布），
    /// 都有后缀时按字典序比较（alpha &lt; beta &lt; rc）。这样测试版能正确识别同数字段的正式版为「更新」。
    /// </summary>
    public sealed class SemVer : IComparable<SemVer>
    {
        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }
        /// <summary>预发布后缀（如 "beta" / "rc"）；正式版为 null。</summary>
        public string PreRelease { get; }

        public SemVer(int major, int minor, int patch, string preRelease = null)
        {
            Major = major; Minor = minor; Patch = patch; PreRelease = preRelease;
        }

        public bool IsStable => string.IsNullOrEmpty(PreRelease);

        public int CompareTo(SemVer other)
        {
            if (other == null) return 1;
            int c = Major.CompareTo(other.Major); if (c != 0) return c;
            c = Minor.CompareTo(other.Minor); if (c != 0) return c;
            c = Patch.CompareTo(other.Patch); if (c != 0) return c;

            // 数字段相同：正式版（无后缀）> 预发布（有后缀）
            if (IsStable && !other.IsStable) return 1;
            if (!IsStable && other.IsStable) return -1;
            // 都无后缀：相等
            if (IsStable && other.IsStable) return 0;
            // 都有后缀：字典序比较
            return string.CompareOrdinal(PreRelease ?? "", other.PreRelease ?? "");
        }

        public override string ToString()
        {
            return IsStable ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{PreRelease}";
        }

        public static bool operator >(SemVer a, SemVer b) =>
            (a ?? new SemVer(0, 0, 0)).CompareTo(b) > 0;
        public static bool operator <(SemVer a, SemVer b) =>
            (a ?? new SemVer(0, 0, 0)).CompareTo(b) < 0;
        public static bool operator >=(SemVer a, SemVer b) =>
            (a ?? new SemVer(0, 0, 0)).CompareTo(b) >= 0;
        public static bool operator <=(SemVer a, SemVer b) =>
            (a ?? new SemVer(0, 0, 0)).CompareTo(b) <= 0;
    }

    /// <summary>GitHub 最新 Release 信息；Version 为 null 表示 tag 无法解析成版本号。</summary>
    public sealed class UpdateInfo
    {
        public string Tag { get; init; }
        public string Notes { get; init; }
        public string PageUrl { get; init; }
        public SemVer Version { get; init; }

        /// <summary>安装包资产（PathwinderManager_*.exe）；该 Release 没有安装包时为 null。</summary>
        public UpdateAsset Installer { get; init; }
    }

    /// <summary>
    /// 查询 GitHub 最新 Release 并解析版本号。手动「检查更新」与每日首次启动的静默检查共用，
    /// 保证两处使用同一套接口、回退逻辑与版本比较口径。
    /// </summary>
    public static class UpdateChecker
    {
        public const string ReleasesPageUrl = "https://github.com/Hexiaowen61/PathwinderMgt/releases";
        private const string ReleasesApiUrl = "https://api.github.com/repos/Hexiaowen61/PathwinderMgt/releases/latest";
        private const string ReleasesLatestUrl = "https://github.com/Hexiaowen61/PathwinderMgt/releases/latest";

        /// <summary>当前运行的管理器版本（SemVer），从 csproj 的 &lt;Version&gt; 读取名义版本号。</summary>
        public static SemVer CurrentVersion { get; } = GetCurrentVersion();

        private static SemVer GetCurrentVersion()
        {
            // 真值源是程序集的 InformationalVersion：MSBuild 由 csproj 的 <Version> 生成，
            // 会原样保留 -beta 之类的后缀（程序集名 Version 会被 CLR 剥离后缀，不能用）。
            // 以前在 publish/安装目录里读不到 csproj 就退回写死的 "1.0.9-beta" 常量，
            // 导致发布正式版后「关于」仍显示测试版，这里彻底去掉该常量。
            var asm = typeof(UpdateChecker).Assembly;
            string info = asm
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                // 去掉 SourceLink 等附加的 "+<commit>" 元数据
                int plus = info.IndexOf('+');
                if (plus >= 0) info = info.Substring(0, plus);
                var parsed = ParseVersion(info.Trim());
                if (parsed != null) return parsed;
            }

            // 开发态：csproj 与程序集同目录时直接读 <Version>
            try
            {
                string asmPath = asm.Location;
                string dir = string.IsNullOrEmpty(asmPath)
                    ? AppContext.BaseDirectory
                    : System.IO.Path.GetDirectoryName(asmPath);
                string tag = TryReadCsprojVersion(dir);
                var parsed = ParseVersion(tag);
                if (parsed != null) return parsed;
            }
            catch { /* 读取 csproj 失败时退回程序集版本号 */ }

            var v = asm.GetName().Version;
            return new SemVer(v?.Major ?? 0, v?.Minor ?? 0, v?.Build ?? 0, null);
        }

        private static string TryReadCsprojVersion(string searchDir)
        {
            // publish 输出目录里没有 csproj；调用方仅在 dev 环境下能读到。
            // 真正生效的 fallback 是上面的常量 "1.0.9-beta"，与 csproj 手动同步。
            try
            {
                string csproj = System.IO.Path.Combine(searchDir, "PathwinderMgt.csproj");
                if (!System.IO.File.Exists(csproj)) return null;
                var text = System.IO.File.ReadAllText(csproj);
                var m = System.Text.RegularExpressions.Regex.Match(text, @"<Version>([^<]+)</Version>");
                return m.Success ? m.Groups[1].Value.Trim() : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// 先走 GitHub API（可获得更新说明）；接口限流或不可用时，回退到 releases/latest 的重定向地址
        /// （不消耗 API 配额）。无法获得有效 tag 时返回 null。
        /// </summary>
        public static async Task<UpdateInfo> FetchLatestAsync()
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("PathwinderMgt");

            try
            {
                using var response = await http.GetAsync(ReleasesApiUrl);
                if (response.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var root = doc.RootElement;
                    string tag = root.TryGetProperty("tag_name", out var tagNode) ? tagNode.GetString() : null;
                    string body = root.TryGetProperty("body", out var bodyNode) ? bodyNode.GetString() ?? string.Empty : string.Empty;
                    string pageUrl = root.TryGetProperty("html_url", out var urlNode) && !string.IsNullOrWhiteSpace(urlNode.GetString())
                        ? urlNode.GetString() : ReleasesPageUrl;
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        return new UpdateInfo
                        {
                            Tag = tag,
                            Notes = body,
                            PageUrl = pageUrl,
                            Version = ParseVersion(tag),
                            Installer = ParseInstallerAsset(root)
                        };
                    }
                }
            }
            catch
            {
                // API 不可用（限流、被墙等），继续尝试下面的回退方案
            }

            using var pageResponse = await http.GetAsync(ReleasesLatestUrl);
            string finalUrl = pageResponse.RequestMessage?.RequestUri?.AbsoluteUri;
            if (!string.IsNullOrEmpty(finalUrl))
            {
                var match = Regex.Match(finalUrl, @"/releases/tag/([^/?#]+)");
                if (match.Success)
                {
                    string tag = Uri.UnescapeDataString(match.Groups[1].Value);
                    return new UpdateInfo
                    {
                        Tag = tag,
                        Notes = string.Empty,
                        PageUrl = finalUrl,
                        Version = ParseVersion(tag)
                    };
                }
            }

            return null;
        }

        /// <summary>把 "v1.2.1" / "v1.2.1-beta" / "1.2.1-rc.1" 之类的 Release tag 解析成 SemVer；无法解析时返回 null。
        /// 数字段后面连字符之后的部分为预发布后缀（去掉前导 "v" / 空格 / 第四个数字段及以后）。</summary>
        public static SemVer ParseVersion(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return null;
            var m = System.Text.RegularExpressions.Regex.Match(
                tag, @"^v?\s*(\d+)\s*\.\s*(\d+)(?:\s*\.\s*(\d+))?(?:\s*-\s*([0-9A-Za-z\.\-]+))?");
            if (!m.Success) return null;
            int major = int.Parse(m.Groups[1].Value);
            int minor = int.Parse(m.Groups[2].Value);
            int patch = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
            string pre = m.Groups[4].Success ? m.Groups[4].Value.Trim() : null;
            return new SemVer(major, minor, patch, pre);
        }

        /// <summary>
        /// 从 Release 的 assets 里挑出安装包（PathwinderManager_*.exe）。
        /// 没有安装包资产时返回 null，调用方回退为打开下载页。
        /// </summary>
        private static UpdateAsset ParseInstallerAsset(JsonElement root)
        {
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var nameNode) ? nameNode.GetString() : null;
                string url = asset.TryGetProperty("browser_download_url", out var urlNode) ? urlNode.GetString() : null;
                if (!IsInstallerName(name) || string.IsNullOrWhiteSpace(url)) continue;

                long size = asset.TryGetProperty("size", out var sizeNode) && sizeNode.TryGetInt64(out long value)
                    ? value : 0;
                return new UpdateAsset { Name = name, Url = url, Size = size };
            }
            return null;
        }

        /// <summary>安装包资产名判定：PathwinderManager_ 前缀 + .exe 后缀（大小写不敏感）。</summary>
        private static bool IsInstallerName(string name) =>
            !string.IsNullOrWhiteSpace(name) &&
            name.StartsWith("PathwinderManager_", StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    // ===================== 更新包下载（I5）=====================

    /// <summary>
    /// 后台下载安装包到 %TEMP%\PathwinderManager\update\：支持进度回调与取消，
    /// 下载完成后校验文件非空。文件名带版本号，不会覆盖正在使用的旧安装包。
    /// </summary>
    public static class UpdateDownloader
    {
        /// <summary>安装包缓存目录（每次按版本文件名区分）。</summary>
        public static string UpdateDir => Path.Combine(Path.GetTempPath(), "PathwinderManager", "update");

        /// <summary>
        /// 下载安装包并返回本地完整路径。同名文件已存在且非空时直接复用（当作上次已下载完成）。
        /// 取消或失败时抛出异常，半成品 .part 会被清理。
        /// </summary>
        public static async Task<string> DownloadAsync(UpdateAsset asset, IProgress<double> progress,
                                                      CancellationToken token)
        {
            if (asset == null || string.IsNullOrWhiteSpace(asset.Url))
                throw new InvalidOperationException("缺少安装包下载地址");

            Directory.CreateDirectory(UpdateDir);
            string fileName = SanitizeFileName(asset.Name);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "PathwinderManager_update.exe";
            string path = Path.Combine(UpdateDir, fileName);

            var existing = new FileInfo(path);
            if (existing.Exists && existing.Length > 0) return path;

            string part = path + ".part";
            try
            {
                using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("PathwinderMgt");

                using var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();

                long total = response.Content.Headers.ContentLength is long length && length > 0
                    ? length : asset.Size;

                using (var source = await response.Content.ReadAsStreamAsync(token))
                using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None,
                           81920, true))
                {
                    var buffer = new byte[81920];
                    long received = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer.AsMemory(), token)) > 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read), token);
                        received += read;
                        if (total > 0) progress?.Report(Math.Min(100.0, received * 100.0 / total));
                    }
                }

                var downloaded = new FileInfo(part);
                if (!downloaded.Exists || downloaded.Length <= 0)
                    throw new IOException("安装包为空（0 字节）");

                File.Move(part, path, true);
                progress?.Report(100.0);
                return path;
            }
            catch
            {
                // 取消或网络错误：清掉半成品，避免下次被当成已下载
                try { if (File.Exists(part)) File.Delete(part); } catch { }
                throw;
            }
        }

        /// <summary>去掉文件名中的非法字符，防止资产名带路径分隔符时写到目录外。</summary>
        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var sb = new StringBuilder(name.Length);
            foreach (char c in Path.GetFileName(name.Trim()))
                sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c);
            return sb.ToString();
        }
    }

    // ===================== 日志（文档第 9 节）=====================

    /// <summary>单文件超过 5MB 轮转为 .1/.2/.3；格式 [时间] [级别] [模块] 消息。</summary>
    public class FileLogger
    {
        private readonly string _path;
        private readonly string _module;
        private readonly object _lock = new();
        private const long MaxBytes = 5 * 1024 * 1024;
        /// <summary>每写多少条日志检查一次文件大小（避免每条都 new FileInfo 查磁盘）。</summary>
        private const int RotateCheckInterval = 50;
        private int _writeCount;

        public FileLogger(string path, string module)
        {
            _path = path;
            _module = module;
            // 目录在构造时确保一次，写入时不再重复调用 Directory.CreateDirectory
            try
            {
                string dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            catch { /* 目录创建失败时写入会被 catch 兜底，不影响主流程 */ }
        }

        public void Info(string msg) => Write("INFO", msg);
        public void Warn(string msg) => Write("WARN", msg);
        public void Error(string msg) => Write("ERROR", msg);

        private void Write(string level, string msg)
        {
            lock (_lock)
            {
                try
                {
                    // 每写 RotateCheckInterval 条才检查一次文件大小，减少磁盘元数据查询
                    if (++_writeCount >= RotateCheckInterval)
                    {
                        _writeCount = 0;
                        if (File.Exists(_path) && new FileInfo(_path).Length > MaxBytes) Rotate();
                    }
                    File.AppendAllText(_path,
                        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] [{_module}] {msg}{Environment.NewLine}");
                }
                catch { /* 日志失败不影响主流程 */ }
            }
        }

        private void Rotate()
        {
            string p1 = _path + ".1", p2 = _path + ".2", p3 = _path + ".3";
            try
            {
                if (File.Exists(p3)) File.Delete(p3);
                if (File.Exists(p2)) File.Move(p2, p3);
                if (File.Exists(p1)) File.Move(p1, p2);
                File.Move(_path, p1);
            }
            catch { }
        }
    }
}
