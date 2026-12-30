using System;
using System.Collections.Generic;
using System.IO;

namespace VdeStress.Common
{
    // =========================================================================
    // VDE 进程内编辑器深度巡检 (Editor Sweep: InsToolEditorAssistant + ClrMD)
    // Integrates InsWorks.TestApp01's full-tool, full-tab, full-record traversal
    // with vde-stress's unattended watchdog, resource sampling, and ClrMD attribution.
    // =========================================================================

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

    public class UiWindowObjectDiff
    {
        public string TypeName { get; set; } = "";
        public long BaselineCount { get; set; }
        public long EndCount { get; set; }
        public long DeltaCount { get; set; }
    }

    public class EditorSweepSpec
    {
        public string SchemaVersion { get; set; } = "1.0";
        public string Name { get; set; } = "";
        /// <summary>all-tools | project | examples | folder</summary>
        public string Scope { get; set; } = "project";
        public string TargetKind { get; set; } = "vde"; // vde | mock
        public string VdeRoot { get; set; } = "";
        public string ProjectPath { get; set; } = ""; // .tolb file (scope=project) or folder (scope=folder)
        public string Filter { get; set; } = "";      // optional case-insensitive substring filter
        public int Limit { get; set; } = 0;           // 0 = unlimited
        public int RunsPerWindow { get; set; } = 3;   // ExecRun() repetitions per opened window (TestApp01 default was 5)
        public int Repeat { get; set; } = 1;          // repeat the whole sweep N times to stress editor open/close leaks
        public int IdleDelayMs { get; set; } = 50;    // WaitDispatcherIdle after PopupEditorWindow / ExecRun
        public int TabDelayMs { get; set; } = 150;    // WaitDispatcherIdle after SwitchParamTab (matches TestApp01 150ms)
        public int RecordDelayMs { get; set; } = 200; // WaitDispatcherIdle after ShowRecordByName (matches TestApp01 200ms)
        public bool TraverseChildren { get; set; } = true; // recurse into child tools of InsToolBlock
        public bool ForceGcBetweenItems { get; set; } = false;
        public int ItemTimeoutSeconds { get; set; } = 180;
        public int TotalTimeoutSeconds { get; set; } = 7200;
        public int SampleIntervalMs { get; set; } = 1000;
        public double MaxP95PingMs { get; set; } = 200.0;
        public double MaxSinglePingMs { get; set; } = 2000.0;
        public double AllowedNetPrivateMiB { get; set; } = 150.0;
        public int MaxAllowedGdiDelta { get; set; } = 80;
        public int MaxAllowedUserDelta { get; set; } = 80;
        public int MaxAllowedWindowObjectsDelta { get; set; } = 3;
        // Mock fault injection options (for verify-mock Case 11)
        public string MockFailToolName { get; set; } = "";
        public bool MockLeakEditorWindow { get; set; } = false;
        public int MockLeakGdiPerTool { get; set; } = 0;
    }

    public class EditorSweepItemResult
    {
        public int Index { get; set; }
        public int PassIndex { get; set; } = 1;
        /// <summary>NewTool | Project | ChildTool</summary>
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public string ToolType { get; set; } = "";
        public string ParentPath { get; set; } = "";
        public int Depth { get; set; }
        public long FileSizeBytes { get; set; }
        public bool Passed { get; set; }
        public int RunsExecuted { get; set; }
        public int RunsAccepted { get; set; }
        public int ParamTabsVisited { get; set; }
        public int ParamTabsTotal { get; set; }
        public int RecordsVisited { get; set; }
        public int RecordsTotal { get; set; }
        public double ElapsedMs { get; set; }
        public long PrivateBytesBefore { get; set; }
        public long PrivateBytesAfter { get; set; }
        public int GdiBefore { get; set; }
        public int GdiAfter { get; set; }
        public int UserBefore { get; set; }
        public int UserAfter { get; set; }
        public int HandlesBefore { get; set; }
        public int HandlesAfter { get; set; }
        public string LastRunResult { get; set; } = "";
        public string LastRunMessage { get; set; } = "";
        public string Error { get; set; } = "";
        public string TimestampUtc { get; set; } = "";
    }

    public class EditorSweepRunData
    {
        public const string FileName = "editor-sweep.json";
        public string SchemaVersion { get; set; } = "1.0";
        public EditorSweepSpec Spec { get; set; } = new EditorSweepSpec();
        public string StartedUtc { get; set; } = "";
        public string EndedUtc { get; set; } = "";
        public double ActualDurationSeconds { get; set; }
        public string TargetKind { get; set; } = "";
        public string VdeVersion { get; set; } = "";
        public string OsVersion { get; set; } = "";
        public int DpiScalePct { get; set; } = 100;
        public int HostPid { get; set; }
        public bool Stopped { get; set; }
        public bool HostCrashed { get; set; }
        public bool HostTimedOut { get; set; }
        public int HostExitCode { get; set; }
        public string HostExitCodeDecoded { get; set; } = "";
        public string SetupError { get; set; } = "";
        public bool AllMastersUnchanged { get; set; } = true;
        public List<ProjectHashManifest> ProjectHashes { get; set; } = new List<ProjectHashManifest>();
        public string ClrMdStatus { get; set; } = "";
        public List<UiWindowObjectDiff> WindowObjectDiffs { get; set; } = new List<UiWindowObjectDiff>();
        // True closed-window post-GC endpoints (captured before first editor opens and after all editors close + GC)
        public long BaselinePrivateBytes { get; set; }
        public long EndPrivateBytes { get; set; }
        public int BaselineGdi { get; set; }
        public int EndGdi { get; set; }
        public int BaselineUser { get; set; }
        public int EndUser { get; set; }
        public int BaselineHandles { get; set; }
        public int EndHandles { get; set; }
        public List<EditorSweepItemResult> Items { get; set; } = new List<EditorSweepItemResult>();
        public List<UiPingSample> Pings { get; set; } = new List<UiPingSample>();
        public List<string> Notes { get; set; } = new List<string>();
    }

    public class EditorSweepSummary
    {
        public string OverallStatus { get; set; } = VerdictStatus.NotEvaluated;
        public string OverallHeadline { get; set; } = "";
        public int RecommendedExitCode { get; set; }
        public string Scope { get; set; } = "";
        public int ItemsTotal { get; set; }
        public int ItemsPassed { get; set; }
        public int ItemsFailed { get; set; }
        public int TotalRunsExecuted { get; set; }
        public int TotalParamTabsVisited { get; set; }
        public int TotalRecordsVisited { get; set; }
        public double PrivateStartMiB { get; set; }
        public double PrivateEndMiB { get; set; }
        public double PrivatePeakMiB { get; set; }
        public double PrivateDeltaMiB { get; set; }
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
        public int PingCount { get; set; }
        public double PingP50Ms { get; set; }
        public double PingP95Ms { get; set; }
        public double PingMaxMs { get; set; }
        public int HangCount { get; set; }
        public List<DimensionVerdict> Verdicts { get; set; } = new List<DimensionVerdict>();
        public List<NextStep> NextSteps { get; set; } = new List<NextStep>();
    }

    public static class EditorSweepFiles
    {
        public static string Dir(string runDir) => Path.Combine(runDir, "sweep");
        public static string Run(string runDir) => Path.Combine(runDir, "sweep", EditorSweepRunData.FileName);
        public static string ItemsJsonl(string runDir) => Path.Combine(runDir, "sweep", "items.jsonl");
        public static string ItemsCsv(string runDir) => Path.Combine(runDir, "sweep", "items.csv");
        public static string ResourcesCsv(string runDir) => Path.Combine(runDir, "sweep", "resources.csv");
        public static string PingsCsv(string runDir) => Path.Combine(runDir, "sweep", "ui-pings.csv");
        public static string SpecPath(string runDir) => Path.Combine(runDir, "sweep", "spec.json");
    }
}
