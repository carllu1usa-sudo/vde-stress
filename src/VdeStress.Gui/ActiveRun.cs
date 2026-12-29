using System;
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
        /// <summary>Set when the queue started this run; it then also decides when to stop it.</summary>
        public string QueueTaskId { get; set; } = "";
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

        public bool IsAlive() => RunProcess.IsAlive(Pid, ProcessStartUtc);

        public int? ExitCode() => RunProcess.ExitCode(LogPath);
    }
}
