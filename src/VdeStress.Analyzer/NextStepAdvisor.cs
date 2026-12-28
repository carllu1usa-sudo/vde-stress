using System;
using System.Collections.Generic;
using System.Linq;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>Turns verdicts into concrete follow-up runs, so nobody has to work out mode and duration from prose.</summary>
    public static class NextStepAdvisor
    {
        public static List<NextStep> Suggest(AnalysisSummary s, StressConfig cfg)
        {
            var steps = new List<NextStep>();
            string trend = Status(s, "内存增长趋势");
            bool interrupted = s.FinalState == "Failed" || s.FinalState == "WatchdogKilled" || s.TotalRuns == 0 || s.SteadyMaxPrivateMiB <= 0;
            if (interrupted) return steps; // fix the crash, hang or missing counter first; a longer run answers nothing

            if (s.IsFormalAcceptanceEligible && (trend == VerdictStatus.Inconclusive || trend == VerdictStatus.NotEvaluated))
            {
                double hours = Math.Max(5.0, s.SuggestedDurationHours ?? 5.0);
                steps.Add(new NextStep
                {
                    Title = $"再跑 {hours:0} 小时标准压测",
                    Why = trend == VerdictStatus.Inconclusive ? "拉长时间，让增长区间收窄到能下结论。" : "这次太短，没有评价内存是否增长。",
                    Mode = "run",
                    DurationSeconds = (int)(hours * 3600),
                    WarmupSeconds = 1200,
                    WindowSeconds = 300
                });
            }

            bool growing = trend == VerdictStatus.Yellow || trend == VerdictStatus.Red
                || (s.AttributionLayers?.Breakdown?.NetPrivateGrowthSinceWarmupMiB >= TrendJudge.ShortRunGrowthFloorMiB && !s.IsFormalAcceptanceEligible);
            bool located = s.AttributionEvidenceLevel == AttributionEvidence.Located;
            if (growing && !located)
            {
                bool triedDiagnose = cfg.Mode.Equals("diagnose", StringComparison.OrdinalIgnoreCase);
                if (!triedDiagnose && s.ToolBisect == null)
                {
                    steps.Add(new NextStep
                    {
                        Title = "运行 30 分钟追因",
                        Why = "内存在涨，但只知道属于哪一类。追因会给出具体的 C# 类型或 C++ 调用栈（C++ 部分需要管理员权限）。",
                        Mode = "diagnose",
                        DurationSeconds = 1800,
                        WarmupSeconds = 300,
                        WindowSeconds = 120
                    });
                }
                if (s.ToolBisect == null)
                {
                    steps.Add(new NextStep
                    {
                        Title = "定位到具体工具",
                        Why = "逐组禁用视觉工具，找出是哪个工具在涨。",
                        Mode = "bisect",
                        DurationSeconds = 300,
                        WarmupSeconds = 60,
                        WindowSeconds = 30
                    });
                }
            }
            return steps;
        }

        private static string Status(AnalysisSummary s, string dim) =>
            s.Verdicts.FirstOrDefault(v => v.Dimension == dim)?.Status ?? "";
    }
}
