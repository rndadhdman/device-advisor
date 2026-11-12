using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers.Sources;

/// <summary>
/// Intel: the catalog Intel Driver &amp; Support Assistant reads (verified 2026-11-11).
///   GET https://dsadata.intel.com/data/en → a ~150 KB zip. Only its software-configurations.json is read (an array of
///   packages, each with Files[] (Url, SHA-1, Size, OperatingSystems) and Components[] (Category, Version,
///   DetectionType, DetectionValues = hardware ids without the bus prefix, '*' wildcards allowed)). The zip also holds
///   DSA's rule DLLs; they are never extracted or loaded.
/// Matching: DetectionType "Default" components against each present device's hardware ids, then compatible ids.
/// One file URL returned 403 in research, so every file about to be offered is probed with a ranged GET first; a
/// failed probe turns the offer into a link to Intel's download page.
/// Chipset INF, Management Engine and Rapid Storage are not in this catalog (Intel leaves them to PC makers).
/// </summary>
public sealed partial class IntelSource : IDriverSource
{
    internal const string CatalogUrl = "https://dsadata.intel.com/data/en";
    private const string CacheName = "intel-dsa-en.zip";

    public string Key => "intel";
    public string Name => "Intel";

    public string Description =>
        "Intel Driver & Support Assistant's catalog: graphics, Wi-Fi, Bluetooth, Ethernet and NPU drivers matched by hardware id. " +
        "Chipset INF, Management Engine and Rapid Storage are not in it; those come from the PC maker or Windows Update.";

    public int Priority => 15;

    public IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "downloadmirror.intel.com", "download.intel.com" };

    public string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        if (!devices.Any(IsIntel)) return "No Intel device in this PC";
        if (identity.IsArm64) return "Intel's driver catalog is for x86/x64 Windows only";
        return null;
    }

    private static bool IsIntel(DeviceRecord d) =>
        d.IsPresent && !d.IsSystemPlumbing && (string.Equals(d.VendorId, "8086", StringComparison.OrdinalIgnoreCase) || string.Equals(d.VendorId, "8087", StringComparison.OrdinalIgnoreCase));

    public async Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct)
    {
        List<IntelPackage> packages;
        bool stale;
        try
        {
            context.Progress?.Report("Reading Intel's driver catalog…");
            string path;
            (path, stale) = await DriverHttp.GetCachedFileAsync(CatalogUrl, CacheName, context.CatalogTtl, ct, context.Progress).ConfigureAwait(false);
            packages = await Task.Run(() => ReadCatalog(path), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (SourceKit.IsOrdinary(ex))
        {
            SourceKit.Invalidate(CacheName);
            return DriverSourceResult.Failed(this, "Intel's catalog could not be read: " + ex.Message, CatalogUrl);
        }

        var matches = Match(packages, context.Devices, context.Identity);

        // Probe each file we are about to offer (bounded: only matched files, four at a time, 15 s each).
        var urls = matches.Select(m => m.File.Url).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var reachable = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        using (var gate = new SemaphoreSlim(4))
        {
            var probes = urls.Select(async u =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    context.Progress?.Report("Checking " + Path.GetFileName(new Uri(u).AbsolutePath) + "…");
                    return (u, await ProbeAsync(u, AllowedDownloadHosts, ct).ConfigureAwait(false));
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();
            foreach (var (u, ok) in await Task.WhenAll(probes).ConfigureAwait(false)) reachable[u] = ok;
        }

        var offers = matches.Select(m => BuildOffer(m, reachable.TryGetValue(m.File.Url, out var ok) && ok, context.IncludeOptional))
            .Where(o => o is not null).Select(o => o!).ToList();
        SourceKit.KeepAllowed(offers, AllowedDownloadHosts);
        var manual = offers.Count(o => o.InstallKind == DriverInstallKind.Manual);
        var text = offers.Count == 0
            ? $"Intel's catalog ({packages.Count} packages) lists nothing for the Intel devices in this PC"
            : $"{offers.Count} package match(es) from Intel's catalog ({packages.Count} packages)" +
              (manual > 0 ? $"; {manual} download link(s) did not answer, so those open Intel's page" : "");
        if (stale) text += " (Intel's catalog could not be refreshed; using the cached copy)";
        Log.Info("app-drivers", "Intel: " + text);
        return SourceKit.Ok(this, text, offers, CatalogUrl);
    }

    private static async Task<bool> ProbeAsync(string url, IReadOnlyList<string> hosts, CancellationToken ct)
    {
        if (!DriverHttp.IsAllowedHost(url, hosts)) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var final = await DriverHttp.ResolveAsync(url, timeout.Token).ConfigureAwait(false);
            var ok = final is not null && DriverHttp.IsAllowedHost(final.ToString(), hosts);
            if (!ok) Log.Warn("app-drivers", "Intel download did not answer a ranged GET: " + url);
            return ok;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Log.Warn("app-drivers", "Intel download probe timed out: " + url);
            return false;
        }
        catch (Exception ex) when (SourceKit.IsOrdinary(ex))
        {
            Log.Warn("app-drivers", "Intel download probe failed: " + url + ": " + ex.Message);
            return false;
        }
    }

    // ================================================================== catalog
    internal sealed record IntelFile(string Url, string Sha1, long Size, List<string> OperatingSystems);

    internal sealed record IntelComponent(string Category, string Version, string DetectionType, string ComparisonMask, List<string> Values, List<string> OsOverrides);

    internal sealed record IntelPackage(long Id, string Version, DateTime? ReleaseDate, string Name, string Details, string Url, string InstallOptions,
        bool AllowSilent, bool IsBeta, bool IsCritical, bool ForceReboot, bool Restricted, List<IntelFile> Files, List<IntelComponent> Components);

    internal sealed record IntelMatch(IntelPackage Package, IntelComponent Component, IntelFile File, DeviceRecord Device, string MatchedId);

    /// <summary>Opens the DSA zip and parses software-configurations.json only.</summary>
    internal static List<IntelPackage> ReadCatalog(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.Name, "software-configurations.json", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("software-configurations.json is not in Intel's catalog zip");
        if (entry.Length > 64L << 20) throw new InvalidDataException($"software-configurations.json is unexpectedly large ({entry.Length} bytes)");
        using var stream = entry.Open();
        return Parse(stream);
    }

    internal static List<IntelPackage> Parse(Stream json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        return Parse(doc.RootElement);
    }

    internal static List<IntelPackage> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        return Parse(doc.RootElement);
    }

    private static List<IntelPackage> Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Intel's catalog is not a list of packages");
        var list = new List<IntelPackage>();
        foreach (var p in root.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Object) continue;
            var files = new List<IntelFile>();
            if (p.TryGetProperty("Files", out var fs) && fs.ValueKind == JsonValueKind.Array)
                foreach (var f in fs.EnumerateArray())
                    files.Add(new IntelFile(Str(f, "Url"), Str(f, "Hash").ToUpperInvariant(), Num(f, "Size"), Strings(f, "OperatingSystems")));
            var comps = new List<IntelComponent>();
            if (p.TryGetProperty("Components", out var cs) && cs.ValueKind == JsonValueKind.Array)
                foreach (var c in cs.EnumerateArray())
                    comps.Add(new IntelComponent(Str(c, "Category"), Str(c, "Version"), Str(c, "DetectionType"), Str(c, "VersionComparisonMask"),
                        Strings(c, "DetectionValues"), Strings(c, "OperatingSystemOverrides")));
            var restricted = Bool(p, "IntelSystemOnly") || Strings(p, "BoardNumbers").Count > 0 || Strings(p, "ModelNumbers").Count > 0;
            list.Add(new IntelPackage(Num(p, "Id"), Str(p, "Version"),
                DateTime.TryParse(Str(p, "DisplayReleaseDate"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d.Date : null,
                Str(p, "Name"), Str(p, "Details"), Str(p, "Url"), Str(p, "InstallOptions"), Bool(p, "AllowSilentInstallation"), Bool(p, "IsBeta"),
                Bool(p, "IsCritical"), Bool(p, "ForceReboot"), restricted, files, comps));
        }
        return list;
    }

    // ================================================================== matching
    /// <summary>Every (package, component, device) where a Default detection value names one of the device's ids and a file fits the OS.</summary>
    internal static List<IntelMatch> Match(IReadOnlyList<IntelPackage> packages, IReadOnlyList<DeviceRecord> devices, SystemIdentity identity)
    {
        var present = devices.Where(d => d.IsPresent && !d.IsSystemPlumbing && (d.HardwareIds.Count > 0 || d.CompatibleIds.Count > 0)).ToList();
        var result = new List<IntelMatch>();
        foreach (var p in packages)
        {
            if (p.Restricted) continue; // board- or Intel-system-only packages: we cannot check the board number
            var file = p.Files.FirstOrDefault(f => f.Url.Length > 0 && OsFits(f.OperatingSystems, identity));
            if (file is null) continue;
            foreach (var d in present)
            {
                IntelMatch? best = null;
                foreach (var c in p.Components)
                {
                    if (!string.Equals(c.DetectionType, "Default", StringComparison.OrdinalIgnoreCase) || c.Values.Count == 0) continue;
                    if (c.OsOverrides.Count > 0 && !OsFits(c.OsOverrides, identity)) continue;
                    var id = FirstMatch(c.Values, d);
                    if (id is null) continue;
                    var m = new IntelMatch(p, c, file, d, id);
                    // Several components of one package can name the same device (one per INF); keep the newest version.
                    if (best is null || (DriverVersion.Compare(VersionOf(m), VersionOf(best)) ?? 0) > 0) best = m;
                }
                if (best is not null) result.Add(best);
            }
        }
        return result;
    }

    /// <summary>The device's first id (hardware ids, most specific first, then compatible ids) a detection value matches.</summary>
    internal static string? FirstMatch(List<string> values, DeviceRecord d)
    {
        foreach (var id in d.HardwareIds.Concat(d.CompatibleIds))
        {
            var bare = SourceKit.StripBus(id);
            foreach (var v in values)
            {
                if (v.Length == 0) continue;
                if (v.Contains('*') || v.Contains('?') ? SourceKit.Glob(v, bare) : string.Equals(v, bare, StringComparison.OrdinalIgnoreCase))
                    return id.ToUpperInvariant();
            }
        }
        return null;
    }

    /// <summary>
    /// Does a DSA OS list ("windows-11-24h2-64", "windows-10-22h2-32" …) cover this PC? The same Windows major and
    /// bitness must be listed, and this release must not be older than the oldest release listed (a release newer than
    /// the list is assumed covered: Intel adds new releases to the list late).
    /// </summary>
    internal static bool OsFits(IReadOnlyList<string> list, SystemIdentity id)
    {
        var major = id.IsWindows11 ? "windows-11-" : "windows-10-";
        var arch = id.Is64Bit ? "-64" : "-32";
        var mine = ReleaseOrdinal(Release(id));
        var listed = list.Where(s => s.StartsWith(major, StringComparison.OrdinalIgnoreCase) && s.EndsWith(arch, StringComparison.OrdinalIgnoreCase))
            .Select(s => ReleaseOrdinal(s[major.Length..^arch.Length])).Where(n => n > 0).ToList();
        return listed.Count > 0 && mine >= listed.Min();
    }

    /// <summary>"24h2" for this PC: the display version when it has that shape, else from the build number.</summary>
    internal static string Release(SystemIdentity id)
    {
        var dv = (id.OsDisplayVersion ?? "").Trim().ToLowerInvariant();
        if (ReleaseShape().IsMatch(dv)) return dv;
        var b = id.OsBuild;
        if (id.IsWindows11)
            return b >= 26200 ? "25h2" : b >= 26100 ? "24h2" : b >= 22631 ? "23h2" : b >= 22621 ? "22h2" : "21h2";
        return b >= 19045 ? "22h2" : b >= 19044 ? "21h2" : b >= 19043 ? "21h1" : b >= 19042 ? "20h2" : b >= 19041 ? "20h1" : b >= 18363 ? "19h2"
            : b >= 18362 ? "19h1" : b >= 17763 ? "rs5" : b >= 17134 ? "rs4" : b >= 16299 ? "rs3" : b >= 15063 ? "rs2" : b >= 14393 ? "rs1" : b >= 10586 ? "th2" : "th1";
    }

    private static int ReleaseOrdinal(string rel)
    {
        rel = rel.ToLowerInvariant();
        var m = ReleaseShape().Match(rel);
        if (m.Success) return int.Parse(rel[..2], CultureInfo.InvariantCulture) * 10 + (rel[3] - '0');
        return rel switch
        {
            "th1" => 1, "th2" => 2, "rs1" => 3, "rs2" => 4, "rs3" => 5, "rs4" => 6, "rs5" => 7,
            _ => 0
        };
    }

    private static string VersionOf(IntelMatch m)
    {
        if (m.Component.Version.Trim().Length > 0) return m.Component.Version.Trim();
        var v = FirstDotted().Match(m.Package.Version);
        return v.Success ? v.Value : m.Package.Version.Trim();
    }

    /// <summary>
    /// Applies a DSA VersionComparisonMask ("X.X.O.O": X = ignore, O = compare) by copying the ignored parts from the
    /// installed driver, so the matcher's full compare only weighs the parts Intel compares. Intel graphics compare
    /// only the last two parts (101.xxxx) even without a mask. Only an installed Intel driver is used.
    /// </summary>
    internal static string Comparable(string offered, string mask, string category, DeviceRecord d)
    {
        if (mask.Length == 0 && string.Equals(category, "Graphics", StringComparison.OrdinalIgnoreCase)) mask = "X.X.O.O";
        if (mask.Length == 0 || !d.DriverProvider.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return offered;
        var o = offered.Split('.');
        var i = DriverVersion.Clean(d.DriverVersion).Split('.');
        var k = mask.Split('.');
        if (o.Length != i.Length || o.Length != k.Length) return offered;
        for (var n = 0; n < o.Length; n++)
            if (k[n].Equals("X", StringComparison.OrdinalIgnoreCase)) o[n] = i[n];
        return string.Join(".", o);
    }

    private static readonly Regex SuiteName = new(@"Performance Suite(?! Drivers)|Connectivity Performance|Platform Performance|Arc.{0,3} Control", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static DriverOffer? BuildOffer(IntelMatch m, bool downloadReachable, bool includeOptional)
    {
        var p = m.Package;
        var version = VersionOf(m);
        if (version.Length == 0) return null;
        var suite = SuiteName.IsMatch(p.Name);
        if (suite && !includeOptional) return null;
        var ext = Path.GetExtension(new Uri(m.File.Url).AbsolutePath).ToLowerInvariant();
        var kind = ext switch
        {
            ".exe" => DriverInstallKind.Exe,
            ".msi" => DriverInstallKind.Msi,
            ".zip" => DriverInstallKind.Zip,
            ".cab" => DriverInstallKind.Cab,
            _ => DriverInstallKind.Manual
        };
        var title = SourceKit.CleanName(p.Name);
        var offer = new DriverOffer
        {
            SourceKey = "intel",
            SourceName = "Intel",
            Title = title,
            Description = SourceKit.CleanName(SourceKit.Text(p.Details)) is { Length: > 0 } det ? Fmt.Truncate(det, 300) : title,
            Category = suite ? DriverCategory.Application : DriverCategory.Driver,
            Version = version,
            WindowsDriverVersion = Comparable(version, m.Component.ComparisonMask, m.Component.Category, m.Device),
            ReleaseDate = p.ReleaseDate,
            DownloadUrl = downloadReachable && kind != DriverInstallKind.Manual ? m.File.Url : "",
            InfoUrl = p.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? p.Url : "https://www.intel.com/content/www/us/en/support/detect.html",
            SizeBytes = m.File.Size,
            Sha1 = m.File.Sha1,
            InstallKind = downloadReachable ? kind : DriverInstallKind.Manual,
            // Intel's own client only runs a package unattended when AllowSilentInstallation is set; otherwise it runs interactively.
            SilentArgs = downloadReachable && p.AllowSilent ? p.InstallOptions.Trim() : "",
            RebootRequired = p.ForceReboot,
            Importance = p.IsCritical ? DriverImportance.Urgent : p.IsBeta || suite ? DriverImportance.Optional : DriverImportance.Recommended,
            ClassHint = m.Component.Category switch
            {
                "Graphics" => "Display",
                "Wireless" or "LAN" => "Net",
                "Bluetooth" => "Bluetooth",
                _ => ""
            },
            OsApplies = OsLabel(m.File.OperatingSystems),
            Notes = (downloadReachable ? "" : "Intel's download link did not answer just now, so this opens Intel's download page. ") +
                    (p.AllowSilent ? "" : "Intel marks this package for interactive install, so its installer opens its own window. ") +
                    (suite ? "This is an Intel software suite, not a single device driver; the installed driver version is not compared with it." : "")
        };
        offer.Notes = offer.Notes.Trim();
        if (suite)
        {
            // A suite's version is not the device driver's version; leave it unpaired so it is shown as a model-level package.
            offer.WindowsDriverVersion = "";
            offer.ClassHint = "";
            return offer;
        }
        offer.HardwareIds.Add(m.MatchedId);
        // The catalog names a generic id (VEN&DEV, or a SUBSYS wildcard) that covers this device; carrying the device's own
        // most specific id as well lets the matcher pair it at the same strength as a SUBSYS-specific catalog entry.
        if (m.Device.HardwareIds.Count > 0 && !offer.HardwareIds.Contains(m.Device.HardwareIds[0])) offer.HardwareIds.Add(m.Device.HardwareIds[0].ToUpperInvariant());
        offer.ForInstanceIds.Add(m.Device.InstanceId);
        return offer;
    }

    /// <summary>["windows-10-22h2-64", "windows-11-24h2-64"] → "Windows 10 / 11 64-bit".</summary>
    internal static string OsLabel(IReadOnlyList<string> list)
    {
        var majors = list.Select(s => s.Split('-')).Where(p => p.Length >= 4 && p[0] == "windows").Select(p => p[1]).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (majors.Count == 0) return "";
        var bits = list.Any(s => s.EndsWith("-64", StringComparison.Ordinal)) ? (list.Any(s => s.EndsWith("-32", StringComparison.Ordinal)) ? "32/64-bit" : "64-bit") : "32-bit";
        return "Windows " + string.Join(" / ", majors) + " " + bits;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => (v.GetString() ?? "").Trim(),
            JsonValueKind.Number => v.GetRawText(),
            _ => ""
        } : "";

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n
        : e.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out n) ? n
        : 0;

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static List<string> Strings(JsonElement e, string name)
    {
        var list = new List<string>();
        if (e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var x in v.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String && x.GetString() is { Length: > 0 } s) list.Add(s.Trim());
        return list;
    }

    [GeneratedRegex(@"^\d\dh\d$")]
    private static partial Regex ReleaseShape();

    [GeneratedRegex(@"\d+(\.\d+)+")]
    private static partial Regex FirstDotted();

    // ------------------------------------------------------------------ self-test
    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck()
    {
        List<IntelPackage>? packages = null;
        string error = "";
        try
        {
            packages = Parse(IntelFixtures.Catalog);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        yield return ("catalog parse", packages is { Count: 4 } && packages[0].Id == 930514 && packages[0].Files[0].Sha1 == "EEA4C01D42C29B5DB4F9A258823AF6A7876B077A"
                                       && packages[0].Files[0].Size == 904501568 && packages[0].ReleaseDate == new DateTime(2026, 10, 2) && packages[0].InstallOptions == "--nouninstall",
            packages is null ? "not parsed: " + error : $"{packages.Count} packages; first {packages[0].Id} {packages[0].Version} sha1 {packages[0].Files[0].Sha1}");
        if (packages is null) yield break;

        var win11 = new SystemIdentity { OsBuild = 26100, OsDisplayVersion = "24H2", Is64Bit = true };
        var arc = new DeviceRecord
        {
            InstanceId = @"PCI\VEN_8086&DEV_5690&SUBSYS_12345678&REV_08\3&1", Name = "Intel(R) Arc(TM) A770M", Class = "Display", VendorId = "8086", ProductId = "5690",
            HardwareIds = { @"PCI\VEN_8086&DEV_5690&SUBSYS_12345678&REV_08", @"PCI\VEN_8086&DEV_5690&SUBSYS_12345678", @"PCI\VEN_8086&DEV_5690&CC_030000" },
            CompatibleIds = { @"PCI\VEN_8086&DEV_5690&REV_08", @"PCI\VEN_8086&DEV_5690", @"PCI\VEN_8086&CC_030000" },
            DriverVersion = "31.0.101.5590", DriverProvider = "Intel Corporation"
        };
        var wifi = new DeviceRecord
        {
            InstanceId = @"PCI\VEN_8086&DEV_2725&SUBSYS_00248086&REV_1A\4&2", Name = "Intel(R) Wi-Fi 6E AX210 160MHz", Class = "Net", VendorId = "8086", ProductId = "2725",
            HardwareIds = { @"PCI\VEN_8086&DEV_2725&SUBSYS_00248086&REV_1A", @"PCI\VEN_8086&DEV_2725&SUBSYS_00248086" },
            DriverVersion = "23.60.0.10", DriverProvider = "Intel"
        };
        var bt = new DeviceRecord
        {
            InstanceId = @"USB\VID_8087&PID_0032\5&3", Name = "Intel(R) Wireless Bluetooth(R)", Class = "Bluetooth", VendorId = "8087", ProductId = "0032",
            HardwareIds = { @"USB\VID_8087&PID_0032&REV_0000", @"USB\VID_8087&PID_0032" }, DriverVersion = "23.60.0.1", DriverProvider = "Intel Corporation"
        };
        var other = new DeviceRecord { InstanceId = @"PCI\VEN_10EC&DEV_8168\1", VendorId = "10EC", HardwareIds = { @"PCI\VEN_10EC&DEV_8168&SUBSYS_7E711462&REV_15" } };
        var matches = Match(packages, new[] { arc, wifi, bt, other }, win11);
        string Ids(DeviceRecord d) => string.Join(", ", matches.Where(x => ReferenceEquals(x.Device, d)).Select(x => x.Package.Id + " via " + x.MatchedId));
        yield return ("match arc (VEN&DEV via compatible id)", matches.Any(x => ReferenceEquals(x.Device, arc) && x.Package.Id == 930514 && x.MatchedId == @"PCI\VEN_8086&DEV_5690"), Ids(arc));
        yield return ("match wi-fi (SUBSYS wildcard)", matches.Any(x => ReferenceEquals(x.Device, wifi) && x.Package.Id == 926939 && x.MatchedId == @"PCI\VEN_8086&DEV_2725&SUBSYS_00248086"), Ids(wifi));
        yield return ("match bluetooth (USB)", matches.Any(x => ReferenceEquals(x.Device, bt) && x.Package.Id == 927576 && x.MatchedId == @"USB\VID_8087&PID_0032"), Ids(bt));
        yield return ("no match for others", matches.All(x => !ReferenceEquals(x.Device, other)), Ids(other).Length == 0 ? "Realtek NIC: no Intel package" : Ids(other));

        var arcOffer = BuildOffer(matches.First(x => ReferenceEquals(x.Device, arc)), true, true)!;
        yield return ("graphics offer", arcOffer.Version == "32.0.101.9150" && arcOffer.WindowsDriverVersion == "31.0.101.9150" && arcOffer.Sha1.Length == 40
                                        && arcOffer.InstallKind == DriverInstallKind.Exe && arcOffer.SilentArgs.Length == 0
                                        && arcOffer.HardwareIds.Contains(@"PCI\VEN_8086&DEV_5690&SUBSYS_12345678&REV_08"),
            $"{arcOffer.Title} {arcOffer.Version} compared as {arcOffer.WindowsDriverVersion}; {arcOffer.InstallKind} \"{arcOffer.SilentArgs}\"; ids {string.Join(", ", arcOffer.HardwareIds)}");
        var dead = BuildOffer(matches.First(x => ReferenceEquals(x.Device, wifi)), false, true)!;
        yield return ("unreachable → manual", dead.InstallKind == DriverInstallKind.Manual && dead.DownloadUrl.Length == 0 && dead.InfoUrl.StartsWith("https://www.intel.com/", StringComparison.Ordinal)
                                              && dead.Version == "24.70.0.3",
            $"{dead.Title}: {dead.InstallKind}, {dead.InfoUrl}");
        var suite = packages.First(x => x.Id == 927067);
        yield return ("suite is a package, not a driver", BuildOffer(new IntelMatch(suite, suite.Components[0], suite.Files[0], wifi, "X"), true, true) is { Category: DriverCategory.Application, HardwareIds.Count: 0 }
                                                       && BuildOffer(new IntelMatch(suite, suite.Components[0], suite.Files[0], wifi, "X"), true, false) is null,
            SourceKit.CleanName(suite.Name));

        var win11_22h2 = new SystemIdentity { OsBuild = 22621, OsDisplayVersion = "22H2", Is64Bit = true };
        var npuOs = new[] { "windows-11-23h2-64", "windows-11-24h2-64", "windows-11-25h2-64" };
        var newer = new SystemIdentity { OsBuild = 26300, OsDisplayVersion = "26H2", Is64Bit = true };
        yield return ("os list", OsFits(npuOs, win11) && !OsFits(npuOs, win11_22h2) && OsFits(npuOs, newer) && !OsFits(new[] { "windows-10-22h2-64" }, win11),
            "NPU list: 24H2 yes, 22H2 no, 26H2 yes; a Windows 10-only list on Windows 11: no");
        yield return ("glob", SourceKit.Glob("VEN_8086&DEV_02F0&SUBSYS_*8086", "VEN_8086&DEV_02F0&SUBSYS_00748086") && !SourceKit.Glob("VEN_8086&DEV_02F0&SUBSYS_*8086", "VEN_8086&DEV_02F0&SUBSYS_00741028"),
            "SUBSYS_*8086 matches 00748086, not 00741028");
    }
}

/// <summary>Trimmed entries from Intel's real software-configurations.json (dsadata.intel.com, 2026-11-11).</summary>
internal static class IntelFixtures
{
    internal const string Catalog = """
        [
          { "Id": 930514, "Version": "32.0.101.9150 WHQL Certified", "DisplayReleaseDate": "2026-10-02T00:00:00Z", "Name": "Intel® Arc™ Graphics - Windows*",
            "Details": "This download installs Intel® Graphics Driver 32.0.101.9150 WHQL Certified for Intel® Arc™ B-Series Graphics, Intel® Arc™ A-Series Graphics, and Intel® Core™ Ultra Processors with Intel® Arc™ Graphics.",
            "Url": "https://www.intel.com/content/www/us/en/download/785597/930514/intel-arc-graphics-windows.html", "IntelSystemOnly": false, "ForceReboot": false,
            "InstallOptions": "--nouninstall", "GroupId": "785597", "AllowSilentInstallation": false, "AllowAutomaticInstallation": false, "IsCritical": false, "IsBeta": false,
            "BoardNumbers": [], "ModelNumbers": [],
            "Files": [ { "Url": "https://downloadmirror.intel.com/930514/gfx_win_101.9150.exe", "Hash": "eea4c01d42c29b5db4f9a258823af6a7876b077a", "Size": 904501568,
                         "OperatingSystems": [ "windows-10-22h2-32", "windows-10-22h2-64", "windows-11-21h2-64", "windows-11-22h2-64", "windows-11-23h2-64", "windows-11-24h2-64", "windows-11-25h2-64" ] } ],
            "Components": [ { "Category": "Graphics", "Version": "32.0.101.9150", "VersionDisplayMask": null, "VersionComparisonMask": null, "RevisionDate": "1970-01-01T00:00:00Z",
                              "DetectionType": "Default", "DetectionValues": [ "VEN_8086&DEV_5690", "VEN_8086&DEV_5690&SUBSYS_27D21558", "VEN_8086&DEV_5691", "VEN_8086&DEV_5691&SUBSYS_1A011EC9" ],
                              "DchDriver": true, "OperatingSystemOverrides": [] } ] },
          { "Id": 926939, "Version": "24.70.0", "DisplayReleaseDate": "2026-09-08T07:00:00Z", "Name": "Intel® Wireless Wi-Fi Drivers for Windows® 10 and Windows 11*",
            "Details": "This download installs the Windows® 10 and Windows 11* Wi-Fi package drivers 24.70.0 for the Intel® Wi-Fi 7/Wi-Fi 6E/Wi-Fi 6 and Intel® 9000 series Wireless Adapters",
            "Url": "https://www.intel.com/content/www/us/en/download/19351/926939/intel-wireless-wi-fi-drivers-for-windows-10-and-windows-11.html", "IntelSystemOnly": false, "ForceReboot": false,
            "InstallOptions": "", "AllowSilentInstallation": false, "IsCritical": false, "IsBeta": false, "BoardNumbers": [], "ModelNumbers": [],
            "Files": [ { "Url": "https://downloadmirror.intel.com/926939/WiFi-24.70.0-Driver64-Win10-Win11.exe", "Hash": "f2e5c78295ad5a816b2ee1ff54a9e526467a7753", "Size": 54400872,
                         "OperatingSystems": [ "windows-10-22h2-64", "windows-11-21h2-64", "windows-11-22h2-64", "windows-11-23h2-64", "windows-11-24h2-64", "windows-11-25h2-64" ] } ],
            "Components": [ { "Category": "Wireless", "Version": "24.70.0.3", "VersionComparisonMask": null, "DetectionType": "Default",
                              "DetectionValues": [ "VEN_8086&DEV_02F0&SUBSYS_*8086", "VEN_8086&DEV_2725&SUBSYS_*8086", "VEN_8086&DEV_272B&SUBSYS_*8086" ], "OperatingSystemOverrides": [] } ] },
          { "Id": 927576, "Version": "24.70.0", "DisplayReleaseDate": "2026-09-08T00:00:00Z", "Name": "Intel® Wireless Bluetooth® Drivers for Windows® 10 and Windows 11*",
            "Details": "Installs Intel® Wireless Bluetooth® version 24.70.0 Driver version varies depending on the wireless adapter installed.",
            "Url": "https://www.intel.com/content/www/us/en/download/18649/927576/intel-wireless-bluetooth-drivers-for-windows-10-and-windows-11.html", "InstallOptions": "", "AllowSilentInstallation": false,
            "BoardNumbers": [], "ModelNumbers": [],
            "Files": [ { "Url": "https://downloadmirror.intel.com/927576/BT-24.70.0-64UWD-Win10-Win11.exe", "Hash": "d81106907233cd40a71f6f1799b0c515fe5bf16d", "Size": 64352072,
                         "OperatingSystems": [ "windows-10-22h2-64", "windows-11-21h2-64", "windows-11-24h2-64", "windows-11-25h2-64" ] } ],
            "Components": [ { "Category": "Bluetooth", "Version": "24.70.0.4", "DetectionType": "Default", "DetectionValues": [ "VEN_8086&DEV_4D76&SUBSYS_*8086" ], "OperatingSystemOverrides": [] },
                            { "Category": "Bluetooth", "Version": "24.70.0.4", "DetectionType": "Default", "DetectionValues": [ "VID_8087&PID_0025", "VID_8087&PID_0026", "VID_8087&PID_0032", "VID_8087&PID_0033" ],
                              "OperatingSystemOverrides": [ "windows-10-22h2-64", "windows-11-21h2-64", "windows-11-24h2-64", "windows-11-25h2-64" ] } ] },
          { "Id": 927067, "Version": "50.26.623.243", "DisplayReleaseDate": "2026-09-02T07:00:00Z", "Name": "Intel® Connectivity Performance Suite (ICPS) for Intel® Wireless Products, and Intel® Connectivity Manager (ICM)",
            "Url": "https://www.intel.com/content/www/us/en/download/738623/927067/intel-connectivity-performance-suite-icps-for-intel-wireless-products-and-intel-connectivity-manager-icm.html", "InstallOptions": "", "AllowSilentInstallation": false,
            "BoardNumbers": [], "ModelNumbers": [],
            "Files": [ { "Url": "https://downloadmirror.intel.com/927067/IntelConnectivityPerformanceSuite-50.26.623.243.exe", "Hash": "d4f0adee5f91b7cbdf886c6e88444ec9d53a5a02", "Size": 22393624,
                         "OperatingSystems": [ "windows-10-22h2-64", "windows-11-21h2-64", "windows-11-24h2-64", "windows-11-25h2-64" ] } ],
            "Components": [ { "Category": "Wireless", "Version": "50.26.623.243", "DetectionType": "Default", "DetectionValues": [ "VID_8086&PID_ICPS&SID_0001" ], "OperatingSystemOverrides": [] } ] }
        ]
        """;
}
