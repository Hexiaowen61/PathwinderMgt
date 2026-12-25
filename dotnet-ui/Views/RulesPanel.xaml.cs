using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PathwinderMgt.Models;
using PathwinderMgt.Services;

namespace PathwinderMgt.Views
{
    public class RuleVM
    {
        public Rule Source { get; }
        public string Name => Source.BuiltIn ? Source.Name + Loc.T("L_Rules_BuiltInSuffix") : Source.Name;
        public bool Enabled => Source.Enabled;
        public string OriginDirectory => Source.OriginDirectory;

        /// <summary>排除规则没有目标路径，列表里显示「（不重定向）」。</summary>
        public string TargetDirectory => Source.Exclude ? Loc.T("L_Rules_NotRedirected") : Source.TargetDirectory;

        public RuleVM(Rule r) => Source = r;
    }

    /// <summary>被删除的规则与其位置；Index = -1 表示未落盘的草稿。</summary>
    public sealed class DeletedRule
    {
        public Rule Rule { get; init; }
        /// <summary>在规则集合中的位置（草稿为 -1，不写回集合）。</summary>
        public int Index { get; init; }
        /// <summary>在列表中的显示位置（撤销时按此顺序放回）。</summary>
        public int RowIndex { get; init; }
    }

    /// <summary>规则编辑面板：直接编辑传入的规则集合（单程序的规则，无新建/删除入口）。</summary>
    public partial class RulesPanel : UserControl
    {
        private readonly List<Rule> _rules;
        public ObservableCollection<RuleVM> Rows { get; } = new();
        private RuleVM _current;

        // 规则级模式编辑：仅详情页「模式切换」为自定义时启用；否则置灰并跟随显示程序级模式
        private bool _customEnabled;
        private readonly Func<string> _getProgramMode;

        /// <summary>按规则名生成默认目标路径（数据根\程序名\规则名），由宿主提供。</summary>
        private readonly Func<string, string> _getAutoTarget;

        /// <summary>程序数据根（安装目录\data\程序名），目标路径前缀固定为它。</summary>
        private readonly Func<string> _getDataRoot;

        /// <summary>固定的目标路径前缀（不带末尾反斜杠）。</summary>
        private string DataRoot => (_getDataRoot?.Invoke() ?? "").TrimEnd('\\');

        // 自动填充状态：记录最近一次由原始路径生成的值，用户手工改过就不再覆盖
        private bool _loadingEdit;
        private bool _autoFilling;
        private string _autoName;
        private string _autoTargetValue;

        /// <summary>规则内容变化（保存）后触发，宿主负责落盘。</summary>
        public event EventHandler Changed;

        /// <summary>已删除一条规则（宿主据此显示撤销条）。</summary>
        public event Action<DeletedRule> RuleDeleted;

        /// <param name="customEnabled">是否处于“自定义”模式（允许逐规则编辑模式）。</param>
        /// <param name="getProgramMode">取程序级当前模式（跟随显示/物化新规则用）。</param>
        /// <param name="getAutoTarget">按规则名生成默认目标路径（程序数据根\规则名）。</param>
        /// <param name="getDataRoot">程序数据根（安装目录\data\程序名），目标路径前缀固定为它。</param>
        public RulesPanel(List<Rule> rules, bool customEnabled, Func<string> getProgramMode,
                          Func<string, string> getAutoTarget, Func<string> getDataRoot)
        {
            InitializeComponent();
            _rules = rules;
            _customEnabled = customEnabled;
            _getProgramMode = getProgramMode;
            _getAutoTarget = getAutoTarget;
            _getDataRoot = getDataRoot;
            SetTargetPrefix();
            CmbRuleMode.IsEnabled = customEnabled;
            CmbRuleMode.SelectedIndex = ModeToIndex(getProgramMode());
            // 模板默认「自定义」：保持原有的手工输入习惯，需要时再选模板自动填充
            CmbTemplate.SelectedIndex = 3;
            LvRules.ItemsSource = Rows;
            foreach (var r in _rules) Rows.Add(new RuleVM(r));
            if (Rows.Count > 0) LvRules.SelectedIndex = 0;

            // 语言切换后规则名里的「内置」等后缀需重新生成（RuleVM 未实现属性通知）
            Loc.LanguageChanged += OnLanguageChanged;
            Unloaded += (_, _) => Loc.LanguageChanged -= OnLanguageChanged;
        }

        private void OnLanguageChanged()
        {
            var selected = _current;
            var items = Rows.ToList();
            Rows.Clear();
            foreach (var vm in items) Rows.Add(vm);
            if (selected != null) LvRules.SelectedItem = selected;
            RefreshRulesColumns();
            ValidateEdit(); // 错误提示文案随语言重算
        }

        private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

        private static int ModeToIndex(string mode) => mode switch
        {
            ProgramEntry.RedirectModeSimple => 0,
            ProgramEntry.RedirectModeOverlay => 2,
            _ => 1 // SimplePro
        };

        private static string IndexToMode(int index) => index switch
        {
            0 => ProgramEntry.RedirectModeSimple,
            2 => ProgramEntry.RedirectModeOverlay,
            _ => ProgramEntry.RedirectModeSimplePro
        };

        /// <summary>主模式切换后由宿主调用：自定义→启用编辑并显示各规则值；非自定义→置灰并跟随显示主模式。</summary>
        public void SetCustomMode(bool enabled)
        {
            _customEnabled = enabled;
            CmbRuleMode.IsEnabled = enabled && ChkExclude.IsChecked != true;
            CmbRuleMode.SelectedIndex = ModeToIndex(
                enabled && _current != null
                    ? _current.Source.RedirectMode ?? _getProgramMode()
                    : _getProgramMode());
        }

        private void LvRules_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LvRules.SelectedItem is RuleVM vm) LoadEdit(vm);
        }

        private void LoadEdit(RuleVM vm)
        {
            _loadingEdit = true;
            _current = vm;
            TxtName.Text = vm.Source.Name;
            TxtOrigin.Text = vm.Source.OriginDirectory;
            ChkRuleEnabled.IsChecked = vm.Source.Enabled;
            ChkExclude.IsChecked = vm.Source.Exclude;
            TxtTarget.Text = SplitTarget(vm.Source.TargetDirectory);
            ApplyExcludeState();
            // 非自定义：跟随显示程序级模式；自定义：显示该规则独立值
            CmbRuleMode.SelectedIndex = ModeToIndex(
                _customEnabled ? vm.Source.RedirectMode ?? _getProgramMode()
                               : _getProgramMode());
            _loadingEdit = false;
            // 已有规则的内容视为用户值，输入原始路径时不再自动覆盖
            _autoName = null;
            _autoTargetValue = null;
            ValidateEdit();
        }

        /// <summary>排除规则：禁用目标路径与模式输入，并清空（忽略）目标路径。</summary>
        private void ApplyExcludeState()
        {
            bool exclude = ChkExclude.IsChecked == true;
            TxtTarget.IsEnabled = !exclude;
            CmbRuleMode.IsEnabled = _customEnabled && !exclude;
            if (exclude && TxtTarget.Text.Length > 0)
            {
                bool previous = _loadingEdit;
                _loadingEdit = true; // 程序清空不算用户输入
                TxtTarget.Text = "";
                _autoTargetValue = null;
                _loadingEdit = previous;
            }
        }

        /// <summary>
        /// 原始路径优先输入时自动补规则名与目标路径：规则名取路径最后一级，
        /// 目标路径 = 程序数据根\规则名。仅当对应字段为空或仍是上次自动生成的值时覆盖，
        /// 避免冲掉用户手工修改。排除规则不生成目标路径。
        /// </summary>
        private void ApplyAutoFillFromOrigin()
        {
            if (_autoFilling) return;
            string origin = TxtOrigin.Text.Trim();
            if (origin.Length == 0) return;

            string derivedName = ConfigManager.RuleNameFromOrigin(origin, null);
            if (string.IsNullOrEmpty(derivedName)) return;

            _autoFilling = true;
            try
            {
                string currentName = TxtName.Text.Trim();
                if (currentName.Length == 0 || currentName == _autoName)
                {
                    TxtName.Text = derivedName;
                    _autoName = derivedName;
                }

                if (ChkExclude.IsChecked == true) return; // 排除规则不需要目标路径

                string autoTarget = _getAutoTarget?.Invoke(derivedName);
                if (string.IsNullOrEmpty(autoTarget)) return;

                // 输入框里只放固定前缀后面的部分（子目录）
                string autoSuffix = SplitTarget(autoTarget);
                string currentTarget = TxtTarget.Text.Trim();
                if (currentTarget.Length == 0 || currentTarget == _autoTargetValue)
                {
                    TxtTarget.Text = autoSuffix;
                    _autoTargetValue = autoSuffix;
                }
            }
            finally
            {
                _autoFilling = false;
            }
        }

        private void Input_Changed(object sender, TextChangedEventArgs e)
        {
            if (_loadingEdit) return;
            ApplyAutoFillFromOrigin();
            ValidateEdit();
        }

        private void ChkExclude_Changed(object sender, RoutedEventArgs e)
        {
            ApplyExcludeState();
            if (_loadingEdit) return;
            ApplyAutoFillFromOrigin(); // 取消勾选时按规则名补回目标路径
            ValidateEdit();
        }

        /// <summary>
        /// 启用/停用切换本身不改变编辑字段；是否真正生效由「保存」写入 Rule.Enabled 决定。
        /// 这里只重新校验一次，确保按钮状态与当前勾选一致。
        /// </summary>
        private void ChkRuleEnabled_Changed(object sender, RoutedEventArgs e)
        {
            if (_loadingEdit) return;
            ValidateEdit();
        }

        // ---------------- 即时校验（U5）----------------

        /// <summary>显示固定的目标路径前缀；过长时只显示尾部（…\data\程序ID\），完整路径放提示里。</summary>
        private void SetTargetPrefix()
        {
            string root = DataRoot;
            string full = root + "\\";
            string display = full;
            if (display.Length > 42)
            {
                string name = System.IO.Path.GetFileName(root);
                display = "…\\data\\" + name + "\\";
            }
            TxtTargetPrefix.Text = display;
            TxtTargetPrefix.ToolTip = full;
        }

        /// <summary>目标路径 = 固定前缀（安装目录\data\程序名） + 用户输入的子目录。</summary>
        private string ComposeTarget(string suffix)
        {
            string s = (suffix ?? "").Trim().Trim('\\', '/');
            string root = DataRoot;
            if (s.Length == 0) return root;
            return string.IsNullOrEmpty(root) ? s : root + "\\" + s;
        }

        /// <summary>把完整目标路径还原成输入框里的子目录部分（旧值不在固定前缀下时原样返回，交由校验报错）。</summary>
        private string SplitTarget(string fullPath)
        {
            string v = (fullPath ?? "").Trim().TrimEnd('\\', '/');
            string root = DataRoot;
            if (v.Length == 0) return "";
            if (string.IsNullOrEmpty(root)) return v;
            if (string.Equals(v, root, StringComparison.OrdinalIgnoreCase)) return "";
            if (v.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return v.Substring(root.Length + 1);
            return v;
        }

        /// <summary>目标子目录的格式校验：不能为空、不能是绝对路径、不能含 .. 或盘符。</summary>
        private string ValidateTargetSuffix(string suffix)
        {
            string s = (suffix ?? "").Trim().Trim('\\', '/');
            if (s.Length == 0) return Loc.T("L_Rules_ErrTargetNeedSub");
            if (s.Contains(':') || s.StartsWith("\\") || s.StartsWith("/") ||
                s.Split('\\', '/').Any(part => part == ".."))
                return Loc.T("L_Rules_ErrTargetRelative");
            return null;
        }

        /// <summary>当前编辑内容对应的规则（仅用于即时校验）。</summary>
        private Rule BuildDraft() => new()
        {
            Name = TxtName.Text.Trim(),
            OriginDirectory = TxtOrigin.Text.Trim(),
            TargetDirectory = ChkExclude.IsChecked == true ? "" : ComposeTarget(TxtTarget.Text),
            Exclude = ChkExclude.IsChecked == true
        };

        /// <summary>同一规则集内的其它规则（不含当前编辑项，含列表中的草稿）。</summary>
        private IEnumerable<Rule> OtherRules() =>
            Rows.Where(v => _current == null || v.Source != _current.Source).Select(v => v.Source);

        /// <summary>
        /// 输入变化时实时校验：源目录为空/不存在、目标目录为空、与其它规则重复或嵌套、
        /// 规则名重复、排除规则与普通规则 origin 重复。有错误时禁用「保存」。
        /// </summary>
        private void ValidateEdit()
        {
            if (_loadingEdit) return;

            // 未选中规则且三个输入框都为空：不判错，保留「请先选中一条规则」的提示路径
            bool blank = TxtName.Text.Trim().Length == 0 &&
                         TxtOrigin.Text.Trim().Length == 0 && TxtTarget.Text.Trim().Length == 0;
            if (blank && _current == null)
            {
                SetHint(TxtNameError, null);
                SetHint(TxtOriginError, null);
                SetHint(TxtTargetError, null);
                SetHint(TxtBlocked, null);
                BtnSave.IsEnabled = true;
                UpdateClearOriginButton();
                return;
            }

            var errors = RuleValidator.ValidateFields(BuildDraft(), OtherRules());
            // 目标路径只能填固定前缀下的子目录（不能是绝对路径、不能越级）
            string targetError = errors.Target;
            if (targetError == null && ChkExclude.IsChecked != true)
                targetError = ValidateTargetSuffix(TxtTarget.Text);
            SetHint(TxtNameError, errors.Name);
            SetHint(TxtOriginError, errors.Origin);
            SetHint(TxtOriginWarn, errors.OriginWarning);
            SetHint(TxtTargetError, targetError);
            // 能识别出"应该填的子目录"时，提供一键规范化按钮（旧规则存的是完整路径时最常见）
            bool canFix = targetError != null && ChkExclude.IsChecked != true &&
                          SuggestSuffix(TxtTarget.Text) != null;
            BtnFixTarget.Visibility = canFix ? Visibility.Visible : Visibility.Collapsed;
            bool hasError = errors.HasError || targetError != null;
            SetHint(TxtBlocked, hasError ? Loc.T("L_Rules_SaveBlocked") : null);
            BtnSave.IsEnabled = !hasError;
            UpdateClearOriginButton();
        }

        /// <summary>全部规则（当前编辑项用草稿替换），用于「清空源目录」的结构守卫。</summary>
        /// <summary>全部规则（当前编辑项用传入的草稿实例替换），用于「删除源目录」的结构守卫。</summary>
        private List<Rule> AllRules(Rule current)
        {
            var list = Rows.Select(v => v.Source).Where(r => r != null).ToList();
            int index = _current == null ? -1 : Rows.IndexOf(_current);
            if (index >= 0) list[index] = current;
            else list.Add(current);
            return list;
        }

        /// <summary>
        /// 刷新「删除源目录」图标按钮：源目录存在且非排除规则时显示。
        /// 按钮保持可点——被守卫拒绝时由点击提示具体原因，避免出现「灰着又不知道为什么」的死按钮。
        /// </summary>
        private void UpdateClearOriginButton()
        {
            if (BtnClearOrigin == null) return;
            var draft = BuildDraft();
            string origin = draft.OriginDirectory?.Trim().TrimEnd('\\');
            bool visible = !string.IsNullOrEmpty(origin) && !draft.Exclude && Directory.Exists(origin);
            BtnClearOrigin.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible) return;

            string reason = OriginCleaner.BlockReason(draft, AllRules(draft));
            BtnClearOrigin.ToolTip = reason ?? Loc.T("L_Rules_ClearOriginTip");
        }

        /// <summary>确认框正文：路径、文件数、体积，以及只存在于源目录（目标目录没有）的条目清单。</summary>
        private static string BuildDeleteConfirmText(SourceSnapshot snapshot, string origin, string targetDirectory)
        {
            string count = snapshot.Truncated ? snapshot.FileCount + "+" : snapshot.FileCount.ToString();
            string text = Loc.T("L_Rules_ClearOriginConfirm", origin, count, FormatBytes(snapshot.Bytes));

            var extra = OriginCleaner.MissingInTarget(snapshot, targetDirectory);
            if (extra.Count == 0) return text;

            const int maxShown = 10;
            string detail = string.Join("\n", extra.Take(maxShown));
            if (extra.Count > maxShown) detail += "\n…";
            return text + "\n\n" + Loc.T("L_Rules_ClearOriginExtra", extra.Count, detail);
        }

        /// <summary>
        /// 删除源目录：先过结构守卫，再弹确认框（框内完成后台统计），确认后把文件夹整体移入回收站。
        /// 删除后规则按「源目录不存在」正常工作（引擎支持该状态，访问仍重定向到目标目录）。
        /// </summary>
        private void BtnClearOrigin_Click(object sender, RoutedEventArgs e)
        {
            var draft = BuildDraft();
            string origin = draft.OriginDirectory?.Trim().TrimEnd('\\');
            if (string.IsNullOrEmpty(origin)) return;

            string blocked = OriginCleaner.BlockReason(draft, AllRules(draft));
            if (blocked != null)
            {
                Log.Warn($"拒绝删除源目录 {origin}：{blocked}");
                QuietMessageBox.Show(blocked, Loc.T("L_Rules_ClearOrigin"),
                    MessageBoxButton.OK, MessageKind.Warning);
                return;
            }

            // 先弹确认框，把统计放进框内完成：避免「遮罩说正在移入回收站 → 紧接着又问要不要删」的顺序矛盾。
            // 统计期间只禁用主按钮，「否」始终可用；关闭对话框即取消统计（大目录不必等它跑完）；
            // 统计再快也会把「准备中」保持满 0.5 秒，结果不会一闪而过。
            var dialog = new MessageDialog(Loc.T("L_Rules_ClearOrigin"), Loc.T("L_Rules_ClearOriginMeasuring"),
                MessageBoxButton.YesNo, MessageKind.Danger, MessageBoxResult.No);
            // 指定 Owner 后 CenterOwner 才生效：否则弹窗按屏幕居中，和程序窗口错位
            dialog.Owner = Window.GetWindow(this);
            dialog.SetPrimaryEnabled(false);

            SourceSnapshot snapshot = null;
            _ = dialog.FillMessageAsync(async token =>
            {
                snapshot = await Task.Run(() => OriginCleaner.Measure(origin, token), token);
                return BuildDeleteConfirmText(snapshot, origin, draft.TargetDirectory);
            }, ex =>
            {
                Log.Error($"统计源目录大小失败：{origin}：{ex.Message}");
                return Loc.T("L_Err_Unknown") + "：" + ex.Message;
            });

            // 点「是」时不关弹窗，而是就地转成执行中的提示（同尺寸、同为居中，不再另起遮罩）；
            // 执行期间连「否」和右上角关闭都不可用，避免半途中断留下不一致的状态。
            DeleteResult deleteResult = null;
            Exception deleteError = null;
            bool deleting = false;
            bool closeWhenDone = false;
            dialog.Closing += (_, args) =>
            {
                if (closeWhenDone) return;   // 执行完成，由下方代码负责关闭
                if (deleting) { args.Cancel = true; return; }
                if (dialog.Result != MessageBoxResult.Yes || snapshot == null) return;

                args.Cancel = true;
                deleting = true;
                dialog.SetMessage(Loc.T("L_Rules_ClearOriginBusy"));
                dialog.SetActionsEnabled(false);
                _ = DeleteInDialogAsync();
            };

            async Task DeleteInDialogAsync()
            {
                try
                {
                    deleteResult = await Task.Run(() => OriginCleaner.DeleteOrigin(origin));
                }
                catch (Exception ex)
                {
                    deleteError = ex;
                }
                closeWhenDone = true;
                dialog.Close();
            }

            dialog.ShowDialog();
            if (deleteError != null)
            {
                Log.Error($"删除源目录失败：{origin}：{deleteError.Message}");
                QuietMessageBox.Show(Loc.T("L_Err_Unknown") + "：" + deleteError.Message,
                    Loc.T("L_Rules_ClearOrigin"), MessageBoxButton.OK, MessageKind.Error);
                return;
            }
            if (deleteResult == null) return; // 未确认删除
            string size = FormatBytes(snapshot?.Bytes ?? 0);

            DeleteResult result = deleteResult;
            Log.Info($"删除源目录（回收站）：{origin} → 已移入回收站={result.Recycled}，错误={result.Error ?? "无"}");
            if (result.Recycled)
            {
                QuietMessageBox.Show(Loc.T("L_Rules_ClearOriginDone", size),
                    Loc.T("L_Rules_ClearOrigin"), MessageBoxButton.OK, MessageKind.Success);
            }
            else
            {
                QuietMessageBox.Show(result.Error ?? Loc.T("L_Err_Unknown"),
                    Loc.T("L_Rules_ClearOrigin"), MessageBoxButton.OK, MessageKind.Error);
            }
            ValidateEdit();
        }

        /// <summary>体积文案：按 KB/MB/GB 自适应，保留两位小数。</summary>
        private static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return unit == 0 ? bytes + " B" : value.ToString("0.##") + " " + units[unit];
        }

        /// <summary>
        /// 把误填的完整路径换成固定前缀下的子目录：优先取 "\data\<程序名>\" 之后的部分，
        /// 退化时取最后一级目录名。识别不出（已正确 / 无法判断）返回 null。
        /// </summary>
        private string SuggestSuffix(string current)
        {
            string v = (current ?? "").Trim().TrimEnd('\\', '/');
            string root = DataRoot;
            if (v.Length == 0 || string.IsNullOrEmpty(root)) return null;
            if (string.Equals(v, root, StringComparison.OrdinalIgnoreCase)) return null;
            if (v.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return null; // 已经是子目录

            const string marker = "\\data\\";
            int i = v.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (i >= 0)
            {
                string tail = v.Substring(i + marker.Length);
                int sep = tail.IndexOf('\\');
                if (sep > 0 && sep < tail.Length - 1) return tail.Substring(sep + 1);
            }
            // 带盘符的绝对路径：退化为最后一级目录名
            if (v.Length >= 2 && v[1] == ':') return System.IO.Path.GetFileName(v);
            return null;
        }

        private void BtnFixTarget_Click(object sender, RoutedEventArgs e)
        {
            string suffix = SuggestSuffix(TxtTarget.Text);
            if (string.IsNullOrEmpty(suffix)) return;
            TxtTarget.Text = suffix; // 触发 Input_Changed → 重新校验
            TxtTarget.CaretIndex = suffix.Length;
            TxtTarget.Focus();
        }

        /// <summary>设置输入框下方的红字提示（空文案折叠）。</summary>
        private static void SetHint(TextBlock block, string text)
        {
            if (block == null) return;
            block.Text = text ?? "";
            block.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        // ---------------- 新建 / 删除 / 保存 ----------------

        /// <summary>模板下拉对应的源目录（0=C:\Users，1=%APPDATA%，2=%LOCALAPPDATA%；自定义返回 null）。</summary>
        private static string TemplateOrigin(int index)
        {
            switch (index)
            {
                case 0:
                    return ConfigManager.DefaultOriginDirectory(); // 用户主目录的上一级，通常即 C:\Users
                case 1:
                    return ExistsOrNull(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
                case 2:
                    return ExistsOrNull(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                default:
                    return null;
            }
        }

        private static string ExistsOrNull(string path) =>
            !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) ? path : null;

        /// <summary>按模板生成规则草案：源目录 → 规则名（路径最后一级）→ 默认目标路径。</summary>
        private Rule TemplateDraft(string origin)
        {
            string name = ConfigManager.RuleNameFromOrigin(origin, Loc.T("L_Rules_NewRule"));
            return new Rule
            {
                OriginDirectory = origin,
                Name = name,
                TargetDirectory = _getAutoTarget?.Invoke(name) ?? ""
            };
        }

        /// <summary>当前是否在编辑未保存的草稿（未选中规则或选中的是草稿）。</summary>
        private bool IsEditingDraft => _current == null || !_rules.Contains(_current.Source);

        /// <summary>
        /// 切换模板：只在草稿状态下直接填充输入框（已保存的规则不被模板覆盖）。
        /// 模板只填值，不保存、不落盘。
        /// </summary>
        private void CmbTemplate_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingEdit || !IsEditingDraft) return;
            string origin = TemplateOrigin(CmbTemplate.SelectedIndex);
            if (string.IsNullOrEmpty(origin)) return;

            var draft = TemplateDraft(origin);
            _loadingEdit = true;
            TxtOrigin.Text = draft.OriginDirectory;
            TxtName.Text = draft.Name;
            string draftSuffix = ChkExclude.IsChecked == true ? "" : SplitTarget(draft.TargetDirectory);
            TxtTarget.Text = draftSuffix;
            _loadingEdit = false;
            _autoName = draft.Name;
            _autoTargetValue = draftSuffix;
            ValidateEdit();
        }

        private void BtnAdd_Click(object sender, RoutedEventArgs e)
        {
            // 新建只是草稿：不加入 _rules、不触发 Changed，因此不会落盘，也不会同步到工作区 ini。
            // 点「保存」才正式写入；未保存就关闭窗口时草稿随面板一起丢弃。
            // 模板只是把源目录/规则名/目标路径填进输入框，不直接保存。
            string templateOrigin = TemplateOrigin(CmbTemplate.SelectedIndex);
            Rule r = !string.IsNullOrEmpty(templateOrigin) ? TemplateDraft(templateOrigin) : new Rule();
            if (string.IsNullOrEmpty(templateOrigin))
            {
                int n = Rows.Count + 1;
                string name = Loc.T("L_Rules_NewRule") + n;
                while (Rows.Any(v => v.Source.Name == name)) name = Loc.T("L_Rules_NewRule") + (++n);
                r.Name = name;
            }

            // 模板规则名可能与已有规则重名：补编号，避免一新建就提示重复
            if (Rows.Any(v => v.Source.Name == r.Name))
            {
                int k = Rows.Count + 1;
                while (Rows.Any(v => v.Source.Name == r.Name + k)) k++;
                r.Name += k;
            }

            // 自定义状态下新规则物化为程序级当前值；非自定义保持 null（跟随程序级）
            if (_customEnabled) r.RedirectMode = _getProgramMode();
            var vm = new RuleVM(r);
            Rows.Add(vm);
            LvRules.SelectedItem = vm;
            // 草稿的占位名/模板目标视为自动值：随后输入原始路径时会被替换
            _autoName = r.Name;
            _autoTargetValue = r.TargetDirectory;
            TxtName.Focus();
            ValidateEdit();
            RefreshRulesColumns();
        }

        private void BtnDel_Click(object sender, RoutedEventArgs e) => RemoveCurrent();

        /// <summary>
        /// 详情页 Delete 快捷键入口：先按面板既有规则校验（无选中/内置不可删），确认后再删除。
        /// 返回被删除的规则与位置（供宿主显示撤销条）；未删除时返回 null。
        /// </summary>
        public DeletedRule ConfirmAndDeleteSelected()
        {
            if (_current == null)
            {
                QuietMessageBox.Show(Loc.T("L_Rules_PickFirst"), Loc.T("L_Rules_Delete"),
                    MessageBoxButton.OK, MessageKind.Info);
                return null;
            }
            if (_current.Source.BuiltIn)
            {
                QuietMessageBox.Show(Loc.T("L_Rules_BuiltInNoDelete"), Loc.T("L_Rules_Delete"),
                    MessageBoxButton.OK, MessageKind.Warning);
                return null;
            }
            if (QuietMessageBox.Show(Loc.T("L_Rules_DeleteConfirm"), Loc.T("L_Rules_Delete"),
                    MessageBoxButton.YesNo, MessageKind.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return null;
            return RemoveCurrent();
        }

        /// <summary>删除当前选中规则（草稿只从列表移除，不落盘）；返回被删除的规则与位置。</summary>
        public DeletedRule RemoveCurrent()
        {
            if (_current == null)
            {
                QuietMessageBox.Show(Loc.T("L_Rules_PickFirst"), Loc.T("L_Rules_Delete"),
                    MessageBoxButton.OK, MessageKind.Info);
                return null;
            }
            if (_current.Source.BuiltIn)
            {
                QuietMessageBox.Show(Loc.T("L_Rules_BuiltInNoDelete"), Loc.T("L_Rules_Delete"),
                    MessageBoxButton.OK, MessageKind.Warning);
                return null;
            }
            int idx = Rows.IndexOf(_current);
            // 草稿（新建后未保存）不在 _rules 中：只从列表移除，无需落盘/同步 ini
            bool isDraft = !_rules.Contains(_current.Source);
            var removed = new DeletedRule
            {
                Rule = _current.Source,
                Index = isDraft ? -1 : _rules.IndexOf(_current.Source),
                RowIndex = idx < 0 ? 0 : idx
            };
            if (!isDraft) _rules.Remove(_current.Source);
            Rows.Remove(_current);
            if (Rows.Count > 0) LvRules.SelectedIndex = Math.Min(idx, Rows.Count - 1);
            else _current = null;
            RefreshRulesColumns();
            ValidateEdit();
            if (!isDraft) RaiseChanged();
            RuleDeleted?.Invoke(removed);
            ShowRuleActionFeedback(Loc.T("L_Rules_DeletedFeedback"));
            return removed;
        }

        private System.Windows.Threading.DispatcherTimer _ruleFeedbackTimer;

        /// <summary>在保存按钮左侧短暂显示操作反馈（已删除规则 / 已保存），2 秒后淡出。</summary>
        private void ShowRuleActionFeedback(string text)
        {
            TxtRuleActionFeedback.Text = text;
            TxtRuleActionFeedback.Visibility = Visibility.Visible;
            TxtRuleActionFeedback.BeginAnimation(UIElement.OpacityProperty, null);
            TxtRuleActionFeedback.Opacity = 1;
            _ruleFeedbackTimer?.Stop();
            _ruleFeedbackTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _ruleFeedbackTimer.Tick += (_, _) =>
            {
                _ruleFeedbackTimer.Stop();
                var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200));
                fade.Completed += (_, _) => TxtRuleActionFeedback.Visibility = Visibility.Collapsed;
                TxtRuleActionFeedback.BeginAnimation(UIElement.OpacityProperty, fade);
            };
            _ruleFeedbackTimer.Start();
        }

        /// <summary>撤销删除：把规则按原位置放回并重新落盘/同步 ini（走 Changed）。</summary>
        public void RestoreRule(DeletedRule removed)
        {
            if (removed?.Rule == null) return;
            // 草稿（索引 -1）只放回列表，不写回 _rules
            if (removed.Index >= 0 && !_rules.Contains(removed.Rule))
                _rules.Insert(Math.Min(removed.Index, _rules.Count), removed.Rule);

            var vm = new RuleVM(removed.Rule);
            Rows.Insert(Math.Min(Math.Max(removed.RowIndex, 0), Rows.Count), vm);
            LvRules.SelectedItem = vm;
            RefreshRulesColumns();
            ValidateEdit();
            if (removed.Index >= 0) RaiseChanged();
        }

        private async void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            // 列表为空（未选中任何规则）时：把当前填写内容作为新规则保存，避免“点了没反应”
            // 「新建规则」产生的草稿不在 _rules 中，保存同样走新增分支
            bool isNew = _current == null || !_rules.Contains(_current.Source);
            if (isNew && TxtName.Text.Trim().Length == 0 &&
                TxtOrigin.Text.Trim().Length == 0 && TxtTarget.Text.Trim().Length == 0)
            {
                QuietMessageBox.Show(Loc.T("L_Rules_SaveEmpty"), Loc.T("L_Rules_Save"),
                    MessageBoxButton.OK, MessageKind.Info);
                return;
            }

            // 兜底：只填了原始路径就点保存时，自动补齐规则名与目标路径（排除规则不补目标）
            ApplyAutoFillFromOrigin();

            bool exclude = ChkExclude.IsChecked == true;
            var draft = new Rule
            {
                Name = TxtName.Text.Trim(),
                OriginDirectory = TxtOrigin.Text.Trim(),
                TargetDirectory = exclude ? "" : ComposeTarget(TxtTarget.Text),
                // 文件通配已从界面移除；已有配置中的 FilePatterns 原样保留
                FilePatterns = isNew ? new List<string>() : _current.Source.FilePatterns ?? new List<string>(),
                BuiltIn = !isNew && _current.Source.BuiltIn,
                Exclude = exclude,
                Enabled = ChkRuleEnabled.IsChecked != false
            };

            // 即时校验已把「保存」置灰，这里再兜底一次（防止键盘触发等旁路）
            var fields = RuleValidator.ValidateFields(draft, OtherRules());
            string suffixErr = exclude ? null : ValidateTargetSuffix(TxtTarget.Text);
            if (fields.HasError || suffixErr != null)
            {
                ValidateEdit();
                QuietMessageBox.Show(fields.Name ?? fields.Origin ?? fields.Target ?? suffixErr,
                    Loc.T("L_Rules_Validate"), MessageBoxButton.OK, MessageKind.Warning);
                return;
            }

            string err = RuleValidator.Validate(draft);
            if (err != null)
            {
                QuietMessageBox.Show(err, Loc.T("L_Rules_Validate"), MessageBoxButton.OK, MessageKind.Warning);
                return;
            }

            // 目标路径改动时询问是否搬迁旧数据；搬迁失败则不落盘（配置保持原样，数据不丢）
            if (!isNew && !await TryRelocateDataAsync(_current.Source, draft)) return;

            // 自动填充只计算路径，这里在真正保存时再创建目标目录，避免输入过程中产生空目录
            if (!exclude)
            {
                try { Directory.CreateDirectory(draft.TargetDirectory); } catch { }
            }

            if (isNew)
            {
                // 名称冲突时自动改名，保证唯一
                if (_rules.Any(r => r.Name == draft.Name))
                {
                    int n = _rules.Count + 1;
                    while (_rules.Any(r => r.Name == draft.Name + n)) n++;
                    draft.Name += n;
                }
                // 自定义状态下新规则物化为程序级当前值；非自定义保持 null（跟随程序级）；排除规则不写模式
                if (_customEnabled && !exclude) draft.RedirectMode = _getProgramMode();
                _rules.Add(draft);
                var vm = new RuleVM(draft);
                if (_current != null)
                {
                    // 草稿已显示在列表中：原位替换为正式规则，避免多出一行
                    Rows[Rows.IndexOf(_current)] = vm;
                }
                else Rows.Add(vm);
                _current = vm;
                LvRules.SelectedItem = vm;
            }
            else
            {
                _current.Source.Name = draft.Name;
                _current.Source.OriginDirectory = draft.OriginDirectory;
                _current.Source.TargetDirectory = draft.TargetDirectory;
                _current.Source.Exclude = draft.Exclude;
                _current.Source.Enabled = draft.Enabled;
                // 自定义状态下保存规则级独立模式；非自定义保持 null（跟随程序级）；排除规则不写模式
                if (exclude) _current.Source.RedirectMode = null;
                else if (_customEnabled)
                    _current.Source.RedirectMode = IndexToMode(CmbRuleMode.SelectedIndex);

                err = RuleValidator.ValidateList(_rules);
                int idx = Rows.IndexOf(_current);
                var newVm = new RuleVM(_current.Source);
                Rows[idx] = newVm;
                _current = newVm;
                LvRules.SelectedItem = newVm;
            }

            if (err != null)
                QuietMessageBox.Show(err, Loc.T("L_Rules_Validate"), MessageBoxButton.OK, MessageKind.Warning);
            // 保存后强制规则列表按新内容重新测量列宽（Auto 列宽不会随 ObservableCollection 变化自动重算）
            RefreshRulesColumns();
            ValidateEdit();
            RaiseChanged();
            if (err == null) ShowRuleActionFeedback(Loc.T("L_Rules_SavedFeedback"));
        }

        /// <summary>
        /// 目标路径被改成新位置时，询问是否把旧目录数据搬迁过去（T4）。
        /// 返回 false 表示搬迁失败，调用方应放弃本次保存（配置不落盘）。
        /// 旧目录不存在或为空时静默跳过（不弹窗）。
        /// </summary>
        private async Task<bool> TryRelocateDataAsync(Rule source, Rule draft)
        {
            if (source == null || source.Exclude || draft.Exclude) return true;
            string oldDir = source.TargetDirectory?.Trim().TrimEnd('\\');
            string newDir = draft.TargetDirectory?.Trim().TrimEnd('\\');
            if (string.IsNullOrWhiteSpace(oldDir) || string.IsNullOrWhiteSpace(newDir) ||
                string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!Directory.Exists(oldDir)) return true;
            try
            {
                if (!Directory.EnumerateFileSystemEntries(oldDir).Any()) return true; // 空目录静默跳过
            }
            catch
            {
                return true;
            }

            // 旧目标目录被其它规则共用时不搬迁，避免破坏另一条规则的数据
            bool shared = Rows.Any(v => v.Source != source && !v.Source.Exclude &&
                string.Equals(v.Source.TargetDirectory?.Trim().TrimEnd('\\'), oldDir, StringComparison.OrdinalIgnoreCase));
            if (shared) return true;

            var choice = QuietMessageBox.Show(Loc.T("L_Rules_MoveDataConfirm", oldDir, newDir),
                Loc.T("L_Rules_MoveDataTitle"), MessageBoxButton.YesNo, MessageKind.Question,
                MessageBoxResult.Yes);
            // 右上角关闭 / Esc：什么都不做，本次规则修改也不生效
            if (choice == MessageBoxResult.Cancel) return false;
            // 选择「否」：新位置从空目录开始，旧数据留在原处
            if (choice != MessageBoxResult.Yes) return true;

            // 大目录整目录移动（跨盘时是复制后删除）耗时较长：后台执行并显示等待动画，避免界面卡死
            ShowBusy(Loc.T("L_Rules_BusyMove", oldDir));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            MoveResult result = null;
            try
            {
                result = await Task.Run(() => DataVolume.MoveData(oldDir, newDir));
            }
            catch (Exception ex)
            {
                Log.Error($"搬迁规则数据失败：{oldDir} → {newDir}：{ex.Message}");
                QuietMessageBox.Show(Loc.T("L_Rules_MoveDataFailed", ex.Message),
                    Loc.T("L_Rules_MoveDataTitle"), MessageBoxButton.OK, MessageKind.Error);
                return false;
            }
            finally
            {
                // 遮罩至少停留 700ms：操作太快时也能看清，避免“点了没反应”的错觉
                int remain = 700 - (int)watch.ElapsedMilliseconds;
                if (remain > 0) await Task.Delay(remain);
                HideBusy();
            }

            // 部分条目没搬过去：明确告诉用户，让他手动移动（数据不会丢，但位置不对）
            if (result != null && result.Failed > 0) ShowMoveFailures(result, newDir);
            return true;
        }

        /// <summary>搬迁有失败项时的提示：列出前几条 + 完整清单位置，由用户手动移动。</summary>
        private void ShowMoveFailures(MoveResult result, string newDir)
        {
            const int maxShown = 8;
            string detail = string.Join("\n", result.Failures.Take(maxShown));
            if (result.Failed > maxShown) detail += "\n…";
            QuietMessageBox.Show(
                Loc.T("L_Rules_MovePartial", result.Failed, detail, newDir, AppPaths.ManagerLogPath),
                Loc.T("L_Rules_MoveDataTitle"), MessageBoxButton.OK, MessageKind.Warning);
        }

        private void ShowBusy(string text)
        {
            TxtBusyText.Text = text ?? "";
            BusyOverlay.Visibility = Visibility.Visible;
            BusyOverlay.UpdateLayout();
        }

        private void HideBusy() => BusyOverlay.Visibility = Visibility.Collapsed;

        /// <summary>强制规则列表按当前内容重新测量 Auto 列宽（适用：增删改规则后；规则路径变长后保存）。</summary>
        private void RefreshRulesColumns()
        {
            if (LvRules.View is not GridView gv) return;
            LvRules.UpdateLayout();
            gv.RefreshAutoColumns(LvRules);
        }
    }
}
