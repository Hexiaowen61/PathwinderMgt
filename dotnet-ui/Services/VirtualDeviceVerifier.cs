using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using PathwinderMgt.Models;

namespace PathwinderMgt.Services
{
    /// <summary>虚拟设备单项验证状态。</summary>
    public enum VirtVerifyState
    {
        /// <summary>该项未配置（不参与判断，界面显示 —）。</summary>
        Unconfigured,
        /// <summary>已配置但日志中未观测到命中（界面显示 ✗）。</summary>
        NotDetected,
        /// <summary>已配置且日志中观测到命中（界面显示 ✓）。</summary>
        Passed
    }

    /// <summary>一次验证的结果。</summary>
    public sealed class VirtVerifyResult
    {
        public VirtVerifyState MachineGuid;
        public VirtVerifyState ComputerName;
        public VirtVerifyState MacAddress;
        public VirtVerifyState DiskSerial;
        public VirtVerifyState Domain;

        /// <summary>归属本程序的日志文件数。</summary>
        public int LogFilesScanned;

        /// <summary>人类可读的命中明细（每项命中一条）。</summary>
        public List<string> Details { get; } = new List<string>();
    }

    /// <summary>
    /// 扫描真实桌面与本程序重定向桌面的 Pathwinder_*.log，判断各虚拟设备字段是否被目标程序命中。
    /// 纯静态、无 UI 依赖，便于单元测试。归属判定复用 Manager.ModuleIdRegex 的思路：
    /// 从日志里的 DLL 路径提取 runtime id，等于当前程序 id 才算本程序日志。
    /// </summary>
    public static class VirtualDeviceVerifier
    {
        // 与 Manager.ModuleIdRegex 一致：日志中一行记录了被注入 DLL 的完整路径，其中含 runtime id。
        private static readonly Regex OwnerIdRegex = new Regex(
            Regex.Escape(AppPaths.RuntimeRoot) +
            @"[\\/]+([0-9a-fA-F]{16,})[\\/]+(?:Hookshot|Pathwinder\.HookModule)\.(?:32|64)\.dll",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // 注册表 / 计算机名 / MAC：[VirtualDevice] <api> 命中 [<值名>] -> 返回 <值>
        // 值名是可选的：RegQueryValueExW 有值名 (MachineGuid), GetAdaptersInfo 没有。
        // 关键设计："命中" 必须匹配, 值名用 (?:(?<name>(?!->)\S+)\s+)? 包住 —
        // (?!->) 负向前瞻防止 (?<name>\S+) 把箭头的 - 当成值名吃掉。
        private static readonly Regex HitRegex = new Regex(
            @"\[VirtualDevice\]\s+(?<api>RegQueryValueExW|RegGetValueW|GetComputerNameW|GetComputerNameExW|GetAdaptersInfo|GetAdaptersAddresses)\s+命中\s+(?:(?<name>(?!->)\S+)\s+)?->\s*返回\s+(?<val>.+?)\s*$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // 磁盘序列号：[VirtualDevice] DeviceIoControl 磁盘序列号命中 -> 返回 <值>
        private static readonly Regex DiskHitRegex = new Regex(
            @"\[VirtualDevice\]\s+DeviceIoControl 磁盘序列号命中\s*->\s*返回\s+(?<val>.+?)\s*$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static VirtVerifyResult Verify(ProgramEntry p)
        {
            var result = new VirtVerifyResult();
            var vd = p?.VirtualDevice;
            bool enabled = vd?.Enabled == true;

            // 初始态：已配置 → NotDetected，未配置 → Unconfigured
            result.MachineGuid = (enabled && !string.IsNullOrWhiteSpace(vd.MachineGuid)) ? VirtVerifyState.NotDetected : VirtVerifyState.Unconfigured;
            result.ComputerName = (enabled && !string.IsNullOrWhiteSpace(vd.ComputerName)) ? VirtVerifyState.NotDetected : VirtVerifyState.Unconfigured;
            result.MacAddress = (enabled && !string.IsNullOrWhiteSpace(vd.MacAddress)) ? VirtVerifyState.NotDetected : VirtVerifyState.Unconfigured;
            result.DiskSerial = (enabled && !string.IsNullOrWhiteSpace(vd.DiskSerial)) ? VirtVerifyState.NotDetected : VirtVerifyState.Unconfigured;
            result.Domain = (enabled && !string.IsNullOrWhiteSpace(vd.Domain)) ? VirtVerifyState.NotDetected : VirtVerifyState.Unconfigured;

            foreach (string dir in CollectScanDirs(p))
            {
                string[] files;
                try { files = Directory.GetFiles(dir, "Pathwinder_*.log"); }
                catch { continue; }

                foreach (string file in files)
                {
                    // 跳过过期日志（2 小时内修改）：关掉目标程序后旧日志自动失效，
                    // 避免用陈旧命中误导验证结果。2h 足够覆盖"启动→操作→退出"完整流程。
                    try
                    {
                        var fi = new FileInfo(file);
                        if (fi.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-2)) continue;
                    }
                    catch { continue; }

                    string[] lines;
                    try { lines = ReadAllLinesShare(file); }
                    catch { continue; } // 被运行中进程独占，跳过

                    // 归属：取第一条含 runtime id 的模块行
                    string ownerId = null;
                    foreach (string line in lines)
                    {
                        var m = OwnerIdRegex.Match(line);
                        if (m.Success) { ownerId = m.Groups[1].Value; break; }
                    }
                    if (ownerId == null || !ownerId.Equals(p.Id, StringComparison.OrdinalIgnoreCase))
                        continue;

                    result.LogFilesScanned++;

                    foreach (string line in lines)
                    {
                        if (!line.Contains("[VirtualDevice]")) continue;

                        var hm = HitRegex.Match(line);
                        if (hm.Success)
                        {
                            ApplyHit(result, vd, hm.Groups["api"].Value,
                                hm.Groups["name"].Success ? hm.Groups["name"].Value : null,
                                hm.Groups["val"].Value);
                            continue;
                        }

                        var dm = DiskHitRegex.Match(line);
                        if (dm.Success &&
                            result.DiskSerial == VirtVerifyState.NotDetected &&
                            ValueEquals(dm.Groups["val"].Value, vd.DiskSerial))
                        {
                            result.DiskSerial = VirtVerifyState.Passed;
                            result.Details.Add($"磁盘序列号：命中 DeviceIoControl → {vd.DiskSerial}");
                        }
                    }
                }
            }

            return result;
        }

        private static void ApplyHit(VirtVerifyResult result, VirtualDeviceSettings vd, string api, string name, string val)
        {
            switch (api)
            {
                case "GetComputerNameExW" when name == "Domain":
                    if (result.Domain == VirtVerifyState.NotDetected &&
                        ValueEquals(val, vd.Domain))
                    {
                        result.Domain = VirtVerifyState.Passed;
                        result.Details.Add($"DNS 域名：命中 GetComputerNameExW(Domain) → {vd.Domain}");
                    }
                    break;

                case "RegQueryValueExW":
                case "RegGetValueW":
                    if (result.MachineGuid == VirtVerifyState.NotDetected &&
                        IsMachineGuidName(name) &&
                        ValueEquals(val, vd.MachineGuid))
                    {
                        result.MachineGuid = VirtVerifyState.Passed;
                        result.Details.Add($"MachineGuid：命中 {api}（{name}）→ {vd.MachineGuid}");
                    }
                    break;

                case "GetComputerNameW":
                case "GetComputerNameExW":
                    if (result.ComputerName == VirtVerifyState.NotDetected &&
                        ValueEquals(val, vd.ComputerName))
                    {
                        result.ComputerName = VirtVerifyState.Passed;
                        result.Details.Add($"计算机名：命中 {api} → {vd.ComputerName}");
                    }
                    break;

                case "GetAdaptersInfo":
                case "GetAdaptersAddresses":
                    if (result.MacAddress == VirtVerifyState.NotDetected &&
                        ValueEquals(val, vd.MacAddress))
                    {
                        result.MacAddress = VirtVerifyState.Passed;
                        result.Details.Add($"MAC：命中 {api} → {vd.MacAddress}");
                    }
                    break;
            }
        }

        /// <summary>内核把 MachineGuid 与 ComputerHardwareId 都用 MachineGuid 回答（见 SpoofHooks.cpp）。</summary>
        private static bool IsMachineGuidName(string name) =>
            !string.IsNullOrWhiteSpace(name) &&
            (name.Equals("MachineGuid", StringComparison.OrdinalIgnoreCase) ||
             name.Equals("ComputerHardwareId", StringComparison.OrdinalIgnoreCase));

        private static bool ValueEquals(string logged, string configured) =>
            string.Equals((logged ?? "").Trim(), (configured ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

        /// <summary>收集要扫描的桌面目录：真实桌面 + 本程序各规则目标目录下的 &lt;user&gt;\Desktop。</summary>
        private static List<string> CollectScanDirs(ProgramEntry p)
        {
            var dirs = new List<string>();

            // 诊断日志统一写入安装目录 logs/hookshot/
            if (Directory.Exists(AppPaths.HookshotLogDir))
                dirs.Add(AppPaths.HookshotLogDir);

            // 兼容旧版本：历史遗留日志可能还在 realDesktop
            string realDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrEmpty(realDesktop) && Directory.Exists(realDesktop))
                dirs.Add(realDesktop);

            // 兼容旧版本：重定向桌面（data\<prog>\Users\*\Desktop）也可能有遗留 Pathwinder_*.log
            if (p?.OverrideRules != null)
            {
                foreach (var rule in p.OverrideRules)
                {
                    if (string.IsNullOrWhiteSpace(rule.TargetDirectory)) continue;
                    if (!Directory.Exists(rule.TargetDirectory)) continue;
                    try
                    {
                        foreach (string profile in Directory.GetDirectories(rule.TargetDirectory))
                        {
                            string desk = Path.Combine(profile, "Desktop");
                            if (Directory.Exists(desk)) dirs.Add(desk);
                        }
                    }
                    catch { }
                }
            }

            return dirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>允许读取仍在写入的日志（FileShare.ReadWrite | Delete），单个失败由调用方处理。</summary>
        private static string[] ReadAllLinesShare(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            var list = new List<string>();
            string line;
            while ((line = sr.ReadLine()) != null) list.Add(line);
            return list.ToArray();
        }
    }
}
