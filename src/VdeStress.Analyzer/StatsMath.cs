using System;
using System.Collections.Generic;
using System.Linq;

namespace VdeStress.Analyzer
{
    public static class StatsMath
    {
        /// <summary>
        /// R-7 / NumPy linear interpolation quantile (0..1).
        /// </summary>
        public static double PercentileLinearR7(IReadOnlyList<double> sortedValues, double p)
        {
            if (sortedValues == null || sortedValues.Count == 0) return 0.0;
            if (sortedValues.Count == 1) return sortedValues[0];
            double clamped = Math.Max(0.0, Math.Min(1.0, p));
            double h = clamped * (sortedValues.Count - 1);
            int lo = (int)Math.Floor(h);
            int hi = Math.Min(sortedValues.Count - 1, lo + 1);
            double frac = h - lo;
            return sortedValues[lo] + frac * (sortedValues[hi] - sortedValues[lo]);
        }

        public static double Mean(IReadOnlyList<double> values)
        {
            if (values == null || values.Count == 0) return 0.0;
            double sum = 0;
            for (int i = 0; i < values.Count; i++) sum += values[i];
            return sum / values.Count;
        }

        public static double StdDev(IReadOnlyList<double> values)
        {
            if (values == null || values.Count < 2) return 0.0;
            double m = Mean(values);
            double ss = 0;
            for (int i = 0; i < values.Count; i++)
            {
                double d = values[i] - m;
                ss += d * d;
            }
            return Math.Sqrt(ss / (values.Count - 1));
        }

        public static double Median(IReadOnlyList<double> values)
        {
            if (values == null || values.Count == 0) return 0.0;
            var s = values.OrderBy(x => x).ToList();
            return PercentileLinearR7(s, 0.5);
        }

        public static double Mad(IReadOnlyList<double> values)
        {
            if (values == null || values.Count == 0) return 0.0;
            double med = Median(values);
            var devs = values.Select(v => Math.Abs(v - med)).OrderBy(x => x).ToList();
            return PercentileLinearR7(devs, 0.5);
        }

        public class RegressionResult
        {
            public double Slope { get; set; }
            public double Intercept { get; set; }
            public double R2 { get; set; }
            public double OlsSe { get; set; }
            public double HacSe { get; set; }
            public double HacCiLow { get; set; }
            public double HacCiHigh { get; set; }
        }

        /// <summary>
        /// OLS linear regression with Newey-West / HAC autocorrelation-robust standard error and 95% CI.
        /// Accounts for serial correlation across rolling memory trough windows (v1.2 requirement FR-ANA-02).
        /// </summary>
        public static RegressionResult OlsWithNeweyWestHac(IReadOnlyList<double> x, IReadOnlyList<double> y)
        {
            var res = new RegressionResult();
            int n = Math.Min(x.Count, y.Count);
            if (n < 2) return res;

            double mx = Mean(x);
            double my = Mean(y);
            double sxx = 0, sxy = 0, syy = 0;
            for (int i = 0; i < n; i++)
            {
                double dx = x[i] - mx;
                double dy = y[i] - my;
                sxx += dx * dx;
                sxy += dx * dy;
                syy += dy * dy;
            }
            if (sxx <= 1e-18) return res;

            double slope = sxy / sxx;
            double intercept = my - slope * mx;
            double sse = 0;
            var residuals = new double[n];
            for (int i = 0; i < n; i++)
            {
                double r = y[i] - (intercept + slope * x[i]);
                residuals[i] = r;
                sse += r * r;
            }

            res.Slope = slope;
            res.Intercept = intercept;
            res.R2 = syy > 1e-18 ? Math.Max(0.0, 1.0 - sse / syy) : 0.0;

            if (n <= 2)
            {
                // Two points fit any line exactly; they say nothing about the error. NaN = "no interval".
                res.HacCiLow = double.NaN;
                res.HacCiHigh = double.NaN;
                return res;
            }

            double mse = sse / (n - 2);
            res.OlsSe = Math.Sqrt(Math.Max(0.0, mse / sxx));

            // Newey-West HAC variance for slope estimator:
            // Var_HAC(beta1) = [ sum_t (dx_t * e_t)^2 + 2 * sum_{l=1..L} w_l * sum_{t=l..n-1} (dx_t * e_t)(dx_{t-l} * e_{t-l}) ] / (sxx^2)
            // with finite-sample correction n / (n - 2)
            int lag = Math.Max(1, Math.Min(n - 2, (int)Math.Floor(4.0 * Math.Pow(n / 100.0, 2.0 / 9.0))));
            var z = new double[n];
            for (int i = 0; i < n; i++) z[i] = (x[i] - mx) * residuals[i];

            double omega = 0;
            for (int i = 0; i < n; i++) omega += z[i] * z[i];

            for (int l = 1; l <= lag; l++)
            {
                double w = 1.0 - (double)l / (lag + 1.0); // Bartlett kernel
                double cov = 0;
                for (int t = l; t < n; t++) cov += z[t] * z[t - l];
                omega += 2.0 * w * cov;
            }

            // Finite sample adjustment; ensure HAC SE is never smaller than white-noise floor due to negative lag noise
            double varHac = (omega * ((double)n / (n - 2))) / (sxx * sxx);
            double seHac = Math.Sqrt(Math.Max(0.0, varHac));
            res.HacSe = Math.Max(seHac, res.OlsSe * 0.5);

            double tCrit = TQuantile975(n - 2);
            res.HacCiLow = slope - tCrit * res.HacSe;
            res.HacCiHigh = slope + tCrit * res.HacSe;
            return res;
        }

        /// <summary>
        /// Theil-Sen robust median pairwise slope with Sen's exact non-parametric 95% CI.
        /// </summary>
        public static (double Slope, double CiLow, double CiHigh) TheilSenWithCi(IReadOnlyList<double> x, IReadOnlyList<double> y)
        {
            int n = Math.Min(x.Count, y.Count);
            if (n < 2) return (0, 0, 0);

            var slopes = new List<double>(n * (n - 1) / 2);
            for (int i = 0; i < n; i++)
            {
                for (int j = i + 1; j < n; j++)
                {
                    double dx = x[j] - x[i];
                    if (Math.Abs(dx) > 1e-12)
                        slopes.Add((y[j] - y[i]) / dx);
                }
            }
            if (slopes.Count == 0) return (0, 0, 0);
            slopes.Sort();
            double med = PercentileLinearR7(slopes, 0.5);

            if (n < 4) return (med, slopes[0], slopes[slopes.Count - 1]);

            // Sen's 95% CI: C_alpha = 1.96 * sqrt(n*(n-1)*(2n+5)/18)
            double cAlpha = 1.96 * Math.Sqrt(n * (n - 1.0) * (2.0 * n + 5.0) / 18.0);
            int m1 = Math.Max(0, (int)Math.Floor((slopes.Count - cAlpha) / 2.0));
            int m2 = Math.Min(slopes.Count - 1, (int)Math.Ceiling((slopes.Count + cAlpha) / 2.0));
            return (med, slopes[m1], slopes[m2]);
        }

        /// <summary>
        /// Two-sided 95% Student-t critical value approximation (df >= 1).
        /// </summary>
        private static double TQuantile975(int df)
        {
            double[] table =
            {
                12.706, 4.303, 3.182, 2.776, 2.571, 2.447, 2.365, 2.306, 2.262, 2.228,
                2.201, 2.179, 2.160, 2.145, 2.131, 2.120, 2.110, 2.101, 2.093, 2.086,
                2.080, 2.074, 2.069, 2.064, 2.060, 2.056, 2.052, 2.048, 2.045, 2.042
            };
            if (df <= 0) return 1.96;
            if (df <= table.Length) return table[df - 1];
            // Cornish-Fisher approximation for df > 30
            return 1.95996 + 2.37227 / df + 2.8225 / (df * df);
        }

        /// <summary>
        /// Estimates dominant sawtooth GC/reclaim cycle period (in seconds) via local drop detection on private memory series.
        /// </summary>
        public static double EstimateSawtoothPeriodSeconds(IReadOnlyList<double> elapsedS, IReadOnlyList<double> privateMiB)
        {
            int n = Math.Min(elapsedS.Count, privateMiB.Count);
            if (n < 20) return 0.0;
            double std = StdDev(privateMiB);
            if (std < 0.5) return 0.0;

            var dropTimes = new List<double>();
            double dropThreshold = Math.Max(2.0, std * 0.75);
            for (int i = 1; i < n; i++)
            {
                if (privateMiB[i - 1] - privateMiB[i] >= dropThreshold)
                {
                    if (dropTimes.Count == 0 || (elapsedS[i] - dropTimes[dropTimes.Count - 1]) >= 10.0)
                        dropTimes.Add(elapsedS[i]);
                }
            }
            if (dropTimes.Count < 3) return 0.0;
            var gaps = new List<double>();
            for (int i = 1; i < dropTimes.Count; i++) gaps.Add(dropTimes[i] - dropTimes[i - 1]);
            return Median(gaps);
        }
    }
}
