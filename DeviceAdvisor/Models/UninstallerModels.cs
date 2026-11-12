namespace DeviceAdvisor.Models;

/// <summary>Which mechanism removes an application, so the right command and the right check are used for it.</summary>
public enum UninstallKind
{
    /// <summary>Nothing can be run: no command is registered, or the one there cannot be parsed safely.</summary>
    None,

    /// <summary>A program run directly with its own arguments.</summary>
    Program,

    /// <summary>A .cmd or .bat script, which only cmd.exe can run.</summary>
    Script,

    /// <summary>Windows Installer: <c>msiexec /x {ProductCode}</c>.</summary>
    Msi,

    /// <summary>A Microsoft Store (AppX / MSIX) package, removed for this account through PowerShell's Remove-AppxPackage.</summary>
    Store
}

/// <summary>
/// The exact process an uninstall would start. <see cref="CommandLine"/> is what CreateProcess receives, with
/// <see cref="Application"/> as its application name when it is known (the program is then never searched for).
/// </summary>
public sealed class UninstallCommand
{
    public UninstallKind Kind { get; init; }
    public string? Application { get; init; }
    public string CommandLine { get; init; } = "";

    /// <summary>The program the command starts, for the blade ("C:\Program Files\Foo\uninst.exe").</summary>
    public string Program { get; init; } = "";

    /// <summary>Its arguments as the registry gave them (or as rewritten, for an MSI /I that became /X).</summary>
    public string Arguments { get; init; } = "";

    /// <summary>Which registry value or rule the command came from ("QuietUninstallString", "ProductCode").</summary>
    public string Source { get; init; } = "";

    /// <summary>Why there is no command, when <see cref="Kind"/> is <see cref="UninstallKind.None"/>.</summary>
    public string? Reason { get; init; }

    /// <summary>True when the command runs without asking anything (quiet string, MSI /qb, Store removal).</summary>
    public bool Silent { get; init; }

    public bool CanRun => Kind != UninstallKind.None;

    public string Display => Kind == UninstallKind.None ? Reason ?? "No command." : CommandLine;
}

/// <summary>Where one application stands in a batch uninstall.</summary>
public enum UninstallStatus
{
    Ready,
    Waiting,
    Running,

    /// <summary>The uninstaller and every process it started have finished, and the uninstall entry is gone.</summary>
    Removed,

    /// <summary>Everything finished, but the uninstall entry is still there (declined, failed, or needs a restart first).</summary>
    StillInstalled,

    /// <summary>The batch was stopped before this one started, or its uninstaller reported that it was cancelled.</summary>
    Cancelled,

    /// <summary>The uninstaller could not be started, or is still running after the time limit.</summary>
    Failed,

    /// <summary>It cannot be removed from here: administrator rights, a protected entry, or no command.</summary>
    Blocked
}

/// <summary>
/// One application in the Uninstaller's list: the Software page's entry plus what this app has done with it.
/// The entry itself is never changed; what happened lives here.
/// </summary>
public sealed class UninstallTarget
{
    public UninstallTarget(SoftwareItem item) => Item = item;

    /// <summary>The Software page's entry; swapped for the fresh one when the list is read again.</summary>
    public SoftwareItem Item { get; set; }
    public UninstallStatus Status { get; set; } = UninstallStatus.Ready;

    /// <summary>One sentence on the last result ("Removed. Its uninstaller started 1 more process and waited for it.").</summary>
    public string Result { get; set; } = "";

    public int? ExitCode { get; set; }
    public DateTime? FinishedAt { get; set; }
    public TimeSpan? Took { get; set; }

    /// <summary>The command the last run used, for the blade and the log.</summary>
    public string CommandUsed { get; set; } = "";

    /// <summary>Why it cannot be ticked right now, or null.</summary>
    public string? BlockedReason { get; set; }

    /// <summary>The leftovers the last scan found for it.</summary>
    public List<LeftoverItem> Leftovers { get; } = new();

    public bool LeftoversScanned { get; set; }

    public bool IsStore => Item.IsStoreApp;

    /// <summary>"HKLM" entries are installed for every account; "HKCU" entries and Store packages for this one.</summary>
    public bool IsMachineWide => Item.RegistryKey.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) && !Item.IsStoreApp;

    public string TypeText => Item.IsStoreApp ? "Store" : IsMachineWide ? "Desktop · all users" : "Desktop · this user";

    public string StatusText => Status switch
    {
        UninstallStatus.Ready => "",
        UninstallStatus.Waiting => "Waiting",
        UninstallStatus.Running => "Uninstalling…",
        UninstallStatus.Removed => Leftovers.Count(l => !l.Removed) is var n and > 0 ? $"Removed · {n} leftover(s)" : "Removed",
        UninstallStatus.StillInstalled => "Still installed",
        UninstallStatus.Cancelled => "Cancelled",
        UninstallStatus.Failed => "Failed",
        UninstallStatus.Blocked => BlockedReason is null ? "Blocked" : "Needs attention",
        _ => ""
    };

    public RowStatus StatusKind => Status switch
    {
        UninstallStatus.Removed => RowStatus.Good,
        UninstallStatus.StillInstalled or UninstallStatus.Cancelled => RowStatus.Warning,
        UninstallStatus.Failed => RowStatus.Critical,
        UninstallStatus.Running or UninstallStatus.Waiting => RowStatus.Info,
        _ => RowStatus.None
    };
}

public enum LeftoverKind
{
    Folder,
    File,
    RegistryKey,
    Shortcut,
    Service,
    ScheduledTask
}

/// <summary>How sure the scan is that a leftover belonged to the removed application. Only certain and likely ones start ticked.</summary>
public enum LeftoverConfidence
{
    Certain,
    Likely,
    Uncertain
}

/// <summary>
/// One thing an uninstall left behind: a folder, a registry key, a shortcut, a service or a scheduled task, with the
/// rule that matched it in plain words, so nobody removes something without knowing why it was listed.
/// </summary>
public sealed class LeftoverItem
{
    public LeftoverKind Kind { get; init; }

    /// <summary>A file system path, a registry path ("HKCU\Software\Foo"), a service name or a task path.</summary>
    public string Path { get; init; } = "";

    public string Name { get; init; } = "";
    public string Reason { get; init; } = "";
    public LeftoverConfidence Confidence { get; init; }

    /// <summary>The application it was found for.</summary>
    public string App { get; init; } = "";

    public long SizeBytes { get; set; }

    /// <summary>Why it cannot be ticked (administrator rights, a protected path), or null.</summary>
    public string? BlockedReason { get; set; }

    /// <summary>For a service or a task: the program it runs, shown in the blade.</summary>
    public string Detail { get; init; } = "";

    public bool Removed { get; set; }

    /// <summary>What happened when it was removed, or why it was not.</summary>
    public string Outcome { get; set; } = "";

    public string KindText => Kind switch
    {
        LeftoverKind.Folder => "Folder",
        LeftoverKind.File => "File",
        LeftoverKind.RegistryKey => "Registry key",
        LeftoverKind.Shortcut => "Shortcut",
        LeftoverKind.Service => "Service",
        LeftoverKind.ScheduledTask => "Scheduled task",
        _ => ""
    };

    public string ConfidenceText => Confidence switch
    {
        LeftoverConfidence.Certain => "Certain",
        LeftoverConfidence.Likely => "Likely",
        _ => "Check first"
    };

    public RowStatus StatusKind => Removed ? RowStatus.Good
        : Outcome.Length > 0 ? RowStatus.Warning
        : Confidence == LeftoverConfidence.Uncertain ? RowStatus.Info : RowStatus.None;

    public bool IsFileSystem => Kind is LeftoverKind.Folder or LeftoverKind.File or LeftoverKind.Shortcut;
}
