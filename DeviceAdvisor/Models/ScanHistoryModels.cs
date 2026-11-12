namespace DeviceAdvisor.Models;

/// <summary>
/// One thing a scan found, reduced to what is compared between scans: a stable identity (never a PID, a timestamp or
/// a row position), the value whose change matters (a version, a command line), and text for people to read.
/// </summary>
public sealed class DriftItem
{
    /// <summary>The comparison category ("software", "admins", "persistence-wmi"…), see <c>DriftService.Categories</c>.</summary>
    public string Category { get; init; } = "";

    /// <summary>Normalised identity: two scans list the same thing when the category and this match.</summary>
    public string Id { get; init; } = "";

    public string Name { get; init; } = "";

    /// <summary>Compared between scans: a different value with the same identity is a "changed" row.</summary>
    public string Value { get; init; } = "";

    /// <summary>Context shown with a change and never compared (store, location, account).</summary>
    public string Detail { get; init; } = "";

    /// <summary>Category-specific weight: a listener reachable from the network, a hook away from its default, a root outside the Microsoft program.</summary>
    public bool Flag { get; init; }
}

/// <summary>Everything one scan contributes to a comparison, with the categories it could read in full.</summary>
public sealed class DriftSnapshot
{
    public DateTime GeneratedAt { get; init; }
    public string ComputerName { get; init; } = "";
    public bool Elevated { get; init; }

    /// <summary>Categories this scan read without an error. A category is only compared when both scans cover it.</summary>
    public List<string> Categories { get; } = new();

    public List<DriftItem> Items { get; } = new();
}

public enum DriftKind
{
    Added,
    Removed,
    Changed
}

/// <summary>One row of "Changes since last scan".</summary>
public sealed class DriftChange
{
    public string Category { get; init; } = "";
    public string Id { get; init; } = "";
    public DriftKind Kind { get; init; }
    public string Name { get; init; } = "";
    public string Before { get; init; } = "";
    public string After { get; init; } = "";
    public string Detail { get; init; } = "";
    public RowStatus Severity { get; init; }

    /// <summary>When the scan this was compared with ran.</summary>
    public DateTime BaselineAt { get; init; }

    public string KindText => Kind switch { DriftKind.Added => "New", DriftKind.Removed => "Removed", _ => "Changed" };
}

/// <summary>The result of comparing two snapshots.</summary>
public sealed class DriftReport
{
    public DriftSnapshot Baseline { get; init; } = new();
    public DriftSnapshot Current { get; init; } = new();
    public List<DriftChange> Changes { get; } = new();

    /// <summary>Categories in both scans, so compared.</summary>
    public List<string> Compared { get; } = new();

    /// <summary>Categories one of the two scans could not read, so left out.</summary>
    public List<string> NotCompared { get; } = new();

    public int Added => Changes.Count(c => c.Kind == DriftKind.Added);
    public int Removed => Changes.Count(c => c.Kind == DriftKind.Removed);
    public int ChangedCount => Changes.Count(c => c.Kind == DriftKind.Changed);
}

/// <summary>A scan saved in the history folder: its report file and the snapshot beside it.</summary>
public sealed class ScanHistoryEntry
{
    public string Id { get; init; } = "";
    public DateTime GeneratedAt { get; init; }
    public string ComputerName { get; init; } = "";
    public bool Elevated { get; init; }
    public int ItemCount { get; init; }
    public string ReportPath { get; init; } = "";
    public string SnapshotPath { get; init; } = "";
    public long Bytes { get; init; }

    public string Label => GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss") + " · " + (Elevated ? "administrator" : "standard user");
}
