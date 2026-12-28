using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using VdeStress.Common;

namespace VdeStress.Gui
{
    /// <summary>Private bytes over the whole run: one line plus a band from the lowest to the highest value per bucket.</summary>
    public sealed class MemoryChart : FrameworkElement
    {
        private const double Left = 58, Right = 10, Top = 22, Bottom = 26;
        private int _hover = -1;

        public LiveSeries Series { get; set; }
        /// <summary>End of warm-up on the same time axis as the series; NaN while unknown.</summary>
        public double WarmupEnd { get; set; } = double.NaN;
        /// <summary>First iteration. Loading the project is left out from then on: its jump would flatten everything after it.</summary>
        public double RunStart { get; set; } = double.NaN;

        private IReadOnlyList<LivePoint> Visible()
        {
            var all = Series?.Points;
            if (all == null || double.IsNaN(RunStart)) return all;
            var run = all.Where(p => p.T >= RunStart).ToList();
            return run.Count >= 2 ? run : all;
        }

        private Brush Res(string key) => (Brush)FindResource(key);

        private FormattedText Text(string s, Brush b, double size = 12) =>
            new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface((FontFamily)FindResource("AppFont"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                size, b, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // hit-testing for hover
            var muted = Res("TextFillColorSecondaryBrush");
            var pts = Visible();
            if (pts == null || pts.Count < 2 || w < 150 || h < 90)
            {
                var wait = Text("开始采样后显示内存曲线", muted, 13);
                dc.DrawText(wait, new Point((w - wait.Width) / 2, (h - wait.Height) / 2));
                return;
            }

            double t0 = pts[0].T, t1 = Math.Max(t0 + 1, pts[pts.Count - 1].T);
            double lo = double.MaxValue, hi = double.MinValue;
            foreach (var p in pts) { lo = Math.Min(lo, p.Min); hi = Math.Max(hi, p.Max); }
            double span = Math.Max(hi - lo, Math.Max(1, hi * 0.002));
            lo = Math.Max(0, lo - span * 0.08);
            hi += span * 0.08;

            double X(double t) => Left + (t - t0) / (t1 - t0) * (w - Left - Right);
            double Y(double v) => h - Bottom - (v - lo) / (hi - lo) * (h - Top - Bottom);

            var grid = new Pen(Res("LineBrush"), 1);
            double step = NiceStep((hi - lo) / 4);
            for (double v = Math.Ceiling(lo / step) * step; v <= hi; v += step)
            {
                double y = Math.Round(Y(v)) + 0.5;
                dc.DrawLine(grid, new Point(Left, y), new Point(w - Right, y));
                var t = Text(v.ToString(step < 1 ? "N1" : "N0", CultureInfo.InvariantCulture), muted);
                dc.DrawText(t, new Point(Left - 8 - t.Width, y - t.Height / 2));
            }
            var unit = Text("MiB", muted);
            dc.DrawText(unit, new Point(Left - 8 - unit.Width, 0));

            double tick = TimeStep((t1 - t0) / Math.Max(2, Math.Floor((w - Left - Right) / 110)));
            for (double t = 0; t <= t1 - t0; t += tick)
            {
                var label = Text(TimeLabel(t), muted);
                dc.DrawText(label, new Point(Math.Min(X(t0 + t) - label.Width / 2, w - label.Width), h - Bottom + 6));
            }

            if (!double.IsNaN(WarmupEnd) && WarmupEnd > t0)
            {
                double x = X(Math.Min(WarmupEnd, t1));
                dc.PushOpacity(0.12);
                dc.DrawRectangle(muted, null, new Rect(Left, Top, x - Left, h - Top - Bottom));
                dc.Pop();
                var note = Text("预热", muted);
                if (x - Left > note.Width + 10) dc.DrawText(note, new Point(Left + 6, Top + 3));
            }

            var series = Res("SeriesBrush");
            dc.PushOpacity(0.28);
            dc.DrawGeometry(series, null, Band(pts, X, Y));
            dc.Pop();
            dc.DrawGeometry(null, new Pen(series, 2) { LineJoin = PenLineJoin.Round }, Line(pts, X, Y));

            if (_hover >= 0 && _hover < pts.Count) DrawHover(dc, pts[_hover], t0, X, Y, w, h);
        }

        private static Geometry Line(IReadOnlyList<LivePoint> pts, Func<double, double> x, Func<double, double> y)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(x(pts[0].T), y(pts[0].Last)), false, false);
                for (int i = 1; i < pts.Count; i++) c.LineTo(new Point(x(pts[i].T), y(pts[i].Last)), true, true);
            }
            g.Freeze();
            return g;
        }

        private static Geometry Band(IReadOnlyList<LivePoint> pts, Func<double, double> x, Func<double, double> y)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(x(pts[0].T), y(pts[0].Max)), true, true);
                for (int i = 1; i < pts.Count; i++) c.LineTo(new Point(x(pts[i].T), y(pts[i].Max)), false, false);
                for (int i = pts.Count - 1; i >= 0; i--) c.LineTo(new Point(x(pts[i].T), y(pts[i].Min)), false, false);
            }
            g.Freeze();
            return g;
        }

        private void DrawHover(DrawingContext dc, LivePoint p, double t0, Func<double, double> x, Func<double, double> y, double w, double h)
        {
            double px = x(p.T);
            dc.DrawLine(new Pen(Res("TextFillColorSecondaryBrush"), 1), new Point(px, Top), new Point(px, h - Bottom));
            dc.DrawEllipse(Res("SeriesBrush"), new Pen(Res("PageBrush"), 2), new Point(px, y(p.Last)), 5, 5);
            string range = p.Max - p.Min >= 0.05 ? $"\n范围 {p.Min:N1} 到 {p.Max:N1}" : "";
            var t = Text($"{p.Last:N1} MiB\n{TimeSpan.FromSeconds(Math.Max(0, p.T - t0)):h\\:mm\\:ss}\n物理内存 {p.Aux:N1}{range}", Res("TextFillColorPrimaryBrush"), 13);
            var box = new Rect(px + 12, Top + 4, t.Width + 20, t.Height + 14);
            if (box.Right > w) box.X = px - 12 - box.Width;
            dc.DrawRoundedRectangle(Res("PageBrush"), new Pen(Res("ControlStrokeColorDefaultBrush"), 1), box, 5, 5);
            dc.DrawText(t, new Point(box.X + 10, box.Y + 7));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var pts = Visible();
            if (pts == null || pts.Count < 2) return;
            double t0 = pts[0].T, t1 = pts[pts.Count - 1].T;
            double t = t0 + (e.GetPosition(this).X - Left) / Math.Max(1, ActualWidth - Left - Right) * (t1 - t0);
            int a = 0, b = pts.Count - 1;
            while (b - a > 1)
            {
                int m = (a + b) / 2;
                if (pts[m].T < t) a = m; else b = m;
            }
            _hover = Math.Abs(pts[a].T - t) < Math.Abs(pts[b].T - t) ? a : b;
            InvalidateVisual();
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            _hover = -1;
            InvalidateVisual();
        }

        private static double NiceStep(double raw)
        {
            double mag = Math.Pow(10, Math.Floor(Math.Log10(raw))), r = raw / mag;
            return (r <= 1 ? 1 : r <= 2 ? 2 : r <= 5 ? 5 : 10) * mag;
        }

        private static double TimeStep(double raw)
        {
            foreach (int s in new[] { 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200 })
                if (s >= raw) return s;
            return 86400;
        }

        private static string TimeLabel(double s) =>
            s >= 3600 ? $"{s / 3600:0.#} 小时" : s >= 60 ? $"{s / 60:0.#} 分" : $"{s:0} 秒";
    }
}
