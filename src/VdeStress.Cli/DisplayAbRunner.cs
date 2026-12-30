using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using VdeStress.Analyzer;
using VdeStress.Common;

namespace VdeStress.Cli
{
    /// <summary>
    /// Orchestrates M7 Display A/B tests:
    /// Arm A (Headless: WithRender=false) -> cooldown -> Arm B (Rendered: WithRender=true)
    /// Computes net rendering impact on memory slope, GDI/USER/handles, GPU, latency, FPS, blank screen, and overlay pixel diff.
    /// </summary>
    public static class DisplayAbRunner
    {
        public static (int ExitCode, string RunDir, DisplayAbSummary Summary) Execute(StressConfig config, bool quiet = false)
        {
            string outRoot = string.IsNullOrWhiteSpace(config.OutputRoot)
                ? Path.Combine(Directory.GetCurrentDirectory(), "runs")
                : Path.GetFullPath(config.OutputRoot);
            string label = string.IsNullOrWhiteSpace(config.RunLabel)
                ? (config.TargetKind == "mock" ? "MockDisplay" : Path.GetFileNameWithoutExtension(config.ProjectPath ?? "display"))
                : config.RunLabel;
            string safeLabel = string.Join("_", label.Split(Path.GetInvalidFileNameChars()));
            string runDir = Path.Combine(outRoot, $"{DateTime.Now:yyyyMMdd_HHmmss}_display-ab_{safeLabel}");
            Directory.CreateDirectory(Path.Combine(runDir, "display"));
            Directory.CreateDirectory(Path.Combine(runDir, "analysis"));
            Directory.CreateDirectory(Path.Combine(runDir, "arms"));
            if (!quiet) Console.WriteLine($"[会话] {runDir}");

            var abData = new DisplayAbRunData
            {
                Label = label,
                TargetKind = config.TargetKind,
                ProjectPath = config.ProjectPath ?? "",
                StartedUtc = DateTime.UtcNow.ToString("o"),
                BaselineImagePath = config.DisplayBaselineImagePath ?? "",
                AllowedExtraSlopeMiBPerHour = config.SlopeYellowMiBPerHour,
                MaxAllowedGdiDelta = config.DisplayMaxGdiDelta,
                MaxAllowedUserDelta = config.DisplayMaxUserDelta,
                MaxAllowedRenderOverheadMs = config.DisplayMaxOverheadMs,
                MinRequiredFps = config.DisplayMinFps,
                PixelChannelTolerance = config.DisplayPixelChannelTolerance,
                MaxMismatchPixelPct = config.DisplayMaxMismatchPct
            };

            string armsRoot = Path.Combine(runDir, "arms");
            bool stopped = false;

            // Arm A: Headless (WithRender = false)
            if (!quiet) Console.WriteLine("[M7 对照 1/2] 运行 A 组：关闭显示（纯算法引擎）...");
            var cfgA = CloneConfig(config, armsRoot, label + "_A_headless", withRender: false);
            var (rcA, dirA, sumA) = RunOrchestrator.ExecuteRun(cfgA, quiet: quiet);
            abData.HeadlessRunDir = dirA;
            abData.HeadlessSummary = sumA;
            if (rcA == ExitCodes.PreflightError)
            {
                if (!quiet) Console.Error.WriteLine("[M7] A 组预检未通过，已中止显示对照。");
                return (ExitCodes.PreflightError, runDir, null);
            }
            if (rcA == ExitCodes.UserAborted || RunOrchestrator.IsStopRequested(runDir)) stopped = true;

            if (!stopped && !string.IsNullOrEmpty(dirA))
            {
                var rawA = OfflineAnalyzer.LoadRunDirectory(dirA);
                abData.VdeVersion = rawA.Environment?.VdeToolBlockDllVersion ?? "";
                ExtractResourceEndpoints(rawA.Resources, rawA.AttributionLayers, out int gs, out int ge, out int us, out int ue, out int hs, out int he, out _, out _);
                abData.HeadlessGdiStart = gs; abData.HeadlessGdiEnd = ge;
                abData.HeadlessUserStart = us; abData.HeadlessUserEnd = ue;
                abData.HeadlessHandleStart = hs; abData.HeadlessHandleEnd = he;
            }

            if (!stopped)
            {
                // Brief settle pause between arms
                if (!quiet) Console.WriteLine("[M7 对照] 冷却 3 秒后启动 B 组...");
                for (int i = 0; i < 6 && !RunOrchestrator.IsStopRequested(runDir); i++) Thread.Sleep(500);
                if (RunOrchestrator.IsStopRequested(runDir)) stopped = true;
            }

            // Arm B: Rendered (WithRender = true)
            if (!stopped)
            {
                if (!quiet) Console.WriteLine("[M7 对照 2/2] 运行 B 组：开启显示（InsRecordDisplayControl 实时渲染）...");
                var cfgB = CloneConfig(config, armsRoot, label + "_B_render", withRender: true);
                var (rcB, dirB, sumB) = RunOrchestrator.ExecuteRun(cfgB, quiet: quiet, skipPreflight: true);
                abData.RenderRunDir = dirB;
                abData.RenderSummary = sumB;
                if (rcB == ExitCodes.UserAborted || RunOrchestrator.IsStopRequested(runDir)) stopped = true;

                if (!string.IsNullOrEmpty(dirB))
                {
                    var rawB = OfflineAnalyzer.LoadRunDirectory(dirB);
                    abData.DisplayMetrics = rawB.DisplayMetrics;
                    if (string.IsNullOrEmpty(abData.VdeVersion))
                        abData.VdeVersion = rawB.Environment?.VdeToolBlockDllVersion ?? "";
                    ExtractResourceEndpoints(rawB.Resources, rawB.AttributionLayers, out int gs, out int ge, out int us, out int ue, out int hs, out int he, out double? gpuS, out double? gpuE);
                    abData.RenderGdiStart = gs; abData.RenderGdiEnd = ge;
                    abData.RenderUserStart = us; abData.RenderUserEnd = ue;
                    abData.RenderHandleStart = hs; abData.RenderHandleEnd = he;
                    abData.RenderGpuStartMb = gpuS; abData.RenderGpuEndMb = gpuE;
                }
            }

            abData.Stopped = stopped;
            abData.EndedUtc = DateTime.UtcNow.ToString("o");
            Utilities.WriteJsonAtomic(DisplayAbFiles.Data(runDir), abData);

            var (rc, summary) = JudgeAndWriteReport(runDir, abData, quiet);
            return (rc, runDir, summary);
        }

        public static int Reanalyze(string runDir)
        {
            string dataPath = DisplayAbFiles.Data(runDir);
            if (!File.Exists(dataPath))
            {
                Console.Error.WriteLine("找不到显示对照数据：" + dataPath);
                return ExitCodes.PreflightError;
            }
            var data = Utilities.FromJson<DisplayAbRunData>(File.ReadAllText(dataPath, Encoding.UTF8));
            var (rc, _) = JudgeAndWriteReport(runDir, data, quiet: false);
            return rc;
        }

        public static int ApproveBaseline(string runDir)
        {
            string snap = "";
            string projectPath = "";
            if (File.Exists(DisplayAbFiles.Data(runDir)))
            {
                var ab = Utilities.FromJson<DisplayAbRunData>(File.ReadAllText(DisplayAbFiles.Data(runDir), Encoding.UTF8));
                snap = ab?.DisplayMetrics?.FirstSnapshotPath ?? "";
                projectPath = ab?.ProjectPath ?? "";
            }
            else if (File.Exists(Path.Combine(runDir, "display", DisplayRunMetrics.FileName)))
            {
                var dm = Utilities.FromJson<DisplayRunMetrics>(File.ReadAllText(Path.Combine(runDir, "display", DisplayRunMetrics.FileName), Encoding.UTF8));
                snap = dm?.FirstSnapshotPath ?? "";
                string cfgPath = Path.Combine(runDir, "resolved-config.json");
                if (File.Exists(cfgPath))
                    projectPath = Utilities.FromJson<StressConfig>(File.ReadAllText(cfgPath, Encoding.UTF8))?.ProjectPath ?? "";
            }

            if (string.IsNullOrEmpty(snap) || !File.Exists(snap))
            {
                Console.Error.WriteLine("找不到可确认的渲染快照 PNG：" + snap);
                return ExitCodes.PreflightError;
            }

            string bDir = DisplayAbFiles.BaselineDir(projectPath);
            if (string.IsNullOrEmpty(bDir))
                bDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(runDir)) ?? ".", "display.baseline");
            Directory.CreateDirectory(bDir);
            string dst = DisplayAbFiles.BaselinePng(bDir);
            File.Copy(snap, dst, overwrite: true);
            Console.WriteLine($"[M7 渲染基准已确认] {dst}");
            return ExitCodes.Pass;
        }

        private static (int ExitCode, DisplayAbSummary Summary) JudgeAndWriteReport(string runDir, DisplayAbRunData data, bool quiet)
        {
            var ab = DisplayAbJudge.Evaluate(data);
            var generic = DisplayAbJudge.ToAnalysisSummary(data, ab, runDir);
            string analysisDir = Path.Combine(runDir, "analysis");
            Directory.CreateDirectory(analysisDir);

            Utilities.WriteJsonAtomic(Path.Combine(analysisDir, "display-ab-summary.json"), ab);
            Utilities.WriteTextAtomic(Path.Combine(analysisDir, "report.html"), DisplayAbReport.Build(data, ab, runDir));
            Utilities.WriteJsonAtomic(Path.Combine(analysisDir, "summary.json"), generic);

            if (!quiet)
            {
                Console.WriteLine($"[M7 完成] {ab.OverallHeadline}（退出码={ab.RecommendedExitCode}）");
                Console.WriteLine($"[报告] {Path.Combine(analysisDir, "report.html")}");
            }
            return (ab.RecommendedExitCode, ab);
        }

        private static StressConfig CloneConfig(StressConfig src, string outRoot, string label, bool withRender)
        {
            var copy = Utilities.FromJson<StressConfig>(Utilities.ToJson(src));
            copy.Mode = "formal";
            copy.OutputRoot = outRoot;
            copy.RunLabel = label;
            copy.WithRender = withRender;
            copy.AllowConcurrent = true;
            return copy;
        }

        private static void ExtractResourceEndpoints(
            List<ResourceSample> samples,
            AttributionLayersReport layers,
            out int gdiStart, out int gdiEnd,
            out int userStart, out int userEnd,
            out int hndStart, out int hndEnd,
            out double? gpuStart, out double? gpuEnd)
        {
            gdiStart = gdiEnd = userStart = userEnd = hndStart = hndEnd = 0;
            gpuStart = gpuEnd = null;

            List<ResourceSample> running = null;
            if (samples != null && samples.Count > 0)
            {
                running = samples.Where(s => s.Alive && (s.Iteration >= 1 || s.State.Equals("Running", StringComparison.OrdinalIgnoreCase))).ToList();
                var gpus = running.Where(x => x.GpuDedicatedMb.HasValue).Select(x => x.GpuDedicatedMb.Value).ToList();
                if (gpus.Count >= 2)
                {
                    gpuStart = gpus[0];
                    gpuEnd = gpus[gpus.Count - 1];
                }
            }

            // On long runs (>= 6 active external samples), use external sampler start/end slices.
            if (running != null && running.Count >= 6)
            {
                int sliceLen = Math.Max(1, Math.Min(3, running.Count / 2));
                var firstSlice = running.Take(sliceLen).ToList();
                var lastSlice = running.Skip(running.Count - sliceLen).ToList();

                gdiStart = (int)Math.Round(firstSlice.Average(x => x.GdiObjects));
                gdiEnd = (int)Math.Round(lastSlice.Average(x => x.GdiObjects));
                userStart = (int)Math.Round(firstSlice.Average(x => x.UserObjects));
                userEnd = (int)Math.Round(lastSlice.Average(x => x.UserObjects));
                hndStart = (int)Math.Round(firstSlice.Average(x => x.HandleCount));
                hndEnd = (int)Math.Round(lastSlice.Average(x => x.HandleCount));
                return;
            }

            // On short runs (< 6 external samples), external ticks can fall mid-loop and miss early/late iterations;
            // use exact Host PostLoad -> Stage0_FormalEnd checkpoints which strictly bracket iteration 1..N.
            var cpStart = layers?.Checkpoints?.FirstOrDefault(c => c.Stage == "PostLoad") ?? layers?.Checkpoints?.FirstOrDefault(c => c.Stage == "WarmupEnd");
            var cpEnd = layers?.Checkpoints?.FirstOrDefault(c => c.Stage == "Stage0_FormalEnd") ?? layers?.Checkpoints?.FirstOrDefault(c => c.Stage == "Stage1_PostGc");
            if (cpStart != null && cpEnd != null)
            {
                gdiStart = cpStart.GdiObjects; gdiEnd = cpEnd.GdiObjects;
                userStart = cpStart.UserObjects; userEnd = cpEnd.UserObjects;
                hndStart = cpStart.HandleCount; hndEnd = cpEnd.HandleCount;
                return;
            }

            if (running != null && running.Count >= 2)
            {
                gdiStart = running[0].GdiObjects; gdiEnd = running[running.Count - 1].GdiObjects;
                userStart = running[0].UserObjects; userEnd = running[running.Count - 1].UserObjects;
                hndStart = running[0].HandleCount; hndEnd = running[running.Count - 1].HandleCount;
            }
        }
    }
}
