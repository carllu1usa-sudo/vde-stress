using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using VdeStress.Common;
using VdeStress.Host;
using Xunit;

namespace VdeStress.Tests
{
    public class HostSafetyTests
    {
        private sealed class FakeTool
        {
            public string Name { get; set; } = "";
            public bool Disabled { get; set; }
        }

        [Fact]
        public void Disabling_suspects_never_re_enables_tools_the_engineer_turned_off()
        {
            var camera = new FakeTool { Name = "Camera", Disabled = true };
            var blob = new FakeTool { Name = "Blob" };
            var ocr = new FakeTool { Name = "Ocr" };
            var adapter = new VdeToolBlockAdapter();
            var nodes = (List<(object Tool, string Path, string TypeName)>)typeof(VdeToolBlockAdapter)
                .GetField("_orderedNodes", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(adapter);
            nodes.Add((camera, "Root/Camera", "T"));
            nodes.Add((blob, "Root/Blob", "T"));
            nodes.Add((ocr, "Root/Ocr", "T"));

            adapter.ApplyDisabledTools(new[] { "Root/Blob" });

            Assert.True(camera.Disabled);
            Assert.True(blob.Disabled);
            Assert.False(ocr.Disabled);
        }

        /// <summary>Runs for 20 ms; reading its result afterwards takes 200 ms.</summary>
        private sealed class SlowToRead
        {
            public void Run() => System.Threading.Thread.Sleep(20);
            public object RunStatus { get { System.Threading.Thread.Sleep(200); return null; } }
        }

        [Fact]
        public void Run_time_excludes_reading_the_results()
        {
            var adapter = new VdeToolBlockAdapter();
            void Set(string field, object v) => typeof(VdeToolBlockAdapter).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance).SetValue(adapter, v);
            Set("_tbType", typeof(SlowToRead));
            Set("_rootBlock", new SlowToRead());

            var total = Stopwatch.StartNew();
            var cap = adapter.ExecuteOnce(1, extractOutputs: false);
            double ms = (cap.QpcRunEnd - cap.QpcRunStart) * 1000.0 / Win32Native.GetQpcFrequency();
            Assert.True(total.ElapsedMilliseconds >= 200);
            Assert.InRange(ms, 15, 150);
        }

        [Fact]
        public void Stop_request_survives_every_host_write()
        {
            using var ch = SharedStateChannel.CreateAnonymous();
            var hostCopy = ch.Read(); // the Host keeps its own copy with StopRequested = 0
            ch.RequestStop();
            for (int i = 0; i < 100; i++)
            {
                hostCopy.Iteration = i;
                ch.Write(ref hostCopy);
            }
            Assert.True(ch.IsStopRequested);
            Assert.Equal(1, ch.Read().StopRequested);
            Assert.Equal(99, ch.Read().Iteration);
        }

        [Fact]
        public void Watchdog_mark_survives_host_writes_and_does_not_disturb_the_host_block()
        {
            using var ch = SharedStateChannel.CreateAnonymous();
            var hostCopy = ch.Read();
            hostCopy.Iteration = 7;
            ch.Write(ref hostCopy);
            ch.MarkWatchdogKilled();
            ch.Write(ref hostCopy);
            Assert.Equal((int)RunStateCode.WatchdogKilled, ch.Read().StateCode);
            Assert.Equal(7, ch.Read().Iteration);
        }

        [Fact]
        public void Child_that_never_exits_is_killed_at_the_deadline_even_while_it_floods_stderr()
        {
            bool win = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            var psi = win
                ? new ProcessStartInfo("cmd.exe", "/c \"(for /L %i in (1,1,20000) do @echo xxxxxxxxxxxxxxxxxxxx 1>&2) & ping -n 60 127.0.0.1 >nul\"")
                : new ProcessStartInfo("/bin/sh", "-c \"yes xxxxxxxxxxxxxxxxxxxx | head -c 400000 >&2; exec sleep 60\"");
            var sw = Stopwatch.StartNew();
            var res = BoundedProcess.Run(psi, 2, p => p.Kill(true));
            Assert.True(res.TimedOut);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), sw.Elapsed.ToString());
        }

        [Fact]
        public void Child_that_exits_returns_its_output_and_code()
        {
            var psi = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? new ProcessStartInfo("cmd.exe", "/c \"echo out& echo err 1>&2& exit 3\"")
                : new ProcessStartInfo("/bin/sh", "-c \"echo out; echo err >&2; exit 3\"");
            var res = BoundedProcess.Run(psi, 30, p => p.Kill(true));
            Assert.False(res.TimedOut);
            Assert.Equal(3, res.ExitCode);
            Assert.Equal("out", res.StdOut.Trim());
            Assert.Equal("err", res.StdErr.Trim());
        }
    }

    public class WatchdogPolicyTests
    {
        private const long F = 1000; // 1 tick = 1 ms
        private static readonly StressConfig Cfg = new StressConfig
        {
            LoadTimeoutSeconds = 100, PostRunTimeoutSeconds = 200, SingleRunTimeoutSeconds = 30, StallTimeoutSeconds = 40,
            DurationSeconds = 1000, MaxTotalDurationBufferSeconds = 60, MemoryHardLimitGiB = 1, MemoryHardLimitConsecutiveHits = 2, MinFreeDiskGiB = 2
        };

        private static SharedRunState S(RunStateCode code, long heartbeat = 0, bool sealedData = false, bool inRun = false) => new SharedRunState
        {
            StateCode = (int)code, LastHeartbeatQpc = heartbeat, LastRunStartQpc = heartbeat, FormalSealed = sealedData ? 1 : 0, RunInProgress = inRun ? 1 : 0
        };

        [Fact]
        public void Hanging_while_loading_is_killed()
        {
            var w = new WatchdogPolicy(Cfg, F);
            Assert.Null(w.Evaluate(S(RunStateCode.Initializing), 0, null, null));
            Assert.Null(w.Evaluate(S(RunStateCode.Loading), 99 * F, null, null));
            Assert.Contains("加载工程超时", w.Evaluate(S(RunStateCode.Loading), 100 * F, null, null));
        }

        [Fact]
        public void Hanging_after_the_data_is_sealed_is_killed()
        {
            var w = new WatchdogPolicy(Cfg, F);
            w.Evaluate(S(RunStateCode.Running, 0), 0, null, null);
            Assert.Null(w.Evaluate(S(RunStateCode.PostAttribution, 10 * F, true), 10 * F, null, null));
            Assert.Null(w.Evaluate(S(RunStateCode.PostAttribution, 10 * F, true), 209 * F, null, null));
            Assert.Contains("收尾阶段超时", w.Evaluate(S(RunStateCode.PostAttribution, 10 * F, true), 211 * F, null, null));
        }

        [Fact]
        public void A_slow_load_does_not_eat_into_the_run_time_budget()
        {
            var w = new WatchdogPolicy(Cfg, F);
            w.Evaluate(S(RunStateCode.Loading), 0, null, null);
            w.Evaluate(S(RunStateCode.Running, 90 * F), 90 * F, null, null);
            Assert.Null(w.Evaluate(S(RunStateCode.Running, 1100 * F), 1100 * F, null, null));
            Assert.Contains("总运行时长", w.Evaluate(S(RunStateCode.Running, 1151 * F), 1151 * F, null, null));
        }

        [Fact]
        public void Single_run_and_stall_limits_still_apply()
        {
            Assert.Contains("单轮执行超时", new WatchdogPolicy(Cfg, F).Evaluate(S(RunStateCode.Running, 1 * F, inRun: true), 31 * F, null, null));
            Assert.Contains("停滞", new WatchdogPolicy(Cfg, F).Evaluate(S(RunStateCode.Running, 1 * F), 41 * F, null, null));
        }

        [Fact]
        public void Memory_limit_needs_consecutive_hits_and_is_active_while_loading()
        {
            var w = new WatchdogPolicy(Cfg, F);
            long over = 2L << 30, under = 1 << 20;
            Assert.Null(w.Evaluate(S(RunStateCode.Loading), 1, over, null));
            Assert.Null(w.Evaluate(S(RunStateCode.Loading), 2, under, null));
            Assert.Null(w.Evaluate(S(RunStateCode.Loading), 3, over, null));
            Assert.Contains("硬上限", w.Evaluate(S(RunStateCode.Loading), 4, over, null));
        }

        [Fact]
        public void Low_disk_is_reported() =>
            Assert.Contains("磁盘", new WatchdogPolicy(Cfg, F).Evaluate(S(RunStateCode.Running, 1), 1, null, 1.5));
    }

    public class LiveSeriesTests
    {
        [Fact]
        public void Whole_run_stays_visible_and_spikes_survive()
        {
            var s = new LiveSeries(1200);
            const int n = 8 * 3600;
            for (int i = 0; i < n; i++) s.Add(i, i == 5000 ? 9999 : 100, 80);
            Assert.InRange(s.Points.Count, 600, 1200);
            Assert.Equal(0, s.Points[0].T);
            Assert.True(s.Points[s.Points.Count - 1].T > n * 0.99);
            double max = 0;
            foreach (var p in s.Points) max = Math.Max(max, p.Max);
            Assert.Equal(9999, max);
        }

        [Fact]
        public void Repeated_timestamps_are_ignored()
        {
            var s = new LiveSeries();
            Assert.True(s.Add(1, 1, 1));
            Assert.False(s.Add(1, 2, 2));
            Assert.Single(s.Points);
        }
    }
}
