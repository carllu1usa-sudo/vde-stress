using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VdeStress.Common;
using TextBlock = System.Windows.Controls.TextBlock;

namespace VdeStress.Gui
{
    public partial class MainWindow
    {
        private bool _loadingSchedUi;
        private ScheduleRunStatus _schedStatus;
        private string _lastSchedSessionDir = "";

        private void InitSchedulePage()
        {
            _loadingSchedUi = true;
            TxtSchedName.Text = string.IsNullOrWhiteSpace(_cfg.ScheduleName) ? "压测计划" : _cfg.ScheduleName;
            ChkSchedTimed.IsChecked = !string.IsNullOrWhiteSpace(_cfg.ScheduleStartAt);
            TxtSchedStartAt.Text = _cfg.ScheduleStartAt ?? "";
            TxtSchedStartAt.IsEnabled = ChkSchedTimed.IsChecked == true;
            NumSchedCooldown.Value = Math.Max(0, _cfg.ScheduleCooldownSeconds);
            ChkSchedStopOnFail.IsChecked = _cfg.ScheduleStopOnFailure;
            _loadingSchedUi = false;
            RefreshSchedulePage();
        }

        private bool IsScheduleRunning => _run != null && _run.Action == "schedule";

        private void ScheduleOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading || _loadingSchedUi) return;
            _cfg.ScheduleName = (TxtSchedName.Text ?? "").Trim();
            bool timed = ChkSchedTimed.IsChecked == true;
            TxtSchedStartAt.IsEnabled = timed && !IsScheduleRunning;
            _cfg.ScheduleStartAt = timed ? (TxtSchedStartAt.Text ?? "").Trim() : "";
            _cfg.ScheduleStopOnFailure = ChkSchedStopOnFail.IsChecked == true;
            SaveSettings();
            UpdateScheduleSummary();
        }

        private void NumSchedCooldown_ValueChanged(object sender, Wpf.Ui.Controls.NumberBoxValueChangedEventArgs e)
        {
            if (_loading || _loadingSchedUi || NumSchedCooldown?.Value == null) return;
            _cfg.ScheduleCooldownSeconds = Math.Max(0, (int)NumSchedCooldown.Value.Value);
            SaveSettings();
            UpdateScheduleSummary();
        }

        private void BtnAddToSchedule_Click(object sender, RoutedEventArgs e)
        {
            if (!ProjectReady) return;
            var len = Length;
            var item = new ScheduledTaskItem
            {
                TargetKind = _cfg.UseMock ? "mock" : "vde",
                ProjectPath = _cfg.UseMock ? "" : _cfg.ProjectPath,
                Label = !string.IsNullOrWhiteSpace(_cfg.RunLabel) ? _cfg.RunLabel : ProjectName,
                Mode = _cfg.Mode,
                DurationSeconds = len.DurationSeconds,
                WarmupSeconds = len.WarmupSeconds,
                WindowSeconds = len.WindowSeconds,
                SampleIntervalMs = _cfg.SampleMs,
                AllowedGrowthMiBPerHour = _cfg.AllowedGrowthMiBPerHour,
                AllowSideEffects = _cfg.AllowSideEffects,
                StrictChildException = _cfg.StrictChildException,
                SymbolPath = _cfg.SymbolPath
            };
            _cfg.ScheduleTasks.Add(item);
            SaveSettings();
            UpdateScheduleTabHeader();
            TxtStartHint.Text = $"已加入计划队列（共 {_cfg.ScheduleTasks.Count} 项），切换到顶部“计划”页可编辑顺序并逐个运行。";
        }

        private void AddProjectsToSchedule(IEnumerable<string> paths)
        {
            var len = _cfg.LengthFor(_cfg.Mode);
            int added = 0;
            foreach (string raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw)) continue;
                if (!raw.EndsWith(".tolb", StringComparison.OrdinalIgnoreCase)) continue;
                _cfg.ScheduleTasks.Add(new ScheduledTaskItem
                {
                    TargetKind = "vde",
                    ProjectPath = raw,
                    Label = Path.GetFileNameWithoutExtension(raw),
                    Mode = _cfg.Mode,
                    DurationSeconds = len.DurationSeconds,
                    WarmupSeconds = len.WarmupSeconds,
                    WindowSeconds = len.WindowSeconds,
                    SampleIntervalMs = _cfg.SampleMs,
                    AllowedGrowthMiBPerHour = _cfg.AllowedGrowthMiBPerHour,
                    AllowSideEffects = _cfg.AllowSideEffects,
                    StrictChildException = _cfg.StrictChildException,
                    SymbolPath = _cfg.SymbolPath
                });
                added++;
            }
            if (added > 0)
            {
                SaveSettings();
                RefreshSchedulePage();
            }
        }

        private void BtnSchedAddFiles_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "VDE 工程 (*.tolb)|*.tolb",
                Title = "选择一个或多个 VDE 工程加入计划",
                Multiselect = true
            };
            string examples = Path.Combine(_cfg.VdeRoot, @"Examples\ToolBlocks");
            if (Directory.Exists(examples)) dlg.InitialDirectory = examples;
            if (dlg.ShowDialog(this) == true)
                AddProjectsToSchedule(dlg.FileNames);
        }

        private void BtnSchedAddMock_Click(object sender, RoutedEventArgs e)
        {
            _cfg.ScheduleTasks.Add(new ScheduledTaskItem
            {
                TargetKind = "mock",
                ProjectPath = "",
                Label = $"模拟任务_{_cfg.ScheduleTasks.Count + 1}",
                Mode = "run",
                DurationSeconds = 60,
                WarmupSeconds = 10,
                WindowSeconds = 10,
                SampleIntervalMs = _cfg.SampleMs,
                AllowedGrowthMiBPerHour = _cfg.AllowedGrowthMiBPerHour
            });
            SaveSettings();
            RefreshSchedulePage();
        }

        private void BtnSchedClear_Click(object sender, RoutedEventArgs e)
        {
            if (IsScheduleRunning) return;
            _cfg.ScheduleTasks.Clear();
            _schedStatus = null;
            SaveSettings();
            RefreshSchedulePage();
        }

        private void UpdateScheduleTabHeader()
        {
            if (TabSchedule == null) return;
            int n = _cfg.ScheduleTasks?.Count ?? 0;
            TabSchedule.Content = n > 0 ? $"计划 ({n})" : "计划";
        }

        private void UpdateScheduleSummary()
        {
            UpdateScheduleTabHeader();
            if (TxtSchedSummary == null) return;

            var tasks = _cfg.ScheduleTasks ?? new List<ScheduledTaskItem>();
            var enabled = tasks.Where(t => t.Enabled).ToList();
            long estSec = 0;
            foreach (var t in enabled)
            {
                estSec += t.Mode == "bisect" ? (long)t.DurationSeconds * 12 : t.DurationSeconds;
            }
            if (enabled.Count > 1) estSec += (enabled.Count - 1) * Math.Max(0, _cfg.ScheduleCooldownSeconds);

            string timeWarn = "";
            if (ChkSchedTimed.IsChecked == true)
            {
                string raw = (TxtSchedStartAt.Text ?? "").Trim();
                if (raw.Length == 0)
                    timeWarn = " · 请填写定时开始时间（如 22:30）";
                else if (!ScheduleTimeHelper.TryResolveStartTime(raw, DateTime.Now, out DateTime? target, out string err))
                    timeWarn = " · " + err;
                else if (target.HasValue)
                    timeWarn = $" · 预计 {target.Value:MM-dd HH:mm} 启动";
            }

            TxtSchedSummary.Text = enabled.Count == 0
                ? "尚未添加启用任务。可点右侧“添加工程…”，或在“测试”页点“加入计划”，也可直接拖入多个 .tolb。"
                : $"共 {tasks.Count} 项（启用 {enabled.Count} 项）· 预计总耗时约 {RunPlanAdvisor.Format(estSec)}{timeWarn}";

            bool busy = _run != null;
            bool validStart = ChkSchedTimed.IsChecked != true
                || (TxtSchedStartAt.Text.Trim().Length > 0 && ScheduleTimeHelper.TryResolveStartTime(TxtSchedStartAt.Text.Trim(), DateTime.Now, out _, out _));
            bool missingFile = !_preview && enabled.Any(t => t.TargetKind == "vde" && !File.Exists(t.ProjectPath));

            BtnSchedStart.IsEnabled = !busy && enabled.Count > 0 && validStart && !missingFile;
            BtnSchedAddFiles.IsEnabled = !IsScheduleRunning;
            BtnSchedAddMock.IsEnabled = !IsScheduleRunning;
            BtnSchedClear.IsEnabled = !IsScheduleRunning && tasks.Count > 0;
            TxtSchedName.IsEnabled = !IsScheduleRunning;
            ChkSchedTimed.IsEnabled = !IsScheduleRunning;
            TxtSchedStartAt.IsEnabled = !IsScheduleRunning && ChkSchedTimed.IsChecked == true;
            NumSchedCooldown.IsEnabled = !IsScheduleRunning;
            ChkSchedStopOnFail.IsEnabled = !IsScheduleRunning;

            if (busy && !IsScheduleRunning) TxtSchedHint.Text = "“测试”页有单次任务正在运行，请等待其结束。";
            else if (missingFile) TxtSchedHint.Text = "队列中存在找不到文件的 .tolb 工程，请移除或禁用后再开始。";
            else if (!validStart) TxtSchedHint.Text = "定时开始时间格式有误（示例：22:30 或 2026-12-29 22:30）。";
            else if (IsScheduleRunning) TxtSchedHint.Text = "关闭窗口也不会中断后台计划队列，下次打开会自动接续。";
            else TxtSchedHint.Text = "每项任务独立进程隔离运行，互不干扰，结束后自动生成汇总报告。";
        }

        private void RefreshSchedulePage()
        {
            if (PanelScheduleTasks == null) return;
            PanelScheduleTasks.Children.Clear();

            var tasks = _cfg.ScheduleTasks ?? new List<ScheduledTaskItem>();
            if (tasks.Count == 0)
            {
                PanelScheduleTasks.Children.Add(new TextBlock
                {
                    Text = "队列为空。点击上方“添加工程…”一次多选多个 .tolb，或把多个 .tolb 直接拖进窗口。",
                    Style = (Style)FindResource("Muted"),
                    Margin = new Thickness(6, 22, 6, 22),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }
            else
            {
                for (int i = 0; i < tasks.Count; i++)
                {
                    var task = tasks[i];
                    var outcome = _schedStatus?.Results?.FirstOrDefault(r => r.TaskId == task.Id)
                        ?? (_schedStatus != null && i < _schedStatus.Results.Count ? _schedStatus.Results[i] : null);
                    PanelScheduleTasks.Children.Add(BuildScheduleRow(task, i, tasks.Count, outcome));
                }
            }

            UpdateScheduleSummary();
        }

        private FrameworkElement BuildScheduleRow(ScheduledTaskItem task, int index, int total, ScheduleTaskOutcome outcome)
        {
            bool locked = IsScheduleRunning;
            bool isMock = string.Equals(task.TargetKind, "mock", StringComparison.OrdinalIgnoreCase);
            bool fileExists = isMock || _preview || File.Exists(task.ProjectPath);

            var root = new StackPanel { Margin = new Thickness(0, 10, 0, 10) };

            // Top line: Enable checkbox + index + name + status badge + reorder/delete/report actions
            var top = new DockPanel();
            var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(rightBtns, Dock.Right);

            if (outcome != null && !string.IsNullOrEmpty(outcome.ReportPath) && File.Exists(outcome.ReportPath))
            {
                var btnRep = new Wpf.Ui.Controls.Button { Content = "查看报告", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
                string rp = outcome.ReportPath;
                btnRep.Click += (s, e) => Open(rp);
                rightBtns.Children.Add(btnRep);
            }

            if (!locked)
            {
                var btnUp = new Wpf.Ui.Controls.Button { Content = "↑", Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 4, 0), IsEnabled = index > 0, ToolTip = "上移" };
                btnUp.Click += (s, e) => { SwapTasks(index, index - 1); };
                var btnDown = new Wpf.Ui.Controls.Button { Content = "↓", Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 4, 0), IsEnabled = index < total - 1, ToolTip = "下移" };
                btnDown.Click += (s, e) => { SwapTasks(index, index + 1); };
                var btnDup = new Wpf.Ui.Controls.Button { Content = "复制", Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 4, 0), ToolTip = "复制为一项新任务（可改不同测试模式/时长）" };
                btnDup.Click += (s, e) => DuplicateTask(index);
                var btnDel = new Wpf.Ui.Controls.Button { Content = "删除", Padding = new Thickness(9, 4, 9, 4) };
                btnDel.Click += (s, e) => { _cfg.ScheduleTasks.RemoveAt(index); SaveSettings(); RefreshSchedulePage(); };
                rightBtns.Children.Add(btnUp);
                rightBtns.Children.Add(btnDown);
                rightBtns.Children.Add(btnDup);
                rightBtns.Children.Add(btnDel);
            }
            top.Children.Add(rightBtns);

            var leftInfo = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var chk = new CheckBox { IsChecked = task.Enabled, IsEnabled = !locked, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            chk.Click += (s, e) => { task.Enabled = chk.IsChecked == true; SaveSettings(); UpdateScheduleSummary(); };
            leftInfo.Children.Add(chk);
            leftInfo.Children.Add(new TextBlock { Text = $"#{index + 1}", Style = (Style)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });

            var nameTb = new TextBlock
            {
                Text = task.DisplayName(),
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = isMock ? "内置模拟工程" : task.ProjectPath
            };
            if (!fileExists) nameTb.SetResourceReference(TextBlock.ForegroundProperty, "StBad");
            leftInfo.Children.Add(nameTb);

            if (!fileExists)
            {
                var miss = new TextBlock { Text = "（找不到文件）", Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                miss.SetResourceReference(TextBlock.ForegroundProperty, "StBad");
                leftInfo.Children.Add(miss);
            }

            if (outcome != null)
            {
                var statusChip = BuildOutcomeChip(outcome);
                statusChip.Margin = new Thickness(12, 0, 0, 0);
                leftInfo.Children.Add(statusChip);
            }

            top.Children.Add(leftInfo);
            root.Children.Add(top);

            // Second line: inline editable Mode + Duration preset + Flags
            var controls = new WrapPanel { Margin = new Thickness(28, 7, 0, 0), VerticalAlignment = VerticalAlignment.Center };

            var cmbMode = new ComboBox { Width = 122, MinHeight = 34, VerticalContentAlignment = VerticalAlignment.Center, IsEnabled = !locked, Margin = new Thickness(0, 0, 8, 2) };
            cmbMode.Items.Add(new ComboBoxItem { Content = "标准压测", Tag = "run" });
            cmbMode.Items.Add(new ComboBoxItem { Content = "追因", Tag = "diagnose" });
            cmbMode.Items.Add(new ComboBoxItem { Content = "工具定位", Tag = "bisect" });
            cmbMode.SelectedIndex = task.Mode == "diagnose" ? 1 : task.Mode == "bisect" ? 2 : 0;

            var cmbLen = new ComboBox { Width = 172, MinHeight = 34, VerticalContentAlignment = VerticalAlignment.Center, IsEnabled = !locked, Margin = new Thickness(0, 0, 12, 2) };
            PopulateDurationCombo(cmbLen, task);

            cmbMode.SelectionChanged += (s, e) =>
            {
                if (cmbMode.SelectedItem is ComboBoxItem ci && ci.Tag is string newMode && newMode != task.Mode)
                {
                    task.Mode = newMode;
                    var defLen = _cfg.LengthFor(newMode);
                    task.DurationSeconds = defLen.DurationSeconds;
                    task.WarmupSeconds = defLen.WarmupSeconds;
                    task.WindowSeconds = defLen.WindowSeconds;
                    SaveSettings();
                    RefreshSchedulePage();
                }
            };

            cmbLen.SelectionChanged += (s, e) =>
            {
                if (cmbLen.SelectedItem is ComboBoxItem ci && ci.Tag is RunLength rl)
                {
                    task.DurationSeconds = rl.DurationSeconds;
                    task.WarmupSeconds = rl.WarmupSeconds;
                    task.WindowSeconds = rl.WindowSeconds;
                    SaveSettings();
                    UpdateScheduleSummary();
                }
            };

            var chkSide = new CheckBox { Content = "允许副作用", IsChecked = task.AllowSideEffects, IsEnabled = !locked, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 2) };
            chkSide.Click += (s, e) => { task.AllowSideEffects = chkSide.IsChecked == true; SaveSettings(); };

            var chkStrict = new CheckBox { Content = "严格子异常", IsChecked = task.StrictChildException, IsEnabled = !locked, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 2) };
            chkStrict.Click += (s, e) => { task.StrictChildException = chkStrict.IsChecked == true; SaveSettings(); };

            controls.Children.Add(cmbMode);
            controls.Children.Add(cmbLen);
            controls.Children.Add(chkSide);
            controls.Children.Add(chkStrict);

            string pathSub = isMock ? "内置模拟工程" : task.ProjectPath;
            controls.Children.Add(new TextBlock
            {
                Text = pathSub,
                Style = (Style)FindResource("Muted"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 340,
                ToolTip = pathSub
            });
            root.Children.Add(controls);

            // Optional third line: outcome summary when completed/failed
            if (outcome != null && (outcome.Status == "Completed" || outcome.Status == "Error" || outcome.Status == "Aborted"))
            {
                var parts = new List<string>();
                if (!string.IsNullOrEmpty(outcome.OverallHeadline)) parts.Add(outcome.OverallHeadline);
                if (!string.IsNullOrEmpty(outcome.ErrorMessage)) parts.Add(outcome.ErrorMessage);
                if (outcome.TotalRuns > 0) parts.Add($"{outcome.TotalRuns:N0} 轮（{RunPlanAdvisor.Format((long)outcome.ActualDurationSeconds)}）");
                if (outcome.LatencyP50Ms > 0) parts.Add($"中位 {Num(outcome.LatencyP50Ms)} ms");
                if (outcome.SteadyP50PrivateMiB > 0) parts.Add($"内存 {Num(outcome.SteadyP50PrivateMiB, 0)} MiB");
                if (outcome.TrendEvaluated) parts.Add($"斜率 {(outcome.HacSlopeMiBPerHour >= 0 ? "+" : "−")}{Num(Math.Abs(outcome.HacSlopeMiBPerHour), 2)} MiB/时");
                if (parts.Count > 0)
                {
                    root.Children.Add(new TextBlock
                    {
                        Text = string.Join("　", parts),
                        Style = (Style)FindResource("Muted"),
                        Margin = new Thickness(28, 5, 0, 0)
                    });
                }
            }

            var border = new Border { BorderThickness = new Thickness(0, index == 0 ? 0 : 1, 0, 0), Child = root };
            border.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            return border;
        }

        private static FrameworkElement BuildOutcomeChip(ScheduleTaskOutcome o)
        {
            string label, brushKey;
            switch (o.Status)
            {
                case "Running": label = "运行中"; brushKey = "SeriesBrush"; break;
                case "Pending": label = "排队中"; brushKey = "TextFillColorSecondaryBrush"; break;
                case "Skipped": label = "已跳过"; brushKey = "TextFillColorSecondaryBrush"; break;
                case "Aborted": label = "已停止"; brushKey = "TextFillColorSecondaryBrush"; break;
                case "Error": label = "失败"; brushKey = "StBad"; break;
                default:
                    string st = string.IsNullOrEmpty(o.OverallStatus) ? VerdictStatus.NotEvaluated : o.OverallStatus;
                    label = Theme.StatusText(st);
                    brushKey = Theme.StatusBrushKey(st);
                    break;
            }
            var tb = new TextBlock { Text = label, FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            tb.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            return tb;
        }

        private static void PopulateDurationCombo(ComboBox cmb, ScheduledTaskItem task)
        {
            string mode = Presets.ContainsKey(task.Mode) ? task.Mode : "run";
            var list = Presets[mode].ToList();
            var cur = new RunLength(task.DurationSeconds, task.WarmupSeconds, task.WindowSeconds);
            bool matched = false;
            int selIdx = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                string prefix = mode == "bisect" ? "每步 " : "";
                cmb.Items.Add(new ComboBoxItem { Content = prefix + RunPlanAdvisor.Format(p.DurationSeconds), Tag = p });
                if (Same(p, cur)) { selIdx = i; matched = true; }
            }
            if (!matched)
            {
                string prefix = mode == "bisect" ? "每步 " : "";
                cmb.Items.Add(new ComboBoxItem { Content = prefix + RunPlanAdvisor.Format(cur.DurationSeconds) + "（自定义）", Tag = cur });
                selIdx = cmb.Items.Count - 1;
            }
            cmb.SelectedIndex = selIdx;
        }

        private void SwapTasks(int a, int b)
        {
            if (a < 0 || b < 0 || a >= _cfg.ScheduleTasks.Count || b >= _cfg.ScheduleTasks.Count) return;
            var tmp = _cfg.ScheduleTasks[a];
            _cfg.ScheduleTasks[a] = _cfg.ScheduleTasks[b];
            _cfg.ScheduleTasks[b] = tmp;
            SaveSettings();
            RefreshSchedulePage();
        }

        private void DuplicateTask(int idx)
        {
            var src = _cfg.ScheduleTasks[idx];
            var copy = Utilities.FromJson<ScheduledTaskItem>(Utilities.ToJson(src));
            copy.Id = Guid.NewGuid().ToString("N").Substring(0, 8);
            copy.Label = src.DisplayName() + "_2";
            _cfg.ScheduleTasks.Insert(idx + 1, copy);
            SaveSettings();
            RefreshSchedulePage();
        }

        // ---------------------------------------------------------------- schedule execution

        private void BtnSchedStart_Click(object sender, RoutedEventArgs e)
        {
            if (_run != null || !EnsureCli()) return;
            var enabled = _cfg.ScheduleTasks.Where(t => t.Enabled).ToList();
            if (enabled.Count == 0) return;

            var plan = new ScheduledTaskPlan
            {
                Name = string.IsNullOrWhiteSpace(_cfg.ScheduleName) ? "压测计划" : _cfg.ScheduleName,
                StartAtLocal = ChkSchedTimed.IsChecked == true ? (TxtSchedStartAt.Text ?? "").Trim() : "",
                StopOnFailure = ChkSchedStopOnFail.IsChecked == true,
                CooldownSeconds = Math.Max(0, _cfg.ScheduleCooldownSeconds),
                OutputRoot = _cfg.OutputRoot,
                VdeRoot = _cfg.VdeRoot,
                SymbolPath = _cfg.SymbolPath,
                Tasks = _cfg.ScheduleTasks.ToList()
            };

            if (!ScheduleTimeHelper.TryResolveStartTime(plan.StartAtLocal, DateTime.Now, out _, out string err))
            {
                TxtSchedHint.Text = err;
                return;
            }

            try
            {
                Directory.CreateDirectory(_cfg.OutputRoot);
                string planDir = Path.Combine(GuiSettings.DataDir, "plans");
                string logDir = Path.Combine(GuiSettings.DataDir, "logs");
                Directory.CreateDirectory(planDir);
                Directory.CreateDirectory(logDir);

                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                string planPath = Path.Combine(planDir, $"plan_{stamp}.json");
                string logPath = Path.Combine(logDir, $"schedule_{stamp}.log");
                Utilities.WriteJsonAtomic(planPath, plan);

                string args = $"schedule --plan {Quote(planPath)} --out {Quote(_cfg.OutputRoot)}";
                using (var p = Process.Start(new ProcessStartInfo(CliPath, $"{args} --log-file {Quote(logPath)}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                }))
                {
                    var run = new ActiveRun
                    {
                        Action = "schedule",
                        Title = $"计划：{plan.Name}（{enabled.Count} 项）",
                        LogPath = logPath,
                        Pid = p.Id,
                        ProcessStartUtc = p.StartTime.ToUniversalTime()
                    };
                    run.Save();
                    AttachScheduleRun(run, "> vde-stress " + args);
                }
            }
            catch (Exception ex)
            {
                TxtSchedHint.Text = "无法启动计划：" + ex.Message;
            }
        }

        private void AttachScheduleRun(ActiveRun run, string firstLine)
        {
            _run = _shown = run;
            _log = new FileTail(run.LogPath);
            _schedStatus = null;
            _errors.Clear();
            _stopRequestedUtc = null;

            TxtSchedLog.Text = firstLine.Length > 0 ? firstLine + Environment.NewLine : "";
            ExpSchedLog.Visibility = Visibility.Visible;
            PanelSchedLive.Visibility = Visibility.Visible;
            SchedHeadIcon.Content = null;
            TxtSchedLiveHead.Text = "正在启动计划队列…";
            TxtSchedLiveStep.Text = "";
            TxtSchedLiveDetail.Text = "";
            BarSchedProgress.IsIndeterminate = true;

            BtnSchedStart.Visibility = Visibility.Collapsed;
            BtnSchedStop.Visibility = Visibility.Visible;
            BtnSchedStop.IsEnabled = true;
            BtnSchedStop.Content = "停止计划";
            BtnSchedForce.Visibility = Visibility.Collapsed;
            BtnSchedReport.Visibility = Visibility.Collapsed;
            BtnSchedFolder.Visibility = Visibility.Collapsed;

            TabSchedule.IsChecked = true;
            ShowPage();
            RefreshSchedulePage();
            _poll.Start();
        }

        private void PollScheduleRun()
        {
            if (_run == null) return;
            bool alive = _run.IsAlive();
            try
            {
                var lines = _log.ReadNewLines();
                if (lines.Length > 0)
                {
                    foreach (string line in lines)
                    {
                        if (line.StartsWith("[会话] ", StringComparison.Ordinal))
                        {
                            _run.RunDir = line.Substring(5).Trim();
                            _lastSchedSessionDir = _run.RunDir;
                            _run.Save();
                        }
                    }
                    if (TxtSchedLog.Text.Length > 400000) TxtSchedLog.Text = TxtSchedLog.Text.Substring(TxtSchedLog.Text.Length - 200000);
                    TxtSchedLog.AppendText(string.Join(Environment.NewLine, lines) + Environment.NewLine);
                    TxtSchedLog.ScrollToEnd();
                }

                if (_run.RunDir.Length > 0) ReadScheduleStatus(_run.RunDir);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (JsonException) { }

            if (_stopRequestedUtc.HasValue && (DateTime.UtcNow - _stopRequestedUtc.Value).TotalSeconds > 30)
                BtnSchedForce.Visibility = Visibility.Visible;
            if (!alive) FinishScheduleRun();
        }

        private void ReadScheduleStatus(string sessionDir)
        {
            string stPath = Path.Combine(sessionDir, "schedule-status.json");
            if (!File.Exists(stPath)) return;
            var st = Utilities.FromJson<ScheduleRunStatus>(File.ReadAllText(stPath, Encoding.UTF8));
            if (st == null) return;

            bool changed = _schedStatus == null
                || _schedStatus.CompletedCount != st.CompletedCount
                || _schedStatus.CurrentTaskIndex != st.CurrentTaskIndex
                || _schedStatus.State != st.State;
            _schedStatus = st;
            if (changed) RefreshSchedulePage();

            PanelSchedLive.Visibility = Visibility.Visible;
            int total = Math.Max(1, st.TotalEnabled);
            TxtSchedLiveStep.Text = $"已完成 {st.CompletedCount} / {st.TotalEnabled} 项";

            if (_stopRequestedUtc.HasValue)
            {
                TxtSchedLiveHead.Text = "正在停止计划…";
                TxtSchedLiveDetail.Text = "等待当前任务保存数据并生成汇总报告。";
                return;
            }

            if (st.State == "Waiting")
            {
                TxtSchedLiveHead.Text = $"等待定时启动：{st.ScheduledStartLocal}";
                if (DateTime.TryParse(st.ScheduledStartUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var targetUtc))
                {
                    double rem = Math.Max(0, (targetUtc - DateTime.UtcNow).TotalSeconds);
                    TxtSchedLiveDetail.Text = $"距离开始还剩 {Clock(rem)}，期间保持电脑不休眠。";
                }
                BarSchedProgress.IsIndeterminate = true;
                return;
            }

            if (st.CurrentTaskIndex >= 0 && st.CurrentTaskIndex < st.Results.Count)
            {
                var cur = st.Results[st.CurrentTaskIndex];
                TxtSchedLiveHead.Text = $"正在执行：{cur.Label}（{ModeName(cur.Mode)}）";
                string liveDetail = ReadActiveSubTaskSummary(sessionDir, cur);
                TxtSchedLiveDetail.Text = liveDetail;
                BarSchedProgress.IsIndeterminate = false;
                BarSchedProgress.Value = Math.Min(99, 100.0 * st.CompletedCount / total);
            }
        }

        private static string ReadActiveSubTaskSummary(string sessionDir, ScheduleTaskOutcome cur)
        {
            string tasksRoot = Path.Combine(sessionDir, "tasks");
            if (!Directory.Exists(tasksRoot)) return "正在准备环境与工程副本…";
            var newest = new DirectoryInfo(tasksRoot).GetDirectories().OrderByDescending(d => d.CreationTimeUtc).FirstOrDefault();
            if (newest == null) return "正在准备环境与工程副本…";

            string dir = newest.FullName;
            string trials = Path.Combine(dir, "t");
            if (Directory.Exists(trials))
                dir = new DirectoryInfo(trials).GetDirectories().OrderByDescending(d => d.CreationTimeUtc).FirstOrDefault()?.FullName ?? dir;

            string statusPath = Path.Combine(dir, "status.json");
            if (!File.Exists(statusPath)) return "正在检查并加载工程…";

            var jo = JObject.Parse(File.ReadAllText(statusPath, Encoding.UTF8));
            double elapsed = (double?)jo["elapsed_s"] ?? 0;
            int iter = (int?)jo["iteration"] ?? 0;
            double mem = (double?)jo["private_mib"] ?? 0;
            double ms = (double?)jo["last_elapsed_ms"] ?? 0;
            int hnd = (int?)jo["handles"] ?? 0;
            return $"已运行 {Clock(elapsed)} / 目标 {RunPlanAdvisor.Format(cur.DurationSeconds)}　第 {iter:N0} 轮　单轮 {Num(ms)} ms　内存 {Num(mem)} MiB　句柄 {hnd:N0}";
        }

        private void FinishScheduleRun()
        {
            _poll.Stop();
            var run = _run;
            _run = null;
            if (!_preview) ActiveRun.Clear();

            if (run != null && run.RunDir.Length > 0)
            {
                _lastSchedSessionDir = run.RunDir;
                try { ReadScheduleStatus(run.RunDir); } catch { }
            }

            BtnSchedStart.Visibility = Visibility.Visible;
            BtnSchedStop.Visibility = Visibility.Collapsed;
            BtnSchedForce.Visibility = Visibility.Collapsed;

            string reportHtml = !string.IsNullOrEmpty(_schedStatus?.SummaryReportPath)
                ? _schedStatus.SummaryReportPath
                : ReportPath(_lastSchedSessionDir);
            BtnSchedReport.Visibility = Show(File.Exists(reportHtml));
            BtnSchedFolder.Visibility = Show(Directory.Exists(_lastSchedSessionDir));

            BarSchedProgress.IsIndeterminate = false;
            BarSchedProgress.Value = 100;

            if (_schedStatus != null)
            {
                string st = _schedStatus.FailedCount > 0 ? VerdictStatus.Red
                    : _schedStatus.WarnCount > 0 ? VerdictStatus.Yellow
                    : _schedStatus.State == "Aborted" ? VerdictStatus.NotEvaluated
                    : VerdictStatus.Green;
                SchedHeadIcon.Content = Theme.StatusIcon(st, 22);
                TxtSchedLiveHead.Text = _schedStatus.State == "Aborted"
                    ? $"计划已停止（完成 {_schedStatus.CompletedCount}/{_schedStatus.TotalEnabled} 项）"
                    : _schedStatus.FailedCount > 0
                        ? $"计划结束：{_schedStatus.FailedCount} 项异常，{_schedStatus.WarnCount} 项需关注，{_schedStatus.PassedCount} 项通过"
                        : _schedStatus.WarnCount > 0
                            ? $"计划结束：{_schedStatus.WarnCount} 项需关注，{_schedStatus.PassedCount} 项通过"
                            : $"计划全部通过（共 {_schedStatus.CompletedCount} 项）";
                TxtSchedLiveDetail.Text = "点击“打开汇总报告”查看全部工程对比，或直接点击每项右侧“查看报告”。";
            }
            else
            {
                SchedHeadIcon.Content = Theme.StatusIcon(VerdictStatus.Red, 22);
                TxtSchedLiveHead.Text = "计划未正常完成，请展开下方日志查看原因";
            }

            RefreshSchedulePage();
        }

        private async void BtnSchedStop_Click(object sender, RoutedEventArgs e)
        {
            BtnSchedStop.IsEnabled = false;
            BtnSchedStop.Content = "正在停止";
            await RequestStopAsync(false);
        }

        private void BtnSchedReport_Click(object sender, RoutedEventArgs e)
        {
            string p = !string.IsNullOrEmpty(_schedStatus?.SummaryReportPath) ? _schedStatus.SummaryReportPath : ReportPath(_lastSchedSessionDir);
            if (File.Exists(p)) Open(p);
        }

        private void BtnSchedFolder_Click(object sender, RoutedEventArgs e)
        {
            if (Directory.Exists(_lastSchedSessionDir)) Open(_lastSchedSessionDir);
        }
    }
}
