using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using VdeStress.Common;

namespace VdeStress.Attribution
{
    /// <summary>
    /// Reads the text that `xperf -a dumper` prints and keeps the native blocks that were allocated during the measured
    /// phase and were still alive when it ended.
    /// </summary>
    public sealed class XperfDumpParser
    {
        public sealed class Block
        {
            public string Kind;      // WindowsHeap | VirtualAlloc
            public ulong Address;
            public long Size;        // full size
            public long Counted;     // part of the size that counts as growth (a block grown by realloc counts its increase)
            public long TimeUs;
            public int ThreadId;
            public List<string> Stack;
        }

        private sealed class Module
        {
            public ulong Base, Size;
            public string Name;
        }

        /// <summary>Column positions of one event type, from the header the dumper prints first.</summary>
        private sealed class Layout
        {
            public int Thread = -1, Address = -1, OldAddress = -1, Size = -1, End = -1, Flags = -1;
        }

        private const int MaxStack = 24;
        private readonly string _pid;
        private readonly EtwContext _ctx;
        private readonly double _usPerTick;
        private readonly Dictionary<string, Layout> _layouts = new Dictionary<string, Layout>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ulong, Block> _heap = new Dictionary<ulong, Block>();
        private readonly SortedDictionary<ulong, Block> _virtual = new SortedDictionary<ulong, Block>();
        private readonly List<Module> _modules = new List<Module>();
        private Block _last;
        private bool _ended;
        private int _heapMark, _virtualMark;
        private double? _traceUsAtQpcZero; // trace time (us) that corresponds to QPC tick 0
        private bool _exact;

        public Dictionary<string, string> ModulePaths { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public long Lines, VirtualAllocs, HeapAllocs, StackLines;
        public long MarkerMismatchUs { get; private set; }

        public XperfDumpParser(int targetPid, EtwContext context)
        {
            _pid = targetPid.ToString(CultureInfo.InvariantCulture);
            _ctx = context ?? new EtwContext();
            _usPerTick = 1e6 / Math.Max(1, _ctx.QpcFrequency);
            if (_ctx.SessionStartQpcBefore > 0)
                _traceUsAtQpcZero = -(_ctx.SessionStartQpcBefore + _ctx.SessionStartQpcAfter) / 2.0 * _usPerTick;
        }

        /// <summary>Markers = exact; SessionStart = within the start-up time of xperf; Unknown = warm-up cannot be separated.</summary>
        public string TimeBase => _exact ? "Markers" : _traceUsAtQpcZero.HasValue ? "SessionStart" : "Unknown";

        public double StartErrorSeconds => (_ctx.SessionStartQpcAfter - _ctx.SessionStartQpcBefore) / 2.0 * _usPerTick / 1e6;

        public long? ToTraceUs(long qpc) => _traceUsAtQpcZero.HasValue ? (long)(_traceUsAtQpcZero.Value + qpc * _usPerTick) : (long?)null;

        public long WarmupUs
        {
            get
            {
                var mark = _ctx.Markers.FirstOrDefault(m => m.Name == EtwMarkers.Warmup);
                long qpc = mark?.QpcAfter ?? _ctx.WarmupQpc;
                return (qpc > 0 ? ToTraceUs(qpc) : null) ?? (long)(_ctx.WarmupSecondsFallback * 1e6);
            }
        }

        public long EndUs
        {
            get
            {
                var mark = _ctx.Markers.FirstOrDefault(m => m.Name == EtwMarkers.End);
                long qpc = mark?.QpcAfter ?? _ctx.EndQpc;
                long? us = qpc > 0 ? ToTraceUs(qpc) : null;
                // The Host stands still at this point, so a little slack does no harm and keeps the mark itself readable.
                return us.HasValue ? us.Value + 2000 + (_exact ? 0 : (long)(StartErrorSeconds * 1e6)) : long.MaxValue;
            }
        }

        /// <summary>Blocks allocated after warm-up and alive at the end of the measurement.</summary>
        public List<Block> Outstanding()
        {
            long from = WarmupUs;
            return _heap.Values.Concat(_virtual.Values).Where(b => b.TimeUs >= from && b.Counted > 0).ToList();
        }

        public void Feed(string line)
        {
            Lines++;
            if (_ended || line.Length < 10) return;
            int comma = line.IndexOf(',');
            if (comma <= 0) { _last = null; return; }
            string name = line.Substring(0, comma).Trim();

            switch (name)
            {
                case "Stack":
                    if (_last != null) AddFrame(line);
                    return;
                case "ImageLoad":
                case "ImageDCStart":
                case "I-Start":
                case "I-DCStart":
                    if (IsTarget(line)) AddModule(line);
                    return;
                case "HeapAlloc":
                case "HeapRealloc":
                case "HeapFree":
                case "VirtualAlloc":
                case "VirtualFree":
                    break;
                case "Heap/Alloc": name = "HeapAlloc"; break;
                case "Heap/Realloc": name = "HeapRealloc"; break;
                case "Heap/Free": name = "HeapFree"; break;
                case "VAlloc": name = "VirtualAlloc"; break;
                case "VFree": name = "VirtualFree"; break;
                default:
                    _last = null;
                    return;
            }

            _last = null;
            var cols = line.Split(',');
            for (int i = 0; i < cols.Length; i++) cols[i] = cols[i].Trim();
            if (cols.Length > 1 && cols[1].Equals("TimeStamp", StringComparison.OrdinalIgnoreCase)) { ReadHeader(name, cols); return; }
            if (cols.Length < 5 || !IsTarget(line)) return;
            if (!long.TryParse(cols[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ts)) return;
            if (ts > EndUs) { _ended = true; return; }

            if (name.StartsWith("Heap", StringComparison.Ordinal)) OnHeap(name, cols, ts);
            else OnVirtual(name, cols, ts);
        }

        // ---- events ----

        private void OnHeap(string name, string[] cols, long ts)
        {
            _layouts.TryGetValue(name, out var l);
            // Without a header: heap handle, address, [old address,] size, [old size]
            var n = Numbers(cols, 4);
            bool realloc = name == "HeapRealloc";
            ulong address = Number(cols, l?.Address ?? -1) ?? (n.Count > 1 ? n[1] : 0);
            if (address == 0) return;

            if (name == "HeapFree") { _heap.Remove(address); return; }

            HeapAllocs++;
            ulong? size = Number(cols, l?.Size ?? -1) ?? (n.Count > (realloc ? 3 : 2) ? n[realloc ? 3 : 2] : (ulong?)null);
            if (size == null || size > long.MaxValue) return;
            if (!realloc && IsMark(cols, ref _heapMark, EtwMarkers.HeapPrefix, EtwMarkers.HeapWarmup, EtwMarkers.HeapEnd, ts)) return;

            long counted = (long)size.Value;
            if (realloc)
            {
                ulong old = Number(cols, l?.OldAddress ?? -1) ?? (n.Count > 2 ? n[2] : 0);
                if (_heap.TryGetValue(old, out var before))
                {
                    _heap.Remove(old);
                    // A block that existed before the measured phase only grew by the difference.
                    if (before.TimeUs < WarmupUs) counted = Math.Max(0, counted - before.Size);
                }
            }
            if (size.Value == 0) return;
            _last = _heap[address] = new Block
            {
                Kind = "WindowsHeap", Address = address, Size = (long)size.Value, Counted = counted, TimeUs = ts,
                ThreadId = (int)(Number(cols, l?.Thread ?? 3) ?? 0), Stack = null
            };
        }

        private void OnVirtual(string name, string[] cols, long ts)
        {
            _layouts.TryGetValue(name, out var l);
            var n = Numbers(cols, 3).Where(x => x >= 4096).ToList();
            ulong address = Number(cols, l?.Address ?? -1) ?? (n.Count > 0 ? n[0] : 0);
            if (address == 0) return;

            ulong size = 0;
            ulong? end = Number(cols, l?.End ?? -1);
            if (end > address) size = end.Value - address;
            else if (Number(cols, l?.Size ?? -1) is ulong s) size = s;
            else if (l == null)
            {
                // The number after the base address is either the end of the range or its size.
                int at = n.IndexOf(address);
                ulong v = at >= 0 && at + 1 < n.Count ? n[at + 1] : 0;
                size = v > address ? v - address : v;
            }

            if (name == "VirtualFree") { FreeRange(address, size); return; }
            VirtualAllocs++;
            if (size == 0 || size > 1UL << 46) return;

            string flags = string.Join(" ", cols.Skip(l != null && l.Flags > 0 ? l.Flags : 4)).ToUpperInvariant();
            if (flags.Contains("RESERVE") && !flags.Contains("COMMIT")) return; // address space only, costs no memory
            if (IsMark(size, ref _virtualMark, EtwMarkers.VirtualPrefix, EtwMarkers.VirtualWarmup, EtwMarkers.VirtualEnd, ts)) return;

            _last = _virtual[address] = new Block
            {
                Kind = "VirtualAlloc", Address = address, Size = (long)size, Counted = (long)size, TimeUs = ts,
                ThreadId = l != null && l.Thread > 0 ? (int)(Number(cols, l.Thread) ?? 0) : 0
            };
        }

        private void FreeRange(ulong address, ulong size)
        {
            if (_virtual.TryGetValue(address, out var whole) && (size == 0 || size >= (ulong)whole.Size))
            {
                _virtual.Remove(address);
                if (size <= (ulong)whole.Size) return;
            }
            if (size == 0) return;
            ulong end = address + size;
            foreach (var b in _virtual.Values.Where(b => b.Address < end && b.Address + (ulong)b.Size > address).ToList())
            {
                // Part of a larger block was given back.
                ulong overlap = Math.Min(end, b.Address + (ulong)b.Size) - Math.Max(address, b.Address);
                b.Counted -= (long)overlap;
                if (b.Counted <= 0) _virtual.Remove(b.Address);
            }
        }

        private void AddFrame(string line)
        {
            var parts = line.Split(',');
            if (parts.Length < 4 || parts[1].Trim().Equals("TimeStamp", StringComparison.OrdinalIgnoreCase)) return;
            if (_last.Stack == null) _last.Stack = new List<string>();
            // VirtualAlloc events may not carry the thread; their stack does.
            if (_last.ThreadId == 0 && int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tid)) _last.ThreadId = tid;
            string frame = parts[parts.Length - 1].Trim();
            if (frame.Length == 0 || _last.Stack.Count >= MaxStack) return;
            if (frame.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && !frame.Contains("!") && !frame.Contains("+") && TryNumber(frame, out ulong pc))
                frame = Resolve(pc);
            _last.Stack.Add(frame);
            StackLines++;
        }

        private void AddModule(string line)
        {
            var parts = line.Split(',');
            if (parts.Length < 6) return;
            string path = parts[parts.Length - 1].Trim().Trim('"');
            if (path.Length == 0) return;
            string file = path.Substring(path.LastIndexOfAny(new[] { '\\', '/' }) + 1);
            ModulePaths[file] = path;

            var hex = parts.Select(p => p.Trim()).Where(p => p.StartsWith("0x", StringComparison.OrdinalIgnoreCase)).ToList();
            if (hex.Count < 2 || !TryNumber(hex[0], out ulong start) || !TryNumber(hex[1], out ulong second)) return;
            ulong size = second > start ? second - start : second; // end address or size, depending on the xperf version
            if (start > 0x10000 && size > 0 && size < 0x80000000UL) _modules.Add(new Module { Base = start, Size = size, Name = file });
        }

        private string Resolve(ulong pc)
        {
            for (int i = _modules.Count - 1; i >= 0; i--)
                if (pc >= _modules[i].Base && pc - _modules[i].Base < _modules[i].Size)
                    return $"{_modules[i].Name}+0x{pc - _modules[i].Base:X}";
            return $"0x{pc:X}";
        }

        // ---- time ----

        /// <summary>
        /// Recognises the Host's marks. For heap events every number in the line is compared, not only the size column:
        /// if a mark turns up in a different column than assumed, that column is the size column.
        /// </summary>
        private bool IsMark(string[] cols, ref int progress, long[] prefix, long warm, long end, long ts)
        {
            for (int c = 4; c < cols.Length; c++)
            {
                if (!TryNumber(cols[c], out ulong v)) continue;
                if (!IsMark(v, ref progress, prefix, warm, end, ts)) continue;
                if (!_layouts.TryGetValue("HeapAlloc", out var l)) _layouts["HeapAlloc"] = l = new Layout { Thread = 3 };
                l.Size = c;
                return true;
            }
            return false;
        }

        private bool IsMark(ulong size, ref int progress, long[] prefix, long warm, long end, long ts)
        {
            long v = size > long.MaxValue ? 0 : (long)size;
            if (progress < prefix.Length)
            {
                if (v == prefix[progress]) progress++;
                else if (v == prefix[0]) progress = 1;
                return false;
            }
            if (v == prefix[0]) progress = 1;
            if (v != warm && v != end) return false;
            progress = 0;
            Anchor(v == warm ? EtwMarkers.Warmup : EtwMarkers.End, ts);
            return true;
        }

        private void Anchor(string name, long ts)
        {
            var mark = _ctx.Markers.FirstOrDefault(m => m.Name == name);
            if (mark == null) return;
            double origin = ts - (mark.QpcBefore + mark.QpcAfter) / 2.0 * _usPerTick;
            if (_exact) MarkerMismatchUs = Math.Max(MarkerMismatchUs, (long)Math.Abs(origin - _traceUsAtQpcZero.Value));
            else { _traceUsAtQpcZero = origin; _exact = true; }
            if (name == EtwMarkers.End) _ended = true;
        }

        // ---- columns ----

        private void ReadHeader(string name, string[] cols)
        {
            var l = new Layout();
            for (int i = 2; i < cols.Length; i++)
            {
                string c = cols[i].Replace(" ", "").Replace("_", "").ToLowerInvariant();
                bool old = c.StartsWith("old", StringComparison.Ordinal);
                if (c.StartsWith("thread", StringComparison.Ordinal) || c == "tid") l.Thread = i;
                else if (c.StartsWith("end", StringComparison.Ordinal)) l.End = i;
                else if (c.Contains("flag")) l.Flags = i;
                else if (c.Contains("size") || c.Contains("bytes")) { if (!old && l.Size < 0) l.Size = i; }
                else if (c.Contains("handle") || c == "heap") { }
                else if (c.Contains("addr") || c.StartsWith("base", StringComparison.Ordinal))
                {
                    if (old) l.OldAddress = i;
                    else if (l.Address < 0) l.Address = i;
                }
            }
            if (l.Address > 0) _layouts[name] = l; // otherwise the names are not understood and positions are used
        }

        /// <summary>Matches both "host.exe (1234)" and the padded "host.exe ( 1234)".</summary>
        private bool IsTarget(string line)
        {
            for (int i = line.IndexOf(_pid, StringComparison.Ordinal); i > 0; i = line.IndexOf(_pid, i + 1, StringComparison.Ordinal))
            {
                int after = i + _pid.Length;
                if (after >= line.Length || line[after] != ')') continue;
                int k = i - 1;
                while (k >= 0 && line[k] == ' ') k--;
                if (k >= 0 && line[k] == '(') return true;
            }
            return false;
        }

        private static ulong? Number(string[] cols, int i) =>
            i > 0 && i < cols.Length && TryNumber(cols[i], out ulong v) ? v : (ulong?)null;

        private static List<ulong> Numbers(string[] cols, int from)
        {
            var list = new List<ulong>();
            for (int i = from; i < cols.Length; i++) if (TryNumber(cols[i], out ulong v)) list.Add(v);
            return list;
        }

        private static bool TryNumber(string s, out ulong v) =>
            s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? ulong.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v)
                : ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out v);

        // ---- runs ----

        private List<long> _runStartsUs;

        /// <summary>
        /// In which runs were these surviving blocks allocated? A leak leaves something behind run after run. A cache that
        /// replaces its content has survivors from the last runs only, and one that fills up has them from a few runs.
        /// </summary>
        public RunRecurrence Recurrence(IEnumerable<Block> survivors)
        {
            var r = new RunRecurrence();
            if (!_exact || _ctx.RunStartQpc == null) return r;
            if (_runStartsUs == null)
                _runStartsUs = _ctx.RunStartQpc.Select(q => ToTraceUs(q).Value).Where(t => t >= WarmupUs && t <= EndUs).ToList();
            r.MeasuredRuns = _runStartsUs.Count;
            if (r.MeasuredRuns < RunRecurrence.MinRuns) return r;

            var hit = new HashSet<int>();
            foreach (var b in survivors)
            {
                int i = _runStartsUs.BinarySearch(b.TimeUs);
                if (i < 0) i = ~i - 1;
                if (i >= 0) hit.Add(i);
            }
            r.RunsWithResidue = hit.Count;
            r.TenthsWithResidue = hit.Select(i => (int)(10L * i / r.MeasuredRuns)).Distinct().Count();
            r.OnlyLastRuns = hit.Count > 0 && hit.Min() >= r.MeasuredRuns * 0.9;
            return r;
        }

        // ---- tools ----

        /// <summary>
        /// Assigns each outstanding block to the tool that was running on the allocating thread. A ToolBlock's interval
        /// contains those of its children, so the interval that started last is the tool that really allocated.
        /// </summary>
        public ToolTimelineAttributionReport MatchTools(List<ToolExecutionInterval> intervals, List<Block> blocks, Func<Block, string> moduleOf)
        {
            var report = new ToolTimelineAttributionReport
            {
                Method = "ETW_QPC_Timeline_Correlation",
                ToolCallbacksObserved = intervals != null && intervals.Count > 0
            };
            if (!report.ToolCallbacksObserved || blocks.Count == 0 || !_traceUsAtQpcZero.HasValue) return report;
            if (!_exact) report.Note = "跟踪文件里没有找到对时标记，按会话启动时刻估算，工具归属可能有偏差。";

            var tools = new Dictionary<string, ToolAttributionEntry>(StringComparer.Ordinal);
            var byThread = new Dictionary<int, List<(long Start, long End, string Tool)>>();
            foreach (var iv in intervals)
            {
                if (!tools.TryGetValue(iv.ToolPath, out var e)) tools[iv.ToolPath] = e = new ToolAttributionEntry { ToolPath = iv.ToolPath };
                e.Invocations++;
                e.MeanElapsedMs += iv.ElapsedMs;
                if (!byThread.TryGetValue(iv.ThreadId, out var list)) byThread[iv.ThreadId] = list = new List<(long, long, string)>();
                list.Add((ToTraceUs(iv.QpcStart).Value, ToTraceUs(iv.QpcEnd).Value, iv.ToolPath));
            }
            foreach (var e in tools.Values) e.MeanElapsedMs /= e.Invocations;
            var longest = new Dictionary<int, long>();
            foreach (var kv in byThread)
            {
                kv.Value.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.End.CompareTo(a.End));
                longest[kv.Key] = kv.Value.Max(x => x.End - x.Start);
            }

            foreach (var b in blocks)
            {
                ToolAttributionEntry te = null;
                if (byThread.TryGetValue(b.ThreadId, out var list))
                {
                    int lo = 0, hi = list.Count;
                    while (lo < hi) { int m = (lo + hi) / 2; if (list[m].Start <= b.TimeUs) lo = m + 1; else hi = m; }
                    for (int i = lo - 1; i >= 0 && list[i].Start >= b.TimeUs - longest[b.ThreadId]; i--)
                        if (list[i].End >= b.TimeUs) { te = tools[list[i].Tool]; break; }
                }
                if (te == null) { report.CrossThreadOrFrameworkBytes += b.Counted; continue; }

                if (b.Kind == "VirtualAlloc") te.AttributedVirtualAllocBytes += b.Counted;
                else te.AttributedHeapBytes += b.Counted;
                report.TotalAttributedBytes += b.Counted;
                string mod = moduleOf(b);
                if (!string.IsNullOrEmpty(mod) && !te.RelatedModules.Contains(mod)) te.RelatedModules.Add(mod);
            }

            foreach (var te in tools.Values)
            {
                te.BytesPerRun = (double)te.TotalAttributedBytes / te.Invocations;
                if (te.AttributedVirtualAllocBytes > te.AttributedHeapBytes) te.PrimaryCause = "原生 VirtualAlloc 大块内存增长";
                else if (te.AttributedHeapBytes > 0) te.PrimaryCause = "原生 Windows Heap 增长";
            }
            report.Tools = tools.Values.OrderByDescending(x => x.TotalAttributedBytes).ToList();
            return report;
        }
    }
}
