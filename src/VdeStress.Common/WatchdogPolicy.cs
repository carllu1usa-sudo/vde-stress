using System;

namespace VdeStress.Common
{
    /// <summary>
    /// Decides when a Host process must be killed. Pure logic (no OS calls), shared by the external Sampler and by the
    /// controller's backstop. Every phase of the Host's life has a deadline: load, run, and post-run.
    /// </summary>
    public sealed class WatchdogPolicy
    {
        private enum Phase { Load, Run, PostRun }

        private readonly StressConfig _config;
        private readonly double _freq;
        private Phase _phase = Phase.Load;
        private long _phaseStartQpc = -1;
        private int _memLimitHits;

        public WatchdogPolicy(StressConfig config, long qpcFrequency)
        {
            _config = config;
            _freq = Math.Max(1, qpcFrequency);
        }

        private static Phase PhaseOf(SharedRunState s)
        {
            if (s.FormalSealed != 0) return Phase.PostRun;
            switch ((RunStateCode)s.StateCode)
            {
                case RunStateCode.Initializing:
                case RunStateCode.Loading:
                    return Phase.Load;
                case RunStateCode.Running:
                    return Phase.Run;
                default:
                    return Phase.PostRun;
            }
        }

        /// <param name="privateBytes">Current private bytes, or null when the caller does not measure memory.</param>
        /// <param name="freeDiskGiB">Free space on the output drive, or null when not measured on this tick.</param>
        /// <returns>The reason to kill, or null to keep going.</returns>
        public string Evaluate(SharedRunState shared, long nowQpc, long? privateBytes, double? freeDiskGiB)
        {
            var phase = PhaseOf(shared);
            if (_phaseStartQpc < 0 || phase != _phase)
            {
                _phase = phase;
                _phaseStartQpc = nowQpc;
            }
            double inPhaseS = (nowQpc - _phaseStartQpc) / _freq;

            switch (phase)
            {
                case Phase.Load:
                    if (_config.LoadTimeoutSeconds > 0 && inPhaseS >= _config.LoadTimeoutSeconds)
                        return $"加载工程超时（{inPhaseS:F0}s 内未进入首轮运行，阈值 {_config.LoadTimeoutSeconds}s；常见原因：授权或缺件弹窗等待点击、硬件初始化卡住）";
                    break;

                case Phase.Run:
                    if (_config.SingleRunTimeoutSeconds > 0 && shared.RunInProgress != 0 && shared.LastRunStartQpc > 0)
                    {
                        double runS = (nowQpc - shared.LastRunStartQpc) / _freq;
                        if (runS >= _config.SingleRunTimeoutSeconds)
                            return $"单轮执行超时（已持续 {runS:F1}s >= 阈值 {_config.SingleRunTimeoutSeconds}s，iter={shared.Iteration}）";
                    }
                    if (_config.StallTimeoutSeconds > 0 && shared.LastHeartbeatQpc > 0)
                    {
                        double stallS = (nowQpc - shared.LastHeartbeatQpc) / _freq;
                        if (stallS >= _config.StallTimeoutSeconds)
                            return $"进程无进展停滞超时（已停滞 {stallS:F1}s >= 阈值 {_config.StallTimeoutSeconds}s，iter={shared.Iteration}）";
                    }
                    if (_config.DurationSeconds > 0 && _config.MaxTotalDurationBufferSeconds > 0)
                    {
                        double limitS = (double)_config.DurationSeconds + _config.MaxTotalDurationBufferSeconds;
                        if (inPhaseS >= limitS)
                            return $"总运行时长超过安全上限（{inPhaseS:F1}s >= {limitS:F0}s）";
                    }
                    break;

                case Phase.PostRun:
                    if (_config.PostRunTimeoutSeconds > 0 && inPhaseS >= _config.PostRunTimeoutSeconds)
                        return $"收尾阶段超时（压测数据已完整封存，但拆账或释放工程 {inPhaseS:F0}s 未结束，阈值 {_config.PostRunTimeoutSeconds}s；常见原因：ToolBlock.Dispose() 死锁）";
                    break;
            }

            if (privateBytes.HasValue && _config.MemoryHardLimitGiB > 0)
            {
                double gib = privateBytes.Value / (1024.0 * 1024.0 * 1024.0);
                _memLimitHits = gib >= _config.MemoryHardLimitGiB ? _memLimitHits + 1 : 0;
                if (_memLimitHits >= Math.Max(1, _config.MemoryHardLimitConsecutiveHits))
                    return $"私有提交内存连续 {_memLimitHits} 次超硬上限（{gib:F2} GiB >= {_config.MemoryHardLimitGiB:F2} GiB）";
            }

            if (freeDiskGiB.HasValue && _config.MinFreeDiskGiB > 0 && freeDiskGiB.Value < _config.MinFreeDiskGiB)
                return $"磁盘可用空间不足（{freeDiskGiB.Value:F2} GiB < {_config.MinFreeDiskGiB:F2} GiB）";

            return null;
        }
    }
}
