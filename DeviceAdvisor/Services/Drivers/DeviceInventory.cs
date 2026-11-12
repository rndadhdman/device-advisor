using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers;

/// <summary>
/// Every PnP device Windows knows about: the present ones from Win32_PnPEntity joined with Win32_PnPSignedDriver for
/// the bound driver, plus the devices that were connected before and are not now (pnputil /enum-devices
/// /disconnected, Windows 10 2004 and later). Hardware ids are parsed into bus, vendor and product ids.
/// </summary>
public static partial class DeviceInventory
{
    /// <summary>What the last <see cref="Read"/> could and could not do ("38 not-connected devices from pnputil").</summary>
    public static string LastNote { get; private set; } = "";

    /// <summary>Reads every device. Runs WMI and pnputil; call it off the UI thread. Never throws.</summary>
    public static List<DeviceRecord> Read(bool includeNonPresent = true)
    {
        var sw = Stopwatch.StartNew();
        var notes = new List<string>();
        var devices = new Dictionary<string, DeviceRecord>(StringComparer.OrdinalIgnoreCase);

        // ---- present devices --------------------------------------------------------------------------------------
        const string withPresent = "SELECT PNPDeviceID, Name, PNPClass, ClassGuid, Manufacturer, HardwareID, CompatibleID, ConfigManagerErrorCode, Status, Present FROM Win32_PnPEntity";
        const string withoutPresent = "SELECT PNPDeviceID, Name, PNPClass, ClassGuid, Manufacturer, HardwareID, CompatibleID, ConfigManagerErrorCode, Status FROM Win32_PnPEntity";
        if (!Wmi.TryQuery(withPresent, Wmi.Cimv2, out var entities, out _))
        {
            if (!Wmi.TryQuery(withoutPresent, Wmi.Cimv2, out entities, out var error))
                notes.Add("Win32_PnPEntity could not be read: " + error);
        }
        foreach (var e in entities)
        {
            var id = Wmi.Str(e, "PNPDeviceID");
            if (id.Length == 0) continue;
            var d = new DeviceRecord
            {
                InstanceId = id,
                Name = Wmi.Str(e, "Name"),
                Class = Wmi.Str(e, "PNPClass"),
                ClassGuid = Wmi.Str(e, "ClassGuid"),
                Manufacturer = Wmi.Str(e, "Manufacturer"),
                HardwareIds = Strings(e, "HardwareID"),
                CompatibleIds = Strings(e, "CompatibleID"),
                ProblemCode = Wmi.Int(e, "ConfigManagerErrorCode"),
                IsPresent = Wmi.Bool(e, "Present") ?? true
            };
            devices[id] = d;
        }

        // ---- the bound driver -------------------------------------------------------------------------------------
        foreach (var s in Wmi.Query("SELECT DeviceID, DeviceName, DeviceClass, DriverVersion, DriverDate, DriverProviderName, InfName, IsSigned, Signer, Manufacturer FROM Win32_PnPSignedDriver"))
        {
            var id = Wmi.Str(s, "DeviceID");
            if (id.Length == 0 || !devices.TryGetValue(id, out var d)) continue;
            d.DriverVersion = Wmi.Str(s, "DriverVersion");
            d.DriverDate = Wmi.Date(s, "DriverDate");
            d.DriverProvider = Wmi.Str(s, "DriverProviderName");
            d.InfName = Wmi.Str(s, "InfName");
            d.IsSigned = Wmi.Bool(s, "IsSigned") ?? false;
            d.Signer = Wmi.Str(s, "Signer");
            if (d.Name.Length == 0) d.Name = Wmi.Str(s, "DeviceName");
            if (d.Class.Length == 0) d.Class = Wmi.Str(s, "DeviceClass");
            if (d.Manufacturer.Length == 0) d.Manufacturer = Wmi.Str(s, "Manufacturer");
        }
        var presentCount = devices.Count;

        // ---- devices connected before ----------------------------------------------------------------------------
        if (includeNonPresent)
        {
            var (xml, error) = RunPnputil("/enum-devices /disconnected /deviceids /format xml", 25);
            if (xml is not null && xml.Contains("<PnpUtil", StringComparison.Ordinal))
            {
                var added = 0;
                foreach (var d in ParsePnputilDevices(xml))
                {
                    if (devices.ContainsKey(d.InstanceId)) continue;
                    d.IsPresent = false;
                    devices[d.InstanceId] = d;
                    added++;
                }
                notes.Add($"{added} device(s) that are not connected right now, from pnputil");
            }
            else
            {
                notes.Add("Devices that are not connected right now are not listed: " +
                          (error ?? "this Windows build's pnputil has no /enum-devices /format xml (Windows 10 2004 or later needed)"));
            }
        }

        foreach (var d in devices.Values) Finish(d);
        var list = devices.Values
            .OrderBy(d => d.IsSystemPlumbing)
            .ThenBy(d => d.Class, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        notes.Insert(0, $"{presentCount} present device(s)");
        LastNote = string.Join("; ", notes);
        Log.Info("app-drivers", $"Device inventory: {list.Count} device(s) in {sw.ElapsedMilliseconds} ms ({LastNote}); " +
                                $"{list.Count(d => d.HasNoDriver)} without a driver, {list.Count(d => d.IsSystemPlumbing)} system plumbing");
        return list;
    }

    /// <summary>Builds a device from raw strings (the self-test, and the pnputil reader) and fills the parsed fields.</summary>
    public static DeviceRecord Create(string instanceId, string name, string cls, IEnumerable<string> hardwareIds, IEnumerable<string>? compatibleIds = null,
        string driverVersion = "", DateTime? driverDate = null, string provider = "", string infName = "", int problemCode = 0, bool present = true)
    {
        var d = new DeviceRecord
        {
            InstanceId = instanceId,
            Name = name,
            Class = cls,
            HardwareIds = hardwareIds.ToList(),
            CompatibleIds = compatibleIds?.ToList() ?? new List<string>(),
            DriverVersion = driverVersion,
            DriverDate = driverDate,
            DriverProvider = provider,
            InfName = infName,
            ProblemCode = problemCode,
            IsPresent = present
        };
        Finish(d);
        return d;
    }

    /// <summary>Upper-cases the ids and derives bus, vendor/product ids, plumbing, no-driver and inbox flags.</summary>
    public static void Finish(DeviceRecord d)
    {
        d.HardwareIds = d.HardwareIds.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim().ToUpperInvariant()).Distinct().ToList();
        d.CompatibleIds = d.CompatibleIds.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim().ToUpperInvariant()).Distinct().ToList();
        d.Bus = BusOf(d.InstanceId);
        var source = d.HardwareIds.FirstOrDefault() ?? d.InstanceId.ToUpperInvariant();
        var ids = ParseIds(source.Length > 0 ? source : d.InstanceId.ToUpperInvariant());
        if (ids.Vendor.Length == 0 && d.HardwareIds.Count == 0) ids = ParseIds(d.InstanceId.ToUpperInvariant());
        d.VendorId = ids.Vendor;
        d.ProductId = ids.Product;
        d.SubsystemId = ids.Subsystem;
        d.Revision = ids.Revision;
        d.IsSystemPlumbing = IsPlumbing(d);
        d.HasNoDriver = d.ProblemCode is 1 or 18 or 28
                        || (d.IsPresent && d.ProblemCode != 0 && d.InfName.Length == 0 && d.DriverVersion.Length == 0);
        d.IsInboxDriver = d.InfName.Length > 0 && !d.IsThirdPartyPackage && d.DriverProvider.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase);
        d.Status = !d.IsPresent ? "Not connected"
            : d.ProblemCode == 0 ? "Working"
            : ProblemText(d.ProblemCode);
        if (d.Name.Length == 0) d.Name = d.HardwareIds.FirstOrDefault() ?? d.InstanceId;
    }

    // ------------------------------------------------------------------ id parsing
    public readonly record struct ParsedIds(string Vendor, string Product, string Subsystem, string Revision);

    /// <summary>
    /// Pulls the vendor / product / subsystem / revision out of one hardware id:
    /// PCI\VEN_8086&amp;DEV_A7A0&amp;SUBSYS_0C051028&amp;REV_04, USB\VID_046D&amp;PID_C52B&amp;REV_1211,
    /// HDAUDIO\FUNC_01&amp;VEN_10EC&amp;DEV_0257&amp;SUBSYS_10280C05&amp;REV_1000, and Bluetooth HID ids (…_VID&amp;0002046D_PID&amp;B023).
    /// </summary>
    public static ParsedIds ParseIds(string hardwareId)
    {
        var id = (hardwareId ?? "").ToUpperInvariant();
        string vendor = "", product = "", subsys = "", rev = "";
        var ven = PciVen().Match(id);
        if (ven.Success) vendor = ven.Groups[1].Value;
        var dev = PciDev().Match(id);
        // DEV_ only means a PCI/HD-audio device id next to a hex VEN_ (ACPI\VEN_INT&DEV_33A0 has neither a hex vendor nor a PCI id).
        if (dev.Success && vendor.Length > 0) product = dev.Groups[1].Value;
        if (vendor.Length == 0)
        {
            var vid = UsbVid().Match(id);
            if (vid.Success) vendor = vid.Groups[1].Value;
            var pid = UsbPid().Match(id);
            if (pid.Success) product = pid.Groups[1].Value;
        }
        if (vendor.Length == 0)
        {
            var bt = BtVidPid().Match(id);
            if (bt.Success)
            {
                vendor = bt.Groups[1].Value[^4..];
                product = bt.Groups[2].Value;
            }
        }
        var ss = Subsys().Match(id);
        if (ss.Success) subsys = ss.Groups[1].Value;
        var rv = Rev().Match(id);
        if (rv.Success) rev = rv.Groups[1].Value;
        return new ParsedIds(vendor, product, subsys, rev);
    }

    public static DeviceBus BusOf(string instanceId)
    {
        var id = (instanceId ?? "").ToUpperInvariant();
        var slash = id.IndexOf('\\');
        var enumerator = slash > 0 ? id[..slash] : id;
        return enumerator switch
        {
            "PCI" => DeviceBus.Pci,
            "USB" or "USB4" => DeviceBus.Usb,
            "HDAUDIO" or "INTELAUDIO" => DeviceBus.HdAudio,
            "ACPI" or "ACPI_HAL" => DeviceBus.Acpi,
            "BTH" or "BTHENUM" or "BTHLE" or "BTHLEDEVICE" or "BTHHFENUM" => DeviceBus.Bluetooth,
            "HID" => DeviceBus.Hid,
            "DISPLAY" or "MONITOR" => DeviceBus.Display,
            "SWD" or "ROOT" or "SW" or "UMB" or "HTREE" => DeviceBus.Software,
            "SCSI" or "STORAGE" or "NVME" or "IDE" or "USBSTOR" or "SD" or "RAID" => DeviceBus.Storage,
            "PRINTENUM" or "WSDPRINT" or "USBPRINT" => DeviceBus.Printer,
            _ => id.StartsWith("{", StringComparison.Ordinal) ? DeviceBus.Software : DeviceBus.Other
        };
    }

    private static readonly string[] PlumbingPrefixes =
    {
        @"ROOT\", @"SWD\", @"SW\", @"UMB\", @"HTREE\", @"STORAGE\VOLUME", @"STORAGE\VOLUMESNAPSHOT", @"ACPI_HAL\",
        @"ACPI\GENUINEINTEL", @"ACPI\AUTHENTICAMD", @"ACPI\ACPI0007", @"ACPI\FIXEDBUTTON", @"ACPI\THERMALZONE",
        @"ACPI\PNP0C0C", @"ACPI\PNP0C0D", @"ACPI\PNP0C0E", @"ACPI\PNP0C0B", @"ACPI\PNP0A08", @"ACPI\PNP0A03", @"ACPI\PNP0C01",
        @"ACPI\PNP0C02", @"ACPI\PNP0000", @"ACPI\PNP0100", @"ACPI\PNP0103", @"ACPI\PNP0200", @"ACPI\PNP0B00", @"ACPI\PNP0800",
        @"ACPI\PNP0C04", @"ACPI\PNP0C0F", @"ACPI\ACPI000E", @"ACPI\ACPI0010", @"ACPI\ACPI000C", @"ACPI\PNP0C14", @"ACPI\PNP0C09",
        @"ACPI\PNP0C0A"
    };

    private static readonly HashSet<string> PlumbingClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Volume", "VolumeSnapshot", "LegacyDriver", "Processor", "Computer", "AudioEndpoint", "PrintQueue"
    };

    /// <summary>True for devices no maker publishes drivers for: software enumerators, volumes, ACPI fixed features, processors.</summary>
    public static bool IsPlumbing(DeviceRecord d)
    {
        var id = d.InstanceId.ToUpperInvariant();
        if (id.StartsWith("{", StringComparison.Ordinal)) return true;
        foreach (var p in PlumbingPrefixes)
            if (id.StartsWith(p, StringComparison.Ordinal)) return true;
        return PlumbingClasses.Contains(d.Class);
    }

    /// <summary>Device Manager's wording for a ConfigManagerErrorCode.</summary>
    public static string ProblemText(int code) => code switch
    {
        0 => "Working",
        1 => "Not configured correctly (code 1)",
        3 => "The driver may be corrupted (code 3)",
        10 => "Cannot start (code 10)",
        12 => "Not enough free resources (code 12)",
        14 => "Needs a restart to work (code 14)",
        18 => "The drivers need to be reinstalled (code 18)",
        19 => "Configuration in the registry is damaged (code 19)",
        21 => "Being removed (code 21)",
        22 => "Disabled (code 22)",
        24 => "Not present, not working, or missing drivers (code 24)",
        28 => "No driver is installed (code 28)",
        29 => "Disabled in the firmware (code 29)",
        31 => "Windows cannot load the driver (code 31)",
        32 => "The driver's service is disabled (code 32)",
        37 => "The driver failed to start (code 37)",
        38 => "A previous copy of the driver is still loaded (code 38)",
        39 => "The driver is corrupted or missing (code 39)",
        41 => "The driver loaded but the hardware was not found (code 41)",
        43 => "Windows stopped the device because it reported problems (code 43)",
        45 => "Not connected (code 45)",
        47 => "Prepared for safe removal (code 47)",
        48 => "The driver is blocked from starting (code 48)",
        52 => "The driver's signature could not be verified (code 52)",
        _ => "Problem code " + code.ToString(CultureInfo.InvariantCulture)
    };

    // ------------------------------------------------------------------ pnputil
    /// <summary>Parses pnputil /enum-devices … /deviceids /format xml into devices (not yet finished).</summary>
    internal static List<DeviceRecord> ParsePnputilDevices(string xml)
    {
        var list = new List<DeviceRecord>();
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch
        {
            return list;
        }
        foreach (var e in doc.Descendants("Device"))
        {
            var id = (string?)e.Attribute("InstanceId") ?? "";
            if (id.Length == 0) continue;
            var d = new DeviceRecord
            {
                InstanceId = id,
                Name = Val(e, "DeviceDescription"),
                Class = Val(e, "ClassName"),
                ClassGuid = Val(e, "ClassGuid"),
                Manufacturer = Val(e, "ManufacturerName"),
                InfName = Val(e, "DriverName"),
                HardwareIds = e.Element("HardwareIds")?.Elements("HardwareId").Select(x => x.Value).ToList() ?? new List<string>(),
                CompatibleIds = e.Element("CompatibleIds")?.Elements("CompatibleId").Select(x => x.Value).ToList() ?? new List<string>(),
                IsPresent = !string.Equals(Val(e, "Status"), "Disconnected", StringComparison.OrdinalIgnoreCase)
            };
            var problem = Val(e, "ProblemCode");
            if (problem.Length > 0 && int.TryParse(problem.Split(' ')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)) d.ProblemCode = code;
            list.Add(d);
        }
        return list;

        static string Val(XElement e, string name) => e.Element(name)?.Value.Trim() ?? "";
    }

    /// <summary>Runs pnputil with a timeout and returns its output, or null and the reason.</summary>
    internal static (string? Output, string? Error) RunPnputil(string args, int timeoutSeconds)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe"), args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var p = Process.Start(psi);
            if (p is null) return (null, "pnputil could not be started");
            var stdout = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutSeconds * 1000))
            {
                try { p.Kill(); } catch { }
                return (null, $"pnputil did not answer within {timeoutSeconds} s");
            }
            return (stdout.GetAwaiter().GetResult(), p.ExitCode == 0 ? null : "pnputil exit code " + p.ExitCode);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    private static List<string> Strings(ManagementBaseObject o, string property)
    {
        try
        {
            return o[property] switch
            {
                string[] arr => arr.Where(s => !string.IsNullOrWhiteSpace(s)).ToList(),
                string s when s.Length > 0 => new List<string> { s },
                _ => new List<string>()
            };
        }
        catch
        {
            return new List<string>();
        }
    }

    [GeneratedRegex(@"(?:^|[\\&])VEN_([0-9A-F]{4})(?=&|$|\\)")]
    private static partial Regex PciVen();

    [GeneratedRegex(@"(?:^|[\\&])DEV_([0-9A-F]{4})(?=&|$|\\)")]
    private static partial Regex PciDev();

    [GeneratedRegex(@"(?:^|[\\&_])VID_([0-9A-F]{4})(?=&|$|\\)")]
    private static partial Regex UsbVid();

    [GeneratedRegex(@"(?:^|[\\&_])PID_([0-9A-F]{4})(?=&|$|\\)")]
    private static partial Regex UsbPid();

    [GeneratedRegex(@"_VID&([0-9A-F]{4,8})_PID&([0-9A-F]{4})")]
    private static partial Regex BtVidPid();

    [GeneratedRegex(@"(?:^|&)SUBSYS_([0-9A-F]{8})(?=&|$|\\)")]
    private static partial Regex Subsys();

    [GeneratedRegex(@"(?:^|&)REV_([0-9A-F]{2,4})(?=&|$|\\)")]
    private static partial Regex Rev();
}
