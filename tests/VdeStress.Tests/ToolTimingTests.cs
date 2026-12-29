using System;
using System.IO;
using System.Linq;
using VdeStress.Analyzer;
using VdeStress.Common;
using Xunit;

namespace VdeStress.Tests
{
    public class ToolTimingTests
    {
        [Fact]
        public void Tool_timing_accumulator_computes_exact_mean_percentiles_and_csv_roundtrip()
        {
            var acc = new ToolTimingAccumulator(reservoirSize: 256);
            for (int i = 1; i <= 100; i++)
            {
                acc.Record("Root/BlenderTool", "Ins3DBlenderTool", isBlock: false, totalMs: i, processingMs: i * 0.9);
                acc.Record("Root/FilterTool", "InsIPOneImageTool", isBlock: false, totalMs: 10.0, processingMs: 9.5);
                acc.Record("Root", "InsToolBlock", isBlock: true, totalMs: i + 10.0, processingMs: (i + 10.0) * 0.95);
            }

            var stats = acc.BuildStats(meanRootRunMs: 60.5);
            Assert.Equal(3, stats.Count);
            var blender = stats.Single(s => s.ToolPath == "Root/BlenderTool");
            Assert.Equal(100, blender.Invocations);
            Assert.Equal(50.5, blender.MeanTotalMs, 2);
            Assert.Equal(50.5, blender.P50TotalMs, 2);
            Assert.Equal(95.05, blender.P95TotalMs, 1);
            Assert.Equal(1.0, blender.MinTotalMs, 3);
            Assert.Equal(100.0, blender.MaxTotalMs, 3);
            Assert.False(blender.IsBlock);
            Assert.InRange(blender.ShareOfRunPct, 80.0, 86.0);

            string tmp = Path.Combine(Path.GetTempPath(), "vdes_tt_" + Guid.NewGuid().ToString("N") + ".csv");
            try
            {
                ToolTimingAccumulator.WriteCsv(tmp, stats);
                var reloaded = ToolTimingAccumulator.ReadCsv(tmp);
                Assert.Equal(3, reloaded.Count);
                Assert.Equal("Root", reloaded[0].ToolPath);
                Assert.True(reloaded[0].IsBlock);
                Assert.Equal(50.5, reloaded[1].MeanTotalMs, 2);
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        [Fact]
        public void Analyzer_and_html_report_include_per_tool_timings_sorted_slowest_first()
        {
            using var run = new SyntheticRun { Hours = 0.05 };
            run.Write();
            var acc = new ToolTimingAccumulator();
            for (int i = 0; i < 40; i++)
            {
                acc.Record("Root/FastTool", "InsEdgeTool", false, 5.0, 4.8);
                acc.Record("Root/SlowBlender", "Ins3DBlenderTool", false, 120.0, 118.0);
                acc.Record("Root", "InsToolBlock", true, 125.0, 122.8);
            }
            acc.WriteCsv(Path.Combine(run.Dir, "formal", "tool-timings.csv"), 125.0);

            var (s, troughs, raw) = OfflineAnalyzer.AnalyzeRunDirectory(run.Dir);
            ReportGenerator.GenerateAll(run.Dir, s, troughs, raw);
            string html = File.ReadAllText(Path.Combine(run.Dir, "analysis", "report.html"));
            string md = File.ReadAllText(Path.Combine(run.Dir, "analysis", "report.md"));

            Assert.Equal(3, s.ToolTimings.Count);
            var leaves = s.ToolTimings.Where(t => !t.IsBlock).ToList();
            Assert.Equal("Root/SlowBlender", leaves[0].ToolPath);
            Assert.Contains("各工具运行时间", html);
            Assert.Contains("Root/SlowBlender", html);
            Assert.Contains("ToolBlock 汇总耗时", html);
            Assert.Contains("各工具耗时排行", md);
        }
    }
}
