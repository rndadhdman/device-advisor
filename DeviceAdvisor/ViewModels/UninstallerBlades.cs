using System.IO;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.ViewModels.Apps;

namespace DeviceAdvisor.ViewModels;

/// <summary>The Uninstaller's item blades: one for an application, one for a leftover.</summary>
public static partial class BladeFactory
{
    private static BladeViewModel? UninstallerRow(MainViewModel owner, UninstallerPageViewModel page, object? tag) => tag switch
    {
        UninstallTarget t => UninstallTargetBlade(owner, page, t),
        LeftoverItem l => LeftoverBlade(owner, page, l),
        _ => null
    };

    // ================================================================== an application
    internal static BladeViewModel UninstallTargetBlade(MainViewModel owner, UninstallerPageViewModel page, UninstallTarget t)
    {
        var s = t.Item;
        var b = new BladeViewModel(owner, "", s.Name)
        {
            TypeKey = "uninstalltarget",
            Subtitle = Fmt.Join(s.Publisher, s.Version.Length > 0 ? "· " + s.Version : "", s.SizeBytes > 0 ? "· " + Fmt.Bytes(s.SizeBytes) : ""),
            Status = t.Status == UninstallStatus.Ready ? (t.BlockedReason is null ? RowStatus.None : RowStatus.Info) : t.StatusKind,
            StatusText = t.Status == UninstallStatus.Ready ? (t.BlockedReason is null ? null : "Not removable here") : t.StatusText
        };

        var details = b.Group("Details", "", expanded: true);
        details.Summary = Fmt.Join(t.TypeText, s.Installed.Length > 0 ? "· installed " + s.Installed : "", s.Usage?.Cell is { Length: > 0 } c ? "· last used " + c : "");
        b.AddSection()
            .Add("Name", s.Name).Add("Version", s.Version).Add("Publisher", s.Publisher)
            .Add("Size", s.SizeBytes > 0 ? Fmt.Bytes(s.SizeBytes) : "Not reported by its entry")
            .Add("Installed", s.Installed)
            .Add("Last used", s.Usage is null ? null : s.Usage.State switch
            {
                UsageState.Used => Fmt.DateTime(s.Usage.LastUsed) + (s.Usage.IdleDays is int d ? $" ({d} days ago)" : ""),
                UsageState.NotSeen => "Not seen" + (s.Usage.IdleDays is int since ? $" in at least {since} days" : ""),
                UsageState.NoPrograms => "Nothing to start (a runtime, driver or add-in)",
                _ => "Not known"
            }, UninstallerService.IsIdle(s) ? RowStatus.Info : RowStatus.None)
            .Add("Type", t.TypeText).Add("Install location", s.InstallLocation).Add("Package", s.PackageFullName)
            .Add("Uninstall entry", s.IsStoreApp ? null : s.RegistryKey);

        var how = b.Group("How it is removed", "", expanded: t.BlockedReason is not null);
        var interactive = UninstallCommands.Build(s, quiet: false, File.Exists);
        var quiet = UninstallCommands.Build(s, quiet: true, File.Exists);
        var chosen = page.Quiet ? quiet : interactive;
        how.Summary = t.BlockedReason ?? (chosen.CanRun ? (page.Quiet ? "Quiet mode" : "Interactive") + " · " + chosen.Kind : chosen.Reason ?? "");
        how.Status = t.BlockedReason is null ? RowStatus.None : RowStatus.Warning;
        b.AddSection()
            .Add("Cannot be removed here", t.BlockedReason, RowStatus.Warning)
            .AddAlways(page.Quiet ? "Will run (quiet mode)" : "Will run", chosen.Display)
            .Add("From", chosen.CanRun ? chosen.Source : null)
            .Add(page.Quiet ? "Interactive command" : "Quiet command", (page.Quiet ? interactive : quiet).Display == chosen.Display ? null : (page.Quiet ? interactive : quiet).Display)
            .Add("Registered UninstallString", s.UninstallString)
            .Add("Registered QuietUninstallString", s.QuietUninstallString);

        if (t.Status != UninstallStatus.Ready)
        {
            var result = b.Group("Last result", "", expanded: true);
            result.Summary = t.StatusText;
            result.Status = t.StatusKind;
            b.AddSection()
                .AddAlways("Result", t.StatusText, t.StatusKind)
                .Add("What happened", t.Result)
                .Add("Exit code", t.ExitCode?.ToString())
                .Add("Took", t.Took is TimeSpan took ? Fmt.Duration(took) : null)
                .Add("Finished", t.FinishedAt is DateTime f ? Fmt.DateTime(f) : null)
                .Add("Command used", t.CommandUsed);
        }

        if (t.LeftoversScanned)
        {
            var lo = b.Group("Leftovers", "", expanded: t.Leftovers.Count > 0);
            var open = t.Leftovers.Where(l => !l.Removed).ToList();
            lo.Summary = t.Leftovers.Count == 0 ? "Nothing was left behind" : $"{open.Count} waiting for review · {t.Leftovers.Count - open.Count} removed";
            var section = b.AddSection();
            foreach (var l in t.Leftovers.Take(20)) section.AddAlways(l.KindText + " · " + l.ConfidenceText, l.Path + (l.Removed ? " (removed)" : ""));
            if (t.Leftovers.Count > 20) section.AddAlways("…", $"and {t.Leftovers.Count - 20} more on the Leftovers tab");
        }

        b.Group("Actions", "", expanded: true);
        b.Add(new BladeAction("Uninstall", "", () => page.UninstallAsync(new[] { t }, b), isPrimary: true, isDestructive: true,
            disabledReason: t.Status == UninstallStatus.Removed ? "Already removed." : t.BlockedReason));
        b.Add(new BladeAction("Scan for leftovers", "", () => page.ScanLeftoversAsync(new[] { t }, b)));
        if (t.Leftovers.Any(l => !l.Removed))
            b.Add(new BladeAction("Show leftovers", "", () =>
            {
                page.SelectTabByKey("leftovers");
                owner.CloseBlade();
                return Task.CompletedTask;
            }));
        if (s.InstallLocation.Length > 0 && Directory.Exists(s.InstallLocation))
            b.Add(OpenFolder("Open install folder", "", s.InstallLocation));
        b.Add(Open("Apps & features", "", "ms-settings:appsfeatures"));
        b.EndGroup();
        return b;
    }

    // ================================================================== a leftover
    internal static BladeViewModel LeftoverBlade(MainViewModel owner, UninstallerPageViewModel page, LeftoverItem l)
    {
        var b = new BladeViewModel(owner, "", l.Name)
        {
            TypeKey = "leftover",
            Subtitle = l.KindText + " · " + l.App,
            Status = l.Removed ? RowStatus.Good : l.Confidence == LeftoverConfidence.Uncertain ? RowStatus.Info : RowStatus.None,
            StatusText = l.Removed ? "Removed" : l.ConfidenceText
        };

        b.Group("Why it is listed", "", expanded: true);
        b.AddSection().Text = l.Reason;
        b.AddSection("Details")
            .AddAlways("Kind", l.KindText)
            .AddAlways("Location", l.Path)
            .AddAlways("Left by", l.App)
            .AddAlways("Confidence", l.Confidence switch
            {
                LeftoverConfidence.Certain => "Certain — the application's own entry pointed here",
                LeftoverConfidence.Likely => "Likely — named after the application, or points into its folder",
                _ => "Check first — it could belong to something else, so it is never ticked for you"
            }, l.Confidence == LeftoverConfidence.Uncertain ? RowStatus.Info : RowStatus.None)
            .Add("Size", l.SizeBytes > 0 ? Fmt.Bytes(l.SizeBytes) : null)
            .Add(l.Kind == LeftoverKind.Shortcut ? "Target" : "Runs", l.Detail.Length > 0 ? l.Detail : null)
            .Add("Cannot be removed here", l.BlockedReason, RowStatus.Warning)
            .Add("Outcome", l.Outcome.Length > 0 ? l.Outcome : null, l.Removed ? RowStatus.Good : RowStatus.Warning);
        b.AddSection("How it is removed").Text = l.Kind switch
        {
            LeftoverKind.RegistryKey or LeftoverKind.Service => "The key is exported to a .reg file in the Restore Center first; if the export fails, it is left alone. Restoring the run merges it back.",
            LeftoverKind.ScheduledTask => "The task's definition is saved as XML in the Restore Center run, then the task is deleted.",
            _ => page.ModeFromSetting() switch
            {
                DeleteMode.Backup => "Copied to the Restore Center, then deleted.",
                DeleteMode.Permanent => "Deleted permanently (the setting in the drawer).",
                _ => "Inside your profile it goes to the Recycle Bin; outside it, it is copied to the Restore Center first. If something holds it open, send it to Force Delete."
            }
        };

        b.Group("Actions", "", expanded: true);
        b.Add(new BladeAction("Remove this leftover", "", () => page.RemoveLeftoversAsync(new[] { l }, b), isPrimary: true, isDestructive: true,
            disabledReason: l.Removed ? "Already removed." : l.BlockedReason));
        if (l.IsFileSystem && (Directory.Exists(l.Path) || File.Exists(l.Path)))
        {
            b.Add(OpenFolder("Open location", "", l.Path));
            if (!l.Removed && l.Outcome.Length > 0 && ForceDeleteService.Blocked(l.Path) is null)
                b.Add(new BladeAction("Send to Force Delete", "", () =>
                {
                    page.SendLockedToForceDelete(new[] { l.Path });
                    return Task.CompletedTask;
                }));
        }
        b.Add(Copy(b, "Copy path", () => l.Path));
        b.EndGroup();
        return b;
    }
}
