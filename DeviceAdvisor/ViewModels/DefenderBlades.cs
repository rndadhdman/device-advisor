using System.IO;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;

namespace DeviceAdvisor.ViewModels;

/// <summary>
/// The blades for a Defender exclusion (or controlled folder access allowed app) and an ASR rule. Read-only on
/// purpose: they explain and point at Windows Security, and offer nothing that changes Defender's configuration.
/// </summary>
public static partial class BladeFactory
{
    internal static string DefenderEntityKey(object tag) => tag switch
    {
        DefenderExclusionItem e => "defexcl|" + e.Kind + "|" + e.Value,
        AsrRuleItem r => "asr|" + r.Id,
        _ => ""
    };

    internal static BladeViewModel DefenderBlade(MainViewModel owner, object tag) => tag switch
    {
        AsrRuleItem r => AsrRuleBlade(owner, r),
        DefenderExclusionItem e => DefenderExclusionBlade(owner, e),
        _ => throw new ArgumentException("Not a Defender entity", nameof(tag))
    };

    private static string ExclusionMeaning(DefenderExclusionKind kind) => kind switch
    {
        DefenderExclusionKind.Path => "Defender does not scan files in this folder (and its subfolders), or this file, either when they are opened or during scheduled scans.",
        DefenderExclusionKind.Extension => "Defender does not scan files with this extension anywhere on the device.",
        DefenderExclusionKind.Process => "Defender does not scan files that this program opens. The program itself is still scanned, but whatever it reads or writes is not, so excluding a script host lets any script it runs go unchecked.",
        DefenderExclusionKind.IpAddress => "Network protection does not inspect traffic to or from this address.",
        DefenderExclusionKind.AsrOnlyPath => "Attack surface reduction rules ignore this path. The antivirus still scans it.",
        DefenderExclusionKind.ControlledFolderApp => "This program may change files in folders protected by controlled folder access (Documents, Pictures and the rest), which is what ransomware tries to do.",
        _ => ""
    };

    private static BladeViewModel DefenderExclusionBlade(MainViewModel owner, DefenderExclusionItem e)
    {
        var b = new BladeViewModel(owner, "persistence", e.Value) { Subtitle = e.KindText + " · " + e.SourceText, TypeKey = "defender-exclusion" };
        b.Status = e.Risk;
        b.StatusText = e.RiskText;
        b.Group("Details", "", expanded: true).Summary = e.KindText + " · " + e.RiskText;
        b.AddSection()
            .AddAlways("Type", e.KindText)
            .AddAlways(e.Kind == DefenderExclusionKind.ControlledFolderApp ? "Program" : "Exclusion", e.Value)
            .Add("Resolves to", e.ResolvedPath.Length > 0 && !string.Equals(e.ResolvedPath, e.Value, StringComparison.OrdinalIgnoreCase) ? e.ResolvedPath : null)
            .Add("Exists", e.Exists is null ? null : e.Exists.Value ? "Yes" : "No", e.Exists == false ? RowStatus.Warning : RowStatus.None)
            .Add("Signature", e.Signature)
            .AddAlways("Source", e.SourceText)
            .AddAlways("Risk", e.RiskText, e.Risk);
        b.AddSection("Why").Text = e.Reason + (e.OtherReasons.Count > 0 ? "\n\nAlso: " + string.Join(" ", e.OtherReasons) : "");
        b.AddSection("What it means").Text = ExclusionMeaning(e.Kind) + "\n\n" + (e.IsPolicy
            ? "This entry comes from policy (Group Policy or Intune). It has to be removed in that policy; changing it on this device would be undone at the next policy refresh."
            : "This entry was added on this device: by a person in Windows Security, by a script (Set-MpPreference / Add-MpPreference) or by an installer. If nobody here remembers adding it, treat it as suspicious.") +
            " Device Advisor only reads Defender's settings and never changes them.";

        b.Group("Actions", "", expanded: true);
        var folder = ExistingFolder(e);
        if (folder is not null) b.Add(OpenFolder("Open folder", "", folder));
        b.Add(Open("Open Windows Security", "", "windowsdefender:"));
        b.Add(Copy(b, "Copy details", () => string.Join(Environment.NewLine, new[]
        {
            "Type: " + e.KindText, "Value: " + e.Value, e.ResolvedPath.Length > 0 ? "Resolves to: " + e.ResolvedPath : "",
            e.Exists is null ? "" : "Exists: " + (e.Exists.Value ? "Yes" : "No"), e.Signature.Length > 0 ? "Signature: " + e.Signature : "",
            "Source: " + e.SourceText, "Risk: " + e.RiskText, "Why: " + e.Reason
        }.Where(x => x.Length > 0))));
        b.EndGroup();
        return b;
    }

    /// <summary>The folder to show for an exclusion whose path exists: the folder itself, or the folder a file sits in.</summary>
    internal static string? ExistingFolder(DefenderExclusionItem e)
    {
        if (e.Exists != true || e.ResolvedPath.Length == 0) return null;
        if (e.Kind is DefenderExclusionKind.Extension or DefenderExclusionKind.IpAddress) return null;
        try
        {
            if (Directory.Exists(e.ResolvedPath)) return e.ResolvedPath;
            if (File.Exists(e.ResolvedPath)) return e.ResolvedPath; // OpenFolder selects the file in its folder
        }
        catch { }
        return null;
    }

    private static BladeViewModel AsrRuleBlade(MainViewModel owner, AsrRuleItem r)
    {
        var b = new BladeViewModel(owner, "persistence", r.Name) { Subtitle = "Attack surface reduction · " + r.ModeText, TypeKey = "asr-rule" };
        b.Status = r.Status == RowStatus.None ? RowStatus.Info : r.Status;
        b.StatusText = r.Status == RowStatus.Warning ? "Off locally" : r.ModeText;
        b.Group("Details", "", expanded: true).Summary = r.ModeText + (r.SourceText.Length > 0 ? " · " + r.SourceText : "");
        b.AddSection()
            .AddAlways("Rule", r.Name)
            .AddAlways("GUID", r.Id)
            .AddAlways("Mode in force", r.ModeText, r.Status == RowStatus.Warning ? RowStatus.Warning : RowStatus.None)
            .Add("Set by", r.SourceText)
            .AddAlways("Local setting", r.LocalMode is null ? "Not set" : DefenderModelText.Mode(r.LocalMode.Value), r.Status == RowStatus.Warning ? RowStatus.Warning : RowStatus.None)
            .AddAlways("Group Policy", r.GroupPolicyMode is null ? "Not set" : DefenderModelText.Mode(r.GroupPolicyMode.Value))
            .AddAlways("Intune / MDM", r.MdmMode is null ? "Not set" : DefenderModelText.Mode(r.MdmMode.Value));
        if (r.Note.Length > 0) b.AddSection("Note").Text = r.Note;
        b.AddSection("Modes").Text = "Block stops the behavior. Audit only records it in the event log (Microsoft-Windows-Windows Defender/Operational, event 1122). " +
                                     "Warn blocks it but lets the user click through. Off and Not configured do nothing. Device Advisor only reads this setting.";

        b.Group("Actions", "", expanded: true);
        b.Add(Open("Open Windows Security", "", "windowsdefender:"));
        b.Add(Open("ASR rules reference", "", DefenderExclusionService.AsrReferenceUrl));
        b.Add(Copy(b, "Copy details", () => $"{r.Name}{Environment.NewLine}GUID: {r.Id}{Environment.NewLine}Mode: {r.ModeText}{Environment.NewLine}Source: {(r.SourceText.Length > 0 ? r.SourceText : "Not configured")}"));
        b.EndGroup();
        return b;
    }
}
