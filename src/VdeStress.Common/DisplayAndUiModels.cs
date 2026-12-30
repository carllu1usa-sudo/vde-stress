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
}
