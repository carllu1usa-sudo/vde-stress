using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using VdeStress.Common;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;

namespace VdeStress.Gui
{
    /// <summary>
    /// The plan page: several projects, each with its own test, run one after another. The page edits the plan file and shows
    /// the state file; the work is done by "vde-stress queue", which goes on when this window is closed.
    /// </summary>
    public partial class MainWindow
    {
        private QueuePlan _plan = new QueuePlan();
        private QueueState _queue = new QueueState { EndReason = "未开始" };
        private readonly DispatcherTimer _queuePoll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly Dictionary<string, Action> _queueClocks = new Dictionary<string, Action>();
        private string _queueShown = "";
        private string _queueProblem = "";
        private DateTime _queueLaunchedUtc = DateTime.MinValue;

        private static string NewTaskId() => Guid.NewGuid().ToString("N").Substring(0, 10);

        // Between the click and the first state file the queue process is already starting.
        private bool QueueBusy => _queue.Active || (DateTime.UtcNow - _queueLaunchedUtc).TotalSeconds < 5;

        private void LoadPlan()
        {
            _queuePoll.Tick += (s, e) => PollQueue();
            TxtQueueStart.Text = _cfg.QueueStart;
            NumQueuePause.Value = _plan.PauseSeconds;
            if (_preview) return;
            try { if (File.Exists(GuiSettings.PlanPath)) _plan = QueuePlan.Load(GuiSettings.PlanPath); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Newtonsoft.Json.JsonException) { _queueProblem = "上次的计划读不出来：" + ex.Message; }
            _queue = QueueState.Load(GuiSettings.PlanPath);
            ChkQueueStopOnFailure.IsChecked = _plan.StopOnFailure;
            NumQueuePause.Value = _plan.PauseSeconds;
        }

        private void SavePlan()
        {
            if (_preview) return;
            // Settings changed on the other page apply from the next start, not in the middle of a plan.
            if (!QueueBusy)
                _plan.Options = new RunOptions
                {
                    VdeRoot = _cfg.VdeRoot, OutputRoot = _cfg.OutputRoot, SymbolPath = _cfg.SymbolPath, SampleMs = _cfg.SampleMs,
                    AllowedGrowthMiBPerHour = _cfg.AllowedGrowthMiBPerHour, AllowSideEffects = _cfg.AllowSideEffects,
                    AllowConcurrent = _cfg.AllowConcurrent, StrictChildException = _cfg.StrictChildException
                };
            try { QueueFiles.Save(GuiSettings.PlanPath, Utilities.ToJson(_plan)); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _queueProblem = "计划没有保存：" + ex.Message; }
        }

        // ---------------------------------------------------------------- following the queue process

        private void StartQueuePolling()
        {
            _queuePoll.Start();
            PollQueue();
        }

        private void PollQueue()
        {
            bool wasActive = _queue.Active;
            try { _queue = QueueState.Load(GuiSettings.PlanPath); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }

            bool active = _queue.Active;
            var now = active ? _queue.Results.FirstOrDefault(r => r.State == QueueTaskState.Running) : null;
            if (now != null && _run == null && now.LogPath.Length > 0 && _shown?.LogPath != now.LogPath)
            {
                var t = now.Task;
                Attach(new ActiveRun
                {
                    Action = t.Mode, Title = "计划：" + t.Title, Length = new RunLength(t.DurationSeconds, t.WarmupSeconds, t.WindowSeconds),
                    LogPath = now.LogPath, Pid = now.Pid, ProcessStartUtc = now.ProcessStartUtc, QueueTaskId = now.TaskId
                }, "", show: false);
            }
            if (active != wasActive && TabRun.IsChecked == true && !_showLive) RefreshSetup();
            if (TabQueue.IsChecked == true) RefreshQueue();
        }

        // ---------------------------------------------------------------- the page

        private void RefreshQueue(bool force = false)
        {
            bool busy = QueueBusy;
            BtnQueueStart.Visibility = PanelQueueOptions.Visibility = Show(!busy);
            BtnQueueStop.Visibility = BtnQueueLast.Visibility = Show(busy);
            BtnQueueReport.Visibility = Show(_preview ? _queue.Results.Count > 0 : File.Exists(_queue.ReportPath));
            BtnQueueLast.IsEnabled = _queue.WaitingUntilUtc == null;
            BtnQueueLast.Content = _queue.StopAfterCurrent ? "取消“跑完后停”" : "跑完当前这项后停";
            TxtQueueInfo.Text = QueueInfo(busy);

            // Rebuilding a row closes its open drop-down, so do it only when something in it changed.
            string look = busy + "|" + string.Join("|", _plan.Tasks.Select(t => { var r = _queue.For(t.Id); return t.Id + "," + t.Mode + "," + r?.State + "," + r?.RunDir + "," + r?.Headline; }));
            if (force || look != _queueShown)
            {
                _queueShown = look;
                _queueClocks.Clear();
                PanelQueue.Children.Clear();
                for (int i = 0; i < _plan.Tasks.Count; i++) PanelQueue.Children.Add(QueueRow(_plan.Tasks[i], i, busy));
                if (_plan.Tasks.Count == 0)
                    PanelQueue.Children.Add(new TextBlock { Text = "点“添加工程”，或把多个 .tolb、用例集（.suite.json）一起拖进来。\n每一项单独选测试类型和时长，开始后从上到下逐个运行。同一个工程可以加多次，做不同的测试。", TextWrapping = TextWrapping.Wrap, LineHeight = 24, Margin = new Thickness(0, 18, 0, 0) });
            }
            foreach (var clock in _queueClocks.Values) clock();
            BtnQueueStart.IsEnabled = _run == null && Pending().Any();
        }

        private IEnumerable<RunTask> Pending() => _plan.Tasks.Where(t => { var s = _queue.For(t.Id)?.State; return s == null || s == QueueTaskState.Interrupted || (s == QueueTaskState.Running && !_queue.Active); });

        private string QueueInfo(bool busy)
        {
            if (_queueProblem.Length > 0) return _queueProblem;
            var pending = Pending().ToList();
            if (_plan.Tasks.Count == 0) return "";
            double left = pending.Sum(t => RunPlanAdvisor.EstimateSeconds(t.Mode, t.DurationSeconds));
            var now = _queue.Active ? _queue.Results.FirstOrDefault(r => r.State == QueueTaskState.Running) : null;
            if (now != null) left += Math.Max(0, RunPlanAdvisor.EstimateSeconds(now.Task.Mode, now.Task.DurationSeconds) - (DateTime.UtcNow - now.StartedUtc).TotalSeconds);

            var from = DateTime.Now;
            bool timed = !busy && QueueFiles.TryParseStart(TxtQueueStart.Text, from, out from);
            if (busy && _queue.WaitingUntilUtc.HasValue) from = _queue.WaitingUntilUtc.Value.ToLocalTime();
            else if (!timed) from = DateTime.Now;
            bool open = pending.Any(t => t.Mode == "verify") || now?.Task.Mode == "verify";
            string end = left <= 0 ? "" : $"{(open ? "结果比对以外的部分" : "")}最多约 {RunPlanAdvisor.Format((long)Math.Ceiling(left / 60) * 60)}，{Day(from.AddSeconds(left))} {from.AddSeconds(left):HH:mm} 前结束。";

            if (busy)
            {
                string head = _queue.WaitingUntilUtc.HasValue ? $"等到{Day(from)} {from:HH:mm} 开始，电脑不要注销或关机。"
                    : now == null ? "正在开始…" : $"正在运行第 {_plan.Tasks.FindIndex(t => t.Id == now.TaskId) + 1} 项，还有 {pending.Count} 项在排队。";
                return head + (_queue.StopAfterCurrent ? "当前这项跑完后停止。" : end);
            }
            if (pending.Count == 0) return "全部跑完了。可以继续添加，或在某一项上点“重跑”。";
            if (TxtQueueStart.Text.Trim().Length > 0 && !timed) return "开始时间看不懂，请写成 22:30 这样。";
            string note = _run != null ? "有测试正在运行，等它结束后才能开始计划。" : _queue.EndReason == "有任务失败，已停止" ? "上次有任务失败，计划停在这里。" : "";
            return $"{note}{pending.Count} 项待运行，{(timed ? $"{Day(from)} {from:HH:mm} 开始，" : "")}{end}";
        }

        private static string Day(DateTime d)
        {
            int n = (d.Date - DateTime.Now.Date).Days;
            return n == 0 ? "今天" : n == 1 ? "明天" : n == 2 ? "后天" : $"{d:M 月 d 日}";
        }

        private FrameworkElement QueueRow(RunTask t, int index, bool busy)
        {
            var r = _queue.For(t.Id);
            bool running = r?.State == QueueTaskState.Running && _queue.Active;
            bool done = r?.State == QueueTaskState.Finished || r?.State == QueueTaskState.Skipped;
            var shown = done || running ? r.Task : t;

            var g = new Grid { Margin = new Thickness(0, 12, 0, 12) };
            foreach (var w in new[] { new GridLength(34), new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) g.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
            void Put(FrameworkElement e, int col) { Grid.SetColumn(e, col); g.Children.Add(e); }

            var mark = done ? Theme.StatusIcon(r.Status, 19) : new TextBlock { Text = (index + 1).ToString(CultureInfo.InvariantCulture), Style = (Style)FindResource("Muted"), FontSize = 14 };
            mark.VerticalAlignment = VerticalAlignment.Top;
            mark.HorizontalAlignment = HorizontalAlignment.Left;
            mark.Margin = new Thickness(done ? 0 : 5, 1, 0, 0);
            Put(mark, 0);

            var text = new StackPanel { Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = shown.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = shown.UseMock ? null : shown.ProjectPath });
            var line = new TextBlock { Style = (Style)FindResource("Muted"), Margin = new Thickness(0, 2, 0, 0) };
            text.Children.Add(line);
            Put(text, 1);

            if (running)
            {
                line.SetResourceReference(TextBlock.ForegroundProperty, "SeriesBrush");
                _queueClocks[t.Id] = () => line.Text = $"正在运行，已 {Clock((DateTime.UtcNow - r.StartedUtc).TotalSeconds)}";
            }
            else if (done) line.Text = r.Headline;
            else
            {
                string problem = t.UseMock ? "" : !(_preview || File.Exists(t.ProjectPath)) ? "找不到这个文件" : t.Mode == "diagnose" && !_isAdmin ? "没有管理员权限，查不到 C++ 调用栈" : "";
                line.Text = problem.Length > 0 ? problem : r != null ? "上次被中断，会重跑" : t.UseMock ? "" : Path.GetDirectoryName(t.ProjectPath);
                line.TextWrapping = TextWrapping.NoWrap;
                line.TextTrimming = TextTrimming.CharacterEllipsis;
                if (problem.Length > 0) line.SetResourceReference(TextBlock.ForegroundProperty, "StWarn");
            }

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            void Add(string label, string tip, bool enabled, Action click)
            {
                var b = new Button { Content = label, IsEnabled = enabled, ToolTip = tip, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(label.Length == 1 ? 9 : 11, 5, label.Length == 1 ? 9 : 11, 6) };
                System.Windows.Automation.AutomationProperties.SetName(b, tip ?? label);
                b.Click += (s, e) => click();
                buttons.Children.Add(b);
            }

            if (done || running)
            {
                Put(new TextBlock { Text = $"{RunModes.Name(shown.Mode)}　{shown.LengthText}", Style = (Style)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) }, 2);
                if (running)
                {
                    Add("查看", "看实时曲线和日志", true, () => { _showLive = true; TabRun.IsChecked = true; ShowPage(); });
                    Add("跳过", "停下这一项，已有数据会保存，接着跑下一项", true, () => QueueFiles.Request(GuiSettings.PlanPath, QueueFiles.Skip + ":" + t.Id));
                }
                else
                {
                    string report = ReportPath(r.RunDir);
                    bool any = _preview || File.Exists(report);
                    Add(any ? "打开报告" : "打开日志", null, any || File.Exists(r.LogPath), () => Open(any ? report : r.LogPath));
                    Add("重跑", "按当前设置再跑一次，旧结果保留在历史里", true, () => Edit(() => _plan.Tasks[_plan.Tasks.IndexOf(t)] = t.Copy(NewTaskId())));
                    Add("✕", "从计划里去掉，不删除结果", true, () => Edit(() => _plan.Tasks.Remove(t)));
                }
            }
            else
            {
                Put(TaskChoices(t), 2);
                Add("↑", "上移", index > 0, () => Move(t, -1));
                Add("↓", "下移", index < _plan.Tasks.Count - 1, () => Move(t, 1));
                Add("＋", "同一个工程再加一项测试", true, () => Edit(() => _plan.Tasks.Insert(_plan.Tasks.IndexOf(t) + 1, t.Copy(NewTaskId()))));
                Add("✕", "从计划里去掉", true, () => Edit(() => _plan.Tasks.Remove(t)));
            }
            Put(buttons, 3);

            var row = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = g };
            row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            return row;
        }

        private FrameworkElement TaskChoices(RunTask t)
        {
            var modes = t.IsSuite ? new[] { "verify" } : RunModes.ForPlan;
            var mode = new ComboBox { Width = 116, ItemsSource = modes.Select(RunModes.Name).ToList(), SelectedIndex = Array.IndexOf(modes, t.Mode) };
            System.Windows.Automation.AutomationProperties.SetName(mode, "测试类型");
            mode.SelectionChanged += (s, e) =>
            {
                t.Mode = modes[mode.SelectedIndex];
                if (t.Mode == "verify") Edit(() => { });
                else SetTaskLength(t, _cfg.LengthFor(t.Mode));
            };
            if (t.Mode == "verify")
                return new StackPanel
                {
                    Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
                    Children = { mode, new TextBlock { Text = "跑完为止", Width = 136, Margin = new Thickness(6, 0, 4, 0), Style = (Style)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, ToolTip = "和真值、已确认的基准比较，用例跑完就结束" } }
                };
            var presets = Presets[t.Mode].ToList();
            var own = new RunLength(t.DurationSeconds, t.WarmupSeconds, t.WindowSeconds);
            if (!presets.Any(p => Same(p, own))) presets.Add(own);
            var length = new ComboBox { Width = 136, Margin = new Thickness(6, 0, 4, 0) };
            System.Windows.Automation.AutomationProperties.SetName(length, "时长");
            foreach (var p in presets) length.Items.Add((t.Mode == "bisect" ? "每步 " : "") + RunPlanAdvisor.Format(p.DurationSeconds));
            length.Items.Add("自定义…");
            length.SelectedIndex = presets.FindIndex(p => Same(p, own));
            length.ToolTip = LengthDetail(t.Mode, own);

            length.SelectionChanged += async (s, e) =>
            {
                if (length.SelectedIndex < 0) return;
                if (length.SelectedIndex < presets.Count) SetTaskLength(t, presets[length.SelectedIndex]);
                else if (await AskLengthAsync(t.Mode, own, t.Name + " 的时长") is RunLength custom) SetTaskLength(t, custom);
                else Edit(() => { });
            };
            return new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { mode, length } };
        }

        private void SetTaskLength(RunTask t, RunLength len)
        {
            t.DurationSeconds = len.DurationSeconds;
            t.WarmupSeconds = len.WarmupSeconds;
            t.WindowSeconds = len.WindowSeconds;
            Edit(() => { });
        }

        /// <summary>Asks for any duration. Warm-up and window follow it unless the user sets them. Null when cancelled.</summary>
        private async Task<RunLength> AskLengthAsync(string mode, RunLength current, string title)
        {
            var units = new[] { 1, 60, 3600 };
            int unit = current.DurationSeconds % 1800 == 0 ? 2 : current.DurationSeconds % 60 == 0 ? 1 : 0;

            FrameworkElement Line(string label, params UIElement[] rest)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
                line.Children.Add(new TextBlock { Text = label, Width = 90, VerticalAlignment = VerticalAlignment.Center });
                foreach (var x in rest) line.Children.Add(x);
                return line;
            }
            NumberBox Box(string label, double value, int decimals)
            {
                var box = new NumberBox { Width = 130, Minimum = 0, MaxDecimalPlaces = decimals, Value = value, SmallChange = 1, ClearButtonEnabled = false };
                System.Windows.Automation.AutomationProperties.SetName(box, label);
                return box;
            }
            // The text, not Value: Value lags behind until the box loses the focus.
            double Read(NumberBox box) => double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double v) ? v : double.NaN;

            string name = mode == "bisect" ? "每一步" : "总时长";
            var duration = Box(name, current.DurationSeconds / (double)units[unit], 2);
            var unitBox = new ComboBox { Width = 90, Margin = new Thickness(8, 0, 0, 0), ItemsSource = new[] { "秒", "分钟", "小时" }, SelectedIndex = unit };
            System.Windows.Automation.AutomationProperties.SetName(unitBox, "单位");
            var warmup = Box("预热", current.WarmupSeconds, 0);
            var window = Box("内存窗口", current.WindowSeconds, 0);
            TextBlock Seconds() => new TextBlock { Text = "秒", Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var manual = new StackPanel { Margin = new Thickness(0, 10, 0, 0), Children = { Line("预热", warmup, Seconds()), Line("内存窗口", window, Seconds()) } };
            var auto = new CheckBox { Content = "预热和内存窗口按时长自动设置", IsChecked = Same(current, RunLength.For(mode, current.DurationSeconds)), Margin = new Thickness(-11, 2, 0, 0) };
            var note = new TextBlock { TextWrapping = TextWrapping.Wrap, MinHeight = 22 };

            var panel = new StackPanel { Width = 360, Children = { Line(name, duration, unitBox) } };
            if (mode != "reload-cycle") { panel.Children.Add(auto); panel.Children.Add(manual); }
            panel.Children.Add(note);
            var dialog = new Wpf.Ui.Controls.MessageBox { Title = title, Content = panel, PrimaryButtonText = "确定", CloseButtonText = "取消", Owner = this };

            RunLength result = null;
            bool filling = false;
            void Update()
            {
                if (filling) return;
                double s = Read(duration) * units[Math.Max(0, unitBox.SelectedIndex)];
                string problem = "";
                result = null;
                if (!(s >= RunPlanAdvisor.MinDurationSeconds && s <= RunPlanAdvisor.MaxDurationSeconds))
                    problem = $"时长要在 {RunPlanAdvisor.Format(RunPlanAdvisor.MinDurationSeconds)}到 {RunPlanAdvisor.Format(RunPlanAdvisor.MaxDurationSeconds)}之间。";
                else
                {
                    int total = (int)Math.Round(s);
                    var len = RunLength.For(mode, total);
                    if (mode != "reload-cycle" && auto.IsChecked != true)
                    {
                        double w = Read(warmup), n = Read(window);
                        if (!(w >= 1 && w < total)) problem = "预热至少 1 秒，并且要比总时长短。";
                        else if (!(n >= 2 && n <= total - w)) problem = "内存窗口至少 2 秒，并且不能超过预热后剩下的时间。";
                        else len = new RunLength(total, (int)Math.Round(w), (int)Math.Round(n));
                    }
                    else
                    {
                        filling = true;
                        warmup.Value = len.WarmupSeconds;
                        window.Value = len.WindowSeconds;
                        filling = false;
                    }
                    if (problem.Length == 0) result = len;
                }
                manual.IsEnabled = auto.IsChecked != true;
                note.Text = problem.Length > 0 ? problem : $"共 {RunPlanAdvisor.Format(result.DurationSeconds)}。";
                note.SetResourceReference(TextBlock.ForegroundProperty, problem.Length > 0 ? "StBad" : "TextFillColorSecondaryBrush");
                dialog.IsPrimaryButtonEnabled = result != null;
            }
            foreach (var box in new[] { duration, warmup, window }) box.TextChanged += (s, e) => Update();
            unitBox.SelectionChanged += (s, e) => Update();
            auto.Click += (s, e) => Update();
            Update();
            return await dialog.ShowDialogAsync() == Wpf.Ui.Controls.MessageBoxResult.Primary ? result : null;
        }

        // ---------------------------------------------------------------- editing

        private void Edit(Action change)
        {
            change();
            _queueProblem = "";
            SavePlan();
            // Not from inside the event of a control that this replaces.
            Dispatcher.BeginInvoke(new Action(() => RefreshQueue(force: true)), DispatcherPriority.Background);
        }

        private void Move(RunTask t, int by) => Edit(() =>
        {
            int i = _plan.Tasks.IndexOf(t), to = i + by;
            if (i < 0 || to < 0 || to >= _plan.Tasks.Count) return;
            _plan.Tasks.RemoveAt(i);
            _plan.Tasks.Insert(to, t);
        });

        private static bool IsPlanFile(string f) => f.EndsWith(".tolb", StringComparison.OrdinalIgnoreCase) || VerifySuite.IsSuite(f);

        private void AddToPlan(IEnumerable<string> files)
        {
            // New tasks take over the kind of test of the one above them: usually the same test is wanted for all.
            var like = _plan.Tasks.LastOrDefault(t => !t.IsSuite && t.Mode != "verify");
            string mode = like?.Mode ?? _cfg.Mode;
            var len = like != null ? new RunLength(like.DurationSeconds, like.WarmupSeconds, like.WindowSeconds) : _cfg.LengthFor(mode);
            var tasks = files.Where(IsPlanFile).OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)
                .Select(f => new RunTask { Id = NewTaskId(), ProjectPath = f, Mode = VerifySuite.IsSuite(f) ? "verify" : mode, DurationSeconds = len.DurationSeconds, WarmupSeconds = len.WarmupSeconds, WindowSeconds = len.WindowSeconds }).ToList();
            if (tasks.Count > 0) Edit(() => _plan.Tasks.AddRange(tasks));
        }

        private void BtnToQueue_Click(object sender, RoutedEventArgs e)
        {
            var task = CurrentTask();
            Edit(() => _plan.Tasks.Add(task));
            TabQueue.IsChecked = true;
        }

        private void BtnQueueAdd_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "VDE 工程和用例集 (*.tolb;*.suite.json)|*.tolb;*.suite.json", Title = "选择一个或多个工程或用例集", Multiselect = true };
            if (dlg.ShowDialog(this) == true) AddToPlan(dlg.FileNames);
        }

        private void TxtQueueStart_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading) return;
            _cfg.QueueStart = TxtQueueStart.Text.Trim();
            SaveSettings();
            TxtQueueInfo.Text = QueueInfo(QueueBusy);
        }

        private void ChkQueueStopOnFailure_Click(object sender, RoutedEventArgs e) => Edit(() => _plan.StopOnFailure = ChkQueueStopOnFailure.IsChecked == true);

        private void NumQueuePause_ValueChanged(object sender, NumberBoxValueChangedEventArgs e)
        {
            if (_loading || NumQueuePause.Value == null || (int)NumQueuePause.Value.Value == _plan.PauseSeconds) return;
            Edit(() => _plan.PauseSeconds = (int)NumQueuePause.Value.Value);
        }

        private void BtnQueueReport_Click(object sender, RoutedEventArgs e) => Open(_queue.ReportPath);

        // ---------------------------------------------------------------- start and stop

        private void BtnQueueStart_Click(object sender, RoutedEventArgs e)
        {
            if (_run != null || QueueBusy) return;
            string start = TxtQueueStart.Text.Trim();
            if (start.Length > 0 && !QueueFiles.TryParseStart(start, DateTime.Now, out _)) return; // the page already says so
            if (!File.Exists(CliPath))
            {
                _queueProblem = "程序文件不完整：同一文件夹里缺少 vde-stress.exe。";
                RefreshQueue();
                return;
            }
            _queueProblem = "";
            SavePlan();
            try
            {
                string log = Path.ChangeExtension(GuiSettings.PlanPath, ".log");
                using (Process.Start(new ProcessStartInfo(CliPath, $"queue --plan {Quote(GuiSettings.PlanPath)}{(start.Length > 0 ? " --start-at " + Quote(start) : "")} --log-file {Quote(log)}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                })) { }
                _queueLaunchedUtc = DateTime.UtcNow;
            }
            catch (System.ComponentModel.Win32Exception ex) { _queueProblem = "无法启动：" + ex.Message; }
            StartQueuePolling();
            RefreshQueue(force: true);
        }

        private void BtnQueueStop_Click(object sender, RoutedEventArgs e)
        {
            QueueFiles.Request(GuiSettings.PlanPath, QueueFiles.Stop);
            _queueLaunchedUtc = DateTime.MinValue;
            BtnQueueStop.IsEnabled = false;
            // Comes back by itself if the queue did not react.
            Task.Delay(8000).ContinueWith(_ => Dispatcher.BeginInvoke(new Action(() => BtnQueueStop.IsEnabled = true)));
        }

        private void BtnQueueLast_Click(object sender, RoutedEventArgs e) =>
            QueueFiles.Request(GuiSettings.PlanPath, _queue.StopAfterCurrent ? QueueFiles.KeepGoing : QueueFiles.StopAfterCurrent);
    }
}
