using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services;

/// <summary>
/// Software licenses other than Windows' own (which the Operating system page shows): every form Office keeps one in,
/// and a short list of other products whose key or serial is stored where it can be read without decrypting anything.
///
/// <list type="bullet">
/// <item><b>Windows licensing</b> (<c>SoftwareLicensingProduct</c>, Office's application id <c>0ff1ce15-…</c>; and
/// <c>OfficeSoftwareProtectionProduct</c> for Office 2010 on Windows 7): every installed Office key, last five
/// characters only, with its channel and activation state. This is what <c>ospp.vbs /dstatus</c> reads.</item>
/// <item><b>Office registry</b> (<c>HKLM\SOFTWARE\Microsoft\Office\&lt;version&gt;\Registration\{GUID}</c>): MSI installs keep
/// the full key in <c>DigitalProductId</c> (offset 52 up to Office 2010, 0x328 from Office 2013).</item>
/// <item><b>Microsoft 365</b> (<c>%LocalAppData%\Microsoft\Office\Licenses</c>): the signed license Office downloads for
/// the signed-in account, per product: type, state, devices allowed and how long the cached copy is good for. There is
/// no key; the account is the license.</item>
/// <item><b>Other products</b>: SQL Server (<c>DigitalProductID</c>), VMware Workstation (<c>License.ws.*\Serial</c>) and
/// WinRAR (<c>rarreg.key</c>, who it is registered to).</item>
/// </list>
///
/// Keys are shown in full, as Belarc does, and never written to the log. Nothing is changed.
/// </summary>
public static class LicenseKeyService
{
    public const string OfficeApplicationId = "0ff1ce15-a989-479d-af46-f275c6370663";

    /// <summary>Reads every source. Never throws; a source that fails is noted in <paramref name="notes"/>.</summary>
    public static List<LicenseItem> Collect(List<string>? notes = null)
    {
        var list = new List<LicenseItem>();
        Guard("Office (Windows licensing)", () => OfficeFromSpp(list), notes);
        Guard("Office 2010 (Office Software Protection)", () => OfficeFromOspp(list), notes);
        Guard("Office (registry)", () => OfficeFromRegistry(list), notes);
        Guard("Microsoft 365", () => OfficeSubscriptions(list), notes);
        Guard("SQL Server", () => SqlServer(list), notes);
        Guard("VMware Workstation", () => Vmware(list), notes);
        Guard("WinRAR", () => WinRar(list), notes);
        return Merge(list);
    }

    private static void Guard(string what, Action read, List<string>? notes)
    {
        try
        {
            read();
        }
        catch (Exception ex)
        {
            notes?.Add($"{what}: {ex.Message}");
            Log.Warn("licenses", $"{what} could not be read: {ex.Message}");
        }
    }

    // ================================================================== Office through Windows licensing
    private static void OfficeFromSpp(List<LicenseItem> list)
    {
        if (!Wmi.TryQuery(
                "SELECT Name, Description, PartialProductKey, LicenseStatus, GracePeriodRemaining, KeyManagementServiceMachine, ProductKeyChannel " +
                $"FROM SoftwareLicensingProduct WHERE ApplicationID='{OfficeApplicationId}' AND PartialProductKey <> NULL", Wmi.Cimv2, out var rows, out var error))
            throw new InvalidOperationException(error ?? "query failed");
        foreach (var r in rows) list.Add(FromLicensingProduct(r, "Windows licensing (SoftwareLicensingProduct)"));
    }

    private static void OfficeFromOspp(List<LicenseItem> list)
    {
        // The class only exists where Office 2010 runs its own protection service (Windows 7); elsewhere it is "invalid class".
        if (!Wmi.TryQuery("SELECT Name, Description, PartialProductKey, LicenseStatus, GracePeriodRemaining, KeyManagementServiceMachine " +
                          "FROM OfficeSoftwareProtectionProduct WHERE PartialProductKey <> NULL", Wmi.Cimv2, out var rows, out _)) return;
        foreach (var r in rows) list.Add(FromLicensingProduct(r, "Office Software Protection (OfficeSoftwareProtectionProduct)"));
    }

    private static LicenseItem FromLicensingProduct(System.Management.ManagementBaseObject r, string source)
    {
        var name = Wmi.Str(r, "Name");
        var description = Wmi.Str(r, "Description");
        var edition = OfficeEdition(name);
        var placeholder = edition.Contains("_Grace", StringComparison.OrdinalIgnoreCase);
        var (status, severity) = ActivationStatus(Wmi.Int(r, "LicenseStatus"));
        var item = new LicenseItem
        {
            Product = OfficeProductName(SppSkuToReleaseId(edition)),
            Publisher = "Microsoft",
            Kind = LicenseKind.PartialKey,
            Key = "XXXXX-XXXXX-XXXXX-XXXXX-" + Wmi.Str(r, "PartialProductKey"),
            License = Channel(description) + (placeholder && !description.Contains("Grace", StringComparison.OrdinalIgnoreCase) ? " (grace)" : ""),
            Status = placeholder ? "Placeholder, not the license in use" : status,
            Severity = placeholder ? RowStatus.None : severity,
            FoundIn = source,
            IsPlaceholder = placeholder,
            Note = placeholder
                ? "Click-to-Run installs this grace key with Office so the apps open before a real license arrives. Its state (often \"notification\") " +
                  "does not mean Office is unlicensed: a Microsoft 365 subscription or another key listed here is the license in use."
                : "Windows licensing keeps only the last five characters of an installed key. The full key is not stored on the device once it is installed."
        };
        item.Details.Add(("Edition", edition));
        item.Details.Add(("Channel", description));
        var grace = Wmi.Int(r, "GracePeriodRemaining");
        if (grace > 0) item.Details.Add(("Grace period remaining", (grace / 1440) + " days"));
        var kms = Wmi.Str(r, "KeyManagementServiceMachine");
        if (kms.Length > 0) item.Details.Add(("KMS server", kms));
        return item;
    }

    public static (string text, RowStatus severity) ActivationStatus(int status) => status switch
    {
        0 => ("Unlicensed", RowStatus.Critical),
        1 => ("Licensed (activated)", RowStatus.Good),
        2 => ("Initial grace period", RowStatus.Warning),
        3 => ("Additional grace period", RowStatus.Warning),
        4 => ("Non-genuine grace period", RowStatus.Critical),
        5 => ("Notification mode (not activated)", RowStatus.Critical),
        6 => ("Extended grace period", RowStatus.Warning),
        _ => ("Unknown", RowStatus.None)
    };

    /// <summary>"Office 16, Office16ProPlus2021VL_KMS_Client_AE edition" → "Office16ProPlus2021VL_KMS_Client_AE".</summary>
    internal static string OfficeEdition(string name)
    {
        var m = Regex.Match(name, @",\s*(?<e>\S+)\s+edition", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups["e"].Value : name;
    }

    /// <summary>"Office16O365HomePremR_Grace" → "O365HomePremRetail"; "Office21ProPlus2021VL_MAK_AE" → "ProPlus2021Volume".</summary>
    internal static string SppSkuToReleaseId(string edition)
    {
        var sku = Regex.Replace(edition, @"^Office\d{2}", "", RegexOptions.IgnoreCase);
        var underscore = sku.IndexOf('_');
        if (underscore > 0) sku = sku[..underscore];
        if (sku.EndsWith("VL", StringComparison.OrdinalIgnoreCase)) return sku[..^2] + "Volume";
        if (sku.EndsWith("R", StringComparison.Ordinal) && !sku.EndsWith("Retail", StringComparison.OrdinalIgnoreCase)) return sku[..^1] + "Retail";
        return sku;
    }

    /// <summary>"Office 21, VOLUME_KMSCLIENT channel" → "Volume (KMS)".</summary>
    internal static string Channel(string description)
    {
        var d = description.ToUpperInvariant();
        var text = d.Contains("KMSCLIENT") || d.Contains("GVLK") ? "Volume (KMS)"
            : d.Contains("VOLUME_MAK") || d.Contains(":MAK") ? "Volume (MAK)"
            : d.Contains("TIMEBASED_SUB") || d.Contains("SUBSCRIPTION") ? "Subscription"
            : d.Contains("OEM") ? "OEM"
            : d.Contains("RETAIL") ? "Retail"
            : d.Contains("VOLUME") ? "Volume"
            : description;
        return d.Contains("GRACE") ? text + " (grace)" : text;
    }

    private static readonly Dictionary<string, string> OfficeProducts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["O365ProPlusRetail"] = "Microsoft 365 Apps for enterprise",
        ["O365BusinessRetail"] = "Microsoft 365 Apps for business",
        ["O365HomePremRetail"] = "Microsoft 365 Family / Personal",
        ["O365SmallBusPremRetail"] = "Microsoft 365 Business Standard",
        ["O365EduCloudRetail"] = "Microsoft 365 Apps for education",
        ["O365AppsBasicRetail"] = "Microsoft 365 Basic",
        ["MondoRetail"] = "Office Mondo",
        ["MondoVolume"] = "Office Mondo"
    };

    private static readonly (string sku, string name)[] OfficeSkuNames =
    {
        ("ProPlus", "Professional Plus"), ("Professional", "Professional"), ("Standard", "Standard"),
        ("HomeStudent", "Home & Student"), ("HomeBusiness", "Home & Business"), ("Personal", "Personal"),
        ("VisioPro", "Visio Professional"), ("VisioStd", "Visio Standard"), ("ProjectPro", "Project Professional"), ("ProjectStd", "Project Standard"),
        ("Access", "Access"), ("Excel", "Excel"), ("Outlook", "Outlook"), ("PowerPoint", "PowerPoint"), ("Publisher", "Publisher"),
        ("Word", "Word"), ("OneNote", "OneNote"), ("SkypeForBusiness", "Skype for Business")
    };

    /// <summary>A Click-to-Run product id ("ProPlus2021Volume", "O365BusinessRetail") in words. Unknown ids come back unchanged.</summary>
    internal static string OfficeProductName(string releaseId)
    {
        if (OfficeProducts.TryGetValue(releaseId, out var known)) return known;
        var m = Regex.Match(releaseId, @"^(?<sku>[A-Za-z]+?)(?<year>20\d\d)?(?<chan>Retail|Volume)$");
        if (!m.Success) return releaseId;
        var sku = OfficeSkuNames.FirstOrDefault(s => s.sku.Equals(m.Groups["sku"].Value, StringComparison.OrdinalIgnoreCase));
        if (sku.name is null) return releaseId;
        var year = m.Groups["year"].Success ? m.Groups["year"].Value : "2016";
        var volume = m.Groups["chan"].Value == "Volume";
        var standalone = sku.sku.StartsWith("Visio", StringComparison.Ordinal) || sku.sku.StartsWith("Project", StringComparison.Ordinal);
        // Volume editions from 2021 on are sold as Office LTSC.
        var family = standalone ? "" : volume && string.CompareOrdinal(year, "2021") >= 0 ? "Office LTSC " : "Office ";
        return $"{family}{sku.name} {year}";
    }

    // ================================================================== Office in the registry (MSI installs)
    private static void OfficeFromRegistry(List<LicenseItem> list)
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var office = Reg.Open(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Office", view);
            if (office is null) continue;
            foreach (var version in office.GetSubKeyNames().Where(v => Regex.IsMatch(v, @"^\d+\.0$")))
            {
                using var registration = office.OpenSubKey(version + @"\Registration");
                if (registration is null) continue;
                var major = int.Parse(version.Split('.')[0], CultureInfo.InvariantCulture);
                foreach (var guid in registration.GetSubKeyNames())
                {
                    using var k = registration.OpenSubKey(guid);
                    if (k?.GetValue("DigitalProductId") is not byte[] blob) continue;
                    var key = ProductKey.Decode(blob, major >= 15 ? ProductKey.Office2013Offset : ProductKey.WindowsOffset);
                    if (key is null) continue;
                    var product = (k.GetValue("ProductNameNonQualified") as string ?? k.GetValue("ProductName") as string ?? "").Trim();
                    var item = new LicenseItem
                    {
                        Product = product.Length > 0 ? product : $"Microsoft Office {OfficeYear(major)}",
                        Publisher = "Microsoft",
                        Kind = LicenseKind.ProductKey,
                        Key = key,
                        FoundIn = "Office registry (DigitalProductId)",
                        Location = $@"HKLM\SOFTWARE\{(view == RegistryView.Registry32 && Environment.Is64BitOperatingSystem ? @"WOW6432Node\" : "")}Microsoft\Office\{version}\Registration\{guid}",
                        Note = "Decoded from the key Office's installer stored with this product."
                    };
                    item.Details.Add(("Office version", $"{version} (Office {OfficeYear(major)})"));
                    if (k.GetValue("ProductID") is string pid && pid.Length > 0) item.Details.Add(("Product ID", pid));
                    list.Add(item);
                }
            }
        }
    }

    private static string OfficeYear(int major) => major switch
    {
        11 => "2003",
        12 => "2007",
        14 => "2010",
        15 => "2013",
        16 => "2016 or later",
        _ => major + ".0"
    };

    // ================================================================== Microsoft 365 licenses
    private static void OfficeSubscriptions(List<LicenseItem> list)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Office\Licenses");
        var found = new Dictionary<string, (LicenseItem item, DateTime? notAfter)>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(root))
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }).Take(100))
            {
                var parsed = ParseOfficeLicense(ReadText(file));
                if (parsed is null) continue;
                var (item, notAfter) = parsed.Value;
                item.Location = file;
                if (!found.TryGetValue(item.Details.First(d => d.Label == "Product id").Value, out var have) || (notAfter ?? DateTime.MinValue) > (have.notAfter ?? DateTime.MinValue))
                    found[item.Details.First(d => d.Label == "Product id").Value] = (item, notAfter);
            }
        }
        list.AddRange(found.Values.Select(v => v.item));

        // Products Click-to-Run has installed and the account licensing knows of, but with no license file cached.
        using var next = Reg.Open(RegistryHive.CurrentUser, @"Software\Microsoft\Office\16.0\Common\Licensing\LicensingNext");
        if (next is null) return;
        foreach (var id in next.GetValueNames().Where(n => Regex.IsMatch(n, @"(Retail|Volume)$", RegexOptions.IgnoreCase)))
        {
            if (found.ContainsKey(id)) continue;
            var item = new LicenseItem
            {
                Product = OfficeProductName(id),
                Publisher = "Microsoft",
                Kind = LicenseKind.Subscription,
                License = "Account license",
                Status = "Known to Office, no license cached",
                Severity = RowStatus.Info,
                FoundIn = "Office account licensing (LicensingNext)",
                Location = @"HKCU\Software\Microsoft\Office\16.0\Common\Licensing\LicensingNext",
                Note = "Office has licensed this product to a signed-in account before, but holds no current license file for it. Signing in to Office again refreshes it."
            };
            item.Details.Add(("Product id", id));
            list.Add(item);
        }
    }

    /// <summary>Office writes its license files as UTF-16 JSON; read either encoding.</summary>
    private static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length > 1 << 20) return "";
        var utf16 = bytes.Length > 1 && (bytes[1] == 0 || (bytes[0] == 0xFF && bytes[1] == 0xFE));
        return (utf16 ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes)).TrimStart('﻿');
    }

    /// <summary>
    /// A Microsoft 365 license file: JSON whose "License" member is base64 JSON with the product id, license type,
    /// state, devices allowed and a validity window ("Metadata.NotAfter": until when the cached copy may be used offline).
    /// </summary>
    internal static (LicenseItem item, DateTime? notAfter)? ParseOfficeLicense(string json)
    {
        if (json.Length == 0) return null;
        try
        {
            using var outer = JsonDocument.Parse(json);
            if (!outer.RootElement.TryGetProperty("License", out var b64) || b64.ValueKind != JsonValueKind.String) return null;
            using var doc = JsonDocument.Parse(Convert.FromBase64String(b64.GetString()!));
            var l = doc.RootElement;
            var id = Str(l, "ProductReleaseId");
            if (id.Length == 0) return null;
            var type = Str(l, "LicenseType");
            var state = Str(l, "Status");
            var trial = l.TryGetProperty("IsTrial", out var t) && t.ValueKind == JsonValueKind.True;
            DateTime? notAfter = null, renewAfter = null, expires = null;
            if (l.TryGetProperty("Metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
            {
                notAfter = Date(meta, "NotAfter");
                renewAfter = Date(meta, "RenewAfter");
            }
            expires = Date(l, "ExpiresOn");
            var stale = notAfter is DateTime na && na < DateTime.Now;
            var provisioned = state.Equals("Provisioned", StringComparison.OrdinalIgnoreCase);

            var item = new LicenseItem
            {
                Product = OfficeProductName(id),
                Publisher = "Microsoft",
                Kind = LicenseKind.Subscription,
                License = (type.Length > 0 ? type : "Account license") + (trial ? " (trial)" : ""),
                Status = stale ? "Cached license has lapsed" : provisioned ? "Active" : state.Length > 0 ? state : "Unknown",
                Severity = stale ? RowStatus.Warning : provisioned ? RowStatus.Good : RowStatus.Warning,
                FoundIn = "Microsoft 365 license file",
                Note = "Licensed to the signed-in account, not by a key: there is no product key to recover. Office renews this copy of the license " +
                       "while the subscription is active; if it lapses, signing in to Office again renews it."
            };
            item.Details.Add(("Product id", id));
            if (type.Length > 0) item.Details.Add(("License type", type + (trial ? " (trial)" : "")));
            if (state.Length > 0) item.Details.Add(("State", state));
            if (l.TryGetProperty("MaxDevicesAllowed", out var max) && max.ValueKind == JsonValueKind.Number && max.GetInt32() > 0)
                item.Details.Add(("Devices allowed", max.GetInt32().ToString(CultureInfo.InvariantCulture)));
            if (expires is not null) item.Details.Add(("Expires", Fmt.Date(expires)));
            if (notAfter is not null) item.Details.Add(("Cached license valid until", Fmt.Date(notAfter)));
            if (renewAfter is not null) item.Details.Add(("Renews after", Fmt.Date(renewAfter)));
            return (item, notAfter);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }

        static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        static DateTime? Date(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String &&
            DateTime.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
                ? d.ToLocalTime()
                : null;
    }

    // ================================================================== other products
    private static void SqlServer(List<LicenseItem> list)
    {
        using var root = Reg.Open(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Microsoft SQL Server");
        if (root is null) return;
        foreach (var sub in root.GetSubKeyNames())
        {
            // "150\Tools\Setup" (per version) and "MSSQL15.MSSQLSERVER\Setup" (per instance) both carry a DigitalProductID.
            var version = Regex.Match(sub, @"^(?:MSSQL)?(?<v>\d{2,3})(?:\.(?<i>.+))?$");
            if (!version.Success) continue;
            var number = int.Parse(version.Groups["v"].Value, CultureInfo.InvariantCulture);
            var major = number >= 90 ? number / 10 : number;
            using var setup = root.OpenSubKey(sub + (version.Groups["i"].Success ? @"\Setup" : @"\Tools\Setup"));
            if (setup?.GetValue("DigitalProductID") is not byte[] blob) continue;
            var key = ProductKey.Decode(blob, major >= 11 ? 0 : ProductKey.WindowsOffset);
            if (key is null) continue;
            var edition = setup.GetValue("Edition") as string ?? "";
            var item = new LicenseItem
            {
                Product = $"SQL Server {SqlYear(major)}" + (edition.Length > 0 ? " " + edition : ""),
                Publisher = "Microsoft",
                Kind = LicenseKind.ProductKey,
                Key = key,
                FoundIn = "SQL Server registry (DigitalProductID)",
                Location = $@"HKLM\SOFTWARE\Microsoft\Microsoft SQL Server\{sub}\{(version.Groups["i"].Success ? "Setup" : @"Tools\Setup")}",
                Note = "Express and Developer editions carry a generic key; it is not a purchased license."
            };
            if (version.Groups["i"].Success) item.Details.Add(("Instance", version.Groups["i"].Value));
            if (setup.GetValue("Version") is string v && v.Length > 0) item.Details.Add(("Version", v));
            list.Add(item);
        }
    }

    private static string SqlYear(int major) => major switch
    {
        9 => "2005",
        10 => "2008",
        11 => "2012",
        12 => "2014",
        13 => "2016",
        14 => "2017",
        15 => "2019",
        16 => "2022",
        17 => "2025",
        _ => "(version " + major + ")"
    };

    private static void Vmware(List<LicenseItem> list)
    {
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            using var root = Reg.Open(RegistryHive.LocalMachine, @"SOFTWARE\VMware, Inc.\VMware Workstation", view);
            if (root is null) continue;
            foreach (var sub in root.GetSubKeyNames().Where(s => s.StartsWith("License.ws.", StringComparison.OrdinalIgnoreCase)))
            {
                using var k = root.OpenSubKey(sub);
                if (k?.GetValue("Serial") is not string serial || serial.Trim().Length == 0) continue;
                var ver = Regex.Match(sub, @"^License\.ws\.(?<v>\d+(\.\d+)?)", RegexOptions.IgnoreCase);
                if (list.Any(l => l.Key == serial.Trim())) continue;
                var item = new LicenseItem
                {
                    Product = "VMware Workstation" + (ver.Success ? " " + ver.Groups["v"].Value : ""),
                    Publisher = "VMware",
                    Kind = LicenseKind.Serial,
                    Key = serial.Trim(),
                    FoundIn = "VMware registry (Serial)",
                    Location = $@"HKLM\SOFTWARE\{(view == RegistryView.Registry32 && Environment.Is64BitOperatingSystem ? @"WOW6432Node\" : "")}VMware, Inc.\VMware Workstation\{sub}"
                };
                if (k.GetValue("LastModified") is string modified && modified.Length > 0) item.Details.Add(("Entered", modified));
                list.Add(item);
            }
        }
    }

    private static void WinRar(List<LicenseItem> list)
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinRAR", "rarreg.key"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "WinRAR", "rarreg.key"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinRAR", "rarreg.key")
        };
        foreach (var path in candidates.Where(p => p.Length > 0 && File.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var reg = ParseRarReg(File.ReadAllText(path));
            if (reg is null) continue;
            var item = new LicenseItem
            {
                Product = "WinRAR",
                Publisher = "win.rar GmbH",
                Kind = LicenseKind.Registration,
                Key = "Registered to " + reg.Value.name,
                License = reg.Value.type,
                Status = "Registered",
                Severity = RowStatus.Good,
                FoundIn = "WinRAR registration file (rarreg.key)",
                Location = path,
                Note = "The registration file is the license; keep a copy of it to register WinRAR again."
            };
            item.Details.Add(("Registered to", reg.Value.name));
            if (reg.Value.type.Length > 0) item.Details.Add(("License type", reg.Value.type));
            list.Add(item);
        }
    }

    /// <summary>"RAR registration data" / name / license type / UID=… / key lines → (name, type).</summary>
    internal static (string name, string type)? ParseRarReg(string text)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count < 3 || !lines[0].Equals("RAR registration data", StringComparison.OrdinalIgnoreCase)) return null;
        var type = lines[2].StartsWith("UID=", StringComparison.OrdinalIgnoreCase) ? "" : lines[2];
        return (lines[1], type);
    }

    // ================================================================== merging
    /// <summary>
    /// A full key from the registry and Windows licensing's partial copy of the same key are one license: the full key
    /// is kept and takes the activation state from the partial one.
    /// </summary>
    internal static List<LicenseItem> Merge(List<LicenseItem> list)
    {
        var result = new List<LicenseItem>(list);
        foreach (var full in list.Where(l => l.Kind == LicenseKind.ProductKey))
        {
            var partial = result.FirstOrDefault(p => p.Kind == LicenseKind.PartialKey && p.KeyTail.Equals(full.KeyTail, StringComparison.OrdinalIgnoreCase));
            if (partial is null) continue;
            full.Status = partial.Status;
            full.Severity = partial.Severity;
            full.License = partial.License;
            full.FoundIn += " · activation from " + partial.FoundIn;
            full.Details.AddRange(partial.Details.Where(d => full.Details.All(f => f.Label != d.Label)));
            result.Remove(partial);
        }
        return result
            .OrderBy(l => l.IsPlaceholder)
            .ThenBy(l => l.Publisher, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.Product, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
