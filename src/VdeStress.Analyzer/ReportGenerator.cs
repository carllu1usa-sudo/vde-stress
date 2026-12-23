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
            tCsv.AppendLine("window_index,start_s,end_s,center_hours,sample_count,dropped_tail,p05_mib,p01_mib,min_mib,p50_mib,shallow_outlier");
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
                    t.IsShallowOutlier ? "1" : "0"));
            }
            Utilities.WriteTextAtomic(Path.Combine(analysisDir, "window-troughs.csv"), tCsv.ToString());

            // 3. Standalone SVG charts (for archival/embedding outside browser)
            Utilities.WriteTextAtomic(Path.Combine(chartsDir, "memory-overview.svg"), BuildStandaloneMemorySvg(raw.Resources, raw.Config.WarmupSeconds));
            Utilities.WriteTextAtomic(Path.Combine(chartsDir, "memory-troughs.svg"), BuildStandaloneTroughSvg(troughs, summary));

            // 4. Professional dotMemory-style interactive single-file HTML report
            string html = BuildDotMemoryStyleHtml(summary, troughs, raw);
            Utilities.WriteTextAtomic(Path.Combine(analysisDir, "report.html"), html);

            // 5. Plain-Chinese Markdown summary
            string md = BuildMarkdownReport(summary, troughs, raw);
            Utilities.WriteTextAtomic(Path.Combine(analysisDir, "report.md"), md);
        }

        private static string H(string s) => WebUtility.HtmlEncode(s ?? "");

        private static string ModeFriendlyName(string mode)
        {
            switch ((mode ?? "").ToLowerInvariant())
            {
                case "formal": return "标准连续压测 + 自动拆账（模式 A）";
                case "diagnose": return "深度根因追因（模式 B）";
                case "bisect": return "视觉工具节点定位（模式 C）";
                default: return mode ?? "";
            }
        }

        private static string DimFriendlyName(string dim)
        {
            switch (dim)
            {
                case "稳定性": return "运行稳定性";
                case "内存安全水位": return "内存峰值安全";
                case "内存增长趋势": return "内存泄漏趋势";
                case "内存增长归因": return "增长原因定位";
                case "速度与阶段慢态": return "算法耗时与卡顿";
                case "结果一致性": return "算法结果一致性";
                default: return dim;
            }
        }

        private static string CategoryFriendlyName(string cat)
        {
            switch (cat)
            {
                case "WindowsHeap": return "C++ 常规堆内存（Heap）";
                case "VirtualAllocPrivate": return "C++ 大块原生内存（VirtualAlloc / 图像缓存池）";
                case "MappedFile": return "文件映射内存（Mapped File）";
                case "ThreadStack": return "线程栈空间（Thread Stack）";
                case "ImageDll": return "动态库代码映射（DLL Image）";
                default: return cat;
            }
        }

        private static string Badge(string status)
        {
            switch ((status ?? "").ToUpperInvariant())
            {
                case "GREEN": return "<span class='pill pill-green'>正常</span>";
                case "YELLOW": return "<span class='pill pill-yellow'>需关注</span>";
                case "RED": return "<span class='pill pill-red'>异常 / 告警</span>";
                default: return "<span class='pill pill-blue'>已诊断</span>";
            }
        }

        private static string FormatBytesMiB(double mib, bool signed = false)
        {
            if (signed) return mib.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + " MiB";
            return mib.ToString("0.00", CultureInfo.InvariantCulture) + " MiB";
        }

        private static string FormatDuration(double sec)
        {
            if (sec < 60) return $"{sec:F1} 秒";
            if (sec < 3600) return $"{(int)(sec / 60)} 分 {sec % 60:F0} 秒";
            int h = (int)(sec / 3600);
            int m = (int)((sec % 3600) / 60);
            return $"{h} 小时 {m} 分";
        }

        private static string BuildInteractiveDataJson(AnalysisSummary s, List<WindowTroughRecord> troughs, LoadedRunData raw)
        {
            // Downsample resource timeline cleanly to <= 360 points for smooth interactive canvas hover
            var resList = raw.Resources ?? new List<ResourceSample>();
            int rStep = Math.Max(1, resList.Count / 360);
            var memPts = new List<object>();
            for (int i = 0; i < resList.Count; i += rStep)
            {
                var p = resList[i];
                memPts.Add(new
                {
                    t = Math.Round(p.ElapsedSeconds, 2),
                    it = p.Iteration,
                    priv = Math.Round(p.PrivateBytes / MiB, 2),
                    ws = Math.Round(p.WorkingSetBytes / MiB, 2),
                    hnd = p.HandleCount,
                    cpu = Math.Round(p.SysCpuPct, 1),
                    pcpu = Math.Round(p.ProcCpuPctTotal, 1),
                    st = p.State
                });
            }
            if (resList.Count > 0 && (memPts.Count == 0 || (resList.Count - 1) % rStep != 0))
            {
                var p = resList[resList.Count - 1];
                memPts.Add(new
                {
                    t = Math.Round(p.ElapsedSeconds, 2),
                    it = p.Iteration,
                    priv = Math.Round(p.PrivateBytes / MiB, 2),
                    ws = Math.Round(p.WorkingSetBytes / MiB, 2),
                    hnd = p.HandleCount,
                    cpu = Math.Round(p.SysCpuPct, 1),
                    pcpu = Math.Round(p.ProcCpuPctTotal, 1),
                    st = p.State
                });
            }

            // Downsample latency series to <= 400 points
            var runList = raw.Runs ?? new List<RunRecord>();
            int lStep = Math.Max(1, runList.Count / 400);
            var latPts = new List<object>();
            for (int i = 0; i < runList.Count; i += lStep)
            {
                var r = runList[i];
                latPts.Add(new { seq = r.Seq, ms = Math.Round(r.ElapsedMs, 2), outc = r.Outcome });
            }
            if (runList.Count > 0 && (latPts.Count == 0 || (runList.Count - 1) % lStep != 0))
            {
                var r = runList[runList.Count - 1];
                latPts.Add(new { seq = r.Seq, ms = Math.Round(r.ElapsedMs, 2), outc = r.Outcome });
            }

            // Determine warmup vertical marker on elapsed_s axis
            var firstRunS = resList.FirstOrDefault(x => x.Iteration >= 1 || x.State == "Running")?.ElapsedSeconds ?? 0;
            double warmLineS = firstRunS + raw.Config.WarmupSeconds;

            var troughPts = troughs.Select(t => new
            {
                idx = t.WindowIndex,
                s = Math.Round(t.StartElapsedS, 1),
                e = Math.Round(t.EndElapsedS, 1),
                h = Math.Round(t.CenterHours, 4),
                p05 = Math.Round(t.PrivateP05MiB, 2),
                p01 = Math.Round(t.PrivateP01MiB, 2),
                drop = t.DroppedAsShortTail,
                outlier = t.IsShallowOutlier
            }).ToList();

            var payload = new
            {
                mem = memPts,
                lat = latPts,
                troughs = troughPts,
                warmupS = Math.Round(warmLineS, 2),
                firstRunS = Math.Round(firstRunS, 2),
                hacSlope = Math.Round(s.HacSlopeMiBPerHour, 3),
                slowThreshMs = Math.Round(s.SlowThresholdUsedMs, 2),
                slowZones = s.SlowIntervals.Select(z => new { s = z.StartSeq, e = z.EndSeq, dur = Math.Round(z.DurationSeconds, 1), cause = z.LikelyCause }).ToList()
            };

            // Prevent </script> injection
            return JsonConvert.SerializeObject(payload).Replace("</", "<\\/");
        }

        private static string BuildDotMemoryStyleHtml(AnalysisSummary s, List<WindowTroughRecord> troughs, LoadedRunData raw)
        {
            string dataJson = BuildInteractiveDataJson(s, troughs, raw);
            var sb = new StringBuilder(65536);

            // Overall banner status
            bool hasRed = s.Verdicts.Any(v => v.Status == "RED");
            bool hasYellow = s.Verdicts.Any(v => v.Status == "YELLOW");
            string overallCls = hasRed ? "status-red" : (hasYellow ? "status-yellow" : "status-green");
            string overallTitle = !s.IsFormalAcceptanceEligible
                ? "深度归因诊断报告（仅用于定位内存来源，不计入正式性能验收）"
                : (hasRed ? "检测到异常项，请查看下方自动诊断结论" : (hasYellow ? "整体运行稳定，有关注项需进一步核查" : "全部核心指标正常通过"));

            // Memory composition for dotMemory-style stacked bar at Stage1 / Stage0
            var cps = s.AttributionLayers?.Checkpoints ?? new List<LayerCheckpoint>();
            var s0 = cps.FirstOrDefault(c => c.Stage == "Stage0_FormalEnd");
            var s1 = cps.FirstOrDefault(c => c.Stage == "Stage1_PostGc");
            var s2b = cps.FirstOrDefault(c => c.Stage == "Stage2b_PostClearAndGc");
            var warm = cps.FirstOrDefault(c => c.Stage == "WarmupEnd");
            var cold = cps.FirstOrDefault(c => c.Stage == "ColdStart");
            var bk = s.AttributionLayers?.Breakdown;

            double compTotal = s0 != null && s0.PrivateBytes > 0 ? s0.PrivateBytes / MiB : Math.Max(1.0, s.SteadyP50PrivateMiB);
            double compTempGc = bk != null ? Math.Max(0, bk.Bucket1_ReclaimableManagedTempMiB) : 0;
            double compManagedLive = s1 != null ? s1.ManagedLiveBytes / MiB : 0;
            double compClrFree = s1 != null ? Math.Max(0, (s1.ClrCommittedBytes - s1.ManagedLiveBytes) / MiB) : 0;
            double compTbNative = bk != null ? Math.Max(0, bk.Bucket4_ToolBlockBoundNativeMiB) : 0;
            double compBaseNative = Math.Max(0, compTotal - compTempGc - compManagedLive - compClrFree - compTbNative);

            double Pct(double v) => Math.Max(0, Math.Min(100, 100.0 * v / Math.Max(0.1, compTotal)));

            sb.AppendLine("<!DOCTYPE html><html lang='zh-CN'><head><meta charset='UTF-8'/>");
            sb.AppendLine($"<meta name='viewport' content='width=device-width,initial-scale=1'/>");
            sb.AppendLine($"<title>内存分析与压测报告 - {H(raw.Config.RunLabel)}</title>");
            sb.AppendLine(@"<style>
:root{
  --bg:#f3f5f8; --surface:#ffffff; --sidebar:#1b1f2a; --sidebar-hover:#272d3d; --sidebar-active:#2f6fed;
  --text:#181d27; --muted:#5f6b7d; --border:#e2e8f0;
  --blue:#2f6fed; --purple:#7c3aed; --teal:#0d9488; --amber:#d97706; --red:#dc2626; --green:#059669;
  --mono:'Cascadia Mono','Consolas','Courier New',monospace;
}
*{box-sizing:border-box;}
body{margin:0;font-family:'Microsoft YaHei UI','Segoe UI',system-ui,sans-serif;background:var(--bg);color:var(--text);font-size:13.5px;line-height:1.55;}
.app{display:flex;min-height:100vh;}
.sidebar{width:236px;background:var(--sidebar);color:#cbd5e1;flex-shrink:0;position:sticky;top:0;height:100vh;display:flex;flex-direction:column;padding:18px 12px;}
.brand{padding:6px 10px 16px;border-bottom:1px solid #2d3548;margin-bottom:12px;}
.brand-title{color:#fff;font-weight:700;font-size:15px;letter-spacing:.3px;}
.brand-sub{font-size:11.5px;color:#8b9bb4;margin-top:3px;}
.nav-item{display:flex;align-items:center;gap:9px;padding:9px 12px;border-radius:7px;color:#cbd5e1;text-decoration:none;font-size:13px;margin-bottom:3px;cursor:pointer;transition:.15s;}
.nav-item:hover{background:var(--sidebar-hover);color:#fff;}
.nav-item.active{background:var(--sidebar-active);color:#fff;font-weight:600;}
.nav-dot{width:8px;height:8px;border-radius:50%;flex-shrink:0;}
.nav-footer{margin-top:auto;padding:12px 10px 4px;border-top:1px solid #2d3548;font-size:11.5px;color:#8b9bb4;}
.main{flex:1;padding:22px 28px 48px;max-width:1360px;min-width:0;}
.topbar{display:flex;justify-content:space-between;align-items:flex-start;gap:16px;margin-bottom:16px;flex-wrap:wrap;}
.title-h1{margin:0;font-size:21px;font-weight:700;color:#0f172a;}
.meta-line{font-size:12.5px;color:var(--muted);margin-top:4px;}
.meta-line code{background:#e8eef7;color:#1e3a8a;padding:1px 6px;border-radius:4px;font-family:var(--mono);font-size:12px;}
.banner{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:13px 18px;border-radius:10px;margin-bottom:18px;font-weight:600;}
.status-green{background:#ecfdf5;border:1px solid #6ee7b7;color:#065f46;}
.status-yellow{background:#fffbeb;border:1px solid #fcd34d;color:#92400e;}
.status-red{background:#fef2f2;border:1px solid #fca5a5;color:#991b1b;}
.section{scroll-margin-top:18px;margin-bottom:22px;}
.card{background:var(--surface);border:1px solid var(--border);border-radius:10px;padding:18px 20px;box-shadow:0 1px 2px rgba(15,23,42,.04);margin-bottom:16px;}
.card-hd{display:flex;justify-content:space-between;align-items:center;gap:12px;margin-bottom:14px;flex-wrap:wrap;}
.card-title{margin:0;font-size:16px;font-weight:700;color:#0f172a;display:flex;align-items:center;gap:8px;}
.card-sub{font-size:12px;color:var(--muted);}
.kpi-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(195px,1fr));gap:12px;margin-bottom:16px;}
.kpi{background:var(--surface);border:1px solid var(--border);border-radius:10px;padding:14px 16px;position:relative;overflow:hidden;}
.kpi::before{content:'';position:absolute;left:0;top:0;bottom:0;width:4px;background:var(--kpi-c,var(--blue));}
.kpi-lbl{font-size:12px;color:var(--muted);display:flex;align-items:center;gap:5px;}
.kpi-val{font-size:21px;font-weight:700;color:#0f172a;margin-top:5px;font-variant-numeric:tabular-nums;}
.kpi-sub{font-size:11.5px;color:var(--muted);margin-top:4px;}
.tip{display:inline-flex;align-items:center;justify-content:center;width:15px;height:15px;border-radius:50%;background:#e2e8f0;color:#475569;font-size:10px;font-weight:700;cursor:help;position:relative;}
.tip:hover::after{content:attr(data-tip);position:absolute;left:50%;bottom:130%;transform:translateX(-50%);width:240px;background:#0f172a;color:#f8fafc;padding:8px 10px;border-radius:6px;font-size:11.5px;font-weight:400;line-height:1.45;z-index:99;box-shadow:0 6px 18px rgba(0,0,0,.22);white-space:normal;text-align:left;pointer-events:none;}
.pill{display:inline-block;padding:2px 9px;border-radius:999px;font-size:11.5px;font-weight:700;white-space:nowrap;}
.pill-green{background:#dcfce7;color:#166534;}
.pill-yellow{background:#fef3c7;color:#92400e;}
.pill-red{background:#fee2e2;color:#991b1b;}
.pill-blue{background:#dbeafe;color:#1e40af;}
.insp-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(310px,1fr));gap:12px;}
.insp-card{border:1px solid var(--border);border-radius:8px;padding:12px 14px;background:#fafbfd;}
.insp-head{display:flex;justify-content:space-between;align-items:center;margin-bottom:6px;}
.insp-name{font-weight:700;font-size:14px;color:#0f172a;}
.insp-desc{font-size:12.5px;color:#334155;}
.insp-ev{font-size:11.5px;color:var(--muted);font-family:var(--mono);margin-top:6px;background:#f1f5f9;padding:4px 7px;border-radius:5px;word-break:break-all;}

/* dotMemory Snapshot Strip */
.snap-strip{display:flex;gap:10px;overflow-x:auto;padding-bottom:6px;margin-bottom:14px;align-items:stretch;}
.snap-box{min-width:175px;flex:1;border:1px solid var(--border);border-radius:8px;padding:11px 12px;background:#fff;position:relative;}
.snap-box.highlight{border-color:#2f6fed;background:#f8fbff;}
.snap-tag{font-size:11px;font-weight:700;color:#2f6fed;text-transform:uppercase;letter-spacing:.3px;}
.snap-name{font-size:13px;font-weight:700;color:#0f172a;margin:2px 0 6px;}
.snap-num{font-size:18px;font-weight:700;color:#0f172a;font-variant-numeric:tabular-nums;}
.snap-delta{font-size:12px;font-weight:600;margin-top:2px;}
.snap-delta.up{color:var(--red);}
.snap-delta.down{color:var(--green);}
.snap-delta.flat{color:var(--muted);}
.snap-meta{font-size:11px;color:var(--muted);margin-top:5px;}
.snap-arrow{display:flex;align-items:center;color:#94a3b8;font-size:18px;font-weight:700;flex-shrink:0;}

/* dotMemory Stacked Memory Composition Bar */
.comp-bar{height:28px;border-radius:7px;overflow:hidden;display:flex;background:#e2e8f0;margin:10px 0 12px;border:1px solid #cbd5e1;}
.comp-seg{height:100%;transition:opacity .15s;display:flex;align-items:center;justify-content:center;color:#fff;font-size:11px;font-weight:700;overflow:hidden;white-space:nowrap;}
.comp-legend{display:flex;flex-wrap:wrap;gap:14px;font-size:12px;color:#334155;}
.leg-item{display:flex;align-items:center;gap:6px;}
.leg-dot{width:11px;height:11px;border-radius:3px;display:inline-block;}

/* Interactive Charts */
.chart-wrap{position:relative;border:1px solid var(--border);border-radius:8px;background:#fff;padding:10px 10px 6px;}
.chart-toolbar{display:flex;justify-content:space-between;align-items:center;flex-wrap:wrap;gap:8px;margin-bottom:8px;font-size:12px;}
.chart-toggles label{margin-right:12px;cursor:pointer;user-select:none;display:inline-flex;align-items:center;gap:4px;}
.chart-canvas{width:100%;height:270px;display:block;cursor:crosshair;}
.chart-tip{position:absolute;display:none;pointer-events:none;background:rgba(15,23,42,.95);color:#f8fafc;padding:8px 10px;border-radius:6px;font-size:11.5px;line-height:1.5;z-index:20;box-shadow:0 4px 14px rgba(0,0,0,.25);min-width:170px;}

/* Tables & Inline Data Bars */
.tbl-tools{display:flex;justify-content:space-between;align-items:center;gap:10px;margin-bottom:8px;flex-wrap:wrap;}
.search-box{padding:5px 10px;border:1px solid #cbd5e1;border-radius:6px;font-size:12.5px;width:240px;}
table{width:100%;border-collapse:collapse;font-size:12.5px;}
th,td{border-bottom:1px solid var(--border);padding:8px 10px;text-align:left;vertical-align:middle;}
th{background:#f8fafc;color:#475569;font-weight:700;font-size:12px;position:sticky;top:0;}
tr:hover td{background:#f8fbff;}
.num{text-align:right;font-variant-numeric:tabular-nums;white-space:nowrap;}
.mono{font-family:var(--mono);font-size:11.8px;word-break:break-all;}
.bar-cell{min-width:140px;}
.bar-bg{background:#eef2f7;height:8px;border-radius:4px;overflow:hidden;margin-top:3px;}
.bar-fill{height:100%;border-radius:4px;}
details{border:1px solid var(--border);border-radius:8px;padding:10px 14px;background:#fafbfd;margin-top:10px;}
summary{cursor:pointer;font-weight:600;color:#1e3a8a;font-size:13px;user-select:none;}
.root-tree{margin-top:6px;padding:8px 10px;background:#0f172a;color:#e2e8f0;border-radius:6px;font-family:var(--mono);font-size:11.5px;line-height:1.6;overflow-x:auto;}
.glossary-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(280px,1fr));gap:10px;margin-top:10px;}
.gloss-item{background:#fff;border:1px solid var(--border);border-radius:6px;padding:9px 11px;font-size:12px;}
.gloss-term{font-weight:700;color:#0f172a;margin-bottom:3px;}
@media (max-width:960px){.sidebar{display:none;}.main{padding:14px;}}
</style></head><body>");

            sb.AppendLine("<div class='app'>");

            // ===== Left Sidebar (dotMemory Navigation) =====
            sb.AppendLine("<aside class='sidebar'>");
            sb.AppendLine("<div class='brand'><div class='brand-title'>VDE Memory Profiler</div><div class='brand-sub'>连续压测与内存增长归因报告 v1.2</div></div>");
            sb.AppendLine("<a class='nav-item active' href='#sec-overview'><span class='nav-dot' style='background:#38bdf8'></span>诊断总览与结论</a>");
            sb.AppendLine("<a class='nav-item' href='#sec-timeline'><span class='nav-dot' style='background:#2f6fed'></span>内存与趋势时间线</a>");
            sb.AppendLine("<a class='nav-item' href='#sec-breakdown'><span class='nav-dot' style='background:#10b981'></span>内存构成拆解（快照对比）</a>");
            sb.AppendLine("<a class='nav-item' href='#sec-rootcause'><span class='nav-dot' style='background:#f59e0b'></span>具体泄漏源定位（类 / DLL / 工具）</a>");
            sb.AppendLine("<a class='nav-item' href='#sec-latency'><span class='nav-dot' style='background:#0d9488'></span>耗时与卡顿分析</a>");
            sb.AppendLine("<a class='nav-item' href='#sec-audit'><span class='nav-dot' style='background:#a855f7'></span>结果一致性与工程防篡改</a>");
            sb.AppendLine("<a class='nav-item' href='#sec-glossary'><span class='nav-dot' style='background:#94a3b8'></span>白话名词词典</a>");
            sb.AppendLine($"<div class='nav-footer'><div>标签：{H(raw.Config.RunLabel)}</div><div>退出码：{s.RecommendedExitCode}</div><div style='margin-top:4px;opacity:.75;'>离线自包含报告 · 支持鼠标悬浮查值</div></div>");
            sb.AppendLine("</aside>");

            // ===== Main Content =====
            sb.AppendLine("<main class='main'>");

            // Header
            sb.AppendLine("<div class='topbar'><div>");
            sb.AppendLine($"<h1 class='title-h1'>算法工程压测与内存分析报告 — {H(raw.Config.RunLabel)}</h1>");
            sb.AppendLine($"<div class='meta-line'>测试模式：<code>{H(ModeFriendlyName(s.Mode))}</code> &nbsp;|&nbsp; 目标：<code>{H(raw.Config.TargetKind)}</code> &nbsp;|&nbsp; 报告时间：{H(s.GeneratedUtc)}</div>");
            sb.AppendLine("</div></div>");

            sb.AppendLine($"<div class='banner {overallCls}'><span>{H(overallTitle)}</span><span>退出码：{s.RecommendedExitCode}</span></div>");

            // ===== SECTION 1: Overview & Inspections =====
            sb.AppendLine("<section id='sec-overview' class='section'>");
            sb.AppendLine("<div class='kpi-grid'>");
            sb.AppendLine($"<div class='kpi' style='--kpi-c:#2f6fed'><div class='kpi-lbl'>连续运行轮次 / 有效率 <span class='tip' data-tip='算法完整执行的总次数与有效返回比例。正常的业务判 NG(Reject) 属于有效轮次，不计为故障。'>?</span></div><div class='kpi-val'>{s.TotalRuns:N0} 轮 ({s.CompletionRatePct:F1}%)</div><div class='kpi-sub'>实际运行 {H(FormatDuration(s.ActualDurationSeconds))}</div></div>");
            sb.AppendLine($"<div class='kpi' style='--kpi-c:#7c3aed'><div class='kpi-lbl'>进程独占内存（中位 / 峰值） <span class='tip' data-tip='即 Windows Private Bytes（私有提交内存），是衡量进程是否泄漏的最核心指标。'>?</span></div><div class='kpi-val'>{s.SteadyP50PrivateMiB:F1} / {s.SteadyMaxPrivateMiB:F1} MiB</div><div class='kpi-sub'>物理内存均值 {s.SteadyMeanWorkingSetMiB:F1} MiB</div></div>");
            string slopeColor = s.Verdicts.FirstOrDefault(v => v.Dimension == "内存增长趋势")?.Status == "RED" ? "#dc2626" : (s.Verdicts.FirstOrDefault(v => v.Dimension == "内存增长趋势")?.Status == "YELLOW" ? "#d97706" : "#059669");
            sb.AppendLine($"<div class='kpi' style='--kpi-c:{slopeColor}'><div class='kpi-lbl'>稳态内存增长速度 <span class='tip' data-tip='排除刚启动预热和正常内存回收锯齿波动后，按每小时折算的净增长速度。只有排除随机抖动后仍显著大于 0 且超过工程阈值才会告警。'>?</span></div><div class='kpi-val'>{s.HacSlopeMiBPerHour:+0.00;-0.00;0.00} MiB/时</div><div class='kpi-sub'>每万次折算 {s.GrowthMiBPer10kRuns:+0.00;-0.00;0.00} MiB</div></div>");
            sb.AppendLine($"<div class='kpi' style='--kpi-c:#0d9488'><div class='kpi-lbl'>单轮算法耗时（中位 / P95） <span class='tip' data-tip='纯算法 Run() 耗时。P95 表示 95% 的轮次都快于此值，更能反映偶发卡顿。'>?</span></div><div class='kpi-val'>{s.LatencyP50Ms:F1} / {s.LatencyP95Ms:F1} ms</div><div class='kpi-sub'>吞吐 {s.PureAlgoRunsPerSec:F2} 次/秒 · 慢态 {s.SlowIntervals.Count} 次</div></div>");
            sb.AppendLine($"<div class='kpi' style='--kpi-c:#059669'><div class='kpi-lbl'>内存增长解释度 <span class='tip' data-tip='已查明去向的内存增量占实际净增内存的比例。低于 60% 时系统会主动提示还有未查明来源。'>?</span></div><div class='kpi-val'>{s.AttributionCoveragePct:F0}%</div><div class='kpi-sub'>{(bk != null ? H(bk.PrimarySuspectCategory) : "见拆账明细")}</div></div>");
            sb.AppendLine("</div>");

            // Automatic Diagnostic Inspections (dotMemory Inspections panel style)
            sb.AppendLine("<div class='card'><div class='card-hd'><h2 class='card-title'>自动诊断结论（6 维独立体检）</h2><span class='card-sub'>各维度独立判定，不用单一总分掩盖潜在风险</span></div>");
            sb.AppendLine("<div class='insp-grid'>");
            foreach (var v in s.Verdicts)
            {
                sb.AppendLine($"<div class='insp-card'><div class='insp-head'><span class='insp-name'>{H(DimFriendlyName(v.Dimension))}</span>{Badge(v.Status)}</div><div class='insp-desc'>{H(v.Reason)}</div><div class='insp-ev'>{H(v.Evidence)}</div></div>");
            }
            sb.AppendLine("</div></div></section>");

            // ===== SECTION 2: Interactive Memory Timeline =====
            sb.AppendLine("<section id='sec-timeline' class='section'><div class='card'>");
            sb.AppendLine("<div class='card-hd'><h2 class='card-title'>内存与趋势时间线 <span class='tip' data-tip='把鼠标移到曲线上可精确查看任意时刻的内存、轮次、句柄和 CPU；上方复选框可开关各条曲线。'>?</span></h2><span class='card-sub'>鼠标悬停图表查看精确数值</span></div>");
            sb.AppendLine("<div class='chart-wrap'>");
            sb.AppendLine("<div class='chart-toolbar'><div class='chart-toggles'>" +
                "<label><input type='checkbox' id='tg-priv' checked/> <span style='color:#2f6fed;font-weight:700;'>● 进程独占内存 (主指标)</span></label>" +
                "<label><input type='checkbox' id='tg-ws' checked/> <span style='color:#94a3b8;font-weight:700;'>● 当前物理内存 (工作集)</span></label>" +
                "<label><input type='checkbox' id='tg-trough' checked/> <span style='color:#dc2626;font-weight:700;'>● 窗口回收谷底 (p05)</span></label>" +
                "</div><span style='color:#64748b;'>橙色虚线 = 预热结束（之后进入稳态统计）</span></div>");
            sb.AppendLine("<canvas id='cv-mem' class='chart-canvas'></canvas><div id='tip-mem' class='chart-tip'></div>");
            sb.AppendLine("</div>");

            // Collapsible Statistical Verification Details (keep jargon tucked cleanly!)
            sb.AppendLine("<details><summary>展开专业统计复核口径（给研发/性能专家核验：防自相关置信区间、Theil-Sen、早末平台）</summary>");
            sb.AppendLine("<table style='margin-top:8px;'><tr><th>统计口径</th><th>每小时斜率</th><th>95% 置信区间</th><th>通俗解读</th></tr>");
            sb.AppendLine($"<tr><td><b>主口径：防抖动稳健趋势（Newey-West HAC）</b></td><td class='num'><b>{s.HacSlopeMiBPerHour:+0.00;-0.00;0.00} MiB/h</b></td><td class='mono'>[{s.HacCiLowMiBPerHour:F2}, {s.HacCiHighMiBPerHour:F2}]</td><td>若区间左端 &gt; 0，说明排除回收波动后确实在持续上涨（有效窗 {s.ValidTroughWindows} 个，丢弃末尾残窗 {s.DroppedTailWindows} 个）</td></tr>");
            sb.AppendLine($"<tr><td>防离群复核：中位斜率（Theil-Sen）</td><td class='num'>{s.TheilSenSlopeMiBPerHour:+0.00;-0.00;0.00} MiB/h</td><td class='mono'>[{s.TheilSenCiLowMiBPerHour:F2}, {s.TheilSenCiHighMiBPerHour:F2}]</td><td>即使个别窗口恰好没触发垃圾回收，也不会带偏结论</td></tr>");
            sb.AppendLine($"<tr><td>早末阶段对比（{H(s.PlateauNote)}）</td><td class='num'>{s.EarlyLateDeltaMiB:+0.00;-0.00;0.00} MiB</td><td class='mono'>{s.EarlyLateDeltaPct:+0.00;-0.00;0.00}%</td><td>稳态前期中位 {s.EarlyPlateauMedianMiB:F1} MiB → 末期中位 {s.LatePlateauMedianMiB:F1} MiB（OLS R²={s.OlsR2:F3}）</td></tr>");
            sb.AppendLine("</table></details>");
            sb.AppendLine("</div></section>");

            // ===== SECTION 3: dotMemory-style Memory Composition & Snapshot Comparison =====
            sb.AppendLine("<section id='sec-breakdown' class='section'><div class='card'>");
            sb.AppendLine("<div class='card-hd'><h2 class='card-title'>内存构成拆解与关键快照对比 <span class='tip' data-tip='类似 dotMemory 快照对比：在压测结束瞬间冻结正式数据，随后在同进程内依次执行“强制回收 C# 内存”和“关闭释放工程”，从而把总内存拆成清晰的 5 块。'>?</span></h2><span class='card-sub'>直观区分：C# 托管泄漏 vs .NET 暂留 vs 工程缓存 vs C++ 底层泄漏</span></div>");

            if (bk != null)
            {
                sb.AppendLine($"<div style='background:#f0f7ff;border-left:4px solid #2f6fed;padding:11px 14px;border-radius:6px;margin-bottom:14px;'><b>结论一句话：</b>{H(bk.SummaryChinese)}</div>");

                // dotMemory Iconic Horizontal Stacked Memory Composition Bar
                sb.AppendLine("<div style='font-size:12.5px;font-weight:700;color:#334155;'>压测结束瞬间进程内存构成（总计 " + FormatBytesMiB(compTotal) + "）</div>");
                sb.AppendLine("<div class='comp-bar'>");
                void AddSeg(double val, string color, string label)
                {
                    double pct = Pct(val);
                    if (pct <= 0.3) return;
                    string txt = pct >= 9 ? $"{label} {val:F1}M" : "";
                    sb.AppendLine($"<div class='comp-seg' style='width:{pct.ToString("F2", CultureInfo.InvariantCulture)}%;background:{color};' title='{H(label)}: {val:F2} MiB ({pct:F1}%)'>{H(txt)}</div>");
                }
                AddSeg(compTempGc, "#60a5fa", "可回收临时垃圾");
                AddSeg(compManagedLive, "#f59e0b", "C# 存活对象");
                AddSeg(compClrFree, "#a855f7", ".NET 暂留空闲段");
                AddSeg(compTbNative, "#10b981", "工程运行缓存(释放可回收)");
                AddSeg(compBaseNative, "#ef4444", "C++ 底层及常驻内存");
                sb.AppendLine("</div>");

                sb.AppendLine("<div class='comp-legend'>");
                sb.AppendLine($"<span class='leg-item'><span class='leg-dot' style='background:#60a5fa'></span>可回收临时垃圾 <b>{compTempGc:F1} MiB</b></span>");
                sb.AppendLine($"<span class='leg-item'><span class='leg-dot' style='background:#f59e0b'></span>C# 存活对象 <b>{compManagedLive:F1} MiB</b></span>");
                sb.AppendLine($"<span class='leg-item'><span class='leg-dot' style='background:#a855f7'></span>.NET 暂留空闲段 <b>{compClrFree:F1} MiB</b></span>");
                sb.AppendLine($"<span class='leg-item'><span class='leg-dot' style='background:#10b981'></span>工程运行缓存 <b>{compTbNative:F1} MiB</b></span>");
                sb.AppendLine($"<span class='leg-item'><span class='leg-dot' style='background:#ef4444'></span>C++ 底层常驻/残留 <b>{compBaseNative:F1} MiB</b></span>");
                sb.AppendLine("</div>");

                // Snapshot Comparison Strip
                sb.AppendLine("<h3 style='margin:18px 0 8px;font-size:14px;color:#0f172a;'>生命周期关键快照对比（从启动 → 加载 → 预热 → 结束 → 强制清理 → 释放工程）</h3>");
                sb.AppendLine("<div class='snap-strip'>");
                string FriendlyStage(string st)
                {
                    switch (st)
                    {
                        case "ColdStart": return "① 冷启动基线";
                        case "PostLoad": return "② 加载工程后";
                        case "WarmupEnd": return "③ 预热结束基线";
                        case "Stage0_FormalEnd": return "④ 压测结束瞬间";
                        case "Stage1_PostGc": return "⑤ 强制回收 C# 后";
                        case "Stage2a_PostDispose": return "⑥ 释放工程后";
                        case "Stage2b_PostClearAndGc": return "⑦ 彻底清空引用后";
                        default: return st;
                    }
                }
                LayerCheckpoint prevCp = null;
                for (int i = 0; i < cps.Count; i++)
                {
                    var cp = cps[i];
                    if (cp.Stage == "Stage2a_PostDispose") continue; // keep strip compact (6 cards)
                    if (prevCp != null) sb.AppendLine("<div class='snap-arrow'>→</div>");
                    double mib = cp.PrivateBytes / MiB;
                    string deltaHtml = "<div class='snap-delta flat'>初始基线</div>";
                    if (prevCp != null)
                    {
                        double d = (cp.PrivateBytes - prevCp.PrivateBytes) / MiB;
                        string dCls = d > 1.0 ? "up" : (d < -1.0 ? "down" : "flat");
                        string arrow = d > 1.0 ? "▲" : (d < -1.0 ? "▼" : "•");
                        deltaHtml = $"<div class='snap-delta {dCls}'>{arrow} {FormatBytesMiB(d, signed: true)}</div>";
                    }
                    string hl = (cp.Stage == "Stage0_FormalEnd" || cp.Stage == "Stage2b_PostClearAndGc") ? " highlight" : "";
                    sb.AppendLine($"<div class='snap-box{hl}'><div class='snap-tag'>Snapshot #{i + 1}</div><div class='snap-name'>{H(FriendlyStage(cp.Stage))}</div><div class='snap-num'>{mib:F1} MiB</div>{deltaHtml}<div class='snap-meta'>C#存活 {cp.ManagedLiveBytes / MiB:F1}M · 句柄 {cp.HandleCount}</div></div>");
                    prevCp = cp;
                }
                sb.AppendLine("</div>");

                // Plain-Chinese 6-Bucket Delta Table
                sb.AppendLine("<table><tr><th>增长去向分类（通俗说明）</th><th class='num'>相对预热净变化</th><th>如何判断问题</th></tr>");
                sb.AppendLine($"<tr><td><b>总净增（压测结束 − 预热结束）</b></td><td class='num'><b>{FormatBytesMiB(bk.NetPrivateGrowthSinceWarmupMiB, true)}</b></td><td>预热稳态后实际多出来的独占内存总量</td></tr>");
                sb.AppendLine($"<tr><td>① 尚未回收的 C# 临时垃圾</td><td class='num'>{bk.Bucket1_ReclaimableManagedTempMiB:F2} MiB</td><td>强制触发一次垃圾回收就立刻降下去的部分（属正常延迟回收，非真泄漏）</td></tr>");
                sb.AppendLine($"<tr><td>② C# 存活对象净增</td><td class='num'><b>{FormatBytesMiB(bk.Bucket2_ManagedLiveGrowthMiB, true)}</b></td><td>强制回收后仍释放不掉的 C# 对象 → 若此项大，看下方「C# 托管对象排行」</td></tr>");
                sb.AppendLine($"<tr><td>③ .NET 回收器暂留空闲段（LOH 碎片）</td><td class='num'>{FormatBytesMiB(bk.Bucket3_ClrRetainedOrFragmentedMiB, true)}</td><td>对象已死但 .NET 没立刻把大块内存还给操作系统，常见于频繁申请 >85KB 大数组</td></tr>");
                sb.AppendLine($"<tr><td>④ 工程运行缓存（关闭工程后可释放）</td><td class='num'>{bk.Bucket4_ToolBlockBoundNativeMiB:F2} MiB</td><td>销毁 ToolBlock 后成功退回给系统的 C++ 算法工作区内存</td></tr>");
                sb.AppendLine($"<tr><td>⑤ C++ 底层永久未释放内存（相对冷启动）</td><td class='num'><b>{FormatBytesMiB(bk.Bucket5_ProcessPersistentNativeMiB, true)}</b></td><td>连工程都关掉清空了仍释放不掉的 C++ 内存 → 若此项大，看下方「C++ 内存与 DLL 排行」</td></tr>");
                sb.AppendLine($"<tr><td>⑥ 系统句柄 / 窗口资源 / 显存增量</td><td class='num'>句柄 {bk.Bucket6_HandleDelta:+0;-0;0} · GDI {bk.Bucket6_GdiDelta:+0;-0;0} · 显存 {bk.Bucket6_GpuDedicatedDeltaMiB:+0.0;-0.0;0.0} MiB</td><td>句柄或显存一直涨也会导致程序运行数小时后崩溃</td></tr>");
                sb.AppendLine("</table>");
            }
            else
            {
                sb.AppendLine("<p style='color:var(--muted);'>本次运行未生成后置内存拆账数据（可能中途被强杀或崩溃）。</p>");
            }
            sb.AppendLine("</div></section>");

            // ===== SECTION 4: Root Cause Drill-Down (Managed ClrMD + Native VM/ETW + Handles + Tool Bisect) =====
            sb.AppendLine("<section id='sec-rootcause' class='section'><div class='card'>");
            sb.AppendLine("<div class='card-hd'><h2 class='card-title'>具体泄漏源定位（到底是谁涨的？）</h2><span class='card-sub'>支持按名称搜索过滤，点击对象可查看引用链/调用栈</span></div>");

            // 4.1 Managed Types (ClrMD)
            if (s.ManagedHeapDiff != null)
            {
                sb.AppendLine($"<h3 style='margin:6px 0 8px;font-size:14.5px;'>A. C# 托管对象增长排行（净变化：{FormatBytesMiB(s.ManagedHeapDiff.NetManagedDeltaBytes / MiB, true)}）</h3>");
                if (s.ManagedHeapDiff.TopGrowingTypes.Count > 0)
                {
                    long maxMgd = Math.Max(1, s.ManagedHeapDiff.TopGrowingTypes.Max(x => x.BytesDelta));
                    sb.AppendLine("<div class='tbl-tools'><input class='search-box' placeholder='搜索 C# 类型名...' oninput=\"filterTable('tbl-mgd', this.value)\"/></div>");
                    sb.AppendLine("<table id='tbl-mgd'><tr><th>C# 类型名称</th><th class='num'>新增对象个数</th><th class='bar-cell'>净增内存大小</th><th>是谁抓着不放（GC 引用链）</th></tr>");
                    foreach (var t in s.ManagedHeapDiff.TopGrowingTypes.Take(20))
                    {
                        double pct = Math.Min(100.0, 100.0 * t.BytesDelta / maxMgd);
                        string rootHtml = string.IsNullOrWhiteSpace(t.SampleGcRootPath)
                            ? "<span style='color:#94a3b8;'>—</span>"
                            : $"<details style='margin:0;padding:4px 8px;'><summary>查看引用链</summary><div class='root-tree'>{H(t.SampleGcRootPath).Replace(" -&gt; ", "<br/>↳ ")}</div></details>";
                        sb.AppendLine($"<tr><td class='mono'><b>{H(t.TypeName)}</b></td><td class='num'>+{t.CountDelta:N0}</td><td class='bar-cell'><b>{FormatBytesMiB(t.BytesDelta / MiB, true)}</b><div class='bar-bg'><div class='bar-fill' style='width:{pct:F1}%;background:#f59e0b;'></div></div></td><td>{rootHtml}</td></tr>");
                    }
                    sb.AppendLine("</table>");
                }
                else
                {
                    sb.AppendLine("<p style='color:#059669;'>未检测到持续增长的 C# 托管对象类型。</p>");
                }
            }

            // 4.2 Native Allocation Sources (ETW / VmRegion)
            if (s.NativeAllocTop != null)
            {
                sb.AppendLine($"<h3 style='margin:18px 0 8px;font-size:14.5px;'>B. C++ 底层内存增长来源（当前引擎：{H(s.NativeAllocTop.Engine)} · 解释度 {s.NativeAllocTop.AttributionCoveragePct:F0}%）</h3>");
                if (!string.IsNullOrWhiteSpace(s.NativeAllocTop.UnexplainedNote))
                    sb.AppendLine($"<div style='background:#fffbeb;border:1px solid #fcd34d;color:#92400e;padding:9px 12px;border-radius:6px;margin-bottom:10px;font-size:12.5px;'>💡 {H(s.NativeAllocTop.UnexplainedNote)}</div>");
                if (s.NativeAllocTop.TopSources.Count > 0)
                {
                    long maxNat = Math.Max(1, s.NativeAllocTop.TopSources.Max(x => x.NetBytes));
                    sb.AppendLine("<table id='tbl-nat'><tr><th>内存分配方式</th><th>来源模块（DLL）</th><th class='bar-cell'>净留存大小</th><th class='num'>未释放块数 / 单块</th><th>特征判别 &amp; 调用栈</th></tr>");
                    foreach (var n in s.NativeAllocTop.TopSources.Take(20))
                    {
                        double pct = Math.Min(100.0, 100.0 * n.NetBytes / maxNat);
                        string modText = string.IsNullOrEmpty(n.CompanyName) ? n.ModuleName : $"{n.ModuleName} ({n.CompanyName})";
                        string stackHtml = n.CallStack != null && n.CallStack.Count > 0
                            ? $"<details style='margin:4px 0 0;padding:4px 8px;'><summary>展开 C++ 调用栈 ({n.CallStack.Count} 层)</summary><div class='root-tree'>{H(string.Join("\n", n.CallStack)).Replace("\n", "<br/>")}</div></details>"
                            : $"<div class='mono' style='color:#64748b;margin-top:3px;'>{H(n.TopFrame)}</div>";
                        sb.AppendLine($"<tr><td><span class='pill pill-blue'>{H(n.AllocatorKind)}</span></td><td class='mono'><b>{H(modText)}</b></td><td class='bar-cell'><b>{FormatBytesMiB(n.NetBytes / MiB, true)}</b><div class='bar-bg'><div class='bar-fill' style='width:{pct:F1}%;background:#ef4444;'></div></div></td><td class='num'>{n.OutstandingBlocks:N0} 块<br/><span style='color:#64748b;'>~{n.TypicalBlockSizeBytes / 1024.0:F1} KB/块</span></td><td><b>{H(n.PatternLabel)}</b>{stackHtml}</td></tr>");
                    }
                    sb.AppendLine("</table>");
                }
            }

            // 4.3 VM Regions & Handles Diff
            if (s.VmRegionDiffs.Any(v => Math.Abs(v.DeltaBytes) > 128 * 1024))
            {
                var sigVm = s.VmRegionDiffs.Where(v => Math.Abs(v.DeltaBytes) > 128 * 1024).OrderByDescending(v => Math.Abs(v.DeltaBytes)).Take(12).ToList();
                long maxVm = Math.Max(1, sigVm.Max(v => Math.Abs(v.DeltaBytes)));
                sb.AppendLine("<h3 style='margin:18px 0 8px;font-size:14.5px;'>C. 进程虚拟内存区域变化明细（无需管理员即可采集）</h3>");
                if (s.IsFormalAcceptanceEligible)
                    sb.AppendLine("<p style='font-size:12px;color:var(--muted);margin-top:-4px;'>提示：标准压测模式（模式 A）为保证零扰动，预热基线在未强 GC 时采集，结束快照在强 GC 后采集；大块区域显示负值代表已被 GC 回收的临时内存。如需精准对齐双端强 GC 后的 C++ 区域增长与 DLL 调用栈，请运行 30 分钟模式 B。</p>");
                sb.AppendLine("<table><tr><th>内存区域类别</th><th>单块大小区间 / 文件名</th><th class='num'>基线 → 结束</th><th class='bar-cell'>净变化大小</th><th class='num'>区域数变化</th></tr>");
                foreach (var r in sigVm)
                {
                    double pct = Math.Min(100.0, 100.0 * Math.Abs(r.DeltaBytes) / maxVm);
                    string barColor = r.DeltaBytes >= 0 ? "#2f6fed" : "#10b981";
                    sb.AppendLine($"<tr><td><b>{H(CategoryFriendlyName(r.Category))}</b></td><td class='mono'>{H(r.SubDetail)}</td><td class='num'>{r.BaselineBytes / MiB:F1} → {r.EndBytes / MiB:F1} MiB</td><td class='bar-cell'><b>{FormatBytesMiB(r.DeltaBytes / MiB, true)}</b><div class='bar-bg'><div class='bar-fill' style='width:{pct:F1}%;background:{barColor};'></div></div></td><td class='num'>{r.DeltaRegionCount:+0;-0;0}</td></tr>");
                }
                sb.AppendLine("</table>");
            }

            if (s.HandleTypeDiffs.Any(h => h.DeltaCount > 0))
            {
                sb.AppendLine("<h3 style='margin:18px 0 8px;font-size:14.5px;'>D. 系统句柄增长明细（排查 Event / File / Section 等句柄泄漏）</h3>");
                sb.AppendLine("<table><tr><th>句柄类型</th><th class='num'>预热基线</th><th class='num'>压测结束</th><th class='num'>净增数量</th></tr>");
                foreach (var h in s.HandleTypeDiffs.Where(x => x.DeltaCount > 0).Take(12))
                {
                    sb.AppendLine($"<tr><td class='mono'><b>{H(h.TypeName)}</b></td><td class='num'>{h.BaselineCount:N0}</td><td class='num'>{h.EndCount:N0}</td><td class='num' style='color:#dc2626;font-weight:700;'>+{h.DeltaCount:N0}</td></tr>");
                }
                sb.AppendLine("</table>");
            }

            // 4.4 Mode C Tool-level Localization (Timeline & Bisect)
            if (s.ToolBisect != null || (s.ToolTimelineAttribution != null && s.ToolTimelineAttribution.Tools.Count > 0))
            {
                sb.AppendLine("<h3 style='margin:18px 0 8px;font-size:14.5px;'>E. 视觉工具节点定位（锁定工程中具体哪几个工具）</h3>");
                if (s.ToolBisect != null)
                {
                    string sus = s.ToolBisect.SuspectedTools.Count > 0 ? string.Join("、", s.ToolBisect.SuspectedTools) : "无单一泄漏工具";
                    sb.AppendLine($"<div style='background:#f0fdf4;border:1px solid #86efac;padding:10px 14px;border-radius:6px;margin-bottom:10px;'><b>定位结论：</b>{H(s.ToolBisect.SummaryChinese)}<br/><b>锁定可疑工具：</b><code>{H(sus)}</code> &nbsp;|&nbsp; <b>禁用反证：</b>{(s.ToolBisect.CounterProofVerified ? "<span class='pill pill-green'>已验证（禁用后增长消失）</span>" : "<span class='pill pill-yellow'>未清零 / 需查框架</span>")}</div>");
                    if (s.ToolBisect.Steps.Count > 0)
                    {
                        sb.AppendLine("<details open><summary>查看自动二分排查过程（共 " + s.ToolBisect.Steps.Count + " 步）</summary><table style='margin-top:8px;'><tr><th>步数</th><th>测试分组</th><th class='num'>启用目标工具</th><th class='num'>自动保留上游</th><th>执行有效</th><th class='num'>每轮净增内存</th><th>判别</th></tr>");
                        foreach (var st in s.ToolBisect.Steps)
                        {
                            sb.AppendLine($"<tr><td>#{st.StepIndex}</td><td>{H(st.Label)}</td><td class='num'>{st.EnabledTargetTools.Count}</td><td class='num'>{st.PreservedUpstreamTools.Count}</td><td>{(st.ExecutionValid ? "正常" : "无效:" + H(st.InvalidReason))}</td><td class='num'><b>{st.NetGrowthBytesPerRun / 1024.0:F1} KB/轮</b></td><td>{(st.ExceedsThreshold ? "<span class='pill pill-red'>疑似泄漏</span>" : "<span class='pill pill-green'>正常</span>")}</td></tr>");
                        }
                        sb.AppendLine("</table></details>");
                    }
                }
                if (s.ToolTimelineAttribution != null && s.ToolTimelineAttribution.Tools.Count > 0)
                {
                    var topTools = s.ToolTimelineAttribution.Tools.Take(16).ToList();
                    long maxT = Math.Max(1, topTools.Max(t => t.TotalAttributedBytes));
                    sb.AppendLine("<table style='margin-top:8px;'><tr><th>视觉工具路径</th><th>类型</th><th class='num'>平均耗时</th><th class='bar-cell'>归属内存增量</th><th class='num'>句柄增量</th><th>主因</th></tr>");
                    foreach (var t in topTools)
                    {
                        double pct = Math.Min(100.0, 100.0 * t.TotalAttributedBytes / maxT);
                        sb.AppendLine($"<tr><td class='mono'><b>{H(t.ToolPath)}</b></td><td>{H(t.ToolType)}</td><td class='num'>{t.MeanElapsedMs:F2} ms</td><td class='bar-cell'><b>{FormatBytesMiB(t.TotalAttributedBytes / MiB)}</b><div class='bar-bg'><div class='bar-fill' style='width:{pct:F1}%;background:#0d9488;'></div></div></td><td class='num'>{t.AttributedHandleDelta}</td><td>{H(t.PrimaryCause)}</td></tr>");
                    }
                    sb.AppendLine("</table>");
                }
            }
            sb.AppendLine("</div></section>");

            // ===== SECTION 5: Interactive Latency & Slow-State =====
            sb.AppendLine("<section id='sec-latency' class='section'><div class='card'>");
            sb.AppendLine($"<div class='card-hd'><h2 class='card-title'>算法耗时与阶段卡顿分析</h2><span class='card-sub'>初期中位 {s.EarlyLatencyMedianMs:F1} ms → 末期中位 {s.LateLatencyMedianMs:F1} ms ({s.LatencyDriftPct:+0.0;-0.0;0.0}%) · 纯算法吞吐 {s.PureAlgoRunsPerSec:F2} 次/秒 · 卡顿红线 {s.SlowThresholdUsedMs:F1} ms</span></div>");
            sb.AppendLine("<div class='chart-wrap'><canvas id='cv-lat' class='chart-canvas' style='height:230px;'></canvas><div id='tip-lat' class='chart-tip'></div></div>");
            if (s.SlowIntervals.Count > 0)
            {
                sb.AppendLine("<h3 style='margin:14px 0 8px;font-size:14px;'>检测到的持续降速/卡顿阶段</h3>");
                sb.AppendLine("<table><tr><th>#</th><th>轮次区间</th><th class='num'>持续时长</th><th class='num'>中位 / P95 耗时</th><th class='num'>整机CPU / 本进程CPU</th><th>竞争抢占进程</th><th>可能原因</th></tr>");
                foreach (var si in s.SlowIntervals)
                {
                    sb.AppendLine($"<tr><td>{si.Index}</td><td class='mono'>#{si.StartSeq} ~ #{si.EndSeq} ({si.RunCount}次)</td><td class='num'>{si.DurationSeconds:F1} s</td><td class='num'><b>{si.MedianMs:F1}</b> / {si.P95Ms:F1} ms</td><td class='num'>{si.AvgSysCpuPct:F0}% / {si.AvgProcCpuPct:F0}%</td><td class='mono'>{H(si.TopCompetingProcess)}</td><td>{H(si.LikelyCause)}</td></tr>");
                }
                sb.AppendLine("</table>");
            }
            else
            {
                sb.AppendLine("<p style='color:#059669;margin-top:10px;'>全程耗时稳定，未检测到持续性降速阶段。</p>");
            }
            sb.AppendLine("</div></section>");

            // ===== SECTION 6: Consistency & Project Integrity Audit =====
            sb.AppendLine("<section id='sec-audit' class='section'><div class='card'>");
            sb.AppendLine("<div class='card-hd'><h2 class='card-title'>结果一致性与原工程防篡改审计</h2><span class='card-sub'>证明压测过程既没有跑偏结果，也没有修改原始工程文件</span></div>");
            sb.AppendLine($"<p>监测节点：<b>{s.BaselineNodesCount}</b> 个（状态变化 <b>{s.TotalNodeStatusChanges}</b> 次） &nbsp;|&nbsp; 监测数值输出：<b>{s.BaselineScalarsCount}</b> 项（变化 <b>{s.TotalScalarChanges}</b> 次，超允差 <code>{s.ScalarToleranceUsed}</code> 共 <b>{s.TotalScalarToleranceViolations}</b> 次） &nbsp;|&nbsp; 精度真值：{H(s.GroundTruthAccuracyStatus)}</p>");

            if (s.ChangedScalarStats.Count > 0)
            {
                sb.AppendLine("<details open><summary>发生数值变化的输出项明细（共 " + s.ChangedScalarStats.Count + " 项）</summary><table style='margin-top:8px;'><tr><th>输出项名称</th><th>首轮基线值</th><th class='num'>出现取值种数</th><th class='num'>变化次数</th><th class='num'>最大偏差</th><th class='num'>超允差次数</th></tr>");
                foreach (var cs in s.ChangedScalarStats.Take(20))
                {
                    sb.AppendLine($"<tr><td class='mono'>{H(cs.Key)}</td><td class='mono'>{H(cs.BaselineValue)}</td><td class='num'>{cs.DistinctValues}</td><td class='num'>{cs.ChangeCount}</td><td class='num'>{cs.MaxAbsDiff:G6}</td><td class='num'><b>{cs.ExceedToleranceCount}</b></td></tr>");
                }
                sb.AppendLine("</table></details>");
            }

            if (raw.Hashes != null)
            {
                sb.AppendLine("<h3 style='margin:16px 0 8px;font-size:14px;'>原工程只读保护校验（SHA-256 指纹）</h3>");
                sb.AppendLine($"<table><tr><th style='width:160px;'>原工程路径</th><td class='mono'>{H(raw.Hashes.MasterPath)}</td></tr><tr><th>运行前指纹</th><td class='mono'>{H(raw.Hashes.MasterSha256Before)}</td></tr><tr><th>运行后指纹</th><td class='mono'>{H(raw.Hashes.MasterSha256After)}</td></tr><tr><th>防篡改结果</th><td>{(raw.Hashes.MasterUnchanged ? "<span class='pill pill-green'>完美一致（原工程零修改）</span>" : "<span class='pill pill-red'>警告：原工程发生变动！</span>")} &nbsp; 副本状态：{H(raw.Hashes.WorkingCopyCleanedUp)}</td></tr></table>");
            }

            if (raw.Environment != null)
            {
                sb.AppendLine("<details><summary>展开测试机环境与运行时配置清单</summary>");
                sb.AppendLine($"<p class='mono' style='margin-top:8px;'>主机：{H(raw.Environment.MachineName)} | 系统：{H(raw.Environment.OsVersion)} (x64={raw.Environment.Is64BitProcess}) | CPU：{raw.Environment.LogicalProcessors} 逻辑核 | 内存：{raw.Environment.TotalPhysicalMemoryGiB:F1} GiB | 电源计划：{H(raw.Environment.PowerPlan)} | .NET：{H(raw.Environment.ClrVersion)} (ServerGC={raw.Environment.GcIsServerGc}) | VDE：{H(raw.Environment.VdeToolBlockDllVersion)} | 管理员：{raw.Environment.IsAdministrator}</p>");
                if (s.UncheckedNonScalarOutputs.Count > 0)
                    sb.AppendLine($"<p style='font-size:12px;color:var(--muted);'>未逐像素校验的图像/非标量输出（{s.UncheckedNonScalarOutputs.Count} 项）：<span class='mono'>{H(string.Join(", ", s.UncheckedNonScalarOutputs.Take(12)))}</span></p>");
                sb.AppendLine("</details>");
            }
            sb.AppendLine("</div></section>");

            // ===== SECTION 7: Plain-Chinese Glossary =====
            sb.AppendLine("<section id='sec-glossary' class='section'><div class='card'>");
            sb.AppendLine("<div class='card-hd'><h2 class='card-title'>白话名词词典（看不懂专业术语点这里）</h2><span class='card-sub'>用大白话解释本报告里的所有内存与性能术语</span></div>");
            sb.AppendLine("<div class='glossary-grid'>");
            void AddGloss(string term, string plain) =>
                sb.AppendLine($"<div class='gloss-item'><div class='gloss-term'>{H(term)}</div><div style='color:#475569;'>{H(plain)}</div></div>");
            AddGloss("进程独占内存（Private Bytes）", "这个软件自己向 Windows 申请、别人不能共享的专属内存。判断有没有内存泄漏，最核心就看这条线是不是一直往上爬。");
            AddGloss("当前物理内存（Working Set）", "当前正放在物理内存条里的部分。有时系统会把暂时不用的内存换到硬盘，所以它上下波动大，只作辅助参考。");
            AddGloss("滚动谷底（p05）与增长斜率", "软件运行中内存像锯齿一样“涨了又自动回收”。我们每隔 5 分钟只取每次回收后的最低谷底连成线，这样才能避开锯齿干扰，看清是不是真的在慢慢变高。");
            AddGloss("95% 置信区间（HAC 稳健）", "统计上的“把握范围”。如果区间下限都大于 0（比如 [+8, +14]），说明有 95% 以上把握真的在泄漏；如果横跨 0（比如 [-10, +20]），说明目前只是正常随机波动。");
            AddGloss("C# 托管对象 / GC Root 引用链", "用 C# 代码 new 出来的对象。如果某条“引用链”一直抓着它不松手（比如全局静态列表一直往里加），.NET 垃圾回收器（GC）就永远回收不掉。");
            AddGloss("C++ 原生内存（Heap / VirtualAlloc）", "视觉算法底层 C++ DLL 申请的内存。其中常规小对象走 Heap，大张图像缓冲或自定义算法池常走 VirtualAlloc。如果代码漏写释放，哪怕强制 GC 也清不掉。");
            AddGloss("ToolBlock 工程缓存 vs 进程永久残留", "压测完后我们会先关闭释放工程：随工程关闭一起降下去的是“工程工作缓存”；连工程都关了还降不下去的，是“进程级永久泄漏”。");
            AddGloss("系统句柄（Handle / GDI / USER）", "程序打开的文件、事件锁、窗口画笔等系统资源编号。即使内存不涨，句柄一直涨（比如几万个）也会导致软件崩溃。");
            sb.AppendLine("</div></div></section>");

            sb.AppendLine("</main></div>");

            // ===== Interactive Canvas Charts + Search + Sidebar Highlight JS =====
            sb.AppendLine($"<script>const REPORT_DATA = {dataJson};</script>");
            sb.AppendLine(@"<script>
function filterTable(tblId, q){
  q = (q||'').toLowerCase();
  const rows = document.querySelectorAll('#'+tblId+' tr');
  for(let i=1;i<rows.length;i++){
    rows[i].style.display = rows[i].innerText.toLowerCase().includes(q) ? '' : 'none';
  }
}

function setupCanvas(cv){
  const dpr = window.devicePixelRatio || 1;
  const rect = cv.getBoundingClientRect();
  cv.width = Math.max(300, Math.floor(rect.width * dpr));
  cv.height = Math.max(160, Math.floor(rect.height * dpr));
  const ctx = cv.getContext('2d');
  ctx.scale(dpr, dpr);
  return {ctx, w: rect.width, h: rect.height};
}

let memState = {hoverIdx:-1};
function drawMemChart(){
  const cv = document.getElementById('cv-mem');
  if(!cv) return;
  const {ctx, w, h} = setupCanvas(cv);
  const pts = REPORT_DATA.mem || [];
  const trs = (REPORT_DATA.troughs || []).filter(t => !t.drop);
  ctx.clearRect(0,0,w,h);
  if(pts.length < 2){
    ctx.fillStyle='#64748b'; ctx.font='13px sans-serif'; ctx.fillText('暂无足够采样点绘制时间线', 20, 40); return;
  }
  const showPriv = document.getElementById('tg-priv').checked;
  const showWs = document.getElementById('tg-ws').checked;
  const showTr = document.getElementById('tg-trough').checked;

  const padL=62, padR=20, padT=16, padB=32;
  const minX = pts[0].t, maxX = Math.max(minX+1, pts[pts.length-1].t);
  let vals = [];
  pts.forEach(p=>{ if(showPriv) vals.push(p.priv); if(showWs) vals.push(p.ws); });
  if(vals.length===0) vals = pts.map(p=>p.priv);
  let minY = Math.min(...vals), maxY = Math.max(...vals);
  const spanY = Math.max(2, maxY - minY);
  minY = Math.max(0, minY - spanY*0.1); maxY += spanY*0.1;

  const mx = x => padL + (x - minX)/(maxX - minX)*(w - padL - padR);
  const my = y => h - padB - (y - minY)/(maxY - minY)*(h - padT - padB);

  // Grid & Y labels
  ctx.strokeStyle='#e2e8f0'; ctx.lineWidth=1; ctx.fillStyle='#64748b'; ctx.font='11px Consolas,monospace';
  for(let g=0;g<=4;g++){
    const v = minY + (maxY-minY)*g/4;
    const y = my(v);
    ctx.beginPath(); ctx.moveTo(padL,y); ctx.lineTo(w-padR,y); ctx.stroke();
    ctx.textAlign='right'; ctx.fillText(v.toFixed(1)+' M', padL-6, y+4);
  }
  // X labels
  ctx.textAlign='center';
  for(let g=0;g<=5;g++){
    const t = minX + (maxX-minX)*g/5;
    const lbl = maxX >= 3600 ? (t/3600).toFixed(2)+'h' : (maxX >= 120 ? (t/60).toFixed(1)+'m' : t.toFixed(0)+'s');
    ctx.fillText(lbl, mx(t), h-10);
  }
  // Warmup shaded region
  if(REPORT_DATA.warmupS > minX && REPORT_DATA.warmupS < maxX){
    const wx = mx(REPORT_DATA.warmupS);
    ctx.fillStyle='rgba(251,191,36,0.09)';
    ctx.fillRect(padL, padT, wx-padL, h-padT-padB);
    ctx.save(); ctx.setLineDash([5,4]); ctx.strokeStyle='#d97706'; ctx.lineWidth=1.5;
    ctx.beginPath(); ctx.moveTo(wx,padT); ctx.lineTo(wx,h-padB); ctx.stroke(); ctx.restore();
    ctx.fillStyle='#b45309'; ctx.textAlign='left'; ctx.fillText('预热结束', wx+5, padT+12);
  }
  // WorkingSet line
  if(showWs){
    ctx.strokeStyle='#94a3b8'; ctx.lineWidth=1.5; ctx.beginPath();
    pts.forEach((p,i)=>{ const x=mx(p.t), y=my(p.ws); i?ctx.lineTo(x,y):ctx.moveTo(x,y); });
    ctx.stroke();
  }
  // PrivateBytes area + line
  if(showPriv){
    ctx.fillStyle='rgba(47,111,237,0.08)'; ctx.beginPath();
    pts.forEach((p,i)=>{ const x=mx(p.t), y=my(p.priv); i?ctx.lineTo(x,y):ctx.moveTo(x,y); });
    ctx.lineTo(mx(pts[pts.length-1].t), h-padB); ctx.lineTo(mx(pts[0].t), h-padB); ctx.closePath(); ctx.fill();
    ctx.strokeStyle='#2f6fed'; ctx.lineWidth=2.2; ctx.beginPath();
    pts.forEach((p,i)=>{ const x=mx(p.t), y=my(p.priv); i?ctx.lineTo(x,y):ctx.moveTo(x,y); });
    ctx.stroke();
  }
  // Trough points & line
  if(showTr && trs.length >= 2){
    ctx.save(); ctx.setLineDash([6,3]); ctx.strokeStyle='#dc2626'; ctx.lineWidth=1.8; ctx.beginPath();
    trs.forEach((t,i)=>{ const cx=(t.s+t.e)/2; const x=mx(cx), y=my(t.p05); i?ctx.lineTo(x,y):ctx.moveTo(x,y); });
    ctx.stroke(); ctx.restore();
    trs.forEach(t=>{
      const x=mx((t.s+t.e)/2), y=my(t.p05);
      ctx.fillStyle = t.outlier ? '#f59e0b' : '#dc2626';
      ctx.beginPath(); ctx.arc(x,y,3.5,0,Math.PI*2); ctx.fill();
    });
  }
  // Hover crosshair
  if(memState.hoverIdx >= 0 && memState.hoverIdx < pts.length){
    const p = pts[memState.hoverIdx];
    const hx = mx(p.t);
    ctx.strokeStyle='rgba(15,23,42,0.45)'; ctx.lineWidth=1;
    ctx.beginPath(); ctx.moveTo(hx,padT); ctx.lineTo(hx,h-padB); ctx.stroke();
    if(showPriv){ ctx.fillStyle='#2f6fed'; ctx.beginPath(); ctx.arc(hx, my(p.priv), 4.5, 0, Math.PI*2); ctx.fill(); }
  }
  cv._bounds = {padL, padR, minX, maxX, w};
}

function drawLatChart(){
  const cv = document.getElementById('cv-lat');
  if(!cv) return;
  const {ctx, w, h} = setupCanvas(cv);
  const pts = REPORT_DATA.lat || [];
  ctx.clearRect(0,0,w,h);
  if(pts.length < 2){
    ctx.fillStyle='#64748b'; ctx.font='13px sans-serif'; ctx.fillText('暂无足够轮次绘制耗时图', 20, 40); return;
  }
  const padL=62, padR=20, padT=16, padB=32;
  const minX = pts[0].seq, maxX = Math.max(minX+1, pts[pts.length-1].seq);
  const maxY = Math.max(REPORT_DATA.slowThreshMs*1.15, Math.max(...pts.map(p=>p.ms))*1.08, 1);
  const mx = x => padL + (x - minX)/(maxX - minX)*(w - padL - padR);
  const my = y => h - padB - (y/maxY)*(h - padT - padB);

  // Slow zones
  (REPORT_DATA.slowZones || []).forEach(z=>{
    ctx.fillStyle='rgba(239,68,68,0.16)';
    ctx.fillRect(mx(z.s), padT, Math.max(3, mx(z.e)-mx(z.s)), h-padT-padB);
  });
  ctx.strokeStyle='#e2e8f0'; ctx.lineWidth=1; ctx.fillStyle='#64748b'; ctx.font='11px Consolas,monospace';
  for(let g=0;g<=4;g++){
    const v = maxY*g/4, y = my(v);
    ctx.beginPath(); ctx.moveTo(padL,y); ctx.lineTo(w-padR,y); ctx.stroke();
    ctx.textAlign='right'; ctx.fillText(v.toFixed(0)+'ms', padL-6, y+4);
  }
  ctx.textAlign='center';
  for(let g=0;g<=5;g++){
    const sq = Math.round(minX + (maxX-minX)*g/5);
    ctx.fillText('#'+sq, mx(sq), h-10);
  }
  // Threshold line
  const ty = my(REPORT_DATA.slowThreshMs);
  ctx.save(); ctx.setLineDash([5,4]); ctx.strokeStyle='#dc2626'; ctx.lineWidth=1.5;
  ctx.beginPath(); ctx.moveTo(padL,ty); ctx.lineTo(w-padR,ty); ctx.stroke(); ctx.restore();
  // Latency line
  ctx.strokeStyle='#0d9488'; ctx.lineWidth=1.6; ctx.beginPath();
  pts.forEach((p,i)=>{ const x=mx(p.seq), y=my(p.ms); i?ctx.lineTo(x,y):ctx.moveTo(x,y); });
  ctx.stroke();
  cv._bounds = {padL, padR, minX, maxX, w};
}

function bindHover(){
  const cvM = document.getElementById('cv-mem'), tipM = document.getElementById('tip-mem');
  if(cvM){
    cvM.addEventListener('mousemove', ev=>{
      const b = cvM._bounds, pts = REPORT_DATA.mem || [];
      if(!b || pts.length<2) return;
      const rect = cvM.getBoundingClientRect();
      const rx = ev.clientX - rect.left;
      const ratio = Math.max(0, Math.min(1, (rx - b.padL)/(b.w - b.padL - b.padR)));
      const t = b.minX + ratio*(b.maxX - b.minX);
      let best=0, bestD=1e18;
      for(let i=0;i<pts.length;i++){ const d=Math.abs(pts[i].t-t); if(d<bestD){bestD=d;best=i;} }
      memState.hoverIdx = best;
      drawMemChart();
      const p = pts[best];
      tipM.innerHTML = `<b>时间：${p.t}s（第 ${p.it} 轮）</b><br/>独占内存：<b>${p.priv} MiB</b><br/>物理内存：${p.ws} MiB<br/>句柄数：${p.hnd}<br/>整机/进程CPU：${p.cpu}% / ${p.pcpu}%<br/>阶段：${p.st}`;
      tipM.style.display='block';
      tipM.style.left = Math.min(rect.width - 190, Math.max(10, rx + 12)) + 'px';
      tipM.style.top = '42px';
    });
    cvM.addEventListener('mouseleave', ()=>{ memState.hoverIdx=-1; tipM.style.display='none'; drawMemChart(); });
    ['tg-priv','tg-ws','tg-trough'].forEach(id=>{ const el=document.getElementById(id); if(el) el.addEventListener('change', drawMemChart); });
  }
  const cvL = document.getElementById('cv-lat'), tipL = document.getElementById('tip-lat');
  if(cvL){
    cvL.addEventListener('mousemove', ev=>{
      const b = cvL._bounds, pts = REPORT_DATA.lat || [];
      if(!b || pts.length<2) return;
      const rect = cvL.getBoundingClientRect();
      const rx = ev.clientX - rect.left;
      const ratio = Math.max(0, Math.min(1, (rx - b.padL)/(b.w - b.padL - b.padR)));
      const sq = b.minX + ratio*(b.maxX - b.minX);
      let best=0, bestD=1e18;
      for(let i=0;i<pts.length;i++){ const d=Math.abs(pts[i].seq-sq); if(d<bestD){bestD=d;best=i;} }
      const p = pts[best];
      tipL.innerHTML = `<b>第 ${p.seq} 轮</b><br/>算法耗时：<b>${p.ms} ms</b><br/>结果状态：${p.outc}`;
      tipL.style.display='block';
      tipL.style.left = Math.min(rect.width - 170, Math.max(10, rx + 12)) + 'px';
      tipL.style.top = '18px';
    });
    cvL.addEventListener('mouseleave', ()=>{ tipL.style.display='none'; });
  }
}

document.querySelectorAll('.nav-item').forEach(a=>{
  a.addEventListener('click', ()=>{
    document.querySelectorAll('.nav-item').forEach(x=>x.classList.remove('active'));
    a.classList.add('active');
  });
});

window.addEventListener('resize', ()=>{ drawMemChart(); drawLatChart(); });
window.addEventListener('DOMContentLoaded', ()=>{ drawMemChart(); drawLatChart(); bindHover(); });
</script></body></html>");

            return sb.ToString();
        }

        private static string BuildMarkdownReport(AnalysisSummary s, List<WindowTroughRecord> troughs, LoadedRunData raw)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# VDE 算法工程压测与内存分析报告（{raw.Config.RunLabel}）");
            sb.AppendLine($"- 模式：`{ModeFriendlyName(s.Mode)}` | 目标：`{raw.Config.TargetKind}` | 建议退出码：`{s.RecommendedExitCode}` | 生成时间：`{s.GeneratedUtc}`");
            sb.AppendLine();
            sb.AppendLine("## 1. 六维体检结论");
            sb.AppendLine("| 维度 | 状态 | 说明 | 证据 |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var v in s.Verdicts)
                sb.AppendLine($"| {DimFriendlyName(v.Dimension)} | **{v.Status}** | {v.Reason} | `{v.Evidence}` |");
            sb.AppendLine();
            sb.AppendLine("## 2. 内存增长归因结论");
            sb.AppendLine(string.IsNullOrWhiteSpace(s.AttributionSummaryChinese) ? "无显著内存增长。" : s.AttributionSummaryChinese);
            sb.AppendLine();
            sb.AppendLine("## 3. 关键统计指标");
            sb.AppendLine($"- 总轮次：{s.TotalRuns}（有效 {s.ValidRuns}，Accept={s.AcceptRuns}，Reject={s.RejectRuns}，异常={s.ExceptionRuns}）");
            sb.AppendLine($"- 进程独占内存（稳态）：中位={s.SteadyP50PrivateMiB:F2} MiB，P95={s.SteadyP95PrivateMiB:F2} MiB，峰值={s.SteadyMaxPrivateMiB:F2} MiB");
            sb.AppendLine($"- 内存增长趋势（防抖动稳健估算）：{s.HacSlopeMiBPerHour:+0.00;-0.00;0.00} MiB/h，95% CI [{s.HacCiLowMiBPerHour:F2}, {s.HacCiHighMiBPerHour:F2}]；Theil-Sen={s.TheilSenSlopeMiBPerHour:+0.00;-0.00;0.00} MiB/h");
            sb.AppendLine($"- 单轮耗时：中位={s.LatencyP50Ms:F2} ms，P95={s.LatencyP95Ms:F2} ms，最大={s.LatencyMaxMs:F2} ms；持续慢态：{s.SlowIntervals.Count} 次");
            sb.AppendLine($"- 结果一致性：节点状态变化 {s.TotalNodeStatusChanges} 次，数值超允差 {s.TotalScalarToleranceViolations} 次（允差={s.ScalarToleranceUsed}）");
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
            double minY = valid.Min(t => t.PrivateP05MiB), maxY = valid.Max(t => t.PrivateP05MiB);
            double spanY = Math.Max(0.5, maxY - minY); minY = Math.Max(0, minY - spanY * 0.15); maxY += spanY * 0.15;
            double MapX(double x) => padL + (x - minX) / (maxX - minX) * (W - padL - padR);
            double MapY(double y) => Hh - padB - (y - minY) / (maxY - minY) * (Hh - padT - padB);
            var sb = new StringBuilder();
            sb.Append($"<svg width='{W}' height='{Hh}' viewBox='0 0 {W} {Hh}' xmlns='http://www.w3.org/2000/svg'><rect x='{padL}' y='{padT}' width='{W - padL - padR}' height='{Hh - padT - padB}' fill='#fafafa' stroke='#d1d5db'/>");
            foreach (var t in valid) sb.Append($"<circle cx='{MapX(t.CenterHours):F1}' cy='{MapY(t.PrivateP05MiB):F1}' r='4' fill='#2f6fed'/>");
            sb.Append("</svg>");
            return sb.ToString();
        }
    }
}
