using System;
using System.Collections.Generic;
using System.IO;

namespace VdeStress.Common
{
    // =========================================================================
    // M7: 结果记录与图像显示 (Rendered Display & A/B Comparison)
    // =========================================================================

    public class ImageDiffResult
    {
        public bool Comparable { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int BaselineWidth { get; set; }
        public int BaselineHeight { get; set; }
        public double MeanAbsDiff { get; set; }
        public int MaxChannelDiff { get; set; }
        public int ChannelToleranceUsed { get; set; }
        public double MismatchPixelPct { get; set; }
        public double MaxAllowedMismatchPct { get; set; }
        public int MismatchPixels { get; set; }
        public int TotalPixels { get; set; }
        public bool Passed { get; set; }
        public string BaselinePath { get; set; } = "";
        public string ActualPath { get; set; } = "";
        public string DiffImagePath { get; set; } = "";
        public string Note { get; set; } = "";
    }

    public class BlankScreenCheck
    {
        public bool IsBlank { get; set; }
        public double MeanLuminance { get; set; }
        public double NonUniformRatio { get; set; }
        public string Classification { get; set; } = ""; // Normal | WhiteScreen | BlackScreen | SolidColor
    }

    public class DisplayRunMetrics
    {
        public const string FileName = "display-metrics.json";
        public bool Enabled { get; set; }
        public string RendererName { get; set; } = "";
        public int DpiScalePct { get; set; } = 100;
        public int CanvasWidth { get; set; }
        public int CanvasHeight { get; set; }
        public int TotalRenderedFrames { get; set; }
        public int RenderErrorCount { get; set; }
        public int BlankScreenFrames { get; set; }
        public double RenderP50Ms { get; set; }
        public double RenderP95Ms { get; set; }
        public double RenderMeanMs { get; set; }
        public double RenderMaxMs { get; set; }
        public double EffectiveFps { get; set; }
        public List<string> RecordNames { get; set; } = new List<string>();
        public string FirstSnapshotPath { get; set; } = "";
        public string LastSnapshotPath { get; set; } = "";
        public string BaselineSnapshotPath { get; set; } = "";
        public string DiffImagePath { get; set; } = "";
        public BlankScreenCheck FirstFrameCheck { get; set; }
        public BlankScreenCheck LastFrameCheck { get; set; }
        public ImageDiffResult FirstLastDiff { get; set; }
        public ImageDiffResult BaselineDiff { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public class DisplayAbRunData
    {
        public const string FileName = "display-ab.json";
        public string SchemaVersion { get; set; } = "1.0";
        public string Label { get; set; } = "";
        public string TargetKind { get; set; } = "";
        public string ProjectPath { get; set; } = "";
        public string VdeVersion { get; set; } = "";
        public string StartedUtc { get; set; } = "";
        public string EndedUtc { get; set; } = "";
        public bool Stopped { get; set; }
        public string HeadlessRunDir { get; set; } = "";
        public string RenderRunDir { get; set; } = "";
        public string BaselineImagePath { get; set; } = "";
        public double AllowedExtraSlopeMiBPerHour { get; set; } = 1.0;
        public int MaxAllowedGdiDelta { get; set; } = 50;
        public int MaxAllowedUserDelta { get; set; } = 50;
        public double MaxAllowedRenderOverheadMs { get; set; } = 150.0;
        public double MinRequiredFps { get; set; } = 0.0;
        public int PixelChannelTolerance { get; set; } = 8;
        public double MaxMismatchPixelPct { get; set; } = 1.0;
        public AnalysisSummary HeadlessSummary { get; set; }
        public AnalysisSummary RenderSummary { get; set; }
        public DisplayRunMetrics DisplayMetrics { get; set; }
        public int HeadlessGdiStart { get; set; }
        public int HeadlessGdiEnd { get; set; }
        public int HeadlessUserStart { get; set; }
        public int HeadlessUserEnd { get; set; }
        public int HeadlessHandleStart { get; set; }
        public int HeadlessHandleEnd { get; set; }
        public int RenderGdiStart { get; set; }
        public int RenderGdiEnd { get; set; }
        public int RenderUserStart { get; set; }
        public int RenderUserEnd { get; set; }
        public int RenderHandleStart { get; set; }
        public int RenderHandleEnd { get; set; }
        public double? RenderGpuStartMb { get; set; }
        public double? RenderGpuEndMb { get; set; }
    }

    public class DisplayAbSummary
    {
        public string OverallStatus { get; set; } = VerdictStatus.NotEvaluated;
        public string OverallHeadline { get; set; } = "";
        public int RecommendedExitCode { get; set; }
        public double HeadlessSlopeMiBPerHour { get; set; }
        public double RenderSlopeMiBPerHour { get; set; }
        public double ExtraMemorySlopeMiBPerHour { get; set; }
        public bool SlopeComparable { get; set; }
        public int HeadlessGdiDelta { get; set; }
        public int RenderGdiDelta { get; set; }
        public int ExtraGdiDelta { get; set; }
        public int HeadlessUserDelta { get; set; }
        public int RenderUserDelta { get; set; }
        public int ExtraUserDelta { get; set; }
        public int HeadlessHandleDelta { get; set; }
        public int RenderHandleDelta { get; set; }
        public int ExtraHandleDelta { get; set; }
        public double? RenderGpuDeltaMb { get; set; }
        public double HeadlessLatencyP50Ms { get; set; }
        public double RenderLatencyP50Ms { get; set; }
        public double RenderOverheadMs { get; set; }
        public double RenderOverheadPct { get; set; }
        public double RenderCallP50Ms { get; set; }
        public double RenderCallP95Ms { get; set; }
        public double EffectiveFps { get; set; }
        public int BlankScreenFrames { get; set; }
        public bool AwaitsBaselineApproval { get; set; }
        public List<DimensionVerdict> Verdicts { get; set; } = new List<DimensionVerdict>();
        public List<NextStep> NextSteps { get; set; } = new List<NextStep>();
    }

    public static class DisplayAbFiles
    {
        public static string Data(string runDir) => Path.Combine(runDir, "display", DisplayAbRunData.FileName);
        public static string BaselineDir(string projectPath)
        {
            if (string.IsNullOrWhiteSpace(projectPath) || projectPath.StartsWith("mock", StringComparison.OrdinalIgnoreCase))
                return "";
            string full = Path.GetFullPath(projectPath);
            string dir = Path.GetDirectoryName(full) ?? ".";
            string name = Path.GetFileNameWithoutExtension(full);
            return Path.Combine(dir, name + ".display-baseline");
        }
        public static string BaselinePng(string baselineDir) => Path.Combine(baselineDir, "baseline.png");
    }

    // =========================================================================
    // M8: 桌面主程序与编辑窗 (FlaUI.UIA3 Desktop Automation & UI Probe)
    // =========================================================================

    public class UiStepAction
    {
        /// <summary>
        /// wait-window | click | double-click | toggle | type | hotkey | assert-text |
        /// open-dialog | close-dialog | close-window | sleep | screenshot | run-once
        /// </summary>
        public string Action { get; set; } = "";
        public string AutomationId { get; set; } = "";
        public string Name { get; set; } = "";
        public string ControlType { get; set; } = "";
        public string Text { get; set; } = "";
        public string Keys { get; set; } = "";
        public string Expected { get; set; } = "";
        public int TimeoutMs { get; set; } = 15000;
        public int DelayAfterMs { get; set; } = 250;
        public bool Optional { get; set; }
        public string Note { get; set; } = "";
    }

    public class UiScenarioSpec
    {
        public string SchemaVersion { get; set; } = "1.0";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        /// <summary>smoke | live-run | editor-cycle | interrupt | attach | custom</summary>
        public string Kind { get; set; } = "smoke";
        public string TargetKind { get; set; } = "vde"; // vde | mock
        public string TargetExe { get; set; } = "";
        public string ExtraArgs { get; set; } = "";
        public string ProjectPath { get; set; } = "";
        public int AttachPid { get; set; }
        public string AttachProcessName { get; set; } = "";
        public int Cycles { get; set; } = 20;
        public int DurationSeconds { get; set; } = 300;
        public int WarmupSeconds { get; set; } = 30;
        public int WindowSeconds { get; set; } = 60;
        public int SampleIntervalMs { get; set; } = 1000;
        public int PingIntervalMs { get; set; } = 1000;
        public double StutterThresholdMs { get; set; } = 200.0;
        public double HangThresholdMs { get; set; } = 2000.0;
        public double MaxP95PingMs { get; set; } = 200.0;
        public double MaxSinglePingMs { get; set; } = 2000.0;
        public double AllowedGrowthMiBPerHour { get; set; } = 1.0;
        public double AllowedMiBPerCycle { get; set; } = 1.0;
        public double AllowedGdiPerCycle { get; set; } = 2.0;
        public double AllowedUserPerCycle { get; set; } = 2.0;
        public int MaxAllowedGdiDelta { get; set; } = 80;
        public int MaxAllowedUserDelta { get; set; } = 80;
        public int MaxAllowedWindowObjectsDelta { get; set; } = 2;
        public int LaunchTimeoutSeconds { get; set; } = 90;
        public bool CaptureScreenshots { get; set; } = true;
        public List<string> EditorTriggerIds { get; set; } = new List<string>();
        public List<UiStepAction> Steps { get; set; } = new List<UiStepAction>();
    }

    public class UiStepResult
    {
        public int Index { get; set; }
        public string Action { get; set; } = "";
        public string Target { get; set; } = "";
        public bool Passed { get; set; }
        public bool Optional { get; set; }
        public double ElapsedMs { get; set; }
        public string Message { get; set; } = "";
        public string ScreenshotPath { get; set; } = "";
        public string TimestampUtc { get; set; } = "";
    }

    public class UiPingSample
    {
        public int Sample { get; set; }
        public string TsUtc { get; set; } = "";
        public double ElapsedSeconds { get; set; }
        public double PingMs { get; set; }
        public bool TimedOut { get; set; }
        public bool Stutter { get; set; }
        public bool Hung { get; set; }
        public string WindowTitle { get; set; } = "";
        public bool Alive { get; set; }
    }

    public class UiEditorCycleSample
    {
        public int Cycle { get; set; }
        public string TimestampUtc { get; set; } = "";
        public string EditorName { get; set; } = "";
        public double OpenMs { get; set; }
        public double CloseMs { get; set; }
        public bool OpenSucceeded { get; set; }
        public bool CloseSucceeded { get; set; }
        public long PrivateBytes { get; set; }
        public long WorkingSetBytes { get; set; }
        public int HandleCount { get; set; }
        public int GdiObjects { get; set; }
        public int UserObjects { get; set; }
        public int ThreadCount { get; set; }
        public string Error { get; set; } = "";
    }

    public class UiWindowObjectDiff
    {
        public string TypeName { get; set; } = "";
        public long BaselineCount { get; set; }
        public long EndCount { get; set; }
        public long DeltaCount { get; set; }
    }

    public class UiTestRunData
    {
        public const string FileName = "ui-test.json";
        public string SchemaVersion { get; set; } = "1.0";
        public UiScenarioSpec Scenario { get; set; } = new UiScenarioSpec();
        public string StartedUtc { get; set; } = "";
        public string EndedUtc { get; set; } = "";
        public double ActualDurationSeconds { get; set; }
        public string TargetKind { get; set; } = "";
        public string TargetExe { get; set; } = "";
        public int TargetPid { get; set; }
        public string VdeVersion { get; set; } = "";
        public string OsVersion { get; set; } = "";
        public int DpiScalePct { get; set; } = 100;
        public string ScreenResolution { get; set; } = "";
        public string ProjectPath { get; set; } = "";
        public string ProjectSha256Before { get; set; } = "";
        public string ProjectSha256After { get; set; } = "";
        public bool MasterUnchanged { get; set; } = true;
        public bool AttachedExternal { get; set; }
        public bool Stopped { get; set; }
        public bool ProcessCrashed { get; set; }
        public int? ProcessExitCode { get; set; }
        public string ProcessExitCodeDecoded { get; set; } = "";
        public string SetupError { get; set; } = "";
        public string ClrMdStatus { get; set; } = "";
        public List<UiStepResult> Steps { get; set; } = new List<UiStepResult>();
        public List<UiPingSample> Pings { get; set; } = new List<UiPingSample>();
        public List<UiEditorCycleSample> EditorCycles { get; set; } = new List<UiEditorCycleSample>();
        public List<UiWindowObjectDiff> WindowObjectDiffs { get; set; } = new List<UiWindowObjectDiff>();
        public List<string> Screenshots { get; set; } = new List<string>();
        public List<string> Notes { get; set; } = new List<string>();
    }

    public class UiTestSummary
    {
        public string OverallStatus { get; set; } = VerdictStatus.NotEvaluated;
        public string OverallHeadline { get; set; } = "";
        public int RecommendedExitCode { get; set; }
        public string ScenarioKind { get; set; } = "";
        public int StepsTotal { get; set; }
        public int StepsPassed { get; set; }
        public int RequiredStepsFailed { get; set; }
        public int PingCount { get; set; }
        public double PingP50Ms { get; set; }
        public double PingP95Ms { get; set; }
        public double PingMaxMs { get; set; }
        public int StutterCount { get; set; }
        public int HangCount { get; set; }
        public int EditorCyclesTotal { get; set; }
        public int EditorCyclesSucceeded { get; set; }
        public double EditorOpenP50Ms { get; set; }
        public double EditorCloseP50Ms { get; set; }
        public double MiBPerCycle { get; set; }
        public double MiBPerCycleCiLow { get; set; }
        public double MiBPerCycleCiHigh { get; set; }
        public double GdiPerCycle { get; set; }
        public double UserPerCycle { get; set; }
        public double PrivateStartMiB { get; set; }
        public double PrivateEndMiB { get; set; }
        public double PrivatePeakMiB { get; set; }
        public int GdiStart { get; set; }
        public int GdiEnd { get; set; }
        public int GdiDelta { get; set; }
        public int UserStart { get; set; }
        public int UserEnd { get; set; }
        public int UserDelta { get; set; }
        public int HandleStart { get; set; }
        public int HandleEnd { get; set; }
        public int HandleDelta { get; set; }
        public long SurvivingWindowObjectsDelta { get; set; }
        public bool MemoryTrendEvaluated { get; set; }
        public double HacSlopeMiBPerHour { get; set; }
        public double HacCiLowMiBPerHour { get; set; }
        public double HacCiHighMiBPerHour { get; set; }
        public List<DimensionVerdict> Verdicts { get; set; } = new List<DimensionVerdict>();
        public List<NextStep> NextSteps { get; set; } = new List<NextStep>();
    }

    public static class UiTestFiles
    {
        public static string Dir(string runDir) => Path.Combine(runDir, "ui");
        public static string Run(string runDir) => Path.Combine(runDir, "ui", UiTestRunData.FileName);
        public static string PingsCsv(string runDir) => Path.Combine(runDir, "ui", "ui-pings.csv");
        public static string CyclesCsv(string runDir) => Path.Combine(runDir, "ui", "editor-cycles.csv");
        public static string ResourcesCsv(string runDir) => Path.Combine(runDir, "ui", "resources.csv");
        public static string ScreenshotsDir(string runDir) => Path.Combine(runDir, "ui", "screenshots");
    }
}
