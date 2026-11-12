using System.IO;
using System.Text;
using System.Windows;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;
using Microsoft.Win32;

namespace DeviceAdvisor.ViewModels.Apps;

/// <summary>
/// Quick Search: type and the answer is already there. Every chosen drive is read straight out of its master file
/// table into memory, so a search is a scan of a name pool rather than a walk of the disk; folders and volumes the
/// index cannot reach are crawled instead and say so.
/// </summary>
public sealed class QuickSearchPageViewModel : AppPageViewModel
{
    public const string PageKey = "app-search";

    private readonly AppTab _results;
    private readonly List<SearchHit> _hits = new();
    private CancellationTokenSource? _searchCts;

    private AppSetting _metadataSetting = null!;
    private AppSetting _hiddenSetting = null!;
    private AppSetting _excludedSetting = null!;
    private AppSetting _capSetting = null!;
    private AppSetting _hotkeySetting = null!;
    private AppSetting _liveSetting = null!;

    private bool _settingsReady;
    private string _bucket = "All";
    private SearchResult? _last;
    private DateTime _indexedAt;

    public QuickSearchPageViewModel(MainViewModel owner)
        : base(owner, PageKey, "Quick Search",
            "Find any file on this device as you type, from an index of the whole volume rather than a search of it",
            "\uE721")
    {
        PrimaryLabel = "Build index";
        PrimaryGlyph = "\uE895";
        TargetLabel = "Where to look";
        HasSearchBox = true;
        SearchPlaceholder = "Search every indexed drive — try  *.pdf   ext:jpg;png   size:>100mb   dm:today";

        _results = AddTab(new AppTab("results", "Results",
            "Every match, newest index first. Double-click a row for its details and actions.",
            new SelectableTableData("Name", "Path", "Size", "Type", "Modified")
            {
                ColumnWeights = new[] { 1.8, 2.6, 0.7, 0.9, 1.0 },
                TrimmedColumns = new[] { 1, 2, 3, 4 }
            })
        {
            EmptyText = "Build the index, then start typing."
        });

        BuildTargets();
        BuildSettings();
        BuildChips();
        BuildActions();
        UpdateStatusChip();
        UpdateSummary();
    }

    /// <summary>The page has its own large search box, so the command bar's table filter would only get in the way.</summary>
    public override bool ShowSearch => false;

    // ==================================================================== construction
    private void BuildTargets()
    {
        var saved = AppSettingsStore.GetList(PageKey, "roots");
        foreach (var folder in AppSettingsStore.GetList(PageKey, "folders")) AddFolderTarget(folder, saved.Count == 0 || saved.Contains(folder, StringComparer.OrdinalIgnoreCase));

        TargetActions.Add(new BladeAction("Add folder\u2026", "\uE8F4", () =>
        {
            var dialog = new OpenFolderDialog { Title = "Choose a folder to index", Multiselect = false };
            if (dialog.ShowDialog(Application.Current?.MainWindow) != true) return Task.CompletedTask;
            AddFolderTarget(dialog.FolderName, true);
            SaveRoots();
            return IndexAsync();
        }));
        TargetActions.Add(new BladeAction("Rebuild index", "\uE72C", () => IndexAsync(rebuild: true), isDestructive: false));
        TargetActions.Add(new BladeAction("Query syntax", "\uE897", () =>
        {
            Owner.ShowBlade(BladeFactory.SearchSyntax(Owner, this));
            return Task.CompletedTask;
        }));
        OnPropertyChanged(nameof(HasTargets));
        OnPropertyChanged(nameof(HasTargetActions));

        // The drives are listed off the UI thread and added when they are known: asking a drive what it is can take
        // as long as the drive likes (a sleeping USB disk, a mapped share whose server is offline), and the page must
        // open at once regardless. The folders above are already in place.
        TargetsReady = LoadDriveTargetsAsync(saved);
    }

    /// <summary>Completes once the drive list has been read and shown (the screenshot harness waits on it).</summary>
    public Task TargetsReady { get; private set; } = Task.CompletedTask;

    private bool _drivesListed;

    private async Task LoadDriveTargetsAsync(List<string> saved)
    {
        List<DriveRow> drives;
        try
        {
            drives = await Task.Run(() => FileIndexService.Drives(includeNetwork: true));
        }
        catch
        {
            drives = new List<DriveRow>();
        }
        var at = 0;
        foreach (var d in drives)
        {
            if (Targets.Any(t => string.Equals(t.Key.TrimEnd('\\'), d.Root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) continue;
            var ntfs = d.Ntfs && d.Type != DriveType.Network;
            var detail = d.Note ?? $"{d.FileSystem} · {Fmt.Bytes(d.Size)}, {Fmt.Bytes(d.Free)} free";
            var target = new AppTarget(d.Root, d.Label, saved.Count > 0 ? saved.Contains(d.Root, StringComparer.OrdinalIgnoreCase) : ntfs, detail)
            {
                Note = d.Type == DriveType.Network ? "Crawled — network drives have no local change journal"
                    : d.Note == "not responding" ? "Not responding — reconnect it, then choose Rebuild index"
                    : d.Note is not null ? "Did not answer when this list was made — it may be asleep"
                    : ntfs ? Owner.IsElevated ? "" : "Crawled — run as administrator for the instant NTFS index"
                    : "Crawled — " + (d.FileSystem.Length > 0 ? d.FileSystem : "this file system") + " has no change journal"
            };
            target.Changed = SaveRoots;
            Targets.Insert(at++, target); // drives first, then the folders added by hand
        }
        _drivesListed = true;
        OnPropertyChanged(nameof(HasTargets));
        UpdateStatusChip();
    }

    private void AddFolderTarget(string folder, bool isChecked)
    {
        if (folder.Length == 0 || Targets.Any(t => string.Equals(t.Key.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) return;
        var target = new AppTarget(folder, folder, isChecked, "folder · crawled")
        {
            Remove = t =>
            {
                Targets.Remove(t);
                SaveRoots();
                OnPropertyChanged(nameof(HasTargets));
            }
        };
        target.Changed = SaveRoots;
        Targets.Add(target);
    }

    private void SaveRoots()
    {
        var roots = Targets.Where(t => t.IsChecked).Select(t => t.Key).ToList();
        // Until the drive list has arrived, the drives ticked last time are not in the list yet: keep them.
        if (!_drivesListed)
            roots = roots.Union(AppSettingsStore.GetList(PageKey, "roots").Where(r => r.TrimEnd('\\').Length == 2), StringComparer.OrdinalIgnoreCase).ToList();
        AppSettingsStore.SetList(PageKey, "roots", roots);
        AppSettingsStore.SetList(PageKey, "folders", Targets.Where(t => t.CanRemove).Select(t => t.Key));
        AppSettingsStore.Save();
    }

    private void BuildSettings()
    {
        _metadataSetting = AddSetting(new AppSetting("indexMetadata", "Index sizes and dates",
            "Reads every file's size and modified date out of $MFT when the index is built, so size: and dm: searches work everywhere and " +
            "the columns are filled at once. Adds a few seconds to the build. With this off, sizes and dates are fetched for the rows on screen only.",
            AppSettingKind.Bool));
        _metadataSetting.BoolValue = AppSettingsStore.GetBool(PageKey, "indexMetadata", true);

        _hiddenSetting = AddSetting(new AppSetting("includeHidden", "Show hidden and system files",
            "Hidden files are indexed either way; this decides whether they appear in results.", AppSettingKind.Bool));
        _hiddenSetting.BoolValue = AppSettingsStore.GetBool(PageKey, "includeHidden", true);

        _liveSetting = AddSetting(new AppSetting("liveUpdates", "Keep the index live",
            "Follows the volume's change journal in the background so a file created a second ago is already findable. " +
            "Folders indexed by crawl use a FileSystemWatcher instead.", AppSettingKind.Bool));
        _liveSetting.BoolValue = AppSettingsStore.GetBool(PageKey, "liveUpdates", true);

        _capSetting = AddSetting(new AppSetting("resultCap", "Rows to show",
            "A search that matches more than this still counts them all — only the list is cut, and it says so.",
            AppSettingKind.Choice)
        {
            Options = { "1,000", "5,000", "20,000", "100,000" }
        });
        _capSetting.Choice = AppSettingsStore.GetString(PageKey, "resultCap", "5,000");

        _excludedSetting = AddSetting(new AppSetting("excludedFolders", "Folders never indexed",
            "One full path per line. Applies to crawled roots; a whole-volume NTFS index sees everything on the volume by design, " +
            "so these paths are filtered out of its results instead.", AppSettingKind.Text)
        {
            Placeholder = @"C:\Users\me\Private"
        });
        _excludedSetting.TextValue = string.Join(Environment.NewLine, AppSettingsStore.GetList(PageKey, "excludedFolders"));

        _hotkeySetting = AddSetting(new AppSetting("hotkey", "Win+Shift+F brings the window here",
            "Registers a system-wide hotkey while Device Advisor is running. Off by default so nothing is taken from another app.",
            AppSettingKind.Bool));
        _hotkeySetting.BoolValue = AppSettingsStore.GetBool(PageKey, "hotkey", false);
        _settingsReady = true;
    }

    private void BuildChips()
    {
        Chips.Add(new AppChip("All", "All", ChipClicked) { IsActive = true });
        foreach (var bucket in FileTypes.Buckets) Chips.Add(new AppChip(bucket, bucket, ChipClicked));
        Chips.Add(new AppChip("Other", "Other", ChipClicked));
        OnPropertyChanged(nameof(HasChips));
    }

    private void ChipClicked(AppChip chip)
    {
        _bucket = chip.Key;
        foreach (var c in Chips) c.IsActive = c.Key == chip.Key;
        BuildRows();
        UpdateSummary();
    }

    private void BuildActions()
    {
        Actions.Add(new BladeAction("Open", "\uE8E5", () => RowAction(hit =>
        {
            ManagementService.Open(hit.Path);
            return Task.CompletedTask;
        }), isPrimary: true));
        Actions.Add(new BladeAction("Open folder", "\uED25", () => RowAction(hit =>
        {
            ManagementService.OpenFolder(hit.Path);
            return Task.CompletedTask;
        })));
        Actions.Add(new BladeAction("Copy path", "\uE8C8", () => CopySelected(h => h.Path)));
        Actions.Add(new BladeAction("Move to\u2026", "\uE8DE", MoveSelectedAsync));
        Actions.Add(new BladeAction("Delete", "\uE74D", DeleteSelectedAsync, isDestructive: true));
        Actions.Add(new BladeAction("Export\u2026", "\uEDE1", ExportAsync));
        Actions.Add(new BladeAction("Restore Center", "\uE777", () =>
        {
            Owner.ShowBlade(BladeFactory.RestoreCenter(Owner));
            return Task.CompletedTask;
        }));
    }

    protected override void PersistSettings()
    {
        if (!_settingsReady) return;
        AppSettingsStore.Set(PageKey, "indexMetadata", _metadataSetting.BoolValue);
        AppSettingsStore.Set(PageKey, "includeHidden", _hiddenSetting.BoolValue);
        AppSettingsStore.Set(PageKey, "liveUpdates", _liveSetting.BoolValue);
        AppSettingsStore.Set(PageKey, "resultCap", _capSetting.Choice);
        AppSettingsStore.Set(PageKey, "hotkey", _hotkeySetting.BoolValue);
        AppSettingsStore.SetList(PageKey, "excludedFolders", _excludedSetting.Lines);
        AppSettingsStore.Save();
        HotkeyChanged?.Invoke(_hotkeySetting.BoolValue);
        UpdateStatusChip();
    }

    /// <summary>Raised when the global-hotkey setting changes, so the window can register or drop it.</summary>
    public static Action<bool>? HotkeyChanged { get; set; }

    public static bool HotkeyWanted => AppSettingsStore.GetBool(PageKey, "hotkey", false);

    public int ResultCap => _capSetting.Choice switch
    {
        "1,000" => 1000,
        "20,000" => 20000,
        "100,000" => 100000,
        _ => 5000
    };

    public IndexOptions CurrentOptions() => new()
    {
        IndexMetadata = _metadataSetting.BoolValue,
        IncludeHidden = true,
        LiveUpdates = _liveSetting.BoolValue,
        ExcludedFolders = _excludedSetting.Lines.ToList()
    };

    public IReadOnlyList<string> SelectedRoots => Targets.Where(t => t.IsChecked).Select(t => t.Key).ToList();

    // ==================================================================== indexing
    protected override Task RunPrimaryAsync() => IndexAsync();

    public async Task IndexAsync(bool rebuild = false)
    {
        // The drive list arrives from a background thread. Building before it has would leave the drives out of the
        // roots, and the build would then drop their already-loaded indexes as no longer wanted.
        if (!TargetsReady.IsCompleted) await TargetsReady;
        var roots = SelectedRoots;
        if (roots.Count == 0)
        {
            MessageBox.Show(Application.Current?.MainWindow, "Tick at least one drive or add a folder first.", "Quick Search",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var options = CurrentOptions();
        options.ForceRebuild = rebuild;
        await Run(rebuild ? "Rebuilding the file index" : "Building the file index",
            "Opening " + string.Join(", ", roots.Select(r => r.TrimEnd('\\'))) + "…",
            async (progress, ct) =>
            {
                var lines = await Task.Run(() => rebuild
                    ? RebuildAndList(roots, options, progress, ct)
                    : FileIndexService.Ensure(roots, options, progress, ct), ct);
                // Off the UI thread: saving writes and flushes tens of megabytes, which used to freeze the window.
                await Task.Run(FileIndexService.SaveAll);
                IndexFileEnumerator.Install();
                return ActionResult.Success(string.Join("\n", lines));
            }, after: () =>
            {
                _indexedAt = DateTime.Now;
                UpdateStatusChip();
                // Once the drives are chosen and read, fold the target bar away so the results lead the page.
                TargetsCollapsed = true;
                RunSearch(SearchBoxText);
                return Task.CompletedTask;
            });
    }

    private static List<string> RebuildAndList(IReadOnlyList<string> roots, IndexOptions options, IProgress<string> progress, CancellationToken ct) =>
        FileIndexService.Rebuild(roots, options, progress, ct);

    // ==================================================================== searching
    protected override void OnSearchTextChanged(string text) => RunSearch(text);

    /// <summary>
    /// Debounced by 80 ms and cancelled the moment the next keystroke arrives, so a long query never queues behind
    /// the one before it.
    /// </summary>
    private void RunSearch(string text)
    {
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var ct = cts.Token;
        var cap = ResultCap;
        var hidden = _hiddenSetting.BoolValue;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(80, ct);
                if (FileIndexService.Ready.Count == 0)
                {
                    Apply(null, text, ct);
                    return;
                }
                var result = FileIndexService.Search(text, cap, hidden, ct);
                if (ct.IsCancellationRequested) return;
                Apply(result, text, ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Apply(new SearchResult { Error = ex.Message }, text, ct);
            }
        }, ct);
    }

    /// <summary>
    /// Shows a result. From a worker thread it is posted to the UI thread (never a blocking Invoke, which would tie
    /// the search thread to the UI thread's availability), and dropped if a newer search has started meanwhile.
    /// </summary>
    private void Apply(SearchResult? result, string text, CancellationToken superseded = default)
    {
        void Commit()
        {
            _last = result;
            _hits.Clear();
            if (result is not null) _hits.AddRange(Filtered(result.Hits));
            BuildRows();
            if (result is null)
            {
                SearchHint = FileIndexService.Ready.Count == 0 ? "No index yet — press Build index." : "";
                SearchHintKind = RowStatus.Info;
            }
            else if (result.Error is not null)
            {
                SearchHint = "That query could not be read: " + result.Error;
                SearchHintKind = RowStatus.Warning;
            }
            else if (text.Length == 0)
            {
                SearchHint = $"{FileIndexService.TotalEntries:N0} entries indexed — the first {_hits.Count:N0} are listed below. Start typing to narrow them.";
                SearchHintKind = RowStatus.Info;
            }
            else
            {
                SearchHint = result.Truncated
                    ? $"Showing the first {result.Hits.Count:N0} of {result.Total:N0} matches · {result.Elapsed.TotalMilliseconds:N0} ms"
                    : $"{result.Total:N0} match(es) · {result.Elapsed.TotalMilliseconds:N0} ms";
                SearchHintKind = result.Total == 0 ? RowStatus.Info : RowStatus.Good;
                if (result.Warning is not null)
                {
                    SearchHint += " · " + result.Warning;
                    SearchHintKind = RowStatus.Warning;
                }
            }
            UpdateChipCounts(result);
            UpdateSummary();
            // Every result refreshes the status chip too, so a drive that has dropped out of the searches (removed,
            // not responding, no longer updating) says so at once rather than whenever the index is next built.
            UpdateStatusChip();
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Commit();
        else
            dispatcher.BeginInvoke(() =>
            {
                if (!superseded.IsCancellationRequested) Commit();
            });
    }

    /// <summary>
    /// Drops rows the signed-in user cannot reach. Without elevation the index still sees every name on the
    /// volume, and another account's file names are that account's business.
    /// </summary>
    private IEnumerable<SearchHit> Filtered(IEnumerable<SearchHit> hits)
    {
        var blocked = BlockedRoots();
        var excluded = _excludedSetting.Lines.Select(e => e.TrimEnd('\\')).ToList();
        foreach (var hit in hits)
        {
            if (blocked.Any(b => hit.Path.StartsWith(b, StringComparison.OrdinalIgnoreCase))) continue;
            if (excluded.Any(e => e.Length > 0 && hit.Path.StartsWith(e + "\\", StringComparison.OrdinalIgnoreCase))) continue;
            yield return hit;
        }
    }

    private List<string>? _blocked;

    private List<string> BlockedRoots()
    {
        if (_blocked is not null) return _blocked;
        _blocked = new List<string>();
        if (Owner.IsElevated) return _blocked;
        try
        {
            var mine = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var parent = Path.GetDirectoryName(mine);
            if (parent is null) return _blocked;
            foreach (var dir in Directory.GetDirectories(parent))
            {
                if (string.Equals(dir, mine, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    Directory.GetDirectories(dir);
                }
                catch
                {
                    _blocked.Add(dir + "\\");
                }
            }
        }
        catch
        {
        }
        return _blocked;
    }

    private void UpdateChipCounts(SearchResult? result)
    {
        foreach (var chip in Chips)
            chip.Count = chip.Key == "All"
                ? _hits.Count.ToString("N0")
                : _hits.Count(h => h.TypeBucket == chip.Key).ToString("N0");
    }

    private void BuildRows()
    {
        var table = _results.Table;
        table.Clear();
        foreach (var hit in _hits.Where(h => _bucket == "All" || h.TypeBucket == _bucket).Take(ResultCap))
        {
            table.Add(new SelectableRow(hit, hit.IsFolder ? RowStatus.Info : RowStatus.None,
                hit.Name,
                hit.Folder,
                hit.IsFolder ? "" : Fmt.Bytes(hit.Size),
                hit.IsFolder ? "Folder" : hit.TypeBucket + (hit.Extension.Length > 0 ? " · ." + hit.Extension : ""),
                hit.Modified == DateTime.MinValue ? "" : Fmt.DateTime(hit.Modified))
            {
                Bytes = hit.IsFolder ? 0 : Math.Max(0, hit.Size)
            });
        }
        table.Notify();
        _results.NotifyEmpty();
        _results.EmptyText = FileIndexService.Ready.Count == 0
            ? "Build the index, then start typing."
            : SearchBoxText.Length == 0
                ? "Type in the box above. Everything indexed is already in memory."
                : "Nothing matched that query.";
    }

    private void UpdateStatusChip()
    {
        var chosen = Targets.Where(t => t.IsChecked).Select(t => t.Label).ToList();
        TargetSummary = chosen.Count == 0
            ? "nothing chosen"
            : string.Join(", ", chosen.Take(4)) + (chosen.Count > 4 ? $" and {chosen.Count - 4} more" : "");

        var ready = FileIndexService.Ready;
        var problems = FileIndexService.Problems();
        if (ready.Count == 0)
        {
            StatusChip = "No index yet · " + Targets.Count(t => t.IsChecked) + " root(s) chosen" +
                         (problems.Count > 0 ? " · " + string.Join(" · ", problems) + " (rebuild to retry)" : "");
            StatusKind = problems.Count > 0 ? RowStatus.Warning : RowStatus.Info;
            return;
        }
        var chip = FileIndexService.StatusLine();
        if (!Owner.IsElevated) chip += " · standard user: volumes are crawled, not read from the MFT";
        StatusChip = chip;
        StatusKind = problems.Count > 0 ? RowStatus.Warning : FileIndexService.AnyMft ? RowStatus.Good : RowStatus.Info;
    }

    protected override void UpdateSummary()
    {
        var table = SelectedTab?.Table;
        if (table is null) return;
        SummaryText = table.SelectedCount == 0
            ? $"{table.ItemCount:N0} row(s) shown"
            : $"{table.SelectedCount:N0} selected · {Fmt.Bytes(table.SelectedBytes)}";
        var total = _last?.Total ?? 0;
        SummaryDetail = _last is null
            ? $"{FileIndexService.TotalEntries:N0} entries indexed"
            : $"{total:N0} match(es) across {FileIndexService.Ready.Count} root(s) · {FileIndexService.TotalEntries:N0} entries indexed";
        Warning = _last is { Truncated: true }
            ? $"Only the first {_last.Hits.Count:N0} of {_last.Total:N0} matches are listed. Narrow the query, or raise the row limit in Settings."
            : "";
    }

    // ==================================================================== row actions
    public IReadOnlyList<SearchHit> Selected =>
        _results.Table.SelectedRows.Select(r => r.Tag).OfType<SearchHit>().ToList();

    private Task RowAction(Func<SearchHit, Task> action)
    {
        var hit = Selected.FirstOrDefault() ?? _hits.FirstOrDefault();
        if (hit is null) return Warn("Tick a row first.");
        return action(hit);
    }

    private Task CopySelected(Func<SearchHit, string> value)
    {
        var rows = Selected;
        if (rows.Count == 0) return Warn("Tick at least one row first.");
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, rows.Select(value)));
        }
        catch
        {
        }
        return Task.CompletedTask;
    }

    public Task CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
        }
        return Task.CompletedTask;
    }

    private Task MoveSelectedAsync()
    {
        var rows = Selected;
        if (rows.Count == 0) return Warn("Tick the files to move first.");
        var dialog = new OpenFolderDialog { Title = "Move " + rows.Count + " item(s) to…", Multiselect = false };
        if (dialog.ShowDialog(Application.Current?.MainWindow) != true) return Task.CompletedTask;
        var destination = dialog.FolderName;
        // Off the UI thread: every move is file-system I/O, on drives that may be slow, asleep or on the network.
        return Run("Moving " + rows.Count + " item(s)", "Moving…", (progress, ct) => Task.Run(() =>
        {
            var moved = 0;
            var problems = new List<string>();
            foreach (var hit in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (VolumeHealth.IsDead(hit.Path) || VolumeHealth.IsDead(destination))
                {
                    problems.Add(hit.Name + ": left where it is, because a drive involved is not responding.");
                    continue;
                }
                try
                {
                    var target = Path.Combine(destination, hit.Name);
                    if (string.Equals(target, hit.Path, StringComparison.OrdinalIgnoreCase)) continue;
                    if (File.Exists(target) || Directory.Exists(target))
                    {
                        problems.Add(hit.Name + ": something with that name is already there.");
                        continue;
                    }
                    if (hit.IsFolder) Directory.Move(hit.Path, target);
                    else File.Move(hit.Path, target);
                    ActionLog.Write(PageKey, "move", hit.Path + " → " + target, hit.Size, "ok");
                    moved++;
                }
                catch (Exception ex)
                {
                    problems.Add(hit.Name + ": " + ex.Message);
                }
                if (moved % 50 == 0) progress.Report($"Moved {moved:N0} of {rows.Count:N0}…");
            }
            var message = $"{moved:N0} item(s) moved to {destination}."
                          + (problems.Count > 0 ? "\n" + string.Join("\n", problems.Take(5)) : "");
            return new ActionResult(problems.Count == 0, message);
        }, ct), after: () =>
        {
            RunSearch(SearchBoxText);
            return Task.CompletedTask;
        });
    }

    private Task DeleteSelectedAsync()
    {
        var rows = Selected;
        if (rows.Count == 0) return Warn("Tick the files to delete first.");
        var bytes = rows.Where(r => !r.IsFolder).Sum(r => Math.Max(0, r.Size));
        if (!Answered(MessageBox.Show(Application.Current?.MainWindow,
                $"Send {rows.Count:N0} item(s), {Fmt.Bytes(bytes)}, to the Recycle Bin?\n\n" +
                "Items outside your profile are copied to a restorable backup first (Restore Center)."
                + _results.Table.HiddenSelectedNote("deleted"),
                "Quick Search", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes,
                "Delete", $"{rows.Count:N0} item(s), {Fmt.Bytes(bytes)}, to the Recycle Bin"))
            return Task.CompletedTask;

        // Off the UI thread: each delete re-reads its file from the disk first, and the Recycle Bin batch is shell I/O.
        return Run("Deleting " + rows.Count + " item(s)", "Removing…", (progress, ct) => Task.Run(() =>
        {
            var run = FileOps.BeginRun(PageKey, DeleteMode.RecycleBin, "Quick Search — " + rows.Count + " item(s)");
            foreach (var hit in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (CleanRuleSet.Forbidden(hit.Path) is not null) continue;
                if (hit.IsFolder) run.DeleteDirectory(hit.Path);
                else DeleteHit(run, hit);
            }
            run.Complete();
            var message = $"{run.Deleted:N0} item(s) removed, {Fmt.Bytes(run.Bytes)}."
                          + (run.Errors.Count > 0 ? "\n" + string.Join("\n", run.Errors.Take(5)) : "");
            return new ActionResult(run.Errors.Count == 0, message);
        }, ct), after: () =>
        {
            RunSearch(SearchBoxText);
            return Task.CompletedTask;
        });
    }

    private Task ExportAsync()
    {
        if (_results.Table.ItemCount == 0) return Warn("There is nothing to export yet.");
        var save = new SaveFileDialog
        {
            Title = "Export the result list",
            Filter = "Comma-separated values (*.csv)|*.csv|Text file (*.txt)|*.txt",
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = "QuickSearch-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".csv",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (save.ShowDialog(Application.Current?.MainWindow) != true) return Task.CompletedTask;
        var path = save.FileName;
        // The list as it is on screen: the rows the filters leave, in the order the grid is sorted.
        var rows = _results.Table.OrderedRows().Select(r => r.Tag).OfType<SearchHit>().ToList();
        try
        {
            File.WriteAllText(path, Export(rows, path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)), Encoding.UTF8);
            Owner.ShowStatus(rows.Count.ToString("N0") + " row(s) exported to " + path);
        }
        catch (Exception ex)
        {
            Owner.ShowStatus("The export failed: " + ex.Message, isError: true);
        }
        return Task.CompletedTask;
    }

    /// <summary>CSV (or a tab-separated text file) of a result list. Exposed so the self-test can check the shape.</summary>
    public static string Export(IReadOnlyList<SearchHit> hits, bool asText)
    {
        var sb = new StringBuilder();
        if (asText)
        {
            sb.AppendLine("Name\tPath\tSize\tType\tModified");
            foreach (var h in hits)
                sb.AppendLine($"{h.Name}\t{h.Path}\t{(h.IsFolder ? "" : h.Size.ToString())}\t{h.TypeBucket}\t{(h.Modified == DateTime.MinValue ? "" : h.Modified.ToString("yyyy-MM-dd HH:mm"))}");
            return sb.ToString();
        }
        sb.AppendLine("Name,Path,Size,Type,Modified");
        foreach (var h in hits)
            sb.AppendLine(string.Join(",", Csv(h.Name), Csv(h.Path), h.IsFolder ? "" : h.Size.ToString(),
                Csv(h.TypeBucket), h.Modified == DateTime.MinValue ? "" : h.Modified.ToString("yyyy-MM-dd HH:mm")));
        return sb.ToString();

        static string Csv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private Task Warn(string message)
    {
        MessageBox.Show(Application.Current?.MainWindow, message, "Quick Search", MessageBoxButton.OK, MessageBoxImage.Information);
        return Task.CompletedTask;
    }

    // ==================================================================== used by the blade and the self-test
    public SearchResult? LastResult => _last;
    public IReadOnlyList<SearchHit> Hits => _hits;
    public DateTime IndexedAt => _indexedAt;

    /// <summary>Runs a query straight through, for the screenshot harness and the self-test.</summary>
    public void SearchNow(string text)
    {
        SearchBoxText = text;
        var result = FileIndexService.Search(text, ResultCap, _hiddenSetting.BoolValue, CancellationToken.None);
        Apply(result, text);
    }

    /// <summary>
    /// Deletes a result row's file only while it is still what the row shows: same size and, when the row knows it, the
    /// same modified time. A row whose size was never read has nothing to compare, so it is deleted as before.
    /// </summary>
    private static void DeleteHit(FileOps.Run run, SearchHit hit)
    {
        if (hit.Size >= 0) run.DeleteFileIfUnchanged(hit.Path, hit.Size, hit.Modified);
        else run.DeleteFile(hit.Path);
    }

    public Task DeleteOne(SearchHit hit, BladeViewModel? blade)
    {
        var task = Owner.StartTask("Delete " + hit.Name, "Removing…", Glyph, "", "app|" + Key, (_, _) => Task.Run(() =>
        {
            var run = FileOps.BeginRun(PageKey, DeleteMode.RecycleBin, "Quick Search — " + hit.Name);
            if (hit.IsFolder) run.DeleteDirectory(hit.Path);
            else DeleteHit(run, hit);
            run.Complete();
            return new ActionResult(run.Errors.Count == 0,
                run.Deleted > 0 ? hit.Name + " was removed." : "Nothing was removed. " + string.Join(" ", run.Errors.Take(2)));
        }), refreshSection: false, afterCompletion: () =>
        {
            RunSearch(SearchBoxText);
            return Task.CompletedTask;
        }, cancellable: false);
        blade?.AttachTask(task);
        return task.Completion;
    }
}
