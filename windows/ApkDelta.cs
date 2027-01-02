using System;
using System.IO;
using System.IO.Compression;

namespace Carstick
{
    /// <summary>
    /// Makes a changed APK from its publisher's original and a file with the differences, so the original comes from its
    /// publisher. The format and the program that writes it: github.com/carkit-apps/newtube-for-car, tools/make-delta.
    /// Both files and the result are checked against the catalogue's SHA-256 by the caller.
    /// </summary>
    internal static class ApkDelta
    {
        private const string Magic = "APKDELTA1\n";

        public static void Apply(string original, string delta, string result)
        {
            var d = File.ReadAllBytes(delta);
            for (int i = 0; i < Magic.Length; i++)
                if (d.Length <= i || d[i] != Magic[i]) throw new InvalidDataException("not a file with differences");
            int at = Magic.Length;
            int Next() { int v = BitConverter.ToInt32(d, at); at += 4; return v; }
            int[][] Parts()
            {
                var l = new int[Next()][];
                for (int i = 0; i < l.Length; i++) l[i] = new[] { Next(), Next(), Next() };
                return l;
            }
            int[][] unpack = Parts(), repack = Parts();
            int size = Next(), count = Next(), a = Next(), b = Next(), c = Next();

            // The base: the original, then its packed parts unpacked.
            long length = new FileInfo(original).Length, all = length;
            foreach (var p in unpack) all += p[2];
            var old = new byte[all];
            using (var f = File.OpenRead(original)) Fill(f, old, 0, (int)length);
            int end = (int)length;
            foreach (var p in unpack)
            {
                using (var z = new DeflateStream(new MemoryStream(old, p[0], p[1], false), CompressionMode.Decompress)) Fill(z, old, end, p[2]);
                end += p[2];
            }

            var made = new byte[size];
            using (var steps = new BinaryReader(new DeflateStream(new MemoryStream(d, at, a, false), CompressionMode.Decompress)))
            using (var add = new DeflateStream(new MemoryStream(d, at + a, b, false), CompressionMode.Decompress))
            using (var insert = new DeflateStream(new MemoryStream(d, at + a + b, c, false), CompressionMode.Decompress))
            {
                int pos = 0, to = 0;
                for (int i = 0; i < count; i++)
                {
                    int n = steps.ReadInt32(), extra = steps.ReadInt32(), seek = steps.ReadInt32();
                    Fill(add, made, to, n);
                    for (int k = 0; k < n; k++) made[to + k] += old[pos + k];
                    to += n;
                    Fill(insert, made, to, extra);
                    to += extra;
                    pos += n + seek;
                }
                if (to != size) throw new InvalidDataException("the differences are incomplete");
            }

            using (var o = File.Create(result))
            {
                int done = 0;
                foreach (var p in repack)
                {
                    o.Write(made, done, p[0] - done);
                    long before = o.Position;
                    using (var z = new DeflateStream(o, CompressionLevel.Optimal, true)) z.Write(made, p[0], p[1]);
                    if (o.Position - before != p[2]) throw new InvalidDataException("this computer's Windows packs files differently");
                    done = p[0] + p[1];
                }
                o.Write(made, done, size - done);
            }
        }

        private static void Fill(Stream s, byte[] to, int at, int n)
        {
            while (n > 0)
            {
                int r = s.Read(to, at, n);
                if (r <= 0) throw new EndOfStreamException("the file ends too early");
                at += r; n -= r;
            }
        }
    }
}
