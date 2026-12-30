using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using VdeStress.Common;

namespace VdeStress.EditorHost
{
    /// <summary>
    /// Real WPF editor window used in Mock mode so ClrMD Window-object leak detection,
    /// Win32 GDI/USER handle accounting, and WM_NULL UI responsiveness probes run against genuine WPF windows.
    /// </summary>
    public sealed class MockToolEditorWindow : Window
    {
        public TabControl ParamTabs { get; }
        public ComboBox RecordCombo { get; }
        public TextBlock RunStatusText { get; }
        public string ToolName { get; }
        public int RunCount { get; private set; }

        public MockToolEditorWindow(string toolName, int tabCount, string[] recordNames, Window owner)
        {
            ToolName = toolName;
            Title = $"Mock Editor - {toolName}";
            Width = 420;
            Height = 260;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = 600;
            Top = 40;
            ShowInTaskbar = false;
            if (owner != null && owner.IsLoaded) Owner = owner;

            var root = new DockPanel { Margin = new Thickness(10) };
            var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            RecordCombo = new ComboBox { Width = 180, Margin = new Thickness(0, 0, 8, 0) };
            foreach (var r in recordNames) RecordCombo.Items.Add(r);
            if (RecordCombo.Items.Count > 0) RecordCombo.SelectedIndex = 0;

            RunStatusText = new TextBlock
            {
                Text = "Ready",
                VerticalAlignment = VerticalAlignment.Center
            };
            top.Children.Add(RecordCombo);
            top.Children.Add(RunStatusText);
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            ParamTabs = new TabControl();
            for (int i = 0; i < Math.Max(1, tabCount); i++)
            {
                ParamTabs.Items.Add(new TabItem
                {
                    Header = $"参数页 {i + 1}",
                    Content = new TextBlock { Text = $"{toolName} - Tab {i + 1}", Margin = new Thickness(10) }
                });
            }
            root.Children.Add(ParamTabs);
            Content = root;
        }

        public void ExecMockRun()
        {
            RunCount++;
            RunStatusText.Text = $"Accept (#{RunCount})";
        }
    }

    internal static class MockEditorSweep
    {
        // Intentional leak sinks activated ONLY when spec.MockLeakEditorWindow / spec.MockLeakGdiPerTool are set
        private static readonly List<Window> _leakedWindows = new List<Window>();
        private static readonly List<IntPtr> _leakedGdiHandles = new List<IntPtr>();

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(uint crColor);

        private static readonly string[] DefaultMockTools =
        {
            "InsPMAlignTool",
            "InsBlobTool",
            "InsCaliperTool",
            "InsFindLineTool",
            "InsColorSegmentTool"
        };

        private static readonly (string Name, string Type, int Tabs, string[] Records)[] DefaultMockChildren =
        {
            ("ImageFileTool1", "InsImageFileTool", 2, new[] { "OutputImage" }),
            ("PMAlignTool1", "InsPMAlignTool", 4, new[] { "InputImage", "TrainImage", "LastRun.Results" }),
            ("BlobTool1", "InsBlobTool", 3, new[] { "InputImage", "SegmentedImage", "LastRun.Blobs" }),
            ("FindLineTool1", "InsFindLineTool", 3, new[] { "InputImage", "LastRun.Line" })
        };

        public static async Task ExecuteAsync(
            EditorSweepSpec spec,
            Window owner,
            Func<bool> isStopRequested,
            Action<EditorSweepItemResult> onItemCompleted,
            Action<string> onProgress)
        {
            int itemIdx = 0;
            int repeats = Math.Max(1, spec.Repeat);
            string scope = (spec.Scope ?? "project").Trim().ToLowerInvariant();

            for (int pass = 1; pass <= repeats; pass++)
            {
                if (isStopRequested()) break;

                if (scope == "all-tools")
                {
                    var names = DefaultMockTools
                        .Where(n => string.IsNullOrWhiteSpace(spec.Filter) || n.IndexOf(spec.Filter, StringComparison.OrdinalIgnoreCase) >= 0)
                        .ToList();
                    if (spec.Limit > 0 && names.Count > spec.Limit) names = names.Take(spec.Limit).ToList();

                    foreach (var toolType in names)
                    {
                        if (isStopRequested()) break;
                        itemIdx++;
                        var item = await RunOneMockWindowAsync(
                            itemIdx, pass, "NewTool", toolType, toolType, "", 0,
                            runs: 1, tabCount: 3, records: new[] { "InputImage", "LastRun.Output" },
                            spec, owner, onProgress);
                        onItemCompleted(item);
                    }
                }
                else
                {
                    var projNames = scope == "examples" || scope == "folder"
                        ? new[] { "MockDemo_Blob.tolb", "MockDemo_Align.tolb" }
                        : new[] { string.IsNullOrWhiteSpace(spec.ProjectPath) ? "MockProject.tolb" : System.IO.Path.GetFileName(spec.ProjectPath) };

                    var filtered = projNames
                        .Where(n => string.IsNullOrWhiteSpace(spec.Filter) || n.IndexOf(spec.Filter, StringComparison.OrdinalIgnoreCase) >= 0)
                        .ToList();
                    if (spec.Limit > 0 && filtered.Count > spec.Limit) filtered = filtered.Take(spec.Limit).ToList();

                    foreach (var proj in filtered)
                    {
                        if (isStopRequested()) break;
                        itemIdx++;
                        var projItem = await RunOneMockWindowAsync(
                            itemIdx, pass, "Project", proj, "InsToolBlock", "", 0,
                            runs: Math.Max(1, spec.RunsPerWindow), tabCount: 2,
                            records: new[] { "InputImage", "LastRun.RootRecord" },
                            spec, owner, onProgress);
                        onItemCompleted(projItem);

                        if (spec.TraverseChildren)
                        {
                            foreach (var ch in DefaultMockChildren)
                            {
                                if (isStopRequested()) break;
                                itemIdx++;
                                var chItem = await RunOneMockWindowAsync(
                                    itemIdx, pass, "ChildTool", ch.Name, ch.Type, proj, 1,
                                    runs: 1, tabCount: ch.Tabs, records: ch.Records,
                                    spec, owner, onProgress);
                                onItemCompleted(chItem);
                            }
                        }
                    }
                }
            }
        }

        private static async Task<EditorSweepItemResult> RunOneMockWindowAsync(
            int index, int passIndex, string kind, string name, string toolType, string parentPath, int depth,
            int runs, int tabCount, string[] records, EditorSweepSpec spec, Window owner, Action<string> onProgress)
        {
            onProgress($"[Pass {passIndex}] {kind}: {name}");
            var snap0 = SweepHostWindow.CaptureSelfCounters();
            var sw = Stopwatch.StartNew();

            var res = new EditorSweepItemResult
            {
                Index = index,
                PassIndex = passIndex,
                Kind = kind,
                Name = name,
                ToolType = toolType,
                ParentPath = parentPath,
                Depth = depth,
                ParamTabsTotal = tabCount,
                RecordsTotal = records.Length,
                PrivateBytesBefore = snap0.PrivateBytes,
                GdiBefore = snap0.Gdi,
                UserBefore = snap0.User,
                HandlesBefore = snap0.Handles,
                TimestampUtc = DateTime.UtcNow.ToString("o")
            };

            MockToolEditorWindow win = null;
            try
            {
                win = new MockToolEditorWindow(name, tabCount, records, owner);
                win.Show();
                await WaitIdleAsync(Math.Min(spec.IdleDelayMs, 60));

                for (int r = 0; r < runs; r++)
                {
                    win.ExecMockRun();
                    res.RunsExecuted++;
                    res.RunsAccepted++;
                    await WaitIdleAsync(15);
                }

                for (int ri = 0; ri < records.Length; ri++)
                {
                    win.RecordCombo.SelectedIndex = ri;
                    res.RecordsVisited++;
                    await WaitIdleAsync(Math.Min(spec.RecordDelayMs, 50));
                }

                for (int ti = 0; ti < tabCount; ti++)
                {
                    win.ParamTabs.SelectedIndex = ti;
                    res.ParamTabsVisited++;
                    await WaitIdleAsync(Math.Min(spec.TabDelayMs, 50));
                }

                // Optional fault injection for verify-mock Case 11
                if (spec.MockLeakGdiPerTool > 0)
                {
                    for (int g = 0; g < spec.MockLeakGdiPerTool; g++)
                    {
                        IntPtr h = CreateSolidBrush((uint)(0x00102030 + index * 17 + g));
                        if (h != IntPtr.Zero) _leakedGdiHandles.Add(h);
                    }
                }
                if (spec.MockLeakEditorWindow)
                {
                    _leakedWindows.Add(win);
                }

                if (!string.IsNullOrWhiteSpace(spec.MockFailToolName) &&
                    (name.IndexOf(spec.MockFailToolName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                     toolType.IndexOf(spec.MockFailToolName, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    res.Passed = false;
                    res.LastRunResult = "Error";
                    res.Error = $"Mock 注入故障：工具 {name} 编辑器执行失败";
                }
                else
                {
                    res.Passed = true;
                    res.LastRunResult = "Accept";
                }
            }
            catch (Exception ex)
            {
                res.Passed = false;
                res.Error = ex.Message;
            }
            finally
            {
                try { win?.Close(); } catch { }
                await WaitIdleAsync(20);
                if (spec.ForceGcBetweenItems) SweepHostWindow.ForceFullCompactGc();
                sw.Stop();
                var snap1 = SweepHostWindow.CaptureSelfCounters();
                res.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                res.PrivateBytesAfter = snap1.PrivateBytes;
                res.GdiAfter = snap1.Gdi;
                res.UserAfter = snap1.User;
                res.HandlesAfter = snap1.Handles;
            }

            return res;
        }

        private static async Task WaitIdleAsync(int delayMs)
        {
            await Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (delayMs > 0) await Task.Delay(delayMs);
        }
    }
}
