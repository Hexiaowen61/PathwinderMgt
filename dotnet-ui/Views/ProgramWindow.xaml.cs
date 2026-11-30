using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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

        /// <summary>移除指令后的撤销回调与倒计时（按钮就地显示「3s 撤销」）。</summary>
        private Action _pendingInstructionUndo;
        private System.Windows.Threading.DispatcherTimer _instructionUndoTimer;
        private int _instructionUndoLeft;

        public ProgramWindow(AppConfig cfg, ProgramEntry p, ProgramService service)
        {
            InitializeComponent();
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

            LoadEntry(p);
        }

        private void OnLanguageChanged()
        {
            if (_p != null) RefreshManagedState();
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

        private async void ProgramWindow_Loaded(object sender, RoutedEventArgs e) => await RefreshDataSizeAsync();

        /// <summary>后台统计本程序普通规则目标目录的合计体积（排除规则不参与）。</summary>
        private async Task RefreshDataSizeAsync()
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
                ruleName => ConfigManager.ComputeDefaultTargetDir(_p.DisplayName, _p.Id, ruleName),
                () => ConfigManager.ProgramDataDir(_p.DisplayName, _p.Id));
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

        private void CmbArch_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading || CmbArch.SelectedItem is not string arch) return;
            if (arch == PeDetector.Arm64) return; // 只是展示项，不允许主动选成 arm64
            try
            {
                _service.ChangeArchitecture(_p, arch);
                ConfigManager.Save(_cfg);
                _dirty = false;
                TxtArchWarn.Visibility = Visibility.Collapsed;
                if (CmbArch.Items.Contains(PeDetector.Arm64)) CmbArch.Items.Remove(PeDetector.Arm64);
                RefreshManagedState();
            }
            catch (PwException ex) { HandleError(ex); }
            catch (Exception ex) { HandleGeneric(ex); }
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

        /// <summary>标记为"不管理"：主列表仅保留详情按钮，批量操作自动跳过。已受管时提示已有指令保持不变。</summary>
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
