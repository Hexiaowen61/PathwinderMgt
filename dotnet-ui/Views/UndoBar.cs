using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PathwinderMgt.Services;

namespace PathwinderMgt.Views
{
    /// <summary>
    /// 窗口底部撤销条（I6）：操作完成后显示 5 秒倒计时，点「撤销」恢复操作前状态。
    /// 只负责倒计时与失败提示，具体恢复逻辑由调用方以回调形式传入（UI 线程执行）。
    /// </summary>
    internal sealed class UndoBar
    {
        /// <summary>倒计时秒数。</summary>
        private const int Seconds = 5;

        private readonly Border _bar;
        private readonly TextBlock _label;
        private readonly Button _button;
        private readonly TextBlock _countdown;
        private readonly DispatcherTimer _timer;

        private Action _undo;
        private int _remaining;

        public UndoBar(Border bar, TextBlock label, Button button, TextBlock countdown)
        {
            _bar = bar;
            _label = label;
            _button = button;
            _countdown = countdown;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += OnTick;
            _button.Click += OnUndoClick;
        }

        /// <summary>显示撤销条并重新开始倒计时；新的一轮会覆盖上一轮未执行的撤销。</summary>
        public void Show(string label, Action undo)
        {
            _undo = undo;
            _label.Text = label;
            _remaining = Seconds;
            UpdateCountdown();
            _bar.Visibility = Visibility.Visible;
            _timer.Stop();
            _timer.Start();
        }

        /// <summary>收起撤销条并丢弃待执行的撤销。</summary>
        public void Hide()
        {
            _timer.Stop();
            _undo = null;
            _bar.Visibility = Visibility.Collapsed;
        }

        private void UpdateCountdown() => _countdown.Text = Loc.T("L_Undo_Countdown", _remaining);

        private void OnTick(object sender, EventArgs e)
        {
            _remaining--;
            if (_remaining <= 0) { Hide(); return; }
            UpdateCountdown();
        }

        private void OnUndoClick(object sender, RoutedEventArgs e)
        {
            var undo = _undo;
            Hide();
            if (undo == null) return;
            try
            {
                undo();
            }
            catch (PwException ex)
            {
                QuietMessageBox.Show(ex.UserMessage, Loc.T("L_Undo_FailedTitle"),
                    MessageBoxButton.OK, MessageKind.Error);
            }
            catch (Exception ex)
            {
                Log.Error("撤销操作失败：" + ex);
                QuietMessageBox.Show(Loc.T("L_Undo_Failed", ex.Message), Loc.T("L_Undo_FailedTitle"),
                    MessageBoxButton.OK, MessageKind.Error);
            }
        }
    }
}
