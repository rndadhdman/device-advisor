namespace DeviceAdvisor.Models;

/// <summary>Where a catalog package stands on this PC, as the last WinGet inventory saw it.</summary>
public enum InstallState
{
    /// <summary>No inventory has been read yet.</summary>
    Checking,

    /// <summary>The inventory could not be read.</summary>
    Unknown,

    /// <summary>A Featured entry with no WinGet ID (WhatsApp, Avast…): nothing can be installed from here.</summary>
    NotInWinget,

    NotInstalled,
    Installed,
    UpdateAvailable
}

/// <summary>
/// One row of the embedded catalog (a WinGet package, or a language family folded into one row), with what the
/// inventory says about it. Built by <c>CatalogStore.CreateApp</c>; the page keeps one per ID so a result stays with it.
/// </summary>
public sealed class CatalogApp
{
    public int Rank { get; init; }
    public string Name { get; init; } = "";

    /// <summary>The WinGet ID this row installs ("" for a Featured entry not in WinGet).</summary>
    public string Id { get; init; } = "";

    /// <summary>The ID shown: the family key for a folded language family, otherwise <see cref="Id"/>.</summary>
    public string DisplayId { get; init; } = "";

    public string Publisher { get; init; } = "";
    public string Category { get; init; } = "";

    /// <summary>The Featured list's own group ("Web Browsers"), for a Featured row; "" otherwise.</summary>
    public string FeaturedGroup { get; init; } = "";

    public string InstallerKind { get; init; } = "";
    public string ScopeLabel { get; init; } = "";
    public bool DeclaresMachine { get; init; }
    public bool DeclaresUser { get; init; }
    public bool Silent { get; init; }
    public string CatalogVersion { get; init; } = "";
    public int EditionCount { get; init; } = 1;

    public bool InWinget => Id.Length > 0;

    // ---- what the inventory says ----------------------------------------------------------
    public InstallState State { get; set; } = InstallState.Checking;
    public string InstalledVersion { get; set; } = "";
    public string AvailableVersion { get; set; } = "";

    /// <summary>The last action's outcome on this page ("Installed 26.06", "Failed: …"), shown in the Status column.</summary>
    public string LastResult { get; set; } = "";

    public bool Busy { get; set; }

    public string SilentText => Silent ? "Yes" : InWinget ? "Standard" : "—";

    public string StateText => State switch
    {
        InstallState.Checking => "Checking…",
        InstallState.Unknown => "Unknown",
        InstallState.NotInWinget => "Not in WinGet",
        InstallState.NotInstalled => "Not installed",
        InstallState.Installed => "Installed",
        InstallState.UpdateAvailable => "Update available",
        _ => ""
    };

    public string StatusText => Busy ? "Working…" : LastResult.Length > 0 ? LastResult : StateText;

    public RowStatus StatusKind => State switch
    {
        _ when LastResult.StartsWith("Failed", StringComparison.Ordinal) => RowStatus.Critical,
        InstallState.Installed => RowStatus.Good,
        InstallState.UpdateAvailable => RowStatus.Warning,
        InstallState.NotInWinget => RowStatus.None,
        _ => RowStatus.Info
    };
}

/// <summary>One package the WinGet inventory (<c>Get-WinGetPackage</c>) lists on this PC.</summary>
public sealed class InstalledPackage
{
    /// <summary>A WinGet ID ("7zip.7zip"), or a local one for an entry WinGet cannot map ("ARP\Machine\X64\GIMP-3_is1", "MSIX\…").</summary>
    public string Id { get; init; } = "";

    public string Name { get; init; } = "";
    public string InstalledVersion { get; init; } = "";
    public string AvailableVersion { get; init; } = "";
    public bool UpdateAvailable { get; init; }

    /// <summary>"winget" when the package maps to the winget source; "" for local-only entries.</summary>
    public string Source { get; init; } = "";

    public bool FromWinget => Source.Equals("winget", StringComparison.OrdinalIgnoreCase);

    /// <summary>The last action's outcome on this page.</summary>
    public string LastResult { get; set; } = "";

    public bool Busy { get; set; }
}

/// <summary>The WinGet actions that change something. Each one goes through the safety rail.</summary>
public enum WingetVerb
{
    Install,
    Update,
    Repair,
    Uninstall
}

/// <summary>How one worker run ended, read from its exit code and its result line.</summary>
public enum WingetOutcome
{
    Succeeded,
    AlreadyInstalled,
    AlreadyAbsent,
    NoUpdate,
    RebootRequired,

    /// <summary><c>detect</c> found nothing (exit 1). Exit 1 from any other action is a failure.</summary>
    NotDetected,

    /// <summary>Refused before anything ran: a bad ID or locale (exit 2), or a guard.</summary>
    Refused,

    Failed
}

/// <summary>One worker run: its exit code (0, 1, 2, 3 or 3010), what it printed, and what that means.</summary>
public sealed record WingetRun(int Code, string Output, string Error)
{
    public const int Ok = 0;
    public const int NotDetectedCode = 1;
    public const int BadArguments = 2;
    public const int FailureCode = 3;
    public const int Reboot = 3010;

    /// <summary>The worker action that produced this run; exit 1 means "not detected" only for <c>detect</c>.</summary>
    public string Action { get; init; } = "";

    /// <summary>The worker's last "##DA-RESULT|kind|detail" line, when it printed one.</summary>
    public (string Kind, string Detail) ResultLine
    {
        get
        {
            foreach (var line in Enumerable.Reverse(Output.Split('\n')))
            {
                var l = line.Trim();
                if (!l.StartsWith("##DA-RESULT|", StringComparison.Ordinal)) continue;
                var parts = l.Split('|', 3);
                return (parts.Length > 1 ? parts[1] : "", parts.Length > 2 ? parts[2] : "");
            }
            return ("", "");
        }
    }

    public WingetOutcome Outcome => Code switch
    {
        Ok => ResultLine.Kind switch
        {
            "already-installed" => WingetOutcome.AlreadyInstalled,
            "already-absent" => WingetOutcome.AlreadyAbsent,
            "no-update" => WingetOutcome.NoUpdate,
            _ => WingetOutcome.Succeeded
        },
        Reboot => WingetOutcome.RebootRequired,
        NotDetectedCode when Action == "detect" => WingetOutcome.NotDetected,
        BadArguments => WingetOutcome.Refused,
        _ => WingetOutcome.Failed
    };

    public bool IsSuccess => Outcome is not (WingetOutcome.Failed or WingetOutcome.Refused);

    /// <summary>The error text the worker wrote, on one line.</summary>
    public string ErrorText => string.Join(" ", Error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>Lines of output other than the result line (inventory rows, search hits).</summary>
    public IEnumerable<string> DataLines => Output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && !l.StartsWith("##DA-RESULT|", StringComparison.Ordinal));
}

/// <summary>One result of a live "Search WinGet online" query.</summary>
public sealed record OnlinePackage(string Id, string Name, string Version);

/// <summary>Which auto-update configuration: the machine-wide one (SYSTEM task) or this user's.</summary>
public enum AutoUpdateScope
{
    Machine,
    User
}

/// <summary>autoupdate.json: whether background updating is on, what it covers, its weekly slot and its last run.</summary>
public sealed class AutoUpdateSettings
{
    public bool Enabled { get; set; }

    /// <summary>True: every installed app with an update, except the excluded ones. False: only <see cref="Included"/>.</summary>
    public bool AllApps { get; set; }

    public List<string> Included { get; set; } = new();
    public List<string> Excluded { get; set; } = new();

    /// <summary>English day name, "Sunday" to "Saturday".</summary>
    public string Day { get; set; } = "Sunday";

    /// <summary>24-hour "HH:mm".</summary>
    public string Time { get; set; } = "12:00";

    /// <summary>The exe the task runs (an installed copy, or the staged one in the AutoUpdate folder).</summary>
    public string TaskExe { get; set; } = "";

    public string LastRun { get; set; } = "";
    public string LastResult { get; set; } = "";
    public int? LastCode { get; set; }
}

/// <summary>An installed WinGet package matched to the Uninstaller's list, and the rule that matched it.</summary>
public sealed record UninstallMatch(InstalledPackage Package, SoftwareItem? Item, string Rule);
