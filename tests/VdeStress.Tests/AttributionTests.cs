using System.Collections.Generic;
using VdeStress.Common;
using Xunit;
using static VdeStress.Tests.SyntheticRun;

namespace VdeStress.Tests
{
    public class AttributionTests
    {
        private static AttributionLayersReport Layers(double netGrowth, double managedGrowth, bool gcAtWarmup = true) => new AttributionLayersReport
        {
            Checkpoints = new List<LayerCheckpoint>
            {
                Cp("ColdStart", 80, 5, 20), Cp("PostLoad", 2300, 300, 350), Cp("WarmupEnd", 2700, 300, 350, gcAtWarmup),
                Cp("Stage0_FormalEnd", 2720 + netGrowth, 320 + managedGrowth, 400), Cp("Stage1_PostGc", 2700 + netGrowth, 300 + managedGrowth, 350 + managedGrowth, true),
                Cp("Stage2b_PostClearAndGc", 400, 20, 60, true)
            }
        };

        [Fact]
        public void Killed_run_without_layers_reports_no_coverage()
        {
            using var run = new SyntheticRun { FinalState = "WatchdogKilled", LeakMiBPerHour = 11.39 };
            var (s, html) = run.Analyze();
            Assert.Null(s.AttributionCoveragePct);
            Assert.Equal(VerdictStatus.NotEvaluated, s.Attribution());
            Assert.Equal(ExitCodes.WatchdogKilled, s.RecommendedExitCode);
            Assert.Contains("没有拆账数据", html);
            Assert.Empty(s.NextSteps); // a hang or crash has to be fixed first; a longer run answers nothing
        }

        [Fact]
        public void No_growth_means_nothing_to_attribute_not_full_coverage()
        {
            using var run = new SyntheticRun { Layers = Layers(0.2, 0) };
            var s = run.Analyze().S;
            Assert.Null(s.AttributionCoveragePct);
            Assert.Equal(VerdictStatus.NotEvaluated, s.Attribution());
            Assert.Equal(ExitCodes.Pass, s.RecommendedExitCode);
        }

        [Fact]
        public void Memory_regions_alone_do_not_count_as_located()
        {
            using var run = new SyntheticRun
            {
                LeakMiBPerHour = 11.39, Layers = Layers(50, 0),
                VmDiffCsv = "category,sub_detail,baseline_bytes,end_bytes,delta_bytes,baseline_regions,end_regions,delta_regions\nVirtualAllocPrivate,>=16MB,0,52428800,52428800,1,4,3\n"
            };
            var s = run.Analyze().S;
            Assert.Equal(0, s.AttributionCoveragePct);
            Assert.Equal(AttributionEvidence.CategoryOnly, s.AttributionEvidenceLevel);
            Assert.Equal(VerdictStatus.Inconclusive, s.Attribution());
            Assert.Contains(s.NextSteps, n => n.Mode == "diagnose");
        }

        [Fact]
        public void Growth_traced_to_types_is_located()
        {
            using var run = new SyntheticRun { Hours = 0.5, LeakMiBPerHour = 100, Layers = Layers(50, 45), Managed = Heap(45) };
            run.Config.Mode = "diagnose";
            var s = run.Analyze().S;
            Assert.Equal(90, s.AttributionCoveragePct.Value, 0);
            Assert.Equal(AttributionEvidence.Located, s.AttributionEvidenceLevel);
            Assert.Equal(ExitCodes.DiagCompleted, s.RecommendedExitCode);
        }

        [Fact]
        public void Sum_far_above_the_real_growth_is_a_conflict_not_a_capped_100()
        {
            using var run = new SyntheticRun { Hours = 0.5, LeakMiBPerHour = 100, Layers = Layers(20, 60), Managed = Heap(60) };
            run.Config.Mode = "diagnose";
            var s = run.Analyze().S;
            Assert.True(s.AttributionCoveragePct > 250);
            Assert.Equal(AttributionEvidence.Conflict, s.AttributionEvidenceLevel);
            Assert.Equal(ExitCodes.DiagPartial, s.RecommendedExitCode);
        }

        [Fact]
        public void Caches_filled_during_warmup_are_not_called_a_managed_leak()
        {
            // Truth: no managed leak. 60 MiB of managed cache is built during warm-up, 27 MiB net growth is native.
            var layers = new AttributionLayersReport
            {
                Checkpoints = new List<LayerCheckpoint>
                {
                    Cp("ColdStart", 80, 5, 20), Cp("PostLoad", 2300, 300, 350), Cp("WarmupEnd", 2760, 480, 500),
                    Cp("Stage0_FormalEnd", 2860, 470, 540), Cp("Stage1_PostGc", 2735, 360, 420, true), Cp("Stage2b_PostClearAndGc", 400, 20, 60, true)
                }
            };
            using var run = new SyntheticRun { LeakMiBPerHour = 11.39, Layers = layers };
            var s = run.Analyze().S;
            Assert.DoesNotContain("Managed Leak", s.AttributionLayers.Breakdown.PrimarySuspectCategory);
            Assert.Contains("口径冲突", s.AttributionLayers.Breakdown.PrimarySuspectCategory);
        }

        [Fact]
        public void Process_tree_child_overhead_does_not_erase_native_growth()
        {
            // Sampler's process-tree PrivateBytes (e.g. Host + conhost.exe) sits ~10 MiB above Host's own WarmupEnd.
            // A 14.5 MiB native heap leak (with 2.4 MiB CLR retained) must still classify as native growth, not LOH only.
            var layers = new AttributionLayersReport
            {
                Checkpoints = new List<LayerCheckpoint>
                {
                    Cp("ColdStart", 87, 6, 3), Cp("PostLoad", 151, 7, 3), Cp("WarmupEnd", 154.8, 8.6, 3.2, gc: false),
                    Cp("Stage0_FormalEnd", 169.5, 5.7, 11.2), Cp("Stage1_PostGc", 169.4, 3.3, 11.0, gc: true),
                    Cp("Stage2b_PostClearAndGc", 121.4, 3.5, 11.1, gc: true)
                }
            };
            using var run = new SyntheticRun { Hours = 0.05, LeakMiBPerHour = 10000, SawtoothMiB = 0, NoiseMiB = 0.1, Layers = layers };
            var s = run.Analyze().S;
            Assert.True(s.AttributionLayers.Breakdown.NetPrivateGrowthSinceWarmupMiB >= 14.0);
            Assert.Contains("原生", s.AttributionLayers.Breakdown.PrimarySuspectCategory);
        }

        [Fact]
        public void With_an_aligned_baseline_the_same_warmup_cache_leaves_the_native_leak_visible()
        {
            // Same project as above, but the end of warm-up was measured after a collection: the cache is already there.
            var layers = new AttributionLayersReport
            {
                Checkpoints = new List<LayerCheckpoint>
                {
                    Cp("ColdStart", 80, 5, 20), Cp("PostLoad", 2300, 300, 350), Cp("WarmupEnd", 2708, 360, 420, true),
                    Cp("Stage0_FormalEnd", 2860, 470, 540), Cp("Stage1_PostGc", 2735, 360, 420, true), Cp("Stage2b_PostClearAndGc", 130, 20, 60, true)
                }
            };
            using var run = new SyntheticRun { LeakMiBPerHour = 5.4, Layers = layers };
            var (s, html) = run.Analyze();
            var b = s.AttributionLayers.Breakdown;
            Assert.Contains("Native Leak", b.PrimarySuspectCategory);
            Assert.Equal(27, b.NetPrivateGrowthSinceWarmupMiB, 3);
            Assert.Equal(0, b.Bucket2_ManagedLiveGrowthMiB, 3);
            Assert.Equal(27, b.NativeGrowthMiB.Value, 3);
            // 10 MiB stay behind after closing, so at least 17 of the 27 went with the project.
            Assert.Equal(17, b.BoundNativeGrowthLowMiB.Value, 3);
            Assert.Equal(27, b.BoundNativeGrowthHighMiB.Value, 3);
            Assert.Contains("17.0 到 27.0 MiB", html);
        }

        [Fact]
        public void Verified_bisect_counts_as_located()
        {
            using var run = new SyntheticRun
            {
                Hours = 0.1,
                Bisect = new ToolBisectReport { SuspectedTools = { "Root/A" }, CounterProofVerified = true, BaselineRateBytesPerRun = 1000, CounterProofRateBytesPerRun = 50 }
            };
            run.Config.Mode = "bisect";
            var s = run.Analyze().S;
            Assert.Equal(95, s.AttributionCoveragePct.Value, 3);
            Assert.Equal(AttributionEvidence.Located, s.AttributionEvidenceLevel);
        }

        [Theory]
        [InlineData("", false, false)]      // sampler had no counter
        [InlineData("0.00", true, false)]   // old files: 0 meant "no reading"
        [InlineData("0.00", false, true)]   // new files: a real zero
        [InlineData("512.0", false, true)]
        public void Gpu_memory_is_reported_only_when_measured(string cell, bool legacy, bool measured)
        {
            using var run = new SyntheticRun { Hours = 0.1, Layers = Layers(0, 0), GpuCell = cell, LegacyGpuColumns = legacy };
            var (s, html) = run.Analyze();
            Assert.Equal(measured, s.AttributionLayers.Breakdown.Bucket6_GpuDedicatedDeltaMiB.HasValue);
            Assert.Equal(!measured, html.Contains("未采集"));
        }

        private static ManagedHeapDiffReport Heap(double mib) => new ManagedHeapDiffReport
        {
            NetManagedDeltaBytes = (long)(mib * 1048576),
            TopGrowingTypes = { new ManagedTypeDelta { TypeName = "System.Byte[]", BytesDelta = (long)(mib * 1048576), CountDelta = 100, SampleGcRootPath = "Static → List" } }
        };
    }
}
