using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace VdeStress.Common
{
    /// <summary>
    /// Bounded-memory per-tool timing accumulator. Keeps exact mean/min/max over unlimited iterations and a fixed-size
    /// deterministic reservoir sample per tool so P50/P95 stay accurate without growing memory over 8+ hour runs.
    /// </summary>
    public sealed class ToolTimingAccumulator
    {
        private sealed class Bucket
        {
            public string ToolPath;
            public string ToolType;
            public bool IsBlock;
            public int Invocations;
            public double SumTotalMs;
            public double SumProcessingMs;
            public double MinTotalMs = double.MaxValue;
            public double MaxTotalMs = double.MinValue;
            public double[] Reservoir;
            public int ReservoirCount;
            public uint RngState;
        }

        private readonly int _reservoirSize;
        private readonly Dictionary<string, Bucket> _buckets = new Dictionary<string, Bucket>(StringComparer.Ordinal);
        private readonly List<Bucket> _order = new List<Bucket>();

        public ToolTimingAccumulator(int reservoirSize = 1024)
        {
            _reservoirSize = Math.Max(16, reservoirSize);
        }

        public bool HasAny => _order.Count > 0;

        public void Record(string toolPath, string toolType, bool isBlock, double totalMs, double processingMs)
        {
            if (string.IsNullOrEmpty(toolPath)) return;
            if (double.IsNaN(totalMs) || double.IsInfinity(totalMs) || totalMs < 0) totalMs = 0;
            if (double.IsNaN(processingMs) || double.IsInfinity(processingMs) || processingMs < 0) processingMs = 0;

            if (!_buckets.TryGetValue(toolPath, out var b))
            {
                b = new Bucket
                {
                    ToolPath = toolPath,
                    ToolType = toolType ?? "",
                    IsBlock = isBlock,
                    Reservoir = new double[_reservoirSize],
                    RngState = (uint)(0x9E3779B9u ^ (uint)(_order.Count + 1) * 2654435761u)
                };
                _buckets[toolPath] = b;
                _order.Add(b);
            }

            b.Invocations++;
            b.SumTotalMs += totalMs;
            b.SumProcessingMs += processingMs;
            if (totalMs < b.MinTotalMs) b.MinTotalMs = totalMs;
            if (totalMs > b.MaxTotalMs) b.MaxTotalMs = totalMs;

            if (b.ReservoirCount < _reservoirSize)
            {
                b.Reservoir[b.ReservoirCount++] = totalMs;
            }
            else
            {
                // Deterministic xorshift32 Algorithm R reservoir sampling
                uint x = b.RngState;
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                b.RngState = x;
                int slot = (int)(x % (uint)b.Invocations);
                if (slot < _reservoirSize) b.Reservoir[slot] = totalMs;
            }
        }

        public List<ToolTimingStat> BuildStats(double meanRootRunMs = 0)
        {
            var result = new List<ToolTimingStat>(_order.Count);
            foreach (var b in _order)
            {
                if (b.Invocations <= 0) continue;
                var sample = new double[b.ReservoirCount];
                Array.Copy(b.Reservoir, sample, b.ReservoirCount);
                Array.Sort(sample);

                double meanTotal = b.SumTotalMs / b.Invocations;
                double meanProc = b.SumProcessingMs / b.Invocations;
                result.Add(new ToolTimingStat
                {
                    ToolPath = b.ToolPath,
                    ToolType = b.ToolType,
                    IsBlock = b.IsBlock,
                    Invocations = b.Invocations,
                    MeanTotalMs = meanTotal,
                    P50TotalMs = QuantileR7(sample, 0.50),
                    P95TotalMs = QuantileR7(sample, 0.95),
                    MinTotalMs = b.MinTotalMs == double.MaxValue ? 0 : b.MinTotalMs,
                    MaxTotalMs = b.MaxTotalMs == double.MinValue ? 0 : b.MaxTotalMs,
                    MeanProcessingMs = meanProc,
                    ShareOfRunPct = meanRootRunMs > 1e-6 ? Math.Min(100.0, 100.0 * meanTotal / meanRootRunMs) : 0.0
                });
            }
            return result.OrderByDescending(x => x.MeanTotalMs).ThenBy(x => x.ToolPath, StringComparer.Ordinal).ToList();
        }

        public void WriteCsv(string path, double meanRootRunMs = 0)
        {
            var stats = BuildStats(meanRootRunMs);
            WriteCsv(path, stats);
        }

        public static void WriteCsv(string path, IEnumerable<ToolTimingStat> stats)
        {
            var sb = new StringBuilder();
            sb.AppendLine("tool_path,tool_type,is_block,invocations,mean_total_ms,p50_total_ms,p95_total_ms,min_total_ms,max_total_ms,mean_processing_ms,share_of_run_pct");
            foreach (var t in stats)
            {
                sb.AppendLine(string.Join(",",
                    Utilities.CsvEscape(t.ToolPath),
                    Utilities.CsvEscape(t.ToolType),
                    t.IsBlock ? "1" : "0",
                    t.Invocations.ToString(CultureInfo.InvariantCulture),
                    t.MeanTotalMs.ToString("F4", CultureInfo.InvariantCulture),
                    t.P50TotalMs.ToString("F4", CultureInfo.InvariantCulture),
                    t.P95TotalMs.ToString("F4", CultureInfo.InvariantCulture),
                    t.MinTotalMs.ToString("F4", CultureInfo.InvariantCulture),
                    t.MaxTotalMs.ToString("F4", CultureInfo.InvariantCulture),
                    t.MeanProcessingMs.ToString("F4", CultureInfo.InvariantCulture),
                    t.ShareOfRunPct.ToString("F2", CultureInfo.InvariantCulture)));
            }
            Utilities.WriteTextAtomic(path, sb.ToString());
        }

        public static List<ToolTimingStat> ReadCsv(string path)
        {
            var list = new List<ToolTimingStat>();
            if (!File.Exists(path)) return list;
            using (var sr = new StreamReader(path, Encoding.UTF8))
            {
                string header = sr.ReadLine();
                if (header == null) return list;
                var cols = Utilities.ParseCsvLine(header);
                var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < cols.Count; i++) map[cols[i].Trim()] = i;

                string Col(List<string> f, string name) => map.TryGetValue(name, out int idx) && idx < f.Count ? f[idx] : "";
                int I(string s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
                double D(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0.0;

                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var f = Utilities.ParseCsvLine(line);
                    string tp = Col(f, "tool_path");
                    if (string.IsNullOrEmpty(tp)) continue;
                    string blk = Col(f, "is_block");
                    list.Add(new ToolTimingStat
                    {
                        ToolPath = tp,
                        ToolType = Col(f, "tool_type"),
                        IsBlock = blk == "1" || blk.Equals("true", StringComparison.OrdinalIgnoreCase),
                        Invocations = I(Col(f, "invocations")),
                        MeanTotalMs = D(Col(f, "mean_total_ms")),
                        P50TotalMs = D(Col(f, "p50_total_ms")),
                        P95TotalMs = D(Col(f, "p95_total_ms")),
                        MinTotalMs = D(Col(f, "min_total_ms")),
                        MaxTotalMs = D(Col(f, "max_total_ms")),
                        MeanProcessingMs = D(Col(f, "mean_processing_ms")),
                        ShareOfRunPct = D(Col(f, "share_of_run_pct"))
                    });
                }
            }
            return list;
        }

        private static double QuantileR7(double[] sorted, double p)
        {
            if (sorted == null || sorted.Length == 0) return 0.0;
            if (sorted.Length == 1) return sorted[0];
            double h = Math.Max(0.0, Math.Min(1.0, p)) * (sorted.Length - 1);
            int lo = (int)Math.Floor(h);
            int hi = Math.Min(sorted.Length - 1, lo + 1);
            return sorted[lo] + (h - lo) * (sorted[hi] - sorted[lo]);
        }
    }
}
