using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VdeStress.Common;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace VdeStress.Gui
{
    internal static class Theme
    {
        public static void Apply(bool dark)
        {
            ApplicationThemeManager.Apply(dark ? ApplicationTheme.Dark : ApplicationTheme.Light, WindowBackdropType.None, true);
            Set("PageBrush", dark ? "#1F1F1F" : "#FFFFFF");
            Set("LineBrush", dark ? "#3A3A38" : "#E3E3E0");
            Set("SelectedBrush", dark ? "#2B2F36" : "#F0F4FA");
            Set("SeriesBrush", dark ? "#338CED" : "#257DE0");
            Set("SeriesAltBrush", dark ? "#7A7A74" : "#A5A59F");
            Set("StGood", dark ? "#4FC763" : "#0A7D1C");
            Set("StWarn", dark ? "#F0B43C" : "#8A5A00");
            Set("StBad", dark ? "#F08080" : "#C22B2C");
            Set("StUnsure", dark ? "#B3A6F5" : "#5C4BB0");
            Set("StNone", dark ? "#A3A39C" : "#6B6B66");
        }

        private static void Set(string key, string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            Application.Current.Resources[key] = b;
        }

        public static string StatusBrushKey(string status)
        {
            switch (status)
            {
                case VerdictStatus.Green: return "StGood";
                case VerdictStatus.Yellow: return "StWarn";
                case VerdictStatus.Red: return "StBad";
                case VerdictStatus.Inconclusive: return "StUnsure";
                default: return "StNone";
            }
        }

        public static string StatusText(string status)
        {
            switch (status)
            {
                case VerdictStatus.Green: return "正常";
                case VerdictStatus.Yellow: return "需关注";
                case VerdictStatus.Red: return "异常";
                case VerdictStatus.Inconclusive: return "证据不足";
                case VerdictStatus.NotEvaluated: return "未评价";
                case VerdictStatus.Info: return "已定位";
                default: return status;
            }
        }

        /// <summary>Same shapes as in the HTML report: the state is readable without colour.</summary>
        public static FrameworkElement StatusIcon(string status, double size)
        {
            string d;
            DoubleCollection dash = null;
            const string circle = "M2,10 A8,8 0 1 1 18,10 A8,8 0 1 1 2,10 ";
            switch (status)
            {
                case VerdictStatus.Green: d = circle + "M6.5,10.3 L8.9,12.7 13.5,7.7"; break;
                case VerdictStatus.Yellow: d = "M10,2.5 L18,17 2,17 Z M10,8 L10,12 M10,14.3 L10,14.5"; break;
                case VerdictStatus.Red: d = "M6.7,2 L13.3,2 18,6.7 18,13.3 13.3,18 6.7,18 2,13.3 2,6.7 Z M7.3,7.3 L12.7,12.7 M12.7,7.3 L7.3,12.7"; break;
                case VerdictStatus.Inconclusive: d = circle + "M7.8,8 A2.3,2.3 0 1 1 11.1,10.1 C10.3,10.5 10,10.9 10,11.7 M10,14.1 L10,14.3"; break;
                case VerdictStatus.NotEvaluated: d = circle; dash = new DoubleCollection { 1.5, 1.65 }; break;
                default: d = circle + "M7.5,10 A2.5,2.5 0 1 1 12.5,10 A2.5,2.5 0 1 1 7.5,10"; break;
            }
            var grid = new Grid { Width = 20, Height = 20 };
            grid.Children.Add(Stroke(d, status, dash));
            if (status == VerdictStatus.NotEvaluated) grid.Children.Add(Stroke("M7,10 L13,10", status, null));
            return new Viewbox { Width = size, Height = size, Child = grid, VerticalAlignment = VerticalAlignment.Center };
        }

        private static System.Windows.Shapes.Path Stroke(string d, string status, DoubleCollection dash)
        {
            var p = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(d),
                StrokeThickness = 2,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeDashArray = dash
            };
            p.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, StatusBrushKey(status));
            return p;
        }
    }
}
