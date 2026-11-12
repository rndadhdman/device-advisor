using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Collectors;
using DeviceAdvisor.ViewModels;
using static DeviceAdvisor.Services.DefenderExclusionService;

namespace DeviceAdvisor.Services;

/// <summary>
/// Defender exclusions and ASR rules: the risk classifier on a synthetic list (every rule hit, plus variable, quoting,
/// slash and trailing-backslash variants), the ASR GUID table, the "hidden without admin" detection and the cards it
/// produces, read-only blades, and a live read. Nothing here changes Defender's configuration: the synthetic cases
/// never touch Defender, and the live part only reads.
/// </summary>
public static partial class SelfTest
{
    private static void DefenderExclusionTests(SystemProfile profile, bool elevated)
    {
        DfGuarded("Defender exclusions · classifier", DefenderClassifier);
        DfGuarded("Defender exclusions · normalizing", DefenderNormalising);
        DfGuarded("Defender exclusions · ASR table", DefenderAsrTable);
        DfGuarded("Defender exclusions · hidden without admin", DefenderHiddenDetection);
        DfGuarded("Defender exclusions · blades", DefenderSyntheticBlades);
        DfGuarded("Defender exclusions · live", () => DefenderLive(profile, elevated));
    }

    /// <summary>A file system and environment that exist only in the test, so the results are the same on every PC.</summary>
    private static ExclusionContext DefenderTestContext()
    {
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["TEMP"] = @"C:\Users\bob\AppData\Local\Temp", ["APPDATA"] = @"C:\Users\bob\AppData\Roaming",
            ["LOCALAPPDATA"] = @"C:\Users\bob\AppData\Local", ["USERPROFILE"] = @"C:\Users\bob", ["SystemDrive"] = "C:"
        };
        return new ExclusionContext
        {
            Expand = s => Regex.Replace(s, "%([^%]+)%", m => vars.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value),
            PathExists = p => !p.Contains("NotThere", StringComparison.OrdinalIgnoreCase),
            Signature = p => p.StartsWith(@"C:\Tools\", StringComparison.OrdinalIgnoreCase) ? (false, "Unsigned") : (true, "Signed: Test Publisher"),
            WindowsFolder = @"C:\Windows"
        };
    }

    private static readonly (DefenderExclusionKind Kind, string Value, DefenderSource Source, RowStatus Risk, string Rule)[] DefenderCases =
    {
        // Critical: places and programs malware uses.
        (DefenderExclusionKind.Path, @"C:\", DefenderSource.Local, RowStatus.Critical, "drive-root"),
        (DefenderExclusionKind.Path, "D:", DefenderSource.Local, RowStatus.Critical, "drive-root"),
        (DefenderExclusionKind.Path, @"C:\*", DefenderSource.Local, RowStatus.Critical, "drive-root"),
        (DefenderExclusionKind.Path, @"%SystemDrive%\", DefenderSource.Local, RowStatus.Critical, "drive-root"),
        (DefenderExclusionKind.Path, @"C:\Users", DefenderSource.Local, RowStatus.Critical, "users-root"),
        (DefenderExclusionKind.Path, @"C:\Users\bob", DefenderSource.Local, RowStatus.Critical, "profile-root"),
        (DefenderExclusionKind.Path, @"C:\Windows", DefenderSource.GroupPolicy, RowStatus.Critical, "system-folder"),
        (DefenderExclusionKind.Path, "%TEMP%", DefenderSource.Local, RowStatus.Critical, "temp"),
        (DefenderExclusionKind.Path, "%tmp%\\", DefenderSource.Local, RowStatus.Critical, "temp"),
        (DefenderExclusionKind.Path, @"C:\Windows\Temp\", DefenderSource.Local, RowStatus.Critical, "temp"),
        (DefenderExclusionKind.Path, "\"C:\\Users\\bob\\AppData\\Local\\Temp\"", DefenderSource.Local, RowStatus.Critical, "temp"),
        (DefenderExclusionKind.Path, @"C:\Users\*\AppData", DefenderSource.Mdm, RowStatus.Critical, "appdata"),
        (DefenderExclusionKind.Path, @"%APPDATA%\Foo", DefenderSource.Local, RowStatus.Critical, "appdata"),
        (DefenderExclusionKind.Path, "c:/users/bob/appdata/roaming/", DefenderSource.Local, RowStatus.Critical, "appdata"),
        (DefenderExclusionKind.Path, @"C:\Users\bob\Downloads", DefenderSource.Local, RowStatus.Critical, "downloads"),
        (DefenderExclusionKind.Path, @"C:\Users\Public\Documents", DefenderSource.Local, RowStatus.Critical, "public-profile"),
        (DefenderExclusionKind.Path, @"C:\ProgramData", DefenderSource.Local, RowStatus.Critical, "programdata-root"),
        (DefenderExclusionKind.Path, @"C:\ProgramData\", DefenderSource.Local, RowStatus.Critical, "programdata-root"),
        (DefenderExclusionKind.Path, @"C:\$Recycle.Bin", DefenderSource.Local, RowStatus.Critical, "recycle-bin"),
        (DefenderExclusionKind.Process, "powershell.exe", DefenderSource.Local, RowStatus.Critical, "script-host"),
        (DefenderExclusionKind.Process, @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", DefenderSource.GroupPolicy, RowStatus.Critical, "script-host"),
        (DefenderExclusionKind.Process, "pwsh", DefenderSource.Local, RowStatus.Critical, "script-host"),
        (DefenderExclusionKind.Process, "CMD.EXE", DefenderSource.Local, RowStatus.Critical, "script-host"),
        (DefenderExclusionKind.Process, "wscript.exe", DefenderSource.Local, RowStatus.Critical, "script-host"),
        (DefenderExclusionKind.Process, "cscript.exe", DefenderSource.Local, RowStatus.Critical, "script-host"),
        (DefenderExclusionKind.Process, "\"mshta.exe\"", DefenderSource.Local, RowStatus.Critical, "script-host"),
        (DefenderExclusionKind.Process, "rundll32.exe", DefenderSource.Local, RowStatus.Critical, "script-host"),
        (DefenderExclusionKind.Process, "regsvr32.exe", DefenderSource.Local, RowStatus.Critical, "script-host"),
        (DefenderExclusionKind.Process, @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe", DefenderSource.Local, RowStatus.Critical, "script-host"),
        (DefenderExclusionKind.Process, "installutil.exe", DefenderSource.Local, RowStatus.Critical, "script-host"),
        (DefenderExclusionKind.ControlledFolderApp, @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", DefenderSource.Local, RowStatus.Critical, "script-host"),
        (DefenderExclusionKind.Extension, ".exe", DefenderSource.Local, RowStatus.Critical, "runnable-extension"),
        (DefenderExclusionKind.Extension, "exe", DefenderSource.Local, RowStatus.Critical, "runnable-extension"),
        (DefenderExclusionKind.Extension, "*.DLL", DefenderSource.Local, RowStatus.Critical, "runnable-extension"),
        (DefenderExclusionKind.Extension, ".ps1", DefenderSource.Local, RowStatus.Critical, "runnable-extension"),
        (DefenderExclusionKind.Extension, "js", DefenderSource.Local, RowStatus.Critical, "runnable-extension"),
        (DefenderExclusionKind.Extension, "vbs", DefenderSource.Local, RowStatus.Critical, "runnable-extension"),
        (DefenderExclusionKind.Extension, ".bat", DefenderSource.Local, RowStatus.Critical, "runnable-extension"),
        (DefenderExclusionKind.Extension, ".cmd", DefenderSource.Local, RowStatus.Critical, "runnable-extension"),
        (DefenderExclusionKind.Extension, "scr", DefenderSource.Local, RowStatus.Critical, "runnable-extension"),
        (DefenderExclusionKind.Extension, ".hta", DefenderSource.Local, RowStatus.Critical, "runnable-extension"),
        // Warning: broader or less certain than it looks.
        (DefenderExclusionKind.Path, @"C:\Tools\*\bin", DefenderSource.Local, RowStatus.Warning, "wildcard"),
        (DefenderExclusionKind.Path, @"C:\NotThere\Cache", DefenderSource.Local, RowStatus.Warning, "missing"),
        (DefenderExclusionKind.Process, @"C:\Tools\agent.exe", DefenderSource.Local, RowStatus.Warning, "local-unsigned-program"),
        (DefenderExclusionKind.Process, @"C:\Users\bob\AppData\Local\App\app.exe", DefenderSource.Local, RowStatus.Warning, "local-user-writable-program"),
        (DefenderExclusionKind.Process, "agent.exe", DefenderSource.Local, RowStatus.Warning, "bare-process-name"),
        (DefenderExclusionKind.Path, @"C:\Users\bob\source\repos", DefenderSource.Local, RowStatus.Warning, "profile-subfolder"),
        (DefenderExclusionKind.Extension, "zip", DefenderSource.Local, RowStatus.Warning, "container-extension"),
        (DefenderExclusionKind.AsrOnlyPath, @"C:\Users\bob\AppData", DefenderSource.Local, RowStatus.Warning, "appdata"),
        (DefenderExclusionKind.ControlledFolderApp, @"C:\Users\bob\AppData\Local\x.exe", DefenderSource.GroupPolicy, RowStatus.Warning, "cfa-user-writable"),
        // Info: everything else.
        (DefenderExclusionKind.Process, @"C:\Tools\agent.exe", DefenderSource.GroupPolicy, RowStatus.Info, "policy-program"),
        (DefenderExclusionKind.Process, @"C:\Users\bob\AppData\Local\App\app.exe", DefenderSource.Mdm, RowStatus.Info, "policy-program"),
        (DefenderExclusionKind.IpAddress, "10.0.0.5", DefenderSource.Local, RowStatus.Info, "ip-address"),
        (DefenderExclusionKind.Path, @"C:\ProgramData\Vendor\Cache", DefenderSource.Local, RowStatus.Info, "programdata-subfolder"),
        (DefenderExclusionKind.Path, @"D:\Data\VMs", DefenderSource.Local, RowStatus.Info, ""),
        (DefenderExclusionKind.Path, @"D:\Builds", DefenderSource.Mdm, RowStatus.Info, ""),
        (DefenderExclusionKind.Extension, "log", DefenderSource.Local, RowStatus.Info, ""),
        (DefenderExclusionKind.Process, @"C:\Program Files\Vendor\agent.exe", DefenderSource.Local, RowStatus.Info, "")
    };

    private static void DefenderClassifier()
    {
        const string area = "Defender exclusions · classifier";
        var ctx = DefenderTestContext();
        var wrong = new List<string>();
        var hit = new HashSet<string>(StringComparer.Ordinal);
        var counts = new Dictionary<RowStatus, int>();
        foreach (var (kind, value, source, risk, rule) in DefenderCases)
        {
            var item = new DefenderExclusionItem { Kind = kind, Value = value, Source = source };
            Assess(item, ctx);
            // The top rule: the first one, in table order, of the highest risk that matched (OrderByDescending is stable).
            var top = item.RuleIds.Select(id => Rules.First(r => r.Id == id)).OrderByDescending(r => DefenderRank(r.Risk)).FirstOrDefault()?.Id ?? "";
            foreach (var id in item.RuleIds) hit.Add(id);
            counts[risk] = counts.GetValueOrDefault(risk) + 1;
            if (item.Risk != risk || top != rule || item.Reason.Length == 0)
                wrong.Add($"{item.KindText} '{value}' ({DefenderModelText.Source(source)}): got {item.RiskText}/{(top.Length == 0 ? "default" : top)}, expected {risk}/{(rule.Length == 0 ? "default" : rule)}");
        }
        DfCheck(area, wrong.Count == 0, wrong.Count == 0
            ? $"{DefenderCases.Length} synthetic entries rated as expected ({counts.GetValueOrDefault(RowStatus.Critical)} critical, {counts.GetValueOrDefault(RowStatus.Warning)} warning, {counts.GetValueOrDefault(RowStatus.Info)} info), each with a reason"
            : string.Join(" | ", wrong));
        var missed = Rules.Select(r => r.Id).Where(id => !hit.Contains(id)).ToList();
        DfCheck(area, missed.Count == 0, missed.Count == 0 ? $"every one of the {Rules.Length} rules in the table is hit at least once" : "rules no case hits: " + string.Join(", ", missed));
        DfCheck(area, Rules.Select(r => r.Id).Distinct().Count() == Rules.Length && Rules.All(r => r.Reason.EndsWith('.') && r.Kinds.Length > 0),
            "rule ids are unique and every rule has a sentence for a reason and at least one kind");

        // Policy versus local for the same program, and an ASR-only exclusion capped below critical.
        var local = new DefenderExclusionItem { Kind = DefenderExclusionKind.Process, Value = @"C:\Tools\agent.exe", Source = DefenderSource.Local };
        var policy = new DefenderExclusionItem { Kind = DefenderExclusionKind.Process, Value = @"C:\Tools\agent.exe", Source = DefenderSource.GroupPolicy };
        Assess(local, ctx);
        Assess(policy, ctx);
        DfCheck(area, local.Risk == RowStatus.Warning && policy.Risk == RowStatus.Info && local.Signature == "Unsigned",
            "the same unsigned program is a warning when added locally and info when set by policy; its signature is recorded");
        var asr = new DefenderExclusionItem { Kind = DefenderExclusionKind.AsrOnlyPath, Value = "%TEMP%", Source = DefenderSource.Local };
        Assess(asr, ctx);
        DfCheck(area, asr.Risk == RowStatus.Warning && asr.Reason.StartsWith("For ASR rules only", StringComparison.Ordinal),
            "an ASR-only exclusion of Temp is a warning, not critical, and says why (the antivirus still scans it)");
        var resolved = new DefenderExclusionItem { Kind = DefenderExclusionKind.Path, Value = "%TEMP%", Source = DefenderSource.Local };
        Assess(resolved, ctx);
        DfCheck(area, resolved.ResolvedPath == @"C:\Users\bob\AppData\Local\Temp" && resolved.Exists == true,
            "%TEMP% is expanded for the existence check (C:\\Users\\bob\\AppData\\Local\\Temp) while the rating uses the canonical form");
        var wild = new DefenderExclusionItem { Kind = DefenderExclusionKind.Path, Value = @"C:\NotThere\*", Source = DefenderSource.Local };
        Assess(wild, ctx);
        DfCheck(area, wild.Exists is null && wild.RuleIds.Contains("wildcard") && !wild.RuleIds.Contains("missing"),
            "a wildcard path is not checked for existence (it cannot be), so it is a wildcard warning, not a missing one");
    }

    private static int DefenderRank(RowStatus s) => s switch { RowStatus.Critical => 3, RowStatus.Warning => 2, RowStatus.Info => 1, _ => 0 };

    private static void DefenderNormalising()
    {
        const string area = "Defender exclusions · normalizing";
        DfCheck(area, Normalize("\"C:\\Windows\\Temp\\\"") == @"c:\windows\temp" && Normalize(@"'C:\Data'") == @"c:\data",
            "double and single quotes and a trailing backslash are removed, and case is folded");
        DfCheck(area, Normalize("%temp%") == @"c:\users\*\appdata\local\temp" && Normalize("%TEMP%") == Normalize("%Tmp%") &&
                      Normalize(@"%LocalAppData%\x") == @"c:\users\*\appdata\local\x" && Normalize("%NOSUCHVAR%\\x") == @"%nosuchvar%\x",
            "environment variables map to a canonical path whatever their case; an unknown variable is left as written");
        DfCheck(area, Normalize(@"\\?\C:\Data\\x\") == @"c:\data\x" && Normalize("c:/a/b/") == @"c:\a\b" && Normalize(@"\\server\share\") == @"\\server\share",
            "a \\\\?\\ prefix, doubled and forward slashes are tidied; a UNC path keeps its leading \\\\");
        DfCheck(area, Core(@"c:\*") == "c:" && Core("*") == "" && Core(@"c:\data\*.*") == @"c:\data" && Core(@"c:\data") == @"c:\data" && Normalize(@"C:\") == "c:",
            "trailing \\* and \\*.* are dropped to find what is really covered, so C:\\ and C:\\* are both the whole drive");
        DfCheck(area, ExtensionOf("*.EXE") == "exe" && ExtensionOf(".ps1") == "ps1" && ExtensionOf("\"js\"") == "js",
            "*.exe, .exe and exe are the same extension");
        DfCheck(area, IsUserWritable(@"c:\users\bob\appdata\local\x") && IsUserWritable(@"c:\programdata\x") && IsUserWritable(@"c:\windows\temp\a") &&
                      !IsUserWritable(@"c:\program files\x") && !IsUserWritable(@"c:\windows\system32\x"),
            "user-writable: profiles, AppData, ProgramData and Temp yes; Program Files and System32 no");

        var raw = new DefenderRaw { LocalRead = true };
        raw.Entries.Add((DefenderExclusionKind.Path, @"C:\Temp", DefenderSource.Local));
        raw.Entries.Add((DefenderExclusionKind.Path, @"c:\temp\", DefenderSource.GroupPolicy));
        raw.Entries.Add((DefenderExclusionKind.Extension, "*.exe", DefenderSource.Local));
        raw.Entries.Add((DefenderExclusionKind.Extension, ".EXE", DefenderSource.Mdm));
        var snap = Build(raw, DefenderTestContext());
        DfCheck(area, snap.Exclusions.Count == 2 && snap.Exclusions.All(e => e.IsPolicy && e.Source.HasFlag(DefenderSource.Local)),
            "the same exclusion from local settings and from policy is one row with both sources (Local + Group Policy, Local + Intune / MDM)");
    }

    private static void DefenderAsrTable()
    {
        const string area = "Defender exclusions · ASR table";
        var ids = AsrRuleTable.Select(r => r.Id).ToList();
        var malformed = ids.Where(id => !Guid.TryParseExact(id, "D", out var g) || g.ToString("D") != id).ToList();
        DfCheck(area, AsrRuleTable.Length == 19 && ids.Distinct().Count() == 19 && malformed.Count == 0,
            malformed.Count == 0 ? "19 rules, every GUID unique and well-formed (lower case, 8-4-4-4-12)" : "malformed: " + string.Join(", ", malformed));
        DfCheck(area, AsrRuleTable.All(r => r.Name.Length > 10 && (r.Name.StartsWith("Block ", StringComparison.Ordinal) || r.Name.StartsWith("Use ", StringComparison.Ordinal))) &&
                      AsrRuleTable.Select(r => r.Name).Distinct().Count() == 19,
            "every rule has its documented name, and no two share one");
        DfCheck(area, AsrRuleTable.Any(r => r.Id == "e6db77e5-3df2-4cf1-b95a-636979351e5b" && r.Name == "Block persistence through WMI event subscription") &&
                      AsrRuleTable.Any(r => r.Id == "9e6c4e1f-7d60-472f-ba1a-a39ef669e4b2" && r.Name.Contains("lsass")) &&
                      AsrRuleTable.Any(r => r.Id == "c0033c00-d16d-4114-a5a0-dc9b3a7d2ceb"),
            "spot checks against the reference: WMI persistence, LSASS credential theft, copied system tools");
        DfCheck(area, ModeFromValue(0) == AsrMode.Off && ModeFromValue(1) == AsrMode.Block && ModeFromValue(2) == AsrMode.Audit &&
                      ModeFromValue(5) == AsrMode.NotConfigured && ModeFromValue(6) == AsrMode.Warn && ModeFromValue(9) == AsrMode.Unknown,
            "modes: 0 Off, 1 Block, 2 Audit, 5 Not configured, 6 Warn, anything else Unknown");
        var mdm = ParseMdmAsr("{E6DB77E5-3DF2-4CF1-B95A-636979351E5B}=1|d4f940ab-401b-4efc-aadc-ad5f3c50688a=2|garbage|x=|");
        DfCheck(area, mdm.Count == 2 && mdm["e6db77e5-3df2-4cf1-b95a-636979351e5b"] == 1 && mdm["d4f940ab-401b-4efc-aadc-ad5f3c50688a"] == 2,
            "the MDM form \"guid=mode|…\" parses, braces and case are normalized, junk entries are skipped");

        const string wmiRule = "e6db77e5-3df2-4cf1-b95a-636979351e5b", office = "d4f940ab-401b-4efc-aadc-ad5f3c50688a", lsass = "9e6c4e1f-7d60-472f-ba1a-a39ef669e4b2";
        const string unknown = "11111111-2222-3333-4444-555555555555";
        var raw = new DefenderRaw { LocalRead = true };
        raw.AsrGroupPolicy[wmiRule] = 1;
        raw.AsrLocal[wmiRule] = 0;
        raw.AsrLocal[office] = 2;
        raw.AsrMdm[lsass] = 1;
        raw.AsrLocal[lsass] = 0;
        raw.AsrGroupPolicy[lsass] = 5;
        raw.AsrMdm[unknown] = 1;
        var s = Build(raw, DefenderTestContext());
        var w = s.AsrRules.First(r => r.Id == wmiRule);
        var o = s.AsrRules.First(r => r.Id == office);
        var l = s.AsrRules.First(r => r.Id == lsass);
        var u = s.AsrRules.FirstOrDefault(r => r.Id == unknown);
        DfCheck(area, w.Mode == AsrMode.Block && w.Source == DefenderSource.GroupPolicy && w.Status == RowStatus.Warning && w.Note.Contains("turns it off"),
            "Group Policy Block with the local setting Off: Block from Group Policy, flagged as a warning");
        DfCheck(area, l.Mode == AsrMode.Block && l.Source == DefenderSource.Mdm && l.Status == RowStatus.Warning,
            "Group Policy 'not configured' falls through to Intune's Block; the local Off is flagged");
        DfCheck(area, o.Mode == AsrMode.Audit && o.Source == DefenderSource.Local && o.Status == RowStatus.Info,
            "a rule set locally to Audit is info, with Local as its source");
        DfCheck(area, u is { IsKnown: false, Status: RowStatus.Info } && u.Name == "Unknown rule",
            "a GUID that is not in the table is kept as an unknown rule, not dropped");
        DfCheck(area, s.AsrRules.Count == 20 && s.AsrRules.Count(r => r.Mode == AsrMode.NotConfigured && r.Status == RowStatus.None) == 16,
            "every documented rule is listed, configured or not (16 not configured, with no status)");
        DfCheck(area, AsrSummary(s) == "2 of 19 rules in Block mode, 1 in Audit", "summary: \"" + AsrSummary(s) + "\" (the unknown rule is not counted)");
    }

    private static void DefenderHiddenDetection()
    {
        const string area = "Defender exclusions · hidden without admin";
        DfCheck(area, IsHiddenMarker(new[] { "N/A: Must be an administrator to view exclusions" }) && !IsHiddenMarker(new[] { @"C:\Temp" }) &&
                      !IsHiddenMarker(null) && !IsHiddenMarker(Array.Empty<string>()),
            "WMI's \"N/A: Must be an administrator to view exclusions\" is recognized; a real list, an empty one and none are not");
        DfCheck(area, ReadErrorState(new SecurityException()) == DefenderReadState.Hidden && ReadErrorState(new UnauthorizedAccessException()) == DefenderReadState.Hidden &&
                      ReadErrorState(new IOException()) == DefenderReadState.Failed,
            "an ACL-protected key (SecurityException, access denied) is hidden; any other error is a failure");

        // Hidden, nothing from policy: the page must not say "none".
        var hidden = new DefenderRaw { LocalHidden = true, CfaAppsHidden = true };
        hidden.Sources.Add(new DefenderSourceRead(SourceWmi, DefenderReadState.Hidden, "marker"));
        var (s1, card1, summary1) = DefenderCardsFor(Build(hidden, DefenderTestContext()));
        DfCheck(area, s1.ExclusionsHidden && card1.Rows.Any(r => r.Value == DefenderExclusionCards.HiddenText && r.Status == RowStatus.Info) &&
                      !card1.Rows.Any(r => r.Value == DefenderExclusionCards.NoneText) && summary1.StartsWith("Hidden", StringComparison.Ordinal),
            "hidden and no policy entries: the card says hidden (Info) and suggests running as administrator, never \"no exclusions\"; summary: \"" + summary1 + "\"");

        // Hidden locally, one exclusion from policy still readable.
        var partial = new DefenderRaw { LocalHidden = true };
        partial.Entries.Add((DefenderExclusionKind.Path, @"D:\Builds", DefenderSource.GroupPolicy));
        var (s2, card2, summary2) = DefenderCardsFor(Build(partial, DefenderTestContext()));
        DfCheck(area, s2.ExclusionsHidden && card2.Table?.Rows.Count == 1 && card2.Rows.Any(r => r.Value == DefenderExclusionCards.HiddenText) && summary2.Contains("hidden"),
            "hidden locally with a policy exclusion: the policy row is listed and the card still says the local list is hidden; summary: \"" + summary2 + "\"");

        // Readable (elevated) and empty: now "none" is the truth.
        var empty = new DefenderRaw { LocalRead = true };
        var (s3, card3, summary3) = DefenderCardsFor(Build(empty, DefenderTestContext()));
        DfCheck(area, !s3.ExclusionsHidden && card3.Rows.Any(r => r.Value == DefenderExclusionCards.NoneText && r.Status == RowStatus.Good) && summary3 == "None",
            "read and empty: \"No exclusions are set.\" (only when the list was actually read)");

        // Both: WMI hidden but the registry read (an administrator with an odd ACL) counts as read.
        var mixed = new DefenderRaw { LocalHidden = true, LocalRead = true };
        DfCheck(area, !Build(mixed, DefenderTestContext()).ExclusionsHidden, "if any local source returned the real list, the list is not reported as hidden");

        var cfa = Build(hidden, DefenderTestContext());
        var section = new ReportSection("persistence", "Persistence", "", "");
        DefenderExclusionCards.AddTo(section, cfa);
        var cfaCard = section.Cards.First(c => c.Title == DefenderExclusionCards.CfaCardTitle);
        DfCheck(area, cfaCard.Rows.Any(r => r.Label == "Allowed apps" && r.Value.StartsWith("Hidden", StringComparison.Ordinal) && r.Status == RowStatus.Info),
            "controlled folder access: hidden allowed apps are reported as hidden, not as none");

        var role = new DefenderRaw { DefenderWmiAvailable = true, RunningMode = "Passive Mode" };
        role.Antivirus.Add(("Windows Defender", false));
        role.Antivirus.Add(("Contoso AV", true));
        var passive = Build(role, DefenderTestContext());
        var none = new DefenderRaw();
        none.Antivirus.Add(("Contoso AV", true));
        var off = Build(none, DefenderTestContext());
        var normal = Build(new DefenderRaw { DefenderWmiAvailable = true, RunningMode = "Normal" }, DefenderTestContext());
        DfCheck(area, passive.Role == DefenderRole.Passive && passive.OtherAntivirus.SequenceEqual(new[] { "Contoso AV" }) && passive.RoleNote.Contains("passive mode") &&
                      off.Role == DefenderRole.NotRunning && off.RoleNote.Contains("not running") && normal.Role == DefenderRole.Active,
            "Defender's role: passive mode with a third-party antivirus, not running (no Defender WMI), and active (\"Normal\") each explained");
    }

    private static (DefenderSnapshot snap, InfoCard card, string summary) DefenderCardsFor(DefenderSnapshot snap)
    {
        var section = new ReportSection("persistence", "Persistence", "", "");
        section.AddCard("Summary");
        DefenderExclusionCards.AddTo(section, snap);
        var card = section.Cards.First(c => c.Title == DefenderExclusionCards.ExclusionsCardTitle);
        var summary = section.Cards.First(c => c.Title == "Summary").Rows.First(r => r.Label == "Defender exclusions").Value;
        return (snap, card, summary);
    }

    /// <summary>Blades for the synthetic list: the expected actions, nothing that removes or changes anything.</summary>
    private static void DefenderSyntheticBlades()
    {
        const string area = "Defender exclusions · blades";
        if (VmForBlades is null)
        {
            Skip(area, "no view model to build blades with");
            return;
        }
        var raw = new DefenderRaw { LocalRead = true };
        foreach (var c in DefenderCases) raw.Entries.Add((c.Kind, c.Value, c.Source));
        raw.AsrGroupPolicy["e6db77e5-3df2-4cf1-b95a-636979351e5b"] = 1;
        var section = new ReportSection("persistence", "Persistence", "\uE8F1", "");
        section.AddCard("Summary");
        var issues = DefenderExclusionCards.AddTo(section, Build(raw, DefenderTestContext()));
        int built = 0, missing = 0, writes = 0;
        var problems = new List<string>();
        foreach (var card in section.Cards.Where(c => c.Table is not null))
            foreach (var row in card.Table!.Rows)
            {
                var b = BladeFactory.FromRow(VmForBlades, section, card, row);
                built++;
                var type = row.Tag!.GetType().Name;
                var labels = b.AllActions.Select(a => a.Label).ToList();
                var (required, optional) = Expected[type];
                var lack = required.Where(r => !labels.Contains(r)).ToList();
                var extra = labels.Where(l => !required.Contains(l) && !optional.Contains(l)).ToList();
                if (lack.Count > 0 || extra.Count > 0) { missing++; problems.Add($"{type} '{b.Title}': missing {string.Join("/", lack)} extra {string.Join("/", extra)}"); }
                if (b.AllActions.Any(a => a.IsDestructive || a.Confirm is not null || Regex.IsMatch(a.Label, @"\b(Remove|Delete|Add|Set|Disable|Turn off)\b", RegexOptions.IgnoreCase))) writes++;
                if (BladeFactory.EntityKey(row.Tag).Length == 0) problems.Add(type + " has no entity key");
            }
        DfCheck(area, built > 0 && missing == 0 && problems.Count == 0, $"{built} blades built from the synthetic list, each with exactly its checklist actions" + (problems.Count > 0 ? ": " + string.Join(" | ", problems.Take(4)) : ""));
        DfCheck(area, writes == 0, "no blade offers an action that removes, adds or changes a Defender setting, or that needs confirming");
        var critical = section.Cards.First(c => c.Title == DefenderExclusionCards.ExclusionsCardTitle).Table!.Rows.Count(r => r.Status == RowStatus.Critical);
        DfCheck(area, issues > 0 && critical > 0 && section.CriticalCount >= critical,
            $"the synthetic list puts {critical} critical rows in the table, which the section counts toward its findings ({issues} warning-or-worse rows in all)");
    }

    private static void DefenderLive(SystemProfile profile, bool elevated)
    {
        const string area = "Defender exclusions · live";
        var sw = Stopwatch.StartNew();
        var raw = ReadRaw();
        var snap = Build(raw, ExclusionContext.Live);
        Info(area, $"read in {sw.ElapsedMilliseconds} ms · Defender: {snap.Role}" + (snap.RunningMode.Length > 0 ? $" ({snap.RunningMode})" : "") +
                   (snap.OtherAntivirus.Count > 0 ? " · other antivirus: " + string.Join(", ", snap.OtherAntivirus) : ""));
        Info(area, "sources: " + string.Join(" · ", snap.Sources.Select(x => $"{x.Name}: {x.State} ({x.Detail})")));
        Info(area, $"exclusions: {DefenderExclusionCards.ExclusionsSummary(snap)}" + (snap.Exclusions.Count > 0
            ? " · " + string.Join(", ", snap.Exclusions.GroupBy(e => e.KindText).Select(g => g.Count() + " " + g.Key.ToLowerInvariant()))
            : ""));
        Info(area, $"ASR: {AsrSummary(snap)} · controlled folder access: {CfaModeText(snap.CfaMode)}" +
                   (snap.CfaAppsHidden ? ", allowed apps hidden" : $", {snap.CfaAllowedApps.Count} allowed app(s)") + $", {snap.CfaProtectedFolders.Count} extra protected folder(s)");

        if (!raw.DefenderWmiAvailable)
            Skip(area, "Defender's WMI provider is not available on this device (Defender off or not installed), so the hidden-list check does not apply");
        else if (!elevated)
        {
            Info(area, "not elevated: Windows hides Defender's local exclusion list from this account, so only policy entries can be listed");
            DfCheck(area, snap.ExclusionsHidden, "the hidden list was detected as hidden (WMI marker or access denied), not reported as empty");
        }
        else DfCheck(area, !snap.ExclusionsHidden, "elevated: the local exclusion list was read");

        var section = profile["persistence"];
        if (section is null)
        {
            Fail(area, "the Persistence section is missing");
            return;
        }
        var titles = section.Cards.Select(c => c.Title).ToHashSet();
        DfCheck(area, titles.Contains(DefenderExclusionCards.ExclusionsCardTitle) && titles.Contains(DefenderExclusionCards.AsrCardTitle) && titles.Contains(DefenderExclusionCards.CfaCardTitle),
            "the Persistence page has the Defender exclusions, attack surface reduction and controlled folder access cards");
        var card = section.Cards.First(c => c.Title == DefenderExclusionCards.ExclusionsCardTitle);
        if (snap.ExclusionsHidden)
            DfCheck(area, !card.Rows.Any(r => r.Value == DefenderExclusionCards.NoneText) && card.Rows.Any(r => r.Value == DefenderExclusionCards.HiddenText),
                "the live card says the list is hidden and does not claim there are no exclusions");
        var asrCard = section.Cards.First(c => c.Title == DefenderExclusionCards.AsrCardTitle);
        DfCheck(area, asrCard.Table is not null && asrCard.Table.Rows.Count >= AsrRuleTable.Length && asrCard.Table.Rows.All(r => r.Tag is AsrRuleItem),
            $"the live ASR card lists all {AsrRuleTable.Length} documented rules ({asrCard.Subtitle})");
    }
}
