using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>
    /// What do repeated runs of a project that is known to be good look like on this machine? The spread between them shows
    /// how small a growth the standard test can judge here, and which allowed value a good project will pass.
    /// </summary>
    public sealed class NoiseCalibration
    {
        public const int MinRuns = 3;

        public string Project { get; private set; }
        public int Runs { get; private set; }
        public double MeanSlope { get; private set; }
        public double Spread { get; private set; }
        public double HalfInterval { get; private set; }
        public double Allowed { get; private set; }
        public int Passed { get; private set; }
        public int Alarms { get; private set; }
        public double SuggestedAllowed { get; private set; }

        /// <param name="runs">Standard runs of one project whose growth was evaluated</param>
        public static NoiseCalibration From(string project, IReadOnlyList<AnalysisSummary> runs)
        {
            var slopes = runs.Select(r => r.HacSlopeMiBPerHour).ToList();
            var c = new NoiseCalibration
            {
                Project = project,
                Runs = runs.Count,
                MeanSlope = StatsMath.Mean(slopes),
                Spread = StatsMath.StdDev(slopes),
                HalfInterval = StatsMath.Mean(runs.Select(r => (r.HacCiHighMiBPerHour - r.HacCiLowMiBPerHour) / 2).ToList()),
                Allowed = runs[0].AllowedGrowthMiBPerHour,
                Passed = runs.Count(r => r.HacCiHighMiBPerHour < r.AllowedGrowthMiBPerHour),
                Alarms = runs.Count(r => r.HacCiLowMiBPerHour > r.AllowedGrowthMiBPerHour)
            };
            // The whole interval of nearly every repetition has to fit below the allowed value.
            double need = Math.Max(0, c.MeanSlope) + 2 * c.Spread + c.HalfInterval;
            c.SuggestedAllowed = Math.Max(0.5, Math.Ceiling(need * 2) / 2);
            return c;
        }

        /// <summary>Reads every standard run below a folder, grouped by project.</summary>
        public static List<(string Project, List<AnalysisSummary> Runs, int NotEvaluated)> Collect(string root)
        {
            var groups = new SortedDictionary<string, (List<AnalysisSummary> Runs, int Skipped)>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in Directory.GetDirectories(root))
            {
                string summary = Path.Combine(dir, "analysis", "summary.json"), config = Path.Combine(dir, "resolved-config.json");
                if (!File.Exists(summary) || !File.Exists(config)) continue;
                AnalysisSummary s;
                StressConfig cfg;
                try
                {
                    s = Utilities.FromJson<AnalysisSummary>(File.ReadAllText(summary, Encoding.UTF8));
                    cfg = Utilities.FromJson<StressConfig>(File.ReadAllText(config, Encoding.UTF8));
                }
                catch (Newtonsoft.Json.JsonException) { continue; }
                if (s == null || cfg == null || !string.Equals(s.Mode, "formal", StringComparison.OrdinalIgnoreCase)) continue;
                string project = cfg.TargetKind == "mock" ? "模拟工程" : cfg.ProjectPath;
                if (!groups.TryGetValue(project, out var g)) g = (new List<AnalysisSummary>(), 0);
                if (s.TrendEvaluated) g.Runs.Add(s); else g.Skipped++;
                groups[project] = g;
            }
            return groups.Select(g => (g.Key, g.Value.Runs, g.Value.Skipped)).ToList();
        }

        public string Describe()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{Project}：{Runs} 次标准压测");
            sb.AppendLine($"  增长速度平均 {MeanSlope:+0.00;-0.00;0.00} MiB/时，各次之间相差（标准差）{Spread:0.00}，单次区间半宽平均 {HalfInterval:0.00}");
            sb.AppendLine($"  按当前允许值 {Allowed:0.##}：{Passed} 次通过，{Alarms} 次报增长，{Runs - Passed - Alarms} 次证据不足");
            sb.Append($"  如果这个工程确实没有泄漏，建议允许值设为 {SuggestedAllowed:0.#} MiB/时（--allowed-growth）");
            if (MeanSlope - 2 * Spread / Math.Sqrt(Runs) > 0.2) sb.Append("\n  注意：各次都在增长，它可能并不是没有泄漏的工程，不适合用来标定");
            if (Runs < 5) sb.Append("\n  次数偏少，建议至少 5 次");
            return sb.ToString();
        }
    }
}
