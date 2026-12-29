using System;
using System.Collections.Generic;
using System.Linq;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>Does every load leave something behind? Same four-way rule as <see cref="TrendJudge"/>, per load instead of per hour.</summary>
    public static class ReloadJudge
    {
        public const string Dimension = "重复加载残留";
        private const double MiB = 1024.0 * 1024.0;

        public static (ReloadReport Report, string Status, string Reason) Judge(List<ReloadCycleRecord> cycles, StressConfig cfg)
        {
            var r = new ReloadReport { Cycles = cycles, AllowedMiBPerCycle = cfg.ReloadAllowedMiBPerCycle };
            r.SkippedCycles = Math.Min(cycles.Count, Math.Max(5, cycles.Count / 5));
            var used = cycles.Skip(r.SkippedCycles).ToList();
            if (used.Count > 0)
            {
                r.TypicalReleaseMiB = StatsMath.Median(used.Select(c => (c.OpenPrivateBytes - c.ClosedPrivateBytes) / MiB).ToList());
                r.TypicalLoadSeconds = StatsMath.Median(used.Select(c => c.LoadSeconds).ToList());
            }
            if (cycles.Any(c => c.ClosedPrivateBytes <= 0)) return (r, VerdictStatus.NotEvaluated, TrendJudge.NoMemoryData);
            if (cycles.Count < cfg.ReloadMinCycles)
                return (r, VerdictStatus.NotEvaluated, $"只完成了 {cycles.Count} 次加载和关闭，至少需要 {cfg.ReloadMinCycles} 次才能判断。请加长时间。");

            r.Evaluated = true;
            var x = used.Select(c => (double)c.Cycle).ToList();
            double Slope(Func<ReloadCycleRecord, double> y) => StatsMath.TheilSenWithCi(x, used.Select(y).ToList()).Slope;
            var mem = used.Select(c => c.ClosedPrivateBytes / MiB).ToList();
            var fit = StatsMath.OlsWithNeweyWestHac(x, mem);
            var robust = StatsMath.TheilSenWithCi(x, mem);
            r.ResidueMiBPerCycle = fit.Slope;
            // With a dozen points the autocorrelation-robust error comes out too small, so the plain one is the floor.
            double widen = fit.HacSe > 0 ? Math.Max(1, fit.OlsSe / fit.HacSe) : 1;
            r.CiLowMiBPerCycle = fit.Slope - (fit.Slope - fit.HacCiLow) * widen;
            r.CiHighMiBPerCycle = fit.Slope + (fit.HacCiHigh - fit.Slope) * widen;
            // Pools that are still filling rise at first and then level off. A leak is just as steep in the second half.
            int half = used.Count / 2;
            double late = StatsMath.TheilSenWithCi(x.Skip(half).ToList(), mem.Skip(half).ToList()).Slope;
            r.ManagedMiBPerCycle = Slope(c => c.ClosedManagedBytes / MiB);
            r.HandlesPerCycle = Slope(c => c.ClosedHandles);
            r.GdiPerCycle = Slope(c => c.ClosedGdi);
            r.UserPerCycle = Slope(c => c.ClosedUser);

            string ci = $"[{r.CiLowMiBPerCycle:+0.00;-0.00;0.00}, {r.CiHighMiBPerCycle:+0.00;-0.00;0.00}]";
            double allowed = r.AllowedMiBPerCycle;
            string objects = string.Join("、", new[] { (Name: "系统句柄", V: r.HandlesPerCycle), (Name: "GDI 对象", V: r.GdiPerCycle), (Name: "USER 对象", V: r.UserPerCycle) }
                .Where(o => o.V >= 0.9).Select(o => $"{o.Name} {o.V:0.#} 个"));

            string status, reason;
            if (r.CiLowMiBPerCycle > allowed && robust.CiLow > allowed && late > allowed)
            {
                status = VerdictStatus.Yellow;
                reason = $"每加载、关闭一次，平均留下 {r.ResidueMiBPerCycle:0.00} MiB（95% 区间 {ci}），高于允许值 {allowed:0.##} MiB。";
                double managed = r.ManagedMiBPerCycle / r.ResidueMiBPerCycle;
                reason += managed >= 0.6 ? "主要是 C# 对象还被引用着。" : managed <= 0.2 ? "主要是 C++ 原生内存。" : "C# 对象和 C++ 原生内存都有。";
            }
            else if (r.CiHighMiBPerCycle < allowed && robust.CiLow <= allowed)
            {
                status = VerdictStatus.Green;
                reason = $"{cycles.Count} 次加载和关闭，每次平均留下 {r.ResidueMiBPerCycle:+0.00;-0.00;0.00} MiB（95% 区间 {ci}），低于允许值 {allowed:0.##} MiB。";
            }
            else if (r.CiLowMiBPerCycle > allowed && late <= allowed)
            {
                status = VerdictStatus.Inconclusive;
                reason = $"平均每次留下 {r.ResidueMiBPerCycle:0.00} MiB，但后半段已经不再增加，更像缓存还在填满。请增加次数再确认。";
            }
            else
            {
                status = VerdictStatus.Inconclusive;
                reason = $"每次平均留下 {r.ResidueMiBPerCycle:+0.00;-0.00;0.00} MiB，但 95% 区间 {ci} 跨过允许值 {allowed:0.##} MiB，还不能下结论。请增加次数。";
            }
            if (objects.Length > 0)
            {
                status = VerdictStatus.Yellow;
                reason = $"每加载、关闭一次，留下{objects}。" + reason;
            }
            return (r, status, reason);
        }

        /// <summary>Replaces the verdicts that make no sense when the project is closed every few runs.</summary>
        internal static void Apply(AnalysisSummary s, StressConfig cfg, List<ReloadCycleRecord> cycles)
        {
            var (report, status, reason) = Judge(cycles, cfg);
            s.Reload = report;
            s.IsFormalAcceptanceEligible = false;
            s.NextSteps.Clear();
            foreach (var v in s.Verdicts) v.Reason = v.Reason.Replace("预热后峰值", "峰值");
            s.Verdicts.RemoveAll(v => v.Dimension != "稳定性" && v.Dimension != "内存安全水位");
            s.Verdicts.Insert(0, new DimensionVerdict { Dimension = Dimension, Status = status, Reason = reason, Evidence = $"次数={cycles.Count}, 不计前 {report.SkippedCycles} 次" });

            bool broken = s.Verdicts.Any(v => v.Status == VerdictStatus.Red);
            if (broken)
            {
                s.OverallStatus = VerdictStatus.Red;
                s.OverallHeadline = s.FinalState == "WatchdogKilled" ? "运行超时或超限，被强制终止" : "反复加载时出现异常";
            }
            else
            {
                s.OverallStatus = status;
                s.OverallHeadline = status == VerdictStatus.Yellow ? "每次加载工程都会留下没释放的资源"
                    : status == VerdictStatus.Green ? "反复加载后内存能退干净"
                    : status == VerdictStatus.Inconclusive ? "证据不足，还不能判断反复加载是否有残留"
                    : reason == TrendJudge.NoMemoryData ? "没有采到内存数据，内存部分无法评价" : "加载次数太少，没有评价残留";
            }
            s.RecommendedExitCode = s.FinalState == "WatchdogKilled" ? ExitCodes.WatchdogKilled
                : s.FinalState == "Aborted" ? ExitCodes.UserAborted
                : broken ? ExitCodes.Fail
                : status == VerdictStatus.Yellow || status == VerdictStatus.Inconclusive ? (cfg.FailOnWarn ? ExitCodes.Fail : ExitCodes.Warn)
                : status == VerdictStatus.NotEvaluated && cfg.FailOnWarn ? ExitCodes.Fail : ExitCodes.Pass;
        }
    }
}
