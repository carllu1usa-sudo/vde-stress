using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.Diagnostics.Runtime;
using VdeStress.Common;

namespace VdeStress.Attribution
{
    public class ManagedHeapSnapshot
    {
        public string CapturedUtc { get; set; } = DateTime.UtcNow.ToString("o");
        public long TotalManagedBytes { get; set; }
        public Dictionary<string, ManagedTypeStats> Types { get; set; } = new Dictionary<string, ManagedTypeStats>(StringComparer.Ordinal);
    }

    public class ManagedTypeStats
    {
        public long Count { get; set; }
        public long TotalBytes { get; set; }
        public long LohBytes { get; set; }
    }

    public static class ClrMdManagedDiffer
    {
        /// <summary>
        /// Attaches to a live .NET Framework 4.8 x64 process via ClrMD (no admin required for same-user process),
        /// enumerates the full managed heap, and aggregates counts/bytes/LOH bytes per type.
        /// </summary>
        public static ManagedHeapSnapshot CaptureLiveSnapshot(int pid, out string statusMessage)
        {
            var snap = new ManagedHeapSnapshot();
            try
            {
                using (DataTarget dt = DataTarget.AttachToProcess(pid, suspend: true))
                {
                    var clrInfo = dt.ClrVersions.FirstOrDefault();
                    if (clrInfo == null)
                    {
                        statusMessage = "目标进程未发现 CLR 运行时";
                        return snap;
                    }
                    using (ClrRuntime runtime = clrInfo.CreateRuntime())
                    {
                        ClrHeap heap = runtime.Heap;
                        if (!heap.CanWalkHeap)
                        {
                            statusMessage = "目标 CLR 堆当前不可遍历（可能正在 GC）";
                            return snap;
                        }

                        foreach (ClrObject obj in heap.EnumerateObjects())
                        {
                            if (!obj.IsValid || obj.Type == null) continue;
                            string typeName = obj.Type.Name ?? "<unknown>";
                            long size = (long)obj.Size;
                            snap.TotalManagedBytes += size;

                            bool isLoh = false;
                            try
                            {
                                var seg = heap.GetSegmentByAddress(obj.Address);
                                if (seg != null && seg.Kind == GCSegmentKind.Large) isLoh = true;
                            }
                            catch { }

                            if (!snap.Types.TryGetValue(typeName, out var st))
                            {
                                st = new ManagedTypeStats();
                                snap.Types[typeName] = st;
                            }
                            st.Count++;
                            st.TotalBytes += size;
                            if (isLoh) st.LohBytes += size;
                        }
                    }
                }
                statusMessage = "OK";
                return snap;
            }
            catch (Exception ex)
            {
                statusMessage = "ClrMD 附加失败: " + ex.Message;
                return snap;
            }
        }

        /// <summary>
        /// Diffs two ClrMD snapshots and attaches to the live process (before exit) to resolve shortest GC Root paths
        /// for the top growing managed types.
        /// </summary>
        public static ManagedHeapDiffReport DiffAndResolveRoots(ManagedHeapSnapshot baseline, ManagedHeapSnapshot end, int livePidForRoots, int topN = 20)
        {
            var report = new ManagedHeapDiffReport
            {
                Engine = "ClrMD",
                Status = "OK",
                BaselineTotalBytes = baseline.TotalManagedBytes,
                EndTotalBytes = end.TotalManagedBytes,
                NetManagedDeltaBytes = end.TotalManagedBytes - baseline.TotalManagedBytes
            };

            var allTypes = new HashSet<string>(baseline.Types.Keys, StringComparer.Ordinal);
            foreach (var k in end.Types.Keys) allTypes.Add(k);

            var deltas = new List<ManagedTypeDelta>();
            foreach (var t in allTypes)
            {
                baseline.Types.TryGetValue(t, out var b);
                end.Types.TryGetValue(t, out var e);
                long bCnt = b?.Count ?? 0;
                long eCnt = e?.Count ?? 0;
                long bBytes = b?.TotalBytes ?? 0;
                long eBytes = e?.TotalBytes ?? 0;
                long bLoh = b?.LohBytes ?? 0;
                long eLoh = e?.LohBytes ?? 0;

                long deltaBytes = eBytes - bBytes;
                if (deltaBytes <= 0 && (eCnt - bCnt) <= 0) continue;

                deltas.Add(new ManagedTypeDelta
                {
                    TypeName = t,
                    BaselineCount = bCnt,
                    EndCount = eCnt,
                    CountDelta = eCnt - bCnt,
                    BaselineBytes = bBytes,
                    EndBytes = eBytes,
                    BytesDelta = deltaBytes,
                    LohBytesDelta = eLoh - bLoh
                });
            }

            report.TopGrowingTypes = deltas
                .OrderByDescending(x => x.BytesDelta)
                .ThenByDescending(x => x.CountDelta)
                .Take(topN)
                .ToList();

            // Resolve GC Root paths for Top 10 growing types via single bounded BFS from GC roots
            // Match instances whose size aligns with the growing allocation (avoids hitting tiny unrelated runtime pinned byte[])
            if (livePidForRoots > 0 && report.TopGrowingTypes.Count > 0)
            {
                var targetMinSizes = new Dictionary<string, ulong>(StringComparer.Ordinal);
                foreach (var item in report.TopGrowingTypes.Take(10))
                {
                    if (item.BytesDelta < 4096) continue;
                    long avgSize = item.CountDelta > 0 ? (item.BytesDelta / item.CountDelta) : item.BytesDelta;
                    ulong minMatch = (ulong)Math.Max(0, avgSize / 2);
                    targetMinSizes[item.TypeName] = minMatch;
                }
                if (targetMinSizes.Count > 0)
                {
                    var rootsFound = ResolveSampleGcRoots(livePidForRoots, targetMinSizes, maxVisited: 600000, timeoutMs: 8000);
                    foreach (var item in report.TopGrowingTypes)
                    {
                        if (rootsFound.TryGetValue(item.TypeName, out string chain))
                            item.SampleGcRootPath = chain;
                    }
                }
            }

            return report;
        }

        private static Dictionary<string, string> ResolveSampleGcRoots(int pid, Dictionary<string, ulong> targetMinSizes, int maxVisited, int timeoutMs)
        {
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var sw = Stopwatch.StartNew();
                using (DataTarget dt = DataTarget.AttachToProcess(pid, suspend: true))
                {
                    var clrInfo = dt.ClrVersions.FirstOrDefault();
                    if (clrInfo == null) return found;
                    using (ClrRuntime runtime = clrInfo.CreateRuntime())
                    {
                        ClrHeap heap = runtime.Heap;
                        if (!heap.CanWalkHeap) return found;

                        // BFS from roots: store parent pointer & label for path reconstruction
                        var parentMap = new Dictionary<ulong, (ulong ParentAddr, string Label)>(65536);
                        var queue = new Queue<ulong>(65536);

                        foreach (ClrRoot root in heap.EnumerateRoots())
                        {
                            if (root.Object.Address == 0 || !root.Object.IsValid) continue;
                            ulong addr = root.Object.Address;
                            if (parentMap.ContainsKey(addr)) continue;

                            string rootLabel = FormatRootLabel(root);
                            parentMap[addr] = (0, rootLabel);
                            queue.Enqueue(addr);
                        }

                        int visited = 0;
                        while (queue.Count > 0 && found.Count < targetMinSizes.Count && visited < maxVisited && sw.ElapsedMilliseconds < timeoutMs)
                        {
                            ulong curAddr = queue.Dequeue();
                            visited++;

                            ClrObject obj = heap.GetObject(curAddr);
                            if (!obj.IsValid || obj.Type == null) continue;
                            string typeName = obj.Type.Name ?? "";

                            if (targetMinSizes.TryGetValue(typeName, out ulong minSz) && !found.ContainsKey(typeName) && obj.Size >= minSz)
                            {
                                found[typeName] = ReconstructPath(curAddr, typeName, parentMap);
                                if (found.Count >= targetMinSizes.Count) break;
                            }

                            foreach (ClrObject child in obj.EnumerateReferences(considerDependantHandles: false))
                            {
                                if (!child.IsValid || child.Address == 0) continue;
                                if (parentMap.ContainsKey(child.Address)) continue;
                                string childType = child.Type?.Name ?? "<obj>";
                                parentMap[child.Address] = (curAddr, childType);
                                queue.Enqueue(child.Address);
                                if (parentMap.Count >= maxVisited) break;
                            }
                        }
                    }
                }
            }
            catch { }
            return found;
        }

        private static string FormatRootLabel(ClrRoot root)
        {
            string kind = root.RootKind.ToString();
            string objType = root.Object.Type?.Name ?? "";
            if (root is ClrHandle h)
                return $"[GCHandle:{h.HandleKind}] {objType}";
            return $"[{kind}] {objType}";
        }

        private static string ReconstructPath(ulong leafAddr, string leafType, Dictionary<ulong, (ulong ParentAddr, string Label)> parentMap)
        {
            var chain = new List<string>();
            ulong cur = leafAddr;
            int guard = 0;
            while (cur != 0 && guard++ < 16 && parentMap.TryGetValue(cur, out var node))
            {
                chain.Add(node.Label);
                cur = node.ParentAddr;
            }
            chain.Reverse();
            if (chain.Count == 0 || !chain[chain.Count - 1].Equals(leafType, StringComparison.Ordinal))
                chain.Add(leafType);
            return string.Join(" -> ", chain);
        }
    }
}
