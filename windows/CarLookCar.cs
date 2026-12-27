using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Carstick
{
    /// <summary>
    /// Car look on the car: the new files go to /data/local/tmp/avmlook/ and are bind-mounted (as
    /// root, in init's mount namespace) over the parking view's own files in /vendor, which is
    /// never written. Then the parking view's service (geely_aps, /vendor/bin/main_board) is
    /// restarted so that it reads them: that restarts the parking cameras' system, so it only
    /// happens with the car in P. Bind mounts are gone when the head unit restarts: the car is
    /// then back to its own look by itself. Every command sent is written to carstick.log.
    /// </summary>
    internal static class CarLookCar
    {
        public const string Su = "/system/xbin/su 0";
        public const string CarDir = "/data/local/tmp/avmlook";

        /// <summary>The parking view's resource folder (a test copy may point elsewhere: CARSTICK_TEST_CARLOOK_IMAGE).</summary>
        public static string ImageDir => Test("CARSTICK_TEST_CARLOOK_IMAGE") ?? "/vendor/geely_aps/avm_resource/image";
        /// <summary>The service restarted (a test copy: CARSTICK_TEST_CARLOOK_SERVICE; "-" restarts nothing).</summary>
        public static string Service => Test("CARSTICK_TEST_CARLOOK_SERVICE") ?? "geely_aps";
        public static string ModelDir => ImageDir + "/carmodel3d/junlian/E245_J1_LHD/animation3d/models/Geely/main";

        private static string Test(string name)
        {
            if (!AppInfo.IsTest) return null;
            var v = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrEmpty(v) ? null : v;
        }

        /// <summary>Every file Car look may replace: its name in CarDir, and the file of the car it goes over.</summary>
        public static IEnumerable<(string name, string target)> Targets => new[]
        {
            ("J1_complete0812.png.pvr", ModelDir + "/J1_complete0812.png.pvr"),
            ("J1_complete0812.png", ModelDir + "/J1_complete0812.png"),
            ("Banjin3_albedometal.png.pvr", ModelDir + "/Banjin3_albedometal.png.pvr"),
            ("Banjin3_albedometal.png", ModelDir + "/Banjin3_albedometal.png"),
            ("E245_J1_LHD.gltf", ModelDir + "/E245_J1_LHD.gltf"),
            ("0617_metalness_0617_roughness_J1_ao0813.png.pvr", ModelDir + "/0617_metalness_0617_roughness_J1_ao0813.png.pvr"),
            ("test11_normal.exr.pvr", ModelDir + "/test11_normal.exr.pvr"),
            ("carmodel.png", ImageDir + "/carmodel2d/carmodel.png"),
        };

        /// <summary>Where each original Car look reads is on the car (for "Read from the car").</summary>
        public static string OriginalPath(string name) =>
            name.StartsWith("carmodel.", StringComparison.Ordinal) ? ImageDir + "/carmodel2d/" + name : ModelDir + "/" + name;

        private static string Tail(string s)
        {
            s = (s ?? "").Trim();
            return s.Length > 1200 ? "..." + s.Substring(s.Length - 1200) : s;
        }

        /// <summary>One shell command on the car, written to the log with its answer.</summary>
        private static RunResult Sh(Phone p, string cmd, int timeoutMs = 60000)
        {
            Log.Write("car look: $ " + cmd);
            var r = p.Shell(cmd, timeoutMs);
            Log.Write("car look: -> (exit " + r.Exit + ") " + Tail(r.All).Replace("\n", " | "));
            return r;
        }

        private static RunResult AdbLogged(Phone p, string args, int timeoutMs)
        {
            Log.Write("car look: $ adb " + args);
            var r = Phone.Adb("-s " + Tools.Q(p.Serial) + " " + args, timeoutMs);
            Log.Write("car look: -> (exit " + r.Exit + ") " + Tail(r.All).Replace("\n", " | "));
            return r;
        }

        // ------------------------------------------------------------ the gear

        public sealed class GearReading
        {
            /// <summary>"P", "R", "N", "D", or "" when not known.</summary>
            public string Gear = "";
            public string Why = "";
            public bool InP => Gear == "P";
            public bool Known => Gear != "";
        }

        /// <summary>
        /// The gear, as Carkit (our app on the car) reads it from the car's vehicle service: its
        /// status over ADB, the same that `am broadcast ... debug.STATUS` gives (the "aa" block's
        /// "gear"). Not known when Carkit is not on the car, is not running, or has not had a gear
        /// from the car yet.
        /// </summary>
        public static GearReading Gear(Phone p)
        {
            var r = Sh(p, "am broadcast --user " + p.User + " -n dev.ex5.carkit/.core.DebugReceiver -a dev.ex5.carkit.debug.STATUS", 20000);
            var g = ParseGear(r.Out);
            Log.Write("car look: gear " + (g.Known ? g.Gear : "not known: " + g.Why));
            return g;
        }

        /// <summary>The gear in the answer to Carkit's STATUS broadcast ("Broadcast completed: result=0, data="{...}"").</summary>
        public static GearReading ParseGear(string output)
        {
            var g = new GearReading();
            var m = Regex.Match(output ?? "", "data=\"(.*)\"\\s*$", RegexOptions.Singleline);
            if (!m.Success) { g.Why = "Carkit did not answer (is it on the car?)"; return g; }
            try
            {
                var o = GltfModel.Json().DeserializeObject(m.Groups[1].Value) as Dictionary<string, object>;
                if (o == null || !(o.TryGetValue("service", out var svc) && svc is bool on && on)) { g.Why = "Carkit's service is not running"; return g; }
                if (!(o.TryGetValue("aa", out var aaObj) && aaObj is Dictionary<string, object> aa) || !aa.TryGetValue("gear", out var gv)) { g.Why = "this Carkit does not report the gear"; return g; }
                var gear = (gv ?? "").ToString().Trim().ToUpperInvariant();
                if (gear == "P" || gear == "R" || gear == "N" || gear == "D") g.Gear = gear;
                else g.Why = "Carkit has not had the gear from the car yet";
            }
            catch (Exception ex) { g.Why = "Carkit's status could not be read (" + ex.Message + ")"; }
            return g;
        }

        // ------------------------------------------------------------ the script on the car

        /// <summary>
        /// The script run as root: "unmount" takes every Car look mount away (each as often as it
        /// was stacked); "mount" then bind-mounts each file present in CarDir over its target.
        /// "status" lists what is mounted. Mounts are checked in init's own table (/proc/1/mounts).
        /// </summary>
        public static string Script()
        {
            var sb = new StringBuilder();
            sb.Append("#!/system/bin/sh\n");
            sb.Append("# Written by Carstick (Car look). Bind mounts over the parking view's files; /vendor itself is not written.\n");
            sb.Append("D=" + CarDir + "\n");
            sb.Append("T=\"" + string.Join(" ", Targets.Select(t => t.name + ":" + t.target)) + "\"\n");
            sb.Append("mounted() { grep -F -q \" $1 \" /proc/1/mounts; }\n");
            sb.Append("case \"$1\" in status) for e in $T; do t=${e#*:}; mounted $t && echo \"is-mounted $t\"; done; echo look-done; exit 0;; esac\n");
            sb.Append("for e in $T; do t=${e#*:}; n=0; while mounted $t && [ $n -lt 10 ]; do umount $t || break; n=$((n+1)); done; " +
                      "[ $n -gt 0 ] && echo \"unmounted $t ($n)\"; mounted $t && echo \"still-mounted $t\"; done\n");
            sb.Append("if [ \"$1\" = mount ]; then\n");
            sb.Append("  for e in $T; do f=$D/${e%%:*}; t=${e#*:}; [ -f $f ] || continue; [ -f $t ] || { echo \"no-target $t\"; continue; }\n");
            sb.Append("    chmod 644 $f; if mount -o bind $f $t && mounted $t; then echo \"mounted $t\"; else echo \"mount-failed $t\"; fi\n");
            sb.Append("  done\n");
            sb.Append("fi\n");
            sb.Append("echo look-done\n");
            return sb.ToString();
        }

        private static void PushScript(Phone p, string localDir)
        {
            Directory.CreateDirectory(localDir);
            var path = Path.Combine(localDir, "look.sh");
            File.WriteAllText(path, Script(), new UTF8Encoding(false));
            Log.Write("car look: look.sh is:\n" + Script());
            var r = AdbLogged(p, "push " + Tools.Q(path) + " " + CarDir + "/look.sh", 60000);
            if (!r.Ok) throw new UserError("The script could not be copied to the car.\n\n" + Tail(r.All));
        }

        private static RunResult RunScript(Phone p, string mode) =>
            Sh(p, Su + " sh " + CarDir + "/look.sh " + mode, 60000);

        /// <summary>The car's files Car look has a mount over now.</summary>
        public static List<string> Mounted(Phone p)
        {
            var r = Sh(p, Su + " sh -c 'grep -F /geely_aps/ /proc/1/mounts; grep -F " + ImageDir + "/ /proc/1/mounts'", 20000);
            var targets = Targets.Select(t => t.target).ToList();
            return r.Out.Split('\n').Select(l => l.Trim().Split(' ')).Where(f => f.Length > 1).Select(f => f[1]).Where(targets.Contains).Distinct().ToList();
        }

        /// <summary>Whether root works on the car (the debug su of its build).</summary>
        private static void CheckRoot(Phone p)
        {
            var r = Sh(p, Su + " id", 20000);
            if (!r.Out.Contains("uid=0")) throw new UserError("Car look needs root on the car (" + Su + "), and it did not answer as root.\n\n" + Tail(r.All));
        }

        // ------------------------------------------------------------ apply, original

        /// <summary>
        /// Puts a look on the car: the files of <paramref name="localDir"/> (by their names in
        /// Targets) are copied, earlier mounts taken away, the new ones made; then, only when the
        /// gear is still P (or the user said so: <paramref name="assumeP"/>), the service restarts.
        /// </summary>
        /// <returns>What happened, in one sentence for the window.</returns>
        public static string Apply(Phone p, string localDir, bool assumeP, Action<string> log, Func<bool> cancelled = null)
        {
            var names = Targets.Select(t => t.name).Where(n => File.Exists(Path.Combine(localDir, n))).ToList();
            if (names.Count == 0) throw new UserError("There are no files to put on the car.");
            log("Checking root on the car...");
            CheckRoot(p);
            // Unmount first: copying over a file that is mounted would change what the renderer has.
            log("Taking earlier looks off...");
            var mk = Sh(p, "mkdir -p " + CarDir + " && chmod 755 " + CarDir + " && echo ok", 20000);
            if (!mk.Out.Contains("ok")) throw new UserError("The folder " + CarDir + " could not be made on the car.\n\n" + Tail(mk.All));
            PushScript(p, localDir);
            var un = RunScript(p, "unmount");
            if (!un.Out.Contains("look-done") || un.Out.Contains("still-mounted")) throw new UserError("An earlier look could not be taken off.\n\n" + Tail(un.All));
            Sh(p, "cd " + CarDir + " && rm -f " + string.Join(" ", Targets.Select(t => t.name)), 20000);
            long total = names.Sum(n => new FileInfo(Path.Combine(localDir, n)).Length);
            int i = 0;
            foreach (var n in names)
            {
                if (cancelled != null && cancelled()) throw new OperationCanceledException();
                i++;
                log("Copying the look to the car (" + i + "/" + names.Count + ", " + (total / 1024 / 1024) + " MB in all)...\nOver Wi-Fi this takes a minute or two.");
                var r = AdbLogged(p, "push " + Tools.Q(Path.Combine(localDir, n)) + " " + CarDir + "/" + n, 10 * 60 * 1000);
                if (!r.Ok) throw new UserError(n + " could not be copied to the car.\n\n" + Tail(r.All));
            }
            // Check what arrived, byte for byte (by size and MD5).
            var sums = Sh(p, "cd " + CarDir + " && md5sum " + string.Join(" ", names), 120000);
            foreach (var n in names)
            {
                string want;
                using (var md5 = System.Security.Cryptography.MD5.Create())
                using (var f = File.OpenRead(Path.Combine(localDir, n)))
                    want = BitConverter.ToString(md5.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
                if (!Regex.IsMatch(sums.Out, "(?m)^" + want + "\\s+\\*?" + Regex.Escape(n) + "\\s*$"))
                    throw new UserError(n + " did not arrive intact on the car (its checksum differs). Nothing was changed.\n\n" + Tail(sums.All));
            }
            log("Putting the look in place...");
            var mo = RunScript(p, "mount");
            int ok = Regex.Matches(mo.Out, "(?m)^mounted ").Count;
            if (ok != names.Count)
            {
                RunScript(p, "unmount");
                throw new UserError("The look could not be put in place (" + ok + " of " + names.Count + " files): it was taken off again.\n\n" + Tail(mo.All));
            }
            return Restart(p, assumeP, log, "The look is in place");
        }

        /// <summary>"Original": every Car look mount away, the copies deleted, then the restart (in P).</summary>
        public static string Original(Phone p, bool assumeP, Action<string> log)
        {
            log("Checking root on the car...");
            CheckRoot(p);
            log("Taking the look off...");
            var mk = Sh(p, "mkdir -p " + CarDir + " && echo ok", 20000);
            if (!mk.Out.Contains("ok")) throw new UserError("The folder " + CarDir + " could not be made on the car.\n\n" + Tail(mk.All));
            PushScript(p, Path.Combine(Config.Dir, "carlook"));
            var un = RunScript(p, "unmount");
            if (!un.Out.Contains("look-done") || un.Out.Contains("still-mounted")) throw new UserError("The look could not be taken off.\n\n" + Tail(un.All));
            bool hadAny = un.Out.Contains("unmounted ");
            Sh(p, "rm -rf " + CarDir, 20000);
            if (!hadAny) return "The car already had its own look: nothing was mounted. (If the parking view still shows another look, it comes back to its own when the car restarts.)";
            return Restart(p, assumeP, log, "The look is off");
        }

        /// <summary>Restarts the parking view's service, only in P; checks it is back and sees the mounts.</summary>
        private static string Restart(Phone p, bool assumeP, Action<string> log, string done)
        {
            if (Service == "-") return done + " (test copy: the service was not restarted).";
            log("Checking the gear before restarting the parking view...");
            var g = Gear(p);
            if (g.Known && !g.InP)
                return done + ", but the parking view was NOT restarted: the car is in " + g.Gear + ". It shows the new look after its next restart; " +
                    "apply again with the car in P to restart it now.";
            if (!g.Known && !assumeP)
                return done + ", but the parking view was NOT restarted: the gear is not known (" + g.Why + ").";
            log("Restarting the parking view...");
            var r = Sh(p, Su + " sh -c \"stop " + Service + "; sleep 1; start " + Service + "\"", 30000);
            string state = "";
            for (int i = 0; i < 20; i++)
            {
                Thread.Sleep(500);
                state = Sh(p, "getprop init.svc." + Service, 10000).Out.Trim();
                if (state == "running") break;
            }
            if (state != "running")
                throw new UserError("The parking view's service (" + Service + ") is not running again after the restart (" + (state == "" ? "no state" : state) + ").\n\n" +
                    "Try \"Back to original\". Restarting the car always brings its own look back.");
            // mountinfo shows each mount's source path inside its file system: /local/tmp/avmlook/...
            var seen = Sh(p, Su + " sh -c 'p=$(pidof main_board); [ -n \"$p\" ] && grep -c -F avmlook /proc/$p/mountinfo'", 15000).Out.Trim();
            Log.Write("car look: main_board sees " + (seen == "" ? "?" : seen) + " look mount(s)");
            return done + " and the parking view was restarted" + (g.Known ? " (the car is in P)" : " (you said the car is in P)") + ".";
        }

        /// <summary>
        /// Copies the car's own files Car look starts from into Carstick's folder. Refused while a
        /// look is mounted: the car would then hand out Car look's files, not its own.
        /// </summary>
        public static void PullOriginals(Phone p, Action<string> log)
        {
            CheckRoot(p);
            var mounted = Mounted(p);
            if (mounted.Count > 0)
                throw new UserError("A look is on the car now, so it would hand out that look's files rather than its own. Use \"Back to original\" first.");
            var tmp = CarLookOriginals.CacheDir + ".new";
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            int i = 0;
            foreach (var n in CarLookOriginals.Names)
            {
                i++;
                log("Reading the car's own files (" + i + "/" + CarLookOriginals.Names.Length + ")...");
                var r = AdbLogged(p, "pull " + OriginalPath(n) + " " + Tools.Q(Path.Combine(tmp, n)), 10 * 60 * 1000);
                if (!r.Ok || !File.Exists(Path.Combine(tmp, n))) throw new UserError(n + " could not be read from the car.\n\n" + Tail(r.All));
            }
            var problem = CarLookOriginals.Problem(tmp);
            if (problem != null) throw new UserError("The car's files are not the ones Car look was made for: " + problem + ".");
            CarLookOriginals.Install(tmp);
            Log.Write("car look: originals read from the car");
        }

        // ------------------------------------------------------------ the files of a look, on disk

        /// <summary>Writes a look's files into the out folder (emptied first); returns the folder.</summary>
        public static string Save(LookFiles lf)
        {
            var dir = CarLook.OutDir;
            Directory.CreateDirectory(dir);
            foreach (var f in Directory.GetFiles(dir)) File.Delete(f);
            foreach (var kv in lf.Files) File.WriteAllBytes(Path.Combine(dir, kv.Key), kv.Value);
            File.WriteAllText(Path.Combine(dir, "look.txt"), lf.Look.Key + "\r\n");
            return dir;
        }
    }

    /// <summary>
    /// "Re-apply automatically": off by default. When on, the look last applied is put back the
    /// next time Carstick is connected to the car and finds it without that look (a head-unit
    /// restart took the mounts away), but only when Carkit reports P. Tried once per head-unit
    /// boot; while the car is not in P, asked again every minute while connected.
    /// </summary>
    internal static class CarLookAuto
    {
        private static TrayApp _tray;
        private static System.Threading.Timer _retry;
        private static int _running;
        private static string _doneBoot;

        /// <summary>Raised (on a worker thread) when an automatic re-apply ended, with what happened.</summary>
        public static event Action<string> Applied;

        public static void Attach(TrayApp tray)
        {
            if (_tray != null) return;
            _tray = tray;
            tray.CarChanged += () => { if (_tray.Car != null) Soon(TimeSpan.FromSeconds(5)); };
        }

        private static void Soon(TimeSpan due)
        {
            if (_retry == null) _retry = new System.Threading.Timer(_ => Task.Run(Check), null, Timeout.Infinite, Timeout.Infinite);
            _retry.Change(due, Timeout.InfiniteTimeSpan);
        }

        private static void Check()
        {
            if (Interlocked.Exchange(ref _running, 1) == 1) return;
            bool again = false;
            try
            {
                var s = CarLook.Settings.Load();
                var p = _tray?.Car;
                if (!s.Auto || p == null || string.IsNullOrEmpty(s.Applied)) return;
                var look = Look.Parse(s.Applied);
                if (look.IsOriginal || StoreForm.Working || CarLookForm.Busy) { again = p != null && !look.IsOriginal; return; }
                var boot = p.Shell("cat /proc/sys/kernel/random/boot_id", 10000).Out.Trim();
                if (boot == "" || boot == _doneBoot) return;
                if (CarLookCar.Mounted(p).Count > 0) { _doneBoot = boot; return; }
                var g = CarLookCar.Gear(p);
                if (!g.InP)
                {
                    Log.Write("car look: re-apply waits for P (" + (g.Known ? "the car is in " + g.Gear : g.Why) + ")");
                    again = true;
                    return;
                }
                _doneBoot = boot; // once per boot, whatever happens next
                var painter = CarLookPainter.Get(out var problem);
                if (painter == null) { Log.Write("car look: re-apply not possible: " + problem); return; }
                Log.Write("car look: re-applying " + look.Describe());
                var dir = CarLookCar.Save(painter.Make(look));
                var said = CarLookCar.Apply(p, dir, false, m => { });
                Log.Write("car look: re-applied: " + said);
                Applied?.Invoke(said);
            }
            catch (Exception ex) { Log.Write("car look: re-apply failed: " + (ex is UserError ? ex.Message : ex.ToString())); }
            finally
            {
                Volatile.Write(ref _running, 0);
                if (again && _tray?.Car != null) Soon(TimeSpan.FromMinutes(1));
            }
        }
    }
}
