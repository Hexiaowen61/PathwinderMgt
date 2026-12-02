using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace PathwinderMgt.Services
{
    /// <summary>DWM 窗口效果（目前只有「强制禁用过渡动画」）。</summary>
    internal static class DwmEffects
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        /// <summary>DWMWA_TRANSITIONS_FORCEDISABLED（Win8+）：TRUE 禁用窗口的 DWM 过渡。</summary>
        private const int DwmwaTransitionsForceDisabled = 3;

        /// <summary>
        /// 禁用/恢复窗口的 DWM 过渡动画（最小化、还原、显示/隐藏）。
        /// 任务栏还原时，主窗口的还原动画是在合成层上播放的，动画层不受 z 序约束，
        /// 会盖住已经显示的 owned 详情窗口好几帧；详情打开期间禁用过渡，
        /// 还原动作瞬间完成，owner 与详情在同一帧出现。关闭详情后恢复系统默认动画。
        /// 旧系统不支持该属性时静默忽略，行为退化为系统默认。
        /// </summary>
        public static void SetTransitionsDisabled(Window window, bool disabled)
        {
            if (window == null) return;
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return; // 句柄尚未创建：调用方应在 SourceInitialized 之后再设置
            int value = disabled ? 1 : 0;
            try
            {
                DwmSetWindowAttribute(hwnd, DwmwaTransitionsForceDisabled, ref value, sizeof(int));
            }
            catch
            {
                // 系统不支持时保持默认动画
            }
        }
    }
}
