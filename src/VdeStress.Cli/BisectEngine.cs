using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using VdeStress.Analyzer;
using VdeStress.Common;

namespace VdeStress.Cli
{
    /// <summary>
    /// Mode C: finds the tools behind memory growth. This class runs the trials and writes the report;
    /// <see cref="BisectSearch"/> decides what to try and what the numbers prove.
    /// </summary>
    public static class BisectEngine
    {
        private static bool IsStopRequested(string sessionDir)
            => RunOrchestrator.IsStopRequested(sessionDir);

        private static void WriteProgress(string sessionDir, int stepIndex, int maxSteps, string label, string statusText, int suspectsFound)
        {
            try
            {
                Utilities.WriteJsonAtomic(Path.Combine(sessionDir, "bisect-progress.json"), new
                {
                    step_index = stepIndex,
                    max_steps = maxSteps,
                    step_label = label,
                    status = statusText,
                    suspects_found = suspectsFound,
                    updated_utc = DateTime.UtcNow.ToString("o")
                });
            }
            catch { }
        }

        public static (int ExitCode, string RunDir, ToolBisectReport Report) ExecuteBisect(StressConfig baseConfig, bool quiet = false)
        {
            string strategy = (baseConfig.BisectStrategy ?? "auto").ToLowerInvariant();
            string outRoot = string.IsNullOrWhiteSpace(baseConfig.OutputRoot)
                ? Path.Combine(Directory.GetCurrentDirectory(), "runs")
                : baseConfig.OutputRoot;
            string ts = DateTime.Now.ToString("HHmmss");
            string shortLabel = (baseConfig.RunLabel ?? "b").Length > 16 ? baseConfig.RunLabel.Substring(0, 16) : (baseConfig.RunLabel ?? "b");
            string sessionDir = Path.Combine(outRoot, $"{ts}_bis_{shortLabel}");
            // The short name carries no date, to keep the paths below it short.
            for (int n = 2; Directory.Exists(sessionDir); n++) sessionDir = Path.Combine(outRoot, $"{ts}_bis_{shortLabel}_{n}");
            string attrDir = Path.Combine(sessionDir, "attribution");
            Directory.CreateDirectory(attrDir);
            if (!quiet) Console.WriteLine($"[会话] {sessionDir}");

            // Step 0: Preflight to extract full tool tree and dependency DAG
            if (!quiet) Console.WriteLine($"[模式C] 第 0 步：正在只读解析工程工具树与依赖连线（每步时长 {baseConfig.BisectStepSeconds}s，预热 {baseConfig.BisectWarmupSeconds}s）...");
            WriteProgress(sessionDir, 0, baseConfig.BisectMaxSteps, "Preflight", "解析工具树与依赖连线", 0);

            string preTmp = Path.Combine(Path.GetTempPath(), "vdes_bpre_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            var preflight = RunOrchestrator.RunPreflight(baseConfig, preTmp, sessionDir);
            try { Directory.Delete(preTmp, true); } catch { }
            Utilities.WriteJsonAtomic(Path.Combine(sessionDir, "preflight.json"), preflight);
            if (IsStopRequested(sessionDir)) return (ExitCodes.UserAborted, sessionDir, null);
            if (!preflight.Passed)
            {
                Console.Error.WriteLine("[BISECT] 预检失败，无法执行工具级定位。");
                foreach (var err in preflight.BlockingErrors) Console.Error.WriteLine("  [阻断] " + err);
                return (ExitCodes.PreflightError, sessionDir, null);
            }

            var leafTools = preflight.Tools
                .Where(t => !t.IsBlock && !t.Disabled)
                .Select(t => t.Path)
                .ToList();

            if (!quiet) Console.WriteLine($"[模式C] 工具树解析完成：共 {leafTools.Count} 个可排查叶工具，{preflight.Dependencies.Count} 条依赖连线。");

            var report = new ToolBisectReport
            {
                StrategyUsed = strategy,
                ThresholdBytesPerRun = baseConfig.BisectLeakRateThresholdBytesPerRun
            };
            string primaryTrialDir = null;

            BisectTrial Measure(string label, IReadOnlyList<string> targets, ICollection<string> enabled)
            {
                var (step, aborted) = RunTrial(baseConfig, sessionDir, label, targets, enabled, leafTools, report.Steps.Count + 1, quiet);
                report.Steps.Add(step);
                if (!quiet && step.ExecutionValid)
                    Console.WriteLine($"[模式C - 步 {step.StepIndex}] {label}：每轮增长 {step.NetGrowthBytesPerRun:F0} B{(step.StandardErrorBytesPerRun > 0 ? $" ± {2 * step.StandardErrorBytesPerRun:F0}" : "")}（{step.RunsCompleted} 轮）");
                return Trial(step, aborted);
            }

            var search = new BisectSearch(
                leafTools,
                BisectSearch.UpstreamLeaves(leafTools, preflight.Dependencies),
                baseConfig.BisectLeakRateThresholdBytesPerRun,
                baseConfig.BisectMaxSteps,
                Measure,
                () => IsStopRequested(sessionDir));

            // Path C1: one run with every tool enabled and per-tool callbacks recorded. It only yields candidates.
            List<string> hints = null;
            if ((strategy == "auto" || strategy == "timeline") && !IsStopRequested(sessionDir))
            {
                if (!quiet) Console.WriteLine($"[模式C - 步 1] 启动全工具基线与逐工具时间线探测（运行 {baseConfig.BisectStepSeconds}s，前 {baseConfig.BisectWarmupSeconds}s 预热）...");
                WriteProgress(sessionDir, 1, baseConfig.BisectMaxSteps, "全部启用", "全工具基线与时间线探测", 0);

                var c1Cfg = TrialConfig(baseConfig, sessionDir, "c1", new List<string>());
                c1Cfg.Mode = "diagnose";
                c1Cfg.BisectStrategy = "timeline";
                var (rc, c1Dir, c1Summary) = RunOrchestrator.ExecuteRun(c1Cfg, quiet: quiet, skipPreflight: true);
                primaryTrialDir = c1Dir;

                if (rc == ExitCodes.UserAborted || IsStopRequested(sessionDir))
                {
                    report.SummaryChinese = "用户已停止工具定位。";
                    FinalizeBisectReport(baseConfig, sessionDir, report, primaryTrialDir);
                    return (ExitCodes.UserAborted, sessionDir, report);
                }

                var tl = c1Summary?.ToolTimelineAttribution;
                if (tl != null && tl.ToolCallbacksObserved && tl.Tools.Count > 0)
                {
                    // Blocks are containers; only leaf tools can be switched off one by one.
                    hints = tl.Tools
                        .Where(t => t.BytesPerRun >= baseConfig.BisectLeakRateThresholdBytesPerRun || (t.Invocations > 0 && (double)t.AttributedHandleDelta / t.Invocations >= 0.5))
                        .Select(t => t.ToolPath)
                        .Where(t => leafTools.Contains(t, StringComparer.OrdinalIgnoreCase))
                        .ToList();

                    if (hints.Count > 0 && strategy == "timeline")
                    {
                        report.StrategyUsed = "PathC1_TimelineCorrelation";
                        report.SuspectedTools = hints;
                        report.SummaryChinese = $"按每个工具运行前后的内存变化，有 {hints.Count} 个工具可疑：{string.Join("、", hints)}。这只是线索，没有做禁用验证。";
                        FinalizeBisectReport(baseConfig, sessionDir, report, primaryTrialDir);
                        return (ExitCodes.DiagCompleted, sessionDir, report);
                    }
                    if (hints.Count > 0 && !quiet) Console.WriteLine($"[模式C] 时间线给出 {hints.Count} 个候选工具，接下来逐个验证。");
                }
                else if (c1Summary != null && c1Summary.TotalRuns > 0)
                {
                    // Without per-tool callbacks this run was not disturbed by recording, so it is a valid baseline.
                    var step = BuildStepFromSummary(1, "全部启用", leafTools, new List<string>(), new List<string>(), c1Cfg, c1Summary, baseConfig.BisectLeakRateThresholdBytesPerRun);
                    report.Steps.Add(step);
                    search.ReuseBaseline(Trial(step, false));
                    if (!quiet) Console.WriteLine("[模式C] 当前 SDK 没有单工具回调，这次运行直接用作基线。");
                }
            }

            var found = search.Run(hints);
            report.StrategyUsed = hints != null && hints.Count > 0 ? "PathC1_Hints_Then_Bisect" : "PathC2_DependencyAwareBisect";
            report.BaselineRateBytesPerRun = found.BaselineRate;
            report.FrameworkRateBytesPerRun = found.FrameworkRate;
            report.ResolutionBytesPerRun = found.Resolution;
            report.FrameworkLevelLeakDetected = found.Outcome == BisectOutcome.FrameworkLeak;
            report.SuspectDetails = found.Suspects;
            report.SuspectedTools = found.Suspects.Select(x => x.ToolPath).ToList();
            report.Unresolved = found.Unresolved;
            report.CounterProofRateBytesPerRun = found.CounterProofRate;
            report.RestoredRateBytesPerRun = found.RestoredRate;
            report.CounterProofVerified = found.Verified;
            report.SummaryChinese = found.Summarize(baseConfig.BisectLeakRateThresholdBytesPerRun, leafTools.Count);
            if (!quiet) Console.WriteLine("[模式C] " + report.SummaryChinese);

            FinalizeBisectReport(baseConfig, sessionDir, report, primaryTrialDir);
            return (found.ExitCode, sessionDir, report);
        }

        private static BisectTrial Trial(BisectStepRecord s, bool aborted) =>
            new BisectTrial { BytesPerRun = s.NetGrowthBytesPerRun, StandardError = s.StandardErrorBytesPerRun, Valid = s.ExecutionValid, Aborted = aborted };

        private static StressConfig TrialConfig(StressConfig baseConfig, string sessionDir, string label, List<string> disabled)
        {
            var c = CloneConfig(baseConfig);
            c.Mode = "bisect";
            c.RunLabel = label;
            c.OutputRoot = Path.Combine(sessionDir, "t");
            c.DurationSeconds = baseConfig.BisectStepSeconds;
            c.MaxIterations = baseConfig.BisectStepIterations;
            c.WarmupSeconds = baseConfig.BisectWarmupSeconds;
            c.WarmupIterations = baseConfig.BisectWarmupIterations;
            c.BisectStrategy = "bisect";
            // Trials compare post-GC private bytes; tracing would only slow them down.
            c.UseEtwNativeTracking = false;
            c.GrowthProbes = true;
            c.UseClrMdManagedDiff = false;
            c.DisabledToolPaths = (baseConfig.DisabledToolPaths ?? new List<string>()).Concat(disabled).ToList();
            return c;
        }

        private static (BisectStepRecord Step, bool Aborted) RunTrial(
            StressConfig baseConfig,
            string sessionDir,
            string label,
            IReadOnlyList<string> targets,
            ICollection<string> enabled,
            List<string> allLeafTools,
            int stepIndex,
            bool quiet)
        {
            var disabled = allLeafTools.Where(t => !enabled.Contains(t)).ToList();
            var upstream = enabled.Except(targets, StringComparer.OrdinalIgnoreCase).ToList();

            if (!quiet)
                Console.WriteLine($"[模式C - 步 {stepIndex}/{baseConfig.BisectMaxSteps}] {label}（启用 {enabled.Count}，禁用 {disabled.Count}，时长 {baseConfig.BisectStepSeconds}s）...");
            WriteProgress(sessionDir, stepIndex, baseConfig.BisectMaxSteps, label, $"启用 {enabled.Count} 个工具", 0);

            var trialCfg = TrialConfig(baseConfig, sessionDir, $"s{stepIndex:D2}", disabled);
            var (rc, _, summary) = RunOrchestrator.ExecuteRun(trialCfg, quiet: quiet, skipPreflight: true);
            bool aborted = rc == ExitCodes.UserAborted || IsStopRequested(sessionDir);

            var step = BuildStepFromSummary(
                stepIndex, label, targets, upstream, disabled,
                trialCfg, summary, baseConfig.BisectLeakRateThresholdBytesPerRun);
            return (step, aborted);
        }

        private static BisectStepRecord BuildStepFromSummary(
            int stepIndex,
            string label,
            IReadOnlyList<string> targetEnabledTools,
            List<string> requiredUpstreams,
            List<string> disabled,
            StressConfig trialCfg,
            AnalysisSummary summary,
            double thresholdBytesPerRun)
        {
            var step = new BisectStepRecord
            {
                StepIndex = stepIndex,
                Label = label,
                EnabledTargetTools = targetEnabledTools.ToList(),
                PreservedUpstreamTools = requiredUpstreams.ToList(),
                DisabledTools = disabled
            };

            if (summary == null)
            {
                step.ExecutionValid = false;
                step.InvalidReason = "试验未能产出分析摘要";
                return step;
            }

            step.RunsCompleted = summary.TotalRuns;
            var warm = summary.AttributionLayers?.Checkpoints?.FirstOrDefault(c => c.Stage == "WarmupEnd");
            var s1 = summary.AttributionLayers?.Checkpoints?.FirstOrDefault(c => c.Stage == "Stage1_PostGc");
            int warmIter = (warm != null && warm.Iteration > 0) ? warm.Iteration : Math.Max(0, trialCfg.WarmupIterations);
            int postWarmRuns = Math.Max(1, summary.TotalRuns - warmIter);

            step.ExecutionValid = summary.TotalRuns > 0 && summary.ExceptionRuns == 0;
            if (!step.ExecutionValid)
                step.InvalidReason = $"存在异常轮次({summary.ExceptionRuns})或零轮次";

            // Both checkpoints are taken right after a forced compacting GC. The difference stays signed: trials are
            // subtracted from each other, and cutting off negative noise would turn it into apparent growth.
            if (warm == null || s1 == null)
            {
                step.ExecutionValid = false;
                if (step.InvalidReason.Length == 0) step.InvalidReason = "没有测到预热结束或运行结束时的内存";
                return step;
            }
            step.ManagedBytesPerRun = (s1.ManagedLiveBytes - warm.ManagedLiveBytes) / (double)postWarmRuns;
            step.HandleDeltaPerRun = Math.Max(0, s1.HandleCount - warm.HandleCount) / (double)postWarmRuns;

            if (summary.VmRegionDiffs != null)
            {
                long heapDelta = summary.VmRegionDiffs.Where(v => v.Category == "WindowsHeap" && v.DeltaBytes > 0).Sum(v => v.DeltaBytes);
                long vaDelta = summary.VmRegionDiffs.Where(v => v.Category == "VirtualAllocPrivate" && v.DeltaBytes > 0).Sum(v => v.DeltaBytes);
                step.HeapBytesPerRun = heapDelta / (double)postWarmRuns;
                step.VirtualAllocBytesPerRun = vaDelta / (double)postWarmRuns;
            }

            step.NetGrowthBytesPerRun = (s1.PrivateBytes - warm.PrivateBytes) / (double)postWarmRuns;
            string probesPath = Path.Combine(summary.RunDir ?? "", "attribution", GrowthProbe.FileName);
            var rate = File.Exists(probesPath) ? GrowthRate.From(Utilities.FromJson<List<GrowthProbe>>(File.ReadAllText(probesPath, Encoding.UTF8))) : null;
            if (rate != null)
            {
                step.NetGrowthBytesPerRun = rate.BytesPerRun;
                step.StandardErrorBytesPerRun = rate.StandardError;
                step.ManagedBytesPerRun = rate.ManagedBytesPerRun;
                step.HandleDeltaPerRun = Math.Max(0, rate.HandlesPerRun);
            }
            // A handle leak barely shows in private bytes; give it a weight so that the same search can find it.
            if (step.HandleDeltaPerRun >= 0.5) step.NetGrowthBytesPerRun += step.HandleDeltaPerRun * 8192.0;
            step.ExceedsThreshold = step.ExecutionValid && step.NetGrowthBytesPerRun >= Math.Max(thresholdBytesPerRun, BisectSearch.Sigmas * step.StandardErrorBytesPerRun);
            return step;
        }

        private static void CopyCoreArtifactsFromTrial(string trialDir, string sessionDir)
        {
            if (string.IsNullOrEmpty(trialDir) || !Directory.Exists(trialDir)) return;
            foreach (var f in new[] { "resolved-config.json", "environment.json", "project-hashes.json" })
            {
                string src = Path.Combine(trialDir, f);
                if (File.Exists(src)) File.Copy(src, Path.Combine(sessionDir, f), true);
            }
            string srcAttr = Path.Combine(trialDir, "attribution");
            string dstAttr = Path.Combine(sessionDir, "attribution");
            if (Directory.Exists(srcAttr))
            {
                Directory.CreateDirectory(dstAttr);
                foreach (var file in Directory.GetFiles(srcAttr))
                {
                    string name = Path.GetFileName(file);
                    if (name == "tool-bisect-report.json") continue;
                    File.Copy(file, Path.Combine(dstAttr, name), true);
                }
            }
        }

        private static void FinalizeBisectReport(StressConfig baseConfig, string sessionDir, ToolBisectReport report, string primaryTrialDir)
        {
            string attrDir = Path.Combine(sessionDir, "attribution");
            Directory.CreateDirectory(attrDir);
            Utilities.WriteJsonAtomic(Path.Combine(attrDir, "tool-bisect-report.json"), report);

            string trialsDir = Path.Combine(sessionDir, "t");
            if (string.IsNullOrEmpty(primaryTrialDir) && Directory.Exists(trialsDir))
                primaryTrialDir = Directory.GetDirectories(trialsDir).OrderBy(d => d).FirstOrDefault();
            if (!string.IsNullOrEmpty(primaryTrialDir))
                CopyCoreArtifactsFromTrial(primaryTrialDir, sessionDir);

            var cfgCopy = CloneConfig(baseConfig);
            cfgCopy.Mode = "bisect";
            Utilities.WriteJsonAtomic(Path.Combine(sessionDir, "resolved-config.json"), cfgCopy);

            var (summary, troughs, raw) = OfflineAnalyzer.AnalyzeRunDirectory(sessionDir);
            ReportGenerator.GenerateAll(sessionDir, summary, troughs, raw);
            Utilities.WriteManifestSha256(sessionDir);
        }

        private static StressConfig CloneConfig(StressConfig cfg)
        {
            return Utilities.FromJson<StressConfig>(Utilities.ToJson(cfg));
        }
    }
}
