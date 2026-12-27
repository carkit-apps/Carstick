using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Threading.Tasks;

namespace Carstick
{
    /// <summary>A 3D vector (double).</summary>
    internal struct V
    {
        public double X, Y, Z;
        public V(double x, double y, double z) { X = x; Y = y; Z = z; }
        public static V operator +(V a, V b) => new V(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static V operator -(V a, V b) => new V(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static V operator -(V a) => new V(-a.X, -a.Y, -a.Z);
        public static V operator *(V a, double k) => new V(a.X * k, a.Y * k, a.Z * k);
        public double Dot(V b) => X * b.X + Y * b.Y + Z * b.Z;
        public V Cross(V b) => new V(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
        public double Len => Math.Sqrt(X * X + Y * Y + Z * Z);
        public V Unit { get { double l = Len; return l < 1e-12 ? new V(0, 1, 0) : this * (1 / l); } }
    }

    /// <summary>
    /// Previews, drawn on the laptop with a small software renderer: the model's triangles, the
    /// body textured with the new atlas, the other parts in flat colours. Rough, but it shows
    /// what goes where.
    /// </summary>
    internal static class CarLookRender
    {
        private sealed class Target
        {
            public int W, H;
            public float[] Depth;
            public byte[] Rgba;
            public Target(int w, int h)
            {
                W = w; H = h;
                Depth = new float[w * h];
                for (int i = 0; i < Depth.Length; i++) Depth[i] = float.MinValue;
                Rgba = new byte[w * h * 4];
            }
        }

        /// <summary>Flat colours for the parts that are not the painted body.</summary>
        private static int[] PartColour(string material, LookFiles lf)
        {
            switch (material)
            {
                case "Glass_1": return new[] { 34, 40, 50 };
                case "Wheel_1": return new[] { 46, 46, 48 };
                case "Light_1": case "light_albedometal_1": return new[] { 196, 200, 206 };
                case "Banjin_1": return new int[] { lf.BanjinRgb[0], lf.BanjinRgb[1], lf.BanjinRgb[2] };
                case "E5_1": return new[] { 220, 220, 220 };
                case "ZD_1": return new[] { 34, 34, 36 };
                case "Hoodin_1": return new[] { 20, 20, 20 };
                default: return new[] { 30, 30, 32 };
            }
        }

        /// <summary>Draws a mesh: transform maps a model point to (screen x, screen y, depth: larger is nearer).</summary>
        private static void Draw(Target t, GMesh m, Func<V, V> transform, Func<V, V> rotateNormal, V light, byte[] atlas, int[] flat)
        {
            int n = m.VertexCount;
            var sp = new V[n];
            for (int i = 0; i < n; i++) sp[i] = transform(new V(m.Pos[i * 3], m.Pos[i * 3 + 1], m.Pos[i * 3 + 2]));
            const int AN = CarLookPainter.N;
            for (int k = 0; k + 2 < m.Idx.Length; k += 3)
            {
                int i0 = m.Idx[k], i1 = m.Idx[k + 1], i2 = m.Idx[k + 2];
                V a = sp[i0], b = sp[i1], c = sp[i2];
                double d = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
                if (Math.Abs(d) < 1e-9) continue;
                int x0 = Math.Max(0, (int)Math.Floor(Math.Min(a.X, Math.Min(b.X, c.X)))), x1 = Math.Min(t.W - 1, (int)Math.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X))));
                int y0 = Math.Max(0, (int)Math.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y)))), y1 = Math.Min(t.H - 1, (int)Math.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y))));
                if (x1 < x0 || y1 < y0) continue;
                // Flat shading per triangle from its vertex normals, turned toward the viewer.
                var nn = rotateNormal(new V(m.Nrm[i0 * 3] + m.Nrm[i1 * 3] + m.Nrm[i2 * 3], m.Nrm[i0 * 3 + 1] + m.Nrm[i1 * 3 + 1] + m.Nrm[i2 * 3 + 1], m.Nrm[i0 * 3 + 2] + m.Nrm[i1 * 3 + 2] + m.Nrm[i2 * 3 + 2])).Unit;
                if (nn.Z < 0) nn = -nn;
                double shade = 0.36 + 0.64 * Math.Max(0, nn.Dot(light)) + 0.12 * Math.Pow(Math.Max(0, nn.Dot((light + new V(0, 0, 1)).Unit)), 24);
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        double px = x + 0.5, py = y + 0.5;
                        double l1 = ((b.Y - c.Y) * (px - c.X) + (c.X - b.X) * (py - c.Y)) / d;
                        double l2 = ((c.Y - a.Y) * (px - c.X) + (a.X - c.X) * (py - c.Y)) / d;
                        double l3 = 1 - l1 - l2;
                        if (l1 < 0 || l2 < 0 || l3 < 0) continue;
                        float z = (float)(l1 * a.Z + l2 * b.Z + l3 * c.Z);
                        int o = y * t.W + x;
                        if (z <= t.Depth[o]) continue;
                        t.Depth[o] = z;
                        double r, g, bl;
                        if (atlas != null)
                        {
                            double u = l1 * m.Uv[i0 * 2] + l2 * m.Uv[i1 * 2] + l3 * m.Uv[i2 * 2];
                            double v = l1 * m.Uv[i0 * 2 + 1] + l2 * m.Uv[i1 * 2 + 1] + l3 * m.Uv[i2 * 2 + 1];
                            int tx = Math.Max(0, Math.Min(AN - 1, (int)(CarLook.Frac(u) * AN))), ty = Math.Max(0, Math.Min(AN - 1, (int)(CarLook.Frac(v) * AN)));
                            int p = (ty * AN + tx) * 3;
                            r = atlas[p]; g = atlas[p + 1]; bl = atlas[p + 2];
                            // The atlas has its own baked shading: light it less.
                            shade = 0.55 + 0.45 * shade;
                        }
                        else { r = flat[0]; g = flat[1]; bl = flat[2]; }
                        t.Rgba[o * 4] = CarLookPainter.ClampByte(r * shade);
                        t.Rgba[o * 4 + 1] = CarLookPainter.ClampByte(g * shade);
                        t.Rgba[o * 4 + 2] = CarLookPainter.ClampByte(bl * shade);
                        t.Rgba[o * 4 + 3] = 255;
                    }
            }
        }

        private static IEnumerable<(GMesh mesh, byte[] atlas, int[] flat)> Parts(LookFiles lf)
        {
            foreach (var m in lf.Model.Meshes)
            {
                if (m.Material == "shadow_1" || m.Material == "M_NeiShi_1") continue;
                if (m.Material == "M_Vehicle_1") yield return (m, lf.Atlas, null);
                else yield return (m, null, PartColour(m.Material, lf));
            }
        }

        /// <summary>A view of the model: yaw around the vertical (0: seen from the front, 90: from the car's left), pitch looking down.</summary>
        public static Bitmap View(LookFiles lf, double yawDeg, double pitchDeg, int w, int h, Color back)
        {
            var arm = SleighSurface(lf);
            if (arm != null) return ViewPbr(lf, arm, yawDeg, pitchDeg, w, h, back, 0);
            const int ss = 2;
            int W = w * ss, H = h * ss;
            double ya = yawDeg * Math.PI / 180, pa = pitchDeg * Math.PI / 180;
            V Rot(V p)
            {
                // Turn the car so that z (its front) points toward the viewer at yaw 0.
                double x1 = p.X * Math.Cos(ya) - p.Z * Math.Sin(ya), z1 = p.X * Math.Sin(ya) + p.Z * Math.Cos(ya);
                double y2 = p.Y * Math.Cos(pa) - z1 * Math.Sin(pa), z2 = p.Y * Math.Sin(pa) + z1 * Math.Cos(pa);
                return new V(x1, y2, z2);
            }
            var parts = Parts(lf).ToList();
            double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
            foreach (var part in parts)
                for (int i = 0; i < part.mesh.VertexCount; i++)
                {
                    var r = Rot(new V(part.mesh.Pos[i * 3], part.mesh.Pos[i * 3 + 1], part.mesh.Pos[i * 3 + 2]));
                    minX = Math.Min(minX, r.X); maxX = Math.Max(maxX, r.X); minY = Math.Min(minY, r.Y); maxY = Math.Max(maxY, r.Y);
                }
            double scale = Math.Min(W * 0.9 / (maxX - minX), H * 0.86 / (maxY - minY));
            double ox = W / 2.0 - (minX + maxX) / 2 * scale, oy = H / 2.0 + (minY + maxY) / 2 * scale;
            V Tr(V p) { var r = Rot(p); return new V(ox + r.X * scale, oy - r.Y * scale, r.Z); }
            var light = new V(-0.35, 0.65, 0.68).Unit;
            light = new V(light.X, -light.Y, light.Z); // screen y grows downward
            var t = new Target(W, H);
            foreach (var part in parts)
                Draw(t, part.mesh, Tr, n => { var r = Rot(n); return new V(r.X, -r.Y, r.Z); }, light, part.atlas, part.flat);
            return Compose(t, w, h, back);
        }

        private static Bitmap Compose(Target t, int w, int h, Color back)
        {
            using (var big = Img.FromRgba(t.Rgba, t.W, t.H))
            {
                var bmp = new Bitmap(w, h);
                using (var g = Graphics.FromImage(bmp))
                {
                    using (var br = new LinearGradientBrush(new Rectangle(0, 0, w, h), System.Windows.Forms.ControlPaint.Light(back, 0.25f), back, 90f)) g.FillRectangle(br, 0, 0, w, h);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(big, new Rectangle(0, 0, w, h));
                }
                return bmp;
            }
        }

        /// <summary>
        /// The model seen straight from above, for the flat top view's sheet: RGBA on a canvas of
        /// cw x ch px, where model x maps to cx - x * pxX and z to front + (270 - z) * pxZ.
        /// </summary>
        public static byte[] TopView(GMesh m, byte[] atlas, int cw, int ch, double cx, double front, double pxX, double pxZ, byte[] arm = null)
        {
            const int ss = 3;
            var t = new Target(cw * ss, ch * ss);
            V Tr(V p) => new V((cx - p.X * pxX) * ss, (front + (270 - p.Z) * pxZ) * ss, p.Y);
            if (arm != null)
            {
                // Lit as the parking view lights the 3D model (its own shader, seen from straight above).
                var g = Raster(m, t.W, t.H, p => new V((cx - p.X * pxX) * ss, (front + (270 - p.Z) * pxZ) * ss, -p.Y), false);
                ShadeBuf(g, m, atlas, arm, p => new V(0, 1, 0), t.Rgba);
            }
            else
            {
                // Light from above and a little from the front left, as the car's own sprites are lit.
                var light = new V(0.25, -0.35, 0.9).Unit;
                Draw(t, m, Tr, n => new V(-n.X, -n.Z, n.Y), light, atlas, null);
            }
            var outp = new byte[cw * ch * 4];
            Parallel.For(0, ch, y =>
            {
                for (int x = 0; x < cw; x++)
                {
                    double r = 0, g = 0, b = 0, a = 0;
                    for (int j = 0; j < ss; j++)
                        for (int i = 0; i < ss; i++)
                        {
                            int o = ((y * ss + j) * t.W + x * ss + i) * 4;
                            double al = t.Rgba[o + 3] / 255.0;
                            r += t.Rgba[o] * al; g += t.Rgba[o + 1] * al; b += t.Rgba[o + 2] * al; a += al;
                        }
                    int q = (y * cw + x) * 4;
                    if (a <= 0) continue;
                    outp[q] = CarLookPainter.ClampByte(r / a); outp[q + 1] = CarLookPainter.ClampByte(g / a); outp[q + 2] = CarLookPainter.ClampByte(b / a);
                    outp[q + 3] = CarLookPainter.ClampByte(a / (ss * ss) * 255);
                }
            });
            return outp;
        }

        /// <summary>
        /// The preview shown in the window and written by the tests: a three-quarter view, a side
        /// view, the flat top view as the parking screen's left half shows it, and the atlas.
        /// </summary>
        public static Bitmap Preview(LookFiles lf, int w = 1280, int h = 720, string title = null)
        {
            var back = Color.FromArgb(38, 41, 48);
            var bmp = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(24, 26, 31));
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                int leftW = (int)(w * 0.62), pad = 8;
                using (var v = View(lf, 38, 22, leftW - 2 * pad, h - 2 * pad - 210, back)) g.DrawImage(v, pad, pad);
                using (var v = View(lf, 90, 4, leftW - 2 * pad, 200, back)) g.DrawImage(v, pad, h - pad - 200);
                // The flat top view: the closed car's frame of the sheet.
                var painterFrame = FrameRect(lf);
                int rx = leftW + pad, rw = w - leftW - 2 * pad;
                int topW = rw / 2 - pad / 2;
                using (var sheet = Img.FromRgba(lf.Sheet, lf.SheetW, lf.SheetH))
                using (var br = new SolidBrush(back))
                {
                    var box = new Rectangle(rx, pad, topW, h - 2 * pad);
                    g.FillRectangle(br, box);
                    if (painterFrame.Width > 0)
                    {
                        double k = Math.Min((box.Width - 16.0) / painterFrame.Width, (box.Height - 40.0) / painterFrame.Height);
                        int dw = (int)(painterFrame.Width * k), dh = (int)(painterFrame.Height * k);
                        g.DrawImage(sheet, new Rectangle(box.X + (box.Width - dw) / 2, box.Y + 30, dw, dh), painterFrame, GraphicsUnit.Pixel);
                    }
                    Caption(g, "Top view (2D)", box.X + 8, box.Y + 6);
                }
                using (var atlas = Img.FromRgb(lf.Atlas, CarLookPainter.N, CarLookPainter.N))
                {
                    int ax = rx + topW + pad, aw = rw - topW - pad;
                    int side = Math.Min(aw, h - 2 * pad - 30);
                    g.DrawImage(atlas, new Rectangle(ax, pad + 30, side, side));
                    Caption(g, "Paint texture", ax + 4, pad + 6);
                }
                Caption(g, title ?? lf.Look.Describe(), pad + 8, pad + 6, 13);
            }
            return bmp;
        }

        // ------------------------------------------------------------ the car's own lighting (the sleigh)

        // The parking view lights its model with image-based lighting only (animation3d/shader/pbr.fs: an
        // irradiance cube map and a prefiltered one, no lamps; albedo, ao/roughness/metal from textures)
        // and Reinhard tone mapping. These tables are the car's own cube maps (animation3d/models/cube)
        // averaged around the vertical: radiance by elevation in 36 steps of 5 degrees, straight down to
        // straight up. Red of the prefiltered levels 0, 2, 4, 6, 8 (the shader's lod is roughness * 8), the
        // sky's tint (green/red, blue/red), and the irradiance.
        private static readonly float[][] PreR =
        {
            new[] { .467f, .467f, .467f, .467f, .467f, .467f, .467f, .467f, .466f, .358f, .206f, .143f, .139f, .142f, .156f, .204f, .298f, .44f, .621f, 1.086f, 1.525f, 1.338f, 1.17f, 1.04f, .949f, .89f, .854f, .812f, .772f, .731f, .689f, .647f, .605f, .562f, .519f, .48f },
            new[] { .465f, .464f, .464f, .463f, .462f, .459f, .453f, .44f, .406f, .333f, .248f, .193f, .174f, .179f, .207f, .265f, .364f, .508f, .72f, 1.007f, 1.222f, 1.234f, 1.15f, 1.054f, .972f, .911f, .863f, .821f, .781f, .741f, .702f, .663f, .625f, .589f, .559f, .539f },
            new[] { .437f, .435f, .432f, .425f, .417f, .406f, .393f, .376f, .357f, .339f, .327f, .323f, .332f, .355f, .4f, .461f, .53f, .606f, .724f, .8f, .865f, .916f, .943f, .945f, .933f, .912f, .884f, .854f, .824f, .795f, .766f, .741f, .719f, .7f, .688f, .682f },
            new[] { .375f, .375f, .375f, .375f, .375f, .377f, .381f, .384f, .386f, .407f, .423f, .427f, .44f, .521f, .552f, .552f, .552f, .552f, .743f, .744f, .743f, .744f, .766f, .824f, .833f, .835f, .84f, .842f, .841f, .837f, .823f, .814f, .814f, .814f, .814f, .814f },
            new[] { .339f, .339f, .339f, .339f, .339f, .339f, .339f, .339f, .339f, .492f, .61f, .646f, .646f, .646f, .646f, .646f, .646f, .646f, .646f, .646f, .646f, .646f, .646f, .646f, .646f, .672f, .759f, .869f, .869f, .869f, .869f, .869f, .869f, .869f, .869f, .869f },
        };
        private static readonly float[] TintG = { 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1.001f, 1.001f, 1.002f, 1.004f, 1.006f, 1.011f, 1.017f, 1.027f, 1.036f, 1.046f, 1.059f, 1.076f, 1.089f, 1.098f, 1.107f, 1.115f, 1.121f, 1.126f, 1.131f, 1.135f, 1.138f, 1.139f, 1.14f, 1.141f, 1.142f, 1.144f, 1.145f, 1.146f };
        private static readonly float[] TintB = { 1f, 1f, 1f, 1f, 1f, 1f, 1.001f, 1.001f, 1.001f, 1.002f, 1.005f, 1.009f, 1.015f, 1.025f, 1.04f, 1.062f, 1.084f, 1.107f, 1.137f, 1.177f, 1.211f, 1.234f, 1.253f, 1.272f, 1.288f, 1.301f, 1.31f, 1.316f, 1.321f, 1.324f, 1.326f, 1.328f, 1.33f, 1.332f, 1.335f, 1.336f };
        private static readonly float[] IrrR = { .369f, .363f, .357f, .358f, .365f, .376f, .39f, .406f, .424f, .443f, .464f, .485f, .508f, .532f, .556f, .58f, .605f, .627f, .653f, .674f, .698f, .718f, .738f, .756f, .773f, .789f, .804f, .816f, .827f, .837f, .844f, .848f, .85f, .846f, .841f, .838f };
        private static readonly float[] IrrG = { .372f, .366f, .359f, .36f, .368f, .381f, .397f, .416f, .437f, .459f, .484f, .509f, .536f, .564f, .593f, .622f, .651f, .678f, .709f, .735f, .763f, .788f, .812f, .834f, .855f, .875f, .893f, .909f, .923f, .935f, .944f, .95f, .953f, .95f, .944f, .94f };
        private static readonly float[] IrrB = { .376f, .369f, .362f, .364f, .373f, .388f, .407f, .429f, .454f, .482f, .511f, .542f, .575f, .608f, .644f, .678f, .715f, .748f, .785f, .817f, .851f, .882f, .912f, .94f, .966f, .991f, 1.013f, 1.034f, 1.051f, 1.067f, 1.079f, 1.088f, 1.093f, 1.09f, 1.083f, 1.078f };

        private static double Tab(float[] t, double y)
        {
            double f = (Math.Asin(y < -1 ? -1 : y > 1 ? 1 : y) * (180 / Math.PI) + 87.5) / 5;
            if (f <= 0) return t[0];
            if (f >= 35) return t[35];
            int i = (int)f;
            return t[i] + (t[i + 1] - t[i]) * (f - i);
        }

        /// <summary>
        /// One pixel as the car's shader draws it: albedo in sRGB (0..255), ao, roughness and metal
        /// (0..1), the unit normal and the unit vector toward the eye. sRGB out.
        /// </summary>
        internal static void Shade(double r, double g, double b, double ao, double rough, double metal, V n, V v, out byte or, out byte og, out byte ob)
        {
            double nv = n.Dot(v);
            if (nv < 0) { n = -n; nv = -nv; }
            var refl = n * (2 * nv) - v;
            double lod = rough * 4;
            int l0 = Math.Min(3, (int)lod);
            double lk = Math.Min(1, lod - l0);
            double pre = Tab(PreR[l0], refl.Y) * (1 - lk) + Tab(PreR[l0 + 1], refl.Y) * lk;
            double pg = pre * Tab(TintG, refl.Y), pb = pre * Tab(TintB, refl.Y);
            // Karis' fit of the split-sum BRDF table (the car's brdf_disable_mipmap.pvr).
            double rx = 1 - rough, ry = 0.0425 - 0.0275 * rough, rz = 1.04 - 0.572 * rough, rw = -0.04 + 0.022 * rough;
            double a004 = Math.Min(rx * rx, Math.Pow(2, -9.28 * nv)) * rx + ry;
            double A = -1.04 * a004 + rz, B = 1.04 * a004 + rw;
            double fp = Math.Pow(1 - nv, 5);
            byte Ch(double c, double irr, double pref)
            {
                double alb = Math.Pow(c / 255, 2.2);
                double f0 = 0.04 + (alb - 0.04) * metal;
                double F = f0 + (Math.Max(1 - rough, f0) - f0) * fp;
                double col = ((1 - F) * (1 - metal) * irr * alb + pref * (F * A + B)) * ao;
                col /= col + 1;
                return CarLookPainter.ClampByte(Math.Pow(col, 1 / 2.2) * 255);
            }
            or = Ch(r, Tab(IrrR, n.Y), pre);
            og = Ch(g, Tab(IrrG, n.Y), pg);
            ob = Ch(b, Tab(IrrB, n.Y), pb);
        }

        /// <summary>The sleigh's ao/roughness/metal map (its first level), or null for the car's looks.</summary>
        internal static byte[] SleighSurface(LookFiles lf)
        {
            if (lf?.Look == null || !lf.Look.Sleigh || !lf.Files.TryGetValue("0617_metalness_0617_roughness_J1_ao0813.png.pvr", out var pvr)) return null;
            int head = 52 + BitConverter.ToInt32(pvr, 48), n = CarLookPainter.N * CarLookPainter.N * 3;
            if (pvr.Length < head + n) return null;
            var arm = new byte[n];
            Buffer.BlockCopy(pvr, head, arm, 0, n);
            return arm;
        }

        /// <summary>Which triangle (and where in it) each pixel shows.</summary>
        private sealed class GBuf
        {
            public int W, H;
            public int[] Tri;
            public float[] B1, B2, Z;
        }

        /// <summary>
        /// The triangles of one mesh into a buffer: proj maps a model point to (screen x, screen y,
        /// depth: larger is farther; for a perspective view the distance along the view axis).
        /// </summary>
        private static GBuf Raster(GMesh m, int W, int H, Func<V, V> proj, bool persp)
        {
            var g = new GBuf { W = W, H = H, Tri = new int[W * H], B1 = new float[W * H], B2 = new float[W * H], Z = new float[W * H] };
            for (int i = 0; i < W * H; i++) { g.Tri[i] = -1; g.Z[i] = float.MaxValue; }
            int n = m.VertexCount;
            var sp = new V[n];
            for (int i = 0; i < n; i++) sp[i] = proj(new V(m.Pos[i * 3], m.Pos[i * 3 + 1], m.Pos[i * 3 + 2]));
            for (int k = 0; k + 2 < m.Idx.Length; k += 3)
            {
                V a = sp[m.Idx[k]], b = sp[m.Idx[k + 1]], c = sp[m.Idx[k + 2]];
                if (persp && (a.Z <= 1 || b.Z <= 1 || c.Z <= 1)) continue;
                double d = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
                if (Math.Abs(d) < 1e-12) continue;
                int x0 = Math.Max(0, (int)Math.Floor(Math.Min(a.X, Math.Min(b.X, c.X)))), x1 = Math.Min(W - 1, (int)Math.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X))));
                int y0 = Math.Max(0, (int)Math.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y)))), y1 = Math.Min(H - 1, (int)Math.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y))));
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        double px = x + 0.5, py = y + 0.5;
                        double l1 = ((b.Y - c.Y) * (px - c.X) + (c.X - b.X) * (py - c.Y)) / d;
                        double l2 = ((c.Y - a.Y) * (px - c.X) + (a.X - c.X) * (py - c.Y)) / d;
                        double l3 = 1 - l1 - l2;
                        if (l1 < -1e-7 || l2 < -1e-7 || l3 < -1e-7) continue;
                        double z, p1, p2;
                        if (persp)
                        {
                            double w1 = l1 / a.Z, w2 = l2 / b.Z, w3 = l3 / c.Z, s = w1 + w2 + w3;
                            z = 1 / s; p1 = w1 / s; p2 = w2 / s;
                        }
                        else { z = l1 * a.Z + l2 * b.Z + l3 * c.Z; p1 = l1; p2 = l2; }
                        int o = y * W + x;
                        if (z >= g.Z[o]) continue;
                        g.Z[o] = (float)z; g.Tri[o] = k / 3; g.B1[o] = (float)p1; g.B2[o] = (float)p2;
                    }
            }
            return g;
        }

        private static void Sample(byte[] tex, double u, double v, out double r, out double g, out double b)
        {
            const int n = CarLookPainter.N;
            double x = CarLook.Frac(u) * n - 0.5, y = CarLook.Frac(v) * n - 0.5;
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            double fx = x - x0, fy = y - y0;
            int xa = (x0 + n) % n, xb = (x0 + 1) % n, ya = (y0 + n) % n, yb = (y0 + 1) % n;
            double C(int xx, int yy, int c) => tex[(yy * n + xx) * 3 + c];
            double L(int c) => (C(xa, ya, c) * (1 - fx) + C(xb, ya, c) * fx) * (1 - fy) + (C(xa, yb, c) * (1 - fx) + C(xb, yb, c) * fx) * fy;
            r = L(0); g = L(1); b = L(2);
        }

        /// <summary>Shades every pixel a triangle covers into rgba (smooth normals, the atlas and the ao/roughness/metal map).</summary>
        private static void ShadeBuf(GBuf g, GMesh m, byte[] atlas, byte[] arm, Func<V, V> toEye, byte[] rgba)
        {
            Parallel.For(0, g.H, y =>
            {
                for (int x = 0; x < g.W; x++)
                {
                    int o = y * g.W + x, t = g.Tri[o];
                    if (t < 0) continue;
                    int i0 = m.Idx[t * 3], i1 = m.Idx[t * 3 + 1], i2 = m.Idx[t * 3 + 2];
                    double p1 = g.B1[o], p2 = g.B2[o], p3 = 1 - p1 - p2;
                    V At(float[] a, int k) => new V(a[i0 * k] * p1 + a[i1 * k] * p2 + a[i2 * k] * p3, a[i0 * k + 1] * p1 + a[i1 * k + 1] * p2 + a[i2 * k + 1] * p3,
                                                     k == 3 ? a[i0 * k + 2] * p1 + a[i1 * k + 2] * p2 + a[i2 * k + 2] * p3 : 0);
                    var pos = At(m.Pos, 3);
                    var nrm = At(m.Nrm, 3).Unit;
                    var uv = At(m.Uv, 2);
                    Sample(atlas, uv.X, uv.Y, out double r, out double gg, out double b);
                    double ao = 0.36, ro = 0.01, me = 0.13;
                    if (arm != null) { Sample(arm, uv.X, uv.Y, out ao, out ro, out me); ao /= 255; ro /= 255; me /= 255; }
                    Shade(r, gg, b, ao, ro, me, nrm, toEye(pos), out rgba[o * 4], out rgba[o * 4 + 1], out rgba[o * 4 + 2]);
                    rgba[o * 4 + 3] = 255;
                }
            });
        }

        /// <summary>
        /// The sleigh as the parking view lights it. fovDeg 0: an orthographic view fitted to the
        /// picture (the window's previews); otherwise a perspective camera distanceCm away from target.
        /// The ground carries a soft shadow like the car's own (its shadow mesh).
        /// </summary>
        private static Bitmap ViewPbr(LookFiles lf, byte[] arm, double yawDeg, double pitchDeg, int w, int h, Color back, double fovDeg, double distanceCm = 820, V target = default, double squeeze = 1)
        {
            const int ss = 2;
            int W = w * ss, H = h * ss;
            var m = lf.Model.Meshes[0];
            double ya = yawDeg * Math.PI / 180, pa = Math.Min(89.5, pitchDeg) * Math.PI / 180;
            var toCam = new V(Math.Cos(pa) * Math.Sin(ya), Math.Sin(pa), Math.Cos(pa) * Math.Cos(ya));
            var F = -toCam;
            var R = F.Cross(new V(0, 1, 0)).Unit;
            var U = R.Cross(F);
            bool persp = fovDeg > 0;
            V eye;
            double k, cx, cy;
            if (persp)
            {
                eye = target + toCam * distanceCm;
                k = H / 2.0 / Math.Tan(fovDeg * Math.PI / 360);
                cx = W / 2.0; cy = H / 2.0;
            }
            else
            {
                eye = toCam * 5000;
                double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
                for (int i = 0; i < m.VertexCount; i++)
                {
                    var q = new V(m.Pos[i * 3], m.Pos[i * 3 + 1], m.Pos[i * 3 + 2]) - eye;
                    double qx = q.Dot(R), qy = q.Dot(U);
                    minX = Math.Min(minX, qx); maxX = Math.Max(maxX, qx); minY = Math.Min(minY, qy); maxY = Math.Max(maxY, qy);
                }
                k = Math.Min(W * 0.9 / (maxX - minX), H * 0.86 / (maxY - minY));
                cx = W / 2.0 - (minX + maxX) / 2 * k; cy = H / 2.0 + (minY + maxY) / 2 * k;
            }
            V Proj(V p)
            {
                var q = p - eye;
                double z = q.Dot(F);
                return persp ? new V(cx + q.Dot(R) / z * k / squeeze, cy - q.Dot(U) / z * k, z) : new V(cx + q.Dot(R) * k, cy - q.Dot(U) * k, z);
            }
            var rgba = new byte[W * H * 4];
            Ground(rgba, W, H, px =>
            {
                // The ray through a pixel.
                double sx = (px.X - cx) / k * (persp ? squeeze : 1), sy = (cy - px.Y) / k;
                return persp ? (eye, (F + R * sx + U * sy).Unit) : (eye + R * sx + U * sy, F);
            });
            var g = Raster(m, W, H, Proj, persp);
            ShadeBuf(g, m, lf.Atlas, arm, p => persp ? (eye - p).Unit : toCam, rgba);
            using (var big = Img.FromRgba(rgba, W, H))
            {
                var bmp = new Bitmap(w, h);
                using (var gr = Graphics.FromImage(bmp))
                {
                    using (var br = new LinearGradientBrush(new Rectangle(0, 0, w, h), System.Windows.Forms.ControlPaint.Light(back, 0.25f), back, 90f)) gr.FillRectangle(br, 0, 0, w, h);
                    gr.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    gr.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    gr.DrawImage(big, new Rectangle(0, 0, w, h));
                }
                return bmp;
            }
        }

        /// <summary>
        /// The ground under the model: asphalt grey fading out with distance, darkened by a soft
        /// rectangle like the car's own shadow (shadow_1: under the footprint, shadowAlpha 0.6).
        /// </summary>
        private static void Ground(byte[] rgba, int W, int H, Func<V, (V o, V d)> ray)
        {
            Parallel.For(0, H, y =>
            {
                for (int x = 0; x < W; x++)
                {
                    var (o, d) = ray(new V(x + 0.5, y + 0.5, 0));
                    if (d.Y > -1e-4) continue;
                    double t = -o.Y / d.Y;
                    double gx = o.X + d.X * t, gz = o.Z + d.Z * t;
                    double far = Math.Sqrt(gx * gx + (gz - 40) * (gz - 40) * 0.45);
                    double alpha = 1 - CarLook.Ss(300, 520, far);
                    if (alpha <= 0) continue;
                    double ex = Math.Max(0, Math.Abs(gx) - 80), ez = Math.Max(0, Math.Abs(gz - 40) - 205);
                    double shadow = 0.6 * (1 - CarLook.Ss(0, 34, Math.Sqrt(ex * ex + ez * ez)));
                    double c = 92 * (1 - shadow);
                    int q = (y * W + x) * 4;
                    rgba[q] = CarLookPainter.ClampByte(c); rgba[q + 1] = CarLookPainter.ClampByte(c * 1.02); rgba[q + 2] = CarLookPainter.ClampByte(c * 1.06);
                    rgba[q + 3] = CarLookPainter.ClampByte(alpha * 255);
                }
            });
        }

        /// <summary>
        /// The sleigh from a perspective camera like the parking view's own, as measured on the car's
        /// screenshots (its 3D pane, 1515 x 1122): about 9 m from the middle of the footprint, 30
        /// degrees of view, and its picture 1.35 times narrower than its projection (a square
        /// projection shown in the wider pane). Yaw 0 from the front, 90 from the car's left; pitch
        /// looking down. Null for the car's looks.
        /// </summary>
        public static Bitmap ParkView(LookFiles lf, double yawDeg, double pitchDeg, int w, int h, double distanceCm = 900, double fovDeg = 29.5, double targetY = 60, double squeeze = 1.35,
                                      double targetX = 0, double targetZ = 0)
        {
            var arm = SleighSurface(lf);
            return arm == null ? null : ViewPbr(lf, arm, yawDeg, pitchDeg, w, h, Color.FromArgb(38, 41, 48), fovDeg, distanceCm, new V(targetX, targetY, targetZ), squeeze);
        }

        private static Rectangle FrameRect(LookFiles lf)
        {
            var f = lf.Painter?.Frames.FirstOrDefault(x => x.Name.StartsWith("BASE_CE_CB", StringComparison.OrdinalIgnoreCase));
            return f == null ? new Rectangle(431, 1, 213, 517) : new Rectangle(f.X, f.Y, f.W, f.H);
        }

        private static void Caption(Graphics g, string s, float x, float y, float size = 10.5f)
        {
            using (var f = new Font("Segoe UI", size, FontStyle.Bold))
            using (var b = new SolidBrush(Color.FromArgb(225, 228, 234)))
                g.DrawString(s, f, b, x, y);
        }
    }
}
