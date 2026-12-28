using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>
    /// Generates a self-contained HTML and Markdown summary report for a multi-project scheduled batch run,
    /// linking directly to each individual task's detailed HTML report.
    /// </summary>
    public static class ScheduleReportGenerator
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static string H(string s) => WebUtility.HtmlEncode(s ?? "");

        public static string GenerateAll(string sessionDir, ScheduleRunStatus status)
        {
            string analysisDir = Path.Combine(sessionDir, "analysis");
            Directory.CreateDirectory(analysisDir);
            string htmlPath = Path.Combine(analysisDir, "report.html");
            string mdPath = Path.Combine(analysisDir, "report.md");

            Utilities.WriteTextAtomic(htmlPath, BuildHtml(sessionDir, status));
            Utilities.WriteTextAtomic(mdPath, BuildMarkdown(status));
            return htmlPath;
        }

        private static string FormatDur(double sec)
        {
            if (sec < 60) return $"{sec:F0} 秒";
            if (sec < 3600) return $"{(int)(sec / 60)} 分 {(int)(sec % 60)} 秒";
            return $"{(int)(sec / 3600)} 小时 {(int)(sec % 3600 / 60)} 分";
        }

        private static string ModeLabel(string mode)
        {
            switch ((mode ?? "").ToLowerInvariant())
            {
                case "diagnose": return "追因";
                case "bisect": return "工具定位";
                default: return "标准压测";
            }
        }

        private static string OutcomeBadge(ScheduleTaskOutcome r)
        {
            if (r.Status == "Skipped") return "<span class='st NOT_EVALUATED'>已跳过</span>";
            if (r.Status == "Aborted") return "<span class='st NOT_EVALUATED'>已中止</span>";
            if (r.Status == "Error") return "<span class='st RED'>执行失败</span>";
            if (r.Status == "Pending") return "<span class='st NOT_EVALUATED'>未运行</span>";
            if (r.Status == "Running") return "<span class='st INFO'>运行中</span>";
            string st = string.IsNullOrEmpty(r.OverallStatus) ? VerdictStatus.NotEvaluated : r.OverallStatus;
            return $"<span class='st {H(st)}'>{H(HtmlReport.StatusText(st))}</span>";
        }

        private static string RelativeHref(string baseDir, string targetPath)
        {
            if (string.IsNullOrWhiteSpace(targetPath)) return "";
            try
            {
                var baseUri = new Uri(AppendSlash(Path.GetFullPath(baseDir)));
                var targetUri = new Uri(Path.GetFullPath(targetPath));
                return baseUri.MakeRelativeUri(targetUri).ToString();
            }
            catch
            {
                return "file:///" + targetPath.Replace('\\', '/');
            }
        }

        private static string AppendSlash(string dir) =>
            dir.EndsWith("\\", StringComparison.Ordinal) || dir.EndsWith("/", StringComparison.Ordinal) ? dir : dir + Path.DirectorySeparatorChar;

        private static string BuildHtml(string sessionDir, ScheduleRunStatus s)
        {
            string css = "";
            using (var st = typeof(HtmlReport).Assembly.GetManifestResourceStream("VdeStress.Report.report.css"))
            if (st != null)
                using (var sr = new StreamReader(st, Encoding.UTF8)) css = sr.ReadToEnd();

            string analysisDir = Path.Combine(sessionDir, "analysis");
            string headStatus = s.FailedCount > 0 ? VerdictStatus.Red
                : s.WarnCount > 0 ? VerdictStatus.Yellow
                : s.State == "Aborted" ? VerdictStatus.NotEvaluated
                : s.CompletedCount > 0 ? VerdictStatus.Green : VerdictStatus.NotEvaluated;
            string headline = s.State == "Aborted"
                ? $"计划已提前停止：完成 {s.CompletedCount}/{s.TotalEnabled} 项"
                : s.FailedCount > 0
                    ? $"计划已完成：{s.FailedCount} 项异常，{s.WarnCount} 项需关注，{s.PassedCount} 项通过"
                    : s.WarnCount > 0
                        ? $"计划已完成：{s.WarnCount} 项需关注，{s.PassedCount} 项通过"
                        : $"计划全部通过（共 {s.CompletedCount} 项）";

            double totalSec = s.Results.Sum(r => r.ActualDurationSeconds);
            var sb = new StringBuilder(16384);
            sb.AppendLine("<!DOCTYPE html><html lang=zh-CN><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'>");
            sb.AppendLine($"<title>{H(s.PlanName)} 计划任务汇总报告</title>");
            sb.AppendLine("<style>" + css + "</style></head><body>");
            sb.AppendLine("<main class=wrap>");
            sb.AppendLine("<header id=top>");
            sb.AppendLine($"<p class=run>计划任务汇总　{H(s.PlanName)}　启用 {s.TotalEnabled} 项　总实测 {H(FormatDur(totalSec))}</p>");
            sb.AppendLine($"<h1><span class='st {headStatus}'><span style='color:var(--ink)'>{H(headline)}</span></span></h1>");
            sb.AppendLine($"<p class=lead>开始时间（UTC）：{H(s.StartedUtc)}　结束时间（UTC）：{H(s.EndedUtc)}</p>");
            sb.AppendLine("</header>");

            sb.AppendLine("<div class=stats>");
            sb.AppendLine($"<div><span>计划项数</span><b>{s.TotalEnabled}</b></div>");
            sb.AppendLine($"<div><span>通过 / 定位</span><b>{s.PassedCount}</b></div>");
            sb.AppendLine($"<div><span>需关注 / 待复核</span><b>{s.WarnCount}</b></div>");
            sb.AppendLine($"<div><span>异常 / 失败</span><b>{s.FailedCount}</b></div>");
            sb.AppendLine($"<div><span>总耗时</span><b>{H(FormatDur(totalSec))}</b></div>");
            sb.AppendLine("</div>");

            sb.AppendLine("<section><h2>逐项运行明细</h2><div class=scroll><table><thead><tr><th>#<th>工程 / 任务<th>模式<th>状态<th class=n>实测时长<th class=n>轮次<th class=n>单轮中位<th class=n>稳态内存<th class=n>增长速度<th>结论与详细报告</thead><tbody>");
            foreach (var r in s.Results)
            {
                string slope = r.TrendEvaluated ? (r.HacSlopeMiBPerHour >= 0 ? "+" : "−") + Math.Abs(r.HacSlopeMiBPerHour).ToString("F2", Inv) + " MiB/时" : "—";
                string lat = r.TotalRuns > 0 ? r.LatencyP50Ms.ToString("F1", Inv) + " ms" : "—";
                string mem = r.SteadyP50PrivateMiB > 0 ? r.SteadyP50PrivateMiB.ToString("F0", Inv) + " MiB" : "—";
                string link = !string.IsNullOrEmpty(r.ReportPath) && File.Exists(r.ReportPath)
                    ? $"<a href='{H(RelativeHref(analysisDir, r.ReportPath))}' target=_blank>查看详细报告</a>"
                    : "";
                string detail = !string.IsNullOrEmpty(r.OverallHeadline) ? H(r.OverallHeadline)
                    : !string.IsNullOrEmpty(r.ErrorMessage) ? H(r.ErrorMessage) : "";
                if (link.Length > 0) detail = (detail.Length > 0 ? detail + " · " : "") + link;

                sb.AppendLine($"<tr><td>{r.Index}<td><b>{H(r.Label)}</b><div class='muted small brk mono'>{H(r.ProjectPath)}</div><td>{H(ModeLabel(r.Mode))}<td>{OutcomeBadge(r)}<td class=n>{H(r.ActualDurationSeconds > 0 ? FormatDur(r.ActualDurationSeconds) : "—")}<td class=n>{(r.TotalRuns > 0 ? r.TotalRuns.ToString("N0", Inv) : "—")}<td class=n>{lat}<td class=n>{mem}<td class=n>{slope}<td class=brk>{detail}");
            }
            sb.AppendLine("</tbody></table></div></section>");
            sb.AppendLine($"<footer>由 vde-stress 计划任务执行器生成。目录：{H(sessionDir)}</footer>");
            sb.AppendLine("</main></body></html>");
            return sb.ToString();
        }

        private static string BuildMarkdown(ScheduleRunStatus s)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# {s.PlanName} 计划任务汇总报告");
            sb.AppendLine();
            sb.AppendLine($"- 状态：`{s.State}` | 启用：{s.TotalEnabled} | 完成：{s.CompletedCount} | 通过：{s.PassedCount} | 关注：{s.WarnCount} | 异常：{s.FailedCount}");
            sb.AppendLine();
            sb.AppendLine("| # | 任务 | 模式 | 状态 | 实测时长 | 轮次 | 单轮中位 | 稳态内存 | 增长速度 | 结论 |");
            sb.AppendLine("|---:|---|---|---|---:|---:|---:|---:|---:|---|");
            foreach (var r in s.Results)
            {
                string slope = r.TrendEvaluated ? $"{r.HacSlopeMiBPerHour:+0.00;-0.00;0.00} MiB/h" : "—";
                string lat = r.TotalRuns > 0 ? $"{r.LatencyP50Ms:F1} ms" : "—";
                string mem = r.SteadyP50PrivateMiB > 0 ? $"{r.SteadyP50PrivateMiB:F0} MiB" : "—";
                string dur = r.ActualDurationSeconds > 0 ? FormatDur(r.ActualDurationSeconds) : "—";
                sb.AppendLine($"| {r.Index} | {r.Label} | {ModeLabel(r.Mode)} | {r.Status} ({r.OverallStatus}) | {dur} | {r.TotalRuns} | {lat} | {mem} | {slope} | {r.OverallHeadline} {r.ErrorMessage} |");
            }
            return sb.ToString();
        }
    }
}
