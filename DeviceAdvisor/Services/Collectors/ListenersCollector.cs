using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class ListenersCollector
{
    public const string TcpCardTitle = "TCP listeners";
    public const string UdpCardTitle = "UDP listeners";

    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("listeners", "Open ports", "", "Every port this device is listening on, the process and service behind it, and whether Windows Firewall lets the network reach it");

        var fw = ListenerService.Firewall();
        var listeners = ListenerService.Listeners(fw);
        var tcp = listeners.Where(l => l.Protocol == "TCP").ToList();
        var udp = listeners.Where(l => l.Protocol == "UDP").ToList();
        var exposed = listeners.Where(l => l.ExposedToNetwork).ToList();
        var risky = exposed.Where(l => ListenerService.IsRisky(l.Port, l.Protocol)).ToList();
        var unsigned = exposed.Where(l => l.ProcessPath.Length > 0 && !l.Signature.StartsWith("Signed")).ToList();

        var summary = s.AddCard("Summary");
        if (fw.Error is not null) summary.Add("Windows Firewall", "Could not be queried: " + fw.Error, RowStatus.Warning);
        else
        {
            summary.Add("Active profile", fw.ActiveNames.Length > 0 ? fw.ActiveNames : "None (no network)");
            foreach (var pr in fw.Profiles)
                summary.Add(pr.Name + " profile", (pr.Enabled ? "Firewall on" : "Firewall OFF") + " · inbound default " + (pr.DefaultBlockInbound ? "block" : "ALLOW") + (pr.Active ? " · active" : ""),
                    pr.Active && (!pr.Enabled || !pr.DefaultBlockInbound) ? RowStatus.Critical : !pr.Enabled ? RowStatus.Warning : RowStatus.Good);
            summary.Add("Inbound rules", fw.Rules.Count(r => r.Inbound && r.Enabled) + " enabled of " + fw.Rules.Count(r => r.Inbound));
        }
        summary.Add("Listening", $"{tcp.Count} TCP · {udp.Count} UDP")
            .Add("Reachable from the network", exposed.Count == 0 ? "None" : $"{exposed.Count} ({exposed.Count(l => l.Protocol == "TCP")} TCP, {exposed.Count(l => l.Protocol == "UDP")} UDP)", exposed.Count == 0 ? RowStatus.Good : RowStatus.None)
            .Add("Risky services reachable", risky.Count == 0 ? "None" : string.Join(", ", risky.Select(l => $"{l.Protocol} {l.Port} {l.WellKnown}".Trim()).Distinct().Take(8)), risky.Count == 0 ? RowStatus.Good : RowStatus.Warning)
            .Add("Unsigned programs reachable", unsigned.Count == 0 ? "None" : string.Join(", ", unsigned.Select(l => l.ProcessName).Distinct().Take(8)), unsigned.Count == 0 ? RowStatus.Good : RowStatus.Warning);
        summary.Note = "Reachable means an enabled inbound allow rule matches the port, program or service on the active firewall profile (or the firewall is off). Loopback-only listeners are never reachable. Double-click a listener to see the rules, end the process or add a block rule.";

        var tt = Table();
        foreach (var l in tcp) AddRow(tt, l);
        s.AddCard(TcpCardTitle, $"{tcp.Count} listening socket(s)").Table = tt;

        var ut = Table();
        foreach (var l in udp) AddRow(ut, l);
        s.AddCard(UdpCardTitle, $"{udp.Count} bound socket(s)").Table = ut;

        s.Summary = $"{tcp.Count} TCP · {udp.Count} UDP · {exposed.Count} reachable" + (risky.Count > 0 ? $" · {risky.Count} risky" : "");
        return s;
    }

    private static InfoTable Table() => new("Port", "Service", "Bound to", "Process", "PID", "Windows service", "Firewall", "Signature") { ColumnWeights = new[] { 0.6, 1.4, 1.0, 1.4, 0.5, 1.6, 2.0, 1.4 } };

    private static void AddRow(InfoTable t, ListenerItem l)
    {
        // Reachable rows are Info; the summary's "risky services" and "unsigned programs" rows carry the findings so the overview is not flooded.
        var status = !l.ExposedToNetwork ? RowStatus.None : RowStatus.Info;
        t.Add(l, status, l.Port.ToString(), l.WellKnown, ListenerService.AddressText(l.LocalAddress), l.ProcessName, l.Pid.ToString(), l.ServiceNames, l.FirewallVerdict, Short(l.Signature));
    }

    private static string Short(string sig) => sig.StartsWith("Signed: ") ? sig[8..] : sig;
}
