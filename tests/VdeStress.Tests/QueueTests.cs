using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VdeStress.Cli;
using VdeStress.Common;
using Xunit;

namespace VdeStress.Tests
{
    /// <summary>Runs plans against pretended vde-stress processes.</summary>
    public sealed class QueueTests : IDisposable
    {
        private sealed class Fake
        {
            public string Arguments, Log;
            public int PollsLeft = 1;
            public bool Alive = true;
        }

        private readonly string _dir = Directory.CreateTempSubdirectory("vdes_queue").FullName;
        private readonly QueuePlan _plan = new QueuePlan { PauseSeconds = 0 };
        private readonly List<Fake> _started = new List<Fake>();
        private readonly List<string> _said = new List<string>();
        private Func<Fake, int?> _exit = _ => ExitCodes.Pass;
        private Action<Fake> _onStart = _ => { };
        private Action<Fake> _whileRunning = _ => { };

        private string PlanPath => Path.Combine(_dir, "plan.json");
        private QueueState State => QueueState.Load(PlanPath);
        private string[] States => _plan.Tasks.Select(t => State.For(t.Id)?.State ?? "-").ToArray();

        public void Dispose() => Directory.Delete(_dir, true);

        private void Add(params string[] names)
        {
            foreach (string n in names) _plan.Tasks.Add(new RunTask { Id = n, ProjectPath = Path.Combine(_dir, n + ".tolb"), Mode = "run", DurationSeconds = 60, WarmupSeconds = 10, WindowSeconds = 5 });
            SavePlan();
        }

        private void SavePlan() => Utilities.WriteJsonAtomic(PlanPath, _plan);

        private void End(Fake f)
        {
            f.Alive = false;
            if (_exit(f) is int rc) File.WriteAllText(f.Log + ".exit", rc.ToString());
        }

        private QueueRunner Runner() => new QueueRunner(PlanPath,
            (args, log) =>
            {
                var f = new Fake { Arguments = args, Log = log };
                _started.Add(f);
                string run = Path.Combine(_dir, "run" + _started.Count);
                File.WriteAllText(log, "[会话] " + run + "\n");
                _onStart(f);
                return (_started.Count, DateTime.UtcNow);
            },
            (pid, _) =>
            {
                var f = _started[pid - 1];
                if (!f.Alive) return false;
                _whileRunning(f);
                if (f.Alive && f.PollsLeft-- <= 0) End(f);
                return f.Alive;
            },
            runDir => End(_started[int.Parse(runDir.Substring(runDir.LastIndexOf("run", StringComparison.Ordinal) + 3)) - 1]),
            pid => End(_started[pid - 1]),
            _said.Add, pollMs: 1);

        private string[] Ran => _started.Select(f => _plan.Tasks.First(t => f.Arguments.Contains(t.ProjectPath)).Id).ToArray();

        [Fact]
        public void The_pause_is_kept_between_tasks_but_not_after_the_last()
        {
            _plan.PauseSeconds = 1;
            Add("a", "b");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(ExitCodes.Pass, Runner().Run());
            Assert.Equal(new[] { "a", "b" }, Ran);
            var a = State.For("a");
            Assert.True(State.For("b").StartedUtc - a.EndedUtc >= TimeSpan.FromSeconds(1));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.9), clock.Elapsed.ToString());
        }

        [Fact]
        public void A_stop_during_the_pause_is_obeyed_at_once()
        {
            _plan.PauseSeconds = 3600;
            Add("a", "b");
            var stop = new System.Threading.Thread(() =>
            {
                while (State.For("a")?.State != QueueTaskState.Finished) System.Threading.Thread.Sleep(5);
                QueueFiles.Request(PlanPath, QueueFiles.Stop);
            });
            stop.Start();
            Assert.Equal(ExitCodes.UserAborted, Runner().Run());
            Assert.Equal(new[] { "a" }, Ran);
        }

        [Fact]
        public void The_overview_lists_every_task_with_its_figures_and_a_relative_link()
        {
            Add("a", "b&c", "d");
            string root = Path.Combine(_dir, "out dir");
            _plan.Options.OutputRoot = root;
            string run = Path.Combine(root, "run1");
            Directory.CreateDirectory(Path.Combine(run, "analysis"));
            File.WriteAllText(Path.Combine(run, "analysis", "report.html"), "");
            Utilities.WriteJsonAtomic(Path.Combine(run, "analysis", "summary.json"), new AnalysisSummary { TotalRuns = 1250, ActualDurationSeconds = 1200, LatencyP50Ms = 953, SteadyP50PrivateMiB = 2918, TrendEvaluated = true, HacSlopeMiBPerHour = 11.4 });
            var state = new QueueState { EndReason = "已停止" };
            state.Results.Add(new QueueTaskResult { TaskId = "a", Task = _plan.Tasks[0], State = QueueTaskState.Finished, ExitCode = 1, RunDir = run, Status = VerdictStatus.Yellow, Headline = "内存在涨" });
            state.Results.Add(new QueueTaskResult { TaskId = "b&c", Task = _plan.Tasks[1], State = QueueTaskState.Finished, ExitCode = 3, Status = VerdictStatus.Red, Headline = "找不到工程" });
            string page = Path.Combine(root, "plan-report.html");
            VdeStress.Analyzer.QueueReport.Write(page, _plan, state);
            string html = File.ReadAllText(page);
            Assert.Contains("1 项异常，1 项需关注，1 项没有跑完", html);
            Assert.Contains("+11.40 MiB/时", html);
            Assert.Contains("href='run1/analysis/report.html'", html);
            Assert.Contains("b&amp;c", html);
            Assert.Contains("没有运行", html);
        }

        [Fact]
        public void Every_start_writes_its_own_overview()
        {
            Add("a");
            Runner().Run();
            Assert.True(File.Exists(State.ReportPath));
            Assert.Contains("[计划] 汇总报告: " + State.ReportPath, _said);
        }

        [Fact]
        public void Tasks_run_in_order_with_their_own_settings()
        {
            Add("a", "b", "c");
            _plan.Tasks[1].Mode = "bisect";
            _plan.Tasks[1].DurationSeconds = 300;
            _plan.Options.AllowedGrowthMiBPerHour = 2.5;
            SavePlan();
            Assert.Equal(ExitCodes.Pass, Runner().Run());
            Assert.Equal(new[] { "a", "b", "c" }, Ran);
            Assert.StartsWith("run --target vde", _started[0].Arguments);
            Assert.Contains("--duration 60 --warmup 10", _started[0].Arguments);
            Assert.StartsWith("bisect ", _started[1].Arguments);
            Assert.Contains("--step-seconds 300", _started[1].Arguments);
            Assert.All(_started, f => Assert.Contains("--allowed-growth 2.5", f.Arguments));
            Assert.Equal("全部完成", State.EndReason);
        }

        [Fact]
        public void A_failed_task_does_not_stop_the_others_unless_asked_to()
        {
            Add("a", "b", "c");
            _exit = f => f == _started[0] ? ExitCodes.PreflightError : f == _started[1] ? (int?)null : ExitCodes.Pass;
            _onStart = f => { if (_started.Count == 1) File.AppendAllText(f.Log, "[PREFLIGHT BLOCK] 工程文件不存在: a\n"); };
            Assert.Equal(ExitCodes.Fail, Runner().Run());
            Assert.Equal(3, _started.Count);
            Assert.Contains("工程文件不存在", State.For("a").Headline);
            Assert.Equal(VerdictStatus.Red, State.For("b").Status);

            _plan.StopOnFailure = true;
            SavePlan();
            _started.Clear();
            Assert.Equal(ExitCodes.Fail, Runner().Run(restart: true));
            Assert.Single(_started);
        }

        [Fact]
        public void Finished_tasks_are_not_repeated_and_new_ones_are_picked_up_while_running()
        {
            Add("a", "b");
            _onStart = f => { if (_started.Count == 2) Add("c"); };
            Runner().Run();
            Assert.Equal(new[] { "a", "b", "c" }, Ran);

            Add("d");
            Runner().Run();
            Assert.Equal(new[] { "a", "b", "c", "d" }, Ran);
        }

        [Fact]
        public void Stopping_ends_the_queue_and_the_interrupted_task_runs_again_next_time()
        {
            Add("a", "b", "c");
            _exit = _ => ExitCodes.UserAborted;
            _whileRunning = f => { if (_started.Count == 1) { f.PollsLeft = 1000; if (!File.Exists(QueueFiles.Control(PlanPath))) QueueFiles.Request(PlanPath, QueueFiles.Stop); } };
            Assert.Equal(ExitCodes.UserAborted, Runner().Run());
            Assert.Equal(new[] { QueueTaskState.Interrupted, "-", "-" }, States);

            _exit = _ => ExitCodes.Pass;
            _whileRunning = _ => { };
            Assert.Equal(ExitCodes.Pass, Runner().Run());
            Assert.Equal(new[] { "a", "a", "b", "c" }, Ran);
        }

        [Fact]
        public void Skipping_affects_only_the_named_task()
        {
            Add("a", "b");
            _exit = f => f == _started[0] ? ExitCodes.UserAborted : ExitCodes.Pass;
            bool asked = false;
            _whileRunning = f => { f.PollsLeft = _started.Count == 1 ? 1000 : f.PollsLeft; if (!asked) { asked = true; QueueFiles.Request(PlanPath, "skip:a"); } };
            _onStart = f => { if (_started.Count == 2) QueueFiles.Request(PlanPath, "skip:a"); }; // arrives too late
            Runner().Run();
            Assert.Equal(new[] { QueueTaskState.Skipped, QueueTaskState.Finished }, States);
        }

        [Fact]
        public void The_queue_can_end_after_the_current_task()
        {
            Add("a", "b");
            _onStart = f => { f.PollsLeft = 5; QueueFiles.Request(PlanPath, QueueFiles.StopAfterCurrent); };
            Runner().Run();
            Assert.Equal(new[] { QueueTaskState.Finished, "-" }, States);
        }

        [Fact]
        public void A_killed_queue_takes_over_the_task_that_is_still_running()
        {
            Add("a", "b");
            string log = Path.Combine(_dir, "old.log");
            File.WriteAllText(log, "");
            _started.Add(new Fake { Arguments = _plan.Tasks[0].ProjectPath, Log = log, PollsLeft = 3 });
            Utilities.WriteJsonAtomic(QueueFiles.State(PlanPath), new QueueState { Results = { new QueueTaskResult { TaskId = "a", Task = _plan.Tasks[0], Pid = 1, LogPath = log } } });
            Runner().Run();
            Assert.Equal(new[] { "a", "b" }, Ran);
            Assert.Equal(new[] { QueueTaskState.Finished, QueueTaskState.Finished }, States);
        }

        [Fact]
        public void A_task_lost_in_a_power_cut_runs_again()
        {
            Add("a");
            _started.Add(new Fake { Arguments = _plan.Tasks[0].ProjectPath, Alive = false });
            Utilities.WriteJsonAtomic(QueueFiles.State(PlanPath), new QueueState { Results = { new QueueTaskResult { TaskId = "a", Task = _plan.Tasks[0], Pid = 1, LogPath = Path.Combine(_dir, "none.log") } } });
            Runner().Run();
            Assert.Equal(2, _started.Count);
            Assert.Equal(QueueTaskState.Finished, State.For("a").State);
        }

        [Fact]
        public void The_same_plan_cannot_run_twice_at_once()
        {
            Add("a");
            int second = -1;
            _onStart = _ => second = Runner().Run();
            Assert.Equal(ExitCodes.Pass, Runner().Run());
            Assert.Equal(ExitCodes.PreflightError, second);
            Assert.Single(_started);
        }

        [Fact]
        public void A_hand_written_plan_needs_no_ids_and_may_use_relative_paths()
        {
            File.WriteAllText(PlanPath, "{\"Tasks\":[{\"ProjectPath\":\"x/a.tolb\"},{\"ProjectPath\":\"x/a.tolb\"},{\"ProjectPath\":\"x/a.tolb\",\"Mode\":\"diagnose\"}]}");
            var p = QueuePlan.Load(PlanPath);
            Assert.Equal(3, p.Tasks.Select(t => t.Id).Distinct().Count());
            Assert.Equal(p.Tasks.Select(t => t.Id), QueuePlan.Load(PlanPath).Tasks.Select(t => t.Id));
            Assert.All(p.Tasks, t => Assert.Equal(Path.Combine(_dir, "x", "a.tolb"), t.ProjectPath));
        }

        [Theory]
        [InlineData("22:30", "2026-01-31 22:30")]
        [InlineData("6:05", "2026-02-01 06:05")]
        [InlineData("2026-02-03 07:00", "2026-02-03 07:00")]
        [InlineData("25:00", null)]
        [InlineData("", null)]
        public void Start_time_means_the_next_time_the_clock_shows_it(string text, string expected)
        {
            bool ok = QueueFiles.TryParseStart(text, new DateTime(2026, 1, 31, 18, 0, 0), out var at);
            Assert.Equal(expected, ok ? at.ToString("yyyy-MM-dd HH:mm") : null);
        }
    }
}
