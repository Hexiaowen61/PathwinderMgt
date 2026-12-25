using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;

using PathwinderMgt.Services;

namespace PathwinderMgt.Views
{
    /// <summary>关于窗口：展示应用介绍、使用注意事项、开源地址。设置项（前缀/快捷方式恢复/全局默认路径）已移至「设置」窗口。</summary>
    public partial class AboutWindow : Window
    {
        public AboutWindow()
        {
            InitializeComponent();
            UpdateTitle();
            TxtChangelog.Document = MiniMarkdown.ToFlowDocument(ChangelogText, MarkdownTheme.FromTheme(ThemeManager.IsDark));
            ReloadAboutDocs();
            // 主题切换后 FlowDocument 里的颜色不会自动更新，需要按新配色重新渲染
            ThemeManager.ThemeChanged += OnThemeChanged;
            Loc.LanguageChanged += OnLanguageChanged;
            Closed += (_, _) =>
            {
                ThemeManager.ThemeChanged -= OnThemeChanged;
                Loc.LanguageChanged -= OnLanguageChanged;
            };
        }

        private void OnThemeChanged()
        {
            RenderChangelog();
            RenderDocs();
        }

        private void UpdateTitle()
        {
            // 用 UpdateChecker.CurrentVersion 而不是 Assembly.GetName().Version：
            // 程序集名 Version 在 -beta 后缀下会被 CLR 强制剥离，丢失预发布标记。
            var semVer = UpdateChecker.CurrentVersion;
            // 显示文案：1.2.1-beta → "1.2.1 测试版"；正式版 1.2.1 → "1.2.1"
            string shortVersion = semVer.IsStable
                ? $"{semVer.Major}.{semVer.Minor}.{semVer.Patch}"
                : $"{semVer.Major}.{semVer.Minor}.{semVer.Patch} {PreReleaseDisplayName(semVer.PreRelease)}";
            Title = Loc.T("L_About_TitleVersion", shortVersion);
            // 「基本信息」卡片里的版本行与标题保持一致
            TxtVersion.Text = Loc.T("L_About_Version", shortVersion);
        }

        /// <summary>把 -beta / -alpha / -rc 之类的预发布后缀渲染成当前语言的文案。</summary>
        private static string PreReleaseDisplayName(string pre)
        {
            if (string.IsNullOrWhiteSpace(pre)) return "";
            switch (pre.Trim().ToLowerInvariant())
            {
                case "alpha": return Loc.T("L_About_PreAlpha");
                case "beta": return Loc.T("L_About_PreBeta");
                case "rc": return Loc.T("L_About_PreRc");
                default: return pre.Trim();
            }
        }

        /// <summary>语言切换：重设窗口标题、更新记录与介绍/注意事项（缺失提示文案随语言变化）。</summary>
        private void OnLanguageChanged()
        {
            UpdateTitle();
            RenderChangelog();
            ReloadAboutDocs();
        }

        // ===== 应用介绍 / 使用注意事项：正文放在 resources\about.zh.md、about.en.md =====

        private string _introMd;
        private string _notesMd;

        /// <summary>切到「基本信息」或「使用注意事项」分区时重读文档，改完 Markdown 不需要重启程序。</summary>
        private void SectionNav_Checked(object sender, RoutedEventArgs e)
        {
            ReloadAboutDocs();
        }

        /// <summary>重读当前语言的关于文档，并按「## 小节」拆成介绍与注意事项两段。</summary>
        private void ReloadAboutDocs()
        {
            if (TxtIntro == null || TxtNotes == null) return; // 构造期 NavBasic 初始选中时控件尚未创建
            var sections = SplitSections(LoadAboutDoc());
            _introMd = sections.Count > 0 ? sections[0] : null;
            _notesMd = sections.Count > 1 ? sections[1] : null;
            RenderDocs();
        }

        private void RenderDocs()
        {
            if (TxtIntro == null || TxtNotes == null) return;
            var theme = MarkdownTheme.FromTheme(ThemeManager.IsDark);
            string missing = Loc.T("L_About_NoDoc", "resources\\" + (Loc.IsEnglish ? "about.en.md" : "about.zh.md"));
            TxtIntro.Document = BuildDoc(_introMd ?? missing, theme);
            TxtNotes.Document = BuildDoc(_notesMd ?? missing, theme);
        }

        /// <summary>
        /// 渲染 Markdown 为 FlowDocument——与「更新记录」同一套渲染方式，因此文本可选中复制。
        /// 顺带放宽行高与段距（渲染器默认值在关于页显得过密）。
        /// </summary>
        private static System.Windows.Documents.FlowDocument BuildDoc(string markdown, MarkdownTheme theme)
        {
            var doc = MiniMarkdown.ToFlowDocument(markdown, theme);
            foreach (var paragraph in doc.Blocks.OfType<System.Windows.Documents.Paragraph>().ToList())
            {
                paragraph.LineHeight = 20;
                paragraph.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;

                if (paragraph.Background != null)
                {
                    // 围栏代码块：四周留白，避免底色块贴住相邻文字
                    paragraph.Margin = new Thickness(paragraph.Margin.Left, 8, 6, 8);
                }
                else if (paragraph.TextIndent < 0)
                {
                    paragraph.Margin = new Thickness(paragraph.Margin.Left, 3, 0, 3);
                }
                else
                {
                    paragraph.Margin = new Thickness(paragraph.Margin.Left, 5, 0, 9);
                }
            }
            return doc;
        }

        /// <summary>读取当前语言的关于文档；英文缺失时回退中文，两者都没有则返回 null。</summary>
        private static string LoadAboutDoc()
        {
            string dir = Path.Combine(AppPaths.AppDir, "resources");
            string[] candidates = Loc.IsEnglish
                ? new[] { "about.en.md", "about.zh.md" }
                : new[] { "about.zh.md" };
            foreach (string name in candidates)
            {
                try
                {
                    string path = Path.Combine(dir, name);
                    if (File.Exists(path)) return File.ReadAllText(path);
                }
                catch
                {
                    // 单个文件读取失败时尝试下一个候选，不影响窗口其它内容
                }
            }
            return null;
        }

        /// <summary>按「## 小节标题」切分文档，返回各小节正文（不含标题行），顺序即文件中的顺序。</summary>
        private static System.Collections.Generic.List<string> SplitSections(string markdown)
        {
            var sections = new System.Collections.Generic.List<string>();
            if (string.IsNullOrEmpty(markdown)) return sections;

            var current = new StringBuilder();
            foreach (string raw in markdown.Replace("\r\n", "\n").Split('\n'))
            {
                if (raw.StartsWith("## "))
                {
                    string done = current.ToString().Trim();
                    if (done.Length > 0) sections.Add(done);
                    current.Clear();
                    continue;
                }
                current.AppendLine(raw);
            }

            string last = current.ToString().Trim();
            if (last.Length > 0) sections.Add(last);
            return sections;
        }

        /// <summary>把 Markdown 还原成纯文本（用于「分享」按钮复制的简介）。</summary>
        private static string ToPlainText(string markdown)
        {
            if (string.IsNullOrEmpty(markdown)) return string.Empty;
            var sb = new StringBuilder();
            foreach (var block in MiniMarkdown.Parse(markdown))
            {
                switch (block.Kind)
                {
                    case MarkdownBlockKind.Heading:
                        continue;
                    case MarkdownBlockKind.Bullet:
                        sb.AppendLine("• " + block.Text);
                        break;
                    case MarkdownBlockKind.Ordered:
                        sb.AppendLine(block.Level + ". " + block.Text);
                        break;
                    default:
                        sb.AppendLine(block.Text);
                        break;
                }
                sb.AppendLine();
            }
            return sb.ToString().TrimEnd();
        }

        private readonly string _changelogFile = LoadChangelog();

        /// <summary>更新记录正文；文件缺失时按当前语言显示提示。</summary>
        private string ChangelogText => _changelogFile ?? Loc.T("L_About_NoChangelog");

        /// <summary>按当前主题重新渲染更新记录。</summary>
        private void RenderChangelog()
        {
            TxtChangelog.Document = MiniMarkdown.ToFlowDocument(ChangelogText, MarkdownTheme.FromTheme(ThemeManager.IsDark));
        }

        /// <summary>读取随程序分发的更新记录文件（resources\changelog.txt）；不存在时返回 null。</summary>
        private static string LoadChangelog()
        {
            try
            {
                string path = Path.Combine(AppPaths.AppDir, "resources", "changelog.txt");
                if (File.Exists(path)) return File.ReadAllText(path);
            }
            catch
            {
                // 读取失败时按缺失处理，不影响关于窗口其他内容
            }
            return null;
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }

        // 版本号连击计次：2 秒内累计 5 次切换「测试案例」隐藏页
        private int _versionClicks;
        private DateTime _lastVersionClick = DateTime.MinValue;

        private async void TxtVersion_Click(object sender, MouseButtonEventArgs e)
        {
            var now = DateTime.Now;
            if ((now - _lastVersionClick).TotalSeconds > 2) _versionClicks = 0;
            _lastVersionClick = now;
            if (++_versionClicks < 5) return;

            _versionClicks = 0;
            DevFlags.ShowTestCases = !DevFlags.ShowTestCases;
            TxtTestHint.Text = Loc.T(DevFlags.ShowTestCases ? "L_About_TestOn" : "L_About_TestOff");
            TxtTestHint.Visibility = Visibility.Visible;
            await Task.Delay(2500);
            TxtTestHint.Visibility = Visibility.Collapsed;
        }

        private void Link_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            e.Handled = true;
        }

        private async void CopyChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string text) return;
            Clipboard.SetText(text);
            await ShowCopiedHint(btn);
        }

        /// <summary>
        /// 点击「检查更新」：查询 GitHub 最新 Release。有新版本时提供三条路径——
        /// 「是」后台下载安装包并一键安装，「否」打开浏览器下载页，「取消」稍后。
        /// </summary>
        private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            BtnCheckUpdate.IsEnabled = false;
            BtnCheckUpdate.Content = Loc.T("L_About_Checking");
            CheckUpdateProgress.IsIndeterminate = true;
            CheckUpdateProgress.Visibility = Visibility.Visible;
            try
            {
                var info = await UpdateChecker.FetchLatestAsync();
                if (info == null)
                {
                    QuietMessageBox.Show(Loc.T("L_About_NoRelease", UpdateChecker.ReleasesPageUrl),
                        Loc.T("L_About_CheckUpdate"), MessageBoxButton.OK, MessageKind.Info);
                    return;
                }

                if (info.Version == null)
                {
                    QuietMessageBox.Show(Loc.T("L_About_BadTag", info.Tag, UpdateChecker.ReleasesPageUrl),
                        Loc.T("L_About_CheckUpdate"), MessageBoxButton.OK, MessageKind.Info);
                    return;
                }

                var currentShort = UpdateChecker.CurrentVersion;

                if (info.Version > currentShort)
                {
                    string notes = string.IsNullOrWhiteSpace(info.Notes) ? Loc.T("L_About_NoNotes") : info.Notes.Trim();
                    if (notes.Length > 800) notes = notes.Substring(0, 800) + "…";
                    var result = QuietMessageBox.Show(this,
                        Loc.T("L_About_NewVersionAction", info.Tag, currentShort, notes),
                        Loc.T("L_About_CheckUpdate"), MessageBoxButton.YesNoCancel, MessageKind.Info);
                    if (result == MessageBoxResult.Yes)
                        await DownloadAndInstallAsync(info);
                    else if (result == MessageBoxResult.No)
                        OpenDownloadPage(info.PageUrl);
                }
                else
                {
                    QuietMessageBox.Show(Loc.T("L_About_UpToDate", currentShort),
                        Loc.T("L_About_CheckUpdate"), MessageBoxButton.OK, MessageKind.Info);
                }
            }
            catch (Exception)
            {
                QuietMessageBox.Show(Loc.T("L_About_CheckFailed", UpdateChecker.ReleasesPageUrl),
                    Loc.T("L_About_CheckUpdate"), MessageBoxButton.OK, MessageKind.Warning);
            }
            finally
            {
                CheckUpdateProgress.IsIndeterminate = true;
                CheckUpdateProgress.Visibility = Visibility.Collapsed;
                BtnCheckUpdate.Content = Loc.T("L_About_CheckUpdate");
                BtnCheckUpdate.IsEnabled = true;
            }
        }

        /// <summary>正在进行的安装包下载（供「取消下载」按钮中断）。</summary>
        private CancellationTokenSource _downloadCts;

        /// <summary>
        /// 后台下载安装包并显示进度；完成后询问是否立即安装（立即安装则启动安装包并退出管理器）。
        /// Release 里没有安装包资产时，保持原行为：提示原因并打开下载页。
        /// </summary>
        private async Task DownloadAndInstallAsync(UpdateInfo info)
        {
            if (info.Installer == null)
            {
                QuietMessageBox.Show(this, Loc.T("L_About_NoInstaller"), Loc.T("L_About_CheckUpdate"),
                    MessageBoxButton.OK, MessageKind.Warning);
                OpenDownloadPage(info.PageUrl);
                return;
            }

            BtnCheckUpdate.IsEnabled = false;
            BtnCheckUpdate.Content = Loc.T("L_About_Downloading", 0.0);
            CheckUpdateProgress.IsIndeterminate = false;
            CheckUpdateProgress.Value = 0;
            CheckUpdateProgress.Visibility = Visibility.Visible;
            BtnCancelDownload.IsEnabled = true;
            BtnCancelDownload.Visibility = Visibility.Visible;

            _downloadCts = new CancellationTokenSource();
            string path;
            try
            {
                var progress = new Progress<double>(percent =>
                {
                    CheckUpdateProgress.Value = percent;
                    BtnCheckUpdate.Content = Loc.T("L_About_Downloading", percent);
                });
                path = await UpdateDownloader.DownloadAsync(info.Installer, progress, _downloadCts.Token);
                Log.Info($"更新安装包已下载：{path}");
            }
            catch (OperationCanceledException)
            {
                QuietMessageBox.Show(this, Loc.T("L_About_DownloadCanceled"), Loc.T("L_About_CheckUpdate"),
                    MessageBoxButton.OK, MessageKind.Info);
                return;
            }
            catch (Exception ex)
            {
                Log.Warn($"下载更新安装包失败：{ex.Message}");
                QuietMessageBox.Show(this, Loc.T("L_About_DownloadFailed", ex.Message),
                    Loc.T("L_About_CheckUpdate"), MessageBoxButton.OK, MessageKind.Warning);
                return;
            }
            finally
            {
                _downloadCts?.Dispose();
                _downloadCts = null;
                BtnCancelDownload.Visibility = Visibility.Collapsed;
                CheckUpdateProgress.Visibility = Visibility.Collapsed;
            }

            bool installNow = QuietMessageBox.Show(this, Loc.T("L_About_InstallNow"),
                Loc.T("L_About_InstallTitle"), MessageBoxButton.YesNo, MessageKind.Question,
                MessageBoxResult.Yes) == MessageBoxResult.Yes;
            if (!installNow) return;

            try
            {
                // 安装包会自行关闭正在运行的管理器（Inno Setup 脚本按互斥量静默 taskkill）
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                Log.Warn($"启动安装包失败：{ex.Message}");
                QuietMessageBox.Show(this, Loc.T("L_About_InstallFailed", path, ex.Message),
                    Loc.T("L_About_InstallTitle"), MessageBoxButton.OK, MessageKind.Warning);
            }
        }

        /// <summary>取消正在进行的安装包下载。</summary>
        private void BtnCancelDownload_Click(object sender, RoutedEventArgs e)
        {
            BtnCancelDownload.IsEnabled = false;
            try { _downloadCts?.Cancel(); } catch { /* 已结束的下载忽略 */ }
        }

        /// <summary>用系统默认浏览器打开 Release 下载页。</summary>
        private static void OpenDownloadPage(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(string.IsNullOrWhiteSpace(url) ? UpdateChecker.ReleasesPageUrl : url)
                {
                    UseShellExecute = true
                });
            }
            catch
            {
                // 浏览器启动失败不影响窗口其余功能
            }
        }

        /// <summary>重看首次使用引导（I1）：首次启动时自动弹过一次，之后从「说明」页手动打开。</summary>
        private void BtnGuide_Click(object sender, RoutedEventArgs e)
        {
            new GuideWindow { Owner = this }.ShowDialog();
        }

        /// <summary>打开日志目录（原先在「设置」的日志卡片里）。</summary>
        private void BtnOpenLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogDir);
                Process.Start(new ProcessStartInfo(AppPaths.LogDir) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                QuietMessageBox.Show(this, ex.Message, Loc.T("L_About_OpenLogsFailed"), MessageBoxButton.OK, MessageKind.Warning);
            }
        }

        /// <summary>导出诊断包：日志 + config.json + 版本信息打包为 zip，便于用户反馈问题时一次性提供。</summary>
        private void BtnExportDiag_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = Loc.T("L_About_ExportDiagDlg"),
                Filter = "Zip (*.zip)|*.zip",
                FileName = $"PathwinderDiag-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
                DefaultExt = ".zip"
            };
            if (dlg.ShowDialog(this) != true) return;

            try
            {
                DiagnosticPackage.Export(dlg.FileName);
                Log.Info($"已导出诊断包：{dlg.FileName}");
                QuietMessageBox.Show(this, Loc.T("L_About_ExportDiagDone", dlg.FileName),
                    Loc.T("L_About_ExportDiag"), MessageBoxButton.OK, MessageKind.Success);
            }
            catch (Exception ex)
            {
                Log.Error($"导出诊断包失败：{dlg.FileName}：{ex.Message}");
                QuietMessageBox.Show(this, Loc.T("L_About_ExportDiagFailed", ex.Message),
                    Loc.T("L_About_ExportDiag"), MessageBoxButton.OK, MessageKind.Warning);
            }
        }

        private async void ShareButton_Click(object sender, RoutedEventArgs e)        {
            var sb = new StringBuilder();

            sb.AppendLine(ToPlainText(_introMd));
            sb.AppendLine();
            sb.AppendLine(Loc.T("L_About_DownloadLink", "https://github.com/Hexiaowen61/PathwinderMgt/releases"));

            Clipboard.SetText(sb.ToString());
            await ShowCopiedHint(ShareButton, Loc.T("L_About_CopiedShare"));
        }

        /// <summary>临时将按钮内容替换为提示文本，800ms 后恢复。</summary>
        private static async Task ShowCopiedHint(Button btn, string hint = null)
        {
            hint ??= Loc.T("L_About_Copied");
            var original = btn.Content;
            var originalEnabled = btn.IsEnabled;
            btn.IsEnabled = false;
            btn.Content = new TextBlock
            {
                Text = hint,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = PathwinderMgt.Services.ThemeManager.Brush("Success")
            };
            await Task.Delay(800);
            btn.Content = original;
            btn.IsEnabled = originalEnabled;
        }
    }
}
