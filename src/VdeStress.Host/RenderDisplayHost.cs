using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using VdeStress.Common;

namespace VdeStress.Host
{
    /// <summary>
    /// Fast, leak-free System.Drawing.Bitmap <-> RGBA byte[] conversion for M7 display snapshot diffing.
    /// </summary>
    internal static class BitmapPixelCodec
    {
        public static byte[] ToRgba(Bitmap src, out int width, out int height)
        {
            width = src.Width;
            height = src.Height;
            using (var argb = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(argb))
                    g.DrawImage(src, 0, 0, width, height);

                var rect = new Rectangle(0, 0, width, height);
                var data = argb.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int stride = Math.Abs(data.Stride);
                    byte[] raw = new byte[stride * height];
                    Marshal.Copy(data.Scan0, raw, 0, raw.Length);
                    byte[] rgba = new byte[width * height * 4];
                    for (int y = 0; y < height; y++)
                    {
                        int rowSrc = y * stride;
                        int rowDst = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            // Format32bppArgb in memory (little-endian) is B, G, R, A
                            rgba[rowDst + x * 4] = raw[rowSrc + x * 4 + 2];
                            rgba[rowDst + x * 4 + 1] = raw[rowSrc + x * 4 + 1];
                            rgba[rowDst + x * 4 + 2] = raw[rowSrc + x * 4];
                            rgba[rowDst + x * 4 + 3] = raw[rowSrc + x * 4 + 3];
                        }
                    }
                    return rgba;
                }
                finally { argb.UnlockBits(data); }
            }
        }

        public static byte[] LoadPngRgba(string path, out int width, out int height)
        {
            using (var bmp = new Bitmap(path))
                return ToRgba(bmp, out width, out height);
        }

        public static void SaveRgbaPng(byte[] rgba, int width, int height, string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                var rect = new Rectangle(0, 0, width, height);
                var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int stride = Math.Abs(data.Stride);
                    byte[] raw = new byte[stride * height];
                    for (int y = 0; y < height; y++)
                    {
                        int rowSrc = y * width * 4;
                        int rowDst = y * stride;
                        for (int x = 0; x < width; x++)
                        {
                            raw[rowDst + x * 4] = rgba[rowSrc + x * 4 + 2];
                            raw[rowDst + x * 4 + 1] = rgba[rowSrc + x * 4 + 1];
                            raw[rowDst + x * 4 + 2] = rgba[rowSrc + x * 4];
                            raw[rowDst + x * 4 + 3] = rgba[rowSrc + x * 4 + 3];
                        }
                    }
                    Marshal.Copy(raw, 0, data.Scan0, raw.Length);
                }
                finally { bmp.UnlockBits(data); }
                bmp.Save(path, ImageFormat.Png);
            }
        }
    }

    /// <summary>
    /// Hosts a real Windows display window on the Host's STA thread for M7 testing:
    /// - On VDE: instantiates Insnex.Vision2D.Controls.InsRecordDisplayControl inside a WinForms Form,
    ///   pushes CreateLastRunRecord() every run, refreshes, checks blank screen, and saves snapshots.
    /// - On Mock: renders a real WinForms GDI+ frame with overlays (and optional GDI leak / shift / white-screen faults).
    /// </summary>
    internal sealed class RenderDisplaySession : IDisposable
    {
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(uint crColor);

        private readonly StressConfig _config;
        private readonly string _displayDir;
        private readonly bool _isMock;
        private readonly int _width;
        private readonly int _height;
        private readonly List<double> _renderMs = new List<double>();
        private readonly List<IntPtr> _leakedGdiHandles = new List<IntPtr>();
        private readonly StreamWriter _framesWriter;

        private Form _form;
        private Control _vdeRecordDisplay;
        private PropertyInfo _recordProp;
        private PropertyInfo _recordNamesProp;
        private MethodInfo _refreshMethod;
        private MethodInfo _fitImageMethod;
        private MethodInfo _showRecordByIndexMethod;
        private MethodInfo _snapCanvasMethod;
        private MethodInfo _snapImageMethod;

        private PictureBox _mockPicture;
        private Bitmap _mockCanvas;

        private bool _firstRecordSelected;
        private int _renderedFrames;
        private int _renderErrors;
        private int _blankFrames;
        private byte[] _firstRgba;
        private int _firstW, _firstH;
        private byte[] _lastRgba;
        private int _lastW, _lastH;
        private BlankScreenCheck _firstCheck;
        private BlankScreenCheck _lastCheck;
        private string _firstSnapPath = "";
        private string _lastSnapPath = "";
        private List<string> _recordNames = new List<string>();
        private readonly List<string> _warnings = new List<string>();
        private string _rendererName = "";

        public RenderDisplaySession(StressConfig config, string runDir)
        {
            _config = config;
            _isMock = string.Equals(config.TargetKind, "mock", StringComparison.OrdinalIgnoreCase);
            _width = Math.Max(160, config.RenderSnapshotWidth > 0 ? config.RenderSnapshotWidth : 640);
            _height = Math.Max(120, config.RenderSnapshotHeight > 0 ? config.RenderSnapshotHeight : 480);
            _displayDir = Path.Combine(runDir, "display");
            Directory.CreateDirectory(_displayDir);

            string framesCsv = Path.Combine(_displayDir, "render-frames.csv");
            _framesWriter = new StreamWriter(new FileStream(framesCsv, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
            _framesWriter.WriteLine("seq,render_ms,snapshot_checked,is_blank,classification");
            _framesWriter.Flush();

            InitializeWindow();
        }

        private void InitializeWindow()
        {
            _form = new Form
            {
                Text = _isMock ? "VDE Stress Mock Display (M7)" : "VDE Stress Record Display (M7)",
                ClientSize = new Size(_width, _height),
                FormBorderStyle = FormBorderStyle.FixedToolWindow,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(24, 24),
                Opacity = 0.05 // Real visible HWND so WinForms/Skia/GDI renders cleanly without stealing screen focus
            };

            if (_isMock)
            {
                _rendererName = "MockWinFormsGdiDisplay";
                _mockPicture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.StretchImage };
                _mockCanvas = new Bitmap(_width, _height, PixelFormat.Format32bppArgb);
                _mockPicture.Image = _mockCanvas;
                _form.Controls.Add(_mockPicture);
            }
            else
            {
                string vdeRoot = string.IsNullOrWhiteSpace(_config.VdeRoot)
                    ? (Environment.GetEnvironmentVariable("INSWORKS_VDEROOT") ?? "")
                    : _config.VdeRoot;
                string refDir = Path.Combine(vdeRoot, "ReferencedAssemblies");
                string ctrlDll = Path.Combine(refDir, "Insnex.Vision2D.Controls.dll");
                if (!File.Exists(ctrlDll))
                    throw new FileNotFoundException("未找到显示控件程序集 Insnex.Vision2D.Controls.dll", ctrlDll);

                var ctrlAsm = Assembly.LoadFrom(ctrlDll);
                var rdcType = ctrlAsm.GetType("Insnex.Vision2D.Controls.InsRecordDisplayControl", throwOnError: true);
                _vdeRecordDisplay = (Control)Activator.CreateInstance(rdcType);
                _vdeRecordDisplay.Dock = DockStyle.Fill;
                _form.Controls.Add(_vdeRecordDisplay);

                _recordProp = rdcType.GetProperty("Record", BindingFlags.Public | BindingFlags.Instance);
                _recordNamesProp = rdcType.GetProperty("RecordNames", BindingFlags.Public | BindingFlags.Instance);
                _refreshMethod = rdcType.GetMethod("RefreshDisplay", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                _fitImageMethod = rdcType.GetMethod("FitImage", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                _showRecordByIndexMethod = rdcType.GetMethod("ShowRecordByIndex", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null);
                _snapCanvasMethod = rdcType.GetMethod("GenerateSnapshotCanvasSize", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(double), typeof(double) }, null);
                _snapImageMethod = rdcType.GetMethod("GenerateSnapshotImage", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int), typeof(bool) }, null);
                _rendererName = "Insnex.Vision2D.Controls.InsRecordDisplayControl";
            }

            _form.Show();
            Application.DoEvents();
        }

        public double RenderFrame(int seq, object lastRunRecord, bool forceCaptureSnapshot)
        {
            long q0 = Win32Native.GetQpcTicks();
            bool checkFrame = forceCaptureSnapshot || seq == 1 || (seq % 50 == 0);
            bool isBlank = false;
            string cls = "";

            try
            {
                if (_isMock)
                {
                    RenderMockFrame(seq);
                }
                else
                {
                    if (lastRunRecord != null && _recordProp != null)
                    {
                        _recordProp.SetValue(_vdeRecordDisplay, lastRunRecord);
                        if (!_firstRecordSelected)
                        {
                            try { _showRecordByIndexMethod?.Invoke(_vdeRecordDisplay, new object[] { 0 }); } catch { }
                            try { _fitImageMethod?.Invoke(_vdeRecordDisplay, null); } catch { }
                            try
                            {
                                if (_recordNamesProp?.GetValue(_vdeRecordDisplay) is string[] names && names.Length > 0)
                                    _recordNames = names.ToList();
                            }
                            catch { }
                            _firstRecordSelected = true;
                        }
                        _refreshMethod?.Invoke(_vdeRecordDisplay, null);
                        Application.DoEvents();
                    }
                    else
                    {
                        _warnings.Add($"第 {seq} 轮未返回有效 InsRecord。");
                    }
                }

                _renderedFrames++;

                if (checkFrame)
                {
                    using (var bmp = CaptureCurrentBitmap())
                    {
                        if (bmp != null)
                        {
                            byte[] rgba = BitmapPixelCodec.ToRgba(bmp, out int w, out int h);
                            var chk = ImageDiffMath.AnalyzeBlankScreen(rgba, w, h);
                            isBlank = chk.IsBlank;
                            cls = chk.Classification;
                            if (isBlank) _blankFrames++;

                            if (_firstRgba == null)
                            {
                                _firstRgba = rgba;
                                _firstW = w;
                                _firstH = h;
                                _firstCheck = chk;
                                _firstSnapPath = Path.Combine(_displayDir, "snapshot-first.png");
                                bmp.Save(_firstSnapPath, ImageFormat.Png);
                            }
                            _lastRgba = rgba;
                            _lastW = w;
                            _lastH = h;
                            _lastCheck = chk;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _renderErrors++;
                if (_warnings.Count < 20)
                    _warnings.Add($"第 {seq} 轮渲染异常: {(ex.InnerException ?? ex).Message}");
            }

            long q1 = Win32Native.GetQpcTicks();
            double ms = (q1 - q0) * 1000.0 / Math.Max(1, Win32Native.GetQpcFrequency());
            _renderMs.Add(ms);

            _framesWriter.WriteLine(string.Join(",",
                seq.ToString(CultureInfo.InvariantCulture),
                ms.ToString("F3", CultureInfo.InvariantCulture),
                checkFrame ? "1" : "0",
                isBlank ? "1" : "0",
                Utilities.CsvEscape(cls)));
            if (seq % 20 == 0 || checkFrame) _framesWriter.Flush();

            return ms;
        }

        private void RenderMockFrame(int seq)
        {
            var opt = _config.Mock ?? new MockScenarioOptions();
            bool blank = opt.MockBlankScreenAfterRun > 0 && seq >= opt.MockBlankScreenAfterRun;

            using (var g = Graphics.FromImage(_mockCanvas))
            {
                if (blank)
                {
                    g.Clear(Color.White);
                }
                else
                {
                    g.Clear(Color.FromArgb(24, 28, 36));
                    // Deterministic synthetic inspection image + ROI + crosshair + overlay labels
                    using (var gridPen = new Pen(Color.FromArgb(46, 54, 68), 1))
                    {
                        for (int x = 40; x < _width; x += 40) g.DrawLine(gridPen, x, 0, x, _height);
                        for (int y = 40; y < _height; y += 40) g.DrawLine(gridPen, 0, y, _width, y);
                    }
                    int shift = opt.MockOverlayShiftPx;
                    using (var partBrush = new SolidBrush(Color.FromArgb(148, 163, 184)))
                        g.FillRectangle(partBrush, 140, 100, 360, 260);
                    using (var roiPen = new Pen(Color.LimeGreen, 3))
                        g.DrawRectangle(roiPen, 165 + shift, 125 + shift, 310, 210);
                    using (var crossPen = new Pen(Color.DeepSkyBlue, 2))
                    {
                        int cx = 320 + shift, cy = 230 + shift;
                        g.DrawLine(crossPen, cx - 28, cy, cx + 28, cy);
                        g.DrawLine(crossPen, cx, cy - 28, cx, cy + 28);
                        g.DrawEllipse(crossPen, cx - 45, cy - 45, 90, 90);
                    }
                }
            }

            if (opt.MockGdiLeakPerRender > 0)
            {
                for (int i = 0; i < opt.MockGdiLeakPerRender; i++)
                {
                    IntPtr hBrush = CreateSolidBrush((uint)(0x00102030 + (seq & 0xFF)));
                    if (hBrush != IntPtr.Zero) _leakedGdiHandles.Add(hBrush);
                }
            }

            _mockPicture.Invalidate();
            _mockPicture.Update();
            Application.DoEvents();
        }

        private Bitmap CaptureCurrentBitmap()
        {
            if (_isMock)
                return (Bitmap)_mockCanvas.Clone();

            // Prefer VDE native snapshot APIs so Skia/OpenGL overlays are faithfully captured
            try
            {
                object snap = _snapCanvasMethod?.Invoke(_vdeRecordDisplay, new object[] { (double)_width, (double)_height });
                if (snap == null)
                    snap = _snapImageMethod?.Invoke(_vdeRecordDisplay, new object[] { _width, _height, true });
                if (snap != null)
                {
                    try
                    {
                        var toBmp = snap.GetType().GetMethod("ToBitmap", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                        if (toBmp?.Invoke(snap, null) is Bitmap b) return b;
                    }
                    finally
                    {
                        (snap as IDisposable)?.Dispose();
                    }
                }
            }
            catch { }

            // Fallback: WinForms DrawToBitmap
            try
            {
                int w = Math.Max(1, _vdeRecordDisplay.Width);
                int h = Math.Max(1, _vdeRecordDisplay.Height);
                var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                _vdeRecordDisplay.DrawToBitmap(bmp, new Rectangle(0, 0, w, h));
                return bmp;
            }
            catch { return null; }
        }

        public DisplayRunMetrics FinalizeAndWrite(string runDir, double wallSeconds)
        {
            _framesWriter?.Flush();

            // Save last snapshot PNG
            if (_lastRgba != null)
            {
                _lastSnapPath = Path.Combine(_displayDir, "snapshot-last.png");
                BitmapPixelCodec.SaveRgbaPng(_lastRgba, _lastW, _lastH, _lastSnapPath);
            }

            var metrics = new DisplayRunMetrics
            {
                Enabled = true,
                RendererName = _rendererName,
                DpiScalePct = Win32Native.GetDpiScalePercent(),
                CanvasWidth = _firstW > 0 ? _firstW : _width,
                CanvasHeight = _firstH > 0 ? _firstH : _height,
                TotalRenderedFrames = _renderedFrames,
                RenderErrorCount = _renderErrors,
                BlankScreenFrames = _blankFrames,
                RecordNames = _recordNames,
                FirstSnapshotPath = _firstSnapPath,
                LastSnapshotPath = _lastSnapPath,
                FirstFrameCheck = _firstCheck,
                LastFrameCheck = _lastCheck,
                Warnings = _warnings
            };

            if (_renderMs.Count > 0)
            {
                var sorted = _renderMs.OrderBy(v => v).ToList();
                metrics.RenderP50Ms = Percentile(sorted, 0.50);
                metrics.RenderP95Ms = Percentile(sorted, 0.95);
                metrics.RenderMeanMs = sorted.Average();
                metrics.RenderMaxMs = sorted[sorted.Count - 1];
                double effSec = wallSeconds > 0.05 ? wallSeconds : (sorted.Sum() / 1000.0);
                metrics.EffectiveFps = effSec > 0 ? _renderedFrames / effSec : 0.0;
            }

            // First vs. Last frame consistency diff
            if (_firstRgba != null && _lastRgba != null)
            {
                metrics.FirstLastDiff = ImageDiffMath.CompareRgba(
                    _firstRgba, _firstW, _firstH,
                    _lastRgba, _lastW, _lastH,
                    _config.DisplayPixelChannelTolerance,
                    _config.DisplayMaxMismatchPct,
                    out byte[] firstLastDiffRgba);
                metrics.FirstLastDiff.BaselinePath = _firstSnapPath;
                metrics.FirstLastDiff.ActualPath = _lastSnapPath;
                if (firstLastDiffRgba != null && !metrics.FirstLastDiff.Passed)
                {
                    string flDiffPath = Path.Combine(_displayDir, "diff-first-last.png");
                    BitmapPixelCodec.SaveRgbaPng(firstLastDiffRgba, _lastW, _lastH, flDiffPath);
                    metrics.FirstLastDiff.DiffImagePath = flDiffPath;
                    metrics.DiffImagePath = flDiffPath;
                }
            }

            // Baseline PNG comparison (if specified or previously approved)
            string baselinePng = _config.DisplayBaselineImagePath;
            if (string.IsNullOrWhiteSpace(baselinePng))
            {
                string bDir = DisplayAbFiles.BaselineDir(_config.ProjectPath);
                if (!string.IsNullOrEmpty(bDir))
                {
                    string candidate = DisplayAbFiles.BaselinePng(bDir);
                    if (File.Exists(candidate)) baselinePng = candidate;
                }
            }

            if (!string.IsNullOrWhiteSpace(baselinePng) && File.Exists(baselinePng) && _firstRgba != null)
            {
                try
                {
                    byte[] baseRgba = BitmapPixelCodec.LoadPngRgba(baselinePng, out int bw, out int bh);
                    metrics.BaselineSnapshotPath = Path.GetFullPath(baselinePng);
                    metrics.BaselineDiff = ImageDiffMath.CompareRgba(
                        baseRgba, bw, bh,
                        _firstRgba, _firstW, _firstH,
                        _config.DisplayPixelChannelTolerance,
                        _config.DisplayMaxMismatchPct,
                        out byte[] diffRgba);
                    metrics.BaselineDiff.BaselinePath = metrics.BaselineSnapshotPath;
                    metrics.BaselineDiff.ActualPath = _firstSnapPath;
                    if (diffRgba != null)
                    {
                        string diffPath = Path.Combine(_displayDir, "diff.png");
                        BitmapPixelCodec.SaveRgbaPng(diffRgba, _firstW, _firstH, diffPath);
                        metrics.BaselineDiff.DiffImagePath = diffPath;
                        metrics.DiffImagePath = diffPath;
                    }
                }
                catch (Exception ex)
                {
                    metrics.Warnings.Add("加载渲染基准图失败: " + ex.Message);
                }
            }

            Utilities.WriteJsonAtomic(Path.Combine(_displayDir, DisplayRunMetrics.FileName), metrics);
            return metrics;
        }

        private static double Percentile(List<double> sorted, double p)
        {
            if (sorted.Count == 0) return 0;
            if (sorted.Count == 1) return sorted[0];
            double h = Math.Max(0, Math.Min(1, p)) * (sorted.Count - 1);
            int lo = (int)Math.Floor(h);
            int hi = Math.Min(sorted.Count - 1, lo + 1);
            return sorted[lo] + (h - lo) * (sorted[hi] - sorted[lo]);
        }

        public void Dispose()
        {
            try { _framesWriter?.Dispose(); } catch { }
            try
            {
                if (_vdeRecordDisplay != null)
                {
                    try { _recordProp?.SetValue(_vdeRecordDisplay, null); } catch { }
                    _vdeRecordDisplay.Dispose();
                    _vdeRecordDisplay = null;
                }
            }
            catch { }
            try { _mockPicture?.Dispose(); _mockPicture = null; } catch { }
            try { _mockCanvas?.Dispose(); _mockCanvas = null; } catch { }
            try { _form?.Close(); _form?.Dispose(); _form = null; } catch { }
        }
    }
}
