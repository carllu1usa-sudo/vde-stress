using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using VdeStress.Common;

namespace VdeStress.EditorHost
{
    /// <summary>
    /// Pure reflection bridge to InsWorks VDE's official internal WPF editor testing APIs:
    /// InsToolEditorAssistant, InsToolFactory, InsSerializer, IInsToolEditorWindow, IInsToolEditor, IInsRecordDisplay.
    /// Zero compile-time VDE references so CI builds cleanly without VDE installed.
    /// </summary>
    internal sealed class VdeEditorReflector
    {
        private bool _initialized;
        private string _vdeRoot = "";
        public string VdeVersion { get; private set; } = "";

        private Type _assistantType;
        private Type _factoryType;
        private Type _serializerType;
        private Type _toolBlockType;
        private Type _toolBaseType;

        private MethodInfo _miEnsureResources;
        private MethodInfo _miPopupEditorWindow;
        private MethodInfo _miWaitDispatcherIdle;
        private MethodInfo _miGetExampleToolBlocks;
        private MethodInfo _miGet2DTools;
        private MethodInfo _miGet3DTools;
        private MethodInfo _miGetAITools;
        private MethodInfo _miMakeToolByName;
        private MethodInfo _miLoadObjectFromFile;

        public void Initialize(string vdeRoot)
        {
            if (_initialized) return;

            _vdeRoot = string.IsNullOrWhiteSpace(vdeRoot)
                ? (Environment.GetEnvironmentVariable("INSWORKS_VDEROOT") ?? "")
                : vdeRoot;

            if (string.IsNullOrWhiteSpace(_vdeRoot) || !Directory.Exists(_vdeRoot))
                throw new DirectoryNotFoundException("未找到 VDE 安装目录，请配置 --vde-root 或环境变量 INSWORKS_VDEROOT。");

            _vdeRoot = Path.GetFullPath(_vdeRoot).TrimEnd('\\', '/');
            string refDir = Path.Combine(_vdeRoot, "ReferencedAssemblies");
            string x64Dir = Path.Combine(_vdeRoot, "x64");
            string binDir = Path.Combine(_vdeRoot, "bin");

            Environment.SetEnvironmentVariable("INSWORKS_VDEROOT", _vdeRoot);

            var vdeDirs = new[] { _vdeRoot, refDir, x64Dir, binDir }.Where(Directory.Exists).ToList();
            string currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            var existingEntries = currentPath
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(e => !vdeDirs.Any(d => string.Equals(d, e.Trim().TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)));
            Environment.SetEnvironmentVariable("PATH", string.Join(";", vdeDirs.Concat(existingEntries)));

            try { Environment.CurrentDirectory = _vdeRoot; } catch { }
            Win32Native.SetDllDirectory(Directory.Exists(x64Dir) ? x64Dir : _vdeRoot);

            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                string dllName = new AssemblyName(e.Name).Name + ".dll";
                foreach (var dir in new[] { refDir, _vdeRoot, x64Dir, binDir })
                {
                    if (!Directory.Exists(dir)) continue;
                    string candidate = Path.Combine(dir, dllName);
                    if (File.Exists(candidate))
                    {
                        try { return Assembly.LoadFrom(candidate); } catch { }
                    }
                }
                return null;
            };

            Assembly LoadVdeAsm(string dllName)
            {
                foreach (var dir in new[] { refDir, _vdeRoot, binDir })
                {
                    string p = Path.Combine(dir, dllName);
                    if (File.Exists(p)) return Assembly.LoadFrom(p);
                }
                throw new FileNotFoundException($"未在 VDE 目录中找到程序集: {dllName}", Path.Combine(refDir, dllName));
            }

            var commonAsm = LoadVdeAsm("Insnex.Vision2D.Common.dll");
            var tbAsm = LoadVdeAsm("Insnex.Vision2D.ToolBlock.dll");
            var editorAsm = LoadVdeAsm("Insnex.ToolEditor.Controls.dll");

            try
            {
                var fvi = FileVersionInfo.GetVersionInfo(tbAsm.Location);
                VdeVersion = $"{fvi.ProductName} {fvi.FileVersion}".Trim();
            }
            catch { }

            _assistantType = editorAsm.GetType("Insnex.ToolEditor.Controls.InsToolEditorAssistant", throwOnError: true);
            _factoryType = commonAsm.GetType("Insnex.Vision2D.Common.InsToolFactory", throwOnError: true);
            _serializerType = commonAsm.GetType("Insnex.Vision2D.Common.InsSerializer", throwOnError: false);
            _toolBaseType = commonAsm.GetType("Insnex.Vision2D.Common.InsToolBase", throwOnError: true);
            _toolBlockType = tbAsm.GetType("Insnex.Vision2D.ToolBlock.InsToolBlock", throwOnError: true);

            _miEnsureResources = FindMethod(_assistantType, "EnsureApplicationResources", BindingFlags.Public | BindingFlags.Static);
            _miPopupEditorWindow = FindMethod(_assistantType, "PopupEditorWindow", BindingFlags.Public | BindingFlags.Static, _toolBaseType, typeof(Window))
                ?? _assistantType.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m => m.Name == "PopupEditorWindow" && !m.IsGenericMethodDefinition && m.GetParameters().Length == 2);
            _miWaitDispatcherIdle = FindMethod(_assistantType, "WaitDispatcherIdle", BindingFlags.Public | BindingFlags.Static, typeof(int))
                ?? _assistantType.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m => m.Name == "WaitDispatcherIdle" && !m.IsGenericMethodDefinition);
            _miGetExampleToolBlocks = FindMethod(_assistantType, "GetExampleToolBlocks", BindingFlags.Public | BindingFlags.Static);

            _miGet2DTools = FindMethod(_factoryType, "Get2DToolsName", BindingFlags.Public | BindingFlags.Static);
            _miGet3DTools = FindMethod(_factoryType, "Get3DToolsName", BindingFlags.Public | BindingFlags.Static);
            _miGetAITools = FindMethod(_factoryType, "GetAIToolsName", BindingFlags.Public | BindingFlags.Static);
            _miMakeToolByName = FindMethod(_factoryType, "MakeToolByName", BindingFlags.Public | BindingFlags.Static, typeof(string), typeof(string));
            _miLoadObjectFromFile = FindMethod(_serializerType, "LoadObjectFromFile", BindingFlags.Public | BindingFlags.Static, typeof(string));

            if (_miPopupEditorWindow == null)
                throw new MissingMethodException("Insnex.ToolEditor.Controls.InsToolEditorAssistant", "PopupEditorWindow");

            _initialized = true;
        }

        public void EnsureApplicationResources()
        {
            // InsToolEditorAssistant::.cctor skips loading its XAML dictionaries when Application.Current already exists,
            // expecting the host WPF app (like InsWorks.TestApp01) to merge them into Application.Current.Resources.
            if (Application.Current != null)
            {
                // Pre-load Metro assembly if present so pack URI resolution succeeds even from outside VDE install dir
                string metroDll = Path.Combine(_vdeRoot, "ReferencedAssemblies", "Insnex.ToolEditor.Metro.dll");
                if (File.Exists(metroDll))
                {
                    try { Assembly.LoadFrom(metroDll); } catch { }
                }

                string[] uris =
                {
                    "Insnex.ToolEditor.Controls;component/InsToolEditorBootstrapper.xaml",
                    "Insnex.ToolEditor.Controls;component/InsToolEditorStyle.xaml",
                    "Insnex.ToolEditor.Metro;component/Styles/Metro.Dark.xaml"
                };

                var merged = Application.Current.Resources.MergedDictionaries;
                object foundBootstrapper = null;
                foreach (string uri in uris)
                {
                    try
                    {
                        if (Application.LoadComponent(new Uri(uri, UriKind.Relative)) is ResourceDictionary rd)
                        {
                            merged.Add(rd);
                            if (foundBootstrapper == null)
                                foundBootstrapper = FindBootstrapper(rd);
                        }
                    }
                    catch
                    {
                        // Older/newer VDE builds may rename optional style dictionaries; Bootstrapper is required
                        if (uri.IndexOf("Bootstrapper", StringComparison.OrdinalIgnoreCase) >= 0) throw;
                    }
                }

                // Application.Startup has already fired by the time Window.Loaded runs, so start Stylet's Bootstrapper now
                // to register IViewManager ("b9a38199-8cb3-4103-8526-c6cfcd089df7") in Application.Current.Resources.
                if (foundBootstrapper != null && !Application.Current.Resources.Contains("b9a38199-8cb3-4103-8526-c6cfcd089df7"))
                {
                    var miStart = FindMethod(foundBootstrapper.GetType(), "Start", BindingFlags.Public | BindingFlags.Instance, typeof(string[]));
                    if (miStart != null)
                        InvokeUnwrapped(miStart, foundBootstrapper, new object[] { Array.Empty<string>() });
                }
            }

            InvokeUnwrapped(_miEnsureResources, null);
        }

        private static object FindBootstrapper(ResourceDictionary rd)
        {
            if (rd == null) return null;
            var prop = rd.GetType().GetProperty("Bootstrapper", BindingFlags.Public | BindingFlags.Instance);
            if (prop != null)
            {
                object b = prop.GetValue(rd);
                if (b != null) return b;
            }
            foreach (var child in rd.MergedDictionaries)
            {
                object b = FindBootstrapper(child);
                if (b != null) return b;
            }
            return null;
        }

        public List<string> GetAllToolTypeNames()
        {
            var list = new List<string>();
            void Append(MethodInfo mi)
            {
                if (mi == null) return;
                if (InvokeUnwrapped(mi, null) is IEnumerable<string> arr)
                {
                    foreach (var s in arr)
                    {
                        if (!string.IsNullOrWhiteSpace(s) && !list.Contains(s)) list.Add(s);
                    }
                }
            }
            Append(_miGet2DTools);
            Append(_miGet3DTools);
            Append(_miGetAITools);
            return list;
        }

        public List<string> GetExampleToolBlocks()
        {
            if (_miGetExampleToolBlocks == null) return new List<string>();
            var res = InvokeUnwrapped(_miGetExampleToolBlocks, null) as IEnumerable<string>;
            return res?.Where(p => !string.IsNullOrWhiteSpace(p)).ToList() ?? new List<string>();
        }

        public object MakeToolByName(string typeName, string toolName)
        {
            return InvokeUnwrapped(_miMakeToolByName, null, typeName, toolName);
        }

        public object LoadToolBlockFromFile(string path)
        {
            if (_miLoadObjectFromFile != null)
            {
                object loaded = InvokeUnwrapped(_miLoadObjectFromFile, null, path);
                if (loaded != null) return loaded;
            }
            object tb = Activator.CreateInstance(_toolBlockType);
            var miLoad = _toolBlockType.GetMethod("LoadFromFile", new[] { typeof(string) });
            if (miLoad != null)
            {
                InvokeUnwrapped(miLoad, tb, path);
                return tb;
            }
            var miLoadFrom = _toolBlockType.GetMethod("LoadFrom", new[] { typeof(string) });
            if (miLoadFrom != null)
                return InvokeUnwrapped(miLoadFrom, tb, path);
            throw new InvalidOperationException("无法加载工程文件：" + path);
        }

        public object PopupEditorWindow(object tool, Window owner)
        {
            return InvokeUnwrapped(_miPopupEditorWindow, null, tool, owner);
        }

        public async Task WaitDispatcherIdleAsync(int delayMs)
        {
            if (_miWaitDispatcherIdle != null)
            {
                if (InvokeUnwrapped(_miWaitDispatcherIdle, null, Math.Max(0, delayMs)) is Task t)
                {
                    await t;
                    return;
                }
            }
            if (delayMs > 0) await Task.Delay(delayMs);
        }

        public async Task ExecRunAsync(object editorWindow, int timeoutSeconds)
        {
            var mi = editorWindow.GetType().GetMethod("ExecRun", Type.EmptyTypes)
                ?? editorWindow.GetType().GetInterfaces().Select(i => i.GetMethod("ExecRun", Type.EmptyTypes)).FirstOrDefault(m => m != null);
            if (mi == null) throw new MissingMethodException(editorWindow.GetType().Name, "ExecRun");

            object ret = InvokeUnwrapped(mi, editorWindow);
            if (ret is Task t)
            {
                if (timeoutSeconds > 0)
                {
                    var finished = await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
                    if (finished != t) throw new TimeoutException($"ExecRun 超过单工具超时阈值 ({timeoutSeconds}s)");
                }
                await t;
            }
        }

        public object GetToolEditor(object editorWindow)
        {
            var mi = editorWindow.GetType().GetMethod("GetToolEditor", Type.EmptyTypes)
                ?? editorWindow.GetType().GetInterfaces().Select(i => i.GetMethod("GetToolEditor", Type.EmptyTypes)).FirstOrDefault(m => m != null);
            return mi != null ? InvokeUnwrapped(mi, editorWindow) : null;
        }

        public object GetRecordDisplay(object target)
        {
            if (target == null) return null;
            var mi = target.GetType().GetMethod("GetRecordDisplay", Type.EmptyTypes)
                ?? target.GetType().GetInterfaces().Select(i => i.GetMethod("GetRecordDisplay", Type.EmptyTypes)).FirstOrDefault(m => m != null);
            return mi != null ? InvokeUnwrapped(mi, target) : null;
        }

        public int GetParamTabsCount(object toolEditor)
        {
            if (toolEditor == null) return 0;
            var prop = toolEditor.GetType().GetProperty("ParamTabsCount")
                ?? toolEditor.GetType().GetInterfaces().Select(i => i.GetProperty("ParamTabsCount")).FirstOrDefault(p => p != null);
            if (prop == null) return 0;
            object v = InvokeUnwrapped(prop.GetGetMethod(), toolEditor);
            return v != null ? Convert.ToInt32(v) : 0;
        }

        public void SwitchParamTab(object toolEditor, int index)
        {
            var mi = toolEditor.GetType().GetMethod("SwitchParamTab", new[] { typeof(int) })
                ?? toolEditor.GetType().GetInterfaces().Select(i => i.GetMethod("SwitchParamTab", new[] { typeof(int) })).FirstOrDefault(m => m != null);
            if (mi != null) InvokeUnwrapped(mi, toolEditor, index);
        }

        public string[] GetRecordNames(object recordDisplay)
        {
            if (recordDisplay == null) return Array.Empty<string>();
            var prop = recordDisplay.GetType().GetProperty("RecordNames")
                ?? recordDisplay.GetType().GetInterfaces().Select(i => i.GetProperty("RecordNames")).FirstOrDefault(p => p != null);
            if (prop == null) return Array.Empty<string>();
            return InvokeUnwrapped(prop.GetGetMethod(), recordDisplay) as string[] ?? Array.Empty<string>();
        }

        public void ShowRecordByName(object recordDisplay, string recordName)
        {
            var mi = recordDisplay.GetType().GetMethod("ShowRecordByName", new[] { typeof(string) })
                ?? recordDisplay.GetType().GetInterfaces().Select(i => i.GetMethod("ShowRecordByName", new[] { typeof(string) })).FirstOrDefault(m => m != null);
            if (mi != null) InvokeUnwrapped(mi, recordDisplay, recordName);
        }

        public void CloseWindow(object editorWindow)
        {
            if (editorWindow == null) return;
            var mi = editorWindow.GetType().GetMethod("Close", Type.EmptyTypes)
                ?? editorWindow.GetType().GetInterfaces().Select(i => i.GetMethod("Close", Type.EmptyTypes)).FirstOrDefault(m => m != null);
            if (mi != null) InvokeUnwrapped(mi, editorWindow);
        }

        public object GetLastRunData(object tool)
        {
            if (tool == null) return null;
            var prop = tool.GetType().GetProperty("LastRunData");
            return prop != null ? InvokeUnwrapped(prop.GetGetMethod(), tool) : null;
        }

        public (string ResultName, int ResultCode, string Message) ReadRunContext(object runData)
        {
            if (runData == null) return ("None", -99, "");
            var pRes = runData.GetType().GetProperty("Result");
            var pMsg = runData.GetType().GetProperty("Message");
            object resVal = pRes?.GetValue(runData);
            string resName = resVal?.ToString() ?? "Unknown";
            int resCode = resVal != null ? Convert.ToInt32(resVal) : -99;
            string msg = pMsg?.GetValue(runData)?.ToString() ?? "";
            return (resName, resCode, msg);
        }

        public bool IsToolBlock(object tool) => tool != null && _toolBlockType != null && _toolBlockType.IsInstanceOfType(tool);

        public bool IsToolDisabled(object tool)
        {
            if (tool == null) return false;
            var prop = tool.GetType().GetProperty("Disabled");
            if (prop == null) return false;
            try { return Convert.ToBoolean(prop.GetValue(tool)); } catch { return false; }
        }

        public string GetToolName(object tool, string fallback)
        {
            if (tool == null) return fallback;
            var prop = tool.GetType().GetProperty("Name");
            string name = prop?.GetValue(tool)?.ToString();
            return string.IsNullOrWhiteSpace(name) ? fallback : name;
        }

        public List<object> GetChildTools(object toolBlock)
        {
            var list = new List<object>();
            if (!IsToolBlock(toolBlock)) return list;
            var prop = toolBlock.GetType().GetProperty("Tools");
            if (prop?.GetValue(toolBlock) is IEnumerable en)
            {
                foreach (var child in en)
                {
                    if (child != null && (_toolBaseType == null || _toolBaseType.IsInstanceOfType(child)))
                        list.Add(child);
                }
            }
            return list;
        }

        private static MethodInfo FindMethod(Type type, string name, BindingFlags flags, params Type[] paramTypes)
        {
            if (type == null) return null;
            var methods = type.GetMethods(flags)
                .Where(m => m.Name == name && !m.IsGenericMethodDefinition)
                .ToList();
            foreach (var m in methods)
            {
                var ps = m.GetParameters();
                if (ps.Length != paramTypes.Length) continue;
                bool exact = true;
                for (int i = 0; i < ps.Length; i++)
                {
                    if (ps[i].ParameterType != paramTypes[i]) { exact = false; break; }
                }
                if (exact) return m;
            }
            foreach (var m in methods)
            {
                var ps = m.GetParameters();
                if (ps.Length != paramTypes.Length) continue;
                bool assignable = true;
                for (int i = 0; i < ps.Length; i++)
                {
                    if (!ps[i].ParameterType.IsAssignableFrom(paramTypes[i])) { assignable = false; break; }
                }
                if (assignable) return m;
            }
            return null;
        }

        private static object InvokeUnwrapped(MethodInfo mi, object target, params object[] args)
        {
            if (mi == null) return null;
            try
            {
                return mi.Invoke(target, args);
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                throw tie.InnerException;
            }
        }
    }
}
