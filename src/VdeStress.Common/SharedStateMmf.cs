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
        public int StopRequested;
        public int FormalSealed;
        public long QpcT0;
        public long QpcFreq;
        public long LastRunStartQpc;
        public long LastRunEndQpc;
        public long LastHeartbeatQpc;
        public double LastElapsedMs;
    }

    public sealed class SharedStateChannel : IDisposable
    {
        public const uint ExpectedMagic = 0x56444553;
        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _accessor;

        private SharedStateChannel(MemoryMappedFile mmf)
        {
            _mmf = mmf;
            _accessor = mmf.CreateViewAccessor(0, Marshal.SizeOf(typeof(SharedRunState)));
        }

        public static SharedStateChannel Create(string name)
        {
            var mmf = MemoryMappedFile.CreateOrOpen(name, Marshal.SizeOf(typeof(SharedRunState)));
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

        public void Write(ref SharedRunState state)
        {
            _accessor.Write(0, ref state);
        }

        public SharedRunState Read()
        {
            _accessor.Read(0, out SharedRunState s);
            return s;
        }

        public void RequestStop()
        {
            var s = Read();
            s.StopRequested = 1;
            Write(ref s);
        }

        public void Dispose()
        {
            _accessor?.Dispose();
            _mmf?.Dispose();
        }
    }
}
