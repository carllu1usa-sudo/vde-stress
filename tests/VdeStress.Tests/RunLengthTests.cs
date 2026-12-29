using VdeStress.Common;
using Xunit;

namespace VdeStress.Tests
{
    public class RunLengthTests
    {
        [Theory]
        [InlineData("run")]
        [InlineData("diagnose")]
        [InlineData("bisect")]
        [InlineData("reload-cycle")]
        public void Any_duration_gets_a_warmup_and_window_that_leave_time_to_measure(string mode)
        {
            for (int d = RunPlanAdvisor.MinDurationSeconds; d <= RunPlanAdvisor.MaxDurationSeconds; d += d < 40000 ? 1 : 997)
            {
                RunPlanAdvisor.Suggest(mode, d, out int warmup, out int window);
                Assert.True(warmup >= (mode == "reload-cycle" ? 0 : 1) && window >= 2 && warmup + window <= d, $"{mode} {d}: {warmup}/{window}");
            }
        }

        [Theory]
        [InlineData(60, 10, 10)]
        [InlineData(5400, 600, 180)]
        [InlineData(18000, 1200, 300)]
        [InlineData(259200, 1200, 300)]
        public void Standard_run_uses_the_settings_of_the_longest_fixed_choice_not_above_it(int duration, int warmup, int window)
        {
            RunPlanAdvisor.Suggest("run", duration, out int w, out int n);
            Assert.Equal((warmup, window), (w, n));
        }

        [Fact]
        public void Custom_lengths_of_half_an_hour_or_more_still_get_a_memory_verdict()
        {
            for (int d = 1800; d <= 100000; d += 60)
            {
                RunPlanAdvisor.Suggest("run", d, out int w, out int n);
                Assert.True(RunPlanAdvisor.Describe("run", d, w, n).TrendWillBeEvaluated, d.ToString());
            }
        }
    }
}
