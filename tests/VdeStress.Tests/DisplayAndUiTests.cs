using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VdeStress.Analyzer;
using VdeStress.Common;
using Xunit;

namespace VdeStress.Tests
{
    public class DisplayAndUiTests
    {
        private static byte[] MakePatternRgba(int w, int h, int shiftX = 0)
        {
            byte[] buf = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int o = (y * w + x) * 4;
                    bool box = x >= 20 + shiftX && x < 50 + shiftX && y >= 20 && y < 50;
                    buf[o] = box ? (byte)30 : (byte)20;
                    buf[o + 1] = box ? (byte)220 : (byte)25;
                    buf[o + 2] = box ? (byte)50 : (byte)35;
                    buf[o + 3] = 255;
                }
            }
            return buf;
        }

        [Fact]
        public void ImageDiff_identical_and_shifted_overlays_detected()
        {
            var baseImg = MakePatternRgba(80, 60, shiftX: 0);
            var sameImg = MakePatternRgba(80, 60, shiftX: 0);
            var shiftImg = MakePatternRgba(80, 60, shiftX: 6);

            var ok = ImageDiffMath.CompareRgba(baseImg, 80, 60, sameImg, 80, 60, 8, 1.0, out var diffOk);
            Assert.True(ok.Comparable);
            Assert.True(ok.Passed);
            Assert.Equal(0, ok.MismatchPixels);
            Assert.NotNull(diffOk);

            var bad = ImageDiffMath.CompareRgba(baseImg, 80, 60, shiftImg, 80, 60, 8, 1.0, out var diffBad);
            Assert.True(bad.Comparable);
            Assert.False(bad.Passed);
            Assert.True(bad.MismatchPixels > 200);
            Assert.True(bad.MaxChannelDiff > 150);
            Assert.NotNull(diffBad);
        }

        [Fact]
        public void BlankScreen_detects_white_black_and_normal_frames()
        {
            var normal = MakePatternRgba(80, 60);
            var nChk = ImageDiffMath.AnalyzeBlankScreen(normal, 80, 60);
            Assert.False(nChk.IsBlank);
            Assert.Equal("Normal", nChk.Classification);

            byte[] white = Enumerable.Repeat((byte)255, 80 * 60 * 4).ToArray();
            var wChk = ImageDiffMath.AnalyzeBlankScreen(white, 80, 60);
            Assert.True(wChk.IsBlank);
            Assert.Equal("WhiteScreen", wChk.Classification);

            byte[] black = new byte[80 * 60 * 4];
            var bChk = ImageDiffMath.AnalyzeBlankScreen(black, 80, 60);
            Assert.True(bChk.IsBlank);
            Assert.Equal("BlackScreen", bChk.Classification);
        }

        [Fact]
        public void DisplayAbJudge_catches_gdi_leak_blank_screen_and_overlay_drift()
        {
            var data = new DisplayAbRunData
            {
                Label = "TestDisplay",
                HeadlessSummary = new AnalysisSummary { TotalRuns = 100, ValidRuns = 100, FinalState = "Completed", LatencyP50Ms = 20, TrendEvaluated = true, HacSlopeMiBPerHour = 0.1, HacCiLowMiBPerHour = -0.2, HacCiHighMiBPerHour = 0.4 },
                RenderSummary = new AnalysisSummary { TotalRuns = 100, ValidRuns = 100, FinalState = "Completed", LatencyP50Ms = 22, TrendEvaluated = true, HacSlopeMiBPerHour = 0.2, HacCiLowMiBPerHour = -0.1, HacCiHighMiBPerHour = 0.5 },
                DisplayMetrics = new DisplayRunMetrics
                {
                    Enabled = true,
                    RendererName = "Mock",
                    TotalRenderedFrames = 100,
                    RenderP50Ms = 3.5,
                    RenderP95Ms = 6.0,
                    EffectiveFps = 40.0,
                    BlankScreenFrames = 0,
                    BaselineDiff = new ImageDiffResult { Comparable = true, Passed = true, MismatchPixelPct = 0.0, MeanAbsDiff = 0.0 }
                },
                HeadlessGdiStart = 40, HeadlessGdiEnd = 40,
                RenderGdiStart = 45, RenderGdiEnd = 48,
                HeadlessUserStart = 20, HeadlessUserEnd = 20,
                RenderUserStart = 25, RenderUserEnd = 26,
                MaxAllowedGdiDelta = 40,
                MaxAllowedUserDelta = 40,
                MaxAllowedRenderOverheadMs = 50
            };

            var pass = DisplayAbJudge.Evaluate(data);
            Assert.Equal(VerdictStatus.Green, pass.OverallStatus);
            Assert.Equal(ExitCodes.Pass, pass.RecommendedExitCode);

            // Inject GDI leak + overlay pixel mismatch
            data.RenderGdiEnd = 160;
            data.DisplayMetrics.BaselineDiff.Passed = false;
            data.DisplayMetrics.BaselineDiff.MismatchPixelPct = 4.2;
            var fail = DisplayAbJudge.Evaluate(data);
            Assert.Equal(VerdictStatus.Red, fail.OverallStatus);
            Assert.Equal(ExitCodes.Fail, fail.RecommendedExitCode);
            Assert.Contains(fail.Verdicts, v => v.Dimension == "显示资源泄漏" && v.Status == VerdictStatus.Red);
            Assert.Contains(fail.Verdicts, v => v.Dimension == "叠加图形比对" && v.Status == VerdictStatus.Red);

            string html = DisplayAbReport.Build(data, fail, Path.GetTempPath());
            Assert.Contains("显示对照报告（M7）", html);
            Assert.Contains("A/B 对照明细", html);
        }

        [Fact]
        public void UiTestJudge_catches_hang_and_editor_window_leak()
        {
            var run = new UiTestRunData
            {
                Scenario = new UiScenarioSpec { Name = "EditorTest", Kind = "editor-cycle", MaxP95PingMs = 200, MaxSinglePingMs = 2000, AllowedMiBPerCycle = 0.5, AllowedGdiPerCycle = 1.0, MaxAllowedWindowObjectsDelta = 2 },
                TargetExe = "InsWorks.VDE.exe",
                TargetPid = 1234,
                MasterUnchanged = true,
                Steps = { new UiStepResult { Index = 1, Action = "editor-cycle", Target = "ToolsTolbSettings", Passed = true } }
            };

            for (int i = 1; i <= 10; i++)
            {
                run.Pings.Add(new UiPingSample { Sample = i, ElapsedSeconds = i, PingMs = 8.0 + (i % 3), Alive = true });
                run.EditorCycles.Add(new UiEditorCycleSample
                {
                    Cycle = i, EditorName = "ToolsTolbSettings", OpenSucceeded = true, CloseSucceeded = true,
                    OpenMs = 45, CloseMs = 20,
                    PrivateBytes = (100L + i * 2L) * 1024 * 1024, // +2 MiB per cycle leak!
                    GdiObjects = 60 + i * 5,
                    UserObjects = 30
                });
            }
            run.WindowObjectDiffs.Add(new UiWindowObjectDiff { TypeName = "VdeStress.MockUi.EditorDialogWindow", BaselineCount = 0, EndCount = 10, DeltaCount = 10 });

            var sum = UiTestJudge.Evaluate(run);
            Assert.Equal(VerdictStatus.Red, sum.OverallStatus);
            Assert.Equal(ExitCodes.Fail, sum.RecommendedExitCode);
            Assert.Contains(sum.Verdicts, v => v.Dimension == "UI 线程响应" && v.Status == VerdictStatus.Green);
            Assert.Contains(sum.Verdicts, v => v.Dimension == "编辑窗泄漏" && v.Status == VerdictStatus.Red);

            // Inject a 2500ms UI hang -> UI 线程响应 becomes Red
            run.Pings.Add(new UiPingSample { Sample = 11, ElapsedSeconds = 11, PingMs = 2500, TimedOut = true, Hung = true, Alive = true });
            var hungSum = UiTestJudge.Evaluate(run);
            Assert.Contains(hungSum.Verdicts, v => v.Dimension == "UI 线程响应" && v.Status == VerdictStatus.Red);

            string html = UiTestReport.Build(run, hungSum, Path.GetTempPath());
            Assert.Contains("桌面 UI 测试报告（M8）", html);
            Assert.Contains("EditorDialogWindow", html);
        }

        [Fact]
        public void QueueTask_builds_valid_cli_args_for_display_ab_and_ui_test()
        {
            var opts = new RunOptions { VdeRoot = @"C:\VDE", OutputRoot = @"D:\runs", SampleMs = 1000, AllowedGrowthMiBPerHour = 1.0 };
            var m7 = new RunTask { Id = "a", ProjectPath = @"D:\a.tolb", Mode = "display-ab", DurationSeconds = 300, WarmupSeconds = 30, WindowSeconds = 30 };
            var m8 = new RunTask { Id = "b", ProjectPath = @"D:\a.tolb", Mode = "ui-test", UiScenario = "editor-cycle", UiCycles = 50, DurationSeconds = 300, WarmupSeconds = 30, WindowSeconds = 30 };

            Assert.StartsWith("display-ab --target vde", m7.Arguments(opts));
            Assert.Contains("--duration 300", m7.Arguments(opts));
            Assert.StartsWith("ui-test --target vde", m8.Arguments(opts));
            Assert.Contains("--scenario \"editor-cycle\"", m8.Arguments(opts));
            Assert.Contains("--cycles 50", m8.Arguments(opts));

            var swAll = new RunTask { Id = "c", ProjectPath = @"D:\a.tolb", Mode = "editor-sweep", SweepScope = "all-tools", SweepRepeat = 2 };
            string swArgs = swAll.Arguments(opts);
            Assert.StartsWith("editor-sweep --target vde", swArgs);
            Assert.Contains("--scope \"all-tools\"", swArgs);
            Assert.Contains("--repeat 2", swArgs);
            Assert.DoesNotContain("--project", swArgs);

            var swProj = new RunTask { Id = "d", ProjectPath = @"D:\a.tolb", Mode = "editor-sweep", SweepScope = "project", SweepRepeat = 1 };
            Assert.Contains("--project \"D:\\a.tolb\"", swProj.Arguments(opts));
        }

        [Fact]
        public void EditorSweepJudge_evaluates_pass_failure_gdi_and_window_leaks_and_renders_report()
        {
            var clean = new EditorSweepRunData
            {
                Spec = new EditorSweepSpec { Name = "CleanSweep", Scope = "project", MaxAllowedGdiDelta = 40, MaxAllowedWindowObjectsDelta = 3 },
                TargetKind = "mock",
                VdeVersion = "Mock 1.0",
                AllMastersUnchanged = true,
                ClrMdStatus = "ClrMD 窗口比对完成（跟踪 1 类窗口/编辑窗，净增 +0）",
                Items =
                {
                    new EditorSweepItemResult { Index = 1, Kind = "Project", Name = "Demo.tolb", ToolType = "InsToolBlock", Passed = true, RunsExecuted = 3, RunsAccepted = 3, ParamTabsVisited = 2, ParamTabsTotal = 2, RecordsVisited = 2, RecordsTotal = 2, ElapsedMs = 120, PrivateBytesBefore = 100L * 1024 * 1024, PrivateBytesAfter = 105L * 1024 * 1024, GdiBefore = 40, GdiAfter = 42, UserBefore = 20, UserAfter = 21, HandlesBefore = 200, HandlesAfter = 204 },
                    new EditorSweepItemResult { Index = 2, Kind = "ChildTool", Name = "BlobTool1", ToolType = "InsBlobTool", ParentPath = "Demo.tolb", Depth = 1, Passed = true, RunsExecuted = 1, RunsAccepted = 1, ParamTabsVisited = 3, ParamTabsTotal = 3, RecordsVisited = 3, RecordsTotal = 3, ElapsedMs = 85, PrivateBytesBefore = 105L * 1024 * 1024, PrivateBytesAfter = 106L * 1024 * 1024, GdiBefore = 42, GdiAfter = 43, UserBefore = 21, UserAfter = 21, HandlesBefore = 204, HandlesAfter = 205 }
                },
                Pings = { new UiPingSample { Sample = 1, ElapsedSeconds = 1, PingMs = 4.5, Alive = true } }
            };

            var ok = EditorSweepJudge.Evaluate(clean);
            Assert.Equal(VerdictStatus.Green, ok.OverallStatus);
            Assert.Equal(ExitCodes.Pass, ok.RecommendedExitCode);
            Assert.Equal(2, ok.ItemsPassed);
            Assert.Equal(5, ok.TotalParamTabsVisited);
            Assert.Equal(5, ok.TotalRecordsVisited);

            // Inject item failure + GDI leak + ClrMD surviving Window objects
            clean.Items[1].Passed = false;
            clean.Items[1].Error = "SwitchParamTab(2) 抛出 NullReferenceException";
            clean.Items[1].GdiAfter = 160;
            clean.WindowObjectDiffs.Add(new UiWindowObjectDiff { TypeName = "VdeStress.EditorHost.MockToolEditorWindow", BaselineCount = 0, EndCount = 6, DeltaCount = 6 });

            var fail = EditorSweepJudge.Evaluate(clean);
            Assert.Equal(VerdictStatus.Red, fail.OverallStatus);
            Assert.Equal(ExitCodes.Fail, fail.RecommendedExitCode);
            Assert.Contains(fail.Verdicts, v => v.Dimension == "编辑器巡检通过率" && v.Status == VerdictStatus.Red);
            Assert.Contains(fail.Verdicts, v => v.Dimension == "编辑器内存与句柄泄漏" && v.Status == VerdictStatus.Red);
            Assert.Contains(fail.Verdicts, v => v.Dimension == "托管窗口对象残留" && v.Status == VerdictStatus.Red);

            string html = EditorSweepReport.Build(clean, fail, Path.GetTempPath());
            Assert.Contains("编辑器巡检报告", html);
            Assert.Contains("VDE 进程内编辑器深度巡检", html);
            Assert.Contains("MockToolEditorWindow", html);
            Assert.Contains("BlobTool1", html);
        }
    }
}
