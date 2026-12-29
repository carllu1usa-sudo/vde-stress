using System;
using System.IO;
using System.Linq;
using VdeStress.Analyzer;
using VdeStress.Common;
using Xunit;

namespace VdeStress.Tests
{
    public class CalibrationTests
    {
        private static AnalysisSummary Run(double slope, double half) => new AnalysisSummary
        {
            Mode = "formal", TrendEvaluated = true, AllowedGrowthMiBPerHour = 1,
            HacSlopeMiBPerHour = slope, HacCiLowMiBPerHour = slope - half, HacCiHighMiBPerHour = slope + half
        };

        [Fact]
        public void A_noisy_machine_gets_an_allowed_value_that_good_runs_pass()
        {
            var rng = new Random(3);
            var runs = Enumerable.Range(0, 8).Select(_ => Run(rng.NextDouble() * 3 - 1.5, 1.5)).ToList();
            var c = NoiseCalibration.From("p", runs);
            Assert.True(c.Passed < 8);
            Assert.All(runs, r => Assert.True(r.HacCiHighMiBPerHour < c.SuggestedAllowed));
            Assert.DoesNotContain("注意", c.Describe());
        }

        [Fact]
        public void A_quiet_machine_may_use_a_tighter_value()
        {
            Assert.Equal(0.5, NoiseCalibration.From("p", new[] { Run(0.01, 0.1), Run(-0.02, 0.1), Run(0, 0.1) }).SuggestedAllowed);
        }

        [Fact]
        public void A_project_that_always_grows_is_not_accepted_as_reference()
        {
            Assert.Contains("不适合用来标定", NoiseCalibration.From("p", Enumerable.Range(0, 5).Select(i => Run(6 + i * 0.1, 0.5)).ToList()).Describe());
        }

        [Fact]
        public void Only_evaluated_standard_runs_are_read()
        {
            string root = Directory.CreateTempSubdirectory("vdes_cal").FullName;
            try
            {
                void Save(string name, AnalysisSummary s)
                {
                    Directory.CreateDirectory(Path.Combine(root, name, "analysis"));
                    Utilities.WriteJsonAtomic(Path.Combine(root, name, "analysis", "summary.json"), s);
                    Utilities.WriteJsonAtomic(Path.Combine(root, name, "resolved-config.json"), new StressConfig { ProjectPath = "a.tolb" });
                }
                Save("1", Run(0, 1)); Save("2", Run(0, 1));
                Save("3", new AnalysisSummary { Mode = "formal" });
                Save("4", new AnalysisSummary { Mode = "diagnose", TrendEvaluated = true });
                var g = Assert.Single(NoiseCalibration.Collect(root));
                Assert.Equal(("a.tolb", 2, 1), (g.Project, g.Runs.Count, g.NotEvaluated));
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
