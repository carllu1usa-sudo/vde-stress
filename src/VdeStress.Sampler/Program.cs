using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using VdeStress.Attribution;
using VdeStress.Common;

namespace VdeStress.Sampler
{
    public class WatchdogResult
    {
        public bool Triggered { get; set; }
        public string Reason { get; set; } = "";
        public string TimestampUtc { get; set; } = "";
        public string DumpPath { get; set; } = "";
        public int SampleCount { get; set; }
    }

    public static class Program
    {
        // Background-refreshed system context (never blocks the 1Hz Win32 hot loop!)
        private static volatile float _cachedSysCpuPct;
        private static volatile int _cachedHardFaults;
        private static volatile int _cachedCpuFreqMhz;
        private static volatile string _cachedTopOtherProc = "";
        private static double _cachedGpuDedMb;
        private static double _cachedGpuShMb;
        private static volatile bool _bgStop;

        public static int Main(string[] args)
        {
            var opts = ParseArgs(args);
            if (!opts.TryGetValue("pid", out string pidStr) || !int.TryParse(pidStr, out int targetPid))
            {
                Console.Error.WriteLine("Missing --pid");
                return ExitCodes.PreflightError;
            }
            string configPath = opts["config"];
            string runDir = opts["run-dir"];
            string mmfName = opts.TryGetValue("mmf", out var m) ? m : "";

            var config = Utilities.FromJson<StressConfig>(File.ReadAllText(configPath, Encoding.UTF8));
            bool isFormal = config.Mode.Equals("formal", StringComparison.OrdinalIgnoreCase);
            string outCsvDir = isFormal ? Path.Combine(runDir, "formal") : Path.Combine(runDir, "attribution");
            string logsDir = Path.Combine(runDir, "logs");
            Directory.CreateDirectory(outCsvDir);
            Directory.CreateDirectory(logsDir);

            string resourcesCsv = Path.Combine(outCsvDir, "resources.csv");
            string samplerLogPath = Path.Combine(logsDir, "sampler.log");
            string watchdogLogPath = Path.Combine(logsDir, "watchdog-events.log");
            string statusJsonPath = Path.Combine(runDir, "status.json");
            string watchdogJsonPath = Path.Combine(logsDir, "watchdog-result.json");

            SharedStateChannel mmf = null;
            try { if (!string.IsNullOrEmpty(mmfName)) mmf = SharedStateChannel.OpenExisting(mmfName); } catch { }

            long qpcFreq = Win32Native.GetQpcFrequency();
            long qpcT0 = mmf != null ? mmf.Read().QpcT0 : Win32Native.GetQpcTicks();
            if (qpcT0 <= 0) qpcT0 = Win32Native.GetQpcTicks();

            // Retry opening target process and verify non-zero memory & creation time (prevents PID reuse)
            long targetCreationTime = 0;
            bool attached = false;
            for (int attempt = 0; attempt < 50; attempt++)
            {
                IntPtr h = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_INFORMATION | Win32Native.PROCESS_VM_READ, false, targetPid);
                if (h != IntPtr.Zero)
                {
                    try
                    {
                        if (Win32Native.GetProcessTimes(h, out long ct, out _, out _, out _) &&
                            Win32Native.GetProcessMemoryInfo(h, out var pmc, (uint)Marshal.SizeOf(typeof(Win32Native.PROCESS_MEMORY_COUNTERS_EX))) &&
                            pmc.PrivateUsage.ToUInt64() > 0)
                        {
                            targetCreationTime = ct;
                            attached = true;
                            break;
                        }
                    }
                    finally { Win32Native.CloseHandle(h); }
                }
                Thread.Sleep(50);
            }

            File.AppendAllText(samplerLogPath, $"[{DateTime.UtcNow:o}] Sampler started for PID={targetPid}, attached={attached}, creationTime={targetCreationTime}\n");

            int logicalCores = Math.Max(1, Environment.ProcessorCount);
            int intervalMs = Math.Max(150, config.SampleIntervalMs);
            long memLimitBytes = (long)(config.MemoryHardLimitGiB * 1024.0 * 1024.0 * 1024.0);

            // Launch non-blocking background telemetry thread for slow PDH / WMI / GPU / Top-Process queries
            var bgThread = new Thread(() => BackgroundTelemetryLoop(targetPid, logicalCores))
            {
                IsBackground = true,
                Name = "SamplerBgTelemetry"
            };
            bgThread.Start();

            int sampleNum = 0;
            double prevCpuMs = -1;
            long prevSampleQpc = Win32Native.GetQpcTicks();
            int memLimitHits = 0;
            var watchdogResult = new WatchdogResult();
            string driveRoot = Path.GetPathRoot(Path.GetFullPath(runDir));

            using (var sw = new StreamWriter(new FileStream(resourcesCsv, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)))
            {
                sw.WriteLine("sample,ts_utc,qpc_ticks,elapsed_s,pid,child_procs,private_bytes,private_peak_bytes,working_set_bytes,peak_working_set_bytes,hard_page_faults_delta,handle_count,gdi_objects,user_objects,thread_count,proc_cpu_ms,proc_cpu_pct_total,sys_cpu_pct,top_other_proc,cpu_freq_mhz,avail_phys_mb,commit_avail_mb,gpu_dedicated_mb,gpu_shared_mb,gpu_util_pct,state,iteration,alive");
                sw.Flush();

                var loopTimer = Stopwatch.StartNew();
                while (true)
                {
                    long nextTickMs = sampleNum * (long)intervalMs;
                    long waitMs = nextTickMs - loopTimer.ElapsedMilliseconds;
                    if (waitMs > 5) Thread.Sleep((int)waitMs);

                    long nowQpc = Win32Native.GetQpcTicks();
                    string nowUtc = DateTime.UtcNow.ToString("o");
                    double elapsedS = (nowQpc - qpcT0) / (double)Math.Max(1, qpcFreq);

                    // Fast Win32 liveness & creation-time guard against PID reuse
                    bool alive = false;
                    IntPtr hRoot = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_INFORMATION | Win32Native.PROCESS_VM_READ, false, targetPid);
                    if (hRoot != IntPtr.Zero)
                    {
                        try
                        {
                            if (Win32Native.GetExitCodeProcess(hRoot, out uint exitCode) && exitCode == Win32Native.STILL_ACTIVE &&
                                Win32Native.GetProcessTimes(hRoot, out long ct, out _, out _, out _) &&
                                (targetCreationTime == 0 || ct == targetCreationTime))
                            {
                                alive = true;
                            }
                        }
                        finally { Win32Native.CloseHandle(hRoot); }
                    }

                    var shared = mmf != null ? mmf.Read() : new SharedRunState();
                    string stateName = Enum.IsDefined(typeof(RunStateCode), shared.StateCode)
                        ? ((RunStateCode)shared.StateCode).ToString()
                        : shared.StateCode.ToString();

                    if (!alive)
                    {
                        File.AppendAllText(samplerLogPath, $"[{nowUtc}] Target PID={targetPid} exited (state={stateName}, iter={shared.Iteration}). Sampler stopping.\n");
                        break;
                    }

                    // Aggregate Win32 counters over process tree (< 2ms total!)
                    var treePids = Win32Native.GetProcessTreePids(targetPid);
                    if (!treePids.Contains(targetPid)) treePids.Insert(0, targetPid);

                    long sumPriv = 0, sumPrivPeak = 0, sumWs = 0, sumWsPeak = 0;
                    uint sumHandles = 0, sumGdi = 0, sumUser = 0;
                    int sumThreads = 0;
                    double sumCpuMs = 0;

                    foreach (int pid in treePids)
                    {
                        IntPtr hp = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_INFORMATION | Win32Native.PROCESS_VM_READ, false, pid);
                        if (hp == IntPtr.Zero) continue;
                        try
                        {
                            if (Win32Native.GetProcessMemoryInfo(hp, out var pmc, (uint)Marshal.SizeOf(typeof(Win32Native.PROCESS_MEMORY_COUNTERS_EX))))
                            {
                                sumPriv += (long)pmc.PrivateUsage.ToUInt64();
                                sumPrivPeak += (long)pmc.PeakPagefileUsage.ToUInt64();
                                sumWs += (long)pmc.WorkingSetSize.ToUInt64();
                                sumWsPeak += (long)pmc.PeakWorkingSetSize.ToUInt64();
                            }
                            if (Win32Native.GetProcessHandleCount(hp, out uint hc)) sumHandles += hc;
                            sumGdi += Win32Native.GetGuiResources(hp, Win32Native.GR_GDIOBJECTS);
                            sumUser += Win32Native.GetGuiResources(hp, Win32Native.GR_USEROBJECTS);
                            if (Win32Native.GetProcessTimes(hp, out _, out _, out long kt, out long ut))
                                sumCpuMs += (kt + ut) / 10000.0;
                            try
                            {
                                using (var p = Process.GetProcessById(pid)) sumThreads += p.Threads.Count;
                            }
                            catch { }
                        }
                        finally { Win32Native.CloseHandle(hp); }
                    }

                    double dtMs = Math.Max(1.0, (nowQpc - prevSampleQpc) * 1000.0 / Math.Max(1, qpcFreq));
                    double procCpuPct = prevCpuMs >= 0 ? Math.Max(0.0, (sumCpuMs - prevCpuMs) / (dtMs * logicalCores) * 100.0) : 0.0;
                    prevCpuMs = sumCpuMs;
                    prevSampleQpc = nowQpc;

                    double availPhysMb = 0, commitAvailMb = 0;
                    var memStatus = new Win32Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(Win32Native.MEMORYSTATUSEX)) };
                    if (Win32Native.GlobalMemoryStatusEx(ref memStatus))
                    {
                        availPhysMb = memStatus.ullAvailPhys / (1024.0 * 1024.0);
                        commitAvailMb = memStatus.ullAvailPageFile / (1024.0 * 1024.0);
                    }

                    double sysCpu = _cachedSysCpuPct;
                    long hardFaults = _cachedHardFaults;
                    double cpuFreqMhz = _cachedCpuFreqMhz;
                    string topOther = _cachedTopOtherProc ?? "";
                    double gpuDedMb = Volatile.Read(ref _cachedGpuDedMb);
                    double gpuShMb = Volatile.Read(ref _cachedGpuShMb);

                    sampleNum++;
                    if (!isFormal || shared.FormalSealed == 0)
                    {
                        sw.WriteLine(string.Join(",",
                            sampleNum.ToString(CultureInfo.InvariantCulture),
                            nowUtc,
                            nowQpc.ToString(CultureInfo.InvariantCulture),
                            elapsedS.ToString("F3", CultureInfo.InvariantCulture),
                            targetPid.ToString(CultureInfo.InvariantCulture),
                            Math.Max(0, treePids.Count - 1).ToString(CultureInfo.InvariantCulture),
                            sumPriv.ToString(CultureInfo.InvariantCulture),
                            sumPrivPeak.ToString(CultureInfo.InvariantCulture),
                            sumWs.ToString(CultureInfo.InvariantCulture),
                            sumWsPeak.ToString(CultureInfo.InvariantCulture),
                            hardFaults.ToString(CultureInfo.InvariantCulture),
                            sumHandles.ToString(CultureInfo.InvariantCulture),
                            sumGdi.ToString(CultureInfo.InvariantCulture),
                            sumUser.ToString(CultureInfo.InvariantCulture),
                            sumThreads.ToString(CultureInfo.InvariantCulture),
                            sumCpuMs.ToString("F2", CultureInfo.InvariantCulture),
                            procCpuPct.ToString("F2", CultureInfo.InvariantCulture),
                            sysCpu.ToString("F2", CultureInfo.InvariantCulture),
                            Utilities.CsvEscape(topOther),
                            cpuFreqMhz.ToString("F0", CultureInfo.InvariantCulture),
                            availPhysMb.ToString("F1", CultureInfo.InvariantCulture),
                            commitAvailMb.ToString("F1", CultureInfo.InvariantCulture),
                            gpuDedMb.ToString("F2", CultureInfo.InvariantCulture),
                            gpuShMb.ToString("F2", CultureInfo.InvariantCulture),
                            "0.0",
                            Utilities.CsvEscape(stateName),
                            shared.Iteration.ToString(CultureInfo.InvariantCulture),
                            "1"));
                        if (sampleNum % 4 == 0) sw.Flush();
                    }

                    // Atomic status.json update (at ~1 Hz max)
                    if (sampleNum == 1 || sampleNum % Math.Max(1, 1000 / intervalMs) == 0)
                    {
                        var liveStatus = new
                        {
                            ts_utc = nowUtc,
                            pid = targetPid,
                            state = stateName,
                            iteration = shared.Iteration,
                            elapsed_s = Math.Round(elapsedS, 1),
                            last_elapsed_ms = Math.Round(shared.LastElapsedMs, 2),
                            private_mib = Math.Round(sumPriv / (1024.0 * 1024.0), 2),
                            working_set_mib = Math.Round(sumWs / (1024.0 * 1024.0), 2),
                            handles = sumHandles,
                            sys_cpu_pct = Math.Round(sysCpu, 1)
                        };
                        try { Utilities.WriteJsonAtomic(statusJsonPath, liveStatus); } catch { }
                    }

                    // ===== Watchdog checks =====
                    if (shared.FormalSealed == 0 && shared.StateCode == (int)RunStateCode.Running)
                    {
                        string triggerReason = null;

                        if (config.SingleRunTimeoutSeconds > 0 && shared.RunInProgress != 0 && shared.LastRunStartQpc > 0)
                        {
                            double curRunS = (nowQpc - shared.LastRunStartQpc) / (double)Math.Max(1, qpcFreq);
                            if (curRunS >= config.SingleRunTimeoutSeconds)
                                triggerReason = $"单轮执行超时（已持续 {curRunS:F1}s >= 阈值 {config.SingleRunTimeoutSeconds}s，iter={shared.Iteration}）";
                        }

                        if (triggerReason == null && config.StallTimeoutSeconds > 0 && shared.LastHeartbeatQpc > 0)
                        {
                            double stallS = (nowQpc - shared.LastHeartbeatQpc) / (double)Math.Max(1, qpcFreq);
                            if (stallS >= config.StallTimeoutSeconds)
                                triggerReason = $"进程无进展停滞超时（已停滞 {stallS:F1}s >= 阈值 {config.StallTimeoutSeconds}s，iter={shared.Iteration}）";
                        }

                        if (triggerReason == null && memLimitBytes > 0)
                        {
                            if (sumPriv >= memLimitBytes)
                            {
                                memLimitHits++;
                                if (memLimitHits >= Math.Max(1, config.MemoryHardLimitConsecutiveHits))
                                    triggerReason = $"私有提交内存连续 {memLimitHits} 次超硬上限（{sumPriv / (1024.0 * 1024.0 * 1024.0):F2} GiB >= {config.MemoryHardLimitGiB:F2} GiB）";
                            }
                            else memLimitHits = 0;
                        }

                        if (triggerReason == null && config.DurationSeconds > 0 && config.MaxTotalDurationBufferSeconds > 0)
                        {
                            if (elapsedS >= config.DurationSeconds + config.MaxTotalDurationBufferSeconds)
                                triggerReason = $"总运行时长超过安全上限（{elapsedS:F1}s >= {config.DurationSeconds + config.MaxTotalDurationBufferSeconds}s）";
                        }

                        if (triggerReason == null && config.MinFreeDiskGiB > 0 && sampleNum % 10 == 0)
                        {
                            try
                            {
                                var di = new DriveInfo(driveRoot);
                                double freeGiB = di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                                if (freeGiB < config.MinFreeDiskGiB)
                                    triggerReason = $"磁盘可用空间不足（{freeGiB:F2} GiB < {config.MinFreeDiskGiB:F2} GiB）";
                            }
                            catch { }
                        }

                        if (triggerReason != null)
                        {
                            sw.Flush();
                            string dumpPath = Path.Combine(runDir, "attribution", "dumps", $"watchdog_pid{targetPid}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.dmp");
                            bool dumped = Win32Native.TryWriteMiniDump(targetPid, dumpPath, fullMemory: false);
                            File.AppendAllText(watchdogLogPath, $"[{nowUtc}] WATCHDOG_TRIGGERED: {triggerReason}; MiniDump={(dumped ? dumpPath : "FAILED")}\n");

                            if (mmf != null)
                            {
                                shared.StateCode = (int)RunStateCode.WatchdogKilled;
                                mmf.Write(ref shared);
                            }

                            Win32Native.KillProcessTree(targetPid);
                            watchdogResult.Triggered = true;
                            watchdogResult.Reason = triggerReason;
                            watchdogResult.TimestampUtc = nowUtc;
                            watchdogResult.DumpPath = dumped ? dumpPath : "";
                            watchdogResult.SampleCount = sampleNum;
                            Utilities.WriteJsonAtomic(watchdogJsonPath, watchdogResult);
                            break;
                        }
                    }
                }
                sw.Flush();
            }

            _bgStop = true;
            if (!watchdogResult.Triggered)
            {
                watchdogResult.SampleCount = sampleNum;
                Utilities.WriteJsonAtomic(watchdogJsonPath, watchdogResult);
            }
            mmf?.Dispose();
            return watchdogResult.Triggered ? ExitCodes.WatchdogKilled : ExitCodes.Pass;
        }

        private static void BackgroundTelemetryLoop(int targetPid, int logicalCores)
        {
            PerformanceCounter sysCpuPc = null;
            PerformanceCounter hardFaultPc = null;
            PerformanceCounter freqPctPc = null;
            double baseMhz = 0;

            try { sysCpuPc = new PerformanceCounter("Processor", "% Processor Time", "_Total", true); sysCpuPc.NextValue(); } catch { }
            try { hardFaultPc = new PerformanceCounter("Memory", "Pages Input/sec", true); hardFaultPc.NextValue(); } catch { }
            try { if (PerformanceCounterCategory.Exists("Processor Information")) { freqPctPc = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", true); freqPctPc.NextValue(); } } catch { }
            try { baseMhz = Win32Native.GetCurrentCpuFrequencyMhz(); _cachedCpuFreqMhz = (int)baseMhz; } catch { }

            var prevProcCpu = new Dictionary<int, TimeSpan>();
            var swComp = Stopwatch.StartNew();
            int tick = 0;

            while (!_bgStop)
            {
                Thread.Sleep(1000);
                if (_bgStop) break;
                tick++;

                try { if (sysCpuPc != null) _cachedSysCpuPct = Math.Max(0f, Math.Min(100f, sysCpuPc.NextValue())); } catch { }
                try { if (hardFaultPc != null) _cachedHardFaults = (int)Math.Max(0, hardFaultPc.NextValue()); } catch { }
                try
                {
                    if (freqPctPc != null && baseMhz > 0)
                    {
                        float pct = freqPctPc.NextValue();
                        if (pct > 0) _cachedCpuFreqMhz = (int)(baseMhz * pct / 100.0);
                    }
                }
                catch { }

                if (tick % 4 == 0)
                {
                    double dt = Math.Max(1.0, swComp.Elapsed.TotalSeconds);
                    swComp.Restart();
                    _cachedTopOtherProc = FindTopCompetingProcess(new List<int> { targetPid }, prevProcCpu, dt, logicalCores);
                }

                if (tick % 8 == 0)
                {
                    try
                    {
                        var gpu = VmAndHandleInspector.CaptureGpuMemoryMb(targetPid);
                        Volatile.Write(ref _cachedGpuDedMb, gpu.DedicatedMb);
                        Volatile.Write(ref _cachedGpuShMb, gpu.SharedMb);
                    }
                    catch { }
                }
            }

            sysCpuPc?.Dispose();
            hardFaultPc?.Dispose();
            freqPctPc?.Dispose();
        }

        private static string FindTopCompetingProcess(List<int> excludePids, Dictionary<int, TimeSpan> prevTimes, double dtSec, int cores)
        {
            string topName = "";
            double topPct = 0;
            var exclude = new HashSet<int>(excludePids);
            exclude.Add(Process.GetCurrentProcess().Id);
            exclude.Add(0);
            exclude.Add(4);

            var currentPids = new HashSet<int>();
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        int id = p.Id;
                        currentPids.Add(id);
                        if (exclude.Contains(id)) continue;
                        var cpu = p.TotalProcessorTime;
                        if (prevTimes.TryGetValue(id, out var prev))
                        {
                            double pct = (cpu - prev).TotalSeconds / (dtSec * cores) * 100.0;
                            if (pct > topPct && pct >= 3.0)
                            {
                                topPct = pct;
                                topName = $"{p.ProcessName}({pct:F0}%)";
                            }
                        }
                        prevTimes[id] = cpu;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }

            foreach (var stale in prevTimes.Keys.Where(k => !currentPids.Contains(k)).ToList())
                prevTimes.Remove(stale);

            return topName;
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
