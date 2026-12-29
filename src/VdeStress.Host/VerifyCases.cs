using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Host
{
    /// <summary>Runs the cases of one project and writes down what came out. Judging is left to the control side.</summary>
    internal static class VerifyCases
    {
        /// <summary>The project did not load; the reason is in the error output.</summary>
        public const string LoadFailed = "VERIFY_LOAD_FAILED: ";

        public static int Run(StressConfig config, string batchPath, string runDir, Func<IToolBlockAdapter> create)
        {
            var batch = Utilities.FromJson<VerifyBatch>(File.ReadAllText(batchPath, Encoding.UTF8));
            // The control side watches this file: no change for too long means that something hangs.
            void Progress(string what) => File.WriteAllText(VerifyFiles.Progress(runDir), what);

            Progress("load");
            using (var adapter = create())
            {
                PreflightReport project;
                try { project = adapter.InspectProject(config, batch.WorkingProject); }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(LoadFailed + (ex.InnerException ?? ex).Message.Replace("\r", " ").Replace("\n", " "));
                    return ExitCodes.Fail;
                }
                adapter.ReadAllOutputs = true;
                double msPerTick = 1000.0 / Math.Max(1, Win32Native.GetQpcFrequency());
                int seq = 0;

                foreach (var c in batch.Cases)
                {
                    var result = new VerifyCaseResult { Name = c.Name, ProjectSha256 = batch.ProjectSha256, EngineVersion = adapter.EngineVersion };
                    if (project.SideEffects.Count > 0 && !config.AllowSideEffects)
                        result.SetupProblem = $"工程里有 {project.SideEffects.Count} 处会写文件、通信或操作相机（如 {project.SideEffects[0].ToolPath}），默认不运行。确认安全后加 --allow-side-effects，或在界面的“设置”里放行。";
                    else
                    {
                        try
                        {
                            foreach (var v in c.Values) adapter.SetInput(v.Key, v.Value, isFile: false);
                            foreach (var step in c.Steps)
                            {
                                Progress($"{c.Index}|{step.Key}|0");
                                foreach (var i in step.Images) adapter.SetInput(i.Key, i.Value, isFile: true);
                                var r = new VerifyStepResult { Key = step.Key, InputSha256 = step.InputSha256 };
                                for (int n = 1; n <= c.Repeat; n++)
                                {
                                    Progress($"{c.Index}|{step.Key}|{n}");
                                    var cap = adapter.ExecuteOnce(++seq, true);
                                    // What a failed tool still shows belongs to an earlier image.
                                    var outputs = cap.ScalarValues.Where(o => { var st = VerifyCaseResult.StatusOf(o.Key, cap.NodeStatuses); return st == null || VerifyCaseResult.HasResult(st); }).Concat(cap.NodeStatuses.Select(s => new KeyValuePair<string, string>(s.Key + VerifyCaseResult.StatusSuffix, s.Value)));
                                    bool failed = cap.Outcome == "RootException" || cap.Outcome == "ToolException";
                                    r.Add(outputs, cap.RootStatus, failed ? (cap.Error.Length > 0 ? cap.Error : cap.Message.Length > 0 ? cap.Message : cap.RootStatus) : "", (cap.QpcRunEnd - cap.QpcRunStart) * msPerTick);
                                    if (n == 1) r.Unread.AddRange(cap.UncheckedNonScalarOutputs);
                                }
                                result.Steps.Add(r);
                            }
                        }
                        catch (InvalidDataException ex) { result.SetupProblem = ex.Message; }
                        // The next case starts from the project as it was saved.
                        adapter.ResetInputs();
                    }
                    Utilities.WriteJsonAtomic(VerifyFiles.Case(runDir, c.Index), result);
                }
                Progress("close");
            }
            return ExitCodes.Pass;
        }
    }
}
