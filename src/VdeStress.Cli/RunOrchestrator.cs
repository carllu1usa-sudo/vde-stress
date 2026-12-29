using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using VdeStress.Analyzer;
using VdeStress.Attribution;
using VdeStress.Common;

namespace VdeStress.Cli
{
    public static class RunOrchestrator
    {
        public static string ResolveToolExe(string exeName)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string direct = Path.Combine(baseDir, exeName);
            if (File.Exists(direct)) return direct;
            // Fallback search sibling bin folders during dev
            var di = new DirectoryInfo(baseDir);
            for (int up = 0; up < 5 && di != null; up++, di = di.Parent)
            {
                var found = di.GetFiles(exeName, SearchOption.AllDirectories).FirstOrDefault();
                if (found != null) return found.FullName;
            }
            throw new FileNotFoundException($"无法找到配套可执行文件: {exeName}", direct);
        }

        public static EnvironmentManifest CaptureEnvironment(StressConfig config, long qpcT0)
        {
            var env = new EnvironmentManifest
            {
                CaptureUtc = DateTime.UtcNow.ToString("o"),
                MachineName = Environment.MachineName,
                OsVersion = Environment.OSVersion.VersionString,
                Is64BitProcess = Environment.Is64BitProcess,
                LogicalProcessors = Environment.ProcessorCount,
                PowerPlan = Win32Native.GetActivePowerPlanName(),
                IsInteractiveSession = Environment.UserInteractive,
                SessionId = Process.GetCurrentProcess().SessionId,
                IsAdministrator = Win32Native.IsAdministrator(),
                ClrVersion = Environment.Version.ToString(),
                GcIsServerGc = GCSettings.IsServerGC,
                GcLatencyMode = GCSettings.LatencyMode.ToString(),
                VdeRoot = string.IsNullOrWhiteSpace(config.VdeRoot) ? (Environment.GetEnvironmentVariable("INSWORKS_VDEROOT") ?? "") : config.VdeRoot,
                QpcFrequency = Win32Native.GetQpcFrequency(),
                QpcT0 = qpcT0,
                XperfPath = Utilities.FindExecutableInPathOrHints("xperf.exe",
                    @"D:\Windows Kits\10\Windows Performance Toolkit\xperf.exe",
                    @"C:\Program Files (x86)\Windows Kits\10\Windows Performance Toolkit\xperf.exe"),
                UmdhPath = Utilities.FindExecutableInPathOrHints("umdh.exe",
                    @"D:\Windows Kits\10\Debuggers\x64\umdh.exe",
                    @"C:\Program Files (x86)\Windows Kits\10\Debuggers\x64\umdh.exe")
            };

            var ms = new Win32Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(Win32Native.MEMORYSTATUSEX)) };
            if (Win32Native.GlobalMemoryStatusEx(ref ms))
            {
                env.TotalPhysicalMemoryGiB = ms.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                env.AvailablePhysicalMemoryGiB = ms.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
            }

            try
            {
                string outRoot = string.IsNullOrWhiteSpace(config.OutputRoot) ? Directory.GetCurrentDirectory() : config.OutputRoot;
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(outRoot)));
                env.FreeDiskGiB = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(env.VdeRoot))
            {
                string tbDll = Path.Combine(env.VdeRoot, "ReferencedAssemblies", "Insnex.Vision2D.ToolBlock.dll");
                if (File.Exists(tbDll))
                {
                    var fvi = FileVersionInfo.GetVersionInfo(tbDll);
                    env.VdeToolBlockDllVersion = $"{fvi.ProductName} {fvi.FileVersion}".Trim();
                }
            }
            return env;
        }

        internal static void ApplyVdeEnvironment(ProcessStartInfo psi, string vdeRoot)
        {
            if (string.IsNullOrWhiteSpace(vdeRoot) || !Directory.Exists(vdeRoot)) return;
            string fullRoot = Path.GetFullPath(vdeRoot).TrimEnd('\\', '/');
            psi.WorkingDirectory = fullRoot;
            psi.EnvironmentVariables["INSWORKS_VDEROOT"] = fullRoot;

            var vdeDirs = new[]
            {
                fullRoot,
                Path.Combine(fullRoot, "ReferencedAssemblies"),
                Path.Combine(fullRoot, "x64"),
                Path.Combine(fullRoot, "bin")
            }.Where(Directory.Exists).ToList();

            string currentPath = psi.EnvironmentVariables["PATH"] ?? Environment.GetEnvironmentVariable("PATH") ?? "";
            var remaining = currentPath
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(e => !vdeDirs.Any(d => string.Equals(d, e.Trim().TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)));
            psi.EnvironmentVariables["PATH"] = string.Join(";", vdeDirs.Concat(remaining));
        }

        public static PreflightReport RunPreflight(StressConfig config, string tempDir, string stopDir = null)
        {
            Directory.CreateDirectory(tempDir);
            string cfgPath = Path.Combine(tempDir, "preflight-config.json");
            string outPath = Path.Combine(tempDir, "preflight-report.json");
            Utilities.WriteJsonAtomic(cfgPath, config);

            var env = CaptureEnvironment(config, Win32Native.GetQpcTicks());
            var pre = new PreflightReport
            {
                TimestampUtc = DateTime.UtcNow.ToString("o"),
                Passed = true,
                TargetKind = config.TargetKind,
                ProjectPath = config.ProjectPath
            };

            // Environment checks (FR-PRE-04)
            if (!env.Is64BitProcess) pre.BlockingErrors.Add("当前非 x64 进程环境。");
            if (env.FreeDiskGiB < config.MinFreeDiskGiB)
                pre.BlockingErrors.Add($"磁盘可用空间不足：{env.FreeDiskGiB:F2} GiB < 最小要求 {config.MinFreeDiskGiB:F2} GiB。");
            if (!env.PowerPlan.Contains("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c") && !env.PowerPlan.Contains("高性能") && !env.PowerPlan.Contains("High performance"))
                pre.Warnings.Add($"当前电源计划非高性能（{env.PowerPlan}），长跑可能触发降频。");
            if (!env.IsInteractiveSession && config.TargetKind.Equals("vde", StringComparison.OrdinalIgnoreCase))
                pre.Warnings.Add($"检测到非交互桌面会话（SessionId={env.SessionId}），VDE 部分组件可能依赖交互会话。");

            if (config.TargetKind.Equals("vde", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(env.VdeRoot) || !Directory.Exists(env.VdeRoot))
                    pre.BlockingErrors.Add("找不到 VDE 安装目录。请在界面的“设置”里填写，或用 --vde-root 指定。");
                if (string.IsNullOrWhiteSpace(config.ProjectPath) || !File.Exists(config.ProjectPath))
                    pre.BlockingErrors.Add($"工程文件不存在: {config.ProjectPath}");
            }

            if (pre.BlockingErrors.Count > 0)
            {
                pre.Passed = false;
                return pre;
            }

            // Copy project for safe read-only preflight if VDE
            string targetProj = config.ProjectPath;
            string preCopy = null;
            if (config.TargetKind.Equals("vde", StringComparison.OrdinalIgnoreCase))
            {
                preCopy = Path.Combine(tempDir, Path.GetFileName(config.ProjectPath));
                File.Copy(config.ProjectPath, preCopy, overwrite: true);
                targetProj = preCopy;
            }

            try
            {
                string hostExe = ResolveToolExe("VdeStress.Host.exe");
                var psi = new ProcessStartInfo(hostExe, $"--action preflight --config \"{cfgPath}\" --working-project \"{targetProj}\" --out \"{outPath}\"")
                {
                    UseShellExecute = false
                };
                if (config.TargetKind.Equals("vde", StringComparison.OrdinalIgnoreCase))
                    ApplyVdeEnvironment(psi, env.VdeRoot);
                var res = BoundedProcess.Run(psi, config.PreflightTimeoutSeconds, p => Win32Native.KillProcessTree(p.Id), () => IsStopRequested(stopDir));
                if (res.Canceled)
                {
                    pre.Passed = false;
                    pre.BlockingErrors.Add("已按要求停止检查。");
                    return pre;
                }
                if (res.TimedOut)
                {
                    pre.Passed = false;
                    pre.BlockingErrors.Add($"预检超时：{config.PreflightTimeoutSeconds} 秒内未完成只读解析，已终止宿主进程。请手动打开一次工程，确认没有授权或缺件弹窗。");
                    return pre;
                }
                if (File.Exists(outPath))
                {
                    var hostRep = Utilities.FromJson<PreflightReport>(File.ReadAllText(outPath, Encoding.UTF8));
                    hostRep.Warnings.AddRange(pre.Warnings);
                    hostRep.BlockingErrors.AddRange(pre.BlockingErrors);
                    if (hostRep.SideEffects.Count > 0 && !config.AllowSideEffects)
                    {
                        hostRep.BlockingErrors.Add($"检出 {hostRep.SideEffects.Count} 项潜在外部副作用（如文件写入/硬件/通信），默认阻断。确认安全请加 --allow-side-effects。");
                    }
                    hostRep.Passed = hostRep.BlockingErrors.Count == 0;
                    return hostRep;
                }
                pre.Passed = false;
                pre.BlockingErrors.Add($"宿主预检未生成报告（ExitCode={res.ExitCode}）: {res.StdErr} {res.StdOut}");
                return pre;
            }
            finally
            {
                if (!string.IsNullOrEmpty(preCopy) && File.Exists(preCopy))
                {
                    try { File.Delete(preCopy); } catch { }
                }
            }
        }

        public static (int ExitCode, string RunDir, AnalysisSummary Summary) ExecuteRun(StressConfig config, bool quiet = false, bool skipPreflight = false)
        {
            bool isFormal = config.Mode.Equals("formal", StringComparison.OrdinalIgnoreCase);
            bool isDiagnose = config.Mode.Equals("diagnose", StringComparison.OrdinalIgnoreCase);
            bool isBisect = config.Mode.Equals("bisect", StringComparison.OrdinalIgnoreCase);

            // Machine-wide mutex for formal runs (FR-PRE-05)
            Mutex machineMutex = null;
            bool acquiredMutex = false;
            if (isFormal && !config.AllowConcurrent)
            {
                machineMutex = OpenMachineLock();
                try
                {
                    acquiredMutex = machineMutex != null && machineMutex.WaitOne(0);
                }
                catch (AbandonedMutexException) { acquiredMutex = true; }
                if (!acquiredMutex)
                {
                    machineMutex?.Dispose();
                    Console.Error.WriteLine("[PREFLIGHT_ERROR] 检测到本机已有其他正式压测任务在运行，为保证基准有效拒绝并发（如确需多实例请配置 AllowConcurrent=true）。");
                    return (ExitCodes.PreflightError, "", null);
                }
            }

            // Prevent system sleep during unattended runs
            Win32Native.SetThreadExecutionState(Win32Native.EXECUTION_STATE.ES_CONTINUOUS | Win32Native.EXECUTION_STATE.ES_SYSTEM_REQUIRED);

            string outputRoot = string.IsNullOrWhiteSpace(config.OutputRoot)
                ? Path.Combine(Directory.GetCurrentDirectory(), "runs")
                : config.OutputRoot;
            string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string safeLabel = string.Join("_", (config.RunLabel ?? "run").Split(Path.GetInvalidFileNameChars()));
            string runDir = Path.Combine(outputRoot, $"{ts}_{config.Mode}_{safeLabel}");
            Directory.CreateDirectory(runDir);
            string logsDir = Path.Combine(runDir, "logs");
            string attrDir = Path.Combine(runDir, "attribution");
            Directory.CreateDirectory(logsDir);
            Directory.CreateDirectory(attrDir);
            if (!quiet && !skipPreflight) Console.WriteLine($"[会话] {runDir}"); // the workbench locates the live run by this line

            try
            {
                long qpcT0 = Win32Native.GetQpcTicks();
                var env = CaptureEnvironment(config, qpcT0);
                Utilities.WriteJsonAtomic(Path.Combine(runDir, "environment.json"), env);

                // Preflight check (skip redundant preflight during inner bisect trials)
                if (!skipPreflight)
                {
                    string preTmpDir = Path.Combine(Path.GetTempPath(), "vdes_pre_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    var preflight = RunPreflight(config, preTmpDir, runDir);
                    try { Directory.Delete(preTmpDir, true); } catch { }
                    Utilities.WriteJsonAtomic(Path.Combine(runDir, "logs", "preflight.json"), preflight);
                    if (IsStopRequested(runDir)) return StoppedBeforeStart(runDir, quiet);
                    if (!preflight.Passed)
                    {
                        foreach (var err in preflight.BlockingErrors)
                            Console.Error.WriteLine("[PREFLIGHT BLOCK] " + err);
                        return (ExitCodes.PreflightError, runDir, null);
                    }
                }

                // Master project copy & SHA-256 verification (FR-PRE-02)
                var hashes = new ProjectHashManifest();
                string workingProjectPath = config.ProjectPath;
                if (config.TargetKind.Equals("vde", StringComparison.OrdinalIgnoreCase))
                {
                    string workDir = Path.Combine(runDir, "workcopy");
                    Directory.CreateDirectory(workDir);
                    workingProjectPath = Path.Combine(workDir, Path.GetFileName(config.ProjectPath));

                    hashes.MasterPath = Path.GetFullPath(config.ProjectPath);
                    hashes.WorkingCopyPath = workingProjectPath;
                    hashes.MasterSizeBytes = new FileInfo(config.ProjectPath).Length;
                    hashes.MasterSha256Before = Utilities.ComputeFileSha256(config.ProjectPath);

                    if (!quiet) Console.WriteLine($"[保护] 正在复制工程副本并校验 SHA-256 ({hashes.MasterSizeBytes / (1024.0 * 1024.0):F2} MiB)...");
                    File.Copy(config.ProjectPath, workingProjectPath, overwrite: true);
                    hashes.CopySha256Before = Utilities.ComputeFileSha256(workingProjectPath);

                    if (!string.Equals(hashes.MasterSha256Before, hashes.CopySha256Before, StringComparison.OrdinalIgnoreCase))
                    {
                        Console.Error.WriteLine("[PREFLIGHT_ERROR] 复制前后工程 SHA-256 不一致，禁止启动！");
                        return (ExitCodes.PreflightError, runDir, null);
                    }
                }
                else
                {
                    hashes.MasterPath = "mock://synthetic-toolblock";
                    hashes.WorkingCopyPath = "mock://synthetic-toolblock";
                    hashes.MasterSha256Before = Utilities.ComputeStringSha256("mock-baseline-v1.2");
                    hashes.CopySha256Before = hashes.MasterSha256Before;
                }

                string resolvedCfgPath = Path.Combine(runDir, "resolved-config.json");
                Utilities.WriteJsonAtomic(resolvedCfgPath, config);

                // IPC: MMF + Job Object + Sync Events (Mode B/C)
                string runId = Guid.NewGuid().ToString("N").Substring(0, 12);
                string mmfName = "VdeStress_MMF_" + runId;
                string syncPrefix = (isDiagnose || isBisect) ? ("VdeStress_SYNC_" + runId) : "";

                // Save active run metadata for `status` / `stop` CLI commands
                Utilities.WriteJsonAtomic(Path.Combine(runDir, "control-meta.json"), new { mmf_name = mmfName, mode = config.Mode, run_id = runId });

                using (var job = new JobObjectGuard())
                using (var mmf = SharedStateChannel.Create(mmfName))
                using (var nativeOutLog = new RotatingLogWriter(Path.Combine(logsDir, "host-native.stdout"), 50L * 1024 * 1024, 4))
                {
                    // `stop` writes the flag file first and then signals the shared memory. Checking the file only after
                    // the shared memory exists closes the gap in which a stop request could be lost.
                    if (IsStopRequested(runDir)) return StoppedBeforeStart(runDir, quiet);

                    var initShared = mmf.Read();
                    initShared.QpcT0 = qpcT0;
                    mmf.Write(ref initShared);

                    EventWaitHandle evWarmupReady = null, evWarmupCont = null, evEndReady = null, evEndCont = null;
                    if (!string.IsNullOrEmpty(syncPrefix))
                    {
                        evWarmupReady = new EventWaitHandle(false, EventResetMode.ManualReset, syncPrefix + "_WarmupReady");
                        evWarmupCont = new EventWaitHandle(false, EventResetMode.ManualReset, syncPrefix + "_WarmupContinue");
                        evEndReady = new EventWaitHandle(false, EventResetMode.ManualReset, syncPrefix + "_EndReady");
                        evEndCont = new EventWaitHandle(false, EventResetMode.ManualReset, syncPrefix + "_EndContinue");
                    }

                    string hostExe = ResolveToolExe("VdeStress.Host.exe");
                    string samplerExe = ResolveToolExe("VdeStress.Sampler.exe");

                    string hostArgs = $"--action run --config \"{resolvedCfgPath}\" --run-dir \"{runDir}\" --working-project \"{workingProjectPath}\" --mmf \"{mmfName}\"";
                    if (!string.IsNullOrEmpty(syncPrefix)) hostArgs += $" --sync-prefix \"{syncPrefix}\"";

                    var hostPsi = new ProcessStartInfo(hostExe, hostArgs)
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    if (config.TargetKind.Equals("vde", StringComparison.OrdinalIgnoreCase))
                        ApplyVdeEnvironment(hostPsi, env.VdeRoot);

                    // Enable IFEO TracingFlags=1 BEFORE starting Host in Admin Mode B/C so Windows Heap ETW emits HeapAlloc/Free stacks
                    HeapEtwIfeoGuard ifeoGuard = null;
                    bool ifeoEnabled = false;
                    if ((isDiagnose || isBisect) && config.UseEtwNativeTracking && env.IsAdministrator)
                    {
                        ifeoGuard = new HeapEtwIfeoGuard();
                        ifeoEnabled = ifeoGuard.TryEnable();
                    }

                    Process hostProc;
                    try
                    {
                        hostProc = Process.Start(hostPsi);
                        if (ifeoEnabled && hostProc != null)
                        {
                            // Wait briefly until Host enters Main() and writes its PID into MMF,
                            // ensuring ntdll!LdrpInitializeProcess has definitely read TracingFlags=1 before we clean it up!
                            var waitSw = Stopwatch.StartNew();
                            while (!hostProc.HasExited && waitSw.ElapsedMilliseconds < 5000)
                            {
                                if (mmf.Read().HostPid == hostProc.Id) break;
                                Thread.Sleep(25);
                            }
                        }
                    }
                    finally
                    {
                        // Always clean IFEO TracingFlags right after Host process initialization completes (zero registry residue)
                        ifeoGuard?.Dispose();
                    }
                    job.Assign(hostProc);

                    // Update control metadata with Host PID
                    Utilities.WriteJsonAtomic(Path.Combine(runDir, "control-meta.json"), new { mmf_name = mmfName, mode = config.Mode, run_id = runId, host_pid = hostProc.Id });

                    hostProc.OutputDataReceived += (s, e) => { if (e.Data != null) nativeOutLog.WriteLine("[OUT] " + e.Data); };
                    hostProc.ErrorDataReceived += (s, e) => { if (e.Data != null) nativeOutLog.WriteLine("[ERR] " + e.Data); };
                    hostProc.BeginOutputReadLine();
                    hostProc.BeginErrorReadLine();

                    if (!quiet) Console.WriteLine($"[启动] 宿主进程 PID={hostProc.Id}（模式={config.Mode}，目标={config.TargetKind}）");

                    // Start independent external Sampler + Watchdog process
                    var sampPsi = new ProcessStartInfo(samplerExe, $"--pid {hostProc.Id} --config \"{resolvedCfgPath}\" --run-dir \"{runDir}\" --mmf \"{mmfName}\"")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    Process samplerProc = Process.Start(sampPsi);
                    job.Assign(samplerProc);

                    // Optional Mode B/C Native ETW Session (xperf Heap + VirtualAlloc)
                    NativeEtwSession etwSession = null;
                    bool etwStarted = false;
                    if ((isDiagnose || isBisect) && config.UseEtwNativeTracking)
                    {
                        etwSession = new NativeEtwSession(env.XperfPath, Path.Combine(attrDir, "etw"), hostProc.Id, config.SymbolPath);
                        etwStarted = etwSession.TryStart();
                        if (!quiet)
                            Console.WriteLine(etwStarted ? "[归因] 已启动 ETW (Heap + VirtualAlloc) 调用栈追踪。" : $"[归因提示] {etwSession.LastError}");
                    }

                    // Mode B/C Out-of-process ClrMD + VM + Handle snapshot coordination
                    ManagedHeapSnapshot mgdWarmup = null;
                    VmSnapshot vmWarmup = null;
                    HandleSnapshot hndWarmup = null;

                    // The Sampler owns the watchdog. If it ever dies, this process takes over the same rules
                    // instead of waiting for a possibly hung Host forever.
                    var backstop = new WatchdogPolicy(config, env.QpcFrequency);
                    string backstopReason = null;
                    void EnforceDeadlines()
                    {
                        if (backstopReason != null) return;
                        string reason = backstop.Evaluate(mmf.Read(), Win32Native.GetQpcTicks(), null, null);
                        if (reason == null || !samplerProc.HasExited || hostProc.HasExited) return;
                        backstopReason = reason + "（采样器已提前退出，由控制端代为终止）";
                        Win32Native.KillProcessTree(hostProc.Id);
                    }
                    ManagedHeapDiffReport mgdDiffReport = null;
                    List<VmRegionDiffRecord> vmDiffs = null;
                    List<HandleTypeDiffRecord> hndDiffs = null;

                    try
                    {
                        if (!string.IsNullOrEmpty(syncPrefix))
                        {
                            // Wait for WarmupReady OR EndReady (prevents deadlock if run finishes before warmup!)
                            bool sawEndAlready = false;
                            var waitHandles = new WaitHandle[] { evWarmupReady, evEndReady };
                            while (!hostProc.HasExited)
                            {
                                EnforceDeadlines();
                                int signaled = WaitHandle.WaitAny(waitHandles, 200);
                                if (signaled == 0) // WarmupReady
                                {
                                    if (etwSession != null) etwSession.Context.WarmupQpc = Win32Native.GetQpcTicks();

                                    vmWarmup = VmAndHandleInspector.CaptureVmSnapshot(hostProc.Id);
                                    hndWarmup = VmAndHandleInspector.CaptureHandleSnapshot(hostProc.Id);
                                    if (config.UseClrMdManagedDiff)
                                    {
                                        mgdWarmup = ClrMdManagedDiffer.CaptureLiveSnapshot(hostProc.Id, out string clrMsg);
                                        if (!quiet && clrMsg != "OK") Console.WriteLine("[ClrMD 预热快照] " + clrMsg);
                                    }
                                    evWarmupCont.Set();
                                    break;
                                }
                                if (signaled == 1) // EndReady arrived before WarmupReady
                                {
                                    sawEndAlready = true;
                                    break;
                                }
                            }

                            // Wait for EndReady OR host exit
                            while (!hostProc.HasExited)
                            {
                                EnforceDeadlines();
                                if (sawEndAlready || evEndReady.WaitOne(200))
                                {
                                    // The Host waits here. Everything it frees from now on belongs to the tear-down.
                                    if (etwSession != null) etwSession.Context.EndQpc = Win32Native.GetQpcTicks();
                                    var vmEnd = VmAndHandleInspector.CaptureVmSnapshot(hostProc.Id);
                                    var hndEnd = VmAndHandleInspector.CaptureHandleSnapshot(hostProc.Id);
                                    if (vmWarmup != null) vmDiffs = VmAndHandleInspector.DiffVmSnapshots(vmWarmup, vmEnd);
                                    if (hndWarmup != null) hndDiffs = VmAndHandleInspector.DiffHandleSnapshots(hndWarmup, hndEnd);

                                    if (config.UseClrMdManagedDiff && mgdWarmup != null)
                                    {
                                        var mgdEnd = ClrMdManagedDiffer.CaptureLiveSnapshot(hostProc.Id, out string clrMsg);
                                        mgdDiffReport = ClrMdManagedDiffer.DiffAndResolveRoots(mgdWarmup, mgdEnd, hostProc.Id, topN: 20);
                                        if (clrMsg != "OK") mgdDiffReport.Status = clrMsg;
                                        Utilities.WriteJsonAtomic(Path.Combine(attrDir, "managed-heap-diff.json"), mgdDiffReport);
                                    }

                                    if (vmDiffs != null) WriteVmDiffCsv(Path.Combine(attrDir, "vm-regions-diff.csv"), vmDiffs);
                                    if (hndDiffs != null) WriteHandleDiffCsv(Path.Combine(attrDir, "handles-diff.csv"), hndDiffs);

                                    evEndCont.Set();
                                    break;
                                }
                            }
                        }

                        while (!hostProc.WaitForExit(500)) EnforceDeadlines();
                        samplerProc.WaitForExit(15000);
                        if (!samplerProc.HasExited)
                        {
                            try { samplerProc.Kill(); } catch { }
                        }
                    }
                    finally
                    {
                        evWarmupReady?.Dispose();
                        evWarmupCont?.Dispose();
                        evEndReady?.Dispose();
                        evEndCont?.Dispose();
                    }

                    int hostExit = hostProc.ExitCode;
                    string decodedExit = Win32Native.DecodeNativeExitCode(hostExit);

                    // Finalize session summary with exit code, watchdog result, and native crash forensics
                    string dataDir = isFormal ? Path.Combine(runDir, "formal") : attrDir;
                    string sessPath = Path.Combine(dataDir, "session-summary.json");
                    var session = File.Exists(sessPath)
                        ? Utilities.FromJson<SessionSummary>(File.ReadAllText(sessPath, Encoding.UTF8))
                        : new SessionSummary { Mode = config.Mode, TargetKind = config.TargetKind, HostPid = hostProc.Id };

                    session.HostExitCode = hostExit;
                    session.HostExitCodeDecoded = decodedExit;

                    string wdJsonPath = Path.Combine(logsDir, "watchdog-result.json");
                    if (File.Exists(wdJsonPath))
                    {
                        var wd = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(wdJsonPath, Encoding.UTF8));
                        if (wd["Triggered"] != null && (bool)wd["Triggered"])
                        {
                            session.FinalState = "WatchdogKilled";
                            session.WatchdogTriggerReason = (string)wd["Reason"] ?? "";
                            session.CrashDumpPath = (string)wd["DumpPath"] ?? "";
                        }
                    }
                    if (backstopReason != null)
                    {
                        session.FinalState = "WatchdogKilled";
                        session.WatchdogTriggerReason = backstopReason;
                    }

                    if (hostExit < 0 && session.FinalState != "WatchdogKilled")
                    {
                        session.FinalState = "Failed";
                        session.CrashFaultModule = TryReadCrashFaultModuleFromEventLog(hostProc.Id);
                    }
                    Utilities.WriteJsonAtomic(sessPath, session);

                    // Stop and parse ETW native attribution (Mode B/C)
                    if (isDiagnose || isBisect)
                    {
                        long actualNetDelta = 0;
                        string layersPath = Path.Combine(attrDir, "attribution-layers.json");
                        if (File.Exists(layersPath))
                        {
                            var ly = Utilities.FromJson<AttributionLayersReport>(File.ReadAllText(layersPath, Encoding.UTF8));
                            var wCp = ly?.Checkpoints?.FirstOrDefault(c => c.Stage == "WarmupEnd");
                            var s1Cp = ly?.Checkpoints?.FirstOrDefault(c => c.Stage == "Stage1_PostGc");
                            if (wCp != null && s1Cp != null)
                                actualNetDelta = s1Cp.PrivateBytes - wCp.PrivateBytes;
                            else if (ly?.Breakdown != null)
                                actualNetDelta = (long)(ly.Breakdown.NetPrivateGrowthSinceWarmupMiB * 1024.0 * 1024.0);
                        }

                        List<ToolExecutionInterval> toolIntervals = null;
                        string ivPath = Path.Combine(attrDir, "tool-intervals.json");
                        if (File.Exists(ivPath))
                            toolIntervals = Utilities.FromJson<List<ToolExecutionInterval>>(File.ReadAllText(ivPath, Encoding.UTF8));

                        NativeAllocTopReport natReport;
                        if (etwSession != null && etwStarted)
                        {
                            string marksPath = Path.Combine(attrDir, EtwContext.MarkerFileName);
                            if (File.Exists(marksPath))
                                etwSession.Context.Markers = Utilities.FromJson<List<EtwMarker>>(File.ReadAllText(marksPath, Encoding.UTF8)) ?? new List<EtwMarker>();
                            etwSession.Context.RunStartQpc = OfflineAnalyzer.ReadRunStarts(Path.Combine(attrDir, "runs.csv"));
                            Utilities.WriteJsonAtomic(Path.Combine(attrDir, "etw", EtwContext.FileName), etwSession.Context);
                            natReport = etwSession.StopAndAnalyze(actualNetDelta, toolIntervals, out var etwTimeline);
                            if (etwTimeline != null && etwTimeline.TotalAttributedBytes > 0)
                                Utilities.WriteJsonAtomic(Path.Combine(attrDir, "tool-timeline-attrib.json"), etwTimeline);
                            if (natReport.TopSources.Count == 0 && vmDiffs != null && vmDiffs.Count > 0)
                            {
                                var fb = NativeEtwSession.BuildVmRegionFallback(actualNetDelta, vmDiffs, "ETW 未捕获到未释放原生块（" + natReport.Status + "），已附带虚拟内存区域对比");
                                natReport.TopSources.AddRange(fb.TopSources);
                            }
                        }
                        else
                        {
                            natReport = NativeEtwSession.BuildVmRegionFallback(
                                actualNetDelta,
                                vmDiffs ?? new List<VmRegionDiffRecord>(),
                                etwSession?.LastError ?? "未启用 ETW，已降级为 VirtualQueryEx+Heap32 区域归因");
                        }
                        Utilities.WriteJsonAtomic(Path.Combine(attrDir, "native-alloc-top.json"), natReport);
                        etwSession?.Dispose();
                    }

                    // Post-run SHA-256 master protection verification & working copy cleanup
                    if (config.TargetKind.Equals("vde", StringComparison.OrdinalIgnoreCase))
                    {
                        hashes.MasterSha256After = Utilities.ComputeFileSha256(config.ProjectPath);
                        hashes.CopySha256After = File.Exists(workingProjectPath) ? Utilities.ComputeFileSha256(workingProjectPath) : "";
                        hashes.MasterUnchanged = string.Equals(hashes.MasterSha256Before, hashes.MasterSha256After, StringComparison.OrdinalIgnoreCase);
                        hashes.CopyUnchanged = string.Equals(hashes.CopySha256Before, hashes.CopySha256After, StringComparison.OrdinalIgnoreCase);

                        bool shouldDeleteCopy = config.WorkingCopyPolicy.Equals("delete-always", StringComparison.OrdinalIgnoreCase)
                            || (config.WorkingCopyPolicy.Equals("delete-on-success", StringComparison.OrdinalIgnoreCase) && session.FinalState == "Completed");
                        if (shouldDeleteCopy && File.Exists(workingProjectPath))
                        {
                            try
                            {
                                File.Delete(workingProjectPath);
                                Directory.Delete(Path.GetDirectoryName(workingProjectPath), recursive: true);
                                hashes.WorkingCopyCleanedUp = "已自动清理工作副本";
                            }
                            catch (Exception ex) { hashes.WorkingCopyCleanedUp = "清理失败: " + ex.Message; }
                        }
                        else
                        {
                            hashes.WorkingCopyCleanedUp = "已按策略保留副本";
                        }
                    }
                    else
                    {
                        hashes.MasterSha256After = hashes.MasterSha256Before;
                        hashes.CopySha256After = hashes.CopySha256Before;
                        hashes.MasterUnchanged = true;
                        hashes.CopyUnchanged = true;
                        hashes.WorkingCopyCleanedUp = "Mock 模式无磁盘副本";
                    }
                    Utilities.WriteJsonAtomic(Path.Combine(runDir, "project-hashes.json"), hashes);
                }

                // Offline Analysis + Report Generation + SHA-256 Evidence Manifest
                var (summary, troughs, raw) = OfflineAnalyzer.AnalyzeRunDirectory(runDir);
                ReportGenerator.GenerateAll(runDir, summary, troughs, raw);
                Utilities.WriteManifestSha256(runDir);

                if (!quiet)
                {
                    Console.WriteLine($"[完成] 结果目录: {runDir}");
                    Console.WriteLine($"[报告] HTML: {Path.Combine(runDir, "analysis", "report.html")}");
                    Console.WriteLine($"[退出码] {summary.RecommendedExitCode}");
                }

                return (summary.RecommendedExitCode, runDir, summary);
            }
            finally
            {
                Win32Native.SetThreadExecutionState(Win32Native.EXECUTION_STATE.ES_CONTINUOUS);
                if (machineMutex != null)
                {
                    if (acquiredMutex) { try { machineMutex.ReleaseMutex(); } catch { } }
                    machineMutex.Dispose();
                }
            }
        }

        /// <summary>
        /// "Global\" covers every login session (remote desktop, services); "Local\" only the current one.
        /// Any user may open the lock, otherwise a second user would get "access denied" instead of "already running".
        /// </summary>
        /// <returns>null when the lock exists but belongs to someone who does not share it: another run is active</returns>
        private static Mutex OpenMachineLock()
        {
            const string name = "Global\\VdeStress_MachineWide_FormalLock";
            try
            {
                var everyone = new MutexSecurity();
                everyone.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), MutexRights.Synchronize | MutexRights.Modify, AccessControlType.Allow));
                everyone.AddAccessRule(new MutexAccessRule(WindowsIdentity.GetCurrent().User, MutexRights.FullControl, AccessControlType.Allow));
                return new Mutex(false, name, out _, everyone);
            }
            catch (UnauthorizedAccessException) { return null; }
        }

        internal static bool IsStopRequested(string dir) =>
            !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "stop.flag"));

        private static (int, string, AnalysisSummary) StoppedBeforeStart(string runDir, bool quiet)
        {
            if (!quiet) Console.WriteLine("[停止] 在开始压测之前停止，没有生成报告。");
            return (ExitCodes.UserAborted, runDir, null);
        }

        private static string TryReadCrashFaultModuleFromEventLog(int pid)
        {
            try
            {
                using (var log = new EventLog("Application"))
                {
                    int checkedCount = 0;
                    for (int i = log.Entries.Count - 1; i >= 0 && checkedCount < 40; i--, checkedCount++)
                    {
                        var entry = log.Entries[i];
                        if ((DateTime.Now - entry.TimeGenerated).TotalMinutes > 5) break;
                        if (entry.Source.Equals("Application Error", StringComparison.OrdinalIgnoreCase) &&
                            (entry.Message.Contains("VdeStress.Host.exe") || entry.Message.Contains($"0x{pid:x}")))
                        {
                            return entry.Message.Replace("\r", " ").Replace("\n", " ");
                        }
                    }
                }
            }
            catch { }
            return "";
        }

        private static void WriteVmDiffCsv(string path, List<VmRegionDiffRecord> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine("category,sub_detail,baseline_bytes,end_bytes,delta_bytes,baseline_regions,end_regions,delta_regions");
            foreach (var r in rows)
                sb.AppendLine($"{Utilities.CsvEscape(r.Category)},{Utilities.CsvEscape(r.SubDetail)},{r.BaselineBytes},{r.EndBytes},{r.DeltaBytes},{r.BaselineRegionCount},{r.EndRegionCount},{r.DeltaRegionCount}");
            Utilities.WriteTextAtomic(path, sb.ToString());
        }

        private static void WriteHandleDiffCsv(string path, List<HandleTypeDiffRecord> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine("type_name,baseline_count,end_count,delta_count");
            foreach (var r in rows)
                sb.AppendLine($"{Utilities.CsvEscape(r.TypeName)},{r.BaselineCount},{r.EndCount},{r.DeltaCount}");
            Utilities.WriteTextAtomic(path, sb.ToString());
        }
    }
}
