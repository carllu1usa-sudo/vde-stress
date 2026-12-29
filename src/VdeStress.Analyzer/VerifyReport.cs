using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>One page for a comparison: the verdict per case, what is wrong, and every output for whoever approves the baseline.</summary>
    public static class VerifyReport
    {
        private const int MaxRows = 300;
        private static string H(string s) => WebUtility.HtmlEncode(s ?? "");
        private static string Val(string s) => s == null ? "<span class=muted>没有输出</span>" : H(s.Length > 160 ? s.Substring(0, 160) + "…" : s);
        private static string Num(double? d) => d.HasValue ? (Math.Abs(d.Value) < 1e-12 ? 0 : d.Value).ToString("G6", CultureInfo.InvariantCulture) : "—";
        private static string Word(string status) => status == VerdictStatus.Green ? "正确" : status == VerdictStatus.Red ? "不对" : "没有结论";
        private static string Mark(string status, string text) => $"<span class='st {status}'>{HtmlReport.Icon(status)}{H(text)}</span>";

        public static string Build(VerifyRun run, string runDir, AnalysisSummary s, IReadOnlyList<VerifyCaseVerdict> cases, IReadOnlyList<VerifyCaseResult> results)
        {
            var sb = new StringBuilder(65536);
            string engine = results.Select(r => r?.EngineVersion).FirstOrDefault(e => !string.IsNullOrEmpty(e)) ?? "未知版本";
            sb.Append("<!DOCTYPE html><html lang=zh-CN><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>").Append(H(run.Suite.Name)).Append(" 结果比对</title><style>")
              .Append(HtmlReport.Css()).AppendLine("td .st{white-space:normal} td.k{white-space:nowrap}</style></head><body><main class=wrap><header id=top>")
              .AppendLine($"<p class=run>{H(run.Suite.Name)}　结果比对　{run.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm}　{H(engine)}　共运行 {s.TotalRuns:N0} 次{(run.Stopped ? "　中途停止" : "")}</p>")
              .AppendLine($"<h1>{Mark(s.OverallStatus, s.OverallHeadline)}</h1>");
            int waiting = cases.Count(c => c.AwaitsApproval);
            if (waiting > 0)
                sb.AppendLine($"<div class=next><div><b>{waiting} 个用例等待确认基准</b><p>先核对下面的输出是否正确。确认后，以后每次都和它比较。基准错了，后面的“正确”也不可信。</p><div class=cmd><code>vde-stress approve --run-dir \"{H(runDir)}\"</code></div></div></div>");
            sb.AppendLine("</header><section><h2>用例</h2><div class=scroll><table><thead><tr><th>用例<th>结论<th>说明<th class=n>运行次数</thead><tbody>");
            for (int i = 0; i < cases.Count; i++)
                sb.AppendLine($"<tr><td class=brk><a href='#c{i}'>{H(cases[i].Name)}</a><td class=k>{Mark(cases[i].Status, Word(cases[i].Status))}<td class=brk>{H(cases[i].Reason)}<td class=n>{cases[i].Runs:N0}");
            sb.AppendLine("</tbody></table></div></section>");

            for (int i = 0; i < cases.Count; i++) Case(sb, i, run.Suite, cases[i], results[i]);
            return sb.AppendLine("<footer>“正确”只针对写明的真值和已确认的基准。列在“没有比对的输出”里的内容不在结论范围内。</footer></main></body></html>").ToString();
        }

        private static void Case(StringBuilder sb, int i, VerifySuite suite, VerifyCaseVerdict v, VerifyCaseResult r)
        {
            sb.AppendLine($"<section id=c{i}><h2>{H(v.Name)}</h2><p class='sub brk'>{Mark(v.Status, Word(v.Status))}　{H(v.Reason)}<br><span class=small>{H(v.Project)}{(v.BaselineInfo.Length > 0 ? "<br>" + H(v.BaselineInfo) : "")}</span></p>");
            if (v.Truths.Count > 0)
            {
                sb.AppendLine("<h3>真值</h3><div class=scroll><table><thead><tr><th>输出<th>结论<th class=n>真值<th class=n>平均<th class=n>最大误差<th class=n>允许误差<th class=n>3σ<th class=n>允许 3σ<th class=n>样本</thead><tbody>");
                foreach (var t in v.Truths)
                    sb.AppendLine($"<tr><td class=brk>{H(t.Output)}{(t.Note.Length > 0 ? $"<div class='muted small'>{H(t.Note)}</div>" : "")}<td class=k>{Mark(t.Passed ? VerdictStatus.Green : VerdictStatus.Red, t.Passed ? "达到" : "没达到")}<td class=n>{H(t.Expected)}<td class=n>{Num(t.Mean)}<td class=n>{Num(t.MaxError)}<td class=n>{Num(t.Tolerance)}<td class=n>{Num(t.ThreeSigma)}<td class=n>{Num(t.Max3Sigma)}<td class=n>{t.Samples}");
                sb.AppendLine("</tbody></table></div>");
            }
            Differences(sb, "和基准不同的输出", "基准", "这次", v.Differences);
            Differences(sb, "重复运行不一样的输出", "第 1 次", "后来", v.Unstable);
            if (r != null && r.Steps.Count > 0)
            {
                int total = r.Steps.Sum(s => s.Outputs.Count), shown = 0;
                sb.AppendLine($"<details{(v.AwaitsApproval && v.Differences.Count == 0 ? " open" : "")}><summary>全部输出（{total:N0} 个）</summary><div class=scroll><table><thead><tr><th>图像<th>输出<th>值（第 1 次）</thead><tbody>");
                foreach (var s in r.Steps)
                    foreach (var o in s.Outputs)
                    {
                        if (shown++ >= MaxRows) break;
                        sb.AppendLine($"<tr><td>{(s.Key.Length > 0 ? H(s.Key) : "—")}<td class=brk>{H(o.Key)}<td class=brk>{Val(o.Value[0])}");
                    }
                sb.AppendLine("</tbody></table></div>" + (total > MaxRows ? $"<p class=muted>只列出前 {MaxRows} 个，其余在 verify/case-{i:D4}.json。</p>" : "") + "</details>");
                var ignored = r.Steps.SelectMany(s => s.Outputs.Keys).Distinct().Where(k => suite.ToleranceFor(suite.Cases[i], k) == null).ToList();
                var left = v.Unread.Concat(ignored.Select(k => k + "：规则里写了忽略")).ToList();
                if (left.Count > 0)
                    sb.AppendLine($"<details><summary>没有比对的输出（{left.Count:N0} 个）</summary><ul class=plain>{string.Concat(left.Take(MaxRows).Select(x => $"<li class=brk>{H(x)}"))}</ul></details>");
            }
            sb.AppendLine("</section>");
        }

        private static void Differences(StringBuilder sb, string title, string a, string b, List<VerifyDifference> list)
        {
            if (list.Count == 0) return;
            sb.AppendLine($"<h3>{title}（{list.Count:N0} 个）</h3><div class=scroll><table><thead><tr><th>图像<th>输出<th>{a}<th>{b}<th class=n>允差</thead><tbody>");
            foreach (var d in list.Take(MaxRows))
                sb.AppendLine($"<tr><td>{(d.Step.Length > 0 ? H(d.Step) : "—")}<td class=brk>{H(d.Output)}<td class=brk>{Val(d.Expected)}<td class=brk>{Val(d.Actual)}<td class=n>{Num(d.Tolerance)}");
            sb.AppendLine("</tbody></table></div>" + (list.Count > MaxRows ? $"<p class=muted>只列出前 {MaxRows} 个，其余在 analysis/verify.json。</p>" : ""));
        }
    }
}
