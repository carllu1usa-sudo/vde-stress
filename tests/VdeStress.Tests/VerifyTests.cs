using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using VdeStress.Analyzer;
using VdeStress.Common;
using VdeStress.Host;
using Xunit;

namespace VdeStress.Tests
{
    public sealed class VerifyTests : IDisposable
    {
        private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vdes_verify_" + Guid.NewGuid().ToString("N"))).FullName;
        public void Dispose() => Directory.Delete(_dir, true);

        private static VerifyCaseResult Result(params (string Key, string Output, string[] Values)[] steps)
        {
            var r = new VerifyCaseResult { Name = "c", ProjectSha256 = "p", EngineVersion = "1" };
            foreach (var g in steps.GroupBy(s => s.Key))
            {
                var step = new VerifyStepResult { Key = g.Key, InputSha256 = "in-" + g.Key };
                int n = g.First().Values.Length;
                for (int i = 0; i < n; i++) step.Add(g.Select(o => new KeyValuePair<string, string>(o.Output, o.Values[i])).Where(o => o.Value != null).ToList(), "Accept", "", 1);
                r.Steps.Add(step);
            }
            return r;
        }

        private static VerifyCaseResult One(params string[] values) => Result(("a.bmp", "R/T.X", values));
        private static VerifyCase Case(params VerifyExpectation[] e) => new VerifyCase { Name = "c", Project = "p.tolb", Expect = e.ToList() };
        private static VerifyExpectation Truth(double truth, double tol, double? sigma = null) => new VerifyExpectation { Output = "R/T.X", Truth = truth, Tolerance = tol, Max3Sigma = sigma };
        private static VerifyBaseline Approved(VerifyCaseResult r) => VerifyJudge.ToBaseline(r, "lu", "run");
        private static VerifyCaseVerdict Judge(VerifyCase c, VerifyCaseResult r, VerifyBaseline b = null, VerifySuite s = null) => VerifyJudge.Judge(s ?? new VerifySuite(), c, r, b);

        // ------------------------------------------------------------ verdicts

        [Fact]
        public void Without_truth_or_baseline_a_flawless_run_is_not_called_correct()
        {
            var v = Judge(Case(), One("1", "1"));
            Assert.Equal(VerdictStatus.NotEvaluated, v.Status);
            Assert.True(v.AwaitsApproval);
        }

        [Fact]
        public void A_result_that_is_wrong_from_the_first_run_on_is_found()
        {
            // Always the same, always wrong: this is what comparing with the first run cannot see.
            Assert.Equal(VerdictStatus.Red, Judge(Case(Truth(12.5, 0.02)), One("12.6", "12.6")).Status);
            Assert.Equal(VerdictStatus.Red, Judge(Case(), One("12.6", "12.6"), Approved(One("12.5"))).Status);
        }

        [Theory]
        [InlineData("0.3", 0.2, 0.1, true)] // the difference is not exactly 0.1 in binary
        [InlineData("0.30001", 0.2, 0.1, false)]
        [InlineData("NaN", 0.2, 0.1, false)]
        [InlineData(null, 0.2, 0.1, false)]
        public void Truth_limits(string value, double truth, double tol, bool ok)
        {
            var r = Result(("", "R/T.X", new[] { value }), ("", "R/T.Y", new[] { "1" }));
            Assert.Equal(ok ? VerdictStatus.Green : VerdictStatus.Red, Judge(Case(Truth(truth, tol)), r).Status);
        }

        [Fact]
        public void Every_single_measurement_has_to_be_within_the_error_not_only_the_mean()
        {
            var v = Judge(Case(Truth(10, 0.1)), Result(("a", "R/T.X", new[] { "9.8" }), ("b", "R/T.X", new[] { "10.2" })));
            Assert.Equal(VerdictStatus.Red, v.Status);
            Assert.Equal(10, v.Truths[0].Mean.Value, 9);
            Assert.Equal(0.2, Math.Abs(v.Truths[0].MaxError.Value), 9);
        }

        [Fact]
        public void Spread_is_measured_over_all_images_and_needs_enough_samples()
        {
            VerifyCaseResult Images(int n, double amp) => Result(Enumerable.Range(0, n).Select(i => ("i" + i.ToString("D2"), "R/T.X", new[] { (10 + (i % 2 == 0 ? amp : -amp)).ToString("R", System.Globalization.CultureInfo.InvariantCulture) })).ToArray());
            Assert.Equal(VerdictStatus.NotEvaluated, Judge(Case(Truth(10, 1, 0.1)), Images(4, 0.01)).Status);
            Assert.Equal(VerdictStatus.Green, Judge(Case(Truth(10, 1, 0.1)), Images(20, 0.01)).Status);
            var wide = Judge(Case(Truth(10, 1, 0.1)), Images(20, 0.1));
            Assert.Equal(VerdictStatus.Red, wide.Status);
            Assert.Equal(3 * 0.1 * Math.Sqrt(20.0 / 19), wide.Truths[0].ThreeSigma.Value, 6);
        }

        [Fact]
        public void A_leftover_value_of_a_failed_tool_does_not_count_as_the_truth()
        {
            var r = Result(("", "R/T.X", new[] { "5" }), ("", "R/T" + VerifyCaseResult.StatusSuffix, new[] { "Error" }));
            var v = Judge(Case(Truth(5, 0.1)), r);
            Assert.Equal(VerdictStatus.Red, v.Status);
            Assert.Contains("没有成功运行", v.Truths[0].Note);
        }

        [Fact]
        public void Text_is_compared_exactly_and_codes_are_not_numbers()
        {
            var text = new VerifyExpectation { Output = "R/T.X", Text = "0012" };
            Assert.Equal(VerdictStatus.Green, Judge(Case(text), One("0012")).Status);
            Assert.Equal(VerdictStatus.Red, Judge(Case(text), One("12")).Status);
            Assert.Equal(VerdictStatus.Red, Judge(Case(), One("12"), Approved(One("0012"))).Status);
        }

        [Fact]
        public void Different_results_for_the_same_image_are_an_error_and_cannot_be_approved()
        {
            var v = Judge(Case(), One("1", "1", "1.5"));
            Assert.Equal(VerdictStatus.Red, v.Status);
            Assert.False(v.AwaitsApproval);
            Assert.NotEqual("", v.CannotApprove);
            var tolerant = new VerifySuite { Rules = { new VerifyRule { Output = "R/*.X", Tolerance = 0.5 } } };
            Assert.True(Judge(Case(), One("1", "1", "1.5"), null, tolerant).AwaitsApproval);
        }

        [Fact]
        public void Outputs_that_vanish_or_appear_differ_from_the_baseline()
        {
            var two = Result(("a.bmp", "R/T.X", new[] { "1" }), ("a.bmp", "R/T.Y", new[] { "2" }));
            Assert.Single(Judge(Case(), One("1"), Approved(two)).Differences);
            Assert.Single(Judge(Case(), two, Approved(One("1"))).Differences);
            // Missing in one of the repeats only.
            Assert.Single(Judge(Case(), Result(("a.bmp", "R/T.X", new[] { "1", "1" }), ("a.bmp", "R/T.Y", new[] { null, "2" }))).Unstable);
        }

        [Fact]
        public void The_last_matching_rule_decides()
        {
            var s = new VerifySuite { Rules = { new VerifyRule { Output = "R/*", Ignore = true }, new VerifyRule { Output = "r/t.x", Tolerance = 0.1 } } };
            Assert.Null(s.ToleranceFor(Case(), "R/T.Y"));
            Assert.Equal(0.1, s.ToleranceFor(Case(), "R/T.X"));
            Assert.Equal(0, s.ToleranceFor(Case(), "Q.X"));
        }

        [Fact]
        public void A_baseline_only_counts_for_the_same_project_and_the_same_images()
        {
            var b = Approved(One("1"));
            Assert.Equal(VerdictStatus.Green, Judge(Case(), One("1"), b).Status);

            var edited = One("2"); edited.ProjectSha256 = "p2";
            var v = Judge(Case(), edited, b);
            Assert.Equal(VerdictStatus.NotEvaluated, v.Status);
            Assert.True(v.AwaitsApproval);

            var otherImage = One("1"); otherImage.Steps[0].InputSha256 = "x";
            Assert.Equal(VerdictStatus.NotEvaluated, Judge(Case(), otherImage, b).Status);
            Assert.Equal(VerdictStatus.NotEvaluated, Judge(Case(), Result(("a.bmp", "R/T.X", new[] { "1" }), ("new.bmp", "R/T.X", new[] { "1" })), b).Status);
            Assert.Equal(VerdictStatus.NotEvaluated, Judge(Case(), Result(("new.bmp", "R/T.X", new[] { "1" })), b).Status);
        }

        [Fact]
        public void Errors_fail_unless_they_are_what_the_case_asks_for()
        {
            var r = One("1");
            r.Steps[0].RootStatus[0] = "Exception";
            r.Steps[0].Errors[0] = "boom";
            Assert.Equal(VerdictStatus.Red, Judge(Case(), r).Status);
            var wanted = Case(); wanted.ExpectStatus = "Error";
            Assert.Equal(VerdictStatus.Green, Judge(wanted, r).Status);
            Assert.Equal(VerdictStatus.Red, Judge(wanted, One("1")).Status);
        }

        [Fact]
        public void Crash_is_red_and_a_missing_image_is_no_verdict()
        {
            Assert.Equal(VerdictStatus.Red, Judge(Case(), new VerifyCaseResult { Failure = "x" }).Status);
            Assert.Equal(VerdictStatus.NotEvaluated, Judge(Case(), new VerifyCaseResult { SetupProblem = "x" }).Status);
            Assert.Equal(VerdictStatus.NotEvaluated, Judge(Case(), null).Status);
        }

        // ------------------------------------------------------------ files

        private VerifySuite LoadText(string json)
        {
            string p = Path.Combine(_dir, "s.suite.json");
            File.WriteAllText(p, json);
            return VerifySuite.Load(p);
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("{'Cases':[{'Name':'a','Project':'x.tolb'},{'Name':'a','Project':'x.tolb'}]}")]
        [InlineData("{'Cases':[{'Name':'a','Project':'x.tolb','Tolerence':1}]}")]
        [InlineData("{'Cases':[{'Name':'a','Project':'x.tolb','Expect':[{'Output':'X','Truth':1}]}]}")]
        [InlineData("{'Cases':[{'Name':'a','Project':'x.tolb','ExpectStatus':'OK'}]}")]
        [InlineData("{'Rules':[{'Output':'X'}],'Cases':[{'Name':'a','Project':'x.tolb'}]}")]
        [InlineData("{'Cases':[{'Name':'a','Project':'x.tolb','Images':{'R.In':'part*/a.bmp'}}]}")]
        [InlineData("{'Cases':[{'Name':'a','Project':'x|y.tolb'}]}")]
        [InlineData("not json")]
        public void A_suite_with_a_mistake_is_refused(string json) => Assert.Throws<InvalidDataException>(() => LoadText(json));

        [Fact]
        public void Example_suite_is_valid()
        {
            string d = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(d, "VdeStress.sln"))) d = Path.GetDirectoryName(d);
            Assert.Equal(3, VerifySuite.Load(Path.Combine(d, "configs", "verify.example.suite.json")).Cases.Count);
        }

        [Fact]
        public void Images_are_taken_in_order_and_changes_are_noticed()
        {
            foreach (string n in new[] { "b.bmp", "a.bmp" }) File.WriteAllText(Path.Combine(_dir, n), n);
            var c = LoadText("{'Cases':[{'Name':'a','Project':'x.tolb','Images':{'R.In':'*.bmp'}}]}").Cases[0];
            var steps = VerifyStep.Expand(c);
            Assert.Equal(new[] { "a.bmp", "b.bmp" }, steps.Select(s => s.Key));
            File.WriteAllText(Path.Combine(_dir, "a.bmp"), "other");
            Assert.NotEqual(steps[0].InputSha256, VerifyStep.Expand(c)[0].InputSha256);
            c.Values["R.P"] = "1";
            Assert.NotEqual(steps[1].InputSha256, VerifyStep.Expand(c)[1].InputSha256);
            c.Images["R.In"] = Path.Combine(_dir, "none*.bmp");
            Assert.Throws<InvalidDataException>(() => VerifyStep.Expand(c));
        }

        [Fact]
        public void Replacing_a_baseline_keeps_the_old_one()
        {
            Assert.Null(VerifyBaseline.Load(_dir, "孔/径"));
            foreach (string x in new[] { "1", "2" }) { var r = One(x); r.Name = "孔/径"; Approved(r).Save(_dir); }
            Assert.Equal("2", VerifyBaseline.Load(_dir, "孔/径").Steps[0].Outputs["R/T.X"]);
            Assert.Single(Directory.GetFiles(Path.Combine(_dir, "history")));
        }

        // ------------------------------------------------------------ reading and setting values of an unknown SDK

        private sealed class Line
        {
            public double StartX { get; set; } = 1.5;
            public PointF End { get; set; } = new PointF(3, 4);
            public DateTime RunTime => DateTime.Now;
            public Line Self => this;
            public double Broken => throw new InvalidOperationException();
        }

        [Fact]
        public void Geometry_and_lists_become_comparable_values()
        {
            var into = new Dictionary<string, string>();
            var unread = new List<string>();
            SdkValues.Flatten("L", new Line(), into, unread);
            Assert.Equal("1.5", into["L.StartX"]);
            Assert.Equal("4", into["L.End.Y"]);
            Assert.DoesNotContain(into.Keys, k => k.Contains("RunTime"));
            Assert.Empty(unread);

            SdkValues.Flatten("A", new List<double> { 1, 2 }, into, unread);
            Assert.Equal("2", into["A.Count"]);
            Assert.Equal("2", into["A[1]"]);
            SdkValues.Flatten("Big", Enumerable.Range(0, 5000).ToArray(), into, unread);
            SdkValues.Flatten("O", new object(), into, unread);
            Assert.Equal(2, unread.Count); // cut short, and nothing to read
        }

        private sealed class Terminal { public string Name { get; set; } public object Value { get; set; } public Type ValueType { get; set; } public object FromLink { get; set; } }
        private sealed class Operator { public string FileName { get; set; } = "old.bmp"; }
        private sealed class Tool { public List<Terminal> Inputs { get; } = new(); public Operator Operator { get; } = new(); public int Threshold { get; set; } = 7; public int Fixed => 1; }

        [Fact]
        public void Inputs_are_set_by_name_and_put_back_afterwards()
        {
            var tool = new Tool();
            tool.Inputs.Add(new Terminal { Name = "Gain", Value = 1.0, ValueType = typeof(double) });
            tool.Inputs.Add(new Terminal { Name = "Linked", Value = 1.0, FromLink = new object() });
            var adapter = new VdeToolBlockAdapter();
            var paths = (Dictionary<string, object>)typeof(VdeToolBlockAdapter).GetField("_pathToTool", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(adapter);
            paths["Root"] = new object();
            paths["Root/Edge.v2"] = tool;

            adapter.SetInput("Root/Edge.v2.Gain", "2.5", false);
            adapter.SetInput("Root/Edge.v2.Gain", "3.5", false);
            adapter.SetInput("Root/Edge.v2.Threshold", "9", false);
            adapter.SetInput("Root/Edge.v2.Operator.FileName", "new.bmp", true);
            Assert.Equal((3.5, 9, "new.bmp"), ((double)tool.Inputs[0].Value, tool.Threshold, tool.Operator.FileName));
            foreach (string bad in new[] { "Root/Edge.v2.Linked", "Root/Edge.v2.Fixed", "Root/Edge.v2.Nope", "Else.X", "Root/Edge.v2.Operator.No.X" })
                Assert.Throws<InvalidDataException>(() => adapter.SetInput(bad, "1", false));
            Assert.Throws<InvalidDataException>(() => adapter.SetInput("Root/Edge.v2.Threshold", "abc", false));
            adapter.ResetInputs();
            Assert.Equal((1.0, 7, "old.bmp"), ((double)tool.Inputs[0].Value, tool.Threshold, tool.Operator.FileName));
        }

        [Fact]
        public void Plan_runs_a_suite_as_a_comparison()
        {
            var t = new RunTask { ProjectPath = @"孔.suite.json", Mode = "verify" };
            Assert.Equal("孔　结果比对", t.Title);
            Assert.StartsWith("verify --suite \"孔.suite.json\" --out", t.Arguments(new RunOptions { OutputRoot = "r" }));
        }
    }
}
