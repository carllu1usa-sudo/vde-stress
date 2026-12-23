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
    /// - Path C1: Per-tool QPC timeline correlation (single run when tool callbacks are available)
    /// - Path C2: Dependency-aware multi-leak bisection on working copy (preserving upstream providers,
    ///   verifying valid execution to prevent false negatives, drilling into ALL leaking branches,
    ///   and performing final counter-proof verification).
    /// </summary>
    public static class BisectEngine
    {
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

            // Step 0: Preflight to extract full tool tree and dependency DAG
            string preTmp = Path.Combine(Path.GetTempPath(), "vdes_bpre_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            var preflight = RunOrchestrator.RunPreflight(baseConfig, preTmp);
            try { Directory.Delete(preTmp, true); } catch { }
            Utilities.WriteJsonAtomic(Path.Combine(sessionDir, "preflight.json"), preflight);
            if (!preflight.Passed)
            {
                Console.Error.WriteLine("[BISECT] 预检失败，无法执行工具级定位。");
                return (ExitCodes.PreflightError, sessionDir, null);
            }

            var leafTools = preflight.Tools
                .Where(t => !t.IsBlock && !t.Disabled)
                .Select(t => t.Path)
                .ToList();

            var upstreamMap = BuildUpstreamMap(preflight.Dependencies);
            var report = new ToolBisectReport
            {
                StrategyUsed = strategy,
                ThresholdBytesPerRun = baseConfig.BisectLeakRateThresholdBytesPerRun
            };

            // Path C1: Single-run timeline correlation first when strategy is auto or timeline
            if (strategy == "auto" || strategy == "timeline")
            {
                if (!quiet) Console.WriteLine("[模式C - 路径C1] 启动单次逐工具时间线归因...");
                var c1Cfg = CloneConfig(baseConfig);
                c1Cfg.Mode = "diagnose";
                c1Cfg.RunLabel = "c1";
                c1Cfg.OutputRoot = Path.Combine(sessionDir, "t");
                c1Cfg.DurationSeconds = baseConfig.BisectStepSeconds;
                c1Cfg.MaxIterations = baseConfig.BisectStepIterations;
                c1Cfg.WarmupSeconds = baseConfig.BisectWarmupSeconds;
                c1Cfg.WarmupIterations = baseConfig.BisectWarmupIterations;
                c1Cfg.BisectStrategy = "timeline";

                var (rc, c1Dir, c1Summary) = RunOrchestrator.ExecuteRun(c1Cfg, quiet: true, skipPreflight: true);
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
                        // Auto mode: verify C1 suspects via a single counter-proof step (disable suspects, confirm drop!)
                        if (!quiet) Console.WriteLine($"[模式C - 路径C1] 命中 {suspects.Count} 个候选工具，正在执行禁用反证校验...");
                        var cpStep = RunTrial(baseConfig, sessionDir, "C1_CounterProof", leafTools.Except(suspects).ToList(), leafTools, upstreamMap, 1);
                        report.Steps.Add(cpStep);
                        report.StrategyUsed = "PathC1_Timeline_With_CounterProof";
                        report.SuspectedTools = suspects;
                        report.CounterProofRateBytesPerRun = cpStep.NetGrowthBytesPerRun;
                        report.CounterProofVerified = cpStep.ExecutionValid && cpStep.NetGrowthBytesPerRun < baseConfig.BisectLeakRateThresholdBytesPerRun;
                        if (report.CounterProofVerified)
                        {
                            report.SummaryChinese = $"路径 C1 单次运行锁定 {suspects.Count} 个泄漏工具（{string.Join("、", suspects)}），禁用反证通过（速率降至 {cpStep.NetGrowthBytesPerRun:F0} B/轮）。";
                            Utilities.WriteJsonAtomic(Path.Combine(attrDir, "tool-bisect-report.json"), report);
                            Utilities.WriteJsonAtomic(Path.Combine(attrDir, "tool-timeline-attrib.json"), tl);
                            CopyCoreArtifactsFromTrial(c1Dir, sessionDir);
                            var (s, tr, r) = OfflineAnalyzer.AnalyzeRunDirectory(sessionDir);
                            ReportGenerator.GenerateAll(sessionDir, s, tr, r);
                            return (ExitCodes.DiagCompleted, sessionDir, report);
                        }
                        if (!quiet) Console.WriteLine("[模式C] 路径 C1 反证未完全清零，自动切入路径 C2（依赖感知二分）...");
                    }
                }
            }

            // ===== Path C2: Dependency-Aware Multi-Leak Bisection =====
            report.StrategyUsed = "PathC2_DependencyAwareBisect";
            int stepCounter = report.Steps.Count;

            // Step 1: Full-enabled baseline trial
            var fullStep = RunTrial(baseConfig, sessionDir, "Baseline_AllEnabled", leafTools, leafTools, upstreamMap, ++stepCounter);
            report.Steps.Add(fullStep);
            report.BaselineRateBytesPerRun = fullStep.NetGrowthBytesPerRun;

            if (!quiet) Console.WriteLine($"[二分基线] 全工具启用净增长速率 = {fullStep.NetGrowthBytesPerRun:F0} B/轮（阈值 {baseConfig.BisectLeakRateThresholdBytesPerRun:F0} B/轮）");

            if (!fullStep.ExceedsThreshold)
            {
                report.SummaryChinese = $"基线短跑增长速率（{fullStep.NetGrowthBytesPerRun:F0} B/轮）未超阈值（{baseConfig.BisectLeakRateThresholdBytesPerRun:F0} B/轮），未复现显著泄漏。";
                FinalizeBisectReport(baseConfig, sessionDir, report, null);
                return (ExitCodes.DiagCompleted, sessionDir, report);
            }

            // Identify root/shared upstream tools that many downstream tools depend on
            // First check if disabling ALL leaf tools still leaks (framework-level leak!)
            var zeroStep = RunTrial(baseConfig, sessionDir, "FrameworkCheck_AllDisabled", new List<string>(), leafTools, upstreamMap, ++stepCounter);
            report.Steps.Add(zeroStep);
            double frameworkRate = Math.Max(0.0, zeroStep.NetGrowthBytesPerRun);
            if (zeroStep.ExceedsThreshold && frameworkRate >= fullStep.NetGrowthBytesPerRun * 0.7)
            {
                report.FrameworkLevelLeakDetected = true;
                report.SummaryChinese = $"禁用全部 {leafTools.Count} 个叶工具后仍以 {frameworkRate:F0} B/轮增长，判定为底座/框架级泄漏而非单个工具问题。";
                FinalizeBisectReport(baseConfig, sessionDir, report, null);
                return (ExitCodes.DiagCompleted, sessionDir, report);
            }

            // Measure upstream-only root providers (tools with no upstream of their own that others depend on)
            var sharedProviders = leafTools
                .Where(t => preflight.Dependencies.Any(d => d.FromTool.Equals(t, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            double providerBaselineRate = frameworkRate;
            var suspectsFound = new List<string>();

            if (sharedProviders.Count > 0 && sharedProviders.Count < leafTools.Count)
            {
                var provStep = RunTrial(baseConfig, sessionDir, "SharedUpstreamsOnly", sharedProviders, leafTools, upstreamMap, ++stepCounter);
                report.Steps.Add(provStep);
                providerBaselineRate = Math.Max(frameworkRate, provStep.NetGrowthBytesPerRun);
                if (provStep.NetGrowthBytesPerRun - frameworkRate >= baseConfig.BisectLeakRateThresholdBytesPerRun)
                {
                    // One of the shared upstream providers itself is leaking: bisect them separately
                    BisectRecursive(baseConfig, sessionDir, sharedProviders, leafTools, upstreamMap, frameworkRate, ref stepCounter, report, suspectsFound, quiet);
                }
            }

            // Now recursively bisect all non-provider downstream tools (always keeping required upstream providers enabled!)
            var downstreamCandidates = leafTools.Except(sharedProviders, StringComparer.OrdinalIgnoreCase).ToList();
            if (downstreamCandidates.Count > 0)
            {
                BisectRecursive(baseConfig, sessionDir, downstreamCandidates, leafTools, upstreamMap, providerBaselineRate, ref stepCounter, report, suspectsFound, quiet);
            }

            report.SuspectedTools = suspectsFound.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            // Counter-proof step: disable ONLY suspected tools (keep all non-suspected tools enabled)
            if (report.SuspectedTools.Count > 0)
            {
                var remainingEnabled = leafTools.Except(report.SuspectedTools, StringComparer.OrdinalIgnoreCase).ToList();
                var cpStep = RunTrial(baseConfig, sessionDir, "CounterProof_DisableSuspects", remainingEnabled, leafTools, upstreamMap, ++stepCounter);
                report.Steps.Add(cpStep);
                report.CounterProofRateBytesPerRun = cpStep.NetGrowthBytesPerRun;
                report.CounterProofVerified = cpStep.ExecutionValid && (cpStep.NetGrowthBytesPerRun - frameworkRate) < baseConfig.BisectLeakRateThresholdBytesPerRun;
            }

            report.SummaryChinese = report.SuspectedTools.Count > 0
                ? $"依赖感知二分共执行 {report.Steps.Count} 步，锁定 {report.SuspectedTools.Count} 个泄漏工具：{string.Join("、", report.SuspectedTools)}；禁用反证速率 {report.CounterProofRateBytesPerRun:F0} B/轮（{(report.CounterProofVerified ? "反证通过" : "仍有残余增长")}）。"
                : $"二分完成（{report.Steps.Count} 步），未能归结到单个叶工具，请结合模式 B 原生调用栈排查公共框架或组合交互。";

            FinalizeBisectReport(baseConfig, sessionDir, report, null);
            return (ExitCodes.DiagCompleted, sessionDir, report);
        }

        private static void BisectRecursive(
            StressConfig baseConfig,
            string sessionDir,
            List<string> candidates,
            List<string> allLeafTools,
            Dictionary<string, HashSet<string>> upstreamMap,
            double backgroundRateBytesPerRun,
            ref int stepCounter,
            ToolBisectReport report,
            List<string> suspectsFound,
            bool quiet)
        {
            if (candidates.Count == 0 || stepCounter >= baseConfig.BisectMaxSteps) return;

            if (candidates.Count == 1)
            {
                suspectsFound.Add(candidates[0]);
                if (!quiet) Console.WriteLine($"[二分命中] 锁定可疑工具: {candidates[0]}");
                return;
            }

            int mid = candidates.Count / 2;
            var left = candidates.Take(mid).ToList();
            var right = candidates.Skip(mid).ToList();

            var leftStep = RunTrial(baseConfig, sessionDir, $"Split_L({left.Count})", left, allLeafTools, upstreamMap, ++stepCounter);
            report.Steps.Add(leftStep);
            double leftExcess = leftStep.NetGrowthBytesPerRun - backgroundRateBytesPerRun;
            bool leftLeaks = leftStep.ExecutionValid && leftExcess >= baseConfig.BisectLeakRateThresholdBytesPerRun;
            leftStep.ExceedsThreshold = leftLeaks;
            if (!quiet) Console.WriteLine($"  Step #{leftStep.StepIndex} {leftStep.Label}: {leftStep.NetGrowthBytesPerRun:F0} B/轮 (超基线 {leftExcess:+0;-0}) => {(leftLeaks ? "下钻" : "安全")}");

            if (stepCounter >= baseConfig.BisectMaxSteps) return;

            var rightStep = RunTrial(baseConfig, sessionDir, $"Split_R({right.Count})", right, allLeafTools, upstreamMap, ++stepCounter);
            report.Steps.Add(rightStep);
            double rightExcess = rightStep.NetGrowthBytesPerRun - backgroundRateBytesPerRun;
            bool rightLeaks = rightStep.ExecutionValid && rightExcess >= baseConfig.BisectLeakRateThresholdBytesPerRun;
            rightStep.ExceedsThreshold = rightLeaks;
            if (!quiet) Console.WriteLine($"  Step #{rightStep.StepIndex} {rightStep.Label}: {rightStep.NetGrowthBytesPerRun:F0} B/轮 (超基线 {rightExcess:+0;-0}) => {(rightLeaks ? "下钻" : "安全")}");

            // Multi-leak support: drill down into EVERY leaking branch!
            if (leftLeaks)
                BisectRecursive(baseConfig, sessionDir, left, allLeafTools, upstreamMap, backgroundRateBytesPerRun, ref stepCounter, report, suspectsFound, quiet);
            if (rightLeaks)
                BisectRecursive(baseConfig, sessionDir, right, allLeafTools, upstreamMap, backgroundRateBytesPerRun, ref stepCounter, report, suspectsFound, quiet);
        }

        private static BisectStepRecord RunTrial(
            StressConfig baseConfig,
            string sessionDir,
            string label,
            List<string> targetEnabledTools,
            List<string> allLeafTools,
            Dictionary<string, HashSet<string>> upstreamMap,
            int stepIndex)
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

            var trialCfg = CloneConfig(baseConfig);
            trialCfg.Mode = "bisect";
            trialCfg.RunLabel = $"s{stepIndex:D2}";
            trialCfg.OutputRoot = Path.Combine(sessionDir, "t");
            trialCfg.DurationSeconds = baseConfig.BisectStepSeconds;
            trialCfg.MaxIterations = baseConfig.BisectStepIterations;
            trialCfg.WarmupSeconds = baseConfig.BisectWarmupSeconds;
            trialCfg.WarmupIterations = baseConfig.BisectWarmupIterations;
            trialCfg.BisectStrategy = "bisect";
            trialCfg.UseEtwNativeTracking = baseConfig.UseEtwNativeTracking && Common.Win32Native.IsAdministrator();
            trialCfg.UseClrMdManagedDiff = false; // keep bisection steps fast; use 6-bucket + VM/Handle + ETW
            trialCfg.DisabledToolPaths = disabled;

            var (rc, trialDir, summary) = RunOrchestrator.ExecuteRun(trialCfg, quiet: true, skipPreflight: true);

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
            int postWarmRuns = Math.Max(1, summary.TotalRuns - Math.Max(0, trialCfg.WarmupIterations));
            step.ExecutionValid = summary.TotalRuns > 0 && summary.ExceptionRuns == 0;
            if (!step.ExecutionValid)
                step.InvalidReason = $"存在异常轮次({summary.ExceptionRuns})或零轮次";

            // High-SNR growth rate: prefer ETW AIFO attributed bytes if elevated, else Stage1-WarmupEnd Private + VM + Managed + Handles
            double netBytes = 0;
            if (summary.NativeAllocTop != null && summary.NativeAllocTop.IsElevated && summary.NativeAllocTop.AttributedNativeBytes > 0)
            {
                netBytes += summary.NativeAllocTop.AttributedNativeBytes;
            }
            else if (summary.AttributionLayers?.Breakdown != null)
            {
                var b = summary.AttributionLayers.Breakdown;
                // Use Post-GC private growth (Stage1 - WarmupEnd) to eliminate transient GC sawtooth noise!
                var warm = summary.AttributionLayers.Checkpoints.FirstOrDefault(c => c.Stage == "WarmupEnd");
                var s1 = summary.AttributionLayers.Checkpoints.FirstOrDefault(c => c.Stage == "Stage1_PostGc");
                if (warm != null && s1 != null)
                {
                    netBytes = Math.Max(0, s1.PrivateBytes - warm.PrivateBytes);
                    step.ManagedBytesPerRun = Math.Max(0, s1.ManagedLiveBytes - warm.ManagedLiveBytes) / (double)postWarmRuns;
                    step.HandleDeltaPerRun = Math.Max(0, s1.HandleCount - warm.HandleCount) / (double)postWarmRuns;
                }
            }

            if (summary.VmRegionDiffs != null)
            {
                long heapDelta = summary.VmRegionDiffs.Where(v => v.Category == "WindowsHeap" && v.DeltaBytes > 0).Sum(v => v.DeltaBytes);
                long vaDelta = summary.VmRegionDiffs.Where(v => v.Category == "VirtualAllocPrivate" && v.DeltaBytes > 0).Sum(v => v.DeltaBytes);
                step.HeapBytesPerRun = heapDelta / (double)postWarmRuns;
                step.VirtualAllocBytesPerRun = vaDelta / (double)postWarmRuns;
            }

            // Include handle leak synthetic weight if pure handle leak
            if (step.HandleDeltaPerRun >= 0.5 && netBytes < baseConfig.BisectLeakRateThresholdBytesPerRun * postWarmRuns)
            {
                netBytes = Math.Max(netBytes, step.HandleDeltaPerRun * postWarmRuns * 8192.0);
            }

            step.NetGrowthBytesPerRun = netBytes / postWarmRuns;
            step.ExceedsThreshold = step.ExecutionValid && step.NetGrowthBytesPerRun >= baseConfig.BisectLeakRateThresholdBytesPerRun;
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

            // Copy baseline trial artifacts into session root so OfflineAnalyzer generates a complete HTML report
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
