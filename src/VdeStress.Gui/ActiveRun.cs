using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Gui
{
    /// <summary>
    /// The run this workbench started. It is described on disk, so closing the window does not end or orphan the run:
    /// the next window picks up the same log and results.
    /// </summary>
    public sealed class ActiveRun
    {
        public string Action { get; set; } = "";
        public string Title { get; set; } = "";
        public RunLength Length { get; set; } = new RunLength();
        public string LogPath { get; set; } = "";
        public string RunDir { get; set; } = "";
        public int Pid { get; set; }
        public DateTime ProcessStartUtc { get; set; }

        private static string FilePath => Path.Combine(GuiSettings.DataDir, "active-run.json");

        public void Save() => Utilities.WriteJsonAtomic(FilePath, this);

        public static void Clear()
        {
            try { File.Delete(FilePath); } catch (IOException) { }
        }

        public static ActiveRun Load()
        {
            try
            {
                return File.Exists(FilePath) ? Utilities.FromJson<ActiveRun>(File.ReadAllText(FilePath, Encoding.UTF8)) : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Newtonsoft.Json.JsonException) { return null; }
        }

        public bool IsAlive()
        {
            try
            {
                using (var p = Process.GetProcessById(Pid))
                    return !p.HasExited && Math.Abs((p.StartTime.ToUniversalTime() - ProcessStartUtc).TotalSeconds) < 2; // the PID may have been reused
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return true; } // exists, but belongs to an elevated session
        }

        /// <summary>The CLI writes this file as its last action; null means it did not get that far.</summary>
        public int? ExitCode()
        {
            string p = LogPath + ".exit";
            return File.Exists(p) && int.TryParse(File.ReadAllText(p), out int rc) ? rc : (int?)null;
        }
    }

    /// <summary>Reads lines that were appended to a file since the last call, without locking the writer.</summary>
    internal sealed class FileTail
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
                int end = Array.LastIndexOf(buf, (byte)'\n', n - 1);
                if (end < 0) return new string[0];
                _pos += end + 1;
                return Encoding.UTF8.GetString(buf, 0, end).TrimStart('\uFEFF').Replace("\r", "").Split('\n');
            }
        }
    }
}
