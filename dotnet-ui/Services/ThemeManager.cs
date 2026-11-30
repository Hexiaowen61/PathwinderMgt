using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace PathwinderMgt.Services
{
    /// <summary>
    /// 浅色 / 深色主题切换：主题字典位于 Themes\Light.xaml 与 Themes\Dark.xaml，
    /// 两个文件的键名完全一致，切换时整体替换 Application.Resources 中的主题字典。
    /// 界面里所有颜色都必须通过 {DynamicResource 键名} 引用，才能即时生效。
    /// 「跟随系统」时按 Windows 的浅色/深色设置取色，并监听系统主题变化即时切换。
    /// </summary>
    public static class ThemeManager
    {
        public const string Light = "Light";
        public const string Dark = "Dark";

        /// <summary>当前生效的主题（默认浅色）。</summary>
        public static string Current { get; private set; } = Light;

        /// <summary>当前是否处于「跟随系统」状态（用户在设置里选浅色/深色后为 false）。</summary>
        public static bool FollowingSystem { get; private set; }

        /// <summary>主题切换后触发：供自绘颜色的界面（如主列表状态标签）重新取色。</summary>
        public static event Action ThemeChanged;

        /// <summary>把任意配置值规范化为 Light / Dark，非法值按浅色处理。</summary>
        public static string Normalize(string theme) =>
            string.Equals(theme, Dark, StringComparison.OrdinalIgnoreCase) ? Dark : Light;

        public static bool IsDark => Current == Dark;

        /// <summary>系统主题注册表位置：AppsUseLightTheme = 1 浅色 / 0 深色（HKCU 个性化设置）。</summary>
        private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

        /// <summary>读取系统当前主题；读取失败（旧系统/无该键）按浅色处理。</summary>
        public static string DetectSystemTheme()
        {
            try
            {
                object value = Registry.GetValue(
                    @"HKEY_CURRENT_USER\" + PersonalizeKey, "AppsUseLightTheme", null);
                if (value is int i) return i == 0 ? Dark : Light;
            }
            catch
            {
                // 注册表不可读：按浅色处理，不影响手动切换
            }
            return Light;
        }

        /// <summary>
        /// 按设置应用主题：跟随系统时取系统当前主题，否则用手动选择值。
        /// 启动（窗口创建前）与设置页即时预览都走这里，保证「跟随」状态与配色一致。
        /// </summary>
        public static void ApplyFromSettings(bool followSystem, string theme)
        {
            FollowingSystem = followSystem;
            Apply(followSystem ? DetectSystemTheme() : theme);
        }

        private static bool _watchingSystemTheme;

        /// <summary>
        /// 开始监听系统主题变化（只订阅一次，重复调用无副作用）。
        /// SystemEvents 依赖消息泵，个别环境下订阅会抛异常，此时忽略即可。
        /// </summary>
        public static void StartWatchingSystemTheme()
        {
            if (_watchingSystemTheme) return;
            try
            {
                SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
                _watchingSystemTheme = true;
            }
            catch
            {
                // 无法订阅时仅失去「系统切换即时跟随」能力，不影响其余功能
            }
        }

        /// <summary>取消监听（应用退出时调用，避免静态事件持有回调造成泄漏）。</summary>
        public static void StopWatchingSystemTheme()
        {
            if (!_watchingSystemTheme) return;
            try { SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
            _watchingSystemTheme = false;
        }

        /// <summary>系统偏好变化：仅在「跟随系统」时按新主题刷新，其他偏好变化直接忽略。</summary>
        private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (!FollowingSystem) return;
            // 主题切换在系统里以 General / VisualStyle / Color 上报，其余类别与本程序无关
            if (e.Category != UserPreferenceCategory.General &&
                e.Category != UserPreferenceCategory.VisualStyle &&
                e.Category != UserPreferenceCategory.Color) return;

            var app = Application.Current;
            if (app == null) return;

            // 该事件在系统广播线程上触发：切回 UI 线程再替换资源字典
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!FollowingSystem) return;
                string systemTheme = DetectSystemTheme();
                if (systemTheme == Current) return;
                Apply(systemTheme);
            }));
        }

        /// <summary>应用主题（可重复调用）。只替换主题字典，其余资源保持不变。</summary>
        public static void Apply(string theme)
        {
            string name = Normalize(theme);
            var app = Application.Current;
            if (app == null) return;

            var merged = app.Resources.MergedDictionaries;
            var dict = new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/Themes/{name}.xaml", UriKind.Absolute)
            };

            // 先移除旧主题字典，再把新字典追加到末尾。
            // 注意：合并字典中「后加入的优先」，追加才能覆盖；用 Contains("WindowBg") 判定
            // 比匹配 Source 字符串可靠（相对 URI 是 "Themes/Light.xaml"，不含前导斜杠）。
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                if (merged[i].Contains("WindowBg"))
                    merged.RemoveAt(i);
            }
            merged.Add(dict);

            Current = name;

            // 标题栏跟随主题（Win10 2004+ 生效，旧系统调用失败时忽略）
            if (app.Windows != null)
                foreach (Window w in app.Windows)
                    ApplyTitleBar(w);

            ThemeChanged?.Invoke();
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        private const int DwmwaUseImmersiveDarkMode = 20;      // Win10 2004+
        private const int DwmwaUseImmersiveDarkModeOld = 19;   // 早期 Win10

        /// <summary>让系统标题栏跟随深色主题，避免深色内容配白色标题栏。</summary>
        public static void ApplyTitleBar(Window window)
        {
            if (window == null) return;
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = IsDark ? 1 : 0;
            try
            {
                if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int)) != 0)
                    DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeOld, ref dark, sizeof(int));
            }
            catch { /* 系统不支持时保持默认标题栏 */ }
        }

        /// <summary>按令牌取画笔；令牌缺失时返回灰色，避免界面因取色失败崩溃。</summary>
        public static Brush Brush(string key) =>
            Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;

        /// <summary>按令牌取颜色字符串（供绑定到 Brush/Background 的字符串属性使用）。</summary>
        public static string Color(string key)
        {
            Brush brush = Brush(key);
            return brush is SolidColorBrush solid ? solid.Color.ToString() : "#FF808080";
        }
    }
}
