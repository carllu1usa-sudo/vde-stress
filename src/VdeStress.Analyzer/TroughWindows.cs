using System;
using System.Collections.Generic;
using System.Linq;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>
    /// Turns the memory curve into one floor value per time window.
    ///
    /// Memory saws up and down with the garbage collector, and only its floor tells whether something leaks. If the Host
    /// reported when a full collection happened, the floor is read right after those collections. Otherwise it is the
    /// lowest 5% of the window, which is wrong whenever a window ends before the next collection came.
    /// </summary>
    public static class TroughWindows
    {
        private const double AfterCollectionS = 10.0; // finalizers release native memory a little later
        private const double MinCoverage = 0.8;

        public sealed class Result
        {
            public List<WindowTroughRecord> Windows = new List<WindowTroughRecord>();
            public double WindowSeconds;
            public bool AlignedToCollections;
        }

        public static Result Build(IReadOnlyList<ResourceSample> samples, double windowS, double minTailRatio, int minWindows)
        {
            var floors = CollectionFloors(samples);
            if (floors.Count >= minWindows)
            {
                double gap = StatsMath.Median(floors.Skip(1).Zip(floors, (b, a) => b.T - a.T).ToList());
                double wide = Math.Max(windowS, gap * 1.2);
                var aligned = Cut(samples, floors, wide, minTailRatio);
                int full = aligned.Count(w => !w.DroppedAsShortTail);
                var used = aligned.Where(w => w.GcFloorMiB.HasValue).ToList();
                if (used.Count(w => !w.DroppedAsShortTail) >= Math.Max(minWindows, full * MinCoverage))
                {
                    for (int i = 0; i < used.Count; i++) used[i].WindowIndex = i + 1;
                    return new Result { Windows = used, WindowSeconds = wide, AlignedToCollections = true };
                }
            }
            return new Result { Windows = Cut(samples, null, windowS, minTailRatio), WindowSeconds = windowS };
        }

        /// <summary>Lowest reading around each full collection. Empty when the Host did not report collections.</summary>
        internal static List<(double T, double MiB)> CollectionFloors(IReadOnlyList<ResourceSample> s)
        {
            var list = new List<(double, double)>();
            for (int i = 1; i < s.Count; i++)
            {
                if (s[i].Gen2Count == null || s[i - 1].Gen2Count == null || s[i].Gen2Count <= s[i - 1].Gen2Count) continue;
                // The count is published at the next iteration boundary, so the sample before may already be the floor.
                long low = Math.Min(s[i - 1].PrivateBytes, s[i].PrivateBytes);
                for (int k = i + 1; k < s.Count && s[k].Gen2Count == s[i].Gen2Count && s[k].ElapsedSeconds - s[i].ElapsedSeconds <= AfterCollectionS; k++)
                    low = Math.Min(low, s[k].PrivateBytes);
                list.Add((s[i].ElapsedSeconds, low / 1048576.0));
            }
            return list;
        }

        private static List<WindowTroughRecord> Cut(IReadOnlyList<ResourceSample> samples, List<(double T, double MiB)> floors, double winS, double minTailRatio)
        {
            var list = new List<WindowTroughRecord>();
            double t0 = samples[0].ElapsedSeconds, end = samples[samples.Count - 1].ElapsedSeconds;
            int i = 0, f = 0;
            for (int n = 0; t0 + n * winS < end; n++)
            {
                double a = t0 + n * winS, b = a + winS, stop = Math.Min(end, b);
                var v = new List<double>();
                for (; i < samples.Count && samples[i].ElapsedSeconds < b; i++) v.Add(samples[i].PrivateBytes / 1048576.0);
                var own = new List<(double T, double MiB)>();
                for (; floors != null && f < floors.Count && floors[f].T < b; f++) own.Add(floors[f]);
                if (v.Count == 0) continue;
                v.Sort();
                list.Add(new WindowTroughRecord
                {
                    WindowIndex = list.Count + 1,
                    StartElapsedS = a,
                    EndElapsedS = stop,
                    // An averaged floor belongs to the average time of its collections, not to the middle of the window.
                    CenterHours = ((own.Count > 0 ? own.Average(x => x.T) : (a + stop) * 0.5) - t0) / 3600.0,
                    SampleCount = v.Count,
                    DroppedAsShortTail = stop - a < winS * minTailRatio,
                    PrivateP05MiB = StatsMath.PercentileLinearR7(v, 0.05),
                    PrivateP01MiB = StatsMath.PercentileLinearR7(v, 0.01),
                    PrivateMinMiB = v[0],
                    PrivateP50MiB = StatsMath.PercentileLinearR7(v, 0.50),
                    GcFloorMiB = own.Count > 0 ? own.Average(x => x.MiB) : (double?)null
                });
            }
            return list;
        }
    }
}
