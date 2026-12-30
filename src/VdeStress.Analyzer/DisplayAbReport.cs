using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>Single-file offline HTML report for M7 Display A/B tests (Headless vs. Rendered).</summary>
    public static class DisplayAbReport
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static string H(string s) => WebUtility.HtmlEncode(s ?? "");
        private static string F(double v, int d = 2) => v.ToString("N" + d, Inv);
        private static string Signed(double v, int d = 2) => (v > 0 ? "+" : v < 0 ? "−" : "") + Math.Abs(v).ToString("N" + d, Inv);
        private static string SignedInt(int v) => (v > 0 ? "+" : v < 0 ? "−" : "") + Math.Abs(v).ToString("N0", Inv);
        private static string Mark(string status, string text) => $"<span class='st {status}'>{HtmlReport.Icon(status)}{H(text)}</span>";

        public static string Build(DisplayAbRunData data, DisplayAbSummary ab, string runDir)
        {
            var sb = new StringBuilder(64 * 1024);
            var dm = data.DisplayMetrics ?? new DisplayRunMetrics();

            sb.Append("<!DOCTYPE html><html lang=zh-CN><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>")
              .Append(H(data.Label)).Append(" 显示对照报告（M7）</title><style>")
              .Append(HtmlReport.Css())
              .AppendLine(".snap-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(260px,1fr));gap:16px;margin-top:12px}")
              .AppendLine(".snap-card{border:1px solid var(--line);border-radius:8px;padding:12px;background:var(--bg)}")
              .AppendLine(".snap-card img{width:100%;height:auto;border:1px solid var(--line);border-radius:4px;margin-top:8px;display:block}")
              .AppendLine("</style></head><body><main class=wrap>");

            sb.AppendLine("<header id=top>");
            sb.AppendLine($"<p class=run>{H(data.Label)}　M7 结果记录与图像显示对照　{H(data.VdeVersion)}　DPI {dm.DpiScalePct}%　渲染器：{H(dm.RendererName)}</p>");
            sb.AppendLine($"<h1>{Mark(ab.OverallStatus, ab.OverallHeadline)}</h1>");
            if (ab.AwaitsBaselineApproval)
            {
                sb.AppendLine($"<div class=next><div><b>尚未设定渲染基准图</b><p>请先查看下方渲染快照，确认图像与叠加图形位置、颜色无误后，执行命令将其保存为基准图。</p><div class=cmd><code>vde-stress approve-display --run-dir \"{H(runDir)}\"</code></div></div></div>");
            }
            sb.AppendLine("</header>");

            // KPI strip
            sb.AppendLine("<section><div class=kpis>");
            Kpi(sb, "单帧渲染耗时 P50", $"{F(ab.RenderCallP50Ms)} ms", $"P95 {F(ab.RenderCallP95Ms)} ms · 占算法 {F(ab.RenderOverheadPct, 1)}%");
            Kpi(sb, "有效刷新率", $"{F(ab.EffectiveFps, 1)} FPS", $"共渲染 {dm.TotalRenderedFrames:N0} 帧");
            Kpi(sb, "GDI / USER 净增（显示组）", $"{SignedInt(ab.RenderGdiDelta)} / {SignedInt(ab.RenderUserDelta)}", $"对照净差 {SignedInt(ab.ExtraGdiDelta)} / {SignedInt(ab.ExtraUserDelta)}");
            Kpi(sb, "额外内存斜率（显示−无显示）", ab.SlopeComparable ? $"{Signed(ab.ExtraMemorySlopeMiBPerHour)} MiB/时" : "未评价",
                ab.SlopeComparable ? $"显示 {Signed(ab.RenderSlopeMiBPerHour)} vs 无显示 {Signed(ab.HeadlessSlopeMiBPerHour)}" : "时长较短，建议每组 ≥ 30 分钟");
            sb.AppendLine("</div></section>");

            // Verdicts table
            sb.AppendLine("<section><h2>四维独立判定（M7）</h2><div class=scroll><table><thead><tr><th>评估维度<th>结论<th>判定说明<th>关键证据</thead><tbody>");
            foreach (var v in ab.Verdicts)
            {
                sb.AppendLine($"<tr><td class=k>{H(VerdictNames.For(v.Dimension))}<td class=k>{Mark(v.Status, HtmlReport.StatusText(v.Status))}<td class=brk>{H(v.Reason)}<td class='brk small muted'>{H(v.Evidence)}");
            }
            sb.AppendLine("</tbody></table></div></section>");

            // A vs B Side-by-Side Table
            sb.AppendLine("<section><h2>A/B 对照明细（关闭显示 vs 开启显示）</h2><div class=scroll><table><thead><tr><th>指标<th class=n>A 组：关闭显示（纯引擎）<th class=n>B 组：开启显示（渲染）<th class=n>差值（B − A）</thead><tbody>");
            Row(sb, "执行轮次", $"{data.HeadlessSummary?.TotalRuns ?? 0:N0}", $"{data.RenderSummary?.TotalRuns ?? 0:N0}", $"{(data.RenderSummary?.TotalRuns ?? 0) - (data.HeadlessSummary?.TotalRuns ?? 0):+0;-0;0}");
            Row(sb, "单轮算法耗时 P50", $"{F(ab.HeadlessLatencyP50Ms)} ms", $"{F(ab.RenderLatencyP50Ms)} ms", $"{Signed(ab.RenderLatencyP50Ms - ab.HeadlessLatencyP50Ms)} ms");
            Row(sb, "单帧渲染耗时 P50 / P95", "—", $"{F(ab.RenderCallP50Ms)} / {F(ab.RenderCallP95Ms)} ms", $"+{F(ab.RenderOverheadPct, 1)}%");
            Row(sb, "内存稳态峰值", $"{F(data.HeadlessSummary?.SteadyMaxPrivateMiB ?? 0, 1)} MiB", $"{F(data.RenderSummary?.SteadyMaxPrivateMiB ?? 0, 1)} MiB", $"{Signed((data.RenderSummary?.SteadyMaxPrivateMiB ?? 0) - (data.HeadlessSummary?.SteadyMaxPrivateMiB ?? 0), 1)} MiB");
            Row(sb, "内存谷底斜率（HAC）",
                data.HeadlessSummary?.TrendEvaluated == true ? $"{Signed(ab.HeadlessSlopeMiBPerHour)} MiB/时" : "未评价",
                data.RenderSummary?.TrendEvaluated == true ? $"{Signed(ab.RenderSlopeMiBPerHour)} MiB/时" : "未评价",
                ab.SlopeComparable ? $"{Signed(ab.ExtraMemorySlopeMiBPerHour)} MiB/时" : "未评价");
            Row(sb, "GDI 对象（起 → 止）", $"{data.HeadlessGdiStart} → {data.HeadlessGdiEnd} ({SignedInt(ab.HeadlessGdiDelta)})", $"{data.RenderGdiStart} → {data.RenderGdiEnd} ({SignedInt(ab.RenderGdiDelta)})", SignedInt(ab.ExtraGdiDelta));
            Row(sb, "USER 对象（起 → 止）", $"{data.HeadlessUserStart} → {data.HeadlessUserEnd} ({SignedInt(ab.HeadlessUserDelta)})", $"{data.RenderUserStart} → {data.RenderUserEnd} ({SignedInt(ab.RenderUserDelta)})", SignedInt(ab.ExtraUserDelta));
            Row(sb, "内核句柄（起 → 止）", $"{data.HeadlessHandleStart} → {data.HeadlessHandleEnd} ({SignedInt(ab.HeadlessHandleDelta)})", $"{data.RenderHandleStart} → {data.RenderHandleEnd} ({SignedInt(ab.RenderHandleDelta)})", SignedInt(ab.ExtraHandleDelta));
            if (ab.RenderGpuDeltaMb.HasValue)
                Row(sb, "GPU 专用显存（显示组）", "—", $"{F(data.RenderGpuStartMb ?? 0, 1)} → {F(data.RenderGpuEndMb ?? 0, 1)} MiB", $"{Signed(ab.RenderGpuDeltaMb.Value, 1)} MiB");
            Row(sb, "白屏/黑屏帧数", "—", $"{ab.BlankScreenFrames}", ab.BlankScreenFrames == 0 ? "正常" : "异常");
            sb.AppendLine("</tbody></table></div></section>");

            // Visual Snapshots & Diff
            sb.AppendLine("<section><h2>渲染快照与像素比对（M7-F）</h2>");
            if (dm.RecordNames != null && dm.RecordNames.Count > 0)
                sb.AppendLine($"<p class=muted>检测到 {dm.RecordNames.Count} 条运行记录：{H(string.Join("，", dm.RecordNames))}</p>");
            sb.AppendLine("<div class=snap-grid>");
            SnapCard(sb, "首次有效渲染", dm.FirstSnapshotPath, runDir, dm.FirstFrameCheck != null ? $"画面检测：{dm.FirstFrameCheck.Classification}（亮度 {dm.FirstFrameCheck.MeanLuminance:F1}）" : "");
            SnapCard(sb, "末次渲染", dm.LastSnapshotPath, runDir, dm.LastFrameCheck != null ? $"画面检测：{dm.LastFrameCheck.Classification}（亮度 {dm.LastFrameCheck.MeanLuminance:F1}）" : "");
            SnapCard(sb, "已审核基准图", dm.BaselineSnapshotPath, runDir, dm.BaselineDiff != null ? dm.BaselineDiff.Note : "尚无基准图");
            SnapCard(sb, "差异高亮图（红色为超差像素）", dm.DiffImagePath, runDir, dm.BaselineDiff != null ? $"差异像素 {dm.BaselineDiff.MismatchPixelPct:F3}%，最大通道差 {dm.BaselineDiff.MaxChannelDiff}" : (dm.FirstLastDiff != null ? $"首末帧差异 {dm.FirstLastDiff.MismatchPixelPct:F3}%" : ""));
            sb.AppendLine("</div></section>");

            // Sub-run links
            sb.AppendLine("<section><h2>原始子报告</h2><ul class=plain>");
            if (!string.IsNullOrEmpty(data.HeadlessRunDir))
                sb.AppendLine($"<li>A 组（无显示）完整报告：<a href='{H(RelHref(runDir, Path.Combine(data.HeadlessRunDir, "analysis", "report.html")))}'>打开无显示报告</a></li>");
            if (!string.IsNullOrEmpty(data.RenderRunDir))
                sb.AppendLine($"<li>B 组（开启显示）完整报告：<a href='{H(RelHref(runDir, Path.Combine(data.RenderRunDir, "analysis", "report.html")))}'>打开显示组报告</a></li>");
            sb.AppendLine("</ul></section>");

            sb.AppendLine("<footer>M7 显示对照采用同一工程副本顺序运行无显示与开启显示两组，隔离渲染层对内存、GDI/USER、显存与单帧节拍的净影响。</footer></main></body></html>");
            return sb.ToString();
        }

        private static void Kpi(StringBuilder sb, string label, string val, string sub)
        {
            sb.AppendLine($"<div class=kpi><div class=l>{H(label)}</div><div class=v>{H(val)}</div><div class=s>{H(sub)}</div></div>");
        }

        private static void Row(StringBuilder sb, string k, string a, string b, string d)
        {
            sb.AppendLine($"<tr><td class=k>{H(k)}<td class=n>{H(a)}<td class=n>{H(b)}<td class=n>{H(d)}");
        }

        private static void SnapCard(StringBuilder sb, string title, string path, string runDir, string note)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            string src = EmbedOrRel(path, runDir);
            sb.AppendLine($"<div class=snap-card><b>{H(title)}</b><div class='small muted'>{H(note)}</div><img src='{src}' alt='{H(title)}'></div>");
        }

        private static string EmbedOrRel(string imgPath, string runDir)
        {
            try
            {
                var fi = new FileInfo(imgPath);
                if (fi.Exists && fi.Length <= 2 * 1024 * 1024)
                {
                    string b64 = Convert.ToBase64String(File.ReadAllBytes(imgPath));
                    return "data:image/png;base64," + b64;
                }
            }
            catch { }
            return H(RelHref(runDir, imgPath));
        }

        private static string RelHref(string runDir, string targetPath)
        {
            try
            {
                string analysisDir = Path.Combine(Path.GetFullPath(runDir), "analysis") + Path.DirectorySeparatorChar;
                var fromUri = new Uri(analysisDir);
                var toUri = new Uri(Path.GetFullPath(targetPath));
                return Uri.UnescapeDataString(fromUri.MakeRelativeUri(toUri).ToString());
            }
            catch { return targetPath; }
        }
    }
}
