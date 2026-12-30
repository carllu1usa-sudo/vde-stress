using System;
using System.Collections.Generic;

namespace VdeStress.Common
{
    public static class ExitCodes
    {
        public const int Pass = 0;
        public const int Warn = 1;
        public const int Fail = 2;
        public const int PreflightError = 3;
        public const int UserAborted = 4;
        public const int WatchdogKilled = 5;
        public const int DiagCompleted = 10;
        public const int DiagPartial = 11;
    }

    public enum RunStateCode : int
    {
        Initializing = 0,
        Loading = 1,
        Running = 2,
        FormalSealed = 3,
        PostAttribution = 4,
        Completed = 5,
        Aborted = 6,
        Failed = 7,
        WatchdogKilled = 8
    }

    public class MockScenarioOptions
    {
        public int ToolCount { get; set; } = 16;
        public int BaseWorkMs { get; set; } = 15;
        public long ToolBlockWorkingSetBytes { get; set; } = 48L * 1024 * 1024; // 48 MiB freed on Dispose
        public int ManagedLeakBytesPerRun { get; set; } = 0;
        public int NativeHeapLeakBytesPerRun { get; set; } = 0;
        public int NativeHeapLeakBlocksPerRun { get; set; } = 4;
        public int NativeVirtualAllocBytesPerRun { get; set; } = 0;
        public int HandleLeakPerRun { get; set; } = 0;
        public int ManagedLeakToolIndex { get; set; } = -1;
        public int NativeHeapLeakToolIndex { get; set; } = -1;
        public int NativeVirtualAllocToolIndex { get; set; } = -1;
        public int HandleLeakToolIndex { get; set; } = -1;
        public bool EnableToolCallbacks { get; set; } = true;
        public int HangAtIteration { get; set; } = -1;
        public int CrashAtIteration { get; set; } = -1;
        public int SlowStartIteration { get; set; } = -1;
        public int SlowEndIteration { get; set; } = -1;
        public int SlowExtraMs { get; set; } = 0;
        public int DriftAtIteration { get; set; } = -1;
        public double DriftDelta { get; set; } = 0.0;
        public int RejectEveryN { get; set; } = 0;
        public int LeakBytesPerLoad { get; set; } = 0;
        // M7 Display & M8 UI synthetic fault knobs
        public int MockGdiLeakPerRender { get; set; } = 0;
        public int MockOverlayShiftPx { get; set; } = 0;
        public int MockBlankScreenAfterRun { get; set; } = 0;
        public bool MockUiLeakWindow { get; set; } = false;
        public int MockUiLeakGdiPerCycle { get; set; } = 0;
        public int MockUiHangMs { get; set; } = 0;
    }

    public class StressConfig
    {
        public string SchemaVersion { get; set; } = "1.2";
        public string RunLabel { get; set; } = "default-run";
        public string Mode { get; set; } = "formal"; // formal (Mode A), diagnose (Mode B), bisect (Mode C), reload
        public string TargetKind { get; set; } = "vde"; // vde | mock
        public string VdeRoot { get; set; } = "";
        public string ProjectPath { get; set; } = "";
        public string OutputRoot { get; set; } = "";

        // Execution timing
        public int DurationSeconds { get; set; } = 18000;
        public int MaxIterations { get; set; } = 0; // 0 = unlimited (by duration)
        public int WarmupSeconds { get; set; } = 1200;
        public int WarmupIterations { get; set; } = 0; // optional iteration warmup override for fast tests
        /// <summary>
        /// Formal runs: collect garbage once when warm-up ends, let the project settle, then start the measurement. The start
        /// is then measured the same way as the end, and the measured phase itself stays free of interference.
        /// </summary>
        public bool AlignBaseline { get; set; } = true;
        public int SampleIntervalMs { get; set; } = 1000;

        // Analysis parameters (v1.2 confirmed defaults)
        public int TroughWindowSeconds { get; set; } = 300;
        public double MinTailWindowRatio { get; set; } = 0.80;
        public int PlateauSeconds { get; set; } = 1800;
        public double SlopeYellowMiBPerHour { get; set; } = 1.0; // allowed growth: the whole CI must be below it to pass
        public int TrendMinWindows { get; set; } = 12;           // fewer valid trough windows -> trend is NOT evaluated
        public int TrendMinSpanSeconds { get; set; } = 1200;     // shorter steady span -> trend is NOT evaluated
        public double PlateauYellowPct { get; set; } = 1.0;
        public double PlateauRedPct { get; set; } = 3.0;
        public double AttributionCoverageWarnPct { get; set; } = 60.0;
        public int SlowWindowRuns { get; set; } = 20;
        public double SlowMedianRatio { get; set; } = 1.25;
        public double SlowMinDurationSeconds { get; set; } = 30.0;
        public double? SlowFixedThresholdMs { get; set; } = null;

        // Consistency
        public double ScalarTolerance { get; set; } = 0.0;
        public string ExternalBaselinePath { get; set; } = "";
        public int HighFreqScalarSampleEveryN { get; set; } = 1; // 1 = every run

        // Watchdog & safety
        public double MemoryHardLimitGiB { get; set; } = 24.0;
        public int MemoryHardLimitConsecutiveHits { get; set; } = 2;
        public int SingleRunTimeoutSeconds { get; set; } = 300;
        public int StallTimeoutSeconds { get; set; } = 300;
        public int PreflightTimeoutSeconds { get; set; } = 600;  // read-only inspection of the project
        public int LoadTimeoutSeconds { get; set; } = 900;       // host start -> first Run(); also catches modal dialogs
        public int PostRunTimeoutSeconds { get; set; } = 900;    // sealed data -> host exit (GC, snapshots, Dispose)
        public int MaxTotalDurationBufferSeconds { get; set; } = 600;
        public double MinFreeDiskGiB { get; set; } = 2.0;

        // Protection & runtime
        public string WorkingCopyPolicy { get; set; } = "delete-on-success"; // delete-on-success | keep | delete-always
        public bool AllowSideEffects { get; set; } = false;
        public bool AllowConcurrent { get; set; } = false;
        public bool StrictChildExceptionWhenAccept { get; set; } = false;
        public bool EnablePostRunAttribution { get; set; } = true;
        public bool StaPumpMessages { get; set; } = true;
        public int WorkerStackSizeMB { get; set; } = 64;
        public bool GcServerMode { get; set; } = false;
        public bool FailOnWarn { get; set; } = false;

        // Mode B & C parameters
        public string SymbolPath { get; set; } = "";
        public bool UseEtwNativeTracking { get; set; } = true;
        public bool UseClrMdManagedDiff { get; set; } = true;
        public string BisectStrategy { get; set; } = "auto"; // auto | timeline | bisect
        public int BisectStepSeconds { get; set; } = 300;
        public int BisectStepIterations { get; set; } = 0;
        public int BisectWarmupSeconds { get; set; } = 60;
        public int BisectWarmupIterations { get; set; } = 0;
        public int BisectMaxSteps { get; set; } = 24;
        public double BisectLeakRateThresholdBytesPerRun { get; set; } = 1024.0;
        /// <summary>Set by the tool search: measure memory many times during a trial instead of only at both ends.</summary>
        public bool GrowthProbes { get; set; }
        public List<string> DisabledToolPaths { get; set; } = new List<string>();

        // Reload cycles: load, run, close, collect, measure, again and again
        public int ReloadRunsPerCycle { get; set; } = 3;
        public int ReloadMaxCycles { get; set; } = 0; // 0 = as many as fit into the duration
        public int ReloadMinCycles { get; set; } = 15; // fewer -> not evaluated
        public double ReloadAllowedMiBPerCycle { get; set; } = 0.5;

        // M7: Rendered display & A/B display test options
        public bool WithRender { get; set; } = false;
        public int RenderSnapshotWidth { get; set; } = 640;
        public int RenderSnapshotHeight { get; set; } = 480;
        public string DisplayBaselineImagePath { get; set; } = "";
        public int DisplayPixelChannelTolerance { get; set; } = 8;
        public double DisplayMaxMismatchPct { get; set; } = 1.0;
        public double DisplayMaxOverheadMs { get; set; } = 150.0;
        public double DisplayMinFps { get; set; } = 0.0;
        public int DisplayMaxGdiDelta { get; set; } = 50;
        public int DisplayMaxUserDelta { get; set; } = 50;

        // M8: Desktop UI automation (FlaUI.UIA3) & responsiveness probe options
        public string UiScenario { get; set; } = "smoke"; // smoke | live-run | editor-cycle | interrupt | attach | custom
        public string UiScenarioFile { get; set; } = "";
        public int UiCycles { get; set; } = 20;
        public int UiAttachPid { get; set; } = 0;
        public string UiAttachProcessName { get; set; } = "";
        public double UiMaxP95PingMs { get; set; } = 200.0;
        public double UiMaxSinglePingMs { get; set; } = 2000.0;
        public double UiAllowedMiBPerCycle { get; set; } = 1.0;
        public double UiAllowedGdiPerCycle { get; set; } = 2.0;
        public double UiAllowedUserPerCycle { get; set; } = 2.0;

        // Mock SUT options
        public MockScenarioOptions Mock { get; set; } = new MockScenarioOptions();
    }

    public class ToolNodeInfo
    {
        public string Path { get; set; } = "";
        public string Name { get; set; } = "";
        public string TypeName { get; set; } = "";
        public bool IsBlock { get; set; }
        public bool Disabled { get; set; }
        public int Depth { get; set; }
        public List<string> InputTerminals { get; set; } = new List<string>();
        public List<string> OutputTerminals { get; set; } = new List<string>();
        public List<string> UpstreamTools { get; set; } = new List<string>();
    }

    public class ToolDependencyEdge
    {
        public string FromTool { get; set; } = "";
        public string FromTerminal { get; set; } = "";
        public string ToTool { get; set; } = "";
        public string ToTerminal { get; set; } = "";
    }

    public class SideEffectFinding
    {
        public string ToolPath { get; set; } = "";
        public string ToolType { get; set; } = "";
        public string Category { get; set; } = ""; // FileWrite, SaveImage, Communication, CameraHardware, Script, AbsolutePath
        public string Detail { get; set; } = "";
    }

    public class PreflightReport
    {
        public string TimestampUtc { get; set; } = "";
        public bool Passed { get; set; }
        public List<string> BlockingErrors { get; set; } = new List<string>();
        public List<string> Warnings { get; set; } = new List<string>();
        public string TargetKind { get; set; } = "";
        public string ProjectPath { get; set; } = "";
        public long ProjectSizeBytes { get; set; }
        public string ProjectSha256 { get; set; } = "";
        public string VdeRoot { get; set; } = "";
        public string VdeVersion { get; set; } = "";
        public int TotalNodes { get; set; }
        public int BlockNodes { get; set; }
        public int LeafNodes { get; set; }
        public int DisabledNodes { get; set; }
        public int TrackableScalars { get; set; }
        public List<ToolNodeInfo> Tools { get; set; } = new List<ToolNodeInfo>();
        public List<ToolDependencyEdge> Dependencies { get; set; } = new List<ToolDependencyEdge>();
        public List<SideEffectFinding> SideEffects { get; set; } = new List<SideEffectFinding>();
    }

    public class EnvironmentManifest
    {
        public string SchemaVersion { get; set; } = "1.2";
        public string CaptureUtc { get; set; } = "";
        public string MachineName { get; set; } = "";
        public string OsVersion { get; set; } = "";
        public bool Is64BitProcess { get; set; }
        public int LogicalProcessors { get; set; }
        public double TotalPhysicalMemoryGiB { get; set; }
        public double AvailablePhysicalMemoryGiB { get; set; }
        public double FreeDiskGiB { get; set; }
        public string PowerPlan { get; set; } = "";
        public bool IsInteractiveSession { get; set; }
        public int SessionId { get; set; }
        public bool IsAdministrator { get; set; }
        public string ClrVersion { get; set; } = "";
        public bool GcIsServerGc { get; set; }
        public string GcLatencyMode { get; set; } = "";
        public string VdeRoot { get; set; } = "";
        public string VdeToolBlockDllVersion { get; set; } = "";
        public List<string> LoadedVdeAssemblies { get; set; } = new List<string>();
        public string XperfPath { get; set; } = "";
        public string UmdhPath { get; set; } = "";
        public long QpcFrequency { get; set; }
        public long QpcT0 { get; set; }
    }

    public class ProjectHashManifest
    {
        public string MasterPath { get; set; } = "";
        public string WorkingCopyPath { get; set; } = "";
        public long MasterSizeBytes { get; set; }
        public string MasterSha256Before { get; set; } = "";
        public string CopySha256Before { get; set; } = "";
        public string MasterSha256After { get; set; } = "";
        public string CopySha256After { get; set; } = "";
        public bool MasterUnchanged { get; set; }
        public bool CopyUnchanged { get; set; }
        public string WorkingCopyCleanedUp { get; set; } = "";
    }

    public class BaselineSnapshot
    {
        public int BaselineSeq { get; set; }
        public string CapturedUtc { get; set; } = "";
        public string RootStatus { get; set; } = "";
        public Dictionary<string, string> NodeStatuses { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public Dictionary<string, string> ScalarValues { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public List<string> UncheckedNonScalarOutputs { get; set; } = new List<string>();
    }

    public class OutputDiffRecord
    {
        public int Seq { get; set; }
        public string Kind { get; set; } = ""; // NodeStatus | Scalar
        public string Key { get; set; } = "";
        public string BaselineValue { get; set; } = "";
        public string ActualValue { get; set; } = "";
        public double? AbsDiff { get; set; }
    }

    public class RunRecord
    {
        public int Seq { get; set; }
        public string StartUtc { get; set; } = "";
        public string EndUtc { get; set; } = "";
        public long QpcStartTicks { get; set; }
        public long QpcEndTicks { get; set; }
        public double ElapsedMs { get; set; }
        public double ExtractionMs { get; set; }
        public string Outcome { get; set; } = ""; // OK, Reject, ToolException, RootException
        public string RootStatus { get; set; } = "";
        public string Message { get; set; } = "";
        public int NodesTotal { get; set; }
        public int NodesNonAccept { get; set; }
        public int StatusChanged { get; set; }
        public int ScalarTracked { get; set; }
        public int ScalarChanged { get; set; }
        public double MaxAbsDiff { get; set; }
        public string ScalarHash { get; set; } = "";
        public string StatusHash { get; set; } = "";
        public string Error { get; set; } = "";
    }

    public class ResourceSample
    {
        public int Sample { get; set; }
        public string TsUtc { get; set; } = "";
        public long QpcTicks { get; set; }
        public double ElapsedSeconds { get; set; }
        public int Pid { get; set; }
        public int ChildProcessCount { get; set; }
        public long PrivateBytes { get; set; }
        public long PrivatePeakBytes { get; set; }
        public long WorkingSetBytes { get; set; }
        public long PeakWorkingSetBytes { get; set; }
        public long HardPageFaultsDelta { get; set; }
        public int HandleCount { get; set; }
        public int GdiObjects { get; set; }
        public int UserObjects { get; set; }
        public int ThreadCount { get; set; }
        public double ProcCpuMs { get; set; }
        public double ProcCpuPctTotal { get; set; }
        public double SysCpuPct { get; set; }
        public string TopOtherProc { get; set; } = "";
        public double CpuFreqMhz { get; set; }
        public double AvailPhysMb { get; set; }
        public double CommitAvailMb { get; set; }
        public double? GpuDedicatedMb { get; set; } // null = not collected (never reported as 0)
        public double? GpuSharedMb { get; set; }
        public int? Gen2Count { get; set; } // full collections so far in the Host; null = not reported
        public string State { get; set; } = "";
        public int Iteration { get; set; }
        public bool Alive { get; set; }
    }

    /// <summary>Written by the Host when the measured phase begins, i.e. after warm-up, the aligning collection and the settling runs.</summary>
    public class MeasurementStart
    {
        public const string FileName = "measurement-start.json";
        public int BaselineIteration { get; set; } // the collection and the snapshots happened after this iteration
        public int Iteration { get; set; }         // first iteration that counts
        public string Utc { get; set; } = "";
        public long QpcTicks { get; set; }
        public double PauseSeconds { get; set; }   // time spent on the collection and the snapshots
    }

    public class SessionSummary
    {
        public string SchemaVersion { get; set; } = "1.2";
        public string Mode { get; set; } = "";
        public string TargetKind { get; set; } = "";
        public int HostPid { get; set; }
        public string FinalState { get; set; } = "";
        public int HostExitCode { get; set; }
        public string HostExitCodeDecoded { get; set; } = "";
        public string StartUtc { get; set; } = "";
        public string FirstRunStartUtc { get; set; } = "";
        public string LastRunEndUtc { get; set; } = "";
        public string EndUtc { get; set; } = "";
        public double InitDurationSeconds { get; set; }
        public double ActualRunWallSeconds { get; set; }
        public double PureAlgorithmSeconds { get; set; }
        public int TotalIterations { get; set; }
        public int ValidIterations { get; set; }
        public int AcceptCount { get; set; }
        public int RejectCount { get; set; }
        public int ToolExceptionCount { get; set; }
        public int RootExceptionCount { get; set; }
        public string WatchdogTriggerReason { get; set; } = "";
        public string CrashDumpPath { get; set; } = "";
        public string CrashFaultModule { get; set; } = "";
        public bool FormalDataSealed { get; set; }
    }

    public class LayerCheckpoint
    {
        public string Stage { get; set; } = ""; // ColdStart, PostLoad, WarmupEnd, Stage0_FormalEnd, Stage1_PostGc, Stage2a_PostDispose, Stage2b_PostClearAndGc
        public string TimestampUtc { get; set; } = "";
        public int Iteration { get; set; }
        public bool ForcedGc { get; set; }
        public long PrivateBytes { get; set; }
        public long WorkingSetBytes { get; set; }
        public long ManagedLiveBytes { get; set; }
        public long ClrCommittedBytes { get; set; }
        public long ClrReservedBytes { get; set; }
        public long ClrLohBytes { get; set; }
        public int HandleCount { get; set; }
        public int GdiObjects { get; set; }
        public int UserObjects { get; set; }
        public int ThreadCount { get; set; }
        public double? GpuDedicatedMb { get; set; } // null = not collected
        public int Gen0Count { get; set; }
        public int Gen1Count { get; set; }
        public int Gen2Count { get; set; }
        public string Note { get; set; } = "";
    }

    public class SixBucketBreakdown
    {
        public double NetPrivateGrowthSinceWarmupMiB { get; set; }
        public double Bucket1_ReclaimableManagedTempMiB { get; set; }
        public double Bucket2_ManagedLiveGrowthMiB { get; set; }
        public double Bucket3_ClrRetainedOrFragmentedMiB { get; set; }
        public double Bucket4_ToolBlockBoundNativeMiB { get; set; }
        public double Bucket5_ProcessPersistentNativeMiB { get; set; }
        public int Bucket6_HandleDelta { get; set; }
        public int Bucket6_GdiDelta { get; set; }
        public int Bucket6_UserDelta { get; set; }
        public double? Bucket6_GpuDedicatedDeltaMiB { get; set; } // null = not collected
        /// <summary>Growth outside the .NET heap since the end of warm-up; null unless both ends were measured after a collection.</summary>
        public double? NativeGrowthMiB { get; set; }
        /// <summary>Limits for the part of it that is released when the project closes.</summary>
        public double? BoundNativeGrowthLowMiB { get; set; }
        public double? BoundNativeGrowthHighMiB { get; set; }
        public string PrimarySuspectCategory { get; set; } = "";
        public string SummaryChinese { get; set; } = "";
    }

    public class AttributionLayersReport
    {
        public string Mode { get; set; } = "";
        public List<LayerCheckpoint> Checkpoints { get; set; } = new List<LayerCheckpoint>();
        public SixBucketBreakdown Breakdown { get; set; } = new SixBucketBreakdown();
    }

    public class VmRegionDiffRecord
    {
        public string Category { get; set; } = ""; // WindowsHeap, VirtualAllocPrivate, MappedFile, ThreadStack, ImageDll, OtherPrivate
        public string SubDetail { get; set; } = ""; // e.g. block size bucket or module name
        public long BaselineBytes { get; set; }
        public long EndBytes { get; set; }
        public long DeltaBytes { get; set; }
        public int BaselineRegionCount { get; set; }
        public int EndRegionCount { get; set; }
        public int DeltaRegionCount { get; set; }
    }

    public class HandleTypeDiffRecord
    {
        public string TypeName { get; set; } = "";
        public int BaselineCount { get; set; }
        public int EndCount { get; set; }
        public int DeltaCount { get; set; }
    }

    public class ManagedTypeDelta
    {
        public string TypeName { get; set; } = "";
        public long BaselineCount { get; set; }
        public long EndCount { get; set; }
        public long CountDelta { get; set; }
        public long BaselineBytes { get; set; }
        public long EndBytes { get; set; }
        public long BytesDelta { get; set; }
        public long LohBytesDelta { get; set; }
        public string SampleGcRootPath { get; set; } = "";
    }

    public class ManagedHeapDiffReport
    {
        public string Engine { get; set; } = ""; // ClrMD | ClrCountersOnly
        public string Status { get; set; } = "";
        public long BaselineTotalBytes { get; set; }
        public long EndTotalBytes { get; set; }
        public long NetManagedDeltaBytes { get; set; }
        public List<ManagedTypeDelta> TopGrowingTypes { get; set; } = new List<ManagedTypeDelta>();
    }

    public class NativeAllocSource
    {
        public string AllocatorKind { get; set; } = ""; // WindowsHeap | VirtualAlloc | Unknown
        public string ModuleName { get; set; } = "";
        public string ModulePath { get; set; } = "";
        public string CompanyName { get; set; } = "";
        public string FileVersion { get; set; } = "";
        public string TopFrame { get; set; } = "";
        public List<string> CallStack { get; set; } = new List<string>();
        public long NetBytes { get; set; }
        public long OutstandingBlocks { get; set; }
        public long TypicalBlockSizeBytes { get; set; }
        /// <summary>null when the trace could not be matched to the runs.</summary>
        public double? RunsWithResiduePct { get; set; }
        public double? BytesPerRun { get; set; }
        public string PatternLabel { get; set; } = "";
    }

    public class NativeAllocTopReport
    {
        public string Engine { get; set; } = ""; // ETW_Xperf_AIFO | UMDH | VmRegionFallback
        public bool IsElevated { get; set; }
        public bool SymbolsResolved { get; set; }
        public string Status { get; set; } = "";
        public long ActualNetPrivateDeltaBytes { get; set; }
        public long AttributedNativeBytes { get; set; }
        public double? AttributionCoveragePct { get; set; } // null = nothing to attribute / not evaluated; may exceed 100
        public string UnexplainedNote { get; set; } = "";
        public string TimeBase { get; set; } = ""; // Markers | SessionStart | Unknown (see EtwTimeBase)
        public List<NativeAllocSource> TopSources { get; set; } = new List<NativeAllocSource>();
    }

    public class ToolExecutionInterval
    {
        public int Seq { get; set; }
        public string ToolPath { get; set; } = "";
        public int ThreadId { get; set; }
        public long QpcStart { get; set; }
        public long QpcEnd { get; set; }
        public double ElapsedMs { get; set; }
    }

    public class ToolAttributionEntry
    {
        public string ToolPath { get; set; } = "";
        public string ToolType { get; set; } = "";
        public int Invocations { get; set; }
        public double MeanElapsedMs { get; set; }
        public long AttributedManagedBytes { get; set; }
        public long AttributedHeapBytes { get; set; }
        public long AttributedVirtualAllocBytes { get; set; }
        public int AttributedHandleDelta { get; set; }
        public long TotalAttributedBytes => AttributedManagedBytes + AttributedHeapBytes + AttributedVirtualAllocBytes;
        public double BytesPerRun { get; set; }
        public string PrimaryCause { get; set; } = "";
        public List<string> RelatedModules { get; set; } = new List<string>();
    }

    public class ToolTimelineAttributionReport
    {
        public string Method { get; set; } = "";
        public bool ToolCallbacksObserved { get; set; }
        public long TotalAttributedBytes { get; set; }
        public long CrossThreadOrFrameworkBytes { get; set; }
        public string Note { get; set; } = "";
        public List<ToolAttributionEntry> Tools { get; set; } = new List<ToolAttributionEntry>();
    }

    public class BisectStepRecord
    {
        public int StepIndex { get; set; }
        public string Label { get; set; } = "";
        public List<string> EnabledTargetTools { get; set; } = new List<string>();
        public List<string> PreservedUpstreamTools { get; set; } = new List<string>();
        public List<string> DisabledTools { get; set; } = new List<string>();
        public int RunsCompleted { get; set; }
        public bool ExecutionValid { get; set; }
        public string InvalidReason { get; set; } = "";
        public double NetGrowthBytesPerRun { get; set; }
        /// <summary>One standard error of the growth; 0 = not known, only both ends were measured.</summary>
        public double StandardErrorBytesPerRun { get; set; }
        public double HeapBytesPerRun { get; set; }
        public double VirtualAllocBytesPerRun { get; set; }
        public double ManagedBytesPerRun { get; set; }
        public double HandleDeltaPerRun { get; set; }
        public bool ExceedsThreshold { get; set; }
    }

    public class BisectSuspect
    {
        public string ToolPath { get; set; } = "";
        /// <summary>Growth that appears when exactly this tool is added to a set that already contains everything it needs.</summary>
        public double BytesPerRun { get; set; }
    }

    /// <summary>Tools among which growth was measured but could not be pinned to one of them.</summary>
    public class BisectUnresolved
    {
        public List<string> Tools { get; set; } = new List<string>();
        public double BytesPerRun { get; set; }
        public string Reason { get; set; } = "";
    }

    public class ToolBisectReport
    {
        public string StrategyUsed { get; set; } = "";
        public double BaselineRateBytesPerRun { get; set; }
        public double ThresholdBytesPerRun { get; set; }
        /// <summary>Growth of a single tool that these trials could have told from noise. 0 = not known.</summary>
        public double ResolutionBytesPerRun { get; set; }
        public List<string> SuspectedTools { get; set; } = new List<string>();
        public bool FrameworkLevelLeakDetected { get; set; }
        public bool CounterProofVerified { get; set; }
        public double CounterProofRateBytesPerRun { get; set; }
        public double FrameworkRateBytesPerRun { get; set; }
        /// <summary>Growth with only the suspects switched back on; null in reports without this check.</summary>
        public double? RestoredRateBytesPerRun { get; set; }
        public List<BisectSuspect> SuspectDetails { get; set; } = new List<BisectSuspect>();
        public List<BisectUnresolved> Unresolved { get; set; } = new List<BisectUnresolved>();
        public string SummaryChinese { get; set; } = "";
        public List<BisectStepRecord> Steps { get; set; } = new List<BisectStepRecord>();
    }

    public class WindowTroughRecord
    {
        public int WindowIndex { get; set; }
        public double StartElapsedS { get; set; }
        public double EndElapsedS { get; set; }
        public double CenterHours { get; set; }
        public int SampleCount { get; set; }
        public bool DroppedAsShortTail { get; set; }
        public double PrivateP05MiB { get; set; }
        public double PrivateP01MiB { get; set; }
        public double PrivateMinMiB { get; set; }
        public double PrivateP50MiB { get; set; }
        /// <summary>Average memory right after the full collections in this window; null when they were not reported.</summary>
        public double? GcFloorMiB { get; set; }
        [Newtonsoft.Json.JsonIgnore] public double FloorMiB => GcFloorMiB ?? PrivateP05MiB;
        public bool IsShallowOutlier { get; set; }
    }

    public class ToolTimingStat
    {
        public string ToolPath { get; set; } = "";
        public string ToolType { get; set; } = "";
        public bool IsBlock { get; set; }
        public int Invocations { get; set; }
        public double MeanTotalMs { get; set; }
        public double P50TotalMs { get; set; }
        public double P95TotalMs { get; set; }
        public double MinTotalMs { get; set; }
        public double MaxTotalMs { get; set; }
        public double MeanProcessingMs { get; set; }
        public double ShareOfRunPct { get; set; }
    }

    public class SlowStateInterval
    {
        public int Index { get; set; }
        public int StartSeq { get; set; }
        public int EndSeq { get; set; }
        public int RunCount { get; set; }
        public double StartElapsedS { get; set; }
        public double EndElapsedS { get; set; }
        public double DurationSeconds { get; set; }
        public double PctOfTotalRuns { get; set; }
        public double MedianMs { get; set; }
        public double P95Ms { get; set; }
        public double AvgSysCpuPct { get; set; }
        public double AvgProcCpuPct { get; set; }
        public double AvgCpuFreqMhz { get; set; }
        public double MaxHardFaultsPerSec { get; set; }
        public string TopCompetingProcess { get; set; } = "";
        public string LikelyCause { get; set; } = "";
    }

    public static class VerdictStatus
    {
        public const string Green = "GREEN";
        public const string Yellow = "YELLOW";
        public const string Red = "RED";
        public const string Inconclusive = "INCONCLUSIVE";  // measured, but the data cannot decide either way
        public const string NotEvaluated = "NOT_EVALUATED"; // no usable measurement: neither good nor bad news
        public const string Info = "INFO";
    }

    public static class AttributionEvidence
    {
        public const string Located = "LOCATED";            // traced to a type, a call stack or a tool
        public const string CategoryOnly = "CATEGORY_ONLY"; // only the kind of memory is known
        public const string Conflict = "CONFLICT";          // the measurements contradict each other
        public const string NotEvaluated = "NOT_EVALUATED";
    }

    /// <summary>A concrete follow-up run. The report prints it, the workbench can start it with one click.</summary>
    public class NextStep
    {
        public string Title { get; set; } = "";
        public string Why { get; set; } = "";
        public string Mode { get; set; } = ""; // run | diagnose | bisect
        public int DurationSeconds { get; set; }
        public int WarmupSeconds { get; set; }
        public int WindowSeconds { get; set; }
    }

    public class DimensionVerdict
    {
        public string Dimension { get; set; } = "";
        public string Status { get; set; } = ""; // one of VerdictStatus.*
        public string Reason { get; set; } = "";
        public string Evidence { get; set; } = "";
    }

    public class ScalarOutputStat
    {
        public string Key { get; set; } = "";
        public string BaselineValue { get; set; } = "";
        public int DistinctValues { get; set; }
        public int ChangeCount { get; set; }
        public double MaxAbsDiff { get; set; }
        public int ExceedToleranceCount { get; set; }
    }

    public class AnalysisSummary
    {
        public string AnalyzerVersion { get; set; } = "1.2.0";
        public string GeneratedUtc { get; set; } = "";
        public string RunDir { get; set; } = "";
        public string Mode { get; set; } = "";
        public bool IsFormalAcceptanceEligible { get; set; }
        public int RecommendedExitCode { get; set; }

        // Stability
        public int TotalRuns { get; set; }
        /// <summary>Result comparison: cases whose outputs a person should look at and approve as the baseline.</summary>
        public int AwaitingApproval { get; set; }
        public int ValidRuns { get; set; }
        public int AcceptRuns { get; set; }
        public int RejectRuns { get; set; }
        public int AcceptWithChildExceptionRuns { get; set; }
        public int ExceptionRuns { get; set; }
        public double CompletionRatePct { get; set; }
        public double ActualDurationSeconds { get; set; }
        public double SamplerCoveragePct { get; set; }
        public double MaxSamplerGapSeconds { get; set; }
        public string FinalState { get; set; } = "";

        // Memory summary (MiB)
        public double WarmupPeakPrivateMiB { get; set; }
        public double SteadyMinPrivateMiB { get; set; }
        public double SteadyMeanPrivateMiB { get; set; }
        public double SteadyStdPrivateMiB { get; set; }
        public double SteadyP50PrivateMiB { get; set; }
        public double SteadyP95PrivateMiB { get; set; }
        public double SteadyP99PrivateMiB { get; set; }
        public double SteadyMaxPrivateMiB { get; set; }
        public double SteadyMeanWorkingSetMiB { get; set; }
        public double SteadyMaxWorkingSetMiB { get; set; }

        // Trough trend (v1.2 autocorrelation-robust)
        public int ValidTroughWindows { get; set; }
        public int DroppedTailWindows { get; set; }
        public double HacSlopeMiBPerHour { get; set; }
        public double HacCiLowMiBPerHour { get; set; }
        public double HacCiHighMiBPerHour { get; set; }
        public double OlsSlopeMiBPerHour { get; set; }
        public double OlsR2 { get; set; }
        public double TheilSenSlopeMiBPerHour { get; set; }
        public double TheilSenCiLowMiBPerHour { get; set; }
        public double TheilSenCiHighMiBPerHour { get; set; }
        public double P01SlopeMiBPerHour { get; set; }
        public double GrowthMiBPer10kRuns { get; set; }
        public bool EarlyLatePlateauComparable { get; set; }
        public string PlateauNote { get; set; } = "";
        public double EarlyPlateauMedianMiB { get; set; }
        public double LatePlateauMedianMiB { get; set; }
        public double EarlyLateDeltaMiB { get; set; }
        public double EarlyLateDeltaPct { get; set; }
        public double SteadySpanSeconds { get; set; }
        public double AllowedGrowthMiBPerHour { get; set; }
        public bool TrendEvaluated { get; set; }
        public string TrendNotEvaluatedReason { get; set; } = "";
        public double? SuggestedDurationHours { get; set; }
        public bool SawtoothAliasingWarning { get; set; }
        public bool TroughsAlignedToGc { get; set; }
        public double TroughWindowSecondsUsed { get; set; }
        public double MeasurementStartElapsedS { get; set; }
        public double EstimatedSawtoothPeriodSeconds { get; set; }

        // Latency & throughput
        public double LatencyP50Ms { get; set; }
        public double LatencyP90Ms { get; set; }
        public double LatencyP95Ms { get; set; }
        public double LatencyP99Ms { get; set; }
        public double LatencyMeanMs { get; set; }
        public double LatencyStdMs { get; set; }
        public double LatencyMaxMs { get; set; }
        public double EarlyLatencyMedianMs { get; set; }
        public double LateLatencyMedianMs { get; set; }
        public double LatencyDriftPct { get; set; }
        public double ExtractionMeanMs { get; set; }
        public double PureAlgoRunsPerSec { get; set; }
        public double EndToEndRunsPerSec { get; set; }
        public double SlowThresholdUsedMs { get; set; }
        public List<SlowStateInterval> SlowIntervals { get; set; } = new List<SlowStateInterval>();
        public List<ToolTimingStat> ToolTimings { get; set; } = new List<ToolTimingStat>();

        // Consistency
        public int BaselineNodesCount { get; set; }
        public int BaselineScalarsCount { get; set; }
        public int TotalNodeStatusChanges { get; set; }
        public int TotalScalarChanges { get; set; }
        public int TotalScalarToleranceViolations { get; set; }
        public double ScalarToleranceUsed { get; set; }
        public string GroundTruthAccuracyStatus { get; set; } = "未评价（无外部标定真值）";
        public List<string> UncheckedNonScalarOutputs { get; set; } = new List<string>();
        public List<ScalarOutputStat> ChangedScalarStats { get; set; } = new List<ScalarOutputStat>();

        // Attribution summary
        public AttributionLayersReport AttributionLayers { get; set; }
        public List<VmRegionDiffRecord> VmRegionDiffs { get; set; } = new List<VmRegionDiffRecord>();
        public List<HandleTypeDiffRecord> HandleTypeDiffs { get; set; } = new List<HandleTypeDiffRecord>();
        public ManagedHeapDiffReport ManagedHeapDiff { get; set; }
        public NativeAllocTopReport NativeAllocTop { get; set; }
        public ToolTimelineAttributionReport ToolTimelineAttribution { get; set; }
        public ToolBisectReport ToolBisect { get; set; }
        /// <summary>Only for reload tests.</summary>
        public ReloadReport Reload { get; set; }
        /// <summary>Populated when --with-render was enabled (M7).</summary>
        public DisplayRunMetrics DisplayMetrics { get; set; }
        /// <summary>Share of the net growth traced to a concrete type, call stack or tool. null = not evaluated.</summary>
        public double? AttributionCoveragePct { get; set; }
        /// <summary>Share of the net growth only sorted into a memory category (no code location). null = not evaluated.</summary>
        public double? CategoryExplainedPct { get; set; }
        /// <summary>One of AttributionEvidence.*</summary>
        public string AttributionEvidenceLevel { get; set; } = AttributionEvidence.NotEvaluated;
        public string AttributionConflictNote { get; set; } = "";
        public string AttributionSummaryChinese { get; set; } = "";

        // Multi-dimensional verdicts
        public List<DimensionVerdict> Verdicts { get; set; } = new List<DimensionVerdict>();
        public string OverallStatus { get; set; } = "";      // one of VerdictStatus.*
        public string OverallHeadline { get; set; } = "";
        public List<NextStep> NextSteps { get; set; } = new List<NextStep>();
        public List<string> NotesAndLimitations { get; set; } = new List<string>();
    }
}
