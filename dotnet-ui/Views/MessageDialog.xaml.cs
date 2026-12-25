using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PathwinderMgt.Services;

namespace PathwinderMgt.Views
{
    /// <summary>消息框语义类型，决定图标与配色。</summary>
    public enum MessageKind
    {
        Info,
        Question,
        Success,
        Warning,
        Error,

        /// <summary>红色警示：破坏性或不可逆操作（如删除文件夹）前使用。</summary>
        Danger
    }

    /// <summary>
    /// 应用内统一的消息框：圆角卡片、主题配色、图标语义化，且不播放系统提示音。
    /// 用法见 QuietMessageBox。
    /// </summary>
    public partial class MessageDialog : Window
    {
        /// <summary>用户选择结果；直接按 Esc 或点关闭时为 None。</summary>
        public MessageBoxResult Result { get; private set; } = MessageBoxResult.None;

        /// <summary>可选项复选框的勾选状态（未提供选项时恒为 false）。</summary>
        public bool OptionChecked => ChkOption.IsChecked == true;

        public MessageDialog()
        {
            InitializeComponent();
            Loaded += (_, _) => FitToOwner();
            Closed += (_, _) => _closedCancellation.Cancel();
        }

        /// <summary>所有提示弹窗统一的最大高度（宽度固定 460）：内容更短时收缩，更长则滚动。</summary>
        private const double MaxDialogHeight = 360;

        /// <summary>「准备中」状态的最短停留时长（毫秒）：后台任务再快也让结果稳定可见，避免一闪而过。</summary>
        public const int MinPreparingMilliseconds = 500;

        /// <summary>弹窗关闭时触发：用于让仍在跑的后台任务尽快停下。</summary>
        private readonly CancellationTokenSource _closedCancellation = new();

        /// <summary>Win11 窗口圆角偏好：让 DWM 真实裁剪圆角，圆角外露出桌面而不是窗口底色。</summary>
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            try
            {
                int preference = DWMWCP_ROUND;
                DwmSetWindowAttribute(new WindowInteropHelper(this).Handle,
                    DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
            }
            catch
            {
                // Win10 及更早系统没有该属性：退化为直角窗口，不影响功能
            }
        }

        protected override void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);
            PlayOpenAnimation();
        }

        /// <summary>打开动效：轻微上移 + 淡入，避免瞬间弹出过于突兀。</summary>
        private void PlayOpenAnimation()
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            Card.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = ease
            });
            CardShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10.0, 0.0, TimeSpan.FromMilliseconds(190))
            {
                EasingFunction = ease
            });
        }

        public MessageDialog(string title, string message, MessageBoxButton buttons, MessageKind kind,
                             MessageBoxResult defaultResult = MessageBoxResult.None)
            : this()
        {
            FillContent(title, message, buttons, kind, defaultResult);
        }

        /// <summary>
        /// 带可选复选框的构造：optionText 为空时不显示复选框；默认不勾选，
        /// 勾选结果由 OptionChecked 交给调用方（如「同时删除沙箱数据」）。
        /// </summary>
        public MessageDialog(string title, string message, MessageBoxButton buttons, MessageKind kind,
                             string optionText, MessageBoxResult defaultResult = MessageBoxResult.None)
            : this()
        {
            FillContent(title, message, buttons, kind, defaultResult);
            if (string.IsNullOrWhiteSpace(optionText)) return;

            ChkOption.Content = optionText;
            ChkOption.IsChecked = false;
            ChkOption.Visibility = Visibility.Visible;
        }

        /// <summary>只填标题与正文、不建按钮的构造：按钮由调用方用 AddAction 自定义文案与顺序。</summary>
        public MessageDialog(string title, string message, MessageKind kind)
            : this()
        {
            FillContent(title, message, MessageBoxButton.OK, kind, MessageBoxResult.None);
            BtnHost.Children.Clear();
        }

        /// <summary>追加一个自定义按钮（按添加顺序从左到右排列，primary 用主按钮样式）。</summary>
        public void AddAction(string content, MessageBoxResult result, bool primary = false) =>
            AddButton(content, result, primary);

        /// <summary>填充标题、正文、图标与按钮（两种构造共用）。</summary>
        private void FillContent(string title, string message, MessageBoxButton buttons, MessageKind kind,
                                 MessageBoxResult defaultResult)
        {
            TxtTitle.Text = title ?? string.Empty;
            TxtMessage.Text = message ?? string.Empty;
            if (string.IsNullOrEmpty(message)) TxtMessage.Visibility = Visibility.Collapsed;
            _defaultResult = defaultResult;
            ApplyKind(kind);
            BuildButtons(buttons);
        }

        private MessageBoxResult _defaultResult = MessageBoxResult.None;

        /// <summary>默认按钮：调用方指定则尊重；未指定时确定/是 为默认。</summary>
        private bool IsDefaultButton(MessageBoxResult result)
        {
            if (_defaultResult != MessageBoxResult.None) return result == _defaultResult;
            return result == MessageBoxResult.OK || result == MessageBoxResult.Yes;
        }

        private void ApplyKind(MessageKind kind)
        {
            string glyph;
            string foregroundKey;
            string backgroundKey;
            bool danger = false;
            switch (kind)
            {
                case MessageKind.Question:
                    glyph = "\uE897";
                    foregroundKey = "Accent";
                    backgroundKey = "RowSelected";
                    break;
                case MessageKind.Success:
                    glyph = "\uE73E";
                    foregroundKey = "Success";
                    backgroundKey = "StatusOkBg";
                    break;
                case MessageKind.Warning:
                    glyph = "\uE7BA";
                    foregroundKey = "StatusWarnFg";
                    backgroundKey = "StatusWarnBg";
                    break;
                case MessageKind.Error:
                    glyph = "\uEA39";
                    foregroundKey = "StatusErrorFg";
                    backgroundKey = "StatusErrorBg";
                    break;
                case MessageKind.Danger:
                    // 仍是警告三角，但改用红色：表达「破坏性、不可逆」而非一般提醒
                    glyph = "\uE7BA";
                    foregroundKey = "StatusErrorFg";
                    backgroundKey = "StatusErrorBg";
                    danger = true;
                    break;
                default:
                    glyph = "\uE946";
                    foregroundKey = "Accent";
                    backgroundKey = "RowSelected";
                    break;
            }

            IconGlyph.Text = glyph;
            if (TryFindResource(foregroundKey) is Brush foreground)
            {
                IconGlyph.Foreground = foreground;
                if (danger) TxtTitle.Foreground = foreground; // 标题同步标红，突出破坏性后果
            }
            if (TryFindResource(backgroundKey) is Brush background) IconBadge.Background = background;
        }

        private void BuildButtons(MessageBoxButton buttons)
        {
            switch (buttons)
            {
                case MessageBoxButton.OKCancel:
                    AddButton(Loc.T("L_Common_Ok"), MessageBoxResult.OK, true);
                    AddButton(Loc.T("L_Common_Cancel"), MessageBoxResult.Cancel, false);
                    break;
                case MessageBoxButton.YesNo:
                    AddButton(Loc.T("L_Common_Yes"), MessageBoxResult.Yes, true);
                    AddButton(Loc.T("L_Common_No"), MessageBoxResult.No, false);
                    break;
                case MessageBoxButton.YesNoCancel:
                    AddButton(Loc.T("L_Common_Yes"), MessageBoxResult.Yes, true);
                    AddButton(Loc.T("L_Common_No"), MessageBoxResult.No, false);
                    AddButton(Loc.T("L_Common_Cancel"), MessageBoxResult.Cancel, false);
                    break;
                default:
                    AddButton(Loc.T("L_Common_Ok"), MessageBoxResult.OK, true);
                    break;
            }
        }

        /// <summary>
        /// 更新正文。用于「先弹框、后台完成统计后再填入数字」的场景，
        /// 可在 ShowDialog 之前或期间调用（控件在构造时已创建）。
        /// </summary>
        public void SetMessage(string message)
        {
            TxtMessage.Text = message ?? string.Empty;
            TxtMessage.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
            FitToOwner(); // 文本变长会让窗口向下长高，必须重新夹取高度并居中
        }

        /// <summary>
        /// 按统一的尺寸上限限制正文高度，并重新居中。
        /// 所有提示弹窗宽度固定、最大高度一致：内容短时自动收缩，超长则在正文区滚动；
        /// SizeToContent 只在显示那一刻定位一次，后台回填长文本会让窗口向下长高，
        /// 必须重新夹取高度并居中，否则既不在程序窗口里居中、底部按钮也会跑出可见区域。
        /// </summary>
        public void FitToOwner()
        {
            if (!IsLoaded) return;

            double limit = MaxDialogHeight;
            limit = Math.Min(limit, SystemParameters.WorkArea.Height - 60); // 屏幕特别小时保底
            if (Owner is Window owner && owner.ActualHeight > 0)
                limit = Math.Min(limit, owner.ActualHeight - 24);           // 不超出父窗口
            if (limit < 140) limit = 140;

            // 固定部分（标题 / 复选框 / 按钮 / 边距）高度与正文无关，直接按行高求和，
            // 不必为了测量先放开窗口高度——否则回填长文本时窗口会先撑大再收缩，闪一下。
            // 再留 2px 余量：宁可整体矮一点，也不能让底部的按钮被裁掉。
            TxtMessage.MaxHeight = Math.Max(60, limit - FixedHeight() - 2);
            UpdateLayout();
            CenterOnOwner();
        }

        /// <summary>正文之外（标题区、复选框、按钮区、边框与边距）的固定高度。</summary>
        private double FixedHeight()
        {
            if (Card.Child is Grid grid)
            {
                var rows = grid.RowDefinitions;
                return Card.BorderThickness.Top + Card.BorderThickness.Bottom
                     + grid.Margin.Top + grid.Margin.Bottom
                     + rows[0].ActualHeight                      // 标题
                     + TxtMessage.Margin.Top + TxtMessage.Margin.Bottom // 正文自身的外边距
                     + rows[2].ActualHeight                      // 复选框（折叠时为 0）
                     + rows[3].ActualHeight;                     // 按钮区（含其上边距）
            }
            return ActualHeight - TxtMessage.ActualHeight;
        }

        /// <summary>
        /// 始终在程序窗口内居中：优先父窗口，其次主窗口，只有当程序还没有任何窗口时
        /// （如启动阶段就失败）才退回屏幕居中。并夹在屏幕工作区内，保证标题与按钮完整可见。
        /// </summary>
        private void CenterOnOwner()
        {
            if (ActualWidth <= 0 || ActualHeight <= 0) return;
            Rect area = SystemParameters.WorkArea;
            Window anchor = Owner;
            if (anchor == null || anchor == this || !anchor.IsVisible)
            {
                Window main = Application.Current?.MainWindow;
                anchor = main != null && main != this && main.IsVisible ? main : null;
            }

            double left, top;
            if (anchor != null && anchor.ActualWidth > 0)
            {
                left = anchor.Left + (anchor.ActualWidth - ActualWidth) / 2;
                top = anchor.Top + (anchor.ActualHeight - ActualHeight) / 2;
            }
            else
            {
                left = area.Left + (area.Width - ActualWidth) / 2;
                top = area.Top + (area.Height - ActualHeight) / 2;
            }
            Left = Math.Max(area.Left + 8, Math.Min(left, area.Right - ActualWidth - 8));
            Top = Math.Max(area.Top + 8, Math.Min(top, area.Bottom - ActualHeight - 8));
        }

        /// <summary>
        /// 异步回填正文：弹窗先显示「正在…」，后台任务完成后回填正文并解锁主按钮。
        /// 关闭弹窗会取消传入的 CancellationToken，后台任务应据此尽快停止（统计大目录时不必等它跑完）。
        /// 无论后台多快，都保证「准备中」至少显示 <see cref="MinPreparingMilliseconds"/>。
        /// </summary>
        public async Task FillMessageAsync(Func<CancellationToken, Task<string>> loader,
                                           Func<Exception, string> describeError = null)
        {
            var startedAt = System.Diagnostics.Stopwatch.StartNew();
            string text;
            bool success = false;
            try
            {
                text = await loader(_closedCancellation.Token);
                success = true;
            }
            catch (OperationCanceledException)
            {
                return; // 弹窗已关闭：直接丢弃结果
            }
            catch (Exception ex)
            {
                text = describeError != null
                    ? describeError(ex)
                    : Loc.T("L_Err_Unknown") + "：" + ex.Message;
            }

            int remaining = MinPreparingMilliseconds - (int)startedAt.ElapsedMilliseconds;
            if (remaining > 0) await Task.Delay(remaining);
            if (_closedCancellation.IsCancellationRequested) return;

            SetMessage(text);
            if (success) SetPrimaryEnabled(true);
        }

        /// <summary>
        /// 启用/禁用全部按钮与右上角关闭。用于「不可中断的执行中」：此时连取消也不该能点，
        /// 避免用户点了没反应；主按钮恢复可点时同时恢复为回车默认键。
        /// </summary>
        public void SetActionsEnabled(bool enabled)
        {
            BtnClose.IsEnabled = enabled;
            foreach (var child in BtnHost.Children)
            {
                if (child is Button button)
                {
                    bool primary = button.Tag is bool flag && flag;
                    button.IsEnabled = enabled;
                    button.IsHitTestVisible = enabled;
                    button.IsDefault = enabled && primary;
                }
            }
        }

        /// <summary>
        /// 启用/禁用主按钮（Yes/OK）。后台准备期间禁用主按钮、保持次要按钮可用，
        /// 既能防止用户在信息不全时确认，也允许随时取消。
        /// 同时关闭命中测试与回车默认键，确保禁用期间「是」既点不到也按不进去。
        /// </summary>
        public void SetPrimaryEnabled(bool enabled)
        {
            foreach (var child in BtnHost.Children)
            {
                if (child is Button button && button.Tag is bool primary && primary)
                {
                    button.IsEnabled = enabled;
                    button.IsHitTestVisible = enabled;
                    button.IsDefault = enabled;
                }
            }
        }

        private void AddButton(string content, MessageBoxResult result, bool primary)
        {
            var button = new Button
            {
                Content = content,
                MinWidth = 88,
                Height = 32,
                Margin = new Thickness(8, 0, 0, 0),
                Style = (Style)FindResource(primary ? "PrimaryBtn" : "ToolbarBtn"),
                IsDefault = IsDefaultButton(result),
                Tag = primary
            };
            button.Click += (_, _) =>
            {
                Result = result;
                Close();
            };
            BtnHost.Children.Add(button);
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        /// <summary>右上角关闭 / Esc：等同「取消」，调用方据此不做任何修改。</summary>
        private void BtnClose_Click(object sender, RoutedEventArgs e) => CloseAsCancel();

        private void CloseAsCancel()
        {
            Result = MessageBoxResult.Cancel;
            Close();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseAsCancel();
                return;
            }
            base.OnKeyDown(e);
        }
    }
}
