using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PathwinderMgt.Services;

namespace PathwinderMgt.Views
{
    /// <summary>
    /// 首次使用引导（I1）：三步说明「添加程序 → 生成受管快捷方式 → 必须从快捷方式启动」。
    /// 支持「下一步 / 上一步 / 跳过」；跳过与走完都视为完成（是否记录由调用方决定）。
    /// </summary>
    public partial class GuideWindow : Window
    {
        /// <summary>每步标题与正文字案键（中英文由 Loc 统一管理）。</summary>
        private static readonly string[] TitleKeys =
        {
            "L_Guide_Step1Title", "L_Guide_Step2Title", "L_Guide_Step3Title"
        };

        private static readonly string[] BodyKeys =
        {
            "L_Guide_Step1Body", "L_Guide_Step2Body", "L_Guide_Step3Body"
        };

        private int _step;

        public GuideWindow()
        {
            InitializeComponent();
            // Esc 关闭，与详情页一致
            KeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                e.Handled = true;
                Close();
            };
            Loc.LanguageChanged += Render;
            ThemeManager.ThemeChanged += ApplyStepMarks;
            Closed += (_, _) =>
            {
                Loc.LanguageChanged -= Render;
                ThemeManager.ThemeChanged -= ApplyStepMarks;
            };
            Render();
        }

        /// <summary>按当前步骤与语言刷新文案与按钮状态。</summary>
        private void Render()
        {
            TxtStep.Text = Loc.T("L_Guide_Step", _step + 1, TitleKeys.Length);
            TxtTitle.Text = Loc.T(TitleKeys[_step]);
            TxtBody.Text = Loc.T(BodyKeys[_step]);
            BtnBack.IsEnabled = _step > 0;
            BtnNext.Content = Loc.T(_step == TitleKeys.Length - 1 ? "L_Guide_Finish" : "L_Guide_Next");
            ApplyStepMarks();
        }

        /// <summary>步骤圆点：当前步用主题蓝，其余置灰（颜色是代码赋值，主题切换需重取）。</summary>
        private void ApplyStepMarks()
        {
            var dots = new[] { BdStep1, BdStep2, BdStep3 };
            var texts = new[] { TxtStep1, TxtStep2, TxtStep3 };
            Brush activeBg = ThemeManager.Brush("Accent");
            Brush idleBg = ThemeManager.Brush("StatusIdleBg");
            Brush activeFg = ThemeManager.Brush("OnAccent");
            Brush idleFg = ThemeManager.Brush("TextMuted");
            for (int i = 0; i < dots.Length; i++)
            {
                bool active = i == _step;
                dots[i].Background = active ? activeBg : idleBg;
                texts[i].Foreground = active ? activeFg : idleFg;
            }
        }

        private void BtnNext_Click(object sender, RoutedEventArgs e)
        {
            if (_step >= TitleKeys.Length - 1) { Close(); return; }
            _step++;
            Render();
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            if (_step == 0) return;
            _step--;
            Render();
        }

        private void BtnSkip_Click(object sender, RoutedEventArgs e) => Close();
    }
}
