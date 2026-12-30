using System;
using System.Collections.Generic;
using System.Linq;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>
    /// Evaluates VDE in-process editor sweep runs across 4 independent dimensions:
    /// 1. 编辑器巡检通过率 (every opened tool/project/child editor ran & switched tabs/records without error)
    /// 2. 编辑器内存与句柄泄漏 (PrivateBytes, GDI, USER, Handle growth across sweep)
    /// 3. 托管窗口对象残留 (ClrMD Window/Dialog/Editor/View object count delta)
    /// 4. UI 线程响应 (WM_NULL responsiveness probe P50/P95/Max & hangs)
    /// </summary>
    public static class EditorSweepJudge
    {
        private const double MiB = 1024.0 * 1024.0;

        public static EditorSweepSummary Evaluate(EditorSweepRunData data, IReadOnlyList<ResourceSample> resources = null)
        {
            var s = new EditorSweepSummary { Scope = data?.Spec?.Scope ?? "project" };
            if (data == null)
            {
                s.OverallStatus = VerdictStatus.Red;
                s.OverallHeadline = "编辑器巡检数据缺失";
                s.RecommendedExitCode = ExitCodes.Fail;
                return s;
            }

            var spec = data.Spec ?? new EditorSweepSpec();
            var items = data.Items ?? new List<EditorSweepItemResult>();

            s.ItemsTotal = items.Count;
            s.ItemsPassed = items.Count(i => i.Passed);
            s.ItemsFailed = items.Count(i => !i.Passed);
            s.TotalRunsExecuted = items.Sum(i => i.RunsExecuted);
            s.TotalParamTabsVisited = items.Sum(i => i.ParamTabsVisited);
            s.TotalRecordsVisited = items.Sum(i => i.RecordsVisited);
            s.SurvivingWindowObjectsDelta = data.WindowObjectDiffs.Where(w => w.DeltaCount > 0).Sum(w => w.DeltaCount);

            // Resource endpoints: prefer true post-close, post-GC host endpoints (Baseline -> End) so nested open windows do not skew leak deltas
            var validItems = items.Where(i => i.PrivateBytesAfter > 0).ToList();
            long peakBytes = Math.Max(data.BaselinePrivateBytes, data.EndPrivateBytes);
            if (validItems.Count > 0)
                peakBytes = Math.Max(peakBytes, validItems.Max(i => Math.Max(i.PrivateBytesBefore, i.PrivateBytesAfter)));
            if (resources != null && resources.Count > 0)
            {
                var aliveRes = resources.Where(r => r.Alive && r.PrivateBytes > 0).ToList();
                if (aliveRes.Count > 0)
                    peakBytes = Math.Max(peakBytes, aliveRes.Max(r => r.PrivateBytes));
            }

            if (data.BaselinePrivateBytes > 0 && data.EndPrivateBytes > 0)
            {
                s.PrivateStartMiB = data.BaselinePrivateBytes / MiB;
                s.PrivateEndMiB = data.EndPrivateBytes / MiB;
                s.PrivatePeakMiB = peakBytes / MiB;
                s.PrivateDeltaMiB = (data.EndPrivateBytes - data.BaselinePrivateBytes) / MiB;
                s.GdiStart = data.BaselineGdi; s.GdiEnd = data.EndGdi;
                s.UserStart = data.BaselineUser; s.UserEnd = data.EndUser;
                s.HandleStart = data.BaselineHandles; s.HandleEnd = data.EndHandles;
            }
            else if (validItems.Count > 0)
            {
                var baselineItem = validItems.Count >= 2 ? validItems[0] : null;
                long pStart = baselineItem != null ? baselineItem.PrivateBytesAfter : validItems[0].PrivateBytesBefore;
                long pEnd = validItems[validItems.Count - 1].PrivateBytesAfter;

                s.PrivateStartMiB = pStart / MiB;
                s.PrivateEndMiB = pEnd / MiB;
                s.PrivatePeakMiB = peakBytes / MiB;
                s.PrivateDeltaMiB = (pEnd - pStart) / MiB;

                s.GdiStart = baselineItem != null ? baselineItem.GdiAfter : validItems[0].GdiBefore;
                s.GdiEnd = validItems[validItems.Count - 1].GdiAfter;
                s.UserStart = baselineItem != null ? baselineItem.UserAfter : validItems[0].UserBefore;
                s.UserEnd = validItems[validItems.Count - 1].UserAfter;
                s.HandleStart = baselineItem != null ? baselineItem.HandlesAfter : validItems[0].HandlesBefore;
                s.HandleEnd = validItems[validItems.Count - 1].HandlesAfter;
            }
            else if (resources != null && resources.Count > 0)
            {
                var alive = resources.Where(r => r.Alive && r.PrivateBytes > 0).ToList();
                if (alive.Count > 0)
                {
                    s.PrivateStartMiB = alive[0].PrivateBytes / MiB;
                    s.PrivateEndMiB = alive[alive.Count - 1].PrivateBytes / MiB;
                    s.PrivatePeakMiB = peakBytes / MiB;
                    s.PrivateDeltaMiB = s.PrivateEndMiB - s.PrivateStartMiB;
                    s.GdiStart = alive[0].GdiObjects; s.GdiEnd = alive[alive.Count - 1].GdiObjects;
                    s.UserStart = alive[0].UserObjects; s.UserEnd = alive[alive.Count - 1].UserObjects;
                    s.HandleStart = alive[0].HandleCount; s.HandleEnd = alive[alive.Count - 1].HandleCount;
                }
            }

            s.GdiDelta = s.GdiEnd - s.GdiStart;
            s.UserDelta = s.UserEnd - s.UserStart;
            s.HandleDelta = s.HandleEnd - s.HandleStart;

            // UI responsiveness probe
            var pings = (data.Pings ?? new List<UiPingSample>()).Where(p => p.Alive).ToList();
            s.PingCount = pings.Count;
            if (pings.Count > 0)
            {
                var sorted = pings.Select(p => p.PingMs).OrderBy(v => v).ToList();
                s.PingP50Ms = StatsMath.PercentileLinearR7(sorted, 0.50);
                s.PingP95Ms = StatsMath.PercentileLinearR7(sorted, 0.95);
                s.PingMaxMs = sorted[sorted.Count - 1];
                s.HangCount = pings.Count(p => p.Hung || p.TimedOut || p.PingMs > spec.MaxSinglePingMs);
            }

            // =====================================================================
            // 4 Independent Verdicts
            // =====================================================================

            // 1. 编辑器巡检通过率
            if (!string.IsNullOrEmpty(data.SetupError))
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "编辑器巡检通过率",
                    Status = VerdictStatus.Red,
                    Reason = data.SetupError,
                    Evidence = $"Scope={spec.Scope}"
                });
            }
            else if (data.HostCrashed || data.HostTimedOut)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "编辑器巡检通过率",
                    Status = VerdictStatus.Red,
                    Reason = data.HostTimedOut
                        ? $"编辑器宿主超时被强杀（已完成 {s.ItemsTotal} 项，失败 {s.ItemsFailed} 项）。"
                        : $"编辑器宿主进程异常崩溃（{data.HostExitCodeDecoded}，已完成 {s.ItemsTotal} 项）。",
                    Evidence = $"ExitCode={data.HostExitCode}, Passed={s.ItemsPassed}/{s.ItemsTotal}"
                });
            }
            else if (!data.AllMastersUnchanged)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "编辑器巡检通过率",
                    Status = VerdictStatus.Red,
                    Reason = "检测到母本 .tolb 哈希发生变化！母本保护失败。",
                    Evidence = $"CheckedFiles={data.ProjectHashes.Count}"
                });
            }
            else if (s.ItemsTotal == 0)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "编辑器巡检通过率",
                    Status = VerdictStatus.Red,
                    Reason = "未巡检到任何工具或工程，请检查范围、筛选条件或目录路径。",
                    Evidence = $"Scope={spec.Scope}, Filter={spec.Filter}"
                });
            }
            else if (s.ItemsFailed > 0)
            {
                var firstFail = items.First(i => !i.Passed);
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "编辑器巡检通过率",
                    Status = VerdictStatus.Red,
                    Reason = $"共巡检 {s.ItemsTotal} 项，{s.ItemsFailed} 项失败（已切换 {s.TotalParamTabsVisited} 个参数页、{s.TotalRecordsVisited} 条显示记录）。首个失败：[{firstFail.Kind}] {firstFail.Name} — {firstFail.Error}",
                    Evidence = $"Passed={s.ItemsPassed}/{s.ItemsTotal}, Runs={s.TotalRunsExecuted}"
                });
            }
            else
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "编辑器巡检通过率",
                    Status = VerdictStatus.Green,
                    Reason = $"全部 {s.ItemsPassed}/{s.ItemsTotal} 项编辑器巡检通过：执行 {s.TotalRunsExecuted:N0} 次运行，切换 {s.TotalParamTabsVisited:N0} 个参数页、{s.TotalRecordsVisited:N0} 条显示记录，母本无损。",
                    Evidence = $"Scope={spec.Scope}, Repeat={spec.Repeat}"
                });
            }

            // 2. 编辑器内存与句柄泄漏
            bool gdiLeak = s.GdiDelta > spec.MaxAllowedGdiDelta;
            bool userLeak = s.UserDelta > spec.MaxAllowedUserDelta;
            bool memOver = s.PrivateDeltaMiB > spec.AllowedNetPrivateMiB;
            if (gdiLeak || userLeak)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "编辑器内存与句柄泄漏",
                    Status = VerdictStatus.Red,
                    Reason = $"巡检结束后窗口句柄显著增长：GDI {s.GdiStart}→{s.GdiEnd}（{s.GdiDelta:+0;-0;0}，限值 {spec.MaxAllowedGdiDelta}），USER {s.UserStart}→{s.UserEnd}（{s.UserDelta:+0;-0;0}，限值 {spec.MaxAllowedUserDelta}），私有内存变化 {s.PrivateDeltaMiB:+0.0;-0.0;0.0} MiB。",
                    Evidence = $"Handles={s.HandleStart}->{s.HandleEnd}, Peak={s.PrivatePeakMiB:F1} MiB"
                });
            }
            else if (memOver)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "编辑器内存与句柄泄漏",
                    Status = VerdictStatus.Yellow,
                    Reason = $"巡检结束后私有内存净增 {s.PrivateDeltaMiB:+0.0;-0.0;0.0} MiB（{s.PrivateStartMiB:F1} → {s.PrivateEndMiB:F1} MiB，阈值 {spec.AllowedNetPrivateMiB:F0} MiB），建议结合下方增量排行或提高 --repeat 复测。",
                    Evidence = $"GDI={s.GdiDelta:+0;-0;0}, USER={s.UserDelta:+0;-0;0}, Handles={s.HandleDelta:+0;-0;0}"
                });
            }
            else
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "编辑器内存与句柄泄漏",
                    Status = VerdictStatus.Green,
                    Reason = $"巡检期间资源平稳：私有内存变化 {s.PrivateDeltaMiB:+0.0;-0.0;0.0} MiB（峰值 {s.PrivatePeakMiB:F1} MiB），GDI {s.GdiDelta:+0;-0;0}，USER {s.UserDelta:+0;-0;0}。",
                    Evidence = $"Private={s.PrivateStartMiB:F1}->{s.PrivateEndMiB:F1} MiB, Handles={s.HandleStart}->{s.HandleEnd}"
                });
            }

            // 3. 托管窗口对象残留 (ClrMD)
            if (data.WindowObjectDiffs.Count == 0 && (string.IsNullOrEmpty(data.ClrMdStatus) || data.ClrMdStatus.Contains("失败") || data.ClrMdStatus.Contains("跳过")))
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "托管窗口对象残留",
                    Status = VerdictStatus.NotEvaluated,
                    Reason = string.IsNullOrEmpty(data.ClrMdStatus) ? "未执行 ClrMD 托管窗口对象前后比对。" : data.ClrMdStatus,
                    Evidence = "ClrMD=Skipped"
                });
            }
            else if (s.SurvivingWindowObjectsDelta > spec.MaxAllowedWindowObjectsDelta)
            {
                var top = data.WindowObjectDiffs.Where(w => w.DeltaCount > 0).OrderByDescending(w => w.DeltaCount).Take(3)
                    .Select(w => $"{ShortName(w.TypeName)}(+{w.DeltaCount})");
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "托管窗口对象残留",
                    Status = VerdictStatus.Red,
                    Reason = $"关闭全部编辑窗并强制 GC 后仍残留 +{s.SurvivingWindowObjectsDelta} 个托管窗口/编辑窗实例（限值 ≤{spec.MaxAllowedWindowObjectsDelta}）：{string.Join("、", top)}。",
                    Evidence = data.ClrMdStatus
                });
            }
            else
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "托管窗口对象残留",
                    Status = VerdictStatus.Green,
                    Reason = $"关闭编辑窗并回收后窗口对象无异常残留（净增 +{s.SurvivingWindowObjectsDelta} ≤ {spec.MaxAllowedWindowObjectsDelta}）。",
                    Evidence = data.ClrMdStatus
                });
            }

            // 4. UI 线程响应
            if (s.PingCount == 0)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "UI 线程响应",
                    Status = VerdictStatus.NotEvaluated,
                    Reason = "巡检时间较短，未采集到外部窗口消息探针样本。",
                    Evidence = "PingCount=0"
                });
            }
            else if (s.HangCount > 0 || s.PingMaxMs > spec.MaxSinglePingMs)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "UI 线程响应",
                    Status = VerdictStatus.Yellow,
                    Reason = $"巡检切换编辑窗期间出现耗时较长的 UI 阻塞（最大 {s.PingMaxMs:F0} ms，超时/阻塞 {s.HangCount} 次，P95={s.PingP95Ms:F1} ms）。",
                    Evidence = $"P50={s.PingP50Ms:F1}ms, P95={s.PingP95Ms:F1}ms, Max={s.PingMaxMs:F1}ms"
                });
            }
            else
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "UI 线程响应",
                    Status = VerdictStatus.Green,
                    Reason = $"巡检期间 UI 线程响应流畅：P50={s.PingP50Ms:F1} ms，P95={s.PingP95Ms:F1} ms，最大 {s.PingMaxMs:F1} ms，零假死。",
                    Evidence = $"Samples={s.PingCount}"
                });
            }

            // Overall verdict
            bool anyRed = s.Verdicts.Any(v => v.Status == VerdictStatus.Red);
            bool anyYellow = s.Verdicts.Any(v => v.Status == VerdictStatus.Yellow || v.Status == VerdictStatus.Inconclusive);
            if (data.Stopped)
            {
                s.OverallStatus = VerdictStatus.NotEvaluated;
                s.OverallHeadline = "编辑器巡检中途停止";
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
            else
            {
                s.OverallStatus = VerdictStatus.Green;
                s.OverallHeadline = "编辑器全量巡检全部通过";
                s.RecommendedExitCode = ExitCodes.Pass;
            }

            return s;
        }

        public static AnalysisSummary ToAnalysisSummary(EditorSweepRunData data, EditorSweepSummary sweep, string runDir)
        {
            return new AnalysisSummary
            {
                GeneratedUtc = DateTime.UtcNow.ToString("o"),
                RunDir = runDir,
                Mode = "editor-sweep",
                IsFormalAcceptanceEligible = false,
                RecommendedExitCode = sweep.RecommendedExitCode,
                TotalRuns = sweep.ItemsTotal,
                ValidRuns = sweep.ItemsPassed,
                ExceptionRuns = sweep.ItemsFailed,
                ActualDurationSeconds = data.ActualDurationSeconds,
                FinalState = data.Stopped ? "Aborted" : (data.HostCrashed || data.HostTimedOut ? "Failed" : "Completed"),
                SteadyP50PrivateMiB = sweep.PrivateEndMiB,
                SteadyMaxPrivateMiB = sweep.PrivatePeakMiB,
                LatencyP50Ms = sweep.PingP50Ms,
                LatencyP95Ms = sweep.PingP95Ms,
                LatencyMaxMs = sweep.PingMaxMs,
                Verdicts = sweep.Verdicts,
                OverallStatus = sweep.OverallStatus,
                OverallHeadline = sweep.OverallHeadline,
                NextSteps = sweep.NextSteps
            };
        }

        private static string ShortName(string full)
        {
            if (string.IsNullOrEmpty(full)) return "";
            int dot = full.LastIndexOf('.');
            return dot >= 0 ? full.Substring(dot + 1) : full;
        }
    }
}
