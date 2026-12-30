using System;
using System.IO;
using System.Text;
using System.Windows;
using VdeStress.Common;

namespace VdeStress.EditorHost
{
    public partial class App : Application
    {
        public string SpecPath { get; private set; } = "";
        public string RunDir { get; private set; } = "";
        public string SyncPrefix { get; private set; } = "";
        public string WorkProjectsFile { get; private set; } = "";

        public App()
        {
            // Match InsWorks.TestApp01: WinForms visual styles must be configured before VDE WinForms-hosted controls initialize
            try
            {
                System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
                System.Windows.Forms.Application.EnableVisualStyles();
            }
            catch { }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            for (int i = 0; i < e.Args.Length; i++)
            {
                string a = e.Args[i];
                string Next() => (i + 1 < e.Args.Length) ? e.Args[++i] : "";
                if (a.Equals("--spec", StringComparison.OrdinalIgnoreCase)) SpecPath = Next();
                else if (a.Equals("--run-dir", StringComparison.OrdinalIgnoreCase)) RunDir = Next();
                else if (a.Equals("--sync-prefix", StringComparison.OrdinalIgnoreCase)) SyncPrefix = Next();
                else if (a.Equals("--projects-file", StringComparison.OrdinalIgnoreCase)) WorkProjectsFile = Next();
            }

            if (string.IsNullOrWhiteSpace(SpecPath) || !File.Exists(SpecPath) || string.IsNullOrWhiteSpace(RunDir))
            {
                TryWriteError("缺少有效参数：--spec <spec.json> --run-dir <dir>");
                Shutdown(ExitCodes.PreflightError);
                return;
            }

            EditorSweepSpec spec;
            try
            {
                spec = Utilities.FromJson<EditorSweepSpec>(File.ReadAllText(SpecPath, Encoding.UTF8));
            }
            catch (Exception ex)
            {
                TryWriteError("解析 EditorSweepSpec 失败: " + ex.Message);
                Shutdown(ExitCodes.PreflightError);
                return;
            }

            var win = new SweepHostWindow(spec, RunDir, SyncPrefix, WorkProjectsFile);
            MainWindow = win;
            win.Show();
        }

        private void TryWriteError(string msg)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(RunDir))
                {
                    string dir = EditorSweepFiles.Dir(RunDir);
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "host-error.txt"), msg, new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }
}
