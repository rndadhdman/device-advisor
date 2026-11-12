using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.Services.Drivers;
using DeviceAdvisor.ViewModels;
using DeviceAdvisor.ViewModels.Apps;

namespace DeviceAdvisor.Services;

/// <summary>
/// Driver Finder self-test: version comparison, vendor normalisation, hardware-id parsing, the matcher on synthetic
/// devices and offers, the download host allow-list, the saved report (no serial number in it), the backup parsers,
/// every source's own offline SelfCheck, the page shell and its blades, and a live (read-only) device inventory.
/// Nothing here touches the network.
/// </summary>
public static partial class SelfTest
{
    private static void DriverFinderTests(MainViewModel vm)
    {
        DfGuarded("Driver Finder · versions", DriverVersions);
        DfGuarded("Driver Finder · identity", DriverIdentity);
        DfGuarded("Driver Finder · hardware ids", DriverHardwareIds);
        DfGuarded("Driver Finder · matcher", DriverMatcherChecks);
        DfGuarded("Driver Finder · safety", DriverSafetyChecks);
        DfGuarded("Driver Finder · saved report", DriverSavedReport);
        DfGuarded("Driver Finder · backups", DriverBackupParsers);
        DfGuarded("Driver Finder · backups elsewhere", DriverBackupFolders);
        DfGuarded("Driver Finder · sources", DriverSourceSelfChecks);
        DfGuarded("Driver Finder · shell", () => DriverFinderShell(vm));
        DfGuarded("Driver Finder · live inventory", DriverLiveInventory);
    }

    private static void DfGuarded(string area, Action test)
    {
        try
        {
            test();
        }
        catch (Exception ex)
        {
            Fail(area, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void DfCheck(string area, bool ok, string detail)
    {
        if (ok) Pass(area, detail);
        else Fail(area, detail);
    }

    // ---- backups on a flash drive / from another PC ---------------------------------------------------------------
    /// <summary>
    /// Load backup from folder…: a backup folder with a manifest (made on another PC), a drive-like folder holding
    /// backups one and two levels down, a loose folder of .inf files, an empty folder, and the external list with a
    /// folder that is not there. Seeded in a temp folder; nothing is installed.
    /// </summary>
    private static void DriverBackupFolders()
    {
        const string area = "Driver Finder · backups elsewhere";
        var drive = TempDir("df-backups");
        try
        {
            // A backup made on another PC, saved one level down ("E:\Driver backup - OTHERPC - …").
            var other = Path.Combine(drive, "Driver backup - OTHERPC - 2026-11-01 0900");
            Directory.CreateDirectory(Path.Combine(other, "oem12_iigd_dch"));
            File.WriteAllText(Path.Combine(other, "oem12_iigd_dch", "iigd_dch.inf"), "[Version]\r\nClass=Display\r\nProvider=Intel\r\nDriverVer=07/10/2024,31.0.101.5590\r\n");
            File.WriteAllText(Path.Combine(other, "manifest.json"),
                "{\"app\":\"app-drivers\",\"runId\":\"20261101-090000-abcdef\",\"created\":\"2026-11-01T09:00:00\",\"machineName\":\"OTHERPC\",\"systemModel\":\"Dell Inc. Latitude 7440\",\"packageCount\":1,\"reason\":\"Manual backup\"," +
                "\"entries\":[{\"publishedName\":\"oem12.inf\",\"originalName\":\"iigd_dch.inf\",\"provider\":\"Intel\",\"className\":\"Display\",\"version\":\"31.0.101.5590\",\"subFolder\":\"oem12_iigd_dch\",\"devices\":[\"Intel Iris Xe\"]}]}");

            // Another one two levels down ("E:\Backups\Laptop\…").
            var deeper = Path.Combine(drive, "Backups", "Laptop");
            Directory.CreateDirectory(deeper);
            File.WriteAllText(Path.Combine(deeper, "manifest.json"),
                "{\"app\":\"app-drivers\",\"created\":\"2026-10-01T09:00:00\",\"machineName\":\"" + Environment.MachineName + "\",\"packageCount\":0,\"entries\":[]}");

            var atBackup = DriverBackupService.LoadFromFolder(other);
            DfCheck(area, atBackup.Count == 1 && atBackup[0].IsFromOtherPc && atBackup[0].IsExternal && !atBackup[0].IsLooseFolder && atBackup[0].Entries.Count == 1,
                $"picking the backup's own folder finds it: {atBackup.Count} backup(s), from another PC {atBackup.FirstOrDefault()?.IsFromOtherPc}, external {atBackup.FirstOrDefault()?.IsExternal}");

            var atDrive = DriverBackupService.LoadFromFolder(drive);
            DfCheck(area, atDrive.Count == 2 && atDrive[0].MachineName == "OTHERPC" && atDrive.Any(b => !b.IsFromOtherPc),
                $"picking the drive finds backups one and two levels down, newest first: {string.Join(", ", atDrive.Select(b => b.MachineName + " " + b.Created.ToString("yyyy-MM-dd")))}");

            // A loose folder of driver files (no manifest), e.g. a vendor's extracted driver.
            var loose = Path.Combine(drive, "loose");
            Directory.CreateDirectory(Path.Combine(loose, "sub"));
            File.WriteAllText(Path.Combine(loose, "sub", "rt640x64.inf"), "; Realtek\r\n[Version]\r\nSignature=\"$Windows NT$\"\r\nClass=Net\r\nProvider=%Realtek%\r\nDriverVer=10/03/2025,10.79.50.1003 ; comment\r\n[Manufacturer]\r\n");
            var looseFound = DriverBackupService.LoadFromFolder(loose);
            var e = looseFound.FirstOrDefault()?.Entries.FirstOrDefault();
            DfCheck(area, looseFound.Count == 1 && looseFound[0].IsLooseFolder && e is { ClassName: "Net", Version: "10.79.50.1003", SubFolder: "sub" } && e.Date == new DateTime(2025, 10, 3),
                $"a loose folder of .inf files loads as a backup: {looseFound.FirstOrDefault()?.PackageCount} package(s), {e?.ClassName} {e?.Version} {e?.Date:yyyy-MM-dd} in \"{e?.SubFolder}\"");

            var empty = Path.Combine(drive, "empty");
            Directory.CreateDirectory(empty);
            DfCheck(area, DriverBackupService.LoadFromFolder(empty).Count == 0, "an empty folder finds nothing (the page then says what to pick)");

            var missing = Path.Combine(drive, "unplugged");
            var listed = DriverBackupService.ListBackups(new[] { other, missing, other });
            var gone = listed.FirstOrDefault(b => b.Folder == missing);
            DfCheck(area, listed.Count(b => b.Folder == other) == 1 && gone is { IsExternal: true, PackageCount: 0 },
                "the Backups list shows remembered external backups once, and one whose drive is unplugged as not available: " + gone?.Reason);

            DfCheck(area, !DriverBackupService.IsUnderRoot(other) && DriverBackupService.IsUnderRoot(Path.Combine(DriverBackupService.Root, "x")),
                "backups outside the app's folder are told apart from its own (Delete only recycles its own; others are taken off the list)");
            var name = DriverBackupService.ExternalFolderName(new DateTime(2026, 11, 11, 9, 30, 0));
            DfCheck(area, name == "Driver backup - " + Environment.MachineName + " - 2026-11-11 0930", "a backup saved to a chosen folder is named \"" + name + "\"");
        }
        finally
        {
            TryDeleteDir(drive);
        }
    }

    // ---- DriverVersion --------------------------------------------------------------------------------------------
    private static void DriverVersions()
    {
        const string area = "Driver Finder · versions";
        var cases = new (string A, string B, int? Expected, string What)[]
        {
            ("A23", "A21", 1, "Dell A-number"),
            ("A09", "A10", -1, "Dell A-number across a digit"),
            ("31.0.101.5590", "31.0.101.5382", 1, "dotted"),
            ("1.2", "1.2.0", 0, "dotted, missing part is 0"),
            ("1.10.0", "1.9.3", 1, "dotted, numeric not text"),
            ("N2XET45W", "N2XET41W (1.31)", 1, "Lenovo prefix"),
            ("F.60", "F.52", 1, "HP F.xx"),
            ("v2.3", "2.3", 0, "v prefix"),
            ("A23", "1.4.2", null, "incomparable shapes")
        };
        foreach (var (a, b, expected, what) in cases)
        {
            var got = DriverVersion.Compare(a, b);
            var ok = expected is null ? got is null : got is not null && Math.Sign(got.Value) == expected;
            DfCheck(area, ok, $"{what}: Compare(\"{a}\", \"{b}\") = {(got is null ? "null" : Math.Sign(got.Value).ToString())} (expected {(expected is null ? "null" : expected.ToString())})");
        }
        var nv = DriverVersion.NvidiaMarketingFromWindows("32.0.15.6636");
        DfCheck(area, nv == "566.36", $"NVIDIA 32.0.15.6636 → \"{nv}\" (expected 566.36)");
        var dated = DriverVersion.IsNewer("A23", new DateTime(2025, 3, 1), "1.4.2", new DateTime(2024, 1, 1));
        var sameDay = DriverVersion.IsNewer("A23", new DateTime(2025, 3, 1), "1.4.2", new DateTime(2025, 2, 28));
        DfCheck(area, dated && !sameDay, $"incomparable versions fall back to dates with a 2-day margin (14 months: {dated}, 1 day: {sameDay})");
    }

    // ---- SystemIdentity -------------------------------------------------------------------------------------------
    private static void DriverIdentity()
    {
        const string area = "Driver Finder · identity";
        var table = new (string Raw, OemVendor Expected)[]
        {
            ("Dell Inc.", OemVendor.Dell), ("Alienware", OemVendor.Dell), ("HP", OemVendor.HP), ("Hewlett-Packard", OemVendor.HP),
            ("LENOVO", OemVendor.Lenovo), ("Microsoft Corporation", OemVendor.Microsoft), ("ASUSTeK COMPUTER INC.", OemVendor.Asus),
            ("Acer", OemVendor.Acer), ("Micro-Star International Co., Ltd.", OemVendor.Msi), ("SAMSUNG ELECTRONICS CO., LTD.", OemVendor.Samsung),
            ("Dynabook Inc.", OemVendor.Dynabook), ("TOSHIBA", OemVendor.Dynabook), ("Gigabyte Technology Co., Ltd.", OemVendor.Gigabyte),
            ("Razer", OemVendor.Razer), ("Apple Inc.", OemVendor.Apple), ("ASRock", OemVendor.AsRock), ("System manufacturer", OemVendor.Unknown),
            ("To Be Filled By O.E.M.", OemVendor.Unknown), ("Default string", OemVendor.Unknown), ("", OemVendor.Unknown), ("Framework", OemVendor.Other)
        };
        var wrong = table.Where(t => SystemIdentityReader.Normalize(t.Raw) != t.Expected)
            .Select(t => $"\"{t.Raw}\" → {SystemIdentityReader.Normalize(t.Raw)} (expected {t.Expected})").ToList();
        DfCheck(area, wrong.Count == 0, wrong.Count == 0 ? $"all {table.Length} manufacturer strings normalise as expected" : string.Join("; ", wrong));

        var custom = SystemIdentityReader.FromValues("System manufacturer", "System Product Name", "ASUSTeK COMPUTER INC.", "ROG STRIX B650E-F GAMING WIFI");
        DfCheck(area, custom.IsCustomBuild && custom.Vendor == OemVendor.Unknown && custom.BoardVendor == OemVendor.Asus,
            $"white-box PC: custom build {custom.IsCustomBuild}, vendor {custom.Vendor}, board {custom.BoardVendor}, \"{custom.DisplayName}\"");
        var msi = SystemIdentityReader.FromValues("Micro-Star International Co., Ltd.", "MS-7E71", "Micro-Star International Co., Ltd.", "PRO B850M-VC EVO WIFI6E (MS-7E71)", sku: "To be filled by O.E.M.");
        DfCheck(area, msi.IsCustomBuild && msi.Vendor == OemVendor.Msi && msi.BoardVendor == OemVendor.Msi,
            $"MSI desktop board: custom build {msi.IsCustomBuild}, vendor {msi.Vendor}, board {msi.BoardVendor}");
        var lenovo = SystemIdentityReader.FromValues("LENOVO", "20XWCTO1WW", "LENOVO", "20XWCTO1WW", productVersion: "ThinkPad X1 Carbon Gen 9");
        DfCheck(area, lenovo.LenovoMachineType == "20XW" && !lenovo.IsCustomBuild && lenovo.DisplayName.Contains("ThinkPad X1 Carbon Gen 9"),
            $"Lenovo: machine type \"{lenovo.LenovoMachineType}\", \"{lenovo.DisplayName}\"");
        var dell = SystemIdentityReader.FromValues("Dell Inc.", "Latitude 7440", "Dell Inc.", "0C05", sku: "0C05");
        DfCheck(area, dell.Vendor == OemVendor.Dell && !dell.IsCustomBuild && dell.LenovoMachineType.Length == 0,
            $"Dell: vendor {dell.Vendor}, custom build {dell.IsCustomBuild}, \"{dell.DisplayName}\"");
    }

    // ---- hardware ids ---------------------------------------------------------------------------------------------
    private static void DriverHardwareIds()
    {
        const string area = "Driver Finder · hardware ids";
        var cases = new (string Id, string Ven, string Dev, string Sub, string Rev)[]
        {
            (@"PCI\VEN_8086&DEV_A7A0&SUBSYS_0C051028&REV_04", "8086", "A7A0", "0C051028", "04"),
            (@"USB\VID_046D&PID_C52B&REV_1211", "046D", "C52B", "", "1211"),
            (@"USB\VID_0BDA&PID_8771&MI_00", "0BDA", "8771", "", ""),
            (@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0257&SUBSYS_10280C05&REV_1000", "10EC", "0257", "10280C05", "1000"),
            (@"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002046D_PID&B023", "046D", "B023", "", ""),
            (@"ACPI\VEN_INT&DEV_33A0", "", "", "", "")
        };
        foreach (var (id, ven, dev, sub, rev) in cases)
        {
            var p = DeviceInventory.ParseIds(id);
            DfCheck(area, p.Vendor == ven && p.Product == dev && p.Subsystem == sub && p.Revision == rev,
                $"{id} → ven \"{p.Vendor}\" dev \"{p.Product}\" subsys \"{p.Subsystem}\" rev \"{p.Revision}\"");
        }

        var plumbing = new[] { @"ROOT\SYSTEM\0000", @"SWD\MMDEVAPI\{0.0.0.00000000}.{ABC}", @"STORAGE\VOLUME\{X}#0000", @"ACPI\GENUINEINTEL_-_INTEL64\_0", @"UMB\UMB\1&841921D&0&WPDBUSENUM", @"{5D624F94-8850-40C3-A3FA-A4FD2080BAF3}\VWIFIMP_WFD\5&1" };
        var notPlumbing = new[] { @"PCI\VEN_8086&DEV_A7A0\3&11583659&0&10", @"USB\VID_046D&PID_C52B\5&2", @"DISPLAY\DELA1A2\4&1", @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0257\4&2" };
        var p1 = plumbing.Where(i => !DeviceInventory.Create(i, "x", "System", Array.Empty<string>()).IsSystemPlumbing).ToList();
        var p2 = notPlumbing.Where(i => DeviceInventory.Create(i, "x", "Display", Array.Empty<string>()).IsSystemPlumbing).ToList();
        DfCheck(area, p1.Count == 0 && p2.Count == 0, p1.Count + p2.Count == 0
            ? $"{plumbing.Length} system-plumbing ids flagged, {notPlumbing.Length} hardware ids not"
            : "misclassified: " + string.Join(", ", p1.Concat(p2)));

        var nodriver = DeviceInventory.Create(@"USB\VID_0BDA&PID_8771\1", "Unknown device", "", new[] { @"usb\vid_0bda&pid_8771" }, problemCode: 28);
        var inbox = DeviceInventory.Create(@"PCI\VEN_1022&DEV_43EE\1", "USB host", "USB", new[] { @"PCI\VEN_1022&DEV_43EE" }, driverVersion: "10.0.26100.1", provider: "Microsoft", infName: "usbxhci.inf");
        var oem = DeviceInventory.Create(@"PCI\VEN_10DE&DEV_2684\1", "NVIDIA GeForce RTX 4090", "Display", new[] { @"PCI\VEN_10DE&DEV_2684" }, driverVersion: "32.0.15.6636", provider: "NVIDIA", infName: "oem42.inf");
        DfCheck(area, nodriver.HasNoDriver && nodriver.Bus == DeviceBus.Usb && nodriver.HardwareIds[0] == @"USB\VID_0BDA&PID_8771"
                    && inbox.IsInboxDriver && !inbox.IsThirdPartyPackage && oem.IsThirdPartyPackage && !oem.IsInboxDriver && oem.Bus == DeviceBus.Pci,
            $"problem 28 → no driver ({nodriver.Status}); ids upper-cased; usbxhci.inf/Microsoft → inbox; oem42.inf → third-party package");

        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <PnpUtil Version="10.0.26300" Command="/enum-devices /disconnected /deviceids /format xml">
                <Device InstanceId="USB\VID_0BDA&amp;PID_9210\01293805175C">
                    <DeviceDescription>USB Mass Storage Device</DeviceDescription>
                    <ClassName>USB</ClassName>
                    <ManufacturerName>Compatible USB storage device</ManufacturerName>
                    <Status>Disconnected</Status>
                    <DriverName>usbstor.inf</DriverName>
                    <HardwareIds>
                        <HardwareId>USB\VID_0BDA&amp;PID_9210&amp;REV_2001</HardwareId>
                        <HardwareId>USB\VID_0BDA&amp;PID_9210</HardwareId>
                    </HardwareIds>
                    <CompatibleIds>
                        <CompatibleId>USB\Class_08&amp;SubClass_06&amp;Prot_50</CompatibleId>
                    </CompatibleIds>
                </Device>
                <Device InstanceId="STORAGE\Volume\{7870116a}#0000000000004400">
                    <DeviceDescription>Volume</DeviceDescription>
                    <ClassName>Volume</ClassName>
                    <Status>Disconnected</Status>
                    <DriverName>volume.inf</DriverName>
                </Device>
            </PnpUtil>
            """;
        var parsed = DeviceInventory.ParsePnputilDevices(xml);
        foreach (var d in parsed) DeviceInventory.Finish(d);
        DfCheck(area, parsed.Count == 2 && !parsed[0].IsPresent && parsed[0].VendorId == "0BDA" && parsed[0].ProductId == "9210"
                    && parsed[0].HardwareIds.Count == 2 && parsed[0].InfName == "usbstor.inf" && parsed[1].IsSystemPlumbing,
            $"pnputil /enum-devices XML: {parsed.Count} device(s), first {parsed.FirstOrDefault()?.Name} (present {parsed.FirstOrDefault()?.IsPresent}, " +
            $"{parsed.FirstOrDefault()?.VendorId}:{parsed.FirstOrDefault()?.ProductId}), volume flagged as plumbing");
    }

    // ---- DriverMatcher --------------------------------------------------------------------------------------------
    private static DriverOffer DfOffer(string source, string title, string version, params string[] hwids) => new()
    {
        SourceKey = source,
        SourceName = source,
        Title = title,
        Version = version,
        InstallKind = DriverInstallKind.Inf,
        DownloadUrl = "https://example.test/" + title.Replace(' ', '-') + ".zip",
        HardwareIds = hwids.ToList()
    };

    private static void DriverMatcherChecks()
    {
        const string area = "Driver Finder · matcher";
        var identity = SystemIdentityReader.FromValues("Dell Inc.", "Latitude 7440", "Dell Inc.", "0C05", biosVersion: "1.17.0", biosDate: new DateTime(2024, 5, 1));
        var gpu = DeviceInventory.Create(@"PCI\VEN_8086&DEV_A7A0&SUBSYS_0C051028&REV_04\3&1", "Intel Iris Xe Graphics", "Display",
            new[] { @"PCI\VEN_8086&DEV_A7A0&SUBSYS_0C051028&REV_04", @"PCI\VEN_8086&DEV_A7A0&SUBSYS_0C051028", @"PCI\VEN_8086&DEV_A7A0&CC_030000" },
            new[] { @"PCI\VEN_8086&DEV_A7A0&REV_04", @"PCI\VEN_8086&DEV_A7A0", @"PCI\VEN_8086&CC_030000" },
            driverVersion: "31.0.101.5382", driverDate: new DateTime(2024, 3, 1), provider: "Intel Corporation", infName: "oem12.inf");
        var wifi = DeviceInventory.Create(@"PCI\VEN_8086&DEV_51F1&SUBSYS_00948086\3&2", "Intel Wi-Fi 6E AX211", "Net",
            new[] { @"PCI\VEN_8086&DEV_51F1&SUBSYS_00948086" }, null, "23.40.0.4", new DateTime(2024, 2, 1), "Intel", "oem20.inf");
        var audio = DeviceInventory.Create(@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0257&SUBSYS_10280C05\4&1", "Realtek Audio", "MEDIA",
            new[] { @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0257&SUBSYS_10280C05" }, null, "6.0.9500.1", new DateTime(2023, 6, 1), "Realtek", "oem5.inf");
        var bt = DeviceInventory.Create(@"USB\VID_0BDA&PID_8771\1", "Unknown device", "", new[] { @"USB\VID_0BDA&PID_8771" }, problemCode: 28);
        var orphan = DeviceInventory.Create(@"USB\VID_1234&PID_5678\1", "Unknown device", "", new[] { @"USB\VID_1234&PID_5678" }, problemCode: 28);
        var cam = DeviceInventory.Create(@"USB\VID_0C45&PID_6A10&MI_00\6&1", "Integrated Webcam", "Camera", new[] { @"USB\VID_0C45&PID_6A10&MI_00" },
            null, "10.0.26100.1", null, "Microsoft", "usbvideo.inf");
        var plumbing = DeviceInventory.Create(@"ROOT\SYSTEM\0000", "Plug and Play Software Device Enumerator", "System", Array.Empty<string>());
        var devices = new List<DeviceRecord> { gpu, wifi, audio, bt, orphan, cam, plumbing };

        var subsys = DfOffer("dell", "Intel Graphics (Dell)", "31.0.101.5000", @"PCI\VEN_8086&DEV_A7A0&SUBSYS_0C051028");
        var generic = DfOffer("intel", "Intel Graphics (generic)", "31.0.101.5590", @"PCI\VEN_8086&DEV_A7A0");
        var wifiOld = DfOffer("intel", "Intel Wi-Fi", "23.60.0.10", @"PCI\VEN_8086&DEV_51F1&SUBSYS_00948086");
        var wifiNew = DfOffer("dell", "Intel Wi-Fi (Dell)", "23.70.0.2", @"PCI\VEN_8086&DEV_51F1&SUBSYS_00948086");
        var wifiTie = DfOffer("wu", "Intel - Net - 23.70.0.2", "23.70.0.2", @"PCI\VEN_8086&DEV_51F1&SUBSYS_00948086");
        wifiTie.InstallKind = DriverInstallKind.WindowsUpdate;
        var btDriver = DfOffer("dell", "Realtek Bluetooth", "1.10.1060.3000", @"USB\VID_0BDA&PID_8771");
        var audioHint = DfOffer("dell", "Realtek High Definition Audio", "6.0.9600.1");
        audioHint.VendorIdHint = "10EC";
        audioHint.ClassHint = "Sound";
        var camWu = DfOffer("wu", "Sonix - Camera - 10.0.26100.5000", "10.0.26100.5000");
        camWu.InstallKind = DriverInstallKind.WindowsUpdate;
        camWu.ForInstanceIds.Add(cam.InstanceId);
        var bios = DfOffer("dell", "Dell Latitude 7440 System BIOS", "1.19.0");
        bios.Category = DriverCategory.Bios;
        var utility = DfOffer("dell", "Dell Command | Update", "5.4.0");
        utility.Category = DriverCategory.Application;
        var elsewhere = DfOffer("dell", "Driver for hardware this PC lacks", "9.9", @"PCI\VEN_10DE&DEV_9999");
        var offers = new List<DriverOffer> { subsys, generic, wifiOld, wifiNew, wifiTie, btDriver, audioHint, camWu, bios, utility, elsewhere };
        var priority = new Dictionary<string, int> { ["wu"] = 10, ["dell"] = 20, ["intel"] = 30 };

        var findings = DriverMatcher.Match(identity, devices, offers, priority);
        DriverFinding? For(DeviceRecord d) => findings.FirstOrDefault(f => ReferenceEquals(f.Device, d));

        var g = For(gpu);
        DfCheck(area, g is not null && ReferenceEquals(g.Best, subsys) && g.MatchedBy.StartsWith("hardware id") && g.Offers.Count == 2 && g.Status == FindingStatus.InstalledIsNewer,
            $"a hardware-id match beats a newer compatible-id match: best {g?.Best?.Title} ({g?.MatchedBy}), {g?.Offers.Count} offer(s), status {g?.Status}");
        var w = For(wifi);
        DfCheck(area, w is not null && w.Best?.Version == "23.70.0.2" && w.Best.SourceKey == "wu" && w.Status == FindingStatus.UpdateAvailable,
            $"the newest offer wins, and a version tie goes to the lower Priority: best {w?.Best?.SourceKey} {w?.Best?.Version}, status {w?.Status} — \"{w?.Summary}\"");
        var b = For(bt);
        var o = For(orphan);
        DfCheck(area, b?.Status == FindingStatus.NoDriverInstalled && o?.Status == FindingStatus.MissingNoOffer,
            $"no driver + offer → {b?.Status}; no driver, no offer → {o?.Status} — \"{o?.Summary}\"");
        var a = For(audio);
        DfCheck(area, a is not null && ReferenceEquals(a.Best, audioHint) && a.MatchedBy.Contains("vendor 10EC") && a.Status == FindingStatus.UpdateAvailable,
            $"vendor + class hint pairs with the Realtek audio device: {a?.MatchedBy}, status {a?.Status}");
        var c = For(cam);
        DfCheck(area, c is not null && ReferenceEquals(c.Best, camWu) && c.Status == FindingStatus.UpdateAvailable,
            $"an exact instance id (Windows Update) pairs with the camera: {c?.MatchedBy}, status {c?.Status}");
        var biosFinding = findings.FirstOrDefault(f => f.Device is null && f.Best?.Category == DriverCategory.Bios);
        DfCheck(area, biosFinding is { Status: FindingStatus.UpdateAvailable, InstalledVersion: "1.17.0" },
            $"BIOS 1.19.0 vs installed 1.17.0 → {biosFinding?.Status} — \"{biosFinding?.Summary}\"");
        var system = findings.Where(f => f.Device is null && f.Status == FindingStatus.SystemPackage).ToList();
        DfCheck(area, system.Count == 1 && ReferenceEquals(system[0].Best, utility),
            $"model-level packages: {system.Count} ({string.Join(", ", system.Select(s => s.Title))}); the offer for absent hardware is dropped");
        DfCheck(area, For(plumbing) is null && findings.Count(f => f.Device is not null) == devices.Count - 1,
            $"one finding per non-plumbing device ({findings.Count(f => f.Device is not null)} of {devices.Count} devices; system plumbing skipped)");

        var dellBios = SystemIdentityReader.FromValues("Dell Inc.", "OptiPlex 7010", biosVersion: "A21");
        var aBios = DfOffer("dell", "OptiPlex 7010 BIOS", "A23");
        aBios.Category = DriverCategory.Bios;
        var aOld = DfOffer("dell", "OptiPlex 7010 BIOS", "A20");
        aOld.Category = DriverCategory.Bios;
        var r1 = DriverMatcher.Match(dellBios, Array.Empty<DeviceRecord>(), new[] { aBios }).Single();
        var r2 = DriverMatcher.Match(dellBios, Array.Empty<DeviceRecord>(), new[] { aOld }).Single();
        DfCheck(area, r1.Status == FindingStatus.UpdateAvailable && r2.Status == FindingStatus.InstalledIsNewer,
            $"Dell A-number BIOS: A23 over A21 → {r1.Status}; A20 under A21 → {r2.Status}");
    }

    // ---- safety: hosts, hashes, signatures, sanitising -----------------------------------------------------------
    private sealed class FakeSource : IDriverSource
    {
        public FakeSource(string[] hosts) => AllowedDownloadHosts = hosts;
        public string Key => "selftest-fake";
        public string Name => "Self-test source";
        public string Description => "";
        public int Priority => 99;
        public IReadOnlyList<string> AllowedDownloadHosts { get; }
        public string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices) => null;
        public Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct) => Task.FromResult(new DriverSourceResult());
    }

    private static void DriverSafetyChecks()
    {
        const string area = "Driver Finder · safety";
        var rules = new[] { ".dell.com", "dl.dell.com" };
        var cases = new (string Url, bool Expected)[]
        {
            ("https://downloads.dell.com/FOLDER/x.exe", true), ("https://dell.com/x", true), ("https://dl.dell.com/x", true),
            ("http://downloads.dell.com/x.exe", false), ("https://dell.com.evil.example/x", false), ("https://evil-dell.com/x", false),
            ("ftp://downloads.dell.com/x", false), ("not a url", false)
        };
        var wrong = cases.Where(c => DriverHttp.IsAllowedHost(c.Url, rules) != c.Expected).Select(c => c.Url).ToList();
        DfCheck(area, wrong.Count == 0, wrong.Count == 0 ? $"host allow-list: {cases.Length} URLs judged right (HTTPS only, exact or .suffix, no look-alikes)" : "wrong: " + string.Join(", ", wrong));

        var fake = new FakeSource(new[] { ".example.test" });
        var result = new DriverSourceResult
        {
            Offers =
            {
                DfOffer("x", "good", "1.0", "pci\\ven_1111&dev_2222"),
                new DriverOffer { Title = "plain http", DownloadUrl = "http://example.test/a.exe", InstallKind = DriverInstallKind.Exe },
                new DriverOffer { Title = "other host", DownloadUrl = "https://elsewhere.example/a.exe", InstallKind = DriverInstallKind.Exe, InfoUrl = "http://example.test/page" }
            }
        };
        DriverFinderService.Sanitise(fake, result);
        var good = result.Offers[0];
        DfCheck(area, good.SourceKey == fake.Key && good.DownloadUrl.Length > 0 && good.HardwareIds[0] == "PCI\\VEN_1111&DEV_2222"
                    && result.Offers.Skip(1).All(o => o.DownloadUrl.Length == 0 && o.InstallKind == DriverInstallKind.Manual) && result.Offers[2].InfoUrl.Length == 0,
            "the core drops download links that are not HTTPS on the source's hosts (the offer becomes a page link) and plain-http pages");
        DfCheck(area, DriverInstaller.CheckUrl(new DriverOffer { SourceKey = "no-such-source", DownloadUrl = "https://example.test/x.exe" }) is not null,
            "a download from an unknown source is refused (its hosts cannot be checked)");

        var dir = TempDir("drivers-safety");
        try
        {
            var file = Path.Combine(dir, "payload.zip");
            File.WriteAllBytes(file, new byte[] { 1, 2, 3, 4, 5 });
            var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            var okHash = DriverInstaller.VerifyHash(file, new DriverOffer { Sha256 = sha.ToLowerInvariant() });
            var badHash = DriverInstaller.VerifyHash(file, new DriverOffer { Sha256 = new string('0', 64) });
            var noHash = DriverInstaller.VerifyHash(file, new DriverOffer());
            DfCheck(area, okHash is { Checked: true, Ok: true } && badHash is { Checked: true, Ok: false } && !noHash.Checked,
                $"hash check: matching SHA-256 passes, a wrong one fails ({badHash.Detail}), no hash is reported as unchecked");

            var exe = Path.Combine(dir, "unsigned.exe");
            File.WriteAllBytes(exe, new byte[] { (byte)'M', (byte)'Z', 0, 0, 0, 0 });
            var sig = DriverInstaller.VerifySignature(exe);
            DfCheck(area, !sig.Trusted, $"an unsigned .exe is not trusted: {sig.Text}");
            var handled = new[]
            {
                DriverInstaller.HandlingFor("a.EXE", DriverInstallKind.Zip), DriverInstaller.HandlingFor("a.ashx", DriverInstallKind.Exe),
                DriverInstaller.HandlingFor("a.bin", DriverInstallKind.Msi), DriverInstaller.HandlingFor("a", DriverInstallKind.Inf)
            };
            DfCheck(area, handled.SequenceEqual(new[] { ".exe", ".exe", ".msi", ".zip" }),
                "files are handled by extension, or by the offer's kind when the extension says nothing: " + string.Join(", ", handled));
        }
        finally
        {
            TryDeleteDir(dir);
        }

        var headers = DriverInstaller.DownloadHeadersOf(new DriverOffer { Payload = new Drivers.Sources.DownloadHeaders(new Dictionary<string, string> { ["Referer"] = "https://www.amd.com/" }) });
        DfCheck(area, headers is not null && headers["referer"] == "https://www.amd.com/" && DriverInstaller.DownloadHeadersOf(new DriverOffer { Payload = new object() }) is null,
            "the AMD source's DownloadHeaders payload reaches the downloader: Referer " + (headers?["Referer"] ?? "(missing)"));

        var wuOffer = new DriverOffer { InstallKind = DriverInstallKind.WindowsUpdate, Title = "x" };
        var finding = new DriverFinding { Offers = { wuOffer }, Status = FindingStatus.UpdateAvailable };
        var bios = new DriverFinding { Offers = { new DriverOffer { Category = DriverCategory.Bios, InstallKind = DriverInstallKind.Exe, DownloadUrl = "https://example.test/b.exe" } } };
        DfCheck(area, DriverInstaller.InstallRefusal(finding, false, true) is not null && DriverInstaller.InstallRefusal(bios, false, false) is not null
                    && DriverInstaller.InstallRefusal(bios, true, false) is null,
            "a Windows Update row from the saved report and a BIOS row with firmware installs off are refused; BIOS is allowed once turned on");
    }

    // ---- the saved report -----------------------------------------------------------------------------------------
    private static void DriverSavedReport()
    {
        const string area = "Driver Finder · saved report";
        var identity = SystemIdentityReader.FromValues("Dell Inc.", "Latitude 7440");
        identity.SerialNumber = "SELFTESTSERIAL42";
        var device = DeviceInventory.Create(@"PCI\VEN_8086&DEV_A7A0\1", "GPU", "Display", new[] { @"PCI\VEN_8086&DEV_A7A0" }, driverVersion: "1.0");
        var offer = DfOffer("wu", "GPU driver", "2.0", @"PCI\VEN_8086&DEV_A7A0");
        offer.Payload = new object();
        var scan = new DriverScanResult
        {
            Identity = identity,
            Devices = { device },
            Findings = DriverMatcher.Match(identity, new[] { device }, new[] { offer }),
            Sources = { new DriverSourceResult { SourceKey = "wu", SourceName = "Windows Update", Ok = true, Offers = { offer } } },
            Started = DateTime.Now.AddMinutes(-1),
            Finished = DateTime.Now
        };
        var json = DriverFinderService.Serialize(scan);
        var back = DriverFinderService.Deserialize(json);
        DfCheck(area, !json.Contains("SELFTESTSERIAL42") && !json.Contains("\"Payload\"") && !json.Contains("\"Best\""),
            $"the saved JSON ({json.Length:N0} chars) holds no serial number, no COM payload and no duplicated Best");
        DfCheck(area, back is not null && back.FromDisk && back.Findings.Count == 1 && ReferenceEquals(back.Findings[0].Device, back.Devices[0])
                    && back.Findings[0].Status == FindingStatus.UpdateAvailable && back.Findings[0].Best?.Payload is null,
            "it reads back with findings pointing at the device list again, marked as from disk (so Windows Update rows ask for a fresh scan)");
    }

    // ---- backup parsers --------------------------------------------------------------------------------------------
    private static void DriverBackupParsers()
    {
        const string area = "Driver Finder · backups";
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <PnpUtil Version="10.0.26300" Command="/enum-drivers /format xml">
                <Driver DriverName="oem29.inf">
                    <OriginalName>amd3dvcache.inf</OriginalName>
                    <ProviderName>Advanced Micro Devices, Inc.</ProviderName>
                    <ClassName>System</ClassName>
                    <ClassGuid>{4d36e97d-e325-11ce-bfc1-08002be10318}</ClassGuid>
                    <DriverVersion>09/26/2025 1.0.0.12</DriverVersion>
                    <SignerName>Microsoft Windows Hardware Compatibility Publisher</SignerName>
                </Driver>
                <Driver DriverName="oem3.inf">
                    <OriginalName>amd3dvcache.inf</OriginalName>
                    <ProviderName>Advanced Micro Devices, Inc.</ProviderName>
                    <ClassName>System</ClassName>
                    <DriverVersion>01/02/2025 1.0.0.9</DriverVersion>
                </Driver>
            </PnpUtil>
            """;
        var fromXml = DriverBackupService.ParseEnumXml(xml);
        DfCheck(area, fromXml.Count == 2 && fromXml[0].PublishedName == "oem29.inf" && fromXml[0].Version == "1.0.0.12" && fromXml[0].Date == new DateTime(2025, 9, 26)
                    && fromXml[0].Signer.StartsWith("Microsoft Windows Hardware"),
            $"pnputil /enum-drivers XML: {fromXml.Count} package(s), {fromXml.FirstOrDefault()?.PublishedName} {fromXml.FirstOrDefault()?.Version} {Fmt.Date(fromXml.FirstOrDefault()?.Date)}");

        // A German pnputil: the labels are localised, the values are not.
        const string text = "Microsoft-PnP-Dienstprogramm\r\n\r\nVeröffentlichter Name:     oem29.inf\r\nUrsprünglicher Name:      amd3dvcache.inf\r\n" +
                            "Anbietername:             Advanced Micro Devices, Inc.\r\nKlassenname:              System\r\nKlassen-GUID:             {4d36e97d-e325-11ce-bfc1-08002be10318}\r\n" +
                            "Treiberversion:           09/26/2025 1.0.0.12\r\nSignaturgebername:        Microsoft Windows Hardware Compatibility Publisher\r\n\r\n" +
                            "Veröffentlichter Name:     oem0.inf\r\nUrsprünglicher Name:      amdafd.inf\r\nAnbietername:             AMD\r\nKlassenname:              System\r\n" +
                            "Klassen-GUID:             {4d36e97d-e325-11ce-bfc1-08002be10318}\r\nTreiberversion:           04/20/2022 22.20.0.0\r\nSignaturgebername:        Microsoft Windows Hardware Compatibility Publisher\r\n";
        var fromText = DriverBackupService.ParseEnumText(text);
        DfCheck(area, fromText.Count == 2 && fromText[0].OriginalName == "amd3dvcache.inf" && fromText[0].Provider == "Advanced Micro Devices, Inc." && fromText[1].Version == "22.20.0.0"
                    && fromText[0].Signer.StartsWith("Microsoft"),
            $"localised text output: {fromText.Count} package(s): " + string.Join("; ", fromText.Select(p => $"{p.PublishedName} {p.OriginalName} {p.Provider} {p.ClassName} {p.Version}")));

        var user = DeviceInventory.Create(@"ACPI\AMDI0123\1", "AMD 3D V-Cache", "System", Array.Empty<string>(), infName: "oem29.inf");
        DriverBackupService.MarkUsage(fromXml, new[] { user });
        DfCheck(area, fromXml[0].InUse && !fromXml[0].IsSuperseded && !fromXml[1].InUse && fromXml[1].IsSuperseded,
            "the older, unused copy of a package whose newer copy is in use is flagged as superseded");
    }

    // ---- every source's own offline checks -----------------------------------------------------------------------
    private static void DriverSourceSelfChecks()
    {
        const string area = "Driver Finder · sources";
        var types = DriverFinderService.SourceTypes().ToList();
        Info(area, $"{types.Count} source class(es) discovered: " + string.Join(", ", DriverFinderService.Sources.Select(s => $"{s.Name} [{s.Key}, priority {s.Priority}]")));
        foreach (var problem in DriverFinderService.SourceProblems) Fail(area, "could not be created: " + problem);
        var keys = DriverFinderService.Sources.GroupBy(s => s.Key, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        DfCheck(area, keys.Count == 0, keys.Count == 0 ? "every source key is unique" : "duplicate source keys: " + string.Join(", ", keys));

        foreach (var s in DriverFinderService.Sources)
        {
            if (s.AllowedDownloadHosts.Count == 0)
            {
                // A source that only links to the maker's pages: the core then drops any download link it returns.
                Info(area + " · " + s.Key, $"{s.Name}: no download hosts — page links only, every download link it returned would be dropped");
                continue;
            }
            var hostsOk = s.AllowedDownloadHosts.All(h => h.Length > 3 && !h.Contains('/') && !h.Contains(':') && h.Trim('.').Contains('.'));
            DfCheck(area + " · " + s.Key, hostsOk, $"{s.Name}: allowed download hosts {string.Join(", ", s.AllowedDownloadHosts)}");
        }

        foreach (var t in types)
        {
            var name = t.Name;
            var method = t.GetMethod("SelfCheck", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
            if (method is null)
            {
                Info(area + " · " + name, "no SelfCheck() — nothing offline to run");
                continue;
            }
            List<(string Check, bool Ok, string Detail)> results;
            try
            {
                results = ((IEnumerable<(string Check, bool Ok, string Detail)>)method.Invoke(null, null)!).ToList();
            }
            catch (Exception ex)
            {
                Fail(area + " · " + name, "SelfCheck threw: " + (ex.InnerException ?? ex).Message);
                continue;
            }
            if (results.Count == 0) Info(area + " · " + name, "SelfCheck returned no checks");
            foreach (var (check, ok, detail) in results) DfCheck(area + " · " + name, ok, check + ": " + detail);
        }

        // NotApplicableReason does no network I/O, so it can run for every source against a few identities.
        var identities = new[]
        {
            SystemIdentityReader.FromValues("Dell Inc.", "Latitude 7440", "Dell Inc.", "0C05"),
            SystemIdentityReader.FromValues("HP", "HP EliteBook 840 G10", "HP", "8B41"),
            SystemIdentityReader.FromValues("LENOVO", "21HMCTO1WW", productVersion: "ThinkPad T14 Gen 4"),
            SystemIdentityReader.FromValues("System manufacturer", "System Product Name", "ASUSTeK COMPUTER INC.", "PRIME B650M-A")
        };
        foreach (var s in DriverFinderService.Sources)
        {
            var answers = identities.Select(id =>
            {
                try
                {
                    return id.Vendor + (id.IsCustomBuild ? "/" + id.BoardVendor + " board" : "") + ": " + (s.NotApplicableReason(id, Array.Empty<DeviceRecord>()) ?? "applies");
                }
                catch (Exception ex)
                {
                    return id.Vendor + ": THREW " + ex.Message;
                }
            }).ToList();
            var threw = answers.Any(a => a.Contains(": THREW "));
            if (threw) Fail(area + " · " + s.Key, "NotApplicableReason threw: " + string.Join(" | ", answers));
            else Info(area + " · " + s.Key, "applies to: " + string.Join(" | ", answers));
        }
    }

    // ---- the page and its blades ----------------------------------------------------------------------------------
    private static void DriverFinderShell(MainViewModel vm)
    {
        const string area = "Driver Finder · shell";
        if (!AppCatalog.IsApp("app-drivers")) { Fail(area, "app-drivers is not registered in the catalogue"); return; }
        if (vm.AppPage("app-drivers") is not DriverFinderPageViewModel page) { Fail(area, "the page could not be created"); return; }
        var navOk = vm.NavItems.Any(n => n.Key == "app-drivers");
        var tabs = page.Tabs.Select(t => t.Title).ToList();
        DfCheck(area, navOk && tabs.SequenceEqual(new[] { "Updates", "All devices", "Sources", "Backups" }),
            $"in the Apps nav: {navOk}; tabs: {string.Join(", ", tabs)}");
        var actions = page.Actions.Select(a => a.Label).ToList();
        var requiredActions = new[] { "Download & install", "Download only", "Open vendor page", "Back up all drivers…", "Restore Center", "Action log" };
        var missingActions = requiredActions.Except(actions).ToList();
        DfCheck(area, missingActions.Count == 0, missingActions.Count == 0 ? "actions: " + string.Join(", ", actions) : "missing actions: " + string.Join(", ", missingActions));
        var backupTools = page.Tabs.First(t => t.Key == "backups").Tools.Select(a => a.Label).ToList();
        var requiredTools = new[] { "Back up all drivers…", "Load backup from folder…", "Restore…", "Open folder", "Delete" };
        var missingTools = requiredTools.Except(backupTools).ToList();
        DfCheck(area, missingTools.Count == 0, missingTools.Count == 0
            ? "Backups tab: " + string.Join(", ", backupTools) + " (both backup and load ask for a folder, so a flash drive works)"
            : "Backups tab is missing: " + string.Join(", ", missingTools));
        var install = page.Actions.First(a => a.Label == "Download & install");
        DfCheck(area, vm.IsElevated == (install.DisabledReason is null),
            "Download & install is " + (install.DisabledReason is null ? "enabled (elevated)" : "disabled for a standard user: " + install.DisabledReason));
        var settings = page.Settings.Select(s => s.Key).ToList();
        var requiredSettings = new[] { "includeOptional", "restorePoint", "backupBefore", "allowFirmware", "allowSerial", "cacheHours" };
        var missingSettings = requiredSettings.Except(settings).ToList();
        var sourceToggles = settings.Count(k => k.StartsWith("source.", StringComparison.Ordinal));
        DfCheck(area, missingSettings.Count == 0 && sourceToggles == DriverFinderService.Sources.Count
                    && !page.Settings.First(s => s.Key == "allowFirmware").BoolValue == !AppSettingsStore.GetBool("app-drivers", "allowFirmware", false),
            $"{settings.Count} setting(s), {sourceToggles} source toggle(s)" + (missingSettings.Count > 0 ? "; missing " + string.Join(", ", missingSettings) : ""));
        DfCheck(area, page.Chips.Select(c => c.Label).SequenceEqual(new[] { "All", "Updates", "No driver", "Up to date", "Not found" }),
            "chips: " + string.Join(", ", page.Chips.Select(c => c.Label)));

        // A synthetic scan on the page: rows, groups and the blades.
        var identity = SystemIdentityReader.FromValues("Dell Inc.", "Latitude 7440", "Dell Inc.", "0C05", biosVersion: "1.17.0");
        var gpu = DeviceInventory.Create(@"PCI\VEN_8086&DEV_A7A0&SUBSYS_0C051028\3&1", "Intel Iris Xe Graphics", "Display",
            new[] { @"PCI\VEN_8086&DEV_A7A0&SUBSYS_0C051028" }, null, "31.0.101.5382", new DateTime(2024, 3, 1), "Intel Corporation", "oem12.inf");
        var mouse = DeviceInventory.Create(@"HID\VID_046D&PID_C52B\1", "HID-compliant mouse", "Mouse", new[] { @"HID\VID_046D&PID_C52B" }, null, "10.0.26100.1", null, "Microsoft", "msmouse.inf");
        var gone = DeviceInventory.Create(@"USB\VID_0BDA&PID_9210\01", "USB Mass Storage Device", "USB", new[] { @"USB\VID_0BDA&PID_9210" }, infName: "usbstor.inf", present: false);
        var root = DeviceInventory.Create(@"ROOT\SYSTEM\0000", "Software device enumerator", "System", Array.Empty<string>());
        var driver = DfOffer("dell", "Intel Graphics", "31.0.101.5590", @"PCI\VEN_8086&DEV_A7A0&SUBSYS_0C051028");
        driver.InfoUrl = "https://www.dell.com/support/home/drivers";
        var biosOffer = DfOffer("dell", "Latitude 7440 System BIOS", "1.19.0");
        biosOffer.Category = DriverCategory.Bios;
        var devices = new List<DeviceRecord> { gpu, mouse, gone, root };
        var scan = new DriverScanResult
        {
            Identity = identity,
            Devices = devices,
            Findings = DriverMatcher.Match(identity, devices, new[] { driver, biosOffer }),
            Sources = { new DriverSourceResult { SourceKey = "dell", SourceName = "Dell catalog", Ok = true, Message = "2 packages", Offers = { driver, biosOffer }, Endpoint = "https://downloads.dell.com/catalog/CatalogIndexPC.cab" } },
            Started = DateTime.Now,
            Finished = DateTime.Now
        };
        page.ShowScan(scan);
        var updates = page.Tabs[0].Table;
        var all = page.Tabs[1].Table;
        DfCheck(area, updates.ItemCount == 2 && updates.Rows.Any(r => r.IsGroup) && all.ItemCount == 4 && page.StatusChip.Contains("Latitude 7440"),
            $"synthetic scan: Updates {updates.ItemCount} row(s) in {updates.Rows.Count(r => r.IsGroup)} group(s), All devices {all.ItemCount} row(s) " +
            $"(plumbing folded into its own group), chip \"{page.StatusChip}\"");
        var preTicked = updates.SelectedRows.Select(r => r.Tag).OfType<DriverFinding>().ToList();
        DfCheck(area, preTicked.Count == 1 && preTicked[0].Device == gpu,
            $"Recommended pre-ticks the driver update and leaves the BIOS unticked ({preTicked.Count} ticked)");

        var gpuRow = updates.Rows.First(r => r.Tag is DriverFinding f && f.Device == gpu);
        var blade = BladeFactory.FromAppRow(vm, page, gpuRow);
        var labels = blade?.AllActions.Select(a => a.Label).ToList() ?? new List<string>();
        var requiredBlade = new[] { "Install this", "Download only", "Open vendor page", "Back up this driver", "Open Device Manager" };
        var missingBlade = requiredBlade.Except(labels).ToList();
        DfCheck(area, blade is not null && missingBlade.Count == 0 && blade.SectionCount > 3,
            blade is null ? "the finding blade did not build" : missingBlade.Count == 0
                ? $"finding blade \"{blade.Title}\": {string.Join(", ", labels)} ({blade.Groups.Count} groups)"
                : "the finding blade is missing: " + string.Join(", ", missingBlade));
        var download = blade?.AllActions.FirstOrDefault(a => a.Label == "Download only");
        Info(area, "finding blade · Download only: " + (download?.DisabledReason ?? "enabled") + " (the synthetic source key has no registered hosts unless a dell source exists)");

        var biosRow = updates.Rows.First(r => r.Tag is DriverFinding f && f.Device is null);
        var biosBlade = BladeFactory.FromAppRow(vm, page, biosRow);
        var biosInstall = biosBlade?.AllActions.FirstOrDefault(a => a.Label == "Install this");
        DfCheck(area, biosInstall?.DisabledReason is not null,
            "BIOS blade: Install this is disabled — " + (biosInstall?.DisabledReason ?? "(enabled!)"));

        var sourceRow = page.Tabs[2].Table.Rows.FirstOrDefault(r => r.Tag is DriverSourceResult);
        var sourceBlade = sourceRow is null ? BladeFactory.DriverSourceBlade(vm, page, scan.Sources[0]) : BladeFactory.FromAppRow(vm, page, sourceRow);
        DfCheck(area, sourceBlade is not null && sourceBlade.AllActions.Any(a => a.Label == "Scan again"),
            $"source blade \"{sourceBlade?.Title}\" builds ({page.Tabs[2].Table.ItemCount} source row(s), not selectable: {page.Tabs[2].Table.Items.All(r => !r.IsSelectable)})");

        var backup = new DriverBackupInfo
        {
            Folder = Path.Combine(Path.GetTempPath(), "no-such-driver-backup"),
            RunId = "selftest",
            Created = DateTime.Now,
            PackageCount = 1,
            Reason = "Self-test",
            Entries = { new DriverBackupEntry { PublishedName = "oem12.inf", OriginalName = "iigd_dch.inf", Version = "31.0.101.5382", SubFolder = "oem12_iigd_dch", Devices = { "Intel Iris Xe Graphics" } } }
        };
        var backupBlade = BladeFactory.FromAppRow(vm, page, new SelectableRow(backup, RowStatus.Good, "backup"));
        var backupLabels = backupBlade?.AllActions.Select(a => a.Label).ToList() ?? new List<string>();
        DfCheck(area, backupBlade is not null && backupLabels.Contains("Restore this backup") && backupLabels.Contains("Open folder") && backupLabels.Contains("Delete this backup"),
            "backup blade: " + string.Join(", ", backupLabels));
        var package = new DriverStorePackage { PublishedName = "oem3.inf", OriginalName = "x.inf", IsSuperseded = true };
        var packageBlade = BladeFactory.FromAppRow(vm, page, new SelectableRow(package, RowStatus.Warning, "pkg"));
        DfCheck(area, packageBlade is not null && packageBlade.AllActions.Any(a => a.Label == "Remove from the driver store"),
            "driver store package blade: " + string.Join(", ", packageBlade?.AllActions.Select(a => a.Label + (a.DisabledReason is null ? "" : " (disabled)")) ?? Array.Empty<string>()));
    }

    // ---- the live, read-only inventory -----------------------------------------------------------------------------
    private static void DriverLiveInventory()
    {
        const string area = "Driver Finder · live inventory";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var identity = SystemIdentityReader.Read();
        Info(area, $"this PC: {identity.DisplayName} · vendor {identity.Vendor} · board {identity.BoardVendor}{(identity.IsCustomBuild ? " (custom build)" : "")} · " +
                   $"BIOS {identity.BiosVersion} {Fmt.Date(identity.BiosDate)} · {identity.OsCaption} {identity.OsDisplayVersion} build {identity.OsBuild}");
        var devices = DeviceInventory.Read();
        var present = devices.Count(d => d.IsPresent);
        DfCheck(area, present > 0,
            $"{devices.Count} device(s) in {sw.ElapsedMilliseconds} ms: {present} present, {devices.Count - present} not connected, " +
            $"{devices.Count(d => d.HasNoDriver)} without a driver, {devices.Count(d => d.IsSystemPlumbing)} system plumbing, " +
            $"{devices.Count(d => d.IsThirdPartyPackage)} on a third-party package, {devices.Count(d => d.VendorId.Length > 0 && d.IsPresent)} with a vendor id");
        Info(area, "inventory: " + DeviceInventory.LastNote);
        foreach (var d in devices.Where(d => d.HasNoDriver || d.ProblemCode != 0).Take(5))
            Info(area, $"problem device: {d.Name} [{d.InstanceId}] — {d.Status}");

        var findings = DriverMatcher.Match(identity, devices, Array.Empty<DriverOffer>());
        DfCheck(area, findings.Count == devices.Count(d => !d.IsSystemPlumbing),
            $"with no offers the matcher still lists every non-plumbing device: {findings.Count} finding(s) " +
            $"({findings.Count(f => f.Status == FindingStatus.NotFound)} not found, {findings.Count(f => f.Status == FindingStatus.MissingNoOffer)} with no driver)");

        var store = DriverBackupService.EnumerateStore(devices, out var note);
        DfCheck(area, store.Count > 0 || !note.Contains("pnputil"), "driver store: " + note +
                                                                  $"; {store.Count(p => p.InUse)} in use, {store.Count(p => p.IsSuperseded)} superseded");
        Info(area, $"backups kept in {DriverBackupService.Root}: {DriverBackupService.ListBackups().Count}; saved scan: " +
                   (File.Exists(DriverFinderService.LastScanFile) ? DriverFinderService.LastScanFile : "none yet"));
    }
}
