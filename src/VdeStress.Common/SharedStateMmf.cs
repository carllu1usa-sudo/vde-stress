using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace VdeStress.Common
{
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct SharedRunState
    {
        public uint Magic; // 0x56444553 ("VDES")
        public int Version; // 1
        public int HostPid;
        public int StateCode;
        public int Iteration;
        public int RunInProgress;
        public int StopRequested; // read-only view: filled by SharedStateChannel.Read() from the controller-owned field
        public int FormalSealed;
        public long QpcT0;
        public long QpcFreq;
        public long LastRunStartQpc;
        public long LastRunEndQpc;
        public long LastHeartbeatQpc;
        public double LastElapsedMs;
        public int Gen2Count; // full garbage collections in the Host; lets the Sampler mark the true memory floor
    }

    /// <summary>
    /// Cross-process run state. Every field has exactly ONE writer, so no process can overwrite another's signal:
    ///   [0 .. sizeof(SharedRunState))  written by the Host only (the controller fills it once, before the Host starts)
    ///   [StopOffset]                   written by the controller / `stop` command only
    ///   [WatchdogOffset]               written by the Sampler watchdog only
    /// The Host rewrites its whole block several times per iteration. When the stop flag lived inside that block,
    /// a stop request survived only if it happened to land between the Host's read and its next write.
    /// </summary>
    public sealed class SharedStateChannel : IDisposable
    {
        public const uint ExpectedMagic = 0x56444553;
        private const int StopOffset = 192;
        private const int WatchdogOffset = 256;
        private const int Capacity = 512;
        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _accessor;

        private SharedStateChannel(MemoryMappedFile mmf)
        {
            _mmf = mmf;
            _accessor = mmf.CreateViewAccessor(0, Capacity);
        }

        public static SharedStateChannel Create(string name)
        {
            return Initialize(MemoryMappedFile.CreateOrOpen(name, Capacity));
        }

        /// <summary>Anonymous channel for single-process use (tests).</summary>
        public static SharedStateChannel CreateAnonymous()
        {
            return Initialize(MemoryMappedFile.CreateNew(null, Capacity));
        }

        private static SharedStateChannel Initialize(MemoryMappedFile mmf)
        {
            var ch = new SharedStateChannel(mmf);
            var init = new SharedRunState
            {
                Magic = ExpectedMagic,
                Version = 1,
                QpcFreq = Win32Native.GetQpcFrequency(),
                QpcT0 = Win32Native.GetQpcTicks(),
                LastHeartbeatQpc = Win32Native.GetQpcTicks()
            };
            ch.Write(ref init);
            return ch;
        }

        public static SharedStateChannel OpenExisting(string name)
        {
            var mmf = MemoryMappedFile.OpenExisting(name);
            return new SharedStateChannel(mmf);
        }

        /// <summary>Host-owned block. StopRequested / watchdog state are deliberately not reachable from here.</summary>
        public void Write(ref SharedRunState state)
        {
            _accessor.Write(0, ref state);
        }

        public SharedRunState Read()
        {
            _accessor.Read(0, out SharedRunState s);
            s.StopRequested = _accessor.ReadInt32(StopOffset);
            if (_accessor.ReadInt32(WatchdogOffset) != 0) s.StateCode = (int)RunStateCode.WatchdogKilled;
            return s;
        }

        public bool IsStopRequested => _accessor.ReadInt32(StopOffset) != 0;

        public void RequestStop()
        {
            _accessor.Write(StopOffset, 1);
            _accessor.Flush();
        }

        public void MarkWatchdogKilled()
        {
            _accessor.Write(WatchdogOffset, 1);
            _accessor.Flush();
        }

        public void Dispose()
        {
            _accessor?.Dispose();
            _mmf?.Dispose();
        }
    }
}
