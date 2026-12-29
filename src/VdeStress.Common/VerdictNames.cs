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
                default: return dimension;
            }
        }
    }
}
