namespace DeviceAdvisor.Models;

/// <summary>What a Defender exclusion (or allow-list entry) applies to.</summary>
public enum DefenderExclusionKind
{
    Path,
    Extension,
    Process,
    IpAddress,
    /// <summary>Skipped by attack surface reduction rules only; the antivirus still scans it.</summary>
    AsrOnlyPath,
    /// <summary>A program allowed to change files in folders protected by controlled folder access.</summary>
    ControlledFolderApp
}

/// <summary>Where an entry was found. One entry can be set in more than one place.</summary>
[Flags]
public enum DefenderSource
{
    None = 0,
    /// <summary>Set on this device (Windows Security, Set-MpPreference, an installer).</summary>
    Local = 1,
    GroupPolicy = 2,
    /// <summary>Intune or another MDM, through the Policy CSP.</summary>
    Mdm = 4,
    /// <summary>Defender's own short-lived exclusions (TemporaryPaths).</summary>
    Temporary = 8
}

/// <summary>How one source of Defender settings answered: read, hidden from this account, absent, or failed.</summary>
public enum DefenderReadState
{
    Read,
    Hidden,
    NotConfigured,
    Failed
}

public sealed record DefenderSourceRead(string Name, DefenderReadState State, string Detail);

/// <summary>An attack surface reduction rule's mode, as Defender stores it (0, 1, 2, 5, 6).</summary>
public enum AsrMode
{
    NotConfigured,
    Off,
    Block,
    Audit,
    Warn,
    Unknown
}

/// <summary>Whether Microsoft Defender is the antivirus actually protecting the device.</summary>
public enum DefenderRole
{
    Active,
    Passive,
    NotRunning,
    Unknown
}

/// <summary>One Defender exclusion or controlled folder access allowed app, with its risk assessment.</summary>
public sealed class DefenderExclusionItem
{
    public DefenderExclusionKind Kind { get; init; }
    /// <summary>The value exactly as Defender stores it.</summary>
    public string Value { get; init; } = "";
    public DefenderSource Source { get; set; }
    public RowStatus Risk { get; set; } = RowStatus.Info;
    public string Reason { get; set; } = "";
    /// <summary>Further rules that matched below the top one, for the blade.</summary>
    public List<string> OtherReasons { get; } = new();
    public List<string> RuleIds { get; } = new();
    /// <summary>The value with environment variables expanded for this account, when it is a path.</summary>
    public string ResolvedPath { get; set; } = "";
    public bool? Exists { get; set; }
    public string Signature { get; set; } = "";

    public bool IsPolicy => (Source & (DefenderSource.GroupPolicy | DefenderSource.Mdm)) != 0;

    public string KindText => Kind switch
    {
        DefenderExclusionKind.Path => "Path",
        DefenderExclusionKind.Extension => "Extension",
        DefenderExclusionKind.Process => "Process",
        DefenderExclusionKind.IpAddress => "IP address",
        DefenderExclusionKind.AsrOnlyPath => "ASR-only path",
        DefenderExclusionKind.ControlledFolderApp => "Allowed app",
        _ => Kind.ToString()
    };

    public string SourceText => DefenderModelText.Source(Source);

    public string RiskText => Risk switch { RowStatus.Critical => "Critical", RowStatus.Warning => "Warning", _ => "Info" };
}

/// <summary>One attack surface reduction rule: its documented name and the mode each source sets.</summary>
public sealed class AsrRuleItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsKnown { get; init; }
    public AsrMode Mode { get; set; } = AsrMode.NotConfigured;
    public DefenderSource Source { get; set; }
    public AsrMode? LocalMode { get; set; }
    public AsrMode? GroupPolicyMode { get; set; }
    public AsrMode? MdmMode { get; set; }
    public RowStatus Status { get; set; } = RowStatus.None;
    public string Note { get; set; } = "";

    public string ModeText => DefenderModelText.Mode(Mode);
    public string SourceText => Source == DefenderSource.None ? "" : DefenderModelText.Source(Source);
}

/// <summary>Everything read about Defender's exclusions, ASR rules and controlled folder access in one pass.</summary>
public sealed class DefenderSnapshot
{
    public List<DefenderExclusionItem> Exclusions { get; } = new();
    /// <summary>True when Windows hid the local exclusion list from this account (not elevated).</summary>
    public bool ExclusionsHidden { get; set; }
    public List<DefenderSourceRead> Sources { get; } = new();

    public List<AsrRuleItem> AsrRules { get; } = new();
    public int AsrKnownTotal { get; set; }

    public int? CfaMode { get; set; }
    public DefenderSource CfaSource { get; set; }
    public List<DefenderExclusionItem> CfaAllowedApps { get; } = new();
    public bool CfaAppsHidden { get; set; }
    public List<string> CfaProtectedFolders { get; } = new();

    public DefenderRole Role { get; set; } = DefenderRole.Unknown;
    public string RunningMode { get; set; } = "";
    public List<string> OtherAntivirus { get; } = new();
    /// <summary>What the Defender role means for these settings, in a sentence or two.</summary>
    public string RoleNote { get; set; } = "";
}

internal static class DefenderModelText
{
    public static string Source(DefenderSource s)
    {
        var parts = new List<string>();
        if (s.HasFlag(DefenderSource.GroupPolicy)) parts.Add("Group Policy");
        if (s.HasFlag(DefenderSource.Mdm)) parts.Add("Intune / MDM");
        if (s.HasFlag(DefenderSource.Local)) parts.Add("Local");
        if (s.HasFlag(DefenderSource.Temporary)) parts.Add("Temporary (Defender)");
        return parts.Count == 0 ? "Unknown" : string.Join(" + ", parts);
    }

    public static string Mode(AsrMode m) => m switch
    {
        AsrMode.NotConfigured => "Not configured",
        AsrMode.Off => "Off",
        AsrMode.Block => "Block",
        AsrMode.Audit => "Audit",
        AsrMode.Warn => "Warn",
        _ => "Unknown"
    };
}
