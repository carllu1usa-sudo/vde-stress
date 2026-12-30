using System;
using System.IO;
using System.Windows;

namespace VdeStress.MockUi
{
    public sealed class MockUiOptions
    {
        public string OpenProjectPath { get; set; } = "";
        public bool LeakWindow { get; set; }
        public int LeakGdiPerCycle { get; set; }
        public int HangMs { get; set; }
        public int HangAtRun { get; set; } = 2;
    }

    public partial class App : Application
    {
        public static MockUiOptions Options { get; private set; } = new MockUiOptions();

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            Options = ParseArgs(e.Args);
            var main = new MainWindow(Options);
            MainWindow = main;
            main.Show();
        }

        private static MockUiOptions ParseArgs(string[] args)
        {
            var opt = new MockUiOptions();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if ((a.Equals("-Open", StringComparison.OrdinalIgnoreCase) || a.Equals("--open", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
                    opt.OpenProjectPath = args[++i];
                else if (a.Equals("--leak-window", StringComparison.OrdinalIgnoreCase))
                    opt.LeakWindow = true;
                else if (a.Equals("--leak-gdi", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[++i], out int g))
                    opt.LeakGdiPerCycle = g;
                else if (a.Equals("--hang-ms", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[++i], out int h))
                    opt.HangMs = h;
                else if (a.Equals("--hang-at-run", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[++i], out int hr))
                    opt.HangAtRun = hr;
                else if (!a.StartsWith("-") && File.Exists(a))
                    opt.OpenProjectPath = a;
            }
            return opt;
        }
    }
}
