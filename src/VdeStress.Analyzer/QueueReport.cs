using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>One page for a whole plan: every task with its conclusion and key figures, linked to its own report.</summary>
    public static class QueueReport
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static string H(string s) => WebUtility.HtmlEncode(s ?? "");

        public static void Write(string path, QueuePlan plan, QueueState state) => Utilities.WriteTextAtomic(path, Build(Path.GetDirectoryName(path), plan, state));

        private static string Build(string dir, QueuePlan plan, QueueState state)
        {
            string css = "";
            using (var st = typeof(HtmlReport).Assembly.GetManifestResourceStream("VdeStress.Report.report.css"))
                if (st != null)
                    using (var sr = new StreamReader(st, Encoding.UTF8)) css = sr.ReadToEnd();

            var rows = plan.Tasks.Select(t => (Task: t, Result: state.For(t.Id))).ToList();
            var ended = rows.Where(r => r.Result != null && r.Result.State == QueueTaskState.Finished).Select(r => r.Result).ToList();
            int bad = ended.Count(r => r.Failed || r.Status == VerdictStatus.Red);
            int warn = ended.Count(r => !r.Failed && r.Status == VerdictStatus.Yellow);
            int good = ended.Count(r => !r.Failed && r.Status == VerdictStatus.Green);
            int unjudged = ended.Count - bad - warn - good, open = rows.Count - ended.Count;

            string status = bad > 0 ? VerdictStatus.Red : warn > 0 ? VerdictStatus.Yellow : open == 0 && unjudged == 0 && good > 0 ? VerdictStatus.Green : VerdictStatus.NotEvaluated;
            string counts = string.Join("，", new[] { (bad, "项异常"), (warn, "项需关注"), (good, "项正常"), (unjudged, "项没有总体结论"), (open, "项没有跑完") }.Where(x => x.Item1 > 0).Select(x => $"{x.Item1} {x.Item2}"));
            string head = bad + warn + open + unjudged == 0 && good > 0 ? $"{good} 项全部正常" : counts;

            var sb = new StringBuilder(16384);
            sb.Append("<!DOCTYPE html><html lang=zh-CN><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>计划汇总</title><style>")
              .Append(css).AppendLine(".wrap{max-width:1280px} td .st{white-space:normal} td.k,.n{white-space:nowrap}</style></head><body><main class=wrap><header id=top>")
              .AppendLine($"<p class=run>计划汇总　{rows.Count} 项{(state.Active ? "　还在运行，每完成一项更新一次" : "")}</p>")
              .AppendLine($"<h1><span class='st {status}'><span style='color:var(--ink)'>{H(head)}</span></span></h1></header>")
              .AppendLine("<section><div class=scroll><table><thead><tr><th>#<th>工程<th>测试<th>结论<th class=n>实测时长<th class=n>轮数<th class=n>每轮耗时<th class=n>内存<th class=n>内存增长</thead><tbody>");
            int n = 0;
            foreach (var (task, r) in rows)
            {
                var t = r?.Task ?? task;
                var s = RunProcess.Summary(r?.RunDir);
                string report = r == null || r.RunDir.Length == 0 ? "" : Path.Combine(r.RunDir, "analysis", "report.html");
                string mark = r == null ? VerdictStatus.NotEvaluated : r.Failed ? VerdictStatus.Red : r.Status;
                string text = r == null ? "没有运行" : r.State == QueueTaskState.Running ? "正在运行" : r.Headline;
                string link = report.Length > 0 && File.Exists(report) ? $"<br><a href='{H(Link(dir, report))}'>查看报告</a>" : "";
                bool runs = s != null && s.TotalRuns > 0;
                sb.Append($"<tr><td>{++n}<td class=brk><b>{H(t.Name)}</b><div class='muted small brk'>{H(t.ProjectPath)}</div><td class=k>{H(RunModes.Name(t.Mode))}<div class='muted small'>{(r == null ? "" : r.StartedUtc.ToLocalTime().ToString("MM-dd HH:mm", Inv) + " 开始")}</div>")
                  .Append($"<td class=brk><span class='st {H(mark)}'>{H(text)}</span>{link}")
                  .Append($"<td class=n>{(s != null && s.ActualDurationSeconds >= 1 ? RunPlanAdvisor.Format((long)s.ActualDurationSeconds) : "—")}")
                  .Append($"<td class=n>{(runs ? s.TotalRuns.ToString("N0", Inv) : "—")}")
                  .Append($"<td class=n>{(runs && s.LatencyP50Ms > 0 ? s.LatencyP50Ms.ToString("F1", Inv) + " ms" : "—")}")
                  .Append($"<td class=n>{(s != null && s.SteadyP50PrivateMiB > 0 ? s.SteadyP50PrivateMiB.ToString("N0", Inv) + " MiB" : "—")}")
                  .AppendLine($"<td class=n>{(s != null && s.TrendEvaluated ? s.HacSlopeMiBPerHour.ToString("+0.00;−0.00;0.00", Inv) + " MiB/时" : "—")}");
            }
            return sb.AppendLine("</tbody></table></div></section></main></body></html>").ToString();
        }

        private static string Link(string dir, string target)
        {
            string from = Path.GetFullPath(dir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            return new Uri(from).MakeRelativeUri(new Uri(Path.GetFullPath(target))).ToString();
        }
    }
}
