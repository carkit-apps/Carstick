using System;

namespace Carstick
{
    /// <summary>Names in one place, so a rename is a quick search and replace.</summary>
    internal static class AppInfo
    {
        public const string Name = "Carstick";
        /// <summary>The port the car's adbd listens on (set by the USB apply stick).</summary>
        public const int CarPort = 5566;
        /// <summary>Folder on the car (adb shell side) holding the file server.</summary>
        public const string PhoneDir = "/data/local/tmp/carstick";
        /// <summary>
        /// Version of the car's file server (phone-server/, embedded in this exe). Raise it with
        /// any change there: the PC then empties the car's folder and copies the server again.
        /// </summary>
        public const string PhoneServerVersion = "12";
        /// <summary>
        /// Update checks and self-update (Updater.cs, from GitHub releases). The app library is in
        /// the exe, so a new Carstick also brings the new versions of the apps.
        /// </summary>
        public static readonly bool UpdatesEnabled = true;
        /// <summary>
        /// Set by the test runner (tests/run-emulators.ps1) through CARSTICK_INSTANCE: a second
        /// Carstick that runs beside the user's own, with its own tray mutex, adb server and
        /// mount name, and that never opens Explorer, a window, a message box or an update check.
        /// </summary>
        public static readonly string Instance = Environment.GetEnvironmentVariable("CARSTICK_INSTANCE") ?? "";
        public static bool IsTest => Instance != "";
        /// <summary>Name of the tray mutex, the open signal and the mount (fstypename).</summary>
        public static string Id => IsTest ? Name + "-" + Instance : Name;
        /// <summary>Test copies only: delay added to everything sent to the car (CARSTICK_TEST_DELAY_MS).</summary>
        public static readonly int TestDelayMs = IsTest && int.TryParse(Environment.GetEnvironmentVariable("CARSTICK_TEST_DELAY_MS"), out var ms) ? ms : 0;
        /// <summary>Test copies only: the painted windows' scale (CARSTICK_TEST_SCALE, 1 to 3, e.g. 1.5), for
        /// screenshots at another display scaling; 0 when not set (the monitor's own).</summary>
        public static readonly float TestScale = IsTest && float.TryParse(Environment.GetEnvironmentVariable("CARSTICK_TEST_SCALE"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sc) && sc >= 1 && sc <= 3 ? sc : 0;
        /// <summary>Preferred private adb server port, so this app never disturbs other adb users
        /// (5037), Phonestick (5038, 5039), Windows' Connected Devices Platform Service (CDPSvc,
        /// which listens on 5040), or Carlog (5046). Declared after Instance, which it reads.
        /// Normal runs fall back to another free local port if this one is taken.</summary>
        public static readonly int PreferredAdbPort = IsTest ? TestAdbPort() : 5042;

        /// <summary>A test copy's adb server: 5041, or CARSTICK_TEST_ADB_PORT (above 5080) when another
        /// test run holds 5041 (a test copy stops its server when it quits).</summary>
        private static int TestAdbPort() =>
            int.TryParse(Environment.GetEnvironmentVariable("CARSTICK_TEST_ADB_PORT"), out var p) && p > 5080 && p < 65536 ? p : 5041;
        private static volatile int _adbPort = PreferredAdbPort;
        /// <summary>Active private adb server port (chosen by Phone.StartServer).</summary>
        public static int AdbPort => _adbPort;
        internal static void SetAdbPort(int port) => _adbPort = port;
        public const string RepoUrl = "https://github.com/" + Updater.Owner + "/" + Name;
    }
}
