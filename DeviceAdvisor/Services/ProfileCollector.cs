using System.Diagnostics;
using System.Globalization;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Collectors;

namespace DeviceAdvisor.Services;

public sealed record CollectProgress(int Completed, int Total, string Message);

/// <summary>Runs every collector (in parallel, bounded) and assembles the SystemProfile.</summary>
public static class ProfileCollector
{
    private sealed record Step(string Key, string Title, string Glyph, Func<SystemProfile, ReportSection> Run);

    // Segoe Fluent / MDL2 glyphs used for navigation and overview tiles.
    private static readonly Step[] Steps =
    {
        new("os", "Operating system", "\uE770", OperatingSystemCollector.Collect),
        new("device", "Device", "\uE977", DeviceCollector.Collect),
        new("cpu", "Processor", "\uE950", ProcessorCollector.Collect),
        new("memory", "Memory", "\uE964", MemoryCollector.Collect),
        new("storage", "Storage", "\uEDA2", StorageCollector.Collect),
        new("display", "Display", "\uE7F4", DisplayCollector.Collect),
        new("network", "Network", "\uE839", NetworkCollector.Collect),
        new("netscan", "Network scan", "\uE968", NetworkScanCollector.Collect),
        new("security", "Security", "\uE72E", SecurityCollector.Collect),
        new("compliance", "Compliance", "\uE9D5", ComplianceCollector.Collect),
        new("events", "Event log", "\uE7BA", EventLogCollector.Collect),
        new("listeners", "Open ports", "\uE968", ListenersCollector.Collect),
        new("certs", "Certificates", "\uEB95", CertificatesCollector.Collect),
        new("persistence", "Persistence", "\uE8F1", PersistenceCollector.Collect),
        new("extensions", "Browser extensions", "\uE774", BrowserExtensionsCollector.Collect),
        new("scanners", "Scanners", "\uE9D9", ScannersCollector.Collect),
        new("updates", "Windows Update", "\uE895", UpdatesCollector.Collect),
        new("software", "Software", "\uE71D", SoftwareCollector.Collect),
        new("users", "Users", "\uE716", UsersCollector.Collect),
        new("startup", "Startup", "\uE7E8", StartupCollector.Collect),
        new("services", "Services", "\uE90F", ServicesCollector.Collect),
        new("processes", "Processes", "\uE9D9", ProcessesCollector.Collect),
        new("tasks", "Scheduled tasks", "\uE823", ScheduledTasksCollector.Collect),
        new("devices", "Peripherals", "\uE772", DevicesCollector.Collect),
        new("printers", "Printers", "\uE749", PrintersCollector.Collect)
    };

    public static IEnumerable<(string Key, string Title, string Glyph)> SectionCatalog =>
        Steps.Select(s => (s.Key, s.Title, s.Glyph));

    public static async Task<SystemProfile> CollectAsync(IProgress<CollectProgress>? progress, CancellationToken ct)
    {
        var profile = new SystemProfile
        {
            IsElevated = Elevation.IsElevated(),
            GeneratedAt = DateTime.Now
        };

        // Fresh caches for every full scan.
        LocalGroups.Invalidate();
        UpdatesCollector.Invalidate();

        var total = Steps.Length;
        var completed = 0;
        var results = new ReportSection?[total];
        var sw = Stopwatch.StartNew();
        Log.Info("collect", $"Inventory collection started: {total} sections, " + (profile.IsElevated ? "elevated" : "not elevated"));
        progress?.Report(new CollectProgress(0, total, "Starting inventory…"));

        using var gate = new SemaphoreSlim(4);
        var tasks = Steps.Select(async (step, i) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                results[i] = await Task.Run(() => RunStep(profile, step, recollect: false), ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
                var done = Interlocked.Increment(ref completed);
                progress?.Report(new CollectProgress(done, total, done < total ? $"Collected {step.Title.ToLowerInvariant()} ({done} of {total})" : "Finalizing report…"));
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        profile.Sections.Clear();
        foreach (var r in results)
            if (r is not null) profile.Sections.Add(r);

        BuildFindings(profile);
        ScanHistory.AfterScan(profile); // saves the scan and puts "Changes since last scan" first
        profile.Duration = sw.Elapsed;
        var failed = profile.Sections.Count(s => s.Error is not null);
        Log.Info("collect", $"Inventory collected: {profile.Sections.Count} sections in {Seconds(sw)} s" +
                            (failed > 0 ? $" ({failed} failed)" : "") + $", {profile.Findings.Count} finding(s)");
        return profile;
    }

    /// <summary>Re-runs a single collector (after a management action) and swaps the section into the profile.</summary>
    public static async Task<ReportSection?> RecollectAsync(SystemProfile profile, string key)
    {
        var step = Steps.FirstOrDefault(s => s.Key == key);
        if (step is null && key == ScanHistory.SectionKey) { var changes = ScanHistory.Recompare(profile); BuildFindings(profile); return changes; }
        if (step is null) return null;

        if (key == "users") LocalGroups.Invalidate();
        if (key is "updates" or "security") UpdatesCollector.Invalidate();

        var section = await Task.Run(() => RunStep(profile, step, recollect: true)).ConfigureAwait(false);
        profile.ReplaceSection(section);
        ScanHistory.Recompare(profile); // the changes section follows what a management action just changed
        BuildFindings(profile);
        return section;
    }

    private static ReportSection RunStep(SystemProfile profile, Step step, bool recollect)
    {
        var sw = Stopwatch.StartNew();
        ReportSection section;
        try
        {
            section = step.Run(profile);
            var line = (recollect ? "Re-collected " : "Collected ") + step.Title + " in " + Seconds(sw, "0.00") + " s";
            // A full scan runs 25 collectors; the quick ones only show with verbose logging.
            if (recollect || sw.ElapsedMilliseconds >= 250) Log.Info("collect", line);
            else Log.Debug("collect", line);
        }
        catch (Exception ex)
        {
            Log.Error("collect", $"Collecting {step.Title} failed after {Seconds(sw, "0.00")} s: {ex.Message}", ex);
            section = new ReportSection(step.Key, step.Title, step.Glyph, "");
            section.Error = ex.Message;
            section.AddCard("Collection failed").Add("Error", ex.Message, RowStatus.Critical);
            section.Summary = "Collection failed";
        }
        section.Glyph = step.Glyph;
        section.Elapsed = sw.Elapsed;
        return section;
    }

    private static string Seconds(Stopwatch sw, string format = "0.0") =>
        sw.Elapsed.TotalSeconds.ToString(format, CultureInfo.InvariantCulture);

    public static void BuildFindings(SystemProfile profile)
    {
        profile.Findings.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in profile.Sections)
        {
            foreach (var card in section.Cards)
            {
                foreach (var row in card.Rows.Where(r => r.Status is RowStatus.Warning or RowStatus.Critical))
                {
                    // The same fact can surface in several sections (e.g. Secure Boot); report it once.
                    if (!seen.Add(row.Label + "|" + row.Value)) continue;
                    profile.Findings.Add(new Finding(section.Key, section.Title, row.Label, row.Value, row.Status));
                }

                if (card.Table is null) continue;
                foreach (var tr in card.Table.Rows.Where(r => r.Status is RowStatus.Warning or RowStatus.Critical))
                {
                    // Compliance lists every benchmark gap on its own page; only high-severity gaps roll up to the overview.
                    if (section.Key == "compliance" && tr.Status != RowStatus.Critical) continue;
                    var detail = tr.Tag is ComplianceControl cc
                        ? $"{cc.Actual} · expected {cc.Expected} · {cc.FrameworksText}"
                        : string.Join(" · ", tr.Cells.Skip(1).Where(c => c.Length > 0).Take(4));
                    var title = tr.Tag is ComplianceControl cc2 ? $"{cc2.Id} {cc2.Title}" : $"{card.Title}: {tr.Cells[0]}";
                    if (!seen.Add(title + "|" + detail)) continue;
                    profile.Findings.Add(new Finding(section.Key, section.Title, title, detail, tr.Status));
                }
            }
        }

        // Critical first, then by section order.
        var order = profile.Sections.Select((s, i) => (s.Key, i)).ToDictionary(x => x.Key, x => x.i);
        var sorted = profile.Findings
            .OrderBy(f => f.Severity == RowStatus.Critical ? 0 : 1)
            .ThenBy(f => order.TryGetValue(f.SectionKey, out var i) ? i : 99)
            .ToList();
        profile.Findings.Clear();
        profile.Findings.AddRange(sorted);
    }
}
