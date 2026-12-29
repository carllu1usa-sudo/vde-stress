using System;
using System.Collections.Generic;

namespace VdeStress.Common
{
    /// <summary>Memory right after a forced collection, taken many times during one trial of the tool search.</summary>
    public class GrowthProbe
    {
        public const string FileName = "growth-probes.json";
        /// <summary>Fewer points give no usable error estimate.</summary>
        public const int MinPoints = 8;
        /// <summary>Each point costs a full collection, so a trial takes this many at most.</summary>
        public const int MaxPoints = 20;
        private const int MinRunsBetween = 5;

        public int Iteration { get; set; }
        public long PrivateBytes { get; set; }
        public long ManagedLiveBytes { get; set; }
        public int HandleCount { get; set; }

        /// <summary>Spreads the points evenly over what is left of the trial, by runs or by time, whichever limits it.</summary>
        public static bool IsDue(int runsSinceLast, double secondsSinceLast, int measuredRuns, double measuredSeconds)
        {
            if (runsSinceLast < MinRunsBetween) return false;
            bool byRuns = measuredRuns > 0 && runsSinceLast >= (double)measuredRuns / MaxPoints;
            bool byTime = measuredSeconds > 0 && secondsSinceLast >= measuredSeconds / MaxPoints;
            return byRuns || byTime;
        }
    }
}
