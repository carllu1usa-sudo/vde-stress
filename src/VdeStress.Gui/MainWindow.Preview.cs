using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VdeStress.Common;

namespace VdeStress.Gui
{
    /// <summary>--capture-preview: every screen with sample data, so a layout change can be reviewed without Windows, VDE or a real run.</summary>
    public partial class MainWindow
    {
        private async Task CapturePreviewAsync()
        {
            string outDir = App.CapturePreviewDir;
            string fixtures = Path.Combine(Path.GetTempPath(), "vdes-preview-" + Guid.NewGuid().ToString("N"));
            int exit = 0;
            try
            {
                Directory.CreateDirectory(outDir);
                TxtProject.Text = @"D:\projects\bearing\BearingSurface_v7.tolb";
                WriteHistoryFixtures(fixtures);
                foreach (bool dark in new[] { false, true })
                {
                    string suffix = dark ? "_dark.png" : "_light.png";
                    if (dark) BtnTheme_Click(this, null);

                    _showLive = false;
                    OptRun.IsChecked = true;
                    TabRun.IsChecked = true;
                    ShowPage();
                    await Shot(outDir, "01_setup" + suffix);

                    OptDiagnose.IsChecked = true;
                    await Shot(outDir, "02_setup_diagnose" + suffix);

                    ShowSampleRunning();
                    await Shot(outDir, "03_running" + suffix);

                    ShowResult(_shown, 1, SampleSummary(VerdictStatus.Yellow));
                    PageLive.ScrollToTop();
                    await Shot(outDir, "04_result" + suffix);

                    _cfg.OutputRoot = fixtures;
                    TabHistory.IsChecked = true;
                    await Task.Delay(400);
                    await Shot(outDir, "05_history" + suffix);

                    TabQueue.IsChecked = true;
                    SampleQueue(running: false);
                    await Shot(outDir, "07_queue" + suffix);
                    SampleQueue(running: true);
                    await Shot(outDir, "08_queue_running" + suffix);
                    _queue = new QueueState { EndReason = "未开始" };

                    TabSettings.IsChecked = true;
                    await Shot(outDir, "06_settings" + suffix);
                    _cfg.OutputRoot = @"D:\vde-stress\runs";
                }
            }
            catch (Exception ex)
            {
                exit = 1;
                Console.Error.WriteLine(ex);
                File.WriteAllText(Path.Combine(outDir, "preview-error.txt"), ex.ToString());
            }
            finally
            {
                if (Directory.Exists(fixtures)) Directory.Delete(fixtures, true);
                Application.Current.Shutdown(exit);
            }
        }

        private void ShowSampleRunning()
        {
            _shown = new ActiveRun { Action = "run", Title = "BearingSurface_v7　标准压测　5 小时", Length = new RunLength(18000, 1200, 300) };
            ResetSeries();
            var rng = new Random(7);
            for (int t = 0; t < 7300; t++)
            {
                double load = Math.Min(1, t / 45.0);
                double priv = 90 + load * 2610 + (t > 45 ? t % 137 * 0.62 + t * 11.0 / 3600 + rng.NextDouble() * 5 : 0);
                _series.Add(t, priv, priv * 0.93);
            }
            _run = _shown;
            _runStartT = Chart.RunStart = 46;
            Chart.WarmupEnd = 1245;
            _showLive = true;
            SetLiveLayout(running: true);
            TxtRunTitle.Text = _shown.Title;
            ShowState("正在运行", "", -1, 7255);
            MetMem.Text = "2,784.6 MiB";
            MetFloor.Text = FloorChange();
            MetIter.Text = "7,612";
            MetMs.Text = "953.4 ms";
            MetHandles.Text = "1,284";
            MetCpu.Text = "32%";
            Chart.InvalidateVisual();
            _run = null;
            ShowPage();
        }

        private void SampleQueue(bool running)
        {
            RunTask T(string name, string mode, RunLength l) => new RunTask { Id = name + mode, ProjectPath = @"D:\projects\" + name + ".tolb", Mode = mode, DurationSeconds = l.DurationSeconds, WarmupSeconds = l.WarmupSeconds, WindowSeconds = l.WindowSeconds };
            _plan = new QueuePlan
            {
                Tasks =
                {
                    T(@"label\LabelCheck", "run", Presets["run"][3]), T(@"connector\ConnectorPins_v2", "run", Presets["run"][3]),
                    T(@"bearing\BearingSurface_v7", "run", Presets["run"][4]), T(@"bearing\BearingSurface_v7", "bisect", Presets["bisect"][3]),
                    T(@"weld\WeldSeam_LongProjectName_Station04_2026", "reload-cycle", Presets["reload-cycle"][1]), T(@"weld\WeldSeam_v3", "diagnose", new RunLength(2700, 300, 120)),
                    new RunTask { Id = "suite", ProjectPath = @"D:\projects\定位与测量.suite.json", Mode = "verify" }
                }
            };
            _queue = new QueueState { EndReason = "未开始" };
            if (running)
            {
                using (var self = System.Diagnostics.Process.GetCurrentProcess()) _queue = new QueueState { RunnerPid = self.Id, RunnerStartUtc = self.StartTime.ToUniversalTime() };
                void R(int i, string state, string status, string headline) => _queue.Results.Add(new QueueTaskResult { TaskId = _plan.Tasks[i].Id, Task = _plan.Tasks[i], State = state, Status = status, Headline = headline, StartedUtc = DateTime.UtcNow.AddMinutes(-73) });
                R(0, QueueTaskState.Finished, VerdictStatus.Green, "已评价的部分全部通过");
                R(1, QueueTaskState.Finished, VerdictStatus.Red, "检出 2 项潜在外部副作用（如文件写入/硬件/通信），默认阻断。");
                R(2, QueueTaskState.Running, VerdictStatus.NotEvaluated, "");
            }
            TxtQueueStart.Text = running ? "" : "22:30";
            RefreshQueue(force: true);
        }

        private static AnalysisSummary SampleSummary(string overall)
        {
            var s = new AnalysisSummary { Mode = "formal", TotalRuns = 18883, ActualDurationSeconds = 18000, SteadyP50PrivateMiB = 2780.7, GeneratedUtc = "2026-01-15T09:30:00Z", OverallStatus = overall, IsFormalAcceptanceEligible = true };
            void V(string dim, string st, string why) => s.Verdicts.Add(new DimensionVerdict { Dimension = dim, Status = st, Reason = why });
            V("稳定性", VerdictStatus.Green, "完成 18,883 轮，没有异常或崩溃。");
            V("内存安全水位", VerdictStatus.Green, "峰值 2,867.7 MiB，低于上限 24,576 MiB。");
            V("内存增长趋势", VerdictStatus.Yellow, "增长速度 +11.41 MiB/时，95% 区间 [+11.16, +11.65] 整体高于允许值 1 MiB/时。");
            V("内存增长归因", VerdictStatus.Inconclusive, "只知道大类（C++ 原生内存），能对应到具体代码的部分只有 0%。");
            V("速度与阶段慢态", VerdictStatus.Green, "中位 950.0 ms，P95 958.2 ms，没有持续变慢。");
            V("结果一致性", VerdictStatus.Green, "214 个节点状态和 380 个数值输出全程一致。");
            s.OverallHeadline = "内存在持续增长";
            s.TrendEvaluated = true;
            s.HacSlopeMiBPerHour = 11.41;
            s.NextSteps.Add(new NextStep { Title = "运行 30 分钟追因", Why = "内存在涨，但只知道属于哪一类。追因会给出具体的 C# 类型或 C++ 调用栈（C++ 部分需要管理员权限）。", Mode = "diagnose", DurationSeconds = 1800, WarmupSeconds = 300, WindowSeconds = 120 });
            s.NextSteps.Add(new NextStep { Title = "定位到具体工具", Why = "逐组禁用视觉工具，找出是哪个工具在涨。", Mode = "bisect", DurationSeconds = 300, WarmupSeconds = 60, WindowSeconds = 30 });
            return s;
        }

        private static void WriteHistoryFixtures(string root)
        {
            void Put(string dir, AnalysisSummary s) => Utilities.WriteJsonAtomic(Path.Combine(root, dir, "analysis", "summary.json"), s);
            Put("20260115_172911_formal_BearingSurface_v7", SampleSummary(VerdictStatus.Yellow));
            var shortRun = SampleSummary(VerdictStatus.NotEvaluated);
            shortRun.OverallHeadline = "运行正常，但时间太短，没有评价内存是否泄漏";
            shortRun.TrendEvaluated = false; shortRun.TotalRuns = 63; shortRun.ActualDurationSeconds = 60; shortRun.GeneratedUtc = "2026-01-15T04:02:00Z";
            Put("20260115_120105_formal_BearingSurface_v7", shortRun);
            var diag = SampleSummary(VerdictStatus.Info);
            diag.Mode = "diagnose"; diag.OverallHeadline = "找到了内存增长的来源"; diag.TrendEvaluated = false; diag.TotalRuns = 1120; diag.ActualDurationSeconds = 1800; diag.GeneratedUtc = "2026-01-14T08:41:00Z";
            Put("20260114_161033_diagnose_BearingSurface_v6", diag);
            Put("20260113_090210_verify_定位与测量", new AnalysisSummary { Mode = "verify", OverallStatus = VerdictStatus.NotEvaluated, OverallHeadline = "2 个没有结论，14 个正确", TotalRuns = 480, AwaitingApproval = 2 });
            var ok = SampleSummary(VerdictStatus.Green);
            ok.OverallHeadline = "全部通过"; ok.HacSlopeMiBPerHour = -0.08; ok.GeneratedUtc = "2026-01-12T23:10:00Z";
            Put("20260113_020955_formal_LabelCheck", ok);
            var old = SampleSummary("");
            old.TrendEvaluated = false; old.GeneratedUtc = "2025-11-02T10:00:00Z";
            Put("20251102_130000_formal_LabelCheck", old);
        }

        private async Task Shot(string dir, string name)
        {
            await Task.Delay(300);
            var dpi = VisualTreeHelper.GetDpi(this);
            var bmp = new RenderTargetBitmap((int)Math.Round(ActualWidth * dpi.DpiScaleX), (int)Math.Round(ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bmp.Render(this);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(Path.Combine(dir, name))) enc.Save(fs);
        }
    }
}
