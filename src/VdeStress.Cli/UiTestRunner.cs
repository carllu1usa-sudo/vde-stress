using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using VdeStress.Analyzer;
using VdeStress.Common;
using VdeStress.UiAutomation;

namespace VdeStress.Cli
{
    /// <summary>
    /// Orchestrates M8 Desktop UI Automation & Responsiveness runs (FlaUI.UIA3 + WM_NULL probe + ClrMD).
    /// Supports smoke, live-run, editor-cycle, interrupt, attach, and declarative JSON custom scenarios.
    /// </summary>
    public static class UiTestRunner
    {
        public static (int ExitCode, string RunDir, UiTestSummary Summary) Execute(StressConfig config, bool quiet = false)
        {
            UiScenarioSpec spec;
            if (!string.IsNullOrWhiteSpace(config.UiScenarioFile) && File.Exists(config.UiScenarioFile))
            {
                spec = Utilities.FromJson<UiScenarioSpec>(File.ReadAllText(config.UiScenarioFile, Encoding.UTF8)) ?? new UiScenarioSpec();
                if (string.IsNullOrWhiteSpace(spec.Kind)) spec.Kind = "custom";
            }
            else
            {
                spec = new UiScenarioSpec
                {
                    Kind = string.IsNullOrWhiteSpace(config.UiScenario) ? "smoke" : config.UiScenario,
                    TargetKind = config.TargetKind,
                    ProjectPath = config.ProjectPath ?? "",
                    AttachPid = config.UiAttachPid,
                    AttachProcessName = config.UiAttachProcessName ?? "",
                    Cycles = Math.Max(1, config.UiCycles),
                    DurationSeconds = config.DurationSeconds > 0 ? config.DurationSeconds : 60,
                    WarmupSeconds = config.WarmupSeconds,
                    WindowSeconds = config.TroughWindowSeconds,
                    SampleIntervalMs = config.SampleIntervalMs,
                    PingIntervalMs = Math.Max(200, config.SampleIntervalMs),
                    MaxP95PingMs = config.UiMaxP95PingMs,
                    MaxSinglePingMs = config.UiMaxSinglePingMs,
                    StutterThresholdMs = config.UiMaxP95PingMs,
                    HangThresholdMs = config.UiMaxSinglePingMs,
                    AllowedGrowthMiBPerHour = config.SlopeYellowMiBPerHour,
                    AllowedMiBPerCycle = config.UiAllowedMiBPerCycle,
                    AllowedGdiPerCycle = config.UiAllowedGdiPerCycle,
                    AllowedUserPerCycle = config.UiAllowedUserPerCycle
                };
            }

            // Apply CLI overrides even when loaded from scenario JSON
            if (!string.IsNullOrWhiteSpace(config.ProjectPath)) spec.ProjectPath = config.ProjectPath;
            if (config.UiAttachPid > 0) { spec.AttachPid = config.UiAttachPid; spec.Kind = "attach"; }
            if (!string.IsNullOrWhiteSpace(config.UiAttachProcessName)) { spec.AttachProcessName = config.UiAttachProcessName; spec.Kind = "attach"; }
            if (string.IsNullOrWhiteSpace(spec.TargetKind)) spec.TargetKind = config.TargetKind;

            // Translate Mock UI fault flags to VdeStress.MockUi.exe command-line args
            if (spec.TargetKind.Equals("mock", StringComparison.OrdinalIgnoreCase) && config.Mock != null)
            {
                var extra = new List<string>();
                if (!string.IsNullOrWhiteSpace(spec.ExtraArgs)) extra.Add(spec.ExtraArgs);
                if (config.Mock.MockUiLeakWindow) extra.Add("--leak-window");
                if (config.Mock.MockUiLeakGdiPerCycle > 0) extra.Add($"--leak-gdi {config.Mock.MockUiLeakGdiPerCycle}");
                if (config.Mock.MockUiHangMs > 0) extra.Add($"--hang-ms {config.Mock.MockUiHangMs}");
                spec.ExtraArgs = string.Join(" ", extra);
            }

            string baseName = !string.IsNullOrWhiteSpace(config.RunLabel)
                ? config.RunLabel
                : (!string.IsNullOrWhiteSpace(spec.ProjectPath) ? Path.GetFileNameWithoutExtension(spec.ProjectPath) : spec.TargetKind);
            if (string.IsNullOrWhiteSpace(spec.Name)) spec.Name = $"{baseName}_{spec.Kind}";

            string outRoot = string.IsNullOrWhiteSpace(config.OutputRoot)
                ? Path.Combine(Directory.GetCurrentDirectory(), "runs")
                : Path.GetFullPath(config.OutputRoot);
            string safeLabel = string.Join("_", spec.Name.Split(Path.GetInvalidFileNameChars()));
            string runDir = Path.Combine(outRoot, $"{DateTime.Now:yyyyMMdd_HHmmss}_ui-test_{safeLabel}");
            Directory.CreateDirectory(UiTestFiles.Dir(runDir));
            Directory.CreateDirectory(Path.Combine(runDir, "analysis"));
            if (!quiet) Console.WriteLine($"[会话] {runDir}");

            string vdeRoot = !string.IsNullOrWhiteSpace(config.VdeRoot)
                ? config.VdeRoot
                : (Environment.GetEnvironmentVariable("INSWORKS_VDEROOT") ?? "");

            Win32Native.SetThreadExecutionState(Win32Native.EXECUTION_STATE.ES_CONTINUOUS | Win32Native.EXECUTION_STATE.ES_SYSTEM_REQUIRED);
            UiTestRunData runData;
            try
            {
                runData = VdeUiAutomationEngine.Execute(
                    spec,
                    runDir,
                    vdeRoot,
                    () => RunOrchestrator.IsStopRequested(runDir),
                    quiet ? (Action<string>)(_ => { }) : Console.WriteLine);
            }
            finally
            {
                Win32Native.SetThreadExecutionState(Win32Native.EXECUTION_STATE.ES_CONTINUOUS);
            }

            Utilities.WriteJsonAtomic(UiTestFiles.Run(runDir), runData);
            var (rc, summary) = JudgeAndWriteReport(runDir, runData, quiet);
            return (rc, runDir, summary);
        }

        public static int Reanalyze(string runDir)
        {
            string path = UiTestFiles.Run(runDir);
            if (!File.Exists(path))
            {
                Console.Error.WriteLine("找不到桌面 UI 测试数据：" + path);
                return ExitCodes.PreflightError;
            }
            var data = Utilities.FromJson<UiTestRunData>(File.ReadAllText(path, Encoding.UTF8));
            var (rc, _) = JudgeAndWriteReport(runDir, data, quiet: false);
            return rc;
        }

        private static (int ExitCode, UiTestSummary Summary) JudgeAndWriteReport(string runDir, UiTestRunData data, bool quiet)
        {
            List<ResourceSample> res = null;
            string resCsv = UiTestFiles.ResourcesCsv(runDir);
            if (File.Exists(resCsv))
            {
                try { res = OfflineAnalyzer.ReadResourcesCsv(resCsv); } catch { }
            }

            var uiSum = UiTestJudge.Evaluate(data, res);
            var generic = UiTestJudge.ToAnalysisSummary(data, uiSum, runDir);
            string analysisDir = Path.Combine(runDir, "analysis");
            Directory.CreateDirectory(analysisDir);

            Utilities.WriteJsonAtomic(Path.Combine(analysisDir, "ui-summary.json"), uiSum);
            Utilities.WriteTextAtomic(Path.Combine(analysisDir, "report.html"), UiTestReport.Build(data, uiSum, runDir));
            Utilities.WriteJsonAtomic(Path.Combine(analysisDir, "summary.json"), generic);

            if (!quiet)
            {
                Console.WriteLine($"[M8 完成] {uiSum.OverallHeadline}（退出码={uiSum.RecommendedExitCode}）");
                Console.WriteLine($"[报告] {Path.Combine(analysisDir, "report.html")}");
            }
            return (uiSum.RecommendedExitCode, uiSum);
        }
    }
}
