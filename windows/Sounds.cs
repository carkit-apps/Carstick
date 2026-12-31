using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;

namespace Carstick
{
    /// <summary>
    /// The Christmas sounds (extras\christmas-sounds, embedded in the exe): copies them to the folder
    /// where the app Custom Profiles looks for sounds. Choosing them is done in that app: it has no way
    /// for another program to set its sounds. Nothing of the car's own is changed here.
    /// </summary>
    internal static class Sounds
    {
        /// <summary>
        /// Custom Profiles' "Scan Music folder" takes sounds from here for every Android user (and
        /// moves them into its own storage). adb cannot always write another user's Music folder.
        /// </summary>
        public const string CarDir = "/data/local/tmp/music";
        public const string PageUrl = AppInfo.RepoUrl + "/tree/main/extras/christmas-sounds";
        private const string Prefix = "Carstick.Sounds/";

        public const string Question =
            "Copy the Christmas sounds to the car?\n\n" +
            "They are for the app Custom Profiles: Jingle Bells or sleigh bells outside at low speed, Carol of the Bells in reverse, " +
            "\"Ho ho ho\" when you lock the car, and little bells for the indicators.\n\n" +
            "Nothing changes in the car until you choose them in Custom Profiles. " +
            "A tune in place of the pedestrian sound may not be allowed on public roads where you live.";

        public const string NextSteps =
            "The Christmas sounds are on the car. Now, in the car:\n\n" +
            "1.  Open Custom Profiles, then Sounds.\n" +
            "2.  Files & Reset: tap \"Scan Music folder\".\n" +
            "3.  Exterior (AVAS): choose a forward and a reverse sound, then Apply.\n" +
            "4.  Lock & Chimes: choose the lock sound and the chimes you like, then Apply for each.\n\n" +
            "In the lists they are called \"Music: avas-forward-1...\", \"Music: lock-3...\" and so on. " +
            "To go back, choose Default.\n\n" +
            "Who made the sounds, and more help: click Help.";

        public static List<string> Names() => Assembly.GetExecutingAssembly().GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix)).Select(n => n.Substring(Prefix.Length)).OrderBy(n => n).ToList();

        /// <summary>Copies the sounds and checks that they arrived whole; returns how many.</summary>
        public static int Copy(Phone p, Action<string> log, Func<bool> cancelled)
        {
            var names = Names();
            if (names.Count == 0) throw new UserError("This build of " + AppInfo.Name + " lacks the Christmas sounds.");
            log("Looking for Custom Profiles...");
            var apps = p.Shell("pm list packages --user " + p.User, 30000);
            if (!apps.Out.Contains("package:")) throw new UserError("The car's list of apps could not be read. Nothing was copied.\n\n" + apps.All.Trim());
            if (!apps.Out.Split('\n').Any(l => l.StartsWith("package:com.yahooeu2k.") && l.Contains("profiles")))
                throw new UserError("Custom Profiles is not on this car. Nothing was copied.\n\nThe Christmas sounds are for that app: install it first.");

            var dir = Path.Combine(Path.GetTempPath(), AppInfo.Id + "-sounds-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var sums = new Dictionary<string, string>();
                foreach (var n in names)
                {
                    var file = Path.Combine(dir, n);
                    using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(Prefix + n))
                    using (var o = File.Create(file)) s.CopyTo(o);
                    using (var md5 = MD5.Create())
                    using (var f = File.OpenRead(file))
                        sums[n] = BitConverter.ToString(md5.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
                }
                // Open to every app: Custom Profiles has to take the files out of it.
                var mk = p.Shell("mkdir -p " + CarDir + " && chmod 777 " + CarDir + " && echo ok", 20000);
                if (!mk.Out.Contains("ok")) throw new UserError("The folder " + CarDir + " could not be made on the car.\n\n" + mk.All.Trim());
                for (int i = 0; i < names.Count; i++)
                {
                    if (cancelled()) throw new OperationCanceledException();
                    log("Copying the Christmas sounds (" + (i + 1) + " of " + names.Count + ")...");
                    var r = Phone.Adb("-s " + Tools.Q(p.Serial) + " push " + Tools.Q(Path.Combine(dir, names[i])) + " " + CarDir + "/" + names[i], 5 * 60000);
                    if (!r.Ok) throw new UserError(names[i] + " could not be copied to the car.\n\n" + r.All.Trim());
                }
                var list = string.Join(" ", names);
                var got = p.Shell("cd " + CarDir + " && chmod 666 " + list + " && md5sum " + list, 60000);
                foreach (var n in names)
                    if (!got.Out.Split('\n').Any(l => l.Trim().StartsWith(sums[n]) && l.Trim().EndsWith(" " + n)))
                        throw new UserError(n + " did not arrive whole on the car. Try again.\n\n" + got.All.Trim());
                return names.Count;
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
