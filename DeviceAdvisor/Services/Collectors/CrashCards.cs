using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Crashes;

namespace DeviceAdvisor.Services.Collectors;

/// <summary>
/// The Event log page's "Crashes" card: every bugcheck this PC has recorded, with its name, the driver that probably
/// caused it and where the record came from. Crashes in the last 30 days are Warning rows (Critical when they repeat),
/// so they reach Findings; the bugcheck events they cover in the other Event log cards drop to Info.
/// When nothing could be read the card says why, place by place.
/// </summary>
internal static class CrashCards
{
    public const string CardTitle = "Crashes";

    /// <summary>Runs the crash scan; a failure becomes a scan that says why, never an exception.</summary>
    public static CrashScan Scan()
    {
        try
        {
            return CrashService.Scan();
        }
        catch (Exception ex)
        {
            Log.Warn("crash", "Crash scan failed: " + ex.Message);
            return new CrashScan { MinidumpNote = "The crash records could not be read: " + ex.Message };
        }
    }

    public static void Add(ReportSection s, CrashScan scan) => Build(s, scan);

    /// <summary>
    /// One crash, one finding: a bugcheck event in the Event log categories (1001, or a Kernel-Power 41 with a non-zero
    /// BugcheckCode) that a crash on the Crashes card already covers stays listed for context but drops to Info and points
    /// at the Crashes card. A 41 or 6008 without a bugcheck (power loss, hard reset, dirty shutdown) is left as it is.
    /// Returns how many rows were deferred.
    /// </summary>
    public static int CoverEvents(Dictionary<string, (List<EventItem> items, string? error)> all, CrashScan scan)
    {
        var ids = scan.Crashes.SelectMany(c => c.EventRecordIds).Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return 0;
        var n = 0;
        foreach (var (items, _) in all.Values)
            foreach (var e in items)
            {
                if (e.Log != "System" || !ids.Contains(e.RecordId)) continue;
                var bugcheck = (e.EventId == 1001 && CrashService.IsBugCheckProvider(e.Provider))
                               || (e.EventId == 41 && e.Fields.TryGetValue("BugcheckCode", out var bc) && bc.Trim() is { Length: > 0 } code && code != "0");
                if (!bugcheck) continue;
                e.Severity = "Info";
                if (!e.Summary.StartsWith(CoveredPrefix, StringComparison.Ordinal)) e.Summary = CoveredPrefix + e.Summary;
                n++;
            }
        return n;
    }

    public const string CoveredPrefix = "See Crashes for the cause · ";

    internal static InfoCard Build(ReportSection s, CrashScan scan)
    {
        var crashes = scan.Crashes;
        var recent = crashes.Count(CrashService.IsRecent);
        var card = s.AddCard(CardTitle, crashes.Count == 0
            ? "No crashes found"
            : $"{crashes.Count} crash(es) · {recent} in the last {CrashService.RecentDays} days" + (crashes.Any(c => c.Status == RowStatus.Critical) ? " · repeating" : ""));

        // "None" is only shown in green when the dumps themselves could be read too.
        card.Add("Crashes found", crashes.Count == 0 ? (scan.Elevated ? "None" : "None in the records a standard user can read") : crashes.Count.ToString(),
            crashes.Count == 0 && scan.Elevated ? RowStatus.Good : RowStatus.None);
        if (crashes.Count > 0)
        {
            var latest = crashes[0];
            card.Add("Latest", Fmt.DateTime(latest.Time) + " · " + BugCheckTable.Title(latest.Code));
            var top = crashes.Where(c => c.CauseModule.Length > 0).GroupBy(c => c.CauseModule, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).FirstOrDefault();
            if (top is not null) card.Add("Most often named", $"{top.Key} ({top.Count()} of {crashes.Count})");
        }
        card.Add("Minidumps", scan.MinidumpNote, scan.Elevated ? RowStatus.None : RowStatus.Info);
        card.Add("MEMORY.DMP", scan.MemoryDumpNote);
        card.Add("Event log", scan.EventNote);
        card.Add("Error reports", scan.WerNote);

        if (crashes.Count > 0)
        {
            var t = new InfoTable("Bugcheck", "Time", "Probably caused by", "How sure", "Source") { ColumnWeights = new[] { 2.4, 1.1, 2.2, 1.2, 1.4 } };
            foreach (var c in crashes)
                t.Add(c, c.Status,
                    BugCheckTable.Title(c.Code), Fmt.DateTime(c.Time), CauseText(c), CrashItem.ConfidenceText(c.Confidence), c.SourcesText);
            card.Table = t;
        }

        card.Note = (crashes.Count == 0
                        ? scan.Elevated
                            ? "No blue screen is recorded in the dumps, the System log or Windows Error Reporting. "
                            : "No blue screen is recorded in the System log or Windows Error Reporting. "
                        : "The probable cause is worked out from the dump without debugging symbols: the driver the dump names, or the one whose code holds the address the crash reports. Treat it as the place to start. ")
                    + (scan.Elevated ? "" : "Reading the dumps themselves needs administrator rights; without them only the code and the parameters are known. ")
                    + (crashes.Count > 0 ? "Double-click a crash for its parameters, the driver's version and device, and Find a newer driver." : "");
        return card;
    }

    /// <summary>"nvlddmkm.sys (NVIDIA Corporation)", "Hardware (WHEA)", or "Not known".</summary>
    public static string CauseText(CrashItem c)
    {
        if (c.Confidence == CauseConfidence.Hardware) return "Hardware error reported by the PC";
        if (c.Confidence == CauseConfidence.Manual) return "Started on purpose";
        if (c.CauseModule.Length == 0) return "Not known";
        var who = c.Driver is { } d ? (d.DeviceName.Length > 0 ? d.DeviceName : d.Company) : "";
        return who.Length > 0 ? $"{c.CauseModule} ({who})" : c.CauseModule;
    }
}
