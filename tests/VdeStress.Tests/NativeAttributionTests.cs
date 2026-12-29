using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using VdeStress.Attribution;
using VdeStress.Common;
using VdeStress.Host;
using Xunit;

namespace VdeStress.Tests
{
    public class NativeAttributionTests
    {
        private const int Pid = 4242, Tid = 77;
        private const long Freq = 10_000_000;

        /// <summary>
        /// Writes dumper text for a run whose clock is ahead of the trace clock by <see cref="Offset"/> seconds: the trace
        /// starts only after preflight, hashing and copying.
        /// </summary>
        private sealed class Trace
        {
            public const double Offset = 60;
            public readonly List<string> Lines = new List<string>();
            public readonly EtwContext Context = new EtwContext { QpcFrequency = Freq };
            private ulong _next = 0x20000000;

            public static long Qpc(double t) => (long)(t * Freq);
            private static long Us(double t) => (long)Math.Round((t - Offset) * 1e6);
            private static string Hex(ulong v) => "0x" + v.ToString("x");

            private void Event(string name, double t, string rest, int pid = Pid) =>
                Lines.Add(string.Format(CultureInfo.InvariantCulture, "{0,24}, {1,10}, VdeStress.Host.exe ({2,5}), {3}", name, Us(t), pid, rest));

            public void Header()
            {
                Lines.Add("BeginHeader");
                Lines.Add("               HeapAlloc,  TimeStamp,     Process Name ( PID),   ThreadID,  HeapHandle, AllocAddress, AllocSize, SourceID");
                Lines.Add("             HeapRealloc,  TimeStamp,     Process Name ( PID),   ThreadID,  HeapHandle, NewAllocAddress, OldAllocAddress, NewAllocSize, OldAllocSize, SourceID");
                Lines.Add("                HeapFree,  TimeStamp,     Process Name ( PID),   ThreadID,  HeapHandle, FreeAddress, SourceID");
                Lines.Add("            VirtualAlloc,  TimeStamp,     Process Name ( PID),   BaseAddr,    EndAddr, Flags");
                Lines.Add("             VirtualFree,  TimeStamp,     Process Name ( PID),   BaseAddr,    EndAddr, Flags");
                Lines.Add("                   Stack,  TimeStamp,   ThreadID, No.,            Address,            Image!Function");
                Lines.Add("EndHeader");
            }

            public ulong Alloc(double t, long size, int tid = Tid)
            {
                ulong a = _next += 0x100000;
                Event("HeapAlloc", t, $"{tid}, 0x1000, {Hex(a)}, {size}, 2");
                return a;
            }
            public ulong Realloc(double t, ulong old, long size, long oldSize)
            {
                ulong a = _next += 0x100000;
                Event("HeapRealloc", t, $"{Tid}, 0x1000, {Hex(a)}, {Hex(old)}, {size}, {oldSize}, 2");
                return a;
            }
            public void Free(double t, ulong a) => Event("HeapFree", t, $"{Tid}, 0x1000, {Hex(a)}, 2");
            public void Virtual(double t, ulong a, ulong size, string flags = "COMMIT RESERVE") => Event("VirtualAlloc", t, $"{Hex(a)}, {Hex(a + size)}, {flags}");
            public void VirtualFree(double t, ulong a, ulong size, string flags = "RELEASE") => Event("VirtualFree", t, $"{Hex(a)}, {Hex(a + size)}, {flags}");
            public void Stack(double t, params string[] frames)
            {
                for (int i = 0; i < frames.Length; i++) Lines.Add($"                   Stack, {Us(t),10}, {Tid}, {i + 1}, 0x7ff{i:x8}, {frames[i]}");
            }

            public void Mark(string name, double t, bool inTrace = true)
            {
                Context.Markers.Add(new EtwMarker { Name = name, QpcBefore = Qpc(t) - 500, QpcAfter = Qpc(t) + 500 });
                if (!inTrace) return;
                foreach (long s in new[] { 52361L, 52379L, name == EtwMarkers.Warmup ? 52387L : 52391L }) Free(t, Alloc(t, s));
            }

            public XperfDumpParser Parse()
            {
                var p = new XperfDumpParser(Pid, Context);
                foreach (string l in Lines) p.Feed(l);
                return p;
            }
        }

        private static ToolExecutionInterval Call(string tool, double from, double to) => new ToolExecutionInterval
        {
            ToolPath = tool, ThreadId = Tid, QpcStart = Trace.Qpc(from), QpcEnd = Trace.Qpc(to), ElapsedMs = (to - from) * 1000
        };

        /// <summary>Each second: tool A runs for the first half, tool B for the second. Only B leaks, 1000 bytes per run.</summary>
        private static (Trace, List<ToolExecutionInterval>, long Expected) LeakInSecondTool(bool header = true)
        {
            var t = new Trace();
            if (header) t.Header();
            var calls = new List<ToolExecutionInterval>();
            long expected = 0;
            for (int k = 62; k < 240; k++)
            {
                if (k == 120) t.Mark(EtwMarkers.Warmup, k - 0.001);
                calls.Add(Call("R/A", k, k + 0.499));
                calls.Add(Call("R/B", k + 0.5, k + 0.998));
                t.Free(k + 0.21, t.Alloc(k + 0.2, 500));
                t.Alloc(k + 0.7, 1000);
                if (k >= 120) expected += 1000;
            }
            t.Mark(EtwMarkers.End, 241);
            return (t, calls, expected);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)] // a dumper version without column names: positions are used
        public void Growth_is_counted_in_full_and_given_to_the_tool_that_caused_it(bool header)
        {
            var (t, calls, expected) = LeakInSecondTool(header);
            var p = t.Parse();
            var left = p.Outstanding();
            Assert.Equal("Markers", p.TimeBase);
            Assert.Equal(expected, left.Sum(b => b.Counted));

            var r = p.MatchTools(calls, left, _ => "x.dll");
            Assert.Equal(expected, r.Tools.Single(x => x.ToolPath == "R/B").TotalAttributedBytes);
            Assert.Equal(0, r.Tools.Single(x => x.ToolPath == "R/A").TotalAttributedBytes);
            Assert.Equal(0, r.CrossThreadOrFrameworkBytes);
        }

        [Fact]
        public void Memory_released_while_the_project_is_torn_down_still_counts_as_growth()
        {
            var t = new Trace();
            t.Header();
            t.Mark(EtwMarkers.Warmup, 100);
            var blocks = Enumerable.Range(0, 50).Select(i => t.Alloc(101 + i, 4000)).ToList();
            t.Mark(EtwMarkers.End, 200);
            foreach (ulong b in blocks) t.Free(210, b); // Dispose()
            t.Alloc(211, 999999);
            Assert.Equal(200000, t.Parse().Outstanding().Sum(b => b.Counted));
        }

        [Fact]
        public void The_controllers_observation_limits_the_trace_when_marks_are_missing()
        {
            var t = new Trace();
            t.Header();
            t.Context.SessionStartQpcBefore = Trace.Qpc(Trace.Offset - 0.2);
            t.Context.SessionStartQpcAfter = Trace.Qpc(Trace.Offset + 0.2);
            t.Context.WarmupQpc = Trace.Qpc(100);
            t.Context.EndQpc = Trace.Qpc(200);
            t.Alloc(90, 7000);
            ulong kept = t.Alloc(150, 4000);
            t.Free(210, kept);
            var p = t.Parse();
            Assert.Equal("SessionStart", p.TimeBase);
            Assert.Equal(4000, p.Outstanding().Sum(b => b.Counted));
        }

        [Fact]
        public void A_trace_that_disagrees_with_the_run_clock_is_detected()
        {
            var t = new Trace();
            t.Header();
            t.Mark(EtwMarkers.Warmup, 100);
            t.Mark(EtwMarkers.End, 200);
            t.Context.Markers[1].QpcBefore -= 5 * Freq;
            t.Context.Markers[1].QpcAfter += 5 * Freq; // still brackets the mark
            Assert.True(t.Parse().MarkerMismatchUs < 50000);
            t.Context.Markers[1].QpcAfter += 5 * Freq;
            Assert.True(t.Parse().MarkerMismatchUs > 50000);
        }

        [Fact]
        public void Reallocated_blocks_are_counted_once_and_only_for_their_increase()
        {
            var t = new Trace();
            t.Header();
            ulong old = t.Alloc(90, 10000); // belongs to the warm-up
            t.Mark(EtwMarkers.Warmup, 100);
            t.Realloc(110, old, 15000, 10000);
            ulong a = t.Alloc(120, 1000);
            ulong b = t.Realloc(121, a, 2000, 1000);
            t.Realloc(122, b, 3000, 2000);
            Assert.Equal(new long[] { 3000, 5000 }, t.Parse().Outstanding().Select(x => x.Counted).OrderBy(x => x));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Virtual_memory_is_sized_by_its_range_and_only_when_committed(bool header)
        {
            var t = new Trace();
            if (header) t.Header();
            t.Mark(EtwMarkers.Warmup, 100);
            t.Virtual(110, 0x7ff600000000, 1 << 20);
            t.Stack(110, "KernelBase.dll!VirtualAlloc", "leaky.dll!Grow");
            t.Virtual(111, 0x7ff700000000, 64 << 20, "RESERVE");
            t.Virtual(112, 0x7ff800000000, 2 << 20);
            t.VirtualFree(113, 0x7ff800000000, 2 << 20);
            t.Virtual(114, 0x7ff900000000, 4 << 20);
            t.VirtualFree(115, 0x7ff900000000, 1 << 20, "DECOMMIT");
            var p = t.Parse();
            Assert.Equal(new long[] { 1 << 20, 3 << 20 }, p.Outstanding().Select(b => b.Counted).OrderBy(x => x));

            var r = p.MatchTools(new List<ToolExecutionInterval> { Call("R/A", 109.9, 110.1) }, p.Outstanding(), b => "leaky.dll");
            Assert.Equal(1 << 20, r.Tools[0].AttributedVirtualAllocBytes); // the thread comes from the stack
        }

        [Fact]
        public void A_nested_tool_is_charged_instead_of_the_block_around_it()
        {
            var t = new Trace();
            t.Header();
            t.Mark(EtwMarkers.Warmup, 100);
            t.Alloc(110.5, 3000);  // inside the child
            t.Alloc(110.9, 200);   // in the block itself
            t.Alloc(110.95, 50, tid: 99);
            var p = t.Parse();
            var calls = new List<ToolExecutionInterval> { Call("R/Block", 110, 111), Call("R/Block/Tool", 110.4, 110.6) };
            var r = p.MatchTools(calls, p.Outstanding(), _ => "");
            Assert.Equal(3000, r.Tools.Single(x => x.ToolPath == "R/Block/Tool").TotalAttributedBytes);
            Assert.Equal(200, r.Tools.Single(x => x.ToolPath == "R/Block").TotalAttributedBytes);
            Assert.Equal(50, r.CrossThreadOrFrameworkBytes);
        }

        [Fact]
        public void Events_of_other_processes_are_ignored()
        {
            var t = new Trace();
            t.Header();
            t.Mark(EtwMarkers.Warmup, 100);
            t.Lines.Add("HeapAlloc, 50000000, other.exe (14242), 77, 0x1000, 0x9990000, 4242, 2");
            Assert.Empty(t.Parse().Outstanding());
        }

        [Fact]
        public void The_whole_trace_pipeline_reports_the_real_leak()
        {
            if (!OperatingSystem.IsLinux()) return; // uses a shell script in place of xperf
            var (t, calls, expected) = LeakInSecondTool();
            string dir = Directory.CreateTempSubdirectory("vdes_etw").FullName;
            try
            {
                File.WriteAllBytes(Path.Combine(dir, "etw_merged.etl"), new byte[8192]);
                File.WriteAllLines(Path.Combine(dir, "dump.txt"), t.Lines);
                string xperf = Path.Combine(dir, "xperf");
                File.WriteAllText(xperf, $"#!/bin/sh\ncase \"$*\" in *dumper*) cat '{dir}/dump.txt';; esac\n");
                File.SetUnixFileMode(xperf, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var r = NativeEtwSession.AnalyzeEtlFilesInDirectory(xperf, dir, Pid, t.Context, expected, "", calls, out var tools);
                Assert.Equal("OK", r.Status);
                Assert.Equal(expected, r.AttributedNativeBytes);
                Assert.Equal(100.0, r.AttributionCoveragePct.Value, 3);
                Assert.Equal("R/B", tools.Tools[0].ToolPath);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void A_small_leak_in_every_run_ranks_above_caches_that_hold_more()
        {
            if (!OperatingSystem.IsLinux()) return; // uses a shell script in place of xperf
            var t = new Trace();
            t.Header();
            var ring = new Queue<ulong>();
            for (int k = 0; k < 200; k++)
            {
                double at = 70 + k * 0.5;
                if (k == 40) t.Mark(EtwMarkers.Warmup, at - 0.01);
                t.Context.RunStartQpc.Add(Trace.Qpc(at));
                void Block(double dt, long size, string frame) { ring.Enqueue(t.Alloc(at + dt, size)); t.Stack(at + dt, "ntdll.dll!RtlAllocateHeap", frame); }

                Block(0.05, 2560, "leak.dll!Small"); ring.Clear();                        // 2.5 KiB, every run
                if (k % 4 == 0) { Block(0.10, 1000, "leak4.dll!Fourth"); ring.Clear(); }  // every fourth run
                if (k >= 60 && k < 72) { Block(0.15, 900_000, "pool.dll!Fill"); ring.Clear(); }
                if (k < 195) { t.Free(at + 0.21, t.Alloc(at + 0.2, 500_000)); }
                else { Block(0.2, 500_000, "ring.dll!Latest"); ring.Clear(); }            // the newest five results are kept
            }
            t.Mark(EtwMarkers.End, 171);

            string dir = Directory.CreateTempSubdirectory("vdes_etw").FullName;
            try
            {
                File.WriteAllBytes(Path.Combine(dir, "etw_merged.etl"), new byte[8192]);
                File.WriteAllLines(Path.Combine(dir, "dump.txt"), t.Lines);
                string xperf = Path.Combine(dir, "xperf");
                File.WriteAllText(xperf, $"#!/bin/sh\ncase \"$*\" in *dumper*) cat '{dir}/dump.txt';; esac\n");
                File.SetUnixFileMode(xperf, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var top = NativeEtwSession.AnalyzeEtlFilesInDirectory(xperf, dir, Pid, t.Context, 1, "", new List<ToolExecutionInterval>(), out _).TopSources;

                Assert.Equal(new[] { "leak.dll", "leak4.dll", "pool.dll", "ring.dll" }, top.Select(x => x.ModuleName));
                Assert.Equal(100, top[0].RunsWithResiduePct);
                Assert.Equal(2560, top[0].BytesPerRun);
                Assert.Contains("几乎每轮", top[0].PatternLabel);
                Assert.Contains("约每 4 轮一次", top[1].PatternLabel);
                Assert.Contains("只集中在 12 轮", top[2].PatternLabel);
                Assert.Contains("会轮换的缓存", top[3].PatternLabel);
            }
            finally { Directory.Delete(dir, true); }
        }

        // ---- per-tool memory ledger ----

        private sealed class FakeProcess
        {
            public long Private = 1 << 30, Managed = 100 << 20;
            public long Clock;
            public ToolProbe Now => new ToolProbe { Qpc = Clock++, PrivateBytes = Private, ManagedBytes = Managed, Handles = 10 };
        }

        [Fact]
        public void A_tool_that_only_makes_garbage_is_not_called_the_leak()
        {
            var led = new ToolTimelineLedger(1000);
            var p = new FakeProcess();
            for (int i = 1; i <= 200; i++)
            {
                led.BeginRun(i);
                led.Begin("busy", "R/Busy", "T", 1, p.Now);
                p.Managed += 5 << 20; // short-lived objects
                led.End("busy", p.Now);
                led.Begin("leaky", "R/Leaky", "T", 1, p.Now);
                p.Managed -= 5 << 20; // the collection happens to run here
                p.Private += 20000;
                led.End("leaky", p.Now);
            }
            var r = led.BuildReport(managedGrowth: 0, privateGrowth: 200 * 20000);
            Assert.Equal("R/Leaky", r.Tools[0].ToolPath);
            Assert.Equal(20000, r.Tools[0].BytesPerRun);
            Assert.Equal(0, r.Tools.Single(x => x.ToolPath == "R/Busy").TotalAttributedBytes);
        }

        [Fact]
        public void A_block_is_charged_only_for_what_its_children_did_not_do()
        {
            var led = new ToolTimelineLedger(1000);
            var p = new FakeProcess();
            led.BeginRun(1);
            led.Begin("b", "R/Block", "Block", 1, p.Now);
            led.Begin("t", "R/Block/Tool", "T", 1, p.Now);
            p.Private += 9000;
            led.End("t", p.Now);
            p.Private += 100;
            led.End("b", p.Now);
            var r = led.BuildReport(0, 9100);
            Assert.Equal(9000, r.Tools.Single(x => x.ToolPath == "R/Block/Tool").TotalAttributedBytes);
            Assert.Equal(100, r.Tools.Single(x => x.ToolPath == "R/Block").TotalAttributedBytes);
            Assert.Equal(9100, r.TotalAttributedBytes);
            Assert.Equal(2, led.Intervals().Count);
        }

        [Fact]
        public void A_tool_that_threw_does_not_distort_the_next_run()
        {
            var led = new ToolTimelineLedger(1000);
            var p = new FakeProcess();
            led.BeginRun(1);
            led.Begin("a", "R/A", "T", 1, p.Now); // never ends
            p.Private += 1 << 20;
            led.BeginRun(2);
            led.Begin("a", "R/A", "T", 1, p.Now);
            p.Private += 10;
            led.End("a", p.Now);
            Assert.Equal(10, led.BuildReport(0, 1 << 20).Tools.Single().TotalAttributedBytes);
        }

        // ---- heap regions ----

        [Fact]
        public void Heap_segments_and_large_heap_blocks_are_recognised()
        {
            const ulong heap = 0x1a0000, seg = 0x5000000, big = 0x9000000, other = 0xb000000;
            var heaps = new HashSet<ulong> { heap };
            byte[] Bytes(params (int At, ulong Value)[] f)
            {
                var b = new byte[HeapRegions.HeaderSize];
                foreach (var (at, value) in f) BitConverter.GetBytes(value).CopyTo(b, at);
                return b;
            }
            ulong? Links(ulong a) => a == heap + 0x110 + 8 || a == heap + 0x110 ? big : (ulong?)null;

            var segment = Bytes((0x10, 0xFFEEFFEE), (0x28, heap));
            Assert.True(HeapRegions.IsHeap(heap, 4096, heaps, null, Links));
            Assert.True(HeapRegions.IsHeap(seg, 1 << 20, heaps, segment, Links));
            Assert.False(HeapRegions.IsHeap(seg, 1 << 20, new HashSet<ulong>(), segment, Links));

            var large = Bytes((0x00, heap + 0x110), (0x08, heap + 0x110), (0x20, 1 << 20), (0x28, 1 << 20));
            Assert.True(HeapRegions.IsHeap(big, 1 << 20, heaps, large, Links));
            Assert.False(HeapRegions.IsHeap(big, 2 << 20, heaps, large, Links));  // size does not fit
            Assert.False(HeapRegions.IsHeap(other, 1 << 20, heaps, large, Links)); // copied bytes: links lead elsewhere
            Assert.False(HeapRegions.IsHeap(other, 1 << 20, heaps, new byte[HeapRegions.HeaderSize], Links));
        }
    }
}
