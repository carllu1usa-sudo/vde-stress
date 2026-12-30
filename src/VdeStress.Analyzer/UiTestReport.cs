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
    /// <summary>Single-file offline HTML report for M8 Desktop UI Automation & Responsiveness runs.</summary>
    public static class UiTestReport
    {
        private const double MiB = 1024.0 * 1024.0;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static string H(string s) => WebUtility.HtmlEncode(s ?? "");
        private static string F(double v, int d = 1) => v.ToString("N" + d, Inv);
        private static string Signed(double v, int d = 2) => (v > 0 ? "+" : v < 0 ? "−" : "") + Math.Abs(v).ToString("N" + d, Inv);
        private static string SignedInt(long v) => (v > 0 ? "+" : v < 0 ? "−" : "") + Math.Abs(v).ToString("N0", Inv);
        private static string Mark(string status, string text) => $"<span class='st {status}'>{HtmlReport.Icon(status)}{H(text)}</span>";

        public static string Build(UiTestRunData run, UiTestSummary s, string runDir)
        {
            var sb = new StringBuilder(64 * 1024);
            var spec = run.Scenario ?? new UiScenarioSpec();

            sb.Append("<!DOCTYPE html><html lang=zh-CN><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>")
              .Append(H(spec.Name)).Append(" 桌面 UI 测试报告（M8）</title><style>")
              .Append(HtmlReport.Css())
              .AppendLine(".shot-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(260px,1fr));gap:14px;margin-top:12px}")
              .AppendLine(".shot-card{border:1px solid var(--line);border-radius:8px;padding:10px;background:var(--bg)}")
              .AppendLine(".shot-card img{width:100%;height:auto;border:1px solid var(--line);border-radius:4px;margin-top:6px;display:block}")
              .AppendLine("svg.chart{width:100%;height:240px;border:1px solid var(--line);border-radius:8px;background:var(--bg)}")
              .AppendLine("</style></head><body><main class=wrap>");

            sb.AppendLine("<header id=top>");
            sb.AppendLine($"<p class=run>{H(spec.Name)}　M8 桌面 UI 测试（{H(spec.Kind)} · FlaUI.UIA3）　{H(run.VdeVersion)}　DPI {run.DpiScalePct}%（{H(run.ScreenResolution)}）　时长 {F(run.ActualDurationSeconds)} s</p>");
            sb.AppendLine($"<h1>{Mark(s.OverallStatus, s.OverallHeadline)}</h1>");
            sb.AppendLine("</header>");

            // KPI strip
            sb.AppendLine("<section><div class=kpis>");
            Kpi(sb, "UI 响应 P95 / 最大", s.PingCount > 0 ? $"{F(s.PingP95Ms)} / {F(s.PingMaxMs)} ms" : "未采样", $"假死 {s.HangCount} 次 · 卡顿 {s.StutterCount} 次 · 样本 {s.PingCount}");
            Kpi(sb, "私有内存（起 → 止）", $"{F(s.PrivateStartMiB)} → {F(s.PrivateEndMiB)} MiB", $"峰值 {F(s.PrivatePeakMiB)} MiB");
            Kpi(sb, "GDI / USER 净增", $"{SignedInt(s.GdiDelta)} / {SignedInt(s.UserDelta)}", $"GDI {s.GdiStart}→{s.GdiEnd} · USER {s.UserStart}→{s.UserEnd}");
            if (s.EditorCyclesTotal > 0)
                Kpi(sb, "编辑窗开关循环", $"{s.EditorCyclesSucceeded} / {s.EditorCyclesTotal} 次", $"内存 {Signed(s.MiBPerCycle)} MiB/次 · 窗口对象增量 {SignedInt(s.SurvivingWindowObjectsDelta)}");
            else
                Kpi(sb, "自动化步骤", $"{s.StepsPassed} / {s.StepsTotal} 通过", $"内核句柄 {s.HandleStart} → {s.HandleEnd}");
            sb.AppendLine("</div></section>");

            // Verdicts
            sb.AppendLine("<section><h2>多维独立判定（M8）</h2><div class=scroll><table><thead><tr><th>评估维度<th>结论<th>判定说明<th>关键证据</thead><tbody>");
            foreach (var v in s.Verdicts)
                sb.AppendLine($"<tr><td class=k>{H(VerdictNames.For(v.Dimension))}<td class=k>{Mark(v.Status, HtmlReport.StatusText(v.Status))}<td class=brk>{H(v.Reason)}<td class='brk small muted'>{H(v.Evidence)}");
            sb.AppendLine("</tbody></table></div></section>");

            // UI Responsiveness Chart (M8-P)
            if (run.Pings.Count >= 2)
            {
                sb.AppendLine("<section><h2>UI 线程响应时间序列（M8-P，WM_NULL 探针）</h2>");
                sb.AppendLine($"<p class=muted>每秒向主窗口发送零副作用 WM_NULL 测量界面线程响应。橙虚线为卡顿参考线（{spec.StutterThresholdMs:F0} ms），红虚线为假死红线（{spec.HangThresholdMs:F0} ms）。</p>");
                sb.AppendLine(BuildPingSvg(run.Pings, spec.StutterThresholdMs, spec.HangThresholdMs));
                sb.AppendLine("</section>");
            }

            // Editor Cycle Table & Chart (M8-R)
            if (run.EditorCycles.Count > 0)
            {
                sb.AppendLine("<section><h2>编辑窗开关循环与资源曲线（M8-R）</h2>");
                if (run.EditorCycles.Count >= 2)
                    sb.AppendLine(BuildCycleSvg(run.EditorCycles));
                sb.AppendLine("<details open><summary>逐轮开关明细（" + run.EditorCycles.Count + " 次）</summary><div class=scroll><table><thead><tr><th class=n>轮次<th>编辑窗<th class=n>打开 ms<th class=n>关闭 ms<th class=n>私有内存 MiB<th class=n>GDI<th class=n>USER<th class=n>句柄<th>状态</thead><tbody>");
                foreach (var c in run.EditorCycles.Take(200))
                {
                    string st = c.OpenSucceeded && c.CloseSucceeded ? "正常" : ("失败：" + c.Error);
                    sb.AppendLine($"<tr><td class=n>{c.Cycle}<td class=brk>{H(c.EditorName)}<td class=n>{F(c.OpenMs)}<td class=n>{F(c.CloseMs)}<td class=n>{F(c.PrivateBytes / MiB)}<td class=n>{c.GdiObjects}<td class=n>{c.UserObjects}<td class=n>{c.HandleCount}<td class=brk>{H(st)}");
                }
                sb.AppendLine("</tbody></table></div></details></section>");
            }

            // ClrMD Surviving Window/Editor Objects (M8-R)
            if (run.WindowObjectDiffs.Count > 0 || !string.IsNullOrEmpty(run.ClrMdStatus))
            {
                sb.AppendLine("<section><h2>托管窗口 / 编辑窗对象存活比对（ClrMD）</h2>");
                if (!string.IsNullOrEmpty(run.ClrMdStatus))
                    sb.AppendLine($"<p class=muted>{H(run.ClrMdStatus)}</p>");
                if (run.WindowObjectDiffs.Count > 0)
                {
                    sb.AppendLine("<div class=scroll><table><thead><tr><th>托管窗口 / 控件类型<th class=n>循环前<th class=n>循环后<th class=n>净增</thead><tbody>");
                    foreach (var w in run.WindowObjectDiffs.OrderByDescending(x => x.DeltaCount).Take(30))
                        sb.AppendLine($"<tr><td class=brk>{H(w.TypeName)}<td class=n>{w.BaselineCount}<td class=n>{w.EndCount}<td class=n>{SignedInt(w.DeltaCount)}");
                    sb.AppendLine("</tbody></table></div>");
                }
                sb.AppendLine("</section>");
            }

            // FlaUI Workflow Steps
            if (run.Steps.Count > 0)
            {
                sb.AppendLine("<section><h2>桌面自动化步骤（FlaUI.UIA3）</h2><div class=scroll><table><thead><tr><th class=n>#<th>动作<th>目标控件<th>结果<th class=n>耗时 ms<th>说明</thead><tbody>");
                foreach (var st in run.Steps)
                {
                    string status = st.Passed ? VerdictStatus.Green : (st.Optional ? VerdictStatus.Yellow : VerdictStatus.Red);
                    sb.AppendLine($"<tr><td class=n>{st.Index}<td class=k>{H(st.Action)}<td class=brk>{H(st.Target)}<td class=k>{Mark(status, st.Passed ? "通过" : st.Optional ? "可选跳过" : "失败")}<td class=n>{F(st.ElapsedMs)}<td class=brk>{H(st.Message)}");
                }
                sb.AppendLine("</tbody></table></div></section>");
            }

            // Screenshots gallery
            var shots = run.Screenshots.Where(File.Exists).ToList();
            if (shots.Count > 0)
            {
                sb.AppendLine("<section><h2>关键界面截图</h2><div class=shot-grid>");
                foreach (var p in shots.Take(12))
                {
                    string src = EmbedOrRel(p, runDir);
                    sb.AppendLine($"<div class=shot-card><b>{H(Path.GetFileNameWithoutExtension(p))}</b><img src='{src}' alt='{H(Path.GetFileName(p))}'></div>");
                }
                sb.AppendLine("</div></section>");
            }

            sb.AppendLine($"<footer>环境：{H(run.OsVersion)} · DPI {run.DpiScalePct}% · 目标：{H(run.TargetExe)} · 母本保护：{(run.MasterUnchanged ? "通过" : "异常")}</footer></main></body></html>");
            return sb.ToString();
        }

        private static string BuildPingSvg(List<UiPingSample> pings, double stutterMs, double hangMs)
        {
            const double w = 920, h = 230, ml = 56, mr = 18, mt = 18, mb = 28;
            double pw = w - ml - mr, ph = h - mt - mb;
            double maxT = Math.Max(1.0, pings[pings.Count - 1].ElapsedSeconds);
            double maxY = Math.Max(Math.Max(stutterMs * 1.5, 50.0), pings.Max(p => p.PingMs) * 1.15);

            double X(double t) => ml + (t / maxT) * pw;
            double Y(double v) => mt + ph - (Math.Min(v, maxY) / maxY) * ph;

            var pts = new StringBuilder();
            foreach (var p in pings)
                pts.Append(X(p.ElapsedSeconds).ToString("0.0", Inv)).Append(',').Append(Y(p.PingMs).ToString("0.0", Inv)).Append(' ');

            var sb = new StringBuilder();
            sb.Append($"<svg class=chart viewBox='0 0 {w} {h}'>");
            // Reference lines
            if (stutterMs <= maxY)
            {
                double ys = Y(stutterMs);
                sb.Append($"<line x1='{ml}' y1='{ys:F1}' x2='{w - mr}' y2='{ys:F1}' stroke='#d97706' stroke-dasharray='4,4' stroke-width='1.2'/>");
                sb.Append($"<text x='{w - mr - 4}' y='{ys - 4:F1}' text-anchor='end' fill='#d97706' font-size='11'>{stutterMs:F0} ms</text>");
            }
            if (hangMs <= maxY)
            {
                double yh = Y(hangMs);
                sb.Append($"<line x1='{ml}' y1='{yh:F1}' x2='{w - mr}' y2='{yh:F1}' stroke='#dc2626' stroke-dasharray='4,4' stroke-width='1.2'/>");
                sb.Append($"<text x='{w - mr - 4}' y='{yh - 4:F1}' text-anchor='end' fill='#dc2626' font-size='11'>{hangMs:F0} ms 假死线</text>");
            }
            sb.Append($"<polyline fill='none' stroke='#2563eb' stroke-width='1.8' points='{pts}'/>");
            sb.Append($"<text x='{ml - 6}' y='{mt + 10}' text-anchor='end' fill='currentColor' font-size='11'>{maxY:F0} ms</text>");
            sb.Append($"<text x='{ml - 6}' y='{mt + ph}' text-anchor='end' fill='currentColor' font-size='11'>0</text>");
            sb.Append($"<text x='{ml}' y='{h - 6}' fill='currentColor' font-size='11'>0s</text>");
            sb.Append($"<text x='{w - mr}' y='{h - 6}' text-anchor='end' fill='currentColor' font-size='11'>{maxT:F0}s</text>");
            sb.Append("</svg>");
            return sb.ToString();
        }

        private static string BuildCycleSvg(List<UiEditorCycleSample> cycles)
        {
            const double w = 920, h = 230, ml = 62, mr = 54, mt = 18, mb = 28;
            double pw = w - ml - mr, ph = h - mt - mb;
            double minMem = cycles.Min(c => c.PrivateBytes / MiB);
            double maxMem = Math.Max(minMem + 2.0, cycles.Max(c => c.PrivateBytes / MiB));
            double minGdi = cycles.Min(c => (double)c.GdiObjects);
            double maxGdi = Math.Max(minGdi + 5.0, cycles.Max(c => (double)c.GdiObjects));
            int n = Math.Max(1, cycles.Count - 1);

            double X(int i) => ml + (i / (double)n) * pw;
            double YMem(double v) => mt + ph - ((v - minMem) / (maxMem - minMem)) * ph;
            double YGdi(double v) => mt + ph - ((v - minGdi) / (maxGdi - minGdi)) * ph;

            var memPts = new StringBuilder();
            var gdiPts = new StringBuilder();
            for (int i = 0; i < cycles.Count; i++)
            {
                string xs = X(i).ToString("0.0", Inv);
                memPts.Append(xs).Append(',').Append(YMem(cycles[i].PrivateBytes / MiB).ToString("0.0", Inv)).Append(' ');
                gdiPts.Append(xs).Append(',').Append(YGdi(cycles[i].GdiObjects).ToString("0.0", Inv)).Append(' ');
            }

            return $"<svg class=chart viewBox='0 0 {w} {h}'>"
                + $"<polyline fill='none' stroke='#2563eb' stroke-width='2' points='{memPts}'/>"
                + $"<polyline fill='none' stroke='#d97706' stroke-width='1.8' stroke-dasharray='5,3' points='{gdiPts}'/>"
                + $"<text x='{ml - 6}' y='{mt + 10}' text-anchor='end' fill='#2563eb' font-size='11'>{maxMem:F1} MiB</text>"
                + $"<text x='{ml - 6}' y='{mt + ph}' text-anchor='end' fill='#2563eb' font-size='11'>{minMem:F1} MiB</text>"
                + $"<text x='{w - mr + 6}' y='{mt + 10}' fill='#d97706' font-size='11'>GDI {maxGdi:F0}</text>"
                + $"<text x='{w - mr + 6}' y='{mt + ph}' fill='#d97706' font-size='11'>GDI {minGdi:F0}</text>"
                + $"<text x='{ml}' y='{h - 6}' fill='currentColor' font-size='11'>第 1 次（蓝=内存，橙虚=GDI）</text>"
                + $"<text x='{w - mr}' y='{h - 6}' text-anchor='end' fill='currentColor' font-size='11'>第 {cycles.Count} 次</text>"
                + "</svg>";
        }

        private static void Kpi(StringBuilder sb, string label, string val, string sub)
        {
            sb.AppendLine($"<div class=kpi><div class=l>{H(label)}</div><div class=v>{H(val)}</div><div class=s>{H(sub)}</div></div>");
        }

        private static string EmbedOrRel(string imgPath, string runDir)
        {
            try
            {
                var fi = new FileInfo(imgPath);
                if (fi.Exists && fi.Length <= 2 * 1024 * 1024)
                    return "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(imgPath));
            }
            catch { }
            return H(imgPath);
        }
    }
}
