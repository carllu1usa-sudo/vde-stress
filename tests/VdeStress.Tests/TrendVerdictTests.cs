using System.Linq;
using System;
using VdeStress.Analyzer;
using VdeStress.Common;
using Xunit;

namespace VdeStress.Tests
{
    public class TrendVerdictTests
    {
        [Theory]
        [InlineData(1 / 60.0, 0.0)]
        [InlineData(1 / 60.0, 11.39)]
        [InlineData(10 / 60.0, 0.0)]
        [InlineData(10 / 60.0, 11.39)]
        public void Short_runs_are_never_judged_whatever_the_truth_is(double hours, double leak)
        {
            for (int seed = 1; seed <= 8; seed++)
            {
                using var run = new SyntheticRun { Hours = hours, LeakMiBPerHour = leak, Seed = seed };
                var (s, html) = run.Analyze();
                Assert.Equal(VerdictStatus.NotEvaluated, s.Trend());
                Assert.False(s.TrendEvaluated);
                Assert.Equal(ExitCodes.Pass, s.RecommendedExitCode);
                Assert.Contains("未评价", html);
                Assert.Contains(s.NextSteps, n => n.Mode == "run" && n.DurationSeconds >= 5 * 3600);
            }
        }

        [Fact]
        public void Not_evaluated_is_not_a_pass_when_the_caller_is_strict()
        {
            using var run = new SyntheticRun { Hours = 10 / 60.0 };
            run.Config.FailOnWarn = true;
            Assert.Equal(ExitCodes.Fail, run.Analyze().S.RecommendedExitCode);
        }

        [Fact]
        public void Five_hours_without_leak_pass_and_with_leak_do_not()
        {
            for (int seed = 1; seed <= 6; seed++)
            {
                using var clean = new SyntheticRun { Seed = seed };
                using var leaking = new SyntheticRun { Seed = seed, LeakMiBPerHour = 11.39 };
                Assert.Equal(VerdictStatus.Green, clean.Analyze().S.Trend());
                var s = leaking.Analyze().S;
                Assert.Contains(s.Trend(), new[] { VerdictStatus.Yellow, VerdictStatus.Red });
                Assert.InRange(s.HacSlopeMiBPerHour, 11.39 - 1.0, 11.39 + 1.0);
            }
        }

        [Fact]
        public void Growth_right_at_the_allowed_value_is_inconclusive_not_green()
        {
            // The true slope equals the allowed growth, so a 95% interval should straddle it almost every time.
            int inconclusive = 0;
            for (int seed = 1; seed <= 8; seed++)
            {
                using var run = new SyntheticRun { NoiseMiB = 60, LeakMiBPerHour = 1.0, Seed = seed };
                var s = run.Analyze().S;
                if (s.Trend() != VerdictStatus.Inconclusive) continue;
                inconclusive++;
                Assert.Equal(ExitCodes.Warn, s.RecommendedExitCode);
                Assert.True(s.SuggestedDurationHours > 5);
            }
            Assert.InRange(inconclusive, 6, 8);
        }

        [Theory]
        [InlineData(-0.5, 0.5, VerdictStatus.Green)]
        [InlineData(0.2, 0.9, VerdictStatus.Green)]        // significant but below what the user allows
        [InlineData(0.2, 1.4, VerdictStatus.Inconclusive)]
        [InlineData(-5.0, 20.0, VerdictStatus.Inconclusive)]
        [InlineData(1.1, 3.0, VerdictStatus.Yellow)]
        public void Decision_depends_on_where_the_interval_lies_relative_to_the_allowed_growth(double lo, double hi, string expected)
        {
            var s = new AnalysisSummary
            {
                ValidTroughWindows = 50, SteadySpanSeconds = 5 * 3600, SteadyP50PrivateMiB = 2700, SteadyMaxPrivateMiB = 2800,
                HacSlopeMiBPerHour = (lo + hi) / 2, HacCiLowMiBPerHour = lo, HacCiHighMiBPerHour = hi,
                TheilSenCiLowMiBPerHour = lo, TheilSenCiHighMiBPerHour = hi
            };
            Assert.Equal(expected, TrendJudge.Judge(s, new StressConfig(), 24 * 1024).Status);
        }

        [Fact]
        public void Short_run_with_large_floor_growth_is_flagged_without_inventing_a_slope()
        {
            var s = new AnalysisSummary
            {
                ValidTroughWindows = 6, SteadySpanSeconds = 4, SteadyP50PrivateMiB = 120, SteadyMaxPrivateMiB = 130,
                AttributionLayers = new AttributionLayersReport { Breakdown = new SixBucketBreakdown { NetPrivateGrowthSinceWarmupMiB = 11 } }
            };
            var (status, reason) = TrendJudge.Judge(s, new StressConfig(), 24 * 1024);
            Assert.Equal(VerdictStatus.Inconclusive, status);
            Assert.DoesNotContain("24", reason);
        }

        [Fact]
        public void Two_points_have_no_confidence_interval()
        {
            var r = StatsMath.OlsWithNeweyWestHac(new[] { 0.0, 1.0 }, new[] { 10.0, 20.0 });
            Assert.True(double.IsNaN(r.HacCiLow) && double.IsNaN(r.HacCiHigh));
        }

        [Fact]
        public void The_plan_shown_before_a_run_matches_the_verdict_after_it()
        {
            // The six duration presets of the workbench: duration, warm-up, window.
            var presets = new[] { (60, 10, 10), (600, 120, 60), (1800, 180, 120), (3600, 600, 180), (18000, 1200, 300) };
            foreach (var (dur, warm, win) in presets)
            {
                using var run = new SyntheticRun { Hours = dur / 3600.0 };
                run.Config.WarmupSeconds = warm;
                run.Config.TroughWindowSeconds = win;
                bool promised = RunPlanAdvisor.Describe("run", dur, warm, win).TrendWillBeEvaluated;
                Assert.Equal(promised, run.Analyze().S.TrendEvaluated);
            }
        }

        /// <summary>Time between collections longer than the window: some windows never see the floor.</summary>
        private static SyntheticRun SlowCollector(int seed, double leak, bool reported) => new SyntheticRun
        {
            Seed = seed, LeakMiBPerHour = leak, SawtoothMiB = 230, SawtoothPeriodS = 420, SawtoothJitter = 0.5, ReportCollections = reported
        };

        [Fact]
        public void Reading_the_floor_right_after_collections_makes_slow_leaks_visible()
        {
            int found = 0, foundBlind = 0, falseAlarms = 0;
            double worst = 0;
            for (int seed = 1; seed <= 6; seed++)
            {
                using (var run = SlowCollector(seed, 5, true))
                {
                    var s = run.Analyze().S;
                    Assert.True(s.TroughsAlignedToGc);
                    Assert.False(s.SawtoothAliasingWarning);
                    worst = Math.Max(worst, Math.Abs(s.HacSlopeMiBPerHour - 5));
                    if (s.Trend() == VerdictStatus.Yellow) found++;
                }
                using (var run = SlowCollector(seed, 5, false)) if (run.Analyze().S.Trend() == VerdictStatus.Yellow) foundBlind++;
                using (var run = SlowCollector(seed, 0, true)) if (run.Analyze().S.Trend() == VerdictStatus.Yellow) falseAlarms++;
            }
            Assert.Equal(6, found);
            Assert.True(foundBlind <= 2, $"without collection times {foundBlind} of 6 were found");
            Assert.Equal(0, falseAlarms);
            Assert.InRange(worst, 0, 1.0);
        }

        [Fact]
        public void Too_few_reported_collections_fall_back_to_window_floors()
        {
            using var run = new SyntheticRun { SawtoothPeriodS = 3000, SawtoothMiB = 5, ReportCollections = true };
            var s = run.Analyze().S;
            Assert.False(s.TroughsAlignedToGc);
            Assert.True(s.TrendEvaluated);
        }

        [Fact]
        public void Everything_before_the_aligned_start_is_left_out_of_the_trend()
        {
            // 200 MiB disappear with the collection at the end of warm-up. Counted in, they would look like shrinking memory.
            using var run = new SyntheticRun
            {
                WarmupExcessMiB = 200,
                Start = new MeasurementStart { BaselineIteration = 1500, Iteration = 1561 }
            };
            run.Config.WarmupSeconds = 1200;
            var (s, html) = run.Analyze();
            Assert.Equal(60 + 1560, s.MeasurementStartElapsedS, 0);
            Assert.InRange(s.HacSlopeMiBPerHour, -0.5, 0.5);
            Assert.Equal(VerdictStatus.Green, s.Trend());
            Assert.True(s.WarmupPeakPrivateMiB > s.SteadyMaxPrivateMiB + 150);
            Assert.Contains("\"warm\":1560", html.Replace(" ", ""));
        }
    }
}
