using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace PathwinderMgt.Services
{
    /// <summary>
    /// 管理器本地滚动日志：安装目录 logs\manager-yyyyMMdd.log，保留最近 7 天。
    /// 与 FileLogger（同目录 logs\manager.log）写入同一文件夹，便于用户在一处排查；
    /// 安装目录不可写（如装在 Program Files）时自动回退到 %LOCALAPPDATA%\PathwinderManager\logs。
    /// 线程安全；写入失败静默（日志不能影响主流程）。
    /// </summary>
    public static class Log
    {
        /// <summary>日志保留天数。</summary>
        private const int RetainDays = 7;

        private static readonly object Sync = new();
        private static readonly string DirPath = ResolveDirPath();

        /// <summary>上次清理过期日志的日期（每天最多扫一次目录）。</summary>
        private static DateTime _lastPruneDate = DateTime.MinValue;

        public static string Dir => DirPath;

        /// <summary>解析日志目录：优先安装目录 logs\，写不进去才回退到 %LOCALAPPDATA%。</summary>
        private static string ResolveDirPath()
        {
            try
            {
                string dir = AppPaths.LogDir;
                Directory.CreateDirectory(dir);
                // 用探针文件确认真的可写：装在 Program Files 时目录存在但只读
                string probe = Path.Combine(dir, ".logwtest");
                File.WriteAllText(probe, string.Empty);
                try { File.Delete(probe); } catch { }
                return dir;
            }
            catch
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PathwinderManager", "logs");
            }
        }

        /// <summary>当天日志文件路径。</summary>
        public static string CurrentFile => Path.Combine(DirPath, $"manager-{DateTime.Now:yyyyMMdd}.log");

        public static void Info(string message) => Write("INFO", message);
        public static void Warn(string message) => Write("WARN", message);
        public static void Error(string message) => Write("ERROR", message);

        private static void Write(string level, string message)
        {
            lock (Sync)
            {
                try
                {
                    Directory.CreateDirectory(DirPath);
                    PruneOldFiles();
                    File.AppendAllText(CurrentFile,
                        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {message}{Environment.NewLine}");
                }
                catch
                {
                    // 日志写入失败不影响功能
                }
            }
        }

        /// <summary>删除超过保留天数的日志（每天只扫一次目录）。</summary>
        private static void PruneOldFiles()
        {
            if (_lastPruneDate.Date == DateTime.Today) return;
            _lastPruneDate = DateTime.Today;
            DateTime deadline = DateTime.Today.AddDays(-RetainDays);
            try
            {
                foreach (string file in Directory.GetFiles(DirPath, "manager-*.log"))
                {
                    try
                    {
                        if (File.GetLastWriteTime(file) < deadline) File.Delete(file);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// 导出诊断包：本地日志 + 安装目录日志 + 桌面 Hookshot/Pathwinder 日志 + config.json + 版本信息。
    /// config.json 内没有敏感字段（路径、显示名、规则），无需脱敏。
    /// </summary>
    public static class DiagnosticPackage
    {
        public static void Export(string zipPath)
        {
            string staging = Path.Combine(Path.GetTempPath(), "PathwinderDiag-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                // 合并后 Log.Dir 通常就是安装目录，避免同一批文件被打两份
                if (!string.Equals(Log.Dir, AppPaths.LogDir, StringComparison.OrdinalIgnoreCase))
                    CopyDirectory(Log.Dir, Path.Combine(staging, "logs"));
                CopyDirectory(AppPaths.LogDir, Path.Combine(staging, "install-logs"));
                CopyDesktopLogs(staging);
                if (File.Exists(AppPaths.ConfigPath))
                    File.Copy(AppPaths.ConfigPath, Path.Combine(staging, "config.json"), true);
                File.WriteAllText(Path.Combine(staging, "version.txt"), BuildVersionText(), Encoding.UTF8);

                if (File.Exists(zipPath)) File.Delete(zipPath);
                ZipFile.CreateFromDirectory(staging, zipPath);
            }
            finally
            {
                try { Directory.Delete(staging, true); } catch { }
            }
        }

        /// <summary>版本与环境信息（便于判断问题是否与内核版本相关）。</summary>
        private static string BuildVersionText()
        {
            var sb = new StringBuilder();
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            sb.AppendLine($"Manager: {(ver == null ? "unknown" : $"{ver.Major}.{ver.Minor}.{ver.Build}")}");
            var payload = PayloadManager.ReadVersion();
            sb.AppendLine($"Payload Hookshot: {payload?.Hookshot ?? "unknown"}");
            sb.AppendLine($"Payload Pathwinder: {payload?.Pathwinder ?? "unknown"}");
            sb.AppendLine($"OS: {Environment.OSVersion}");
            sb.AppendLine($"OSArchitecture: {Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE")}");
            sb.AppendLine($"Language: {Loc.Current}");
            sb.AppendLine($"Theme: {(ThemeManager.IsDark ? "Dark" : "Light")}");
            sb.AppendLine($"ExportedAt: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            return sb.ToString();
        }

        /// <summary>复制 Hookshot/Pathwinder 日志；允许读取仍在写入的日志，单个失败不影响整包导出。
        /// 新路径：安装目录 logs/hookshot/；兼容旧版本：也扫 realDesktop。</summary>
        private static void CopyDesktopLogs(string staging)
        {
            string target = Path.Combine(staging, "hookshot-logs");
            try { Directory.CreateDirectory(target); } catch { return; }

            var dirs = new List<string>();
            if (Directory.Exists(AppPaths.HookshotLogDir)) dirs.Add(AppPaths.HookshotLogDir);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (Directory.Exists(desktop)) dirs.Add(desktop);

            foreach (string dir in dirs)
            foreach (string pattern in new[] { "Hookshot_*.log", "Pathwinder_*.log" })
            {
                foreach (string file in Directory.GetFiles(dir, pattern))
                {
                    try
                    {
                        using var source = new FileStream(
                            file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var destination = new FileStream(
                            Path.Combine(target, Path.GetFileName(file)), FileMode.Create, FileAccess.Write, FileShare.None);
                        source.CopyTo(destination);
                    }
                    catch { }
                }
            }
        }

        private static void CopyDirectory(string source, string target)
        {
            if (!Directory.Exists(source)) return;
            try { Directory.CreateDirectory(target); } catch { return; }
            try
            {
                foreach (string file in Directory.GetFiles(source))
                {
                    try { File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true); } catch { }
                }
            }
            catch
            {
                // 目录不可读时跳过，诊断包其余内容照常导出
            }
        }
    }
}
