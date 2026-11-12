namespace DeviceAdvisor.Models;

/// <summary>Entities attached to table rows. The management blade is built from these.</summary>

public sealed class SoftwareItem
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string Installed { get; set; } = "";
    public ulong SizeBytes { get; set; }
    public string Source { get; set; } = "";
    public string InstallLocation { get; set; } = "";
    public string InstallSource { get; set; } = "";
    public string UninstallString { get; set; } = "";
    public string QuietUninstallString { get; set; } = "";
    public string ModifyPath { get; set; } = "";
    public string HelpLink { get; set; } = "";
    public string AboutUrl { get; set; } = "";
    public string RegistryKey { get; set; } = "";
    public string ProductCode { get; set; } = "";
    public bool IsMsi { get; set; }
    public bool NoModify { get; set; }
    public bool NoRepair { get; set; }
    public bool NoRemove { get; set; }
    public string PackageFullName { get; set; } = "";
    public string DisplayIcon { get; set; } = "";
    /// <summary>When it was last used, from Windows' records of programs running; null until the collector fills it.</summary>
    public SoftwareUsage? Usage { get; set; }
    public bool IsStoreApp => PackageFullName.Length > 0;
    public bool CanUninstall => IsStoreApp || UninstallString.Length > 0 || QuietUninstallString.Length > 0 || (IsMsi && ProductCode.Length > 0);
    public bool CanRepair => IsStoreApp || (IsMsi && ProductCode.Length > 0 && !NoRepair) || (ModifyPath.Length > 0 && !NoModify);
}

public sealed class UserItem
{
    public string Name { get; set; } = "";
    public string FullName { get; set; } = "";
    public string Description { get; set; } = "";
    public string Sid { get; set; } = "";
    public bool Disabled { get; set; }
    public bool Lockout { get; set; }
    public bool PasswordRequired { get; set; }
    public bool PasswordExpires { get; set; }
    public bool PasswordChangeable { get; set; }
    public string LastLogon { get; set; } = "";
    public string Logons { get; set; } = "";
    public List<string> Groups { get; set; } = new();
    public bool IsAdministrator => Groups.Contains("Administrators", StringComparer.OrdinalIgnoreCase);
    public bool IsBuiltIn => Sid.EndsWith("-500") || Sid.EndsWith("-501") || Sid.EndsWith("-503") || Sid.EndsWith("-504");
    public bool IsCurrentUser => string.Equals(Name, Environment.UserName, StringComparison.OrdinalIgnoreCase);
}

public sealed class StartupItem
{
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public string Location { get; set; } = "";
    public string User { get; set; } = "";
    public bool Enabled { get; set; }
    public bool IsMachineWide => Location.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) || Location == "Common Startup";
    public bool IsFolderItem => Location is "Startup" or "Common Startup";
}

public sealed class ServiceItem
{
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public string State { get; set; } = "";
    public string StartMode { get; set; } = "";
    public bool DelayedAutoStart { get; set; }
    public string StartName { get; set; } = "";
    public string PathName { get; set; } = "";
    public int ProcessId { get; set; }
    public bool AcceptStop { get; set; }
    public bool AcceptPause { get; set; }
    public string ServiceType { get; set; } = "";
    public bool IsRunning => State == "Running";
}

public sealed class UpdateHistoryItem
{
    public DateTime Date { get; set; }
    public string Title { get; set; } = "";
    public string Kb { get; set; } = "";
    public string Result { get; set; } = "";
    public string Operation { get; set; } = "";
    public string Category { get; set; } = "";
    public string Description { get; set; } = "";
    public string SupportUrl { get; set; } = "";
    public int HResult { get; set; }
    public string UpdateId { get; set; } = "";
    public string ClientApplication { get; set; } = "";
}

public sealed class HotfixItem
{
    public string Id { get; set; } = "";
    public string Description { get; set; } = "";
    public string InstalledOn { get; set; } = "";
    public string InstalledBy { get; set; } = "";
    public string Caption { get; set; } = "";
}

/// <summary>An update returned by a live Windows Update search.</summary>
public sealed class UpdateItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Kb { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Categories { get; set; } = "";
    public string Type { get; set; } = "";
    public long SizeBytes { get; set; }
    public bool IsDownloaded { get; set; }
    public bool IsMandatory { get; set; }
    public bool EulaAccepted { get; set; }
    public bool AutoSelected { get; set; }
    public string RebootBehavior { get; set; } = "";
    public string SupportUrl { get; set; } = "";
    public string MoreInfoUrl { get; set; } = "";
    public DateTime? Published { get; set; }
    public string Deadline { get; set; } = "";
    public string DriverInfo { get; set; } = "";
    public string InstallState { get; set; } = "";

    /// <summary>The live IUpdate COM object, kept so it can be installed later.</summary>
    public object? Com { get; set; }
}

public sealed class PrinterItem
{
    public string Name { get; set; } = "";
    public string Driver { get; set; } = "";
    public string Port { get; set; } = "";
    public bool IsDefault { get; set; }
    public bool IsNetwork { get; set; }
    public bool IsShared { get; set; }
    public string Status { get; set; } = "";
    public string Location { get; set; } = "";
    public string Comment { get; set; } = "";
}

public sealed class VolumeItem
{
    public string Drive { get; set; } = "";
    public string Label { get; set; } = "";
    public string FileSystem { get; set; } = "";
    public int DriveType { get; set; }
    public ulong Size { get; set; }
    public ulong Free { get; set; }
    public string BitLocker { get; set; } = "";
    public string VolumeSerial { get; set; } = "";
    public bool IsLocalDisk => DriveType == 3;
}

public sealed class DiskItem
{
    public int Index { get; set; }
    public string Model { get; set; } = "";
    public string MediaType { get; set; } = "";
    public string Bus { get; set; } = "";
    public ulong Size { get; set; }
    public string Serial { get; set; } = "";
    public string Firmware { get; set; } = "";
    public string Health { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string Status { get; set; } = "";
    public int Partitions { get; set; }
}

public sealed class DeviceItem
{
    public string Name { get; set; } = "";
    public string Class { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string Status { get; set; } = "";
    public string Problem { get; set; } = "";
    public int ProblemCode { get; set; }
    public string Service { get; set; } = "";
    public string Driver { get; set; } = "";
    public bool IsDisabled => ProblemCode == 22;
}

public sealed class AdapterItem
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Id { get; set; } = "";
    public string Mac { get; set; } = "";
    public string Type { get; set; } = "";
    public string Status { get; set; } = "";
    public string Ipv4 { get; set; } = "";
    public string Ipv6 { get; set; } = "";
    public string Gateway { get; set; } = "";
    public string Dns { get; set; } = "";
    public string Dhcp { get; set; } = "";
    public string Speed { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string DnsSuffix { get; set; } = "";
}

public sealed class ProfileItem
{
    public string Account { get; set; } = "";
    public string Path { get; set; } = "";
    public string LastUsed { get; set; } = "";
    public bool Loaded { get; set; }
    public string Sid { get; set; } = "";
}

public enum ComplianceStatus
{
    Pass,
    Fail,
    Manual,
    NotApplicable,
    Unknown
}

public enum ComplianceSeverity
{
    Low,
    Medium,
    High
}

public sealed class ComplianceMapping
{
    public ComplianceMapping(string framework, string reference)
    {
        Framework = framework;
        Reference = reference;
    }

    public string Framework { get; }
    public string Reference { get; }
}

/// <summary>One benchmark control evaluated against this device, with its framework mappings and (optional) remediation.</summary>
public sealed class ComplianceControl
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Category { get; set; } = "";
    public string Description { get; set; } = "";
    public string Expected { get; set; } = "";
    public string Actual { get; set; } = "";
    public ComplianceStatus Status { get; set; } = ComplianceStatus.Unknown;
    public ComplianceSeverity Severity { get; set; } = ComplianceSeverity.Medium;
    public List<ComplianceMapping> Mappings { get; } = new();
    public string Remediation { get; set; } = "";
    public string? FixLabel { get; set; }
    public string? FixConfirm { get; set; }
    public bool FixNeedsRestart { get; set; }
    public Func<Task<Services.ActionResult>>? Fix { get; set; }
    public string? LearnMoreUrl { get; set; }

    public bool HasFix => Fix is not null;
    public string StatusText => Status switch
    {
        ComplianceStatus.Pass => "Pass",
        ComplianceStatus.Fail => "Fail",
        ComplianceStatus.Manual => "Manual check",
        ComplianceStatus.NotApplicable => "Not applicable",
        _ => "Unknown"
    };
    public string FrameworksText => string.Join(" · ", Mappings.Select(m => m.Framework + " " + m.Reference));
}

public enum ScannerKind
{
    BuiltIn,
    Download,
    GitHubZip
}

/// <summary>A command-line invocation of a scanner (e.g. "Quick scan").</summary>
public sealed class ScanMode
{
    public ScanMode(string label, string arguments, string description, bool isPrimary = false)
    {
        Label = label;
        Arguments = arguments;
        Description = description;
        IsPrimary = isPrimary;
    }

    public string Label { get; }

    /// <summary>
    /// The vendor switches, with {reports} {log} {db} {home} {systemdrive} {path} {windir} tokens.
    /// A leading @helper.exe runs that helper from the scanner folder instead of the main executable.
    /// </summary>
    public string Arguments { get; }

    public string Description { get; }
    public bool IsPrimary { get; }

    /// <summary>Set when the vendor does not allow this mode to be automated; the action is shown disabled with this text.</summary>
    public string? UnavailableReason { get; init; }

    /// <summary>False for modes that only report (no removal), so the confirmation prompt can say so.</summary>
    public bool Removes { get; init; }

    /// <summary>Definition/database refresh rather than a scan: reported differently and never asks about removal.</summary>
    public bool IsUpdate { get; init; }

    /// <summary>Extension of the file the {log} token expands to (the vendor decides the format).</summary>
    public string LogExtension { get; init; } = "log";

    /// <summary>Exit-code wording for this mode when it differs from the scanner's (freshclam vs clamscan).</summary>
    public Func<int, string>? ExitCodeText { get; init; }

    /// <summary>Exit codes that mean this mode ran, when they differ from the scanner's.</summary>
    public Func<int, bool>? IsSuccessExit { get; init; }

    /// <summary>The mode asks the user for a folder before running.</summary>
    public bool NeedsFolder => Arguments.Contains("{path}");

    public bool IsAutomatable => UnavailableReason is null && Arguments.Length > 0;
}

/// <summary>An on-demand scanner: either built into Windows or downloaded from the vendor when first used.</summary>
public sealed class ScannerItem
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Vendor { get; set; } = "";
    public string Type { get; set; } = "";
    public string Description { get; set; } = "";
    public string License { get; set; } = "";
    public string HomePage { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string GitHubRepo { get; set; } = "";
    public string GitHubAssetSuffix { get; set; } = "";
    public string FileName { get; set; } = "";
    public ScannerKind Kind { get; set; } = ScannerKind.Download;
    public bool Interactive { get; set; }
    public string InteractiveArguments { get; set; } = "";
    public List<ScanMode> Modes { get; } = new();

    /// <summary>Where the tool writes its report: a file, a folder, or {reports} for the scanner's own reports folder.</summary>
    public string LogPath { get; set; } = "";

    /// <summary>File pattern used when LogPath is a folder (e.g. "*.html" so Stinger's HTML report wins over stray files).</summary>
    public string LogPattern { get; set; } = "*.*";

    public string Notes { get; set; } = "";
    public Func<int, string>? ExitCodeText { get; set; }

    /// <summary>Exit codes that mean the scan ran (threats found is still a successful run). Defaults to 0 only.</summary>
    public Func<int, bool>? IsSuccessExit { get; set; }

    /// <summary>Scanners whose definitions are baked into the download expire; re-download before scanning after this many days.</summary>
    public int DefinitionsMaxAgeDays { get; set; }

    /// <summary>False for tools that scan happily as a standard user (ClamAV).</summary>
    public bool RequiresAdmin { get; set; } = true;

    /// <summary>Shown on the entry when nothing about it can be automated.</summary>
    public string? AutomationBlockedReason { get; set; }

    /// <summary>Text in the tool's own log that marks a detection, for scanners whose exit codes the vendor does not document.</summary>
    public string ThreatMarker { get; set; } = "";

    /// <summary>Set when the vendor has withdrawn the tool: nothing is offered but the explanation and the vendor page.</summary>
    public string? RetiredReason { get; set; }

    public bool IsRetired => RetiredReason is { Length: > 0 };

    /// <summary>Self-extracting downloads: the switches that unpack the archive without a window ("" = must be run by hand).</summary>
    public string ExtractArguments { get; set; } = "";

    /// <summary>The file that proves the self-extracting download has been unpacked.</summary>
    public string ExtractedMarker { get; set; } = "";

    public bool NeedsExtraction => ExtractedMarker.Length > 0;

    // Local state
    public string LocalFolder { get; set; } = "";
    public string ExecutablePath { get; set; } = "";
    public bool IsAvailable { get; set; }
    public DateTime? DownloadedAt { get; set; }
    public long SizeBytes { get; set; }
    public string Version { get; set; } = "";

    public bool SupportsSilent => Modes.Any(m => m.IsAutomatable);
    public bool NeedsDownload => Kind != ScannerKind.BuiltIn && !IsAvailable && !IsRetired;
    public bool ManualDownload => Kind == ScannerKind.Download && DownloadUrl.Length == 0 && !IsRetired;
    public bool DefinitionsStale => DefinitionsMaxAgeDays > 0 && DownloadedAt is { } d && (DateTime.Now - d).TotalDays > DefinitionsMaxAgeDays;
    public string StatusText => IsRetired
        ? "Discontinued by the vendor"
        : Kind == ScannerKind.BuiltIn
            ? "Built into Windows"
            : IsAvailable
                ? "Downloaded " + DownloadedAt?.ToString("yyyy-MM-dd HH:mm") + (DefinitionsStale ? " (definitions expired)" : "")
                : "Not downloaded";
}

/// <summary>A Microsoft Defender detection record.</summary>
public sealed class ThreatItem
{
    public string ThreatId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Category { get; set; } = "";
    public DateTime? Detected { get; set; }
    public string Resources { get; set; } = "";
    public string Process { get; set; } = "";
    public string Status { get; set; } = "";
    public bool ActionSuccess { get; set; }
    public string User { get; set; } = "";
    public bool IsActive => Status is "Detected" or "Quarantine failed" or "Remove failed" or "Clean failed";
}

public sealed class ProcessItem
{
    public int Pid { get; set; }
    public int ParentPid { get; set; }
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Description { get; set; } = "";
    public string Company { get; set; } = "";
    public double CpuPercent { get; set; }
    public long WorkingSet { get; set; }
    public long PrivateBytes { get; set; }
    public string User { get; set; } = "";
    public DateTime? Started { get; set; }
    public int Threads { get; set; }
    public int Handles { get; set; }
    public string CommandLine { get; set; } = "";
    public string WindowTitle { get; set; } = "";
    public string Priority { get; set; } = "";
    public string Signature { get; set; } = "";
    public bool IsSigned { get; set; }
    public bool IsProtected { get; set; }
    public bool IsCurrentProcess => Pid == Environment.ProcessId;
}

public sealed class ScheduledTaskItem
{
    public string Name { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Path { get; set; } = "";
    public string State { get; set; } = "";
    public bool Enabled { get; set; }
    public DateTime? LastRun { get; set; }
    public DateTime? NextRun { get; set; }
    public int LastResult { get; set; }
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
    public string RunAs { get; set; } = "";
    public string Action { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string Triggers { get; set; } = "";
    public bool IsMicrosoft => Folder.StartsWith("\\Microsoft", StringComparison.OrdinalIgnoreCase);
    public bool IsRunning => State == "Running";
}

public sealed class WifiProfileItem
{
    public string Name { get; set; } = "";
    public string Authentication { get; set; } = "";
    public string Cipher { get; set; } = "";
    public string ConnectionMode { get; set; } = "";
    public string Interface { get; set; } = "";
    public bool AllUsers { get; set; }
}

public sealed class CleanupItem
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Description { get; set; } = "";
    public long SizeBytes { get; set; }
    public int Files { get; set; }
    public bool Complete { get; set; } = true;
    public bool CanClean { get; set; }
    public bool NeedsAdmin { get; set; }
    public string CleanHint { get; set; } = "";
}

public sealed class FolderSizeItem
{
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public int Files { get; set; }
    public bool Complete { get; set; } = true;
}

public sealed class DriverItem
{
    public string DeviceName { get; set; } = "";
    public string DeviceClass { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTime? Date { get; set; }
    public bool IsSigned { get; set; }
    public string Signer { get; set; } = "";
    public string InfName { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string Description { get; set; } = "";
    public string HardwareId { get; set; } = "";
    public bool IsThirdParty => InfName.StartsWith("oem", StringComparison.OrdinalIgnoreCase);
}

public sealed class WingetItem
{
    public string Name { get; set; } = "";
    public string Id { get; set; } = "";
    public string Installed { get; set; } = "";
    public string Available { get; set; } = "";
    public string Source { get; set; } = "";
}

public sealed class HostItem
{
    public string Ip { get; set; } = "";
    public uint IpSort { get; set; }
    public string HostName { get; set; } = "";
    public string Mac { get; set; } = "";
    public string Vendor { get; set; } = "";
    public long PingMs { get; set; } = -1;
    public bool Alive { get; set; }
    public List<int> OpenPorts { get; set; } = new();
    public bool IsThisDevice { get; set; }
    public bool IsGateway { get; set; }
    public string Role => IsThisDevice ? "This device" : IsGateway ? "Gateway / router" : "";
}

public sealed class EventItem
{
    public DateTime Time { get; set; }
    public string Log { get; set; } = "";
    public string Provider { get; set; } = "";
    public int EventId { get; set; }
    public string Level { get; set; } = "";
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Message { get; set; } = "";
    public string Computer { get; set; } = "";
    public string User { get; set; } = "";
    public Dictionary<string, string> Fields { get; set; } = new();
    public string Severity { get; set; } = "Info";
    public string RecordId { get; set; } = "";
}

public sealed class CertificateItem
{
    public string Store { get; set; } = "";
    public string StoreLocation { get; set; } = "";
    public string Subject { get; set; } = "";
    public string FriendlyName { get; set; } = "";
    public string Issuer { get; set; } = "";
    public DateTime NotBefore { get; set; }
    public DateTime NotAfter { get; set; }
    public string Thumbprint { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string Algorithm { get; set; } = "";
    public int KeySize { get; set; }
    public bool HasPrivateKey { get; set; }
    public bool IsSelfSigned { get; set; }
    public string EnhancedKeyUsage { get; set; } = "";
    public string SubjectAlternativeNames { get; set; } = "";
    public string Flag { get; set; } = "";
    public bool IsRoot => Store == "Root" || Store == "AuthRoot";
    public int DaysToExpiry => (int)(NotAfter - DateTime.Now).TotalDays;
    public bool IsExpired => NotAfter < DateTime.Now;
}

public sealed class WmiSubscriptionItem
{
    public string BindingPath { get; set; } = "";
    public string FilterName { get; set; } = "";
    public string FilterQuery { get; set; } = "";
    public string ConsumerName { get; set; } = "";
    public string ConsumerType { get; set; } = "";
    public string ConsumerPayload { get; set; } = "";
    public string Namespace { get; set; } = "";
    public bool IsKnownGood { get; set; }
}

public sealed class ListenerItem
{
    public string Protocol { get; set; } = "";
    public string LocalAddress { get; set; } = "";
    public int Port { get; set; }
    public int Pid { get; set; }
    public string ProcessName { get; set; } = "";
    public string ProcessPath { get; set; } = "";
    public string ServiceNames { get; set; } = "";
    public string FirewallVerdict { get; set; } = "";
    public string FirewallRules { get; set; } = "";
    public bool ExposedToNetwork { get; set; }
    public string Signature { get; set; } = "";
    public string WellKnown { get; set; } = "";
}

public sealed class CveInfo
{
    public string Id { get; set; } = "";
    public double Score { get; set; }
    public string Severity { get; set; } = "";
    public string Summary { get; set; } = "";
    public DateTime? Published { get; set; }
}

public sealed class VulnerabilityItem
{
    public string App { get; set; } = "";
    public string Version { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string Cpe { get; set; } = "";
    public string Status { get; set; } = "";
    public List<CveInfo> Cves { get; set; } = new();
    public double MaxScore => Cves.Count == 0 ? 0 : Cves.Max(c => c.Score);
    public string Confidence { get; set; } = "";
    public int Checked { get; set; }
}

// ---------------------------------------------------------------------- data recovery

/// <summary>One item in a volume's Recycle Bin, read from its $I metadata file.</summary>
public sealed class RecycleBinItem
{
    /// <summary>The six-character identity shared by the $I and $R pair.</summary>
    public string Id { get; set; } = "";

    /// <summary>Drive the item was deleted on, e.g. "C:".</summary>
    public string Volume { get; set; } = "";

    public string Name { get; set; } = "";
    public string OriginalPath { get; set; } = "";
    public string OriginalFolder { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime? Deleted { get; set; }

    /// <summary>The $I metadata file.</summary>
    public string InfoFile { get; set; } = "";

    /// <summary>The $R file (or folder) holding the deleted content.</summary>
    public string DataFile { get; set; } = "";

    public bool IsFolder { get; set; }
    public string Sid { get; set; } = "";
    public string Account { get; set; } = "";
    public bool IsCurrentUser { get; set; }

    /// <summary>True when the $I metadata exists but its $R content does not: nothing can be restored.</summary>
    public bool DataMissing { get; set; }

    /// <summary>True when something already sits at the original path, so restoring would overwrite it.</summary>
    public bool TargetExists { get; set; }

    public string Kind => IsFolder ? "Folder" : "File";
}

/// <summary>A Volume Shadow Copy (a "previous version") of one volume.</summary>
public sealed class ShadowCopyItem
{
    public string Id { get; set; } = "";
    public string ShortId => Id.Trim('{', '}').Split('-').FirstOrDefault() ?? Id;

    /// <summary>\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN — the path a symbolic link is pointed at to browse it.</summary>
    public string DeviceObject { get; set; } = "";

    /// <summary>\\?\Volume{guid}\ of the volume the copy was taken from.</summary>
    public string VolumeName { get; set; } = "";

    /// <summary>Drive letter of that volume when one is assigned, e.g. "C:".</summary>
    public string Drive { get; set; } = "";

    public DateTime? Created { get; set; }
    public string Provider { get; set; } = "";
    public string State { get; set; } = "";
    public bool ClientAccessible { get; set; }
    public bool Persistent { get; set; }
    public string OriginatingMachine { get; set; } = "";
    public int Count { get; set; }

    /// <summary>Folder this copy is currently linked into, when Device Advisor has mounted it.</summary>
    public string MountPoint { get; set; } = "";

    public bool IsMounted => MountPoint.Length > 0;
    public string Age => Created is null ? "" : Services.Fmt.DaysAgo(Created);
}

/// <summary>Shadow-copy storage settings for one volume (vssadmin list shadowstorage).</summary>
public sealed class ShadowStorageItem
{
    public string Drive { get; set; } = "";
    public string OnDrive { get; set; } = "";
    public string Used { get; set; } = "";
    public string Allocated { get; set; } = "";
    public string Maximum { get; set; } = "";
    public bool Unbounded { get; set; }
}

public enum RecoveryToolKind
{
    Builtin,
    Store,
    Download
}

/// <summary>One way of running a recovery tool (winfr regular / extensive, PhotoRec whole disk / free space…).</summary>
public sealed class RecoveryMode
{
    public RecoveryMode(string key, string label, string description, bool isPrimary = false)
    {
        Key = key;
        Label = label;
        Description = description;
        IsPrimary = isPrimary;
    }

    public string Key { get; }
    public string Label { get; }
    public string Description { get; }
    public bool IsPrimary { get; }

    /// <summary>Set when this mode cannot be offered at all; the button is shown disabled with this text.</summary>
    public string? UnavailableReason { get; init; }

    /// <summary>NTFS-only modes (winfr Regular) are refused on FAT / exFAT / ReFS with an explanation.</summary>
    public bool NtfsOnly { get; init; }

    /// <summary>The mode writes recovered files somewhere, so a destination volume has to be chosen.</summary>
    public bool NeedsDestination { get; init; } = true;
}

/// <summary>An external data-recovery tool: built into Windows, from the Store, or downloaded on demand.</summary>
public sealed class RecoveryToolItem
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Vendor { get; set; } = "";
    public string Purpose { get; set; } = "";
    public string Description { get; set; } = "";
    public string License { get; set; } = "";
    public string HomePage { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Notes { get; set; } = "";
    public RecoveryToolKind Kind { get; set; } = RecoveryToolKind.Download;
    public bool RequiresAdmin { get; set; } = true;
    public List<RecoveryMode> Modes { get; } = new();

    /// <summary>winget package identifier used by the "Install" action, when one exists.</summary>
    public string WingetId { get; set; } = "";

    /// <summary>ms-windows-store: URI for the same package.</summary>
    public string StoreUri { get; set; } = "";

    /// <summary>Set when nothing about the tool can be driven without a person in front of it.</summary>
    public string? AutomationBlockedReason { get; set; }

    // Local state
    public string LocalFolder { get; set; } = "";
    public string ExecutablePath { get; set; } = "";
    public bool IsAvailable { get; set; }
    public DateTime? DownloadedAt { get; set; }
    public long SizeBytes { get; set; }
    public string Version { get; set; } = "";

    public bool NeedsDownload => Kind == RecoveryToolKind.Download && !IsAvailable;
    public bool NeedsInstall => Kind == RecoveryToolKind.Store && !IsAvailable;
    public string StatusText => Kind switch
    {
        RecoveryToolKind.Builtin => IsAvailable ? "Built into Windows" : "Not present on this edition of Windows",
        RecoveryToolKind.Store => IsAvailable ? "Installed" + (Version.Length > 0 ? " (" + Version + ")" : "") : "Not installed",
        _ => IsAvailable ? "Downloaded " + DownloadedAt?.ToString("yyyy-MM-dd HH:mm") : "Not downloaded"
    };
}

public sealed class BrowserExtensionItem
{
    public string Browser { get; set; } = "";
    public string Profile { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool FromStore { get; set; }
    public bool ForcedByPolicy { get; set; }
    public string InstalledAt { get; set; } = "";
    public List<string> Permissions { get; set; } = new();
    public List<string> RiskyPermissions { get; set; } = new();
    public string Path { get; set; } = "";
    public string Homepage { get; set; } = "";
    public string BrowserExe { get; set; } = "";
    public string BrowserProcess { get; set; } = "";
    public bool IsFirefox => Browser.StartsWith("Firefox", StringComparison.OrdinalIgnoreCase);
    public string StoreUrl => IsFirefox
        ? (Homepage.Length > 0 ? Homepage : "https://addons.mozilla.org/firefox/search/?q=" + Uri.EscapeDataString(Name))
        : (Browser.StartsWith("Edge", StringComparison.OrdinalIgnoreCase) ? "https://microsoftedge.microsoft.com/addons/detail/" + Id : "https://chromewebstore.google.com/detail/" + Id);
}
