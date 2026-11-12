using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Collectors;

namespace DeviceAdvisor.Services;

/// <summary>
/// Scan-to-scan comparison. A profile is reduced to a <see cref="DriftSnapshot"/>: one <see cref="DriftItem"/> per thing
/// worth watching, keyed by an identity read from the entity behind the row (never a PID, a timestamp or the row's
/// position). Two snapshots are then compared category by category, and only in categories both scans could read, so a
/// collector that failed once does not show its whole list as removed. Snapshots are stored beside each saved report,
/// which is what lets an old scan be compared with a new one exactly the way the live scan is.
/// </summary>
public static class DriftService
{
    public const string SnapshotSchema = "deviceadvisor.snapshot/1";

    /// <summary>A comparison category: which card its changes go in, which page holds the live item, and why it matters.</summary>
    public sealed record Category(string Key, string Card, string SectionKey, string Kind, string Why);

    /// <summary>In the order the cards appear: the security-relevant ones first.</summary>
    public static readonly Category[] Categories =
    {
        new("admins", "Local administrators", "users", "Administrator",
            "Members of the local Administrators group have full control of this PC. A new one you cannot account for is the first thing to check after a compromise."),
        new("certs", "Trusted root certificates", "certs", "Root certificate",
            "A trusted root lets whoever holds its private key impersonate any website or sign code this PC will trust. Windows' automatic root update adds Microsoft Trusted Root Program members on its own; those are information. A new root outside the program, with a private key on this PC, or known to be bad is a warning: security products, corporate proxies and developer tools add those, and so does adware."),
        new("persistence-wmi", "Persistence", "persistence", "WMI subscription",
            "A permanent WMI subscription runs its consumer whenever its query fires, with no file in any startup folder: a classic way to survive a reboot."),
        new("persistence-tasks", "Persistence", "persistence", "Scheduled task",
            "A scheduled task outside the Microsoft folder that runs a script host, lives in a user-writable folder or hides its arguments is how a lot of malware comes back after a reboot."),
        new("persistence-hooks", "Persistence", "persistence", "Registry hook",
            "Winlogon, AppInit_DLLs, Image File Execution Options and the LSA packages run code at sign-in or inside every process. Anything other than the Windows default needs an explanation."),
        new("defender-local", "Defender exclusions", "persistence", "Local exclusion",
            "Defender does not scan what is excluded. An exclusion that appears without anyone adding it is the classic sign of malware making room for itself: find out who added it before anything else. Local exclusions are only visible to administrators, so they are compared only when both scans ran as administrator."),
        new("defender-policy", "Defender exclusions", "persistence", "Policy exclusion",
            "Defender does not scan what is excluded. An exclusion set by Group Policy or Intune should be one its owner can explain; a new one nobody can is the classic sign of malware or a compromised management account."),
        new("asr", "Attack surface reduction", "persistence", "ASR rule",
            "Attack surface reduction rules block behavior malware relies on. A rule moved from Block or Warn to Audit, Off or Not configured no longer stops anything, which is something malware with administrator rights does on its way in."),
        new("listeners", "Listening ports", "listeners", "Listening port",
            "A new port bound to any address or a network address is a new way into this PC when the firewall lets the network reach it; one bound only to loopback (127.0.0.1, ::1) is reachable from this PC alone. Ports in the dynamic range (49152 and up) are grouped per program, because Windows hands them out afresh at every start."),
        new("startup", "Startup programs", "startup", "Startup program",
            "Programs in the Run keys and startup folders start at every sign-in. Installers add them, and so does malware."),
        new("software", "Software", "software", "Application",
            "Applications are matched by name and publisher, so an upgrade shows as a changed version rather than one removed and one added."),
        new("services", "Services", "services", "Service",
            "Services run in the background, often as SYSTEM. Per-user services (name_1a2b3c) are matched without their session suffix.")
    };

    public static Category? CategoryOf(string key) => Categories.FirstOrDefault(c => c.Key == key);

    private const int DynamicPortStart = 49152;

    /// <summary>A listener's value when every socket is bound to 127.0.0.0/8 or ::1: only this PC can reach it.</summary>
    public const string LoopbackOnly = "Loopback only (this PC)";
    private static readonly Regex PerUserSuffix = new(@"_[0-9a-f]{4,8}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ------------------------------------------------------------------ snapshot from a profile
    /// <summary>Reduces a profile to what is compared. The "changes" section itself is ignored.</summary>
    public static DriftSnapshot Snapshot(SystemProfile p)
    {
        var snap = new DriftSnapshot { GeneratedAt = p.GeneratedAt, ComputerName = p.ComputerName, Elevated = p.IsElevated };
        // Cleaned here rather than only when stored, so a live snapshot and a saved one compare equal.
        var secrets = ScanHistory.SecretsIn(p);
        foreach (var c in Categories)
        {
            try
            {
                var items = Extract(p, c.Key);
                if (items is null) continue;
                snap.Categories.Add(c.Key);
                snap.Items.AddRange(Merge(items.Select(x => x.item)).Select(i => Clean(i, secrets)));
            }
            catch (Exception ex)
            {
                Log.Warn("history", $"Could not read {c.Key} for the scan comparison: {ex.Message}");
            }
        }
        return snap;
    }

    /// <summary>
    /// The items of one category with the table row each came from, or null when the profile does not cover the
    /// category (the section is missing or failed, or the card that lists it could not be read).
    /// </summary>
    internal static List<(DriftItem item, TableRow? row)>? Extract(SystemProfile p, string category) => category switch
    {
        "admins" => Admins(p),
        "certs" => Certs(p),
        "persistence-wmi" => WmiCovered(p) ? Rows<WmiSubscriptionItem>(p, "persistence", PersistenceCollector.WmiCardTitle, w => Item("persistence-wmi",
            "wmi|" + w.Namespace + "|" + w.FilterName + "|" + w.ConsumerName, w.FilterName + " → " + w.ConsumerName, w.ConsumerPayload,
            "WMI subscription · " + w.ConsumerType.Replace("EventConsumer", "") + (w.IsKnownGood ? " · Windows default" : ""), !w.IsKnownGood)) : null,
        "persistence-tasks" => Rows<ScheduledTaskItem>(p, "persistence", PersistenceCollector.TasksCardTitle, t => Item("persistence-tasks",
            "task|" + t.Path, t.Path.Length > 0 ? t.Path : t.Name, (t.Action + " " + t.Arguments).Trim(),
            "Scheduled task" + (t.RunAs.Length > 0 ? " · runs as " + t.RunAs : ""), true)),
        "persistence-hooks" => Rows<PersistenceService.AutorunHook>(p, "persistence", PersistenceCollector.HooksCardTitle, h => Item("persistence-hooks",
            "hook|" + h.Location + "|" + h.Name, h.Location + " › " + h.Name, h.Value.Length == 0 ? "(empty)" : h.Value,
            "Registry hook · Windows default: " + (h.Expected.Length > 0 ? h.Expected : "(empty)"), !h.IsDefault)),
        "listeners" => Listeners(p),
        "defender-local" => DefenderExclusions(p, policy: false),
        "defender-policy" => DefenderExclusions(p, policy: true),
        "asr" => DefenderReadable(p, out _, out _, out var asr) && asr
            ? Rows<AsrRuleItem>(p, "persistence", DefenderExclusionCards.AsrCardTitle, r => Item("asr", r.Id, r.Name, r.ModeText,
                r.SourceText.Length > 0 ? "Set by " + r.SourceText : "Default", false))
            : null,
        "startup" => Rows<StartupItem>(p, "startup", "Startup programs", s => Item("startup", s.Location + "|" + s.Name, s.Name,
            s.Command + (s.Enabled ? "" : " (disabled)"), StartupCollector.FriendlyLocation(s.Location) + (s.User.Length > 0 ? " · " + s.User : ""), false), allowNoTable: true),
        "software" => Rows<SoftwareItem>(p, "software", "Installed applications", a => Item("software", a.Name.Trim() + "|" + a.Publisher.Trim(), a.Name,
            a.Version, Fmt.Join(a.Publisher, a.Source.Length > 0 ? "· " + a.Source : ""), false)),
        "services" => Rows<ServiceItem>(p, "services", "All services", s => Item("services", PerUserSuffix.Replace(s.Name, ""),
            PerUserSuffix.Replace(s.DisplayName.Length > 0 ? s.DisplayName : s.Name, ""), s.PathName,
            Fmt.Join(s.StartMode, s.StartName.Length > 0 ? "· " + s.StartName : ""), false)),
        _ => null
    };

    private static DriftItem Item(string category, string id, string name, string value, string detail, bool flag) => new()
    {
        Category = category,
        Id = NormalizeId(id),
        Name = name.Trim(),
        Value = (value ?? "").Trim(),
        Detail = (detail ?? "").Trim(),
        Flag = flag
    };

    private static DriftItem Clean(DriftItem i, IReadOnlyCollection<string> secrets) => new()
    {
        Category = i.Category,
        Id = ScanHistory.Sanitize(i.Id, secrets),
        Name = ScanHistory.Sanitize(i.Name, secrets),
        Value = ScanHistory.Sanitize(i.Value, secrets),
        Detail = ScanHistory.Sanitize(i.Detail, secrets),
        Flag = i.Flag
    };

    /// <summary>Identities compare case-insensitively and ignore stray whitespace.</summary>
    internal static string NormalizeId(string id) => Regex.Replace(id.Trim(), @"\s+", " ").ToLowerInvariant();

    private static ReportSection? Usable(SystemProfile p, string key) => p[key] is { Error: null } s ? s : null;

    private static List<(DriftItem, TableRow?)>? Rows<T>(SystemProfile p, string sectionKey, string cardTitle, Func<T, DriftItem> map, bool allowNoTable = false)
    {
        if (Usable(p, sectionKey) is not { } section) return null;
        var card = section.Cards.FirstOrDefault(c => c.Title == cardTitle);
        if (card is null) return null;
        var list = new List<(DriftItem, TableRow?)>();
        if (card.Table is null) return allowNoTable || card.Rows.Count > 0 ? list : null;
        foreach (var row in card.Table.Rows)
            if (row.Tag is T t) list.Add((map(t), row));
        return list;
    }

    private static bool WmiCovered(SystemProfile p) =>
        Usable(p, "persistence")?.Cards.FirstOrDefault(c => c.Title == PersistenceCollector.WmiCardTitle) is { } card &&
        !card.Rows.Any(r => r.Label == "Error");

    /// <summary>
    /// Trusted roots by thumbprint. The flag reuses the Certificates page's own verdict (<see cref="CertificateItem.Flag"/>):
    /// outside the Microsoft Trusted Root Program, a private key on this device, or a known-bad root. When the page
    /// could not read the program list, membership is unknown, so every root is flagged rather than assumed safe.
    /// </summary>
    private static List<(DriftItem, TableRow?)>? Certs(SystemProfile p)
    {
        var programKnown = Usable(p, "certs")?.Cards.FirstOrDefault(c => c.Title == "Summary")?.Rows
            .FirstOrDefault(r => r.Label == "Microsoft Trusted Root Program list") is not { } row || !row.Value.StartsWith("Not available", StringComparison.Ordinal);
        return Rows<CertificateItem>(p, "certs", "Trusted root certification authorities", c =>
        {
            var suspect = c.Flag.StartsWith("Not in") || c.Flag.StartsWith("Known") || c.Flag.StartsWith("Root CA with");
            var detail = CertificateService.StoreLabel(c.Store) + " (" + c.StoreLocation + ") · " +
                         (suspect ? c.Flag : programKnown ? "In the Microsoft Trusted Root Program" : "Program membership unknown (the list could not be read)");
            return Item("certs", c.Thumbprint.ToUpperInvariant(), c.Subject, "", detail, suspect || !programKnown);
        });
    }

    /// <summary>
    /// Which Defender lists a scan could read, from the exclusions card the Persistence page shows: local exclusions
    /// only when Windows did not hide them (administrators only) and the local sources answered; policy exclusions when
    /// Group Policy and Intune / MDM both answered; ASR rules when Defender's own settings answered and policy did.
    /// </summary>
    private static bool DefenderReadable(SystemProfile p, out bool local, out bool policy, out bool asr)
    {
        local = policy = asr = false;
        var card = Usable(p, "persistence")?.Cards.FirstOrDefault(c => c.Title == DefenderExclusionCards.ExclusionsCardTitle);
        if (card is null) return false;
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in (card.Rows.FirstOrDefault(r => r.Label == "Read from")?.Value ?? "").Split(" · ", StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = part.LastIndexOf(": ", StringComparison.Ordinal);
            if (colon > 0) states[part[..colon]] = part[(colon + 2)..];
        }
        bool Answered(string source) => states.TryGetValue(source, out var s) && s is "read" or "not set";
        var hidden = card.Rows.Any(r => r.Label == "Local exclusions");
        local = !hidden && (Answered(DefenderExclusionService.SourceWmi) || Answered(DefenderExclusionService.SourceLocalRegistry));
        policy = Answered(DefenderExclusionService.SourceGroupPolicy) && Answered(DefenderExclusionService.SourceMdm);
        asr = policy && states.TryGetValue(DefenderExclusionService.SourceWmi, out var wmi) && wmi != "failed";
        return true;
    }

    /// <summary>
    /// Defender exclusions by type, normalized value (the service's own normalization: variables, quotes, slashes, case)
    /// and source: an entry any policy sets is a policy exclusion, one set only on this device is local. The flag marks
    /// a Critical risk on the Persistence page, which makes a new one a Critical change.
    /// </summary>
    private static List<(DriftItem, TableRow?)>? DefenderExclusions(SystemProfile p, bool policy)
    {
        if (!DefenderReadable(p, out var local, out var policyRead, out _) || !(policy ? policyRead : local)) return null;
        var rows = Rows<DefenderExclusionItem>(p, "persistence", DefenderExclusionCards.ExclusionsCardTitle, e => Item(policy ? "defender-policy" : "defender-local",
            e.Kind + "|" + (e.Kind == DefenderExclusionKind.Extension ? DefenderExclusionService.ExtensionOf(e.Value) : DefenderExclusionService.Normalize(e.Value)) + "|" + (e.IsPolicy ? "policy" : "local"),
            e.KindText + ": " + e.Value, "", $"{e.SourceText} · risk {e.RiskText}" + (e.Reason.Length > 0 ? ": " + e.Reason : ""), e.Risk == RowStatus.Critical), allowNoTable: true);
        return rows?.Where(x => x.Item2?.Tag is DefenderExclusionItem e && e.IsPolicy == policy).ToList();
    }

    /// <summary>Members of the Administrators group, from the "Local groups with members" table the Users page shows.</summary>
    private static List<(DriftItem, TableRow?)>? Admins(SystemProfile p)
    {
        if (Usable(p, "users") is not { } users) return null;
        var groups = users.Cards.FirstOrDefault(c => c.Title == "Local groups with members")?.Table;
        if (groups is null) return null;
        var accounts = users.Cards.FirstOrDefault(c => c.Title == "Local accounts")?.Table?.Rows
            .Where(r => r.Tag is UserItem).ToList() ?? new List<TableRow>();
        var admins = groups.Rows.FirstOrDefault(r => r.Cells.Length > 1 && r.Cells[0].Equals("Administrators", StringComparison.OrdinalIgnoreCase));
        var list = new List<(DriftItem, TableRow?)>();
        if (admins is null) return list;
        foreach (var member in admins.Cells[1].Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var row = accounts.FirstOrDefault(r => ((UserItem)r.Tag!).Name.Equals(member, StringComparison.OrdinalIgnoreCase));
            var user = row?.Tag as UserItem;
            var detail = user is not null ? "Local account" + (user.FullName.Length > 0 ? " · " + user.FullName : "")
                : member.Contains('\\') ? "Domain, Entra ID or built-in account or group" : "Local account or group";
            list.Add((Item("admins", member, member, user is null ? "" : user.Disabled ? "Disabled" : "Enabled", detail, false), row));
        }
        return list;
    }

    /// <summary>
    /// One item per protocol, port and program. A program's sockets in the dynamic range are one item, because their
    /// numbers change at every start; IPv4 and IPv6 sockets on the same port are one item too.
    /// </summary>
    private static List<(DriftItem, TableRow?)>? Listeners(SystemProfile p)
    {
        if (Usable(p, "listeners") is not { } section) return null;
        var cards = section.Cards.Where(c => c.Title is ListenersCollector.TcpCardTitle or ListenersCollector.UdpCardTitle).ToList();
        if (cards.Count == 0) return null;
        var rows = cards.Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows).Where(r => r.Tag is ListenerItem).ToList();
        var list = new List<(DriftItem, TableRow?)>();
        foreach (var g in rows.GroupBy(r => Key((ListenerItem)r.Tag!), StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var items = g.Select(r => (ListenerItem)r.Tag!).ToList();
            var first = items[0];
            var dynamic = first.Port >= DynamicPortStart;
            var process = Process(first);
            var reachable = items.Any(l => l.ExposedToNetwork);
            var addresses = string.Join(", ", items.Select(l => ListenerService.AddressText(l.LocalAddress)).Distinct().OrderBy(a => a, StringComparer.Ordinal));
            var detail = Fmt.Join(dynamic ? "Ports " + string.Join(", ", items.Select(l => l.Port).Distinct().OrderBy(x => x)) + " ·" : first.WellKnown.Length > 0 ? first.WellKnown + " ·" : "",
                "bound to " + addresses, first.ServiceNames.Length > 0 ? "· " + first.ServiceNames : "");
            var name = dynamic ? $"{first.Protocol} dynamic ports · {process}" : $"{first.Protocol} {first.Port} · {process}";
            var loopback = items.All(l => IsLoopback(l.LocalAddress));
            var value = loopback ? LoopbackOnly : reachable ? "Reachable from the network" : "Not reachable from the network";
            list.Add((Item("listeners", g.Key, name, value, detail, reachable), g.First()));
        }
        return list;

        static bool IsLoopback(string address) =>
            System.Net.IPAddress.TryParse(address.Split('%')[0], out var ip) && System.Net.IPAddress.IsLoopback(ip);

        static string Process(ListenerItem l) => l.ProcessName.Length > 0 ? l.ProcessName : "(unknown)";
        static string Key(ListenerItem l) => l.Protocol + "|" + (l.Port >= DynamicPortStart ? "dynamic" : l.Port.ToString()) + "|" + Process(l);
    }

    /// <summary>Two rows with one identity (the same application in two registry views) become one item; their values are combined.</summary>
    private static IEnumerable<DriftItem> Merge(IEnumerable<DriftItem> items) =>
        items.GroupBy(i => i.Id, StringComparer.Ordinal).Select(g => g.Count() == 1 ? g.First() : new DriftItem
        {
            Category = g.First().Category,
            Id = g.Key,
            Name = g.First().Name,
            Value = string.Join(", ", g.Select(i => i.Value).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal)),
            Detail = g.First().Detail,
            Flag = g.Any(i => i.Flag)
        });

    /// <summary>The live table row behind a change, so its blade can open the item on its own page.</summary>
    public static (string sectionKey, TableRow row)? FindLive(SystemProfile p, DriftChange change)
    {
        if (change.Kind == DriftKind.Removed || CategoryOf(change.Category) is not { } cat) return null;
        try
        {
            var secrets = ScanHistory.SecretsIn(p);
            var match = Extract(p, change.Category)?.FirstOrDefault(x => ScanHistory.Sanitize(x.item.Id, secrets) == change.Id);
            return match is { row: { } row } ? (cat.SectionKey, row) : null;
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ comparison
    /// <summary>What changed from <paramref name="baseline"/> to <paramref name="current"/>, in the categories both cover.</summary>
    public static DriftReport Diff(DriftSnapshot baseline, DriftSnapshot current)
    {
        var report = new DriftReport { Baseline = baseline, Current = current };
        foreach (var cat in Categories)
        {
            var inBefore = baseline.Categories.Contains(cat.Key);
            var inAfter = current.Categories.Contains(cat.Key);
            if (!inBefore && !inAfter) continue;
            if (!inBefore || !inAfter)
            {
                report.NotCompared.Add(cat.Key);
                continue;
            }
            report.Compared.Add(cat.Key);
            var before = ById(baseline, cat.Key);
            var after = ById(current, cat.Key);
            foreach (var (id, a) in after)
            {
                if (!before.TryGetValue(id, out var b))
                    report.Changes.Add(Change(cat.Key, DriftKind.Added, null, a, baseline.GeneratedAt));
                else if (!string.Equals(a.Value, b.Value, StringComparison.Ordinal))
                    report.Changes.Add(Change(cat.Key, DriftKind.Changed, b, a, baseline.GeneratedAt));
            }
            foreach (var (id, b) in before)
                if (!after.ContainsKey(id))
                    report.Changes.Add(Change(cat.Key, DriftKind.Removed, b, null, baseline.GeneratedAt));
        }
        return report;
    }

    private static Dictionary<string, DriftItem> ById(DriftSnapshot s, string category) =>
        s.Items.Where(i => i.Category == category).GroupBy(i => i.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    private static DriftChange Change(string category, DriftKind kind, DriftItem? before, DriftItem? after, DateTime baselineAt) => new()
    {
        Category = category,
        Id = (after ?? before)!.Id,
        Kind = kind,
        Name = (after ?? before)!.Name,
        Before = before?.Value ?? "",
        After = after?.Value ?? "",
        Detail = (after ?? before)!.Detail,
        Severity = Severity(category, kind, before, after),
        BaselineAt = baselineAt
    };

    /// <summary>
    /// Security-relevant additions are warnings, so they reach Findings: a new administrator, a new root the Certificates
    /// page would flag (outside the Microsoft program, a private key here, known bad), a new persistence entry, a new
    /// port bound beyond loopback, a new startup program, an administrator account enabled again, a port that became
    /// reachable, a hook moved away from its default. A new root that is a program member (Windows' automatic root
    /// update), a loopback-only port, new software and every removal are information.
    /// </summary>
    internal static RowStatus Severity(string category, DriftKind kind, DriftItem? before, DriftItem? after)
    {
        if (kind == DriftKind.Removed) return RowStatus.Info;
        var added = kind == DriftKind.Added;
        return category switch
        {
            "admins" => added || after?.Value == "Enabled" ? RowStatus.Warning : RowStatus.Info,
            "certs" => added && after?.Flag == true ? RowStatus.Warning : RowStatus.Info,
            "persistence-wmi" or "persistence-tasks" or "persistence-hooks" => after?.Flag == true ? RowStatus.Warning : RowStatus.Info,
            "defender-local" or "defender-policy" => !added ? RowStatus.Info : after?.Flag == true ? RowStatus.Critical : RowStatus.Warning,
            "asr" => kind == DriftKind.Changed && before?.Value is "Block" or "Warn" && after?.Value is "Audit" or "Off" or "Not configured" ? RowStatus.Warning : RowStatus.Info,
            "listeners" => (added && after?.Value != LoopbackOnly) || (after?.Flag == true && before?.Flag != true) ? RowStatus.Warning : RowStatus.Info,
            "startup" => added ? RowStatus.Warning : RowStatus.Info,
            _ => RowStatus.Info
        };
    }

    // ------------------------------------------------------------------ the report section
    /// <summary>
    /// "Changes since last scan": a summary line, then one card per category that changed. With no report it carries
    /// <paramref name="status"/> instead (first scan, history off, nothing to compare with).
    /// </summary>
    public static ReportSection BuildSection(DriftReport? report, string? status, string historyLine)
    {
        var s = new ReportSection(ScanHistory.SectionKey, ScanHistory.SectionTitle, ScanHistory.Glyph,
            "What changed since an earlier scan of this PC: software, local administrators, listening ports, startup programs, persistence, Defender exclusions and ASR rules, trusted root certificates and services");
        var summary = s.AddCard(SummaryCardTitle);
        summary.Note = "Double-click a change for its details and to open the item on its own page. Scan history compares with an older scan, turns history off or deletes it.";

        if (report is null)
        {
            s.Summary = ShortStatus(status);
            summary.Subtitle = s.Summary;
            summary.Add("Status", status ?? "There is no earlier scan to compare with.", RowStatus.Info);
            summary.Add("Saved scans", historyLine);
            return s;
        }

        var b = report.Baseline;
        var when = Fmt.DateTime(b.GeneratedAt);
        var counts = CountsText(report);
        summary.Subtitle = "Compared with the scan of " + when + ": " + (report.Changes.Count == 0 ? "nothing changed" : counts);
        summary.Add("Compared with", "The scan of " + when + (b.Elevated ? ", run as administrator" : ", run as a standard user") +
                                     (b.ComputerName.Length > 0 && !b.ComputerName.Equals(report.Current.ComputerName, StringComparison.OrdinalIgnoreCase) ? " on " + b.ComputerName : ""));
        summary.Add("Changes", report.Changes.Count == 0 ? "Nothing changed" : counts, report.Changes.Count == 0 ? RowStatus.Good : RowStatus.None);
        var review = report.Changes.Count(c => c.Severity is RowStatus.Warning or RowStatus.Critical);
        if (review > 0) summary.Add("To review", $"{review} security-relevant change(s), also listed in Findings");
        summary.Add("Compared", CardNames(report.Compared));
        if (report.NotCompared.Count > 0)
            summary.Add("Left out", string.Join(", ", report.NotCompared.Select(Label)) + ": one of the two scans could not read " +
                                    (report.NotCompared.Count == 1 ? "it" : "them") + ", so nothing there is shown as new or removed", RowStatus.Info);
        if (b.Elevated && !report.Current.Elevated)
            summary.Add("Rights", "The earlier scan ran as administrator and this one did not, so things only an administrator can see may show as removed.", RowStatus.Info);
        else if (!b.Elevated && report.Current.Elevated)
            summary.Add("Rights", "This scan ran as administrator and the earlier one did not, so things only an administrator can see may show as new.", RowStatus.Info);
        summary.Add("Saved scans", historyLine);

        foreach (var group in Categories.GroupBy(c => c.Card))
        {
            var keys = group.Select(c => c.Key).ToHashSet();
            var changes = report.Changes.Where(c => keys.Contains(c.Category))
                .OrderBy(c => c.Kind switch { DriftKind.Added => 0, DriftKind.Changed => 1, _ => 2 })
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (changes.Count == 0) continue;
            var t = new InfoTable("Item", "Change", "Before", "After", "Details") { ColumnWeights = new[] { 2.2, 0.8, 1.8, 1.8, 2.2 } };
            foreach (var c in changes)
                t.Add(c, c.Severity, c.Name, c.KindText, c.Before, c.After, Fmt.Join(group.Count() > 1 ? CategoryOf(c.Category)!.Kind + " ·" : "", c.Detail));
            var card = s.AddCard(group.Key, CountsText(changes));
            card.Table = t;
            card.Note = string.Join(" ", group.Select(c => c.Why).Distinct());
        }

        s.Summary = report.Changes.Count == 0 ? "No changes since " + Fmt.Date(b.GeneratedAt) : counts.Replace(", ", " · ");
        return s;
    }

    public const string SummaryCardTitle = "Summary";

    /// <summary>"3 new, 1 removed, 2 changed", leaving out the kinds there are none of.</summary>
    internal static string CountsText(DriftReport r) => CountsText(r.Changes);

    internal static string CountsText(IReadOnlyCollection<DriftChange> changes)
    {
        var parts = new List<string>();
        var added = changes.Count(c => c.Kind == DriftKind.Added);
        var removed = changes.Count(c => c.Kind == DriftKind.Removed);
        var changed = changes.Count(c => c.Kind == DriftKind.Changed);
        if (added > 0) parts.Add(added + " new");
        if (removed > 0) parts.Add(removed + " removed");
        if (changed > 0) parts.Add(changed + " changed");
        return parts.Count == 0 ? "no changes" : string.Join(", ", parts);
    }

    /// <summary>A category's name on its own, where several share a card.</summary>
    internal static string Label(string key) => key switch
    {
        "persistence-wmi" => "WMI subscriptions",
        "persistence-tasks" => "planted scheduled tasks",
        "persistence-hooks" => "registry autorun hooks",
        "defender-local" => "local Defender exclusions (administrators only)",
        "defender-policy" => "Defender exclusions set by policy",
        "asr" => "attack surface reduction rules",
        _ => CategoryOf(key)?.Card ?? key
    };

    private static string CardNames(IEnumerable<string> keys) =>
        string.Join(", ", keys.Select(k => CategoryOf(k)?.Card ?? k).Distinct());

    private static string ShortStatus(string? status) => status switch
    {
        null => "Nothing to compare with",
        var x when x.StartsWith("This is the first", StringComparison.Ordinal) => "First saved scan",
        var x when x.StartsWith("Scan history is off", StringComparison.Ordinal) => "Scan history is off",
        _ => "Nothing to compare with"
    };

    // ------------------------------------------------------------------ snapshot file
    /// <summary>Writes a snapshot as JSON (schema deviceadvisor.snapshot/1). Every string goes through <paramref name="clean"/>.</summary>
    public static void WriteSnapshot(DriftSnapshot s, string reportFile, Stream stream, Func<string, string> clean)
    {
        using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        w.WriteStartObject();
        w.WriteString("schema", SnapshotSchema);
        w.WriteString("generatedAt", new DateTimeOffset(s.GeneratedAt));
        w.WriteString("computerName", clean(s.ComputerName));
        w.WriteBoolean("elevated", s.Elevated);
        w.WriteString("report", reportFile);
        w.WriteNumber("itemCount", s.Items.Count);
        w.WriteStartArray("categories");
        foreach (var c in s.Categories) w.WriteStringValue(c);
        w.WriteEndArray();
        w.WriteStartArray("items");
        foreach (var i in s.Items)
        {
            w.WriteStartObject();
            w.WriteString("c", i.Category);
            w.WriteString("id", clean(i.Id));
            w.WriteString("name", clean(i.Name));
            if (i.Value.Length > 0) w.WriteString("value", clean(i.Value));
            if (i.Detail.Length > 0) w.WriteString("detail", clean(i.Detail));
            if (i.Flag) w.WriteBoolean("flag", true);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
        w.Flush();
    }

    /// <summary>Reads a snapshot written by <see cref="WriteSnapshot"/>; null when it is not one.</summary>
    public static DriftSnapshot? ReadSnapshot(Stream stream)
    {
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (!root.TryGetProperty("schema", out var schema) || schema.GetString() != SnapshotSchema) return null;
        var snap = new DriftSnapshot
        {
            GeneratedAt = root.TryGetProperty("generatedAt", out var g) && g.TryGetDateTimeOffset(out var at) ? at.LocalDateTime : default,
            ComputerName = Str(root, "computerName"),
            Elevated = root.TryGetProperty("elevated", out var e) && e.ValueKind == JsonValueKind.True
        };
        if (root.TryGetProperty("categories", out var cats))
            foreach (var c in cats.EnumerateArray())
                if (c.GetString() is { Length: > 0 } key) snap.Categories.Add(key);
        if (root.TryGetProperty("items", out var items))
            foreach (var i in items.EnumerateArray())
                snap.Items.Add(new DriftItem
                {
                    Category = Str(i, "c"),
                    Id = Str(i, "id"),
                    Name = Str(i, "name"),
                    Value = Str(i, "value"),
                    Detail = Str(i, "detail"),
                    Flag = i.TryGetProperty("flag", out var f) && f.ValueKind == JsonValueKind.True
                });
        return snap;

        static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }
}
