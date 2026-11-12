using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers.Sources;

/// <summary>
/// NVIDIA GeForce / RTX / Quadro: the AjaxDriverService behind nvidia.com/drivers, asked by PCI device id
/// (verified 2026-11-11, no key, no cookie):
///   GET https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php
///       ?func=DriverManualLookup&amp;deviceID=2C05&amp;osID=135&amp;languageCode=1033&amp;beta=0&amp;isWHQL=1&amp;dltype=-1&amp;dch=1&amp;upCRD=0&amp;qnf=0&amp;sort1=0&amp;numberOfResults=1
/// osID 135 = Windows 11, 57 = Windows 10 64-bit (both return the same package); upCRD=0 = Game Ready, 1 = Studio.
/// NVIDIA picks the desktop or notebook package from the device id. String fields are URL-encoded; there is no hash
/// (the installer checks the Authenticode signature instead).
///
/// Versions: NVIDIA writes 621.14; Device Manager shows 32.0.16.2114. The offer carries both; the Windows form is
/// built from the marketing number (third part = 10 + first digit, fourth = the remaining four digits) with the first
/// two parts taken from the installed NVIDIA driver, because those only mark the WDDM generation.
/// </summary>
public sealed partial class NvidiaSource : IDriverSource
{
    internal const string LookupBase = "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php";

    public string Key => "nvidia";
    public string Name => "NVIDIA";

    public string Description =>
        "NVIDIA's driver lookup by GPU device id (the service behind nvidia.com/drivers): the newest WHQL Game Ready driver for each NVIDIA graphics card, desktop or notebook package chosen by NVIDIA.";

    public int Priority => 15;

    // DownloadURL is us.download.nvidia.com today; international.download.nvidia.com serves the same files.
    public IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "us.download.nvidia.com", "international.download.nvidia.com", ".download.nvidia.com" };

    public string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        if (!Gpus(devices).Any()) return "No NVIDIA graphics card in this PC";
        if (identity.IsArm64 || !identity.Is64Bit) return "NVIDIA publishes its standalone drivers for 64-bit x64 Windows only";
        return null;
    }

    internal static IEnumerable<DeviceRecord> Gpus(IReadOnlyList<DeviceRecord> devices) =>
        devices.Where(d => d.IsPresent && string.Equals(d.VendorId, "10DE", StringComparison.OrdinalIgnoreCase) && d.ProductId.Length == 4 &&
                           (string.Equals(d.Class, "Display", StringComparison.OrdinalIgnoreCase) || d.CompatibleIds.Any(c => c.StartsWith(@"PCI\CC_03", StringComparison.OrdinalIgnoreCase))));

    internal static string LookupUrl(string deviceId, bool windows11, bool studio) =>
        $"{LookupBase}?func=DriverManualLookup&deviceID={deviceId.ToUpperInvariant()}&osID={(windows11 ? 135 : 57)}&languageCode=1033&beta=0&isWHQL=1&dltype=-1&dch=1&upCRD={(studio ? 1 : 0)}&qnf=0&sort1=0&numberOfResults=1";

    public async Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct)
    {
        var identity = context.Identity;
        var offers = new List<DriverOffer>();
        var notes = new List<string>();
        var failures = new List<string>();
        var groups = Gpus(context.Devices).GroupBy(d => d.ProductId.ToUpperInvariant()).ToList();
        var endpoint = groups.Count > 0 ? LookupUrl(groups[0].Key, identity.IsWindows11, false) : LookupBase;

        foreach (var g in groups)
        {
            ct.ThrowIfCancellationRequested();
            var dev = g.Key;
            var gpuName = g.First().Name;
            var url = LookupUrl(dev, identity.IsWindows11, false);
            var cacheName = $"nvidia-lookup-{dev}-{(identity.IsWindows11 ? 135 : 57)}-grd.json";
            context.Progress?.Report($"Looking up the newest driver for {gpuName} (DEV_{dev})…");
            NvidiaDriver? driver;
            string message;
            try
            {
                var json = await DriverHttp.GetCachedStringAsync(url, cacheName, context.CatalogTtl, ct).ConfigureAwait(false);
                (driver, message) = ParseLookup(json);
                if (driver is null && message.StartsWith("unexpected", StringComparison.Ordinal)) SourceKit.Invalidate(cacheName);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (SourceKit.IsOrdinary(ex))
            {
                SourceKit.Invalidate(cacheName);
                failures.Add($"DEV_{dev}: {ex.Message}");
                Log.Warn("app-drivers", $"NVIDIA lookup for DEV_{dev} failed: {ex.Message}");
                continue;
            }
            if (driver is null)
            {
                notes.Add($"{gpuName}: {message}");
                continue;
            }
            offers.Add(BuildOffer(driver, g.ToList(), AllowedDownloadHosts));
        }

        if (offers.Count == 0 && failures.Count > 0)
            return DriverSourceResult.Failed(this, "NVIDIA's driver lookup did not answer: " + string.Join("; ", failures), endpoint);
        var text = offers.Count == 0
            ? (notes.Count > 0 ? string.Join("; ", notes) : "No NVIDIA graphics card to look up")
            : string.Join("; ", offers.Select(o => $"{o.Title} {o.Version} for {string.Join(", ", context.Devices.Where(x => o.ForInstanceIds.Contains(x.InstanceId)).Select(x => x.Name).Distinct())}")) +
              (notes.Count + failures.Count > 0 ? "; " + string.Join("; ", notes.Concat(failures)) : "");
        Log.Info("app-drivers", "NVIDIA: " + text);
        return SourceKit.Ok(this, text, offers, endpoint);
    }

    internal sealed record NvidiaDriver(string Id, string Name, string Version, DateTime? ReleaseDate, string DetailsUrl, string DownloadUrl,
        string SizeText, bool IsWhql, bool IsBeta, bool IsStudio, string Release);

    /// <summary>Parses a DriverManualLookup answer. Returns the driver, or null plus a reason ("no driver for this device id").</summary>
    internal static (NvidiaDriver? Driver, string Message) ParseLookup(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            return (null, "unexpected answer from NVIDIA (" + ex.Message + ")");
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "unexpected answer from NVIDIA");
            var success = Str(root, "Success");
            if (success != "1" || !root.TryGetProperty("IDS", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0)
            {
                var code = "";
                if (root.TryGetProperty("Messaging", out var msgs) && msgs.ValueKind == JsonValueKind.Array && msgs.GetArrayLength() > 0)
                    code = Str(msgs[0], "MessageCode");
                return (null, code == "DriverDownloadIDNotFound" || success == "0"
                    ? "NVIDIA lists no current driver for this device id"
                    : "unexpected answer from NVIDIA (Success=" + success + ")");
            }
            if (!ids[0].TryGetProperty("downloadInfo", out var info) || info.ValueKind != JsonValueKind.Object)
                return (null, "unexpected answer from NVIDIA (no downloadInfo)");
            if (Str(info, "Success") is { Length: > 0 } s && s != "1") return (null, "NVIDIA lists no current driver for this device id");
            var version = Str(info, "Version");
            if (!MarketingVersion().IsMatch(version)) return (null, "unexpected answer from NVIDIA (version \"" + version + "\")");
            var driver = new NvidiaDriver(
                Str(info, "ID"),
                Str(info, "Name"),
                version,
                ParseDate(Str(info, "ReleaseDateTime")),
                Str(info, "DetailsURL"),
                Str(info, "DownloadURL"),
                Str(info, "DownloadURLFileSize"),
                Str(info, "IsWHQL") == "1",
                Str(info, "IsBeta") == "1",
                Str(info, "IsCRD") == "1",
                Str(info, "Release"));
            return (driver, "");
        }
    }

    internal static DriverOffer BuildOffer(NvidiaDriver d, IReadOnlyList<DeviceRecord> devices, IReadOnlyList<string> hosts)
    {
        var dev = devices.Count > 0 ? devices[0].ProductId.ToUpperInvariant() : "";
        var generic = $@"PCI\VEN_10DE&DEV_{dev}";
        var prefix = InstalledPrefix(devices);
        var name = d.Name.Length > 0 ? d.Name : "NVIDIA graphics driver";
        var offer = new DriverOffer
        {
            SourceKey = "nvidia",
            SourceName = "NVIDIA",
            Title = name,
            Description = $"{name} {d.Version}" + (d.Release.Length > 0 ? $" (release {d.Release})" : "") +
                          $" for {string.Join(", ", devices.Select(x => x.Name).Distinct())}" + (d.IsWhql ? ", WHQL." : "."),
            Category = DriverCategory.Driver,
            Version = d.Version,
            WindowsDriverVersion = WindowsFromMarketing(d.Version, prefix),
            ReleaseDate = d.ReleaseDate,
            DownloadUrl = d.DownloadUrl,
            InfoUrl = d.DetailsUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? d.DetailsUrl : "https://www.nvidia.com/en-us/drivers/",
            SizeBytes = SourceKit.ParseSize(d.SizeText),
            InstallKind = DriverInstallKind.Exe,
            // "-s -noreboot" is widely used but NVIDIA does not document it (research: UNVERIFIED), so the installer runs interactively.
            SilentArgs = "",
            Importance = d.IsBeta ? DriverImportance.Optional : DriverImportance.Recommended,
            ClassHint = "Display",
            OsApplies = "Windows 10 / 11 64-bit",
            Notes = "NVIDIA's installer opens its own window: NVIDIA does not document silent switches, so Driver Finder does not pass any. " +
                    "This is the Game Ready branch; NVIDIA's Studio driver for the same cards is on nvidia.com."
        };
        offer.HardwareIds.Add(generic);
        foreach (var x in devices)
        {
            foreach (var h in x.HardwareIds)
                if (h.StartsWith(generic, StringComparison.OrdinalIgnoreCase) && !offer.HardwareIds.Contains(h.ToUpperInvariant()))
                    offer.HardwareIds.Add(h.ToUpperInvariant());
            offer.ForInstanceIds.Add(x.InstanceId);
        }
        if (offer.DownloadUrl.Length > 0 && !DriverHttp.IsAllowedHost(offer.DownloadUrl, hosts))
        {
            Log.Warn("app-drivers", "NVIDIA download on an unexpected host, offering the page instead: " + offer.DownloadUrl);
            offer.DownloadUrl = "";
            offer.InstallKind = DriverInstallKind.Manual;
        }
        return offer;
    }

    /// <summary>
    /// The first two parts of the installed NVIDIA driver ("32.0") when one is installed, else "32.0". Only NVIDIA's
    /// own driver counts: Microsoft's basic display driver (10.0.26100.x) would otherwise make every offer look older.
    /// </summary>
    internal static string InstalledPrefix(IEnumerable<DeviceRecord> devices)
    {
        foreach (var d in devices)
        {
            if (!d.DriverProvider.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = DriverVersion.Clean(d.DriverVersion).Split('.');
            if (parts.Length == 4 && DriverVersion.NvidiaMarketingFromWindows(d.DriverVersion).Length > 0 &&
                int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var p1) && p1 >= 20)
                return parts[0] + "." + parts[1];
        }
        return "32.0";
    }

    /// <summary>
    /// 621.14 → "&lt;prefix&gt;.16.2114"; 566.36 → "&lt;prefix&gt;.15.6636". The inverse of
    /// <see cref="DriverVersion.NvidiaMarketingFromWindows"/>. Empty when the marketing version is not NNN.NN.
    /// </summary>
    internal static string WindowsFromMarketing(string marketing, string prefix = "32.0")
    {
        var m = MarketingVersion().Match((marketing ?? "").Trim());
        if (!m.Success) return "";
        var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 100 + int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        var p3 = 10 + n / 10000;
        var p4 = n % 10000;
        return $"{(prefix.Length > 0 ? prefix : "32.0")}.{p3.ToString(CultureInfo.InvariantCulture)}.{p4.ToString("0000", CultureInfo.InvariantCulture)}";
    }

    private static DateTime? ParseDate(string s) =>
        DateTime.TryParseExact(s.Trim(), new[] { "ddd MMM dd, yyyy", "ddd MMM d, yyyy", "MMM dd, yyyy" }, CultureInfo.GetCultureInfo("en-US"),
            DateTimeStyles.AllowWhiteSpaces, out var d)
            ? d.Date
            : null;

    private static string Str(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return "";
        var raw = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "1",
            JsonValueKind.False => "0",
            _ => ""
        };
        try
        {
            return Uri.UnescapeDataString(raw).Trim();
        }
        catch (UriFormatException)
        {
            return raw.Trim();
        }
    }

    [GeneratedRegex(@"^(\d{3})\.(\d{2})$")]
    private static partial Regex MarketingVersion();

    // ------------------------------------------------------------------ self-test
    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck()
    {
        var (d, msg) = ParseLookup(NvidiaFixtures.LookupRtx);
        yield return ("lookup parse", d is not null && d.Version == "621.14" && d.Name == "GeForce Game Ready Driver" && d.ReleaseDate == new DateTime(2026, 11, 4)
                                      && d.DownloadUrl == "https://us.download.nvidia.com/Windows/621.14/621.14-desktop-win10-win11-64bit-international-dch-whql.exe"
                                      && d.IsWhql && !d.IsStudio && d.DetailsUrl == "https://www.nvidia.com/en-us/drivers/details/283968/",
            d is null ? "not parsed: " + msg : $"{d.Name} {d.Version} {d.ReleaseDate:yyyy-MM-dd} {d.DownloadUrl} ({d.SizeText})");

        var (none, why) = ParseLookup(NvidiaFixtures.LookupNotFound);
        yield return ("lookup not found", none is null && why.Contains("no current driver", StringComparison.Ordinal), why);

        var (bad, badWhy) = ParseLookup("<html>maintenance</html>");
        yield return ("lookup garbage", bad is null && badWhy.StartsWith("unexpected", StringComparison.Ordinal), badWhy);

        foreach (var (win, mkt) in new[] { ("32.0.15.6636", "566.36"), ("32.0.16.1088", "610.88"), ("32.0.16.2114", "621.14") })
        {
            var toWin = WindowsFromMarketing(mkt);
            var back = DriverVersion.NvidiaMarketingFromWindows(win);
            yield return ("version " + mkt, toWin == win && back == mkt, $"{mkt} → {toWin} (expected {win}); {win} → {back}");
        }

        var installed = new DeviceRecord
        {
            InstanceId = @"PCI\VEN_10DE&DEV_2C05&SUBSYS_53101462&REV_A1\4&1",
            Name = "NVIDIA GeForce RTX 5070 Ti", Class = "Display", VendorId = "10DE", ProductId = "2C05",
            HardwareIds = { @"PCI\VEN_10DE&DEV_2C05&SUBSYS_53101462&REV_A1", @"PCI\VEN_10DE&DEV_2C05&SUBSYS_53101462", @"PCI\VEN_10DE&DEV_2C05&CC_030000" },
            DriverVersion = "31.0.16.1088", DriverProvider = "NVIDIA"
        };
        var offer = BuildOffer(d ?? new NvidiaDriver("", "", "621.14", null, "", "", "", true, false, false, ""), new[] { installed }, new NvidiaSource().AllowedDownloadHosts);
        var cmp = DriverVersion.Compare(offer.WindowsDriverVersion, installed.DriverVersion);
        yield return ("offer", offer.WindowsDriverVersion == "31.0.16.2114" && cmp > 0 && offer.HardwareIds.Contains(@"PCI\VEN_10DE&DEV_2C05")
                               && offer.HardwareIds.Contains(@"PCI\VEN_10DE&DEV_2C05&SUBSYS_53101462") && offer.InstallKind == DriverInstallKind.Exe
                               && offer.SizeBytes > 1_000_000_000 && offer.ForInstanceIds.Count == 1,
            $"{offer.Version} as {offer.WindowsDriverVersion} vs installed {installed.DriverVersion} → {cmp}; ids {string.Join(", ", offer.HardwareIds)}; {offer.SizeBytes} bytes");

        var basic = new DeviceRecord { DriverVersion = "10.0.26100.1", DriverProvider = "Microsoft" };
        yield return ("prefix ignores inbox driver", InstalledPrefix(new[] { basic }) == "32.0", InstalledPrefix(new[] { basic }));
    }
}

/// <summary>Trimmed real answers from NVIDIA's AjaxDriverService (research samples, 2026-11-11).</summary>
internal static class NvidiaFixtures
{
    // samples-b\nvidia\ajax_manual.json, release notes and the product list shortened.
    internal const string LookupRtx = """
        { "Success" : "1", "IDS" : [{ "downloadInfo": { "Success" : "1", "ID" : "283968", "DownloadTypeID" : "1", "DownloadStatusID" : "3", "Name" : "GeForce%20Game%20Ready%20Driver", "NameLocalized" : "GeForce%20Game%20Ready%20Driver", "Release" : "620", "Version" : "621.14", "DisplayVersion" : "", "IsBeta" : "0", "IsWHQL" : "1", "IsRecommended" : "0", "IsDC" : "1", "IsCRD" : "0", "IsArchive" : "0", "IsActive" : "1", "ReleaseDateTime" : "Wed Nov 04, 2026", "DetailsURL" : "https://www.nvidia.com/en-us/drivers/details/283968/", "DownloadURL" : "https://us.download.nvidia.com/Windows/621.14/621.14-desktop-win10-win11-64bit-international-dch-whql.exe", "DownloadURLFileSize" : "1.04 GB", "ReleaseNotes":"%3Cb%3EGame%20Ready%20for%20World%20of%20Warcraft%3A%20Forever%3C/b%3E", "OSName" : "Windows%2011", "OsCode" : "10.0", "OSList":[{"OSName" : "Windows%2010%2064-bit", "OsCode" : "10.0"},{"OSName" : "Windows%2011", "OsCode" : "10.0"}],"Is64Bit" : "1", "Messaging" : [{"MessageCode" : "DownloadIDDetailsFound", "MessageValue" : "The Driver DownloadID details found"}], "series" : [{"seriesname" : "GeForce%20RTX%2050%20Series", "products" : [{"productName" : "NVIDIA%20GeForce%20RTX%205070%20Ti"}]}]}}] ,"spcall" : "EXEC NDL_usp_Download_select_by_matrix_values null,929,120,null,57", "Request" : [{"downloadID" : "null", "pfid" : "929", "psid" : "120", "deviceID" : "null", "osID" : "57", "theUserRequestedCRD" : "0"}]}
        """;

    // The shape the service answers for an unknown device id (deviceID=FFFF), per the research notes.
    internal const string LookupNotFound = """
        { "Success" : "0", "IDS" : [], "Messaging" : [{"MessageCode" : "DriverDownloadIDNotFound", "MessageValue" : "The Driver DownloadID not found"}] }
        """;
}
