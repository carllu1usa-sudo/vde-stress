using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace VdeStress.Common
{
    /// <summary>What to check: projects, the inputs they are given, and what must come out. Written by hand.</summary>
    public class VerifySuite
    {
        public const string Extension = ".suite.json";

        public string Name { get; set; } = "";
        public string VdeRoot { get; set; } = "";
        /// <summary>Allowed difference between two numbers when no rule says otherwise.</summary>
        public double Tolerance { get; set; }
        /// <summary>How often every image is run. More than once shows whether the result is repeatable.</summary>
        public int Repeat { get; set; } = 3;
        public List<VerifyRule> Rules { get; set; } = new List<VerifyRule>();
        public List<VerifyCase> Cases { get; set; } = new List<VerifyCase>();
        /// <summary>Only for projects called "mock".</summary>
        public MockScenarioOptions Mock { get; set; }

        public static bool IsSuite(string path) => (path ?? "").EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

        /// <summary>A plain project counts as a suite with one case and no images.</summary>
        /// <exception cref="InvalidDataException">The file does not say clearly what to check.</exception>
        public static VerifySuite Load(string path)
        {
            path = Path.GetFullPath(path);
            if (!IsSuite(path)) return ForProject(path);
            VerifySuite s;
            try
            {
                // A misspelt "Tolerance" that is silently ignored would turn into a wrong verdict.
                s = JsonConvert.DeserializeObject<VerifySuite>(File.ReadAllText(path, Encoding.UTF8), new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error });
            }
            catch (JsonException ex) { throw new InvalidDataException("用例集读不懂：" + ex.Message, ex); }
            if (s == null) throw new InvalidDataException("用例集是空的。");
            if (string.IsNullOrWhiteSpace(s.Name)) s.Name = Path.GetFileName(path).Substring(0, Path.GetFileName(path).Length - Extension.Length);
            s.Check(Path.GetDirectoryName(path));
            return s;
        }

        public static VerifySuite ForProject(string project)
        {
            string name = project == VerifyCase.MockProject ? "模拟工程" : Path.GetFileNameWithoutExtension(project);
            return new VerifySuite { Name = name, Cases = { new VerifyCase { Name = name, Project = project } } };
        }

        /// <summary>Approved results live beside the suite, so that both can be kept under version control together.</summary>
        public static string BaselineDir(string suitePath)
        {
            suitePath = Path.GetFullPath(suitePath);
            string stem = IsSuite(suitePath) ? suitePath.Substring(0, suitePath.Length - Extension.Length) : Path.ChangeExtension(suitePath, null);
            return stem + ".baseline";
        }

        private void Check(string dir)
        {
            void Bad(string why) => throw new InvalidDataException("用例集有错：" + why);
            string Full(string p)
            {
                // Only the folder goes through GetFullPath: the .NET Framework refuses the * of a file name there.
                var (folder, name) = VerifyStep.Split(p ?? "");
                if (folder.IndexOf('*') >= 0) Bad($"路径“{p}”里的 * 只能写在文件名里，不能写在文件夹里。");
                if ((p ?? "").IndexOfAny(new[] { '"', '<', '>', '|', '?', '\0', '\n', '\r', '\t' }) >= 0) Bad($"路径“{p}”里有不能使用的字符。");
                return Path.Combine(Path.GetFullPath(Path.Combine(dir, folder)), name);
            }

            Rules = Rules ?? new List<VerifyRule>();
            if (Cases == null || Cases.Count == 0) Bad("没有任何用例（Cases）。");
            if (!(Tolerance >= 0) || Repeat < 1) Bad("Tolerance 不能小于 0，Repeat 至少是 1。");
            if (!string.IsNullOrWhiteSpace(VdeRoot)) VdeRoot = Full(VdeRoot);
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Cases.Count; i++)
            {
                var c = Cases[i];
                if (c == null || string.IsNullOrWhiteSpace(c.Name)) Bad($"第 {i + 1} 个用例没有名称（Name）。");
                if (!files.Add(VerifyBaseline.FileName(c.Name))) Bad($"有两个用例都叫“{c.Name}”，名称不能重复。");
                if (string.IsNullOrWhiteSpace(c.Project)) Bad($"用例“{c.Name}”没有写工程（Project）。");
                if (c.Project != VerifyCase.MockProject) c.Project = Full(c.Project);
                c.ExpectStatus = (c.ExpectStatus ?? "").Trim();
                if (c.ExpectStatus.Length > 0 && !new[] { "Accept", "Warning", "Reject", "Error" }.Contains(c.ExpectStatus, StringComparer.OrdinalIgnoreCase)) Bad($"用例“{c.Name}”的 ExpectStatus 只能是 Accept、Warning、Reject 或 Error。");
                if (c.Repeat < 0) Bad($"用例“{c.Name}”的 Repeat 不能小于 0。");
                c.Images = (c.Images ?? new Dictionary<string, string>()).ToDictionary(x => x.Key, x => Full(x.Value));
                c.Values = c.Values ?? new Dictionary<string, string>();
                c.Rules = c.Rules ?? new List<VerifyRule>();
                c.Expect = c.Expect ?? new List<VerifyExpectation>();
                foreach (var e in c.Expect)
                {
                    if (e == null || string.IsNullOrWhiteSpace(e.Output)) Bad($"用例“{c.Name}”有一条真值没有写输出名（Output）。");
                    if (e.Truth.HasValue == (e.Text != null)) Bad($"用例“{c.Name}”的“{e.Output}”：Truth（数值）和 Text（文字）要写一个，并且只写一个。");
                    if (e.Truth.HasValue && !(e.Tolerance >= 0)) Bad($"用例“{c.Name}”的“{e.Output}”没有写允许误差（Tolerance）。");
                    if (e.Max3Sigma.HasValue && !(e.Max3Sigma >= 0 && e.Truth.HasValue)) Bad($"用例“{c.Name}”的“{e.Output}”：Max3Sigma 只能和 Truth 一起用，并且不能小于 0。");
                }
            }
            foreach (var r in Rules.Concat(Cases.SelectMany(c => c.Rules)))
                if (r == null || string.IsNullOrWhiteSpace(r.Output) || r.Ignore == r.Tolerance.HasValue || r.Tolerance < 0)
                    Bad($"规则“{r?.Output}”要写 Output，再写 Ignore 或 Tolerance 其中一个。");
        }

        public int RepeatOf(VerifyCase c) => c.Repeat > 0 ? c.Repeat : Repeat;

        /// <summary>The last rule that fits decides; null means the output is not compared.</summary>
        public double? ToleranceFor(VerifyCase c, string output)
        {
            var r = Rules.Concat(c.Rules).LastOrDefault(x => x.Fits(output));
            return r == null ? Tolerance : r.Ignore ? (double?)null : r.Tolerance;
        }
    }

    public class VerifyRule
    {
        /// <summary>Output name; * stands for any characters.</summary>
        public string Output { get; set; } = "";
        public bool Ignore { get; set; }
        public double? Tolerance { get; set; }

        private Regex _regex;

        public bool Fits(string output) =>
            (_regex ?? (_regex = new Regex("^" + Regex.Escape(Output).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.Singleline))).IsMatch(output);
    }

    public class VerifyExpectation
    {
        public string Output { get; set; } = "";
        public double? Truth { get; set; }
        /// <summary>Largest error allowed for any single measurement.</summary>
        public double? Tolerance { get; set; }
        /// <summary>Largest spread allowed over all images and repeats of the case.</summary>
        public double? Max3Sigma { get; set; }
        /// <summary>For text such as codes and characters: must be equal.</summary>
        public string Text { get; set; }
    }

    public class VerifyCase
    {
        public const string MockProject = "mock";

        public string Name { get; set; } = "";
        public string Project { get; set; } = "";
        /// <summary>Where an image goes ("tool path.terminal or property") and the file. The file name may contain * to run several images.</summary>
        public Dictionary<string, string> Images { get; set; } = new Dictionary<string, string>();
        /// <summary>Parameters to change before running, same notation.</summary>
        public Dictionary<string, string> Values { get; set; } = new Dictionary<string, string>();
        public int Repeat { get; set; }
        /// <summary>Accept, Reject or Error. Empty: anything but an error.</summary>
        public string ExpectStatus { get; set; } = "";
        public List<VerifyExpectation> Expect { get; set; } = new List<VerifyExpectation>();
        public List<VerifyRule> Rules { get; set; } = new List<VerifyRule>();
    }

    /// <summary>One set of inputs: usually one image.</summary>
    public class VerifyStep
    {
        /// <summary>File names of the images. Stays the same when the suite is moved.</summary>
        public string Key { get; set; } = "";
        public Dictionary<string, string> Images { get; set; } = new Dictionary<string, string>();
        /// <summary>Fingerprint of the images and changed parameters; a baseline is only valid for exactly these.</summary>
        public string InputSha256 { get; set; } = "";

        /// <exception cref="InvalidDataException">The images cannot be found or do not fit together.</exception>
        public static List<VerifyStep> Expand(VerifyCase c)
        {
            var sets = c.Images.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => (Target: x.Key, Files: Find(x.Value))).ToList();
            int count = sets.Count == 0 ? 1 : sets.Max(s => s.Files.Count);
            var odd = sets.FirstOrDefault(s => s.Files.Count != count && s.Files.Count != 1);
            if (odd.Files != null) throw new InvalidDataException($"几路图像的数量不一致：{odd.Target} 有 {odd.Files.Count} 张，另一路有 {count} 张。");

            var steps = new List<VerifyStep>();
            for (int i = 0; i < count; i++)
            {
                var images = sets.ToDictionary(s => s.Target, s => s.Files[s.Files.Count == 1 ? 0 : i]);
                var print = new StringBuilder();
                foreach (var s in sets) print.Append(s.Target).Append('=').Append(Utilities.ComputeFileSha256(images[s.Target])).Append('\n');
                foreach (var v in c.Values.OrderBy(x => x.Key, StringComparer.Ordinal)) print.Append(v.Key).Append(':').Append(v.Value).Append('\n');
                steps.Add(new VerifyStep { Images = images, Key = string.Join(" + ", sets.Select(s => Path.GetFileName(images[s.Target]))), InputSha256 = Utilities.ComputeStringSha256(print.ToString()) });
            }
            return steps;
        }

        internal static (string Folder, string Name) Split(string path)
        {
            int cut = path.LastIndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }) + 1;
            return (path.Substring(0, cut), path.Substring(cut));
        }

        private static List<string> Find(string pattern)
        {
            var (dir, name) = Split(pattern);
            var files = !Directory.Exists(dir) ? new List<string>()
                : name.Contains("*") ? Directory.GetFiles(dir, name).OrderBy(f => f, StringComparer.Ordinal).ToList()
                : File.Exists(pattern) ? new List<string> { pattern } : new List<string>();
            if (files.Count == 0) throw new InvalidDataException("找不到图像：" + pattern);
            return files;
        }
    }

    /// <summary>What came out of one set of inputs. One value per repeat; null where an output was missing.</summary>
    public class VerifyStepResult
    {
        public string Key { get; set; } = "";
        public string InputSha256 { get; set; } = "";
        public List<string> RootStatus { get; set; } = new List<string>();
        /// <summary>Empty when the project ran without an error.</summary>
        public List<string> Errors { get; set; } = new List<string>();
        public List<double> Milliseconds { get; set; } = new List<double>();
        public SortedDictionary<string, List<string>> Outputs { get; set; } = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        public List<string> Unread { get; set; } = new List<string>();

        public void Add(IEnumerable<KeyValuePair<string, string>> outputs, string rootStatus, string error, double ms)
        {
            int n = RootStatus.Count;
            foreach (var o in outputs)
            {
                if (!Outputs.TryGetValue(o.Key, out var values)) Outputs[o.Key] = values = Enumerable.Repeat<string>(null, n).ToList();
                values.Add(o.Value);
            }
            foreach (var values in Outputs.Values) if (values.Count == n) values.Add(null);
            RootStatus.Add(rootStatus ?? "");
            Errors.Add(error ?? "");
            Milliseconds.Add(ms);
        }
    }

    /// <summary>Written by the host when a case is through. A case without this file did not finish.</summary>
    public class VerifyCaseResult
    {
        /// <summary>Appended to a tool path: the state of the tool, compared like any other output.</summary>
        public const string StatusSuffix = "#状态";

        /// <summary>The tool has a result of its own. After an error its outputs may still show the result of the run before.</summary>
        public static bool HasResult(string status) => new[] { "Accept", "Warning", "Reject" }.Contains(status, StringComparer.OrdinalIgnoreCase);

        /// <summary>The state of the tool an output belongs to; null when it is not known.</summary>
        public static string StatusOf(string output, IEnumerable<KeyValuePair<string, string>> toolStatuses) =>
            toolStatuses.Where(t => output.StartsWith(t.Key + ".", StringComparison.OrdinalIgnoreCase)).OrderByDescending(t => t.Key.Length).Select(t => t.Value).FirstOrDefault();

        public string Name { get; set; } = "";
        public string ProjectSha256 { get; set; } = "";
        public string EngineVersion { get; set; } = "";
        /// <summary>The case could not be carried out as written, e.g. an image is missing. Says nothing about the project.</summary>
        public string SetupProblem { get; set; } = "";
        /// <summary>The project crashed, hung or did not load.</summary>
        public string Failure { get; set; } = "";
        public List<VerifyStepResult> Steps { get; set; } = new List<VerifyStepResult>();
    }

    /// <summary>Results a person has looked at and approved.</summary>
    public class VerifyBaseline
    {
        public string Case { get; set; } = "";
        public string ApprovedBy { get; set; } = "";
        public string ApprovedUtc { get; set; } = "";
        public string FromRun { get; set; } = "";
        public string EngineVersion { get; set; } = "";
        public string ProjectSha256 { get; set; } = "";
        public List<VerifyBaselineStep> Steps { get; set; } = new List<VerifyBaselineStep>();

        public static string FileName(string caseName)
        {
            string name = new string(caseName.Trim().Select(ch => ch < ' ' || "\\/:*?\"<>|".IndexOf(ch) >= 0 ? '_' : ch).ToArray()).TrimEnd('.');
            return (name.Length > 100 ? name.Substring(0, 80) + "_" + Utilities.ComputeStringSha256(name).Substring(0, 12) : name) + ".json";
        }

        /// <returns>null when nothing was approved yet</returns>
        /// <exception cref="JsonException">The file is damaged.</exception>
        public static VerifyBaseline Load(string dir, string caseName)
        {
            string p = Path.Combine(dir, FileName(caseName));
            return File.Exists(p) ? Utilities.FromJson<VerifyBaseline>(File.ReadAllText(p, Encoding.UTF8)) : null;
        }

        /// <summary>The file it replaces is kept in "history".</summary>
        public void Save(string dir)
        {
            string p = Path.Combine(dir, FileName(Case));
            if (File.Exists(p))
            {
                string old = Path.Combine(dir, "history");
                Directory.CreateDirectory(old);
                File.Copy(p, Path.Combine(old, Path.GetFileNameWithoutExtension(p) + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".json"));
            }
            Utilities.WriteJsonAtomic(p, this);
        }
    }

    public class VerifyBaselineStep
    {
        public string Key { get; set; } = "";
        public string InputSha256 { get; set; } = "";
        public string RootStatus { get; set; } = "";
        public SortedDictionary<string, string> Outputs { get; set; } = new SortedDictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>One start of the host: all cases of one project.</summary>
    public class VerifyBatch
    {
        public string WorkingProject { get; set; } = "";
        public string ProjectSha256 { get; set; } = "";
        public List<VerifyBatchCase> Cases { get; set; } = new List<VerifyBatchCase>();
    }

    public class VerifyBatchCase
    {
        public int Index { get; set; }
        public string Name { get; set; } = "";
        public int Repeat { get; set; } = 1;
        public Dictionary<string, string> Values { get; set; } = new Dictionary<string, string>();
        public List<VerifyStep> Steps { get; set; } = new List<VerifyStep>();
    }

    public static class VerifyFiles
    {
        public static string Dir(string runDir) => Path.Combine(runDir, "verify");
        public static string Run(string runDir) => Path.Combine(Dir(runDir), "run.json");
        public static string Case(string runDir, int index) => Path.Combine(Dir(runDir), $"case-{index:D4}.json");
        public static string Progress(string runDir) => Path.Combine(Dir(runDir), "progress.txt");
        public static string Verdicts(string runDir) => Path.Combine(runDir, "analysis", "verify.json");
    }

    public class VerifyRun
    {
        public string SuitePath { get; set; } = "";
        public DateTime StartedUtc { get; set; }
        public DateTime EndedUtc { get; set; }
        public bool Stopped { get; set; }
        /// <summary>The suite as it was at the start of the run.</summary>
        public VerifySuite Suite { get; set; } = new VerifySuite();
    }
}
