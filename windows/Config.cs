using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Carstick
{
    /// <summary>
    /// Settings stored as key=value lines in settings.ini. All of Carstick's data (settings and
    /// log) lives in a "Carstick.config" folder next to the exe, so the app
    /// stays portable: delete the exe and that folder and nothing is left behind.
    /// </summary>
    internal sealed class Config
    {
        private static string _dir;
        public static string Dir => _dir ?? (_dir = ResolveDir());
        private static string FilePath => Path.Combine(Dir, "settings.ini");

        /// <summary>The sibling folder, or %LOCALAPPDATA%\Carstick when the exe sits somewhere read-only.</summary>
        private static string ResolveDir()
        {
            var exeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            var sibling = Path.Combine(exeDir, AppInfo.Name + ".config");
            try
            {
                Directory.CreateDirectory(sibling);
                var probe = Path.Combine(sibling, ".write-test");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                MigrateOld(sibling);
                return sibling;
            }
            catch
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppInfo.Name);
            }
        }

        /// <summary>Earlier versions kept settings in %APPDATA%\Carstick: copy them over once.</summary>
        private static void MigrateOld(string dir)
        {
            try
            {
                if (File.Exists(Path.Combine(dir, "settings.ini"))) return;
                var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.Name);
                foreach (var name in new[] { "settings.ini" })
                {
                    var src = Path.Combine(old, name);
                    if (File.Exists(src)) File.Copy(src, Path.Combine(dir, name), false);
                }
            }
            catch { }
        }

        /// <summary>The car's address as typed: "192.168.1.77" (port 5566 is then used) or "ip:port".</summary>
        public string CarAddress { get; set; } = "";
        /// <summary>ro.product.model of the car last connected, for the window titles.</summary>
        public string CarModel { get; set; } = "";
        /// <summary>Folder holding catalog.json and the APK files. Empty: the "apps" folder found next to the exe or above it.</summary>
        public string LibraryDir { get; set; } = "";
        /// <summary>Catalog ids whose "grant all permissions at install" choice differs from the catalog's.</summary>
        public HashSet<string> GrantOn { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> GrantOff { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// Turn Android's two package-verifier settings off for the length of each install and put
        /// them back after (as the USB apply stick does). Off by default: set VerifierOffDuringInstall=1
        /// in settings.ini only if installs fail with INSTALL_FAILED_VERIFICATION_FAILURE.
        /// </summary>
        public bool VerifierOffDuringInstall { get; set; }
        public string Drive { get; set; } = "K:";
        /// <summary>Minutes without file activity before the drive is disconnected. 0 = never.</summary>
        public int IdleMinutes { get; set; } = 60;
        public bool FirstRunDone { get; set; }
        /// <summary>The version of the terms that was accepted (TermsForm.Version); 0 = none yet.</summary>
        public int Terms { get; set; }
        /// <summary>Look for a new release on GitHub, at most once a week. Only used when AppInfo.UpdatesEnabled.</summary>
        public bool CheckUpdates { get; set; } = true;
        /// <summary>UTC time of the last completed update check; MinValue = never.</summary>
        public DateTime LastUpdateCheck { get; set; } = DateTime.MinValue;

        // ADB on request (AdbGate.cs): Carkit on the car keeps ADB closed until asked with this key.
        /// <summary>File holding the line ADB_SECRET=&lt;64 hex&gt;; relative to the folder of Carstick.exe. Empty: never ask the car.
        /// The default is adb-key.txt in Carstick's own settings folder (Config.Dir, also when that is the fallback in %LOCALAPPDATA%).</summary>
        public string AdbSecretFile { get; set; } = DefaultAdbSecretFile;
        public const string DefaultAdbSecretFile = AppInfo.Name + @".config\adb-key.txt";
        /// <summary>Minutes asked for with each "open" and "extend" (1 to 240).</summary>
        public int AdbOpenMinutes { get; set; } = 30;
        /// <summary>Minutes between two "extend" requests while connected (shortened to half the time left when that is sooner).</summary>
        public int AdbExtendMinutes { get; set; } = 10;
        /// <summary>Carkit's gate port on the car.</summary>
        public int AdbGatePort { get; set; } = AdbGate.DefaultPort;

        /// <summary>
        /// True when settings.ini exists but could not be read (held by a sync tool or antivirus
        /// at login, say): the defaults in use then are never saved over the real settings.
        /// </summary>
        private bool _unread;

        public static Config Load()
        {
            var lines = ReadFile(10, out bool missing);
            if (missing) return new Config();
            if (lines == null)
            {
                Log.Write("settings could not be read: using defaults, merged into the file at the next save");
                return new Config { _unread = true, FirstRunDone = true };
            }
            return Parse(lines);
        }

        /// <summary>The file's lines; null when it exists but stays unreadable (locked, no access).</summary>
        private static string[] ReadFile(int attempts, out bool missing)
        {
            missing = false;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (!File.Exists(FilePath)) { missing = true; return null; }
                    return File.ReadAllLines(FilePath);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (attempt + 1 >= attempts) return null;
                    System.Threading.Thread.Sleep(300);
                }
            }
        }

        /// <summary>Each value on its own: a bad one (hand edit, sync conflict) keeps its default, never the others.</summary>
        private static Config Parse(string[] lines)
        {
            var c = new Config();
            // Last value wins: a key twice must not reset everything.
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lines)
            {
                var p = l.Split(new[] { '=' }, 2);
                if (p.Length == 2) d[p[0].Trim()] = p[1].Trim();
            }
            if (d.TryGetValue("CarAddress", out var s)) c.CarAddress = s;
            if (d.TryGetValue("CarModel", out var m)) c.CarModel = m;
            if (d.TryGetValue("LibraryDir", out var ld)) c.LibraryDir = ld;
            if (d.TryGetValue("GrantOn", out var gon)) foreach (var id in Ids(gon)) c.GrantOn.Add(id);
            if (d.TryGetValue("GrantOff", out var goff)) foreach (var id in Ids(goff)) c.GrantOff.Add(id);
            if (d.TryGetValue("VerifierOffDuringInstall", out var vo)) c.VerifierOffDuringInstall = vo == "1";
            if (d.TryGetValue("Drive", out var dr) && dr.Length >= 1 && char.ToUpperInvariant(dr[0]) >= 'D' && char.ToUpperInvariant(dr[0]) <= 'Z')
                c.Drive = char.ToUpperInvariant(dr[0]) + ":";
            if (d.TryGetValue("IdleMinutes", out var im) && int.TryParse(im, out var i) && i >= 0) c.IdleMinutes = i;
            if (d.TryGetValue("FirstRunDone", out var f)) c.FirstRunDone = f == "1";
            if (d.TryGetValue("Terms", out var te) && int.TryParse(te, out var tv) && tv >= 0) c.Terms = tv;
            if (d.TryGetValue("CheckUpdates", out var cu)) c.CheckUpdates = cu != "0";
            if (d.TryGetValue("LastUpdateCheck", out var lu) && long.TryParse(lu, out var ticks)
                && ticks > 0 && ticks <= DateTime.MaxValue.Ticks)
                c.LastUpdateCheck = new DateTime(ticks, DateTimeKind.Utc);
            if (d.TryGetValue("AdbSecretFile", out var asf)) c.AdbSecretFile = asf;
            if (d.TryGetValue("AdbOpenMinutes", out var aom) && int.TryParse(aom, out var om) && om >= 1 && om <= 240) c.AdbOpenMinutes = om;
            if (d.TryGetValue("AdbExtendMinutes", out var aem) && int.TryParse(aem, out var em) && em >= 1 && em <= 239) c.AdbExtendMinutes = em;
            if (d.TryGetValue("AdbGatePort", out var agp) && int.TryParse(agp, out var gp) && gp >= 1 && gp <= 65535) c.AdbGatePort = gp;
            return c;
        }

        private static IEnumerable<string> Ids(string list) =>
            list.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0);

        /// <summary>
        /// After a start with the file unreadable: the values from the file, where this session
        /// left the default in place, so a setting changed now is kept and nothing else is lost.
        /// </summary>
        private void MergeFromFile()
        {
            var lines = ReadFile(3, out bool missing);
            if (lines == null && !missing) return; // still unreadable: try again at the next save
            _unread = false;
            if (missing) return;
            var file = Parse(lines);
            var def = new Config();
            if (CarAddress == def.CarAddress) { CarAddress = file.CarAddress; CarModel = file.CarModel; }
            if (LibraryDir == def.LibraryDir) LibraryDir = file.LibraryDir;
            if (GrantOn.Count == 0 && GrantOff.Count == 0) { GrantOn.UnionWith(file.GrantOn); GrantOff.UnionWith(file.GrantOff); }
            if (!VerifierOffDuringInstall) VerifierOffDuringInstall = file.VerifierOffDuringInstall;
            if (Drive == def.Drive) Drive = file.Drive;
            if (IdleMinutes == def.IdleMinutes) IdleMinutes = file.IdleMinutes;
            if (Terms < file.Terms) Terms = file.Terms;
            if (CheckUpdates == def.CheckUpdates) CheckUpdates = file.CheckUpdates;
            if (LastUpdateCheck < file.LastUpdateCheck) LastUpdateCheck = file.LastUpdateCheck;
            if (AdbSecretFile == def.AdbSecretFile) AdbSecretFile = file.AdbSecretFile;
            if (AdbOpenMinutes == def.AdbOpenMinutes) AdbOpenMinutes = file.AdbOpenMinutes;
            if (AdbExtendMinutes == def.AdbExtendMinutes) AdbExtendMinutes = file.AdbExtendMinutes;
            if (AdbGatePort == def.AdbGatePort) AdbGatePort = file.AdbGatePort;
            Log.Write("settings file readable again: merged");
        }

        private static readonly object SaveLock = new object();

        /// <summary>
        /// Writes settings.ini. Safe from any thread, and never leaves a half-written file: the new
        /// content goes to a temp file that then replaces the old one. A locked file (sync tool,
        /// antivirus) is retried briefly; a save that still fails is logged, never thrown.
        /// </summary>
        public void Save()
        {
            lock (SaveLock)
            {
                if (_unread) MergeFromFile();
                if (_unread) { Log.Write("settings not saved: the file is still unreadable"); return; }
                var lines = new List<string>
                {
                    "CarAddress=" + CarAddress,
                    "CarModel=" + CarModel,
                    "LibraryDir=" + LibraryDir,
                    "GrantOn=" + string.Join(",", GrantOn.OrderBy(x => x)),
                    "GrantOff=" + string.Join(",", GrantOff.OrderBy(x => x)),
                    "VerifierOffDuringInstall=" + (VerifierOffDuringInstall ? "1" : "0"),
                    "Drive=" + Drive,
                    "IdleMinutes=" + IdleMinutes,
                    "FirstRunDone=" + (FirstRunDone ? "1" : "0"),
                    "Terms=" + Terms,
                    "CheckUpdates=" + (CheckUpdates ? "1" : "0"),
                    "LastUpdateCheck=" + LastUpdateCheck.Ticks,
                    "AdbSecretFile=" + AdbSecretFile,
                    "AdbOpenMinutes=" + AdbOpenMinutes,
                    "AdbExtendMinutes=" + AdbExtendMinutes,
                    "AdbGatePort=" + AdbGatePort,
                };
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        Directory.CreateDirectory(Dir);
                        var tmp = FilePath + ".tmp";
                        File.WriteAllLines(tmp, lines);
                        if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                        else File.Move(tmp, FilePath);
                        return;
                    }
                    catch (Exception ex)
                    {
                        if (attempt >= 4) { Log.Write("settings not saved: " + ex.Message); return; }
                        System.Threading.Thread.Sleep(100);
                    }
                }
            }
        }
    }
}
