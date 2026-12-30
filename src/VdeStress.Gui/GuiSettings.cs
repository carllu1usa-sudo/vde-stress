using System;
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

        /// <summary>A duration with the warm-up and memory window that go with it.</summary>
        public static RunLength For(string mode, int duration)
        {
            RunPlanAdvisor.Suggest(mode, duration, out int warmup, out int window);
            return new RunLength(duration, warmup, window);
        }
    }

    /// <summary>Everything the user set up. Survives a restart and a relaunch as administrator.</summary>
    public sealed class GuiSettings : RunOptions
    {
        public string ProjectPath { get; set; } = "";
        public string RunLabel { get; set; } = "";
        public string Mode { get; set; } = "run";
        public RunLength Run { get; set; } = new RunLength(18000, 1200, 300);
        public RunLength Diagnose { get; set; } = new RunLength(1800, 300, 120);
        public RunLength Bisect { get; set; } = new RunLength(300, 60, 30);
        public RunLength Reload { get; set; } = new RunLength(1800, 0, 30);
        public RunLength DisplayAb { get; set; } = new RunLength(300, 30, 30);
        public RunLength UiTest { get; set; } = new RunLength(300, 30, 30);
        public RunLength EditorSweep { get; set; } = new RunLength(600, 0, 30);
        public string UiScenario { get; set; } = "smoke";
        public int UiCycles { get; set; } = 20;
        public string SweepScope { get; set; } = "project";
        public int SweepRepeat { get; set; } = 1;
        public string QueueStart { get; set; } = "";
        public bool UseMock { get; set; }
        public bool DarkTheme { get; set; }

        public RunLength LengthFor(string mode) =>
            mode == "diagnose" ? Diagnose
            : mode == "bisect" ? Bisect
            : mode == "reload-cycle" ? Reload
            : mode == "display-ab" ? DisplayAb
            : mode == "ui-test" ? UiTest
            : mode == "editor-sweep" ? EditorSweep
            : Run;

        public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VdeStress");
        public static string DefaultPath => App.SettingsPath ?? Path.Combine(DataDir, "gui-settings.json");

        public static string PlanPath => Path.Combine(Path.GetDirectoryName(DefaultPath), "queue.json");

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
