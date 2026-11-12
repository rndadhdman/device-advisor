using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>
/// Listening TCP and UDP endpoints mapped to their owning process and service, cross-referenced with the
/// Windows Firewall rules that apply on the active profile so each one gets a plain "reachable / blocked" verdict.
/// </summary>
internal static class ListenerService
{
    public sealed record FirewallProfile(string Name, bool Enabled, bool DefaultBlockInbound, bool Active);

    public sealed record FirewallRule(string Name, bool Enabled, bool Inbound, bool Allow, int Protocol, string LocalPorts, string RemoteAddresses, string Application, string Service, int Profiles, string Grouping);

    public sealed class FirewallSnapshot
    {
        public List<FirewallProfile> Profiles { get; } = new();
        public List<FirewallRule> Rules { get; } = new();
        public int ActiveMask { get; set; }
        public string? Error { get; set; }
        public bool ActiveEnabled => Profiles.Where(p => p.Active).All(p => p.Enabled) && Profiles.Any(p => p.Active);
        public bool ActiveDefaultBlock => Profiles.Where(p => p.Active).All(p => p.DefaultBlockInbound);
        public string ActiveNames => string.Join(", ", Profiles.Where(p => p.Active).Select(p => p.Name));
    }

    // ------------------------------------------------------------------ listeners
    public static List<ListenerItem> Listeners(FirewallSnapshot fw)
    {
        var items = new List<ListenerItem>();
        items.AddRange(TcpListeners(AF_INET));
        items.AddRange(TcpListeners(AF_INET6));
        items.AddRange(UdpListeners(AF_INET));
        items.AddRange(UdpListeners(AF_INET6));

        var services = ServicesByPid();
        var processes = new Dictionary<int, (string name, string path)>();
        foreach (var p in Process.GetProcesses())
        {
            string path = "";
            try { path = p.MainModule?.FileName ?? ""; } catch { }
            processes[p.Id] = (p.ProcessName, path);
            p.Dispose();
        }
        foreach (var l in items)
        {
            if (processes.TryGetValue(l.Pid, out var pr)) { l.ProcessName = pr.name; l.ProcessPath = pr.path; }
            if (l.Pid == 4) { l.ProcessName = "System"; l.ProcessPath = ""; }
            if (l.Pid == 0) l.ProcessName = "(unknown)";
            if (services.TryGetValue(l.Pid, out var svc)) l.ServiceNames = string.Join(", ", svc);
            l.WellKnown = WellKnownPort(l.Port, l.Protocol);
            l.Signature = l.ProcessPath.Length > 0 ? ProcessService.Signature(l.ProcessPath).text : l.Pid == 4 ? "Windows kernel" : "";
            (l.FirewallVerdict, l.FirewallRules, l.ExposedToNetwork) = Verdict(l, fw);
        }
        // Merge duplicate rows: the same process listening on the v4 and v6 wildcard for one port is one row.
        var merged = new List<ListenerItem>();
        foreach (var g in items.GroupBy(i => (i.Protocol, i.Port, i.Pid)))
        {
            var v4 = g.FirstOrDefault(i => i.LocalAddress == "0.0.0.0");
            var v6 = g.FirstOrDefault(i => i.LocalAddress == "::");
            if (v4 is not null && v6 is not null)
            {
                v4.LocalAddress = "0.0.0.0+::";
                merged.Add(v4);
                merged.AddRange(g.Where(i => i != v4 && i != v6).DistinctBy(i => i.LocalAddress));
            }
            else merged.AddRange(g.DistinctBy(i => i.LocalAddress));
        }
        return merged.OrderBy(i => i.Protocol).ThenBy(i => i.Port).ThenBy(i => i.LocalAddress).ToList();
    }

    private static Dictionary<int, List<string>> ServicesByPid()
    {
        var map = new Dictionary<int, List<string>>();
        try
        {
            foreach (var s in Wmi.Query("SELECT Name, ProcessId FROM Win32_Service WHERE ProcessId <> 0"))
            {
                var pid = Wmi.Int(s, "ProcessId");
                if (!map.TryGetValue(pid, out var list)) map[pid] = list = new List<string>();
                list.Add(Wmi.Str(s, "Name"));
            }
        }
        catch { }
        return map;
    }

    private static bool IsLoopback(string address) => address is "127.0.0.1" or "::1" || address.StartsWith("127.");

    private static bool IsLinkLocalOnly(string address) => address.StartsWith("fe80", StringComparison.OrdinalIgnoreCase);

    private static (string verdict, string rules, bool exposed) Verdict(ListenerItem l, FirewallSnapshot fw)
    {
        if (IsLoopback(l.LocalAddress)) return ("Local only (loopback)", "", false);
        if (fw.Error is not null) return ("Firewall state unknown: " + fw.Error, "", true);
        if (!fw.ActiveEnabled) return ("Firewall off on " + fw.ActiveNames + ": reachable", "", true);

        var proto = l.Protocol == "TCP" ? 6 : 17;
        var matching = fw.Rules.Where(r => r.Enabled && r.Inbound && (r.Profiles & fw.ActiveMask) != 0
                                            && (r.Protocol == 256 || r.Protocol == proto)
                                            && PortMatches(r.LocalPorts, l.Port)
                                            && AppMatches(r, l)).ToList();
        var block = matching.Where(r => !r.Allow).ToList();
        var allow = matching.Where(r => r.Allow).ToList();
        var names = string.Join("; ", matching.Select(r => (r.Allow ? "allow: " : "block: ") + r.Name + (r.RemoteAddresses.Length > 0 && r.RemoteAddresses != "*" ? " (from " + r.RemoteAddresses + ")" : "")).Distinct().Take(6));
        if (block.Count > 0 && allow.Count == 0) return ("Blocked by rule", names, false);
        if (block.Count > 0) return ("Blocked (block rule outranks allow)", names, false);
        if (allow.Count > 0)
        {
            var scoped = allow.All(r => r.RemoteAddresses.Length > 0 && r.RemoteAddresses != "*");
            return (scoped ? "Allowed from " + string.Join(", ", allow.Select(r => r.RemoteAddresses).Distinct()) : "Allowed by rule", names, true);
        }
        return fw.ActiveDefaultBlock ? ("No rule: blocked by default", "", false) : ("No rule: allowed by default", "", true);
    }

    private static bool PortMatches(string localPorts, int port)
    {
        if (string.IsNullOrEmpty(localPorts) || localPorts == "*") return true;
        foreach (var part in localPorts.Split(','))
        {
            var p = part.Trim();
            if (p.Length == 0) continue;
            if (p.Contains('-'))
            {
                var ends = p.Split('-');
                if (ends.Length == 2 && int.TryParse(ends[0], out var a) && int.TryParse(ends[1], out var b) && port >= a && port <= b) return true;
            }
            else if (int.TryParse(p, out var single) && single == port) return true;
            else if (p.Equals("RPC", StringComparison.OrdinalIgnoreCase) && port >= 49152) return true;
            else if (p.Equals("RPC-EPMap", StringComparison.OrdinalIgnoreCase) && port == 135) return true;
            else if (p.Equals("Teredo", StringComparison.OrdinalIgnoreCase) && port == 3544) return true;
            else if (p.Equals("IPHTTPSIn", StringComparison.OrdinalIgnoreCase) && port == 443) return true;
        }
        return false;
    }

    private static bool AppMatches(FirewallRule r, ListenerItem l)
    {
        var appOk = r.Application.Length == 0 || r.Application == "*" || (l.ProcessPath.Length > 0 && string.Equals(Expand(r.Application), l.ProcessPath, StringComparison.OrdinalIgnoreCase))
                    || (r.Application.Equals("System", StringComparison.OrdinalIgnoreCase) && l.Pid == 4);
        var svcOk = r.Service.Length == 0 || r.Service == "*" || l.ServiceNames.Split(", ", StringSplitOptions.RemoveEmptyEntries).Any(s => s.Equals(r.Service, StringComparison.OrdinalIgnoreCase));
        return appOk && svcOk;
    }

    private static string Expand(string path)
    {
        var s = Environment.ExpandEnvironmentVariables(path);
        // Firewall rules often use %SystemRoot% (expanded above) or "System32" paths with different casing; both are normalised by the case-insensitive compare.
        return s;
    }

    // ------------------------------------------------------------------ firewall
    public static FirewallSnapshot Firewall()
    {
        var snap = new FirewallSnapshot();
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2") ?? throw new InvalidOperationException("Windows Firewall COM interface not available.");
            dynamic policy = Activator.CreateInstance(type)!;
            int active = policy.CurrentProfileTypes;
            snap.ActiveMask = active;
            foreach (var (mask, name) in new[] { (1, "Domain"), (2, "Private"), (4, "Public") })
            {
                bool enabled = false, defaultBlock = true;
                try { enabled = policy.FirewallEnabled[mask]; } catch { }
                try { defaultBlock = (int)policy.DefaultInboundAction[mask] == 0; } catch { } // NET_FW_ACTION_BLOCK = 0, NET_FW_ACTION_ALLOW = 1
                snap.Profiles.Add(new FirewallProfile(name, enabled, defaultBlock, (active & mask) != 0));
            }
            foreach (dynamic r in policy.Rules)
            {
                try
                {
                    snap.Rules.Add(new FirewallRule(
                        (string?)r.Name ?? "", (bool)r.Enabled, (int)r.Direction == 1, (int)r.Action == 1, (int)r.Protocol,
                        (string?)r.LocalPorts ?? "", (string?)r.RemoteAddresses ?? "", (string?)r.ApplicationName ?? "", (string?)r.ServiceName ?? "",
                        (int)r.Profiles, (string?)r.Grouping ?? ""));
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            snap.Error = ex.Message;
        }
        return snap;
    }

    /// <summary>Adds an inbound block rule for one listener (port + program) so it is unreachable from the network.</summary>
    public static Task<ActionResult> BlockAsync(ListenerItem l)
    {
        var name = $"Device Advisor: block {l.ProcessName} {l.Protocol} {l.Port}";
        var args = $"advfirewall firewall add rule name=\"{name}\" dir=in action=block protocol={l.Protocol} localport={l.Port}" + (l.ProcessPath.Length > 0 ? $" program=\"{l.ProcessPath}\"" : "") + " enable=yes";
        return ManagementService.RunAsync("netsh.exe", args, 60);
    }

    public static Task<ActionResult> UnblockAsync(ListenerItem l)
    {
        var name = $"Device Advisor: block {l.ProcessName} {l.Protocol} {l.Port}";
        return ManagementService.RunAsync("netsh.exe", $"advfirewall firewall delete rule name=\"{name}\"", 60);
    }

    public static string BlockRuleName(ListenerItem l) => $"Device Advisor: block {l.ProcessName} {l.Protocol} {l.Port}";

    // ------------------------------------------------------------------ well-known ports
    public static string WellKnownPort(int port, string protocol)
    {
        if (protocol == "UDP")
            return port switch
            {
                53 => "DNS", 67 => "DHCP server", 68 => "DHCP client", 69 => "TFTP", 123 => "NTP", 137 => "NetBIOS name", 138 => "NetBIOS datagram",
                161 => "SNMP", 500 => "IKE (VPN)", 1900 => "SSDP / UPnP", 3389 => "RDP (UDP)", 3544 => "Teredo", 3702 => "WS-Discovery", 4500 => "IPsec NAT-T",
                5050 => "mDNS responder", 5353 => "mDNS", 5355 => "LLMNR", 5040 => "Connected Devices", 1194 => "OpenVPN", 51820 => "WireGuard", 27036 => "Steam", 88 => "Kerberos",
                _ => ""
            };
        return port switch
        {
            21 => "FTP", 22 => "SSH", 23 => "Telnet", 25 => "SMTP", 53 => "DNS", 80 => "HTTP", 88 => "Kerberos", 110 => "POP3", 135 => "RPC endpoint mapper", 139 => "NetBIOS session",
            143 => "IMAP", 389 => "LDAP", 443 => "HTTPS", 445 => "SMB", 465 => "SMTPS", 587 => "SMTP submission", 593 => "RPC over HTTP", 636 => "LDAPS", 902 => "VMware",
            993 => "IMAPS", 995 => "POP3S", 1433 => "SQL Server", 1434 => "SQL Browser", 1521 => "Oracle", 1723 => "PPTP", 2179 => "Hyper-V VMConnect", 2375 => "Docker (plain)", 2376 => "Docker TLS",
            3000 => "Dev server", 3306 => "MySQL", 3389 => "Remote Desktop", 5000 => "Dev server", 5040 => "Connected Devices Platform", 5060 => "SIP", 5357 => "WSD HTTP", 5432 => "PostgreSQL",
            5900 => "VNC", 5985 => "WinRM (HTTP)", 5986 => "WinRM (HTTPS)", 6379 => "Redis", 7680 => "Delivery Optimization", 8000 => "HTTP alt", 8080 => "HTTP proxy / alt", 8443 => "HTTPS alt",
            9100 => "Printer raw", 9200 => "Elasticsearch", 11211 => "Memcached", 27017 => "MongoDB", 47001 => "WinRM listener", 49664 or 49665 or 49666 or 49667 or 49668 or 49669 or 49670 => "RPC dynamic",
            _ => port >= 49152 ? "Dynamic / RPC" : ""
        };
    }

    /// <summary>Ports that should not be reachable from an untrusted network.</summary>
    public static bool IsRisky(int port, string protocol) => protocol == "TCP"
        ? port is 21 or 23 or 135 or 139 or 445 or 1433 or 1434 or 1521 or 2375 or 3306 or 3389 or 5432 or 5900 or 5985 or 5986 or 6379 or 9200 or 11211 or 27017
        : port is 137 or 138 or 161 or 1900 or 5355;

    // ------------------------------------------------------------------ iphlpapi
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_LISTENER = 3;
    private const int UDP_TABLE_OWNER_PID = 1;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tableClass, uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID { public uint state; public uint localAddr; public uint localPort; public uint remoteAddr; public uint remotePort; public uint owningPid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] localAddr; public uint localScopeId; public uint localPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] remoteAddr; public uint remoteScopeId; public uint remotePort; public uint state; public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDPROW_OWNER_PID { public uint localAddr; public uint localPort; public uint owningPid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDP6ROW_OWNER_PID { [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] localAddr; public uint localScopeId; public uint localPort; public uint owningPid; }

    private static int Port(uint netOrder) => (int)(((netOrder & 0xFF) << 8) | ((netOrder >> 8) & 0xFF));

    private static List<ListenerItem> TcpListeners(int family)
    {
        var list = new List<ListenerItem>();
        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, true, family, TCP_TABLE_OWNER_PID_LISTENER, 0);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, true, family, TCP_TABLE_OWNER_PID_LISTENER, 0) != 0) return list;
            var count = Marshal.ReadInt32(buffer);
            var row = buffer + 4;
            for (var i = 0; i < count; i++)
            {
                if (family == AF_INET)
                {
                    var r = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(row);
                    list.Add(new ListenerItem { Protocol = "TCP", LocalAddress = new IPAddress(r.localAddr).ToString(), Port = Port(r.localPort), Pid = (int)r.owningPid });
                    row += Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
                }
                else
                {
                    var r = Marshal.PtrToStructure<MIB_TCP6ROW_OWNER_PID>(row);
                    list.Add(new ListenerItem { Protocol = "TCP", LocalAddress = new IPAddress(r.localAddr, r.localScopeId).ToString(), Port = Port(r.localPort), Pid = (int)r.owningPid });
                    row += Marshal.SizeOf<MIB_TCP6ROW_OWNER_PID>();
                }
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return list;
    }

    private static List<ListenerItem> UdpListeners(int family)
    {
        var list = new List<ListenerItem>();
        var size = 0;
        GetExtendedUdpTable(IntPtr.Zero, ref size, true, family, UDP_TABLE_OWNER_PID, 0);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedUdpTable(buffer, ref size, true, family, UDP_TABLE_OWNER_PID, 0) != 0) return list;
            var count = Marshal.ReadInt32(buffer);
            var row = buffer + 4;
            for (var i = 0; i < count; i++)
            {
                if (family == AF_INET)
                {
                    var r = Marshal.PtrToStructure<MIB_UDPROW_OWNER_PID>(row);
                    list.Add(new ListenerItem { Protocol = "UDP", LocalAddress = new IPAddress(r.localAddr).ToString(), Port = Port(r.localPort), Pid = (int)r.owningPid });
                    row += Marshal.SizeOf<MIB_UDPROW_OWNER_PID>();
                }
                else
                {
                    var r = Marshal.PtrToStructure<MIB_UDP6ROW_OWNER_PID>(row);
                    list.Add(new ListenerItem { Protocol = "UDP", LocalAddress = new IPAddress(r.localAddr, r.localScopeId).ToString(), Port = Port(r.localPort), Pid = (int)r.owningPid });
                    row += Marshal.SizeOf<MIB_UDP6ROW_OWNER_PID>();
                }
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return list;
    }

    public static string AddressText(string address) => address switch
    {
        "0.0.0.0+::" => "Any (IPv4 + IPv6)",
        "0.0.0.0" => "Any IPv4",
        "::" => "Any IPv6",
        "127.0.0.1" => "Loopback",
        "::1" => "Loopback (v6)",
        _ => Regex.Replace(address, "%.*$", "")
    };
}
