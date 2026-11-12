using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers.Sources;

/// <summary>
/// How to install one HP SoftPaq the way HP Image Assistant / HP CMSL do it. Carried in
/// <see cref="DriverOffer.Payload"/> for HP offers that have a silent-install command.
///
/// For a SoftPaq .exe (<see cref="ExtractArgs"/> not empty):
///   1. Run the downloaded spNNNNNN.exe with <see cref="ExtractArgs"/>, after replacing the literal token
///      <c>{dir}</c> with an empty folder path (no trailing backslash). That only extracts, silently.
///   2. Run <see cref="SilentInstallCommand"/> with that folder as the working directory, through
///      <c>cmd.exe /c</c> (it is a command line as HP wrote it: <c>HPUP.exe</c>, <c>"HPUP.exe" silent</c>,
///      <c>"HpFirmwareUpdRec.exe"  -r -b -s</c>, <c>"setup.exe" /v"/qn …"</c>). Authenticode-check the program it
///      starts like any other installer.
/// For a SoftPaq .zip (<see cref="ExtractArgs"/> empty): unzip into the folder, then step 2.
/// Exit codes: see <see cref="HpSource.ExitCodeMeaning"/> (0 ok, 3010/1641 reboot; codes vary per package).
/// </summary>
public sealed record HpSoftPaqInstall(string ExtractArgs, string SilentInstallCommand);

/// <summary>
/// HP business PCs (EliteBook, ProBook, ZBook, Elite/Pro desktops, Z workstations): the HP Image Assistant
/// reference catalog.
///
/// Chain: https://hpia.hpcloud.hp.com/ref/platformList.cab (signed; which platform ids HP covers and the OS releases
/// each has a file for) → https://hpia.hpcloud.hp.com/ref/{id}/{id}_{64|arm64}_{11.0|10.0}.{release}.cab, all
/// lower-case (the path is case-sensitive). The release tried first is the running one, then older Windows 11
/// releases, then Windows 10. The XML's Devices section maps PnP device ids to SoftPaqs (Device/DeviceId →
/// Solutions/UpdateInfo/@IdRef); only the current Solutions are used, not Solutions-Superseded.
///
/// Consumer models (Pavilion, ENVY, OMEN, Victus, Spectre) are not in HP's list: the source then returns an empty,
/// successful result and a link to HP's support site.
/// </summary>
public sealed partial class HpSource : IDriverSource
{
    internal const string SourceKeyValue = "hp";
    internal const string SourceNameValue = "HP";
    internal const string PlatformListUrl = "https://hpia.hpcloud.hp.com/ref/platformList.cab";
    internal const string SupportUrl = "https://support.hp.com/us-en/drivers";

    /// <summary>The extraction switches from HP CMSL (HP.Softpaq.psm1): extract only, into {dir}, silently.</summary>
    internal const string SoftPaqExtractArgs = "-e -f \"{dir}\" -s";

    public string Key => SourceKeyValue;
    public string Name => SourceNameValue;

    public string Description =>
        "HP's Image Assistant catalog for this business model (by platform ID): BIOS, firmware, drivers and HP software as SoftPaqs. Consumer models get a link to HP's support site.";

    public int Priority => 20;

    public IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "ftp.hp.com", "ftp.ext.hp.com", "hpia.hpcloud.hp.com" };

    public string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        if (identity.Vendor != OemVendor.HP) return "Not an HP PC";
        if (PlatformIdFrom(identity.BaseBoardProduct).Length == 0)
            return "This HP PC does not report a 4-digit HP platform ID (Win32_BaseBoard.Product is \"" + identity.BaseBoardProduct.Trim() + "\").";
        return null;
    }

    internal static string PlatformIdFrom(string? baseBoardProduct)
    {
        var s = (baseBoardProduct ?? "").Trim().ToLowerInvariant();
        if (s.StartsWith("0x", StringComparison.Ordinal)) s = s[2..];
        return FourHex().IsMatch(s) ? s : "";
    }

    [GeneratedRegex(@"^[0-9a-f]{4}$")]
    private static partial Regex FourHex();

    /// <summary>
    /// Common SoftPaq exit codes. Ok = not a failure, Reboot = restart needed. Individual SoftPaqs list their own codes
    /// in the CVA [ReturnCode] section; these are the ones HP uses across packages (BIOS codes from sp174120.cva).
    /// </summary>
    public static (bool Ok, bool Reboot, string Text) ExitCodeMeaning(int exitCode) => exitCode switch
    {
        0 => (true, false, "Installed."),
        3010 => (true, true, "Installed; restart the PC to finish (exit code 3010)."),
        1641 => (true, true, "Installed; the installer started a restart (exit code 1641)."),
        282 => (true, false, "Nothing to do: this BIOS version is already installed (exit code 282)."),
        273 => (false, false, "Not applied: the BIOS in this package is older than the installed one (exit code 273)."),
        290 => (false, false, "BitLocker is on and the BIOS update ran silently: suspend BitLocker and try again (exit code 290)."),
        128 => (false, false, "A BIOS setup password is set; the silent BIOS update cannot continue (exit code 128)."),
        1602 => (false, false, "A dependency of this SoftPaq is not met (exit code 1602)."),
        1603 => (false, false, "The installer failed (exit code 1603)."),
        1618 => (false, false, "Another installation is in progress; try again later (exit code 1618)."),
        _ => (false, false, $"The SoftPaq ended with exit code {exitCode}; check the SoftPaq's release notes for its meaning.")
    };

    public async Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var identity = context.Identity;
        var id = PlatformIdFrom(identity.BaseBoardProduct);
        var endpoint = PlatformListUrl;
        try
        {
            // ---- 1. is this platform in HP's list? -----------------------------------------------------------------
            HpPlatform? platform = null;
            var listOk = false;
            try
            {
                context.Progress?.Report("Reading HP's platform list…");
                var (cab, _) = await DriverHttp.GetCachedFileAsync(PlatformListUrl, "hp-platformList.cab", context.CatalogTtl, ct, context.Progress).ConfigureAwait(false);
                var platforms = ParsePlatformList(await DellSource.LoadSignedCabXmlAsync(cab, "HP", ct).ConfigureAwait(false));
                listOk = platforms.Count > 0;
                platform = platforms.FirstOrDefault(p => string.Equals(p.SystemId, id, StringComparison.OrdinalIgnoreCase));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Without the list, probe the usual release names directly.
                Log.Warn("app-drivers", "HP platform list unavailable, probing reference files directly: " + ex.Message);
            }
            if (listOk && platform is null) return ConsumerResult(identity, id, started);

            // ---- 2. the reference file for the closest OS release ----------------------------------------------------
            var files = CandidateRefFiles(id, platform, identity.IsWindows11, identity.OsBuild, identity.OsDisplayVersion, identity.IsArm64);
            string? refCab = null;
            string usedFile = "";
            var errors = new List<string>();
            foreach (var file in files.Take(8))
            {
                endpoint = $"https://hpia.hpcloud.hp.com/ref/{id}/{file}";
                try
                {
                    context.Progress?.Report("Downloading HP's reference catalog " + file + "…");
                    var (path, _) = await DriverHttp.GetCachedFileAsync(endpoint, "hp-ref-" + file, context.CatalogTtl, ct, context.Progress).ConfigureAwait(false);
                    refCab = path;
                    usedFile = file;
                    break;
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                {
                    // Not published for that release (HP's storage answers 404, some edges 403): try the next one.
                }
                catch (HttpRequestException ex)
                {
                    errors.Add(ex.Message);
                }
            }
            if (refCab is null)
            {
                if (errors.Count > 0) return DriverSourceResult.Failed(this, errors[0], endpoint);
                if (!listOk) return ConsumerResult(identity, id, started);
                return new DriverSourceResult
                {
                    SourceKey = Key, SourceName = Name, Ok = true, Endpoint = endpoint, Duration = DateTime.UtcNow - started,
                    Message = $"HP lists platform {id} but publishes no reference catalog for {(identity.IsArm64 ? "ARM64" : "x64")} Windows {(identity.IsWindows11 ? "11" : "10")} that this PC can use."
                };
            }

            var doc = await DellSource.LoadSignedCabXmlAsync(refCab, "HP", ct).ConfigureAwait(false);
            var parsed = ParseReference(doc, context.IncludeOptional);
            var offers = parsed.Where(o => DriverHttp.IsAllowedHost(o.DownloadUrl, AllowedDownloadHosts)).ToList();
            var dropped = parsed.Count - offers.Count;
            var product = platform?.ProductNames.FirstOrDefault(n => string.Equals(n, identity.Model.Trim(), StringComparison.OrdinalIgnoreCase))
                          ?? (identity.Model.Trim().Length > 0 ? identity.Model.Trim() : platform?.ProductNames.FirstOrDefault() ?? "this HP PC");
            var msg = $"{offers.Count} SoftPaqs for {product} (platform {id}, {usedFile.Replace(".cab", "", StringComparison.OrdinalIgnoreCase)}).";
            if (!string.IsNullOrWhiteSpace(identity.OsDisplayVersion) && !usedFile.Contains("." + identity.OsDisplayVersion.ToLowerInvariant() + ".", StringComparison.Ordinal))
                msg += $" HP has no catalog for {identity.OsDisplayVersion} yet; this is the closest release.";
            if (dropped > 0) msg += $" {dropped} skipped (download host not allowed).";
            Log.Info("app-drivers", $"HP: {offers.Count} offers for platform {id} from {endpoint}");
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
            Log.Warn("app-drivers", "HP catalog: " + ex.Message);
            return DriverSourceResult.Failed(this, ex.Message, endpoint);
        }
        catch (Exception ex)
        {
            Log.Warn("app-drivers", "HP catalog: " + ex.Message, ex);
            return DriverSourceResult.Failed(this, "Could not read HP's catalog: " + ex.Message, endpoint);
        }
    }

    private DriverSourceResult ConsumerResult(SystemIdentity identity, string id, DateTime started)
    {
        var model = identity.Model.Trim().Length > 0 ? identity.Model.Trim() : "this HP PC";
        return new DriverSourceResult
        {
            SourceKey = Key,
            SourceName = Name,
            Ok = true,
            Endpoint = PlatformListUrl,
            Duration = DateTime.UtcNow - started,
            Message = $"HP publishes machine-readable driver catalogs for its business models only; platform {id} ({model}) is not among them. " +
                      "Windows Update covers most of its drivers; HP's support site has the rest.",
            Offers =
            {
                new DriverOffer
                {
                    SourceKey = Key,
                    SourceName = Name,
                    Title = "HP drivers and BIOS for " + model,
                    Description = "Enter the product name or serial number on HP's support site to see every driver, BIOS and firmware update HP publishes for this model.",
                    Category = DriverCategory.Other,
                    InstallKind = DriverInstallKind.Manual,
                    InfoUrl = SupportUrl,
                    Importance = DriverImportance.Optional,
                    Notes = $"Platform ID {id} is not in HP's business-PC catalog (platformList.xml)."
                }
            }
        };
    }

    // ================================================================================================ platform list

    internal sealed record HpPlatformOs(string Arch, bool Windows11, string ReleaseFile, int Build);

    internal sealed record HpPlatform(string SystemId, List<string> ProductNames, List<HpPlatformOs> Os);

    internal static List<HpPlatform> ParsePlatformList(XDocument doc)
    {
        var list = new List<HpPlatform>();
        foreach (var p in doc.Root?.Elements("Platform") ?? Enumerable.Empty<XElement>())
        {
            var sid = (p.Element("SystemID")?.Value ?? "").Trim().ToLowerInvariant();
            if (sid.Length == 0) continue;
            var names = p.Elements("ProductName").Select(n => n.Value.Trim()).Where(n => n.Length > 0).ToList();
            var os = p.Elements("OS").Select(o => new HpPlatformOs(
                (o.Element("OSArchitecture")?.Value ?? "").Trim().ToLowerInvariant(),
                string.Equals((o.Element("IsWindows11")?.Value ?? "").Trim(), "true", StringComparison.OrdinalIgnoreCase),
                (o.Element("OSReleaseIdFilename")?.Value ?? "").Trim().ToLowerInvariant(),
                int.TryParse((o.Element("OSBuildId")?.Value ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var b) ? b : 0)).ToList();
            list.Add(new HpPlatform(sid, names, os));
        }
        return list;
    }

    /// <summary>
    /// Reference-file names to try, best first: the running release, older releases of the same Windows (newest
    /// first), newer ones, then — on Windows 11 only — Windows 10 releases. Without a platform entry, the usual
    /// release names are probed. Names are lower-case: the server is case-sensitive.
    /// </summary>
    internal static List<string> CandidateRefFiles(string id, HpPlatform? platform, bool windows11, int build, string displayVersion, bool arm64)
    {
        id = id.ToLowerInvariant();
        var arch = arm64 ? "arm64" : "64";
        var display = (displayVersion ?? "").Trim().ToLowerInvariant();
        string Name(bool w11, string rel) => $"{id}_{arch}_{(w11 ? "11.0" : "10.0")}.{rel}.cab";

        var ordered = new List<string>();
        var os = platform?.Os.Where(o => o.Arch == arch && o.ReleaseFile.Length > 0).ToList() ?? new List<HpPlatformOs>();
        if (os.Count > 0)
        {
            var same = os.Where(o => o.Windows11 == windows11).ToList();
            ordered.AddRange(same.Where(o => (build > 0 && o.Build == build) || o.ReleaseFile == display).Select(o => Name(o.Windows11, o.ReleaseFile)));
            ordered.AddRange(same.Where(o => o.Build <= build).OrderByDescending(o => o.Build).Select(o => Name(o.Windows11, o.ReleaseFile)));
            ordered.AddRange(same.Where(o => o.Build > build).OrderBy(o => o.Build).Select(o => Name(o.Windows11, o.ReleaseFile)));
            if (windows11)
                ordered.AddRange(os.Where(o => !o.Windows11).OrderByDescending(o => o.Build).Select(o => Name(false, o.ReleaseFile)));
        }
        else
        {
            if (windows11)
            {
                if (display.Length > 0) ordered.Add(Name(true, display));
                ordered.AddRange(new[] { "26h2", "25h2", "24h2", "23h2", "22h2", "21h2" }.Select(r => Name(true, r)));
            }
            else if (display.Length > 0) ordered.Add(Name(false, display));
            ordered.AddRange(new[] { "22h2", "21h2" }.Select(r => Name(false, r)));
        }
        return ordered.Distinct(StringComparer.Ordinal).ToList();
    }

    // ================================================================================================ reference file

    /// <summary>
    /// An HPIA reference file (root ImagePal) → one offer per current SoftPaq. Hardware ids come from the Devices
    /// section (Device/DeviceId → Solutions/UpdateInfo/@IdRef) and are attached to driver SoftPaqs only; BIOS,
    /// firmware and software are model-level. The BIOS offer carries the SMBIOS form ("W70 Ver. 01.10.00") as
    /// WindowsDriverVersion so it compares with Win32_BIOS.SMBIOSBIOSVersion.
    /// </summary>
    internal static List<DriverOffer> ParseReference(XDocument doc, bool includeOptional = true)
    {
        var root = doc.Root ?? throw new InvalidDataException("The HP reference file is empty.");

        // IdRef → device ids and the driver versions those SoftPaqs install.
        var idsBySoftpaq = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var versionsBySoftpaq = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var dev in root.Element("Devices")?.Elements("Device") ?? Enumerable.Empty<XElement>())
        {
            var deviceId = (dev.Element("DeviceId")?.Value ?? "").Trim().ToUpperInvariant();
            var hardwareId = (dev.Element("HardwareId")?.Value ?? "").Trim().ToUpperInvariant();
            var driverVersion = (dev.Element("DriverVersion")?.Value ?? "").Trim();
            foreach (var r in dev.Element("Solutions")?.Elements("UpdateInfo") ?? Enumerable.Empty<XElement>())
            {
                var idRef = (r.Attribute("IdRef")?.Value ?? "").Trim();
                if (idRef.Length == 0) continue;
                if (!idsBySoftpaq.TryGetValue(idRef, out var ids)) idsBySoftpaq[idRef] = ids = new List<string>();
                if (deviceId.Length > 0) ids.Add(deviceId);
                if (hardwareId.Length > 0) ids.Add(hardwareId);
                if (driverVersion.Length > 0)
                {
                    if (!versionsBySoftpaq.TryGetValue(idRef, out var vs)) versionsBySoftpaq[idRef] = vs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    vs.Add(driverVersion);
                }
            }
        }

        var offers = new List<DriverOffer>();
        foreach (var u in root.Element("Solutions")?.Elements("UpdateInfo") ?? Enumerable.Empty<XElement>())
        {
            string F(string name) => (u.Element(name)?.Value ?? "").Trim();
            var spId = F("Id");
            var hpCategory = F("Category");
            if (spId.Length == 0) continue;
            // Whole-OS driver packs (1+ GB, for imaging) are not per-device updates.
            if (hpCategory.StartsWith("Manageability - Driver Pack", StringComparison.OrdinalIgnoreCase)) continue;

            var category = hpCategory.StartsWith("BIOS", StringComparison.OrdinalIgnoreCase) ? DriverCategory.Bios
                : hpCategory.Contains("Firmware", StringComparison.OrdinalIgnoreCase) ? DriverCategory.Firmware
                : hpCategory.StartsWith("Driver", StringComparison.OrdinalIgnoreCase) ? DriverCategory.Driver
                : DriverCategory.Application;
            var releaseType = F("ReleaseType");
            var importance = releaseType.Equals("Critical", StringComparison.OrdinalIgnoreCase) ? DriverImportance.Urgent
                : category == DriverCategory.Application ? DriverImportance.Optional
                : DriverImportance.Recommended;
            if (!includeOptional && importance == DriverImportance.Optional) continue;

            var version = F("Version");
            var windowsVersion = "";
            var ids = new List<string>();
            if (category == DriverCategory.Bios)
            {
                var bd = u.Element("DetailFileInformation")?.Element("BiosDetail");
                var family = (bd?.Element("BiosFamily")?.Value ?? "").Trim();
                var biosVersion = (bd?.Element("BiosVersion")?.Value ?? "").Trim();
                if (family.Length > 0) windowsVersion = family + " Ver. " + (biosVersion.Length > 0 ? biosVersion : version);
            }
            else if (category == DriverCategory.Driver)
            {
                if (idsBySoftpaq.TryGetValue(spId, out var list)) ids = list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (versionsBySoftpaq.TryGetValue(spId, out var vs) && vs.Count == 1 && !string.Equals(vs.First(), version, StringComparison.OrdinalIgnoreCase))
                    windowsVersion = vs.First();
            }

            var url = Https(F("Url"));
            var silent = F("SilentInstall");
            var hasSilent = silent.Length > 0 && !silent.Equals("NA", StringComparison.OrdinalIgnoreCase) && !silent.Equals("None", StringComparison.OrdinalIgnoreCase);
            var isZip = url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            long.TryParse(F("Size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size);
            DateTime? date = DateTime.TryParseExact(F("DateReleased"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
            var notes = new List<string> { "HP SoftPaq " + spId };
            if (hpCategory.Length > 0) notes.Add(hpCategory);
            if (releaseType.Length > 0) notes.Add(releaseType);
            if (hasSilent) notes.Add("silent install: " + silent);

            offers.Add(new DriverOffer
            {
                SourceKey = SourceKeyValue,
                SourceName = SourceNameValue,
                Title = F("Name"),
                Description = F("Description"),
                Category = category,
                Version = version,
                WindowsDriverVersion = windowsVersion,
                ReleaseDate = date,
                DownloadUrl = url,
                InfoUrl = Https(F("ReleaseNotesUrl")),
                SizeBytes = size,
                Sha256 = F("SHA256").ToUpperInvariant(),
                Md5 = F("MD5").ToUpperInvariant(),
                InstallKind = isZip ? DriverInstallKind.Zip : DriverInstallKind.Exe,
                // "-s" runs the SoftPaq's own silent mode in one step; the Payload recipe (extract, then the SilentInstall
                // command) is what HP Image Assistant does and is the one to prefer. No silent command: run it interactively.
                SilentArgs = hasSilent && !isZip ? "-s" : "",
                Payload = hasSilent ? new HpSoftPaqInstall(isZip ? "" : SoftPaqExtractArgs, silent) : null,
                RebootRequired = category is DriverCategory.Bios or DriverCategory.Firmware,
                Importance = importance,
                HardwareIds = ids,
                OsApplies = F("SupportedOS"),
                Notes = string.Join(" · ", notes)
            });
        }
        return offers;
    }

    /// <summary>HP writes URLs without a scheme ("ftp.hp.com/pub/…"); "None" means no URL.</summary>
    private static string Https(string s)
    {
        s = s.Trim();
        if (s.Length == 0 || s.Equals("None", StringComparison.OrdinalIgnoreCase)) return "";
        if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return s;
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "https://" + s[7..];
        if (s.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase)) return "https://" + s[6..];
        return "https://" + s.TrimStart('/');
    }

    // ================================================================================================ self-test

    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck()
    {
        var results = new List<(string, bool, string)>();
        void Add(string check, bool ok, string detail) => results.Add(("HP: " + check, ok, detail));
        try
        {
            Add("platform id", PlatformIdFrom(" 8C26 ") == "8c26" && PlatformIdFrom("Pavilion") == "" && PlatformIdFrom("") == "", "\" 8C26 \" → 8c26 (lower-case: the ref path is case-sensitive)");

            var platforms = ParsePlatformList(XDocument.Parse(HpFixture.PlatformList));
            var p = platforms.FirstOrDefault(x => x.SystemId == "8c26");
            Add("platform list", platforms.Count == 2 && p is not null && p.ProductNames.Count == 4 && p.Os.Count == 6 && platforms.Any(x => x.SystemId == "0266"),
                $"{platforms.Count} platforms; 8c26 has {p?.ProductNames.Count} product names and {p?.Os.Count} OS releases");

            var files = CandidateRefFiles("8C26", p, true, 26200, "25H2", false);
            Add("ref file order (Win11 25H2)", files.Count == 6 && files[0] == "8c26_64_11.0.25h2.cab" && files[1] == "8c26_64_11.0.24h2.cab" && files[^1] == "8c26_64_10.0.22h2.cab",
                string.Join(", ", files));
            var files10 = CandidateRefFiles("8c26", p, false, 19045, "22H2", false);
            Add("ref file order (Win10)", files10.Count == 1 && files10[0] == "8c26_64_10.0.22h2.cab", string.Join(", ", files10));

            var offers = ParseReference(XDocument.Parse(HpFixture.Reference));
            var video = offers.FirstOrDefault(o => o.Notes.Contains("sp174837"));
            var bios = offers.FirstOrDefault(o => o.Category == DriverCategory.Bios);
            Add("current solutions only", offers.Count == 2 && offers.All(o => !o.Notes.Contains("sp162943")), $"{offers.Count} offers (superseded sp162943 excluded)");
            Add("IdRef → hardware ids", video is not null && video.Category == DriverCategory.Driver && video.HardwareIds.Count == 3
                                        && video.HardwareIds.Contains("PCI\\VEN_8086&DEV_64A0&SUBSYS_8D84103C") && video.HardwareIds.All(h => h == h.ToUpperInvariant()),
                video is null ? "no video offer" : string.Join(", ", video.HardwareIds));
            Add("driver fields", video is not null && video.Version == "32.0.101.9028" && video.ReleaseDate == new DateTime(2026, 10, 12) && video.SizeBytes == 869469496
                                 && video.Sha256 == "AA7ADD707817E5E34E5474A3FC1A3B5830E059E2A8CCBA5F5C7B52791AD2B3B4"
                                 && video.DownloadUrl == "https://ftp.hp.com/pub/softpaq/sp174501-175000/sp174837.exe"
                                 && video.InfoUrl == "https://ftp.hp.com/pub/softpaq/sp174501-175000/sp174837.html"
                                 && video.Payload is HpSoftPaqInstall { SilentInstallCommand: "HPUP.exe", ExtractArgs: SoftPaqExtractArgs } && video.InstallKind == DriverInstallKind.Exe,
                video is null ? "-" : $"{video.Version} {video.ReleaseDate:yyyy-MM-dd} {video.DownloadUrl}");
            Add("BIOS mapping", bios is not null && bios.Version == "01.10.00" && bios.WindowsDriverVersion == "W70 Ver. 01.10.00" && bios.HardwareIds.Count == 0 && bios.RebootRequired
                                && DriverVersion.Compare(bios.WindowsDriverVersion, "W70 Ver. 01.09.02") > 0
                                && bios.Payload is HpSoftPaqInstall { SilentInstallCommand: "\"HpFirmwareUpdRec.exe\"  -r -b -s" },
                bios is null ? "no BIOS offer" : $"{bios.Title}: {bios.WindowsDriverVersion}, released {bios.ReleaseDate:yyyy-MM-dd}");
            Add("exit codes", ExitCodeMeaning(0).Ok && ExitCodeMeaning(3010).Reboot && !ExitCodeMeaning(290).Ok && ExitCodeMeaning(282).Ok, "0 ok · 3010 reboot · 282 same BIOS · 290 BitLocker");
        }
        catch (Exception ex)
        {
            Add("parser", false, ex.GetType().Name + ": " + ex.Message);
        }
        return results;
    }
}
