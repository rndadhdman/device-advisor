using System.Collections.ObjectModel;
using System.Windows.Input;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Collectors;

namespace DeviceAdvisor.ViewModels;

public sealed class NavItem
{
    public NavItem(string key, string title, string glyph, bool isHeader = false)
    {
        Key = key;
        Title = title;
        Glyph = glyph;
        IsHeader = isHeader;
    }

    public string Key { get; }
    public string Title { get; }
    public string Glyph { get; }
    public bool IsHeader { get; }
    public ReportSection? Section { get; set; }
    public int IssueCount => Section is null ? 0 : Section.WarningCount + Section.CriticalCount;
    public bool HasIssues => IssueCount > 0;
    public bool HasCritical => Section is { CriticalCount: > 0 };
}

public abstract class PageViewModel : ObservableObject
{
    public abstract string Key { get; }
    public abstract string Title { get; }
    public abstract string Description { get; }
    public abstract string Glyph { get; }
    public virtual bool ShowSearch => false;
    public string Breadcrumb => "Device Advisor  ›  " + Title;
}

public class SectionPageViewModel : PageViewModel
{
    public SectionPageViewModel(ReportSection section)
    {
        Section = section;
        Cards = new ObservableCollection<InfoCard>(section.Cards);
    }

    public ReportSection Section { get; }
    public override string Key => Section.Key;
    public override string Title => Section.Title;
    public override string Description => Section.Description;
    public override string Glyph => Section.Glyph;
    public override bool ShowSearch => Section.Cards.Any(c => c.HasTable);
    public ObservableCollection<InfoCard> Cards { get; }
    public bool HasError => Section.Error is not null;
    public string CollectedIn => "Collected in " + Fmt(Section.Elapsed) + " · double-click any row for details and actions";

    /// <summary>Swaps a card (matched by title) so the page re-renders just that block.</summary>
    public void ReplaceCard(string title, InfoCard replacement)
    {
        var index = -1;
        for (var i = 0; i < Cards.Count; i++)
            if (Cards[i].Title == title) { index = i; break; }
        if (index >= 0) Cards[index] = replacement;
        else Cards.Insert(0, replacement);

        var sectionIndex = Section.Cards.FindIndex(c => c.Title == title);
        if (sectionIndex >= 0) Section.Cards[sectionIndex] = replacement;
        else Section.Cards.Insert(0, replacement);
    }

    private static string Fmt(TimeSpan t) => t.TotalSeconds >= 1 ? t.TotalSeconds.ToString("0.0") + " s" : t.TotalMilliseconds.ToString("0") + " ms";
}

/// <summary>Windows Update page: adds the live "check / install" workflow on top of the collected section.</summary>
public sealed class UpdatesPageViewModel : SectionPageViewModel
{
    private readonly MainViewModel _owner;

    public UpdatesPageViewModel(ReportSection section, MainViewModel owner) : base(section)
    {
        _owner = owner;
        ApplyState();
    }

    public void ApplyState()
    {
        var state = _owner.UpdateState;
        InfoCard card;
        if (state.IsChecking)
        {
            card = new InfoCard(UpdatesCollector.AvailableCardTitle, "Contacting Windows Update…") { IsBusy = true, BusyText = state.Progress };
        }
        else if (state.Error is not null)
        {
            card = new InfoCard(UpdatesCollector.AvailableCardTitle, state.CheckedAt is null ? "Check failed" : "Checked " + state.CheckedAt.Value.ToString("yyyy-MM-dd HH:mm"));
            card.Add("Check failed", state.Error, RowStatus.Critical);
            card.Status = RowStatus.Critical;
            card.StatusText = "Error";
            card.Actions.Add(new CardAction("Try again", "\uE72C", new AsyncRelayCommand(_owner.CheckForUpdatesAsync), isPrimary: true));
        }
        else if (state.CheckedAt is not null)
        {
            card = UpdatesCollector.BuildAvailableCard(state.Items, state.CheckedAt.Value);
            card.Actions.Add(new CardAction("Check again", "\uE72C", new AsyncRelayCommand(_owner.CheckForUpdatesAsync)));
            if (state.Items.Count > 0)
                card.Actions.Add(new CardAction(state.Items.Count == 1 ? "Install update" : $"Install all ({state.Items.Count})", "\uE896",
                    new AsyncRelayCommand(() => _owner.InstallUpdatesAsync(state.Items.ToList(), null), () => _owner.IsElevated), isPrimary: true));
            if (state.Items.Count > 0 && !_owner.IsElevated)
                card.Note = (card.Note ?? "") + " Installing requires administrator rights: use Restart as administrator in the top bar.";
        }
        else
        {
            card = new InfoCard(UpdatesCollector.AvailableCardTitle, "Not checked yet");
            card.Add("Status", "Check Windows Update for updates that are not yet installed on this device. The search contacts Microsoft and can take a minute.", RowStatus.Info);
            card.Actions.Add(new CardAction("Check for updates", "\uE895", new AsyncRelayCommand(_owner.CheckForUpdatesAsync), isPrimary: true));
        }
        ReplaceCard(UpdatesCollector.AvailableCardTitle, card);
    }
}

/// <summary>Scanners page: wires Defender / MSRT actions onto the collected cards.</summary>
public sealed class ScannersPageViewModel : SectionPageViewModel
{
    public ScannersPageViewModel(ReportSection section, MainViewModel owner) : base(section)
    {
        var defender = Cards.FirstOrDefault(c => c.Title == ScannersCollector.DefenderCardTitle);
        if (defender is not null)
        {
            defender.Actions.Clear();
            defender.Actions.Add(new CardAction("Quick scan", "\uE721", new AsyncRelayCommand(() => owner.DefenderScanAsync(1)), isPrimary: true));
            defender.Actions.Add(new CardAction("Full scan", "\uE721", new AsyncRelayCommand(() => owner.DefenderScanAsync(2))));
            defender.Actions.Add(new CardAction("Custom scan…", "\uE8B7", new AsyncRelayCommand(owner.DefenderCustomScanAsync)));
            defender.Actions.Add(new CardAction("Update definitions", "\uE895", new AsyncRelayCommand(owner.DefenderUpdateAsync)));
            defender.Actions.Add(new CardAction("Offline scan", "\uE7E8", new AsyncRelayCommand(owner.DefenderOfflineScanAsync, () => owner.IsElevated)));
            ReplaceCard(defender.Title, defender);
        }

        var threats = Cards.FirstOrDefault(c => c.Title == ScannersCollector.ThreatsCardTitle);
        if (threats is not null && threats.Table is not null && threats.Table.Rows.Any(r => r.Tag is ThreatItem { IsActive: true }))
        {
            threats.Actions.Clear();
            threats.Actions.Add(new CardAction("Remove active threats", "\uE74D", new AsyncRelayCommand(owner.RemoveThreatsAsync, () => owner.IsElevated), isPrimary: true));
            ReplaceCard(threats.Title, threats);
        }

        var builtIn = Cards.FirstOrDefault(c => c.Title == ScannersCollector.BuiltInCardTitle);
        var mrt = builtIn?.Table?.Rows.Select(r => r.Tag).OfType<ScannerItem>().FirstOrDefault(i => i.Key == "mrt");
        if (builtIn is not null && mrt is not null && mrt.IsAvailable)
        {
            builtIn.Actions.Clear();
            foreach (var mode in mrt.Modes.Where(m => m.IsAutomatable))
            {
                var captured = mode;
                builtIn.Actions.Add(new CardAction("MSRT " + mode.Label.ToLowerInvariant(), "\uE721", new AsyncRelayCommand(() => owner.RunScannerAsync(mrt, captured), () => owner.IsElevated || !mrt.RequiresAdmin), isPrimary: mode.IsPrimary));
            }
            ReplaceCard(builtIn.Title, builtIn);
        }
    }
}

/// <summary>Software page: adds the winget upgrade workflow.</summary>
public sealed class SoftwarePageViewModel : SectionPageViewModel
{
    private readonly MainViewModel _owner;

    public SoftwarePageViewModel(ReportSection section, MainViewModel owner) : base(section)
    {
        _owner = owner;
        ApplyState();
    }

    public void ApplyState()
    {
        ReplaceCard(SoftwareCollector.WingetCardTitle, BuildWingetCard(_owner.WingetState, _owner, withActions: true));
        ReplaceCard(SoftwareCollector.VulnerabilityCardTitle, BuildVulnerabilityCard(_owner.VulnState, _owner, withActions: true));
    }

    public static InfoCard BuildVulnerabilityCard(VulnerabilityState state, MainViewModel owner, bool withActions)
    {
        InfoCard card;
        if (state.IsChecking)
            return new InfoCard(SoftwareCollector.VulnerabilityCardTitle, "Querying the National Vulnerability Database…") { IsBusy = true, BusyText = state.Progress };
        if (state.CheckedAt is null || (state.Error is not null && state.Items.Count == 0))
        {
            card = new InfoCard(SoftwareCollector.VulnerabilityCardTitle, state.Error is null ? "Not checked yet" : "Check failed");
            if (state.Error is not null) card.Add("Check failed", state.Error, RowStatus.Critical);
            else
            {
                var matched = owner.Profile?["software"]?.Cards.Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows).Select(r => r.Tag).OfType<SoftwareItem>().Distinct().Count(a => VulnerabilityService.Match(a) is not null) ?? 0;
                card.Add("Status", $"Check {matched} recognised application(s) against the NIST National Vulnerability Database for CVEs affecting the installed version. Only applications with a curated CPE mapping are queried, so results are precise rather than exhaustive. The public API allows one query every 6 seconds (set NVD_API_KEY for faster checks).", RowStatus.Info);
            }
            if (withActions) card.Actions.Add(new CardAction(state.Error is null ? "Check vulnerabilities" : "Try again", "", new AsyncRelayCommand(owner.CheckVulnerabilitiesAsync), isPrimary: true));
            return card;
        }

        var affected = state.Items.Where(i => i.Cves.Count > 0).ToList();
        card = new InfoCard(SoftwareCollector.VulnerabilityCardTitle, $"Checked {state.CheckedAt:yyyy-MM-dd HH:mm} · {state.Items.Count} application(s) in the catalogue, {state.Unmatched} not checked");
        if (state.Items.Count == 0)
        {
            card.Add("Status", "None of the installed applications is in the curated NVD catalogue, so nothing was queried.", RowStatus.Info);
        }
        else
        {
            var t = new InfoTable("Application", "Installed", "Result", "Highest CVSS", "Most recent CVE") { ColumnWeights = new[] { 2.2, 1.0, 2.0, 1.0, 1.4 } };
            foreach (var i in state.Items.OrderByDescending(i => i.MaxScore).ThenBy(i => i.App))
            {
                var status = i.Cves.Count == 0 ? (i.Status.StartsWith("Lookup failed") ? RowStatus.Info : RowStatus.Good) : i.MaxScore >= 9 ? RowStatus.Critical : i.MaxScore >= 7 ? RowStatus.Warning : RowStatus.Info;
                var newest = i.Cves.Where(c => c.Published is not null).OrderByDescending(c => c.Published).FirstOrDefault();
                t.Add(i, status, i.App, i.Version, i.Status, i.Cves.Count > 0 ? i.MaxScore.ToString("0.0") + " " + VulnerabilityService.SeverityLabel(i.Cves.First().Severity) : "", newest is null ? "" : newest.Id + " (" + Fmt.Date(newest.Published) + ")");
            }
            card.Table = t;
            card.Status = affected.Count == 0 ? RowStatus.Good : affected.Any(i => i.MaxScore >= 7) ? RowStatus.Warning : RowStatus.Info;
            card.StatusText = affected.Count == 0 ? "No known CVEs" : affected.Count + " affected";
            card.Note = "Double-click an application for the CVE list. A match means NVD lists the installed version in a vulnerable range; vendors sometimes back-port fixes, so update first and verify second.";
        }
        if (withActions) card.Actions.Add(new CardAction("Check again", "", new AsyncRelayCommand(owner.CheckVulnerabilitiesAsync)));
        return card;
    }

    public static InfoCard BuildWingetCard(WingetState state, MainViewModel owner, bool withActions)
    {
        InfoCard card;
        if (!WingetService.IsAvailable)
        {
            card = new InfoCard(SoftwareCollector.WingetCardTitle, "winget is not installed");
            card.Add("Status", "Windows Package Manager (winget) is not available. Install 'App Installer' from the Microsoft Store.", RowStatus.Info);
            if (withActions) card.Actions.Add(new CardAction("Get App Installer", "", new RelayCommand(() => ManagementService.Open("ms-windows-store://pdp/?productid=9NBLGGH4NNS1"))));
            return card;
        }
        if (state.IsChecking)
            return new InfoCard(SoftwareCollector.WingetCardTitle, "Asking winget…") { IsBusy = true, BusyText = state.Progress };
        if (state.Error is not null)
        {
            card = new InfoCard(SoftwareCollector.WingetCardTitle, "Check failed");
            card.Add("Check failed", state.Error, RowStatus.Critical);
            if (withActions) card.Actions.Add(new CardAction("Try again", "", new AsyncRelayCommand(owner.CheckWingetAsync), isPrimary: true));
            return card;
        }
        if (state.CheckedAt is null)
        {
            card = new InfoCard(SoftwareCollector.WingetCardTitle, "Not checked yet");
            card.Add("Status", "Ask Windows Package Manager which installed applications have newer versions, then upgrade them one by one or all at once.", RowStatus.Info);
            if (withActions) card.Actions.Add(new CardAction("Check for upgrades", "", new AsyncRelayCommand(owner.CheckWingetAsync), isPrimary: true));
            return card;
        }

        card = new InfoCard(SoftwareCollector.WingetCardTitle, $"Checked {state.CheckedAt:yyyy-MM-dd HH:mm}");
        if (state.Items.Count == 0)
        {
            card.Add("Status", "Everything winget knows about is up to date.", RowStatus.Good);
            card.Status = RowStatus.Good;
            card.StatusText = "Up to date";
        }
        else
        {
            var t = new InfoTable("Application", "Package ID", "Installed", "Available", "Source") { ColumnWeights = new[] { 2.2, 2.0, 1.0, 1.0, 0.8 } };
            foreach (var i in state.Items) t.Add(i, RowStatus.Info, i.Name, i.Id, i.Installed, i.Available, i.Source);
            card.Table = t;
            card.Status = RowStatus.Warning;
            card.StatusText = state.Items.Count == 1 ? "1 upgrade" : state.Items.Count + " upgrades";
            card.Note = "Double-click an application to upgrade it on its own. Upgrades run silently where the installer allows it; some installers still show their own window.";
        }
        if (withActions)
        {
            card.Actions.Add(new CardAction("Check again", "", new AsyncRelayCommand(owner.CheckWingetAsync)));
            if (state.Items.Count > 0)
                card.Actions.Add(new CardAction($"Upgrade all ({state.Items.Count})", "", new AsyncRelayCommand(owner.UpgradeAllWingetAsync), isPrimary: true));
        }
        return card;
    }
}

/// <summary>Storage page: adds the on-demand largest-folders analysis.</summary>
public sealed class StoragePageViewModel : SectionPageViewModel
{
    private readonly MainViewModel _owner;

    public StoragePageViewModel(ReportSection section, MainViewModel owner) : base(section)
    {
        _owner = owner;
        AddRecoveryActions(owner);
        ApplyState();
    }

    /// <summary>Wires the data-recovery cards to the background tasks that drive them.</summary>
    private void AddRecoveryActions(MainViewModel owner)
    {
        var systemDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
        var admin = new Func<bool>(() => owner.IsElevated);

        var recovery = Cards.FirstOrDefault(c => c.Title == RecoveryCards.RecoveryCardTitle);
        if (recovery is not null)
        {
            recovery.Actions.Clear();
            recovery.Actions.Add(new CardAction("Re-check", "", new AsyncRelayCommand(() =>
            {
                owner.InvalidateRecovery();
                return owner.RefreshSectionAsync("storage", keepBlade: false);
            })));
            recovery.Actions.Add(new CardAction("Create a restore point", "", new AsyncRelayCommand(() => owner.CreateRestorePointAsync(null), admin)));
            recovery.Actions.Add(new CardAction("Open recovered files", "", new RelayCommand(() =>
            {
                System.IO.Directory.CreateDirectory(RecoveryToolService.RecoveredRoot);
                ManagementService.OpenFolder(RecoveryToolService.RecoveredRoot);
            })));
            ReplaceCard(recovery.Title, recovery);
        }

        var bin = Cards.FirstOrDefault(c => c.Title == RecoveryCards.RecycleBinCardTitle);
        if (bin is not null)
        {
            var any = bin.Table is { IsEmpty: false };
            bin.Actions.Clear();
            bin.Actions.Add(new CardAction("Restore everything", "", new AsyncRelayCommand(() => owner.RestoreRecycleBinAsync(null, null), () => any), isPrimary: any));
            bin.Actions.Add(new CardAction("Open Recycle Bin", "", new RelayCommand(() => RecycleBinService.OpenBin())));
            ReplaceCard(bin.Title, bin);
        }

        var shadow = Cards.FirstOrDefault(c => c.Title == RecoveryCards.ShadowCardTitle);
        if (shadow is not null)
        {
            var protection = owner.ProtectionFor(systemDrive);
            shadow.Actions.Clear();
            shadow.Actions.Add(new CardAction("Create a copy of " + systemDrive + " now", "", new AsyncRelayCommand(() => owner.CreateShadowCopyAsync(systemDrive, null), admin), isPrimary: true));
            if (!protection.enabled)
                shadow.Actions.Add(new CardAction("Enable System Protection", "", new AsyncRelayCommand(() => owner.EnableProtectionAsync(systemDrive, null), admin)));
            shadow.Actions.Add(new CardAction("Unmount all", "", new AsyncRelayCommand(() => Task.Run(() => ShadowCopyService.UnmountAll()))));
            shadow.Actions.Add(new CardAction("System Protection settings", "", new RelayCommand(() => ManagementService.Open("SystemPropertiesProtection.exe"))));
            ReplaceCard(shadow.Title, shadow);
        }

        // The cleanup-candidates card is now a summary: the cleaning itself lives in the Disk Cleaner app.
        var cleanup = Cards.FirstOrDefault(c => c.Title == StorageCollector.CleanupCardTitle);
        if (cleanup is not null)
        {
            cleanup.Actions.Clear();
            cleanup.Actions.Add(new CardAction("Open Disk Cleaner", "", new RelayCommand(() => owner.OpenApp("app-clean")), isPrimary: true));
            ReplaceCard(cleanup.Title, cleanup);
        }

        var health = Cards.FirstOrDefault(c => c.Title == RecoveryCards.HealthCardTitle);
        if (health is not null)
        {
            health.Actions.Clear();
            health.Actions.Add(new CardAction("Check " + systemDrive + " (chkdsk /scan)", "", new AsyncRelayCommand(() => owner.CheckVolumeAsync(systemDrive, null), admin)));
            ReplaceCard(health.Title, health);
        }
    }

    public void ApplyState() => ReplaceCard(StorageCollector.LargestCardTitle, BuildLargestCard(_owner.StorageState, _owner, withActions: true));

    public static InfoCard BuildLargestCard(StorageAnalysisState state, MainViewModel owner, bool withActions)
    {
        InfoCard card;
        if (state.IsRunning)
            return new InfoCard(StorageCollector.LargestCardTitle, "Measuring " + state.Root) { IsBusy = true, BusyText = state.Progress };
        if (state.AnalyzedAt is null)
        {
            card = new InfoCard(StorageCollector.LargestCardTitle, "Not analysed yet");
            card.Add("Status", state.Error ?? "Measure every second-level folder on the system drive and list the largest. This can take a few minutes on large drives and runs in the background.", RowStatus.Info);
            if (withActions) card.Actions.Add(new CardAction("Analyze system drive", "", new AsyncRelayCommand(owner.AnalyzeStorageAsync), isPrimary: true));
            return card;
        }
        card = new InfoCard(StorageCollector.LargestCardTitle, $"{state.Root} · analysed {state.AnalyzedAt:yyyy-MM-dd HH:mm}");
        var t = new InfoTable("Folder", "Size", "Files", "Measured") { ColumnWeights = new[] { 3.2, 0.8, 0.8, 0.8 } };
        foreach (var f in state.Items) t.Add(f, RowStatus.None, f.Path, Fmt.Bytes((ulong)f.SizeBytes, 1) + (f.Complete ? "" : "+"), f.Files.ToString("N0"), f.Complete ? "Fully" : "Partially");
        card.Table = t;
        card.Note = "Parent folders include their sub-folders, so a folder and one of its children can both appear. Double-click a folder to open it.";
        if (withActions) card.Actions.Add(new CardAction("Analyze again", "", new AsyncRelayCommand(owner.AnalyzeStorageAsync)));
        return card;
    }
}

/// <summary>Network page: wires ping / traceroute / DNS lookup onto the tools card.</summary>
public sealed class NetworkPageViewModel : SectionPageViewModel
{
    public NetworkPageViewModel(ReportSection section, MainViewModel owner) : base(section)
    {
        var tools = Cards.FirstOrDefault(c => c.Title == NetworkCollector.ToolsCardTitle);
        if (tools is null) return;
        var gateway = tools.Rows.FirstOrDefault(r => r.Label == "Default gateway")?.Value;
        if (gateway == "—") gateway = null;
        var first = gateway?.Split(',')[0].Trim();
        tools.Actions.Clear();
        tools.Actions.Add(new CardAction("Ping…", "", new AsyncRelayCommand(() => owner.NetworkToolAsync("ping", first ?? "8.8.8.8", null)), isPrimary: true));
        tools.Actions.Add(new CardAction("Traceroute…", "", new AsyncRelayCommand(() => owner.NetworkToolAsync("tracert", "8.8.8.8", null))));
        tools.Actions.Add(new CardAction("DNS lookup…", "", new AsyncRelayCommand(() => owner.NetworkToolAsync("dns", "microsoft.com", null))));
        ReplaceCard(tools.Title, tools);
    }
}

/// <summary>Network scan page: the LAN sweep workflow (Advanced IP Scanner style).</summary>
public sealed class NetworkScanPageViewModel : SectionPageViewModel
{
    private readonly MainViewModel _owner;

    public NetworkScanPageViewModel(ReportSection section, MainViewModel owner) : base(section)
    {
        _owner = owner;
        ApplyState();
    }

    public void ApplyState() => ReplaceCard(NetworkScanCollector.ResultsCardTitle, BuildResultsCard(_owner.NetScanState, _owner));

    public static InfoCard BuildResultsCard(NetworkScanState state, MainViewModel owner)
    {
        InfoCard card;
        if (state.IsScanning)
            return new InfoCard(NetworkScanCollector.ResultsCardTitle, "Scanning " + state.Subnet?.Cidr) { IsBusy = true, BusyText = state.Progress };
        if (state.ScannedAt is null || state.Subnet is null)
        {
            card = new InfoCard(NetworkScanCollector.ResultsCardTitle, "Not scanned yet");
            card.Add("Status", state.Error ?? "Scan the network to list every device that responds, with its IP, host name, MAC address, manufacturer and open ports. The sweep runs in the background and can be cancelled.", state.Error is null ? RowStatus.Info : RowStatus.Critical);
            AddScanActions(card, owner);
            return card;
        }
        card = NetworkScanCollector.BuildResultsCard(state.Hosts, state.Subnet, state.ScannedAt.Value);
        AddScanActions(card, owner);
        return card;
    }

    private static void AddScanActions(InfoCard card, MainViewModel owner)
    {
        var scannedBefore = owner.NetScanState.ScannedAt is not null;
        card.Actions.Add(new CardAction(scannedBefore ? "Scan again" : "Scan network", "", new AsyncRelayCommand(() => owner.ScanNetworkAsync(true)), isPrimary: true));
        card.Actions.Add(new CardAction("Quick scan (no ports)", "", new AsyncRelayCommand(() => owner.ScanNetworkAsync(false))));
    }
}

public sealed class SectionTile
{
    public SectionTile(ReportSection section, ICommand navigate)
    {
        Section = section;
        Navigate = navigate;
    }

    public ReportSection Section { get; }
    public ICommand Navigate { get; }
    public string Key => Section.Key;
    public string Title => Section.Title;
    public string Glyph => Section.Glyph;
    public string Summary => Section.Summary;
    public int IssueCount => Section.WarningCount + Section.CriticalCount;
    public bool HasIssues => IssueCount > 0;
    public RowStatus IssueStatus => Section.CriticalCount > 0 ? RowStatus.Critical : Section.WarningCount > 0 ? RowStatus.Warning : RowStatus.Good;
    public string IssueText => IssueCount == 0 ? "No issues" : IssueCount == 1 ? "1 item needs attention" : IssueCount + " items need attention";
}

public sealed class FindingItem
{
    public FindingItem(Finding finding, ICommand navigate)
    {
        Finding = finding;
        Navigate = navigate;
    }

    public Finding Finding { get; }
    public ICommand Navigate { get; }
    public string SectionKey => Finding.SectionKey;
    public string SectionTitle => Finding.SectionTitle;
    public string Title => Finding.Title;
    public string Detail => Finding.Detail;
    public RowStatus Severity => Finding.Severity;
    public string SeverityText => Finding.Severity == RowStatus.Critical ? "Critical" : "Warning";
}

public sealed class OverviewPageViewModel : PageViewModel
{
    public OverviewPageViewModel(SystemProfile profile, ICommand navigate)
    {
        Profile = profile;
        Tiles = profile.Sections.Select(s => new SectionTile(s, navigate)).ToList();
        Findings = profile.Findings.Select(f => new FindingItem(f, navigate)).ToList();

        Essentials = new List<InfoRow>
        {
            new("Computer name", profile.ComputerName),
            new("Operating system", string.Join(" ", new[] { profile.OsName, profile.OsVersion }.Where(x => x.Length > 0)) + (profile.OsBuild.Length > 0 ? "  (build " + profile.OsBuild + ")" : "")),
            new("Domain / workgroup", profile.Domain),
            new("Manufacturer", profile.Manufacturer),
            new("Model", profile.Model),
            new("Serial number", profile.SerialNumber),
            new("Processor", profile.Processor),
            new("Memory", profile.Memory),
            new("Storage", profile.Storage),
            new("Primary IP address", profile.PrimaryIp),
            new("BIOS version", profile.BiosVersion),
            new("Last boot", profile.LastBoot + (profile.Uptime.Length > 0 ? "  (up " + profile.Uptime + ")" : "")),
            new("Report generated", profile.GeneratedAt.ToString("yyyy-MM-dd HH:mm") + "  by " + profile.UserName),
            new("Scan mode", profile.IsElevated ? "Administrator (full detail)" : "Standard user (some security details unavailable)", profile.IsElevated ? RowStatus.Good : RowStatus.Warning)
        };
    }

    public SystemProfile Profile { get; }
    public override string Key => "overview";
    public override string Title => "Overview";
    public override string Description => "Summary of this device, its security posture and items that need attention";
    public override string Glyph => "\uE80F";

    public List<SectionTile> Tiles { get; }
    public List<FindingItem> Findings { get; }
    public List<InfoRow> Essentials { get; }
    public IReadOnlyList<InfoRow> EssentialsLeft => Essentials.Take((Essentials.Count + 1) / 2).ToList();
    public IReadOnlyList<InfoRow> EssentialsRight => Essentials.Skip((Essentials.Count + 1) / 2).ToList();

    public bool HasFindings => Findings.Count > 0;
    public int CriticalCount => Findings.Count(f => f.Severity == RowStatus.Critical);
    public int WarningCount => Findings.Count(f => f.Severity == RowStatus.Warning);
    public string FindingsSummary => !HasFindings ? "No warnings or critical findings" : $"{CriticalCount} critical · {WarningCount} warnings";

    public int SecurityScore => Profile.SecurityScore;
    public string SecurityScoreText => Profile.SecurityScore + "%";
    public string SecurityChecksText => $"{Profile.SecurityChecksPassed} of {Profile.SecurityChecksTotal} checks passed";
    public RowStatus SecurityStatus => Profile.SecurityScore >= 85 ? RowStatus.Good : Profile.SecurityScore >= 60 ? RowStatus.Warning : RowStatus.Critical;

    public string SoftwareCountText => Profile.SoftwareCount.ToString("N0");
    public string UpdateText => Profile.LastUpdateInstalled is null ? "Unknown" : Services.Fmt.DaysAgo(Profile.LastUpdateInstalled);
    public string UpdateSubText => Profile.LastUpdateInstalled is null ? "no update history found" : "last update installed " + Services.Fmt.Date(Profile.LastUpdateInstalled);
    public RowStatus UpdateStatus
    {
        get
        {
            if (Profile.LastUpdateInstalled is null) return RowStatus.Warning;
            var days = (DateTime.Now - Profile.LastUpdateInstalled.Value).TotalDays;
            return days <= 45 ? RowStatus.Good : days <= 90 ? RowStatus.Warning : RowStatus.Critical;
        }
    }

    public string StorageText => Profile.Storage.Length > 0 ? Profile.Storage.Split(" free of ")[0] + " free" : "—";
    public string StorageSubText => Profile.Storage.Length > 0 && Profile.Storage.Contains(" free of ") ? "of " + Profile.Storage.Split(" free of ")[1] + " on local disks" : "";
    public string ScanDurationText => "Scanned in " + Services.Fmt.Duration(Profile.Duration);
}
