using DeviceAdvisor.Services.Drivers;

namespace DeviceAdvisor.Models;

// =====================================================================================================================
// Driver Finder — the shared contract.
//
// Pipeline:  SystemIdentity + DeviceRecord[]  →  every IDriverSource that applies returns DriverOffer[]  →
//            DriverMatcher pairs offers with devices and compares versions  →  DriverFinding[] for the page.
//
// Sources are discovered by reflection (every non-abstract IDriverSource with a public parameterless constructor),
// so adding a vendor is one new class and nothing else.
// =====================================================================================================================

/// <summary>The PC maker, normalised from Win32_ComputerSystem / Win32_BaseBoard manufacturer strings.</summary>
public enum OemVendor
{
    Unknown,
    Dell,
    HP,
    Lenovo,
    Microsoft,
    Asus,
    Acer,
    Msi,
    Samsung,
    Dynabook,
    Gigabyte,
    Razer,
    Apple,
    AsRock,
    Other
}

/// <summary>Who this machine is, as far as driver catalogs care. Read once per scan by SystemIdentityReader.</summary>
public sealed class SystemIdentity
{
    public OemVendor Vendor { get; set; }

    /// <summary>The board maker, used for custom-built PCs where the system manufacturer is a placeholder.</summary>
    public OemVendor BoardVendor { get; set; }

    public string RawManufacturer { get; set; } = "";   // Win32_ComputerSystem.Manufacturer
    public string Model { get; set; } = "";             // Win32_ComputerSystem.Model
    public string SystemSku { get; set; } = "";         // Win32_ComputerSystem.SystemSKUNumber (Dell System ID, HP SKU)
    public string SystemFamily { get; set; } = "";      // Win32_ComputerSystem.SystemFamily
    public string ProductVersion { get; set; } = "";    // Win32_ComputerSystemProduct.Version (Lenovo friendly name)
    public string ProductName { get; set; } = "";       // Win32_ComputerSystemProduct.Name
    public string BaseBoardManufacturer { get; set; } = "";
    public string BaseBoardProduct { get; set; } = "";  // HP platform ID (4 hex), board model on custom builds
    public string BiosVendor { get; set; } = "";
    public string BiosVersion { get; set; } = "";       // Win32_BIOS.SMBIOSBIOSVersion
    public DateTime? BiosDate { get; set; }

    /// <summary>
    /// Win32_BIOS.SerialNumber. PRIVATE: only sent to the maker's own site when the user has turned on the
    /// "Send the serial number" setting (DriverQueryContext.AllowSerial) and that maker's lookup needs it.
    /// </summary>
    public string SerialNumber { get; set; } = "";

    /// <summary>Lenovo machine type (first four characters of Model on Lenovo systems), empty elsewhere.</summary>
    public string LenovoMachineType { get; set; } = "";

    public string OsCaption { get; set; } = "";         // "Microsoft Windows 11 Pro"
    public string OsVersion { get; set; } = "";         // "10.0.26100"
    public int OsBuild { get; set; }
    public bool IsWindows11 => OsBuild >= 22000;
    public string OsDisplayVersion { get; set; } = "";  // "24H2"
    public bool Is64Bit { get; set; } = true;
    public bool IsArm64 { get; set; }

    /// <summary>True for a desktop board in a white-box case (system maker is "System manufacturer", "To Be Filled By O.E.M." …).</summary>
    public bool IsCustomBuild { get; set; }

    public string DisplayName => IsCustomBuild
        ? (BaseBoardManufacturer + " " + BaseBoardProduct).Trim() + " (custom build)"
        : (RawManufacturer + " " + (ProductVersion.Length > 0 && Vendor == OemVendor.Lenovo ? ProductVersion + " (" + Model + ")" : Model)).Trim();
}

/// <summary>How a device is attached; used for grouping and to decide which sources can help.</summary>
public enum DeviceBus
{
    Other,
    Pci,
    Usb,
    HdAudio,
    Acpi,
    Bluetooth,
    Hid,
    Display,     // DISPLAY\ monitors
    Software,    // SWD\, ROOT\ — software devices
    Storage,     // SCSI\, STORAGE\, NVME\, IDE\
    Printer
}

/// <summary>One device Windows can see: present now (or connected before), with or without a driver.</summary>
public sealed class DeviceRecord
{
    public string InstanceId { get; set; } = "";         // PNPDeviceID
    public string Name { get; set; } = "";
    public string Class { get; set; } = "";              // PNPClass ("Display", "Net", "MEDIA" …)
    public string ClassGuid { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public List<string> HardwareIds { get; set; } = new();   // most specific first, upper-case
    public List<string> CompatibleIds { get; set; } = new();
    public DeviceBus Bus { get; set; }

    /// <summary>PCI VEN / USB VID, 4 upper-case hex digits; empty when the id has none.</summary>
    public string VendorId { get; set; } = "";

    /// <summary>PCI DEV / USB PID, 4 upper-case hex digits.</summary>
    public string ProductId { get; set; } = "";

    /// <summary>PCI SUBSYS (8 hex), empty elsewhere.</summary>
    public string SubsystemId { get; set; } = "";

    public string Revision { get; set; } = "";

    public bool IsPresent { get; set; } = true;
    public int ProblemCode { get; set; }
    public string Status { get; set; } = "";

    /// <summary>Problem codes 28 / 1 / 18 or no driver bound at all.</summary>
    public bool HasNoDriver { get; set; }

    // ---- the installed driver, when one is bound (Win32_PnPSignedDriver) ----
    public string DriverVersion { get; set; } = "";
    public DateTime? DriverDate { get; set; }
    public string DriverProvider { get; set; } = "";
    public string InfName { get; set; } = "";           // oem12.inf or an inbox name
    public bool IsSigned { get; set; }
    public string Signer { get; set; } = "";

    /// <summary>The driver came with Windows (inbox INF, provider Microsoft). Updates from the hardware maker can still apply.</summary>
    public bool IsInboxDriver { get; set; }

    public bool IsThirdPartyPackage => InfName.StartsWith("oem", StringComparison.OrdinalIgnoreCase);

    /// <summary>System plumbing (ROOT\, SWD\, volume/volume-snapshot, legacy) that no maker publishes drivers for.</summary>
    public bool IsSystemPlumbing { get; set; }

    public override string ToString() => Name + " [" + InstanceId + "]";
}

public enum DriverCategory
{
    Driver,
    Bios,
    Firmware,
    Application,   // vendor control panels / utilities that ship drivers
    Other
}

public enum DriverInstallKind
{
    /// <summary>A folder with .inf files: pnputil /add-driver *.inf /subdirs /install.</summary>
    Inf,

    /// <summary>A vendor installer .exe run with SilentArgs (or interactively when SilentArgs is empty).</summary>
    Exe,

    /// <summary>msiexec /i file /qn /norestart.</summary>
    Msi,

    /// <summary>A .cab containing .inf files: expand, then as Inf.</summary>
    Cab,

    /// <summary>A zip containing .inf files or a setup.exe: extract, then Inf or Exe.</summary>
    Zip,

    /// <summary>Install through the Windows Update Agent (the offer's Payload is the IUpdate COM object).</summary>
    WindowsUpdate,

    /// <summary>No safe automated path: open InfoUrl in the browser for the user.</summary>
    Manual
}

public enum DriverImportance
{
    Optional,
    Recommended,
    Urgent
}

/// <summary>One driver/BIOS/firmware package an official source says exists for this machine or one of its devices.</summary>
public sealed class DriverOffer
{
    public string SourceKey { get; set; } = "";     // IDriverSource.Key
    public string SourceName { get; set; } = "";    // "Dell catalog", "Windows Update" …
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public DriverCategory Category { get; set; } = DriverCategory.Driver;

    /// <summary>The version as the vendor writes it.</summary>
    public string Version { get; set; } = "";

    /// <summary>
    /// The version in Windows driver form (a.b.c.d as it appears in Device Manager) when the vendor version differs
    /// (NVIDIA 566.36 ↔ 32.0.15.6636). DriverMatcher compares this against DeviceRecord.DriverVersion when set.
    /// </summary>
    public string WindowsDriverVersion { get; set; } = "";

    public DateTime? ReleaseDate { get; set; }
    public string DownloadUrl { get; set; } = "";
    public string InfoUrl { get; set; } = "";      // release notes / the vendor's support page for this package
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";       // upper-case hex; empty when the source gives none
    public string Sha1 { get; set; } = "";
    public string Md5 { get; set; } = "";
    public DriverInstallKind InstallKind { get; set; } = DriverInstallKind.Manual;
    public string SilentArgs { get; set; } = "";
    public bool RebootRequired { get; set; }
    public DriverImportance Importance { get; set; } = DriverImportance.Recommended;

    /// <summary>
    /// PnP hardware ids the package declares support for (upper-case). Empty means "for this model" without a device
    /// mapping — DriverMatcher then shows it as a system-level item (BIOS, firmware, chipset bundle, utilities).
    /// </summary>
    public List<string> HardwareIds { get; set; } = new();

    /// <summary>
    /// Optional matching hints when there are no hardware ids: a PCI/USB vendor id (4 hex) and a device class
    /// ("Display", "Net", "MEDIA", "Bluetooth" …). DriverMatcher uses them to pair the offer with an installed device.
    /// </summary>
    public string VendorIdHint { get; set; } = "";

    public string ClassHint { get; set; } = "";

    /// <summary>Exact device instance ids this offer was found for (Windows Update gives no hwid, but the search was per device).</summary>
    public List<string> ForInstanceIds { get; set; } = new();

    public string OsApplies { get; set; } = "";    // free text: "Windows 11 x64"

    /// <summary>The installed version this offer would replace when the source already knows it (WU, Lenovo detect).</summary>
    public string InstalledVersionHint { get; set; } = "";

    /// <summary>Source-specific state: the IUpdate COM object for Windows Update, a Lenovo descriptor URL, etc.</summary>
    public object? Payload { get; set; }

    public string Notes { get; set; } = "";

    public override string ToString() => $"{SourceName}: {Title} {Version}";
}

public enum FindingStatus
{
    UpToDate,
    UpdateAvailable,
    NoDriverInstalled,   // the device has no driver, and an offer exists
    MissingNoOffer,      // the device has no driver and no source has one
    InstalledIsNewer,    // the installed driver is newer than anything offered
    NotFound,            // a driver is installed; no source lists anything for it
    CheckManually,       // a source only offers a support-page link
    SystemPackage        // a model-level package (BIOS, firmware, utility) with no device to compare against
}

/// <summary>One row of Driver Finder: a device (or a system-level package) and what the sources say about it.</summary>
public sealed class DriverFinding
{
    public DeviceRecord? Device { get; set; }

    /// <summary>Every offer that matched, newest first. Best is Offers[0].</summary>
    public List<DriverOffer> Offers { get; set; } = new();

    public DriverOffer? Best => Offers.Count > 0 ? Offers[0] : null;
    public FindingStatus Status { get; set; }
    public string InstalledVersion { get; set; } = "";
    public DateTime? InstalledDate { get; set; }
    public string LatestVersion { get; set; } = "";
    public DateTime? LatestDate { get; set; }

    /// <summary>How the offer was paired with the device: "hardware id PCI\VEN_8086&DEV_A7A0", "vendor + class", "model".</summary>
    public string MatchedBy { get; set; } = "";

    /// <summary>Plain-language one-liner for the row ("Newer driver from Dell: 31.0.101.5590 (2024-07-10)").</summary>
    public string Summary { get; set; } = "";

    public string Title => Device?.Name ?? Best?.Title ?? "";
    public bool CanInstall => Best is { } b && b.InstallKind != DriverInstallKind.Manual && Status is FindingStatus.UpdateAvailable or FindingStatus.NoDriverInstalled or FindingStatus.SystemPackage;
}

/// <summary>What one source returned for one scan; shown on the Sources tab so failures are visible, not silent.</summary>
public sealed class DriverSourceResult
{
    public string SourceKey { get; set; } = "";
    public string SourceName { get; set; } = "";
    public bool Applies { get; set; } = true;
    public bool Ok { get; set; }
    public string Message { get; set; } = "";    // "312 packages for Latitude 7440" / "HTTP 403 from …" / "Not a Dell PC"
    public List<DriverOffer> Offers { get; set; } = new();
    public TimeSpan Duration { get; set; }
    public string Endpoint { get; set; } = "";   // the main URL queried, for the Sources tab and the log

    public static DriverSourceResult NotApplicable(IDriverSource s, string why) =>
        new() { SourceKey = s.Key, SourceName = s.Name, Applies = false, Ok = true, Message = why };

    public static DriverSourceResult Failed(IDriverSource s, string why, string endpoint = "") =>
        new() { SourceKey = s.Key, SourceName = s.Name, Ok = false, Message = why, Endpoint = endpoint };
}

/// <summary>Everything a source needs for one query.</summary>
public sealed class DriverQueryContext
{
    public required SystemIdentity Identity { get; init; }
    public required IReadOnlyList<DeviceRecord> Devices { get; init; }
    public IProgress<string>? Progress { get; init; }

    /// <summary>The user allowed sending the serial number to the maker's own site (off by default).</summary>
    public bool AllowSerial { get; init; }

    /// <summary>Include optional / non-critical packages (WU optional drivers, utilities).</summary>
    public bool IncludeOptional { get; init; } = true;

    /// <summary>How long a downloaded catalog stays fresh in the cache.</summary>
    public TimeSpan CatalogTtl { get; init; } = TimeSpan.FromHours(24);

    /// <summary>The device subset with a real vendor id (PCI/USB/HDAUDIO), present and not system plumbing.</summary>
    public IEnumerable<DeviceRecord> HardwareDevices => Devices.Where(d => d.IsPresent && !d.IsSystemPlumbing && d.VendorId.Length > 0);
}

/// <summary>
/// An official driver source. Implementations must be safe to call concurrently with other sources, honour the
/// cancellation token, never throw for "not found" (return a result), and only ever return download URLs on the
/// hosts listed in <see cref="AllowedDownloadHosts"/> over HTTPS.
/// </summary>
public interface IDriverSource
{
    /// <summary>Stable key used in settings and the log: "dell", "hp", "lenovo", "wu", "nvidia" …</summary>
    string Key { get; }

    string Name { get; }

    /// <summary>One line for the settings drawer and the Sources tab.</summary>
    string Description { get; }

    /// <summary>Lower runs first in the Sources list; also breaks ties when two sources offer the same version.</summary>
    int Priority { get; }

    /// <summary>Host names (exact, or ".suffix" for a domain and its subdomains) that downloads from this source may come from.</summary>
    IReadOnlyList<string> AllowedDownloadHosts { get; }

    /// <summary>Cheap check — no network. Return null when the source applies, or the reason it does not ("Not a Dell PC").</summary>
    string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices);

    Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct);
}

/// <summary>One saved driver backup (a folder under the app's backup root with a manifest.json).</summary>
public sealed class DriverBackupInfo
{
    public string Folder { get; set; } = "";
    public string RunId { get; set; } = "";
    public DateTime Created { get; set; }
    public string MachineName { get; set; } = "";
    public string SystemModel { get; set; } = "";
    public int PackageCount { get; set; }
    public long SizeBytes { get; set; }
    public string Reason { get; set; } = "";   // "Manual backup" / "Before installing Intel Graphics 31.0.101.5590"
    public List<DriverBackupEntry> Entries { get; set; } = new();

    /// <summary>The backup lives outside the app's own backup folder (a flash drive, a share, a folder the user chose).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsExternal { get; set; }

    /// <summary>A folder of driver files without a Device Advisor manifest (made by another tool or copied by hand).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsLooseFolder { get; set; }

    /// <summary>Made on a different PC than this one.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFromOtherPc => MachineName.Length > 0 && !string.Equals(MachineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
}

public sealed class DriverBackupEntry
{
    public string PublishedName { get; set; } = "";  // oem12.inf
    public string OriginalName { get; set; } = "";   // iigd_dch.inf
    public string Provider { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTime? Date { get; set; }
    public string SubFolder { get; set; } = "";      // folder inside the backup that holds this package
    public List<string> Devices { get; set; } = new(); // device names that used it at backup time
}

/// <summary>One third-party driver package in the Windows driver store (pnputil /enum-drivers).</summary>
public sealed class DriverStorePackage
{
    public string PublishedName { get; set; } = "";
    public string OriginalName { get; set; } = "";
    public string Provider { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTime? Date { get; set; }
    public string Signer { get; set; } = "";
    public bool InUse { get; set; }
    public List<string> Devices { get; set; } = new();

    /// <summary>An older version of a package whose newer version is also in the store and in use.</summary>
    public bool IsSuperseded { get; set; }
}
