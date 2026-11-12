using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers.Sources;

/// <summary>
/// Microsoft Surface. Microsoft publishes no machine-readable per-driver catalog for Surface: drivers and UEFI/firmware
/// ship through Windows Update (the "wu" source matches them per device), plus one all-in-one MSI pack per model on the
/// Download Center. Driver Finder does not scrape the Download Center, so this source only points at Microsoft's
/// official "Download drivers and firmware for Surface" page for the PC's family. No network I/O.
/// </summary>
public sealed class SurfaceSource : IDriverSource
{
    internal const string SourceKeyValue = "surface";
    internal const string SourceNameValue = "Microsoft Surface";

    /// <summary>The index page (verified 2026-11-11; the support.microsoft.com short link redirects here).</summary>
    internal const string IndexUrl = "https://support.microsoft.com/en-us/surface/drivers-firmware/download-drivers-and-firmware-for-surface";

    private const string FamilyBase = "https://support.microsoft.com/en-us/surface/drivers-firmware/download-drivers-and-firmware-for-surface-";

    /// <summary>Family pages the index lists, most specific first ("Laptop Studio" before "Laptop").</summary>
    private static readonly (string Match, string Slug)[] Families =
    {
        ("Laptop Studio", "laptop-studio"),
        ("Laptop Go", "laptop-go"),
        ("Laptop", "laptop"),
        ("Pro", "pro"),
        ("Go", "go"),
        ("Book", "book"),
        ("Studio", "studio"),
        ("Hub", "hub"),
        ("Surface 3", "3")
    };

    public string Key => SourceKeyValue;
    public string Name => SourceNameValue;

    public string Description =>
        "Surface drivers and firmware come through Windows Update; this adds a link to Microsoft's driver and firmware pack page for this Surface model.";

    public int Priority => 30;

    // Nothing is downloaded from this source; the MSI packs live on download.microsoft.com.
    public IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "download.microsoft.com" };

    public string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        if (identity.Vendor != OemVendor.Microsoft) return "Not a Microsoft Surface PC";
        if (!IsSurface(identity)) return "This Microsoft-made PC is not a Surface (" + (identity.Model.Trim().Length > 0 ? identity.Model.Trim() : "no model name") + ").";
        return null;
    }

    internal static bool IsSurface(SystemIdentity identity) =>
        identity.Model.Contains("Surface", StringComparison.OrdinalIgnoreCase) || identity.SystemFamily.Contains("Surface", StringComparison.OrdinalIgnoreCase);

    /// <summary>The family page for a model name ("Surface Laptop 6 for Business" → …-surface-laptop), else the index page.</summary>
    internal static string PageFor(string model)
    {
        var m = " " + (model ?? "").Replace("Microsoft", "", StringComparison.OrdinalIgnoreCase).Replace(",", " ").Trim() + " ";
        foreach (var (match, slug) in Families)
        {
            var needle = match.StartsWith("Surface", StringComparison.Ordinal) ? " " + match + " " : "Surface " + match;
            if (m.Contains(needle, StringComparison.OrdinalIgnoreCase)) return FamilyBase + slug;
        }
        return IndexUrl;
    }

    public Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var identity = context.Identity;
        var model = identity.Model.Trim().Length > 0 ? identity.Model.Trim() : identity.SystemFamily.Trim();
        var page = PageFor(model.Length > 0 ? model : identity.SystemFamily);
        var result = new DriverSourceResult
        {
            SourceKey = Key,
            SourceName = Name,
            Ok = true,
            Endpoint = page,
            Message = "Microsoft ships Surface drivers and firmware through Windows Update; the Windows Update source covers them.",
            Offers =
            {
                new DriverOffer
                {
                    SourceKey = Key,
                    SourceName = Name,
                    Title = "Surface driver and firmware pack (MSI)",
                    Description = "Microsoft's all-in-one driver and firmware installer for " + (model.Length > 0 ? model : "this Surface") +
                                  ". Pick the MSI for this model and Windows version on Microsoft's page; it installs with msiexec /i <file> /quiet /norestart.",
                    Category = DriverCategory.Firmware,
                    InstallKind = DriverInstallKind.Manual,
                    InfoUrl = page,
                    Importance = DriverImportance.Optional,
                    OsApplies = identity.IsWindows11 ? "Windows 11" : "Windows 10",
                    Notes = "Microsoft publishes no hash for the MSI packs; check that the file is signed by Microsoft Corporation before running it."
                }
            }
        };
        return Task.FromResult(result);
    }

    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck()
    {
        var results = new List<(string, bool, string)>();
        void Add(string check, bool ok, string detail) => results.Add(("Surface: " + check, ok, detail));
        Add("family page", PageFor("Surface Laptop 6 for Business") == FamilyBase + "laptop"
                           && PageFor("Microsoft Surface Laptop, 7th Edition") == FamilyBase + "laptop"
                           && PageFor("Surface Laptop Studio 2") == FamilyBase + "laptop-studio"
                           && PageFor("Surface Pro 11th Edition") == FamilyBase + "pro"
                           && PageFor("Surface Go 4") == FamilyBase + "go"
                           && PageFor("Surface 3") == FamilyBase + "3"
                           && PageFor("Virtual Machine") == IndexUrl,
            "Laptop / Laptop Studio / Pro / Go / Surface 3 → family pages; anything else → the index page");
        var src = new SurfaceSource();
        Add("applies", src.NotApplicableReason(new SystemIdentity { Vendor = OemVendor.Microsoft, Model = "Surface Pro 9" }, Array.Empty<DeviceRecord>()) is null
                       && src.NotApplicableReason(new SystemIdentity { Vendor = OemVendor.Microsoft, Model = "Virtual Machine" }, Array.Empty<DeviceRecord>()) is not null
                       && src.NotApplicableReason(new SystemIdentity { Vendor = OemVendor.Dell, Model = "Latitude 7450" }, Array.Empty<DeviceRecord>()) is not null,
            "Surface Pro 9 yes; Hyper-V \"Virtual Machine\" and a Dell no");
        return results;
    }
}
