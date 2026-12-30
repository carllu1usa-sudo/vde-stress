using System;
using System.Collections.Generic;
using System.Linq;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>
    /// Evaluates M8 Desktop UI automation runs (FlaUI.UIA3 + SendMessageTimeout probe + external sampler + ClrMD):
    /// 1. UI 进程稳定性 (crash, abnormal exit, master .tolb SHA-256 unchanged)
    /// 2. UI 主流程 (FlaUI workflow steps for smoke / custom / interrupt)
    /// 3. UI 线程响应 (M8-P: P95 ≤ 200 ms, Max ≤ 2,000 ms, zero hangs)
    /// 4. 编辑窗泄漏 (M8-R: MiB/cycle, GDI/USER delta, ClrMD surviving Window/Editor objects)
    /// 5. 长时间内存与句柄 (M8-S: external sampler memory trend & handle/GDI/USER stability)
    /// </summary>
    public static class UiTestJudge
    {
        private const double MiB = 1024.0 * 1024.0;

        public static UiTestSummary Evaluate(UiTestRunData run, IReadOnlyList<ResourceSample> resources = null)
        {
            var s = new UiTestSummary { ScenarioKind = run?.Scenario?.Kind ?? "smoke" };
            if (run == null)
            {
                s.OverallStatus = VerdictStatus.Red;
                s.OverallHeadline = "桌面 UI 测试数据缺失";
                s.RecommendedExitCode = ExitCodes.Fail;
                return s;
            }

            var spec = run.Scenario ?? new UiScenarioSpec();

            // --- Steps summary ---
            s.StepsTotal = run.Steps.Count;
            s.StepsPassed = run.Steps.Count(x => x.Passed);
            s.RequiredStepsFailed = run.Steps.Count(x => !x.Passed && !x.Optional);

            // --- UI responsiveness probe summary (M8-P) ---
            var pings = run.Pings.Where(p => p.Alive).ToList();
            s.PingCount = pings.Count;
            if (pings.Count > 0)
            {
                var sortedMs = pings.Select(p => p.PingMs).OrderBy(v => v).ToList();
                s.PingP50Ms = StatsMath.PercentileLinearR7(sortedMs, 0.50);
                s.PingP95Ms = StatsMath.PercentileLinearR7(sortedMs, 0.95);
                s.PingMaxMs = sortedMs[sortedMs.Count - 1];
                s.StutterCount = pings.Count(p => p.Stutter || p.PingMs > spec.StutterThresholdMs);
                s.HangCount = pings.Count(p => p.Hung || p.TimedOut || p.PingMs > spec.HangThresholdMs);
            }

            // --- Resource summary (from external sampler or editor cycles) ---
            if (resources != null && resources.Count > 0)
            {
                var aliveRes = resources.Where(r => r.Alive && r.PrivateBytes > 0).ToList();
                if (aliveRes.Count > 0)
                {
                    s.PrivateStartMiB = aliveRes[0].PrivateBytes / MiB;
                    s.PrivateEndMiB = aliveRes[aliveRes.Count - 1].PrivateBytes / MiB;
                    s.PrivatePeakMiB = aliveRes.Max(r => r.PrivateBytes) / MiB;
                    s.GdiStart = aliveRes[0].GdiObjects;
                    s.GdiEnd = aliveRes[aliveRes.Count - 1].GdiObjects;
                    s.UserStart = aliveRes[0].UserObjects;
                    s.UserEnd = aliveRes[aliveRes.Count - 1].UserObjects;
                    s.HandleStart = aliveRes[0].HandleCount;
                    s.HandleEnd = aliveRes[aliveRes.Count - 1].HandleCount;

                    // Compute trough trend if long enough
                    double warmEnd = aliveRes[0].ElapsedSeconds + spec.WarmupSeconds;
                    var steady = aliveRes.Where(r => r.ElapsedSeconds >= warmEnd).ToList();
                    if (steady.Count >= 20)
                    {
                        double spanS = steady[steady.Count - 1].ElapsedSeconds - steady[0].ElapsedSeconds;
                        double winS = Math.Max(5.0, spec.WindowSeconds);
                        var cut = TroughWindows.Build(steady, winS, 0.80, 12);
                        var valid = cut.Windows.Where(w => !w.DroppedAsShortTail).ToList();
                        if (spanS >= 1200 && valid.Count >= 12)
                        {
                            var hac = StatsMath.OlsWithNeweyWestHac(valid.Select(w => w.CenterHours).ToList(), valid.Select(w => w.FloorMiB).ToList());
                            s.MemoryTrendEvaluated = true;
                            s.HacSlopeMiBPerHour = hac.Slope;
                            s.HacCiLowMiBPerHour = hac.HacCiLow;
                            s.HacCiHighMiBPerHour = hac.HacCiHigh;
                        }
                    }
                }
            }

            // --- Editor cycles summary (M8-R) ---
            s.EditorCyclesTotal = run.EditorCycles.Count;
            s.EditorCyclesSucceeded = run.EditorCycles.Count(c => c.OpenSucceeded && c.CloseSucceeded);
            if (run.EditorCycles.Count > 0)
            {
                var opens = run.EditorCycles.Where(c => c.OpenSucceeded).Select(c => c.OpenMs).OrderBy(v => v).ToList();
                var closes = run.EditorCycles.Where(c => c.CloseSucceeded).Select(c => c.CloseMs).OrderBy(v => v).ToList();
                if (opens.Count > 0) s.EditorOpenP50Ms = StatsMath.PercentileLinearR7(opens, 0.50);
                if (closes.Count > 0) s.EditorCloseP50Ms = StatsMath.PercentileLinearR7(closes, 0.50);

                var validCycles = run.EditorCycles.Where(c => c.PrivateBytes > 0).ToList();
                if (validCycles.Count > 0)
                {
                    if (s.PrivateStartMiB <= 0)
                    {
                        s.PrivateStartMiB = validCycles[0].PrivateBytes / MiB;
                        s.PrivateEndMiB = validCycles[validCycles.Count - 1].PrivateBytes / MiB;
                        s.PrivatePeakMiB = validCycles.Max(c => c.PrivateBytes) / MiB;
                        s.GdiStart = validCycles[0].GdiObjects;
                        s.GdiEnd = validCycles[validCycles.Count - 1].GdiObjects;
                        s.UserStart = validCycles[0].UserObjects;
                        s.UserEnd = validCycles[validCycles.Count - 1].UserObjects;
                        s.HandleStart = validCycles[0].HandleCount;
                        s.HandleEnd = validCycles[validCycles.Count - 1].HandleCount;
                    }

                    // Skip first cycle warmup when >= 5 cycles so initial JIT/resource cache doesn't distort leak slope
                    var regList = validCycles.Count >= 5 ? validCycles.Skip(1).ToList() : validCycles;
                    if (regList.Count >= 3)
                    {
                        var xs = regList.Select(c => (double)c.Cycle).ToList();
                        var ysMem = regList.Select(c => c.PrivateBytes / MiB).ToList();
                        var ysGdi = regList.Select(c => (double)c.GdiObjects).ToList();
                        var ysUser = regList.Select(c => (double)c.UserObjects).ToList();
                        var memReg = StatsMath.OlsWithNeweyWestHac(xs, ysMem);
                        s.MiBPerCycle = memReg.Slope;
                        s.MiBPerCycleCiLow = memReg.HacCiLow;
                        s.MiBPerCycleCiHigh = memReg.HacCiHigh;
                        s.GdiPerCycle = StatsMath.OlsWithNeweyWestHac(xs, ysGdi).Slope;
                        s.UserPerCycle = StatsMath.OlsWithNeweyWestHac(xs, ysUser).Slope;
                    }
                }
            }

            s.GdiDelta = s.GdiEnd - s.GdiStart;
            s.UserDelta = s.UserEnd - s.UserStart;
            s.HandleDelta = s.HandleEnd - s.HandleStart;
            s.SurvivingWindowObjectsDelta = run.WindowObjectDiffs.Where(w => w.DeltaCount > 0).Sum(w => w.DeltaCount);

            // =========================================================================
            // Multi-dimensional Verdicts
            // =========================================================================

            // 1. UI 进程稳定性
            if (!string.IsNullOrEmpty(run.SetupError))
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "UI 进程稳定性",
                    Status = VerdictStatus.Red,
                    Reason = run.SetupError,
                    Evidence = $"Target={run.TargetExe}"
                });
            }
            else if (run.ProcessCrashed)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "UI 进程稳定性",
                    Status = VerdictStatus.Red,
                    Reason = $"被测桌面进程异常退出或崩溃（{run.ProcessExitCodeDecoded}）。",
                    Evidence = $"PID={run.TargetPid}, ExitCode={run.ProcessExitCode}"
                });
            }
            else if (!run.MasterUnchanged)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "UI 进程稳定性",
                    Status = VerdictStatus.Red,
                    Reason = "母本 .tolb 文件哈希发生变化！工程保护未通过。",
                    Evidence = $"Before={run.ProjectSha256Before}, After={run.ProjectSha256After}"
                });
            }
            else
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "UI 进程稳定性",
                    Status = VerdictStatus.Green,
                    Reason = run.AttachedExternal
                        ? $"外部附加进程（PID={run.TargetPid}）监测期间全程存活无崩溃（DPI={run.DpiScalePct}%）。"
                        : $"桌面进程全程无崩溃，退出正常，母本工程只读保护通过（DPI={run.DpiScalePct}%，分辨率={run.ScreenResolution}）。",
                    Evidence = $"PID={run.TargetPid}, Duration={run.ActualDurationSeconds:F1}s"
                });
            }

            // 2. UI 主流程 (when steps exist)
            if (s.StepsTotal > 0)
            {
                if (s.RequiredStepsFailed > 0)
                {
                    var firstFail = run.Steps.First(x => !x.Passed && !x.Optional);
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "UI 主流程",
                        Status = VerdictStatus.Red,
                        Reason = $"共 {s.StepsTotal} 步，{s.RequiredStepsFailed} 个必选步骤失败。首个失败：第 {firstFail.Index} 步 [{firstFail.Action} {firstFail.Target}] — {firstFail.Message}",
                        Evidence = $"Passed={s.StepsPassed}/{s.StepsTotal}"
                    });
                }
                else
                {
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "UI 主流程",
                        Status = VerdictStatus.Green,
                        Reason = $"全部 {s.StepsPassed}/{s.StepsTotal} 个桌面自动化操作步骤通过。",
                        Evidence = $"Scenario={spec.Kind}"
                    });
                }
            }

            // 3. UI 线程响应 (M8-P: P95 ≤ 200 ms, Max ≤ 2000 ms, zero hangs)
            if (s.PingCount == 0)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "UI 线程响应",
                    Status = VerdictStatus.NotEvaluated,
                    Reason = "未采集到有效的窗口消息响应样本。",
                    Evidence = "PingCount=0"
                });
            }
            else if (s.HangCount > 0 || s.PingMaxMs > spec.MaxSinglePingMs)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "UI 线程响应",
                    Status = VerdictStatus.Red,
                    Reason = $"检测到界面假死或超长阻塞：最大响应 {s.PingMaxMs:F1} ms（限值 {spec.MaxSinglePingMs:F0} ms），假死/超时 {s.HangCount} 次，卡顿（>{spec.StutterThresholdMs:F0} ms）{s.StutterCount} 次。",
                    Evidence = $"P50={s.PingP50Ms:F1}ms, P95={s.PingP95Ms:F1}ms, Max={s.PingMaxMs:F1}ms, Samples={s.PingCount}"
                });
            }
            else if (s.PingP95Ms > spec.MaxP95PingMs)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "UI 线程响应",
                    Status = VerdictStatus.Yellow,
                    Reason = $"界面响应 P95={s.PingP95Ms:F1} ms 超过目标 {spec.MaxP95PingMs:F0} ms（最大 {s.PingMaxMs:F1} ms，卡顿 {s.StutterCount} 次）。",
                    Evidence = $"P50={s.PingP50Ms:F1}ms, P95={s.PingP95Ms:F1}ms, Max={s.PingMaxMs:F1}ms"
                });
            }
            else
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "UI 线程响应",
                    Status = VerdictStatus.Green,
                    Reason = $"UI 线程响应流畅：P50={s.PingP50Ms:F1} ms，P95={s.PingP95Ms:F1} ms（≤ {spec.MaxP95PingMs:F0} ms），最大 {s.PingMaxMs:F1} ms（≤ {spec.MaxSinglePingMs:F0} ms），零假死。",
                    Evidence = $"Samples={s.PingCount}, Stutters={s.StutterCount}, Hangs=0"
                });
            }

            // 4. 编辑窗泄漏 (M8-R)
            if (spec.Kind.Equals("editor-cycle", StringComparison.OrdinalIgnoreCase))
            {
                bool cycleFail = s.EditorCyclesTotal == 0 || s.EditorCyclesSucceeded < s.EditorCyclesTotal;
                bool gdiLeak = s.GdiPerCycle > spec.AllowedGdiPerCycle && s.GdiDelta > Math.Max(10, spec.AllowedGdiPerCycle * Math.Max(3, s.EditorCyclesTotal) * 0.5);
                bool userLeak = s.UserPerCycle > spec.AllowedUserPerCycle && s.UserDelta > Math.Max(10, spec.AllowedUserPerCycle * Math.Max(3, s.EditorCyclesTotal) * 0.5);
                bool memLeak = s.EditorCyclesTotal >= 5 && s.MiBPerCycle > spec.AllowedMiBPerCycle && s.MiBPerCycleCiLow > 0;
                bool windowLeak = s.SurvivingWindowObjectsDelta > spec.MaxAllowedWindowObjectsDelta;

                if (cycleFail)
                {
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "编辑窗泄漏",
                        Status = VerdictStatus.Red,
                        Reason = $"编辑窗开关循环未全部成功（成功 {s.EditorCyclesSucceeded}/{s.EditorCyclesTotal} 次）。",
                        Evidence = run.EditorCycles.FirstOrDefault(c => !string.IsNullOrEmpty(c.Error))?.Error ?? ""
                    });
                }
                else if (windowLeak || gdiLeak || userLeak || memLeak)
                {
                    var reasons = new List<string>();
                    if (windowLeak) reasons.Add($"托管窗口/编辑窗存活对象净增 +{s.SurvivingWindowObjectsDelta} 个（限值 ≤{spec.MaxAllowedWindowObjectsDelta}）");
                    if (memLeak) reasons.Add($"内存每次开关净增 {s.MiBPerCycle:+0.00;-0.00} MiB/次（95% 区间 [{s.MiBPerCycleCiLow:F2}, {s.MiBPerCycleCiHigh:F2}]，限值 {spec.AllowedMiBPerCycle:F2}）");
                    if (gdiLeak) reasons.Add($"GDI 净增 {s.GdiDelta:+0;-0;0}（{s.GdiPerCycle:+0.00;-0.00}/次）");
                    if (userLeak) reasons.Add($"USER 净增 {s.UserDelta:+0;-0;0}（{s.UserPerCycle:+0.00;-0.00}/次）");

                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "编辑窗泄漏",
                        Status = VerdictStatus.Red,
                        Reason = $"反复开关编辑窗 {s.EditorCyclesTotal} 次后检出资源残留：" + string.Join("；", reasons) + "。",
                        Evidence = $"Private: {s.PrivateStartMiB:F1}->{s.PrivateEndMiB:F1} MiB, GDI: {s.GdiStart}->{s.GdiEnd}, USER: {s.UserStart}->{s.UserEnd}, WinObjDelta={s.SurvivingWindowObjectsDelta}"
                    });
                }
                else if (s.EditorCyclesTotal < 5)
                {
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "编辑窗泄漏",
                        Status = VerdictStatus.NotEvaluated,
                        Reason = $"仅完成 {s.EditorCyclesTotal} 次开关循环（建议 ≥ 10 次，发版验收 100 次），暂不对泄漏趋势下结论。",
                        Evidence = $"OpenP50={s.EditorOpenP50Ms:F0}ms, CloseP50={s.EditorCloseP50Ms:F0}ms"
                    });
                }
                else
                {
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "编辑窗泄漏",
                        Status = VerdictStatus.Green,
                        Reason = $"反复开关编辑窗 {s.EditorCyclesTotal} 次后资源回落正常：内存 {s.MiBPerCycle:+0.00;-0.00} MiB/次，GDI 变化 {s.GdiDelta:+0;-0;0}，USER 变化 {s.UserDelta:+0;-0;0}，窗口存活增量 {s.SurvivingWindowObjectsDelta}。",
                        Evidence = $"OpenP50={s.EditorOpenP50Ms:F0}ms, CloseP50={s.EditorCloseP50Ms:F0}ms"
                    });
                }
            }

            // 5. 长时间内存与句柄 (M8-S: live-run / attach)
            if (spec.Kind.Equals("live-run", StringComparison.OrdinalIgnoreCase) || spec.Kind.Equals("attach", StringComparison.OrdinalIgnoreCase))
            {
                bool gdiOver = s.GdiDelta > spec.MaxAllowedGdiDelta;
                bool userOver = s.UserDelta > spec.MaxAllowedUserDelta;
                bool slopeOver = s.MemoryTrendEvaluated && s.HacCiLowMiBPerHour > spec.AllowedGrowthMiBPerHour;
                if (gdiOver || userOver)
                {
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "长时间内存与句柄",
                        Status = VerdictStatus.Red,
                        Reason = $"连续运行期间窗口资源持续增长：GDI {s.GdiStart}→{s.GdiEnd}（{s.GdiDelta:+0;-0;0}），USER {s.UserStart}→{s.UserEnd}（{s.UserDelta:+0;-0;0}）。",
                        Evidence = $"Handles: {s.HandleStart}->{s.HandleEnd}, Private: {s.PrivateStartMiB:F1}->{s.PrivateEndMiB:F1} MiB"
                    });
                }
                else if (slopeOver)
                {
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "长时间内存与句柄",
                        Status = VerdictStatus.Yellow,
                        Reason = $"桌面进程内存持续增长 {s.HacSlopeMiBPerHour:+0.00;-0.00} MiB/时（95% 区间 [{s.HacCiLowMiBPerHour:F2}, {s.HacCiHighMiBPerHour:F2}] > 允许 {spec.AllowedGrowthMiBPerHour:F1} MiB/时）。",
                        Evidence = $"Peak={s.PrivatePeakMiB:F1} MiB, GDI={s.GdiDelta:+0;-0;0}, USER={s.UserDelta:+0;-0;0}"
                    });
                }
                else if (!s.MemoryTrendEvaluated)
                {
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "长时间内存与句柄",
                        Status = VerdictStatus.NotEvaluated,
                        Reason = $"句柄与 GDI/USER 正常（GDI {s.GdiDelta:+0;-0;0}，USER {s.UserDelta:+0;-0;0}），但监测时长不足 20 分钟，长期内存趋势未评价。",
                        Evidence = $"Private: {s.PrivateStartMiB:F1}->{s.PrivateEndMiB:F1} MiB (Peak {s.PrivatePeakMiB:F1} MiB)"
                    });
                }
                else
                {
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "长时间内存与句柄",
                        Status = VerdictStatus.Green,
                        Reason = $"桌面连续运行内存与句柄平稳：斜率 {s.HacSlopeMiBPerHour:+0.00;-0.00} MiB/时，GDI {s.GdiDelta:+0;-0;0}，USER {s.UserDelta:+0;-0;0}。",
                        Evidence = $"Peak={s.PrivatePeakMiB:F1} MiB, Handles={s.HandleStart}->{s.HandleEnd}"
                    });
                }
            }

            // Overall status & exit code
            bool anyRed = s.Verdicts.Any(v => v.Status == VerdictStatus.Red);
            bool anyYellow = s.Verdicts.Any(v => v.Status == VerdictStatus.Yellow || v.Status == VerdictStatus.Inconclusive);
            bool anyUnEval = s.Verdicts.Any(v => v.Status == VerdictStatus.NotEvaluated);

            if (run.Stopped)
            {
                s.OverallStatus = VerdictStatus.NotEvaluated;
                s.OverallHeadline = "桌面 UI 测试中途停止";
                s.RecommendedExitCode = ExitCodes.UserAborted;
            }
            else if (anyRed)
            {
                s.OverallStatus = VerdictStatus.Red;
                var first = s.Verdicts.First(v => v.Status == VerdictStatus.Red);
                s.OverallHeadline = $"{VerdictNames.For(first.Dimension)}异常";
                s.RecommendedExitCode = ExitCodes.Fail;
            }
            else if (anyYellow)
            {
                s.OverallStatus = VerdictStatus.Yellow;
                var first = s.Verdicts.First(v => v.Status == VerdictStatus.Yellow || v.Status == VerdictStatus.Inconclusive);
                s.OverallHeadline = $"{VerdictNames.For(first.Dimension)}需要关注";
                s.RecommendedExitCode = ExitCodes.Warn;
            }
            else if (anyUnEval)
            {
                s.OverallStatus = VerdictStatus.NotEvaluated;
                s.OverallHeadline = "已执行项全部正常，另有部分维度未评价";
                s.RecommendedExitCode = ExitCodes.Pass;
            }
            else
            {
                s.OverallStatus = VerdictStatus.Green;
                s.OverallHeadline = "桌面 UI 测试全部通过";
                s.RecommendedExitCode = ExitCodes.Pass;
            }

            return s;
        }

        public static AnalysisSummary ToAnalysisSummary(UiTestRunData run, UiTestSummary ui, string runDir)
        {
            int count = ui.EditorCyclesTotal > 0 ? ui.EditorCyclesTotal : (ui.StepsTotal > 0 ? ui.StepsTotal : ui.PingCount);
            return new AnalysisSummary
            {
                GeneratedUtc = DateTime.UtcNow.ToString("o"),
                RunDir = runDir,
                Mode = "ui-test",
                IsFormalAcceptanceEligible = false,
                RecommendedExitCode = ui.RecommendedExitCode,
                TotalRuns = count,
                ValidRuns = ui.EditorCyclesTotal > 0 ? ui.EditorCyclesSucceeded : ui.StepsPassed,
                ActualDurationSeconds = run.ActualDurationSeconds,
                FinalState = run.Stopped ? "Aborted" : (run.ProcessCrashed ? "Failed" : "Completed"),
                SteadyP50PrivateMiB = ui.PrivateEndMiB,
                SteadyMaxPrivateMiB = ui.PrivatePeakMiB,
                HacSlopeMiBPerHour = ui.HacSlopeMiBPerHour,
                LatencyP50Ms = ui.PingP50Ms,
                LatencyP95Ms = ui.PingP95Ms,
                LatencyMaxMs = ui.PingMaxMs,
                Verdicts = ui.Verdicts,
                OverallStatus = ui.OverallStatus,
                OverallHeadline = ui.OverallHeadline,
                NextSteps = ui.NextSteps
            };
        }
    }
}
