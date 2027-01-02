using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Carstick
{
    /// <summary>One file of an app: an APK (a split app has several), with the SHA-256 it must have.</summary>
    internal sealed class CatalogFile
    {
        public string Path = "", Sha256 = "";
        public long Size;
        /// <summary>Where it is downloaded from when it is not in the library folder yet (https only; empty: nowhere).</summary>
        public string Url = "";
        /// <summary>When Url is a zip: the file inside it.</summary>
        public string Member = "";
        /// <summary>Set for an app we changed: its publisher's own file, and our differences. Carstick makes the APK from both.</summary>
        public CatalogFile Original, Changes;
        public bool Online => Url != "" || Original != null;
    }

    /// <summary>One entry of apps\catalog.json.</summary>
    internal sealed class CatalogApp
    {
        public string Id = "", Name = "", Package = "", Version = "", Summary = "", Description = "";
        public string Publisher = "", Source = "", Category = "", Notes = "", Signer = "", Icon = "";
        /// <summary>
        /// "adb": Carstick installs it. "manual": listed for reference only (a system-partition add-on).
        /// "page": its publisher does not let others pass it on, so its row opens the publisher's page (Source).
        /// </summary>
        public string Install = "adb";
        public long VersionCode;
        /// <summary>Grant every runtime permission at install (adb install -g), unless the user chose otherwise.</summary>
        public bool Grant;
        /// <summary>Asked twice before it is uninstalled (the Helper: the way back to the car's ADB switch).</summary>
        public bool Essential;
        public List<CatalogFile> Files = new List<CatalogFile>();
        /// <summary>
        /// Commands run on the car (adb shell) right after the app is installed, and right before it is
        /// uninstalled: for an app that needs more than its APK (a permission only adb can give, a
        /// setting, a word to the app). Only the forms StepOk accepts. "{user}" is the car's foreground user.
        /// </summary>
        public List<string> AfterInstall = new List<string>(), BeforeUninstall = new List<string>();
        /// <summary>What those commands are for, in plain words (shown above them in the app's details).</summary>
        public string Setup = "";
        /// <summary>
        /// Why this app is not to be installed for now, in two or three words ("Pending review"): shown in
        /// place of its Install button. Empty: nothing holds it. An app already on the car can still be uninstalled.
        /// </summary>
        public string Hold = "";
        /// <summary>
        /// Other entries of the library (by id) that come with this app: "requires" are installed
        /// before it (it does not work without them), "bundles" right after it (it uses them). Each
        /// only when the car does not have it at that version or newer. They stay entries of their
        /// own, and uninstalling this app leaves them on the car.
        /// </summary>
        public List<string> RequiresIds = new List<string>(), BundlesIds = new List<string>();
        /// <summary>The same, resolved: what comes with this app, before it and after it.</summary>
        public List<CatalogApp> Before = new List<CatalogApp>(), After = new List<CatalogApp>();
        /// <summary>The apps this one comes with (the reverse of Before and After).</summary>
        public List<CatalogApp> PartOf = new List<CatalogApp>();

        /// <summary>Not installed from the library ("manual" or "page").</summary>
        public bool Manual => Install != "adb";
        public bool OnPage => Install == "page";
        public bool Held => Hold != "";
        public long TotalSize => Files.Sum(f => f.Size);
        /// <summary>Everything that comes with this app, in install order around it.</summary>
        public IEnumerable<CatalogApp> Parts => Before.Concat(After);
        public bool HasParts => Before.Count > 0 || After.Count > 0;
        /// <summary>Whether this app needs <paramref name="part"/> to work (installed before it), rather than only using it.</summary>
        public bool Needs(CatalogApp part) => Before.Contains(part);
    }

    /// <summary>One step of installing an app with what comes with it.</summary>
    internal sealed class InstallStep
    {
        public CatalogApp App;
        /// <summary>The app that was asked for (not one of its parts).</summary>
        public bool Main;
        /// <summary>False: left as it is on the car (see Why).</summary>
        public bool Install;
        public string Why = "";
    }

    /// <summary>Installing an app with the apps that come with it ("requires" and "bundles" in the catalogue).</summary>
    internal static class Bundle
    {
        /// <summary>
        /// In order: the parts it requires, the app itself, the parts it bundles. A part is left
        /// alone when the car has it at the library's version or newer; the app itself is
        /// installed (Install, Update, Install again, the older version: the button decides)
        /// unless only its parts were asked for and it is on the car at the library's version.
        /// A required part that is on hold stops everything; a bundled one is only left out.
        /// </summary>
        /// <param name="onCar">The car's packages, as CarApps.List reads them.</param>
        /// <param name="partsOnly">Only what comes with it ("Add missing"): the app itself too only when the car does not have it at the library's version.</param>
        public static List<InstallStep> Plan(CatalogApp a, IDictionary<string, InstalledApp> onCar, bool partsOnly = false)
        {
            var plan = new List<InstallStep>();
            foreach (var part in a.Before) plan.Add(PartStep(a, part, onCar, true));
            InstalledApp self = null;
            if (partsOnly && onCar != null && onCar.TryGetValue(a.Package, out self) && self.VersionCode == a.VersionCode)
                plan.Add(new InstallStep { App = a, Main = true, Install = false, Why = "on the car already" });
            else
                plan.Add(new InstallStep { App = a, Main = true, Install = true });
            foreach (var part in a.After) plan.Add(PartStep(a, part, onCar, false));
            return plan;
        }

        private static InstallStep PartStep(CatalogApp main, CatalogApp part, IDictionary<string, InstalledApp> onCar, bool needed)
        {
            InstalledApp have = null;
            if (onCar != null) onCar.TryGetValue(part.Package, out have);
            if (have != null && have.VersionCode >= part.VersionCode)
                return new InstallStep { App = part, Install = false, Why = "on the car already (" + (have.VersionName != "" ? have.VersionName : "version code " + have.VersionCode) + ")" };
            if (part.Held)
            {
                if (needed)
                    throw new UserError(main.Name + " was not installed: it needs " + part.Name + ", which is on hold in the library (" + part.Hold + "). Nothing was installed.");
                return new InstallStep { App = part, Install = false, Why = "on hold in the library (" + part.Hold + ")" };
            }
            return new InstallStep { App = part, Install = true, Why = have == null ? "not on the car" : "older on the car" };
        }

        /// <summary>"A", "A and B", "A, B and C".</summary>
        public static string Names(IEnumerable<CatalogApp> apps)
        {
            var n = apps.Select(x => x.Name).ToList();
            return n.Count <= 1 ? string.Join("", n) : string.Join(", ", n.Take(n.Count - 1)) + " and " + n[n.Count - 1];
        }
    }

    /// <summary>
    /// The app library: a folder with catalog.json and the APK files it names (apps\ in the
    /// Carstick folder, filled by apps\build_library.py), or the one inside the exe (BuiltIn). An APK
    /// that is not in the folder is downloaded from the address in the catalogue when it is installed.
    /// </summary>
    internal sealed class AppLibrary
    {
        public string Dir = "";
        public List<CatalogApp> Apps = new List<CatalogApp>();
        /// <summary>Why the catalogue is empty, when it is.</summary>
        public string Error;

        public string FullPath(CatalogFile f) => Path.Combine(Dir, f.Path.Replace('/', '\\'));
        /// <summary>Whether the app can be installed: each file is in the library folder, or can be downloaded.</summary>
        public bool HasFiles(CatalogApp a) => a.Files.Count > 0 && a.Files.All(f => f.Online || File.Exists(FullPath(f)));
        /// <summary>What an install downloads first, in bytes.</summary>
        public long ToDownload(CatalogApp a) => a.Files.Where(f => !File.Exists(FullPath(f))).Sum(f => f.Original != null ? f.Original.Size + f.Changes.Size : f.Size);
        /// <summary>The app's files and those of everything that comes with it (a part on hold is not installed, so not needed).</summary>
        public bool HasAllFiles(CatalogApp a) => HasFiles(a) && a.Parts.All(p => p.Held || HasFiles(p));

        /// <summary>The configured folder, else the first "apps" folder with a catalog.json next to the exe or above it.</summary>
        public static string FindDir(Config cfg)
        {
            if (!string.IsNullOrWhiteSpace(cfg.LibraryDir)) return cfg.LibraryDir;
            var d = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            for (int i = 0; i < 7 && !string.IsNullOrEmpty(d); i++)
            {
                var c = Path.Combine(d, "apps");
                if (File.Exists(Path.Combine(c, "catalog.json"))) return c;
                d = Path.GetDirectoryName(d);
            }
            return null;
        }

        public static AppLibrary Load(Config cfg)
        {
            var lib = new AppLibrary();
            try
            {
                var dir = FindDir(cfg) ?? BuiltIn();
                lib.Dir = dir;
                var json = File.ReadAllText(Path.Combine(dir, "catalog.json"));
                var root = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }.Deserialize<Dictionary<string, object>>(json);
                if (!(root.TryGetValue("apps", out var a) && a is IEnumerable shared)) { lib.Error = "catalog.json has no \"apps\" list."; return lib; }
                var apps = shared.Cast<object>().ToList();
                // catalog.local.json (not in git): the user's own entries, added; one with the id of a shared entry takes its place.
                var localPath = Path.Combine(dir, "catalog.local.json");
                if (File.Exists(localPath))
                {
                    try
                    {
                        var lroot = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }.Deserialize<Dictionary<string, object>>(File.ReadAllText(localPath));
                        if (lroot != null && lroot.TryGetValue("apps", out var la) && la is IEnumerable local)
                        {
                            foreach (var lo in local)
                            {
                                var id = lo is Dictionary<string, object> ld ? S(ld, "id") : "";
                                int at = id == "" ? -1 : apps.FindIndex(x => x is Dictionary<string, object> xd && S(xd, "id") == id);
                                if (at >= 0) apps[at] = lo; else apps.Add(lo);
                            }
                        }
                        else Log.Write("library: catalog.local.json has no \"apps\" list: not used");
                    }
                    catch (Exception lex) { Log.Write("library: catalog.local.json could not be read, not used: " + lex.Message); }
                }
                foreach (var o in apps)
                {
                    if (!(o is Dictionary<string, object> d)) continue;
                    var app = new CatalogApp
                    {
                        Id = S(d, "id"), Name = S(d, "name"), Package = S(d, "package"), Version = S(d, "version"),
                        Summary = S(d, "summary"), Description = S(d, "description"), Publisher = S(d, "publisher"),
                        Source = S(d, "source"), Category = S(d, "category"), Notes = S(d, "notes"), Signer = S(d, "signer"),
                        Icon = S(d, "icon"), Install = S(d, "install") == "manual" ? "manual" : S(d, "install") == "page" ? "page" : "adb",
                        VersionCode = L(d, "versionCode"), Grant = B(d, "grant"), Essential = B(d, "essential"),
                    };
                    if (d.TryGetValue("files", out var fl) && fl is IEnumerable files)
                        foreach (var fo in files)
                            if (fo is Dictionary<string, object> fd)
                            {
                                var cf = ReadFile(fd);
                                if (fd.TryGetValue("original", out var fo1) && fo1 is Dictionary<string, object> od &&
                                    fd.TryGetValue("changes", out var fo2) && fo2 is Dictionary<string, object> cd)
                                {
                                    CatalogFile original = ReadFile(od), changes = ReadFile(cd);
                                    if (original.Url != "" && changes.Url != "" && cf.Sha256.Length == 64) { cf.Original = original; cf.Changes = changes; }
                                }
                                app.Files.Add(cf);
                            }
                    // An entry Carstick cannot act on safely is left out rather than half shown.
                    if (app.Id == "" || app.Name == "") continue;
                    app.Setup = S(d, "setup");
                    // Anything but false, null or empty text holds: a hold written as true must not turn into an Install button.
                    if (d.TryGetValue("hold", out var hold) && hold != null && !(hold is bool hb && !hb))
                        app.Hold = hold is string hs ? hs.Trim() : "On hold";
                    bool stepsOk = true;
                    foreach (var kv in new[] { new KeyValuePair<string, List<string>>("afterInstall", app.AfterInstall), new KeyValuePair<string, List<string>>("beforeUninstall", app.BeforeUninstall) })
                    {
                        if (!d.TryGetValue(kv.Key, out var sl) || sl == null) continue;
                        if (!(sl is IEnumerable steps) || sl is string) { stepsOk = false; continue; }
                        foreach (var so in steps)
                        {
                            var step = so as string;
                            if (step != null && StepOk(step, app.Package)) kv.Value.Add(step);
                            else { stepsOk = false; Log.Write("library: " + app.Id + ": \"" + kv.Key + "\" has a command " + AppInfo.Name + " does not run: " + so); }
                        }
                    }
                    // Installed without its set-up it would be half an app; with a command that was not understood, not ours to run.
                    if (!stepsOk) continue;
                    // What comes with it: lists of ids, checked once every entry is read (ResolveParts).
                    bool partsOk = true;
                    foreach (var kv in new[] { new KeyValuePair<string, List<string>>("requires", app.RequiresIds), new KeyValuePair<string, List<string>>("bundles", app.BundlesIds) })
                    {
                        if (!d.TryGetValue(kv.Key, out var pl) || pl == null) continue;
                        if (!(pl is IEnumerable ids) || pl is string) { partsOk = false; continue; }
                        foreach (var io in ids)
                            if (io is string s && s != "") kv.Value.Add(s); else partsOk = false;
                    }
                    if (!partsOk) { Log.Write("library: " + app.Id + ": \"requires\" and \"bundles\" must be lists of ids: left out"); continue; }
                    if (!app.Manual && (app.Package == "" || app.Files.Count == 0 || app.Files.Any(f => f.Path == "" || f.Path.Contains("..")))) continue;
                    lib.Apps.Add(app);
                }
                ResolveParts(lib.Apps);
                if (lib.Apps.Count == 0) lib.Error = "catalog.json lists no apps.";
            }
            catch (Exception ex)
            {
                lib.Apps.Clear();
                lib.Error = "The app library could not be read: " + ex.Message;
                Log.Write("library: " + ex);
            }
            return lib;
        }

        /// <summary>
        /// Turns each entry's "requires" and "bundles" ids into entries. An entry whose list names
        /// something that cannot come with it is left out of the store, as an entry with a set-up
        /// command not understood is: installed without what it needs it would be half an app. A
        /// part is an entry Carstick installs (not "manual"), with a package of its own, and with no
        /// parts itself (one level: an app and what comes with it); it appears once per entry.
        /// The same rules as build_library.py's check.
        /// </summary>
        internal static void ResolveParts(List<CatalogApp> apps)
        {
            for (bool again = true; again;)
            {
                again = false;
                foreach (var a in apps.ToList())
                {
                    a.Before.Clear(); a.After.Clear();
                    if (a.RequiresIds.Count == 0 && a.BundlesIds.Count == 0) continue;
                    string why = null;
                    var seen = new HashSet<string>();
                    foreach (var (ids, into) in new[] { (a.RequiresIds, a.Before), (a.BundlesIds, a.After) })
                        foreach (var id in ids)
                        {
                            if (why != null) break; // the first reason stands (a later list must not clear it)
                            // Two entries can share an id only by mistake (the local overlay replaces, it does not add): the first is meant.
                            var p = apps.FirstOrDefault(x => x.Id == id);
                            why = p == null ? "\"" + id + "\" is not in the library"
                                : p == a ? "it names itself"
                                : !seen.Add(id) ? "\"" + id + "\" is named twice"
                                : p.Manual ? "\"" + id + "\" is not installed by " + AppInfo.Name
                                : p.Package == a.Package ? "\"" + id + "\" is the same app (" + p.Package + ")"
                                : p.RequiresIds.Count > 0 || p.BundlesIds.Count > 0 ? "\"" + id + "\" has parts of its own"
                                : null;
                            if (why == null) into.Add(p);
                        }
                    if (why == null) continue;
                    Log.Write("library: " + a.Id + ": what comes with it cannot be installed (" + why + "): left out");
                    apps.Remove(a);
                    again = true; // something else may have named it
                    break;
                }
            }
            foreach (var a in apps) a.PartOf.Clear();
            foreach (var a in apps)
                foreach (var p in a.Parts) p.PartOf.Add(a);
        }

        private const string Word = @"[A-Za-z0-9._]+", Value = @"[A-Za-z0-9._-]+";
        private static readonly Regex GrantStep = new Regex(@"^pm (?:grant|revoke) --user \{user\} (" + Word + ") " + Word + "$");
        private static readonly Regex BroadcastStep = new Regex(@"^am broadcast --user \{user\} -n (" + Word + ")/" + Word + " -a " + Word + "(?: --e[zis] " + Word + " " + Value + ")*$");
        /// <summary>A special access of the app itself (drawing over other apps, all files, usage access), which is an app-op and not a permission.</summary>
        private static readonly Regex AppOpStep = new Regex(@"^appops set --user \{user\} (" + Word + ") [A-Z_]+ (?:allow|ignore|deny|default)$");
        /// <summary>The app itself on (+) or off (-) the list of apps the battery saver leaves alone.</summary>
        private static readonly Regex IdleStep = new Regex(@"^dumpsys deviceidle whitelist [+-](" + Word + ")$");
        /// <summary>"settings --user {user} put secure key value": groups are the table, the key, the value.</summary>
        internal static readonly Regex SettingStep = new Regex(@"^settings --user \{user\} put (secure|system|global) (" + Word + ") (" + Value + ")$");

        /// <summary>
        /// A set-up command of the catalogue is one of five things and nothing else: a permission given
        /// to (or taken from) the app itself, a special access (app-op) of the app itself, the app itself
        /// on or off the battery saver's list, a broadcast to a receiver of the app itself, or a setting
        /// of the car put to a value. No other program, no shell syntax: a catalogue is not a script.
        /// </summary>
        internal static bool StepOk(string step, string package)
        {
            if (string.IsNullOrEmpty(step) || string.IsNullOrEmpty(package)) return false;
            var m = GrantStep.Match(step);
            if (!m.Success) m = BroadcastStep.Match(step);
            if (!m.Success) m = AppOpStep.Match(step);
            if (!m.Success) m = IdleStep.Match(step);
            if (m.Success) return m.Groups[1].Value == package;
            return SettingStep.IsMatch(step);
        }

        private static CatalogFile ReadFile(Dictionary<string, object> d) => new CatalogFile
        {
            Path = S(d, "path"), Sha256 = S(d, "sha256"), Size = L(d, "size"), Member = S(d, "member"),
            // Only over https, and only a file whose fingerprint is known.
            Url = S(d, "url").StartsWith("https://", StringComparison.OrdinalIgnoreCase) && S(d, "sha256").Length == 64 ? S(d, "url") : "",
        };

        private static string S(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var v) && v != null ? v.ToString() : "";
        private static bool B(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var v) && v is bool b && b;
        private static long L(Dictionary<string, object> d, string k)
        {
            try { return d.TryGetValue(k, out var v) && v != null ? Convert.ToInt64(v) : 0; } catch { return 0; }
        }

        /// <summary>
        /// The app's files, checked: each must be there and have the SHA-256 the catalogue gives,
        /// so what is installed is exactly what was reviewed when the catalogue was written.
        /// </summary>
        public List<string> VerifiedFiles(CatalogApp a, Action<string> log)
        {
            var list = new List<string>();
            foreach (var f in a.Files)
            {
                var path = FullPath(f);
                // A damaged copy of a file that can be downloaded is fetched again.
                if (f.Online && (!File.Exists(path) || new FileInfo(path).Length != f.Size && f.Size > 0))
                {
                    if (File.Exists(path)) File.Delete(path);
                    if (f.Original != null) Make(a, f, path, log);
                    else Download(a, f, path, log);
                }
                if (!File.Exists(path))
                    throw new UserError(a.Name + ": " + f.Path + " is not in the app library (" + Dir + ").\n\nRun apps\\build_library.py to fill it.");
                if (f.Sha256 != "")
                {
                    log("Checking " + System.IO.Path.GetFileName(path) + "...");
                    if (!string.Equals(Sha256Of(path), f.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new UserError(a.Name + ": " + f.Path + " is not the file the catalogue describes (its SHA-256 differs). Nothing was installed.");
                }
                list.Add(path);
            }
            return list;
        }

        /// <summary>Makes a changed app's APK: its publisher's original and our differences, both downloaded and checked.</summary>
        private static void Make(CatalogApp a, CatalogFile f, string path, Action<string> log)
        {
            string original = path + ".original", changes = path + ".changes", part = path + ".part";
            try
            {
                Download(a, f.Changes, changes, log);
                Download(a, f.Original, original, log);
                log("Preparing " + a.Name + " for the car...");
                Log.Write("library: making " + f.Path + " from " + f.Original.Url);
                ApkDelta.Apply(original, changes, part);
                if (!string.Equals(Sha256Of(part), f.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("the result is not the file the catalogue describes");
                File.Move(part, path);
            }
            catch (Exception ex) when (!(ex is UserError))
            {
                Log.Write("library: could not be made: " + ex);
                throw new UserError(a.Name + " could not be prepared on this computer: " + ex.Message + ". Nothing was installed.");
            }
            finally
            {
                foreach (var t in new[] { original, changes, part }) try { if (File.Exists(t)) File.Delete(t); } catch { }
            }
        }

        /// <summary>
        /// Downloads one file into the library folder. It only gets its name there once its SHA-256 is
        /// the catalogue's, so a broken or changed download is never installed.
        /// </summary>
        private static void Download(CatalogApp a, CatalogFile f, string path, Action<string> log)
        {
            string part = path + ".part", zip = path + ".zip.part";
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            Log.Write("library: downloading " + f.Url);
            try
            {
                if (File.Exists(path)) File.Delete(path); // left by a run that was cut off
                var got = f.Member == "" ? part : zip;
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) }) // until the answer starts; the stream has its own below
                {
                    http.DefaultRequestHeaders.UserAgent.ParseAdd(AppInfo.Name);
                    using (var r = http.GetAsync(f.Url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
                    {
                        if (!r.IsSuccessStatusCode)
                            throw new UserError(a.Name + " could not be downloaded: the server answered " + (int)r.StatusCode + " (" + r.ReasonPhrase + "). Nothing was installed.\n\n" + f.Url);
                        long total = r.Content.Headers.ContentLength ?? 0, done = 0;
                        using (var from = r.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                        using (var to = File.Create(got))
                        {
                            var buf = new byte[1 << 17];
                            int last = -1;
                            while (true)
                            {
                                var read = from.ReadAsync(buf, 0, buf.Length);
                                if (!read.Wait(60000)) throw new IOException("the download stopped for a minute");
                                if (read.Result <= 0) break;
                                to.Write(buf, 0, read.Result);
                                done += read.Result;
                                if (done > 2L * 1024 * 1024 * 1024) throw new IOException("the download is far too large");
                                int pc = total > 0 ? (int)(done * 100 / total) : (int)(done >> 20);
                                if (pc == last) continue;
                                last = pc;
                                log("Downloading " + a.Name + ": " + (total > 0 ? pc + " % of " + (total / 1048576.0).ToString("0.0") + " MB" : pc + " MB") + "...");
                            }
                        }
                    }
                }
                if (f.Member != "")
                    using (var z = ZipFile.OpenRead(zip))
                    {
                        var e = z.GetEntry(f.Member) ?? throw new UserError(a.Name + ": " + f.Member + " is not in the downloaded file. Nothing was installed.");
                        using (var from = e.Open())
                        using (var to = File.Create(part)) from.CopyTo(to);
                    }
                if (!string.Equals(Sha256Of(part), f.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new UserError(a.Name + " was downloaded, but it is not the file the catalogue describes (its SHA-256 differs). Nothing was installed.");
                File.Move(part, path);
            }
            catch (Exception ex) when (!(ex is UserError))
            {
                var e = ex is AggregateException ae ? ae.GetBaseException() : ex.GetBaseException();
                Log.Write("library: download failed: " + ex);
                throw new UserError(a.Name + " could not be downloaded: " + (e is OperationCanceledException ? "no answer" : e.Message) +
                    ". Nothing was installed.\n\nCheck that this computer has internet, and try again.");
            }
            finally
            {
                foreach (var t in new[] { part, zip }) try { if (File.Exists(t)) File.Delete(t); } catch { }
            }
        }

        /// <summary>
        /// The library inside the exe (its catalogue and icons), used when there is no "apps" folder:
        /// written to Carstick.config\library, where the downloads go too. Files of apps or versions the
        /// catalogue no longer has are removed.
        /// </summary>
        private static string BuiltIn()
        {
            const string prefix = "Carstick.Library/";
            var dir = Path.Combine(Config.Dir, "library");
            Directory.CreateDirectory(dir);
            var asm = typeof(AppLibrary).Assembly;
            foreach (var n in asm.GetManifestResourceNames().Where(n => n.StartsWith(prefix)))
            {
                var to = Path.Combine(dir, n.Substring(prefix.Length).Replace('/', '\\'));
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                using (var s = asm.GetManifestResourceStream(n))
                using (var o = File.Create(to)) s.CopyTo(o);
            }
            try
            {
                var files = Path.Combine(dir, "files");
                if (Directory.Exists(files))
                {
                    var cat = File.ReadAllText(Path.Combine(dir, "catalog.json"));
                    foreach (var f in Directory.GetFiles(files, "*", SearchOption.AllDirectories))
                        if (!cat.Contains("\"" + f.Substring(dir.Length + 1).Replace('\\', '/') + "\"")) File.Delete(f);
                }
            }
            catch (Exception ex) { Log.Write("library: old downloads could not be removed: " + ex.Message); }
            return dir;
        }

        public static string Sha256Of(string path)
        {
            using (var sha = SHA256.Create())
            using (var s = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>The app's icon from the library (a PNG next to its files), or null.</summary>
        public Bitmap LoadIcon(CatalogApp a)
        {
            try
            {
                if (a.Icon == "" || a.Icon.Contains("..")) return null;
                var path = Path.Combine(Dir, a.Icon.Replace('/', '\\'));
                if (!File.Exists(path)) return null;
                // Through memory: the file is not kept open (the library can be rebuilt meanwhile).
                using (var ms = new MemoryStream(File.ReadAllBytes(path)))
                using (var img = Image.FromStream(ms))
                    return new Bitmap(img);
            }
            catch { return null; }
        }
    }
}
