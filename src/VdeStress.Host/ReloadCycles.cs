using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Host
{
    /// <summary>
    /// Load, run a few times, close, collect, measure - over and over in one process. What a line switching between products
    /// does all day, and the only way to see memory that is lost per load instead of per run.
    /// </summary>
    internal static class ReloadCycles
    {
        public static int Run(StressConfig config, string workingProject, string runDir, string mmfName, Func<IToolBlockAdapter> create)
        {
            string dataDir = Path.Combine(runDir, "attribution");
            Directory.CreateDirectory(dataDir);
            var utf8 = new UTF8Encoding(false);

            using (var mmf = SharedStateChannel.OpenExisting(mmfName))
            {
                var shared = mmf.Read();
                shared.HostPid = Process.GetCurrentProcess().Id;
                double freq = Math.Max(1, shared.QpcFreq);
                var summary = new SessionSummary { Mode = config.Mode, TargetKind = config.TargetKind, HostPid = shared.HostPid, StartUtc = DateTime.UtcNow.ToString("o") };

                void Phase(RunStateCode state)
                {
                    shared.StateCode = (int)state;
                    shared.RunInProgress = 0;
                    shared.Gen2Count = GC.CollectionCount(2);
                    shared.LastHeartbeatQpc = Win32Native.GetQpcTicks();
                    mmf.Write(ref shared);
                }

                Phase(RunStateCode.Initializing);
                // One adapter for all cycles: it holds the SDK, which a real application also loads only once.
                var adapter = create();
                bool aborted = false;
                int seq = 0;
                long start = Win32Native.GetQpcTicks(), firstRun = 0, lastRun = start;

                try
                {
                    using (var runs = new StreamWriter(new FileStream(Path.Combine(dataDir, "runs.csv"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite), utf8))
                    using (var cycles = new StreamWriter(new FileStream(Path.Combine(dataDir, ReloadCycleRecord.FileName), FileMode.Create, FileAccess.Write, FileShare.ReadWrite), utf8) { AutoFlush = true })
                    {
                        runs.WriteLine("seq,start_utc,end_utc,qpc_start_ticks,qpc_end_ticks,elapsed_ms,extraction_ms,outcome,root_status,message,nodes_total,nodes_nonaccept,error");
                        cycles.WriteLine(ReloadCycleRecord.Header);

                        for (int cycle = 1; !aborted; cycle++)
                        {
                            if (mmf.IsStopRequested) { aborted = true; break; }
                            if (config.ReloadMaxCycles > 0 && cycle > config.ReloadMaxCycles) break;
                            if (config.DurationSeconds > 0 && cycle > 1 && (Win32Native.GetQpcTicks() - start) / freq >= config.DurationSeconds) break;

                            Phase(RunStateCode.Loading);
                            long q0 = Win32Native.GetQpcTicks();
                            adapter.InitializeAndLoad(config, workingProject);
                            double loadS = (Win32Native.GetQpcTicks() - q0) / freq;

                            int done = 0;
                            for (; done < Math.Max(1, config.ReloadRunsPerCycle); done++)
                            {
                                if (mmf.IsStopRequested) { aborted = true; break; }
                                seq++;
                                shared.StateCode = (int)RunStateCode.Running;
                                shared.Iteration = seq;
                                shared.RunInProgress = 1;
                                shared.LastRunStartQpc = shared.LastHeartbeatQpc = Win32Native.GetQpcTicks();
                                mmf.Write(ref shared);

                                string startUtc = DateTime.UtcNow.ToString("o");
                                var cap = adapter.ExecuteOnce(seq, false);
                                if (firstRun == 0) { firstRun = cap.QpcRunStart; summary.FirstRunStartUtc = startUtc; }
                                lastRun = cap.QpcRunEnd;
                                double ms = (cap.QpcRunEnd - cap.QpcRunStart) * 1000.0 / freq;
                                summary.TotalIterations = seq;
                                summary.PureAlgorithmSeconds += ms / 1000.0;
                                if (cap.Outcome == "OK" || cap.Outcome == "AcceptWithWarn") { summary.ValidIterations++; summary.AcceptCount++; }
                                else if (cap.Outcome == "Reject") { summary.ValidIterations++; summary.RejectCount++; }
                                else if (cap.Outcome == "ToolException") summary.ToolExceptionCount++;
                                else summary.RootExceptionCount++;
                                runs.WriteLine(string.Join(",", seq.ToString(CultureInfo.InvariantCulture), startUtc, DateTime.UtcNow.ToString("o"),
                                    cap.QpcRunStart.ToString(CultureInfo.InvariantCulture), cap.QpcRunEnd.ToString(CultureInfo.InvariantCulture),
                                    ms.ToString("F4", CultureInfo.InvariantCulture), "0", Utilities.CsvEscape(cap.Outcome), Utilities.CsvEscape(cap.RootStatus), Utilities.CsvEscape(cap.Message),
                                    cap.NodesTotal.ToString(CultureInfo.InvariantCulture), cap.NodesNonAccept.ToString(CultureInfo.InvariantCulture), Utilities.CsvEscape(cap.Error)));

                                shared.RunInProgress = 0;
                                shared.LastElapsedMs = ms;
                                shared.LastRunEndQpc = shared.LastHeartbeatQpc = Win32Native.GetQpcTicks();
                                mmf.Write(ref shared);
                                if (config.StaPumpMessages) Win32Native.PumpPendingStaMessages(32);
                            }

                            // Closing gets the deadline for the end phase: Dispose() of a third-party project is the likeliest step to hang.
                            Phase(RunStateCode.PostAttribution);
                            Program.ForceFullCompactGc();
                            var open = Program.CaptureCheckpoint("Open", seq, true, "");
                            adapter.Dispose();
                            adapter.ReleaseAllReferences();
                            Program.ForceFullCompactGc();
                            var closed = Program.CaptureCheckpoint("Closed", seq, true, "");
                            runs.Flush();
                            if (done == 0) break; // stopped before this load was ever run: not comparable with the others
                            cycles.WriteLine(new ReloadCycleRecord
                            {
                                Cycle = cycle, Runs = done, LoadSeconds = loadS,
                                OpenPrivateBytes = open.PrivateBytes, ClosedPrivateBytes = closed.PrivateBytes, ClosedManagedBytes = closed.ManagedLiveBytes,
                                ClosedHandles = closed.HandleCount, ClosedGdi = closed.GdiObjects, ClosedUser = closed.UserObjects
                            }.ToCsv());
                        }
                    }

                }
                catch (Exception ex)
                {
                    // e.g. the tenth load fails: the nine before it are still worth reporting.
                    Console.Error.WriteLine("RELOAD_FAILED: " + ex);
                    summary.FinalState = "Failed";
                    summary.EndUtc = DateTime.UtcNow.ToString("o");
                    Utilities.WriteJsonAtomic(Path.Combine(dataDir, "session-summary.json"), summary);
                    Phase(RunStateCode.Failed);
                    return ExitCodes.Fail;
                }

                summary.ActualRunWallSeconds = firstRun > 0 ? (lastRun - firstRun) / freq : 0;
                summary.FormalDataSealed = true;
                summary.FinalState = aborted ? "Aborted" : "Completed";
                summary.EndUtc = summary.LastRunEndUtc = DateTime.UtcNow.ToString("o");
                Utilities.WriteJsonAtomic(Path.Combine(dataDir, "session-summary.json"), summary);
                shared.FormalSealed = 1;
                Phase(aborted ? RunStateCode.Aborted : RunStateCode.Completed);
                return aborted ? ExitCodes.UserAborted : ExitCodes.Pass;
            }
        }
    }
}
