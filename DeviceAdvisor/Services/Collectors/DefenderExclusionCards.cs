using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

/// <summary>
/// The Persistence page's Defender cards: exclusions, attack surface reduction rules and controlled folder access.
/// Kept apart from <see cref="PersistenceCollector"/> so the cards can be built from a synthetic snapshot in the
/// self-test. When Windows hides the exclusion list the card says so; it never says "none" for a list it could not read.
/// </summary>
internal static class DefenderExclusionCards
{
    public const string ExclusionsCardTitle = "Defender exclusions";
    public const string AsrCardTitle = "Attack surface reduction";
    public const string CfaCardTitle = "Controlled folder access";

    public const string HiddenText = "Hidden. Windows shows Defender's exclusion list only to administrators. Restart as administrator to see it.";
    public const string NoneText = "No exclusions are set.";

    /// <summary>Adds the three cards (and two lines on the Summary card) and returns how many rows are warnings or worse.</summary>
    public static int AddTo(ReportSection s, DefenderSnapshot d)
    {
        var issues = 0;
        issues += Exclusions(s, d);
        issues += Asr(s, d);
        issues += Cfa(s, d);

        var summary = s.Cards.FirstOrDefault(c => c.Title == "Summary");
        if (summary is not null)
        {
            // Info / Good only: the table rows carry the findings, so they are not counted twice.
            var risky = d.Exclusions.Count(e => e.Risk is RowStatus.Critical or RowStatus.Warning);
            summary.Add("Defender exclusions", ExclusionsSummary(d), d.ExclusionsHidden ? RowStatus.Info : d.Exclusions.Count == 0 ? RowStatus.Good : risky == 0 ? RowStatus.Info : RowStatus.None)
                .Add("Attack surface reduction", DefenderExclusionService.AsrSummary(d), RowStatus.Info);
        }
        return issues;
    }

    public static string ExclusionsSummary(DefenderSnapshot d)
    {
        int critical = d.Exclusions.Count(e => e.Risk == RowStatus.Critical), warning = d.Exclusions.Count(e => e.Risk == RowStatus.Warning);
        var counts = d.Exclusions.Count + (critical + warning > 0 ? $" ({string.Join(", ", new[] { critical > 0 ? critical + " critical" : "", warning > 0 ? warning + " warning" : "" }.Where(x => x.Length > 0))})" : "");
        if (d.ExclusionsHidden)
            return d.Exclusions.Count == 0 ? "Hidden (run as administrator to see them)" : counts + " set by policy; local exclusions hidden (run as administrator)";
        return d.Exclusions.Count == 0 ? "None" : counts;
    }

    private static string RoleText(DefenderSnapshot d) => d.Role switch
    {
        DefenderRole.Active => "Active antivirus",
        DefenderRole.Passive => "Passive mode" + (d.OtherAntivirus.Count > 0 ? " (" + string.Join(", ", d.OtherAntivirus) + " is active)" : ""),
        DefenderRole.NotRunning => "Not running" + (d.OtherAntivirus.Count > 0 ? " (" + string.Join(", ", d.OtherAntivirus) + " is active)" : ""),
        _ => "Unknown"
    };

    private static string StateText(DefenderReadState s) => s switch
    {
        DefenderReadState.Read => "read",
        DefenderReadState.Hidden => "hidden",
        DefenderReadState.NotConfigured => "not set",
        _ => "failed"
    };

    private static int Exclusions(ReportSection s, DefenderSnapshot d)
    {
        var card = s.AddCard(ExclusionsCardTitle, d.ExclusionsHidden && d.Exclusions.Count == 0 ? "Hidden without administrator rights" : ExclusionsSummary(d));
        card.Add("Microsoft Defender", RoleText(d), d.Role == DefenderRole.Active ? RowStatus.None : RowStatus.Info);
        if (d.ExclusionsHidden) card.Add("Local exclusions", HiddenText, RowStatus.Info);
        else if (d.Exclusions.Count == 0) card.Add("Exclusions", NoneText, RowStatus.Good);
        var unreadable = d.Sources.Any(x => x.State is DefenderReadState.Hidden or DefenderReadState.Failed);
        card.Add("Read from", string.Join(" · ", d.Sources.Select(x => x.Name + ": " + StateText(x.State))), unreadable ? RowStatus.Info : RowStatus.None);

        if (d.Exclusions.Count > 0)
        {
            var t = new InfoTable("Type", "Exclusion", "Source", "Risk", "Why") { ColumnWeights = new[] { 1.0, 3.0, 1.2, 0.8, 3.4 } };
            foreach (var e in d.Exclusions.OrderByDescending(e => Rank(e.Risk)).ThenBy(e => e.Kind).ThenBy(e => e.Value, StringComparer.OrdinalIgnoreCase))
                t.Add(e, e.Risk, e.KindText, e.Value, e.SourceText, e.RiskText, e.Reason);
            card.Table = t;
        }
        var critical = d.Exclusions.Count(e => e.Risk == RowStatus.Critical);
        var warning = d.Exclusions.Count(e => e.Risk == RowStatus.Warning);
        if (critical > 0) { card.Status = RowStatus.Critical; card.StatusText = critical + " critical"; }
        else if (warning > 0) { card.Status = RowStatus.Warning; card.StatusText = warning + " to review"; }
        card.Note = "Defender does not scan what is excluded, so malware often adds its own folder or a script host here. " + d.RoleNote +
                    " Device Advisor only reads these settings: remove an exclusion in Windows Security (Virus & threat protection › Manage settings › Exclusions) or in the policy that set it.";
        return critical + warning;
    }

    private static int Asr(ReportSection s, DefenderSnapshot d)
    {
        var card = s.AddCard(AsrCardTitle, DefenderExclusionService.AsrSummary(d));
        var configured = d.AsrRules.Where(r => r.Mode != AsrMode.NotConfigured || r.LocalMode is not null || r.GroupPolicyMode is not null || r.MdmMode is not null).ToList();
        card.Add("Rules in Block mode", DefenderExclusionService.AsrSummary(d), RowStatus.Info);
        var sources = configured.Aggregate(DefenderSource.None, (acc, r) => acc | r.Source);
        card.Add("Configured by", sources == DefenderSource.None ? "Nothing: every rule is at its default (not configured)" : DefenderModelText.Source(sources));
        if (d.Role is DefenderRole.Passive or DefenderRole.NotRunning)
            card.Add("In force", "No: ASR rules only run while Microsoft Defender is the active antivirus.", RowStatus.Info);

        var t = new InfoTable("Rule", "Mode", "Source", "GUID") { ColumnWeights = new[] { 3.6, 0.9, 1.2, 2.4 } };
        foreach (var r in d.AsrRules.OrderBy(r => r.Mode == AsrMode.NotConfigured).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
            t.Add(r, r.Status, r.Name, r.ModeText, r.SourceText, r.Id);
        card.Table = t;
        var conflicts = d.AsrRules.Count(r => r.Status == RowStatus.Warning);
        if (conflicts > 0) { card.Status = RowStatus.Warning; card.StatusText = conflicts + " turned off locally"; }
        card.Note = "Attack surface reduction rules block behavior malware relies on, such as Office starting PowerShell or scripts launching downloads. " +
                    "Block stops it, Audit only logs it, Warn lets the user click through. Every rule is off unless something turns it on, so 'Not configured' is normal on a home PC.";
        return conflicts;
    }

    private static int Cfa(ReportSection s, DefenderSnapshot d)
    {
        var card = s.AddCard(CfaCardTitle, DefenderExclusionService.CfaModeText(d.CfaMode));
        card.Add("State", DefenderExclusionService.CfaModeText(d.CfaMode) + (d.CfaSource != DefenderSource.None ? " (" + DefenderModelText.Source(d.CfaSource) + ")" : ""));
        if (d.CfaAppsHidden) card.Add("Allowed apps", "Hidden. Windows shows the allowed apps only to administrators.", RowStatus.Info);
        else card.Add("Allowed apps", d.CfaAllowedApps.Count == 0 ? "None added" : d.CfaAllowedApps.Count + " added");
        card.Add("Protected folders added", d.CfaProtectedFolders.Count == 0 ? "None (Windows' default folders only)" : string.Join("; ", d.CfaProtectedFolders));
        if (d.Role is DefenderRole.Passive or DefenderRole.NotRunning)
            card.Add("In force", "No: controlled folder access only runs while Microsoft Defender is the active antivirus.", RowStatus.Info);
        if (d.CfaAllowedApps.Count > 0)
        {
            var t = new InfoTable("Program", "Source", "Risk", "Why") { ColumnWeights = new[] { 3.4, 1.2, 0.8, 3.4 } };
            foreach (var a in d.CfaAllowedApps.OrderByDescending(a => Rank(a.Risk)).ThenBy(a => a.Value, StringComparer.OrdinalIgnoreCase))
                t.Add(a, a.Risk, a.Value, a.SourceText, a.RiskText, a.Reason);
            card.Table = t;
        }
        var flagged = d.CfaAllowedApps.Count(a => a.Risk is RowStatus.Critical or RowStatus.Warning);
        if (flagged > 0) { card.Status = RowStatus.Warning; card.StatusText = flagged + " to review"; }
        card.Note = "Controlled folder access stops programs that are not trusted from changing files in Documents, Pictures and the other protected folders, which is what ransomware does. " +
                    "An allowed app in a user-writable folder can be replaced by anything the user runs.";
        return flagged;
    }

    private static int Rank(RowStatus s) => s switch { RowStatus.Critical => 3, RowStatus.Warning => 2, RowStatus.Info => 1, _ => 0 };
}
