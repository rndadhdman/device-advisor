using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers.Sources;

/// <summary>
/// HTTP headers the downloader must send with <see cref="DriverOffer.DownloadUrl"/> (carried in <see cref="DriverOffer.Payload"/>).
/// AMD's drivers.amd.com answers a download without <c>Referer: https://www.amd.com/</c> with a 302 to an
/// "Download incomplete" page (verified both ways, 2026-11-11).
/// </summary>
public sealed record DownloadHeaders(IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// AMD Radeon graphics and Ryzen chipsets. AMD has no driver API, but its download pages are server-rendered HTML
/// (verified 2026-11-11, no bot block):
///   graphics: one canonical product page per driver branch, e.g. …/graphics/radeon-rx/radeon-rx-7000-series/amd-radeon-rx-7900-xtx.html,
///             parsed per &lt;article class="container-fluid driver-download-details"&gt; (h4 title, Revision Number, File Size,
///             Release Date, drivers.amd.com link, release-notes link);
///   release notes RN-RAD-WIN-yy-m-n.html: "Packaged Contents" gives the "Windows Driver Store Version" — exactly what
///             Device Manager shows — for both branches;
///   chipset:  …/chipsets/am5/b850.html, the same article layout.
/// Branches: "-b" packages cover RDNA3/RDNA4, "-a" packages RDNA1/RDNA2 and older APU graphics. A device id outside the
/// small table below gets a link to AMD's download page rather than a guess. Never a guessed version.
/// </summary>
public sealed partial class AmdSource : IDriverSource
{
    internal const string DriversPage = "https://www.amd.com/en/support/download/drivers.html";
    internal const string PageB = "https://www.amd.com/en/support/downloads/drivers.html/graphics/radeon-rx/radeon-rx-7000-series/amd-radeon-rx-7900-xtx.html";
    internal const string PageA = "https://www.amd.com/en/support/downloads/drivers.html/graphics/radeon-rx/radeon-rx-6000-series/amd-radeon-rx-6800-xt.html";
    internal static readonly IReadOnlyDictionary<string, string> RequiredHeaders = new Dictionary<string, string> { ["Referer"] = "https://www.amd.com/" };

    public string Key => "amd";
    public string Name => "AMD";

    public string Description =>
        "AMD's download pages for Radeon graphics (Adrenalin) and Ryzen chipsets, read from amd.com; the Device Manager version comes from AMD's release notes.";

    public int Priority => 15;

    public IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "drivers.amd.com" };

    // ---- device id → driver branch (conservative: only families whose branch is certain) -------------------------------
    private static readonly HashSet<string> BranchB = new(StringComparer.OrdinalIgnoreCase)
    {
        // RDNA4: Navi 48 (RX 9070 XT / 9070 / 9070 GRE), Navi 44 (RX 9060 XT)
        "7550", "7551", "7590",
        // RDNA3: Navi 31 (RX 7900 XTX/XT/GRE, PRO W7900/W7800), Navi 32 (RX 7800 XT / 7700 XT, W7700), Navi 33 (RX 7600 / 7600 XT, W7600)
        "744C", "7448", "745E", "747E", "7470", "7480", "7483", "7489"
    };

    private static readonly HashSet<string> BranchA = new(StringComparer.OrdinalIgnoreCase)
    {
        // RDNA2: Navi 21 (RX 6800/6900/6950), Navi 22 (RX 6700/6750), Navi 23 (RX 6600/6650), Navi 24 (RX 6500/6400)
        "73A5", "73AF", "73BF", "73A3", "73DF", "73FF", "73EF", "743F",
        // RDNA1: Navi 10 (RX 5700/5600), Navi 14 (RX 5500), Navi 12
        "731F", "7340", "7360",
        // RDNA2 processor graphics: Ryzen 7000/9000 desktop (Raphael, Granite Ridge), Rembrandt, Mendocino
        "164E", "13C0", "1681", "1506",
        // Vega processor graphics: Raven Ridge, Picasso, Renoir, Cezanne, Lucienne, Barcelo
        "15DD", "15D8", "1636", "1638", "164C", "15E7"
    };

    /// <summary>"b", "a", or "" when this device id is not in the table.</summary>
    internal static string BranchOf(string productId) =>
        BranchB.Contains(productId) ? "b" : BranchA.Contains(productId) ? "a" : "";

    public string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        if (!Gpus(devices).Any() && !devices.Any(IsChipsetDevice)) return "No AMD graphics or AMD chipset in this PC";
        if (identity.IsArm64) return "AMD's Windows drivers are for x64 Windows";
        return null;
    }

    internal static IEnumerable<DeviceRecord> Gpus(IReadOnlyList<DeviceRecord> devices) =>
        devices.Where(d => d.IsPresent && string.Equals(d.VendorId, "1002", StringComparison.OrdinalIgnoreCase) && d.Bus == DeviceBus.Pci &&
                           string.Equals(d.Class, "Display", StringComparison.OrdinalIgnoreCase));

    private static bool IsChipsetDevice(DeviceRecord d) =>
        d.IsPresent && d.Bus == DeviceBus.Pci && string.Equals(d.VendorId, "1022", StringComparison.OrdinalIgnoreCase);

    public async Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct)
    {
        var offers = new List<DriverOffer>();
        var messages = new List<string>();
        var failures = 0;
        var endpoint = DriversPage;

        // ---- graphics -------------------------------------------------------------------------------------------------
        foreach (var g in Gpus(context.Devices).GroupBy(d => BranchOf(d.ProductId)))
        {
            ct.ThrowIfCancellationRequested();
            var devices = g.ToList();
            if (g.Key.Length == 0)
            {
                offers.Add(ManualGpu(devices, "AMD's driver branch for this device id is not known to Driver Finder; AMD's download page picks the right one."));
                messages.Add($"{devices[0].Name}: device id {devices[0].ProductId} not in the branch table, AMD's page linked");
                continue;
            }
            var page = g.Key == "b" ? PageB : PageA;
            endpoint = page;
            try
            {
                context.Progress?.Report("Reading AMD's driver page for " + devices[0].Name + "…");
                var html = await DriverHttp.GetCachedStringAsync(page, $"amd-page-{g.Key}.html", context.CatalogTtl, ct).ConfigureAwait(false);
                var articles = ParseArticles(html);
                var pkg = PickAdrenalin(articles, g.Key);
                if (pkg is null)
                {
                    SourceKit.Invalidate($"amd-page-{g.Key}.html");
                    offers.Add(ManualGpu(devices, "AMD's page could not be read; open it to download the driver."));
                    messages.Add("AMD's page layout was not recognised (" + articles.Count + " download blocks); linked instead");
                    continue;
                }
                var store = "";
                if (pkg.NotesUrl.Length > 0)
                {
                    var notesName = "amd-rn-" + DriverHttp.SafeName(pkg.NotesUrl.Split('/').Last());
                    try
                    {
                        var notes = await DriverHttp.GetCachedStringAsync(pkg.NotesUrl, notesName, TimeSpan.FromDays(30), ct).ConfigureAwait(false);
                        store = StoreVersionFor(ParseStoreVersions(notes), g.Key);
                        if (store.Length == 0) SourceKit.Invalidate(notesName);
                    }
                    catch (Exception ex) when (SourceKit.IsOrdinary(ex))
                    {
                        Log.Warn("app-drivers", "AMD release notes could not be read: " + ex.Message);
                    }
                }
                offers.Add(GpuOffer(pkg, store, devices, page));
                messages.Add($"{pkg.Revision} for {devices[0].Name}" + (store.Length > 0 ? $" (Driver Store {store})" : " (Driver Store version not found; download from AMD's page)"));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (SourceKit.IsOrdinary(ex))
            {
                failures++;
                SourceKit.Invalidate($"amd-page-{g.Key}.html");
                offers.Add(ManualGpu(devices, "AMD's page did not answer (" + ex.Message + "); open it to download the driver."));
                messages.Add("AMD's driver page did not answer: " + ex.Message);
            }
        }

        // ---- chipset --------------------------------------------------------------------------------------------------
        if (context.Devices.Any(IsChipsetDevice))
        {
            var chipsetPage = ChipsetPage(context.Identity.BaseBoardProduct);
            if (chipsetPage.Length == 0)
            {
                offers.Add(ManualChipset(DriversPage, "The chipset could not be read from the board name; AMD's download page lists every chipset driver."));
                messages.Add("chipset: AMD's download page linked (chipset not in the board name)");
            }
            else
            {
                try
                {
                    context.Progress?.Report("Reading AMD's chipset driver page…");
                    var cacheName = "amd-chipset-" + DriverHttp.SafeName(chipsetPage.Split('/').Last());
                    var html = await DriverHttp.GetCachedStringAsync(chipsetPage, cacheName, context.CatalogTtl, ct).ConfigureAwait(false);
                    var pkg = ParseArticles(html).FirstOrDefault(a => a.Title.Contains("Chipset", StringComparison.OrdinalIgnoreCase) && a.Url.Length > 0 && VersionShape().IsMatch(a.Revision));
                    if (pkg is null)
                    {
                        SourceKit.Invalidate(cacheName);
                        offers.Add(ManualChipset(chipsetPage, "AMD's chipset page could not be read; open it to download the driver."));
                        messages.Add("chipset page layout not recognised; linked instead");
                    }
                    else
                    {
                        offers.Add(ChipsetOffer(pkg, chipsetPage));
                        messages.Add($"AMD Chipset Software {pkg.Revision}");
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (SourceKit.IsOrdinary(ex))
                {
                    failures++;
                    offers.Add(ManualChipset(chipsetPage, "AMD's chipset page did not answer; open it to download the driver."));
                    messages.Add("chipset page did not answer: " + ex.Message);
                }
            }
        }

        SourceKit.KeepAllowed(offers, AllowedDownloadHosts);
        if (failures > 0 && offers.All(o => o.InstallKind == DriverInstallKind.Manual) && messages.All(m => m.Contains("did not answer", StringComparison.Ordinal)))
            return DriverSourceResult.Failed(this, string.Join("; ", messages), endpoint);
        var text = messages.Count > 0 ? string.Join("; ", messages) : "Nothing to look up";
        Log.Info("app-drivers", "AMD: " + text);
        return SourceKit.Ok(this, text, offers, endpoint);
    }

    // ================================================================== parsing
    internal sealed record AmdArticle(string Title, string Revision, string SizeText, DateTime? ReleaseDate, string Url, string NotesUrl);

    /// <summary>Every download block on an AMD product page, de-duplicated (the page repeats them for desktop and mobile layouts).</summary>
    internal static List<AmdArticle> ParseArticles(string html)
    {
        var list = new List<AmdArticle>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match a in Article().Matches(html ?? ""))
        {
            var block = a.Value;
            var title = SourceKit.CleanName(SourceKit.Text(H4().Match(block).Groups[1].Value));
            var revision = SourceKit.Text(Field("Revision Number").Match(block).Groups[1].Value);
            var size = SourceKit.Text(Field("File Size").Match(block).Groups[1].Value);
            var date = SourceKit.Date(SourceKit.Text(Field("Release Date").Match(block).Groups[1].Value), "yyyy-MM-dd");
            var url = WebUtility.HtmlDecode(DriverLink().Match(block).Groups[1].Value).Trim();
            var notes = WebUtility.HtmlDecode(NotesLink().Match(block).Groups[1].Value).Trim();
            if (notes.StartsWith('/')) notes = "https://www.amd.com" + notes;
            if (!notes.StartsWith("https://www.amd.com/", StringComparison.OrdinalIgnoreCase)) notes = "";
            var key = title + "|" + revision + "|" + url;
            if (title.Length == 0 || !seen.Add(key)) continue;
            list.Add(new AmdArticle(title, revision, size, date, url, notes));
        }
        return list;
    }

    private static Regex Field(string label) =>
        new(@"<strong>\s*" + Regex.Escape(label) + @"\s*</strong>\s*(?:<p>(.*?)</p>)?", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    /// <summary>The newest Windows 10/11 Adrenalin package of the wanted branch ("…-win11-b.exe").</summary>
    internal static AmdArticle? PickAdrenalin(IEnumerable<AmdArticle> articles, string branch) =>
        articles.Where(a => a.Title.Contains("Adrenalin", StringComparison.OrdinalIgnoreCase) && a.Url.Length > 0 &&
                            a.Url.EndsWith("-" + branch + ".exe", StringComparison.OrdinalIgnoreCase) &&
                            AdrenalinVersion().IsMatch(a.Revision) && !a.Url.Contains("win7", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.ReleaseDate ?? DateTime.MinValue)
            .FirstOrDefault();

    /// <summary>"Driver Version 26.20.15.12 … (Windows Driver Store Version 32.0.32015.12012)" pairs from the release notes.</summary>
    internal static List<(string DriverVersion, string StoreVersion)> ParseStoreVersions(string html)
    {
        var text = SourceKit.Text(html);
        var list = new List<(string, string)>();
        foreach (Match m in StorePair().Matches(text))
        {
            var pair = (m.Groups[1].Value, m.Groups[2].Value);
            if (!list.Contains(pair)) list.Add(pair);
        }
        return list;
    }

    /// <summary>
    /// The Driver Store version for a branch. AMD's notes list one line per branch with no branch label; the "-b"
    /// (current) branch is the one with the higher internal driver version. With anything but exactly two lines the
    /// pairing would be a guess, so the answer is empty.
    /// </summary>
    internal static string StoreVersionFor(List<(string DriverVersion, string StoreVersion)> pairs, string branch)
    {
        if (pairs.Count != 2) return "";
        var c = DriverVersion.Compare(pairs[0].DriverVersion, pairs[1].DriverVersion);
        if (c is null or 0) return "";
        var hi = c > 0 ? pairs[0] : pairs[1];
        var lo = c > 0 ? pairs[1] : pairs[0];
        return branch == "b" ? hi.StoreVersion : branch == "a" ? lo.StoreVersion : "";
    }

    /// <summary>Board name → AMD's chipset page: "PRO B850M-VC EVO WIFI6E (MS-7E71)" → …/chipsets/am5/b850.html. Empty when no AMD chipset is named.</summary>
    internal static string ChipsetPage(string boardProduct)
    {
        foreach (Match m in ChipsetName().Matches(boardProduct ?? ""))
        {
            var name = (m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value).ToLowerInvariant();
            var socket = Am5.Contains(name) ? "am5" : Am4.Contains(name) ? "am4" : "";
            if (socket.Length > 0) return $"https://www.amd.com/en/support/downloads/drivers.html/chipsets/{socket}/{name}.html";
        }
        return "";
    }

    // AMD's desktop chipsets by socket (only these have a page under /chipsets/am5/ or /chipsets/am4/).
    private static readonly HashSet<string> Am5 = new(StringComparer.Ordinal) { "a620", "b650", "b650e", "x670", "x670e", "b840", "b850", "x870", "x870e" };
    private static readonly HashSet<string> Am4 = new(StringComparer.Ordinal) { "a320", "b350", "x370", "b450", "x470", "a520", "b550", "x570" };

    // ================================================================== offers
    private static string AdrenalinLabel(string revision)
    {
        var m = AdrenalinVersion().Match(revision);
        return m.Success ? "Adrenalin " + m.Groups[1].Value : revision;
    }

    internal static DriverOffer GpuOffer(AmdArticle pkg, string storeVersion, IReadOnlyList<DeviceRecord> devices, string page)
    {
        var optional = pkg.Revision.Contains("Optional", StringComparison.OrdinalIgnoreCase);
        var offer = new DriverOffer
        {
            SourceKey = "amd",
            SourceName = "AMD",
            Title = "AMD Software: Adrenalin Edition",
            Description = $"{pkg.Revision} for {string.Join(", ", devices.Select(d => d.Name).Distinct())}.",
            Category = DriverCategory.Driver,
            // "Adrenalin 26.10.2" on purpose: the bare 26.10.2 would compare (wrongly) with the 32.0.x Driver Store version.
            Version = AdrenalinLabel(pkg.Revision),
            WindowsDriverVersion = storeVersion,
            ReleaseDate = pkg.ReleaseDate,
            InfoUrl = pkg.NotesUrl.Length > 0 ? pkg.NotesUrl : page,
            SizeBytes = SourceKit.ParseSize(pkg.SizeText),
            Importance = optional ? DriverImportance.Optional : DriverImportance.Recommended,
            ClassHint = "Display",
            OsApplies = "Windows 10 / 11 64-bit",
            Notes = (optional ? "AMD labels this release Optional; its Recommended release is on the same page. " : "") +
                    "AMD's installer opens its own window (AMD documents silent switches only for the extracted Setup.exe)."
        };
        if (storeVersion.Length > 0)
        {
            offer.DownloadUrl = pkg.Url;
            offer.InstallKind = DriverInstallKind.Exe;
            offer.SilentArgs = "";
            offer.Payload = new DownloadHeaders(RequiredHeaders);
        }
        else
        {
            // Without the Driver Store version the installed driver cannot be compared honestly: send the user to the page.
            offer.InstallKind = DriverInstallKind.Manual;
            offer.InfoUrl = page;
            offer.Notes = "AMD's release notes did not give the Device Manager version for this package, so open AMD's page to download it.";
        }
        AddIds(offer, devices);
        return offer;
    }

    private static DriverOffer ManualGpu(IReadOnlyList<DeviceRecord> devices, string why)
    {
        var offer = new DriverOffer
        {
            SourceKey = "amd",
            SourceName = "AMD",
            Title = "AMD graphics driver (AMD's download page)",
            Description = why,
            Category = DriverCategory.Driver,
            InstallKind = DriverInstallKind.Manual,
            InfoUrl = DriversPage,
            ClassHint = "Display",
            Importance = DriverImportance.Optional
        };
        AddIds(offer, devices);
        return offer;
    }

    private static void AddIds(DriverOffer offer, IReadOnlyList<DeviceRecord> devices)
    {
        foreach (var d in devices)
        {
            var generic = $@"PCI\VEN_1002&DEV_{d.ProductId.ToUpperInvariant()}";
            if (!offer.HardwareIds.Contains(generic)) offer.HardwareIds.Add(generic);
            foreach (var h in d.HardwareIds)
                if (h.StartsWith(generic, StringComparison.OrdinalIgnoreCase) && !offer.HardwareIds.Contains(h.ToUpperInvariant())) offer.HardwareIds.Add(h.ToUpperInvariant());
            offer.ForInstanceIds.Add(d.InstanceId);
        }
    }

    internal static DriverOffer ChipsetOffer(AmdArticle pkg, string page) => new()
    {
        SourceKey = "amd",
        SourceName = "AMD",
        Title = "AMD Chipset Software",
        Description = "AMD's chipset driver bundle (PSP, SMBus, GPIO, power plans …) for this board's chipset.",
        Category = DriverCategory.Driver,
        Version = pkg.Revision,
        ReleaseDate = pkg.ReleaseDate,
        DownloadUrl = pkg.Url,
        InfoUrl = pkg.NotesUrl.Length > 0 ? pkg.NotesUrl : page,
        SizeBytes = SourceKit.ParseSize(pkg.SizeText),
        InstallKind = DriverInstallKind.Exe,
        // "/S" is reported for this installer but unverified, so it runs interactively.
        SilentArgs = "",
        Payload = new DownloadHeaders(RequiredHeaders),
        Importance = DriverImportance.Recommended,
        OsApplies = "Windows 10 / 11 64-bit",
        Notes = "A bundle of several drivers: compare its version with \"AMD Chipset Software\" in Installed apps. AMD's installer opens its own window."
    };

    private static DriverOffer ManualChipset(string page, string why) => new()
    {
        SourceKey = "amd",
        SourceName = "AMD",
        Title = "AMD chipset drivers (AMD's download page)",
        Description = why,
        Category = DriverCategory.Driver,
        InstallKind = DriverInstallKind.Manual,
        InfoUrl = page,
        Importance = DriverImportance.Optional
    };

    [GeneratedRegex(@"<article class=""container-fluid driver-download-details"".*?</article>", RegexOptions.Singleline)]
    private static partial Regex Article();

    [GeneratedRegex(@"<h4>(.*?)</h4>", RegexOptions.Singleline)]
    private static partial Regex H4();

    [GeneratedRegex(@"href=""(https://drivers\.amd\.com/[^""]+)""")]
    private static partial Regex DriverLink();

    [GeneratedRegex(@"href=""([^""]*/release-notes/[^""]+\.html)""")]
    private static partial Regex NotesLink();

    [GeneratedRegex(@"Adrenalin\s+(\d{2}\.\d{1,2}\.\d{1,2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex AdrenalinVersion();

    [GeneratedRegex(@"Driver Version\s+(\d+(?:\.\d+){2,3})\b[^()]*?\(Windows Driver Store Version\s+(\d+\.\d+\.\d+\.\d+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex StorePair();

    [GeneratedRegex(@"^\d+(\.\d+){2,3}$")]
    private static partial Regex VersionShape();

    [GeneratedRegex(@"\b([ABX])(\d{3})(E?)(?:M|I)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex ChipsetName();

    // ------------------------------------------------------------------ self-test
    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck()
    {
        var articles = ParseArticles(AmdFixtures.ProductPageA);
        var pkg = PickAdrenalin(articles, "a");
        yield return ("page parse", articles.Count == 3 && pkg is not null && pkg.Revision == "Adrenalin 26.10.2 WHQL (Optional)" && pkg.ReleaseDate == new DateTime(2026, 10, 30)
                                    && pkg.Url == "https://drivers.amd.com/drivers/whql-amd-software-adrenalin-edition-26.10.2-win11-a.exe"
                                    && pkg.NotesUrl == "https://www.amd.com/en/resources/support-articles/release-notes/RN-RAD-WIN-26-10-2.html",
            $"{articles.Count} block(s); picked {pkg?.Revision} {pkg?.ReleaseDate:yyyy-MM-dd} {pkg?.Url}");
        yield return ("branch b not on an -a page", PickAdrenalin(articles, "b") is null, "no -b package on the RX 6800 XT page");

        var pairs = ParseStoreVersions(AmdFixtures.ReleaseNotes);
        var a = StoreVersionFor(pairs, "a");
        var b = StoreVersionFor(pairs, "b");
        yield return ("release notes", a == "32.0.21045.20006" && b == "32.0.32015.12012", $"a → {a}, b → {b} ({pairs.Count} pair(s))");
        yield return ("one pair is not enough", StoreVersionFor(pairs.Take(1).ToList(), "a").Length == 0, "a single Packaged Contents line gives no branch mapping");

        var igpu = new DeviceRecord
        {
            InstanceId = @"PCI\VEN_1002&DEV_13C0&SUBSYS_7E711462&REV_CB\3&1", Name = "AMD Radeon(TM) Graphics", Class = "Display", VendorId = "1002", ProductId = "13C0",
            Bus = DeviceBus.Pci, HardwareIds = { @"PCI\VEN_1002&DEV_13C0&SUBSYS_7E711462&REV_CB", @"PCI\VEN_1002&DEV_13C0&SUBSYS_7E711462" }, DriverVersion = "32.0.21030.2001"
        };
        var offer = GpuOffer(pkg ?? new AmdArticle("", "", "", null, "", ""), a, new[] { igpu }, PageA);
        var cmp = DriverVersion.Compare(offer.WindowsDriverVersion, igpu.DriverVersion);
        yield return ("gpu offer", BranchOf("13C0") == "a" && offer.Version == "Adrenalin 26.10.2" && cmp > 0 && offer.Payload is DownloadHeaders { Headers: var h } && h["Referer"] == "https://www.amd.com/"
                                   && offer.InstallKind == DriverInstallKind.Exe && offer.HardwareIds.Contains(@"PCI\VEN_1002&DEV_13C0&SUBSYS_7E711462&REV_CB")
                                   && DriverVersion.Compare(offer.Version, igpu.DriverVersion) is null,
            $"{offer.Version} as {offer.WindowsDriverVersion} vs {igpu.DriverVersion} → {cmp}; {offer.InstallKind}; size {offer.SizeBytes}");
        var noStore = GpuOffer(pkg ?? new AmdArticle("", "", "", null, "", ""), "", new[] { igpu }, PageA);
        yield return ("no store version → manual", noStore.InstallKind == DriverInstallKind.Manual && noStore.DownloadUrl.Length == 0 && noStore.WindowsDriverVersion.Length == 0, noStore.Notes);
        yield return ("unknown family", BranchOf("15BF") == "" && BranchOf("744C") == "b", "15BF → no branch (linked); 744C → b");

        var chip = ParseArticles(AmdFixtures.ChipsetPage).FirstOrDefault();
        yield return ("chipset page", chip is { Revision: "8.09.28.1124", Url: "https://drivers.amd.com/drivers/amd_chipset_software_8.09.28.1124.exe" } && chip.ReleaseDate == new DateTime(2026, 10, 21),
            $"{chip?.Title} {chip?.Revision} {chip?.Url}");
        var url = ChipsetPage("PRO B850M-VC EVO WIFI6E (MS-7E71)");
        yield return ("chipset url", url == "https://www.amd.com/en/support/downloads/drivers.html/chipsets/am5/b850.html" && ChipsetPage("ROG STRIX X570-E GAMING").EndsWith("/am4/x570.html", StringComparison.Ordinal)
                                     && ChipsetPage("Z790 AORUS ELITE AX").Length == 0, url);
    }
}

/// <summary>Trimmed real pages from amd.com (2026-11-11).</summary>
internal static class AmdFixtures
{
    // samples-b\amd\rx6800xt.html: the Auto-Detect block and two Adrenalin blocks (details text shortened).
    internal const string ProductPageA = """
        <h3 class="category-title">
        	Driver
        </h3>
        	<article class="container-fluid driver-download-details" style="background-color: rgb(241, 241, 242);">
        		<div class="row">
        			<div class="col-12">
        				<h4>Auto-Detect and Install</h4>
        			</div>
        			<div class="col-6 col-lg">
        				<strong>Revision Number</strong>
        			</div>
        			<div class="col-6 col-lg">
        				<strong>File Size</strong>
        				<p>46 MB</p>
        			</div>
        			<div class="col-6 col-lg">
        				<strong>Release Date</strong>
        				<p>
        					2026-10-30
        				</p>
        			</div>
        			<div class="col-6 col-lg">
        				<div class="button btn btn-Primary-Black">
        					<a href="https://drivers.amd.com/drivers/installer/26.20/beta/amd-software-adrenalin-edition-26.10.2-minimalsetup-261029_web.exe" aria-label="Download Auto-Detect and Install" role="button">
        						<span>Download<sup>*</sup></span>
        					</a>
        				</div>
        			</div>
        		</div>
        	</article>
        	<article class="container-fluid driver-download-details" style="background-color: rgb(241, 241, 242);">
        		<div class="row">
        			<div class="col-12">
        				<h4>AMD Software: Adrenalin Edition</h4>
        			</div>
        			<div class="col-6 col-lg">
        				<strong>Revision Number</strong>
        				<p>Adrenalin 26.10.2 WHQL (Optional)</p>
        			</div>
        			<div class="col-6 col-lg">
        				<strong>File Size</strong>
        				<p>956 MB</p>
        			</div>
        			<div class="col-6 col-lg">
        				<strong>Release Date</strong>
        				<p>
        					2026-10-30
        				</p>
        			</div>
        			<div class="col-6 col-lg">
        				<div class="button btn btn-Primary-Black">
        					<a href="https://drivers.amd.com/drivers/whql-amd-software-adrenalin-edition-26.10.2-win11-a.exe" aria-label="Download AMD Software: Adrenalin Edition" role="button">
        						<span>Download<sup>*</sup></span>
        					</a>
        				</div>
        			</div>
        			<div class="col-12">
        				<div class="collapse" id="collapsedriverdetails-content-component-6ba1c4d41d-panel-0-0-0-1">
        					<div class="card card-body mt-2">
        						<p><a href="/en/resources/support-articles/release-notes/RN-RAD-WIN-26-10-2.html" title="AMD Software: Adrenalin Edition 24.9.1 Release Notes">Release Notes</a></p>
        					</div>
        				</div>
        			</div>
        		</div>
        	</article>
        	<article class="container-fluid driver-download-details" style="background-color: rgb(241, 241, 242);">
        		<div class="row">
        			<div class="col-12">
        				<h4>AMD Software: Adrenalin Edition</h4>
        			</div>
        			<div class="col-6 col-lg">
        				<strong>Revision Number</strong>
        				<p>Adrenalin 26.10.1 WHQL (Recommended)</p>
        			</div>
        			<div class="col-6 col-lg">
        				<strong>File Size</strong>
        				<p>956 MB</p>
        			</div>
        			<div class="col-6 col-lg">
        				<strong>Release Date</strong>
        				<p>
        					2026-10-20
        				</p>
        			</div>
        			<div class="col-6 col-lg">
        				<div class="button btn btn-Primary-Black">
        					<a href="https://drivers.amd.com/drivers/whql-amd-software-adrenalin-edition-26.10.1-win11-a.exe" aria-label="Download AMD Software: Adrenalin Edition" role="button">
        						<span>Download<sup>*</sup></span>
        					</a>
        				</div>
        			</div>
        			<div class="col-12">
        				<p><a href="/en/resources/support-articles/release-notes/RN-RAD-WIN-26-10-1.html">Release Notes</a></p>
        			</div>
        		</div>
        	</article>
        """;

    // samples-b\amd\rn-26-10-2.html: the "Packaged Contents" section.
    internal const string ReleaseNotes = """
        <h2>Packaged Contents</h2>
        <ul>
        <li>AMD Software: Adrenalin Edition 26.10.2 Driver Version 26.20.15.12 for Windows® 10 and Windows® 11 (Windows Driver Store Version 32.0.32015.12012).</li>
        <li>AMD Software: Adrenalin Edition 26.10.2 Driver Version 25.10.45.20 for Windows® 10 and Windows® 11 (Windows Driver Store Version 32.0.21045.20006).</li>
        <li>Ryzen™ AI NPU MCDM Driver version 32.00.20102.4480 (Date: 2026-10-03).</li>
        </ul>
        """;

    // samples-b\amd\b850.html: the chipset block.
    internal const string ChipsetPage = """
        	<article class="container-fluid driver-download-details" style="background-color: rgb(241, 241, 242);">
        		<div class="row">
        			<div class="col-12">
        				<h4>AMD Chipset Drivers</h4>
        			</div>
        			<div class="col-6 col-lg">
        				<strong>Revision Number</strong>
        				<p>8.09.28.1124</p>
        			</div>
        			<div class="col-6 col-lg">
        				<strong>File Size</strong>
        				<p>79 MB</p>
        			</div>
        			<div class="col-6 col-lg">
        				<strong>Release Date</strong>
        				<p>
        					2026-10-21
        				</p>
        			</div>
        			<div class="col-6 col-lg">
        				<div class="button btn btn-Primary-Black">
        					<a href="https://drivers.amd.com/drivers/amd_chipset_software_8.09.28.1124.exe" aria-label="Download AMD Chipset Drivers" role="button"><span>Download</span></a>
        				</div>
        			</div>
        			<div class="col-12">
        				<p><a href="https://www.amd.com/en/resources/support-articles/release-notes/RN-RYZEN-CHIPSET-8-09-28-1124.html">Release Notes</a></p>
        			</div>
        		</div>
        	</article>
        """;
}
