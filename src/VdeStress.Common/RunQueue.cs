using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace VdeStress.Common
{
    /// <summary>Settings that every run of the workbench or of a queue shares.</summary>
    public class RunOptions
    {
        public string VdeRoot { get; set; } = "";
        public string OutputRoot { get; set; } = "";
        public string SymbolPath { get; set; } = "";
        public int SampleMs { get; set; } = 1000;
        public double AllowedGrowthMiBPerHour { get; set; } = 1.0;
        public bool AllowSideEffects { get; set; }
        public bool AllowConcurrent { get; set; }
        public bool StrictChildException { get; set; }
    }

    /// <summary>One project with one kind of test.</summary>
    public class RunTask
    {
        /// <summary>Results belong to an id. Giving a task a new id makes it run again.</summary>
        public string Id { get; set; } = "";
        public string ProjectPath { get; set; } = "";
        public bool UseMock { get; set; }
        public string Label { get; set; } = "";
        public string Mode { get; set; } = "run"; // run | diagnose | bisect | reload-cycle | verify | display-ab | ui-test | editor-sweep
        public int DurationSeconds { get; set; } = 18000; // of each step when Mode is bisect; per arm when display-ab
        public int WarmupSeconds { get; set; } = 1200;
        public int WindowSeconds { get; set; } = 300;
        public string UiScenario { get; set; } = "smoke"; // smoke | live-run | editor-cycle | interrupt | attach | custom
        public int UiCycles { get; set; } = 20;
        public string SweepScope { get; set; } = "project"; // all-tools | project | examples | folder
        public int SweepRepeat { get; set; } = 1;

        [Newtonsoft.Json.JsonIgnore]
        public string Name => UseMock ? "模拟工程" : IsSuite ? Path.GetFileName(ProjectPath).Substring(0, Path.GetFileName(ProjectPath).Length - VerifySuite.Extension.Length) : Path.GetFileNameWithoutExtension(ProjectPath);

        /// <summary>A file with cases instead of a project. Can only be compared, not stress-tested.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public bool IsSuite => VerifySuite.IsSuite(ProjectPath);

        /// <summary>A comparison ends when its cases are through.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public string LengthText => Mode == "verify" ? "" : Mode == "editor-sweep" ? $"{Math.Max(1, SweepRepeat)} 轮" : (Mode == "bisect" ? "每步 " : "") + RunPlanAdvisor.Format(DurationSeconds);

        [Newtonsoft.Json.JsonIgnore]
        public string Title => $"{Name}　{RunModes.Name(Mode)}　{LengthText}".TrimEnd('　');

        public RunTask Copy(string id) => new RunTask
        {
            Id = id, ProjectPath = ProjectPath, UseMock = UseMock, Label = Label, Mode = Mode,
            DurationSeconds = DurationSeconds, WarmupSeconds = WarmupSeconds, WindowSeconds = WindowSeconds,
            UiScenario = UiScenario, UiCycles = UiCycles, SweepScope = SweepScope, SweepRepeat = SweepRepeat
        };

        public string Arguments(RunOptions o)
        {
            string Q(string s) => RunProcess.Quote(s);
            if (Mode == "verify")
                return "verify" + (UseMock ? " --target mock" : $" --suite {Q(ProjectPath)}") + (string.IsNullOrWhiteSpace(o.VdeRoot) ? "" : $" --vde-root {Q(o.VdeRoot)}")
                    + $" --out {Q(o.OutputRoot)}" + (o.AllowSideEffects ? " --allow-side-effects" : "") + (o.StrictChildException ? " --strict-child-exception" : "");
            if (Mode == "editor-sweep")
            {
                string scope = string.IsNullOrWhiteSpace(SweepScope) ? "project" : SweepScope;
                string aSw = "editor-sweep" + (UseMock ? " --target mock" : " --target vde")
                    + $" --scope {Q(scope)}"
                    + (!UseMock && !string.IsNullOrWhiteSpace(ProjectPath) && (scope == "project" || scope == "folder") ? $" --project {Q(ProjectPath)}" : "")
                    + (string.IsNullOrWhiteSpace(o.VdeRoot) ? "" : $" --vde-root {Q(o.VdeRoot)}")
                    + $" --label {Q(string.IsNullOrWhiteSpace(Label) ? Name : Label)}"
                    + $" --repeat {Math.Max(1, SweepRepeat)} --sample-ms {o.SampleMs} --out {Q(o.OutputRoot)}";
                return aSw;
            }
            if (Mode == "ui-test")
            {
                string scen = string.IsNullOrWhiteSpace(UiScenario) ? "smoke" : UiScenario;
                string aUi = "ui-test" + (UseMock ? " --target mock" : $" --target vde --project {Q(ProjectPath)}")
                    + (string.IsNullOrWhiteSpace(o.VdeRoot) ? "" : $" --vde-root {Q(o.VdeRoot)}")
                    + $" --label {Q(string.IsNullOrWhiteSpace(Label) ? Name : Label)}"
                    + $" --scenario {Q(scen)} --duration {DurationSeconds} --warmup {WarmupSeconds} --window {WindowSeconds}"
                    + $" --cycles {Math.Max(1, UiCycles)} --sample-ms {o.SampleMs} --out {Q(o.OutputRoot)}";
                return aUi;
            }
            string a = Mode + (UseMock ? " --target mock" : $" --target vde --project {Q(ProjectPath)}") + $" --vde-root {Q(o.VdeRoot)}"
                + $" --label {Q(string.IsNullOrWhiteSpace(Label) ? Name : Label)}"
                + (Mode == "bisect" ? $" --step-seconds {DurationSeconds} --strategy auto" : $" --duration {DurationSeconds}")
                + $" --warmup {WarmupSeconds} --window {WindowSeconds} --sample-ms {o.SampleMs}"
                + $" --allowed-growth {o.AllowedGrowthMiBPerHour.ToString(CultureInfo.InvariantCulture)} --out {Q(o.OutputRoot)}";
            if (o.AllowSideEffects) a += " --allow-side-effects";
            if (o.AllowConcurrent) a += " --allow-concurrent";
            if (o.StrictChildException) a += " --strict-child-exception";
            if ((Mode == "diagnose" || Mode == "bisect") && !string.IsNullOrEmpty(o.SymbolPath)) a += $" --symbol-path {Q(o.SymbolPath)}";
            return a;
        }
    }

    public static class RunModes
    {
        public static readonly string[] All = { "run", "diagnose", "bisect", "reload-cycle", "display-ab", "ui-test", "editor-sweep" };

        /// <summary>Also what has no duration to choose.</summary>
        public static readonly string[] ForPlan = { "run", "diagnose", "bisect", "reload-cycle", "display-ab", "ui-test", "editor-sweep", "verify" };

        public static string Name(string mode)
        {
            switch (mode)
            {
                case "diagnose": return "追因";
                case "bisect": return "工具定位";
                case "reload-cycle":
                case "reload": return "反复加载";
                case "display-ab": return "显示对照";
                case "ui-test": return "桌面 UI";
                case "editor-sweep": return "编辑器巡检";
                case "verify": return "结果比对";
                default: return "标准压测";
            }
        }
    }

    /// <summary>What to run. Written by the user or the workbench, only read by the queue, which looks at it again before every task.</summary>
    public class QueuePlan
    {
        public List<RunTask> Tasks { get; set; } = new List<RunTask>();
        public RunOptions Options { get; set; } = new RunOptions();
        public bool StopOnFailure { get; set; }
        /// <summary>Rest between two tasks, so that the machine settles before the next measurement.</summary>
        public int PauseSeconds { get; set; } = 5;

        /// <exception cref="Newtonsoft.Json.JsonException">The file is not a valid plan.</exception>
        public static QueuePlan Load(string path)
        {
            var plan = Utilities.FromJson<QueuePlan>(QueueFiles.ReadShared(path)) ?? new QueuePlan();
            plan.Tasks = plan.Tasks ?? new List<RunTask>();
            plan.Options = plan.Options ?? new RunOptions();
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in plan.Tasks)
            {
                if (!string.IsNullOrEmpty(t.ProjectPath) && !Path.IsPathRooted(t.ProjectPath)) t.ProjectPath = Path.GetFullPath(Path.Combine(dir, t.ProjectPath));
                if (string.IsNullOrEmpty(t.Id))
                    t.Id = Utilities.ComputeStringSha256($"{t.UseMock}|{t.ProjectPath}|{t.Mode}|{t.DurationSeconds}|{t.WarmupSeconds}|{t.WindowSeconds}").Substring(0, 10);
                string id = t.Id;
                for (int n = 2; !seen.Add(t.Id); n++) t.Id = id + "-" + n; // the same test listed twice is meant to run twice
            }
            if (string.IsNullOrWhiteSpace(plan.Options.OutputRoot)) plan.Options.OutputRoot = Path.Combine(dir, "runs");
            else if (!Path.IsPathRooted(plan.Options.OutputRoot)) plan.Options.OutputRoot = Path.GetFullPath(Path.Combine(dir, plan.Options.OutputRoot));
            return plan;
        }
    }

    public static class QueueTaskState
    {
        public const string Running = "running";
        public const string Finished = "finished";
        /// <summary>Skipped by the user while it ran. Not repeated.</summary>
        public const string Skipped = "skipped";
        /// <summary>Cut off because the queue was stopped or died. Repeated at the next start.</summary>
        public const string Interrupted = "interrupted";
    }

    public class QueueTaskResult
    {
        public string TaskId { get; set; } = "";
        /// <summary>The task as it was when it started; the plan may have been edited since.</summary>
        public RunTask Task { get; set; } = new RunTask();
        public string State { get; set; } = QueueTaskState.Running;
        public string LogPath { get; set; } = "";
        public string RunDir { get; set; } = "";
        public int Pid { get; set; }
        public DateTime ProcessStartUtc { get; set; }
        public DateTime StartedUtc { get; set; }
        public DateTime? EndedUtc { get; set; }
        public int? ExitCode { get; set; }
        public string Status { get; set; } = VerdictStatus.NotEvaluated;
        public string Headline { get; set; } = "";

        /// <summary>The run itself went wrong, as opposed to a finding that only needs attention.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public bool Failed => State == QueueTaskState.Finished
            && (ExitCode == null || ExitCode == ExitCodes.Fail || ExitCode == ExitCodes.PreflightError || ExitCode == ExitCodes.WatchdogKilled);
    }

    /// <summary>What happened so far. Written only by the queue process.</summary>
    public class QueueState
    {
        public int RunnerPid { get; set; }
        public DateTime RunnerStartUtc { get; set; }
        public DateTime? WaitingUntilUtc { get; set; }
        public bool StopAfterCurrent { get; set; }
        /// <summary>Why the queue ended; empty while it runs.</summary>
        public string EndReason { get; set; } = "";
        /// <summary>Overview of the whole plan, written anew after every task.</summary>
        public string ReportPath { get; set; } = "";
        public List<QueueTaskResult> Results { get; set; } = new List<QueueTaskResult>();

        public QueueTaskResult For(string taskId) => Results.FirstOrDefault(r => r.TaskId == taskId);

        [Newtonsoft.Json.JsonIgnore]
        public bool Active => EndReason.Length == 0 && RunProcess.IsAlive(RunnerPid, RunnerStartUtc);

        public static QueueState Load(string planPath)
        {
            string p = QueueFiles.State(planPath);
            if (!File.Exists(p)) return new QueueState { EndReason = "未开始" };
            try { return Utilities.FromJson<QueueState>(QueueFiles.ReadShared(p)) ?? new QueueState { EndReason = "未开始" }; }
            catch (Newtonsoft.Json.JsonException) { return new QueueState { EndReason = "未开始" }; }
        }
    }

    public static class QueueFiles
    {
        public const string Stop = "stop", StopAfterCurrent = "after-current", KeepGoing = "keep-going", Skip = "skip";

        public static string State(string planPath) => Path.ChangeExtension(planPath, ".state.json");
        public static string Lock(string planPath) => Path.ChangeExtension(planPath, ".lock");
        public static string Control(string planPath) => Path.ChangeExtension(planPath, ".control");

        public static void Request(string planPath, string command) => Save(Control(planPath), command);

        /// <summary>Another process may have the file open for a moment.</summary>
        public static void Save(string path, string text) => Retry(() => { Utilities.WriteTextAtomic(path, text); return true; });

        public static string ReadShared(string path) => Retry(() =>
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(fs, Encoding.UTF8)) return r.ReadToEnd();
        });

        private static T Retry<T>(Func<T> io)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return io(); }
                catch (Exception ex) when (attempt < 20 && (ex is IOException || ex is UnauthorizedAccessException) && !(ex is DirectoryNotFoundException)) { Thread.Sleep(50); }
            }
        }

        /// <summary>"22:30" is the next time the clock shows that; a full date is taken as it is. Local time.</summary>
        public static bool TryParseStart(string text, DateTime nowLocal, out DateTime startLocal)
        {
            startLocal = default(DateTime);
            text = (text ?? "").Trim().Replace('：', ':');
            if (DateTime.TryParseExact(text, new[] { "H:mm", "HH:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock))
            {
                startLocal = nowLocal.Date + clock.TimeOfDay;
                if (startLocal <= nowLocal) startLocal = startLocal.AddDays(1);
                return true;
            }
            return DateTime.TryParseExact(text, new[] { "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm", "yyyy-MM-dd H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out startLocal);
        }
    }
}
