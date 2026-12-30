using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>Single-file offline HTML report for VDE in-process editor sweep runs.</summary>
    public static class EditorSweepReport
    {
        private const double MiB = 1024.0 * 1024.0;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static string H(string s) => WebUtility.HtmlEncode(s ?? "");
        private static string F(double v, int d = 1) => v.ToString("N" + d, Inv);
        private static string Signed(double v, int d = 1) => (v > 0 ? "+" : v < 0 ? "−" : "") + Math.Abs(v).ToString("N" + d, Inv);
        private static string SignedInt(long v) => (v > 0 ? "+" : v < 0 ? "−" : "") + Math.Abs(v).ToString("N0", Inv);
        private static string Mark(string status, string text) => $"<span class='st {status}'>{HtmlReport.Icon(status)}{H(text)}</span>";

        public static string Build(EditorSweepRunData data, EditorSweepSummary s, string runDir)
        {
            var sb = new StringBuilder(64 * 1024);
            var spec = data.Spec ?? new EditorSweepSpec();

            sb.Append("<!DOCTYPE html><html lang=zh-CN><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>")
              .Append(H(spec.Name)).Append(" 编辑器巡检报告</title><style>")
              .Append(HtmlReport.Css())
              .AppendLine("svg.chart{width:100%;height:230px;border:1px solid var(--line);border-radius:8px;background:var(--bg)}")
              .AppendLine("tr.failrow{background:rgba(220,38,38,0.06)}")
              .AppendLine("</style></head><body><main class=wrap>");

            sb.AppendLine("<header id=top>");
            sb.AppendLine($"<p class=run>{H(spec.Name)}　VDE 进程内编辑器深度巡检（范围：{H(ScopeLabel(spec.Scope))}，重复 {spec.Repeat} 轮）　{H(data.VdeVersion)}　DPI {data.DpiScalePct}%　耗时 {F(data.ActualDurationSeconds)} s</p>");
            sb.AppendLine($"<h1>{Mark(s.OverallStatus, s.OverallHeadline)}</h1>");
            sb.AppendLine("</header>");

            // KPI strip
            sb.AppendLine("<section><div class=kpis>");
            Kpi(sb, "巡检项通过 / 总数", $"{s.ItemsPassed} / {s.ItemsTotal}", s.ItemsFailed > 0 ? $"失败 {s.ItemsFailed} 项" : "零失败");
            Kpi(sb, "参数页 / 记录视图切换", $"{s.TotalParamTabsVisited:N0} 页 / {s.TotalRecordsVisited:N0} 条", $"累计 ExecRun {s.TotalRunsExecuted:N0} 次");
            Kpi(sb, "内存净增 / 峰值", $"{Signed(s.PrivateDeltaMiB)} MiB", $"峰值 {F(s.PrivatePeakMiB)} MiB（{F(s.PrivateStartMiB)}→{F(s.PrivateEndMiB)}）");
            Kpi(sb, "GDI / USER / 窗口残留", $"{SignedInt(s.GdiDelta)} / {SignedInt(s.UserDelta)} / {SignedInt(s.SurvivingWindowObjectsDelta)}", $"内核句柄 {s.HandleStart} → {s.HandleEnd}");
            sb.AppendLine("</div></section>");

            // Verdicts
            sb.AppendLine("<section><h2>四维独立判定</h2><div class=scroll><table><thead><tr><th>评估维度<th>结论<th>判定说明<th>关键证据</thead><tbody>");
            foreach (var v in s.Verdicts)
                sb.AppendLine($"<tr><td class=k>{H(VerdictNames.For(v.Dimension))}<td class=k>{Mark(v.Status, HtmlReport.StatusText(v.Status))}<td class=brk>{H(v.Reason)}<td class='brk small muted'>{H(v.Evidence)}");
            sb.AppendLine("</tbody></table></div></section>");

            // Resource progression chart across items
            if (data.Items.Count >= 2)
            {
                sb.AppendLine("<section><h2>巡检过程内存与 GDI 曲线</h2>");
                sb.AppendLine(BuildItemResourceSvg(data.Items));
                sb.AppendLine("</section>");
            }

            // ClrMD Surviving Window / Editor Objects
            if (data.WindowObjectDiffs.Count > 0 || !string.IsNullOrEmpty(data.ClrMdStatus))
            {
                sb.AppendLine("<section><h2>托管窗口 / 编辑窗对象存活比对（ClrMD）</h2>");
                if (!string.IsNullOrEmpty(data.ClrMdStatus))
                    sb.AppendLine($"<p class=muted>{H(data.ClrMdStatus)}</p>");
                if (data.WindowObjectDiffs.Count > 0)
                {
                    sb.AppendLine("<div class=scroll><table><thead><tr><th>托管窗口 / 编辑窗类型<th class=n>巡检前<th class=n>巡检后（GC后）<th class=n>净增</thead><tbody>");
                    foreach (var w in data.WindowObjectDiffs.OrderByDescending(x => x.DeltaCount).Take(30))
                        sb.AppendLine($"<tr{(w.DeltaCount > 0 ? " class=failrow" : "")}><td class=brk>{H(w.TypeName)}<td class=n>{w.BaselineCount}<td class=n>{w.EndCount}<td class=n>{SignedInt(w.DeltaCount)}");
                    sb.AppendLine("</tbody></table></div>");
                }
                sb.AppendLine("</section>");
            }

            // Top Memory / GDI growing tools
            var growers = data.Items
                .Select(i => new { Item = i, MemDelta = (i.PrivateBytesAfter - i.PrivateBytesBefore) / MiB, GdiDelta = i.GdiAfter - i.GdiBefore })
                .Where(x => x.MemDelta >= 1.0 || x.GdiDelta >= 3)
                .OrderByDescending(x => x.GdiDelta * 5 + x.MemDelta)
                .Take(15)
                .ToList();
            if (growers.Count > 0)
            {
                sb.AppendLine("<section><h2>单次弹窗资源增幅 Top 排行</h2><div class=scroll><table><thead><tr><th>类型<th>名称<th class=n>内存增幅 MiB<th class=n>GDI 增幅<th class=n>USER 增幅<th class=n>耗时 ms</thead><tbody>");
                foreach (var g in growers)
                    sb.AppendLine($"<tr><td class=k>{H(g.Item.Kind)}<td class=brk>{H(g.Item.Name)}<td class=n>{Signed(g.MemDelta)}<td class=n>{SignedInt(g.GdiDelta)}<td class=n>{SignedInt(g.Item.UserAfter - g.Item.UserBefore)}<td class=n>{F(g.Item.ElapsedMs, 0)}");
                sb.AppendLine("</tbody></table></div></section>");
            }

            // Failed items highlighted first
            var failed = data.Items.Where(i => !i.Passed).ToList();
            if (failed.Count > 0)
            {
                sb.AppendLine($"<section><h2>失败项明细（{failed.Count} 项）</h2><div class=scroll><table><thead><tr><th class=n>#<th>类型<th>名称<th>运行结果<th>错误信息</thead><tbody>");
                foreach (var f in failed.Take(100))
                    sb.AppendLine($"<tr class=failrow><td class=n>{f.Index}<td class=k>{H(f.Kind)}<td class=brk>{H(f.Name)}<td class=k>{H(f.LastRunResult)}<td class=brk>{H(f.Error)}");
                sb.AppendLine("</tbody></table></div></section>");
            }

            // Full item detail table
            sb.AppendLine($"<section><h2>完整巡检明细（{data.Items.Count} 项）</h2><details{(data.Items.Count <= 80 ? " open" : "")}><summary>展开全部逐工具 / 逐工程巡检记录</summary><div class=scroll><table><thead><tr><th class=n>#<th>类型<th>名称<th class=n>运行<th class=n>参数页<th class=n>记录<th class=n>耗时 ms<th class=n>内存 ΔMiB<th class=n>GDI Δ<th>结论</thead><tbody>");
            foreach (var i in data.Items.Take(500))
            {
                string indent = i.Depth > 0 ? new string('\u00A0', Math.Min(12, i.Depth * 3)) + "└ " : "";
                double dMem = (i.PrivateBytesAfter - i.PrivateBytesBefore) / MiB;
                int dGdi = i.GdiAfter - i.GdiBefore;
                sb.AppendLine($"<tr{(i.Passed ? "" : " class=failrow")}><td class=n>{i.Index}<td class=k>{H(i.Kind)}<td class=brk>{indent}{H(i.Name)}<td class=n>{i.RunsAccepted}/{i.RunsExecuted}<td class=n>{i.ParamTabsVisited}/{i.ParamTabsTotal}<td class=n>{i.RecordsVisited}/{i.RecordsTotal}<td class=n>{F(i.ElapsedMs, 0)}<td class=n>{Signed(dMem)}<td class=n>{SignedInt(dGdi)}<td class=k>{Mark(i.Passed ? VerdictStatus.Green : VerdictStatus.Red, i.Passed ? "通过" : "失败")}");
            }
            sb.AppendLine("</tbody></table></div>" + (data.Items.Count > 500 ? "<p class=muted>仅显示前 500 项，完整列表见 sweep/items.csv。</p>" : "") + "</details></section>");

            sb.AppendLine($"<footer>采用 VDE 进程内编辑器接口（InsToolEditorAssistant / IInsToolEditorWindow / IInsToolEditor / IInsRecordDisplay），全程无人值守运行并由外部监测资源与 ClrMD 窗口残留。母本保护：{(data.AllMastersUnchanged ? "通过" : "异常")}。</footer></main></body></html>");
            return sb.ToString();
        }

        private static string ScopeLabel(string scope)
        {
            switch ((scope ?? "").ToLowerInvariant())
            {
                case "all-tools": return "全库 2D/3D/AI 新工具";
                case "examples": return "VDE 自带示例工程列表";
                case "folder": return "指定目录兼容工程列表";
                default: return "单工程递归子工具";
            }
        }

        private static string BuildItemResourceSvg(List<EditorSweepItemResult> items)
        {
            const double w = 920, h = 220, ml = 64, mr = 56, mt = 18, mb = 28;
            double pw = w - ml - mr, ph = h - mt - mb;
            double minMem = items.Min(c => c.PrivateBytesAfter / MiB);
            double maxMem = Math.Max(minMem + 2.0, items.Max(c => c.PrivateBytesAfter / MiB));
            double minGdi = items.Min(c => (double)c.GdiAfter);
            double maxGdi = Math.Max(minGdi + 5.0, items.Max(c => (double)c.GdiAfter));
            int n = Math.Max(1, items.Count - 1);

            double X(int i) => ml + (i / (double)n) * pw;
            double YMem(double v) => mt + ph - ((v - minMem) / (maxMem - minMem)) * ph;
            double YGdi(double v) => mt + ph - ((v - minGdi) / (maxGdi - minGdi)) * ph;

            var memPts = new StringBuilder();
            var gdiPts = new StringBuilder();
            for (int i = 0; i < items.Count; i++)
            {
                string xs = X(i).ToString("0.0", Inv);
                memPts.Append(xs).Append(',').Append(YMem(items[i].PrivateBytesAfter / MiB).ToString("0.0", Inv)).Append(' ');
                gdiPts.Append(xs).Append(',').Append(YGdi(items[i].GdiAfter).ToString("0.0", Inv)).Append(' ');
            }

            return $"<svg class=chart viewBox='0 0 {w} {h}'>"
                + $"<polyline fill='none' stroke='#2563eb' stroke-width='2' points='{memPts}'/>"
                + $"<polyline fill='none' stroke='#d97706' stroke-width='1.8' stroke-dasharray='5,3' points='{gdiPts}'/>"
                + $"<text x='{ml - 6}' y='{mt + 10}' text-anchor='end' fill='#2563eb' font-size='11'>{maxMem:F1} MiB</text>"
                + $"<text x='{ml - 6}' y='{mt + ph}' text-anchor='end' fill='#2563eb' font-size='11'>{minMem:F1} MiB</text>"
                + $"<text x='{w - mr + 6}' y='{mt + 10}' fill='#d97706' font-size='11'>GDI {maxGdi:F0}</text>"
                + $"<text x='{w - mr + 6}' y='{mt + ph}' fill='#d97706' font-size='11'>GDI {minGdi:F0}</text>"
                + $"<text x='{ml}' y='{h - 6}' fill='currentColor' font-size='11'>第 1 项（蓝=私有内存，橙虚=GDI）</text>"
                + $"<text x='{w - mr}' y='{h - 6}' text-anchor='end' fill='currentColor' font-size='11'>第 {items.Count} 项</text>"
                + "</svg>";
        }

        private static void Kpi(StringBuilder sb, string label, string val, string sub)
        {
            sb.AppendLine($"<div class=kpi><div class=l>{H(label)}</div><div class=v>{H(val)}</div><div class=s>{H(sub)}</div></div>");
        }
    }
}
