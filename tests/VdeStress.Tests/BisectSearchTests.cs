using System;
using System.Collections.Generic;
using System.Linq;
using VdeStress.Cli;
using VdeStress.Common;
using Xunit;

namespace VdeStress.Tests
{
    /// <summary>Runs the tool search against a simulated project whose leaking tools are known.</summary>
    public class BisectSearchTests
    {
        private sealed class Project
        {
            public List<string> Tools = new List<string>();
            public List<ToolDependencyEdge> Edges = new List<ToolDependencyEdge>();
            public Dictionary<string, double> Leaks = new Dictionary<string, double>();
            public double Framework;
            public Func<ICollection<string>, bool> Fails = _ => false;
            public Func<double> Noise = () => 0;
            public double Threshold = 4096;
            public int MaxSteps = 24;
            public string[] Hints;
            public readonly List<string> Labels = new List<string>();

            public Project Link(string from, string to)
            {
                Edges.Add(new ToolDependencyEdge { FromTool = from, ToTool = to });
                return this;
            }

            public BisectSearchResult Search()
            {
                var needs = BisectSearch.UpstreamLeaves(Tools, Edges);
                var search = new BisectSearch(Tools, needs, Threshold, MaxSteps, (label, targets, enabled) =>
                {
                    Labels.Add(label);
                    foreach (string t in enabled) Assert.True(needs[t].All(enabled.Contains), $"{label}: {t} was enabled without what it needs");
                    return new BisectTrial
                    {
                        Valid = !Fails(enabled),
                        BytesPerRun = Framework + enabled.Sum(t => Leaks.TryGetValue(t, out double b) ? b : 0) + Noise()
                    };
                });
                return search.Run(Hints);
            }
        }

        private static List<string> Named(int n, string format = "T{0:D2}") => Enumerable.Range(1, n).Select(i => string.Format(format, i)).ToList();

        private static string[] Found(BisectSearchResult r) => r.Suspects.Select(s => s.ToolPath).OrderBy(x => x).ToArray();

        [Fact]
        public void Upstream_leak_does_not_hide_an_unrelated_leaf_leak()
        {
            var p = new Project { Tools = Named(16), Leaks = { ["T01"] = 20480, ["T05"] = 10240 } }.Link("T01", "T12");
            var r = p.Search();
            Assert.Equal(new[] { "T01", "T05" }, Found(r));
            Assert.True(r.Verified);
            Assert.Empty(r.Unresolved);
        }

        [Fact]
        public void Consumers_of_a_leaking_tool_are_not_blamed()
        {
            var r = new Project { Tools = Named(16), Leaks = { ["T01"] = 20480 } }.Link("T01", "T02").Link("T02", "T03").Search();
            Assert.Equal(new[] { "T01" }, Found(r));
            Assert.True(r.Verified);
        }

        [Fact]
        public void The_last_remaining_candidate_still_has_to_be_measured()
        {
            var r = new Project { Tools = { "P1", "P2", "L" }, Leaks = { ["P1"] = 20480 } }.Link("P1", "P2").Link("P2", "L").Search();
            Assert.Equal(new[] { "P1" }, Found(r));
        }

        [Fact]
        public void Two_leaks_among_200_tools_fit_into_the_step_limit()
        {
            var r = new Project { Tools = Named(200, "T{0:D3}"), Leaks = { ["T030"] = 200 * 1024, ["T170"] = 200 * 1024 } }.Search();
            Assert.Equal(new[] { "T030", "T170" }, Found(r));
            Assert.True(r.Verified);
            Assert.InRange(r.Trials, 1, 24);
            Assert.Equal(ExitCodes.DiagCompleted, r.ExitCode);
        }

        [Fact]
        public void Running_out_of_steps_is_reported_as_unfinished()
        {
            var p = new Project { Tools = Named(200, "T{0:D3}"), MaxSteps = 12 };
            foreach (int i in new[] { 10, 60, 110, 160 }) p.Leaks[$"T{i:D3}"] = 100 * 1024;
            var r = p.Search();
            Assert.InRange(r.Trials, 1, 12);
            Assert.NotEmpty(r.Unresolved);
            var accounted = r.Suspects.Select(s => s.ToolPath).Concat(r.Unresolved.SelectMany(u => u.Tools)).ToHashSet();
            Assert.All(p.Leaks.Keys, t => Assert.Contains(t, accounted));
            Assert.Equal(ExitCodes.DiagPartial, r.ExitCode);
            Assert.Contains("没有查清", r.Summarize(4096, 200));
        }

        [Fact]
        public void Growth_spread_over_many_tools_is_not_pinned_on_one()
        {
            var p = new Project { Tools = Named(16) };
            foreach (string t in p.Tools) p.Leaks[t] = 400;
            var r = p.Search();
            Assert.Empty(r.Suspects);
            Assert.NotEmpty(r.Unresolved);
            Assert.False(r.Verified);
        }

        [Fact]
        public void Timeline_candidates_are_dropped_unless_their_own_growth_is_measured()
        {
            var p = new Project { Tools = Named(16), Leaks = { ["T05"] = 50000 }, Hints = new[] { "T01", "T05" } }.Link("T01", "T05");
            var r = p.Search();
            Assert.Equal(new[] { "T05" }, Found(r));
            Assert.True(r.Verified);
        }

        [Fact]
        public void Wrong_timeline_candidates_fall_back_to_the_full_search()
        {
            var r = new Project { Tools = Named(16), Leaks = { ["T09"] = 50000 }, Hints = new[] { "T02" } }.Search();
            Assert.Equal(new[] { "T09" }, Found(r));
            Assert.True(r.Verified);
        }

        [Fact]
        public void Links_through_tool_blocks_are_resolved_to_the_tools_inside()
        {
            var p = new Project { Tools = { "R/B/Inner", "R/C/Use", "R/Other" }, Leaks = { ["R/B/Inner"] = 30000 } }
                .Link("R/B", "R/C")       // block output -> block input
                .Link("R/C", "R/C/Use");  // block input -> tool inside it
            var needs = BisectSearch.UpstreamLeaves(p.Tools, p.Edges);
            Assert.Equal(new[] { "R/B/Inner" }, needs["R/C/Use"]);
            Assert.Equal(new[] { "R/B/Inner" }, Found(p.Search()));
        }

        [Fact]
        public void A_split_that_cannot_run_is_tried_elsewhere()
        {
            var p = new Project { Tools = Named(16), Leaks = { ["T03"] = 50000 }, Fails = e => e.Count == 8 };
            Assert.Equal(new[] { "T03" }, Found(p.Search()));
        }

        [Fact]
        public void Framework_growth_is_kept_apart_from_tool_growth()
        {
            Assert.Equal(BisectOutcome.FrameworkLeak, new Project { Tools = Named(8), Framework = 30000 }.Search().Outcome);

            var mixed = new Project { Tools = Named(8), Framework = 20000, Leaks = { ["T04"] = 30000 } }.Search();
            Assert.Equal(new[] { "T04" }, Found(mixed));
            Assert.Equal(30000, mixed.Suspects[0].BytesPerRun);
            Assert.True(mixed.Verified);
        }

        [Fact]
        public void A_baseline_with_failing_runs_is_not_called_leak_free()
        {
            var r = new Project { Tools = Named(8), Fails = _ => true }.Search();
            Assert.Equal(BisectOutcome.BaselineInvalid, r.Outcome);
            Assert.Equal(ExitCodes.DiagPartial, r.ExitCode);
        }

        [Fact]
        public void Measurement_noise_does_not_convict_innocent_tools()
        {
            int wrong = 0, missed = 0;
            for (int seed = 1; seed <= 200; seed++)
            {
                var rng = new Random(seed);
                double Gauss() => Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
                var r = new Project { Tools = Named(64), Leaks = { ["T20"] = 40000 }, Noise = () => 1000 * Gauss() }.Search();
                if (r.Verified && r.Suspects.Any(s => s.ToolPath != "T20")) wrong++;
                if (!r.Suspects.Any(s => s.ToolPath == "T20")) missed++;
            }
            Assert.True(missed == 0, $"missed {missed}/200");
            Assert.True(wrong <= 4, $"wrongly confirmed {wrong}/200");
        }
    }
}
