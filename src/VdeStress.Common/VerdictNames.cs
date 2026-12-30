namespace VdeStress.Common
{
    /// <summary>Plain names for the six dimensions. The stored keys stay as they are, so older results remain readable.</summary>
    public static class VerdictNames
    {
        public static string For(string dimension)
        {
            switch (dimension)
            {
                case "稳定性": return "运行稳定性";
                case "内存安全水位": return "内存峰值";
                case "内存增长趋势": return "内存是否泄漏";
                case "内存增长归因": return "增长来源";
                case "速度与阶段慢态": return "算法耗时";
                case "结果一致性": return "算法结果";
                case "重复加载残留": return "反复加载";
                case "渲染稳定性": return "渲染稳定性";
                case "显示资源泄漏": return "显示资源泄漏";
                case "渲染耗时与帧率": return "渲染耗时与帧率";
                case "叠加图形比对": return "叠加图形比对";
                case "UI 进程稳定性": return "桌面进程稳定性";
                case "UI 主流程": return "桌面主流程";
                case "UI 线程响应": return "界面响应时间";
                case "编辑窗泄漏": return "编辑窗开关泄漏";
                case "长时间内存与句柄": return "桌面内存与句柄";
                case "编辑器巡检通过率": return "编辑器巡检通过率";
                case "编辑器内存与句柄泄漏": return "编辑器内存与句柄";
                case "托管窗口对象残留": return "窗口对象残留(ClrMD)";
                default: return dimension;
            }
        }
    }
}
