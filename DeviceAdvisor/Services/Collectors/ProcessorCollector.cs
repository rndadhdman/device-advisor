using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class ProcessorCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("cpu", "Processor", "", "CPU model, cores, clock speeds, cache and virtualization support");

        var cpus = Wmi.Query("SELECT * FROM Win32_Processor");
        var cs = Wmi.First("SELECT HypervisorPresent, NumberOfProcessors, NumberOfLogicalProcessors FROM Win32_ComputerSystem");

        if (cpus.Count == 0)
        {
            s.AddCard("Processor").Add("Status", "No processor information was returned by WMI", RowStatus.Warning);
            return s;
        }

        var index = 1;
        foreach (var cpu in cpus)
        {
            var name = Regex.Replace(Wmi.Str(cpu, "Name"), @"\s+", " ");
            var cores = Wmi.Int(cpu, "NumberOfCores");
            var threads = Wmi.Int(cpu, "NumberOfLogicalProcessors");
            var maxClock = Wmi.Long(cpu, "MaxClockSpeed");
            var curClock = Wmi.Long(cpu, "CurrentClockSpeed");
            var caption = Wmi.Str(cpu, "Caption");
            var fms = Regex.Match(caption, @"Family (\d+) Model (\d+) Stepping (\d+)");
            var arch = Wmi.Int(cpu, "Architecture") switch
            {
                0 => "x86",
                1 => "MIPS",
                2 => "Alpha",
                3 => "PowerPC",
                5 => "ARM",
                6 => "Itanium",
                9 => "x64",
                12 => "ARM64",
                _ => ""
            };
            var virt = Wmi.Bool(cpu, "VirtualizationFirmwareEnabled");
            var vmx = Wmi.Bool(cpu, "VMMonitorModeExtensions");
            var slat = Wmi.Bool(cpu, "SecondLevelAddressTranslationExtensions");
            var load = Wmi.Int(cpu, "LoadPercentage");
            var l2 = Wmi.Long(cpu, "L2CacheSize");
            var l3 = Wmi.Long(cpu, "L3CacheSize");

            if (index == 1) p.Processor = name;

            var card = s.AddCard(cpus.Count == 1 ? "Processor" : $"Processor {index}", name);
            card.Add("Name", name)
                .Add("Manufacturer", Wmi.Str(cpu, "Manufacturer"))
                .Add("Cores / threads", $"{cores} cores, {threads} threads")
                .Add("Base clock", Fmt.Mhz(maxClock))
                .Add("Current clock", Fmt.Mhz(curClock))
                .Add("Architecture", arch)
                .Add("Family / model / stepping", fms.Success ? $"{fms.Groups[1].Value} / {fms.Groups[2].Value} / {fms.Groups[3].Value}" : caption)
                .Add("Socket", Wmi.Str(cpu, "SocketDesignation"))
                .Add("L2 cache", l2 > 0 ? Fmt.Bytes((ulong)l2 * 1024, 0) : "")
                .Add("L3 cache", l3 > 0 ? Fmt.Bytes((ulong)l3 * 1024, 0) : "")
                .Add("Processor ID", Wmi.Str(cpu, "ProcessorId"))
                .Add("Data width", Wmi.Str(cpu, "DataWidth").Length > 0 ? Wmi.Str(cpu, "DataWidth") + "-bit" : "")
                .Add("Virtualization in firmware", Fmt.EnabledDisabled(virt), virt == true ? RowStatus.Good : virt == false ? RowStatus.Info : RowStatus.None)
                .Add("VM monitor mode extensions", Fmt.YesNo(vmx))
                .Add("Second level address translation", Fmt.YesNo(slat))
                .Add("Current load", load + "%")
                .Add("Status", Wmi.Str(cpu, "Status"));
            index++;
        }

        var summary = s.AddCard("Summary");
        summary.Add("Physical processors", Wmi.Str(cs, "NumberOfProcessors"))
            .Add("Logical processors", Wmi.Str(cs, "NumberOfLogicalProcessors"))
            .Add("Hypervisor present", Fmt.YesNo(Wmi.Bool(cs, "HypervisorPresent")))
            .Add("Environment processor count", Environment.ProcessorCount.ToString());

        var first = cpus[0];
        s.Summary = $"{p.Processor} · {Wmi.Int(first, "NumberOfCores")}C/{Wmi.Int(first, "NumberOfLogicalProcessors")}T";
        return s;
    }
}
