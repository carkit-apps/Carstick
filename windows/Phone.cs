using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Carstick
{
    /// <summary>The car's head unit, reached through adb on our private server port. (The class keeps Phonestick's name.)</summary>
    internal sealed class Phone
    {
        public string Serial;   // adb transport serial: "192.168.1.77:5566", a local relay's "127.0.0.1:N", or "emulator-5554"
        public string SerialNo; // ro.serialno, stable hardware id
        public string Model;

        public static string AdbExe => Tools.Adb ?? throw new UserError(
            "adb was not found. Install it with:\nwinget install Genymobile.scrcpy");

        public static RunResult Adb(string args, int timeoutMs = 60000) => Tools.Run(AdbExe, args, timeoutMs);

        public RunResult Shell(string cmd, int timeoutMs = 60000) =>
            Adb("-s " + Tools.Q(Serial) + " shell " + Tools.Q(cmd), timeoutMs);

        /// <summary>Starting and stopping the shared adb server never overlap.</summary>
        private static readonly object Gate = new object();

        /// <summary>True once this process started its own adb server on AppInfo.AdbPort.</summary>
        private static bool _serverOwned;

        /// <summary>True while anything still needs the adb server (set by the tray app).</summary>
        public static Func<bool> InUse = () => false;

        /// <summary>
        /// Ensures a real adb server is answering on AppInfo.AdbPort. In normal runs, if the
        /// preferred port is taken (by a Windows service, another app, or an excluded port range),
        /// picks another free bindable port and verifies the server speaks the adb protocol.
        /// </summary>
        public static void StartServer()
        {
            lock (Gate)
            {
                if (AppInfo.IsTest)
                {
                    int port = AppInfo.PreferredAdbPort;
                    AppInfo.SetAdbPort(port);
                    if (IsAdbServer(port)) return;
                    if (!CanBindPort(port))
                        throw new UserError("Test adb port " + port + " is in use by another program (not adb).");
                    var tr = Adb("start-server", 30000);
                    if (!IsAdbServer(port))
                    {
                        Log.Write("adb start-server on test port " + port + " failed: " + tr.All);
                        throw new UserError("Could not start the local adb server on port " + port + ".");
                    }
                    _serverOwned = true;
                    return;
                }

                if (_serverOwned && IsAdbServer(AppInfo.AdbPort)) return;
                _serverOwned = false;

                var tried = new HashSet<int>();
                string lastErr = "";
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    int port = PickFreePort(tried, forceEphemeral: attempt >= 2);
                    if (port <= 0) break;
                    tried.Add(port);
                    if (port != AppInfo.PreferredAdbPort)
                        Log.Write("adb port " + AppInfo.PreferredAdbPort + " is unavailable: using port " + port + " instead");
                    AppInfo.SetAdbPort(port);
                    var r = Adb("start-server", 30000);
                    if (IsAdbServer(port))
                    {
                        _serverOwned = true;
                        return;
                    }
                    lastErr = r.All;
                    Log.Write("adb start-server on port " + port + " did not answer: " + lastErr);
                }
                throw new UserError("Could not start the local adb server." +
                    (string.IsNullOrWhiteSpace(lastErr) ? "" : "\n\n" + lastErr));
            }
        }

        /// <summary>Whether our adb server is up and answering the adb protocol.</summary>
        private static bool ServerRunning()
        {
            lock (Gate)
                return (AppInfo.IsTest || _serverOwned) && IsAdbServer(AppInfo.AdbPort);
        }

        private static bool HasTcpListener(int port)
        {
            try
            {
                return IPGlobalProperties.GetIPGlobalProperties()
                    .GetActiveTcpListeners().Any(e => e.Port == port);
            }
            catch { return false; }
        }

        /// <summary>
        /// True only when a real adb server answers "host:version" on 127.0.0.1:<port>.
        /// Distinguishes adb from unrelated services (such as Windows CDPSvc on port 5040)
        /// that accept TCP connections and silently stall adb clients.
        /// </summary>
        internal static bool IsAdbServer(int port)
        {
            if (port <= 0 || !HasTcpListener(port)) return false;
            try
            {
                using (var tcp = new TcpClient())
                {
                    var ar = tcp.BeginConnect(IPAddress.Loopback, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(500)) return false;
                    tcp.EndConnect(ar);
                    tcp.NoDelay = true;
                    using (var s = tcp.GetStream())
                    {
                        s.ReadTimeout = 500;
                        s.WriteTimeout = 500;
                        var req = Encoding.ASCII.GetBytes("000Chost:version");
                        s.Write(req, 0, req.Length);
                        var hdr = new byte[8];
                        if (!ReadExact(s, hdr, 0, 8)) return false;
                        if (hdr[0] != 'O' || hdr[1] != 'K' || hdr[2] != 'A' || hdr[3] != 'Y') return false;
                        if (!int.TryParse(Encoding.ASCII.GetString(hdr, 4, 4),
                            System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture, out int len) || len <= 0 || len > 16)
                            return false;
                        var body = new byte[len];
                        if (!ReadExact(s, body, 0, len)) return false;
                        for (int i = 0; i < len; i++)
                        {
                            byte b = body[i];
                            bool hex = (b >= '0' && b <= '9') || (b >= 'a' && b <= 'f') || (b >= 'A' && b <= 'F');
                            if (!hex) return false;
                        }
                        return true;
                    }
                }
            }
            catch { return false; }
        }

        private static bool ReadExact(NetworkStream s, byte[] buf, int off, int count)
        {
            while (count > 0)
            {
                int n = s.Read(buf, off, count);
                if (n <= 0) return false;
                off += n;
                count -= n;
            }
            return true;
        }

        /// <summary>True when nothing is listening on <paramref name="port"/> and Windows lets us bind 127.0.0.1:<paramref name="port"/> exclusively.</summary>
        private static bool CanBindPort(int port)
        {
            if (port <= 0 || HasTcpListener(port)) return false;
            try
            {
                var l = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
                l.Start();
                l.Stop();
                return true;
            }
            catch { return false; }
        }

        /// <summary>Picks a free, bindable local port: prefers PreferredAdbPort, then nearby ports, then an OS-assigned port.</summary>
        private static int PickFreePort(HashSet<int> skip, bool forceEphemeral)
        {
            if (!forceEphemeral)
            {
                int pref = AppInfo.PreferredAdbPort;
                if (!skip.Contains(pref) && CanBindPort(pref)) return pref;
                for (int p = pref + 1; p <= pref + 17; p++)
                {
                    if (p == 5050 || skip.Contains(p)) continue; // 5050: CDPSvc UDP
                    if (CanBindPort(p)) return p;
                }
            }
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    var l = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
                    l.Start();
                    int p = ((IPEndPoint)l.LocalEndpoint).Port;
                    l.Stop();
                    if (!skip.Contains(p) && !HasTcpListener(p)) return p;
                }
                catch { }
            }
            return 0;
        }

        /// <summary>
        /// Starts the adb server ahead of a likely connect (the panel or the menu was opened): it
        /// takes about two seconds, which the user then does not wait for. Stopped again a little
        /// later if nothing used it.
        /// </summary>
        public static void Prewarm()
        {
            _prewarmedAt = DateTime.UtcNow; // a later panel open pushes the stop back
            if (Interlocked.Exchange(ref _prewarming, 1) == 1) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (!ServerRunning()) StartServer();
                    while (DateTime.UtcNow - _prewarmedAt < TimeSpan.FromSeconds(30)) Thread.Sleep(1000);
                    StopServerIfUnused();
                }
                catch { }
                finally { Volatile.Write(ref _prewarming, 0); }
            });
        }

        private static int _prewarming;
        private static DateTime _prewarmedAt;

        /// <summary>Stops our private adb server: every connection to the phone closes.</summary>
        public static void StopServer()
        {
            lock (Gate)
            {
                try
                {
                    if (Tools.Adb != null && (AppInfo.IsTest || _serverOwned) && IsAdbServer(AppInfo.AdbPort))
                        Adb("kill-server", 15000);
                }
                catch { }
                finally { _serverOwned = false; }
            }
        }

        /// <summary>
        /// Stops the adb server when nothing uses it any more (a mount or a screen session ended).
        /// Checked under the same lock as StartServer, so a connect that just began is never cut.
        /// </summary>
        public static void StopServerIfUnused()
        {
            lock (Gate)
            {
                bool used;
                try { used = InUse(); } catch { used = true; }
                if (used) return;
                try
                {
                    if (Tools.Adb != null && (AppInfo.IsTest || _serverOwned) && IsAdbServer(AppInfo.AdbPort))
                        Adb("kill-server", 15000);
                }
                catch { }
                finally { _serverOwned = false; }
            }
        }

        /// <summary>Every transport the adb server knows, with its state ("device", "unauthorized", "offline").</summary>
        public static List<(string serial, bool usb, string state)> Devices()
        {
            var list = new List<(string, bool, string)>();
            foreach (var line in Adb("devices -l", 20000).Out.Split('\n').Skip(1))
            {
                var parts = line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                list.Add((parts[0], line.Contains(" usb:"), parts[1]));
            }
            return list;
        }

        // What the car said about itself when it was connected (one adb round trip).
        public string Build = "";       // ro.build.display.id
        public string Release = "";     // "11"
        public string Abi = "";
        public int Sdk;
        /// <summary>The Android user in the foreground (10 on the EX5): apps are installed for it.</summary>
        public int User;
        /// <summary>ro.vendor.ecarx.app_verify: "true" when the car checks APK signatures itself, "" when the build has no such property.</summary>
        public string AppVerify = "";
        public bool Debuggable;

        public static Phone Describe(string serial)
        {
            var p = new Phone { Serial = serial };
            var lines = p.Shell("echo s=$(getprop ro.serialno); echo m=$(getprop ro.product.model); echo b=$(getprop ro.build.display.id); " +
                "echo r=$(getprop ro.build.version.release); echo sdk=$(getprop ro.build.version.sdk); echo abi=$(getprop ro.product.cpu.abi); " +
                "echo av=$(getprop ro.vendor.ecarx.app_verify); echo dbg=$(getprop ro.debuggable); echo u=$(am get-current-user)", 20000)
                .Out.Split('\n').Select(l => l.Trim()).ToList();
            string Fact(string key) => lines.Where(l => l.StartsWith(key + "=")).Select(l => l.Substring(key.Length + 1).Trim()).FirstOrDefault() ?? "";
            if (!int.TryParse(Fact("sdk"), out p.Sdk)) return null; // no answer: the link dropped
            p.SerialNo = Fact("s");
            p.Model = Fact("m");
            p.Build = Fact("b");
            p.Release = Fact("r");
            p.Abi = Fact("abi");
            p.AppVerify = Fact("av");
            p.Debuggable = Fact("dbg") == "1";
            int.TryParse(Fact("u"), out p.User);
            return p;
        }

        /// <summary>"192.168.1.77" or "192.168.1.77:5566" (the port is added when missing), or an adb serial such as "emulator-5554".</summary>
        public static string Normalize(string address)
        {
            address = (address ?? "").Trim();
            if (address == "" || IsSerial(address)) return address;
            return address.Contains(":") ? address : address + ":" + AppInfo.CarPort;
        }

        /// <summary>An emulator, for tests: it is already on the adb server's list, nothing to connect.</summary>
        private static bool IsSerial(string address) => Regex.IsMatch(address, @"^emulator-\d+$");

        /// <summary>Why the last Connect returned null: "unauthorized", "refused", "silent" (no answer) or "offline".</summary>
        public static string LastProblem = "";

        /// <summary>
        /// Connects to the car at this address (its adbd listens on a fixed port once the USB apply
        /// stick has run) and asks it who it is. Null when it did not answer in time; LastProblem
        /// then says why.
        /// </summary>
        /// <param name="cancelled">Checked each round: true ends the wait at once (OperationCanceledException).</param>
        public static Phone Connect(string address, int waitMs = 20000, Func<bool> cancelled = null)
        {
            LastProblem = "silent";
            var endpoint = Normalize(address);
            bool serial = IsSerial(endpoint);
            StartServer();
            var deadline = DateTime.UtcNow.AddMilliseconds(waitMs);
            var lastTry = DateTime.MinValue;
            DateTime? offlineSince = null;
            string via = endpoint;
            while (true)
            {
                if (cancelled != null && cancelled()) throw new OperationCanceledException();
                if (!serial && DateTime.UtcNow - lastTry > TimeSpan.FromSeconds(4))
                {
                    lastTry = DateTime.UtcNow;
                    via = LanPath.Endpoint(endpoint); // straight over the local network, past a VPN
                    var r = Adb("connect " + via, 12000);
                    var said = r.All.Trim();
                    Log.Write("adb connect " + endpoint + (via != endpoint ? " (via " + via + ")" : "") + ": " + said);
                    if (said.Contains("refused") || said.Contains("(10061)")) LastProblem = "refused";
                    else if (said.Contains("authenticate")) LastProblem = "unauthorized";
                }
                var d = Devices().FirstOrDefault(x => x.serial == via);
                if (d.serial != null)
                {
                    if (d.state == "device")
                    {
                        var p = Describe(d.serial);
                        if (p != null) { LastProblem = ""; return p; }
                    }
                    else if (d.state == "unauthorized") LastProblem = "unauthorized"; // waiting for "Allow" on the car's screen
                    else if (d.state == "offline")
                    {
                        // A transport still coming up shows offline for a moment: only one that
                        // stays offline is stale, and is dropped so the connect is done again.
                        LastProblem = "offline";
                        if (offlineSince == null) offlineSince = DateTime.UtcNow;
                        else if (DateTime.UtcNow - offlineSince > TimeSpan.FromSeconds(5))
                        {
                            Adb("disconnect " + Tools.Q(d.serial), 10000);
                            offlineSince = null;
                            lastTry = DateTime.MinValue;
                        }
                    }
                }
                if (DateTime.UtcNow > deadline) return null;
                Thread.Sleep(400);
            }
        }

        /// <summary>Whether adb still has this car connected and answering (one local question, nothing sent to the car).</summary>
        public bool Alive()
        {
            try { return Devices().Any(d => d.serial == Serial && d.state == "device"); }
            catch { return false; }
        }

        public void Disconnect()
        {
            if (Serial.Contains(":")) Adb("disconnect " + Tools.Q(Serial), 10000);
        }    }

    /// <summary>An error meant to be shown to the user as is.</summary>
    internal class UserError : Exception
    {
        public UserError(string m) : base(m) { }
    }

    /// <summary>Nothing answered at the car's address (or its ADB port was closed): the store window
    /// then searches the network for it.</summary>
    internal sealed class CarNotFoundError : UserError
    {
        public CarNotFoundError(string m) : base(m) { }
    }

    /// <summary>The connection dropped midway (the car's Wi-Fi blinked, say): worth one more try.</summary>
    internal sealed class PhoneLostError : UserError
    {
        public PhoneLostError(string m) : base(m) { }
    }
}
