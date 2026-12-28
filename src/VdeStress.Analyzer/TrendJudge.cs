using System;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>
    /// Four-way decision on memory growth. "No significant growth found" is not the same claim as "growth is small":
    /// a pass requires the whole 95% interval to lie BELOW the allowed growth A, a failure requires it to lie ABOVE.
    /// Anything straddling A is inconclusive, and a run that is too short is not judged at all.
    /// </summary>
    public static class TrendJudge
    {
        /// <summary>Floor growth that a run too short for a slope still has to flag.</summary>
        public const double ShortRunGrowthFloorMiB = 4.0;
        private const double MinSpanFor24hProjectionS = 3600.0;

        /// <summary>A live process never has zero private bytes, so zero means the counter could not be read.</summary>
        public const string NoMemoryData = "没有采到内存数据。";

        public static string WhyNotEvaluated(AnalysisSummary s, StressConfig cfg)
        {
            if (s.SteadyMaxPrivateMiB <= 0) return NoMemoryData;
            if (s.ValidTroughWindows >= cfg.TrendMinWindows && s.SteadySpanSeconds >= cfg.TrendMinSpanSeconds) return "";
            return $"预热后只有 {FormatSpan(s.SteadySpanSeconds)}、{s.ValidTroughWindows} 个有效窗口（至少需要 {FormatSpan(cfg.TrendMinSpanSeconds)}、{cfg.TrendMinWindows} 个），不足以计算可信的增长速度。";
        }

        public static (string Status, string Reason) Judge(AnalysisSummary s, StressConfig cfg, double hardLimitMiB)
        {
            double allowed = cfg.SlopeYellowMiBPerHour;
            s.AllowedGrowthMiBPerHour = allowed;
            s.TrendNotEvaluatedReason = WhyNotEvaluated(s, cfg);
            s.TrendEvaluated = s.TrendNotEvaluatedReason.Length == 0;

            if (!s.TrendEvaluated)
            {
                double floorGrowth = s.AttributionLayers?.Breakdown?.NetPrivateGrowthSinceWarmupMiB ?? 0.0;
                double notable = Math.Max(ShortRunGrowthFloorMiB, s.SteadyP50PrivateMiB * cfg.PlateauYellowPct / 100.0);
                s.SuggestedDurationHours = 5.0;
                if (floorGrowth >= notable)
                    return (VerdictStatus.Inconclusive,
                        $"运行太短，算不出增长速度；但预热后内存底盘已净增 {floorGrowth:F1} MiB，可能是泄漏，也可能是缓存还没填满，需要更长的运行来区分。");
                return (VerdictStatus.NotEvaluated, s.TrendNotEvaluatedReason);
            }

            double lo = s.HacCiLowMiBPerHour, hi = s.HacCiHighMiBPerHour, slope = s.HacSlopeMiBPerHour;
            string ci = $"[{lo:+0.00;-0.00;0.00}, {hi:+0.00;-0.00;0.00}]";

            if (lo > allowed)
            {
                bool plateauRed = s.EarlyLatePlateauComparable && s.EarlyLateDeltaPct >= cfg.PlateauRedPct && s.EarlyLateDeltaMiB >= 4.0;
                bool oom24h = s.SteadySpanSeconds >= MinSpanFor24hProjectionS && s.SteadyP50PrivateMiB + slope * 24.0 >= hardLimitMiB;
                string basis = $"增长速度 {slope:+0.00} MiB/时，95% 区间 {ci} 整体高于允许值 {allowed:0.##} MiB/时";
                if (plateauRed)
                    return (VerdictStatus.Red, $"{basis}；末段比初段高 {s.EarlyLateDeltaMiB:F1} MiB（{s.EarlyLateDeltaPct:+0.00}%），超过红线 {cfg.PlateauRedPct:0.##}%。");
                if (oom24h)
                    return (VerdictStatus.Red, $"{basis}；按此速度 24 小时内会触及内存上限 {hardLimitMiB / 1024.0:F1} GiB。");
                return (VerdictStatus.Yellow, $"{basis}。");
            }

            if (hi < allowed)
            {
                // A second estimator that is immune to single odd windows must not flatly contradict a pass.
                if (s.TheilSenCiLowMiBPerHour > allowed)
                {
                    s.SuggestedDurationHours = SuggestHours(s, allowed);
                    return (VerdictStatus.Inconclusive, $"两种统计方法结论相反：主口径区间 {ci} 低于允许值，稳健斜率（Theil-Sen）却高于允许值。内存可能是台阶式变化，不宜判通过。");
                }
                return (VerdictStatus.Green, $"增长速度 95% 区间 {ci} MiB/时，整体低于允许值 {allowed:0.##} MiB/时。");
            }

            s.SuggestedDurationHours = SuggestHours(s, allowed);
            return (VerdictStatus.Inconclusive,
                $"增长速度 {slope:+0.00;-0.00;0.00} MiB/时，95% 区间 {ci} 跨过允许值 {allowed:0.##} MiB/时：既不能说在泄漏，也不能说没有。");
        }

        /// <summary>
        /// Slope error shrinks roughly with T^-1.5, so solve for the run length whose half-width clears the distance
        /// between the current estimate and A. Capped at 24 h: beyond that the estimate itself is meaningless.
        /// </summary>
        private static double SuggestHours(AnalysisSummary s, double allowed)
        {
            double spanH = Math.Max(1.0 / 3.0, s.SteadySpanSeconds / 3600.0);
            double half = (s.HacCiHighMiBPerHour - s.HacCiLowMiBPerHour) / 2.0;
            double gap = Math.Max(allowed * 0.5, Math.Abs(s.HacSlopeMiBPerHour - allowed));
            double need = spanH * Math.Pow(Math.Max(1.0, half / gap), 2.0 / 3.0) * 1.2;
            return Math.Min(24.0, Math.Max(Math.Ceiling(spanH + 1.0), Math.Ceiling(need)));
        }

        private static string FormatSpan(double sec)
        {
            if (sec < 120) return $"{sec:F0} 秒";
            if (sec < 7200) return $"{sec / 60.0:F0} 分钟";
            return $"{sec / 3600.0:F1} 小时";
        }
    }
}
