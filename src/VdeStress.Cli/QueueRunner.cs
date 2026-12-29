using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using VdeStress.Analyzer;
using VdeStress.Common;

namespace VdeStress.Cli
{
    /// <summary>
    /// Runs the tasks of a plan one after another, each in its own vde-stress process, so that a crash or a leak in one
    /// cannot touch the next. Everything it knows is in the state file: a queue that was killed picks up where it was.
    /// </summary>
    public sealed class QueueRunner
    {
        /// <summary>Starts vde-stress with these arguments and this log file.</summary>
        public delegate (int Pid, DateTime StartUtc) Launcher(string arguments, string logPath);

        private readonly string _planPath;
        private readonly Launcher _launch;
        private readonly Func<int, DateTime, bool> _alive;
        private readonly Action<string> _requestStop; // argument: result folder
        private readonly Action<int> _kill;
        private readonly Action<string> _say;
        private readonly int _pollMs;
        private QueueState _state;
        private bool _stopNow;
        private volatile bool _interrupt;

        public QueueRunner(string planPath, Launcher launch, Func<int, DateTime, bool> alive, Action<string> requestStop, Action<int> kill, Action<string> say, int pollMs = 500)
        {
            _planPath = Path.GetFullPath(planPath);
            _launch = launch;
            _alive = alive;
            _requestStop = requestStop;
            _kill = kill;
            _say = say;
            _pollMs = pollMs;
        }

        /// <summary>Same as a "stop" request, for Ctrl+C.</summary>
        public void Interrupt() => _interrupt = true;

        public int Run(DateTime? startAtUtc = null, bool restart = false)
        {
            FileStream guard;
            try { guard = new FileStream(QueueFiles.Lock(_planPath), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException)
            {
                _say("[计划] 这份计划已经在运行，没有重复启动。");
                return ExitCodes.PreflightError;
            }
            using (guard)
            {
                var plan = QueuePlan.Load(_planPath);
                if (plan.Tasks.Count == 0)
                {
                    _say("[计划] 计划里没有任务。");
                    return ExitCodes.PreflightError;
                }
                File.Delete(QueueFiles.Control(_planPath)); // requests meant for an earlier start

                _state = QueueState.Load(_planPath);
                using (var self = Process.GetCurrentProcess())
                {
                    _state.RunnerPid = self.Id;
                    _state.RunnerStartUtc = self.StartTime.ToUniversalTime();
                }
                _state.EndReason = "";
                _state.StopAfterCurrent = false;
                _state.WaitingUntilUtc = null;
                // A new file for every start: an earlier overview is never overwritten.
                _state.ReportPath = Path.Combine(plan.Options.OutputRoot, "plan-report_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".html");

                // A task of a queue that died may still be running: wait for it instead of starting a second one beside it.
                var orphan = _state.Results.FirstOrDefault(r => r.State == QueueTaskState.Running);
                if (orphan != null && (_alive(orphan.Pid, orphan.ProcessStartUtc) || RunProcess.ExitCode(orphan.LogPath) != null))
                {
                    _say($"[计划] 接上仍在运行的任务：{orphan.Task.Title}");
                    Save();
                    Follow(orphan);
                }
                _state.Results.RemoveAll(r => r.State == QueueTaskState.Running || (r.State == QueueTaskState.Interrupted && !_stopNow)
                    || (restart && r != orphan) || plan.Tasks.All(t => t.Id != r.TaskId));
                Save();

                string end = _stopNow ? "已停止" : WaitForStart(startAtUtc) ? RunAll(ref plan) : "已停止";
                _state.EndReason = end;
                _state.WaitingUntilUtc = null;
                Save();
                WriteReport(plan);
                Report(plan, end);
                return Severity(end);
            }
        }

        private void Save() => QueueFiles.Save(QueueFiles.State(_planPath), Utilities.ToJson(_state));

        private bool WaitForStart(DateTime? startAtUtc)
        {
            if (startAtUtc == null || startAtUtc <= DateTime.UtcNow) return true;
            _state.WaitingUntilUtc = startAtUtc;
            Save();
            _say($"[计划] 等到 {startAtUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm} 开始。");
            while (DateTime.UtcNow < startAtUtc)
            {
                ReadControl(null);
                if (_stopNow) return false;
                Thread.Sleep(_pollMs);
            }
            _state.WaitingUntilUtc = null;
            Save();
            return true;
        }

        private string RunAll(ref QueuePlan plan)
        {
            DateTime? rested = null;
            while (true)
            {
                ReadControl(null);
                if (_stopNow || _state.StopAfterCurrent) return "已停止";

                try { plan = QueuePlan.Load(_planPath); }
                catch (Newtonsoft.Json.JsonException ex) { _say("[计划] 计划文件读不懂，继续使用上一次读到的内容：" + ex.Message); }
                var tasks = plan.Tasks;
                var task = tasks.FirstOrDefault(t => _state.For(t.Id) == null);
                if (task == null) return "全部完成";
                // Reads the plan again on every pass: it may be edited during the pause.
                if (rested != null && DateTime.UtcNow < rested.Value.AddSeconds(Math.Max(0, plan.PauseSeconds))) { Thread.Sleep(_pollMs); continue; }

                _say($"[计划] {tasks.IndexOf(task) + 1}/{tasks.Count}　{task.Title}");
                var r = Start(task, plan.Options);
                Follow(r);
                rested = DateTime.UtcNow;
                WriteReport(plan);
                _say($"[计划] 结果：{r.Headline}");
                if (plan.StopOnFailure && r.Failed) return "有任务失败，已停止";
            }
        }

        private QueueTaskResult Start(RunTask task, RunOptions options)
        {
            string logDir = Path.Combine(Path.GetDirectoryName(_planPath), "logs");
            Directory.CreateDirectory(logDir);
            Directory.CreateDirectory(options.OutputRoot);
            var r = new QueueTaskResult
            {
                TaskId = task.Id,
                Task = task,
                StartedUtc = DateTime.UtcNow,
                LogPath = Path.Combine(logDir, DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + task.Id + ".log")
            };
            (r.Pid, r.ProcessStartUtc) = _launch(task.Arguments(options), r.LogPath);
            _state.Results.Add(r);
            Save();
            return r;
        }

        /// <summary>Waits for a task to end, passing on stop requests, and records its conclusion.</summary>
        private void Follow(QueueTaskResult r)
        {
            var log = new FileTail(r.LogPath);
            var problems = new List<string>();
            bool skip = false, sent = false;
            while (true)
            {
                bool alive = _alive(r.Pid, r.ProcessStartUtc); // before reading: then nothing written before the end is missed
                try
                {
                    foreach (string line in log.ReadNewLines())
                    {
                        string dir = RunProcess.SessionDir(line), problem = RunProcess.Problem(line);
                        if (dir != null && r.RunDir.Length == 0) { r.RunDir = dir; Save(); }
                        if (problem != null) problems.Add(problem);
                    }
                }
                catch (IOException) { }
                if (!alive) break;

                skip |= ReadControl(r.TaskId);
                if ((skip || _stopNow) && !sent)
                {
                    sent = true;
                    if (r.RunDir.Length > 0) _requestStop(r.RunDir);
                    else _kill(r.Pid); // nothing has been measured yet, so there is nothing to save
                }
                Thread.Sleep(_pollMs);
            }

            r.EndedUtc = DateTime.UtcNow;
            r.ExitCode = RunProcess.ExitCode(r.LogPath);
            var s = RunProcess.Summary(r.RunDir);
            bool aborted = r.ExitCode == ExitCodes.UserAborted;
            r.State = _stopNow && (aborted || r.ExitCode == null) ? QueueTaskState.Interrupted : skip || aborted ? QueueTaskState.Skipped : QueueTaskState.Finished;
            if (s != null)
            {
                r.Status = string.IsNullOrEmpty(s.OverallStatus) ? VerdictStatus.NotEvaluated : s.OverallStatus;
                r.Headline = s.OverallHeadline;
            }
            else if (r.State == QueueTaskState.Finished)
            {
                r.Status = VerdictStatus.Red;
                r.Headline = problems.Count > 0 ? string.Join("；", problems.Distinct().Select(p => p.TrimEnd('。')))
                    : r.ExitCode == ExitCodes.PreflightError ? "工程没有通过检查，没有开始压测" : "运行意外中断，没有生成报告";
            }
            if (r.State == QueueTaskState.Skipped) r.Headline = "被跳过" + (s != null ? "，已有数据的结论：" + r.Headline : "");
            else if (r.State == QueueTaskState.Interrupted) r.Headline = "计划停止时被中断，下次开始会重跑";
            Save();
        }

        /// <returns>true when the current task is to be skipped</returns>
        private bool ReadControl(string currentTaskId)
        {
            if (_interrupt) _stopNow = true;
            string path = QueueFiles.Control(_planPath);
            if (!File.Exists(path)) return false;
            string cmd;
            try
            {
                cmd = QueueFiles.ReadShared(path).Trim();
                File.Delete(path);
            }
            catch (IOException) { return false; } // being replaced right now; the next look finds it
            catch (UnauthorizedAccessException) { return false; }

            if (cmd == QueueFiles.Stop) _stopNow = true;
            else if (cmd == QueueFiles.StopAfterCurrent || cmd == QueueFiles.KeepGoing)
            {
                _state.StopAfterCurrent = cmd == QueueFiles.StopAfterCurrent;
                Save();
            }
            // The id guards against skipping the next task when the meant one ended in the meantime.
            else if (cmd == QueueFiles.Skip || cmd == QueueFiles.Skip + ":" + currentTaskId) return currentTaskId != null;
            return false;
        }

        private void WriteReport(QueuePlan plan)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_state.ReportPath));
                QueueReport.Write(_state.ReportPath, plan, _state);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _say("[计划] 汇总报告没有写成：" + ex.Message); }
        }

        private void Report(QueuePlan plan, string end)
        {
            _say("");
            _say($"[计划] {end}");
            foreach (var t in plan.Tasks)
            {
                var r = _state.For(t.Id);
                string text = r == null ? "没有运行" : r.Headline;
                _say($"  {plan.Tasks.IndexOf(t) + 1}. {t.Title}　{text}");
                string report = r == null || r.RunDir.Length == 0 ? "" : Path.Combine(r.RunDir, "analysis", "report.html");
                if (File.Exists(report)) _say("     " + report);
            }
            if (File.Exists(_state.ReportPath)) _say("[计划] 汇总报告: " + _state.ReportPath);
        }

        private int Severity(string end)
        {
            if (end == "已停止") return ExitCodes.UserAborted;
            if (_state.Results.Any(r => r.Failed)) return ExitCodes.Fail;
            return _state.Results.Any(r => r.State == QueueTaskState.Skipped || r.ExitCode == ExitCodes.Warn || r.ExitCode == ExitCodes.DiagPartial) ? ExitCodes.Warn : ExitCodes.Pass;
        }
    }
}
