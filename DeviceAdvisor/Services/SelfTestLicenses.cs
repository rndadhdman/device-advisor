using System.IO;
using System.Text;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services;

/// <summary>
/// License keys: the shared DigitalProductId decoder round-tripped at every offset a product uses (with Microsoft's
/// published KMS client keys and a synthetic key whose N comes late), the Office edition and channel names, the
/// Microsoft 365 license file, the WinRAR registration file, merging a full key with its partial copy, and the live
/// licenses on this PC. No real key is written to the report: full keys are named by length only.
/// </summary>
public static partial class SelfTest
{
    private static void LicenseKeyTests(SystemProfile profile)
    {
        DfGuarded("Licenses · decoder", LicenseDecoder);
        DfGuarded("Licenses · Office names", LicenseOfficeNames);
        DfGuarded("Licenses · Microsoft 365 file", LicenseOfficeFile);
        DfGuarded("Licenses · other products", LicenseOther);
        DfGuarded("Licenses · live", () => LicenseLive(profile));
    }

    private static void LicenseDecoder()
    {
        const string area = "Licenses · decoder";
        // Published by Microsoft as KMS client setup keys (Windows 11 Pro, Windows Enterprise, Office LTSC Professional Plus 2021).
        var newFormat = new[] { "W269N-WFGWX-YVC9B-4J6C9-T83GX", "NPPR9-FWDCX-D2C8J-H872K-2YT43", "FXYTK-NJJ8C-GB6DW-3DYQT-6F7TH", "BCDFG-HJKMP-QRTVW-XY23N-46789" };
        var offsets = new[] { (ProductKey.WindowsOffset, "Windows / Office 2010"), (ProductKey.Office2013Offset, "Office 2013+"), (0, "SQL Server 2012+") };
        var wrong = new List<string>();
        foreach (var key in newFormat)
            foreach (var (offset, what) in offsets)
            {
                var got = ProductKey.Decode(ProductKey.Encode(key, offset, offset + 64, newFormat: true), offset);
                if (got != key) wrong.Add($"{key} at {what}: {got ?? "null"}");
            }
        DfCheck(area, wrong.Count == 0, wrong.Count == 0 ? $"{newFormat.Length} Windows 8 format keys round-trip at offsets 52, 0x328 and 0" : string.Join("; ", wrong));

        // Office 2010 KMS client keys (no N): Professional Plus and Standard.
        var legacy = new[] { "VYBBJ-TRJPB-QFQRF-QFT4D-H3GVB", "V7QKV-4XVVR-XYV4D-F7DFM-8R6BM" };
        var legacyWrong = legacy.Where(k => ProductKey.Decode(ProductKey.Encode(k, 52, 164, newFormat: false), 52) != k).ToList();
        DfCheck(area, legacyWrong.Count == 0, legacyWrong.Count == 0 ? "older keys (no N) round-trip" : "wrong: " + string.Join(", ", legacyWrong));

        var late = ProductKey.Encode("BCDFG-HJKMP-QRTVW-XY23N-46789", 52, 164, newFormat: true);
        var heuristic = ((late[66] / 6) & 1) != 0;
        DfCheck(area, ProductKey.Decode(late, 52) == "BCDFG-HJKMP-QRTVW-XY23N-46789",
            $"a key whose N is at position 19 decodes (bit 3 of byte 14 is tested; the old \"(byte / 6) & 1\" test {(heuristic ? "also catches it" : "misses it")})");
        DfCheck(area, ProductKey.Decode(new byte[164], 52) is null && ProductKey.Decode(new byte[40], 52) is null && ProductKey.Decode(null, 0) is null,
            "an empty, short or missing blob gives no key");

        // Real data: the registry Windows key on this PC against the last five characters Windows licensing holds for the
        // key in use. They only match when the registry key is the installed one (an OEM-preinstalled PC may hold a generic key).
        if (Reg.GetValue(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DigitalProductId") is byte[] blob && blob.Length >= 67)
        {
            var now = ProductKey.Decode(blob, ProductKey.WindowsOffset);
            var before = LegacyWindowsDecode(blob);
            var partial = Wmi.Str(Wmi.First("SELECT PartialProductKey FROM SoftwareLicensingProduct WHERE ApplicationID='55c92734-d682-4d71-983e-d6ec3f16059f' AND PartialProductKey <> NULL"), "PartialProductKey");
            if (now is null) Fail(area, "this PC's registry Windows key did not decode");
            else if (partial.Length == 5 && now.EndsWith(partial, StringComparison.OrdinalIgnoreCase))
                Pass(area, "this PC's registry Windows key ends with the same five characters Windows licensing reports for the installed key (key not shown)" +
                           (before == now ? "" : "; the old decoder's result did not"));
            else
                Info(area, "this PC's registry Windows key is not the installed one (its last five characters differ from Windows licensing's), so it cannot confirm the decoder here" +
                           (before == now ? "" : "; the old decoder's result differs from the new one"));
        }
        else
        {
            Skip(area, "no DigitalProductId readable for Windows on this PC");
        }
    }

    /// <summary>The decoder as it was inline in the Operating system collector (25-letter alphabet), kept to compare against.</summary>
    private static string? LegacyWindowsDecode(byte[] id)
    {
        const int keyOffset = 52;
        const string chars = "BCDFGHJKMNPQRTVWXY2346789";
        var data = (byte[])id.Clone();
        var isWin8 = ((data[66] / 6) & 1) != 0;
        data[66] = (byte)(data[66] & 0xF7);
        var key = "";
        var last = 0;
        for (var i = 24; i >= 0; i--)
        {
            var current = 0;
            for (var j = 14; j >= 0; j--)
            {
                current = (current * 256) ^ data[j + keyOffset];
                data[j + keyOffset] = (byte)(current / 24);
                current %= 24;
                last = current;
            }
            key = chars[current] + key;
        }
        if (isWin8) key = key.Substring(1, last) + "N" + key.Substring(last + 1);
        return key.Length != 25 ? null : string.Join("-", Enumerable.Range(0, 5).Select(i => key.Substring(i * 5, 5)));
    }

    private static void LicenseOfficeNames()
    {
        const string area = "Licenses · Office names";
        var cases = new (string edition, string releaseId, string product)[]
        {
            ("Office16O365HomePremR_Grace", "O365HomePremRetail", "Microsoft 365 Family / Personal"),
            ("Office16O365BusinessR_Subscription", "O365BusinessRetail", "Microsoft 365 Apps for business"),
            ("Office21ProPlus2021VL_KMS_Client_AE", "ProPlus2021Volume", "Office LTSC Professional Plus 2021"),
            ("Office19ProPlus2019VL_MAK_AE", "ProPlus2019Volume", "Office Professional Plus 2019"),
            ("Office16ProPlusR_Retail", "ProPlusRetail", "Office Professional Plus 2016"),
            ("Office21VisioPro2021R_Retail", "VisioPro2021Retail", "Visio Professional 2021"),
            ("Office16FooBarR_Retail", "FooBarRetail", "FooBarRetail")
        };
        var wrong = new List<string>();
        foreach (var (edition, releaseId, product) in cases)
        {
            var id = LicenseKeyService.SppSkuToReleaseId(edition);
            var name = LicenseKeyService.OfficeProductName(id);
            if (id != releaseId || name != product) wrong.Add($"{edition} → {id} → {name}");
        }
        DfCheck(area, wrong.Count == 0, wrong.Count == 0 ? $"{cases.Length} Windows licensing edition names map to product names (an unknown one is left as it is)" : string.Join("; ", wrong));
        DfCheck(area, LicenseKeyService.OfficeEdition("Office 16, Office16O365HomePremR_Grace edition") == "Office16O365HomePremR_Grace",
            "the edition is taken out of \"Office 16, … edition\"");
        var channels = new (string description, string channel)[]
        {
            ("Office 16, RETAIL(Grace) channel", "Retail (grace)"), ("Office 21, VOLUME_KMSCLIENT channel", "Volume (KMS)"),
            ("Office 19, VOLUME_MAK channel", "Volume (MAK)"), ("Office 16, TIMEBASED_SUB channel", "Subscription"), ("Office 16, RETAIL channel", "Retail")
        };
        var badChannel = channels.Where(c => LicenseKeyService.Channel(c.description) != c.channel).Select(c => c.description + " → " + LicenseKeyService.Channel(c.description)).ToList();
        DfCheck(area, badChannel.Count == 0, badChannel.Count == 0 ? "channel descriptions read as Retail / Volume (KMS) / Volume (MAK) / Subscription, grace marked" : string.Join("; ", badChannel));
    }

    private static string OfficeLicenseFile(string releaseId, string status, DateTime notAfter, bool trial)
    {
        var inner = $"{{\"ProductReleaseId\":\"{releaseId}\",\"LicenseType\":\"Subscription\",\"Status\":\"{status}\",\"IsTrial\":{(trial ? "true" : "false")}," +
                    $"\"MaxDevicesAllowed\":5,\"ExpiresOn\":\"\",\"Metadata\":{{\"NotAfter\":\"{notAfter.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}\",\"RenewAfter\":\"{DateTime.UtcNow.AddDays(3):yyyy-MM-ddTHH:mm:ssZ}\"}}}}";
        return $"{{\"License\":\"{Convert.ToBase64String(Encoding.UTF8.GetBytes(inner))}\",\"Certificate\":\"x\",\"Signature\":\"y\"}}";
    }

    private static void LicenseOfficeFile()
    {
        const string area = "Licenses · Microsoft 365 file";
        var active = LicenseKeyService.ParseOfficeLicense(OfficeLicenseFile("O365ProPlusRetail", "Provisioned", DateTime.Now.AddDays(60), false));
        DfCheck(area, active is { item: { Kind: LicenseKind.Subscription, Status: "Active", Severity: RowStatus.Good, Product: "Microsoft 365 Apps for enterprise" } } &&
                      active.Value.item.Details.Any(d => d.Label == "Devices allowed" && d.Value == "5") && active.Value.item.Details.Any(d => d.Label == "Cached license valid until"),
            $"a provisioned license: {active?.item.Product} · {active?.item.Status} · {active?.item.Details.Count} detail(s)");
        var lapsed = LicenseKeyService.ParseOfficeLicense(OfficeLicenseFile("O365BusinessRetail", "Provisioned", DateTime.Now.AddDays(-2), true));
        DfCheck(area, lapsed is { item: { Severity: RowStatus.Warning, License: "Subscription (trial)" } } && lapsed.Value.item.Status.Contains("lapsed"),
            $"a trial whose cached copy ran out two days ago → {lapsed?.item.License} · {lapsed?.item.Status}");
        DfCheck(area, LicenseKeyService.ParseOfficeLicense("{\"License\":\"not base64!\"}") is null && LicenseKeyService.ParseOfficeLicense("garbage") is null &&
                      LicenseKeyService.ParseOfficeLicense("") is null,
            "a damaged or foreign file is ignored, not misread");
    }

    private static void LicenseOther()
    {
        const string area = "Licenses · other products";
        var rar = LicenseKeyService.ParseRarReg("RAR registration data\r\nJane Example\r\nSingle PC usage license\r\nUID=0123456789abcdef\r\n641221225000abcdef\r\n");
        DfCheck(area, rar is { name: "Jane Example", type: "Single PC usage license" } && LicenseKeyService.ParseRarReg("hello\nworld\n!") is null,
            "a WinRAR registration file gives who it is registered to and the license type; other text is ignored");

        var full = new LicenseItem { Product = "Office Professional Plus 2021", Kind = LicenseKind.ProductKey, Key = "FXYTK-NJJ8C-GB6DW-3DYQT-6F7TH", FoundIn = "registry" };
        var partial = new LicenseItem
        {
            Product = "Office LTSC Professional Plus 2021", Kind = LicenseKind.PartialKey, Key = "XXXXX-XXXXX-XXXXX-XXXXX-6F7TH", Status = "Licensed (activated)",
            Severity = RowStatus.Good, License = "Volume (KMS)", FoundIn = "Windows licensing"
        };
        partial.Details.Add(("KMS server", "kms.example.test"));
        var grace = new LicenseItem { Product = "Microsoft 365 Family / Personal", Kind = LicenseKind.PartialKey, Key = "XXXXX-XXXXX-XXXXX-XXXXX-KHGM9", IsPlaceholder = true, FoundIn = "Windows licensing" };
        var merged = LicenseKeyService.Merge(new List<LicenseItem> { grace, partial, full });
        DfCheck(area, merged.Count == 2 && merged[0] == full && full.Status == "Licensed (activated)" && full.License == "Volume (KMS)" &&
                      full.Details.Any(d => d.Label == "KMS server") && merged[1].IsPlaceholder,
            "a full registry key takes the activation state of its partial copy in Windows licensing, and the grace placeholder sorts last");
    }

    private static void LicenseLive(SystemProfile profile)
    {
        const string area = "Licenses · live";
        var notes = new List<string>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var live = LicenseKeyService.Collect(notes);
        Info(area, $"read in {sw.ElapsedMilliseconds} ms: {live.Count} license(s) · " +
                   string.Join(", ", live.GroupBy(l => l.Kind).Select(g => $"{g.Key} {g.Count()}")));
        foreach (var n in notes) Info(area, "not read: " + n);
        foreach (var l in live)
            Info(area, $"{l.Product} · {(l.HasFullKey ? $"full key ({l.Key.Length} characters, not shown)" : l.KeyCell)} · {l.License} · {l.Status} · {l.FoundIn}");
        DfCheck(area, live.All(l => l.Product.Length > 0 && l.FoundIn.Length > 0), "every license names its product and where it was found");
        DfCheck(area, live.Where(l => l.IsPlaceholder).All(l => l.Severity == RowStatus.None),
            "Office's grace placeholder is never reported as a problem (" + live.Count(l => l.IsPlaceholder) + " on this PC)");

        var card = profile["software"]?.Cards.FirstOrDefault(c => c.Title == Collectors.SoftwareCollector.LicensesCardTitle);
        DfCheck(area, card is not null && (live.Count == 0 || card.Table?.Rows.Count == live.Count),
            $"the Software page has the {Collectors.SoftwareCollector.LicensesCardTitle} card with {card?.Table?.Rows.Count ?? 0} row(s)");

        // No full key may reach the diagnostics log.
        Log.Flush();
        var logFile = Log.CurrentFile;
        if (logFile.Length > 0 && File.Exists(logFile))
        {
            string text;
            using (var fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(fs))
                text = reader.ReadToEnd();
            var leaked = live.Where(l => l.HasFullKey && text.Contains(l.Key, StringComparison.OrdinalIgnoreCase)).ToList();
            DfCheck(area, leaked.Count == 0, leaked.Count == 0 ? "no full key or serial appears in the diagnostics log" : $"{leaked.Count} full key(s) found in the log");
        }
    }
}
