using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Carstick
{
    // "Car look": new paint (and fun styles) for the 3D car of the EX5's parking view, or a Santa's
    // sleigh in its place. Everything here runs on the laptop: it reads the car's original files
    // (CarLookOriginals), makes the replacement files, and renders previews. CarLookCar.cs puts them
    // on the car; CarLookForm.cs is the window.
    //
    // What the parking view's renderer (/vendor/bin/main_board, service geely_aps) loads, from the
    // libraries (libCarAnimation3D.so, libavm.so):
    //   - the model: models/Geely/main/E245_J1_LHD.gltf (Assimp; .gltf before .glb before .obj), 68
    //     meshes used by index, one primitive each, POSITION/NORMAL/TEXCOORD_0, uint16 indices;
    //   - each texture X.png as X.png.pvr when that exists (PVR v3, uncompressed, with mips): the body
    //     paint is J1_complete0812.png.pvr (2048x2048 RGB888, 12 mips), greyscale with baked shading;
    //   - the flat top view: carmodel2d/carmodel.png (a sprite sheet) and carmodel.json (its frames).
    // All of it is read once, when main_board starts.

    /// <summary>One chosen look: model, base colour (null: the car's own grey) and style.</summary>
    internal sealed class Look
    {
        public string Model = "car";     // "car" or "sleigh"
        public Color? Base;               // null: the original grey
        public string Style = "none";

        public bool IsOriginal => Model == "car" && Base == null && Style == "none";
        public bool Sleigh => Model == "sleigh";

        public string ColourText => Base == null ? "original" : "#" + Base.Value.R.ToString("X2") + Base.Value.G.ToString("X2") + Base.Value.B.ToString("X2");
        /// <summary>Stable text for settings and file caches: "car/#FFFFFF/stripes".</summary>
        public string Key => Model + "/" + ColourText + "/" + (Sleigh ? "none" : Style);

        public static Look Parse(string key)
        {
            var l = new Look();
            var p = (key ?? "").Split('/');
            if (p.Length > 0 && (p[0] == "car" || p[0] == "sleigh")) l.Model = p[0];
            if (p.Length > 1 && p[1].StartsWith("#") && p[1].Length == 7)
            {
                try { l.Base = Color.FromArgb(Convert.ToInt32(p[1].Substring(1), 16) | unchecked((int)0xFF000000)); } catch { }
            }
            if (p.Length > 2 && CarLook.Styles.Any(s => s.Id == p[2])) l.Style = p[2];
            return l;
        }

        public string Describe()
        {
            if (IsOriginal) return "the original car";
            var colour = Base == null ? (Sleigh ? "red" : "original grey") : CarLook.ColourName(Base.Value);
            if (Sleigh) return "Santa's sleigh, " + colour;
            var style = CarLook.Styles.First(s => s.Id == Style).Name;
            return colour + (Style == "none" ? "" : ", " + style.ToLowerInvariant());
        }
    }

    internal static class CarLook
    {
        public sealed class Swatch { public string Id, Name; public Color? C; }
        public sealed class StyleDef { public string Id, Name; }

        public static readonly Swatch[] Colours =
        {
            new Swatch { Id = "original", Name = "Original grey", C = null },
            new Swatch { Id = "white", Name = "White", C = Color.FromArgb(246, 246, 243) },
            new Swatch { Id = "black", Name = "Black", C = Color.FromArgb(22, 22, 24) },
            new Swatch { Id = "silver", Name = "Silver", C = Color.FromArgb(192, 195, 200) },
            new Swatch { Id = "red", Name = "Red", C = Color.FromArgb(200, 20, 28) },
            new Swatch { Id = "blue", Name = "Blue", C = Color.FromArgb(28, 72, 196) },
            new Swatch { Id = "green", Name = "Green", C = Color.FromArgb(24, 132, 62) },
            new Swatch { Id = "yellow", Name = "Yellow", C = Color.FromArgb(242, 202, 22) },
            new Swatch { Id = "orange", Name = "Orange", C = Color.FromArgb(242, 112, 16) },
            new Swatch { Id = "pink", Name = "Pink", C = Color.FromArgb(240, 108, 172) },
            new Swatch { Id = "purple", Name = "Purple", C = Color.FromArgb(116, 46, 172) },
        };

        public static readonly StyleDef[] Styles =
        {
            new StyleDef { Id = "none", Name = "Plain" },
            new StyleDef { Id = "stripes", Name = "Racing stripes" },
            new StyleDef { Id = "flames", Name = "Flames" },
            new StyleDef { Id = "camo", Name = "Camouflage" },
            new StyleDef { Id = "dots", Name = "Polka dots" },
            new StyleDef { Id = "checkers", Name = "Checkers" },
            new StyleDef { Id = "rainbow", Name = "Rainbow" },
            new StyleDef { Id = "candy", Name = "Candy cane" },
            new StyleDef { Id = "snow", Name = "Snowflakes" },
        };

        public static string ColourName(Color c)
        {
            var s = Colours.FirstOrDefault(x => x.C.HasValue && x.C.Value.ToArgb() == c.ToArgb());
            return s != null ? s.Name.ToLowerInvariant() : "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
        }

        /// <summary>Where the generated files of the last look are kept before they go to the car.</summary>
        public static string OutDir => Path.Combine(Config.Dir, "carlook", "out");

        // ------------------------------------------------------------ settings (carlook.ini, beside settings.ini)

        public sealed class Settings
        {
            public string Look = "car/original/none";
            public bool Auto;
            /// <summary>The look last put on the car, for "re-apply automatically".</summary>
            public string Applied = "";

            private static string FilePath => Path.Combine(Config.Dir, "carlook.ini");

            public static Settings Load()
            {
                var s = new Settings();
                try
                {
                    if (!File.Exists(FilePath)) return s;
                    foreach (var line in File.ReadAllLines(FilePath))
                    {
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
                        if (k == "Look") s.Look = v;
                        else if (k == "Auto") s.Auto = v == "1";
                        else if (k == "Applied") s.Applied = v;
                    }
                }
                catch { }
                return s;
            }

            public void Save()
            {
                try
                {
                    Directory.CreateDirectory(Config.Dir);
                    File.WriteAllText(FilePath, "Look=" + Look + "\r\nAuto=" + (Auto ? "1" : "0") + "\r\nApplied=" + Applied + "\r\n");
                }
                catch (Exception ex) { Log.Write("car look: settings not saved: " + ex.Message); }
            }
        }

        // ------------------------------------------------------------ small maths

        public static double Ss(double a, double b, double x)
        {
            double t = (x - a) / (b - a);
            if (t <= 0) return 0;
            if (t >= 1) return 1;
            return t * t * (3 - 2 * t);
        }

        public static double Band(double d, double from, double to, double soft = 0.6) => Ss(from - soft, from + soft, d) * (1 - Ss(to - soft, to + soft, d));
        public static double Frac(double x) => x - Math.Floor(x);
        public static double Lerp(double a, double b, double t) => a + (b - a) * t;

        public static uint Hash(int a, int b, int c = 0)
        {
            unchecked
            {
                uint h = (uint)a * 374761393u + (uint)b * 668265263u + (uint)c * 2246822519u + 0x9E3779B9u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return h ^ (h >> 16);
            }
        }

        public static double Rand(int a, int b, int c = 0) => (Hash(a, b, c) & 0xFFFFFF) / (double)0x1000000;

        private static double ValueNoise(double x, double y, double z)
        {
            int xi = (int)Math.Floor(x), yi = (int)Math.Floor(y), zi = (int)Math.Floor(z);
            double xf = x - xi, yf = y - yi, zf = z - zi;
            double u = xf * xf * (3 - 2 * xf), v = yf * yf * (3 - 2 * yf), w = zf * zf * (3 - 2 * zf);
            double L(int dx, int dy, int dz) => Rand(xi + dx, yi + dy, zi + dz);
            double x00 = Lerp(L(0, 0, 0), L(1, 0, 0), u), x10 = Lerp(L(0, 1, 0), L(1, 1, 0), u);
            double x01 = Lerp(L(0, 0, 1), L(1, 0, 1), u), x11 = Lerp(L(0, 1, 1), L(1, 1, 1), u);
            return Lerp(Lerp(x00, x10, v), Lerp(x01, x11, v), w);
        }

        public static double Fbm(double x, double y, double z)
        {
            double s = 0, a = 0.55, f = 1, n = 0;
            for (int i = 0; i < 4; i++) { s += a * ValueNoise(x * f + 17.3 * i, y * f - 9.1 * i, z * f + 3.7 * i); n += a; a *= 0.5; f *= 2.03; }
            return s / n;
        }

        public static void Hsv(double h, double s, double v, out double r, out double g, out double b)
        {
            h = ((h % 360) + 360) % 360 / 60;
            int i = (int)Math.Floor(h);
            double f = h - i, p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
            switch (i)
            {
                case 0: r = v; g = t; b = p; break;
                case 1: r = q; g = v; b = p; break;
                case 2: r = p; g = v; b = t; break;
                case 3: r = p; g = q; b = v; break;
                case 4: r = t; g = p; b = v; break;
                default: r = v; g = p; b = q; break;
            }
        }

        // ------------------------------------------------------------ paint

        /// <summary>The grey of the body's panels in the original atlas (they are mostly 90 to 110).</summary>
        public const double PaintRef3D = 100;
        /// <summary>The same in the flat top view's sprite sheet (its bonnet is about 74).</summary>
        public const double PaintRef2D = 78;

        /// <summary>
        /// One channel of the new paint for an original grey value v: the colour c, darkened in
        /// the baked shadows (v below the panels' grey) and lifted toward white in the highlights.
        /// </summary>
        public static double Tint(double c, double v, double reference)
        {
            double s = v / reference;
            if (s <= 1) return c * Math.Pow(Math.Max(0, s), 0.85);
            return c + (255 - c) * Math.Min(1, (s - 1) * 1.4);
        }

        /// <summary>How much of an atlas texel is paint (1) rather than black trim or chrome (0).</summary>
        public static double PaintWeight3D(double v) => Ss(18, 42, v) * (1 - Ss(150, 185, v));

        /// <summary>Colour for patterns drawn over the base: white, or near black over a light base.</summary>
        public static void Contrast(double[] b, bool original, out double r, out double g, out double bl)
        {
            double lum = original ? 100 : 0.3 * b[0] + 0.59 * b[1] + 0.11 * b[2];
            if (lum > 150) { r = 28; g = 28; bl = 32; } else { r = 245; g = 245; bl = 245; }
        }

        /// <summary>
        /// A style at one point of the car's surface (object space, cm: x to the left, y up, z to
        /// the front, the front bumper at z = 270), given which axis the surface mostly faces (0 the
        /// sides, 1 up, 2 front/back). Returns how much the style covers (0..1) and its colour.
        /// </summary>
        public static double Pattern(string style, double x, double y, double z, int axis, double[] baseC, bool original,
            out double r, out double g, out double b)
        {
            r = g = b = 0;
            // Two-dimensional coordinates on the surface: z (along the car) first, wherever possible.
            double u, v;
            if (axis == 0) { u = z; v = y; }
            else if (axis == 1) { u = z; v = x; }
            else { u = x; v = y; }
            switch (style)
            {
                case "stripes":
                    {
                        Contrast(baseC, original, out r, out g, out b);
                        return Band(Math.Abs(x), 3.5, 17);
                    }
                case "flames":
                    {
                        double c = axis == 1 ? Math.Abs(x) * 0.9 + 40 : y;
                        double t = 270 - z;
                        double len = 60 + 110 * Math.Pow(0.5 + 0.5 * Math.Cos(2 * Math.PI * c / 26 + 0.6 * Math.Sin(c * 0.07)), 1.5) + 20 * Math.Sin(c * 0.045);
                        double a = 1 - Ss(len - 1.5, len + 1.5, t);
                        double q = Math.Max(0, Math.Min(1, t / len));
                        if (q < 0.5) { double k = q / 0.5; r = 255; g = Lerp(228, 120, k); b = Lerp(70, 10, k); }
                        else { double k = (q - 0.5) / 0.5; r = Lerp(255, 205, k); g = Lerp(120, 25, k); b = 10; }
                        // A thin dark-red edge makes the tongues read at a distance.
                        double edge = Band(t, len - 5, len + 0.5, 0.8);
                        r = Lerp(r, 120, edge * 0.6); g = Lerp(g, 10, edge * 0.6); b = Lerp(b, 8, edge * 0.6);
                        return a;
                    }
                case "camo":
                    {
                        double n = Fbm(x / 52, y / 52, z / 52);
                        double[][] pal = original
                            ? new[] { new double[] { 88, 98, 58 }, new double[] { 112, 86, 52 }, new double[] { 46, 62, 38 }, new double[] { 32, 32, 28 } }
                            : new[] { baseC, new[] { baseC[0] * 0.55, baseC[1] * 0.55, baseC[2] * 0.55 },
                                      new[] { Lerp(baseC[0], 110, 0.6), Lerp(baseC[1], 85, 0.6), Lerp(baseC[2], 55, 0.6) }, new double[] { 32, 32, 28 } };
                        double k1 = Ss(0.44, 0.455, n), k2 = Ss(0.52, 0.535, n), k3 = Ss(0.6, 0.615, n);
                        double[] c = pal[0];
                        double[] Mix(double[] p, double[] q2, double k) => new[] { Lerp(p[0], q2[0], k), Lerp(p[1], q2[1], k), Lerp(p[2], q2[2], k) };
                        c = Mix(c, pal[1], k1); c = Mix(c, pal[2], k2); c = Mix(c, pal[3], k3);
                        r = c[0]; g = c[1]; b = c[2];
                        return 1;
                    }
                case "dots":
                    {
                        Contrast(baseC, original, out r, out g, out b);
                        const double sp = 30, rad = 8;
                        double row = Math.Floor(v / sp);
                        double off = ((int)row & 1) == 0 ? 0 : sp / 2;
                        double du = Frac((u + off) / sp) * sp - sp / 2, dv = Frac(v / sp) * sp - sp / 2;
                        return 1 - Ss(rad - 0.7, rad + 0.7, Math.Sqrt(du * du + dv * dv));
                    }
                case "checkers":
                    {
                        Contrast(baseC, original, out r, out g, out b);
                        const double sz = 20;
                        double fu = u / sz, fv = v / sz;
                        bool on = (((long)Math.Floor(fu) + (long)Math.Floor(fv)) & 1) == 0;
                        double e = Math.Min(Math.Min(Frac(fu), 1 - Frac(fu)), Math.Min(Frac(fv), 1 - Frac(fv))) * sz;
                        double sharp = Ss(0, 0.7, e);
                        return on ? 0.5 + 0.5 * sharp : 0.5 - 0.5 * sharp;
                    }
                case "rainbow":
                    {
                        double h = Math.Max(0, Math.Min(1, (270 - z) / 460)) * 300;
                        Hsv(h, 0.85, 0.97, out r, out g, out b);
                        r *= 255; g *= 255; b *= 255;
                        return 1;
                    }
                case "candy":
                    {
                        // Stripes of the colour (red, unless a dark or strong colour was picked) and white.
                        double[] red = original || 0.3 * baseC[0] + 0.59 * baseC[1] + 0.11 * baseC[2] > 170 ? new double[] { 200, 20, 30 } : baseC;
                        double f = Frac((u + v) * 0.7071 / 24);
                        double e = Math.Min(Math.Min(f, Math.Abs(f - 0.5)), 1 - f) * 24;
                        double sharp = Ss(0, 0.7, e);
                        double white = f < 0.5 ? 0.5 - 0.5 * sharp : 0.5 + 0.5 * sharp;
                        r = Lerp(red[0], 246, white); g = Lerp(red[1], 246, white); b = Lerp(red[2], 246, white);
                        return 1;
                    }
                case "snow":
                    {
                        const double cell = 44;
                        int ci = (int)Math.Floor(u / cell), cj = (int)Math.Floor(v / cell);
                        double jx = (Rand(ci, cj, 1) - 0.5) * 14, jy = (Rand(ci, cj, 2) - 0.5) * 14;
                        double rot = Rand(ci, cj, 3) * Math.PI / 3, rad = 9 + Rand(ci, cj, 4) * 5;
                        double px = u - (ci + 0.5) * cell - jx, py = v - (cj + 0.5) * cell - jy;
                        double cs = Math.Cos(rot), sn = Math.Sin(rot);
                        double d = Snowflake(px * cs - py * sn, px * sn + py * cs, rad);
                        double flake = 1 - Ss(0.8, 1.7, d);
                        if (!original) { r = 248; g = 248; b = 250; return flake; }
                        // On the car's own grey: flakes on a Christmas red.
                        r = Lerp(158, 248, flake); g = Lerp(16, 248, flake); b = Lerp(28, 250, flake);
                        return 1;
                    }
                default:
                    return 0;
            }
        }

        /// <summary>Distance to a six-armed snowflake of radius R centred at the origin.</summary>
        internal static double Snowflake(double px, double py, double R)
        {
            double r = Math.Sqrt(px * px + py * py);
            if (r > R + 3) return r - R;
            double th = Math.Atan2(py, px);
            const double sector = Math.PI / 3;
            th -= Math.Round(th / sector) * sector;
            double qx = r * Math.Cos(th), qy = Math.Abs(r * Math.Sin(th));
            double arm = qx < 0 ? r : qx > R ? Math.Sqrt((qx - R) * (qx - R) + qy * qy) : qy;
            double Seg(double ax, double ay, double bx, double by)
            {
                double vx = bx - ax, vy = by - ay, wx = qx - ax, wy = qy - ay;
                double t = Math.Max(0, Math.Min(1, (wx * vx + wy * vy) / (vx * vx + vy * vy)));
                double dx = wx - vx * t, dy = wy - vy * t;
                return Math.Sqrt(dx * dx + dy * dy);
            }
            double b1 = Seg(0.5 * R, 0, 0.5 * R + 0.16 * R, 0.27 * R);
            double b2 = Seg(0.75 * R, 0, 0.75 * R + 0.1 * R, 0.17 * R);
            double hub = Math.Max(0, r - 0.16 * R);
            return Math.Min(Math.Min(arm, hub), Math.Min(b1, b2));
        }
    }

    // ------------------------------------------------------------ PVR v3

    /// <summary>An uncompressed PVR v3 texture as the car has it: header and metadata kept byte for byte.</summary>
    internal sealed class Pvr
    {
        public byte[] Header;   // 52 bytes + metadata
        public int Width, Height, Mips, BytesPerPixel;
        public long Size;
        public byte[] Level0;   // the first level's pixels

        public static Pvr Read(string path, bool level0 = true)
        {
            using (var f = File.OpenRead(path))
            {
                var h = new byte[52];
                if (f.Read(h, 0, 52) != 52 || BitConverter.ToUInt32(h, 0) != 0x03525650) throw new InvalidDataException(Path.GetFileName(path) + " is not a PVR v3 texture.");
                int meta = BitConverter.ToInt32(h, 48);
                var p = new Pvr { Header = new byte[52 + meta], Size = f.Length };
                Array.Copy(h, p.Header, 52);
                if (f.Read(p.Header, 52, meta) != meta) throw new InvalidDataException(Path.GetFileName(path) + " is cut short.");
                p.Height = BitConverter.ToInt32(h, 24);
                p.Width = BitConverter.ToInt32(h, 28);
                p.Mips = BitConverter.ToInt32(h, 44);
                ulong fmt = BitConverter.ToUInt64(h, 8);
                // Uncompressed formats: four channel names, then four bit counts.
                int bits = h[12] + h[13] + h[14] + h[15];
                if ((fmt >> 32) == 0 || bits % 8 != 0) throw new InvalidDataException(Path.GetFileName(path) + ": not an uncompressed PVR.");
                p.BytesPerPixel = bits / 8;
                long expect = p.Header.Length;
                for (int i = 0; i < p.Mips; i++) expect += (long)Math.Max(1, p.Width >> i) * Math.Max(1, p.Height >> i) * p.BytesPerPixel;
                if (expect != f.Length) throw new InvalidDataException(Path.GetFileName(path) + ": " + f.Length + " bytes where its header says " + expect + ".");
                if (level0)
                {
                    p.Level0 = new byte[p.Width * p.Height * p.BytesPerPixel];
                    int n = 0;
                    while (n < p.Level0.Length) { int k = f.Read(p.Level0, n, p.Level0.Length - n); if (k <= 0) break; n += k; }
                }
                return p;
            }
        }

        public string Format => Encoding.ASCII.GetString(Header, 8, 4).TrimEnd('\0') + " " + Header[12] + "." + Header[13] + "." + Header[14];

        /// <summary>
        /// A new texture with this one's header: the given RGB888 first level, then each mip level
        /// box-filtered from the one above it (as the car's own files are made).
        /// </summary>
        public byte[] WriteRgb(byte[] rgb)
        {
            if (BytesPerPixel != 3) throw new InvalidOperationException("Only RGB888 textures are written.");
            var outp = new MemoryStream((int)Size);
            outp.Write(Header, 0, Header.Length);
            int w = Width, h = Height;
            var cur = rgb;
            outp.Write(cur, 0, w * h * 3);
            for (int m = 1; m < Mips; m++)
            {
                int nw = Math.Max(1, w >> 1), nh = Math.Max(1, h >> 1);
                var next = new byte[nw * nh * 3];
                int cw = w, ch = h;
                var src = cur;
                Parallel.For(0, nh, y =>
                {
                    int y0 = Math.Min(ch - 1, y * 2), y1 = Math.Min(ch - 1, y * 2 + 1);
                    for (int x = 0; x < nw; x++)
                    {
                        int x0 = Math.Min(cw - 1, x * 2), x1 = Math.Min(cw - 1, x * 2 + 1);
                        for (int c = 0; c < 3; c++)
                            next[(y * nw + x) * 3 + c] = (byte)((src[(y0 * cw + x0) * 3 + c] + src[(y0 * cw + x1) * 3 + c] + src[(y1 * cw + x0) * 3 + c] + src[(y1 * cw + x1) * 3 + c] + 2) >> 2);
                    }
                });
                outp.Write(next, 0, next.Length);
                cur = next; w = nw; h = nh;
            }
            var bytes = outp.ToArray();
            if (bytes.Length != Size) throw new InvalidOperationException("The new texture has " + bytes.Length + " bytes, the car's has " + Size + ".");
            return bytes;
        }

        /// <summary>A texture with this one's header where every pixel of every level is the same bytes.</summary>
        public byte[] WriteSolid(byte[] pixel)
        {
            if (pixel.Length != BytesPerPixel) throw new ArgumentException("pixel");
            var bytes = new byte[Size];
            Array.Copy(Header, bytes, Header.Length);
            for (long i = Header.Length; i + BytesPerPixel <= bytes.Length; i += BytesPerPixel) Array.Copy(pixel, 0, bytes, i, BytesPerPixel);
            return bytes;
        }
    }

    // ------------------------------------------------------------ images

    internal static class Img
    {
        /// <summary>RGBA bytes of a PNG (no colour management: the sheet has no gamma chunk).</summary>
        public static byte[] ReadRgba(string path, out int w, out int h)
        {
            using (var src = new Bitmap(path))
            using (var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp)) { g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy; g.DrawImageUnscaled(src, 0, 0); }
                w = bmp.Width; h = bmp.Height;
                var d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var bgra = new byte[w * h * 4];
                for (int y = 0; y < h; y++) Marshal.Copy(d.Scan0 + y * d.Stride, bgra, y * w * 4, w * 4);
                bmp.UnlockBits(d);
                var rgba = new byte[bgra.Length];
                for (int i = 0; i < bgra.Length; i += 4) { rgba[i] = bgra[i + 2]; rgba[i + 1] = bgra[i + 1]; rgba[i + 2] = bgra[i]; rgba[i + 3] = bgra[i + 3]; }
                return rgba;
            }
        }

        public static Bitmap FromRgb(byte[] rgb, int w, int h) => FromPixels(rgb, w, h, 3);
        public static Bitmap FromRgba(byte[] rgba, int w, int h) => FromPixels(rgba, w, h, 4);

        private static Bitmap FromPixels(byte[] px, int w, int h, int n)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            var d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            var row = new byte[w * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int s = (y * w + x) * n;
                    row[x * 4] = px[s + 2]; row[x * 4 + 1] = px[s + 1]; row[x * 4 + 2] = px[s];
                    row[x * 4 + 3] = n == 4 ? px[s + 3] : (byte)255;
                }
                Marshal.Copy(row, 0, d.Scan0 + y * d.Stride, row.Length);
            }
            bmp.UnlockBits(d);
            return bmp;
        }

        public static byte[] Png(Bitmap b)
        {
            using (var m = new MemoryStream()) { b.Save(m, ImageFormat.Png); return m.ToArray(); }
        }
    }

    // ------------------------------------------------------------ the model (glTF as obj2gltf writes it)

    internal sealed class GMesh
    {
        public string Name = "", Material = "";
        public int MaterialIndex;
        public float[] Pos = new float[0], Nrm = new float[0], Uv = new float[0];
        public int[] Idx = new int[0];
        public int VertexCount => Pos.Length / 3;
    }

    internal sealed class GltfModel
    {
        public Dictionary<string, object> Root;
        public List<GMesh> Meshes = new List<GMesh>();

        public static JavaScriptSerializer Json() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 };

        public static GltfModel Load(string path) => Parse(File.ReadAllText(path));

        public static GltfModel Parse(string text)
        {
            var root = Json().DeserializeObject(text) as Dictionary<string, object> ?? throw new InvalidDataException("Not a glTF file.");
            var m = new GltfModel { Root = root };
            var buffers = ((object[])root["buffers"]).Cast<Dictionary<string, object>>().Select(b =>
            {
                var uri = (string)b["uri"];
                int comma = uri.IndexOf(',');
                if (!uri.StartsWith("data:") || comma < 0) throw new InvalidDataException("The glTF's buffer is not embedded.");
                return Convert.FromBase64String(uri.Substring(comma + 1));
            }).ToList();
            var views = ((object[])root["bufferViews"]).Cast<Dictionary<string, object>>().ToList();
            var accs = ((object[])root["accessors"]).Cast<Dictionary<string, object>>().ToList();
            var mats = ((object[])root["materials"]).Cast<Dictionary<string, object>>().ToList();
            int I(object o) => Convert.ToInt32(o, System.Globalization.CultureInfo.InvariantCulture);

            Array Read(int ai)
            {
                var a = accs[ai];
                var v = views[I(a["bufferView"])];
                var buf = buffers[I(v["buffer"])];
                int count = I(a["count"]);
                int n = (string)a["type"] == "VEC3" ? 3 : (string)a["type"] == "VEC2" ? 2 : 1;
                int ct = I(a["componentType"]);
                int csize = ct == 5126 || ct == 5125 ? 4 : ct == 5123 || ct == 5122 ? 2 : 1;
                int stride = v.ContainsKey("byteStride") ? I(v["byteStride"]) : n * csize;
                int start = (v.ContainsKey("byteOffset") ? I(v["byteOffset"]) : 0) + (a.ContainsKey("byteOffset") ? I(a["byteOffset"]) : 0);
                if (ct == 5126)
                {
                    var f = new float[count * n];
                    for (int i = 0; i < count; i++) for (int k = 0; k < n; k++) f[i * n + k] = BitConverter.ToSingle(buf, start + i * stride + k * 4);
                    return f;
                }
                var r = new int[count * n];
                for (int i = 0; i < count; i++)
                    for (int k = 0; k < n; k++)
                        r[i * n + k] = ct == 5125 ? (int)BitConverter.ToUInt32(buf, start + i * stride + k * 4)
                            : ct == 5123 ? BitConverter.ToUInt16(buf, start + i * stride + k * 2) : buf[start + i * stride + k];
                return r;
            }

            foreach (Dictionary<string, object> me in (object[])root["meshes"])
            {
                var prim = (Dictionary<string, object>)((object[])me["primitives"])[0];
                var at = (Dictionary<string, object>)prim["attributes"];
                var g = new GMesh { Name = me.ContainsKey("name") ? (string)me["name"] : "" };
                g.Pos = (float[])Read(I(at["POSITION"]));
                g.Nrm = at.ContainsKey("NORMAL") ? (float[])Read(I(at["NORMAL"])) : new float[g.Pos.Length];
                g.Uv = at.ContainsKey("TEXCOORD_0") ? (float[])Read(I(at["TEXCOORD_0"])) : new float[g.Pos.Length / 3 * 2];
                g.Idx = prim.ContainsKey("indices") ? (int[])Read(I(prim["indices"])) : Enumerable.Range(0, g.Pos.Length / 3).ToArray();
                g.MaterialIndex = prim.ContainsKey("material") ? I(prim["material"]) : -1;
                g.Material = g.MaterialIndex >= 0 && g.MaterialIndex < mats.Count && mats[g.MaterialIndex].ContainsKey("name") ? (string)mats[g.MaterialIndex]["name"] : "";
                m.Meshes.Add(g);
            }
            return m;
        }

        /// <summary>
        /// The same file with other vertex data: every top-level part (nodes, meshes, materials,
        /// images...) stays as it was, in the same order; only the buffer, its views and the
        /// accessors are new. One embedded buffer, uint16 indices, as the original.
        /// </summary>
        public static string Write(Dictionary<string, object> original, IList<GMesh> meshes)
        {
            var root = Json().DeserializeObject(Json().Serialize(original)) as Dictionary<string, object>; // a deep copy
            var meshList = (object[])root["meshes"];
            if (meshList.Length != meshes.Count) throw new InvalidOperationException("The new model has " + meshes.Count + " meshes, the car's has " + meshList.Length + ".");
            long pBytes = meshes.Sum(x => (long)x.VertexCount * 12), uBytes = meshes.Sum(x => (long)x.VertexCount * 8), iBytes = meshes.Sum(x => (long)x.Idx.Length * 2);
            long iPad = (4 - iBytes % 4) % 4;
            var buf = new byte[pBytes * 2 + uBytes + iBytes + iPad];
            var accessors = new List<object>();
            long po = 0, no = pBytes, uo = pBytes * 2, io = pBytes * 2 + uBytes;
            long po0 = po, no0 = no, uo0 = uo, io0 = io;
            for (int mi = 0; mi < meshes.Count; mi++)
            {
                var g = meshes[mi];
                int vc = g.VertexCount;
                if (vc == 0 || g.Idx.Length == 0 || g.Idx.Length % 3 != 0) throw new InvalidOperationException("Mesh " + mi + " is empty.");
                if (vc > 65535) throw new InvalidOperationException("Mesh " + mi + " has " + vc + " vertices: more than 16-bit indices reach.");
                double[] mn = { double.MaxValue, double.MaxValue, double.MaxValue }, mx = { double.MinValue, double.MinValue, double.MinValue };
                for (int i = 0; i < vc * 3; i++) { mn[i % 3] = Math.Min(mn[i % 3], g.Pos[i]); mx[i % 3] = Math.Max(mx[i % 3], g.Pos[i]); }
                double[] nmn = { -1, -1, -1 }, nmx = { 1, 1, 1 };
                Buffer.BlockCopy(g.Pos, 0, buf, (int)po, vc * 12);
                Buffer.BlockCopy(g.Nrm, 0, buf, (int)no, vc * 12);
                Buffer.BlockCopy(g.Uv, 0, buf, (int)uo, vc * 8);
                int maxIdx = 0;
                for (int i = 0; i < g.Idx.Length; i++)
                {
                    int ix = g.Idx[i];
                    if (ix < 0 || ix >= vc) throw new InvalidOperationException("Mesh " + mi + " has an index out of range.");
                    maxIdx = Math.Max(maxIdx, ix);
                    buf[io + i * 2] = (byte)ix; buf[io + i * 2 + 1] = (byte)(ix >> 8);
                }
                string nm = g.Name;
                int a0 = accessors.Count;
                accessors.Add(Acc(nm + "_0_positions", 5126, vc, "VEC3", 0, po - po0, mn, mx));
                accessors.Add(Acc(nm + "_0_normals", 5126, vc, "VEC3", 1, no - no0, nmn, nmx));
                accessors.Add(Acc(nm + "_0_texcoords", 5126, vc, "VEC2", 2, uo - uo0, null, null));
                accessors.Add(Acc(nm + "_0_indices", 5123, g.Idx.Length, "SCALAR", 3, io - io0, new double[] { 0 }, new double[] { maxIdx }));
                var prim = (Dictionary<string, object>)((object[])((Dictionary<string, object>)meshList[mi])["primitives"])[0];
                prim["attributes"] = new Dictionary<string, object> { { "POSITION", a0 }, { "NORMAL", a0 + 1 }, { "TEXCOORD_0", a0 + 2 } };
                prim["indices"] = a0 + 3;
                prim["mode"] = 4;
                po += vc * 12; no += vc * 12; uo += vc * 8; io += g.Idx.Length * 2;
            }
            root["accessors"] = accessors.ToArray();
            root["bufferViews"] = new object[]
            {
                View("bufferView_0", 0, pBytes, 12, 34962),
                View("bufferView_1", pBytes, pBytes, 12, 34962),
                View("bufferView_2", pBytes * 2, uBytes, 8, 34962),
                View("bufferView_3", pBytes * 2 + uBytes, iBytes, 0, 34963),
            };
            root["buffers"] = new object[] { new Dictionary<string, object> { { "byteLength", buf.Length }, { "uri", "data:application/octet-stream;base64," + Convert.ToBase64String(buf) } } };
            return Json().Serialize(root);
        }

        private static Dictionary<string, object> Acc(string name, int ct, int count, string type, int view, long offset, double[] mn, double[] mx)
        {
            var d = new Dictionary<string, object> { { "name", name }, { "componentType", ct }, { "count", count } };
            if (mn != null) { d["min"] = mn; d["max"] = mx; }
            d["type"] = type; d["bufferView"] = view; d["byteOffset"] = offset;
            return d;
        }

        private static Dictionary<string, object> View(string name, long offset, long length, int stride, int target)
        {
            var d = new Dictionary<string, object> { { "name", name }, { "buffer", 0 }, { "byteLength", length }, { "byteOffset", offset } };
            if (stride > 0) d["byteStride"] = stride;
            d["target"] = target;
            return d;
        }
    }

    // ------------------------------------------------------------ the original files

    internal static class CarLookOriginals
    {
        /// <summary>The car's files Car look starts from, by their names on the car.</summary>
        public static readonly string[] Names =
        {
            "J1_complete0812.png.pvr",                          // the body paint (what the renderer loads)
            "Banjin3_albedometal.png.pvr",                      // a small painted part (solid grey 51)
            "E245_J1_LHD.gltf",                                 // the model: the paint's UV layout, the previews, the sleigh's frame
            "0617_metalness_0617_roughness_J1_ao0813.png.pvr",  // the body's ao/roughness/metal map (its header, for the sleigh)
            "test11_normal.exr.pvr",                            // the body's normal map (its header, for the sleigh)
            "carmodel.png",                                     // the flat top view's sprite sheet
            "carmodel.json",                                    // its frames
        };

        public static string CacheDir => Path.Combine(Config.Dir, "carlook", "originals");

        /// <summary>What is wrong with the files in a folder; null when they are all there and as expected.</summary>
        public static string Problem(string dir)
        {
            foreach (var n in Names)
                if (!File.Exists(Path.Combine(dir, n))) return n + " is missing";
            try
            {
                var a = Pvr.Read(Path.Combine(dir, Names[0]), false);
                if (a.Width != 2048 || a.Height != 2048 || a.BytesPerPixel != 3 || a.Mips != 12 || a.Size != 16777283)
                    return Names[0] + " is not the 2048x2048 RGB texture with 12 levels this was made for";
                var b = Pvr.Read(Path.Combine(dir, Names[1]), false);
                if (b.BytesPerPixel != 3) return Names[1] + " is not an RGB texture";
                var c = Pvr.Read(Path.Combine(dir, Names[3]), false);
                if (c.BytesPerPixel != 3 || c.Width != 2048) return Names[3] + " is not the 2048x2048 RGB texture this was made for";
                var d = Pvr.Read(Path.Combine(dir, Names[4]), false);
                if (d.BytesPerPixel != 6 || d.Width != 2048) return Names[4] + " is not the 2048x2048 half-float texture this was made for";
                var head = File.ReadAllText(Path.Combine(dir, Names[2]));
                if (!head.Contains("\"M_Vehicle_1\"") || !head.Contains("J1_complete0812.png")) return Names[2] + " is not the EX5's model";
            }
            catch (Exception ex) { return ex.Message; }
            return null;
        }

        /// <summary>
        /// Copies the files from a folder (searched with its subfolders: a copy of the car's
        /// /vendor/geely_aps tree, say) into Carstick's own folder.
        /// </summary>
        public static void Import(string folder)
        {
            var all = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToList();
            var found = new Dictionary<string, string>();
            foreach (var n in Names)
            {
                var hits = all.Where(f => string.Equals(Path.GetFileName(f), n, StringComparison.OrdinalIgnoreCase)).ToList();
                // The left-hand-drive car's own folder first (the tree also has E245_J1_PROTON's).
                var best = hits.OrderByDescending(f => f.Replace('/', '\\').IndexOf("\\E245_J1_LHD\\", StringComparison.OrdinalIgnoreCase) >= 0)
                               .ThenByDescending(f => f.IndexOf("carmodel2d", StringComparison.OrdinalIgnoreCase) >= 0)
                               .ThenBy(f => f.Length).FirstOrDefault();
                if (best == null) throw new UserError(n + " was not found in " + folder + " or its subfolders.");
                found[n] = best;
            }
            var tmp = CacheDir + ".new";
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            foreach (var kv in found) File.Copy(kv.Value, Path.Combine(tmp, kv.Key));
            var problem = Problem(tmp);
            if (problem != null) { Directory.Delete(tmp, true); throw new UserError("Those files cannot be used: " + problem + "."); }
            Install(tmp);
            Log.Write("car look: originals copied from " + folder);
        }

        /// <summary>Makes a checked folder the cache (replacing the one there).</summary>
        public static void Install(string tmp)
        {
            if (Directory.Exists(CacheDir)) Directory.Delete(CacheDir, true);
            Directory.Move(tmp, CacheDir);
            CarLookPainter.Forget();
        }
    }

    // ------------------------------------------------------------ the generator

    /// <summary>The files of one look, by their names on the car (CarLookCar.Targets).</summary>
    internal sealed class LookFiles
    {
        public Look Look;
        public Dictionary<string, byte[]> Files = new Dictionary<string, byte[]>();
        /// <summary>The new body atlas (RGB, 2048x2048) and the new sheet (RGBA), for previews.</summary>
        public byte[] Atlas, Sheet;
        public int SheetW, SheetH;
        /// <summary>The model the previews draw: the car's, or the sleigh.</summary>
        public GltfModel Model;
        public CarLookPainter Painter;
        public byte[] BanjinRgb = { 51, 51, 51 };
    }

    /// <summary>Holds the originals in memory (read once) and makes the files of a look.</summary>
    internal sealed class CarLookPainter
    {
        private static CarLookPainter _cached;
        private static readonly object Gate = new object();

        public static void Forget() { lock (Gate) _cached = null; }

        /// <summary>The originals from Carstick's folder; null (and why) when they are not there yet.</summary>
        public static CarLookPainter Get(out string problem) => Get(CarLookOriginals.CacheDir, out problem);

        public static CarLookPainter Get(string dir, out string problem)
        {
            lock (Gate)
            {
                problem = null;
                if (_cached != null && _cached.Dir == dir) return _cached;
                problem = CarLookOriginals.Problem(dir);
                if (problem != null) return null;
                _cached = new CarLookPainter(dir);
                return _cached;
            }
        }

        public readonly string Dir;
        public readonly Pvr Atlas, Banjin, Aorm, Normal;
        public readonly GltfModel Model;
        public readonly byte[] Sheet;
        public readonly int SheetW, SheetH;
        public readonly List<Frame> Frames = new List<Frame>();
        public const int N = 2048;

        // Where each atlas texel is on the car: position (cm) and the axis its surface mostly faces;
        // covered: 2 = drawn by a triangle of the body, 1 = within a few texels of one, 0 = unused.
        private readonly float[] _pos;
        private readonly byte[] _axis, _covered;

        public sealed class Frame { public string Name; public int X, Y, W, H, Cx, Cy; public bool Rotated; }

        private CarLookPainter(string dir)
        {
            Dir = dir;
            Atlas = Pvr.Read(Path.Combine(dir, "J1_complete0812.png.pvr"));
            Banjin = Pvr.Read(Path.Combine(dir, "Banjin3_albedometal.png.pvr"));
            Aorm = Pvr.Read(Path.Combine(dir, "0617_metalness_0617_roughness_J1_ao0813.png.pvr"), false);
            Normal = Pvr.Read(Path.Combine(dir, "test11_normal.exr.pvr"), false);
            Model = GltfModel.Load(Path.Combine(dir, "E245_J1_LHD.gltf"));
            Sheet = Img.ReadRgba(Path.Combine(dir, "carmodel.png"), out SheetW, out SheetH);
            var json = GltfModel.Json().DeserializeObject(File.ReadAllText(Path.Combine(dir, "carmodel.json"))) as Dictionary<string, object>;
            foreach (var kv in (Dictionary<string, object>)json["frames"])
            {
                var f = (Dictionary<string, object>)kv.Value;
                var fr = (Dictionary<string, object>)f["frame"];
                var ss = (Dictionary<string, object>)f["spriteSourceSize"];
                int I(Dictionary<string, object> d, string k) => Convert.ToInt32(d[k]);
                Frames.Add(new Frame
                {
                    Name = kv.Key, X = I(fr, "x"), Y = I(fr, "y"), W = I(fr, "w"), H = I(fr, "h"),
                    Cx = I(ss, "x"), Cy = I(ss, "y"), Rotated = f.ContainsKey("rotated") && f["rotated"] is bool r && r,
                });
            }
            _pos = new float[N * N * 3];
            _axis = new byte[N * N];
            _covered = new byte[N * N];
            BuildSurfaceMap();
        }

        /// <summary>Draws every triangle of the body paint's meshes into the atlas, keeping where it is on the car.</summary>
        private void BuildSurfaceMap()
        {
            var nrm = new float[N * N * 3];
            foreach (var m in Model.Meshes.Where(x => x.Material == "M_Vehicle_1"))
            {
                for (int t = 0; t + 2 < m.Idx.Length; t += 3)
                {
                    int i0 = m.Idx[t], i1 = m.Idx[t + 1], i2 = m.Idx[t + 2];
                    double ax = m.Uv[i0 * 2] * N, ay = m.Uv[i0 * 2 + 1] * N, bx = m.Uv[i1 * 2] * N, by = m.Uv[i1 * 2 + 1] * N, cx = m.Uv[i2 * 2] * N, cy = m.Uv[i2 * 2 + 1] * N;
                    double d = (by - cy) * (ax - cx) + (cx - bx) * (ay - cy);
                    if (Math.Abs(d) < 1e-9) continue;
                    int x0 = Math.Max(0, (int)Math.Floor(Math.Min(ax, Math.Min(bx, cx)))), x1 = Math.Min(N - 1, (int)Math.Ceiling(Math.Max(ax, Math.Max(bx, cx))));
                    int y0 = Math.Max(0, (int)Math.Floor(Math.Min(ay, Math.Min(by, cy)))), y1 = Math.Min(N - 1, (int)Math.Ceiling(Math.Max(ay, Math.Max(by, cy))));
                    for (int y = y0; y <= y1; y++)
                        for (int x = x0; x <= x1; x++)
                        {
                            double px = x + 0.5, py = y + 0.5;
                            double l1 = ((by - cy) * (px - cx) + (cx - bx) * (py - cy)) / d;
                            double l2 = ((cy - ay) * (px - cx) + (ax - cx) * (py - cy)) / d;
                            double l3 = 1 - l1 - l2;
                            if (l1 < -0.02 || l2 < -0.02 || l3 < -0.02) continue;
                            int o = y * N + x;
                            for (int k = 0; k < 3; k++)
                            {
                                _pos[o * 3 + k] = (float)(l1 * m.Pos[i0 * 3 + k] + l2 * m.Pos[i1 * 3 + k] + l3 * m.Pos[i2 * 3 + k]);
                                nrm[o * 3 + k] = (float)(l1 * m.Nrm[i0 * 3 + k] + l2 * m.Nrm[i1 * 3 + k] + l3 * m.Nrm[i2 * 3 + k]);
                            }
                            _covered[o] = 2;
                        }
                }
            }
            for (int o = 0; o < N * N; o++)
            {
                if (_covered[o] == 0) continue;
                float ax = Math.Abs(nrm[o * 3]), ay = Math.Abs(nrm[o * 3 + 1]), az = Math.Abs(nrm[o * 3 + 2]);
                _axis[o] = (byte)(ax >= ay && ax >= az ? 0 : ay >= az ? 1 : 2);
            }
            // Grow the islands by a few texels, so that filtering and the smaller mip levels do not
            // pull the original grey into the edges of a pattern.
            for (int pass = 0; pass < 6; pass++)
            {
                var add = new List<int>();
                for (int y = 0; y < N; y++)
                    for (int x = 0; x < N; x++)
                    {
                        int o = y * N + x;
                        if (_covered[o] != 0) continue;
                        int from = -1;
                        if (x > 0 && _covered[o - 1] != 0) from = o - 1;
                        else if (x < N - 1 && _covered[o + 1] != 0) from = o + 1;
                        else if (y > 0 && _covered[o - N] != 0) from = o - N;
                        else if (y < N - 1 && _covered[o + N] != 0) from = o + N;
                        if (from >= 0) { add.Add(o); add.Add(from); }
                    }
                for (int i = 0; i < add.Count; i += 2)
                {
                    int o = add[i], f = add[i + 1];
                    _pos[o * 3] = _pos[f * 3]; _pos[o * 3 + 1] = _pos[f * 3 + 1]; _pos[o * 3 + 2] = _pos[f * 3 + 2];
                    _axis[o] = _axis[f];
                    _covered[o] = 1;
                }
            }
        }

        /// <summary>Every file of a look. Nothing for the original car (its files stay as they are).</summary>
        public LookFiles Make(Look look)
        {
            var lf = new LookFiles { Look = look, Model = Model, Painter = this };
            if (look.IsOriginal)
            {
                lf.Atlas = Atlas.Level0;
                lf.Sheet = Sheet; lf.SheetW = SheetW; lf.SheetH = SheetH;
                return lf;
            }
            if (look.Sleigh) { CarLookSleigh.Make(this, look, lf); return lf; }

            double[] baseC = look.Base == null ? null : new double[] { look.Base.Value.R, look.Base.Value.G, look.Base.Value.B };
            lf.Atlas = PaintAtlas(look.Style, baseC);
            lf.Files["J1_complete0812.png.pvr"] = Atlas.WriteRgb(lf.Atlas);
            using (var b = Img.FromRgb(lf.Atlas, N, N)) lf.Files["J1_complete0812.png"] = Img.Png(b);
            if (baseC != null)
            {
                // The small part painted solid grey 51: the same colour, in the same shade.
                var px = new byte[3];
                for (int c = 0; c < 3; c++) px[c] = ClampByte(CarLook.Tint(baseC[c], 51, CarLook.PaintRef3D));
                lf.BanjinRgb = px;
                lf.Files["Banjin3_albedometal.png.pvr"] = Banjin.WriteSolid(px);
                using (var b = new Bitmap(Banjin.Width, Banjin.Height, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(b)) g.Clear(Color.FromArgb(255, px[0], px[1], px[2]));
                    lf.Files["Banjin3_albedometal.png"] = Img.Png(b);
                }
            }
            lf.Sheet = PaintSheet(look.Style, baseC);
            lf.SheetW = SheetW; lf.SheetH = SheetH;
            using (var b = Img.FromRgba(lf.Sheet, SheetW, SheetH)) lf.Files["carmodel.png"] = Img.Png(b);
            return lf;
        }

        public static byte ClampByte(double v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : Math.Round(v));

        /// <summary>The body atlas in a new paint: the baked shading kept, the black trim and the chrome left alone.</summary>
        public byte[] PaintAtlas(string style, double[] baseC)
        {
            var src = Atlas.Level0;
            var dst = new byte[src.Length];
            bool original = baseC == null;
            var greyC = new double[] { CarLook.PaintRef3D, CarLook.PaintRef3D, CarLook.PaintRef3D };
            Parallel.For(0, N, y =>
            {
                for (int x = 0; x < N; x++)
                {
                    int o = y * N + x, p = o * 3;
                    double v = (src[p] + src[p + 1] + src[p + 2]) / 3.0;
                    double w = CarLook.PaintWeight3D(v);
                    double a = 0, sr = 0, sg = 0, sb = 0;
                    if (style != "none" && _covered[o] != 0)
                        a = CarLook.Pattern(style, _pos[o * 3], _pos[o * 3 + 1], _pos[o * 3 + 2], _axis[o], baseC ?? greyC, original, out sr, out sg, out sb);
                    if (original && a <= 0) { dst[p] = src[p]; dst[p + 1] = src[p + 1]; dst[p + 2] = src[p + 2]; continue; }
                    double tr, tg, tb, k;
                    if (original) { tr = sr; tg = sg; tb = sb; k = w * a; }
                    else { tr = CarLook.Lerp(baseC[0], sr, a); tg = CarLook.Lerp(baseC[1], sg, a); tb = CarLook.Lerp(baseC[2], sb, a); k = w; }
                    dst[p] = ClampByte(CarLook.Lerp(src[p], CarLook.Tint(tr, v, CarLook.PaintRef3D), k));
                    dst[p + 1] = ClampByte(CarLook.Lerp(src[p + 1], CarLook.Tint(tg, v, CarLook.PaintRef3D), k));
                    dst[p + 2] = ClampByte(CarLook.Lerp(src[p + 2], CarLook.Tint(tb, v, CarLook.PaintRef3D), k));
                }
            });
            return dst;
        }

        // The flat top view: every frame of the sheet is a piece of one 948x1188 picture of the car
        // seen from above, front up. The car's body spans 213 px across (190 cm) and 517 px along
        // (460 cm, closed boot) from (367, 339).
        public const double SheetCx = 473.5, SheetFront = 339, SheetPxPerCmX = 213.0 / 190, SheetPxPerCmZ = 517.0 / 460;

        public Frame FrameAt(int sx, int sy) => Frames.FirstOrDefault(f => sx >= f.X && sx < f.X + (f.Rotated ? f.H : f.W) && sy >= f.Y && sy < f.Y + (f.Rotated ? f.W : f.H));

        /// <summary>The sprite sheet in the new paint: grey body pixels only (not the glass, the lights or the tyres).</summary>
        public byte[] PaintSheet(string style, double[] baseC)
        {
            var dst = (byte[])Sheet.Clone();
            bool original = baseC == null;
            var greyC = new double[] { CarLook.PaintRef2D, CarLook.PaintRef2D, CarLook.PaintRef2D };
            var frameOf = new Frame[SheetW * SheetH];
            foreach (var f in Frames)
                for (int y = f.Y; y < f.Y + (f.Rotated ? f.W : f.H) && y < SheetH; y++)
                    for (int x = f.X; x < f.X + (f.Rotated ? f.H : f.W) && x < SheetW; x++) frameOf[y * SheetW + x] = f;
            Parallel.For(0, SheetH, y =>
            {
                for (int x = 0; x < SheetW; x++)
                {
                    int o = y * SheetW + x, p = o * 4;
                    var f = frameOf[o];
                    if (f == null || f.Name.StartsWith("TIRE", StringComparison.OrdinalIgnoreCase) || Sheet[p + 3] == 0) continue;
                    double cx = f.Cx + (f.Rotated ? (y - f.Y) : (x - f.X)), cy = f.Cy + (f.Rotated ? (f.H - 1 - (x - f.X)) : (y - f.Y));
                    int r0 = Sheet[p], g0 = Sheet[p + 1], b0 = Sheet[p + 2];
                    double v = (r0 + g0 + b0) / 3.0, sat = Math.Max(r0, Math.Max(g0, b0)) - Math.Min(r0, Math.Min(g0, b0));
                    double w = CarLook.Ss(57, 66, v) * (1 - CarLook.Ss(25, 45, sat)) * (1 - CarLook.Ss(170, 210, v));
                    // The windscreen is as light as the darker paint: only the bonnet's lighter edge over it is painted.
                    if (cy >= 472 && cy <= 558 && Math.Abs(cx - SheetCx) < 100) w *= CarLook.Ss(70, 80, v);
                    if (w <= 0) continue;
                    double X = (SheetCx - cx) / SheetPxPerCmX, Z = 270 - (cy - SheetFront) / SheetPxPerCmZ;
                    double a = 0, sr = 0, sg = 0, sb = 0;
                    if (style != "none") a = CarLook.Pattern(style, X, 160, Z, 1, baseC ?? greyC, original, out sr, out sg, out sb);
                    if (original && a <= 0) continue;
                    double tr, tg, tb, k;
                    if (original) { tr = sr; tg = sg; tb = sb; k = w * a; }
                    else { tr = CarLook.Lerp(baseC[0], sr, a); tg = CarLook.Lerp(baseC[1], sg, a); tb = CarLook.Lerp(baseC[2], sb, a); k = w; }
                    dst[p] = ClampByte(CarLook.Lerp(r0, CarLook.Tint(tr, v, CarLook.PaintRef2D), k));
                    dst[p + 1] = ClampByte(CarLook.Lerp(g0, CarLook.Tint(tg, v, CarLook.PaintRef2D), k));
                    dst[p + 2] = ClampByte(CarLook.Lerp(b0, CarLook.Tint(tb, v, CarLook.PaintRef2D), k));
                }
            });
            return dst;
        }
    }
}
