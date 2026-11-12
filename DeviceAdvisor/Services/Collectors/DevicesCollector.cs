using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class DevicesCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("devices", "Peripherals", "", "Audio, input, USB, Bluetooth, cameras, controllers and device problems");

        // ---- Devices with problems (most important, first) ----
        var problems = Wmi.Query("SELECT Name, PNPClass, ConfigManagerErrorCode, DeviceID, Manufacturer FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0");
        var problemCard = s.AddCard("Devices with problems");
        if (problems.Count == 0)
        {
            problemCard.Add("Device Manager", "No devices are reporting problems", RowStatus.Good);
        }
        else
        {
            var t = new InfoTable("Device", "Class", "Problem", "Device ID") { ColumnWeights = new[] { 1.8, 1.0, 2.0, 2.2 } };
            foreach (var d in problems.OrderBy(x => Wmi.Str(x, "Name")))
            {
                var code = Wmi.Int(d, "ConfigManagerErrorCode");
                var item = new DeviceItem
                {
                    Name = Wmi.Str(d, "Name"),
                    Class = Wmi.Str(d, "PNPClass"),
                    Manufacturer = Wmi.Str(d, "Manufacturer"),
                    DeviceId = Wmi.Str(d, "DeviceID"),
                    ProblemCode = code,
                    Problem = ProblemText(code),
                    Status = "Error"
                };
                t.Add(item, code == 22 ? RowStatus.Info : RowStatus.Warning, item.Name, item.Class, item.Problem, item.DeviceId);
            }
            problemCard.Table = t;
            problemCard.Status = problems.Any(x => Wmi.Int(x, "ConfigManagerErrorCode") != 22) ? RowStatus.Warning : RowStatus.Info;
            problemCard.StatusText = problems.Count + " issue(s)";
            problemCard.Note = "Code 22 means the device was disabled on purpose. Double-click a device to enable or disable it.";
        }

        // ---- Audio ----
        var audio = Wmi.Query("SELECT Name, Manufacturer, Status FROM Win32_SoundDevice");
        if (audio.Count > 0)
        {
            var t = new InfoTable("Device", "Manufacturer", "Status") { ColumnWeights = new[] { 2.0, 1.5, 0.6 } };
            foreach (var a in audio.OrderBy(x => Wmi.Str(x, "Name"))) t.Add(Wmi.Str(a, "Name"), Wmi.Str(a, "Manufacturer"), Wmi.Str(a, "Status"));
            s.AddCard("Audio devices").Table = t;
        }

        // ---- Input ----
        var keyboards = Wmi.Query("SELECT Name, Description, Layout, NumberOfFunctionKeys FROM Win32_Keyboard");
        var pointing = Wmi.Query("SELECT Name, Manufacturer, NumberOfButtons, PointingType, DeviceInterface FROM Win32_PointingDevice");
        if (keyboards.Count + pointing.Count > 0)
        {
            var t = new InfoTable("Device", "Type", "Details") { ColumnWeights = new[] { 2.0, 1.0, 2.0 } };
            foreach (var k in keyboards)
                t.Add(Wmi.Str(k, "Description").Length > 0 ? Wmi.Str(k, "Description") : Wmi.Str(k, "Name"), "Keyboard",
                    Fmt.Join(Wmi.Str(k, "Layout").Length > 0 ? "Layout " + Wmi.Str(k, "Layout") : "", Wmi.Int(k, "NumberOfFunctionKeys") > 0 ? Wmi.Int(k, "NumberOfFunctionKeys") + " function keys" : ""));
            foreach (var m in pointing)
            {
                var kind = Wmi.Int(m, "PointingType") switch
                {
                    2 => "Mouse",
                    3 => "Trackball",
                    4 => "Track point",
                    5 => "Glide point",
                    6 => "Touch pad",
                    7 => "Touch screen",
                    8 => "Mouse (optical)",
                    _ => "Pointing device"
                };
                var iface = Wmi.Int(m, "DeviceInterface") switch
                {
                    3 => "Serial",
                    4 => "PS/2",
                    6 => "USB",
                    7 => "Bus mouse",
                    160 => "Bluetooth",
                    162 => "USB",
                    _ => ""
                };
                t.Add(Wmi.Str(m, "Name"), kind, Fmt.Join(Wmi.Str(m, "Manufacturer"), Wmi.Int(m, "NumberOfButtons") > 0 ? "· " + Wmi.Int(m, "NumberOfButtons") + " buttons" : "", iface.Length > 0 ? "· " + iface : ""));
            }
            s.AddCard("Input devices").Table = t;
        }

        // ---- USB devices ----
        var usb = Wmi.Query("SELECT Name, Manufacturer, PNPClass, DeviceID, Status FROM Win32_PnPEntity WHERE Present = TRUE AND DeviceID LIKE 'USB\\\\VID%'");
        if (usb.Count > 0)
        {
            var t = new InfoTable("Device", "Class", "Manufacturer", "Vendor / product ID") { ColumnWeights = new[] { 2.2, 1.0, 1.4, 1.2 } };
            foreach (var u in usb.OrderBy(x => Wmi.Str(x, "PNPClass")).ThenBy(x => Wmi.Str(x, "Name")))
            {
                var id = Wmi.Str(u, "DeviceID");
                var vidpid = "";
                var start = id.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
                if (start >= 0)
                {
                    var end = id.IndexOf('\\', start);
                    vidpid = (end > start ? id.Substring(start, end - start) : id.Substring(start)).Replace("VID_", "").Replace("&PID_", ":").Replace("&MI_", " if ");
                }
                var item = new DeviceItem { Name = Wmi.Str(u, "Name"), Class = Wmi.Str(u, "PNPClass"), Manufacturer = Wmi.Str(u, "Manufacturer"), DeviceId = id, Status = Wmi.Str(u, "Status") };
                t.Add(item, RowStatus.None, item.Name, item.Class, item.Manufacturer, vidpid);
            }
            s.AddCard("USB devices", $"{usb.Count} present").Table = t;
        }

        // ---- Bluetooth / cameras / biometrics ----
        var misc = Wmi.Query("SELECT Name, Manufacturer, PNPClass, Status, DeviceID FROM Win32_PnPEntity WHERE Present = TRUE AND (PNPClass = 'Bluetooth' OR PNPClass = 'Camera' OR PNPClass = 'Image' OR PNPClass = 'Biometric' OR PNPClass = 'SmartCardReader')");
        if (misc.Count > 0)
        {
            var t = new InfoTable("Device", "Class", "Manufacturer", "Status") { ColumnWeights = new[] { 2.2, 1.0, 1.4, 0.6 } };
            foreach (var m in misc.OrderBy(x => Wmi.Str(x, "PNPClass")).ThenBy(x => Wmi.Str(x, "Name")))
            {
                var item = new DeviceItem { Name = Wmi.Str(m, "Name"), Class = Wmi.Str(m, "PNPClass"), Manufacturer = Wmi.Str(m, "Manufacturer"), DeviceId = Wmi.Str(m, "DeviceID"), Status = Wmi.Str(m, "Status") };
                t.Add(item, RowStatus.None, item.Name, item.Class, item.Manufacturer, item.Status);
            }
            s.AddCard("Bluetooth, cameras and biometrics").Table = t;
        }

        // ---- Controllers ----
        var controllers = new InfoTable("Controller", "Type", "Manufacturer", "Status") { ColumnWeights = new[] { 2.4, 0.9, 1.4, 0.6 } };
        foreach (var c in Wmi.Query("SELECT Name, Manufacturer, Status FROM Win32_USBController"))
            controllers.Add(Wmi.Str(c, "Name"), "USB", Wmi.Str(c, "Manufacturer"), Wmi.Str(c, "Status"));
        foreach (var c in Wmi.Query("SELECT Name, Manufacturer, Status FROM Win32_IDEController"))
            controllers.Add(Wmi.Str(c, "Name"), "IDE / SATA", Wmi.Str(c, "Manufacturer"), Wmi.Str(c, "Status"));
        foreach (var c in Wmi.Query("SELECT Name, Manufacturer, Status FROM Win32_SCSIController"))
            controllers.Add(Wmi.Str(c, "Name"), "Storage / SCSI", Wmi.Str(c, "Manufacturer"), Wmi.Str(c, "Status"));
        foreach (var c in Wmi.Query("SELECT Name, Manufacturer, Status FROM Win32_PnPEntity WHERE Present = TRUE AND PNPClass = 'HDC'"))
            if (!controllers.Rows.Any(r => r.Cells[0] == Wmi.Str(c, "Name")))
                controllers.Add(Wmi.Str(c, "Name"), "Storage", Wmi.Str(c, "Manufacturer"), Wmi.Str(c, "Status"));
        if (!controllers.IsEmpty) s.AddCard("Bus and storage controllers").Table = controllers;

        // ---- Drivers ----
        var drivers = DriverService.List();
        if (drivers.Count > 0)
        {
            var third = drivers.Where(d => d.IsThirdParty).ToList();
            var t = new InfoTable("Device", "Class", "Provider", "Version", "Date", "Signed", "INF") { ColumnWeights = new[] { 2.2, 1.0, 1.4, 1.0, 0.8, 0.6, 0.8 } };
            foreach (var d in drivers)
                t.Add(d, d.IsSigned ? RowStatus.None : RowStatus.Warning, d.DeviceName, d.DeviceClass, d.Provider, d.Version, Fmt.Date(d.Date), d.IsSigned ? "Yes" : "No", d.InfName);
            var c = s.AddCard("Drivers", $"{drivers.Count} driver(s), {third.Count} third-party packages" + (drivers.Any(d => !d.IsSigned) ? $", {drivers.Count(d => !d.IsSigned)} unsigned" : ""));
            c.Table = t;
            c.Note = "Third-party packages (oemNN.inf) can be exported or uninstalled from the blade. Driver updates arrive through Windows Update; use Look for driver updates in the blade.";
        }

        var total = audio.Count + keyboards.Count + pointing.Count + usb.Count + misc.Count;
        s.Summary = problems.Count == 0 ? $"{total} device(s) · no problems" : $"{total} device(s) · {problems.Count} with problems";
        return s;
    }

    private static string ProblemText(int code) => code switch
    {
        1 => "Device is not configured correctly (code 1)",
        3 => "Driver may be corrupted or system low on memory (code 3)",
        10 => "Device cannot start (code 10)",
        12 => "Not enough free resources (code 12)",
        14 => "Restart required (code 14)",
        18 => "Reinstall the drivers (code 18)",
        19 => "Registry information is damaged (code 19)",
        21 => "Windows is removing this device (code 21)",
        22 => "Device is disabled (code 22)",
        24 => "Device is not present or not working (code 24)",
        28 => "Drivers are not installed (code 28)",
        29 => "Disabled in firmware (code 29)",
        31 => "Cannot load required drivers (code 31)",
        32 => "Driver service is disabled (code 32)",
        33 => "Cannot determine required resources (code 33)",
        35 => "Firmware does not include resources (code 35)",
        37 => "Driver initialization failed (code 37)",
        38 => "Previous instance of driver still in memory (code 38)",
        39 => "Cannot load driver, possibly corrupted (code 39)",
        40 => "Service key information is invalid (code 40)",
        41 => "Driver loaded but device not found (code 41)",
        43 => "Device reported a problem (code 43)",
        44 => "Device was stopped by an application (code 44)",
        45 => "Device is not connected (code 45)",
        46 => "Device unavailable, system shutting down (code 46)",
        47 => "Prepared for safe removal (code 47)",
        48 => "Driver blocked (code 48)",
        49 => "System hive too large (code 49)",
        52 => "Driver signature cannot be verified (code 52)",
        _ => "Device Manager error code " + code
    };
}
