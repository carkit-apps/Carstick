using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Carstick
{
    /// <summary>
    /// "Find my car": asks every address of this computer's own local networks whether the car's
    /// adb port is open. Only run when the user asks (Search the network, or Connect when the car
    /// did not answer at its address), and only on private networks of at most 1024 addresses (a
    /// home or a phone hotspot); one short connection attempt per address.
    /// </summary>
    internal static class CarScan
    {
        /// <summary>
        /// Whether a connect to this address may fall back to a search: an IPv4 address (with or
        /// without a port). Not an adb serial (an emulator), and not this computer itself.
        /// </summary>
        public static bool CanSearchFor(string address, out int port)
        {
            port = AppInfo.CarPort;
            var a = (address ?? "").Trim();
            if (a == "") return true;
            int i = a.LastIndexOf(':');
            if (i > 0)
            {
                if (!int.TryParse(a.Substring(i + 1), out var p) || p <= 0 || p > 65535) return false;
                port = p;
                a = a.Substring(0, i);
            }
            if (!IPAddress.TryParse(a, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
            return AppInfo.IsTest || !IPAddress.IsLoopback(ip);
        }

        public static List<string> Find(int port, Func<bool> cancelled)
        {
            var targets = new List<(IPAddress ip, IPAddress from)>();
            var seen = new HashSet<string>();
            // A test copy never looks at the real network: only at the addresses its test names.
            var testOnly = AppInfo.IsTest ? (Environment.GetEnvironmentVariable("CARSTICK_TEST_SCAN") ?? "") : null;
            if (testOnly != null)
                foreach (var s in testOnly.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                    if (IPAddress.TryParse(s, out var tip) && seen.Add(tip.ToString())) targets.Add((tip, IPAddress.Any));
            foreach (var nic in testOnly != null ? new NetworkInterface[0] : NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); } catch { continue; }
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    var a = ua.Address.GetAddressBytes();
                    var m = ua.IPv4Mask.GetAddressBytes();
                    if (!IsPrivate(a)) continue;
                    uint addr = U(a), mask = U(m);
                    uint hosts = ~mask;
                    if (hosts < 2 || hosts > 1023) continue; // a /32 (VPN) has no neighbours; a huge network is not a home
                    uint net = addr & mask;
                    for (uint h = 1; h < hosts; h++)
                    {
                        uint t = net | h;
                        if (t == addr) continue;
                        var ip = new IPAddress(new[] { (byte)(t >> 24), (byte)(t >> 16), (byte)(t >> 8), (byte)t });
                        if (seen.Add(ip.ToString())) targets.Add((ip, ua.Address));
                    }
                }
            }
            var found = new List<string>();
            using (var slots = new SemaphoreSlim(96))
            {
                var tasks = targets.Select(async t =>
                {
                    await slots.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (cancelled != null && cancelled()) return;
                        using (var c = new TcpClient(AddressFamily.InterNetwork))
                        {
                            // From that adapter's own address: straight over the local network, past a VPN.
                            if (!t.from.Equals(IPAddress.Any)) try { c.Client.Bind(new IPEndPoint(t.from, 0)); } catch { }
                            var connect = c.ConnectAsync(t.ip, port);
                            if (await Task.WhenAny(connect, Task.Delay(700)).ConfigureAwait(false) == connect && connect.Status == TaskStatus.RanToCompletion && c.Connected)
                                lock (found) found.Add(t.ip.ToString());
                            else { var ignore = connect.ContinueWith(x => { var e = x.Exception; }, TaskContinuationOptions.OnlyOnFaulted); }
                        }
                    }
                    catch { }
                    finally { slots.Release(); }
                }).ToArray();
                Task.WaitAll(tasks);
            }
            Log.Write("looked for port " + port + " on " + targets.Count + " local addresses: " + found.Count + " found");
            return found.OrderBy(x => U(IPAddress.Parse(x).GetAddressBytes())).ToList();
        }

        private static uint U(byte[] b) => ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];

        private static bool IsPrivate(byte[] a) =>
            a[0] == 10 || (a[0] == 172 && a[1] >= 16 && a[1] <= 31) || (a[0] == 192 && a[1] == 168);
    }
}
