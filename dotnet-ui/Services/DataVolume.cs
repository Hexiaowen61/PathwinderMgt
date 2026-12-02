using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PathwinderMgt.Models;

namespace PathwinderMgt.Services
{
    /// <summary>一次搬迁的结果：供界面决定是否提示“部分数据未搬走、请手动处理”。</summary>
    public sealed class MoveResult
    {
        /// <summary>是否真的执行了搬迁（旧目录不存在/为空/跳过场景为 false）。</summary>
        public bool Moved;
        /// <summary>搬迁方式（整目录移动 / 逐项移动 / 跳过原因）。</summary>
        public string Mode = "未搬迁";
        public string Source = "";
        public string Target = "";
        public int Files;
        public int Dirs;
        public TimeSpan Elapsed;

        /// <summary>失败项（路径 + 原因），最多保留 50 条，完整计数见 Failed。</summary>
        public readonly List<string> Failures = new();

        /// <summary>失败总数（含未记入 Failures 的部分）。</summary>
        public int Failed;

        internal void AddFailure(string path, string reason)
        {
            Failed++;
            if (Failures.Count < 50) Failures.Add($"{path}：{reason}");
        }
    }

    /// <summary>
    /// 规则目标目录的数据体积统计、清理与搬迁（详情页「数据占用」相关操作）。
    /// 排除规则没有目标目录，不参与统计/清理/搬迁。
    /// </summary>
    public static class DataVolume
    {
        /// <summary>程序的普通规则目标目录（去重、去空）。</summary>
        public static List<string> TargetDirs(ProgramEntry p)
        {
            var dirs = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in p.OverrideRules)
            {
                if (r.Exclude) continue;
                string dir = r.TargetDirectory?.Trim().TrimEnd('\\');
                if (string.IsNullOrWhiteSpace(dir) || !seen.Add(dir)) continue;
                dirs.Add(dir);
            }
            return dirs;
        }

        /// <summary>程序数据根目录（「打开数据目录」用）：记录里保存的 DataRoot；缺省回落到 data\&lt;Id&gt;。</summary>
        public static string ProgramDataRoot(ProgramEntry p)
        {
            if (!string.IsNullOrWhiteSpace(p.DataRoot)) return p.DataRoot;
            return ConfigManager.ProgramDataDir(p.Id);
        }

        /// <summary>
        /// 推断旧配置的数据根：优先 data\&lt;Id&gt;（已迁移），其次现有规则目标的公共父级，
        /// 再退到旧的 data\&lt;显示名&gt;（仅在该目录存在时），最后回落 data\&lt;Id&gt;。
        /// </summary>
        internal static string InferDataRoot(ProgramEntry p)
        {
            string byId = ConfigManager.ProgramDataDir(p.Id);
            if (Directory.Exists(byId)) return byId;

            var dirs = TargetDirs(p);
            string common = CommonParent(dirs);
            string sharedRoot = Path.GetFullPath(Path.Combine(AppPaths.AppDir, "data")).TrimEnd('\\');
            if (!string.IsNullOrEmpty(common))
            {
                string commonFull = Path.GetFullPath(common).TrimEnd('\\');
                // 只有一条规则时公共父级就是目标目录本身，退一级才是数据根（data\X\Users → data\X）
                if (dirs.Any(d => string.Equals(Path.GetFullPath(d).TrimEnd('\\'), commonFull,
                                               StringComparison.OrdinalIgnoreCase)))
                    commonFull = Path.GetDirectoryName(commonFull);
                // 只认可 data 目录下的推断结果，避免把外部规则目录误当数据根
                if (!string.IsNullOrEmpty(commonFull) &&
                    commonFull.StartsWith(sharedRoot + "\\", StringComparison.OrdinalIgnoreCase))
                    return commonFull;
            }

            string legacy = Path.Combine(AppPaths.AppDir, "data", ConfigManager.SafeName(p.DisplayName, p.Id));
            if (Directory.Exists(legacy)) return legacy;
            return byId;
        }

        /// <summary>
        /// 把程序数据目录迁移到 data\&lt;Id&gt;：先移动目录，再改写规则目标前缀；
        /// 前缀改写失败时把目录移回原处并返回 false（配置保持旧路径，数据不丢）。
        /// </summary>
        public static bool MigrateToIdRoot(ProgramEntry p, out string error)
        {
            error = null;
            string target = ConfigManager.ProgramDataDir(p.Id);
            string source = p.DataRoot;

            if (string.IsNullOrWhiteSpace(source))
            {
                p.DataRoot = target;
                return true;
            }

            string srcFull = Path.GetFullPath(source).TrimEnd('\\');
            string dstFull = Path.GetFullPath(target).TrimEnd('\\');
            if (string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase))
            {
                p.DataRoot = target;
                return true;
            }

            // 旧目录不存在：只需把记录指向新根
            if (!Directory.Exists(source))
            {
                p.DataRoot = target;
                return true;
            }

            // 空目录（无文件，允许空子目录）：改不了名也无所谓，直接切换数据根并尽力清理旧目录，
            // 避免常驻程序（安全软件/浏览器后台）因目录被占用而永远停在“待迁移”
            if (IsEffectivelyEmpty(source))
            {
                try { Directory.Delete(source, true); } catch { /* 空目录残留无害 */ }
                p.DataRoot = target;
                return true;
            }

            try
            {
                if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
                {
                    // 目标已有内容（例如先建过新规则）：逐项合并，同名文件保留目标侧，不覆盖
                    int skipped = MergeMove(source, target);
                    if (skipped > 0)
                        Log.Warn($"数据目录迁移合并：{p.DisplayName} 有 {skipped} 个同名文件保留在新目录，旧目录中的同名副本已跳过");
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    Directory.Move(source, target);
                }
            }
            catch (Exception ex)
            {
                error = "目录搬移失败：" + ex.Message;
                return false;
            }

            try
            {
                RewriteTargetPrefix(p, srcFull, dstFull);
            }
            catch (Exception ex)
            {
                // 回滚目录，保持配置仍指向旧路径
                try { MoveData(target, source); } catch { }
                error = "规则目标改写失败，已回滚目录：" + ex.Message;
                return false;
            }

            p.DataRoot = target;
            return true;
        }

        /// <summary>目录是否无文件（不存在或只有空子目录都算空）。</summary>
        internal static bool IsEffectivelyEmpty(string dir)
        {
            try
            {
                return !Directory.Exists(dir) ||
                       !Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any();
            }
            catch { return false; }
        }

        /// <summary>把 source 的全部内容合并进 target：同名文件保留目标侧，返回被跳过的数量。</summary>
        private static int MergeMove(string source, string target)
        {
            Directory.CreateDirectory(target);
            int skipped = 0;
            foreach (var file in Directory.EnumerateFiles(source))
            {
                string dst = Path.Combine(target, Path.GetFileName(file));
                if (File.Exists(dst)) { skipped++; continue; }
                File.Move(file, dst);
            }
            foreach (var dir in Directory.EnumerateDirectories(source))
                skipped += MergeMove(dir, Path.Combine(target, Path.GetFileName(dir)));
            try
            {
                if (!Directory.EnumerateFileSystemEntries(source).Any())
                    Directory.Delete(source);
            }
            catch { /* 残留空目录不影响使用 */ }
            return skipped;
        }

        /// <summary>把规则目标目录的旧根前缀改写为新根前缀。</summary>
        private static void RewriteTargetPrefix(ProgramEntry p, string srcFull, string dstFull)
        {
            foreach (var r in p.OverrideRules)
            {
                if (string.IsNullOrWhiteSpace(r.TargetDirectory)) continue;
                string full = Path.GetFullPath(r.TargetDirectory).TrimEnd('\\');
                if (string.Equals(full, srcFull, StringComparison.OrdinalIgnoreCase))
                    r.TargetDirectory = dstFull;
                else if (full.StartsWith(srcFull + "\\", StringComparison.OrdinalIgnoreCase))
                    r.TargetDirectory = dstFull + full.Substring(srcFull.Length);
            }
        }

        /// <summary>所有目录的最深公共父级；无公共部分或落到盘符根时返回 null。</summary>
        private static string CommonParent(List<string> dirs)
        {
            if (dirs == null || dirs.Count == 0) return null;
            string[] first = dirs[0].Split('\\');
            int len = first.Length;
            for (int i = 1; i < dirs.Count; i++)
            {
                string[] parts = dirs[i].Split('\\');
                int j = 0;
                while (j < len && j < parts.Length &&
                       string.Equals(first[j], parts[j], StringComparison.OrdinalIgnoreCase)) j++;
                len = j;
            }
            // 只剩盘符（如 "D:"）时不算有效父级
            if (len <= 1) return null;
            return string.Join("\\", first.Take(len));
        }

        /// <summary>
        /// 规范化待统计目录：去重，并去掉被其它目录包含的嵌套目录（避免同一批文件被统计两次，
        /// 例如旧的「data\程序」与新的「data\程序\规则」同时存在时）。
        /// </summary>
        public static List<string> NormalizeRoots(IEnumerable<string> dirs)
        {
            var unique = (dirs ?? Enumerable.Empty<string>())
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d.Trim().TrimEnd('\\'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(d => d.Length)
                .ToList();

            var result = new List<string>();
            foreach (string dir in unique)
            {
                bool nested = result.Any(parent =>
                    dir.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase));
                if (false == nested) result.Add(dir);
            }
            return result;
        }

        /// <summary>后台统计多个目录的合计体积（跳过无权限目录与符号链接；超时后返回已统计部分）。</summary>
        public static Task<long> MeasureAsync(IReadOnlyList<string> dirs, TimeSpan timeout)
        {
            return Task.Run(() =>
            {
                using var cts = new CancellationTokenSource(timeout);
                return Measure(dirs, cts.Token);
            });
        }

        // ---------------- 体积缓存（进入详情页先显示旧值，后台刷新；搬迁/清空后失效） ----------------

        private static readonly object CacheLock = new();
        private static readonly Dictionary<string, long> SizeCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, Task<long>> Inflight = new(StringComparer.OrdinalIgnoreCase);
        private static int _cacheGeneration;

        private static string CacheKey(IReadOnlyList<string> dirs) =>
            string.Join("|", dirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase));

        /// <summary>取缓存的体积（无缓存返回 false）。</summary>
        public static bool TryGetCachedSize(IReadOnlyList<string> dirs, out long bytes)
        {
            bytes = 0;
            if (dirs == null || dirs.Count == 0) return false;
            lock (CacheLock) return SizeCache.TryGetValue(CacheKey(dirs), out bytes);
        }

        /// <summary>作废全部体积缓存（搬迁、清空、规则目标变更后调用）。</summary>
        public static void InvalidateCache()
        {
            lock (CacheLock)
            {
                SizeCache.Clear();
                _cacheGeneration++; // 正在跑的统计结果不再写回，避免写入搬迁前的旧值
            }
        }

        /// <summary>
        /// 带缓存与并发的体积统计：同一批目录同时只跑一个统计任务，后来的调用复用同一个 Task；
        /// 统计完成后写回缓存。界面应先显示 TryGetCachedSize 的值，再 await 本方法刷新。
        /// </summary>
        public static Task<long> MeasureCachedAsync(IReadOnlyList<string> dirs, TimeSpan timeout)
        {
            if (dirs == null || dirs.Count == 0) return Task.FromResult(0L);
            string key = CacheKey(dirs);

            lock (CacheLock)
            {
                if (Inflight.TryGetValue(key, out var running)) return running;

                int generation = _cacheGeneration;
                var task = Task.Run(() =>
                {
                    using var cts = new CancellationTokenSource(timeout);
                    long total = Measure(dirs, cts.Token);
                    lock (CacheLock)
                    {
                        Inflight.Remove(key);
                        if (generation == _cacheGeneration) SizeCache[key] = total;
                    }
                    return total;
                });
                Inflight[key] = task;
                return task;
            }
        }

        private static long Measure(IReadOnlyList<string> dirs, CancellationToken token)
        {
            long total = 0;
            foreach (string root in dirs)
            {
                if (token.IsCancellationRequested) return total;
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;

                // 显式栈遍历：不依赖递归深度，单个目录无权限时只跳过该目录
                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    if (token.IsCancellationRequested) return total;
                    string dir = stack.Pop();
                    try
                    {
                        foreach (string file in Directory.EnumerateFiles(dir))
                        {
                            try { total += new FileInfo(file).Length; } catch { }
                        }
                        foreach (string sub in Directory.EnumerateDirectories(dir))
                        {
                            try
                            {
                                // 符号链接/联接点跳过，避免重复统计或陷入环
                                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                                stack.Push(sub);
                            }
                            catch { }
                        }
                    }
                    catch
                    {
                        // 无权限等：跳过整个目录
                    }
                }
            }
            return total;
        }

        /// <summary>体积可读化（1.2 GB / 356 MB / 12 KB）。</summary>
        public static string FormatSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return unit == 0 ? $"{bytes} {units[unit]}" : $"{value:0.#} {units[unit]}";
        }

        /// <summary>清空目录内容并保留目录本身（避免配置指向的目标目录消失）。</summary>
        public static void Clear(string dir)
        {
            if (!Directory.Exists(dir)) return;
            Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            InvalidateCache();
        }

        /// <summary>
        /// 搬迁数据：优先整目录移动（同盘瞬间完成、不额外占空间）；同盘移动失败（如跨盘）时逐项移动，
        /// 单项也只能复制时复制成功后再删源，语义仍是“移动”。
        /// 旧目录不存在或为空时静默跳过；新位置已有同名条目不覆盖。
        /// 返回搬迁结果（是否搬迁、方式、条数、耗时、失败清单），失败项由调用方提示用户手动处理。
        /// </summary>
        public static MoveResult MoveData(string oldDir, string newDir)
        {
            var result = new MoveResult();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                MoveDataCore(oldDir, newDir, result);
                return result;
            }
            finally
            {
                result.Elapsed = watch.Elapsed;
                InvalidateCache();
                Log.Info($"搬迁结束（{result.Mode}）：{result.Source} → {result.Target}，" +
                         $"文件 {result.Files}，目录 {result.Dirs}，失败 {result.Failed}，耗时 {result.Elapsed.TotalSeconds:0.0}s");
            }
        }

        private static void MoveDataCore(string oldDir, string newDir, MoveResult result)
        {
            if (string.IsNullOrWhiteSpace(oldDir) || string.IsNullOrWhiteSpace(newDir)) return;
            oldDir = oldDir.Trim().TrimEnd('\\');
            newDir = newDir.Trim().TrimEnd('\\');
            result.Source = oldDir;
            result.Target = newDir;
            if (string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase)) return;
            if (!Directory.Exists(oldDir)) return;
            if (!Directory.EnumerateFileSystemEntries(oldDir).Any()) return; // 空目录静默跳过

            // 新位置就在旧目录内部（如 data\X 改成 data\X\Users）：该子目录留在原处，
            // 只把旧目录的其它内容移进去。绝不能把目标目录再搬进它自己，否则会无限递归、目录无限嵌套。
            bool nested = IsInside(newDir, oldDir);
            if (!nested && IsInside(oldDir, newDir))
            {
                // 旧目录本就在新位置内部：原样保留即可，把子目录往上摊平容易重名覆盖
                result.Mode = "跳过：旧目录已在新位置内部";
                Log.Info($"搬迁跳过：旧目录已在新位置内部 {oldDir} → {newDir}");
                return;
            }

            if (!nested && Directory.Exists(newDir) && Directory.EnumerateFileSystemEntries(newDir).Any())
            {
                result.Mode = "跳过：新目标目录已有内容";
                Log.Warn($"搬迁跳过：新目标目录已有内容 {newDir}");
                return;
            }

            string parent = Path.GetDirectoryName(newDir);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            if (!nested)
            {
                try
                {
                    Directory.Move(oldDir, newDir);
                    result.Moved = true;
                    result.Mode = "整目录移动";
                    Log.Info($"已搬迁规则目标目录数据（整目录移动）：{oldDir} → {newDir}");
                    return;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Log.Warn($"整目录移动失败，改为逐项移动：{oldDir} → {newDir}：{ex.Message}");
                }
            }

            result.Mode = "逐项移动";
            MoveEntries(oldDir, newDir, nested ? newDir : null, result);
            result.Moved = true;

            // 旧目录搬空后删掉（嵌套场景下新位置就在里面，不能删）
            if (!nested && Directory.Exists(oldDir) && !Directory.EnumerateFileSystemEntries(oldDir).Any())
            {
                try { Directory.Delete(oldDir); } catch { }
            }
            if (result.Failed > 0)
                Log.Warn($"部分条目未能搬迁（已在新位置保留副本）：{oldDir} → {newDir}，失败 {result.Failed} 项");
            Log.Info($"已搬迁规则目标目录数据（逐项移动）：{oldDir} → {newDir}");
        }

        /// <summary>
        /// 把源目录下的条目逐个移动到目标：目标已有同名目录时合并进去（不中断搬迁），
        /// 同名文件以较新的一方为准；跳过 skip 指定的目录。失败项计入 result.Failures。
        /// </summary>
        private static void MoveEntries(string source, string target, string skip, MoveResult result)
        {
            Directory.CreateDirectory(target);
            foreach (string entry in Directory.EnumerateFileSystemEntries(source).ToList())
            {
                string entryPath = entry.TrimEnd('\\');
                // 目标自身（或包含目标的上层条目）一律跳过，防止搬进自己内部导致无限嵌套
                if (skip != null && string.Equals(entryPath, skip, StringComparison.OrdinalIgnoreCase)) continue;
                if (IsInside(target, entryPath)) continue;

                bool isDir = Directory.Exists(entryPath);
                string dest = Path.Combine(target, Path.GetFileName(entryPath));

                // 目标已有同名目录（此前已被重定向写入过）：合并后清掉旧位置，不能直接放弃
                if (isDir && Directory.Exists(dest))
                {
                    MoveEntries(entryPath, dest, null, result);
                    try
                    {
                        // 只读目录（如应用的 Documents）无法直接删除，清掉标记再清理
                        ClearReadOnly(entryPath);
                        if (!Directory.EnumerateFileSystemEntries(entryPath).Any()) Directory.Delete(entryPath, true);
                        else
                        {
                            result.AddFailure(entryPath, "合并后旧目录仍有残留");
                            Log.Warn($"合并后旧目录仍有残留：{entryPath}");
                        }
                    }
                    catch (Exception ex)
                    {
                        result.AddFailure(entryPath, ex.Message);
                        Log.Warn($"合并后清理旧目录失败：{entryPath}：{ex.Message}");
                    }
                    continue;
                }

                // 同名文件两边都有：保留较新的一份，把旧位置里的那份删掉
                if (!isDir && File.Exists(dest))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(entryPath) > File.GetLastWriteTimeUtc(dest))
                        {
                            ClearReadOnly(dest);
                            File.Copy(entryPath, dest, true);
                        }
                        ClearReadOnly(entryPath);
                        File.Delete(entryPath);
                        result.Files++;
                    }
                    catch (Exception ex)
                    {
                        result.AddFailure(entryPath, ex.Message);
                        Log.Warn($"同名文件合并失败：{entryPath} → {dest}：{ex.Message}");
                    }
                    continue;
                }

                if (Directory.Exists(dest) || File.Exists(dest))
                {
                    result.AddFailure(entryPath, "目标同名但类型不同");
                    Log.Warn($"搬迁跳过（目标同名且类型不同）：{entryPath} → {dest}");
                    continue;
                }

                try
                {
                    if (isDir)
                    {
                        Directory.Move(entryPath, dest);
                        result.Dirs++;
                    }
                    else
                    {
                        File.Move(entryPath, dest);
                        result.Files++;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // 跨盘不支持移动：复制成功后删除源（语义仍是移动）
                    Log.Warn($"移动条目失败，改为复制后删除：{entryPath} → {dest}：{ex.Message}");
                    try
                    {
                        if (isDir)
                        {
                            CopyThenDelete(entryPath, dest);
                            result.Dirs++;
                        }
                        else
                        {
                            File.Copy(entryPath, dest, true);
                            ClearReadOnly(entryPath);
                            File.Delete(entryPath);
                            result.Files++;
                        }
                    }
                    catch (Exception ex2)
                    {
                        result.AddFailure(entryPath, ex2.Message);
                        Log.Error($"搬迁条目失败：{entryPath} → {dest}：{ex2.Message}");
                    }
                }
            }
        }

        /// <summary>兜底：先完整复制到目标，成功后再删源目录；只读标记会阻止删除，先清掉。</summary>
        private static void CopyThenDelete(string source, string target)
        {
            if (IsInside(target, source))
                throw new IOException($"拒绝把目录复制到自身内部：{source} → {target}");
            CopyDirectory(source, target);
            ClearReadOnly(source);
            Directory.Delete(source, true);
        }

        /// <summary>
        /// 清除目录树里的只读标记：Windows 下只读目录/文件无法删除，
        /// 清理旧位置前必须先清（例如应用给 Documents 目录设了只读）。
        /// </summary>
        private static void ClearReadOnly(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    foreach (string dir in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories))
                        SetWritable(dir, true);
                    foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                        SetWritable(file, false);
                    SetWritable(path, true);
                }
                else if (File.Exists(path)) SetWritable(path, false);
            }
            catch (Exception ex)
            {
                Log.Warn($"清除只读标记失败：{path}：{ex.Message}");
            }
        }

        private static void SetWritable(string path, bool isDir)
        {
            try
            {
                FileAttributes attr = File.GetAttributes(path);
                if ((attr & FileAttributes.ReadOnly) == 0) return;
                File.SetAttributes(path, attr & ~FileAttributes.ReadOnly);
            }
            catch
            {
                // 单项失败不影响其它条目
            }
        }

        /// <summary>判断 path 是否等于 parent 或位于其内部（按目录边界比较，避免同名前缀误判）。</summary>
        private static bool IsInside(string path, string parent)
        {
            string p = Path.GetFullPath(path).TrimEnd('\\');
            string root = Path.GetFullPath(parent).TrimEnd('\\');
            if (string.Equals(p, root, StringComparison.OrdinalIgnoreCase)) return true;
            return p.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (string file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
            foreach (string sub in Directory.EnumerateDirectories(source))
                CopyDirectory(sub, Path.Combine(target, Path.GetFileName(sub)));
        }
    }
}
