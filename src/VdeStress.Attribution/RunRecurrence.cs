using System;

namespace VdeStress.Attribution
{
    /// <summary>How regularly one allocation site leaves memory behind.</summary>
    public sealed class RunRecurrence
    {
        /// <summary>With fewer runs "regularly" has no meaning.</summary>
        public const int MinRuns = 20;

        public int MeasuredRuns;
        public int RunsWithResidue;
        /// <summary>Out of ten equal parts of the measurement, those that left something.</summary>
        public int TenthsWithResidue;
        public bool OnlyLastRuns;

        public bool Known => MeasuredRuns >= MinRuns;
        /// <summary>From beginning to end, whether in every run or in every tenth.</summary>
        public bool Persistent => Known && TenthsWithResidue >= 9;

        public string Describe()
        {
            double share = (double)RunsWithResidue / MeasuredRuns;
            if (Persistent)
                return share >= 0.9 ? "几乎每轮都留下，符合泄漏" : $"从头到尾持续出现，约每 {Math.Max(2, Math.Round(1 / share)):0} 轮一次，符合泄漏";
            if (OnlyLastRuns) return "只有最后几轮的还在，多半是会轮换的缓存";
            return $"只集中在 {RunsWithResidue} 轮里，多半是缓存或一次性初始化";
        }
    }
}
