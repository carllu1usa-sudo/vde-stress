using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using VdeStress.Common;
using Wpf.Ui.Controls;
using MessageBox = Wpf.Ui.Controls.MessageBox;
using MessageBoxResult = Wpf.Ui.Controls.MessageBoxResult;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = Wpf.Ui.Controls.TextBox;

namespace VdeStress.Gui
{
    /// <summary>Navigation, set-up page and settings. The live run is in MainWindow.Run.cs, the history in MainWindow.History.cs.</summary>
    public partial class MainWindow : FluentWindow
    {
        private static readonly Dictionary<string, RunLength[]> Presets =
            RunModes.All.ToDictionary(m => m, m => RunPlanAdvisor.FixedDurations(m).Select(d => RunLength.For(m, d)).ToArray());

        private readonly GuiSettings _cfg;
        private readonly bool _preview = !string.IsNullOrEmpty(App.CapturePreviewDir);
        private readonly bool _isAdmin = string.IsNullOrEmpty(App.CapturePreviewDir) && Win32Native.IsAdministrator();
        private bool _loading = true;
        private bool _closeConfirmed;

        public MainWindow()
        {
            _cfg = _preview ? new GuiSettings { VdeRoot = @"C:\Program Files\Insnex\InsWorks VDE", OutputRoot = @"D:\vde-stress\runs" } : GuiSettings.Load();
            Theme.Apply(_cfg.DarkTheme);
            InitializeComponent();
            Chart.Series = _series;
            BuildSettingsPage();
            _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _poll.Tick += (s, e) => PollRun();

            TxtProject.Text = _cfg.ProjectPath;
            ModeOption(_cfg.Mode).IsChecked = true;
            SelectUiScenario(_cfg.UiScenario);
            NumUiCycles.Value = Math.Max(1, _cfg.UiCycles);
            SelectSweepScope(_cfg.SweepScope);
            NumSweepRepeat.Value = Math.Max(1, _cfg.SweepRepeat);
            LoadPlan();
            _loading = false;
            RefreshChrome();
            RefreshSetup();
            ShowPage();

            if (_preview) ContentRendered += async (s, e) => await CapturePreviewAsync();
            else Loaded += (s, e) => ReattachIfNeeded();
        }

        // ---------------------------------------------------------------- navigation

        private void Tab_Checked(object sender, RoutedEventArgs e)
        {
            if (!_loading) ShowPage();
        }

        private void ShowPage()
        {
            bool run = TabRun.IsChecked == true;
            PageSetup.Visibility = Show(run && !_showLive);
            PageLive.Visibility = Show(run && _showLive);
            PageQueue.Visibility = Show(TabQueue.IsChecked == true);
            PageHistory.Visibility = Show(TabHistory.IsChecked == true);
            if (TabQueue.IsChecked == true) RefreshQueue();
            PageSettings.Visibility = Show(TabSettings.IsChecked == true);
            if (TabHistory.IsChecked == true) RefreshHistory();
            if (run && !_showLive) RefreshSetup();
        }

        private static Visibility Show(bool v) => v ? Visibility.Visible : Visibility.Collapsed;

        private void BtnTheme_Click(object sender, RoutedEventArgs e)
        {
            _cfg.DarkTheme = !_cfg.DarkTheme;
            SaveSettings();
            Theme.Apply(_cfg.DarkTheme);
            RefreshChrome();
            Chart.InvalidateVisual();
        }

        private void RefreshChrome()
        {
            BtnTheme.Content = _cfg.DarkTheme ? "浅色" : "深色";
            TxtAdmin.Text = _isAdmin ? "管理员" : "普通权限";
            TxtAdmin.ToolTip = _isAdmin ? "追因时可以采集 C++ 调用栈" : "追因时采集不到 C++ 调用栈，其他功能不受影响";
        }

        private void SaveSettings()
        {
            if (!_preview) _cfg.Save();
        }

        // ---------------------------------------------------------------- set-up page

        private RadioButton ModeOption(string mode) =>
            mode == "diagnose" ? OptDiagnose
            : mode == "bisect" ? OptBisect
            : mode == "reload-cycle" ? OptReload
            : mode == "display-ab" ? OptDisplayAb
            : mode == "ui-test" ? OptUiTest
            : mode == "editor-sweep" ? OptEditorSweep
            : OptRun;

        private void SelectUiScenario(string scenario)
        {
            string want = string.IsNullOrWhiteSpace(scenario) ? "smoke" : scenario;
            for (int i = 0; i < CmbUiScenario.Items.Count; i++)
            {
                if (CmbUiScenario.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag as string, want, StringComparison.OrdinalIgnoreCase))
                {
                    CmbUiScenario.SelectedIndex = i;
                    return;
                }
            }
            if (CmbUiScenario.Items.Count > 0) CmbUiScenario.SelectedIndex = 0;
        }

        private void CmbUiScenario_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            if (CmbUiScenario.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
            {
                _cfg.UiScenario = tag;
                SaveSettings();
                RefreshSetup();
            }
        }

        private void NumUiCycles_ValueChanged(object sender, NumberBoxValueChangedEventArgs e)
        {
            if (_loading || NumUiCycles.Value == null) return;
            _cfg.UiCycles = Math.Max(1, (int)NumUiCycles.Value.Value);
            SaveSettings();
        }

        private void SelectSweepScope(string scope)
        {
            string want = string.IsNullOrWhiteSpace(scope) ? "project" : scope;
            for (int i = 0; i < CmbSweepScope.Items.Count; i++)
            {
                if (CmbSweepScope.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag as string, want, StringComparison.OrdinalIgnoreCase))
                {
                    CmbSweepScope.SelectedIndex = i;
                    return;
                }
            }
            if (CmbSweepScope.Items.Count > 0) CmbSweepScope.SelectedIndex = 0;
        }

        private void CmbSweepScope_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            if (CmbSweepScope.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
            {
                _cfg.SweepScope = tag;
                SaveSettings();
                RefreshSetup();
            }
        }

        private void NumSweepRepeat_ValueChanged(object sender, NumberBoxValueChangedEventArgs e)
        {
            if (_loading || NumSweepRepeat.Value == null) return;
            _cfg.SweepRepeat = Math.Max(1, (int)NumSweepRepeat.Value.Value);
            SaveSettings();
        }

        private RunLength Length => _cfg.LengthFor(_cfg.Mode);

        private void Mode_Checked(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _cfg.Mode = (string)((RadioButton)sender).Tag;
            SaveSettings();
            RefreshSetup();
        }

        private void TxtProject_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading) return;
            _cfg.ProjectPath = TxtProject.Text.Trim().Trim('"');
            SaveSettings();
            RefreshSetup();
        }

        private bool SweepNoProjectNeeded =>
            _cfg.Mode == "editor-sweep"
            && (string.Equals(_cfg.SweepScope, "all-tools", StringComparison.OrdinalIgnoreCase)
                || string.Equals(_cfg.SweepScope, "examples", StringComparison.OrdinalIgnoreCase));

        private bool ProjectReady =>
            _cfg.UseMock || _preview
            || SweepNoProjectNeeded
            || (_cfg.Mode == "ui-test" && string.Equals(_cfg.UiScenario, "attach", StringComparison.OrdinalIgnoreCase))
            || (_cfg.Mode == "editor-sweep" && string.Equals(_cfg.SweepScope, "folder", StringComparison.OrdinalIgnoreCase) && (Directory.Exists(_cfg.ProjectPath) || File.Exists(_cfg.ProjectPath)))
            || (File.Exists(_cfg.ProjectPath) && _cfg.ProjectPath.EndsWith(".tolb", StringComparison.OrdinalIgnoreCase));

        private void RefreshSetup()
        {
            string mode = _cfg.Mode;
            var len = Length;

            bool isUiAttach = mode == "ui-test" && string.Equals(_cfg.UiScenario, "attach", StringComparison.OrdinalIgnoreCase);
            bool noProj = isUiAttach || SweepNoProjectNeeded;
            PanelUiScenario.Visibility = Show(mode == "ui-test");
            PanelUiCycles.Visibility = Show(mode == "ui-test" && string.Equals(_cfg.UiScenario, "editor-cycle", StringComparison.OrdinalIgnoreCase));
            PanelSweepOptions.Visibility = Show(mode == "editor-sweep");

            TxtProject.IsEnabled = !_cfg.UseMock && !noProj;
            BtnPreflight.IsEnabled = ProjectReady && !_preflightRunning && !noProj;
            if (isUiAttach) Hint("将自动附加到本机正在运行的 InsWorks.VDE.exe 进程进行监测，不修改工程也不操作界面。");
            else if (SweepNoProjectNeeded)
                Hint(string.Equals(_cfg.SweepScope, "all-tools", StringComparison.OrdinalIgnoreCase)
                    ? "无需选择工程：将自动遍历 VDE 工具库全部 2D/3D/AI 工具，逐个弹窗运行并切遍参数页。"
                    : "无需选择工程：将自动发现并复制 VDE 安装目录下全部官方示例 .tolb 进行巡检。");
            else if (_cfg.UseMock) Hint("正在使用内置模拟工程，可在“设置”里关闭。");
            else if (_cfg.ProjectPath.Length == 0) Hint("");
            else if (!ProjectReady) Hint(File.Exists(_cfg.ProjectPath) ? "这不是 .tolb 工程文件。" : "找不到这个文件。", "StBad");
            else if (Directory.Exists(_cfg.ProjectPath)) Hint("将扫描该目录下所有 .tolb 工程并逐一在副本上巡检，不会修改原文件。");
            else Hint(_preview ? "38.2 MB。只在副本上运行，不会修改原文件。" : $"{new FileInfo(_cfg.ProjectPath).Length / 1048576.0:N1} MB。只在副本上运行，不会修改原文件。");

            bool showLengths = mode != "editor-sweep";
            TxtLengthTitle.Visibility = Show(showLengths);
            PanelLengths.Visibility = Show(showLengths);
            TxtLengthTitle.Text = mode == "bisect" ? "每一步跑多久" : mode == "display-ab" ? "每组跑多久（关闭 + 开启显示）" : "跑多久";
            PanelLengths.Children.Clear();
            RadioButton Choice(string text, RunLength p, bool on)
            {
                var rb = new RadioButton { Style = (Style)FindResource("ChoiceStyle"), Content = text, IsChecked = on, ToolTip = LengthDetail(mode, p) };
                PanelLengths.Children.Add(rb);
                return rb;
            }
            foreach (var p in Presets[mode]) Choice(RunPlanAdvisor.Format(p.DurationSeconds), p, Same(p, len)).Checked += (s, e) => SetLength(p);
            bool custom = !Presets[mode].Any(p => Same(p, len));
            // Click, not Checked: a custom length that is already selected can be opened again and changed.
            Choice(custom ? "自定义：" + RunPlanAdvisor.Format(len.DurationSeconds) : "自定义…", custom ? len : null, custom).Click += async (s, e) =>
            {
                if (await AskLengthAsync(mode, len, "自定义时长") is RunLength own) SetLength(own);
                else RefreshSetup();
            };

            var plan = RunPlanAdvisor.Describe(mode, len.DurationSeconds, len.WarmupSeconds, len.WindowSeconds);
            TxtCan.Text = plan.CanAnswer;
            TxtCannot.Text = plan.CannotAnswer;
            TxtCost.Text = plan.TimeCost + "。";

            string guard = "";
            bool elevate = false;
            if (mode == "diagnose" && !_isAdmin)
            {
                guard = "没有管理员权限，只能查到 C# 类型，查不到 C++ 调用栈。";
                elevate = true;
            }
            else if (mode == "diagnose" && len.DurationSeconds > 3600) guard = "超过 1 小时，C++ 追踪日志会占用大量磁盘空间，10 到 30 分钟通常够用。";
            else if (mode == "bisect" && len.DurationSeconds > 600) guard = "每一步超过 10 分钟，整个过程可能要跑几个小时以上。";
            else if (len.WarmupSeconds >= len.DurationSeconds) guard = "预热时间不短于总时长，正式数据会是空的。请在“设置”里调小预热时间。";
            TxtGuard.Text = guard;
            PanelGuard.Visibility = Show(guard.Length > 0);
            BtnElevate.Visibility = Show(elevate);

            BtnStart.IsEnabled = ProjectReady && _run == null && !_queue.Active;
            BtnToQueue.IsEnabled = ProjectReady;
            TxtStartHint.Text = _queue.Active ? "计划正在运行，可以把这一项加进去排队。" : _run != null ? "有测试正在运行。" : !ProjectReady ? "先选择工程。" : $"结果保存到 {_cfg.OutputRoot}";
        }

        private static string LengthDetail(string mode, RunLength p) =>
            p == null || mode == "reload-cycle" ? null : $"预热 {RunPlanAdvisor.Format(p.WarmupSeconds)}，每 {RunPlanAdvisor.Format(p.WindowSeconds)} 取一次内存最低点";

        private static bool Same(RunLength a, RunLength b) =>
            a.DurationSeconds == b.DurationSeconds && a.WarmupSeconds == b.WarmupSeconds && a.WindowSeconds == b.WindowSeconds;

        private void SetLength(RunLength p)
        {
            var len = Length;
            len.DurationSeconds = p.DurationSeconds;
            len.WarmupSeconds = p.WarmupSeconds;
            len.WindowSeconds = p.WindowSeconds;
            SaveSettings();
            // Rebuilding the choices from inside their own Checked event would discard the element being clicked.
            Dispatcher.BeginInvoke(new Action(RefreshSetup), DispatcherPriority.Background);
        }

        private void Hint(string text, string brush = "TextFillColorSecondaryBrush")
        {
            TxtProjectHint.Text = text;
            TxtProjectHint.Visibility = Show(text.Length > 0);
            TxtProjectHint.SetResourceReference(TextBlock.ForegroundProperty, brush);
        }

        private void SetProject(string path)
        {
            _cfg.UseMock = false;
            _cfg.ProjectPath = path;
            TxtProject.Text = path;
            SaveSettings();
            if (_run == null) _showLive = false;
            TabRun.IsChecked = true;
            ShowPage();
        }

        private void BtnBrowseProject_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "VDE 工程 (*.tolb)|*.tolb", Title = "选择 VDE 工程" };
            string examples = Path.Combine(_cfg.VdeRoot, @"Examples\ToolBlocks");
            if (_cfg.ProjectPath.Length == 0 && Directory.Exists(examples)) dlg.InitialDirectory = examples;
            if (dlg.ShowDialog(this) == true) SetProject(dlg.FileName);
        }

        private static string DroppedProject(DragEventArgs e) =>
            (e.Data.GetData(DataFormats.FileDrop) as string[])?.FirstOrDefault(f => f.EndsWith(".tolb", StringComparison.OrdinalIgnoreCase));

        private void OnWindowDragOver(object sender, DragEventArgs e)
        {
            e.Effects = DroppedProject(e) != null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void OnWindowDrop(object sender, DragEventArgs e)
        {
            var files = (e.Data.GetData(DataFormats.FileDrop) as string[]) ?? new string[0];
            // Several projects at once can only be meant for the plan.
            if (TabQueue.IsChecked == true || files.Count(IsPlanFile) > 1 || files.Any(VerifySuite.IsSuite))
            {
                AddToPlan(files);
                TabQueue.IsChecked = true;
            }
            else if (DroppedProject(e) is string p) SetProject(p);
        }

        // ---------------------------------------------------------------- read-only inspection

        private bool _preflightRunning;

        private async void BtnPreflight_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureCli()) return;
            _preflightRunning = true;
            BtnPreflight.IsEnabled = false;
            Hint("正在只读打开工程…");
            var psi = new ProcessStartInfo(CliPath, "preflight " + ProjectArgs()) { WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            int limit = new StressConfig().PreflightTimeoutSeconds + 60;
            BoundedProcessResult r = null;
            string error = null;
            try { r = await Task.Run(() => BoundedProcess.Run(psi, limit, p => Win32Native.KillProcessTree(p.Id))); }
            catch (Exception ex) { error = ex.Message; }
            _preflightRunning = false;
            BtnPreflight.IsEnabled = ProjectReady;
            if (error != null) { Hint("检查没有完成：" + error, "StBad"); return; }

            var lines = (r.StdOut + "\n" + r.StdErr).Replace("\r", "").Split('\n').Select(l => l.Trim()).ToList();
            var issues = lines.Where(l => l.StartsWith("[阻断]") || l.StartsWith("[副作用") || l.StartsWith("[警告]")).Distinct().ToList();
            string tree = lines.FirstOrDefault(l => l.StartsWith("工具树:")) ?? "";
            string head = r.ExitCode == ExitCodes.Pass ? "可以运行。" : r.TimedOut ? "检查超时，已终止。请手动打开一次工程，确认没有授权或缺件弹窗。" : "现在还不能运行：";
            Hint(string.Join("\n", new[] { head + (tree.Length > 0 && r.ExitCode == ExitCodes.Pass ? " " + tree.Substring(4).Trim() : "") }.Concat(issues)), r.ExitCode == ExitCodes.Pass ? "TextFillColorSecondaryBrush" : "StBad");
        }

        // ---------------------------------------------------------------- settings page

        private void BuildSettingsPage()
        {
            Section("时间");
            Row("总时长", "工具定位时是每一步的时长。跟随“测试”页当前选中的目的。", Number(() => Length.DurationSeconds, v => Length.DurationSeconds = (int)v, RunPlanAdvisor.MinDurationSeconds, RunPlanAdvisor.MaxDurationSeconds, "秒"));
            Row("预热", "预热期的数据不计入内存趋势。", Number(() => Length.WarmupSeconds, v => Length.WarmupSeconds = (int)v, 1, 7200, "秒"));
            Row("内存窗口", "每个窗口取一次最低点。应比垃圾回收的间隔长。", Number(() => Length.WindowSeconds, v => Length.WindowSeconds = (int)v, 2, 3600, "秒"));
            Row("采样间隔", "", Number(() => _cfg.SampleMs, v => _cfg.SampleMs = (int)v, 200, 10000, "毫秒"));

            Section("判定");
            Row("允许的内存增长", "增长速度的 95% 区间整体低于它才算通过。", Number(() => _cfg.AllowedGrowthMiBPerHour, v => _cfg.AllowedGrowthMiBPerHour = v, 0.1, 1000, "MiB/时", 1));
            Row("子工具报错算失败", "默认只看工程最终结果是否为 Accept。", Toggle(() => _cfg.StrictChildException, v => _cfg.StrictChildException = v));

            Section("路径");
            Row("结果文件夹", "", PathBox(() => _cfg.OutputRoot, v => _cfg.OutputRoot = v));
            Row("VDE 安装目录", "", PathBox(() => _cfg.VdeRoot, v => _cfg.VdeRoot = v));
            Row("PDB 符号目录", "可选。填写后，C++ 调用栈会显示函数名。", PathBox(() => _cfg.SymbolPath, v => _cfg.SymbolPath = v));
            var label = new TextBox { Text = _cfg.RunLabel, Width = 330, PlaceholderText = "默认用工程文件名" };
            label.TextChanged += (s, e) => { _cfg.RunLabel = label.Text.Trim(); SaveSettings(); };
            Row("运行名称", "", label);

            Section("安全");
            Row("允许有外部动作的工程", "工程里有写文件、通信或控制硬件的工具时，默认拒绝运行。打开后，这些动作每一轮都会真实发生。", Toggle(() => _cfg.AllowSideEffects, v => _cfg.AllowSideEffects = v));
            Row("允许同时运行多个测试", "测试会互相抢占 CPU 和内存，耗时数字不可信。", Toggle(() => _cfg.AllowConcurrent, v => _cfg.AllowConcurrent = v));

            Section("自检");
            Row("使用内置模拟工程", "不需要 VDE，用来熟悉流程。", Toggle(() => _cfg.UseMock, v => _cfg.UseMock = v));
            var self = new Wpf.Ui.Controls.Button { Content = "运行自检" };
            self.Click += (s, e) => StartRun("verify-mock");
            Row("检查本工具是否可靠", "用 11 个已知答案的模拟工程（含 M7 显示对照、M8 FlaUI 桌面测试与进程内编辑器巡检）验证测量和判定。", self);
        }

        private void Section(string title)
        {
            var t = new TextBlock { Text = title, Style = (Style)FindResource("Heading"), Margin = new Thickness(0, PanelSettings.Children.Count == 0 ? 0 : 28, 0, 4) };
            PanelSettings.Children.Add(t);
        }

        private void Row(string title, string note, FrameworkElement control)
        {
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 24, 0) };
            text.Children.Add(new TextBlock { Text = title });
            if (note.Length > 0) text.Children.Add(new TextBlock { Text = note, Style = (Style)FindResource("Muted"), Margin = new Thickness(0, 2, 0, 0) });
            control.VerticalAlignment = VerticalAlignment.Center;
            System.Windows.Automation.AutomationProperties.SetName(control, title);
            DockPanel.SetDock(control, Dock.Right);
            var row = new Border { Padding = new Thickness(0, 11, 0, 11), BorderThickness = new Thickness(0, 0, 0, 1), Child = new DockPanel { Children = { control, text } } };
            row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            PanelSettings.Children.Add(row);
        }

        private readonly List<Action> _refreshSettings = new List<Action>();

        private FrameworkElement Number(Func<double> get, Action<double> set, double min, double max, string unit, int decimals = 0)
        {
            var box = new NumberBox { Width = 150, Minimum = min, Maximum = max, MaxDecimalPlaces = decimals, Value = get(), SmallChange = decimals > 0 ? 0.5 : 10, ClearButtonEnabled = false };
            bool refreshing = false;
            _refreshSettings.Add(() => { refreshing = true; box.Value = get(); refreshing = false; });
            box.ValueChanged += (s, e) =>
            {
                if (refreshing || box.Value == null) return;
                set(Math.Max(min, Math.Min(max, box.Value.Value)));
                SaveSettings();
            };
            var u = new TextBlock { Text = unit, Style = (Style)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, Width = 52, Margin = new Thickness(10, 0, 0, 0) };
            return new StackPanel { Orientation = Orientation.Horizontal, Children = { box, u } };
        }

        private FrameworkElement Toggle(Func<bool> get, Action<bool> set)
        {
            var sw = new ToggleSwitch { IsChecked = get() };
            _refreshSettings.Add(() => sw.IsChecked = get());
            sw.Click += (s, e) => { set(sw.IsChecked == true); SaveSettings(); };
            return sw;
        }

        private FrameworkElement PathBox(Func<string> get, Action<string> set)
        {
            var box = new TextBox { Text = get(), Width = 330 };
            box.TextChanged += (s, e) => { set(box.Text.Trim().Trim('"')); SaveSettings(); };
            var pick = new Wpf.Ui.Controls.Button { Content = "选择…", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Stretch };
            pick.Click += (s, e) =>
            {
                using (var dlg = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = box.Text })
                    if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) box.Text = dlg.SelectedPath;
            };
            return new StackPanel { Orientation = Orientation.Horizontal, Children = { box, pick } };
        }

        // ---------------------------------------------------------------- window lifetime

        private void BtnElevate_Click(object sender, RoutedEventArgs e)
        {
            SaveSettings();
            try
            {
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                Process.Start(new ProcessStartInfo(exe, $"--settings \"{GuiSettings.DefaultPath}\"") { UseShellExecute = true, Verb = "runas" });
                Close();
            }
            catch (Win32Exception) { } // the user declined the elevation prompt
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if ((_run != null || _queue.Active) && !_closeConfirmed && !_preview)
            {
                e.Cancel = true;
                Dispatcher.BeginInvoke(new Action(async () => await AskBeforeCloseAsync()));
            }
            base.OnClosing(e);
        }

        private async Task AskBeforeCloseAsync()
        {
            bool queue = _queue.Active;
            var box = new MessageBox
            {
                Title = queue ? "计划还在运行" : "测试还在运行",
                Content = new TextBlock { Text = (queue ? "可以关掉窗口，剩下的任务会在后台按顺序跑完，下次打开时会自动接上。不要注销或关机。" : "可以关掉窗口让它在后台跑完，下次打开时会自动接上。") + "\n也可以现在停止，已有数据会保存并生成报告。", TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "后台继续",
                SecondaryButtonText = queue ? "停止计划" : "停止测试",
                CloseButtonText = "取消",
                Owner = this
            };
            var ans = await box.ShowDialogAsync();
            if (ans == MessageBoxResult.None) return;
            if (ans == MessageBoxResult.Secondary)
            {
                if (queue) QueueFiles.Request(GuiSettings.PlanPath, QueueFiles.Stop);
                else await RequestStopAsync(false);
            }
            _closeConfirmed = true;
            Close();
        }

        private static void Open(string path)
        {
            if (File.Exists(path) || Directory.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }

        private static string Num(double v, int d = 1) => v.ToString("N" + d, CultureInfo.InvariantCulture);
    }
}
