using Microsoft.Win32;

namespace DeviceAdvisor.Models;

// =====================================================================================
// Registry Health: what a scan finds, and how sure it is.
// =====================================================================================

/// <summary>The kinds of dead reference Registry Health looks for.</summary>
public enum RegistryCategory
{
    FileTypeHandler,
    SharedDll,
    AppPath,
    UninstallEntry,
    StartupEntry,
    MuiCache,
    Font,
    SoundEvent,
    EmptyKey,
    IfeoDebugger,
    ComServer,
    ServiceImage
}

/// <summary>
/// How a category is treated. Safe findings start ticked; Security findings are listed and never fixed here;
/// Expert findings are listed unticked because Windows can legitimately point at a file that is not there yet.
/// </summary>
public enum RegistrySafety
{
    Safe,
    Security,
    Expert
}

/// <summary>What a fix does to the registry. Every kind is preceded by a .reg export of the key it touches.</summary>
public enum RegistryFixKind
{
    None,
    DeleteValues,
    DeleteKey,
    ClearDefaultValue
}

/// <summary>What the path parser concluded about the file an entry points at.</summary>
public enum TargetState
{
    /// <summary>The file (or folder) is there.</summary>
    Present,

    /// <summary>The parser is sure where the entry points and that nothing is there.</summary>
    Missing,

    /// <summary>The path is on a drive that is not here right now, or on a network or removable drive.</summary>
    DriveUnavailable,

    /// <summary>A guard decided not to judge it (Windows' own folder, a packaged app, a bare name, access denied…).</summary>
    Skipped,

    /// <summary>The value is not a file path at all (a URL, a GUID, a protocol).</summary>
    NotAPath
}

/// <summary>The parser's verdict on one value: the state, the path it settled on, and why.</summary>
public sealed record TargetCheck(TargetState State, string Path, string Reason)
{
    public bool IsMissing => State == TargetState.Missing;
}

/// <summary>A category's fixed facts: its name, how safe it is and how a fix works.</summary>
public sealed record RegistryCategoryInfo(RegistryCategory Category, string Name, RegistrySafety Safety, string Description, string FixText, int Order);

/// <summary>One entry Registry Health thinks is dead, with the evidence and what a fix would do.</summary>
public sealed class RegistryFinding
{
    public RegistryCategory Category { get; init; }
    public RegistrySafety Safety { get; init; }
    public RegistryHive Hive { get; init; }

    /// <summary>The key as stored, always in the 64-bit view; the 32-bit view is its WOW6432Node path.</summary>
    public string KeyPath { get; init; } = "";

    /// <summary>True when the entry lives in the 32-bit (WOW6432Node) view.</summary>
    public bool Wow64 { get; init; }

    /// <summary>The value(s) a value-level fix removes or clears. Empty for a key-level fix.</summary>
    public List<string> ValueNames { get; init; } = new();

    public RegistryFixKind Fix { get; init; }

    /// <summary>Short name for the table: the program, the file type, the font.</summary>
    public string Name { get; init; } = "";

    /// <summary>The raw data the verdict was reached on, exactly as stored (environment variables unexpanded).</summary>
    public string Evidence { get; init; } = "";

    /// <summary>Where the evidence was read: a sub-key of <see cref="KeyPath"/> ("" for the key itself) and a value name.</summary>
    public string EvidenceSubKey { get; init; } = "";

    public string EvidenceValue { get; init; } = "";

    /// <summary>True when the evidence is a value's name rather than its data (MUI cache, SharedDLLs).</summary>
    public bool EvidenceIsName { get; init; }

    /// <summary>The file it points at, after environment variables and arguments were taken apart.</summary>
    public string Target { get; init; } = "";

    public TargetState TargetState { get; init; }

    /// <summary>Why it is listed, in a sentence.</summary>
    public string Why { get; init; } = "";

    /// <summary>A caveat shown on the row and in the blade (drive not available, expert false-positive risk).</summary>
    public string Note { get; init; } = "";

    /// <summary>Extra facts for the blade (display name, publisher, install location).</summary>
    public List<(string Label, string Value)> Details { get; } = new();

    /// <summary>Set after a fix: what happened to this entry.</summary>
    public string Outcome { get; set; } = "";

    public bool IsMachineWide => Hive == RegistryHive.LocalMachine;

    public string HiveShort => Hive == RegistryHive.LocalMachine ? "HKLM" : Hive == RegistryHive.CurrentUser ? "HKCU" : Hive == RegistryHive.Users ? "HKU" : Hive.ToString();

    public string HiveLong => Hive == RegistryHive.LocalMachine ? "HKEY_LOCAL_MACHINE" : Hive == RegistryHive.CurrentUser ? "HKEY_CURRENT_USER" : Hive == RegistryHive.Users ? "HKEY_USERS" : Hive.ToString();

    /// <summary>HKCU\Software\… form, for the table, exclusions and copy.</summary>
    public string ShortKey => HiveShort + "\\" + KeyPath;

    public string FullKey => HiveLong + "\\" + KeyPath;

    /// <summary>The value a value-level fix acts on, for display; "(key)" for a key-level fix.</summary>
    public string ValueText => Fix == RegistryFixKind.DeleteKey ? "(whole key)" :
        ValueNames.Count == 0 ? "" : string.Join(", ", ValueNames.Select(n => n.Length == 0 ? "(Default)" : n));

    /// <summary>A stable identity across rescans: category, key and values.</summary>
    public string Id => Category + "|" + ShortKey + "|" + string.Join("|", ValueNames);

    /// <summary>The key a fix exports and changes: the key itself, or the key that holds the values.</summary>
    public string BackupKey => KeyPath;

    public bool IsFixable => Fix != RegistryFixKind.None && Safety != RegistrySafety.Security;

    /// <summary>Safe findings with a missing target on a drive that is here start ticked; nothing else does.</summary>
    public bool PreChecked => Safety == RegistrySafety.Safe && IsFixable && TargetState is TargetState.Missing or TargetState.NotAPath;

    /// <summary>The full record as text, for "Copy".</summary>
    public string Describe()
    {
        var lines = new List<string>
        {
            "Category: " + Category,
            "Key: " + FullKey + (Wow64 ? "  (32-bit view)" : ""),
        };
        if (ValueNames.Count > 0) lines.Add("Value: " + ValueText);
        if (Evidence.Length > 0) lines.Add("Data: " + Evidence);
        if (Target.Length > 0) lines.Add("Points at: " + Target + " (" + TargetState + ")");
        lines.Add("Why: " + Why);
        if (Note.Length > 0) lines.Add("Note: " + Note);
        foreach (var (label, value) in Details) lines.Add(label + ": " + value);
        return string.Join(Environment.NewLine, lines);
    }
}

/// <summary>One category's tally for a scan: what was looked at, what was flagged, and what the guards held back.</summary>
public sealed class RegistryCategoryStats
{
    public RegistryCategory Category { get; init; }
    public int Checked { get; set; }
    public int Flagged { get; set; }
    public int DriveUnavailable { get; set; }

    /// <summary>Entries a guard declined to judge, by reason ("Windows' own folder", "packaged app"…).</summary>
    public Dictionary<string, int> Skipped { get; } = new(StringComparer.Ordinal);

    public int SkippedTotal => Skipped.Values.Sum();

    public void Skip(string reason)
    {
        Skipped.TryGetValue(reason, out var n);
        Skipped[reason] = n + 1;
    }

    public string SkippedText => Skipped.Count == 0 ? "none"
        : string.Join(", ", Skipped.OrderByDescending(k => k.Value).Select(k => $"{k.Value} {k.Key}"));
}

/// <summary>The result of one scan.</summary>
public sealed class RegistryScanResult
{
    public List<RegistryFinding> Findings { get; } = new();
    public Dictionary<RegistryCategory, RegistryCategoryStats> Stats { get; } = new();
    public List<string> Problems { get; } = new();
    public TimeSpan Duration { get; set; }
    public DateTime When { get; set; } = DateTime.Now;

    /// <summary>Findings the exclusions list hid.</summary>
    public int Excluded { get; set; }

    public RegistryCategoryStats StatsFor(RegistryCategory c)
    {
        if (!Stats.TryGetValue(c, out var s)) Stats[c] = s = new RegistryCategoryStats { Category = c };
        return s;
    }
}
