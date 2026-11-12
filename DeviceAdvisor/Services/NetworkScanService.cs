using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>
/// A local-network scanner in the spirit of Advanced IP Scanner: sweeps an IPv4 range, pings each
/// address, resolves the host name, reads the MAC via ARP, looks up the vendor from the OUI prefix
/// and probes a handful of common TCP ports. Everything is passive discovery; nothing is changed.
/// </summary>
public static class NetworkScanService
{
    // Common ports probed on each live host, with a short label.
    private static readonly (int port, string label)[] Ports =
    {
        (21, "FTP"), (22, "SSH"), (23, "Telnet"), (53, "DNS"), (80, "HTTP"), (135, "RPC"), (139, "NetBIOS"),
        (443, "HTTPS"), (445, "SMB"), (515, "LPD"), (554, "RTSP"), (631, "IPP"), (1883, "MQTT"), (3389, "RDP"),
        (5000, "UPnP"), (5357, "WSD"), (8000, "HTTP-alt"), (8080, "HTTP-alt"), (8443, "HTTPS-alt"), (9100, "JetDirect"), (32400, "Plex")
    };

    public static string PortLabel(int port)
    {
        var match = Ports.FirstOrDefault(p => p.port == port);
        return match.label is null ? port.ToString() : $"{port} ({match.label})";
    }

    public sealed record Subnet(string AdapterName, string LocalIp, string Mask, string Gateway, uint Network, uint Broadcast, int HostCount)
    {
        public string Cidr => LocalIp + "/" + MaskToPrefix(Mask);
        public string Range => Ip(Network + 1) + " – " + Ip(Broadcast - 1);
    }

    // ------------------------------------------------------------------ subnet discovery
    public static List<Subnet> LocalSubnets()
    {
        var result = new List<Subnet>();
        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); }
        catch { return result; }

        foreach (var nic in nics)
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch { continue; }

            foreach (var addr in props.UnicastAddresses)
            {
                if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IPAddress.IsLoopback(addr.Address)) continue;
                var mask = addr.IPv4Mask;
                if (mask is null || Equals(mask, IPAddress.Any)) continue;
                var prefix = MaskToPrefix(mask.ToString());
                if (prefix < 20) continue; // don't sweep enormous ranges

                var ip = ToUint(addr.Address);
                var m = ToUint(mask);
                var network = ip & m;
                var broadcast = network | ~m;
                var hosts = (int)(broadcast - network - 1);
                if (hosts <= 0 || hosts > 4096) continue;
                var gw = props.GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "";
                if (result.Any(r => r.Network == network)) continue;
                result.Add(new Subnet(nic.Name, addr.Address.ToString(), mask.ToString(), gw, network, broadcast, hosts));
            }
        }
        return result;
    }

    // ------------------------------------------------------------------ scan
    public static async Task<List<HostItem>> ScanAsync(Subnet subnet, bool scanPorts, IProgress<string> progress, CancellationToken ct)
    {
        var localIps = LocalSubnets().Select(s => s.LocalIp).ToHashSet();
        var addresses = new List<uint>();
        for (var a = subnet.Network + 1; a < subnet.Broadcast; a++) addresses.Add(a);

        var found = new System.Collections.Concurrent.ConcurrentBag<HostItem>();
        var done = 0;
        var alive = 0;
        using var gate = new SemaphoreSlim(64);

        progress.Report($"Pinging {addresses.Count} addresses on {subnet.Cidr}…");
        var tasks = addresses.Select(async ipNum =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var ip = Ip(ipNum);
                var host = await ProbeAsync(ip, ipNum, subnet, localIps, scanPorts, ct).ConfigureAwait(false);
                if (host is not null)
                {
                    found.Add(host);
                    var n = Interlocked.Increment(ref alive);
                    progress.Report($"{n} host(s) found · {Interlocked.CompareExchange(ref done, 0, 0)} of {addresses.Count} scanned…");
                }
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                var d = Interlocked.Increment(ref done);
                if (d % 16 == 0) progress.Report($"{alive} host(s) found · {d} of {addresses.Count} scanned…");
                gate.Release();
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Resolve host names (best-effort, bounded) for the hosts that don't have one yet.
        var live = found.ToList();
        progress.Report($"Resolving names for {live.Count} host(s)…");
        using var nameGate = new SemaphoreSlim(32);
        await Task.WhenAll(live.Where(h => h.HostName.Length == 0).Select(async h =>
        {
            await nameGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(1200);
                var entry = await Dns.GetHostEntryAsync(h.Ip, cts.Token).ConfigureAwait(false);
                h.HostName = entry.HostName;
            }
            catch { }
            finally { nameGate.Release(); }
        })).ConfigureAwait(false);

        return live.OrderBy(h => h.IpSort).ToList();
    }

    private static async Task<HostItem?> ProbeAsync(string ip, uint ipNum, Subnet subnet, HashSet<string> localIps, bool scanPorts, CancellationToken ct)
    {
        long rtt = -1;
        var isLocal = localIps.Contains(ip);
        if (!isLocal)
        {
            using var ping = new Ping();
            try
            {
                var reply = await ping.SendPingAsync(ip, 900).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success) rtt = reply.RoundtripTime;
            }
            catch { }
        }

        var mac = Arp(ipNum);
        // A host counts as present if it answered ping, or ARP resolved a MAC (some hosts drop ICMP but still ARP).
        if (!isLocal && rtt < 0 && mac.Length == 0)
        {
            // Last chance: a quick connect to a very common port catches ping-silent hosts.
            if (scanPorts && await QuickAliveAsync(ip, ct).ConfigureAwait(false))
                rtt = 0;
            else
                return null;
        }

        var host = new HostItem
        {
            Ip = ip,
            IpSort = ipNum,
            PingMs = rtt,
            Alive = true,
            Mac = mac,
            Vendor = mac.Length > 0 ? OuiVendor.Lookup(mac) : "",
            IsThisDevice = isLocal,
            IsGateway = ip == subnet.Gateway
        };
        if (isLocal)
        {
            host.HostName = Dns.GetHostName();
            host.PingMs = 0;
            if (host.Mac.Length == 0) host.Mac = LocalMac(subnet.AdapterName);
            if (host.Vendor.Length == 0 && host.Mac.Length > 0) host.Vendor = OuiVendor.Lookup(host.Mac);
        }

        if (scanPorts)
            host.OpenPorts = await ScanPortsAsync(ip, ct).ConfigureAwait(false);
        return host;
    }

    private static async Task<bool> QuickAliveAsync(string ip, CancellationToken ct)
    {
        foreach (var port in new[] { 445, 139, 80, 443 })
            if (await PortOpenAsync(ip, port, 250, ct).ConfigureAwait(false)) return true;
        return false;
    }

    private static async Task<List<int>> ScanPortsAsync(string ip, CancellationToken ct)
    {
        var open = new System.Collections.Concurrent.ConcurrentBag<int>();
        await Task.WhenAll(Ports.Select(async p =>
        {
            if (await PortOpenAsync(ip, p.port, 600, ct).ConfigureAwait(false)) open.Add(p.port);
        })).ConfigureAwait(false);
        return open.OrderBy(x => x).ToList();
    }

    private static async Task<bool> PortOpenAsync(string ip, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await client.ConnectAsync(ip, port, cts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------ ARP (iphlpapi)
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref uint macAddrLen);

    private static string Arp(uint ipNetworkOrder)
    {
        try
        {
            var mac = new byte[6];
            var len = (uint)mac.Length;
            // SendARP takes the address in network byte order (same layout as IPAddress bytes).
            var dest = ToNetworkOrder(ipNetworkOrder);
            if (SendARP(dest, 0, mac, ref len) != 0 || len == 0) return "";
            if (mac.Take((int)len).All(b => b == 0)) return "";
            return string.Join(":", mac.Take((int)Math.Min(6, len)).Select(b => b.ToString("X2")));
        }
        catch { return ""; }
    }

    private static string LocalMac(string adapterName)
    {
        try
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == adapterName);
            var bytes = nic?.GetPhysicalAddress().GetAddressBytes();
            return bytes is { Length: > 0 } ? string.Join(":", bytes.Select(b => b.ToString("X2"))) : "";
        }
        catch { return ""; }
    }

    // ------------------------------------------------------------------ helpers
    private static uint ToUint(IPAddress addr)
    {
        var b = addr.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static uint ToNetworkOrder(uint hostOrder) =>
        ((hostOrder & 0xFF) << 24) | ((hostOrder & 0xFF00) << 8) | ((hostOrder & 0xFF0000) >> 8) | ((hostOrder & 0xFF000000) >> 24);

    public static string Ip(uint value) => $"{(value >> 24) & 0xFF}.{(value >> 16) & 0xFF}.{(value >> 8) & 0xFF}.{value & 0xFF}";

    private static int MaskToPrefix(string mask)
    {
        if (!IPAddress.TryParse(mask, out var m)) return 24;
        var bits = ToUint(m);
        var count = 0;
        for (var i = 0; i < 32; i++) if ((bits & (1u << (31 - i))) != 0) count++; else break;
        return count;
    }

    // ------------------------------------------------------------------ Wake-on-LAN
    public static ActionResult WakeOnLan(string mac)
    {
        try
        {
            var bytes = mac.Split(':', '-').Select(b => Convert.ToByte(b, 16)).ToArray();
            if (bytes.Length != 6) return ActionResult.Failure("The MAC address is not valid.");
            var packet = new byte[102];
            for (var i = 0; i < 6; i++) packet[i] = 0xFF;
            for (var i = 1; i <= 16; i++) Array.Copy(bytes, 0, packet, i * 6, 6);
            using var client = new UdpClient { EnableBroadcast = true };
            client.Send(packet, packet.Length, new IPEndPoint(IPAddress.Broadcast, 9));
            client.Send(packet, packet.Length, new IPEndPoint(IPAddress.Broadcast, 7));
            return ActionResult.Success("A wake-on-LAN magic packet was broadcast to " + mac + ". The device wakes only if it supports and has enabled Wake on LAN.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }
}
