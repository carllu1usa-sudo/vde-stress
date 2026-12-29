using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VdeStress.Analyzer;
using VdeStress.Common;
using Xunit;

namespace VdeStress.Tests
{
    public class ReloadTests
    {
        private static double G(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

        /// <summary>The first loads grow by 40, 20, 10... MiB: libraries and pools that stay for good.</summary>
        private static List<ReloadCycleRecord> Cycles(int n, double residue, double noise = 0.5, int seed = 1, double managed = 0, double handles = 0)
        {
            var r = new Random(seed);
            return Enumerable.Range(1, n).Select(i =>
            {
                double closed = 300 + 80 * (1 - Math.Pow(0.5, i)) + residue * i + noise * G(r);
                return new ReloadCycleRecord
                {
                    Cycle = i, Runs = 3, LoadSeconds = 2,
                    ClosedPrivateBytes = (long)(closed * 1048576), OpenPrivateBytes = (long)((closed + 900) * 1048576),
                    ClosedManagedBytes = (long)((20 + managed * i) * 1048576), ClosedHandles = 500 + (int)(handles * i)
                };
            }).ToList();
        }

        [Theory]
        [InlineData(30, 0.0, VerdictStatus.Green)]
        [InlineData(30, 2.0, VerdictStatus.Yellow)]
        [InlineData(9, 2.0, VerdictStatus.NotEvaluated)]
        public void Residue_is_judged_after_the_first_loads(int n, double residue, string expected)
        {
            var (r, status, reason) = ReloadJudge.Judge(Cycles(n, residue), new StressConfig());
            Assert.True(status == expected, reason);
            Assert.Equal(900, r.TypicalReleaseMiB, 1);
        }

        [Fact]
        public void Values_near_the_limit_are_not_decided()
        {
            Assert.Equal(VerdictStatus.Inconclusive, ReloadJudge.Judge(Cycles(16, 0.5, noise: 3), new StressConfig()).Status);
        }

        [Fact]
        public void Says_whether_managed_or_native_memory_stays()
        {
            Assert.Contains("C# 对象还被引用", ReloadJudge.Judge(Cycles(30, 2, managed: 2), new StressConfig()).Reason);
            Assert.Contains("C++ 原生内存", ReloadJudge.Judge(Cycles(30, 2), new StressConfig()).Reason);
        }

        [Fact]
        public void A_handle_lost_per_load_is_reported_even_when_memory_is_fine()
        {
            var (_, status, reason) = ReloadJudge.Judge(Cycles(30, 0, handles: 3), new StressConfig());
            Assert.Equal(VerdictStatus.Yellow, status);
            Assert.Contains("系统句柄 3 个", reason);
        }

        [Theory]
        [InlineData(15, 0.0)]
        [InlineData(30, 0.5)] // exactly on the limit, the worst case for a false alarm
        public void Noise_and_filling_pools_rarely_look_like_a_residue(int n, double residue)
        {
            int alarms = Enumerable.Range(1, 1000).Count(s => ReloadJudge.Judge(Cycles(n, residue, noise: 2, seed: s), new StressConfig()).Status == VerdictStatus.Yellow);
            Assert.True(alarms <= 50, $"{alarms}/1000");
        }

        [Fact]
        public void No_counter_means_no_verdict()
        {
            var c = Cycles(20, 0);
            foreach (var x in c) x.ClosedPrivateBytes = 0;
            Assert.Equal(VerdictStatus.NotEvaluated, ReloadJudge.Judge(c, new StressConfig()).Status);
        }

        [Theory]
        [InlineData("Completed", 2.0, ExitCodes.Warn, VerdictStatus.Yellow)]
        [InlineData("Completed", 0.0, ExitCodes.Pass, VerdictStatus.Green)]
        [InlineData("Failed", 0.0, ExitCodes.Fail, VerdictStatus.Red)]
        public void Report_is_written_for_a_reload_run(string final, double residue, int exit, string overall)
        {
            using (var run = new SyntheticRun { Hours = 0.1, FinalState = final })
            {
                run.Config.Mode = "reload";
                run.Config.WarmupSeconds = 0;
                run.Write();
                File.WriteAllLines(Path.Combine(run.Dir, "attribution", ReloadCycleRecord.FileName),
                    new[] { ReloadCycleRecord.Header }.Concat(Cycles(30, residue).Select(c => c.ToCsv())).Concat(new[] { "31,3,2.0" })); // cut off while writing
                var (s, html) = run.Analyze();
                Assert.Equal(30, s.Reload.Cycles.Count);
                Assert.Equal(overall, s.OverallStatus);
                Assert.Equal(exit, s.RecommendedExitCode);
                Assert.Contains("id=c-cyc", html);
                Assert.DoesNotContain("内存去向</h2>", html);
            }
        }
    }
}
