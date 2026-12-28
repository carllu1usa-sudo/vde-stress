using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VdeStress.Analyzer;
using VdeStress.Common;
using Xunit;

namespace VdeStress.Tests
{
    public class ToolTimingAndScheduleTests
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

        [Theory]
        [InlineData("", true, false)]
        [InlineData("23:30", true, true)]
        [InlineData("08:15", true, true)]
        [InlineData("2026-12-30 02:00", true, true)]
        [InlineData("not-a-time", false, false)]
        public void Schedule_start_time_parser_resolves_hhmm_and_full_datetime(string raw, bool ok, bool hasTarget)
        {
            var now = new DateTime(2026, 12, 29, 20, 0, 0);
            bool parsed = ScheduleTimeHelper.TryResolveStartTime(raw, now, out DateTime? target, out string err);
            Assert.Equal(ok, parsed);
            Assert.Equal(hasTarget, target.HasValue);
            if (!ok) Assert.NotEmpty(err);
            if (raw == "23:30") Assert.Equal(new DateTime(2026, 12, 29, 23, 30, 0), target.Value);
            if (raw == "08:15") Assert.Equal(new DateTime(2026, 12, 30, 8, 15, 0), target.Value); // rolled to tomorrow
            if (raw == "2026-12-30 02:00") Assert.Equal(new DateTime(2026, 12, 30, 2, 0, 0), target.Value);
        }

        [Fact]
        public void Schedule_report_generator_outputs_summary_html_and_markdown()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vdes_sched_rep_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var st = new ScheduleRunStatus
                {
                    PlanName = "夜间多工程计划",
                    SessionDir = dir,
                    State = "Completed",
                    TotalEnabled = 2,
                    CompletedCount = 2,
                    PassedCount = 1,
                    WarnCount = 1,
                    Results = new List<ScheduleTaskOutcome>
                    {
                        new ScheduleTaskOutcome { Index = 1, Label = "3D_Blender_Demo", ProjectPath = @"D:\a.tolb", Mode = "run", Status = "Completed", OverallStatus = VerdictStatus.Green, OverallHeadline = "全部通过", ActualDurationSeconds = 1800, TotalRuns = 11000, LatencyP50Ms = 161.2, SteadyP50PrivateMiB = 512 },
                        new ScheduleTaskOutcome { Index = 2, Label = "Ins2D_AllTools", ProjectPath = @"D:\b.tolb", Mode = "diagnose", Status = "Completed", OverallStatus = VerdictStatus.Yellow, OverallHeadline = "内存在持续增长", ActualDurationSeconds = 1200, TotalRuns = 1250, LatencyP50Ms = 953.0, SteadyP50PrivateMiB = 2918, TrendEvaluated = true, HacSlopeMiBPerHour = 11.4 }
                    }
                };
                string htmlPath = ScheduleReportGenerator.GenerateAll(dir, st);
                Assert.True(File.Exists(htmlPath));
                string html = File.ReadAllText(htmlPath);
                Assert.Contains("夜间多工程计划", html);
                Assert.Contains("3D_Blender_Demo", html);
                Assert.Contains("Ins2D_AllTools", html);
                Assert.Contains("11.40 MiB/时", html);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
