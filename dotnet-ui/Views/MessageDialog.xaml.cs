using System;
using System.Runtime.InteropServices;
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
        Error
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

        public MessageDialog() => InitializeComponent();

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
                default:
                    glyph = "\uE946";
                    foregroundKey = "Accent";
                    backgroundKey = "RowSelected";
                    break;
            }

            IconGlyph.Text = glyph;
            if (TryFindResource(foregroundKey) is Brush foreground) IconGlyph.Foreground = foreground;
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

        private void AddButton(string content, MessageBoxResult result, bool primary)
        {
            var button = new Button
            {
                Content = content,
                MinWidth = 88,
                Height = 32,
                Margin = new Thickness(8, 0, 0, 0),
                Style = (Style)FindResource(primary ? "PrimaryBtn" : "ToolbarBtn"),
                IsDefault = IsDefaultButton(result)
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
