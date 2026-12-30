using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VdeStress.Common;
using TextBlock = System.Windows.Controls.TextBlock;

namespace VdeStress.Gui
{
    public partial class MainWindow
    {
        private readonly DispatcherTimer _poll;
        private readonly LiveSeries _series = new LiveSeries();
        private ActiveRun _run;          // non-null while the CLI process is running
        private ActiveRun _shown;        // the run on screen, also after it finished
        private bool _showLive;
        private FileTail _log, _csv;
        private Dictionary<string, int> _csvCols;
        private readonly List<string> _errors = new List<string>();
        private double _runStartT = double.NaN; // sampler time of the first iteration
        private DateTime? _stopRequestedUtc;

        private static string CliPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vde-stress.exe");

        private bool EnsureCli()
        {
            if (File.Exists(CliPath)) return true;
            Hint("程序文件不完整：同一文件夹里缺少 vde-stress.exe。", "StBad");
            return false;
        }

        // ---------------------------------------------------------------- start

        private static string Quote(string s) => RunProcess.Quote(s);

        private string ProjectArgs()
        {
            string a = _cfg.UseMock ? "--target mock" : $"--target vde --project {Quote(_cfg.ProjectPath)}";
            a += $" --vde-root {Quote(_cfg.VdeRoot)}";
            return _cfg.AllowSideEffects ? a + " --allow-side-effects" : a;
        }

        /// <summary>The set-up page as one task.</summary>
        private RunTask CurrentTask() => new RunTask
        {
            Id = NewTaskId(), ProjectPath = _cfg.ProjectPath, UseMock = _cfg.UseMock, Label = _cfg.RunLabel, Mode = _cfg.Mode,
            DurationSeconds = Length.DurationSeconds, WarmupSeconds = Length.WarmupSeconds, WindowSeconds = Length.WindowSeconds,
            UiScenario = _cfg.UiScenario, UiCycles = _cfg.UiCycles, SweepScope = _cfg.SweepScope, SweepRepeat = _cfg.SweepRepeat
        };

        private void BtnStart_Click(object sender, RoutedEventArgs e) => StartRun(_cfg.Mode);

        private void StartRun(string action)
        {
            if (_run != null || _queue.Active || !EnsureCli()) return;
            var len = action == "verify-mock" ? new RunLength() : new RunLength(Length.DurationSeconds, Length.WarmupSeconds, Length.WindowSeconds);
            string args, title;
            if (action == "verify-mock")
            {
                args = $"verify-mock --out {Quote(Path.Combine(_cfg.OutputRoot, "mock-verify"))}";
                title = "工具自检";
            }
            else
            {
                var task = CurrentTask();
                args = task.Arguments(_cfg);
                title = task.Title;
            }

            try
            {
                Directory.CreateDirectory(_cfg.OutputRoot);
                string logDir = Path.Combine(GuiSettings.DataDir, "logs");
                Directory.CreateDirectory(logDir);
                string log = Path.Combine(logDir, DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".log");
                using (var p = Process.Start(new ProcessStartInfo(CliPath, $"{args} --log-file {Quote(log)}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                }))
                {
                    var run = new ActiveRun { Action = action, Title = title, Length = len, LogPath = log, Pid = p.Id, ProcessStartUtc = p.StartTime.ToUniversalTime() };
                    run.Save();
                    Attach(run, "> vde-stress " + args);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception || ex is ArgumentException || ex is NotSupportedException)
            {
                TabRun.IsChecked = true;
                Hint("无法启动：" + ex.Message, "StBad");
            }
        }

        private void ReattachIfNeeded()
        {
            StartQueuePolling();
            var run = ActiveRun.Load();
            if (run == null || _run != null) return;
            Attach(run, "");
            PollRun(); // also finishes at once when the run ended while no window was open
        }

        private void Attach(ActiveRun run, string firstLine, bool show = true)
        {
            // A task of the queue starts on its own: it must not pull the user away from what they are looking at.
            if (!show) show = _showLive && !string.IsNullOrEmpty(_shown?.QueueTaskId);
            _run = _shown = run;
            _log = new FileTail(run.LogPath);
            _csv = null;
            _errors.Clear();
            _stopRequestedUtc = null;
            ResetSeries();
            TxtLog.Text = firstLine.Length > 0 ? firstLine + Environment.NewLine : "";
            foreach (var m in new[] { MetMem, MetFloor, MetIter, MetMs, MetHandles, MetCpu }) m.Text = "—";

            if (run.QueueTaskId.Length == 0) TabRun.IsChecked = true;
            _showLive = show;
            SetLiveLayout(running: true);
            TxtRunTitle.Text = run.Title;
            Head(null, "正在准备");
            TxtLead.Text = "";
            BarProgress.IsIndeterminate = true;
            TxtElapsed.Text = TxtRemain.Text = "";
            ShowPage();
            _poll.Start();
        }

        private void ResetSeries()
        {
            _series.Clear();
            _csvCols = null;
            _runStartT = double.NaN;
            Chart.WarmupEnd = Chart.RunStart = double.NaN;
            Chart.InvalidateVisual();
        }

        private void SetLiveLayout(bool running)
        {
            bool self = _shown?.Action == "verify-mock" || _shown?.Action == "verify"; // no memory curve
            PanelProgress.Visibility = Show(running);
            PanelMetrics.Visibility = Show(running && !self);
            PanelChart.Visibility = Show(!self && (running || _series.Points.Count > 1));
            PanelVerdicts.Visibility = PanelNext.Visibility = Show(!running);
            BtnStop.Visibility = Show(running);
            BtnStop.IsEnabled = true;
            BtnStop.Content = string.IsNullOrEmpty(_shown?.QueueTaskId) ? "停止" : "跳过这一项";
            BtnForce.Visibility = Visibility.Collapsed;
            BtnNew.Visibility = Show(!running);
            BtnFolder.Visibility = Show(!running && (_preview || Directory.Exists(_shown?.RunDir ?? "")));
            BtnReport.Visibility = Show(!running && (_preview || File.Exists(ReportPath(_shown?.RunDir))));
            ExpLog.IsExpanded = self;
        }

        private static string ReportPath(string runDir) => string.IsNullOrEmpty(runDir) ? "" : Path.Combine(runDir, "analysis", "report.html");

        private void Head(string status, string text)
        {
            HeadIcon.Content = status == null ? null : Theme.StatusIcon(status, 27);
            HeadIcon.Visibility = Show(status != null);
            TxtHead.Text = text;
        }

        // ---------------------------------------------------------------- live updates

        private void PollRun()
        {
            if (_run == null) return;
            // Look at liveness first: everything written before the process ended is then read by this same pass.
            bool alive = _run.IsAlive();
            try
            {
                ReadLog();
                if (_run.RunDir.Length > 0) ReadLiveData();
            }
            catch (IOException) { } // a file is being replaced right now; the next tick reads it
            catch (UnauthorizedAccessException) { }
            catch (JsonException) { }

            if (_stopRequestedUtc.HasValue && (DateTime.UtcNow - _stopRequestedUtc.Value).TotalSeconds > 30) BtnForce.Visibility = Visibility.Visible;
            if (!alive) FinishRun();
        }

        private void ReadLog()
        {
            var lines = _log.ReadNewLines();
            if (lines.Length == 0) return;
            foreach (string line in lines)
            {
                if (RunProcess.SessionDir(line) is string dir)
                {
                    _run.RunDir = dir;
                    if (_run.QueueTaskId.Length == 0) _run.Save();
                }
                else if (RunProcess.Problem(line) is string problem) _errors.Add(problem);
            }
            AppendLog(string.Join(Environment.NewLine, lines));
        }

        private void AppendLog(string text)
        {
            if (TxtLog.Text.Length > 400000) TxtLog.Text = TxtLog.Text.Substring(TxtLog.Text.Length - 200000);
            TxtLog.AppendText(text + Environment.NewLine);
            TxtLog.ScrollToEnd();
        }

        private void ReadLiveData()
        {
            string dir = _run.RunDir;
            string step = "";
            double stepPct = -1;
            if (_run.Action == "verify")
            {
                ShowState("正在比对结果", "每个用例跑完后，和真值、已确认的基准比较。进度见下方日志。", stepPct, double.NaN);
                return;
            }
            string progress = Path.Combine(dir, "bisect-progress.json");
            if (File.Exists(progress))
            {
                var bp = JObject.Parse(File.ReadAllText(progress, Encoding.UTF8));
                int i = (int?)bp["step_index"] ?? 0, max = Math.Max(1, (int?)bp["max_steps"] ?? 24);
                step = i > 0 ? $"第 {i} 步，最多 {max} 步" : "正在读取工具列表";
                stepPct = 100.0 * Math.Max(0, i - 1) / max;
                var trials = new DirectoryInfo(Path.Combine(dir, "t"));
                if (trials.Exists) dir = trials.GetDirectories().OrderByDescending(d => d.CreationTimeUtc).FirstOrDefault()?.FullName ?? dir;
            }

            var arms = new DirectoryInfo(Path.Combine(dir, "arms"));
            if (arms.Exists) dir = arms.GetDirectories().OrderByDescending(d => d.CreationTimeUtc).FirstOrDefault()?.FullName ?? dir;

            string csv = new[] { "formal", "attribution", "ui", "sweep" }.Select(d => Path.Combine(dir, d, "resources.csv")).FirstOrDefault(File.Exists);
            if (csv != null)
            {
                if (_csv == null || _csv.Path != csv)
                {
                    _csv = new FileTail(csv);
                    ResetSeries();
                }
                ReadSamples();
            }

            string statusPath = Path.Combine(dir, "status.json");
            if (!File.Exists(statusPath))
            {
                ShowState(step.Length > 0 ? step : "正在检查并复制工程", step, stepPct, double.NaN);
                return;
            }
            var st = JObject.Parse(File.ReadAllText(statusPath, Encoding.UTF8));
            string state = (string)st["state"] ?? "";
            int iter = (int?)st["iteration"] ?? 0;
            double t = (double?)st["elapsed_s"] ?? 0;
            MetMem.Text = $"{Num((double?)st["private_mib"] ?? 0)} MiB";
            MetIter.Text = iter.ToString("N0", CultureInfo.InvariantCulture);
            MetMs.Text = iter > 0 ? $"{Num((double?)st["last_elapsed_ms"] ?? 0)} ms" : "—";
            MetHandles.Text = ((int?)st["handles"] ?? 0).ToString("N0", CultureInfo.InvariantCulture);
            MetCpu.Text = $"{Num((double?)st["sys_cpu_pct"] ?? 0, 0)}%";
            MetFloor.Text = FloorChange();

            double elapsed = double.IsNaN(_runStartT) ? 0 : Math.Max(0, t - _runStartT);
            string head;
            switch (state)
            {
                case "Running": head = t < Chart.WarmupEnd || double.IsNaN(Chart.WarmupEnd) ? "正在预热" : "正在运行"; break;
                case "Initializing":
                case "Loading": head = "正在加载工程"; break;
                default: head = "正在整理数据"; break;
            }
            ShowState(head, step, stepPct, state == "Running" && iter > 0 ? elapsed : double.NaN);
        }

        /// <param name="elapsed">Seconds since the first iteration; NaN when not in the timed part.</param>
        private void ShowState(string head, string step, double stepPct, double elapsed)
        {
            Head(null, _stopRequestedUtc.HasValue ? "正在停止" : head);
            TxtLead.Text = _stopRequestedUtc.HasValue ? "当前这一轮跑完后，会保存数据并生成报告。" : step;
            TxtLead.Visibility = Show(TxtLead.Text.Length > 0);

            double total = _run.Length.DurationSeconds;
            bool timed = !double.IsNaN(elapsed) && total > 0;
            BarProgress.IsIndeterminate = !timed && stepPct < 0;
            double own = timed ? Math.Min(1, elapsed / total) : 0;
            BarProgress.Value = stepPct < 0 ? own * 100 : stepPct + own * 100.0 / 24;
            TxtElapsed.Text = timed ? $"已运行 {Clock(elapsed)}" : "";
            TxtRemain.Text = timed ? (stepPct < 0 ? $"还剩 {Clock(Math.Max(0, total - elapsed))}" : $"本步还剩 {Clock(Math.Max(0, total - elapsed))}") : "";
        }

        private static string Clock(double s) => $"{(int)(s / 3600)}:{(int)(s % 3600 / 60):00}:{(int)(s % 60):00}";

        private void ReadSamples()
        {
            bool added = false;
            foreach (string line in _csv.ReadNewLines())
            {
                var f = Utilities.ParseCsvLine(line);
                if (_csvCols == null)
                {
                    _csvCols = f.Select((name, i) => (name, i)).ToDictionary(x => x.name, x => x.i);
                    continue;
                }
                if (f.Count < _csvCols.Count) continue;
                double D(string col) => double.TryParse(f[_csvCols[col]], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;
                double t = D("elapsed_s");
                if (double.IsNaN(_runStartT) && D("iteration") >= 1)
                {
                    _runStartT = Chart.RunStart = t;
                    Chart.WarmupEnd = t + _run.Length.WarmupSeconds + (_run.Action == "run" ? RunPlanAdvisor.SettleSeconds(_run.Length.DurationSeconds, _run.Length.WarmupSeconds) : 0);
                }
                added |= _series.Add(t, D("private_bytes") / 1048576.0, D("working_set_bytes") / 1048576.0);
            }
            if (added) Chart.InvalidateVisual();
        }

        /// <summary>Lowest value of the latest window vs. the first one after warm-up. A momentary reading would only show the sawtooth.</summary>
        private string FloorChange()
        {
            double start = Chart.WarmupEnd, win = _run.Length.WindowSeconds;
            if (double.IsNaN(start) || _series.LastTime < start) return "预热中";
            if (_series.LastTime < start + 2 * win) return "—";
            var first = _series.Points.Where(p => p.T >= start && p.T < start + win).ToList();
            var last = _series.Points.Where(p => p.T > _series.LastTime - win).ToList();
            if (first.Count == 0 || last.Count == 0) return "—";
            double d = last.Min(p => p.Min) - first.Min(p => p.Min);
            return (d >= 0.05 ? "+" : d <= -0.05 ? "−" : "") + Num(Math.Abs(d)) + " MiB";
        }

        // ---------------------------------------------------------------- stop

        private async void BtnStop_Click(object sender, RoutedEventArgs e) => await RequestStopAsync(false);
        private async void BtnForce_Click(object sender, RoutedEventArgs e) => await RequestStopAsync(true);

        private async Task RequestStopAsync(bool force)
        {
            var run = _run;
            if (run == null) return;
            BtnStop.IsEnabled = false;
            BtnStop.Content = "正在停止";
            if (run.QueueTaskId.Length > 0 && !force)
            {
                _stopRequestedUtc = _stopRequestedUtc ?? DateTime.UtcNow;
                QueueFiles.Request(GuiSettings.PlanPath, QueueFiles.Skip + ":" + run.QueueTaskId);
                return;
            }
            if (run.Action == "verify-mock" || run.RunDir.Length == 0)
            {
                // Nothing has been measured yet, so there is nothing to save.
                await Task.Run(() => Win32Native.KillProcessTree(run.Pid));
                return;
            }
            _stopRequestedUtc = _stopRequestedUtc ?? DateTime.UtcNow;
            var psi = new ProcessStartInfo(CliPath, $"stop --run-dir {Quote(run.RunDir)}{(force ? " --force" : "")}") { StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            try
            {
                var r = await Task.Run(() => BoundedProcess.Run(psi, 20, p => p.Kill()));
                AppendLog((r.StdOut + r.StdErr).Trim());
            }
            catch (Exception ex) { AppendLog("停止请求没有发出：" + ex.Message); }
        }

        // ---------------------------------------------------------------- result

        private void FinishRun()
        {
            _poll.Stop();
            var run = _run;
            int? rc = run.ExitCode();
            _run = null;
            if (!_preview && run.QueueTaskId.Length == 0) ActiveRun.Clear();
            ShowResult(run, rc, RunProcess.Summary(run.RunDir));
        }

        private void ShowResult(ActiveRun run, int? rc, AnalysisSummary s)
        {
            _shown = run;
            SetLiveLayout(running: false);
            PanelNext.Children.Clear();
            PanelVerdicts.Children.Clear();
            TxtLead.Visibility = Visibility.Visible;

            if (run.Action == "verify-mock")
            {
                Head(rc == 0 ? VerdictStatus.Green : VerdictStatus.Red, rc == 0 ? "自检通过" : rc == null ? "自检没有完成" : "自检没有全部通过");
                TxtLead.Text = rc == 0 ? "11 组模拟测试（含 M7 显示对照、M8 FlaUI 桌面 UI 与编辑器深度巡检）全部与已知答案一致。" : "请查看下方日志里标为 FAIL 的项目。";
                return;
            }
            if (s == null)
            {
                bool stopped = rc == ExitCodes.UserAborted || _stopRequestedUtc.HasValue;
                Head(stopped ? VerdictStatus.NotEvaluated : VerdictStatus.Red,
                    stopped ? "已停止，没有开始压测" : rc == ExitCodes.PreflightError ? "工程没有通过检查，没有开始压测" : "运行意外中断，没有生成报告");
                TxtLead.Text = _errors.Count > 0 ? string.Join("\n", _errors.Distinct()) : stopped ? "" : "请查看下方日志。";
                ExpLog.IsExpanded = !stopped && _errors.Count == 0;
                return;
            }

            bool aborted = rc == ExitCodes.UserAborted;
            Head(string.IsNullOrEmpty(s.OverallStatus) ? VerdictStatus.NotEvaluated : s.OverallStatus, s.OverallHeadline);
            TxtLead.Text = (aborted ? "这次测试被提前停止，结论只针对已跑的部分。\n" : "") + $"共 {s.TotalRuns:N0} 轮，{RunPlanAdvisor.Format((long)s.ActualDurationSeconds)}。";

            foreach (var n in s.NextSteps) PanelNext.Children.Add(NextStepRow(n));
            if (s.AwaitingApproval > 0)
            {
                var approve = new Wpf.Ui.Controls.Button { Content = $"确认为基准（{s.AwaitingApproval} 个用例）", Margin = new Thickness(0, 4, 0, 4) };
                approve.Click += async (o, e) => { if (await ApproveAsync(run.RunDir, approve)) ShowResult(run, rc, RunProcess.Summary(run.RunDir)); };
                PanelNext.Children.Add(approve);
            }
            PanelNext.Visibility = Show(PanelNext.Children.Count > 0);
            foreach (var v in s.Verdicts) PanelVerdicts.Children.Add(VerdictRow(v, v == s.Verdicts.Last()));
        }

        private FrameworkElement NextStepRow(NextStep n)
        {
            var btn = new Wpf.Ui.Controls.Button { Content = "按此设置", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
            btn.Click += (s, e) => ApplyNextStep(n);
            DockPanel.SetDock(btn, Dock.Right);
            var text = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "下一步：" + n.Title, FontWeight = FontWeights.SemiBold },
                    new TextBlock { Text = n.Why, Style = (Style)FindResource("Muted"), Margin = new Thickness(0, 2, 0, 0) }
                }
            };
            var b = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Padding = new Thickness(16, 12, 14, 12), Margin = new Thickness(0, 0, 0, 8), Child = new DockPanel { Children = { btn, text } } };
            b.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            return b;
        }

        private void ApplyNextStep(NextStep n)
        {
            var len = _cfg.LengthFor(n.Mode);
            len.DurationSeconds = n.DurationSeconds;
            len.WarmupSeconds = n.WarmupSeconds;
            len.WindowSeconds = n.WindowSeconds;
            ModeOption(n.Mode).IsChecked = true;
            _cfg.Mode = n.Mode;
            SaveSettings();
            BtnNew_Click(this, null);
        }

        private FrameworkElement VerdictRow(DimensionVerdict v, bool last)
        {
            var g = new Grid { Margin = new Thickness(0, 10, 0, 10) };
            foreach (double w in new[] { 118.0, 112.0 }) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var name = new TextBlock { Text = VerdictNames.For(v.Dimension), FontWeight = FontWeights.SemiBold };
            var label = new TextBlock { Text = Theme.StatusText(v.Status), FontWeight = FontWeights.SemiBold, Margin = new Thickness(7, 0, 0, 0) };
            label.SetResourceReference(TextBlock.ForegroundProperty, Theme.StatusBrushKey(v.Status));
            var status = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Children = { Theme.StatusIcon(v.Status, 17), label } };
            var reason = new TextBlock { Text = v.Reason, TextWrapping = TextWrapping.Wrap, ToolTip = v.Evidence };
            Grid.SetColumn(status, 1);
            Grid.SetColumn(reason, 2);
            g.Children.Add(name);
            g.Children.Add(status);
            g.Children.Add(reason);
            var b = new Border { BorderThickness = new Thickness(0, 1, 0, last ? 1 : 0), Child = g };
            b.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            return b;
        }

        private void BtnReport_Click(object sender, RoutedEventArgs e) => Open(ReportPath(_shown?.RunDir));
        private void BtnFolder_Click(object sender, RoutedEventArgs e) => Open(_shown?.RunDir ?? "");

        private void BtnNew_Click(object sender, RoutedEventArgs e)
        {
            _showLive = false;
            _refreshSettings.ForEach(a => a());
            TabRun.IsChecked = true;
            ShowPage();
            PageSetup.ScrollToTop();
        }
    }
}
