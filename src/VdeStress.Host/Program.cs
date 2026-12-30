using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using VdeStress.Attribution;
using VdeStress.Common;

namespace VdeStress.Host
{
    public static class Program
    {
        public static int Main(string[] args)
        {
            try
            {
                var opts = ParseArgs(args);
                string action = opts.TryGetValue("action", out var a) ? a : "run";
                string configPath = opts.TryGetValue("config", out var c) ? c : "";
                string runDir = opts.TryGetValue("run-dir", out var r) ? r : "";
                string workingProject = opts.TryGetValue("working-project", out var w) ? w : "";
                string mmfName = opts.TryGetValue("mmf", out var m) ? m : "";
                string syncPrefix = opts.TryGetValue("sync-prefix", out var sp) ? sp : "";

                if (string.IsNullOrEmpty(configPath) || !File.Exists(configPath))
                {
                    Console.Error.WriteLine("Missing --config file.");
                    return ExitCodes.PreflightError;
                }

                var config = Utilities.FromJson<StressConfig>(File.ReadAllText(configPath, Encoding.UTF8));
                if (string.IsNullOrEmpty(workingProject)) workingProject = config.ProjectPath;
                if (!string.IsNullOrEmpty(runDir)) runDir = Path.GetFullPath(runDir);
                if (!string.IsNullOrEmpty(workingProject) && !workingProject.StartsWith("mock://", StringComparison.OrdinalIgnoreCase))
                    workingProject = Path.GetFullPath(workingProject);
                string outFilePath = opts.TryGetValue("out", out var outFile) && !string.IsNullOrEmpty(outFile) ? Path.GetFullPath(outFile) : "";

                int stackBytes = Math.Max(4, config.WorkerStackSizeMB) * 1024 * 1024;
                int exitCode = 0;
                Exception workerException = null;

                var staThread = new Thread(() =>
                {
                    try
                    {
                        if (action.Equals("preflight", StringComparison.OrdinalIgnoreCase))
                        {
                            exitCode = RunPreflight(config, workingProject, outFilePath);
                        }
                        else if (action.Equals("verify", StringComparison.OrdinalIgnoreCase))
                        {
                            exitCode = VerifyCases.Run(config, opts["batch"], runDir, () => CreateAdapter(config));
                        }
                        else
                        {
                            exitCode = RunExecution(config, workingProject, runDir, mmfName, syncPrefix);
                        }
                    }
                    catch (Exception ex)
                    {
                        workerException = ex;
                        exitCode = ExitCodes.Fail;
                    }
                }, stackBytes);

                staThread.SetApartmentState(ApartmentState.STA);
                staThread.IsBackground = false;
                staThread.Start();
                staThread.Join();

                if (workerException != null)
                {
                    Console.Error.WriteLine("HOST_UNHANDLED_EXCEPTION: " + workerException);
                }
                return exitCode;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("HOST_BOOTSTRAP_ERROR: " + ex);
                return ExitCodes.Fail;
            }
        }

        private static IToolBlockAdapter CreateAdapter(StressConfig config)
        {
            return string.Equals(config.TargetKind, "mock", StringComparison.OrdinalIgnoreCase)
                ? (IToolBlockAdapter)new MockToolBlockAdapter()
                : new VdeToolBlockAdapter();
        }

        private static int RunPreflight(StressConfig config, string projectPath, string outPath)
        {
            using (var adapter = CreateAdapter(config))
            {
                var report = adapter.InspectProject(config, projectPath);
                if (!string.IsNullOrEmpty(outPath))
                    Utilities.WriteJsonAtomic(outPath, report);
                else
                    Console.WriteLine(Utilities.ToJson(report));
                return report.Passed ? ExitCodes.Pass : ExitCodes.PreflightError;
            }
        }

        private static int RunExecution(StressConfig config, string workingProject, string runDir, string mmfName, string syncPrefix)
        {
            if (config.Mode.Equals("reload", StringComparison.OrdinalIgnoreCase))
                return ReloadCycles.Run(config, workingProject, runDir, mmfName, () => CreateAdapter(config));

            bool isFormal = config.Mode.Equals("formal", StringComparison.OrdinalIgnoreCase);
            bool isDiagnose = config.Mode.Equals("diagnose", StringComparison.OrdinalIgnoreCase);
            bool isBisect = config.Mode.Equals("bisect", StringComparison.OrdinalIgnoreCase);

            string dataDir = isFormal ? Path.Combine(runDir, "formal") : Path.Combine(runDir, "attribution");
            string attrDir = Path.Combine(runDir, "attribution");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(attrDir);

            SharedStateChannel mmf = !string.IsNullOrEmpty(mmfName) ? SharedStateChannel.OpenExisting(mmfName) : null;
            var shared = mmf != null ? mmf.Read() : new SharedRunState
            {
                Magic = SharedStateChannel.ExpectedMagic,
                Version = 1,
                QpcFreq = Win32Native.GetQpcFrequency(),
                QpcT0 = Win32Native.GetQpcTicks()
            };
            shared.HostPid = Process.GetCurrentProcess().Id;
            shared.StateCode = (int)RunStateCode.Initializing;
            shared.LastHeartbeatQpc = Win32Native.GetQpcTicks();
            mmf?.Write(ref shared);

            var summary = new SessionSummary
            {
                Mode = config.Mode,
                TargetKind = config.TargetKind,
                HostPid = shared.HostPid,
                StartUtc = DateTime.UtcNow.ToString("o")
            };

            var layers = new AttributionLayersReport { Mode = config.Mode };
            VmSnapshot vmWarmup = null;
            HandleSnapshot hndWarmup = null;
            ToolTimelineLedger ledger = null;
            var etwMarkers = new List<EtwMarker>();

            void AddEtwMarker(string name)
            {
                if (!config.UseEtwNativeTracking) return;
                etwMarkers.Add(EtwMarkers.Emit(name));
                Utilities.WriteJsonAtomic(Path.Combine(attrDir, EtwContext.MarkerFileName), etwMarkers);
            }

            // Created before the first snapshot so that its buffer is never mistaken for growth.
            if ((isDiagnose || isBisect) && config.BisectStrategy != "bisect")
                ledger = new ToolTimelineLedger(Win32Native.GetQpcFrequency());

            // Checkpoint 0: ColdStart (before loading ToolBlock)
            layers.Checkpoints.Add(CaptureCheckpoint("ColdStart", 0, forcedGc: false, note: "加载工程前基线"));

            long qInitStart = Win32Native.GetQpcTicks();
            shared.StateCode = (int)RunStateCode.Loading;
            shared.LastHeartbeatQpc = qInitStart;
            mmf?.Write(ref shared);

            var adapter = CreateAdapter(config);
            adapter.InitializeAndLoad(config, workingProject);
            RenderDisplaySession displaySession = config.WithRender ? new RenderDisplaySession(config, runDir) : null;

            long qInitEnd = Win32Native.GetQpcTicks();
            summary.InitDurationSeconds = (qInitEnd - qInitStart) / (double)Math.Max(1, shared.QpcFreq);

            // Checkpoint 1: PostLoad
            layers.Checkpoints.Add(CaptureCheckpoint("PostLoad", 0, forcedGc: false, note: "加载工程后、首次运行前"));

            // Enable per-tool timeline capture in diagnose / bisect modes
            if (ledger != null) adapter.EnablePerToolTimeline(ledger);

            // Prepare CSV writers
            string runsCsvPath = Path.Combine(dataDir, "runs.csv");
            string diffsCsvPath = Path.Combine(dataDir, "output-diffs.csv");
            string baselinePath = Path.Combine(dataDir, "baseline-snapshot.json");
            string toolTimingsCsvPath = Path.Combine(dataDir, "tool-timings.csv");
            var toolTimings = new ToolTimingAccumulator(reservoirSize: 1024);

            BaselineSnapshot baseline = null;
            Dictionary<string, double?> baselineNumerics = new Dictionary<string, double?>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(config.ExternalBaselinePath) && File.Exists(config.ExternalBaselinePath))
            {
                baseline = Utilities.FromJson<BaselineSnapshot>(File.ReadAllText(config.ExternalBaselinePath, Encoding.UTF8));
                foreach (var kv in baseline.ScalarValues)
                {
                    if (double.TryParse(kv.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                        baselineNumerics[kv.Key] = dv;
                }
            }

            shared.StateCode = (int)RunStateCode.Running;
            mmf?.Write(ref shared);

            long loopStartQpc = Win32Native.GetQpcTicks();
            long firstRunQpc = 0;
            long lastRunEndQpc = loopStartQpc;
            bool warmupCaptured = false;
            // Set while the runs between the aligning collection and the start of the measurement are passing.
            MeasurementStart settling = null;
            long settleFromQpc = 0;
            const int minSettleRuns = 3;
            bool abortedByUser = false;
            int seq = 0;
            var probes = new List<GrowthProbe>();
            long lastProbeQpc = 0;

            void AddProbe(LayerCheckpoint c)
            {
                probes.Add(new GrowthProbe { Iteration = c.Iteration, PrivateBytes = c.PrivateBytes, ManagedLiveBytes = c.ManagedLiveBytes, HandleCount = c.HandleCount });
                lastProbeQpc = Win32Native.GetQpcTicks();
            }

            using (var runsWriter = new StreamWriter(new FileStream(runsCsvPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)))
            using (var diffsWriter = new StreamWriter(new FileStream(diffsCsvPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)))
            {
                runsWriter.WriteLine("seq,start_utc,end_utc,qpc_start_ticks,qpc_end_ticks,elapsed_ms,extraction_ms,outcome,root_status,message,nodes_total,nodes_nonaccept,status_changed,scalar_tracked,scalar_changed,max_abs_diff,scalar_hash,status_hash,error");
                diffsWriter.WriteLine("seq,kind,key,baseline_value,actual_value,abs_diff");
                runsWriter.Flush();
                diffsWriter.Flush();

                while (true)
                {
                    // Check stop request via MMF
                    if (mmf != null && mmf.IsStopRequested)
                    {
                        abortedByUser = true;
                        break;
                    }

                    double elapsedWall = (Win32Native.GetQpcTicks() - loopStartQpc) / (double)Math.Max(1, shared.QpcFreq);
                    if (config.DurationSeconds > 0 && seq > 0 && elapsedWall >= config.DurationSeconds) break;
                    if (config.MaxIterations > 0 && seq >= config.MaxIterations) break;

                    seq++;
                    bool extractScalars = (config.HighFreqScalarSampleEveryN <= 1) || (seq == 1) || (seq % config.HighFreqScalarSampleEveryN == 0);

                    string startUtc = DateTime.UtcNow.ToString("o");
                    long qStart = Win32Native.GetQpcTicks();
                    if (seq == 1)
                    {
                        firstRunQpc = qStart;
                        summary.FirstRunStartUtc = startUtc;
                    }

                    shared.Iteration = seq;
                    shared.RunInProgress = 1;
                    shared.Gen2Count = GC.CollectionCount(2);
                    shared.LastRunStartQpc = qStart;
                    shared.LastHeartbeatQpc = qStart;
                    mmf?.Write(ref shared);

                    ToolRunCapture cap = adapter.ExecuteOnce(seq, extractScalars);
                    if (displaySession != null)
                    {
                        bool isLastPlanned = config.MaxIterations > 0 && seq >= config.MaxIterations;
                        displaySession.RenderFrame(seq, adapter.CreateLastRunRecord(), forceCaptureSnapshot: seq == 1 || isLastPlanned);
                    }

                    for (int ti = 0; ti < cap.NodeTimings.Count; ti++)
                    {
                        var nt = cap.NodeTimings[ti];
                        toolTimings.Record(nt.ToolPath, nt.ToolType, nt.IsBlock, nt.TotalMs, nt.ProcessingMs);
                    }

                    // Time the project itself. Reading hundreds of results through reflection afterwards is this tool's cost.
                    long qExtStart = cap.QpcRunEnd;
                    long qRunEnd = cap.QpcRunEnd;
                    qStart = cap.QpcRunStart;
                    double elapsedMs = (qRunEnd - qStart) * 1000.0 / Math.Max(1, shared.QpcFreq);
                    string endUtc = DateTime.UtcNow.ToString("o");

                    // Reading and comparing the results is timed separately as extraction_ms
                    int statusChanged = 0;
                    int scalarChanged = 0;
                    double maxAbsDiff = 0.0;

                    if (baseline == null && (cap.Outcome == "OK" || cap.Outcome == "Reject" || cap.Outcome == "AcceptWithWarn"))
                    {
                        baseline = new BaselineSnapshot
                        {
                            BaselineSeq = seq,
                            CapturedUtc = endUtc,
                            RootStatus = cap.RootStatus,
                            NodeStatuses = new Dictionary<string, string>(cap.NodeStatuses, StringComparer.Ordinal),
                            ScalarValues = new Dictionary<string, string>(cap.ScalarValues, StringComparer.Ordinal),
                            UncheckedNonScalarOutputs = new List<string>(cap.UncheckedNonScalarOutputs)
                        };
                        foreach (var kv in cap.ScalarNumerics) baselineNumerics[kv.Key] = kv.Value;
                        Utilities.WriteJsonAtomic(baselinePath, baseline);
                    }
                    else if (baseline != null)
                    {
                        foreach (var kv in baseline.NodeStatuses)
                        {
                            cap.NodeStatuses.TryGetValue(kv.Key, out string actual);
                            actual = actual ?? "<missing>";
                            if (!string.Equals(kv.Value, actual, StringComparison.Ordinal))
                            {
                                statusChanged++;
                                diffsWriter.WriteLine($"{seq},NodeStatus,{Utilities.CsvEscape(kv.Key)},{Utilities.CsvEscape(kv.Value)},{Utilities.CsvEscape(actual)},");
                            }
                        }

                        if (extractScalars)
                        {
                            foreach (var kv in baseline.ScalarValues)
                            {
                                cap.ScalarValues.TryGetValue(kv.Key, out string actual);
                                actual = actual ?? "<missing>";
                                if (!string.Equals(kv.Value, actual, StringComparison.Ordinal))
                                {
                                    scalarChanged++;
                                    double? diff = null;
                                    if (baselineNumerics.TryGetValue(kv.Key, out var bNum) && bNum.HasValue &&
                                        cap.ScalarNumerics.TryGetValue(kv.Key, out var aNum) && aNum.HasValue)
                                    {
                                        diff = Math.Abs(aNum.Value - bNum.Value);
                                        if (diff.Value > maxAbsDiff) maxAbsDiff = diff.Value;
                                    }
                                    string diffStr = diff.HasValue ? diff.Value.ToString("G17", CultureInfo.InvariantCulture) : "";
                                    diffsWriter.WriteLine($"{seq},Scalar,{Utilities.CsvEscape(kv.Key)},{Utilities.CsvEscape(kv.Value)},{Utilities.CsvEscape(actual)},{diffStr}");
                                }
                            }
                        }
                    }

                    string statusHash = ComputeMapHash(cap.NodeStatuses);
                    string scalarHash = extractScalars ? ComputeMapHash(cap.ScalarValues) : "";
                    long qExtEnd = Win32Native.GetQpcTicks();
                    double extractionMs = (qExtEnd - qExtStart) * 1000.0 / Math.Max(1, shared.QpcFreq);

                    runsWriter.WriteLine(string.Join(",",
                        seq.ToString(CultureInfo.InvariantCulture),
                        startUtc,
                        endUtc,
                        qStart.ToString(CultureInfo.InvariantCulture),
                        qRunEnd.ToString(CultureInfo.InvariantCulture),
                        elapsedMs.ToString("F4", CultureInfo.InvariantCulture),
                        extractionMs.ToString("F4", CultureInfo.InvariantCulture),
                        Utilities.CsvEscape(cap.Outcome),
                        Utilities.CsvEscape(cap.RootStatus),
                        Utilities.CsvEscape(cap.Message),
                        cap.NodesTotal.ToString(CultureInfo.InvariantCulture),
                        cap.NodesNonAccept.ToString(CultureInfo.InvariantCulture),
                        statusChanged.ToString(CultureInfo.InvariantCulture),
                        cap.ScalarValues.Count.ToString(CultureInfo.InvariantCulture),
                        scalarChanged.ToString(CultureInfo.InvariantCulture),
                        maxAbsDiff.ToString("G17", CultureInfo.InvariantCulture),
                        scalarHash,
                        statusHash,
                        Utilities.CsvEscape(cap.Error)));

                    if (seq % 10 == 0 || statusChanged > 0 || scalarChanged > 0 || cap.Outcome != "OK")
                    {
                        runsWriter.Flush();
                        diffsWriter.Flush();
                    }
                    if (seq == 1 || seq % 200 == 0)
                    {
                        if (toolTimings.HasAny)
                            toolTimings.WriteCsv(toolTimingsCsvPath, seq > 0 ? (summary.PureAlgorithmSeconds * 1000.0 / seq) : 0.0);
                    }

                    // Update summary counters
                    summary.TotalIterations = seq;
                    summary.PureAlgorithmSeconds += elapsedMs / 1000.0;
                    if (cap.Outcome == "OK" || cap.Outcome == "AcceptWithWarn") { summary.ValidIterations++; summary.AcceptCount++; }
                    else if (cap.Outcome == "Reject") { summary.ValidIterations++; summary.RejectCount++; }
                    else if (cap.Outcome == "ToolException") { summary.ToolExceptionCount++; }
                    else { summary.RootExceptionCount++; }

                    lastRunEndQpc = qRunEnd;
                    summary.LastRunEndUtc = endUtc;

                    shared.RunInProgress = 0;
                    shared.Gen2Count = GC.CollectionCount(2);
                    shared.LastRunEndQpc = qRunEnd;
                    shared.LastElapsedMs = elapsedMs;
                    shared.LastHeartbeatQpc = qExtEnd;
                    mmf?.Write(ref shared);

                    // STA message pump discipline between iterations
                    if (config.StaPumpMessages)
                    {
                        Win32Native.PumpPendingStaMessages(32);
                    }

                    // Warmup end checkpoint (guard against WarmupSeconds >= DurationSeconds)
                    int effectiveWarmupS = config.WarmupSeconds;
                    if (config.DurationSeconds > 0 && effectiveWarmupS >= config.DurationSeconds)
                        effectiveWarmupS = Math.Max(1, config.DurationSeconds / 4);

                    bool warmupReached = !warmupCaptured && (
                        (config.WarmupIterations > 0 && seq >= config.WarmupIterations) ||
                        (config.WarmupIterations <= 0 && ((qRunEnd - loopStartQpc) / (double)Math.Max(1, shared.QpcFreq)) >= effectiveWarmupS));

                    if (settling != null && seq - settling.BaselineIteration >= minSettleRuns &&
                        (qRunEnd - settleFromQpc) / (double)Math.Max(1, shared.QpcFreq) >= RunPlanAdvisor.SettleSeconds(config.DurationSeconds, effectiveWarmupS))
                    {
                        settling.Iteration = seq + 1;
                        settling.Utc = DateTime.UtcNow.ToString("o");
                        settling.QpcTicks = Win32Native.GetQpcTicks();
                        Utilities.WriteJsonAtomic(Path.Combine(dataDir, MeasurementStart.FileName), settling);
                        settling = null;
                    }

                    if (config.GrowthProbes && probes.Count > 0 && GrowthProbe.IsDue(
                        seq - probes[probes.Count - 1].Iteration, (qRunEnd - lastProbeQpc) / (double)Math.Max(1, shared.QpcFreq),
                        config.MaxIterations > 0 ? config.MaxIterations - probes[0].Iteration : 0, config.DurationSeconds - effectiveWarmupS))
                    {
                        ForceFullCompactGc();
                        AddProbe(CaptureCheckpoint("Probe", seq, forcedGc: true, note: ""));
                        shared.LastHeartbeatQpc = lastProbeQpc;
                        mmf?.Write(ref shared);
                    }

                    if (warmupReached)
                    {
                        warmupCaptured = true;
                        if (isDiagnose || isBisect)
                        {
                            // In Mode B/C diagnostic runs, force GC right at warmup end for crisp managed/native baseline
                            ForceFullCompactGc();
                            layers.Checkpoints.Add(CaptureCheckpoint("WarmupEnd", seq, forcedGc: true, note: "诊断模式预热结束（GC后基线）"));
                            if (config.GrowthProbes) AddProbe(layers.Checkpoints[layers.Checkpoints.Count - 1]);
                            // Clear per-tool timeline accrued during warmup so Mode C only counts post-warmup steady growth
                            ledger?.Reset();
                            // Mark the trace after the collection: what it freed was allocated during warm-up.
                            AddEtwMarker(EtwMarkers.Warmup);
                            SignalAndWaitController(syncPrefix, "WarmupReady", "WarmupContinue");
                        }
                        else
                        {
                            // The end of the run is measured after a forced collection. Measuring the start without one
                            // compares two different things, so collect here, before the measured phase begins.
                            if (config.AlignBaseline) ForceFullCompactGc();
                            layers.Checkpoints.Add(CaptureCheckpoint("WarmupEnd", seq, forcedGc: config.AlignBaseline,
                                note: config.AlignBaseline ? "预热结束，强制回收后（正式计时开始之前）" : "预热结束，未回收"));
                            vmWarmup = VmAndHandleInspector.CaptureVmSnapshot(shared.HostPid);
                            hndWarmup = VmAndHandleInspector.CaptureHandleSnapshot(shared.HostPid);
                            if (config.AlignBaseline)
                            {
                                settleFromQpc = Win32Native.GetQpcTicks();
                                settling = new MeasurementStart { BaselineIteration = seq, PauseSeconds = (settleFromQpc - qExtEnd) / (double)Math.Max(1, shared.QpcFreq) };
                                shared.Gen2Count = GC.CollectionCount(2);
                                shared.LastHeartbeatQpc = settleFromQpc;
                                mmf?.Write(ref shared);
                            }
                        }
                    }
                }

                runsWriter.Flush();
                diffsWriter.Flush();
            }

            if (toolTimings.HasAny)
            {
                double meanRunMs = summary.TotalIterations > 0 ? (summary.PureAlgorithmSeconds * 1000.0 / summary.TotalIterations) : 0.0;
                toolTimings.WriteCsv(toolTimingsCsvPath, meanRunMs);
            }
            if (displaySession != null)
            {
                // Capture one final snapshot before sealing so FirstLastDiff always compares the actual end of the run
                if (seq > 1)
                    displaySession.RenderFrame(seq, adapter.CreateLastRunRecord(), forceCaptureSnapshot: true);
                double wallForDisp = firstRunQpc > 0 ? (lastRunEndQpc - firstRunQpc) / (double)Math.Max(1, shared.QpcFreq) : 0.0;
                displaySession.FinalizeAndWrite(runDir, wallForDisp);
            }

            // Seal formal phase BEFORE any post-run attribution GC!
            summary.ActualRunWallSeconds = firstRunQpc > 0
                ? (lastRunEndQpc - firstRunQpc) / (double)Math.Max(1, shared.QpcFreq)
                : 0.0;
            summary.FormalDataSealed = true;
            summary.FinalState = abortedByUser ? "Aborted" : "Completed";

            // Persist the sealed result NOW: if attribution / Dispose() below hangs and the watchdog has to kill us,
            // the measured data must still say how the measurement itself ended.
            summary.EndUtc = DateTime.UtcNow.ToString("o");
            Utilities.WriteJsonAtomic(Path.Combine(dataDir, "session-summary.json"), summary);

            shared.FormalSealed = 1;
            shared.StateCode = (int)(abortedByUser ? RunStateCode.Aborted : RunStateCode.FormalSealed);
            shared.LastHeartbeatQpc = Win32Native.GetQpcTicks();
            mmf?.Write(ref shared);

            // If warmup was shorter than test duration (e.g. early abort), ensure a fallback warmup checkpoint exists
            if (!warmupCaptured)
            {
                var postLoad = layers.Checkpoints.FirstOrDefault(x => x.Stage == "PostLoad");
                if (postLoad != null)
                {
                    layers.Checkpoints.Add(new LayerCheckpoint
                    {
                        Stage = "WarmupEnd",
                        TimestampUtc = postLoad.TimestampUtc,
                        Iteration = 0,
                        ForcedGc = false,
                        PrivateBytes = postLoad.PrivateBytes,
                        WorkingSetBytes = postLoad.WorkingSetBytes,
                        ManagedLiveBytes = postLoad.ManagedLiveBytes,
                        ClrCommittedBytes = postLoad.ClrCommittedBytes,
                        ClrReservedBytes = postLoad.ClrReservedBytes,
                        ClrLohBytes = postLoad.ClrLohBytes,
                        HandleCount = postLoad.HandleCount,
                        GdiObjects = postLoad.GdiObjects,
                        UserObjects = postLoad.UserObjects,
                        ThreadCount = postLoad.ThreadCount,
                        GpuDedicatedMb = postLoad.GpuDedicatedMb,
                        Note = "运行未满预热时长，回退采用 PostLoad 作为拆账基线"
                    });
                }
                if (vmWarmup == null) vmWarmup = VmAndHandleInspector.CaptureVmSnapshot(shared.HostPid);
                if (hndWarmup == null) hndWarmup = VmAndHandleInspector.CaptureHandleSnapshot(shared.HostPid);
            }

            // Save the call intervals now; the per-tool totals follow once the real growth is known (Mode B / C)
            if (isDiagnose || isBisect)
                Utilities.WriteJsonAtomic(Path.Combine(attrDir, "tool-intervals.json"), ledger?.Intervals() ?? new List<ToolExecutionInterval>());

            // ===== Seamless Post-Run Attribution Phase (Stage 0 -> Stage 1 GC+LOH -> Stage 2 Dispose/Clear+GC) =====
            if (config.EnablePostRunAttribution || isDiagnose || isBisect)
            {
                shared.StateCode = (int)RunStateCode.PostAttribution;
                shared.LastHeartbeatQpc = Win32Native.GetQpcTicks();
                mmf?.Write(ref shared);

                // Stage 0: Formal End snapshot (before forced GC)
                layers.Checkpoints.Add(CaptureCheckpoint("Stage0_FormalEnd", seq, forcedGc: false, note: "正式阶段封存瞬间（强制GC前）"));

                // Stage 1: Forced full blocking compacting GC + LOH compaction (ToolBlock still alive)
                ForceFullCompactGc();
                layers.Checkpoints.Add(CaptureCheckpoint("Stage1_PostGc", seq, forcedGc: true, note: "强制完整GC+LOH压缩后（仍持有ToolBlock）"));
                if (probes.Count > 0)
                {
                    if (seq > probes[probes.Count - 1].Iteration) AddProbe(layers.Checkpoints[layers.Checkpoints.Count - 1]);
                    Utilities.WriteJsonAtomic(Path.Combine(attrDir, GrowthProbe.FileName), probes);
                }

                // Capture Mode A VM & Handle diff at Stage 1 (while ToolBlock still alive)
                if (isFormal && vmWarmup != null && hndWarmup != null)
                {
                    var vmEnd = VmAndHandleInspector.CaptureVmSnapshot(shared.HostPid);
                    var hndEnd = VmAndHandleInspector.CaptureHandleSnapshot(shared.HostPid);
                    WriteVmDiffCsv(Path.Combine(attrDir, "vm-regions-diff.csv"), VmAndHandleInspector.DiffVmSnapshots(vmWarmup, vmEnd));
                    WriteHandleDiffCsv(Path.Combine(attrDir, "handles-diff.csv"), VmAndHandleInspector.DiffHandleSnapshots(hndWarmup, hndEnd));
                }

                // In Mode B/C, notify controller to take ClrMD Snapshot B + GC Roots + VM/Handle diff BEFORE Disposing ToolBlock!
                if (isDiagnose || isBisect)
                {
                    var warmCp = layers.Checkpoints.First(x => x.Stage == "WarmupEnd");
                    var endCp = layers.Checkpoints[layers.Checkpoints.Count - 1];
                    if (ledger != null)
                    {
                        var timeline = ledger.BuildReport(endCp.ManagedLiveBytes - warmCp.ManagedLiveBytes, endCp.PrivateBytes - warmCp.PrivateBytes);
                        Utilities.WriteJsonAtomic(Path.Combine(attrDir, "tool-timeline-attrib.json"), timeline);
                    }
                    AddEtwMarker(EtwMarkers.End);
                    SignalAndWaitController(syncPrefix, "EndReady", "EndContinue");
                }

                // Dispose() of a third-party ToolBlock is the step most likely to hang: save what we have first
                // (no Breakdown yet - it needs the post-release checkpoints).
                Utilities.WriteJsonAtomic(Path.Combine(attrDir, "attribution-layers.json"),
                    new AttributionLayersReport { Mode = layers.Mode, Checkpoints = layers.Checkpoints, Breakdown = null });
                shared.LastHeartbeatQpc = Win32Native.GetQpcTicks();
                mmf?.Write(ref shared);

                // Stage 2a: Explicit Dispose of ToolBlock (and M7 display window if active)
                displaySession?.Dispose();
                displaySession = null;
                adapter.Dispose();
                layers.Checkpoints.Add(CaptureCheckpoint("Stage2a_PostDispose", seq, forcedGc: false, note: "显式调用 ToolBlock.Dispose() 后"));

                // Stage 2b: Clear all references + full GC + finalizers + full GC
                adapter.ReleaseAllReferences();
                adapter = null;
                ForceFullCompactGc();
                layers.Checkpoints.Add(CaptureCheckpoint("Stage2b_PostClearAndGc", seq, forcedGc: true, note: "清空全部引用并二次完整GC+终结器后"));

                layers.Breakdown = ComputeSixBuckets(layers.Checkpoints);
                Utilities.WriteJsonAtomic(Path.Combine(attrDir, "attribution-layers.json"), layers);
            }
            else
            {
                displaySession?.Dispose();
                displaySession = null;
                adapter.Dispose();
                adapter.ReleaseAllReferences();
            }

            summary.EndUtc = DateTime.UtcNow.ToString("o");
            Utilities.WriteJsonAtomic(Path.Combine(dataDir, "session-summary.json"), summary);

            shared.StateCode = (int)(abortedByUser ? RunStateCode.Aborted : RunStateCode.Completed);
            shared.LastHeartbeatQpc = Win32Native.GetQpcTicks();
            mmf?.Write(ref shared);
            mmf?.Dispose();

            return abortedByUser ? ExitCodes.UserAborted : ExitCodes.Pass;
        }

        internal static void ForceFullCompactGc()
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        internal static LayerCheckpoint CaptureCheckpoint(string stage, int iter, bool forcedGc, string note)
        {
            IntPtr hProc = new IntPtr(-1);
            int selfPid;
            int threadCount;
            using (var proc = Process.GetCurrentProcess())
            {
                selfPid = proc.Id;
                threadCount = proc.Threads.Count;
            }
            long priv = 0, ws = 0;
            if (Win32Native.GetProcessMemoryInfo(hProc, out var pmc, (uint)Marshal.SizeOf(typeof(Win32Native.PROCESS_MEMORY_COUNTERS_EX))))
            {
                priv = (long)pmc.PrivateUsage.ToUInt64();
                ws = (long)pmc.WorkingSetSize.ToUInt64();
            }
            Win32Native.GetProcessHandleCount(hProc, out uint hnd);
            uint gdi = Win32Native.GetGuiResources(hProc, Win32Native.GR_GDIOBJECTS);
            uint usr = Win32Native.GetGuiResources(hProc, Win32Native.GR_USEROBJECTS);

            var clr = VmAndHandleInspector.CaptureClrCounters(selfPid);
            long managedLive = GC.GetTotalMemory(false);
            return new LayerCheckpoint
            {
                Stage = stage,
                TimestampUtc = DateTime.UtcNow.ToString("o"),
                Iteration = iter,
                ForcedGc = forcedGc,
                PrivateBytes = priv,
                WorkingSetBytes = ws,
                ManagedLiveBytes = managedLive,
                ClrCommittedBytes = clr.Available && clr.ClrCommittedBytes > 0 ? clr.ClrCommittedBytes : managedLive,
                ClrReservedBytes = clr.ClrReservedBytes,
                ClrLohBytes = clr.ClrLohBytes,
                HandleCount = (int)hnd,
                GdiObjects = (int)gdi,
                UserObjects = (int)usr,
                ThreadCount = threadCount,
                GpuDedicatedMb = null, // not measured in-process; the external sampler owns GPU memory
                Gen0Count = GC.CollectionCount(0),
                Gen1Count = GC.CollectionCount(1),
                Gen2Count = GC.CollectionCount(2),
                Note = note
            };
        }

        private static SixBucketBreakdown ComputeSixBuckets(List<LayerCheckpoint> cps)
        {
            const double MiB = 1024.0 * 1024.0;
            var cold = cps.FirstOrDefault(x => x.Stage == "ColdStart");
            var warm = cps.FirstOrDefault(x => x.Stage == "WarmupEnd") ?? cps.FirstOrDefault(x => x.Stage == "PostLoad");
            var s0 = cps.FirstOrDefault(x => x.Stage == "Stage0_FormalEnd");
            var s1 = cps.FirstOrDefault(x => x.Stage == "Stage1_PostGc");
            var s2b = cps.FirstOrDefault(x => x.Stage == "Stage2b_PostClearAndGc");

            var b = new SixBucketBreakdown();
            if (warm == null || s0 == null || s1 == null || s2b == null || cold == null) return b;

            b.NetPrivateGrowthSinceWarmupMiB = (s0.PrivateBytes - warm.PrivateBytes) / MiB;
            b.Bucket1_ReclaimableManagedTempMiB = Math.Max(0, (s0.PrivateBytes - s1.PrivateBytes) / MiB);
            b.Bucket2_ManagedLiveGrowthMiB = (s1.ManagedLiveBytes - warm.ManagedLiveBytes) / MiB;

            // Only count actual CLR committed heap growth above live managed growth.
            // Note: .NET CLR Memory PerfCounter only refreshes at GC boundaries, so pre-GC WarmupEnd ClrCommittedBytes
            // can lag behind ManagedLiveBytes; committed bytes cannot be less than live managed bytes.
            long effectiveWarmClrCommitted = Math.Max(warm.ClrCommittedBytes, warm.ManagedLiveBytes);
            long effectiveEndClrCommitted = Math.Max(s1.ClrCommittedBytes, s1.ManagedLiveBytes);
            double clrCommittedDeltaMiB = (effectiveEndClrCommitted - effectiveWarmClrCommitted) / MiB;
            b.Bucket3_ClrRetainedOrFragmentedMiB = Math.Max(0.0, clrCommittedDeltaMiB - Math.Max(0.0, b.Bucket2_ManagedLiveGrowthMiB));

            b.Bucket4_ToolBlockBoundNativeMiB = Math.Max(0, (s1.PrivateBytes - s2b.PrivateBytes) / MiB);
            b.Bucket5_ProcessPersistentNativeMiB = (s2b.PrivateBytes - cold.PrivateBytes) / MiB;

            b.Bucket6_HandleDelta = s1.HandleCount - warm.HandleCount;
            b.Bucket6_GdiDelta = s1.GdiObjects - warm.GdiObjects;
            b.Bucket6_UserDelta = s1.UserObjects - warm.UserObjects;
            b.Bucket6_GpuDedicatedDeltaMiB = null; // filled offline from the sampler's GPU series, if it exists

            // Determine primary suspect
            double postGcPrivateDeltaMiB = (s1.PrivateBytes - warm.PrivateBytes) / MiB;
            double persistentNativeSinceWarm = postGcPrivateDeltaMiB
                - Math.Max(0, b.Bucket2_ManagedLiveGrowthMiB)
                - Math.Max(0, b.Bucket3_ClrRetainedOrFragmentedMiB);

            if (b.NetPrivateGrowthSinceWarmupMiB < 1.0 && b.Bucket6_HandleDelta < 50)
            {
                b.PrimarySuspectCategory = "无显著内存增长";
                b.SummaryChinese = $"预热后私有提交净变 {b.NetPrivateGrowthSinceWarmupMiB:+0.00;-0.00;0.00} MiB；释放 ToolBlock 后回收原生工作内存 {b.Bucket4_ToolBlockBoundNativeMiB:F2} MiB，未见显著泄漏。";
            }
            else if (b.Bucket2_ManagedLiveGrowthMiB >= Math.Max(1.0, persistentNativeSinceWarm * 0.6))
            {
                b.PrimarySuspectCategory = "托管存活对象增长（Managed Leak）";
                b.SummaryChinese = $"GC 后托管存活堆净增 {b.Bucket2_ManagedLiveGrowthMiB:+0.00;-0.00;0.00} MiB（主导增长源），请查看 ClrMD 托管类型增量与 GC Root 引用链。";
            }
            else if (persistentNativeSinceWarm >= 2.0 && b.Bucket5_ProcessPersistentNativeMiB > 2.0 && persistentNativeSinceWarm >= b.Bucket3_ClrRetainedOrFragmentedMiB)
            {
                b.PrimarySuspectCategory = "进程级永久未释放原生内存（Native Persistent Leak）";
                b.SummaryChinese = $"GC 后托管存活变化 {b.Bucket2_ManagedLiveGrowthMiB:+0.00;-0.00;0.00} MiB；释放 ToolBlock 后回收 {b.Bucket4_ToolBlockBoundNativeMiB:F2} MiB，预热后原生净增 {persistentNativeSinceWarm:+0.00;-0.00;0.00} MiB（高于冷启动 {b.Bucket5_ProcessPersistentNativeMiB:+0.00;-0.00;0.00} MiB）。建议核查虚拟内存区域与 ETW 原生调用栈。";
            }
            else if (b.Bucket3_ClrRetainedOrFragmentedMiB >= Math.Max(2.0, persistentNativeSinceWarm * 0.8))
            {
                b.PrimarySuspectCategory = "CLR 保留/碎片化托管段（LOH/Gen2 Fragmentation）";
                b.SummaryChinese = $"托管存活变化 {b.Bucket2_ManagedLiveGrowthMiB:+0.00;-0.00;0.00} MiB，但 CLR 已提交段开销增加 {b.Bucket3_ClrRetainedOrFragmentedMiB:+0.00;-0.00;0.00} MiB，疑似大对象堆（LOH）碎片或保留段未退回。";
            }
            else if (b.Bucket4_ToolBlockBoundNativeMiB > 0 && persistentNativeSinceWarm > 1.0)
            {
                b.PrimarySuspectCategory = "ToolBlock 生命周期绑定原生内存持续累积";
                b.SummaryChinese = $"托管存活变化 {b.Bucket2_ManagedLiveGrowthMiB:+0.00;-0.00;0.00} MiB；主要增量位于 ToolBlock 生命周期原生工作区（释放后回落 {b.Bucket4_ToolBlockBoundNativeMiB:F2} MiB），疑似算法/缓存池在运行期间持续累积原生内存。";
            }
            else if (b.Bucket6_HandleDelta >= 50 || b.Bucket6_GdiDelta >= 50 || b.Bucket6_UserDelta >= 50)
            {
                b.PrimarySuspectCategory = "系统句柄 / GDI / USER 对象泄漏";
                b.SummaryChinese = $"内核句柄净增 {b.Bucket6_HandleDelta:+0;-0;0}（GDI {b.Bucket6_GdiDelta:+0;-0;0}, USER {b.Bucket6_UserDelta:+0;-0;0}），请核查 handles-diff.csv 增长句柄类型。";
            }
            else
            {
                b.PrimarySuspectCategory = "混合或待深挖增长";
                b.SummaryChinese = $"净增 {b.NetPrivateGrowthSinceWarmupMiB:+0.00;-0.00;0.00} MiB（托管存活 {b.Bucket2_ManagedLiveGrowthMiB:+0.00;-0.00;0.00} MiB，CLR段 {b.Bucket3_ClrRetainedOrFragmentedMiB:+0.00;-0.00;0.00} MiB，ToolBlock释放回落 {b.Bucket4_ToolBlockBoundNativeMiB:F2} MiB，进程残留 {b.Bucket5_ProcessPersistentNativeMiB:+0.00;-0.00;0.00} MiB）。";
            }

            return b;
        }

        private static void SignalAndWaitController(string syncPrefix, string readySuffix, string continueSuffix)
        {
            if (string.IsNullOrEmpty(syncPrefix)) return;
            try
            {
                using (var evReady = EventWaitHandle.OpenExisting(syncPrefix + "_" + readySuffix))
                using (var evContinue = EventWaitHandle.OpenExisting(syncPrefix + "_" + continueSuffix))
                {
                    evReady.Set();
                    evContinue.WaitOne(TimeSpan.FromSeconds(120));
                }
            }
            catch { }
        }

        private static void WriteVmDiffCsv(string path, List<VmRegionDiffRecord> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine("category,sub_detail,baseline_bytes,end_bytes,delta_bytes,baseline_regions,end_regions,delta_regions");
            foreach (var r in rows)
            {
                sb.AppendLine($"{Utilities.CsvEscape(r.Category)},{Utilities.CsvEscape(r.SubDetail)},{r.BaselineBytes},{r.EndBytes},{r.DeltaBytes},{r.BaselineRegionCount},{r.EndRegionCount},{r.DeltaRegionCount}");
            }
            Utilities.WriteTextAtomic(path, sb.ToString());
        }

        private static void WriteHandleDiffCsv(string path, List<HandleTypeDiffRecord> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine("type_name,baseline_count,end_count,delta_count");
            foreach (var r in rows)
            {
                sb.AppendLine($"{Utilities.CsvEscape(r.TypeName)},{r.BaselineCount},{r.EndCount},{r.DeltaCount}");
            }
            Utilities.WriteTextAtomic(path, sb.ToString());
        }

        private static string ComputeMapHash(Dictionary<string, string> map)
        {
            if (map == null || map.Count == 0) return "";
            var sb = new StringBuilder(map.Count * 24);
            foreach (var kv in map.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                sb.Append(kv.Key).Append('=').Append(kv.Value).Append(';');
            }
            return Utilities.ComputeStringSha256(sb.ToString()).Substring(0, 16);
        }

        private static Dictionary<string, string> ParseArgs(string[] args)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].StartsWith("--"))
                {
                    string key = args[i].Substring(2);
                    string val = (i + 1 < args.Length && !args[i + 1].StartsWith("--")) ? args[++i] : "true";
                    dict[key] = val;
                }
            }
            return dict;
        }
    }
}
