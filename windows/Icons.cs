using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace Carstick
{
    /// <summary>The brand icons, embedded from Assets\*.ico (made by branding/tools/build_icons.py).</summary>
    internal static class Icons
    {
        public static Icon App => Load("carstick.ico", SystemInformation.IconSize);
        public enum TrayState { Idle, On, Mounted }

        /// <summary>
        /// Tray icon, drawn at the exact pixel size the taskbar uses. Like Windows' own tray icons
        /// it is a single-colour glyph that follows the taskbar theme (white on a dark taskbar,
        /// ink on a light one): a solid car, seen from the front. It turns violet
        /// while connected, and gets a green dot while the files are mounted.
        /// </summary>
        public static Icon Tray(TrayState state, int size = 0)
        {
            if (size <= 0) size = TraySize();
            using (var bmp = TrayBitmap(state, size, TaskbarIsDark()))
            {
                var h = bmp.GetHicon();
                var icon = (Icon)Icon.FromHandle(h).Clone();
                DestroyIcon(h);
                return icon;
            }
        }

        /// <summary>
        /// The small-icon size at the taskbar's own DPI. SystemInformation gives the DPI this
        /// process started with, which goes stale after a scaling change (the icon then blurs).
        /// </summary>
        private static int TraySize()
        {
            try
            {
                var bar = FindWindow("Shell_TrayWnd", null);
                uint dpi = bar == IntPtr.Zero ? 0 : GetDpiForWindow(bar);
                if (dpi > 0)
                {
                    int s = GetSystemMetricsForDpi(49 /* SM_CXSMICON */, dpi);
                    if (s > 0) return s;
                }
            }
            catch { } // before Windows 10 1607: no per-DPI metrics
            return SystemInformation.SmallIconSize.Width;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr FindWindow(string className, string windowName);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int GetSystemMetricsForDpi(int index, uint dpi);

        public static bool TaskbarIsDark()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    return !(k?.GetValue("SystemUsesLightTheme") is int v && v == 1);
            }
            catch { return true; }
        }

        public static Bitmap TrayBitmap(TrayState state, int s, bool darkTaskbar)
        {
            var bmp = new Bitmap(s, s, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                // Idle: the taskbar's own glyph colour. Connected: the brand violet, tuned per taskbar.
                var ink = darkTaskbar ? Color.White : Color.FromArgb(0x1F, 0x21, 0x27);
                var violet = darkTaskbar ? Color.FromArgb(0xB3, 0x9D, 0xFF) : Color.FromArgb(0x6D, 0x28, 0xD9);
                var fill = state == TrayState.Idle ? ink : violet;

                // A car seen from the front, solid, edges on whole pixels: body, cabin, wheels.
                float unit = Math.Max(1f, (float)Math.Round(s / 14f));           // 16:1 20:1 24:2 28:2 32:2 40:3
                float x0 = (float)Math.Round(s * 0.05f), bw = s - 2 * x0;
                float top = (float)Math.Round(s * 0.42f), bh = (float)Math.Round(s * 0.34f);
                float roof = (float)Math.Round(s * 0.12f);
                float ww = (float)Math.Round(s * 0.21f), wh = (float)Math.Round(s * 0.17f), wx = (float)Math.Round(s * 0.07f);
                using (var b = new SolidBrush(fill))
                {
                    using (var path = Theme.Rounded(new RectangleF(x0, top, bw, bh), Math.Max(1.5f, s * 0.11f)))
                        g.FillPath(b, path);
                    g.FillPolygon(b, new[]
                    {
                        new PointF(x0 + bw * 0.16f, top + 1), new PointF(x0 + bw * 0.29f, roof),
                        new PointF(x0 + bw * 0.71f, roof), new PointF(x0 + bw * 0.84f, top + 1),
                    });
                    using (var path = Theme.Rounded(new RectangleF(x0 + wx, top + bh - unit, ww, wh + unit), Math.Max(1f, s * 0.05f)))
                        g.FillPath(b, path);
                    using (var path = Theme.Rounded(new RectangleF(x0 + bw - wx - ww, top + bh - unit, ww, wh + unit), Math.Max(1f, s * 0.05f)))
                        g.FillPath(b, path);
                }

                // Knocked out of it: the headlights, and the windscreen where there is room for one.
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                var clear = Color.Transparent;
                using (var b = new SolidBrush(clear))
                {
                    float d = Math.Max(2f, (float)Math.Round(s * 0.14f));
                    float ly = top + (float)Math.Round((bh - d) / 2f), lx = (float)Math.Round(s * 0.12f);
                    g.FillEllipse(b, x0 + lx, ly, d, d);
                    g.FillEllipse(b, x0 + bw - lx - d, ly, d, d);
                    if (s >= 24)
                        g.FillPolygon(b, new[]
                        {
                            new PointF(x0 + bw * 0.30f, top - unit * 0.5f), new PointF(x0 + bw * 0.36f, roof + unit),
                            new PointF(x0 + bw * 0.64f, roof + unit), new PointF(x0 + bw * 0.70f, top - unit * 0.5f),
                        });
                }

                // Mounted: a green dot, cut out of the car so it reads at any size.
                if (state == TrayState.Mounted)
                {
                    float br = (float)Math.Round(s * 0.34f), gap = Math.Max(1f, unit);
                    float bx = s - br, by = s - br;
                    using (var b = new SolidBrush(clear)) g.FillEllipse(b, bx - gap, by - gap, br + gap * 2, br + gap * 2);
                    g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
                    using (var b = new SolidBrush(Color.FromArgb(0x22, 0xC5, 0x5E))) g.FillEllipse(b, bx, by, br, br);
                }
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
            }
            return bmp;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool DestroyIcon(System.IntPtr h);

        public static Bitmap Logo(int size)
        {
            using (var ico = Load("carstick.ico", new Size(256, 256)))
            using (var big = ico.ToBitmap())
            {
                var bmp = new Bitmap(size, size);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(big, 0, 0, size, size);
                }
                return bmp;
            }
        }

        private static Icon Load(string name, Size size)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Carstick.Assets." + name))
            {
                if (s == null) return SystemIcons.Application;
                var ms = new MemoryStream();
                s.CopyTo(ms);
                ms.Position = 0;
                return new Icon(ms, size);
            }
        }
    }
}
