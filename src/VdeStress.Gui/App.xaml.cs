using System;
using System.Runtime.InteropServices;
using System.Windows;

namespace VdeStress.Gui
{
    public partial class App : Application
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("shcore.dll")]
        private static extern int SetProcessDpiAwareness(int awareness);

        /// <summary>--capture-preview &lt;dir&gt;: render every screen with sample data to PNG files and exit.</summary>
        public static string CapturePreviewDir { get; private set; }

        /// <summary>--settings &lt;file&gt;: used when restarting as administrator, whose profile folder may be a different one.</summary>
        public static string SettingsPath { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            // Enable Per-Monitor V2 DPI awareness programmatically (avoids external .manifest file SxS issues on encrypted hosts)
            try
            {
                if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
                    SetProcessDpiAwareness(2); // PROCESS_PER_MONITOR_DPI_AWARE
            }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }

            for (int i = 0; i < e.Args.Length - 1; i++)
            {
                if (e.Args[i].Equals("--capture-preview", StringComparison.OrdinalIgnoreCase)) CapturePreviewDir = e.Args[i + 1];
                if (e.Args[i].Equals("--settings", StringComparison.OrdinalIgnoreCase)) SettingsPath = e.Args[i + 1];
            }

            base.OnStartup(e);
        }
    }
}
