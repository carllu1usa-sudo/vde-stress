using System;

namespace VdeStress.Common
{
    /// <summary>What a planned run can and cannot answer. Uses the analyzer's own thresholds, so the promise made before the run matches the verdict after it.</summary>
    public sealed class RunPlan
    {
        public bool TrendWillBeEvaluated { get; set; }
        public string CanAnswer { get; set; } = "";
        public string CannotAnswer { get; set; } = "";
        public string TimeCost { get; set; } = "";
    }

    public static class RunPlanAdvisor
    {
        public const int MinDurationSeconds = 5, MaxDurationSeconds = 7 * 86400;

        // Duration, warm-up, memory window.
        private static int[][] Steps(string mode) =>
            mode == "diagnose" ? new[] { new[] { 600, 120, 60 }, new[] { 1800, 300, 120 }, new[] { 3600, 600, 180 } }
            : mode == "bisect" ? new[] { new[] { 60, 15, 15 }, new[] { 120, 30, 20 }, new[] { 180, 45, 30 }, new[] { 300, 60, 30 }, new[] { 600, 120, 60 } }
            : mode == "reload-cycle" ? new[] { new[] { 600, 0, 30 }, new[] { 1800, 0, 30 }, new[] { 3600, 0, 30 }, new[] { 14400, 0, 30 } }
            : mode == "display-ab" ? new[] { new[] { 60, 10, 10 }, new[] { 300, 30, 30 }, new[] { 1800, 180, 120 }, new[] { 3600, 300, 180 } }
            : mode == "ui-test" ? new[] { new[] { 60, 10, 10 }, new[] { 300, 30, 30 }, new[] { 1800, 180, 120 }, new[] { 3600, 300, 180 }, new[] { 28800, 1200, 300 } }
            : mode == "editor-sweep" ? new[] { new[] { 600, 0, 30 }, new[] { 1800, 0, 30 }, new[] { 3600, 0, 30 } }
            : new[] { new[] { 60, 10, 10 }, new[] { 600, 120, 60 }, new[] { 1800, 180, 120 }, new[] { 3600, 600, 180 }, new[] { 18000, 1200, 300 }, new[] { 28800, 1200, 300 } };

        /// <summary>The durations offered as fixed choices.</summary>
        public static int[] FixedDurations(string mode) => Array.ConvertAll(Steps(mode), s => s[0]);

        /// <summary>Warm-up and memory window for any duration: those of the longest fixed choice that is not longer.</summary>
        public static void Suggest(string mode, int durationS, out int warmupS, out int windowS)
        {
            var steps = Steps(mode);
            var fit = Array.FindLast(steps, s => s[0] <= durationS);
            warmupS = fit != null ? fit[1] : steps[0][1] == 0 ? 0 : Math.Max(1, durationS / 6);
            windowS = fit != null ? fit[2] : Math.Max(2, Math.Min(steps[0][2], durationS / 6));
        }

        /// <summary>
        /// Formal runs: time between the aligning garbage collection at the end of warm-up and the start of the measurement,
        /// so that caches emptied by the collection fill up again unmeasured.
        /// </summary>
        public static double SettleSeconds(int durationS, int warmupS) =>
            durationS <= 0 ? 0 : Math.Min(60.0, Math.Max(0, durationS - warmupS) * 0.1);

        public static RunPlan Describe(string mode, int durationS, int warmupS, int windowS, int bisectMaxSteps = 24)
        {
            var defaults = new StressConfig();
            var plan = new RunPlan();
            int steadyS = Math.Max(0, durationS - warmupS - (mode == "bisect" || mode == "diagnose" ? 0 : (int)Math.Ceiling(SettleSeconds(durationS, warmupS))));
            plan.TrendWillBeEvaluated = steadyS >= defaults.TrendMinSpanSeconds
                && steadyS / Math.Max(1, windowS) >= defaults.TrendMinWindows;

            if (mode == "bisect")
            {
                plan.CanAnswer = "哪些视觉工具被禁用后内存就不再增长。";
                plan.CannotAnswer = "工具内部是哪段代码在泄漏；每轮只漏几 KB 的慢漏，短步长测不出来。";
                plan.TimeCost = $"最多 {bisectMaxSteps} 步 × {Format(durationS)} = {Format((long)bisectMaxSteps * durationS)}，另加每步加载工程的时间";
                return plan;
            }
            if (mode == "reload-cycle")
            {
                plan.CanAnswer = "每加载、关闭一次工程，进程里会不会留下没释放的内存或句柄；关闭一次通常能退回多少内存。";
                plan.CannotAnswer = "工程一直开着、连续运行时内存涨不涨。那要用标准压测。";
                plan.TimeCost = $"{Format(durationS)}，循环次数取决于加载一次要多久，至少要 {defaults.ReloadMinCycles} 次才下结论";
                return plan;
            }
            if (mode == "display-ab")
            {
                plan.CanAnswer = "开启图像显示控件后是否多出内存/GDI/USER/显存增长、渲染拖慢了多少毫秒、刷新率以及叠加图形是否白屏或偏移（M7）。";
                plan.CannotAnswer = "桌面主界面按钮和编辑窗的交互问题。那要用桌面 UI 测试（M8）。";
                plan.TimeCost = $"两组各 {Format(durationS)}（关闭显示 + 开启显示），合计约 {Format((long)durationS * 2 + 120)}";
                return plan;
            }
            if (mode == "editor-sweep")
            {
                plan.CanAnswer = "进程内直调 InsToolEditorAssistant 遍历全库 2D/3D/AI 工具或工程全部子工具编辑窗，切遍参数页与 Record 视图，同时监测 GDI/USER/内存与 ClrMD 托管窗口残留。";
                plan.CannotAnswer = "InsWorks.VDE.exe 主壳菜单与操作员模式交互。那要用桌面 UI 测试（ui-test）。";
                plan.TimeCost = "视工具/工程数量与重复轮数而定，单工程约 1~3 分钟，全库工具约 3~10 分钟";
                return plan;
            }
            if (mode == "ui-test")
            {
                plan.CanAnswer = "真实桌面主程序（InsWorks.VDE.exe）主流程是否通畅、UI 线程是否卡顿或假死、反复开关编辑窗是否残留内存/GDI/USER/窗口对象（M8）。";
                plan.CannotAnswer = "C++ 底层算法调用栈归因。发现桌面内存持续涨后，用标准压测与追因进一步定位。";
                plan.TimeCost = $"冒烟约 1 分钟；连续运行/编辑窗循环约 {Format(durationS)}";
                return plan;
            }
            if (mode == "diagnose")
            {
                plan.CanAnswer = "增长来自哪个 C# 类型、哪个 C++ DLL 和调用栈。";
                plan.CannotAnswer = "正式的速度和增长指标；追踪本身会拖慢算法，结果不计入验收。";
                plan.TimeCost = $"{Format(durationS)}，结束后还需几分钟解析追踪日志";
                return plan;
            }

            plan.TimeCost = $"{Format(durationS)}，结束后约 1 分钟拆账并生成报告";
            if (!plan.TrendWillBeEvaluated)
            {
                plan.CanAnswer = "工程能否正常加载、连续运行，有没有崩溃、卡死或结果漂移。";
                plan.CannotAnswer = "内存是否泄漏。时间太短，报告会写“未评价”。";
            }
            else if (durationS < 4 * 3600)
            {
                plan.CanAnswer = "稳定性、耗时，以及比较明显的内存增长。";
                plan.CannotAnswer = "每小时几 MiB 的慢泄漏。这个时长多半会得到“证据不足”。";
            }
            else
            {
                plan.CanAnswer = "稳定性、耗时漂移，以及每小时几 MiB 级别的内存增长。";
                plan.CannotAnswer = "具体是哪段代码在涨。发现增长后再跑追因。";
            }
            return plan;
        }

        /// <summary>Upper estimate, including loading, analysis and report.</summary>
        public static long EstimateSeconds(string mode, int durationS, int bisectMaxSteps = 24) =>
            mode == "verify" ? 0 // not known before: depends on the cases
            : mode == "editor-sweep" ? 600
            : mode == "display-ab" ? (long)durationS * 2 + 180
            : mode == "ui-test" ? durationS + 120
            : mode == "bisect" ? (long)bisectMaxSteps * (durationS + 60) : durationS + (mode == "diagnose" ? 420 : 180);

        public static string Format(long sec)
        {
            if (sec >= 3600) return sec % 3600 == 0 ? $"{sec / 3600} 小时" : $"{sec / 3600} 小时 {sec % 3600 / 60} 分钟";
            if (sec >= 60) return sec % 60 == 0 ? $"{sec / 60} 分钟" : $"{sec / 60} 分 {sec % 60} 秒";
            return $"{sec} 秒";
        }
    }
}
