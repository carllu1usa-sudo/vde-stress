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
    /// Executes a sequence of heterogeneous .tolb test tasks one by one with full process isolation,
    /// optional scheduled start time, graceful stop.flag handling, and a unified batch HTML summary report.
    /// </summary>
    public static class ScheduleRunner
    {
        private static bool IsStopRequested(string sessionDir)
            => !string.IsNullOrEmpty(sessionDir) && File.Exists(Path.Combine(sessionDir, "stop.flag"));

        public static (int ExitCode, string SessionDir, ScheduleRunStatus Status) Execute(ScheduledTaskPlan plan, string overrideOutputRoot = null, bool quiet = false)
        {
            if (plan == null || plan.Tasks == null || plan.Tasks.Count == 0)
            {
                Console.Error.WriteLine("[计划任务] 计划中没有可运行的任务。");
                return (ExitCodes.PreflightError, "", null);
            }

            if (!ScheduleTimeHelper.TryResolveStartTime(plan.StartAtLocal, DateTime.Now, out DateTime? targetLocal, out string timeErr))
            {
                Console.Error.WriteLine("[计划任务] " + timeErr);
                return (ExitCodes.PreflightError, "", null);
            }

            string outRoot = !string.IsNullOrWhiteSpace(overrideOutputRoot)
                ? overrideOutputRoot
                : (!string.IsNullOrWhiteSpace(plan.OutputRoot) ? plan.OutputRoot : Path.Combine(Directory.GetCurrentDirectory(), "runs"));
            Directory.CreateDirectory(outRoot);

            string safeName = string.Join("_", (string.IsNullOrWhiteSpace(plan.Name) ? "plan" : plan.Name).Split(Path.GetInvalidFileNameChars()));
            if (safeName.Length > 24) safeName = safeName.Substring(0, 24);
            string sessionDir = Path.Combine(outRoot, $"{DateTime.Now:yyyyMMdd_HHmmss}_schedule_{safeName}");
            string tasksRoot = Path.Combine(sessionDir, "tasks");
            Directory.CreateDirectory(tasksRoot);

            // Emit [会话] marker immediately so GUI / stop scripts can track and reattach cleanly
            Console.WriteLine($"[会话] {sessionDir}");
            Utilities.WriteJsonAtomic(Path.Combine(sessionDir, "plan.json"), plan);

            var status = new ScheduleRunStatus
            {
                PlanName = string.IsNullOrWhiteSpace(plan.Name) ? "计划任务" : plan.Name,
                SessionDir = sessionDir,
                State = targetLocal.HasValue ? "Waiting" : "Running",
                ScheduledStartLocal = targetLocal.HasValue ? targetLocal.Value.ToString("yyyy-MM-dd HH:mm:ss") : "",
                ScheduledStartUtc = targetLocal.HasValue ? targetLocal.Value.ToUniversalTime().ToString("o") : "",
                StartedUtc = DateTime.UtcNow.ToString("o"),
                TotalEnabled = plan.Tasks.Count(t => t.Enabled)
            };

            for (int i = 0; i < plan.Tasks.Count; i++)
            {
                var t = plan.Tasks[i];
                status.Results.Add(new ScheduleTaskOutcome
                {
                    Index = i + 1,
                    TaskId = t.Id,
                    Label = t.DisplayName(),
                    ProjectPath = string.Equals(t.TargetKind, "mock", StringComparison.OrdinalIgnoreCase) ? "mock://synthetic-toolblock" : t.ProjectPath,
                    TargetKind = t.TargetKind,
                    Mode = NormalizeMode(t.Mode),
                    DurationSeconds = t.DurationSeconds,
                    WarmupSeconds = t.WarmupSeconds,
                    WindowSeconds = t.WindowSeconds,
                    Status = t.Enabled ? "Pending" : "Skipped"
                });
            }
            SaveStatus(sessionDir, status);

            // Keep machine awake across waiting period, cooldowns, and all tasks
            Win32Native.SetThreadExecutionState(Win32Native.EXECUTION_STATE.ES_CONTINUOUS | Win32Native.EXECUTION_STATE.ES_SYSTEM_REQUIRED);
            try
            {
                if (targetLocal.HasValue && targetLocal.Value > DateTime.Now)
                {
                    if (!quiet) Console.WriteLine($"[计划任务] 已排程，将于 {targetLocal.Value:yyyy-MM-dd HH:mm:ss} 自动开始（共 {status.TotalEnabled} 项启用任务）...");
                    while (DateTime.Now < targetLocal.Value)
                    {
                        if (IsStopRequested(sessionDir))
                        {
                            AbortRemaining(status, 0);
                            status.State = "Aborted";
                            status.EndedUtc = DateTime.UtcNow.ToString("o");
                            FinalizeSchedule(sessionDir, status, quiet);
                            return (ExitCodes.UserAborted, sessionDir, status);
                        }
                        Thread.Sleep(500);
                    }
                }

                status.State = "Running";
                status.StartedUtc = DateTime.UtcNow.ToString("o");
                SaveStatus(sessionDir, status);

                int enabledRan = 0;
                bool stoppedEarly = false;

                for (int i = 0; i < plan.Tasks.Count; i++)
                {
                    var task = plan.Tasks[i];
                    var outcome = status.Results[i];
                    if (!task.Enabled) continue;

                    if (IsStopRequested(sessionDir))
                    {
                        AbortRemaining(status, i);
                        stoppedEarly = true;
                        break;
                    }

                    enabledRan++;
                    status.CurrentTaskIndex = i;
                    status.CurrentTaskRunDir = "";
                    outcome.Status = "Running";
                    outcome.StartedUtc = DateTime.UtcNow.ToString("o");
                    SaveStatus(sessionDir, status);

                    if (!quiet)
                    {
                        Console.WriteLine("======================================================================");
                        Console.WriteLine($"[计划任务 {enabledRan}/{status.TotalEnabled}] 开始：{outcome.Label}（模式={outcome.Mode}，时长={outcome.DurationSeconds}s）");
                        Console.WriteLine("======================================================================");
                    }

                    var cfg = BuildConfig(plan, task, tasksRoot, i + 1);
                    int rc;
                    string taskRunDir = "";
                    AnalysisSummary taskSummary = null;
                    string errMsg = "";

                    try
                    {
                        if (outcome.Mode == "bisect")
                        {
                            var bRes = BisectEngine.ExecuteBisect(cfg, quiet: quiet);
                            rc = bRes.ExitCode;
                            taskRunDir = bRes.RunDir ?? "";
                            string sumPath = string.IsNullOrEmpty(taskRunDir) ? "" : Path.Combine(taskRunDir, "analysis", "summary.json");
                            if (File.Exists(sumPath))
                                taskSummary = Utilities.FromJson<AnalysisSummary>(File.ReadAllText(sumPath, Encoding.UTF8));
                        }
                        else
                        {
                            var rRes = RunOrchestrator.ExecuteRun(cfg, quiet: quiet);
                            rc = rRes.ExitCode;
                            taskRunDir = rRes.RunDir ?? "";
                            taskSummary = rRes.Summary;
                        }
                    }
                    catch (Exception ex)
                    {
                        rc = ExitCodes.Fail;
                        errMsg = ex.Message;
                        Console.Error.WriteLine($"[计划任务] 任务 #{i + 1} 异常: {ex}");
                    }

                    outcome.EndedUtc = DateTime.UtcNow.ToString("o");
                    outcome.ExitCode = rc;
                    outcome.RunDir = taskRunDir;
                    outcome.ReportPath = string.IsNullOrEmpty(taskRunDir) ? "" : Path.Combine(taskRunDir, "analysis", "report.html");
                    outcome.ErrorMessage = errMsg;

                    if (taskSummary != null)
                    {
                        outcome.OverallStatus = taskSummary.OverallStatus;
                        outcome.OverallHeadline = taskSummary.OverallHeadline;
                        outcome.ActualDurationSeconds = taskSummary.ActualDurationSeconds;
                        outcome.TotalRuns = taskSummary.TotalRuns;
                        outcome.LatencyP50Ms = taskSummary.LatencyP50Ms;
                        outcome.LatencyP95Ms = taskSummary.LatencyP95Ms;
                        outcome.SteadyP50PrivateMiB = taskSummary.SteadyP50PrivateMiB;
                        outcome.TrendEvaluated = taskSummary.TrendEvaluated;
                        outcome.HacSlopeMiBPerHour = taskSummary.HacSlopeMiBPerHour;
                    }

                    bool taskAborted = rc == ExitCodes.UserAborted || IsStopRequested(sessionDir);
                    if (taskAborted)
                    {
                        outcome.Status = "Aborted";
                        status.AbortedCount++;
                        if (taskSummary != null) status.CompletedCount++;
                    }
                    else if (rc == ExitCodes.Pass || rc == ExitCodes.DiagCompleted)
                    {
                        outcome.Status = "Completed";
                        status.CompletedCount++;
                        status.PassedCount++;
                    }
                    else if (rc == ExitCodes.Warn || rc == ExitCodes.DiagPartial)
                    {
                        outcome.Status = "Completed";
                        status.CompletedCount++;
                        status.WarnCount++;
                    }
                    else
                    {
                        outcome.Status = taskSummary != null ? "Completed" : "Error";
                        status.CompletedCount++;
                        status.FailedCount++;
                        if (string.IsNullOrEmpty(outcome.OverallStatus)) outcome.OverallStatus = VerdictStatus.Red;
                        if (string.IsNullOrEmpty(outcome.OverallHeadline))
                            outcome.OverallHeadline = rc == ExitCodes.PreflightError ? "未通过预检" : rc == ExitCodes.WatchdogKilled ? "看门狗强制终止" : "运行失败";
                    }

                    status.CurrentTaskRunDir = taskRunDir;
                    SaveStatus(sessionDir, status);

                    if (taskAborted)
                    {
                        AbortRemaining(status, i + 1);
                        stoppedEarly = true;
                        break;
                    }

                    bool isHardFailure = rc == ExitCodes.Fail || rc == ExitCodes.PreflightError || rc == ExitCodes.WatchdogKilled;
                    if (plan.StopOnFailure && isHardFailure)
                    {
                        for (int k = i + 1; k < status.Results.Count; k++)
                        {
                            if (status.Results[k].Status == "Pending")
                            {
                                status.Results[k].Status = "Skipped";
                                status.Results[k].ErrorMessage = $"任务 #{i + 1} 失败，已按设置中止后续任务";
                            }
                        }
                        break;
                    }

                    // Cooldown pause between consecutive tasks (interruptible by stop.flag)
                    bool hasMore = plan.Tasks.Skip(i + 1).Any(t => t.Enabled);
                    if (hasMore && plan.CooldownSeconds > 0)
                    {
                        if (!quiet) Console.WriteLine($"[计划任务] 冷却等待 {plan.CooldownSeconds} 秒后开始下一项...");
                        int ticks = plan.CooldownSeconds * 4;
                        for (int c = 0; c < ticks; c++)
                        {
                            if (IsStopRequested(sessionDir))
                            {
                                AbortRemaining(status, i + 1);
                                stoppedEarly = true;
                                break;
                            }
                            Thread.Sleep(250);
                        }
                        if (stoppedEarly) break;
                    }
                }

                status.CurrentTaskIndex = -1;
                status.CurrentTaskRunDir = "";
                status.State = stoppedEarly ? "Aborted" : "Completed";
                status.EndedUtc = DateTime.UtcNow.ToString("o");
                FinalizeSchedule(sessionDir, status, quiet);

                int finalRc = stoppedEarly ? ExitCodes.UserAborted
                    : status.FailedCount > 0 ? ExitCodes.Fail
                    : status.WarnCount > 0 ? ExitCodes.Warn
                    : ExitCodes.Pass;
                return (finalRc, sessionDir, status);
            }
            finally
            {
                Win32Native.SetThreadExecutionState(Win32Native.EXECUTION_STATE.ES_CONTINUOUS);
            }
        }

        private static string NormalizeMode(string mode)
        {
            string m = (mode ?? "run").Trim().ToLowerInvariant();
            if (m == "formal") return "run";
            if (m == "diagnose" || m == "bisect" || m == "run") return m;
            return "run";
        }

        private static StressConfig BuildConfig(ScheduledTaskPlan plan, ScheduledTaskItem task, string tasksRoot, int orderIndex)
        {
            string normMode = NormalizeMode(task.Mode);
            string cfgMode = normMode == "run" ? "formal" : normMode;
            string safeLabel = string.Join("_", task.DisplayName().Split(Path.GetInvalidFileNameChars()));
            if (safeLabel.Length > 28) safeLabel = safeLabel.Substring(0, 28);

            var cfg = new StressConfig
            {
                Mode = cfgMode,
                TargetKind = string.IsNullOrWhiteSpace(task.TargetKind) ? "vde" : task.TargetKind,
                ProjectPath = task.ProjectPath ?? "",
                VdeRoot = plan.VdeRoot ?? "",
                OutputRoot = tasksRoot,
                RunLabel = $"{orderIndex:D2}_{safeLabel}",
                DurationSeconds = Math.Max(5, task.DurationSeconds),
                WarmupSeconds = Math.Max(1, task.WarmupSeconds),
                TroughWindowSeconds = Math.Max(2, task.WindowSeconds),
                SampleIntervalMs = Math.Max(200, task.SampleIntervalMs),
                SlopeYellowMiBPerHour = task.AllowedGrowthMiBPerHour > 0 ? task.AllowedGrowthMiBPerHour : 1.0,
                AllowSideEffects = task.AllowSideEffects,
                StrictChildExceptionWhenAccept = task.StrictChildException,
                SymbolPath = !string.IsNullOrWhiteSpace(task.SymbolPath) ? task.SymbolPath : (plan.SymbolPath ?? ""),
                BisectStrategy = "auto",
                BisectStepSeconds = Math.Max(10, task.DurationSeconds),
                BisectWarmupSeconds = Math.Max(1, task.WarmupSeconds)
            };
            return cfg;
        }

        private static void AbortRemaining(ScheduleRunStatus status, int startIndex)
        {
            for (int k = startIndex; k < status.Results.Count; k++)
            {
                if (status.Results[k].Status == "Pending")
                {
                    status.Results[k].Status = "Aborted";
                    status.AbortedCount++;
                }
            }
        }

        private static void SaveStatus(string sessionDir, ScheduleRunStatus status)
        {
            Utilities.WriteJsonAtomic(Path.Combine(sessionDir, "schedule-status.json"), status);
        }

        private static void FinalizeSchedule(string sessionDir, ScheduleRunStatus status, bool quiet)
        {
            string reportHtml = ScheduleReportGenerator.GenerateAll(sessionDir, status);
            status.SummaryReportPath = reportHtml;
            SaveStatus(sessionDir, status);
            if (!quiet)
            {
                Console.WriteLine($"[计划完成] 状态={status.State}，完成={status.CompletedCount}/{status.TotalEnabled}（通过={status.PassedCount}，关注={status.WarnCount}，异常={status.FailedCount}）");
                Console.WriteLine($"[报告] {reportHtml}");
            }
        }
    }
}
