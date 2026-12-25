using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Carstick
{
    /// <summary>
    /// Santa's sleigh in place of the car: a model made here, from code (nothing downloaded), in the
    /// car's frame and footprint (cm; x to the car's left, y up, z to the front; the car spans
    /// x -94..94, y 0..167, z -190..270), with Santa at the reins on the driver's side.
    ///
    /// What the parking view's renderer allows (libCarAnimation3D.so, through Assimp): the model's 68
    /// meshes are used by their position in the file (doors, wheels, glass and lights are moved or
    /// blended by index), each mesh one primitive with one material (Assimp makes a mesh of every
    /// primitive, so a second primitive would shift every index after it), and no animation of the file
    /// is played. So the whole sleigh is mesh 0 (E245:Vehicle, material M_Vehicle_1) and everything on
    /// it shares that material's three textures: one 2048 x 2048 colour atlas, one ao/roughness/metal
    /// map, one normal map. The shadow (mesh 65) keeps the car's own; every other mesh is one tiny
    /// triangle hidden inside a bench. Mesh 0 stays within 16-bit indices, as the original file is
    /// written. No reindeer: the renderer cannot make them run.
    ///
    /// The car's shader lights the model with image-based light only (no lamps), so the forms read
    /// through their shape, their reflections and the occlusion baked into the textures. Every surface
    /// is a smooth parametric patch (lofts, sweeps along splines and clothoid scrolls, rounded pillows)
    /// with a place of its own in the atlas; the atlas is painted from each texel's position on the model
    /// (quilting, embroidered snowflakes, stripes, ribbons, fur), and the occlusion is ray-traced at
    /// every vertex, the ground included. The normal map is flat: its tangent frame depends on how the
    /// renderer flips texture coordinates, which cannot be known from here.
    /// </summary>
    internal static class CarLookSleigh
    {
        private const int N = CarLookPainter.N;

        // ============================================================ painting a texel

        /// <summary>One texel being painted: where it is on the model (in), what it looks like (out).</summary>
        private struct Tx
        {
            public V P, N, L;          // position and normal (the car's frame), position in the part's own frame
            public double Q1, Q2, Ao;  // the part's surface coordinates; occlusion (1: open)
            public double R, G, B, Rough, Metal, Occ;
            public void C(double[] c, double k = 1) { R = c[0] * k; G = c[1] * k; B = c[2] * k; }
            public void Mul(double k) { R *= k; G *= k; B *= k; }
            public void Mix(double[] c, double k) { R += (c[0] - R) * k; G += (c[1] - G) * k; B += (c[2] - B) * k; }
        }

        /// <summary>The colours that change with the look.</summary>
        private sealed class Pal
        {
            public double[] Body, Flake, Bow;
        }

        private delegate void Painter(ref Tx t, Pal pal);

        // ============================================================ surface patches

        /// <summary>A grid of vertices (Nu x Nv quads), with its own rectangle in the atlas.</summary>
        private sealed class Patch
        {
            public int Nu, Nv;
            public bool WrapU, WrapV;
            public V[] P, N;
            public double[] Q1, Q2;
            public float[] Ao;
            public Painter Paint;
            public double Dens = 1;
            public V O, Ax = new V(1, 0, 0), Ay = new V(0, 1, 0), Az = new V(0, 0, 1);
            public Func<int, int, V> Outward;
            public double Lu, Lv;
            public int X0, Y0, Cw, Ch;
            public bool Rot;
            public int Idx(int i, int j) => j * (Nu + 1) + i;
            public int Count => (Nu + 1) * (Nv + 1);
        }

        private static V Vx(double x, double y, double z) => new V(x, y, z);
        private static V Lerp(V a, V b, double t) => a + (b - a) * t;
        private static double Clamp01(double x) => x < 0 ? 0 : x > 1 ? 1 : x;
        private static double Ss(double a, double b, double x) => CarLook.Ss(a, b, x);

        /// <summary>Normals from the grid itself (central differences; wraps where the grid closes), turned outward.</summary>
        private static void GridNormals(Patch p)
        {
            int nu = p.Nu, nv = p.Nv;
            p.N = new V[p.P.Length];
            for (int j = 0; j <= nv; j++)
                for (int i = 0; i <= nu; i++)
                {
                    int il, ir, jd, ju;
                    if (p.WrapU) { il = (i - 1 + nu) % nu; ir = (i + 1) % nu; } else { il = Math.Max(0, i - 1); ir = Math.Min(nu, i + 1); }
                    if (p.WrapV) { jd = (j - 1 + nv) % nv; ju = (j + 1) % nv; } else { jd = Math.Max(0, j - 1); ju = Math.Min(nv, j + 1); }
                    V du = p.P[p.Idx(ir, j)] - p.P[p.Idx(il, j)], dv = p.P[p.Idx(i, ju)] - p.P[p.Idx(i, jd)];
                    var o = p.Outward(i, j);
                    var n = du.Cross(dv);
                    if (n.Len < 1e-9 * (1 + du.Len * dv.Len) || du.Len < 1e-6 || dv.Len < 1e-6)
                    {
                        // A pole: the ring next to it gives the direction.
                        int jn = j == 0 ? Math.Min(nv, 1) : Math.Max(0, j - 1);
                        V s = new V(0, 0, 0);
                        for (int k = 0; k < nu; k++) s = s + p.P[p.Idx(k, jn)];
                        n = p.P[p.Idx(i, j)] - s * (1.0 / nu);
                        if (n.Len < 1e-9) n = o;
                    }
                    if (n.Dot(o) < 0) n = -n;
                    p.N[p.Idx(i, j)] = n.Unit;
                }
        }

        /// <summary>A surface f(u, v), u and v in 0..1, normals from the grid, turned toward outward(u, v).</summary>
        private static Patch Surf(int nu, int nv, Func<double, double, V> f, Painter paint, Func<double, double, V> outward, bool wrapU = false)
        {
            var p = new Patch { Nu = nu, Nv = nv, WrapU = wrapU, Paint = paint };
            p.P = new V[p.Count];
            for (int j = 0; j <= nv; j++)
                for (int i = 0; i <= nu; i++) p.P[p.Idx(i, j)] = f(wrapU ? (double)(i % nu) / nu : (double)i / nu, (double)j / nv);
            p.Outward = (i, j) => outward((double)i / nu, (double)j / nv);
            GridNormals(p);
            return p;
        }

        /// <summary>Rings around centres: pt(ring, angle). Closed around; wrapV closes the ring sequence too.</summary>
        private static Patch Rings(int rings, int seg, Func<int, double, V> pt, Func<int, V> centre, Painter paint, bool wrapV = false)
        {
            var p = new Patch { Nu = seg, Nv = rings - 1, WrapU = true, WrapV = wrapV, Paint = paint };
            p.P = new V[p.Count];
            for (int j = 0; j < rings; j++)
                for (int i = 0; i <= seg; i++) p.P[p.Idx(i, j)] = pt(wrapV && j == rings - 1 ? 0 : j, 2 * Math.PI * (i % seg) / seg);
            int last = rings - 1;
            p.Outward = (i, j) =>
            {
                var o = p.P[p.Idx(i, j)] - centre(j);
                if (o.Len > 1e-6) return o;
                return j == 0 ? centre(0) - centre(Math.Min(last, 1)) : centre(j) - centre(Math.Max(0, j - 1));
            };
            GridNormals(p);
            return p;
        }

        /// <summary>Displaces along the normals by fractal noise (fur, fluff, lumps), then recomputes the normals.</summary>
        private static Patch Fluff(Patch p, double amp, double scale, int seed)
        {
            var np = new V[p.P.Length];
            for (int k = 0; k < p.P.Length; k++)
            {
                var q = p.P[k];
                double n = CarLook.Fbm(q.X / scale + seed * 17.3, q.Y / scale - seed * 5.1, q.Z / scale + seed * 2.9) - 0.5;
                np[k] = q + p.N[k] * (amp * 2.2 * n);
            }
            p.P = np;
            GridNormals(p);
            return p;
        }

        // ------------------------------------------------------------ curves

        /// <summary>Centripetal Catmull-Rom through the points (ends extrapolated), about step cm apart.</summary>
        private static List<V> Spline(IList<V> c, double step = 1.0)
        {
            var o = new List<V>();
            int n = c.Count;
            for (int s = 0; s < n - 1; s++)
            {
                V p1 = c[s], p2 = c[s + 1];
                V p0 = s > 0 ? c[s - 1] : p1 * 2 - p2;
                V p3 = s + 2 < n ? c[s + 2] : p2 * 2 - p1;
                int m = Math.Max(2, (int)Math.Ceiling((p2 - p1).Len / step));
                for (int i = 0; i < m; i++) o.Add(CatRom(p0, p1, p2, p3, (double)i / m));
            }
            o.Add(c[n - 1]);
            return o;
        }

        private static V CatRom(V p0, V p1, V p2, V p3, double u)
        {
            double D(V a, V b) => Math.Max(1e-4, Math.Sqrt((b - a).Len));
            double t0 = 0, t1 = D(p0, p1), t2 = t1 + D(p1, p2), t3 = t2 + D(p2, p3);
            double t = t1 + (t2 - t1) * u;
            V L(V a, V b, double ta, double tb) => a * ((tb - t) / (tb - ta)) + b * ((t - ta) / (tb - ta));
            V a1 = L(p0, p1, t0, t1), a2 = L(p1, p2, t1, t2), a3 = L(p2, p3, t2, t3);
            return L(L(a1, a2, t0, t2), L(a2, a3, t1, t3), t1, t2);
        }

        /// <summary>Keeps the points where the curve has turned enough or run far enough (dense curve in, tube path out).</summary>
        private static List<V> Adapt(IList<V> d, double maxDeg, double maxLen)
        {
            var o = new List<V> { d[0] };
            double turn = 0, run = 0;
            for (int i = 1; i < d.Count - 1; i++)
            {
                var a = (d[i] - d[i - 1]).Unit; var b = (d[i + 1] - d[i]).Unit;
                turn += Math.Acos(Math.Max(-1, Math.Min(1, a.Dot(b)))) * 180 / Math.PI;
                run += (d[i] - d[i - 1]).Len;
                if (turn >= maxDeg || run >= maxLen) { o.Add(d[i]); turn = 0; run = 0; }
            }
            if ((d[d.Count - 1] - o[o.Count - 1]).Len < 1e-6) o.RemoveAt(o.Count - 1);
            o.Add(d[d.Count - 1]);
            return o;
        }

        /// <summary>
        /// A curve drawn by its curvature (clothoid pieces): from (x, y) heading ang (radians), each piece
        /// (length, curvature at its start, at its end); positive curvature turns counter-clockwise.
        /// </summary>
        private static List<(double x, double y)> Turtle(double x, double y, double ang, params (double len, double k0, double k1)[] segs)
        {
            var o = new List<(double, double)> { (x, y) };
            foreach (var (len, k0, k1) in segs)
            {
                int n = Math.Max(2, (int)(len / 0.5));
                double ds = len / n;
                for (int i = 0; i < n; i++)
                {
                    double k = k0 + (k1 - k0) * (i + 0.5) / n;
                    ang += k * ds * 0.5; x += Math.Cos(ang) * ds; y += Math.Sin(ang) * ds; ang += k * ds * 0.5;
                    o.Add((x, y));
                }
            }
            return o;
        }

        /// <summary>
        /// A tube along a path: radius r(t) (t: 0..1 along it); aspect scales the radius along the frame's
        /// second axis; side fixes the frame's first axis (else frames carried without twist); round ends.
        /// </summary>
        private static Patch Tube(IList<V> path, Func<double, double> r, int seg, Painter paint, bool caps = true, bool closed = false,
                                  V? side = null, Func<double, double> aspect = null, double capDepth = 0.9)
        {
            var pts = path.ToList();
            if (closed && (pts[0] - pts[pts.Count - 1]).Len < 1e-6) pts.RemoveAt(pts.Count - 1);
            int n = pts.Count;
            var acc = new double[n + 1];
            for (int i = 1; i < n; i++) acc[i] = acc[i - 1] + (pts[i] - pts[i - 1]).Len;
            acc[n] = acc[n - 1] + (closed ? (pts[0] - pts[n - 1]).Len : 0);
            double total = closed ? acc[n] : acc[n - 1];
            var tan = new V[n];
            for (int i = 0; i < n; i++)
            {
                V a = closed ? pts[(i - 1 + n) % n] : pts[Math.Max(0, i - 1)], b = closed ? pts[(i + 1) % n] : pts[Math.Min(n - 1, i + 1)];
                tan[i] = (b - a).Unit;
            }
            var fx = new V[n];
            if (side.HasValue)
                for (int i = 0; i < n; i++)
                {
                    var w = side.Value - tan[i] * side.Value.Dot(tan[i]);
                    fx[i] = w.Len > 1e-6 ? w.Unit : (i > 0 ? fx[i - 1] : Perp(tan[i]));
                }
            else
            {
                fx[0] = Perp(tan[0]);
                for (int i = 1; i < n; i++)
                {
                    // Double reflection (rotation-minimising frames).
                    var v1 = pts[i] - pts[i - 1];
                    double c1 = v1.Dot(v1);
                    if (c1 < 1e-12) { fx[i] = fx[i - 1]; continue; }
                    var rL = fx[i - 1] - v1 * (2 / c1 * v1.Dot(fx[i - 1]));
                    var tL = tan[i - 1] - v1 * (2 / c1 * v1.Dot(tan[i - 1]));
                    var v2 = tan[i] - tL;
                    double c2 = v2.Dot(v2);
                    fx[i] = (c2 < 1e-12 ? rL : rL - v2 * (2 / c2 * v2.Dot(rL))).Unit;
                }
                if (closed)
                {
                    // Spread the twist left over at the closing point along the loop.
                    var last = fx[n - 1];
                    var tl = tan[0];
                    var proj = (last - tl * last.Dot(tl)).Unit;
                    double ang = Math.Atan2(tl.Cross(fx[0]).Dot(proj), fx[0].Dot(proj));
                    for (int i = 0; i < n; i++)
                    {
                        double a = -ang * acc[i] / total;
                        var b = tan[i].Cross(fx[i]);
                        fx[i] = (fx[i] * Math.Cos(a) + b * Math.Sin(a)).Unit;
                    }
                }
            }
            var C = new List<V>(); var X = new List<V>(); var Y = new List<V>(); var R = new List<double>(); var A = new List<double>(); var T = new List<double>();
            void Add(V c, V x, V y, double rr, double asp, double t) { C.Add(c); X.Add(x); Y.Add(y); R.Add(rr); A.Add(asp); T.Add(t); }
            int CapRings(double rr) => Math.Max(2, Math.Min(5, (int)Math.Ceiling(rr / 1.3)));
            double Asp(double t) => aspect?.Invoke(t) ?? 1;
            if (caps && !closed)
            {
                double r0 = r(0);
                int capRings = CapRings(r0);
                for (int q = capRings; q >= 1; q--)
                {
                    double ph = Math.PI / 2 * q / capRings;
                    Add(pts[0] - tan[0] * (r0 * Math.Sin(ph) * Asp(0) * capDepth), fx[0], tan[0].Cross(fx[0]), r0 * Math.Cos(ph), Asp(0), 0);
                }
            }
            for (int i = 0; i < n; i++)
            {
                double t = acc[i] / Math.Max(1e-9, total);
                Add(pts[i], fx[i], tan[i].Cross(fx[i]), r(t), Asp(t), t);
            }
            if (closed) Add(pts[0], fx[0], tan[0].Cross(fx[0]), r(1), Asp(1), 1);
            if (caps && !closed)
            {
                double r1 = r(1);
                int capRings = CapRings(r1);
                for (int q = 1; q <= capRings; q++)
                {
                    double ph = Math.PI / 2 * q / capRings;
                    Add(pts[n - 1] + tan[n - 1] * (r1 * Math.Sin(ph) * Asp(1) * capDepth), fx[n - 1], tan[n - 1].Cross(fx[n - 1]), r1 * Math.Cos(ph), Asp(1), 1);
                }
            }
            var p = Rings(C.Count, seg, (j, a) => C[j] + X[j] * (R[j] * Math.Cos(a)) + Y[j] * (R[j] * A[j] * Math.Sin(a)), j => C[j], paint, closed);
            p.Q1 = new double[p.Count]; p.Q2 = new double[p.Count];
            for (int j = 0; j <= p.Nv; j++)
                for (int i = 0; i <= p.Nu; i++) { p.Q1[p.Idx(i, j)] = (double)i / p.Nu; p.Q2[p.Idx(i, j)] = T[Math.Min(j, T.Count - 1)] * total; }
            return p;
        }

        private static V Perp(V t)
        {
            var w = new V(0, 1, 0) - t * t.Y;
            if (w.Len < 0.2) w = new V(1, 0, 0) - t * t.X;
            return w.Unit;
        }

        /// <summary>An ellipsoid with three half-axes (any directions).</summary>
        private static Patch Ellipsoid(V c, V ax, V ay, V az, int seg, int rings, Painter paint)
        {
            var p = Rings(rings + 1, seg, (j, a) =>
            {
                double ph = Math.PI * j / rings;
                return c + ay * Math.Cos(ph) + ax * (Math.Sin(ph) * Math.Cos(a)) + az * (Math.Sin(ph) * Math.Sin(a));
            }, j => c + ay * Math.Cos(Math.PI * j / rings), paint);
            p.O = c; p.Ax = ax.Unit; p.Ay = ay.Unit; p.Az = az.Unit;
            return p;
        }

        private static Patch Ellipsoid(V c, double rx, double ry, double rz, int seg, int rings, Painter paint) =>
            Ellipsoid(c, Vx(rx, 0, 0), Vx(0, ry, 0), Vx(0, 0, rz), seg, rings, paint);

        /// <summary>
        /// A rounded box, puffed like a cushion: six faces, each its own patch, sampled more densely
        /// toward the rounded edges. Centre c, unit axes ax, ay, az, half sizes h.
        /// </summary>
        private static void Pillow(List<Patch> list, V c, V ax, V ay, V az, V h, double round, double puff, int n, Painter paint, double dens = 1)
        {
            double[] hs = { h.X, h.Y, h.Z };
            double Warp(double t) => Math.Sin(t * 0.425 * Math.PI) / Math.Sin(0.425 * Math.PI);
            for (int k = 0; k < 3; k++)
                foreach (var s in new[] { -1, 1 })
                {
                    int kk = k, ss = s;
                    V F(double u, double v)
                    {
                        double a = Warp(2 * u - 1), b = Warp(2 * v - 1);
                        var q = new double[3];
                        q[kk] = ss * hs[kk]; q[(kk + 1) % 3] = a * hs[(kk + 1) % 3]; q[(kk + 2) % 3] = b * hs[(kk + 2) % 3];
                        var cl = new double[3];
                        for (int m = 0; m < 3; m++) { double lim = Math.Max(0, hs[m] - round); cl[m] = Math.Max(-lim, Math.Min(lim, q[m])); }
                        double dx = q[0] - cl[0], dy = q[1] - cl[1], dz = q[2] - cl[2], dl = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        double[] r = { cl[0] + dx / dl * round, cl[1] + dy / dl * round, cl[2] + dz / dl * round };
                        r[kk] += ss * puff * Math.Max(0, 1 - a * a) * Math.Max(0, 1 - b * b);
                        return c + ax * r[0] + ay * r[1] + az * r[2];
                    }
                    var p = Surf(n, n, F, paint, (u, v) => F(u, v) - c);
                    p.O = c; p.Ax = ax; p.Ay = ay; p.Az = az; p.Dens = dens;
                    list.Add(p);
                }
        }

        // ============================================================ the body: one padded wall around a closed loop

        /// <summary>
        /// The wall's centre line seen from above, with the height of its top (H) and bottom (B), as a
        /// closed curve: control points for the left half, back centre to front centre (x, z, H, B).
        /// Tall back, a low middle where Santa sits, rising again to the front (the dash).
        /// </summary>
        private static readonly double[,] LoopCtrl =
        {
            { 0, -176, 154, 34 }, { 42, -175, 153.5, 34 }, { 66, -170, 152.5, 34 }, { 78, -159, 151, 34 }, { 81.5, -140, 146, 33 },
            { 82, -114, 131, 32 }, { 82, -84, 115, 32 }, { 82, -46, 104, 32 }, { 82, 0, 100, 32 }, { 82, 50, 100, 32 },
            { 81.5, 100, 102, 33 }, { 80.5, 140, 104, 35 }, { 78, 168, 105, 38 }, { 72, 189, 104, 42 }, { 57, 203, 103, 45 },
            { 31, 211, 104, 47 }, { 0, 214, 104, 48 },
        };

        private sealed class Loop
        {
            public const int Count = 4096;
            public readonly double[] X = new double[Count], Z = new double[Count], H = new double[Count], B = new double[Count];
            public readonly double Len;

            public Loop(double[,] half)
            {
                var c = new List<double[]>();
                int n = half.GetLength(0);
                for (int i = 0; i < n; i++) c.Add(new[] { half[i, 0], half[i, 1], half[i, 2], half[i, 3] });
                for (int i = n - 2; i >= 1; i--) c.Add(new[] { -half[i, 0], half[i, 1], half[i, 2], half[i, 3] });
                int m = c.Count;
                var dense = new List<double[]>();
                for (int s = 0; s < m; s++)
                    for (int i = 0; i < 96; i++) dense.Add(Cr(c[(s - 1 + m) % m], c[s], c[(s + 1) % m], c[(s + 2) % m], i / 96.0));
                var acc = new double[dense.Count + 1];
                for (int i = 0; i < dense.Count; i++)
                {
                    var a = dense[i]; var b = dense[(i + 1) % dense.Count];
                    acc[i + 1] = acc[i] + Math.Sqrt((b[0] - a[0]) * (b[0] - a[0]) + (b[1] - a[1]) * (b[1] - a[1]));
                }
                Len = acc[dense.Count];
                int j = 0;
                for (int k = 0; k < Count; k++)
                {
                    double s = Len * k / Count;
                    while (acc[j + 1] < s) j++;
                    double f = (s - acc[j]) / Math.Max(1e-9, acc[j + 1] - acc[j]);
                    var a = dense[j]; var b = dense[(j + 1) % dense.Count];
                    X[k] = a[0] + (b[0] - a[0]) * f; Z[k] = a[1] + (b[1] - a[1]) * f; H[k] = a[2] + (b[2] - a[2]) * f; B[k] = a[3] + (b[3] - a[3]) * f;
                }
            }

            private static double[] Cr(double[] p0, double[] p1, double[] p2, double[] p3, double u)
            {
                double D(double[] a, double[] b) => Math.Max(1e-4, Math.Pow((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]), 0.25));
                double t0 = 0, t1 = D(p0, p1), t2 = t1 + D(p1, p2), t3 = t2 + D(p2, p3), t = t1 + (t2 - t1) * u;
                double[] L(double[] a, double[] b, double ta, double tb)
                {
                    var r = new double[a.Length];
                    for (int k = 0; k < a.Length; k++) r[k] = a[k] * ((tb - t) / (tb - ta)) + b[k] * ((t - ta) / (tb - ta));
                    return r;
                }
                double[] a1 = L(p0, p1, t0, t1), a2 = L(p1, p2, t1, t2), a3 = L(p2, p3, t2, t3);
                return L(L(a1, a2, t0, t2), L(a2, a3, t1, t3), t1, t2);
            }

            /// <summary>The centre line at arc length s (wraps): position, heights, outward normal in plan.</summary>
            public void At(double s, out double x, out double z, out double h, out double b, out double nx, out double nz)
            {
                double f = CarLook.Frac(s / Len) * Count;
                int i = (int)f % Count, i1 = (i + 1) % Count;
                double k = f - Math.Floor(f);
                x = X[i] + (X[i1] - X[i]) * k; z = Z[i] + (Z[i1] - Z[i]) * k; h = H[i] + (H[i1] - H[i]) * k; b = B[i] + (B[i1] - B[i]) * k;
                int ia = (i - 3 + Count) % Count, ib = (i + 4) % Count;
                double tx = X[ib] - X[ia], tz = Z[ib] - Z[ia], l = Math.Sqrt(tx * tx + tz * tz);
                nx = tz / l; nz = -tx / l;
            }

            /// <summary>Arc length on the left side (x > 0) where the centre line is at z.</summary>
            public double SideS(double z)
            {
                int lo = 0, hi = Count / 2;
                while (hi - lo > 1) { int mid = (lo + hi) / 2; if (Z[mid] < z) lo = mid; else hi = mid; }
                double f = (z - Z[lo]) / Math.Max(1e-9, Z[hi] - Z[lo]);
                return (lo + Clamp01(f)) * Len / Count;
            }
        }

        private static readonly Loop L = new Loop(LoopCtrl);

        // The wall's cross-section, rows: 0-8 the inner face, 8-20 the padded roll on top, 20-36 the outer
        // face (puffed out like a cushion), 36-38 the bottom.
        private const int RowIn = 8, RowRoll = 20, RowOut = 36, Rows = 38;
        private const double WallR = 6, PuffOut = 2.5, PuffIn = 1.0;

        /// <summary>A point of the wall: s along the loop, row across the cross-section (see the rows above).</summary>
        private static V Wall(double s, double row)
        {
            L.At(s, out double x, out double z, out double h, out double b, out double nx, out double nz);
            double r = WallR, top = h - r, o, y;
            if (row <= RowIn) { double t = row / RowIn; y = b + (top - b) * t; o = -r - PuffIn * Math.Sin(Math.PI * Clamp01(t)); }
            else if (row <= RowRoll) { double a = -Math.PI / 2 + Math.PI * (row - RowIn) / (RowRoll - RowIn); o = r * Math.Sin(a); y = top + r * Math.Cos(a); }
            else if (row <= RowOut) { double t = 1 - (row - RowRoll) / (RowOut - RowRoll); y = b + (top - b) * t; o = r + PuffOut * Math.Sin(Math.PI * Clamp01(t)); }
            else { double t = (row - RowOut) / (Rows - RowOut); o = r - 2 * r * t; y = b; }
            return new V(x + nx * o, y, z + nz * o);
        }

        /// <summary>The outer face at s and height y: the point and its normal.</summary>
        private static void OuterFace(double s, double y, out V p, out V n)
        {
            L.At(s, out double x, out double z, out double h, out double b, out double nx, out double nz);
            double top = h - WallR, t = Clamp01((y - b) / (top - b));
            double o = WallR + PuffOut * Math.Sin(Math.PI * t);
            double slope = PuffOut * Math.PI * Math.Cos(Math.PI * t) / (top - b);
            p = new V(x + nx * o, y, z + nz * o);
            n = new V(nx, -slope, nz).Unit;
        }

        /// <summary>A curve drawn on the outer face (s, y), lifted off it by lift cm: the path of an ornament.</summary>
        private static List<V> OnWall(IEnumerable<(double s, double y)> c, double lift)
        {
            var o = new List<V>();
            foreach (var (s, y) in c) { OuterFace(s, y, out var p, out var n); o.Add(p + n * lift); }
            return o;
        }

        /// <summary>Half the width between the wall's faces at z (offset o from the centre line: -6 inner, +6 outer).</summary>
        private static double HalfWidth(double z, double o)
        {
            double best = 0;
            for (int k = 0; k < Loop.Count / 2; k++)
            {
                int k1 = k + 1;
                L.At(L.Len * k / Loop.Count, out double x0, out double z0, out _, out _, out double nx0, out double nz0);
                L.At(L.Len * k1 / Loop.Count, out double x1, out double z1, out _, out _, out double nx1, out double nz1);
                double za = z0 + nz0 * o, zb = z1 + nz1 * o;
                if ((za - z) * (zb - z) <= 0 && Math.Abs(zb - za) > 1e-9)
                {
                    double f = (z - za) / (zb - za);
                    best = Math.Max(best, x0 + nx0 * o + (x1 + nx1 * o - x0 - nx0 * o) * f);
                }
            }
            return best;
        }

        private static double BottomAt(double z) { L.At(L.SideS(z), out _, out _, out _, out double b, out _, out _); return b; }
        private static double TopAt(double z) { L.At(L.SideS(z), out _, out _, out double h, out _, out _, out _); return h; }

        // ============================================================ colours

        private static readonly double[] DefaultBody = { 222, 32, 84 };
        private static readonly double[] Gold = { 246, 184, 76 };
        private static readonly double[] SuitRed = { 214, 30, 38 };
        private static readonly double[] Fur = { 250, 248, 243 };
        private static readonly double[] Skin = { 240, 188, 158 };
        private static readonly double[] Rosy = { 230, 116, 112 };
        private static readonly double[] Boot = { 30, 26, 26 };
        private static readonly double[] Mitt = { 52, 44, 40 };
        private static readonly double[] Eye = { 22, 16, 16 };
        private static readonly double[] Leather = { 120, 66, 34 };
        private static readonly double[] StripeRed = { 214, 28, 50 }, StripeWhite = { 248, 244, 236 };
        private static readonly double[] BowGreen = { 138, 196, 40 };
        private static readonly double[] Burlap = { 190, 150, 100 };

        private static double Nz(V p, double scale, int seed = 0) => CarLook.Fbm(p.X / scale + seed * 13.1, p.Y / scale - seed * 7.7, p.Z / scale + seed * 3.3);

        private static void PaintGold(ref Tx t, Pal pal)
        {
            t.C(Gold, 0.95 + 0.1 * Nz(t.P, 6));
            t.Rough = 0.22 + 0.08 * Nz(t.P, 3, 1); t.Metal = 1;
        }

        private static void PaintVelvet(ref Tx t, Pal pal, double k, double rough)
        {
            t.C(pal.Body, k * (0.95 + 0.1 * Nz(t.P, 2.5)));
            t.Rough = rough;
        }

        private static void Quilt(ref Tx t, double u, double v, double cell)
        {
            double a = (u + v) / cell, b = (u - v) / cell;
            double fa = CarLook.Frac(a), fb = CarLook.Frac(b);
            double da = Math.Min(fa, 1 - fa), db = Math.Min(fb, 1 - fb);
            double v0 = Math.Min(da, db), seam = v0 * cell * 0.7071;
            // Each diamond puffs up: soft valleys along the stitching, a fine stitched line, a button where they cross.
            t.Occ *= (0.8 + 0.2 * Ss(0.0, 0.32, v0)) * (0.9 + 0.1 * Ss(0.0, 0.5, seam));
            t.Mul(0.97 + 0.06 * Ss(0.15, 0.5, v0));
            double bd = Math.Sqrt(da * da + db * db) * cell * 0.7071;
            if (bd < 1.4) { t.Occ *= 0.75 + 0.25 * Ss(0.6, 1.4, bd); if (bd < 0.9) { t.Mul(0.8); t.Rough = 0.35; } }
        }

        /// <summary>An embroidered snowflake at (u, v) cm on a face: lighter thread, a darker rim.</summary>
        private static bool Flake(ref Tx t, Pal pal, double u, double v, double cu, double cv, double r, double rot)
        {
            double du = u - cu, dv = v - cv;
            if (du * du + dv * dv > (r + 3) * (r + 3)) return false;
            double cs = Math.Cos(rot), sn = Math.Sin(rot);
            double d = CarLook.Snowflake(du * cs - dv * sn, du * sn + dv * cs, r);
            double w = 0.55 + r / 22;
            if (d > w + 0.8) return false;
            double k = 1 - Ss(w - 0.35, w + 0.25, d);
            t.Mix(pal.Flake, k);
            if (d > w - 0.3) t.Occ *= 0.8 + 0.2 * Ss(w + 0.8, w - 0.3, d);
            return k > 0.5;
        }

        // Snowflakes on the outer faces: sides (z, y, radius, turn), back and dash (x, y, radius, turn).
        private static readonly double[][] SideFlakes =
        {
            new[] { -120.0, 98, 24, 0 }, new[] { -60.0, 66, 11, 0.3 }, new[] { -150.0, 62, 8, 0.5 }, new[] { -86.0, 94, 8, 0.2 },
            new[] { -20.0, 78, 7, 0.7 }, new[] { 10.0, 60, 10, 0.1 }, new[] { 62.0, 72, 12, 0.4 }, new[] { 108.0, 58, 7, 0.6 },
        };
        private static readonly double[][] BackFlakes =
        {
            new[] { 0.0, 100, 28, 0 }, new[] { -56.0, 70, 10, 0.3 }, new[] { 56.0, 70, 10, 0.3 }, new[] { -56.0, 126, 7, 0.6 }, new[] { 56.0, 126, 7, 0.6 },
        };
        private static readonly double[][] FrontFlakes =
        {
            new[] { -47.0, 74, 10, 0.2 }, new[] { 47.0, 74, 10, 0.2 }, new[] { -31.0, 56, 5, 0.5 }, new[] { 31.0, 56, 5, 0.5 },
        };

        private static void PaintWall(ref Tx t, Pal pal)
        {
            double row = t.Q2 * Rows, s = t.Q1;
            L.At(s, out _, out _, out _, out _, out double nx, out double nz);
            // Patterns run on the distance from the back's middle, the same on both sides: no seam at the
            // back's middle or the front's, where the loop starts and is halfway.
            double su = s <= L.Len / 2 ? s : L.Len - s;
            if (row < RowIn)
            {
                PaintVelvet(ref t, pal, 0.84, 0.6);
                // Channel tufting: vertical seams every 15 cm.
                double f = CarLook.Frac(su / 15);
                t.Occ *= 0.7 + 0.3 * Ss(0, 0.08, Math.Min(f, 1 - f));
            }
            else if (row <= RowRoll) PaintVelvet(ref t, pal, 1.0, 0.56);
            else if (row <= RowOut)
            {
                PaintVelvet(ref t, pal, 1.0, 0.58);
                bool onFlake = false;
                if (Math.Abs(nx) > 0.8)
                    foreach (var f in SideFlakes) onFlake |= Flake(ref t, pal, t.P.Z, t.P.Y, f[0], f[1], f[2], f[3]);
                else if (nz < -0.8)
                    foreach (var f in BackFlakes) onFlake |= Flake(ref t, pal, t.P.X, t.P.Y, f[0], f[1], f[2], f[3]);
                else if (nz > 0.8)
                    foreach (var f in FrontFlakes) onFlake |= Flake(ref t, pal, t.P.X, t.P.Y, f[0], f[1], f[2], f[3]);
                if (!onFlake) Quilt(ref t, su, t.P.Y, 17);
            }
            else PaintVelvet(ref t, pal, 0.45, 0.8);
        }

        private static void PaintFloor(ref Tx t, Pal pal)
        {
            t.C(pal.Body, 0.42 * (0.9 + 0.2 * Nz(t.P, 1.2)));
            t.Rough = 0.9;
        }

        private static void PaintHull(ref Tx t, Pal pal) { t.C(pal.Body, 0.32); t.Rough = 0.75; }

        private static void PaintBench(ref Tx t, Pal pal)
        {
            PaintVelvet(ref t, pal, 0.9, 0.55);
            double f = CarLook.Frac(t.P.X / 18 + 0.5);
            if (Math.Abs(t.N.Y) < 0.7) t.Occ *= 0.72 + 0.28 * Ss(0, 0.06, Math.Min(f, 1 - f));
        }

        private static void PaintStripes(ref Tx t, Pal pal)
        {
            double f = CarLook.Frac(t.P.X / 16 + 0.25);
            double w = f < 0.5 ? 0 : 1, e = Math.Min(Math.Abs(f - 0.5), Math.Min(f, 1 - f)) * 16;
            w = CarLook.Lerp(0.5, w, Ss(0, 0.45, e));
            t.R = CarLook.Lerp(StripeRed[0], StripeWhite[0], w); t.G = CarLook.Lerp(StripeRed[1], StripeWhite[1], w); t.B = CarLook.Lerp(StripeRed[2], StripeWhite[2], w);
            t.Mul(0.96 + 0.06 * Nz(t.P, 1.5));
            t.Rough = 0.6;
        }

        /// <summary>Stripes, and buttons tufted into the front of a backrest.</summary>
        private static void PaintBackrest(ref Tx t, Pal pal)
        {
            PaintStripes(ref t, pal);
            if (t.L.Z > 2)
                for (int k = 0; k < 6; k++)
                    foreach (var by in new[] { -9.0, 9.0 })
                    {
                        double dx = t.L.X - (-60 + 24 * k), dy = t.L.Y - by, d = Math.Sqrt(dx * dx + dy * dy);
                        if (d < 5) t.Occ *= 0.55 + 0.45 * Ss(0.4, 5, d);
                    }
        }

        private static void PaintSuit(ref Tx t, Pal pal) { t.C(SuitRed, 0.92 + 0.14 * Nz(t.P, 2.2)); t.Rough = 0.75; }

        private static void PaintFur(ref Tx t, Pal pal)
        {
            double n = Nz(t.P, 0.9, 2);
            t.C(Fur, 0.95 + 0.05 * n);
            t.Occ *= 0.88 + 0.12 * Ss(0.3, 0.65, n);
            t.Rough = 0.95;
        }

        private static void PaintBeard(ref Tx t, Pal pal)
        {
            double n = CarLook.Fbm(t.P.X * 1.3, t.P.Y * 0.22, t.P.Z * 1.3);
            t.C(Fur, 0.96 + 0.04 * n);
            t.Occ *= 0.84 + 0.16 * Ss(0.32, 0.62, n);
            t.Rough = 0.9;
        }

        private static void PaintSkin(ref Tx t, Pal pal) { t.C(Skin); t.Rough = 0.5; }
        private static void PaintRosy(ref Tx t, Pal pal) { t.C(Skin); t.Mix(Rosy, 0.62); t.Rough = 0.42; }
        private static void PaintCheek(ref Tx t, Pal pal) { t.C(Skin); t.Mix(Rosy, 0.4); t.Rough = 0.5; }
        private static void PaintEye(ref Tx t, Pal pal) { t.C(Eye); t.Rough = 0.08; }
        private static void PaintBoot(ref Tx t, Pal pal) { t.C(Boot); t.Rough = 0.28; }
        private static void PaintMitt(ref Tx t, Pal pal) { t.C(Mitt, 0.95 + 0.1 * Nz(t.P, 1.5)); t.Rough = 0.36; }
        private static void PaintLeather(ref Tx t, Pal pal) { t.C(Leather, 0.92 + 0.12 * Nz(t.P, 4)); t.Rough = 0.42; }

        private static void PaintBurlap(ref Tx t, Pal pal)
        {
            double w = 0.5 + 0.25 * Math.Sin(t.Q1 * 2 * Math.PI * 90) + 0.25 * Math.Sin(t.Q2 * 2 * Math.PI / 1.3);
            t.C(Burlap, 0.86 + 0.14 * w + 0.1 * (Nz(t.P, 3) - 0.5));
            t.Rough = 0.92;
        }

        private static Painter Satin(double[] c, double metal = 0) => (ref Tx t, Pal pal) =>
        {
            // A sheen down the middle of the ribbon's faces. No colour: the big bow's (green, red on a green body).
            double a = 2 * Math.PI * t.Q1, across = Math.Abs(Math.Cos(a));
            t.C(c ?? pal.Bow, 0.86 + 0.2 * (1 - across * across));
            t.Rough = 0.3; t.Metal = metal;
        };

        /// <summary>Wrapping paper with a pattern, two ribbons crossing over the top (in the box's own frame).</summary>
        private static Painter Paper(double[] paper, double[] ribbon, int pattern, double ribbonMetal) => (ref Tx t, Pal pal) =>
        {
            t.C(paper); t.Rough = 0.38;
            double x = t.L.X, y = t.L.Y, z = t.L.Z;
            // The pattern, on each face's own coordinates.
            double u = Math.Abs(t.N.Dot(new V(0, 1, 0))) > 0.7 ? x : x + z, v = Math.Abs(t.N.Dot(new V(0, 1, 0))) > 0.7 ? z : y;
            if (pattern == 1)
            {
                double du = CarLook.Frac(u / 7) - 0.5, dv = CarLook.Frac(v / 7) - 0.5;
                if (du * du + dv * dv < 0.06) t.Mix(new double[] { 250, 246, 236 }, 0.85);
            }
            else if (pattern == 2)
            {
                double f = CarLook.Frac((u + v) / 9);
                if (f < 0.32) t.Mix(new double[] { 250, 246, 236 }, 0.8);
            }
            else if (pattern == 3)
            {
                double gu = Math.Floor(u / 9), gv = Math.Floor(v / 9);
                double d = CarLook.Snowflake(u - (gu + 0.5) * 9, v - (gv + 0.5) * 9, 3);
                if (d < 0.5) t.Mix(new double[] { 252, 250, 245 }, 0.85);
            }
            const double rw = 2.6;
            double rib = Math.Min(Math.Abs(x), Math.Abs(z));
            if (rib < rw)
            {
                t.C(ribbon, 0.92 + 0.12 * (1 - rib / rw));
                t.Rough = 0.3; t.Metal = ribbonMetal;
                if (rib > rw - 0.5) t.Occ *= 0.8;
            }
        };

        // ============================================================ the parts

        // Santa: on the driver's side (left-hand drive: +x), sitting at y 64.
        public const double SantaX = 33;
        private const double SeatY = 59, SantaZ = 44, SantaK = 1.18, Lean = 0.123;

        /// <summary>A point in Santa's own frame (x to his left, h up from the seat, f forward), scaled.</summary>
        private static V S(double x, double h, double f) => new V(SantaX + x * SantaK, SeatY + h * SantaK, SantaZ + f * SantaK);
        private static double Spine(double h) => -5 - h * Lean;

        // The torso (the coat): height, half width, depth to the front and to the back, forward shift.
        private static readonly double[,] TorsoTab =
        {
            { -1, 9, 8, 8, 0 }, { 0.5, 20, 17, 16, 0 }, { 6, 24, 22, 17, 1.5 }, { 13, 26, 26.5, 17.5, 2.5 }, { 20, 27, 29, 17, 2.5 }, { 27, 26.2, 27.5, 16.5, 1.5 },
            { 34, 24.5, 23, 16, 0.5 }, { 41, 23, 18.5, 15.5, 0 }, { 47, 21.5, 15, 14.5, 0 }, { 52, 18, 12, 12, 0 }, { 56, 10.5, 8.5, 8.5, 0 },
            { 59, 7, 6.5, 6.5, 0 }, { 64, 6, 6, 6, 0 }, { 66, 1, 1, 1, 0 },
        };

        private static double[] TorsoSec(double h)
        {
            int n = TorsoTab.GetLength(0);
            if (h <= TorsoTab[0, 0]) return new[] { TorsoTab[0, 1], TorsoTab[0, 2], TorsoTab[0, 3], TorsoTab[0, 4] };
            for (int i = 0; i < n - 1; i++)
                if (h <= TorsoTab[i + 1, 0])
                {
                    double t = (h - TorsoTab[i, 0]) / (TorsoTab[i + 1, 0] - TorsoTab[i, 0]);
                    t = t * t * (3 - 2 * t);
                    var r = new double[4];
                    for (int k = 0; k < 4; k++) r[k] = TorsoTab[i, k + 1] + (TorsoTab[i + 1, k + 1] - TorsoTab[i, k + 1]) * t;
                    return r;
                }
            return new[] { TorsoTab[n - 1, 1], TorsoTab[n - 1, 2], TorsoTab[n - 1, 3], TorsoTab[n - 1, 4] };
        }

        /// <summary>The torso's surface at angle a (pi/2: the front) and height h, lifted by off (cm, Santa's frame).</summary>
        private static V Torso(double a, double h, double off = 0)
        {
            V At(double aa)
            {
                var s = TorsoSec(h);
                double c = Math.Cos(aa), sn = Math.Sin(aa);
                const double e = 2.0 / 2.5;
                double x = s[0] * Math.Sign(c) * Math.Pow(Math.Abs(c), e), f = (sn > 0 ? s[1] : s[2]) * Math.Sign(sn) * Math.Pow(Math.Abs(sn), e);
                return new V(x, h, Spine(h) + s[3] + f);
            }
            var p = At(a);
            if (off != 0)
            {
                var tg = At(a + 1e-3) - At(a - 1e-3);
                var n = new V(tg.Z, 0, -tg.X).Unit;
                var centre = new V(0, h, Spine(h) + TorsoSec(h)[3]);
                if (n.Dot(p - centre) < 0) n = -n;
                p = p + n * off;
            }
            return S(p.X, p.Y, p.Z);
        }

        private static void Santa(List<Patch> ps)
        {
            Painter suit = PaintSuit, fur = PaintFur;
            // ---- the coat: torso rings
            int rings = 26;
            double h0 = -1, h1 = 66;
            ps.Add(Rings(rings + 1, 32, (j, a) => Torso(a, h0 + (h1 - h0) * j / rings), j => S(0, h0 + (h1 - h0) * j / rings, Spine(h0 + (h1 - h0) * j / rings)), suit));
            // The belt, a little proud of the coat, the buckle on the front.
            ps.Add(Surf(36, 6, (u, v) => Torso(2 * Math.PI * u, 18.5 + 7 * v, 0.6 + 0.9 * Math.Pow(Math.Sin(Math.PI * v), 0.35)), PaintBoot,
                        (u, v) => Torso(2 * Math.PI * u, 22, 1) - Torso(2 * Math.PI * u, 22, 0), true));
            {
                var c = Torso(Math.PI / 2, 22, 1.8);
                var side = (Torso(Math.PI / 2 + 0.05, 22, 1.8) - Torso(Math.PI / 2 - 0.05, 22, 1.8)).Unit;
                var up = new V(0, 1, 0);
                var ring = new List<V>();
                for (int i = 0; i < 48; i++)
                {
                    // A rounded rectangle 14 x 10.5 cm.
                    double a = 2 * Math.PI * i / 48, ca = Math.Cos(a), sa = Math.Sin(a);
                    double x = 7.0 * Math.Sign(ca) * Math.Pow(Math.Abs(ca), 0.45), y = 5.2 * Math.Sign(sa) * Math.Pow(Math.Abs(sa), 0.45);
                    ring.Add(c + side * x + up * y);
                }
                ps.Add(Tube(ring, t => 1.25, 8, PaintGold, false, true));
                ps.Add(Tube(new[] { c + side * -2.0 + new V(0, 0, 0.3), c + side * 3.5 + new V(0, 0, 0.3) }, t => 0.9, 8, PaintGold));
            }
            // White fur: the hem, and down the front (in two pieces, the belt over it).
            var hem = new List<V>();
            for (int i = 0; i < 48; i++) hem.Add(Torso(2 * Math.PI * i / 48, 7.5, 1.6));
            ps.Add(Fluff(Tube(hem, t => 3.9, 10, fur, false, true), 0.7, 2.2, 1));
            foreach (var (ha, hb) in new[] { (8.5, 18.5), (25.5, 47.0) })
                ps.Add(Fluff(Surf(8, 14, (u, v) =>
                {
                    double a = Math.PI / 2 + (u - 0.5) * 0.42, w = 2 * u - 1;
                    return Torso(a, ha + (hb - ha) * v, 0.3 + 2.4 * Math.Sqrt(Math.Max(0, 1 - w * w)));
                }, fur, (u, v) => Torso(Math.PI / 2, ha + (hb - ha) * v, 1) - Torso(Math.PI / 2, ha + (hb - ha) * v, 0)), 0.45, 1.6, 2));

            // ---- legs: thighs forward along the seat, shins down to the floor, boots with fur tops
            foreach (var sd in new[] { -1, 1 })
            {
                var leg = Spline(new[] { S(sd * 10.5, 9.5, -2), S(sd * 11.8, 12.5, 20), S(sd * 12.5, 15.5, 41), S(sd * 13, 2, 56), S(sd * 13, -5, 63.5) }, 1.5);
                ps.Add(Tube(Adapt(leg, 8, 6), t => t < 0.55 ? CarLook.Lerp(11.2, 8.6, t / 0.55) : CarLook.Lerp(8.6, 7.4, (t - 0.55) / 0.45), 18, suit, true, false, new V(1, 0, 0)));
                var boot = Spline(new[] { S(sd * 13, -2, 61), S(sd * 13, -7.5, 65.5), S(sd * 13.2, -11, 69.5), S(sd * 13.4, -11.8, 77), S(sd * 13.6, -11.2, 84) }, 1.0);
                ps.Add(Tube(Adapt(boot, 8, 5), t => t < 0.45 ? CarLook.Lerp(7.6, 6.6, t / 0.45) : CarLook.Lerp(6.6, 5.4, (t - 0.45) / 0.55), 16, PaintBoot, true, false,
                            new V(1, 0, 0), t => t < 0.5 ? 1 : CarLook.Lerp(1, 0.78, (t - 0.5) / 0.5)));
                var top = new List<V>();
                var bc = S(sd * 13, -2.5, 61.4);
                var bdir = (S(sd * 13, -7.5, 65.5) - S(sd * 13, -2, 61)).Unit;
                var bx = new V(1, 0, 0); var by = bdir.Cross(bx).Unit;
                for (int i = 0; i < 30; i++) { double a = 2 * Math.PI * i / 30; top.Add(bc + bx * (8.6 * SantaK * Math.Cos(a)) + by * (8.6 * SantaK * Math.Sin(a))); }
                ps.Add(Fluff(Tube(top, t => 3.0, 8, fur, false, true), 0.6, 2, 3 + sd));
            }

            // ---- arms: shoulders, sleeves to the hands in front of the belly, fur cuffs, mittens on the reins
            foreach (var sd in new[] { -1, 1 })
            {
                ps.Add(Ellipsoid(S(sd * 17.5, 46, Spine(46) + 0.5), 8.4 * SantaK, 7.6 * SantaK, 8.8 * SantaK, 20, 12, suit));
                var arm = Spline(new[] { S(sd * 18.5, 46.5, Spine(46.5)), S(sd * 25, 38.5, Spine(38.5) - 0.5), S(sd * 28.5, 28, -3), S(sd * 25.5, 27.5, 15), S(sd * 16.5, 30, 34) }, 1.5);
                ps.Add(Tube(Adapt(arm, 8, 6), t => CarLook.Lerp(7.8, 6.3, t), 18, suit, true));
                var wrist = S(sd * 16.5, 30, 34);
                var fdir = (S(sd * 16.5, 30, 34) - S(sd * 25.5, 27.5, 15)).Unit;
                var cx = fdir.Cross(new V(0, 1, 0)).Unit; var cy = cx.Cross(fdir).Unit;
                var cuff = new List<V>();
                for (int i = 0; i < 30; i++) { double a = 2 * Math.PI * i / 30; cuff.Add(wrist + cx * (6.6 * SantaK * Math.Cos(a)) + cy * (6.6 * SantaK * Math.Sin(a))); }
                ps.Add(Fluff(Tube(cuff, t => 2.5, 8, fur, false, true), 0.5, 2, 5 + sd));
                var hand = wrist + fdir * 6.5;
                ps.Add(Ellipsoid(hand, cx * 5.6, cy * 6.0, fdir * 7.0, 20, 12, PaintMitt));
                ps.Add(Ellipsoid(hand + cy * 4.2 + fdir * 2.0 - cx * (sd * 1.8), cx * 2.3, cy * 2.3, (fdir + cy * 0.5).Unit * 3.8, 12, 8, PaintMitt));
            }

            // ---- head: face, rosy nose and cheeks, eyes, white eyebrows, hair, beard, moustache
            var hc = S(0, 70, -10.1);
            ps.Add(Ellipsoid(hc, 9.4 * SantaK, 11.6 * SantaK, 10.6 * SantaK, 28, 18, PaintSkin));
            ps.Add(Ellipsoid(S(0, 69.6, 1.6), 2.3 * SantaK, 2.6 * SantaK, 2.5 * SantaK, 16, 10, PaintRosy));
            foreach (var sd in new[] { -1, 1 })
            {
                ps.Add(Ellipsoid(S(sd * 4.9, 69.5, -1.9), 2.9 * SantaK, 2.4 * SantaK, 2.3 * SantaK, 16, 10, PaintCheek));
                ps.Add(Ellipsoid(S(sd * 3.4, 72.4, -0.2), 1.2 * SantaK, 0.9 * SantaK, 0.7 * SantaK, 12, 8, PaintEye));
                var brow = Spline(new[] { S(sd * 1.6, 76.0, 0.1), S(sd * 4, 76.5, 0.2), S(sd * 6.9, 75.3, -1.5) }, 0.5);
                ps.Add(Fluff(Tube(brow, t => CarLook.Lerp(1.4, 0.8, t), 10, PaintBeard), 0.2, 0.8, 7 + sd));
                // Sideburns, down the side of the face into the beard.
                ps.Add(Fluff(Ellipsoid(S(sd * 9.0, 69.5, -9.8), 3.0 * SantaK, 7.5 * SantaK, 5.0 * SantaK, 16, 12, PaintBeard), 0.5, 1.5, 9 + sd));
                var mou = Spline(new[] { S(0, 67, 3.8), S(sd * 3.5, 66.9, 4.4), S(sd * 7.5, 65.9, 3.6), S(sd * 10.5, 66.5, 1.0), S(sd * 12.2, 68.2, -1.6) }, 0.5);
                ps.Add(Fluff(Tube(mou, t => t < 0.25 ? 2.3 : CarLook.Lerp(2.3, 0.8, (t - 0.25) / 0.75), 12, PaintBeard), 0.3, 1.0, 11 + sd));
            }
            ps.Add(Fluff(Ellipsoid(S(0, 72.5, -14), 10.4 * SantaK, 8.5 * SantaK, 9.8 * SantaK, 24, 14, PaintBeard), 0.7, 1.8, 13));
            // The beard: rings from just under the nose down over the chest.
            {
                double[,] tab =
                {
                    { 69, 1, 0, -2 }, { 68, 8.5, 2.8, -12 }, { 66, 11, 5.5, -13 }, { 63, 12.3, 7.5, -13 }, { 59, 12.8, 8.8, -12 }, { 55, 12.3, 9.4, -10 },
                    { 51, 10.8, 9.4, -8 }, { 48, 8.2, 8.6, -6 }, { 45.5, 4.8, 7.2, -3.5 }, { 44, 0.8, 5.2, 3.5 },
                };
                int n = tab.GetLength(0), per = 3, total = (n - 1) * per;
                double[] Row(int j)
                {
                    int i = Math.Min(n - 2, j / per);
                    double t = (double)(j - i * per) / per;
                    if (j >= total) { i = n - 2; t = 1; }
                    var r = new double[4];
                    for (int k = 0; k < 4; k++) r[k] = tab[i, k] + (tab[i + 1, k] - tab[i, k]) * t;
                    return r;
                }
                var beard = Rings(total + 1, 26, (j, a) =>
                {
                    var r = Row(j);
                    double front = r[2], back = r[3], cf = (front + back) / 2, rf = (front - back) / 2;
                    double wave = 0.5 * Math.Sin(a * 9 + r[0] * 0.3) * Math.Max(0, Math.Sin(a));
                    return S((r[1] + wave) * Math.Cos(a), r[0], cf + (rf + wave) * Math.Sin(a));
                }, j => { var r = Row(j); return S(0, r[0], (r[2] + r[3]) / 2); }, PaintBeard);
                ps.Add(Fluff(beard, 0.8, 2.0, 15));
            }

            // ---- the hat: fur brim, a red cone flopping back, the pompom
            var brim = new List<V>();
            for (int i = 0; i < 40; i++) { double a = 2 * Math.PI * i / 40; brim.Add(S(9.1 * Math.Cos(a), 78.5 + 1.2 * Math.Sin(a), -10.3 + 10.0 * Math.Sin(a))); }
            ps.Add(Fluff(Tube(brim, t => 3.4, 10, fur, false, true), 0.8, 2.2, 17));
            var hat = Spline(new[] { S(0, 78.5, -10.5), S(0, 83, -12), S(1.5, 85.2, -16.2), S(4, 85.4, -21), S(7, 83, -25), S(8.8, 79, -27.3) }, 1.0);
            ps.Add(Tube(Adapt(hat, 7, 4), t => CarLook.Lerp(9.0, 1.6, Math.Pow(t, 0.85)) * SantaK, 20, suit, true, false, null, t => 1.08 - 0.08 * t));
            ps.Add(Fluff(Ellipsoid(S(9.3, 77.6, -28.3), 4.4 * SantaK, 4.4 * SantaK, 4.4 * SantaK, 18, 12, fur), 0.9, 1.6, 19));

            // ---- the reins: from the mittens, over the dash, down to a ring on the front's gold rim
            foreach (var sd in new[] { -1, 1 })
            {
                var fist = S(sd * 16.5, 30, 34) + (S(sd * 16.5, 30, 34) - S(sd * 25.5, 27.5, 15)).Unit * 6.5;
                double xr = SantaX + sd * 3;
                var rein = Spline(new[] { fist - new V(0, 0, 3), fist + new V(0, -1.5, 16), new V(xr + sd, 101, 150), new V(xr, 108, 203), new V(xr, 108, 213),
                                          new V(xr, 102, 224.5), new V(xr, 80, 228.5), new V(xr - sd * 0.5, 60, 227), new V(SantaX + sd * 1.2, 49.5, 222.4) }, 1.0);
                ps.Add(Tube(Adapt(rein, 6, 8), t => 1.05, 8, PaintLeather));
            }
        }

        /// <summary>A gift-wrapped box (rounded edges) with a bow on top; yaw in degrees.</summary>
        private static void Present(List<Patch> ps, V c, V half, double yaw, double[] paper, double[] ribbon, int pattern, double ribbonMetal = 0)
        {
            double a = yaw * Math.PI / 180;
            var ax = new V(Math.Cos(a), 0, -Math.Sin(a)); var ay = new V(0, 1, 0); var az = new V(Math.Sin(a), 0, Math.Cos(a));
            Pillow(ps, c, ax, ay, az, half, 1.8, 0.5, 5, Paper(paper, ribbon, pattern, ribbonMetal));
            // The bow: a knot and two loops, lying on the top and puffed up.
            Bow(ps, c + ay * (half.Y + 0.3), ay, ax, Math.Min(half.X, half.Z) / 22, Satin(ribbon, ribbonMetal), false, 6);
        }

        /// <summary>A closed ribbon: a flat band along a loop, its width along widthDir.</summary>
        private static Patch RibbonLoop(List<V> loop, V widthDir, double width, double thick, Painter paint, int seg = 12, Func<int, double> widthAt = null)
        {
            int n = loop.Count;
            var centres = new List<V>(); var xs = new List<V>(); var ys = new List<V>();
            for (int i = 0; i <= n; i++)
            {
                var c = loop[i % n];
                var t = (loop[(i + 1) % n] - loop[(i - 1 + n) % n]).Unit;
                var w = (widthDir - t * widthDir.Dot(t)).Unit;
                centres.Add(c); xs.Add(w); ys.Add(t.Cross(w));
            }
            var p = Rings(n + 1, seg, (j, a) =>
            {
                double ca = Math.Cos(a), sa = Math.Sin(a);
                double w = widthAt?.Invoke(j % n) ?? width;
                return centres[j] + xs[j] * (w / 2 * Math.Sign(ca) * Math.Pow(Math.Abs(ca), 0.35)) + ys[j] * (thick / 2 * Math.Sign(sa) * Math.Pow(Math.Abs(sa), 0.35));
            }, j => centres[j], paint, true);
            p.Q1 = new double[p.Count]; p.Q2 = new double[p.Count];
            for (int j = 0; j <= p.Nv; j++) for (int i = 0; i <= p.Nu; i++) { p.Q1[p.Idx(i, j)] = (double)i / p.Nu; p.Q2[p.Idx(i, j)] = j; }
            return p;
        }

        /// <summary>A ribbon tail: a flat band along a path, width along widthDir, the end cut.</summary>
        private static Patch RibbonTail(List<V> path, V widthDir, double width, double thick, Painter paint)
        {
            int n = path.Count;
            var centres = new List<V>(); var xs = new List<V>(); var ys = new List<V>(); var ks = new List<double>();
            for (int i = 0; i < n; i++)
            {
                var t = (path[Math.Min(n - 1, i + 1)] - path[Math.Max(0, i - 1)]).Unit;
                var w = (widthDir - t * widthDir.Dot(t)).Unit;
                centres.Add(path[i]); xs.Add(w); ys.Add(t.Cross(w)); ks.Add(1);
            }
            // Close both ends flat.
            centres.Insert(0, path[0]); xs.Insert(0, xs[0]); ys.Insert(0, ys[0]); ks.Insert(0, 0);
            centres.Add(path[n - 1]); xs.Add(xs[xs.Count - 1]); ys.Add(ys[ys.Count - 1]); ks.Add(0);
            var p = Rings(centres.Count, 12, (j, a) =>
            {
                double ca = Math.Cos(a), sa = Math.Sin(a), k = ks[j];
                return centres[j] + xs[j] * (k * width / 2 * Math.Sign(ca) * Math.Pow(Math.Abs(ca), 0.35)) + ys[j] * (k * thick / 2 * Math.Sign(sa) * Math.Pow(Math.Abs(sa), 0.35));
            }, j => centres[j], paint);
            p.Q1 = new double[p.Count]; p.Q2 = new double[p.Count];
            for (int j = 0; j <= p.Nv; j++) for (int i = 0; i <= p.Nu; i++) { p.Q1[p.Idx(i, j)] = (double)i / p.Nu; p.Q2[p.Idx(i, j)] = j; }
            return p;
        }

        /// <summary>
        /// A satin bow on a surface: c on the surface, n its outward normal, along the direction its two
        /// loops go (k: its size, 1 about 50 cm across). Seen from the front each loop is the ribbon's
        /// broad face, pinched at the knot and wide at its far end; tails hang down the surface.
        /// </summary>
        private static void Bow(List<Patch> ps, V c, V n, V along, double k, Painter paint, bool tails, int seg)
        {
            var up = n.Cross(along).Unit;
            if (up.Y < -1e-6) up = -up;
            foreach (var sd in new[] { -1, 1 })
            {
                var dir = (along * sd + up * 0.3).Unit;
                var wdir = n.Cross(dir).Unit;
                const int m = 24;
                var lp = new List<V>();
                for (int i = 0; i < m; i++)
                {
                    double th = 2 * Math.PI * i / m;
                    double lx = k * (2.5 + 20 * 0.5 * (1 - Math.Cos(th))), ly = k * (0.8 + 6.0 * (0.5 + 0.5 * Math.Sin(th)));
                    lp.Add(c + dir * lx + n * ly);
                }
                ps.Add(RibbonLoop(lp, wdir, 0, 1.1 * k, paint, seg, i => k * (5.0 + 8.5 * 0.5 * (1 - Math.Cos(2 * Math.PI * i / m)))));
                if (tails)
                {
                    var tail = Spline(new[] { c + n * (2.0 * k) - up * (2 * k) + along * (sd * 2 * k), c + n * (1.2 * k) - up * (13 * k) + along * (sd * 7 * k),
                                              c + n * (1.5 * k) - up * (23 * k) + along * (sd * 9 * k), c + n * (1.1 * k) - up * (31 * k) + along * (sd * 13 * k) }, 1.0);
                    ps.Add(RibbonTail(Adapt(tail, 6, 4), along, 8.5 * k, 1.1 * k, paint));
                }
            }
            ps.Add(Ellipsoid(c + n * (3.2 * k), along * (4.4 * k), up * (5.2 * k), n * (3.4 * k), 14, 10, paint));
        }

        /// <summary>The sack of presents on the rear bench: burlap, lumpy, gathered at the neck, a gold cord.</summary>
        private static void Sack(List<Patch> ps, V b)
        {
            double[,] prof = { { -1, 0 }, { 0, 16 }, { 4, 25 }, { 14, 30 }, { 26, 29.5 }, { 37, 24.5 }, { 47, 14 }, { 53, 9 }, { 57, 8.6 }, { 61, 11 }, { 65, 13.6 }, { 67.5, 12.8 }, { 68, 8 }, { 66.5, 1 } };
            int n = prof.GetLength(0), per = 3, total = (n - 1) * per;
            (double h, double r) Row(int j)
            {
                int i = Math.Min(n - 2, j / per);
                double t = j >= total ? 1 : (double)(j - i * per) / per;
                if (j >= total) i = n - 2;
                double tt = t * t * (3 - 2 * t);
                return (prof[i, 0] + (prof[i + 1, 0] - prof[i, 0]) * t, prof[i, 1] + (prof[i + 1, 1] - prof[i, 1]) * tt);
            }
            var p = Rings(total + 1, 28, (j, a) =>
            {
                var (h, r) = Row(j);
                double lump = 1 + 0.09 * (CarLook.Fbm(Math.Cos(a) * 1.6 + 3, h / 14, Math.Sin(a) * 1.6) - 0.5) * 2 * Ss(52, 30, h);
                double folds = 1 + 0.12 * Math.Sin(a * 11) * Ss(46, 56, h) * Ss(68, 62, h);
                double rr = r * lump * folds;
                return b + new V(rr * Math.Cos(a), h, rr * Math.Sin(a) * 0.86);
            }, j => b + new V(0, Row(j).h, 0), PaintBurlap);
            ps.Add(p);
            var cord = new List<V>();
            for (int i = 0; i < 32; i++) { double a = 2 * Math.PI * i / 32; cord.Add(b + new V(9.4 * Math.Cos(a), 56.5 + 0.6 * Math.Sin(a * 2), 9.4 * 0.86 * Math.Sin(a))); }
            ps.Add(Tube(cord, t => 1.5, 8, PaintGold, false, true));
            ps.Add(Tube(Spline(new[] { b + new V(9, 56, 3), b + new V(14, 50, 8), b + new V(16, 42, 10) }, 1), t => 1.2, 8, PaintGold));
        }

        /// <summary>The runner on one side (x): a back curl, the long ground line, the big front curl.</summary>
        private static List<V> RunnerPath(double x, out double t1, out double t2)
        {
            var pts = new List<V>();
            const double bz = -166, by = 17.2, br = 12.8;
            for (int i = 0; i <= 70; i++)
            {
                double f = 1 - i / 70.0, ph = f * 5.5, r = br * (1 - 0.5 * f), a = -Math.PI / 2 - ph;
                pts.Add(new V(x, by + r * Math.Sin(a), bz + r * Math.Cos(a)));
            }
            int a0 = pts.Count;
            for (double z = bz + 8; z < 228; z += 8) pts.Add(new V(x, 4.4, z));
            int a1 = pts.Count;
            const double fz = 225.5, fy = 72;
            for (int i = 0; i <= 160; i++)
            {
                double th = -Math.PI / 2 + 6.0 * i / 160, r = 67.6 * Math.Exp(-0.366 * (th + Math.PI / 2));
                double splay = 9 * Ss(0, 1.3, th + Math.PI / 2) * Math.Sign(x);
                pts.Add(new V(x + splay, fy + r * Math.Sin(th), fz + r * Math.Cos(th)));
            }
            var path = Adapt(pts, 9, 14);
            double total = 0;
            var acc = new List<double> { 0 };
            for (int i = 1; i < path.Count; i++) { total += (path[i] - path[i - 1]).Len; acc.Add(total); }
            int i0 = path.FindIndex(q => q.Z > bz + 4 && q.Y < 5), i1 = path.FindIndex(q => q.Z >= 226);
            t1 = acc[Math.Max(0, i0)] / total; t2 = acc[Math.Max(0, i1)] / total;
            return path;
        }

        private static void Runners(List<Patch> ps)
        {
            foreach (var sd in new[] { -1, 1 })
            {
                double x = sd * 70;
                var path = RunnerPath(x, out double t1, out double t2);
                ps.Add(Tube(path, t => t < t1 ? CarLook.Lerp(2.8, 4.8, Math.Pow(t / t1, 0.6)) : t > t2 ? CarLook.Lerp(4.8, 2.8, Math.Pow((t - t2) / (1 - t2), 0.8)) : 4.8,
                            11, PaintGold));
                // Lyre-shaped supports: a post and two clothoid scrolls between the runner and the body.
                foreach (var z0 in new[] { -116.0, -4, 104 })
                {
                    double bot = BottomAt(z0);
                    ps.Add(Tube(new[] { new V(x, 6, z0), new V(x, bot + 2, z0) }, t => 2.4, 8, PaintGold, false));
                    foreach (var dz in new[] { -1, 1 })
                    {
                        var c = Turtle(0, 0, 0, (7, 0.0, 0.05), (14, 0.05, 0.12), (14, 0.12, 0.36), (6, 0.36, 0.55));
                        var path3 = c.Select(q => new V(x, 8.6 + q.y * 1.3, z0 + dz * (2.6 + q.x * 1.2))).ToList();
                        ps.Add(Tube(Adapt(path3, 18, 8), t => CarLook.Lerp(2.1, 1.3, t), 8, PaintGold));
                    }
                }
                // A brace from the front of the body down to the runner, curled at its top.
                var br = Turtle(0, 0, -0.95, (16, 0.0, 0.03), (16, 0.03, 0.03));
                var brace = br.Select(q => new V(x, BottomAt(176) + 1 + q.y, 176 + q.x)).ToList();
                var curl = Turtle(0, 0, Math.PI - 0.95, (8, 0.05, 0.25), (10, 0.25, 0.6));
                var path5 = curl.Select(q => new V(x, BottomAt(176) + 1 + q.y, 176 + q.x)).Reverse().Concat(brace.Skip(1)).ToList();
                ps.Add(Tube(Adapt(path5, 12, 8), t => CarLook.Lerp(1.5, 2.6, t), 8, PaintGold));
            }
            // The ring the reins are tied to, hanging from the gold rim at the front's bottom.
            {
                var ring = new List<V>();
                for (int i = 0; i < 24; i++) { double a = 2 * Math.PI * i / 24; ring.Add(new V(SantaX + 3.6 * Math.Cos(a), 45.6 + 3.6 * Math.Sin(a), 220.2)); }
                ps.Add(Tube(ring, t => 0.85, 8, PaintGold, false, true));
            }
        }

        private static void PaintBolster(ref Tx t, Pal pal)
        {
            PaintVelvet(ref t, pal, 1.0, 0.55);
            // Channels stitched around the roll every 12 cm.
            double f = CarLook.Frac(t.Q2 / 12);
            t.Occ *= 0.78 + 0.22 * Ss(0, 0.12, Math.Min(f, 1 - f));
        }

        /// <summary>
        /// The rolled tops of the sides' front halves: a padded roll rising out of the wall's top edge
        /// and ending above each front corner, its end facing forward with a gold spiral on it.
        /// </summary>
        private static void Bolsters(List<Patch> ps)
        {
            const double z0 = 6, z1 = 178, capK = 0.32;
            double Rad(double z) => 5.7 + 4.6 * Ss(8, 145, z);
            foreach (var sd in new[] { -1, 1 })
            {
                var path = new List<V>(); var rs = new List<double>();
                for (double z = z0; z <= z1 + 1e-9; z += 6)
                {
                    double s = L.SideS(z);
                    L.At(s, out double x, out double zz, out double h, out _, out double nx, out double nz);
                    double o = 1.6 * Ss(10, 150, z), lift = 13.5 * Ss(8, 160, z);
                    path.Add(new V(sd * (x + nx * o), h - WallR + lift, zz + nz * o));
                }
                double total = 0;
                var acc = new List<double> { 0 };
                for (int i = 1; i < path.Count; i++) { total += (path[i] - path[i - 1]).Len; acc.Add(total); }
                Func<double, double> rad = t => Rad(z0 + (z1 - z0) * t);
                ps.Add(Tube(path, rad, 18, PaintBolster, true, false, null, null, capK));
                ScrollEnd(ps, path[path.Count - 1], (path[path.Count - 1] - path[path.Count - 2]).Unit, Rad(z1), capK, sd);
                // Gold piping along the roll's lower outer edge.
                var pipe = new List<V>();
                for (int i = 0; i < path.Count; i++)
                {
                    if (path[i].Z < 40) continue;
                    var tg = (path[Math.Min(path.Count - 1, i + 1)] - path[Math.Max(0, i - 1)]).Unit;
                    var u2 = (new V(0, 1, 0) - tg * tg.Y).Unit;
                    var out2 = tg.Cross(u2).Unit * -sd;
                    if (out2.X * sd < 0) out2 = -out2;
                    double rr = Rad(z0 + (z1 - z0) * acc[i] / total) + 0.4;
                    pipe.Add(path[i] + out2 * (rr * Math.Cos(-0.55)) + u2 * (rr * Math.Sin(-0.55)));
                }
                ps.Add(Tube(Adapt(pipe, 6, 8), t => CarLook.Lerp(0.6, 1.3, Ss(0, 0.3, t)), 8, PaintGold));
            }
        }

        /// <summary>The end of a roll (centre e, facing tan, radius r, its cap capK deep): a gold ring around it, a gold spiral on its face.</summary>
        private static void ScrollEnd(List<Patch> ps, V e, V tan, double r, double capK, int hand)
        {
            var up = (new V(0, 1, 0) - tan * tan.Y).Unit;
            var side = tan.Cross(up).Unit;
            var ring = new List<V>();
            for (int i = 0; i < 30; i++) { double a = 2 * Math.PI * i / 30; ring.Add(e + tan * 0.3 + side * ((r + 0.2) * Math.Cos(a)) + up * ((r + 0.2) * Math.Sin(a))); }
            ps.Add(Tube(ring, t => 1.5, 8, PaintGold, false, true));
            var spiral = new List<V>();
            const double turns = 2.3;
            for (int i = 0; i <= 90; i++)
            {
                double f = i / 90.0, th = -hand * (2 * Math.PI * turns * f) + Math.PI / 2, rho = 1.0 + (r - 2.6) * f;
                double depth = capK * r * Math.Sqrt(Math.Max(0, 1 - rho * rho / (r * r)));
                spiral.Add(e + tan * (depth + 0.5) + side * (rho * Math.Cos(th)) + up * (rho * Math.Sin(th)));
            }
            ps.Add(Tube(Adapt(spiral, 13, 3), t => CarLook.Lerp(0.9, 1.25, t), 8, PaintGold));
        }

        /// <summary>The roll along the top of the tall back, its ends to the sides with gold spirals.</summary>
        private static void BackRoll(List<Patch> ps)
        {
            const double r = 9.5, capK = 0.32, half = 76;
            var path = new List<V>();
            for (int i = 0; i <= 24; i++)
            {
                double x = -half + 2 * half * i / 24, f = x / half;
                path.Add(new V(x, 154.5 - 1.5 * f * f, -173.5 - 2.5 * (1 - f * f)));
            }
            ps.Add(Tube(path, t => r, 20, PaintBolster, true, false, null, null, capK));
            ScrollEnd(ps, path[path.Count - 1], (path[path.Count - 1] - path[path.Count - 2]).Unit, r, capK, 1);
            ScrollEnd(ps, path[0], (path[0] - path[1]).Unit, r, capK, -1);
        }

        /// <summary>Gold scrolls on the walls: under the tall back's top edge on each side, and two volutes on the dash.</summary>
        private static void Ornaments(List<Patch> ps)
        {
            foreach (var sd in new[] { -1, 1 })
            {
                // Side: from the low middle back along under the top edge, curling down under the tall back.
                double z0 = -64;
                var c = Turtle(z0, TopAt(z0) - 13, Math.PI + 0.2, (30, 0.004, 0.012), (22, 0.012, 0.06), (18, 0.06, 0.2), (14, 0.2, 0.42));
                var pts = c.Select(q => (sd > 0 ? L.SideS(q.x) : L.Len - L.SideS(q.x), q.y)).ToList();
                ps.Add(Tube(Adapt(OnWall(pts, 1.0), 10, 6), t => CarLook.Lerp(2.0, 1.3, t), 8, PaintGold));
                // A small counter-scroll going forward.
                var c2 = Turtle(z0 + 2, TopAt(z0) - 13, -0.25, (10, -0.02, -0.12), (10, -0.12, -0.45));
                var pts2 = c2.Select(q => (sd > 0 ? L.SideS(q.x) : L.Len - L.SideS(q.x), q.y)).ToList();
                ps.Add(Tube(Adapt(OnWall(pts2, 1.0), 10, 6), t => CarLook.Lerp(1.9, 1.2, t), 8, PaintGold));
                // Dash: along the top from the middle outward, curling down into a volute.
                double sf = L.Len / 2;
                L.At(sf, out _, out _, out double hf, out _, out _, out _);
                var v = Turtle(3, hf - 12, 0.05, (24, 0.0, -0.01), (18, -0.03, -0.12), (16, -0.12, -0.34), (12, -0.34, -0.55));
                var pts3 = v.Select(q => (sf - sd * q.x, q.y)).ToList();
                ps.Add(Tube(Adapt(OnWall(pts3, 1.0), 10, 6), t => CarLook.Lerp(2.2, 1.3, t), 10, PaintGold));
            }
        }

        // ============================================================ building the model (once)

        private sealed class Built
        {
            public List<Patch> Patches;
            public GMesh Mesh;
            public int Triangles;
        }

        private static Built _built;
        private static string Breakdown = "";
        private static readonly object Gate = new object();

        private static Built Get()
        {
            lock (Gate) return _built ?? (_built = Build());
        }

        private static Built Build()
        {
            var ps = new List<Patch>();
            var parts = new StringBuilder();
            int marked = 0;
            void Mark(string name)
            {
                int v = ps.Skip(marked).Sum(p => p.Count);
                parts.Append(name).Append(' ').Append(v).Append("; ");
                marked = ps.Count;
            }

            // ---- the body: the padded wall around the loop, gold piping on its top and bottom
            const int cols = 160;
            var wall = Surf(cols, Rows, (u, v) => Wall(u * L.Len, v * Rows), PaintWall, (u, v) =>
            {
                double s = u * L.Len;
                L.At(s, out double x, out double z, out double h, out double b, out _, out _);
                return Wall(s, v * Rows) - new V(x, (h + b) / 2, z);
            }, true);
            wall.Q1 = new double[wall.Count]; wall.Q2 = new double[wall.Count];
            for (int j = 0; j <= wall.Nv; j++) for (int i = 0; i <= wall.Nu; i++) { wall.Q1[wall.Idx(i, j)] = L.Len * i / cols; wall.Q2[wall.Idx(i, j)] = (double)j / Rows; }
            ps.Add(wall);
            var rim = new List<V>(); var rim2 = new List<V>();
            for (int i = 0; i < 150; i++)
            {
                double s = L.Len * i / 150;
                L.At(s, out double x, out double z, out double h, out double b, out double nx, out double nz);
                double a = 50 * Math.PI / 180, d = WallR + 1.5;
                rim.Add(new V(x + nx * d * Math.Sin(a), h - WallR + d * Math.Cos(a), z + nz * d * Math.Sin(a)));
                rim2.Add(new V(x + nx * (WallR + 0.6), b + 2.3, z + nz * (WallR + 0.6)));
            }
            ps.Add(Tube(rim, t => 2.6, 10, PaintGold, false, true));
            ps.Add(Tube(rim2, t => 2.2, 8, PaintGold, false, true));
            Mark("body");

            // ---- floor (inside) and hull (underneath)
            double zIn0 = -176 + WallR + 0.5, zIn1 = 214 - WallR - 0.5, zOut0 = -176 - WallR, zOut1 = 214 + WallR;
            var halfIn = new Dictionary<int, double>();
            double HalfIn(double z) { int k = (int)Math.Round(z * 4); lock (halfIn) { if (!halfIn.TryGetValue(k, out var w)) halfIn[k] = w = HalfWidth(z, -WallR); return w; } }
            var halfOut = new Dictionary<int, double>();
            double HalfOut(double z) { int k = (int)Math.Round(z * 4); lock (halfOut) { if (!halfOut.TryGetValue(k, out var w)) halfOut[k] = w = HalfWidth(z, WallR); return w; } }
            double FloorY(double z) => Math.Max(38, BottomAt(Math.Max(-170, Math.Min(208, z))) + 5);
            ps.Add(Surf(10, 30, (u, v) => { double z = zIn0 + (zIn1 - zIn0) * v; return new V((2 * u - 1) * (HalfIn(z) + 1.5), FloorY(z), z); }, PaintFloor, (u, v) => new V(0, 1, 0)));
            ps.Add(Surf(8, 24, (u, v) => { double z = zOut0 + (zOut1 - zOut0) * v; return new V((2 * u - 1) * HalfOut(z), BottomAt(Math.Max(-170, Math.Min(208, z))) - 0.2, z); },
                        PaintHull, (u, v) => new V(0, -1, 0)));
            ps[ps.Count - 1].Dens = 0.35;
            Mark("floor");

            // ---- benches: Santa's at the front, one behind it; striped cushions, button-tufted backrests
            V X1 = new V(1, 0, 0), Y1 = new V(0, 1, 0), Z1 = new V(0, 0, 1);
            Pillow(ps, new V(0, 44, 53), X1, Y1, Z1, new V(73, 6.5, 39), 4, 0.8, 6, PaintBench, 0.6);
            Pillow(ps, new V(0, 53, 54), X1, Y1, Z1, new V(72, 5.5, 38), 5, 2.2, 8, PaintStripes);
            Pillow(ps, new V(0, 71, -1), X1, Y1, Z1, new V(73, 34, 6), 4, 0.6, 6, PaintBench, 0.6);
            double tilt = 10 * Math.PI / 180;
            Pillow(ps, new V(0, 84, 12), X1, new V(0, Math.Cos(tilt), -Math.Sin(tilt)), new V(0, Math.Sin(tilt), Math.Cos(tilt)), new V(71, 24, 6.5), 5, 2.0, 8, PaintBackrest);
            Pillow(ps, new V(0, 45, -128), X1, Y1, Z1, new V(73, 8, 33), 4, 0.8, 6, PaintBench, 0.6);
            Pillow(ps, new V(0, 58.5, -128), X1, Y1, Z1, new V(72, 6, 33), 5, 2.2, 8, PaintStripes);
            tilt = 8 * Math.PI / 180;
            Pillow(ps, new V(0, 98, -158), X1, new V(0, Math.Cos(tilt), -Math.Sin(tilt)), new V(0, Math.Sin(tilt), Math.Cos(tilt)), new V(71, 30, 6.5), 5, 2.0, 8, PaintBackrest);
            Mark("benches");

            // ---- runners and their supports; gold ornaments, the rolled sides; the bow on the front
            Runners(ps);
            Mark("runners");
            Ornaments(ps);
            Bolsters(ps);
            BackRoll(ps);
            Mark("ornaments");
            {
                OuterFace(L.Len / 2, 84, out var p0, out var n0);
                Bow(ps, p0 + n0 * 0.4, n0, new V(1, 0, 0), 1.12, Satin(null), true, 10);
            }
            Mark("bows");

            // ---- presents and the sack
            Present(ps, new V(28, 64 + 17, -130), new V(18, 17, 17), 10, new double[] { 236, 186, 60 }, new double[] { 206, 24, 40 }, 3);
            Present(ps, new V(24, 98 + 10.6, -132), new V(12, 10, 11), -22, new double[] { 40, 96, 200 }, new double[] { 248, 246, 240 }, 1);
            Present(ps, new V(-2, 64 + 12.5, -150), new V(11, 12, 10), 28, new double[] { 248, 246, 240 }, new double[] { 210, 26, 40 }, 2);
            Present(ps, new V(-36, 38 + 15.2, -50), new V(16, 15, 16), -8, new double[] { 124, 52, 176 }, Gold, 1, 1);
            Present(ps, new V(34, 38 + 13.2, -54), new V(15, 13, 15), 14, new double[] { 206, 30, 40 }, new double[] { 30, 140, 60 }, 3);
            Present(ps, new V(-38, 64 + 14.2, 56), new V(15, 14, 14), 18, new double[] { 26, 136, 64 }, Gold, 0, 1);
            Mark("presents");
            Sack(ps, new V(-38, 64, -128));
            Mark("sack");

            Santa(ps);
            Mark("santa");
            Breakdown = parts.ToString();

            // ---- split big patches, bake the occlusion, give every patch its place in the atlas
            ps = ps.SelectMany(SplitLong).ToList();
            foreach (var p in ps) Measure(p);
            BakeAo(ps);
            Pack(ps);

            var mesh = Assemble(ps, out int tris);
            return new Built { Patches = ps, Mesh = mesh, Triangles = tris };
        }

        // ------------------------------------------------------------ atlas layout

        private static void Measure(Patch p)
        {
            double lu = 0, lv = 0;
            for (int j = 0; j <= p.Nv; j++) { double s = 0; for (int i = 1; i <= p.Nu; i++) s += (p.P[p.Idx(i, j)] - p.P[p.Idx(i - 1, j)]).Len; lu = Math.Max(lu, s); }
            for (int i = 0; i <= p.Nu; i++) { double s = 0; for (int j = 1; j <= p.Nv; j++) s += (p.P[p.Idx(i, j)] - p.P[p.Idx(i, j - 1)]).Len; lv = Math.Max(lv, s); }
            p.Lu = Math.Max(1, lu); p.Lv = Math.Max(1, lv);
        }

        /// <summary>Long patches in pieces (along u), so that their charts fit the atlas.</summary>
        private static IEnumerable<Patch> SplitLong(Patch p)
        {
            Measure(p);
            int k = (int)Math.Ceiling(Math.Max(p.Lu, p.Lv) / 330);
            if (k <= 1) { yield return p; yield break; }
            bool alongU = p.Lu >= p.Lv;
            int n = alongU ? p.Nu : p.Nv;
            k = Math.Min(k, n);
            for (int q = 0; q < k; q++)
            {
                int a = n * q / k, b = n * (q + 1) / k;
                var s = new Patch { Paint = p.Paint, Dens = p.Dens, O = p.O, Ax = p.Ax, Ay = p.Ay, Az = p.Az };
                if (alongU) { s.Nu = b - a; s.Nv = p.Nv; s.WrapV = p.WrapV; } else { s.Nu = p.Nu; s.Nv = b - a; s.WrapU = p.WrapU; }
                s.P = new V[s.Count]; s.N = new V[s.Count];
                if (p.Q1 != null) { s.Q1 = new double[s.Count]; s.Q2 = new double[s.Count]; }
                for (int j = 0; j <= s.Nv; j++)
                    for (int i = 0; i <= s.Nu; i++)
                    {
                        int src = alongU ? p.Idx(a + i, j) : p.Idx(i, a + j), dst = s.Idx(i, j);
                        s.P[dst] = p.P[src]; s.N[dst] = p.N[src];
                        if (p.Q1 != null) { s.Q1[dst] = p.Q1[src]; s.Q2[dst] = p.Q2[src]; }
                    }
                yield return s;
            }
        }

        private static int Size(double len, double d, double dens) => Math.Max(4, (int)Math.Ceiling(len * d * dens) + 1);

        private static bool TryPack(List<Patch> ps, double d, bool commit)
        {
            const int G = 4;
            var items = ps.Select(p =>
            {
                int w = Size(p.Lu, d, p.Dens), h = Size(p.Lv, d, p.Dens);
                bool rot = h > w;
                return (p, w: rot ? h : w, h: rot ? w : h, rot);
            }).OrderByDescending(q => q.h).ThenByDescending(q => q.w).ToList();
            int x = 0, y = 0, rowH = 0;
            foreach (var (p, w0, h0, rot) in items)
            {
                int w = w0 + 2 * G, h = h0 + 2 * G;
                if (w > N) return false;
                if (x + w > N) { x = 0; y += rowH; rowH = 0; }
                if (y + h > N) return false;
                if (commit) { p.X0 = x + G; p.Y0 = y + G; p.Cw = w0; p.Ch = h0; p.Rot = rot; }
                x += w; rowH = Math.Max(rowH, h);
            }
            return true;
        }

        private static void Pack(List<Patch> ps)
        {
            double lo = 0.2, hi = 10;
            for (int it = 0; it < 20; it++) { double mid = (lo + hi) / 2; if (TryPack(ps, mid, false)) lo = mid; else hi = mid; }
            if (!TryPack(ps, lo, true)) throw new InvalidOperationException("The sleigh's parts do not fit the atlas.");
        }

        /// <summary>A vertex's place in the atlas, in texels.</summary>
        private static void TexelOf(Patch p, int i, int j, out double tx, out double ty)
        {
            double fu = (double)i / p.Nu, fv = (double)j / p.Nv;
            if (p.Rot) { tx = p.X0 + 0.5 + fv * (p.Cw - 1); ty = p.Y0 + 0.5 + fu * (p.Ch - 1); }
            else { tx = p.X0 + 0.5 + fu * (p.Cw - 1); ty = p.Y0 + 0.5 + fv * (p.Ch - 1); }
        }

        private static IEnumerable<(int a, int b, int c)> Triangles(Patch p)
        {
            for (int j = 0; j < p.Nv; j++)
                for (int i = 0; i < p.Nu; i++)
                {
                    int a = p.Idx(i, j), b = p.Idx(i + 1, j), c = p.Idx(i, j + 1), d = p.Idx(i + 1, j + 1);
                    yield return (a, b, d);
                    yield return (a, d, c);
                }
        }

        private static GMesh Assemble(List<Patch> ps, out int tris)
        {
            var pos = new List<float>(); var nrm = new List<float>(); var uv = new List<float>(); var idx = new List<int>();
            foreach (var p in ps)
            {
                int start = pos.Count / 3;
                for (int j = 0; j <= p.Nv; j++)
                    for (int i = 0; i <= p.Nu; i++)
                    {
                        var q = p.P[p.Idx(i, j)]; var n = p.N[p.Idx(i, j)];
                        pos.Add((float)q.X); pos.Add((float)q.Y); pos.Add((float)q.Z);
                        nrm.Add((float)n.X); nrm.Add((float)n.Y); nrm.Add((float)n.Z);
                        TexelOf(p, i, j, out double tx, out double ty);
                        uv.Add((float)(tx / N)); uv.Add((float)(ty / N));
                    }
                foreach (var (a, b, c) in Triangles(p))
                {
                    V pa = p.P[a], pb = p.P[b], pc = p.P[c];
                    var geo = (pb - pa).Cross(pc - pa);
                    if (geo.Len < 1e-7) continue;
                    var avg = p.N[a] + p.N[b] + p.N[c];
                    if (geo.Dot(avg) < 0) { idx.Add(start + a); idx.Add(start + c); idx.Add(start + b); }
                    else { idx.Add(start + a); idx.Add(start + b); idx.Add(start + c); }
                }
            }
            if (pos.Count / 3 > 65535) throw new InvalidOperationException("The sleigh has " + pos.Count / 3 + " vertices: more than 16-bit indices reach (" + Breakdown + ").");
            tris = idx.Count / 3;
            return new GMesh { Name = "E245:Vehicle_1", Pos = pos.ToArray(), Nrm = nrm.ToArray(), Uv = uv.ToArray(), Idx = idx.ToArray() };
        }

        // ------------------------------------------------------------ ambient occlusion (ray-traced, per vertex)

        private sealed class Bvh
        {
            private readonly float[] _t; // per triangle: a, b - a, c - a
            private readonly List<float> _box = new List<float>();
            private readonly List<int> _left = new List<int>(), _first = new List<int>(), _count = new List<int>();
            private readonly int[] _order;

            public Bvh(List<V[]> tris)
            {
                int n = tris.Count;
                _t = new float[n * 9];
                var cen = new V[n];
                for (int i = 0; i < n; i++)
                {
                    var t = tris[i];
                    V e1 = t[1] - t[0], e2 = t[2] - t[0];
                    _t[i * 9] = (float)t[0].X; _t[i * 9 + 1] = (float)t[0].Y; _t[i * 9 + 2] = (float)t[0].Z;
                    _t[i * 9 + 3] = (float)e1.X; _t[i * 9 + 4] = (float)e1.Y; _t[i * 9 + 5] = (float)e1.Z;
                    _t[i * 9 + 6] = (float)e2.X; _t[i * 9 + 7] = (float)e2.Y; _t[i * 9 + 8] = (float)e2.Z;
                    cen[i] = (t[0] + t[1] + t[2]) * (1.0 / 3);
                }
                _order = Enumerable.Range(0, n).ToArray();
                Make(tris, cen, 0, n);
            }

            private int Make(List<V[]> tris, V[] cen, int a, int b)
            {
                int node = _left.Count;
                _left.Add(-1); _first.Add(a); _count.Add(b - a);
                double[] mn = { 1e30, 1e30, 1e30 }, mx = { -1e30, -1e30, -1e30 };
                double[] cmn = { 1e30, 1e30, 1e30 }, cmx = { -1e30, -1e30, -1e30 };
                for (int i = a; i < b; i++)
                {
                    foreach (var q in tris[_order[i]])
                    {
                        mn[0] = Math.Min(mn[0], q.X); mn[1] = Math.Min(mn[1], q.Y); mn[2] = Math.Min(mn[2], q.Z);
                        mx[0] = Math.Max(mx[0], q.X); mx[1] = Math.Max(mx[1], q.Y); mx[2] = Math.Max(mx[2], q.Z);
                    }
                    var c = cen[_order[i]];
                    cmn[0] = Math.Min(cmn[0], c.X); cmn[1] = Math.Min(cmn[1], c.Y); cmn[2] = Math.Min(cmn[2], c.Z);
                    cmx[0] = Math.Max(cmx[0], c.X); cmx[1] = Math.Max(cmx[1], c.Y); cmx[2] = Math.Max(cmx[2], c.Z);
                }
                for (int k = 0; k < 3; k++) _box.Add((float)mn[k] - 1e-3f);
                for (int k = 0; k < 3; k++) _box.Add((float)mx[k] + 1e-3f);
                if (b - a <= 4) return node;
                int axis = cmx[0] - cmn[0] >= cmx[1] - cmn[1] && cmx[0] - cmn[0] >= cmx[2] - cmn[2] ? 0 : cmx[1] - cmn[1] >= cmx[2] - cmn[2] ? 1 : 2;
                var keys = new double[b - a];
                var seg = new int[b - a];
                for (int i = a; i < b; i++) { var c = cen[_order[i]]; keys[i - a] = axis == 0 ? c.X : axis == 1 ? c.Y : c.Z; seg[i - a] = _order[i]; }
                Array.Sort(keys, seg);
                Array.Copy(seg, 0, _order, a, b - a);
                int m = (a + b) / 2;
                _count[node] = 0;
                int l = Make(tris, cen, a, m);
                Make(tris, cen, m, b);
                _left[node] = l;
                return node;
            }

            /// <summary>The nearest hit along the ray within tmax, or -1.</summary>
            public double Hit(V o, V d, double tmax)
            {
                double ix = 1 / (Math.Abs(d.X) < 1e-12 ? 1e-12 : d.X), iy = 1 / (Math.Abs(d.Y) < 1e-12 ? 1e-12 : d.Y), iz = 1 / (Math.Abs(d.Z) < 1e-12 ? 1e-12 : d.Z);
                var stack = new int[96];
                int sp = 0;
                stack[sp++] = 0;
                double best = tmax;
                bool hit = false;
                while (sp > 0)
                {
                    int nd = stack[--sp];
                    int bo = nd * 6;
                    double t0 = 0, t1 = best;
                    double ta = (_box[bo] - o.X) * ix, tb = (_box[bo + 3] - o.X) * ix;
                    if (ta > tb) { var s = ta; ta = tb; tb = s; }
                    t0 = Math.Max(t0, ta); t1 = Math.Min(t1, tb);
                    ta = (_box[bo + 1] - o.Y) * iy; tb = (_box[bo + 4] - o.Y) * iy;
                    if (ta > tb) { var s = ta; ta = tb; tb = s; }
                    t0 = Math.Max(t0, ta); t1 = Math.Min(t1, tb);
                    ta = (_box[bo + 2] - o.Z) * iz; tb = (_box[bo + 5] - o.Z) * iz;
                    if (ta > tb) { var s = ta; ta = tb; tb = s; }
                    t0 = Math.Max(t0, ta); t1 = Math.Min(t1, tb);
                    if (t0 > t1) continue;
                    if (_left[nd] < 0)
                    {
                        for (int k = _first[nd]; k < _first[nd] + _count[nd]; k++)
                        {
                            int q = _order[k] * 9;
                            double e1x = _t[q + 3], e1y = _t[q + 4], e1z = _t[q + 5], e2x = _t[q + 6], e2y = _t[q + 7], e2z = _t[q + 8];
                            double px = d.Y * e2z - d.Z * e2y, py = d.Z * e2x - d.X * e2z, pz = d.X * e2y - d.Y * e2x;
                            double det = e1x * px + e1y * py + e1z * pz;
                            if (Math.Abs(det) < 1e-12) continue;
                            double inv = 1 / det;
                            double sx = o.X - _t[q], sy = o.Y - _t[q + 1], sz = o.Z - _t[q + 2];
                            double u = (sx * px + sy * py + sz * pz) * inv;
                            if (u < 0 || u > 1) continue;
                            double qx = sy * e1z - sz * e1y, qy = sz * e1x - sx * e1z, qz = sx * e1y - sy * e1x;
                            double v = (d.X * qx + d.Y * qy + d.Z * qz) * inv;
                            if (v < 0 || u + v > 1) continue;
                            double t = (e2x * qx + e2y * qy + e2z * qz) * inv;
                            if (t > 1e-3 && t < best) { best = t; hit = true; }
                        }
                    }
                    else if (sp < stack.Length - 2) { stack[sp++] = _left[nd]; stack[sp++] = nd + (_left[nd] - nd) + CountNodes(_left[nd]); }
                }
                return hit ? best : -1;
            }

            // The right child follows the whole left subtree.
            private int[] _sizes;
            private int CountNodes(int nd)
            {
                if (_sizes == null)
                {
                    var s = new int[_left.Count];
                    for (int i = _left.Count - 1; i >= 0; i--) s[i] = _left[i] < 0 ? 1 : 1 + s[_left[i]] + s[_left[i] + s[_left[i]]];
                    _sizes = s;
                }
                return _sizes[nd];
            }

            public void Prepare() => CountNodes(0);
        }

        private static void BakeAo(List<Patch> ps)
        {
            var tris = new List<V[]>();
            foreach (var p in ps)
                foreach (var (a, b, c) in Triangles(p))
                {
                    V pa = p.P[a], pb = p.P[b], pc = p.P[c];
                    if ((pb - pa).Cross(pc - pa).Len > 1e-6) tris.Add(new[] { pa, pb, pc });
                }
            var bvh = new Bvh(tris);
            bvh.Prepare();
            const int rays = 48;
            const double reach = 55;
            var jobs = new List<(Patch p, int k)>();
            foreach (var p in ps) { p.Ao = new float[p.Count]; for (int k = 0; k < p.Count; k++) jobs.Add((p, k)); }
            Parallel.For(0, jobs.Count, ji =>
            {
                var (p, k) = jobs[ji];
                var n = p.N[k];
                var o = p.P[k] + n * 0.12;
                var tA = Perp(n); var tB = n.Cross(tA);
                double rot = CarLook.Rand(ji, 7) * 2 * Math.PI, occ = 0;
                for (int r = 0; r < rays; r++)
                {
                    // Cosine-weighted, stratified directions.
                    double u1 = (r + 0.5) / rays, a = rot + r * 2.39996323;
                    double rr = Math.Sqrt(u1), z = Math.Sqrt(1 - u1);
                    var d = (tA * (rr * Math.Cos(a)) + tB * (rr * Math.Sin(a)) + n * z).Unit;
                    double t = bvh.Hit(o, d, reach);
                    if (d.Y < -1e-6) { double tg = -o.Y / d.Y; if (tg > 0 && tg < reach && (t < 0 || tg < t)) t = tg; }
                    if (t > 0) occ += 1 - Math.Pow(t / reach, 1.5);
                }
                p.Ao[k] = (float)(1 - occ / rays);
            });
        }

        // ------------------------------------------------------------ painting the atlas

        private static void PaintAtlas(List<Patch> ps, Pal pal, byte[] rgb, byte[] arm)
        {
            var mask = new byte[N * N];
            Parallel.ForEach(ps, p =>
            {
                var tx = new double[p.Count]; var ty = new double[p.Count];
                for (int j = 0; j <= p.Nv; j++) for (int i = 0; i <= p.Nu; i++) { TexelOf(p, i, j, out double a, out double b); tx[p.Idx(i, j)] = a; ty[p.Idx(i, j)] = b; }
                foreach (var (a, b, c) in Triangles(p))
                {
                    double ax = tx[a], ay = ty[a], bx = tx[b], by = ty[b], cx = tx[c], cy = ty[c];
                    double d = (by - cy) * (ax - cx) + (cx - bx) * (ay - cy);
                    if (Math.Abs(d) < 1e-12) continue;
                    int x0 = Math.Max(0, (int)Math.Floor(Math.Min(ax, Math.Min(bx, cx)))), x1 = Math.Min(N - 1, (int)Math.Ceiling(Math.Max(ax, Math.Max(bx, cx))));
                    int y0 = Math.Max(0, (int)Math.Floor(Math.Min(ay, Math.Min(by, cy)))), y1 = Math.Min(N - 1, (int)Math.Ceiling(Math.Max(ay, Math.Max(by, cy))));
                    for (int y = y0; y <= y1; y++)
                        for (int x = x0; x <= x1; x++)
                        {
                            double px = x + 0.5, py = y + 0.5;
                            double l1 = ((by - cy) * (px - cx) + (cx - bx) * (py - cy)) / d;
                            double l2 = ((cy - ay) * (px - cx) + (ax - cx) * (py - cy)) / d;
                            double l3 = 1 - l1 - l2;
                            if (l1 < -0.03 || l2 < -0.03 || l3 < -0.03) continue;
                            int o = y * N + x;
                            if (mask[o] == 2 && (l1 < 0 || l2 < 0 || l3 < 0)) continue;
                            var t = new Tx
                            {
                                P = p.P[a] * l1 + p.P[b] * l2 + p.P[c] * l3,
                                N = (p.N[a] * l1 + p.N[b] * l2 + p.N[c] * l3).Unit,
                                Ao = p.Ao[a] * l1 + p.Ao[b] * l2 + p.Ao[c] * l3,
                                R = 200, G = 200, B = 200, Rough = 0.5, Metal = 0, Occ = 1,
                            };
                            if (p.Q1 != null) { t.Q1 = p.Q1[a] * l1 + p.Q1[b] * l2 + p.Q1[c] * l3; t.Q2 = p.Q2[a] * l1 + p.Q2[b] * l2 + p.Q2[c] * l3; }
                            var rel = t.P - p.O;
                            t.L = new V(rel.Dot(p.Ax), rel.Dot(p.Ay), rel.Dot(p.Az));
                            p.Paint(ref t, pal);
                            Finish(ref t, rgb, arm, o);
                            mask[o] = (byte)(l1 >= 0 && l2 >= 0 && l3 >= 0 ? 2 : 1);
                        }
                }
            });
            Fill(rgb, arm, mask);
        }

        /// <summary>The occlusion into both textures: the ao channel, and (more gently) the colour itself.</summary>
        private static void Finish(ref Tx t, byte[] rgb, byte[] arm, int o)
        {
            double ao = Clamp01(t.Ao);
            double shade = (0.55 + 0.45 * ao) * t.Occ;
            double k = Math.Pow(Math.Max(0.02, shade), 1 / 2.2);
            rgb[o * 3] = CarLookPainter.ClampByte(t.R * k); rgb[o * 3 + 1] = CarLookPainter.ClampByte(t.G * k); rgb[o * 3 + 2] = CarLookPainter.ClampByte(t.B * k);
            arm[o * 3] = CarLookPainter.ClampByte(255 * Clamp01((0.22 + 0.78 * ao) * t.Occ));
            arm[o * 3 + 1] = CarLookPainter.ClampByte(255 * Clamp01(t.Rough));
            arm[o * 3 + 2] = CarLookPainter.ClampByte(255 * Clamp01(t.Metal));
        }

        /// <summary>
        /// The texels no chart covers: first grown from their neighbours (so that filtering at a chart's
        /// edge sees its own colours), then filled from ever coarser averages (so that the smaller mip
        /// levels do not darken the charts' edges).
        /// </summary>
        private static void Fill(byte[] a, byte[] b, byte[] mask)
        {
            for (int pass = 0; pass < 4; pass++)
            {
                var add = new List<(int o, int[] v)>();
                Parallel.For(0, N, () => new List<(int, int[])>(), (y, st, local) =>
                {
                    for (int x = 0; x < N; x++)
                    {
                        int o = y * N + x;
                        if (mask[o] != 0) continue;
                        int cnt = 0; var s = new int[6];
                        for (int dy = -1; dy <= 1; dy++)
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int xx = x + dx, yy = y + dy;
                                if ((dx == 0 && dy == 0) || xx < 0 || yy < 0 || xx >= N || yy >= N) continue;
                                int q = yy * N + xx;
                                if (mask[q] == 0) continue;
                                cnt++;
                                for (int c = 0; c < 3; c++) { s[c] += a[q * 3 + c]; s[c + 3] += b[q * 3 + c]; }
                            }
                        if (cnt > 0) { for (int c = 0; c < 6; c++) s[c] = (s[c] + cnt / 2) / cnt; local.Add((o, s)); }
                    }
                    return local;
                }, local => { lock (add) add.AddRange(local); });
                foreach (var (o, s) in add)
                {
                    for (int c = 0; c < 3; c++) { a[o * 3 + c] = (byte)s[c]; b[o * 3 + c] = (byte)s[c + 3]; }
                    mask[o] = 1;
                }
            }
            // Push: averages of what is covered, level by level; pull: the empty texels take their parent's.
            var levels = new List<(float[] v, float[] w, int n)>();
            int n0 = N / 2;
            var v0 = new float[n0 * n0 * 6]; var w0 = new float[n0 * n0];
            for (int y = 0; y < N; y++)
                for (int x = 0; x < N; x++)
                {
                    int o = y * N + x;
                    if (mask[o] == 0) continue;
                    int q = (y / 2) * n0 + x / 2;
                    w0[q] += 1;
                    for (int c = 0; c < 3; c++) { v0[q * 6 + c] += a[o * 3 + c]; v0[q * 6 + 3 + c] += b[o * 3 + c]; }
                }
            levels.Add((v0, w0, n0));
            while (levels[levels.Count - 1].n > 1)
            {
                var (pv, pw, pn) = levels[levels.Count - 1];
                int nn = pn / 2;
                var v = new float[nn * nn * 6]; var w = new float[nn * nn];
                for (int y = 0; y < pn; y++)
                    for (int x = 0; x < pn; x++)
                    {
                        int o = y * pn + x, q = (y / 2) * nn + x / 2;
                        w[q] += pw[o];
                        for (int c = 0; c < 6; c++) v[q * 6 + c] += pv[o * 6 + c];
                    }
                levels.Add((v, w, nn));
            }
            for (int l = levels.Count - 2; l >= 0; l--)
            {
                var (v, w, n) = levels[l];
                var (pv, pw, pn) = levels[l + 1];
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                    {
                        int o = y * n + x;
                        if (w[o] > 0) continue;
                        int q = (y / 2) * pn + x / 2;
                        if (pw[q] <= 0) continue;
                        for (int c = 0; c < 6; c++) v[o * 6 + c] = pv[q * 6 + c] / pw[q];
                        w[o] = 1;
                    }
            }
            var (fv, fw, fn) = levels[0];
            for (int y = 0; y < N; y++)
                for (int x = 0; x < N; x++)
                {
                    int o = y * N + x;
                    if (mask[o] != 0) continue;
                    int q = (y / 2) * fn + x / 2;
                    if (fw[q] <= 0) continue;
                    for (int c = 0; c < 3; c++)
                    {
                        a[o * 3 + c] = CarLookPainter.ClampByte(fv[q * 6 + c] / fw[q]);
                        b[o * 3 + c] = CarLookPainter.ClampByte(fv[q * 6 + 3 + c] / fw[q]);
                    }
                }
        }

        // ============================================================ the files of the look

        /// <summary>One tiny triangle (a fraction of a millimetre) inside the rear bench: a mesh the renderer still finds, never seen.</summary>
        private static GMesh Hidden(string name) => new GMesh
        {
            Name = name,
            Pos = new float[] { 0, 45, -128, 0.02f, 45, -128, 0, 45, -127.98f },
            Nrm = new float[] { 0, 1, 0, 0, 1, 0, 0, 1, 0 },
            Uv = new float[] { 0.5f / N, 0.5f / N, 0.5f / N, 0.5f / N, 0.5f / N, 0.5f / N },
            Idx = new[] { 0, 2, 1 },
        };

        /// <summary>All files of the sleigh look, the model checked by reading it back.</summary>
        public static void Make(CarLookPainter painter, Look look, LookFiles lf)
        {
            var built = Get();
            var body = look.Base.HasValue ? new double[] { look.Base.Value.R, look.Base.Value.G, look.Base.Value.B } : DefaultBody;
            double lum = 0.3 * body[0] + 0.59 * body[1] + 0.11 * body[2];
            var pal = new Pal
            {
                Body = body,
                // Embroidery: pale on a dark or strong body, a deep red on a light one.
                Flake = lum > 165 ? new double[] { 196, 30, 60 } : new[] { CarLook.Lerp(body[0], 255, 0.7), CarLook.Lerp(body[1], 238, 0.7), CarLook.Lerp(body[2], 242, 0.7) },
                Bow = body[1] > body[0] && body[1] >= body[2] * 0.8 ? new double[] { 214, 28, 48 } : BowGreen,
            };

            var meshes = new List<GMesh>();
            var orig = painter.Model.Meshes;
            for (int i = 0; i < orig.Count; i++)
            {
                if (i == 0) meshes.Add(built.Mesh);
                else if (orig[i].Material == "shadow_1") meshes.Add(orig[i]); // the car's own ground shadow
                else meshes.Add(Hidden(orig[i].Name));
            }
            var json = GltfModel.Write(painter.Model.Root, meshes);
            var check = GltfModel.Parse(json);
            if (check.Meshes.Count != orig.Count || check.Meshes[0].VertexCount != meshes[0].VertexCount)
                throw new InvalidOperationException("The sleigh's model did not read back as written.");
            for (int i = 0; i < orig.Count; i++)
                if (check.Meshes[i].MaterialIndex != orig[i].MaterialIndex) throw new InvalidOperationException("Mesh " + i + " lost its material.");
            lf.Model = check;
            lf.Files["E245_J1_LHD.gltf"] = new UTF8Encoding(false).GetBytes(json);

            var rgb = new byte[N * N * 3];
            var arm = new byte[N * N * 3];
            PaintAtlas(built.Patches, pal, rgb, arm);
            lf.Atlas = rgb;
            lf.Files["J1_complete0812.png.pvr"] = painter.Atlas.WriteRgb(rgb);
            using (var bmp = Img.FromRgb(rgb, N, N)) lf.Files["J1_complete0812.png"] = Img.Png(bmp);
            lf.Files["0617_metalness_0617_roughness_J1_ao0813.png.pvr"] = painter.Aorm.WriteRgb(arm);
            // A flat normal map: (0.5, 0.5, 1.0) in half floats, as the car's map is where it is flat.
            lf.Files["test11_normal.exr.pvr"] = painter.Normal.WriteSolid(new byte[] { 0x00, 0x38, 0x00, 0x38, 0x00, 0x3C });

            lf.Sheet = Sheet(painter, check.Meshes[0], rgb, arm);
            lf.SheetW = painter.SheetW; lf.SheetH = painter.SheetH;
            using (var bmp = Img.FromRgba(lf.Sheet, painter.SheetW, painter.SheetH)) lf.Files["carmodel.png"] = Img.Png(bmp);
        }

        /// <summary>Triangles and vertices of the sleigh's mesh (for the tests' report).</summary>
        public static string Stats() { var b = Get(); return b.Mesh.VertexCount + " vertices, " + b.Triangles + " triangles, " + b.Patches.Count + " patches (vertices: " + Breakdown + ")"; }

        /// <summary>
        /// The flat top view: the sleigh drawn from above into each of the car's four whole-car
        /// frames (the door and tyre frames are left empty, so no car part shows when a door opens).
        /// </summary>
        private static byte[] Sheet(CarLookPainter painter, GMesh sleigh, byte[] atlas, byte[] arm)
        {
            int w = painter.SheetW, h = painter.SheetH;
            var sheet = new byte[w * h * 4];
            const int cw = 948, ch = 1188;
            var top = CarLookRender.TopView(sleigh, atlas, cw, ch, CarLookPainter.SheetCx, CarLookPainter.SheetFront, CarLookPainter.SheetPxPerCmX, CarLookPainter.SheetPxPerCmZ, arm);
            foreach (var f in painter.Frames.Where(f => f.Name.StartsWith("BASE", StringComparison.OrdinalIgnoreCase)))
            {
                if (f.Rotated) continue;
                for (int y = 0; y < f.H; y++)
                    for (int x = 0; x < f.W; x++)
                    {
                        int sx = f.X + x, sy = f.Y + y, cx = f.Cx + x, cy = f.Cy + y;
                        if (sx >= w || sy >= h || cx >= cw || cy >= ch) continue;
                        Array.Copy(top, (cy * cw + cx) * 4, sheet, (sy * w + sx) * 4, 4);
                    }
            }
            return sheet;
        }

        /// <summary>
        /// Pictures of the sleigh for the tests: orthographic views, and perspective views from where
        /// the parking view's cameras look (front first: its default view), the top view, the atlas.
        /// </summary>
        public static void SavePreviews(LookFiles lf, string dir)
        {
            var back = Color.FromArgb(38, 41, 48);
            foreach (var (yaw, pitch, nm) in new[] { (38.0, 22.0, "three-quarter"), (90.0, 3.0, "side"), (0.0, 12.0, "front"), (150.0, 30.0, "rear"), (0.0, 89.0, "top") })
                using (var v = CarLookRender.View(lf, yaw, pitch, 1200, 760, back)) v.Save(Path.Combine(dir, "sleigh-view-" + nm + ".png"));
            // The parking view's 3D pane (1515 x 1122 on the car): its default camera, as measured on
            // the car's own screenshots, about 6.5 m in front of the bumper, 2.3 m up (about 11 degrees).
            foreach (var (yaw, pitch, nm) in new[] { (0.0, 11.0, "front"), (0.0, 30.0, "front-30"), (-35.0, 14.0, "front-right"), (35.0, 14.0, "front-left"), (90.0, 14.0, "left"),
                                                     (145.0, 16.0, "rear-left"), (180.0, 14.0, "rear"), (20.0, 50.0, "high") })
                using (var v = CarLookRender.ParkView(lf, yaw, pitch, 1350, 1000)) v?.Save(Path.Combine(dir, "sleigh-park-" + nm + ".png"));
            // Close-ups: Santa, and the front corner with its scrolls.
            using (var v = CarLookRender.ParkView(lf, 10, 10, 1000, 1000, 300, 30, 128, 1, SantaX, 40)) v?.Save(Path.Combine(dir, "sleigh-close-santa.png"));
            using (var v = CarLookRender.ParkView(lf, 30, 15, 1000, 1000, 420, 30, 70, 1, 50, 200)) v?.Save(Path.Combine(dir, "sleigh-close-front.png"));
            File.WriteAllBytes(Path.Combine(dir, "sleigh-atlas.png"), lf.Files["J1_complete0812.png"]);
            using (var bmp = Img.FromRgb(CarLookRender.SleighSurface(lf), N, N)) bmp.Save(Path.Combine(dir, "sleigh-aorm.png"));
            File.WriteAllText(Path.Combine(dir, "sleigh-stats.txt"), Stats() + "\r\n");
        }
    }
}
