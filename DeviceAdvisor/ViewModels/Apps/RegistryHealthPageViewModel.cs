using System.Windows;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;

namespace DeviceAdvisor.ViewModels.Apps;

/// <summary>
/// Registry Health: a scan for registry entries that point at files which are gone, grouped by category, with the
/// safe categories ticked and the expert ones not, and fixes that always export the key to the Restore Center first.
/// Framed as tidiness and troubleshooting, never as a speed-up.
/// </summary>
public sealed class RegistryHealthPageViewModel : AppPageViewModel
{
    private readonly AppTab _findings;
    private readonly AppTab _expert;
    private readonly AppTab _backups;
    private readonly Dictionary<RegistryFinding, SelectableRow> _rows = new();
    private RegistryScanResult? _scan;
    private bool _restorePointOffered;

    private AppSetting _exclusions = null!;
    private AppSetting _restorePoint = null!;
    private AppSetting _includeExpert = null!;
    private bool _settingsReady;

    public RegistryHealthPageViewModel(MainViewModel owner)
        : base(owner, RegistryHealthService.AppKey, "Registry Health",
            "A health report of registry entries that point at files which are gone, with safe, backed-up fixes. For tidiness and troubleshooting, not speed.",
            "")
    {
        PrimaryLabel = "Scan";
        PrimaryGlyph = "";

        _findings = AddTab(new AppTab("findings", "Findings",
            RegistryHealthService.Framing + " The safe categories are ticked; every fix exports the key to the Restore Center first. " +
            "Entries on a drive that is not connected are listed but never ticked. Security findings are never changed here.",
            Table())
        {
            EmptyText = "Scan to see which registry entries point at files that are no longer there. A scan only reads; nothing changes until you press Fix selected."
        });
        _expert = AddTab(new AppTab("expert", "Expert", RegistryHealthService.ExpertRisk, Table())
        {
            EmptyText = "Scan to see COM servers and services whose file is missing. Nothing here is ever ticked for you."
        });
        _backups = AddTab(new AppTab("backups", "Backups",
            "Every fix run, with the .reg export of each key it touched. Open one to put it back with one click in the Restore Center.",
            new SelectableTableData("Run", "Entries", "Keys exported", "Note")
            {
                ColumnWeights = new[] { 1.3, 0.7, 0.9, 2.4 },
                TrimmedColumns = new[] { 3 }
            })
        {
            EmptyText = "No fixes yet. Each fix run appears here with its backup."
        });

        BuildSettings();
        BuildTools();
        BuildActions();
        BuildBackupRows();
        UpdateStatusChip();
        UpdateSummary();
    }

    private static SelectableTableData Table() => new("Entry", "Points at", "Key", "Status")
    {
        ColumnWeights = new[] { 1.5, 2.0, 2.4, 1.1 },
        TrimmedColumns = new[] { 0, 1, 2, 3 }
    };

    // ==================================================================== construction
    private void BuildSettings()
    {
        _exclusions = AddSetting(new AppSetting("exclusions", "Never flag these",
            "One per line: a key (HKCU\\Software\\Classes\\MyApp or HKEY_LOCAL_MACHINE\\…) or a folder. Anything at or under it is left out of every scan and the command line.",
            AppSettingKind.Text)
        {
            Placeholder = @"HKCU\Software\Classes\MyApp.Document"
        });
        _exclusions.TextValue = string.Join(Environment.NewLine, RegistryHealthService.SavedExclusions());

        _restorePoint = AddSetting(new AppSetting("restorePointFirst", "Create a restore point before the first fix",
            "On top of the .reg backup every fix makes anyway. " + RestorePoints.StatusLine(), AppSettingKind.Bool));
        _restorePoint.BoolValue = RegistryHealthService.SavedRestorePointFirst();

        _includeExpert = AddSetting(new AppSetting("includeExpert", "Scan the expert categories too",
            "COM / ActiveX servers and services. Listed unticked on the Expert tab; the scan takes a few seconds longer.", AppSettingKind.Bool));
        _includeExpert.BoolValue = AppSettingsStore.GetBool(AppKey, "includeExpert", true);
        _settingsReady = true;
    }

    private void BuildTools()
    {
        _findings.Tools.Add(new BladeAction("Select safe", "", () =>
        {
            _findings.Table.SelectWhere(r => r.Tag is RegistryFinding f && f.PreChecked);
            UpdateSummary();
            return Task.CompletedTask;
        }, isPrimary: true));
        _findings.Tools.Add(new BladeAction("Select none", "", () =>
        {
            _findings.Table.SelectWhere(_ => false);
            UpdateSummary();
            return Task.CompletedTask;
        }));
        _expert.Tools.Add(new BladeAction("Select none", "", () =>
        {
            _expert.Table.SelectWhere(_ => false);
            UpdateSummary();
            return Task.CompletedTask;
        }));
    }

    private void BuildActions()
    {
        Actions.Add(new BladeAction("Fix selected", "", FixSelectedAsync, isPrimary: true, isDestructive: true));
        Actions.Add(new BladeAction("Restore Center", "", () =>
        {
            Owner.ShowBlade(BladeFactory.RestoreCenter(Owner));
            return Task.CompletedTask;
        }));
        Actions.Add(new BladeAction("Persistence page", "", () =>
        {
            Owner.NavigateTo("persistence");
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
        AppSettingsStore.SetList(AppKey, "exclusions", _exclusions.Lines);
        AppSettingsStore.Set(AppKey, "restorePointFirst", _restorePoint.BoolValue);
        AppSettingsStore.Set(AppKey, "includeExpert", _includeExpert.BoolValue);
        AppSettingsStore.Save();
    }

    /// <summary>Adds a key or folder to the exclusions list (from a finding's blade).</summary>
    public void Exclude(string line)
    {
        var lines = _exclusions.Lines.ToList();
        if (!lines.Contains(line, StringComparer.OrdinalIgnoreCase)) lines.Add(line);
        _exclusions.TextValue = string.Join(Environment.NewLine, lines);
        // Hide it now rather than at the next scan.
        foreach (var (f, row) in _rows.ToList())
        {
            if (!RegistryHealthService.IsExcluded(f, new[] { line })) continue;
            foreach (var tab in new[] { _findings, _expert }) tab.Table.Rows.Remove(row);
            _rows.Remove(f);
            _scan?.Findings.Remove(f);
            if (_scan is not null) _scan.Excluded++;
        }
        foreach (var tab in new[] { _findings, _expert })
        {
            tab.Table.RecomputeGroups();
            tab.Table.Notify();
            tab.NotifyEmpty();
        }
        UpdateStatusChip();
        UpdateSummary();
    }

    public IReadOnlyList<RegistryFinding> Findings => _scan?.Findings ?? new List<RegistryFinding>();
    public RegistryScanResult? LastScan => _scan;
    public IReadOnlyList<AppTab> ResultTabs => new[] { _findings, _expert };

    /// <summary>Overridable for the self-test: the keys a scan reads. Null is the real registry.</summary>
    public RegistryHealthService.Roots? RootsOverride { get; set; }

    // ==================================================================== scan
    protected override Task RunPrimaryAsync() => ScanAsync();

    public Task ScanAsync()
    {
        var options = new RegistryHealthService.ScanOptions
        {
            Roots = RootsOverride ?? RegistryHealthService.Roots.System(),
            IncludeExpert = _includeExpert.BoolValue,
            Exclusions = _exclusions.Lines.ToList()
        };
        RegistryScanResult? result = null;
        return Run("Registry Health scan", "Reading the registry…", async (progress, ct) =>
        {
            result = await Task.Run(() => RegistryHealthService.Scan(options, progress, ct), ct);
            var safe = result.Findings.Count(f => f.Safety == RegistrySafety.Safe);
            return ActionResult.Success($"{result.Findings.Count} finding(s) in {Fmt.Duration(result.Duration)}: {safe} in the safe set" +
                                        (result.Problems.Count > 0 ? "; " + result.Problems.Count + " categor(ies) could not be read" : "") + ". Nothing was changed.");
        }, after: () =>
        {
            if (result is not null) ShowScan(result);
            return Task.CompletedTask;
        });
    }

    /// <summary>Puts a scan on screen (also how the self-test feeds the page a scan it ran itself).</summary>
    public void ShowScan(RegistryScanResult result)
    {
        _scan = result;
        _rows.Clear();
        BuildRows(_findings, result.Findings.Where(f => f.Safety != RegistrySafety.Expert));
        BuildRows(_expert, result.Findings.Where(f => f.Safety == RegistrySafety.Expert));
        _expert.Note = result.Findings.Any(f => f.Safety == RegistrySafety.Expert) ? "Nothing on this tab is ticked for you." : "";
        _findings.Note = result.Problems.Count > 0 ? "Not read: " + string.Join("; ", result.Problems.Take(3)) : "";
        UpdateStatusChip();
        UpdateSummary();
    }

    private void BuildRows(AppTab tab, IEnumerable<RegistryFinding> findings)
    {
        tab.Table.Clear();
        var elevated = Owner.IsElevated;
        foreach (var group in findings.GroupBy(f => f.Category).OrderBy(g => RegistryHealthService.InfoFor(g.Key).Order))
        {
            var info = RegistryHealthService.InfoFor(group.Key);
            var header = tab.Table.AddGroup(group.Key.ToString(), info.Name);
            foreach (var f in group.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var blocked = RegistryHealthService.BlockedReason(f, elevated);
                var row = new SelectableRow(f, StatusOf(f), f.Name, f.Target, f.ShortKey + (f.ValueNames.Count > 0 && f.Fix != RegistryFixKind.ClearDefaultValue ? " › " + f.ValueText : ""), StatusText(f, elevated))
                {
                    GroupKey = group.Key.ToString(),
                    IsSelectable = blocked is null && f.Outcome.Length == 0,
                    DisabledReason = blocked ?? (f.Outcome.Length > 0 ? f.Outcome : null)
                };
                row.IsChecked = row.IsSelectable && f.PreChecked;
                _rows[f] = row;
                tab.Table.Add(row);
            }
            UpdateGroupSummary(tab, header);
        }
        tab.Table.RecomputeGroups();
        tab.Table.Notify();
        tab.NotifyEmpty();
    }

    private static RowStatus StatusOf(RegistryFinding f) => f.Outcome == "Fixed" ? RowStatus.Good
        : f.Safety == RegistrySafety.Security ? (f.Note.StartsWith("Security", StringComparison.Ordinal) ? RowStatus.Critical : RowStatus.Info)
        : f.TargetState == TargetState.DriveUnavailable ? RowStatus.Info
        : RowStatus.Warning;

    public static string StatusText(RegistryFinding f, bool elevated)
    {
        if (f.Outcome.Length > 0) return f.Outcome;
        if (f.Safety == RegistrySafety.Security) return "Security: review";
        if (f.TargetState == TargetState.DriveUnavailable) return "Drive not available";
        if (f.IsMachineWide && !elevated) return "Needs administrator";
        if (f.Category == RegistryCategory.EmptyKey) return "Empty";
        return f.Safety == RegistrySafety.Expert ? "Missing (expert)" : "Missing";
    }

    private void UpdateGroupSummary(AppTab tab, SelectableRow header)
    {
        var children = tab.Table.Rows.Where(r => r.IsItem && r.GroupKey == header.GroupKey).ToList();
        var needAdmin = Owner.IsElevated ? 0 : children.Count(r => r.Tag is RegistryFinding { IsMachineWide: true, Safety: not RegistrySafety.Security });
        var drives = children.Count(r => r.Tag is RegistryFinding { TargetState: TargetState.DriveUnavailable });
        header.Summary = $"{children.Count} entr{(children.Count == 1 ? "y" : "ies")}"
                         + (needAdmin > 0 ? $" · {needAdmin} need administrator" : "")
                         + (drives > 0 ? $" · {drives} drive not available" : "");
    }

    // ==================================================================== fix
    private List<RegistryFinding> Selected() =>
        new[] { _findings, _expert }.SelectMany(t => t.Table.SelectedRows).Select(r => r.Tag).OfType<RegistryFinding>().ToList();

    public Task FixSelectedAsync()
    {
        var selected = Selected();
        if (selected.Count == 0) return Warn("Tick the entries to fix first. Run a scan if the list is empty.");
        var expert = selected.Count(f => f.Safety == RegistrySafety.Expert);
        var drives = selected.Count(f => f.TargetState == TargetState.DriveUnavailable);
        var text = $"Fix {selected.Count} registry entr{(selected.Count == 1 ? "y" : "ies")}?\n\n" +
                   "Every key is exported to a .reg file in the Restore Center first; one click there puts it back. " +
                   "An entry that changed since the scan is left alone.\n\n" + RestorePointLine();
        if (expert > 0) text += $"\n\n{expert} of them are expert entries. {RegistryHealthService.ExpertRisk}";
        if (drives > 0) text += $"\n\n{drives} point at a drive that is not connected now; they may work again when it is.";
        text += _findings.Table.HiddenSelectedNote("fixed") + _expert.Table.HiddenSelectedNote("fixed");
        if (!Answered(Confirm(text, expert > 0 || drives > 0), "Fix", $"{selected.Count} entr(ies), {expert} expert: " +
                                                                    string.Join("; ", selected.Take(10).Select(f => f.ShortKey + (f.ValueNames.Count > 0 ? " › " + f.ValueText : "")))))
            return Task.CompletedTask;
        return FixAsync(selected, null);
    }

    /// <summary>Fixes findings as a background task (Fix selected, and "Fix this entry" from a blade).</summary>
    public Task FixAsync(IReadOnlyList<RegistryFinding> findings, BladeViewModel? blade)
    {
        var options = new RegistryHealthService.FixOptions { RestorePointFirst = _restorePoint.BoolValue && !_restorePointOffered };
        _restorePointOffered = true;
        return Run("Fix " + findings.Count + " registry entr" + (findings.Count == 1 ? "y" : "ies"), "Backing up, then fixing…", async (progress, ct) =>
        {
            var outcome = await RegistryHealthService.FixAsync(findings, options, progress, ct);
            var message = outcome.Summary + (outcome.RestorePoint.Length > 0 ? "\n" + outcome.RestorePoint : "") +
                          (outcome.Problems.Count > 0 ? "\n" + string.Join("\n", outcome.Problems.Take(3)) : "");
            return new ActionResult(outcome.Failed == 0 && outcome.Refused.Count == 0, message);
        }, after: () =>
        {
            foreach (var f in findings) RefreshRow(f);
            foreach (var tab in new[] { _findings, _expert })
            {
                tab.Table.RecomputeGroups();
                tab.Table.Notify();
            }
            BuildBackupRows();
            UpdateStatusChip();
            return Task.CompletedTask;
        }, blade: blade);
    }

    private string RestorePointLine()
    {
        if (!_restorePoint.BoolValue) return "No restore point will be made (turned off in Settings); the .reg backups still are.";
        if (_restorePointOffered) return "A restore point was already offered this session; the .reg backups are still made.";
        return Owner.IsElevated
            ? "A restore point is created first. " + RestorePoints.StatusLine()
            : "A restore point needs administrator rights, so none will be made; the .reg backups still are.";
    }

    private void RefreshRow(RegistryFinding f)
    {
        if (!_rows.TryGetValue(f, out var row)) return;
        row.Cells = new[] { row.Cells[0], row.Cells[1], row.Cells[2], StatusText(f, Owner.IsElevated) };
        row.Status = StatusOf(f);
        if (f.Outcome.Length > 0)
        {
            row.IsChecked = false;
            row.IsSelectable = false;
            row.DisabledReason = f.Outcome;
        }
        row.Refresh();
    }

    // ==================================================================== backups tab
    public void BuildBackupRows()
    {
        _backups.Table.Clear();
        foreach (var run in FileOps.ListRuns(AppKey))
        {
            var exports = RegistryBackup.Exports(run.Folder).Length;
            _backups.Table.Add(new SelectableRow(run, RowStatus.Good, Fmt.DateTime(run.Created), EntriesIn(run.Note), exports.ToString("N0"), run.Note)
            {
                IsSelectable = false
            });
        }
        _backups.Table.Notify();
        _backups.NotifyEmpty();
    }

    private static string EntriesIn(string note)
    {
        var m = System.Text.RegularExpressions.Regex.Match(note, @"(\d+) entr");
        return m.Success ? m.Groups[1].Value : "";
    }

    // ==================================================================== status and summary
    private void UpdateStatusChip()
    {
        if (_scan is null)
        {
            StatusChip = "Not scanned yet · a health report, not a speed-up";
            StatusKind = RowStatus.Info;
        }
        else
        {
            var safe = _scan.Findings.Count(f => f.Safety == RegistrySafety.Safe);
            var expert = _scan.Findings.Count(f => f.Safety == RegistrySafety.Expert);
            var security = _scan.Findings.Count(f => f.Safety == RegistrySafety.Security);
            StatusChip = $"{safe} safe · {expert} expert · {security} security · scanned {Fmt.DateTime(_scan.When)}";
            StatusKind = security > 0 ? RowStatus.Warning : safe + expert > 0 ? RowStatus.Info : RowStatus.Good;
        }
        if (!Owner.IsElevated) StatusChip += " · standard user: machine-wide (HKLM) fixes need administrator rights";
    }

    protected override void UpdateSummary()
    {
        if (_findings is null || _expert is null) return; // base SelectTab runs this during the first AddTab
        var selected = Selected();
        var listed = _rows.Count;
        SummaryText = listed == 0 ? "Nothing listed" : selected.Count == 0 ? "Nothing selected" : $"{selected.Count} of {listed} selected";
        if (_scan is null)
        {
            SummaryDetail = "A scan only reads the registry. Fixes are backed up to the Restore Center first.";
            Warning = "";
            return;
        }
        var needAdmin = Owner.IsElevated ? 0 : _scan.Findings.Count(f => f.IsMachineWide && f.Safety != RegistrySafety.Security);
        var drives = _scan.Findings.Count(f => f.TargetState == TargetState.DriveUnavailable);
        SummaryDetail = $"{listed} listed"
                        + (needAdmin > 0 ? $" · {needAdmin} need administrator" : "")
                        + (drives > 0 ? $" · {drives} on a drive that is not available" : "")
                        + (_scan.Excluded > 0 ? $" · {_scan.Excluded} hidden by your exclusions" : "")
                        + $" · scanned in {Fmt.Duration(_scan.Duration)}";
        var expertTicked = selected.Count(f => f.Safety == RegistrySafety.Expert);
        Warning = expertTicked > 0 ? $"{expertTicked} expert entr{(expertTicked == 1 ? "y is" : "ies are")} ticked. Expert findings can be false positives." : "";
    }

    // ==================================================================== helpers
    private Task Warn(string message)
    {
        MessageBox.Show(Application.Current?.MainWindow, message, "Registry Health", MessageBoxButton.OK, MessageBoxImage.Information);
        return Task.CompletedTask;
    }

    private static bool Confirm(string text, bool strong) =>
        MessageBox.Show(Application.Current?.MainWindow, text, "Registry Health", MessageBoxButton.YesNo,
            strong ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
}
