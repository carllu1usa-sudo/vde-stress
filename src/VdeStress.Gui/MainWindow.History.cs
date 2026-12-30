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
            foreach (var it in items) PanelHistory.Children.Add(HistoryRow(it));
        }

        private static List<HistoryItem> LoadHistory(string root)
        {
            var list = new List<HistoryItem>();
            if (!Directory.Exists(root)) return list;
            // The former "schedule" command kept its runs in a "tasks" folder of its own.
            var files = new DirectoryInfo(root).GetDirectories()
                .SelectMany(d => Directory.Exists(Path.Combine(d.FullName, "tasks")) ? new DirectoryInfo(Path.Combine(d.FullName, "tasks")).GetDirectories() : new[] { d })
                .Select(d => new FileInfo(Path.Combine(d.FullName, "analysis", "summary.json")))
                .Where(f => f.Exists).OrderByDescending(f => StartedAt(f.Directory.Parent)).Take(100);
            foreach (var f in files)
            {
                try
                {
                    var s = Utilities.FromJson<AnalysisSummary>(File.ReadAllText(f.FullName, Encoding.UTF8));
                    list.Add(new HistoryItem { Dir = f.Directory.Parent.FullName, When = StartedAt(f.Directory.Parent), S = s });
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException) { } // unreadable result: leave it out of the list
            }
            return list;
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

            string mode = RunModes.Name(s.Mode);
            string facts = s.Mode == "verify" ? $"{it.When:yyyy-MM-dd HH:mm}　{mode}　共运行 {s.TotalRuns:N0} 次"
                : s.Mode == "editor-sweep" ? $"{it.When:yyyy-MM-dd HH:mm}　{mode}　通过 {s.ValidRuns:N0}/{s.TotalRuns:N0} 项　{RunPlanAdvisor.Format((long)s.ActualDurationSeconds)}　内存 {Num(s.SteadyP50PrivateMiB, 0)} MiB"
                : s.Mode == "ui-test" ? $"{it.When:yyyy-MM-dd HH:mm}　{mode}　{RunPlanAdvisor.Format((long)s.ActualDurationSeconds)}　响应 P95 {Num(s.LatencyP95Ms, 1)} ms　内存 {Num(s.SteadyP50PrivateMiB, 0)} MiB"
                : s.Mode == "display-ab" ? $"{it.When:yyyy-MM-dd HH:mm}　{mode}　{RunPlanAdvisor.Format((long)s.ActualDurationSeconds)}　渲染 P50 {Num(s.LatencyP50Ms, 1)} ms"
                : $"{it.When:yyyy-MM-dd HH:mm}　{mode}　{RunPlanAdvisor.Format((long)s.ActualDurationSeconds)}，{s.TotalRuns:N0} 轮　内存 {Num(s.SteadyP50PrivateMiB, 0)} MiB"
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
            if (s.AwaitingApproval > 0)
            {
                var approve = new Wpf.Ui.Controls.Button { Content = "确认为基准", Margin = new Thickness(8, 0, 0, 0), ToolTip = "核对报告里的输出后，以后每次都和这次比较" };
                approve.Click += async (o, e) => { if (await ApproveAsync(it.Dir, approve)) RefreshHistory(); };
                buttons.Children.Insert(1, approve);
            }
            Grid.SetColumn(buttons, 2);
            g.Children.Add(buttons);

            var row = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = g };
            row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            return row;
        }

        /// <summary>Asks first: a wrong baseline makes every later "correct" worthless.</summary>
        private async Task<bool> ApproveAsync(string dir, Wpf.Ui.Controls.Button btn)
        {
            if (!File.Exists(CliPath)) return false;
            TextBlock Text(string s) => new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
            var ask = new Wpf.Ui.Controls.MessageBox
            {
                Title = "确认为基准", Content = Text($"以后每次比对都以这次的输出为准，并记下由 {Environment.UserName} 确认。\n请先打开报告，核对输出是否正确。原来的基准会保留一份。"),
                PrimaryButtonText = "已核对，确认", CloseButtonText = "取消", Owner = this
            };
            if (await ask.ShowDialogAsync() != Wpf.Ui.Controls.MessageBoxResult.Primary) return false;
            btn.IsEnabled = false;
            string problem = "";
            try
            {
                var r = await Task.Run(() => BoundedProcess.Run(new ProcessStartInfo(CliPath, $"approve --run-dir {Quote(dir)}") { StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 }, 300, p => p.Kill()));
                if (r.TimedOut) problem = "超过 5 分钟没有完成，已终止。";
                else if (r.ExitCode != ExitCodes.Pass) problem = (r.StdOut + r.StdErr).Trim();
            }
            catch (Exception ex) { problem = "没有确认成功：" + ex.Message; }
            if (problem.Length > 0)
                await new Wpf.Ui.Controls.MessageBox { Title = "确认为基准", Content = Text(problem), CloseButtonText = "知道了", Owner = this }.ShowDialogAsync();
            return true;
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
