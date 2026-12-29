using System;
using System.Collections.Generic;
using System.Linq;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>Growth per run with its error, from the probes of one trial.</summary>
    public sealed class GrowthRate
    {
        public double BytesPerRun;
        /// <summary>One standard error.</summary>
        public double StandardError;
        public double ManagedBytesPerRun;
        public double HandlesPerRun;

        /// <returns>null when there are too few points</returns>
        public static GrowthRate From(IReadOnlyList<GrowthProbe> probes)
        {
            if (probes == null || probes.Count < GrowthProbe.MinPoints || probes.Any(p => p.PrivateBytes <= 0)) return null;
            var x = probes.Select(p => (double)p.Iteration).ToList();
            StatsMath.RegressionResult Fit(Func<GrowthProbe, double> y) => StatsMath.OlsWithNeweyWestHac(x, probes.Select(y).ToList());
            var mem = Fit(p => p.PrivateBytes);
            double spread = Math.Sqrt(x.Sum(v => (v - x.Average()) * (v - x.Average())));
            if (spread <= 0) return null;
            return new GrowthRate
            {
                BytesPerRun = mem.Slope,
                // Windows hands out memory in 4 KiB pages: a perfectly smooth series is still not exact.
                StandardError = Math.Max(Math.Max(mem.HacSe, mem.OlsSe), 4096 / Math.Sqrt(12) / spread),
                ManagedBytesPerRun = Fit(p => p.ManagedLiveBytes).Slope,
                HandlesPerRun = Fit(p => p.HandleCount).Slope
            };
        }
    }
}
