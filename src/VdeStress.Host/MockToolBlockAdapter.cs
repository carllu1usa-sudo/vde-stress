using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using VdeStress.Common;

namespace VdeStress.Host
{
    internal static class MockNativeInterop
    {
        private const string DllName = "VdeStress.MockNative.dll";

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        public static extern void Native_AllocateToolBlockWorkingSet(UIntPtr bytes);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        public static extern void Native_FreeToolBlockWorkingSet();

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        public static extern UIntPtr Native_LeakHeapBytes(UIntPtr bytes, int blockCount);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        public static extern UIntPtr Native_LeakVirtualAllocBytes(UIntPtr bytes);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        public static extern int Native_LeakHandles(int count);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        public static extern double Native_CleanWorkCycle(int workMs, UIntPtr scratchBytes);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        public static extern void Native_TriggerAccessViolation();

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        public static extern void Native_HangForever();
    }

    public sealed class MockLeakHolder
    {
        public readonly List<byte[]> RetainedBuffers = new List<byte[]>();
    }

    public sealed class MockToolBlockAdapter : IToolBlockAdapter
    {
        // Intentional static root so ClrMD GC Root BFS discovers an unmistakable root path
        public static readonly MockLeakHolder GlobalManagedLeakStore = new MockLeakHolder();

        private sealed class MockTool
        {
            public int Index; // 1-based
            public string Path;
            public string Name;
            public string TypeName;
            public bool Disabled;
            public string UpstreamPath;
            public string LastStatus = "Accept";
            public double LastOutput;
        }

        private StressConfig _config;
        private List<MockTool> _tools = new List<MockTool>();
        private ToolTimelineLedger _ledger;
        private bool _disposed;

        public string TargetKind => "mock";
        public string EngineVersion => "MockVdeEngine 1.2.0";
        public List<string> LoadedAssemblies => new List<string> { "VdeStress.MockNative.dll (x64 C++)" };
        public bool ToolCallbacksSupported => _config?.Mock?.EnableToolCallbacks ?? true;

        private void BuildToolTree(MockScenarioOptions opt)
        {
            _tools = new List<MockTool>();
            int count = Math.Max(4, opt.ToolCount);
            string[] names =
            {
                "ImageAcquire_01", "PreFilter_02", "Calibrate_03", "EdgeFind_04",
                "BlobMeasure_05", "PatternMatch_06", "ColorSeg_07", "LineFit_08",
                "CircleFit_09", "Caliper_10", "Sharpness_11", "Fixture_12",
                "DeepSegment_13", "DefectClassify_14", "GeometryCheck_15", "SummaryGate_16"
            };
            string[] types =
            {
                "MockImageFileTool", "MockImageFilterTool", "MockCalibTool", "MockEdgeTool",
                "MockBlobTool", "MockPatternTool", "MockColorTool", "MockLineTool",
                "MockCircleTool", "MockCaliperTool", "MockSharpnessTool", "MockFixtureTool",
                "MockDeepSegTool", "MockClassifierTool", "MockGeometryTool", "MockSummaryTool"
            };

            for (int i = 1; i <= count; i++)
            {
                string name = i <= names.Length ? names[i - 1] : $"ExtraTool_{i:D2}";
                string type = i <= types.Length ? types[i - 1] : "MockAlgoTool";
                string group = i <= 3 ? "Preprocess" : (i <= 12 ? "Vision2D" : "Inspection");
                string path = $"MockRoot/{group}/{name}";
                string upstream = "";
                if (i == 2) upstream = "MockRoot/Preprocess/ImageAcquire_01";
                else if (i == 3) upstream = "MockRoot/Preprocess/PreFilter_02";
                else if (i >= 4 && i <= count) upstream = "MockRoot/Preprocess/ImageAcquire_01";

                _tools.Add(new MockTool
                {
                    Index = i,
                    Path = path,
                    Name = name,
                    TypeName = type,
                    UpstreamPath = upstream
                });
            }
        }

        public void InitializeAndLoad(StressConfig config, string workingProjectPath)
        {
            _config = config;
            BuildToolTree(config.Mock ?? new MockScenarioOptions());
            ApplyDisabledTools(config.DisabledToolPaths);

            // Allocate ToolBlock-lifecycle native working memory (freed on Dispose)
            long tbBytes = config.Mock?.ToolBlockWorkingSetBytes ?? 0;
            if (tbBytes > 0)
            {
                MockNativeInterop.Native_AllocateToolBlockWorkingSet((UIntPtr)(ulong)tbBytes);
            }
            if (config.Mock?.LeakBytesPerLoad > 0)
                MockNativeInterop.Native_LeakHeapBytes((UIntPtr)(ulong)config.Mock.LeakBytesPerLoad, 4);
            _disposed = false; // the same adapter may load again
        }

        public PreflightReport InspectProject(StressConfig config, string projectPath)
        {
            _config = config;
            BuildToolTree(config.Mock ?? new MockScenarioOptions());

            var rep = new PreflightReport
            {
                TimestampUtc = DateTime.UtcNow.ToString("o"),
                Passed = true,
                TargetKind = "mock",
                ProjectPath = projectPath ?? "mock://synthetic-toolblock",
                VdeRoot = "mock://builtin",
                VdeVersion = EngineVersion,
                TotalNodes = _tools.Count + 4, // root + 3 sub-blocks + leaf tools
                BlockNodes = 4,
                LeafNodes = _tools.Count,
                DisabledNodes = _tools.Count(t => t.Disabled),
                TrackableScalars = _tools.Count + 2
            };

            foreach (var t in _tools)
            {
                var node = new ToolNodeInfo
                {
                    Path = t.Path,
                    Name = t.Name,
                    TypeName = t.TypeName,
                    IsBlock = false,
                    Disabled = t.Disabled,
                    Depth = 2,
                    InputTerminals = string.IsNullOrEmpty(t.UpstreamPath) ? new List<string>() : new List<string> { "InputImage" },
                    OutputTerminals = new List<string> { "Score", "Area" },
                    UpstreamTools = string.IsNullOrEmpty(t.UpstreamPath) ? new List<string>() : new List<string> { t.UpstreamPath }
                };
                rep.Tools.Add(node);
                if (!string.IsNullOrEmpty(t.UpstreamPath))
                {
                    rep.Dependencies.Add(new ToolDependencyEdge
                    {
                        FromTool = t.UpstreamPath,
                        FromTerminal = "OutputImage",
                        ToTool = t.Path,
                        ToTerminal = "InputImage"
                    });
                }
            }
            return rep;
        }

        public void ApplyDisabledTools(IEnumerable<string> disabledToolPaths)
        {
            var set = new HashSet<string>(disabledToolPaths ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var t in _tools)
            {
                if (set.Contains(t.Path) || set.Contains(t.Name)) t.Disabled = true;
            }
        }

        public void EnablePerToolTimeline(ToolTimelineLedger ledger)
        {
            _ledger = ToolCallbacksSupported ? ledger : null;
        }

        private static ToolProbe Probe() => new ToolProbe
        {
            PrivateBytes = ReadSelfPrivateBytes(),
            ManagedBytes = GC.GetTotalMemory(false),
            Handles = ReadSelfHandleCount(),
            Qpc = Win32Native.GetQpcTicks()
        };

        private static readonly IntPtr CurrentProcessPseudoHandle = new IntPtr(-1);

        private static long ReadSelfPrivateBytes()
        {
            if (Win32Native.GetProcessMemoryInfo(CurrentProcessPseudoHandle, out var pmc, (uint)Marshal.SizeOf(typeof(Win32Native.PROCESS_MEMORY_COUNTERS_EX))))
                return (long)pmc.PrivateUsage.ToUInt64();
            return 0;
        }

        private static int ReadSelfHandleCount()
        {
            if (Win32Native.GetProcessHandleCount(CurrentProcessPseudoHandle, out uint cnt)) return (int)cnt;
            return 0;
        }

        public bool ReadAllOutputs { get; set; }

        private double _shift;

        /// <summary>One input only: a "picture" is a text file with a number that moves every score.</summary>
        public void SetInput(string target, string value, bool isFile)
        {
            if (target != "MockRoot/Preprocess/ImageAcquire_01.FileName") throw new InvalidDataException($"工程里没有这个输入：{target}");
            if (!double.TryParse(isFile ? File.ReadAllText(value).Trim() : value, NumberStyles.Float, CultureInfo.InvariantCulture, out _shift))
                throw new InvalidDataException("模拟图像里要写一个数字：" + value);
        }

        public void ResetInputs() => _shift = 0;

        public ToolRunCapture ExecuteOnce(int seq, bool extractOutputs)
        {
            var opt = _config.Mock ?? new MockScenarioOptions();
            var cap = new ToolRunCapture
            {
                RootStatus = "Accept",
                Outcome = "OK",
                NodesTotal = _tools.Count
            };

            _ledger?.BeginRun(seq);
            cap.QpcRunStart = Win32Native.GetQpcTicks();

            // Simulate native crash or hang if configured
            if (opt.CrashAtIteration > 0 && seq == opt.CrashAtIteration)
            {
                MockNativeInterop.Native_TriggerAccessViolation();
            }
            if (opt.HangAtIteration > 0 && seq == opt.HangAtIteration)
            {
                MockNativeInterop.Native_HangForever();
            }

            // Determine per-tool delay for slow-state simulation
            int extraMs = 0;
            if (opt.SlowStartIteration > 0 && seq >= opt.SlowStartIteration && (opt.SlowEndIteration <= 0 || seq <= opt.SlowEndIteration))
            {
                extraMs = opt.SlowExtraMs;
            }

            var producedOutputs = new HashSet<string>(StringComparer.Ordinal);
            int perToolWorkMs = Math.Max(0, opt.BaseWorkMs / Math.Max(1, _tools.Count));

            foreach (var tool in _tools)
            {
                if (tool.Disabled)
                {
                    tool.LastStatus = "Disabled";
                    cap.NodeStatuses[tool.Path] = "Disabled";
                    continue;
                }

                // Enforce realistic upstream dependency: if upstream did not produce output, tool fails cleanly without executing body
                if (!string.IsNullOrEmpty(tool.UpstreamPath) && !producedOutputs.Contains(tool.UpstreamPath))
                {
                    tool.LastStatus = "Error_MissingUpstream";
                    cap.NodeStatuses[tool.Path] = tool.LastStatus;
                    cap.NodesNonAccept++;
                    cap.Outcome = "ToolException";
                    cap.RootStatus = "Error";
                    cap.Error = $"Tool {tool.Path} missing upstream input from {tool.UpstreamPath}";
                    continue;
                }

                long toolQStart = Win32Native.GetQpcTicks();
                _ledger?.Begin(tool, tool.Path, tool.TypeName, (int)Win32Native.GetCurrentThreadId(), Probe());

                // Clean scratch work (native malloc + free)
                int work = perToolWorkMs + (tool.Index == 1 ? extraMs : 0);
                double val = MockNativeInterop.Native_CleanWorkCycle(work, (UIntPtr)(64 * 1024));

                // Check leak injections mapped to this tool (or tool #1 if index <= 0)
                int mgdTarget = opt.ManagedLeakToolIndex > 0 ? opt.ManagedLeakToolIndex : 1;
                if (opt.ManagedLeakBytesPerRun > 0 && tool.Index == mgdTarget)
                {
                    byte[] buf = new byte[opt.ManagedLeakBytesPerRun];
                    for (int k = 0; k < buf.Length; k += 4096) buf[k] = (byte)(seq & 0xFF);
                    GlobalManagedLeakStore.RetainedBuffers.Add(buf);
                }

                int heapTarget = opt.NativeHeapLeakToolIndex > 0 ? opt.NativeHeapLeakToolIndex : 1;
                if (opt.NativeHeapLeakBytesPerRun > 0 && tool.Index == heapTarget)
                {
                    MockNativeInterop.Native_LeakHeapBytes((UIntPtr)(ulong)opt.NativeHeapLeakBytesPerRun, opt.NativeHeapLeakBlocksPerRun);
                }

                int vaTarget = opt.NativeVirtualAllocToolIndex > 0 ? opt.NativeVirtualAllocToolIndex : 1;
                if (opt.NativeVirtualAllocBytesPerRun > 0 && tool.Index == vaTarget)
                {
                    MockNativeInterop.Native_LeakVirtualAllocBytes((UIntPtr)(ulong)opt.NativeVirtualAllocBytesPerRun);
                }

                int hndTarget = opt.HandleLeakToolIndex > 0 ? opt.HandleLeakToolIndex : 1;
                if (opt.HandleLeakPerRun > 0 && tool.Index == hndTarget)
                {
                    MockNativeInterop.Native_LeakHandles(opt.HandleLeakPerRun);
                }

                _ledger?.End(tool, Probe());
                double toolMs = (Win32Native.GetQpcTicks() - toolQStart) * 1000.0 / Math.Max(1, Win32Native.GetQpcFrequency());
                cap.NodeTimings.Add(new ToolNodeTiming
                {
                    ToolPath = tool.Path,
                    ToolType = tool.TypeName,
                    IsBlock = false,
                    TotalMs = toolMs,
                    ProcessingMs = toolMs
                });

                producedOutputs.Add(tool.Path);
                tool.LastStatus = "Accept";
                tool.LastOutput = 100.0 + tool.Index * 1.25 + _shift;
                if (tool.Index == 5 && opt.DriftAtIteration > 0 && seq >= opt.DriftAtIteration)
                {
                    tool.LastOutput += opt.DriftDelta;
                }

                cap.NodeStatuses[tool.Path] = tool.LastStatus;
                if (extractOutputs)
                {
                    string key = tool.Path + ".Score";
                    cap.ScalarValues[key] = tool.LastOutput.ToString("G17", CultureInfo.InvariantCulture);
                    cap.ScalarNumerics[key] = tool.LastOutput;
                }
            }

            cap.QpcRunEnd = Win32Native.GetQpcTicks();

            if (cap.Outcome == "OK" && opt.RejectEveryN > 0 && (seq % opt.RejectEveryN) == 0)
            {
                cap.RootStatus = "Reject";
                cap.Outcome = "Reject";
                cap.Message = "Simulated defective part reject";
            }

            if (extractOutputs)
            {
                cap.ScalarValues["MockRoot.TotalPassedTools"] = producedOutputs.Count.ToString(CultureInfo.InvariantCulture);
                cap.ScalarNumerics["MockRoot.TotalPassedTools"] = producedOutputs.Count;
                cap.UncheckedNonScalarOutputs.Add("MockRoot/Preprocess/ImageAcquire_01.OutputImage (MockImage)");
            }

            return cap;
        }

        public object CreateLastRunRecord() => null;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                MockNativeInterop.Native_FreeToolBlockWorkingSet();
            }
        }

        public void ReleaseAllReferences()
        {
            _tools = null;
        }
    }
}
