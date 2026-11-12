using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class MemoryCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("memory", "Memory", "", "Installed RAM, module details, slots and virtual memory");

        var modules = Wmi.Query("SELECT * FROM Win32_PhysicalMemory");
        var array = Wmi.First("SELECT * FROM Win32_PhysicalMemoryArray WHERE Use = 3");
        var os = Wmi.First("SELECT TotalVisibleMemorySize, FreePhysicalMemory, TotalVirtualMemorySize, FreeVirtualMemory FROM Win32_OperatingSystem");
        var pageFiles = Wmi.Query("SELECT * FROM Win32_PageFileUsage");

        var installed = modules.Aggregate(0UL, (acc, m) => acc + Wmi.ULong(m, "Capacity"));
        var totalVisible = Wmi.ULong(os, "TotalVisibleMemorySize") * 1024;
        var free = Wmi.ULong(os, "FreePhysicalMemory") * 1024;
        var used = totalVisible > free ? totalVisible - free : 0;
        var usedPct = totalVisible == 0 ? 0 : 100.0 * used / totalVisible;
        if (installed == 0) installed = totalVisible;

        var slots = Wmi.Int(array, "MemoryDevices");
        var maxCapKb = Wmi.ULong(array, "MaxCapacityEx");
        if (maxCapKb == 0) maxCapKb = Wmi.ULong(array, "MaxCapacity");

        p.Memory = Fmt.Gb(installed);

        var summary = s.AddCard("Summary");
        summary.Add("Installed memory", Fmt.Gb(installed))
            .Add("Usable memory", Fmt.Gb(totalVisible))
            .Add("In use", $"{Fmt.Gb(used)} ({Fmt.Percent(usedPct)})", usedPct > 90 ? RowStatus.Warning : RowStatus.None)
            .Add("Available", Fmt.Gb(free))
            .Add("Memory slots", slots > 0 ? $"{modules.Count} of {slots} used" : modules.Count + " modules")
            .Add("Maximum capacity", maxCapKb > 0 ? Fmt.Gb(maxCapKb * 1024) : "")
            .Add("Virtual memory (total)", Fmt.Gb(Wmi.ULong(os, "TotalVirtualMemorySize") * 1024))
            .Add("Virtual memory (free)", Fmt.Gb(Wmi.ULong(os, "FreeVirtualMemory") * 1024))
            .Add("Error correction", ErrorCorrection(Wmi.Int(array, "MemoryErrorCorrection")));

        foreach (var pf in pageFiles)
        {
            summary.Add("Page file", $"{Wmi.Str(pf, "Name")} — {Wmi.Long(pf, "AllocatedBaseSize"):N0} MB allocated, {Wmi.Long(pf, "CurrentUsage"):N0} MB in use");
        }

        if (modules.Count > 0)
        {
            var table = new InfoTable("Slot", "Capacity", "Type", "Speed", "Form factor", "Manufacturer", "Part number", "Serial")
            {
                ColumnWeights = new[] { 1.3, 0.9, 0.9, 1.0, 0.9, 1.1, 1.6, 1.2 }
            };
            foreach (var m in modules.OrderBy(m => Wmi.Str(m, "DeviceLocator")))
            {
                var speed = Wmi.Long(m, "ConfiguredClockSpeed");
                var rated = Wmi.Long(m, "Speed");
                var speedText = speed > 0 && rated > 0 && speed != rated ? $"{speed} MT/s (rated {rated})" : (speed > 0 ? speed : rated) + " MT/s";
                var slotName = Wmi.Str(m, "DeviceLocator");
                var bank = Wmi.Str(m, "BankLabel");
                if (!string.IsNullOrEmpty(bank) && !slotName.Contains(bank, StringComparison.OrdinalIgnoreCase)) slotName = $"{bank} / {slotName}";
                table.Add(
                    slotName,
                    Fmt.Gb(Wmi.ULong(m, "Capacity")),
                    MemoryType(Wmi.Int(m, "SMBIOSMemoryType"), Wmi.Int(m, "MemoryType")),
                    speedText,
                    FormFactor(Wmi.Int(m, "FormFactor")),
                    Wmi.Str(m, "Manufacturer"),
                    Wmi.Str(m, "PartNumber"),
                    Wmi.Str(m, "SerialNumber"));
            }
            s.AddCard("Memory modules", $"{modules.Count} module(s) detected").Table = table;
        }

        var type = modules.Count > 0 ? MemoryType(Wmi.Int(modules[0], "SMBIOSMemoryType"), Wmi.Int(modules[0], "MemoryType")) : "";
        s.Summary = Fmt.Join(Fmt.Gb(installed), type) + $" · {modules.Count} module(s)";
        return s;
    }

    private static string ErrorCorrection(int v) => v switch
    {
        0 => "Reserved",
        1 => "Other",
        2 => "Unknown",
        3 => "None",
        4 => "Parity",
        5 => "Single-bit ECC",
        6 => "Multi-bit ECC",
        7 => "CRC",
        _ => ""
    };

    private static string FormFactor(int v) => v switch
    {
        8 => "DIMM",
        9 => "TSOP",
        11 => "RIMM",
        12 => "SODIMM",
        13 => "SRIMM",
        14 => "SMD",
        15 => "SSMP",
        16 => "QFP",
        17 => "TQFP",
        18 => "SOIC",
        19 => "LCC",
        20 => "PLCC",
        21 => "BGA",
        22 => "FPBGA",
        23 => "LGA",
        0 => "Unknown",
        _ => "Type " + v
    };

    private static string MemoryType(int smbios, int legacy)
    {
        var t = smbios switch
        {
            20 => "DDR",
            21 => "DDR2",
            22 => "DDR2 FB-DIMM",
            24 => "DDR3",
            26 => "DDR4",
            27 => "LPDDR",
            28 => "LPDDR2",
            29 => "LPDDR3",
            30 => "LPDDR4",
            34 => "DDR5",
            35 => "LPDDR5",
            36 => "LPDDR5X",
            _ => ""
        };
        if (!string.IsNullOrEmpty(t)) return t;
        return legacy switch
        {
            20 => "DDR",
            21 => "DDR2",
            24 => "DDR3",
            26 => "DDR4",
            _ => ""
        };
    }
}
