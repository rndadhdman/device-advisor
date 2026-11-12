using System.IO;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;

namespace DeviceAdvisor.ViewModels;

/// <summary>Blades for "Changes since last scan": one change, and the Scan history blade (compare, turn off, delete).</summary>
public static partial class BladeFactory
{
    // ------------------------------------------------------------------ one change
    private static BladeViewModel DriftChangeBlade(MainViewModel owner, DriftChange dc)
    {
        var cat = DriftService.CategoryOf(dc.Category);
        var b = new BladeViewModel(owner, ScanHistory.SectionKey, dc.Name)
        {
            TypeKey = "drift",
            Subtitle = Fmt.Join(cat?.Kind, "· " + dc.KindText.ToLowerInvariant() + " since " + Fmt.DateTime(dc.BaselineAt)),
            Status = dc.Severity,
            StatusText = dc.KindText
        };
        b.AddSection("Change")
            .AddAlways("Change", dc.Kind switch
            {
                DriftKind.Added => "New since the earlier scan",
                DriftKind.Removed => "Gone since the earlier scan",
                _ => "Changed since the earlier scan"
            }, dc.Severity)
            .Add("Before", dc.Before)
            .Add("After", dc.After)
            .Add("Details", dc.Detail)
            .AddAlways("Compared with", "The scan of " + Fmt.DateTime(dc.BaselineAt))
            .AddAlways("Matched by", MatchedBy(dc.Category))
            .Add("Assessment", Assessment(dc), dc.Severity);
        if (cat is not null) b.AddSection("Why it matters").Text = cat.Why;

        var live = owner.Profile is { } p ? DriftService.FindLive(p, dc) : null;
        if (live is { } found)
        {
            var title = owner.Profile?[found.sectionKey]?.Title ?? found.sectionKey;
            var key = EntityKey(found.row.Tag);
            b.Add(new BladeAction("Open in " + title, "", () =>
            {
                owner.NavigateTo(found.sectionKey);
                if (key.Length > 0) owner.OpenEntity(found.sectionKey, key);
                return Task.CompletedTask;
            }, isPrimary: true));
        }
        else if (dc.Kind == DriftKind.Removed)
        {
            b.AddSection("Where it went").Text = "It is no longer on this PC, so there is nothing to open. The earlier scan's report is kept in the scan history folder.";
        }
        b.Add(Copy(b, "Copy details", () => string.Join("\r\n",
            new[] { ("Item", dc.Name), ("Change", dc.KindText), ("Before", dc.Before), ("After", dc.After), ("Details", dc.Detail), ("Compared with", Fmt.DateTime(dc.BaselineAt)) }
                .Where(x => x.Item2.Length > 0).Select(x => x.Item1 + ": " + x.Item2))));
        b.Add(new BladeAction("Scan history", ScanHistory.Glyph, () =>
        {
            owner.ShowBlade(ScanHistoryBlade(owner));
            return Task.CompletedTask;
        }));
        return b;
    }

    /// <summary>Why a new root or port is a warning or only information, in words.</summary>
    internal static string? Assessment(DriftChange dc) => (dc.Category, dc.Kind, dc.Severity) switch
    {
        ("certs", DriftKind.Added, RowStatus.Info) => "Added by Windows' automatic root update; in the Microsoft Trusted Root Program.",
        ("certs", DriftKind.Added, _) => dc.Detail.Contains("membership unknown")
            ? "The Microsoft Trusted Root Program list could not be read, so this new root could not be confirmed as a member."
            : "The Certificates page flags this root: " + dc.Detail[(dc.Detail.LastIndexOf(" · ", StringComparison.Ordinal) is var i and >= 0 ? i + 3 : 0)..] + ".",
        ("listeners", DriftKind.Added, RowStatus.Info) => "Bound to loopback only: only programs on this PC can connect to it.",
        ("listeners", DriftKind.Added, _) => "Bound to all addresses or a network address, so other devices can connect when the firewall allows it.",
        ("listeners", DriftKind.Changed, RowStatus.Warning) => "Windows Firewall now lets the network reach this port.",
        ("defender-local" or "defender-policy", DriftKind.Added, _) =>
            (dc.Severity == RowStatus.Critical ? "A new exclusion the Persistence page rates Critical. " : "A new exclusion. ") +
            "An exclusion that appears out of nowhere is the classic sign of malware making Defender look away. Find out who added it; Open in Persistence shows the exclusion's own blade.",
        ("asr", DriftKind.Changed, RowStatus.Warning) => "This rule no longer blocks anything. Find out who changed it; malware with administrator rights turns these off.",
        _ => null
    };

    private static string MatchedBy(string category) => category switch
    {
        "admins" => "Member name in the Administrators group",
        "certs" => "Thumbprint",
        "persistence-wmi" => "Namespace, filter and consumer",
        "persistence-tasks" => "Task path",
        "persistence-hooks" => "Registry location and value name",
        "defender-local" or "defender-policy" => "Exclusion type, value (variables, quotes, slashes and case normalized) and source (local or policy)",
        "asr" => "Rule GUID",
        "listeners" => "Protocol, port and program (ports 49152 and up grouped per program)",
        "startup" => "Location and entry name",
        "software" => "Name and publisher",
        "services" => "Service name (per-user suffix left out)",
        _ => category
    };

    // ------------------------------------------------------------------ the history itself
    /// <summary>The saved scans, which one the page is compared with, and the switches: compare, turn off, delete.</summary>
    public static BladeViewModel ScanHistoryBlade(MainViewModel owner)
    {
        var entries = ScanHistory.List();
        var current = ScanHistory.CurrentScanId;
        var baseline = ScanHistory.BaselineId;
        var enabled = ScanHistory.Enabled;
        var folder = ScanHistory.Folder;
        var b = new BladeViewModel(owner, ScanHistory.SectionKey, "Scan history")
        {
            TypeKey = "scanhistory",
            Glyph = ScanHistory.Glyph,
            Breadcrumb = ScanHistory.SectionTitle + "  ›  Scan history",
            Subtitle = $"{entries.Count} saved scan(s) · {Fmt.Bytes(entries.Sum(e => e.Bytes))}",
            Status = enabled ? RowStatus.Good : RowStatus.None,
            StatusText = enabled ? "On" : "Off"
        };
        b.AddSection("What this is").Text =
            "Every completed scan, in the window or with --export, is saved here and the next one is compared with it. " +
            $"The {ScanHistory.Keep} newest scans are kept, within {Fmt.Bytes(ScanHistory.MaxBytes, 0)}. Each scan is its JSON report " +
            "(the export format, gzip-compressed) and a small snapshot of what is compared. Product keys are saved as their last five characters only.";
        b.AddSection("Settings")
            .AddAlways("History", enabled ? "On" : "Off", enabled ? RowStatus.Good : RowStatus.Info)
            .AddAlways("Folder", folder)
            .AddAlways("Keeps", $"The {ScanHistory.Keep} newest scans, within {Fmt.Bytes(ScanHistory.MaxBytes, 0)}");

        string LabelOf(string? id) => entries.FirstOrDefault(e => e.Id == id)?.Label ?? "";
        b.AddSection("This page")
            .AddAlways("This scan", current is null ? "Not saved" : LabelOf(current))
            .AddAlways("Compared with", baseline is null ? "Nothing" : LabelOf(baseline) is { Length: > 0 } l ? l : "A scan that has since been deleted");

        var older = entries.Where(e => e.Id != current).ToList();
        var labels = new List<string>();
        var byLabel = new Dictionary<string, ScanHistoryEntry>(StringComparer.Ordinal);
        foreach (var e in older)
        {
            var label = e.Label + (e.ComputerName.Length > 0 && !e.ComputerName.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ? " · " + e.ComputerName : "");
            if (!byLabel.TryAdd(label, e)) continue;
            labels.Add(label);
        }
        if (labels.Count > 0)
        {
            var selected = byLabel.FirstOrDefault(kv => kv.Value.Id == baseline).Key ?? labels[0];
            b.Add(new BladeChoice("Compare with", labels, selected, async label =>
            {
                if (!byLabel.TryGetValue(label, out var e)) return;
                if (!ScanHistory.CompareWith(e.Id))
                {
                    owner.Blade?.SetMessage("That scan could not be read. It may have been deleted.", RowStatus.Critical);
                    return;
                }
                await owner.RefreshSectionAsync(ScanHistory.SectionKey, keepBlade: false);
                owner.NavigateTo(ScanHistory.SectionKey);
                owner.ShowBlade(ScanHistoryBlade(owner));
                owner.Blade?.SetMessage("Changes since last scan now compares this scan with the one of " + Fmt.DateTime(e.GeneratedAt) + ".", RowStatus.Good);
            }, "Compare"));
        }
        else
        {
            b.AddSection("Compare with").Text = "There is no other saved scan to compare with yet. Scan again later (Refresh) and the two can be compared.";
        }

        if (entries.Count > 0)
        {
            var list = b.AddSection("Saved scans");
            foreach (var e in entries)
                list.AddAlways(e.GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss"), Fmt.Join(e.Elevated ? "Administrator" : "Standard user",
                    $"· {e.ItemCount:N0} items", "· " + Fmt.Bytes(e.Bytes),
                    e.ComputerName.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ? "" : "· " + e.ComputerName,
                    e.Id == current ? "· this scan" : e.Id == baseline ? "· compared with" : ""));
        }

        b.Add(new BladeAction(enabled ? "Turn history off" : "Turn history on", "", () =>
        {
            var on = !ScanHistory.Enabled;
            var error = ScanHistory.SetEnabled(on);
            owner.ShowBlade(ScanHistoryBlade(owner));
            owner.Blade?.SetMessage(error is not null
                ? "Scan history is " + (on ? "on" : "off") + " for this session only; the setting could not be saved: " + error
                : on ? "Scan history is on: the next scan is saved and compared with the last one."
                    : "Scan history is off: later scans are not saved or compared. The saved scans stay until you delete them.",
                error is null ? RowStatus.Good : RowStatus.Warning);
            return Task.CompletedTask;
        }, isPrimary: !enabled));
        b.Add(new BladeAction("Delete all saved scans", "", async () =>
        {
            var (scans, bytes, error) = await Task.Run(ScanHistory.DeleteAll);
            await owner.RefreshSectionAsync(ScanHistory.SectionKey, keepBlade: false);
            owner.ShowBlade(ScanHistoryBlade(owner));
            owner.Blade?.SetMessage(error is null ? $"Deleted {scans} saved scan(s), {Fmt.Bytes(bytes)}." : $"Deleted {scans} saved scan(s), but not everything: {error}",
                error is null ? RowStatus.Good : RowStatus.Warning);
        }, isDestructive: true,
            confirm: $"Delete all {entries.Count} saved scan(s)?\n\nThe files in {folder} are deleted permanently. Changes since last scan has nothing to compare with until the next scan.",
            disabledReason: entries.Count == 0 ? "There are no saved scans." : null));
        b.Add(OpenFolder("Open history folder", "", folder, disabledReason: Directory.Exists(folder) ? null : "Nothing has been saved yet."));
        return b;
    }
}
