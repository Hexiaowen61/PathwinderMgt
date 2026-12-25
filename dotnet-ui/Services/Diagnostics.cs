using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PathwinderMgt.Models;

namespace PathwinderMgt.Services
{
    /// <summary>单项诊断结果：名称、是否通过、详情。</summary>
    public sealed class DiagnosticItem
    {
        public string Name { get; init; } = "";
        public bool Passed { get; init; }
        public string Detail { get; init; } = "";
    }

    /// <summary>
    /// 一键诊断：只做文件系统层面的检查（不枚举进程模块，避免管理器与目标程序位数不一致的限制）。
    /// 覆盖：快捷方式指向、.hookshot 授权标记、工作区 ini、规则目标目录可写性、规则校验。
    /// </summary>
    public static class Diagnostics
    {
        public static List<DiagnosticItem> Run(ProgramEntry p, List<Rule> rules)
        {
            var items = new List<DiagnosticItem>();
            rules ??= new List<Rule>();

            CheckShortcut(p, items);
            string exeDir = CheckRootMarker(p, items);
            CheckChildMarkers(exeDir, items);
            CheckIni(p, rules, items);
            CheckTargetDirs(rules, items);
            CheckRules(rules, items);
            return items;
        }

        /// <summary>快捷方式存在且指向本程序的工作区 Hookshot exe。</summary>
        private static void CheckShortcut(ProgramEntry p, List<DiagnosticItem> items)
        {
            string name = Loc.T("L_Prog_DiagShortcut");
            try
            {
                if (!File.Exists(p.OriginalShortcut))
                {
                    items.Add(new DiagnosticItem
                    {
                        Name = name,
                        Passed = false,
                        Detail = Loc.T("L_Prog_DiagShortcutMissing", p.OriginalShortcut)
                    });
                    return;
                }
                bool managed = ShortcutManager.IsManaged(p.OriginalShortcut, AppPaths.RuntimeRoot, out string id) &&
                               string.Equals(id, p.Id, StringComparison.OrdinalIgnoreCase);
                items.Add(new DiagnosticItem
                {
                    Name = name,
                    Passed = managed,
                    Detail = managed
                        ? Loc.T("L_Prog_DiagManagedOk", WorkspaceManager.HookshotExePath(p))
                        : Loc.T("L_Prog_DiagNotManaged")
                });
            }
            catch (Exception ex)
            {
                items.Add(new DiagnosticItem { Name = name, Passed = false, Detail = ex.Message });
            }
        }

        /// <summary>主 exe 目录的授权标记（exe 级 &lt;exe&gt;.hookshot 或目录级 .hookshot）。返回安装目录。</summary>
        private static string CheckRootMarker(ProgramEntry p, List<DiagnosticItem> items)
        {
            string name = Loc.T("L_Prog_DiagAuthRoot");
            string exeDir = null;
            try
            {
                if (!File.Exists(p.OriginalTarget))
                {
                    items.Add(new DiagnosticItem
                    {
                        Name = name,
                        Passed = false,
                        Detail = Loc.T("L_Prog_DiagNoProgram", p.OriginalTarget)
                    });
                    return null;
                }
                exeDir = Path.GetDirectoryName(p.OriginalTarget);
                string exeAuth = p.OriginalTarget + ".hookshot";
                string dirAuth = string.IsNullOrEmpty(exeDir) ? null : Path.Combine(exeDir, ".hookshot");
                string found = File.Exists(exeAuth) ? exeAuth : (dirAuth != null && File.Exists(dirAuth) ? dirAuth : null);
                items.Add(new DiagnosticItem
                {
                    Name = name,
                    Passed = found != null,
                    Detail = found != null
                        ? Loc.T("L_Prog_DiagMarkerOk", found)
                        : Loc.T("L_Prog_DiagMarkerMissing", dirAuth ?? exeAuth)
                });
            }
            catch (Exception ex)
            {
                items.Add(new DiagnosticItem { Name = name, Passed = false, Detail = ex.Message });
            }
            return exeDir;
        }

        /// <summary>安装目录子目录（含子进程 exe）的 .hookshot 标记。</summary>
        private static void CheckChildMarkers(string exeDir, List<DiagnosticItem> items)
        {
            string name = Loc.T("L_Prog_DiagAuthChildren");
            if (string.IsNullOrEmpty(exeDir) || !Directory.Exists(exeDir))
            {
                items.Add(new DiagnosticItem { Name = name, Passed = false, Detail = Loc.T("L_Prog_DiagChildNone") });
                return;
            }
            try
            {
                var dirs = Directory.EnumerateFiles(exeDir, "*.exe", SearchOption.AllDirectories)
                    .Select(Path.GetDirectoryName)
                    .Where(d => !string.IsNullOrEmpty(d) && !string.Equals(d, exeDir, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (dirs.Count == 0)
                {
                    items.Add(new DiagnosticItem { Name = name, Passed = true, Detail = Loc.T("L_Prog_DiagChildNone") });
                    return;
                }
                var missing = dirs.Where(d => !File.Exists(Path.Combine(d, ".hookshot"))).ToList();
                items.Add(new DiagnosticItem
                {
                    Name = name,
                    Passed = missing.Count == 0,
                    Detail = missing.Count == 0
                        ? Loc.T("L_Prog_DiagChildOk", dirs.Count)
                        : Loc.T("L_Prog_DiagChildMissing", string.Join("、", missing))
                });
            }
            catch (Exception ex)
            {
                items.Add(new DiagnosticItem { Name = name, Passed = false, Detail = ex.Message });
            }
        }

        /// <summary>工作区 Pathwinder.ini / Hookshot.ini 存在、非空且与当前配置一致。</summary>
        private static void CheckIni(ProgramEntry p, List<Rule> rules, List<DiagnosticItem> items)
        {
            string name = Loc.T("L_Prog_DiagIni");
            try
            {
                string dir = AppPaths.WorkDir(p.Id);
                string iniPath = Path.Combine(dir, "Pathwinder.ini");
                string hookPath = Path.Combine(dir, "Hookshot.ini");
                var problems = new List<string>();

                if (!File.Exists(iniPath) || new FileInfo(iniPath).Length == 0)
                    problems.Add(Loc.T("L_Prog_DiagIniMissing", "Pathwinder.ini"));
                else if (!SameIniContent(File.ReadAllText(iniPath), IniWriter.Build(rules, p.RedirectMode, p.VirtualDevice, p.HookshotLogEnabled, p.CpiwInjectionEnabled, p.CpiwExcludeSubstrings, p.CauInjectionEnabled, p.CauExcludeSubstrings)))
                    problems.Add(Loc.T("L_Prog_DiagIniStale", "Pathwinder.ini"));

                if (!File.Exists(hookPath) || new FileInfo(hookPath).Length == 0)
                    problems.Add(Loc.T("L_Prog_DiagIniMissing", "Hookshot.ini"));
                else if (!SameIniContent(File.ReadAllText(hookPath), WorkspaceManager.BuildHookshotIni(p.HookshotLogEnabled)))
                    problems.Add(Loc.T("L_Prog_DiagIniStale", "Hookshot.ini"));

                items.Add(new DiagnosticItem
                {
                    Name = name,
                    Passed = problems.Count == 0,
                    Detail = problems.Count == 0
                        ? Loc.T("L_Prog_DiagIniOk", dir)
                        : string.Join("；", problems)
                });
            }
            catch (Exception ex)
            {
                items.Add(new DiagnosticItem { Name = name, Passed = false, Detail = ex.Message });
            }
        }

        /// <summary>ini 文本比对：忽略行尾空白与首尾空行（手工加的行外内容仍视为不一致）。</summary>
        private static bool SameIniContent(string actual, string expected)
        {
            static List<string> Normalize(string text) => (text ?? "")
                .Split('\n')
                .Select(l => l.TrimEnd('\r', ' ', '\t'))
                .Where(l => l.Length > 0)
                .ToList();
            return Normalize(actual).SequenceEqual(Normalize(expected), StringComparer.Ordinal);
        }

        /// <summary>每个已启用普通规则的目标目录存在且可写（写临时文件再删）。停用规则不写入 ini、对该程序不生效，因此不参与检查。</summary>
        private static void CheckTargetDirs(List<Rule> rules, List<DiagnosticItem> items)
        {
            string name = Loc.T("L_Prog_DiagTargets");
            var targets = rules.Where(r => r.Enabled && !r.Exclude && !string.IsNullOrWhiteSpace(r.TargetDirectory)).ToList();
            if (targets.Count == 0)
            {
                items.Add(new DiagnosticItem { Name = name, Passed = true, Detail = Loc.T("L_Prog_DiagNoRules") });
                return;
            }
            var problems = new List<string>();
            foreach (var r in targets)
            {
                string dir = r.TargetDirectory.Trim();
                if (!Directory.Exists(dir))
                {
                    problems.Add(Loc.T("L_Prog_DiagTargetMissing", dir));
                    continue;
                }
                try
                {
                    string probe = Path.Combine(dir, ".pw-diag-probe");
                    File.WriteAllText(probe, "");
                    File.Delete(probe);
                }
                catch
                {
                    problems.Add(Loc.T("L_Prog_DiagTargetDenied", dir));
                }
            }
            items.Add(new DiagnosticItem
            {
                Name = name,
                Passed = problems.Count == 0,
                Detail = problems.Count == 0
                    ? Loc.T("L_Prog_DiagTargetOkAll", targets.Count)
                    : string.Join("；", problems)
            });
        }

        /// <summary>规则集校验（含排除规则的源目录检查）。</summary>
        private static void CheckRules(List<Rule> rules, List<DiagnosticItem> items)
        {
            string name = Loc.T("L_Prog_DiagRules");
            try
            {
                string err = rules.Count == 0 ? Loc.T("L_Rule_NoEffectiveRules") : RuleValidator.ValidateList(rules);
                items.Add(new DiagnosticItem
                {
                    Name = name,
                    Passed = err == null,
                    Detail = err ?? Loc.T("L_Prog_DiagRulesOk", rules.Count)
                });
            }
            catch (Exception ex)
            {
                items.Add(new DiagnosticItem { Name = name, Passed = false, Detail = ex.Message });
            }
        }
    }
}
