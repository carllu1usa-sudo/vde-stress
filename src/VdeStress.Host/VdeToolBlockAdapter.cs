using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using VdeStress.Common;

namespace VdeStress.Host
{
    public sealed class VdeToolBlockAdapter : IToolBlockAdapter
    {
        private string _vdeRoot = "";
        private string _vdeVersion = "";
        private bool _strictChildExceptionWhenAccept;
        private Assembly _tbAsm;
        private Type _tbType;
        private object _rootBlock;
        private readonly List<string> _loadedAssemblies = new List<string>();
        private readonly Dictionary<object, string> _toolToPath = new Dictionary<object, string>();
        private readonly Dictionary<object, string> _toolToType = new Dictionary<object, string>();
        private readonly Dictionary<string, object> _pathToTool = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private readonly List<(object Tool, string Path, string TypeName)> _orderedNodes = new List<(object, string, string)>();

        // Per-tool timeline tracking
        private bool _timelineEnabled;
        private int _currentSeq;
        private Action<PerToolDeltaRecord> _onToolFinished;
        private readonly Dictionary<object, (long QpcStart, long PrivBefore, long MgdBefore, int HndBefore, int Tid)> _activeToolStarts
            = new Dictionary<object, (long, long, long, int, int)>();
        private bool _eventsHooked;
        private readonly List<(object Tool, EventInfo Ev, Delegate Handler)> _hookedHandlers = new List<(object, EventInfo, Delegate)>();

        public string TargetKind => "vde";
        public string EngineVersion => _vdeVersion;
        public List<string> LoadedAssemblies => _loadedAssemblies;
        public bool ToolCallbacksSupported => true;

        private void EnsureSdkLoaded(string vdeRoot)
        {
            if (_tbType != null) return;
            _vdeRoot = string.IsNullOrWhiteSpace(vdeRoot)
                ? (Environment.GetEnvironmentVariable("INSWORKS_VDEROOT") ?? "")
                : vdeRoot;

            if (string.IsNullOrWhiteSpace(_vdeRoot) || !Directory.Exists(_vdeRoot))
                throw new DirectoryNotFoundException("未找到 VDE 安装目录，请配置 VdeRoot 或环境变量 INSWORKS_VDEROOT。");

            string refDir = Path.Combine(_vdeRoot, "ReferencedAssemblies");
            string currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            if (!currentPath.Contains(_vdeRoot))
            {
                Environment.SetEnvironmentVariable("PATH", $"{_vdeRoot};{refDir};{currentPath}");
            }
            Win32Native.SetDllDirectory(_vdeRoot);

            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                string dllName = new AssemblyName(e.Name).Name + ".dll";
                foreach (var dir in new[] { _vdeRoot, refDir })
                {
                    string candidate = Path.Combine(dir, dllName);
                    if (File.Exists(candidate))
                    {
                        var asm = Assembly.LoadFrom(candidate);
                        lock (_loadedAssemblies)
                        {
                            if (!_loadedAssemblies.Contains(dllName)) _loadedAssemblies.Add(dllName);
                        }
                        return asm;
                    }
                }
                return null;
            };

            string tbDll = Path.Combine(refDir, "Insnex.Vision2D.ToolBlock.dll");
            if (!File.Exists(tbDll))
                throw new FileNotFoundException("未找到 Insnex.Vision2D.ToolBlock.dll", tbDll);

            var fvi = FileVersionInfo.GetVersionInfo(tbDll);
            _vdeVersion = $"{fvi.ProductName} {fvi.FileVersion}".Trim();
            _tbAsm = Assembly.LoadFrom(tbDll);
            _tbType = _tbAsm.GetType("Insnex.Vision2D.ToolBlock.InsToolBlock", throwOnError: true);
            _loadedAssemblies.Add("Insnex.Vision2D.ToolBlock.dll");
        }

        public void InitializeAndLoad(StressConfig config, string workingProjectPath)
        {
            _strictChildExceptionWhenAccept = config.StrictChildExceptionWhenAccept;
            EnsureSdkLoaded(config.VdeRoot);
            if (!File.Exists(workingProjectPath))
                throw new FileNotFoundException("工程副本不存在", workingProjectPath);

            object tb = Activator.CreateInstance(_tbType);
            MethodInfo loadFromFile = _tbType.GetMethod("LoadFromFile", new[] { typeof(string) });
            if (loadFromFile != null)
            {
                loadFromFile.Invoke(tb, new object[] { workingProjectPath });
            }
            else
            {
                MethodInfo loadFrom = _tbType.GetMethod("LoadFrom", new[] { typeof(string) });
                tb = loadFrom.Invoke(tb, new object[] { workingProjectPath });
            }

            _rootBlock = tb;
            IndexToolTree();
            ApplyDisabledTools(config.DisabledToolPaths);
        }

        private void IndexToolTree()
        {
            _toolToPath.Clear();
            _toolToType.Clear();
            _pathToTool.Clear();
            _orderedNodes.Clear();
            if (_rootBlock == null) return;
            string rootName = GetPropString(_rootBlock, "Name");
            if (string.IsNullOrEmpty(rootName)) rootName = "Root";
            Traverse(_rootBlock, rootName);
        }

        private void Traverse(object tool, string path)
        {
            if (tool == null || _toolToPath.ContainsKey(tool)) return;
            _toolToPath[tool] = path;
            _toolToType[tool] = tool.GetType().Name;
            _pathToTool[path] = tool;
            _orderedNodes.Add((tool, path, tool.GetType().Name));

            if (_tbType.IsInstanceOfType(tool))
            {
                var toolsObj = GetProp(tool, "Tools") as IEnumerable;
                if (toolsObj != null)
                {
                    int idx = 0;
                    foreach (var child in toolsObj)
                    {
                        if (child == null) continue;
                        idx++;
                        string childName = GetPropString(child, "Name");
                        if (string.IsNullOrEmpty(childName)) childName = $"Tool_{idx}";
                        Traverse(child, path + "/" + childName);
                    }
                }
            }
        }

        public PreflightReport InspectProject(StressConfig config, string projectPath)
        {
            InitializeAndLoad(config, projectPath);
            var rep = new PreflightReport
            {
                TimestampUtc = DateTime.UtcNow.ToString("o"),
                Passed = true,
                TargetKind = "vde",
                ProjectPath = projectPath,
                ProjectSizeBytes = new FileInfo(projectPath).Length,
                ProjectSha256 = Utilities.ComputeFileSha256(projectPath),
                VdeRoot = _vdeRoot,
                VdeVersion = _vdeVersion
            };

            string masterDir = Path.GetDirectoryName(Path.GetFullPath(config.ProjectPath ?? projectPath)) ?? "";
            int scalars = 0;

            foreach (var item in _orderedNodes)
            {
                bool isBlock = _tbType.IsInstanceOfType(item.Tool);
                bool disabled = GetPropBool(item.Tool, "Disabled");
                int depth = item.Path.Count(c => c == '/');

                rep.TotalNodes++;
                if (isBlock) rep.BlockNodes++; else rep.LeafNodes++;
                if (disabled) rep.DisabledNodes++;

                var nodeInfo = new ToolNodeInfo
                {
                    Path = item.Path,
                    Name = GetPropString(item.Tool, "Name"),
                    TypeName = item.TypeName,
                    IsBlock = isBlock,
                    Disabled = disabled,
                    Depth = depth
                };

                // Inspect Inputs & dependency links
                var inputs = GetProp(item.Tool, "Inputs") as IEnumerable;
                if (inputs != null)
                {
                    foreach (var term in inputs)
                    {
                        if (term == null) continue;
                        string tName = GetPropString(term, "Name");
                        nodeInfo.InputTerminals.Add(tName);
                        try
                        {
                            object fromLink = GetProp(term, "FromLink");
                            if (fromLink != null)
                            {
                                object container = GetProp(fromLink, "Container");
                                object srcTool = container != null ? GetProp(container, "Parent") : null;
                                if (srcTool != null && _toolToPath.TryGetValue(srcTool, out string srcPath) && srcPath != item.Path)
                                {
                                    if (!nodeInfo.UpstreamTools.Contains(srcPath))
                                        nodeInfo.UpstreamTools.Add(srcPath);
                                    rep.Dependencies.Add(new ToolDependencyEdge
                                    {
                                        FromTool = srcPath,
                                        FromTerminal = GetPropString(fromLink, "Name"),
                                        ToTool = item.Path,
                                        ToTerminal = tName
                                    });
                                }
                            }
                        }
                        catch { }
                    }
                }

                // Inspect Outputs & scalar count
                var outputs = GetProp(item.Tool, "Outputs") as IEnumerable;
                if (outputs != null)
                {
                    foreach (var term in outputs)
                    {
                        if (term == null) continue;
                        string tName = GetPropString(term, "Name");
                        nodeInfo.OutputTerminals.Add(tName);
                        object val = SafeGetProp(term, "Value");
                        Type valType = SafeGetProp(term, "ValueType") as Type;
                        if (val != null && Utilities.IsScalarValue(val, out _, out _))
                            scalars++;
                        else if (valType != null && (valType.IsPrimitive || valType.IsEnum || valType == typeof(string) || valType == typeof(decimal)))
                            scalars++;
                    }
                }

                rep.Tools.Add(nodeInfo);

                // Side-effect detection (FR-PRE-03)
                DetectSideEffects(item.Tool, item.Path, item.TypeName, masterDir, rep.SideEffects);
            }

            rep.TrackableScalars = scalars;

            if (rep.SideEffects.Count > 0 && !config.AllowSideEffects)
            {
                rep.Warnings.Add($"预检发现 {rep.SideEffects.Count} 项潜在外部副作用（写文件/通信/脚本/硬件采集）。如确认安全请传入 --allow-side-effects 放行。");
            }

            return rep;
        }

        private static void DetectSideEffects(object tool, string path, string typeName, string masterDir, List<SideEffectFinding> findings)
        {
            string low = typeName.ToLowerInvariant();
            if (low.Contains("save") || low.Contains("write") || low.Contains("export"))
            {
                findings.Add(new SideEffectFinding
                {
                    ToolPath = path,
                    ToolType = typeName,
                    Category = "FileWrite",
                    Detail = "工具类型包含文件写入/保存能力，长跑可能产生大量磁盘写入。"
                });
            }
            if (low.Contains("acqfifo") || low.Contains("camera") || low.Contains("grabber"))
            {
                findings.Add(new SideEffectFinding
                {
                    ToolPath = path,
                    ToolType = typeName,
                    Category = "CameraHardware",
                    Detail = "检测到硬件相机采集工具，脱离真实产线可能超时或阻塞。"
                });
            }
            if (low.Contains("tcp") || low.Contains("socket") || low.Contains("serial") || low.Contains("modbus") || low.Contains("plc") || low.Contains("comm"))
            {
                findings.Add(new SideEffectFinding
                {
                    ToolPath = path,
                    ToolType = typeName,
                    Category = "Communication",
                    Detail = "检测到外部通信工具，连续压测可能向外部设备发送报文。"
                });
            }

            // Check Script / PyScript presence on ToolBlock
            object script = SafeGetProp(tool, "Script");
            if (script != null)
            {
                string code = SafeGetProp(script, "SourceCode") as string ?? SafeGetProp(script, "Code") as string ?? "";
                if (!string.IsNullOrWhiteSpace(code) && (code.Contains("File.Write") || code.Contains("Save(") || code.Contains("StreamWriter")))
                {
                    findings.Add(new SideEffectFinding
                    {
                        ToolPath = path,
                        ToolType = typeName,
                        Category = "Script",
                        Detail = "内嵌脚本中检测到文件写入/保存调用。"
                    });
                }
            }

            // Check FileLocation pointing to master directory
            string fileLoc = SafeGetProp(tool, "FileLocation") as string;
            if (!string.IsNullOrWhiteSpace(fileLoc) && !string.IsNullOrWhiteSpace(masterDir) &&
                Path.IsPathRooted(fileLoc) && fileLoc.StartsWith(masterDir, StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new SideEffectFinding
                {
                    ToolPath = path,
                    ToolType = typeName,
                    Category = "AbsolutePath",
                    Detail = $"工具引用了母本目录绝对路径: {fileLoc}"
                });
            }
        }

        public void ApplyDisabledTools(IEnumerable<string> disabledToolPaths)
        {
            if (disabledToolPaths == null) return;
            var set = new HashSet<string>(disabledToolPaths, StringComparer.OrdinalIgnoreCase);
            if (set.Count == 0) return;
            foreach (var item in _orderedNodes)
            {
                if (item.Tool == _rootBlock) continue;
                // Only ever switch tools OFF. Writing Disabled=false here would silently re-enable tools that the
                // engineer disabled on purpose in the master project (possibly camera / IO / file-writing tools).
                if (set.Contains(item.Path) || set.Contains(GetPropString(item.Tool, "Name")))
                    SetPropBool(item.Tool, "Disabled", true);
            }
        }

        // Named instance handlers required by InsToolBase's SmartWeakEvent (anonymous closures are rejected!)
        private void OnChildToolRunning(object sender, EventArgs e)
        {
            if (!_timelineEnabled || sender == null) return;
            _activeToolStarts[sender] = (
                Win32Native.GetQpcTicks(),
                ReadSelfPrivateBytes(),
                GC.GetTotalMemory(false),
                ReadSelfHandleCount(),
                (int)Win32Native.GetCurrentThreadId());
        }

        private void OnChildToolRan(object sender, EventArgs e)
        {
            if (!_timelineEnabled || sender == null || _onToolFinished == null) return;
            if (_activeToolStarts.TryGetValue(sender, out var st))
            {
                _activeToolStarts.Remove(sender);
                long qEnd = Win32Native.GetQpcTicks();
                long freq = Win32Native.GetQpcFrequency();
                _toolToPath.TryGetValue(sender, out string path);
                _toolToType.TryGetValue(sender, out string typeName);
                _onToolFinished(new PerToolDeltaRecord
                {
                    Seq = _currentSeq,
                    ToolPath = path ?? sender.GetType().Name,
                    ToolType = typeName ?? sender.GetType().Name,
                    ThreadId = st.Tid,
                    QpcStart = st.QpcStart,
                    QpcEnd = qEnd,
                    ElapsedMs = (qEnd - st.QpcStart) * 1000.0 / Math.Max(1, freq),
                    PrivateBytesDelta = ReadSelfPrivateBytes() - st.PrivBefore,
                    ManagedBytesDelta = GC.GetTotalMemory(false) - st.MgdBefore,
                    HandleDelta = ReadSelfHandleCount() - st.HndBefore
                });
            }
        }

        public void EnablePerToolTimeline(bool enable, Action<PerToolDeltaRecord> onToolFinished)
        {
            _timelineEnabled = enable;
            _onToolFinished = onToolFinished;
            if (!enable || _eventsHooked) return;

            EventHandler runningHandler = new EventHandler(OnChildToolRunning);
            EventHandler ranHandler = new EventHandler(OnChildToolRan);

            foreach (var item in _orderedNodes)
            {
                if (item.Tool == _rootBlock) continue;
                var evRunning = item.Tool.GetType().GetEvent("Running", BindingFlags.Public | BindingFlags.Instance);
                var evRan = item.Tool.GetType().GetEvent("Ran", BindingFlags.Public | BindingFlags.Instance);
                if (evRunning != null && evRan != null)
                {
                    evRunning.AddEventHandler(item.Tool, runningHandler);
                    evRan.AddEventHandler(item.Tool, ranHandler);
                    _hookedHandlers.Add((item.Tool, evRunning, runningHandler));
                    _hookedHandlers.Add((item.Tool, evRan, ranHandler));
                }
            }
            _eventsHooked = true;
        }

        public ToolRunCapture ExecuteOnce(int seq, bool extractOutputs)
        {
            _currentSeq = seq;
            var cap = new ToolRunCapture
            {
                NodesTotal = _orderedNodes.Count
            };

            try
            {
                MethodInfo runMeth = _tbType.GetMethod("Run", Type.EmptyTypes);
                runMeth.Invoke(_rootBlock, null);
            }
            catch (TargetInvocationException tie)
            {
                var inner = tie.InnerException ?? tie;
                cap.Outcome = "RootException";
                cap.RootStatus = "Exception";
                cap.Error = $"{inner.GetType().Name}: {inner.Message}";
                return cap;
            }
            catch (Exception ex)
            {
                cap.Outcome = "RootException";
                cap.RootStatus = "Exception";
                cap.Error = $"{ex.GetType().Name}: {ex.Message}";
                return cap;
            }

            // Read root RunStatus
            object rootRs = SafeGetProp(_rootBlock, "RunStatus");
            string rootResult = rootRs != null ? (SafeGetProp(rootRs, "Result")?.ToString() ?? "Unknown") : "Unknown";
            string rootMsg = rootRs != null ? (SafeGetProp(rootRs, "Message")?.ToString() ?? "") : "";
            Exception rootEx = rootRs != null ? SafeGetProp(rootRs, "Exception") as Exception : null;

            cap.RootStatus = rootResult;
            cap.Message = rootMsg;
            if (rootEx != null)
            {
                cap.Outcome = "RootException";
                cap.Error = $"{rootEx.GetType().Name}: {rootEx.Message}";
            }
            else if (rootResult.Equals("Accept", StringComparison.OrdinalIgnoreCase))
            {
                cap.Outcome = "OK";
            }
            else if (rootResult.Equals("Reject", StringComparison.OrdinalIgnoreCase) || rootResult.Equals("Warning", StringComparison.OrdinalIgnoreCase))
            {
                cap.Outcome = "Reject";
            }
            else
            {
                cap.Outcome = "ToolException";
            }

            // Traverse nodes for status & scalar outputs
            bool anyHardToolError = false;
            bool anyAcceptChildException = false;
            foreach (var item in _orderedNodes)
            {
                bool disabled = GetPropBool(item.Tool, "Disabled");
                string stStr;
                if (disabled)
                {
                    stStr = "Disabled";
                }
                else
                {
                    object rs = SafeGetProp(item.Tool, "RunStatus");
                    stStr = rs != null ? (SafeGetProp(rs, "Result")?.ToString() ?? "Unknown") : "Unknown";
                    bool isAccept = stStr.Equals("Accept", StringComparison.OrdinalIgnoreCase);
                    if (!isAccept)
                    {
                        cap.NodesNonAccept++;
                        if (stStr.Equals("Error", StringComparison.OrdinalIgnoreCase))
                            anyHardToolError = true;
                    }
                    if (rs != null && SafeGetProp(rs, "Exception") is Exception tex)
                    {
                        if (!isAccept) anyHardToolError = true;
                        else anyAcceptChildException = true;
                        if (string.IsNullOrEmpty(cap.Error))
                            cap.Error = $"{item.Path}: {tex.GetType().Name}: {tex.Message}";
                    }
                }
                cap.NodeStatuses[item.Path] = stStr;

                if (extractOutputs && !disabled)
                {
                    var outputs = SafeGetProp(item.Tool, "Outputs") as IEnumerable;
                    if (outputs != null)
                    {
                        foreach (var term in outputs)
                        {
                            if (term == null) continue;
                            string tName = GetPropString(term, "Name");
                            string fullKey = item.Path + "." + tName;
                            object val = SafeGetProp(term, "Value");
                            if (val == null) continue;

                            if (Utilities.IsScalarValue(val, out string norm, out double? num))
                            {
                                cap.ScalarValues[fullKey] = norm;
                                cap.ScalarNumerics[fullKey] = num;
                            }
                            else if (seq == 1)
                            {
                                cap.UncheckedNonScalarOutputs.Add($"{fullKey} ({val.GetType().Name})");
                            }
                        }
                    }
                }
            }

            if (cap.Outcome == "OK")
            {
                if (anyHardToolError || (_strictChildExceptionWhenAccept && anyAcceptChildException))
                    cap.Outcome = "ToolException";
                else if (anyAcceptChildException)
                    cap.Outcome = "AcceptWithWarn";
            }

            return cap;
        }

        public void Dispose()
        {
            foreach (var h in _hookedHandlers)
            {
                try { h.Ev.RemoveEventHandler(h.Tool, h.Handler); } catch { }
            }
            _hookedHandlers.Clear();
            _eventsHooked = false;

            // Dispose child leaf tools and sub-blocks in reverse order before disposing root ToolBlock
            for (int i = _orderedNodes.Count - 1; i >= 0; i--)
            {
                var node = _orderedNodes[i].Tool;
                if (node == _rootBlock) continue;
                if (node is IDisposable childDisp)
                {
                    try { childDisp.Dispose(); } catch { }
                }
            }
            if (_rootBlock != null)
            {
                try
                {
                    var toolsColl = SafeGetProp(_rootBlock, "Tools");
                    toolsColl?.GetType().GetMethod("Clear", Type.EmptyTypes)?.Invoke(toolsColl, null);
                }
                catch { }
            }
            if (_rootBlock is IDisposable d)
            {
                try { d.Dispose(); } catch { }
            }
        }

        public void ReleaseAllReferences()
        {
            _rootBlock = null;
            _toolToPath.Clear();
            _toolToType.Clear();
            _pathToTool.Clear();
            _orderedNodes.Clear();
            _activeToolStarts.Clear();
        }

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

        private static object GetProp(object obj, string propName)
        {
            return obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj);
        }

        private static object SafeGetProp(object obj, string propName)
        {
            try { return GetProp(obj, propName); } catch { return null; }
        }

        private static string GetPropString(object obj, string propName)
        {
            return SafeGetProp(obj, propName)?.ToString() ?? "";
        }

        private static bool GetPropBool(object obj, string propName)
        {
            object v = SafeGetProp(obj, propName);
            return v is bool b && b;
        }

        private static void SetPropBool(object obj, string propName, bool val)
        {
            try
            {
                var p = obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                if (p != null && p.CanWrite && p.PropertyType == typeof(bool))
                    p.SetValue(obj, val);
            }
            catch { }
        }
    }
}
