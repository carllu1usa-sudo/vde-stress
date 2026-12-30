using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    public class LoadedRunData
    {
        public StressConfig Config { get; set; } = new StressConfig();
        public EnvironmentManifest Environment { get; set; }
        public ProjectHashManifest Hashes { get; set; }
        public SessionSummary Session { get; set; } = new SessionSummary();
        public BaselineSnapshot Baseline { get; set; }
        public MeasurementStart MeasurementStart { get; set; } // null for runs recorded before the aligned baseline existed
        public List<RunRecord> Runs { get; set; } = new List<RunRecord>();
        public List<ResourceSample> Resources { get; set; } = new List<ResourceSample>();
        public List<OutputDiffRecord> Diffs { get; set; } = new List<OutputDiffRecord>();
        public AttributionLayersReport AttributionLayers { get; set; }
        public List<VmRegionDiffRecord> VmRegionDiffs { get; set; } = new List<VmRegionDiffRecord>();
        public List<HandleTypeDiffRecord> HandleTypeDiffs { get; set; } = new List<HandleTypeDiffRecord>();
        public ManagedHeapDiffReport ManagedHeapDiff { get; set; }
        public NativeAllocTopReport NativeAllocTop { get; set; }
        public ToolTimelineAttributionReport ToolTimeline { get; set; }
        public ToolBisectReport ToolBisect { get; set; }
        public List<ReloadCycleRecord> ReloadCycles { get; set; } = new List<ReloadCycleRecord>();
        public List<ToolTimingStat> ToolTimings { get; set; } = new List<ToolTimingStat>();
        public DisplayRunMetrics DisplayMetrics { get; set; }
        public bool IsLegacyLayout { get; set; }
    }

    public static class OfflineAnalyzer
    {
        private const double MiB = 1024.0 * 1024.0;

        public static (AnalysisSummary Summary, List<WindowTroughRecord> Troughs, LoadedRunData Raw) AnalyzeRunDirectory(
            string runDir,
            double? overrideTolerance = null,
            double? overrideSlowMs = null,
            int? overrideWarmupSeconds = null,
            int? overrideTroughWindowSeconds = null,
            bool? overrideStrictChildException = null)
        {
            var raw = LoadRunDirectory(runDir);
            var cfg = raw.Config;
            if (overrideTolerance.HasValue) cfg.ScalarTolerance = overrideTolerance.Value;
            if (overrideSlowMs.HasValue) cfg.SlowFixedThresholdMs = overrideSlowMs.Value;
            if (overrideWarmupSeconds.HasValue) cfg.WarmupSeconds = overrideWarmupSeconds.Value;
            if (overrideTroughWindowSeconds.HasValue) cfg.TroughWindowSeconds = overrideTroughWindowSeconds.Value;
            if (overrideStrictChildException.HasValue) cfg.StrictChildExceptionWhenAccept = overrideStrictChildException.Value;

            bool isFormal = cfg.Mode.Equals("formal", StringComparison.OrdinalIgnoreCase);

            var summary = new AnalysisSummary
            {
                GeneratedUtc = DateTime.UtcNow.ToString("o"),
                RunDir = Path.GetFullPath(runDir),
                Mode = cfg.Mode,
                IsFormalAcceptanceEligible = isFormal,
                FinalState = string.IsNullOrEmpty(raw.Session.FinalState) ? "Unknown" : raw.Session.FinalState,
                ScalarToleranceUsed = cfg.ScalarTolerance,
                AttributionLayers = raw.AttributionLayers,
                VmRegionDiffs = raw.VmRegionDiffs,
                HandleTypeDiffs = raw.HandleTypeDiffs,
                ManagedHeapDiff = raw.ManagedHeapDiff,
                NativeAllocTop = raw.NativeAllocTop,
                ToolTimelineAttribution = raw.ToolTimeline,
                ToolBisect = raw.ToolBisect,
                DisplayMetrics = raw.DisplayMetrics
            };

            if (raw.IsLegacyLayout)
                summary.NotesAndLimitations.Add("通过 v1.0 兼容适配层读取历史目录布局（根目录 runs.csv/resources.csv）。");
            if (cfg.Mode.Equals("reload", StringComparison.OrdinalIgnoreCase))
                summary.NotesAndLimitations.Add("工程每跑几轮就关闭一次，所以这次运行不评价长时间泄漏、耗时和结果一致性。这些请用标准压测。");
            else if (!isFormal)
                summary.NotesAndLimitations.Add($"当前运行模式为 [{cfg.Mode}]（诊断/归因模式），结果已与正式验收隔离，不得作为正式性能/吞吐验收依据。");

            // ===== 1. Stability & Run Counts =====
            summary.TotalRuns = raw.Runs.Count;
            bool IsAcceptWithChildWarn(RunRecord r) =>
                r.Outcome == "AcceptWithWarn" ||
                (r.Outcome == "ToolException" && r.RootStatus.Equals("Accept", StringComparison.OrdinalIgnoreCase) && r.NodesNonAccept == 0);

            int acceptWarnCount = raw.Runs.Count(IsAcceptWithChildWarn);
            summary.AcceptWithChildExceptionRuns = acceptWarnCount;
            summary.RejectRuns = raw.Runs.Count(r => r.Outcome == "Reject");
            if (cfg.StrictChildExceptionWhenAccept)
            {
                summary.AcceptRuns = raw.Runs.Count(r => r.Outcome == "OK");
                summary.ValidRuns = summary.AcceptRuns + summary.RejectRuns;
                summary.ExceptionRuns = raw.Runs.Count(r => r.Outcome != "OK" && r.Outcome != "Reject");
            }
            else
            {
                summary.AcceptRuns = raw.Runs.Count(r => r.Outcome == "OK" || IsAcceptWithChildWarn(r));
                summary.ValidRuns = summary.AcceptRuns + summary.RejectRuns;
                summary.ExceptionRuns = raw.Runs.Count(r => r.Outcome != "OK" && r.Outcome != "Reject" && !IsAcceptWithChildWarn(r));
            }
            summary.CompletionRatePct = summary.TotalRuns > 0 ? 100.0 * summary.ValidRuns / summary.TotalRuns : 0.0;

            double wallS = raw.Session.ActualRunWallSeconds;
            if (wallS <= 0 && raw.Resources.Count >= 2)
                wallS = raw.Resources[raw.Resources.Count - 1].ElapsedSeconds - raw.Resources[0].ElapsedSeconds;
            if (wallS <= 0 && raw.Runs.Count > 0)
                wallS = raw.Runs.Sum(r => r.ElapsedMs) / 1000.0;
            summary.ActualDurationSeconds = wallS;

            // Sampler coverage
            if (raw.Resources.Count >= 2)
            {
                double maxGap = 0;
                for (int i = 1; i < raw.Resources.Count; i++)
                {
                    double g = raw.Resources[i].ElapsedSeconds - raw.Resources[i - 1].ElapsedSeconds;
                    if (g > maxGap) maxGap = g;
                }
                summary.MaxSamplerGapSeconds = maxGap;
                double expectedSamples = Math.Max(1.0, wallS / Math.Max(0.2, cfg.SampleIntervalMs / 1000.0));
                summary.SamplerCoveragePct = Math.Min(100.0, 100.0 * raw.Resources.Count / expectedSamples);
            }

            // ===== 2. Memory Summary & Rolling Troughs (Autocorrelation-Robust) =====
            // Anchor warmup end strictly to first active Run() (exclude ColdStart/Loading ramp per FR-PRE-07 & FR-ANA-01!)
            var firstRunSample = raw.Resources.FirstOrDefault(s =>
                s.Iteration >= 1 || s.State.Equals("Running", StringComparison.OrdinalIgnoreCase));
            double runStartElapsedS = firstRunSample != null ? firstRunSample.ElapsedSeconds : (raw.Resources.Count > 0 ? raw.Resources[0].ElapsedSeconds : 0.0);

            double effectiveWarmupS = runStartElapsedS + cfg.WarmupSeconds;
            if (cfg.WarmupIterations > 0 && raw.Runs.Count >= cfg.WarmupIterations && raw.Resources.Count > 0)
            {
                var matchSample = raw.Resources.FirstOrDefault(s => s.Iteration >= cfg.WarmupIterations);
                if (matchSample != null) effectiveWarmupS = matchSample.ElapsedSeconds;
            }
            if (raw.MeasurementStart != null)
            {
                // After warm-up the Host collected garbage once and let a few runs pass. The clock starts after those.
                var first = raw.Resources.FirstOrDefault(s => s.Iteration >= raw.MeasurementStart.Iteration);
                if (first != null) effectiveWarmupS = overrideWarmupSeconds.HasValue ? Math.Max(effectiveWarmupS, first.ElapsedSeconds) : first.ElapsedSeconds;
            }
            summary.MeasurementStartElapsedS = effectiveWarmupS;

            var activeRunSamples = raw.Resources.Where(s =>
                !s.State.Equals("Initializing", StringComparison.OrdinalIgnoreCase) &&
                !s.State.Equals("Loading", StringComparison.OrdinalIgnoreCase)).ToList();

            var warmupSamples = raw.Resources.Where(s => s.ElapsedSeconds < effectiveWarmupS ||
                s.State.Equals("Initializing", StringComparison.OrdinalIgnoreCase) ||
                s.State.Equals("Loading", StringComparison.OrdinalIgnoreCase)).ToList();
            var steadySamples = activeRunSamples.Where(s => s.ElapsedSeconds >= effectiveWarmupS).ToList();

            if (steadySamples.Count < 3 && activeRunSamples.Count >= 3)
            {
                // Short run fallback: treat first 15% of active running phase as warmup and note clearly
                double totalSpan = activeRunSamples[activeRunSamples.Count - 1].ElapsedSeconds - activeRunSamples[0].ElapsedSeconds;
                effectiveWarmupS = activeRunSamples[0].ElapsedSeconds + totalSpan * 0.15;
                warmupSamples = raw.Resources.Where(s => s.ElapsedSeconds < effectiveWarmupS).ToList();
                steadySamples = activeRunSamples.Where(s => s.ElapsedSeconds >= effectiveWarmupS).ToList();
                summary.NotesAndLimitations.Add($"有效运行跨度短于预设预热时长（{cfg.WarmupSeconds}s），分析器自动将运行期前 15% 作为短跑预热基线（已剔除加载期）。");
            }

            summary.WarmupPeakPrivateMiB = warmupSamples.Count > 0 ? warmupSamples.Max(s => s.PrivateBytes) / MiB : 0.0;

            var troughs = new List<WindowTroughRecord>();
            if (steadySamples.Count > 0)
            {
                var privList = steadySamples.Select(s => s.PrivateBytes / MiB).ToList();
                var privSorted = privList.OrderBy(v => v).ToList();
                var wsList = steadySamples.Select(s => s.WorkingSetBytes / MiB).ToList();

                summary.SteadyMinPrivateMiB = privSorted[0];
                summary.SteadyMaxPrivateMiB = privSorted[privSorted.Count - 1];
                summary.SteadyMeanPrivateMiB = StatsMath.Mean(privList);
                summary.SteadyStdPrivateMiB = StatsMath.StdDev(privList);
                summary.SteadyP50PrivateMiB = StatsMath.PercentileLinearR7(privSorted, 0.50);
                summary.SteadyP95PrivateMiB = StatsMath.PercentileLinearR7(privSorted, 0.95);
                summary.SteadyP99PrivateMiB = StatsMath.PercentileLinearR7(privSorted, 0.99);
                summary.SteadyMeanWorkingSetMiB = StatsMath.Mean(wsList);
                summary.SteadyMaxWorkingSetMiB = wsList.Max();

                // Build rolling trough windows
                double tStart = steadySamples[0].ElapsedSeconds;
                double tEnd = steadySamples[steadySamples.Count - 1].ElapsedSeconds;
                double steadySpanS = Math.Max(0.0, tEnd - tStart);
                summary.SteadySpanSeconds = steadySpanS;

                // Adaptive window size if run is much shorter than default 300s (e.g. 5-120s smoke/mock tests)
                double winS = cfg.TroughWindowSeconds;
                if (steadySpanS < winS * 3.0 && steadySpanS >= 2.0)
                {
                    winS = Math.Max(0.5, steadySpanS / 6.0);
                    summary.NotesAndLimitations.Add($"稳态跨度（{steadySpanS:F1}s）不足以划分 3 个默认 {cfg.TroughWindowSeconds}s 谷底窗，图上改用 {winS:F2}s 窗口，仅供观察，不据此判定趋势。");
                }

                var cut = TroughWindows.Build(steadySamples, winS, cfg.MinTailWindowRatio, cfg.TrendMinWindows);
                troughs = cut.Windows;
                winS = cut.WindowSeconds;
                summary.TroughsAlignedToGc = cut.AlignedToCollections;
                summary.TroughWindowSecondsUsed = winS;

                var validTroughs = troughs.Where(t => !t.DroppedAsShortTail).ToList();
                if (validTroughs.Count < 2) validTroughs = troughs; // keep tail if ultra-short test
                summary.ValidTroughWindows = validTroughs.Count;
                summary.DroppedTailWindows = troughs.Count(t => t.DroppedAsShortTail);

                if (validTroughs.Count >= 2)
                {
                    var xs = validTroughs.Select(t => t.CenterHours).ToList();
                    var ys05 = validTroughs.Select(t => t.FloorMiB).ToList();
                    var ys01 = validTroughs.Select(t => t.PrivateP01MiB).ToList();

                    var hac = StatsMath.OlsWithNeweyWestHac(xs, ys05);
                    summary.HacSlopeMiBPerHour = hac.Slope;
                    summary.HacCiLowMiBPerHour = hac.HacCiLow;
                    summary.HacCiHighMiBPerHour = hac.HacCiHigh;
                    summary.OlsSlopeMiBPerHour = hac.Slope;
                    summary.OlsR2 = hac.R2;

                    var ts = StatsMath.TheilSenWithCi(xs, ys05);
                    summary.TheilSenSlopeMiBPerHour = ts.Slope;
                    summary.TheilSenCiLowMiBPerHour = ts.CiLow;
                    summary.TheilSenCiHighMiBPerHour = ts.CiHigh;

                    var p01Reg = StatsMath.OlsWithNeweyWestHac(xs, ys01);
                    summary.P01SlopeMiBPerHour = p01Reg.Slope;

                    // Flag shallow recovery outlier windows (residual > +2.5 * MAD)
                    var resids = validTroughs.Select(t => t.FloorMiB - (hac.Intercept + hac.Slope * t.CenterHours)).ToList();
                    double rMad = StatsMath.Mad(resids);
                    if (rMad > 0.1)
                    {
                        for (int i = 0; i < validTroughs.Count; i++)
                            if (resids[i] > 2.5 * 1.4826 * rMad) validTroughs[i].IsShallowOutlier = true;
                    }

                    if (summary.TotalRuns > 0 && summary.ActualDurationSeconds > 0)
                    {
                        double runsPerHour = summary.TotalRuns / (summary.ActualDurationSeconds / 3600.0);
                        summary.GrowthMiBPer10kRuns = runsPerHour > 0 ? (summary.HacSlopeMiBPerHour / runsPerHour) * 10000.0 : 0.0;
                    }
                }

                // Sawtooth aliasing check
                double periodS = StatsMath.EstimateSawtoothPeriodSeconds(
                    steadySamples.Select(s => s.ElapsedSeconds).ToList(),
                    privList);
                summary.EstimatedSawtoothPeriodSeconds = periodS;
                if (periodS > winS && !cut.AlignedToCollections)
                {
                    summary.SawtoothAliasingWarning = true;
                    summary.NotesAndLimitations.Add($"检测到自然回收锯齿周期约 {periodS:F0}s 大于谷底窗口 {winS:F0}s，可能存在窗口相位混叠，建议增大窗口复核。");
                }

                // Early vs Late Plateau Guard (v1.2.1: compare TROUGH p05 windows when available so GC sawtooth shape cannot distort plateau!)
                double plateauS = cfg.PlateauSeconds;
                if (steadySpanS >= plateauS * 2.0)
                {
                    summary.EarlyLatePlateauComparable = true;
                    summary.PlateauNote = $"早末谷底平台各取 {plateauS:F0}s（无重叠，按 p05 谷底对比）";
                }
                else if (steadySpanS >= 2.0)
                {
                    plateauS = steadySpanS * 0.25;
                    summary.EarlyLatePlateauComparable = true;
                    summary.PlateauNote = $"短跑自适应：早末平台各取稳态首尾 25%（{plateauS:F1}s，无重叠）";
                }
                else
                {
                    summary.EarlyLatePlateauComparable = false;
                    summary.PlateauNote = "稳态时长过短，跳过早末平台对比";
                }

                if (summary.EarlyLatePlateauComparable)
                {
                    var earlyTr = validTroughs.Where(t => t.EndElapsedS <= tStart + plateauS + winS * 0.5).Select(t => t.FloorMiB).ToList();
                    var lateTr = validTroughs.Where(t => t.StartElapsedS >= tEnd - plateauS - winS * 0.5).Select(t => t.FloorMiB).ToList();
                    if (earlyTr.Count >= 2 && lateTr.Count >= 2)
                    {
                        summary.EarlyPlateauMedianMiB = StatsMath.Median(earlyTr);
                        summary.LatePlateauMedianMiB = StatsMath.Median(lateTr);
                    }
                    else
                    {
                        var earlyVals = steadySamples.Where(s => s.ElapsedSeconds <= tStart + plateauS).Select(s => s.PrivateBytes / MiB).OrderBy(v => v).ToList();
                        var lateVals = steadySamples.Where(s => s.ElapsedSeconds >= tEnd - plateauS).Select(s => s.PrivateBytes / MiB).OrderBy(v => v).ToList();
                        if (earlyVals.Count > 0 && lateVals.Count > 0)
                        {
                            summary.EarlyPlateauMedianMiB = StatsMath.PercentileLinearR7(earlyVals, 0.05);
                            summary.LatePlateauMedianMiB = StatsMath.PercentileLinearR7(lateVals, 0.05);
                        }
                    }
                    if (summary.EarlyPlateauMedianMiB > 1e-6)
                    {
                        summary.EarlyLateDeltaMiB = summary.LatePlateauMedianMiB - summary.EarlyPlateauMedianMiB;
                        summary.EarlyLateDeltaPct = 100.0 * summary.EarlyLateDeltaMiB / summary.EarlyPlateauMedianMiB;
                    }
                }
            }

            // ===== 3. Latency & Relative-Distribution Slow-State Detection =====
            if (raw.Runs.Count > 0)
            {
                var latList = raw.Runs.Select(r => r.ElapsedMs).ToList();
                var latSorted = latList.OrderBy(v => v).ToList();
                summary.LatencyMeanMs = StatsMath.Mean(latList);
                summary.LatencyStdMs = StatsMath.StdDev(latList);
                summary.LatencyP50Ms = StatsMath.PercentileLinearR7(latSorted, 0.50);
                summary.LatencyP90Ms = StatsMath.PercentileLinearR7(latSorted, 0.90);
                summary.LatencyP95Ms = StatsMath.PercentileLinearR7(latSorted, 0.95);
                summary.LatencyP99Ms = StatsMath.PercentileLinearR7(latSorted, 0.99);
                summary.LatencyMaxMs = latSorted[latSorted.Count - 1];
                summary.ExtractionMeanMs = StatsMath.Mean(raw.Runs.Select(r => r.ExtractionMs).ToList());

                double pureSec = raw.Runs.Sum(r => r.ElapsedMs) / 1000.0;
                summary.PureAlgoRunsPerSec = pureSec > 0 ? raw.Runs.Count / pureSec : 0.0;
                summary.EndToEndRunsPerSec = summary.ActualDurationSeconds > 0 ? raw.Runs.Count / summary.ActualDurationSeconds : 0.0;

                // Anchor slow-state baseline to early clean window (first 10% of runs) so continuous latency creep doesn't blind the threshold!
                int edgeCount = Math.Max(5, Math.Min(1500, latList.Count / 10));
                var earlyLats = latList.Take(edgeCount).ToList();
                var lateLats = latList.Skip(Math.Max(0, latList.Count - edgeCount)).ToList();
                summary.EarlyLatencyMedianMs = StatsMath.Median(earlyLats);
                summary.LateLatencyMedianMs = StatsMath.Median(lateLats);
                summary.LatencyDriftPct = summary.EarlyLatencyMedianMs > 1e-6
                    ? 100.0 * (summary.LateLatencyMedianMs - summary.EarlyLatencyMedianMs) / summary.EarlyLatencyMedianMs
                    : 0.0;

                double baseMed = Math.Min(summary.LatencyP50Ms, summary.EarlyLatencyMedianMs);
                double earlyMad = StatsMath.Mad(earlyLats);
                double autoThreshold = Math.Max(baseMed * cfg.SlowMedianRatio, baseMed + 3.0 * 1.4826 * earlyMad);
                summary.SlowThresholdUsedMs = cfg.SlowFixedThresholdMs.HasValue ? cfg.SlowFixedThresholdMs.Value : autoThreshold;

                summary.SlowIntervals = DetectSlowStates(raw.Runs, raw.Resources, summary.SlowThresholdUsedMs, cfg);
            }

            if (raw.ToolTimings != null && raw.ToolTimings.Count > 0)
            {
                double meanRootMs = summary.LatencyMeanMs > 1e-6
                    ? summary.LatencyMeanMs
                    : raw.ToolTimings.Where(t => !t.IsBlock).Sum(t => t.MeanTotalMs);
                foreach (var t in raw.ToolTimings)
                {
                    if (meanRootMs > 1e-6)
                        t.ShareOfRunPct = Math.Min(100.0, 100.0 * t.MeanTotalMs / meanRootMs);
                }
                summary.ToolTimings = raw.ToolTimings
                    .OrderByDescending(t => t.MeanTotalMs)
                    .ThenBy(t => t.ToolPath, StringComparer.Ordinal)
                    .ToList();
            }

            // ===== 4. Offline Consistency Re-evaluation (using baseline-snapshot + output-diffs) =====
            if (raw.Baseline != null)
            {
                summary.BaselineNodesCount = raw.Baseline.NodeStatuses.Count;
                summary.BaselineScalarsCount = raw.Baseline.ScalarValues.Count;
                summary.UncheckedNonScalarOutputs = raw.Baseline.UncheckedNonScalarOutputs ?? new List<string>();
            }
            else if (raw.Runs.Count > 0)
            {
                summary.BaselineNodesCount = raw.Runs[0].NodesTotal;
                summary.BaselineScalarsCount = raw.Runs[0].ScalarTracked;
            }

            var nodeDiffs = raw.Diffs.Where(d => d.Kind.Equals("NodeStatus", StringComparison.OrdinalIgnoreCase)).ToList();
            var scalarDiffs = raw.Diffs.Where(d => d.Kind.Equals("Scalar", StringComparison.OrdinalIgnoreCase)).ToList();

            summary.TotalNodeStatusChanges = nodeDiffs.Count > 0 ? nodeDiffs.Count : raw.Runs.Sum(r => r.StatusChanged);
            summary.TotalScalarChanges = scalarDiffs.Count > 0 ? scalarDiffs.Count : raw.Runs.Sum(r => r.ScalarChanged);

            var scalarGroups = scalarDiffs.GroupBy(d => d.Key, StringComparer.Ordinal);
            int totalViolations = 0;
            foreach (var grp in scalarGroups)
            {
                var distinctVals = new HashSet<string>(grp.Select(x => x.ActualValue), StringComparer.Ordinal);
                string baseVal = grp.First().BaselineValue;
                distinctVals.Add(baseVal);
                double maxDiff = grp.Where(x => x.AbsDiff.HasValue).Select(x => x.AbsDiff.Value).DefaultIfEmpty(0.0).Max();
                int viol = grp.Count(x => !x.AbsDiff.HasValue || x.AbsDiff.Value > cfg.ScalarTolerance);
                totalViolations += viol;
                summary.ChangedScalarStats.Add(new ScalarOutputStat
                {
                    Key = grp.Key,
                    BaselineValue = baseVal,
                    DistinctValues = distinctVals.Count,
                    ChangeCount = grp.Count(),
                    MaxAbsDiff = maxDiff,
                    ExceedToleranceCount = viol
                });
            }
            if (scalarDiffs.Count == 0 && raw.Runs.Any(r => r.ScalarChanged > 0))
            {
                totalViolations = raw.Runs.Count(r => r.ScalarChanged > 0 && r.MaxAbsDiff > cfg.ScalarTolerance);
            }
            summary.TotalScalarToleranceViolations = totalViolations;

            // ===== 5. Attribution Summary & Coverage =====
            ComputeAttributionSummary(summary, raw, cfg);

            // ===== 6. Multi-dimensional Independent Verdicts & Exit Code =====
            EvaluateVerdictsAndExitCode(summary, raw, cfg);
            if (cfg.Mode.Equals("reload", StringComparison.OrdinalIgnoreCase)) ReloadJudge.Apply(summary, cfg, raw.ReloadCycles);

            return (summary, troughs, raw);
        }

        private static List<SlowStateInterval> DetectSlowStates(
            List<RunRecord> runs,
            List<ResourceSample> resources,
            double thresholdMs,
            StressConfig cfg)
        {
            var intervals = new List<SlowStateInterval>();
            if (runs.Count < 5) return intervals;

            int win = Math.Max(3, Math.Min(cfg.SlowWindowRuns, runs.Count / 4));
            if (win < 3) win = 3;

            double minDurS = cfg.SlowMinDurationSeconds;
            double totalRunS = runs.Sum(r => r.ElapsedMs) / 1000.0;
            if (totalRunS < minDurS * 3.0 && totalRunS > 0)
                minDurS = Math.Max(1.0, totalRunS * 0.08); // adapt for short smoke/mock tests

            // Compute cumulative elapsed seconds from run 1
            var runElapsedS = new double[runs.Count];
            double acc = 0;
            for (int i = 0; i < runs.Count; i++)
            {
                runElapsedS[i] = acc;
                acc += runs[i].ElapsedMs / 1000.0;
            }

            var isSlow = new bool[runs.Count];
            for (int i = 0; i < runs.Count; i++)
            {
                int s = Math.Max(0, i - win / 2);
                int e = Math.Min(runs.Count - 1, s + win - 1);
                var slice = new List<double>(e - s + 1);
                for (int k = s; k <= e; k++) slice.Add(runs[k].ElapsedMs);
                if (StatsMath.Median(slice) > thresholdMs) isSlow[i] = true;
            }

            int idx = 0;
            int p = 0;
            while (p < runs.Count)
            {
                if (!isSlow[p]) { p++; continue; }
                int start = p;
                while (p < runs.Count && isSlow[p]) p++;
                int end = p - 1;
                double durS = (runElapsedS[end] - runElapsedS[start]) + runs[end].ElapsedMs / 1000.0;
                int count = end - start + 1;
                if (durS < minDurS) continue; // SRS 7: above the threshold AND sustained; many fast iterations alone are not a slow phase

                var lats = runs.Skip(start).Take(count).Select(r => r.ElapsedMs).OrderBy(v => v).ToList();
                var resSlice = resources.Where(s => s.Iteration >= runs[start].Seq && s.Iteration <= runs[end].Seq).ToList();

                double avgSysCpu = resSlice.Count > 0 ? StatsMath.Mean(resSlice.Select(s => s.SysCpuPct).ToList()) : 0;
                double avgProcCpu = resSlice.Count > 0 ? StatsMath.Mean(resSlice.Select(s => s.ProcCpuPctTotal).ToList()) : 0;
                double avgFreq = resSlice.Count > 0 ? StatsMath.Mean(resSlice.Select(s => s.CpuFreqMhz).ToList()) : 0;
                double maxFaults = resSlice.Count > 0 ? resSlice.Max(s => (double)s.HardPageFaultsDelta) : 0;
                string topComp = resSlice
                    .Where(s => !string.IsNullOrWhiteSpace(s.TopOtherProc))
                    .GroupBy(s => s.TopOtherProc)
                    .OrderByDescending(g => g.Count())
                    .Select(g => g.Key)
                    .FirstOrDefault() ?? "";

                string cause = "算法或运行库自身";
                if (avgSysCpu - avgProcCpu >= 25.0 && !string.IsNullOrEmpty(topComp))
                    cause = $"疑似外部进程 CPU 抢占（{topComp}）";
                else if (maxFaults >= 50.0)
                    cause = "疑似内存压力/硬缺页抖动";

                intervals.Add(new SlowStateInterval
                {
                    Index = ++idx,
                    StartSeq = runs[start].Seq,
                    EndSeq = runs[end].Seq,
                    RunCount = count,
                    StartElapsedS = runElapsedS[start],
                    EndElapsedS = runElapsedS[end] + runs[end].ElapsedMs / 1000.0,
                    DurationSeconds = durS,
                    PctOfTotalRuns = 100.0 * count / runs.Count,
                    MedianMs = StatsMath.PercentileLinearR7(lats, 0.50),
                    P95Ms = StatsMath.PercentileLinearR7(lats, 0.95),
                    AvgSysCpuPct = avgSysCpu,
                    AvgProcCpuPct = avgProcCpu,
                    AvgCpuFreqMhz = avgFreq,
                    MaxHardFaultsPerSec = maxFaults,
                    TopCompetingProcess = topComp,
                    LikelyCause = cause
                });
            }

            return intervals;
        }

        private static void ComputeAttributionSummary(AnalysisSummary summary, LoadedRunData raw, StressConfig cfg)
        {
            var sb = new StringBuilder();

            // Offline re-evaluation of Mode A 6-bucket breakdown using steady trough floor & PostLoad managed baseline
            // (eliminates false negative managed delta when WarmupEnd landed on a pre-GC sawtooth peak!)
            if (summary.AttributionLayers != null && summary.AttributionLayers.Checkpoints.Count >= 4)
            {
                var cps = summary.AttributionLayers.Checkpoints;
                var cold = cps.FirstOrDefault(c => c.Stage == "ColdStart");
                var postLoad = cps.FirstOrDefault(c => c.Stage == "PostLoad");
                var warm = cps.FirstOrDefault(c => c.Stage == "WarmupEnd");
                var s0 = cps.FirstOrDefault(c => c.Stage == "Stage0_FormalEnd");
                var s1 = cps.FirstOrDefault(c => c.Stage == "Stage1_PostGc");
                var s2b = cps.FirstOrDefault(c => c.Stage == "Stage2b_PostClearAndGc");

                if (cold != null && warm != null && s0 != null && s1 != null && s2b != null)
                {
                    var b = summary.AttributionLayers.Breakdown ?? new SixBucketBreakdown();
                    bool warmWasPreGc = !warm.ForcedGc;
                    // EarlyPlateauMedianMiB comes from the external sampler's process-tree sum (which includes child
                    // processes such as conhost.exe) and may also sit above WarmupEnd during fast leaks; use it only to
                    // pull down a pre-GC sawtooth peak, never to raise the baseline above Host's own WarmupEnd.
                    double earlyFloorMiB = (warmWasPreGc && summary.EarlyPlateauMedianMiB > 10.0)
                        ? Math.Min(warm.PrivateBytes / MiB, summary.EarlyPlateauMedianMiB)
                        : warm.PrivateBytes / MiB;

                    double trueNetFloorGrowthMiB = (s1.PrivateBytes / MiB) - earlyFloorMiB;
                    // Always measure true post-GC net floor growth (avoids inflating denominator with temporary uncollected GC garbage in Mode B!)
                    b.NetPrivateGrowthSinceWarmupMiB = trueNetFloorGrowthMiB;
                    b.Bucket1_ReclaimableManagedTempMiB = Math.Max(0, (s0.PrivateBytes - s1.PrivateBytes) / MiB);

                    // For pre-GC WarmupEnd in Mode A, compare Post-GC managed live against PostLoad (avoids fake -231 MiB!)
                    long baseManagedLive = (warmWasPreGc && postLoad != null && postLoad.ManagedLiveBytes < warm.ManagedLiveBytes)
                        ? postLoad.ManagedLiveBytes
                        : warm.ManagedLiveBytes;
                    b.Bucket2_ManagedLiveGrowthMiB = (s1.ManagedLiveBytes - baseManagedLive) / MiB;

                    long effWarmClr = Math.Max(warm.ClrCommittedBytes, warm.ManagedLiveBytes);
                    long effEndClr = Math.Max(s1.ClrCommittedBytes, s1.ManagedLiveBytes);
                    b.Bucket3_ClrRetainedOrFragmentedMiB = Math.Max(0.0, (effEndClr - effWarmClr) / MiB - Math.Max(0.0, b.Bucket2_ManagedLiveGrowthMiB));
                    b.Bucket4_ToolBlockBoundNativeMiB = Math.Max(0, (s1.PrivateBytes - s2b.PrivateBytes) / MiB);
                    b.Bucket5_ProcessPersistentNativeMiB = (s2b.PrivateBytes - cold.PrivateBytes) / MiB;
                    BoundNativeGrowth(b, cold, warm, s1, s2b);
                    b.Bucket6_HandleDelta = s1.HandleCount - warm.HandleCount;
                    b.Bucket6_GdiDelta = s1.GdiObjects - warm.GdiObjects;
                    b.Bucket6_UserDelta = s1.UserObjects - warm.UserObjects;
                    b.Bucket6_GpuDedicatedDeltaMiB = GpuGrowthMiB(raw.Resources);

                    double estNativeGrowthMiB = Math.Max(0.0, trueNetFloorGrowthMiB - Math.Max(0.0, b.Bucket2_ManagedLiveGrowthMiB) - Math.Max(0.0, b.Bucket3_ClrRetainedOrFragmentedMiB));
                    string disposeWarn = (postLoad != null && (postLoad.PrivateBytes - cold.PrivateBytes) > 200 * MiB && b.Bucket4_ToolBlockBoundNativeMiB < 5.0)
                        ? $"另外，关闭工程后只退回 {b.Bucket4_ToolBlockBoundNativeMiB:F1} MiB，工程占用的内存几乎没有释放，反复开关工程会累积。"
                        : "";

                    if (trueNetFloorGrowthMiB < 1.0 && b.Bucket6_HandleDelta < 50 && !(b.Bucket6_GpuDedicatedDeltaMiB >= 16))
                    {
                        b.PrimarySuspectCategory = "无显著内存增长";
                        b.SummaryChinese = $"强制回收后，内存比预热结束时变化 {trueNetFloorGrowthMiB:+0.0;-0.0;0.0} MiB，没有明显增长。{disposeWarn}";
                    }
                    else if (warmWasPreGc && b.Bucket2_ManagedLiveGrowthMiB > trueNetFloorGrowthMiB * ConflictRatio + 1.0)
                    {
                        // The managed figure is measured from project load, the net figure from the end of warm-up.
                        // Caches filled during warm-up then look like a managed leak larger than the total growth.
                        b.PrimarySuspectCategory = "无法判定（口径冲突）";
                        b.SummaryChinese = $"预热后总共只增长 {trueNetFloorGrowthMiB:+0.00;-0.00;0.00} MiB，C# 存活对象却显示增加 {b.Bucket2_ManagedLiveGrowthMiB:+0.00;-0.00;0.00} MiB。后者从加载工程时算起，包含预热阶段填充的缓存，不能据此认定 C# 泄漏。追因模式会用同一基线重新测量。{disposeWarn}";
                    }
                    else if (b.Bucket2_ManagedLiveGrowthMiB >= Math.Max(2.0, trueNetFloorGrowthMiB * 0.5))
                    {
                        b.PrimarySuspectCategory = "C# 托管存活对象泄漏（Managed Leak）";
                        b.SummaryChinese = $"强制回收后，内存仍比预热结束时多 {trueNetFloorGrowthMiB:F1} MiB，其中 C# 存活对象占 {b.Bucket2_ManagedLiveGrowthMiB:F1} MiB，是主要来源。{disposeWarn}";
                    }
                    else if (estNativeGrowthMiB >= 2.0 && b.Bucket3_ClrRetainedOrFragmentedMiB >= 2.0)
                    {
                        b.PrimarySuspectCategory = "复合增长：C++ 底层原生内存 + .NET CLR 保留/碎片段";
                        b.SummaryChinese = $"强制回收后，内存仍比预热结束时多 {trueNetFloorGrowthMiB:F1} MiB。C# 存活对象只变化 {b.Bucket2_ManagedLiveGrowthMiB:+0.0;-0.0;0.0} MiB，不是主要来源；C++ 原生内存约 +{estNativeGrowthMiB:F1} MiB，.NET 保留的空闲段约 +{b.Bucket3_ClrRetainedOrFragmentedMiB:F1} MiB。{disposeWarn}";
                    }
                    else if (estNativeGrowthMiB >= 2.0)
                    {
                        b.PrimarySuspectCategory = "C++ 底层原生内存持续增长（Native Leak）";
                        b.SummaryChinese = $"强制回收后，内存仍比预热结束时多 {trueNetFloorGrowthMiB:F1} MiB。C# 存活对象基本不变（{b.Bucket2_ManagedLiveGrowthMiB:+0.0;-0.0;0.0} MiB），约 +{estNativeGrowthMiB:F1} MiB 来自 C++ 原生内存。{disposeWarn}";
                    }
                    else if (b.Bucket3_ClrRetainedOrFragmentedMiB >= 2.0)
                    {
                        b.PrimarySuspectCategory = ".NET CLR 保留/碎片托管段（LOH Fragmentation）";
                        b.SummaryChinese = $"C# 存活对象只变化 {b.Bucket2_ManagedLiveGrowthMiB:+0.0;-0.0;0.0} MiB，但 .NET 保留的空闲段多了 {b.Bucket3_ClrRetainedOrFragmentedMiB:F1} MiB，可能是大数组频繁申请造成的碎片。{disposeWarn}";
                    }
                    else
                    {
                        b.PrimarySuspectCategory = "系统句柄 / 其他资源增长";
                        b.SummaryChinese = $"内存变化不大，但系统句柄多了 {b.Bucket6_HandleDelta} 个（GDI {b.Bucket6_GdiDelta:+0;-0;0}，USER {b.Bucket6_UserDelta:+0;-0;0}）。{disposeWarn}";
                    }

                    summary.AttributionLayers.Breakdown = b;
                }
            }

            if (summary.AttributionLayers?.Breakdown != null)
            {
                var b = summary.AttributionLayers.Breakdown;
                sb.AppendLine($"【第一层六维拆账】主疑似大类：{b.PrimarySuspectCategory}。{b.SummaryChinese}");
            }

            if (summary.ManagedHeapDiff != null && summary.ManagedHeapDiff.TopGrowingTypes.Count > 0)
            {
                var top = summary.ManagedHeapDiff.TopGrowingTypes[0];
                if (top.BytesDelta >= 64 * 1024)
                    sb.AppendLine($"【第二层托管定位】Top1 增长类：{top.TypeName}（+{top.BytesDelta / MiB:F2} MiB，+{top.CountDelta} 实例），GC Root：{top.SampleGcRootPath}");

                var pinnedLeaks = summary.ManagedHeapDiff.TopGrowingTypes
                    .Where(t => t.CountDelta >= 50 && !string.IsNullOrEmpty(t.SampleGcRootPath) && t.SampleGcRootPath.IndexOf("GCHandle:Pinned", StringComparison.OrdinalIgnoreCase) >= 0)
                    .Take(3)
                    .ToList();
                if (pinnedLeaks.Count > 0)
                {
                    string items = string.Join("、", pinnedLeaks.Select(p => $"{p.TypeName} (+{p.CountDelta} 个实例)"));
                    sb.AppendLine($"【重要发现 · Pinned 句柄泄漏】检测到 {items} 被 [GCHandle:Pinned] 永久钉死未释放（疑似 P/Invoke 漏调 GCHandle.Free()），长跑会引起托管堆碎片化和 GC 越跑越慢！");
                }
            }

            if (summary.NativeAllocTop != null && summary.NativeAllocTop.TopSources.Count > 0)
            {
                var top = summary.NativeAllocTop.TopSources[0];
                sb.AppendLine($"【第二层原生定位（{summary.NativeAllocTop.Engine}）】Top1：{top.AllocatorKind} / {top.ModuleName} / {top.TopFrame}（+{top.NetBytes / MiB:F2} MiB，{top.OutstandingBlocks} 块，{top.PatternLabel}）");
            }

            if (summary.ToolBisect != null && summary.ToolBisect.SuspectedTools.Count > 0)
            {
                sb.AppendLine($"【第三层工具定位（模式C）】锁定可疑工具：{string.Join("、", summary.ToolBisect.SuspectedTools)}（反证验证：{(summary.ToolBisect.CounterProofVerified ? "已通过" : "未完成")}）");
            }
            else if (summary.ToolTimelineAttribution != null && summary.ToolTimelineAttribution.Tools.Count > 0)
            {
                var topTools = summary.ToolTimelineAttribution.Tools.Where(t => t.TotalAttributedBytes > 64 * 1024 || t.AttributedHandleDelta > 10).Take(3).ToList();
                if (topTools.Count > 0)
                    sb.AppendLine($"【第三层工具时间线定位】Top 可疑工具：{string.Join("；", topTools.Select(t => $"{t.ToolPath} (+{t.TotalAttributedBytes / MiB:F2} MiB, {t.PrimaryCause})"))}");
            }

            GradeAttribution(summary, cfg);
            summary.AttributionSummaryChinese = sb.ToString().Trim();
        }

        /// <summary>
        /// How much of the native growth is tied to the project (released when it closes) and how much stays behind.
        /// One run cannot tell exactly: closing also releases what the project had allocated before the measurement.
        /// It does give limits, provided both ends were measured right after a forced collection.
        /// </summary>
        private static void BoundNativeGrowth(SixBucketBreakdown b, LayerCheckpoint cold, LayerCheckpoint warm, LayerCheckpoint end, LayerCheckpoint closed)
        {
            b.NativeGrowthMiB = b.BoundNativeGrowthLowMiB = b.BoundNativeGrowthHighMiB = null;
            if (!warm.ForcedGc) return;
            double Native(LayerCheckpoint c) => (c.PrivateBytes - Math.Max(c.ClrCommittedBytes, c.ManagedLiveBytes)) / MiB;
            double grown = Native(end) - Native(warm);
            b.NativeGrowthMiB = grown;
            if (grown <= 0) return;
            double leftBehind = Math.Max(0.0, Native(closed) - Native(cold));
            b.BoundNativeGrowthLowMiB = Math.Max(0.0, grown - leftBehind);
            b.BoundNativeGrowthHighMiB = Math.Max(b.BoundNativeGrowthLowMiB.Value, Math.Min(grown, Math.Max(0.0, Native(end) - Native(closed))));
        }

        private const double ConflictRatio = 1.2;

        /// <summary>
        /// Separates "traced to code" from "sorted into a memory category". Only the former counts as coverage.
        /// Region totals (VirtualQueryEx) overlap the CLR heap, so they never add up with the managed figures.
        /// </summary>
        private static void GradeAttribution(AnalysisSummary summary, StressConfig cfg)
        {
            summary.AttributionCoveragePct = null;
            summary.CategoryExplainedPct = null;
            summary.AttributionEvidenceLevel = AttributionEvidence.NotEvaluated;

            var bisect = summary.ToolBisect;
            if (bisect != null && bisect.CounterProofVerified && bisect.SuspectedTools.Count > 0 && bisect.BaselineRateBytesPerRun > 0)
            {
                // Tool-level localisation has its own direct measurement: how much growth vanished once the suspects were off.
                // Tools that depend on a suspect have to be disabled with it, so count only what came back with the suspects.
                double with = bisect.RestoredRateBytesPerRun ?? bisect.BaselineRateBytesPerRun;
                double removed = Math.Min(with, bisect.BaselineRateBytesPerRun) - Math.Max(0.0, bisect.CounterProofRateBytesPerRun);
                summary.AttributionCoveragePct = Math.Max(0.0, 100.0 * removed / bisect.BaselineRateBytesPerRun);
                summary.AttributionEvidenceLevel = AttributionEvidence.Located;
                return;
            }

            var b = summary.AttributionLayers?.Breakdown;
            if (b == null || string.IsNullOrEmpty(b.PrimarySuspectCategory)) return;
            double net = b.NetPrivateGrowthSinceWarmupMiB;
            if (net <= 1.0) return; // nothing grew: there is no coverage to report, not "100%"

            double locatedManaged = 0;
            if (summary.ManagedHeapDiff != null)
            {
                double types = summary.ManagedHeapDiff.TopGrowingTypes.Where(t => t.BytesDelta > 0).Sum(t => t.BytesDelta) / MiB;
                locatedManaged = Math.Min(types, Math.Max(0.0, summary.ManagedHeapDiff.NetManagedDeltaBytes / MiB));
            }
            double locatedNative = summary.NativeAllocTop == null ? 0
                : summary.NativeAllocTop.TopSources.Where(HasCodeLocation).Sum(x => Math.Max(0L, x.NetBytes)) / MiB;

            double located = 100.0 * (locatedManaged + locatedNative) / net;
            double category = 100.0 * (Math.Max(0.0, b.Bucket2_ManagedLiveGrowthMiB) + Math.Max(0.0, b.Bucket3_ClrRetainedOrFragmentedMiB)) / net;
            summary.CategoryExplainedPct = category;
            summary.AttributionCoveragePct = located;

            double worst = Math.Max(located, category);
            if (worst > ConflictRatio * 100.0 && (worst / 100.0 - 1.0) * net > 1.0)
            {
                summary.AttributionEvidenceLevel = AttributionEvidence.Conflict;
                summary.AttributionConflictNote = $"各项相加是实际净增的 {worst:F0}%，说明测量基线不一致或有重复计数，归因数字不可采信。";
            }
            else if (located >= cfg.AttributionCoverageWarnPct)
                summary.AttributionEvidenceLevel = AttributionEvidence.Located;
            else
                summary.AttributionEvidenceLevel = AttributionEvidence.CategoryOnly;
        }

        internal static bool HasCodeLocation(NativeAllocSource s) =>
            s.CallStack != null && s.CallStack.Count > 0
            || (!string.IsNullOrEmpty(s.ModuleName) && !s.ModuleName.StartsWith("(", StringComparison.Ordinal)
                && !s.ModuleName.Equals("Unknown", StringComparison.OrdinalIgnoreCase));

        /// <summary>Median of the first vs last tenth of the sampled GPU series; null when it was never collected.</summary>
        private static double? GpuGrowthMiB(List<ResourceSample> resources)
        {
            var v = resources.Where(r => r.GpuDedicatedMb.HasValue && r.Iteration >= 1).Select(r => r.GpuDedicatedMb.Value).ToList();
            if (v.Count < 10) return null;
            int k = Math.Max(3, v.Count / 10);
            return StatsMath.Median(v.Skip(v.Count - k).ToList()) - StatsMath.Median(v.Take(k).ToList());
        }

        private static void EvaluateVerdictsAndExitCode(AnalysisSummary summary, LoadedRunData raw, StressConfig cfg)
        {
            bool anyRed = false;
            bool anyYellow = false;

            // 1. 稳定性
            string stabStatus = "GREEN";
            string stabReason = $"完成 {summary.TotalRuns:N0} 轮（Accept {summary.AcceptRuns:N0}，Reject {summary.RejectRuns:N0}），没有异常或崩溃。";
            if (summary.FinalState == "WatchdogKilled" || !string.IsNullOrEmpty(raw.Session.WatchdogTriggerReason))
            {
                stabStatus = "RED";
                stabReason = $"触发看门狗强杀：{raw.Session.WatchdogTriggerReason}";
                anyRed = true;
            }
            else if (raw.Session.HostExitCode < 0 || summary.FinalState == "Failed" || summary.ExceptionRuns > 0)
            {
                stabStatus = "RED";
                stabReason = $"发生异常或崩溃（异常轮数={summary.ExceptionRuns}，退出码={raw.Session.HostExitCodeDecoded}）。";
                anyRed = true;
            }
            else if (summary.FinalState == "Aborted")
            {
                // Stopping early says nothing about the project. The exit code still marks the run as incomplete.
                stabStatus = summary.TotalRuns > 0 ? VerdictStatus.Green : VerdictStatus.NotEvaluated;
                stabReason = summary.TotalRuns > 0 ? $"提前停止；已完成的 {summary.TotalRuns:N0} 轮没有异常或崩溃。" : "第一轮完成之前就停止了。";
            }
            else if (summary.TotalRuns == 0)
            {
                stabStatus = "RED";
                stabReason = "未记录到任何有效执行轮次。";
                anyRed = true;
            }
            else if (summary.AcceptWithChildExceptionRuns > 0)
            {
                string sampleErr = raw.Runs.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Error))?.Error ?? "";
                stabStatus = "YELLOW";
                stabReason = $"完成 {summary.TotalRuns} 轮（全部返回 Accept，未崩溃），但有 {summary.AcceptWithChildExceptionRuns} 轮检测到子节点携带残留/内部异常（如 {sampleErr}）；当前未启用严格拦截，已按有效轮次放行并记黄灯提示。";
                anyYellow = true;
            }
            summary.Verdicts.Add(new DimensionVerdict { Dimension = "稳定性", Status = stabStatus, Reason = stabReason, Evidence = $"状态={summary.FinalState}, 采样覆盖率={summary.SamplerCoveragePct:F1}%" });

            // 2. 内存安全水位
            double hardLimitMiB = cfg.MemoryHardLimitGiB * 1024.0;
            string memSafeStatus = "GREEN";
            string memSafeReason = $"预热后峰值 {summary.SteadyMaxPrivateMiB:N1} MiB，低于上限 {hardLimitMiB:N0} MiB。";
            if (summary.SteadyMaxPrivateMiB <= 0)
            {
                memSafeStatus = VerdictStatus.NotEvaluated;
                memSafeReason = TrendJudge.NoMemoryData;
                anyYellow = true;
            }
            else if (summary.SteadyMaxPrivateMiB >= hardLimitMiB)
            {
                memSafeStatus = "RED";
                memSafeReason = $"私有内存达到或超过硬上限 {hardLimitMiB:F0} MiB。";
                anyRed = true;
            }
            else if (summary.SteadyMaxPrivateMiB >= hardLimitMiB * 0.85)
            {
                memSafeStatus = "YELLOW";
                memSafeReason = $"私有内存接近硬上限（{100.0 * summary.SteadyMaxPrivateMiB / hardLimitMiB:F1}%）。";
                anyYellow = true;
            }
            summary.Verdicts.Add(new DimensionVerdict { Dimension = "内存安全水位", Status = memSafeStatus, Reason = memSafeReason, Evidence = $"P50={summary.SteadyP50PrivateMiB:F1} MiB, Max={summary.SteadyMaxPrivateMiB:F1} MiB" });

            // 3. 内存增长趋势: four-way decision, see TrendJudge
            int handleDelta = summary.AttributionLayers?.Breakdown?.Bucket6_HandleDelta ?? 0;
            var (trendStatus, trendReason) = TrendJudge.Judge(summary, cfg, hardLimitMiB);
            if (handleDelta >= 500)
            {
                trendStatus = VerdictStatus.Red;
                trendReason = $"系统句柄净增 {handleDelta} 个，存在句柄泄漏。" + trendReason;
            }
            else if (handleDelta >= 50 && trendStatus != VerdictStatus.Red)
            {
                trendStatus = VerdictStatus.Yellow;
                trendReason = $"系统句柄净增 {handleDelta} 个，请核查句柄明细。" + trendReason;
            }
            anyRed |= trendStatus == VerdictStatus.Red;
            anyYellow |= trendStatus == VerdictStatus.Yellow || trendStatus == VerdictStatus.Inconclusive;
            // "Not evaluated" keeps exit code 0 (a smoke run did its job) unless the caller asked for strictness.
            anyYellow |= trendStatus == VerdictStatus.NotEvaluated && cfg.FailOnWarn;
            summary.Verdicts.Add(new DimensionVerdict
            {
                Dimension = "内存增长趋势",
                Status = trendStatus,
                Reason = trendReason,
                Evidence = summary.TrendEvaluated
                    ? $"HAC={summary.HacSlopeMiBPerHour:F2} [{summary.HacCiLowMiBPerHour:F2}, {summary.HacCiHighMiBPerHour:F2}], Theil-Sen={summary.TheilSenSlopeMiBPerHour:F2}, 窗口={summary.ValidTroughWindows}"
                    : $"窗口={summary.ValidTroughWindows}/{cfg.TrendMinWindows}, 稳态={summary.SteadySpanSeconds:F0}s/{cfg.TrendMinSpanSeconds}s"
            });

            // 4. 内存增长归因
            string attrStatus, attrReason;
            string category = summary.AttributionLayers?.Breakdown?.PrimarySuspectCategory ?? "";
            string coverageText = summary.AttributionCoveragePct.HasValue ? $"{summary.AttributionCoveragePct:F0}%" : "未评价";
            switch (summary.AttributionEvidenceLevel)
            {
                case AttributionEvidence.Located:
                    attrStatus = VerdictStatus.Info;
                    attrReason = summary.ToolBisect != null && summary.ToolBisect.CounterProofVerified
                        ? $"已定位到工具：禁用可疑工具后，{coverageText} 的增长消失。"
                        : $"已有 {coverageText} 的净增长定位到具体类型或调用栈。主要类别：{category}。";
                    break;
                case AttributionEvidence.Conflict:
                    attrStatus = VerdictStatus.Inconclusive;
                    attrReason = summary.AttributionConflictNote;
                    break;
                case AttributionEvidence.CategoryOnly:
                    attrStatus = VerdictStatus.Inconclusive;
                    attrReason = $"只知道大类（{category}），能对应到具体代码的部分只有 {coverageText}。";
                    break;
                default:
                    attrStatus = VerdictStatus.NotEvaluated;
                    attrReason = summary.AttributionLayers?.Breakdown == null
                        ? "没有拆账数据（运行中途被终止、崩溃，或关闭了拆账），无法说明内存去向。"
                        : summary.SteadyMaxPrivateMiB <= 0 ? TrendJudge.NoMemoryData
                        : "预热后内存没有明显净增，没有需要归因的增长。";
                    break;
            }
            summary.Verdicts.Add(new DimensionVerdict { Dimension = "内存增长归因", Status = attrStatus, Reason = attrReason, Evidence = $"定位到代码={coverageText}, 证据等级={summary.AttributionEvidenceLevel}" });

            // 5. 速度与慢态 / 持续性能退化
            string speedStatus = "GREEN";
            string speedReason = $"中位 {summary.LatencyP50Ms:F1} ms，P95 {summary.LatencyP95Ms:F1} ms，没有持续变慢。";
            if (summary.LatencyDriftPct >= 30.0 && summary.TotalRuns >= 50)
            {
                speedStatus = "RED";
                speedReason = $"越跑越慢：单轮中位耗时从初期 {summary.EarlyLatencyMedianMs:F1} ms 升到末期 {summary.LateLatencyMedianMs:F1} ms，慢了 {summary.LatencyDriftPct:F1}%。";
                anyRed = true;
            }
            else if (summary.SlowIntervals.Count > 0 || (summary.LatencyDriftPct >= 15.0 && summary.TotalRuns >= 50))
            {
                speedStatus = "YELLOW";
                speedReason = summary.SlowIntervals.Count > 0
                    ? $"有 {summary.SlowIntervals.Count} 段时间明显变慢，最长 {summary.SlowIntervals.Max(x => x.DurationSeconds):F0} 秒，可能原因：{summary.SlowIntervals[0].LikelyCause}。末期与初期相比 {summary.LatencyDriftPct:+0.0;-0.0;0.0}%。"
                    : $"单轮耗时从初期 {summary.EarlyLatencyMedianMs:F1} ms 缓升至末期 {summary.LateLatencyMedianMs:F1} ms（+{summary.LatencyDriftPct:F1}%），需关注性能退化。";
                anyYellow = true;
            }
            summary.Verdicts.Add(new DimensionVerdict { Dimension = "速度与阶段慢态", Status = speedStatus, Reason = speedReason, Evidence = $"初期={summary.EarlyLatencyMedianMs:F1}ms → 末期={summary.LateLatencyMedianMs:F1}ms ({summary.LatencyDriftPct:+0.0;-0.0;0.0}%), 阈值={summary.SlowThresholdUsedMs:F1}ms" });

            // 6. 结果一致性
            string consStatus = "GREEN";
            string consReason = $"{summary.BaselineNodesCount} 个节点状态和 {summary.BaselineScalarsCount} 个数值输出全程一致。";
            if (summary.BaselineNodesCount + summary.BaselineScalarsCount == 0)
            {
                consStatus = VerdictStatus.NotEvaluated;
                consReason = "没有记录到可以比较的输出。";
            }
            if (summary.TotalNodeStatusChanges > 0 || summary.TotalScalarToleranceViolations > 0)
            {
                consStatus = "RED";
                consReason = $"同一张图的结果变了：节点状态变化 {summary.TotalNodeStatusChanges:N0} 次，数值超出容差 {summary.TotalScalarToleranceViolations:N0} 次（数值变化共 {summary.TotalScalarChanges:N0} 次）。";
                anyRed = true;
            }
            else if (summary.TotalScalarChanges > 0)
            {
                consStatus = "YELLOW";
                consReason = $"数值有 {summary.TotalScalarChanges:N0} 次微小变化，都在容差 {cfg.ScalarTolerance} 以内。";
                anyYellow = true;
            }
            summary.Verdicts.Add(new DimensionVerdict { Dimension = "结果一致性", Status = consStatus, Reason = consReason, Evidence = $"节点={summary.BaselineNodesCount}, 标量={summary.BaselineScalarsCount}, 真值={summary.GroundTruthAccuracyStatus}" });

            // Map to deterministic CLI exit code (v1.2 Section 6.2)
            if (!summary.IsFormalAcceptanceEligible)
            {
                if (summary.TotalRuns == 0 || summary.FinalState == "Failed" || summary.FinalState == "WatchdogKilled")
                {
                    summary.RecommendedExitCode = summary.FinalState == "WatchdogKilled" ? ExitCodes.WatchdogKilled : ExitCodes.Fail;
                }
                else
                {
                    bool nothingToAttribute = summary.SteadyMaxPrivateMiB > 0 && summary.AttributionLayers?.Breakdown != null && summary.AttributionEvidenceLevel == AttributionEvidence.NotEvaluated;
                    bool partial = (summary.AttributionEvidenceLevel != AttributionEvidence.Located && !nothingToAttribute)
                        || (summary.NativeAllocTop != null && !summary.NativeAllocTop.IsElevated && summary.AttributionLayers?.Breakdown?.NetPrivateGrowthSinceWarmupMiB > 1.0);
                    summary.RecommendedExitCode = partial ? ExitCodes.DiagPartial : ExitCodes.DiagCompleted;
                }
            }
            else if (summary.FinalState == "WatchdogKilled")
            {
                summary.RecommendedExitCode = ExitCodes.WatchdogKilled;
            }
            else if (summary.FinalState == "Aborted")
            {
                summary.RecommendedExitCode = ExitCodes.UserAborted;
            }
            else if (anyRed)
            {
                summary.RecommendedExitCode = ExitCodes.Fail;
            }
            else if (anyYellow)
            {
                summary.RecommendedExitCode = cfg.FailOnWarn ? ExitCodes.Fail : ExitCodes.Warn;
            }
            else
            {
                summary.RecommendedExitCode = ExitCodes.Pass;
            }

            summary.NextSteps = NextStepAdvisor.Suggest(summary, cfg);
            SetOverall(summary);
        }

        private static readonly string[] SeverityOrder =
        {
            VerdictStatus.Red, VerdictStatus.Yellow, VerdictStatus.Inconclusive, VerdictStatus.NotEvaluated
        };

        private static void SetOverall(AnalysisSummary s)
        {
            // For the overall line, "nothing to attribute" is not a gap; an unevaluated trend is.
            var relevant = s.Verdicts.Where(v => !(v.Dimension == "内存增长归因" && (v.Status == VerdictStatus.NotEvaluated || v.Status == VerdictStatus.Inconclusive))).ToList();
            s.OverallStatus = SeverityOrder.FirstOrDefault(st => relevant.Any(v => v.Status == st)) ?? VerdictStatus.Green;
            if (s.SteadyMaxPrivateMiB <= 0 && s.OverallStatus != VerdictStatus.Red)
            {
                s.OverallStatus = VerdictStatus.NotEvaluated;
                s.OverallHeadline = "没有采到内存数据，内存部分无法评价";
                return;
            }
            if (!s.IsFormalAcceptanceEligible && s.OverallStatus != VerdictStatus.Red)
            {
                // A diagnostic run is asked "where does it come from", not "does it pass".
                switch (s.AttributionEvidenceLevel)
                {
                    case AttributionEvidence.Located: s.OverallStatus = VerdictStatus.Info; s.OverallHeadline = "找到了内存增长的来源"; return;
                    case AttributionEvidence.CategoryOnly: s.OverallStatus = VerdictStatus.Inconclusive; s.OverallHeadline = "只查到增长属于哪一类内存，没有查到具体代码"; return;
                    case AttributionEvidence.Conflict: s.OverallStatus = VerdictStatus.Inconclusive; s.OverallHeadline = "测量数字互相矛盾，不能确定增长来源"; return;
                    default: s.OverallStatus = VerdictStatus.NotEvaluated; s.OverallHeadline = "这次运行没有出现需要追查的内存增长"; return;
                }
            }

            var hits = relevant.Where(v => v.Status == s.OverallStatus).Select(v => HeadlineFor(v.Dimension, s)).ToList();
            string list = string.Join("，", hits);
            switch (s.OverallStatus)
            {
                case VerdictStatus.Red:
                case VerdictStatus.Yellow: s.OverallHeadline = list; break;
                case VerdictStatus.Inconclusive: s.OverallHeadline = "证据不足，还不能判断内存是否泄漏"; break;
                case VerdictStatus.NotEvaluated:
                    s.OverallHeadline = s.TotalRuns == 0 ? "第一轮完成之前就停止了"
                        : s.TrendEvaluated ? "已评价的部分全部通过"
                        : "运行正常，但时间太短，没有评价内存是否泄漏";
                    break;
                default: s.OverallHeadline = s.FinalState == "Aborted" ? "已跑的部分全部通过" : "全部通过"; break;
            }
        }

        private static string HeadlineFor(string dim, AnalysisSummary s)
        {
            switch (dim)
            {
                case "稳定性": return s.FinalState == "WatchdogKilled" ? "运行超时或超限，被强制终止" : "运行不稳定";
                case "内存安全水位": return "内存峰值过高";
                case "内存增长趋势": return s.AttributionLayers?.Breakdown?.Bucket6_HandleDelta >= 50 ? "系统资源在持续增长" : "内存在持续增长";
                case "速度与阶段慢态": return "算法变慢";
                case "结果一致性": return "算法结果前后不一致";
                default: return VerdictNames.For(dim);
            }
        }

        public static LoadedRunData LoadRunDirectory(string runDir)
        {
            var data = new LoadedRunData();

            string cfgPath = Path.Combine(runDir, "resolved-config.json");
            if (!File.Exists(cfgPath)) cfgPath = Path.Combine(runDir, "config.json");
            if (File.Exists(cfgPath))
                data.Config = Utilities.FromJson<StressConfig>(File.ReadAllText(cfgPath, Encoding.UTF8)) ?? new StressConfig();

            string envPath = Path.Combine(runDir, "environment.json");
            if (File.Exists(envPath))
                data.Environment = Utilities.FromJson<EnvironmentManifest>(File.ReadAllText(envPath, Encoding.UTF8));

            string hashPath = Path.Combine(runDir, "project-hashes.json");
            if (File.Exists(hashPath))
                data.Hashes = Utilities.FromJson<ProjectHashManifest>(File.ReadAllText(hashPath, Encoding.UTF8));

            // Support v1.2 layout (formal/ or attribution/) AND v1.0 legacy root layout
            string formalDir = Path.Combine(runDir, "formal");
            string attrDir = Path.Combine(runDir, "attribution");
            string dataDir = formalDir;
            if (!File.Exists(Path.Combine(formalDir, "runs.csv")))
            {
                if (File.Exists(Path.Combine(attrDir, "runs.csv")))
                    dataDir = attrDir;
                else if (File.Exists(Path.Combine(runDir, "runs.csv")))
                {
                    dataDir = runDir;
                    data.IsLegacyLayout = true;
                }
            }

            string sessPath = Path.Combine(dataDir, "session-summary.json");
            if (File.Exists(sessPath))
                data.Session = Utilities.FromJson<SessionSummary>(File.ReadAllText(sessPath, Encoding.UTF8)) ?? new SessionSummary();

            string startPath = Path.Combine(dataDir, MeasurementStart.FileName);
            if (File.Exists(startPath))
                data.MeasurementStart = Utilities.FromJson<MeasurementStart>(File.ReadAllText(startPath, Encoding.UTF8));

            string basePath = Path.Combine(dataDir, "baseline-snapshot.json");
            if (File.Exists(basePath))
                data.Baseline = Utilities.FromJson<BaselineSnapshot>(File.ReadAllText(basePath, Encoding.UTF8));

            string runsPath = Path.Combine(dataDir, "runs.csv");
            if (File.Exists(runsPath)) data.Runs = ReadRunsCsv(runsPath);

            string resPath = Path.Combine(dataDir, "resources.csv");
            if (!File.Exists(resPath)) resPath = Path.Combine(runDir, "resources.csv");
            if (File.Exists(resPath)) data.Resources = ReadResourcesCsv(resPath);

            string diffsPath = Path.Combine(dataDir, "output-diffs.csv");
            if (File.Exists(diffsPath)) data.Diffs = ReadDiffsCsv(diffsPath);

            string timingsPath = Path.Combine(dataDir, "tool-timings.csv");
            if (!File.Exists(timingsPath)) timingsPath = Path.Combine(attrDir, "tool-timings.csv");
            if (File.Exists(timingsPath)) data.ToolTimings = ToolTimingAccumulator.ReadCsv(timingsPath);

            string layersPath = Path.Combine(attrDir, "attribution-layers.json");
            if (File.Exists(layersPath))
                data.AttributionLayers = Utilities.FromJson<AttributionLayersReport>(File.ReadAllText(layersPath, Encoding.UTF8));

            string vmPath = Path.Combine(attrDir, "vm-regions-diff.csv");
            if (File.Exists(vmPath)) data.VmRegionDiffs = ReadVmDiffCsv(vmPath);

            string hndPath = Path.Combine(attrDir, "handles-diff.csv");
            if (File.Exists(hndPath)) data.HandleTypeDiffs = ReadHandleDiffCsv(hndPath);

            string mgdPath = Path.Combine(attrDir, "managed-heap-diff.json");
            if (File.Exists(mgdPath))
                data.ManagedHeapDiff = Utilities.FromJson<ManagedHeapDiffReport>(File.ReadAllText(mgdPath, Encoding.UTF8));

            string natPath = Path.Combine(attrDir, "native-alloc-top.json");
            if (File.Exists(natPath))
                data.NativeAllocTop = Utilities.FromJson<NativeAllocTopReport>(File.ReadAllText(natPath, Encoding.UTF8));

            string tlPath = Path.Combine(attrDir, "tool-timeline-attrib.json");
            if (File.Exists(tlPath))
                data.ToolTimeline = Utilities.FromJson<ToolTimelineAttributionReport>(File.ReadAllText(tlPath, Encoding.UTF8));

            data.ReloadCycles = ReloadCycleRecord.Read(Path.Combine(attrDir, ReloadCycleRecord.FileName));

            string bisPath = Path.Combine(attrDir, "tool-bisect-report.json");
            if (File.Exists(bisPath))
                data.ToolBisect = Utilities.FromJson<ToolBisectReport>(File.ReadAllText(bisPath, Encoding.UTF8));

            string dispPath = Path.Combine(runDir, "display", DisplayRunMetrics.FileName);
            if (File.Exists(dispPath))
                data.DisplayMetrics = Utilities.FromJson<DisplayRunMetrics>(File.ReadAllText(dispPath, Encoding.UTF8));

            return data;
        }

        private static Dictionary<string, int> HeaderMap(string headerLine)
        {
            var cols = Utilities.ParseCsvLine(headerLine);
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < cols.Count; i++) map[cols[i].Trim()] = i;
            return map;
        }

        private static string Col(List<string> fields, Dictionary<string, int> map, string name, string alt = null)
        {
            if (map.TryGetValue(name, out int idx) && idx < fields.Count) return fields[idx];
            if (alt != null && map.TryGetValue(alt, out int idx2) && idx2 < fields.Count) return fields[idx2];
            return "";
        }

        private static int ParseInt(string s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
        private static long ParseLong(string s) => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : 0;
        private static double ParseDouble(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0.0;

        public static List<long> ReadRunStarts(string runsCsv) =>
            File.Exists(runsCsv) ? ReadRunsCsv(runsCsv).Select(r => r.QpcStartTicks).Where(q => q > 0).ToList() : new List<long>();

        private static List<RunRecord> ReadRunsCsv(string path)
        {
            var list = new List<RunRecord>();
            using (var sr = new StreamReader(path, Encoding.UTF8))
            {
                string header = sr.ReadLine();
                if (header == null) return list;
                var map = HeaderMap(header);
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var f = Utilities.ParseCsvLine(line);
                    list.Add(new RunRecord
                    {
                        Seq = ParseInt(Col(f, map, "seq")),
                        StartUtc = Col(f, map, "start_utc"),
                        EndUtc = Col(f, map, "end_utc"),
                        QpcStartTicks = ParseLong(Col(f, map, "qpc_start_ticks")),
                        QpcEndTicks = ParseLong(Col(f, map, "qpc_end_ticks")),
                        ElapsedMs = ParseDouble(Col(f, map, "elapsed_ms")),
                        ExtractionMs = ParseDouble(Col(f, map, "extraction_ms")),
                        Outcome = Col(f, map, "outcome"),
                        RootStatus = Col(f, map, "root_status"),
                        Message = Col(f, map, "message"),
                        NodesTotal = ParseInt(Col(f, map, "nodes_total")),
                        NodesNonAccept = ParseInt(Col(f, map, "nodes_nonaccept")),
                        StatusChanged = ParseInt(Col(f, map, "status_changed")),
                        ScalarTracked = ParseInt(Col(f, map, "scalar_tracked")),
                        ScalarChanged = ParseInt(Col(f, map, "scalar_changed")),
                        MaxAbsDiff = ParseDouble(Col(f, map, "max_abs_diff")),
                        ScalarHash = Col(f, map, "scalar_hash"),
                        StatusHash = Col(f, map, "status_hash"),
                        Error = Col(f, map, "error")
                    });
                }
            }
            return list;
        }

        private static double? ParseGpu(string cell, bool legacy)
        {
            if (string.IsNullOrWhiteSpace(cell)) return null;
            double v = ParseDouble(cell);
            return legacy && v == 0.0 ? (double?)null : v;
        }

        public static List<ResourceSample> ReadResourcesCsv(string path)
        {
            var list = new List<ResourceSample>();
            using (var sr = new StreamReader(path, Encoding.UTF8))
            {
                string header = sr.ReadLine();
                if (header == null) return list;
                var map = HeaderMap(header);
                // Files written before the "not collected" change stored 0 for "no reading"; that 0 carries no information.
                bool legacyGpu = map.ContainsKey("gpu_util_pct");
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var f = Utilities.ParseCsvLine(line);
                    list.Add(new ResourceSample
                    {
                        Sample = ParseInt(Col(f, map, "sample")),
                        TsUtc = Col(f, map, "ts_utc"),
                        QpcTicks = ParseLong(Col(f, map, "qpc_ticks")),
                        ElapsedSeconds = ParseDouble(Col(f, map, "elapsed_s")),
                        Pid = ParseInt(Col(f, map, "pid")),
                        ChildProcessCount = ParseInt(Col(f, map, "child_procs")),
                        PrivateBytes = ParseLong(Col(f, map, "private_bytes")),
                        PrivatePeakBytes = ParseLong(Col(f, map, "private_peak_bytes", "private_peak")),
                        WorkingSetBytes = ParseLong(Col(f, map, "working_set_bytes")),
                        PeakWorkingSetBytes = ParseLong(Col(f, map, "peak_working_set_bytes")),
                        HardPageFaultsDelta = ParseLong(Col(f, map, "hard_page_faults_delta", "page_faults")),
                        HandleCount = ParseInt(Col(f, map, "handle_count")),
                        GdiObjects = ParseInt(Col(f, map, "gdi_objects")),
                        UserObjects = ParseInt(Col(f, map, "user_objects")),
                        ThreadCount = ParseInt(Col(f, map, "thread_count")),
                        ProcCpuMs = ParseDouble(Col(f, map, "proc_cpu_ms", "cpu_ms")),
                        ProcCpuPctTotal = ParseDouble(Col(f, map, "proc_cpu_pct_total", "cpu_pct")),
                        SysCpuPct = ParseDouble(Col(f, map, "sys_cpu_pct")),
                        TopOtherProc = Col(f, map, "top_other_proc"),
                        CpuFreqMhz = ParseDouble(Col(f, map, "cpu_freq_mhz")),
                        AvailPhysMb = ParseDouble(Col(f, map, "avail_phys_mb")),
                        CommitAvailMb = ParseDouble(Col(f, map, "commit_avail_mb")),
                        Gen2Count = int.TryParse(Col(f, map, "gen2_count"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int g2) ? g2 : (int?)null,
                        GpuDedicatedMb = ParseGpu(Col(f, map, "gpu_dedicated_mb"), legacyGpu),
                        GpuSharedMb = ParseGpu(Col(f, map, "gpu_shared_mb"), legacyGpu),
                        State = Col(f, map, "state"),
                        Iteration = ParseInt(Col(f, map, "iteration")),
                        Alive = Col(f, map, "alive") == "1" || Col(f, map, "alive").Equals("true", StringComparison.OrdinalIgnoreCase)
                    });
                }
            }
            return list;
        }

        private static List<OutputDiffRecord> ReadDiffsCsv(string path)
        {
            var list = new List<OutputDiffRecord>();
            using (var sr = new StreamReader(path, Encoding.UTF8))
            {
                string header = sr.ReadLine();
                if (header == null) return list;
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var f = Utilities.ParseCsvLine(line);
                    if (f.Count < 5) continue;
                    double? diff = null;
                    if (f.Count >= 6 && double.TryParse(f[5], NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                        diff = dv;
                    list.Add(new OutputDiffRecord
                    {
                        Seq = ParseInt(f[0]),
                        Kind = f[1],
                        Key = f[2],
                        BaselineValue = f[3],
                        ActualValue = f[4],
                        AbsDiff = diff
                    });
                }
            }
            return list;
        }

        private static List<VmRegionDiffRecord> ReadVmDiffCsv(string path)
        {
            var list = new List<VmRegionDiffRecord>();
            using (var sr = new StreamReader(path, Encoding.UTF8))
            {
                sr.ReadLine();
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var f = Utilities.ParseCsvLine(line);
                    if (f.Count < 8) continue;
                    list.Add(new VmRegionDiffRecord
                    {
                        Category = f[0],
                        SubDetail = f[1],
                        BaselineBytes = ParseLong(f[2]),
                        EndBytes = ParseLong(f[3]),
                        DeltaBytes = ParseLong(f[4]),
                        BaselineRegionCount = ParseInt(f[5]),
                        EndRegionCount = ParseInt(f[6]),
                        DeltaRegionCount = ParseInt(f[7])
                    });
                }
            }
            return list;
        }

        private static List<HandleTypeDiffRecord> ReadHandleDiffCsv(string path)
        {
            var list = new List<HandleTypeDiffRecord>();
            using (var sr = new StreamReader(path, Encoding.UTF8))
            {
                sr.ReadLine();
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var f = Utilities.ParseCsvLine(line);
                    if (f.Count < 4) continue;
                    list.Add(new HandleTypeDiffRecord
                    {
                        TypeName = f[0],
                        BaselineCount = ParseInt(f[1]),
                        EndCount = ParseInt(f[2]),
                        DeltaCount = ParseInt(f[3])
                    });
                }
            }
            return list;
        }
    }
}
