using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class ProcessesCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("processes", "Processes", "", "Running processes with CPU, memory, owner, publisher and signature");

        var items = ProcessService.Snapshot();
        var os = Wmi.First("SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem");
        var total = Wmi.ULong(os, "TotalVisibleMemorySize") * 1024;
        var free = Wmi.ULong(os, "FreePhysicalMemory") * 1024;
        var cpuTotal = items.Sum(i => i.CpuPercent);
        var unsigned = items.Where(i => !i.IsSigned && !i.IsProtected && i.Path.Length > 0).ToList();

        var summary = s.AddCard("Summary", $"Sampled {DateTime.Now:HH:mm:ss}");
        summary.Add("Processes", items.Count.ToString())
            .Add("CPU in use", Fmt.Percent(Math.Min(100, cpuTotal)), cpuTotal > 85 ? RowStatus.Warning : RowStatus.None)
            .Add("Memory in use", total == 0 ? "" : $"{Fmt.Gb(total - free)} of {Fmt.Gb(total)} ({Fmt.Percent(100.0 * (total - free) / total)})", total > 0 && free < total * 0.1 ? RowStatus.Warning : RowStatus.None)
            .Add("Top CPU", string.Join(", ", items.Where(i => i.Pid > 4 && !i.IsCurrentProcess).Take(3).Select(i => $"{i.Name} {i.CpuPercent:0.#}%")))
            .Add("Top memory", string.Join(", ", items.Where(i => i.Pid > 4 && !i.IsCurrentProcess).OrderByDescending(i => i.WorkingSet).Take(3).Select(i => $"{i.Name} {Fmt.Bytes((ulong)i.WorkingSet, 0)}")))
            .Add("Unsigned executables running", unsigned.Count.ToString(), unsigned.Count > 0 ? RowStatus.Info : RowStatus.Good)
            .Add("Signed-by-Microsoft", items.Count(i => i.Signature.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)).ToString());
        summary.Note = "Double-click a process to end it, change its priority, open its folder or check its hash on VirusTotal. Refresh the page for a new sample.";

        if (unsigned.Count > 0)
        {
            var t = new InfoTable("Process", "PID", "User", "Signature", "Path") { ColumnWeights = new[] { 1.4, 0.5, 1.0, 1.6, 3.0 } };
            foreach (var i in unsigned.OrderBy(i => i.Name)) t.Add(i, RowStatus.Info, i.Name, i.Pid.ToString(), i.User, i.Signature, i.Path);
            var c = s.AddCard("Unsigned or unverifiable executables", $"{unsigned.Count} process(es)");
            c.Table = t;
            c.Note = "Unsigned does not mean malicious (many open-source and in-house tools are unsigned), but each one is worth recognising.";
        }

        var all = new InfoTable("Process", "PID", "CPU", "Memory", "User", "Company", "Signature", "Path") { ColumnWeights = new[] { 1.4, 0.5, 0.5, 0.7, 0.9, 1.3, 1.4, 2.6 } };
        foreach (var i in items)
            all.Add(i, RowStatus.None, i.Name, i.Pid.ToString(), i.CpuPercent >= 0.05 ? i.CpuPercent.ToString("0.#") + "%" : "", i.WorkingSet > 0 ? Fmt.Bytes((ulong)i.WorkingSet, 0) : "", i.User, i.Company, i.Signature, i.Path);
        s.AddCard("All processes", $"{items.Count} process(es), sorted by CPU").Table = all;

        s.Summary = $"{items.Count} processes · CPU {Math.Min(100, cpuTotal):0}%";
        return s;
    }
}
