using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers.Sources;

/// <summary>
/// ASUS and ROG laptops, ASUS motherboards: the support API behind asus.com and MyASUS (verified 2026-11-11, no key):
///   GET https://www.asus.com/support/api/product.asmx/GetPDOS?website=global&amp;model=&lt;MODEL&gt;&amp;cpu=          → OS ids (52 = Win11 64, 45 = Win10 64)
///   GET https://www.asus.com/support/api/product.asmx/GetPDDrivers?website=global&amp;model=&lt;MODEL&gt;&amp;cpu=&lt;CPU&gt;&amp;osid=52
///   GET https://rog.asus.com/support/webapi/product/GetPDDrivers?…   (ROG laptops, when the asmx host says FAIL)
///   GET https://www.asus.com/support/api/product.asmx/GetPDBIOS?website=global&amp;model=&lt;MODEL&gt;&amp;cpu=&lt;CPU&gt;
/// Laptops: model = cpu = the model code ("G614JV", the token after the last '_' of Win32_ComputerSystem.Model, or the
/// board product), retried with an empty cpu. Boards: model = Win32_BaseBoard.Product verbatim, cpu empty.
/// Files carry sha256, hardware id lists (laptops) and "file%%silent args" in ExeModule. Answers are large (up to
/// 5.6 MB), so they are cached.
/// </summary>
public sealed partial class AsusSource : IDriverSource
{
    internal const string Asmx = "https://www.asus.com/support/api/product.asmx/";
    internal const string RogApi = "https://rog.asus.com/support/webapi/product/";

    public string Key => "asus";
    public string Name => "ASUS";

    public string Description =>
        "ASUS's support catalog for this laptop or ASUS motherboard (the list MyASUS and asus.com show): drivers, BIOS, firmware and utilities, matched by hardware id where ASUS lists them.";

    public int Priority => 20;

    public IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "dlcdnets.asus.com", "dlcdn.asus.com", "dlcdnrog.asus.com" };

    public string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices)
    {
        if (identity.Vendor != OemVendor.Asus && identity.BoardVendor != OemVendor.Asus) return "Not an ASUS PC or motherboard";
        return Candidates(identity).Count == 0 ? "This ASUS PC reports no model code (Model \"" + identity.Model.Trim() + "\", board \"" + identity.BaseBoardProduct.Trim() + "\")" : null;
    }

    internal sealed record Candidate(string Model, string Cpu, bool Laptop);

    /// <summary>The model / cpu pairs to try, most likely first.</summary>
    internal static List<Candidate> Candidates(SystemIdentity id)
    {
        var list = new List<Candidate>();
        void Add(string model, string cpu, bool laptop)
        {
            model = model.Trim();
            if (model.Length == 0 || SourceKit.IsPlaceholder(model)) return;
            if (!list.Any(c => string.Equals(c.Model, model, StringComparison.OrdinalIgnoreCase) && string.Equals(c.Cpu, cpu, StringComparison.OrdinalIgnoreCase)))
                list.Add(new Candidate(model, cpu.Trim(), laptop));
        }
        var asusSystem = id.Vendor == OemVendor.Asus && !id.IsCustomBuild;
        if (asusSystem)
        {
            var code = LaptopCode(id);
            if (code.Length > 0)
            {
                Add(code, code, true);
                Add(code, "", true);
            }
        }
        if (id.BoardVendor == OemVendor.Asus && (!asusSystem || list.Count == 0))
            Add(id.BaseBoardProduct, "", false);
        return list;
    }

    /// <summary>"ROG Strix G614JV_G614JV" → "G614JV"; else a code-shaped board product; else the last word of Model.</summary>
    internal static string LaptopCode(SystemIdentity id)
    {
        var model = id.Model.Trim();
        var us = model.LastIndexOf('_');
        if (us >= 0 && us < model.Length - 1 && CodeShape().IsMatch(model[(us + 1)..])) return model[(us + 1)..].ToUpperInvariant();
        var board = id.BaseBoardProduct.Trim();
        if (CodeShape().IsMatch(board)) return board.ToUpperInvariant();
        var last = model.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        return CodeShape().IsMatch(last) ? last.ToUpperInvariant() : "";
    }

    internal static string Url(string baseUrl, string method, string model, string cpu, string? osid = null) =>
        $"{baseUrl}{method}?website=global&model={Uri.EscapeDataString(model)}&cpu={Uri.EscapeDataString(cpu)}" + (osid is null ? "" : "&osid=" + osid);

    public async Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct)
    {
        var identity = context.Identity;
        var candidates = Candidates(identity);
        var tried = new List<string>();
        var endpoint = candidates.Count > 0 ? Url(Asmx, "GetPDDrivers", candidates[0].Model, candidates[0].Cpu, "52") : Asmx;
        Exception? lastError = null;

        foreach (var c in candidates)
        {
            ct.ThrowIfCancellationRequested();
            context.Progress?.Report($"Asking ASUS about {c.Model}…");
            try
            {
                // OS id: from GetPDOS when it answers, else the documented 52 / 45.
                var osid = identity.IsWindows11 ? "52" : "45";
                var osJson = await Get(Url(Asmx, "GetPDOS", c.Model, ""), $"asus-os-{c.Model}", context, ct).ConfigureAwait(false);
                if (PickOsId(osJson, identity) is { } fromApi) osid = fromApi;

                endpoint = Url(Asmx, "GetPDDrivers", c.Model, c.Cpu, osid);
                var drv = await Get(endpoint, $"asus-drv-{c.Model}-{c.Cpu}-{osid}", context, ct).ConfigureAwait(false);
                var files = ParseFiles(drv, out var status);
                if (files.Count == 0 && c.Laptop)
                {
                    endpoint = Url(RogApi, "GetPDDrivers", c.Model, c.Model, osid);
                    drv = await Get(endpoint, $"asus-rog-drv-{c.Model}-{osid}", context, ct).ConfigureAwait(false);
                    files = ParseFiles(drv, out status);
                }
                tried.Add($"{c.Model}{(c.Cpu.Length > 0 ? "/" + c.Cpu : "")}: {status}");
                if (files.Count == 0) continue;

                var biosJson = await Get(Url(Asmx, "GetPDBIOS", c.Model, c.Cpu), $"asus-bios-{c.Model}-{c.Cpu}", context, ct).ConfigureAwait(false);
                var bios = ParseFiles(biosJson, out _);

                var offers = BuildOffers(files, bios, identity, context.Devices, c.Model, context.IncludeOptional);
                SourceKit.KeepAllowed(offers, AllowedDownloadHosts);
                var paired = offers.Count(o => o.HardwareIds.Count > 0);
                var text = $"{offers.Count} package(s) for {c.Model} from {files.Count} driver file(s)" + (bios.Count > 0 ? $" and {bios.Count} BIOS/firmware file(s)" : "") +
                           (paired > 0 ? $"; {paired} matched to devices by hardware id" : "");
                Log.Info("app-drivers", "ASUS: " + text);
                return SourceKit.Ok(this, text, offers, endpoint);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (SourceKit.IsOrdinary(ex))
            {
                lastError = ex;
                tried.Add($"{c.Model}: {ex.Message}");
                Log.Warn("app-drivers", $"ASUS lookup for {c.Model} failed: {ex.Message}");
            }
        }
        if (lastError is not null && tried.All(t => !t.EndsWith("FAIL", StringComparison.Ordinal)))
            return DriverSourceResult.Failed(this, "ASUS's support API did not answer: " + lastError.Message, endpoint);
        var why = "ASUS's support catalog does not know this model (" + string.Join("; ", tried) + ")";
        var page = new DriverOffer
        {
            SourceKey = Key, SourceName = Name, Title = "ASUS support page" + (candidates.Count > 0 ? " for " + candidates[0].Model : ""),
            Description = why + ". Open ASUS's support site to look it up by name or serial number.", Category = DriverCategory.Other,
            InstallKind = DriverInstallKind.Manual, InfoUrl = SupportPage(candidates.Count > 0 ? candidates[0].Model : ""), Importance = DriverImportance.Optional
        };
        return SourceKit.Ok(this, why, new List<DriverOffer> { page }, endpoint);
    }

    private static async Task<string> Get(string url, string cacheName, DriverQueryContext context, CancellationToken ct)
    {
        var name = DriverHttp.SafeName(cacheName.Replace(' ', '_')) + ".json";
        var text = await DriverHttp.GetCachedStringAsync(url, name, context.CatalogTtl, ct).ConfigureAwait(false);
        try
        {
            using var _ = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            SourceKit.Invalidate(name);
            throw;
        }
        return text;
    }

    internal static string SupportPage(string model) =>
        model.Length == 0 ? "https://www.asus.com/support/download-center/" : "https://www.asus.com/supportonly/" + Uri.EscapeDataString(model) + "/helpdesk_download/";

    // ================================================================== parsing
    internal sealed record AsusFile(string Category, string Title, string Version, string Description, DateTime? ReleaseDate, string SizeText,
        bool IsRelease, string DownloadUrl, string ExeModule, bool Reboot, string Sha256, List<string> HardwareIds);

    /// <summary>The OS id for this Windows from a GetPDOS answer ("Windows 11 64-bit" → "52"); null when not listed.</summary>
    internal static string? PickOsId(string json, SystemIdentity id)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("Result", out var r) || r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("Obj", out var obj) || obj.ValueKind != JsonValueKind.Array)
                return null;
            var want = (id.IsWindows11 ? "Windows 11" : "Windows 10") + (id.Is64Bit ? " 64-bit" : " 32-bit");
            foreach (var o in obj.EnumerateArray())
                if (string.Equals(Str(o, "Name"), want, StringComparison.OrdinalIgnoreCase) && Str(o, "Id") is { Length: > 0 } osid) return osid;
        }
        catch (JsonException)
        {
        }
        return null;
    }

    /// <summary>Every file in a GetPDDrivers / GetPDBIOS answer, with its category. Empty (and status "FAIL") for an unknown model.</summary>
    internal static List<AsusFile> ParseFiles(string json, out string status)
    {
        var list = new List<AsusFile>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        status = Str(root, "Status");
        if (status.Length == 0) status = root.TryGetProperty("Message", out _) ? "no such API (" + Fmt.Truncate(Str(root, "Message"), 60) + ")" : "unexpected answer";
        if (!root.TryGetProperty("Result", out var result) || result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("Obj", out var cats) || cats.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var cat in cats.EnumerateArray())
        {
            var category = Str(cat, "Name");
            if (!cat.TryGetProperty("Files", out var files) || files.ValueKind != JsonValueKind.Array) continue;
            foreach (var f in files.EnumerateArray())
            {
                var url = f.TryGetProperty("DownloadUrl", out var du) && du.ValueKind == JsonValueKind.Object ? Str(du, "Global") : "";
                var ids = new List<string>();
                if (f.TryGetProperty("HardwareInfoList", out var hw) && hw.ValueKind == JsonValueKind.Array)
                    foreach (var h in hw.EnumerateArray())
                        if (Str(h, "hardwareid") is { Length: > 0 } hid) ids.Add(hid.ToUpperInvariant());
                list.Add(new AsusFile(category, SourceKit.Text(Str(f, "Title")), Str(f, "Version"), SourceKit.Text(Str(f, "Description")),
                    SourceKit.Date(Str(f, "ReleaseDate"), "yyyy/MM/dd", "yyyy/M/d", "yyyy-MM-dd"), Str(f, "FileSize"), Str(f, "IsRelease") != "0",
                    SourceKit.FixUrl(url), Str(f, "ExeModule"), Str(f, "Reboot") == "1", Str(f, "sha256").ToUpperInvariant(), ids));
            }
        }
        return list;
    }

    // ================================================================== offers
    /// <summary>Turns the driver and BIOS lists into offers: the newest file of each package, paired with devices where ASUS lists hardware ids.</summary>
    internal static List<DriverOffer> BuildOffers(IReadOnlyList<AsusFile> drivers, IReadOnlyList<AsusFile> bios, SystemIdentity identity,
        IReadOnlyList<DeviceRecord> devices, string model, bool includeOptional)
    {
        var present = devices.Where(d => d.IsPresent && !d.IsSystemPlumbing).ToList();
        var offers = new List<DriverOffer>();
        foreach (var f in Newest(drivers).Concat(Newest(bios.Where(b => b.IsRelease).ToList())))
        {
            var offer = Offer(f, identity, present, model, includeOptional);
            if (offer is not null) offers.Add(offer);
        }
        return offers;
    }

    /// <summary>
    /// ASUS lists history newest first. One package = same category + same title with version numbers removed. Board
    /// lists (no hardware ids) rename packages between releases ("Realtek RTL8125 LAN driver" / "Realtek LAN Driver"),
    /// so there a title more than six months behind the same vendor's newest in that category is dropped.
    /// </summary>
    internal static List<AsusFile> Newest(IReadOnlyList<AsusFile> files)
    {
        var heads = files.GroupBy(f => (f.Category.ToUpperInvariant(), TitleKey(f.Title)))
            .Select(g => g.OrderByDescending(f => f.ReleaseDate ?? DateTime.MinValue).First()).ToList();
        return heads.Where(h =>
        {
            if (h.HardwareIds.Count > 0 || h.ReleaseDate is null) return true; // listed ids decide for these
            var vendor = FirstWord(h.Title);
            var newest = heads.Where(o => o.Category == h.Category && o.HardwareIds.Count == 0 && FirstWord(o.Title) == vendor).Max(o => o.ReleaseDate ?? DateTime.MinValue);
            return newest - h.ReleaseDate.Value < TimeSpan.FromDays(180);
        }).ToList();
    }

    private static string TitleKey(string title) =>
        Regex.Replace(VersionInTitle().Replace(title, " "), @"\s+", " ").Trim().ToUpperInvariant();

    private static string FirstWord(string title) => (title.TrimStart('-', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "").ToUpperInvariant();

    private static DriverCategory CategoryOf(string category, string title)
    {
        var c = category + " " + title;
        if (category.Contains("BIOS", StringComparison.OrdinalIgnoreCase) && !category.Contains("Utilit", StringComparison.OrdinalIgnoreCase)) return DriverCategory.Bios;
        if (category.Contains("Firmware", StringComparison.OrdinalIgnoreCase)) return DriverCategory.Firmware;
        if (Regex.IsMatch(c, "Software|Utilit|Armoury|Assistant|MyASUS|Manual", RegexOptions.IgnoreCase)) return DriverCategory.Application;
        return DriverCategory.Driver;
    }

    internal static DriverOffer? Offer(AsusFile f, SystemIdentity identity, IReadOnlyList<DeviceRecord> present, string model, bool includeOptional)
    {
        var store = f.DownloadUrl.Contains("microsoft.com/store", StringComparison.OrdinalIgnoreCase) || f.Version.Contains("MS store", StringComparison.OrdinalIgnoreCase);
        // Microsoft Store entries are companion apps (control panels, consoles), never the driver itself.
        var category = store ? DriverCategory.Application : CategoryOf(f.Category, f.Title);
        if (category == DriverCategory.Application && !includeOptional) return null;
        var title = f.Title.Length > 0 ? f.Title : f.Category;
        var version = Regex.Replace(f.Version.Trim(), @"^[Vv](?=\d)", "");
        if (!Regex.IsMatch(version, @"\d")) version = "";

        // ---- device pairing --------------------------------------------------------------------------------------------
        var matched = new List<(DeviceRecord Device, string Listed)>();
        if (f.HardwareIds.Count > 0)
        {
            var listed = new HashSet<string>(f.HardwareIds, StringComparer.OrdinalIgnoreCase);
            foreach (var d in present)
            {
                var hit = d.HardwareIds.Concat(d.CompatibleIds).Select(id => (id, l: listed.FirstOrDefault(l => SourceKit.IdCovers(l, id)))).FirstOrDefault(x => x.l is not null);
                if (hit.l is not null) matched.Add((d, hit.l));
            }
            // A list of ids none of which is in this PC: the file is for another configuration of the model.
            if (matched.Count == 0 && category is DriverCategory.Driver) return null;
        }

        var ext = Path.GetExtension(SafePath(f.DownloadUrl)).ToLowerInvariant();
        var kind = store ? DriverInstallKind.Manual : ext switch
        {
            ".exe" => DriverInstallKind.Exe,
            ".zip" => DriverInstallKind.Zip,
            ".msi" => DriverInstallKind.Msi,
            ".cab" => DriverInstallKind.Cab,
            _ => DriverInstallKind.Manual
        };
        var args = "";
        var sep = f.ExeModule.IndexOf("%%", StringComparison.Ordinal);
        if (sep >= 0) args = f.ExeModule[(sep + 2)..].Trim();

        var offer = new DriverOffer
        {
            SourceKey = "asus",
            SourceName = "ASUS",
            Title = title,
            Description = Fmt.Truncate(f.Description.Length > 0 ? f.Description : title, 300),
            Category = category,
            Version = version,
            ReleaseDate = f.ReleaseDate,
            DownloadUrl = store ? "" : f.DownloadUrl,
            InfoUrl = store && f.DownloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? f.DownloadUrl : SupportPage(model),
            SizeBytes = SourceKit.ParseSize(f.SizeText),
            Sha256 = Regex.IsMatch(f.Sha256, "^[0-9A-F]{64}$") ? f.Sha256 : "",
            InstallKind = kind,
            SilentArgs = kind == DriverInstallKind.Exe ? args : "",
            RebootRequired = f.Reboot,
            Importance = category == DriverCategory.Application ? DriverImportance.Optional : DriverImportance.Recommended,
            ClassHint = ClassOf(f.Category),
            OsApplies = identity.IsWindows11 ? "Windows 11 64-bit" : "Windows 10 64-bit",
            Notes = store ? "ASUS distributes this through the Microsoft Store." : ""
        };

        if (category == DriverCategory.Bios)
        {
            // SMBIOS shows "G614JV.334" where ASUS lists "334": compare in the SMBIOS form.
            var bv = identity.BiosVersion.Trim();
            var dot = bv.LastIndexOf('.');
            if (dot > 0 && version.Length > 0 && Regex.IsMatch(version, @"^\d+$")) offer.WindowsDriverVersion = bv[..dot] + "." + version;
            // BIOS updates are never run unattended, and EZ Flash / USB Flashback images are not installers at all.
            offer.SilentArgs = "";
            if (kind != DriverInstallKind.Exe)
            {
                offer.InstallKind = DriverInstallKind.Manual;
                offer.Notes = "A BIOS image for ASUS EZ Flash (in the BIOS setup) or USB BIOS Flashback; download it and follow ASUS's instructions.";
            }
            else offer.Notes = "ASUS's BIOS updater runs interactively. Keep the PC on mains power and suspend BitLocker first.";
            offer.ClassHint = "";
            return offer;
        }
        if (category == DriverCategory.Firmware) offer.SilentArgs = "";

        if (matched.Count > 0)
        {
            foreach (var (d, listedId) in matched)
            {
                if (!offer.HardwareIds.Contains(listedId)) offer.HardwareIds.Add(listedId);
                if (d.HardwareIds.Count > 0 && !offer.HardwareIds.Contains(d.HardwareIds[0])) offer.HardwareIds.Add(d.HardwareIds[0]);
                offer.ForInstanceIds.Add(d.InstanceId);
            }
        }
        else if (category == DriverCategory.Driver && version.Length > 0 && LooksLikeDriverVersion(version) && offer.ClassHint.Length > 0)
        {
            // Board lists have no hardware ids: pair by chip vendor + device class when the title names the vendor.
            var vendor = VendorOf(title, offer.ClassHint);
            var chip = vendor == "10EC" && offer.ClassHint == "Net" ? RealtekLanChip(title) : "";
            if (chip.Length > 0)
            {
                // "Realtek RTL8125 LAN driver": only for that chip, so pair exactly or not at all (an RTL8168 must not get it).
                var nics = present.Where(d => string.Equals(d.VendorId, "10EC", StringComparison.OrdinalIgnoreCase) && string.Equals(d.ProductId, chip, StringComparison.OrdinalIgnoreCase)).ToList();
                if (nics.Count == 0) return null;
                foreach (var d in nics)
                {
                    var generic = $@"PCI\VEN_10EC&DEV_{chip}";
                    if (!offer.HardwareIds.Contains(generic)) offer.HardwareIds.Add(generic);
                    if (d.HardwareIds.Count > 0 && !offer.HardwareIds.Contains(d.HardwareIds[0])) offer.HardwareIds.Add(d.HardwareIds[0]);
                    offer.ForInstanceIds.Add(d.InstanceId);
                }
            }
            else
            {
                offer.VendorIdHint = vendor;
                if (vendor.Length == 0) offer.ClassHint = "";
            }
        }
        else offer.ClassHint = "";
        return offer;
    }

    private static string SafePath(string url)
    {
        try
        {
            return new Uri(url).AbsolutePath;
        }
        catch (UriFormatException)
        {
            return "";
        }
    }

    /// <summary>Four numeric parts, the first below 1000 or a Realtek NetAdapterCx "1125.x.y.z": not a date ("2026.04.15").</summary>
    private static bool LooksLikeDriverVersion(string v)
    {
        var p = v.Split('.');
        return p.Length == 4 && p.All(x => x.Length > 0 && x.All(char.IsDigit)) && int.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first) && first is < 1900 or > 2100;
    }

    private static string ClassOf(string category) => category.ToUpperInvariant() switch
    {
        "LAN" or "NETWORKING" or "WIRELESS" => "Net",
        "BLUETOOTH" => "Bluetooth",
        "AUDIO" => "MEDIA",
        "GRAPHICS" or "VGA" or "VGA DRIVERS" => "Display",
        "POINTING DEVICE" => "HIDClass",
        _ => ""
    };

    /// <summary>The PCI device id of the Realtek NIC a board package names ("RTL8125" → 8125; RTL8111 parts enumerate as 8168).</summary>
    internal static string RealtekLanChip(string title)
    {
        var m = Regex.Match(title, @"(?:RTL|RTK[ _]?|\b)(8125|8126|8127|8111|8168)\b", RegexOptions.IgnoreCase);
        return !m.Success ? "" : m.Groups[1].Value == "8111" ? "8168" : m.Groups[1].Value;
    }

    private static string VendorOf(string title, string cls)
    {
        var t = title.ToUpperInvariant();
        if (t.Contains("REALTEK")) return "10EC";
        if (t.Contains("INTEL")) return cls == "Bluetooth" ? "8087" : "8086";
        if (t.Contains("MEDIATEK")) return cls == "Bluetooth" ? "0E8D" : "14C3";
        if (t.Contains("QUALCOMM") || t.Contains("KILLER")) return "17CB";
        return "";
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => (v.GetString() ?? "").Trim(),
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => ""
        } : "";

    [GeneratedRegex(@"^[A-Z]{1,3}\d{3,4}[A-Z]{0,4}$", RegexOptions.IgnoreCase)]
    private static partial Regex CodeShape();

    [GeneratedRegex(@"[Vv]?\d+(\.\d+)+")]
    private static partial Regex VersionInTitle();

    // ------------------------------------------------------------------ self-test
    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck()
    {
        var laptop = new SystemIdentity { Vendor = OemVendor.Asus, Model = "ROG Strix G614JV_G614JV", BaseBoardProduct = "G614JV", BiosVersion = "G614JV.333", OsBuild = 26100 };
        var c = Candidates(laptop);
        yield return ("laptop candidates", c.Count == 2 && c[0] == new Candidate("G614JV", "G614JV", true) && c[1].Cpu.Length == 0, string.Join("; ", c));
        var board = new SystemIdentity { Vendor = OemVendor.Other, BoardVendor = OemVendor.Asus, IsCustomBuild = true, BaseBoardProduct = "PRIME B650-PLUS", BiosVersion = "3886" };
        var b = Candidates(board);
        yield return ("board candidates", b.Count == 1 && b[0].Model == "PRIME B650-PLUS" && b[0].Cpu.Length == 0 && !b[0].Laptop
                                          && Url(Asmx, "GetPDDrivers", b[0].Model, "", "52") == "https://www.asus.com/support/api/product.asmx/GetPDDrivers?website=global&model=PRIME%20B650-PLUS&cpu=&osid=52",
            string.Join("; ", b));
        yield return ("os id", PickOsId(AsusFixtures.Os, laptop) == "52" && PickOsId(AsusFixtures.Os, new SystemIdentity { OsBuild = 19045 }) == "45", "Windows 11 → 52, Windows 10 → 45");

        var files = ParseFiles(AsusFixtures.LaptopDrivers, out var status);
        yield return ("laptop parse", status == "SUCCESS" && files.Count == 3 && files[0].Version == "V10.066.0621.2023" && files[0].HardwareIds.Contains(@"PCI\VEN_10EC&DEV_8125")
                                      && files[0].Sha256 == "314D9CB1BA282CA4873E6C7604A2DB705D2DD7F36E8DED6097B1D8100AC0DC3C" && files[0].ReleaseDate == new DateTime(2023, 8, 10),
            $"{status}: {files.Count} file(s); {files.FirstOrDefault()?.Title} {files.FirstOrDefault()?.Version}");

        var nic = new DeviceRecord
        {
            InstanceId = @"PCI\VEN_10EC&DEV_8125&SUBSYS_1A0C1043&REV_05\1", Name = "Realtek Gaming 2.5GbE Family Controller", Class = "Net", VendorId = "10EC", ProductId = "8125",
            HardwareIds = { @"PCI\VEN_10EC&DEV_8125&SUBSYS_1A0C1043&REV_05", @"PCI\VEN_10EC&DEV_8125&SUBSYS_1A0C1043" }, CompatibleIds = { @"PCI\VEN_10EC&DEV_8125&REV_05", @"PCI\VEN_10EC&DEV_8125" },
            DriverVersion = "10.63.1014.2022"
        };
        var biosFiles = ParseFiles(AsusFixtures.LaptopBios, out _);
        var offers = BuildOffers(files, biosFiles, laptop, new[] { nic }, "G614JV", true);
        var lan = offers.FirstOrDefault(o => o.Title == "Realtek LAN Driver");
        yield return ("lan offer", lan is not null && lan.Version == "10.066.0621.2023" && lan.SilentArgs == "/SUPPRESSMSGBOXES /VERYSILENT /NORESTART" && lan.InstallKind == DriverInstallKind.Exe
                                   && lan.HardwareIds.Contains(@"PCI\VEN_10EC&DEV_8125&SUBSYS_1A0C1043&REV_05") && lan.Sha256.Length == 64
                                   && lan.DownloadUrl == "https://dlcdnets.asus.com/pub/ASUS/GamingNB/Image/Driver/Networking/35005/LAN_ROG_Realtek_J_V10.066.0621.2023_35005_1.exe?model=G614JV",
            lan is null ? "no LAN offer" : $"{lan.Title} {lan.Version} {lan.InstallKind} \"{lan.SilentArgs}\" ids {string.Join(", ", lan.HardwareIds)}");
        yield return ("unmatched hardware dropped", offers.All(o => o.Title != "Intel WLAN Driver"), "the Wi-Fi file lists only Intel ids this PC lacks");
        var storeApp = offers.FirstOrDefault(o => o.Title.Contains("Codec Console", StringComparison.Ordinal));
        yield return ("store app → manual", storeApp is { InstallKind: DriverInstallKind.Manual, DownloadUrl.Length: 0 } && storeApp.InfoUrl.StartsWith("https://www.microsoft.com/store/", StringComparison.Ordinal),
            storeApp?.InfoUrl ?? "missing");
        var biosOffers = offers.Where(o => o.Category == DriverCategory.Bios).ToList();
        yield return ("laptop bios", biosOffers.Count == 2 && biosOffers.Any(o => o.InstallKind == DriverInstallKind.Exe && o.SilentArgs.Length == 0 && o.WindowsDriverVersion == "G614JV.334")
                                     && biosOffers.Any(o => o.InstallKind == DriverInstallKind.Manual && o.DownloadUrl.EndsWith(".zip?model=G614JV", StringComparison.Ordinal))
                                     && DriverVersion.Compare("G614JV.334", laptop.BiosVersion) > 0,
            string.Join("; ", biosOffers.Select(o => $"{o.Title} {o.Version} as {o.WindowsDriverVersion} {o.InstallKind}")));

        var boardBios = BuildOffers(Array.Empty<AsusFile>(), ParseFiles(AsusFixtures.BoardBios, out _), board, Array.Empty<DeviceRecord>(), "PRIME B650-PLUS", true);
        yield return ("board bios", boardBios.Count == 1 && boardBios[0].Version == "4004" && boardBios[0].InstallKind == DriverInstallKind.Manual
                                    && boardBios[0].DownloadUrl == "https://dlcdnets.asus.com/pub/ASUS/mb/BIOS/PRIME-B650-PLUS-ASUS-4004.ZIP?model=PRIME%20B650-PLUS"
                                    && boardBios[0].Sha256 == "42BC0407A30D9565C65A5FB7AE82D089FA897B41643BB8E32A899C7BF3E338CA",
            string.Join("; ", boardBios.Select(o => $"{o.Version} {o.InstallKind} {o.DownloadUrl}")));

        var boardDrivers = BuildOffers(ParseFiles(AsusFixtures.BoardDrivers, out _), Array.Empty<AsusFile>(), board, new[] { nic }, "PRIME B650-PLUS", true);
        var boardLan = boardDrivers.FirstOrDefault(o => o.ClassHint == "Net");
        var vga = boardDrivers.FirstOrDefault(o => o.Title.StartsWith("AMD VGA", StringComparison.Ordinal));
        yield return ("board pairing", boardLan is { InstallKind: DriverInstallKind.Zip, Version: "1125.27.50.919" } && boardLan.HardwareIds.Contains(@"PCI\VEN_10EC&DEV_8125&SUBSYS_1A0C1043&REV_05")
                                       && vga is { VendorIdHint.Length: 0, ClassHint.Length: 0 } && boardDrivers.Count(o => o.ClassHint == "Net") == 1,
            string.Join("; ", boardDrivers.Select(o => $"{o.Title} {o.Version} [{o.VendorIdHint}/{o.ClassHint}] ids {o.HardwareIds.Count}")));
        var rtl8168 = new DeviceRecord { InstanceId = "x", VendorId = "10EC", ProductId = "8168", Class = "Net", IsPresent = true, HardwareIds = { @"PCI\VEN_10EC&DEV_8168&SUBSYS_7E711462&REV_15" } };
        var other = BuildOffers(ParseFiles(AsusFixtures.BoardDrivers, out _), Array.Empty<AsusFile>(), board, new[] { rtl8168 }, "PRIME B650-PLUS", true);
        yield return ("board chip guard", other.All(o => o.ClassHint != "Net"), "an RTL8125 package is not offered to an RTL8168 NIC");
    }
}

/// <summary>Trimmed real answers from ASUS's support API (research samples, 2026-11-11).</summary>
internal static class AsusFixtures
{
    // samples-b\asus\mb_os_www.json
    internal const string Os = """{"Result":{"Obj":[{"Id":"52","Name":"Windows 11 64-bit"},{"Id":"45","Name":"Windows 10 64-bit"},{"Id":"8","Name":"Others"}]},"Status":"SUCCESS","Message":"SUCCESS"}""";

    // samples-b\asus\rog_drv_G614JV.trimmed.json (hardware id lists cut to a few entries) + one Wi-Fi file from nb_zen_www.trimmed.json.
    internal const string LaptopDrivers = """
        {"Result":{"Count":47,"Obj":[
         {"Name":"Networking","Count":2,"Files":[
          {"Id":"56@158@0@2@52@67@LAN_ROG_Realtek_J_V10.066.0621.2023_35005_1.exe","Version":"V10.066.0621.2023","Title":"Realtek LAN Driver",
           "Description":"<br/>Description :<br/>Realtek LAN Driver<br/>Device List :<br/>RTL8111H/RTL8125BG-CG<br/>","FileSize":"4.54 MB","ReleaseDate":"2023/08/10","IsRelease":"1",
           "DownloadUrl":{"Global":"https://dlcdnets.asus.com/pub/ASUS/GamingNB/Image/Driver/Networking/35005/LAN_ROG_Realtek_J_V10.066.0621.2023_35005_1.exe?model=G614JV","China":""},
           "ExeModule":"LAN_ROG_Realtek_J_V10.066.0621.2023_35005_1.exe%%/SUPPRESSMSGBOXES /VERYSILENT /NORESTART","Reboot":"0","Severity":"2",
           "sha256":"314D9CB1BA282CA4873E6C7604A2DB705D2DD7F36E8DED6097B1D8100AC0DC3C","INFDate":"06-21-2023",
           "HardwareInfoList":[{"hardwareid":"PCI\\VEN_10EC&DEV_8125","date":null,"version":null},{"hardwareid":"PCI\\VEN_10EC&DEV_8125&REV_00","date":null,"version":null},{"hardwareid":"PCI\\VEN_10EC&DEV_8125&REV_01","date":null,"version":null}]},
          {"Id":"3@1845@0@1@52@67@WirelessLan_PIE_DCH_Intel_Z_V24.70.0.3_52034.exe","Version":"V24.70.0.3","Title":"Intel WLAN Driver","Description":"","FileSize":"25.5 MB","ReleaseDate":"2026/10/12","IsRelease":"1",
           "DownloadUrl":{"Global":"https://dlcdnets.asus.com/pub/ASUS/nb/Image/Driver/Networking/52034/WirelessLan_PIE_DCH_Intel_Z_V24.70.0.3_52034.exe?model=UX3405MA","China":""},
           "ExeModule":"WirelessLan_PIE_DCH_Intel_Z_V24.70.0.3_52034.exe%%/SUPPRESSMSGBOXES /VERYSILENT /NORESTART","Reboot":"0","sha256":"D5C521EAFE3B33A74301E68FDA20B9CC1C726602C951BFACDC8966B2AD6BD095",
           "HardwareInfoList":[{"hardwareid":"PCI\\VEN_8086&DEV_2725&SUBSYS_00208086","date":null,"version":null},{"hardwareid":"PCI\\VEN_8086&DEV_2725&SUBSYS_00248086","date":null,"version":null}]}]},
         {"Name":"Audio","Count":1,"Files":[
          {"Id":"56@158@0@2@52@4@Realtek Audio HSA","Version":"latest version at the MS store","Title":"Realtek Codec Console Application","Description":"","FileSize":"9.25 MB","ReleaseDate":"2021/07/08","IsRelease":"1",
           "DownloadUrl":{"Global":"https://www.microsoft.com/store/apps/9p2b8mcsvpln?tp=RHJpdmVyR2FtaW5nIE5C","China":""},"ExeModule":"installUWP.bat","Reboot":"0","sha256":"0E85292F30C19C951B344204EF93BBD08D9E7C50CE28903D3A9517FBDF1E74D8",
           "HardwareInfoList":null}]}]},
         "Status":"SUCCESS","Message":"SUCCESS"}
        """;

    // samples-b\asus\rog_bios_G614JV.json, first two categories, two files each.
    internal const string LaptopBios = """
        {"Result":{"Count":26,"Obj":[
         {"Name":"BIOS Update(Windows)","Count":2,"Files":[
          {"Version":"334","Title":"BIOS Update for Windows","Description":"","FileSize":"15.78 MB","ReleaseDate":"2026/06/22","IsRelease":"1",
           "DownloadUrl":{"Global":"https://dlcdnets.asus.com/pub/ASUS/GamingNB/Image/BIOS/125679/ASUS_G614JV_334_BIOS_Update.exe?model=G614JV","China":""},
           "ExeModule":"ASUS_G614JV_334_BIOS_Update.exe%%/SUPPRESSMSGBOXES /VERYSILENT /NORESTART","Reboot":"0","sha256":"","HardwareInfoList":null},
          {"Version":"333","Title":"BIOS Update for Windows","Description":"","FileSize":"15.75 MB","ReleaseDate":"2025/12/12","IsRelease":"1",
           "DownloadUrl":{"Global":"https://dlcdnets.asus.com/pub/ASUS/GamingNB/Image/BIOS/123121/ASUS_G614JV_333_BIOS_Update.exe?model=G614JV","China":""},
           "ExeModule":"ASUS_G614JV_333_BIOS_Update.exe%%/SUPPRESSMSGBOXES /VERYSILENT /NORESTART","Reboot":"0","sha256":"","HardwareInfoList":null}]},
         {"Name":"BIOS","Count":2,"Files":[
          {"Version":"334","Title":"BIOS for ASUS EZ Flash Utility","Description":"","FileSize":"13.9 MB","ReleaseDate":"2026/06/22","IsRelease":"1",
           "DownloadUrl":{"Global":"https://dlcdnets.asus.com/pub/ASUS/GamingNB/Image/BIOS/125679/G614JVAS334.zip?model=G614JV","China":""},"ExeModule":"","Reboot":"0","sha256":"","HardwareInfoList":null},
          {"Version":"333","Title":"BIOS for ASUS EZ Flash Utility","Description":"","FileSize":"13.87 MB","ReleaseDate":"2025/12/12","IsRelease":"1",
           "DownloadUrl":{"Global":"https://dlcdnets.asus.com/pub/ASUS/GamingNB/Image/BIOS/123121/G614JVAS333.zip?model=G614JV","China":""},"ExeModule":"","Reboot":"0","sha256":"","HardwareInfoList":null}]}]},
         "Status":"SUCCESS","Message":"SUCCESS"}
        """;

    // samples-b\asus\mb_bios_www.json, first two files (3886 is IsRelease 0).
    internal const string BoardBios = """
        {"Result":{"Count":35,"Obj":[{"Name":"BIOS","Count":1,"Files":[
          {"Id":"1@66@2@11@-1@3@PRIME-B650-PLUS-ASUS-4004.ZIP","Version":"4004","Title":"","Lang":null,"Description":"\"1. Update to AGESA ComboAM5 PI 1.3.0.1d.<br/>\"","FileSize":"16.67 MB","ReleaseDate":"2026/09/21","IsRelease":"1","PosType":null,
           "DownloadUrl":{"Global":"https://dlcdnets.asus.com/pub/ASUS/mb/BIOS/PRIME-B650-PLUS-ASUS-4004.ZIP?model=PRIME B650-PLUS","China":null},"HardwareInfoList":null,"INFDate":null,"SWID":"","ExeModule":"","Reboot":"0",
           "sha256":"42BC0407A30D9565C65A5FB7AE82D089FA897B41643BB8E32A899C7BF3E338CA"},
          {"Id":"1@66@2@11@-1@3@PRIME-B650-PLUS-ASUS-3886.ZIP","Version":"3886","Title":"","Lang":null,"Description":"","FileSize":"16.66 MB","ReleaseDate":"2026/07/02","IsRelease":"0","PosType":null,
           "DownloadUrl":{"Global":"https://dlcdnets.asus.com/pub/ASUS/mb/BIOS/PRIME-B650-PLUS-ASUS-3886.ZIP?model=PRIME B650-PLUS","China":null},"HardwareInfoList":null,"ExeModule":"","Reboot":"0",
           "sha256":"A0862C54EBBCD641C79AA5A0111C008391C732D3E57FB0DEB04846344002168F"}]}]},"Status":"SUCCESS","Message":"SUCCESS"}
        """;

    // samples-b\asus\mb2.json (PRIME B650-PLUS drivers), two LAN files and one VGA file.
    internal const string BoardDrivers = """
        {"Result":{"Count":59,"Obj":[
         {"Name":"LAN","Count":2,"Files":[
          {"Id":"1@66@2@11@52@5@DRV_LAN_Realtek_8125_SZ-TSD_W11_64_V11252750919_20251128R.zip","Version":"1125.27.50.919","Title":"Realtek RTL8125 LAN driver v1125.27.50.919 for Windows 11 64-bit.","Description":"","FileSize":"14.67 MB","ReleaseDate":"2025/12/31","IsRelease":"1",
           "DownloadUrl":{"Global":"https://dlcdnets.asus.com/pub/ASUS/mb/04LAN/DRV_LAN_Realtek_8125_SZ-TSD_W11_64_V11252750919_20251128R.zip?model=PRIME B650-PLUS","China":""},"HardwareInfoList":[],"ExeModule":"","Reboot":"0",
           "sha256":"DEF73029462651E78B30791C9E6EDB2E99F86755B2334F942612A50467761CB5"},
          {"Id":"1@66@2@11@52@5@DRV_LAN_RTK_8125_SZ-TSD_W11_64_V1125219032024_20240914R.zip","Version":"1125.21.903.2024","Title":"Realtek LAN Driver V1125.21.903.2024 for Windows 11 64-bit.","Description":"","FileSize":"11.61 MB","ReleaseDate":"2024/09/18","IsRelease":"1",
           "DownloadUrl":{"Global":"https://dlcdnets.asus.com/pub/ASUS/mb/04LAN/DRV_LAN_RTK_8125_SZ-TSD_W11_64_V1125219032024_20240914R.zip?model=PRIME B650-PLUS","China":""},"HardwareInfoList":[],"ExeModule":"","Reboot":"0","sha256":""}]},
         {"Name":"VGA Drivers","Count":1,"Files":[
          {"Id":"1@66@2@11@52@1@DRV_VGA_AMD_AM5_SZ-TSD_W11_64_V20260415_20260728R.zip","Version":"2026.04.15","Title":"AMD VGA driver v2026.04.15 for Windows 10/11 64-bit.","Description":"","FileSize":"1.26 GB","ReleaseDate":"2026/07/28","IsRelease":"1",
           "DownloadUrl":{"Global":"https://dlcdnets.asus.com/pub/ASUS/mb/07VGA/DRV_VGA_AMD_AM5_SZ-TSD_W11_64_V20260415_20260728R.zip?model=PRIME B650-PLUS","China":""},"HardwareInfoList":[],"ExeModule":"","Reboot":"0","sha256":"E2AEFC7324FB406CBF70CEF6702E36266A44895BBEF5AF56536D199FA3002B4A"}]}]},
         "Status":"SUCCESS","Message":"SUCCESS"}
        """;
}
