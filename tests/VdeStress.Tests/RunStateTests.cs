using VdeStress.Common;
using Xunit;

namespace VdeStress.Tests
{
    public class RunStateTests
    {
        [Fact]
        public void Stopping_early_is_not_reported_as_instability()
        {
            using (var run = new SyntheticRun { Hours = 0.2, FinalState = "Aborted" })
            {
                var (s, _) = run.Analyze();
                Assert.Equal(VerdictStatus.Green, s.Verdict("稳定性"));
                Assert.DoesNotContain("不稳定", s.OverallHeadline);
                Assert.Equal(ExitCodes.UserAborted, s.RecommendedExitCode);
            }
        }

        [Fact]
        public void Missing_memory_counter_is_not_reported_as_healthy_memory()
        {
            using (var run = new SyntheticRun { Hours = 1, NoMemoryCounter = true })
            {
                var (s, _) = run.Analyze();
                Assert.Equal(VerdictStatus.NotEvaluated, s.Verdict("内存安全水位"));
                Assert.Equal(VerdictStatus.NotEvaluated, s.Trend());
                Assert.Contains("没有采到内存", s.OverallHeadline);
            }
        }

        [Theory]
        [InlineData(5, "全部通过")]
        [InlineData(0.1, "时间太短")]
        public void Headline_states_the_real_reason(double hours, string expected)
        {
            using (var run = new SyntheticRun { Hours = hours })
                Assert.Contains(expected, run.Analyze().S.OverallHeadline);
        }

        [Theory]
        [InlineData(0.2, 60, VerdictStatus.Green)]    // 60 slow iterations of a sub-millisecond algorithm: 24 ms in total
        [InlineData(950, 20, VerdictStatus.Green)]    // 20 iterations, but shorter than the required 30 s
        [InlineData(950, 60, VerdictStatus.Yellow)]   // two minutes at double the normal time
        public void A_slow_phase_must_be_sustained_in_time(double normalMs, int slowRuns, string expected)
        {
            using (var run = new SyntheticRun { Hours = 1, LatencyMs = t => t >= 1500 && t < 1500 + slowRuns ? normalMs * (slowRuns == 20 ? 1.4 : 2) : normalMs })
            {
                var (s, _) = run.Analyze();
                Assert.Equal(expected, s.Verdict("速度与阶段慢态"));
            }
        }
    }
}
