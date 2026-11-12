using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class ServicesCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("services", "Services", "", "Windows services, their state, startup type and logon account");

        var services = Wmi.Query("SELECT Name, DisplayName, State, StartMode, StartName, PathName, Description, DelayedAutoStart, ProcessId, AcceptStop, AcceptPause, ServiceType FROM Win32_Service");
        var items = services.Select(x => new ServiceItem
        {
            Name = Wmi.Str(x, "Name"),
            DisplayName = Wmi.Str(x, "DisplayName"),
            Description = Wmi.Str(x, "Description"),
            State = Wmi.Str(x, "State"),
            StartMode = Wmi.Str(x, "StartMode"),
            DelayedAutoStart = Wmi.Bool(x, "DelayedAutoStart") == true,
            StartName = Wmi.Str(x, "StartName"),
            PathName = Wmi.Str(x, "PathName"),
            ProcessId = Wmi.Int(x, "ProcessId"),
            AcceptStop = Wmi.Bool(x, "AcceptStop") == true,
            AcceptPause = Wmi.Bool(x, "AcceptPause") == true,
            ServiceType = Wmi.Str(x, "ServiceType")
        }).ToList();

        var running = items.Count(x => x.IsRunning);
        var autoNotRunning = items.Where(x => x.StartMode == "Auto" && !x.IsRunning && !x.DelayedAutoStart).ToList();

        var summary = s.AddCard("Summary");
        summary.Add("Total services", items.Count.ToString())
            .Add("Running", running.ToString())
            .Add("Stopped", (items.Count - running).ToString())
            .Add("Automatic start", items.Count(x => x.StartMode == "Auto").ToString())
            .Add("Manual start", items.Count(x => x.StartMode == "Manual").ToString())
            .Add("Disabled", items.Count(x => x.StartMode == "Disabled").ToString())
            .Add("Automatic services not running", autoNotRunning.Count.ToString(), autoNotRunning.Count > 0 ? RowStatus.Info : RowStatus.Good);
        summary.Note = "Double-click a service to start, stop or restart it and to change its startup type.";

        if (autoNotRunning.Count > 0)
        {
            var t = new InfoTable("Service", "Display name", "State", "Log on as") { ColumnWeights = new[] { 1.2, 2.2, 0.7, 1.4 } };
            foreach (var x in autoNotRunning.OrderBy(x => x.DisplayName))
                t.Add(x, RowStatus.Info, x.Name, x.DisplayName, x.State, x.StartName);
            var c = s.AddCard("Automatic services that are not running");
            c.Table = t;
            c.Note = "Some automatic services stop intentionally once their work is complete (trigger-start services). Review anything unexpected.";
        }

        var all = new InfoTable("Service", "Display name", "State", "Startup type", "Log on as", "Path") { ColumnWeights = new[] { 1.2, 2.0, 0.6, 0.8, 1.2, 2.4 } };
        foreach (var x in items.OrderBy(x => x.DisplayName))
            all.Add(x, RowStatus.None, x.Name, x.DisplayName, x.State, StartModeText(x), x.StartName, x.PathName);
        s.AddCard("All services", $"{items.Count} service(s)").Table = all;

        s.Summary = $"{running} running of {items.Count}";
        return s;
    }

    internal static string StartModeText(ServiceItem x) => x.StartMode switch
    {
        "Auto" => x.DelayedAutoStart ? "Automatic (delayed)" : "Automatic",
        "Manual" => "Manual",
        "Disabled" => "Disabled",
        _ => x.StartMode
    };
}
