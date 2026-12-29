using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using VdeStress.Common;

namespace VdeStress.Attribution
{
    public class EtwMarker
    {
        public string Name { get; set; } = "";
        public long QpcBefore { get; set; }
        public long QpcAfter { get; set; }
    }

    /// <summary>
    /// Everything needed to place trace events on the same clock as the run. Trace timestamps count from the start of the
    /// trace, which the run cannot observe, so the Host leaves marks in the trace itself: a few allocations of
    /// recognisable size whose QPC time it writes down. Saved as etw-context.json so a trace can be parsed again later.
    /// </summary>
    public class EtwContext
    {
        public const string FileName = "etw-context.json";
        public const string MarkerFileName = "etw-markers.json";

        public long QpcFrequency { get; set; }
        /// <summary>Around the start of the first trace session; the fallback when no mark is found. 0 = unknown.</summary>
        public long SessionStartQpcBefore { get; set; }
        public long SessionStartQpcAfter { get; set; }
        /// <summary>Allocations before this moment belong to loading and warm-up. 0 = unknown.</summary>
        public long WarmupQpc { get; set; }
        /// <summary>Events after this moment belong to the tear-down of the project and are ignored. 0 = no limit.</summary>
        public long EndQpc { get; set; }
        /// <summary>Only for traces recorded before marks existed.</summary>
        public double WarmupSecondsFallback { get; set; }
        public List<EtwMarker> Markers { get; set; } = new List<EtwMarker>();
        /// <summary>When each run began, in order. Empty for traces recorded before this was kept.</summary>
        public List<long> RunStartQpc { get; set; } = new List<long>();
    }

    public static class EtwMarkers
    {
        public const string Warmup = "WarmupEnd";
        public const string End = "MeasurementEnd";

        private const int Page = 4096;
        // Both sequences share the first two sizes; the last one says which mark it is. Nothing else is likely to
        // request exactly these three sizes in this order.
        internal static readonly long[] HeapPrefix = { 52361, 52379 };
        internal static readonly long[] VirtualPrefix = { 603L * Page, 607L * Page };
        internal const long HeapWarmup = 52387, HeapEnd = 52391;
        internal const long VirtualWarmup = 613L * Page, VirtualEnd = 617L * Page;

        [DllImport("kernel32.dll")] private static extern IntPtr GetProcessHeap();
        [DllImport("kernel32.dll")] private static extern IntPtr HeapAlloc(IntPtr heap, uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll")] private static extern bool HeapFree(IntPtr heap, uint flags, IntPtr p);
        [DllImport("kernel32.dll")] private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);
        [DllImport("kernel32.dll")] private static extern bool VirtualFree(IntPtr address, UIntPtr size, uint type);

        /// <summary>Called by the Host in its own process. Everything allocated here is freed before returning.</summary>
        public static EtwMarker Emit(string name)
        {
            bool warm = name == Warmup;
            IntPtr heap = GetProcessHeap();
            var m = new EtwMarker { Name = name, QpcBefore = Win32Native.GetQpcTicks() };
            foreach (long size in new[] { HeapPrefix[0], HeapPrefix[1], warm ? HeapWarmup : HeapEnd })
            {
                IntPtr p = HeapAlloc(heap, 0, (UIntPtr)(ulong)size);
                if (p != IntPtr.Zero) HeapFree(heap, 0, p);
            }
            foreach (long size in new[] { VirtualPrefix[0], VirtualPrefix[1], warm ? VirtualWarmup : VirtualEnd })
            {
                IntPtr p = VirtualAlloc(IntPtr.Zero, (UIntPtr)(ulong)size, 0x3000 /* COMMIT|RESERVE */, 0x04 /* READWRITE */);
                if (p != IntPtr.Zero) VirtualFree(p, UIntPtr.Zero, 0x8000 /* RELEASE */);
            }
            m.QpcAfter = Win32Native.GetQpcTicks();
            return m;
        }
    }
}
