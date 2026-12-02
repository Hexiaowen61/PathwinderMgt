using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace PathwinderMgt.Services
{
    /// <summary>
    /// 窗口原生表面处理。WPF 首帧渲染出来之前，窗口会先以原生表面显示：深色主题下是
    /// 一大片系统白底 + 系统浅色标题栏，启动、打开详情、从任务栏还原都会闪一下白。
    /// 这里在 WM_ERASEBKGND 时用主题窗口底色填充客户区，并在句柄创建后立刻应用深色标题栏。
    /// </summary>
    internal static class WindowSurface
    {
        private const int WM_ERASEBKGND = 0x0014;
        private const int DWMWA_CLOAK = 13;

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("user32.dll")]
        private static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr brush);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(int colorRef);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        /// <summary>
        /// 在窗口句柄创建后调用（OnSourceInitialized）：接管背景擦除并提前应用深色标题栏。
        /// 窗口每次显示/重绘（首次显示、从任务栏还原、被 owner 隐藏后重新显示）都会走到这里，
        /// 因此不能只做一次。
        /// </summary>
        public static void Attach(Window window)
        {
            if (window == null) return;
            HwndSource source = PresentationSource.FromVisual(window) as HwndSource;
            if (source == null) return;

            // 标题栏深色原本在 Loaded 才设置，会先露出一帧系统浅色标题栏
            ThemeManager.ApplyTitleBar(window);

            source.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg == WM_ERASEBKGND && FillWithThemeBackground(hwnd, wParam))
                {
                    handled = true;
                    return new IntPtr(1);
                }
                return IntPtr.Zero;
            });

            // 句柄已建、窗口尚未显示：先刷一次；ShowWindow 时还会再收到 WM_ERASEBKGND 补刷
            FillNow(window);
        }

        /// <summary>
        /// 按 DWM 的 cloak 属性隐藏/恢复窗口。cloak 是 DWM 合成层的属性（虚拟桌面切换就用它）：
        /// 窗口对用户不可见，但仍会被 DWM 正常合成、WPF 也会正常渲染并触发 ContentRendered。
        /// 比 WPF 的 Window.Opacity 可靠——后者要等窗口显示后才真正套到 HWND 上，首帧前照样露白。
        /// </summary>
        public static void SetCloaked(Window window, bool cloaked)
        {
            if (window == null) return;
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int value = cloaked ? 1 : 0;
            try
            {
                DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref value, sizeof(int));
            }
            catch
            {
                // 系统不支持时保持默认（会退化为原来的白底行为）
            }
        }

        /// <summary>立即把窗口客户区刷成主题窗口底色（窗口已显示时也有效）。</summary>
        public static void FillNow(Window window)
        {
            if (window == null) return;
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            IntPtr dc = GetDC(hwnd);
            if (dc == IntPtr.Zero) return;
            try
            {
                FillWithThemeBackground(hwnd, dc);
            }
            finally
            {
                ReleaseDC(hwnd, dc);
            }
        }

        /// <summary>用主题里的窗口底色填充客户区（GDI 的 COLORREF 是 0x00BBGGRR）。</summary>
        private static bool FillWithThemeBackground(IntPtr hwnd, IntPtr hdc)
        {
            if (hdc == IntPtr.Zero) return false;
            try
            {
                var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter
                    .ConvertFromString(ThemeManager.Color("WindowBg"));
                IntPtr brush = CreateSolidBrush(color.R | (color.G << 8) | (color.B << 16));
                if (brush == IntPtr.Zero) return false;
                try
                {
                    if (!GetClientRect(hwnd, out RECT rc)) return false;
                    FillRect(hdc, ref rc, brush);
                    return true;
                }
                finally
                {
                    DeleteObject(brush);
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
