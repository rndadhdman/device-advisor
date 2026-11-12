using System.IO;
using System.Windows;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;

namespace DeviceAdvisor.ViewModels.Apps;

/// <summary>
/// Disk Cleaner: a checkbox tree of rules over Windows, Explorer traces, browsers and applications; a file-type
/// sweep of whole drives; and a slimming tab for the parts of Windows you may not need. Everything it removes goes
/// through <see cref="FileOps"/>: rule-based cleaning deletes system caches outright and sends files in your profile to
/// the Recycle Bin; the advanced sweep and Slimming rules still copy out-of-profile files to the Restore Center first,
/// and the registry keys and browser databases a clean edits are kept there too.
/// </summary>
public sealed class DiskCleanerPageViewModel : AppPageViewModel
{
    private readonly List<CleanRule> _rules;
    private readonly List<SweepRule> _sweepRules;
    private readonly List<CleanFile> _found = new();
    private readonly AppTab _common;
    private readonly AppTab _advanced;
    private readonly AppTab _slimming;

    private AppSetting _modeSetting = null!;
    private AppSetting _restorePointSetting = null!;
    private AppSetting _handlersSetting = null!;
    private AppSetting _excludedFolders = null!;
    private AppSetting _excludedMasks = null!;
    private AppSetting _cookieDomains = null!;
    private AppSetting _userMasks = null!;

    private DateTime? _scannedAt;
    private DiskCleanerService.CleanOutcome? _lastOutcome;

    /// <summary>Settings write themselves back as soon as they change — but not while they are still being loaded.</summary>
    private bool _settingsReady;

    /// <summary>The same for the tick selection: what is on screen is what the schedule and the CLI will run.</summary>
    private bool _selectionReady;

    public DiskCleanerPageViewModel(MainViewModel owner)
        : base(owner, DiskCleanerService.AppKey, "Disk Cleaner",
            "Find and remove the caches, temporary files and traces Windows, your browsers and your applications leave behind",
            "\uE74D")
    {
        _rules = CleanRuleSet.Rules();
        _sweepRules = CleanRuleSet.SweepRules();
        PrimaryLabel = "Scan";
        PrimaryGlyph = "\uE721";
        TargetLabel = "Drives for the advanced sweep";

        _common = AddTab(new AppTab("common", "Common cleaner",
            "Rules grouped by what they belong to. Only Recommended rules are ticked to begin with.",
            RuleTable())
        {
            EmptyText = "Scan to measure every rule on this device."
        });
        _advanced = AddTab(new AppTab("advanced", "Advanced cleaner",
            "Sweeps whole drives for files that match a type rule. Review the list before cleaning: these files are found by name, not by who owns them.",
            new SelectableTableData("Name", "Size", "Path", "Accessed", "Rule")
            {
                ColumnWeights = new[] { 1.4, 0.9, 2.2, 1.05, 1.25 },
                TrimmedColumns = new[] { 1, 2, 3, 4 }
            })
        {
            EmptyText = "Pick drives and file-type rules, then scan."
        });
        _slimming = AddTab(new AppTab("slimming", "Slimming",
            "Parts of Windows you may not need. Everything here is optional and starts unticked; a restore point is created first.",
            RuleTable())
        {
            EmptyText = "Scan to measure what these would free."
        });

        BuildTargets();
        BuildSettings();
        BuildTools();
        BuildActions();
        BuildRuleRows(_common, "common");
        BuildRuleRows(_slimming, "slimming");
        BuildSweepRows();
        RestoreSelection();
        UpdateStatusChip();
        UpdateSummary();
        _selectionReady = true;
    }

    private static SelectableTableData RuleTable() => new("Rule", "Size", "Items", "Safety", "Where")
    {
        // Size and Items are kept wide enough for their header, sort arrow and menu chevron with the Activity panel open.
        ColumnWeights = new[] { 2.0, 1.0, 0.9, 1.25, 1.85 },
        TrimmedColumns = new[] { 1, 2, 3, 4 }
    };

    // ==================================================================== construction
    private void BuildTargets()
    {
        // Read off the UI thread and added when known: asking a drive what it is (ready? which file system? how big?)
        // can take as long as the drive likes, and the page must open at once regardless.
        TargetsReady = LoadDriveTargetsAsync(DiskCleanerService.SavedDrives());
        OnPropertyChanged(nameof(HasTargets));
    }

    /// <summary>Completes once the drive list has been read and shown.</summary>
    public Task TargetsReady { get; private set; } = Task.CompletedTask;

    private bool _drivesListed;

    private async Task LoadDriveTargetsAsync(List<string> saved)
    {
        List<DriveRow> drives;
        try
        {
            drives = await Task.Run(() => FileIndexService.Drives(includeNetwork: false));
        }
        catch
        {
            drives = new List<DriveRow>();
        }
        var system = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\";
        foreach (var d in drives.Where(r => r.Note is null && r.Type is DriveType.Fixed or DriveType.Removable))
        {
            if (Targets.Any(t => string.Equals(t.Key, d.Root, StringComparison.OrdinalIgnoreCase))) continue;
            var target = new AppTarget(d.Root, d.Label,
                saved.Count > 0 ? saved.Contains(d.Root) : string.Equals(d.Root, system, StringComparison.OrdinalIgnoreCase),
                $"{d.FileSystem} · {Fmt.Bytes((ulong)Math.Max(0, d.Free))} free of {Fmt.Bytes((ulong)Math.Max(0, d.Size))}");
            target.Changed = SaveSelection;
            Targets.Add(target);
        }
        _drivesListed = true;
        OnPropertyChanged(nameof(HasTargets));
        UpdateStatusChip();
    }

    private void BuildSettings()
    {
        _modeSetting = AddSetting(new AppSetting("deleteMode", "How files are removed",
            "The default: rule-based cleaning deletes system caches outright and sends files in your profile to the Recycle Bin; " +
            "the advanced sweep and Slimming rules still copy out-of-profile files to the Restore Center first. " +
            "Back up first copies every file to the Restore Center before deleting it, wherever it lives. " +
            "Permanent delete keeps nothing; secure delete also overwrites the bytes once with zeros first, which takes much longer.",
            AppSettingKind.Choice)
        {
            Options = { "Recycle Bin (your files) / delete (system caches)", "Back up first (Restore Center)", "Permanent delete", "Secure delete (1-pass overwrite)" }
        });
        _modeSetting.Choice = AppSettingsStore.GetString(AppKey, "deleteMode", nameof(DeleteMode.RecycleBin)) switch
        {
            nameof(DeleteMode.Backup) => "Back up first (Restore Center)",
            nameof(DeleteMode.Permanent) => "Permanent delete",
            nameof(DeleteMode.Secure) => "Secure delete (1-pass overwrite)",
            _ => "Recycle Bin (your files) / delete (system caches)"
        };

        _restorePointSetting = AddSetting(new AppSetting("restorePointFirst", "Create a restore point first",
            "Before any Optional, Advanced or administrator-level rule runs. " + RestorePoints.StatusLine(), AppSettingKind.Bool));
        _restorePointSetting.BoolValue = AppSettingsStore.GetBool(AppKey, "restorePointFirst", true);

        _handlersSetting = AddSetting(new AppSetting("includeHandlers", "Measure Windows' own cleanup handlers",
            "Asks each registered VolumeCaches handler how much it is holding. Accurate, but the component-store handler can take a while.",
            AppSettingKind.Bool));
        _handlersSetting.BoolValue = AppSettingsStore.GetBool(AppKey, "includeHandlers", true);

        _excludedFolders = AddSetting(new AppSetting("excludedFolders", "Folders never touched",
            "One full path per line. Anything at or under these paths is skipped by every rule and by the sweep.", AppSettingKind.Text)
        {
            Placeholder = @"C:\Users\me\AppData\Local\MyApp"
        });
        _excludedFolders.TextValue = string.Join(Environment.NewLine, AppSettingsStore.GetList(AppKey, "excludedFolders"));

        _excludedMasks = AddSetting(new AppSetting("excludedMasks", "File names never deleted",
            "One mask per line, for example *.pst or keepme.*.", AppSettingKind.Text)
        {
            Placeholder = "*.pst"
        });
        _excludedMasks.TextValue = string.Join(Environment.NewLine, AppSettingsStore.GetList(AppKey, "excludedMasks"));

        _cookieDomains = AddSetting(new AppSetting("keptCookieDomains", "Cookies to keep",
            "One domain per line. Cookies whose host contains one of these are left in place when a cookie rule runs.", AppSettingKind.Text)
        {
            Placeholder = "example.com"
        });
        _cookieDomains.TextValue = string.Join(Environment.NewLine, AppSettingsStore.GetList(AppKey, "keptCookieDomains"));

        _userMasks = AddSetting(new AppSetting("userMasks", "Your own file-type rules",
            "One mask per line. They appear in the Advanced cleaner alongside the built-in rules.", AppSettingKind.Text)
        {
            Placeholder = "*.partial"
        });
        _userMasks.TextValue = string.Join(Environment.NewLine, AppSettingsStore.GetList(AppKey, "userMasks"));
        foreach (var mask in _userMasks.Lines) AddUserRule(mask);
        _settingsReady = true;
    }

    private void AddUserRule(string mask)
    {
        if (mask.Length == 0 || _sweepRules.Any(r => r.Mask == mask)) return;
        _sweepRules.Add(new SweepRule
        {
            Id = "sweep-user-" + mask,
            Name = "Your rule: " + mask,
            Description = "A file mask you added in the settings drawer.",
            Mask = mask,
            Safety = CleanSafety.Advanced,
            UserDefined = true
        });
    }

    private void BuildTools()
    {
        foreach (var tab in new[] { _common, _slimming })
        {
            var captured = tab;
            // Nothing on the Slimming tab is Recommended, so that button only belongs on the common cleaner.
            if (captured == _common)
                captured.Tools.Add(new BladeAction("Recommended", "\uE73E", () =>
                {
                    captured.Table.SelectWhere(r => r.Tag is CleanRule rule && rule.Safety == CleanSafety.Recommended && rule.Unavailable is null);
                    UpdateSummary();
                    SaveSelection();
                    return Task.CompletedTask;
                }, isPrimary: true));
            captured.Tools.Add(new BladeAction("Select all", "\uE762", () =>
            {
                captured.Table.SelectWhere(r => r.Tag is CleanRule rule && rule.Unavailable is null);
                UpdateSummary();
                SaveSelection();
                return Task.CompletedTask;
            }));
            captured.Tools.Add(new BladeAction("Select none", "\uE739", () =>
            {
                captured.Table.SelectWhere(_ => false);
                UpdateSummary();
                SaveSelection();
                return Task.CompletedTask;
            }));
        }

        _advanced.Tools.Add(new BladeAction("Select all found files", "\uE762", () =>
        {
            _advanced.Table.SelectWhere(_ => true);
            UpdateSummary();
            return Task.CompletedTask;
        }));
        _advanced.Tools.Add(new BladeAction("Select none", "\uE739", () =>
        {
            _advanced.Table.SelectWhere(_ => false);
            UpdateSummary();
            return Task.CompletedTask;
        }));
        _advanced.Tools.Add(new BladeAction("Choose file types…", "\uE71C", () =>
        {
            Owner.ShowBlade(BladeFactory.SweepRules(Owner, this));
            return Task.CompletedTask;
        }));
    }

    private void BuildActions()
    {
        Actions.Add(new BladeAction("Clean", "\uE74D", CleanSelectedAsync, isPrimary: true, isDestructive: true));
        Actions.Add(new BladeAction("Restore Center", "\uE777", () =>
        {
            Owner.ShowBlade(BladeFactory.RestoreCenter(Owner));
            return Task.CompletedTask;
        }));
        Actions.Add(new BladeAction("Schedule…", "\uE787", () =>
        {
            Owner.ShowBlade(BladeFactory.CleanSchedule(Owner, this));
            return Task.CompletedTask;
        }));
        Actions.Add(new BladeAction("Action log", "\uE7C3", () =>
        {
            Owner.ShowBlade(BladeFactory.ActionLogBlade(Owner));
            return Task.CompletedTask;
        }));
    }

    // ==================================================================== rows
    public IReadOnlyList<CleanRule> Rules => _rules;
    public IReadOnlyList<SweepRule> SweepRules => _sweepRules;

    private void BuildRuleRows(AppTab tab, string tabKey)
    {
        tab.Table.Clear();
        foreach (var group in CleanRuleSet.GroupOrder)
        {
            var rules = _rules.Where(r => r.Tab == tabKey && r.Group == group).ToList();
            if (rules.Count == 0) continue;
            var header = tab.Table.AddGroup(group, group);
            foreach (var rule in rules)
            {
                var row = new SelectableRow(rule, rule.SafetyStatus,
                    rule.Name,
                    SizeCell(rule),
                    rule.Files > 0 ? rule.Files.ToString("N0") : "",
                    rule.SafetyText,
                    Where(rule))
                {
                    GroupKey = group,
                    Bytes = rule.SizeBytes,
                    IsSelectable = rule.Unavailable is null,
                    DisabledReason = rule.Unavailable
                };
                tab.Table.Add(row);
            }
            UpdateGroupSummary(tab, header);
        }
        tab.Table.RecomputeGroups();
        tab.NotifyEmpty();
    }

    private static string SizeCell(CleanRule rule) =>
        rule.Scanned ? (rule.SizeBytes > 0 ? Fmt.Bytes(rule.SizeBytes) + (rule.Complete ? "" : "+") : rule.Unavailable is null ? "0 B" : "—") : "";

    private static string Where(CleanRule rule)
    {
        if (rule.Unavailable is not null) return rule.Unavailable;
        var first = rule.Hits.FirstOrDefault()?.Path ?? rule.Locations.FirstOrDefault()?.Describe() ?? "";
        return rule.Hits.Count > 1 ? first + $"  (+{rule.Hits.Count - 1} more)" : first;
    }

    private void UpdateGroupSummary(AppTab tab, SelectableRow header)
    {
        var children = tab.Table.Rows.Where(r => r.IsItem && r.GroupKey == header.GroupKey).ToList();
        var bytes = children.Sum(r => r.Bytes);
        // Say why some rules cannot be ticked, so a group box that stops short of every rule is not a mystery.
        // Administrator rules are only blocked for a standard user; anything else is unavailable for its own reason
        // (nothing present, a browser holding its databases open), which the row tooltip gives.
        var blocked = children.Where(r => !r.IsSelectable).ToList();
        var needAdmin = Owner.IsElevated ? 0 : blocked.Count(r => r.Tag is CleanRule { NeedsAdmin: true });
        var unavailable = blocked.Count - needAdmin;
        header.Summary = $"{children.Count} rule(s)" + (bytes > 0 ? " · " + Fmt.Bytes(bytes) : "")
            + (needAdmin > 0 ? $" · {needAdmin} need administrator" : "")
            + (unavailable > 0 ? $" · {unavailable} unavailable" : "");
    }

    private void BuildSweepRows()
    {
        _advanced.Table.Clear();
        foreach (var f in _found.OrderByDescending(f => f.SizeBytes))
        {
            _advanced.Table.Add(new SelectableRow(f, f.Safety == CleanSafety.Recommended ? RowStatus.Good : f.Safety == CleanSafety.Optional ? RowStatus.Info : RowStatus.Warning,
                f.Name, Fmt.Bytes(f.SizeBytes), f.Folder, Fmt.Date(f.Accessed == DateTime.MinValue ? null : (DateTime?)f.Accessed), f.RuleName)
            {
                Bytes = f.SizeBytes,
                IsChecked = f.Safety == CleanSafety.Recommended
            });
        }
        _advanced.Table.Notify();
        _advanced.NotifyEmpty();
    }

    private void RestoreSelection()
    {
        var saved = DiskCleanerService.SavedRules();
        if (saved.Count == 0) saved = DiskCleanerService.DefaultSelection();
        foreach (var tab in new[] { _common, _slimming })
            tab.Table.SelectWhere(r => r.Tag is CleanRule rule && saved.Contains(rule.Id) && rule.Unavailable is null);

        var sweep = DiskCleanerService.SavedSweep();
        if (sweep.Count == 0) sweep = DiskCleanerService.DefaultSweepSelection().Select(s => s.Id).ToList();
        foreach (var s in _sweepRules) s.Selected = sweep.Contains(s.Id);
    }

    private void SaveSelection()
    {
        if (!_selectionReady) return;
        var ruleIds = _common.Table.SelectedRows.Concat(_slimming.Table.SelectedRows)
            .Select(r => r.Tag).OfType<CleanRule>().Select(r => r.Id).ToList();
        var sweepIds = _sweepRules.Where(s => s.Selected).Select(s => s.Id).ToList();
        // Until the drive list has arrived, the drives saved last time are not in Targets yet: keep them as they were.
        var drives = _drivesListed ? Targets.Where(t => t.IsChecked).Select(t => t.Key).ToList() : DiskCleanerService.SavedDrives();
        DiskCleanerService.SaveSelection(ruleIds, sweepIds, drives);
    }

    protected override void PersistSettings()
    {
        if (!_settingsReady) return;
        AppSettingsStore.Set(AppKey, "deleteMode", ModeFromSetting().ToString());
        AppSettingsStore.Set(AppKey, "restorePointFirst", _restorePointSetting.BoolValue);
        AppSettingsStore.Set(AppKey, "includeHandlers", _handlersSetting.BoolValue);
        AppSettingsStore.SetList(AppKey, "excludedFolders", _excludedFolders.Lines);
        AppSettingsStore.SetList(AppKey, "excludedMasks", _excludedMasks.Lines);
        AppSettingsStore.SetList(AppKey, "keptCookieDomains", _cookieDomains.Lines);
        AppSettingsStore.SetList(AppKey, "userMasks", _userMasks.Lines);
        AppSettingsStore.Save();
        foreach (var mask in _userMasks.Lines) AddUserRule(mask);
        UpdateStatusChip();
    }

    private DeleteMode ModeFromSetting() => _modeSetting.Choice switch
    {
        "Back up first (Restore Center)" => DeleteMode.Backup,
        "Permanent delete" => DeleteMode.Permanent,
        "Secure delete (1-pass overwrite)" => DeleteMode.Secure,
        _ => DeleteMode.RecycleBin
    };

    public DiskCleanerService.Options CurrentOptions() => new()
    {
        Mode = ModeFromSetting(),
        RestorePointFirst = _restorePointSetting.BoolValue,
        IncludeHandlers = _handlersSetting.BoolValue,
        ExcludedFolders = _excludedFolders.Lines.ToList(),
        ExcludedMasks = _excludedMasks.Lines.ToList(),
        KeptCookieDomains = _cookieDomains.Lines.ToList()
    };

    // ==================================================================== status and summary
    private void UpdateStatusChip()
    {
        string chip;
        if (_scannedAt is null)
        {
            chip = _rules.Count + " rules ready · not scanned yet";
            StatusKind = RowStatus.Info;
        }
        else
        {
            var total = _rules.Where(r => r.Unavailable is null).Sum(r => r.SizeBytes);
            var unavailable = _rules.Count(r => r.Unavailable is not null);
            chip = $"{Fmt.Bytes(total)} found · scanned {_scannedAt:HH:mm} · {unavailable} rule(s) not applicable here";
            StatusKind = total > 1L << 30 ? RowStatus.Warning : RowStatus.Good;
        }
        if (!Owner.IsElevated) chip += " · standard user: administrator rules are disabled";
        StatusChip = chip;
    }

    protected override void UpdateSummary()
    {
        base.UpdateSummary();
        // What is ticked on screen is what --clean and the scheduled run use, so persist it as it changes.
        SaveSelection();
        var table = SelectedTab?.Table;
        if (table is null) return;

        if (SelectedTab == _advanced)
        {
            Warning = table.SelectedCount > 0
                ? "These files were matched by name. Nothing here knows whether an application still wants them — check the list before cleaning."
                : "";
            return;
        }

        var risky = table.SelectedRows.Select(r => r.Tag).OfType<CleanRule>()
            .Where(r => r.Safety != CleanSafety.Recommended).ToList();
        if (risky.Count == 0)
        {
            Warning = "";
            return;
        }
        var cautions = risky.Where(r => r.Caution.Length > 0).Select(r => r.Name + ": " + r.Caution).Take(3);
        Warning = $"{risky.Count} selected rule(s) go beyond Recommended. " + string.Join(" ", cautions);
    }

    // ==================================================================== commands
    protected override Task RunPrimaryAsync() => SelectedTab == _advanced ? SweepAsync() : ScanAsync();

    protected override void OnTabChanged(AppTab tab)
    {
        PrimaryLabel = tab == _advanced ? "Scan drives" : "Scan";
        OnPropertyChanged(nameof(PrimaryLabel));
    }

    /// <summary>Measures every rule, then rebuilds both rule tables keeping the current ticks.</summary>
    public Task ScanAsync()
    {
        var options = CurrentOptions();
        var selected = _common.Table.SelectedRows.Concat(_slimming.Table.SelectedRows)
            .Select(r => r.Tag).OfType<CleanRule>().Select(r => r.Id).ToHashSet();
        return Run("Disk Cleaner scan", "Resolving rules…", async (progress, ct) =>
        {
            await Task.Run(() => DiskCleanerService.Scan(_rules, options, progress, ct), ct);
            var total = _rules.Where(r => r.Unavailable is null).Sum(r => r.SizeBytes);
            return ActionResult.Success($"{Fmt.Bytes(total)} can be cleaned across {_rules.Count(r => r.Unavailable is null)} applicable rule(s).");
        }, after: () =>
        {
            _scannedAt = DateTime.Now;
            BuildRuleRows(_common, "common");
            BuildRuleRows(_slimming, "slimming");
            foreach (var tab in new[] { _common, _slimming })
                tab.Table.SelectWhere(r => r.Tag is CleanRule rule && selected.Contains(rule.Id) && rule.Unavailable is null);
            UpdateStatusChip();
            UpdateSummary();
            return Task.CompletedTask;
        });
    }

    /// <summary>Sweeps the ticked drives for the ticked file-type rules.</summary>
    public Task SweepAsync()
    {
        var drives = Targets.Where(t => t.IsChecked).Select(t => t.Key).ToList();
        var rules = _sweepRules.Where(r => r.Selected).ToList();
        var options = CurrentOptions();
        if (drives.Count == 0)
        {
            Owner.ShowBlade(BladeFactory.SweepRules(Owner, this));
            return Task.CompletedTask;
        }
        if (rules.Count == 0)
        {
            Owner.ShowBlade(BladeFactory.SweepRules(Owner, this));
            return Task.CompletedTask;
        }
        return Run("Advanced sweep of " + string.Join(", ", drives), "Starting the crawl…", async (progress, ct) =>
        {
            var found = await Task.Run(() => DiskCleanerService.Sweep(drives, rules, options, progress, ct), ct);
            _found.Clear();
            _found.AddRange(found);
            return ActionResult.Success($"{found.Count:N0} file(s) matched, {Fmt.Bytes(found.Sum(f => f.SizeBytes))} in total.");
        }, after: () =>
        {
            BuildSweepRows();
            UpdateSummary();
            return Task.CompletedTask;
        });
    }

    /// <summary>Cleans whatever is ticked on the current tab.</summary>
    public Task CleanSelectedAsync()
    {
        if (IsRunning) return Warn("A scan or clean is already running. Wait for it to finish first.");
        var tab = SelectedTab;
        if (tab is null) return Task.CompletedTask;
        SaveSelection();

        if (tab == _advanced)
        {
            var files = tab.Table.SelectedRows.Select(r => r.Tag).OfType<CleanFile>().ToList();
            if (files.Count == 0) return Warn("Nothing is selected in the advanced cleaner.");
            var bytes = files.Sum(f => f.SizeBytes);
            if (!Answered(Confirm($"Remove {files.Count:N0} file(s), {Fmt.Bytes(bytes)}?{HiddenNote(tab)}\n\n{ModeText(ModeScope.BackedUp)}"),
                    "Clean", $"{files.Count:N0} file(s), {Fmt.Bytes(bytes)} (advanced sweep), mode {ModeFromSetting()}")) return Task.CompletedTask;
            var options = CurrentOptions();
            return Run("Clean " + files.Count + " file(s)", "Removing files…", async (progress, ct) =>
            {
                var outcome = await Task.Run(() => DiskCleanerService.CleanFiles(files, options, progress, ct), ct);
                _lastOutcome = outcome;
                return new ActionResult(outcome.Problems.Count == 0, outcome.Summary + ProblemText(outcome));
            }, after: SweepAsync);
        }

        var rules = tab.Table.SelectedRows.Select(r => r.Tag).OfType<CleanRule>().Where(r => r.Unavailable is null).ToList();
        if (rules.Count == 0) return Warn("Nothing is selected. Tick at least one rule, or use Recommended.");
        var size = rules.Sum(r => r.SizeBytes);
        var risky = rules.Where(r => r.Safety != CleanSafety.Recommended).ToList();
        var text = $"Clean {rules.Count} rule(s), about {Fmt.Bytes(size)}?{HiddenNote(tab)}\n\n{ModeText(ScopeFor(rules))}";
        if (risky.Count > 0)
            text += "\n\nBeyond Recommended:\n" + string.Join("\n", risky.Take(8).Select(r => "• " + r.Name + (r.Caution.Length > 0 ? " — " + r.Caution : "")))
                    + (risky.Count > 8 ? $"\n… and {risky.Count - 8} more" : "");
        if (!Answered(Confirm(text), "Clean", $"{rules.Count} rule(s), {Fmt.Bytes(size)}" +
                (risky.Count > 0 ? $" ({risky.Count} beyond Recommended)" : "") + $", mode {ModeFromSetting()}"))
            return Task.CompletedTask;

        var opts = CurrentOptions();
        return Run("Disk Cleaner", "Cleaning…", async (progress, ct) =>
        {
            // Off the UI thread: most of a clean is synchronous work (deletes, handler purges, registry exports).
            var outcome = await Task.Run(() => DiskCleanerService.CleanAsync(rules, opts, progress, ct), ct);
            _lastOutcome = outcome;
            return new ActionResult(outcome.Problems.Count == 0, outcome.Summary + ProblemText(outcome));
        }, after: ScanAsync);
    }

    /// <summary>Cleans exactly one rule, from its blade.</summary>
    public Task CleanRuleAsync(CleanRule rule, BladeViewModel? blade)
    {
        if (rule.Unavailable is not null) return Warn(rule.Unavailable);
        if (IsRunning) return Warn("A scan or clean is already running. Wait for it to finish first.");
        var options = CurrentOptions();
        // Through Run, so the page's IsRunning gate covers it: a scan refilling rule.Hits, or a second clean stopping
        // the same services, must not overlap it.
        return Run("Clean " + rule.Name, "Cleaning…", async (progress, ct) =>
        {
            // Off the UI thread, as in CleanSelectedAsync.
            var outcome = await Task.Run(() => DiskCleanerService.CleanAsync(new[] { rule }, options, progress, ct), ct);
            _lastOutcome = outcome;
            return new ActionResult(outcome.Problems.Count == 0, outcome.Summary + ProblemText(outcome));
        }, after: ScanAsync, blade: blade);
    }

    /// <summary>Deletes exactly one swept file, from its blade.</summary>
    public Task CleanFileAsync(CleanFile file, BladeViewModel? blade)
    {
        var options = CurrentOptions();
        // Off the UI thread: the delete re-reads the file from the disk first, and that disk may be slow to answer.
        var task = Owner.StartTask("Delete " + file.Name, "Removing…", Glyph, "", "app|" + Key, (progress, ct) => Task.Run(() =>
        {
            var outcome = DiskCleanerService.CleanFiles(new[] { file }, options, progress, ct);
            _lastOutcome = outcome;
            return new ActionResult(outcome.Problems.Count == 0, outcome.Summary + ProblemText(outcome));
        }, ct), refreshSection: false, afterCompletion: () =>
        {
            _found.Remove(file);
            BuildSweepRows();
            UpdateSummary();
            return Task.CompletedTask;
        }, cancellable: false);
        blade?.AttachTask(task);
        return task.Completion;
    }

    /// <summary>Adds a path to the never-touch list from a rule or file blade.</summary>
    public void Exclude(string path)
    {
        var lines = _excludedFolders.Lines.ToList();
        if (lines.Contains(path, StringComparer.OrdinalIgnoreCase)) return;
        lines.Add(path);
        _excludedFolders.TextValue = string.Join(Environment.NewLine, lines);
        PersistSettings();
    }

    public void ToggleSweepRule(SweepRule rule, bool selected)
    {
        rule.Selected = selected;
        SaveSelection();
    }

    /// <summary>Which part of the cleaner a confirmation is about: under the default mode they treat files outside the profile differently.</summary>
    public enum ModeScope
    {
        /// <summary>Common rules: system caches outside the profile are deleted outright.</summary>
        Rules,

        /// <summary>The advanced sweep and Slimming rules: files outside the profile are copied to the Restore Center first.</summary>
        BackedUp,

        /// <summary>A selection or a scheduled run that covers both.</summary>
        Both
    }

    /// <summary>The scope a set of rules falls under: Slimming rules keep the Restore Center copy, the others do not.</summary>
    public static ModeScope ScopeFor(IReadOnlyCollection<CleanRule> rules)
    {
        var slimming = rules.Count(DiskCleanerService.IsSlimming);
        return slimming == 0 ? ModeScope.Rules : slimming == rules.Count ? ModeScope.BackedUp : ModeScope.Both;
    }

    public string ModeText(ModeScope scope = ModeScope.Rules) => ModeFromSetting() switch
    {
        DeleteMode.Backup => "Every file is copied to a restorable backup first (Restore Center) and then deleted, wherever it lives.",
        DeleteMode.Permanent => "Files are deleted permanently. Nothing is kept.",
        DeleteMode.Secure => "Files are overwritten once with zeros and then deleted. Nothing is kept.",
        _ => scope switch
        {
            ModeScope.BackedUp => "Files in your profile go to the Recycle Bin. Files outside it are copied to a restorable backup first " +
                                  "(Restore Center), then deleted.",
            ModeScope.Both => "Rule-based cleaning deletes system caches outright and sends files in your profile to the Recycle Bin; " +
                              "the advanced sweep and Slimming rules still copy out-of-profile files to the Restore Center first.",
            _ => "Files in your profile go to the Recycle Bin. System caches outside it (Windows Temp, Delivery Optimization, Prefetch, logs) " +
                 "are deleted permanently, with no backup copy."
        }
    };

    public DiskCleanerService.CleanOutcome? LastOutcome => _lastOutcome;
    public DateTime? ScannedAt => _scannedAt;

    private static string ProblemText(DiskCleanerService.CleanOutcome outcome) =>
        outcome.Problems.Count == 0 ? "" : "\n" + string.Join("\n", outcome.Problems.Take(5));

    /// <summary>Says so when the filter box or a column filter is hiding some of what is about to be cleaned.</summary>
    private static string HiddenNote(AppTab tab) => tab.Table.HiddenSelectedNote("cleaned");

    private Task Warn(string message)
    {
        MessageBox.Show(Application.Current?.MainWindow, message, "Disk Cleaner", MessageBoxButton.OK, MessageBoxImage.Information);
        return Task.CompletedTask;
    }

    private static bool Confirm(string text) =>
        MessageBox.Show(Application.Current?.MainWindow, text, "Disk Cleaner", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    /// <summary>Pre-selects one rule and shows its tab — used by the Storage page's "Clean now" redirect.</summary>
    public void PreselectRule(string ruleId)
    {
        var rule = _rules.FirstOrDefault(r => r.Id == ruleId);
        if (rule is null) return;
        var tab = rule.Tab == "slimming" ? _slimming : _common;
        SelectTab(tab);
        tab.Table.SelectWhere(r => r.Tag is CleanRule c && c.Id == ruleId);
        UpdateSummary();
    }

    /// <summary>Maps a Storage-page cleanup item onto the rule that replaced it.</summary>
    public static string? RuleForCleanupKey(string key) => key switch
    {
        "usertemp" => "win-user-temp",
        "wintemp" => "win-system-temp",
        "wuCache" => "slim-softwaredistribution",
        "prefetch" => "win-prefetch",
        "windowsold" => "win-handler-previous-installations",
        "crashdumps" => "win-crash-dumps",
        "thumbcache" => "win-thumbnail-cache",
        "deliveryopt" => "win-delivery-optimization",
        "recycle" => "win-recycle-bin",
        _ => null
    };
}
