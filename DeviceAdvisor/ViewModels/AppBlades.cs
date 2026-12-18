using System.IO;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.ViewModels.Apps;

namespace DeviceAdvisor.ViewModels;

/// <summary>
/// The blades the native apps open. They live in <see cref="BladeFactory"/> so an app row behaves exactly like any
/// other row in the product: double-click to open, topic groups, actions that run as background tasks.
/// </summary>
public static partial class BladeFactory
{
    /// <summary>Builds the blade for a row of an app's results table, or null when the row carries nothing.</summary>
    public static BladeViewModel? FromAppRow(MainViewModel owner, AppPageViewModel page, SelectableRow row)
    {
        var blade = row.Tag switch
        {
            CleanRule rule when page is DiskCleanerPageViewModel cleaner => CleanRuleBlade(owner, cleaner, rule),
            CleanFile file when page is DiskCleanerPageViewModel cleaner => CleanFileBlade(owner, cleaner, file),
            SearchHit hit when page is QuickSearchPageViewModel search => SearchHitBlade(owner, search, hit),
            DupFile dup when page is DuplicateFinderPageViewModel dupes => DupFileBlade(owner, dupes, dup),
            ForceDeleteItem item when page is ForceDeletePageViewModel fd => ForceDeleteItemBlade(owner, fd, item),
            UninstallTarget or LeftoverItem when page is UninstallerPageViewModel un => UninstallerRow(owner, un, row.Tag),
            CatalogApp or InstalledPackage when page is InstallerPageViewModel installer => InstallerRow(owner, installer, row.Tag),
            DriverFinding or DriverSourceResult or DriverBackupInfo or DriverStorePackage when page is DriverFinderPageViewModel df => DriverFinderRow(owner, df, row.Tag),
            RegistryFinding finding when page is RegistryHealthPageViewModel registry => RegistryFindingBlade(owner, registry, finding),
            EmptyFolderItem folder => EmptyFolderBlade(owner, folder),
            BackupRunItem run => BackupRunBlade(owner, run),
            _ => null
        };
        if (blade is null) return null;
        blade.Glyph = page.Glyph;
        blade.Breadcrumb = "Apps  ›  " + page.Title;
        blade.EntityKey = EntityKey(row.Tag);
        blade.Entity = row.Tag;
        return blade;
    }

    // ================================================================== Disk Cleaner: a rule
    private static BladeViewModel CleanRuleBlade(MainViewModel owner, DiskCleanerPageViewModel page, CleanRule rule)
    {
        var b = new BladeViewModel(owner, "", rule.Name)
        {
            TypeKey = "cleanrule",
            Subtitle = rule.Group + " · " + rule.SafetyText + (rule.Scanned && rule.Unavailable is null ? " · " + Fmt.Bytes(rule.SizeBytes) : ""),
            Status = rule.Unavailable is not null ? RowStatus.Info : rule.SafetyStatus,
            StatusText = rule.Unavailable is not null ? "Not applicable" : rule.SafetyText
        };

        b.Group("What it is", "", expanded: true);
        var what = b.AddSection();
        what.Text = rule.Description;
        var details = b.AddSection("Details");
        details.AddAlways("Group", rule.Group)
            .AddAlways("Safety", rule.SafetyText + rule.Safety switch
            {
                CleanSafety.Recommended => " — safe to clean on any device",
                CleanSafety.Optional => " — safe, but you lose something convenient",
                _ => " — read the caution before ticking this"
            }, rule.SafetyStatus)
            .AddAlways("How it cleans", rule.MethodText)
            .AddAlways("Administrator", rule.NeedsAdmin ? "Required" : "Not required", rule.NeedsAdmin && !owner.IsElevated ? RowStatus.Warning : RowStatus.None)
            .Add("Caution", rule.Caution.Length > 0 ? rule.Caution : null, RowStatus.Warning)
            .Add("Not applicable", rule.Unavailable, RowStatus.Info);

        var whereGroup = b.Group("Where it looks", "");
        whereGroup.Summary = rule.Locations.Count == 0
            ? "Windows does the looking"
            : rule.Locations.Count + " location(s) · " + rule.Locations.Sum(l => l.Resolved.Count) + " resolved on this device";
        var where = b.AddSection();
        foreach (var location in rule.Locations)
        {
            var resolved = location.Resolved.Count > 0
                ? string.Join("\n", location.Resolved.Take(6)) + (location.Resolved.Count > 6 ? $"\n… and {location.Resolved.Count - 6} more" : "")
                : location.NotPresent ?? "Not resolved yet — run a scan.";
            where.AddAlways(location.Describe(), resolved, location.Resolved.Count > 0 ? RowStatus.None : RowStatus.Info);
        }
        if (rule.Locations.Count == 0) where.AddAlways("Locations", "This rule asks Windows to do the work; there is no path to show.");

        if (rule.Hits.Count > 0)
        {
            b.Group("What was found", "", expanded: true);
            var found = b.AddSection();
            foreach (var hit in rule.Hits.OrderByDescending(h => h.SizeBytes).Take(25))
                found.AddAlways(hit.Path, Fmt.Bytes(hit.SizeBytes) + (hit.Complete ? "" : "+") + (hit.Files > 0 ? " · " + hit.Files.ToString("N0") + " file(s)" : ""));
            if (rule.Hits.Count > 25) found.AddAlways("…", $"and {rule.Hits.Count - 25} more locations");
            b.AddSection("Total").AddAlways("Size", Fmt.Bytes(rule.SizeBytes) + (rule.Complete ? "" : " or more — the time budget ran out while measuring"));
        }

        b.Group("Actions", "", expanded: true);
        var reason = rule.Unavailable ?? (rule.NeedsAdmin && !owner.IsElevated ? "Requires administrator rights." : null);
        b.Add(new BladeAction("Clean this rule", "", () => page.CleanRuleAsync(rule, b), isPrimary: true, isDestructive: true,
            confirm: $"Clean \"{rule.Name}\"?\n\n{rule.Description}\n{rule.Caution}\n\n{page.ModeText(DiskCleanerPageViewModel.ScopeFor(new[] { rule }))}".Trim(),
            disabledReason: reason));
        var folder = rule.Hits.Select(h => h.Path).FirstOrDefault(p => Directory.Exists(p) || File.Exists(p));
        if (folder is not null)
        {
            b.Add(BladeFactory.OpenFolder("Open folder", "", folder));
            b.Add(new BladeAction("Never touch this folder", "", () =>
            {
                page.Exclude(folder);
                b.SetMessage(folder + " was added to the never-touch list in the settings drawer.", RowStatus.Good);
                return Task.CompletedTask;
            }));
        }
        b.Add(new BladeAction("Scan again", "", () => page.ScanAsync()));
        b.EndGroup();
        return b;
    }

    // ================================================================== Disk Cleaner: one swept file
    private static BladeViewModel CleanFileBlade(MainViewModel owner, DiskCleanerPageViewModel page, CleanFile file)
    {
        var b = new BladeViewModel(owner, "", file.Name)
        {
            TypeKey = "cleanfile",
            Subtitle = Fmt.Bytes(file.SizeBytes) + " · " + file.RuleName,
            Status = file.Safety == CleanSafety.Recommended ? RowStatus.Good : file.Safety == CleanSafety.Optional ? RowStatus.Info : RowStatus.Warning,
            StatusText = file.Safety.ToString()
        };
        b.Group("Details", "", expanded: true);
        b.AddSection().AddAlways("Name", file.Name).AddAlways("Folder", file.Folder).AddAlways("Size", Fmt.Bytes(file.SizeBytes))
            .Add("Last accessed", file.Accessed == DateTime.MinValue ? null : Fmt.DateTime(file.Accessed))
            .Add("Last modified", file.Modified == DateTime.MinValue ? null : Fmt.DateTime(file.Modified))
            .AddAlways("Matched rule", file.RuleName);
        b.AddSection("Why it is listed").Text =
            "It matched a file-type rule by name. That is all the advanced cleaner knows about it — it does not know which application wrote it or whether that application still wants it.";

        b.Group("Actions", "", expanded: true);
        b.Add(new BladeAction("Delete this file", "", () => page.CleanFileAsync(file, b), isPrimary: true, isDestructive: true,
            confirm: $"Delete {file.Path}?\n\n{page.ModeText(DiskCleanerPageViewModel.ModeScope.BackedUp)}", disabledReason: File.Exists(file.Path) ? null : "The file is no longer there."));
        b.Add(BladeFactory.OpenFolder("Open folder", "", file.Path));
        b.Add(new BladeAction("Never touch this folder", "", () =>
        {
            page.Exclude(file.Folder);
            b.SetMessage(file.Folder + " was added to the never-touch list.", RowStatus.Good);
            return Task.CompletedTask;
        }));
        b.EndGroup();
        return b;
    }

    // ================================================================== the advanced cleaner's file-type rules
    /// <summary>Tick list of file-type rules for the advanced cleaner. Toggling rebuilds the blade in place.</summary>
    public static BladeViewModel SweepRules(MainViewModel owner, DiskCleanerPageViewModel page)
    {
        var b = new BladeViewModel(owner, "", "File types to sweep for")
        {
            TypeKey = "sweeprules",
            Glyph = page.Glyph,
            Breadcrumb = "Apps  ›  " + page.Title,
            Subtitle = page.SweepRules.Count(r => r.Selected) + " of " + page.SweepRules.Count + " selected"
        };
        b.AddSection("How it works").Text =
            "The advanced cleaner walks whole drives and lists every file whose name matches one of the ticked rules. " +
            "Tick the drives in the target bar on the page, then use Scan drives. Nothing is deleted until you review the list and press Clean.";

        foreach (var safety in new[] { CleanSafety.Recommended, CleanSafety.Optional, CleanSafety.Advanced })
        {
            var rules = page.SweepRules.Where(r => r.Safety == safety).ToList();
            if (rules.Count == 0) continue;
            var group = b.Group(safety + " rules", safety == CleanSafety.Recommended ? "" : safety == CleanSafety.Optional ? "" : "", expanded: true);
            group.Summary = rules.Count(r => r.Selected) + " of " + rules.Count + " ticked";
            foreach (var rule in rules)
            {
                var captured = rule;
                b.AddSection().AddAlways(rule.Name, rule.Description);
                b.Add(new BladeAction((captured.Selected ? "Remove " : "Add ") + captured.Name, captured.Selected ? "" : "", () =>
                {
                    page.ToggleSweepRule(captured, !captured.Selected);
                    owner.ShowBlade(SweepRules(owner, page));
                    return Task.CompletedTask;
                }));
            }
        }
        b.EndGroup();
        return b;
    }

    // ================================================================== Restore Center
    /// <summary>Every backup run any app has written, with one-click restore and delete.</summary>
    public static BladeViewModel RestoreCenter(MainViewModel owner)
    {
        var runs = FileOps.ListRuns();
        var b = new BladeViewModel(owner, "", "Restore Center")
        {
            TypeKey = "restorecenter",
            Glyph = "",
            Breadcrumb = "Apps  ›  Safety",
            Subtitle = runs.Count == 0 ? "No backups yet" : $"{runs.Count} run(s) · {Fmt.Bytes(FileOps.BackupSize())}",
            Status = runs.Count == 0 ? RowStatus.Info : RowStatus.Good,
            StatusText = runs.Count == 0 ? "Empty" : runs.Count + " run(s)"
        };
        b.AddSection("What this is").Text =
            "When Duplicate Finder or Quick Search deletes something outside your profile, it copies the files to " +
            AppPaths.BackupRoot + " first and writes a manifest. In the Disk Cleaner, rule-based cleaning deletes system caches outright " +
            "and sends files in your profile to the Recycle Bin; the advanced sweep and Slimming rules still copy out-of-profile files here " +
            "first, and a clean also keeps a .reg export of each registry key it clears and a copy of each browser database it edits. " +
            "The Uninstaller keeps the same for the leftovers it removes, and Registry Health for every key it fixes. " +
            "Restoring a run copies every file back where it came from and merges its registry exports back.";
        const string nothingToRestore = "This run holds no file copies and no registry exports to put back.";

        if (runs.Count == 0)
        {
            b.AddSection("Nothing to restore").Text = "No app has needed a backup yet. Runs appear here as soon as one does.";
        }

        foreach (var run in runs)
        {
            var captured = run;
            var group = b.Group(Fmt.DateTime(run.Created) + " · " + run.App, "", expanded: runs.IndexOf(run) == 0);
            var regExports = FileOps.RegistryExports(run.Folder).Count;
            // Leftovers the Uninstaller sent to the Recycle Bin: no copy in the run, but restorable from the bin.
            var recycled = UninstallerService.RecycledIn(run.Folder);
            var empty = captured.Files == 0 && regExports == 0 && recycled.Count == 0;
            // A registry-only run of machine-wide keys cannot be merged back by a standard user: say so up front.
            var blocked = empty ? nothingToRestore : captured.Files == 0 && recycled.Count == 0 ? RegistryBackup.RestoreBlockedReason(captured.Folder, owner.IsElevated) : null;
            group.Summary = $"{run.Files:N0} file(s) · {Fmt.Bytes(run.SizeBytes)}" + (regExports > 0 ? $" · {regExports} registry export(s)" : "") +
                            (recycled.Count > 0 ? $" · {recycled.Count} in the Recycle Bin" : "");
            b.AddSection().AddAlways("Run", run.RunId).AddAlways("App", run.App).AddAlways("Created", Fmt.DateTime(run.Created))
                .AddAlways("Files", run.Files.ToString("N0")).AddAlways("Size", Fmt.Bytes(run.SizeBytes))
                .Add("Registry exports", regExports > 0 ? regExports.ToString("N0") : null).Add("Note", run.Note);
            if (recycled.Count > 0)
            {
                var bin = b.AddSection("Sent to the Recycle Bin");
                bin.Text = "These went to the Recycle Bin, not into this backup. Restoring the run takes them back out of the Recycle Bin " +
                           "while they are still there; once it has been emptied they are gone. You can also restore them yourself from the Recycle Bin.";
                foreach (var r in recycled.Take(12)) bin.AddAlways(r.Kind, r.Path);
                if (recycled.Count > 12) bin.AddAlways("…", $"and {recycled.Count - 12} more");
            }
            b.Add(new BladeAction("Restore this run", "", () => Restore(captured, false), isPrimary: true,
                disabledReason: blocked));
            b.Add(new BladeAction("Restore, replacing what is there", "", () => Restore(captured, true),
                disabledReason: blocked));
            b.Add(BladeFactory.OpenFolder("Open the backup folder", "", captured.Folder));
            b.Add(new BladeAction("Delete this backup", "", () =>
            {
                var r = FileOps.DeleteRun(captured);
                b.SetMessage(r);
                owner.ShowBlade(RestoreCenter(owner));
                return Task.CompletedTask;
            }, isDestructive: true, confirm: "Delete the backup from " + Fmt.DateTime(captured.Created) + "?\n\nWhat it holds can no longer be restored."));
        }
        b.EndGroup();
        b.Add(new BladeAction("Open the backups folder", "", () =>
        {
            Directory.CreateDirectory(AppPaths.BackupRoot);
            ManagementService.OpenFolder(AppPaths.BackupRoot);
            return Task.CompletedTask;
        }));
        return b;

        // Off the UI thread: the copies, and reg.exe merging any registry exports back, take as long as they take.
        Task Restore(BackupRunItem run, bool overwrite) =>
            b.RunAsync("Restoring " + run.Files.ToString("N0") + " file(s)…",
                () => Task.Run(() =>
                {
                    var files = FileOps.RestoreRun(run, overwrite, null, CancellationToken.None);
                    if (UninstallerService.RecycledIn(run.Folder).Count == 0) return files;
                    var fromBin = UninstallerService.RestoreRecycled(run, overwrite);
                    return new ActionResult(files.Ok && fromBin.Ok, files.Message + "\n" + fromBin.Message);
                }), refreshSection: false);
    }

    private static BladeViewModel BackupRunBlade(MainViewModel owner, BackupRunItem run) => RestoreCenter(owner);

    // ================================================================== the action log
    public static BladeViewModel ActionLogBlade(MainViewModel owner)
    {
        var lines = ActionLog.Tail(200);
        var b = new BladeViewModel(owner, "", "Action log")
        {
            TypeKey = "actionlog",
            Glyph = "",
            Breadcrumb = "Apps  ›  Safety",
            Subtitle = lines.Count == 0 ? "Nothing logged yet" : lines.Count + " most recent entries · " + Fmt.Bytes(ActionLog.Size)
        };
        b.AddSection("What this is").Text =
            "Every destructive action any app takes is appended to " + AppPaths.ActionLogFile +
            ", one line per action: when, who, which app, the verb, the path, the bytes and the result. It is never rewritten.";
        var section = b.AddSection("Most recent first");
        section.Text = lines.Count == 0 ? "No destructive action has been taken yet." : string.Join("\n", lines.Take(60));
        b.Add(new BladeAction("Open the log file", "", () =>
        {
            ManagementService.OpenFolder(AppPaths.ActionLogFile);
            return Task.CompletedTask;
        }, isPrimary: true, disabledReason: File.Exists(AppPaths.ActionLogFile) ? null : "The log does not exist yet."));
        return b;
    }

    // ================================================================== the diagnostic log
    /// <summary>Where the diagnostic log is, what this session put in its header, and the verbose switch.</summary>
    public static BladeViewModel Diagnostics(MainViewModel owner)
    {
        // Nothing here reads the file or waits for the writer: the size is the file's length on disk, the line
        // count is what this session has written.
        var file = Log.CurrentFile;
        var exists = file.Length > 0 && File.Exists(file);
        var size = Log.CurrentFileSize();
        var lines = Log.LinesWritten;
        var b = new BladeViewModel(owner, "", "Diagnostics")
        {
            TypeKey = "diagnostics",
            Glyph = "\uE9D9",
            Breadcrumb = "Device Advisor  ›  Activity",
            Subtitle = exists ? $"Today's log · {Fmt.Bytes(size)} · {lines:N0} line(s) this session" : "Nothing has been written today yet",
            Status = !Log.IsEnabled ? RowStatus.Critical : Log.IsFallback ? RowStatus.Warning : RowStatus.Good,
            StatusText = !Log.IsEnabled ? "Off" : Log.IsFallback ? "Fallback folder" : Log.InstalledCopy ? "Per-user folder" : "Beside the exe"
        };
        b.AddSection("What this is").Text =
            "Device Advisor keeps one diagnostic log a day: the pages and blades you open, every background task with its " +
            "timing and result, every action and confirmation, the files the apps touched, failures with their full " +
            "exception, and UI lockups (\"UI thread unresponsive\") with what was running at the time. Attach it to a problem report.";
        var log = b.AddSection("Log")
            .AddAlways("File", file.Length > 0 ? file : "(none)")
            .AddAlways("Size", Fmt.Bytes(size))
            .AddAlways("Lines this session", lines.ToString("N0"))
            .AddAlways("Level", Log.Verbose ? "Debug (verbose)" : "Info");
        if (Log.IsFallback)
            log.AddAlways("Fallback", "The folder beside the exe (" + Log.PreferredFolder + ") could not be written, so the log is under " +
                                      "%LocalAppData%. " + Log.FallbackReason, RowStatus.Warning);
        b.AddSection("This copy")
            .AddAlways("Version", AppInfo.Version)
            .AddAlways("Edition", AppInfo.Edition.Length > 0 ? AppInfo.Edition : "Standalone exe")
            .AddAlways("Data folder", AppPaths.Root)
            .Add("Portable", AppPaths.PortableNote, RowStatus.Warning);
        var session = b.AddSection("Session");
        foreach (var (label, value) in Log.SessionFacts) session.AddAlways(label, value);

        b.Add(new BladeAction("Open log file", "\uE8A5", async () =>
        {
            await Task.Run(Log.Flush); // the file then has everything up to this click; waited for off the UI thread
            var r = ManagementService.Open(file);
            if (!r.Ok) b.SetMessage(r);
        }, isPrimary: true, disabledReason: exists ? null : "Nothing has been written today yet."));
        b.Add(OpenFolder("Open log folder", "\uE838", Log.Folder,
            disabledReason: Log.Folder.Length > 0 && Directory.Exists(Log.Folder) ? null : "The log folder does not exist."));
        b.Add(Copy(b, "Copy log path", () => file));
        b.Add(new BladeAction("Verbose logging: " + (Log.Verbose ? "On" : "Off"), "\uE713", () =>
        {
            var on = !Log.Verbose;
            Log.Verbose = on;
            AppSettingsStore.Set("diagnostics", "verbose", on);
            AppSettingsStore.Save();
            var error = AppSettingsStore.LastSaveError;
            owner.ShowBlade(Diagnostics(owner));
            if (error is null)
                owner.Blade?.SetMessage(on
                    ? "Verbose logging is on: Debug lines are written too, now and in later sessions, until you turn it off."
                    : "Verbose logging is off, now and in later sessions.", RowStatus.Good);
            else
                owner.Blade?.SetMessage("Verbose logging is " + (on ? "on" : "off") + " for this session only; the setting could not be saved: " + error,
                    RowStatus.Warning);
            return Task.CompletedTask;
        }));
        return b;
    }

    // ================================================================== schedule
    /// <summary>Creates or removes the Task Scheduler entry that runs the saved selection on its own.</summary>
    public static BladeViewModel CleanSchedule(MainViewModel owner, DiskCleanerPageViewModel page)
    {
        const string taskName = "Disk Cleaner";
        var existing = TaskSchedulerService.FindAppTask(taskName);
        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "DeviceAdvisor.exe");

        var b = new BladeViewModel(owner, "", "Schedule a clean")
        {
            TypeKey = "cleanschedule",
            Glyph = page.Glyph,
            Breadcrumb = "Apps  ›  " + page.Title,
            Subtitle = existing is null ? "Not scheduled" : existing.Triggers + " · next run " + (existing.NextRun is null ? "unknown" : Fmt.DateTime(existing.NextRun)),
            Status = existing is null ? RowStatus.Info : RowStatus.Good,
            StatusText = existing is null ? "Off" : "Scheduled"
        };

        b.AddSection("How it works").Text =
            "A Task Scheduler entry runs " + Path.GetFileName(exe) + " --clean --quiet with the selection you have ticked on this page. " +
            "It writes one line to the action log and exits, with no window. Change the ticks and the scheduled run follows them.\n\n" +
            "\"Common rules\" schedules the rule selection on its own. \"Rules and sweep\" adds --advanced, which also sweeps the ticked drives for the ticked file types.";
        var saved = DiskCleanerService.SavedRules();
        b.AddSection("Current selection")
            .AddAlways("Rules", saved.Count > 0
                ? saved.Count + " rule(s), exactly what is ticked on the page"
                : DiskCleanerService.DefaultSelection().Count + " Recommended rule(s) — nothing has been ticked yet, so the defaults are used")
            .AddAlways("How files are removed", page.ModeText(DiskCleanerPageViewModel.ModeScope.Both))
            .AddAlways("Command", "\"" + exe + "\" --clean --quiet");

        if (existing is not null)
        {
            b.AddSection("The scheduled task").AddAlways("Name", existing.Path).AddAlways("Trigger", existing.Triggers)
                .AddAlways("State", existing.State).Add("Last run", Fmt.DateTime(existing.LastRun))
                .Add("Last result", TaskSchedulerService.ResultText(existing.LastResult));
        }

        b.Add(new BladeChoice("Common rules", TaskSchedulerService.ScheduleTriggers, TaskSchedulerService.ScheduleTriggers[0],
            trigger => b.RunAsync("Creating the scheduled task…", () =>
            {
                var r = TaskSchedulerService.CreateAppTask(taskName, "Device Advisor — Disk Cleaner, saved selection", trigger, exe, "--clean --quiet");
                return r;
            }, refreshSection: false), "Create"));

        b.Add(new BladeChoice("Rules and sweep", TaskSchedulerService.ScheduleTriggers, TaskSchedulerService.ScheduleTriggers[2],
            trigger => b.RunAsync("Creating the scheduled task…", () =>
                TaskSchedulerService.CreateAppTask(taskName, "Device Advisor — Disk Cleaner, saved selection and advanced sweep", trigger, exe, "--clean --advanced --quiet"),
                refreshSection: false), "Create"));

        b.Add(new BladeAction("Run it now", "", () => b.RunAsync("Starting the scheduled task…",
            () => TaskSchedulerService.Run(existing!.Path), refreshSection: false),
            disabledReason: existing is null ? "There is no scheduled run yet." : null));
        b.Add(new BladeAction("Remove the scheduled run", "", () => b.RunAsync("Removing…",
            () => TaskSchedulerService.DeleteAppTask(taskName), refreshSection: false),
            isDestructive: true, disabledReason: existing is null ? "There is no scheduled run yet." : null));
        b.Add(new BladeAction("Task Scheduler", "", () =>
        {
            ManagementService.Open("taskschd.msc");
            return Task.CompletedTask;
        }));
        return b;
    }

    // ================================================================== Force Delete: one queued item
    private static BladeViewModel ForceDeleteItemBlade(MainViewModel owner, ForceDeletePageViewModel page, ForceDeleteItem item)
    {
        var b = new BladeViewModel(owner, "", item.DisplayName)
        {
            TypeKey = "forcedeleteitem",
            Subtitle = (item.IsDirectory ? "Folder" : "File") + " · " + item.StatusText,
            Status = item.StatusKind,
            StatusText = item.StatusText
        };

        b.Group("Details", "", expanded: true);
        b.AddSection()
            .AddAlways("Name", item.DisplayName)
            .AddAlways("Path", item.Path)
            .AddAlways("Kind", item.IsDirectory ? "Folder" : "File")
            .Add("Size", item.SizeBytes > 0 ? Fmt.Bytes(item.SizeBytes) : null)
            .AddAlways("Status", item.StatusText, item.StatusKind)
            .Add("Delete mode", ForceDeleteService.EffectiveMode(item.Path) == DeleteMode.RecycleBin ? "Recycle Bin (inside your profile)" : "Permanent (outside your profile / system-owned)")
            .Add("Blocked", item.BlockedReason, RowStatus.Critical)
            .Add("Last step", item.StepReached.Length > 0 ? item.StepReached : null)
            .Add("Note", item.LockedByText);

        if (item.BlockedReason is not null)
        {
            b.AddSection("Why it is blocked").Text = item.BlockedReason +
                " This is a hard block: Device Advisor will not delete, unlock or take ownership of it, whatever you choose.";
            return b;
        }

        // ---- the lock list, with per-locker choices --------------------------
        var lockGroup = b.Group("What is holding it", "", expanded: item.Locks.Count > 0);
        lockGroup.Summary = item.Locks.Count == 0 ? "Analyze to find out" : item.Locks.Count + " lock(s)";
        if (item.Locks.Count == 0)
        {
            b.AddSection().Text = "Not analyzed yet, or nothing is holding it. Use Analyze to check.";
        }
        foreach (var l in item.Locks)
        {
            var captured = l;
            var s = b.AddSection(l.Describe());
            s.AddAlways("Kind", l.LockType == LockKind.RestartManager ? "Restart Manager: " + l.AppType : "Open file handle")
             .Add("Service", l.ServiceName)
             .AddAlways("Can restart", l.CanRestart ? "Yes (Restart Manager can relaunch it)" : "No")
             .AddAlways("Protected", l.IsProtected ? "Yes — never ended or closed" : "No");
            if (l.CanCloseHandle && !l.IsProtected)
                b.Add(new BladeAction("Close this handle", "", () => page.CloseHandleAsync(item, captured, b),
                    confirm: $"Close the handle {l.ProcessName} holds on {item.DisplayName}?\n\nThis is safer than ending the program, but the program may not expect it."));
            if (!l.IsProtected)
                b.Add(new BladeAction("End " + l.ProcessName, "", () => page.EndProcessAsync(item, captured, b),
                    isDestructive: true, confirm: $"End {l.Describe()}?\n\nUnsaved work in that program will be lost."));
        }

        // ---- the escalation plan --------------------------------------------
        b.Group("The plan", "");
        b.AddSection().Text =
            "Unlock & delete works down this ladder and stops the moment the file is gone:\n" +
            "1. Plain delete (it may not really be locked).\n" +
            "2. Close the handles the programs above hold on it.\n" +
            "3. End the locking program (only if you turn that on in Settings; never a protected process).\n" +
            "4. Clear read-only / system / hidden, take ownership and reset the permissions.\n" +
            "5. As a last resort, schedule it for deletion at the next restart.";

        // ---- actions ---------------------------------------------------------
        b.Group("Actions", "", expanded: true);
        b.Add(new BladeAction("Analyze", "", () => page.AnalyzeAsync()));
        b.Add(new BladeAction("Unlock & delete", "", () => page.DeleteOneAsync(item, b), isPrimary: true, isDestructive: true,
            confirm: $"Force-delete {item.DisplayName}?\n\n{page.ModeText()}",
            disabledReason: item.Status == ForceDeleteStatus.DoesNotExist ? "The path is not there." : null));
        b.Add(new BladeAction("Take ownership (no delete)", "", () => page.TakeOwnershipOneAsync(item, b),
            confirm: $"Take ownership of {item.DisplayName} and reset its permissions?\n\nAdministrators becomes the owner with full control. Nothing is deleted.",
            disabledReason: owner.IsElevated ? null : "Making Administrators the owner needs administrator rights."));
        b.Add(BladeFactory.OpenFolder("Open folder", "", item.Path));
        b.Add(new BladeAction("Remove from queue", "", () =>
        {
            page.RemoveItem(item);
            owner.CloseBlade();
            return Task.CompletedTask;
        }));
        b.EndGroup();
        return b;
    }

    // ================================================================== Force Delete: the next-restart queue
    /// <summary>The files queued for deletion at the next restart (PendingFileRenameOperations), with a cancel per item.</summary>
    public static BladeViewModel ForceDeletePending(MainViewModel owner, ForceDeletePageViewModel page)
    {
        var pending = ForceDeleteService.PendingDeletes();
        var b = new BladeViewModel(owner, "", "Deletes scheduled for the next restart")
        {
            TypeKey = "forcedeletepending",
            Glyph = page.Glyph,
            Breadcrumb = "Apps  ›  " + page.Title,
            Subtitle = pending.Count == 0 ? "Nothing scheduled" : pending.Count + " file(s) queued",
            Status = pending.Count == 0 ? RowStatus.Info : RowStatus.Warning,
            StatusText = pending.Count == 0 ? "Empty" : pending.Count + " pending"
        };
        b.AddSection("What this is").Text =
            "When a file cannot be removed while Windows is running, Device Advisor can schedule it for deletion at the " +
            "next restart with MoveFileEx. Windows reads these from HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\PendingFileRenameOperations early in boot. " +
            "This list is everything currently queued there, including entries other programs added.";

        if (pending.Count == 0)
        {
            b.AddSection("Nothing pending").Text = "No file is waiting to be deleted at the next restart.";
            return b;
        }

        foreach (var path in pending)
        {
            var captured = path;
            var s = b.AddSection();
            s.AddAlways(Path.GetFileName(path.TrimEnd('\\')), path);
            b.Add(new BladeAction("Cancel this pending delete", "", () =>
                b.RunAsync("Cancelling…", () => ForceDeleteService.CancelPending(captured), refreshSection: false),
                disabledReason: owner.IsElevated ? null : "Cancelling a scheduled delete needs administrator rights."));
        }
        return b;
    }
}
