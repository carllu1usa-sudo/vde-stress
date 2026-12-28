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
using Newtonsoft.Json;
using VdeStress.Common;
using TextBlock = System.Windows.Controls.TextBlock;

namespace VdeStress.Gui
{
    public partial class MainWindow
    {
        private sealed class HistoryItem
        {
            public string Dir;
            public DateTime When;
            public AnalysisSummary S;
            public ScheduleRunStatus Sched;
        }

        private int _historyRequest;

        private async void RefreshHistory()
        {
            int request = ++_historyRequest;
            string root = _cfg.OutputRoot;
            if (PanelHistory.Children.Count == 0) TxtHistoryInfo.Text = "正在读取…";
            var items = await Task.Run(() => LoadHistory(root));
            if (request != _historyRequest) return;

            PanelHistory.Children.Clear();
            TxtHistoryInfo.Text = items.Count == 0 ? $"{root} 里还没有结果。" : $"{root}，最近 {items.Count} 次";
            foreach (var it in items) PanelHistory.Children.Add(it.Sched != null ? ScheduleHistoryRow(it) : HistoryRow(it));
        }

        private static List<HistoryItem> LoadHistory(string root)
        {
            var list = new List<HistoryItem>();
            if (!Directory.Exists(root)) return list;
            var dirs = new DirectoryInfo(root).GetDirectories()
                .OrderByDescending(StartedAt)
                .Take(120);
            foreach (var d in dirs)
            {
                string schedFile = Path.Combine(d.FullName, "schedule-status.json");
                if (File.Exists(schedFile))
                {
                    try
                    {
                        var st = Utilities.FromJson<ScheduleRunStatus>(File.ReadAllText(schedFile, Encoding.UTF8));
                        if (st != null) list.Add(new HistoryItem { Dir = d.FullName, When = StartedAt(d), Sched = st });
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException) { }
                    continue;
                }

                string sumFile = Path.Combine(d.FullName, "analysis", "summary.json");
                if (!File.Exists(sumFile)) continue;
                try
                {
                    var s = Utilities.FromJson<AnalysisSummary>(File.ReadAllText(sumFile, Encoding.UTF8));
                    list.Add(new HistoryItem { Dir = d.FullName, When = StartedAt(d), S = s });
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException) { } // unreadable result: leave it out of the list
            }
            return list.Take(100).ToList();
        }

        private FrameworkElement ScheduleHistoryRow(HistoryItem it)
        {
            var st = it.Sched;
            string report = !string.IsNullOrEmpty(st.SummaryReportPath) ? st.SummaryReportPath : ReportPath(it.Dir);
            string overall = st.FailedCount > 0 ? VerdictStatus.Red
                : st.WarnCount > 0 ? VerdictStatus.Yellow
                : st.State == "Aborted" ? VerdictStatus.NotEvaluated
                : st.CompletedCount > 0 ? VerdictStatus.Green : VerdictStatus.NotEvaluated;

            var g = new Grid { Margin = new Thickness(0, 12, 0, 12) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = Theme.StatusIcon(overall, 19);
            icon.VerticalAlignment = VerticalAlignment.Top;
            icon.HorizontalAlignment = HorizontalAlignment.Left;
            icon.Margin = new Thickness(0, 1, 0, 0);
            g.Children.Add(icon);

            double totalSec = st.Results.Sum(r => r.ActualDurationSeconds);
            string head = $"计划：{st.PlanName}（完成 {st.CompletedCount}/{st.TotalEnabled} 项：通过 {st.PassedCount} · 关注 {st.WarnCount} · 异常 {st.FailedCount}）";
            string facts = $"{it.When:yyyy-MM-dd HH:mm}　计划任务　总耗时 {RunPlanAdvisor.Format((long)totalSec)}";
            var text = new StackPanel
            {
                Margin = new Thickness(0, 0, 16, 0),
                Children =
                {
                    new TextBlock { Text = head, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = Path.GetFileName(it.Dir), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0), FontSize = 13, ToolTip = it.Dir },
                    new TextBlock { Text = facts, Style = (Style)FindResource("Muted"), Margin = new Thickness(0, 2, 0, 0) }
                }
            };
            Grid.SetColumn(text, 1);
            g.Children.Add(text);

            var open = new Wpf.Ui.Controls.Button { Content = "打开汇总报告", IsEnabled = File.Exists(report) };
            open.Click += (o, e) => Open(report);
            var folder = new Wpf.Ui.Controls.Button { Content = "文件夹", Margin = new Thickness(8, 0, 0, 0) };
            folder.Click += (o, e) => Open(it.Dir);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { open, folder } };
            Grid.SetColumn(buttons, 2);
            g.Children.Add(buttons);

            var row = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = g };
            row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            return row;
        }

        // Not the time of the report: re-analysing an old run must not move it to the top.
        private static DateTime StartedAt(DirectoryInfo dir) =>
            dir.Name.Length >= 15 && DateTime.TryParseExact(dir.Name.Substring(0, 15), "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
                ? t : dir.CreationTime;

        private FrameworkElement HistoryRow(HistoryItem it)
        {
            var s = it.S;
            bool old = string.IsNullOrEmpty(s.OverallStatus);
            string report = ReportPath(it.Dir);

            var g = new Grid { Margin = new Thickness(0, 12, 0, 12) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = Theme.StatusIcon(old ? VerdictStatus.NotEvaluated : s.OverallStatus, 19);
            icon.VerticalAlignment = VerticalAlignment.Top;
            icon.HorizontalAlignment = HorizontalAlignment.Left;
            icon.Margin = new Thickness(0, 1, 0, 0);
            g.Children.Add(icon);

            string mode = s.Mode == "diagnose" ? "追因" : s.Mode == "bisect" ? "工具定位" : "标准压测";
            string facts = $"{it.When:yyyy-MM-dd HH:mm}　{mode}　{RunPlanAdvisor.Format((long)s.ActualDurationSeconds)}，{s.TotalRuns:N0} 轮　内存 {Num(s.SteadyP50PrivateMiB, 0)} MiB"
                + (s.TrendEvaluated ? $"　增长 {(s.HacSlopeMiBPerHour >= 0 ? "+" : "−")}{Num(Math.Abs(s.HacSlopeMiBPerHour), 2)} MiB/时" : "");
            var text = new StackPanel
            {
                Margin = new Thickness(0, 0, 16, 0),
                Children =
                {
                    new TextBlock { Text = old ? "旧版报告，重新分析后显示结论" : s.OverallHeadline, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = Path.GetFileName(it.Dir), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0), FontSize = 13, ToolTip = it.Dir },
                    new TextBlock { Text = facts, Style = (Style)FindResource("Muted"), Margin = new Thickness(0, 2, 0, 0) }
                }
            };
            Grid.SetColumn(text, 1);
            g.Children.Add(text);

            var open = new Wpf.Ui.Controls.Button { Content = "打开报告", IsEnabled = _preview || File.Exists(report) };
            open.Click += (o, e) => Open(report);
            var redo = new Wpf.Ui.Controls.Button { Content = "重新分析", Margin = new Thickness(8, 0, 0, 0), ToolTip = "用当前版本重新计算这次的结论，不重跑工程" };
            redo.Click += async (o, e) => await ReanalyzeAsync(it.Dir, redo);
            var folder = new Wpf.Ui.Controls.Button { Content = "文件夹", Margin = new Thickness(8, 0, 0, 0) };
            folder.Click += (o, e) => Open(it.Dir);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { open, redo, folder } };
            Grid.SetColumn(buttons, 2);
            g.Children.Add(buttons);

            var row = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = g };
            row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            return row;
        }

        private async Task ReanalyzeAsync(string dir, Wpf.Ui.Controls.Button btn)
        {
            if (!File.Exists(CliPath)) return;
            btn.IsEnabled = false;
            btn.Content = "正在分析";
            var psi = new ProcessStartInfo(CliPath, $"analyze --run-dir {Quote(dir)}");
            string problem = "";
            try
            {
                var r = await Task.Run(() => BoundedProcess.Run(psi, 300, p => p.Kill()));
                if (r.TimedOut) problem = "重新分析超过 5 分钟，已终止。";
                else if (r.ExitCode == ExitCodes.PreflightError) problem = "这个文件夹的数据不完整，无法重新分析。";
            }
            catch (Exception ex) { problem = "重新分析失败：" + ex.Message; }
            RefreshHistory();
            if (problem.Length > 0)
                await new Wpf.Ui.Controls.MessageBox { Title = "重新分析", Content = new TextBlock { Text = problem, TextWrapping = TextWrapping.Wrap }, CloseButtonText = "知道了", Owner = this }.ShowDialogAsync();
        }

        private void BtnOpenRoot_Click(object sender, RoutedEventArgs e) => Open(_cfg.OutputRoot);
    }
}
