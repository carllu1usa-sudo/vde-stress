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
    /// Mode C (P0) Tool-Level Memory Growth Localization Engine:
    /// - Path C1: Per-tool QPC timeline correlation (single run when tool callbacks are available;
    ///   when callbacks are unavailable, seamlessly reuses C1's all-enabled result as Baseline Step 1 so zero time is wasted!)
    /// - Path C2: Dependency-aware multi-leak bisection on working copy (preserving upstream providers,
    ///   verifying valid execution to prevent false negatives, drilling into ALL leaking branches,
    ///   supporting graceful stop.flag cancellation, writing live bisect-progress.json for GUI updates,
    ///   and performing final counter-proof verification).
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

            var upstreamMap = BuildUpstreamMap(preflight.Dependencies);
            var report = new ToolBisectReport
            {
                StrategyUsed = strategy,
                ThresholdBytesPerRun = baseConfig.BisectLeakRateThresholdBytesPerRun
            };

            BisectStepRecord reusableBaselineStep = null;
            string primaryTrialDir = null;

            // Path C1: Single-run timeline correlation first when strategy is auto or timeline
            if ((strategy == "auto" || strategy == "timeline") && !IsStopRequested(sessionDir))
            {
                if (!quiet) Console.WriteLine($"[模式C - 步 1] 启动全工具基线与逐工具时间线探测（运行 {baseConfig.BisectStepSeconds}s，前 {baseConfig.BisectWarmupSeconds}s 预热，关闭 ETW 以保高速与高信噪比）...");
                WriteProgress(sessionDir, 1, baseConfig.BisectMaxSteps, "Baseline_C1", "全工具基线与时间线探测", 0);

                var c1Cfg = CloneConfig(baseConfig);
                c1Cfg.Mode = "diagnose";
                c1Cfg.RunLabel = "c1";
                c1Cfg.OutputRoot = Path.Combine(sessionDir, "t");
                c1Cfg.DurationSeconds = baseConfig.BisectStepSeconds;
                c1Cfg.MaxIterations = baseConfig.BisectStepIterations;
                c1Cfg.WarmupSeconds = baseConfig.BisectWarmupSeconds;
                c1Cfg.WarmupIterations = baseConfig.BisectWarmupIterations;
                c1Cfg.BisectStrategy = "timeline";
                // Keep Mode C steps fast & high-SNR (post-GC private delta + VM + handles; avoid 2.5x ETW overhead & ETL merge on every step!)
                c1Cfg.UseEtwNativeTracking = false;
                c1Cfg.UseClrMdManagedDiff = false;

                var (rc, c1Dir, c1Summary) = RunOrchestrator.ExecuteRun(c1Cfg, quiet: quiet, skipPreflight: true);
                primaryTrialDir = c1Dir;

                if (rc == ExitCodes.UserAborted || IsStopRequested(sessionDir))
                {
                    report.SummaryChinese = "用户已优雅停止工具定位任务。";
                    FinalizeBisectReport(baseConfig, sessionDir, report, primaryTrialDir);
                    return (ExitCodes.UserAborted, sessionDir, report);
                }

                var tl = c1Summary?.ToolTimelineAttribution;
                if (tl != null && tl.ToolCallbacksObserved && tl.Tools.Count > 0)
                {
                    var suspects = tl.Tools
                        .Where(t => t.BytesPerRun >= baseConfig.BisectLeakRateThresholdBytesPerRun || (t.Invocations > 0 && (double)t.AttributedHandleDelta / t.Invocations >= 0.5))
                        .Select(t => t.ToolPath)
                        .ToList();

                    if (suspects.Count > 0 && strategy == "timeline")
                    {
                        report.StrategyUsed = "PathC1_TimelineCorrelation";
                        report.SuspectedTools = suspects;
                        report.SummaryChinese = $"路径 C1（逐工具时间线关联）单次运行锁定 {suspects.Count} 个可疑工具：{string.Join("、", suspects)}。";
                        Utilities.WriteJsonAtomic(Path.Combine(attrDir, "tool-bisect-report.json"), report);
                        Utilities.WriteJsonAtomic(Path.Combine(attrDir, "tool-timeline-attrib.json"), tl);
                        CopyCoreArtifactsFromTrial(c1Dir, sessionDir);
                        var (s, tr, r) = OfflineAnalyzer.AnalyzeRunDirectory(sessionDir);
                        ReportGenerator.GenerateAll(sessionDir, s, tr, r);
                        return (ExitCodes.DiagCompleted, sessionDir, report);
                    }
                    else if (suspects.Count > 0 && strategy == "auto")
                    {
                        if (!quiet) Console.WriteLine($"[模式C - 路径C1] 命中 {suspects.Count} 个候选工具，正在执行禁用反证校验...");
                        var (cpStep, cpAborted) = RunTrial(baseConfig, sessionDir, "C1_CounterProof", leafTools.Except(suspects).ToList(), leafTools, upstreamMap, 1, quiet);
                        report.Steps.Add(cpStep);
                        report.StrategyUsed = "PathC1_Timeline_With_CounterProof";
                        report.SuspectedTools = suspects;
                        report.CounterProofRateBytesPerRun = cpStep.NetGrowthBytesPerRun;
                        report.CounterProofVerified = cpStep.ExecutionValid && cpStep.NetGrowthBytesPerRun < baseConfig.BisectLeakRateThresholdBytesPerRun;
                        if (report.CounterProofVerified || cpAborted)
                        {
                            report.SummaryChinese = cpAborted
                                ? "用户已优雅停止工具定位任务。"
                                : $"路径 C1 单次运行锁定 {suspects.Count} 个泄漏工具（{string.Join("、", suspects)}），禁用反证通过（速率降至 {cpStep.NetGrowthBytesPerRun:F0} B/轮）。";
                            Utilities.WriteJsonAtomic(Path.Combine(attrDir, "tool-bisect-report.json"), report);
                            Utilities.WriteJsonAtomic(Path.Combine(attrDir, "tool-timeline-attrib.json"), tl);
                            CopyCoreArtifactsFromTrial(c1Dir, sessionDir);
                            var (s, tr, r) = OfflineAnalyzer.AnalyzeRunDirectory(sessionDir);
                            ReportGenerator.GenerateAll(sessionDir, s, tr, r);
                            return (cpAborted ? ExitCodes.UserAborted : ExitCodes.DiagCompleted, sessionDir, report);
                        }
                        if (!quiet) Console.WriteLine("[模式C] 路径 C1 反证未完全清零，自动切入路径 C2（依赖感知二分）...");
                    }
                }
                else
                {
                    // VDE RunToolsWithFastGraph does not emit per-tool callbacks:
                    // REUSE this all-enabled run directly as Baseline Step 1 so ZERO time is wasted!
                    if (c1Summary != null && c1Summary.TotalRuns > 0)
                    {
                        reusableBaselineStep = BuildStepFromSummary(
                            stepIndex: 1,
                            label: "Baseline_AllEnabled",
                            targetEnabledTools: leafTools,
                            requiredUpstreams: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                            disabled: new List<string>(),
                            trialCfg: c1Cfg,
                            summary: c1Summary,
                            thresholdBytesPerRun: baseConfig.BisectLeakRateThresholdBytesPerRun);
                        if (!quiet) Console.WriteLine("[模式C] 当前 SDK 未触发单工具回调，已直接复用本次全工具运行作为二分基线，无缝切入路径 C2（依赖感知二分）！");
                    }
                }
            }

            // ===== Path C2: Dependency-Aware Multi-Leak Bisection =====
            report.StrategyUsed = "PathC2_DependencyAwareBisect";
            int stepCounter = report.Steps.Count;
            bool aborted = IsStopRequested(sessionDir);

            // Step 1: Full-enabled baseline trial (reused from C1 if available!)
            BisectStepRecord fullStep;
            if (reusableBaselineStep != null)
            {
                stepCounter = Math.Max(stepCounter + 1, reusableBaselineStep.StepIndex);
                reusableBaselineStep.StepIndex = stepCounter;
                fullStep = reusableBaselineStep;
            }
            else
            {
                var res = RunTrial(baseConfig, sessionDir, "Baseline_AllEnabled", leafTools, leafTools, upstreamMap, ++stepCounter, quiet);
                fullStep = res.Step;
                aborted = aborted || res.Aborted;
            }
            report.Steps.Add(fullStep);
            report.BaselineRateBytesPerRun = fullStep.NetGrowthBytesPerRun;

            if (!quiet) Console.WriteLine($"[二分基线] 全工具启用净增长速率 = {fullStep.NetGrowthBytesPerRun:F0} B/轮（已完成 {fullStep.RunsCompleted} 轮，判定阈值 {baseConfig.BisectLeakRateThresholdBytesPerRun:F0} B/轮）");

            if (aborted)
            {
                report.SummaryChinese = $"用户已优雅停止（已完成 {report.Steps.Count} 步）。";
                FinalizeBisectReport(baseConfig, sessionDir, report, primaryTrialDir);
                return (ExitCodes.UserAborted, sessionDir, report);
            }

            if (!fullStep.ExceedsThreshold)
            {
                report.SummaryChinese = $"基线短跑增长速率（{fullStep.NetGrowthBytesPerRun:F0} B/轮）未超阈值（{baseConfig.BisectLeakRateThresholdBytesPerRun:F0} B/轮），未复现显著泄漏（可适当增加单步时长至 5 分钟再试）。";
                FinalizeBisectReport(baseConfig, sessionDir, report, primaryTrialDir);
                return (ExitCodes.DiagCompleted, sessionDir, report);
            }

            // Adaptive branch split threshold so multi-source moderate leaks (e.g. 2 tools x 3 KB/run = 6 KB/run) still get caught
            double branchThreshold = Math.Min(
                baseConfig.BisectLeakRateThresholdBytesPerRun,
                Math.Max(2048.0, fullStep.NetGrowthBytesPerRun * 0.28));

            // Step 2: Check if disabling ALL leaf tools still leaks (framework-level leak!)
            var zeroRes = RunTrial(baseConfig, sessionDir, "FrameworkCheck_AllDisabled", new List<string>(), leafTools, upstreamMap, ++stepCounter, quiet);
            var zeroStep = zeroRes.Step;
            report.Steps.Add(zeroStep);
            if (zeroRes.Aborted || IsStopRequested(sessionDir))
            {
                report.SummaryChinese = $"用户已优雅停止（已完成 {report.Steps.Count} 步）。";
                FinalizeBisectReport(baseConfig, sessionDir, report, primaryTrialDir);
                return (ExitCodes.UserAborted, sessionDir, report);
            }

            double frameworkRate = Math.Max(0.0, zeroStep.NetGrowthBytesPerRun);
            if (!quiet) Console.WriteLine($"[底座排查] 全工具禁用净增长速率 = {frameworkRate:F0} B/轮");

            if (zeroStep.ExceedsThreshold && frameworkRate >= fullStep.NetGrowthBytesPerRun * 0.7)
            {
                report.FrameworkLevelLeakDetected = true;
                report.SummaryChinese = $"禁用全部 {leafTools.Count} 个叶工具后仍以 {frameworkRate:F0} B/轮增长，判定为底座/框架级泄漏而非单个工具问题。";
                FinalizeBisectReport(baseConfig, sessionDir, report, primaryTrialDir);
                return (ExitCodes.DiagCompleted, sessionDir, report);
            }

            // Measure upstream-only root providers (tools that other tools depend on)
            var sharedProviders = leafTools
                .Where(t => preflight.Dependencies.Any(d => d.FromTool.Equals(t, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            double providerBaselineRate = frameworkRate;
            var suspectsFound = new List<string>();

            if (sharedProviders.Count > 0 && sharedProviders.Count < leafTools.Count && !IsStopRequested(sessionDir))
            {
                var provRes = RunTrial(baseConfig, sessionDir, "SharedUpstreamsOnly", sharedProviders, leafTools, upstreamMap, ++stepCounter, quiet);
                var provStep = provRes.Step;
                report.Steps.Add(provStep);
                if (provRes.Aborted || IsStopRequested(sessionDir))
                {
                    report.SummaryChinese = $"用户已优雅停止（已完成 {report.Steps.Count} 步）。";
                    FinalizeBisectReport(baseConfig, sessionDir, report, primaryTrialDir);
                    return (ExitCodes.UserAborted, sessionDir, report);
                }

                providerBaselineRate = Math.Max(frameworkRate, provStep.NetGrowthBytesPerRun);
                if (!quiet) Console.WriteLine($"[上游基线] 仅启 {sharedProviders.Count} 个公共上游工具 = {provStep.NetGrowthBytesPerRun:F0} B/轮");

                if (provStep.NetGrowthBytesPerRun - frameworkRate >= branchThreshold)
                {
                    BisectRecursive(baseConfig, sessionDir, sharedProviders, leafTools, upstreamMap, frameworkRate, branchThreshold, ref stepCounter, report, suspectsFound, quiet);
                }
            }

            // Recursively bisect all non-provider downstream tools (always keeping required upstream providers enabled!)
            var downstreamCandidates = leafTools.Except(sharedProviders, StringComparer.OrdinalIgnoreCase).ToList();
            if (downstreamCandidates.Count > 0 && !IsStopRequested(sessionDir))
            {
                BisectRecursive(baseConfig, sessionDir, downstreamCandidates, leafTools, upstreamMap, providerBaselineRate, branchThreshold, ref stepCounter, report, suspectsFound, quiet);
            }

            report.SuspectedTools = suspectsFound.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            // Counter-proof step: disable ONLY suspected tools (keep all non-suspected tools enabled)
            if (report.SuspectedTools.Count > 0 && !IsStopRequested(sessionDir))
            {
                var remainingEnabled = leafTools.Except(report.SuspectedTools, StringComparer.OrdinalIgnoreCase).ToList();
                var cpRes = RunTrial(baseConfig, sessionDir, "CounterProof_DisableSuspects", remainingEnabled, leafTools, upstreamMap, ++stepCounter, quiet);
                var cpStep = cpRes.Step;
                report.Steps.Add(cpStep);
                report.CounterProofRateBytesPerRun = cpStep.NetGrowthBytesPerRun;
                report.CounterProofVerified = cpStep.ExecutionValid && (cpStep.NetGrowthBytesPerRun - frameworkRate) < baseConfig.BisectLeakRateThresholdBytesPerRun;
                if (!quiet) Console.WriteLine($"[反证校验] 仅禁用锁定的 {report.SuspectedTools.Count} 个工具后速率 = {cpStep.NetGrowthBytesPerRun:F0} B/轮 => {(report.CounterProofVerified ? "反证通过！" : "仍有残余增长")}");
            }

            bool endedByStop = IsStopRequested(sessionDir);
            report.SummaryChinese = report.SuspectedTools.Count > 0
                ? $"依赖感知二分共执行 {report.Steps.Count} 步，锁定 {report.SuspectedTools.Count} 个泄漏工具：{string.Join("、", report.SuspectedTools)}；禁用反证速率 {report.CounterProofRateBytesPerRun:F0} B/轮（{(report.CounterProofVerified ? "反证通过" : "仍有残余增长")}）。"
                : (endedByStop
                    ? $"用户已优雅停止（共执行 {report.Steps.Count} 步，已保存中间步骤报告）。"
                    : $"二分完成（{report.Steps.Count} 步），未能归结到单个叶工具，请结合模式 B 原生调用栈排查公共框架或组合交互。");

            FinalizeBisectReport(baseConfig, sessionDir, report, primaryTrialDir);
            return (endedByStop ? ExitCodes.UserAborted : ExitCodes.DiagCompleted, sessionDir, report);
        }

        private static void BisectRecursive(
            StressConfig baseConfig,
            string sessionDir,
            List<string> candidates,
            List<string> allLeafTools,
            Dictionary<string, HashSet<string>> upstreamMap,
            double backgroundRateBytesPerRun,
            double branchThreshold,
            ref int stepCounter,
            ToolBisectReport report,
            List<string> suspectsFound,
            bool quiet)
        {
            if (candidates.Count == 0 || stepCounter >= baseConfig.BisectMaxSteps || IsStopRequested(sessionDir)) return;

            if (candidates.Count == 1)
            {
                suspectsFound.Add(candidates[0]);
                if (!quiet) Console.WriteLine($"[二分命中] 锁定可疑工具: {candidates[0]}");
                return;
            }

            int mid = candidates.Count / 2;
            var left = candidates.Take(mid).ToList();
            var right = candidates.Skip(mid).ToList();

            var leftRes = RunTrial(baseConfig, sessionDir, $"Split_L({left.Count})", left, allLeafTools, upstreamMap, ++stepCounter, quiet);
            var leftStep = leftRes.Step;
            report.Steps.Add(leftStep);
            double leftExcess = leftStep.NetGrowthBytesPerRun - backgroundRateBytesPerRun;
            bool leftLeaks = leftStep.ExecutionValid && leftExcess >= branchThreshold;
            leftStep.ExceedsThreshold = leftLeaks;
            if (!quiet) Console.WriteLine($"  Step #{leftStep.StepIndex} {leftStep.Label}: {leftStep.NetGrowthBytesPerRun:F0} B/轮 (超基线 {leftExcess:+0;-0}) => {(leftLeaks ? "下钻" : "安全")}");

            if (leftRes.Aborted || stepCounter >= baseConfig.BisectMaxSteps || IsStopRequested(sessionDir)) return;

            var rightRes = RunTrial(baseConfig, sessionDir, $"Split_R({right.Count})", right, allLeafTools, upstreamMap, ++stepCounter, quiet);
            var rightStep = rightRes.Step;
            report.Steps.Add(rightStep);
            double rightExcess = rightStep.NetGrowthBytesPerRun - backgroundRateBytesPerRun;
            bool rightLeaks = rightStep.ExecutionValid && rightExcess >= branchThreshold;
            rightStep.ExceedsThreshold = rightLeaks;
            if (!quiet) Console.WriteLine($"  Step #{rightStep.StepIndex} {rightStep.Label}: {rightStep.NetGrowthBytesPerRun:F0} B/轮 (超基线 {rightExcess:+0;-0}) => {(rightLeaks ? "下钻" : "安全")}");

            if (rightRes.Aborted || IsStopRequested(sessionDir)) return;

            // Multi-leak support: drill down into EVERY leaking branch!
            if (leftLeaks)
                BisectRecursive(baseConfig, sessionDir, left, allLeafTools, upstreamMap, backgroundRateBytesPerRun, branchThreshold, ref stepCounter, report, suspectsFound, quiet);
            if (rightLeaks)
                BisectRecursive(baseConfig, sessionDir, right, allLeafTools, upstreamMap, backgroundRateBytesPerRun, branchThreshold, ref stepCounter, report, suspectsFound, quiet);
        }

        private static (BisectStepRecord Step, bool Aborted) RunTrial(
            StressConfig baseConfig,
            string sessionDir,
            string label,
            List<string> targetEnabledTools,
            List<string> allLeafTools,
            Dictionary<string, HashSet<string>> upstreamMap,
            int stepIndex,
            bool quiet)
        {
            // Compute transitive required upstream providers so targetEnabledTools execute validly!
            var requiredUpstreams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targetSet = new HashSet<string>(targetEnabledTools, StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>(targetEnabledTools);
            while (queue.Count > 0)
            {
                string cur = queue.Dequeue();
                if (upstreamMap.TryGetValue(cur, out var ups))
                {
                    foreach (var u in ups)
                    {
                        if (!targetSet.Contains(u) && requiredUpstreams.Add(u))
                            queue.Enqueue(u);
                    }
                }
            }

            var finalEnabled = new HashSet<string>(targetSet, StringComparer.OrdinalIgnoreCase);
            foreach (var u in requiredUpstreams) finalEnabled.Add(u);

            var disabled = allLeafTools.Where(t => !finalEnabled.Contains(t)).ToList();

            if (!quiet)
                Console.WriteLine($"[模式C - 步 {stepIndex}/{baseConfig.BisectMaxSteps}] 开始 {label}（启用目标 {targetEnabledTools.Count} + 保留上游 {requiredUpstreams.Count} / 禁用 {disabled.Count}，时长 {baseConfig.BisectStepSeconds}s）...");
            WriteProgress(sessionDir, stepIndex, baseConfig.BisectMaxSteps, label, $"启用 {targetEnabledTools.Count} 工具 (+{requiredUpstreams.Count} 上游)", 0);

            var trialCfg = CloneConfig(baseConfig);
            trialCfg.Mode = "bisect";
            trialCfg.RunLabel = $"s{stepIndex:D2}";
            trialCfg.OutputRoot = Path.Combine(sessionDir, "t");
            trialCfg.DurationSeconds = baseConfig.BisectStepSeconds;
            trialCfg.MaxIterations = baseConfig.BisectStepIterations;
            trialCfg.WarmupSeconds = baseConfig.BisectWarmupSeconds;
            trialCfg.WarmupIterations = baseConfig.BisectWarmupIterations;
            trialCfg.BisectStrategy = "bisect";
            // Disable slow ETW & ClrMD during bisect iterations so each trial runs at full native speed with zero ETL overhead
            trialCfg.UseEtwNativeTracking = false;
            trialCfg.UseClrMdManagedDiff = false;
            trialCfg.DisabledToolPaths = disabled;

            var (rc, trialDir, summary) = RunOrchestrator.ExecuteRun(trialCfg, quiet: quiet, skipPreflight: true);
            bool aborted = rc == ExitCodes.UserAborted || IsStopRequested(sessionDir);

            var step = BuildStepFromSummary(
                stepIndex, label, targetEnabledTools, requiredUpstreams, disabled,
                trialCfg, summary, baseConfig.BisectLeakRateThresholdBytesPerRun);

            return (step, aborted);
        }

        private static BisectStepRecord BuildStepFromSummary(
            int stepIndex,
            string label,
            List<string> targetEnabledTools,
            HashSet<string> requiredUpstreams,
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

            // High-SNR growth rate: Post-GC private floor delta (Stage1_PostGc - WarmupEnd), both captured right after forced compact GC!
            double netBytes = 0;
            if (warm != null && s1 != null)
            {
                netBytes = Math.Max(0, s1.PrivateBytes - warm.PrivateBytes);
                step.ManagedBytesPerRun = Math.Max(0, s1.ManagedLiveBytes - warm.ManagedLiveBytes) / (double)postWarmRuns;
                step.HandleDeltaPerRun = Math.Max(0, s1.HandleCount - warm.HandleCount) / (double)postWarmRuns;
            }

            if (summary.NativeAllocTop != null && summary.NativeAllocTop.IsElevated && summary.NativeAllocTop.AttributedNativeBytes > netBytes)
            {
                netBytes = summary.NativeAllocTop.AttributedNativeBytes;
            }

            if (summary.VmRegionDiffs != null)
            {
                long heapDelta = summary.VmRegionDiffs.Where(v => v.Category == "WindowsHeap" && v.DeltaBytes > 0).Sum(v => v.DeltaBytes);
                long vaDelta = summary.VmRegionDiffs.Where(v => v.Category == "VirtualAllocPrivate" && v.DeltaBytes > 0).Sum(v => v.DeltaBytes);
                step.HeapBytesPerRun = heapDelta / (double)postWarmRuns;
                step.VirtualAllocBytesPerRun = vaDelta / (double)postWarmRuns;
            }

            // Include handle leak synthetic weight if pure handle leak
            if (step.HandleDeltaPerRun >= 0.5 && netBytes < thresholdBytesPerRun * postWarmRuns)
            {
                netBytes = Math.Max(netBytes, step.HandleDeltaPerRun * postWarmRuns * 8192.0);
            }

            step.NetGrowthBytesPerRun = netBytes / postWarmRuns;
            step.ExceedsThreshold = step.ExecutionValid && step.NetGrowthBytesPerRun >= thresholdBytesPerRun;
            return step;
        }

        private static Dictionary<string, HashSet<string>> BuildUpstreamMap(List<ToolDependencyEdge> edges)
        {
            var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            if (edges == null) return map;
            foreach (var e in edges)
            {
                if (string.IsNullOrEmpty(e.FromTool) || string.IsNullOrEmpty(e.ToTool)) continue;
                if (!map.TryGetValue(e.ToTool, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    map[e.ToTool] = set;
                }
                set.Add(e.FromTool);
            }
            return map;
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
