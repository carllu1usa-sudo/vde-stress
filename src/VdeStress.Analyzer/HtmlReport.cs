using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Newtonsoft.Json;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>
    /// Single-file offline HTML report. Reading order: one-sentence answer and what to do next, the six verdicts,
    /// then the evidence. A value that was never measured is always written as such, never as 0 or "normal".
    /// </summary>
    internal sealed class HtmlReport
    {
        private const double MiB = 1024.0 * 1024.0;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private readonly AnalysisSummary _s;
        private readonly List<WindowTroughRecord> _troughs;
        private readonly LoadedRunData _raw;
        private readonly StringBuilder _w = new StringBuilder(96 * 1024);
        private readonly double _firstRunS;

        private HtmlReport(AnalysisSummary s, List<WindowTroughRecord> troughs, LoadedRunData raw)
        {
            _s = s;
            _troughs = troughs ?? new List<WindowTroughRecord>();
            _raw = raw;
            _firstRunS = raw.Resources.FirstOrDefault(r => r.Iteration >= 1 || r.State == "Running")?.ElapsedSeconds ?? 0;
        }

        public static string Build(AnalysisSummary s, List<WindowTroughRecord> troughs, LoadedRunData raw)
        {
            var r = new HtmlReport(s, troughs, raw);
            r.Write();
            return r._w.ToString();
        }

        // ---------------------------------------------------------------- helpers

        private static string H(string s) => WebUtility.HtmlEncode(s ?? "");
        private static string F(double v, int digits = 1) => v.ToString("N" + digits, Inv);
        private static string Signed(double v, int digits = 1)
        {
            string body = Math.Abs(v).ToString("N" + digits, Inv);
            if (body.All(c => c == '0' || c == '.' || c == ',')) return body;
            return (v > 0 ? "+" : "−") + body;
        }
        private static string Mib(double v) => F(v) + " MiB";
        private static string SignedMib(double v) => Signed(v) + " MiB";
        private static string Kib(double bytes) => bytes >= MiB ? F(bytes / MiB) + " MiB" : F(bytes / 1024.0) + " KiB";
        private static string Css(double v) => v.ToString("0.###", Inv);
        private void L(string html) => _w.Append(html).Append('\n');

        private static string Tip(string text) => $"<button type=button class=q aria-label='说明：{H(text)}'>?<span>{H(text)}</span></button>";

        private static string Resource(string name)
        {
            using (var st = typeof(HtmlReport).Assembly.GetManifestResourceStream("VdeStress.Report." + name))
            using (var sr = new StreamReader(st ?? throw new InvalidOperationException("报告资源缺失: " + name), Encoding.UTF8))
                return sr.ReadToEnd();
        }

        internal static string StatusText(string status)
        {
            switch (status)
            {
                case VerdictStatus.Green: return "正常";
                case VerdictStatus.Yellow: return "需关注";
                case VerdictStatus.Red: return "异常";
                case VerdictStatus.Inconclusive: return "证据不足";
                case VerdictStatus.NotEvaluated: return "未评价";
                case VerdictStatus.Info: return "已定位";
                default: return status;
            }
        }

        /// <summary>Every state has its own shape, so the report still reads in greyscale and with colour blindness.</summary>
        internal static string Css() => Resource("report.css");

        internal static string Icon(string status)
        {
            const string open = "<svg viewBox='0 0 20 20' aria-hidden=true fill=none stroke=currentColor stroke-width=2 stroke-linecap=round stroke-linejoin=round>";
            switch (status)
            {
                case VerdictStatus.Green: return open + "<circle cx=10 cy=10 r=8 /><path d='M6.5 10.3l2.4 2.4 4.6-5'/></svg>";
                case VerdictStatus.Yellow: return open + "<path d='M10 2.5l8 14.5H2z'/><path d='M10 8v4M10 14.4v.1'/></svg>";
                case VerdictStatus.Red: return open + "<path d='M6.7 2h6.6L18 6.7v6.6L13.3 18H6.7L2 13.3V6.7z'/><path d='M7.3 7.3l5.4 5.4M12.7 7.3l-5.4 5.4'/></svg>";
                case VerdictStatus.Inconclusive: return open + "<circle cx=10 cy=10 r=8 /><path d='M7.8 8a2.3 2.3 0 1 1 3.3 2.1c-.8.4-1.1.8-1.1 1.6M10 14.2v.1'/></svg>";
                case VerdictStatus.NotEvaluated: return open + "<circle cx=10 cy=10 r=8 stroke-dasharray='3 3.3'/><path d='M7 10h6'/></svg>";
                default: return open + "<circle cx=10 cy=10 r=8 /><circle cx=10 cy=10 r=2.5 /></svg>";
            }
        }

        private static string Status(string status) => $"<span class='st {status}'>{Icon(status)}{StatusText(status)}</span>";

        private static string Duration(double sec)
        {
            if (sec < 60) return $"{sec:F0} 秒";
            if (sec < 3600) return $"{(int)(sec / 60)} 分 {(int)(sec % 60)} 秒";
            return $"{(int)(sec / 3600)} 小时 {(int)(sec % 3600 / 60)} 分";
        }

        internal static string ModeName(string mode)
        {
            switch ((mode ?? "").ToLowerInvariant())
            {
                case "formal": return "标准压测";
                case "diagnose": return "追因";
                case "bisect": return "工具定位";
                case "reload": return "反复加载";
                case "verify": return "结果比对";
                default: return mode ?? "";
            }
        }

        private static string RegionName(string category)
        {
            switch (category)
            {
                case "WindowsHeap": return "C++ 堆（malloc / new）";
                case "VirtualAllocPrivate": return "大块内存（VirtualAlloc，含 .NET 堆）";
                case "MappedFile": return "文件映射";
                case "ThreadStack": return "线程栈";
                case "ImageDll": return "DLL 映像";
                default: return category;
            }
        }

        private static string StageName(string stage)
        {
            switch (stage)
            {
                case "ColdStart": return "程序启动，未加载工程";
                case "PostLoad": return "加载工程后";
                case "WarmupEnd": return "预热结束";
                case "Stage0_FormalEnd": return "压测结束";
                case "Stage1_PostGc": return "强制垃圾回收后";
                case "Stage2a_PostDispose": return "关闭工程后";
                case "Stage2b_PostClearAndGc": return "清空引用并再次回收后";
                default: return stage;
            }
        }

        // ---------------------------------------------------------------- page

        private void Write()
        {
            L("<!DOCTYPE html><html lang=zh-CN><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'>");
            L($"<title>{H(_raw.Config.RunLabel)} 压测报告</title>");
            L("<style>" + Resource("report.css") + "</style></head><body>");
            L("<nav aria-label=章节><div class=wrap><a href='#top'>结论</a>" + (_s.Reload != null ? "<a href='#reload'>每次残留</a><a href='#limits'>说明</a>" : "<a href='#trend'>内存趋势</a><a href='#where'>内存去向</a><a href='#source'>增长来源</a><a href='#speed'>耗时</a><a href='#audit'>结果与工程</a><a href='#limits'>说明</a>") + "<button type=button id=theme>切换深浅色</button></div></nav>");
            L("<main class=wrap>");
            WriteHeader();
            WriteVerdicts();
            if (_s.Reload != null) WriteReload(_s.Reload);
            else
            {
                WriteTrend();
                WriteWhere();
                WriteSource();
                WriteSpeed();
                WriteAudit();
            }
            WriteLimits();
            L($"<footer>由 vde-stress 分析器 {H(_s.AnalyzerVersion)} 于 {H(LocalTime(_s.GeneratedUtc))} 生成。进程退出码 {_s.RecommendedExitCode}。</footer>");
            L("</main>");
            L("<script>const REPORT_DATA=" + DataJson() + ";</script>");
            L("<script>" + Resource("report.js") + "</script></body></html>");
        }

        private static string LocalTime(string utc) =>
            DateTime.TryParse(utc, Inv, DateTimeStyles.RoundtripKind, out var t) ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm", Inv) : utc;

        private void WriteHeader()
        {
            var cfg = _raw.Config;
            string project = cfg.TargetKind.Equals("mock", StringComparison.OrdinalIgnoreCase) ? "内置模拟工程" : Path.GetFileName((cfg.ProjectPath ?? "").Replace('\\', '/'));
            L("<header id=top>");
            L($"<p class=run>{H(project)}　{H(ModeName(_s.Mode))}　运行 {Duration(_s.ActualDurationSeconds)}，{_s.TotalRuns:N0} 轮　{H(cfg.RunLabel)}</p>");
            L($"<h1><span class='st {_s.OverallStatus}'>{Icon(_s.OverallStatus)}<span style='color:var(--ink)'>{H(_s.OverallHeadline)}</span></span></h1>");
            string lead = Lead();
            if (lead.Length > 0) L($"<p class=lead>{H(lead)}</p>");
            if (!_s.IsFormalAcceptanceEligible && _s.Reload == null) L("<p class=lead>这次运行开启了诊断，速度和增长数字不能用于正式验收。</p>");

            if (_s.NextSteps.Count > 0)
            {
                L("<div class=next>");
                foreach (var n in _s.NextSteps)
                    L($"<div><b>下一步：{H(n.Title)}</b><p>{H(n.Why)}</p><div class=cmd><code>{H(Command(n))}</code><button type=button data-copy>复制</button></div></div>");
                L("</div>");
            }
            L("</header>");
        }

        /// <summary>The reason behind the headline: the most severe verdict in its own words.</summary>
        private string Lead()
        {
            if (_s.Reload != null) return (_s.Verdicts.FirstOrDefault(v => v.Status == _s.OverallStatus) ?? _s.Verdicts[0]).Reason;
            if (_s.OverallStatus == VerdictStatus.Green)
                return $"连续运行 {_s.TotalRuns:N0} 轮没有中断，内存增长低于允许值，耗时和算法结果保持稳定。";
            bool diag = !_s.IsFormalAcceptanceEligible && _s.OverallStatus != VerdictStatus.Red;
            var v = _s.Verdicts.FirstOrDefault(x => diag ? x.Dimension == "内存增长归因" : x.Status == _s.OverallStatus && x.Dimension != "内存增长归因");
            return v?.Reason ?? "";
        }

        private string Command(NextStep n)
        {
            var cfg = _raw.Config;
            string target = cfg.TargetKind.Equals("mock", StringComparison.OrdinalIgnoreCase) ? "--target mock" : $"--project \"{cfg.ProjectPath}\"";
            string dur = n.Mode == "bisect" ? $"--step-seconds {n.DurationSeconds}" : $"--duration {n.DurationSeconds}";
            return $"vde-stress {n.Mode} {target} {dur} --warmup {n.WarmupSeconds} --window {n.WindowSeconds}";
        }

        private void WriteVerdicts()
        {
            L("<div class=verdicts>");
            foreach (var v in _s.Verdicts)
                L($"<div title='{H(v.Evidence)}'><span class=dim>{H(VerdictNames.For(v.Dimension))}</span>{Status(v.Status)}<span>{H(v.Reason)}</span></div>");
            L("</div>");
        }

        private void WriteReload(ReloadReport r)
        {
            L("<section id=reload><h2>每次关闭后的内存</h2>");
            if (r.Cycles.Count < 2)
            {
                L("<p class=sub>完成的次数不足，没有数据可以画图。</p></section>");
                return;
            }
            L("<p class=sub>每个点是一次“加载、运行、关闭、强制回收”之后剩下的内存。关闭能退干净，点就是平的；每次都比上次高，说明加载或关闭时有东西没释放。</p>");
            L("<div class=chart><svg id=c-cyc role=img tabindex=0 aria-label='每次关闭工程后剩余内存的曲线，可用左右方向键查看数值'></svg><div class=tip id=tip-cyc></div></div>");
            L($"<p class=muted>前 {r.SkippedCycles} 次只显示、不参与计算：头几次会加载运行库并建立缓存，这些内存本来就会一直留着。</p>");
            L("<div class=stats>");
            Stat("每次残留", r.Evaluated ? Signed(r.ResidueMiBPerCycle, 2) + " MiB" : "未评价");
            Stat("95% 区间", r.Evaluated ? $"{Signed(r.CiLowMiBPerCycle, 2)} 到 {Signed(r.CiHighMiBPerCycle, 2)}" : "未评价");
            Stat("关闭一次通常退回", Mib(r.TypicalReleaseMiB));
            Stat("加载一次", F(r.TypicalLoadSeconds, 2) + " 秒");
            L("</div>");
            if (r.Evaluated)
            {
                L("<h3>每次留下的是什么</h3><div class=scroll><table><thead><tr><th>类别<th class=n>每次变化<th>怎么看</thead><tbody>");
                L($"<tr><td>C# 存活对象<td class=n>{Signed(r.ManagedMiBPerCycle, 2)} MiB<td class=muted>持续增加，多半是静态集合或没取消的事件订阅还引用着旧工程");
                L($"<tr><td>其他内存（C++ 原生为主）<td class=n>{Signed(r.ResidueMiBPerCycle - r.ManagedMiBPerCycle, 2)} MiB<td class=muted>持续增加，说明加载时申请的内存在关闭时没有释放");
                L($"<tr><td>系统句柄<td class=n>{Signed(r.HandlesPerCycle, 1)}<td class=muted>文件、线程、事件等。每次加载都增加，时间长了会耗尽");
                L($"<tr><td>GDI 对象<td class=n>{Signed(r.GdiPerCycle, 1)}<td class=muted>画笔、位图等，每个进程默认最多 10,000 个");
                L($"<tr><td>USER 对象<td class=n>{Signed(r.UserPerCycle, 1)}<td class=muted>窗口、菜单等，每个进程默认最多 10,000 个");
                L("</tbody></table></div>");
            }
            L($"<details><summary>全部 {r.Cycles.Count} 次的数据</summary><div class=scroll><table><thead><tr><th class=n>次<th class=n>加载<th class=n>关闭前<th class=n>关闭后<th class=n>C# 存活<th class=n>句柄<th class=n>GDI<th class=n>USER</thead><tbody>");
            foreach (var c in r.Cycles)
                L($"<tr><td class=n>{c.Cycle}<td class=n>{F(c.LoadSeconds, 2)} 秒<td class=n>{Mib(c.OpenPrivateBytes / MiB)}<td class=n>{Mib(c.ClosedPrivateBytes / MiB)}<td class=n>{Mib(c.ClosedManagedBytes / MiB)}<td class=n>{c.ClosedHandles:N0}<td class=n>{c.ClosedGdi:N0}<td class=n>{c.ClosedUser:N0}");
            L("</tbody></table></div></details></section>");
        }

        private void WriteTrend()
        {
            L("<section id=trend><h2>内存趋势</h2>");
            if (_raw.Resources.Count < 2)
            {
                L("<p class=sub>没有内存采样数据。</p></section>");
                return;
            }
            L("<p class=sub>软件运行时内存会反复涨落。判断泄漏要看每次回收后的最低点（橙点）是否越来越高。</p>");
            L("<div class=legend><span><span class=key style='background:var(--s1)'></span> 进程独占内存" + Tip("本进程向 Windows 申请、不与别人共享的内存（Private Bytes）。判断泄漏以它为准。浅色带是同一时段内的最低到最高值。") + "</span>");
            L("<label><input type=checkbox id=t-tr checked><span class='key dot' style='background:var(--s2)'></span>窗口谷底</label>");
            L("<label><input type=checkbox id=t-ws><span class=key style='background:var(--neutral)'></span>物理内存（工作集）</label></div>");
            L("<div class=chart><svg id=c-mem role=img tabindex=0 aria-label='内存随时间变化的曲线，可用左右方向键查看数值'></svg><div class=tip id=tip-mem></div></div>");

            var trend = _s.Verdicts.First(v => v.Dimension == "内存增长趋势");
            L("<h3>增长速度" + Tip("把所有谷底连成趋势线得到的速度。95% 区间表示：同样的测试重复很多次，约 95% 的区间会包含真实速度。区间整体低于允许值才算通过，整体高于才算在增长，跨过允许值就是证据不足。") + "</h3>");
            if (_s.TrendEvaluated)
            {
                L($"<p class=sub>估计 {Signed(_s.HacSlopeMiBPerHour, 2)} MiB/时，95% 区间 {Signed(_s.HacCiLowMiBPerHour, 2)} 到 {Signed(_s.HacCiHighMiBPerHour, 2)}。{Status(trend.Status)}</p>");
                L("<div class=chart><svg id=c-rule role=img aria-label='增长速度的 95% 区间与允许值的位置关系'></svg></div>");
            }
            else
                L($"<p class=note>{H(_s.TrendNotEvaluatedReason)}因此不给出增长速度，也不推算 24 小时后的内存。</p>");

            L("<div class=stats>");
            Stat("稳态中位", Mib(_s.SteadyP50PrivateMiB));
            Stat("稳态峰值", Mib(_s.SteadyMaxPrivateMiB));
            Stat("预热期峰值", Mib(_s.WarmupPeakPrivateMiB));
            Stat("采样覆盖", F(_s.SamplerCoveragePct, 0) + "%");
            L("</div>");

            if (_s.TrendEvaluated)
            {
                L("<details><summary>统计细节</summary><div class=scroll><table><thead><tr><th>方法<th class=n>MiB/时<th class=n>95% 区间<th>用途</thead><tbody>");
                L($"<tr><td>HAC 稳健回归（主口径）<td class=n>{Signed(_s.HacSlopeMiBPerHour, 2)}<td class=n>{Signed(_s.HacCiLowMiBPerHour, 2)} 到 {Signed(_s.HacCiHighMiBPerHour, 2)}<td>已修正相邻窗口相关，用于判定。{(_s.TroughsAlignedToGc ? "谷底取自每次完整回收之后；" : "")}{_s.ValidTroughWindows} 个有效窗口，丢弃末尾残窗 {_s.DroppedTailWindows} 个");
                L($"<tr><td>Theil-Sen 中位斜率<td class=n>{Signed(_s.TheilSenSlopeMiBPerHour, 2)}<td class=n>{Signed(_s.TheilSenCiLowMiBPerHour, 2)} 到 {Signed(_s.TheilSenCiHighMiBPerHour, 2)}<td>不受个别异常窗口影响，用于复核");
                if (_s.EarlyLatePlateauComparable)
                    L($"<tr><td>初段与末段对比<td class=n>{SignedMib(_s.EarlyLateDeltaMiB)}<td class=n>{Signed(_s.EarlyLateDeltaPct, 2)}%<td>{Mib(_s.EarlyPlateauMedianMiB)} → {Mib(_s.LatePlateauMedianMiB)}");
                L("</tbody></table></div></details>");
            }
            L("</section>");
        }

        private void Stat(string label, string value) => L($"<div><span>{H(label)}</span><b>{H(value)}</b></div>");

        private void WriteWhere()
        {
            L("<section id=where><h2>内存去向</h2>");
            var layers = _s.AttributionLayers;
            var cps = layers?.Checkpoints ?? new List<LayerCheckpoint>();
            if (cps.Count == 0)
            {
                L("<p class=sub>没有拆账数据：运行中途被终止、崩溃，或关闭了拆账。</p></section>");
                return;
            }
            LayerCheckpoint At(string stage) => cps.FirstOrDefault(c => c.Stage == stage);
            var cold = At("ColdStart"); var s0 = At("Stage0_FormalEnd"); var s1 = At("Stage1_PostGc"); var s2 = At("Stage2b_PostClearAndGc");

            if (cold != null && s0 != null && s1 != null && s2 != null)
            {
                double end = s0.PrivateBytes / MiB;
                L($"<p class=sub>压测结束时进程占用 {Mib(end)}。随后依次强制回收垃圾、关闭工程，看每一步退回多少。</p>");
                var seg = new[]
                {
                    (Name: "强制回收后退回", V: (s0.PrivateBytes - s1.PrivateBytes) / MiB, C: "--s1", D: "还没来得及回收的 C# 临时对象，不是泄漏"),
                    (Name: "关闭工程后退回", V: (s1.PrivateBytes - s2.PrivateBytes) / MiB, C: "--s2", D: "工程运行占用的缓存和工作区"),
                    (Name: "关闭工程后仍留下", V: (s2.PrivateBytes - cold.PrivateBytes) / MiB, C: "--s3", D: "包含已加载的 DLL 和运行库。数值大不等于泄漏，要看它是否随运行时间增长"),
                    (Name: "程序启动时已有", V: cold.PrivateBytes / MiB, C: "--neutral", D: "未加载工程时的基础占用")
                };
                double total = seg.Sum(x => Math.Max(0, x.V));
                L("<div class=stack role=img aria-label='压测结束时的内存构成，数值见下表'>");
                foreach (var x in seg.Where(x => x.V > 0.05))
                    L($"<div style='flex:{Css(x.V / total * 100)} 0 0;background:var({x.C})' title='{H(x.Name)} {Mib(x.V)}'></div>");
                L("</div><div class=scroll><table><thead><tr><th>组成<th class=n>大小<th>含义</thead><tbody>");
                foreach (var x in seg) L($"<tr><td><span class='key box' style='background:var({x.C})'></span> {H(x.Name)}<td class=n>{Mib(x.V)}<td class=muted>{H(x.D)}");
                L($"<tr class=total><td>压测结束时合计<td class=n>{Mib(end)}<td></tbody></table></div>");
            }

            var b = layers.Breakdown;
            if (b != null && !string.IsNullOrEmpty(b.PrimarySuspectCategory))
            {
                double net = b.NetPrivateGrowthSinceWarmupMiB;
                double rest = net - b.Bucket2_ManagedLiveGrowthMiB - b.Bucket3_ClrRetainedOrFragmentedMiB;
                bool conflict = b.PrimarySuspectCategory.Contains("口径冲突");
                L("<h3>预热之后多出来的部分</h3>");
                L($"<p class=note>{H(b.SummaryChinese)}</p>");
                L("<div class=scroll><table><thead><tr><th>类别<th class=n>变化<th>怎么看</thead><tbody>");
                L($"<tr><td>C# 存活对象<td class=n>{SignedMib(b.Bucket2_ManagedLiveGrowthMiB)}<td class=muted>强制回收后仍被引用。持续增长时看下方的类型排行");
                L($"<tr><td>.NET 保留的空闲段<td class=n>{SignedMib(b.Bucket3_ClrRetainedOrFragmentedMiB)}<td class=muted>对象已释放，.NET 还没把内存还给系统，常见于频繁申请大数组");
                L(conflict
                    ? "<tr><td>C++ 原生内存<td class=n>无法计算<td class=muted>上面两项与净增的测量起点不同，相减没有意义"
                    : $"<tr><td>C++ 原生内存<td class=n>{SignedMib(rest)}<td class=muted>净增减去以上两项。持续增长时需要追因到 DLL");
                L($"<tr class=total><td>净增<td class=n>{SignedMib(net)}<td></tbody></table></div>");
                if (b.BoundNativeGrowthHighMiB is double hi && b.BoundNativeGrowthLowMiB is double lo && rest >= 2.0)
                    L($"<p class=muted>C++ 原生内存多出的部分里，关闭工程就会退回的有 {F(lo)} 到 {Mib(hi)}，其余关闭后仍留在进程里。只跑一次无法算得更准，“反复加载”测试可以直接测出每次加载残留多少。</p>");
                string gpu = b.Bucket6_GpuDedicatedDeltaMiB.HasValue ? SignedMib(b.Bucket6_GpuDedicatedDeltaMiB.Value) : "未采集";
                L("<div class=stats style='margin-top:20px'>");
                Stat("系统句柄", Signed(b.Bucket6_HandleDelta, 0));
                Stat("GDI 对象", Signed(b.Bucket6_GdiDelta, 0));
                Stat("USER 对象", Signed(b.Bucket6_UserDelta, 0));
                Stat("专用显存", gpu);
                L("</div>");
            }
            else
                L("<p class=note>释放工程前进程就结束了，拆账没有完成，只保留了下面这些快照。</p>");

            L("<details><summary>各阶段内存快照</summary><div class=scroll><table><thead><tr><th>时刻<th class=n>进程独占<th class=n>较上一步<th class=n>C# 存活<th class=n>句柄</thead><tbody>");
            LayerCheckpoint prev = null;
            foreach (var c in cps)
            {
                string d = prev == null ? "" : SignedMib((c.PrivateBytes - prev.PrivateBytes) / MiB);
                L($"<tr><td>{H(StageName(c.Stage))}<td class=n>{Mib(c.PrivateBytes / MiB)}<td class=n>{d}<td class=n>{Mib(c.ManagedLiveBytes / MiB)}<td class=n>{c.HandleCount:N0}");
                prev = c;
            }
            L("</tbody></table></div></details></section>");
        }

        private void WriteSource()
        {
            L("<section id=source><h2>增长来源</h2>");
            var attr = _s.Verdicts.First(v => v.Dimension == "内存增长归因");
            L($"<p class=sub>{Status(attr.Status)}　{H(attr.Reason)}</p>");

            var bis = _s.ToolBisect;
            if (bis != null)
            {
                L("<h3>视觉工具</h3>");
                string who = bis.SuspectedTools.Count > 0 ? string.Join("、", bis.SuspectedTools.Select(t => $"<code>{H(t)}</code>")) : "没有找到单个可疑工具";
                string proof = bis.SuspectedTools.Count == 0 ? "" : bis.CounterProofVerified
                    ? $"。禁用它们再跑一遍，增长从每轮 {Kib(bis.BaselineRateBytesPerRun)} 降到 {Kib(Math.Max(0, bis.CounterProofRateBytesPerRun))}{(bis.RestoredRateBytesPerRun.HasValue ? $"；只恢复它们，又回到每轮 {Kib(bis.RestoredRateBytesPerRun.Value)}" : "")}"
                    : bis.Steps.Count == 0 ? "" : "。没有通过验证，不能确认就是它们";
                L($"<p>{who}{proof}。</p><p class=muted>{H(bis.SummaryChinese)}</p>");
                foreach (var u in bis.Unresolved)
                    L($"<details><summary>没有查清的 {u.Tools.Count} 个工具，每轮共 {Kib(u.BytesPerRun)}</summary><p class=muted>{H(u.Reason)}</p><p class='brk mono'>{string.Join("<br>", u.Tools.Select(H))}</p></details>");
                if (bis.Steps.Count > 0)
                {
                    L($"<details><summary>排查过程，共 {bis.Steps.Count} 步</summary><p class=muted>工具按依赖顺序逐批加入。加入哪一批之后每轮增长变多，来源就在那一批里。</p><div class=scroll><table><thead><tr><th class=n>步<th>测试内容<th class=n>启用工具<th class=n>连带上游<th class=n>每轮增长<th>结果</thead><tbody>");
                    foreach (var st in bis.Steps)
                        L($"<tr><td class=n>{st.StepIndex}<td>{H(st.Label)}<td class=n>{st.EnabledTargetTools.Count}<td class=n>{st.PreservedUpstreamTools.Count}<td class=n>{F(st.NetGrowthBytesPerRun / 1024.0)}{(st.StandardErrorBytesPerRun > 0 ? " ± " + F(2 * st.StandardErrorBytesPerRun / 1024.0) : "")} KiB<td>{(!st.ExecutionValid ? "无效：" + H(st.InvalidReason) : st.ExceedsThreshold ? "在增长" : "没有增长")}");
                    L("</tbody></table></div></details>");
                }
            }

            var tl = _s.ToolTimelineAttribution;
            if (tl != null && tl.Tools.Count > 0)
            {
                L("<h3>按工具运行时段归属的内存</h3>");
                var top = tl.Tools.Take(16).ToList();
                long max = Math.Max(1, top.Max(t => t.TotalAttributedBytes));
                L("<div class=scroll><table><thead><tr><th>工具<th>类型<th class=n>平均耗时<th class=n>内存<th class=n>句柄<th>主要原因</thead><tbody>");
                foreach (var t in top)
                    L($"<tr><td class='brk mono'>{H(t.ToolPath)}<td>{H(t.ToolType)}<td class=n>{F(t.MeanElapsedMs, 2)} ms<td class=n>{SignedMib(t.TotalAttributedBytes / MiB)}{Bar(t.TotalAttributedBytes, max)}<td class=n>{Signed(t.AttributedHandleDelta, 0)}<td>{H(t.PrimaryCause)}");
                L("</tbody></table></div>");
            }

            var mg = _s.ManagedHeapDiff;
            if (mg != null)
            {
                L($"<h3>C# 类型，净变化 {SignedMib(mg.NetManagedDeltaBytes / MiB)}</h3>");
                if (mg.TopGrowingTypes.Count == 0) L("<p class=muted>没有发现持续增长的类型。</p>");
                else
                {
                    var top = mg.TopGrowingTypes.Take(20).ToList();
                    long max = Math.Max(1, top.Max(t => t.BytesDelta));
                    if (top.Count > 8) L("<input type=search data-filter=tbl-mg placeholder='按类型名筛选' aria-label='按类型名筛选'>");
                    L("<div class=scroll><table id=tbl-mg><thead><tr><th>类型<th class=n>增加的对象<th class=n>增加的内存<th>被谁引用</thead><tbody>");
                    foreach (var t in top)
                        L($"<tr><td class='brk mono'>{H(t.TypeName)}<td class=n>{Signed(t.CountDelta, 0)}<td class=n>{SignedMib(t.BytesDelta / MiB)}{Bar(t.BytesDelta, max)}<td class=brk>{RootChain(t.SampleGcRootPath)}");
                    L("</tbody></table></div>");
                }
            }

            var nat = _s.NativeAllocTop;
            if (nat != null)
            {
                bool fallback = nat.TopSources.Count > 0 && !nat.TopSources.Any(OfflineAnalyzer.HasCodeLocation);
                L("<h3>C++ 内存来源</h3>");
                if (fallback) L("<p class=note>没有拿到调用栈，下面只是按内存区域分类，不能对应到具体 DLL。以管理员身份重新追因可以得到调用栈。</p>");
                else if (!string.IsNullOrWhiteSpace(nat.UnexplainedNote)) L($"<p class=note>{H(nat.UnexplainedNote)}</p>");
                if (nat.TopSources.Count > 0)
                {
                    var top = nat.TopSources.Take(20).ToList();
                    long max = Math.Max(1, top.Max(t => t.NetBytes));
                    L("<div class=scroll><table><thead><tr><th>模块和调用栈<th>分配方式<th class=n>未释放<th class=n>块数<th>特征</thead><tbody>");
                    foreach (var n in top)
                    {
                        string stack = n.CallStack != null && n.CallStack.Count > 0
                            ? $"<details><summary>调用栈，{n.CallStack.Count} 层</summary><ol class=chain>{string.Concat(n.CallStack.Select(c => $"<li>{H(c)}"))}</ol></details>"
                            : string.IsNullOrEmpty(n.TopFrame) ? "" : $"<div class='muted small'>{H(n.TopFrame)}</div>";
                        string firm = string.IsNullOrEmpty(n.CompanyName) ? "" : $" <span class='muted small'>{H(n.CompanyName)}</span>";
                        L($"<tr><td class=brk><span class=mono>{H(n.ModuleName)}</span>{firm}{stack}<td>{H(n.AllocatorKind)}<td class=n>{SignedMib(n.NetBytes / MiB)}{Bar(n.NetBytes, max)}<td class=n>{n.OutstandingBlocks:N0}<div class='muted small'>每块约 {Kib(n.TypicalBlockSizeBytes)}</div><td>{H(n.PatternLabel)}{(n.RunsWithResiduePct is double pct ? $"<div class='muted small'>{F(pct, 0)}% 的轮次有残留，平均每轮 {Kib(n.BytesPerRun ?? 0)}</div>" : "")}");
                    }
                    L("</tbody></table></div>");
                }
            }

            var handles = _s.HandleTypeDiffs.Where(h => h.DeltaCount > 0).Take(12).ToList();
            if (handles.Count > 0)
            {
                L("<h3>系统句柄</h3><div class=scroll><table><thead><tr><th>类型<th class=n>预热结束<th class=n>压测结束<th class=n>增加</thead><tbody>");
                foreach (var h in handles) L($"<tr><td class=mono>{H(h.TypeName)}<td class=n>{h.BaselineCount:N0}<td class=n>{h.EndCount:N0}<td class=n>{Signed(h.DeltaCount, 0)}");
                L("</tbody></table></div>");
            }

            var regions = _s.VmRegionDiffs.Where(v => Math.Abs(v.DeltaBytes) > 128 * 1024).OrderByDescending(v => Math.Abs(v.DeltaBytes)).Take(12).ToList();
            if (regions.Count > 0)
            {
                L("<details><summary>虚拟内存区域变化</summary><p class='muted small'>按 Windows 内存区域统计，与上面的 C# 数字有重叠，不能相加。");
                if (_s.IsFormalAcceptanceEligible) L("标准压测的起点没有强制回收，负值代表已回收的临时内存。");
                L("</p><div class=scroll><table><thead><tr><th>区域<th>块大小或文件<th class=n>预热结束<th class=n>压测结束<th class=n>变化<th class=n>区域数</thead><tbody>");
                foreach (var r in regions)
                    L($"<tr><td>{H(RegionName(r.Category))}<td class='brk mono'>{H(r.SubDetail)}<td class=n>{Mib(r.BaselineBytes / MiB)}<td class=n>{Mib(r.EndBytes / MiB)}<td class=n>{SignedMib(r.DeltaBytes / MiB)}<td class=n>{Signed(r.DeltaRegionCount, 0)}");
                L("</tbody></table></div></details>");
            }
            L("</section>");
        }

        private static string Bar(long v, long max) => v <= 0 ? "" : $"<div class=bar style='width:{Css(100.0 * v / max)}%;margin-left:auto'></div>";

        private static string RootChain(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "<span class=muted>未找到引用链</span>";
            var parts = path.Split(new[] { " -> ", " → " }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length <= 1) return $"<span class=mono>{H(path)}</span>";
            return $"<details><summary class=mono>{H(parts[0])}</summary><ol class=chain>{string.Concat(parts.Skip(1).Select(p => $"<li>{H(p)}"))}</ol></details>";
        }

        private void WriteSpeed()
        {
            L("<section id=speed><h2>耗时</h2>");
            if (_raw.Runs.Count < 2)
            {
                L("<p class=sub>完成的轮次不足，没有耗时数据。</p></section>");
                return;
            }
            L("<div class=stats>");
            Stat("中位", F(_s.LatencyP50Ms) + " ms");
            Stat("P95", F(_s.LatencyP95Ms) + " ms");
            Stat("最慢", F(_s.LatencyMaxMs) + " ms");
            Stat("初段到末段", Signed(_s.LatencyDriftPct) + "%");
            Stat("端到端吞吐", F(_s.EndToEndRunsPerSec, 2) + " 轮/秒");
            L("</div>");
            L("<div class=chart><svg id=c-lat role=img tabindex=0 aria-label='单轮耗时随轮次变化的曲线，可用左右方向键查看数值'></svg><div class=tip id=tip-lat></div></div>");
            if (_s.SlowIntervals.Count == 0) L("<p class=muted>没有持续变慢的时段。</p>");
            else
            {
                L("<h3>持续变慢的时段</h3><div class=scroll><table><thead><tr><th>轮次<th class=n>持续<th class=n>中位<th class=n>P95<th class=n>整机 CPU<th class=n>本进程 CPU<th>同时占用 CPU 的进程<th>可能原因</thead><tbody>");
                foreach (var z in _s.SlowIntervals)
                    L($"<tr><td>{z.StartSeq:N0} 到 {z.EndSeq:N0}<td class=n>{Duration(z.DurationSeconds)}<td class=n>{F(z.MedianMs)} ms<td class=n>{F(z.P95Ms)} ms<td class=n>{F(z.AvgSysCpuPct, 0)}%<td class=n>{F(z.AvgProcCpuPct, 0)}%<td class=brk>{H(z.TopCompetingProcess)}<td>{H(z.LikelyCause)}");
                L("</tbody></table></div>");
            }

            if (_s.ToolTimings != null && _s.ToolTimings.Count > 0)
            {
                var leaves = _s.ToolTimings.Where(t => !t.IsBlock).OrderByDescending(t => t.MeanTotalMs).ToList();
                var blocks = _s.ToolTimings.Where(t => t.IsBlock).OrderByDescending(t => t.MeanTotalMs).ToList();
                var primary = leaves.Count > 0 ? leaves : blocks;
                double maxMean = Math.Max(0.001, primary.Max(t => t.MeanTotalMs));

                L("<h3>各工具运行时间" + Tip("来自每个工具自身的 RunStatus.TotalTime（单位毫秒，不依赖回调事件，所有模式均可用）。按平均耗时从慢到快排序，方便一眼找到拖慢节拍的工具。") + "</h3>");
                if (primary.Count > 8) L("<input type=search data-filter=tbl-tool-time placeholder='按工具名或类型筛选' aria-label='按工具名或类型筛选'>");
                L("<div class=scroll><table id=tbl-tool-time><thead><tr><th>工具<th>类型<th class=n>平均<th class=n>中位<th class=n>P95<th class=n>最慢<th class=n>占整轮</thead><tbody>");
                foreach (var t in primary)
                {
                    string bar = t.MeanTotalMs > 0 ? $"<div class=bar style='width:{Css(Math.Min(100.0, 100.0 * t.MeanTotalMs / maxMean))}%;margin-left:auto'></div>" : "";
                    L($"<tr><td class='brk mono'>{H(t.ToolPath)}<td>{H(t.ToolType)}<td class=n>{F(t.MeanTotalMs, 2)} ms{bar}<td class=n>{F(t.P50TotalMs, 2)} ms<td class=n>{F(t.P95TotalMs, 2)} ms<td class=n>{F(t.MaxTotalMs, 2)} ms<td class=n>{F(t.ShareOfRunPct, 1)}%");
                }
                L("</tbody></table></div>");

                if (leaves.Count > 0 && blocks.Count > 0)
                {
                    L($"<details><summary>ToolBlock 汇总耗时（{blocks.Count} 个容器块）</summary><div class=scroll><table><thead><tr><th>ToolBlock<th class=n>平均<th class=n>中位<th class=n>P95<th class=n>最慢</thead><tbody>");
                    foreach (var b in blocks)
                        L($"<tr><td class='brk mono'>{H(b.ToolPath)}<td class=n>{F(b.MeanTotalMs, 2)} ms<td class=n>{F(b.P50TotalMs, 2)} ms<td class=n>{F(b.P95TotalMs, 2)} ms<td class=n>{F(b.MaxTotalMs, 2)} ms");
                    L("</tbody></table></div></details>");
                }
            }
            L("</section>");
        }

        private void WriteAudit()
        {
            L("<section id=audit><h2>结果与工程</h2>");
            L("<div class=stats>");
            Stat("通过 / 不通过", $"{_s.AcceptRuns:N0} / {_s.RejectRuns:N0}");
            Stat("异常轮次", _s.ExceptionRuns.ToString("N0", Inv));
            Stat("节点状态变化", $"{_s.TotalNodeStatusChanges:N0}");
            Stat("数值超出允差", $"{_s.TotalScalarToleranceViolations:N0}");
            L("</div>");
            L($"<p>每轮与首轮对比 {_s.BaselineNodesCount} 个节点状态和 {_s.BaselineScalarsCount} 个数值输出，允差 {_s.ScalarToleranceUsed.ToString("G6", Inv)}。这只说明结果前后一致，不说明结果正确：{H(_s.GroundTruthAccuracyStatus)}。</p>");
            if (_s.UncheckedNonScalarOutputs.Count > 0)
                L($"<details><summary>{_s.UncheckedNonScalarOutputs.Count} 个图像或复杂输出没有比对</summary><p class='mono brk'>{H(string.Join("、", _s.UncheckedNonScalarOutputs))}</p></details>");
            if (_s.ChangedScalarStats.Count > 0)
            {
                L($"<details open><summary>{_s.ChangedScalarStats.Count} 个数值输出发生过变化</summary><div class=scroll><table><thead><tr><th>输出<th>首轮值<th class=n>不同取值<th class=n>变化次数<th class=n>最大偏差<th class=n>超出允差</thead><tbody>");
                foreach (var c in _s.ChangedScalarStats.Take(20))
                    L($"<tr><td class='brk mono'>{H(c.Key)}<td class=mono>{H(c.BaselineValue)}<td class=n>{c.DistinctValues:N0}<td class=n>{c.ChangeCount:N0}<td class=n>{c.MaxAbsDiff.ToString("G6", Inv)}<td class=n>{c.ExceedToleranceCount:N0}");
                L("</tbody></table></div></details>");
            }
            if (_raw.Hashes != null)
            {
                var h = _raw.Hashes;
                bool finished = !string.IsNullOrEmpty(h.MasterSha256After);
                L("<h3>原始工程文件</h3>");
                L(!finished ? $"<p>{Status(VerdictStatus.NotEvaluated)}　运行没有正常结束，未做运行后的指纹比对。</p>"
                    : h.MasterUnchanged ? $"<p>{Status(VerdictStatus.Green)}　运行前后 SHA-256 一致，文件没有被修改。</p>"
                    : $"<p>{Status(VerdictStatus.Red)}　运行前后 SHA-256 不一致，文件被改动过。</p>");
                L($"<details><summary>指纹</summary><p class=mono style='overflow-wrap:anywhere'>{H(h.MasterPath)}<br>运行前 {H(h.MasterSha256Before)}<br>运行后 {H(finished ? h.MasterSha256After : "未采集")}</p></details>");
            }
            L("</section>");
        }

        private void WriteLimits()
        {
            L("<section id=limits><h2>说明</h2>");
            if (_s.NotesAndLimitations.Count > 0)
                L("<ul class=plain>" + string.Concat(_s.NotesAndLimitations.Select(n => $"<li>{H(n)}")) + "</ul>");
            var e = _raw.Environment;
            if (e != null)
                L($"<p class=muted>测试机 {H(e.MachineName)}，{H(e.OsVersion)}，{e.LogicalProcessors} 逻辑核，内存 {F(e.TotalPhysicalMemoryGiB)} GiB，电源计划 {H(e.PowerPlan)}，.NET {H(e.ClrVersion)}{(e.GcIsServerGc ? "（服务器 GC）" : "")}。</p>");
            L("<p class=muted>原始数据：同目录的 summary.json 和 window-troughs.csv，以及上级目录的 resources.csv 和 runs.csv。</p>");
            L("</section>");
        }

        // ---------------------------------------------------------------- chart data

        private string DataJson()
        {
            const int buckets = 700;
            var res = _raw.Resources;
            var mem = Chunk(res, buckets).Select(g => new
            {
                t = Math.Round(Math.Max(0, g[0].ElapsedSeconds - res[0].ElapsedSeconds), 1),
                v = Math.Round(g[g.Count - 1].PrivateBytes / MiB, 2),
                lo = Math.Round(g.Min(r => r.PrivateBytes) / MiB, 2),
                hi = Math.Round(g.Max(r => r.PrivateBytes) / MiB, 2),
                ws = Math.Round(g[g.Count - 1].WorkingSetBytes / MiB, 2),
                it = g[g.Count - 1].Iteration,
                h = g[g.Count - 1].HandleCount,
                cpu = Math.Round(g.Average(r => r.SysCpuPct), 0)
            }).ToList();
            var lat = Chunk(_raw.Runs, buckets).Select(g => new
            {
                s = g[0].Seq,
                n = g.Count,
                v = Math.Round(StatsMath.Median(g.Select(r => r.ElapsedMs).ToList()), 2),
                lo = Math.Round(g.Min(r => r.ElapsedMs), 2),
                hi = Math.Round(g.Max(r => r.ElapsedMs), 2)
            }).ToList();
            double t0 = res.Count > 0 ? res[0].ElapsedSeconds : 0;
            string trend = _s.Verdicts.FirstOrDefault(v => v.Dimension == "内存增长趋势")?.Status ?? "";
            string tone = trend == VerdictStatus.Green ? "good" : trend == VerdictStatus.Yellow ? "warn" : trend == VerdictStatus.Red ? "bad" : "unsure";
            var payload = new
            {
                mem,
                lat,
                troughs = _troughs.Where(t => !t.DroppedAsShortTail).Select(t => new { t = Math.Round((t.StartElapsedS + t.EndElapsedS) / 2 - t0, 1), v = Math.Round(t.FloorMiB, 2) }),
                warm = Math.Round((_s.MeasurementStartElapsedS > 0 ? _s.MeasurementStartElapsedS : _firstRunS + _raw.Config.WarmupSeconds) - t0, 1),
                cyc = _s.Reload?.Cycles.Select(c => new { c = c.Cycle, v = Math.Round(c.ClosedPrivateBytes / MiB, 2), open = Math.Round(c.OpenPrivateBytes / MiB, 2), h = c.ClosedHandles }),
                skip = _s.Reload?.SkippedCycles ?? 0,
                slow = Math.Round(_s.SlowThresholdUsedMs, 1),
                zones = _s.SlowIntervals.Select(z => new { a = z.StartSeq, b = z.EndSeq }),
                trend = _s.TrendEvaluated
                    ? new { v = Math.Round(_s.HacSlopeMiBPerHour, 3), lo = Math.Round(_s.HacCiLowMiBPerHour, 3), hi = Math.Round(_s.HacCiHighMiBPerHour, 3), allow = _s.AllowedGrowthMiBPerHour, tone }
                    : null
            };
            return JsonConvert.SerializeObject(payload).Replace("</", "<\\/");
        }

        private static IEnumerable<List<T>> Chunk<T>(List<T> src, int buckets)
        {
            int n = src == null ? 0 : src.Count;
            int k = Math.Min(n, buckets);
            for (int i = 0; i < k; i++)
            {
                int a = (int)((long)i * n / k), b = (int)((long)(i + 1) * n / k);
                yield return src.GetRange(a, b - a);
            }
        }
    }
}
