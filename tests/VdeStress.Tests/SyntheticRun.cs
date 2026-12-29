using System;
using System.Globalization;
using System.IO;
using System.Text;
using VdeStress.Analyzer;
using VdeStress.Common;

namespace VdeStress.Tests
{
    /// <summary>Writes a run directory exactly as the Host and Sampler would, with a known injected truth.</summary>
    internal sealed class SyntheticRun : IDisposable
    {
        private static readonly CultureInfo I = CultureInfo.InvariantCulture;
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "vdes-test-" + Guid.NewGuid().ToString("N"));
        public StressConfig Config { get; } = new StressConfig { TargetKind = "mock", RunLabel = "synthetic" };
        public double Hours = 5;
        public double LeakMiBPerHour;
        public double NoiseMiB = 1.0;
        public double SawtoothMiB = 100;
        public int Seed = 1;
        public double SawtoothPeriodS = 120;
        /// <summary>Relative spread of the time between collections; real collectors do not run like a clock.</summary>
        public double SawtoothJitter;
        public bool ReportCollections;
        /// <summary>Extra memory held during warm-up and released by the aligning collection at MeasurementStart.BaselineIteration.</summary>
        public MeasurementStart Start;
        public double WarmupExcessMiB;
        public string FinalState = "Completed";
        public bool NoMemoryCounter;
        public string GpuCell = "";
        public Func<int, double> LatencyMs = _ => 950;
        public bool LegacyGpuColumns;
        public AttributionLayersReport Layers;
        public ManagedHeapDiffReport Managed;
        public ToolBisectReport Bisect;
        public string VmDiffCsv;

        public static LayerCheckpoint Cp(string stage, double priv, double managed, double clr, bool gc = false) => new LayerCheckpoint
        {
            Stage = stage,
            PrivateBytes = (long)(priv * 1048576),
            ManagedLiveBytes = (long)(managed * 1048576),
            ClrCommittedBytes = (long)(clr * 1048576),
            ForcedGc = gc,
            HandleCount = 1000
        };

        public (AnalysisSummary S, string Html) Analyze()
        {
            Write();
            var (s, troughs, raw) = OfflineAnalyzer.AnalyzeRunDirectory(Dir);
            ReportGenerator.GenerateAll(Dir, s, troughs, raw);
            return (s, File.ReadAllText(Path.Combine(Dir, "analysis", "report.html")));
        }

        public void Write()
        {
            string data = Path.Combine(Dir, Config.Mode == "formal" ? "formal" : "attribution");
            string attr = Path.Combine(Dir, "attribution");
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(attr);
            int n = (int)(Hours * 3600);
            Config.DurationSeconds = n;
            Utilities.WriteJsonAtomic(Path.Combine(Dir, "resolved-config.json"), Config);
            Utilities.WriteJsonAtomic(Path.Combine(data, "session-summary.json"), new SessionSummary
            {
                Mode = Config.Mode, FinalState = FinalState, ActualRunWallSeconds = n, TotalIterations = n,
                WatchdogTriggerReason = FinalState == "WatchdogKilled" ? "单轮执行超时" : ""
            });
            if (Start != null) Utilities.WriteJsonAtomic(Path.Combine(data, MeasurementStart.FileName), Start);
            if (Layers != null) Utilities.WriteJsonAtomic(Path.Combine(attr, "attribution-layers.json"), Layers);
            if (Managed != null) Utilities.WriteJsonAtomic(Path.Combine(attr, "managed-heap-diff.json"), Managed);
            if (Bisect != null) Utilities.WriteJsonAtomic(Path.Combine(attr, "tool-bisect-report.json"), Bisect);
            if (VmDiffCsv != null) File.WriteAllText(Path.Combine(attr, "vm-regions-diff.csv"), VmDiffCsv);

            var rng = new Random(Seed);
            double G() => Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
            var res = new StringBuilder("sample,ts_utc,elapsed_s,pid,private_bytes,working_set_bytes,handle_count,gpu_dedicated_mb,"
                + (LegacyGpuColumns ? "gpu_util_pct," : "") + (ReportCollections ? "gen2_count," : "") + "state,iteration,alive\n");
            double period = SawtoothPeriodS, since = rng.NextDouble() * period;
            int collections = 0;
            for (int t = 0; t < n; t++)
            {
                double mb = 2700 + SawtoothMiB * since / SawtoothPeriodS + LeakMiBPerHour * t / 3600.0 + NoiseMiB * G();
                if (Start != null && t + 1 <= Start.BaselineIteration) mb += WarmupExcessMiB;
                if (++since >= period) { since -= period; collections++; period = SawtoothPeriodS * (1 + SawtoothJitter * (2 * rng.NextDouble() - 1)); }
                if (NoMemoryCounter) mb = 0;
                res.Append(string.Join(",", t + 1, "", (60 + t).ToString("F1", I), 1, (long)(mb * 1048576), (long)(mb * 0.8 * 1048576), 1000, GpuCell));
                res.Append(LegacyGpuColumns ? ",0.0" : "").Append(ReportCollections ? "," + collections : "").Append(",Running,").Append(t + 1).Append(",1\n");
            }
            File.WriteAllText(Path.Combine(data, "resources.csv"), res.ToString());

            var runs = new StringBuilder("seq,start_utc,end_utc,qpc_start_ticks,qpc_end_ticks,elapsed_ms,extraction_ms,outcome,root_status,message,nodes_total,nodes_nonaccept,status_changed,scalar_tracked,scalar_changed,max_abs_diff,scalar_hash,status_hash,error\n");
            for (int t = 0; t < n; t++)
                runs.Append(t + 1).Append(",,,0,0,").Append((LatencyMs(t) * (1 + 0.005 * G())).ToString("F2", I)).Append(",0.2,OK,Accept,,16,0,0,18,0,0,a,b,\n");
            File.WriteAllText(Path.Combine(data, "runs.csv"), runs.ToString());
        }

        public void Dispose()
        {
            try { Directory.Delete(Dir, true); } catch { }
        }
    }

    internal static class SummaryExtensions
    {
        public static string Verdict(this AnalysisSummary s, string dim) => s.Verdicts.Find(v => v.Dimension == dim).Status;
        public static string Trend(this AnalysisSummary s) => s.Verdict("内存增长趋势");
        public static string Attribution(this AnalysisSummary s) => s.Verdict("内存增长归因");
    }
}
