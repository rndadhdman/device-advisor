using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Collectors;

internal static class DeviceCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("device", "Device", "", "Manufacturer, model, firmware, motherboard, TPM and battery");

        var cs = Wmi.First("SELECT * FROM Win32_ComputerSystem");
        var csp = Wmi.First("SELECT * FROM Win32_ComputerSystemProduct");
        var bios = Wmi.First("SELECT * FROM Win32_BIOS");
        var board = Wmi.First("SELECT * FROM Win32_BaseBoard");
        var enclosure = Wmi.First("SELECT * FROM Win32_SystemEnclosure");

        var manufacturer = Wmi.Str(cs, "Manufacturer");
        var model = Wmi.Str(cs, "Model");
        var serial = Wmi.Str(bios, "SerialNumber");
        if (string.IsNullOrEmpty(serial) || serial.Contains("O.E.M.", StringComparison.OrdinalIgnoreCase))
            serial = Wmi.Str(csp, "IdentifyingNumber");

        p.Manufacturer = manufacturer;
        p.Model = model;
        p.SerialNumber = serial;

        var chassisTypes = ChassisNames(enclosure);
        var systemType = Wmi.Int(cs, "PCSystemType") switch
        {
            1 => "Desktop",
            2 => "Mobile / laptop",
            3 => "Workstation",
            4 => "Enterprise server",
            5 => "SOHO server",
            6 => "Appliance PC",
            7 => "Performance server",
            8 => "Maximum",
            _ => "Unspecified"
        };

        var device = s.AddCard("System");
        device.Add("Manufacturer", manufacturer)
            .Add("Model", model)
            .Add("System family", Wmi.Str(cs, "SystemFamily"))
            .Add("System SKU", Wmi.Str(cs, "SystemSKUNumber"))
            .Add("Serial number", serial)
            .Add("Asset tag", Wmi.Str(enclosure, "SMBIOSAssetTag"))
            .Add("System UUID", Wmi.Str(csp, "UUID"))
            .Add("Chassis type", chassisTypes)
            .Add("System type", systemType)
            .Add("Version", Wmi.Str(csp, "Version"))
            .Add("Power state", PowerState(cs));

        // ---- Firmware ----
        var firmwareType = Reg.GetInt(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control", "PEFirmwareType") switch
        {
            1 => "Legacy BIOS",
            2 => "UEFI",
            _ => ""
        };
        var secureBoot = Reg.GetInt(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled");
        var biosVersion = Wmi.Str(bios, "SMBIOSBIOSVersion");
        p.BiosVersion = biosVersion;

        var fw = s.AddCard("Firmware (BIOS / UEFI)");
        fw.Add("Vendor", Wmi.Str(bios, "Manufacturer"))
            .Add("Version", biosVersion)
            .Add("Release date", Fmt.Date(Wmi.Date(bios, "ReleaseDate")))
            .Add("Firmware mode", firmwareType)
            .Add("Secure Boot", secureBoot switch
            {
                1 => "Enabled",
                0 => "Disabled",
                _ => "Not supported / unknown"
            }, secureBoot switch
            {
                1 => RowStatus.Good,
                0 => RowStatus.Warning,
                _ => RowStatus.Info
            })
            .Add("SMBIOS version", Fmt.Join(Wmi.Str(bios, "SMBIOSMajorVersion"), Wmi.Str(bios, "SMBIOSMinorVersion")).Replace(" ", "."))
            .Add("BIOS characteristics", Wmi.Str(bios, "Name"));

        // ---- Motherboard ----
        var mb = s.AddCard("Motherboard");
        mb.Add("Manufacturer", Wmi.Str(board, "Manufacturer"))
            .Add("Product", Wmi.Str(board, "Product"))
            .Add("Version", Wmi.Str(board, "Version"))
            .Add("Serial number", Wmi.Str(board, "SerialNumber"))
            .Add("Chassis manufacturer", Wmi.Str(enclosure, "Manufacturer"))
            .Add("Chassis serial", Wmi.Str(enclosure, "SerialNumber"));

        // ---- TPM ----
        var tpm = s.AddCard("Trusted Platform Module");
        if (Wmi.TryQuery("SELECT * FROM Win32_Tpm", @"root\cimv2\Security\MicrosoftTpm", out var tpms, out var tpmErr))
        {
            var t = tpms.FirstOrDefault();
            if (t is null)
            {
                tpm.Add("TPM present", "No", RowStatus.Warning);
            }
            else
            {
                var spec = Wmi.Str(t, "SpecVersion");
                var version = spec.Split(',').FirstOrDefault()?.Trim() ?? spec;
                var enabled = Wmi.Bool(t, "IsEnabled_InitialValue") ?? false;
                var activated = Wmi.Bool(t, "IsActivated_InitialValue") ?? false;
                var owned = Wmi.Bool(t, "IsOwned_InitialValue") ?? false;
                tpm.Add("TPM present", "Yes", RowStatus.Good)
                    .Add("Specification version", version, version.StartsWith("2") ? RowStatus.Good : RowStatus.Warning)
                    .Add("Enabled", Fmt.YesNo(enabled), enabled ? RowStatus.Good : RowStatus.Warning)
                    .Add("Activated", Fmt.YesNo(activated))
                    .Add("Owned", Fmt.YesNo(owned))
                    .Add("Manufacturer", Wmi.Str(t, "ManufacturerIdTxt"))
                    .Add("Manufacturer version", Wmi.Str(t, "ManufacturerVersion"))
                    .Add("Physical presence version", Wmi.Str(t, "PhysicalPresenceVersionInfo"));
            }
        }
        else
        {
            tpm.Add("TPM status", tpmErr ?? "Unavailable", RowStatus.Info);
            tpm.Note = "Run Device Advisor as an administrator to read TPM details.";
        }

        // ---- Battery (laptops) ----
        var batteries = Wmi.Query("SELECT * FROM Win32_Battery");
        if (batteries.Count > 0)
        {
            var b = batteries[0];
            var charge = Wmi.Int(b, "EstimatedChargeRemaining");
            var status = Wmi.Int(b, "BatteryStatus") switch
            {
                1 => "Discharging",
                2 => "On AC power",
                3 => "Fully charged",
                4 => "Low",
                5 => "Critical",
                6 => "Charging",
                7 => "Charging (high)",
                8 => "Charging (low)",
                9 => "Charging (critical)",
                10 => "Undefined",
                11 => "Partially charged",
                _ => ""
            };
            var bat = s.AddCard("Battery");
            bat.Add("Name", Wmi.Str(b, "Name"))
                .Add("Status", status)
                .Add("Charge remaining", charge + "%", charge < 15 ? RowStatus.Warning : RowStatus.None)
                .Add("Chemistry", Chemistry(Wmi.Int(b, "Chemistry")))
                .Add("Design voltage", Wmi.Long(b, "DesignVoltage") > 0 ? (Wmi.Long(b, "DesignVoltage") / 1000.0).ToString("0.00") + " V" : "");

            var full = Wmi.First("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", @"root\wmi");
            var design = Wmi.First("SELECT DesignedCapacity FROM BatteryStaticData", @"root\wmi");
            var fullCap = Wmi.Long(full, "FullChargedCapacity");
            var designCap = Wmi.Long(design, "DesignedCapacity");
            if (fullCap > 0 && designCap > 0)
            {
                var health = 100.0 * fullCap / designCap;
                bat.Add("Design capacity", designCap.ToString("N0") + " mWh")
                    .Add("Full charge capacity", fullCap.ToString("N0") + " mWh")
                    .Add("Battery health", Fmt.Percent(Math.Min(100, health)), health < 60 ? RowStatus.Warning : RowStatus.Good);
            }
            var cycles = Wmi.Long(Wmi.First("SELECT CycleCount FROM BatteryCycleCount", @"root\wmi"), "CycleCount");
            if (cycles > 0) bat.Add("Cycle count", cycles.ToString("N0"));
        }

        s.Summary = Fmt.Join(manufacturer, model) + (string.IsNullOrEmpty(serial) ? "" : " · S/N " + serial);
        return s;
    }

    private static string PowerState(System.Management.ManagementBaseObject? cs)
    {
        var pm = Wmi.Int(cs, "PowerSupplyState");
        return pm switch
        {
            1 => "Other",
            2 => "Unknown",
            3 => "Safe",
            4 => "Warning",
            5 => "Critical",
            6 => "Non-recoverable",
            _ => ""
        };
    }

    private static string Chemistry(int c) => c switch
    {
        1 => "Other",
        2 => "Unknown",
        3 => "Lead acid",
        4 => "Nickel cadmium",
        5 => "Nickel metal hydride",
        6 => "Lithium-ion",
        7 => "Zinc air",
        8 => "Lithium polymer",
        _ => ""
    };

    private static string ChassisNames(System.Management.ManagementBaseObject? enclosure)
    {
        if (enclosure is null) return "";
        try
        {
            if (enclosure["ChassisTypes"] is not ushort[] types) return "";
            return string.Join(", ", types.Select(t => (int)t switch
            {
                1 => "Other",
                2 => "Unknown",
                3 => "Desktop",
                4 => "Low profile desktop",
                5 => "Pizza box",
                6 => "Mini tower",
                7 => "Tower",
                8 => "Portable",
                9 => "Laptop",
                10 => "Notebook",
                11 => "Hand held",
                12 => "Docking station",
                13 => "All in one",
                14 => "Sub notebook",
                15 => "Space-saving",
                16 => "Lunch box",
                17 => "Main system chassis",
                18 => "Expansion chassis",
                19 => "Sub chassis",
                20 => "Bus expansion chassis",
                21 => "Peripheral chassis",
                22 => "Storage chassis",
                23 => "Rack mount chassis",
                24 => "Sealed-case PC",
                30 => "Tablet",
                31 => "Convertible",
                32 => "Detachable",
                33 => "IoT gateway",
                34 => "Embedded PC",
                35 => "Mini PC",
                36 => "Stick PC",
                _ => "Type " + t
            }));
        }
        catch
        {
            return "";
        }
    }
}
