using System;
using System.Collections.Generic;
using System.Linq;
using VdeStress.Common;

namespace VdeStress.Cli
{
    /// <summary>Outcome of running the project once with a given set of tools enabled.</summary>
    public sealed class BisectTrial
    {
        public double BytesPerRun;
        /// <summary>One standard error; 0 = not known.</summary>
        public double StandardError;
        public bool Valid;
        public bool Aborted;
    }

    public enum BisectOutcome { BaselineInvalid, NotReproduced, FrameworkLeak, Searched, Aborted }

    public sealed class BisectSearchResult
    {
        public BisectOutcome Outcome;
        public double BaselineRate;
        public double FrameworkRate;
        public List<BisectSuspect> Suspects = new List<BisectSuspect>();
        public List<BisectUnresolved> Unresolved = new List<BisectUnresolved>();
        public double CounterProofRate;
        /// <summary>Growth after switching only the suspects back on; null when that was not measured.</summary>
        public double? RestoredRate;
        public bool CounterProofMeasured;
        public bool Verified;
        public int Trials;
        /// <summary>The largest growth of one tool that could have been missed because of noise; 0 = not known.</summary>
        public double Resolution;

        public int ExitCode
        {
            get
            {
                switch (Outcome)
                {
                    case BisectOutcome.Aborted: return ExitCodes.UserAborted;
                    case BisectOutcome.BaselineInvalid: return ExitCodes.DiagPartial;
                    case BisectOutcome.Searched:
                        return Verified && Unresolved.Count == 0 ? ExitCodes.DiagCompleted : ExitCodes.DiagPartial;
                    default: return ExitCodes.DiagCompleted;
                }
            }
        }

        /// <summary>The error of a slope shrinks with the length to the power of 1.5.</summary>
        private string Longer(double threshold) =>
            Resolution > threshold * 1.5 ? $"（每步延长到约 {Math.Ceiling(Math.Pow(Resolution / threshold, 2.0 / 3.0)):0} 倍可以测到 {threshold / 1024.0:0.#} KiB）" : "";

        public string Summarize(double threshold, int toolCount)
        {
            string Kib(double b) => (b / 1024.0).ToString("0.#") + " KiB";
            switch (Outcome)
            {
                case BisectOutcome.Aborted:
                    return $"用户已停止，共完成 {Trials} 步，结果不完整。";
                case BisectOutcome.BaselineInvalid:
                    return "全部工具启用时就有运行异常，每轮增长不可信，没有继续排查。先用标准压测解决异常。";
                case BisectOutcome.NotReproduced:
                    return $"全部启用时每轮只增长 {Kib(BaselineRate)}，没有超过{(Resolution > threshold ? $"能测准的下限 {Kib(Resolution)}" : $"阈值 {Kib(threshold)}")}，短跑没有复现内存增长。{Longer(threshold)}可以把每一步延长后再试。";
                case BisectOutcome.FrameworkLeak:
                    return $"禁用全部 {toolCount} 个工具后，每轮仍增长 {Kib(FrameworkRate)}。增长来自框架或运行环境，不是某个工具。";
            }

            var parts = new List<string>();
            parts.Add(Suspects.Count > 0
                ? $"共 {Trials} 步，找到 {Suspects.Count} 个工具在涨：" + string.Join("、", Suspects.Select(s => $"{s.ToolPath}（每轮 {Kib(s.BytesPerRun)}）"))
                : $"共 {Trials} 步，没有找到单个在涨的工具");
            if (Suspects.Count > 0)
            {
                if (Verified) parts.Add($"禁用后每轮增长降到 {Kib(CounterProofRate)}，恢复后回到 {Kib(RestoredRate ?? 0)}");
                else if (!CounterProofMeasured) parts.Add("步数或运行条件不够，没有完成禁用验证");
                else if (CounterProofRate - FrameworkRate >= threshold) parts.Add($"禁用它们之后每轮仍增长 {Kib(CounterProofRate)}，还有别的来源");
                else parts.Add("禁用后增长消失，但恢复它们之后没有重现，不能确认就是它们");
            }
            if (Resolution > threshold * 1.5)
                parts.Add($"每轮不到 {Kib(Resolution)} 的来源被波动盖住，这次测不出来{Longer(threshold)}");
            foreach (var u in Unresolved)
                parts.Add($"还有 {u.Tools.Count} 个工具没有查清（每轮共 {Kib(u.BytesPerRun)}，{u.Reason}）");
            if (FrameworkRate >= threshold)
                parts.Add($"另有每轮 {Kib(FrameworkRate)} 与工具无关");
            return string.Join("；", parts) + "。";
        }
    }

    /// <summary>
    /// Decides which tools to enable next and what the measured growth proves. Knows nothing about processes.
    ///
    /// Tools are put in dependency order, so "the first k tools" is always a set that can really run. The growth of such
    /// prefixes only rises where a leaking tool is added, and the search looks for those rises. Every tool is therefore
    /// judged by "with it" minus "the same set without it": an upstream tool that has to stay enabled appears on both
    /// sides and can neither hide a leak nor be blamed on its consumer.
    /// </summary>
    public sealed class BisectSearch
    {
        /// <summary>A growth counts only when it is this many standard errors away from nothing.</summary>
        public const double Sigmas = 3.0;
        /// <summary>Smallest step to trust when a trial could not say how exact it is.</summary>
        private const double BlindFloor = 2048.0;
        private const int VerificationTrials = 2;
        private const int MaxHints = 6;
        private const int MaxSplitAttempts = 3;

        private readonly List<string> _tools; // dependency order
        private readonly Dictionary<string, HashSet<string>> _closure; // tool -> itself + everything it needs
        private readonly int _acyclicCount; // tools after this index depend on each other in a circle
        private readonly double _threshold;
        private readonly int _maxTrials;
        private readonly Func<string, IReadOnlyList<string>, ICollection<string>, BisectTrial> _measure;
        private readonly Func<bool> _stop;
        private readonly Dictionary<string, BisectTrial> _known = new Dictionary<string, BisectTrial>(StringComparer.OrdinalIgnoreCase);
        private int _trials;

        private sealed class StopSearch : Exception { }
        private sealed class OutOfTrials : Exception { }

        /// <param name="measure">(label, tools under test, all tools to enable) => measured growth</param>
        public BisectSearch(
            IEnumerable<string> leafTools,
            Dictionary<string, HashSet<string>> upstreamLeaves,
            double thresholdBytesPerRun,
            int maxTrials,
            Func<string, IReadOnlyList<string>, ICollection<string>, BisectTrial> measure,
            Func<bool> stopRequested = null)
        {
            _threshold = thresholdBytesPerRun;
            _maxTrials = maxTrials;
            _measure = measure;
            _stop = stopRequested ?? (() => false);

            var all = leafTools.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var known = new HashSet<string>(all, StringComparer.OrdinalIgnoreCase);
            var needs = all.ToDictionary(
                t => t,
                t => new HashSet<string>(
                    (upstreamLeaves.TryGetValue(t, out var u) ? u : Enumerable.Empty<string>()).Where(x => known.Contains(x) && !x.Equals(t, StringComparison.OrdinalIgnoreCase)),
                    StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);

            _closure = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string t in all)
            {
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { t };
                var queue = new Queue<string>(set);
                while (queue.Count > 0)
                    foreach (string u in needs[queue.Dequeue()])
                        if (set.Add(u)) queue.Enqueue(u);
                _closure[t] = set;
            }

            _tools = new List<string>();
            var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rest = all;
            while (true)
            {
                var next = new List<string>();
                foreach (string t in rest)
                {
                    if (needs[t].All(placed.Contains)) { _tools.Add(t); placed.Add(t); }
                    else next.Add(t);
                }
                if (next.Count == rest.Count) break;
                rest = next;
            }
            _acyclicCount = _tools.Count;
            _tools.AddRange(rest);
        }

        public IReadOnlyList<string> AllTools => _tools;

        /// <summary>Registers an already finished run with every tool enabled.</summary>
        public void ReuseBaseline(BisectTrial trial)
        {
            _known[Key(_tools)] = trial;
            _trials++;
        }

        /// <param name="hints">Tools another method already suspects. They are checked first, and never believed unchecked.</param>
        public BisectSearchResult Run(IEnumerable<string> hints = null)
        {
            var r = new BisectSearchResult();
            try { Search(r, hints); }
            catch (StopSearch) { r.Outcome = BisectOutcome.Aborted; }
            r.Trials = _trials;
            // The baseline says how exact these trials are even if nothing was compared afterwards.
            if (r.Resolution <= 0 && _known.TryGetValue(Key(_tools), out var full)) r.Resolution = Sigmas * full.StandardError;
            return r;
        }

        private double _needed; // smallest growth of a tool worth reporting

        /// <summary>The growth from a to b that would be more than noise.</summary>
        private double Needed(BisectTrial a, BisectTrial b, BisectSearchResult r)
        {
            if (a.StandardError <= 0 || b.StandardError <= 0) return Math.Max(_needed, BlindFloor);
            double noise = Sigmas * Math.Sqrt(a.StandardError * a.StandardError + b.StandardError * b.StandardError);
            r.Resolution = Math.Max(r.Resolution, noise);
            return Math.Max(_needed, noise);
        }

        private void Search(BisectSearchResult r, IEnumerable<string> hints)
        {
            var full = Measure("全部启用", _tools, _tools);
            r.BaselineRate = full.BytesPerRun;
            if (!full.Valid) { r.Outcome = BisectOutcome.BaselineInvalid; return; }
            if (full.BytesPerRun < Math.Max(_threshold, full.StandardError > 0 ? Sigmas * full.StandardError : 2 * BlindFloor)) { r.Outcome = BisectOutcome.NotReproduced; return; }

            BisectTrial none;
            try { none = Measure("全部禁用", new string[0], new string[0]); }
            catch (OutOfTrials) { none = null; }
            r.Outcome = BisectOutcome.Searched;
            if (none == null || !none.Valid)
            {
                r.Unresolved.Add(new BisectUnresolved { Tools = _tools.ToList(), BytesPerRun = full.BytesPerRun, Reason = "没有测到全部禁用时的增长，缺少比较起点" });
                return;
            }
            r.FrameworkRate = none.BytesPerRun;
            if (none.BytesPerRun >= _threshold && none.BytesPerRun >= full.BytesPerRun * 0.7)
            {
                r.Outcome = BisectOutcome.FrameworkLeak;
                return;
            }

            // Several moderate leaks can each stay below the threshold that their sum exceeds.
            bool blind = full.StandardError <= 0 || none.StandardError <= 0;
            _needed = Math.Min(_threshold, Math.Max(blind ? BlindFloor : _threshold / 2, (full.BytesPerRun - none.BytesPerRun) * 0.28));

            if (CheckHints(r, hints)) return;

            r.Suspects.Clear();
            SearchPrefixes(r, none, full);
            if (r.Suspects.Count > 0) Verify(r, none);
        }

        private bool CheckHints(BisectSearchResult r, IEnumerable<string> hints)
        {
            var list = (hints ?? Enumerable.Empty<string>()).Where(_closure.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Count == 0 || list.Count > MaxHints) return false;
            try
            {
                foreach (string t in list)
                {
                    var with = _closure[t];
                    var without = with.Where(x => !x.Equals(t, StringComparison.OrdinalIgnoreCase)).ToList();
                    var a = Measure("只启用 " + ShortName(t) + " 和它的上游", new[] { t }, with);
                    var b = Measure("只启用 " + ShortName(t) + " 的上游", without, without);
                    if (!a.Valid || !b.Valid) continue;
                    double own = a.BytesPerRun - b.BytesPerRun;
                    if (own >= Needed(b, a, r)) r.Suspects.Add(new BisectSuspect { ToolPath = t, BytesPerRun = own });
                }
                if (r.Suspects.Count == 0) return false;
                Verify(r, _known[Key(new string[0])]);
                return r.Verified;
            }
            catch (OutOfTrials) { return false; }
        }

        private void SearchPrefixes(BisectSearchResult r, BisectTrial none, BisectTrial full)
        {
            var open = new List<(int Lo, int Hi, BisectTrial Lower, BisectTrial Upper)>
            {
                (0, _tools.Count, none, full)
            };

            while (open.Count > 0)
            {
                // Largest growth first: if the trials run out, the biggest leaks have been found.
                var seg = open.OrderByDescending(x => x.Upper.BytesPerRun - x.Lower.BytesPerRun).First();
                open.Remove(seg);
                double grown = seg.Upper.BytesPerRun - seg.Lower.BytesPerRun;
                if (grown < Needed(seg.Lower, seg.Upper, r)) continue;

                var tools = _tools.GetRange(seg.Lo, seg.Hi - seg.Lo);
                if (tools.Count == 1)
                {
                    r.Suspects.Add(new BisectSuspect { ToolPath = tools[0], BytesPerRun = grown });
                    continue;
                }

                BisectTrial at = null;
                int mid = 0;
                string reason = "启用其中一部分工具时运行报错，无法再分";
                foreach (int m in SplitPoints(seg.Lo, seg.Hi))
                {
                    if (_trials + VerificationTrials >= _maxTrials && !_known.ContainsKey(Key(_tools.Take(m))))
                    {
                        reason = "步数用完，还没有查";
                        break;
                    }
                    var prefix = _tools.Take(m).ToList();
                    var t = Measure($"启用前 {m} 个工具", prefix, prefix);
                    if (t.Valid) { at = t; mid = m; break; }
                }
                if (at == null)
                {
                    if (seg.Lo >= _acyclicCount) reason = "这些工具互相依赖，无法单独启用";
                    r.Unresolved.Add(new BisectUnresolved { Tools = tools, BytesPerRun = grown, Reason = reason });
                    continue;
                }

                double left = at.BytesPerRun - seg.Lower.BytesPerRun, right = seg.Upper.BytesPerRun - at.BytesPerRun;
                if (left < Needed(seg.Lower, at, r) && right < Needed(at, seg.Upper, r))
                {
                    r.Unresolved.Add(new BisectUnresolved { Tools = tools, BytesPerRun = grown, Reason = "增长分散在多个工具上，单个都低于判定阈值或测量误差" });
                    continue;
                }
                open.Add((seg.Lo, mid, seg.Lower, at));
                open.Add((mid, seg.Hi, at, seg.Upper));
            }
            r.Suspects.Sort((a, b) => b.BytesPerRun.CompareTo(a.BytesPerRun));
        }

        private IEnumerable<int> SplitPoints(int lo, int hi)
        {
            if (lo >= _acyclicCount) yield break;
            int limit = Math.Min(hi - 1, _acyclicCount); // never cut through a dependency circle
            int mid = Math.Min((lo + hi) / 2, limit);
            int tried = 0;
            for (int d = 0; d < hi - lo && tried < MaxSplitAttempts; d++)
            {
                if (mid + d <= limit) { tried++; yield return mid + d; }
                if (d > 0 && mid - d > lo && tried < MaxSplitAttempts) { tried++; yield return mid - d; }
            }
        }

        /// <summary>
        /// Two-sided check. Without the suspects (and the tools that cannot run without them) the growth must be gone;
        /// with only the suspects back it must return. The first half alone would also pass if an innocent tool that
        /// depends on nothing but gets disabled along with them were the real cause.
        /// </summary>
        private void Verify(BisectSearchResult r, BisectTrial none)
        {
            r.Verified = false;
            r.CounterProofMeasured = false;
            r.RestoredRate = null;
            var suspects = new HashSet<string>(r.Suspects.Select(s => s.ToolPath), StringComparer.OrdinalIgnoreCase);
            var without = _tools.Where(t => !_closure[t].Overlaps(suspects)).ToList();
            var restored = new HashSet<string>(without, StringComparer.OrdinalIgnoreCase);
            foreach (string s in suspects) restored.UnionWith(_closure[s]);

            try
            {
                var off = Measure("反证：禁用可疑工具", without, without);
                r.CounterProofRate = off.BytesPerRun;
                r.CounterProofMeasured = off.Valid;
                if (!off.Valid || off.BytesPerRun - r.FrameworkRate >= Math.Max(_threshold, Needed(none, off, r))) return;

                var on = Measure("复核：只恢复可疑工具", suspects.ToList(), restored);
                if (!on.Valid) return;
                r.RestoredRate = on.BytesPerRun;
                double expected = r.Suspects.Sum(s => s.BytesPerRun);
                double back = on.BytesPerRun - off.BytesPerRun;
                r.Verified = back >= Needed(off, on, r) && back >= expected * 0.5;
            }
            catch (OutOfTrials) { }
        }

        private BisectTrial Measure(string label, IReadOnlyList<string> targets, IEnumerable<string> enabled)
        {
            var set = new HashSet<string>(enabled, StringComparer.OrdinalIgnoreCase);
            string key = Key(set);
            if (_known.TryGetValue(key, out var known)) return known;
            if (_stop()) throw new StopSearch();
            if (_trials >= _maxTrials) throw new OutOfTrials();
            _trials++;
            var t = _measure(label, targets, set);
            if (t.Aborted) throw new StopSearch();
            _known[key] = t;
            return t;
        }

        private static string Key(IEnumerable<string> tools) =>
            string.Join("\n", tools.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));

        private static string ShortName(string path) => path.Substring(path.LastIndexOf('/') + 1);

        /// <summary>
        /// Translates links between any two nodes into "leaf tool needs leaf tools". A link from a ToolBlock means the tools
        /// inside it; a link into a ToolBlock concerns every tool inside it.
        /// </summary>
        public static Dictionary<string, HashSet<string>> UpstreamLeaves(IEnumerable<string> leafTools, IEnumerable<ToolDependencyEdge> edges)
        {
            var leaves = leafTools.ToList();
            var isLeaf = new HashSet<string>(leaves, StringComparer.OrdinalIgnoreCase);
            var incoming = (edges ?? Enumerable.Empty<ToolDependencyEdge>())
                .Where(e => !string.IsNullOrEmpty(e.FromTool) && !string.IsNullOrEmpty(e.ToTool))
                .ToLookup(e => e.ToTool, e => e.FromTool, StringComparer.OrdinalIgnoreCase);

            var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string leaf in leaves)
            {
                var needs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (string node = leaf; node.Length > 0; node = Parent(node))
                {
                    foreach (string from in incoming[node])
                    {
                        if (isLeaf.Contains(from)) needs.Add(from);
                        else if (!IsInside(leaf, from)) needs.UnionWith(leaves.Where(l => IsInside(l, from)));
                    }
                }
                needs.Remove(leaf);
                map[leaf] = needs;
            }
            return map;
        }

        private static string Parent(string path)
        {
            int i = path.LastIndexOf('/');
            return i < 0 ? "" : path.Substring(0, i);
        }

        private static bool IsInside(string path, string block) => path.StartsWith(block + "/", StringComparison.OrdinalIgnoreCase);
    }
}
