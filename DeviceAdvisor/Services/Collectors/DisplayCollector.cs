using System.Text;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Collectors;

internal static class DisplayCollector
{
    private static readonly Dictionary<string, string> Vendors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DEL"] = "Dell", ["SAM"] = "Samsung", ["LGD"] = "LG Display", ["GSM"] = "LG", ["AUO"] = "AU Optronics",
        ["BOE"] = "BOE", ["CMN"] = "Chi Mei Innolux", ["LEN"] = "Lenovo", ["HWP"] = "HP", ["HPN"] = "HP",
        ["ACR"] = "Acer", ["AOC"] = "AOC", ["BNQ"] = "BenQ", ["PHL"] = "Philips", ["VSC"] = "ViewSonic",
        ["MSI"] = "MSI", ["AUS"] = "ASUS", ["ACI"] = "ASUS", ["SNY"] = "Sony", ["APP"] = "Apple", ["NEC"] = "NEC",
        ["IVM"] = "Iiyama", ["SHP"] = "Sharp", ["TOS"] = "Toshiba", ["MEI"] = "Panasonic", ["EIZ"] = "EIZO",
        ["GBT"] = "Gigabyte", ["HSD"] = "HannStar", ["CPT"] = "Chunghwa", ["IVO"] = "InfoVision", ["SDC"] = "Samsung Display",
        ["MSH"] = "Microsoft", ["LPL"] = "LG Philips", ["SEC"] = "Seiko Epson", ["PNP"] = "Generic PnP"
    };

    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("display", "Display", "", "Graphics adapters, drivers, resolution and connected monitors");

        var controllers = Wmi.Query("SELECT * FROM Win32_VideoController");
        var vram = ReadVramFromRegistry();

        var index = 1;
        foreach (var vc in controllers)
        {
            var name = Wmi.Str(vc, "Name");
            var ram = Wmi.ULong(vc, "AdapterRAM");
            if (vram.TryGetValue(name, out var qw) && qw > 0) ram = qw;
            var card = s.AddCard(controllers.Count == 1 ? "Graphics adapter" : $"Graphics adapter {index}", name);
            card.Add("Name", name)
                .Add("Vendor", Wmi.Str(vc, "AdapterCompatibility"))
                .Add("Video processor", Wmi.Str(vc, "VideoProcessor"))
                .Add("Dedicated memory", ram > 0 ? Fmt.Bytes(ram, 0) : "")
                .Add("Driver version", Wmi.Str(vc, "DriverVersion"))
                .Add("Driver date", Fmt.Date(Wmi.Date(vc, "DriverDate")))
                .Add("Current mode", Wmi.Str(vc, "VideoModeDescription"))
                .Add("Refresh rate", Wmi.Long(vc, "CurrentRefreshRate") > 0 ? Wmi.Long(vc, "CurrentRefreshRate") + " Hz" : "")
                .Add("Bits per pixel", Wmi.Str(vc, "CurrentBitsPerPixel"))
                .Add("DAC type", Wmi.Str(vc, "AdapterDACType"))
                .Add("PnP device ID", Wmi.Str(vc, "PNPDeviceID"))
                .Add("Status", Wmi.Str(vc, "Status"), Wmi.Str(vc, "Status") == "OK" ? RowStatus.Good : RowStatus.None);
            index++;
        }

        // ---- Monitors ----
        var monitors = Wmi.Query("SELECT * FROM WmiMonitorID", @"root\wmi");
        var basics = Wmi.Query("SELECT * FROM WmiMonitorBasicDisplayParams", @"root\wmi");
        var conns = Wmi.Query("SELECT * FROM WmiMonitorConnectionParams", @"root\wmi");
        if (monitors.Count > 0)
        {
            var table = new InfoTable("Monitor", "Manufacturer", "Model code", "Serial number", "Manufactured", "Size", "Connection")
            {
                ColumnWeights = new[] { 1.8, 1.2, 0.9, 1.3, 1.0, 0.7, 1.1 }
            };
            foreach (var m in monitors)
            {
                var inst = Wmi.Str(m, "InstanceName");
                var friendly = Decode(m, "UserFriendlyName");
                var vendorCode = Decode(m, "ManufacturerName");
                var vendor = Vendors.TryGetValue(vendorCode, out var vn) ? vn : vendorCode;
                var code = Decode(m, "ProductCodeID");
                var serial = Decode(m, "SerialNumberID");
                var year = Wmi.Int(m, "YearOfManufacture");
                var week = Wmi.Int(m, "WeekOfManufacture");
                var basic = basics.FirstOrDefault(b => Wmi.Str(b, "InstanceName") == inst);
                var w = Wmi.Int(basic, "MaxHorizontalImageSize");
                var h = Wmi.Int(basic, "MaxVerticalImageSize");
                var size = w > 0 && h > 0 ? (Math.Sqrt(w * w + h * h) / 2.54).ToString("0.0") + "\"" : "";
                var conn = conns.FirstOrDefault(c => Wmi.Str(c, "InstanceName") == inst);
                table.Add(
                    string.IsNullOrEmpty(friendly) ? "Generic monitor" : friendly,
                    vendor,
                    code,
                    serial,
                    year > 0 ? (week > 0 ? $"{year} (week {week})" : year.ToString()) : "",
                    size,
                    Connection(Wmi.Long(conn, "VideoOutputTechnology")));
            }
            s.AddCard("Monitors", $"{monitors.Count} display(s) connected").Table = table;
        }

        var primary = controllers.FirstOrDefault();
        s.Summary = Fmt.Join(Wmi.Str(primary, "Name")) + (monitors.Count > 0 ? $" · {monitors.Count} monitor(s)" : "");
        return s;
    }

    private static string Decode(System.Management.ManagementBaseObject o, string prop)
    {
        try
        {
            if (o[prop] is ushort[] arr)
                return Encoding.Unicode.GetString(arr.SelectMany(c => BitConverter.GetBytes(c)).ToArray()).TrimEnd('\0').Trim();
        }
        catch
        {
        }
        return "";
    }

    private static string Connection(long v) => v switch
    {
        -1 => "Other",
        0 => "Uninitialized",
        1 => "VGA (HD15)",
        2 => "S-Video",
        3 => "Composite",
        4 => "Component",
        5 => "DVI",
        6 => "HDMI",
        7 => "LVDS",
        8 => "D-JPN",
        9 => "SDI",
        10 => "DisplayPort",
        11 => "DisplayPort (embedded)",
        12 => "UDI",
        13 => "UDI (embedded)",
        14 => "SDTV dongle",
        15 => "Miracast",
        16 => "Indirect (wired)",
        17 => "Indirect (virtual)",
        18 => "DisplayPort over USB-C",
        0x80000000 => "Internal panel",
        _ => v == 0x80000000L ? "Internal panel" : ""
    };

    private static Dictionary<string, ulong> ReadVramFromRegistry()
    {
        var map = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var cls = Reg.Open(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls is null) return map;
            foreach (var sub in cls.GetSubKeyNames())
            {
                if (sub.Length != 4 || !sub.All(char.IsDigit)) continue;
                using var k = cls.OpenSubKey(sub);
                var desc = k?.GetValue("DriverDesc") as string;
                if (string.IsNullOrEmpty(desc)) continue;
                var qw = k!.GetValue("HardwareInformation.qwMemorySize");
                ulong size = qw switch
                {
                    long l => (ulong)l,
                    int i => (ulong)i,
                    byte[] b when b.Length >= 8 => BitConverter.ToUInt64(b, 0),
                    _ => 0
                };
                if (size == 0 && k.GetValue("HardwareInformation.MemorySize") is byte[] mb && mb.Length >= 4)
                    size = BitConverter.ToUInt32(mb, 0);
                if (size > 0 && !map.ContainsKey(desc)) map[desc] = size;
            }
        }
        catch
        {
        }
        return map;
    }
}
