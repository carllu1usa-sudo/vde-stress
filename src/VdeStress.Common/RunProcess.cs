using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace VdeStress.Common
{
    /// <summary>Reads lines that were appended to a file since the last call, without locking the writer.</summary>
    public sealed class FileTail
    {
        private readonly string _path;
        private long _pos;

        public FileTail(string path) { _path = path; }
        public string Path => _path;

        public string[] ReadNewLines()
        {
            if (!File.Exists(_path)) return new string[0];
            using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length <= _pos) return new string[0];
                fs.Position = _pos;
                var buf = new byte[fs.Length - _pos];
                int n = 0, r;
                while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
                // Stop at the last line break: a multi-byte character may still be half written.
                int end = n == 0 ? -1 : Array.LastIndexOf(buf, (byte)'\n', n - 1);
                if (end < 0) return new string[0];
                _pos += end + 1;
                return Encoding.UTF8.GetString(buf, 0, end).TrimStart('\uFEFF').Replace("\r", "").Split('\n');
            }
        }
    }

    /// <summary>What can be learned from outside about a vde-stress process that was started with --log-file.</summary>
    public static class RunProcess
    {
        public static bool IsAlive(int pid, DateTime startUtc)
        {
            if (pid <= 0) return false;
            try
            {
                using (var p = Process.GetProcessById(pid))
                    return !p.HasExited && Math.Abs((p.StartTime.ToUniversalTime() - startUtc).TotalSeconds) < 2; // the PID may have been reused
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return true; } // exists, but belongs to an elevated session
        }

        /// <summary>The CLI writes this file as its last action; null means it did not get that far.</summary>
        public static int? ExitCode(string logPath)
        {
            string p = logPath + ".exit";
            return File.Exists(p) && int.TryParse(File.ReadAllText(p), out int rc) ? rc : (int?)null;
        }

        /// <summary>The result folder, when this log line announces it.</summary>
        public static string SessionDir(string line) =>
            line.StartsWith("[会话] ", StringComparison.Ordinal) ? line.Substring(5).Trim() : null;

        /// <summary>The reason a run could not start, when this log line gives one.</summary>
        public static string Problem(string line) =>
            line.StartsWith("[PREFLIGHT", StringComparison.Ordinal) || line.StartsWith("  [阻断]", StringComparison.Ordinal) || line.StartsWith("致命错误", StringComparison.Ordinal)
                ? line.Substring(line.IndexOf(']') + 1).Trim() : null;

        /// <summary>The report's conclusion, or null when the run did not get as far as a report.</summary>
        public static AnalysisSummary Summary(string runDir)
        {
            if (string.IsNullOrEmpty(runDir)) return null;
            string p = Path.Combine(runDir, "analysis", "summary.json");
            if (!File.Exists(p)) return null;
            try { return Utilities.FromJson<AnalysisSummary>(File.ReadAllText(p, Encoding.UTF8)); }
            catch (Newtonsoft.Json.JsonException) { return null; }
        }

        // A trailing backslash would escape the closing quote on the command line.
        public static string Quote(string s) => "\"" + (s ?? "").Replace("\"", "").TrimEnd('\\') + "\"";
    }
}
