using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using VdeStress.Common;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace VdeStress.Gui
{
    public partial class MainWindow : FluentWindow
    {
        private string _selectedMode = "run"; // run | diagnose | bisect
        private int _durationSec = 60;
        private int _warmupSec = 10;
        private int _windowSec = 10;
        private int _sampleMs = 1000;
        private bool _isDarkTheme = false;
        private bool _updatingNumbers = false;

        private readonly DispatcherTimer _pollTimer;
        private readonly List<(double ElapsedS, double PrivMiB, double WsMiB)> _liveSamples = new List<(double, double, double)>();
        private double _baselinePrivMiB = -1;

        private Process _activeProcess;
        private string _activeOutputBase;
        private string _latestRunDir;
        private string _activeSubTrialDir;
        private string _latestReportPath;

        private readonly List<Wpf.Ui.Controls.Button> _chips;

        public MainWindow()
        {
            InitializeComponent();
            _chips = new List<Wpf.Ui.Controls.Button> { Chip1m, Chip10m, Chip30m, Chip1h, Chip5h, Chip8h };

            InitializeDefaults();
            UpdateAdminBadge();
            SelectNavTab("run");
            SelectMode("run");
            ApplyDurationPreset(60, 10, 10);

            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _pollTimer.Tick += (s, e) => PollLiveStatus();

            AppendLog("已就绪！三步开跑：选择或拖入 .tolb 工程 → 选上方测试目的与时长快选 → 点击「开始测试」。");
            AppendLog("提示：跑完后可点击绿色「打开专业 HTML 报告」，或在左侧「历史报告中心」查看过往所有报告。");

            if (!string.IsNullOrEmpty(App.CapturePreviewDir))
            {
                ContentRendered += OnCapturePreviewRendered;
            }
        }

        private async void OnCapturePreviewRendered(object sender, EventArgs e)
        {
            ContentRendered -= OnCapturePreviewRendered;
            try
            {
                string dir = App.CapturePreviewDir;
                Directory.CreateDirectory(dir);
                // Seed a realistic synthetic sample curve for preview verification
                _liveSamples.Clear();
                for (int i = 0; i <= 60; i++)
                {
                    double priv = 2860 + (i % 15) * 4.5 + i * 0.65;
                    double ws = priv - 180 + (i % 7) * 5;
                    _liveSamples.Add((i * 10, priv, ws));
                }
                KpiStateVal.Text = "连续压测中";
                KpiStateSub.Text = "已运行 600s / 目标 28800s";
                RunProgressBar.Value = 28;
                KpiIterVal.Text = "624 轮";
                KpiIterSub.Text = "最近耗时：953.4 ms";
                KpiMemVal.Text = "2918.4 MiB";
                KpiMemSub.Text = "物理工作集：2742.1 MiB";
                KpiMemDelta.Text = "+14.2 M";
                KpiSysVal.Text = "1,284 句柄";
                KpiSysSub.Text = "整机 CPU：32.4%";
                RedrawLiveChart();

                await System.Threading.Tasks.Task.Delay(400);
                SaveVisualPng(System.IO.Path.Combine(dir, "01_workbench_light.png"));

                SelectNavTab("history");
                await System.Threading.Tasks.Task.Delay(350);
                SaveVisualPng(System.IO.Path.Combine(dir, "02_history_light.png"));

                SelectNavTab("settings");
                await System.Threading.Tasks.Task.Delay(350);
                SaveVisualPng(System.IO.Path.Combine(dir, "03_settings_light.png"));

                SelectNavTab("run");
                BtnThemeToggle_Click(this, new RoutedEventArgs());
                await System.Threading.Tasks.Task.Delay(450);
                SaveVisualPng(System.IO.Path.Combine(dir, "04_workbench_dark.png"));
            }
            catch { }
            finally
            {
                Close();
            }
        }

        private void SaveVisualPng(string path)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            int w = Math.Max(1, (int)Math.Round(ActualWidth * dpi.DpiScaleX));
            int h = Math.Max(1, (int)Math.Round(ActualHeight * dpi.DpiScaleY));
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            rtb.Render(this);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using (var fs = File.Create(path)) enc.Save(fs);
        }

        private void InitializeDefaults()
        {
            string defaultVde = Environment.GetEnvironmentVariable("INSWORKS_VDEROOT") ?? @"C:\Program Files\Insnex\InsWorks VDE";
            string defaultProj = System.IO.Path.Combine(defaultVde, @"Examples\ToolBlocks\2D_BlobInspection_Demo.tolb");
            if (!File.Exists(defaultProj)) defaultProj = "";
            string defaultOut = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "runs");
            try { defaultOut = System.IO.Path.GetFullPath(defaultOut); } catch { defaultOut = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runs"); }

            TxtVdeRoot.Text = defaultVde;
            TxtProjectPath.Text = defaultProj;
            TxtOutputRoot.Text = defaultOut;
            TxtRunLabel.Text = string.IsNullOrEmpty(defaultProj) ? "vde_run" : System.IO.Path.GetFileNameWithoutExtension(defaultProj);
            RefreshProjectSizeBadge();
        }

        private void UpdateAdminBadge()
        {
            bool isAdmin = Win32Native.IsAdministrator();
            if (isAdmin)
            {
                TitleAdminBadge.Appearance = ControlAppearance.Success;
                TitleAdminIcon.Symbol = SymbolRegular.ShieldCheckmark24;
                TitleAdminText.Text = "管理员模式 · 已解锁 C++ 调用栈";
                BtnElevateSidebar.Visibility = Visibility.Collapsed;
            }
            else
            {
                TitleAdminBadge.Appearance = ControlAppearance.Caution;
                TitleAdminIcon.Symbol = SymbolRegular.ShieldKeyhole24;
                TitleAdminText.Text = "普通用户模式";
                BtnElevateSidebar.Visibility = Visibility.Visible;
            }
        }

        // ==================== Theme & Navigation ====================

        private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
        {
            _isDarkTheme = !_isDarkTheme;
            ApplicationThemeManager.Apply(_isDarkTheme ? ApplicationTheme.Dark : ApplicationTheme.Light, WindowBackdropType.Mica, true);
            ThemeIcon.Symbol = _isDarkTheme ? SymbolRegular.WeatherSunny24 : SymbolRegular.WeatherMoon24;
            SelectMode(_selectedMode); // refresh accent borders
            RedrawLiveChart();
        }

        private void SelectNavTab(string tab)
        {
            PageRun.Visibility = tab == "run" ? Visibility.Visible : Visibility.Collapsed;
            PageHistory.Visibility = tab == "history" ? Visibility.Visible : Visibility.Collapsed;
            PageSettings.Visibility = tab == "settings" ? Visibility.Visible : Visibility.Collapsed;

            var accent = (Brush)TryFindResource("SystemAccentColorPrimaryBrush") ?? new SolidColorBrush(Color.FromRgb(47, 111, 237));
            var activeBg = (Brush)TryFindResource("SubtleFillColorSecondaryBrush") ?? Brushes.Transparent;

            NavRunBar.Background = tab == "run" ? accent : Brushes.Transparent;
            NavHistoryBar.Background = tab == "history" ? accent : Brushes.Transparent;
            NavSettingsBar.Background = tab == "settings" ? accent : Brushes.Transparent;

            NavRun.Background = tab == "run" ? activeBg : Brushes.Transparent;
            NavHistory.Background = tab == "history" ? activeBg : Brushes.Transparent;
            NavSettings.Background = tab == "settings" ? activeBg : Brushes.Transparent;

            if (tab == "history") RefreshHistoryList();
        }

        private void NavRun_Click(object sender, RoutedEventArgs e) => SelectNavTab("run");
        private void NavHistory_Click(object sender, RoutedEventArgs e) => SelectNavTab("history");
        private void NavSettings_Click(object sender, RoutedEventArgs e) => SelectNavTab("settings");

        // ==================== Mode Cards & Duration Chips ====================

        private void CardModeRun_Click(object sender, MouseButtonEventArgs e) => SelectMode("run");
        private void CardModeDiagnose_Click(object sender, MouseButtonEventArgs e) => SelectMode("diagnose");
        private void CardModeBisect_Click(object sender, MouseButtonEventArgs e) => SelectMode("bisect");

        private void SelectMode(string mode)
        {
            bool modeChanged = !string.Equals(_selectedMode, mode, StringComparison.OrdinalIgnoreCase);
            _selectedMode = mode;
            var accent = (Brush)TryFindResource("SystemAccentColorPrimaryBrush") ?? new SolidColorBrush(Color.FromRgb(47, 111, 237));
            var normalBorder = (Brush)TryFindResource("CardStrokeColorDefaultBrush") ?? Brushes.LightGray;
            var normalBg = (Brush)TryFindResource("CardBackgroundFillColorDefaultBrush") ?? Brushes.White;
            var activeBg = _isDarkTheme
                ? new SolidColorBrush(Color.FromArgb(40, 59, 130, 246))
                : new SolidColorBrush(Color.FromRgb(239, 246, 255));

            void StyleCard(Border card, bool active)
            {
                card.BorderBrush = active ? accent : normalBorder;
                card.BorderThickness = active ? new Thickness(2) : new Thickness(1);
                card.Background = active ? activeBg : normalBg;
            }

            StyleCard(CardModeRun, mode == "run");
            StyleCard(CardModeDiagnose, mode == "diagnose");
            StyleCard(CardModeBisect, mode == "bisect");

            // Adapt quick-pick duration chips to the selected mode so users can never accidentally pick 30m/5h per bisect step!
            ConfigureChipsForMode(mode);

            // Smart auto-scaling of duration only when user switches to a different mode
            if (modeChanged)
            {
                if (mode == "diagnose" && (_durationSec > 3600 || _durationSec == 180))
                    ApplyDurationPreset(1800, 180, 120);
                else if (mode == "bisect" && (_durationSec > 600 || _durationSec <= 60))
                    ApplyDurationPreset(180, 45, 30);
                else if (mode == "run" && _durationSec == 180)
                    ApplyDurationPreset(18000, 1200, 300);
            }

            UpdateSchemeAndGuardrail();
        }

        private void ConfigureChipsForMode(string mode)
        {
            if (mode == "bisect")
            {
                Chip1m.Content = "每步 1 分钟 (快测)";   Chip1m.Tag = "60,15,15";    Chip1m.Visibility = Visibility.Visible;
                Chip10m.Content = "每步 2 分钟 (较快)";  Chip10m.Tag = "120,30,20";  Chip10m.Visibility = Visibility.Visible;
                Chip30m.Content = "每步 3 分钟 (推荐)";  Chip30m.Tag = "180,45,30";  Chip30m.Visibility = Visibility.Visible;
                Chip1h.Content = "每步 5 分钟 (高精度)"; Chip1h.Tag = "300,60,30";   Chip1h.Visibility = Visibility.Visible;
                Chip5h.Content = "每步 10 分钟 (慢漏)";  Chip5h.Tag = "600,120,60";  Chip5h.Visibility = Visibility.Visible;
                Chip8h.Visibility = Visibility.Collapsed;
            }
            else
            {
                Chip1m.Content = "1 分钟冒烟";  Chip1m.Tag = "60,10,10";        Chip1m.Visibility = Visibility.Visible;
                Chip10m.Content = "10 分钟试跑"; Chip10m.Tag = "600,120,60";     Chip10m.Visibility = Visibility.Visible;
                Chip30m.Content = "30 分钟排查"; Chip30m.Tag = "1800,180,120";   Chip30m.Visibility = Visibility.Visible;
                Chip1h.Content = "1 小时测试";   Chip1h.Tag = "3600,600,180";    Chip1h.Visibility = Visibility.Visible;
                Chip5h.Content = "5 小时标准";   Chip5h.Tag = "18000,1200,300";  Chip5h.Visibility = Visibility.Visible;
                Chip8h.Content = "8 小时通宵";   Chip8h.Tag = "28800,1200,300";  Chip8h.Visibility = Visibility.Visible;
            }
            HighlightMatchingChip();
        }

        private void DurationChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Wpf.Ui.Controls.Button btn && btn.Tag is string tag)
            {
                var parts = tag.Split(',');
                if (parts.Length == 3 &&
                    int.TryParse(parts[0], out int dur) &&
                    int.TryParse(parts[1], out int warm) &&
                    int.TryParse(parts[2], out int win))
                {
                    ApplyDurationPreset(dur, warm, win);
                }
            }
        }

        private void ApplyDurationPreset(int durS, int warmS, int winS)
        {
            _durationSec = durS;
            _warmupSec = warmS;
            _windowSec = winS;

            _updatingNumbers = true;
            NumDuration.Value = durS;
            NumWarmup.Value = warmS;
            NumWindow.Value = winS;
            _updatingNumbers = false;

            HighlightMatchingChip();
            UpdateSchemeAndGuardrail();
        }

        private void AdvNumber_ValueChanged(object sender, NumberBoxValueChangedEventArgs args)
        {
            if (!IsLoaded || _updatingNumbers || _chips == null) return;
            if (NumDuration?.Value != null) _durationSec = Math.Max(5, (int)NumDuration.Value.Value);
            if (NumWarmup?.Value != null) _warmupSec = Math.Max(1, (int)NumWarmup.Value.Value);
            if (NumWindow?.Value != null) _windowSec = Math.Max(2, (int)NumWindow.Value.Value);
            if (NumSampleMs?.Value != null) _sampleMs = Math.Max(200, (int)NumSampleMs.Value.Value);
            HighlightMatchingChip();
            UpdateSchemeAndGuardrail();
        }

        private void HighlightMatchingChip()
        {
            foreach (var c in _chips)
            {
                bool match = false;
                if (c.Tag is string tag)
                {
                    var p = tag.Split(',');
                    if (p.Length >= 1 && int.TryParse(p[0], out int d) && d == _durationSec) match = true;
                }
                c.Appearance = match ? ControlAppearance.Primary : ControlAppearance.Secondary;
            }
        }

        private void UpdateSchemeAndGuardrail()
        {
            string durStr = FormatShortSec(_durationSec);
            string warmStr = FormatShortSec(_warmupSec);
            string winStr = FormatShortSec(_windowSec);

            TxtSchemeSummary.Text = _selectedMode == "bisect"
                ? $"每步二分排查 {durStr}（前 {warmStr} 预热）· 自动保留上游依赖"
                : $"总时长 {durStr} · 前 {warmStr} 预热不进趋势 · 每 {winStr} 取谷底 · 每 {_sampleMs / 1000.0:0.#}s 采样";

            bool isAdmin = Win32Native.IsAdministrator();
            if (_selectedMode == "bisect" && _durationSec > 600)
            {
                GuardInfoBar.Severity = InfoBarSeverity.Warning;
                GuardInfoBar.Title = "每步二分时长过长！";
                GuardInfoBar.Message = $"工具定位需要自动执行十余步二分，每步设 {durStr} 总耗时将超过 {(_durationSec * 14 / 3600.0):F1} 小时！建议点上方「每步 3 分钟 (推荐)」或「每步 5 分钟 (高精度)」。";
                GuardInfoBar.IsOpen = true;
            }
            else if (_selectedMode == "diagnose" && _durationSec > 3600)
            {
                GuardInfoBar.Severity = InfoBarSeverity.Warning;
                GuardInfoBar.Title = "深度追因不建议跑超过 1 小时";
                GuardInfoBar.Message = "ETW 会记录大量 C++ 原生调用栈导致日志体积很大。通宵 5~8 小时请切换至「标准连续压测」，查具体泄漏源跑 10~30 分钟即可。";
                GuardInfoBar.IsOpen = true;
            }
            else if (_selectedMode == "diagnose" && !isAdmin)
            {
                GuardInfoBar.Severity = InfoBarSeverity.Informational;
                GuardInfoBar.Title = "建议提权以获取 C++ 精确 DLL 调用栈";
                GuardInfoBar.Message = "当前为普通权限：仍可定位 C# 托管类与虚拟内存大类；点击左下角「以管理员重启」可解锁 ETW 原生 Heap/VirtualAlloc 函数调用栈。";
                GuardInfoBar.IsOpen = true;
            }
            else
            {
                GuardInfoBar.IsOpen = false;
            }
        }

        private static string FormatShortSec(int sec)
        {
            if (sec >= 3600 && sec % 3600 == 0) return $"{sec / 3600} 小时";
            if (sec >= 60 && sec % 60 == 0) return $"{sec / 60} 分钟";
            return $"{sec} 秒";
        }

        // ==================== File Pickers & Drag-Drop ====================

        private void OnWindowDragOver(object sender, System.Windows.DragEventArgs e)
        {
            if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            {
                var files = (string[])e.Data.GetData(System.Windows.DataFormats.FileDrop);
                if (files != null && files.Any(f => f.EndsWith(".tolb", StringComparison.OrdinalIgnoreCase)))
                {
                    e.Effects = System.Windows.DragDropEffects.Copy;
                    e.Handled = true;
                    return;
                }
            }
            e.Effects = System.Windows.DragDropEffects.None;
            e.Handled = true;
        }

        private void OnWindowDrop(object sender, System.Windows.DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
            var files = (string[])e.Data.GetData(System.Windows.DataFormats.FileDrop);
            string tolb = files?.FirstOrDefault(f => f.EndsWith(".tolb", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(tolb))
            {
                TxtProjectPath.Text = tolb;
                TxtRunLabel.Text = System.IO.Path.GetFileNameWithoutExtension(tolb);
                SelectNavTab("run");
                AppendLog($"[拖入工程] 已加载路径：{tolb}");
            }
        }

        private void TxtProjectPath_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded) return;
            RefreshProjectSizeBadge();
        }

        private void RefreshProjectSizeBadge()
        {
            string p = (TxtProjectPath.Text ?? "").Trim();
            if (!string.IsNullOrEmpty(p) && File.Exists(p))
            {
                double mb = new FileInfo(p).Length / (1024.0 * 1024.0);
                TxtFileSize.Text = mb >= 1024 ? $"{mb / 1024.0:F2} GB" : $"{mb:F2} MB";
                BadgeFileSize.Visibility = Visibility.Visible;
            }
            else
            {
                BadgeFileSize.Visibility = Visibility.Collapsed;
            }
        }

        private void BtnBrowseProject_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "VDE 算法工程 (*.tolb)|*.tolb|所有文件 (*.*)|*.*",
                Title = "选择 InsWorks VDE 工程文件"
            };
            string vdeEx = System.IO.Path.Combine(TxtVdeRoot.Text.Trim(), @"Examples\ToolBlocks");
            if (Directory.Exists(vdeEx)) dlg.InitialDirectory = vdeEx;
            if (dlg.ShowDialog(this) == true)
            {
                TxtProjectPath.Text = dlg.FileName;
                TxtRunLabel.Text = System.IO.Path.GetFileNameWithoutExtension(dlg.FileName);
            }
        }

        private void BtnBrowseOutput_Click(object sender, RoutedEventArgs e)
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = TxtOutputRoot.Text.Trim() })
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) TxtOutputRoot.Text = dlg.SelectedPath;
        }

        private void BtnBrowseVde_Click(object sender, RoutedEventArgs e)
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = TxtVdeRoot.Text.Trim() })
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) TxtVdeRoot.Text = dlg.SelectedPath;
        }

        // ==================== Execution & Live Monitoring ====================

        private void BtnPreflight_Click(object sender, RoutedEventArgs e) => StartCliAction("preflight");
        private void BtnStart_Click(object sender, RoutedEventArgs e) => StartCliAction(_selectedMode);
        private void BtnMockSelfTest_Click(object sender, RoutedEventArgs e) { SelectNavTab("run"); StartCliAction("verify-mock"); }
        private void BtnClearLog_Click(object sender, RoutedEventArgs e) => TxtLog.Clear();

        private string SelectedTarget() => CmbTarget.SelectedIndex == 1 ? "mock" : "vde";

        private void StartCliAction(string action)
        {
            if (_activeProcess != null && !_activeProcess.HasExited)
            {
                System.Windows.MessageBox.Show(this, "当前已有测试在运行，请等待完成或点击「优雅停止」。", "提示", System.Windows.MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string cliExe = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vde-stress.exe");
            if (!File.Exists(cliExe))
            {
                System.Windows.MessageBox.Show(this, "未找到同目录下的 vde-stress.exe！", "错误", System.Windows.MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            string target = SelectedTarget();
            string proj = TxtProjectPath.Text.Trim();
            string vdeRoot = TxtVdeRoot.Text.Trim();
            string outDir = TxtOutputRoot.Text.Trim();
            if (string.IsNullOrEmpty(outDir)) outDir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runs");
            Directory.CreateDirectory(outDir);

            string label = TxtRunLabel.Text.Trim();
            if (string.IsNullOrEmpty(label)) label = string.IsNullOrEmpty(proj) ? "vde_run" : System.IO.Path.GetFileNameWithoutExtension(proj);

            bool allowSide = SwAllowSideEffects.IsChecked == true;
            bool allowConc = SwAllowConcurrent.IsChecked == true;
            bool strictChild = SwStrictChildEx.IsChecked == true;
            string symPath = TxtSymbolPath.Text.Trim();

            string args;
            if (action == "verify-mock")
            {
                _activeOutputBase = System.IO.Path.Combine(outDir, "mock-verify");
                args = $"verify-mock --out \"{_activeOutputBase}\"";
            }
            else if (action == "preflight")
            {
                _activeOutputBase = outDir;
                args = $"preflight --target {target} --project \"{proj}\" --vde-root \"{vdeRoot}\"";
                if (allowSide) args += " --allow-side-effects";
            }
            else if (action == "bisect")
            {
                _activeOutputBase = outDir;
                args = $"bisect --target {target} --project \"{proj}\" --vde-root \"{vdeRoot}\" --label \"{label}\" --strategy auto --step-seconds {_durationSec} --warmup {_warmupSec} --out \"{outDir}\"";
                if (allowSide) args += " --allow-side-effects";
                if (allowConc) args += " --allow-concurrent";
                if (strictChild) args += " --strict-child-exception";
                if (!string.IsNullOrEmpty(symPath)) args += $" --symbol-path \"{symPath}\"";
            }
            else
            {
                _activeOutputBase = outDir;
                args = $"{action} --target {target} --project \"{proj}\" --vde-root \"{vdeRoot}\" --label \"{label}\" --duration {_durationSec} --warmup {_warmupSec} --window {_windowSec} --sample-ms {_sampleMs} --out \"{outDir}\"";
                if (allowSide) args += " --allow-side-effects";
                if (allowConc) args += " --allow-concurrent";
                if (strictChild) args += " --strict-child-exception";
                if (!string.IsNullOrEmpty(symPath)) args += $" --symbol-path \"{symPath}\"";
            }

            TxtLog.Clear();
            _latestRunDir = null;
            _activeSubTrialDir = null;
            _latestReportPath = null;
            _liveSamples.Clear();
            _baselinePrivMiB = -1;
            RedrawLiveChart();
            BtnOpenReport.IsEnabled = false;
            RunProgressBar.Value = 0;
            KpiMemDelta.Text = "";
            AppendLog($"> vde-stress.exe {args}");

            var psi = new ProcessStartInfo(cliExe, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true,
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
            };

            try
            {
                _activeProcess = new Process { StartInfo = psi, EnableRaisingEvents = true };
                _activeProcess.OutputDataReceived += (s, e) => { if (e.Data != null) Dispatcher.BeginInvoke(new Action(() => HandleCliLine(e.Data))); };
                _activeProcess.ErrorDataReceived += (s, e) => { if (e.Data != null) Dispatcher.BeginInvoke(new Action(() => HandleCliLine("[ERR] " + e.Data))); };
                _activeProcess.Exited += (s, e) => Dispatcher.BeginInvoke(new Action(OnCliExited));

                _activeProcess.Start();
                _activeProcess.BeginOutputReadLine();
                _activeProcess.BeginErrorReadLine();

                SetRunningUi(true);
                KpiStateVal.Text = "正在启动...";
                KpiStateSub.Text = "保护工程副本并初始化运行时";
                _pollTimer.Start();
            }
            catch (Exception ex)
            {
                AppendLog("启动失败: " + ex.Message);
                SetRunningUi(false);
            }
        }

        private void HandleCliLine(string line)
        {
            AppendLog(line);
            if (line.StartsWith("[完成] 结果目录:", StringComparison.Ordinal))
            {
                string dir = line.Substring("[完成] 结果目录:".Length).Trim();
                if (dir.IndexOf("\\t\\", StringComparison.OrdinalIgnoreCase) < 0)
                    _latestRunDir = dir;
            }
            else if (line.StartsWith("[报告] HTML:", StringComparison.Ordinal))
            {
                string p = line.Substring("[报告] HTML:".Length).Trim();
                if (p.IndexOf("\\t\\", StringComparison.OrdinalIgnoreCase) < 0 && File.Exists(p))
                {
                    _latestReportPath = p;
                    BtnOpenReport.IsEnabled = true;
                }
            }
            else if (line.StartsWith("[报告]", StringComparison.Ordinal))
            {
                string p = line.Substring("[报告]".Length).Trim();
                if (p.IndexOf("\\t\\", StringComparison.OrdinalIgnoreCase) < 0 && p.EndsWith(".html", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
                {
                    _latestReportPath = p;
                    BtnOpenReport.IsEnabled = true;
                }
            }
        }

        private void OnCliExited()
        {
            _pollTimer.Stop();
            int rc = -1;
            try { rc = _activeProcess != null ? _activeProcess.ExitCode : -1; } catch { }
            SetRunningUi(false);
            RunProgressBar.Value = 100;

            string rcDesc;
            switch (rc)
            {
                case 0: rcDesc = "正常通过 (0)"; break;
                case 1: rcDesc = "有关注项 (1)"; break;
                case 2: rcDesc = "检出异常 (2)"; break;
                case 3: rcDesc = "预检阻断 (3)"; break;
                case 4: rcDesc = "已优雅停止 (4)"; break;
                case 5: rcDesc = "看门狗强杀 (5)"; break;
                case 10: rcDesc = "归因完成 (10)"; break;
                case 11: rcDesc = "部分归因 (11)"; break;
                default: rcDesc = $"已结束 ({rc})"; break;
            }
            KpiStateVal.Text = rcDesc;
            KpiStateSub.Text = !string.IsNullOrEmpty(_latestReportPath) ? "报告已就绪，点击绿色按钮查看" : "请展开下方日志查看详情";
            AppendLog($"=== 任务结束：{rcDesc} ===");

            if (!string.IsNullOrEmpty(_latestReportPath) && File.Exists(_latestReportPath))
                BtnOpenReport.IsEnabled = true;
        }

        private void PollLiveStatus()
        {
            if (string.IsNullOrEmpty(_activeOutputBase) || !Directory.Exists(_activeOutputBase)) return;
            try
            {
                var latest = new DirectoryInfo(_activeOutputBase)
                    .GetDirectories()
                    .OrderByDescending(d => d.LastWriteTimeUtc)
                    .FirstOrDefault();
                if (latest == null) return;
                _latestRunDir = latest.FullName;

                string bisectBanner = "";
                string bisectProgPath = System.IO.Path.Combine(latest.FullName, "bisect-progress.json");
                if (File.Exists(bisectProgPath))
                {
                    try
                    {
                        var bp = JObject.Parse(File.ReadAllText(bisectProgPath, Encoding.UTF8));
                        int stepIdx = bp["step_index"] != null ? (int)bp["step_index"] : 0;
                        string stepLbl = (string)bp["step_label"] ?? "";
                        bisectBanner = stepIdx > 0 ? $"步{stepIdx} · {stepLbl}" : stepLbl;
                    }
                    catch { }
                }

                // Locate live status.json either at run root (Mode A/B) OR inside newest Mode C sub-trial (\t\<trial>\status.json)
                string statusPath = System.IO.Path.Combine(latest.FullName, "status.json");
                string activeTrialDir = latest.FullName;
                if (!File.Exists(statusPath))
                {
                    string trialsRoot = System.IO.Path.Combine(latest.FullName, "t");
                    if (Directory.Exists(trialsRoot))
                    {
                        var newestTrial = new DirectoryInfo(trialsRoot)
                            .GetDirectories()
                            .OrderByDescending(d => d.LastWriteTimeUtc)
                            .FirstOrDefault();
                        if (newestTrial != null)
                        {
                            activeTrialDir = newestTrial.FullName;
                            statusPath = System.IO.Path.Combine(newestTrial.FullName, "status.json");
                        }
                    }
                }

                if (!string.Equals(_activeSubTrialDir, activeTrialDir, StringComparison.OrdinalIgnoreCase))
                {
                    _activeSubTrialDir = activeTrialDir;
                    _liveSamples.Clear();
                    _baselinePrivMiB = -1;
                }

                if (!File.Exists(statusPath))
                {
                    if (!string.IsNullOrEmpty(bisectBanner))
                    {
                        KpiStateVal.Text = bisectBanner;
                        KpiStateSub.Text = "正在复制副本并加载 VDE 工程...";
                    }
                    return;
                }

                var jo = JObject.Parse(File.ReadAllText(statusPath, Encoding.UTF8));

                string rawState = (string)jo["state"] ?? "";
                string friendlyState = rawState == "Running" ? "连续压测中"
                    : (rawState == "Loading" ? "加载工程中..."
                    : (rawState == "PostAttribution" ? "自动拆账中..." : rawState));

                double elapsedS = jo["elapsed_s"] != null ? (double)jo["elapsed_s"] : 0;
                double privMiB = jo["private_mib"] != null ? (double)jo["private_mib"] : 0;
                double wsMiB = jo["working_set_mib"] != null ? (double)jo["working_set_mib"] : 0;
                int iter = jo["iteration"] != null ? (int)jo["iteration"] : 0;

                int pct = _durationSec > 0 ? Math.Max(0, Math.Min(99, (int)(elapsedS * 100.0 / _durationSec))) : 0;
                RunProgressBar.Value = pct;
                KpiStateVal.Text = string.IsNullOrEmpty(bisectBanner) ? friendlyState : $"{bisectBanner}";
                KpiStateSub.Text = string.IsNullOrEmpty(bisectBanner)
                    ? $"已运行 {elapsedS:F0}s / 目标 {_durationSec}s"
                    : $"{friendlyState} · 本步 {elapsedS:F0}s / {_durationSec}s";
                KpiIterVal.Text = $"{iter:N0} 轮";
                KpiIterSub.Text = $"最近耗时：{jo["last_elapsed_ms"]} ms";
                KpiMemVal.Text = $"{privMiB:F1} MiB";
                KpiMemSub.Text = $"物理工作集：{wsMiB:F1} MiB";
                KpiSysVal.Text = $"{jo["handles"]} 句柄";
                KpiSysSub.Text = $"整机 CPU：{jo["sys_cpu_pct"]}%";

                if (privMiB > 0)
                {
                    if (_baselinePrivMiB < 0 && iter >= 1) _baselinePrivMiB = privMiB;
                    if (_baselinePrivMiB > 0)
                    {
                        double delta = privMiB - _baselinePrivMiB;
                        KpiMemDelta.Text = delta.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " M";
                        KpiMemDelta.Foreground = delta > 20 ? new SolidColorBrush(Color.FromRgb(220, 38, 38)) : new SolidColorBrush(Color.FromRgb(5, 150, 105));
                    }
                    if (_liveSamples.Count == 0 || Math.Abs(_liveSamples[_liveSamples.Count - 1].ElapsedS - elapsedS) > 0.2)
                    {
                        _liveSamples.Add((elapsedS, privMiB, wsMiB));
                        if (_liveSamples.Count > 360) _liveSamples.RemoveAt(0);
                        RedrawLiveChart();
                    }
                }
            }
            catch { }
        }

        // ==================== Live WPF Vector Sparkline Chart ====================

        private void LiveChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawLiveChart();

        private void RedrawLiveChart()
        {
            if (LiveChartCanvas == null) return;
            LiveChartCanvas.Children.Clear();
            double w = LiveChartCanvas.ActualWidth;
            double h = LiveChartCanvas.ActualHeight;
            if (w < 40 || h < 40) return;

            if (_liveSamples.Count < 2)
            {
                TxtChartRange.Text = "等待采样数据...";
                var hint = new System.Windows.Controls.TextBlock
                {
                    Text = "开始压测后，此处每秒实时绘制进程独占内存与物理内存曲线",
                    FontSize = 12,
                    Foreground = (Brush)TryFindResource("TextFillColorTertiaryBrush") ?? Brushes.Gray
                };
                Canvas.SetLeft(hint, 16);
                Canvas.SetTop(hint, h / 2 - 10);
                LiveChartCanvas.Children.Add(hint);
                return;
            }

            double padL = 52, padR = 14, padT = 12, padB = 18;
            double minX = _liveSamples[0].ElapsedS;
            double maxX = Math.Max(minX + 1, _liveSamples[_liveSamples.Count - 1].ElapsedS);
            double minY = Math.Min(_liveSamples.Min(p => p.PrivMiB), _liveSamples.Min(p => p.WsMiB));
            double maxY = Math.Max(_liveSamples.Max(p => p.PrivMiB), _liveSamples.Max(p => p.WsMiB));
            double spanY = Math.Max(4.0, maxY - minY);
            minY = Math.Max(0, minY - spanY * 0.12);
            maxY += spanY * 0.12;

            TxtChartRange.Text = $"范围：{minY:F0} ~ {maxY:F0} MiB（最新 {_liveSamples[_liveSamples.Count - 1].PrivMiB:F1} MiB）";

            double Mx(double x) => padL + (x - minX) / (maxX - minX) * (w - padL - padR);
            double My(double y) => h - padB - (y - minY) / (maxY - minY) * (h - padT - padB);

            var gridBrush = _isDarkTheme ? new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)) : new SolidColorBrush(Color.FromArgb(30, 0, 0, 0));
            var lblBrush = (Brush)TryFindResource("TextFillColorTertiaryBrush") ?? Brushes.Gray;

            // Horizontal grid lines
            for (int i = 0; i <= 3; i++)
            {
                double val = minY + (maxY - minY) * i / 3.0;
                double y = My(val);
                LiveChartCanvas.Children.Add(new Line { X1 = padL, Y1 = y, X2 = w - padR, Y2 = y, Stroke = gridBrush, StrokeThickness = 1 });
                var tb = new System.Windows.Controls.TextBlock { Text = $"{val:F0}M", FontSize = 10.5, Foreground = lblBrush };
                Canvas.SetLeft(tb, 6);
                Canvas.SetTop(tb, y - 7);
                LiveChartCanvas.Children.Add(tb);
            }

            // Working set subtle line
            var wsPoly = new Polyline { Stroke = new SolidColorBrush(Color.FromRgb(148, 163, 184)), StrokeThickness = 1.4 };
            foreach (var p in _liveSamples) wsPoly.Points.Add(new Point(Mx(p.ElapsedS), My(p.WsMiB)));
            LiveChartCanvas.Children.Add(wsPoly);

            // PrivateBytes gradient area + crisp line
            var areaGeom = new StreamGeometry();
            using (var ctx = areaGeom.Open())
            {
                ctx.BeginFigure(new Point(Mx(_liveSamples[0].ElapsedS), h - padB), isFilled: true, isClosed: true);
                foreach (var p in _liveSamples) ctx.LineTo(new Point(Mx(p.ElapsedS), My(p.PrivMiB)), isStroked: false, isSmoothJoin: true);
                ctx.LineTo(new Point(Mx(_liveSamples[_liveSamples.Count - 1].ElapsedS), h - padB), isStroked: false, isSmoothJoin: false);
            }
            areaGeom.Freeze();
            var grad = new LinearGradientBrush(Color.FromArgb(75, 47, 111, 237), Color.FromArgb(5, 47, 111, 237), 90);
            LiveChartCanvas.Children.Add(new System.Windows.Shapes.Path { Data = areaGeom, Fill = grad });

            var privPoly = new Polyline { Stroke = new SolidColorBrush(Color.FromRgb(47, 111, 237)), StrokeThickness = 2.2 };
            foreach (var p in _liveSamples) privPoly.Points.Add(new Point(Mx(p.ElapsedS), My(p.PrivMiB)));
            LiveChartCanvas.Children.Add(privPoly);

            // Latest point indicator dot
            var last = _liveSamples[_liveSamples.Count - 1];
            var dot = new Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(Color.FromRgb(47, 111, 237)), Stroke = Brushes.White, StrokeThickness = 1.5 };
            Canvas.SetLeft(dot, Mx(last.ElapsedS) - 3.5);
            Canvas.SetTop(dot, My(last.PrivMiB) - 3.5);
            LiveChartCanvas.Children.Add(dot);
        }

        // ==================== History Reports Center ====================

        private void BtnRefreshHistory_Click(object sender, RoutedEventArgs e) => RefreshHistoryList();

        private void BtnOpenOutputRoot_Click(object sender, RoutedEventArgs e)
        {
            string root = TxtOutputRoot.Text.Trim();
            if (Directory.Exists(root)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{root}\"") { UseShellExecute = true });
        }

        private void RefreshHistoryList()
        {
            HistoryListPanel.Children.Clear();
            string outRoot = TxtOutputRoot.Text.Trim();
            TxtHistoryRootInfo.Text = $"扫描目录：{outRoot}";
            if (string.IsNullOrEmpty(outRoot) || !Directory.Exists(outRoot))
            {
                HistoryListPanel.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = "结果目录尚不存在，请先运行一次压测或归因。",
                    Foreground = (Brush)TryFindResource("TextFillColorSecondaryBrush") ?? Brushes.Gray,
                    Margin = new Thickness(8)
                });
                return;
            }

            var summaries = new List<FileInfo>();
            try
            {
                foreach (var f in Directory.GetFiles(outRoot, "summary.json", SearchOption.AllDirectories))
                {
                    if (!f.EndsWith(System.IO.Path.Combine("analysis", "summary.json"), StringComparison.OrdinalIgnoreCase)) continue;
                    // Skip inner bisect trial folders (\t\) so History Center shows clean top-level sessions only
                    if (f.IndexOf("\\t\\", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    summaries.Add(new FileInfo(f));
                }
            }
            catch { }

            if (summaries.Count == 0)
            {
                HistoryListPanel.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = "当前目录下暂无历史报告。运行测试后会自动出现在这里。",
                    Foreground = (Brush)TryFindResource("TextFillColorSecondaryBrush") ?? Brushes.Gray,
                    Margin = new Thickness(8)
                });
                return;
            }

            foreach (var fi in summaries.OrderByDescending(f => f.LastWriteTimeUtc).Take(40))
            {
                try
                {
                    var jo = JObject.Parse(File.ReadAllText(fi.FullName, Encoding.UTF8));
                    string runDir = fi.Directory.Parent.FullName;
                    string folderName = fi.Directory.Parent.Name;
                    string htmlPath = System.IO.Path.Combine(fi.DirectoryName, "report.html");
                    string mode = (string)jo["Mode"] ?? "";
                    int rc = jo["RecommendedExitCode"] != null ? (int)jo["RecommendedExitCode"] : -1;
                    int runs = jo["TotalRuns"] != null ? (int)jo["TotalRuns"] : 0;
                    double durS = jo["ActualDurationSeconds"] != null ? (double)jo["ActualDurationSeconds"] : 0;
                    double slope = jo["HacSlopeMiBPerHour"] != null ? (double)jo["HacSlopeMiBPerHour"] : 0;
                    double p50Mem = jo["SteadyP50PrivateMiB"] != null ? (double)jo["SteadyP50PrivateMiB"] : 0;

                    var rowBorder = new Border
                    {
                        Background = (Brush)TryFindResource("ControlFillColorDefaultBrush") ?? Brushes.White,
                        BorderBrush = (Brush)TryFindResource("CardStrokeColorDefaultBrush") ?? Brushes.LightGray,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(14, 10, 14, 10),
                        Margin = new Thickness(0, 0, 0, 8)
                    };

                    var grid = new Grid();
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var left = new StackPanel();
                    var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
                    var badge = new Badge
                    {
                        Appearance = rc == 0 ? ControlAppearance.Success : (rc == 1 || rc == 11 ? ControlAppearance.Caution : (rc == 10 ? ControlAppearance.Info : ControlAppearance.Danger)),
                        Padding = new Thickness(7, 2, 7, 2),
                        Margin = new Thickness(0, 0, 8, 0),
                        Content = new System.Windows.Controls.TextBlock
                        {
                            Text = rc == 0 ? "通过" : (rc == 1 ? "关注" : (rc == 10 ? "已归因" : (rc == 11 ? "部分归因" : $"告警({rc})"))),
                            FontSize = 11,
                            FontWeight = FontWeights.SemiBold
                        }
                    };
                    titleRow.Children.Add(badge);
                    titleRow.Children.Add(new System.Windows.Controls.TextBlock
                    {
                        Text = folderName,
                        FontSize = 13.5,
                        FontWeight = FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center
                    });

                    left.Children.Add(titleRow);
                    left.Children.Add(new System.Windows.Controls.TextBlock
                    {
                        Text = $"模式：{mode}  |  {runs:N0} 轮（{durS:F1}s）  |  独占内存 P50：{p50Mem:F1} MiB  |  斜率：{slope:+0.00;-0.00;0.00} MiB/h  |  {fi.LastWriteTime:yyyy-MM-dd HH:mm}",
                        FontSize = 11.8,
                        Foreground = (Brush)TryFindResource("TextFillColorSecondaryBrush") ?? Brushes.Gray,
                        Margin = new Thickness(0, 4, 0, 0)
                    });
                    Grid.SetColumn(left, 0);
                    grid.Children.Add(left);

                    var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    var btnOpen = new Wpf.Ui.Controls.Button
                    {
                        Appearance = ControlAppearance.Primary,
                        Height = 30,
                        Padding = new Thickness(12, 0, 12, 0),
                        Margin = new Thickness(0, 0, 6, 0),
                        Content = "打开 HTML 报告",
                        IsEnabled = File.Exists(htmlPath)
                    };
                    btnOpen.Click += (s, e) => { if (File.Exists(htmlPath)) Process.Start(new ProcessStartInfo(htmlPath) { UseShellExecute = true }); };

                    var btnReanalyze = new Wpf.Ui.Controls.Button
                    {
                        Appearance = ControlAppearance.Secondary,
                        Height = 30,
                        Padding = new Thickness(10, 0, 10, 0),
                        Margin = new Thickness(0, 0, 6, 0),
                        Content = "刷新报告",
                        ToolTip = "使用最新版分析器离线重算此目录报告（不重跑 VDE）"
                    };
                    btnReanalyze.Click += (s, e) => ReanalyzeRunDir(runDir, htmlPath);

                    var btnDir = new Wpf.Ui.Controls.Button
                    {
                        Appearance = ControlAppearance.Transparent,
                        Height = 30,
                        Padding = new Thickness(8, 0, 8, 0),
                        Icon = new SymbolIcon(SymbolRegular.FolderOpen24),
                        ToolTip = "打开目录"
                    };
                    btnDir.Click += (s, e) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{runDir}\"") { UseShellExecute = true });

                    right.Children.Add(btnOpen);
                    right.Children.Add(btnReanalyze);
                    right.Children.Add(btnDir);
                    Grid.SetColumn(right, 1);
                    grid.Children.Add(right);

                    rowBorder.Child = grid;
                    HistoryListPanel.Children.Add(rowBorder);
                }
                catch { }
            }
        }

        private void ReanalyzeRunDir(string runDir, string htmlPath)
        {
            string cliExe = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vde-stress.exe");
            if (!File.Exists(cliExe)) return;
            try
            {
                var p = Process.Start(new ProcessStartInfo(cliExe, $"analyze --run-dir \"{runDir}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                p?.WaitForExit(15000);
                RefreshHistoryList();
                if (File.Exists(htmlPath)) Process.Start(new ProcessStartInfo(htmlPath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, "重算失败: " + ex.Message, "错误", System.Windows.MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // ==================== Controls & Helpers ====================

        private void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_latestRunDir) || !Directory.Exists(_latestRunDir))
            {
                try { if (_activeProcess != null && !_activeProcess.HasExited) Win32Native.KillProcessTree(_activeProcess.Id); } catch { }
                return;
            }
            string cliExe = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vde-stress.exe");
            try
            {
                // Signal Mode C bisect loop to stop after current sub-trial cleanly
                try { File.WriteAllText(System.IO.Path.Combine(_latestRunDir, "stop.flag"), DateTime.UtcNow.ToString("o")); } catch { }

                // Locate actual active run folder containing control-meta.json (root for Mode A/B, or newest \t\<trial> for Mode C)
                string targetStopDir = _latestRunDir;
                if (!File.Exists(System.IO.Path.Combine(targetStopDir, "control-meta.json")))
                {
                    string trialsRoot = System.IO.Path.Combine(_latestRunDir, "t");
                    if (Directory.Exists(trialsRoot))
                    {
                        var newest = new DirectoryInfo(trialsRoot)
                            .GetDirectories()
                            .OrderByDescending(d => d.LastWriteTimeUtc)
                            .FirstOrDefault(d => File.Exists(System.IO.Path.Combine(d.FullName, "control-meta.json")));
                        if (newest != null) targetStopDir = newest.FullName;
                    }
                }

                if (File.Exists(System.IO.Path.Combine(targetStopDir, "control-meta.json")))
                {
                    AppendLog("正在发送优雅停止信号（等待当前轮结束并自动保存已有报告）...");
                    var p = Process.Start(new ProcessStartInfo(cliExe, $"stop --run-dir \"{targetStopDir}\"") { UseShellExecute = false, CreateNoWindow = true });
                    p?.WaitForExit(3000);
                }
                else
                {
                    AppendLog("当前尚处于工程预检/复制阶段，正在中止进程树...");
                    try { if (_activeProcess != null && !_activeProcess.HasExited) Win32Native.KillProcessTree(_activeProcess.Id); } catch { }
                }
            }
            catch (Exception ex) { AppendLog("停止失败: " + ex.Message); }
        }

        private void BtnOpenReport_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(_latestReportPath) && File.Exists(_latestReportPath))
                Process.Start(new ProcessStartInfo(_latestReportPath) { UseShellExecute = true });
            else if (!string.IsNullOrEmpty(_latestRunDir))
            {
                string p = System.IO.Path.Combine(_latestRunDir, "analysis", "report.html");
                if (File.Exists(p)) Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
            }
        }

        private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            string dir = !string.IsNullOrEmpty(_latestRunDir) && Directory.Exists(_latestRunDir) ? _latestRunDir : TxtOutputRoot.Text.Trim();
            if (Directory.Exists(dir)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }

        private void BtnElevate_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
                Close();
            }
            catch (Exception ex) { AppendLog("提权重启已取消: " + ex.Message); }
        }

        private void SetRunningUi(bool running)
        {
            BtnStart.IsEnabled = !running;
            BtnPreflight.IsEnabled = !running;
            BtnMockSelfTest.IsEnabled = !running;
            BtnStop.IsEnabled = running;
            RunSpinner.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AppendLog(string line)
        {
            if (TxtLog.Text.Length > 200000) TxtLog.Clear();
            TxtLog.AppendText(line + Environment.NewLine);
            TxtLog.ScrollToEnd();
            if (TxtLastLogPreview != null && !string.IsNullOrWhiteSpace(line))
                TxtLastLogPreview.Text = line.Trim();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_activeProcess != null && !_activeProcess.HasExited)
            {
                var ans = System.Windows.MessageBox.Show(this, "压测仍在运行中，关闭窗口前建议先点「优雅停止」以保留完整报告。确认强制退出吗？", "确认退出", System.Windows.MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (ans == System.Windows.MessageBoxResult.No) { e.Cancel = true; return; }
                try { Win32Native.KillProcessTree(_activeProcess.Id); } catch { }
            }
            base.OnClosing(e);
        }
    }
}
