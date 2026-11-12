namespace DeviceAdvisor.Models;

/// <summary>Where a record of a program running came from.</summary>
public enum UsageSource
{
    /// <summary>C:\Windows\Prefetch: every program Windows prefetches, with its last eight run times and a run count.</summary>
    Prefetch,
    /// <summary>The Background Activity Moderator's per-user list of programs and the last time each ran.</summary>
    Bam,
    /// <summary>Explorer's UserAssist counters: programs started from Start, the taskbar, the desktop or Explorer.</summary>
    UserAssist
}

/// <summary>
/// One program seen running. <see cref="Target"/> is a full path with a drive letter, or, for a Microsoft Store app,
/// its package family name or application user model id ("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App").
/// </summary>
/// <see cref="Via"/> is the shortcut it was started from, when UserAssist recorded the shortcut (or the app id a
/// shortcut carries) rather than the program; the program is then the shortcut's target.
public sealed record UsageRecord(string Target, DateTime LastRun, int? RunCount, UsageSource Source, string User, string? Via = null)
{
    public bool IsPath => Target.Length > 2 && Target[1] == ':';
    public string FileName => IsPath ? System.IO.Path.GetFileName(Target) : Target;
}

public enum UsageState
{
    /// <summary>At least one of its programs has a run record.</summary>
    Used,
    /// <summary>It has programs, the records were readable, and none of them shows any of its programs running.</summary>
    NotSeen,
    /// <summary>Nothing in its folder is a program you would start: a runtime, driver, library, codec or add-in.</summary>
    NoPrograms,
    /// <summary>No folder or package is recorded for it, or no usage record could be read at all.</summary>
    Unknown
}

/// <summary>What the usage records say about one installed application.</summary>
public sealed class SoftwareUsage
{
    public UsageState State { get; init; }
    public DateTime? LastUsed { get; init; }
    /// <summary>The record that gave <see cref="LastUsed"/>.</summary>
    public UsageRecord? Latest { get; init; }
    /// <summary>Every matching record, newest first, one per program and source.</summary>
    public IReadOnlyList<UsageRecord> Records { get; init; } = Array.Empty<UsageRecord>();
    /// <summary>The folders its programs were recognised by.</summary>
    public IReadOnlyList<string> Folders { get; init; } = Array.Empty<string>();
    /// <summary>One sentence on why the state is what it is.</summary>
    public string Note { get; init; } = "";

    /// <summary>Days since it was last used; for "not seen", days the records reach back (a lower bound).</summary>
    public int? IdleDays { get; init; }

    public string Cell => State switch
    {
        UsageState.Used => LastUsed?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "",
        UsageState.NotSeen => "Not seen",
        UsageState.NoPrograms => "—",
        _ => ""
    };
}

/// <summary>Everything the usage records hold on this PC, read once per scan.</summary>
public sealed class UsageSnapshot
{
    public List<UsageRecord> Records { get; } = new();
    public DateTime ReadAt { get; init; } = DateTime.Now;

    public bool PrefetchRead { get; set; }
    public int PrefetchFiles { get; set; }
    public int PrefetchUnreadable { get; set; }
    /// <summary>The oldest Prefetch record: how far back "not seen" can honestly reach.</summary>
    public DateTime? PrefetchOldest { get; set; }
    public string PrefetchNote { get; set; } = "";

    public bool BamRead { get; set; }
    public int BamUsers { get; set; }
    public string BamNote { get; set; } = "";

    public bool UserAssistRead { get; set; }
    public int UserAssistUsers { get; set; }
    public string UserAssistNote { get; set; } = "";

    public bool AnyRead => PrefetchRead || BamRead || UserAssistRead;
    /// <summary>Prefetch and BAM see every program that runs; UserAssist only what was started from the shell.</summary>
    public bool SeesEverything => PrefetchRead;

    /// <summary>How far back a "not seen" verdict reaches: the oldest Prefetch record, or nothing to go on.</summary>
    public DateTime? WindowStart => PrefetchRead ? PrefetchOldest : null;

    public string SourcesText
    {
        get
        {
            var parts = new List<string>();
            if (PrefetchRead) parts.Add($"Prefetch ({PrefetchFiles:N0} programs)");
            if (BamRead) parts.Add($"Background Activity Moderator ({BamUsers} account(s))");
            if (UserAssistRead) parts.Add($"UserAssist ({UserAssistUsers} account(s))");
            return parts.Count == 0 ? "None could be read" : string.Join(", ", parts);
        }
    }
}
