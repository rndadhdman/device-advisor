using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class NetworkScanCollector
{
    public const string ResultsCardTitle = "Discovered hosts";

    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("netscan", "Network scan", "", "Discover the other devices on your local network: IP, host name, MAC, vendor and open ports");

        var subnets = NetworkScanService.LocalSubnets();
        var subnetCard = s.AddCard("Local networks", subnets.Count == 0 ? "No scannable IPv4 network found" : $"{subnets.Count} network(s) available to scan");
        if (subnets.Count == 0)
        {
            subnetCard.Add("Status", "No active IPv4 network with a /20 or smaller subnet was found. Connect to a network and refresh.", RowStatus.Info);
        }
        else
        {
            foreach (var sub in subnets)
                subnetCard.Add(sub.AdapterName, $"{sub.Cidr}  ·  {sub.HostCount} addresses  ·  gateway {(sub.Gateway.Length > 0 ? sub.Gateway : "none")}");
            subnetCard.Note = "Use Scan network to sweep the primary subnet. A scan pings every address, resolves names, reads MAC addresses and probes common ports; it runs in the background and can be cancelled.";
        }

        // Placeholder; the Network scan page replaces this after a sweep.
        s.AddCard(ResultsCardTitle, "Not scanned yet")
            .Add("Status", "Scan the network to list every device that responds, with its IP, host name, MAC address, manufacturer and open ports.", RowStatus.Info);

        s.Summary = subnets.Count == 0 ? "No scannable network" : subnets[0].Cidr + " ready to scan";
        return s;
    }

    /// <summary>Builds the results card from a completed scan.</summary>
    public static InfoCard BuildResultsCard(List<HostItem> hosts, NetworkScanService.Subnet subnet, DateTime scannedAt)
    {
        var card = new InfoCard(ResultsCardTitle, $"{subnet.Cidr} · scanned {scannedAt:yyyy-MM-dd HH:mm}");
        if (hosts.Count == 0)
        {
            card.Add("Result", "No other devices responded on this subnet.", RowStatus.Info);
            return card;
        }
        var t = new InfoTable("IP address", "Host name", "MAC address", "Manufacturer", "Ping", "Open ports", "Role")
        {
            ColumnWeights = new[] { 1.1, 2.0, 1.4, 1.4, 0.6, 2.2, 1.0 }
        };
        foreach (var h in hosts)
        {
            var rs = h.IsThisDevice ? RowStatus.Good : h.IsGateway ? RowStatus.Info : RowStatus.None;
            t.Add(h, rs, h.Ip, h.HostName, h.Mac, h.Vendor, h.PingMs >= 0 ? (h.PingMs == 0 ? "local" : h.PingMs + " ms") : "", PortsText(h), h.Role);
        }
        card.Table = t;
        card.Status = RowStatus.Good;
        card.StatusText = hosts.Count == 1 ? "1 device" : hosts.Count + " devices";
        card.Note = "Double-click a device to open it in a browser, connect with Remote Desktop, send a wake-on-LAN packet, copy its details or re-scan its ports.";
        return card;
    }

    public static string PortsText(HostItem h) => h.OpenPorts.Count == 0 ? "" : string.Join(", ", h.OpenPorts.Select(NetworkScanService.PortLabel));
}
