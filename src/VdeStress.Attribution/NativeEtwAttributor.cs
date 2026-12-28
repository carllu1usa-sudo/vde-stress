using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;
using VdeStress.Common;

namespace VdeStress.Attribution
{
    /// <summary>
    /// Temporarily sets IFEO TracingFlags=1 on VdeStress.Host.exe BEFORE process launch (Admin only)
    /// so Windows Heap ETW emits HeapAlloc/HeapRealloc/HeapFree stackwalk events, and ALWAYS cleans up on Dispose.
    /// </summary>
    public sealed class HeapEtwIfeoGuard : IDisposable
    {
        private const string IfeoSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\VdeStress.Host.exe";
        private bool _applied;

        public bool TryEnable()
        {
            if (!Win32Native.IsAdministrator()) return false;
            try
            {
                using (var key = Registry.LocalMachine.CreateSubKey(IfeoSubKey))
                {
                    if (key != null)
                    {
                        key.SetValue("TracingFlags", 1, RegistryValueKind.DWord);
                        _applied = true;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public void Dispose()
        {
            if (!_applied) return;
            _applied = false;
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(IfeoSubKey, writable: true))
                {
                    key?.DeleteValue("TracingFlags", throwOnMissingValue: false);
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Drives Windows Performance Toolkit (xperf.exe) ETW Heap + VirtualAlloc call-stack attribution (Admin Mode B/C),
    /// with a 5-tier 0x1069-immune merge/fallback pipeline and C# ImageLoad RVA address resolver so native DLL stacks
    /// are still recovered even when WMI/DLP blocks xperf -merge ImageID injection.
    /// </summary>
    public sealed class NativeEtwSession : IDisposable
    {
        private readonly string _xperfPath;
        private readonly string _workDir;
        private readonly int _targetPid;
        private readonly string _symbolPath;
        private readonly string _heapSessionName;
        private bool _started;
        private bool _kernelStarted;
        private bool _heapStarted;
        private bool _stopped;
        private string _kernelEtl;
        private string _heapEtl;
        private string _mergedEtl;
        private string _diagLogPath;

        public bool IsRunning => _started && !_stopped;
        public string LastError { get; private set; } = "";
        public double WarmupMarkRelativeSeconds { get; set; }

        public NativeEtwSession(string xperfPath, string workDir, int targetPid, string symbolPath = "")
        {
            _xperfPath = xperfPath;
            _workDir = workDir;
            _targetPid = targetPid;
            _symbolPath = symbolPath ?? "";
            _heapSessionName = "VdeStressHeap_" + targetPid;
            Directory.CreateDirectory(_workDir);
            _kernelEtl = Path.Combine(_workDir, "etw_kernel.etl");
            _heapEtl = Path.Combine(_workDir, "etw_heap.etl");
            _mergedEtl = Path.Combine(_workDir, "etw_merged.etl");
            _diagLogPath = Path.Combine(_workDir, "etw_diag.log");
        }

        private static void AppendDiag(string logPath, string msg)
        {
            try
            {
                File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}", Encoding.UTF8);
            }
            catch { }
        }

        public bool TryStart()
        {
            if (string.IsNullOrEmpty(_xperfPath) || !File.Exists(_xperfPath))
            {
                LastError = "未找到 xperf.exe（请安装 Windows Performance Toolkit）。";
                return false;
            }
            if (!Win32Native.IsAdministrator())
            {
                LastError = "当前非管理员权限，无法开启 ETW 内核/堆调用栈追踪（请以管理员权限运行模式 B/C）。";
                return false;
            }

            try
            {
                AppendDiag(_diagLogPath, $"TryStart PID={_targetPid}, xperf={_xperfPath}");
                // Clean any stale sessions first (ignore errors when not running)
                RunXperfStatic(_xperfPath, $"-stop \"{_heapSessionName}\" -heap", 5000, out _);
                RunXperfStatic(_xperfPath, $"-stop \"{_heapSessionName}\"", 5000, out _);
                RunXperfStatic(_xperfPath, "-stop \"NT Kernel Logger\"", 5000, out _);

                // Delete any leftover ETL files in this workdir
                try { if (File.Exists(_kernelEtl)) File.Delete(_kernelEtl); } catch { }
                try { if (File.Exists(_heapEtl)) File.Delete(_heapEtl); } catch { }
                try { if (File.Exists(_mergedEtl)) File.Delete(_mergedEtl); } catch { }

                // Start Kernel session capturing PROC_THREAD + LOADER + VIRT_ALLOC with VirtualAlloc stackwalk
                int rc1 = RunXperfStatic(_xperfPath, $"-on PROC_THREAD+LOADER+VIRT_ALLOC -stackwalk VirtualAlloc -BufferSize 1024 -MinBuffers 128 -MaxBuffers 512 -f \"{_kernelEtl}\"", 15000, out string out1);
                AppendDiag(_diagLogPath, $"KernelStart rc={rc1} out={out1}");
                _kernelStarted = (rc1 == 0);

                // Start Heap session attached to target PID with HeapAlloc/HeapRealloc stackwalk
                int rc2 = RunXperfStatic(_xperfPath, $"-start \"{_heapSessionName}\" -Heap -Pids {_targetPid} -stackwalk HeapAlloc+HeapRealloc -BufferSize 1024 -MinBuffers 128 -MaxBuffers 512 -f \"{_heapEtl}\"", 15000, out string out2);
                AppendDiag(_diagLogPath, $"HeapStart rc={rc2} out={out2}");
                _heapStarted = (rc2 == 0);

                if (!_kernelStarted && !_heapStarted)
                {
                    LastError = "xperf 会话启动失败: " + out1 + " | " + out2;
                    return false;
                }
                if (!_heapStarted)
                {
                    LastError = "xperf Heap 会话警告（VirtualAlloc 内核会话仍运行）: " + out2;
                }

                _started = true;
                return true;
            }
            catch (Exception ex)
            {
                LastError = "启动 ETW 失败: " + ex.Message;
                AppendDiag(_diagLogPath, LastError);
                return false;
            }
        }

        public NativeAllocTopReport StopAndAnalyze(
            long actualNetPrivateDeltaBytes,
            long warmupStartQpc,
            long runT0Qpc,
            long qpcFreq,
            List<ToolExecutionInterval> toolIntervals,
            out ToolTimelineAttributionReport timelineReport)
        {
            timelineReport = null;
            if (!_started || _stopped)
            {
                return new NativeAllocTopReport
                {
                    Engine = "ETW_Xperf_AIFO",
                    IsElevated = Win32Native.IsAdministrator(),
                    ActualNetPrivateDeltaBytes = actualNetPrivateDeltaBytes,
                    Status = "ETW 未运行: " + LastError
                };
            }

            _stopped = true;
            try
            {
                if (_heapStarted)
                {
                    int rcH1 = RunXperfStatic(_xperfPath, $"-stop \"{_heapSessionName}\"", 20000, out string outH1);
                    AppendDiag(_diagLogPath, $"HeapStop rc={rcH1} out={outH1}");
                    if (rcH1 != 0)
                    {
                        int rcH2 = RunXperfStatic(_xperfPath, $"-stop \"{_heapSessionName}\" -heap", 15000, out string outH2);
                        AppendDiag(_diagLogPath, $"HeapStopRetry(-heap) rc={rcH2} out={outH2}");
                    }
                }
                if (_kernelStarted)
                {
                    int rcK1 = RunXperfStatic(_xperfPath, "-stop \"NT Kernel Logger\"", 20000, out string outK1);
                    AppendDiag(_diagLogPath, $"KernelStop rc={rcK1} out={outK1}");
                    if (rcK1 != 0)
                    {
                        int rcK2 = RunXperfStatic(_xperfPath, "-stop", 15000, out string outK2);
                        AppendDiag(_diagLogPath, $"KernelStopRetry rc={rcK2} out={outK2}");
                    }
                }
                // Wait briefly so Windows ETW finishes flushing & closing ETL file handles on disk
                Thread.Sleep(600);
            }
            catch (Exception ex)
            {
                AppendDiag(_diagLogPath, "Stop exception: " + ex.Message);
            }

            return AnalyzeEtlFilesInDirectory(
                _xperfPath,
                _workDir,
                _targetPid,
                WarmupMarkRelativeSeconds,
                actualNetPrivateDeltaBytes,
                _symbolPath,
                toolIntervals,
                runT0Qpc,
                qpcFreq,
                out timelineReport);
        }

        /// <summary>
        /// Resilient offline/post-run ETL merge + parse engine (5-tier 0x1069-immune cascade).
        /// Can be invoked both at the end of Mode B/C and offline by `vde-stress analyze` to rescue previously captured ETLs.
        /// </summary>
        public static NativeAllocTopReport AnalyzeEtlFilesInDirectory(
            string xperfPath,
            string etwDir,
            int targetPid,
            double warmupMarkSec,
            long actualNetPrivateDeltaBytes,
            string symbolPath,
            List<ToolExecutionInterval> toolIntervals,
            long runT0Qpc,
            long qpcFreq,
            out ToolTimelineAttributionReport timelineReport)
        {
            timelineReport = null;
            var report = new NativeAllocTopReport
            {
                Engine = "ETW_Xperf_AIFO",
                IsElevated = Win32Native.IsAdministrator(),
                ActualNetPrivateDeltaBytes = actualNetPrivateDeltaBytes
            };

            string diagLog = Path.Combine(etwDir, "etw_diag.log");
            if (string.IsNullOrEmpty(xperfPath) || !File.Exists(xperfPath))
            {
                report.Status = "未找到 xperf.exe，无法解析 ETL";
                return report;
            }
            if (!Directory.Exists(etwDir))
            {
                report.Status = "ETW 目录不存在";
                return report;
            }

            try
            {
                string kernelEtl = Path.Combine(etwDir, "etw_kernel.etl");
                string heapEtl = Path.Combine(etwDir, "etw_heap.etl");
                string mergedEtl = Path.Combine(etwDir, "etw_merged.etl");

                long kernelSize = File.Exists(kernelEtl) ? new FileInfo(kernelEtl).Length : 0;
                long heapSize = File.Exists(heapEtl) ? new FileInfo(heapEtl).Length : 0;
                long existingMergedSize = File.Exists(mergedEtl) ? new FileInfo(mergedEtl).Length : 0;
                AppendDiag(diagLog, $"AnalyzeEtlFiles PID={targetPid} warmup={warmupMarkSec:F1}s kernel={kernelSize}B heap={heapSize}B merged={existingMergedSize}B");

                var validInputs = new List<string>();
                if (kernelSize >= 4096) validInputs.Add(kernelEtl);
                if (heapSize >= 4096) validInputs.Add(heapEtl);

                // 5-Tier 0x1069-Immune Merge Cascade
                string inputArgs = "";
                string mergeMode = "";
                string mergeWarn = "";
                bool fullMergeWithImageId = false;

                if (existingMergedSize >= 4096 && validInputs.Count == 0)
                {
                    // Previously merged file already exists cleanly (offline rescue)
                    inputArgs = $"\"{mergedEtl}\"";
                    mergeMode = "ExistingMerged";
                    fullMergeWithImageId = true;
                }
                else if (validInputs.Count == 0)
                {
                    report.Status = $"未找到有效 ETL 文件（kernel={kernelSize}B, heap={heapSize}B, merged={existingMergedSize}B）";
                    return report;
                }
                else
                {
                    // Delete stale merged file before attempting fresh merge
                    try { if (File.Exists(mergedEtl)) File.Delete(mergedEtl); } catch { }

                    string allQuoted = string.Join(" ", validInputs.Select(p => $"\"{p}\""));

                    // Tier 1: Standard full merge (with ImageID injection for PDB symbol decoding)
                    int rc1 = RunXperfStatic(xperfPath, $"-merge {allQuoted} \"{mergedEtl}\"", 300000, out string out1);
                    AppendDiag(diagLog, $"MergeTier1(standard) rc={rc1} size={(File.Exists(mergedEtl) ? new FileInfo(mergedEtl).Length : 0)} out={out1}");
                    if (rc1 == 0 && File.Exists(mergedEtl) && new FileInfo(mergedEtl).Length >= 4096)
                    {
                        inputArgs = $"\"{mergedEtl}\"";
                        mergeMode = "Tier1_FullMerge";
                        fullMergeWithImageId = true;
                        // Reclaim raw unmerged ETL disk space only when Tier 1 succeeded with ALL inputs cleanly
                        try { if (File.Exists(kernelEtl)) File.Delete(kernelEtl); } catch { }
                        try { if (File.Exists(heapEtl)) File.Delete(heapEtl); } catch { }
                    }
                    else
                    {
                        mergeWarn = out1;
                        try { if (File.Exists(mergedEtl)) File.Delete(mergedEtl); } catch { }

                        // Tier 2: -mergeonly (bypasses WMI/ImageID kernel provider injection that causes 0x1069!)
                        int rc2 = RunXperfStatic(xperfPath, $"-merge {allQuoted} \"{mergedEtl}\" -mergeonly", 300000, out string out2);
                        AppendDiag(diagLog, $"MergeTier2(-mergeonly) rc={rc2} size={(File.Exists(mergedEtl) ? new FileInfo(mergedEtl).Length : 0)} out={out2}");
                        if (rc2 == 0 && File.Exists(mergedEtl) && new FileInfo(mergedEtl).Length >= 4096)
                        {
                            inputArgs = $"\"{mergedEtl}\"";
                            mergeMode = "Tier2_MergeOnly(bypass-0x1069)";
                        }
                        else if (validInputs.Count > 1 && kernelSize >= 4096)
                        {
                            try { if (File.Exists(mergedEtl)) File.Delete(mergedEtl); } catch { }
                            // Tier 3: Isolate kernel-only ETL (in case heap ETL was empty/corrupt and poisoned merge)
                            int rc3 = RunXperfStatic(xperfPath, $"-merge \"{kernelEtl}\" \"{mergedEtl}\"", 300000, out string out3);
                            AppendDiag(diagLog, $"MergeTier3a(kernel-only) rc={rc3} out={out3}");
                            if (rc3 == 0 && File.Exists(mergedEtl) && new FileInfo(mergedEtl).Length >= 4096)
                            {
                                inputArgs = $"\"{mergedEtl}\"";
                                mergeMode = "Tier3a_KernelOnlyMerge";
                                fullMergeWithImageId = true;
                            }
                            else
                            {
                                try { if (File.Exists(mergedEtl)) File.Delete(mergedEtl); } catch { }
                                int rc3b = RunXperfStatic(xperfPath, $"-merge \"{kernelEtl}\" \"{mergedEtl}\" -mergeonly", 300000, out string out3b);
                                AppendDiag(diagLog, $"MergeTier3b(kernel-mergeonly) rc={rc3b} out={out3b}");
                                if (rc3b == 0 && File.Exists(mergedEtl) && new FileInfo(mergedEtl).Length >= 4096)
                                {
                                    inputArgs = $"\"{mergedEtl}\"";
                                    mergeMode = "Tier3b_KernelMergeOnly";
                                }
                            }
                        }

                        // Tier 4/5: Ultimate bypass — pass raw unmerged ETL file(s) directly to xperf -i!
                        if (string.IsNullOrEmpty(inputArgs))
                        {
                            inputArgs = allQuoted;
                            mergeMode = "Tier5_DirectUnmergedInput";
                            AppendDiag(diagLog, $"Falling back to Tier5 direct multi-file input: {inputArgs}");
                        }
                    }
                }

                var env = new Dictionary<string, string>();
                env["_NT_SYMBOL_PATH"] = !string.IsNullOrWhiteSpace(symbolPath) ? symbolPath : "";

                // Stage 1 (Fast native C++ xperf actions): Export official heap & virtualalloc call-stack summaries
                // using -tle -tti (tolerate lost events / time inversions). Retry without -symbols if unmerged trace rejects -symbols.
                string heapTxt = Path.Combine(etwDir, "xperf_heap_stacks.txt");
                string vaTxt = Path.Combine(etwDir, "xperf_virtualalloc_stacks.txt");
                ExportXperfSummaryAction(xperfPath, inputArgs, targetPid, warmupMarkSec, "heap", "-stacks so -top 30", heapTxt, env, fullMergeWithImageId, diagLog);
                ExportXperfSummaryAction(xperfPath, inputArgs, targetPid, warmupMarkSec, "virtualalloc", "-stacks soc -top 30", vaTxt, env, fullMergeWithImageId, diagLog);

                // Stage 2 (Streaming dumper with -tle -tti -stacktimeshifting + C# ImageLoad RVA resolver)
                bool okStream = StreamParseXperfDump(
                    xperfPath, inputArgs, targetPid, warmupMarkSec, env,
                    useSymbols: fullMergeWithImageId,
                    report, toolIntervals, runT0Qpc, qpcFreq, diagLog,
                    out timelineReport, out string streamErr);

                if ((!okStream || report.TopSources.Count == 0) && fullMergeWithImageId)
                {
                    // Retry dumper without -symbols in case symbol engine errored out
                    AppendDiag(diagLog, $"Retrying StreamParseXperfDump without -symbols (prev ok={okStream}, sources={report.TopSources.Count}, err={streamErr})");
                    report.TopSources.Clear();
                    report.AttributedNativeBytes = 0;
                    okStream = StreamParseXperfDump(
                        xperfPath, inputArgs, targetPid, warmupMarkSec, env,
                        useSymbols: false,
                        report, toolIntervals, runT0Qpc, qpcFreq, diagLog,
                        out timelineReport, out streamErr);
                }

                // Stage 3 (Fallback parser on official xperf_heap_stacks.txt / xperf_virtualalloc_stacks.txt)
                if (!okStream || report.TopSources.Count == 0)
                {
                    int parsedFromActions = ParseXperfActionSummaryFiles(heapTxt, vaTxt, report);
                    AppendDiag(diagLog, $"Stage3 ParseXperfActionSummaryFiles added={parsedFromActions}");
                    if (parsedFromActions > 0)
                    {
                        report.Status = $"OK ({mergeMode} + xperf -a heap/virtualalloc 聚合)";
                    }
                    else if (!okStream)
                    {
                        report.Status = $"ETL 解析失败 ({mergeMode}): {streamErr}" + (string.IsNullOrEmpty(mergeWarn) ? "" : $" | 原始合并提示: {mergeWarn}");
                        return report;
                    }
                    else
                    {
                        report.Status = $"OK ({mergeMode}, ETL 中目标进程预热后无未释放原生块)";
                    }
                }
                else
                {
                    report.Status = mergeMode == "Tier1_FullMerge" || mergeMode == "ExistingMerged"
                        ? "OK"
                        : $"OK ({mergeMode} 兼容模式，已通过模块基址映射解析 DLL)";
                }

                report.SymbolsResolved = fullMergeWithImageId && !string.IsNullOrWhiteSpace(symbolPath);
                FinalizeCoverage(report);
                AppendDiag(diagLog, $"Done: status={report.Status}, sources={report.TopSources.Count}, attributed={report.AttributedNativeBytes}B, cov={report.AttributionCoveragePct:F1}%");
                return report;
            }
            catch (Exception ex)
            {
                report.Status = "ETW 解析异常: " + ex.Message;
                AppendDiag(diagLog, report.Status);
                return report;
            }
        }

        private sealed class LoadedModuleRange
        {
            public ulong BaseAddr;
            public ulong Size;
            public string FileName;
            public string FullPath;
        }

        private static string ResolveAddressToModule(ulong addr, List<LoadedModuleRange> modules)
        {
            for (int i = modules.Count - 1; i >= 0; i--)
            {
                var m = modules[i];
                if (addr >= m.BaseAddr && addr < m.BaseAddr + m.Size)
                {
                    return $"{m.FileName}+0x{(addr - m.BaseAddr):X}";
                }
            }
            return $"0x{addr:X}";
        }

        private static bool StreamParseXperfDump(
            string xperfPath,
            string inputArgs,
            int targetPid,
            double warmupMarkSec,
            Dictionary<string, string> extraEnv,
            bool useSymbols,
            NativeAllocTopReport report,
            List<ToolExecutionInterval> toolIntervals,
            long runT0Qpc,
            long qpcFreq,
            string diagLog,
            out ToolTimelineAttributionReport timelineReport,
            out string errorMsg)
        {
            errorMsg = "";
            timelineReport = new ToolTimelineAttributionReport
            {
                Method = "ETW_QPC_Timeline_Correlation",
                ToolCallbacksObserved = toolIntervals != null && toolIntervals.Count > 0
            };

            var active = new Dictionary<string, (string Kind, long Size, long TsUs, int Tid, List<string> Stack)>(StringComparer.Ordinal);
            var modulePaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var loadedModules = new List<LoadedModuleRange>();

            // Match both "(1234)" and space-padded "( 1234)" produced by xperf -a dumper
            var pidRx = new Regex($@"\(\s*{targetPid}\)", RegexOptions.Compiled);
            var hexAddrRx = new Regex(@"0x[0-9a-fA-F]+", RegexOptions.Compiled);

            string lastAllocKey = null;
            long firstTsUs = -1;
            long warmupUs = (long)(warmupMarkSec * 1_000_000.0);
            long totalLines = 0, virtAllocEvents = 0, heapAllocEvents = 0, stackLines = 0;

            string symFlag = useSymbols ? "-symbols " : "";
            var psi = new ProcessStartInfo(xperfPath, $"-i {inputArgs} -tle -tti {symFlag}-a dumper -stacktimeshifting")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            if (extraEnv != null)
            {
                foreach (var kv in extraEnv) psi.EnvironmentVariables[kv.Key] = kv.Value;
            }

            using (var proc = Process.Start(psi))
            {
                string stderrText = "";
                var errThread = new Thread(() => { try { stderrText = proc.StandardError.ReadToEnd(); } catch { } }) { IsBackground = true };
                errThread.Start();

                string line;
                while ((line = proc.StandardOutput.ReadLine()) != null)
                {
                    totalLines++;
                    if (line.Length < 10) continue;

                    // Track loaded module base+size+paths for BOTH PE version enrichment AND raw hex PC -> DLL+RVA fallback
                    if (line.StartsWith("ImageLoad,", StringComparison.Ordinal) || line.StartsWith("ImageDCStart,", StringComparison.Ordinal))
                    {
                        if (pidRx.IsMatch(line))
                        {
                            var parts = line.Split(',');
                            if (parts.Length >= 8)
                            {
                                string path = parts[parts.Length - 1].Trim().Trim('"');
                                if (!string.IsNullOrEmpty(path))
                                {
                                    string fname = Path.GetFileName(path);
                                    modulePaths[fname] = path;
                                    var hexes = hexAddrRx.Matches(line);
                                    if (hexes.Count >= 2 &&
                                        ulong.TryParse(hexes[0].Value.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong baseAddr) &&
                                        ulong.TryParse(hexes[1].Value.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong imgSize) &&
                                        baseAddr > 0x10000 && imgSize > 0 && imgSize < 0x80000000UL)
                                    {
                                        loadedModules.Add(new LoadedModuleRange
                                        {
                                            BaseAddr = baseAddr,
                                            Size = imgSize,
                                            FileName = fname,
                                            FullPath = path
                                        });
                                    }
                                }
                            }
                        }
                        continue;
                    }

                    // Stack frame lines associated with immediately preceding alloc event
                    if (line.StartsWith("Stack,", StringComparison.Ordinal) && lastAllocKey != null)
                    {
                        if (active.TryGetValue(lastAllocKey, out var entry))
                        {
                            var parts = line.Split(',');
                            if (parts.Length >= 4)
                            {
                                string frame = parts[parts.Length - 1].Trim();
                                if (!string.IsNullOrEmpty(frame) && entry.Stack.Count < 24)
                                {
                                    // If -symbols didn't resolve raw address (e.g. -mergeonly / Tier 5), resolve via ImageLoad [Base, Base+Size)!
                                    if (frame.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                                        !frame.Contains("!") && !frame.Contains("+") &&
                                        ulong.TryParse(frame.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong pc))
                                    {
                                        frame = ResolveAddressToModule(pc, loadedModules);
                                    }
                                    entry.Stack.Add(frame);
                                    stackLines++;
                                }
                            }
                        }
                        continue;
                    }

                    bool isVirtAlloc = line.StartsWith("VirtualAlloc,", StringComparison.Ordinal) || line.StartsWith("VAlloc,", StringComparison.Ordinal);
                    bool isVirtFree = line.StartsWith("VirtualFree,", StringComparison.Ordinal) || line.StartsWith("VFree,", StringComparison.Ordinal);
                    bool isHeapAlloc = line.StartsWith("HeapAlloc,", StringComparison.Ordinal) || line.StartsWith("HeapRealloc,", StringComparison.Ordinal) || line.StartsWith("Heap/Alloc,", StringComparison.Ordinal) || line.StartsWith("Heap/Realloc,", StringComparison.Ordinal);
                    bool isHeapFree = line.StartsWith("HeapFree,", StringComparison.Ordinal) || line.StartsWith("Heap/Free,", StringComparison.Ordinal);

                    if (!isVirtAlloc && !isVirtFree && !isHeapAlloc && !isHeapFree)
                    {
                        lastAllocKey = null;
                        continue;
                    }

                    if (!pidRx.IsMatch(line))
                    {
                        lastAllocKey = null;
                        continue;
                    }

                    var cols = line.Split(',');
                    if (cols.Length < 6) { lastAllocKey = null; continue; }

                    long.TryParse(cols[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long tsUs);
                    if (firstTsUs < 0) firstTsUs = tsUs;
                    long relUs = tsUs - firstTsUs;

                    int.TryParse(cols[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tid);

                    var hexMatches = hexAddrRx.Matches(line);
                    if (hexMatches.Count == 0) { lastAllocKey = null; continue; }

                    string kind = (isVirtAlloc || isVirtFree) ? "VirtualAlloc" : "WindowsHeap";
                    // For Heap events, hexMatches[0] is HeapHandle and hexMatches[1] is AllocAddress.
                    // For VirtualAlloc events, hexMatches[0] is BaseAddress.
                    string addrHex = (kind == "WindowsHeap" && hexMatches.Count >= 2) ? hexMatches[1].Value : hexMatches[0].Value;
                    string key = kind + ":" + addrHex;

                    if (isVirtFree || isHeapFree)
                    {
                        active.Remove(key);
                        lastAllocKey = null;
                    }
                    else
                    {
                        if (isVirtAlloc) virtAllocEvents++;
                        else heapAllocEvents++;

                        long size = 0;
                        // Extract size column: prefer explicit decimal/hex size field after address
                        for (int c = cols.Length - 1; c >= 4; c--)
                        {
                            string tok = cols[c].Trim();
                            if (tok.Equals(addrHex, StringComparison.OrdinalIgnoreCase)) continue;
                            if (tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                            {
                                if (long.TryParse(tok.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long v) && v > 0 && v < 8L * 1024 * 1024 * 1024)
                                {
                                    size = v;
                                    break;
                                }
                            }
                            else if (long.TryParse(tok, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v2) && v2 > 0 && v2 < 8L * 1024 * 1024 * 1024)
                            {
                                size = v2;
                                break;
                            }
                        }

                        // Only count AIFO allocations created after warmup mark
                        if (relUs >= warmupUs && size > 0)
                        {
                            active[key] = (kind, size, relUs, tid, new List<string>());
                            lastAllocKey = key;
                        }
                        else
                        {
                            lastAllocKey = null;
                        }
                    }
                }

                if (!proc.WaitForExit(600000))
                {
                    try { proc.Kill(); } catch { }
                    errorMsg = "xperf dumper 超时 (600s)";
                    AppendDiag(diagLog, errorMsg);
                    return false;
                }
                errThread.Join(2000);
                AppendDiag(diagLog, $"Dumper(sym={useSymbols}) rc={proc.ExitCode} lines={totalLines} modRanges={loadedModules.Count} vAlloc={virtAllocEvents} hAlloc={heapAllocEvents} stacks={stackLines} active={active.Count}");
                if (proc.ExitCode != 0 && active.Count == 0 && totalLines < 20)
                {
                    errorMsg = stderrText.Trim();
                    return false;
                }
            }

            // Aggregate outstanding AIFO allocations by (Kind, TopAppModule, TopStackSignature)
            var grouped = new Dictionary<string, (string Kind, string Mod, string TopFrame, List<string> Stack, long Bytes, long Blocks, List<long> Sizes)>(StringComparer.Ordinal);
            long totalNative = 0;

            foreach (var item in active.Values)
            {
                totalNative += item.Size;
                string topFrame = PickApplicationFrame(item.Stack);
                string mod = ExtractModuleName(topFrame);
                string sig = item.Kind + "|" + mod + "|" + topFrame;

                if (!grouped.TryGetValue(sig, out var g))
                {
                    g = (item.Kind, mod, topFrame, item.Stack, 0, 0, new List<long>());
                }
                g.Bytes += item.Size;
                g.Blocks += 1;
                if (g.Sizes.Count < 256) g.Sizes.Add(item.Size);
                grouped[sig] = g;
            }

            report.AttributedNativeBytes = totalNative;
            foreach (var g in grouped.Values.OrderByDescending(x => x.Bytes).Take(20))
            {
                modulePaths.TryGetValue(g.Mod, out string fullPath);
                string company = "";
                string fileVer = "";
                if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath))
                {
                    try
                    {
                        var fvi = FileVersionInfo.GetVersionInfo(fullPath);
                        company = fvi.CompanyName ?? "";
                        fileVer = fvi.FileVersion ?? "";
                    }
                    catch { }
                }

                long medianBlock = g.Sizes.Count > 0 ? g.Sizes.OrderBy(x => x).ElementAt(g.Sizes.Count / 2) : 0;
                string pattern = g.Blocks >= 10 ? "线性持续未释放（疑似泄漏）" : "阶梯高水位增长（疑似缓存池未封顶）";

                report.TopSources.Add(new NativeAllocSource
                {
                    AllocatorKind = g.Kind,
                    ModuleName = g.Mod,
                    ModulePath = fullPath ?? "",
                    CompanyName = company,
                    FileVersion = fileVer,
                    TopFrame = g.TopFrame,
                    CallStack = g.Stack.Take(10).ToList(),
                    NetBytes = g.Bytes,
                    OutstandingBlocks = g.Blocks,
                    TypicalBlockSizeBytes = medianBlock,
                    PatternLabel = pattern
                });
            }

            // Correlate AIFO events with tool execution intervals when available
            if (toolIntervals != null && toolIntervals.Count > 0 && active.Count > 0)
            {
                var toolMap = new Dictionary<string, ToolAttributionEntry>(StringComparer.Ordinal);
                foreach (var iv in toolIntervals)
                {
                    if (!toolMap.TryGetValue(iv.ToolPath, out var entry))
                    {
                        entry = new ToolAttributionEntry { ToolPath = iv.ToolPath };
                        toolMap[iv.ToolPath] = entry;
                    }
                    entry.Invocations++;
                    entry.MeanElapsedMs += iv.ElapsedMs;
                }
                foreach (var e in toolMap.Values)
                    if (e.Invocations > 0) e.MeanElapsedMs /= e.Invocations;

                var sortedIntervals = toolIntervals
                    .Select(iv => new
                    {
                        iv.ToolPath,
                        iv.ThreadId,
                        StartUs = (long)((iv.QpcStart - runT0Qpc) * 1_000_000.0 / Math.Max(1, qpcFreq)),
                        EndUs = (long)((iv.QpcEnd - runT0Qpc) * 1_000_000.0 / Math.Max(1, qpcFreq))
                    })
                    .OrderBy(x => x.StartUs)
                    .ToList();

                foreach (var alloc in active.Values)
                {
                    var match = sortedIntervals.FirstOrDefault(iv => iv.ThreadId == alloc.Tid && alloc.TsUs >= iv.StartUs && alloc.TsUs <= iv.EndUs);
                    if (match != null && toolMap.TryGetValue(match.ToolPath, out var te))
                    {
                        if (alloc.Kind == "VirtualAlloc") te.AttributedVirtualAllocBytes += alloc.Size;
                        else te.AttributedHeapBytes += alloc.Size;
                        string mod = ExtractModuleName(PickApplicationFrame(alloc.Stack));
                        if (!string.IsNullOrEmpty(mod) && !te.RelatedModules.Contains(mod))
                            te.RelatedModules.Add(mod);
                        timelineReport.TotalAttributedBytes += alloc.Size;
                    }
                    else
                    {
                        timelineReport.CrossThreadOrFrameworkBytes += alloc.Size;
                    }
                }

                foreach (var te in toolMap.Values)
                {
                    te.BytesPerRun = te.Invocations > 0 ? (double)te.TotalAttributedBytes / te.Invocations : 0;
                    if (te.AttributedVirtualAllocBytes > te.AttributedHeapBytes)
                        te.PrimaryCause = "原生 VirtualAlloc 大块内存增长";
                    else if (te.AttributedHeapBytes > 0)
                        te.PrimaryCause = "原生 Windows Heap 增长";
                }
                timelineReport.Tools = toolMap.Values.OrderByDescending(x => x.TotalAttributedBytes).ToList();
            }
            return true;
        }

        private static string PickApplicationFrame(List<string> stack)
        {
            if (stack == null || stack.Count == 0) return "<no-stack>";
            string[] systemPrefixes = { "ntdll.dll", "kernelbase.dll", "kernel32.dll", "ucrtbase.dll", "ucrtbased.dll", "msvcrt.dll", "vcruntime", "ntoskrnl.exe" };
            foreach (var frame in stack)
            {
                string low = frame.ToLowerInvariant();
                if (!systemPrefixes.Any(p => low.StartsWith(p)))
                    return frame;
            }
            return stack[0];
        }

        private static string ExtractModuleName(string frame)
        {
            if (string.IsNullOrEmpty(frame)) return "<unknown>";
            int idx = frame.IndexOf('!');
            if (idx > 0) return frame.Substring(0, idx).Trim();
            idx = frame.IndexOf('+');
            if (idx > 0) return frame.Substring(0, idx).Trim();
            return frame.Trim();
        }

        public static NativeAllocTopReport BuildVmRegionFallback(
            long actualNetPrivateDeltaBytes,
            List<VmRegionDiffRecord> vmDiffs,
            string reason)
        {
            var report = new NativeAllocTopReport
            {
                Engine = "VmRegionFallback (VirtualQueryEx+Heap32)",
                IsElevated = Win32Native.IsAdministrator(),
                SymbolsResolved = false,
                Status = reason,
                ActualNetPrivateDeltaBytes = actualNetPrivateDeltaBytes
            };

            long attributed = 0;
            foreach (var r in vmDiffs.Where(x => x.DeltaBytes > 0 && (x.Category == "WindowsHeap" || x.Category == "VirtualAllocPrivate" || x.Category == "MappedFile")))
            {
                attributed += r.DeltaBytes;
                long avgBlock = r.DeltaRegionCount > 0 ? r.DeltaBytes / r.DeltaRegionCount : r.DeltaBytes;
                report.TopSources.Add(new NativeAllocSource
                {
                    AllocatorKind = r.Category == "WindowsHeap" ? "WindowsHeap" : (r.Category == "VirtualAllocPrivate" ? "VirtualAlloc" : r.Category),
                    ModuleName = "(未捕获到具体 DLL 栈，按系统虚拟内存区域归类)",
                    TopFrame = $"{r.Category} [{r.SubDetail}]",
                    NetBytes = r.DeltaBytes,
                    OutstandingBlocks = Math.Max(1, r.DeltaRegionCount),
                    TypicalBlockSizeBytes = Math.Max(0, avgBlock),
                    PatternLabel = r.DeltaRegionCount >= 5 ? "线性持续未释放（疑似泄漏）" : "区域扩容/高水位增长"
                });
            }

            report.AttributedNativeBytes = attributed;
            FinalizeCoverage(report);
            return report;
        }

        private static void FinalizeCoverage(NativeAllocTopReport report)
        {
            if (report.ActualNetPrivateDeltaBytes <= 0)
            {
                report.AttributionCoveragePct = null; // nothing grew, so there is nothing to cover
                report.UnexplainedNote = "本次运行无明显净私有内存增长。";
                return;
            }
            double cov = 100.0 * report.AttributedNativeBytes / report.ActualNetPrivateDeltaBytes;
            report.AttributionCoveragePct = Math.Max(0.0, cov); // not capped: >100% means the accounting is inconsistent
            if (report.AttributionCoveragePct < 60.0)
            {
                report.UnexplainedNote = $"原生归因覆盖率仅 {report.AttributionCoveragePct:F1}%（低于 60% 告警线）。可能原因：增量来自托管堆/CLR保留段、自定义内存池复用已有大页、GPU/驱动映射内存，或未以管理员权限开启 ETW 完整栈追踪。";
            }
        }

        private static void ExportXperfSummaryAction(
            string xperfPath,
            string inputArgs,
            int targetPid,
            double warmupMarkSec,
            string actionName,
            string actionArgs,
            string outFile,
            Dictionary<string, string> env,
            bool trySymbolsFirst,
            string diagLog)
        {
            try
            {
                string rangeArg = warmupMarkSec > 1.0 ? $" -range {(long)Math.Floor(warmupMarkSec)}s 86400s" : "";
                string symArg = trySymbolsFirst ? "-symbols " : "";

                int rc = RunXperfStatic(xperfPath, $"-i {inputArgs} -o \"{outFile}\" -tle -tti {symArg}-a {actionName} -pid {targetPid} {actionArgs}{rangeArg}", 180000, out string out1, env);
                AppendDiag(diagLog, $"Action({actionName}, sym={trySymbolsFirst}, range=yes) rc={rc} size={(File.Exists(outFile) ? new FileInfo(outFile).Length : 0)}");
                if (rc != 0 || !File.Exists(outFile) || new FileInfo(outFile).Length < 32)
                {
                    // Retry without -range
                    rc = RunXperfStatic(xperfPath, $"-i {inputArgs} -o \"{outFile}\" -tle -tti {symArg}-a {actionName} -pid {targetPid} {actionArgs}", 180000, out _, env);
                    AppendDiag(diagLog, $"Action({actionName}, sym={trySymbolsFirst}, range=no) rc={rc} size={(File.Exists(outFile) ? new FileInfo(outFile).Length : 0)}");
                }
                if ((rc != 0 || !File.Exists(outFile) || new FileInfo(outFile).Length < 32) && trySymbolsFirst)
                {
                    // Retry without -symbols (works even on unmerged / -mergeonly ETLs)
                    rc = RunXperfStatic(xperfPath, $"-i {inputArgs} -o \"{outFile}\" -tle -tti -a {actionName} -pid {targetPid} {actionArgs}", 180000, out _, env);
                    AppendDiag(diagLog, $"Action({actionName}, sym=false, range=no) rc={rc} size={(File.Exists(outFile) ? new FileInfo(outFile).Length : 0)}");
                }
            }
            catch { }
        }

        private static int ParseXperfActionSummaryFiles(string heapTxt, string vaTxt, NativeAllocTopReport report)
        {
            int added = 0;
            added += ParseSingleXperfSummaryFile(heapTxt, "WindowsHeap", report);
            added += ParseSingleXperfSummaryFile(vaTxt, "VirtualAlloc", report);
            if (added > 0)
            {
                report.TopSources = report.TopSources.OrderByDescending(x => x.NetBytes).Take(20).ToList();
                report.AttributedNativeBytes = report.TopSources.Sum(x => x.NetBytes);
            }
            return added;
        }

        private static int ParseSingleXperfSummaryFile(string txtPath, string kind, NativeAllocTopReport report)
        {
            if (string.IsNullOrEmpty(txtPath) || !File.Exists(txtPath)) return 0;
            int added = 0;
            try
            {
                var lines = File.ReadAllLines(txtPath);
                var currentStack = new List<string>();
                long curOutBytes = 0;
                long curOutCount = 0;
                var outRx = new Regex(@"Outstanding[^:]*:\s*([0-9,]+)\s*,\s*([0-9,\.]+)\s*(B|KB|MB|GB|Bytes)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
                var outCommitRx = new Regex(@"Outstanding\s+(?:Commit|Size)[^:]*:\s*([0-9,\.]+)\s*(B|KB|MB|GB|Bytes)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

                Action flushBlock = () =>
                {
                    if (curOutBytes > 0 && currentStack.Count > 0)
                    {
                        string topFrame = PickApplicationFrame(currentStack);
                        string mod = ExtractModuleName(topFrame);
                        report.TopSources.Add(new NativeAllocSource
                        {
                            AllocatorKind = kind,
                            ModuleName = mod,
                            TopFrame = topFrame,
                            CallStack = currentStack.Take(10).ToList(),
                            NetBytes = curOutBytes,
                            OutstandingBlocks = Math.Max(1, curOutCount),
                            TypicalBlockSizeBytes = curOutCount > 0 ? curOutBytes / curOutCount : curOutBytes,
                            PatternLabel = curOutCount >= 10 ? "线性持续未释放（疑似泄漏）" : "阶梯高水位增长（疑似缓存池未封顶）"
                        });
                        added++;
                    }
                    currentStack.Clear();
                    curOutBytes = 0;
                    curOutCount = 0;
                };

                foreach (var raw in lines)
                {
                    string trimmed = raw.Trim();
                    if (trimmed.StartsWith("TOP ", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("----", StringComparison.Ordinal))
                    {
                        if (curOutBytes > 0 && currentStack.Count > 0) flushBlock();
                        continue;
                    }
                    var m1 = outRx.Match(trimmed);
                    if (m1.Success)
                    {
                        long.TryParse(m1.Groups[1].Value.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out curOutCount);
                        if (double.TryParse(m1.Groups[2].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                        {
                            curOutBytes = ScaleToBytes(val, m1.Groups[3].Value);
                        }
                        continue;
                    }
                    var m2 = outCommitRx.Match(trimmed);
                    if (m2.Success)
                    {
                        if (double.TryParse(m2.Groups[1].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                        {
                            curOutBytes = ScaleToBytes(val, m2.Groups[2].Value);
                        }
                        continue;
                    }
                    int bangIdx = trimmed.IndexOf('!');
                    if (bangIdx > 0 && currentStack.Count < 24 &&
                        !trimmed.StartsWith("Results ", StringComparison.OrdinalIgnoreCase) &&
                        !trimmed.StartsWith("Alloc", StringComparison.OrdinalIgnoreCase) &&
                        !trimmed.StartsWith("Realloc", StringComparison.OrdinalIgnoreCase) &&
                        !trimmed.StartsWith("Outstanding", StringComparison.OrdinalIgnoreCase) &&
                        !trimmed.StartsWith("GLOBAL", StringComparison.OrdinalIgnoreCase))
                    {
                        currentStack.Add(trimmed);
                    }
                }
                flushBlock();
            }
            catch { }
            return added;
        }

        private static long ScaleToBytes(double val, string unit)
        {
            string u = (unit ?? "").Trim().ToUpperInvariant();
            if (u == "GB") return (long)(val * 1024.0 * 1024.0 * 1024.0);
            if (u == "MB") return (long)(val * 1024.0 * 1024.0);
            if (u == "KB") return (long)(val * 1024.0);
            return (long)val;
        }

        private static int RunXperfStatic(string xperfPath, string args, int timeoutMs, out string output, Dictionary<string, string> extraEnv = null)
        {
            var psi = new ProcessStartInfo(xperfPath, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            if (extraEnv != null)
            {
                foreach (var kv in extraEnv) psi.EnvironmentVariables[kv.Key] = kv.Value;
            }
            using (var p = Process.Start(psi))
            {
                string stderr = "";
                var errThread = new Thread(() => { try { stderr = p.StandardError.ReadToEnd(); } catch { } }) { IsBackground = true };
                errThread.Start();
                string stdout = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    output = "xperf timeout";
                    return -1;
                }
                errThread.Join(2000);
                output = (stdout + "\n" + stderr).Trim();
                return p.ExitCode;
            }
        }

        public void Dispose()
        {
            if (_started && !_stopped)
            {
                _stopped = true;
                try { if (_heapStarted) RunXperfStatic(_xperfPath, $"-stop \"{_heapSessionName}\"", 5000, out _); } catch { }
                try { if (_kernelStarted) RunXperfStatic(_xperfPath, "-stop \"NT Kernel Logger\"", 5000, out _); } catch { }
            }
        }
    }
}
