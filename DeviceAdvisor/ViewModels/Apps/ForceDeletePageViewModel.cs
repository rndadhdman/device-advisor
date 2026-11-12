using System.IO;
using System.Windows;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;
using Microsoft.Win32;

namespace DeviceAdvisor.ViewModels.Apps;

/// <summary>A page that accepts files dropped onto it (the Force Delete queue).</summary>
public interface IFileDropTarget
{
    void OnFilesDropped(IEnumerable<string> paths);
}

/// <summary>
/// Force Delete: a queue of files and folders Windows refuses to remove, and an escalating ladder that unlocks and
/// removes them — or takes ownership without deleting. Every rung is guarded by a hard block list of system paths,
/// every destructive run is confirmed, and everything is written to the action log.
/// </summary>
public sealed class ForceDeletePageViewModel : AppPageViewModel, IFileDropTarget
{
    private readonly AppTab _queue;
    private readonly List<ForceDeleteItem> _items = new();
    private readonly Dictionary<ForceDeleteItem, SelectableRow> _rows = new();

    private AppSetting _modeSetting = null!;
    private AppSetting _terminateSetting = null!;
    private AppSetting _rebootSetting = null!;
    private AppSetting _uncSetting = null!;
    private bool _settingsReady;

    public ForceDeletePageViewModel(MainViewModel owner)
        : base(owner, ForceDeleteService.AppKey, "Force Delete",
            "Remove files and folders Windows will not let go of — locked, in use, read-only or permission-protected — and take ownership when you need to",
            "")
    {
        PrimaryLabel = "Analyze";
        PrimaryGlyph = "";
        TargetLabel = "Add to the queue";
        TargetSummary = "Drag files or folders onto this page, or use the buttons below.";

        _queue = AddTab(new AppTab("queue", "Queue",
            "Drag files or folders anywhere on this page, or use Add files… / Add folder… above. Analyze shows what is holding each one; Unlock & delete works down the ladder until it is gone.",
            new SelectableTableData("Name", "Path", "Status", "Locked by", "Size")
            {
                ColumnWeights = new[] { 1.5, 2.4, 1.1, 1.8, 0.7 },
                TrimmedColumns = new[] { 1, 2, 3, 4 }
            })
        {
            EmptyText = "The queue is empty. Drag files or folders here, or use Add files… / Add folder… above."
        });

        BuildTargetActions();
        BuildSettings();
        BuildActions();
        UpdateStatusChip();
        UpdateSummary();
    }

    // ==================================================================== construction
    private void BuildTargetActions()
    {
        TargetActions.Add(new BladeAction("Add files…", "", () =>
        {
            var dialog = new OpenFileDialog { Title = "Choose files to force-delete", Multiselect = true, CheckFileExists = true };
            if (dialog.ShowDialog(Application.Current?.MainWindow) == true) AddPaths(dialog.FileNames);
            return Task.CompletedTask;
        }, isPrimary: true));
        TargetActions.Add(new BladeAction("Add folder…", "", () =>
        {
            var dialog = new OpenFolderDialog { Title = "Choose a folder to force-delete", Multiselect = false };
            if (dialog.ShowDialog(Application.Current?.MainWindow) == true) AddPaths(new[] { dialog.FolderName });
            return Task.CompletedTask;
        }));
        TargetActions.Add(new BladeAction("Clear the queue", "", () =>
        {
            _items.Clear();
            _rows.Clear();
            _queue.Table.Clear();
            _queue.Table.Notify();
            _queue.NotifyEmpty();
            UpdateStatusChip();
            UpdateSummary();
            return Task.CompletedTask;
        }));
        OnPropertyChanged(nameof(HasTargets));
        OnPropertyChanged(nameof(HasTargetActions));
    }

    private void BuildSettings()
    {
        _modeSetting = AddSetting(new AppSetting("deleteMode", "How files are removed",
            "Automatic (the default) sends an ordinary file inside your profile to the Recycle Bin and deletes anything outside it permanently — a locked or system-owned file cannot go to the Recycle Bin anyway. Or force every item to a permanent delete, or to the Recycle Bin where the file system allows it.",
            AppSettingKind.Choice)
        {
            Options = { "Automatic (Recycle Bin in profile, permanent outside)", "Always permanent", "Prefer Recycle Bin" }
        });
        _modeSetting.Choice = AppSettingsStore.GetString(AppKey, "deleteMode", "auto") switch
        {
            "permanent" => "Always permanent",
            "recycle" => "Prefer Recycle Bin",
            _ => "Automatic (Recycle Bin in profile, permanent outside)"
        };

        _terminateSetting = AddSetting(new AppSetting("allowTerminate", "End the locking process when a handle cannot be closed",
            "When closing a program's handle does not free the file, end the program itself. Never a protected or critical system process. Warning: unsaved work in that program is lost.",
            AppSettingKind.Bool));
        _terminateSetting.BoolValue = AppSettingsStore.GetBool(AppKey, "allowTerminate", false);

        _rebootSetting = AddSetting(new AppSetting("allowReboot", "As a last resort, delete at the next restart",
            "When nothing can remove the file while Windows is running, schedule it for deletion at the next restart (MoveFileEx). Needs administrator rights.",
            AppSettingKind.Bool));
        _rebootSetting.BoolValue = AppSettingsStore.GetBool(AppKey, "allowReboot", true);

        _uncSetting = AddSetting(new AppSetting("allowUnc", "Allow network and UNC paths",
            "Off by default. Force Delete is built for the local machine; turning this on lets you queue \\\\server\\share paths too.",
            AppSettingKind.Bool));
        _uncSetting.BoolValue = AppSettingsStore.GetBool(AppKey, "allowUnc", false);
        _settingsReady = true;
    }

    private void BuildActions()
    {
        Actions.Add(new BladeAction("Unlock & delete", "", UnlockDeleteAsync, isPrimary: true, isDestructive: true));
        Actions.Add(new BladeAction("Take ownership", "", TakeOwnershipAsync, isDestructive: true,
            disabledReason: Owner.IsElevated ? null : "Making Administrators the owner needs administrator rights. Use “Restart as administrator”."));
        Actions.Add(new BladeAction("Remove from queue", "", () =>
        {
            foreach (var row in _queue.Table.SelectedRows.ToList())
                if (row.Tag is ForceDeleteItem item) Remove(item);
            UpdateStatusChip();
            UpdateSummary();
            return Task.CompletedTask;
        }));
        Actions.Add(new BladeAction("Pending restart…", "", () =>
        {
            Owner.ShowBlade(BladeFactory.ForceDeletePending(Owner, this));
            return Task.CompletedTask;
        }));
        Actions.Add(new BladeAction("Restore Center", "", () =>
        {
            Owner.ShowBlade(BladeFactory.RestoreCenter(Owner));
            return Task.CompletedTask;
        }));
        Actions.Add(new BladeAction("Action log", "", () =>
        {
            Owner.ShowBlade(BladeFactory.ActionLogBlade(Owner));
            return Task.CompletedTask;
        }));
    }

    protected override void PersistSettings()
    {
        if (!_settingsReady) return;
        AppSettingsStore.Set(AppKey, "deleteMode", _modeSetting.Choice switch
        {
            "Always permanent" => "permanent",
            "Prefer Recycle Bin" => "recycle",
            _ => "auto"
        });
        AppSettingsStore.Set(AppKey, "allowTerminate", _terminateSetting.BoolValue);
        AppSettingsStore.Set(AppKey, "allowReboot", _rebootSetting.BoolValue);
        AppSettingsStore.Set(AppKey, "allowUnc", _uncSetting.BoolValue);
        AppSettingsStore.Save();
        UpdateStatusChip();
    }

    public bool AllowUnc => _uncSetting.BoolValue;

    private ForceDeleteService.UnlockOptions CurrentOptions(bool takeOwnershipOnly = false, bool dryRun = false) => new()
    {
        AllowTerminate = _terminateSetting.BoolValue,
        AllowReboot = _rebootSetting.BoolValue,
        AllowUnc = _uncSetting.BoolValue,
        Recoverable = _modeSetting.Choice != "Always permanent",
        TakeOwnershipOnly = takeOwnershipOnly,
        DryRun = dryRun
    };

    // ==================================================================== the queue
    public IReadOnlyList<ForceDeleteItem> Items => _items;

    public void OnFilesDropped(IEnumerable<string> paths) => AddPaths(paths);

    /// <summary>Adds paths to the queue (drop zone, Add buttons, the Process and Software blades).</summary>
    public void AddPaths(IEnumerable<string> paths)
    {
        foreach (var raw in paths) AddOne(raw);
        _queue.Table.Notify();
        _queue.NotifyEmpty();
        UpdateStatusChip();
        UpdateSummary();
    }

    private void AddOne(string raw)
    {
        var path = (raw ?? "").Trim().Trim('"');
        if (path.Length == 0) return;
        if (_items.Any(i => string.Equals(i.Path.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) return;

        var isDir = SafeDir(path);
        var isFile = SafeFile(path);
        var item = new ForceDeleteItem
        {
            Path = path,
            DisplayName = NameOf(path),
            IsDirectory = isDir,
            SizeBytes = isFile ? SafeSize(path) : 0
        };

        var blocked = ForceDeleteService.Blocked(path, AllowUnc);
        if (blocked is not null)
        {
            item.BlockedReason = blocked;
            item.Status = ForceDeleteStatus.Blocked;
            item.StatusText = "Blocked";
            item.LockedByText = blocked;
        }
        else if (!isDir && !isFile)
        {
            item.Status = ForceDeleteStatus.DoesNotExist;
            item.StatusText = "Does not exist";
        }
        else
        {
            item.Status = ForceDeleteStatus.Ready;
            item.StatusText = "Ready";
            item.LockedByText = "Not analyzed yet";
        }

        _items.Add(item);
        var row = new SelectableRow(item, item.StatusKind, Cells(item))
        {
            Bytes = item.SizeBytes,
            IsSelectable = item.Status is not (ForceDeleteStatus.Blocked or ForceDeleteStatus.DoesNotExist),
            DisabledReason = item.Status switch
            {
                ForceDeleteStatus.Blocked => item.BlockedReason,
                ForceDeleteStatus.DoesNotExist => "The path is not there.",
                _ => null
            },
            IsChecked = item.Status is not (ForceDeleteStatus.Blocked or ForceDeleteStatus.DoesNotExist)
        };
        _rows[item] = row;
        _queue.Table.Add(row);
    }

    private void Remove(ForceDeleteItem item)
    {
        if (_rows.TryGetValue(item, out var row)) _queue.Table.Rows.Remove(row);
        _rows.Remove(item);
        _items.Remove(item);
        _queue.Table.Notify();
        _queue.NotifyEmpty();
    }

    private static string[] Cells(ForceDeleteItem item) => new[]
    {
        item.DisplayName,
        item.Path,
        item.StatusText,
        item.LockedByText,
        item.IsDirectory ? "folder" : item.SizeBytes > 0 ? Fmt.Bytes(item.SizeBytes) : ""
    };

    private void RefreshRow(ForceDeleteItem item)
    {
        if (!_rows.TryGetValue(item, out var row)) return;
        row.Cells = Cells(item);
        row.Status = item.StatusKind;
        row.Refresh();
    }

    // ==================================================================== analyze
    protected override Task RunPrimaryAsync() => AnalyzeAsync();

    public Task AnalyzeAsync()
    {
        var pending = _items.Where(Actionable).ToList();
        if (pending.Count == 0) return Warn("Add some files or folders first (drag them here, or use Add files…).");
        var options = CurrentOptions();
        return Run("Analyze " + pending.Count + " item(s)", "Finding what is holding them…", async (progress, ct) =>
        {
            await Task.Run(() =>
            {
                foreach (var item in pending)
                {
                    ct.ThrowIfCancellationRequested();
                    progress.Report("Analyzing " + item.DisplayName + "…");
                    var (status, locks, note) = ForceDeleteService.Analyze(item.Path, options.AllowUnc, TimeSpan.FromSeconds(8));
                    item.Locks = locks;
                    item.Status = status;
                    item.StatusText = StatusLabel(item);
                    item.LockedByText = locks.Count > 0
                        ? string.Join(", ", locks.Select(l => l.FriendlyName.Length > 0 ? l.FriendlyName : l.ProcessName).Distinct())
                        : note;
                    item.StepReached = "analyze";
                }
            }, ct);
            var locked = pending.Count(i => i.Status == ForceDeleteStatus.LockedBy);
            var denied = pending.Count(i => i.Status == ForceDeleteStatus.AccessDenied);
            return ActionResult.Success($"Analyzed {pending.Count} item(s): {locked} locked, {denied} access-denied, {pending.Count - locked - denied} ready.");
        }, after: () =>
        {
            foreach (var item in pending) RefreshRow(item);
            _queue.Table.Notify();
            UpdateStatusChip();
            UpdateSummary();
            return Task.CompletedTask;
        });
    }

    // ==================================================================== unlock & delete
    public Task UnlockDeleteAsync()
    {
        var (targets, fallback) = SelectedOrActionable();
        if (targets.Count == 0) return Warn("Tick the items to remove, or add some to the queue first.");

        var options = CurrentOptions();
        var willTerminate = options.AllowTerminate && targets.Any(i => i.Locks.Any(l => !l.IsProtected));
        var systemOwned = targets.Any(i => !FileOps.IsInUserProfile(i.Path));

        var text = $"Force-delete {targets.Count} item(s)?\n\n{ModeText()}\n\n" +
                   "Device Advisor will work down the ladder — plain delete, close the holding handles" +
                   (options.AllowTerminate ? ", end the locking program" : "") +
                   ", clear attributes and reset permissions" +
                   (options.AllowReboot ? ", and finally schedule a delete for the next restart" : "") + " — until each item is gone."
                   + ScopeNote(fallback, targets.Count, "force-deleted");
        if (willTerminate)
            text += "\n\nThis can END running programs to free their files. Unsaved work in them will be lost:\n" +
                    string.Join("\n", targets.SelectMany(i => i.Locks).Where(l => !l.IsProtected).Select(l => "• " + l.Describe()).Distinct().Take(8));
        if (systemOwned)
            text += "\n\nSome of these are outside your profile and may be system-owned; removing them is permanent.";
        if (!Answered(Confirm(text, willTerminate || systemOwned), "Force-delete",
                $"{targets.Count} item(s), mode {_modeSetting.Choice}" + (willTerminate ? ", may end locking programs" : "") +
                (systemOwned ? ", some outside the profile" : "") + ": " + string.Join("; ", targets.Take(10).Select(i => i.Path)) +
                (targets.Count > 10 ? $"; and {targets.Count - 10} more" : "")))
            return Task.CompletedTask;

        return Run("Force-delete " + targets.Count + " item(s)", "Working down the ladder…", async (progress, ct) =>
        {
            long bytes = 0;
            int done = 0, scheduled = 0, failed = 0, owner = 0;
            await Task.Run(() =>
            {
                foreach (var item in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    progress.Report(item.DisplayName + "…");
                    var r = ForceDeleteService.Delete(item.Path, options, progress, ct);
                    item.Locks = r.Locks.Count > 0 ? r.Locks : item.Locks;
                    item.Status = r.Status;
                    item.StatusText = StatusLabel(item);
                    item.StepReached = r.Step;
                    item.LockedByText = r.Message;
                    switch (r.Status)
                    {
                        case ForceDeleteStatus.Deleted or ForceDeleteStatus.UnlockedAndDeleted: done++; bytes += r.BytesRemoved; break;
                        case ForceDeleteStatus.ScheduledForRestart: scheduled++; break;
                        case ForceDeleteStatus.OwnerChanged: owner++; break;
                        default: failed++; break;
                    }
                }
            }, ct);
            var ok = failed == 0;
            var msg = $"{done} removed ({Fmt.Bytes(bytes)})"
                      + (scheduled > 0 ? $", {scheduled} scheduled for the next restart" : "")
                      + (failed > 0 ? $", {failed} could not be removed" : "") + ".";
            return new ActionResult(ok, msg);
        }, after: () =>
        {
            foreach (var item in targets) RefreshRow(item);
            _queue.Table.Notify();
            UpdateStatusChip();
            UpdateSummary();
            return Task.CompletedTask;
        });
    }

    // ==================================================================== take ownership (no delete)
    public Task TakeOwnershipAsync()
    {
        var (targets, fallback) = SelectedOrActionable();
        if (targets.Count == 0) return Warn("Tick the items to take ownership of first.");
        if (!Answered(Confirm($"Take ownership of {targets.Count} item(s) and reset their permissions?\n\n" +
                     "The local Administrators group becomes the owner and is granted full control. Nothing is deleted."
                     + ScopeNote(fallback, targets.Count, "included"), true),
                "Take ownership", $"{targets.Count} item(s): " + string.Join("; ", targets.Take(10).Select(i => i.Path)) +
                                  (targets.Count > 10 ? $"; and {targets.Count - 10} more" : "")))
            return Task.CompletedTask;

        var options = CurrentOptions(takeOwnershipOnly: true);
        return Run("Take ownership of " + targets.Count + " item(s)", "Clearing attributes and taking ownership…", async (progress, ct) =>
        {
            int ok = 0, failed = 0;
            await Task.Run(() =>
            {
                foreach (var item in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    progress.Report(item.DisplayName + "…");
                    var r = ForceDeleteService.TakeOwnership(item.Path, options, progress, ct);
                    item.Status = r.Status;
                    item.StatusText = StatusLabel(item);
                    item.LockedByText = r.Message;
                    item.StepReached = r.Step;
                    if (r.Status == ForceDeleteStatus.OwnerChanged) ok++; else failed++;
                }
            }, ct);
            return new ActionResult(failed == 0, $"{ok} item(s) changed ownership" + (failed > 0 ? $", {failed} could not" : "") + ".");
        }, after: () =>
        {
            foreach (var item in targets) RefreshRow(item);
            _queue.Table.Notify();
            UpdateSummary();
            return Task.CompletedTask;
        });
    }

    /// <summary>Per-locker action from an item's blade: close one handle.</summary>
    public Task CloseHandleAsync(ForceDeleteItem item, FileLock l, BladeViewModel? blade)
    {
        var task = Owner.StartTask("Close handle", "Closing the handle…", Glyph, "", "app|" + Key, (_, _) =>
        {
            var r = Lockers.CloseHandle(l);
            if (r.Ok) { item.Locks.Remove(l); item.StatusText = StatusLabel(item); RefreshRow(item); }
            return Task.FromResult(r);
        }, refreshSection: false, cancellable: false);
        blade?.AttachTask(task);
        return task.Completion;
    }

    /// <summary>Per-locker action from an item's blade: end one process.</summary>
    public Task EndProcessAsync(ForceDeleteItem item, FileLock l, BladeViewModel? blade)
    {
        var task = Owner.StartTask("End " + l.ProcessName, "Ending the process…", Glyph, "", "app|" + Key, (_, _) =>
            Task.FromResult(ProcessService.Kill(l.Pid, false)),
            refreshSection: false, cancellable: false);
        blade?.AttachTask(task);
        return task.Completion;
    }

    public Task DeleteOneAsync(ForceDeleteItem item, BladeViewModel? blade)
    {
        var options = CurrentOptions();
        var task = Owner.StartTask("Force-delete " + item.DisplayName, "Working down the ladder…", Glyph, "", "app|" + Key, (progress, ct) =>
        {
            var r = ForceDeleteService.Delete(item.Path, options, progress, ct);
            item.Status = r.Status;
            item.StatusText = StatusLabel(item);
            item.LockedByText = r.Message;
            item.StepReached = r.Step;
            RefreshRow(item);
            return Task.FromResult(new ActionResult(r.Ok, r.Message));
        }, refreshSection: false, afterCompletion: () => { UpdateSummary(); return Task.CompletedTask; }, cancellable: true);
        blade?.AttachTask(task);
        return task.Completion;
    }

    public Task TakeOwnershipOneAsync(ForceDeleteItem item, BladeViewModel? blade)
    {
        var options = CurrentOptions(takeOwnershipOnly: true);
        var task = Owner.StartTask("Take ownership of " + item.DisplayName, "Taking ownership…", Glyph, "", "app|" + Key, (progress, ct) =>
        {
            var r = ForceDeleteService.TakeOwnership(item.Path, options, progress, ct);
            item.Status = r.Status;
            item.StatusText = StatusLabel(item);
            item.LockedByText = r.Message;
            RefreshRow(item);
            return Task.FromResult(new ActionResult(r.Ok, r.Message));
        }, refreshSection: false, cancellable: false);
        blade?.AttachTask(task);
        return task.Completion;
    }

    public void RemoveItem(ForceDeleteItem item)
    {
        Remove(item);
        UpdateStatusChip();
        UpdateSummary();
    }

    // ==================================================================== status text and summary
    public string ModeText() => _modeSetting.Choice switch
    {
        "Always permanent" => "Every item is deleted permanently. Nothing is kept.",
        "Prefer Recycle Bin" => "Items go to the Recycle Bin where the file system allows it; a locked or system file is deleted permanently.",
        _ => "Ordinary files inside your profile go to the Recycle Bin; anything outside it, and anything locked or system-owned, is deleted permanently."
    };

    private static string StatusLabel(ForceDeleteItem item) => item.Status switch
    {
        ForceDeleteStatus.Ready or ForceDeleteStatus.Analyzed => item.Status == ForceDeleteStatus.Analyzed ? "Ready" : "Ready",
        ForceDeleteStatus.LockedBy => "Locked by " + item.Locks.Select(l => l.Pid).Distinct().Count(),
        ForceDeleteStatus.AccessDenied => "Access denied",
        ForceDeleteStatus.UnlockedAndDeleted => "Unlocked & deleted",
        ForceDeleteStatus.Deleted => "Deleted",
        ForceDeleteStatus.ScheduledForRestart => "Scheduled for restart",
        ForceDeleteStatus.OwnerChanged => "Owner changed",
        ForceDeleteStatus.Failed => "Failed",
        ForceDeleteStatus.Blocked => "Blocked",
        ForceDeleteStatus.DoesNotExist => "Does not exist",
        _ => "Ready"
    };

    private static bool Actionable(ForceDeleteItem i) =>
        i.Status is not (ForceDeleteStatus.Blocked or ForceDeleteStatus.DoesNotExist
            or ForceDeleteStatus.Deleted or ForceDeleteStatus.UnlockedAndDeleted or ForceDeleteStatus.ScheduledForRestart);

    /// <summary>
    /// The ticked items, or when nothing is ticked every actionable item the list is showing. That fallback never
    /// reaches rows the search box or a column filter hides: filtering to "Locked" and pressing Unlock &amp; delete must
    /// not force-delete the "Ready" items out of sight.
    /// </summary>
    private (List<ForceDeleteItem> Items, bool Fallback) SelectedOrActionable()
    {
        var selected = _queue.Table.SelectedRows.Select(r => r.Tag).OfType<ForceDeleteItem>().Where(Actionable).ToList();
        if (selected.Count > 0) return (selected, false);
        var shown = _queue.Table.Items.Where(r => r.MatchesFilter).Select(r => r.Tag).OfType<ForceDeleteItem>().Where(Actionable).ToList();
        return (shown, true);
    }

    /// <summary>The confirmation line that says which items an action reaches, and which hidden ones it does or does not.</summary>
    private string ScopeNote(bool fallback, int count, string done)
    {
        if (!fallback) return _queue.Table.HiddenSelectedNote(done);
        var hidden = _items.Count(Actionable) - count;
        return $"\n\nNothing is ticked, so this acts on the {count} item(s) the list is showing"
               + (hidden > 0 ? $"; {hidden} hidden by the current filter are left alone." : ".");
    }

    private void UpdateStatusChip()
    {
        var total = _items.Count;
        if (total == 0)
        {
            StatusChip = "Queue empty — drag files or folders here";
            StatusKind = RowStatus.Info;
        }
        else
        {
            var blocked = _items.Count(i => i.Status == ForceDeleteStatus.Blocked);
            var locked = _items.Count(i => i.Status == ForceDeleteStatus.LockedBy);
            StatusChip = $"{total} item(s) queued" + (locked > 0 ? $" · {locked} locked" : "") + (blocked > 0 ? $" · {blocked} blocked" : "");
            StatusKind = blocked > 0 || locked > 0 ? RowStatus.Warning : RowStatus.Info;
        }
        if (!Owner.IsElevated)
        {
            StatusChip += " · standard user: taking ownership, ending processes and delete-at-restart need administrator rights";
            StatusKind = RowStatus.Warning;
        }
    }

    protected override void UpdateSummary()
    {
        if (_queue is null) return; // guard: base SelectTab runs UpdateSummary during the first AddTab, before the field is set
        var table = _queue.Table;
        var sel = table.SelectedRows.Select(r => r.Tag).OfType<ForceDeleteItem>().ToList();
        SummaryText = sel.Count == 0 ? _items.Count + " item(s) in the queue" : $"{sel.Count} of {_items.Count} selected";
        var bytes = sel.Sum(i => i.SizeBytes);
        SummaryDetail = _items.Count == 0 ? "Nothing queued yet" : $"{_items.Count} queued · {Fmt.Bytes(_items.Sum(i => i.SizeBytes))} of files sized";

        var blockedList = _items.Where(i => i.Status == ForceDeleteStatus.Blocked).ToList();
        Warning = blockedList.Count > 0
            ? $"{blockedList.Count} item(s) are on the protected list and will not be touched: " +
              string.Join("; ", blockedList.Take(3).Select(i => i.DisplayName))
            : "";
    }

    // ==================================================================== helpers
    private static string NameOf(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        return name.Length > 0 ? name : path;
    }

    private static bool SafeFile(string p) { try { return File.Exists(p); } catch { return false; } }
    private static bool SafeDir(string p) { try { return Directory.Exists(p); } catch { return false; } }
    private static long SafeSize(string p) { try { return new FileInfo(p).Length; } catch { return 0; } }

    private Task Warn(string message)
    {
        MessageBox.Show(Application.Current?.MainWindow, message, "Force Delete", MessageBoxButton.OK, MessageBoxImage.Information);
        return Task.CompletedTask;
    }

    private static bool Confirm(string text, bool strong = false) =>
        MessageBox.Show(Application.Current?.MainWindow, text, "Force Delete", MessageBoxButton.YesNo,
            strong ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
}
