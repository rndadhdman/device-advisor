using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class PrintersCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("printers", "Printers", "", "Installed printers, drivers, ports and status");

        var printers = Wmi.Query("SELECT * FROM Win32_Printer");
        var table = new InfoTable("Printer", "Driver", "Port", "Default", "Shared", "Network", "Status")
        {
            ColumnWeights = new[] { 2.0, 1.8, 1.4, 0.6, 0.6, 0.7, 1.0 }
        };

        foreach (var pr in printers.OrderByDescending(x => Wmi.Bool(x, "Default") == true).ThenBy(x => Wmi.Str(x, "Name")))
        {
            var offline = Wmi.Bool(pr, "WorkOffline") == true;
            var status = Wmi.Int(pr, "PrinterStatus") switch
            {
                1 => "Other",
                2 => "Unknown",
                3 => "Idle",
                4 => "Printing",
                5 => "Warming up",
                6 => "Stopped",
                7 => "Offline",
                _ => Wmi.Str(pr, "Status")
            };
            if (offline) status = "Offline";
            var item = new PrinterItem
            {
                Name = Wmi.Str(pr, "Name"),
                Driver = Wmi.Str(pr, "DriverName"),
                Port = Wmi.Str(pr, "PortName"),
                IsDefault = Wmi.Bool(pr, "Default") == true,
                IsShared = Wmi.Bool(pr, "Shared") == true,
                IsNetwork = Wmi.Bool(pr, "Network") == true,
                Status = status,
                Location = Wmi.Str(pr, "Location"),
                Comment = Wmi.Str(pr, "Comment")
            };
            table.Add(item,
                offline ? RowStatus.Info : RowStatus.None,
                item.Name,
                item.Driver,
                item.Port,
                item.IsDefault ? "Yes" : "",
                item.IsShared ? "Yes" : "",
                item.IsNetwork ? "Yes" : "",
                status);
        }

        var card = s.AddCard("Installed printers", $"{printers.Count} printer(s)");
        if (printers.Count == 0) card.Add("Status", "No printers are installed", RowStatus.Info);
        else card.Table = table;
        card.Note = "Double-click a printer to set it as default, print a test page or open its queue.";

        var def = printers.FirstOrDefault(x => Wmi.Bool(x, "Default") == true);
        s.Summary = $"{printers.Count} printer(s)" + (def is null ? "" : " · default: " + Wmi.Str(def, "Name"));
        return s;
    }
}
