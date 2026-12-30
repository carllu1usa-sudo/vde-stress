using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace VdeStress.MockUi
{
    public partial class MainWindow : Window
    {
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(uint crColor);

        // Intentional static leak sinks enabled ONLY when --leak-window or --leak-gdi are passed!
        private static readonly List<EditorDialogWindow> LeakedWindows = new List<EditorDialogWindow>();
        private static readonly List<IntPtr> LeakedGdi = new List<IntPtr>();

        private readonly MockUiOptions _opt;
        private int _runCount;
        private bool _operatorMode;
        private int _editorCount;

        public MainWindow(MockUiOptions opt)
        {
            _opt = opt ?? new MockUiOptions();
            InitializeComponent();
            if (!string.IsNullOrWhiteSpace(_opt.OpenProjectPath))
            {
                Title = Path.GetFileName(_opt.OpenProjectPath);
                CanvasDetail.Text = "Loaded: " + Path.GetFileName(_opt.OpenProjectPath);
            }
        }

        private void RunButton_Click(object sender, RoutedEventArgs e)
        {
            var sw = Stopwatch.StartNew();
            _runCount++;

            if (_opt.HangMs > 0 && _runCount >= _opt.HangAtRun)
            {
                // Intentionally block UI thread to verify M8-P SendMessageTimeout hang detection
                Thread.Sleep(_opt.HangMs);
            }
            else
            {
                Thread.Sleep(12);
            }

            sw.Stop();
            OperatorRunTime.Text = string.Format(CultureInfo.InvariantCulture, "{0:F1}/{0:F1} ms", sw.Elapsed.TotalMilliseconds);
            OperatorRunStatus.Text = $"Accept (#{_runCount})";
            CanvasDetail.Text = $"Frame #{_runCount} rendered ({sw.Elapsed.TotalMilliseconds:F1} ms)";
        }

        private void OperatorModeButton_Click(object sender, RoutedEventArgs e)
        {
            _operatorMode = !_operatorMode;
            OperatorModeButton.Content = _operatorMode ? "退出操作员" : "进入操作员";
            ModeStatusText.Text = _operatorMode ? "操作员模式" : "开发模式";
        }

        private void BtnSettings_Click(object sender, RoutedEventArgs e) => OpenEditorDialog("ToolBlock Settings");
        private void BtnTerminals_Click(object sender, RoutedEventArgs e) => OpenEditorDialog("I/O Terminals");
        private void BtnSearch_Click(object sender, RoutedEventArgs e) => OpenEditorDialog("Search Tool");

        private void BtnToolEditor_Click(object sender, RoutedEventArgs e)
        {
            string name = (sender as Button)?.Content?.ToString() ?? "Tool Editor";
            OpenEditorDialog(name);
        }

        private void OpenEditorDialog(string title)
        {
            _editorCount++;
            var dlg = new EditorDialogWindow(title, _editorCount, allocateHeavyBuffer: _opt.LeakWindow)
            {
                Owner = this
            };

            if (_opt.LeakWindow)
            {
                LeakedWindows.Add(dlg);
            }

            if (_opt.LeakGdiPerCycle > 0)
            {
                for (int i = 0; i < _opt.LeakGdiPerCycle; i++)
                {
                    IntPtr h = CreateSolidBrush((uint)(0x00224466 + (_editorCount & 0xFF)));
                    if (h != IntPtr.Zero) LeakedGdi.Add(h);
                }
            }

            dlg.ShowDialog();
            if (!_opt.LeakWindow)
            {
                // Clean path: let GC reclaim closed dialog promptly
                GC.Collect(0, GCCollectionMode.Optimized);
            }
        }

        private void BtnQuit_Click(object sender, RoutedEventArgs e) => Close();
    }
}
