using System;

namespace Carstick
{
    /// <summary>
    /// Whether the car's software gives root to ADB (its "su"). Some builds have a su that refuses
    /// everything ("cannot run as root in production builds"): Car look is then switched off, with
    /// the reason, instead of failing half way. Asked at each connect; only a clear answer counts.
    /// </summary>
    internal static class CarRoot
    {
        private static string _serial = "";
        private static bool _refused;

        /// <summary>A test copy may name another su (CARSTICK_TEST_SU), to pretend a car that refuses.</summary>
        public static string Program
        {
            get
            {
                var t = AppInfo.IsTest ? Environment.GetEnvironmentVariable("CARSTICK_TEST_SU") : null;
                return string.IsNullOrEmpty(t) ? "/system/xbin/su" : t;
            }
        }

        /// <summary>A test's stand-in, not the car's own.</summary>
        public static bool IsStandIn => Program != "/system/xbin/su";

        /// <summary>What the car answered when it refused, or "".</summary>
        public static string Said { get; private set; } = "";
        /// <summary>True when the car last connected gives no root. False too while that is not known.</summary>
        public static bool Refused => _refused;
        /// <summary>Raised on the asking thread when the answer changed.</summary>
        public static event Action Changed;

        public const string Short = "Not possible in this car: its software gives no root access.";

        public static string Why =>
            "Car look replaces files that Android keeps closed. For that it needs root access through ADB, and your car's software doesn't give it. " +
            "Nothing was changed in your car.\n\n" +
            "Everything else in " + AppInfo.Name + " works without it. " + AppInfo.Name + " asks again each time it connects, so Car look comes back by itself if an update of the car's software allows it." +
            (Said == "" ? "" : "\n\nThe car's answer: " + Said);

        /// <summary>Asks the car (one short command). Never throws.</summary>
        public static bool Ask(Phone p)
        {
            try { Learn(p, p.Shell(Program + " 0 id -u 2>&1", 15000).All); }
            catch (Exception e) { Log.Write("root: not known: " + e.Message); }
            return !_refused;
        }

        private static void Learn(Phone p, string answer)
        {
            bool? root = Judge(answer, out var said);
            bool other = _serial != p.Serial;
            if (root == null && !other) return; // no answer (the link dropped): what was known stays
            bool refused = root == false;
            bool changed = refused != _refused;
            _serial = p.Serial;
            _refused = refused;
            Said = refused ? said : "";
            if (changed || other) Log.Write("root through ADB: " + (root == null ? "not known" : refused ? "refused (" + said + ")" : "yes"));
            if (changed) Changed?.Invoke();
        }

        /// <summary>true: root; false: refused; null: no answer that says either.</summary>
        internal static bool? Judge(string answer, out string said)
        {
            said = "";
            foreach (var line in (answer ?? "").Split('\n'))
            {
                var l = line.Trim();
                if (l == "0") return true;
                if (l != "") said = l;
            }
            if (said == "" || said.StartsWith("error:", StringComparison.Ordinal) || said.StartsWith("adb", StringComparison.Ordinal)) return null;
            if (said.Length > 160) said = said.Substring(0, 160);
            return false;
        }
    }
}
