using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers.Sources;

/// <summary>
/// How Lenovo System Update installs one package, from the package descriptor. Carried in
/// <see cref="DriverOffer.Payload"/> for every Lenovo offer.
///
/// <c>%PACKAGEPATH%</c> in both commands is the folder that holds the downloaded installer (it is also where the
/// installer extracts to); <c>%WINDOWS%</c> is the Windows folder. <see cref="LenovoSource.SplitCommand"/> expands
/// both and splits a command into program + arguments (a bare program name is resolved inside %PACKAGEPATH%).
///   1. When <see cref="ExtractCommand"/> is not empty, run it with %PACKAGEPATH% as the working directory and wait
///      (e.g. <c>n3yuj24w.exe /VERYSILENT /DIR=%PACKAGEPATH% /EXTRACT="YES"</c>).
///   2. Run <see cref="Command"/> (e.g. <c>%PACKAGEPATH%\winuptp.exe -s -f</c> for a ThinkPad BIOS, or
///      <c>%PACKAGEPATH%\nzbwl13w.exe /verysilent /DIR=%PACKAGEPATH%\TMP</c>), working directory %PACKAGEPATH%.
///      It succeeded when its exit code is in <see cref="SuccessCodes"/> (from the descriptor's Install/@rc, e.g.
///      0,259,3010 or 0,1 or 0,1073807364); 3010 and 1641 also mean "restart needed". Authenticode-check the program
///      the command starts (it may be a file the extraction produced) like any other installer.
/// </summary>
public sealed record LenovoInstall(string Command, int[] SuccessCodes, string ExtractCommand);

/// <summary>
/// Lenovo (ThinkPad, ThinkCentre, ThinkStation, ThinkBook, IdeaPad, Legion, Yoga): the catalogs Lenovo System Update
/// and Lenovo Vantage read.
///
/// Chain: https://download.lenovo.com/catalog/{MT}_Win11.xml (falls back to _Win10.xml; MT = the 4-character machine
/// type) lists the current package descriptors with their SHA-256 → each descriptor XML (fetched 6 at a time, cached,
/// SHA-256 checked against the catalog, at most 250) gives the title, version, release date, PnP ids, installer
/// file + SHA-256 (the &lt;CRC&gt; field), and the install command with its success codes.
/// </summary>
public sealed partial class LenovoSource : IDriverSource
{
    internal const string SourceKeyValue = "lenovo";
    internal const string SourceNameValue = "Lenovo";
    private const int MaxDescriptors = 250;
    private const int Concurrency = 6;

    public string Key => SourceKeyValue;
    public string Name => SourceNameValue;

    public string Description =>
        "Lenovo's update catalog for this machine type (the one Lenovo System Update and Vantage use): BIOS, firmware, drivers and Lenovo utilities.";

    public int Priority => 20;

    public IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "download.lenovo.com" };

    public string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        if (identity.Vendor != OemVendor.Lenovo) return "Not a Lenovo PC";
        if (MachineTypeFrom(identity).Length == 0)
            return "This Lenovo PC does not report a 4-character machine type (Model is \"" + identity.Model.Trim() + "\").";
        return null;
    }

    /// <summary>The machine type: SystemIdentity.LenovoMachineType, else LENOVO_MT_xxxx in SystemSKUNumber.</summary>
    internal static string MachineTypeFrom(SystemIdentity identity)
    {
        var mt = identity.LenovoMachineType.Trim().ToUpperInvariant();
        if (MachineType().IsMatch(mt)) return mt;
        var m = SkuMachineType().Match(identity.SystemSku ?? "");
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : "";
    }

    [GeneratedRegex(@"^[0-9A-Z]{4}$")]
    private static partial Regex MachineType();

    [GeneratedRegex(@"LENOVO_MT_([0-9A-Za-z]{4})")]
    private static partial Regex SkuMachineType();

    public async Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var identity = context.Identity;
        var mt = MachineTypeFrom(identity);
        var endpoint = "";
        try
        {
            // ---- 1. the per-machine-type catalog ---------------------------------------------------------------------
            var names = identity.IsWindows11 ? new[] { "Win11", "Win10" } : new[] { "Win10" };
            string? catalogXml = null;
            var catalogOs = "";
            foreach (var os in names)
            {
                endpoint = $"https://download.lenovo.com/catalog/{mt}_{os}.xml";
                try
                {
                    context.Progress?.Report($"Reading Lenovo's catalog for machine type {mt} ({os})…");
                    catalogXml = await DriverHttp.GetCachedStringAsync(endpoint, $"lenovo-{mt}_{os}.xml", context.CatalogTtl, ct).ConfigureAwait(false);
                    catalogOs = os;
                    break;
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                {
                }
            }
            if (catalogXml is null)
                return new DriverSourceResult
                {
                    SourceKey = Key, SourceName = Name, Ok = true, Endpoint = endpoint, Duration = DateTime.UtcNow - started,
                    Message = $"Lenovo publishes no update catalog for machine type {mt} ({string.Join(" or ", names.Select(n => n.Replace("Win", "Windows ")))})."
                };

            var entries = ParseCatalog(catalogXml);
            var total = entries.Count;
            if (entries.Count > MaxDescriptors) entries = entries.Take(MaxDescriptors).ToList();

            // ---- 2. the package descriptors, 6 at a time -------------------------------------------------------------
            var osText = (catalogOs == "Win11" ? "Windows 11" : "Windows 10") + (identity.IsArm64 ? " ARM64" : " x64");
            var parsed = new LenovoParsed?[entries.Count];
            var failures = 0;
            var hashMismatch = 0;
            var done = 0;
            using (var gate = new SemaphoreSlim(Concurrency))
            {
                var tasks = entries.Select(async (entry, i) =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var bytes = await GetDescriptorAsync(entry, context.CatalogTtl, ct).ConfigureAwait(false);
                        if (bytes is null)
                        {
                            Interlocked.Increment(ref hashMismatch);
                            return;
                        }
                        parsed[i] = ParseDescriptor(LoadXml(bytes), entry.Location, entry.Category, osText);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failures);
                        Log.Warn("app-drivers", $"Lenovo descriptor {Path.GetFileName(entry.Location)}: {ex.Message}");
                    }
                    finally
                    {
                        gate.Release();
                        var n = Interlocked.Increment(ref done);
                        if (n % 10 == 0 || n == entries.Count) context.Progress?.Report($"Reading Lenovo package details: {n} of {entries.Count}…");
                    }
                }).ToList();
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }

            // ---- 3. keep what can apply here -------------------------------------------------------------------------
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in context.Devices.Where(d => d.IsPresent))
            {
                foreach (var h in d.HardwareIds) present.Add(h);
                foreach (var h in d.CompatibleIds) present.Add(h);
            }
            var offers = new List<DriverOffer>();
            var notPresent = 0;
            var notAllowed = 0;
            foreach (var p in parsed)
            {
                if (p is null) continue;
                var o = p.Offer;
                if (!context.IncludeOptional && (o.Importance == DriverImportance.Optional || o.Category == DriverCategory.Application)) continue;
                // Firmware and utilities that name their hardware (SSD firmware, fingerprint reader firmware …) only
                // apply when that hardware is here; drivers are paired with devices by the matcher instead.
                if (o.HardwareIds.Count == 0 && p.DependencyPnpIds.Count > 0 && !p.DependencyPnpIds.Any(id => AnyPresent(id, present)))
                {
                    notPresent++;
                    continue;
                }
                if (!DriverHttp.IsAllowedHost(o.DownloadUrl, AllowedDownloadHosts))
                {
                    notAllowed++;
                    continue;
                }
                offers.Add(o);
            }

            var model = identity.ProductVersion.Trim().Length > 0 ? identity.ProductVersion.Trim() + " (" + mt + ")" : "machine type " + mt;
            var msg = $"{offers.Count} packages for {model} from Lenovo's {catalogOs.Replace("Win", "Windows ")} catalog ({total} listed).";
            if (catalogOs == "Win10" && identity.IsWindows11) msg += " Lenovo has no Windows 11 catalog for this machine type; its Windows 10 packages are shown.";
            if (total > MaxDescriptors) msg += $" Only the first {MaxDescriptors} were read.";
            if (notPresent > 0) msg += $" {notPresent} skipped for hardware this PC does not have.";
            if (failures > 0) msg += $" {failures} package descriptions could not be read.";
            if (hashMismatch > 0) msg += $" {hashMismatch} skipped because they did not match the catalog's SHA-256.";
            if (notAllowed > 0) msg += $" {notAllowed} skipped (download host not allowed).";
            Log.Info("app-drivers", $"Lenovo: {offers.Count} offers for MT {mt} from {endpoint}");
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
            Log.Warn("app-drivers", "Lenovo catalog: " + ex.Message);
            return DriverSourceResult.Failed(this, ex.Message, endpoint);
        }
        catch (Exception ex)
        {
            Log.Warn("app-drivers", "Lenovo catalog: " + ex.Message, ex);
            return DriverSourceResult.Failed(this, "Could not read Lenovo's catalog: " + ex.Message, endpoint);
        }
    }

    private static bool AnyPresent(string id, HashSet<string> present)
    {
        if (present.Contains(id)) return true;
        // Lenovo ids are sometimes less specific than Windows' most specific id (no REV/SUBSYS); compare as a prefix.
        foreach (var p in present)
            if (p.StartsWith(id, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>The descriptor bytes, cached by URL and checked against the catalog's SHA-256 (null on a mismatch).</summary>
    private static async Task<byte[]?> GetDescriptorAsync(LenovoCatalogEntry entry, TimeSpan ttl, CancellationToken ct)
    {
        var cacheName = "lenovo-pkg-" + DriverHttp.SafeName(Path.GetFileName(new Uri(entry.Location).AbsolutePath));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (path, _) = await DriverHttp.GetCachedFileAsync(entry.Location, cacheName, attempt == 0 ? ttl : TimeSpan.Zero, ct).ConfigureAwait(false);
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (entry.Sha256.Length == 0 || string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), entry.Sha256, StringComparison.OrdinalIgnoreCase))
                return bytes;
            // A cached copy older than the catalog: drop it and fetch once more.
            try
            {
                File.Delete(path);
            }
            catch
            {
            }
        }
        Log.Warn("app-drivers", $"Lenovo descriptor {entry.Location} does not match the catalog's SHA-256; skipped.");
        return null;
    }

    private static XDocument LoadXml(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var reader = XmlReader.Create(ms, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader);
    }

    // ================================================================================================ parsing

    internal sealed record LenovoCatalogEntry(string Location, string Category, string Sha256);

    /// <summary>One parsed descriptor: the offer, the PnP ids its dependencies name, and whether only a Lenovo tool can tell if it applies.</summary>
    internal sealed record LenovoParsed(DriverOffer Offer, List<string> DependencyPnpIds, bool NeedsVendorCheck);

    /// <summary>{MT}_Win11.xml → descriptor locations (HTTPS only), categories and descriptor SHA-256s.</summary>
    internal static List<LenovoCatalogEntry> ParseCatalog(string xml)
    {
        var doc = XDocument.Parse(xml.TrimStart('\uFEFF'));
        var list = new List<LenovoCatalogEntry>();
        foreach (var p in doc.Root?.Elements("package") ?? Enumerable.Empty<XElement>())
        {
            var loc = (p.Element("location")?.Value ?? "").Trim();
            if (loc.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) loc = "https://" + loc[7..];
            if (!loc.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
            var sum = p.Element("checksum");
            var sha = sum is not null && string.Equals((string?)sum.Attribute("type"), "sha256", StringComparison.OrdinalIgnoreCase) ? sum.Value.Trim().ToUpperInvariant() : "";
            list.Add(new LenovoCatalogEntry(loc, (p.Element("category")?.Value ?? "").Trim(), sha));
        }
        return list;
    }

    internal static LenovoParsed? ParseDescriptor(string xml, string location, string catalogCategory, string osApplies = "") =>
        ParseDescriptor(XDocument.Parse(xml.TrimStart('\uFEFF')), location, catalogCategory, osApplies);

    /// <summary>
    /// A package descriptor (root Package) → an offer. Version rules: drivers keep Package/@version and set
    /// WindowsDriverVersion from DetectInstall/_Driver/Version when that differs; BIOS keeps the friendly version
    /// ("1.51") and puts the SMBIOS form ("N3YET86W", from DetectInstall/_Bios/Level) in WindowsDriverVersion so it
    /// compares with Win32_BIOS.SMBIOSBIOSVersion ("N3YET86W (1.51 )"). Consumer BIOS versions are already in that
    /// form ("HHCN37WW").
    /// </summary>
    internal static LenovoParsed? ParseDescriptor(XDocument doc, string location, string catalogCategory, string osApplies = "")
    {
        var pkg = doc.Root;
        if (pkg is null || pkg.Name.LocalName != "Package") return null;
        string Attr(XElement? e, string n) => e?.Attribute(n)?.Value.Trim() ?? "";
        XElement? El(XElement? e, string n) => e?.Elements().FirstOrDefault(x => x.Name.LocalName == n);

        var id = Attr(pkg, "id");
        var version = Attr(pkg, "version");
        var title = (El(pkg, "Title")?.Elements().Where(x => x.Name.LocalName == "Desc")
            .OrderBy(x => string.Equals(Attr(x, "id"), "EN", StringComparison.OrdinalIgnoreCase) ? 0 : 1).FirstOrDefault()?.Value ?? id).Trim();

        var packageType = Attr(El(pkg, "PackageType"), "type");
        var category = packageType switch
        {
            "1" => DriverCategory.Application,
            "2" => DriverCategory.Driver,
            "3" => DriverCategory.Bios,
            "4" => DriverCategory.Firmware,
            _ => catalogCategory.StartsWith("BIOS", StringComparison.OrdinalIgnoreCase) ? DriverCategory.Bios
                : catalogCategory.Contains("Firmware", StringComparison.OrdinalIgnoreCase) ? DriverCategory.Firmware
                : catalogCategory.StartsWith("Software", StringComparison.OrdinalIgnoreCase) ? DriverCategory.Application
                : DriverCategory.Driver
        };
        var importance = Attr(El(pkg, "Severity"), "type") switch
        {
            "1" => DriverImportance.Urgent,
            "3" => DriverImportance.Optional,
            _ => DriverImportance.Recommended
        };
        var reboot = Attr(El(pkg, "Reboot"), "type") is "1" or "3" or "4" or "5";
        DateTime? date = DateTime.TryParseExact((El(pkg, "ReleaseDate")?.Value ?? "").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

        // ---- PnP ids (outside <Not> blocks) -------------------------------------------------------------------------
        static bool UnderNot(XElement e) => e.Ancestors().Any(a => a.Name.LocalName == "Not");
        static string CleanId(string s)
        {
            var id = s.Trim().TrimEnd('*').TrimEnd('&').ToUpperInvariant();
            // Some consumer descriptors drop the bus prefix ("VEN_10EC&DEV_8168&SUBSYS_390017AA"); Windows ids carry it.
            return id.StartsWith("VEN_", StringComparison.Ordinal) ? "PCI\\" + id : id;
        }
        var detectIds = new List<string>();
        foreach (var section in new[] { El(pkg, "DetectVersion"), El(pkg, "DetectInstall") })
            if (section is not null)
                detectIds.AddRange(section.Descendants().Where(e => e.Name.LocalName is "_PnPID" or "HardwareID" && !UnderNot(e)).Select(e => CleanId(e.Value)));
        var dependencies = El(pkg, "Dependencies");
        var depIds = dependencies?.Descendants().Where(e => e.Name.LocalName is "_PnPID" or "HardwareID" && !UnderNot(e)).Select(e => CleanId(e.Value)).ToList() ?? new List<string>();
        var allIds = detectIds.Concat(depIds).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var needsVendorCheck = pkg.Descendants().Any(e => e.Name.LocalName == "_ExternalDetection");

        // ---- versions -----------------------------------------------------------------------------------------------
        var windowsVersion = "";
        if (category == DriverCategory.Driver)
        {
            var dv = El(pkg, "DetectInstall")?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Version" && e.Parent?.Name.LocalName == "_Driver")?.Value.Trim() ?? "";
            dv = dv.Trim('^');
            if (dv.Length > 0 && !dv.Contains('-') && !dv.Contains('^') && !string.Equals(dv, version, StringComparison.OrdinalIgnoreCase)) windowsVersion = dv;
        }
        else if (category == DriverCategory.Bios && !SmbiosLike().IsMatch(version))
        {
            var level = El(pkg, "DetectInstall")?.Descendants().Where(e => e.Name.LocalName == "Level").Select(e => e.Value.Trim()).FirstOrDefault(l => l.Length > 1 && l != "*") ?? "";
            level = level.TrimEnd('*');
            // ThinkPad SMBIOS versions are the build id plus "W": level N3YET86* ↔ N3YET86W.
            if (level.Length >= 5) windowsVersion = char.IsDigit(level[^1]) ? level + "W" : level;
        }

        // ---- files and install --------------------------------------------------------------------------------------
        var installer = El(El(El(pkg, "Files"), "Installer"), "File");
        var fileName = (El(installer, "Name")?.Value ?? "").Trim();
        var folder = location[..(location.LastIndexOf('/') + 1)];
        var crc = (El(installer, "CRC")?.Value ?? "").Trim().ToUpperInvariant();
        long.TryParse((El(installer, "Size")?.Value ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var size);
        var readme = El(El(El(pkg, "Files"), "Readme"), "File");
        var readmeName = (El(readme, "Name")?.Value ?? "").Trim();

        var install = El(pkg, "Install");
        var command = (install?.Elements().Where(x => x.Name.LocalName == "Cmdline")
            .OrderBy(x => string.Equals(Attr(x, "id"), "EN", StringComparison.OrdinalIgnoreCase) ? 0 : 1).FirstOrDefault()?.Value ?? "").Trim();
        var successCodes = Attr(install, "rc").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? (int?)n : null)
            .Where(n => n is not null).Select(n => n!.Value).ToArray();
        if (successCodes.Length == 0) successCodes = new[] { 0 };
        var extract = (El(pkg, "ExtractCommand")?.Value ?? "").Trim();

        // SilentArgs only when the install command runs the downloaded file itself (otherwise it runs a program the
        // extraction produces, which needs the Payload recipe). It can contain %PACKAGEPATH%: see LenovoInstall.
        var silentArgs = "";
        if (fileName.Length > 0 && command.Length > 0)
        {
            var (program, args) = SplitCommand(command, "%PACKAGEPATH%");
            if (string.Equals(Path.GetFileName(program), fileName, StringComparison.OrdinalIgnoreCase)) silentArgs = args;
        }

        var notes = new List<string> { "Lenovo package " + id };
        if (catalogCategory.Length > 0) notes.Add(catalogCategory);
        if (needsVendorCheck) notes.Add("May apply: only a Lenovo detection tool can tell, and Driver Finder does not run it");
        if (category == DriverCategory.Bios && windowsVersion.Length > 0) notes.Add("BIOS build " + windowsVersion);
        if (category is DriverCategory.Firmware or DriverCategory.Application && depIds.Count > 0) notes.Add("For " + string.Join(", ", depIds.Distinct().Take(4)));

        var offer = new DriverOffer
        {
            SourceKey = SourceKeyValue,
            SourceName = SourceNameValue,
            Title = title,
            Description = catalogCategory,
            Category = category,
            Version = version,
            WindowsDriverVersion = windowsVersion,
            ReleaseDate = date,
            DownloadUrl = fileName.Length > 0 ? folder + fileName : "",
            InfoUrl = readmeName.Length > 0 ? folder + readmeName : "",
            SizeBytes = size,
            Sha256 = crc.Length == 64 ? crc : "",
            InstallKind = fileName.Length > 0 ? DriverInstallKind.Exe : DriverInstallKind.Manual,
            SilentArgs = silentArgs,
            RebootRequired = reboot,
            Importance = importance,
            HardwareIds = category == DriverCategory.Driver ? allIds : new List<string>(),
            OsApplies = osApplies,
            Payload = new LenovoInstall(command, successCodes, extract),
            Notes = string.Join(" · ", notes)
        };
        return new LenovoParsed(offer, category == DriverCategory.Driver ? new List<string>() : allIds, needsVendorCheck);
    }

    [GeneratedRegex(@"^[0-9A-Z]{4,6}\d{2}W{1,2}$")]
    private static partial Regex SmbiosLike();

    /// <summary>
    /// Expands %PACKAGEPATH% (and %WINDOWS%) in a descriptor command and splits it into program and arguments.
    /// A program without a folder ("n3yuj24w.exe …", as ExtractCommand writes it) is taken from the package folder.
    /// </summary>
    public static (string Program, string Arguments) SplitCommand(string command, string packagePath)
    {
        var s = (command ?? "").Trim();
        s = s.Replace("%PACKAGEPATH%", packagePath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
             .Replace("%WINDOWS%", Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase);
        string program, args;
        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            program = end > 0 ? s[1..end] : s.Trim('"');
            args = end > 0 ? s[(end + 1)..].Trim() : "";
        }
        else
        {
            var exe = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            var cut = exe > 0 ? exe + 4 : s.IndexOf(' ');
            if (cut <= 0 || cut > s.Length) cut = s.Length;
            program = s[..cut].Trim();
            args = s[cut..].Trim();
        }
        if (!program.Contains('\\') && !program.Contains('/')) program = Path.Combine(packagePath.TrimEnd('\\'), program);
        return (program, args);
    }

    // ================================================================================================ self-test

    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck()
    {
        var results = new List<(string, bool, string)>();
        void Add(string check, bool ok, string detail) => results.Add(("Lenovo: " + check, ok, detail));
        try
        {
            Add("machine type", MachineTypeFrom(new SystemIdentity { LenovoMachineType = "21kc" }) == "21KC"
                                && MachineTypeFrom(new SystemIdentity { SystemSku = "LENOVO_MT_21KC_BU_Think_FM_ThinkPad X1 Carbon Gen 12" }) == "21KC"
                                && MachineTypeFrom(new SystemIdentity { LenovoMachineType = "Th" }) == "",
                "LenovoMachineType, else LENOVO_MT_xxxx from the SKU");

            var catalog = ParseCatalog(LenovoFixture.Catalog);
            Add("catalog", catalog.Count == 3 && catalog[0].Location == "https://download.lenovo.com/pccbbs/mobiles/n3yuj24w_2_.xml" && catalog[0].Category == "BIOS UEFI"
                           && catalog[0].Sha256 == "218B5A05C479D6344B63A6F9DC05334DC208C34F51255230FAE20DB68AEF9679",
                $"{catalog.Count} packages; first {catalog.FirstOrDefault()?.Location}");

            var wlan = ParseDescriptor(LenovoFixture.WlanDriver, "https://download.lenovo.com/pccbbs/mobiles/nzbwl13w_2_.xml", "Networking Wireless LAN", "Windows 11 x64")?.Offer;
            Add("driver descriptor", wlan is not null && wlan.Category == DriverCategory.Driver && wlan.Version == "24.70.0.3" && wlan.ReleaseDate == new DateTime(2026, 10, 12)
                                     && wlan.HardwareIds.Count == 2 && wlan.HardwareIds.Contains("PCI\\VEN_8086&DEV_7E40&SUBSYS_00908086")
                                     && wlan.DownloadUrl == "https://download.lenovo.com/pccbbs/mobiles/nzbwl13w.exe" && wlan.SizeBytes == 16970384
                                     && wlan.Sha256 == "84B9108447EA2EDDEE802F9BC933558CA78D5DF6C5AB88CE1B1D27112EAC25AE"
                                     && wlan.InfoUrl == "https://download.lenovo.com/pccbbs/mobiles/nzbwl13w.html" && !wlan.RebootRequired && wlan.Importance == DriverImportance.Urgent,
                wlan is null ? "not parsed" : $"{wlan.Title} {wlan.Version}, {wlan.HardwareIds.Count} ids, {wlan.DownloadUrl}");
            Add("driver install recipe", wlan?.Payload is LenovoInstall { Command: @"%PACKAGEPATH%\nzbwl13w.exe /verysilent /DIR=%PACKAGEPATH%\TMP" } li
                                         && li.SuccessCodes.SequenceEqual(new[] { 0, 259, 3010 }) && li.ExtractCommand.StartsWith("nzbwl13w.exe /VERYSILENT", StringComparison.Ordinal)
                                         && wlan.SilentArgs == @"/verysilent /DIR=%PACKAGEPATH%\TMP",
                wlan is null ? "-" : "SilentArgs: " + wlan.SilentArgs);

            var bios = ParseDescriptor(LenovoFixture.ThinkPadBios, "https://download.lenovo.com/pccbbs/mobiles/n3yuj24w_2_.xml", "BIOS UEFI")?.Offer;
            Add("ThinkPad BIOS descriptor", bios is not null && bios.Category == DriverCategory.Bios && bios.Version == "1.51" && bios.WindowsDriverVersion == "N3YET86W"
                                            && bios.HardwareIds.Count == 0 && bios.RebootRequired && bios.SilentArgs == ""
                                            && DriverVersion.Compare(bios.WindowsDriverVersion, "N3YET86W (1.51 )") == 0 && DriverVersion.Compare(bios.WindowsDriverVersion, "N3YET80W (1.45 )") > 0
                                            && bios.Payload is LenovoInstall { Command: @"%PACKAGEPATH%\winuptp.exe -s -f" } bi && bi.SuccessCodes.SequenceEqual(new[] { 0, 1 }),
                bios is null ? "not parsed" : $"{bios.Version} / SMBIOS {bios.WindowsDriverVersion}, {bios.ReleaseDate:yyyy-MM-dd}");

            var consumer = ParseDescriptor(LenovoFixture.ConsumerBios, "https://download.lenovo.com/consumer/mobiles/hhcn37ww_2_.xml", "BIOS UEFI")?.Offer;
            Add("consumer BIOS descriptor", consumer is not null && consumer.Version == "HHCN37WW" && consumer.WindowsDriverVersion == ""
                                            && consumer.DownloadUrl == "https://download.lenovo.com/consumer/mobiles/hhcn37ww.exe"
                                            && consumer.SilentArgs == "/verysilent /PARAM=\"-s\"" && consumer.Payload is LenovoInstall { ExtractCommand: "" } ci
                                            && ci.SuccessCodes.SequenceEqual(new[] { 0, 1073807364 }),
                consumer is null ? "not parsed" : $"{consumer.Version}, args {consumer.SilentArgs}");

            var (prog, args) = SplitCommand("n3yuj24w.exe /VERYSILENT /DIR=%PACKAGEPATH% /EXTRACT=\"YES\"", @"C:\pkg\n3yuj24w");
            Add("command expansion", prog == @"C:\pkg\n3yuj24w\n3yuj24w.exe" && args == "/VERYSILENT /DIR=C:\\pkg\\n3yuj24w /EXTRACT=\"YES\"", prog + " " + args);
        }
        catch (Exception ex)
        {
            Add("parser", false, ex.GetType().Name + ": " + ex.Message);
        }
        return results;
    }
}
