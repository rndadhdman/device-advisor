using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class EventLogCollector
{
    public static ReportSection Collect(SystemProfile p) => Build(EventLogService.ReadAll(), CrashCards.Scan());

    /// <summary>Builds the page from the events read and the crash scan (the self-test passes synthetic ones).</summary>
    internal static ReportSection Build(Dictionary<string, (List<EventItem> items, string? error)> all, Models.CrashScan crashes)
    {
        var s = new ReportSection("events", "Event log", "", $"Security-relevant events from the last {EventLogService.Days} days: sign-in failures, account changes, service installs, Defender activity and unexpected shutdowns");

        CrashCards.CoverEvents(all, crashes);
        var summary = s.AddCard("Summary", $"Last {EventLogService.Days} days");
        var total = 0;
        foreach (var c in EventLogService.Categories)
        {
            var (items, error) = all[c.Name];
            total += items.Count;
            var status = error is not null ? RowStatus.Info
                : items.Any(i => i.Severity == "Critical") ? RowStatus.Critical
                : items.Any(i => i.Severity == "Warning") ? (c.Name == EventLogService.FailedLogons && items.Count < 10 ? RowStatus.Info : RowStatus.Warning)
                : items.Count == 0 ? RowStatus.Good : RowStatus.None;
            summary.Add(c.Name, error is not null ? error : items.Count == 0 ? "None" : items.Count + (items.Count >= EventLogService.MaxPerCategory ? "+" : "") + " event(s)" + Latest(items), status);
        }
        var securityDenied = all.Values.Any(v => v.error is not null && v.error.Contains("administrator"));
        summary.Note = (securityDenied ? "The Security log (sign-ins and account changes) can only be read as administrator; use Restart as administrator in the top bar. " : "")
                       + "Double-click an event for its full details, the related user or service, and the matching Event Viewer view.";
        CrashCards.Add(s, crashes);

        foreach (var c in EventLogService.Categories)
        {
            var (items, error) = all[c.Name];
            if (items.Count == 0) continue;
            var card = s.AddCard(c.Name, Subtitle(c.Name, items));
            var t = new InfoTable("Time", "Event", "Details", "ID", "Log") { ColumnWeights = new[] { 1.1, 2.2, 4.2, 0.5, 0.9 } };
            foreach (var e in items)
            {
                // Individual failed sign-ins are Info in the table; the roll-up in the summary carries the severity so the overview is not flooded.
                var rs = e.Severity switch
                {
                    "Critical" => RowStatus.Critical,
                    "Warning" => c.Name == EventLogService.FailedLogons ? RowStatus.Info : RowStatus.Warning,
                    _ => e.Severity == "Info" && c.Name == EventLogService.ServiceInstalls ? RowStatus.None : RowStatus.Info
                };
                t.Add(e, rs, Fmt.DateTime(e.Time), e.Title, e.Summary, e.EventId.ToString(), ShortLog(e.Log));
            }
            card.Table = t;
            card.Note = Hint(c.Name, items);
        }

        s.Summary = securityDenied ? $"{total} events · Security log needs admin" : total == 0 ? "No notable events in 7 days" : $"{total} notable event(s) in 7 days";
        return s;
    }

    private static string Latest(List<EventItem> items) => items.Count == 0 ? "" : " · latest " + Fmt.DateTime(items.Max(i => i.Time));

    private static string ShortLog(string log) => log.Contains("Defender") ? "Defender" : log;

    private static string Subtitle(string category, List<EventItem> items)
    {
        var count = items.Count + (items.Count >= EventLogService.MaxPerCategory ? "+" : "");
        return category switch
        {
            EventLogService.FailedLogons => $"{count} failure(s) · {items.Select(i => i.Fields.GetValueOrDefault("TargetUserName", "")).Where(u => u.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count()} account(s) · {items.Select(i => i.Fields.GetValueOrDefault("IpAddress", "")).Where(ip => ip.Length > 0 && ip != "-").Distinct().Count()} source address(es)",
            EventLogService.ServiceInstalls => $"{count} service(s) installed",
            EventLogService.DefenderEvents => $"{count} event(s) · {items.Count(i => i.Severity == "Critical")} critical",
            _ => $"{count} event(s)"
        };
    }

    private static string? Hint(string category, List<EventItem> items) => category switch
    {
        EventLogService.FailedLogons => items.Count >= 20 ? "A burst of failures from one address or against several accounts suggests a password-guessing attempt; check the source addresses and consider the lockout policy on the Compliance page." : "A handful of failures is normal (mistyped passwords, stale saved credentials). Look for repeated attempts from a single source.",
        EventLogService.AccountChanges => "New local accounts and additions to Administrators should match a change you know about.",
        EventLogService.ServiceInstalls => "Services installed from user-writable folders or by script hosts are highlighted. Legitimate installers and updaters (browsers, Defender platform updates, tools like Sysinternals) also create services.",
        EventLogService.DefenderEvents => "Detections, failed remediations and protection being switched off are shown here; the Scanners page has the current threat list.",
        EventLogService.Shutdowns => "Unexpected shutdowns point at power loss, crashes (bugchecks) or hard resets. Reliability Monitor shows the full timeline.",
        EventLogService.LogTampering => "Clearing the audit log is something attackers do to cover their tracks. Confirm who cleared it and why.",
        _ => null
    };
}
