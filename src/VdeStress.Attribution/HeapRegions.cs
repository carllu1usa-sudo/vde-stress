using System;
using System.Collections.Generic;

namespace VdeStress.Attribution
{
    /// <summary>
    /// Tells whether a private memory region belongs to a Windows heap. A growing heap reserves further segments, and large
    /// blocks get a region of their own; neither starts at the address that the heap list reports. Looking only at that
    /// address files most heap growth under "allocated directly with VirtualAlloc" and sends the reader the wrong way.
    /// </summary>
    public static class HeapRegions
    {
        /// <summary>Bytes needed from the start of a region (x64 layout).</summary>
        public const int HeaderSize = 0x40;

        private const uint SegmentSignature = 0xFFEEFFEE;     // _HEAP_SEGMENT.SegmentSignature
        private const uint SegmentHeapSignature = 0xDDEEDDEE; // _SEGMENT_HEAP.Signature

        /// <param name="header">First <see cref="HeaderSize"/> bytes of the region, or null if unreadable.</param>
        /// <param name="readPointer">Reads a pointer from the target process; null if that fails.</param>
        public static bool IsHeap(ulong regionBase, long committedBytes, ICollection<ulong> heapBases, byte[] header, Func<ulong, ulong?> readPointer)
        {
            if (heapBases.Contains(regionBase)) return true;
            if (header == null || header.Length < HeaderSize) return false;

            uint signature = BitConverter.ToUInt32(header, 0x10);
            if (signature == SegmentSignature && heapBases.Contains(BitConverter.ToUInt64(header, 0x28))) return true;
            if (signature == SegmentHeapSignature) return true;

            // _HEAP_VIRTUAL_ALLOC_ENTRY: list links, then the committed and reserved size of this very region.
            // The size and the back link both have to fit, so ordinary data does not pass by accident.
            ulong next = BitConverter.ToUInt64(header, 0x00), previous = BitConverter.ToUInt64(header, 0x08);
            ulong commit = BitConverter.ToUInt64(header, 0x20), reserve = BitConverter.ToUInt64(header, 0x28);
            if (next < 0x10000 || previous < 0x10000 || commit != (ulong)committedBytes || reserve < commit) return false;
            return readPointer(next + 8) == regionBase && readPointer(previous) == regionBase;
        }
    }
}
