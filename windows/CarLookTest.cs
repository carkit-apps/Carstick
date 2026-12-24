using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Carstick
{
    /// <summary>
    /// Internal entry points for tests\carlook.ps1 (no window):
    ///   Carstick.exe --carlook-previews ORIGINALS_DIR OUT_DIR
    ///       previews of every colour and style and the sleigh, and every file of three looks,
    ///       checked against the originals (sizes, PVR headers, the model's structure); report.txt.
    ///   Carstick.exe --carlook-car SERIAL gear|status|apply LOOK [assume-p]|original [assume-p]
    ///       a test copy only (CARSTICK_INSTANCE set): the car side against an emulator.
    /// </summary>
    internal static class CarLookTest
    {
        public static int Previews(string originals, string outDir)
        {
            var report = new StringBuilder();
            bool ok = true;
            void Say(string s) { report.AppendLine(s); }
            void Fail(string s) { ok = false; report.AppendLine("FAIL " + s); }
            try
            {
                Directory.CreateDirectory(outDir);
                var t0 = DateTime.UtcNow;
                var painter = CarLookPainter.Get(originals, out var problem);
                if (painter == null) { Fail("originals: " + problem); return Done(outDir, report, false); }
                Say("originals read and surface map built in " + (DateTime.UtcNow - t0).TotalSeconds.ToString("0.0") + " s");

                var looks = new List<(string file, Look look)>();
                foreach (var c in CarLook.Colours) looks.Add(("colour-" + c.Id, new Look { Base = c.C }));
                var styleBase = new Dictionary<string, string> { { "stripes", "blue" }, { "flames", "black" }, { "camo", "original" }, { "dots", "red" }, { "checkers", "white" }, { "rainbow", "original" }, { "candy", "original" }, { "snow", "original" } };
                foreach (var s in CarLook.Styles.Where(s => s.Id != "none"))
                {
                    var b = CarLook.Colours.First(c => c.Id == styleBase[s.Id]).C;
                    looks.Add(("style-" + s.Id + "-on-" + styleBase[s.Id], new Look { Base = b, Style = s.Id }));
                    looks.Add(("style-" + s.Id + "-on-original", new Look { Style = s.Id }));
                }
                looks.Add(("sleigh-red", new Look { Model = "sleigh" }));
                looks.Add(("sleigh-green", new Look { Model = "sleigh", Base = CarLook.Colours.First(c => c.Id == "green").C }));
                foreach (var (file, look) in looks.GroupBy(l => l.file).Select(g => g.First()))
                {
                    var t = DateTime.UtcNow;
                    var lf = painter.Make(look);
                    using (var bmp = CarLookRender.Preview(lf)) bmp.Save(Path.Combine(outDir, file + ".png"));
                    Say(file + ".png: " + look.Describe() + " (" + (DateTime.UtcNow - t).TotalSeconds.ToString("0.0") + " s)");
                }

                // Every file of three looks, checked against the originals.
                foreach (var (name, look) in new[] { ("files-white-stripes", new Look { Base = CarLook.Colours.First(c => c.Id == "white").C, Style = "stripes" }),
                                                     ("files-original-flames", new Look { Style = "flames" }),
                                                     ("files-sleigh", new Look { Model = "sleigh" }) })
                {
                    var dir = Path.Combine(outDir, name);
                    Directory.CreateDirectory(dir);
                    var lf = painter.Make(look);
                    foreach (var kv in lf.Files) File.WriteAllBytes(Path.Combine(dir, kv.Key), kv.Value);
                    Say(name + ": " + string.Join(", ", lf.Files.Keys));
                    foreach (var kv in lf.Files)
                    {
                        if (!CarLookCar.Targets.Any(x => x.name == kv.Key)) Fail(name + "/" + kv.Key + " is not a known target");
                        var orig = Path.Combine(originals, kv.Key);
                        if (kv.Key.EndsWith(".pvr"))
                        {
                            var o = Pvr.Read(orig, false);
                            var n = Pvr.Read(Path.Combine(dir, kv.Key), false);
                            bool same = o.Size == n.Size && o.Header.SequenceEqual(n.Header);
                            Say("  " + kv.Key + ": " + n.Size + " bytes (car's " + o.Size + "), header " + (o.Header.SequenceEqual(n.Header) ? "identical" : "DIFFERENT") +
                                " (" + n.Header.Length + " bytes, " + n.Format + ", " + n.Width + "x" + n.Height + ", " + n.Mips + " levels)");
                            if (!same) Fail(name + "/" + kv.Key + " differs in size or header");
                        }
                        else if (kv.Key == "E245_J1_LHD.gltf")
                        {
                            var o = painter.Model;
                            var n = GltfModel.Load(Path.Combine(dir, kv.Key));
                            bool sameNames = o.Meshes.Select(m => m.Name + "/" + m.Material).SequenceEqual(n.Meshes.Select(m => m.Name + "/" + m.Material));
                            var keysO = string.Join(",", o.Root.Keys.OrderBy(k => k));
                            var keysN = string.Join(",", n.Root.Keys.OrderBy(k => k));
                            int verts = n.Meshes.Sum(m => m.VertexCount), tris = n.Meshes.Sum(m => m.Idx.Length / 3);
                            double[] mn = { 1e9, 1e9, 1e9 }, mx = { -1e9, -1e9, -1e9 };
                            foreach (var m in n.Meshes.Where(m => m.Material != "shadow_1"))
                                for (int i = 0; i < m.Pos.Length; i++) { mn[i % 3] = Math.Min(mn[i % 3], m.Pos[i]); mx[i % 3] = Math.Max(mx[i % 3], m.Pos[i]); }
                            Say("  " + kv.Key + ": " + kv.Value.Length + " bytes, " + n.Meshes.Count + " meshes (car's " + o.Meshes.Count + "), names and materials " + (sameNames ? "identical" : "DIFFERENT") +
                                ", top-level parts " + (keysO == keysN ? "identical" : "DIFFERENT") + ", " + verts + " vertices, " + tris + " triangles; mesh 0: " + n.Meshes[0].VertexCount +
                                " vertices; bounds x " + mn[0].ToString("0") + ".." + mx[0].ToString("0") + ", y " + mn[1].ToString("0") + ".." + mx[1].ToString("0") + ", z " + mn[2].ToString("0") + ".." + mx[2].ToString("0"));
                            if (!sameNames || keysO != keysN || n.Meshes.Count != o.Meshes.Count) Fail(name + "/gltf structure differs");
                            if (n.Meshes.Any(m => m.VertexCount > 65535 || m.Idx.Any(ix => ix >= m.VertexCount))) Fail(name + "/gltf index out of range");
                            if (mn[0] < -95 || mx[0] > 95 || mn[1] < -1 || mx[1] > 167.5 || mn[2] < -191 || mx[2] > 271) Fail(name + "/gltf outside the car's bounds");
                            if (n.Meshes.SelectMany(m => m.Pos.Concat(m.Nrm).Concat(m.Uv)).Any(f => float.IsNaN(f) || float.IsInfinity(f))) Fail(name + "/gltf has NaN");
                        }
                        else if (kv.Key.EndsWith(".png"))
                        {
                            int w, h;
                            Img.ReadRgba(Path.Combine(dir, kv.Key), out w, out h);
                            string o = kv.Key == "carmodel.png" ? orig : null;
                            if (o != null)
                            {
                                int ow, oh; Img.ReadRgba(o, out ow, out oh);
                                Say("  " + kv.Key + ": " + w + "x" + h + " (car's " + ow + "x" + oh + ")");
                                if (ow != w || oh != h) Fail(name + "/" + kv.Key + " size differs");
                            }
                            else Say("  " + kv.Key + ": " + w + "x" + h);
                        }
                    }
                    if (look.Sleigh)
                    {
                        File.WriteAllBytes(Path.Combine(outDir, "sleigh-sheet.png"), lf.Files["carmodel.png"]);
                        CarLookSleigh.SavePreviews(lf, outDir);
                        Say("  sleigh: " + CarLookSleigh.Stats());
                    }
                }
                // A look on the original grey with no style is the car as it is: no files.
                if (painter.Make(new Look()).Files.Count != 0) Fail("the original look makes files");
                // The atlas of a plain original look equals the car's (identity).
                var same0 = painter.PaintAtlas("none", null).SequenceEqual(painter.Atlas.Level0);
                Say("original grey, plain: atlas " + (same0 ? "identical to the car's" : "DIFFERENT"));
                if (!same0) Fail("original atlas not identical");
                // Reading the gear from Carkit's status (the answer of `am broadcast ... debug.STATUS`).
                foreach (var (output, want) in new[]
                {
                    ("Broadcasting: Intent { act=dev.ex5.carkit.debug.STATUS flg=0x400000 cmp=dev.ex5.carkit/.core.DebugReceiver }\nBroadcast completed: result=0, data=\"{\"service\":true,\"version\":\"0.5.1\",\"aa\":{\"on\":true,\"state\":\"off\",\"gear\":\"P\"},\"ha\":{\"gear\":\"D\"}}\"", "P"),
                    ("Broadcast completed: result=0, data=\"{\"service\":true,\"aa\":{\"gear\":\"D\"}}\"", "D"),
                    ("Broadcast completed: result=0, data=\"{\"service\":true,\"aa\":{\"gear\":\"\"}}\"", ""),
                    ("Broadcast completed: result=0, data=\"{\"service\":false}\"", ""),
                    ("Broadcast completed: result=0", ""),
                    ("Broadcast completed: result=0, data=\"{\"service\":true,\"version\":\"0.4.0\"}\"", ""),
                })
                {
                    var g = CarLookCar.ParseGear(output);
                    Say("gear from Carkit's status: " + (g.Known ? g.Gear : "not known (" + g.Why + ")") + (g.Gear == want ? "" : "  <- expected " + want));
                    if (g.Gear != want) Fail("gear parse");
                }
                Say("the script run on the car (look.sh):\n" + CarLookCar.Script());
            }
            catch (Exception ex) { Fail(ex.ToString()); }
            return Done(outDir, report, ok);
        }

        private static int Done(string outDir, StringBuilder report, bool ok)
        {
            report.AppendLine(ok ? "RESULT ok" : "RESULT FAILED");
            try { Directory.CreateDirectory(outDir); File.WriteAllText(Path.Combine(outDir, "report.txt"), report.ToString()); } catch { }
            return ok ? 0 : 1;
        }

        public static int Car(string[] a)
        {
            var outFile = Path.Combine(Config.Dir, "carlook-test.txt");
            string said;
            int code = 0;
            try
            {
                if (!AppInfo.IsTest) throw new UserError("--carlook-car runs in a test copy only (CARSTICK_INSTANCE).");
                if (a.Length < 2) throw new UserError("usage: --carlook-car SERIAL gear|status|apply LOOK [assume-p]|original [assume-p]");
                Phone.StartServer();
                var p = Phone.Describe(a[0]) ?? throw new UserError("no device " + a[0]);
                bool assume = a.Contains("assume-p");
                switch (a[1])
                {
                    case "gear": { var g = CarLookCar.Gear(p); said = "gear=" + g.Gear + " why=" + g.Why; break; }
                    case "status": said = "mounted=" + string.Join(",", CarLookCar.Mounted(p)); break;
                    case "apply":
                        {
                            var look = Look.Parse(a[2]);
                            var g = CarLookCar.Gear(p);
                            if (g.Known && !g.InP) throw new UserError("refused: gear " + g.Gear);
                            if (!g.Known && !assume) throw new UserError("refused: the gear is not known (" + g.Why + ") and P was not confirmed");
                            var painter = CarLookPainter.Get(out var problem) ?? throw new UserError(problem);
                            var dir = CarLookCar.Save(painter.Make(look));
                            said = CarLookCar.Apply(p, dir, assume, m => Log.Write("car look test: " + m.Replace("\n", " ")));
                            break;
                        }
                    case "original":
                        {
                            var g = CarLookCar.Gear(p);
                            if (g.Known && !g.InP) throw new UserError("refused: gear " + g.Gear);
                            if (!g.Known && !assume) throw new UserError("refused: the gear is not known (" + g.Why + ") and P was not confirmed");
                            said = CarLookCar.Original(p, assume, m => Log.Write("car look test: " + m.Replace("\n", " ")));
                            break;
                        }
                    default: throw new UserError("unknown action " + a[1]);
                }
            }
            catch (Exception ex) { said = "ERROR " + (ex is UserError ? ex.Message : ex.ToString()); code = 1; }
            finally { try { Phone.StopServer(); } catch { } }
            Log.Write("car look test: " + said);
            try { File.WriteAllText(outFile, said); } catch { }
            return code;
        }
    }
}
