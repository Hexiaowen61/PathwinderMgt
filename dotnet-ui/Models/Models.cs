using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PathwinderMgt.Models
{
    /// <summary>重定向规则，对应 Pathwinder.ini 中的一个 [FilesystemRule:名称] 块</summary>
    public class Rule
    {
        public string Name { get; set; } = "";
        public string OriginDirectory { get; set; } = "";
        public string TargetDirectory { get; set; } = "";
        public List<string> FilePatterns { get; set; } = new();

        /// <summary>内置规则（用户 AppData 重定向）：可编辑、不可删除，缺失时自动补回</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool BuiltIn { get; set; }

        /// <summary>
        /// 规则级重定向模式（Simple / SimplePro / Overlay）；null = 跟随程序级 ProgramEntry.RedirectMode。
        /// 详情页「模式切换」选“自定义”时才为各规则赋独立值；任一规则该值非空即视为自定义状态。
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string RedirectMode { get; set; }

        /// <summary>
        /// 排除规则（直通例外）：ini 中只写 OriginDirectory 与 Exclude = true，不做重定向。
        /// 用于把输入法数据等第三方目录从父规则中排除（不写 TargetDirectory / RedirectMode / FilePattern）。
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Exclude { get; set; }

        /// <summary>
        /// 规则是否启用。停用的规则仍保留在列表中（方便随时重新启用），但写 ini 时会被跳过，
        /// 因此对该程序不生效。默认 true；旧配置缺少该字段时反序列化为 true，保持原有行为。
        /// </summary>
        public bool Enabled { get; set; } = true;

        public Rule Clone() => new()
        {
            Name = Name,
            OriginDirectory = OriginDirectory,
            TargetDirectory = TargetDirectory,
            FilePatterns = new List<string>(FilePatterns),
            BuiltIn = BuiltIn,
            RedirectMode = RedirectMode,
            Exclude = Exclude,
            Enabled = Enabled
        };
    }

    /// <summary>被管理的程序（config.json 中 programs 的一项）</summary>
    public class ProgramEntry
    {
        public const string X86 = "x86";
        public const string X64 = "x64";

        public string Id { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string OriginalShortcut { get; set; } = "";
        public string OriginalTarget { get; set; } = "";
        public string OriginalArguments { get; set; } = "";
        public string OriginalWorkingDir { get; set; } = "";

        /// <summary>重定向模式：Simple（严格隔离，默认）/ SimplePro（Simple+读回退，不隔离）/ Overlay（合并目录视图）。写入 Pathwinder.ini 各规则节的 RedirectMode 行（Simple 省略该行）。</summary>
        public const string RedirectModeSimple = "Simple";
        public const string RedirectModeSimplePro = "SimplePro";
        public const string RedirectModeOverlay = "Overlay";
        public string RedirectMode { get; set; } = RedirectModeSimple;

        /// <summary>本程序生效的规则集（登记时从全局内置模板自动带入一条默认规则，可编辑）</summary>
        public List<Rule> OverrideRules { get; set; } = new();
        public string Architecture { get; set; } = X64;

        /// <summary>是否同时开启 Hookshot 与 Pathwinder 诊断日志（默认关闭；开启时两者均为 LogLevel=5）。</summary>
        public bool HookshotLogEnabled { get; set; } = false;

        /// <summary>CPIW 强注入钩子：默认关闭。勾选后为该程序安装 CreateProcessInternalW 钩子，
        /// 对直调 CPIW 启动的子进程强制挂起并注入 Pathwinder（用于堵住 Chromium/CEF 写缓存穿透）。</summary>
        public bool CpiwInjectionEnabled { get; set; } = false;

        /// <summary>CPIW 强注入的子进程命令行排除子串。命令行包含任一子串的子进程放行、不注入。
        /// 默认 "--type=compute-only-renderer"：仅放行 Acrobat 中注入即崩溃的 compute-only-renderer；
        /// 不可用宽泛的 "--type="——它会连带放行 AdobeCollabSync 的 --type=collab-renderer，
        /// 使 LocalLow\Adobe\Acrobat 同步缓存绕过重定向、直接写穿到真实路径。</summary>
        public List<string> CpiwExcludeSubstrings { get; set; } = new() { "--type=compute-only-renderer" };
        public bool CauInjectionEnabled { get; set; } = false;
        public List<string> CauExcludeSubstrings { get; set; } = new() { "--type=compute-only-renderer" };

        /// <summary>标记为"不管理"：主列表仅保留详情入口，全部添加/全部移除/删除全部记录等批量操作自动跳过。</summary>
        public bool Excluded { get; set; } = false;

        /// <summary>虚拟设备指纹：启用后 Pathwinder 内核 hook 会拦截相关 API 返回这里配置的值。
        /// 空字符串表示"该项不伪装"，仅设置的字段会被 hook 替换。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public VirtualDeviceSettings VirtualDevice { get; set; }

        /// <summary>是否已读完虚拟设备验证的首次引导；为 true 后才显示「验证」按钮。</summary>
        public bool VirtualGuideDone { get; set; }

        /// <summary>是否为拷贝生成的记录（拷贝功能文档）：落点快捷方式是拷贝时生成的副本，删除记录时直接删除该文件，不恢复备份。</summary>
        public bool IsCopy { get; set; } = false;

        /// <summary>
        /// 程序数据根目录（绝对路径）。新建记录为 data\&lt;Id&gt;，不再随快捷方式名称变化；
        /// 旧配置在 Normalize 中按现有规则目标推断补齐，迁移到 data\&lt;Id&gt; 后更新。
        /// </summary>
        public string DataRoot { get; set; } = "";

        /// <summary>程序 ID = SHA256(原 exe 完整路径) 取前 16 位十六进制（文档 5.1.2）</summary>
        public static string ComputeId(string exeFullPath)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(exeFullPath.Trim()));
            return Convert.ToHexString(hash).Substring(0, 16).ToLowerInvariant();
        }
    }

    /// <summary>虚拟设备指纹配置：启用后写入 Pathwinder.ini，由内核 hook 在运行时替换真实值。
    /// 空值 / null 表示该项不伪装；全部为空值 = 等同于未启用。</summary>
    public class VirtualDeviceSettings
    {
        /// <summary>是否启用虚拟设备（全部字段仍为空时保存时自动归零为 null）。</summary>
        public bool Enabled { get; set; }

        /// <summary>HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid 注册表值。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string MachineGuid { get; set; }

        /// <summary>ComputerHardwareId 注册表值 / GetComputerNameExW 返回的机器名。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string ComputerName { get; set; }

        /// <summary>网卡 MAC 地址（格式 XX:XX:XX:XX:XX:XX）。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string MacAddress { get; set; }

        /// <summary>磁盘序列号（DeviceIoControl IOCTL_STORAGE_QUERY_PROPERTY 返回值）。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string DiskSerial { get; set; }

        /// <summary>DNS 域名（GetComputerNameExW 的 ComputerNameDnsDomain/PhysicalDnsDomain）。
        /// 独立于 ComputerName，用于区分主机名和域名（如 home.local vs DESKTOP-WK4LTS91）。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Domain { get; set; }

        /// <summary>上次虚拟设备验证结果快照：5 个状态 + 扫描日志数。
        /// 字符串化存储（状态码 / 逗号分隔），不影响 Pathwinder.ini，仅用于详情页重开时恢复圆圈状态。
        /// null 或空字符串表示"从未验证"。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string VerifySnapshot { get; set; }

        /// <summary>返回 true 表示所有字段全空，可以安全地归零为 null。</summary>
        public bool IsAllEmpty =>
            string.IsNullOrWhiteSpace(MachineGuid) &&
            string.IsNullOrWhiteSpace(ComputerName) &&
            string.IsNullOrWhiteSpace(MacAddress) &&
            string.IsNullOrWhiteSpace(DiskSerial) &&
            string.IsNullOrWhiteSpace(Domain);
    }

    public class Settings
    {
        /// <summary>桌面快捷方式前缀默认值（符号 + 空格）。</summary>
        public const string DefaultShortcutPrefix = "● ";
        /// <summary>前缀最大长度（字符数）。</summary>
        public const int MaxShortcutPrefixLength = 4;

        public DateTime? LastCleanupTime { get; set; }
        /// <summary>首次启动时间（延迟展示依据，如联系方式满 3 天才显示）。仅首次运行时写入。</summary>
        public DateTime? FirstLaunchTime { get; set; }
        /// <summary>最近一次自动检查更新的日期（每日首次启动静默检查一次；手动检查不更新此值）。</summary>
        public DateTime? LastUpdateCheckDate { get; set; }
        /// <summary>桌面受管快捷方式的文件名前缀，添加指令时自动加上。空/非法时回退默认值。</summary>
        public string ShortcutPrefix { get; set; } = DefaultShortcutPrefix;
        /// <summary>启动时不再提示缺少 VC++ 运行库（可在设置窗口重新开启）。</summary>
        public bool SuppressVcRuntimePrompt { get; set; }

        /// <summary>首次使用引导已完成（含用户主动跳过）：为 false 时主窗口启动自动弹出一次引导。</summary>
        public bool FirstRunCompleted { get; set; }

        /// <summary>界面主题：Light（浅色，默认）/ Dark（深色）。跟随系统时不写入手动选择，保留上次手动值。</summary>
        public string Theme { get; set; } = "Light";

        /// <summary>跟随系统主题（默认开启）：按系统浅色/深色设置取色，系统切换时立即跟随。</summary>
        public bool FollowSystemTheme { get; set; } = true;

        /// <summary>界面语言：zh-CN（简体中文，默认）/ en-US（English）。</summary>
        public string Language { get; set; } = "zh-CN";
    }

    /// <summary>config.json 根对象（文档第 6 节）。路径不写入配置，运行时按 exe 目录推导。</summary>
    public class AppConfig
    {
        public List<Rule> GlobalRules { get; set; } = new();
        public List<ProgramEntry> Programs { get; set; } = new();
        public List<string> PendingCleanup { get; set; } = new();
        public Settings Settings { get; set; } = new();

        /// <summary>程序 ID → 程序记录的索引，FindProgram 用。惰性重建：Programs 数量变化时重建。</summary>
        private Dictionary<string, ProgramEntry> _programIndex;
        private int _programIndexCount = -1;

        private void EnsureProgramIndex()
        {
            if (_programIndex == null || _programIndexCount != Programs.Count)
            {
                _programIndex = new Dictionary<string, ProgramEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in Programs)
                    _programIndex[p.Id] = p; // 重复 ID 时后者覆盖前者，与原 Find 返回首项行为接近
                _programIndexCount = Programs.Count;
            }
        }

        public ProgramEntry FindProgram(string id)
        {
            EnsureProgramIndex();
            return _programIndex.TryGetValue(id, out var p) ? p : null;
        }
    }

    /// <summary>payload\version.json（文档 3.3 / 5.4）</summary>
    public class PayloadVersion
    {
        [JsonPropertyName("hookshot")] public string Hookshot { get; set; } = "";
        [JsonPropertyName("pathwinder")] public string Pathwinder { get; set; } = "";
    }

    public static class JsonOpts
    {
        public static readonly JsonSerializerOptions Default = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
    }
}
