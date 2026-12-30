using System;

namespace VdeStress.Common
{
    /// <summary>
    /// Pure cross-platform RGBA pixel comparison and blank/white-screen detection for M7 display testing.
    /// Platform-specific PNG/Bitmap encoding lives in Windows-only projects; math lives here so Linux tests cover it.
    /// </summary>
    public static class ImageDiffMath
    {
        public static ImageDiffResult CompareRgba(
            byte[] baselineRgba, int baseW, int baseH,
            byte[] actualRgba, int actW, int actH,
            int channelTolerance, double maxAllowedMismatchPct,
            out byte[] diffRgba)
        {
            diffRgba = null;
            var res = new ImageDiffResult
            {
                BaselineWidth = baseW,
                BaselineHeight = baseH,
                Width = actW,
                Height = actH,
                ChannelToleranceUsed = Math.Max(0, channelTolerance),
                MaxAllowedMismatchPct = Math.Max(0.0, maxAllowedMismatchPct)
            };

            if (baselineRgba == null || actualRgba == null || baseW <= 0 || baseH <= 0 || actW <= 0 || actH <= 0)
            {
                res.Comparable = false;
                res.Passed = false;
                res.Note = "图像数据为空或尺寸无效，无法逐像素比对。";
                return res;
            }

            if (baseW != actW || baseH != actH)
            {
                res.Comparable = false;
                res.Passed = false;
                res.Note = $"图像尺寸不一致：基准 {baseW}×{baseH}，本次 {actW}×{actH}。";
                return res;
            }

            int totalPixels = baseW * baseH;
            if (baselineRgba.Length < totalPixels * 4 || actualRgba.Length < totalPixels * 4)
            {
                res.Comparable = false;
                res.Passed = false;
                res.Note = "像素缓冲区长度与宽高不匹配。";
                return res;
            }

            diffRgba = new byte[totalPixels * 4];
            long sumChannelAbs = 0;
            int maxChannel = 0;
            int mismatch = 0;
            int tol = res.ChannelToleranceUsed;

            for (int p = 0; p < totalPixels; p++)
            {
                int o = p * 4;
                int dr = Math.Abs(actualRgba[o] - baselineRgba[o]);
                int dg = Math.Abs(actualRgba[o + 1] - baselineRgba[o + 1]);
                int db = Math.Abs(actualRgba[o + 2] - baselineRgba[o + 2]);
                sumChannelAbs += dr + dg + db;
                int pxMax = Math.Max(dr, Math.Max(dg, db));
                if (pxMax > maxChannel) maxChannel = pxMax;

                if (pxMax > tol)
                {
                    mismatch++;
                    // Bright red highlight on diff pixels
                    diffRgba[o] = 235;
                    diffRgba[o + 1] = 36;
                    diffRgba[o + 2] = 36;
                    diffRgba[o + 3] = 255;
                }
                else
                {
                    // Dimmed grayscale context of actual image so differences stand out clearly
                    byte gray = (byte)((actualRgba[o] * 30 + actualRgba[o + 1] * 59 + actualRgba[o + 2] * 11) / 100);
                    byte dim = (byte)(gray * 2 / 3);
                    diffRgba[o] = dim;
                    diffRgba[o + 1] = dim;
                    diffRgba[o + 2] = dim;
                    diffRgba[o + 3] = 255;
                }
            }

            res.Comparable = true;
            res.TotalPixels = totalPixels;
            res.MismatchPixels = mismatch;
            res.MaxChannelDiff = maxChannel;
            res.MeanAbsDiff = sumChannelAbs / (double)(totalPixels * 3L);
            res.MismatchPixelPct = 100.0 * mismatch / totalPixels;
            res.Passed = res.MismatchPixelPct <= res.MaxAllowedMismatchPct;
            res.Note = res.Passed
                ? $"差异像素 {res.MismatchPixelPct:F3}% ≤ 阈值 {res.MaxAllowedMismatchPct:F2}%（平均通道差 {res.MeanAbsDiff:F2}，最大差 {res.MaxChannelDiff}）。"
                : $"差异像素 {res.MismatchPixelPct:F3}% 超过阈值 {res.MaxAllowedMismatchPct:F2}%（共 {res.MismatchPixels:N0} 像素超差，最大通道差 {res.MaxChannelDiff}）。";
            return res;
        }

        /// <summary>
        /// Checks whether a rendered frame collapsed to a solid white, solid black, or uniform blank canvas.
        /// Samples up to ~64k pixels cleanly for low runtime overhead.
        /// </summary>
        public static BlankScreenCheck AnalyzeBlankScreen(byte[] rgba, int width, int height)
        {
            var chk = new BlankScreenCheck { IsBlank = true, Classification = "Empty" };
            if (rgba == null || width <= 0 || height <= 0 || rgba.Length < width * height * 4)
                return chk;

            int total = width * height;
            int step = Math.Max(1, total / 65536);
            int sampled = 0;
            double sumLum = 0;

            // Compare against center pixel to detect solid/uniform canvas
            int centerOff = ((height / 2) * width + (width / 2)) * 4;
            byte cr = rgba[centerOff], cg = rgba[centerOff + 1], cb = rgba[centerOff + 2];
            int different = 0;

            for (int p = 0; p < total; p += step)
            {
                int o = p * 4;
                byte r = rgba[o], g = rgba[o + 1], b = rgba[o + 2];
                sumLum += 0.299 * r + 0.587 * g + 0.114 * b;
                if (Math.Abs(r - cr) > 6 || Math.Abs(g - cg) > 6 || Math.Abs(b - cb) > 6)
                    different++;
                sampled++;
            }

            if (sampled == 0) return chk;
            double meanLum = sumLum / sampled;
            double nonUniform = different / (double)sampled;

            chk.MeanLuminance = meanLum;
            chk.NonUniformRatio = nonUniform;
            if (nonUniform < 0.002)
            {
                chk.IsBlank = true;
                chk.Classification = meanLum >= 245.0 ? "WhiteScreen" : meanLum <= 10.0 ? "BlackScreen" : "SolidColor";
            }
            else
            {
                chk.IsBlank = false;
                chk.Classification = "Normal";
            }
            return chk;
        }
    }
}
