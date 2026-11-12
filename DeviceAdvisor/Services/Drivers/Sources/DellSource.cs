using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers.Sources;

/// <summary>
/// Dell and Alienware: Dell's own update catalogs, the same ones Dell Command | Update reads.
///
/// Chain: https://downloads.dell.com/catalog/CatalogIndexPC.cab (signed cab → UTF-16 XML, namespace openmanage/cm/dm,
/// one GroupManifest per System ID) → the per-model cab it points to (SHA-256 checked against the index) → one
/// SoftwareComponent per package version. The per-model catalog keeps history (20 BIOS versions for a Latitude 7450),
/// so offers are grouped by ComponentType + the Dell componentID and only the newest version of each group is kept.
/// The machine key is the 4-hex Dell System ID in Win32_ComputerSystem.SystemSKUNumber; model names are not unique.
///
/// Packages are Dell Update Packages (DUP .exe), run silently with "/s". DUP exit codes (Dell KB 000148745):
///   0 SUCCESS · 1 ERROR · 2 REBOOT_REQUIRED · 3 DEP_SOFT_ERROR (same version, downgrade, or no supported device —
///   "already current / not applicable", not a failure) · 4 DEP_HARD_ERROR (prerequisite missing) ·
///   5 QUAL_HARD_ERROR (not applicable to this system) · 6 REBOOTING_SYSTEM.
/// The installer maps them through <see cref="ExitCodeMeaning"/>.
/// </summary>
public sealed partial class DellSource : IDriverSource
{
    internal const string SourceKeyValue = "dell";
    internal const string SourceNameValue = "Dell";
    internal const string IndexUrl = "https://downloads.dell.com/catalog/CatalogIndexPC.cab";

    public string Key => SourceKeyValue;
    public string Name => SourceNameValue;

    public string Description =>
        "Dell's update catalog for this model (looked up by Dell System ID): BIOS, firmware, drivers and Dell utilities, the same list Dell Command | Update uses.";

    public int Priority => 20;

    // Package URLs are baseLocation + path, and baseLocation is downloads.dell.com (verified 2026-11-11).
    public IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "downloads.dell.com" };

    public string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        if (identity.Vendor != OemVendor.Dell) return "Not a Dell PC";
        if (SystemIdFrom(identity.SystemSku).Length == 0 && identity.Model.Trim().Length == 0)
            return "This Dell PC reports neither a Dell System ID (SystemSKUNumber is \"" + identity.SystemSku.Trim() + "\") nor a model name.";
        return null;
    }

    /// <summary>
    /// What a Dell Update Package exit code means: Ok = the run did not fail (0, 2, 3, 6), Reboot = a restart is
    /// needed or under way (2, 6), Text = a sentence for the action log.
    /// </summary>
    public static (bool Ok, bool Reboot, string Text) ExitCodeMeaning(int exitCode) => exitCode switch
    {
        0 => (true, false, "Installed."),
        1 => (false, false, "The Dell update package reported an error (exit code 1)."),
        2 => (true, true, "Installed; restart the PC to finish (exit code 2)."),
        3 => (true, false, "Nothing to do: this version or a newer one is already installed, or the package found no supported device (exit code 3)."),
        4 => (false, false, "A prerequisite for this Dell package is missing (exit code 4)."),
        5 => (false, false, "This Dell package does not apply to this system (exit code 5)."),
        6 => (true, true, "Installed; the Dell package is restarting the PC (exit code 6)."),
        _ => (false, false, $"The Dell update package ended with an unknown exit code {exitCode}.")
    };

    public async Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var identity = context.Identity;
        var endpoint = IndexUrl;
        try
        {
            var sysId = SystemIdFrom(identity.SystemSku);
            context.Progress?.Report("Reading Dell's catalog index…");
            var (indexCab, indexStale) = await DriverHttp.GetCachedFileAsync(IndexUrl, "dell-CatalogIndexPC.cab", context.CatalogTtl, ct, context.Progress).ConfigureAwait(false);
            var index = ParseIndex(await LoadSignedCabXmlAsync(indexCab, "Dell", ct).ConfigureAwait(false));

            DellIndexEntry? entry = null;
            var how = "System ID " + sysId;
            if (sysId.Length > 0) entry = index.FirstOrDefault(e => string.Equals(e.SystemId, sysId, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                // No usable System ID (or one the index does not know): a model name is only trusted when it names one entry.
                var model = identity.Model.Trim();
                var byName = model.Length == 0 ? new List<DellIndexEntry>()
                    : index.Where(e => string.Equals(e.Model, model, StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(e.Brand + " " + e.Model, model, StringComparison.OrdinalIgnoreCase)).ToList();
                if (byName.Count == 1)
                {
                    entry = byName[0];
                    how = sysId.Length == 0
                        ? $"model name \"{model}\" (the PC reports no 4-digit System ID; SystemSKUNumber is \"{identity.SystemSku.Trim()}\")"
                        : $"model name \"{model}\" (System ID {sysId} is not in Dell's index)";
                }
                else
                {
                    var why = sysId.Length == 0
                        ? $"This Dell PC reports no 4-digit Dell System ID (SystemSKUNumber is \"{identity.SystemSku.Trim()}\")"
                          + (byName.Count > 1 ? $", and \"{model}\" matches {byName.Count} catalog entries." : $", and Dell's index has no single entry named \"{model}\".")
                        : $"Dell's catalog index has no entry for System ID {sysId} ({identity.Model.Trim()}).";
                    return new DriverSourceResult
                    {
                        SourceKey = Key, SourceName = Name, Ok = true, Message = why, Endpoint = IndexUrl, Duration = DateTime.UtcNow - started
                    };
                }
            }

            // ---- the per-model catalog -----------------------------------------------------------------------------
            endpoint = "https://" + entry.BaseLocation + "/" + entry.Path.TrimStart('/');
            if (!DriverHttp.IsAllowedHost(endpoint, AllowedDownloadHosts))
                return DriverSourceResult.Failed(this, "Dell's index points the model catalog at an unexpected host: " + endpoint, endpoint);
            context.Progress?.Report($"Downloading Dell's catalog for {entry.Brand} {entry.Model} ({entry.SystemId})…");
            var tag = entry.Sha256.Length >= 12 ? entry.Sha256[..12].ToLowerInvariant() : DriverHttp.SafeName(entry.Version);
            var cacheName = $"dell-model-{entry.SystemId.ToUpperInvariant()}-{tag}.cab";
            // The path changes with every catalog release, so a copy under this name never goes stale.
            var (modelCab, _) = await DriverHttp.GetCachedFileAsync(endpoint, cacheName, TimeSpan.FromDays(30), ct, context.Progress).ConfigureAwait(false);
            if (entry.Sha256.Length > 0)
            {
                var actual = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(modelCab, ct).ConfigureAwait(false)));
                if (!string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(modelCab);
                    return DriverSourceResult.Failed(this, "The Dell model catalog did not match the SHA-256 in Dell's index; it was discarded.", endpoint);
                }
            }
            RemoveOlderModelCabs(entry.SystemId, cacheName);

            var doc = await LoadSignedCabXmlAsync(modelCab, "Dell", ct).ConfigureAwait(false);
            var arch = identity.IsArm64 ? "ARM64" : identity.Is64Bit ? "x64" : "x86";
            var parsed = ParseModelCatalog(doc, identity.IsWindows11, arch, context.IncludeOptional);
            var offers = parsed.Offers.Where(o => DriverHttp.IsAllowedHost(o.DownloadUrl, AllowedDownloadHosts)).ToList();
            var dropped = parsed.Offers.Count - offers.Count;

            var os = (parsed.UsedWindows10Fallback || !identity.IsWindows11 ? "Windows 10 " : "Windows 11 ") + arch;
            var label = entry.Model.StartsWith(entry.Brand, StringComparison.OrdinalIgnoreCase) || entry.Brand.Length == 0 ? entry.Model : entry.Brand + " " + entry.Model;
            var msg = $"{offers.Count} packages for {label} ({os}), newest of each from {parsed.Components} catalog entries; matched by {how}.";
            if (parsed.UsedWindows10Fallback) msg += " Dell lists no Windows 11 packages for this model, so its Windows 10 packages are shown.";
            if (dropped > 0) msg += $" {dropped} skipped (download host not allowed).";
            if (indexStale) msg += " Dell's index could not be refreshed; using the cached copy.";
            Log.Info("app-drivers", $"Dell: {offers.Count} offers for System ID {entry.SystemId} from {endpoint}");
            return new DriverSourceResult
            {
                SourceKey = Key, SourceName = Name, Ok = true, Message = msg, Offers = offers, Endpoint = endpoint, Duration = DateTime.UtcNow - started
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            Log.Warn("app-drivers", "Dell catalog: " + ex.Message);
            return DriverSourceResult.Failed(this, ex.Message, endpoint);
        }
        catch (Exception ex)
        {
            Log.Warn("app-drivers", "Dell catalog: " + ex.Message, ex);
            return DriverSourceResult.Failed(this, "Could not read Dell's catalog: " + ex.Message, endpoint);
        }
    }

    // ================================================================================================ identification

    /// <summary>
    /// The Dell System ID (4 upper-case hex digits) from SystemSKUNumber: "0CC1", "0cc1 ", "0x0CC1" or the
    /// OEM-string form "1[0CC1]". Anything else (empty, a product name, a 5+ digit number) returns "".
    /// </summary>
    internal static string SystemIdFrom(string? sku)
    {
        var s = (sku ?? "").Trim().ToUpperInvariant();
        if (s.StartsWith("0X", StringComparison.Ordinal)) s = s[2..];
        if (FourHex().IsMatch(s)) return s;
        var m = BracketedId().Match(s);
        return m.Success ? m.Groups[1].Value : "";
    }

    [GeneratedRegex(@"^[0-9A-F]{4}$")]
    private static partial Regex FourHex();

    [GeneratedRegex(@"\[([0-9A-F]{4})\]")]
    private static partial Regex BracketedId();

    // ================================================================================================ parsing

    internal sealed record DellIndexEntry(string SystemId, string Model, string Brand, string BaseLocation, string Path, string Sha256, long Size, string Version);

    internal sealed record DellParseResult(List<DriverOffer> Offers, int Components, bool UsedWindows10Fallback);

    /// <summary>CatalogIndexPC.xml → one entry per (GroupManifest, Model).</summary>
    internal static List<DellIndexEntry> ParseIndex(XDocument doc)
    {
        var list = new List<DellIndexEntry>();
        var root = doc.Root;
        if (root is null) return list;
        var baseLocation = Attr(root, "baseLocation");
        if (baseLocation.Length == 0) baseLocation = "downloads.dell.com";
        foreach (var gm in Kids(root, "GroupManifest"))
        {
            var mi = Kid(gm, "ManifestInformation");
            if (mi is null) continue;
            var path = Attr(mi, "path");
            if (path.Length == 0) continue;
            var sha = Kid(mi, "Cryptography") is { } cr
                ? Kids(cr, "Hash").FirstOrDefault(h => Attr(h, "algorithm").Equals("SHA256", StringComparison.OrdinalIgnoreCase))?.Value.Trim() ?? ""
                : "";
            long.TryParse(Attr(mi, "size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size);
            foreach (var model in gm.Descendants().Where(e => e.Name.LocalName == "Model"))
            {
                var brand = model.Parent is { } b ? DisplayText(b) : "";
                list.Add(new DellIndexEntry(Attr(model, "systemID").ToUpperInvariant(), DisplayText(model), brand, baseLocation, path, sha.ToUpperInvariant(), size, Attr(mi, "version")));
            }
        }
        return list;
    }

    private sealed class Component
    {
        public required XElement El { get; init; }
        public required string Group { get; init; }
        public required string Type { get; init; }
        public required string Version { get; init; }
        public DateTime? Date { get; init; }
        public required List<(string Arch, string Display)> Os { get; init; }
    }

    /// <summary>
    /// A per-model catalog → the newest package of each group that supports this OS. <paramref name="arch"/> is
    /// "x64", "ARM64" or "x86" as Dell writes osArch. BIOS entries carry no OS list and always apply. When a
    /// Windows 11 PC finds no Windows 11 packages besides the BIOS (older models), the Windows 10 list is used.
    /// </summary>
    internal static DellParseResult ParseModelCatalog(XDocument doc, bool windows11, string arch, bool includeOptional = true)
    {
        var root = doc.Root ?? throw new InvalidDataException("The Dell catalog is empty.");
        var baseLocation = Attr(root, "baseLocation");
        if (baseLocation.Length == 0) baseLocation = "downloads.dell.com";

        var all = new List<Component>();
        foreach (var sc in Kids(root, "SoftwareComponent"))
        {
            var type = Kid(sc, "ComponentType") is { } ctEl ? Attr(ctEl, "value").ToUpperInvariant() : "";
            var componentId = sc.Elements().Where(e => e.Name.LocalName is "SupportedDevices" or "SupportedDCHDevices")
                .SelectMany(e => Kids(e, "Device")).Select(d => Attr(d, "componentID")).FirstOrDefault(s => s.Length > 0) ?? "";
            var name = Kid(sc, "Name") is { } n ? DisplayText(n) : "";
            var os = Kid(sc, "SupportedOperatingSystems") is { } so
                ? Kids(so, "OperatingSystem").Select(o => (Attr(o, "osArch"), DisplayText(o))).ToList()
                : new List<(string, string)>();
            all.Add(new Component
            {
                El = sc,
                Type = type,
                Group = type + "|" + (componentId.Length > 0 ? componentId : name.ToUpperInvariant()),
                Version = Attr(sc, "vendorVersion"),
                Date = ParseDate(Attr(sc, "releaseDate")),
                Os = os
            });
        }

        bool Supports(Component c, bool win11) =>
            c.Os.Count == 0 || c.Os.Any(o => o.Arch.Equals(arch, StringComparison.OrdinalIgnoreCase)
                                             && o.Display.Contains(win11 ? "Windows 11" : "Windows 10", StringComparison.OrdinalIgnoreCase));

        var chosen = all.Where(c => Supports(c, windows11)).ToList();
        var fallback = false;
        if (windows11 && chosen.All(c => c.Os.Count == 0))
        {
            var win10 = all.Where(c => Supports(c, false)).ToList();
            if (win10.Any(c => c.Os.Count > 0))
            {
                chosen = win10;
                fallback = true;
            }
        }

        var offers = new List<DriverOffer>();
        foreach (var g in chosen.GroupBy(c => c.Group, StringComparer.OrdinalIgnoreCase))
        {
            var best = g.First();
            foreach (var c in g.Skip(1))
                if (IsNewer(c, best)) best = c;
            var offer = ToOffer(best, baseLocation, fallback ? "Windows 10 " + arch : (windows11 ? "Windows 11 " : "Windows 10 ") + arch);
            if (!includeOptional && (offer.Importance == DriverImportance.Optional || offer.Category == DriverCategory.Application)) continue;
            offers.Add(offer);
        }
        return new DellParseResult(offers, all.Count, fallback);
    }

    private static bool IsNewer(Component a, Component b)
    {
        var c = DriverVersion.Compare(a.Version, b.Version);
        if (c is not null && c != 0) return c > 0;
        if (a.Date is { } da && b.Date is { } db && da != db) return da > db;
        // Same version and date (re-posted package): prefer the later build.
        return string.CompareOrdinal(Attr(a.El, "dateTime"), Attr(b.El, "dateTime")) > 0;
    }

    private static DriverOffer ToOffer(Component c, string baseLocation, string osApplies)
    {
        var sc = c.El;
        var category = c.Type switch
        {
            "BIOS" => DriverCategory.Bios,
            "FRMW" => DriverCategory.Firmware,
            "APAC" => DriverCategory.Application,
            "DRVR" => DriverCategory.Driver,
            _ => DriverCategory.Other
        };
        var criticality = Kid(sc, "Criticality") is { } cr ? Attr(cr, "value") : "1";
        var importance = criticality switch
        {
            "0" => DriverImportance.Optional,
            "2" or "3" => DriverImportance.Urgent,
            _ => DriverImportance.Recommended
        };
        string Hash(string alg) => Kid(sc, "Cryptography") is { } cry
            ? Kids(cry, "Hash").FirstOrDefault(h => Attr(h, "algorithm").Equals(alg, StringComparison.OrdinalIgnoreCase))?.Value.Trim().ToUpperInvariant() ?? ""
            : "";

        // ---- hardware ids (drivers and applications; BIOS/firmware are compared at model level) --------------------
        var ids = new List<string>();
        var deviceVersions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pnpNotes = new List<string>();
        foreach (var dev in sc.Elements().Where(e => e.Name.LocalName is "SupportedDevices" or "SupportedDCHDevices").SelectMany(e => Kids(e, "Device")))
        {
            var v = Attr(dev, "version");
            if (v.Length > 0) deviceVersions.Add(v);
            foreach (var pci in Kids(dev, "PCIInfo"))
            {
                var ven = Attr(pci, "vendorID").ToUpperInvariant();
                var devId = Attr(pci, "deviceID").ToUpperInvariant();
                if (ven.Length == 0 || devId.Length == 0) continue;
                var id = $"PCI\\VEN_{ven}&DEV_{devId}";
                var ssid = Attr(pci, "subDeviceID").ToUpperInvariant();
                var svid = Attr(pci, "subVendorID").ToUpperInvariant();
                if (ssid.Length > 0 && svid.Length > 0) id += $"&SUBSYS_{ssid}{svid}"; // Windows writes SUBSYS as SSID then SVID
                ids.Add(id);
            }
            foreach (var gen in Kids(dev, "Generic"))
            {
                var id = gen.Value.Trim().ToUpperInvariant();
                if (id.Length > 0) ids.Add(id);
            }
            // Touchpad/HID firmware names the device only by ACPI vendor + product number; Windows has no exact id to match.
            if (Kid(dev, "PnPInfo") is { } pnp)
                pnpNotes.Add($"device {Kid(pnp, "ACPIID")?.Value.Trim()}:{Kid(pnp, "PnPProductID")?.Value.Trim()}");
        }
        var useIds = category is DriverCategory.Driver or DriverCategory.Application;

        var version = Attr(sc, "vendorVersion");
        var windowsVersion = deviceVersions.Count == 1 && !string.Equals(deviceVersions.First(), version, StringComparison.OrdinalIgnoreCase)
            ? deviceVersions.First()
            : "";
        var releaseId = Attr(sc, "releaseID");
        var info = Kid(sc, "ImportantInfo") is { } ii ? Attr(ii, "URL") : "";
        if (!info.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            info = info.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "https://" + info[7..]
                : releaseId.Length > 0 ? "https://www.dell.com/support/home/en-us/drivers/driversdetails?driverid=" + Uri.EscapeDataString(releaseId) : "";
        long.TryParse(Attr(sc, "size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size);
        var subCategory = Kid(sc, "Category") is { } catEl ? DisplayText(catEl) : "";
        var notes = new List<string>();
        if (subCategory.Length > 0) notes.Add("Dell category: " + subCategory);
        var dellVersion = Attr(sc, "dellVersion");
        if (dellVersion.Length > 0 && !string.Equals(dellVersion, version, StringComparison.OrdinalIgnoreCase)) notes.Add("Dell revision " + dellVersion);
        if (releaseId.Length > 0) notes.Add("Dell package " + releaseId);
        if (pnpNotes.Count > 0) notes.Add("For " + string.Join(", ", pnpNotes.Distinct()));

        return new DriverOffer
        {
            SourceKey = SourceKeyValue,
            SourceName = SourceNameValue,
            Title = Kid(sc, "Name") is { } nm ? DisplayText(nm) : releaseId,
            Description = Kid(sc, "Description") is { } de ? DisplayText(de) : "",
            Category = category,
            Version = version,
            WindowsDriverVersion = useIds ? windowsVersion : "",
            ReleaseDate = c.Date,
            DownloadUrl = "https://" + baseLocation + "/" + Attr(sc, "path").TrimStart('/'),
            InfoUrl = info,
            SizeBytes = size,
            Sha256 = Hash("SHA256"),
            Sha1 = Hash("SHA1"),
            Md5 = Hash("MD5"),
            InstallKind = DriverInstallKind.Exe,
            SilentArgs = "/s",
            // The catalog has no reboot flag; BIOS and firmware updates always finish on a restart. DUP exit code 2 says so for the rest.
            RebootRequired = category is DriverCategory.Bios or DriverCategory.Firmware,
            Importance = importance,
            HardwareIds = useIds ? ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList() : new List<string>(),
            OsApplies = c.Os.Count == 0 ? "Any Windows (BIOS)" : osApplies,
            Notes = string.Join(" · ", notes)
        };
    }

    private static DateTime? ParseDate(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return null;
        if (DateTime.TryParseExact(s, new[] { "MMMM dd, yyyy", "MMMM d, yyyy", "MMM dd, yyyy", "MMM d, yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d))
            return d;
        return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out d) ? d : null;
    }

    // ================================================================================================ helpers

    private static IEnumerable<XElement> Kids(XElement e, string name) => e.Elements().Where(x => x.Name.LocalName == name);
    private static XElement? Kid(XElement e, string name) => e.Elements().FirstOrDefault(x => x.Name.LocalName == name);
    private static string Attr(XElement e, string name) => e.Attribute(name)?.Value.Trim() ?? "";

    /// <summary>The text of the first Display child (CDATA), preferring lang="en".</summary>
    private static string DisplayText(XElement e)
    {
        var displays = Kids(e, "Display").ToList();
        var d = displays.FirstOrDefault(x => Attr(x, "lang").Equals("en", StringComparison.OrdinalIgnoreCase)) ?? displays.FirstOrDefault();
        return d?.Value.Trim() ?? "";
    }

    /// <summary>
    /// Checks the cab's Authenticode signature (signer must contain <paramref name="signerMustContain"/>), expands
    /// its single file with expand.exe into a scratch folder and loads it. Dell's inner file is UTF-16 with a BOM;
    /// XDocument.Load(stream) detects that. The inner file name is not trusted (Dell names its XML *.cab).
    /// </summary>
    internal static async Task<XDocument> LoadSignedCabXmlAsync(string cabPath, string signerMustContain, CancellationToken ct)
    {
        var (trusted, signer, text) = DriverInstaller.VerifySignature(cabPath);
        if (!trusted || signer.IndexOf(signerMustContain, StringComparison.OrdinalIgnoreCase) < 0)
            throw new InvalidDataException($"The catalog {Path.GetFileName(cabPath)} failed its signature check ({text}).");
        var dir = Path.Combine(DriverHttp.CacheDir, "x-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            await DriverHttp.ExtractCabAsync(cabPath, dir, ct).ConfigureAwait(false);
            var file = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault()
                       ?? throw new InvalidDataException($"{Path.GetFileName(cabPath)} was empty.");
            await using var fs = File.OpenRead(file);
            return XDocument.Load(XmlReader.Create(fs, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }));
        }
        finally
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch
            {
            }
        }
    }

    private static void RemoveOlderModelCabs(string systemId, string keep)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(DriverHttp.CacheDir, $"dell-model-{systemId.ToUpperInvariant()}-*.cab"))
                if (!string.Equals(Path.GetFileName(f), keep, StringComparison.OrdinalIgnoreCase)) TryDelete(f);
        }
        catch
        {
        }
    }

    private static void TryDelete(string f)
    {
        try
        {
            File.Delete(f);
        }
        catch
        {
        }
    }

    // ================================================================================================ self-test

    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck()
    {
        var results = new List<(string, bool, string)>();
        void Add(string check, bool ok, string detail) => results.Add(("Dell: " + check, ok, detail));
        try
        {
            Add("System ID from SKU", SystemIdFrom("0cc1 ") == "0CC1" && SystemIdFrom("1[0CC1]") == "0CC1" && SystemIdFrom("0x0C91") == "0C91" && SystemIdFrom("Latitude 7450") == "" && SystemIdFrom("") == "",
                "\"0cc1 \", \"1[0CC1]\", \"0x0C91\" → 4-hex id; a model name or empty → none");

            var index = ParseIndex(XDocument.Parse(DellFixture.Index));
            var e = index.FirstOrDefault(x => x.SystemId == "0CC1");
            Add("index parse", index.Count == 2 && e is not null && e.Path == "FOLDER15222882M/1/Latitude_0CC1.cab" && e.Model == "Latitude 7450" && e.Brand == "Latitude"
                               && e.Sha256 == "30EA2A3A2F56E373BC82ADF92FEC393187FE838FEB4E89279353E2D817B00A93" && e.Size == 375043,
                $"{index.Count} models; 0CC1 → {e?.Path}");

            var doc = XDocument.Parse(DellFixture.Model);
            var w11 = ParseModelCatalog(doc, true, "x64");
            var bios = w11.Offers.Where(o => o.Category == DriverCategory.Bios).ToList();
            Add("newest BIOS wins", bios.Count == 1 && bios[0].Version == "1.27.1" && bios[0].ReleaseDate == new DateTime(2026, 10, 22) && bios[0].HardwareIds.Count == 0
                                    && bios[0].Importance == DriverImportance.Urgent && bios[0].RebootRequired,
                $"{bios.Count} BIOS offer(s) from 2 catalog versions: {string.Join(", ", bios.Select(b => b.Version + " " + b.ReleaseDate?.ToString("yyyy-MM-dd")))}");
            Add("BIOS URL, size, hash", bios.Count == 1 && bios[0].DownloadUrl == "https://downloads.dell.com/FOLDER14963788M/1/Latitude_7X50_1.27.1.exe"
                                        && bios[0].SizeBytes == 30662856 && bios[0].Sha256 == "ABC263C847A3D45AE04D4AD1F294062FA892F1FD65DF79DE231F3935D0104CF2"
                                        && bios[0].InstallKind == DriverInstallKind.Exe && bios[0].SilentArgs == "/s",
                bios.Count == 1 ? bios[0].DownloadUrl : "no BIOS");
            Add("Windows 11 x64 filter", w11.Offers.Count == 4 && w11.Components == 6 && !w11.UsedWindows10Fallback && w11.Offers.All(o => o.Title != "Intel Serial IO Driver"),
                $"{w11.Offers.Count} offers from {w11.Components} entries (the Windows 10-only Serial IO driver is excluded)");
            var bt = w11.Offers.FirstOrDefault(o => o.Category == DriverCategory.Driver);
            Add("driver hardware ids", bt is not null && bt.Version == "24.70.0.4" && bt.HardwareIds.Contains("USB\\VID_8087&PID_0026&REV_0000")
                                       && bt.HardwareIds.Contains("PCI\\VEN_8086&DEV_E476&SUBSYS_01118086") && bt.HardwareIds.Contains("IBTPDODEVICE\\HCIH4"),
                bt is null ? "no driver" : $"{bt.Title}: {bt.HardwareIds.Count} ids, e.g. {bt.HardwareIds.FirstOrDefault()}");
            Add("category mapping", w11.Offers.Count(o => o.Category == DriverCategory.Firmware) == 1 && w11.Offers.Count(o => o.Category == DriverCategory.Application) == 1
                                    && w11.Offers.Single(o => o.Category == DriverCategory.Firmware).HardwareIds.Count == 0,
                string.Join(", ", w11.Offers.Select(o => o.Category + ":" + o.Version)));
            var w10 = ParseModelCatalog(doc, false, "x64");
            var sio = w10.Offers.FirstOrDefault(o => o.Title == "Intel Serial IO Driver");
            Add("Windows 10 x64 filter", w10.Offers.Count == 4 && sio is not null && sio.HardwareIds.Contains("PCI\\VEN_8086&DEV_7E26") && w10.Offers.All(o => o.Version != "24.70.0.4"),
                $"{w10.Offers.Count} offers; Serial IO ids: {(sio is null ? "-" : string.Join(", ", sio.HardwareIds.Take(3)))}");
            var arm = ParseModelCatalog(doc, true, "ARM64");
            Add("ARM64 filter", arm.Offers.Count == 2 && arm.Offers.Any(o => o.Category == DriverCategory.Firmware), $"{arm.Offers.Count} offers (BIOS + touchpad firmware)");
            var noOpt = ParseModelCatalog(doc, true, "x64", includeOptional: false);
            Add("IncludeOptional off drops utilities", noOpt.Offers.Count == 3 && noOpt.Offers.All(o => o.Category != DriverCategory.Application), $"{noOpt.Offers.Count} offers");
            Add("DUP exit codes", ExitCodeMeaning(0).Ok && !ExitCodeMeaning(0).Reboot && ExitCodeMeaning(2).Reboot && ExitCodeMeaning(3).Ok && !ExitCodeMeaning(1).Ok && ExitCodeMeaning(6).Reboot,
                "0 ok · 2 ok+reboot · 3 already current · 6 rebooting · 1 error");
        }
        catch (Exception ex)
        {
            Add("parser", false, ex.GetType().Name + ": " + ex.Message);
        }
        return results;
    }
}
