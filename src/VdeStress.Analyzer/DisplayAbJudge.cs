using System;
using System.Collections.Generic;
using System.Linq;
using VdeStress.Common;

namespace VdeStress.Analyzer
{
    /// <summary>
    /// Evaluates M7 Display A/B runs (Headless vs. Rendered) across four independent dimensions:
    /// 1. 渲染稳定性 (stability & blank/white screen check)
    /// 2. 显示资源泄漏 (extra memory slope, GDI/USER/handle/GPU growth caused by rendering)
    /// 3. 渲染耗时与帧率 (per-run render overhead ms/% and effective FPS)
    /// 4. 叠加图形比对 (first-vs-last consistency & baseline PNG pixel diff)
    /// </summary>
    public static class DisplayAbJudge
    {
        public static DisplayAbSummary Evaluate(DisplayAbRunData data)
        {
            var s = new DisplayAbSummary();
            if (data == null)
            {
                s.OverallStatus = VerdictStatus.Red;
                s.OverallHeadline = "显示对照数据缺失";
                s.RecommendedExitCode = ExitCodes.Fail;
                return s;
            }

            var h = data.HeadlessSummary;
            var r = data.RenderSummary;
            var dm = data.DisplayMetrics ?? new DisplayRunMetrics();

            s.HeadlessGdiDelta = data.HeadlessGdiEnd - data.HeadlessGdiStart;
            s.RenderGdiDelta = data.RenderGdiEnd - data.RenderGdiStart;
            s.ExtraGdiDelta = s.RenderGdiDelta - Math.Max(0, s.HeadlessGdiDelta);

            s.HeadlessUserDelta = data.HeadlessUserEnd - data.HeadlessUserStart;
            s.RenderUserDelta = data.RenderUserEnd - data.RenderUserStart;
            s.ExtraUserDelta = s.RenderUserDelta - Math.Max(0, s.HeadlessUserDelta);

            s.HeadlessHandleDelta = data.HeadlessHandleEnd - data.HeadlessHandleStart;
            s.RenderHandleDelta = data.RenderHandleEnd - data.RenderHandleStart;
            s.ExtraHandleDelta = s.RenderHandleDelta - Math.Max(0, s.HeadlessHandleDelta);

            if (data.RenderGpuStartMb.HasValue && data.RenderGpuEndMb.HasValue)
                s.RenderGpuDeltaMb = data.RenderGpuEndMb.Value - data.RenderGpuStartMb.Value;

            if (h != null && r != null)
            {
                s.HeadlessSlopeMiBPerHour = h.HacSlopeMiBPerHour;
                s.RenderSlopeMiBPerHour = r.HacSlopeMiBPerHour;
                s.SlopeComparable = h.TrendEvaluated && r.TrendEvaluated;
                s.ExtraMemorySlopeMiBPerHour = r.HacSlopeMiBPerHour - h.HacSlopeMiBPerHour;

                s.HeadlessLatencyP50Ms = h.LatencyP50Ms;
                s.RenderLatencyP50Ms = r.LatencyP50Ms;
                s.RenderCallP50Ms = dm.RenderP50Ms;
                s.RenderCallP95Ms = dm.RenderP95Ms;
                s.EffectiveFps = dm.EffectiveFps;
                s.BlankScreenFrames = dm.BlankScreenFrames;

                // Overhead = measured render call time (plus any extra impact on algorithm loop P50)
                double endToEndDelta = Math.Max(0.0, r.LatencyP50Ms - h.LatencyP50Ms);
                s.RenderOverheadMs = dm.RenderP50Ms > 0 ? dm.RenderP50Ms : endToEndDelta;
                s.RenderOverheadPct = h.LatencyP50Ms > 0.01 ? (s.RenderOverheadMs / h.LatencyP50Ms) * 100.0 : 0.0;
            }

            // 1. 渲染稳定性
            bool hardFail = h == null || r == null
                || r.FinalState.Equals("Failed", StringComparison.OrdinalIgnoreCase)
                || r.FinalState.Equals("WatchdogKilled", StringComparison.OrdinalIgnoreCase)
                || h.FinalState.Equals("Failed", StringComparison.OrdinalIgnoreCase)
                || h.FinalState.Equals("WatchdogKilled", StringComparison.OrdinalIgnoreCase)
                || r.ExceptionRuns > h.ExceptionRuns
                || dm.RenderErrorCount > 0;

            if (hardFail)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "渲染稳定性",
                    Status = VerdictStatus.Red,
                    Reason = $"开启显示后出现异常或崩溃（渲染错误={dm.RenderErrorCount}，异常轮={r?.ExceptionRuns ?? 0}，终态={r?.FinalState ?? "缺失"}）。",
                    Evidence = $"Headless={h?.TotalRuns ?? 0}轮({h?.FinalState}), Render={r?.TotalRuns ?? 0}轮({r?.FinalState})"
                });
            }
            else if (dm.TotalRenderedFrames == 0)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "渲染稳定性",
                    Status = VerdictStatus.Red,
                    Reason = "显示控件未成功渲染任何帧。",
                    Evidence = $"Renderer={dm.RendererName}"
                });
            }
            else if (dm.BlankScreenFrames > 0)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "渲染稳定性",
                    Status = VerdictStatus.Red,
                    Reason = $"检测到 {dm.BlankScreenFrames} 帧白屏/黑屏或纯色空白画面（首帧={dm.FirstFrameCheck?.Classification ?? "未知"}，末帧={dm.LastFrameCheck?.Classification ?? "未知"}）。",
                    Evidence = $"RenderedFrames={dm.TotalRenderedFrames}, BlankFrames={dm.BlankScreenFrames}"
                });
            }
            else
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "渲染稳定性",
                    Status = VerdictStatus.Green,
                    Reason = $"连续渲染 {dm.TotalRenderedFrames:N0} 帧无崩溃、无异常、无白屏/黑屏（DPI={dm.DpiScalePct}%）。",
                    Evidence = $"Renderer={dm.RendererName}, Canvas={dm.CanvasWidth}x{dm.CanvasHeight}"
                });
            }

            // 2. 显示资源泄漏 (M7-R)
            bool gdiLeak = s.ExtraGdiDelta > data.MaxAllowedGdiDelta || s.RenderGdiDelta > data.MaxAllowedGdiDelta * 2;
            bool userLeak = s.ExtraUserDelta > data.MaxAllowedUserDelta || s.RenderUserDelta > data.MaxAllowedUserDelta * 2;
            bool memLeak = s.SlopeComparable && s.ExtraMemorySlopeMiBPerHour > data.AllowedExtraSlopeMiBPerHour
                && (r.HacCiLowMiBPerHour > h.HacCiHighMiBPerHour || r.HacCiLowMiBPerHour > data.AllowedExtraSlopeMiBPerHour);

            if (gdiLeak || userLeak)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "显示资源泄漏",
                    Status = VerdictStatus.Red,
                    Reason = $"开启显示后窗口句柄对象持续增长：GDI 净增 {s.RenderGdiDelta:+0;-0;0}（对照净差 {s.ExtraGdiDelta:+0;-0;0}，限值 {data.MaxAllowedGdiDelta}），USER 净增 {s.RenderUserDelta:+0;-0;0}（对照净差 {s.ExtraUserDelta:+0;-0;0}，限值 {data.MaxAllowedUserDelta}）。",
                    Evidence = $"GDI: {data.RenderGdiStart}->{data.RenderGdiEnd} (Headless {data.HeadlessGdiStart}->{data.HeadlessGdiEnd}); USER: {data.RenderUserStart}->{data.RenderUserEnd}"
                });
            }
            else if (memLeak)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "显示资源泄漏",
                    Status = VerdictStatus.Yellow,
                    Reason = $"开启显示引入额外内存增长 {s.ExtraMemorySlopeMiBPerHour:+0.00;-0.00} MiB/时（显示组 {s.RenderSlopeMiBPerHour:+0.00;-0.00} vs 无显示组 {s.HeadlessSlopeMiBPerHour:+0.00;-0.00} MiB/时，允许 {data.AllowedExtraSlopeMiBPerHour:F1} MiB/时）。",
                    Evidence = $"Render CI=[{r.HacCiLowMiBPerHour:F2},{r.HacCiHighMiBPerHour:F2}], Headless CI=[{h.HacCiLowMiBPerHour:F2},{h.HacCiHighMiBPerHour:F2}]"
                });
            }
            else if (!s.SlopeComparable)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "显示资源泄漏",
                    Status = VerdictStatus.NotEvaluated,
                    Reason = $"GDI（{s.RenderGdiDelta:+0;-0;0}）与 USER（{s.RenderUserDelta:+0;-0;0}）在预算内，但运行时长较短，内存斜率差未评价（建议每组 ≥ 30 分钟）。",
                    Evidence = $"GDI={data.RenderGdiStart}->{data.RenderGdiEnd}, USER={data.RenderUserStart}->{data.RenderUserEnd}, Handles={data.RenderHandleStart}->{data.RenderHandleEnd}"
                });
            }
            else
            {
                string gpuNote = s.RenderGpuDeltaMb.HasValue ? $"，显存变化 {s.RenderGpuDeltaMb.Value:+0.0;-0.0;0.0} MiB" : "";
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "显示资源泄漏",
                    Status = VerdictStatus.Green,
                    Reason = $"显示对照无额外内存泄漏（斜率差 {s.ExtraMemorySlopeMiBPerHour:+0.00;-0.00} MiB/时），GDI 变化 {s.RenderGdiDelta:+0;-0;0}、USER 变化 {s.RenderUserDelta:+0;-0;0}{gpuNote}。",
                    Evidence = $"HeadlessSlope={s.HeadlessSlopeMiBPerHour:F2}, RenderSlope={s.RenderSlopeMiBPerHour:F2}"
                });
            }

            // 3. 渲染耗时与帧率 (M7-P)
            bool overheadExceeded = data.MaxAllowedRenderOverheadMs > 0 && s.RenderOverheadMs > data.MaxAllowedRenderOverheadMs;
            bool fpsTooLow = data.MinRequiredFps > 0 && s.EffectiveFps > 0 && s.EffectiveFps < data.MinRequiredFps;
            if (overheadExceeded || fpsTooLow)
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "渲染耗时与帧率",
                    Status = VerdictStatus.Yellow,
                    Reason = $"单帧渲染中位耗时 {s.RenderCallP50Ms:F2} ms（P95 {s.RenderCallP95Ms:F2} ms，相对算法开销 +{s.RenderOverheadPct:F1}%），有效刷新率 {s.EffectiveFps:F1} FPS，超出预算（限值 {data.MaxAllowedRenderOverheadMs:F0} ms" + (data.MinRequiredFps > 0 ? $" / ≥{data.MinRequiredFps:F1} FPS" : "") + "）。",
                    Evidence = $"HeadlessP50={s.HeadlessLatencyP50Ms:F2}ms, RenderAlgoP50={s.RenderLatencyP50Ms:F2}ms, RenderCallP50={s.RenderCallP50Ms:F2}ms"
                });
            }
            else
            {
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "渲染耗时与帧率",
                    Status = VerdictStatus.Green,
                    Reason = $"单帧渲染中位耗时 {s.RenderCallP50Ms:F2} ms（P95 {s.RenderCallP95Ms:F2} ms，占算法耗时 {s.RenderOverheadPct:F1}%），有效刷新率 {s.EffectiveFps:F1} FPS。",
                    Evidence = $"HeadlessP50={s.HeadlessLatencyP50Ms:F2}ms, RenderAlgoP50={s.RenderLatencyP50Ms:F2}ms"
                });
            }

            // 4. 叠加图形比对 (M7-F)
            bool inputsRotated = r != null && r.TotalScalarChanges > 0;
            if (dm.BaselineDiff != null)
            {
                if (!dm.BaselineDiff.Comparable || !dm.BaselineDiff.Passed)
                {
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "叠加图形比对",
                        Status = VerdictStatus.Red,
                        Reason = "与已审核渲染基准图存在明显偏差：" + dm.BaselineDiff.Note,
                        Evidence = $"MAE={dm.BaselineDiff.MeanAbsDiff:F2}, MaxDiff={dm.BaselineDiff.MaxChannelDiff}, Mismatch={dm.BaselineDiff.MismatchPixelPct:F3}%"
                    });
                }
                else if (!inputsRotated && dm.FirstLastDiff != null && dm.FirstLastDiff.Comparable && !dm.FirstLastDiff.Passed)
                {
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "叠加图形比对",
                        Status = VerdictStatus.Red,
                        Reason = "首帧与末帧渲染画面发生漂移：" + dm.FirstLastDiff.Note,
                        Evidence = $"FirstLastMismatch={dm.FirstLastDiff.MismatchPixelPct:F3}%"
                    });
                }
                else
                {
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "叠加图形比对",
                        Status = VerdictStatus.Green,
                        Reason = "渲染画面与已审核基准图一致。" + dm.BaselineDiff.Note,
                        Evidence = $"MAE={dm.BaselineDiff.MeanAbsDiff:F2}, Mismatch={dm.BaselineDiff.MismatchPixelPct:F3}%"
                    });
                }
            }
            else if (dm.FirstLastDiff != null && dm.FirstLastDiff.Comparable)
            {
                if (!inputsRotated && !dm.FirstLastDiff.Passed)
                {
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "叠加图形比对",
                        Status = VerdictStatus.Red,
                        Reason = "固定输入长跑期间首帧与末帧渲染叠加画面发生漂移：" + dm.FirstLastDiff.Note,
                        Evidence = $"FirstLastMismatch={dm.FirstLastDiff.MismatchPixelPct:F3}%"
                    });
                }
                else
                {
                    s.AwaitsBaselineApproval = !string.IsNullOrEmpty(dm.FirstSnapshotPath);
                    s.Verdicts.Add(new DimensionVerdict
                    {
                        Dimension = "叠加图形比对",
                        Status = VerdictStatus.NotEvaluated,
                        Reason = inputsRotated
                            ? $"尚无已审核渲染基准图（该工程每轮轮换不同图像，首末帧差异 {dm.FirstLastDiff.MismatchPixelPct:F2}% 属输入切换）。核对首帧快照后可运行 approve-display 设为基准。"
                            : $"尚无已审核渲染基准图（首末帧一致，差异 {dm.FirstLastDiff.MismatchPixelPct:F3}%）。核对快照后可运行 approve-display 设为基准。",
                        Evidence = $"FirstLastMAE={dm.FirstLastDiff.MeanAbsDiff:F2}"
                    });
                }
            }
            else
            {
                s.AwaitsBaselineApproval = !string.IsNullOrEmpty(dm.FirstSnapshotPath);
                s.Verdicts.Add(new DimensionVerdict
                {
                    Dimension = "叠加图形比对",
                    Status = VerdictStatus.NotEvaluated,
                    Reason = string.IsNullOrEmpty(dm.FirstSnapshotPath)
                        ? "未捕获到可比对的渲染快照（工程可能未产出可显示图像）。"
                        : "已保存渲染快照，尚无已审核基准图。请核对快照后确认为基准。",
                    Evidence = $"Snapshot={dm.FirstSnapshotPath}"
                });
            }

            // Overall verdict & exit code
            bool anyRed = s.Verdicts.Any(v => v.Status == VerdictStatus.Red);
            bool anyYellow = s.Verdicts.Any(v => v.Status == VerdictStatus.Yellow || v.Status == VerdictStatus.Inconclusive);
            bool anyUnEval = s.Verdicts.Any(v => v.Status == VerdictStatus.NotEvaluated);

            if (data.Stopped)
            {
                s.OverallStatus = VerdictStatus.NotEvaluated;
                s.OverallHeadline = "显示对照测试中途停止";
                s.RecommendedExitCode = ExitCodes.UserAborted;
            }
            else if (anyRed)
            {
                s.OverallStatus = VerdictStatus.Red;
                var firstRed = s.Verdicts.First(v => v.Status == VerdictStatus.Red);
                s.OverallHeadline = $"{firstRed.Dimension}异常";
                s.RecommendedExitCode = ExitCodes.Fail;
            }
            else if (anyYellow)
            {
                s.OverallStatus = VerdictStatus.Yellow;
                var firstWarn = s.Verdicts.First(v => v.Status == VerdictStatus.Yellow || v.Status == VerdictStatus.Inconclusive);
                s.OverallHeadline = $"{firstWarn.Dimension}需要关注";
                s.RecommendedExitCode = ExitCodes.Warn;
            }
            else if (anyUnEval)
            {
                s.OverallStatus = VerdictStatus.NotEvaluated;
                s.OverallHeadline = "已测项全部正常，另有部分维度未评价";
                s.RecommendedExitCode = ExitCodes.Pass;
            }
            else
            {
                s.OverallStatus = VerdictStatus.Green;
                s.OverallHeadline = "显示对照全部通过";
                s.RecommendedExitCode = ExitCodes.Pass;
            }

            return s;
        }

        public static AnalysisSummary ToAnalysisSummary(DisplayAbRunData data, DisplayAbSummary ab, string runDir)
        {
            return new AnalysisSummary
            {
                GeneratedUtc = DateTime.UtcNow.ToString("o"),
                RunDir = runDir,
                Mode = "display-ab",
                IsFormalAcceptanceEligible = false,
                RecommendedExitCode = ab.RecommendedExitCode,
                TotalRuns = (data.HeadlessSummary?.TotalRuns ?? 0) + (data.RenderSummary?.TotalRuns ?? 0),
                ValidRuns = (data.HeadlessSummary?.ValidRuns ?? 0) + (data.RenderSummary?.ValidRuns ?? 0),
                ActualDurationSeconds = (data.HeadlessSummary?.ActualDurationSeconds ?? 0) + (data.RenderSummary?.ActualDurationSeconds ?? 0),
                FinalState = data.Stopped ? "Aborted" : "Completed",
                HacSlopeMiBPerHour = ab.ExtraMemorySlopeMiBPerHour,
                LatencyP50Ms = ab.RenderCallP50Ms,
                LatencyP95Ms = ab.RenderCallP95Ms,
                DisplayMetrics = data.DisplayMetrics,
                Verdicts = ab.Verdicts,
                OverallStatus = ab.OverallStatus,
                OverallHeadline = ab.OverallHeadline,
                NextSteps = ab.NextSteps
            };
        }
    }
}
