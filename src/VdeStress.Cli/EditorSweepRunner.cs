using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VdeStress.Analyzer;
using VdeStress.Attribution;
using VdeStress.Common;

namespace VdeStress.Cli
{
    /// <summary>
    /// Orchestrates unattended in-process VDE editor sweeps via VdeStress.EditorHost.exe:
    /// - Read-only master .tolb protection (copy + pre/post SHA-256)
    /// - External 1 Hz process-tree resource monitor (PrivateBytes, WS, Handles, GDI, USER)
    /// - External WM_NULL UI responsiveness probe
    /// - Synchronized ClrMD before/after GC heap snapshots for surviving Window/Editor/View object diffing
    /// - Unattended stall/timeout watchdog with MiniDump capture
    /// - Offline re-analyzable CSV/JSON artifacts & single-file Chinese HTML report
    /// </summary>
    public static class EditorSweepRunner
    {
        public static (int ExitCode, string RunDir, EditorSweepSummary Summary) Execute(
            EditorSweepSpec spec,
            string outputRoot,
            string label,
            bool quiet = false)
        {
            spec = spec ?? new EditorSweepSpec();
            string scope = string.IsNullOrWhiteSpace(spec.Scope) ? "project" : spec.Scope.Trim().ToLowerInvariant();
            spec.Scope = scope;
            string target = string.IsNullOrWhiteSpace(spec.TargetKind) ? "vde" : spec.TargetKind.Trim().ToLowerInvariant();
            spec.TargetKind = target;
            if (string.IsNullOrWhiteSpace(spec.VdeRoot))
                spec.VdeRoot = Environment.GetEnvironmentVariable("INSWORKS_VDEROOT") ?? "";

            string baseName = !string.IsNullOrWhiteSpace(label)
                ? label
                : (scope == "all-tools" ? "AllTools"
                   : scope == "examples" ? "Examples"
                   : (!string.IsNullOrWhiteSpace(spec.ProjectPath)
                       ? Path.GetFileNameWithoutExtension(spec.ProjectPath.TrimEnd('\\', '/'))
                       : scope));
            if (string.IsNullOrWhiteSpace(spec.Name)) spec.Name = $"{baseName}_{scope}";

            string outRoot = string.IsNullOrWhiteSpace(outputRoot)
                ? Path.Combine(Directory.GetCurrentDirectory(), "runs")
                : Path.GetFullPath(outputRoot);
            string safeLabel = string.Join("_", spec.Name.Split(Path.GetInvalidFileNameChars()));
            string runDir = Path.Combine(outRoot, $"{DateTime.Now:yyyyMMdd_HHmmss}_editor-sweep_{safeLabel}");
            string sweepDir = EditorSweepFiles.Dir(runDir);
            string analysisDir = Path.Combine(runDir, "analysis");
            string workDir = Path.Combine(runDir, "workcopy");
            Directory.CreateDirectory(sweepDir);
            Directory.CreateDirectory(analysisDir);
            if (!quiet) Console.WriteLine($"[会话] {runDir}");

            var data = new EditorSweepRunData
            {
                Spec = spec,
                StartedUtc = DateTime.UtcNow.ToString("o"),
                TargetKind = target,
                OsVersion = Environment.OSVersion.VersionString,
                DpiScalePct = Win32Native.GetDpiScalePercent()
            };

            var swTotal = Stopwatch.StartNew();
            Win32Native.SetThreadExecutionState(Win32Native.EXECUTION_STATE.ES_CONTINUOUS | Win32Native.EXECUTION_STATE.ES_SYSTEM_REQUIRED);
            try
            {
                // Step 1: Discover and safely copy master .tolb files (for real VDE project/folder/examples scopes)
                string workProjectsFile = "";
                if (target == "vde" && scope != "all-tools")
                {
                    if (!PrepareProtectedWorkCopies(spec, workDir, sweepDir, data, out workProjectsFile, quiet))
                    {
                        FinalizeAndReport(runDir, data, swTotal, quiet, out var earlySum);
                        return (earlySum.RecommendedExitCode, runDir, earlySum);
                    }
                }

                if (target == "vde" && (string.IsNullOrWhiteSpace(spec.VdeRoot) || !Directory.Exists(spec.VdeRoot)))
                {
                    data.SetupError = $"未找到 VDE 安装目录：{spec.VdeRoot}（请通过 --vde-root 指定）";
                    FinalizeAndReport(runDir, data, swTotal, quiet, out var noVdeSum);
                    return (noVdeSum.RecommendedExitCode, runDir, noVdeSum);
                }

                // Step 2: Launch VdeStress.EditorHost.exe with ClrMD sync handshake & external monitor
                string hostExe = RunOrchestrator.ResolveToolExe("VdeStress.EditorHost.exe");
                string specPath = EditorSweepFiles.SpecPath(runDir);
                Utilities.WriteJsonAtomic(specPath, spec);

                string syncPrefix = "VdeSweep_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                string args = $"--spec {RunProcess.Quote(specPath)} --run-dir {RunProcess.Quote(runDir)} --sync-prefix {syncPrefix}";
                if (!string.IsNullOrEmpty(workProjectsFile))
                    args += $" --projects-file {RunProcess.Quote(workProjectsFile)}";

                var psi = new ProcessStartInfo(hostExe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = false,
                    WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                };
                if (target == "vde") RunOrchestrator.ApplyVdeEnvironment(psi, spec.VdeRoot);

                using (var job = new JobObjectGuard())
                using (var evBaseReady = new EventWaitHandle(false, EventResetMode.ManualReset, syncPrefix + "_BaselineReady"))
                using (var evBaseCont = new EventWaitHandle(false, EventResetMode.ManualReset, syncPrefix + "_BaselineContinue"))
                using (var evEndReady = new EventWaitHandle(false, EventResetMode.ManualReset, syncPrefix + "_EndReady"))
                using (var evEndCont = new EventWaitHandle(false, EventResetMode.ManualReset, syncPrefix + "_EndContinue"))
                using (var proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        data.SetupError = "无法启动 VdeStress.EditorHost.exe";
                        FinalizeAndReport(runDir, data, swTotal, quiet, out var errSum);
                        return (errSum.RecommendedExitCode, runDir, errSum);
                    }

                    job.Assign(proc);
                    data.HostPid = proc.Id;
                    if (!quiet) Console.WriteLine($"[巡检] 已启动编辑器宿主 PID={proc.Id}（scope={scope}, target={target}, repeat={spec.Repeat}）");

                    var pings = new List<UiPingSample>();
                    var pingLock = new object();
                    using (var monitorStop = new ManualResetEventSlim(false))
                    {
                        var monitorThread = new Thread(() => MonitorLoop(proc.Id, spec, runDir, monitorStop, pings, pingLock))
                        {
                            IsBackground = true,
                            Name = "EditorSweepMonitor"
                        };
                        monitorThread.Start();

                        ManagedHeapSnapshot baseSnap = null;
                        bool baseCaptured = false;
                        bool endCaptured = false;
                        string statusPath = Path.Combine(sweepDir, "host-status.json");
                        DateTime lastProgressUtc = DateTime.UtcNow;
                        string lastStatusSignature = "";
                        int totalTimeoutSec = Math.Max(60, spec.TotalTimeoutSeconds);
                        int stallTimeoutSec = Math.Max(45, spec.ItemTimeoutSeconds + 30);

                        try
                        {
                            while (!proc.HasExited)
                            {
                                // Handshake 1: Baseline ClrMD snapshot right before sweep begins
                                if (!baseCaptured && evBaseReady.WaitOne(0))
                                {
                                    baseCaptured = true;
                                    lastProgressUtc = DateTime.UtcNow;
                                    baseSnap = ClrMdManagedDiffer.CaptureLiveSnapshot(proc.Id, out string bMsg);
                                    if (bMsg != "OK") data.ClrMdStatus = "基线快照失败：" + bMsg;
                                    evBaseCont.Set();
                                }

                                // Handshake 2: End ClrMD snapshot right after all editors closed & GC compacted
                                if (!endCaptured && evEndReady.WaitOne(0))
                                {
                                    endCaptured = true;
                                    lastProgressUtc = DateTime.UtcNow;
                                    if (baseSnap != null && string.IsNullOrEmpty(data.ClrMdStatus))
                                    {
                                        var endSnap = ClrMdManagedDiffer.CaptureLiveSnapshot(proc.Id, out string eMsg);
                                        if (eMsg == "OK")
                                        {
                                            data.WindowObjectDiffs = ClrMdManagedDiffer.DiffWindowObjectCounts(baseSnap, endSnap);
                                            long leaked = data.WindowObjectDiffs.Where(w => w.DeltaCount > 0).Sum(w => w.DeltaCount);
                                            data.ClrMdStatus = $"ClrMD 窗口比对完成（跟踪 {data.WindowObjectDiffs.Count} 类窗口/编辑窗，净增 +{leaked}）";
                                        }
                                        else
                                        {
                                            data.ClrMdStatus = "结束快照失败：" + eMsg;
                                        }
                                    }
                                    else if (string.IsNullOrEmpty(data.ClrMdStatus))
                                    {
                                        data.ClrMdStatus = "跳过（未收到基线快照）";
                                    }
                                    evEndCont.Set();
                                }

                                // Track host progress for stall watchdog
                                try
                                {
                                    if (File.Exists(statusPath))
                                    {
                                        string sig = File.GetLastWriteTimeUtc(statusPath).Ticks + ":" + new FileInfo(statusPath).Length;
                                        if (sig != lastStatusSignature)
                                        {
                                            lastStatusSignature = sig;
                                            lastProgressUtc = DateTime.UtcNow;
                                        }
                                    }
                                }
                                catch { }

                                // Stop requested by user
                                if (RunOrchestrator.IsStopRequested(runDir))
                                {
                                    data.Stopped = true;
                                    if (!proc.WaitForExit(15000))
                                    {
                                        Win32Native.KillProcessTree(proc.Id);
                                        proc.WaitForExit(5000);
                                    }
                                    break;
                                }

                                // Watchdog: total timeout or single-item stall (e.g., modal error dialog blocking UI thread)
                                bool totalOver = swTotal.Elapsed.TotalSeconds > totalTimeoutSec;
                                bool stalled = (DateTime.UtcNow - lastProgressUtc).TotalSeconds > stallTimeoutSec;
                                if (totalOver || stalled)
                                {
                                    string reason = totalOver
                                        ? $"巡检超过总时长上限 ({totalTimeoutSec}s)"
                                        : $"巡检宿主连续 {stallTimeoutSec}s 无进展（可能被异常弹窗或死锁阻塞）";
                                    data.HostTimedOut = true;
                                    data.Notes.Add("看门狗强杀原因：" + reason);
                                    if (!quiet) Console.Error.WriteLine("[看门狗] " + reason + "，正在保存 MiniDump 并终止宿主...");
                                    string dumpPath = Path.Combine(sweepDir, "hang-dump.dmp");
                                    if (Win32Native.TryWriteMiniDump(proc.Id, dumpPath, fullMemory: false))
                                        data.Notes.Add("已保存故障转储：" + dumpPath);
                                    Win32Native.KillProcessTree(proc.Id);
                                    proc.WaitForExit(5000);
                                    break;
                                }

                                Thread.Sleep(150);
                            }
                        }
                        finally
                        {
                            monitorStop.Set();
                            try { monitorThread.Join(5000); } catch { }
                            lock (pingLock) data.Pings = pings.ToList();
                        }

                        if (proc.HasExited)
                        {
                            data.HostExitCode = proc.ExitCode;
                            data.HostExitCodeDecoded = Win32Native.DecodeNativeExitCode(proc.ExitCode);
                            if (!data.Stopped && !data.HostTimedOut && proc.ExitCode != 0)
                                data.HostCrashed = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                data.SetupError = "编辑器巡检运行异常：" + ex.Message;
                if (!quiet) Console.Error.WriteLine("[巡检异常] " + ex);
            }
            finally
            {
                Win32Native.SetThreadExecutionState(Win32Native.EXECUTION_STATE.ES_CONTINUOUS);

                // Post-run master SHA-256 verification & workcopy cleanup
                bool allOk = true;
                foreach (var h in data.ProjectHashes)
                {
                    try
                    {
                        if (File.Exists(h.MasterPath))
                        {
                            h.MasterSha256After = Utilities.ComputeFileSha256(h.MasterPath);
                            h.MasterUnchanged = string.Equals(h.MasterSha256Before, h.MasterSha256After, StringComparison.OrdinalIgnoreCase);
                        }
                        else
                        {
                            h.MasterUnchanged = false;
                        }
                        if (!h.MasterUnchanged) allOk = false;
                    }
                    catch { h.MasterUnchanged = false; allOk = false; }
                    h.WorkingCopyCleanedUp = "Yes";
                }
                data.AllMastersUnchanged = allOk;
                try { if (Directory.Exists(workDir)) Directory.Delete(workDir, true); } catch { }
            }

            // Read streamed host metadata, errors, and items.jsonl
            ReadHostArtifacts(sweepDir, data);
            FinalizeAndReport(runDir, data, swTotal, quiet, out var summary);
            return (summary.RecommendedExitCode, runDir, summary);
        }

        public static int Reanalyze(string runDir)
        {
            string runJson = EditorSweepFiles.Run(runDir);
            if (!File.Exists(runJson))
            {
                Console.Error.WriteLine("找不到编辑器巡检数据：" + runJson);
                return ExitCodes.PreflightError;
            }
            var data = Utilities.FromJson<EditorSweepRunData>(File.ReadAllText(runJson, Encoding.UTF8));
            var (rc, _) = JudgeAndWriteReport(runDir, data, quiet: false);
            return rc;
        }

        private static bool PrepareProtectedWorkCopies(
            EditorSweepSpec spec,
            string workDir,
            string sweepDir,
            EditorSweepRunData data,
            out string workProjectsFile,
            bool quiet)
        {
            workProjectsFile = "";
            var masters = new List<string>();
            string scope = spec.Scope;

            if (scope == "project")
            {
                if (string.IsNullOrWhiteSpace(spec.ProjectPath) || !File.Exists(spec.ProjectPath))
                {
                    data.SetupError = "请通过 --project 指定存在的 .tolb 工程文件。";
                    return false;
                }
                masters.Add(Path.GetFullPath(spec.ProjectPath));
            }
            else if (scope == "folder")
            {
                string folder = spec.ProjectPath ?? "";
                if (File.Exists(folder)) folder = Path.GetDirectoryName(Path.GetFullPath(folder)) ?? "";
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    data.SetupError = $"未找到待扫描目录：{spec.ProjectPath}（请通过 --dir 或 --project 指定）";
                    return false;
                }
                masters.AddRange(Directory.GetFiles(folder, "*.tolb", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
                if (masters.Count == 0)
                {
                    data.SetupError = $"目录中未找到任何 .tolb 工程：{folder}";
                    return false;
                }
            }
            else if (scope == "examples")
            {
                string exDir = Path.Combine(spec.VdeRoot ?? "", "Examples");
                if (Directory.Exists(exDir))
                {
                    masters.AddRange(Directory.GetFiles(exDir, "*.tolb", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
                }
                if (masters.Count == 0)
                {
                    // Let EditorHost resolve via InsToolEditorAssistant.GetExampleToolBlocks()
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(spec.Filter))
                masters = masters.Where(m => Path.GetFileName(m).IndexOf(spec.Filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (spec.Limit > 0 && masters.Count > spec.Limit)
                masters = masters.Take(spec.Limit).ToList();

            if (masters.Count == 0)
            {
                data.SetupError = $"筛选后没有符合条件的 .tolb 工程（Filter={spec.Filter}）。";
                return false;
            }

            Directory.CreateDirectory(workDir);
            var copyPaths = new List<string>();
            for (int i = 0; i < masters.Count; i++)
            {
                string master = masters[i];
                string fileName = Path.GetFileName(master);
                string dst = masters.Count == 1
                    ? Path.Combine(workDir, fileName)
                    : Path.Combine(workDir, $"{i + 1:D3}_{fileName}");
                if (!quiet) Console.WriteLine($"[母本保护] 复制副本 ({i + 1}/{masters.Count}): {fileName}");
                string hBefore = Utilities.ComputeFileSha256(master);
                File.Copy(master, dst, overwrite: true);
                string hCopy = Utilities.ComputeFileSha256(dst);
                if (!string.Equals(hBefore, hCopy, StringComparison.OrdinalIgnoreCase))
                {
                    data.SetupError = $"副本 SHA-256 校验失败：{master}";
                    return false;
                }
                data.ProjectHashes.Add(new ProjectHashManifest
                {
                    MasterPath = master,
                    WorkingCopyPath = dst,
                    MasterSizeBytes = new FileInfo(master).Length,
                    MasterSha256Before = hBefore,
                    CopySha256Before = hCopy,
                    MasterUnchanged = true
                });
                copyPaths.Add(dst);
            }

            workProjectsFile = Path.Combine(sweepDir, "work-projects.txt");
            Utilities.WriteTextAtomic(workProjectsFile, string.Join(Environment.NewLine, copyPaths));
            return true;
        }

        private static void ReadHostArtifacts(string sweepDir, EditorSweepRunData data)
        {
            string metaPath = Path.Combine(sweepDir, "host-meta.json");
            if (File.Exists(metaPath))
            {
                try
                {
                    var jo = JObject.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
                    data.VdeVersion = (string)jo["VdeVersion"] ?? data.VdeVersion;
                    if (jo["DpiScalePct"] != null) data.DpiScalePct = (int)jo["DpiScalePct"];
                }
                catch { }
            }

            string countersPath = Path.Combine(sweepDir, "host-counters.json");
            if (File.Exists(countersPath))
            {
                try
                {
                    var jo = JObject.Parse(File.ReadAllText(countersPath, Encoding.UTF8));
                    data.BaselinePrivateBytes = (long?)jo["BaselinePrivateBytes"] ?? 0;
                    data.BaselineGdi = (int?)jo["BaselineGdi"] ?? 0;
                    data.BaselineUser = (int?)jo["BaselineUser"] ?? 0;
                    data.BaselineHandles = (int?)jo["BaselineHandles"] ?? 0;
                    data.EndPrivateBytes = (long?)jo["EndPrivateBytes"] ?? 0;
                    data.EndGdi = (int?)jo["EndGdi"] ?? 0;
                    data.EndUser = (int?)jo["EndUser"] ?? 0;
                    data.EndHandles = (int?)jo["EndHandles"] ?? 0;
                }
                catch { }
            }

            string errPath = Path.Combine(sweepDir, "host-error.txt");
            if (File.Exists(errPath))
            {
                try
                {
                    string err = File.ReadAllText(errPath, Encoding.UTF8).Trim();
                    if (!string.IsNullOrEmpty(err))
                    {
                        string firstLine = err.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? err;
                        if (string.IsNullOrEmpty(data.SetupError) && data.Items.Count == 0)
                            data.SetupError = "宿主初始化/执行失败：" + firstLine;
                        else
                            data.Notes.Add("宿主错误记录：" + firstLine);
                    }
                }
                catch { }
            }

            string tracePath = Path.Combine(sweepDir, "host-trace.log");
            if ((data.HostCrashed || data.HostTimedOut) && File.Exists(tracePath))
            {
                try
                {
                    var lastLines = File.ReadAllLines(tracePath, Encoding.UTF8).Where(l => !string.IsNullOrWhiteSpace(l)).Reverse().Take(3).Reverse().ToList();
                    if (lastLines.Count > 0)
                        data.Notes.Add("崩溃/超时前最后步骤：" + string.Join(" -> ", lastLines));
                }
                catch { }
            }

            string jsonlPath = Path.Combine(sweepDir, "items.jsonl");
            if (File.Exists(jsonlPath))
            {
                foreach (var line in File.ReadAllLines(jsonlPath, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var item = JsonConvert.DeserializeObject<EditorSweepItemResult>(line);
                        if (item != null) data.Items.Add(item);
                    }
                    catch { }
                }
            }
        }

        private static void FinalizeAndReport(string runDir, EditorSweepRunData data, Stopwatch swTotal, bool quiet, out EditorSweepSummary summary)
        {
            swTotal.Stop();
            data.ActualDurationSeconds = swTotal.Elapsed.TotalSeconds;
            data.EndedUtc = DateTime.UtcNow.ToString("o");

            WriteItemsCsv(EditorSweepFiles.ItemsCsv(runDir), data.Items);
            WritePingsCsv(EditorSweepFiles.PingsCsv(runDir), data.Pings);
            Utilities.WriteJsonAtomic(EditorSweepFiles.Run(runDir), data);

            var (_, sum) = JudgeAndWriteReport(runDir, data, quiet);
            summary = sum;
            try { Utilities.WriteManifestSha256(runDir); } catch { }
        }

        private static (int ExitCode, EditorSweepSummary Summary) JudgeAndWriteReport(string runDir, EditorSweepRunData data, bool quiet)
        {
            List<ResourceSample> res = null;
            string resCsv = EditorSweepFiles.ResourcesCsv(runDir);
            if (File.Exists(resCsv))
            {
                try { res = OfflineAnalyzer.ReadResourcesCsv(resCsv); } catch { }
            }

            var sweepSum = EditorSweepJudge.Evaluate(data, res);
            var generic = EditorSweepJudge.ToAnalysisSummary(data, sweepSum, runDir);
            string analysisDir = Path.Combine(runDir, "analysis");
            Directory.CreateDirectory(analysisDir);

            Utilities.WriteJsonAtomic(Path.Combine(analysisDir, "sweep-summary.json"), sweepSum);
            Utilities.WriteTextAtomic(Path.Combine(analysisDir, "report.html"), EditorSweepReport.Build(data, sweepSum, runDir));
            Utilities.WriteJsonAtomic(Path.Combine(analysisDir, "summary.json"), generic);

            if (!quiet)
            {
                Console.WriteLine($"[巡检完成] {sweepSum.OverallHeadline}（通过 {sweepSum.ItemsPassed}/{sweepSum.ItemsTotal}，参数页 {sweepSum.TotalParamTabsVisited}，显示记录 {sweepSum.TotalRecordsVisited}，退出码={sweepSum.RecommendedExitCode}）");
                Console.WriteLine($"[报告] {Path.Combine(analysisDir, "report.html")}");
            }
            return (sweepSum.RecommendedExitCode, sweepSum);
        }

        // =====================================================================
        // External Resource Monitor + WM_NULL Probe
        // =====================================================================

        private static void MonitorLoop(
            int targetPid,
            EditorSweepSpec spec,
            string runDir,
            ManualResetEventSlim stopEv,
            List<UiPingSample> pings,
            object pingLock)
        {
            string resCsv = EditorSweepFiles.ResourcesCsv(runDir);
            string statusPath = Path.Combine(runDir, "status.json");
            string hostStatusPath = Path.Combine(EditorSweepFiles.Dir(runDir), "host-status.json");
            long qpcFreq = Math.Max(1, Win32Native.GetQpcFrequency());
            long qpcT0 = Win32Native.GetQpcTicks();
            int intervalMs = Math.Max(250, spec.SampleIntervalMs > 0 ? spec.SampleIntervalMs : 1000);
            int hangTimeoutMs = (int)Math.Max(500, spec.MaxSinglePingMs + 250);
            int sample = 0;

            using (var sw = new StreamWriter(new FileStream(resCsv, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)))
            {
                sw.WriteLine("sample,ts_utc,qpc_ticks,elapsed_s,pid,child_procs,private_bytes,private_peak_bytes,working_set_bytes,peak_working_set_bytes,hard_page_faults_delta,handle_count,gdi_objects,user_objects,thread_count,proc_cpu_ms,proc_cpu_pct_total,sys_cpu_pct,top_other_proc,cpu_freq_mhz,avail_phys_mb,commit_avail_mb,gpu_dedicated_mb,gpu_shared_mb,gen2_count,state,iteration,alive");
                sw.Flush();

                while (!stopEv.Wait(intervalMs))
                {
                    if (!SampleProcessTree(targetPid, out long priv, out long ws, out int hnd, out int gdi, out int usr, out int thr))
                        break;

                    int itemsDone = 0;
                    try
                    {
                        if (File.Exists(hostStatusPath))
                        {
                            var jo = JObject.Parse(File.ReadAllText(hostStatusPath, Encoding.UTF8));
                            itemsDone = (int?)jo["ItemsDone"] ?? 0;
                        }
                    }
                    catch { }

                    long nowQpc = Win32Native.GetQpcTicks();
                    double elapsedS = (nowQpc - qpcT0) / (double)qpcFreq;
                    string nowUtc = DateTime.UtcNow.ToString("o");
                    sample++;

                    sw.WriteLine(string.Join(",",
                        sample.ToString(CultureInfo.InvariantCulture),
                        nowUtc,
                        nowQpc.ToString(CultureInfo.InvariantCulture),
                        elapsedS.ToString("F3", CultureInfo.InvariantCulture),
                        targetPid.ToString(CultureInfo.InvariantCulture),
                        "0",
                        priv.ToString(CultureInfo.InvariantCulture),
                        priv.ToString(CultureInfo.InvariantCulture),
                        ws.ToString(CultureInfo.InvariantCulture),
                        ws.ToString(CultureInfo.InvariantCulture),
                        "0",
                        hnd.ToString(CultureInfo.InvariantCulture),
                        gdi.ToString(CultureInfo.InvariantCulture),
                        usr.ToString(CultureInfo.InvariantCulture),
                        thr.ToString(CultureInfo.InvariantCulture),
                        "0", "0", "0", "", "0", "0", "0", "", "", "",
                        "Running",
                        Math.Max(1, itemsDone).ToString(CultureInfo.InvariantCulture),
                        "1"));
                    if (sample % 4 == 0) sw.Flush();

                    double pingMs = 0;
                    if (Win32Native.ProbeUiResponsiveness(targetPid, hangTimeoutMs, out pingMs, out bool timedOut, out string title))
                    {
                        lock (pingLock)
                        {
                            pings.Add(new UiPingSample
                            {
                                Sample = sample,
                                TsUtc = nowUtc,
                                ElapsedSeconds = elapsedS,
                                PingMs = pingMs,
                                TimedOut = timedOut,
                                Stutter = pingMs > spec.MaxP95PingMs,
                                Hung = timedOut || pingMs > spec.MaxSinglePingMs,
                                WindowTitle = title ?? "",
                                Alive = true
                            });
                        }
                    }

                    try
                    {
                        Utilities.WriteJsonAtomic(statusPath, new
                        {
                            ts_utc = nowUtc,
                            pid = targetPid,
                            state = "Running",
                            iteration = itemsDone,
                            elapsed_s = Math.Round(elapsedS, 1),
                            last_elapsed_ms = Math.Round(pingMs, 2),
                            private_mib = Math.Round(priv / (1024.0 * 1024.0), 2),
                            working_set_mib = Math.Round(ws / (1024.0 * 1024.0), 2),
                            handles = hnd,
                            gdi_objects = gdi,
                            user_objects = usr,
                            sys_cpu_pct = 0.0
                        });
                    }
                    catch { }
                }
                sw.Flush();
            }
        }

        private static bool SampleProcessTree(int rootPid, out long priv, out long ws, out int hnd, out int gdi, out int usr, out int thr)
        {
            priv = ws = 0; hnd = gdi = usr = thr = 0;
            var pids = Win32Native.GetProcessTreePids(rootPid);
            if (pids.Count == 0) return false;

            bool anyAlive = false;
            foreach (int pid in pids)
            {
                IntPtr h = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_INFORMATION | Win32Native.PROCESS_VM_READ, false, pid);
                if (h == IntPtr.Zero) continue;
                try
                {
                    if (!Win32Native.GetExitCodeProcess(h, out uint ec) || ec != Win32Native.STILL_ACTIVE) continue;
                    anyAlive = true;
                    if (Win32Native.GetProcessMemoryInfo(h, out var pmc, (uint)Marshal.SizeOf(typeof(Win32Native.PROCESS_MEMORY_COUNTERS_EX))))
                    {
                        priv += (long)pmc.PrivateUsage.ToUInt64();
                        ws += (long)pmc.WorkingSetSize.ToUInt64();
                    }
                    if (Win32Native.GetProcessHandleCount(h, out uint hc)) hnd += (int)hc;
                    gdi += (int)Win32Native.GetGuiResources(h, Win32Native.GR_GDIOBJECTS);
                    usr += (int)Win32Native.GetGuiResources(h, Win32Native.GR_USEROBJECTS);
                    try { using (var p = Process.GetProcessById(pid)) thr += p.Threads.Count; } catch { }
                }
                finally { Win32Native.CloseHandle(h); }
            }
            return anyAlive;
        }

        private static void WriteItemsCsv(string path, List<EditorSweepItemResult> items)
        {
            var sb = new StringBuilder();
            sb.AppendLine("index,pass_index,kind,name,tool_type,parent_path,depth,passed,runs_executed,runs_accepted,tabs_visited,tabs_total,records_visited,records_total,elapsed_ms,private_before,private_after,gdi_before,gdi_after,user_before,user_after,handles_before,handles_after,last_result,error,ts_utc");
            foreach (var it in items)
            {
                sb.AppendLine(string.Join(",",
                    it.Index.ToString(CultureInfo.InvariantCulture),
                    it.PassIndex.ToString(CultureInfo.InvariantCulture),
                    Utilities.CsvEscape(it.Kind),
                    Utilities.CsvEscape(it.Name),
                    Utilities.CsvEscape(it.ToolType),
                    Utilities.CsvEscape(it.ParentPath),
                    it.Depth.ToString(CultureInfo.InvariantCulture),
                    it.Passed ? "1" : "0",
                    it.RunsExecuted.ToString(CultureInfo.InvariantCulture),
                    it.RunsAccepted.ToString(CultureInfo.InvariantCulture),
                    it.ParamTabsVisited.ToString(CultureInfo.InvariantCulture),
                    it.ParamTabsTotal.ToString(CultureInfo.InvariantCulture),
                    it.RecordsVisited.ToString(CultureInfo.InvariantCulture),
                    it.RecordsTotal.ToString(CultureInfo.InvariantCulture),
                    it.ElapsedMs.ToString("F2", CultureInfo.InvariantCulture),
                    it.PrivateBytesBefore.ToString(CultureInfo.InvariantCulture),
                    it.PrivateBytesAfter.ToString(CultureInfo.InvariantCulture),
                    it.GdiBefore.ToString(CultureInfo.InvariantCulture),
                    it.GdiAfter.ToString(CultureInfo.InvariantCulture),
                    it.UserBefore.ToString(CultureInfo.InvariantCulture),
                    it.UserAfter.ToString(CultureInfo.InvariantCulture),
                    it.HandlesBefore.ToString(CultureInfo.InvariantCulture),
                    it.HandlesAfter.ToString(CultureInfo.InvariantCulture),
                    Utilities.CsvEscape(it.LastRunResult),
                    Utilities.CsvEscape(it.Error),
                    it.TimestampUtc));
            }
            Utilities.WriteTextAtomic(path, sb.ToString());
        }

        private static void WritePingsCsv(string path, List<UiPingSample> pings)
        {
            var sb = new StringBuilder();
            sb.AppendLine("sample,ts_utc,elapsed_s,ping_ms,timed_out,stutter,hung,window_title,alive");
            foreach (var p in pings)
            {
                sb.AppendLine(string.Join(",",
                    p.Sample.ToString(CultureInfo.InvariantCulture),
                    p.TsUtc,
                    p.ElapsedSeconds.ToString("F3", CultureInfo.InvariantCulture),
                    p.PingMs.ToString("F3", CultureInfo.InvariantCulture),
                    p.TimedOut ? "1" : "0",
                    p.Stutter ? "1" : "0",
                    p.Hung ? "1" : "0",
                    Utilities.CsvEscape(p.WindowTitle),
                    p.Alive ? "1" : "0"));
            }
            Utilities.WriteTextAtomic(path, sb.ToString());
        }
    }
}
