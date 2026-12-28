using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Gui
{
    public sealed class RunLength
    {
        public int DurationSeconds { get; set; }
        public int WarmupSeconds { get; set; }
        public int WindowSeconds { get; set; }

        public RunLength() { }
        public RunLength(int duration, int warmup, int window)
        {
            DurationSeconds = duration;
            WarmupSeconds = warmup;
            WindowSeconds = window;
        }
    }

    /// <summary>Everything the user set up. Survives a restart and a relaunch as administrator.</summary>
    public sealed class GuiSettings
    {
        public string ProjectPath { get; set; } = "";
        public string VdeRoot { get; set; } = "";
        public string OutputRoot { get; set; } = "";
        public string SymbolPath { get; set; } = "";
        public string RunLabel { get; set; } = "";
        public string Mode { get; set; } = "run";
        public RunLength Run { get; set; } = new RunLength(18000, 1200, 300);
        public RunLength Diagnose { get; set; } = new RunLength(1800, 300, 120);
        public RunLength Bisect { get; set; } = new RunLength(300, 60, 30);
        public int SampleMs { get; set; } = 1000;
        public double AllowedGrowthMiBPerHour { get; set; } = 1.0;
        public bool UseMock { get; set; }
        public bool AllowSideEffects { get; set; }
        public bool AllowConcurrent { get; set; }
        public bool StrictChildException { get; set; }
        public bool DarkTheme { get; set; }

        // Persisted scheduled task queue
        public string ScheduleName { get; set; } = "压测计划";
        public string ScheduleStartAt { get; set; } = "";
        public bool ScheduleStopOnFailure { get; set; }
        public int ScheduleCooldownSeconds { get; set; } = 5;
        public List<ScheduledTaskItem> ScheduleTasks { get; set; } = new List<ScheduledTaskItem>();

        public RunLength LengthFor(string mode) => mode == "diagnose" ? Diagnose : mode == "bisect" ? Bisect : Run;

        public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VdeStress");
        public static string DefaultPath => App.SettingsPath ?? Path.Combine(DataDir, "gui-settings.json");

        public static GuiSettings Load()
        {
            GuiSettings s = null;
            try
            {
                if (File.Exists(DefaultPath)) s = Utilities.FromJson<GuiSettings>(File.ReadAllText(DefaultPath, Encoding.UTF8));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Newtonsoft.Json.JsonException) { }
            s = s ?? new GuiSettings();
            if (string.IsNullOrWhiteSpace(s.VdeRoot))
                s.VdeRoot = Environment.GetEnvironmentVariable("INSWORKS_VDEROOT") ?? @"C:\Program Files\Insnex\InsWorks VDE";
            if (string.IsNullOrWhiteSpace(s.OutputRoot))
                s.OutputRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "runs"));
            return s;
        }

        public void Save()
        {
            try { Utilities.WriteJsonAtomic(DefaultPath, this); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }
    }
}
