using System.IO;
using System.Windows;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;

namespace DeviceAdvisor.ViewModels.Apps;

/// <summary>
/// Uninstaller: the Software page's applications as a workspace. Tick several, and they are removed one after the
/// other as one background task, each with its own result; then what each one left behind is listed for review and
/// removed through the safety rail (Recycle Bin or backup for files, a .reg export for registry keys).
/// </summary>
public sealed class UninstallerPageViewModel : AppPageViewModel
{
    private readonly AppTab _apps;
    private readonly AppTab _leftovers;

    /// <summary>One target per application, kept across refreshes so a result stays with its row.</summary>
    private readonly Dictionary<string, UninstallTarget> _targets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What is ticked, by application, so a quick filter can hide rows without losing their ticks.</summary>
    private readonly HashSet<UninstallTarget> _ticked = new();

    private readonly Dictionary<LeftoverItem, bool> _leftoverTicks = new();
    private readonly List<string> _lockedLeftovers = new();

    private AppSetting _quietSetting = null!;
    private AppSetting _restorePointSetting = null!;
    private AppSetting _scanSetting = null!;
    private AppSetting _modeSetting = null!;
    private AppSetting _timeoutSetting = null!;
    private bool _settingsReady;
    private bool _rebuilding;

    private bool _chipIdle;
    private bool _chipLarge;
    private string _chipKind = "all"; // all | desktop | store
    private DateTime? _listedAt;

    public UninstallerPageViewModel(MainViewModel owner)
        : base(owner, UninstallerService.AppKey, "Uninstaller",
            "Remove several applications in one go, one after the other, then clear away the folders, registry keys and shortcuts they leave behind",
            "")
    {
        PrimaryLabel = "Refresh list";
        PrimaryGlyph = "";
        TargetLabel = "How uninstallers run";

        _apps = AddTab(new AppTab("apps", "Applications",
            "Desktop applications and Microsoft Store apps, with their size, publisher, install date and when they were last used. " +
            "Tick the ones to remove and press Uninstall selected: they run one at a time. Use the search box at the top right to find one by name or publisher.",
            new SelectableTableData("Application", "Publisher", "Size", "Installed", "Last used", "Type", "Status")
            {
                ColumnWeights = new[] { 2.3, 1.6, 0.75, 0.85, 0.85, 1.15, 1.2 },
                TrimmedColumns = new[] { 1, 5, 6 }
            })
        {
            EmptyText = "Press Refresh list to read the installed applications."
        });
        _leftovers = AddTab(new AppTab("leftovers", "Leftovers",
            "What the removed applications left behind, with the rule that found each one. Certain and likely matches start ticked; " +
            "\"Check first\" matches never do. Files go to the Recycle Bin (or a backup outside your profile), registry keys are exported first, " +
            "and everything lands in the Restore Center.",
            new SelectableTableData("Leftover", "Kind", "Location", "Why it is listed", "Confidence")
            {
                ColumnWeights = new[] { 1.4, 0.8, 2.2, 2.4, 0.8 },
                TrimmedColumns = new[] { 2, 3 }
            })
        {
            EmptyText = "Leftovers appear here after an uninstall, or when you scan an application for them."
        });
        // The shell's own handler (added by AddTab) updates the summary first; the ticks are synced here, then it runs again.
        _apps.Table.SelectionChanged += (_, _) =>
        {
            SyncTicks();
            UpdateSummary();
        };
        _leftovers.Table.SelectionChanged += (_, _) =>
        {
            SyncLeftoverTicks();
            UpdateSummary();
        };

        BuildTargets();
        BuildChips();
        BuildSettings();
        BuildTools();
        BuildActions();
        Load(UninstallerService.FromProfile(owner.Profile));
        UpdateStatusChip();
        UpdateSummary();
    }

    // ==================================================================== construction
    private void BuildTargets()
    {
        TargetSummary = "Interactive or quiet, a restore point, leftover scan — change these in Settings.";
        TargetsCollapsed = true;
        TargetActions.Add(new BladeAction("Settings…", "", () =>
        {
            IsSettingsOpen = true;
            return Task.CompletedTask;
        }));
        OnPropertyChanged(nameof(HasTargets));
        OnPropertyChanged(nameof(HasTargetActions));
    }

    private void BuildChips()
    {
        Chips.Add(new AppChip("all", "All", _ =>
        {
            _chipIdle = false;
            _chipLarge = false;
            _chipKind = "all";
            ChipsChanged();
        }));
        Chips.Add(new AppChip("idle", "Not used in 6 months", _ =>
        {
            _chipIdle = !_chipIdle;
            ChipsChanged();
        }));
        Chips.Add(new AppChip("large", "Large (500 MB+)", _ =>
        {
            _chipLarge = !_chipLarge;
            ChipsChanged();
        }));
        Chips.Add(new AppChip("desktop", "Desktop", _ =>
        {
            _chipKind = _chipKind == "desktop" ? "all" : "desktop";
            ChipsChanged();
        }));
        Chips.Add(new AppChip("store", "Store", _ =>
        {
            _chipKind = _chipKind == "store" ? "all" : "store";
            ChipsChanged();
        }));
        SyncChips();
        OnPropertyChanged(nameof(HasChips));
    }

    private void ChipsChanged()
    {
        SyncChips();
        BuildAppRows();
        SelectTab(_apps);
    }

    private void SyncChips()
    {
        foreach (var c in Chips)
            c.IsActive = c.Key switch
            {
                "all" => !_chipIdle && !_chipLarge && _chipKind == "all",
                "idle" => _chipIdle,
                "large" => _chipLarge,
                _ => _chipKind == c.Key
            };
        var all = _targets.Values.Where(t => t.Status != UninstallStatus.Removed).ToList();
        foreach (var c in Chips)
            c.Count = (c.Key switch
            {
                "idle" => all.Count(t => UninstallerService.IsIdle(t.Item)),
                "large" => all.Count(t => UninstallerService.IsLarge(t.Item)),
                "desktop" => all.Count(t => !t.IsStore),
                "store" => all.Count(t => t.IsStore),
                _ => all.Count
            }).ToString("N0");
    }

    /// <summary>The quick filters, applied to one application.</summary>
    public bool PassesChips(UninstallTarget t) =>
        (!_chipIdle || UninstallerService.IsIdle(t.Item)) &&
        (!_chipLarge || UninstallerService.IsLarge(t.Item)) &&
        (_chipKind switch { "desktop" => !t.IsStore, "store" => t.IsStore, _ => true });

    private void BuildSettings()
    {
        _quietSetting = AddSetting(new AppSetting("quiet", "Quiet mode",
            "Off (the default): each uninstaller opens its own window, as it would from Settings, and you answer its questions. " +
            "On: the publisher's silent command is used where it registers one, and Windows Installer packages run with a progress bar only (/qb). " +
            "Applications with no silent command still show their window.",
            AppSettingKind.Bool));
        _quietSetting.BoolValue = AppSettingsStore.GetBool(AppKey, "quiet", false);

        _restorePointSetting = AddSetting(new AppSetting("restorePointFirst", "Create a restore point first",
            "Before a batch starts. " + RestorePoints.StatusLine(), AppSettingKind.Bool));
        _restorePointSetting.BoolValue = AppSettingsStore.GetBool(AppKey, "restorePointFirst", true);

        _scanSetting = AddSetting(new AppSetting("scanLeftovers", "Look for leftovers after each uninstall",
            "Folders, registry keys, shortcuts, services and scheduled tasks named after the application or pointing into its folder. " +
            "They are listed for you to review; nothing is removed until you press Remove leftovers.",
            AppSettingKind.Bool));
        _scanSetting.BoolValue = AppSettingsStore.GetBool(AppKey, "scanLeftovers", true);

        _modeSetting = AddSetting(new AppSetting("deleteMode", "How leftover files are removed",
            "The default sends files in your profile to the Recycle Bin and copies anything outside it to the Restore Center before deleting it. " +
            "Registry keys are always exported to a .reg file in the Restore Center first.",
            AppSettingKind.Choice)
        {
            Options = { "Recycle Bin in your profile, backup outside it", "Back up first (Restore Center)", "Permanent delete" }
        });
        _modeSetting.Choice = AppSettingsStore.GetString(AppKey, "deleteMode", nameof(DeleteMode.RecycleBin)) switch
        {
            nameof(DeleteMode.Backup) => "Back up first (Restore Center)",
            nameof(DeleteMode.Permanent) => "Permanent delete",
            _ => "Recycle Bin in your profile, backup outside it"
        };

        _timeoutSetting = AddSetting(new AppSetting("timeoutMinutes", "Wait for each uninstaller at most",
            "After this long Device Advisor stops waiting and moves on; the uninstaller itself is left running, never ended halfway.",
            AppSettingKind.Choice)
        {
            Options = { "15 minutes", "30 minutes", "60 minutes" }
        });
        _timeoutSetting.Choice = AppSettingsStore.GetString(AppKey, "timeoutMinutes", "30") + " minutes";
        if (!_timeoutSetting.Options.Contains(_timeoutSetting.Choice)) _timeoutSetting.Choice = "30 minutes";
        _settingsReady = true;
    }

    private void BuildTools()
    {
        _apps.Tools.Add(new BladeAction("Select none", "", () =>
        {
            _ticked.Clear();
            _apps.Table.SelectWhere(_ => false);
            UpdateSummary();
            return Task.CompletedTask;
        }));
        _leftovers.Tools.Add(new BladeAction("Select likely", "", () =>
        {
            _leftovers.Table.SelectWhere(r => r.Tag is LeftoverItem l && l.Confidence != LeftoverConfidence.Uncertain);
            UpdateSummary();
            return Task.CompletedTask;
        }, isPrimary: true));
        _leftovers.Tools.Add(new BladeAction("Select none", "", () =>
        {
            _leftovers.Table.SelectWhere(_ => false);
            UpdateSummary();
            return Task.CompletedTask;
        }));
        _leftovers.Tools.Add(new BladeAction("Send what could not be removed to Force Delete", "", () =>
        {
            SendLockedToForceDelete();
            return Task.CompletedTask;
        }));
    }

    private void BuildActions()
    {
        Actions.Add(new BladeAction("Uninstall selected", "", () => UninstallAsync(null), isPrimary: true, isDestructive: true));
        Actions.Add(new BladeAction("Remove leftovers", "", () => RemoveLeftoversAsync(null), isDestructive: true));
        Actions.Add(new BladeAction("Scan selected for leftovers", "", () => ScanLeftoversAsync(null)));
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
        AppSettingsStore.Set(AppKey, "quiet", _quietSetting.BoolValue);
        AppSettingsStore.Set(AppKey, "restorePointFirst", _restorePointSetting.BoolValue);
        AppSettingsStore.Set(AppKey, "scanLeftovers", _scanSetting.BoolValue);
        AppSettingsStore.Set(AppKey, "deleteMode", ModeFromSetting().ToString());
        AppSettingsStore.Set(AppKey, "timeoutMinutes", _timeoutSetting.Choice.Split(' ')[0]);
        AppSettingsStore.Save();
        UpdateStatusChip();
    }

    public DeleteMode ModeFromSetting() => _modeSetting.Choice switch
    {
        "Back up first (Restore Center)" => DeleteMode.Backup,
        "Permanent delete" => DeleteMode.Permanent,
        _ => DeleteMode.RecycleBin
    };

    public bool Quiet => _quietSetting.BoolValue;

    public UninstallerService.Options CurrentOptions() => new()
    {
        Quiet = _quietSetting.BoolValue,
        Timeout = TimeSpan.FromMinutes(int.TryParse(_timeoutSetting.Choice.Split(' ')[0], out var m) ? m : 30)
    };

    // ==================================================================== the list
    public IReadOnlyCollection<UninstallTarget> Applications => _targets.Values;

    /// <summary>Takes a fresh list of applications, keeping the result of anything this page has already acted on.</summary>
    public void Load(IEnumerable<SoftwareItem> items)
    {
        var elevated = Owner.IsElevated;
        var fresh = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var key = KeyOf(item);
            fresh.Add(key);
            if (_targets.TryGetValue(key, out var existing))
            {
                existing.Item = item;
                // Listed again after an uninstall that reported "removed": the entry came back (a reinstall).
                if (existing.Status == UninstallStatus.Removed) existing.Status = UninstallStatus.Ready;
            }
            else _targets[key] = new UninstallTarget(item);
            _targets[key].BlockedReason = UninstallerService.BlockedReason(item, elevated);
        }
        // Gone from the list: removed here (kept, so its row and leftovers stay) or removed elsewhere (dropped).
        foreach (var key in _targets.Keys.Where(k => !fresh.Contains(k)).ToList())
            if (_targets[key].Status != UninstallStatus.Removed)
            {
                _ticked.Remove(_targets[key]);
                _targets.Remove(key);
            }
        _listedAt = DateTime.Now;
        SyncChips();
        BuildAppRows();
        BuildLeftoverRows();
        UpdateStatusChip();
        UpdateSummary();
    }

    private static string KeyOf(SoftwareItem s) => (s.IsStoreApp ? s.PackageFullName : s.RegistryKey) + "|" + s.Name + "|" + s.Version;

    private void BuildAppRows()
    {
        _rebuilding = true;
        try
        {
            _apps.Table.Clear();
            foreach (var t in _targets.Values.Where(PassesChips).OrderBy(t => t.Item.Name, StringComparer.OrdinalIgnoreCase))
                _apps.Table.Add(NewRow(t));
            _apps.Table.Notify();
            _apps.NotifyEmpty();
        }
        finally
        {
            _rebuilding = false;
        }
        _apps.Note = _targets.Count > 0 && _apps.Table.ItemCount < _targets.Count
            ? $"The quick filters show {_apps.Table.ItemCount} of {_targets.Count} applications. Choose All to see every one."
            : "";
    }

    private SelectableRow NewRow(UninstallTarget t)
    {
        var selectable = t.BlockedReason is null && t.Status is not (UninstallStatus.Removed or UninstallStatus.Running or UninstallStatus.Waiting);
        if (!selectable) _ticked.Remove(t);
        return new SelectableRow(t, t.StatusKind, Cells(t))
        {
            Bytes = (long)t.Item.SizeBytes,
            IsSelectable = selectable,
            DisabledReason = t.Status == UninstallStatus.Removed ? "Already removed." : t.BlockedReason,
            IsChecked = selectable && _ticked.Contains(t)
        };
    }

    private static string[] Cells(UninstallTarget t) => new[]
    {
        t.Item.Name + (t.Item.Version.Length > 0 && !t.Item.Name.Contains(t.Item.Version) ? "  " + t.Item.Version : ""),
        t.Item.Publisher,
        t.Item.SizeBytes > 0 ? Fmt.Bytes(t.Item.SizeBytes, 0) : "",
        t.Item.Installed,
        t.Item.Usage?.Cell ?? "",
        t.TypeText,
        t.BlockedReason is not null && t.Status == UninstallStatus.Ready ? (t.IsMachineWide && !t.Item.NoRemove ? "Needs administrator" : "Not removable") : t.StatusText
    };

    /// <summary>Updates one application's row in place (from any thread).</summary>
    private void RefreshRow(UninstallTarget t)
    {
        void Apply()
        {
            var row = _apps.Table.Rows.FirstOrDefault(r => ReferenceEquals(r.Tag, t));
            if (row is null) return;
            row.Cells = Cells(t);
            row.Status = t.StatusKind;
            row.Refresh();
        }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Apply();
        else dispatcher.BeginInvoke(Apply);
    }

    private void SyncTicks()
    {
        if (_rebuilding) return;
        foreach (var row in _apps.Table.Items)
        {
            if (row.Tag is not UninstallTarget t) continue;
            if (row.IsChecked == true) _ticked.Add(t);
            else _ticked.Remove(t);
        }
    }

    // ==================================================================== leftovers rows
    private void BuildLeftoverRows()
    {
        _rebuilding = true;
        try
        {
            _leftovers.Table.Clear();
            foreach (var t in _targets.Values.Where(t => t.Leftovers.Count > 0).OrderBy(t => t.Item.Name, StringComparer.OrdinalIgnoreCase))
            {
                var key = "lo|" + KeyOf(t.Item);
                var header = _leftovers.Table.AddGroup(key, t.Item.Name);
                foreach (var l in t.Leftovers.OrderBy(l => l.Kind).ThenBy(l => l.Path, StringComparer.OrdinalIgnoreCase))
                {
                    var selectable = l.BlockedReason is null && !l.Removed;
                    if (!_leftoverTicks.ContainsKey(l)) _leftoverTicks[l] = l.Confidence != LeftoverConfidence.Uncertain;
                    _leftovers.Table.Add(new SelectableRow(l, l.StatusKind, l.Name, l.KindText, l.Path,
                        l.Outcome.Length > 0 ? l.Outcome : l.Reason, l.Removed ? "Removed" : l.ConfidenceText)
                    {
                        GroupKey = key,
                        Bytes = l.SizeBytes,
                        IsSelectable = selectable,
                        DisabledReason = l.Removed ? "Already removed." : l.BlockedReason,
                        IsChecked = selectable && _leftoverTicks[l]
                    });
                }
                var open = t.Leftovers.Where(l => !l.Removed).ToList();
                header.Summary = $"{open.Count} leftover(s)" + (open.Sum(l => l.SizeBytes) is var b and > 0 ? " · " + Fmt.Bytes(b) : "")
                                 + (t.Leftovers.Count(l => l.Removed) is var r and > 0 ? $" · {r} removed" : "");
            }
            _leftovers.Table.RecomputeGroups();
            _leftovers.Table.Notify();
            _leftovers.NotifyEmpty();
        }
        finally
        {
            _rebuilding = false;
        }
        var scanned = _targets.Values.Where(t => t.LeftoversScanned && t.Leftovers.Count == 0).Select(t => t.Item.Name).ToList();
        _leftovers.Note = scanned.Count > 0 ? "Nothing was left behind by: " + string.Join(", ", scanned.Take(8)) + (scanned.Count > 8 ? $" and {scanned.Count - 8} more" : "") + "." : "";
    }

    private void SyncLeftoverTicks()
    {
        if (_rebuilding) return;
        foreach (var row in _leftovers.Table.Items)
            if (row.Tag is LeftoverItem l && row.IsSelectable) _leftoverTicks[l] = row.IsChecked == true;
    }

    // ==================================================================== uninstall
    protected override Task RunPrimaryAsync() => RefreshAsync();

    /// <summary>Reads the applications again: through the inventory when one is loaded (so the Software page follows), else directly.</summary>
    public Task RefreshAsync() =>
        Run("Read the installed applications", "Reading the uninstall entries and Store packages…", async (progress, ct) =>
        {
            var items = await ReadItemsAsync();
            Application.Current?.Dispatcher.Invoke(() => Load(items));
            return ActionResult.Success($"{items.Count} application(s) listed.");
        });

    private async Task<List<SoftwareItem>> ReadItemsAsync()
    {
        if (Owner.Profile is not null)
        {
            await Owner.RefreshSectionAsync("software", keepBlade: true);
            return UninstallerService.FromProfile(Owner.Profile);
        }
        return await Task.Run(UninstallerService.Collect);
    }

    /// <summary>
    /// Uninstalls the given applications, or the ticked ones, one after the other as one background task. Cancel stops
    /// the batch between two applications; the one already running is always allowed to finish.
    /// </summary>
    public Task UninstallAsync(IReadOnlyList<UninstallTarget>? only, BladeViewModel? blade = null)
    {
        if (IsRunning) return Warn("Something is already running on this page. Wait for it to finish first.");
        var targets = (only ?? _ticked.ToList()).Where(t => t.BlockedReason is null && t.Status != UninstallStatus.Removed)
            .OrderBy(t => t.Item.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0)
        {
            var blocked = (only ?? _ticked.ToList()).FirstOrDefault(t => t.BlockedReason is not null);
            return Warn(blocked is not null ? blocked.Item.Name + ": " + blocked.BlockedReason : "Tick the applications to remove first.");
        }

        var options = CurrentOptions();
        var silent = targets.Count(t => UninstallCommands.Build(t.Item, options.Quiet).Silent);
        var hidden = only is null ? targets.Count(t => !_apps.Table.Items.Any(r => ReferenceEquals(r.Tag, t) && r.MatchesFilter)) : 0;
        var text = $"Uninstall {targets.Count} application(s)?\n\n" +
                   string.Join("\n", targets.Take(12).Select(t => "• " + t.Item.Name + (t.Item.SizeBytes > 0 ? " (" + Fmt.Bytes(t.Item.SizeBytes, 0) + ")" : ""))) +
                   (targets.Count > 12 ? $"\n… and {targets.Count - 12} more" : "") +
                   "\n\nThey run one at a time, never two at once. " +
                   (options.Quiet
                       ? $"Quiet mode is on: {silent} of them will run without questions; the rest show their own window."
                       : "Each uninstaller opens its own window; answer its questions there.") +
                   "\nCancel stops the batch before the next application; the one running is always allowed to finish." +
                   (_restorePointSetting.BoolValue ? "\n" + (Owner.IsElevated ? "A restore point is created first." : "No restore point can be made without administrator rights.") : "") +
                   (hidden > 0 ? $"\n\n{hidden} of them are ticked but hidden by the current filter, and are included." : "") +
                   "\n\nThis cannot be undone from Device Advisor.";
        if (!Answered(Confirm(text), "Uninstall", $"{targets.Count} application(s), quiet={options.Quiet}: " + string.Join("; ", targets.Take(10).Select(t => t.Item.Name))))
            return Task.CompletedTask;

        var restorePoint = _restorePointSetting.BoolValue;
        var scan = _scanSetting.BoolValue;
        var elevated = Owner.IsElevated;
        foreach (var t in targets)
        {
            t.Status = UninstallStatus.Waiting;
            t.Result = "";
            _ticked.Remove(t);
            RefreshRow(t);
        }
        BuildAppRows();

        return Run($"Uninstall {targets.Count} application(s)", "Starting…", async (progress, ct) =>
        {
            var summary = await Task.Run(() => RunBatch(targets, options, restorePoint, scan, elevated, progress, ct));
            return summary;
        }, after: async () =>
        {
            var items = await ReadItemsAsync();
            Load(items);
            if (targets.Any(t => t.Leftovers.Count > 0)) SelectTab(_leftovers);
        }, blade: blade);
    }

    /// <summary>The batch itself, off the UI thread: restore point, then each application in turn, then its leftover scan.</summary>
    internal ActionResult RunBatch(IReadOnlyList<UninstallTarget> targets, UninstallerService.Options options, bool restorePoint, bool scan, bool elevated,
        IProgress<string> progress, CancellationToken ct)
    {
        var notes = new List<string>();
        if (restorePoint)
        {
            if (!elevated) notes.Add("No restore point: that needs administrator rights.");
            else
            {
                progress.Report("Creating a restore point…");
                var rp = RestorePoints.Create($"Device Advisor: before uninstalling {targets.Count} application(s)");
                notes.Add(rp.Message);
            }
        }

        var i = 0;
        foreach (var t in targets)
        {
            i++;
            if (ct.IsCancellationRequested)
            {
                t.Status = UninstallStatus.Cancelled;
                t.Result = "The batch was stopped before this one started. Nothing was changed.";
                RefreshRow(t);
                continue;
            }
            t.Status = UninstallStatus.Running;
            RefreshRow(t);
            progress.Report($"{i} of {targets.Count}: {t.Item.Name}…");
            try
            {
                UninstallerService.UninstallOne(t, options, progress);
            }
            catch (Exception ex)
            {
                t.Status = UninstallStatus.Failed;
                t.Result = "Failed: " + ex.Message;
                Log.Error(AppKey, "Uninstalling " + t.Item.Name + " failed", ex);
            }
            if (t.Status == UninstallStatus.Removed && scan)
            {
                progress.Report($"{i} of {targets.Count}: looking for what {t.Item.Name} left behind…");
                ScanOne(t, elevated, CancellationToken.None);
            }
            RefreshRow(t);
        }

        var removed = targets.Count(t => t.Status == UninstallStatus.Removed);
        var still = targets.Count(t => t.Status == UninstallStatus.StillInstalled);
        var cancelled = targets.Count(t => t.Status == UninstallStatus.Cancelled);
        var failed = targets.Count(t => t.Status == UninstallStatus.Failed);
        var leftovers = targets.Sum(t => t.Leftovers.Count(l => !l.Removed));
        var message = $"{removed} of {targets.Count} removed" +
                      (still > 0 ? $", {still} still installed" : "") + (cancelled > 0 ? $", {cancelled} cancelled" : "") + (failed > 0 ? $", {failed} failed" : "") + "." +
                      (leftovers > 0 ? $" {leftovers} leftover(s) found for review on the Leftovers tab." : "") +
                      "\n" + string.Join("\n", targets.Select(t => t.Item.Name + ": " + t.Status + " — " + t.Result)) +
                      (notes.Count > 0 ? "\n" + string.Join("\n", notes) : "");
        return new ActionResult(failed == 0 && still == 0 && cancelled == 0, message);
    }

    private void ScanOne(UninstallTarget t, bool elevated, CancellationToken ct)
    {
        var others = _targets.Values.Where(o => !ReferenceEquals(o, t) && o.Status != UninstallStatus.Removed).Select(o => o.Item).ToList();
        try
        {
            var found = UninstallerService.ScanLeftovers(t.Item, others, elevated, null, ct);
            lock (t.Leftovers)
            {
                t.Leftovers.Clear();
                t.Leftovers.AddRange(found);
            }
            t.LeftoversScanned = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn(AppKey, "The leftover scan for " + t.Item.Name + " failed: " + ex.Message);
        }
    }

    /// <summary>Scans the given applications, or the ticked ones, for leftovers without uninstalling anything.</summary>
    public Task ScanLeftoversAsync(IReadOnlyList<UninstallTarget>? only, BladeViewModel? blade = null)
    {
        if (IsRunning) return Warn("Something is already running on this page. Wait for it to finish first.");
        var targets = (only ?? _ticked.ToList()).ToList();
        if (targets.Count == 0) return Warn("Tick the applications to scan first.");
        var installed = targets.Where(t => t.Status != UninstallStatus.Removed && UninstallerService.EntryExists(t.Item)).Select(t => t.Item.Name).ToList();
        if (installed.Count > 0 &&
            !Answered(Confirm("Some of these are still installed:\n" + string.Join("\n", installed.Take(8).Select(n => "• " + n)) +
                              "\n\nTheir folders and settings are in use, so what the scan finds is not left over yet. Scan anyway? Nothing is removed until you review the list."),
                "Scan installed for leftovers", string.Join("; ", installed.Take(10))))
            return Task.CompletedTask;

        var elevated = Owner.IsElevated;
        return Run($"Look for leftovers of {targets.Count} application(s)", "Scanning…", (progress, ct) => Task.Run(() =>
        {
            foreach (var t in targets)
            {
                ct.ThrowIfCancellationRequested();
                progress.Report("Looking for what " + t.Item.Name + " left behind…");
                ScanOne(t, elevated, ct);
            }
            var n = targets.Sum(t => t.Leftovers.Count);
            return ActionResult.Success($"{n} possible leftover(s) found for {targets.Count} application(s).");
        }, ct), after: () =>
        {
            BuildLeftoverRows();
            BuildAppRows();
            SelectTab(_leftovers);
            return Task.CompletedTask;
        }, blade: blade);
    }

    // ==================================================================== leftover removal
    /// <summary>Removes the given leftovers, or the ticked ones, through the safety rail.</summary>
    public Task RemoveLeftoversAsync(IReadOnlyList<LeftoverItem>? only, BladeViewModel? blade = null)
    {
        if (IsRunning) return Warn("Something is already running on this page. Wait for it to finish first.");
        var items = (only ?? _leftovers.Table.SelectedRows.Select(r => r.Tag).OfType<LeftoverItem>().ToList())
            .Where(l => !l.Removed && l.BlockedReason is null).ToList();
        if (items.Count == 0) return Warn("Tick the leftovers to remove first. They are on the Leftovers tab.");

        var mode = ModeFromSetting();
        var uncertain = items.Count(l => l.Confidence == LeftoverConfidence.Uncertain);
        var byKind = string.Join(", ", items.GroupBy(l => l.KindText).Select(g => $"{g.Count()} {g.Key.ToLowerInvariant()}(s)"));
        var text = $"Remove {items.Count} leftover(s)? ({byKind})\n\n" +
                   (mode switch
                   {
                       DeleteMode.Backup => "Files and folders are copied to the Restore Center first, then deleted.",
                       DeleteMode.Permanent => "Files and folders are deleted permanently.",
                       _ => "Files and folders in your profile go to the Recycle Bin; anything outside it is copied to the Restore Center first."
                   }) +
                   " Registry keys are exported to a .reg file in the Restore Center before they are deleted, and a key whose export fails is left alone." +
                   (items.Any(l => l.Kind == LeftoverKind.ScheduledTask) ? " A scheduled task's definition is saved there as XML." : "") +
                   (uncertain > 0 ? $"\n\n{uncertain} of them are \"Check first\" matches that could belong to something else." : "") +
                   (only is null ? _leftovers.Table.HiddenSelectedNote("removed") : "");
        if (!Answered(Confirm(text), "Remove leftovers", $"{items.Count} item(s), mode {mode}: " + string.Join("; ", items.Take(10).Select(l => l.Path))))
            return Task.CompletedTask;

        return Run($"Remove {items.Count} leftover(s)", "Removing…", async (progress, ct) =>
        {
            var outcome = await Task.Run(() => UninstallerService.RemoveLeftoversAsync(items, mode, progress, ct), ct);
            lock (_lockedLeftovers)
            {
                foreach (var p in outcome.Locked)
                    if (!_lockedLeftovers.Contains(p, StringComparer.OrdinalIgnoreCase)) _lockedLeftovers.Add(p);
            }
            var problems = outcome.Problems.Count > 0 ? "\n" + string.Join("\n", outcome.Problems.Take(5)) : "";
            var locked = outcome.Locked.Count > 0 ? $"\n{outcome.Locked.Count} item(s) are in use or locked: use “Send what could not be removed to Force Delete” on the Leftovers tab." : "";
            return new ActionResult(outcome.Failed == 0, outcome.Summary + locked + problems);
        }, after: () =>
        {
            BuildLeftoverRows();
            BuildAppRows();
            UpdateSummary();
            return Task.CompletedTask;
        }, blade: blade);
    }

    /// <summary>Queues every leftover file or folder that could not be removed into Force Delete, and opens it.</summary>
    public void SendLockedToForceDelete(IEnumerable<string>? paths = null)
    {
        List<string> list;
        lock (_lockedLeftovers) list = (paths ?? _lockedLeftovers).Where(p => Directory.Exists(p) || File.Exists(p)).ToList();
        if (list.Count == 0)
        {
            _ = Warn("Nothing is waiting for Force Delete: every leftover that was removed went, or none has been removed yet.");
            return;
        }
        Log.Info(AppKey, $"Sending {list.Count} locked leftover(s) to Force Delete");
        Owner.OpenApp(ForceDeleteService.AppKey, page => (page as ForceDeletePageViewModel)?.AddPaths(list));
    }

    // ==================================================================== status and summary
    private void UpdateStatusChip()
    {
        var all = _targets.Values.Where(t => t.Status != UninstallStatus.Removed).ToList();
        if (_listedAt is null || all.Count == 0 && _targets.Count == 0)
        {
            StatusChip = Owner.Profile is null ? "Not read yet — press Refresh list" : "No applications found";
            StatusKind = RowStatus.Info;
        }
        else
        {
            var store = all.Count(t => t.IsStore);
            var idle = all.Count(t => UninstallerService.IsIdle(t.Item));
            var removed = _targets.Values.Count(t => t.Status == UninstallStatus.Removed);
            StatusChip = $"{all.Count} application(s) · {all.Count - store} desktop · {store} Store" + (idle > 0 ? $" · {idle} not used in 6 months" : "") +
                         (removed > 0 ? $" · {removed} removed this session" : "");
            StatusKind = RowStatus.Info;
        }
        if (!Owner.IsElevated)
        {
            StatusChip += " · standard user: applications installed for all users need administrator rights";
            StatusKind = RowStatus.Warning;
        }
    }

    protected override void UpdateSummary()
    {
        if (_apps is null || _leftovers is null) return; // the base calls this during the first AddTab
        if (SelectedTab == _leftovers)
        {
            var sel = _leftovers.Table.SelectedRows.Select(r => r.Tag).OfType<LeftoverItem>().ToList();
            var open = _targets.Values.SelectMany(t => t.Leftovers).Where(l => !l.Removed).ToList();
            SummaryText = sel.Count == 0 ? "No leftovers selected" : $"{sel.Count} of {open.Count} leftover(s) selected · {Fmt.Bytes(sel.Sum(l => l.SizeBytes))}";
            SummaryDetail = open.Count == 0 ? "Nothing waiting for review" : $"{open.Count} found · {Fmt.Bytes(open.Sum(l => l.SizeBytes))} in files and folders";
            var unsure = sel.Count(l => l.Confidence == LeftoverConfidence.Uncertain);
            Warning = unsure > 0 ? $"{unsure} selected leftover(s) are \"Check first\" matches: read why each is listed before removing it." : "";
            return;
        }

        var ticked = _ticked.Where(t => t.BlockedReason is null && t.Status != UninstallStatus.Removed).ToList();
        var listed = _targets.Values.Count(t => t.Status != UninstallStatus.Removed);
        SummaryText = ticked.Count == 0 ? "Nothing selected" : $"{ticked.Count} of {listed} selected · {Fmt.Bytes(ticked.Aggregate(0UL, (a, t) => a + t.Item.SizeBytes))}";
        SummaryDetail = $"{listed} application(s) · {Fmt.Bytes(_targets.Values.Where(t => t.Status != UninstallStatus.Removed).Aggregate(0UL, (a, t) => a + t.Item.SizeBytes))} as their entries report it";
        var hiddenTicked = ticked.Count(t => !PassesChips(t));
        Warning = hiddenTicked > 0 ? $"{hiddenTicked} ticked application(s) are hidden by the quick filters and will be uninstalled too." : "";
    }

    // ==================================================================== helpers
    private Task Warn(string message)
    {
        if (Application.Current?.MainWindow is { } w)
            MessageBox.Show(w, message, "Uninstaller", MessageBoxButton.OK, MessageBoxImage.Information);
        else Log.Info(AppKey, message);
        return Task.CompletedTask;
    }

    private static bool Confirm(string text) =>
        MessageBox.Show(Application.Current?.MainWindow, text, "Uninstaller", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    /// <summary>Shows one tab ("apps" or "leftovers"), from a blade.</summary>
    public void SelectTabByKey(string key)
    {
        if (Tabs.FirstOrDefault(t => t.Key == key) is { } tab) SelectTab(tab);
    }

    /// <summary>
    /// Shows the Applications tab with these applications ticked and nothing else (the Installer's Uninstall hand-off).
    /// The list the caller read is loaded first when this page has none yet, or lacks one of them (an app installed
    /// since this page read its list). Nothing runs until Uninstall selected. Returns how many were ticked; a row that
    /// needs administrator rights cannot be ticked.
    /// </summary>
    public int ShowWithTicked(IReadOnlyList<SoftwareItem> listed, IReadOnlyCollection<SoftwareItem> tick, string from)
    {
        var keys = tick.Select(KeyOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (listed.Count > 0 && (_targets.Count == 0 || keys.Any(k => !_targets.ContainsKey(k)))) Load(listed);
        _chipIdle = false;
        _chipLarge = false;
        _chipKind = "all";
        SyncChips();
        Tick(t => keys.Contains(KeyOf(t.Item)));
        SelectTab(_apps);
        Log.Info(AppKey, $"Opened from the {from} with {_ticked.Count} of {keys.Count} application(s) ticked: " + string.Join("; ", _ticked.Select(t => t.Item.Name).Take(10)));
        return _ticked.Count;
    }

    // ==================================================================== self-test seams
    /// <summary>Ticks applications by predicate (the self-test, and the blade's "Uninstall" for one).</summary>
    internal void Tick(Func<UninstallTarget, bool> predicate)
    {
        foreach (var t in _targets.Values.Where(t => t.BlockedReason is null && t.Status != UninstallStatus.Removed))
            if (predicate(t)) _ticked.Add(t);
            else _ticked.Remove(t);
        BuildAppRows();
        UpdateSummary();
    }

    internal IReadOnlyCollection<UninstallTarget> Ticked => _ticked;

    /// <summary>Chip state for the self-test: "idle", "large", "desktop", "store" or "all".</summary>
    internal void SetChip(string key) => Chips.First(c => c.Key == key).Command.Execute(null);

    internal AppTab AppsTab => _apps;
    internal AppTab LeftoversTab => _leftovers;
    internal void RebuildLeftovers() => BuildLeftoverRows();
}
