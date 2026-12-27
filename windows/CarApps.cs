using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Carstick
{
    /// <summary>A package on the car, for the Android user in the foreground.</summary>
    internal sealed class InstalledApp
    {
        public string Package = "", VersionName = "";
        public long VersionCode;
        /// <summary>Installed by someone (not part of the car's software): it can be uninstalled.</summary>
        public bool ThirdParty;
        /// <summary>
        /// Part of the car's software, with a copy that someone installed over it. Uninstalling
        /// removes that copy: the car's own one is in its system and comes back.
        /// </summary>
        public bool OverCarsOwn;
        /// <summary>Someone put it there, so it can be uninstalled. False for the car's own software as it came.</summary>
        public bool Added => ThirdParty || OverCarsOwn;
    }

    /// <summary>What is on the car, and installing and uninstalling there, all through adb.</summary>
    internal static class CarApps
    {
        /// <summary>
        /// Every package of the foreground user with its version code, by package name; the
        /// third-party ones also get their version name (one more question each, asked on the car
        /// in the same round trip). The car's own apps that have a copy installed over them are
        /// told apart by where their file is: under /data, where the car's own software never is.
        /// </summary>
        public static Dictionary<string, InstalledApp> List(Phone p, IEnumerable<string> alsoNameFor = null)
        {
            string u = p.User.ToString();
            // "ok" only when both lists were read: a package manager that is not answering must
            // never look like a car with no apps.
            var script =
                "a=$(pm list packages --show-versioncode --user " + u + ") && t=$(pm list packages -3 --user " + u + ") || { echo failed; exit 1; }; " +
                "echo ok; echo \"$a\"; echo ---; echo \"$t\" | while read l; do q=${l#package:}; [ -n \"$q\" ] && " +
                "echo \"third:$q versionName:$(dumpsys package $q | grep -m 1 versionName= | sed 's/.*versionName=//')\"; done; echo ---; " +
                "pm list packages -s -f --user " + u + " | sed -n 's#^package:/data/.*=\\([A-Za-z0-9._]*\\)$#over:\\1#p'";
            var also = (alsoNameFor ?? new string[0]).Where(SafeName).Distinct().ToList();
            if (also.Count > 0)
                script += "; for q in " + string.Join(" ", also) + "; do echo \"name:$q versionName:$(dumpsys package $q | grep -m 1 versionName= | sed 's/.*versionName=//')\"; done";
            var r = p.Shell(script, 90000);
            var lines = r.Out.Split('\n').Select(l => l.Trim()).ToList();
            if (lines.Count == 0 || lines[0] != "ok")
                throw new UserError("The car did not list its apps.\n\n" + Tail(r.All));
            var map = new Dictionary<string, InstalledApp>();
            foreach (var l in lines)
            {
                var m = Regex.Match(l, @"^package:(\S+) versionCode:(\d+)");
                if (m.Success) map[m.Groups[1].Value] = new InstalledApp { Package = m.Groups[1].Value, VersionCode = long.Parse(m.Groups[2].Value) };
            }
            foreach (var l in lines)
            {
                var m = Regex.Match(l, @"^(third|name):(\S+) versionName:(.*)$");
                if (!m.Success || !map.TryGetValue(m.Groups[2].Value, out var app)) continue;
                if (m.Groups[1].Value == "third") app.ThirdParty = true;
                if (m.Groups[3].Value.Trim() != "") app.VersionName = m.Groups[3].Value.Trim();
            }
            foreach (var l in lines)
            {
                var m = Regex.Match(l, @"^over:(\S+)$");
                if (m.Success && map.TryGetValue(m.Groups[1].Value, out var app) && !app.ThirdParty) app.OverCarsOwn = true;
            }
            return map;
        }

        private static bool SafeName(string package) => Regex.IsMatch(package ?? "", @"^[A-Za-z0-9._]+$");

        /// <summary>
        /// Installs one app (one APK, or the APKs of a split app together) for the foreground user.
        /// Replaces an older copy and keeps its data (-r). Throws a UserError that says what the
        /// car answered, in plain words, when it refuses.
        /// </summary>
        /// <param name="grant">-g: every runtime permission the app declares is granted at once.</param>
        /// <param name="downgrade">-d: an older version may replace a newer one (debuggable builds only).</param>
        public static void Install(Phone p, IList<string> files, string name, bool grant, bool downgrade, bool verifierOff, Action<string> log)
        {
            long bytes = files.Sum(f => new FileInfo(f).Length);
            string size = bytes >= 1024 * 1024 ? (bytes / 1024 / 1024) + " MB" : Math.Max(1, bytes / 1024) + " KB";
            string va = null, vp = null;
            if (verifierOff)
            {
                // As the USB apply stick does: off for this install only, then back to what it was.
                va = Setting(p, "verifier_verify_adb_installs");
                vp = Setting(p, "package_verifier_enable");
                if (va == null || vp == null) throw new UserError("The car's package verifier settings could not be read. Nothing was installed.");
                p.Shell("settings put global verifier_verify_adb_installs 0; settings put global package_verifier_enable 0", 20000);
            }
            RunResult r;
            try
            {
                log("Installing " + name + " (" + size + ")...\nOver Wi-Fi a large app takes a few minutes. Nothing shows on the car until it is done.");
                var args = "-s " + Tools.Q(p.Serial) + (files.Count > 1 ? " install-multiple" : " install") + " -r" +
                    (grant ? " -g" : "") + (downgrade ? " -d" : "") + " --user " + p.User + " " + string.Join(" ", files.Select(Tools.Q));
                r = Phone.Adb(args, 30 * 60 * 1000);
                Log.Write("install " + name + " (" + string.Join(", ", files.Select(Path.GetFileName)) + (grant ? ", -g" : "") + (downgrade ? ", -d" : "") + "): " + Tail(r.All));
            }
            finally
            {
                if (verifierOff)
                {
                    var back = p.Shell(Restore("verifier_verify_adb_installs", va) + "; " + Restore("package_verifier_enable", vp) + "; echo restored", 20000);
                    if (!back.Out.Contains("restored"))
                        Log.Write("VERIFIER SETTINGS NOT RESTORED (wanted verifier_verify_adb_installs=" + va + ", package_verifier_enable=" + vp + "): " + back.All);
                }
            }
            if (Regex.IsMatch(r.All, @"(^|\n)\s*Success\s*($|\r|\n)")) return;
            throw new UserError(name + " was not installed.\n\n" + Explain(r.All, p));
        }

        /// <summary>A global setting's value, "null" when the key is not set, or null when the car did not answer.</summary>
        private static string Setting(Phone p, string key)
        {
            var r = p.Shell("echo v=$(settings get global " + key + ")", 15000);
            var m = Regex.Match(r.Out, @"v=(\S*)");
            return m.Success && m.Groups[1].Value != "" ? m.Groups[1].Value : null;
        }

        private static string Restore(string key, string value) =>
            value == "null" || !Regex.IsMatch(value, @"^[0-9]+$") ? "settings delete global " + key : "settings put global " + key + " " + value;

        /// <summary>Where the values of the car's settings are kept, as they were before an app's set-up changed them.</summary>
        private static string BeforeFile(string package, int user) => "/data/local/tmp/carstick/" + package + ".u" + user + ".before";

        /// <summary>
        /// The catalogue's "afterInstall" commands, run in order once the app is on the car. Before
        /// the first of them, each setting they change is written down on the car as it is now
        /// (once: a later update does not overwrite it), so that Restore can put it back when the
        /// app is uninstalled. Stops at the first command the car refuses.
        /// </summary>
        public static void SetUp(Phone p, CatalogApp a, Action<string> log)
        {
            if (a.AfterInstall.Count == 0) return;
            if (!SafeName(a.Package)) throw new UserError("Not a package name: " + a.Package);
            log("Setting up " + a.Name + " on the car...");
            string u = p.User.ToString(), file = BeforeFile(a.Package, p.User);
            var keys = a.AfterInstall.Select(c => AppLibrary.SettingStep.Match(c)).Where(m => m.Success)
                .Select(m => m.Groups[1].Value + " " + m.Groups[2].Value).Distinct().ToList();
            if (keys.Count > 0)
            {
                // A value that cannot be read is never written down as "nothing": the note is all or nothing.
                var script = "mkdir -p /data/local/tmp/carstick || exit 1; if [ ! -s " + file + " ]; then : > " + file + ".new || exit 1; " +
                    "for k in " + string.Join(" ", keys.Select(k => "\"" + k + "\"")) + "; do v=$(settings --user " + u + " get $k) || exit 1; " +
                    "echo \"$k $v\" >> " + file + ".new; done; mv " + file + ".new " + file + " || exit 1; fi; echo kept-before; cat " + file;
                var r = p.Shell(script, 30000);
                Log.Write("set-up " + a.Package + ": settings before: " + Tail(r.All).Replace("\n", " | "));
                if (!r.Out.Contains("kept-before"))
                    throw new UserError(a.Name + " is installed, but it was not set up: the car's settings could not be written down first, so nothing was changed.\n\n" +
                        "Use \"Install again\" in the app's details to try again.\n\n" + Tail(r.All));
            }
            RunSteps(p, a.AfterInstall, a.Name + " is installed, but its set-up stopped part-way. Use \"Install again\" in the app's details to run it again.");
        }

        /// <summary>The catalogue's "beforeUninstall" commands. Nothing is uninstalled when one of them is refused.</summary>
        public static void TearDown(Phone p, CatalogApp a, Action<string> log)
        {
            if (a.BeforeUninstall.Count == 0) return;
            log("Undoing the set-up of " + a.Name + "...");
            RunSteps(p, a.BeforeUninstall, a.Name + " was not uninstalled: a step that comes first was refused by the car.");
        }

        /// <summary>
        /// After the uninstall: every setting written down by SetUp goes back to the value it had
        /// (or is deleted again, when it did not exist), and the note is removed. The values are
        /// read and put back on the car itself, so whatever they hold never passes through a command line here.
        /// </summary>
        public static void Restore(Phone p, CatalogApp a, Action<string> log)
        {
            if (a.AfterInstall.Count == 0 || !SafeName(a.Package)) return;
            string u = p.User.ToString(), file = BeforeFile(a.Package, p.User);
            var script = "[ -s " + file + " ] || { echo nothing-kept; exit 0; }; bad=0; while read -r t k v; do " +
                "case \"$t\" in secure|system|global) ;; *) continue;; esac; " +
                "if [ \"$v\" = null ] || [ -z \"$v\" ]; then settings --user " + u + " delete \"$t\" \"$k\" >/dev/null || bad=1; " +
                "else settings --user " + u + " put \"$t\" \"$k\" \"$v\" || bad=1; fi; echo \"back: $t $k = $v\"; done < " + file +
                "; [ $bad = 0 ] && rm -f " + file + " && echo all-restored";
            var r = p.Shell(script, 30000);
            Log.Write("restore " + a.Package + ": " + Tail(r.All).Replace("\n", " | "));
            if (r.Out.Contains("nothing-kept") || r.Out.Contains("all-restored")) return;
            throw new UserError(a.Name + " was uninstalled, but the car's settings it had changed could not all be put back.\n\n" + Tail(r.All));
        }

        private static void RunSteps(Phone p, IEnumerable<string> steps, string failed)
        {
            foreach (var step in steps)
            {
                var cmd = step.Replace("{user}", p.User.ToString());
                var r = p.Shell(cmd + "; echo rc=$?", 30000);
                Log.Write("step: " + cmd + " -> " + Tail(r.All).Replace("\n", " | "));
                // "am broadcast" ends with 0 whether or not anything received it: only a refusal shows.
                // And "dumpsys deviceidle whitelist" answers "Unknown package" with 0 too.
                bool ok = r.Out.Contains("rc=0") && !Regex.IsMatch(r.All, @"Exception|Error:|No such|not found|Unknown (package|command|option)", RegexOptions.IgnoreCase);
                if (!ok) throw new UserError(failed + "\n\nThe command the car refused:\n" + cmd + "\n\n" + Tail(r.All));
            }
        }

        /// <summary>
        /// Removes the app and its data, for every user of the car. Of an app installed over one
        /// of the car's own, this removes the installed copy and Android goes back to the car's.
        /// </summary>
        public static void Uninstall(Phone p, string package, string name, Action<string> log)
        {
            if (!SafeName(package)) throw new UserError("Not a package name: " + package);
            log("Uninstalling " + name + "...");
            var r = p.Shell("pm uninstall " + package, 120000);
            Log.Write("uninstall " + package + ": " + Tail(r.All));
            if (r.Out.Contains("Success")) return;
            throw new UserError(name + " was not uninstalled.\n\n" + Explain(r.All, p));
        }

        /// <summary>Android's answer in plain words, with the raw line under it.</summary>
        internal static string Explain(string output, Phone p)
        {
            var m = Regex.Match(output, @"Failure \[([A-Z_0-9]+)[^\]]*\]");
            string code = m.Success ? m.Groups[1].Value : "";
            string why;
            switch (code)
            {
                case "INSTALL_FAILED_UPDATE_INCOMPATIBLE":
                case "INSTALL_FAILED_SHARED_USER_INCOMPATIBLE":
                    why = "The car already has this app, signed with a different key (another build of it). Uninstall that one first, then install this one. Its data on the car is lost with it.";
                    break;
                case "INSTALL_FAILED_VERSION_DOWNGRADE":
                    why = "The car has a newer version of this app. Uninstall it first, or use \"Install this older version\" in the app's details in the Library.";
                    break;
                case "INSTALL_FAILED_ALREADY_EXISTS":
                    why = "The car already has this app.";
                    break;
                case "INSTALL_FAILED_INSUFFICIENT_STORAGE":
                    why = "The car does not have enough free storage.";
                    break;
                case "INSTALL_FAILED_NO_MATCHING_ABIS":
                    why = "This app is built for another processor than the car's (" + p.Abi + ").";
                    break;
                case "INSTALL_FAILED_OLDER_SDK":
                    why = "This app needs a newer Android than the car's (Android " + p.Release + ").";
                    break;
                case "INSTALL_FAILED_VERIFICATION_FAILURE":
                case "INSTALL_FAILED_VERIFICATION_TIMEOUT":
                    why = "The car's package verifier refused it. " + (p.AppVerify == "true"
                        ? "This car checks app signatures itself: see \"Signatures\" in the README."
                        : "Set VerifierOffDuringInstall=1 in " + AppInfo.Name + ".config\\settings.ini and try again (see \"Signatures\" in the README).");
                    break;
                case "INSTALL_PARSE_FAILED_NO_CERTIFICATES":
                case "INSTALL_PARSE_FAILED_INCONSISTENT_CERTIFICATES":
                    why = "The APK's signature is missing or broken, or the files of a split app are not all signed with the same key.";
                    break;
                case "INSTALL_FAILED_INVALID_APK":
                case "INSTALL_PARSE_FAILED_NOT_APK":
                case "INSTALL_PARSE_FAILED_UNEXPECTED_EXCEPTION":
                    why = "The car could not read this APK. A split app needs all its APK files selected together.";
                    break;
                case "INSTALL_FAILED_MISSING_SPLIT":
                    why = "This is one part of a split app: select all its APK files together.";
                    break;
                case "INSTALL_FAILED_USER_RESTRICTED":
                    why = "The car's settings do not let this user install apps.";
                    break;
                case "DELETE_FAILED_INTERNAL_ERROR":
                case "DELETE_FAILED_DEVICE_POLICY_MANAGER":
                    why = "The car refused to remove it (it may be part of the car's own software).";
                    break;
                default:
                    why = output.Contains("timed out") ? "The car did not answer in time. Check the connection and try again."
                        : code == "" ? "The car gave no clear answer." : "The car refused it.";
                    break;
            }
            return why + "\n\n" + Tail(output);
        }

        private static string Tail(string s)
        {
            s = (s ?? "").Trim();
            return s.Length > 700 ? "..." + s.Substring(s.Length - 700) : s;
        }
    }
}
