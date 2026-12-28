using System;
using System.Collections.Generic;
using System.Linq;
using VdeStress.Common;

namespace VdeStress.Host
{
    public struct ToolProbe
    {
        public long Qpc;
        public long PrivateBytes;
        public long ManagedBytes;
        public int Handles;
    }

    /// <summary>
    /// Books the memory change around each tool call. Two rules keep it fair:
    /// a ToolBlock is charged only for what its children did not cause, and the sums are cut down to what was really
    /// still in use after the final garbage collection. A tool that allocates a lot of short-lived objects shows a rise
    /// every time it runs while the collection that frees them happens during some other tool; without the second rule
    /// the busiest allocator would always look like the leak.
    /// </summary>
    public sealed class ToolTimelineLedger
    {
        private struct Interval
        {
            public int Seq, Tool, ThreadId;
            public long Start, End;
        }

        private sealed class Frame
        {
            public object Owner;
            public int Tool;
            public ToolProbe Start;
            public long ChildPrivate, ChildManaged;
            public int ChildHandles;
        }

        private readonly double _msPerTick;
        private readonly Interval[] _intervals; // allocated up front: a growing list would itself look like a managed leak
        private readonly Dictionary<string, int> _index = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<ToolAttributionEntry> _tools = new List<ToolAttributionEntry>();
        private readonly Dictionary<int, List<Frame>> _open = new Dictionary<int, List<Frame>>();
        private int _count;
        private int _seq;

        public bool IntervalsTruncated { get; private set; }
        public bool HasCalls => _tools.Any(t => t.Invocations > 0);

        public ToolTimelineLedger(long qpcFrequency, int capacity = 200000)
        {
            _msPerTick = 1000.0 / Math.Max(1, qpcFrequency);
            _intervals = new Interval[capacity];
        }

        /// <summary>A tool that threw may never report its end, so open calls do not survive an iteration.</summary>
        public void BeginRun(int seq)
        {
            _seq = seq;
            foreach (var stack in _open.Values) stack.Clear();
        }

        public void Begin(object owner, string path, string type, int threadId, ToolProbe now)
        {
            if (!_index.TryGetValue(path, out int tool))
            {
                _index[path] = tool = _tools.Count;
                _tools.Add(new ToolAttributionEntry { ToolPath = path, ToolType = type });
            }
            if (!_open.TryGetValue(threadId, out var stack)) _open[threadId] = stack = new List<Frame>();
            stack.Add(new Frame { Owner = owner, Tool = tool, Start = now });
        }

        public void End(object owner, ToolProbe now)
        {
            foreach (var kv in _open)
            {
                var stack = kv.Value;
                int at = stack.FindLastIndex(f => ReferenceEquals(f.Owner, owner) || Equals(f.Owner, owner));
                if (at < 0) continue;

                var f0 = stack[at];
                stack.RemoveRange(at, stack.Count - at);
                long priv = now.PrivateBytes - f0.Start.PrivateBytes;
                long managed = now.ManagedBytes - f0.Start.ManagedBytes;
                int handles = now.Handles - f0.Start.Handles;
                if (at > 0)
                {
                    stack[at - 1].ChildPrivate += priv;
                    stack[at - 1].ChildManaged += managed;
                    stack[at - 1].ChildHandles += handles;
                }

                long ownPrivate = priv - f0.ChildPrivate, ownManaged = managed - f0.ChildManaged;
                var t = _tools[f0.Tool];
                t.Invocations++;
                t.MeanElapsedMs += (now.Qpc - f0.Start.Qpc) * _msPerTick; // a sum until BuildReport
                t.AttributedManagedBytes += ownManaged;
                // Managed objects usually land in memory the runtime already holds. Only the part of a rise in private
                // bytes that managed allocation cannot explain is native.
                t.AttributedHeapBytes += ownPrivate - Math.Min(Math.Max(0, ownManaged), Math.Max(0, ownPrivate));
                t.AttributedHandleDelta += handles - f0.ChildHandles;

                if (_count < _intervals.Length)
                    _intervals[_count++] = new Interval { Seq = _seq, Tool = f0.Tool, ThreadId = kv.Key, Start = f0.Start.Qpc, End = now.Qpc };
                else
                    IntervalsTruncated = true;
                return;
            }
        }

        /// <summary>Forgets the warm-up.</summary>
        public void Reset()
        {
            _count = 0;
            IntervalsTruncated = false;
            for (int i = 0; i < _tools.Count; i++)
                _tools[i] = new ToolAttributionEntry { ToolPath = _tools[i].ToolPath, ToolType = _tools[i].ToolType };
        }

        public List<ToolExecutionInterval> Intervals()
        {
            var list = new List<ToolExecutionInterval>(_count);
            for (int i = 0; i < _count; i++)
            {
                var x = _intervals[i];
                list.Add(new ToolExecutionInterval
                {
                    Seq = x.Seq, ToolPath = _tools[x.Tool].ToolPath, ThreadId = x.ThreadId,
                    QpcStart = x.Start, QpcEnd = x.End, ElapsedMs = (x.End - x.Start) * _msPerTick
                });
            }
            return list;
        }

        /// <param name="managedGrowth">Growth of live managed objects between two forced collections.</param>
        /// <param name="privateGrowth">Growth of private bytes between the same two moments.</param>
        public ToolTimelineAttributionReport BuildReport(long managedGrowth, long privateGrowth)
        {
            var r = new ToolTimelineAttributionReport { Method = "STA_PerTool_QPC_MemoryDelta", ToolCallbacksObserved = HasCalls };
            var used = _tools.Where(t => t.Invocations > 0).ToList();
            long managed = Math.Max(0, managedGrowth);
            double managedShare = Share(used.Sum(t => Math.Max(0, t.AttributedManagedBytes)), managed);
            double nativeShare = Share(used.Sum(t => Math.Max(0, t.AttributedHeapBytes)), Math.Max(0, privateGrowth - managed));

            foreach (var t in used)
            {
                var e = new ToolAttributionEntry
                {
                    ToolPath = t.ToolPath,
                    ToolType = t.ToolType,
                    Invocations = t.Invocations,
                    MeanElapsedMs = t.MeanElapsedMs / t.Invocations,
                    AttributedManagedBytes = (long)(Math.Max(0, t.AttributedManagedBytes) * managedShare),
                    AttributedHeapBytes = (long)(Math.Max(0, t.AttributedHeapBytes) * nativeShare),
                    AttributedHandleDelta = Math.Max(0, t.AttributedHandleDelta)
                };
                e.BytesPerRun = (double)e.TotalAttributedBytes / e.Invocations;
                if (e.AttributedManagedBytes >= e.AttributedHeapBytes && e.AttributedManagedBytes > 0) e.PrimaryCause = "托管堆分配增长";
                else if (e.AttributedHeapBytes > 0) e.PrimaryCause = "原生私有内存增长";
                else if (e.AttributedHandleDelta > 0) e.PrimaryCause = "句柄增长";
                r.TotalAttributedBytes += e.TotalAttributedBytes;
                r.Tools.Add(e);
            }
            r.Tools = r.Tools.OrderByDescending(x => x.TotalAttributedBytes).ThenByDescending(x => x.AttributedHandleDelta).ToList();
            r.CrossThreadOrFrameworkBytes = Math.Max(0, privateGrowth - r.TotalAttributedBytes);
            r.Note = "按每个工具运行前后的内存差估算，总量不超过最后一次回收后仍占用的增长。只用来排查先后，确认要靠工具定位。";
            return r;
        }

        private static double Share(long claimed, long real) => claimed <= real || claimed == 0 ? 1.0 : (double)real / claimed;
    }
}
