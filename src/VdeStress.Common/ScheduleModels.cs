using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace VdeStress.Common
{
    public class ScheduledTaskItem
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N").Substring(0, 8);
        public bool Enabled { get; set; } = true;
        public string TargetKind { get; set; } = "vde"; // vde | mock
        public string ProjectPath { get; set; } = "";
        public string Label { get; set; } = "";
        public string Mode { get; set; } = "run"; // run | diagnose | bisect
        public int DurationSeconds { get; set; } = 1800;
        public int WarmupSeconds { get; set; } = 180;
        public int WindowSeconds { get; set; } = 120;
        public int SampleIntervalMs { get; set; } = 1000;
        public double AllowedGrowthMiBPerHour { get; set; } = 1.0;
        public bool AllowSideEffects { get; set; }
        public bool StrictChildException { get; set; }
        public string SymbolPath { get; set; } = "";

        public string DisplayName()
        {
            if (!string.IsNullOrWhiteSpace(Label)) return Label.Trim();
            if (string.Equals(TargetKind, "mock", StringComparison.OrdinalIgnoreCase)) return "内置模拟工程";
            if (!string.IsNullOrWhiteSpace(ProjectPath)) return Path.GetFileNameWithoutExtension(ProjectPath);
            return "未命名任务";
        }
    }

    public class ScheduledTaskPlan
    {
        public string SchemaVersion { get; set; } = "1.2";
        public string Name { get; set; } = "计划任务";
        /// <summary>Empty = run immediately; "HH:mm" or "yyyy-MM-dd HH:mm" in local time.</summary>
        public string StartAtLocal { get; set; } = "";
        public bool StopOnFailure { get; set; }
        public int CooldownSeconds { get; set; } = 5;
        public string OutputRoot { get; set; } = "";
        public string VdeRoot { get; set; } = "";
        public string SymbolPath { get; set; } = "";
        public List<ScheduledTaskItem> Tasks { get; set; } = new List<ScheduledTaskItem>();
    }

    public class ScheduleTaskOutcome
    {
        public int Index { get; set; }
        public string TaskId { get; set; } = "";
        public string Label { get; set; } = "";
        public string ProjectPath { get; set; } = "";
        public string TargetKind { get; set; } = "vde";
        public string Mode { get; set; } = "run";
        public int DurationSeconds { get; set; }
        public int WarmupSeconds { get; set; }
        public int WindowSeconds { get; set; }
        /// <summary>Pending | Running | Completed | Skipped | Aborted | Error</summary>
        public string Status { get; set; } = "Pending";
        public int? ExitCode { get; set; }
        public string OverallStatus { get; set; } = "";
        public string OverallHeadline { get; set; } = "";
        public string RunDir { get; set; } = "";
        public string ReportPath { get; set; } = "";
        public string ErrorMessage { get; set; } = "";
        public string StartedUtc { get; set; } = "";
        public string EndedUtc { get; set; } = "";
        public double ActualDurationSeconds { get; set; }
        public int TotalRuns { get; set; }
        public double LatencyP50Ms { get; set; }
        public double LatencyP95Ms { get; set; }
        public double SteadyP50PrivateMiB { get; set; }
        public bool TrendEvaluated { get; set; }
        public double HacSlopeMiBPerHour { get; set; }
    }

    public class ScheduleRunStatus
    {
        public string SchemaVersion { get; set; } = "1.2";
        public string PlanName { get; set; } = "";
        public string SessionDir { get; set; } = "";
        /// <summary>Waiting | Running | Completed | Aborted</summary>
        public string State { get; set; } = "Waiting";
        public string ScheduledStartLocal { get; set; } = "";
        public string ScheduledStartUtc { get; set; } = "";
        public string StartedUtc { get; set; } = "";
        public string EndedUtc { get; set; } = "";
        public int CurrentTaskIndex { get; set; } = -1;
        public string CurrentTaskRunDir { get; set; } = "";
        public int TotalEnabled { get; set; }
        public int CompletedCount { get; set; }
        public int PassedCount { get; set; }
        public int WarnCount { get; set; }
        public int FailedCount { get; set; }
        public int AbortedCount { get; set; }
        public string SummaryReportPath { get; set; } = "";
        public List<ScheduleTaskOutcome> Results { get; set; } = new List<ScheduleTaskOutcome>();
    }

    public static class ScheduleTimeHelper
    {
        /// <summary>
        /// Parses an optional local scheduled start string ("", "HH:mm", or "yyyy-MM-dd HH:mm").
        /// For "HH:mm", schedules today if still ahead of <paramref name="nowLocal"/>, otherwise tomorrow.
        /// </summary>
        public static bool TryResolveStartTime(string startAtLocal, DateTime nowLocal, out DateTime? targetLocal, out string error)
        {
            targetLocal = null;
            error = "";
            string raw = (startAtLocal ?? "").Trim();
            if (raw.Length == 0) return true;

            string[] fullFormats = { "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy/MM/dd HH:mm", "yyyy/MM/dd HH:mm:ss" };
            if (DateTime.TryParseExact(raw, fullFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var full))
            {
                targetLocal = full;
                return true;
            }

            string[] timeFormats = { "HH:mm", "H:mm", "HH:mm:ss" };
            if (DateTime.TryParseExact(raw, timeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var tod))
            {
                var candidate = nowLocal.Date.Add(tod.TimeOfDay);
                if (candidate <= nowLocal.AddSeconds(5)) candidate = candidate.AddDays(1);
                targetLocal = candidate;
                return true;
            }

            error = $"无法识别定时开始时间“{raw}”，请使用 HH:mm（如 22:30）或 yyyy-MM-dd HH:mm。";
            return false;
        }
    }
}
