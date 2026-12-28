using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using VdeStress.Common;

namespace VdeStress.Attribution
{
    public class VmSnapshot
    {
        public string CapturedUtc { get; set; } = DateTime.UtcNow.ToString("o");
        public Dictionary<string, (long Bytes, int Count)> Buckets { get; set; } = new Dictionary<string, (long, int)>(StringComparer.Ordinal);
    }

    public class HandleSnapshot
    {
        public string CapturedUtc { get; set; } = DateTime.UtcNow.ToString("o");
        public Dictionary<string, int> TypeCounts { get; set; } = new Dictionary<string, int>(StringComparer.Ordinal);
    }

    public class ClrCounterSnapshot
    {
        public long ManagedLiveBytes { get; set; }
        public long ClrCommittedBytes { get; set; }
        public long ClrReservedBytes { get; set; }
        public long ClrLohBytes { get; set; }
        public int Gen0Count { get; set; }
        public int Gen1Count { get; set; }
        public int Gen2Count { get; set; }
        public bool Available { get; set; }
    }

    public static class VmAndHandleInspector
    {
        private static string SizeBucket(long sizeBytes)
        {
            if (sizeBytes < 64 * 1024) return "<64KB";
            if (sizeBytes < 1024 * 1024) return "64KB-1MB";
            if (sizeBytes < 16 * 1024 * 1024) return "1MB-16MB";
            return ">=16MB";
        }

        private static void AddBucket(Dictionary<string, (long Bytes, int Count)> map, string category, string subDetail, long bytes)
        {
            string key = category + "|" + subDetail;
            if (map.TryGetValue(key, out var cur))
                map[key] = (cur.Bytes + bytes, cur.Count + 1);
            else
                map[key] = (bytes, 1);
        }

        public static VmSnapshot CaptureVmSnapshot(int pid)
        {
            var snap = new VmSnapshot();
            var heapBases = new HashSet<ulong>();

            // Enumerate OS heap list for target process so we can distinguish WindowsHeap vs direct VirtualAlloc
            IntPtr hHeapSnap = Win32Native.CreateToolhelp32Snapshot(Win32Native.TH32CS_SNAPHEAPLIST, (uint)pid);
            if (hHeapSnap != IntPtr.Zero && hHeapSnap != new IntPtr(-1))
            {
                try
                {
                    var hl = new Win32Native.HEAPLIST32 { dwSize = (UIntPtr)Marshal.SizeOf(typeof(Win32Native.HEAPLIST32)) };
                    if (Win32Native.Heap32ListFirst(hHeapSnap, ref hl))
                    {
                        do
                        {
                            heapBases.Add(hl.th32HeapID.ToUInt64());
                        } while (Win32Native.Heap32ListNext(hHeapSnap, ref hl));
                    }
                }
                catch { }
                finally
                {
                    Win32Native.CloseHandle(hHeapSnap);
                }
            }

            IntPtr hProc = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_INFORMATION | Win32Native.PROCESS_VM_READ, false, pid);
            if (hProc == IntPtr.Zero) return snap;

            try
            {
                ulong addr = 0;
                const ulong maxAddr = 0x7FFFFFFEFFFFUL;
                int mbiSize = Marshal.SizeOf(typeof(Win32Native.MEMORY_BASIC_INFORMATION));
                var sbFile = new StringBuilder(512);

                // First pass: collect AllocationBase -> total committed size & characteristics
                var allocTotals = new Dictionary<ulong, (long CommittedBytes, uint Type, int RegionCount, bool IsGuardStack, string MappedName)>();

                while (addr < maxAddr)
                {
                    UIntPtr ret = Win32Native.VirtualQueryEx(hProc, (IntPtr)(long)addr, out var mbi, (UIntPtr)mbiSize);
                    if (ret == UIntPtr.Zero) break;

                    ulong regionSize = mbi.RegionSize.ToUInt64();
                    if (regionSize == 0) break;

                    if (mbi.State == Win32Native.MEM_COMMIT)
                    {
                        ulong allocBase = (ulong)mbi.AllocationBase.ToInt64();
                        bool isGuard = (mbi.Protect & 0x100) != 0; // PAGE_GUARD

                        if (!allocTotals.TryGetValue(allocBase, out var entry))
                        {
                            string mapped = "";
                            if (mbi.Type == Win32Native.MEM_IMAGE || mbi.Type == Win32Native.MEM_MAPPED)
                            {
                                sbFile.Clear();
                                if (Win32Native.GetMappedFileName(hProc, mbi.BaseAddress, sbFile, (uint)sbFile.Capacity) > 0)
                                    mapped = Path.GetFileName(sbFile.ToString());
                            }
                            entry = (0, mbi.Type, 0, isGuard, mapped);
                        }
                        entry.CommittedBytes += (long)regionSize;
                        entry.RegionCount += 1;
                        if (isGuard) entry.IsGuardStack = true;
                        allocTotals[allocBase] = entry;
                    }

                    ulong next = addr + regionSize;
                    if (next <= addr) break;
                    addr = next;
                }

                foreach (var kv in allocTotals)
                {
                    var e = kv.Value;
                    if (e.Type == Win32Native.MEM_IMAGE)
                    {
                        AddBucket(snap.Buckets, "ImageDll", string.IsNullOrEmpty(e.MappedName) ? "(unnamed)" : e.MappedName, e.CommittedBytes);
                    }
                    else if (e.Type == Win32Native.MEM_MAPPED)
                    {
                        AddBucket(snap.Buckets, "MappedFile", string.IsNullOrEmpty(e.MappedName) ? "(anonymous-section)" : e.MappedName, e.CommittedBytes);
                    }
                    else if (e.Type == Win32Native.MEM_PRIVATE)
                    {
                        if (e.IsGuardStack)
                            AddBucket(snap.Buckets, "ThreadStack", SizeBucket(e.CommittedBytes), e.CommittedBytes);
                        else if (HeapRegions.IsHeap(kv.Key, e.CommittedBytes, heapBases, ReadMemory(hProc, kv.Key, HeapRegions.HeaderSize), a => ReadPointer(hProc, a)))
                            AddBucket(snap.Buckets, "WindowsHeap", $"HeapBase_{SizeBucket(e.CommittedBytes)}", e.CommittedBytes);
                        else
                            AddBucket(snap.Buckets, "VirtualAllocPrivate", SizeBucket(e.CommittedBytes), e.CommittedBytes);
                    }
                    else
                    {
                        AddBucket(snap.Buckets, "OtherPrivate", SizeBucket(e.CommittedBytes), e.CommittedBytes);
                    }
                }
            }
            finally
            {
                Win32Native.CloseHandle(hProc);
            }

            return snap;
        }

        private static byte[] ReadMemory(IntPtr hProc, ulong address, int size)
        {
            var buf = new byte[size];
            return Win32Native.ReadProcessMemory(hProc, (IntPtr)(long)address, buf, (UIntPtr)(uint)size, out var read) && read.ToUInt64() == (ulong)size ? buf : null;
        }

        private static ulong? ReadPointer(IntPtr hProc, ulong address)
        {
            var b = ReadMemory(hProc, address, 8);
            return b == null ? (ulong?)null : BitConverter.ToUInt64(b, 0);
        }

        public static List<VmRegionDiffRecord> DiffVmSnapshots(VmSnapshot baseline, VmSnapshot end)
        {
            var keys = new HashSet<string>(baseline.Buckets.Keys, StringComparer.Ordinal);
            foreach (var k in end.Buckets.Keys) keys.Add(k);

            var list = new List<VmRegionDiffRecord>();
            foreach (var k in keys)
            {
                baseline.Buckets.TryGetValue(k, out var b);
                end.Buckets.TryGetValue(k, out var e);
                long delta = e.Bytes - b.Bytes;
                int deltaCnt = e.Count - b.Count;
                if (delta == 0 && deltaCnt == 0 && e.Bytes < 1024 * 1024) continue;
                var parts = k.Split(new[] { '|' }, 2);
                list.Add(new VmRegionDiffRecord
                {
                    Category = parts[0],
                    SubDetail = parts.Length > 1 ? parts[1] : "",
                    BaselineBytes = b.Bytes,
                    EndBytes = e.Bytes,
                    DeltaBytes = delta,
                    BaselineRegionCount = b.Count,
                    EndRegionCount = e.Count,
                    DeltaRegionCount = deltaCnt
                });
            }
            return list.OrderByDescending(x => x.DeltaBytes).ToList();
        }

        public static HandleSnapshot CaptureHandleSnapshot(int pid)
        {
            var snap = new HandleSnapshot();
            IntPtr hTarget = Win32Native.OpenProcess(Win32Native.PROCESS_DUP_HANDLE | Win32Native.PROCESS_QUERY_INFORMATION, false, pid);
            if (hTarget == IntPtr.Zero) return snap;

            int bufSize = 4 * 1024 * 1024;
            IntPtr buf = IntPtr.Zero;
            var typeIndexToName = new Dictionary<ushort, string>();

            try
            {
                uint status;
                int retLen = 0;
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    buf = Marshal.AllocHGlobal(bufSize);
                    status = Win32Native.NtQuerySystemInformation(Win32Native.SystemExtendedHandleInformation, buf, bufSize, out retLen);
                    if (status == Win32Native.STATUS_INFO_LENGTH_MISMATCH)
                    {
                        Marshal.FreeHGlobal(buf);
                        buf = IntPtr.Zero;
                        bufSize = Math.Max(bufSize * 2, retLen + 1024 * 1024);
                        continue;
                    }
                    if (status != 0) return snap;
                    break;
                }

                if (buf == IntPtr.Zero) return snap;

                long handleCount = Marshal.ReadIntPtr(buf).ToInt64();
                int headerSize = IntPtr.Size * 2;
                int entrySize = Marshal.SizeOf(typeof(Win32Native.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX));
                IntPtr curProc = Process.GetCurrentProcess().Handle;
                IntPtr typeBuf = Marshal.AllocHGlobal(2048);

                try
                {
                    for (long i = 0; i < handleCount; i++)
                    {
                        IntPtr entryPtr = new IntPtr(buf.ToInt64() + headerSize + i * entrySize);
                        var entry = Marshal.PtrToStructure<Win32Native.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>(entryPtr);
                        if ((int)entry.UniqueProcessId.ToUInt64() != pid) continue;

                        if (!typeIndexToName.TryGetValue(entry.ObjectTypeIndex, out string typeName))
                        {
                            typeName = $"Type#{entry.ObjectTypeIndex}";
                            IntPtr srcHandle = (IntPtr)(long)entry.HandleValue.ToUInt64();
                            if (pid == Process.GetCurrentProcess().Id)
                            {
                                if (Win32Native.NtQueryObject(srcHandle, Win32Native.ObjectTypeInformation, typeBuf, 2048, out _) == 0)
                                {
                                    var us = Marshal.PtrToStructure<Win32Native.UNICODE_STRING>(typeBuf);
                                    if (us.Length > 0 && us.Buffer != IntPtr.Zero)
                                        typeName = Marshal.PtrToStringUni(us.Buffer, us.Length / 2);
                                }
                            }
                            else if (Win32Native.DuplicateHandle(hTarget, srcHandle, curProc, out IntPtr dup, 0, false, 2 /* DUPLICATE_SAME_ACCESS */))
                            {
                                try
                                {
                                    if (Win32Native.NtQueryObject(dup, Win32Native.ObjectTypeInformation, typeBuf, 2048, out _) == 0)
                                    {
                                        var us = Marshal.PtrToStructure<Win32Native.UNICODE_STRING>(typeBuf);
                                        if (us.Length > 0 && us.Buffer != IntPtr.Zero)
                                            typeName = Marshal.PtrToStringUni(us.Buffer, us.Length / 2);
                                    }
                                }
                                finally
                                {
                                    Win32Native.CloseHandle(dup);
                                }
                            }
                            if (!typeName.StartsWith("Type#", StringComparison.Ordinal))
                                typeIndexToName[entry.ObjectTypeIndex] = typeName;
                        }

                        if (snap.TypeCounts.TryGetValue(typeName, out int c))
                            snap.TypeCounts[typeName] = c + 1;
                        else
                            snap.TypeCounts[typeName] = 1;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(typeBuf);
                }
            }
            catch { }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                Win32Native.CloseHandle(hTarget);
            }

            return snap;
        }

        public static List<HandleTypeDiffRecord> DiffHandleSnapshots(HandleSnapshot baseline, HandleSnapshot end)
        {
            var keys = new HashSet<string>(baseline.TypeCounts.Keys, StringComparer.Ordinal);
            foreach (var k in end.TypeCounts.Keys) keys.Add(k);
            var list = new List<HandleTypeDiffRecord>();
            foreach (var k in keys)
            {
                baseline.TypeCounts.TryGetValue(k, out int b);
                end.TypeCounts.TryGetValue(k, out int e);
                list.Add(new HandleTypeDiffRecord
                {
                    TypeName = k,
                    BaselineCount = b,
                    EndCount = e,
                    DeltaCount = e - b
                });
            }
            return list.OrderByDescending(x => x.DeltaCount).ThenByDescending(x => x.EndCount).ToList();
        }

        public static ClrCounterSnapshot CaptureClrCounters(int pid)
        {
            var snap = new ClrCounterSnapshot();
            try
            {
                if (!PerformanceCounterCategory.Exists(".NET CLR Memory")) return snap;
                var cat = new PerformanceCounterCategory(".NET CLR Memory");
                string matchedInstance = null;
                foreach (var inst in cat.GetInstanceNames())
                {
                    if (inst.Equals("_Global_", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        using (var pcPid = new PerformanceCounter(".NET CLR Memory", "Process ID", inst, true))
                        {
                            if ((int)pcPid.RawValue == pid)
                            {
                                matchedInstance = inst;
                                break;
                            }
                        }
                    }
                    catch { }
                }
                if (matchedInstance == null) return snap;

                long ReadRaw(string counterName)
                {
                    try
                    {
                        using (var pc = new PerformanceCounter(".NET CLR Memory", counterName, matchedInstance, true))
                            return pc.RawValue;
                    }
                    catch { return 0; }
                }

                snap.ManagedLiveBytes = ReadRaw("# Bytes in all Heaps");
                snap.ClrCommittedBytes = ReadRaw("# Total committed Bytes");
                snap.ClrReservedBytes = ReadRaw("# Total reserved Bytes");
                snap.ClrLohBytes = ReadRaw("Large Object Heap size");
                snap.Gen0Count = (int)ReadRaw("# Gen 0 Collections");
                snap.Gen1Count = (int)ReadRaw("# Gen 1 Collections");
                snap.Gen2Count = (int)ReadRaw("# Gen 2 Collections");
                snap.Available = true;
            }
            catch { }
            return snap;
        }

        /// <returns>null when Windows exposes no per-process GPU counters (or reading them failed); a real 0 means "no GPU memory used".</returns>
        public static (double DedicatedMb, double SharedMb)? CaptureGpuMemoryMb(int pid)
        {
            double ded = 0, sh = 0;
            try
            {
                if (!PerformanceCounterCategory.Exists("GPU Process Memory")) return null;
                var cat = new PerformanceCounterCategory("GPU Process Memory");
                string prefix = $"pid_{pid}_";
                foreach (var inst in cat.GetInstanceNames())
                {
                    if (!inst.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        using (var pcDed = new PerformanceCounter("GPU Process Memory", "Dedicated Usage", inst, true))
                        using (var pcSh = new PerformanceCounter("GPU Process Memory", "Shared Usage", inst, true))
                        {
                            ded += pcDed.RawValue / (1024.0 * 1024.0);
                            sh += pcSh.RawValue / (1024.0 * 1024.0);
                        }
                    }
                    catch (InvalidOperationException) { } // instance disappeared between enumeration and read
                }
            }
            catch { return null; }
            return (ded, sh);
        }
    }
}
