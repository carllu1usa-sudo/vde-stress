using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using VdeStress.Analyzer;
using VdeStress.Common;

namespace VdeStress.Cli
{
    public static class Program
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

        private static bool IsLaunchedByDoubleClick()
        {
            try
            {
                var pids = new uint[4];
                return GetConsoleProcessList(pids, 4) == 1 && !Console.IsOutputRedirected;
            }
            catch { return false; }
        }

        public static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            if (args.Length == 0)
            {
                if (IsLaunchedByDoubleClick())
                {
                    string guiExe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "VdeStress.Gui.exe");
                    if (File.Exists(guiExe))
                    {
                        Process.Start(new ProcessStartInfo(guiExe) { UseShellExecute = true });
                        return 0;
                    }
                    PrintUsage();
                    Console.WriteLine();
                    Console.WriteLine("提示：这是命令行工具，请在 PowerShell/CMD 中带参数运行，或双击 VdeStress.Gui.exe。按任意键退出...");
                    Console.ReadKey(true);
                    return 0;
                }
                PrintUsage();
                return 0;
            }
            if (args[0] == "-h" || args[0] == "--help")
            {
                PrintUsage();
                return 0;
            }

            string cmd = args[0].ToLowerInvariant();
            var opts = ParseArgs(args.Skip(1).ToArray());

            // With --log-file the run owes nothing to whoever started it: closing the workbench cannot break a pipe,
            // and a reopened workbench can pick up the log and, at the end, the exit code.
            if (!opts.TryGetValue("log-file", out string logFile)) return Execute(cmd, opts);
            using (var log = TextWriter.Synchronized(new StreamWriter(new FileStream(logFile, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true }))
            {
                Console.SetOut(log);
                Console.SetError(log);
                int rc = Execute(cmd, opts);
                File.WriteAllText(logFile + ".exit", rc.ToString(CultureInfo.InvariantCulture));
                return rc;
            }
        }

        private static int Execute(string cmd, Dictionary<string, string> opts)
        {
            try
            {
                switch (cmd)
                {
                    case "preflight":
                        return CmdPreflight(opts);
                    case "run":
                        return CmdRun(opts, "formal");
                    case "diagnose":
                        return CmdRun(opts, "diagnose");
                    case "reload-cycle":
                        return CmdReload(opts);
                    case "bisect":
                        return CmdBisect(opts);
                    case "status":
                        return CmdStatus(opts);
                    case "stop":
                        return CmdStop(opts);
                    case "analyze":
                        return CmdAnalyze(opts);
                    case "compare":
                        return CmdCompare(opts);
                    case "calibrate":
                        return CmdCalibrate(opts);
                    case "queue":
                        return CmdQueue(opts);
                    case "verify":
                        return CmdVerify(opts);
                    case "approve":
                        return CmdApprove(opts);
                    case "display-ab":
                        return CmdDisplayAb(opts);
                    case "approve-display":
                        return CmdApproveDisplay(opts);
                    case "ui-test":
                        return CmdUiTest(opts);
                    case "editor-sweep":
                        return CmdEditorSweep(opts);
                    case "verify-mock":
                        return CmdVerifyMock(opts);
                    default:
                        Console.Error.WriteLine($"未知命令: {cmd}");
                        PrintUsage();
                        return ExitCodes.PreflightError;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("致命错误: " + ex);
                return ExitCodes.Fail;
            }
        }

        private static StressConfig LoadOrBuildConfig(Dictionary<string, string> opts, string forceMode)
        {
            StressConfig cfg;
            if (opts.TryGetValue("config", out string cfgPath) && File.Exists(cfgPath))
            {
                cfg = Utilities.FromJson<StressConfig>(File.ReadAllText(cfgPath, Encoding.UTF8));
            }
            else if (opts.TryGetValue("from-run", out string fromRun) && Directory.Exists(fromRun))
            {
                string srcCfg = Path.Combine(fromRun, "resolved-config.json");
                cfg = File.Exists(srcCfg) ? Utilities.FromJson<StressConfig>(File.ReadAllText(srcCfg, Encoding.UTF8)) : new StressConfig();
            }
            else
            {
                cfg = new StressConfig();
            }

            if (!string.IsNullOrEmpty(forceMode)) cfg.Mode = forceMode;
            if (opts.TryGetValue("target", out var t)) cfg.TargetKind = t;
            if (opts.TryGetValue("project", out var p)) cfg.ProjectPath = p;
            if (opts.TryGetValue("vde-root", out var v)) cfg.VdeRoot = v;
            if (opts.TryGetValue("out", out var o)) cfg.OutputRoot = o;
            if (opts.TryGetValue("label", out var l)) cfg.RunLabel = l;
            if (opts.TryGetValue("duration", out var d) && int.TryParse(d, out int ds)) cfg.DurationSeconds = ds;
            if (opts.TryGetValue("max-iter", out var mi) && int.TryParse(mi, out int miv)) cfg.MaxIterations = miv;
            if (opts.TryGetValue("warmup", out var w) && int.TryParse(w, out int ws)) { cfg.WarmupSeconds = ws; cfg.BisectWarmupSeconds = ws; }
            if (opts.TryGetValue("warmup-iter", out var wi) && int.TryParse(wi, out int wiv)) { cfg.WarmupIterations = wiv; cfg.BisectWarmupIterations = wiv; }
            if (opts.TryGetValue("sample-ms", out var sm) && int.TryParse(sm, out int smv)) cfg.SampleIntervalMs = smv;
            if (opts.TryGetValue("window", out var win) && int.TryParse(win, out int winv)) cfg.TroughWindowSeconds = winv;
            if (opts.TryGetValue("strategy", out var st)) cfg.BisectStrategy = st;
            if (opts.TryGetValue("step-seconds", out var ss) && int.TryParse(ss, out int ssv)) cfg.BisectStepSeconds = ssv;
            if (opts.TryGetValue("step-iter", out var si) && int.TryParse(si, out int siv)) cfg.BisectStepIterations = siv;
            if (opts.TryGetValue("symbol-path", out var sp)) cfg.SymbolPath = sp;
            if (opts.TryGetValue("allowed-growth", out var ag) && double.TryParse(ag, NumberStyles.Float, CultureInfo.InvariantCulture, out double agv) && agv > 0) cfg.SlopeYellowMiBPerHour = agv;
            if (opts.ContainsKey("allow-side-effects")) cfg.AllowSideEffects = true;
            if (opts.ContainsKey("allow-concurrent")) cfg.AllowConcurrent = true;
            if (opts.ContainsKey("strict-child-exception")) cfg.StrictChildExceptionWhenAccept = true;
            if (opts.ContainsKey("fail-on-warn")) cfg.FailOnWarn = true;
            if (opts.ContainsKey("no-baseline-gc")) cfg.AlignBaseline = false;

            // M7 Display options
            if (opts.ContainsKey("with-render")) cfg.WithRender = true;
            if (opts.TryGetValue("baseline-image", out var bi)) cfg.DisplayBaselineImagePath = bi;
            if (opts.TryGetValue("max-render-overhead-ms", out var mro) && double.TryParse(mro, NumberStyles.Float, CultureInfo.InvariantCulture, out double mrov)) cfg.DisplayMaxOverheadMs = mrov;
            if (opts.TryGetValue("min-fps", out var mfps) && double.TryParse(mfps, NumberStyles.Float, CultureInfo.InvariantCulture, out double mfpsv)) cfg.DisplayMinFps = mfpsv;
            if (opts.TryGetValue("pixel-tol", out var pt) && int.TryParse(pt, out int ptv)) cfg.DisplayPixelChannelTolerance = ptv;
            if (opts.TryGetValue("max-mismatch-pct", out var mmp) && double.TryParse(mmp, NumberStyles.Float, CultureInfo.InvariantCulture, out double mmpv)) cfg.DisplayMaxMismatchPct = mmpv;
            if (opts.TryGetValue("max-gdi-delta", out var mgd) && int.TryParse(mgd, out int mgdv)) cfg.DisplayMaxGdiDelta = mgdv;
            if (opts.TryGetValue("max-user-delta", out var mud) && int.TryParse(mud, out int mudv)) cfg.DisplayMaxUserDelta = mudv;

            // M8 Desktop UI options
            if (opts.TryGetValue("scenario", out var sc)) cfg.UiScenario = sc;
            if (opts.TryGetValue("scenario-file", out var scf)) { cfg.UiScenarioFile = scf; cfg.UiScenario = "custom"; }
            if (opts.TryGetValue("cycles", out var ucyc) && int.TryParse(ucyc, out int ucycv) && ucycv > 0) cfg.UiCycles = ucycv;
            if (opts.TryGetValue("pid", out var apid) && int.TryParse(apid, out int apidv) && apidv > 0) { cfg.UiAttachPid = apidv; cfg.UiScenario = "attach"; }
            if (opts.TryGetValue("attach-name", out var aname)) { cfg.UiAttachProcessName = aname; cfg.UiScenario = "attach"; }
            if (opts.TryGetValue("max-p95-ping-ms", out var mp95) && double.TryParse(mp95, NumberStyles.Float, CultureInfo.InvariantCulture, out double mp95v)) cfg.UiMaxP95PingMs = mp95v;
            if (opts.TryGetValue("max-single-ping-ms", out var msng) && double.TryParse(msng, NumberStyles.Float, CultureInfo.InvariantCulture, out double msngv)) cfg.UiMaxSinglePingMs = msngv;

            if (string.IsNullOrWhiteSpace(cfg.RunLabel) && !string.IsNullOrWhiteSpace(cfg.ProjectPath))
                cfg.RunLabel = Path.GetFileNameWithoutExtension(cfg.ProjectPath);

            return cfg;
        }

        private static int CmdPreflight(Dictionary<string, string> opts)
        {
            var cfg = LoadOrBuildConfig(opts, "formal");
            string tmp = Path.Combine(Path.GetTempPath(), "vde_stress_preflight_" + Guid.NewGuid().ToString("N"));
            try
            {
                var rep = RunOrchestrator.RunPreflight(cfg, tmp);
                Console.WriteLine($"预检结果: {(rep.Passed ? "通过 (PASS)" : "阻断 (BLOCKED)")}");
                Console.WriteLine($"目标: {rep.TargetKind} | VDE版本: {rep.VdeVersion}");
                Console.WriteLine($"工程: {rep.ProjectPath} ({rep.ProjectSizeBytes / (1024.0 * 1024.0):F2} MiB, SHA256={rep.ProjectSha256})");
                Console.WriteLine($"工具树: 总节点={rep.TotalNodes} (块={rep.BlockNodes}, 叶={rep.LeafNodes}, 禁用={rep.DisabledNodes}), 依赖边={rep.Dependencies.Count}, 标量输出={rep.TrackableScalars}");
                if (rep.Tools.Count > 0)
                {
                    Console.WriteLine("工具清单:");
                    foreach (var t in rep.Tools.Take(40))
                        Console.WriteLine($"  {(t.IsBlock ? "[Block]" : "[Leaf] ")} {t.Path} ({t.TypeName}){(t.Disabled ? " [DISABLED]" : "")}");
                    if (rep.Tools.Count > 40) Console.WriteLine($"  ... 另有 {rep.Tools.Count - 40} 个节点");
                }
                foreach (var sf in rep.SideEffects)
                    Console.WriteLine($"  [副作用-{sf.Category}] {sf.ToolPath} ({sf.ToolType}): {sf.Detail}");
                foreach (var w in rep.Warnings) Console.WriteLine($"  [警告] {w}");
                foreach (var e in rep.BlockingErrors) Console.Error.WriteLine($"  [阻断] {e}");
                return rep.Passed ? ExitCodes.Pass : ExitCodes.PreflightError;
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        private static int CmdRun(Dictionary<string, string> opts, string mode)
        {
            var cfg = LoadOrBuildConfig(opts, mode);
            if (mode == "diagnose" && !opts.ContainsKey("duration") && !opts.ContainsKey("max-iter") && !opts.ContainsKey("config"))
            {
                cfg.DurationSeconds = 2400;
                cfg.WarmupSeconds = 300;
            }
            var (rc, _, _) = RunOrchestrator.ExecuteRun(cfg, quiet: false);
            return rc;
        }

        private static int CmdReload(Dictionary<string, string> opts)
        {
            var cfg = LoadOrBuildConfig(opts, "reload");
            if (!opts.ContainsKey("config"))
            {
                if (!opts.ContainsKey("duration")) cfg.DurationSeconds = 1800;
                cfg.WarmupSeconds = 0;
                cfg.WarmupIterations = 0;
            }
            if (opts.TryGetValue("cycles", out var c) && int.TryParse(c, out int cycles) && cycles > 0) cfg.ReloadMaxCycles = cycles;
            if (opts.TryGetValue("runs-per-cycle", out var r) && int.TryParse(r, out int runs) && runs > 0) cfg.ReloadRunsPerCycle = runs;
            if (opts.TryGetValue("allowed-residue", out var a) && double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double allowed) && allowed > 0) cfg.ReloadAllowedMiBPerCycle = allowed;
            var (rc, _, _) = RunOrchestrator.ExecuteRun(cfg, quiet: false);
            return rc;
        }

        private static int CmdBisect(Dictionary<string, string> opts)
        {
            var cfg = LoadOrBuildConfig(opts, "bisect");
            var (rc, dir, rep) = BisectEngine.ExecuteBisect(cfg, quiet: false);
            if (rep != null)
            {
                Console.WriteLine($"[模式C完成] {rep.SummaryChinese}");
                Console.WriteLine($"[报告] {Path.Combine(dir, "analysis", "report.html")}");
            }
            return rc;
        }

        private static int CmdStatus(Dictionary<string, string> opts)
        {
            if (!opts.TryGetValue("run-dir", out string runDir))
            {
                Console.Error.WriteLine("缺少 --run-dir");
                return ExitCodes.PreflightError;
            }
            string statusFile = Path.Combine(runDir, "status.json");
            if (!File.Exists(statusFile))
            {
                Console.WriteLine("尚未生成实时状态文件: " + statusFile);
                return ExitCodes.PreflightError;
            }
            Console.WriteLine(File.ReadAllText(statusFile, Encoding.UTF8));
            return 0;
        }

        private static int CmdStop(Dictionary<string, string> opts)
        {
            if (!opts.TryGetValue("run-dir", out string runDir))
            {
                Console.Error.WriteLine("缺少 --run-dir");
                return ExitCodes.PreflightError;
            }
            if (!Directory.Exists(runDir))
            {
                Console.Error.WriteLine("结果目录不存在: " + runDir);
                return ExitCodes.PreflightError;
            }
            if (File.Exists(Path.Combine(runDir, "analysis", "summary.json")))
            {
                Console.WriteLine("这次运行已经结束，不需要停止。");
                return 0;
            }

            // A bisect session runs a series of trials under \t; the newest one is the live one.
            string liveDir = runDir;
            string trials = Path.Combine(runDir, "t");
            if (Directory.Exists(trials))
                liveDir = new DirectoryInfo(trials).GetDirectories().OrderByDescending(d => d.CreationTimeUtc).FirstOrDefault()?.FullName ?? runDir;

            // Flag files first: they cover the phases in which no shared memory exists yet (inspection, copying, between trials).
            File.WriteAllText(Path.Combine(runDir, "stop.flag"), DateTime.UtcNow.ToString("o"));
            if (liveDir != runDir) File.WriteAllText(Path.Combine(liveDir, "stop.flag"), DateTime.UtcNow.ToString("o"));

            string mmfName = "";
            int hostPid = 0;
            string metaPath = Path.Combine(liveDir, "control-meta.json");
            if (File.Exists(metaPath))
            {
                var meta = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
                mmfName = (string)meta["mmf_name"] ?? "";
                hostPid = meta["host_pid"] != null ? (int)meta["host_pid"] : 0;
            }

            if (opts.ContainsKey("force") && hostPid > 0)
            {
                Win32Native.KillProcessTree(hostPid);
                Console.WriteLine($"已强制终止进程树 PID={hostPid}");
                return 0;
            }

            if (mmfName.Length > 0)
            {
                try
                {
                    using (var mmf = SharedStateChannel.OpenExisting(mmfName)) mmf.RequestStop();
                    Console.WriteLine("已请求停止：当前这一轮跑完后保存数据并生成报告。");
                    return 0;
                }
                catch (FileNotFoundException) { } // not started yet, or already past the run; the flag file covers the former
            }
            Console.WriteLine("已请求停止：压测还没有开始，准备步骤结束后退出。");
            return 0;
        }

        private static int CmdAnalyze(Dictionary<string, string> opts)
        {
            if (!opts.TryGetValue("run-dir", out string runDir) || !Directory.Exists(runDir))
            {
                Console.Error.WriteLine("缺少有效的 --run-dir");
                return ExitCodes.PreflightError;
            }

            if (File.Exists(VerifyFiles.Run(runDir))) return VerifyRunner.Reanalyze(runDir);
            if (File.Exists(DisplayAbFiles.Data(runDir))) return DisplayAbRunner.Reanalyze(runDir);
            if (File.Exists(UiTestFiles.Run(runDir))) return UiTestRunner.Reanalyze(runDir);
            if (File.Exists(EditorSweepFiles.Run(runDir))) return EditorSweepRunner.Reanalyze(runDir);

            double? tol = opts.TryGetValue("tolerance", out var ts) && double.TryParse(ts, NumberStyles.Float, CultureInfo.InvariantCulture, out double tv) ? tv : (double?)null;
            double? slow = opts.TryGetValue("slow-ms", out var ss) && double.TryParse(ss, NumberStyles.Float, CultureInfo.InvariantCulture, out double sv) ? sv : (double?)null;
            int? warm = opts.TryGetValue("warmup-s", out var ws) && int.TryParse(ws, out int wv) ? wv : (int?)null;
            int? win = opts.TryGetValue("window-s", out var wins) && int.TryParse(wins, out int winv) ? winv : (int?)null;

            bool? strictEx = opts.ContainsKey("strict-child-exception") ? true : (opts.ContainsKey("relaxed-child-exception") ? false : (bool?)null);

            // Offline ETW rescue: if raw ETL files exist in attribution\etw\ and native-alloc-top.json previously failed (e.g. 0x1069),
            // automatically re-parse with the new 5-tier resilient engine before generating the report!
            TryRescueOfflineEtw(runDir);

            var (summary, troughs, raw) = OfflineAnalyzer.AnalyzeRunDirectory(runDir, tol, slow, warm, win, strictEx);
            ReportGenerator.GenerateAll(runDir, summary, troughs, raw);

            Console.WriteLine($"[离线复算完成] 轮次={summary.TotalRuns}, HAC斜率={summary.HacSlopeMiBPerHour:+0.00;-0.00} MiB/h, 标量超差={summary.TotalScalarToleranceViolations}, 退出码={summary.RecommendedExitCode}");
            Console.WriteLine($"[报告] {Path.Combine(runDir, "analysis", "report.html")}");
            return summary.RecommendedExitCode;
        }

        private static void TryRescueOfflineEtw(string runDir)
        {
            try
            {
                string attrDir = Path.Combine(runDir, "attribution");
                string etwDir = Path.Combine(attrDir, "etw");
                if (!Directory.Exists(etwDir)) return;

                bool hasAnyEtl = Directory.GetFiles(etwDir, "*.etl").Any(f => new FileInfo(f).Length >= 4096);
                if (!hasAnyEtl) return;

                string natPath = Path.Combine(attrDir, "native-alloc-top.json");
                bool needsRescue = !File.Exists(natPath);
                if (!needsRescue)
                {
                    var existing = Utilities.FromJson<NativeAllocTopReport>(File.ReadAllText(natPath, Encoding.UTF8));
                    if (existing == null || (existing.TopSources.Count == 0 && (existing.Status.Contains("失败") || existing.Status.Contains("0x1069") || existing.Status.Contains("超时"))))
                        needsRescue = true;
                }
                if (!needsRescue) return;

                var env = RunOrchestrator.CaptureEnvironment(new StressConfig(), Win32Native.GetQpcTicks());
                if (string.IsNullOrEmpty(env.XperfPath) || !File.Exists(env.XperfPath)) return;

                int pid = 0;
                string sessPath = Path.Combine(attrDir, "session-summary.json");
                if (File.Exists(sessPath))
                {
                    var sess = Utilities.FromJson<SessionSummary>(File.ReadAllText(sessPath, Encoding.UTF8));
                    if (sess != null) pid = sess.HostPid;
                }
                if (pid <= 0) return;

                double warmupSec = 0;
                string symbolPath = "";
                string cfgPath = Path.Combine(runDir, "resolved-config.json");
                if (File.Exists(cfgPath))
                {
                    var cfg = Utilities.FromJson<StressConfig>(File.ReadAllText(cfgPath, Encoding.UTF8));
                    if (cfg != null)
                    {
                        warmupSec = cfg.WarmupSeconds;
                        symbolPath = cfg.SymbolPath ?? "";
                    }
                }

                long actualNetDelta = 0;
                string layersPath = Path.Combine(attrDir, "attribution-layers.json");
                if (File.Exists(layersPath))
                {
                    var ly = Utilities.FromJson<AttributionLayersReport>(File.ReadAllText(layersPath, Encoding.UTF8));
                    var wCp = ly?.Checkpoints?.FirstOrDefault(c => c.Stage == "WarmupEnd");
                    var s1Cp = ly?.Checkpoints?.FirstOrDefault(c => c.Stage == "Stage1_PostGc");
                    if (wCp != null && s1Cp != null) actualNetDelta = s1Cp.PrivateBytes - wCp.PrivateBytes;
                }

                var context = new VdeStress.Attribution.EtwContext { WarmupSecondsFallback = warmupSec };
                string ctxPath = Path.Combine(etwDir, VdeStress.Attribution.EtwContext.FileName);
                if (File.Exists(ctxPath))
                    context = Utilities.FromJson<VdeStress.Attribution.EtwContext>(File.ReadAllText(ctxPath, Encoding.UTF8)) ?? context;
                string ivPath = Path.Combine(attrDir, "tool-intervals.json");
                var intervals = File.Exists(ivPath) ? Utilities.FromJson<List<ToolExecutionInterval>>(File.ReadAllText(ivPath, Encoding.UTF8)) : null;

                Console.WriteLine($"[ETW 离线修复] 检测到残留 ETL 文件（PID={pid}），正在使用 0x1069 兼容模式重新解析 C++ 调用栈...");
                var rescued = VdeStress.Attribution.NativeEtwSession.AnalyzeEtlFilesInDirectory(
                    env.XperfPath, etwDir, pid, context, actualNetDelta, symbolPath, intervals, out var timeline);
                if (rescued != null)
                {
                    Utilities.WriteJsonAtomic(natPath, rescued);
                    if (timeline != null && timeline.TotalAttributedBytes > 0)
                        Utilities.WriteJsonAtomic(Path.Combine(attrDir, "tool-timeline-attrib.json"), timeline);
                    Console.WriteLine($"[ETW 离线修复完成] 状态={rescued.Status}, 命中来源={rescued.TopSources.Count}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ETW 离线修复跳过] " + ex.Message);
            }
        }

        private static int CmdCompare(Dictionary<string, string> opts)
        {
            if (!opts.TryGetValue("base", out string dirA) || !opts.TryGetValue("target", out string dirB))
            {
                Console.Error.WriteLine("用法: vde-stress compare --base <dirA> --target <dirB>");
                return ExitCodes.PreflightError;
            }
            if (File.Exists(VerifyFiles.Run(dirA)) || File.Exists(VerifyFiles.Run(dirB)))
            {
                Console.Error.WriteLine("compare 只比较压测的内存和耗时。结果比对请用 verify，在新版本上和同一份基准比较。");
                return ExitCodes.PreflightError;
            }
            var (sumA, _, _) = OfflineAnalyzer.AnalyzeRunDirectory(dirA);
            var (sumB, _, _) = OfflineAnalyzer.AnalyzeRunDirectory(dirB);
            Console.WriteLine("=== 跨次压测对比 ===");
            Console.WriteLine($"基线 A: {dirA}");
            Console.WriteLine($"目标 B: {dirB}");
            Console.WriteLine($"HAC 谷底斜率: {sumA.HacSlopeMiBPerHour:+0.00;-0.00} -> {sumB.HacSlopeMiBPerHour:+0.00;-0.00} MiB/h (变化 {sumB.HacSlopeMiBPerHour - sumA.HacSlopeMiBPerHour:+0.00;-0.00})");
            Console.WriteLine($"早末平台增幅: {sumA.EarlyLateDeltaMiB:+0.00;-0.00} -> {sumB.EarlyLateDeltaMiB:+0.00;-0.00} MiB");
            Console.WriteLine($"耗时 P50/P95: {sumA.LatencyP50Ms:F2}/{sumA.LatencyP95Ms:F2} -> {sumB.LatencyP50Ms:F2}/{sumB.LatencyP95Ms:F2} ms");
            Console.WriteLine($"退出码:       {sumA.RecommendedExitCode} -> {sumB.RecommendedExitCode}");
            return 0;
        }

        private static int CmdCalibrate(Dictionary<string, string> opts)
        {
            if (!opts.TryGetValue("runs", out string root) || !Directory.Exists(root))
            {
                Console.Error.WriteLine("请用 --runs 指定存放多次标准压测结果的目录。");
                return ExitCodes.PreflightError;
            }
            bool any = false;
            foreach (var (project, runs, skipped) in NoiseCalibration.Collect(root))
            {
                string note = skipped > 0 ? $"（另有 {skipped} 次太短或没有内存数据，未计入）" : "";
                if (runs.Count < NoiseCalibration.MinRuns)
                {
                    Console.WriteLine($"{project}：可用的标准压测只有 {runs.Count} 次{note}，至少需要 {NoiseCalibration.MinRuns} 次");
                    continue;
                }
                any = true;
                Console.WriteLine(NoiseCalibration.From(project, runs).Describe() + (note.Length > 0 ? "\n  " + note : ""));
            }
            if (!any) Console.WriteLine("没有可以标定的数据。用 queue 把同一个没有泄漏的工程连续压测 5 次以上，再运行本命令。");
            return any ? ExitCodes.Pass : ExitCodes.Warn;
        }

        private static int CmdQueue(Dictionary<string, string> opts)
        {
            if (!opts.TryGetValue("plan", out string plan) || !File.Exists(plan))
            {
                Console.Error.WriteLine("用 --plan 指定计划文件。" + (string.IsNullOrEmpty(plan) ? "" : "找不到：" + plan));
                return ExitCodes.PreflightError;
            }
            if (opts.TryGetValue("stop", out string how))
            {
                if (!QueueState.Load(plan).Active) { Console.WriteLine("这份计划没有在运行。"); return 0; }
                string cmd = how == "true" || how == "now" ? QueueFiles.Stop : how;
                if (cmd != QueueFiles.Stop && cmd != QueueFiles.StopAfterCurrent && cmd != QueueFiles.Skip)
                {
                    Console.Error.WriteLine("--stop 只能是 now、after-current 或 skip。");
                    return ExitCodes.PreflightError;
                }
                QueueFiles.Request(plan, cmd);
                Console.WriteLine(cmd == QueueFiles.Skip ? "已请求跳过当前任务。" : cmd == QueueFiles.Stop ? "已请求停止，当前任务会保存已有数据。" : "当前任务跑完后停止。");
                return 0;
            }
            DateTime? startUtc = null;
            if (opts.TryGetValue("start-at", out string at))
            {
                if (!QueueFiles.TryParseStart(at, DateTime.Now, out var local))
                {
                    Console.Error.WriteLine("--start-at 的写法是 22:30 或 \"2026-01-31 22:30\"。");
                    return ExitCodes.PreflightError;
                }
                startUtc = local.ToUniversalTime();
            }

            string exe = Process.GetCurrentProcess().MainModule.FileName;
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            // "MainModule" is the runtime itself on Mono.
            if (!Path.GetFileName(exe).Equals("vde-stress.exe", StringComparison.OrdinalIgnoreCase)) exe = Path.Combine(dir, "vde-stress.exe");
            var runner = new QueueRunner(plan,
                (args, log) =>
                {
                    using (var p = Process.Start(new ProcessStartInfo(exe, $"{args} --log-file {RunProcess.Quote(log)}") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir }))
                        return (p.Id, p.StartTime.ToUniversalTime());
                },
                RunProcess.IsAlive,
                runDir => CmdStop(new Dictionary<string, string> { ["run-dir"] = runDir }),
                pid => Win32Native.KillProcessTree(pid),
                Console.WriteLine);
            Console.CancelKeyPress += (s, e) => { e.Cancel = true; runner.Interrupt(); };

            // Also between tasks and while waiting for the start time.
            Win32Native.SetThreadExecutionState(Win32Native.EXECUTION_STATE.ES_CONTINUOUS | Win32Native.EXECUTION_STATE.ES_SYSTEM_REQUIRED);
            try { return runner.Run(startUtc, opts.ContainsKey("restart")); }
            catch (Newtonsoft.Json.JsonException ex)
            {
                Console.Error.WriteLine("计划文件格式不对：" + ex.Message);
                return ExitCodes.PreflightError;
            }
            finally { Win32Native.SetThreadExecutionState(Win32Native.EXECUTION_STATE.ES_CONTINUOUS); }
        }

        private static int CmdVerify(Dictionary<string, string> opts)
        {
            var cfg = LoadOrBuildConfig(opts, "verify");
            string what = opts.TryGetValue("suite", out var s) ? s : cfg.TargetKind == "mock" ? VerifyCase.MockProject : cfg.ProjectPath;
            if (string.IsNullOrWhiteSpace(what) || what == "true")
            {
                Console.Error.WriteLine("[PREFLIGHT_ERROR] 用 --suite 指定用例集（*.suite.json），或用 --project 指定一个 .tolb 工程。");
                return ExitCodes.PreflightError;
            }
            return VerifyRunner.Execute(what, cfg);
        }

        private static int CmdApprove(Dictionary<string, string> opts)
        {
            if (!opts.TryGetValue("run-dir", out string runDir))
            {
                Console.Error.WriteLine("用 --run-dir 指定一次结果比对的文件夹。");
                return ExitCodes.PreflightError;
            }
            return VerifyRunner.Approve(runDir, opts.TryGetValue("case", out var c) ? c : "", opts.TryGetValue("by", out var by) ? by : Environment.UserName);
        }

        private static int CmdDisplayAb(Dictionary<string, string> opts)
        {
            var cfg = LoadOrBuildConfig(opts, "display-ab");
            if (!opts.ContainsKey("duration") && !opts.ContainsKey("max-iter") && !opts.ContainsKey("config"))
            {
                cfg.DurationSeconds = 300;
                cfg.WarmupSeconds = 30;
                cfg.TroughWindowSeconds = 30;
            }
            var (rc, _, _) = DisplayAbRunner.Execute(cfg, quiet: false);
            return rc;
        }

        private static int CmdApproveDisplay(Dictionary<string, string> opts)
        {
            if (!opts.TryGetValue("run-dir", out string runDir))
            {
                Console.Error.WriteLine("用 --run-dir 指定一次显示对照（display-ab）或带渲染压测的文件夹。");
                return ExitCodes.PreflightError;
            }
            return DisplayAbRunner.ApproveBaseline(runDir);
        }

        private static int CmdUiTest(Dictionary<string, string> opts)
        {
            var cfg = LoadOrBuildConfig(opts, "ui-test");
            if (!opts.ContainsKey("duration") && !opts.ContainsKey("config"))
            {
                cfg.DurationSeconds = 60;
                cfg.WarmupSeconds = 10;
                cfg.TroughWindowSeconds = 10;
            }
            var (rc, _, _) = UiTestRunner.Execute(cfg, quiet: false);
            return rc;
        }

        private static int CmdEditorSweep(Dictionary<string, string> opts)
        {
            var spec = new EditorSweepSpec();
            if (opts.TryGetValue("scope", out var sc)) spec.Scope = sc;
            if (opts.TryGetValue("target", out var tgt)) spec.TargetKind = tgt;
            if (opts.TryGetValue("vde-root", out var vr)) spec.VdeRoot = vr;
            if (opts.TryGetValue("project", out var prj)) spec.ProjectPath = prj;
            if (opts.TryGetValue("dir", out var dir)) { spec.ProjectPath = dir; if (!opts.ContainsKey("scope")) spec.Scope = "folder"; }
            if (opts.TryGetValue("filter", out var flt)) spec.Filter = flt;
            if (opts.TryGetValue("limit", out var lim) && int.TryParse(lim, out int limv) && limv > 0) spec.Limit = limv;
            if (opts.TryGetValue("runs-per-tool", out var rpt) && int.TryParse(rpt, out int rptv) && rptv > 0) spec.RunsPerWindow = rptv;
            if (opts.TryGetValue("repeat", out var rep) && int.TryParse(rep, out int repv) && repv > 0) spec.Repeat = repv;
            if (opts.TryGetValue("idle-delay-ms", out var idl) && int.TryParse(idl, out int idlv) && idlv >= 0) spec.IdleDelayMs = idlv;
            if (opts.TryGetValue("tab-delay-ms", out var tdl) && int.TryParse(tdl, out int tdlv) && tdlv >= 0) spec.TabDelayMs = tdlv;
            if (opts.TryGetValue("record-delay-ms", out var rdl) && int.TryParse(rdl, out int rdlv) && rdlv >= 0) spec.RecordDelayMs = rdlv;
            if (opts.ContainsKey("no-children")) spec.TraverseChildren = false;
            if (opts.ContainsKey("gc-between")) spec.ForceGcBetweenItems = true;
            if (opts.TryGetValue("item-timeout", out var itm) && int.TryParse(itm, out int itmv) && itmv > 0) spec.ItemTimeoutSeconds = itmv;
            if (opts.TryGetValue("total-timeout", out var ttm) && int.TryParse(ttm, out int ttmv) && ttmv > 0) spec.TotalTimeoutSeconds = ttmv;
            if (opts.TryGetValue("sample-ms", out var sms) && int.TryParse(sms, out int smsv) && smsv >= 200) spec.SampleIntervalMs = smsv;
            if (opts.TryGetValue("max-gdi-delta", out var mgd) && int.TryParse(mgd, out int mgdv)) spec.MaxAllowedGdiDelta = mgdv;
            if (opts.TryGetValue("max-user-delta", out var mud) && int.TryParse(mud, out int mudv)) spec.MaxAllowedUserDelta = mudv;
            if (opts.TryGetValue("max-window-delta", out var mwd) && int.TryParse(mwd, out int mwdv)) spec.MaxAllowedWindowObjectsDelta = mwdv;

            string outDir = opts.TryGetValue("out", out var o) ? o : Path.Combine(Directory.GetCurrentDirectory(), "runs");
            string label = opts.TryGetValue("label", out var lbl) ? lbl : "";
            var (rc, _, _) = EditorSweepRunner.Execute(spec, outDir, label, quiet: false);
            return rc;
        }

        private static int CmdVerifyMock(Dictionary<string, string> opts)
        {
            string outDir = opts.TryGetValue("out", out string o) ? o : Path.Combine(Directory.GetCurrentDirectory(), "mock-verification-runs");
            return MockVerificationSuite.RunAll(outDir, opts.TryGetValue("case", out string only) ? only : "");
        }

        private static void PrintUsage()
        {
            Console.WriteLine(@"VDE 算法工程连续压测与内存增长归因工具 v1.2
用法:
  vde-stress preflight   --project <tolb> [--vde-root <dir>] [--target vde|mock] [--allow-side-effects]
  vde-stress run         --project <tolb> [--duration 18000] [--warmup 1200] [--with-render] [--out <dir>] [--config <json>]
                         [--allowed-growth <MiB/时，默认 1>] [--fail-on-warn] [--log-file <path>]
  vde-stress display-ab  --project <tolb> [--duration 300] [--warmup 30] [--baseline-image <png>] [--out <dir>]
                         M7 显示对照：同工程对比关闭显示与开启 InsRecordDisplayControl 渲染的内存/GDI/USER/耗时/画面差异
  vde-stress approve-display --run-dir <dir>   把渲染快照确认为 M7-F 图形叠加基准图
  vde-stress ui-test     --scenario smoke|live-run|editor-cycle|interrupt|attach|custom [--project <tolb>] [--cycles 20]
                         [--duration 300] [--pid <pid> | --attach-name InsWorks.VDE] [--scenario-file <json>] [--target vde|mock]
                         M8 桌面 UI 测试（FlaUI.UIA3 + WM_NULL 响应探针 + ClrMD 编辑窗泄漏检查）
  vde-stress editor-sweep --scope project|all-tools|examples|folder [--project <tolb> | --dir <dir>] [--repeat 1]
                         [--runs-per-tool 3] [--filter <sub_str>] [--limit <N>] [--no-children] [--target vde|mock]
                         进程内编辑器深度巡检（直调 InsToolEditorAssistant 切遍参数页与 Record 视图 + GDI/ClrMD 窗口泄漏检测）
  vde-stress diagnose    --project <tolb> [--duration 2400] [--warmup 300] [--from-run <dir>] [--symbol-path <pdb>]
  vde-stress bisect      --project <tolb> [--strategy auto|timeline|bisect] [--step-seconds 300] [--from-run <dir>]
  vde-stress reload-cycle --project <tolb> [--duration 1800] [--cycles <次数>] [--runs-per-cycle 3]
                         [--allowed-residue <MiB/次，默认 0.5>]   反复加载和关闭工程，看每次留下多少内存
  vde-stress verify      --suite <*.suite.json> | --project <tolb>   把结果和真值、已确认的基准比较
  vde-stress approve     --run-dir <dir> [--case <名称>] [--by <姓名>]   核对报告后，把这次的输出确认为基准
  vde-stress queue       --plan <json> [--start-at 22:30] [--restart]   按计划逐个测试多个工程，已完成的不重复
  vde-stress queue       --plan <json> --stop now|after-current|skip
  vde-stress status      --run-dir <dir>
  vde-stress stop        --run-dir <dir> [--force]
  vde-stress analyze     --run-dir <dir> [--tolerance <float>] [--slow-ms <ms>] [--warmup-s <s>] [--window-s <s>]
  vde-stress compare     --base <dirA> --target <dirB>
  vde-stress calibrate   --runs <dir>   同一个好工程压测多次后，看本机波动有多大、允许值该设多少
  vde-stress verify-mock [--out <dir>] [--case <序号>]

退出码: 0=PASS（时间太短时可能未评价泄漏，见报告；加 --fail-on-warn 则返回 2）, 1=WARN（含证据不足）, 2=FAIL, 3=PREFLIGHT_ERROR, 4=USER_ABORTED, 5=WATCHDOG_KILLED, 10=DIAG_COMPLETED, 11=DIAG_PARTIAL");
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
