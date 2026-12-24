using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Carstick
{
    /// <summary>
    /// "ADB on request": the client side of Carkit's ADB gate. The car's ADB has no working key
    /// check, so Carkit (our app on the car) can keep it closed until an authenticated request on
    /// TCP port 29090 opens it for a while.
    ///
    /// Protocol (line-based JSON, UTF-8, each message ends with \n):
    ///   car:    {"app":"carkit","v":1,"nonce":"&lt;32 hex&gt;"}            (single use, valid 30 s)
    ///   us:     {"op":"open|extend|close|status","minutes":N,"mac":"&lt;64 hex&gt;"}
    ///           mac = hex(HMAC-SHA256(secret, nonce + "|" + op + "|" + minutes)), N in 1..240
    ///   car:    {"ok":true,"open":b,"until":epochMs,"port":5566} or {"ok":false,"error":"..."}
    ///           then it closes the connection. After 5 bad macs it refuses everything for 5 minutes.
    ///
    /// The secret (32 bytes, 64 hex characters) is read from a file (Config.AdbSecretFile, a line
    /// ADB_SECRET=&lt;hex&gt;). It is never logged, shown or kept anywhere else.
    /// </summary>
    internal static class AdbGate
    {
        public const int DefaultPort = 29090;

        internal sealed class Reply
        {
            public bool Ok, Open;
            public long Until;
            public int Port;
            public string Error = "";
            public DateTime UntilUtc => DateTimeOffset.FromUnixTimeMilliseconds(Until).UtcDateTime;
        }

        /// <summary>Lowercase hex of HMAC-SHA256(secret, nonce + "|" + op + "|" + minutes).</summary>
        public static string Mac(byte[] secret, string nonce, string op, int minutes)
        {
            using (var h = new HMACSHA256(secret))
                return Hex(h.ComputeHash(Encoding.UTF8.GetBytes(nonce + "|" + op + "|" + minutes.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        }

        private static string Hex(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            foreach (var x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        private static readonly Regex SecretLine = new Regex(@"(?m)^\s*ADB_SECRET\s*=\s*([0-9a-fA-F]{64})\s*$");

        /// <summary>The 32 secret bytes from text holding a line ADB_SECRET=&lt;64 hex&gt;; null when there is none.</summary>
        public static byte[] ParseSecret(string text)
        {
            var m = SecretLine.Match(text ?? "");
            if (!m.Success) return null;
            var hex = m.Groups[1].Value;
            var b = new byte[32];
            for (int i = 0; i < 32; i++) b[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return b;
        }

        /// <summary>The setting as a full path: a relative one is taken from the folder Carstick.exe is in.</summary>
        public static string SecretPath(Config cfg)
        {
            var s = (cfg.AdbSecretFile ?? "").Trim();
            if (s == "") return null;
            // The default lives in the settings folder, wherever that is (next to the exe, or %LOCALAPPDATA% when that is read-only).
            if (string.Equals(s, Config.DefaultAdbSecretFile, StringComparison.OrdinalIgnoreCase)) return Path.Combine(Config.Dir, "adb-key.txt");
            try { return Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Environment.ExpandEnvironmentVariables(s))); }
            catch { return null; }
        }

        private static string _badFileLogged;

        /// <summary>The secret, or null when the file is missing or holds no valid ADB_SECRET line.</summary>
        public static byte[] ReadSecret(string path)
        {
            if (path == null || !File.Exists(path)) return null;
            try
            {
                var b = ParseSecret(File.ReadAllText(path));
                if (b == null && _badFileLogged != path)
                {
                    _badFileLogged = path;
                    Log.Write("ADB gate: " + path + " has no valid ADB_SECRET line (64 hex characters): not used");
                }
                return b;
            }
            catch (Exception ex)
            {
                Log.Write("ADB gate: could not read " + path + ": " + ex.Message);
                return null;
            }
        }

        /// <summary>Whether something accepts a TCP connection at host:port within timeoutMs.</summary>
        public static bool PortAnswers(string host, int port, int timeoutMs)
        {
            try
            {
                using (var s = Open(host, port, timeoutMs)) return s != null;
            }
            catch { return false; }
        }

        /// <summary>A connected socket, started from the adapter on the car's subnet when a VPN would
        /// take the route (as LanPath does for adb); null when nothing answered in time.</summary>
        private static Socket Open(string host, int port, int timeoutMs)
        {
            if (!IPAddress.TryParse(host, out var ip))
            {
                var addrs = Dns.GetHostAddresses(host);
                ip = Array.Find(addrs, a => a.AddressFamily == AddressFamily.InterNetwork) ?? (addrs.Length > 0 ? addrs[0] : null);
                if (ip == null) return null;
            }
            var s = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                var src = LanPath.DirectSource(ip);
                if (src != null) s.Bind(new IPEndPoint(src, 0));
                var ar = s.BeginConnect(ip, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { s.Close(); return null; }
                s.EndConnect(ar); // throws when refused
                return s;
            }
            catch { s.Close(); return null; }
        }

        /// <summary>
        /// One request to the gate. Null when port <paramref name="gatePort"/> did not answer as a
        /// Carkit gate (an older Carkit, or not on the home Wi-Fi). A refusal is a Reply with Ok false.
        /// </summary>
        public static Reply Send(string host, int gatePort, byte[] secret, string op, int minutes, int timeoutMs = 5000) =>
            Send(host, gatePort, secret, op, minutes, out _, timeoutMs);

        /// <param name="why">When null is returned: what happened, for the caller's one log line.</param>
        public static Reply Send(string host, int gatePort, byte[] secret, string op, int minutes, out string why, int timeoutMs = 5000)
        {
            why = "nothing answers on port " + gatePort + " at " + host;
            if (minutes < 1) minutes = 1;
            if (minutes > 240) minutes = 240;
            Socket s;
            try { s = Open(host, gatePort, Math.Min(timeoutMs, 3000)); }
            catch { return null; }
            if (s == null) return null;
            try
            {
                using (var ns = new NetworkStream(s, true))
                {
                    ns.ReadTimeout = timeoutMs;
                    ns.WriteTimeout = timeoutMs;
                    var hello = ReadLine(ns);
                    var h = hello == null ? null : Json(hello);
                    var nonce = h == null ? "" : Str(h, "nonce");
                    if (h == null || Str(h, "app") != "carkit" || !Regex.IsMatch(nonce, "^[0-9a-fA-F]{32}$"))
                    {
                        why = "port " + gatePort + " at " + host + " answered, but not as Carkit";
                        return null;
                    }
                    var line = "{\"op\":\"" + op + "\",\"minutes\":" + minutes + ",\"mac\":\"" + Mac(secret, nonce, op, minutes) + "\"}\n";
                    var bytes = Encoding.UTF8.GetBytes(line);
                    ns.Write(bytes, 0, bytes.Length);
                    ns.Flush();
                    var answer = ReadLine(ns);
                    var a = answer == null ? null : Json(answer);
                    if (a == null) { why = "no reply to \"" + op + "\" from port " + gatePort + " at " + host; return null; }
                    var r = new Reply
                    {
                        Ok = a.TryGetValue("ok", out var ok) && ok is bool b && b,
                        Open = a.TryGetValue("open", out var o) && o is bool ob && ob,
                        Until = a.TryGetValue("until", out var u) ? ToLong(u) : 0,
                        Port = a.TryGetValue("port", out var p) ? (int)ToLong(p) : 0,
                        Error = Str(a, "error"),
                    };
                    if (!r.Ok && r.Error == "") r.Error = "no reason given";
                    return r;
                }
            }
            catch (Exception ex)
            {
                why = "\"" + op + "\" on port " + gatePort + " at " + host + " failed: " + ex.Message;
                return null;
            }
        }

        private static string ReadLine(Stream s)
        {
            var buf = new List<byte>(128);
            var one = new byte[1];
            while (buf.Count < 4096)
            {
                int n = s.Read(one, 0, 1);
                if (n <= 0) return buf.Count > 0 ? Encoding.UTF8.GetString(buf.ToArray()) : null;
                if (one[0] == '\n') return Encoding.UTF8.GetString(buf.ToArray()).TrimEnd('\r');
                buf.Add(one[0]);
            }
            return null;
        }

        private static Dictionary<string, object> Json(string s)
        {
            try { return new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(s) as Dictionary<string, object>; }
            catch { return null; }
        }

        private static string Str(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var v) && v != null ? v.ToString() : "";

        private static long ToLong(object v)
        {
            try { return Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return 0; }
        }

        /// <summary>
        /// The secret file is missing but adb reaches the car: ask Carkit for it once
        /// (content://dev.ex5.carkit.secrets/adb answers ADB_SECRET=&lt;hex&gt;) and write it to the file.
        /// </summary>
        public static bool FetchSecret(Phone p, string path)
        {
            try
            {
                var r = p.Shell("content read --uri content://dev.ex5.carkit.secrets/adb", 15000);
                var secret = ParseSecret(r.Out);
                if (secret == null)
                {
                    Log.Write("ADB gate: the secret file is missing and the car did not hand out a secret (Carkit without ADB on request?)");
                    return false;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, "ADB_SECRET=" + Hex(secret) + "\n", new UTF8Encoding(false));
                Array.Clear(secret, 0, secret.Length);
                Log.Write("ADB gate: fetched the secret from Carkit on the car and saved it to " + path);
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("ADB gate: could not fetch the secret from the car: " + ex.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// One ADB window opened (or found open) through Carkit's gate: kept open with "extend" while
    /// Carstick uses the car, closed with "close" when it disconnects or quits. Thread-safe.
    /// </summary>
    internal sealed class AdbGateSession
    {
        private readonly Config _cfg;
        private readonly Func<bool> _inUse;
        private readonly object _lock = new object();
        private Timer _timer;
        private bool _active;
        private string _host;
        private int _gatePort, _minutes;
        private DateTime _untilUtc;

        /// <param name="inUse">False once nothing uses the car any more: the next extend closes instead.</param>
        public AdbGateSession(Config cfg, Func<bool> inUse)
        {
            _cfg = cfg;
            _inUse = inUse;
        }

        public bool Active { get { lock (_lock) return _active; } }

        /// <summary>Time between two "extend" requests: AdbExtendMinutes, or CARSTICK_TEST_EXTEND_SECONDS in a test copy.</summary>
        private TimeSpan ExtendEvery
        {
            get
            {
                if (AppInfo.IsTest && int.TryParse(Environment.GetEnvironmentVariable("CARSTICK_TEST_EXTEND_SECONDS"), out var s) && s > 0)
                    return TimeSpan.FromSeconds(s);
                return TimeSpan.FromMinutes(Math.Max(1, _cfg.AdbExtendMinutes));
            }
        }

        private static bool Split(string endpoint, out string host, out int port)
        {
            host = null; port = 0;
            int i = (endpoint ?? "").LastIndexOf(':');
            if (i <= 0) return false; // an adb serial such as emulator-5554: no gate
            host = endpoint.Substring(0, i);
            return int.TryParse(endpoint.Substring(i + 1), out port);
        }

        /// <summary>
        /// Before a connect: when the car's ADB port does not answer and a secret exists, asks
        /// Carkit to open it and waits (up to about 15 s) until it answers. True when this opened
        /// a window (the caller closes it again if the connect then fails). Throws a UserError
        /// when Carkit refuses; returns quietly when nobody answers on the gate port.
        /// </summary>
        public bool BeforeConnect(string endpoint, Action<string> log, Func<bool> cancelled)
        {
            if (!Split(endpoint, out var host, out var adbPort)) return false;
            var secret = AdbGate.ReadSecret(AdbGate.SecretPath(_cfg));
            if (secret == null) return false;
            try
            {
                if (AdbGate.PortAnswers(host, adbPort, 1500)) return false; // open already
                if (cancelled != null && cancelled()) throw new OperationCanceledException();
                int gatePort = _cfg.AdbGatePort;
                int minutes = _cfg.AdbOpenMinutes;
                log("Asking the car to open ADB...");
                var r = AdbGate.Send(host, gatePort, secret, "open", minutes, out var why);
                if (r == null)
                {
                    Log.Write("ADB gate: " + why + ": connecting as before");
                    return false;
                }
                if (!r.Ok)
                {
                    Log.Write("ADB gate: the car refused to open ADB: " + r.Error);
                    throw new UserError("The car refused to open ADB: " + r.Error + "\n\n" +
                        "Carkit on the car keeps ADB closed until Carstick asks with the right key, and its key changes when \"New secret\" is used on the car. " +
                        "To fetch the current key: delete " + AdbGate.SecretPath(_cfg) + ", open ADB once with your USB unlock stick, and connect. " +
                        "After 5 wrong keys Carkit refuses everything for 5 minutes.");
                }
                Start(host, gatePort, minutes, r, "opened");
                log("Waiting for the car's ADB to open...");
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!AdbGate.PortAnswers(host, adbPort, 1000))
                {
                    if (cancelled != null && cancelled()) { Close("cancelled"); throw new OperationCanceledException(); }
                    if (DateTime.UtcNow > deadline) { Log.Write("ADB gate: port " + adbPort + " still closed 15 s after the open: connecting anyway"); break; }
                    Thread.Sleep(500);
                }
                return true;
            }
            finally { Array.Clear(secret, 0, secret.Length); }
        }

        /// <summary>
        /// After a connect: fetches a missing secret from the car (once per connect), and takes over
        /// a window Carkit already has open (from an earlier run), so it is extended and closed too.
        /// </summary>
        public void AfterConnect(Phone p, string endpoint)
        {
            if (!Split(endpoint, out var host, out _)) return;
            var path = AdbGate.SecretPath(_cfg);
            if (path == null) return;
            if (!File.Exists(path))
            {
                // Once per connect (one shell command): Carkit may have been installed since the last one.
                if (!AdbGate.FetchSecret(p, path)) return;
            }
            if (Active) return;
            var secret = AdbGate.ReadSecret(path);
            if (secret == null) return;
            try
            {
                var r = AdbGate.Send(host, _cfg.AdbGatePort, secret, "status", _cfg.AdbOpenMinutes);
                if (r == null) return; // an older Carkit, or ADB opened by the USB stick only
                if (!r.Ok) { Log.Write("ADB gate: status refused: " + r.Error); return; }
                if (r.Open && r.UntilUtc > DateTime.UtcNow)
                    Start(host, _cfg.AdbGatePort, _cfg.AdbOpenMinutes, r, "already open, taken over");
            }
            finally { Array.Clear(secret, 0, secret.Length); }
        }

        private void Start(string host, int gatePort, int minutes, AdbGate.Reply r, string how)
        {
            lock (_lock)
            {
                _active = true;
                _host = host;
                _gatePort = gatePort;
                _minutes = minutes;
                _untilUtc = r.Until > 0 ? r.UntilUtc : DateTime.UtcNow.AddMinutes(minutes);
                Log.Write("ADB gate: " + how + " until " + _untilUtc.ToLocalTime().ToString("HH:mm:ss") + ", extended every " + Describe(ExtendEvery));
                Schedule();
            }
        }

        private static string Describe(TimeSpan t) => t.TotalMinutes >= 1 ? (int)t.TotalMinutes + " min" : (int)t.TotalSeconds + " s";

        /// <summary>The next extend: ExtendEvery, but never later than halfway to the end of the window.</summary>
        private void Schedule()
        {
            var every = ExtendEvery;
            var half = TimeSpan.FromTicks(Math.Max(0, (_untilUtc - DateTime.UtcNow).Ticks / 2));
            var due = every < half || half < TimeSpan.FromSeconds(1) ? every : half;
            if (due < TimeSpan.FromSeconds(1)) due = TimeSpan.FromSeconds(1);
            if (_timer == null) _timer = new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(due, Timeout.InfiniteTimeSpan);
        }

        private void Tick()
        {
            bool used;
            try { used = _inUse(); } catch { used = true; }
            if (!used) { Close("not connected any more"); return; }
            string host; int port, minutes;
            lock (_lock)
            {
                if (!_active) return;
                host = _host; port = _gatePort; minutes = _minutes;
            }
            var secret = AdbGate.ReadSecret(AdbGate.SecretPath(_cfg));
            AdbGate.Reply r = null;
            string why = "";
            if (secret != null)
            {
                try { r = AdbGate.Send(host, port, secret, "extend", minutes, out why); }
                finally { Array.Clear(secret, 0, secret.Length); }
            }
            lock (_lock)
            {
                if (!_active) return;
                if (secret == null) Log.Write("ADB gate: the secret file is gone: not extended");
                else if (r == null) Log.Write("ADB gate: extend: " + why + " (tried again later)");
                else if (!r.Ok) Log.Write("ADB gate: extend refused: " + r.Error);
                else
                {
                    if (r.Until > 0) _untilUtc = r.UntilUtc;
                    Log.Write("ADB gate: extended until " + _untilUtc.ToLocalTime().ToString("HH:mm:ss"));
                }
                Schedule();
            }
        }

        /// <summary>Sends "close" when a window is open (disconnect, quit, sleep, a connect that failed). Never throws.</summary>
        /// <param name="quiet">The car stopped answering: the extends stop, and a close nobody answers is not logged.</param>
        public void Close(string why, bool quiet = false)
        {
            string host; int port, minutes;
            lock (_lock)
            {
                if (!_active) return;
                _active = false;
                _timer?.Change(Timeout.Infinite, Timeout.Infinite);
                host = _host; port = _gatePort; minutes = _minutes;
            }
            try
            {
                var secret = AdbGate.ReadSecret(AdbGate.SecretPath(_cfg));
                if (secret == null) { Log.Write("ADB gate: the secret file is gone: ADB not closed (" + why + ")"); return; }
                AdbGate.Reply r;
                string fail;
                try { r = AdbGate.Send(host, port, secret, "close", minutes, out fail, 3000); }
                finally { Array.Clear(secret, 0, secret.Length); }
                if (quiet && r == null) return;
                Log.Write("ADB gate: close (" + why + "): " + (r == null ? fail : r.Ok ? "closed" : "refused: " + r.Error));
            }
            catch (Exception ex) { Log.Write("ADB gate: close failed: " + ex.Message); }
        }
    }
}
