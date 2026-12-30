using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace VdeStress.Common
{
    public static class Win32Native
    {
        [DllImport("kernel32.dll")]
        public static extern bool QueryPerformanceCounter(out long lpPerformanceCount);

        [DllImport("kernel32.dll")]
        public static extern bool QueryPerformanceFrequency(out long lpFrequency);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetDllDirectory(string lpPathName);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetProcessHandleCount(IntPtr hProcess, out uint pdwHandleCount);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        [DllImport("user32.dll")]
        public static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
        public const uint GR_GDIOBJECTS = 0;
        public const uint GR_USEROBJECTS = 1;

        public const uint PROCESS_QUERY_INFORMATION = 0x0400;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint PROCESS_VM_READ = 0x0010;
        public const uint PROCESS_DUP_HANDLE = 0x0040;
        public const uint PROCESS_TERMINATE = 0x0001;
        public const uint PROCESS_ALL_ACCESS = 0x001F0FFF;
        public const uint STILL_ACTIVE = 259;

        [StructLayout(LayoutKind.Sequential, Size = 72)]
        public struct PROCESS_MEMORY_COUNTERS_EX
        {
            public uint cb;
            public uint PageFaultCount;
            public UIntPtr PeakWorkingSetSize;
            public UIntPtr WorkingSetSize;
            public UIntPtr QuotaPeakPagedPoolUsage;
            public UIntPtr QuotaPagedPoolUsage;
            public UIntPtr QuotaPeakNonPagedPoolUsage;
            public UIntPtr QuotaNonPagedPoolUsage;
            public UIntPtr PagefileUsage;
            public UIntPtr PeakPagefileUsage;
            public UIntPtr PrivateUsage;
        }

        [DllImport("psapi.dll", SetLastError = true)]
        public static extern bool GetProcessMemoryInfo(IntPtr hProcess, out PROCESS_MEMORY_COUNTERS_EX counters, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr address, byte[] buffer, UIntPtr size, out UIntPtr read);

        [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint GetMappedFileName(IntPtr hProcess, IntPtr lpv, StringBuilder lpFilename, uint nSize);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        // Power / anti-sleep
        [Flags]
        public enum EXECUTION_STATE : uint
        {
            ES_AWAYMODE_REQUIRED = 0x00000040,
            ES_CONTINUOUS = 0x80000000,
            ES_DISPLAY_REQUIRED = 0x00000002,
            ES_SYSTEM_REQUIRED = 0x00000001
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern EXECUTION_STATE SetThreadExecutionState(EXECUTION_STATE esFlags);

        // Windows Job Object (orphan process cleanup)
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        public const int JobObjectExtendedLimitInformation = 9;
        public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

        // MiniDumpWriteDump
        [Flags]
        public enum MINIDUMP_TYPE : uint
        {
            MiniDumpNormal = 0x00000000,
            MiniDumpWithDataSegs = 0x00000001,
            MiniDumpWithFullMemory = 0x00000002,
            MiniDumpWithHandleData = 0x00000004,
            MiniDumpWithUnloadedModules = 0x00000020,
            MiniDumpWithIndirectlyReferencedMemory = 0x00000040,
            MiniDumpWithProcessThreadData = 0x00000100,
            MiniDumpWithPrivateReadWriteMemory = 0x00000200,
            MiniDumpWithThreadInfo = 0x00001000
        }

        [DllImport("dbghelp.dll", SetLastError = true)]
        public static extern bool MiniDumpWriteDump(
            IntPtr hProcess,
            uint processId,
            IntPtr hFile,
            MINIDUMP_TYPE dumpType,
            IntPtr exceptionParam,
            IntPtr userStreamParam,
            IntPtr callbackParam);

        // VirtualQueryEx
        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORY_BASIC_INFORMATION
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public UIntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        public const uint MEM_COMMIT = 0x1000;
        public const uint MEM_PRIVATE = 0x20000;
        public const uint MEM_MAPPED = 0x40000;
        public const uint MEM_IMAGE = 0x1000000;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern UIntPtr VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MEMORY_BASIC_INFORMATION lpBuffer, UIntPtr dwLength);

        // Toolhelp32 (Process tree & Heap lists)
        public const uint TH32CS_SNAPHEAPLIST = 0x00000001;
        public const uint TH32CS_SNAPPROCESS = 0x00000002;
        public const uint TH32CS_SNAPTHREAD = 0x00000004;
        public const uint TH32CS_SNAPMODULE = 0x00000008;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

        [StructLayout(LayoutKind.Sequential)]
        public struct HEAPLIST32
        {
            public UIntPtr dwSize;
            public uint th32ProcessID;
            public UIntPtr th32HeapID;
            public uint dwFlags;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool Heap32ListFirst(IntPtr hSnapshot, ref HEAPLIST32 lphl);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool Heap32ListNext(IntPtr hSnapshot, ref HEAPLIST32 lphl);

        // Handle enumeration via NtQuerySystemInformation
        public const int SystemExtendedHandleInformation = 64;
        public const int ObjectTypeInformation = 2;
        public const uint STATUS_INFO_LENGTH_MISMATCH = 0xC0000004;

        [DllImport("ntdll.dll")]
        public static extern uint NtQuerySystemInformation(int SystemInformationClass, IntPtr SystemInformation, int SystemInformationLength, out int ReturnLength);

        [DllImport("ntdll.dll")]
        public static extern uint NtQueryObject(IntPtr Handle, int ObjectInformationClass, IntPtr ObjectInformation, int ObjectInformationLength, out int ReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DuplicateHandle(
            IntPtr hSourceProcessHandle, IntPtr hSourceHandle,
            IntPtr hTargetProcessHandle, out IntPtr lpTargetHandle,
            uint dwDesiredAccess, bool bInheritHandle, uint dwOptions);

        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX
        {
            public IntPtr Object;
            public UIntPtr UniqueProcessId;
            public UIntPtr HandleValue;
            public uint GrantedAccess;
            public ushort CreatorBackTraceIndex;
            public ushort ObjectTypeIndex;
            public uint HandleAttributes;
            public uint Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct UNICODE_STRING
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        // Message pump helper for STA thread
        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [DllImport("user32.dll")]
        public static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        public static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        public static extern IntPtr DispatchMessage(ref MSG lpMsg);

        public static void PumpPendingStaMessages(int maxMessages = 64)
        {
            for (int i = 0; i < maxMessages; i++)
            {
                if (!PeekMessage(out MSG msg, IntPtr.Zero, 0, 0, 1)) // PM_REMOVE = 1
                    break;
                if (msg.message == 0x0012) // WM_QUIT
                    break;
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }

        // UI thread responsiveness probe (M8-P) & display DPI discovery (M7-U / M8-K)
        public const uint WM_NULL = 0x0000;
        public const uint SMTO_BLOCK = 0x0001;
        public const uint SMTO_ABORTIFHUNG = 0x0002;

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint Msg, UIntPtr wParam, IntPtr lParam,
            uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        public static extern int GetDeviceCaps(IntPtr hdc, int nIndex);

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        public static int GetDpiScalePercent()
        {
            try
            {
                IntPtr hdc = GetDC(IntPtr.Zero);
                if (hdc != IntPtr.Zero)
                {
                    try
                    {
                        int dpiX = GetDeviceCaps(hdc, 88); // LOGPIXELSX
                        if (dpiX > 0) return (int)Math.Round(dpiX * 100.0 / 96.0);
                    }
                    finally { ReleaseDC(IntPtr.Zero, hdc); }
                }
            }
            catch { }
            return 100;
        }

        public static string GetPrimaryScreenResolution()
        {
            try
            {
                int w = GetSystemMetrics(0); // SM_CXSCREEN
                int h = GetSystemMetrics(1); // SM_CYSCREEN
                if (w > 0 && h > 0) return $"{w}x{h}";
            }
            catch { }
            return "Unknown";
        }

        /// <summary>Finds a visible top-level window belonging to <paramref name="pid"/> (preferring one with a title).</summary>
        public static IntPtr FindPrimaryWindowForProcess(int pid, out string title)
        {
            IntPtr best = IntPtr.Zero;
            string bestTitle = "";
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    if (p.MainWindowHandle != IntPtr.Zero)
                    {
                        best = p.MainWindowHandle;
                        bestTitle = p.MainWindowTitle ?? "";
                    }
                }
            }
            catch { }

            if (best != IntPtr.Zero)
            {
                title = bestTitle;
                return best;
            }

            try
            {
                IntPtr fallback = IntPtr.Zero;
                EnumWindows((hWnd, lParam) =>
                {
                    if (!IsWindowVisible(hWnd)) return true;
                    GetWindowThreadProcessId(hWnd, out uint wpid);
                    if ((int)wpid != pid) return true;
                    var sb = new StringBuilder(256);
                    GetWindowText(hWnd, sb, sb.Capacity);
                    string t = sb.ToString();
                    if (!string.IsNullOrWhiteSpace(t))
                    {
                        best = hWnd;
                        bestTitle = t;
                        return false;
                    }
                    if (fallback == IntPtr.Zero) fallback = hWnd;
                    return true;
                }, IntPtr.Zero);
                if (best == IntPtr.Zero) best = fallback;
            }
            catch { }

            title = bestTitle;
            return best;
        }

        /// <summary>
        /// Zero-side-effect UI thread responsiveness probe using WM_NULL + SendMessageTimeout.
        /// Returns false only if no top-level window exists for the process.
        /// </summary>
        public static bool ProbeUiResponsiveness(int pid, int timeoutMs, out double pingMs, out bool timedOut, out string windowTitle)
        {
            pingMs = 0;
            timedOut = false;
            IntPtr hwnd = FindPrimaryWindowForProcess(pid, out windowTitle);
            if (hwnd == IntPtr.Zero) return false;

            long freq = Math.Max(1, GetQpcFrequency());
            long q0 = GetQpcTicks();
            IntPtr res = SendMessageTimeout(hwnd, WM_NULL, UIntPtr.Zero, IntPtr.Zero,
                SMTO_ABORTIFHUNG | SMTO_BLOCK, (uint)Math.Max(50, timeoutMs), out _);
            long q1 = GetQpcTicks();
            pingMs = (q1 - q0) * 1000.0 / freq;
            timedOut = res == IntPtr.Zero;
            return true;
        }

        public static long GetQpcTicks()
        {
            return System.Diagnostics.Stopwatch.GetTimestamp(); // QueryPerformanceCounter on Windows
        }

        public static long GetQpcFrequency()
        {
            return System.Diagnostics.Stopwatch.Frequency;
        }

        public static bool IsAdministrator()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                {
                    var principal = new WindowsPrincipal(id);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        private static string _cachedPowerPlan;
        public static string GetActivePowerPlanName()
        {
            if (_cachedPowerPlan != null) return _cachedPowerPlan;
            try
            {
                var psi = new ProcessStartInfo("powercfg", "/getactivescheme")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.Default,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    string outText = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                    _cachedPowerPlan = (outText ?? "").Trim();
                    return _cachedPowerPlan;
                }
            }
            catch
            {
                _cachedPowerPlan = "Unknown";
                return _cachedPowerPlan;
            }
        }

        public static double GetCurrentCpuFrequencyMhz()
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT CurrentClockSpeed FROM Win32_Processor"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        if (mo["CurrentClockSpeed"] != null)
                            return Convert.ToDouble(mo["CurrentClockSpeed"]);
                    }
                }
            }
            catch { }
            return 0.0;
        }

        public static bool TryWriteMiniDump(int pid, string dumpPath, bool fullMemory = false)
        {
            IntPtr hProc = IntPtr.Zero;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dumpPath));
                hProc = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ | PROCESS_DUP_HANDLE, false, pid);
                if (hProc == IntPtr.Zero) return false;
                using (var fs = new FileStream(dumpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var dumpType = fullMemory
                        ? (MINIDUMP_TYPE.MiniDumpWithFullMemory | MINIDUMP_TYPE.MiniDumpWithHandleData | MINIDUMP_TYPE.MiniDumpWithThreadInfo)
                        : (MINIDUMP_TYPE.MiniDumpNormal | MINIDUMP_TYPE.MiniDumpWithDataSegs | MINIDUMP_TYPE.MiniDumpWithHandleData | MINIDUMP_TYPE.MiniDumpWithThreadInfo | MINIDUMP_TYPE.MiniDumpWithIndirectlyReferencedMemory);
                    return MiniDumpWriteDump(hProc, (uint)pid, fs.SafeFileHandle.DangerousGetHandle(), dumpType, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                if (hProc != IntPtr.Zero) CloseHandle(hProc);
            }
        }

        public static List<int> GetProcessTreePids(int rootPid)
        {
            var result = new List<int>();
            var children = new Dictionary<int, List<int>>();
            var alivePids = new HashSet<int>();
            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1))
            {
                result.Add(rootPid);
                return result;
            }
            try
            {
                var pe = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32)) };
                if (Process32First(snap, ref pe))
                {
                    do
                    {
                        int pid = (int)pe.th32ProcessID;
                        int ppid = (int)pe.th32ParentProcessID;
                        alivePids.Add(pid);
                        if (!children.TryGetValue(ppid, out var list))
                        {
                            list = new List<int>();
                            children[ppid] = list;
                        }
                        list.Add(pid);
                    } while (Process32Next(snap, ref pe));
                }
            }
            finally
            {
                CloseHandle(snap);
            }

            if (!alivePids.Contains(rootPid)) return result;

            var q = new Queue<int>();
            var visited = new HashSet<int>();
            q.Enqueue(rootPid);
            visited.Add(rootPid);
            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                result.Add(cur);
                if (children.TryGetValue(cur, out var kids))
                {
                    foreach (int k in kids)
                    {
                        if (visited.Add(k)) q.Enqueue(k);
                    }
                }
            }
            return result;
        }

        public static void KillProcessTree(int rootPid)
        {
            var pids = GetProcessTreePids(rootPid);
            pids.Reverse();
            foreach (int pid in pids)
            {
                try
                {
                    using (var p = Process.GetProcessById(pid))
                    {
                        if (!p.HasExited) p.Kill();
                    }
                }
                catch { }
            }
        }

        public static string DecodeNativeExitCode(int exitCode)
        {
            uint u = unchecked((uint)exitCode);
            switch (u)
            {
                case 0: return "0 (Normal Exit)";
                case 0xC0000005: return "0xC0000005 (STATUS_ACCESS_VIOLATION - 原生非法内存访问)";
                case 0xC0000374: return "0xC0000374 (STATUS_HEAP_CORRUPTION - 原生堆破坏)";
                case 0xC00000FD: return "0xC00000FD (STATUS_STACK_OVERFLOW - 栈溢出)";
                case 0xC0000409: return "0xC0000409 (STATUS_STACK_BUFFER_OVERRUN - 栈缓冲区溢出/快速失败)";
                case 0xE0434352: return "0xE0434352 (CLR Unhandled Exception - 未处理托管异常)";
                case 0x8007000E: return "0x8007000E (E_OUTOFMEMORY - 内存耗尽)";
                case 0xC000013A: return "0xC000013A (STATUS_CONTROL_C_EXIT - Ctrl+C 终止)";
                default:
                    if (exitCode < 0)
                        return $"0x{u:X8} (Native/NTSTATUS Abnormal Exit)";
                    return $"{exitCode} (Custom/CLI Exit Code)";
            }
        }
    }

    public sealed class JobObjectGuard : IDisposable
    {
        private IntPtr _hJob;

        public JobObjectGuard()
        {
            _hJob = Win32Native.CreateJobObject(IntPtr.Zero, null);
            if (_hJob != IntPtr.Zero)
            {
                var info = new Win32Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = Win32Native.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                int len = Marshal.SizeOf(typeof(Win32Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                IntPtr ptr = Marshal.AllocHGlobal(len);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    Win32Native.SetInformationJobObject(_hJob, Win32Native.JobObjectExtendedLimitInformation, ptr, (uint)len);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
        }

        public bool Assign(Process process)
        {
            if (_hJob == IntPtr.Zero || process == null) return false;
            try
            {
                return Win32Native.AssignProcessToJobObject(_hJob, process.Handle);
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_hJob != IntPtr.Zero)
            {
                Win32Native.CloseHandle(_hJob);
                _hJob = IntPtr.Zero;
            }
        }
    }
}
