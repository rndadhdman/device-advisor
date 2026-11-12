using System.Globalization;
using System.IO;
using System.Windows;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.Services.Drivers;

namespace DeviceAdvisor.ViewModels.Apps;

/// <summary>
/// Driver Finder: every device in this PC, what the PC maker, the component makers and Windows Update offer for it,
/// and whether that is newer than what is installed — with download, install (restore point and backup first),
/// and driver backup / restore. Nothing installs without an explicit, confirmed action.
/// </summary>
public sealed class DriverFinderPageViewModel : AppPageViewModel
{
    public const string AppKeyName = DriverFinderService.AppKey;

    private readonly AppTab _updates;
    private readonly AppTab _all;
    private readonly AppTab _sources;
    private readonly AppTab _backups;

    private DriverScanResult? _scan;
    private string _chip = "all";
    private readonly Dictionary<DriverFinding, (bool Ok, string Text)> _results = new();
    private List<DriverBackupInfo> _backupList = new();
    private List<DriverStorePackage> _store = new();
    private string _storeNote = "";
    private bool _backupsLoaded;
    private bool _backupsLoading;

    private readonly Dictionary<string, AppSetting> _sourceSettings = new(StringComparer.OrdinalIgnoreCase);
    private AppSetting _optional = null!;
    private AppSetting _restorePoint = null!;
    private AppSetting _backupBefore = null!;
    private AppSetting _firmware = null!;
    private AppSetting _serial = null!;
    private AppSetting _cacheHours = null!;
    private bool _settingsReady;

    public DriverFinderPageViewModel(MainViewModel owner)
        : base(owner, AppKeyName, "Driver Finder",
            "Find the latest official drivers for every device in this PC, compare them with what is installed, and download, install or back them up",
            "")
    {
        PrimaryLabel = "Scan";
        PrimaryGlyph = "";

        _updates = AddTab(new AppTab("updates", "Updates",
            "Newer drivers, drivers for devices that have none, and model-level packages (BIOS, firmware, utilities) from the official sources. Tick what to download or install; double-click a row for every offer and its details.",
            new SelectableTableData("Device", "Installed", "Latest", "Date", "Source", "Category", "Size", "Status")
            {
                ColumnWeights = new[] { 2.4, 1.1, 1.3, 0.8, 1.0, 0.7, 0.6, 1.3 },
                TrimmedColumns = new[] { 1, 2, 4 }
            })
        {
            EmptyText = "Run a scan to compare the installed drivers with what the PC maker, NVIDIA/AMD/Intel and Windows Update offer."
        });
        _all = AddTab(new AppTab("devices", "All devices",
            "Every device Windows knows about — connected now or before — grouped by class, with what was found for it. The chips above narrow the list.",
            new SelectableTableData("Device", "Status", "Installed", "Latest", "Source", "Hardware id")
            {
                ColumnWeights = new[] { 2.2, 1.2, 1.1, 1.1, 0.9, 2.0 },
                TrimmedColumns = new[] { 2, 3, 5 }
            })
        {
            EmptyText = "Run a scan to list every device."
        });
        _sources = AddTab(new AppTab("sources", "Sources",
            "Every source Driver Finder knows, whether it applies to this PC, and what it answered. A failure here is shown, never hidden.",
            new SelectableTableData("Source", "Applies", "Result", "Message", "Offers", "Time", "Endpoint")
            {
                ColumnWeights = new[] { 1.2, 0.6, 0.6, 2.4, 0.5, 0.5, 1.6 },
                TrimmedColumns = new[] { 3, 6 }
            })
        {
            EmptyText = "Run a scan to see what each source answered."
        });
        _backups = AddTab(new AppTab("backups", "Backups",
            "Driver backups made by Driver Finder (before every install, and on request), and the third-party packages in the Windows driver store.",
            new SelectableTableData("Item", "Date", "Version / packages", "Provider / size", "Class / reason", "State")
            {
                ColumnWeights = new[] { 1.8, 0.9, 1.0, 1.4, 1.6, 1.2 },
                TrimmedColumns = new[] { 3, 4 }
            })
        {
            EmptyText = "Loading the backups and the driver store…"
        });

        BuildChips();
        BuildTools();
        BuildSettings();
        BuildActions();
        UpdateStatusChip();
        UpdateSummary();
        _ = LoadLastAsync();
    }

    // ==================================================================== construction
    private void BuildChips()
    {
        foreach (var (key, label) in new[] { ("all", "All"), ("updates", "Updates"), ("nodriver", "No driver"), ("uptodate", "Up to date"), ("notfound", "Not found") })
        {
            Chips.Add(new AppChip(key, label, chip =>
            {
                _chip = chip.Key;
                foreach (var c in Chips) c.IsActive = c.Key == chip.Key;
                BuildDeviceRows();
                SelectTab(_all);
            })
            {
                IsActive = key == _chip
            });
        }
        OnPropertyChanged(nameof(HasChips));
    }

    private void BuildTools()
    {
        _updates.Tools.Add(new BladeAction("Select recommended", "", () =>
        {
            _updates.Table.SelectWhere(r => r.Tag is DriverFinding f && Recommended(f));
            UpdateSummary();
            return Task.CompletedTask;
        }, isPrimary: true));
        _updates.Tools.Add(new BladeAction("Select all", "", () =>
        {
            _updates.Table.SelectWhere(_ => true);
            UpdateSummary();
            return Task.CompletedTask;
        }));
        _updates.Tools.Add(new BladeAction("Select none", "", () =>
        {
            _updates.Table.SelectWhere(_ => false);
            UpdateSummary();
            return Task.CompletedTask;
        }));

        _backups.Tools.Add(new BladeAction("Back up all drivers…", "", () => BackupAllAsync(null), isPrimary: true));
        _backups.Tools.Add(new BladeAction("Load backup from folder…", "", LoadBackupFromFolderAsync));
        _backups.Tools.Add(new BladeAction("Restore…", "", () =>
        {
            var backup = SelectedBackups().FirstOrDefault() ?? _backupList.FirstOrDefault(b => b.PackageCount > 0);
            if (backup is null) return Info("There is no driver backup yet. Use Back up all drivers…, or Load backup from folder… for one on a flash drive.");
            Owner.ShowBlade(BladeFactory.DriverBackupBlade(Owner, this, backup));
            return Task.CompletedTask;
        }));
        _backups.Tools.Add(new BladeAction("Open folder", "", () =>
        {
            var backup = SelectedBackups().FirstOrDefault();
            var folder = backup?.Folder ?? DriverBackupService.Root;
            if (backup is null) Directory.CreateDirectory(folder);
            if (!Directory.Exists(folder)) return Info("The folder is not there (is the drive plugged in?):\n" + folder);
            ManagementService.OpenFolder(folder);
            return Task.CompletedTask;
        }));
        _backups.Tools.Add(new BladeAction("Delete", "", () =>
            DeleteOrForgetAsync(SelectedBackups().ToList(), null), isDestructive: true));
        _backups.Tools.Add(new BladeAction("Remove superseded…", "", () => RemoveSupersededAsync(_store.Where(p => p.IsSuperseded && !p.InUse).ToList(), null),
            isDestructive: true,
            disabledReason: Owner.IsElevated ? null : "Removing packages from the driver store needs administrator rights."));
        _backups.Tools.Add(new BladeAction("Refresh", "", () =>
        {
            _backupsLoaded = false;
            return LoadBackupsAsync();
        }));
    }

    private void BuildSettings()
    {
        foreach (var source in DriverFinderService.Sources)
        {
            var s = AddSetting(new AppSetting("source." + source.Key, "Use " + source.Name, source.Description, AppSettingKind.Bool));
            s.BoolValue = AppSettingsStore.GetBool(AppKey, "source." + source.Key, true);
            _sourceSettings[source.Key] = s;
        }
        _optional = AddSetting(new AppSetting("includeOptional", "Include optional updates",
            "List optional packages too: Windows Update's optional drivers and the maker's utilities. Off lists only recommended packages.", AppSettingKind.Bool));
        _optional.BoolValue = AppSettingsStore.GetBool(AppKey, "includeOptional", true);
        _restorePoint = AddSetting(new AppSetting("restorePoint", "Create a restore point before installing",
            "Windows makes at most one restore point a day; when one was made recently, the install says so and goes ahead without a new one.", AppSettingKind.Bool));
        _restorePoint.BoolValue = AppSettingsStore.GetBool(AppKey, "restorePoint", true);
        _backupBefore = AddSetting(new AppSetting("backupBefore", "Back up the current driver before installing",
            "Exports the device's current third-party driver package (pnputil /export-driver) to the Backups tab first, so it can be put back.", AppSettingKind.Bool));
        _backupBefore.BoolValue = AppSettingsStore.GetBool(AppKey, "backupBefore", true);
        _firmware = AddSetting(new AppSetting("allowFirmware", "Allow BIOS and firmware installs",
            "Off by default. While off, BIOS and firmware updates can be downloaded and their pages opened, but not installed. When on, they install one at a time, never in a batch, after a warning about power and BitLocker.",
            AppSettingKind.Bool));
        _firmware.BoolValue = AppSettingsStore.GetBool(AppKey, "allowFirmware", false);
        _serial = AddSetting(new AppSetting("allowSerial", "Send the serial number to the PC maker's own site when its lookup needs it",
            "Off by default. Some makers only list a PC's drivers by its serial number (service tag). When on, it is sent only to that maker's own support site, and never written to the log or the saved report.",
            AppSettingKind.Bool));
        _serial.BoolValue = AppSettingsStore.GetBool(AppKey, "allowSerial", false);
        _cacheHours = AddSetting(new AppSetting("cacheHours", "Keep downloaded catalogs for (hours)",
            "Makers' catalogs are cached in the app's data folder (DriverFinder\\Cache) and downloaded again after this many hours.", AppSettingKind.Text)
        {
            Placeholder = "24"
        });
        _cacheHours.TextValue = AppSettingsStore.GetString(AppKey, "cacheHours", "24");
        _settingsReady = true;
    }

    private void BuildActions()
    {
        var admin = Owner.IsElevated ? null : "Installing drivers needs administrator rights. Use “Restart as administrator”, or Download only.";
        Actions.Add(new BladeAction("Download & install", "", () => InstallAsync(Chosen(), null), isPrimary: true, disabledReason: admin));
        Actions.Add(new BladeAction("Download only", "", () => DownloadOnlyAsync(Chosen(), null)));
        Actions.Add(new BladeAction("Open vendor page", "", () =>
        {
            var chosen = Chosen();
            if (chosen.Count == 0) return Info("Tick the rows whose pages you want to open.");
            if (chosen.Count > 5 && !Confirm($"Open {chosen.Count} pages in the browser?")) return Task.CompletedTask;
            var opened = chosen.Count(f => OpenVendorPage(f).Ok);
            if (opened < chosen.Count) return Info($"{opened} page(s) opened; {chosen.Count - opened} row(s) have no vendor page.");
            return Task.CompletedTask;
        }));
        Actions.Add(new BladeAction("Back up all drivers…", "", () => BackupAllAsync(null)));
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
        foreach (var (key, s) in _sourceSettings) AppSettingsStore.Set(AppKey, "source." + key, s.BoolValue);
        AppSettingsStore.Set(AppKey, "includeOptional", _optional.BoolValue);
        AppSettingsStore.Set(AppKey, "restorePoint", _restorePoint.BoolValue);
        AppSettingsStore.Set(AppKey, "backupBefore", _backupBefore.BoolValue);
        AppSettingsStore.Set(AppKey, "allowFirmware", _firmware.BoolValue);
        AppSettingsStore.Set(AppKey, "allowSerial", _serial.BoolValue);
        AppSettingsStore.Set(AppKey, "cacheHours", _cacheHours.TextValue.Trim());
        AppSettingsStore.Save();
        UpdateStatusChip();
        UpdateSummary();
    }

    // ==================================================================== state the blades read
    public DriverScanResult? Scan => _scan;
    public bool AllowFirmware => _firmware.BoolValue;
    public bool FromDisk => _scan?.FromDisk == true;
    public IReadOnlyList<DriverStorePackage> Store => _store;
    public IReadOnlyList<DriverBackupInfo> Backups => _backupList;

    public string? LastResult(DriverFinding f) => _results.TryGetValue(f, out var r) ? r.Text : null;

    public TimeSpan CatalogTtl =>
        int.TryParse(_cacheHours.TextValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) && h is >= 0 and <= 24 * 30
            ? TimeSpan.FromHours(h)
            : TimeSpan.FromHours(24);

    private DriverFinderService.Options CurrentOptions() => new()
    {
        AllowSerial = _serial.BoolValue,
        IncludeOptional = _optional.BoolValue,
        CatalogTtl = CatalogTtl,
        IsEnabled = key => !_sourceSettings.TryGetValue(key, out var s) || s.BoolValue
    };

    // ==================================================================== scanning
    protected override Task RunPrimaryAsync() => ScanAsync();

    public Task ScanAsync()
    {
        var options = CurrentOptions();
        var enabled = DriverFinderService.Sources.Count(s => options.IsEnabled!(s.Key));
        return Run("Driver Finder scan", $"Reading every device and asking {enabled} source(s)…", async (progress, ct) =>
        {
            var r = await DriverFinderService.ScanAsync(options, progress, ct);
            _scan = r;
            _results.Clear();
            var failed = r.Sources.Where(s => !s.Ok).ToList();
            var message = $"{r.Devices.Count} device(s), {r.UpdateCount} update(s), " +
                          $"{r.Findings.Count(f => f.Status == FindingStatus.SystemPackage)} model-level package(s); " +
                          $"{r.Sources.Count(s => s.Applies && s.Ok)} source(s) answered" +
                          (failed.Count > 0 ? $", {failed.Count} failed: " + string.Join("; ", failed.Select(s => s.SourceName + " — " + s.Message)) : "") + ".";
            return new ActionResult(failed.Count == 0, message);
        }, after: () =>
        {
            RebuildAll();
            _backupsLoaded = false;
            if (ReferenceEquals(SelectedTab, _backups)) _ = LoadBackupsAsync();
            return Task.CompletedTask;
        });
    }

    private async Task LoadLastAsync()
    {
        try
        {
            var last = await Task.Run(DriverFinderService.LoadLast);
            if (last is null || _scan is not null) return;
            _scan = last;
            RebuildAll();
        }
        catch (Exception ex)
        {
            Log.Warn(Key, "The saved scan could not be shown: " + ex.Message);
        }
    }

    // ==================================================================== rows
    private void RebuildAll()
    {
        BuildUpdateRows();
        BuildDeviceRows();
        BuildSourceRows();
        UpdateStatusChip();
        UpdateSummary();
    }

    private static bool IsUpdateRow(DriverFinding f) =>
        f.Status is FindingStatus.UpdateAvailable or FindingStatus.NoDriverInstalled or FindingStatus.SystemPackage;

    private bool Recommended(DriverFinding f) =>
        f.Status is FindingStatus.UpdateAvailable or FindingStatus.NoDriverInstalled
        && f.Best is { } b && b.Importance != DriverImportance.Optional && !DriverInstaller.IsFirmware(b)
        && DriverInstaller.InstallRefusal(f, AllowFirmware, FromDisk) is null;

    private void BuildUpdateRows()
    {
        var table = _updates.Table;
        table.Clear();
        if (_scan is not null)
        {
            var rows = _scan.Findings.Where(IsUpdateRow).ToList();
            foreach (var group in rows.GroupBy(UpdateGroup).OrderBy(g => GroupOrder(g.Key)).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var header = table.AddGroup("u|" + group.Key, group.Key);
                header.Summary = group.Count() + " item(s)";
                foreach (var f in group.OrderBy(f => f.Title, StringComparer.OrdinalIgnoreCase))
                {
                    var row = new SelectableRow(f, RowStatusFor(f), UpdateCells(f))
                    {
                        GroupKey = "u|" + group.Key,
                        Bytes = f.Best?.SizeBytes ?? 0,
                        IsChecked = Recommended(f) && !_results.ContainsKey(f)
                    };
                    table.Add(row);
                }
            }
            table.RecomputeGroups();
            _updates.Note = (_scan.FromDisk ? $"Last scanned {Fmt.DateTime(_scan.Finished)} (the saved report). Scan again before installing: Windows Update items need a fresh scan. " : "")
                            + (rows.Count == 0 ? "Nothing newer was found for this PC." : "");
            _updates.EmptyText = "Nothing newer was found. The All devices tab lists every device with what was found for it.";
        }
        table.Notify();
        _updates.NotifyEmpty();
    }

    private static string UpdateGroup(DriverFinding f)
    {
        if (f.Device is { } d) return ClassLabel(d.Class);
        return f.Best?.Category switch
        {
            DriverCategory.Bios or DriverCategory.Firmware => "BIOS and firmware",
            DriverCategory.Application => "Utilities from the PC maker",
            _ => "Model-level packages"
        };
    }

    private static int GroupOrder(string key) => key switch
    {
        "BIOS and firmware" => 0,
        "Model-level packages" => 8,
        "Utilities from the PC maker" => 9,
        _ => 1
    };

    private string[] UpdateCells(DriverFinding f)
    {
        var b = f.Best;
        return new[]
        {
            f.Title,
            f.InstalledVersion.Length > 0 ? f.InstalledVersion : f.Device is { HasNoDriver: true } ? "none" : "",
            f.LatestVersion,
            Fmt.Date(f.LatestDate),
            b?.SourceName ?? "",
            CategoryText(b?.Category ?? DriverCategory.Driver),
            b is { SizeBytes: > 0 } ? Fmt.Bytes(b.SizeBytes) : "",
            _results.TryGetValue(f, out var r) ? r.Text : StatusText(f)
        };
    }

    private void BuildDeviceRows()
    {
        var table = _all.Table;
        table.Clear();
        if (_scan is not null)
        {
            var byDevice = _scan.Findings.Where(f => f.Device is not null).GroupBy(f => f.Device!).ToDictionary(g => g.Key, g => g.First());
            var listed = _scan.Devices.Where(d => !d.IsSystemPlumbing || byDevice.ContainsKey(d)).ToList();
            var counts = new Dictionary<string, int>
            {
                ["all"] = _scan.Devices.Count,
                ["updates"] = 0, ["nodriver"] = 0, ["uptodate"] = 0, ["notfound"] = 0
            };
            foreach (var d in listed)
                foreach (var key in ChipKeys(byDevice.TryGetValue(d, out var f) ? f : null, d))
                    counts[key]++;
            foreach (var chip in Chips) chip.Count = counts.TryGetValue(chip.Key, out var n) ? n.ToString("N0", CultureInfo.InvariantCulture) : "";

            var shown = listed.Where(d => _chip == "all" || ChipKeys(byDevice.TryGetValue(d, out var f) ? f : null, d).Contains(_chip)).ToList();
            foreach (var group in shown.GroupBy(d => ClassLabel(d.Class)).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var key = "d|" + group.Key;
                var header = table.AddGroup(key, group.Key);
                header.Summary = group.Count() + " device(s)" + (group.Count(d => !d.IsPresent) is var gone and > 0 ? $" · {gone} not connected" : "");
                foreach (var d in group.OrderBy(d => !d.IsPresent).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                    table.Add(DeviceRow(d, byDevice.TryGetValue(d, out var f) ? f : null, key));
            }

            // System plumbing: listed so "every device" is true, folded away because no maker publishes drivers for it.
            if (_chip == "all")
            {
                var plumbing = _scan.Devices.Where(d => d.IsSystemPlumbing && !byDevice.ContainsKey(d)).ToList();
                if (plumbing.Count > 0)
                {
                    const string key = "d|~plumbing";
                    var header = table.AddGroup(key, "System devices (Windows' own: software devices, volumes, processors, ACPI)");
                    header.Summary = plumbing.Count + " device(s) · no maker publishes drivers for these";
                    header.IsExpanded = false;
                    foreach (var d in plumbing.OrderBy(d => d.Class, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                        table.Add(DeviceRow(d, null, key));
                }
            }
            table.RecomputeGroups();
            table.ApplyFilter();
            _all.Note = _scan.InventoryNote.Length > 0 ? "Inventory: " + _scan.InventoryNote + "." : "";
            _all.EmptyText = "No device matches this chip.";
        }
        table.Notify();
        _all.NotifyEmpty();
    }

    private SelectableRow DeviceRow(DeviceRecord d, DriverFinding? f, string groupKey)
    {
        var finding = f ?? new DriverFinding
        {
            Device = d,
            Status = FindingStatus.NotFound,
            InstalledVersion = d.DriverVersion,
            InstalledDate = d.DriverDate,
            Summary = d.IsPresent
                ? "A system device that Windows provides the driver for; no maker publishes drivers for it."
                : "A system device that is not present right now."
        };
        return new SelectableRow(finding, f is null ? RowStatus.None : RowStatusFor(f),
            d.Name,
            f is null ? (d.IsPresent ? "System device" : "Not connected") : StatusText(f),
            d.DriverVersion.Length > 0 ? d.DriverVersion : d.HasNoDriver ? "none" : "",
            f?.LatestVersion ?? "",
            f?.Best?.SourceName ?? "",
            d.HardwareIds.FirstOrDefault() ?? d.InstanceId)
        {
            GroupKey = groupKey,
            Bytes = f?.Best?.SizeBytes ?? 0,
            IsSelectable = f?.Best is not null,
            DisabledReason = f?.Best is null ? "No source lists a package for this device." : null
        };
    }

    private static IEnumerable<string> ChipKeys(DriverFinding? f, DeviceRecord d)
    {
        if (f is null) yield break;
        switch (f.Status)
        {
            case FindingStatus.UpdateAvailable: yield return "updates"; break;
            case FindingStatus.NoDriverInstalled: yield return "updates"; yield return "nodriver"; break;
            case FindingStatus.MissingNoOffer: yield return "nodriver"; break;
            case FindingStatus.UpToDate or FindingStatus.InstalledIsNewer: yield return "uptodate"; break;
            case FindingStatus.NotFound or FindingStatus.CheckManually: yield return "notfound"; break;
        }
        if (d.HasNoDriver && f.Status is not (FindingStatus.NoDriverInstalled or FindingStatus.MissingNoOffer)) yield return "nodriver";
    }

    private void BuildSourceRows()
    {
        var table = _sources.Table;
        table.Clear();
        var results = _scan?.Sources ?? new List<DriverSourceResult>();
        foreach (var s in DriverFinderService.Sources)
        {
            var r = results.FirstOrDefault(x => string.Equals(x.SourceKey, s.Key, StringComparison.OrdinalIgnoreCase))
                    ?? new DriverSourceResult { SourceKey = s.Key, SourceName = s.Name, Applies = true, Ok = true, Message = _scan is null ? "Not asked yet" : "Not part of the last scan" };
            var status = !r.Applies ? RowStatus.None : r.Ok ? (r.Offers.Count > 0 ? RowStatus.Good : RowStatus.Info) : RowStatus.Critical;
            table.Add(new SelectableRow(r, status,
                s.Name,
                r.Applies ? "Yes" : "No",
                !r.Applies ? "—" : r.Ok ? "OK" : "Failed",
                r.Message,
                r.Applies && r.Ok ? r.Offers.Count.ToString("N0", CultureInfo.InvariantCulture) : "",
                r.Duration > TimeSpan.Zero ? r.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s" : "",
                r.Endpoint)
            {
                IsSelectable = false,
                DisabledReason = "Sources are not selectable; double-click one to see its offers."
            });
        }
        table.Notify();
        _sources.Note = DriverFinderService.SourceProblems.Count > 0
            ? "Some sources could not be loaded: " + string.Join("; ", DriverFinderService.SourceProblems)
            : $"{DriverFinderService.Sources.Count} source(s). Turn any of them off in Settings.";
        _sources.EmptyText = "No driver source is built into this copy of Device Advisor.";
        _sources.NotifyEmpty();
    }

    // ---- backups tab ---------------------------------------------------------------------------------------------
    protected override void OnTabChanged(AppTab tab)
    {
        if (_backups is not null && ReferenceEquals(tab, _backups) && !_backupsLoaded) _ = LoadBackupsAsync();
        if (_sources is not null && ReferenceEquals(tab, _sources) && _sources.Table.Rows.Count == 0) BuildSourceRows();
    }

    public async Task LoadBackupsAsync()
    {
        if (_backupsLoading) return;
        _backupsLoading = true;
        try
        {
            var devices = _scan?.Devices;
            var external = ExternalFolders();
            var (backups, store, note) = await Task.Run(() =>
            {
                var list = DriverBackupService.ListBackups(external);
                var d = devices ?? DeviceInventory.Read();
                var packages = DriverBackupService.EnumerateStore(d, out var n);
                return (list, packages, n);
            });
            _backupList = backups;
            _store = store;
            _storeNote = note;
            _backupsLoaded = true;
            BuildBackupRows();
        }
        catch (Exception ex)
        {
            _backups.Note = "The backups could not be listed: " + ex.Message;
        }
        finally
        {
            _backupsLoading = false;
        }
    }

    private void BuildBackupRows()
    {
        var table = _backups.Table;
        table.Clear();
        const string backupsKey = "b|backups";
        var header = table.AddGroup(backupsKey, "Saved driver backups");
        header.Summary = _backupList.Count == 0 ? "none yet" : $"{_backupList.Count} backup(s) · {Fmt.Bytes(_backupList.Sum(b => b.SizeBytes))}";
        foreach (var b in _backupList)
        {
            var missing = b.IsExternal && !Directory.Exists(b.Folder);
            var where = b.IsExternal ? " · on " + b.Folder : "";
            var name = (b.IsLooseFolder ? "Driver files · " + Path.GetFileName(b.Folder.TrimEnd('\\'))
                           : b.SystemModel.Length > 0 ? "Backup · " + b.SystemModel
                           : "Backup " + b.RunId)
                       + (b.IsFromOtherPc ? " (from " + b.MachineName + ")" : "");
            table.Add(new SelectableRow(b, missing ? RowStatus.Info : b.PackageCount > 0 ? RowStatus.Good : RowStatus.Warning,
                name,
                missing ? "" : Fmt.DateTime(b.Created),
                missing ? "" : b.PackageCount + " package(s)",
                missing ? "" : Fmt.Bytes(b.SizeBytes),
                b.Reason + where,
                missing ? "Not available" : b.PackageCount > 0 ? (b.IsExternal ? "Can be restored · external" : "Can be restored") : "Empty")
            {
                GroupKey = backupsKey,
                Bytes = b.SizeBytes
            });
        }

        const string storeKey = "b|store";
        var store = table.AddGroup(storeKey, "Driver store (third-party packages)");
        store.Summary = $"{_store.Count} package(s) · {_store.Count(p => p.InUse)} in use · {_store.Count(p => p.IsSuperseded)} superseded";
        foreach (var p in _store)
            table.Add(new SelectableRow(p, p.IsSuperseded ? RowStatus.Warning : p.InUse ? RowStatus.Good : RowStatus.Info,
                p.PublishedName + (p.OriginalName.Length > 0 ? " · " + p.OriginalName : ""),
                Fmt.Date(p.Date),
                p.Version,
                p.Provider,
                p.ClassName,
                p.IsSuperseded ? "Superseded (unused older version)" : p.InUse ? "In use: " + string.Join(", ", p.Devices.Take(2)) + (p.Devices.Count > 2 ? $" +{p.Devices.Count - 2}" : "") : "Not used by any device")
            {
                GroupKey = storeKey
            });
        table.RecomputeGroups();
        table.Notify();
        _backups.Note = "Back up all drivers… asks where to save (a flash drive works); backups made before installs go to " + DriverBackupService.Root +
                        ". Load backup from folder… adds a backup from any drive, including one made on another PC. Driver store: " + _storeNote + ".";
        _backups.EmptyText = "No backups and no third-party driver packages.";
        _backups.NotifyEmpty();
        UpdateSummary();
    }

    private IEnumerable<DriverBackupInfo> SelectedBackups() => _backups.Table.SelectedRows.Select(r => r.Tag).OfType<DriverBackupInfo>();

    // ==================================================================== verbs
    /// <summary>The ticked findings of the tab on screen (Updates, or All devices).</summary>
    private List<DriverFinding> Chosen()
    {
        var tab = ReferenceEquals(SelectedTab, _all) ? _all : _updates;
        return tab.Table.SelectedRows.Select(r => r.Tag).OfType<DriverFinding>().Where(f => f.Best is not null).Distinct().ToList();
    }

    public ActionResult OpenVendorPage(DriverFinding f)
    {
        var url = f.Offers.Select(o => o.InfoUrl).FirstOrDefault(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        if (url is null) return ActionResult.Failure("No source gives a web page for " + f.Title + ".");
        var r = ManagementService.Open(url);
        ActionLog.Write(Key, "open-page", f.Title, 0, r.Ok ? url : r.Message);
        return r;
    }

    public Task InstallAsync(IReadOnlyList<DriverFinding> chosen, BladeViewModel? blade)
    {
        if (!Owner.IsElevated) return Info("Installing drivers needs administrator rights. Use “Restart as administrator”, or Download only.");
        if (chosen.Count == 0) return Info("Tick the updates to install first (Select recommended ticks the safe ones).");

        var installable = new List<DriverFinding>();
        var skipped = new List<string>();
        foreach (var f in chosen)
        {
            var why = f.Status is FindingStatus.UpToDate or FindingStatus.InstalledIsNewer
                ? "the installed version is already the newest listed"
                : DriverInstaller.InstallRefusal(f, AllowFirmware, FromDisk);
            if (why is null) installable.Add(f);
            else skipped.Add($"• {f.Title}: {why}");
        }
        if (installable.Count == 0)
            return Info("None of the ticked rows can be installed:\n\n" + string.Join("\n", skipped.Take(10)));

        var firmware = installable.Where(f => DriverInstaller.IsFirmware(f.Best!)).ToList();
        if (firmware.Count > 0 && installable.Count > 1)
            return Info("BIOS and firmware are installed one at a time, on their own. Untick everything else (or install it from its own row's blade):\n\n" +
                        string.Join("\n", firmware.Select(f => "• " + f.Title)));

        var interactive = installable.Where(f => f.Best!.InstallKind is DriverInstallKind.Exe or DriverInstallKind.Zip && f.Best.SilentArgs.Trim().Length == 0).ToList();
        var distinct = installable.Select(f => f.Best!).Distinct().Count();
        var text = $"Install {distinct} package(s) for {installable.Count} row(s)?\n\n" +
                   string.Join("\n", installable.Take(12).Select(f => $"• {f.Title}: {(f.InstalledVersion.Length > 0 ? f.InstalledVersion : "none")} → {f.LatestVersion} ({f.Best!.SourceName}, {KindText(f.Best)})")) +
                   (installable.Count > 12 ? $"\n• … and {installable.Count - 12} more" : "") +
                   "\n\nBefore installing: " +
                   (_restorePoint.BoolValue ? "a restore point (" + RestorePoints.StatusLine() + ")" : "no restore point (off in Settings)") + "; " +
                   (_backupBefore.BoolValue ? "the current third-party driver packages are backed up." : "no backup of the current drivers (off in Settings).") +
                   "\nDownloads come only from the makers' own HTTPS sites, are checked against the catalog's hash when it has one, and installers must be validly signed." +
                   (interactive.Count > 0 ? $"\n\n{interactive.Count} installer(s) have no silent switch and open their own window: " + string.Join(", ", interactive.Select(f => f.Title).Take(4)) + ". Finish them there." : "") +
                   (skipped.Count > 0 ? "\n\nNot installed:\n" + string.Join("\n", skipped.Take(6)) : "") +
                   "\n\nSome drivers need a restart to finish.";
        if (!Answered(Confirm(text, firmware.Count > 0), "Install drivers", $"{distinct} package(s): " + string.Join("; ", installable.Take(10).Select(f => f.Title + " " + f.LatestVersion))))
            return Task.CompletedTask;

        var suspend = false;
        if (firmware.Count == 1)
        {
            var f = firmware[0];
            var protectedNow = DriverInstaller.SystemDriveProtected();
            var warning = $"This replaces the PC's {(f.Best!.Category == DriverCategory.Bios ? "BIOS" : "firmware")} with {f.LatestVersion} from {f.Best.SourceName}.\n\n" +
                          "• Plug the PC into mains power (AC) and keep it plugged in. A laptop battery alone is not enough.\n" +
                          "• Do not turn the PC off, close the lid or restart it yourself while the update runs. It may restart on its own, more than once, and the screen may stay dark for several minutes.\n" +
                          "• An interrupted BIOS update can leave the PC unable to start.\n" +
                          (protectedNow == true
                              ? "• BitLocker is on for the system drive. A firmware change can make Windows ask for the BitLocker recovery key at the next start; have it ready (aka.ms/myrecoverykey), or let Device Advisor suspend BitLocker for one restart next.\n"
                              : protectedNow is null
                                  ? "• If BitLocker is on, have the recovery key ready (aka.ms/myrecoverykey) or suspend BitLocker first (Control Panel › BitLocker › Suspend protection).\n"
                                  : "") +
                          "\nInstall it now?";
            if (!Answered(Confirm(warning, true), "Install firmware", f.Title + " " + f.LatestVersion)) return Task.CompletedTask;
            if (protectedNow == true)
            {
                var answer = MessageBox.Show(Application.Current?.MainWindow,
                    "Suspend BitLocker on the system drive until the next restart?\n\nYes runs manage-bde -protectors -disable C: -RebootCount 1; protection turns back on by itself after one restart.\nNo installs without suspending (Windows may ask for the recovery key).\nCancel stops here.",
                    "Driver Finder", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
                Log.Info(Key, "Suspend BitLocker answered: " + answer);
                if (answer == MessageBoxResult.Cancel) return Task.CompletedTask;
                suspend = answer == MessageBoxResult.Yes;
            }
        }

        var options = new DriverInstallOptions
        {
            CreateRestorePoint = _restorePoint.BoolValue,
            BackupCurrent = _backupBefore.BoolValue,
            AllowFirmware = AllowFirmware,
            SuspendBitLocker = suspend,
            Devices = _scan?.Devices ?? (IReadOnlyList<DeviceRecord>)Array.Empty<DeviceRecord>(),
            Identity = _scan?.Identity
        };
        return RunInstaller("Install " + distinct + " driver package(s)", "Downloading and verifying…", installable, options, blade);
    }

    public Task DownloadOnlyAsync(IReadOnlyList<DriverFinding> chosen, BladeViewModel? blade)
    {
        if (chosen.Count == 0) return Info("Tick the rows to download first.");
        var ok = new List<DriverFinding>();
        var skipped = new List<string>();
        foreach (var f in chosen)
        {
            var why = DriverInstaller.DownloadRefusal(f);
            if (why is null) ok.Add(f);
            else skipped.Add($"• {f.Title}: {why}");
        }
        if (ok.Count == 0) return Info("None of the ticked rows can be downloaded:\n\n" + string.Join("\n", skipped.Take(10)));
        if (skipped.Count > 0 && !Confirm($"Download {ok.Count} package(s)?\n\nSkipped:\n" + string.Join("\n", skipped.Take(8)))) return Task.CompletedTask;
        var options = new DriverInstallOptions { DownloadOnly = true, Devices = _scan?.Devices ?? (IReadOnlyList<DeviceRecord>)Array.Empty<DeviceRecord>(), Identity = _scan?.Identity };
        return RunInstaller("Download " + ok.Count + " package(s)", "Downloading and verifying…", ok, options, blade);
    }

    private Task RunInstaller(string title, string detail, List<DriverFinding> findings, DriverInstallOptions options, BladeViewModel? blade)
    {
        DriverInstallRun? run = null;
        return Run(title, detail, async (progress, ct) =>
        {
            // Off the UI thread from the first step: WMI (restore points), hashing and the signature checks all block.
            run = await Task.Run(() => DriverInstaller.RunAsync(findings, options, progress, ct), ct);
            var ok = run.Items.Count(i => i.Ok);
            var lines = run.Items.Select(i => (i.Ok ? (i.Warning ? "• (note) " : "• ") : "• FAILED ") + i.Title + ": " +
                                              (i.Message.Length > 0 ? i.Message : string.Join("; ", i.Steps.Select(s => s.ToString()))));
            var message = (options.DownloadOnly ? $"{ok} of {run.Items.Count} package(s) downloaded and verified into {run.Folder}." : $"{ok} of {run.Items.Count} package(s) installed.")
                          + (run.RebootRequired ? " Restart Windows to finish." : "")
                          + (run.RestorePoint.Length > 0 ? "\nRestore point: " + run.RestorePoint : "")
                          + (run.BackupNote.Length > 0 ? "\nBackup: " + run.BackupNote : "")
                          + "\n" + string.Join("\n", lines.Take(12));
            return new ActionResult(run.Ok, message);
        }, after: () =>
        {
            if (run is null) return Task.CompletedTask;
            foreach (var item in run.Items)
            {
                var text = options.DownloadOnly
                    ? (item.Ok ? "Downloaded" : "Download failed")
                    : item.Ok ? (item.Warning ? "Done (see note)" : item.RebootRequired ? "Installed — restart needed" : "Installed — scan again to confirm") : "Install failed";
                foreach (var f in item.Findings) _results[f] = (item.Ok, text + (item.Ok ? "" : ": " + item.Message));
            }
            BuildUpdateRows();
            if (options.DownloadOnly && run.Items.Any(i => i.Ok)) ManagementService.OpenFolder(run.Folder);
            if (run.BackupFolder.Length > 0) _backupsLoaded = false;
            UpdateStatusChip();
            return Task.CompletedTask;
        }, blade: blade);
    }

    public Task BackupDeviceAsync(DriverFinding f, BladeViewModel? blade)
    {
        if (f.Device is not { IsThirdPartyPackage: true } d) return Info("Only third-party driver packages (oemNN.inf) can be backed up; this device uses Windows' own driver.");
        return Run("Back up " + d.InfName, "Exporting " + d.InfName + "…", async (progress, ct) =>
        {
            var (result, _) = await DriverBackupService.BackupPackagesAsync(new[] { d.InfName }, "Manual backup of " + d.Name, _scan?.Devices ?? new List<DeviceRecord> { d },
                _scan?.Identity, progress, ct);
            return result;
        }, after: AfterBackupChange, blade: blade);
    }

    /// <summary>
    /// Asks where the backup goes (a flash drive, a share, or the app's own folder, which the picker opens on the
    /// first time), then exports every third-party package into a new folder there with a manifest, a README and a
    /// restore script, so it can be restored on this PC or another one, with or without Device Advisor.
    /// </summary>
    public Task BackupAllAsync(BladeViewModel? blade)
    {
        Directory.CreateDirectory(DriverBackupService.Root);
        var last = AppSettingsStore.GetString(AppKey, "backupFolder", "");
        var parent = PickFolder("Choose where to save the driver backup (a flash drive works)",
            last.Length > 0 && Directory.Exists(last) ? last : DriverBackupService.Root);
        if (parent is null) return Task.CompletedTask;

        // Picking the app's own backup folder (the default) keeps the backup there, named like the pre-install ones.
        var own = SamePath(parent, DriverBackupService.Root) || DriverBackupService.IsUnderRoot(parent);
        var target = own ? DriverBackupService.Root + "\\<date and time>" : Path.Combine(parent, DriverBackupService.ExternalFolderName(DateTime.Now));
        // All packages, or only those a device uses (connected now or before). The store keeps every old version a
        // device ever had, and a GPU driver is close to 3 GB a version, so "everything" can be many GB for a flash drive.
        var counts = _backupsLoaded && _store.Count > 0
            ? $" ({_store.Count(p => p.InUse)} of {_store.Count} packages)"
            : "";
        var free = DriverBackupService.FreeSpaceText(parent);
        var answer = MessageBox.Show(Application.Current?.MainWindow,
            "Back up the third-party drivers in the driver store?\n\n" +
            "The backup goes into a new folder:\n" + target + (free.Length > 0 ? "\n(" + free + ")" : "") + "\n\n" +
            "Yes — only the drivers your devices use" + counts + ". Recommended: smaller, and enough to restore this PC or set up the same hardware.\n" +
            "No — every package, including old versions and leftovers no device uses. Can be many GB (a graphics driver is about 3 GB per version).\n" +
            "Cancel — stop here.\n\n" +
            "Each package gets its own folder, plus a manifest of which device used it, a README and \"Restore drivers.cmd\". " +
            "It can be restored on this PC or another one: in Device Advisor with Load backup from folder…, or without it by running " +
            "\"Restore drivers.cmd\" as administrator. Nothing is changed on this PC.",
            "Driver Finder", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        Log.Info(Key, $"Back up all drivers answered: {answer} ({(own ? "app backup folder" : parent)})");
        if (answer == MessageBoxResult.Cancel) return Task.CompletedTask;
        var inUseOnly = answer == MessageBoxResult.Yes;
        AppSettingsStore.Set(AppKey, "backupFolder", parent);
        AppSettingsStore.Save();

        DriverBackupInfo? made = null;
        return Run("Back up all drivers", "Exporting the driver store…", async (progress, ct) =>
        {
            var devices = _scan?.Devices ?? await Task.Run(() => DeviceInventory.Read(), ct);
            var (result, backup) = await DriverBackupService.BackupAllAsync(inUseOnly ? "Manual backup (drivers in use)" : "Manual backup (every package)", devices, _scan?.Identity, progress, ct, own ? null : parent, inUseOnly);
            made = backup;
            return result;
        }, after: async () =>
        {
            if (made is { IsExternal: true }) RememberExternal(new[] { made.Folder });
            await AfterBackupChange();
            if (made is not null) ManagementService.OpenFolder(made.Folder);
        }, blade: blade);
    }

    /// <summary>
    /// Picks a folder (a backup, a drive or folder that holds backups, or any folder of .inf files), adds what it
    /// finds to the Backups tab, and opens the newest one so it can be restored, here or on another PC.
    /// </summary>
    public Task LoadBackupFromFolderAsync()
    {
        var last = AppSettingsStore.GetString(AppKey, "loadFolder", "");
        var folder = PickFolder("Choose a driver backup folder, or the drive that holds your backups",
            last.Length > 0 && Directory.Exists(last) ? last : null);
        if (folder is null) return Task.CompletedTask;
        AppSettingsStore.Set(AppKey, "loadFolder", folder);
        AppSettingsStore.Save();

        List<DriverBackupInfo>? found = null;
        return Run("Load driver backup", "Looking for driver backups in " + folder + "…", async (_, ct) =>
        {
            found = await Task.Run(() => DriverBackupService.LoadFromFolder(folder), ct);
            return found.Count == 0
                ? ActionResult.Failure("No driver backup and no .inf files in " + folder + ".")
                : ActionResult.Success($"Found {found.Count} driver backup(s) in {folder}.");
        }, after: async () =>
        {
            if (found is null) return;
            if (found.Count == 0)
            {
                await Info("No driver backup was found in:\n" + folder +
                           "\n\nPick the backup's own folder (it holds manifest.json, or .inf files), or the drive or folder that holds such folders.");
                return;
            }
            RememberExternal(found.Where(b => b.IsExternal).Select(b => b.Folder));
            _backupsLoaded = false;
            await LoadBackupsAsync();
            SelectTab(_backups);
            var newest = found[0];
            var listed = _backupList.FirstOrDefault(b => SamePath(b.Folder, newest.Folder)) ?? newest;
            Owner.ShowBlade(BladeFactory.DriverBackupBlade(Owner, this, listed));
        });
    }

    /// <summary>
    /// Backups in the app's own folder go to the Recycle Bin. Backups elsewhere (a flash drive, another PC's backup)
    /// are only taken off the list; their files are left alone.
    /// </summary>
    public Task DeleteOrForgetAsync(IReadOnlyList<DriverBackupInfo> chosen, BladeViewModel? blade)
    {
        if (chosen.Count == 0) return Info("Tick the backups to delete first.");
        var own = chosen.Where(b => !b.IsExternal).ToList();
        var external = chosen.Where(b => b.IsExternal).ToList();
        var text = "";
        if (own.Count > 0)
            text += $"Move {own.Count} driver backup(s) to the Recycle Bin?\n" +
                    string.Join("\n", own.Take(8).Select(b => "• " + Fmt.DateTime(b.Created) + " · " + b.PackageCount + " package(s) · " + b.Reason)) +
                    "\nWhat they hold can then only be restored from the Recycle Bin.";
        if (external.Count > 0)
            text += (text.Length > 0 ? "\n\n" : "") + $"Take {external.Count} backup(s) in other folders off the list? Their files are left where they are:\n" +
                    string.Join("\n", external.Take(8).Select(b => "• " + b.Folder));
        if (!Answered(Confirm(text, own.Count > 0), "Delete driver backups", $"{own.Count} recycled, {external.Count} taken off the list"))
            return Task.CompletedTask;
        if (external.Count > 0)
        {
            ForgetExternal(external.Select(b => b.Folder));
            ActionLog.Write(Key, "backup-forget", string.Join("; ", external.Select(b => b.Folder)), 0, "taken off the list, files left alone");
        }
        if (own.Count == 0) return AfterBackupChange();
        return DeleteBackupsAsync(own, blade);
    }

    // ---- folders the user picked -------------------------------------------------------------------------------
    private const string ExternalKey = "externalBackups";

    private static List<string> ExternalFolders() => AppSettingsStore.GetList(AppKeyName, ExternalKey);

    private static void RememberExternal(IEnumerable<string> folders)
    {
        var list = ExternalFolders();
        foreach (var f in folders)
            if (!list.Any(x => SamePath(x, f))) list.Add(f);
        AppSettingsStore.SetList(AppKeyName, ExternalKey, list);
        AppSettingsStore.Save();
    }

    private static void ForgetExternal(IEnumerable<string> folders)
    {
        var drop = folders.ToList();
        AppSettingsStore.SetList(AppKeyName, ExternalKey, ExternalFolders().Where(x => !drop.Any(d => SamePath(d, x))).ToList());
        AppSettingsStore.Save();
    }

    private static string? PickFolder(string title, string? initial)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title, Multiselect = false };
        if (initial is not null && Directory.Exists(initial)) dialog.InitialDirectory = initial;
        return dialog.ShowDialog(Application.Current?.MainWindow) == true ? dialog.FolderName : null;
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public Task RestoreBackupAsync(DriverBackupInfo backup, BladeViewModel? blade) =>
        Run("Restore drivers from " + Fmt.DateTime(backup.Created), "Adding the packages back to the driver store…",
            (progress, ct) => DriverBackupService.RestoreAsync(backup, progress, ct), after: AfterBackupChange, blade: blade);

    public Task RestoreEntryAsync(DriverBackupInfo backup, DriverBackupEntry entry, BladeViewModel? blade) =>
        Run("Restore " + entry.OriginalName, "Adding " + entry.OriginalName + " back to the driver store…",
            (progress, ct) => DriverBackupService.RestoreEntryAsync(backup, entry, progress, ct), blade: blade);

    public Task DeleteBackupsAsync(IReadOnlyList<DriverBackupInfo> backups, BladeViewModel? blade) =>
        Run("Delete " + backups.Count + " driver backup(s)", "Moving to the Recycle Bin…", (_, _) => Task.Run(() =>
        {
            var results = backups.Select(DriverBackupService.Delete).ToList();
            return new ActionResult(results.All(r => r.Ok), string.Join("\n", results.Select(r => r.Message).Distinct()));
        }), after: AfterBackupChange, blade: blade);

    public Task RemoveSupersededAsync(IReadOnlyList<DriverStorePackage> packages, BladeViewModel? blade)
    {
        if (!Owner.IsElevated) return Info("Removing packages from the driver store needs administrator rights.");
        var targets = packages.Where(p => p.IsSuperseded && !p.InUse).ToList();
        if (targets.Count == 0) return Info(_backupsLoaded ? "No superseded, unused package is in the driver store." : "Open the Backups tab first so the driver store is read.");
        if (!Answered(Confirm($"Remove {targets.Count} superseded driver package(s) from the driver store?\n\n" +
                              string.Join("\n", targets.Take(10).Select(p => $"• {p.PublishedName} {p.OriginalName} {p.Version} ({p.Provider})")) +
                              (targets.Count > 10 ? $"\n• … and {targets.Count - 10} more" : "") +
                              "\n\nEach is an older version of a package whose newer version is in use, and no device uses it. pnputil is run without /force, so Windows refuses any package a device still needs. Back up first if you may want them again.", true),
                "Remove superseded packages", targets.Count + " package(s)"))
            return Task.CompletedTask;
        return Run("Remove " + targets.Count + " superseded package(s)", "Removing from the driver store…",
            (progress, ct) => DriverBackupService.RemoveSupersededAsync(targets, progress, ct), after: AfterBackupChange, blade: blade);
    }

    private Task AfterBackupChange()
    {
        _backupsLoaded = false;
        return LoadBackupsAsync();
    }

    // ==================================================================== text
    public static string StatusText(DriverFinding f) => f.Status switch
    {
        FindingStatus.UpToDate => "Up to date",
        FindingStatus.UpdateAvailable => f.Device is null ? "Newer version listed" : "Update available",
        FindingStatus.NoDriverInstalled => "No driver — one is available",
        FindingStatus.MissingNoOffer => "No driver — none found",
        FindingStatus.InstalledIsNewer => "Installed is newer",
        FindingStatus.NotFound => f.Device is { IsPresent: false } ? "Not connected" : "Not listed by any source",
        FindingStatus.CheckManually => "Check manually",
        FindingStatus.SystemPackage => "Model package",
        _ => f.Status.ToString()
    };

    public static RowStatus RowStatusFor(DriverFinding f) => f.Status switch
    {
        FindingStatus.UpdateAvailable => RowStatus.Warning,
        FindingStatus.NoDriverInstalled or FindingStatus.MissingNoOffer => RowStatus.Critical,
        FindingStatus.UpToDate or FindingStatus.InstalledIsNewer => RowStatus.Good,
        FindingStatus.SystemPackage or FindingStatus.CheckManually => RowStatus.Info,
        _ => RowStatus.None
    };

    public static string CategoryText(DriverCategory c) => c switch
    {
        DriverCategory.Bios => "BIOS",
        DriverCategory.Firmware => "Firmware",
        DriverCategory.Application => "Utility",
        DriverCategory.Driver => "Driver",
        _ => "Other"
    };

    public static string KindText(DriverOffer o) => o.InstallKind switch
    {
        DriverInstallKind.Inf => "INF package via pnputil",
        DriverInstallKind.Cab => "cab of INF files via pnputil",
        DriverInstallKind.Zip => "zip, INF or setup inside",
        DriverInstallKind.Exe => o.SilentArgs.Trim().Length > 0 ? "maker's installer, silent (" + o.SilentArgs.Trim() + ")" : "maker's installer, interactive",
        DriverInstallKind.Msi => "MSI, silent",
        DriverInstallKind.WindowsUpdate => "through Windows Update",
        _ => "web page only"
    };

    public static string ClassLabel(string cls) => cls.Trim().ToLowerInvariant() switch
    {
        "" => "Other devices",
        "display" => "Display adapters",
        "net" => "Network adapters",
        "media" => "Sound, video and game controllers",
        "audioendpoint" => "Audio inputs and outputs",
        "bluetooth" => "Bluetooth",
        "hidclass" => "Human Interface Devices",
        "keyboard" => "Keyboards",
        "mouse" => "Mice and other pointing devices",
        "monitor" => "Monitors",
        "usb" => "USB controllers",
        "usbdevice" => "USB devices",
        "system" => "System devices",
        "diskdrive" => "Disk drives",
        "scsiadapter" => "Storage controllers",
        "hdc" => "IDE/SATA controllers",
        "camera" or "image" => "Cameras",
        "printer" or "printqueue" => "Printers",
        "firmware" => "Firmware",
        "softwarecomponent" => "Software components",
        "softwaredevice" => "Software devices",
        "extension" => "Extensions",
        "biometric" => "Biometric devices",
        "sensor" => "Sensors",
        "ports" => "Ports (COM and LPT)",
        "smartcardreader" => "Smart card readers",
        "securitydevices" => "Security devices",
        "battery" => "Batteries",
        "processor" => "Processors",
        "volume" => "Storage volumes",
        "computer" => "Computer",
        "wpd" => "Portable devices",
        "mtd" => "Memory technology devices",
        _ => cls
    };

    // ==================================================================== status and summary
    private void UpdateStatusChip()
    {
        if (_scan is null)
        {
            StatusChip = "Not scanned yet — Scan reads every device and asks the official sources";
            StatusKind = RowStatus.Info;
        }
        else
        {
            var id = _scan.Identity;
            var updates = _scan.UpdateCount;
            var failed = _scan.Sources.Count(s => !s.Ok);
            StatusChip = $"{id.DisplayName} · {_scan.Devices.Count(d => d.IsPresent)} devices · {updates} update(s)"
                         + (failed > 0 ? $" · {failed} source(s) failed" : "")
                         + (_scan.FromDisk ? " · last scanned " + Fmt.DateTime(_scan.Finished) : "");
            StatusKind = updates > 0 || failed > 0 ? RowStatus.Warning : RowStatus.Good;
        }
        if (!Owner.IsElevated)
        {
            StatusChip += " · standard user: scanning and downloading work; installing, restoring and removing drivers need administrator rights";
            StatusKind = RowStatus.Warning;
        }
    }

    protected override void UpdateSummary()
    {
        if (_updates is null || _backups is null) return; // the base runs this during the first AddTab, before the fields are set
        var tab = SelectedTab ?? _updates;
        var table = tab.Table;
        Warning = "";
        if (ReferenceEquals(tab, _updates) || ReferenceEquals(tab, _all))
        {
            var sel = table.SelectedRows.Select(r => r.Tag).OfType<DriverFinding>().ToList();
            var bytes = sel.Select(f => f.Best).Where(b => b is not null).Distinct().Sum(b => b!.SizeBytes);
            SummaryText = sel.Count == 0 ? "Nothing selected" : $"{sel.Count} of {table.ItemCount} selected · {Fmt.Bytes(bytes)} to download";
            if (_scan is null)
            {
                SummaryDetail = "No scan yet";
            }
            else
            {
                var f = _scan.Findings;
                SummaryDetail = $"{f.Count(x => x.Status == FindingStatus.UpdateAvailable)} update(s) · " +
                                $"{f.Count(x => x.Status == FindingStatus.NoDriverInstalled)} device(s) without a driver that can get one · " +
                                $"{f.Count(x => x.Status == FindingStatus.MissingNoOffer)} without any · " +
                                $"{f.Count(x => x.Status == FindingStatus.SystemPackage)} model-level package(s) · scanned {Fmt.DateTime(_scan.Finished)}";
            }
            var firmware = sel.Where(x => x.Best is { } b && DriverInstaller.IsFirmware(b)).ToList();
            var warnings = new List<string>();
            if (firmware.Count > 0 && !AllowFirmware)
                warnings.Add($"{firmware.Count} BIOS/firmware row(s) are ticked: they can be downloaded and their pages opened, but installing them is off in Settings.");
            else if (firmware.Count > 0 && sel.Count > 1)
                warnings.Add("BIOS and firmware install one at a time and on their own: untick the other rows to install it.");
            if (FromDisk && sel.Any(x => x.Best?.InstallKind == DriverInstallKind.WindowsUpdate))
                warnings.Add("Windows Update rows from the saved report need a fresh scan before they can be installed.");
            if (!Owner.IsElevated && sel.Count > 0)
                warnings.Add("Download & install needs administrator rights; Download only and Open vendor page work as a standard user.");
            Warning = string.Join(" ", warnings);
        }
        else if (ReferenceEquals(tab, _backups))
        {
            var sel = table.SelectedRows.Count;
            SummaryText = sel == 0 ? "Nothing selected" : sel + " selected";
            SummaryDetail = $"{_backupList.Count} backup(s) · {_store.Count} third-party package(s) in the driver store";
        }
        else
        {
            var results = _scan?.Sources ?? new List<DriverSourceResult>();
            SummaryText = $"{DriverFinderService.Sources.Count} source(s)";
            SummaryDetail = _scan is null
                ? "Not asked yet"
                : $"{results.Count(r => r.Applies && r.Ok)} answered · {results.Count(r => !r.Applies)} do not apply · {results.Count(r => !r.Ok)} failed · {results.Sum(r => r.Offers.Count)} offer(s)";
        }
    }

    // ==================================================================== helpers
    private static Task Info(string message)
    {
        MessageBox.Show(Application.Current?.MainWindow, message, "Driver Finder", MessageBoxButton.OK, MessageBoxImage.Information);
        return Task.CompletedTask;
    }

    private static bool Confirm(string text, bool strong = false) =>
        MessageBox.Show(Application.Current?.MainWindow, text, "Driver Finder", MessageBoxButton.YesNo,
            strong ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    /// <summary>For the self-test: puts a scan on the page as if it had just finished.</summary>
    internal void ShowScan(DriverScanResult scan)
    {
        _scan = scan;
        _results.Clear();
        RebuildAll();
    }
}
