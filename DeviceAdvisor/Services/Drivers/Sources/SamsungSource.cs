using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers.Sources;

/// <summary>
/// Samsung Galaxy Book (Book2 and newer): the endpoints behind Samsung's "Galaxy Books Download Centre" (verified 2026-11-11):
///   GET https://searchapi.samsung.com/v6/front/gbdc/galaxybook/siteList?stage=front                       → country → site code
///   GET https://esapi.samsung.com/gbdc/galaxybook/v6/relatedKeywords?siteCd=uk&amp;searchValue=960XGL&amp;stage=front → full model codes
///   GET https://searchapi.samsung.com/v6/front/gbdc/galaxybook/modelDetailConts?siteCode=uk&amp;modelCode=NP960XGL-XG1UK
/// The last call needs the full regional code (a bare "NP960XGL" returns empty lists). The full code comes from the
/// SKU / board product when the PC reports it, else from relatedKeywords for the bare code in Model (variants of one
/// model share their drivers). No hashes and no hardware ids: drivers are paired by chip vendor + device class.
/// When no code can be found the source links Samsung's download centre instead.
/// </summary>
public sealed partial class SamsungSource : IDriverSource
{
    internal const string SiteListUrl = "https://searchapi.samsung.com/v6/front/gbdc/galaxybook/siteList?stage=front";
    internal const string DownloadCentre = "https://www.samsung.com/global/galaxybooks-downloadcenter/model/";

    public string Key => "samsung";
    public string Name => "Samsung";

    public string Description =>
        "Samsung's Galaxy Book download centre for this model (looked up by its regional model code): BIOS, drivers and the Windows driver pack.";

    public int Priority => 20;

    public IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "org.downloadcenter.samsung.com", "downloadcenter.samsung.com" };

    public string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices) =>
        identity.Vendor == OemVendor.Samsung ? null : "Not a Samsung PC";

    internal static string DetailUrl(string site, string fullCode) =>
        $"https://searchapi.samsung.com/v6/front/gbdc/galaxybook/modelDetailConts?siteCode={Uri.EscapeDataString(site)}&modelCode={Uri.EscapeDataString(fullCode)}";

    internal static string KeywordsUrl(string site, string bare) =>
        $"https://esapi.samsung.com/gbdc/galaxybook/v6/relatedKeywords?siteCd={Uri.EscapeDataString(site)}&searchValue={Uri.EscapeDataString(bare)}&stage=front";

    public async Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct)
    {
        var id = context.Identity;
        var full = FullCode(id);
        var bare = full.Length > 0 ? BareFromFull(full) : BareCode(id);
        if (full.Length == 0 && bare.Length == 0)
            return Manual("This Samsung PC reports no Galaxy Book model code (Model \"" + id.Model.Trim() + "\"), so Driver Finder opens Samsung's download centre; type the model code shown on the label under the PC.");

        var endpoint = SiteListUrl;
        try
        {
            // ---- site code: from the code's region suffix, else this PC's region; checked against Samsung's list ------
            var sitesJson = await DriverHttp.GetCachedStringAsync(SiteListUrl, "samsung-sites.json", TimeSpan.FromDays(30), ct).ConfigureAwait(false);
            var sites = ParseSites(sitesJson);
            if (sites.Count == 0) SourceKit.Invalidate("samsung-sites.json");
            var site = PickSite(sites, full, RegionInfo.CurrentRegion.TwoLetterISORegionName);

            if (full.Length == 0)
            {
                endpoint = KeywordsUrl(site, bare);
                context.Progress?.Report($"Looking up Samsung model codes for {bare}…");
                var kw = await DriverHttp.GetCachedStringAsync(endpoint, $"samsung-kw-{site}-{bare}.json", context.CatalogTtl, ct).ConfigureAwait(false);
                var codes = ParseKeywords(kw);
                full = codes.FirstOrDefault(c => c.StartsWith("NP" + bare, StringComparison.OrdinalIgnoreCase)) ?? "";
                if (full.Length == 0)
                    return Manual($"Samsung's download centre ({site}) has no model code starting NP{bare}, so Driver Finder opens it for you to search.", endpoint);
            }

            endpoint = DetailUrl(site, full);
            context.Progress?.Report($"Reading Samsung's downloads for {full}…");
            var cacheName = $"samsung-model-{site}-{full}.json";
            var json = await DriverHttp.GetCachedStringAsync(endpoint, cacheName, context.CatalogTtl, ct).ConfigureAwait(false);
            var (model, files) = ParseModel(json);
            if (files.Count == 0)
                return Manual($"Samsung's download centre lists no drivers for {full} on its {site} site, so Driver Finder opens it for you to check.", endpoint);
            var offers = BuildOffers(files, id, context.IncludeOptional);
            SourceKit.KeepAllowed(offers, AllowedDownloadHosts);
            var text = $"{offers.Count} package(s) for {(model.Length > 0 ? model + " " : "")}{full} ({site})";
            Log.Info("app-drivers", "Samsung: " + text);
            return SourceKit.Ok(this, text, offers, endpoint);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (SourceKit.IsOrdinary(ex))
        {
            return DriverSourceResult.Failed(this, "Samsung's download centre did not answer: " + ex.Message, endpoint);
        }
    }

    private DriverSourceResult Manual(string why, string endpoint = DownloadCentre) => SourceKit.Ok(this, why, new List<DriverOffer>
    {
        new()
        {
            SourceKey = Key, SourceName = Name, Title = "Samsung Galaxy Book download centre", Description = why, Category = DriverCategory.Other,
            InstallKind = DriverInstallKind.Manual, InfoUrl = DownloadCentre, Importance = DriverImportance.Optional
        }
    }, endpoint);

    // ================================================================== model codes
    /// <summary>A full regional code ("NP960XGL-XG1UK") from SKU, board product, model or product name.</summary>
    internal static string FullCode(SystemIdentity id)
    {
        foreach (var s in new[] { id.SystemSku, id.BaseBoardProduct, id.Model, id.ProductName, id.SystemFamily })
        {
            var m = FullShape().Match(s ?? "");
            if (m.Success) return m.Value.ToUpperInvariant();
        }
        return "";
    }

    /// <summary>The bare code ("960XGL") from Model / product name / SKU / board: three digits and two to four letters.</summary>
    internal static string BareCode(SystemIdentity id)
    {
        foreach (var s in new[] { id.Model, id.ProductName, id.SystemSku, id.BaseBoardProduct })
        {
            var m = BareShape().Match(s ?? "");
            if (m.Success) return m.Groups[1].Value.ToUpperInvariant();
        }
        return "";
    }

    private static string BareFromFull(string full)
    {
        var m = BareShape().Match(full);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : "";
    }

    /// <summary>Site code: the full code's two-letter region suffix ("…UK" → uk), else this PC's region, else "us".</summary>
    internal static string PickSite(IReadOnlyList<(string Country, string Site)> sites, string fullCode, string region)
    {
        string? Find(string cc) => sites.FirstOrDefault(s => string.Equals(s.Country, cc, StringComparison.OrdinalIgnoreCase)).Site;
        if (fullCode.Length > 2)
        {
            var suffix = fullCode[^2..];
            if (string.Equals(suffix, "UK", StringComparison.OrdinalIgnoreCase)) suffix = "GB";
            if (Find(suffix) is { Length: > 0 } s1) return s1;
            if (sites.Any(s => string.Equals(s.Site, fullCode[^2..], StringComparison.OrdinalIgnoreCase))) return fullCode[^2..].ToLowerInvariant();
        }
        if (Find(region) is { Length: > 0 } s2) return s2;
        return "us";
    }

    // ================================================================== parsing
    internal sealed record SamsungFile(string Name, string Version, DateTime? ReleaseDate, long Size, string Url, string OsName, string Category1, string Category2);

    internal static List<(string Country, string Site)> ParseSites(string json)
    {
        var list = new List<(string, string)>();
        using var doc = JsonDocument.Parse(json);
        if (Path(doc.RootElement, "response", "resultData", "siteList") is { ValueKind: JsonValueKind.Array } arr)
            foreach (var s in arr.EnumerateArray())
                if (Str(s, "countryCode") is { Length: 2 } cc && Str(s, "siteCode") is { Length: > 0 } sc && !list.Any(x => x.Item1 == cc))
                    list.Add((cc, sc));
        return list;
    }

    internal static List<string> ParseKeywords(string json)
    {
        var list = new List<string>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var arr = Path(root, "response", "resultData", "relatedKeywords") ?? Path(root, "resultData", "relatedKeywords");
        if (arr is { ValueKind: JsonValueKind.Array } a)
            foreach (var k in a.EnumerateArray())
                if (k.ValueKind == JsonValueKind.String && k.GetString() is { Length: > 0 } s) list.Add(s.Trim().ToUpperInvariant());
        return list;
    }

    internal static (string DisplayName, List<SamsungFile> Files) ParseModel(string json)
    {
        var files = new List<SamsungFile>();
        using var doc = JsonDocument.Parse(json);
        var data = Path(doc.RootElement, "response", "resultData");
        if (data is null) return ("", files);
        var display = Path(data.Value, "productContents") is { } pc ? Str(pc, "displayName") : "";
        foreach (var listName in new[] { "driverAndFirmwares", "tools" })
        {
            if (Path(data.Value, "downloadContents", listName) is not { ValueKind: JsonValueKind.Array } arr) continue;
            foreach (var f in arr.EnumerateArray())
            {
                DateTime? date = DateTime.TryParse(Str(f, "releaseDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    ? d.AddHours(9).Date // Samsung stores Korean midnight as 15:00 UTC the day before
                    : null;
                files.Add(new SamsungFile(Str(f, "name"), Str(f, "version"), date,
                    long.TryParse(Str(f, "fileSize"), NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : 0,
                    Str(f, "filePath"), Str(f, "osName"), listName == "tools" ? "Tools" : Str(f, "categoryName1"), Str(f, "categoryName2")));
            }
        }
        return (display, files);
    }

    // ================================================================== offers
    internal static List<DriverOffer> BuildOffers(IReadOnlyList<SamsungFile> files, SystemIdentity id, bool includeOptional)
    {
        var os = id.IsWindows11 ? "Windows 11" : "Windows 10";
        var forOs = files.Where(f => f.OsName.Contains(os, StringComparison.OrdinalIgnoreCase)).ToList();
        if (forOs.Count == 0) forOs = files.ToList();
        var offers = new List<DriverOffer>();
        foreach (var f in forOs)
        {
            var name = f.Name.Trim();
            var cat1 = f.Category1.Trim();
            var cat2 = f.Category2.Trim();
            if (name.Contains("PE DriverPack", StringComparison.OrdinalIgnoreCase)) continue; // for deployment images only
            var pack = name.Contains("DriverPack", StringComparison.OrdinalIgnoreCase);
            var tool = cat1 == "Tools" || name.Contains("Performance Suite", StringComparison.OrdinalIgnoreCase) || cat1.StartsWith("Samsung", StringComparison.OrdinalIgnoreCase);
            var category = cat1.StartsWith("BIOS", StringComparison.OrdinalIgnoreCase)
                ? (cat2.Equals("BIOS", StringComparison.OrdinalIgnoreCase) ? DriverCategory.Bios : DriverCategory.Firmware)
                : tool ? DriverCategory.Application : DriverCategory.Driver;
            if ((tool || pack) && !includeOptional) continue;
            var vpath = VPathExt(f.Url);
            var kind = vpath switch
            {
                ".zip" => DriverInstallKind.Zip,
                ".exe" => DriverInstallKind.Exe,
                ".msi" => DriverInstallKind.Msi,
                _ => DriverInstallKind.Manual
            };
            var offer = new DriverOffer
            {
                SourceKey = "samsung",
                SourceName = "Samsung",
                Title = name,
                Description = $"{name} ({cat1}{(cat2.Length > 0 ? " / " + cat2 : "")}) for {f.OsName}.",
                Category = category,
                Version = f.Version.Trim(),
                ReleaseDate = f.ReleaseDate,
                DownloadUrl = kind == DriverInstallKind.Manual ? "" : f.Url,
                InfoUrl = DownloadCentre,
                SizeBytes = f.Size,
                InstallKind = kind,
                SilentArgs = "", // Samsung documents no switches; installers run interactively
                Importance = tool || pack ? DriverImportance.Optional : DriverImportance.Recommended,
                OsApplies = f.OsName,
                Notes = category == DriverCategory.Bios ? "Samsung's BIOS updater runs interactively. Keep the PC on mains power and suspend BitLocker first."
                    : pack ? "Every driver for this model in one archive (large)." : ""
            };
            if (category == DriverCategory.Driver && !pack)
            {
                var (vendor, cls) = Hint(cat1, cat2, name);
                offer.VendorIdHint = vendor;
                offer.ClassHint = vendor.Length > 0 ? cls : "";
            }
            offers.Add(offer);
        }
        return offers;
    }

    /// <summary>Samsung's categories ("Graphics" / "nVidia Graphics", "Sound" / "Realtek Audio" …) → chip vendor id + device class.</summary>
    internal static (string Vendor, string Class) Hint(string cat1, string cat2, string name)
    {
        var c1 = cat1.Trim().ToUpperInvariant();
        var c2 = (cat2 + " " + name).ToUpperInvariant();
        var cls = c1 switch
        {
            "GRAPHICS" => "Display",
            "SOUND" => "MEDIA",
            "WLAN" => "Net",
            "LAN" => "Net",
            "BLUETOOTH" => "Bluetooth",
            "AI" => "ComputeAccelerator",
            _ => ""
        };
        if (cls.Length == 0) return ("", "");
        if (c2.Contains("NVIDIA")) return ("10DE", cls);
        if (c2.Contains("AMD") || c2.Contains("RADEON")) return ("1002", cls);
        if (c2.Contains("REALTEK")) return (c2.Contains("USB") ? "0BDA" : "10EC", cls);
        if (c2.Contains("INTEL")) return (cls == "Bluetooth" ? "8087" : "8086", cls);
        if (c2.Contains("QUALCOMM")) return ("17CB", cls);
        if (c2.Contains("MEDIATEK")) return (cls == "Bluetooth" ? "0E8D" : "14C3", cls);
        return ("", "");
    }

    /// <summary>The real file type is the VPath query value ("…/BASW-A3852A0E_1063.ZIP"); the URL path is ContentsFile.aspx.</summary>
    internal static string VPathExt(string url)
    {
        var m = VPath().Match(url ?? "");
        return m.Success ? System.IO.Path.GetExtension(Uri.UnescapeDataString(m.Groups[1].Value)).ToLowerInvariant() : "";
    }

    private static JsonElement? Path(JsonElement e, params string[] names)
    {
        foreach (var n in names)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(n, out var next)) return null;
            e = next;
        }
        return e;
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => (v.GetString() ?? "").Trim(),
            JsonValueKind.Number => v.GetRawText(),
            _ => ""
        } : "";

    [GeneratedRegex(@"\bNP\d{3}[A-Z0-9]{2,5}-[A-Z0-9]{3,8}\b", RegexOptions.IgnoreCase)]
    private static partial Regex FullShape();

    [GeneratedRegex(@"(?:\bNP|\b)(\d{3}[A-Z]{2,4})\b", RegexOptions.IgnoreCase)]
    private static partial Regex BareShape();

    [GeneratedRegex(@"[?&]VPath=([^&]+)", RegexOptions.IgnoreCase)]
    private static partial Regex VPath();

    // ------------------------------------------------------------------ self-test
    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck()
    {
        var sites = ParseSites(SamsungFixtures.SiteList);
        yield return ("site list", sites.Count >= 4 && PickSite(sites, "NP960XGL-XG1UK", "US") == "uk" && PickSite(sites, "", "DE") == "de" && PickSite(sites, "", "ZZ") == "us",
            string.Join(", ", sites.Select(s => s.Country + "=" + s.Site)));
        var kw = ParseKeywords(SamsungFixtures.Keywords);
        yield return ("keywords", kw.SequenceEqual(new[] { "NP960XGL-XG1UK", "NP960XGL-XG2UK", "NP960XGL-XG3UK" }), string.Join(", ", kw));

        var full = FullCode(new SystemIdentity { Model = "960XGL", SystemSku = "SCAI-A5A5-ADLP-PSLP", BaseBoardProduct = "NP960XGL-XG1UK" });
        var bare = BareCode(new SystemIdentity { Model = "960XGL" });
        var bare2 = BareCode(new SystemIdentity { Model = "Galaxy Book4 Ultra", ProductName = "NP960XGL" });
        yield return ("model codes", full == "NP960XGL-XG1UK" && bare == "960XGL" && bare2 == "960XGL" && BareCode(new SystemIdentity { Model = "Default string" }).Length == 0,
            $"full {full}, bare {bare} / {bare2}");

        var (name, files) = ParseModel(SamsungFixtures.Model);
        yield return ("model parse", name == "Galaxy Book4 Ultra" && files.Count == 5 && files[0].Name == "System BIOS" && files[0].ReleaseDate == new DateTime(2026, 4, 21) && files[0].Size == 20529016,
            $"{name}: {files.Count} file(s); first {files.FirstOrDefault()?.Name} {files.FirstOrDefault()?.Version} {files.FirstOrDefault()?.ReleaseDate:yyyy-MM-dd}");
        var offers = BuildOffers(files, new SystemIdentity { OsBuild = 26100 }, true);
        var bios = offers.FirstOrDefault(o => o.Category == DriverCategory.Bios);
        var gfx = offers.FirstOrDefault(o => o.VendorIdHint == "10DE");
        var snd = offers.FirstOrDefault(o => o.ClassHint == "MEDIA");
        yield return ("offers", bios is { InstallKind: DriverInstallKind.Exe, SilentArgs.Length: 0 } && gfx is { ClassHint: "Display", InstallKind: DriverInstallKind.Zip, Version: "32.0.15.5599" }
                                && snd is { VendorIdHint: "10EC" } && offers.All(o => !o.Title.Contains("PE DriverPack", StringComparison.Ordinal))
                                && offers.All(o => o.DownloadUrl.Length == 0 || DriverHttp.IsAllowedHost(o.DownloadUrl, new SamsungSource().AllowedDownloadHosts)),
            string.Join("; ", offers.Select(o => $"{o.Title} {o.Version} {o.InstallKind} [{o.VendorIdHint}/{o.ClassHint}]")));
        yield return ("vpath", VPathExt("https://org.downloadcenter.samsung.com/downloadfile/ContentsFile.aspx?CttFileID=1&VPath=DR/202604/x/BASW-A3852A0E_1063.ZIP") == ".zip", ".ZIP → .zip");
    }
}

/// <summary>Trimmed real answers from Samsung's download-centre API (research samples, 2026-11-11).</summary>
internal static class SamsungFixtures
{
    internal const string SiteList = """
        {"response":{"statusCode":200,"statusMessage":"OK","siteCode":"","resultData":{"siteList":[{"countryCode":"AR","countryName":"ARGENTINA","languageCode":"ES","languageName":"SPANISH","siteCode":"ar"},{"countryCode":"DE","countryName":"GERMANY","languageCode":"DE","languageName":"GERMAN","siteCode":"de"},{"countryCode":"GB","countryName":"UNITED KINGDOM","languageCode":"EN","languageName":"ENGLISH","siteCode":"uk"},{"countryCode":"US","countryName":"UNITED STATES","languageCode":"EN","languageName":"ENGLISH","siteCode":"us"}]}}}
        """;

    // The relatedKeywords answer for 960XGL on the uk site (research notes).
    internal const string Keywords = """
        {"response":{"statusCode":200,"resultData":{"relatedKeywords":["NP960XGL-XG1UK","NP960XGL-XG2UK","NP960XGL-XG3UK"],"common":{"searchCount":"3","noResultYN":"N"}}}}
        """;

    // samples-b\samsung\model_NP960XGL-XG1UK.json: five of the 25 entries, release notes and previous versions removed.
    internal const string Model = """
        {"response":{"statusCode":200,"statusMessage":"OK","siteCode":"uk","resultData":{
         "productContents":{"siteCode":"uk","modelCode":"NP960XGL-XG1UK","modelName":"NP960XGLZ-EXP","displayName":"Galaxy Book4 Ultra","defaultLanguageCode":"ENGLISH","jdm":"false"},
         "downloadContents":{"manuals":[],"driverAndFirmwares":[
          {"name":"System BIOS","version":"10.0.0.0","fileSize":"20529016","releaseDate":"2026-04-20T15:00:00","filePath":"https://org.downloadcenter.samsung.com/downloadfile/ContentsFile.aspx?CttFileID=11397552&CDCttType=DR&ModelType=C&ModelName=&VPath=DR/202604/20260428082219050/BASW-A4257A04_1063.exe","language":"ENGLISH, KOREAN","fileId":11397552,"osCode":"1063","osName":"Windows 11","category1":"622","category2":"656","categoryName1":"BIOS&FW","categoryName2":"BIOS"},
          {"name":"Windows11 PE DriverPack","version":"4.0.0.0","fileSize":"115382978","releaseDate":"2026-02-23T15:00:00","filePath":"https://org.downloadcenter.samsung.com/downloadfile/ContentsFile.aspx?CttFileID=11324722&CDCttType=DR&ModelType=C&ModelName=&VPath=DR/202603/20260316090629995/BASW-A3974A0O_1063.zip","osCode":"1063","osName":"Windows 11","categoryName1":"Windows11 PE DriverPack","categoryName2":"INTEL"},
          {"name":"NVIDIA Graphics Driver","version":"32.0.15.5599","fileSize":"1362598041","releaseDate":"2024-06-26T15:00:00","filePath":"https://org.downloadcenter.samsung.com/downloadfile/ContentsFile.aspx?CttFileID=11352739&CDCttType=DR&ModelType=C&ModelName=&VPath=DR/202604/20260401082908264/BASW-A2330A1O_1063.ZIP","osCode":"1063","osName":"Windows 11","categoryName1":"Graphics","categoryName2":"nVidia Graphics"},
          {"name":"Sound Driver","version":"6.0.9646.1","fileSize":"437325615","releaseDate":"2025-09-07T15:00:00","filePath":"https://org.downloadcenter.samsung.com/downloadfile/ContentsFile.aspx?CttFileID=11352744&CDCttType=DR&ModelType=C&ModelName=&VPath=DR/202604/20260401082908264/BASW-A3690A7N_1063.ZIP","osCode":"1063","osName":"Windows 11","categoryName1":"Sound","categoryName2":"Realtek Audio"},
          {"name":"Chipset Driver","version":"10.1.19627.8423","fileSize":"4289185","releaseDate":"2023-10-29T15:00:00","filePath":"https://org.downloadcenter.samsung.com/downloadfile/ContentsFile.aspx?CttFileID=11352749&CDCttType=DR&ModelType=C&ModelName=&VPath=DR/202604/20260401082908264/BASW-A3842A06_1063.ZIP","osCode":"1063","osName":"Windows 11","categoryName1":"Chipset","categoryName2":"Intel Chipset Driver"}],
         "tools":[]}}}}
        """;
}
