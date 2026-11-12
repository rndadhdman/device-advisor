using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class ScannersCollector
{
    public const string DefenderCardTitle = "Microsoft Defender Antivirus";
    public const string ThreatsCardTitle = "Threat history";
    public const string BuiltInCardTitle = "Built-in Windows tools";
    public const string CatalogCardTitle = "On-demand scanners";

    private static string SilentText(ScannerItem item)
    {
        var n = item.Modes.Count(m => m.IsAutomatable);
        return n > 0 ? n + " mode" + (n == 1 ? "" : "s") : "Interactive only";
    }

    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("scanners", "Scanners", "", "Run Microsoft Defender scans, update definitions, and download and run one-time scanners from other vendors");

        // ---- Defender status ----
        var d = Wmi.First("SELECT * FROM MSFT_MpComputerStatus", @"root\Microsoft\Windows\Defender");
        var defender = s.AddCard(DefenderCardTitle, d is null ? "Status unavailable" : "Engine " + Wmi.Str(d, "AMEngineVersion") + " · platform " + Wmi.Str(d, "AMProductVersion"));
        if (d is null)
        {
            defender.Add("Status", "Microsoft Defender did not answer. It may be disabled or replaced by a third-party product.", RowStatus.Warning);
        }
        else
        {
            var rtp = Wmi.Bool(d, "RealTimeProtectionEnabled");
            var mode = Wmi.Str(d, "AMRunningMode");
            var sigAge = Wmi.Int(d, "AntivirusSignatureAge");
            var quick = Wmi.Date(d, "QuickScanEndTime");
            var full = Wmi.Date(d, "FullScanEndTime");
            var quickAge = Wmi.Int(d, "QuickScanAge");
            var fullAge = Wmi.Int(d, "FullScanAge");
            defender.Status = rtp == true ? RowStatus.Good : RowStatus.Critical;
            defender.StatusText = rtp == true ? "Protecting" : "Not protecting";
            defender.Add("Running mode", mode.Length > 0 ? mode : "Normal")
                .Add("Real-time protection", Fmt.EnabledDisabled(rtp), rtp == true ? RowStatus.Good : RowStatus.Critical)
                .Add("Definitions", Wmi.Str(d, "AntivirusSignatureVersion") + (sigAge > 0 ? $" ({sigAge} day(s) old)" : " (current)"), sigAge > 7 ? RowStatus.Warning : RowStatus.Good)
                .Add("Definitions updated", Fmt.DateTime(Wmi.Date(d, "AntivirusSignatureLastUpdated")))
                .Add("Last quick scan", quick is null ? "Never" : $"{Fmt.DateTime(quick)} ({Fmt.DaysAgo(quick)})", quickAge > 7 ? RowStatus.Warning : RowStatus.None)
                .Add("Last full scan", full is null ? "Never" : $"{Fmt.DateTime(full)} ({Fmt.DaysAgo(full)})", full is null || fullAge > 30 ? RowStatus.Info : RowStatus.None)
                .Add("Tamper protection", Fmt.EnabledDisabled(Wmi.Bool(d, "IsTamperProtected")))
                .Add("Cloud protection", Fmt.EnabledDisabled(Wmi.Bool(d, "NISEnabled")))
                .Add("Scan overdue", (Wmi.Bool(d, "QuickScanOverdue") == true ? "Quick scan overdue" : "") + (Wmi.Bool(d, "FullScanOverdue") == true ? " Full scan overdue" : ""), Wmi.Bool(d, "QuickScanOverdue") == true ? RowStatus.Warning : RowStatus.None);
        }
        defender.Note = "Scans run in the background and appear in the Activity panel; you can keep using Device Advisor and cancel at any time. Full scans can take an hour or more.";

        // ---- Threat history ----
        var threats = ScannerService.ThreatHistory();
        var tcard = s.AddCard(ThreatsCardTitle, threats.Count == 0 ? "No detections recorded" : $"{threats.Count} detection(s), {threats.Count(t => t.IsActive)} active");
        if (threats.Count == 0)
        {
            tcard.Add("Detections", "Microsoft Defender has not recorded any threats on this device.", RowStatus.Good);
        }
        else
        {
            var t = new InfoTable("Detected", "Threat", "Severity", "Category", "Status", "Path", "Process") { ColumnWeights = new[] { 1.0, 2.0, 0.7, 1.0, 0.9, 2.6, 1.2 } };
            foreach (var th in threats.Take(200))
                t.Add(th, th.IsActive ? (th.Severity is "High" or "Severe" ? RowStatus.Critical : RowStatus.Warning) : RowStatus.None,
                    Fmt.DateTime(th.Detected), th.Name, th.Severity, th.Category, th.Status, th.Resources, th.Process);
            tcard.Table = t;
            var active = threats.Count(x => x.IsActive);
            tcard.Status = active > 0 ? RowStatus.Critical : RowStatus.Good;
            tcard.StatusText = active > 0 ? active + " active" : "All handled";
        }

        // ---- Catalogue ----
        var catalog = ScannerService.Catalog();
        var builtIn = new InfoTable("Tool", "Vendor", "Purpose", "Version", "Silent scan", "Status") { ColumnWeights = new[] { 2.0, 1.0, 2.4, 1.0, 0.8, 1.2 } };
        foreach (var item in catalog.Where(i => i.Kind == ScannerKind.BuiltIn))
            builtIn.Add(item, item.IsAvailable ? RowStatus.None : RowStatus.Info, item.Name, item.Vendor, item.Type, item.Version, SilentText(item), item.IsAvailable ? "Available" : "Not found");
        var bcard = s.AddCard(BuiltInCardTitle, "Tools already present on this Windows installation");
        bcard.Table = builtIn;

        var table = new InfoTable("Scanner", "Vendor", "Purpose", "Licence", "Silent scan", "Status", "Size") { ColumnWeights = new[] { 1.8, 1.2, 2.2, 1.8, 0.9, 1.4, 0.6 } };
        foreach (var item in catalog.Where(i => i.Kind != ScannerKind.BuiltIn))
            table.Add(item, item.IsRetired ? RowStatus.Info : item.DefinitionsStale ? RowStatus.Warning : item.IsAvailable ? RowStatus.Good : RowStatus.None,
                item.Name, item.Vendor, item.Type, item.License, SilentText(item), item.StatusText, item.SizeBytes > 0 ? Fmt.Bytes((ulong)item.SizeBytes, 0) : "");
        var offered = catalog.Count(i => i.Kind != ScannerKind.BuiltIn && !i.IsRetired);
        var ccard = s.AddCard(CatalogCardTitle, $"{offered} scanners · {catalog.Count(i => i.Kind != ScannerKind.BuiltIn && i.IsAvailable)} downloaded");
        ccard.Table = table;
        ccard.Note = "Double-click a scanner to download it from the vendor and run it. Files are stored in " + ScannerService.RootFolder
                   + ". Each tool is the vendor's own free product under the vendor's licence; running a silent scan accepts that licence where the switch requires it. "
                   + "Where a vendor offers no way to script a scan the blade says so on the button itself instead of doing nothing. Vendors occasionally move download links; the blade offers the vendor page as a fallback.";

        s.Summary = threats.Count(x => x.IsActive) > 0
            ? $"{threats.Count(x => x.IsActive)} active threat(s) · {catalog.Count(i => i.IsAvailable && i.Kind != ScannerKind.BuiltIn)} scanner(s) downloaded"
            : $"No active threats · {catalog.Count(i => i.IsAvailable && i.Kind != ScannerKind.BuiltIn)} of {catalog.Count(i => i.Kind != ScannerKind.BuiltIn)} scanners downloaded";
        return s;
    }
}
