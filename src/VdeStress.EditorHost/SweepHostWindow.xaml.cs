using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Newtonsoft.Json;
using VdeStress.Common;

namespace VdeStress.EditorHost
{
    public partial class SweepHostWindow : Window
    {
        private readonly EditorSweepSpec _spec;
        private readonly string _runDir;
        private readonly string _syncPrefix;
        private readonly string _workProjectsFile;
        private readonly VdeEditorReflector _vde = new VdeEditorReflector();

        private string _itemsJsonlPath;
        private string _statusPath;
        private string _tracePath;
        private string _stopFlagPath;
        private int _totalDone;
        private int _totalFailed;
        private string _currentUnhandledError;

        public SweepHostWindow(EditorSweepSpec spec, string runDir, string syncPrefix, string workProjectsFile)
        {
            InitializeComponent();
            _spec = spec;
            _runDir = runDir;
            _syncPrefix = syncPrefix ?? "";
            _workProjectsFile = workProjectsFile ?? "";

            string sweepDir = EditorSweepFiles.Dir(_runDir);
            Directory.CreateDirectory(sweepDir);
            _itemsJsonlPath = EditorSweepFiles.ItemsJsonl(_runDir);
            _statusPath = Path.Combine(sweepDir, "host-status.json");
            _tracePath = Path.Combine(sweepDir, "host-trace.log");
            _stopFlagPath = Path.Combine(_runDir, "stop.flag");

            TxtTitle.Text = $"VDE 编辑器深度巡检 ({_spec.TargetKind} / {_spec.Scope})";
            Loaded += OnLoaded;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            // Capture any unhandled WPF Dispatcher exception per-item so one broken editor does not crash the entire sweep
            Application.Current.DispatcherUnhandledException += (s, exArgs) =>
            {
                _currentUnhandledError = $"WPF未处理异常: {exArgs.Exception.GetType().Name}: {exArgs.Exception.Message}";
                exArgs.Handled = true;
            };

            int exitCode = 0;
            try
            {
                bool isMock = (_spec.TargetKind ?? "vde").Equals("mock", StringComparison.OrdinalIgnoreCase);

                if (!isMock)
                {
                    UpdateUi("正在加载 VDE 编辑器运行库与样式资源...", indeterminate: true);
                    _vde.Initialize(_spec.VdeRoot);
                    _vde.EnsureApplicationResources();
                    WriteMetaFile(_vde.VdeVersion);
                    await _vde.WaitDispatcherIdleAsync(100);
                }
                else
                {
                    WriteMetaFile("MockWpfEditor 1.0");
                    await WaitSelfIdleAsync(50);
                }

                // Handshake 1: Force full GC before sweep, capture clean Baseline counters, and let runner take ClrMD baseline snapshot
                ForceFullCompactGc();
                var baseCounters = CaptureSelfCounters();
                WriteCountersFile(baseCounters, default);
                await SignalAndWaitAsync("BaselineReady", "BaselineContinue", timeoutMs: 25000);

                if (isMock)
                {
                    await MockEditorSweep.ExecuteAsync(
                        _spec,
                        this,
                        IsStopRequested,
                        RecordItem,
                        msg => UpdateUi(msg, indeterminate: true));
                }
                else
                {
                    await ExecuteRealVdeSweepAsync();
                }

                // Handshake 2: Drain WPF dispatcher, compact managed heap, capture post-close End counters, and let runner take ClrMD end snapshot
                UpdateUi("全部巡检完成，正在强制回收并等待 ClrMD 窗口残留比对...", indeterminate: false);
                await WaitSelfIdleAsync(200);
                ForceFullCompactGc();
                await WaitSelfIdleAsync(100);
                ForceFullCompactGc();
                var endCounters = CaptureSelfCounters();
                WriteCountersFile(baseCounters, endCounters);
                await SignalAndWaitAsync("EndReady", "EndContinue", timeoutMs: 30000);
            }
            catch (Exception ex)
            {
                exitCode = 2;
                try
                {
                    File.WriteAllText(
                        Path.Combine(EditorSweepFiles.Dir(_runDir), "host-error.txt"),
                        ex.ToString(),
                        new UTF8Encoding(false));
                }
                catch { }
            }
            finally
            {
                WriteStatus("Finished", "");
                Application.Current.Shutdown(exitCode);
            }
        }

        private async Task ExecuteRealVdeSweepAsync()
        {
            string scope = (_spec.Scope ?? "project").Trim().ToLowerInvariant();
            int repeats = Math.Max(1, _spec.Repeat);
            int itemIndex = 0;

            for (int pass = 1; pass <= repeats; pass++)
            {
                if (IsStopRequested()) break;

                if (scope == "all-tools")
                {
                    var names = _vde.GetAllToolTypeNames();
                    if (!string.IsNullOrWhiteSpace(_spec.Filter))
                        names = names.Where(n => n.IndexOf(_spec.Filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                    if (_spec.Limit > 0 && names.Count > _spec.Limit)
                        names = names.Take(_spec.Limit).ToList();

                    for (int i = 0; i < names.Count; i++)
                    {
                        if (IsStopRequested()) break;
                        itemIndex++;
                        UpdateUi($"[Pass {pass}/{repeats}] ({i + 1}/{names.Count}) 新建工具: {names[i]}", indeterminate: false, pct: (i + 1) * 100.0 / Math.Max(1, names.Count));
                        var item = await SweepNewToolAsync(itemIndex, pass, names[i]);
                        RecordItem(item);
                    }
                }
                else
                {
                    var projects = ResolveWorkCopyProjects(scope);
                    if (!string.IsNullOrWhiteSpace(_spec.Filter))
                        projects = projects.Where(p => Path.GetFileName(p).IndexOf(_spec.Filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                    if (_spec.Limit > 0 && projects.Count > _spec.Limit)
                        projects = projects.Take(_spec.Limit).ToList();

                    for (int i = 0; i < projects.Count; i++)
                    {
                        if (IsStopRequested()) break;
                        string projPath = projects[i];
                        string projName = Path.GetFileName(projPath);
                        UpdateUi($"[Pass {pass}/{repeats}] ({i + 1}/{projects.Count}) 工程: {projName}", indeterminate: false, pct: (i + 1) * 100.0 / Math.Max(1, projects.Count));
                        itemIndex = await SweepProjectAsync(itemIndex, pass, projPath);
                    }
                }
            }
        }

        private List<string> ResolveWorkCopyProjects(string scope)
        {
            if (!string.IsNullOrWhiteSpace(_workProjectsFile) && File.Exists(_workProjectsFile))
            {
                return File.ReadAllLines(_workProjectsFile, Encoding.UTF8)
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrEmpty(l) && File.Exists(l))
                    .ToList();
            }

            // Fallback if launched directly without CLI pre-copying (e.g., examples via InsToolEditorAssistant)
            if (scope == "examples")
            {
                var exList = _vde.GetExampleToolBlocks().Where(File.Exists).ToList();
                string wcDir = Path.Combine(_runDir, "workcopy");
                Directory.CreateDirectory(wcDir);
                var copies = new List<string>();
                foreach (var src in exList)
                {
                    string dst = Path.Combine(wcDir, Path.GetFileName(src));
                    File.Copy(src, dst, true);
                    copies.Add(dst);
                }
                return copies;
            }

            if (scope == "folder" && Directory.Exists(_spec.ProjectPath))
                return Directory.GetFiles(_spec.ProjectPath, "*.tolb", SearchOption.AllDirectories).ToList();

            if (!string.IsNullOrWhiteSpace(_spec.ProjectPath) && File.Exists(_spec.ProjectPath))
                return new List<string> { _spec.ProjectPath };

            return new List<string>();
        }

        private async Task<EditorSweepItemResult> SweepNewToolAsync(int index, int passIndex, string typeName)
        {
            _currentUnhandledError = null;
            var snap0 = CaptureSelfCounters();
            var sw = Stopwatch.StartNew();

            var item = new EditorSweepItemResult
            {
                Index = index,
                PassIndex = passIndex,
                Kind = "NewTool",
                Name = typeName,
                ToolType = typeName,
                ParentPath = "",
                Depth = 0,
                PrivateBytesBefore = snap0.PrivateBytes,
                GdiBefore = snap0.Gdi,
                UserBefore = snap0.User,
                HandlesBefore = snap0.Handles,
                TimestampUtc = DateTime.UtcNow.ToString("o")
            };

            object tool = null;
            object win = null;
            try
            {
                tool = _vde.MakeToolByName(typeName, typeName);
                if (tool == null) throw new InvalidOperationException($"MakeToolByName({typeName}) 返回 null");

                win = _vde.PopupEditorWindow(tool, this);
                if (win == null) throw new InvalidOperationException($"PopupEditorWindow({typeName}) 返回 null");
                await _vde.WaitDispatcherIdleAsync(_spec.IdleDelayMs);

                Trace($"NewTool {typeName}: ExecRun");
                object prevRunData = _vde.GetLastRunData(tool);
                await _vde.ExecRunAsync(win, _spec.ItemTimeoutSeconds);
                await _vde.WaitDispatcherIdleAsync(_spec.IdleDelayMs);
                item.RunsExecuted = 1;
                object currRunData = _vde.GetLastRunData(tool);
                var ctx = _vde.ReadRunContext(currRunData);
                item.LastRunResult = ctx.ResultName;
                item.LastRunMessage = Truncate(ctx.Message, 240);
                if (ctx.ResultCode == 0) item.RunsAccepted = 1;

                // Switch all parameter tabs
                object toolEditor = _vde.GetToolEditor(win);
                int tabCount = _vde.GetParamTabsCount(toolEditor);
                item.ParamTabsTotal = tabCount;
                for (int t = 0; t < tabCount; t++)
                {
                    if (IsStopRequested()) break;
                    _vde.SwitchParamTab(toolEditor, t);
                    item.ParamTabsVisited++;
                    await _vde.WaitDispatcherIdleAsync(_spec.TabDelayMs);
                }

                // Switch any available display records
                object recDisplay = _vde.GetRecordDisplay(win) ?? _vde.GetRecordDisplay(toolEditor);
                string[] recNames = _vde.GetRecordNames(recDisplay);
                item.RecordsTotal = recNames.Length;
                foreach (var rn in recNames)
                {
                    if (IsStopRequested()) break;
                    _vde.ShowRecordByName(recDisplay, rn);
                    item.RecordsVisited++;
                    await _vde.WaitDispatcherIdleAsync(_spec.RecordDelayMs);
                }

                if (!string.IsNullOrEmpty(_currentUnhandledError))
                {
                    item.Passed = false;
                    item.Error = _currentUnhandledError;
                }
                else if (ReferenceEquals(currRunData, prevRunData))
                {
                    item.Passed = false;
                    item.Error = "ExecRun() 执行后 LastRunData 未更新";
                }
                else
                {
                    item.Passed = true;
                }
            }
            catch (Exception ex)
            {
                item.Passed = false;
                item.Error = $"{ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                try { _vde.CloseWindow(win); } catch { }
                win = null;
                await _vde.WaitDispatcherIdleAsync(30);
                try { (tool as IDisposable)?.Dispose(); } catch { }
                tool = null;
                if (_spec.ForceGcBetweenItems) ForceFullCompactGc();

                sw.Stop();
                var snap1 = CaptureSelfCounters();
                item.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                item.PrivateBytesAfter = snap1.PrivateBytes;
                item.GdiAfter = snap1.Gdi;
                item.UserAfter = snap1.User;
                item.HandlesAfter = snap1.Handles;
            }

            return item;
        }

        private async Task<int> SweepProjectAsync(int index, int passIndex, string workCopyPath)
        {
            _currentUnhandledError = null;
            string projName = Path.GetFileName(workCopyPath);
            long fileSize = 0;
            try { fileSize = new FileInfo(workCopyPath).Length; } catch { }

            index++;
            var snap0 = CaptureSelfCounters();
            var sw = Stopwatch.StartNew();

            var projItem = new EditorSweepItemResult
            {
                Index = index,
                PassIndex = passIndex,
                Kind = "Project",
                Name = projName,
                ToolType = "InsToolBlock",
                ParentPath = "",
                Depth = 0,
                FileSizeBytes = fileSize,
                PrivateBytesBefore = snap0.PrivateBytes,
                GdiBefore = snap0.Gdi,
                UserBefore = snap0.User,
                HandlesBefore = snap0.Handles,
                TimestampUtc = DateTime.UtcNow.ToString("o")
            };

            object tolb = null;
            object win = null;

            try
            {
                Trace($"Project {projName}: LoadToolBlockFromFile");
                tolb = _vde.LoadToolBlockFromFile(workCopyPath);
                if (tolb == null) throw new InvalidOperationException("工程反序列化返回 null");

                Trace($"Project {projName}: PopupEditorWindow");
                win = _vde.PopupEditorWindow(tolb, this);
                if (win == null) throw new InvalidOperationException("PopupEditorWindow 返回 null");
                await _vde.WaitDispatcherIdleAsync(_spec.IdleDelayMs);

                int runs = Math.Max(1, _spec.RunsPerWindow);
                bool anyRunError = false;
                for (int r = 0; r < runs; r++)
                {
                    if (IsStopRequested()) break;
                    Trace($"Project {projName}: ExecRun #{r + 1}");
                    await _vde.ExecRunAsync(win, _spec.ItemTimeoutSeconds);
                    await _vde.WaitDispatcherIdleAsync(_spec.IdleDelayMs);
                    projItem.RunsExecuted++;
                    var ctx = _vde.ReadRunContext(_vde.GetLastRunData(tolb));
                    projItem.LastRunResult = ctx.ResultName;
                    projItem.LastRunMessage = Truncate(ctx.Message, 240);
                    if (ctx.ResultCode == 0) projItem.RunsAccepted++;
                    else if (ctx.ResultCode < 0) anyRunError = true;
                }

                // Switch all display records on root editor
                object toolEditor = _vde.GetToolEditor(win);
                object recDisplay = _vde.GetRecordDisplay(win) ?? _vde.GetRecordDisplay(toolEditor);
                string[] recNames = _vde.GetRecordNames(recDisplay);
                projItem.RecordsTotal = recNames.Length;
                foreach (var rn in recNames)
                {
                    if (IsStopRequested()) break;
                    Trace($"Project {projName}: ShowRecordByName({rn})");
                    _vde.ShowRecordByName(recDisplay, rn);
                    projItem.RecordsVisited++;
                    await _vde.WaitDispatcherIdleAsync(_spec.RecordDelayMs);
                }

                // Switch all parameter tabs on root editor
                int tabCount = _vde.GetParamTabsCount(toolEditor);
                projItem.ParamTabsTotal = tabCount;
                for (int t = 0; t < tabCount; t++)
                {
                    if (IsStopRequested()) break;
                    Trace($"Project {projName}: SwitchParamTab({t}/{tabCount})");
                    _vde.SwitchParamTab(toolEditor, t);
                    projItem.ParamTabsVisited++;
                    await _vde.WaitDispatcherIdleAsync(_spec.TabDelayMs);
                }

                if (!string.IsNullOrEmpty(_currentUnhandledError))
                {
                    projItem.Passed = false;
                    projItem.Error = _currentUnhandledError;
                }
                else if (anyRunError)
                {
                    projItem.Passed = false;
                    projItem.Error = $"根工程运行返回 Error: {projItem.LastRunMessage}";
                }
                else
                {
                    projItem.Passed = true;
                }

                // Record root item metrics BEFORE traversing children so root ElapsedMs reflects root itself
                sw.Stop();
                var snapRootEnd = CaptureSelfCounters();
                projItem.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                projItem.PrivateBytesAfter = snapRootEnd.PrivateBytes;
                projItem.GdiAfter = snapRootEnd.Gdi;
                projItem.UserAfter = snapRootEnd.User;
                projItem.HandlesAfter = snapRootEnd.Handles;
                RecordItem(projItem);
                projItem = null; // already recorded

                // Recursively traverse all enabled child tools inside the ToolBlock (mirrors TestApp01.TraverseToolEditor)
                if (_spec.TraverseChildren && !IsStopRequested() && _vde.IsToolBlock(tolb))
                {
                    Window parentWin = (win as Window) ?? this;
                    foreach (var child in _vde.GetChildTools(tolb))
                    {
                        if (IsStopRequested()) break;
                        index = await TraverseChildToolAsync(index, passIndex, child, parentWin, projName, depth: 1);
                    }
                }
            }
            catch (Exception ex)
            {
                if (projItem != null)
                {
                    projItem.Passed = false;
                    projItem.Error = $"{ex.GetType().Name}: {ex.Message}";
                    sw.Stop();
                    var snapErr = CaptureSelfCounters();
                    projItem.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                    projItem.PrivateBytesAfter = snapErr.PrivateBytes;
                    projItem.GdiAfter = snapErr.Gdi;
                    projItem.UserAfter = snapErr.User;
                    projItem.HandlesAfter = snapErr.Handles;
                    RecordItem(projItem);
                }
            }
            finally
            {
                try { _vde.CloseWindow(win); } catch { }
                win = null;
                await _vde.WaitDispatcherIdleAsync(50);
                try { (tolb as IDisposable)?.Dispose(); } catch { }
                tolb = null;
                if (_spec.ForceGcBetweenItems) ForceFullCompactGc();
            }

            return index;
        }

        private async Task<int> TraverseChildToolAsync(int index, int passIndex, object subTool, Window parentWindow, string parentPath, int depth)
        {
            if (subTool == null || _vde.IsToolDisabled(subTool)) return index;

            _currentUnhandledError = null;
            string subName = _vde.GetToolName(subTool, subTool.GetType().Name);
            string subType = subTool.GetType().Name;
            UpdateUi($"[Pass {passIndex}] 子工具 (层级 {depth}): {parentPath}/{subName}", indeterminate: true);

            index++;
            var snap0 = CaptureSelfCounters();
            var sw = Stopwatch.StartNew();

            var item = new EditorSweepItemResult
            {
                Index = index,
                PassIndex = passIndex,
                Kind = "ChildTool",
                Name = subName,
                ToolType = subType,
                ParentPath = parentPath,
                Depth = depth,
                PrivateBytesBefore = snap0.PrivateBytes,
                GdiBefore = snap0.Gdi,
                UserBefore = snap0.User,
                HandlesBefore = snap0.Handles,
                TimestampUtc = DateTime.UtcNow.ToString("o")
            };

            object subWin = null;
            try
            {
                Trace($"Child {parentPath}/{subName}: PopupEditorWindow");
                subWin = _vde.PopupEditorWindow(subTool, parentWindow);
                if (subWin == null) throw new InvalidOperationException($"子工具 {subName} PopupEditorWindow 返回 null");
                await _vde.WaitDispatcherIdleAsync(_spec.IdleDelayMs);

                Trace($"Child {parentPath}/{subName}: ExecRun");
                await _vde.ExecRunAsync(subWin, _spec.ItemTimeoutSeconds);
                await _vde.WaitDispatcherIdleAsync(_spec.IdleDelayMs);
                item.RunsExecuted = 1;
                var ctx = _vde.ReadRunContext(_vde.GetLastRunData(subTool));
                item.LastRunResult = ctx.ResultName;
                item.LastRunMessage = Truncate(ctx.Message, 240);
                if (ctx.ResultCode == 0) item.RunsAccepted = 1;

                object toolEditor = _vde.GetToolEditor(subWin);
                object recDisplay = _vde.GetRecordDisplay(subWin) ?? _vde.GetRecordDisplay(toolEditor);
                string[] recNames = _vde.GetRecordNames(recDisplay);
                item.RecordsTotal = recNames.Length;
                foreach (var rn in recNames)
                {
                    if (IsStopRequested()) break;
                    _vde.ShowRecordByName(recDisplay, rn);
                    item.RecordsVisited++;
                    await _vde.WaitDispatcherIdleAsync(_spec.RecordDelayMs);
                }

                int tabCount = _vde.GetParamTabsCount(toolEditor);
                item.ParamTabsTotal = tabCount;
                for (int t = 0; t < tabCount; t++)
                {
                    if (IsStopRequested()) break;
                    _vde.SwitchParamTab(toolEditor, t);
                    item.ParamTabsVisited++;
                    await _vde.WaitDispatcherIdleAsync(_spec.TabDelayMs);
                }

                if (!string.IsNullOrEmpty(_currentUnhandledError))
                {
                    item.Passed = false;
                    item.Error = _currentUnhandledError;
                }
                else if (ctx.ResultCode < 0)
                {
                    item.Passed = false;
                    item.Error = $"子工具运行返回 Error: {item.LastRunMessage}";
                }
                else
                {
                    item.Passed = true;
                }

                bool isNestedBlock = _vde.IsToolBlock(subTool);
                if (!isNestedBlock)
                {
                    // Close leaf editor window BEFORE capturing post-item counters so delta reflects true residual
                    Trace($"Child {parentPath}/{subName}: CloseWindow");
                    try { _vde.CloseWindow(subWin); } catch { }
                    subWin = null;
                    await _vde.WaitDispatcherIdleAsync(_spec.TabDelayMs);
                }

                sw.Stop();
                var snapEnd = CaptureSelfCounters();
                item.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                item.PrivateBytesAfter = snapEnd.PrivateBytes;
                item.GdiAfter = snapEnd.Gdi;
                item.UserAfter = snapEnd.User;
                item.HandlesAfter = snapEnd.Handles;
                RecordItem(item);
                item = null;

                // Recurse into nested ToolBlock
                if (isNestedBlock && !IsStopRequested())
                {
                    Window nestedParent = (subWin as Window) ?? parentWindow;
                    string nextParent = parentPath + "/" + subName;
                    foreach (var grandChild in _vde.GetChildTools(subTool))
                    {
                        if (IsStopRequested()) break;
                        index = await TraverseChildToolAsync(index, passIndex, grandChild, nestedParent, nextParent, depth + 1);
                    }
                }
            }
            catch (Exception ex)
            {
                if (item != null)
                {
                    item.Passed = false;
                    item.Error = $"{ex.GetType().Name}: {ex.Message}";
                    sw.Stop();
                    var snapErr = CaptureSelfCounters();
                    item.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                    item.PrivateBytesAfter = snapErr.PrivateBytes;
                    item.GdiAfter = snapErr.Gdi;
                    item.UserAfter = snapErr.User;
                    item.HandlesAfter = snapErr.Handles;
                    RecordItem(item);
                }
            }
            finally
            {
                if (subWin != null)
                {
                    Trace($"Child {parentPath}/{subName}: CloseWindow");
                    try { _vde.CloseWindow(subWin); } catch { }
                    subWin = null;
                    await _vde.WaitDispatcherIdleAsync(_spec.TabDelayMs);
                }
            }

            return index;
        }

        private void RecordItem(EditorSweepItemResult item)
        {
            _totalDone++;
            if (!item.Passed) _totalFailed++;

            try
            {
                string line = JsonConvert.SerializeObject(item, Formatting.None);
                File.AppendAllText(_itemsJsonlPath, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }

            WriteStatus("Running", $"[{item.Kind}] {item.Name}");
            TxtStats.Text = $"已完成: {_totalDone} | 失败: {_totalFailed}\n" +
                            $"最近: {item.Name} ({item.ElapsedMs:F0} ms, {(item.Passed ? "PASS" : "FAIL")})\n" +
                            $"内存: {item.PrivateBytesAfter / (1024.0 * 1024.0):F1} MiB | GDI: {item.GdiAfter} | USER: {item.UserAfter}";
        }

        private void WriteMetaFile(string vdeVersion)
        {
            try
            {
                var meta = new
                {
                    Pid = Process.GetCurrentProcess().Id,
                    VdeVersion = vdeVersion ?? "",
                    OsVersion = Environment.OSVersion.VersionString,
                    DpiScalePct = Win32Native.GetDpiScalePercent(),
                    StartedUtc = DateTime.UtcNow.ToString("o")
                };
                Utilities.WriteJsonAtomic(Path.Combine(EditorSweepFiles.Dir(_runDir), "host-meta.json"), meta);
            }
            catch { }
        }

        private void WriteCountersFile(
            (long PrivateBytes, int Gdi, int User, int Handles) baseline,
            (long PrivateBytes, int Gdi, int User, int Handles) end)
        {
            try
            {
                var obj = new
                {
                    BaselinePrivateBytes = baseline.PrivateBytes,
                    BaselineGdi = baseline.Gdi,
                    BaselineUser = baseline.User,
                    BaselineHandles = baseline.Handles,
                    EndPrivateBytes = end.PrivateBytes,
                    EndGdi = end.Gdi,
                    EndUser = end.User,
                    EndHandles = end.Handles
                };
                Utilities.WriteJsonAtomic(Path.Combine(EditorSweepFiles.Dir(_runDir), "host-counters.json"), obj);
            }
            catch { }
        }

        private void Trace(string msg)
        {
            try
            {
                File.AppendAllText(_tracePath, $"[{DateTime.UtcNow:HH:mm:ss.fff}] {msg}{Environment.NewLine}", new UTF8Encoding(false));
            }
            catch { }
        }

        private void WriteStatus(string state, string currentItem)
        {
            try
            {
                var st = new
                {
                    State = state,
                    CurrentItem = currentItem,
                    ItemsDone = _totalDone,
                    ItemsFailed = _totalFailed,
                    UpdatedUtc = DateTime.UtcNow.ToString("o")
                };
                Utilities.WriteJsonAtomic(_statusPath, st);
            }
            catch { }
        }

        private bool IsStopRequested() => File.Exists(_stopFlagPath);

        private void UpdateUi(string text, bool indeterminate, double pct = 0)
        {
            TxtCurrent.Text = text;
            ProgBar.IsIndeterminate = indeterminate;
            if (!indeterminate) ProgBar.Value = Math.Max(0, Math.Min(100, pct));
            WriteStatus("Running", text);
        }

        private async Task SignalAndWaitAsync(string readySuffix, string continueSuffix, int timeoutMs)
        {
            if (string.IsNullOrWhiteSpace(_syncPrefix)) return;
            await Task.Run(() =>
            {
                try
                {
                    if (EventWaitHandle.TryOpenExisting(_syncPrefix + "_" + readySuffix, out var evReady))
                    {
                        using (evReady) evReady.Set();
                    }
                    if (EventWaitHandle.TryOpenExisting(_syncPrefix + "_" + continueSuffix, out var evCont))
                    {
                        using (evCont) evCont.WaitOne(timeoutMs);
                    }
                }
                catch { }
            });
        }

        private static async Task WaitSelfIdleAsync(int delayMs)
        {
            await Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (delayMs > 0) await Task.Delay(delayMs);
        }

        internal static void ForceFullCompactGc()
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        internal static (long PrivateBytes, int Gdi, int User, int Handles) CaptureSelfCounters()
        {
            long priv = 0;
            int gdi = 0, user = 0, handles = 0;
            try
            {
                IntPtr h = Process.GetCurrentProcess().Handle;
                var pmc = new Win32Native.PROCESS_MEMORY_COUNTERS_EX
                {
                    cb = (uint)Marshal.SizeOf(typeof(Win32Native.PROCESS_MEMORY_COUNTERS_EX))
                };
                if (Win32Native.GetProcessMemoryInfo(h, out pmc, pmc.cb))
                    priv = (long)pmc.PrivateUsage;
                gdi = (int)Win32Native.GetGuiResources(h, Win32Native.GR_GDIOBJECTS);
                user = (int)Win32Native.GetGuiResources(h, Win32Native.GR_USEROBJECTS);
                if (Win32Native.GetProcessHandleCount(h, out uint hc))
                    handles = (int)hc;
            }
            catch { }
            return (priv, gdi, user, handles);
        }

        private static string Truncate(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= maxLen ? s : s.Substring(0, maxLen) + "...";
        }
    }
}
