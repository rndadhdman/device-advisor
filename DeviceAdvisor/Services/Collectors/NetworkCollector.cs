using System.Net.NetworkInformation;
using System.Net.Sockets;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class NetworkCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("network", "Network", "", "Adapters, IP configuration, DNS, mapped drives and shares");

        var wmiAdapters = Wmi.Query("SELECT * FROM Win32_NetworkAdapter WHERE PhysicalAdapter = TRUE OR NetConnectionID <> NULL");
        var configs = Wmi.Query("SELECT * FROM Win32_NetworkAdapterConfiguration");

        NetworkInterface[] nics;
        try
        {
            nics = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            nics = Array.Empty<NetworkInterface>();
        }

        var interesting = nics
            .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
            .OrderByDescending(n => n.OperationalStatus == OperationalStatus.Up)
            .ThenBy(n => n.Name)
            .ToList();

        // ---- Connectivity summary ----
        var primary = interesting.FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().GatewayAddresses.Count > 0)
                      ?? interesting.FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up);
        var summary = s.AddCard("Connectivity");
        if (primary is not null)
        {
            var props = primary.GetIPProperties();
            var ipv4 = props.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => a.Address.ToString()).ToList();
            var gw = props.GatewayAddresses.Select(g => g.Address.ToString()).Where(g => g != "0.0.0.0").ToList();
            var dns = props.DnsAddresses.Select(d => d.ToString()).ToList();
            p.PrimaryIp = ipv4.FirstOrDefault() ?? "";
            summary.Add("Primary adapter", primary.Name)
                .Add("Adapter type", TypeName(primary.NetworkInterfaceType))
                .Add("IPv4 address", string.Join(", ", ipv4))
                .Add("Default gateway", string.Join(", ", gw))
                .Add("DNS servers", string.Join(", ", dns))
                .Add("DNS suffix", props.DnsSuffix)
                .Add("Link speed", Speed(primary.Speed))
                .Add("MAC address", FormatMac(primary.GetPhysicalAddress()));
        }
        else
        {
            summary.Add("Status", "No active network connection detected", RowStatus.Warning);
        }
        try
        {
            summary.Add("Network available", Fmt.YesNo(NetworkInterface.GetIsNetworkAvailable()));
            summary.Add("Host name", System.Net.Dns.GetHostName());
        }
        catch
        {
        }
        var domain = IPGlobalProperties.GetIPGlobalProperties();
        try
        {
            summary.Add("Domain name", domain.DomainName);
        }
        catch
        {
        }

        // ---- Adapter table ----
        var table = new InfoTable("Adapter", "Type", "Status", "Speed", "MAC address", "IPv4", "DHCP", "Description")
        {
            ColumnWeights = new[] { 1.3, 0.8, 0.7, 0.8, 1.2, 1.1, 0.5, 2.0 }
        };
        var activeCount = 0;
        foreach (var n in interesting)
        {
            var props = n.GetIPProperties();
            var ipv4 = props.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => a.Address.ToString()).ToList();
            var up = n.OperationalStatus == OperationalStatus.Up;
            if (up && ipv4.Count > 0) activeCount++;
            string dhcp;
            try
            {
                dhcp = Fmt.YesNo(n.Supports(NetworkInterfaceComponent.IPv4) && props.GetIPv4Properties().IsDhcpEnabled);
            }
            catch
            {
                dhcp = "";
            }
            var wmiAdapter = wmiAdapters.FirstOrDefault(a => string.Equals(Wmi.Str(a, "NetConnectionID"), n.Name, StringComparison.OrdinalIgnoreCase));
            var adapterItem = new AdapterItem
            {
                Name = n.Name,
                Description = n.Description,
                Id = n.Id,
                Mac = FormatMac(n.GetPhysicalAddress()),
                Type = TypeName(n.NetworkInterfaceType),
                Status = up ? "Up" : n.OperationalStatus.ToString(),
                Ipv4 = string.Join(", ", ipv4),
                Ipv6 = string.Join(", ", props.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6 && !a.Address.IsIPv6LinkLocal).Select(a => a.Address.ToString())),
                Gateway = string.Join(", ", props.GatewayAddresses.Select(g => g.Address.ToString())),
                Dns = string.Join(", ", props.DnsAddresses.Select(d => d.ToString())),
                Dhcp = dhcp,
                Speed = up ? Speed(n.Speed) : "",
                Manufacturer = Wmi.Str(wmiAdapter, "Manufacturer"),
                DnsSuffix = props.DnsSuffix
            };
            table.Add(adapterItem, RowStatus.None,
                n.Name,
                adapterItem.Type,
                adapterItem.Status,
                adapterItem.Speed,
                adapterItem.Mac,
                adapterItem.Ipv4,
                dhcp,
                n.Description);
        }
        s.AddCard("Network adapters", $"{interesting.Count} adapter(s), {activeCount} connected").Table = table;

        // ---- Detail card per connected adapter ----
        foreach (var n in interesting.Where(n => n.OperationalStatus == OperationalStatus.Up))
        {
            var props = n.GetIPProperties();
            var ipv4 = props.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).ToList();
            if (ipv4.Count == 0) continue;
            var ipv6 = props.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6 && !a.Address.IsIPv6LinkLocal).Select(a => a.Address.ToString()).ToList();
            var wmi = wmiAdapters.FirstOrDefault(a => string.Equals(Wmi.Str(a, "NetConnectionID"), n.Name, StringComparison.OrdinalIgnoreCase))
                      ?? wmiAdapters.FirstOrDefault(a => FormatMac(a) == FormatMac(n.GetPhysicalAddress()));
            var cfg = wmi is null ? null : configs.FirstOrDefault(c => Wmi.Int(c, "Index") == Wmi.Int(wmi, "Index"));

            var card = s.AddCard(n.Name, n.Description);
            card.Add("IPv4 address", string.Join(", ", ipv4.Select(a => a.Address.ToString())))
                .Add("Subnet mask", string.Join(", ", ipv4.Select(a => a.IPv4Mask?.ToString()).Where(m => m is not null)))
                .Add("Default gateway", string.Join(", ", props.GatewayAddresses.Select(g => g.Address.ToString())))
                .Add("DNS servers", string.Join(", ", props.DnsAddresses.Select(d => d.ToString())))
                .Add("IPv6 address", string.Join(", ", ipv6))
                .Add("DHCP enabled", Fmt.YesNo(Wmi.Bool(cfg, "DHCPEnabled")))
                .Add("DHCP server", Wmi.Str(cfg, "DHCPServer"))
                .Add("DHCP lease obtained", Fmt.DateTime(Wmi.Date(cfg, "DHCPLeaseObtained")))
                .Add("DHCP lease expires", Fmt.DateTime(Wmi.Date(cfg, "DHCPLeaseExpires")))
                .Add("DNS suffix", props.DnsSuffix)
                .Add("MAC address", FormatMac(n.GetPhysicalAddress()))
                .Add("Manufacturer", Wmi.Str(wmi, "Manufacturer"))
                .Add("Link speed", Speed(n.Speed))
                .Add("WINS servers", Fmt.Join(Wmi.Str(cfg, "WINSPrimaryServer"), Wmi.Str(cfg, "WINSSecondaryServer")))
                .Add("NetBIOS over TCP/IP", Wmi.Int(cfg, "TcpipNetbiosOptions") switch { 0 => "Default (DHCP)", 1 => "Enabled", 2 => "Disabled", _ => "" })
                .Add("Interface GUID", n.Id);
        }

        // ---- Mapped drives and shares ----
        var mapped = Wmi.Query("SELECT DeviceID, ProviderName, VolumeName FROM Win32_LogicalDisk WHERE DriveType = 4");
        if (mapped.Count > 0)
        {
            var t = new InfoTable("Drive", "Network path", "Label");
            foreach (var m in mapped) t.Add(Wmi.Str(m, "DeviceID"), Wmi.Str(m, "ProviderName"), Wmi.Str(m, "VolumeName"));
            s.AddCard("Mapped network drives").Table = t;
        }

        var shares = Wmi.Query("SELECT Name, Path, Description, Type FROM Win32_Share");
        if (shares.Count > 0)
        {
            var t = new InfoTable("Share", "Path", "Type", "Description") { ColumnWeights = new[] { 1, 2, 1, 1.5 } };
            foreach (var sh in shares.OrderBy(x => Wmi.Str(x, "Name")))
            {
                var type = Wmi.ULong(sh, "Type") switch
                {
                    0 => "Disk",
                    1 => "Print queue",
                    2 => "Device",
                    3 => "IPC",
                    2147483648 => "Disk (admin)",
                    2147483649 => "Print (admin)",
                    2147483650 => "Device (admin)",
                    2147483651 => "IPC (admin)",
                    _ => ""
                };
                t.Add(Wmi.Str(sh, "Name"), Wmi.Str(sh, "Path"), type, Wmi.Str(sh, "Description"));
            }
            s.AddCard("Network shares").Table = t;
        }

        // ---- Wi-Fi profiles ----
        var wifi = NetworkTools.WifiProfiles();
        if (wifi.Count > 0)
        {
            var t = new InfoTable("Network", "Security", "Cipher", "Connect", "Scope", "Interface") { ColumnWeights = new[] { 1.8, 1.2, 0.8, 1.0, 0.9, 1.3 } };
            foreach (var w in wifi.OrderBy(w => w.Name))
                t.Add(w, w.Authentication.Contains("Open", StringComparison.OrdinalIgnoreCase) || w.Authentication.Contains("WEP", StringComparison.OrdinalIgnoreCase) ? RowStatus.Warning : RowStatus.None,
                    w.Name, w.Authentication, w.Cipher, w.ConnectionMode, w.AllUsers ? "All users" : "Current user", w.Interface);
            var c = s.AddCard(WifiCardTitle, $"{wifi.Count} saved network(s)");
            c.Table = t;
            c.Note = "Double-click a network to reveal its saved password, export the profile or forget it.";
        }

        // ---- Tools (actions attached by the page) ----
        var tools = s.AddCard(ToolsCardTitle, "Ping, traceroute and DNS lookup run in the background");
        tools.Add("Default gateway", primary is null ? "" : string.Join(", ", primary.GetIPProperties().GatewayAddresses.Select(g => g.Address.ToString())))
            .Add("DNS servers", primary is null ? "" : string.Join(", ", primary.GetIPProperties().DnsAddresses.Select(d => d.ToString())))
            .Add("Host name", Environment.MachineName);
        tools.Note = "Results appear in the Activity panel. The adapter blade offers the same tools pre-filled with that adapter's gateway.";

        s.Summary = primary is null ? "No active connection" : $"{primary.Name} · {p.PrimaryIp}";
        return s;
    }

    public const string WifiCardTitle = "Wi-Fi profiles";
    public const string ToolsCardTitle = "Network tools";

    private static string FormatMac(PhysicalAddress? addr)
    {
        if (addr is null) return "";
        var bytes = addr.GetAddressBytes();
        return bytes.Length == 0 ? "" : string.Join(":", bytes.Select(b => b.ToString("X2")));
    }

    private static string FormatMac(System.Management.ManagementBaseObject a) => Wmi.Str(a, "MACAddress");

    private static string Speed(long bps)
    {
        if (bps <= 0 || bps == long.MaxValue) return "";
        if (bps >= 1_000_000_000) return (bps / 1_000_000_000.0).ToString("0.#") + " Gbps";
        if (bps >= 1_000_000) return (bps / 1_000_000.0).ToString("0.#") + " Mbps";
        return (bps / 1000.0).ToString("0.#") + " Kbps";
    }

    private static string TypeName(NetworkInterfaceType t) => t switch
    {
        NetworkInterfaceType.Ethernet or NetworkInterfaceType.Ethernet3Megabit or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.GigabitEthernet => "Ethernet",
        NetworkInterfaceType.Wireless80211 => "Wi-Fi",
        NetworkInterfaceType.Ppp => "PPP / VPN",
        NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => "Mobile broadband",
        NetworkInterfaceType.Tunnel => "Tunnel",
        NetworkInterfaceType.Loopback => "Loopback",
        _ => t.ToString()
    };
}
