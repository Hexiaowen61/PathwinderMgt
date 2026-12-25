using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PathwinderMgt.Models;
using PathwinderMgt.Services;

namespace PathwinderMgt.Views
{
    public partial class MainWindow : Window
    {
        internal enum RowState { Managed, NeedUpdate, Unmanaged, Missing, PermissionDenied, Excluded }

        public class RowVM : System.ComponentModel.INotifyPropertyChanged
        {
            public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
            public ProgramEntry P { get; internal set; }
            internal RowState State { get; private set; }
            public string Status { get; private set; }
            public string StatusBg { get; private set; }
            public string StatusFg { get; private set; }
            /// <summary>状态徽章的说明文字（悬停提示），随状态切换。</summary>
            public string StatusTip { get; private set; }
            public bool CanAdd { get; private set; }
            public bool CanRemove { get; private set; }
            /// <summary>已受管（含需更新）：行内「更新」按钮可用。</summary>
            public bool CanUpdate { get; private set; }
            /// <summary>行内「启动」按钮可用：快捷方式可用且未被标记为不管理。</summary>
            public bool CanLaunch { get; private set; }
            public string DisplayName => P.DisplayName;
            public string OriginalTarget => P.OriginalTarget;
            /// <summary>卡片头像里的首字符（取显示名第 1 个字符并转大写）。</summary>
            public string AvatarLetter
            {
                get
                {
                    string name = P.DisplayName;
                    if (string.IsNullOrEmpty(name)) return "?";
                    return name.Substring(0, 1).ToUpperInvariant();
                }
            }
            public string Architecture =>
                P.Architecture == PeDetector.Arm64 ? "ARM64" : P.Architecture.ToUpperInvariant();
            public string ArchitectureFg =>
                ThemeManager.Color(P.Architecture == PeDetector.Arm64 ? "Danger" : "TextBody");

            /// <summary>详情窗口保存后会替换成新的 ProgramEntry 实例，就地换绑定，避免重建整表。</summary>
            internal void SetProgram(ProgramEntry p)
            {
                P = p;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DisplayName)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(OriginalTarget)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(AvatarLetter)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Architecture)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ArchitectureFg)));
            }

            internal void SetState(RowState state, string extraTip = null)
            {
                State = state;
                CanUpdate = false;
                switch (state)
                {
                    case RowState.Managed:
                        Status = Loc.T("L_Status_Managed"); StatusBg = ThemeManager.Color("StatusOkBg"); StatusFg = ThemeManager.Color("StatusOkFg");
                        StatusTip = Loc.T("L_Status_ManagedTip");
                        CanAdd = false; CanRemove = true; CanUpdate = true;
                        break;
                    case RowState.NeedUpdate:
                        Status = Loc.T("L_Status_NeedUpdate"); StatusBg = ThemeManager.Color("StatusWarnBg"); StatusFg = ThemeManager.Color("StatusWarnFg");
                        StatusTip = Loc.T("L_Status_UpdateTip");
                        CanAdd = false; CanRemove = true; CanUpdate = true;
                        break;
                    case RowState.Unmanaged:
                        Status = Loc.T("L_Status_NotManaged"); StatusBg = ThemeManager.Color("StatusIdleBg"); StatusFg = ThemeManager.Color("StatusIdleFg");
                        StatusTip = Loc.T("L_Status_NotManagedTip");
                        CanAdd = true; CanRemove = false;
                        break;
                    case RowState.PermissionDenied:
                        Status = Loc.T("L_Status_NoPermission"); StatusBg = ThemeManager.Color("StatusErrorBg"); StatusFg = ThemeManager.Color("StatusErrorFg");
                        StatusTip = Loc.T("L_Status_NoPermissionTip");
                        CanAdd = false; CanRemove = false;
                        break;
                    case RowState.Excluded:
                        Status = Loc.T("L_Status_Excluded"); StatusBg = ThemeManager.Color("StatusIdleBg"); StatusFg = ThemeManager.Color("StatusIdleFg");
                        StatusTip = Loc.T("L_Status_ExcludedTip");
                        CanAdd = false; CanRemove = false;
                        break;
                    default:
                        Status = Loc.T("L_Status_Missing"); StatusBg = ThemeManager.Color("StatusErrorBg"); StatusFg = ThemeManager.Color("StatusErrorFg");
                        StatusTip = Loc.T("L_Status_MissingTip");
                        CanAdd = false; CanRemove = false;
                        break;
                }
                // 文件缺失/不管理的行没有可启动的快捷方式，其余状态都允许从快捷方式启动
                CanLaunch = state != RowState.Missing && state != RowState.Excluded;
                if (!string.IsNullOrEmpty(extraTip)) StatusTip = StatusTip + "\n" + extraTip;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Status)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(StatusBg)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(StatusFg)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(StatusTip)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CanAdd)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CanRemove)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CanUpdate)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CanLaunch)));
            }
        }

        private AppConfig _cfg;
        private ProgramService _service;
        public ObservableCollection<RowVM> Rows { get; } = new();
        private bool _warningsShown;
        private DateTime? _cleanupTime;   // 上次清理时间与统计，供语言切换时重绘状态栏文案
        private int _cleanupRebuilt;
        private int _cleanupOrphans;

        // ---------------- 搜索 / 筛选 / 概览 / 撤销 ----------------
        private System.ComponentModel.ICollectionView _view; // 列表视图：只做过滤，排序仍由行集合顺序决定
        private string _searchText = "";
        private int _filterMode;               // 0=全部，1=已管理（含需更新），2=未管理
        private bool _filterApplied;           // 上一轮视图是否处于过滤状态（用于退出过滤时补一次 Refresh）
        private readonly UndoBar _undoBar;
        /// <summary>底部临时提示的恢复计时（提示显示 4 秒后回到「共 N 个程序」）。</summary>
        private System.Windows.Threading.DispatcherTimer _noticeTimer;
        /// <summary>搜索输入防抖：停顿 180ms 后才重建过滤视图，避免逐字刷新列表造成卡顿。</summary>
        private readonly System.Windows.Threading.DispatcherTimer _searchTimer = new()
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        private long _sandboxBytes = -1;       // -1=统计中，-2=统计失败，>=0=已统计字节数
        private string _kernelVersion;         // 已安装内核版本（找不到为 null）

        public MainWindow()
        {
            InitializeComponent();
            UpdateTitle();
            LvPrograms.ItemsSource = Rows;
            _view = System.Windows.Data.CollectionViewSource.GetDefaultView(Rows);
            _view.Filter = FilterRow;
            _searchTimer.Tick += (_, _) =>
            {
                _searchTimer.Stop();
                RefreshFilterView();
                UpdateStatusText();
            };
            _undoBar = new UndoBar(UndoPanel, TxtUndo, BtnUndo, TxtUndoCountdown);
            Loaded += MainWindow_Loaded;
            // 启动时先用 DWM cloak 把窗口藏起来（窗口仍正常显示、渲染、触发事件），
            // WPF 首帧渲染完成后再取消 cloak：用户看到的第一帧就是已经画好的界面，
            // 不会看到首帧之前那块系统白底。超时兜底防止窗口一直不显示。
            ContentRendered += (_, _) => ScheduleReveal();
            var revealFallback = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            revealFallback.Tick += (_, _) =>
            {
                revealFallback.Stop();
                Log.Info("[启动] 兜底定时器触发，强制显示主窗口");
                RevealWindow();
            };
            revealFallback.Start();
            ThemeManager.ThemeChanged += OnThemeChanged;
            Loc.LanguageChanged += OnLanguageChanged;
            Closed += (_, _) =>
            {
                ThemeManager.ThemeChanged -= OnThemeChanged;
                Loc.LanguageChanged -= OnLanguageChanged;
                _undoBar.Hide();
            };
        }

        /// <summary>
        /// 启动时主窗口会先以原生表面出现，深色主题下会闪一大片白底 + 浅色标题栏；
        /// 由 WindowSurface 接管背景擦除并提前应用深色标题栏，同时用 DWM cloak 隐藏窗口，
        /// 等首帧渲染完成后再取消 cloak 显示。
        /// </summary>
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            WindowSurface.Attach(this);
            // 启动瞬间先用 DWM cloak 把窗口藏起来（窗口仍正常渲染），避免首帧前的原生白底被看到
            WindowSurface.SetCloaked(this, true);
            Log.Info("[启动] 窗口句柄已创建，已 cloak，等待首帧");
        }

        private bool _revealed;

        /// <summary>首帧渲染完成后再等一小会儿（让 DWM 把这一帧合成完），然后取消 cloak 显示。</summary>
        private void ScheduleReveal()
        {
            Log.Info("[启动] ContentRendered（首帧已渲染），等待 DWM 合成后取消 cloak");
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(80)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                RevealWindow();
            };
            timer.Start();
        }

        /// <summary>把启动窗口显示出来（ContentRendered 延后、兜底定时器都可能调用，重复调用无副作用）。</summary>
        private void RevealWindow()
        {
            if (_revealed || !IsInitialized) return;
            _revealed = true;
            // 取消 cloak：DWM 里窗口内容已经合成好了，这里直接显示已渲染的界面
            WindowSurface.SetCloaked(this, false);
            if (IsVisible) Activate();
            Log.Info("[启动] 主窗口已显示");
        }

        /// <summary>主题切换后重建行：状态标签与架构列的颜色是构造时取的快照，需重新取色。</summary>
        private void OnThemeChanged()
        {
            if (_cfg != null) RefreshRows();
        }

        /// <summary>语言切换后：重设代码里直接赋值的文案。</summary>
        private void OnLanguageChanged()
        {
            UpdateTitle();
            ApplyPermissionButton();
            UpdateCleanupText();
            if (_cfg == null) return;
            RefreshRows();                // 状态标签等绑定文案随语言重新生成
            UpdateOverview();             // 概览文案由代码赋值
            UpdateEmptyState();           // 空状态文案由代码赋值
            UpdateFilterCounts();         // 筛选数量徽章
        }

        /// <summary>窗口标题：首页显示应用名 + 版本号；详情页显示当前程序名（单窗口语义下的层级线索）。</summary>
        private void UpdateTitle()
        {
            if (_page != null)
            {
                Title = _page.ProgramName;
                return;
            }
            var version = typeof(MainWindow).Assembly.GetName().Version;
            Title = version == null
                ? Loc.T("L_Main_Title")
                : $"{Loc.T("L_Main_Title")} v{version.Major}.{version.Minor}.{version.Build}";
        }

        /// <summary>权限按钮文案：显示当前实际权限。</summary>
        private void ApplyPermissionButton()
        {
            bool elevated = App.IsElevated();
            BtnRunAsAdmin.Content = Loc.T(elevated ? "L_Main_AdminElevated" : "L_Main_AdminNormal");
            BtnRunAsAdmin.ToolTip = Loc.T(elevated ? "L_Main_AdminTipToNormal" : "L_Main_AdminTipToAdmin");
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // 首帧渲染前窗口会先以系统白底显示，而下面的初始化（校验快捷方式等）会占住 UI 线程，
            // 让首帧更晚；这里在阻塞之前先把客户区刷成主题底色，白底不会停留到初始化结束。
            WindowSurface.FillNow(this);

            // 运行库缺失会导致注入失败：优先提示，避免用户误以为重定向本身有问题
            App.CheckVcRuntime();

            var startup = App.Bootstrap;
            _cfg = startup.Config;
            _service = startup.Programs;
            RefreshRows();

            // 权限按钮：显示当前实际权限，点击切换到另一种权限
            ApplyPermissionButton();
            BtnRunAsAdmin.IsEnabled = true;

            var c = startup.Cleanup;
            _cleanupTime = _cfg.Settings.LastCleanupTime;
            _cleanupRebuilt = c.WorkspacesRebuilt;
            _cleanupOrphans = c.OrphanDirsRemoved;
            UpdateCleanupText();

            var notices = new List<string>(startup.Warnings);
            if (startup.ChildAuthAdded > 0)
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(Loc.T("L_Main_ChildAuthAdded", startup.ChildAuthAdded));
                foreach (var p in startup.ChildAuthAddedPaths)
                    sb.AppendLine($"  • {p}");
                notices.Add(sb.ToString().TrimEnd());
            }
            if (startup.ChildAuthFailed > 0)
                notices.Add(Loc.T("L_Main_ChildAuthFailed", startup.ChildAuthFailed));

            if (!_warningsShown && notices.Count > 0)
            {
                _warningsShown = true;
                QuietMessageBox.Show(string.Join(Environment.NewLine + Environment.NewLine, notices),
                    Loc.T("L_Main_StartupTitle"), MessageBoxButton.OK, MessageKind.Warning);
            }

            // 每日首次启动静默检查更新：有新版本才提示，无更新/失败都不打扰
            _ = CheckDailyUpdateAsync();

            // 顶部概览（沙箱占用需后台统计），不阻塞列表
            _ = RefreshOverviewAsync();

            // 首次使用引导：只自动弹出一次，跳过也视为完成；「说明」窗口可重看
            // 放到空闲时再弹，让主窗口先完成首屏渲染
            if (!_cfg.Settings.FirstRunCompleted)
            {
                _cfg.Settings.FirstRunCompleted = true;
                try { ConfigManager.Save(_cfg); } catch (Exception ex) { Log.Warn($"记录引导状态失败：{ex.Message}"); }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    new GuideWindow { Owner = this }.ShowDialog();
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }

            // 后台静默扫描已受管程序的 .hookshot 授权标记（失败只记日志，不弹窗）
            _ = Task.Run(() =>
            {
                try { _service.ScanManagedAuthMarkers(); }
                catch (Exception ex) { Log.Warn($"启动授权标记扫描失败：{ex.Message}"); }
            });
        }

        /// <summary>
        /// 每日首次启动静默检查更新：当天已检查过则跳过；有新版本按手动检查同样的方式提示，
        /// 已是最新或网络失败都不弹窗（失败不记录日期，下次启动重试）。
        /// </summary>
        private async Task CheckDailyUpdateAsync()
        {
            try
            {
                var settings = _cfg?.Settings;
                if (settings == null || settings.LastUpdateCheckDate?.Date == DateTime.Today) return;

                var info = await UpdateChecker.FetchLatestAsync();
                if (info == null) return; // 网络不可用或没有 Release：静默跳过，不记录日期

                // 拿到有效结果（含 tag 无法解析的情况）即记为今天已检查，避免反复请求
                settings.LastUpdateCheckDate = DateTime.Today;
                ConfigManager.Save(_cfg);
                UpdateOverview(); // 概览里的「上次检查更新」随之刷新

                if (info.Version == null || info.Version <= UpdateChecker.CurrentVersion) return;

                string notes = string.IsNullOrWhiteSpace(info.Notes) ? Loc.T("L_About_NoNotes") : info.Notes.Trim();
                if (notes.Length > 800) notes = notes.Substring(0, 800) + "…";
                var result = QuietMessageBox.Show(this,
                    Loc.T("L_About_NewVersion", info.Tag, UpdateChecker.CurrentVersion, notes),
                    Loc.T("L_About_CheckUpdate"), MessageBoxButton.YesNo, MessageKind.Info);
                if (result == MessageBoxResult.Yes)
                    Process.Start(new ProcessStartInfo(info.PageUrl) { UseShellExecute = true });
            }
            catch
            {
                // 静默检查失败不打扰用户
            }
        }

        /// <summary>状态栏右侧清理统计文案（语言切换时也走这里重绘）。</summary>
        private void UpdateCleanupText()
        {
            CleanupText.Text = _cleanupTime is DateTime t
                ? Loc.T("L_Main_LastCleanupShort", t.ToString("MM-dd HH:mm"))
                : Loc.T("L_Main_NeverCleanup");
        }

        /// <summary>逐个校验快捷方式实际状态，以实际为准刷新 UI（文档 5.1.5）。</summary>
        private void RefreshRows()
        {
            // 程序集合没变化时就地更新每行，不重建集合——
            // 重建会让列表跳回顶部，滚动位置丢失。
            // 注意：详情窗口保存时会替换成新的 ProgramEntry 实例，所以这里用 Id 比对而不是引用比对。
            bool sameShape = Rows.Count == _cfg.Programs.Count &&
                             Rows.Select(r => r.P.Id).OrderBy(x => x, StringComparer.Ordinal)
                                 .SequenceEqual(_cfg.Programs.Select(p => p.Id).OrderBy(x => x, StringComparer.Ordinal));
            if (sameShape)
            {
                foreach (var row in Rows)
                {
                    var p = _cfg.Programs.FirstOrDefault(x => x.Id == row.P.Id);
                    if (p == null) continue;
                    row.SetProgram(p); // 实例可能已被详情窗口替换，同时刷新主题相关颜色
                    row.SetState(ComputeState(p), UpdateReasonsTip(p));
                }
                UpdateStatusText();
                RefreshFilterView();       // 状态可能变化（已管理/需更新），筛选结果与空状态需重算
                return;
            }

            Rows.Clear();
            foreach (var p in _cfg.Programs)
            {
                var row = new RowVM { P = p };
                row.SetState(ComputeState(p));
                Rows.Add(row);
            }
            UpdateStatusText();
            RefreshFilterView();
        }

        /// <summary>计算单行状态：不管理 → 文件缺失 → 已受管（或需更新）/未受管 → 无权限。</summary>
        private RowState ComputeState(ProgramEntry p)
        {
            // 标记为"不管理"的程序：状态固定展示，不再校验快捷方式/权限
            if (p.Excluded) return RowState.Excluded;
            if (!ProgramService.IsShortcutAvailable(p)) return RowState.Missing;

            bool managed = File.Exists(p.OriginalShortcut) &&
                           ShortcutManager.IsManaged(p.OriginalShortcut, AppPaths.RuntimeRoot, out var hash) &&
                           string.Equals(hash, p.Id, StringComparison.OrdinalIgnoreCase);
            // 已受管但工作区与当前配置不一致（ini 缺失/规则已改/硬链接失效）→ 需更新（黄）
            var state = !managed ? RowState.Unmanaged
                : WorkspaceNeedsUpdate(p) ? RowState.NeedUpdate
                : RowState.Managed;

            // 目标 exe 目录不可写（如 Program Files）或快捷方式所在位置不可写（如公共桌面/只读）
            // → 无权限，禁止添加/移除指令
            if (!_service.IsTargetWritable(p) || !_service.IsShortcutWritable(p))
                state = RowState.PermissionDenied;
            return state;
        }

        /// <summary>
        /// 工作区是否与当前配置不一致（用于「需更新」状态）：缺文件或 ini 内容与按当前规则生成的不一致。
        /// 只读检查，不修复；修复仍走「更新」按钮（ApplyInstruction）。
        /// </summary>
        private static bool WorkspaceNeedsUpdate(ProgramEntry p) => WorkspaceUpdateReasons(p).Count > 0;

        /// <summary>返回「需更新」的具体原因，便于在状态徽章悬浮提示与更新结果中说明。</summary>
        private static List<string> WorkspaceUpdateReasons(ProgramEntry p)
        {
            var reasons = new List<string>();
            try
            {
                string dir = AppPaths.WorkDir(p.Id);
                if (!Directory.Exists(dir))
                {
                    reasons.Add(Loc.T("L_Status_ReasonNoWorkspace"));
                    return reasons;
                }

                string iniPath = Path.Combine(dir, "Pathwinder.ini");
                if (!File.Exists(iniPath) || new FileInfo(iniPath).Length == 0)
                    reasons.Add(Loc.T("L_Status_ReasonIniMissing"));
                else if (!SameIniText(File.ReadAllText(iniPath), IniWriter.Build(p.OverrideRules, p.RedirectMode, p.VirtualDevice, p.HookshotLogEnabled, p.CpiwInjectionEnabled, p.CpiwExcludeSubstrings, p.CauInjectionEnabled, p.CauExcludeSubstrings)))
                    reasons.Add(Loc.T("L_Status_ReasonIniStale"));

                string hookPath = Path.Combine(dir, "Hookshot.ini");
                if (!File.Exists(hookPath) || new FileInfo(hookPath).Length == 0)
                    reasons.Add(Loc.T("L_Status_ReasonHookMissing"));
                else if (!SameIniText(File.ReadAllText(hookPath), WorkspaceManager.BuildHookshotIni(p.HookshotLogEnabled)))
                    reasons.Add(Loc.T("L_Status_ReasonHookStale"));

                // 工作区二进制应是指向 payload 的硬链接：缺失或被换成别的版本都算需更新
                int stale = 0;
                foreach (string file in PayloadManager.WorkspaceBinaries())
                {
                    string link = Path.Combine(dir, file);
                    string source = Path.Combine(AppPaths.PayloadDir, file);
                    if (!File.Exists(link) || !File.Exists(source) || !HardLinkHelper.IsLinkedTo(link, source))
                        stale++;
                }
                if (stale > 0) reasons.Add(Loc.T("L_Status_ReasonBinaryStale", stale));
            }
            catch (Exception ex)
            {
                // 任何读取异常都按"无法确认"处理，提示用户点更新重建
                reasons.Add(ex.Message);
            }
            return reasons;
        }

        /// <summary>「需更新」徽章的附加提示：具体原因列表；不需要更新时返回 null。</summary>
        private static string UpdateReasonsTip(ProgramEntry p)
        {
            var reasons = WorkspaceUpdateReasons(p);
            return reasons.Count == 0 ? null : Loc.T("L_Status_UpdateReasons", string.Join("；", reasons));
        }

        /// <summary>ini 文本比对：忽略行尾空白与空行。</summary>
        private static bool SameIniText(string actual, string expected)
        {
            static List<string> Normalize(string text) => (text ?? "")
                .Split('\n')
                .Select(l => l.TrimEnd('\r', ' ', '\t'))
                .Where(l => l.Length > 0)
                .ToList();
            return Normalize(actual).SequenceEqual(Normalize(expected), StringComparer.Ordinal);
        }

        /// <summary>底部统计文案（含筛选后的实际显示数量；受管/不管理数量单独成列）。</summary>
        private void UpdateStatusText()
        {
            if (_cfg == null) return;
            string text = Loc.T("L_Main_StatusTotal", _cfg.Programs.Count);
            int visible = VisibleCount();
            if (visible != Rows.Count) text += Loc.T("L_Main_FilteredSummary", visible);
            StatusText.Text = text;
            UpdateFilterCounts();
            UpdateOverview();
        }

        /// <summary>底部临时提示：显示在独立文本块里，1 秒后自动隐藏，不影响「共 N 个程序」。</summary>
        private void ShowNotice(string text)
        {
            TxtNotice.Text = text;
            TxtNotice.Visibility = Visibility.Visible;
            if (_noticeTimer == null)
            {
                _noticeTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(1)
                };
                _noticeTimer.Tick += (_, _) =>
                {
                    _noticeTimer.Stop();
                    TxtNotice.Visibility = Visibility.Collapsed;
                    TxtNotice.Text = string.Empty;
                };
            }
            _noticeTimer.Stop();
            _noticeTimer.Start();
        }

        /// <summary>已受管（含需更新）的程序数量。</summary>
        private int ManagedCount() =>
            Rows.Count(r => r.State == RowState.Managed || r.State == RowState.NeedUpdate);

        /// <summary>左栏三个筛选视图右侧的数量徽章。</summary>
        private void UpdateFilterCounts()
        {
            if (TxtCountAll == null) return;
            int managed = ManagedCount();
            TxtCountAll.Text = Rows.Count.ToString();
            TxtCountManaged.Text = managed.ToString();
            TxtCountUnmanaged.Text = (Rows.Count - managed).ToString();
        }

        // ---------------- 搜索 / 筛选 / 空状态（U3）----------------

        /// <summary>视图可见行数（考虑搜索与筛选）。</summary>
        private int VisibleCount()
        {
            if (_view == null) return Rows.Count;
            int count = 0;
            foreach (object _ in _view) count++;
            return count;
        }

        /// <summary>过滤谓词：先按管理状态筛选，再按搜索关键词匹配（两者叠加）。</summary>
        private bool FilterRow(object item)
        {
            if (item is not RowVM row) return false;
            bool managed = row.State == RowState.Managed || row.State == RowState.NeedUpdate;
            if (_filterMode == 1 && !managed) return false;
            if (_filterMode == 2 && managed) return false;
            if (_searchText.Length == 0) return true;
            return RowMatches(row, _searchText);
        }

        /// <summary>搜索匹配：显示名、原 exe 路径、规则目标路径。</summary>
        private static bool RowMatches(RowVM row, string query)
        {
            if (!string.IsNullOrEmpty(row.DisplayName) &&
                row.DisplayName.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0) return true;
            if (!string.IsNullOrEmpty(row.OriginalTarget) &&
                row.OriginalTarget.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            var rules = row.P?.OverrideRules;
            if (rules != null)
            {
                foreach (var r in rules)
                {
                    if (!string.IsNullOrEmpty(r.TargetDirectory) &&
                        r.TargetDirectory.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
            return false;
        }

        /// <summary>当前是否启用了搜索或筛选。</summary>
        private bool FilterActive => _searchText.Length > 0 || _filterMode != 0;

        /// <summary>
        /// 重新应用过滤并刷新空状态。只影响视图，不动行集合顺序（排序不受影响）。
        /// 未启用搜索/筛选时不调用 Refresh：Refresh 会发出 Reset 通知，让列表重建容器、
        /// 滚动位置被冲回顶部，破坏原有的就地增量刷新体验。
        /// </summary>
        private void RefreshFilterView()
        {
            if (_view == null) return;
            bool active = FilterActive;
            if (active || _filterApplied) _view.Refresh();
            _filterApplied = active;
            UpdateEmptyState();
        }

        /// <summary>空状态：没有登记程序，或搜索/筛选无匹配时显示。</summary>
        private void UpdateEmptyState()
        {
            if (EmptyState == null) return;
            bool visible = VisibleCount() == 0;
            EmptyState.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible) return;

            bool hasPrograms = Rows.Count > 0;
            TxtEmptyTitle.Text = Loc.T(hasPrograms ? "L_Main_EmptyTitle" : "L_Main_EmptyNoPrograms");
            TxtEmptyHint.Text = Loc.T(hasPrograms ? "L_Main_EmptyHint" : "L_Main_EmptyNoProgramsHint");
            bool filtered = _searchText.Length > 0 || _filterMode != 0;
            BtnEmptyClear.Visibility = hasPrograms && filtered ? Visibility.Visible : Visibility.Collapsed;
        }

        private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            // 用 sender 取文本：InitializeComponent 期间字段可能尚未赋值
            _searchText = (sender as TextBox)?.Text?.Trim() ?? "";
            UpdateSearchHint();
            // 输入过程中不立即重建列表：停顿后再过滤，长列表逐字输入才不卡
            _searchTimer.Stop();
            _searchTimer.Start();
        }

        private void TxtSearch_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateSearchHint();

        private void TxtSearch_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateSearchHint();

        /// <summary>占位提示只在搜索框为空且未聚焦时显示。</summary>
        private void UpdateSearchHint()
        {
            if (TxtSearchHint == null || TxtSearch == null) return;
            TxtSearchHint.Visibility =
                (string.IsNullOrEmpty(TxtSearch.Text) && false == TxtSearch.IsKeyboardFocusWithin)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
        }

        /// <summary>左栏三个筛选视图（互斥）：0=全部程序，1=已受管，2=不管理。</summary>
        private void FilterItem_Checked(object sender, RoutedEventArgs e)
        {
            _filterMode = ReferenceEquals(sender, FilterManaged) ? 1
                        : ReferenceEquals(sender, FilterUnmanaged) ? 2
                        : 0;
            RefreshFilterView();
            UpdateStatusText();
        }

        /// <summary>空状态里的「清空搜索与筛选」。</summary>
        private void BtnEmptyClear_Click(object sender, RoutedEventArgs e)
        {
            TxtSearch.Text = "";
            FilterAll.IsChecked = true; // 选中态变化会经 FilterItem_Checked 复位筛选
            RefreshFilterView();
            UpdateStatusText();
        }

        // ---------------- 顶部概览（U4）----------------

        /// <summary>
        /// 刷新顶部概览：受管数、沙箱总占用（后台统计，先显示"计算中…"）、内核版本、上次检查更新日期。
        /// 统计在后台线程执行，不阻塞列表。
        /// </summary>
        private async Task RefreshOverviewAsync()
        {
            if (_cfg == null) return;

            // 内核版本：payload 内 version.json 优先，没有则回退 resources 中的包版本
            var version = PayloadManager.ReadVersion() ?? PayloadManager.ReadResourceVersion();
            // 状态栏空间有限：只显示内核主版本（完整 "Hookshot x / Pathwinder y" 可从「关于」查看）
            _kernelVersion = version == null || string.IsNullOrWhiteSpace(version.Pathwinder)
                ? null
                : version.Pathwinder;

            // 沙箱占用：聚合所有程序的普通规则目标目录（去重、去嵌套，避免父/子目录重复统计）
            var dirs = DataVolume.NormalizeRoots(_cfg.Programs.SelectMany(DataVolume.TargetDirs));

            _sandboxBytes = dirs.Count == 0 ? 0 : -1;
            UpdateOverview();
            if (dirs.Count == 0) return;

            try
            {
                long bytes = await DataVolume.MeasureAsync(dirs, TimeSpan.FromSeconds(20));
                _sandboxBytes = bytes;
            }
            catch (Exception ex)
            {
                _sandboxBytes = -2;
                Log.Warn($"统计沙箱占用失败：{ex.Message}");
            }
            UpdateOverview();
        }

        /// <summary>按当前数据重绘概览文字（语言/主题切换、刷新后都会走这里）。</summary>
        private void UpdateOverview()
        {
            if (_cfg == null) return;
            int managed = ManagedCount();
            TxtOverviewManaged.Text = Loc.T("L_Main_ManagedShort", managed);
            TxtOverviewUnmanaged.Text = Loc.T("L_Main_UnmanagedShort", Rows.Count - managed);
            TxtOverviewVolume.Text = _sandboxBytes == -2
                ? Loc.T("L_Main_OverviewVolume", Loc.T("L_Main_OverviewUnknown"))
                : _sandboxBytes < 0
                    ? Loc.T("L_Main_OverviewVolumeMeasuring")
                    : Loc.T("L_Main_OverviewVolume", DataVolume.FormatSize(_sandboxBytes));
            TxtOverviewKernel.Text = Loc.T("L_Main_OverviewKernel",
                string.IsNullOrEmpty(_kernelVersion) ? Loc.T("L_Main_OverviewUnknown") : _kernelVersion);
            TxtOverviewUpdate.Text = Loc.T("L_Main_OverviewUpdate",
                _cfg.Settings.LastUpdateCheckDate is DateTime d
                    ? d.ToString("yyyy-MM-dd")
                    : Loc.T("L_Main_OverviewNever"));
        }

        // ---------------- 拖入（文档 5.1.1）----------------

        private void Window_DragOver(object sender, DragEventArgs e)
            => e.Effects = _page == null && e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy
                : DragDropEffects.None;

        private async void Window_Drop(object sender, DragEventArgs e)
        {
            // 详情页打开时不接受拖入：首页被隐藏，导入结果无处展示
            if (_page != null) return;
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            await RegisterFilesAsync(files);
        }

        /// <summary>"添加程序"按钮：打开文件对话框批量选择 .lnk / .exe。</summary>
        private async void BtnAddFiles_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = Loc.T("L_Main_ImportDlgTitle"),
                Filter = Loc.T("L_Main_ImportDlgFilter"),
                Multiselect = true,
                CheckFileExists = true
            };
            if (dlg.ShowDialog(this) == true)
                await RegisterFilesAsync(dlg.FileNames);
        }

        /// <summary>
        /// 登记一批 .lnk/.exe（拖入与"添加程序"按钮共用）。
        /// 单个文件保持原行为（不确认、不显示进度）；多个文件先确认一次，再串行处理并在状态栏显示进度。
        /// </summary>
        private async Task RegisterFilesAsync(IReadOnlyList<string> files)
        {
            var candidates = new List<string>();
            foreach (string f in files)
            {
                if (f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    candidates.Add(f);
            }
            if (candidates.Count == 0) return;

            // 多个文件：处理前统一确认一次（用户可在此取消），不做复杂中断
            if (candidates.Count > 1 &&
                QuietMessageBox.Show(Loc.T("L_Main_BatchImportConfirm", candidates.Count),
                    Loc.T("L_Main_BatchImportTitle"), MessageBoxButton.YesNo, MessageKind.Question,
                    MessageBoxResult.Yes) != MessageBoxResult.Yes)
                return;

            int added = 0;
            int index = 0;
            ProgramEntry lastAdded = null;
            var errors = new List<string>();
            bool batch = candidates.Count > 1;

            Cursor = Cursors.Wait;
            try
            {
                foreach (string f in candidates)
                {
                    index++;
                    if (batch)
                    {
                        StatusText.Text = Loc.T("L_Main_BatchImportProgress", index, candidates.Count, Path.GetFileName(f));
                        // 让消息泵跑一轮，进度文字才看得见（登记本身含 Shell COM 调用，必须留在 UI 线程）
                        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                    }

                    bool isLnk = f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
                    try
                    {
                        var entry = isLnk ? _service.RegisterShortcut(f) : _service.RegisterExe(f);
                        added++;
                        lastAdded = entry;
                        if (entry.Architecture == PeDetector.Arm64)
                            errors.Add(Loc.T("L_Main_Arm64Warn", entry.DisplayName));
                    }
                    catch (PwException ex) { errors.Add($"{Path.GetFileName(f)}：{ex.UserMessage}"); }
                    catch (Exception ex) { errors.Add($"{Path.GetFileName(f)}：{ex.Message}"); }
                }
            }
            finally
            {
                Cursor = Cursors.Arrow;
            }

            if (added > 0)
            {
                ConfigManager.Save(_cfg);
                RefreshRows();
                if (lastAdded != null) SelectImportedRow(lastAdded);
                _ = RefreshOverviewAsync(); // 新增程序可能带来新的数据目录
            }

            if (errors.Count > 0)
            {
                // 批量：先给出成功/失败条数汇总，再列出失败项
                string detail = batch
                    ? Loc.T("L_Main_BatchImportDone", added, errors.Count) +
                      Environment.NewLine + Environment.NewLine +
                      string.Join(Environment.NewLine, errors)
                    : string.Join(Environment.NewLine, errors);
                QuietMessageBox.Show(detail, Loc.T("L_Main_AddResultTitle"),
                    MessageBoxButton.OK, MessageKind.Warning);
            }
            else if (batch)
            {
                ShowNotice(Loc.T("L_Main_BatchImportDone", added, 0));            }
        }

        // ---------------- 单个添加 / 移除 ----------------

        /// <summary>导入/拖入完成后选中新程序并滚到可视区（若当前筛选会挡住它，先切回「全部程序」）。</summary>
        private void SelectImportedRow(ProgramEntry entry)
        {
            if (entry == null) return;
            var row = Rows.FirstOrDefault(r => string.Equals(r.P?.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
            // 当前筛选可能挡住了新程序（例如停在「已受管」），先切回全部程序再重新定位
            if (row == null || FilterAll.IsChecked != true)
            {
                FilterAll.IsChecked = true;
                row = Rows.FirstOrDefault(r => string.Equals(r.P?.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
            }
            if (row == null) return;

            LvPrograms.SelectedItem = row;
            LvPrograms.ScrollIntoView(row);
            LvPrograms.Focus();
        }

        /// <summary>行内按钮取行数据：悬浮操作条用 DataContext，兼容旧的 Tag 绑定。</summary>
        private static RowVM RowFrom(object sender)
        {
            if (sender is FrameworkElement fe) return fe.Tag as RowVM ?? fe.DataContext as RowVM;
            return null;
        }

        private void BtnAddOne_Click(object sender, RoutedEventArgs e)
        {
            if (RowFrom(sender) is not RowVM row) return;
            if (ConfirmEmptyRules(new[] { row }) != true) return;
            if (RunOne(row.P, p => _service.ApplyInstruction(p)))
            {
                ConfigManager.Save(_cfg);
                RefreshRows();
            }
        }

        private void BtnRemoveOne_Click(object sender, RoutedEventArgs e)
        {
            if (RowFrom(sender) is not RowVM row) return;
            var p = row.P;
            if (RunOne(p, x => _service.RemoveInstruction(x)))
            {
                ConfigManager.Save(_cfg);
                RefreshRows();
                // 撤回入口：5 秒内可撤销「移除指令」（按缓存配置重新生成工作区与快捷方式）
                _undoBar.Show(Loc.T("L_Undo_Removed"), () =>
                {
                    _service.ApplyInstruction(p, allowEmptyRules: true);
                    ConfigManager.Save(_cfg);
                    RefreshRows();
                });
            }
        }

        /// <summary>行内「启动」：复用详情页的启动逻辑（运行中先确认）。</summary>
        private void BtnLaunchOne_Click(object sender, RoutedEventArgs e)
        {
            if (RowFrom(sender) is not RowVM row) return;
            if (ProgramService.IsTargetRunning(row.P) &&
                QuietMessageBox.Show(Loc.T("L_Prog_RunningMsg"),
                    Loc.T("L_Prog_RunningTitle"), MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;
            try { _service.Launch(row.P); }
            catch (PwException ex)
            {
                if (ex.Code == PwCode.NoPermission && App.AskRestartElevated()) return;
                QuietMessageBox.Show(ex.UserMessage, Loc.T("L_Main_OpFailed"), MessageBoxButton.OK, MessageKind.Error);
            }
            catch (Exception ex)
            {
                _service?.Log.Error("行内启动未处理异常：" + ex);
                QuietMessageBox.Show(Loc.T("L_Main_OpFailedDetail", ex.Message),
                    Loc.T("L_Main_OpFailed"), MessageBoxButton.OK, MessageKind.Error);
            }
        }

        /// <summary>行内「更新」：按最新规则重建工作区并重写快捷方式（等价详情页「更新指令」）。</summary>
        private async void BtnUpdateOne_Click(object sender, RoutedEventArgs e)
        {
            if (RowFrom(sender) is not RowVM row) return;
            while (true)
            {
                // 更新涉及文件替换与重试等待，放到后台线程并在遮罩上显示等待动画，避免界面像卡死
                if (!await RunOneAsync(row.P, Loc.T("L_Main_BusyUpdate", row.P.DisplayName),
                        p => _service.ApplyInstruction(p, allowEmptyRules: true)))
                    return;

                ConfigManager.Save(_cfg);
                RefreshRows();

                // 更新后仍有不一致项：说明数量、原因与影响，并提供重试/查看日志/稍后的出口
                var reasons = WorkspaceUpdateReasons(row.P);
                if (reasons.Count == 0)
                {
                    ShowNotice(Loc.T("L_Main_UpdateDone", row.P.DisplayName));
                    return;
                }

                bool retry;
                while (true)
                {
                    var choice = AskUpdateIncomplete(reasons);
                    if (choice == UpdateChoice.ViewLog)
                    {
                        OpenManagerLog();
                        continue; // 看完日志回到提示，由用户决定重试还是稍后
                    }
                    retry = choice == UpdateChoice.Retry;
                    break;
                }
                if (!retry) return;
            }
        }

        /// <summary>更新未完成弹窗的三个出口。</summary>
        private enum UpdateChoice { Retry, ViewLog, Later }

        /// <summary>更新后仍不一致：说明失败数量、真实原因与影响，按钮为重试/查看日志/稍后。</summary>
        private UpdateChoice AskUpdateIncomplete(List<string> reasons)
        {
            int pending = WorkspaceManager.LastPendingCount;
            string body = pending > 0
                ? Loc.T("L_Main_UpdateIncompleteBody", pending,
                        DescribeLinkFailure(WorkspaceManager.LastReplaceFailure))
                : Loc.T("L_Main_UpdateConfigStale", string.Join("；", reasons));

            var dialog = new MessageDialog(Loc.T("L_Main_UpdateIncompleteTitle"), body, MessageKind.Warning)
            {
                Owner = this
            };
            dialog.AddAction(Loc.T("L_Main_Later"), MessageBoxResult.Cancel);
            dialog.AddAction(Loc.T("L_Main_ViewLog"), MessageBoxResult.No);
            dialog.AddAction(Loc.T("L_Main_Retry"), MessageBoxResult.Yes, true);
            dialog.ShowDialog();
            return dialog.Result switch
            {
                MessageBoxResult.Yes => UpdateChoice.Retry,
                MessageBoxResult.No => UpdateChoice.ViewLog,
                _ => UpdateChoice.Later
            };
        }

        /// <summary>把替换失败的系统错误翻译成人能看懂的说明，不做无根据的猜测。</summary>
        private static string DescribeLinkFailure(string error)
        {
            if (string.IsNullOrWhiteSpace(error)) return Loc.T("L_Main_ReasonOther");
            if (error.Contains("拒绝访问")
                || error.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
                || error.Contains("UnauthorizedAccess", StringComparison.OrdinalIgnoreCase))
                return Loc.T("L_Main_ReasonDenied");
            if (error.Contains("另一进程使用")
                || error.Contains("another process", StringComparison.OrdinalIgnoreCase)
                || error.Contains("共享", StringComparison.Ordinal)
                || error.Contains("sharing violation", StringComparison.OrdinalIgnoreCase))
                return Loc.T("L_Main_ReasonSharing");
            return Loc.T("L_Main_ReasonOther");
        }

        /// <summary>用默认程序打开管理器日志（logs\manager.log）。</summary>
        private static void OpenManagerLog()
        {
            try
            {
                Process.Start(new ProcessStartInfo(AppPaths.ManagerLogPath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Warn("打开日志失败：" + ex.Message);
            }
        }

        /// <summary>在独立 STA 线程上执行耗时操作并等待完成（异常原样抛回调用方）。</summary>
        private static Task RunOnStaThreadAsync(Action action)
        {
            var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new System.Threading.Thread(() =>
            {
                try
                {
                    action();
                    tcs.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }) { IsBackground = true, Name = "Pathwinder-Busy" };
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
            return tcs.Task;
        }

        /// <summary>在独立 STA 线程上执行并返回结果（异常原样抛回调用方）。</summary>
        private static Task<T> RunOnStaThreadAsync<T>(Func<T> func)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new System.Threading.Thread(() =>
            {
                try
                {
                    tcs.TrySetResult(func());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }) { IsBackground = true, Name = "Pathwinder-Busy" };
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
            return tcs.Task;
        }

        /// <summary>显示忙碌遮罩（带不确定进度条）。</summary>
        private void ShowBusy(string text)
        {
            TxtBusyText.Text = text ?? "";
            BusyOverlay.Visibility = Visibility.Visible;
            BusyOverlay.UpdateLayout();
        }

        private void HideBusy() => BusyOverlay.Visibility = Visibility.Collapsed;

        /// <summary>带等待动画地执行单个程序的耗时操作；返回是否成功（异常已提示）。</summary>
        private async Task<bool> RunOneAsync(ProgramEntry p, string busyText, Action<ProgramEntry> action)
        {
            ShowBusy(busyText);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                // 放到独立 STA 线程执行：不阻塞界面（遮罩上的进度条能正常动画），
                // 同时满足快捷方式 COM（IShellLink）对单线程单元的要求
                await RunOnStaThreadAsync(() => action(p));
                return true;
            }
            catch (PwException ex)
            {
                if (ex.Code == PwCode.NoPermission && App.AskRestartElevated()) return false;
                QuietMessageBox.Show(ex.UserMessage, Loc.T("L_Main_OpFailed"), MessageBoxButton.OK, MessageKind.Error);
                return false;
            }
            catch (Exception ex)
            {
                _service?.Log.Error("单个操作未处理异常：" + ex);
                QuietMessageBox.Show(Loc.T("L_Main_OpFailedDetail", ex.Message),
                    Loc.T("L_Main_OpFailed"), MessageBoxButton.OK, MessageKind.Error);
                return false;
            }
            finally
            {
                // 遮罩至少停留 700ms，避免操作太快时一闪而过
                int remain = 700 - (int)watch.ElapsedMilliseconds;
                if (remain > 0) await Task.Delay(remain);
                HideBusy();
            }
        }

        private bool RunOne(ProgramEntry p, Action<ProgramEntry> action)
        {
            try
            {
                action(p);
                return true;
            }
            catch (PwException ex)
            {
                if (ex.Code == PwCode.NoPermission && App.AskRestartElevated()) return false;
                QuietMessageBox.Show(ex.UserMessage, Loc.T("L_Main_OpFailed"), MessageBoxButton.OK, MessageKind.Error);
                return false;
            }
            catch (Exception ex)
            {
                // 非预期异常绝不允许闪退：记录后友好提示
                _service?.Log.Error("单个操作未处理异常：" + ex);
                QuietMessageBox.Show(Loc.T("L_Main_OpFailedDetail", ex.Message),
                    Loc.T("L_Main_OpFailed"), MessageBoxButton.OK, MessageKind.Error);
                return false;
            }
        }

        // ---------------- 批量 ----------------

        /// <summary>生效规则为空时统一确认一次。返回 null 表示无需确认（继续），true/false 为用户选择。</summary>
        private bool? ConfirmEmptyRules(IEnumerable<RowVM> targets)
        {
            bool anyEmpty = targets.Select(r => r.P).Any(p =>
            {
                var rules = p.OverrideRules;
                // 排除规则没有目标目录，不参与“规则为空”的判断
                return rules.Count == 0 ||
                       rules.Any(r => !r.Exclude &&
                                      (string.IsNullOrWhiteSpace(r.OriginDirectory) ||
                                       string.IsNullOrWhiteSpace(r.TargetDirectory)));
            });
            if (!anyEmpty) return true;
            return QuietMessageBox.Show(
                Loc.T("L_Main_RulesEmptyMsg"),
                Loc.T("L_Main_RulesEmptyTitle"), MessageBoxButton.YesNo) == MessageBoxResult.Yes;
        }

        private async void BtnAddAll_Click(object sender, RoutedEventArgs e)
        {
            // 与筛选视图联动：只对待当前可见且可添加的行执行
            var targets = Rows.Where(FilterRow).Where(r => r.CanAdd).ToList();
            if (targets.Count == 0) { QuietMessageBox.Show(Loc.T("L_Main_NoAddTargets"), Loc.T("L_Common_Warning")); return; }
            if (ConfirmEmptyRules(targets) != true) return;

            var (errors, denied) = await RunBatchAsync(Loc.T("L_Main_BusyAddAll", targets.Count), targets,
                p => _service.ApplyInstruction(p, allowEmptyRules: true));
            ConfigManager.Save(_cfg);
            RefreshRows();
            ReportBatch(Loc.T("L_Main_OpAddAll"), targets.Count, errors);
            if (denied) App.AskRestartElevated();
        }

        private async void BtnRemoveAll_Click(object sender, RoutedEventArgs e)
        {
            // 与筛选视图联动：只对待当前可见且可移除的行执行
            var targets = Rows.Where(FilterRow).Where(r => r.CanRemove).ToList();
            if (targets.Count == 0) { QuietMessageBox.Show(Loc.T("L_Main_NoRemoveTargets"), Loc.T("L_Common_Warning")); return; }
            if (QuietMessageBox.Show(Loc.T("L_Main_ConfirmRemoveAll", targets.Count),
                    Loc.T("L_Main_Confirm"), MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;

            var (errors, _) = await RunBatchAsync(Loc.T("L_Main_BusyRemoveAll", targets.Count), targets,
                p => _service.RemoveInstruction(p));
            ConfigManager.Save(_cfg);
            RefreshRows();
            ReportBatch(Loc.T("L_Main_OpRemoveAll"), targets.Count, errors);
        }

        /// <summary>批量操作主体：逐行执行，单个失败不影响其余（错误文案带程序名）。</summary>
        private static (List<string> Errors, bool PermissionDenied) RunBatchCore(
            List<RowVM> targets, Action<ProgramEntry> action, Action<string> log)
        {
            var errors = new List<string>();
            bool permissionDenied = false;
            foreach (var row in targets)
            {
                try { action(row.P); }
                catch (PwException ex)
                {
                    errors.Add($"「{row.P.DisplayName}」：{ex.UserMessage}");
                    if (ex.Code == PwCode.NoPermission) permissionDenied = true;
                }
                catch (Exception ex)
                {
                    log?.Invoke("批量操作未处理异常：" + ex);
                    errors.Add($"「{row.P.DisplayName}」：{ex.Message}");
                }
            }
            return (errors, permissionDenied);
        }

        /// <summary>
        /// 带等待遮罩地在后台执行批量操作。批量操作包含大量文件/COM 操作，放在 UI 线程会让遮罩卡住，
        /// 因此统一走独立 STA 线程；遮罩至少停留 700ms，避免瞬间完成时一闪而过。
        /// </summary>
        private async Task<(List<string> Errors, bool PermissionDenied)> RunBatchAsync(
            string busyText, List<RowVM> targets, Action<ProgramEntry> action)
        {
            ShowBusy(busyText);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                return await RunOnStaThreadAsync(() => RunBatchCore(targets, action, m => _service?.Log.Error(m)));
            }
            finally
            {
                int remain = 700 - (int)watch.ElapsedMilliseconds;
                if (remain > 0) await Task.Delay(remain);
                HideBusy();
            }
        }

        private void ReportBatch(string op, int total, List<string> errors)
        {
            ShowNotice(Loc.T("L_Main_BatchDone", op, total - errors.Count, total));
            if (errors.Count > 0)
                QuietMessageBox.Show(Loc.T("L_Main_BatchPartial", total - errors.Count, errors.Count,
                                    string.Join(Environment.NewLine, errors)),
                    Loc.T("L_Main_BatchResultTitle", op), MessageBoxButton.OK, MessageKind.Warning);
        }

        // ---------------- 全部删除记录 ----------------

        /// <summary>
        /// 删除记录：与筛选视图联动——删除范围是当前筛选/搜索后可见的行（如筛选「不管理」就只删这些）；
        /// 未启用筛选时沿用旧规则，跳过标记为"不管理"的记录。
        /// </summary>
        private async void BtnDeleteAll_Click(object sender, RoutedEventArgs e)
        {
            bool filtered = FilterActive;
            // 可见行按当前筛选谓词即时计算，避免搜索防抖导致读到上一帧的视图
            var visible = Rows.Where(FilterRow).ToList();
            var targets = filtered ? visible : visible.Where(r => !r.P.Excluded).ToList();
            int count = targets.Count;
            int skipped = visible.Count - count;

            if (count == 0)
            {
                QuietMessageBox.Show(
                    filtered
                        ? Loc.T("L_Main_DeleteAllNoneFiltered")
                        : _cfg.Programs.Count > 0
                            ? Loc.T("L_Main_DeleteAllNoneExcluded")
                            : Loc.T("L_Main_DeleteAllNone"),
                    Loc.T("L_Common_Warning"), MessageBoxButton.OK, MessageKind.Info);
                return;
            }

            var result = QuietMessageBox.Show(
                (filtered
                    ? Loc.T("L_Main_DeleteAllConfirmFiltered", count)
                    : Loc.T("L_Main_DeleteAllConfirm", count)) +
                (!filtered && skipped > 0 ? Loc.T("L_Main_DeleteAllSkipped", skipped) : ""),
                Loc.T("L_Main_DeleteAllTitle"), MessageBoxButton.YesNo, MessageKind.Warning, MessageBoxResult.No);
            if (result != MessageBoxResult.Yes) return;

            var btn = sender as Button;
            object originalContent = btn?.Content;
            if (btn != null)
            {
                btn.IsEnabled = false;
                btn.Content = Loc.T("L_Main_Deleting");
            }
            StatusText.Text = Loc.T("L_Main_DeletingAllStatus");
            ShowBusy(Loc.T("L_Main_DeletingAllStatus"));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var errors = new List<string>();
                // 复制一份再遍历，DeleteEntry 会从 _cfg.Programs 移除项
                await RunOnStaThreadAsync(() =>
                {
                    foreach (var row in targets)
                    {
                        try
                        {
                            _service.DeleteEntry(row.P);
                        }
                        catch (Exception ex)
                        {
                            _service?.Log.Error($"删除记录失败 {row.P.DisplayName}：{ex}");
                            errors.Add($"「{row.P.DisplayName}」：{ex.Message}");
                        }
                    }
                });

                ConfigManager.Save(_cfg);
                RefreshRows();

                // 结果提示前先收起遮罩：遮罩至少停留 700ms，避免记录少时动画一闪而过
                int remain = 700 - (int)watch.ElapsedMilliseconds;
                if (remain > 0) await Task.Delay(remain);
                HideBusy();

                if (errors.Count == 0)
                {
                    ShowNotice(Loc.T("L_Main_DeleteDoneStatus", count));
                    QuietMessageBox.Show(Loc.T("L_Main_DeleteDoneMsg", count), Loc.T("L_Main_DeleteCompleteTitle"),
                        MessageBoxButton.OK, MessageKind.Info);
                }
                else
                {
                    int ok = count - errors.Count;
                    ShowNotice(Loc.T("L_Main_DeletePartialStatus", ok, count));
                    QuietMessageBox.Show(Loc.T("L_Main_DeletePartialMsg", ok, errors.Count,
                                        string.Join(Environment.NewLine, errors)),
                        Loc.T("L_Main_DeleteResultTitle"), MessageBoxButton.OK, MessageKind.Warning);
                }
            }
            finally
            {
                HideBusy();
                Cursor = Cursors.Arrow;
                if (btn != null)
                {
                    btn.IsEnabled = true;
                    btn.Content = originalContent;
                }
            }
        }

        // ---------------- 详情 / 全局规则 ----------------

        /// <summary>当前显示的详情页；null 表示停留在首页。</summary>
        private ProgramView _page;
        /// <summary>打开详情页时那一行的 Id：返回时按它就地刷新列表行（拷贝/删除导致记录数变化则整表刷新）。</summary>
        private string _pageEntryId;

        private void BtnDetail_Click(object sender, RoutedEventArgs e)
        {
            if (RowFrom(sender) is RowVM row) OpenDetail(row.P);
        }

        private void LvPrograms_MouseDoubleClick(object sender, RoutedEventArgs e)
        {
            if (LvPrograms.SelectedItem is RowVM row) OpenDetail(row.P);
        }

        /// <summary>
        /// 打开详情页：详情是主窗口内的页面，与首页互斥显示（不再是独立窗口）。
        /// 首页只做 Collapsed 保活、不卸载，返回时列表不重建、滚动位置与筛选状态原样保留。
        /// </summary>
        private void OpenDetail(ProgramEntry p)
        {
            if (_page != null) return; // 单页面语义：已在详情页时忽略重复打开
            var view = new ProgramView(_cfg, p, _service);
            view.ReturnRequested += (_, _) => CloseProgramPage();
            view.EntryChanged += (_, _) => UpdateTitle(); // 页内「拷贝记录」会切换到新记录
            _page = view;
            _pageEntryId = p.Id;
            PageHost.Content = view;
            PageHost.Visibility = Visibility.Visible;
            HomeRoot.Visibility = Visibility.Collapsed;
            UpdateTitle();
        }

        /// <summary>返回列表：卸载详情页、恢复首页，刷新受影响的列表行并处理删除记录的撤销条。</summary>
        private void CloseProgramPage()
        {
            var view = _page;
            if (view == null) return;
            _page = null;
            var deleted = view.DeletedInfo;
            PageHost.Content = null;
            PageHost.Visibility = Visibility.Collapsed;
            HomeRoot.Visibility = Visibility.Visible;
            UpdateTitle();
            ConfigManager.Save(_cfg);
            // 只刷新受影响的那一行。详情页保存时会用拷贝替换成新的 ProgramEntry 实例，
            // 若走 RefreshRows() 会因引用不等而整表 Clear()+Add()，把滚动位置冲回顶部。
            RefreshRowAfterDetail(_pageEntryId);
            // 详情页删除记录后撤销条改由主窗口底部显示
            if (deleted != null) ShowUndoDeletedRecord(deleted);
        }

        /// <summary>
        /// 撤销「删除记录」：把缓存的记录放回原位置；删除前仍受管时按最新规则重建工作区与快捷方式。
        /// 记录能恢复但重建指令失败时，单独提示（提示文案不再谎报"撤销失败"）。
        /// </summary>
        private void ShowUndoDeletedRecord(ProgramView.DeletedProgram deleted)
        {
            _undoBar.Show(Loc.T("L_Undo_RecordDeleted", deleted.Entry.DisplayName), () =>
            {
                var entry = deleted.Entry;
                _cfg.Programs.Insert(Math.Min(deleted.Index, _cfg.Programs.Count), entry);
                ConfigManager.Save(_cfg);
                RefreshRows();
                if (deleted.WasManaged)
                {
                    try
                    {
                        _service.ApplyInstruction(entry, allowEmptyRules: true);
                        ConfigManager.Save(_cfg);
                        RefreshRows();
                    }
                    catch (PwException ex)
                    {
                        Log.Warn($"撤销删除记录后重建指令失败：{entry.DisplayName}：{ex.UserMessage}");
                        QuietMessageBox.Show(Loc.T("L_Undo_Partial", ex.UserMessage), Loc.T("L_Undo_FailedTitle"),
                            MessageBoxButton.OK, MessageKind.Warning);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"撤销删除记录后重建指令失败：{entry.DisplayName}：{ex.Message}");
                        QuietMessageBox.Show(Loc.T("L_Undo_Partial", ex.Message), Loc.T("L_Undo_FailedTitle"),
                            MessageBoxButton.OK, MessageKind.Warning);
                    }
                }
            });
        }

        /// <summary>按 Id 就地更新详情窗口改动的那一行；记录数变化（新增/删除）才整表刷新。</summary>
        private void RefreshRowAfterDetail(string id)
        {
            if (Rows.Count != _cfg.Programs.Count) { RefreshRows(); return; }

            var updated = _cfg.Programs.FirstOrDefault(x => x.Id == id);
            var row = Rows.FirstOrDefault(r => r.P.Id == id);
            if (updated == null || row == null) { RefreshRows(); return; }

            row.SetProgram(updated);
            row.SetState(ComputeState(updated));
            UpdateStatusText();
        }

        // ---------------- 其他工具栏 ----------------

        private void BtnRunAsAdmin_Click(object sender, RoutedEventArgs e)
        {
            if (App.IsElevated()) App.RestartAsStandardUser();
            else App.RestartElevated();
        }

        private void BtnAbout_Click(object sender, RoutedEventArgs e)
        {
            new AboutWindow { Owner = this }.ShowDialog();
        }

        /// <summary>设置窗口：快捷方式前缀、快捷方式恢复、全局默认路径（原在「说明」窗口中）。</summary>
        private void BtnSettings_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SettingsWindow(_cfg.Settings.ShortcutPrefix, _cfg) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            if (dlg.PrefixResult != null && dlg.PrefixResult != _cfg.Settings.ShortcutPrefix)
            {
                _cfg.Settings.ShortcutPrefix = dlg.PrefixResult;
                ConfigManager.Save(_cfg);
                QuietMessageBox.Show(Loc.T("L_Main_PrefixSaved"), Loc.T("L_Common_Warning"),
                    MessageBoxButton.OK, MessageKind.Info);
            }
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            StartSpin();
            try
            {
                // 清理/扫描放到后台线程，UI 线程保持响应，图标才能持续旋转
                var result = await Task.Run(() =>
                {
                    var cleanup = CleanupManager.Run(_cfg);
                    // 快捷方式改名后按 Id 重连；旧名称数据目录一并迁移到 data\<Id>
                    _service.RunMaintenance();
                    _service.SyncChildProcessAuth();
                    return cleanup;
                });
                ConfigManager.Save(_cfg);
                RefreshRows();
                if (_cfg.Settings.LastCleanupTime is DateTime t)
                {
                    _cleanupTime = t;
                    _cleanupRebuilt = result.WorkspacesRebuilt;
                    _cleanupOrphans = result.OrphanDirsRemoved;
                }
                UpdateCleanupText();
                AnimateRowsIn();
                _ = RefreshOverviewAsync(); // 清理可能腾出空间，概览占用随之更新
            }
            catch (Exception ex) { QuietMessageBox.Show(ex.Message, Loc.T("L_Main_RefreshFailed")); }
            finally { StopSpin(); } // 列表刷新结束才解除禁用
        }

        /// <summary>主窗口快捷键（I4）：F5 刷新、Ctrl+N 添加程序、Ctrl+F 聚焦搜索、Esc 清空搜索。</summary>
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // 首页快捷键只在首页生效：详情页打开时 F5/Ctrl+N/Ctrl+F 作用的是隐藏的首页
            if (_page != null) return;
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;

            if (e.Key == Key.F5)
            {
                e.Handled = true;
                if (!BtnRefresh.IsEnabled) return; // 刷新中不重复触发
                BtnRefresh_Click(BtnRefresh, new RoutedEventArgs());
                return;
            }
            if (ctrl && e.Key == Key.N)
            {
                e.Handled = true;
                BtnAddFiles_Click(null, new RoutedEventArgs()); // 导入按钮的处理逻辑不依赖 sender
                return;
            }
            if (ctrl && e.Key == Key.F)
            {
                e.Handled = true;
                TxtSearch.Focus();
                TxtSearch.SelectAll();
                return;
            }
            if (e.Key == Key.Escape && TxtSearch.Text.Length > 0)
            {
                e.Handled = true;
                TxtSearch.Clear();
            }
        }

        /// <summary>开始刷新：图标持续旋转 + 按钮禁用（刷新期间不可重复点击）。</summary>
        private void StartSpin()
        {
            if (RefreshIcon.RenderTransform is not RotateTransform rt)
            {
                rt = new RotateTransform();
                RefreshIcon.RenderTransform = rt;
            }
            BtnRefresh.IsEnabled = false;
            // 转一整圈约 0.7s 并循环，等刷新真正结束再停
            var anim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(700))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            rt.BeginAnimation(RotateTransform.AngleProperty, anim);
        }

        /// <summary>刷新结束：停转、角度复位、恢复可点击。</summary>
        private void StopSpin()
        {
            if (RefreshIcon.RenderTransform is RotateTransform rt)
            {
                // 清掉动画时钟再复位角度，避免下一圈从当前角度接着算
                rt.BeginAnimation(RotateTransform.AngleProperty, null);
                rt.Angle = 0;
            }
            BtnRefresh.IsEnabled = true;
        }

        /// <summary>
        /// 刷新完成后让「当前视口内」的行依次淡入。按行在视口中的实际位置取前 14 行，
        /// 因此滚动到列表任意位置再刷新，都能看到这段动效（不再固定只动前 14 条数据）。
        /// </summary>
        private void AnimateRowsIn()
        {
            UpdateLayout(); // 先完成布局，确保可见行已生成容器
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var targets = new List<ListBoxItem>();
            for (int i = 0; i < Rows.Count; i++)
            {
                if (LvPrograms.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem container) continue;
                double top;
                try { top = container.TransformToAncestor(LvPrograms).Transform(new Point(0, 0)).Y; }
                catch { continue; }
                // 只取落在列表可视区域内的行
                if (top + container.ActualHeight < 0 || top > LvPrograms.ActualHeight) continue;
                targets.Add(container);
                if (targets.Count >= 14) break; // 交错行数上限，避免长列表拖慢
            }

            for (int i = 0; i < targets.Count; i++)
            {
                var fade = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(240))
                {
                    BeginTime = TimeSpan.FromMilliseconds(i * 28),
                    EasingFunction = ease
                };
                targets[i].BeginAnimation(UIElement.OpacityProperty, fade);
            }
        }
    }

    /// <summary>
    /// 强制 WPF 重新测量所有 Auto（NaN）列宽。
    /// 原理：Auto 列宽只在 ItemsSource 初始化时测一次；ObservableCollection.Move()
    /// 不会触发重测。方法是先把 Auto 列临时设为 0，UpdateLayout 让 WPF 应用，
    /// 再设回 NaN，WPF 就必须按新内容重新测量。
    /// </summary>
    internal static class GridViewExtensions
    {
        public static void RefreshAutoColumns(this System.Windows.Controls.GridView gridView,
                                              System.Windows.Controls.ListView listView)
        {
            if (gridView == null || listView == null) return;

            // 收集所有 Auto 列（Width == NaN）
            var autoCols = gridView.Columns.Where(c => double.IsNaN(c.Width)).ToList();
            if (autoCols.Count == 0) return;

            // 第一步：强制改变列宽 → 触发 WPF 认为需要重新测量
            foreach (var col in autoCols) col.Width = 0;
            listView.UpdateLayout();

            // 第二步：回到 Auto（NaN） → WPF 必须按当前内容重新测量
            foreach (var col in autoCols) col.Width = double.NaN;
            listView.UpdateLayout();
        }
    }

    /// <summary>带可选复选框的消息框结果：Result 为按钮结果，Checked 为复选框勾选状态。</summary>
    internal sealed class OptionMessageResult
    {
        public MessageBoxResult Result { get; init; }
        public bool Checked { get; init; }
    }

    /// <summary>
    /// 应用内统一的消息框入口：使用 MessageDialog（圆角卡片、主题配色、图标语义化），
    /// 不播放任何系统提示音；同时保留 MessageBox 的按钮与默认结果语义。
    /// </summary>
    internal static class QuietMessageBox
    {
        public static MessageBoxResult Show(string text, string title,
                                            MessageBoxButton buttons = MessageBoxButton.OK,
                                            MessageKind kind = MessageKind.Info,
                                            MessageBoxResult defaultResult = MessageBoxResult.None)
            => Show(null, text, title, buttons, kind, defaultResult);

        public static MessageBoxResult Show(Window owner, string text, string title,
                                            MessageBoxButton buttons = MessageBoxButton.OK,
                                            MessageKind kind = MessageKind.Info,
                                            MessageBoxResult defaultResult = MessageBoxResult.None)
        {
            var dialog = new MessageDialog(title, text, buttons, kind, defaultResult);
            ShowDialog(owner, dialog);
            return dialog.Result;
        }

        /// <summary>
        /// 带一个可选复选框（默认不勾选）的消息框：用于「删除记录 + 是否同时删除沙箱数据」这类
        /// 主按钮之外的可选附加动作。勾选结果通过 OptionMessageResult.Checked 返回。
        /// </summary>
        public static OptionMessageResult ShowWithOption(Window owner, string text, string title, string optionText,
                                                         MessageBoxButton buttons = MessageBoxButton.OKCancel,
                                                         MessageKind kind = MessageKind.Warning,
                                                         MessageBoxResult defaultResult = MessageBoxResult.None)
        {
            var dialog = new MessageDialog(title, text, buttons, kind, optionText, defaultResult);
            ShowDialog(owner, dialog);
            return new OptionMessageResult { Result = dialog.Result, Checked = dialog.OptionChecked };
        }

        /// <summary>确定宿主窗口后以模态方式打开：始终在程序窗口内居中（由 MessageDialog 兜底到主窗口）。</summary>
        private static void ShowDialog(Window owner, MessageDialog dialog)
        {
            var effectiveOwner = owner
                ?? Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
            if (effectiveOwner != null && effectiveOwner != dialog && effectiveOwner.IsVisible)
            {
                dialog.Owner = effectiveOwner;
            }
            dialog.ShowDialog();
        }
    }
}
