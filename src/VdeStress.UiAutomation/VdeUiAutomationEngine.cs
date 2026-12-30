using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using VdeStress.Attribution;
using VdeStress.Common;

namespace VdeStress.UiAutomation
{
    /// <summary>
    /// FlaUI.UIA3-based desktop UI automation, external process attach, WM_NULL responsiveness probe,
    /// and ClrMD window-object leak engine for M8 testing of InsWorks.VDE.exe (and VdeStress.MockUi.exe).
    /// </summary>
    public static class VdeUiAutomationEngine
    {
        public static UiTestRunData Execute(
            UiScenarioSpec spec,
            string runDir,
            string vdeRoot,
            Func<bool> isStopRequested,
            Action<string> log)
        {
            Directory.CreateDirectory(UiTestFiles.Dir(runDir));
            Directory.CreateDirectory(UiTestFiles.ScreenshotsDir(runDir));
            log = log ?? (_ => { });
            isStopRequested = isStopRequested ?? (() => false);

            var data = new UiTestRunData
            {
                Scenario = spec,
                StartedUtc = DateTime.UtcNow.ToString("o"),
                TargetKind = spec.TargetKind,
                OsVersion = Environment.OSVersion.VersionString,
                DpiScalePct = Win32Native.GetDpiScalePercent(),
                ScreenResolution = Win32Native.GetPrimaryScreenResolution(),
                ProjectPath = spec.ProjectPath ?? "",
                MasterUnchanged = true
            };

            string workCopyPath = "";
            string workDir = Path.Combine(runDir, "workcopy");

            // Protect master .tolb before launching InsWorks.VDE.exe
            if (spec.TargetKind.Equals("vde", StringComparison.OrdinalIgnoreCase)
                && !spec.Kind.Equals("attach", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(spec.ProjectPath))
            {
                if (!File.Exists(spec.ProjectPath))
                {
                    data.SetupError = "找不到工程文件：" + spec.ProjectPath;
                    data.EndedUtc = DateTime.UtcNow.ToString("o");
                    return data;
                }
                data.ProjectSha256Before = Utilities.ComputeFileSha256(spec.ProjectPath);
                Directory.CreateDirectory(workDir);
                workCopyPath = Path.Combine(workDir, Path.GetFileName(spec.ProjectPath));
                File.Copy(spec.ProjectPath, workCopyPath, overwrite: true);
                log($"[M8] 已创建只读保护副本：{workCopyPath}");
            }

            Application app = null;
            UIA3Automation automation = null;
            bool attachedExternal = spec.Kind.Equals("attach", StringComparison.OrdinalIgnoreCase);
            data.AttachedExternal = attachedExternal;
            var swTotal = Stopwatch.StartNew();

            var monitorStop = new ManualResetEventSlim(false);
            Thread monitorThread = null;
            var pings = new List<UiPingSample>();
            var pingLock = new object();

            try
            {
                automation = new UIA3Automation();
                if (attachedExternal)
                {
                    app = AttachTarget(spec, data, log);
                    if (app == null)
                    {
                        data.EndedUtc = DateTime.UtcNow.ToString("o");
                        return data;
                    }
                }
                else
                {
                    app = LaunchTarget(spec, vdeRoot, workCopyPath, data, log);
                    if (app == null)
                    {
                        data.EndedUtc = DateTime.UtcNow.ToString("o");
                        return data;
                    }
                }

                data.TargetPid = app.ProcessId;
                log($"[M8] 目标进程 PID={data.TargetPid}（{data.TargetExe}）");

                // Start background 1 Hz resource sampler + WM_NULL UI responsiveness probe
                monitorThread = new Thread(() =>
                    MonitorLoop(data.TargetPid, spec, runDir, monitorStop, pings, pingLock))
                {
                    IsBackground = true,
                    Name = "UiMonitorLoop"
                };
                monitorThread.Start();

                Window mainWin = WaitForMainWindow(app, automation, spec.LaunchTimeoutSeconds, isStopRequested);
                if (mainWin == null)
                {
                    if (isStopRequested())
                    {
                        data.Stopped = true;
                        log("[M8] 收到停止请求，已中止等待主窗口。");
                    }
                    else
                    {
                        data.SetupError = $"在 {spec.LaunchTimeoutSeconds} 秒内未找到目标主窗口（请确认进程启动无阻断弹窗）。";
                        log("[M8] " + data.SetupError);
                    }
                    return data;
                }

                RecordStep(data, "wait-window", mainWin.AutomationId ?? mainWin.Title ?? "MainWindow", true, false, swTotal.Elapsed.TotalMilliseconds,
                    $"主窗口就绪：{mainWin.Title}", spec.CaptureScreenshots ? TrySaveShot(mainWin, runDir, "01_loaded", data) : "");

                string kind = (spec.Kind ?? "smoke").ToLowerInvariant();
                switch (kind)
                {
                    case "attach":
                        RunAttachScenario(app, spec, isStopRequested, data, log);
                        break;
                    case "live-run":
                        RunLiveScenario(app, mainWin, automation, spec, runDir, isStopRequested, data, log);
                        break;
                    case "editor-cycle":
                        RunEditorCycleScenario(app, mainWin, automation, spec, runDir, isStopRequested, data, log);
                        break;
                    case "interrupt":
                        RunInterruptScenario(ref app, ref mainWin, automation, spec, vdeRoot, workCopyPath, runDir, isStopRequested, data, log);
                        break;
                    case "custom":
                        RunCustomScenario(app, mainWin, automation, spec, runDir, isStopRequested, data, log);
                        break;
                    default:
                        RunSmokeScenario(app, mainWin, automation, spec, runDir, isStopRequested, data, log);
                        break;
                }

                data.Stopped = isStopRequested();
            }
            catch (Exception ex)
            {
                data.SetupError = "UI 自动化运行异常：" + ex.Message;
                log("[M8] " + ex);
            }
            finally
            {
                monitorStop.Set();
                try { monitorThread?.Join(5000); } catch { }
                lock (pingLock) data.Pings = pings.ToList();

                // Close launched app cleanly (never kill an external attached app!)
                if (app != null && !attachedExternal)
                {
                    try
                    {
                        if (!app.HasExited)
                        {
                            app.Close();
                            // Dismiss any "Save changes?" prompt on close without modifying master
                            if (!WaitExit(app, 4000) && automation != null)
                            {
                                DismissConfirmDialog(app, automation);
                                WaitExit(app, 4000);
                            }
                            if (!app.HasExited)
                            {
                                Win32Native.KillProcessTree(app.ProcessId);
                                WaitExit(app, 3000);
                            }
                        }
                        if (app.HasExited)
                        {
                            data.ProcessExitCode = app.ExitCode;
                            data.ProcessExitCodeDecoded = Win32Native.DecodeNativeExitCode(app.ExitCode);
                            if (app.ExitCode < 0 && unchecked((uint)app.ExitCode) != 0xC000013A)
                                data.ProcessCrashed = true;
                        }
                    }
                    catch { }
                    try { app.Dispose(); } catch { }
                }
                else if (app != null && attachedExternal)
                {
                    try
                    {
                        if (app.HasExited)
                        {
                            data.ProcessExitCode = app.ExitCode;
                            data.ProcessExitCodeDecoded = Win32Native.DecodeNativeExitCode(app.ExitCode);
                            if (app.ExitCode != 0) data.ProcessCrashed = true;
                        }
                    }
                    catch { }
                    try { app.Dispose(); } catch { }
                }

                try { automation?.Dispose(); } catch { }

                // Verify master .tolb SHA-256 unchanged
                if (!string.IsNullOrEmpty(data.ProjectSha256Before) && File.Exists(spec.ProjectPath))
                {
                    data.ProjectSha256After = Utilities.ComputeFileSha256(spec.ProjectPath);
                    data.MasterUnchanged = string.Equals(data.ProjectSha256Before, data.ProjectSha256After, StringComparison.OrdinalIgnoreCase);
                }

                // Cleanup workcopy
                try { if (Directory.Exists(workDir)) Directory.Delete(workDir, true); } catch { }

                swTotal.Stop();
                data.ActualDurationSeconds = swTotal.Elapsed.TotalSeconds;
                data.EndedUtc = DateTime.UtcNow.ToString("o");
                WritePingsCsv(UiTestFiles.PingsCsv(runDir), data.Pings);
                WriteCyclesCsv(UiTestFiles.CyclesCsv(runDir), data.EditorCycles);
            }

            return data;
        }

        // =====================================================================
        // Process Launch & Attach
        // =====================================================================

        private static Application AttachTarget(UiScenarioSpec spec, UiTestRunData data, Action<string> log)
        {
            Process proc = null;
            if (spec.AttachPid > 0)
            {
                try { proc = Process.GetProcessById(spec.AttachPid); }
                catch (Exception ex) { data.SetupError = $"无法附加到 PID={spec.AttachPid}：{ex.Message}"; return null; }
            }
            else
            {
                string name = string.IsNullOrWhiteSpace(spec.AttachProcessName) ? "InsWorks.VDE" : Path.GetFileName(spec.AttachProcessName.Trim());
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    name = name.Substring(0, name.Length - 4);
                proc = Process.GetProcessesByName(name).FirstOrDefault();
                if (proc == null)
                {
                    data.SetupError = $"未找到运行中的进程 {name}。请先启动 InsWorks.VDE.exe 或通过 --pid 指定进程号。";
                    return null;
                }
            }
            try
            {
                data.TargetExe = proc.MainModule?.FileName ?? proc.ProcessName;
                if (File.Exists(data.TargetExe))
                {
                    var fvi = FileVersionInfo.GetVersionInfo(data.TargetExe);
                    data.VdeVersion = $"{fvi.ProductName} {fvi.FileVersion}".Trim();
                }
            }
            catch { data.TargetExe = proc.ProcessName; }

            log($"[M8] 已附加到外部桌面进程：{data.TargetExe} (PID={proc.Id})");
            return Application.Attach(proc);
        }

        private static Application LaunchTarget(UiScenarioSpec spec, string vdeRoot, string workCopyPath, UiTestRunData data, Action<string> log)
        {
            string exe = spec.TargetExe;
            string args = spec.ExtraArgs ?? "";
            string workingDir = AppDomain.CurrentDomain.BaseDirectory;

            if (spec.TargetKind.Equals("mock", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(exe))
                    exe = ResolveSiblingExe("VdeStress.MockUi.exe");
                data.VdeVersion = "MockVdeUi 1.0";
                if (!string.IsNullOrWhiteSpace(workCopyPath))
                    args = $"-Open \"{workCopyPath}\" " + args;
            }
            else
            {
                string root = !string.IsNullOrWhiteSpace(vdeRoot) ? vdeRoot : (Environment.GetEnvironmentVariable("INSWORKS_VDEROOT") ?? "");
                if (string.IsNullOrWhiteSpace(exe) && !string.IsNullOrWhiteSpace(root))
                    exe = Path.Combine(root, "InsWorks.VDE.exe");
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                {
                    data.SetupError = $"找不到 InsWorks.VDE.exe（当前路径：{exe}）。请通过 --vde-root 指定 VDE 安装目录。";
                    return null;
                }
                workingDir = Path.GetDirectoryName(Path.GetFullPath(exe)) ?? workingDir;
                var fvi = FileVersionInfo.GetVersionInfo(exe);
                data.VdeVersion = $"{fvi.ProductName} {fvi.FileVersion}".Trim();
                if (!string.IsNullOrWhiteSpace(workCopyPath))
                    args = $"-Open \"{workCopyPath}\" " + args;
            }

            if (!File.Exists(exe))
            {
                data.SetupError = "找不到目标桌面程序：" + exe;
                return null;
            }

            data.TargetExe = Path.GetFullPath(exe);
            var psi = new ProcessStartInfo(data.TargetExe, args.Trim())
            {
                UseShellExecute = false,
                WorkingDirectory = workingDir
            };

            // Multi-version VDE environment isolation (same discipline as headless host)
            if (spec.TargetKind.Equals("vde", StringComparison.OrdinalIgnoreCase))
            {
                string root = workingDir;
                psi.EnvironmentVariables["INSWORKS_VDEROOT"] = root;
                var vdeDirs = new[]
                {
                    root,
                    Path.Combine(root, "ReferencedAssemblies"),
                    Path.Combine(root, "x64"),
                    Path.Combine(root, "bin")
                }.Where(Directory.Exists).ToList();
                string curPath = psi.EnvironmentVariables["PATH"] ?? Environment.GetEnvironmentVariable("PATH") ?? "";
                var rest = curPath.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(e => !vdeDirs.Any(d => string.Equals(d, e.Trim().TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)));
                psi.EnvironmentVariables["PATH"] = string.Join(";", vdeDirs.Concat(rest));
            }

            log($"[M8] 启动桌面程序：{data.TargetExe} {psi.Arguments}");
            return Application.Launch(psi);
        }

        private static string ResolveSiblingExe(string name)
        {
            string direct = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name);
            if (File.Exists(direct)) return direct;
            var di = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            for (int up = 0; up < 5 && di != null; up++, di = di.Parent)
            {
                var found = di.GetFiles(name, SearchOption.AllDirectories).FirstOrDefault();
                if (found != null) return found.FullName;
            }
            return direct;
        }

        // =====================================================================
        // Built-in M8 Scenarios
        // =====================================================================

        private static void RunSmokeScenario(Application app, Window mainWin, UIA3Automation automation, UiScenarioSpec spec, string runDir, Func<bool> stop, UiTestRunData data, Action<string> log)
        {
            // Step 1: Verify tool flow container is present
            var sw = Stopwatch.StartNew();
            var toolsPanel = Retry.WhileNull(
                () => mainWin.FindFirstDescendant(cf => cf.ByAutomationId("ToolsScrollViewer")),
                TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(250)).Result;
            RecordStep(data, "find", "ToolsScrollViewer", toolsPanel != null, optional: false, sw.Elapsed.TotalMilliseconds,
                toolsPanel != null ? "已加载工程工具流视图" : "未找到工具流视图 ToolsScrollViewer");

            // Step 2: Locate RunButton and trigger a run
            sw.Restart();
            var runBtn = Retry.WhileNull(
                () => mainWin.FindFirstDescendant(cf => cf.ByAutomationId("RunButton")),
                TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(250)).Result;
            if (runBtn == null)
            {
                RecordStep(data, "click", "RunButton", false, optional: false, sw.Elapsed.TotalMilliseconds, "未找到运行按钮 RunButton");
                return;
            }

            string beforeTime = ReadElementText(mainWin, "OperatorRunTime");
            InvokeOrClickSafe(runBtn);
            Thread.Sleep(600);
            // Wait briefly for run status/time update or UI idle
            Retry.WhileTrue(() => !app.HasExited && ReadElementText(mainWin, "OperatorRunTime") == beforeTime && sw.Elapsed.TotalMilliseconds < 8000,
                TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(200));
            string afterTime = ReadElementText(mainWin, "OperatorRunTime");
            string afterStatus = ReadElementText(mainWin, "OperatorRunStatus");
            string shotAfterRun = spec.CaptureScreenshots ? TrySaveShot(mainWin, runDir, "02_after_run", data) : "";
            RecordStep(data, "run-once", "RunButton", !app.HasExited, optional: false, sw.Elapsed.TotalMilliseconds,
                $"触发运行成功（耗时文本='{afterTime}'，状态='{afterStatus}'）", shotAfterRun);

            if (stop() || app.HasExited) return;

            // Step 3: Optional toggle of OperatorModeButton & return
            sw.Restart();
            var opBtn = mainWin.FindFirstDescendant(cf => cf.ByAutomationId("OperatorModeButton"));
            if (opBtn != null && opBtn.IsEnabled)
            {
                InvokeOrClickSafe(opBtn);
                Thread.Sleep(500);
                string shotOp = spec.CaptureScreenshots ? TrySaveShot(mainWin, runDir, "03_operator_mode", data) : "";
                // Toggle back
                var backBtn = mainWin.FindFirstDescendant(cf => cf.ByAutomationId("OperatorModeButton"));
                if (backBtn != null && backBtn.IsEnabled) InvokeOrClickSafe(backBtn);
                Thread.Sleep(400);
                RecordStep(data, "toggle", "OperatorModeButton", !app.HasExited, optional: true, sw.Elapsed.TotalMilliseconds,
                    "操作员模式往返切换正常", shotOp);
            }
            else
            {
                RecordStep(data, "toggle", "OperatorModeButton", true, optional: true, sw.Elapsed.TotalMilliseconds,
                    "当前窗口未启用操作员模式按钮，跳过");
            }

            // Let responsiveness probe collect a few steady samples
            for (int i = 0; i < 3 && !stop() && !app.HasExited; i++) Thread.Sleep(500);
            log("[M8] 主流程冒烟执行完毕。");
        }

        private static void RunLiveScenario(Application app, Window mainWin, UIA3Automation automation, UiScenarioSpec spec, string runDir, Func<bool> stop, UiTestRunData data, Action<string> log)
        {
            var runBtn = Retry.WhileNull(
                () => mainWin.FindFirstDescendant(cf => cf.ByAutomationId("RunButton")),
                TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(250)).Result;
            if (runBtn == null)
            {
                RecordStep(data, "find", "RunButton", false, optional: false, 0, "未找到运行按钮 RunButton");
                return;
            }

            var sw = Stopwatch.StartNew();
            int clicks = 0;
            int durationS = Math.Max(5, spec.DurationSeconds);
            log($"[M8] 开始主界面连续运行 {durationS} 秒...");

            while (sw.Elapsed.TotalSeconds < durationS && !stop())
            {
                if (app.HasExited)
                {
                    data.ProcessCrashed = true;
                    break;
                }
                try
                {
                    InvokeOrClickSafe(runBtn);
                    clicks++;
                }
                catch
                {
                    // Re-resolve button if UI tree refreshed
                    runBtn = mainWin.FindFirstDescendant(cf => cf.ByAutomationId("RunButton"));
                    if (runBtn != null) { try { InvokeOrClickSafe(runBtn); clicks++; } catch { } }
                }
                Thread.Sleep(250);
            }

            string shotEnd = spec.CaptureScreenshots && !app.HasExited ? TrySaveShot(mainWin, runDir, "02_live_end", data) : "";
            RecordStep(data, "live-run", "RunButton", !data.ProcessCrashed && clicks > 0, optional: false, sw.Elapsed.TotalMilliseconds,
                $"主界面连续触发 {clicks} 次运行，耗时 {sw.Elapsed.TotalSeconds:F1} s", shotEnd);
        }

        private static void RunEditorCycleScenario(Application app, Window mainWin, UIA3Automation automation, UiScenarioSpec spec, string runDir, Func<bool> stop, UiTestRunData data, Action<string> log)
        {
            int cycles = Math.Max(1, spec.Cycles);
            var candidateIds = spec.EditorTriggerIds != null && spec.EditorTriggerIds.Count > 0
                ? spec.EditorTriggerIds
                : new List<string> { "ToolsTolbSettings", "ToolsTolbTerminals", "SearchButton" };

            // Find all existing enabled trigger buttons
            var triggers = new List<(string Id, AutomationElement Element)>();
            foreach (string id in candidateIds)
            {
                var el = mainWin.FindFirstDescendant(cf => cf.ByAutomationId(id));
                if (el != null && el.IsEnabled) triggers.Add((id, el));
            }
            if (triggers.Count == 0)
            {
                RecordStep(data, "find", string.Join("/", candidateIds), false, optional: false, 0, "未找到任何可用的编辑窗触发按钮");
                return;
            }

            // Warm up 1 open/close before ClrMD baseline so WPF template/JIT allocations settle
            log($"[M8] 开始编辑窗开关循环（共 {cycles} 次，目标控件：{string.Join("、", triggers.Select(t => t.Id))}）...");

            // Capture baseline ClrMD managed window/editor counts
            ManagedHeapSnapshot clrBefore = null;
            try
            {
                clrBefore = ClrMdManagedDiffer.CaptureLiveSnapshot(app.ProcessId, out string stBefore);
                data.ClrMdStatus = "基线快照：" + stBefore;
            }
            catch (Exception ex) { data.ClrMdStatus = "ClrMD 基线跳过：" + ex.Message; }

            for (int i = 1; i <= cycles && !stop(); i++)
            {
                if (app.HasExited)
                {
                    data.ProcessCrashed = true;
                    break;
                }

                var trig = triggers[(i - 1) % triggers.Count];
                var sample = new UiEditorCycleSample
                {
                    Cycle = i,
                    TimestampUtc = DateTime.UtcNow.ToString("o"),
                    EditorName = trig.Id
                };

                try
                {
                    var beforeHwnds = GetProcessWindowHandles(app, automation);
                    var swOpen = Stopwatch.StartNew();

                    // Re-locate element if stale
                    var btn = mainWin.FindFirstDescendant(cf => cf.ByAutomationId(trig.Id)) ?? trig.Element;
                    bool isToggle = btn.Patterns.Toggle.IsSupported;
                    ToggleState? toggleBefore = isToggle ? (ToggleState?)btn.Patterns.Toggle.Pattern.ToggleState.Value : null;

                    // Trigger asynchronously so ShowDialog() modal windows NEVER block the automation thread!
                    var invokeTask = Task.Run(() => InvokeOrClickSafe(btn));

                    // Wait for either a new modal/child window OR a toggle panel state change
                    Window openedWin = null;
                    bool toggledPanel = false;
                    var waitRes = Retry.WhileFalse(() =>
                    {
                        openedWin = FindNewChildWindow(app, mainWin, automation, beforeHwnds);
                        if (openedWin != null) return true;
                        if (isToggle && toggleBefore.HasValue)
                        {
                            try
                            {
                                if (btn.Patterns.Toggle.Pattern.ToggleState.Value != toggleBefore.Value)
                                {
                                    toggledPanel = true;
                                    return true;
                                }
                            }
                            catch { }
                        }
                        return false;
                    }, TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(80));

                    swOpen.Stop();
                    sample.OpenMs = swOpen.Elapsed.TotalMilliseconds;
                    sample.OpenSucceeded = waitRes.Success && (openedWin != null || toggledPanel);

                    if (spec.CaptureScreenshots && (i == 1 || i == cycles))
                    {
                        TrySaveShot(openedWin ?? mainWin, runDir, $"editor_cycle_{i:D3}_open", data);
                    }

                    // Close the opened dialog or toggle panel back
                    var swClose = Stopwatch.StartNew();
                    if (openedWin != null)
                    {
                        CloseDialogSafely(openedWin);
                        var closed = Retry.WhileTrue(
                            () => FindNewChildWindow(app, mainWin, automation, beforeHwnds) != null,
                            TimeSpan.FromSeconds(6), TimeSpan.FromMilliseconds(80));
                        sample.CloseSucceeded = !closed.TimedOut;
                    }
                    else if (toggledPanel)
                    {
                        InvokeOrClickSafe(btn);
                        Thread.Sleep(150);
                        sample.CloseSucceeded = true;
                    }
                    else
                    {
                        sample.Error = "未检测到新打开的编辑窗或面板切换";
                    }

                    try { invokeTask.Wait(2000); } catch { }
                    swClose.Stop();
                    sample.CloseMs = swClose.Elapsed.TotalMilliseconds;
                }
                catch (Exception ex)
                {
                    sample.Error = ex.Message;
                }

                // Sample process resources right after closing the editor
                SampleProcessResources(app.ProcessId, out long priv, out long ws, out int hnd, out int gdi, out int usr, out int thr);
                sample.PrivateBytes = priv;
                sample.WorkingSetBytes = ws;
                sample.HandleCount = hnd;
                sample.GdiObjects = gdi;
                sample.UserObjects = usr;
                sample.ThreadCount = thr;
                data.EditorCycles.Add(sample);

                if (i % 10 == 0 || i == cycles)
                    log($"[M8] 编辑窗循环 {i}/{cycles}：内存 {priv / (1024.0 * 1024.0):F1} MiB，GDI={gdi}，USER={usr}");
            }

            // Give the target process a moment to settle, then capture end ClrMD snapshot
            if (!app.HasExited && clrBefore != null)
            {
                Thread.Sleep(500);
                try
                {
                    var clrAfter = ClrMdManagedDiffer.CaptureLiveSnapshot(app.ProcessId, out string stAfter);
                    data.WindowObjectDiffs = ClrMdManagedDiffer.DiffWindowObjectCounts(clrBefore, clrAfter);
                    data.ClrMdStatus = $"ClrMD 窗口对象比对完成（结束快照：{stAfter}，监控窗口类 {data.WindowObjectDiffs.Count} 个）";
                }
                catch (Exception ex) { data.ClrMdStatus += "；结束快照跳过：" + ex.Message; }
            }

            RecordStep(data, "editor-cycle", string.Join("/", triggers.Select(t => t.Id)),
                data.EditorCycles.Count > 0 && data.EditorCycles.All(c => c.OpenSucceeded && c.CloseSucceeded),
                optional: false, 0,
                $"完成 {data.EditorCycles.Count(c => c.OpenSucceeded && c.CloseSucceeded)}/{cycles} 次编辑窗开关循环");
        }

        private static void RunInterruptScenario(ref Application app, ref Window mainWin, UIA3Automation automation, UiScenarioSpec spec, string vdeRoot, string workCopyPath, string runDir, Func<bool> stop, UiTestRunData data, Action<string> log)
        {
            var sw = Stopwatch.StartNew();
            var runBtn = mainWin.FindFirstDescendant(cf => cf.ByAutomationId("RunButton"));
            if (runBtn != null) InvokeOrClickSafe(runBtn);
            Thread.Sleep(150);

            // Request window close mid-run
            app.Close();
            bool exited = WaitExit(app, 5000);
            if (!exited)
            {
                DismissConfirmDialog(app, automation);
                exited = WaitExit(app, 5000);
            }
            RecordStep(data, "interrupt-close", "RootWindow", exited, optional: false, sw.Elapsed.TotalMilliseconds,
                exited ? "运行中关闭窗口后进程干净退出" : "关闭窗口后进程在 10 秒内未退出");

            if (!exited)
            {
                Win32Native.KillProcessTree(app.ProcessId);
                WaitExit(app, 3000);
            }
            app.Dispose();
            app = null;

            if (stop()) return;

            // Relaunch and confirm clean startup
            sw.Restart();
            app = LaunchTarget(spec, vdeRoot, workCopyPath, data, log);
            mainWin = app != null ? WaitForMainWindow(app, automation, spec.LaunchTimeoutSeconds, stop) : null;
            string shotReopen = mainWin != null && spec.CaptureScreenshots ? TrySaveShot(mainWin, runDir, "02_relaunched", data) : "";
            RecordStep(data, "relaunch", "RootWindow", mainWin != null, optional: false, sw.Elapsed.TotalMilliseconds,
                mainWin != null ? $"打断后再次启动正常：{mainWin.Title}" : "打断后重新启动失败", shotReopen);
        }

        private static void RunAttachScenario(Application app, UiScenarioSpec spec, Func<bool> stop, UiTestRunData data, Action<string> log)
        {
            int durationS = Math.Max(5, spec.DurationSeconds);
            log($"[M8] 开始外部附加监测 {durationS} 秒（不干扰界面操作）...");
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < durationS && !stop())
            {
                if (app.HasExited)
                {
                    data.ProcessCrashed = app.ExitCode != 0;
                    break;
                }
                Thread.Sleep(250);
            }
            RecordStep(data, "attach-monitor", $"PID={app.ProcessId}", !data.ProcessCrashed, optional: false, sw.Elapsed.TotalMilliseconds,
                $"外部附加监测持续 {sw.Elapsed.TotalSeconds:F1} s");
        }

        private static void RunCustomScenario(Application app, Window mainWin, UIA3Automation automation, UiScenarioSpec spec, string runDir, Func<bool> stop, UiTestRunData data, Action<string> log)
        {
            if (spec.Steps == null || spec.Steps.Count == 0)
            {
                RunSmokeScenario(app, mainWin, automation, spec, runDir, stop, data, log);
                return;
            }

            foreach (var step in spec.Steps)
            {
                if (stop() || app.HasExited) break;
                var sw = Stopwatch.StartNew();
                string target = !string.IsNullOrEmpty(step.AutomationId) ? step.AutomationId : (!string.IsNullOrEmpty(step.Name) ? step.Name : step.Action);
                string act = (step.Action ?? "").ToLowerInvariant();
                bool ok = false;
                string msg = "";
                string shot = "";

                try
                {
                    switch (act)
                    {
                        case "sleep":
                            Thread.Sleep(Math.Max(50, step.DelayAfterMs > 0 ? step.DelayAfterMs : 500));
                            ok = true; msg = "等待完成";
                            break;
                        case "screenshot":
                            shot = TrySaveShot(mainWin, runDir, $"step_{data.Steps.Count + 1:D2}", data);
                            ok = !string.IsNullOrEmpty(shot); msg = ok ? "已保存截图" : "截图失败";
                            break;
                        case "hotkey":
                            SendHotkey(step.Keys);
                            ok = true; msg = $"发送快捷键 {step.Keys}";
                            break;
                        case "click":
                        case "run-once":
                        case "toggle":
                        {
                            var el = FindElement(mainWin, step);
                            if (el != null) { InvokeOrClickSafe(el); ok = true; msg = "已触发点击"; }
                            else msg = "未找到控件：" + target;
                            break;
                        }
                        case "double-click":
                        {
                            var el = FindElement(mainWin, step);
                            if (el != null) { el.DoubleClick(); ok = true; msg = "已双击"; }
                            else msg = "未找到控件：" + target;
                            break;
                        }
                        case "type":
                        {
                            var el = FindElement(mainWin, step);
                            if (el != null)
                            {
                                if (el.Patterns.Value.IsSupported) el.Patterns.Value.Pattern.SetValue(step.Text ?? "");
                                else { el.Focus(); Keyboard.Type(step.Text ?? ""); }
                                ok = true; msg = $"已输入 '{step.Text}'";
                            }
                            else msg = "未找到输入框：" + target;
                            break;
                        }
                        case "assert-text":
                        {
                            var el = FindElement(mainWin, step);
                            if (el == null) msg = "未找到控件：" + target;
                            else
                            {
                                string actual = ExtractText(el);
                                ok = actual.IndexOf(step.Expected ?? "", StringComparison.OrdinalIgnoreCase) >= 0;
                                msg = ok ? $"匹配预期：实际='{actual}'" : $"不匹配：期望包含 '{step.Expected}'，实际='{actual}'";
                            }
                            break;
                        }
                        case "close-dialog":
                        {
                            var modal = mainWin.ModalWindows.FirstOrDefault();
                            if (modal != null) { CloseDialogSafely(modal); ok = true; msg = "已关闭弹窗"; }
                            else { Keyboard.Press(VirtualKeyShort.ESCAPE); ok = true; msg = "已发送 Esc"; }
                            break;
                        }
                        default:
                            msg = "不支持的步骤动作：" + step.Action;
                            break;
                    }
                }
                catch (Exception ex) { msg = "异常：" + ex.Message; }

                if (step.DelayAfterMs > 0 && act != "sleep") Thread.Sleep(step.DelayAfterMs);
                sw.Stop();
                RecordStep(data, step.Action, target, ok, step.Optional, sw.Elapsed.TotalMilliseconds, msg, shot);
                if (!ok && !step.Optional) break;
            }
        }

        // =====================================================================
        // FlaUI Helpers & Background Monitor
        // =====================================================================

        private static Window WaitForMainWindow(Application app, UIA3Automation automation, int timeoutSeconds, Func<bool> stop)
        {
            var deadline = DateTime.UtcNow.AddSeconds(Math.Max(5, timeoutSeconds));
            while (DateTime.UtcNow < deadline && !stop())
            {
                if (app.HasExited) return null;
                try
                {
                    var wins = app.GetAllTopLevelWindows(automation);
                    // Prefer RootWindow or any window hosting RunButton (skips splash screen)
                    var preferred = wins.FirstOrDefault(w =>
                        string.Equals(w.AutomationId, "RootWindow", StringComparison.OrdinalIgnoreCase)
                        || w.FindFirstDescendant(cf => cf.ByAutomationId("RunButton")) != null);
                    if (preferred != null) return preferred;
                    var main = app.GetMainWindow(automation, TimeSpan.FromMilliseconds(500));
                    if (main != null && !string.IsNullOrWhiteSpace(main.Title) && wins.Length == 1)
                        return main;
                }
                catch { }
                Thread.Sleep(300);
            }
            return null;
        }

        private static AutomationElement FindElement(Window root, UiStepAction step)
        {
            int timeoutMs = step.TimeoutMs > 0 ? step.TimeoutMs : 10000;
            return Retry.WhileNull(() =>
            {
                if (!string.IsNullOrEmpty(step.AutomationId))
                {
                    var byId = root.FindFirstDescendant(cf => cf.ByAutomationId(step.AutomationId));
                    if (byId != null) return byId;
                }
                if (!string.IsNullOrEmpty(step.Name))
                {
                    var byName = root.FindFirstDescendant(cf => cf.ByName(step.Name));
                    if (byName != null) return byName;
                }
                return null;
            }, TimeSpan.FromMilliseconds(timeoutMs), TimeSpan.FromMilliseconds(150)).Result;
        }

        private static void InvokeOrClickSafe(AutomationElement el)
        {
            if (el == null) return;
            if (el.Patterns.Invoke.IsSupported)
            {
                el.Patterns.Invoke.Pattern.Invoke();
                return;
            }
            if (el.Patterns.Toggle.IsSupported)
            {
                el.Patterns.Toggle.Pattern.Toggle();
                return;
            }
            el.Click();
        }

        private static string ReadElementText(Window root, string automationId)
        {
            try
            {
                var el = root.FindFirstDescendant(cf => cf.ByAutomationId(automationId));
                return el != null ? ExtractText(el) : "";
            }
            catch { return ""; }
        }

        private static string ExtractText(AutomationElement el)
        {
            try
            {
                if (el.Patterns.Value.IsSupported)
                {
                    string v = el.Patterns.Value.Pattern.Value.ValueOrDefault;
                    if (!string.IsNullOrEmpty(v)) return v;
                }
            }
            catch { }
            try { return el.Name ?? ""; } catch { return ""; }
        }

        private static HashSet<IntPtr> GetProcessWindowHandles(Application app, UIA3Automation automation)
        {
            var set = new HashSet<IntPtr>();
            try
            {
                foreach (var w in app.GetAllTopLevelWindows(automation))
                {
                    var h = w.Properties.NativeWindowHandle.ValueOrDefault;
                    if (h != IntPtr.Zero) set.Add(h);
                }
            }
            catch { }
            return set;
        }

        private static Window FindNewChildWindow(Application app, Window mainWin, UIA3Automation automation, HashSet<IntPtr> beforeHwnds)
        {
            try
            {
                var modal = mainWin.ModalWindows.FirstOrDefault();
                if (modal != null) return modal;
            }
            catch { }
            try
            {
                foreach (var w in app.GetAllTopLevelWindows(automation))
                {
                    var h = w.Properties.NativeWindowHandle.ValueOrDefault;
                    if (h != IntPtr.Zero && !beforeHwnds.Contains(h)) return w;
                }
            }
            catch { }
            return null;
        }

        private static void CloseDialogSafely(Window dlg)
        {
            try
            {
                var closeBtn = dlg.FindFirstDescendant(cf => cf.ByAutomationId("CloseEditorButton"));
                if (closeBtn != null && closeBtn.IsEnabled)
                {
                    InvokeOrClickSafe(closeBtn);
                    return;
                }
            }
            catch { }
            try
            {
                if (dlg.Patterns.Window.IsSupported)
                {
                    dlg.Patterns.Window.Pattern.Close();
                    return;
                }
            }
            catch { }
            try
            {
                dlg.Focus();
                Keyboard.Press(VirtualKeyShort.ESCAPE);
            }
            catch { }
        }

        private static void DismissConfirmDialog(Application app, UIA3Automation automation)
        {
            try
            {
                var wins = app.GetAllTopLevelWindows(automation);
                foreach (var w in wins)
                {
                    foreach (var modal in w.ModalWindows)
                    {
                        var noBtn = modal.FindFirstDescendant(cf => cf.ByName("否").Or(cf.ByName("No")).Or(cf.ByName("不保存")).Or(cf.ByName("取消")));
                        if (noBtn != null) InvokeOrClickSafe(noBtn);
                        else CloseDialogSafely(modal);
                    }
                }
            }
            catch { }
        }

        private static void SendHotkey(string keys)
        {
            if (string.IsNullOrWhiteSpace(keys)) return;
            string k = keys.Trim().ToLowerInvariant();
            if (k == "esc" || k == "escape") Keyboard.Press(VirtualKeyShort.ESCAPE);
            else if (k == "enter") Keyboard.Press(VirtualKeyShort.RETURN);
            else if (k == "f5") Keyboard.Press(VirtualKeyShort.F5);
            else if (k == "ctrl+s") Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_S);
            else if (k == "alt+f4") Keyboard.TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.F4);
        }

        private static bool WaitExit(Application app, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (app.HasExited) return true;
                Thread.Sleep(100);
            }
            return app.HasExited;
        }

        private static string TrySaveShot(AutomationElement element, string runDir, string name, UiTestRunData data)
        {
            try
            {
                string path = Path.Combine(UiTestFiles.ScreenshotsDir(runDir), name + ".png");
                using (var img = Capture.Element(element))
                    img.Bitmap.Save(path, ImageFormat.Png);
                data.Screenshots.Add(path);
                return path;
            }
            catch { return ""; }
        }

        private static void RecordStep(UiTestRunData data, string action, string target, bool passed, bool optional, double ms, string msg, string shot = "")
        {
            data.Steps.Add(new UiStepResult
            {
                Index = data.Steps.Count + 1,
                Action = action,
                Target = target,
                Passed = passed,
                Optional = optional,
                ElapsedMs = ms,
                Message = msg,
                ScreenshotPath = shot,
                TimestampUtc = DateTime.UtcNow.ToString("o")
            });
        }

        // =====================================================================
        // Background Resource Sampler + WM_NULL UI Thread Responsiveness Probe
        // =====================================================================

        private static void MonitorLoop(
            int targetPid,
            UiScenarioSpec spec,
            string runDir,
            ManualResetEventSlim stopEv,
            List<UiPingSample> pings,
            object pingLock)
        {
            string resCsv = UiTestFiles.ResourcesCsv(runDir);
            string statusPath = Path.Combine(runDir, "status.json");
            long qpcFreq = Math.Max(1, Win32Native.GetQpcFrequency());
            long qpcT0 = Win32Native.GetQpcTicks();
            int intervalMs = Math.Max(200, spec.PingIntervalMs > 0 ? spec.PingIntervalMs : 1000);
            int hangTimeoutMs = (int)Math.Max(500, spec.HangThresholdMs + 250);
            int sample = 0;

            using (var sw = new StreamWriter(new FileStream(resCsv, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)))
            {
                sw.WriteLine("sample,ts_utc,qpc_ticks,elapsed_s,pid,child_procs,private_bytes,private_peak_bytes,working_set_bytes,peak_working_set_bytes,hard_page_faults_delta,handle_count,gdi_objects,user_objects,thread_count,proc_cpu_ms,proc_cpu_pct_total,sys_cpu_pct,top_other_proc,cpu_freq_mhz,avail_phys_mb,commit_avail_mb,gpu_dedicated_mb,gpu_shared_mb,gen2_count,state,iteration,alive");
                sw.Flush();

                while (!stopEv.Wait(intervalMs))
                {
                    if (!SampleProcessResources(targetPid, out long priv, out long ws, out int hnd, out int gdi, out int usr, out int thr))
                        break;

                    long nowQpc = Win32Native.GetQpcTicks();
                    double elapsedS = (nowQpc - qpcT0) / (double)qpcFreq;
                    string nowUtc = DateTime.UtcNow.ToString("o");
                    sample++;

                    sw.WriteLine(string.Join(",",
                        sample.ToString(CultureInfo.InvariantCulture),
                        nowUtc,
                        nowQpc.ToString(CultureInfo.InvariantCulture),
                        elapsedS.ToString("F3", CultureInfo.InvariantCulture),
                        targetPid.ToString(CultureInfo.InvariantCulture),
                        "0",
                        priv.ToString(CultureInfo.InvariantCulture),
                        priv.ToString(CultureInfo.InvariantCulture),
                        ws.ToString(CultureInfo.InvariantCulture),
                        ws.ToString(CultureInfo.InvariantCulture),
                        "0",
                        hnd.ToString(CultureInfo.InvariantCulture),
                        gdi.ToString(CultureInfo.InvariantCulture),
                        usr.ToString(CultureInfo.InvariantCulture),
                        thr.ToString(CultureInfo.InvariantCulture),
                        "0", "0", "0", "", "0", "0", "0", "", "", "",
                        "Running",
                        sample.ToString(CultureInfo.InvariantCulture),
                        "1"));
                    if (sample % 4 == 0) sw.Flush();

                    // Zero-side-effect WM_NULL UI thread responsiveness probe (M8-P)
                    if (Win32Native.ProbeUiResponsiveness(targetPid, hangTimeoutMs, out double pingMs, out bool timedOut, out string title))
                    {
                        var p = new UiPingSample
                        {
                            Sample = sample,
                            TsUtc = nowUtc,
                            ElapsedSeconds = elapsedS,
                            PingMs = pingMs,
                            TimedOut = timedOut,
                            Stutter = pingMs > spec.StutterThresholdMs,
                            Hung = timedOut || pingMs > spec.HangThresholdMs,
                            WindowTitle = title ?? "",
                            Alive = true
                        };
                        lock (pingLock) pings.Add(p);

                        try
                        {
                            Utilities.WriteJsonAtomic(statusPath, new
                            {
                                ts_utc = nowUtc,
                                pid = targetPid,
                                state = "Running",
                                iteration = sample,
                                elapsed_s = Math.Round(elapsedS, 1),
                                last_elapsed_ms = Math.Round(pingMs, 2),
                                private_mib = Math.Round(priv / (1024.0 * 1024.0), 2),
                                working_set_mib = Math.Round(ws / (1024.0 * 1024.0), 2),
                                handles = hnd,
                                gdi_objects = gdi,
                                user_objects = usr,
                                sys_cpu_pct = 0.0
                            });
                        }
                        catch { }
                    }
                }
                sw.Flush();
            }
        }

        private static bool SampleProcessResources(int rootPid, out long priv, out long ws, out int hnd, out int gdi, out int usr, out int thr)
        {
            priv = ws = 0; hnd = gdi = usr = thr = 0;
            var pids = Win32Native.GetProcessTreePids(rootPid);
            if (pids.Count == 0) return false;

            bool anyAlive = false;
            foreach (int pid in pids)
            {
                IntPtr h = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_INFORMATION | Win32Native.PROCESS_VM_READ, false, pid);
                if (h == IntPtr.Zero) continue;
                try
                {
                    if (!Win32Native.GetExitCodeProcess(h, out uint ec) || ec != Win32Native.STILL_ACTIVE) continue;
                    anyAlive = true;
                    if (Win32Native.GetProcessMemoryInfo(h, out var pmc, (uint)Marshal.SizeOf(typeof(Win32Native.PROCESS_MEMORY_COUNTERS_EX))))
                    {
                        priv += (long)pmc.PrivateUsage.ToUInt64();
                        ws += (long)pmc.WorkingSetSize.ToUInt64();
                    }
                    if (Win32Native.GetProcessHandleCount(h, out uint hc)) hnd += (int)hc;
                    gdi += (int)Win32Native.GetGuiResources(h, Win32Native.GR_GDIOBJECTS);
                    usr += (int)Win32Native.GetGuiResources(h, Win32Native.GR_USEROBJECTS);
                    try { using (var p = Process.GetProcessById(pid)) thr += p.Threads.Count; } catch { }
                }
                finally { Win32Native.CloseHandle(h); }
            }
            return anyAlive;
        }

        private static void WritePingsCsv(string path, List<UiPingSample> pings)
        {
            var sb = new StringBuilder();
            sb.AppendLine("sample,ts_utc,elapsed_s,ping_ms,timed_out,stutter,hung,window_title,alive");
            foreach (var p in pings)
            {
                sb.AppendLine(string.Join(",",
                    p.Sample.ToString(CultureInfo.InvariantCulture),
                    p.TsUtc,
                    p.ElapsedSeconds.ToString("F3", CultureInfo.InvariantCulture),
                    p.PingMs.ToString("F3", CultureInfo.InvariantCulture),
                    p.TimedOut ? "1" : "0",
                    p.Stutter ? "1" : "0",
                    p.Hung ? "1" : "0",
                    Utilities.CsvEscape(p.WindowTitle),
                    p.Alive ? "1" : "0"));
            }
            Utilities.WriteTextAtomic(path, sb.ToString());
        }

        private static void WriteCyclesCsv(string path, List<UiEditorCycleSample> cycles)
        {
            var sb = new StringBuilder();
            sb.AppendLine("cycle,ts_utc,editor_name,open_ms,close_ms,open_ok,close_ok,private_bytes,working_set_bytes,handle_count,gdi_objects,user_objects,thread_count,error");
            foreach (var c in cycles)
            {
                sb.AppendLine(string.Join(",",
                    c.Cycle.ToString(CultureInfo.InvariantCulture),
                    c.TimestampUtc,
                    Utilities.CsvEscape(c.EditorName),
                    c.OpenMs.ToString("F2", CultureInfo.InvariantCulture),
                    c.CloseMs.ToString("F2", CultureInfo.InvariantCulture),
                    c.OpenSucceeded ? "1" : "0",
                    c.CloseSucceeded ? "1" : "0",
                    c.PrivateBytes.ToString(CultureInfo.InvariantCulture),
                    c.WorkingSetBytes.ToString(CultureInfo.InvariantCulture),
                    c.HandleCount.ToString(CultureInfo.InvariantCulture),
                    c.GdiObjects.ToString(CultureInfo.InvariantCulture),
                    c.UserObjects.ToString(CultureInfo.InvariantCulture),
                    c.ThreadCount.ToString(CultureInfo.InvariantCulture),
                    Utilities.CsvEscape(c.Error)));
            }
            Utilities.WriteTextAtomic(path, sb.ToString());
        }
    }
}
