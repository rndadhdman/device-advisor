using System.Globalization;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Collectors;

internal static class UpdatesCollector
{
    /// <summary>Windows Update Agent history, read once and shared with the security checks. Call Invalidate() after installing updates.</summary>
    internal static Lazy<List<UpdateHistoryItem>> History { get; private set; } = NewHistory();

    /// <summary>Installed hotfix dates (Win32_QuickFixEngineering), read once.</summary>
    internal static Lazy<List<DateTime>> HotfixDates { get; private set; } = NewHotfixDates();

    /// <summary>Most recent OS-level update (cumulative, feature, driver, .NET…), ignoring definition and Store app updates.</summary>
    internal static Lazy<DateTime?> LastOsUpdate { get; private set; } = NewLastOsUpdate();

    public static void Invalidate()
    {
        History = NewHistory();
        HotfixDates = NewHotfixDates();
        LastOsUpdate = NewLastOsUpdate();
    }

    private static Lazy<List<UpdateHistoryItem>> NewHistory() => new(ReadUpdateHistory, LazyThreadSafetyMode.ExecutionAndPublication);

    private static Lazy<List<DateTime>> NewHotfixDates() => new(() =>
        Wmi.Query("SELECT InstalledOn FROM Win32_QuickFixEngineering")
            .Select(q => ParseQfeDate(Wmi.Str(q, "InstalledOn")))
            .Where(d => d is not null).Select(d => d!.Value).ToList(), LazyThreadSafetyMode.ExecutionAndPublication);

    private static Lazy<DateTime?> NewLastOsUpdate() => new(() =>
    {
        var fromHistory = History.Value
            .Where(h => h.Result == "Succeeded" && h.Category is not ("Definitions" or "Store app"))
            .Select(h => (DateTime?)h.Date).DefaultIfEmpty(null).Max();
        var fromQfe = HotfixDates.Value.Count > 0 ? HotfixDates.Value.Max() : (DateTime?)null;
        if (fromHistory is null) return fromQfe;
        if (fromQfe is null) return fromHistory;
        return fromQfe > fromHistory ? fromQfe : fromHistory;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    public const string AvailableCardTitle = "Available updates";

    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("updates", "Windows Update", "", "Available updates, update history, installed hotfixes and Windows Update configuration");

        var qfe = Wmi.Query("SELECT HotFixID, Description, InstalledOn, InstalledBy, Caption FROM Win32_QuickFixEngineering");
        var history = History.Value;
        var lastOs = LastOsUpdate.Value;
        var lastDefinitions = history.Where(h => h.Result == "Succeeded" && h.Category == "Definitions").Select(h => (DateTime?)h.Date).DefaultIfEmpty(null).Max();
        var lastStore = history.Where(h => h.Result == "Succeeded" && h.Category == "Store app").Select(h => (DateTime?)h.Date).DefaultIfEmpty(null).Max();

        p.LastUpdateInstalled = lastOs;
        p.UpdateCount = Math.Max(qfe.Count, history.Count(h => h.Result == "Succeeded" && h.Category != "Store app"));

        var daysSince = lastOs is null ? int.MaxValue : (int)(DateTime.Now - lastOs.Value).TotalDays;
        var recencyStatus = daysSince <= 45 ? RowStatus.Good : daysSince <= 90 ? RowStatus.Warning : RowStatus.Critical;

        var wu = Wmi.First("SELECT State, StartMode FROM Win32_Service WHERE Name = 'wuauserv'");
        var au = Reg.GetInt(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "AUOptions")
                 ?? Reg.GetInt(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update", "AUOptions");
        var noAuto = Reg.GetInt(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate") == 1;
        var wsus = Reg.GetString(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "WUServer");
        var pauseUntil = Reg.GetString(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", "PauseUpdatesExpiryTime");
        var deferFeature = Reg.GetInt(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", "DeferFeatureUpdatesPeriodInDays");
        var deferQuality = Reg.GetInt(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", "DeferQualityUpdatesPeriodInDays");
        var failed = history.Count(h => h.Result == "Failed");

        // Placeholder; the Windows Update page replaces this card after a live check.
        var available = s.AddCard(AvailableCardTitle, "Not checked yet");
        available.Add("Status", "Use Check for updates to search Windows Update for updates that are not installed on this device.", RowStatus.Info);

        var status = s.AddCard("Windows Update status");
        status.Add("Last Windows update", lastOs is null ? "Unknown" : $"{Fmt.Date(lastOs)} ({Fmt.DaysAgo(lastOs)})", lastOs is null ? RowStatus.Warning : recencyStatus)
            .Add("Last definition update", lastDefinitions is null ? "" : $"{Fmt.Date(lastDefinitions)} ({Fmt.DaysAgo(lastDefinitions)})")
            .Add("Last Store app update", lastStore is null ? "" : $"{Fmt.Date(lastStore)} ({Fmt.DaysAgo(lastStore)})")
            .Add("Installed hotfixes (QFE)", qfe.Count.ToString())
            .Add("Update history entries", history.Count.ToString())
            .Add("Failed updates in history", failed.ToString(), failed > 0 ? RowStatus.Info : RowStatus.None)
            .Add("Windows Update service", Fmt.Join(Wmi.Str(wu, "State"), Wmi.Str(wu, "StartMode").Length > 0 ? "(" + Wmi.Str(wu, "StartMode") + ")" : ""), Wmi.Str(wu, "StartMode") == "Disabled" ? RowStatus.Critical : RowStatus.None)
            .Add("Automatic updates", noAuto ? "Disabled by policy" : au switch
            {
                1 => "Never check (policy)",
                2 => "Notify before download",
                3 => "Download, notify before install",
                4 => "Automatic download and install",
                5 => "Local admin chooses",
                _ => "Windows default (automatic)"
            }, noAuto || au == 1 ? RowStatus.Critical : RowStatus.None)
            .AddIf(!string.IsNullOrEmpty(wsus), "WSUS server", wsus)
            .AddIf(!string.IsNullOrEmpty(pauseUntil), "Updates paused until", pauseUntil, RowStatus.Warning)
            .AddIf(deferFeature > 0, "Feature update deferral", deferFeature + " days")
            .AddIf(deferQuality > 0, "Quality update deferral", deferQuality + " days");

        if (history.Count > 0)
        {
            var t = new InfoTable("Date", "Update", "KB", "Type", "Result") { ColumnWeights = new[] { 0.9, 3.4, 0.8, 0.9, 0.8 } };
            foreach (var h in history.OrderByDescending(h => h.Date).Take(150))
                t.Add(h, h.Result == "Failed" ? RowStatus.Warning : RowStatus.None, Fmt.Date(h.Date), h.Title, h.Kb, h.Category, h.Operation == "Uninstall" ? "Uninstalled" : h.Result);
            var c = s.AddCard("Update history", $"Most recent {Math.Min(150, history.Count)} of {history.Count} entries");
            c.Table = t;
            c.Note = "Double-click an entry for the full description, support links and uninstall option.";
        }

        if (qfe.Count > 0)
        {
            var t = new InfoTable("Hotfix", "Description", "Installed on", "Installed by") { ColumnWeights = new[] { 1.0, 1.4, 1.0, 1.4 } };
            foreach (var q in qfe.OrderByDescending(q => ParseQfeDate(Wmi.Str(q, "InstalledOn")) ?? DateTime.MinValue).ThenByDescending(q => Wmi.Str(q, "HotFixID")))
            {
                var item = new HotfixItem
                {
                    Id = Wmi.Str(q, "HotFixID"),
                    Description = Wmi.Str(q, "Description"),
                    InstalledOn = Fmt.Date(ParseQfeDate(Wmi.Str(q, "InstalledOn"))),
                    InstalledBy = Wmi.Str(q, "InstalledBy"),
                    Caption = Wmi.Str(q, "Caption")
                };
                t.Add(item, RowStatus.None, item.Id, item.Description, item.InstalledOn, item.InstalledBy);
            }
            s.AddCard("Installed hotfixes", $"{qfe.Count} hotfix(es) reported by Windows").Table = t;
        }
        else
        {
            s.AddCard("Installed hotfixes").Add("Status", "No hotfixes reported", RowStatus.Info);
        }

        s.Summary = lastOs is null ? $"{qfe.Count} hotfixes" : $"Last update {Fmt.DaysAgo(lastOs)} · {qfe.Count} hotfixes";
        return s;
    }

    /// <summary>Builds the "Available updates" card from a live search result.</summary>
    public static InfoCard BuildAvailableCard(IReadOnlyList<UpdateItem> updates, DateTime checkedAt)
    {
        var card = new InfoCard(AvailableCardTitle, $"Checked {checkedAt:yyyy-MM-dd HH:mm}");
        if (updates.Count == 0)
        {
            card.Add("Status", "This device is up to date. No updates are waiting to be installed.", RowStatus.Good);
            card.Status = RowStatus.Good;
            card.StatusText = "Up to date";
            return card;
        }

        var t = new InfoTable("Update", "KB", "Type", "Severity", "Size", "Status") { ColumnWeights = new[] { 3.4, 0.9, 1.0, 0.8, 0.7, 1.2 }, ActivateOnSelect = true };
        foreach (var u in updates)
        {
            var rs = u.Severity is "Critical" or "Important" ? RowStatus.Critical : u.Categories.Contains("Security", StringComparison.OrdinalIgnoreCase) ? RowStatus.Warning : RowStatus.Info;
            t.Add(u, rs, u.Title, u.Kb, u.Type == "Driver" ? "Driver" : FirstCategory(u.Categories), u.Severity, u.SizeBytes > 0 ? Fmt.Bytes((ulong)u.SizeBytes, 0) : "", u.IsDownloaded ? "Downloaded" : "Pending download");
        }
        card.Table = t;
        var critical = updates.Count(u => u.Severity is "Critical" or "Important");
        card.Status = critical > 0 ? RowStatus.Critical : RowStatus.Warning;
        card.StatusText = updates.Count == 1 ? "1 update available" : $"{updates.Count} updates available";
        card.Note = "Click an update to see what it contains and to install it on its own.";
        return card;
    }

    private static string FirstCategory(string categories)
    {
        var first = categories.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(c => c != "Windows 11" && c != "Windows 10") ?? categories.Split(',').FirstOrDefault() ?? "";
        return first.Length > 24 ? first.Substring(0, 24) + "…" : first;
    }

    private static DateTime? ParseQfeDate(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTime.TryParse(s, CultureInfo.CurrentCulture, DateTimeStyles.None, out d)) return d;
        return null;
    }

    internal static string Categorize(string title, string kb)
    {
        if (Regex.IsMatch(title, @"^[0-9A-Z]{12}-")) return "Store app";
        if (title.Contains("Security Intelligence Update", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Definition Update", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Antimalware Platform", StringComparison.OrdinalIgnoreCase)
            || kb is "KB2267602" or "KB4052623") return "Definitions";
        if (title.Contains("Malicious Software Removal", StringComparison.OrdinalIgnoreCase)) return "MSRT";
        if (title.Contains("Cumulative Update", StringComparison.OrdinalIgnoreCase)) return "Cumulative update";
        if (title.Contains("Feature Update", StringComparison.OrdinalIgnoreCase) || title.StartsWith("Windows 11, version", StringComparison.OrdinalIgnoreCase) || title.Contains("Upgrade to", StringComparison.OrdinalIgnoreCase)) return "Feature update";
        if (title.Contains("Servicing Stack", StringComparison.OrdinalIgnoreCase)) return "Servicing stack";
        if (title.Contains(".NET", StringComparison.OrdinalIgnoreCase)) return ".NET";
        if (title.Contains("Driver", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(title, @" - \d+(\.\d+){1,3}$")) return "Driver";
        if (title.Contains("Security Update", StringComparison.OrdinalIgnoreCase)) return "Security update";
        return "Update";
    }

    /// <summary>Reads the Windows Update Agent history via the COM automation API.</summary>
    private static List<UpdateHistoryItem> ReadUpdateHistory()
    {
        var list = new List<UpdateHistoryItem>();
        try
        {
            var type = Type.GetTypeFromProgID("Microsoft.Update.Session");
            if (type is null) return list;
            dynamic session = Activator.CreateInstance(type)!;
            dynamic searcher = session.CreateUpdateSearcher();
            int count = searcher.GetTotalHistoryCount();
            if (count <= 0) return list;
            dynamic history = searcher.QueryHistory(0, Math.Min(count, 500));
            foreach (dynamic entry in history)
            {
                try
                {
                    string title = entry.Title ?? "";
                    if (string.IsNullOrWhiteSpace(title)) continue;
                    DateTime date = entry.Date;
                    int result = entry.ResultCode;
                    int op = entry.Operation;
                    var kb = Regex.Match(title, @"KB\d{6,}", RegexOptions.IgnoreCase).Value.ToUpperInvariant();
                    var item = new UpdateHistoryItem
                    {
                        Date = date.ToLocalTime(),
                        Title = title,
                        Kb = kb,
                        Result = WindowsUpdateService.ResultText(result),
                        Operation = op == 1 ? "Install" : op == 2 ? "Uninstall" : "",
                        Category = Categorize(title, kb)
                    };
                    try { item.Description = (string)(entry.Description ?? ""); } catch { }
                    try { item.SupportUrl = (string)(entry.SupportUrl ?? ""); } catch { }
                    try { item.HResult = (int)entry.HResult; } catch { }
                    try { item.UpdateId = (string)entry.UpdateIdentity.UpdateID; } catch { }
                    try { item.ClientApplication = (string)(entry.ClientApplicationID ?? ""); } catch { }
                    list.Add(item);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return list;
    }
}
