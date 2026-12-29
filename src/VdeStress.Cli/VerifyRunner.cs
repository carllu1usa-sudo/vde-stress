using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using VdeStress.Analyzer;
using VdeStress.Common;

namespace VdeStress.Cli
{
    /// <summary>Checks results against known truths and approved baselines: runs the cases of a suite, judges them, writes the report.</summary>
    public static class VerifyRunner
    {
        public static int Execute(string suitePath, StressConfig config)
        {
            bool mock = suitePath == VerifyCase.MockProject;
            if (!mock)
            {
                suitePath = Path.GetFullPath(suitePath);
                if (!File.Exists(suitePath))
                {
                    Console.Error.WriteLine("[PREFLIGHT_ERROR] 找不到文件：" + suitePath);
                    return ExitCodes.PreflightError;
                }
            }
            VerifySuite suite;
            try { suite = mock ? VerifySuite.ForProject(suitePath) : VerifySuite.Load(suitePath); }
            catch (InvalidDataException ex)
            {
                Console.Error.WriteLine("[PREFLIGHT_ERROR] " + ex.Message);
                return ExitCodes.PreflightError;
            }
            if (string.IsNullOrWhiteSpace(config.VdeRoot)) config.VdeRoot = suite.VdeRoot;
            config.Mode = "verify";
            if (suite.Mock != null) config.Mock = suite.Mock;

            string root = string.IsNullOrWhiteSpace(config.OutputRoot) ? Path.Combine(Directory.GetCurrentDirectory(), "runs") : Path.GetFullPath(config.OutputRoot);
            string safe = string.Join("_", suite.Name.Split(Path.GetInvalidFileNameChars()));
            string runDir = Path.Combine(root, $"{DateTime.Now:yyyyMMdd_HHmmss}_verify_{safe}");
            for (int n = 2; Directory.Exists(runDir); n++) runDir = Path.Combine(root, $"{DateTime.Now:yyyyMMdd_HHmmss}_verify_{safe}-{n}");
            Directory.CreateDirectory(VerifyFiles.Dir(runDir));
            Directory.CreateDirectory(Path.Combine(runDir, "logs"));
            Console.WriteLine($"[会话] {runDir}"); // the queue and the workbench locate the run by this line

            var run = new VerifyRun { SuitePath = suitePath, Suite = suite, StartedUtc = DateTime.UtcNow };
            Utilities.WriteJsonAtomic(VerifyFiles.Run(runDir), run);

            Win32Native.SetThreadExecutionState(Win32Native.EXECUTION_STATE.ES_CONTINUOUS | Win32Native.EXECUTION_STATE.ES_SYSTEM_REQUIRED);
            try
            {
                // One start of the host per project: loading can take minutes, running a case takes seconds.
                foreach (var group in suite.Cases.Select((c, i) => (Case: c, Index: i)).GroupBy(x => x.Case.Project, StringComparer.OrdinalIgnoreCase))
                {
                    if (RunOrchestrator.IsStopRequested(runDir)) break;
                    RunProject(config, suite, group.Key, group.ToList(), runDir);
                }
            }
            finally { Win32Native.SetThreadExecutionState(Win32Native.EXECUTION_STATE.ES_CONTINUOUS); }

            run.EndedUtc = DateTime.UtcNow;
            run.Stopped = RunOrchestrator.IsStopRequested(runDir);
            Utilities.WriteJsonAtomic(VerifyFiles.Run(runDir), run);
            return JudgeAndReport(runDir, run);
        }

        private static void RunProject(StressConfig config, VerifySuite suite, string project, List<(VerifyCase Case, int Index)> cases, string runDir)
        {
            void Record(int index, Action<VerifyCaseResult> fill)
            {
                var r = new VerifyCaseResult { Name = suite.Cases[index].Name };
                fill(r);
                Utilities.WriteJsonAtomic(VerifyFiles.Case(runDir, index), r);
            }

            var batch = new VerifyBatch { WorkingProject = project, ProjectSha256 = "mock" };
            foreach (var x in cases)
            {
                try
                {
                    batch.Cases.Add(new VerifyBatchCase { Index = x.Index, Name = x.Case.Name, Repeat = suite.RepeatOf(x.Case), Values = x.Case.Values, Steps = VerifyStep.Expand(x.Case) });
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException) { Record(x.Index, r => r.SetupProblem = ex.Message); }
            }
            if (batch.Cases.Count == 0) return;
            void All(Action<VerifyCaseResult> fill) { foreach (var c in batch.Cases) Record(c.Index, fill); }

            config.TargetKind = project == VerifyCase.MockProject ? "mock" : "vde";
            config.ProjectPath = project;
            string workDir = Path.Combine(runDir, "workcopy");
            var env = RunOrchestrator.CaptureEnvironment(config, Win32Native.GetQpcTicks());
            if (config.TargetKind == "vde")
            {
                if (!File.Exists(project)) { All(r => r.SetupProblem = "找不到工程：" + project); return; }
                if (!Directory.Exists(env.VdeRoot)) { All(r => r.SetupProblem = "找不到 VDE 安装目录。请在界面的“设置”里填写，或用 --vde-root 指定。"); return; }
                Console.WriteLine($"[比对] 正在复制工程 {Path.GetFileName(project)}…");
                Directory.CreateDirectory(workDir);
                batch.WorkingProject = Path.Combine(workDir, Path.GetFileName(project));
                try { File.Copy(project, batch.WorkingProject, overwrite: true); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { All(r => r.SetupProblem = "工程不能复制：" + ex.Message); return; }
                batch.ProjectSha256 = Utilities.ComputeFileSha256(batch.WorkingProject); // of the very file that is run
            }

            string configPath = Path.Combine(VerifyFiles.Dir(runDir), "host-config.json"), batchPath = Path.Combine(VerifyFiles.Dir(runDir), "batch.json");
            Utilities.WriteJsonAtomic(configPath, config);
            try
            {
                // A crash or a hang costs the case it happened in; the others get a fresh process.
                while (batch.Cases.Count > 0 && !RunOrchestrator.IsStopRequested(runDir))
                {
                    Utilities.WriteJsonAtomic(batchPath, batch);
                    File.Delete(VerifyFiles.Progress(runDir));
                    var psi = new ProcessStartInfo(RunOrchestrator.ResolveToolExe("VdeStress.Host.exe"),
                        $"--action verify --config \"{configPath}\" --batch \"{batchPath}\" --run-dir \"{runDir}\" --working-project \"{batch.WorkingProject}\"");
                    if (config.TargetKind == "vde") RunOrchestrator.ApplyVdeEnvironment(psi, env.VdeRoot);

                    var watch = new ProgressWatch(VerifyFiles.Progress(runDir), config);
                    BoundedProcessResult res;
                    using (var job = new JobObjectGuard())
                        res = BoundedProcess.Run(psi, 0, p => Win32Native.KillProcessTree(p.Id), () => RunOrchestrator.IsStopRequested(runDir) || watch.Hangs(), p => job.Assign(p));
                    File.AppendAllText(Path.Combine(runDir, "logs", "host.log"), res.StdOut + res.StdErr, Encoding.UTF8);

                    batch.Cases.RemoveAll(c => File.Exists(VerifyFiles.Case(runDir, c.Index)));
                    if (batch.Cases.Count == 0 || RunOrchestrator.IsStopRequested(runDir)) break;

                    string why = watch.Problem.Length > 0 ? watch.Problem : "程序崩溃：" + Win32Native.DecodeNativeExitCode(res.ExitCode);
                    if (watch.Loading)
                    {
                        // It would fail in the same way for every case.
                        string reported = res.StdErr.Split('\n').FirstOrDefault(l => l.StartsWith("VERIFY_LOAD_FAILED: ", StringComparison.Ordinal))?.Substring(20).Trim();
                        All(r => r.Failure = "工程没有加载成功。" + (reported ?? why));
                        break;
                    }
                    Record(batch.Cases[0].Index, r => r.Failure = watch.Where + why);
                    batch.Cases.RemoveAt(0);
                }
            }
            finally { try { if (Directory.Exists(workDir)) Directory.Delete(workDir, true); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { } }
        }

        /// <summary>Follows the note the host leaves before every step and notices when it stays the same for too long.</summary>
        private sealed class ProgressWatch
        {
            private readonly string _path;
            private readonly StressConfig _config;
            private readonly Stopwatch _since = Stopwatch.StartNew();
            private string _last = "load";
            private string _shown = "";

            public ProgressWatch(string path, StressConfig config) { _path = path; _config = config; }
            public string Problem { get; private set; } = "";
            public bool Loading { get { Read(); return _last == "load"; } }

            public string Where
            {
                get
                {
                    var p = _last.Split('|');
                    return p.Length < 3 ? "" : (p[1].Length > 0 ? $"图像 {p[1]} " : "") + (p[2] == "0" ? "设置输入时" : $"第 {p[2]} 次运行时");
                }
            }

            private void Read()
            {
                try
                {
                    if (!File.Exists(_path)) return;
                    string now = QueueFiles.ReadShared(_path);
                    if (now.Length == 0 || now == _last) return;
                    _last = now;
                    _since.Restart();
                    string c = now.Split('|')[0];
                    if (c != _shown && int.TryParse(c, out int index)) Console.WriteLine($"[比对] 用例 {index + 1}");
                    _shown = c;
                }
                catch (IOException) { } // being written right now
            }

            public bool Hangs()
            {
                Read();
                int limit = _last == "load" ? _config.LoadTimeoutSeconds : _last == "close" ? _config.PostRunTimeoutSeconds : _config.SingleRunTimeoutSeconds;
                if (_since.Elapsed.TotalSeconds < limit) return false;
                Problem = $"超过 {limit} 秒没有反应，已强制结束。";
                return true;
            }
        }

        private static List<VerifyCaseResult> Results(string runDir, VerifyRun run) => run.Suite.Cases.Select((c, i) =>
        {
            string p = VerifyFiles.Case(runDir, i);
            return File.Exists(p) ? Utilities.FromJson<VerifyCaseResult>(File.ReadAllText(p, Encoding.UTF8)) : null;
        }).ToList();

        private static VerifyRun LoadRun(string runDir) => Utilities.FromJson<VerifyRun>(File.ReadAllText(VerifyFiles.Run(runDir), Encoding.UTF8));

        private static string BaselineDir(VerifyRun run, string runDir) =>
            // The built-in project has no folder of its own.
            run.SuitePath == VerifyCase.MockProject ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(runDir)), "mock.baseline") : VerifySuite.BaselineDir(run.SuitePath);

        private static int JudgeAndReport(string runDir, VerifyRun run)
        {
            var results = Results(runDir, run);
            string baselines = BaselineDir(run, runDir);
            var verdicts = new List<VerifyCaseVerdict>();
            for (int i = 0; i < results.Count; i++)
            {
                var c = run.Suite.Cases[i];
                try { verdicts.Add(VerifyJudge.Judge(run.Suite, c, results[i], VerifyBaseline.Load(baselines, c.Name))); }
                catch (Newtonsoft.Json.JsonException) { verdicts.Add(new VerifyCaseVerdict { Name = c.Name, Project = c.Project, Reason = "基准文件损坏，读不出来：" + VerifyBaseline.FileName(c.Name), CannotApprove = "基准文件损坏" }); }
            }
            var summary = VerifyJudge.Summarize(run, runDir, verdicts, results);
            Utilities.WriteJsonAtomic(VerifyFiles.Verdicts(runDir), verdicts);
            Utilities.WriteTextAtomic(Path.Combine(runDir, "analysis", "report.html"), VerifyReport.Build(run, runDir, summary, verdicts, results));
            Utilities.WriteJsonAtomic(Path.Combine(runDir, "analysis", "summary.json"), summary); // last: whoever finds it may open the report

            foreach (var v in verdicts) Console.WriteLine($"  {(v.Status == VerdictStatus.Green ? "正确  " : v.Status == VerdictStatus.Red ? "不对  " : "无结论")} {v.Name}　{v.Reason}");
            Console.WriteLine($"[结论] {summary.OverallHeadline}");
            Console.WriteLine($"[报告] {Path.Combine(runDir, "analysis", "report.html")}");
            if (verdicts.Any(v => v.AwaitsApproval)) Console.WriteLine($"[基准] 核对报告里的输出后，用 vde-stress approve --run-dir \"{runDir}\" 确认为基准");
            return summary.RecommendedExitCode;
        }

        /// <summary>Judges the recorded results again, with the tolerances, truths and baselines as they are now.</summary>
        public static int Reanalyze(string runDir)
        {
            var run = LoadRun(runDir);
            if (VerifySuite.IsSuite(run.SuitePath) && File.Exists(run.SuitePath))
            {
                VerifySuite now;
                try { now = VerifySuite.Load(run.SuitePath); }
                catch (InvalidDataException ex) { Console.Error.WriteLine(ex.Message); return ExitCodes.PreflightError; }
                run.Suite.Tolerance = now.Tolerance;
                run.Suite.Rules = now.Rules;
                foreach (var c in run.Suite.Cases)
                {
                    var n = now.Cases.FirstOrDefault(x => x.Name == c.Name);
                    if (n == null) continue;
                    c.Expect = n.Expect;
                    c.ExpectStatus = n.ExpectStatus;
                    c.Rules = n.Rules;
                }
            }
            return JudgeAndReport(runDir, run);
        }

        public static int Approve(string runDir, string onlyCase, string by)
        {
            if (!File.Exists(VerifyFiles.Run(runDir)))
            {
                Console.Error.WriteLine("这不是一次结果比对的文件夹：" + runDir);
                return ExitCodes.PreflightError;
            }
            var run = LoadRun(runDir);
            var results = Results(runDir, run);
            string dir = BaselineDir(run, runDir);
            int done = 0, refused = 0, found = 0;
            for (int i = 0; i < results.Count; i++)
            {
                var c = run.Suite.Cases[i];
                if (!string.IsNullOrEmpty(onlyCase) && c.Name != onlyCase) continue;
                found++;
                VerifyBaseline old = null;
                try { old = VerifyBaseline.Load(dir, c.Name); } catch (Newtonsoft.Json.JsonException) { } // damaged: it is replaced, and kept in the history
                var v = VerifyJudge.Judge(run.Suite, c, results[i], old);
                if (v.CannotApprove.Length > 0) { refused++; Console.WriteLine($"  没有确认 {c.Name}：{v.CannotApprove}"); continue; }
                if (!v.AwaitsApproval && old != null) { Console.WriteLine($"  不需要更新 {c.Name}：和现有基准一致"); continue; }
                VerifyJudge.ToBaseline(results[i], by, Path.GetFileName(Path.GetFullPath(runDir).TrimEnd('\\', '/'))).Save(dir);
                done++;
                Console.WriteLine($"  已确认 {c.Name}");
            }
            if (found == 0) { Console.Error.WriteLine("没有叫这个名称的用例：" + onlyCase); return ExitCodes.PreflightError; }
            Console.WriteLine($"[基准] 确认了 {done} 个用例，{refused} 个不能确认。" + (done > 0 ? "保存在 " + dir : ""));
            if (done > 0) JudgeAndReport(runDir, run);
            return refused > 0 ? ExitCodes.Warn : ExitCodes.Pass;
        }
    }
}
