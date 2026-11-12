using System.IO;
using System.Text;
using System.Windows;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;
using Microsoft.Win32;

namespace DeviceAdvisor.ViewModels.Apps;

/// <summary>
/// Duplicate Finder: same size, then the same hash of the first and last 64 KB, then — if you ask for it — every
/// byte. Hard links and reflinks are recognised as one file on disk and never offered for deletion, and nothing is
/// removed without going through the same Recycle Bin / backup rail as the rest of the apps.
/// </summary>
public sealed class DuplicateFinderPageViewModel : AppPageViewModel
{
    private readonly AppTab _groups;
    private readonly AppTab _empty;
    private DuplicateFinderService.Outcome? _outcome;

    private AppSetting _minSize = null!;
    private AppSetting _maxSize = null!;
    private AppSetting _typeFilter = null!;
    private AppSetting _exclusions = null!;
    private AppSetting _zeroByte = null!;
    private AppSetting _emptyFolders = null!;
    private AppSetting _hidden = null!;
    private AppSetting _appData = null!;
    private AppSetting _deleteMode = null!;
    private AppSetting _cryptographic = null!;

    private bool _settingsReady;
    private DupMode _mode = DupMode.Partial;
    private KeepRule _keepRule = KeepRule.NewestModified;
    private string _preferredFolder = "";

    public DuplicateFinderPageViewModel(MainViewModel owner)
        : base(owner, DuplicateFinderService.AppKey, "Duplicate Finder",
            "Find files that are copies of one another, decide which copy to keep, and reclaim the rest",
            "\uE8C8")
    {
        PrimaryLabel = "Scan";
        PrimaryGlyph = "\uE721";
        TargetLabel = "Folders to compare";

        _groups = AddTab(new AppTab("groups", "Duplicates",
            "Each coloured block is one set of identical files. Tick the copies to remove — the block header says what that would free.",
            new SelectableTableData("File", "Folder", "Size", "Modified", "Note")
            {
                ColumnWeights = new[] { 2.3, 2.2, 0.75, 1.0, 1.35 },
                TrimmedColumns = new[] { 1, 2, 3, 4 }
            })
        {
            EmptyText = "Add folders and press Scan."
        });

        _empty = AddTab(new AppTab("empty", "Empty folders",
            "Folders with nothing in them at all. Removing one is safe, but some applications recreate theirs.",
            new SelectableTableData("Folder", "Path", "Modified")
            {
                ColumnWeights = new[] { 1.4, 3.0, 1.0 },
                TrimmedColumns = new[] { 1, 2 }
            })
        {
            EmptyText = "Turn on \"Also list empty folders\" in Settings, then scan."
        });

        BuildTargets();
        BuildSettings();
        BuildChips();
        BuildTools();
        BuildActions();
        UpdateStatusChip();
        UpdateSummary();
    }

    // ==================================================================== construction
    private void BuildTargets()
    {
        var saved = DuplicateFinderService.SavedFolders();
        if (saved.Count == 0)
            saved = DuplicateFinderService.QuickAdds().Where(q => q.label is "Documents" or "Pictures" or "Downloads").Select(q => q.path).ToList();
        foreach (var folder in saved) AddFolderTarget(folder, true);

        TargetActions.Add(new BladeAction("Add folder\u2026", "\uE8F4", () =>
        {
            var dialog = new OpenFolderDialog { Title = "Choose a folder to compare", Multiselect = false };
            if (dialog.ShowDialog(Application.Current?.MainWindow) != true) return Task.CompletedTask;
            AddFolderTarget(dialog.FolderName, true);
            SaveFolders();
            return Task.CompletedTask;
        }));
        foreach (var (label, path) in DuplicateFinderService.QuickAdds())
        {
            var captured = path;
            TargetActions.Add(new BladeAction(label, "\uE8B7", () =>
            {
                AddFolderTarget(captured, true);
                SaveFolders();
                return Task.CompletedTask;
            }));
        }
        OnPropertyChanged(nameof(HasTargets));
        OnPropertyChanged(nameof(HasTargetActions));
        // The whole-drive shortcuts need the drive list, which is read off the UI thread (a drive can take as long as
        // it likes to answer) and added when it arrives.
        TargetsReady = LoadDriveActionsAsync();
    }

    /// <summary>Completes once the whole-drive shortcuts have been added (the screenshot harness waits on it).</summary>
    public Task TargetsReady { get; private set; } = Task.CompletedTask;

    private async Task LoadDriveActionsAsync()
    {
        List<DriveRow> drives;
        try
        {
            drives = await Task.Run(() => FileIndexService.Drives(includeNetwork: true));
        }
        catch
        {
            return;
        }
        foreach (var d in drives.Where(r => r.Root.Length > 0 && (r.Note is null || r.Type == DriveType.Network)).Take(6))
        {
            var captured = d.Root;
            TargetActions.Add(new BladeAction(d.Label + " (whole drive)", "\uEDA2", () =>
            {
                AddFolderTarget(captured, true);
                SaveFolders();
                return Task.CompletedTask;
            }));
        }
        OnPropertyChanged(nameof(HasTargets));
        OnPropertyChanged(nameof(HasTargetActions));
    }

    private void AddFolderTarget(string folder, bool isChecked)
    {
        if (folder.Length == 0) return;
        if (Targets.Any(t => string.Equals(t.Key.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) return;
        var target = new AppTarget(folder, folder, isChecked, "")
        {
            Remove = t =>
            {
                Targets.Remove(t);
                SaveFolders();
                OnPropertyChanged(nameof(HasTargets));
            }
        };
        target.Changed = SaveFolders;
        Targets.Add(target);
        NoteIfMissing(target, folder);
    }

    /// <summary>
    /// Marks a folder that is not there any more, asking off the UI thread: a saved folder on an offline NAS or a
    /// sleeping USB disk would otherwise freeze the page as it opens. A drive known not to respond is not asked at all.
    /// </summary>
    private static void NoteIfMissing(AppTarget target, string folder)
    {
        if (VolumeHealth.IsDead(folder))
        {
            target.Note = "on a drive that is not responding";
            return;
        }
        var dispatcher = Application.Current?.Dispatcher;
        _ = Task.Run(() =>
        {
            bool exists;
            try
            {
                exists = Directory.Exists(folder);
            }
            catch
            {
                exists = true;
            }
            if (exists) return;
            if (dispatcher is null) target.Note = "this folder is not there any more";
            else dispatcher.BeginInvoke(() => target.Note = "this folder is not there any more");
        });
    }

    /// <summary>
    /// Adds a folder to the target bar without writing anything to the saved settings. Used by the screenshot
    /// harness and the self-test, which work on a seeded tree and must leave the user's own folder list alone.
    /// </summary>
    public void AddSeedFolder(string folder)
    {
        _settingsReady = false;
        AddFolderTarget(folder, true);
        OnPropertyChanged(nameof(HasTargets));
    }

    private void SaveFolders()
    {
        if (!_settingsReady) return;
        DuplicateFinderService.SaveFolders(Targets.Select(t => t.Key));
        AppSettingsStore.SetList(Key, "checked", Targets.Where(t => t.IsChecked).Select(t => t.Key));
        AppSettingsStore.Save();
    }

    private void BuildSettings()
    {
        _minSize = AddSetting(new AppSetting("minSize", "Smallest file to compare",
            "Anything under this is skipped. The default of 1 KB keeps thousands of tiny identical stubs out of the way.",
            AppSettingKind.Text)
        {
            Placeholder = "1kb"
        });
        _minSize.TextValue = AppSettingsStore.GetString(Key, "minSize", "1kb");

        _maxSize = AddSetting(new AppSetting("maxSize", "Largest file to compare",
            "Leave empty for no limit. Useful when a folder holds disk images you do not want read end to end.",
            AppSettingKind.Text)
        {
            Placeholder = "(no limit)"
        });
        _maxSize.TextValue = AppSettingsStore.GetString(Key, "maxSize", "");

        _typeFilter = AddSetting(new AppSetting("typeFilter", "File types",
            "One of the built-in groups, or your own masks separated by semicolons (*.psd;*.raw).", AppSettingKind.Choice)
        {
            Options = { "All", "Pictures", "Video", "Audio", "Documents", "Archives", "Custom masks\u2026" }
        });
        _typeFilter.Choice = AppSettingsStore.GetString(Key, "typeFilter", "All");

        _exclusions = AddSetting(new AppSetting("exclusions", "Folders never compared",
            "One full path per line. Windows, Program Files and WinSxS are always excluded, and the folder names " +
            string.Join(", ", DuplicateFinderService.DefaultExcludedNames) + " are stepped over wherever they appear.",
            AppSettingKind.Text)
        {
            Placeholder = @"C:\Users\me\Backups"
        });
        var savedExclusions = AppSettingsStore.GetList(Key, "exclusions");
        _exclusions.TextValue = savedExclusions.Count > 0 ? string.Join(Environment.NewLine, savedExclusions) : "";

        _appData = AddSetting(new AppSetting("excludeAppData", "Also skip AppData",
            "Application caches are full of legitimate copies. Off by default, because that is also where a lot of wasted space hides.",
            AppSettingKind.Bool));
        _appData.BoolValue = AppSettingsStore.GetBool(Key, "excludeAppData", true);

        _zeroByte = AddSetting(new AppSetting("zeroByte", "Also list 0-byte files",
            "Empty files are all identical to one another, so they are kept separate from the real duplicates.", AppSettingKind.Bool));
        _zeroByte.BoolValue = AppSettingsStore.GetBool(Key, "zeroByte", false);

        _emptyFolders = AddSetting(new AppSetting("emptyFolders", "Also list empty folders",
            "Folders with nothing in them, on their own tab.", AppSettingKind.Bool));
        _emptyFolders.BoolValue = AppSettingsStore.GetBool(Key, "emptyFolders", false);

        _hidden = AddSetting(new AppSetting("includeHidden", "Include hidden and system files", "", AppSettingKind.Bool));
        _hidden.BoolValue = AppSettingsStore.GetBool(Key, "includeHidden", false);

        _cryptographic = AddSetting(new AppSetting("cryptographic", "Use SHA-256 for full comparison",
            "XxHash128 is the default: far faster and more than strong enough to tell two of your files apart. " +
            "Choose SHA-256 if you would rather have a cryptographic digest.", AppSettingKind.Bool));
        _cryptographic.BoolValue = AppSettingsStore.GetBool(Key, "cryptographic", false);

        _deleteMode = AddSetting(new AppSetting("deleteMode", "How copies are removed",
            "Recycle Bin inside your profile and a restorable backup outside it (the default), a backup either way, or a permanent delete.",
            AppSettingKind.Choice)
        {
            Options = { "Recycle Bin / backup", "Backup then delete", "Permanent delete" }
        });
        _deleteMode.Choice = AppSettingsStore.GetString(Key, "deleteMode", "Recycle Bin / backup");

        _mode = AppSettingsStore.GetString(Key, "mode", nameof(DupMode.Partial)) switch
        {
            nameof(DupMode.NameAndSize) => DupMode.NameAndSize,
            nameof(DupMode.Full) => DupMode.Full,
            _ => DupMode.Partial
        };
        _settingsReady = true;
    }

    private void BuildChips()
    {
        foreach (var (mode, label) in new[]
                 {
                     (DupMode.NameAndSize, "Name + size"),
                     (DupMode.Partial, "Partial content"),
                     (DupMode.Full, "Full content")
                 })
        {
            var captured = mode;
            Chips.Add(new AppChip(mode.ToString(), label, chip =>
            {
                _mode = captured;
                foreach (var c in Chips) c.IsActive = c.Key == chip.Key;
                AppSettingsStore.Set(Key, "mode", captured.ToString());
                AppSettingsStore.Save();
                UpdateStatusChip();
                UpdateSummary();
            })
            {
                IsActive = mode == _mode
            });
        }
        OnPropertyChanged(nameof(HasChips));
    }

    private void BuildTools()
    {
        _groups.Tools.Add(new BladeAction("Keep newest modified", "\uE81C", () => KeepOne(KeepRule.NewestModified), isPrimary: true));
        _groups.Tools.Add(new BladeAction("Keep oldest modified", "\uE823", () => KeepOne(KeepRule.OldestModified)));
        _groups.Tools.Add(new BladeAction("Keep shortest path", "\uE8B7", () => KeepOne(KeepRule.ShortestPath)));
        _groups.Tools.Add(new BladeAction("Keep one\u2026", "\uE71C", () =>
        {
            Owner.ShowBlade(BladeFactory.KeepRules(Owner, this));
            return Task.CompletedTask;
        }));
        _groups.Tools.Add(new BladeAction("Invert", "\uE895", () =>
        {
            var table = _groups.Table;
            var chosen = table.SelectedRows.ToHashSet();
            table.SelectWhere(r => !chosen.Contains(r));
            UpdateSummary();
            return Task.CompletedTask;
        }));
        _groups.Tools.Add(new BladeAction("Select none", "\uE739", () =>
        {
            _groups.Table.SelectWhere(_ => false);
            UpdateSummary();
            return Task.CompletedTask;
        }));

        _empty.Tools.Add(new BladeAction("Select all", "\uE762", () =>
        {
            _empty.Table.SelectWhere(_ => true);
            UpdateSummary();
            return Task.CompletedTask;
        }));
        _empty.Tools.Add(new BladeAction("Select none", "\uE739", () =>
        {
            _empty.Table.SelectWhere(_ => false);
            UpdateSummary();
            return Task.CompletedTask;
        }));
    }

    private void BuildActions()
    {
        Actions.Add(new BladeAction("Delete selected", "\uE74D", DeleteSelectedAsync, isPrimary: true, isDestructive: true));
        Actions.Add(new BladeAction("Export\u2026", "\uEDE1", ExportAsync));
        Actions.Add(new BladeAction("Restore Center", "\uE777", () =>
        {
            Owner.ShowBlade(BladeFactory.RestoreCenter(Owner));
            return Task.CompletedTask;
        }));
        Actions.Add(new BladeAction("Action log", "\uE7C3", () =>
        {
            Owner.ShowBlade(BladeFactory.ActionLogBlade(Owner));
            return Task.CompletedTask;
        }));
    }

    protected override void PersistSettings()
    {
        if (!_settingsReady) return;
        AppSettingsStore.Set(Key, "minSize", _minSize.TextValue);
        AppSettingsStore.Set(Key, "maxSize", _maxSize.TextValue);
        AppSettingsStore.Set(Key, "typeFilter", _typeFilter.Choice);
        AppSettingsStore.Set(Key, "excludeAppData", _appData.BoolValue);
        AppSettingsStore.Set(Key, "zeroByte", _zeroByte.BoolValue);
        AppSettingsStore.Set(Key, "emptyFolders", _emptyFolders.BoolValue);
        AppSettingsStore.Set(Key, "includeHidden", _hidden.BoolValue);
        AppSettingsStore.Set(Key, "cryptographic", _cryptographic.BoolValue);
        AppSettingsStore.Set(Key, "deleteMode", _deleteMode.Choice);
        AppSettingsStore.SetList(Key, "exclusions", _exclusions.Lines);
        AppSettingsStore.Save();
        UpdateStatusChip();
    }

    public DuplicateFinderService.Options CurrentOptions()
    {
        var options = new DuplicateFinderService.Options
        {
            Folders = Targets.Where(t => t.IsChecked).Select(t => t.Key).ToList(),
            ExcludedFolders = _exclusions.Lines.ToList(),
            Mode = _mode,
            IncludeZeroByte = _zeroByte.BoolValue,
            FindEmptyFolders = _emptyFolders.BoolValue,
            IncludeHidden = _hidden.BoolValue,
            Cryptographic = _cryptographic.BoolValue,
            TypeFilter = _typeFilter.Choice == "Custom masks\u2026"
                ? AppSettingsStore.GetString(Key, "customMasks", "*.*")
                : _typeFilter.Choice,
            DeleteMode = _deleteMode.Choice switch
            {
                "Backup then delete" => DeleteMode.Backup,
                "Permanent delete" => DeleteMode.Permanent,
                _ => DeleteMode.RecycleBin
            }
        };
        // Skipping AppData is a default, not a veto: a folder you picked yourself that happens to live under
        // AppData is still the folder you asked to compare.
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (_appData.BoolValue && appData.Length > 0 &&
            !options.Folders.Any(f => f.TrimEnd('\\').StartsWith(appData, StringComparison.OrdinalIgnoreCase)))
            options.ExcludedFolders.Add(appData);
        options.MinSize = ParseSize(_minSize.TextValue, 1024);
        options.MaxSize = ParseSize(_maxSize.TextValue, long.MaxValue);
        return options;
    }

    private static long ParseSize(string text, long fallback)
    {
        if (text.Trim().Length == 0) return fallback;
        try
        {
            return SearchQuery.ParseSizeText(text);
        }
        catch
        {
            return fallback;
        }
    }

    // ==================================================================== scanning
    protected override Task RunPrimaryAsync() => ScanAsync();

    public Task ScanAsync()
    {
        var options = CurrentOptions();
        if (options.Folders.Count == 0)
        {
            MessageBox.Show(Application.Current?.MainWindow, "Add at least one folder to compare.", "Duplicate Finder",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return Task.CompletedTask;
        }
        return Run("Duplicate scan of " + options.Folders.Count + " folder(s)",
            DuplicateFinderService.ModeText(options.Mode),
            async (progress, ct) =>
            {
                var outcome = await Task.Run(() => DuplicateFinderService.Scan(options, progress, ct), ct);
                _outcome = outcome;
                return new ActionResult(outcome.Problems.Count == 0,
                    outcome.Summary + " in " + Fmt.Duration(outcome.Elapsed)
                    + (outcome.UsedIndex ? " (from the NTFS index)" : "")
                    + (outcome.Problems.Count > 0 ? "\n" + string.Join("\n", outcome.Problems.Take(5)) : ""));
            }, after: () =>
            {
                BuildRows();
                UpdateStatusChip();
                UpdateSummary();
                // The folder list has done its job; fold it away so the groups lead the page.
                TargetsCollapsed = true;
                return Task.CompletedTask;
            });
    }

    private void BuildRows()
    {
        var table = _groups.Table;
        table.Clear();
        if (_outcome is not null)
        {
            foreach (var group in _outcome.Groups)
            {
                var name = group.Files.FirstOrDefault()?.Name ?? group.Key;
                var header = table.AddGroup(group.Key, name);
                header.Band = group.Band;
                // The header speaks in the same columns as its rows, so the block totals line up under them.
                header.Cells = new[]
                {
                    name,
                    $"{group.DistinctCount} copies" + (group.LinkCount > 0 ? $" · {group.LinkCount} hard link(s)" : ""),
                    Fmt.Bytes(group.SizeBytes),
                    "",
                    Fmt.Bytes(group.ReclaimableBytes) + " reclaimable"
                };
                foreach (var file in group.Files)
                {
                    table.Add(new SelectableRow(file, file.IsSameFile ? RowStatus.Info : RowStatus.None,
                        file.Name, file.Folder, Fmt.Bytes(file.SizeBytes),
                        file.Modified == DateTime.MinValue ? "" : Fmt.DateTime(file.Modified),
                        file.IsSameFile ? "Hard link to a copy above — deleting it frees nothing" : "")
                    {
                        GroupKey = group.Key,
                        Band = group.Band,
                        Bytes = file.SizeBytes,
                        IsSelectable = !file.IsSameFile,
                        DisabledReason = file.IsSameFile ? "This is a second name for a file already in this group." : null
                    });
                }
            }
            table.RecomputeGroups();
        }
        table.Notify();
        _groups.NotifyEmpty();

        var emptyTable = _empty.Table;
        emptyTable.Clear();
        if (_outcome is not null)
            foreach (var folder in _outcome.EmptyFolders.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
                emptyTable.Add(new SelectableRow(folder, RowStatus.Info, folder.Name, folder.Path, Fmt.DateTime(folder.Modified)));
        emptyTable.Notify();
        _empty.NotifyEmpty();
    }

    // ==================================================================== selection
    private Task KeepOne(KeepRule rule)
    {
        _keepRule = rule;
        if (_outcome is null) return Task.CompletedTask;
        DuplicateFinderService.FillCreationTimes(_outcome.Groups.SelectMany(g => g.Files));
        var surplus = new HashSet<DupFile>();
        foreach (var group in _outcome.Groups)
            foreach (var file in DuplicateFinderService.Surplus(group, rule, _preferredFolder))
                surplus.Add(file);
        _groups.Table.SelectWhere(r => r.Tag is DupFile f && surplus.Contains(f));
        UpdateSummary();
        return Task.CompletedTask;
    }

    /// <summary>Applies a keep rule chosen in the blade, optionally preferring one folder's copies.</summary>
    public Task ApplyKeepRule(KeepRule rule, string preferredFolder)
    {
        _preferredFolder = preferredFolder;
        return KeepOne(rule);
    }

    public KeepRule CurrentKeepRule => _keepRule;
    public string PreferredFolder => _preferredFolder;
    public DuplicateFinderService.Outcome? Outcome => _outcome;
    public DupMode Mode => _mode;

    public IReadOnlyList<string> FolderChoices => _outcome is null
        ? Array.Empty<string>()
        : _outcome.Groups.SelectMany(g => g.Files).Select(f => f.Folder).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(30).ToList();

    protected override void UpdateSummary()
    {
        var table = SelectedTab?.Table;
        if (table is null) return;

        if (SelectedTab == _empty)
        {
            SummaryText = table.SelectedCount == 0 ? "Nothing selected" : $"{table.SelectedCount:N0} empty folder(s) selected";
            SummaryDetail = $"{table.ItemCount:N0} empty folder(s) found";
            Warning = "";
            return;
        }

        var selected = table.SelectedRows.Select(r => r.Tag).OfType<DupFile>().ToList();
        var bytes = selected.Sum(f => f.SizeBytes);
        SummaryText = selected.Count == 0
            ? _outcome is null ? "Not scanned yet" : $"{_outcome.Groups.Count:N0} group(s) · {_outcome.FileCount:N0} file(s) · {Fmt.Bytes(_outcome.Reclaimable)} reclaimable"
            : $"{selected.Count:N0} copy(s) selected · {Fmt.Bytes(bytes)}";
        SummaryDetail = _outcome is null
            ? "Add folders, choose how to compare, then Scan."
            : $"{_outcome.Scanned:N0} file(s) scanned · {_outcome.Compared:N0} shared a size · {_outcome.Hashed:N0} hashed"
              + (_outcome.Links > 0 ? $" · {_outcome.Links:N0} hard link(s) left alone" : "");

        // The one mistake this app can make for you: selecting every copy of something.
        var wiped = WholeGroupsSelected(selected);
        Warning = wiped.Count > 0
            ? $"{wiped.Count} group(s) would lose every copy: " + string.Join(", ", wiped.Take(3).Select(g => g.Files.First().Name))
              + (wiped.Count > 3 ? " and others" : "") + ". Leave one row of each block unticked."
            : "";
    }

    /// <summary>
    /// Puts a set of results on the page without running a scan. Used by the self-test, which seeds its own tree
    /// and then checks that the page groups, selects and warns about it the way a real scan would.
    /// </summary>
    public void AdoptOutcome(DuplicateFinderService.Outcome outcome)
    {
        _outcome = outcome;
        BuildRows();
        UpdateStatusChip();
        UpdateSummary();
    }

    /// <summary>Groups where every distinct copy is ticked — deleting that selection would leave nothing.</summary>
    public List<DupGroup> WholeGroupsSelected(IReadOnlyList<DupFile> selected)
    {
        if (_outcome is null || selected.Count == 0) return new List<DupGroup>();
        var chosen = selected.ToHashSet();
        return _outcome.Groups
            .Where(g => g.DistinctCount > 0 && g.Files.Where(f => !f.IsSameFile).All(chosen.Contains))
            .ToList();
    }

    // ==================================================================== deleting
    private Task DeleteSelectedAsync()
    {
        if (SelectedTab == _empty) return DeleteEmptyAsync();
        var selected = _groups.Table.SelectedRows.Select(r => r.Tag).OfType<DupFile>().Where(f => !f.IsSameFile).ToList();
        if (selected.Count == 0)
            return Warn("Nothing is selected. Use one of the \"Keep\" buttons to tick every copy but one.");

        var wiped = WholeGroupsSelected(selected);
        var bytes = selected.Sum(f => f.SizeBytes);
        var options = CurrentOptions();
        // Ticked rows the search box or a column filter hides are deleted too; say so (Keep and Invert work on the whole table).
        var text = $"Remove {selected.Count:N0} copy(s), {Fmt.Bytes(bytes)}?{_groups.Table.HiddenSelectedNote("removed")}\n\n{ModeText()}";
        if (wiped.Count > 0)
            text += $"\n\nWARNING: {wiped.Count} group(s) would lose every copy, including:\n"
                    + string.Join("\n", wiped.Take(5).Select(g => "• " + g.Files.First().Name));
        if (!Answered(MessageBox.Show(Application.Current?.MainWindow, text, "Duplicate Finder",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes,
                "Delete", $"{selected.Count:N0} copy(s), {Fmt.Bytes(bytes)}" + (wiped.Count > 0 ? $", {wiped.Count} group(s) losing every copy" : "") +
                          $", mode {_deleteMode.Choice}"))
            return Task.CompletedTask;

        var gone = new List<DupFile>();
        return Run("Removing " + selected.Count + " copy(s)", "Removing…", async (progress, ct) =>
        {
            var outcome = await Task.Run(() =>
            {
                var result = DuplicateFinderService.Delete(selected, options, progress, ct);
                gone.AddRange(Gone(selected)); // asked here, off the UI thread, not when the rows are pruned
                return result;
            }, ct);
            return new ActionResult(outcome.Problems.Count == 0,
                outcome.Summary + (outcome.Problems.Count > 0 ? "\n" + string.Join("\n", outcome.Problems.Take(5)) : ""));
        }, after: () =>
        {
            Prune(gone);
            return Task.CompletedTask;
        });
    }

    private Task DeleteEmptyAsync()
    {
        var folders = _empty.Table.SelectedRows.Select(r => r.Tag).OfType<EmptyFolderItem>().ToList();
        if (folders.Count == 0) return Warn("Tick the empty folders to remove first.");
        if (!Answered(MessageBox.Show(Application.Current?.MainWindow,
                $"Remove {folders.Count:N0} empty folder(s)?{_empty.Table.HiddenSelectedNote("removed")}\n\nThey contain nothing, so nothing can be lost — but some applications recreate theirs.",
                "Duplicate Finder", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes,
                "Delete", $"{folders.Count:N0} empty folder(s)"))
            return Task.CompletedTask;
        var options = CurrentOptions();
        var goneFolders = new HashSet<EmptyFolderItem>();
        // Off the UI thread: removing folders, and asking which ones are gone, is file-system I/O that a slow share or a
        // sleeping drive can hold for as long as it likes. Only the list is updated on the UI thread afterwards.
        return Run("Removing " + folders.Count + " empty folder(s)", "Removing…", (progress, ct) => Task.Run(() =>
        {
            var (removed, problems) = DuplicateFinderService.DeleteEmptyFolders(folders, options, ct);
            foreach (var f in folders)
                if (!VolumeHealth.IsDead(f.Path) && !Directory.Exists(f.Path))
                    goneFolders.Add(f);
            return new ActionResult(problems.Count == 0,
                $"{removed:N0} folder(s) removed." + (problems.Count > 0 ? "\n" + string.Join("\n", problems.Take(5)) : ""));
        }, ct), after: () =>
        {
            if (_outcome is not null) _outcome.EmptyFolders.RemoveAll(goneFolders.Contains);
            BuildRows();
            UpdateSummary();
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// The files among <paramref name="files"/> that are really gone. It asks the file system, so it is only ever called
    /// off the UI thread; a file on a drive that has stopped responding is not asked about, and counts as still there.
    /// </summary>
    private static List<DupFile> Gone(IEnumerable<DupFile> files) =>
        files.Where(f => !VolumeHealth.IsDead(f.Path) && !File.Exists(f.Path)).ToList();

    /// <summary>
    /// Takes files already confirmed gone (see <see cref="Gone"/>) out of the results without re-running the scan. No
    /// file-system I/O here: this runs on the UI thread.
    /// </summary>
    private void Prune(IEnumerable<DupFile> gone)
    {
        if (_outcome is null) return;
        foreach (var file in gone)
            foreach (var group in _outcome.Groups)
                group.Files.Remove(file);
        _outcome.Groups.RemoveAll(g => g.DistinctCount < 2);
        BuildRows();
        UpdateSummary();
    }

    public Task DeleteOne(DupFile file, BladeViewModel? blade)
    {
        var options = CurrentOptions();
        var gone = new List<DupFile>();
        // Off the UI thread, like the multi-select delete: the delete now also checks the copy being kept, which may be on
        // a slow share or a sleeping drive, and the window must not wait for it.
        var task = Owner.StartTask("Delete " + file.Name, "Removing…", Glyph, "", "app|" + Key, (progress, ct) => Task.Run(() =>
        {
            var outcome = DuplicateFinderService.Delete(new[] { file }, options, progress, ct);
            gone.AddRange(Gone(new[] { file }));
            return new ActionResult(outcome.Problems.Count == 0,
                outcome.Summary + (outcome.Problems.Count > 0 ? "\n" + string.Join("\n", outcome.Problems.Take(3)) : ""));
        }, ct), refreshSection: false, afterCompletion: () =>
        {
            Prune(gone);
            return Task.CompletedTask;
        }, cancellable: false);
        blade?.AttachTask(task);
        return task.Completion;
    }

    public string ModeText() => _deleteMode.Choice switch
    {
        "Backup then delete" => "Every copy is copied into a restorable backup run first (Restore Center), then deleted.",
        "Permanent delete" => "Copies are deleted permanently. Nothing is kept.",
        _ => "Copies inside your profile go to the Recycle Bin; anything outside it is copied to a restorable backup first."
    };

    // ==================================================================== export
    private Task ExportAsync()
    {
        if (_outcome is null || _outcome.Groups.Count == 0) return Warn("There is nothing to export yet.");
        var save = new SaveFileDialog
        {
            Title = "Export the duplicate groups",
            Filter = "Comma-separated values (*.csv)|*.csv",
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = "Duplicates-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".csv",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (save.ShowDialog(Application.Current?.MainWindow) != true) return Task.CompletedTask;
        try
        {
            File.WriteAllText(save.FileName, Export(_outcome), Encoding.UTF8);
            Owner.ShowStatus(_outcome.Groups.Count.ToString("N0") + " group(s) exported to " + save.FileName);
        }
        catch (Exception ex)
        {
            Owner.ShowStatus("The export failed: " + ex.Message, isError: true);
        }
        return Task.CompletedTask;
    }

    public static string Export(DuplicateFinderService.Outcome outcome)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Group,Copies,SizeBytes,ReclaimableBytes,Path,Modified,SameFileAsAnotherRow");
        var n = 0;
        foreach (var group in outcome.Groups)
        {
            n++;
            foreach (var file in group.Files)
                sb.AppendLine(string.Join(",", n, group.DistinctCount, group.SizeBytes, group.ReclaimableBytes,
                    "\"" + file.Path.Replace("\"", "\"\"") + "\"",
                    file.Modified == DateTime.MinValue ? "" : file.Modified.ToString("yyyy-MM-dd HH:mm"),
                    file.IsSameFile ? "yes" : "no"));
        }
        return sb.ToString();
    }

    // ==================================================================== status
    private void UpdateStatusChip()
    {
        var chosen = Targets.Where(t => t.IsChecked).Select(t => t.Label).ToList();
        TargetSummary = chosen.Count == 0
            ? "no folders chosen"
            : string.Join(", ", chosen.Take(2)) + (chosen.Count > 2 ? $" and {chosen.Count - 2} more" : "");

        var folders = Targets.Count(t => t.IsChecked);
        var mode = _mode switch
        {
            DupMode.NameAndSize => "Name + size",
            DupMode.Full => "Full content",
            _ => "Partial content"
        };
        var chip = _outcome is null
            ? $"{folders} folder(s) · {mode} · not scanned yet"
            : $"{_outcome.Groups.Count:N0} group(s) · {Fmt.Bytes(_outcome.Reclaimable)} reclaimable · {mode}"
              + (_outcome.UsedIndex ? " · from the NTFS index" : "");
        StatusChip = chip;
        StatusKind = _outcome is null ? RowStatus.Info : _outcome.Reclaimable > 1L << 30 ? RowStatus.Warning : RowStatus.Good;
    }

    private Task Warn(string message)
    {
        MessageBox.Show(Application.Current?.MainWindow, message, "Duplicate Finder", MessageBoxButton.OK, MessageBoxImage.Information);
        return Task.CompletedTask;
    }
}
