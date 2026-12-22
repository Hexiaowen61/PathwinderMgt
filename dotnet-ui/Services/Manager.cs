using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using PathwinderMgt.Models;

namespace PathwinderMgt.Services
{
    /// <summary>所有目录均以管理器 exe 所在目录为根推导（文档 3.3 / 第 6 节：路径不写进 config.json）。</summary>
    public static class AppPaths
    {
        public static string AppDir { get; } =
            Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory);

        public static string ConfigPath => Path.Combine(AppDir, "config.json");
        public static string PayloadDir => Path.Combine(AppDir, "payload");
        public static string RuntimeRoot => Path.Combine(AppDir, "runtime");
        public static string BackupRoot => Path.Combine(AppDir, "backups");
        public static string LogDir => Path.Combine(AppDir, "logs");
        public static string HookshotLogDir => Path.Combine(LogDir, "hookshot");
        public static string ManagerLogPath => Path.Combine(LogDir, "manager.log");
        public static string CleanupLogPath => Path.Combine(LogDir, "cleanup.log");

        public static string WorkDir(string programId) => Path.Combine(RuntimeRoot, programId);
        public static string BackupFile(string programId) => Path.Combine(BackupRoot, programId + ".lnk");

        public static void EnsureDirs()
        {
            // 单个目录创建失败不中断启动（如某子目录被占用），其余仍尽力创建
            TryCreateDir(PayloadDir);
            TryCreateDir(RuntimeRoot);
            TryCreateDir(BackupRoot);
            TryCreateDir(LogDir);
            TryCreateDir(HookshotLogDir);
        }

        private static void TryCreateDir(string dir)
        {
            try { Directory.CreateDirectory(dir); }
            catch { /* 启动日志尚未就绪，失败由后续实际写操作报错 */ }
        }

        /// <summary>管理器目录是否可写（文档 12.6：装在受保护目录时启动提示 PW006）。</summary>
        public static bool IsWritable()
        {
            try
            {
                Directory.CreateDirectory(AppDir);
                string probe = Path.Combine(AppDir, ".write-probe");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }
    }

    // ===================== config.json：原子写 + 损坏备份 + 旧格式迁移 =====================

    public static class ConfigManager
    {
        /// <summary>旧版 [PW] 前缀常量，用于剥离与启动迁移兼容。</summary>
        public const string LegacyPrefix = "[PW] ";

        public static AppConfig Load(out List<string> warnings)
        {
            warnings = new List<string>();
            if (!File.Exists(AppPaths.ConfigPath))
            {
                var fresh = new AppConfig();
                Normalize(fresh, warnings);
                return fresh;
            }

            string json;
            try { json = File.ReadAllText(AppPaths.ConfigPath); }
            catch (Exception ex)
            {
                warnings.Add($"读取 config.json 失败：{ex.Message}");
                var fresh = new AppConfig();
                Normalize(fresh, warnings);
                return fresh;
            }

            bool legacy;
            AppConfig cfg;
            try
            {
                using var doc = JsonDocument.Parse(json);
                legacy = doc.RootElement.TryGetProperty("rules", out _);
                cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts.Default) ?? new AppConfig();
                if (legacy) MigrateLegacy(cfg, doc.RootElement, warnings);
            }
            catch (Exception ex)
            {
                // PW010：损坏文件备份为 config.json.bak，从头开始
                try { File.Copy(AppPaths.ConfigPath, AppPaths.ConfigPath + ".bak", true); } catch { }
                Log.Error("读取 config.json 失败，已按空配置启动：" + ex);
                warnings.Add($"{ErrorMessages.Text(PwCode.ConfigCorrupted)}（{ex.Message}）");
                var fresh = new AppConfig();
                Normalize(fresh, warnings);
                return fresh;
            }

            Normalize(cfg, warnings);
            Log.Info($"配置加载完成：{cfg.Programs.Count} 个程序，全局规则 {cfg.GlobalRules.Count} 条");
            return cfg;
        }

        /// <summary>旧版（rules + selectedRuleId + prog_NNN）→ 新版（globalRules + useGlobalRules + SHA256 ID）。</summary>
        private static void MigrateLegacy(AppConfig cfg, JsonElement root, List<string> warnings)
        {
            cfg.GlobalRules ??= new List<Rule>();
            if (root.TryGetProperty("rules", out var rulesEl) && rulesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in rulesEl.EnumerateArray())
                {
                    var r = el.Deserialize<Rule>(JsonOpts.Default);
                    if (r == null) continue;
                    r.FilePatterns ??= new List<string>();
                    if (!string.IsNullOrWhiteSpace(r.Name) &&
                        (!string.IsNullOrWhiteSpace(r.OriginDirectory) || !string.IsNullOrWhiteSpace(r.TargetDirectory)))
                    {
                        cfg.GlobalRules.Add(r);
                    }
                }
            }
            foreach (var p in cfg.Programs)
            {
                if (!string.IsNullOrWhiteSpace(p.OriginalTarget)) p.Id = ProgramEntry.ComputeId(p.OriginalTarget);
            }
            try { File.Copy(AppPaths.ConfigPath, AppPaths.ConfigPath + ".legacy.bak", true); } catch { }
            warnings.Add("检测到旧版配置，已自动迁移（原文件备份为 config.json.legacy.bak）");
        }

        private static void Normalize(AppConfig cfg, List<string> warnings = null)
        {
            cfg.GlobalRules ??= new List<Rule>();
            cfg.Programs ??= new List<ProgramEntry>();
            cfg.PendingCleanup ??= new List<string>();
            cfg.Settings ??= new Settings();
            cfg.Settings.ShortcutPrefix = ValidatePrefix(cfg.Settings.ShortcutPrefix);
            foreach (var p in cfg.Programs) p.OverrideRules ??= new List<Rule>();
            foreach (var r in cfg.GlobalRules.Concat(cfg.Programs.SelectMany(p => p.OverrideRules)))
                r.FilePatterns ??= new List<string>();

            // CPIW 强注入：旧配置缺该字段时补默认排除项。默认关闭由属性初始化器保证。
            // 迁移：旧默认 "--type=" 过宽，会连带放行 AdobeCollabSync 的 --type=collab-renderer，
            // 导致 LocalLow\Adobe\Acrobat 同步缓存写穿；自动收窄为 --type=compute-only-renderer。
            foreach (var p in cfg.Programs)
            {
                var excludes = IniWriter.NormalizeCpiwExcludeSubstrings(p.CpiwExcludeSubstrings);
                if (excludes.Count == 0)
                    excludes.Add("--type=compute-only-renderer");
                for (int i = 0; i < excludes.Count; i++)
                    if (string.Equals(excludes[i], "--type=", StringComparison.OrdinalIgnoreCase))
                        excludes[i] = "--type=compute-only-renderer";
                // 生成器与 UI 共用同一份清洗规则：旧配置中的换行/控制字符不能写回 ini。
                p.CpiwExcludeSubstrings = IniWriter.NormalizeCpiwExcludeSubstrings(excludes);
                var cauExcludes = IniWriter.NormalizeCpiwExcludeSubstrings(p.CauExcludeSubstrings);
                if (cauExcludes.Count == 0)
                    cauExcludes.Add("--type=compute-only-renderer");
                for (int i = 0; i < cauExcludes.Count; i++)
                    if (string.Equals(cauExcludes[i], "--type=", StringComparison.OrdinalIgnoreCase))
                        cauExcludes[i] = "--type=compute-only-renderer";
                p.CauExcludeSubstrings = IniWriter.NormalizeCpiwExcludeSubstrings(cauExcludes);
            }

            // 同一目标（同 ID）被重复添加时只保留最早的一条：多条记录共用同一个工作区，
            // 后添加的那条会用它的默认规则覆盖先前的 Pathwinder.ini（表现为“添加的路径没进 ini”）。
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var duplicates = new List<string>();
            for (int i = cfg.Programs.Count - 1; i >= 0; i--)
            {
                if (!seenIds.Add(cfg.Programs[i].Id))
                {
                    duplicates.Add(cfg.Programs[i].DisplayName);
                    cfg.Programs.RemoveAt(i);
                }
            }
            if (duplicates.Count > 0)
                warnings?.Add($"检测到重复添加的程序，已合并为最早的一条：" +
                              $"{string.Join("、", duplicates)}（共 {duplicates.Count} 条重复记录），" +
                              "其工作区规则将按保留项重新写入。");

            // 数据根：已记录则沿用（改名不迁移），空值按现有规则目标/旧名称目录推断，最后回落 data\<Id>
            foreach (var p in cfg.Programs)
                if (string.IsNullOrWhiteSpace(p.DataRoot))
                    p.DataRoot = DataVolume.InferDataRoot(p);

            EnsureBuiltInRule(cfg.GlobalRules);
            // 全局规则仅存于配置（模板）：程序没有规则时自动带入一条默认规则
            foreach (var p in cfg.Programs)
                if (p.OverrideRules.Count == 0)
                    p.OverrideRules = CreateDefaultOverrideRules(cfg, p);
        }

        /// <summary>校验快捷方式前缀：剔除文件系统非法字符与控制字符，超长截断，空/全空白回退默认值。</summary>
        public static string ValidatePrefix(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
                return Settings.DefaultShortcutPrefix;
            var invalid = Path.GetInvalidFileNameChars();
            string cleaned = new string(prefix.Where(c => c >= 0x20 && Array.IndexOf(invalid, c) < 0).ToArray());
            if (cleaned.Length > Settings.MaxShortcutPrefixLength)
                cleaned = cleaned.Substring(0, Settings.MaxShortcutPrefixLength);
            return cleaned.Length == 0 ? Settings.DefaultShortcutPrefix : cleaned;
        }

        /// <summary>内置全局模板规则（规则名 Users，对应源路径 C:\Users）：用户主目录上级（C:\Users）→ 管理器目录\AppData（仅存于配置，无 UI 入口）。</summary>
        internal static Rule CreateBuiltInRule() => new()
        {
            Name = "Users",
            BuiltIn = true,
            OriginDirectory = DefaultOriginDirectory(),
            TargetDirectory = Path.Combine(AppPaths.AppDir, "AppData")
        };

        /// <summary>
        /// 全局默认源路径：用户主目录的上一级（通常即 C:\Users，按系统账户动态解析，不写死用户名）。
        /// 用户主目录解析失败或为盘符根时回退字面量 C:\Users。
        /// </summary>
        internal static string DefaultOriginDirectory()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string parent = Path.GetDirectoryName(profile?.TrimEnd('\\') ?? "");
            return string.IsNullOrEmpty(parent) || parent.Length <= 3 ? @"C:\Users" : parent;
        }

        private static void EnsureBuiltInRule(List<Rule> rules)
        {
            var template = CreateBuiltInRule();

            // 已有内置规则：旧版本源目录为 <用户主目录>\AppData，自动迁移为新的全局默认源路径（C:\Users）
            var builtIn = rules.Find(r => r.BuiltIn);
            if (builtIn != null)
            {
                string legacy = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData");
                if (string.Equals(builtIn.OriginDirectory?.TrimEnd('\\'), legacy, StringComparison.OrdinalIgnoreCase))
                    builtIn.OriginDirectory = template.OriginDirectory;
                // 旧默认规则名 AppData → Users（与源路径 C:\Users 对应）；已存在同名 Users 规则时保持原名
                if (string.Equals(builtIn.Name, "AppData", StringComparison.Ordinal) &&
                    !rules.Any(r => r != builtIn && string.Equals(r.Name, "Users", StringComparison.Ordinal)))
                    builtIn.Name = "Users";
                return;
            }

            // 用户已有同源规则（如手工迁移过的 AppData 规则）→ 直接标记为内置，避免 Origin 重复
            string origin = template.OriginDirectory.TrimEnd('\\');
            var existing = rules.Find(r => string.Equals(
                r.OriginDirectory?.TrimEnd('\\'), origin, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.BuiltIn = true;
                return;
            }

            // 规则名去重
            int n = 1;
            while (rules.Any(r => string.Equals(r.Name, template.Name, StringComparison.Ordinal)))
                template.Name = "Users" + (++n);
            rules.Insert(0, template);
        }

        /// <summary>
        /// 程序的默认规则：复制内置全局模板（Users 重定向），目标目录 =
        /// &lt;管理器 exe 所在目录&gt;\data\&lt;程序名&gt;\&lt;规则名&gt;（如 data\百度网盘\Users）；
        /// 每条规则独立子目录，避免规则之间目标重名/嵌套。路径按安装位置动态推导，不含任何固定盘符。
        /// </summary>
        internal static List<Rule> CreateDefaultOverrideRules(AppConfig cfg, ProgramEntry p)
        {
            var template = cfg.GlobalRules.FirstOrDefault(r => r.BuiltIn) ?? CreateBuiltInRule();
            var rule = template.Clone();
            rule.BuiltIn = false; // 程序私有规则，可编辑
            // 规则名取源目录最后一级（C:\Users → Users，C:\Users\39313 → 39313），目标目录同步使用该名字
            rule.Name = RuleNameFromOrigin(rule.OriginDirectory, rule.Name);
            rule.TargetDirectory = DefaultTargetDir(p, rule.Name);
            return new List<Rule> { rule };
        }

        /// <summary>
        /// 从目录路径提取最后一级作为规则名（"D:\aa\bbc" → "bbc"）；无法提取时返回 fallback
        /// （fallback 为空时返回 null）。
        /// </summary>
        internal static string RuleNameFromOrigin(string origin, string fallback)
        {
            string trimmed = (origin ?? "").Trim().TrimEnd('\\', '/');
            int idx = trimmed.LastIndexOfAny(new[] { '\\', '/' });
            string last = idx >= 0 ? trimmed.Substring(idx + 1) : trimmed;
            string safe = string.Concat(last.Split(Path.GetInvalidFileNameChars())).Trim();
            if (safe.Length > 0) return safe;
            return string.IsNullOrEmpty(fallback) ? null : fallback;
        }

        internal static string DefaultTargetDir(ProgramEntry p, string ruleName)
        {
            string target = ComputeDefaultTargetDir(p, ruleName);
            try { Directory.CreateDirectory(target); } catch { }
            return target;
        }

        /// <summary>程序数据根目录：管理器目录\data\&lt;程序 Id&gt;（与快捷方式名称解耦，改名不影响数据位置）。</summary>
        internal static string ProgramDataDir(string id)
        {
            string safe = string.Concat((id ?? "").Split(Path.GetInvalidFileNameChars())).Trim();
            if (safe.Length == 0) safe = "unknown";
            return Path.Combine(AppPaths.AppDir, "data", safe);
        }

        /// <summary>计算（不创建）默认目标路径：程序数据根\&lt;规则名&gt;。</summary>
        internal static string ComputeDefaultTargetDir(ProgramEntry p, string ruleName)
        {
            string safeRule = string.Concat((ruleName ?? "").Split(Path.GetInvalidFileNameChars())).Trim();
            if (safeRule.Length == 0) safeRule = "Users";
            string root = !string.IsNullOrWhiteSpace(p?.DataRoot)
                ? p.DataRoot
                : ProgramDataDir(p?.Id);
            return Path.Combine(root, safeRule);
        }

        /// <summary>名称安全化（用于旧版 data\&lt;显示名&gt; 的兼容推断）。</summary>
        internal static string SafeName(string displayName, string id)
        {
            string safe = string.Concat((displayName ?? "").Split(Path.GetInvalidFileNameChars())).Trim();
            return safe.Length == 0 ? id : safe;
        }

        /// <summary>临时文件 + 原子替换（文档第 7 节并发保护）。</summary>
        public static void Save(AppConfig cfg)
        {
            Normalize(cfg);
            Log.Info($"保存配置：{cfg.Programs.Count} 个程序");
            string json = JsonSerializer.Serialize(cfg, JsonOpts.Default);
            string tmp = AppPaths.ConfigPath + ".tmp";
            File.WriteAllText(tmp, json);
            try
            {
                File.Move(tmp, AppPaths.ConfigPath, true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // 目标文件只读 / 被占用（杀毒扫描）/ 权限异常：清除只读属性后重试，
                // 仍失败则退化为直接覆盖写（非原子，但保证配置不丢失）
                try { File.SetAttributes(AppPaths.ConfigPath, FileAttributes.Normal); } catch { }
                try
                {
                    File.Move(tmp, AppPaths.ConfigPath, true);
                }
                catch
                {
                    File.WriteAllText(AppPaths.ConfigPath, json);
                    try { File.Delete(tmp); } catch { }
                }
            }
        }
    }

    // ===================== payload（文档 3.2 / 3.3 / 5.4）=====================

    public static class PayloadManager
    {
        public static readonly string[] AllBinaries =
        {
            "Hookshot.32.exe", "Hookshot.32.dll", "Pathwinder.HookModule.32.dll",
            "Hookshot.64.exe", "Hookshot.64.dll", "Pathwinder.HookModule.64.dll"
        };

        /// <summary>
        /// 工作区必须同时硬链接 32/64 全部 6 个二进制：主程序与子进程位数可能不同
        /// （如 64 位 QQ 拉起 32 位 QQPYUserCenter），Hookshot 注入异位数子进程时
        /// 需要同目录下对应位数的 Hookshot.XX.exe，缺失会报
        /// “Error creating a new 32-bit Hookshot executable process”。
        /// 官方建议两个版本同目录放置，Hookshot 自动选择正确版本。
        /// </summary>
        public static IEnumerable<string> WorkspaceBinaries() => AllBinaries;

        public static List<string> MissingBinaries() =>
            AllBinaries.Where(f => !File.Exists(Path.Combine(AppPaths.PayloadDir, f))).ToList();

        // ---------------- 缺失自动修复（从 resources 的 zip 或解压目录恢复）----------------

        /// <summary>payload 缺失的文件 → 二进制名在压缩包/版本目录内的子目录（x64 / Win32）。</summary>
        private static readonly Dictionary<string, string> BinarySourceDir = new()
        {
            ["Hookshot.64.exe"] = "x64",
            ["Hookshot.64.dll"] = "x64",
            ["Hookshot.32.exe"] = "Win32",
            ["Hookshot.32.dll"] = "Win32",
            ["Pathwinder.HookModule.64.dll"] = "x64",
            ["Pathwinder.HookModule.32.dll"] = "Win32"
        };

        /// <summary>把 "Pathwinder-v1.2.0-ui20261106" 拆成可比较的排序键：主/次/修订版本号 + ui 日期。</summary>
        private static (int Major, int Minor, int Patch, int UiDate) VersionRank(string nameWithoutExtension)
        {
            var semver = Regex.Match(nameWithoutExtension, @"v(\d+)\.(\d+)\.(\d+)");
            var uiDate = Regex.Match(nameWithoutExtension, @"ui(\d{8})");
            return (
                semver.Success ? int.Parse(semver.Groups[1].Value) : 0,
                semver.Success ? int.Parse(semver.Groups[2].Value) : 0,
                semver.Success ? int.Parse(semver.Groups[3].Value) : 0,
                uiDate.Success ? int.Parse(uiDate.Groups[1].Value) : 0);
        }

        /// <summary>
        /// 在 resources 目录中挑选版本最新的压缩包，而不是取文件枚举的第一个。
        /// 目录里可能残留多个历史版本（旧安装的 zip 不会被自动删除），取枚举首个会解压出旧组件。
        /// </summary>
        private static string SelectLatestZip(string baseDir, string prefix)
        {
            string[] zips = Directory.GetFiles(baseDir, prefix + "-*.zip");
            if (zips.Length == 0) return null;
            return zips.OrderByDescending(z => VersionRank(Path.GetFileNameWithoutExtension(z))).First();
        }

        /// <summary>取最新的解压目录（开发形态备用来源），规则与 <see cref="SelectLatestZip"/> 一致。</summary>
        private static string SelectLatestDir(string baseDir, string prefix)
        {
            string[] dirs = Directory.GetDirectories(baseDir, prefix + "-*");
            if (dirs.Length == 0) return null;
            return dirs.OrderByDescending(d => VersionRank(Path.GetFileName(d))).First();
        }

        /// <summary>最新的包名（不含扩展名）：zip 优先，解压目录兜底；都没有时返回 null。</summary>
        private static string SelectLatestPackageName(string baseDir, string prefix)
        {
            string zip = SelectLatestZip(baseDir, prefix);
            if (zip != null) return Path.GetFileNameWithoutExtension(zip);
            string dir = SelectLatestDir(baseDir, prefix);
            return dir == null ? null : Path.GetFileName(dir);
        }

        /// <summary>payload 缺失时自动从 resources 修复（zip 优先，解压目录兜底）。返回成功恢复的文件名列表。</summary>
        public static List<string> EnsurePayload()
        {
            var repaired = new List<string>();
            foreach (string baseDir in ResourceRoots())
            {
                // 只有全部补齐才算完成；部分成功（如某个 zip 条目格式异常）时继续尝试下一个来源
                if (MissingBinaries().Count == 0) break;
                try
                {
                    foreach (var f in TryRepairFrom(baseDir, MissingBinaries()))
                        if (!repaired.Contains(f)) repaired.Add(f);
                }
                catch { /* 单一来源失败时尝试下一个 */ }
            }
            return repaired;
        }

        private static IEnumerable<string> ResourceRoots()
        {
            yield return Path.Combine(AppPaths.AppDir, "resources");
            yield return Path.GetFullPath(Path.Combine(AppPaths.AppDir, "..", "..", "..", "resources")); // 开发态
        }

        private static List<string> TryRepairFrom(string baseDir, List<string> missing)
        {
            var repaired = new List<string>();
            Directory.CreateDirectory(AppPaths.PayloadDir);

            // 来源 1：Hookshot-*.zip / Pathwinder-*.zip（发布形态最常见）。多版本共存时取最新，
            // 否则会从历史版本包中解压出旧组件（旧的 zip 不会被安装程序删除）。
            string hsZip = SelectLatestZip(baseDir, "Hookshot");
            string pwZip = SelectLatestZip(baseDir, "Pathwinder");
            if (hsZip != null) repaired.AddRange(ExtractFromZip(hsZip, missing));
            if (pwZip != null) repaired.AddRange(ExtractFromZip(pwZip, missing));

            // 来源 2：解压后的版本目录（Hookshot-vX/ x64|Win32/ 文件）
            if (repaired.Count < missing.Count)
            {
                string hsDir = SelectLatestDir(baseDir, "Hookshot");
                string pwDir = SelectLatestDir(baseDir, "Pathwinder");
                var dirs = new[] { hsDir, pwDir }.Where(d => d != null).ToList();
                foreach (var dir in dirs)
                {
                    string prefix = Path.GetFileName(dir).Split('-')[0]; // Hookshot / Pathwinder
                    foreach (var file in missing.Except(repaired).Where(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    {
                        string src = Path.Combine(dir, BinarySourceDir[file], file);
                        if (!File.Exists(src)) continue;
                        File.Copy(src, Path.Combine(AppPaths.PayloadDir, file), overwrite: true);
                        repaired.Add(file);
                    }
                }
            }

            if (repaired.Count > 0) WriteVersion(baseDir);
            return repaired;
        }

        /// <summary>从单个 zip 提取本包负责的缺失文件。entry 形如 Hookshot-v2.0.0/x64/Hookshot.64.exe。</summary>
        private static IEnumerable<string> ExtractFromZip(string zipPath, List<string> missing)
        {
            string pkgPrefix = Path.GetFileNameWithoutExtension(zipPath).Split('-')[0]; // Hookshot / Pathwinder
            var targets = missing.Where(f => f.StartsWith(pkgPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
            if (targets.Count == 0) yield break;

            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                string raw = entry.FullName;
                if (raw.EndsWith("/", StringComparison.Ordinal) || raw.EndsWith("\\", StringComparison.Ordinal))
                    continue;
                string name = Path.GetFileName(raw);
                if (!targets.Contains(name)) continue;

                // 条目分隔符可能是 '/'（官方包）也可能是 '\'（手工重打包的 zip，如资源管理器压缩），
                // 统一替换后再判断目录层级，否则整包会被误判为层级不匹配而全部跳过。
                var segs = raw.Replace('\\', '/').Split('/');
                if (segs.Length < 3 || !string.Equals(segs[^2], BinarySourceDir[name], StringComparison.OrdinalIgnoreCase))
                    continue; // 目录层级不匹配（如 SDK 头文件同名场景）

                entry.ExtractToFile(Path.Combine(AppPaths.PayloadDir, name), overwrite: true);
                yield return name;
            }
        }

        /// <summary>按 resources 实际版本（zip 文件名或目录名）重写 payload\version.json。</summary>
        internal static bool WriteVersion(string baseDir)
        {
            try
            {
                string hs = SelectLatestPackageName(baseDir, "Hookshot");
                string pw = SelectLatestPackageName(baseDir, "Pathwinder");
                if (hs == null || pw == null) return false;
                File.WriteAllText(Path.Combine(AppPaths.PayloadDir, "version.json"),
                    JsonSerializer.Serialize(new PayloadVersion
                    {
                        Hookshot = hs.Replace("Hookshot-", ""),
                        Pathwinder = pw.Replace("Pathwinder-", "")
                    }, JsonOpts.Default));
                return true;
            }
            catch { return false; /* 版本号写入失败不影响修复结果 */ }
        }

        /// <summary>version.json 缺失或为空时的静默自愈：从 resources 重写。</summary>
        internal static bool RewriteVersionFromResources()
        {
            foreach (string baseDir in ResourceDirs())
            {
                if (!Directory.Exists(baseDir)) continue;
                if (WriteVersion(baseDir)) return true;
            }
            return false;
        }

        public static PayloadVersion ReadVersion()
        {
            try
            {
                string path = Path.Combine(AppPaths.PayloadDir, "version.json");
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<PayloadVersion>(File.ReadAllText(path), JsonOpts.Default);
            }
            catch { return null; }
        }

        /// <summary>resources 候选目录：发布形态 AppDir\resources，开发形态回退到项目源码 resources。</summary>
        private static string[] ResourceDirs() => new[]
        {
            Path.Combine(AppPaths.AppDir, "resources"),
            Path.Combine(AppPaths.AppDir, "..", "..", "..", "resources")
        };

        /// <summary>扫描 resources 下版本（zip 文件名或解压目录名；发布目录无 resources 时返回 null）。</summary>
        public static PayloadVersion ReadResourceVersion()
        {
            foreach (string baseDir in ResourceDirs())
            {
                try
                {
                    if (!Directory.Exists(baseDir)) continue;
                    // zip 文件名优先（发布形态），解压目录兜底（开发形态）；多版本共存时取最新
                    string hs = SelectLatestPackageName(baseDir, "Hookshot");
                    string pw = SelectLatestPackageName(baseDir, "Pathwinder");
                    if (hs == null || pw == null) continue;
                    return new PayloadVersion
                    {
                        Hookshot = hs.Replace("Hookshot-", ""),
                        Pathwinder = pw.Replace("Pathwinder-", "")
                    };
                }
                catch { }
            }
            return null;
        }
    }

    // ===================== 工作区 runtime\&lt;hash&gt;（文档 4.1 / 5.1.2 / 5.3.1）=====================

    public static class WorkspaceManager
    {
        public static string HookshotExePath(ProgramEntry p)
        {
            string suffix = p.Architecture == ProgramEntry.X86 ? "32" : "64";
            return Path.Combine(AppPaths.WorkDir(p.Id), $"Hookshot.{suffix}.exe");
        }

        /// <summary>最近一次 Prepare 中未能替换的内核文件数量（0 表示全部替换成功）。</summary>
        public static int LastPendingCount { get; private set; }

        /// <summary>最近一次硬链接替换失败的系统错误信息；成功时为 null。</summary>
        public static string LastReplaceFailure { get; private set; }

        /// <summary>
        /// 准备工作区：按文件增量维护，不再“删掉整个目录再重建”。
        /// 运行中的程序会锁住工作区里的 Hookshot.64.dll / Pathwinder.HookModule.64.dll，
        /// 整目录删除会删一半就失败，留下没有 Hookshot.64.exe 的半截目录，快捷方式随即断链（界面显示“未受管”）。
        /// 因此：缺失的文件补硬链接；指向过期 payload 的文件尽力替换，被锁定的保留旧版并记入返回值，
        /// 由下次启动（程序已退出）自动替换。INI 每次按配置重写，保证 ini 与 config.json 始终一致。
        /// 排除规则（Exclude=true）只写直通节，不创建目标目录、不参与硬链接。
        /// </summary>
        public static List<string> Prepare(ProgramEntry p, List<Rule> effectiveRules)
        {
            LastPendingCount = 0;
            LastReplaceFailure = null;
            string dir = AppPaths.WorkDir(p.Id);
            Directory.CreateDirectory(dir);

            var pending = new List<string>();
            foreach (string file in PayloadManager.WorkspaceBinaries())
            {
                string source = Path.Combine(AppPaths.PayloadDir, file);
                string link = Path.Combine(dir, file);
                if (!File.Exists(source))
                    throw new PwException(PwCode.HardLinkFailed, $"payload 中缺少源文件：{file}");

                bool exists = File.Exists(link);
                if (exists && HardLinkHelper.IsLinkedTo(link, source)) continue; // 已指向最新真身

                // 先建临时硬链接再原子改名覆盖：不删除旧文件，避免“删掉后创建失败”的空窗
                if (ReplaceWithHardLink(source, link)) continue;

                // 旧文件被运行中的程序映射、或被杀软/索引临时占用：保留旧版，下次启动自动替换
                pending.Add(file);
            }

            IniWriter.Write(Path.Combine(dir, "Pathwinder.ini"), effectiveRules, p.RedirectMode, p.VirtualDevice,
                p.HookshotLogEnabled, p.CpiwInjectionEnabled, p.CpiwExcludeSubstrings,
                p.CauInjectionEnabled, p.CauExcludeSubstrings);
            WriteHookshotIni(dir, p.HookshotLogEnabled);
            LastPendingCount = pending.Count;
            return pending;
        }
        /// <summary>
        /// 把工作区里的内核文件换成指向 payload 的硬链接。
        /// 目标已存在：先建临时硬链接（xxx.new），再用覆盖式改名原子替换，全程不删除旧文件，
        /// 因此“旧文件被程序映射导致改名失败”时旧版仍然完整可用；
        /// 目标不存在（新建/重建工作区）：直接改名落位，不走 ReplaceFile。
        /// 占用类错误退避重试：立即、300ms、300ms，最后再等 1 秒（应对杀软/索引的短时占用）；
        /// 其它错误立即放弃；仍失败则写日志说明具体原因，由下次启动（程序已退出）自动替换。
        /// </summary>
        private static bool ReplaceWithHardLink(string source, string link)
        {
            string temp = link + ".new";
            string reason = "";
            // 目标不存在（新建/重建工作区）时不能用 ReplaceFile：它要求被替换的文件已存在，
            // 否则必然返回 ERROR_FILE_NOT_FOUND，并白白重试 4 次（约 1.9 秒/文件）。
            bool targetExists = File.Exists(link);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                int wait = attempt switch { 0 => 0, 1 => 300, 2 => 300, _ => 1000 };
                if (wait > 0) System.Threading.Thread.Sleep(wait);

                // Step 1: 清理临时残留
                try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception ex)
                {
                    Log.Info($"  [Attempt {attempt + 1}] 清理临时 {Path.GetFileName(temp)} 失败: {ex.Message} (继续)");
                }

                // Step 2: CreateHardLinkW(source -> temp)
                try
                {
                    HardLinkHelper.Create(source, temp);
                }
                catch (PwException pe)
                {
                    reason = $"CreateHardLinkW 失败: {pe.Message}";
                    Log.Warn($"  [Attempt {attempt + 1}] {Path.GetFileName(link)}: {reason}");
                    continue;
                }
                catch (Exception ex)
                {
                    reason = $"CreateHardLinkW 失败 ({ex.GetType().Name}): {ex.Message}";
                    Log.Warn($"  [Attempt {attempt + 1}] {Path.GetFileName(link)}: {reason}");
                    continue;
                }

                // Step 3a: 目标缺失，直接改名落位（非覆盖），无需 ReplaceFile
                if (!targetExists)
                {
                    try
                    {
                        File.Move(temp, link);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        reason = $"File.Move 失败 ({ex.GetType().Name}): {ex.Message}";
                        Log.Warn($"  [Attempt {attempt + 1}] {Path.GetFileName(link)}: {reason}");
                        targetExists = File.Exists(link); // 可能被并发创建，下一轮改走 ReplaceFile
                        continue;
                    }
                }

                // Step 3b: ReplaceFile(link <- temp) — 原子替换, 目标被 LoadLibrary 映射也能成功
                Marshal.SetLastPInvokeError(0);
                bool ok = NativeMethods.ReplaceFile(link, temp, IntPtr.Zero,
                    NativeMethods.ReplaceFileIgnoreMergeErrors | NativeMethods.ReplaceFileIgnoreAclErrors,
                    IntPtr.Zero, IntPtr.Zero);
                if (ok)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                    return true;
                }
                int err = Marshal.GetLastWin32Error();
                reason = $"ReplaceFile 失败 (Win32Error {err}) -> {Path.GetFileName(link)}";
                Log.Warn($"  [Attempt {attempt + 1}] {reason}");

                try { if (File.Exists(temp)) File.Delete(temp); } catch { }

                // 只有占用类错误重试才有意义：32=共享冲突、33=锁冲突、5=拒绝访问
                if (err != 32 && err != 33 && err != 5) break;
            }
            Log.Warn($"工作区内核文件未能写入（目标缺失且改名失败，或旧版被占用保留待下次启动重试）：{Path.GetFileName(link)}：{reason}");
            LastReplaceFailure = reason;
            return false;
        }

        /// <summary>校验工作区硬链接与 payload 真身是否一致，不一致则增量修复。返回是否发生了重建。</summary>
        public static bool VerifyAndRebuild(ProgramEntry p, List<Rule> effectiveRules, FileLogger log)
        {
            string dir = AppPaths.WorkDir(p.Id);
            try
            {
                bool needRebuild = !Directory.Exists(dir) ||
                                   !File.Exists(Path.Combine(dir, "Pathwinder.ini")) ||
                                   !File.Exists(Path.Combine(dir, "Hookshot.ini"));
                if (!needRebuild)
                {
                    foreach (string file in PayloadManager.WorkspaceBinaries())
                    {
                        string link = Path.Combine(dir, file);
                        string source = Path.Combine(AppPaths.PayloadDir, file);
                        if (!File.Exists(source) || !File.Exists(link) || !HardLinkHelper.IsLinkedTo(link, source))
                        {
                            needRebuild = true;
                            break;
                        }
                    }
                }

                // 无论是否需要重建都调用：顺带按 config 重写两个 INI（ini 与界面配置自动同步）
                var pending = Prepare(p, effectiveRules);
                if (pending.Count > 0)
                {
                    log.Warn($"工作区有文件被运行中的程序占用，已保留旧版（下次启动自动替换）：" +
                             $"{p.Id}（{p.DisplayName}）：{string.Join("、", pending)}");
                    return false;
                }
                if (needRebuild)
                    log.Warn($"工作区断链或文件缺失，已重建：{p.Id}（{p.DisplayName}）");
                return needRebuild;
            }
            catch (Exception ex)
            {
                log.Error($"工作区校验/重建失败：{p.Id}（{p.DisplayName}）：{ex.Message}");
                return false;
            }
        }

        /// <summary>删除工作区；失败由调用方记入 pendingCleanup。</summary>
        public static void Delete(string programId)
        {
            string dir = AppPaths.WorkDir(programId);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }

        /// <summary>
        /// Hookshot v2 配置：
        /// - HookshotDll 与 HookshotExe 同在工作区目录，必须显式让它从自身目录找 hook module；
        /// - 存在非空 ini 时 UseConfiguredHookModules 默认为 yes（只加载列出的模块），
        ///   因此必须显式写 HookModule = Pathwinder，漏写会导致 Pathwinder 根本不加载；
        /// - LogLevel：0=完全禁用（默认，桌面零日志）；5=SuperDebug（最详细，勾选诊断日志时使用）。
        /// </summary>
        public static string BuildHookshotIni(bool logEnabled) =>
            $"LogLevel = {(logEnabled ? 5 : 0)}\r\n" +
            "LoadHookModulesFromHookshotDirectory = yes\r\n" +
            "HookModule = Pathwinder\r\n";

        private static void WriteHookshotIni(string workDir, bool logEnabled)
        {
            try
            {
                File.WriteAllText(Path.Combine(workDir, "Hookshot.ini"), BuildHookshotIni(logEnabled));
            }
            catch (Exception ex)
            {
                Log.Error($"写入 Hookshot.ini 失败：{workDir}：{ex.Message}");
                throw new PwException(PwCode.IniWrite, "Hookshot.ini：" + ex.Message);
            }
        }

        /// <summary>仅更新工作区诊断日志级别（详情页开关立即生效，不重建工作区）。</summary>
        public static void SetHookshotLogLevel(ProgramEntry p)
        {
            string hookshotIni = Path.Combine(AppPaths.WorkDir(p.Id), "Hookshot.ini");
            if (!File.Exists(hookshotIni)) return; // 未添加指令，Prepare 时会按开关写入
            string content = File.ReadAllText(hookshotIni);
            string updated = System.Text.RegularExpressions.Regex.Replace(
                content, @"(?m)^(\s*LogLevel\s*=\s*)\d\s*$",
                "${1}" + (p.HookshotLogEnabled ? "5" : "0"));
            if (!string.Equals(updated, content, StringComparison.Ordinal))
                File.WriteAllText(hookshotIni, updated);

            string pathwinderIni = Path.Combine(AppPaths.WorkDir(p.Id), "Pathwinder.ini");
            if (!File.Exists(pathwinderIni)) return;
            content = File.ReadAllText(pathwinderIni);
            var logLevelLine = new System.Text.RegularExpressions.Regex(
                @"(?m)^[ \t]*LogLevel\s*=\s*\d+[ \t]*\r?\n?");
            if (p.HookshotLogEnabled)
            {
                updated = logLevelLine.IsMatch(content)
                    ? logLevelLine.Replace(content, "LogLevel = 5\r\n", 1)
                    : "LogLevel = 5\r\n\r\n" + content;
            }
            else
            {
                updated = logLevelLine.Replace(content, "").TrimStart('\r', '\n');
            }
            if (!string.Equals(updated, content, StringComparison.Ordinal))
                File.WriteAllText(pathwinderIni, updated);
        }

        /// <summary>仅更新工作区 CPIW 强注入配置（详情页开关立即生效，不重建工作区）。
        /// 就地替换/移除 [ChildProcessInjection] 节，保留其余内容不变。</summary>
        public static void SetCpiwInjection(ProgramEntry p)
        {
            string pathwinderIni = Path.Combine(AppPaths.WorkDir(p.Id), "Pathwinder.ini");
            if (!File.Exists(pathwinderIni)) return; // 未添加指令，Prepare 时按开关写入
            string content = File.ReadAllText(pathwinderIni);

            var sectionRegex = new System.Text.RegularExpressions.Regex(
                @"(?ms)^[ \t]*\[ChildProcessInjection\][ \t]*\r?\n.*?(?=^\[|\z)");

            string newSection = "";
            if (p.CpiwInjectionEnabled)
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("[ChildProcessInjection]");
                sb.AppendLine("Enabled = true");
                if (p.CpiwExcludeSubstrings != null)
                {
                    foreach (var ex in IniWriter.NormalizeCpiwExcludeSubstrings(p.CpiwExcludeSubstrings))
                        sb.AppendLine($"ExcludeSubstring = {ex}");
                }
                sb.AppendLine();
                newSection = sb.ToString();
            }

            string updated = sectionRegex.IsMatch(content)
                ? sectionRegex.Replace(content, newSection, 1)
                : content.TrimEnd('\r', '\n') + "\r\n\r\n" + newSection;

            if (!string.Equals(updated, content, StringComparison.Ordinal))
                File.WriteAllText(pathwinderIni, updated);
        }

        // Independent non-CPIW CreateProcessAsUserW injection switch: update the workspace INI in
        // place so the change takes effect at the next launch of this program (same as CPIW switch).
        public static void SetCauInjection(ProgramEntry p)
        {
            string pathwinderIni = Path.Combine(AppPaths.WorkDir(p.Id), "Pathwinder.ini");
            if (!File.Exists(pathwinderIni)) return;
            string content = File.ReadAllText(pathwinderIni);

            var sectionRegex = new System.Text.RegularExpressions.Regex(
                @"(?ms)^[ \t]*\[CreateProcessAsUserInjection\][ \t]*\r?\n.*?(?=^\[|\z)");

            if (!p.CauInjectionEnabled && !sectionRegex.IsMatch(content)) return;

            string newSection = "";
            if (p.CauInjectionEnabled)
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("[CreateProcessAsUserInjection]");
                sb.AppendLine("Enabled = true");
                if (p.CauExcludeSubstrings != null)
                {
                    foreach (var ex in IniWriter.NormalizeCpiwExcludeSubstrings(p.CauExcludeSubstrings))
                        sb.AppendLine($"ExcludeSubstring = {ex}");
                }
                sb.AppendLine();
                newSection = sb.ToString();
            }

            string updated = sectionRegex.IsMatch(content)
                ? sectionRegex.Replace(content, newSection, 1)
                : content.TrimEnd('\r', '\n') + "\r\n\r\n" + newSection;

            if (!string.Equals(updated, content, StringComparison.Ordinal))
                File.WriteAllText(pathwinderIni, updated);
        }

        /// <summary>
        /// 读取工作区 Pathwinder.ini 中首个 RedirectMode 配置并归一化为 ProgramEntry.RedirectMode* 常量；
        /// 文件缺失或未配置时返回 null（内核把未配置当严格 Simple）。
        /// </summary>
        public static string ReadPathwinderRedirectMode(ProgramEntry p)
        {
            string ini = Path.Combine(AppPaths.WorkDir(p.Id), "Pathwinder.ini");
            if (!File.Exists(ini)) return null;
            try
            {
                foreach (string raw in File.ReadLines(ini))
                {
                    string line = raw.Trim();
                    if (!line.StartsWith("RedirectMode", StringComparison.OrdinalIgnoreCase)) continue;
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string value = line.Substring(eq + 1).Trim();
                    if (value.Equals("Simple", StringComparison.OrdinalIgnoreCase))
                        return ProgramEntry.RedirectModeSimple;
                    if (value.Equals("Simple Pro", StringComparison.OrdinalIgnoreCase) ||
                        value.Equals("SimplePro", StringComparison.OrdinalIgnoreCase))
                        return ProgramEntry.RedirectModeSimplePro;
                    if (value.Equals("Overlay", StringComparison.OrdinalIgnoreCase))
                        return ProgramEntry.RedirectModeOverlay;
                    return null; // 无法识别的值按未配置处理
                }
            }
            catch { /* 读取失败按未配置处理，详情页会补默认 */ }
            return null;
        }

        /// <summary>
        /// 仅更新工作区 Pathwinder.ini 各规则节的 RedirectMode（用户在详情页切换模式时调用，立即生效不重建工作区）。
        /// 外科手术式改写：删除既有 RedirectMode 行并按模式补写（Simple 省略该行），其余内容（含手动加的 LogLevel）原样保留。
        /// </summary>
        public static void SetPathwinderRedirectMode(ProgramEntry p)
        {
            string ini = Path.Combine(AppPaths.WorkDir(p.Id), "Pathwinder.ini");
            if (!File.Exists(ini)) return; // 未添加指令，Prepare 时会按记录写入
            string modeLine = p.RedirectMode switch
            {
                ProgramEntry.RedirectModeSimplePro => "RedirectMode = Simple Pro",
                ProgramEntry.RedirectModeOverlay => "RedirectMode = Overlay",
                _ => null // Simple：省略该行
            };
            var lines = File.ReadAllLines(ini);
            var output = new List<string>(lines.Length + 4);
            bool inRuleSection = false;
            bool pendingInsert = false; // 已进入规则节且待补写 RedirectMode 行（插到 TargetDirectory 之后）
            foreach (string line in lines)
            {
                string trimmed = line.TrimStart();
                if (trimmed.StartsWith("["))
                {
                    if (pendingInsert) { output.Add(modeLine); pendingInsert = false; } // 上一节缺 TargetDirectory，节尾补写
                    inRuleSection = trimmed.StartsWith("[FilesystemRule:", StringComparison.OrdinalIgnoreCase);
                    output.Add(line);
                    if (inRuleSection && modeLine != null) pendingInsert = true;
                    continue;
                }
                if (inRuleSection &&
                    trimmed.StartsWith("RedirectMode", StringComparison.OrdinalIgnoreCase) &&
                    trimmed.Contains('='))
                    continue; // 删除既有 RedirectMode 行
                output.Add(line);
                if (pendingInsert &&
                    trimmed.StartsWith("TargetDirectory", StringComparison.OrdinalIgnoreCase))
                {
                    output.Add(modeLine);
                    pendingInsert = false;
                }
            }
            if (pendingInsert) output.Add(modeLine);
            File.WriteAllLines(ini, output);
        }
    }

    // ===================== 指令编排（文档 5.1）=====================

    public class ProgramService
    {
        private readonly AppConfig _cfg;
        public FileLogger Log { get; }

        /// <summary>目录可写性探针结果缓存：目录可写性在进程生命周期内极少变化，避免每次 UI 刷新都做磁盘 I/O。</summary>
        private readonly Dictionary<string, bool> _dirWritableCache = new(StringComparer.OrdinalIgnoreCase);

        public ProgramService(AppConfig cfg)
        {
            _cfg = cfg;
            Log = new FileLogger(AppPaths.ManagerLogPath, "Program");
        }

        /// <summary>快捷方式是否可用：桌面文件存在，或备份目录中存在（拖入 exe 场景）。</summary>
        public static bool IsShortcutAvailable(ProgramEntry p) =>
            File.Exists(p.OriginalShortcut) || File.Exists(AppPaths.BackupFile(p.Id));

        /// <summary>
        /// 目录可写性探针（带缓存）：在目录中创建/删除 .pw-write-probe 文件。
        /// 同一目录的结果会被缓存，避免 UI 刷新时重复磁盘 I/O；探针实际失败时不缓存，便于重试。
        /// </summary>
        private bool CheckDirWritable(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return true; // 目标缺失交由后续流程报错
            if (_dirWritableCache.TryGetValue(dir, out bool cached)) return cached;
            try
            {
                string probe = Path.Combine(dir, ".pw-write-probe");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                _dirWritableCache[dir] = true;
                return true;
            }
            catch
            {
                // 失败不缓存：用户可能中途提权或释放占用，下次应重新探测
                return false;
            }
        }

        /// <summary>
        /// 目标目录可写性校验：Hookshot 授权文件（&lt;exe&gt;.hookshot / .hookshot）必须写入 exe 同目录。
        /// Program Files 等受保护目录在非管理员下写入被拒，此时继续只会产生半残指令，故提前拦截。
        /// </summary>
        private void EnsureTargetPermission(ProgramEntry p)
        {
            string dir = Path.GetDirectoryName(p.OriginalTarget);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return; // 目标缺失交由后续流程报错
            if (!CheckDirWritable(dir))
            {
                Log.Warn($"目标目录当前用户不可写，拦截添加指令：{dir}");
                throw new PwException(PwCode.NoPermission, dir);
            }
        }

        /// <summary>
        /// 目标 exe 所在目录是否可写（无需管理员即可写入 .hookshot 授权文件）。
        /// 与 EnsureTargetPermission 共用探针，结果带缓存，供 UI 前置判断使用。
        /// </summary>
        public bool IsTargetWritable(ProgramEntry p)
        {
            string dir = Path.GetDirectoryName(p.OriginalTarget);
            return CheckDirWritable(dir);
        }

        /// <summary>
        /// 快捷方式所在位置是否可写（改写 .lnk 需要对所在目录有写权限，且文件本身不能是只读）。
        /// 用于 UI 前置判断与 ApplyInstruction 权限拦截，避免 IShellLink.Save 抛 E_ACCESSDENIED。
        /// </summary>
        public bool IsShortcutWritable(ProgramEntry p)
        {
            string lnkPath = p.OriginalShortcut;
            if (string.IsNullOrEmpty(lnkPath)) return true;
            string dir = Path.GetDirectoryName(lnkPath);
            if (string.IsNullOrEmpty(dir)) return true;

            // 目录可写性探针（如 C:\Users\Public\Desktop 非管理员不可写），带缓存
            try { Directory.CreateDirectory(dir); } catch { return false; }
            if (!CheckDirWritable(dir)) return false;

            // 快捷方式文件存在时，检查只读属性（IShellLink.Save 对只读文件返回 E_ACCESSDENIED）
            if (File.Exists(lnkPath))
            {
                try
                {
                    var attrs = File.GetAttributes(lnkPath);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(lnkPath, attrs & ~FileAttributes.ReadOnly);
                }
                catch
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>拖入 .lnk：解析并登记。返回程序记录（已登记则返回原记录）。</summary>
        public ProgramEntry RegisterShortcut(string lnkPath)
        {
            var info = ShortcutManager.Read(lnkPath);
            if (string.IsNullOrWhiteSpace(info.TargetPath))
                throw new PwException(PwCode.ShortcutRewrite, "快捷方式没有指向任何目标程序");

            // 拖入的是已带指令的 [PW] 快捷方式：从参数中还原原 exe（文档 5.1.1 已带指令检测）
            if (ShortcutManager.IsManaged(lnkPath, AppPaths.RuntimeRoot, out _))
            {
                string origExe = ExtractFirstQuoted(info.Arguments);
                if (!string.IsNullOrEmpty(origExe))
                {
                    var restored = RegisterCore(lnkPath, origExe,
                        StripFirstQuoted(info.Arguments), info.WorkingDirectory);
                    Log.Info($"登记已带指令的快捷方式：{lnkPath} → {origExe}");
                    return restored;
                }
            }

            if (!File.Exists(info.TargetPath))
                throw new PwException(PwCode.ShortcutRewrite, $"目标程序不存在：{info.TargetPath}");
            return RegisterCore(lnkPath, info.TargetPath, info.Arguments, info.WorkingDirectory);
        }

        /// <summary>拖入 .exe：原始快捷方式直接存入备份目录，桌面仅记录目标路径，添加指令时才生成 [PW] 快捷方式。</summary>
        public ProgramEntry RegisterExe(string exePath)
        {
            if (!File.Exists(exePath))
                throw new PwException(PwCode.ShortcutRewrite, $"目标程序不存在：{exePath}");

            // 桌面目标路径：不创建文件，仅作为添加指令后 [PW] 快捷方式的落点
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string baseName = Path.GetFileNameWithoutExtension(exePath);
            string lnkPath = Path.Combine(desktop, baseName + ".lnk");
            for (int i = 2; File.Exists(lnkPath); i++)
                lnkPath = Path.Combine(desktop, $"{baseName} ({i}).lnk");

            // 原始快捷方式直接创建到备份目录，避免桌面出现多余快捷方式
            string id = ProgramEntry.ComputeId(exePath);
            Directory.CreateDirectory(AppPaths.BackupRoot);
            ShortcutManager.CreateFromExe(AppPaths.BackupFile(id), exePath, "", Path.GetDirectoryName(exePath));

            var entry = RegisterCore(lnkPath, exePath, "", Path.GetDirectoryName(exePath));
            Log.Info($"拖入 exe，原始快捷方式已存于备份目录，桌面目标路径：{lnkPath}");
            return entry;
        }

        private ProgramEntry RegisterCore(string lnkPath, string targetExe, string arguments, string workingDir)
        {
            string id = ProgramEntry.ComputeId(targetExe);
            var existing = _cfg.FindProgram(id);
            if (existing != null) return existing;

            string arch = PeDetector.Detect(targetExe);
            if (arch == PeDetector.Unknown)
            {
                arch = ProgramEntry.X64; // 默认 x64，详情页可手动切换（文档 4.3 / PW007）
                Log.Warn($"位数检测失败，默认按 x64 登记，请手动确认：{targetExe}");
            }

            string displayName = StripManagedPrefix(Path.GetFileNameWithoutExtension(lnkPath));

            var entry = new ProgramEntry
            {
                Id = id,
                DisplayName = displayName,
                OriginalShortcut = lnkPath,
                OriginalTarget = targetExe,
                OriginalArguments = arguments ?? "",
                OriginalWorkingDir = workingDir ?? "",
                // 新记录的数据根固定为 data\<Id>，此后改名不再影响数据位置
                DataRoot = ConfigManager.ProgramDataDir(id),
                Architecture = arch,
                // 新登记记录默认关闭：诊断日志默认关（避免日志暴涨）；虚拟设备默认关（避免误改指纹）
                HookshotLogEnabled = false,
                VirtualDevice = new VirtualDeviceSettings { Enabled = false }
            };
            // 登记即带入默认规则（内置模板 → data\<Id>\<规则名>）
            entry.OverrideRules = ConfigManager.CreateDefaultOverrideRules(_cfg, entry);
            _cfg.Programs.Add(entry);
            Log.Info($"登记程序：{entry.DisplayName}（{id}，{arch}）→ {targetExe}");
            return entry;
        }

        /// <summary>拷贝编号正则：提取显示名末尾的" 数字"后缀（空格 + 数字结尾）。</summary>
        private static readonly Regex CopyNumberRegex = new(@"^(.+)\s(\d+)$", RegexOptions.Compiled);

        /// <summary>提取显示名的基础名与编号（拷贝功能文档 3.1）。无数字后缀时整名为基础名（视为原件，编号 0）。</summary>
        private static string ExtractBaseName(string displayName, out int number)
        {
            displayName ??= "";
            var m = CopyNumberRegex.Match(displayName);
            if (m.Success)
            {
                number = int.Parse(m.Groups[2].Value);
                return m.Groups[1].Value.TrimEnd();
            }
            number = 0;
            return displayName;
        }

        /// <summary>扫描全部记录（含已排除项）中同基础名的最大编号，+1 保证不重复（拷贝功能文档 3.2）。</summary>
        private int NextCopyNumber(string baseName)
        {
            int max = 0;
            foreach (var p in _cfg.Programs)
            {
                string otherBase = ExtractBaseName(p.DisplayName, out int n);
                if (!string.Equals(otherBase, baseName, StringComparison.Ordinal)) continue;
                if (n > max) max = n;
            }
            return max + 1;
        }

        /// <summary>剔除文件名非法字符（显示名可能含用户手输字符，拷贝的 .lnk 落点必须是合法文件名）。</summary>
        private static string SanitizeFileName(string name)
        {
            string safe = string.Concat((name ?? "").Split(Path.GetInvalidFileNameChars())).Trim();
            return safe.Length > 0 ? safe : "copy";
        }

        /// <summary>
        /// 拷贝程序记录（拷贝功能文档第 4/5 节）：深拷贝全部字段为新记录，
        /// 显示名与规则目标路径自动编号（取同基础名最大编号 +1），Id 重算避免冲突。
        /// </summary>
        public ProgramEntry CopyProgram(ProgramEntry src)
        {
            string baseName = ExtractBaseName(src.DisplayName, out _);
            int number = NextCopyNumber(baseName);
            string newName = baseName + " " + number;
            string id = ProgramEntry.ComputeId(src.OriginalTarget + "|" + newName);
            // 拷贝记录的数据根独立为 data\<新 Id>，规则目标据此换根，避免写进源程序的数据目录
            string srcDataRoot = DataVolume.ProgramDataRoot(src);
            string newDataRoot = ConfigManager.ProgramDataDir(id);

            // 快捷方式落点跟随新显示名，避免拷贝记录与源记录写同一个 .lnk
            string srcDir = Path.GetDirectoryName(src.OriginalShortcut);
            if (string.IsNullOrEmpty(srcDir))
                srcDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string shortcut = Path.Combine(srcDir, SanitizeFileName(newName) + ".lnk");

            var entry = new ProgramEntry
            {
                Id = id,
                DisplayName = newName,
                OriginalShortcut = shortcut,
                OriginalTarget = src.OriginalTarget,
                OriginalArguments = src.OriginalArguments,
                OriginalWorkingDir = src.OriginalWorkingDir,
                Architecture = src.Architecture,
                DataRoot = newDataRoot,
                HookshotLogEnabled = src.HookshotLogEnabled,
                CpiwInjectionEnabled = src.CpiwInjectionEnabled,
                CpiwExcludeSubstrings = new List<string>(src.CpiwExcludeSubstrings ?? new List<string> { "--type=compute-only-renderer" }),
                CauInjectionEnabled = src.CauInjectionEnabled,
                CauExcludeSubstrings = new List<string>(src.CauExcludeSubstrings ?? new List<string> { "--type=compute-only-renderer" }),
                RedirectMode = src.RedirectMode,
                Excluded = src.Excluded,
                IsCopy = true, // 拷贝记录：删除时不恢复快捷方式，直接删除落点文件
                OverrideRules = CopyRulesWithNumber(src.OverrideRules, baseName, newName, number,
                    srcDataRoot, newDataRoot)
            };
            _cfg.Programs.Add(entry);
            // 为拷贝记录创建落点快捷方式：否则 IsShortcutAvailable=false，主列表误报"文件缺失"且无法添加指令
            EnsureCopyShortcutFile(src, shortcut);
            Log.Info($"拷贝程序：{src.DisplayName} → {newName}（{id}）");
            return entry;
        }

        /// <summary>
        /// 为拷贝记录创建落点快捷方式：优先从源记录备份复制（保留原图标）；
        /// 源快捷方式存在且未被改写时直接复制；兜底用原始信息重建。
        /// 创建失败不中断拷贝（状态会显示"文件缺失"，可在详情页重试添加指令）。
        /// </summary>
        private void EnsureCopyShortcutFile(ProgramEntry src, string newShortcutPath)
        {
            if (File.Exists(newShortcutPath)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(newShortcutPath)!);
                string srcBackup = AppPaths.BackupFile(src.Id);
                if (File.Exists(srcBackup))
                    File.Copy(srcBackup, newShortcutPath, true);
                else if (File.Exists(src.OriginalShortcut) &&
                         !ShortcutManager.IsManaged(src.OriginalShortcut, AppPaths.RuntimeRoot, out _))
                    File.Copy(src.OriginalShortcut, newShortcutPath, true);
                else
                {
                    ShortcutManager.CreateFromExe(newShortcutPath, src.OriginalTarget, src.OriginalArguments,
                        string.IsNullOrWhiteSpace(src.OriginalWorkingDir)
                            ? Path.GetDirectoryName(src.OriginalTarget)
                            : src.OriginalWorkingDir);
                }
                Log.Info($"拷贝已创建落点快捷方式：{newShortcutPath}");
            }
            catch (Exception ex)
            {
                Log.Warn($"拷贝创建落点快捷方式失败：{newShortcutPath}：{ex.Message}");
            }
        }

        /// <summary>深拷贝规则集：目标路径优先按数据根换根（Id 化布局），否则整段替换基础名为新显示名；
        /// 都不适用时末尾追加编号（拷贝功能文档 4.1），并预创建目标目录。</summary>
        private List<Rule> CopyRulesWithNumber(List<Rule> rules, string baseName, string newName, int number,
            string srcDataRoot = null, string newDataRoot = null)
        {
            var list = new List<Rule>();
            foreach (var r in rules)
            {
                var copy = r.Clone();
                // 排除规则没有目标目录，不参与目标路径编号与预创建
                if (copy.Exclude)
                {
                    list.Add(copy);
                    continue;
                }
                string target = copy.TargetDirectory;
                if (!string.IsNullOrWhiteSpace(target))
                {
                    // Id 化布局（data\<Id>\<规则名>）：换到拷贝记录自己的数据根，子目录名保持不变。
                    // Id 不同即目录不同，无需编号；否则拷贝记录会把数据写进源程序的数据目录。
                    copy.TargetDirectory = ReRootToNewDataRoot(target, srcDataRoot, newDataRoot)
                        ?? NumberTargetDir(target.TrimEnd('\\', '/'), baseName, newName, number);
                    try { Directory.CreateDirectory(copy.TargetDirectory); }
                    catch (Exception ex)
                    {
                        Log.Warn($"拷贝预创建目标目录失败（不影响登记）：{copy.TargetDirectory}：{ex.Message}");
                    }
                }
                list.Add(copy);
            }
            return list;
        }

        /// <summary>
        /// 规则目标位于源程序数据根之下时，替换为拷贝记录自己的数据根，保留相对子目录。
        /// 不满足时返回 null，由调用方回落到按显示名编号的旧逻辑。
        /// </summary>
        private static string ReRootToNewDataRoot(string target, string srcDataRoot, string newDataRoot)
        {
            if (string.IsNullOrWhiteSpace(srcDataRoot) || string.IsNullOrWhiteSpace(newDataRoot)) return null;
            string srcFull = Path.GetFullPath(srcDataRoot).TrimEnd('\\');
            string targetFull;
            try { targetFull = Path.GetFullPath(target).TrimEnd('\\'); }
            catch { return null; }
            const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
            if (!targetFull.StartsWith(srcFull + "\\", cmp)) return null;
            string relative = targetFull.Substring(srcFull.Length + 1);
            return Path.Combine(newDataRoot.TrimEnd('\\'), relative);
        }

        /// <summary>
        /// 目标路径编号（拷贝功能文档 4.1）：含基础名的那一段重建为新显示名，并去掉旧显示名遗留的编号链
        /// （如 "微信 3 2" → "微信 4"，保证目录名与快捷方式名称一致）。
        /// 程序名可能在最后一段（旧布局 data\微信），也可能在倒数第二段（新布局 data\微信\Users）；
        /// 都不含基础名时在末段追加编号。
        /// </summary>
        private static string NumberTargetDir(string target, string baseName, string newName, int number)
        {
            string last = Path.GetFileName(target);
            string parent = Path.GetDirectoryName(target) ?? "";

            if (!string.IsNullOrEmpty(baseName) && !string.IsNullOrEmpty(last) && last.Contains(baseName))
            {
                last = RenumberSegment(last, baseName, newName);
            }
            else if (!string.IsNullOrEmpty(baseName) &&
                     !string.IsNullOrEmpty(Path.GetFileName(parent)) &&
                     Path.GetFileName(parent).Contains(baseName))
            {
                // 新布局：程序名在倒数第二段，规则名子目录保持原样
                string grandParent = Path.GetDirectoryName(parent) ?? "";
                string programSegment = RenumberSegment(Path.GetFileName(parent), baseName, newName);
                parent = string.IsNullOrEmpty(grandParent)
                    ? programSegment
                    : Path.Combine(grandParent, programSegment);
            }
            else
            {
                last = last + " " + number;
            }

            return string.IsNullOrEmpty(parent) ? last : Path.Combine(parent, last);
        }

        /// <summary>去掉段末已有的编号链（"微信 3 2"→"微信"）后整段替换基础名。顺序不能反，否则新名字自带的编号会被当成旧编号删掉。</summary>
        private static string RenumberSegment(string segment, string baseName, string newName) =>
            Regex.Replace(segment, @"(?:\s\d+)+$", "").Replace(baseName, newName);

        /// <summary>一键添加指令（文档 5.1.2）。allowEmptyRules=true 用于批量确认后仍继续。</summary>
        public void ApplyInstruction(ProgramEntry p, bool allowEmptyRules = false)
        {
            // 0. 权限前置校验：目标目录不可写时 Hookshot 授权文件无法创建，直接拦截（文档 5.1.2）
            EnsureTargetPermission(p);
            // 快捷方式所在目录不可写或文件只读时，IShellLink.Save 会抛 E_ACCESSDENIED，提前拦截为 PW006
            if (!IsShortcutWritable(p))
                throw new PwException(PwCode.NoPermission, Path.GetDirectoryName(p.OriginalShortcut));

            // 兜底：payload 缺失时先尝试从 resources 自动修复
            var missing = PayloadManager.MissingBinaries();
            if (missing.Count > 0)
            {
                var repaired = PayloadManager.EnsurePayload();
                if (repaired.Count > 0)
                    Log.Info($"[ApplyInstruction] payload 缺失已自动修复：{string.Join("、", repaired)}");
            }

            if (p.Architecture == PeDetector.Arm64)
                throw new PwException(PwCode.Arm64Unsupported, p.DisplayName);
            if (!IsShortcutAvailable(p))
                throw new PwException(PwCode.ShortcutRewrite, $"快捷方式文件不存在：{p.OriginalShortcut}");

            var rules = p.OverrideRules;
            if (rules.Count == 0)
            {
                if (!allowEmptyRules)
                    throw new PwException(PwCode.RuleInvalid, Loc.T("L_Rule_NoEffectiveRules"));
                Log.Warn($"程序 {p.DisplayName} 生效规则为空，将生成空 Pathwinder.ini");
            }
            else
            {
                string err = RuleValidator.ValidateList(rules);
                if (err != null) throw new PwException(PwCode.RuleInvalid, err);
            }

            // 1. 备份原快捷方式（拖入 exe 的场景原始快捷方式已在 backups 目录，OriginalShortcut 文件不存在，无需重复备份）
            Directory.CreateDirectory(AppPaths.BackupRoot);
            if (File.Exists(p.OriginalShortcut))
            {
                File.Copy(p.OriginalShortcut, AppPaths.BackupFile(p.Id), true);
            }

            // 2. 准备工作区（增量补硬链接 + 按配置写 INI）
            var pendingFiles = WorkspaceManager.Prepare(p, rules);
            if (pendingFiles.Count > 0)
                Log.Warn($"工作区有文件被运行中的程序占用，已保留旧版（程序下次启动时自动替换）：{string.Join("、", pendingFiles)}");

            // 3. Hookshot v2 授权：目标 exe 旁需要空文件 "&lt;exe&gt;.hookshot"，失败仅告警（受保护目录由用户手动处理）
            TryCreateAuthFile(p);

            // 4. 改写快捷方式（保留原程序图标：IconLocation 为空时用原 exe 兜底，避免系统 fallback 到 Hookshot.exe 的图标）
            // 桌面 .lnk 不存在时（拖入 exe 场景）从备份读；备份也读不到时用原 exe 路径兜底
            string iconLocation = "";
            string iconSourceLnk = File.Exists(p.OriginalShortcut)
                ? p.OriginalShortcut
                : AppPaths.BackupFile(p.Id);
            try
            {
                if (File.Exists(iconSourceLnk))
                    iconLocation = ShortcutManager.Read(iconSourceLnk).IconLocation;
            }
            catch (Exception ex) { Log.Warn($"读取原图标失败，将用原 exe 兜底：{ex.Message}"); }

            // 原快捷方式未显式设 IconLocation 时，用原 exe 路径兜底
            // 否则系统会按新 TargetPath(Hookshot.XX.exe) 取图标，原程序图标丢失
            if (string.IsNullOrEmpty(iconLocation))
                iconLocation = p.OriginalTarget + ",0";

            string arguments = $"\"{p.OriginalTarget}\"";
            if (!string.IsNullOrWhiteSpace(p.OriginalArguments))
                arguments += " " + p.OriginalArguments.Trim();
            string workingDir = string.IsNullOrWhiteSpace(p.OriginalWorkingDir)
                ? Path.GetDirectoryName(p.OriginalTarget)
                : p.OriginalWorkingDir;

            ShortcutManager.Write(p.OriginalShortcut, new ShortcutManager.ShortcutInfo
            {
                TargetPath = WorkspaceManager.HookshotExePath(p),
                Arguments = arguments,
                WorkingDirectory = workingDir,
                IconLocation = iconLocation
            });

            // 5. [PW] 视觉标记（改名前缀）
            AddPrefixToShortcut(p);

            Log.Info($"已添加指令：{p.DisplayName}（{p.Id}，{p.Architecture}）");
            PathwinderMgt.Services.Log.Info($"添加/更新指令：{p.DisplayName}（{p.Id}，{p.Architecture}）");
        }

        /// <summary>一键移除指令（文档 5.1.3）。</summary>
        public void RemoveInstruction(ProgramEntry p)
        {
            if (!IsShortcutAvailable(p))
                throw new PwException(PwCode.BackupRestore, $"快捷方式文件不存在：{p.OriginalShortcut}");

            // 快捷方式所在目录不可写时，恢复/删除快捷方式会失败，提前拦截为 PW006
            if (!IsShortcutWritable(p))
                throw new PwException(PwCode.NoPermission, Path.GetDirectoryName(p.OriginalShortcut));

            string dir = Path.GetDirectoryName(p.OriginalShortcut);
            if (!Directory.Exists(dir))
                throw new PwException(PwCode.BackupRestore, dir);

            string name = StripManagedPrefix(Path.GetFileNameWithoutExtension(p.OriginalShortcut));
            string restoredPath = Path.Combine(dir, name + ".lnk");
            string backup = AppPaths.BackupFile(p.Id);

            if (File.Exists(backup))
            {
                File.Copy(backup, restoredPath, true);
                if (!string.Equals(p.OriginalShortcut, restoredPath, StringComparison.OrdinalIgnoreCase))
                    File.Delete(p.OriginalShortcut);
            }
            else
            {
                // 备份缺失兜底：用 config 中保存的原始信息重建
                Log.Warn($"备份缺失，使用配置信息重建快捷方式：{p.DisplayName}");
                ShortcutManager.Write(restoredPath, new ShortcutManager.ShortcutInfo
                {
                    TargetPath = p.OriginalTarget,
                    Arguments = p.OriginalArguments,
                    WorkingDirectory = string.IsNullOrWhiteSpace(p.OriginalWorkingDir)
                        ? Path.GetDirectoryName(p.OriginalTarget)
                        : p.OriginalWorkingDir
                });
                if (!string.Equals(p.OriginalShortcut, restoredPath, StringComparison.OrdinalIgnoreCase))
                    File.Delete(p.OriginalShortcut);
            }

            p.OriginalShortcut = restoredPath;
            if (File.Exists(backup))
            {
                try { File.Delete(backup); } catch { }
            }

            // 只撤销快捷方式改写，工作区保留：其中的内核文件都是指向 payload 的硬链接，不额外占盘，
            // 保留下来的硬链接与 ini 让重新「添加指令」可以立即完成。工作区仅在「删除记录」时清理。
            Log.Info($"已移除指令：{p.DisplayName}（{p.Id}）");
            PathwinderMgt.Services.Log.Info($"移除指令：{p.DisplayName}（{p.Id}）");
        }

        /// <summary>删除程序记录（详情页"删除"）：拷贝记录直接删除落点快捷方式，普通记录受管时先恢复快捷方式；同步删除管理器目录内的规则目标目录。</summary>
        public void DeleteEntry(ProgramEntry p)
        {
            bool managed = IsShortcutAvailable(p) &&
                           File.Exists(p.OriginalShortcut) &&
                           ShortcutManager.IsManaged(p.OriginalShortcut, AppPaths.RuntimeRoot, out _);

            if (p.IsCopy)
            {
                // 拷贝记录（拷贝功能文档）：落点快捷方式是拷贝时生成的副本，删除记录时直接删除，不恢复备份
                if (File.Exists(p.OriginalShortcut))
                {
                    try { File.Delete(p.OriginalShortcut); Log.Info($"已删除拷贝记录快捷方式：{p.OriginalShortcut}"); }
                    catch (Exception ex) { Log.Warn($"删除拷贝记录快捷方式失败：{p.OriginalShortcut}：{ex.Message}"); }
                }
                DeleteWorkspaceSafe(p.Id); // 受管时清理工作区；未受管时目录不存在，安全跳过
            }
            else if (managed)
            {
                RemoveInstruction(p);
            }

            _cfg.Programs.Remove(p);
            string backup = AppPaths.BackupFile(p.Id);
            if (File.Exists(backup)) { try { File.Delete(backup); } catch { } }
            DeleteDataDirs(p);
            Log.Info($"已删除程序记录：{p.DisplayName}（{p.Id}）");
        }

        /// <summary>删除工作区；被占用则记入 pendingCleanup，启动时优先清理（RemoveInstruction 与删除拷贝记录共用）。</summary>
        private void DeleteWorkspaceSafe(string programId)
        {
            try
            {
                WorkspaceManager.Delete(programId);
            }
            catch (Exception ex)
            {
                if (!_cfg.PendingCleanup.Contains(programId)) _cfg.PendingCleanup.Add(programId);
                Log.Warn($"工作区暂无法删除，已记入 pendingCleanup：{programId}：{ex.Message}");
            }
        }

        /// <summary>
        /// 删除记录时同步删除其私有规则的目标目录。安全边界：仅删除管理器安装目录内的目录
        /// （如 data\程序名），外部路径（D:\MyData\...）不动；与全局规则或其他记录共享的目录跳过，
        /// 避免误删公共数据。删除失败仅记日志，不阻断记录删除。
        /// </summary>
        private void DeleteDataDirs(ProgramEntry p)
        {
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string appDir = AppPaths.AppDir.TrimEnd('\\') + Path.DirectorySeparatorChar;
            foreach (var r in p.OverrideRules)
            {
                string t = r.TargetDirectory?.TrimEnd('\\', '/');
                if (string.IsNullOrWhiteSpace(t) || !t.StartsWith(appDir, StringComparison.OrdinalIgnoreCase))
                    continue;
                targets.Add(t);
            }
            foreach (string t in targets)
            {
                bool isGlobal = _cfg.GlobalRules.Any(g =>
                    string.Equals(g.TargetDirectory?.TrimEnd('\\', '/'), t, StringComparison.OrdinalIgnoreCase));
                bool shared = _cfg.Programs.Any(o => o.OverrideRules.Any(x =>
                    string.Equals(x.TargetDirectory?.TrimEnd('\\', '/'), t, StringComparison.OrdinalIgnoreCase)));
                if (isGlobal || shared)
                {
                    Log.Info($"目标目录被全局规则或其他记录共享，跳过删除：{t}");
                    continue;
                }
                try
                {
                    if (Directory.Exists(t)) { Directory.Delete(t, true); Log.Info($"已删除记录目标目录：{t}"); }
                }
                catch (Exception ex)
                {
                    Log.Warn($"删除记录目标目录失败（可手动清理）：{t}：{ex.Message}");
                }
            }
        }

        /// <summary>手动切换位数；若已受管则按新位数重建工作区并重写快捷方式。</summary>
        public void ChangeArchitecture(ProgramEntry p, string architecture)
        {
            if (p.Architecture == architecture) return;
            string previousArchitecture = p.Architecture;
            p.Architecture = architecture;
            Log.Info($"位数手动切换为 {architecture}：{p.DisplayName}");
            bool managed = File.Exists(p.OriginalShortcut) &&
                ShortcutManager.IsManaged(p.OriginalShortcut, AppPaths.RuntimeRoot, out _);
            try
            {
                if (managed) ApplyInstruction(p, allowEmptyRules: true);
                ConfigManager.Save(_cfg);
            }
            catch
            {
                // 失败时不能只回滚磁盘：内存里的位数也被改过，否则下一次保存会把失败的切换固化。
                p.Architecture = previousArchitecture;
                try
                {
                    if (managed) ApplyInstruction(p, allowEmptyRules: true);
                    ConfigManager.Save(_cfg);
                }
                catch (Exception rollbackError)
                {
                    Log.Warn($"位数切换回滚失败：{p.DisplayName}：{rollbackError.Message}");
                }
                throw;
            }
        }

        /// <summary>通过快捷方式启动程序（受管时等价于 Hookshot 启动，未受管时启动原程序）。</summary>
        public void Launch(ProgramEntry p)
        {
            if (!File.Exists(p.OriginalShortcut))
                throw new PwException(PwCode.BackupRestore, $"快捷方式文件不存在：{p.OriginalShortcut}");
            Process.Start(new ProcessStartInfo(p.OriginalShortcut) { UseShellExecute = true });
            Log.Info($"启动：{p.DisplayName}");
        }

        /// <summary>同名进程是否已在运行（Hookshot 无法注入已运行进程，文档风险 2）。</summary>
        public static bool IsTargetRunning(ProgramEntry p)
        {
            try
            {
                string exeName = Path.GetFileNameWithoutExtension(p.OriginalTarget);
                return Process.GetProcessesByName(exeName).Length > 0;
            }
            catch { return false; }
        }

        /// <summary>当前生效的快捷方式前缀（来自配置，兜底默认值）。</summary>
        private string CurrentPrefix => _cfg?.Settings.ShortcutPrefix ?? Settings.DefaultShortcutPrefix;

        /// <summary>剥离受管前缀：优先匹配当前前缀，其次兼容旧版 [PW] 前缀（拖入旧快捷方式时仍能识别）。</summary>
        private string StripManagedPrefix(string name)
        {
            string prefix = CurrentPrefix;
            if (!string.IsNullOrEmpty(prefix) && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return name.Substring(prefix.Length);
            if (name.StartsWith(ConfigManager.LegacyPrefix, StringComparison.OrdinalIgnoreCase))
                return name.Substring(ConfigManager.LegacyPrefix.Length);
            return name;
        }

        private void AddPrefixToShortcut(ProgramEntry p)
        {
            try
            {
                string dir = Path.GetDirectoryName(p.OriginalShortcut);
                string name = Path.GetFileNameWithoutExtension(p.OriginalShortcut);
                string prefix = CurrentPrefix;
                // 已带当前前缀 → 无需改名
                if (!string.IsNullOrEmpty(prefix) && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;
                // 带旧前缀或无前缀 → 统一改为当前前缀（含旧 [PW] → 新前缀的迁移）
                string baseName = StripManagedPrefix(name);
                string newPath = Path.Combine(dir, prefix + baseName + ".lnk");
                if (File.Exists(newPath))
                {
                    Log.Warn($"目标文件名已存在，跳过前缀改名：{newPath}");
                    return;
                }
                File.Move(p.OriginalShortcut, newPath);
                p.OriginalShortcut = newPath;
            }
            catch (Exception ex)
            {
                Log.Warn($"前缀改名失败（不影响指令生效）：{ex.Message}");
            }
        }

        private void TryCreateAuthFile(ProgramEntry p)
        {
            EnsureAuthMarkers(p);
        }

        /// <summary>
        /// 为指定程序补 Hookshot 授权标记（exe 级 / 目录级 + 安装目录子目录），失败只告警。
        /// 添加指令与启动静默扫描（<see cref="ScanManagedAuthMarkers"/>）共用。
        /// </summary>
        private void EnsureAuthMarkers(ProgramEntry p)
        {
            if (string.IsNullOrEmpty(p?.OriginalTarget)) return;
            // exe 级授权：<exe名>.hookshot；目录级授权：.hookshot（覆盖同目录所有 exe 及其同层启动的子进程）
            string exeDir = Path.GetDirectoryName(p.OriginalTarget);
            if (string.IsNullOrEmpty(exeDir)) return;
            foreach (string authFile in new[] { p.OriginalTarget + ".hookshot", Path.Combine(exeDir, ".hookshot") })
            {
                try
                {
                    ChildProcessAuth.WriteAuthMarker(authFile, p, "Register");
                }
                catch (Exception ex)
                {
                    Log.Warn($"无法创建 Hookshot 授权文件 {authFile}（目录可能受保护）：{ex.Message}");
                }
            }

            // 多进程程序（Electron / Chromium 系）的子进程 exe 常放在安装目录的子目录里（如
            // 百度网盘的 module\BrowserEngine）。Hookshot 要求子进程 exe 所在目录也有 .hookshot
            // 才会注入；缺失时子进程不受重定向影响，数据会写回原路径（表现为“明明重定向了还是创建了”）。
            TryAuthorizeChildDirectories(exeDir, p);
        }

        /// <summary>管理器启动及手动刷新时同步子进程授权，并清理归属本管理器的桌面诊断日志。</summary>
        public void SyncChildProcessAuth()
        {
            var sync = ChildProcessAuth.SyncAll(_cfg.Programs, Log);
            if (sync.Added > 0)
                Log.Info($"已为 {sync.Added} 个子进程补 Hookshot 授权，下次经快捷方式启动时生效");
            if (sync.Failed.Count > 0)
                Log.Warn($"以下子进程目录受保护，授权文件需手动创建：{string.Join("、", sync.Failed)}");
        }

        /// <summary>
        /// 启动后的静默授权标记扫描（T6）：只对已受管、未标记“不管理”的程序补 .hookshot。
        /// 失败（无权限等）只记日志，不弹窗、不影响启动。
        /// </summary>
        public void ScanManagedAuthMarkers()
        {
            int scanned = 0;
            foreach (var p in _cfg.Programs.ToList())
            {
                try
                {
                    if (p.Excluded || string.IsNullOrEmpty(p.OriginalShortcut) || !File.Exists(p.OriginalShortcut))
                        continue;
                    if (!ShortcutManager.IsManaged(p.OriginalShortcut, AppPaths.RuntimeRoot, out string id) ||
                        !string.Equals(id, p.Id, StringComparison.OrdinalIgnoreCase))
                        continue;
                    EnsureAuthMarkers(p);
                    scanned++;
                }
                catch (Exception ex)
                {
                    PathwinderMgt.Services.Log.Warn($"启动扫描 .hookshot 标记失败（{p.DisplayName}）：{ex.Message}");
                }
            }
            try
            {
                SyncChildProcessAuth();
            }
            catch (Exception ex)
            {
                PathwinderMgt.Services.Log.Warn($"启动扫描子进程授权失败：{ex.Message}");
            }
            PathwinderMgt.Services.Log.Info($"启动 .hookshot 扫描完成：已受管程序 {scanned} 个");
        }

        /// <summary>
        /// 为安装目录下所有包含 exe 的子目录补目录级 Hookshot 授权（.hookshot）。
        /// 安装根目录的授权由 <see cref="TryCreateAuthFile"/> 处理，这里只覆盖子目录；
        /// 目录不可写时仅告警，不影响主进程授权。
        /// </summary>
        private void TryAuthorizeChildDirectories(string installRoot, ProgramEntry program)
        {
            if (string.IsNullOrEmpty(installRoot) || !Directory.Exists(installRoot)) return;
            int created = 0;
            try
            {
                var childDirectories = Directory
                    .EnumerateFiles(installRoot, "*.exe", SearchOption.AllDirectories)
                    .Select(Path.GetDirectoryName)
                    .Where(dir => !string.IsNullOrEmpty(dir) &&
                                  !string.Equals(dir, installRoot, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase);

                foreach (string dir in childDirectories)
                {
                    string authFile = Path.Combine(dir, ".hookshot");
                    try
                    {
                        if (ChildProcessAuth.WriteAuthMarker(authFile, program, "ChildDir")) created++;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"无法创建子进程授权文件 {authFile}（目录可能受保护）：{ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"扫描子进程目录失败（不影响主进程授权）：{ex.Message}");
            }
            if (created > 0)
                Log.Info($"已为 {created} 个子进程目录补 Hookshot 授权，下次经快捷方式启动时生效");
        }

        /// <summary>
        /// 快捷方式被手动改名后，按 Id 重新关联记录（文件名与 Id 无关，改的只是记录里的路径）。
        /// 返回 true 表示已回写 OriginalShortcut / DisplayName。
        /// </summary>
        public bool TryRelinkShortcut(ProgramEntry p, Dictionary<string, List<string>> cache)
        {
            if (p == null || string.IsNullOrEmpty(p.Id)) return false;
            if (File.Exists(p.OriginalShortcut)) return false; // 记录路径仍有效，无需处理

            var candidates = CollectShortcutFiles(p, cache);
            string matched = null;

            // ① 受管快捷方式：TargetPath 里带着 runtime\<Id>\，直接按 Id 命中
            foreach (var lnk in candidates)
            {
                if (ShortcutManager.IsManaged(lnk, AppPaths.RuntimeRoot, out var id) &&
                    string.Equals(id, p.Id, StringComparison.OrdinalIgnoreCase))
                {
                    matched = lnk;
                    break;
                }
            }

            // ②③ 未添加指令的快捷方式按目标/参数里的原 exe 反推 Id；副本跳过（副本 Id 含副本名）
            if (matched == null && !p.IsCopy)
            {
                foreach (var lnk in candidates)
                {
                    if (MatchesEntryTarget(lnk, p.Id)) { matched = lnk; break; }
                }
            }

            if (matched == null) return false;

            string old = p.OriginalShortcut;
            p.OriginalShortcut = matched;
            string baseName = StripManagedPrefix(Path.GetFileNameWithoutExtension(matched));
            if (!string.IsNullOrWhiteSpace(baseName)) p.DisplayName = baseName;
            Log.Info($"快捷方式改名后已按 Id 重新关联：{p.DisplayName}（{p.Id}）{old} → {matched}");
            return true;
        }

        /// <summary>候选 .lnk：原快捷方式所在目录 + 真实桌面；排除 backups\runtime；同一次刷新内按目录缓存。</summary>
        private List<string> CollectShortcutFiles(ProgramEntry p, Dictionary<string, List<string>> cache)
        {
            var files = new List<string>();
            var dirs = new List<string>();
            string own = string.IsNullOrEmpty(p.OriginalShortcut) ? null : Path.GetDirectoryName(p.OriginalShortcut);
            if (!string.IsNullOrEmpty(own)) dirs.Add(own);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrEmpty(desktop)) dirs.Add(desktop);

            string backupRoot = Path.GetFullPath(AppPaths.BackupRoot).TrimEnd('\\');
            string runtimeRoot = Path.GetFullPath(AppPaths.RuntimeRoot).TrimEnd('\\');
            foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    string full = Path.GetFullPath(dir).TrimEnd('\\');
                    if (string.Equals(full, backupRoot, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(full, runtimeRoot, StringComparison.OrdinalIgnoreCase) ||
                        !Directory.Exists(full))
                        continue;
                    if (!cache.TryGetValue(full, out var list))
                    {
                        list = Directory.EnumerateFiles(full, "*.lnk").ToList();
                        cache[full] = list;
                    }
                    files.AddRange(list);
                }
                catch (Exception ex) { Log.Warn($"扫描快捷方式目录失败 {dir}：{ex.Message}"); }
            }
            return files;
        }

        /// <summary>数据根是否与另一条记录共用（用于阻止整目录迁移把别人的数据搬走）。</summary>
        private bool IsDataRootSharedWithOther(ProgramEntry p)
        {
            string mine;
            try { mine = Path.GetFullPath(p.DataRoot).TrimEnd('\\'); }
            catch { return false; }
            foreach (var other in _cfg.Programs)
            {
                if (ReferenceEquals(other, p)) continue;
                string theirs;
                try { theirs = Path.GetFullPath(DataVolume.ProgramDataRoot(other)).TrimEnd('\\'); }
                catch { continue; }
                if (string.Equals(mine, theirs, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>快捷方式的目标或参数首 token 是否指向该 Id 的原 exe。</summary>
        private static bool MatchesEntryTarget(string lnk, string id)
        {
            try
            {
                var info = ShortcutManager.Read(lnk);
                string target = info?.TargetPath?.Trim().Trim('"');
                if (!string.IsNullOrEmpty(target) &&
                    string.Equals(ProgramEntry.ComputeId(target), id, StringComparison.OrdinalIgnoreCase))
                    return true;
                string exe = ExtractFirstQuoted(info?.Arguments ?? "");
                return !string.IsNullOrEmpty(exe) &&
                       string.Equals(ProgramEntry.ComputeId(exe), id, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>启动/刷新维护：重连被改名的快捷方式 + 把旧名称数据目录迁移到 data\&lt;Id&gt;。</summary>
        public MaintenanceResult RunMaintenance()
        {
            var result = new MaintenanceResult();
            var cache = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in _cfg.Programs.ToList())
            {
                try
                {
                    if (TryRelinkShortcut(p, cache)) result.Relinked++;
                }
                catch (Exception ex) { Log.Warn($"快捷方式重连失败 {p.DisplayName}：{ex.Message}"); }

                try
                {
                    string target = ConfigManager.ProgramDataDir(p.Id);
                    if (string.IsNullOrWhiteSpace(p.DataRoot) ||
                        string.Equals(Path.GetFullPath(p.DataRoot).TrimEnd('\\'),
                                      Path.GetFullPath(target).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        continue;
                    // 数据根与其它记录共用（旧版拷贝缺陷留下的记录）：迁移会把另一条程序的数据整目录搬走，
                    // 必须跳过，等用户删除重复的拷贝记录后再迁移
                    if (IsDataRootSharedWithOther(p))
                    {
                        result.Pending++;
                        Log.Warn($"数据目录与其它程序共用，跳过迁移（请删除重复的拷贝记录）：{p.DisplayName} {p.DataRoot}");
                        continue;
                    }
                    // 只有“有数据的目录”才需要等程序退出；空目录直接切换数据根
                    if (!DataVolume.IsEffectivelyEmpty(p.DataRoot) && IsTargetRunning(p))
                    {
                        result.Pending++;
                        Log.Info($"数据目录待迁移（程序运行中）：{p.DisplayName} {p.DataRoot} → {target}");
                        continue;
                    }
                    if (DataVolume.MigrateToIdRoot(p, out string err))
                    {
                        result.Migrated++;
                        Log.Info($"数据目录已迁移到 Id 目录：{p.DisplayName} → {p.DataRoot}");
                        // 已受管：立即按新规则目标重写工作区 ini，避免内核仍指向旧目录
                        if (File.Exists(p.OriginalShortcut) &&
                            ShortcutManager.IsManaged(p.OriginalShortcut, AppPaths.RuntimeRoot, out _))
                        {
                            try { WorkspaceManager.Prepare(p, p.OverrideRules); }
                            catch (Exception ex) { Log.Warn($"迁移后重写 ini 失败：{p.DisplayName}：{ex.Message}"); }
                        }
                    }
                    else
                    {
                        result.Failed++;
                        Log.Warn($"数据目录迁移失败（下次启动重试）：{p.DisplayName}：{err}");
                    }
                }
                catch (Exception ex)
                {
                    result.Failed++;
                    Log.Warn($"数据目录迁移异常 {p.DisplayName}：{ex.Message}");
                }
            }
            if (result.Relinked + result.Migrated > 0) ConfigManager.Save(_cfg);
            return result;
        }

        /// <summary>一次启动/刷新维护的结果。</summary>
        public sealed class MaintenanceResult
        {
            public int Relinked;
            public int Migrated;
            public int Pending;
            public int Failed;
        }

        /// <summary>定位首个成对引号的起止索引；无成对引号时返回 false。供 Extract/StripFirstQuoted 共用。</summary>
        private static bool TryFindFirstQuoted(string s, out int start, out int end)
        {
            start = -1; end = -1;
            if (string.IsNullOrEmpty(s)) return false;
            start = s.IndexOf('"');
            if (start < 0) return false;
            end = s.IndexOf('"', start + 1);
            return end >= 0;
        }

        private static string ExtractFirstQuoted(string arguments)
        {
            if (!TryFindFirstQuoted(arguments, out int start, out int end)) return null;
            return arguments.Substring(start + 1, end - start - 1);
        }

        private static string StripFirstQuoted(string arguments)
        {
            if (string.IsNullOrEmpty(arguments)) return "";
            if (!TryFindFirstQuoted(arguments, out _, out int end)) return arguments.Trim();
            return arguments.Substring(end + 1).Trim();
        }
    }

    // ===================== 子进程授权同步 + Hookshot 日志治理（多进程程序支持）=====================

    /// <summary>
    /// Hookshot v2 对主进程授权后，注入子进程仍需逐个授权（子进程 exe 旁的 .hookshot 文件）。
    /// 微信/Chromium 类多进程程序的实际数据读写常发生在子进程，缺授权会导致重定向整体不生效。
    /// 子进程路径无法提前枚举，因此解析 Hookshot 写到桌面的日志中
    /// “Failed to inject child process ... Not authorized” 行，事后批量补授权。
    ///
    /// 日志洪水治理：LogLevel≥1 时每个被注入进程每次运行都会在桌面创建日志（实测 1=仅错误时
    /// 即使无错误也会留下空日志文件），且文件名含子进程名前缀，多次启动堆积严重。
    /// 日志头的 Module 行带 runtime\<id>\，可精确归属受管程序。策略：
    /// - 新添加指令/重建工作区时 LogLevel=2（错误+警告，用于发现被拒子进程）；
    /// - 一轮运行零拒绝警告 → 该工作区 LogLevel 降为 0（完全禁用，桌面零日志）；
    /// - 大版本更新带来新子进程目录致重定向失效时，在管理器移除并重新添加指令即可重新走收敛；
    /// - 解析完即删除可删除的日志（目标程序运行中被占用则留到下轮）。
    /// </summary>
    public static class ChildProcessAuth
    {
        public class SyncResult
        {
            public int Added;
            /// <summary>成功补授权的子进程 exe 路径（供 UI 提示用户重启生效）。</summary>
            public readonly List<string> AddedPaths = new();
            /// <summary>本轮删除的桌面日志数（含归属本管理器的孤儿日志）。</summary>
            public int LogsCleaned;
            public readonly List<string> Failed = new();
        }

        private static readonly Regex DeniedChildRegex = new(
            @"\[[WE]\]\s+(.+?)\s+-\s+Failed to inject child process:\s*Not authorized",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// 日志头 Module 行形如：Module:  D:\...\runtime\&lt;id&gt;\Hookshot.64.dll
        /// 或 Pathwinder.HookModule.64.dll。按本管理器 runtime 根识别归属，避免误删其他实例的日志。
        /// </summary>
        private static readonly Regex ModuleIdRegex = new(
            Regex.Escape(AppPaths.RuntimeRoot) + @"[\\/]+([0-9a-fA-F]{16,})[\\/]+(?:Hookshot|Pathwinder\.HookModule)\.(?:32|64)\.dll",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// 扫描桌面 Hookshot_*.log 与 Pathwinder_*.log：归属受管工作区 → 为被拒子进程补授权 →
        /// 删除日志。对全部受管程序统一执行一次。
        /// </summary>
        public static SyncResult SyncAll(IEnumerable<ProgramEntry> programs, FileLogger log)
        {
            var result = new SyncResult();
            try
            {
                // 诊断日志统一写入安装目录 logs/hookshot/，每次启动刷新后旧日志留到下次
                // 这里同时扫 hookshot/ 和 realDesktop（兼容旧版本遗留）
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                var dirs = new List<string>();
                if (Directory.Exists(AppPaths.HookshotLogDir)) dirs.Add(AppPaths.HookshotLogDir);
                if (Directory.Exists(desktop)) dirs.Add(desktop);
                if (dirs.Count == 0) return result;

                var byId = programs.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
                // id -> 本轮被拒子进程路径集合
                var deniedById = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

                foreach (string dir in dirs)
                foreach (string logFile in Directory.GetFiles(dir, "Hookshot_*.log")
                             .Concat(Directory.GetFiles(dir, "Pathwinder_*.log")))
                {
                    string[] lines;
                    try { lines = File.ReadAllLines(logFile); }
                    catch { continue; } // 被运行中进程独占，下轮再处理

                    string ownerId = null;
                    foreach (string line in lines)
                    {
                        var hm = ModuleIdRegex.Match(line);
                        if (hm.Success) { ownerId = hm.Groups[1].Value; break; }
                    }
                    // Module 行不含本管理器 runtime 根 = 其他 Hookshot 用户的日志，一律不动
                    if (ownerId == null) continue;
                    // 归属本管理器但程序已从配置移除 = 孤儿日志，直接清理
                    if (!byId.ContainsKey(ownerId))
                    {
                        try { File.Delete(logFile); result.LogsCleaned++; } catch { }
                        continue;
                    }

                    if (!deniedById.TryGetValue(ownerId, out var denied))
                    {
                        denied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        deniedById[ownerId] = denied;
                    }

                    foreach (string line in lines)
                    {
                        var m = DeniedChildRegex.Match(line);
                        if (m.Success) denied.Add(m.Groups[1].Value.Trim());
                    }

                    try { File.Delete(logFile); result.LogsCleaned++; }
                    catch { /* 占用中，下轮删除 */ }
                }

                foreach (var kv in deniedById)
                {
                    string id = kv.Key;
                    int newAuth = 0;
                    ProgramEntry owner = byId.TryGetValue(id, out var pe) ? pe : null;
                    foreach (string child in kv.Value)
                    {
                        // 系统目录子进程无法也无需授权，直接忽略
                        if (IsSystemLocation(child)) continue;
                        if (CreateAuth(child, owner, log)) { newAuth++; result.AddedPaths.Add(child); }
                        else result.Failed.Add(child);
                    }
                    result.Added += newAuth;
                    // 不再自动调整 LogLevel——由用户在详情页开关控制；这里只补授权和清日志
                    if (newAuth > 0)
                        log?.Info($"已为 {byId[id].DisplayName} 补 {newAuth} 个子进程授权，下次经 [PW] 快捷方式启动时生效");
                }

                // 扫尾：清空所有日志目录残留（诊断日志是临时的，启动即清）
                // 覆盖三处：Pathwinder logs/hookshot/、realDesktop（Hookshot DLL 写的）、重定向桌面（data\<prog>\Users\*\Desktop）
                var allLogDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (Directory.Exists(AppPaths.HookshotLogDir)) allLogDirs.Add(AppPaths.HookshotLogDir);
                if (!string.IsNullOrEmpty(desktop) && Directory.Exists(desktop)) allLogDirs.Add(desktop);

                foreach (var p in programs)
                {
                    if (p.OverrideRules == null) continue;
                    foreach (var rule in p.OverrideRules)
                    {
                        if (string.IsNullOrWhiteSpace(rule.TargetDirectory)) continue;
                        if (!Directory.Exists(rule.TargetDirectory)) continue;
                        try
                        {
                            foreach (string profile in Directory.GetDirectories(rule.TargetDirectory))
                            {
                                string desk = Path.Combine(profile, "Desktop");
                                if (Directory.Exists(desk)) allLogDirs.Add(desk);
                            }
                        }
                        catch { }
                    }
                }

                foreach (string dir in allLogDirs)
                {
                    foreach (string pattern in new[] { "Pathwinder_*.log", "Hookshot_*.log" })
                    foreach (string leftover in Directory.GetFiles(dir, pattern))
                    {
                        try { File.Delete(leftover); } catch { /* 占用中，放弃 */ }
                    }
                }
            }
            catch (Exception ex)
            {
                log?.Warn("子进程授权同步异常：" + ex.Message);
            }
            return result;
        }

        private static bool IsSystemLocation(string exePath)
        {
            string dir = Path.GetDirectoryName(exePath) ?? "";
            return dir.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.System), StringComparison.OrdinalIgnoreCase) ||
                   dir.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase) ||
                   dir.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 写 Hookshot 授权标记文件，metadata 格式让后续能追溯创建来源。
        /// - 新建时：写入完整 metadata（包含程序名、ID、创建来源、时间）。
        /// - 已存在且非 PathwinderMgt 写入（0 字节 Hookshot v2 内核或手工写的）：跳过，不动。
        /// - 已存在且为 PathwinderMgt 写入：跳过（不覆盖已有内容）。
        /// 返回值：true = 新建成功或已是我们写的，false = 写入失败。
        /// </summary>
        /// <param name="authFile">授权文件完整路径（exe 级 = &lt;exe&gt;.hookshot，目录级 = .hookshot）。</param>
        /// <param name="program">关联的受管程序；SyncAll 事后补授权时传入。</param>
        /// <param name="source">创建来源：Register=登记/更新指令，ChildDir=安装目录子进程扫描，SyncAll=Hookshot 日志事后补授权。</param>
        public static bool WriteAuthMarker(string authFile, ProgramEntry program, string source)
        {
            try
            {
                if (File.Exists(authFile))
                {
                    // 读取已存在的内容：
                    // - 0 字节：Hookshot v2 内核或手工写的，覆盖为带 metadata 的版本（Hookshot 只看 File.Exists，行为零变化）。
                    // - 已有 PathwinderMgt metadata：跳过（保留第一次创建的时间戳和来源，不覆盖）。
                    // - 有其他内容（非 PathwinderMgt）：覆盖——效果同上，覆盖后 Hookshot 行为不变，但我们有了可追溯性。
                    var fi = new FileInfo(authFile);
                    if (fi.Length == 0) { /* fall through to write metadata */ }
                    else
                    {
                        using (var sr = new StreamReader(authFile))
                        {
                            string first = sr.ReadLine();
                            if (first != null && first.StartsWith("# PathwinderMgt Hookshot", StringComparison.Ordinal))
                                return true;    // 已是我们写的，跳过
                        }
                    }
                }

                string programName = program?.DisplayName ?? "unknown";
                string programId = program?.Id ?? "unknown";
                string original = program?.OriginalTarget ?? childDirRoot(authFile);
                string ver = typeof(ChildProcessAuth).Assembly.GetName().Version?.ToString(3) ?? "?.?.?";
                string ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

                string content =
                    "# PathwinderMgt Hookshot Authorization Marker\n" +
                    "# =============================================\n" +
                    "# Created by:    PathwinderMgt v" + ver + " (dotnet-ui branch)\n" +
                    "# Program:       " + programName + "\n" +
                    "# Program Id:    " + programId + "\n" +
                    "# Original Path: " + original + "\n" +
                    "# Source:        " + source + " (" + sourceLabel(source) + ")\n" +
                    "# Created:       " + ts + "\n" +
                    "#\n" +
                    "# This file tells Hookshot v2 to inject DLLs into any process starting\n" +
                    "# from this directory (or the specific exe if this is <exe>.hookshot).\n" +
                    "# Hookshot only checks File.Exists — content is for human readability.\n";

                File.WriteAllText(authFile, content);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string sourceLabel(string source)
        {
            return source switch
            {
                "Register"  => "登记程序 / 更新指令",
                "ChildDir"  => "安装目录子进程扫描",
                "SyncAll"   => "Hookshot 日志事后补授权",
                _           => source
            };
        }

        /// <summary>给定一个 .hookshot 文件路径，反推出它所在目录（用于 original path 兜底）。</summary>
        private static string childDirRoot(string authFile)
        {
            try
            {
                string dir = Path.GetDirectoryName(authFile);
                if (string.IsNullOrEmpty(dir)) return authFile;
                string name = Path.GetFileName(authFile);
                if (name == ".hookshot") return dir;          // 目录级
                if (name.EndsWith(".hookshot", StringComparison.Ordinal))
                    return Path.Combine(dir, name.Substring(0, name.Length - ".hookshot".Length));
                return authFile;
            }
            catch { return authFile; }
        }

        /// <summary>优先 exe 级授权，失败再退目录级 .hookshot（同目录其他子进程也一并覆盖）。返回是否新建成功。</summary>
        private static bool CreateAuth(string childExePath, ProgramEntry program, FileLogger log)
        {
            string exeAuth = childExePath + ".hookshot";
            try
            {
                if (WriteAuthMarker(exeAuth, program, "SyncAll")) return true;
            }
            catch (Exception ex)
            {
                log?.Warn($"创建子进程授权失败 {exeAuth}：{ex.Message}，尝试目录级授权");
            }

            try
            {
                string dirAuth = Path.Combine(Path.GetDirectoryName(childExePath), ".hookshot");
                if (WriteAuthMarker(dirAuth, program, "SyncAll")) return true;
                log?.Warn($"目录级授权也失败 {childExePath}：{log}");
                return false;
            }
            catch (Exception ex)
            {
                log?.Warn($"目录级授权也失败 {childExePath}：{ex.Message}");
                return false;
            }
        }
    }

    // ===================== 启动清理（文档 5.3）=====================

    public class CleanupResult
    {
        public int PendingRemoved;
        public int OrphanDirsRemoved;
        public int WorkspacesRebuilt;
        public int OrphanBackupsRemoved;
        public readonly List<string> Errors = new();
    }

    public static class CleanupManager
    {
        public static CleanupResult Run(AppConfig cfg)
        {
            var log = new FileLogger(AppPaths.CleanupLogPath, "Cleanup");
            var result = new CleanupResult();
            var validIds = new HashSet<string>(cfg.Programs.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);

            // 1. pendingCleanup 优先
            foreach (string id in cfg.PendingCleanup.ToList())
            {
                try
                {
                    WorkspaceManager.Delete(id);
                    cfg.PendingCleanup.Remove(id);
                    result.PendingRemoved++;
                    log.Info($"已清理 pendingCleanup 工作区：{id}");
                }
                catch (Exception ex)
                {
                    log.Error($"pendingCleanup 工作区仍无法删除：{id}：{ex.Message}");
                    result.Errors.Add($"{id}：{ex.Message}");
                }
            }

            // 2. 扫描 runtime
            if (Directory.Exists(AppPaths.RuntimeRoot))
            {
                foreach (string dir in Directory.GetDirectories(AppPaths.RuntimeRoot))
                {
                    string id = Path.GetFileName(dir);
                    var p = cfg.FindProgram(id);
                    if (p == null)
                    {
                        // 孤儿目录；同时清理同名 pending 记录
                        try
                        {
                            Directory.Delete(dir, true);
                            cfg.PendingCleanup.Remove(id);
                            result.OrphanDirsRemoved++;
                            log.Info($"已删除孤儿工作区：{id}");
                        }
                        catch (Exception ex)
                        {
                            if (!cfg.PendingCleanup.Contains(id)) cfg.PendingCleanup.Add(id);
                            log.Error($"孤儿工作区删除失败：{id}：{ex.Message}");
                            result.Errors.Add($"{id}：{ex.Message}");
                        }
                    }
                    else
                    {
                        if (WorkspaceManager.VerifyAndRebuild(p, p.OverrideRules, log))
                            result.WorkspacesRebuilt++;
                    }
                }
            }

            // 3. 扫描 backups：对应 ID 不在配置中则删除
            if (Directory.Exists(AppPaths.BackupRoot))
            {
                foreach (string file in Directory.GetFiles(AppPaths.BackupRoot, "*.lnk"))
                {
                    string id = Path.GetFileNameWithoutExtension(file);
                    if (!validIds.Contains(id))
                    {
                        try
                        {
                            File.Delete(file);
                            result.OrphanBackupsRemoved++;
                            log.Info($"已删除孤儿备份：{id}.lnk");
                        }
                        catch (Exception ex)
                        {
                            log.Error($"孤儿备份删除失败：{id}.lnk：{ex.Message}");
                        }
                    }
                }
            }

            cfg.Settings.LastCleanupTime = DateTime.Now;
            log.Info($"清理完成：pending {result.PendingRemoved}，孤儿目录 {result.OrphanDirsRemoved}，" +
                     $"重建 {result.WorkspacesRebuilt}，孤儿备份 {result.OrphanBackupsRemoved}");
            return result;
        }
    }

    // ===================== 启动协调 =====================

    public class StartupResult
    {
        public AppConfig Config;
        public ProgramService Programs;
        public CleanupResult Cleanup;
        public bool PermissionFatal;
        /// <summary>本次启动从 Hookshot 日志中新补的子进程授权数（提示用户重启目标程序生效）。</summary>
        public int ChildAuthAdded;
        public int ChildAuthFailed;
        /// <summary>成功补授权的子进程 exe 路径列表（显示在提示中）。</summary>
        public readonly List<string> ChildAuthAddedPaths = new();
        public readonly List<string> Warnings = new();
    }

    public static class StartupCoordinator
    {
        /// <summary>启动时批量迁移：把旧 [PW] 前缀的受管快捷方式改名为当前前缀。</summary>
        private static void MigrateShortcutPrefixes(AppConfig cfg, FileLogger log)
        {
            string prefix = cfg.Settings.ShortcutPrefix;
            if (prefix == ConfigManager.LegacyPrefix) return;
            int migrated = 0;
            foreach (var p in cfg.Programs)
            {
                try
                {
                    if (string.IsNullOrEmpty(p.OriginalShortcut) || !File.Exists(p.OriginalShortcut)) continue;
                    string dir = Path.GetDirectoryName(p.OriginalShortcut);
                    string name = Path.GetFileNameWithoutExtension(p.OriginalShortcut);
                    if (!name.StartsWith(ConfigManager.LegacyPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string baseName = name.Substring(ConfigManager.LegacyPrefix.Length);
                    string newPath = Path.Combine(dir, prefix + baseName + ".lnk");
                    if (File.Exists(newPath))
                    {
                        log.Warn($"迁移前缀跳过（目标已存在）：{newPath}");
                        continue;
                    }
                    File.Move(p.OriginalShortcut, newPath);
                    p.OriginalShortcut = newPath;
                    migrated++;
                }
                catch (Exception ex)
                {
                    log.Warn($"迁移前缀失败 {p.OriginalShortcut}：{ex.Message}");
                }
            }
            if (migrated > 0)
                log.Info($"已将 {migrated} 个旧 [PW] 快捷方式迁移到新前缀「{prefix}」");
        }

        public static StartupResult Initialize()
        {
            var result = new StartupResult();

            if (!AppPaths.IsWritable())
            {
                result.PermissionFatal = true;
                return result;
            }

            AppPaths.EnsureDirs();
            var bootLog = new FileLogger(AppPaths.ManagerLogPath, "Startup");
            bootLog.Info("管理器启动");

            result.Config = ConfigManager.Load(out var warnings);
            result.Warnings.AddRange(warnings);
            foreach (var w in warnings) bootLog.Warn("配置加载警告：" + w);

            MigrateShortcutPrefixes(result.Config, bootLog);

            // 记录首次启动时间（延迟展示依据）：仅首次为空时写入，随下方无条件 Save 持久化
            result.Config.Settings.FirstLaunchTime ??= DateTime.Now;

            // payload 修复必须先于工作区校验：安装包会清空 payload（强制重新解压），
            // 若先跑清理，工作区会因 payload 缺失而重建失败，本次启动仍会使用旧 DLL。
            var missing = PayloadManager.MissingBinaries();
            if (missing.Count > 0)
            {
                // 自动修复：从 resources（zip / 解压目录）恢复缺失的二进制
                var repaired = PayloadManager.EnsurePayload();
                if (repaired.Count > 0)
                {
                    // 静默恢复：只写日志，不弹提示（无法修复时才告警）
                    bootLog.Info("payload 缺失已自动修复：" + string.Join("、", repaired));
                    missing = PayloadManager.MissingBinaries();
                }
            }
            if (missing.Count > 0)
                result.Warnings.Add("payload 目录二进制不完整且 resources 中无可修复来源，添加指令将失败，缺失：" +
                                    string.Join("、", missing));

            result.Cleanup = CleanupManager.Run(result.Config);
            bootLog.Info($"启动清理完成：待处理 {result.Cleanup.PendingRemoved}，孤儿目录 {result.Cleanup.OrphanDirsRemoved}，" +
                         $"断链重建 {result.Cleanup.WorkspacesRebuilt}，孤儿备份 {result.Cleanup.OrphanBackupsRemoved}，" +
                         $"错误 {result.Cleanup.Errors.Count}");
            foreach (var e in result.Cleanup.Errors) bootLog.Error("清理错误：" + e);

            // 快捷方式改名重连 + 旧名称数据目录迁移到 data\<Id>（程序运行中则留待下次启动）
            var maintenance = new ProgramService(result.Config).RunMaintenance();
            bootLog.Info($"快捷方式重连 {maintenance.Relinked}，数据目录迁移 {maintenance.Migrated}，" +
                         $"待迁移 {maintenance.Pending}，迁移失败 {maintenance.Failed}");
            ConfigManager.Save(result.Config);

            var v = PayloadManager.ReadVersion();
            var rv = PayloadManager.ReadResourceVersion();
            if (rv != null && (v == null || string.IsNullOrEmpty(v.Hookshot) || string.IsNullOrEmpty(v.Pathwinder)))
            {
                // 构建期版本推导失败等场景留下的空/缺失版本：静默自愈，不提示
                if (PayloadManager.RewriteVersionFromResources())
                {
                    bootLog.Info("payload version.json 缺失或为空，已按 resources 版本重写");
                    v = PayloadManager.ReadVersion();
                }
            }
            if (v != null && rv != null &&
                !string.IsNullOrEmpty(v.Hookshot) && !string.IsNullOrEmpty(v.Pathwinder) &&
                (!string.Equals(v.Hookshot, rv.Hookshot, StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(v.Pathwinder, rv.Pathwinder, StringComparison.OrdinalIgnoreCase)))
            {
                result.Warnings.Add($"resources 版本（Hookshot {rv.Hookshot} / Pathwinder {rv.Pathwinder}）" +
                                    $"与 payload（Hookshot {v.Hookshot} / Pathwinder {v.Pathwinder}）不一致，建议重新构建发布");
            }

            result.Programs = new ProgramService(result.Config);

            // 子进程授权同步 + 桌面 Hookshot 日志治理：
            // 解析上轮全部日志，为被拒子进程补授权并清理日志；LogLevel 由用户在详情页开关控制，管理器不自动改动
            var authLog = new FileLogger(AppPaths.ManagerLogPath, "ChildAuth");
            var sr = ChildProcessAuth.SyncAll(result.Config.Programs, authLog);
            result.ChildAuthAdded = sr.Added;
            result.ChildAuthFailed = sr.Failed.Count;
            result.ChildAuthAddedPaths.AddRange(sr.AddedPaths);
            if (sr.LogsCleaned > 0)
                authLog.Info($"Hookshot 日志治理：清理 {sr.LogsCleaned} 个桌面日志");
            foreach (var f in sr.Failed)
                authLog.Warn($"子进程授权失败（目录受保护）：{f}");

            ConfigManager.Save(result.Config);

            return result;
        }
    }
}
