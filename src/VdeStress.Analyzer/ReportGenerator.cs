using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    public static class ReportGenerator
    {
        private const double MiB = 1024.0 * 1024.0;

        public static void GenerateAll(string runDir, AnalysisSummary summary, List<WindowTroughRecord> troughs, LoadedRunData raw)
        {
            string analysisDir = Path.Combine(runDir, "analysis");
            string chartsDir = Path.Combine(analysisDir, "charts");
            Directory.CreateDirectory(analysisDir);
            Directory.CreateDirectory(chartsDir);

            // 1. summary.json
            Utilities.WriteJsonAtomic(Path.Combine(analysisDir, "summary.json"), summary);

            // 2. window-troughs.csv
            var tCsv = new StringBuilder();
            tCsv.AppendLine("window_index,start_s,end_s,center_hours,sample_count,dropped_tail,p05_mib,p01_mib,min_mib,p50_mib,shallow_outlier,gc_floor_mib");
            foreach (var t in troughs)
            {
                tCsv.AppendLine(string.Join(",",
                    t.WindowIndex,
                    t.StartElapsedS.ToString("F2", CultureInfo.InvariantCulture),
                    t.EndElapsedS.ToString("F2", CultureInfo.InvariantCulture),
                    t.CenterHours.ToString("F5", CultureInfo.InvariantCulture),
                    t.SampleCount,
                    t.DroppedAsShortTail ? "1" : "0",
                    t.PrivateP05MiB.ToString("F3", CultureInfo.InvariantCulture),
                    t.PrivateP01MiB.ToString("F3", CultureInfo.InvariantCulture),
                    t.PrivateMinMiB.ToString("F3", CultureInfo.InvariantCulture),
                    t.PrivateP50MiB.ToString("F3", CultureInfo.InvariantCulture),
                    t.IsShallowOutlier ? "1" : "0",
                    t.GcFloorMiB?.ToString("F3", CultureInfo.InvariantCulture) ?? ""));
            }
            Utilities.WriteTextAtomic(Path.Combine(analysisDir, "window-troughs.csv"), tCsv.ToString());

            // 3. Standalone SVG charts (for archival/embedding outside browser)
            Utilities.WriteTextAtomic(Path.Combine(chartsDir, "memory-overview.svg"), BuildStandaloneMemorySvg(raw.Resources, raw.Config.WarmupSeconds));
            Utilities.WriteTextAtomic(Path.Combine(chartsDir, "memory-troughs.svg"), BuildStandaloneTroughSvg(troughs, summary));

            // 4. Interactive single-file HTML report
            string html = HtmlReport.Build(summary, troughs, raw);
            Utilities.WriteTextAtomic(Path.Combine(analysisDir, "report.html"), html);

            // 5. Plain-Chinese Markdown summary
            string md = BuildMarkdownReport(summary, troughs, raw);
            Utilities.WriteTextAtomic(Path.Combine(analysisDir, "report.md"), md);
        }

        private static string BuildMarkdownReport(AnalysisSummary s, List<WindowTroughRecord> troughs, LoadedRunData raw)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# {raw.Config.RunLabel} 压测报告");
            sb.AppendLine();
            sb.AppendLine($"**{s.OverallHeadline}**");
            sb.AppendLine();
            sb.AppendLine($"模式：{HtmlReport.ModeName(s.Mode)}，目标：`{raw.Config.TargetKind}`，退出码：`{s.RecommendedExitCode}`，生成时间（UTC）：{s.GeneratedUtc}");
            sb.AppendLine();
            foreach (var n in s.NextSteps) sb.AppendLine($"- 下一步：{n.Title}。{n.Why}");
            sb.AppendLine();
            sb.AppendLine(s.Reload != null ? "## 结论" : "## 六维结论");
            sb.AppendLine();
            sb.AppendLine("| 项目 | 状态 | 说明 | 证据 |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var v in s.Verdicts)
                sb.AppendLine($"| {VerdictNames.For(v.Dimension)} | **{HtmlReport.StatusText(v.Status)}** | {v.Reason} | `{v.Evidence}` |");
            sb.AppendLine();
            sb.AppendLine("## 内存增长归因");
            sb.AppendLine();
            sb.AppendLine(string.IsNullOrWhiteSpace(s.AttributionSummaryChinese) ? "没有拆账数据。" : s.AttributionSummaryChinese);
            sb.AppendLine();
            sb.AppendLine("## 关键指标");
            sb.AppendLine();
            sb.AppendLine($"- 总轮次：{s.TotalRuns}（有效 {s.ValidRuns}，通过 {s.AcceptRuns}，不通过 {s.RejectRuns}，异常 {s.ExceptionRuns}）");
            sb.AppendLine($"- 进程独占内存（稳态）：中位 {s.SteadyP50PrivateMiB:F2} MiB，P95 {s.SteadyP95PrivateMiB:F2} MiB，峰值 {s.SteadyMaxPrivateMiB:F2} MiB");
            sb.AppendLine(s.TrendEvaluated
                ? $"- 内存增长速度：{s.HacSlopeMiBPerHour:+0.00;-0.00;0.00} MiB/时，95% 区间 [{s.HacCiLowMiBPerHour:F2}, {s.HacCiHighMiBPerHour:F2}]，允许值 {s.AllowedGrowthMiBPerHour:0.##}；Theil-Sen {s.TheilSenSlopeMiBPerHour:+0.00;-0.00;0.00} MiB/时"
                : $"- 内存增长速度：未评价。{s.TrendNotEvaluatedReason}");
            sb.AppendLine($"- 单轮耗时：中位 {s.LatencyP50Ms:F2} ms，P95 {s.LatencyP95Ms:F2} ms，最慢 {s.LatencyMaxMs:F2} ms；持续变慢 {s.SlowIntervals.Count} 次");
            sb.AppendLine($"- 结果一致性：节点状态变化 {s.TotalNodeStatusChanges} 次，数值超出允差 {s.TotalScalarToleranceViolations} 次（允差 {s.ScalarToleranceUsed}）");
            if (s.ToolTimings != null && s.ToolTimings.Count > 0)
            {
                var topTools = s.ToolTimings.Where(t => !t.IsBlock).OrderByDescending(t => t.MeanTotalMs).Take(10).ToList();
                if (topTools.Count == 0) topTools = s.ToolTimings.Take(10).ToList();
                sb.AppendLine();
                sb.AppendLine("## 各工具耗时排行（Top 10）");
                sb.AppendLine();
                sb.AppendLine("| 工具 | 类型 | 平均 (ms) | 中位 (ms) | P95 (ms) | 最慢 (ms) | 占整轮 |");
                sb.AppendLine("|---|---|---:|---:|---:|---:|---:|");
                foreach (var t in topTools)
                    sb.AppendLine($"| `{t.ToolPath}` | {t.ToolType} | {t.MeanTotalMs:F2} | {t.P50TotalMs:F2} | {t.P95TotalMs:F2} | {t.MaxTotalMs:F2} | {t.ShareOfRunPct:F1}% |");
            }
            return sb.ToString();
        }

        private static string BuildStandaloneMemorySvg(List<ResourceSample> samples, double warmupS)
        {
            const int W = 900, Hh = 260, padL = 65, padR = 20, padT = 28, padB = 38;
            if (samples == null || samples.Count < 2)
                return $"<svg width='{W}' height='80' xmlns='http://www.w3.org/2000/svg'><text x='20' y='45' fill='#6b7280'>样本不足</text></svg>";
            int step = Math.Max(1, samples.Count / 300);
            var pts = new List<ResourceSample>();
            for (int i = 0; i < samples.Count; i += step) pts.Add(samples[i]);
            if (pts[pts.Count - 1] != samples[samples.Count - 1]) pts.Add(samples[samples.Count - 1]);

            double minX = pts.First().ElapsedSeconds, maxX = Math.Max(minX + 1, pts.Last().ElapsedSeconds);
            double minY = Math.Min(pts.Min(p => p.PrivateBytes / MiB), pts.Min(p => p.WorkingSetBytes / MiB));
            double maxY = Math.Max(pts.Max(p => p.PrivateBytes / MiB), pts.Max(p => p.WorkingSetBytes / MiB));
            double spanY = Math.Max(1.0, maxY - minY);
            minY = Math.Max(0, minY - spanY * 0.08); maxY += spanY * 0.08;
            double MapX(double x) => padL + (x - minX) / (maxX - minX) * (W - padL - padR);
            double MapY(double y) => Hh - padB - (y - minY) / (maxY - minY) * (Hh - padT - padB);

            var sbPriv = new StringBuilder();
            foreach (var p in pts)
                sbPriv.Append(MapX(p.ElapsedSeconds).ToString("F1", CultureInfo.InvariantCulture)).Append(',').Append(MapY(p.PrivateBytes / MiB).ToString("F1", CultureInfo.InvariantCulture)).Append(' ');

            return $"<svg width='{W}' height='{Hh}' viewBox='0 0 {W} {Hh}' xmlns='http://www.w3.org/2000/svg'><rect x='{padL}' y='{padT}' width='{W - padL - padR}' height='{Hh - padT - padB}' fill='#fafafa' stroke='#d1d5db'/><polyline fill='none' stroke='#2f6fed' stroke-width='2' points='{sbPriv}'/></svg>";
        }

        private static string BuildStandaloneTroughSvg(List<WindowTroughRecord> troughs, AnalysisSummary s)
        {
            const int W = 900, Hh = 220, padL = 65, padR = 20, padT = 28, padB = 38;
            var valid = troughs.Where(t => !t.DroppedAsShortTail).ToList();
            if (valid.Count < 2) valid = troughs;
            if (valid.Count < 2)
                return $"<svg width='{W}' height='80' xmlns='http://www.w3.org/2000/svg'><text x='20' y='45' fill='#6b7280'>有效谷底窗口不足</text></svg>";
            double minX = valid.First().CenterHours, maxX = Math.Max(minX + 1e-6, valid.Last().CenterHours);
            double minY = valid.Min(t => t.FloorMiB), maxY = valid.Max(t => t.FloorMiB);
            double spanY = Math.Max(0.5, maxY - minY); minY = Math.Max(0, minY - spanY * 0.15); maxY += spanY * 0.15;
            double MapX(double x) => padL + (x - minX) / (maxX - minX) * (W - padL - padR);
            double MapY(double y) => Hh - padB - (y - minY) / (maxY - minY) * (Hh - padT - padB);
            var sb = new StringBuilder();
            sb.Append($"<svg width='{W}' height='{Hh}' viewBox='0 0 {W} {Hh}' xmlns='http://www.w3.org/2000/svg'><rect x='{padL}' y='{padT}' width='{W - padL - padR}' height='{Hh - padT - padB}' fill='#fafafa' stroke='#d1d5db'/>");
            foreach (var t in valid) sb.Append($"<circle cx='{MapX(t.CenterHours):F1}' cy='{MapY(t.FloorMiB):F1}' r='4' fill='#2f6fed'/>");
            sb.Append("</svg>");
            return sb.ToString();
        }
    }
}
