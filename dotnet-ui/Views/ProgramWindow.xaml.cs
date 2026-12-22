using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Path = System.IO.Path;
using PathwinderMgt.Models;
using PathwinderMgt.Services;

namespace PathwinderMgt.Views
{
    /// <summary>程序详情页（文档 8.2 / 5.2.2 / 4.3）。</summary>
    public partial class ProgramWindow : Window
    {
        /// <summary>详情页删除记录后交给主窗口的撤销信息（记录克隆、原位置、删除前是否受管）。</summary>
        public sealed class DeletedProgram
        {
            public ProgramEntry Entry { get; init; }
            public int Index { get; init; }
            public bool WasManaged { get; init; }
        }

        /// <summary>本次详情页删除了记录时的撤销信息；窗口关闭后由主窗口据此显示撤销条。</summary>
        public DeletedProgram DeletedInfo { get; private set; }

        private readonly AppConfig _cfg;
        private ProgramEntry _p; // 拷贝后切换为新记录，去掉 readonly（拷贝功能文档第 6 节）
        private readonly ProgramService _service;
        private bool _loading;
        private bool _dirty; // 规则等数据已变更，已受管时需显示“更新指令”
        private bool _archSwitching; // 位数切换正在后台执行，防止重复触发
        private VirtVerifyResult _lastVerifyResult; // 最近一次虚拟设备验证结果，用于语言切换重刷汇总

        /// <summary>移除指令后的撤销回调与倒计时（按钮就地显示「3s 撤销」）。</summary>
        private Action _pendingInstructionUndo;
        private System.Windows.Threading.DispatcherTimer _instructionUndoTimer;
        private int _instructionUndoLeft;

        public ProgramWindow(AppConfig cfg, ProgramEntry p, ProgramService service)
        {
            InitializeComponent();
            // 首帧还没渲染出来时窗口会先以原生表面显示，深色主题下会闪白：
            // 内容先置为透明，让首帧只显示窗口底色（窗口 Background 是主题色），
            // 再由 ContentRendered 里的打开动画淡入内容。
            if (Content is FrameworkElement contentRoot) contentRoot.Opacity = 0;
            // Esc 等同右上角叉叉：用冒泡阶段的 KeyDown，控件已处理的 Esc（如收起 ComboBox 下拉）不关窗口
            KeyDown += Window_KeyDown;
            Closed += (_, _) => HideInstructionUndo();
            _cfg = cfg;
            _service = service;

            CmbArch.Items.Add(ProgramEntry.X64);
            CmbArch.Items.Add(ProgramEntry.X86);
            if (p.Architecture == PeDetector.Arm64) CmbArch.Items.Add(PeDetector.Arm64);

            // 语言切换后指令内容等代码赋值的文本需重设
            Loc.LanguageChanged += OnLanguageChanged;
            Closed += (_, _) => Loc.LanguageChanged -= OnLanguageChanged;

            // 数据占用统计在窗口显示后于后台线程执行，不阻塞界面
            Loaded += ProgramWindow_Loaded;

            // 打开动画：内容初始透明（构造函数里已置 Opacity=0），首帧渲染完成后淡入 + 内容轻微上浮，
            // 掩盖「主窗口失活 → 详情出现」的硬切换闪烁
            ContentRendered += (_, _) => PlayOpenAnimation();
            // ContentRendered 只在首次渲染触发；从最小化还原走的是状态恢复，需要单独补一次动画
            // （正常的「最小化」由 WndProc 转交主窗口，详情不会进入最小化，也就不会走到这里）
            StateChanged += (_, _) =>
            {
                if (WindowState == WindowState.Minimized)
                {
                    _wasMinimized = true;
                    // 兜底：极少数绕过 WM_SYSCOMMAND 钩子的最小化路径（如直接 ShowWindow）也把动作
                    // 交给主窗口，保证详情不会单独最小化后既没有任务栏入口、又回不到前台
                    MinimizeOwner();
                    return;
                }
                if (!_wasMinimized) return;
                _wasMinimized = false;
                PlayOpenAnimation();
            };

            LoadEntry(p);
        }

        private bool _wasMinimized; // 记录详情是否处于最小化，用于还原时重播打开动画
        private HwndSource _hwndSource; // 拦截最小化命令用的窗口句柄钩子

        private const int WM_SYSCOMMAND = 0x0112;
        private const int SC_MINIMIZE = 0xF020;

        /// <summary>
        /// 详情与主窗口在任务栏上共用一个入口（详情 ShowInTaskbar=False）。详情自身永远不最小化：
        /// 最小化动作一律转交主窗口，由系统把 owned 窗口随 owner 一起隐藏；从任务栏还原时，
        /// 系统也会在同一轮消息里把详情一起显示，且保持「owned 窗口在 owner 之上」的 z 序。
        /// 若让详情自己最小化，还原时系统是按普通最小化窗口来恢复它的，z 序会落到最大化主窗口
        /// 下面（表现为首页盖住详情好几帧，直到再次激活），因此这里必须拦截 SC_MINIMIZE。
        /// </summary>
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            _hwndSource?.AddHook(WndProc);
            // 首帧渲染前的系统白底与系统浅色标题栏，统一由 WindowSurface 处理
            WindowSurface.Attach(this);
        }

        protected override void OnClosed(EventArgs e)
        {
            _hwndSource?.RemoveHook(WndProc);
            _hwndSource = null;
            base.OnClosed(e);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // 低 4 位是系统命令的保留位，比较前先屏蔽；没有 owner 时不拦截，保留普通最小化行为
            if (msg == WM_SYSCOMMAND && ((int)wParam & 0xFFF0) == SC_MINIMIZE && Owner != null)
            {
                handled = true;
                MinimizeOwner();
                return IntPtr.Zero;
            }
            return IntPtr.Zero;
        }

        /// <summary>把最小化落到主窗口上：详情由系统随 owner 一起隐藏，还原时也一起出现。</summary>
        private void MinimizeOwner()
        {
            if (Owner is Window owner && owner.WindowState != WindowState.Minimized)
                owner.WindowState = WindowState.Minimized;
        }

        [DllImport("user32.dll")]
        private static extern bool ShowOwnedPopups(IntPtr hWnd, bool show);

        /// <summary>
        /// 主窗口还原时立刻把详情显示出来。系统自带的 owned 窗口显示要晚约 30ms（在 owner 还原
        /// 之后单独一轮才 ShowWindow），这段空档会露出首页；这里在 owner 的 StateChanged 里主动
        /// 一起显示，两个窗口在同一轮消息内完成，合成到同一帧。
        /// </summary>
        public void ShowImmediately()
        {
            if (Owner is not Window owner) return;
            ShowOwnedPopups(new WindowInteropHelper(owner).Handle, true);
            // 被 owner 隐藏过的窗口重新显示时，DWM 表面是白色，要等 WPF 重画才变深色。
            // 显示后立刻用主题底色擦一遍客户区：即使 WPF 晚一两帧，看到的也只是深色窗口。
            WindowSurface.FillNow(this);
        }

        /// <summary>详情打开/从最小化还原时的进入动画：500ms 内容淡入 + 轻微上浮。
        /// 只动画内容容器：普通窗口（AllowsTransparency=false）的 Opacity 对窗口背景不可靠，
        /// 会先闪一帧不透明背景（黑屏），因此窗口本身保持不透明，仅内容淡入。</summary>
        private void PlayOpenAnimation()
        {
            var dur = TimeSpan.FromMilliseconds(500);
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            if (Content is FrameworkElement root)
            {
                root.Opacity = 0;
                root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });

                var translate = new TranslateTransform(0, 14);
                root.RenderTransform = translate;
                translate.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(14, 0, dur) { EasingFunction = ease });
            }
        }

        private void OnLanguageChanged()
        {
            if (_p != null) RefreshManagedState();
            RefreshVerifySummary();
            RenderVirtGuide();
        }

        /// <summary>
        /// 详情页快捷键（I4）：Esc 关闭（详情页各改动即时落盘，无未保存内容）；
        /// Delete 删除选中的规则，走规则面板既有校验并二次确认。
        /// </summary>
        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
                return;
            }
            if (e.Key != Key.Delete) return;
            // 输入框里的 Delete 属于文本编辑，不拦截
            if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;

            var panel = _rulesPanel;
            if (panel == null || !ReferenceEquals(PanelHost.Content, panel)) return;

            var removed = panel.ConfirmAndDeleteSelected();
            if (removed != null) e.Handled = true;
            // 撤销条由面板的 RuleDeleted 事件统一弹出（与「删除选中」按钮一致）
        }

        // ---------------- 数据占用（T3）/ 诊断（T2）----------------

        private long _dataSizeBytes = -1;
        private bool _refreshingDataSize; // 防重入锁

        private async void ProgramWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // 首帧之前的系统白底：Loaded 里会做数据统计等初始化，先把客户区刷成主题底色
            WindowSurface.FillNow(this);
            await RefreshDataSizeAsync();
        }

        private async void BtnRefreshData_Click(object sender, RoutedEventArgs e)
        {
            if (_refreshingDataSize) return;
            await RefreshDataSizeAsync();
        }

        /// <summary>后台统计本程序普通规则目标目录的合计体积（排除规则不参与）。</summary>
        private async Task RefreshDataSizeAsync()
        {
            if (_refreshingDataSize) return;
            _refreshingDataSize = true;
            BtnRefreshData.IsEnabled = false;
            StartRefreshSpin();
            try
            {
                var dirs = DataVolume.TargetDirs(_p);
                if (dirs.Count == 0)
                {
                    _dataSizeBytes = 0;
                    TxtDataSize.Text = Loc.T("L_Prog_DataSizeUnknown");
                    return;
                }
                // 有缓存就立刻显示旧值，同时后台重新统计（搬迁/清空后缓存会失效）
                if (DataVolume.TryGetCachedSize(dirs, out long cached))
                {
                    _dataSizeBytes = cached;
                    TxtDataSize.Text = Loc.T("L_Prog_DataSize", DataVolume.FormatSize(cached));
                }
                else
                {
                    TxtDataSize.Text = Loc.T("L_Prog_DataSizeMeasuring");
                }
                try
                {
                    _dataSizeBytes = await DataVolume.MeasureCachedAsync(dirs, TimeSpan.FromSeconds(15));
                    TxtDataSize.Text = Loc.T("L_Prog_DataSize", DataVolume.FormatSize(_dataSizeBytes));
                }
                catch (Exception ex)
                {
                    _dataSizeBytes = -1;
                    TxtDataSize.Text = Loc.T("L_Prog_DataSizeUnknown");
                    _service.Log.Warn($"统计数据体积失败：{ex.Message}");
                }
            }
            finally
            {
                _refreshingDataSize = false;
                // 注意：按钮的恢复可点击由 StopRefreshSpin 在动画真正停下之后再放行，
                // 否则统计命中缓存瞬间完成时，用户在「最短 700ms 旋转动效」期间仍可继续点，
                // 造成「点一下立刻转一下」的反复触发观感。
                await StopRefreshSpinAsync();
                BtnRefreshData.IsEnabled = true;
            }
        }

        /// <summary>启动刷新图标的持续旋转动画（约 0.7 秒一圈，无限重复）。</summary>
        private void StartRefreshSpin()
        {
            if (RefreshIcon.RenderTransform is not RotateTransform rt)
            {
                rt = new RotateTransform();
                RefreshIcon.RenderTransform = rt;
            }
            var anim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(700))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            rt.BeginAnimation(RotateTransform.AngleProperty, anim);
            _spinStartedAt = DateTime.UtcNow;
        }

        /// <summary>停止旋转动画并把角度复位到 0；为防一闪而过，至少让动画跑满 700ms 再停。
        /// 调用方应 await 本方法——返回时按钮才可恢复可点击。</summary>
        private async Task StopRefreshSpinAsync()
        {
            // 与项目内等待遮罩同款的「最短显示时长」策略：统计有缓存命中时几乎瞬间完成，
            // 但用户仍需看到图标转起来的动效，否则会以为没反应。
            var elapsed = DateTime.UtcNow - _spinStartedAt;
            var remain = TimeSpan.FromMilliseconds(700) - elapsed;
            if (remain > TimeSpan.Zero) await Task.Delay(remain);

            if (RefreshIcon.RenderTransform is RotateTransform rt)
            {
                rt.BeginAnimation(RotateTransform.AngleProperty, null);
                rt.Angle = 0;
            }
        }

        private DateTime _spinStartedAt = DateTime.UtcNow;

        private void BtnOpenData_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = DataVolume.ProgramDataRoot(_p);
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                QuietMessageBox.Show(Loc.T("L_Prog_OpenDataFailed", ex.Message), Loc.T("L_Common_Warning"),
                    MessageBoxButton.OK, MessageKind.Warning);
            }
        }

        /// <summary>清理本程序规则目标目录的数据（二次确认，说明会丢失登录态；排除规则不参与）。</summary>
        private async void BtnCleanData_Click(object sender, RoutedEventArgs e)
        {
            var dirs = DataVolume.TargetDirs(_p);
            if (dirs.Count == 0)
            {
                QuietMessageBox.Show(Loc.T("L_Prog_CleanDataNone"), Loc.T("L_Prog_CleanDataTitle"),
                    MessageBoxButton.OK, MessageKind.Info);
                return;
            }

            string size = _dataSizeBytes >= 0 ? DataVolume.FormatSize(_dataSizeBytes) : Loc.T("L_Prog_SizeUnknown");
            if (QuietMessageBox.Show(Loc.T("L_Prog_CleanDataConfirm", size, string.Join(Environment.NewLine, dirs)),
                    Loc.T("L_Prog_CleanDataTitle"), MessageBoxButton.OKCancel, MessageKind.Warning,
                    MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return;

            var errors = new List<string>();
            Cursor = Cursors.Wait;
            BtnCleanData.IsEnabled = false;
            try
            {
                await Task.Run(() =>
                {
                    foreach (string dir in dirs)
                    {
                        try
                        {
                            DataVolume.Clear(dir);
                            Log.Info($"已清理规则目标目录：{dir}");
                        }
                        catch (Exception ex)
                        {
                            // Directory.Delete(dir, true) 是全有或全无，一个文件被占用就整体失败。
                            // 资源管理器有时能成功是因为它用 SHFileOperation，对占用文件处理更宽松。
                            // 这里让用户决定：关掉目标程序再试，或手动清理。
                            Log.Warn($"清理规则目标目录失败：{dir}：{ex.Message}");
                            errors.Add($"{dir}：{ex.Message}");
                        }
                    }
                });
            }
            finally
            {
                Cursor = Cursors.Arrow;
                BtnCleanData.IsEnabled = true;
            }

            await RefreshDataSizeAsync();
            if (errors.Count == 0)
            {
                QuietMessageBox.Show(Loc.T("L_Prog_CleanDataDone", size), Loc.T("L_Prog_CleanDataTitle"),
                    MessageBoxButton.OK, MessageKind.Success);
            }
            else
            {
                QuietMessageBox.Show(Loc.T("L_Prog_CleanDataPartial", errors.Count,
                                        string.Join(Environment.NewLine, errors)),
                    Loc.T("L_Prog_CleanDataTitle"), MessageBoxButton.OK, MessageKind.Warning);
            }
        }

        /// <summary>一键诊断：逐项显示检查结果（文件系统层面，不枚举进程模块）。</summary>
        private async void BtnDiagnose_Click(object sender, RoutedEventArgs e)
        {
            List<DiagnosticItem> items;
            Cursor = Cursors.Wait;
            BtnDiagnose.IsEnabled = false;
            try
            {
                items = await Task.Run(() => Services.Diagnostics.Run(_p, _p.OverrideRules));
            }
            catch (Exception ex)
            {
                Log.Error($"一键诊断失败：{_p.DisplayName}：{ex}");
                QuietMessageBox.Show(Loc.T("L_Prog_DiagFailed", ex.Message), Loc.T("L_Prog_DiagnoseTitle"),
                    MessageBoxButton.OK, MessageKind.Error);
                return;
            }
            finally
            {
                Cursor = Cursors.Arrow;
                BtnDiagnose.IsEnabled = true;
            }

            var sb = new StringBuilder();
            foreach (var item in items)
                sb.AppendLine((item.Passed ? "✔ " : "✘ ") + item.Name + "：" + item.Detail);
            int failed = items.Count(i => !i.Passed);
            sb.AppendLine();
            sb.Append(Loc.T("L_Prog_DiagSummary", items.Count - failed, failed));
            QuietMessageBox.Show(this, sb.ToString(), Loc.T("L_Prog_DiagnoseTitle"),
                MessageBoxButton.OK, failed == 0 ? MessageKind.Success : MessageKind.Warning);
        }

        /// <summary>用指定程序记录填充全部界面字段（拷贝功能文档第 6 节；拷贝成功后切换到新记录）。</summary>
        private void LoadEntry(ProgramEntry p)
        {
            _p = p;

            _loading = true;
            TxtName.Text = p.DisplayName;
            TxtId.Text = p.Id;
            TxtTarget.Text = p.OriginalTarget;
            TxtShortcut.Text = p.OriginalShortcut;

            CmbArch.SelectedItem = p.Architecture;
            TxtArchWarn.Visibility = p.Architecture == PeDetector.Arm64 ? Visibility.Visible : Visibility.Collapsed;

            ChkHookshotLog.IsChecked = p.HookshotLogEnabled;
            ChkExcluded.IsChecked = p.Excluded;
            LoadCpiw(p);
            LoadCau(p);
            LoadVirtualDevice(p);
            InitVirtGuide();

            // 自定义状态：任一规则带独立模式。自定义时跳过 ini 程序级回填
            //（各节模式可能不同，回填会把程序级错改成首节模式，且不应触发补写）
            bool custom = p.OverrideRules.Any(r => r.RedirectMode != null);
            if (!custom)
            {
                // 模式切换：以工作区 ini 为准；ini 已存在但未配置 RedirectMode 时按严格 Simple 显示
                //（内核缺省即 Simple）。这里不再补写 Simple Pro，避免已有指令被悄悄切成读回退、
                // 失去数据隔离；未添加指令时沿用记录值。
                string iniMode = WorkspaceManager.ReadPathwinderRedirectMode(p);
                if (iniMode != null)
                    p.RedirectMode = iniMode;
                else if (File.Exists(Path.Combine(AppPaths.WorkDir(p.Id), "Pathwinder.ini")))
                    p.RedirectMode = ProgramEntry.RedirectModeSimple;
            }
            CmbMode.SelectedIndex = custom ? 3 : p.RedirectMode switch
            {
                ProgramEntry.RedirectModeSimple => 0,
                ProgramEntry.RedirectModeOverlay => 2,
                _ => 1
            };
            _loading = false;

            _dirty = false;
            RebuildRulesPanel();
            RefreshManagedState();
        }

        private RulesPanel _rulesPanel;

        /// <summary>规则删除后的待撤销项与倒计时。</summary>
        private DeletedRule _pendingRuleUndo;
        private System.Windows.Threading.DispatcherTimer _ruleUndoTimer;

        /// <summary>在「规则」标题栏右侧显示撤销入口（3 秒倒计时，超时自动消失）。</summary>
        private void ShowRuleUndo(DeletedRule removed)
        {
            if (removed?.Rule == null) return;

            _pendingRuleUndo = removed;
            TxtRuleUndoLabel.Text = Loc.T("L_Undo_RuleDeleted", removed.Rule.Name);
            RuleUndoInline.Visibility = Visibility.Visible;

            int seconds = 3;
            TxtRuleUndoCountdown.Text = Loc.T("L_Undo_Countdown", seconds);
            if (_ruleUndoTimer != null) _ruleUndoTimer.Stop();
            _ruleUndoTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _ruleUndoTimer.Tick += (_, _) =>
            {
                seconds -= 1;
                if (seconds <= 0) HideRuleUndo();
                else TxtRuleUndoCountdown.Text = Loc.T("L_Undo_Countdown", seconds);
            };
            _ruleUndoTimer.Start();
        }

        private void HideRuleUndo()
        {
            if (_ruleUndoTimer != null)
            {
                _ruleUndoTimer.Stop();
                _ruleUndoTimer = null;
            }
            _pendingRuleUndo = null;
            RuleUndoInline.Visibility = Visibility.Collapsed;
        }

        private void BtnRuleUndo_Click(object sender, RoutedEventArgs e)
        {
            var removed = _pendingRuleUndo;
            HideRuleUndo();
            if (removed != null) _rulesPanel?.RestoreRule(removed);
        }

        private void RebuildRulesPanel()
        {
            bool custom = _p.OverrideRules.Any(r => r.RedirectMode != null);
            var panel = new RulesPanel(_p.OverrideRules, custom, () => _p.RedirectMode,
                ruleName => ConfigManager.ComputeDefaultTargetDir(_p, ruleName),
                () => DataVolume.ProgramDataRoot(_p));
            _rulesPanel = panel;
            // 删除规则（按钮或 Delete 键）后提供 5 秒撤销
            // 规则删除后的撤销显示在「规则」标题栏右侧（3 秒倒计时）
            panel.RuleDeleted += ShowRuleUndo;
            panel.Changed += (_, _) =>
            {
                ConfigManager.Save(_cfg);
                // 已受管：规则立即写入工作区 Pathwinder.ini（与模式/日志开关一致，改完即时生效，
                // 不再依赖“更新指令”）。Prepare 幂等：硬链接已指向 payload 时跳过，仅重写 ini。
                if (IsCurrentlyManaged())
                {
                    try
                    {
                        var pending = WorkspaceManager.Prepare(_p, _p.OverrideRules);
                        if (pending.Count > 0)
                            _service.Log.Warn($"规则已写入 ini，但工作区有文件被运行中的程序占用：" +
                                              $"{string.Join("、", pending)}");
                        _dirty = false;
                    }
                    catch (Exception ex)
                    {
                        // ini 写入失败：回退为显示“更新指令”，用户可手动重试
                        _service.Log.Error($"规则变更同步 ini 失败：{ex.Message}");
                        QuietMessageBox.Show(Loc.T("L_Prog_SyncFailedMsg", ex.Message), Loc.T("L_Prog_SyncFailedTitle"),
                            MessageBoxButton.OK, MessageKind.Warning);
                        _dirty = true;
                    }
                }
                RefreshManagedState();
                // 规则改动可能增减目标目录，体积统计需要重算
                _ = RefreshDataSizeAsync();
            };
            PanelHost.Content = panel;
        }

        /// <summary>按快捷方式实际状态与数据变更状态，互斥显示"添加/更新/移除指令"，并刷新指令内容。</summary>
        private void RefreshManagedState()
        {
            TxtShortcut.Text = _p.OriginalShortcut;
            bool available = ProgramService.IsShortcutAvailable(_p);
            bool managed = IsCurrentlyManaged();
            // 标记为"不管理"：隐藏添加/更新/移除指令，主列表也只保留详情按钮
            bool excluded = _p.Excluded;

            // 三按钮互斥：未受管→"添加指令"；已受管且数据已变更→"更新指令"；已受管且未变更→"移除指令"
            // 目标目录或快捷方式所在位置不可写（受保护目录/公共桌面/只读）时，操作均需管理员权限，统一禁用
            bool writable = _service.IsTargetWritable(_p) && _service.IsShortcutWritable(_p);

            BtnApply.Visibility = managed || excluded || BtnUndoInline.Visibility == Visibility.Visible
                ? Visibility.Collapsed : Visibility.Visible;
            BtnApply.IsEnabled = available && !managed && !excluded && _p.Architecture != PeDetector.Arm64 && writable;

            BtnUpdate.Visibility = !excluded && managed && _dirty ? Visibility.Visible : Visibility.Collapsed;
            BtnUpdate.IsEnabled = writable && !excluded;

            BtnRemove.Visibility = !excluded && managed && !_dirty ? Visibility.Visible : Visibility.Collapsed;
            BtnRemove.IsEnabled = writable && !excluded;

            RefreshInstructionText(managed);
        }

        /// <summary>快捷方式当前是否已改写为本程序的受管快捷方式。</summary>
        private bool IsCurrentlyManaged()
            => File.Exists(_p.OriginalShortcut) &&
               ShortcutManager.IsManaged(_p.OriginalShortcut, AppPaths.RuntimeRoot, out var hash) &&
               string.Equals(hash, _p.Id, StringComparison.OrdinalIgnoreCase);

        /// <summary>已添加指令时显示快捷方式的完整参数（目标/参数/工作目录），否则显示占位。</summary>
        private void RefreshInstructionText(bool managed)
        {
            if (!managed)
            {
                ShowInstructionPlaceholder(Loc.T("L_Prog_NoCommand"));
                return;
            }
            try
            {
                var lnk = ShortcutManager.Read(_p.OriginalShortcut);
                ShowInstructionRows();
                TxtInstrTarget.Text = lnk.TargetPath ?? string.Empty;
                TxtInstrArgs.Text = lnk.Arguments ?? string.Empty;
                TxtInstrWorkDir.Text = lnk.WorkingDirectory ?? string.Empty;
            }
            catch
            {
                ShowInstructionPlaceholder(Loc.T("L_Prog_InstrReadFail"));
            }
        }

        /// <summary>三行「标签 + 值」：标签列固定宽度对齐，值各自只读可选中复制。</summary>
        private void ShowInstructionRows()
        {
            TxtInstrPlaceholder.Visibility = Visibility.Collapsed;
            LblInstrTarget.Visibility = Visibility.Visible;
            LblInstrArgs.Visibility = Visibility.Visible;
            LblInstrWorkDir.Visibility = Visibility.Visible;
            TxtInstrTarget.Visibility = Visibility.Visible;
            TxtInstrArgs.Visibility = Visibility.Visible;
            TxtInstrWorkDir.Visibility = Visibility.Visible;
        }

        /// <summary>未添加指令或读取失败时，整块只显示一行占位说明。</summary>
        private void ShowInstructionPlaceholder(string text)
        {
            LblInstrTarget.Visibility = Visibility.Collapsed;
            LblInstrArgs.Visibility = Visibility.Collapsed;
            LblInstrWorkDir.Visibility = Visibility.Collapsed;
            TxtInstrTarget.Visibility = Visibility.Collapsed;
            TxtInstrArgs.Visibility = Visibility.Collapsed;
            TxtInstrWorkDir.Visibility = Visibility.Collapsed;
            TxtInstrPlaceholder.Text = text;
            TxtInstrPlaceholder.Visibility = Visibility.Visible;
        }

        // ---------------- 位数手动兜底（文档 4.3）----------------

        private async void CmbArch_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading || CmbArch.SelectedItem is not string arch) return;
            if (arch == PeDetector.Arm64) return; // 只是展示项，不允许主动选成 arm64
            if (_archSwitching) return; // 正在切换，忽略重复触发
            if (arch == _p.Architecture) return;

            // 重建工作区、拷贝全部位数二进制、重写快捷方式与 ini 都是磁盘 IO，
            // 放到后台线程执行，避免阻塞 UI 造成切换卡顿。
            _archSwitching = true;
            SetArchUiBusy(true);

            try
            {
                await Task.Run(() =>
                {
                    _service.ChangeArchitecture(_p, arch);
                });

                _dirty = false;
                TxtArchWarn.Visibility = Visibility.Collapsed;
                if (CmbArch.Items.Contains(PeDetector.Arm64)) CmbArch.Items.Remove(PeDetector.Arm64);
                RefreshManagedState();
            }
            catch (PwException ex)
            {
                RestoreArchSelectionAfterFailure();
                HandleError(ex);
            }
            catch (Exception ex)
            {
                RestoreArchSelectionAfterFailure();
                HandleGeneric(ex);
            }
            finally
            {
                _archSwitching = false;
                SetArchUiBusy(false);
            }
        }

        /// <summary>切换失败并回滚记录中的位数后，把下拉框同步回旧值，避免界面显示与实际配置不一致。</summary>
        private void RestoreArchSelectionAfterFailure()
        {
            _loading = true;
            try { CmbArch.SelectedItem = _p.Architecture; }
            finally { _loading = false; }
        }

        /// <summary>位数切换期间显示/隐藏忙碌遮罩并锁定下拉框，防止重复操作。</summary>
        private void SetArchUiBusy(bool busy)
        {
            CmbArch.IsEnabled = !busy;
            ArchBusyOverlay.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (busy)
            {
                TxtArchBusy.SetResourceReference(TextBlock.TextProperty, "L_Prog_ArchSwitching");
            }
        }

        // ---------------- 模式切换（立即重写 ini；自定义→统一模式需确认）----------------

        /// <summary>自定义状态：任一规则带独立模式（详情页“自定义”选项为非持久化的 UI 推导）。</summary>
        private bool HasCustomRuleModes => _p.OverrideRules.Any(r => r.RedirectMode != null);

        private void CmbMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;

            // 切到「自定义」：把程序级当前值物化到每条规则，规则级下拉变为可编辑；ini 内容等价不变
            if (CmbMode.SelectedIndex == 3)
            {
                if (!HasCustomRuleModes)
                {
                    foreach (var r in _p.OverrideRules)
                        r.RedirectMode = _p.RedirectMode;
                    ConfigManager.Save(_cfg);
                }
                _rulesPanel?.SetCustomMode(true);
                return;
            }

            string mode = CmbMode.SelectedIndex switch
            {
                0 => ProgramEntry.RedirectModeSimple,
                2 => ProgramEntry.RedirectModeOverlay,
                _ => ProgramEntry.RedirectModeSimplePro
            };

            // 自定义 → 非自定义：覆盖前确认（清除各规则独立模式不可逆）
            if (HasCustomRuleModes)
            {
                string display = CmbMode.SelectedIndex switch { 0 => "Simple", 2 => "Overlay", _ => "SimplePro" };
                if (QuietMessageBox.Show(Loc.T("L_Prog_ModeCustomConfirm", display),
                        Loc.T("L_Prog_Mode"), MessageBoxButton.OKCancel, MessageKind.Question) != MessageBoxResult.OK)
                {
                    _loading = true;
                    CmbMode.SelectedIndex = 3; // 回退到自定义
                    _loading = false;
                    return;
                }
                foreach (var r in _p.OverrideRules)
                    r.RedirectMode = null;
            }

            _p.RedirectMode = mode;
            try
            {
                // 统一模式时也必须重写 ini：自定义期间各规则可能写入过独立的 RedirectMode 行
                WorkspaceManager.SetPathwinderRedirectMode(_p); // 未添加指令时为空操作，Prepare 时按记录写入
                ConfigManager.Save(_cfg);
                _rulesPanel?.SetCustomMode(false);
            }
            catch (Exception ex)
            {
                QuietMessageBox.Show(Loc.T("L_Prog_ModeUpdateFailed", ex.Message), Loc.T("L_Common_Warning"),
                    MessageBoxButton.OK, MessageKind.Warning);
            }
        }

        /// <summary>把 CPIW 字段从当前记录加载到卡片。勾选时展开排除子串下拉框，否则折叠。</summary>
        private void LoadCpiw(ProgramEntry p)
        {
            ChkCpiwEnable.IsChecked = p.CpiwInjectionEnabled;
            string exclude = (p.CpiwExcludeSubstrings != null && p.CpiwExcludeSubstrings.Count > 0)
                ? p.CpiwExcludeSubstrings[0]
                : "--type=compute-only-renderer";
            exclude = CleanExcludeSubstring(exclude);
            // 老配置可能已混入 UI 中文后缀，就地覆盖掉脏数据，下次任意保存时自然落盘
            if (p.CpiwExcludeSubstrings != null && p.CpiwExcludeSubstrings.Count > 0)
                p.CpiwExcludeSubstrings[0] = exclude;
            SelectExcludeItem(CmbCpiwExclude, exclude);
            PanelCpiw.Visibility = p.CpiwInjectionEnabled ? Visibility.Visible : Visibility.Collapsed;
            TxtCpiwAutoSave.Visibility = Visibility.Collapsed;
        }

        /// <summary>清理老配置里混入的 UI 中文后缀（双空格/单空格/紧贴中文三种形态都剥掉）。
        /// 仅保留 --type=xxx 这类 ASCII 子串。</summary>
        private static string CleanExcludeSubstring(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "--type=compute-only-renderer";
            // 取第一个非 ASCII 字符之前的部分（中文必然非 ASCII），再去掉尾部空格
            int cut = raw.Length;
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] > 0x7F) { cut = i; break; }
            }
            return raw.Substring(0, cut).TrimEnd();
        }

        /// <summary>把纯子串（如 --type=renderer）映射为下拉框选项索引；未命中时默认选第 0 项。</summary>
        private static int FindExcludeIndex(ComboBox box, string pureSubstring)
        {
            for (int i = 0; i < box.Items.Count; i++)
            {
                if (box.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag as string, pureSubstring?.Trim(), StringComparison.Ordinal))
                    return i;
            }
            return 0;
        }

        private static void SelectExcludeItem(ComboBox box, string pureSubstring)
        {
            int idx = FindExcludeIndex(box, pureSubstring);
            box.SelectedIndex = idx;
        }

        /// <summary>从当前选中项提取纯子串（读取 ComboBoxItem.Tag）。</summary>
        private static string GetPureSubstring(ComboBox box)
        {
            return (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        }

        private void ChkCpiwEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _p.CpiwInjectionEnabled = ChkCpiwEnable.IsChecked == true;
            PanelCpiw.Visibility = _p.CpiwInjectionEnabled ? Visibility.Visible : Visibility.Collapsed;

            // 互斥：CPIW 与 CPAUW 同时只能启用一个
            if (_p.CpiwInjectionEnabled && _p.CauInjectionEnabled)
            {
                _p.CauInjectionEnabled = false;
                _loading = true;
                try
                {
                    ChkCauEnable.IsChecked = false;
                }
                finally
                {
                    _loading = false;
                }
                PanelCau.Visibility = Visibility.Collapsed;
            }
            SaveCpiw();
            if (_p.CpiwInjectionEnabled)
            {
                // 连带刷新 CAW 段（已置 false）
                try { WorkspaceManager.SetCauInjection(_p); } catch { /* 忽略，主保存已处理 */ }
            }
        }

        private void LoadCau(ProgramEntry p)
        {
            ChkCauEnable.IsChecked = p.CauInjectionEnabled;
            string exclude = (p.CauExcludeSubstrings != null && p.CauExcludeSubstrings.Count > 0)
                ? p.CauExcludeSubstrings[0]
                : "--type=compute-only-renderer";
            exclude = CleanExcludeSubstring(exclude);
            if (p.CauExcludeSubstrings != null && p.CauExcludeSubstrings.Count > 0)
                p.CauExcludeSubstrings[0] = exclude;
            SelectExcludeItem(CmbCauExclude, exclude);
            PanelCau.Visibility = p.CauInjectionEnabled ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ChkCauEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _p.CauInjectionEnabled = ChkCauEnable.IsChecked == true;
            PanelCau.Visibility = _p.CauInjectionEnabled ? Visibility.Visible : Visibility.Collapsed;

            // 互斥：CAW 勾选时取消 CPIW
            if (_p.CauInjectionEnabled && _p.CpiwInjectionEnabled)
            {
                _p.CpiwInjectionEnabled = false;
                _loading = true;
                try
                {
                    ChkCpiwEnable.IsChecked = false;
                }
                finally
                {
                    _loading = false;
                }
                PanelCpiw.Visibility = Visibility.Collapsed;
            }

            try
            {
                ConfigManager.Save(_cfg);
                WorkspaceManager.SetCauInjection(_p);
                if (_p.CauInjectionEnabled)
                {
                    // 连带刷新 CPIW 段（已置 false）
                    WorkspaceManager.SetCpiwInjection(_p);
                }
            }
            catch (Exception ex)
            {
                QuietMessageBox.Show(ex.Message, Loc.T("L_Common_Warning"), MessageBoxButton.OK, MessageKind.Warning);
            }
        }

        /// <summary>CPIW 下拉框选中即保存：剥离中文含义后缀，写入 CpiwExcludeSubstrings，弹出「已自动保存」反馈。</summary>
        private void CmbCpiwExclude_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_loading) return;
            string value = GetPureSubstring(CmbCpiwExclude);
            if (string.IsNullOrWhiteSpace(value)) return;

            // 只编辑列表第一条；旧配置中隐藏的其它条目原样保留
            var entries = new List<string> { value };
            if (_p.CpiwExcludeSubstrings != null)
                for (int i = 1; i < _p.CpiwExcludeSubstrings.Count; i++)
                    entries.Add(_p.CpiwExcludeSubstrings[i]);
            _p.CpiwExcludeSubstrings = IniWriter.NormalizeCpiwExcludeSubstrings(entries);
            SaveCpiw(showFeedback: true);
        }

        /// <summary>CAW 下拉框选中即保存：剥离中文含义后缀，写入 CauExcludeSubstrings。</summary>
        private void CmbCauExclude_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_loading) return;
            string value = GetPureSubstring(CmbCauExclude);
            if (string.IsNullOrWhiteSpace(value)) return;

            var entries = new List<string> { value };
            if (_p.CauExcludeSubstrings != null)
                for (int i = 1; i < _p.CauExcludeSubstrings.Count; i++)
                    entries.Add(_p.CauExcludeSubstrings[i]);
            _p.CauExcludeSubstrings = IniWriter.NormalizeCpiwExcludeSubstrings(entries);

            try
            {
                ConfigManager.Save(_cfg);
                WorkspaceManager.SetCauInjection(_p);
            }
            catch (Exception ex)
            {
                QuietMessageBox.Show(Loc.T("L_Prog_ModeUpdateFailed", ex.Message), Loc.T("L_Common_Warning"),
                    MessageBoxButton.OK, MessageKind.Warning);
            }
        }

        /// <summary>持久化 CPIW 配置：保存 config.json + 立即刷新工作区 ini。</summary>
        /// <param name="showFeedback">是否在右上角弹「已自动保存」提示。勾选开关走静默路径（false），与其它 checkbox 对齐；
        /// 仅排除子串下拉框失焦编辑走带提示路径（true），与虚拟设备输入框失焦自动保存语义一致。</param>
        private void SaveCpiw(bool showFeedback = false)
        {
            try
            {
                ConfigManager.Save(_cfg);
                WorkspaceManager.SetCpiwInjection(_p);
                if (showFeedback) ShowCpiwSavedFeedback();
            }
            catch (Exception ex)
            {
                QuietMessageBox.Show(Loc.T("L_Prog_ModeUpdateFailed", ex.Message), Loc.T("L_Common_Warning"),
                    MessageBoxButton.OK, MessageKind.Warning);
            }
        }

        private System.Windows.Threading.DispatcherTimer _cpiwFeedbackTimer;

        /// <summary>CPIW 卡片右上角"已保存"提示，2 秒后淡出。</summary>
        private void ShowCpiwSavedFeedback()
        {
            TxtCpiwAutoSave.SetResourceReference(TextBlock.TextProperty, "L_Prog_VirtAutoSaved");
            TxtCpiwAutoSave.Visibility = Visibility.Visible;
            TxtCpiwAutoSave.BeginAnimation(UIElement.OpacityProperty, null);
            TxtCpiwAutoSave.Opacity = 1;
            _cpiwFeedbackTimer?.Stop();
            _cpiwFeedbackTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _cpiwFeedbackTimer.Tick += (_, _) =>
            {
                _cpiwFeedbackTimer.Stop();
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200));
                fade.Completed += (_, _) => TxtCpiwAutoSave.Visibility = Visibility.Collapsed;
                TxtCpiwAutoSave.BeginAnimation(UIElement.OpacityProperty, fade);
            };
            _cpiwFeedbackTimer.Start();
        }

        private void ChkHookshotLog_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            bool enabled = ChkHookshotLog.IsChecked == true;
            _p.HookshotLogEnabled = enabled;
            try
            {
                WorkspaceManager.SetHookshotLogLevel(_p);
                ConfigManager.Save(_cfg);
            }
            catch (Exception ex)
            {
                QuietMessageBox.Show(Loc.T("L_Prog_LogUpdateFailed", ex.Message), Loc.T("L_Common_Warning"),
                    MessageBoxButton.OK, MessageKind.Warning);
            }
        }
        /// <summary>标记为"不管理"：主列表仅保留详情按钮，批量操作自动跳过。已受管时提示已有指令不会改动。</summary>
        private void ChkExcluded_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            bool excluded = ChkExcluded.IsChecked == true;
            if (excluded && IsCurrentlyManaged() && QuietMessageBox.Show(
                    Loc.T("L_Prog_ExcludedMsg"),
                    Loc.T("L_Prog_ExcludedTitle"), MessageBoxButton.OKCancel, MessageKind.Question) != MessageBoxResult.OK)
            {
                _loading = true;
                ChkExcluded.IsChecked = false;
                _loading = false;
                return;
            }
            _p.Excluded = excluded;
            ConfigManager.Save(_cfg);
            RefreshManagedState();
        }

        // ---------------- 虚拟设备 ----------------

        private System.Windows.Threading.DispatcherTimer _autoSaveTimer;

        /// <summary>从 ProgramEntry.VirtualDevice 填充 UI 控件；没有配置时默认收起并清空。
        /// 加载阶段瞬时定位展开/收起状态，不播放动画（避免窗口初次显示时跳动）。</summary>
        private void LoadVirtualDevice(ProgramEntry p)
        {
            var vd = p.VirtualDevice;
            bool enabled = vd?.Enabled == true;
            ChkVirtualEnable.IsChecked = enabled;

            // 清除可能残留的动画，恢复 Auto 高度，瞬时设置可见性
            AccordionHost.BeginAnimation(FrameworkElement.HeightProperty, null);
            AccordionHost.ClearValue(FrameworkElement.HeightProperty);
            AccordionHost.BeginAnimation(UIElement.OpacityProperty, null);
            AccordionHost.Opacity = enabled ? 1 : 0;
            AccordionHost.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

            foreach (var tb in new[] { TxtVirtMachineGuid, TxtVirtComputerName, TxtVirtMac, TxtVirtDiskSerial, TxtVirtDomain })
                tb.IsEnabled = enabled;

            TxtVirtMachineGuid.Text = vd?.MachineGuid ?? "";
            TxtVirtComputerName.Text = vd?.ComputerName ?? "";
            TxtVirtMac.Text = vd?.MacAddress ?? "";
            TxtVirtDiskSerial.Text = vd?.DiskSerial ?? "";
            TxtVirtDomain.Text = vd?.Domain ?? "";

            // 恢复上次验证结果快照（无快照则保持默认空心圆）
            ResetVerifyStates();
            if (!string.IsNullOrEmpty(vd?.VerifySnapshot))
            {
                var snap = DeserializeVerifySnapshot(vd.VerifySnapshot);
                if (snap != null)
                    ApplyVerifyResultInstant(snap);
            }
        }

        /// <summary>快照格式：每状态 0/1/2 (Unconfigured/Passed/NotDetected) 用逗号分隔，末位带日志数，如 "1,2,1,0,2,5"。</summary>
        private static string SerializeVerifySnapshot(VirtVerifyResult r) =>
            $"{(int)r.MachineGuid},{(int)r.ComputerName},{(int)r.MacAddress},{(int)r.DiskSerial},{(int)r.Domain},{r.LogFilesScanned}";

        private static VirtVerifyResult DeserializeVerifySnapshot(string snap)
        {
            if (string.IsNullOrWhiteSpace(snap)) return null;
            var parts = snap.Split(',');
            // 兼容：老版本 5 项（无 Domain），新版本 6 项（有 Domain）
            if (parts.Length != 5 && parts.Length != 6) return null;
            try
            {
                var r = new VirtVerifyResult
                {
                    MachineGuid = (VirtVerifyState)int.Parse(parts[0]),
                    ComputerName = (VirtVerifyState)int.Parse(parts[1]),
                    MacAddress = (VirtVerifyState)int.Parse(parts[2]),
                    DiskSerial = (VirtVerifyState)int.Parse(parts[3]),
                    Domain = parts.Length >= 6 ? (VirtVerifyState)int.Parse(parts[4]) : VirtVerifyState.Unconfigured,
                    LogFilesScanned = int.Parse(parts[parts.Length >= 6 ? 5 : 4])
                };
                return r;
            }
            catch { return null; }
        }

        /// <summary>非动画式渲染（详情页重开恢复快照时使用，避免弹入动画闪烁）。</summary>
        private void ApplyVerifyResultInstant(VirtVerifyResult r)
        {
            _lastVerifyResult = r;
            SetCircleState(CircleMachineGuid, FillMachineGuid, GlyphMachineGuid, ScaleMachineGuid, r.MachineGuid);
            SetCircleState(CircleComputerName, FillComputerName, GlyphComputerName, ScaleComputerName, r.ComputerName);
            SetCircleState(CircleMac, FillMac, GlyphMac, ScaleMac, r.MacAddress);
            SetCircleState(CircleDiskSerial, FillDiskSerial, GlyphDiskSerial, ScaleDiskSerial, r.DiskSerial);
            SetCircleState(CircleDomain, FillDomain, GlyphDomain, ScaleDomain, r.Domain);
            RefreshVerifySummary();
        }

        /// <summary>手风琴展开/收起：高度 + 透明度过渡；展开完成后释放高度回 Auto，便于内容自适应。</summary>
        private void AnimateAccordion(bool expand)
        {
            const int dur = 220;
            if (expand)
            {
                AccordionHost.Visibility = Visibility.Visible;
                AccordionHost.UpdateLayout();
                AccordionHost.BeginAnimation(UIElement.OpacityProperty, null);
                AccordionHost.Opacity = 0;

                double availW = AccordionHost.ActualWidth;
                if (availW <= 0) availW = ActualWidth;
                PanelVirtualDevice.Measure(new Size(availW, double.PositiveInfinity));
                double targetH = PanelVirtualDevice.DesiredSize.Height;

                var hAnim = new DoubleAnimation(0, targetH, TimeSpan.FromMilliseconds(dur))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                hAnim.Completed += (_, _) =>
                {
                    AccordionHost.BeginAnimation(FrameworkElement.HeightProperty, null);
                    AccordionHost.ClearValue(FrameworkElement.HeightProperty);
                };
                var oAnim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(dur));
                AccordionHost.BeginAnimation(FrameworkElement.HeightProperty, hAnim);
                AccordionHost.BeginAnimation(UIElement.OpacityProperty, oAnim);
            }
            else
            {
                AccordionHost.BeginAnimation(UIElement.OpacityProperty, null);
                double fromH = AccordionHost.ActualHeight;
                var hAnim = new DoubleAnimation(fromH, 0, TimeSpan.FromMilliseconds(dur))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
                hAnim.Completed += (_, _) =>
                {
                    AccordionHost.Visibility = Visibility.Collapsed;
                    AccordionHost.BeginAnimation(FrameworkElement.HeightProperty, null);
                };
                var oAnim = new DoubleAnimation(AccordionHost.Opacity, 0, TimeSpan.FromMilliseconds(dur));
                AccordionHost.BeginAnimation(FrameworkElement.HeightProperty, hAnim);
                AccordionHost.BeginAnimation(UIElement.OpacityProperty, oAnim);
            }
        }

        /// <summary>勾选/取消「使用虚拟设备」：平滑展开/收起配置区、启用/禁用输入框、状态变更立即保存。</summary>
        private void ChkVirtualEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            bool enabled = ChkVirtualEnable.IsChecked == true;
            AnimateAccordion(enabled);
            foreach (var tb in new[] { TxtVirtMachineGuid, TxtVirtComputerName, TxtVirtMac, TxtVirtDiskSerial, TxtVirtDomain })
                tb.IsEnabled = enabled;

            // 勾选状态变更立即保存（config.json + Pathwinder.ini 同步更新）
            SaveVirtualDevice(discardContent: false);
            // 配置变化后旧验证结果失效，重置指示器
            ResetVerifyStates();
        }

        /// <summary>随机生成一套互洽的假指纹：GUID / 机器名 / MAC / 磁盘序号。</summary>
        private void BtnVirtRandom_Click(object sender, RoutedEventArgs e)
        {
            var rng = System.Random.Shared;

            // MachineGuid：标准 GUID 字符串
            TxtVirtMachineGuid.Text = System.Guid.NewGuid().ToString();

            // ComputerName：DESKTOP- + 8 位大写字母数字
            const string alnum = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            var sb = new StringBuilder("DESKTOP-", 16);
            for (int i = 0; i < 8; i++) sb.Append(alnum[rng.Next(alnum.Length)]);
            TxtVirtComputerName.Text = sb.ToString();

            // MAC 地址：6 组十六进制，冒号分隔
            var macBytes = new byte[6];
            rng.NextBytes(macBytes);
            macBytes[0] = (byte)(macBytes[0] & 0xFE); // 最高位清零，确保单播
            TxtVirtMac.Text = string.Join(":", macBytes.Select(b => b.ToString("X2")));

            // 磁盘序列号：16 位随机十六进制
            var diskBytes = new byte[8];
            rng.NextBytes(diskBytes);
            TxtVirtDiskSerial.Text = Convert.ToHexString(diskBytes);

            // DNS 域名：8 位小写字母 + 常见内网后缀（如 kxmqzrta.local）
            const string letters = "abcdefghijklmnopqrstuvwxyz";
            var domain = new StringBuilder(16);
            for (int i = 0; i < 8; i++) domain.Append(letters[rng.Next(letters.Length)]);
            string[] suffixes = { "local", "lan", "work", "net", "private", "corp" };
            TxtVirtDomain.Text = domain.Append('.').Append(suffixes[rng.Next(suffixes.Length)]).ToString();

            SaveVirtualDevice(discardContent: false);
            ResetVerifyStates();
        }

        /// <summary>复制按钮：按 Tag 定位对应输入框，复制其文本到剪贴板。</summary>
        private void BtnVirtCopy_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;
            TextBox src = (btn.Tag as string) switch
            {
                "MachineGuid" => TxtVirtMachineGuid,
                "ComputerName" => TxtVirtComputerName,
                "MacAddress" => TxtVirtMac,
                "DiskSerial" => TxtVirtDiskSerial,
                "Domain" => TxtVirtDomain,
                _ => null
            };
            if (src == null) return;
            try { Clipboard.SetText(src.Text ?? ""); }
            catch { /* 剪贴板被占用时静默忽略 */ }
            ShowCopyFeedback();
        }

        /// <summary>输入框失焦：自动保存 + 浮现「✓ 已自动保存」+ 当前行边框主色高亮。</summary>
        private void TxtVirt_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            SaveVirtualDevice(discardContent: false);
            ShowAutoSaveFeedback(sender as TextBox);
            // 清焦点：先给当前行设 FocusVisualStyle={x:Null}（VirtInputRow 已有），
            // 再显式清键盘焦点。用 Dispatcher 延迟确保 WPF 焦点状态在下一帧更新完成。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Keyboard.ClearFocus();
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>显示自动保存反馈：文字浮现，并把所编辑行的边框瞬时高亮为主色。</summary>
        private void ShowAutoSaveFeedback(TextBox tb)
        {
            TxtVirtAutoSave.SetResourceReference(TextBlock.TextProperty, "L_Prog_VirtAutoSaved");
            TxtVirtAutoSave.Visibility = Visibility.Visible;
            TxtVirtAutoSave.BeginAnimation(UIElement.OpacityProperty, null);
            TxtVirtAutoSave.Opacity = 1;

            // 定位所编辑行（TextBox → Grid → Border），边框主色高亮，2s 后还原
            if (tb?.Parent is Grid g && g.Parent is Border row)
                row.BorderBrush = TBrush("Accent");
            StartAutoSaveTimer();
        }

        private void ShowCopyFeedback()
        {
            TxtVirtAutoSave.Text = Loc.T("L_Prog_VirtCopied");
            TxtVirtAutoSave.Visibility = Visibility.Visible;
            TxtVirtAutoSave.BeginAnimation(UIElement.OpacityProperty, null);
            TxtVirtAutoSave.Opacity = 1;
            StartAutoSaveTimer();
        }

        /// <summary>2 秒后淡出反馈文字并还原所有行边框（同时把 Text 恢复为 DynamicResource 绑定）。</summary>
        private void StartAutoSaveTimer()
        {
            _autoSaveTimer?.Stop();
            _autoSaveTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _autoSaveTimer.Tick += (_, _) =>
            {
                _autoSaveTimer.Stop();
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200));
                fade.Completed += (_, _) =>
                {
                    TxtVirtAutoSave.Visibility = Visibility.Collapsed;
                    TxtVirtAutoSave.SetResourceReference(TextBlock.TextProperty, "L_Prog_VirtAutoSaved");
                };
                TxtVirtAutoSave.BeginAnimation(UIElement.OpacityProperty, fade);
                foreach (var r in new[] { RowVirtMachineGuid, RowVirtComputerName, RowVirtMac, RowVirtDiskSerial, RowVirtDomain })
                    r.ClearValue(Border.BorderBrushProperty);
            };
            _autoSaveTimer.Start();
        }

        private Brush TBrush(string key) => TryFindResource(key) as Brush;

        /// <summary>收集 UI 字段保存到 ProgramEntry.VirtualDevice。
        /// 取消勾选时保留 MachineGuid/ComputerName/Mac/DiskSerial 值，仅 Enabled=false。
        /// 同时保留上次验证快照（VerifySnapshot），只有在 ResetVerifyStates / ChkVirtualEnable 关闭时才清除。</summary>
        private void SaveVirtualDevice(bool discardContent)
        {
            bool enabled = ChkVirtualEnable.IsChecked == true;
            string prevSnap = _p.VirtualDevice?.VerifySnapshot;

            if (discardContent)
            {
                _p.VirtualDevice = null;
            }
            else
            {
                var vd = new VirtualDeviceSettings
                {
                    Enabled = enabled,
                    MachineGuid = TxtVirtMachineGuid.Text.Trim(),
                    ComputerName = TxtVirtComputerName.Text.Trim(),
                    MacAddress = TxtVirtMac.Text.Trim(),
                    DiskSerial = TxtVirtDiskSerial.Text.Trim(),
                    Domain = TxtVirtDomain.Text.Trim(),
                    VerifySnapshot = prevSnap  // 保留上次验证结果
                };
                _p.VirtualDevice = vd;
            }

            try
            {
                ConfigManager.Save(_cfg);

                // 已受管的程序，立即刷新 Pathwinder.ini（内核 hook 读取）
                string workDir = Path.Combine(AppPaths.RuntimeRoot, _p.Id);
                if (Directory.Exists(workDir))
                {
                    try
                    {
                        IniWriter.Write(Path.Combine(workDir, "Pathwinder.ini"),
                            _p.OverrideRules ?? new List<Rule>(),
                            _p.RedirectMode,
                            _p.VirtualDevice,
                            _p.HookshotLogEnabled,
                            _p.CpiwInjectionEnabled,
                            _p.CpiwExcludeSubstrings,
                            _p.CauInjectionEnabled,
                            _p.CauExcludeSubstrings);
                    }
                    catch { /* ini 写失败不影响 config.json 保存 */ }
                }
            }
            catch (Exception ex)
            {
                QuietMessageBox.Show(Loc.T("L_Prog_LogUpdateFailed", ex.Message), Loc.T("L_Common_Warning"),
                    MessageBoxButton.OK, MessageKind.Warning);
            }
        }

        // ---------------- 虚拟设备：首次使用引导（读完全部步骤后才显示「验证」） ----------------

        private static readonly string[] VirtGuideTitleKeys =
        {
            "L_Prog_VirtGuideStep1Title", "L_Prog_VirtGuideStep2Title",
            "L_Prog_VirtGuideStep3Title", "L_Prog_VirtGuideStep4Title"
        };

        private static readonly string[] VirtGuideBodyKeys =
        {
            "L_Prog_VirtGuideStep1Body", "L_Prog_VirtGuideStep2Body",
            "L_Prog_VirtGuideStep3Body", "L_Prog_VirtGuideStep4Body"
        };

        private int _virtGuideStep;

        /// <summary>按记录里的完成标记：未读完只显示引导，读完后只显示配置区与按钮。</summary>
        private void InitVirtGuide()
        {
            bool done = _p.VirtualGuideDone;
            VirtGuideCard.Visibility = done ? Visibility.Collapsed : Visibility.Visible;
            VirtBodyPanel.Visibility = done ? Visibility.Visible : Visibility.Collapsed;
            _virtGuideStep = 0;
            RenderVirtGuide();
        }

        /// <summary>按当前步骤与语言刷新引导文案、步骤圆点与按钮状态。</summary>
        private void RenderVirtGuide()
        {
            if (TxtVirtGuideStepTitle == null) return;
            if (_virtGuideStep < 0) _virtGuideStep = 0;
            if (_virtGuideStep > VirtGuideTitleKeys.Length - 1) _virtGuideStep = VirtGuideTitleKeys.Length - 1;

            TxtVirtGuideStep.Text = Loc.T("L_Guide_Step", _virtGuideStep + 1, VirtGuideTitleKeys.Length);
            TxtVirtGuideStepTitle.Text = Loc.T(VirtGuideTitleKeys[_virtGuideStep]);
            TxtVirtGuideBody.Text = Loc.T(VirtGuideBodyKeys[_virtGuideStep]);
            BtnVirtGuideBack.IsEnabled = _virtGuideStep > 0;
            BtnVirtGuideNext.Content = Loc.T(_virtGuideStep == VirtGuideTitleKeys.Length - 1
                ? "L_Prog_VirtGuideFinish" : "L_Guide_Next");
            ApplyVirtGuideMarks();
        }

        /// <summary>步骤圆点：当前步用主色，其余置灰；用资源引用而非直接赋值，主题切换时自动跟随。</summary>
        private void ApplyVirtGuideMarks()
        {
            var dots = new[] { BdVirtStep1, BdVirtStep2, BdVirtStep3, BdVirtStep4 };
            var texts = new[] { TxtVirtStep1, TxtVirtStep2, TxtVirtStep3, TxtVirtStep4 };
            for (int i = 0; i < dots.Length; i++)
            {
                bool active = i == _virtGuideStep;
                dots[i].SetResourceReference(Border.BackgroundProperty, active ? "Accent" : "StatusIdleBg");
                texts[i].SetResourceReference(TextBlock.ForegroundProperty, active ? "OnAccent" : "TextMuted");
            }
        }

        private void BtnVirtGuideNext_Click(object sender, RoutedEventArgs e)
        {
            if (_virtGuideStep < VirtGuideTitleKeys.Length - 1)
            {
                _virtGuideStep++;
                RenderVirtGuide();
                return;
            }

            // 读完最后一步：记录完成，收起引导并放出全部配置与按钮
            _p.VirtualGuideDone = true;
            try { ConfigManager.Save(_cfg); } catch { /* 保存失败下次仍展示引导，不影响使用 */ }
            VirtGuideCard.Visibility = Visibility.Collapsed;
            VirtBodyPanel.Visibility = Visibility.Visible;
        }

        private void BtnVirtGuideBack_Click(object sender, RoutedEventArgs e)
        {
            if (_virtGuideStep == 0) return;
            _virtGuideStep--;
            RenderVirtGuide();
        }

        // ---------------- 虚拟设备验证（一键检查日志命中） ----------------

        /// <summary>把 4 个验证状态指示器重置为默认空心圆（○），并清空汇总与缓存结果。</summary>
        private void ResetVerifyStates()
        {
            _lastVerifyResult = null;
            SetCircleState(CircleMachineGuid, FillMachineGuid, GlyphMachineGuid, ScaleMachineGuid, VirtVerifyState.Unconfigured);
            SetCircleState(CircleComputerName, FillComputerName, GlyphComputerName, ScaleComputerName, VirtVerifyState.Unconfigured);
            SetCircleState(CircleMac, FillMac, GlyphMac, ScaleMac, VirtVerifyState.Unconfigured);
            SetCircleState(CircleDiskSerial, FillDiskSerial, GlyphDiskSerial, ScaleDiskSerial, VirtVerifyState.Unconfigured);
            SetCircleState(CircleDomain, FillDomain, GlyphDomain, ScaleDomain, VirtVerifyState.Unconfigured);
            TxtVirtVerifySummary.Visibility = Visibility.Collapsed;
        }

        /// <summary>设置单个状态圆的外观：默认空心 / 通过（绿✓） / 失败（红✕）。
        /// 注意：不能用 ClearValue 清 Stroke——XAML 里 DynamicResource 也是本地值，清掉会让圆圈消失；
        /// 这里显式回灌默认值以保持主题跟随。</summary>
        private void SetCircleState(Grid circle, Ellipse fill, TextBlock glyph, ScaleTransform scale, VirtVerifyState state)
        {
            StopPulse(circle);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
            switch (state)
            {
                case VirtVerifyState.Passed:
                    fill.Fill = TBrush("Success");
                    fill.Stroke = TBrush("Success");
                    fill.StrokeThickness = 1.5;
                    glyph.Text = "✓";
                    break;
                case VirtVerifyState.NotDetected:
                    fill.Fill = TBrush("Danger");
                    fill.Stroke = TBrush("Danger");
                    fill.StrokeThickness = 1.5;
                    glyph.Text = "✕";
                    break;
                default:
                    fill.Fill = Brushes.Transparent;
                    fill.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "BorderInput");
                    fill.StrokeThickness = 1.5;
                    glyph.Text = "";
                    break;
            }
        }

        /// <summary>验证中：空心圆 + 透明度脉冲循环，等待结果落定。</summary>
        private void SetVerifying(Grid circle, Ellipse fill, TextBlock glyph)
        {
            fill.Fill = Brushes.Transparent;
            fill.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "BorderInput");
            fill.StrokeThickness = 1.5;
            glyph.Text = "";
            var pulse = new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(700))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
            circle.BeginAnimation(UIElement.OpacityProperty, pulse);
        }

        private void StopPulse(Grid circle)
        {
            circle.BeginAnimation(UIElement.OpacityProperty, null);
            circle.Opacity = 1;
        }

        /// <summary>结果落定时的弹入动画：从 0.4 缩放回弹到 1（轻微过冲）。</summary>
        private void PopIn(ScaleTransform scale)
        {
            scale.ScaleX = 0.4;
            scale.ScaleY = 0.4;
            var sx = new DoubleAnimation(0.4, 1, TimeSpan.FromMilliseconds(300))
            { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 } };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, sx.Clone());
        }

        /// <summary>验证按钮：保存当前值 → 前置检查 → 全部置「验证中」→ 后台扫描日志 → 错落（每 150ms）刷新指示器。</summary>
        private async void BtnVirtVerify_Click(object sender, RoutedEventArgs e)
        {
            // 先保存当前编辑值，保证对比的是最新配置
            SaveVirtualDevice(discardContent: false);

            var vd = _p.VirtualDevice;
            if (vd is not { Enabled: true } || vd.IsAllEmpty)
            {
                ResetVerifyStates();
                QuietMessageBox.Show(Loc.T("L_Prog_VerifyEmpty"), Loc.T("L_Common_Warning"),
                    MessageBoxButton.OK, MessageKind.Warning);
                return;
            }
            if (!_p.HookshotLogEnabled)
            {
                ResetVerifyStates();
                QuietMessageBox.Show(Loc.T("L_Prog_VerifyNeedLog"), Loc.T("L_Common_Warning"),
                    MessageBoxButton.OK, MessageKind.Warning);
                return;
            }
            if (!Directory.Exists(Path.Combine(AppPaths.RuntimeRoot, _p.Id)))
            {
                ResetVerifyStates();
                QuietMessageBox.Show(Loc.T("L_Prog_VerifyNeedManaged"), Loc.T("L_Common_Warning"),
                    MessageBoxButton.OK, MessageKind.Warning);
                return;
            }

            // 先全部置为「验证中」脉冲态
            SetVerifying(CircleMachineGuid, FillMachineGuid, GlyphMachineGuid);
            SetVerifying(CircleComputerName, FillComputerName, GlyphComputerName);
            SetVerifying(CircleMac, FillMac, GlyphMac);
            SetVerifying(CircleDiskSerial, FillDiskSerial, GlyphDiskSerial);
            SetVerifying(CircleDomain, FillDomain, GlyphDomain);
            TxtVirtVerifySummary.Visibility = Visibility.Collapsed;

            var result = await Task.Run(() => VirtualDeviceVerifier.Verify(_p));
            await ApplyVerifyResultStaggered(result);
        }

        /// <summary>按 150ms 错落把结果逐个落到 4 个状态圆并播放弹入动画，最后重刷汇总。</summary>
        private async Task ApplyVerifyResultStaggered(VirtVerifyResult result)
        {
            _lastVerifyResult = result;
            var rows = new (Grid c, Ellipse f, TextBlock g, ScaleTransform s, VirtVerifyState st)[]
            {
                (CircleMachineGuid, FillMachineGuid, GlyphMachineGuid, ScaleMachineGuid, result.MachineGuid),
                (CircleComputerName, FillComputerName, GlyphComputerName, ScaleComputerName, result.ComputerName),
                (CircleMac, FillMac, GlyphMac, ScaleMac, result.MacAddress),
                (CircleDiskSerial, FillDiskSerial, GlyphDiskSerial, ScaleDiskSerial, result.DiskSerial),
                (CircleDomain, FillDomain, GlyphDomain, ScaleDomain, result.Domain),
            };
            for (int i = 0; i < rows.Length; i++)
            {
                var r = rows[i];
                SetCircleState(r.c, r.f, r.g, r.s, r.st);
                if (r.st == VirtVerifyState.Passed || r.st == VirtVerifyState.NotDetected)
                    PopIn(r.s);
                if (i < rows.Length - 1) await Task.Delay(150);
            }
            RefreshVerifySummary();

            // 把快照写入 ProgramEntry.VirtualDevice 并持久化 config.json
            var vd = _p.VirtualDevice ?? new VirtualDeviceSettings();
            vd.VerifySnapshot = SerializeVerifySnapshot(result);
            _p.VirtualDevice = vd;
            ConfigManager.Save(_cfg);
        }

        /// <summary>按当前语言重刷验证汇总文案（状态图标不随语言变化）；无结果时折叠以消除垂直留白。</summary>
        private void RefreshVerifySummary()
        {
            var r = _lastVerifyResult;
            if (r == null) { TxtVirtVerifySummary.Visibility = Visibility.Collapsed; return; }

            if (r.LogFilesScanned == 0)
            {
                TxtVirtVerifySummary.Text = Loc.T("L_Prog_VerifyNoLogs");
                TxtVirtVerifySummary.Visibility = Visibility.Visible;
                return;
            }

            int configured = 0, passed = 0;
            foreach (var s in new[] { r.MachineGuid, r.ComputerName, r.MacAddress, r.DiskSerial, r.Domain })
            {
                if (s != VirtVerifyState.Unconfigured) configured++;
                if (s == VirtVerifyState.Passed) passed++;
            }
            TxtVirtVerifySummary.Text = Loc.T("L_Prog_VerifySummary", passed, configured, r.LogFilesScanned);
            TxtVirtVerifySummary.Visibility = Visibility.Visible;
        }

        // ---------------- 添加 / 移除 / 启动 / 删除 ----------------

        private void BtnApply_Click(object sender, RoutedEventArgs e)
        {
            var rules = _p.OverrideRules;
            // 排除规则没有目标目录，不参与“规则为空”的判断
            bool empty = rules.Count == 0 ||
                         rules.Any(r => !r.Exclude &&
                                        (string.IsNullOrWhiteSpace(r.OriginDirectory) ||
                                         string.IsNullOrWhiteSpace(r.TargetDirectory)));
            if (empty && QuietMessageBox.Show(
                    Loc.T("L_Main_RulesEmptyMsg"),
                    Loc.T("L_Main_RulesEmptyTitle"), MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;
            try
            {
                _service.ApplyInstruction(_p, allowEmptyRules: true);
                ConfigManager.Save(_cfg);
                _dirty = false;
                RefreshManagedState();
                QuietMessageBox.Show(Loc.T("L_Prog_AddedMsg"), Loc.T("L_Prog_Done"),
                    MessageBoxButton.OK, MessageKind.Success);
            }
            catch (PwException ex) { HandleError(ex); }
            catch (Exception ex) { HandleGeneric(ex); }
        }

        private void BtnUpdate_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 使用最新数据（规则等）重新生成工作区并重写快捷方式
                _service.ApplyInstruction(_p, allowEmptyRules: true);
                ConfigManager.Save(_cfg);
                _dirty = false;
                RefreshManagedState();
                QuietMessageBox.Show(Loc.T("L_Prog_UpdatedMsg"), Loc.T("L_Prog_Done"),
                    MessageBoxButton.OK, MessageKind.Success);
            }
            catch (PwException ex) { HandleError(ex); }
            catch (Exception ex) { HandleGeneric(ex); }
        }

        private void BtnRemove_Click(object sender, RoutedEventArgs e)
        {
            if (QuietMessageBox.Show(Loc.T("L_Prog_RemoveConfirm"),
                    Loc.T("L_Prog_Confirm"), MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            var target = _p;
            try
            {
                _service.RemoveInstruction(target);
                ConfigManager.Save(_cfg);
                _dirty = false;
                RefreshManagedState();
                // 撤销：按缓存的配置与规则重新生成工作区与快捷方式
                ShowInstructionUndo(() =>
                {
                    _service.ApplyInstruction(target, allowEmptyRules: true);
                    ConfigManager.Save(_cfg);
                    _dirty = false;
                    RefreshManagedState();
                });
            }
            catch (PwException ex) { HandleError(ex); }
            catch (Exception ex) { HandleGeneric(ex); }
        }

        /// <summary>移除指令后：就地显示「3s 撤销」按钮，倒计时结束收起并恢复「添加指令」。</summary>
        private void ShowInstructionUndo(Action undo)
        {
            _pendingInstructionUndo = undo;
            _instructionUndoLeft = 3;
            UpdateInstructionUndoButton();
            BtnUndoInline.Visibility = Visibility.Visible;
            BtnApply.Visibility = Visibility.Collapsed;
            if (_instructionUndoTimer != null) _instructionUndoTimer.Stop();
            _instructionUndoTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _instructionUndoTimer.Tick += (_, _) =>
            {
                _instructionUndoLeft--;
                if (_instructionUndoLeft <= 0) HideInstructionUndo();
                else UpdateInstructionUndoButton();
            };
            _instructionUndoTimer.Start();
        }

        private void UpdateInstructionUndoButton()
            => BtnUndoInline.Content = Loc.T("L_Undo_SecondsLeft", _instructionUndoLeft);

        /// <summary>收起撤销按钮；按钮排版恢复正常（「添加指令」按当前受管状态显示）。</summary>
        private void HideInstructionUndo()
        {
            if (_instructionUndoTimer != null)
            {
                _instructionUndoTimer.Stop();
                _instructionUndoTimer = null;
            }
            _pendingInstructionUndo = null;
            if (BtnUndoInline == null) return;
            BtnUndoInline.Visibility = Visibility.Collapsed;
            if (IsLoaded) RefreshManagedState();
        }

        private void BtnUndoInline_Click(object sender, RoutedEventArgs e)
        {
            var undo = _pendingInstructionUndo;
            HideInstructionUndo();
            if (undo == null) return;
            try { undo(); }
            catch (PwException ex) { HandleError(ex); }
            catch (Exception ex) { HandleGeneric(ex); }
        }

        private void BtnLaunch_Click(object sender, RoutedEventArgs e)
        {
            if (ProgramService.IsTargetRunning(_p) &&
                QuietMessageBox.Show(Loc.T("L_Prog_RunningMsg"),
                    Loc.T("L_Prog_RunningTitle"), MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;
            try { _service.Launch(_p); }
            catch (PwException ex) { HandleError(ex); }
            catch (Exception ex) { HandleGeneric(ex); }
        }

        /// <summary>
        /// 删除记录（I3）：确认框带一个可选项「同时删除沙箱数据」，默认不勾选。
        /// 勾选时先删除记录，再清理本程序普通规则的目标目录内容（排除规则不参与）。
        /// </summary>
        private async void BtnDelete_Click(object sender, RoutedEventArgs e)
        {
            var choice = QuietMessageBox.ShowWithOption(this,
                Loc.T("L_Prog_DeleteConfirm"), Loc.T("L_Prog_DeleteTitle"),
                Loc.T("L_Prog_DeleteDataOption"), MessageBoxButton.OKCancel, MessageKind.Warning,
                MessageBoxResult.Cancel);
            if (choice.Result != MessageBoxResult.OK) return;
            try
            {
                bool wasManaged = IsCurrentlyManaged();
                int index = _cfg.Programs.IndexOf(_p);
                _service.DeleteEntry(_p);
                ConfigManager.Save(_cfg);
                // DeleteEntry 会把受管快捷方式恢复为无前缀文件并更新 _p.OriginalShortcut，
                // 所以删除后再克隆一次记录：撤销时才能写回正确的快捷方式路径。
                DeletedInfo = new DeletedProgram
                {
                    Entry = CloneEntry(_p),
                    Index = index < 0 ? 0 : index,
                    WasManaged = wasManaged
                };
                // 记录已删除：勾选时继续清理沙箱数据；清理失败只提示，不回滚已删除的记录
                if (choice.Checked) await DeleteSandboxDataAsync();
                Close();
            }
            catch (PwException ex) { HandleError(ex); }
            catch (Exception ex) { HandleGeneric(ex); }
        }

        /// <summary>
        /// 删除记录后清理沙箱数据：只清理本程序普通规则的目标目录内容（排除规则不参与），
        /// 仍被其他记录或全局规则引用的目录跳过，避免误删其他程序的数据。
        /// </summary>
        private async Task DeleteSandboxDataAsync()
        {
            // 记录此时已从配置中移除：剩余引用只可能来自其他记录或全局规则
            var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in _cfg.GlobalRules)
            {
                if (g.Exclude || string.IsNullOrWhiteSpace(g.TargetDirectory)) continue;
                shared.Add(g.TargetDirectory.Trim().TrimEnd('\\'));
            }
            foreach (var other in _cfg.Programs)
            {
                foreach (string dir in DataVolume.TargetDirs(other)) shared.Add(dir);
            }

            var dirs = DataVolume.TargetDirs(_p).Where(d => !shared.Contains(d)).ToList();
            if (dirs.Count == 0) return;

            var errors = new List<string>();
            Cursor = Cursors.Wait;
            BtnDelete.IsEnabled = false;
            try
            {
                await Task.Run(() =>
                {
                    foreach (string dir in dirs)
                    {
                        try
                        {
                            DataVolume.Clear(dir);
                            Log.Info($"删除记录时已清理沙箱数据：{dir}");
                        }
                        catch (Exception ex)
                        {
                            Log.Warn($"删除记录时清理沙箱数据失败：{dir}：{ex.Message}");
                            errors.Add($"{dir}：{ex.Message}");
                        }
                    }
                });
            }
            finally
            {
                Cursor = Cursors.Arrow;
                BtnDelete.IsEnabled = true;
            }

            if (errors.Count == 0)
            {
                QuietMessageBox.Show(this, Loc.T("L_Prog_DeleteDataDone"), Loc.T("L_Prog_DeleteTitle"),
                    MessageBoxButton.OK, MessageKind.Success);
            }
            else
            {
                QuietMessageBox.Show(this,
                    Loc.T("L_Prog_DeleteDataFailed", errors.Count, string.Join(Environment.NewLine, errors)),
                    Loc.T("L_Prog_DeleteTitle"), MessageBoxButton.OK, MessageKind.Warning);
            }
        }

        /// <summary>深拷贝程序记录（撤销「删除记录」用，避免后续操作继续改动同一实例）。</summary>
        private static ProgramEntry CloneEntry(ProgramEntry p) =>
            System.Text.Json.JsonSerializer.Deserialize<ProgramEntry>(
                System.Text.Json.JsonSerializer.Serialize(p, JsonOpts.Default), JsonOpts.Default);

        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

        /// <summary>拷贝当前记录为新记录（显示名/目标路径自动编号），详情页数据切换到新记录（拷贝功能文档第 5/6 节）。</summary>
        private void BtnCopy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var copy = _service.CopyProgram(_p);
                ConfigManager.Save(_cfg);
                LoadEntry(copy); // 当前详情页立即切换为拷贝出的新记录；主列表在窗口关闭后由既有 RefreshRows 刷新
                // 拷贝记录的数据根与源记录不同，体积必须按新记录重算，否则卡片继续显示源程序的占用
                _dataSizeBytes = -1;
                _ = RefreshDataSizeAsync();
            }
            catch (PwException ex) { HandleError(ex); }
            catch (Exception ex) { HandleGeneric(ex); }
        }

        private void ShowError(string message) =>
            QuietMessageBox.Show(message, Loc.T("L_Main_OpFailed"), MessageBoxButton.OK, MessageKind.Error);

        /// <summary>业务异常：无权限时引导管理员重启，其余正常报错。</summary>
        private void HandleError(PwException ex)
        {
            if (ex.Code == PwCode.NoPermission && App.AskRestartElevated()) return;
            ShowError(ex.UserMessage);
        }

        /// <summary>非预期异常：记录日志并友好提示，杜绝闪退。</summary>
        private void HandleGeneric(Exception ex)
        {
            _service.Log.Error("详情页操作未处理异常：" + ex);
            ShowError(Loc.T("L_Main_OpFailedDetail", ex.Message));
        }
    }
}
