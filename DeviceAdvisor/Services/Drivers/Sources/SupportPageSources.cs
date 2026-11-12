using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers.Sources;

// =====================================================================================================================
// Makers whose driver sites cannot be read by a program (research 2026-11-11): MSI, Acer and Gigabyte sit behind
// Akamai bot protection (403 or a tarpit for anything that is not a real browser), ASRock behind an Imperva CAPTCHA,
// Realtek's downloads behind a licence click and a CAPTCHA, Dynabook and Razer have no lookup at all, and Apple's
// Boot Camp packages are frozen (newest 2022) and need xar/cpio/dmg unpacking. Driver Finder does not try to get
// around any of that: each source here returns one Manual offer that opens the maker's official page, deep-linked to
// the model where the maker has a stable URL pattern. Windows Update and the Microsoft Update Catalog source supply
// the automatic matches for these PCs.
// =====================================================================================================================

/// <summary>Shared plumbing for the support-page sources: no network, one Manual offer.</summary>
public abstract class SupportPageSourceBase : IDriverSource
{
    public abstract string Key { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }
    public virtual int Priority => 40;
    public abstract IReadOnlyList<string> AllowedDownloadHosts { get; }

    public abstract string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices);

    /// <summary>The page to open, its title, and the sentence for the Sources tab.</summary>
    internal abstract (string Url, string Title, string Message) Page(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices);

    public Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (url, title, message) = Page(context.Identity, context.Devices);
        var offer = new DriverOffer
        {
            SourceKey = Key,
            SourceName = Name,
            Title = title,
            Description = message,
            Category = DriverCategory.Other,
            InstallKind = DriverInstallKind.Manual,
            InfoUrl = url,
            Importance = DriverImportance.Optional,
            Notes = "Opens the maker's official page in your browser. Driver Finder does not download from this site."
        };
        Log.Info("app-drivers", $"{Name}: support page {url}");
        return Task.FromResult(new DriverSourceResult
        {
            SourceKey = Key,
            SourceName = Name,
            Ok = true,
            Message = message,
            Offers = new List<DriverOffer> { offer },
            Endpoint = url
        });
    }

    internal static string Blocked(string maker, string what, string model) =>
        $"{maker}'s site {what}, so Driver Finder opens {maker}'s official support page" + (model.Length > 0 ? " for " + model : "") +
        " instead. Windows Update and the Microsoft Update Catalog provide the automatic matches for this PC.";

    internal static string Esc(string s) => Uri.EscapeDataString(s.Trim());
}

/// <summary>MSI laptops and motherboards (www.msi.com answers non-browser clients with 403).</summary>
public sealed partial class MsiSupportSource : SupportPageSourceBase
{
    public override string Key => "msi";
    public override string Name => "MSI";
    public override string Description => "Opens MSI's support page for this laptop or motherboard. MSI's site blocks automated lookups, so nothing is read from it.";
    public override IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "download.msi.com", "download-2.msi.com" };

    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck() => SupportPageChecks.For("msi");

    public override string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices) =>
        identity.Vendor == OemVendor.Msi || identity.BoardVendor == OemVendor.Msi ? null : "Not an MSI PC or motherboard";

    internal override (string Url, string Title, string Message) Page(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        var name = ModelName(identity);
        var url = SearchUrl(name);
        return (url, "MSI support page" + (name.Length > 0 ? " for " + name : ""), Blocked("MSI", "blocks automated lookups", name));
    }

    /// <summary>"PRO B850M-VC EVO WIFI6E (MS-7E71)" → "PRO B850M-VC EVO WIFI6E"; laptops use the marketing model.</summary>
    internal static string ModelName(SystemIdentity id)
    {
        var board = BoardCode().Replace(id.BaseBoardProduct ?? "", "").Trim();
        var useBoard = id.IsCustomBuild || id.Vendor != OemVendor.Msi || SourceKit.IsPlaceholder(id.Model) || id.Model.StartsWith("MS-", StringComparison.OrdinalIgnoreCase);
        var name = useBoard ? board : id.Model.Trim();
        if (name.Length == 0 || SourceKit.IsPlaceholder(name)) name = useBoard ? id.Model.Trim() : board;
        return SourceKit.IsPlaceholder(name) ? "" : name;
    }

    /// <summary>
    /// MSI's own search page. Support pages are /Motherboard/&lt;slug&gt;/support, but the slug does not follow from the
    /// WMI name reliably (this test PC's EVO board 404s), so the search page is the stable deep link.
    /// </summary>
    internal static string SearchUrl(string name) =>
        name.Length == 0 ? "https://www.msi.com/support/download" : "https://www.msi.com/search/" + Esc(name);

    [GeneratedRegex(@"\s*\(MS-[0-9A-Z]{4}\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex BoardCode();
}

/// <summary>Acer (the driver lookup only answers inside a real browser session; plain clients hang).</summary>
public sealed partial class AcerSupportSource : SupportPageSourceBase
{
    public override string Key => "acer";
    public override string Name => "Acer";
    public override string Description => "Opens Acer's support page for this model. Acer's site does not answer automated lookups, so nothing is read from it.";
    public override IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "global-download.acer.com" };

    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck() => SupportPageChecks.For("acer");

    public override string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices) =>
        identity.Vendor == OemVendor.Acer ? null : "Not an Acer PC";

    internal override (string Url, string Title, string Message) Page(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        var model = ModelCode(identity.Model);
        if (model.Length == 0) model = ModelCode(identity.ProductName);
        return (SupportUrl(model), "Acer support page" + (model.Length > 0 ? " for " + model : ""),
            Blocked("Acer", "does not answer automated lookups (they hang)", model.Length > 0 ? model : identity.Model.Trim()));
    }

    /// <summary>"Aspire A515-58M" → "A515-58M": the model number without the series word.</summary>
    internal static string ModelCode(string model)
    {
        var m = AcerCode().Match(model ?? "");
        return m.Success ? m.Value.ToUpperInvariant() : "";
    }

    internal static string SupportUrl(string model) =>
        model.Length == 0 ? "https://www.acer.com/us-en/support/drivers-and-manuals" : "https://www.acer.com/us-en/support/product-support/" + Esc(model);

    [GeneratedRegex(@"\b[A-Z]{1,4}\d{1,4}[A-Z]?-\d{2,3}[A-Z0-9]*\b", RegexOptions.IgnoreCase)]
    private static partial Regex AcerCode();
}

/// <summary>Gigabyte and AORUS boards and laptops (403 for non-browser clients; data only in the rendered page).</summary>
public sealed class GigabyteSupportSource : SupportPageSourceBase
{
    public override string Key => "gigabyte";
    public override string Name => "Gigabyte";
    public override string Description => "Opens Gigabyte's support search for this motherboard or laptop. Gigabyte's site blocks automated lookups, so nothing is read from it.";
    public override IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "download.gigabyte.com" };

    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck() => SupportPageChecks.For("gigabyte");

    public override string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices) =>
        identity.Vendor == OemVendor.Gigabyte || identity.BoardVendor == OemVendor.Gigabyte ? null : "Not a Gigabyte PC or motherboard";

    internal override (string Url, string Title, string Message) Page(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        var name = identity.Vendor == OemVendor.Gigabyte && !identity.IsCustomBuild && !SourceKit.IsPlaceholder(identity.Model)
            ? identity.Model.Trim()
            : identity.BaseBoardProduct.Trim();
        if (SourceKit.IsPlaceholder(name)) name = "";
        return (SearchUrl(name), "Gigabyte support page" + (name.Length > 0 ? " for " + name : ""), Blocked("Gigabyte", "blocks automated lookups", name));
    }

    /// <summary>Support pages need a board-revision suffix the PC does not report, so the search page is the deep link.</summary>
    internal static string SearchUrl(string name) =>
        name.Length == 0 ? "https://www.gigabyte.com/Support" : "https://www.gigabyte.com/Search?kw=" + Esc(name);
}

/// <summary>ASRock motherboards (Imperva CAPTCHA in front of the site).</summary>
public sealed class AsRockSupportSource : SupportPageSourceBase
{
    public override string Key => "asrock";
    public override string Name => "ASRock";
    public override string Description => "Opens ASRock's download page for this motherboard. ASRock's site puts a CAPTCHA in front of automated visitors, so nothing is read from it.";

    public override IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "www.asrock.com" };

    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck() => SupportPageChecks.For("asrock");

    public override string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices) =>
        identity.Vendor == OemVendor.AsRock || identity.BoardVendor == OemVendor.AsRock ? null : "Not an ASRock PC or motherboard";

    internal override (string Url, string Title, string Message) Page(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        var board = SourceKit.IsPlaceholder(identity.BaseBoardProduct) ? "" : identity.BaseBoardProduct.Trim();
        var platform = Platform(devices);
        return (BoardUrl(board, platform), "ASRock support page" + (board.Length > 0 ? " for " + board : ""),
            Blocked("ASRock", "shows a CAPTCHA to automated visitors", board));
    }

    /// <summary>ASRock files boards under /mb/AMD/ or /mb/Intel/: AMD when an AMD (VEN_1022) PCI device is present, Intel when an Intel one is.</summary>
    internal static string Platform(IReadOnlyList<DeviceRecord> devices)
    {
        bool Has(string ven) => devices.Any(d => d.IsPresent && d.Bus == DeviceBus.Pci && string.Equals(d.VendorId, ven, StringComparison.OrdinalIgnoreCase));
        return Has("1022") ? "AMD" : Has("8086") ? "Intel" : "";
    }

    internal static string BoardUrl(string board, string platform) =>
        board.Length == 0 || platform.Length == 0
            ? "https://www.asrock.com/support/index.asp?cat=Drivers"
            : $"https://www.asrock.com/mb/{platform}/{Uri.EscapeDataString(board).Replace("+", "%20")}/index.asp#Download";
}

/// <summary>Dynabook (formerly Toshiba PCs): no lookup that works without a person typing into the page.</summary>
public sealed class DynabookSupportSource : SupportPageSourceBase
{
    public override string Key => "dynabook";
    public override string Name => "Dynabook";
    public override string Description => "Opens Dynabook's driver search. Its search only works when a person types the part number, so Driver Finder shows the number to enter.";

    public override IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "support.dynabook.com" };

    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck() => SupportPageChecks.For("dynabook");

    public override string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices) =>
        identity.Vendor == OemVendor.Dynabook ? null : "Not a Dynabook or Toshiba PC";

    internal override (string Url, string Title, string Message) Page(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        var part = SourceKit.IsPlaceholder(identity.SystemSku) ? "" : identity.SystemSku.Trim();
        var model = identity.Model.Trim();
        var message = "Dynabook's driver search needs a person to enter the model or part number, so Driver Finder opens the official page instead" +
                      (part.Length > 0 ? $"; enter the part number {part}" : model.Length > 0 ? $"; enter the model {model}" : "") +
                      ". Windows Update and the Microsoft Update Catalog provide the automatic matches for this PC.";
        return (DriversUrl, "Dynabook driver search" + (model.Length > 0 ? " for " + model : ""), message);
    }

    internal const string DriversUrl = "https://support.dynabook.com/drivers";
}

/// <summary>Razer Blade laptops: support is a knowledge base, one article per model, no API.</summary>
public sealed partial class RazerSupportSource : SupportPageSourceBase
{
    public override string Key => "razer";
    public override string Name => "Razer";
    public override string Description => "Opens Razer's support articles for this Blade's part number (BIOS and firmware updaters). Razer has no driver lookup to read.";

    public override IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "mysupport.razer.com" };

    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck() => SupportPageChecks.For("razer");

    public override string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices) =>
        identity.Vendor == OemVendor.Razer ? null : "Not a Razer PC";

    internal override (string Url, string Title, string Message) Page(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        var part = PartNumber(identity);
        var message = "Razer publishes drivers and firmware as support articles with no lookup a program can read, so Driver Finder opens Razer's support search" +
                      (part.Length > 0 ? " for " + part : "") + " instead. Windows Update, the Microsoft Update Catalog, NVIDIA and Intel provide the automatic matches.";
        return (SearchUrl(part), "Razer support articles" + (part.Length > 0 ? " for " + part : ""), message);
    }

    /// <summary>The RZ09-xxxx part number from Model, SKU or board product, whichever carries it.</summary>
    internal static string PartNumber(SystemIdentity id)
    {
        foreach (var s in new[] { id.SystemSku, id.Model, id.BaseBoardProduct, id.ProductName })
        {
            var m = RazerPart().Match(s ?? "");
            if (m.Success) return m.Value.ToUpperInvariant();
        }
        return "";
    }

    internal static string SearchUrl(string part) =>
        part.Length == 0 ? "https://mysupport.razer.com/app/answers/list" : "https://mysupport.razer.com/app/answers/list/kw/" + Esc(part);

    [GeneratedRegex(@"RZ09-\d{4}[0-9A-Z]*", RegexOptions.IgnoreCase)]
    private static partial Regex RazerPart();
}

/// <summary>Realtek LAN and audio: realtek.com lists drivers but each download sits behind a licence click and a CAPTCHA.</summary>
public sealed class RealtekSupportSource : SupportPageSourceBase
{
    public override string Key => "realtek";
    public override string Name => "Realtek";
    public override string Description => "Opens Realtek's download list for the Realtek network or audio chip in this PC. Its downloads need a licence click and a CAPTCHA, so nothing is downloaded from it.";

    internal const string LanList = "https://www.realtek.com/Download/List?cate_id=584";
    internal const string AudioList = "https://www.realtek.com/Download/List?cate_id=593";

    public override IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "www.realtek.com" };

    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck() => SupportPageChecks.For("realtek");

    public override string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices) =>
        RealtekDevices(devices).Any() ? null : "No Realtek (VEN_10EC) device in this PC";

    private static IEnumerable<DeviceRecord> RealtekDevices(IReadOnlyList<DeviceRecord> devices) =>
        devices.Where(d => d.IsPresent && !d.IsSystemPlumbing && string.Equals(d.VendorId, "10EC", StringComparison.OrdinalIgnoreCase));

    internal override (string Url, string Title, string Message) Page(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        var lan = RealtekDevices(devices).FirstOrDefault(d => DriverMatcher.ClassMatches(d.Class, "Net"));
        var chip = lan ?? RealtekDevices(devices).First();
        var isLan = lan is not null;
        var url = isLan ? LanList : AudioList;
        var message = "Realtek's downloads need a licence click and a CAPTCHA, so Driver Finder opens Realtek's official " + (isLan ? "network" : "audio") +
                      " driver list instead. " + (isLan
                          ? "Windows Update, the Microsoft Update Catalog and the PC or board maker provide the automatic matches."
                          : "Realtek audio drivers are customised per PC maker; use the one from the PC or board maker or Windows Update rather than Realtek's generic package.");
        return (url, "Realtek " + (isLan ? "network" : "audio") + " drivers page (" + chip.Name + ")", message);
    }
}

/// <summary>Apple Boot Camp (Intel Macs running Windows): Apple's packages are frozen; open Apple's article instead.</summary>
public sealed class AppleBootCampSource : SupportPageSourceBase
{
    public override string Key => "apple";
    public override string Name => "Apple Boot Camp";
    public override string Description => "Opens Apple's Boot Camp support article. Apple stopped updating Boot Camp in 2022, so there is no live driver feed to compare with.";

    internal const string ArticleUrl = "https://support.apple.com/en-us/102465";

    // Where Apple's Boot Camp packages live (verified 2026-11-11); this source itself only opens the article.
    public override IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "swcdn.apple.com" };

    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck() => SupportPageChecks.For("apple");

    public override string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices) =>
        identity.Vendor == OemVendor.Apple ? null : "Not a Mac running Windows";

    internal override (string Url, string Title, string Message) Page(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        var model = identity.Model.Trim();
        return (ArticleUrl, "Apple Boot Camp support software" + (model.Length > 0 ? " for " + model : ""),
            "Apple's Boot Camp packages were last updated in 2022 and need Apple's Boot Camp Assistant (or a manual unpack) to install, so Driver Finder opens Apple's official article instead. " +
            "Windows Update and the Microsoft Update Catalog provide the automatic matches for this Mac.");
    }
}

/// <summary>Offline checks for the support-page URL builders; each source's SelfCheck() returns the ones named after its key.</summary>
internal static class SupportPageChecks
{
    internal static IEnumerable<(string Check, bool Ok, string Detail)> For(string key) =>
        All().Where(c => c.Check.StartsWith(key + " ", StringComparison.Ordinal));

    private static IEnumerable<(string Check, bool Ok, string Detail)> All()
    {
        var msiBoard = new SystemIdentity
        {
            Vendor = OemVendor.Msi, BoardVendor = OemVendor.Msi, RawManufacturer = "Micro-Star International Co., Ltd.", Model = "MS-7E71",
            BaseBoardProduct = "PRO B850M-VC EVO WIFI6E (MS-7E71)"
        };
        var msiName = MsiSupportSource.ModelName(msiBoard);
        var msiUrl = MsiSupportSource.SearchUrl(msiName);
        yield return ("msi board url", msiName == "PRO B850M-VC EVO WIFI6E" && msiUrl == "https://www.msi.com/search/PRO%20B850M-VC%20EVO%20WIFI6E", $"{msiName} → {msiUrl}");

        var msiLaptop = new SystemIdentity { Vendor = OemVendor.Msi, Model = "Katana 15 B13VFK", BaseBoardProduct = "MS-1585" };
        yield return ("msi laptop name", MsiSupportSource.ModelName(msiLaptop) == "Katana 15 B13VFK", MsiSupportSource.ModelName(msiLaptop));

        var acer = AcerSupportSource.ModelCode("Aspire A515-58M");
        yield return ("acer model code", acer == "A515-58M" && AcerSupportSource.SupportUrl(acer) == "https://www.acer.com/us-en/support/product-support/A515-58M",
            "Aspire A515-58M → " + acer + " → " + AcerSupportSource.SupportUrl(acer));
        yield return ("acer no code", AcerSupportSource.SupportUrl(AcerSupportSource.ModelCode("Default string")) == "https://www.acer.com/us-en/support/drivers-and-manuals",
            AcerSupportSource.SupportUrl(""));

        var gb = GigabyteSupportSource.SearchUrl("B650 AORUS ELITE AX");
        yield return ("gigabyte url", gb == "https://www.gigabyte.com/Search?kw=B650%20AORUS%20ELITE%20AX", gb);

        var amdBoard = new List<DeviceRecord> { new() { VendorId = "1022", Bus = DeviceBus.Pci, IsPresent = true } };
        var asr = AsRockSupportSource.BoardUrl("B650M Pro RS", AsRockSupportSource.Platform(amdBoard));
        yield return ("asrock url", asr == "https://www.asrock.com/mb/AMD/B650M%20Pro%20RS/index.asp#Download", asr);

        var razer = RazerSupportSource.PartNumber(new SystemIdentity { Vendor = OemVendor.Razer, Model = "Blade 16 - RZ09-0510", SystemSku = "To be filled by O.E.M." });
        yield return ("razer part", razer == "RZ09-0510" && RazerSupportSource.SearchUrl(razer) == "https://mysupport.razer.com/app/answers/list/kw/RZ09-0510",
            razer + " → " + RazerSupportSource.SearchUrl(razer));

        var realtek = new RealtekSupportSource();
        var dev = new List<DeviceRecord> { new() { Name = "Realtek PCIe GbE Family Controller", VendorId = "10EC", Class = "Net", IsPresent = true } };
        var page = realtek.Page(new SystemIdentity(), dev);
        yield return ("realtek lan page", page.Url == RealtekSupportSource.LanList && realtek.NotApplicableReason(new SystemIdentity(), dev) is null, page.Title);
        yield return ("realtek not present", realtek.NotApplicableReason(new SystemIdentity(), new List<DeviceRecord>()) is not null, "no VEN_10EC device → not applicable");

        foreach (var s in new SupportPageSourceBase[] { new MsiSupportSource(), new AcerSupportSource(), new GigabyteSupportSource(), new AsRockSupportSource(), new DynabookSupportSource(), new RazerSupportSource(), realtek, new AppleBootCampSource() })
        {
            var url = s.Page(new SystemIdentity { Model = "Test 1", BaseBoardProduct = "Board 1" }, dev).Url;
            yield return ($"{s.Key} https", url.StartsWith("https://", StringComparison.Ordinal) && Uri.IsWellFormedUriString(url, UriKind.Absolute), url);
        }
    }
}

/// <summary>Small helpers shared by the component-vendor and OEM sources in this folder (text, sizes, hashes, id patterns).</summary>
internal static partial class SourceKit
{
    private static readonly string[] Placeholders =
    {
        "to be filled by o.e.m.", "default string", "system product name", "system manufacturer", "not applicable", "none", "o.e.m.", "oem", "base board product name"
    };

    public static bool IsPlaceholder(string? s)
    {
        var t = (s ?? "").Trim();
        return t.Length == 0 || Placeholders.Contains(t.ToLowerInvariant());
    }

    /// <summary>"PCI\VEN_8086&amp;DEV_5690" → "VEN_8086&amp;DEV_5690".</summary>
    public static string StripBus(string id)
    {
        var i = id.IndexOf('\\');
        return i >= 0 ? id[(i + 1)..] : id;
    }

    /// <summary>Case-insensitive match with '*' (any run) and '?' (one character), as Intel's detection values use them.</summary>
    public static bool Glob(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])))
            {
                p++;
                t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    /// <summary>"1.04 GB", "956 MB", "396.04 KB", "1178.6 MB" → bytes (approximate, 1024-based); 0 when unreadable.</summary>
    public static long ParseSize(string? text)
    {
        var m = SizeText().Match(text ?? "");
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return 0;
        var mult = m.Groups[2].Value.ToUpperInvariant() switch
        {
            "KB" => 1024d,
            "MB" => 1024d * 1024,
            "GB" => 1024d * 1024 * 1024,
            "TB" => 1024d * 1024 * 1024 * 1024,
            _ => 1d
        };
        return (long)Math.Round(n * mult);
    }

    /// <summary>Base64 digest (Microsoft Update Catalog) → upper-case hex; empty when not base64.</summary>
    public static string HexFromBase64(string? b64)
    {
        if (string.IsNullOrWhiteSpace(b64)) return "";
        try
        {
            return Convert.ToHexString(Convert.FromBase64String(b64.Trim()));
        }
        catch (FormatException)
        {
            return "";
        }
    }

    /// <summary>HTML fragment → plain text on one line.</summary>
    public static string Text(string? html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var s = Tags().Replace(html, " ");
        s = WebUtility.HtmlDecode(s);
        return Spaces().Replace(s, " ").Trim();
    }

    /// <summary>Drops ® ™ * and doubled spaces from vendor product names.</summary>
    public static string CleanName(string? s) =>
        Spaces().Replace((s ?? "").Replace("®", "").Replace("™", "").Replace("*", "").Replace(" ", " "), " ").Trim();

    /// <summary>Removes a cached answer that turned out to be unusable, so the next scan asks again instead of reusing it for the TTL.</summary>
    public static void Invalidate(string cacheName)
    {
        try
        {
            var path = Path.Combine(DriverHttp.CacheDir, DriverHttp.SafeName(cacheName));
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A small text cache for answers that come from a POST (GetCachedStringAsync only does GET).</summary>
    public static string? ReadCache(string cacheName, TimeSpan ttl)
    {
        try
        {
            var path = Path.Combine(DriverHttp.CacheDir, DriverHttp.SafeName(cacheName));
            if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < ttl) return File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    public static void WriteCache(string cacheName, string text)
    {
        try
        {
            Directory.CreateDirectory(DriverHttp.CacheDir);
            var path = Path.Combine(DriverHttp.CacheDir, DriverHttp.SafeName(cacheName));
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text, Encoding.UTF8);
            File.Move(tmp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Escapes characters a vendor left raw in a URL (ASUS puts "?model=PRIME B650-PLUS" with a space).</summary>
    public static string FixUrl(string? url)
    {
        var u = (url ?? "").Trim();
        return u.Replace(" ", "%20");
    }

    /// <summary>
    /// The device ids a catalog id answers to: equal ids, or a catalog id that is a leading run of '&amp;'-separated
    /// parts of the device id ("PCI\VEN_10EC&amp;DEV_8125" covers "PCI\VEN_10EC&amp;DEV_8125&amp;SUBSYS_…&amp;REV_05").
    /// A catalog id needs at least two parts (vendor and device) before it may match as a prefix.
    /// </summary>
    public static bool IdCovers(string catalogId, string deviceId)
    {
        if (string.Equals(catalogId, deviceId, StringComparison.OrdinalIgnoreCase)) return true;
        if (catalogId.IndexOf('&') < 0) return false;
        return deviceId.Length > catalogId.Length && deviceId[catalogId.Length] == '&' &&
               deviceId.StartsWith(catalogId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Date text in an exact format, invariant culture; null when it does not parse.</summary>
    public static DateTime? Date(string? text, params string[] formats)
    {
        var t = (text ?? "").Trim();
        foreach (var f in formats)
            if (DateTime.TryParseExact(t, f, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d)) return d.Date;
        return null;
    }

    public static DriverSourceResult Ok(IDriverSource s, string message, List<DriverOffer> offers, string endpoint) => new()
    {
        SourceKey = s.Key,
        SourceName = s.Name,
        Ok = true,
        Message = message,
        Offers = offers,
        Endpoint = endpoint
    };

    /// <summary>Keeps offers with no download or an allowed HTTPS download; returns how many were dropped.</summary>
    public static int KeepAllowed(List<DriverOffer> offers, IReadOnlyList<string> hosts)
    {
        var before = offers.Count;
        offers.RemoveAll(o => o.DownloadUrl.Length > 0 && !DriverHttp.IsAllowedHost(o.DownloadUrl, hosts));
        var dropped = before - offers.Count;
        if (dropped > 0) Log.Warn("app-drivers", $"{dropped} offer(s) dropped: download host not on the allowed list");
        return dropped;
    }

    /// <summary>Is <paramref name="ex"/> an ordinary failure to report (as opposed to cancellation)?</summary>
    public static bool IsOrdinary(Exception ex) =>
        ex is System.Net.Http.HttpRequestException or IOException or System.Text.Json.JsonException or InvalidDataException or FormatException
            or InvalidOperationException or UriFormatException or TimeoutException;

    [GeneratedRegex(@"([\d.,]+)\s*(KB|MB|GB|TB|bytes|B)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SizeText();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
