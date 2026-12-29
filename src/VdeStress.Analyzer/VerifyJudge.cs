using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    public class VerifyTruthCheck
    {
        public string Output { get; set; } = "";
        public string Expected { get; set; } = "";
        public bool Passed { get; set; }
        public string Note { get; set; } = "";
        public int Samples { get; set; }
        public double? Mean { get; set; }
        public double? MaxError { get; set; }
        public double? Tolerance { get; set; }
        public double? ThreeSigma { get; set; }
        public double? Max3Sigma { get; set; }
    }

    public class VerifyDifference
    {
        public string Step { get; set; } = "";
        public string Output { get; set; } = "";
        public string Expected { get; set; } = "";
        public string Actual { get; set; } = "";
        public double? Tolerance { get; set; }
    }

    public class VerifyCaseVerdict
    {
        public string Name { get; set; } = "";
        public string Project { get; set; } = "";
        public string Status { get; set; } = VerdictStatus.NotEvaluated;
        public string Reason { get; set; } = "";
        public int Runs { get; set; }
        public int Compared { get; set; }
        public string BaselineInfo { get; set; } = "";
        public List<VerifyTruthCheck> Truths { get; set; } = new List<VerifyTruthCheck>();
        /// <summary>Different from the approved baseline.</summary>
        public List<VerifyDifference> Differences { get; set; } = new List<VerifyDifference>();
        /// <summary>Different between repeats of the same image.</summary>
        public List<VerifyDifference> Unstable { get; set; } = new List<VerifyDifference>();
        public List<string> Unread { get; set; } = new List<string>();
        /// <summary>Why these results must not become a baseline; empty when they may.</summary>
        public string CannotApprove { get; set; } = "";
        /// <summary>There is something new for a person to look at and approve.</summary>
        public bool AwaitsApproval { get; set; }
    }

    /// <summary>
    /// Right or wrong is decided in this order: did it run, does it give the same result twice, does it hit the known truth,
    /// does it still give what a person approved. Without truth and without baseline there is no verdict.
    /// </summary>
    public static class VerifyJudge
    {
        public const int MinSamplesForSpread = 10;

        public static VerifyCaseVerdict Judge(VerifySuite suite, VerifyCase c, VerifyCaseResult r, VerifyBaseline baseline)
        {
            var v = new VerifyCaseVerdict { Name = c.Name, Project = c.Project };
            VerifyCaseVerdict End(string status, string reason, string cannotApprove = "")
            {
                v.Status = status; v.Reason = reason; v.CannotApprove = cannotApprove;
                return v;
            }

            if (r == null) return End(VerdictStatus.NotEvaluated, "没有运行。", "没有运行");
            v.Runs = r.Steps.Sum(s => s.RootStatus.Count);
            v.Unread = r.Steps.SelectMany(s => s.Unread).Distinct().ToList();
            if (r.SetupProblem.Length > 0) return End(VerdictStatus.NotEvaluated, r.SetupProblem, "用例没有按要求执行");
            if (r.Failure.Length > 0) return End(VerdictStatus.Red, r.Failure, "没有跑完");
            if (v.Runs == 0) return End(VerdictStatus.NotEvaluated, "没有运行。", "没有运行");

            var problems = new List<string>();
            var open = new List<string>();

            // 1. Did it run?
            foreach (var s in r.Steps)
            {
                int bad = c.ExpectStatus.Length > 0
                    ? s.RootStatus.FindIndex(x => !SameStatus(x, c.ExpectStatus))
                    : s.Errors.FindIndex(x => x.Length > 0);
                if (bad < 0) continue;
                problems.Add(c.ExpectStatus.Length > 0
                    ? $"{In(s)}运行状态是 {s.RootStatus[bad]}，应该是 {c.ExpectStatus}{(s.Errors[bad].Length > 0 ? "：" + s.Errors[bad] : "")}"
                    : $"{In(s)}运行出错：{s.Errors[bad]}");
                break;
            }

            // An output with a known truth is held to the limits of that truth unless a rule is stricter about it.
            var truths = c.Expect.ToLookup(e => e.Output, StringComparer.OrdinalIgnoreCase);
            double? Allowed(string output)
            {
                double? own = truths[output].Select(e => e.Tolerance).FirstOrDefault(t => t.HasValue);
                bool ruled = suite.Rules.Concat(c.Rules).Any(x => x.Fits(output));
                return own.HasValue && !ruled ? own : suite.ToleranceFor(c, output);
            }

            // 2. The same result twice?
            foreach (var s in r.Steps)
                foreach (var o in s.Outputs)
                {
                    double? tol = Allowed(o.Key);
                    if (tol == null) continue;
                    int k = o.Value.FindIndex(x => !Same(o.Value[0], x, tol.Value));
                    if (k > 0) v.Unstable.Add(new VerifyDifference { Step = s.Key, Output = o.Key, Expected = o.Value[0], Actual = o.Value[k], Tolerance = tol });
                }
            if (v.Unstable.Count > 0) problems.Add($"同一张图重复运行，{v.Unstable.Count} 个输出不一样");

            // 3. The truth?
            foreach (var e in c.Expect) v.Truths.Add(CheckTruth(e, r));
            int missed = v.Truths.Count(t => !t.Passed);
            if (missed > 0) problems.Add($"{missed} 项真值没有达到：{string.Join("、", v.Truths.Where(t => !t.Passed).Take(3).Select(t => t.Output))}");
            open.AddRange(v.Truths.Where(t => t.Passed && t.Max3Sigma.HasValue && t.ThreeSigma == null).Select(t => $"{t.Output} 只有 {t.Samples} 个样本，至少 {MinSamplesForSpread} 个才评价 3σ"));

            v.CannotApprove = problems.Count > 0 ? string.Join("；", problems) : "";

            // 4. What was approved?
            bool stale = false;
            if (baseline == null)
            {
                if (c.Expect.Count == 0 && c.ExpectStatus.Length == 0)
                {
                    v.AwaitsApproval = problems.Count == 0;
                    if (v.AwaitsApproval) open.Add("还没有基准，请核对输出后确认");
                }
                else v.BaselineInfo = $"没有基准：只检查了{(c.Expect.Count > 0 ? "真值" : "运行状态")}，其他输出没有比对。";
            }
            else
            {
                v.BaselineInfo = $"基准由 {baseline.ApprovedBy} 于 {Day(baseline.ApprovedUtc)} 确认，VDE 版本 {baseline.EngineVersion}。";
                var known = baseline.Steps.ToDictionary(s => s.Key, StringComparer.Ordinal);
                if (baseline.ProjectSha256 != r.ProjectSha256) { stale = true; open.Add("工程文件在确认基准之后改过，要重新核对"); }
                var changed = r.Steps.Where(s => !known.TryGetValue(s.Key, out var b) || b.InputSha256 != s.InputSha256).Select(s => s.Key).ToList();
                if (changed.Count > 0) { stale = true; open.Add($"{changed.Count} 组输入是新的或改过，没有对应的基准"); }
                int gone = known.Keys.Except(r.Steps.Select(s => s.Key)).Count();
                if (gone > 0) { stale = true; open.Add($"基准里有 {gone} 组输入这次没有运行"); }

                foreach (var s in r.Steps.Where(s => !changed.Contains(s.Key)))
                {
                    var b = known[s.Key];
                    if (!SameStatus(b.RootStatus, s.RootStatus[0]))
                        v.Differences.Add(new VerifyDifference { Step = s.Key, Output = "工程运行状态", Expected = b.RootStatus, Actual = s.RootStatus[0] });
                    foreach (string key in b.Outputs.Keys.Union(s.Outputs.Keys).OrderBy(x => x, StringComparer.Ordinal))
                    {
                        double? tol = Allowed(key);
                        if (tol == null) continue;
                        b.Outputs.TryGetValue(key, out string was);
                        string now = s.Outputs.TryGetValue(key, out var values) ? values[0] : null;
                        v.Compared++;
                        if (!Same(was, now, tol.Value)) v.Differences.Add(new VerifyDifference { Step = s.Key, Output = key, Expected = was, Actual = now, Tolerance = tol });
                    }
                }
                if (v.Differences.Count > 0)
                {
                    string what = $"{v.Differences.Count} 个输出和基准不同";
                    // After a deliberate change of the project a difference is to be expected: it needs a look, it is not a defect.
                    if (baseline.ProjectSha256 != r.ProjectSha256) open.Add(what); else problems.Add(what);
                }
                v.AwaitsApproval = v.CannotApprove.Length == 0 && (stale || v.Differences.Count > 0);
            }

            if (problems.Count > 0) return End(VerdictStatus.Red, string.Join("；", problems.Concat(open)) + "。", v.CannotApprove);
            if (open.Count > 0) return End(VerdictStatus.NotEvaluated, string.Join("；", open) + "。");
            var done = new List<string>();
            if (c.ExpectStatus.Length > 0) done.Add($"运行状态是 {c.ExpectStatus}，符合要求");
            if (v.Truths.Count > 0) done.Add($"{v.Truths.Count} 项真值全部达到");
            if (baseline != null) done.Add($"{v.Compared:N0} 个输出和基准一致");
            return End(VerdictStatus.Green, string.Join("，", done) + "。");
        }

        private static VerifyTruthCheck CheckTruth(VerifyExpectation e, VerifyCaseResult r)
        {
            var t = new VerifyTruthCheck { Output = e.Output, Tolerance = e.Tolerance, Max3Sigma = e.Max3Sigma, Expected = e.Text ?? e.Truth.Value.ToString("G", CultureInfo.InvariantCulture) };
            var values = new List<string>();
            foreach (var s in r.Steps)
            {
                // The worst state of every tool over the repeats.
                var tools = s.Outputs.Where(o => o.Key.EndsWith(VerifyCaseResult.StatusSuffix, StringComparison.Ordinal))
                    .Select(o => new KeyValuePair<string, string>(o.Key.Substring(0, o.Key.Length - VerifyCaseResult.StatusSuffix.Length), o.Value.FirstOrDefault(x => !VerifyCaseResult.HasResult(x)) ?? "Accept"));
                string state = VerifyCaseResult.StatusOf(e.Output, tools);
                if (state != null && !VerifyCaseResult.HasResult(state)) { t.Note = $"{In(s)}工具没有成功运行（{state}），数值不可信"; return t; }
                string key = s.Outputs.Keys.FirstOrDefault(k => string.Equals(k, e.Output, StringComparison.OrdinalIgnoreCase));
                if (key == null) { t.Note = $"{In(s)}没有这个输出"; return t; }
                values.AddRange(s.Outputs[key]);
            }
            t.Samples = values.Count;
            if (e.Text != null)
            {
                string other = values.FirstOrDefault(x => x != e.Text.Trim());
                t.Passed = values.All(x => x == e.Text.Trim());
                if (!t.Passed) t.Note = "实际是 " + (other ?? "空");
                return t;
            }

            var nums = new List<double>();
            foreach (string x in values)
            {
                if (!Number(x, out double d)) { t.Note = $"有一次不是数值：{x ?? "空"}"; return t; }
                nums.Add(d);
            }
            t.Mean = nums.Average();
            t.MaxError = nums.Select(d => d - e.Truth.Value).OrderByDescending(Math.Abs).First();
            bool close = Within(Math.Abs(t.MaxError.Value), e.Tolerance.Value, e.Truth.Value);
            if (nums.Count >= MinSamplesForSpread) t.ThreeSigma = 3 * Math.Sqrt(nums.Sum(d => (d - t.Mean.Value) * (d - t.Mean.Value)) / (nums.Count - 1));
            bool tight = !e.Max3Sigma.HasValue || t.ThreeSigma == null || Within(t.ThreeSigma.Value, e.Max3Sigma.Value, e.Truth.Value);
            t.Passed = close && tight;
            t.Note = !close && !tight ? "误差和 3σ 都超限" : !close ? "误差超限" : !tight ? "3σ 超限"
                : t.ThreeSigma != null && r.Steps.Count == 1 ? "只用了一张图：说明算法稳定，不代表多次成像的重复性" : "";
            return t;
        }

        // 0.3 - 0.1 is not exactly 0.2: a deviation of exactly the allowed size must pass.
        private static bool Within(double value, double limit, double scale) => value <= limit + 1e-12 * Math.Max(1, Math.Abs(scale));

        internal static bool Same(string a, string b, double tolerance)
        {
            if (string.Equals(a, b, StringComparison.Ordinal)) return true;
            // Not at tolerance 0: "0012" and "12" are different codes.
            return tolerance > 0 && Number(a, out double x) && Number(b, out double y) && Within(Math.Abs(x - y), tolerance, x);
        }

        private static bool Number(string s, out double d) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && !double.IsNaN(d) && !double.IsInfinity(d);

        // A project that throws has no state of its own, which means the same to the user as the state "Error".
        private static bool SameStatus(string a, string b) => string.Equals(Plain(a), Plain(b), StringComparison.OrdinalIgnoreCase);
        private static string Plain(string s) => string.Equals(s, "Exception", StringComparison.OrdinalIgnoreCase) ? "Error" : s;
        private static string In(VerifyStepResult s) => s.Key.Length > 0 ? $"图像 {s.Key} " : "";
        private static string Day(string utc) => DateTime.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d.ToLocalTime().ToString("yyyy-MM-dd") : "未知日期";

        public static VerifyBaseline ToBaseline(VerifyCaseResult r, string approvedBy, string fromRun) => new VerifyBaseline
        {
            Case = r.Name, ApprovedBy = approvedBy, ApprovedUtc = DateTime.UtcNow.ToString("o"), FromRun = fromRun,
            EngineVersion = r.EngineVersion, ProjectSha256 = r.ProjectSha256,
            Steps = r.Steps.Select(s => new VerifyBaselineStep
            {
                Key = s.Key, InputSha256 = s.InputSha256, RootStatus = s.RootStatus[0],
                Outputs = new SortedDictionary<string, string>(s.Outputs.Where(o => o.Value[0] != null).ToDictionary(o => o.Key, o => o.Value[0]), StringComparer.Ordinal)
            }).ToList()
        };

        public static AnalysisSummary Summarize(VerifyRun run, string runDir, IReadOnlyList<VerifyCaseVerdict> cases, IReadOnlyList<VerifyCaseResult> results)
        {
            int bad = cases.Count(c => c.Status == VerdictStatus.Red), good = cases.Count(c => c.Status == VerdictStatus.Green), open = cases.Count - bad - good;
            var runs = results.Where(r => r != null).SelectMany(r => r.Steps).ToList();
            var ms = runs.SelectMany(s => s.Milliseconds).OrderBy(x => x).ToList();
            var s1 = new AnalysisSummary
            {
                GeneratedUtc = DateTime.UtcNow.ToString("o"), RunDir = runDir, Mode = "verify",
                TotalRuns = ms.Count, AwaitingApproval = cases.Count(c => c.AwaitsApproval), ActualDurationSeconds = Math.Max(0, (run.EndedUtc - run.StartedUtc).TotalSeconds),
                LatencyP50Ms = ms.Count > 0 ? ms[ms.Count / 2] : 0,
                FinalState = run.Stopped ? "Aborted" : "Completed",
                OverallStatus = bad > 0 ? VerdictStatus.Red : open > 0 ? VerdictStatus.NotEvaluated : VerdictStatus.Green,
                RecommendedExitCode = run.Stopped ? ExitCodes.UserAborted : bad > 0 ? ExitCodes.Fail : open > 0 ? ExitCodes.Warn : ExitCodes.Pass
            };
            var parts = new List<string>();
            if (bad > 0) parts.Add($"{bad} 个用例不对");
            if (open > 0) parts.Add($"{open} 个没有结论");
            if (good > 0) parts.Add($"{good} 个正确");
            s1.OverallHeadline = bad + open == 0 ? $"{good} 个用例全部正确" : string.Join("，", parts);
            s1.Verdicts.Add(new DimensionVerdict { Dimension = "结果比对", Status = s1.OverallStatus, Reason = string.Join(" ", cases.Where(c => c.Status != VerdictStatus.Green).Take(3).Select(c => $"{c.Name}：{c.Reason}")) });
            if (s1.Verdicts[0].Reason.Length == 0) s1.Verdicts[0].Reason = s1.OverallHeadline + "。";
            return s1;
        }
    }
}
