using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace VdeStress.Common
{
    public sealed class BoundedProcessResult
    {
        public bool TimedOut { get; set; }
        public bool Canceled { get; set; }
        public int ExitCode { get; set; }
        public string StdOut { get; set; } = "";
        public string StdErr { get; set; } = "";
    }

    public static class BoundedProcess
    {
        /// <summary>
        /// Runs a child to completion or kills it at the deadline. Output is drained asynchronously: a sequential
        /// ReadToEnd() blocks until the child exits, which turns any later WaitForExit(timeout) into dead code.
        /// </summary>
        public static BoundedProcessResult Run(ProcessStartInfo psi, int timeoutSeconds, Action<Process> kill, Func<bool> cancel = null, Action<Process> started = null)
        {
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;

            var res = new BoundedProcessResult();
            var sbOut = new StringBuilder();
            var sbErr = new StringBuilder();
            using (var outDone = new ManualResetEvent(false))
            using (var errDone = new ManualResetEvent(false))
            using (var p = new Process { StartInfo = psi })
            {
                bool closed = false;
                p.OutputDataReceived += (s, e) =>
                {
                    if (e.Data != null) { lock (sbOut) sbOut.AppendLine(e.Data); }
                    else lock (sbOut) { if (!closed) outDone.Set(); }
                };
                p.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data != null) { lock (sbErr) sbErr.AppendLine(e.Data); }
                    else lock (sbOut) { if (!closed) errDone.Set(); }
                };
                p.Start();
                started?.Invoke(p);
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                var clock = Stopwatch.StartNew();
                while (!p.WaitForExit(200))
                {
                    res.Canceled = cancel != null && cancel();
                    res.TimedOut = !res.Canceled && timeoutSeconds > 0 && clock.Elapsed.TotalSeconds >= timeoutSeconds;
                    if (res.Canceled || res.TimedOut) break;
                }
                if (res.Canceled || res.TimedOut)
                {
                    try { kill(p); } catch { }
                    p.WaitForExit(10000);
                }
                // Bounded on purpose: a surviving grandchild can hold the pipe open forever.
                WaitHandle.WaitAll(new WaitHandle[] { outDone, errDone }, 3000);
                lock (sbOut) closed = true;

                try { res.ExitCode = p.ExitCode; } catch { res.ExitCode = -1; }
                lock (sbOut) res.StdOut = sbOut.ToString();
                lock (sbErr) res.StdErr = sbErr.ToString();
            }
            return res;
        }
    }
}
