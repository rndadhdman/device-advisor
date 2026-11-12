using System.IO;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.ViewModels.Apps;

namespace DeviceAdvisor.ViewModels;

/// <summary>The Registry Health finding blade: the key, the value, why it is listed, what it pointed at, and the actions.</summary>
public static partial class BladeFactory
{
    internal static BladeViewModel RegistryFindingBlade(MainViewModel owner, RegistryHealthPageViewModel page, RegistryFinding f)
    {
        var info = RegistryHealthService.InfoFor(f.Category);
        var elevated = owner.IsElevated;
        var blocked = RegistryHealthService.BlockedReason(f, elevated);
        var b = new BladeViewModel(owner, "", f.Name)
        {
            TypeKey = "regfinding",
            Subtitle = info.Name + " · " + f.HiveShort + (f.Wow64 ? " (32-bit view)" : ""),
            Status = f.Safety == RegistrySafety.Security ? RowStatus.Critical : f.TargetState == TargetState.DriveUnavailable ? RowStatus.Info : RowStatus.Warning,
            StatusText = RegistryHealthPageViewModel.StatusText(f, elevated)
        };

        b.Group("Why it is listed", "", expanded: true);
        b.AddSection().Text = f.Why;
        var details = b.AddSection("Details");
        details.AddAlways("Category", info.Name)
            .AddAlways("Safety", f.Safety switch
            {
                RegistrySafety.Safe => "Safe set — ticked after a scan",
                RegistrySafety.Security => "Security — never changed here",
                _ => "Expert — never ticked for you"
            }, f.Safety == RegistrySafety.Safe ? RowStatus.Good : RowStatus.Warning)
            .AddAlways("Key", f.FullKey)
            .AddAlways("View", f.Wow64 ? "32-bit (WOW6432Node)" : "64-bit")
            .Add("Value", f.ValueNames.Count > 0 ? f.ValueText : null)
            .Add("Data", f.Evidence.Length > 0 && !f.EvidenceIsName ? f.Evidence : null)
            .Add("Points at", f.Target.Length > 0 ? f.Target : null)
            .Add("What is there", f.TargetState switch
            {
                TargetState.Missing => "Nothing: the file is not there",
                TargetState.DriveUnavailable => "Unknown: the drive is not available",
                TargetState.NotAPath => null,
                _ => f.TargetState.ToString()
            }, f.TargetState == TargetState.Missing ? RowStatus.Warning : RowStatus.Info)
            .Add("Note", f.Note.Length > 0 ? f.Note : null, f.TargetState == TargetState.DriveUnavailable ? RowStatus.Info : RowStatus.Warning)
            .Add("Result", f.Outcome.Length > 0 ? f.Outcome : null, f.Outcome == "Fixed" ? RowStatus.Good : RowStatus.Info);
        foreach (var (label, value) in f.Details) details.AddAlways(label, value);

        var fixGroup = b.Group("What a fix does", "");
        fixGroup.Summary = info.FixText;
        b.AddSection().Text = info.Description + "\n\n" + info.FixText + " The key is exported to a .reg file in the Restore Center first, " +
                              "and the entry is read again just before it changes; if it no longer matches the scan, it is left alone.";
        if (f.Safety == RegistrySafety.Expert) b.AddSection("False-positive risk").Text = RegistryHealthService.ExpertRisk;
        b.AddSection("Why this is not about speed").Text = RegistryHealthService.Framing;

        b.Group("Actions", "", expanded: true);
        if (f.Safety == RegistrySafety.Security)
        {
            b.Add(new BladeAction("Open the Persistence page", "", () =>
            {
                owner.NavigateTo("persistence");
                return Task.CompletedTask;
            }, isPrimary: true));
        }
        else
        {
            b.Add(new BladeAction("Fix this entry", "", () => page.FixAsync(new[] { f }, b), isPrimary: true, isDestructive: true,
                confirm: $"Fix this entry?\n\n{f.Why}\n\n{info.FixText} The key is exported to the Restore Center first." +
                         (f.Safety == RegistrySafety.Expert ? "\n\n" + RegistryHealthService.ExpertRisk : ""),
                disabledReason: blocked ?? (f.Outcome.Length > 0 ? f.Outcome : null)));
        }
        b.Add(new BladeAction("Open in Registry Editor", "", () =>
        {
            var r = PersistenceService.OpenInRegedit(new PersistenceService.AutorunHook("", "", "", "", true, "", f.Hive, f.KeyPath, "", null, false));
            if (!r.Ok) b.SetMessage(r);
            return Task.CompletedTask;
        }));
        b.Add(Copy(b, "Copy", f.Describe));
        b.Add(new BladeAction("Never flag this entry", "", () =>
        {
            page.Exclude(f.ShortKey);
            b.SetMessage(f.ShortKey + " was added to the exclusions list in Settings and will not be listed again.", RowStatus.Good);
            return Task.CompletedTask;
        }));
        var folder = f.Target.Length > 3 ? Path.GetDirectoryName(f.Target) : null;
        if (folder is not null && f.TargetState == TargetState.Missing && Directory.Exists(folder))
            b.Add(OpenFolder("Open the folder it pointed into", "", folder));
        b.EndGroup();
        return b;
    }
}
