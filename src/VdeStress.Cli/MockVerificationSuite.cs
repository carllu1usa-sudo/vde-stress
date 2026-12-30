using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VdeStress.Analyzer;
using VdeStress.Common;

namespace VdeStress.Cli
{
    /// <summary>
    /// Implements Section 8.1 Mock SUT Deterministic Verification Suite from v1.2 SRS.
    /// Proves end-to-end detection AND attribution accuracy on controlled injected faults.
    /// </summary>
    public static class MockVerificationSuite
    {
        private class CaseResult
        {
            public string Name { get; set; }
            public bool Passed { get; set; }
            public string Detail { get; set; }
            public string ReportPath { get; set; }
        }

        /// <param name="only">Number of a single case; empty for all.</param>
        public static int RunAll(string outRoot, string only = "")
        {
            Directory.CreateDirectory(outRoot);
            var results = new List<CaseResult>();
            bool Wanted(string number) => string.IsNullOrEmpty(only) || only == number;
            Console.WriteLine("======================================================================");
            Console.WriteLine("  VDE 压测与内存增长归因工具 — Mock SUT 确定性验收套件（SRS 8.1）");
            Console.WriteLine("======================================================================");

            // Case 1: Clean Steady Run (no leak, verifies 48 MiB ToolBlock native working set freed on Dispose)
            if (Wanted("1")) results.Add(RunCase("1. 干净稳态基线 + ToolBlock原生释放校验", () =>
            {
                var cfg = BaseMockConfig(outRoot, "case1_clean", "formal", maxIter: 40, warmupIter: 8);
                cfg.Mock.RejectEveryN = 10; // Ensure normal business Reject is NOT counted as failure!
                var (rc, dir, sum) = RunOrchestrator.ExecuteRun(cfg, quiet: true);
                double tbFreed = sum.AttributionLayers?.Breakdown?.Bucket4_ToolBlockBoundNativeMiB ?? 0;
                bool ok = rc == ExitCodes.Pass
                    && sum.TotalRuns == 40
                    && sum.RejectRuns == 4
                    && sum.ExceptionRuns == 0
                    && tbFreed >= 35.0; // 48 MiB working set released on Dispose!
                return (ok, $"ExitCode={rc}, Runs={sum.TotalRuns}(Reject={sum.RejectRuns}), ToolBlock释放回落={tbFreed:F1} MiB, 斜率={sum.HacSlopeMiBPerHour:F2} MiB/h", Path.Combine(dir, "analysis", "report.html"));
            }));

            // Case 2: Managed Leak Injection -> Mode B ClrMD Top 1 + GC Root Chain
            if (Wanted("2")) results.Add(RunCase("2. 托管泄漏注入 -> ClrMD Top类型与GC Root定位", () =>
            {
                var cfg = BaseMockConfig(outRoot, "case2_managed_leak", "diagnose", maxIter: 45, warmupIter: 10);
                cfg.Mock.ManagedLeakBytesPerRun = 196 * 1024; // ~196 KB/run -> ~6.8 MiB post-warmup
                cfg.Mock.ManagedLeakToolIndex = 5;
                cfg.UseEtwNativeTracking = false;
                var (rc, dir, sum) = RunOrchestrator.ExecuteRun(cfg, quiet: true);
                double mgdGrowth = sum.AttributionLayers?.Breakdown?.Bucket2_ManagedLiveGrowthMiB ?? 0;
                var topType = sum.ManagedHeapDiff?.TopGrowingTypes?.FirstOrDefault();
                bool hitType = topType != null && topType.TypeName.Contains("Byte[]") && topType.BytesDelta > 3 * 1024 * 1024;
                bool hitRoot = topType != null && !string.IsNullOrEmpty(topType.SampleGcRootPath) &&
                    (topType.SampleGcRootPath.Contains("MockLeakHolder") || topType.SampleGcRootPath.Contains("List") || topType.SampleGcRootPath.Contains("Static"));
                bool ok = (rc == ExitCodes.DiagCompleted || rc == ExitCodes.DiagPartial) && mgdGrowth >= 4.0 && hitType && hitRoot;
                return (ok, $"托管存活净增={mgdGrowth:F2} MiB, ClrMD Top1={topType?.TypeName}(+{topType?.BytesDelta / (1024.0 * 1024.0):F2} MiB), GCRoot=[{topType?.SampleGcRootPath}]", Path.Combine(dir, "analysis", "report.html"));
            }));

            // Case 3: Native Windows Heap Leak Injection -> Bucket 5 + WindowsHeap/Native Region + Non-Green Exit
            if (Wanted("3")) results.Add(RunCase("3. 原生 Windows Heap 泄漏 -> 六维拆账 + 堆区域定位", () =>
            {
                var cfg = BaseMockConfig(outRoot, "case3_native_heap", "formal", maxIter: 55, warmupIter: 10);
                cfg.Mock.BaseWorkMs = 80; // ~4.4s steady run -> >=6 rolling trough windows
                cfg.Mock.NativeHeapLeakBytesPerRun = 256 * 1024; // 45 * 256 KB = 11.25 MiB on Process Heap
                cfg.Mock.NativeHeapLeakBlocksPerRun = 8;
                cfg.Mock.NativeHeapLeakToolIndex = 5;
                var (rc, dir, sum) = RunOrchestrator.ExecuteRun(cfg, quiet: true);
                var b = sum.AttributionLayers?.Breakdown;
                bool heapIncreased = sum.VmRegionDiffs.Any(v => (v.Category == "WindowsHeap" || v.Category == "VirtualAllocPrivate") && v.DeltaBytes > 4 * 1024 * 1024);
                bool ok = (rc == ExitCodes.Warn || rc == ExitCodes.Fail)
                    && b != null && b.Bucket2_ManagedLiveGrowthMiB < 1.5
                    && b.Bucket5_ProcessPersistentNativeMiB >= 6.0
                    && b.PrimarySuspectCategory.Contains("原生")
                    && heapIncreased;
                return (ok, $"ExitCode={rc}, HAC斜率={sum.HacSlopeMiBPerHour:F0} MiB/h, 托管净增={b?.Bucket2_ManagedLiveGrowthMiB:F2} MiB, 进程永久原生残留={b?.Bucket5_ProcessPersistentNativeMiB:F2} MiB, 主疑似=[{b?.PrimarySuspectCategory}]", Path.Combine(dir, "analysis", "report.html"));
            }));

            // Case 4: Native VirtualAlloc Large-Block Leak Injection -> Bucket 5 + VirtualAllocPrivate Region
            if (Wanted("4")) results.Add(RunCase("4. 原生 VirtualAlloc 大块泄漏 -> 区域块大小分类定位", () =>
            {
                var cfg = BaseMockConfig(outRoot, "case4_virtualalloc", "formal", maxIter: 50, warmupIter: 10);
                cfg.Mock.BaseWorkMs = 80; // ~4s steady run -> >=6 rolling trough windows
                cfg.Mock.NativeVirtualAllocBytesPerRun = 512 * 1024; // 40 * 512 KB = 20 MiB VirtualAlloc
                cfg.Mock.NativeVirtualAllocToolIndex = 13;
                var (rc, dir, sum) = RunOrchestrator.ExecuteRun(cfg, quiet: true);
                var b = sum.AttributionLayers?.Breakdown;
                var vaRow = sum.VmRegionDiffs.FirstOrDefault(v => v.Category == "VirtualAllocPrivate" && v.DeltaBytes > 10 * 1024 * 1024);
                bool ok = (rc == ExitCodes.Warn || rc == ExitCodes.Fail)
                    && b != null && b.Bucket5_ProcessPersistentNativeMiB >= 12.0
                    && vaRow != null;
                return (ok, $"ExitCode={rc}, HAC斜率={sum.HacSlopeMiBPerHour:F0} MiB/h, 进程原生残留={b?.Bucket5_ProcessPersistentNativeMiB:F2} MiB, VM区域命中={vaRow?.Category}[{vaRow?.SubDetail}](+{vaRow?.DeltaBytes / (1024.0 * 1024.0):F1} MiB, +{vaRow?.DeltaRegionCount}块)", Path.Combine(dir, "analysis", "report.html"));
            }));

            // Case 5: Handle Leak + Sustained Slow-State + Scalar Drift + Offline Tolerance Re-analysis
            if (Wanted("5")) results.Add(RunCase("5. 句柄泄漏 + 持续慢态 + 标量漂移与离线容差重算", () =>
            {
                var cfg = BaseMockConfig(outRoot, "case5_handle_slow_drift", "formal", maxIter: 60, warmupIter: 8);
                cfg.Mock.BaseWorkMs = 15;
                cfg.Mock.HandleLeakPerRun = 4; // 208 Event handles leaked!
                cfg.Mock.SlowStartIteration = 25;
                cfg.Mock.SlowEndIteration = 42;
                cfg.Mock.SlowExtraMs = 60; // sustained 4x slow-state
                cfg.Mock.DriftAtIteration = 50;
                cfg.Mock.DriftDelta = 0.02; // small numeric drift
                cfg.ScalarTolerance = 0.0;

                var (rc, dir, sumStrict) = RunOrchestrator.ExecuteRun(cfg, quiet: true);
                var evHandle = sumStrict.HandleTypeDiffs.FirstOrDefault(h => h.TypeName.Equals("Event", StringComparison.OrdinalIgnoreCase));
                bool handleOk = evHandle != null && evHandle.DeltaCount >= 120;
                bool slowOk = sumStrict.SlowIntervals.Count >= 1;
                bool strictDriftOk = sumStrict.TotalScalarToleranceViolations >= 10;

                // Now re-analyze OFFLINE with tolerance=0.05 without re-running!
                var (sumRelaxed, _, _) = OfflineAnalyzer.AnalyzeRunDirectory(dir, overrideTolerance: 0.05);
                bool offlineReevalOk = sumRelaxed.TotalScalarChanges >= 10 && sumRelaxed.TotalScalarToleranceViolations == 0;

                bool ok = rc == ExitCodes.Fail && handleOk && slowOk && strictDriftOk && offlineReevalOk;
                return (ok, $"Event句柄=+{evHandle?.DeltaCount}, 慢态区间={sumStrict.SlowIntervals.Count}次, 严格超差={sumStrict.TotalScalarToleranceViolations} → 离线容差0.05重算超差={sumRelaxed.TotalScalarToleranceViolations}", Path.Combine(dir, "analysis", "report.html"));
            }));

            // Case 6: Watchdog Hang Kill (+ MiniDump) & Native Access Violation (0xC0000005)
            if (Wanted("6")) results.Add(RunCase("6. 看门狗强杀卡死(MiniDump) + 原生 0xC0000005 崩溃留证", () =>
            {
                // 6a: Hang -> Watchdog triggers, writes MiniDump, returns ExitCode 5
                var hangCfg = BaseMockConfig(outRoot, "case6a_hang", "formal", maxIter: 100, warmupIter: 2);
                hangCfg.Mock.HangAtIteration = 5;
                hangCfg.SingleRunTimeoutSeconds = 3;
                hangCfg.StallTimeoutSeconds = 3;
                hangCfg.SampleIntervalMs = 500;
                var (rcHang, dirHang, sumHang) = RunOrchestrator.ExecuteRun(hangCfg, quiet: true);
                string dumpsDir = Path.Combine(dirHang, "attribution", "dumps");
                bool dumpCreated = Directory.Exists(dumpsDir) && Directory.GetFiles(dumpsDir, "*.dmp").Any(f => new FileInfo(f).Length > 1024);

                // 6b: Native Access Violation -> decoded 0xC0000005, returns ExitCode 2
                var crashCfg = BaseMockConfig(outRoot, "case6b_native_crash", "formal", maxIter: 100, warmupIter: 2);
                crashCfg.Mock.CrashAtIteration = 5;
                var (rcCrash, dirCrash, sumCrash) = RunOrchestrator.ExecuteRun(crashCfg, quiet: true);
                var rawCrash = OfflineAnalyzer.LoadRunDirectory(dirCrash);
                bool crashDecoded = rawCrash.Session.HostExitCodeDecoded.Contains("0xC0000005");

                bool ok = rcHang == ExitCodes.WatchdogKilled && dumpCreated && rcCrash == ExitCodes.Fail && crashDecoded;
                return (ok, $"卡死退出码={rcHang}, MiniDump={dumpCreated}; 崩溃退出码={rcCrash}, 解码=[{rawCrash.Session.HostExitCodeDecoded}]", Path.Combine(dirHang, "analysis", "report.html"));
            }));

            // Case 7: Mode C Multi-Leak Dependency-Aware Tool Localization (Path C1 + Path C2!)
            if (Wanted("7")) results.Add(RunCase("7. 模式C(P0) 多泄漏源工具定位：路径C1时间线 + 路径C2依赖感知二分", () =>
            {
                // 7a: Path C1 (Per-tool timeline correlation with callbacks enabled)
                var c1Cfg = BaseMockConfig(outRoot, "case7a_modeC_timeline", "bisect", maxIter: 30, warmupIter: 5);
                c1Cfg.Mock.NativeHeapLeakBytesPerRun = 196 * 1024;
                c1Cfg.Mock.NativeHeapLeakToolIndex = 5; // BlobMeasure_05
                c1Cfg.Mock.NativeVirtualAllocBytesPerRun = 256 * 1024;
                c1Cfg.Mock.NativeVirtualAllocToolIndex = 13; // DeepSegment_13 (depends on ImageAcquire_01!)
                c1Cfg.Mock.EnableToolCallbacks = true;
                c1Cfg.BisectStrategy = "timeline";
                c1Cfg.BisectStepIterations = 30;
                c1Cfg.BisectWarmupIterations = 5;
                c1Cfg.BisectLeakRateThresholdBytesPerRun = 64 * 1024;
                var (rc1, dir1, rep1) = BisectEngine.ExecuteBisect(c1Cfg, quiet: true);
                bool c1Hit = rep1 != null
                    && rep1.SuspectedTools.Count <= 3
                    && rep1.SuspectedTools.Any(t => t.Contains("BlobMeasure_05"))
                    && rep1.SuspectedTools.Any(t => t.Contains("DeepSegment_13"));

                // 7b: Path C2 (Disable callbacks, force dependency-aware bisection!)
                var c2Cfg = BaseMockConfig(outRoot, "case7b_modeC_bisect", "bisect", maxIter: 25, warmupIter: 5);
                c2Cfg.Mock.BaseWorkMs = 5;
                c2Cfg.Mock.NativeHeapLeakBytesPerRun = 196 * 1024;
                c2Cfg.Mock.NativeHeapLeakToolIndex = 5;
                c2Cfg.Mock.NativeVirtualAllocBytesPerRun = 256 * 1024;
                c2Cfg.Mock.NativeVirtualAllocToolIndex = 13;
                c2Cfg.Mock.EnableToolCallbacks = false; // forces Path C2!
                c2Cfg.BisectStrategy = "bisect";
                c2Cfg.BisectStepIterations = 25;
                c2Cfg.BisectWarmupIterations = 5;
                c2Cfg.BisectLeakRateThresholdBytesPerRun = 64 * 1024;
                var (rc2, dir2, rep2) = BisectEngine.ExecuteBisect(c2Cfg, quiet: true);
                bool c2Hit = rep2 != null
                    && rep2.SuspectedTools.Any(t => t.Contains("BlobMeasure_05"))
                    && rep2.SuspectedTools.Any(t => t.Contains("DeepSegment_13"))
                    && rep2.CounterProofVerified;

                bool ok = c1Hit && c2Hit;
                return (ok, $"C1命中=[{string.Join(",", rep1?.SuspectedTools ?? new List<string>())}]; C2({rep2?.Steps.Count}步)命中=[{string.Join(",", rep2?.SuspectedTools ?? new List<string>())}], 反证={rep2?.CounterProofVerified}", Path.Combine(dir2, "analysis", "report.html"));
            }));

            // Case 8: comparison with approved baselines and known truths, including the error a comparison with the first run cannot see
            if (Wanted("8")) results.Add(RunCase("8. 基准与真值比对 -> 首轮就错、结果漂移、崩溃隔离", () =>
            {
                string dir = Path.Combine(outRoot, "case8_verify");
                Directory.CreateDirectory(dir);
                void Image(double shift) => File.WriteAllText(Path.Combine(dir, "part-1.txt"), shift.ToString(System.Globalization.CultureInfo.InvariantCulture));
                string Suite(string name, MockScenarioOptions mock, double truth)
                {
                    const string score = "MockRoot/Vision2D/BlobMeasure_05.Score", image = "MockRoot/Preprocess/ImageAcquire_01.FileName";
                    var s = new VerifySuite { Name = name, Mock = mock };
                    s.Cases.Add(new VerifyCase { Name = "First", Project = "mock", Images = { [image] = "part-*.txt" }, Expect = { new VerifyExpectation { Output = score, Truth = truth, Tolerance = 0.01 } } });
                    s.Cases.Add(new VerifyCase { Name = "Second", Project = "mock" });
                    string path = Path.Combine(dir, name + VerifySuite.Extension);
                    Utilities.WriteJsonAtomic(path, s);
                    return path;
                }
                (int Rc, string Dir, List<VerifyCaseVerdict> Cases) Run(string suite)
                {
                    var before = new HashSet<string>(Directory.GetDirectories(dir));
                    int rc = VerifyRunner.Execute(suite, new StressConfig { OutputRoot = dir, AllowSideEffects = true, SingleRunTimeoutSeconds = 30 });
                    string run = Directory.GetDirectories(dir).Single(d => !before.Contains(d) && d.Contains("_verify_"));
                    return (rc, run, Utilities.FromJson<List<VerifyCaseVerdict>>(File.ReadAllText(VerifyFiles.Verdicts(run))));
                }
                var fast = new MockScenarioOptions { BaseWorkMs = 1 };

                Image(0.5); // the tool then reports 106.25 + 0.5
                string good = Suite("good", fast, 106.75);
                var first = Run(good);                       // truth reached, nothing approved for "Second"
                int approved = VerifyRunner.Approve(first.Dir, "", "verify-mock");
                var again = Run(good);                       // the same: all correct
                Image(0.7);
                var changedImage = Run(good);                // truth missed, baseline does not apply to this image
                Image(0.5);
                var wrong = Run(Suite("wrong", fast, 107.5)); // wrong from the first run on
                var drift = Run(Suite("drift", new MockScenarioOptions { BaseWorkMs = 1, DriftAtIteration = 5, DriftDelta = 0.5 }, 106.75)); // runs 1-3 are "First"
                var crash = Run(Suite("crash", new MockScenarioOptions { BaseWorkMs = 1, CrashAtIteration = 2 }, 106.75));

                bool ok = first.Rc == ExitCodes.Warn && first.Cases[0].Status == VerdictStatus.Green && first.Cases[1].Status == VerdictStatus.NotEvaluated
                    && approved == ExitCodes.Pass && again.Rc == ExitCodes.Pass && again.Cases.All(c => c.Compared > 0)
                    && changedImage.Rc == ExitCodes.Fail && changedImage.Cases[0].Status == VerdictStatus.Red && changedImage.Cases[1].Status == VerdictStatus.Green
                    && wrong.Cases[0].Status == VerdictStatus.Red
                    && drift.Cases[0].Status == VerdictStatus.Green && drift.Cases[1].Unstable.Count == 1
                    && crash.Cases.All(c => c.Status == VerdictStatus.Red && c.Reason.Contains("崩溃"));
                return (ok, $"首次={first.Rc}, 确认后={again.Rc}, 换图={changedImage.Rc}, 首轮就错={wrong.Cases[0].Status}, 漂移输出={drift.Cases[1].Unstable.Count}, 崩溃={crash.Cases.Count(c => c.Status == VerdictStatus.Red)}/2", Path.Combine(changedImage.Dir, "analysis", "report.html"));
            }));

            // Case 9: M7 Display A/B (clean baseline + approve + overlay pixel shift detection + GDI handle leak detection)
            if (Wanted("9")) results.Add(RunCase("9. M7 显示对照 -> 干净基线 + 叠加偏移像素比对 + GDI 泄漏检出", () =>
            {
                string m7Root = Path.Combine(outRoot, "case9_display_ab");
                Directory.CreateDirectory(m7Root);

                // 9a: Clean A/B run -> approve first snapshot as baseline
                var cleanCfg = BaseMockConfig(m7Root, "m7_clean", "display-ab", maxIter: 24, warmupIter: 4);
                cleanCfg.Mock.BaseWorkMs = 50; // ~1.2s steady run -> >=5 external sampler ticks
                cleanCfg.DisplayMaxGdiDelta = 40;
                var (rcClean, dirClean, sumClean) = DisplayAbRunner.Execute(cleanCfg, quiet: true);
                string basePng = Path.Combine(m7Root, "approved_baseline.png");
                string firstSnap = Path.Combine(dirClean, "arms");
                var snapFile = Directory.GetFiles(firstSnap, "snapshot-first.png", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrEmpty(snapFile)) File.Copy(snapFile, basePng, overwrite: true);

                // 9b: Re-run with baseline + injected GDI leak (5 GDI brushes/frame -> ~125 GDI) + 12px overlay shift!
                var faultCfg = BaseMockConfig(m7Root, "m7_fault", "display-ab", maxIter: 24, warmupIter: 4);
                faultCfg.Mock.BaseWorkMs = 50;
                faultCfg.Mock.MockGdiLeakPerRender = 5;
                faultCfg.Mock.MockOverlayShiftPx = 12;
                faultCfg.DisplayBaselineImagePath = basePng;
                faultCfg.DisplayMaxGdiDelta = 30;
                faultCfg.DisplayMaxMismatchPct = 0.5;
                var (rcFault, dirFault, sumFault) = DisplayAbRunner.Execute(faultCfg, quiet: true);

                bool cleanOk = rcClean == ExitCodes.Pass && sumClean != null && sumClean.BlankScreenFrames == 0 && !string.IsNullOrEmpty(snapFile);
                bool gdiCaught = sumFault != null && sumFault.ExtraGdiDelta >= 40
                    && sumFault.Verdicts.Any(v => v.Dimension == "显示资源泄漏" && v.Status == VerdictStatus.Red);
                bool diffCaught = sumFault != null && sumFault.Verdicts.Any(v => v.Dimension == "叠加图形比对" && v.Status == VerdictStatus.Red);
                bool ok = cleanOk && rcFault == ExitCodes.Fail && gdiCaught && diffCaught;
                return (ok, $"干净={rcClean}(FPS={sumClean?.EffectiveFps:F1}); 故障={rcFault}(GDI净差={sumFault?.ExtraGdiDelta:+0;-0;0}, 像素超差检出={diffCaught})", Path.Combine(dirFault, "analysis", "report.html"));
            }));

            // Case 10: M8 Desktop UI Automation (FlaUI.UIA3 Smoke + Editor Cycle Leak + WM_NULL UI Hang Detection)
            if (Wanted("10")) results.Add(RunCase("10. M8 桌面 UI (FlaUI.UIA3) -> 主流程 + 编辑窗泄漏(ClrMD/GDI) + UI假死探针", () =>
            {
                string m8Root = Path.Combine(outRoot, "case10_ui_test");
                Directory.CreateDirectory(m8Root);

                // 10a: Clean smoke workflow
                var smokeCfg = new StressConfig
                {
                    TargetKind = "mock",
                    Mode = "ui-test",
                    UiScenario = "smoke",
                    RunLabel = "m8_smoke",
                    OutputRoot = m8Root,
                    SampleIntervalMs = 250
                };
                var (rcSmoke, dirSmoke, sumSmoke) = UiTestRunner.Execute(smokeCfg, quiet: true);

                // 10b: Editor-cycle with intentional window + GDI leak
                var leakCfg = new StressConfig
                {
                    TargetKind = "mock",
                    Mode = "ui-test",
                    UiScenario = "editor-cycle",
                    UiCycles = 6,
                    RunLabel = "m8_editor_leak",
                    OutputRoot = m8Root,
                    SampleIntervalMs = 250,
                    UiAllowedMiBPerCycle = 0.5,
                    UiAllowedGdiPerCycle = 1.0,
                    Mock = new MockScenarioOptions { MockUiLeakWindow = true, MockUiLeakGdiPerCycle = 6 }
                };
                var (rcLeak, dirLeak, sumLeak) = UiTestRunner.Execute(leakCfg, quiet: true);

                // 10c: Live-run with intentional 2400 ms UI thread hang -> WM_NULL probe catches Hang!
                var hangCfg = new StressConfig
                {
                    TargetKind = "mock",
                    Mode = "ui-test",
                    UiScenario = "live-run",
                    DurationSeconds = 5,
                    RunLabel = "m8_hang",
                    OutputRoot = m8Root,
                    SampleIntervalMs = 250,
                    UiMaxP95PingMs = 200,
                    UiMaxSinglePingMs = 1500,
                    Mock = new MockScenarioOptions { MockUiHangMs = 2200 }
                };
                var (rcHang, dirHang, sumHang) = UiTestRunner.Execute(hangCfg, quiet: true);

                bool smokeOk = rcSmoke == ExitCodes.Pass && sumSmoke != null && sumSmoke.RequiredStepsFailed == 0 && sumSmoke.HangCount == 0;
                bool leakCaught = rcLeak == ExitCodes.Fail && sumLeak != null
                    && sumLeak.Verdicts.Any(v => v.Dimension == "编辑窗泄漏" && v.Status == VerdictStatus.Red)
                    && (sumLeak.SurvivingWindowObjectsDelta >= 3 || sumLeak.GdiDelta >= 18);
                bool hangCaught = rcHang == ExitCodes.Fail && sumHang != null
                    && sumHang.Verdicts.Any(v => v.Dimension == "UI 线程响应" && v.Status == VerdictStatus.Red)
                    && (sumHang.HangCount >= 1 || sumHang.PingMaxMs >= 1500);
                bool ok = smokeOk && leakCaught && hangCaught;
                return (ok, $"冒烟={rcSmoke}(P95={sumSmoke?.PingP95Ms:F1}ms); 编辑窗泄漏={rcLeak}(WinObj+{sumLeak?.SurvivingWindowObjectsDelta}, GDI+{sumLeak?.GdiDelta}); 假死={rcHang}(MaxPing={sumHang?.PingMaxMs:F0}ms, Hangs={sumHang?.HangCount})", Path.Combine(dirLeak, "analysis", "report.html"));
            }));

            // Case 11: In-Process Editor Sweep (project + children clean pass; all-tools fault injection catching tool error + GDI leak + ClrMD surviving Window objects)
            if (Wanted("11")) results.Add(RunCase("11. 进程内编辑器深度巡检 (editor-sweep) -> 切Tab/切Record + 异常/窗口残留(ClrMD)/GDI 检出", () =>
            {
                string swRoot = Path.Combine(outRoot, "case11_editor_sweep");
                Directory.CreateDirectory(swRoot);

                // 11a: Clean project + children sweep
                var cleanSpec = new EditorSweepSpec
                {
                    Name = "sweep_clean",
                    Scope = "project",
                    TargetKind = "mock",
                    RunsPerWindow = 2,
                    Repeat = 1,
                    TraverseChildren = true,
                    IdleDelayMs = 20,
                    TabDelayMs = 20,
                    RecordDelayMs = 20,
                    SampleIntervalMs = 250,
                    MaxAllowedGdiDelta = 40,
                    MaxAllowedWindowObjectsDelta = 3
                };
                var (rcClean, dirClean, sumClean) = EditorSweepRunner.Execute(cleanSpec, swRoot, "sweep_clean", quiet: true);

                // 11b: Fault-injected all-tools sweep (1 tool error + surviving MockToolEditorWindow + 15 GDI handles leaked per tool)
                var faultSpec = new EditorSweepSpec
                {
                    Name = "sweep_fault",
                    Scope = "all-tools",
                    TargetKind = "mock",
                    RunsPerWindow = 1,
                    Repeat = 1,
                    IdleDelayMs = 20,
                    TabDelayMs = 20,
                    RecordDelayMs = 20,
                    SampleIntervalMs = 250,
                    MaxAllowedGdiDelta = 30,
                    MaxAllowedWindowObjectsDelta = 2,
                    MockFailToolName = "InsBlobTool",
                    MockLeakEditorWindow = true,
                    MockLeakGdiPerTool = 15
                };
                var (rcFault, dirFault, sumFault) = EditorSweepRunner.Execute(faultSpec, swRoot, "sweep_fault", quiet: true);

                bool cleanOk = rcClean == ExitCodes.Pass && sumClean != null
                    && sumClean.ItemsTotal == 5 && sumClean.ItemsPassed == 5
                    && sumClean.TotalParamTabsVisited >= 14 && sumClean.TotalRecordsVisited >= 11;
                bool failCaught = sumFault != null && sumFault.ItemsFailed == 1
                    && sumFault.Verdicts.Any(v => v.Dimension == "编辑器巡检通过率" && v.Status == VerdictStatus.Red);
                bool gdiCaught = sumFault != null && sumFault.GdiDelta >= 45
                    && sumFault.Verdicts.Any(v => v.Dimension == "编辑器内存与句柄泄漏" && v.Status == VerdictStatus.Red);
                bool winLeakCaught = sumFault != null && sumFault.SurvivingWindowObjectsDelta >= 4
                    && sumFault.Verdicts.Any(v => v.Dimension == "托管窗口对象残留" && v.Status == VerdictStatus.Red);

                bool ok = cleanOk && rcFault == ExitCodes.Fail && failCaught && gdiCaught && winLeakCaught;
                return (ok, $"干净={rcClean}({sumClean?.ItemsPassed}/{sumClean?.ItemsTotal}, Tabs={sumClean?.TotalParamTabsVisited}, Recs={sumClean?.TotalRecordsVisited}); 故障={rcFault}(Failed={sumFault?.ItemsFailed}, GDI+{sumFault?.GdiDelta}, WinObj+{sumFault?.SurvivingWindowObjectsDelta})", Path.Combine(dirFault, "analysis", "report.html"));
            }));

            Console.WriteLine();
            Console.WriteLine("----------------------------- 验收汇总 -----------------------------");
            int passed = 0;
            foreach (var r in results)
            {
                if (r.Passed) passed++;
                Console.WriteLine($"[{(r.Passed ? "PASS" : "FAIL")}] {r.Name}");
                Console.WriteLine($"       {r.Detail}");
                if (!string.IsNullOrEmpty(r.ReportPath))
                    Console.WriteLine($"       报告: {r.ReportPath}");
            }
            Console.WriteLine($"总计: {passed}/{results.Count} 项通过");
            return passed == results.Count && passed > 0 ? ExitCodes.Pass : ExitCodes.Fail;
        }

        private static CaseResult RunCase(string name, Func<(bool Passed, string Detail, string ReportPath)> fn)
        {
            Console.Write($"运行 {name} ... ");
            try
            {
                var (ok, detail, rep) = fn();
                Console.WriteLine(ok ? "PASS" : "FAIL");
                return new CaseResult { Name = name, Passed = ok, Detail = detail, ReportPath = rep };
            }
            catch (Exception ex)
            {
                Console.WriteLine("ERROR: " + ex.Message);
                return new CaseResult { Name = name, Passed = false, Detail = ex.ToString() };
            }
        }

        private static StressConfig BaseMockConfig(string outRoot, string label, string mode, int maxIter, int warmupIter)
        {
            return new StressConfig
            {
                RunLabel = label,
                Mode = mode,
                TargetKind = "mock",
                OutputRoot = outRoot,
                DurationSeconds = 0, // driven by MaxIterations
                MaxIterations = maxIter,
                WarmupSeconds = 0,
                WarmupIterations = warmupIter,
                SampleIntervalMs = 250,
                TroughWindowSeconds = 2,
                PlateauSeconds = 2,
                SlowWindowRuns = 5,
                SlowMinDurationSeconds = 0.5,
                AllowConcurrent = true,
                AllowSideEffects = true,
                EnablePostRunAttribution = true,
                Mock = new MockScenarioOptions
                {
                    ToolCount = 16,
                    BaseWorkMs = 25,
                    ToolBlockWorkingSetBytes = 48L * 1024 * 1024
                }
            };
        }
    }
}
