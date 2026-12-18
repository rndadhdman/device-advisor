using System.Collections.Concurrent;
using System.ComponentModel;
using System.Windows;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.Services.Installer;

namespace DeviceAdvisor.ViewModels.Apps;

/// <summary>
/// Installer: the embedded WinGet catalog as a workspace (ported from AppDeploy, no Intune). Tick several apps and
/// they install one after the other as one background task, each with its own result; update and repair what WinGet
/// sees on this PC; hand an uninstall to the Uninstaller with the app ticked; and keep apps updated every week.
/// Nothing loads until the page is first created; the inventory is read when the page is first shown.
/// </summary>
public sealed class InstallerPageViewModel : AppPageViewModel
{
    public const string PageKey = "app-install";

    private readonly AppTab _catalog;
    private readonly AppTab _installedTab;
    private readonly AppTab _updatesTab;
    private readonly AppTab _autoTab;

    private CatalogStore? _store;
    private readonly TaskCompletionSource _catalogReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ---- what WinGet sees ----------------------------------------------------------------------
    private List<InstalledPackage> _installed = new();
    private Dictionary<string, InstalledPackage>? _inventory;
    private bool _inventoryFailed;
    private string _inventoryError = "";
    private DateTime? _inventoryAt;
    private List<SoftwareItem> _software = new();
    private Dictionary<string, UninstallMatch> _matches = new(StringComparer.OrdinalIgnoreCase);
    private bool _autoRefreshStarted;

    // ---- per-app results and ticks, by WinGet ID, so they survive a chip change or a refresh ----
    private readonly ConcurrentDictionary<string, string> _results = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _busy = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ticked = new(StringComparer.OrdinalIgnoreCase);
    private bool _rebuilding;

    // ---- the catalog view ----------------------------------------------------------------------
    private string _mode = "featured"; // featured | all | category | search | online
    private string _category = "";
    private bool _showAll;
    private string _query = "";
    private List<CatalogApp> _rows = new();
    private List<OnlinePackage> _online = new();
    private int _viewVersion;
    private CancellationTokenSource? _searchDelay;

    // ---- settings -------------------------------------------------------------------------------
    private AppSetting _scopeSetting = null!;
    private AppSetting _localeSetting = null!;
    private AppSetting _restorePointSetting = null!;
    private AppSetting _daySetting = null!;
    private AppSetting _timeSetting = null!;
    private bool _settingsReady;

    private const int CategoryColumn = 2;
    private const string ScopeMachine = "Machine (all users) when Device Advisor is elevated";
    private const string ScopeUser = "User (only me)";
    private const string LocaleDefault = "Package default";

    private static readonly string[] CommonLocales =
        { "en-US", "en-GB", "de-DE", "fr-FR", "es-ES", "it-IT", "pt-BR", "pt-PT", "nl-NL", "pl-PL", "sv-SE", "da-DK", "nb-NO", "fi-FI", "cs-CZ", "ru-RU", "tr-TR", "ja-JP", "ko-KR", "zh-CN", "zh-TW" };

    public InstallerPageViewModel(MainViewModel owner)
        : base(owner, PageKey, "Installer",
            "Install, update and repair applications from the WinGet catalog, several in one go, and keep them up to date every week",
            "")
    {
        PrimaryLabel = "Refresh";
        PrimaryGlyph = "";
        HasSearchBox = true;
        SearchPlaceholder = "Search the catalog by name or WinGet ID";

        _catalog = AddTab(new AppTab("catalog", "Catalog",
            "The embedded WinGet catalog. Featured is a short list of well-known apps; a category shows its 50 most popular, with Show all to list every one. " +
            "Tick apps and press Install selected: they install one after the other, silently. The search box above searches every entry.",
            // Installer type and silent support are in the app's blade; Category shows only where rows come from many
            // categories (All and search), so the columns that stay are wide enough beside the Activity pane.
            new SelectableTableData("App", "Publisher", "Category", "Scope", "Latest", "Status")
            {
                ColumnWeights = new[] { 2.0, 1.15, 1.15, 1.1, 0.95, 1.3 },
                TrimmedColumns = new[] { 1, 2, 3, 4, 5 },
                HiddenColumns = new[] { CategoryColumn }
            })
        {
            EmptyText = "Loading the catalog…"
        });
        _installedTab = AddTab(new AppTab("installed", "Installed",
            "What WinGet sees on this PC, with the installed and the available version. Update and Repair go through WinGet; " +
            "Uninstall opens the Uninstaller with the app ticked, so what it leaves behind is looked for afterwards.",
            // Local entries say "Not from winget" in Status, so there is no Source column.
            new SelectableTableData("App", "WinGet ID", "Installed", "Available", "Status")
            {
                ColumnWeights = new[] { 1.7, 1.6, 1.15, 1.15, 1.4 },
                TrimmedColumns = new[] { 1, 2, 3, 4 }
            })
        {
            EmptyText = "Press Refresh to read what WinGet sees on this PC."
        });
        _updatesTab = AddTab(new AppTab("updates", "Updates",
            "Installed apps that WinGet has a newer version of. Update selected or Update all: one after the other, silently.",
            // Whether an app is covered by auto-update is on the Auto-update tab and in its blade.
            new SelectableTableData("App", "WinGet ID", "Installed", "Available", "Status")
            {
                ColumnWeights = new[] { 1.7, 1.6, 1.15, 1.15, 1.4 },
                TrimmedColumns = new[] { 1, 2, 3, 4 }
            })
        {
            EmptyText = "Press Refresh to look for updates."
        });
        _autoTab = AddTab(new AppTab("autoupdate", "Auto-update",
            "Background updating, once a week on the day and at the time set in Settings. Turn it on for every app WinGet can update " +
            "(and exclude the ones to leave alone) or only for the apps you tick.",
            new SelectableTableData("App", "WinGet ID", "Installed", "Auto-update", "Update to")
            {
                ColumnWeights = new[] { 1.7, 1.6, 1.15, 1.3, 1.15 },
                TrimmedColumns = new[] { 1, 2, 3, 4 }
            })
        {
            EmptyText = "Press Refresh to list the apps auto-update can cover."
        });
        _catalog.Table.SelectionChanged += (_, _) =>
        {
            SyncTicks();
            UpdateSummary();
        };

        BuildChips();
        BuildSettings();
        BuildCatalogTools();
        BuildActions(_catalog);
        StatusChip = "Loading the catalog…";
        StatusKind = RowStatus.Info;
        Owner.PropertyChanged += OnOwnerChanged;
        _ = LoadCatalogAsync();
    }

    // ==================================================================== loading
    /// <summary>Completes when the catalog has been read and the Featured list is showing.</summary>
    public Task CatalogReady => _catalogReady.Task;

    public CatalogStore? Store => _store;

    private async Task LoadCatalogAsync()
    {
        try
        {
            _store = await CatalogStore.LoadAsync();
        }
        catch (Exception ex)
        {
            Log.Error(AppKey, "The catalog could not be read", ex);
            StatusChip = "The embedded catalog could not be read: " + ex.Message;
            StatusKind = RowStatus.Critical;
            _catalog.EmptyText = StatusChip;
            _catalogReady.TrySetResult();
            return;
        }
        await ShowAsync("featured");
        UpdateStatusChip();
        _catalogReady.TrySetResult();
        MaybeStartInventory();
    }

    private void OnOwnerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentPage)) MaybeStartInventory();
    }

    /// <summary>The first time the page is on screen with the catalog loaded, the inventory is read.</summary>
    private void MaybeStartInventory()
    {
        if (_autoRefreshStarted || _store is null || IsRunning || !ReferenceEquals(Owner.CurrentPage, this)) return;
        _autoRefreshStarted = true;
        _ = RefreshAsync();
    }

    // ==================================================================== construction
    private void BuildChips()
    {
        Chips.Add(new AppChip("featured", "Featured", c => { _ = ShowAsync("featured"); }));
        Chips.Add(new AppChip("all", "All", c => { _ = ShowAsync("all"); }));
        Chips.Add(new AppChip("category", "Category…", _ =>
        {
            if (_store is not null) Owner.ShowBlade(BladeFactory.InstallerCategoryBlade(Owner, this));
        }));
        SyncChips();
        OnPropertyChanged(nameof(HasChips));
    }

    private void SyncChips()
    {
        foreach (var c in Chips)
        {
            c.IsActive = c.Key switch
            {
                "featured" => _mode == "featured",
                "all" => _mode == "all",
                "category" => _mode == "category",
                _ => false
            };
            if (_store is null) continue;
            c.Count = c.Key switch
            {
                "featured" => _store.FeaturedRaw.Length.ToString("N0"),
                "all" => _store.BrowseRaw.Length.ToString("N0"),
                "category" => _mode == "category" ? _category : _store.Categories.Length.ToString("N0"),
                _ => ""
            };
        }
    }

    private void BuildSettings()
    {
        _scopeSetting = AddSetting(new AppSetting("scope", "Install scope",
            "Machine: when Device Advisor runs as administrator, an app that offers a machine-wide installer is installed for every user. " +
            "User: an app that offers a per-user installer is installed for your account only. Apps whose manifest declares no scope install the way their installer chooses. " +
            "Without administrator rights, an app that only has a machine-wide installer cannot be ticked.",
            AppSettingKind.Choice)
        {
            Options = { ScopeMachine, ScopeUser }
        });
        _scopeSetting.Choice = AppSettingsStore.GetString(AppKey, "scope", "machine") == "user" ? ScopeUser : ScopeMachine;

        _localeSetting = AddSetting(new AppSetting("locale", "Preferred installer language",
            "Used when the app's manifest publishes an installer in that language, and to pick the edition of apps published as one WinGet ID per language (Firefox, for example); otherwise WinGet picks. The app's blade can install it in another language.",
            AppSettingKind.Choice)
        {
            Options = new[] { LocaleDefault }.Concat(CommonLocales).ToList()
        });
        var locale = AppSettingsStore.GetString(AppKey, "locale", "");
        _localeSetting.Choice = locale.Length > 0 && _localeSetting.Options.Contains(locale) ? locale : LocaleDefault;

        _restorePointSetting = AddSetting(new AppSetting("restorePointFirst", "Create a restore point first",
            "Before a batch of installs, updates or repairs. " + RestorePoints.StatusLine(), AppSettingKind.Bool));
        _restorePointSetting.BoolValue = AppSettingsStore.GetBool(AppKey, "restorePointFirst", true);

        var auto = SafeLoad(AutoUpdateManager.ActiveScope);
        _daySetting = AddSetting(new AppSetting("autoDay", "Auto-update day",
            "The weekly slot for background updating (" + AutoUpdateManager.ScopeText(AutoUpdateManager.ActiveScope) + "). Changing it re-registers the task when auto-update is on.",
            AppSettingKind.Choice)
        {
            Options = AutoUpdateManager.Days.ToList()
        });
        _daySetting.Choice = auto.Day;
        _timeSetting = AddSetting(new AppSetting("autoTime", "Auto-update time",
            "When on that day. A PC that is off or asleep then runs it as soon as it can afterwards (on battery too); a run stops after four hours.",
            AppSettingKind.Choice)
        {
            Options = Enumerable.Range(0, 24).Select(h => $"{h:00}:00").Concat(new[] { auto.Time }).Distinct().OrderBy(t => t, StringComparer.Ordinal).ToList()
        });
        _timeSetting.Choice = auto.Time;
        _settingsReady = true;
    }

    private static AutoUpdateSettings SafeLoad(AutoUpdateScope scope)
    {
        try
        {
            return AutoUpdateManager.Load(scope);
        }
        catch
        {
            return new AutoUpdateSettings();
        }
    }

    protected override void PersistSettings()
    {
        if (!_settingsReady) return;
        AppSettingsStore.Set(AppKey, "scope", _scopeSetting.Choice == ScopeUser ? "user" : "machine");
        AppSettingsStore.Set(AppKey, "locale", _localeSetting.Choice == LocaleDefault ? "" : _localeSetting.Choice);
        AppSettingsStore.Set(AppKey, "restorePointFirst", _restorePointSetting.BoolValue);
        AppSettingsStore.Set(AppKey, "autoDay", _daySetting.Choice);
        AppSettingsStore.Set(AppKey, "autoTime", _timeSetting.Choice);
        AppSettingsStore.Save();

        var scope = AutoUpdateManager.ActiveScope;
        var current = SafeLoad(scope);
        if (current.Day != _daySetting.Choice || current.Time != _timeSetting.Choice)
        {
            var result = AutoUpdateManager.SetSchedule(scope, _daySetting.Choice, _timeSetting.Choice);
            Log.Info(AppKey, "Auto-update schedule: " + result.Message);
            if (!result.Ok) _ = Warn(result.Message);
            BuildAutoRows();
        }
        BuildCatalogRows();
    }

    /// <summary>"System", "User" or "" (let WinGet choose) for an install, or the reason it cannot run here.</summary>
    public (string Scope, string? Blocked) ScopeFor(CatalogApp app)
    {
        var elevated = Owner.IsElevated;
        if (!elevated)
        {
            if (app.DeclaresUser) return ("User", null);
            if (app.DeclaresMachine) return ("", "Machine-wide installer only: run Device Advisor as administrator to install it.");
            return ("", null);
        }
        var preferUser = _scopeSetting.Choice == ScopeUser;
        if (preferUser) return (app.DeclaresUser ? "User" : app.DeclaresMachine ? "System" : "", null);
        return (app.DeclaresMachine ? "System" : app.DeclaresUser ? "User" : "", null);
    }

    /// <summary>The locale to pass for one app: the chosen one when its manifest has it, else none.</summary>
    public string LocaleFor(CatalogApp app, string? chosen = null) => LocaleFor(app.Id, chosen);

    private string LocaleFor(string id, string? chosen)
    {
        var wanted = chosen ?? PreferredLocale;
        if (wanted.Length == 0 || _store is null) return "";
        return _store.GetMetadata(id).HasLocale(wanted) ? wanted : "";
    }

    private string PreferredLocale => _localeSetting.Choice == LocaleDefault ? "" : _localeSetting.Choice ?? "";

    /// <summary>
    /// The WinGet ID to install for a row: for a folded language family ("Mozilla.Firefox", "Mozilla.Firefox.de"…),
    /// the edition in the preferred language when there is one (de-DE, else de), otherwise the row's own ID.
    /// </summary>
    public string EditionFor(CatalogApp app) => EditionFor(app, PreferredLocale);

    internal string EditionFor(CatalogApp app, string wanted)
    {
        if (_store?.Families.Find(app.Id) is not { } family || wanted.Length == 0) return app.Id;
        var language = wanted.Split('-')[0];
        foreach (var w in new[] { wanted, language })
            if (family.Members.FirstOrDefault(m => m[2].Equals(family.Key + "." + w, StringComparison.OrdinalIgnoreCase)) is { } hit)
                return hit[2];
        return app.Id;
    }

    /// <summary>The installed edition of a row (any member of its language family), or null.</summary>
    public InstalledPackage? InstalledFor(CatalogApp app)
    {
        if (InstalledById(app.Id) is { } direct) return direct;
        if (_store?.Families.Find(app.Id) is not { } family) return null;
        return family.Members.Select(m => InstalledById(m[2])).FirstOrDefault(p => p is not null);
    }

    public static string ScopeWords(string scope) => scope switch
    {
        "System" => "for all users",
        "User" => "for you only",
        _ => "as its installer chooses"
    };

    // ==================================================================== the catalog view
    /// <summary>Featured, All, a category (Top 50 or every one), a search, or the online results.</summary>
    public async Task ShowAsync(string mode, string? category = null, bool showAll = false)
    {
        if (_store is null) return;
        var store = _store;
        var version = Interlocked.Increment(ref _viewVersion);
        _mode = mode;
        if (category is not null) _category = category;
        _showAll = showAll;
        SyncChips();
        if (mode is "all" || showAll) _catalog.EmptyText = "Listing the catalog…";
        var query = _query;
        var online = _online;
        var cat = _category;
        var list = await Task.Run(() => mode switch
        {
            "all" => store.GetAll(),
            "category" => store.GetCategory(cat, !showAll),
            "search" => store.Search(query),
            "online" => OnlineRows(store, online),
            _ => store.GetFeatured()
        });
        if (version != _viewVersion) return; // a newer view was asked for meanwhile
        _rows = list;
        BuildCatalogRows();
        BuildCatalogTools();
        if (!ReferenceEquals(SelectedTab, _catalog)) SelectTab(_catalog);
        else UpdateSummary();
    }

    private static List<CatalogApp> OnlineRows(CatalogStore store, List<OnlinePackage> online)
    {
        var rank = 1;
        return online.Select(p => store.PackagesById.ContainsKey(p.Id)
            ? store.CreateApp(rank++, p.Name, p.Id, p.Version, "")
            : new CatalogApp
            {
                Rank = rank++, Name = p.Name, Id = p.Id, DisplayId = p.Id, Publisher = PackageInfo.InferVendor(p.Id),
                Category = "Not in the embedded list", InstallerKind = "—", ScopeLabel = "Not known", CatalogVersion = p.Version
            }).ToList();
    }

    public string CurrentMode => _mode;
    public string CurrentCategory => _category;
    public IReadOnlyList<CatalogApp> CatalogRows => _rows;

    private static string KeyOf(CatalogApp a) => a.Id.Length > 0 ? a.Id : "featured|" + a.Name;

    private void BuildCatalogRows()
    {
        if (_store is null) return;
        _rebuilding = true;
        try
        {
            _catalog.Table.Clear();
            _catalog.Table.HiddenColumns = _mode is "all" or "search" ? Array.Empty<int>() : new[] { CategoryColumn };
            var grouped = _mode == "featured";
            var groups = new HashSet<string>(StringComparer.Ordinal);
            foreach (var app in _rows)
            {
                _store.ApplyInventory(app, _inventory, _inventoryFailed);
                // A folded language family shows the result of whichever edition was installed from it.
                var ids = _store.Families.Find(app.Id) is { } family ? family.Members.Select(m => m[2]).Prepend(app.Id) : new[] { app.Id };
                app.LastResult = ids.Select(id => _results.GetValueOrDefault(id, "")).FirstOrDefault(r => r.Length > 0) ?? "";
                app.Busy = app.Id.Length > 0 && ids.Any(_busy.ContainsKey);
                var groupKey = "";
                if (grouped)
                {
                    groupKey = "f|" + app.FeaturedGroup;
                    if (groups.Add(groupKey)) _catalog.Table.AddGroup(groupKey, app.FeaturedGroup);
                }
                _catalog.Table.Add(CatalogRow(app, groupKey));
            }
            if (grouped)
            {
                foreach (var g in _catalog.Table.Rows.Where(r => r.IsGroup))
                {
                    var members = _rows.Where(a => "f|" + a.FeaturedGroup == g.GroupKey).ToList();
                    g.Summary = $"{members.Count} app(s)" + (members.Count(a => a.State is InstallState.Installed or InstallState.UpdateAvailable) is var n and > 0 ? $" · {n} installed" : "");
                }
                _catalog.Table.RecomputeGroups();
            }
            _catalog.Table.Notify();
            _catalog.NotifyEmpty();
        }
        finally
        {
            _rebuilding = false;
        }
        _catalog.EmptyText = _mode switch
        {
            "search" => $"Nothing in the catalog matches \"{_query}\". Search WinGet online looks in the live source.",
            "online" => "WinGet's online source found nothing for that.",
            _ => "Nothing to list."
        };
        _catalog.Note = CatalogNote();
    }

    private string CatalogNote()
    {
        if (_store is null) return "";
        var notInWinget = _rows.Count(a => !a.InWinget);
        return _mode switch
        {
            "featured" => $"{_store.FeaturedRaw.Length} Featured entries, {_store.FeaturedRaw.Count(r => r[2].Length > 0)} of them in WinGet" +
                          (notInWinget > 0 ? $"; the {notInWinget} greyed ones are not, so they are installed from the publisher's own site." : "."),
            "all" => $"Every package in the catalog: {_rows.Count:N0} rows (language editions of one product share a row), category by category. The column menus filter by category or scope.",
            "category" => _showAll
                ? $"All {_rows.Count:N0} apps in {_category}, most popular first."
                : $"The {_rows.Count} most popular of {_store.CategoryTotalCounts.GetValueOrDefault(_category):N0} in {_category}." +
                  (_store.CategoryTotalCounts.GetValueOrDefault(_category) > _rows.Count ? " Show all lists every one." : ""),
            "search" => $"{_rows.Count} result(s) for \"{_query}\"" + (_rows.Count >= CatalogStore.SearchLimit ? $" (the first {CatalogStore.SearchLimit})" : "") +
                        ". Not there, or want something newer? Search WinGet online looks in the live source.",
            "online" => $"{_rows.Count} result(s) from WinGet's live source for \"{_query}\". Packages that are not in the embedded list have fewer details.",
            _ => ""
        };
    }

    private SelectableRow CatalogRow(CatalogApp app, string groupKey)
    {
        var blocked = !app.InWinget ? "Not in WinGet: install it from the publisher's site." : ScopeFor(app).Blocked;
        var key = KeyOf(app);
        var selectable = blocked is null && !app.Busy;
        return new SelectableRow(app, app.StatusKind, CatalogCells(app))
        {
            GroupKey = groupKey,
            IsSelectable = selectable,
            DisabledReason = app.Busy ? "Working on it." : blocked,
            IsChecked = selectable && _ticked.Contains(key)
        };
    }

    private static string[] CatalogCells(CatalogApp a) => new[]
    {
        a.Name + (a.EditionCount > 1 ? $"  ({a.EditionCount} languages)" : ""),
        a.Publisher, a.Category, a.ScopeLabel, a.CatalogVersion,
        a.StatusText + (a.State == InstallState.UpdateAvailable && a.AvailableVersion.Length > 0 && a.LastResult.Length == 0 ? " → " + a.AvailableVersion : "")
    };

    private void SyncTicks()
    {
        if (_rebuilding) return;
        foreach (var row in _catalog.Table.Items)
        {
            if (row.Tag is not CatalogApp a) continue;
            if (row.IsChecked == true) _ticked.Add(KeyOf(a));
            else _ticked.Remove(KeyOf(a));
        }
    }

    private List<CatalogApp> TickedCatalogApps()
    {
        SyncTicks();
        var byKey = new Dictionary<string, CatalogApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in _rows) byKey.TryAdd(KeyOf(a), a);
        // Ticks made under another chip or search are kept; their rows are rebuilt from the catalog.
        foreach (var key in _ticked)
            if (!byKey.ContainsKey(key) && _store is not null && _store.PackagesById.TryGetValue(key, out var row))
                byKey[key] = ApplyState(_store.CreateApp(0, row[1], row[2], row[3], row[0]));
        return _ticked.Where(byKey.ContainsKey).Select(k => byKey[k]).ToList();
    }

    private CatalogApp ApplyState(CatalogApp a)
    {
        _store?.ApplyInventory(a, _inventory, _inventoryFailed);
        return a;
    }

    private void BuildCatalogTools()
    {
        _catalog.Tools.Clear();
        _catalog.Tools.Add(new BladeAction("Search WinGet online", "", SearchOnlineAsync,
            disabledReason: WingetClient.IsAvailable ? null : "Windows PowerShell 5.1 is not available on this PC."));
        if (_mode == "category" && !_showAll && _store is not null && _store.CategoryTotalCounts.GetValueOrDefault(_category) > _rows.Count)
            _catalog.Tools.Add(new BladeAction($"Show all {_store.CategoryTotalCounts[_category]:N0}", "", () => ShowAsync("category", _category, true)));
        _catalog.Tools.Add(new BladeAction("Choose category…", "", () =>
        {
            if (_store is not null) Owner.ShowBlade(BladeFactory.InstallerCategoryBlade(Owner, this));
            return Task.CompletedTask;
        }));
        _catalog.Tools.Add(new BladeAction("Select none", "", () =>
        {
            _ticked.Clear();
            _catalog.Table.SelectWhere(_ => false);
            UpdateSummary();
            return Task.CompletedTask;
        }));
    }

    // ---- search box --------------------------------------------------------------------------
    protected override void OnSearchTextChanged(string text)
    {
        _searchDelay?.Cancel();
        var cts = _searchDelay = new CancellationTokenSource();
        _ = DelayedSearchAsync(text.Trim(), cts.Token);
    }

    private async Task DelayedSearchAsync(string q, CancellationToken ct)
    {
        try
        {
            await Task.Delay(250, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        await SearchAsync(q);
    }

    /// <summary>Searches the catalog now (the search box, after a short pause; the self-test directly).</summary>
    public async Task SearchAsync(string q)
    {
        _query = q;
        if (q.Length == 0)
        {
            SearchHint = "";
            if (_mode is "search" or "online") await ShowAsync("featured");
            return;
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await ShowAsync("search");
        SearchHint = $"{_rows.Count} result(s) in {sw.ElapsedMilliseconds} ms" + (_rows.Count >= CatalogStore.SearchLimit ? $" · the first {CatalogStore.SearchLimit}" : "");
        SearchHintKind = RowStatus.Info;
    }

    private Task SearchOnlineAsync()
    {
        var q = _query.Length > 0 ? _query : SearchBoxText.Trim();
        if (q.Length == 0) return Warn("Type what to look for in the search box first, then press Search WinGet online.");
        if (WingetClient.Validate("search", q, "", "") is { } bad) return Warn(bad);
        _query = q;
        return Run("Search WinGet online for \"" + q + "\"", "Asking WinGet's live source…", async (progress, ct) =>
        {
            var run = await WingetClient.RunAsync("search", q, ct: ct, timeout: TimeSpan.FromMinutes(3));
            if (run.Code != 0) return ActionResult.Failure("The online search failed: " + run.ErrorText);
            _online = WingetClient.ParseSearch(run);
            return ActionResult.Success($"{_online.Count} package(s) found online for \"{q}\".");
        }, after: () => ShowAsync("online"));
    }

    // ==================================================================== inventory
    protected override Task RunPrimaryAsync() => RefreshAsync();

    /// <summary>Reads what WinGet sees on this PC (read-only), and the Uninstaller's list for the hand-off.</summary>
    public Task RefreshAsync()
    {
        _autoRefreshStarted = true;
        return Run("Read what WinGet sees on this PC", "Starting the WinGet module…", async (progress, ct) =>
        {
            var run = await WingetClient.RunAsync("inventory", "", ct: ct, timeout: TimeSpan.FromMinutes(10));
            progress.Report("Reading the Uninstaller's list…");
            var software = await ReadSoftwareAsync();
            ApplyInventory(run, software);
            return run.Code == 0
                ? ActionResult.Success($"{_installed.Count} package(s) installed, {_installed.Count(p => p.UpdateAvailable && p.FromWinget)} with an update.")
                : ActionResult.Failure("The WinGet inventory could not be read: " + run.ErrorText);
        }, after: () =>
        {
            RebuildAll();
            return Task.CompletedTask;
        });
    }

    /// <summary>The Uninstaller's entries: the scan's when there is one, or read now (always after a change made here).</summary>
    private async Task<List<SoftwareItem>> ReadSoftwareAsync(bool fresh = false)
    {
        try
        {
            if (!fresh && Owner.Profile is not null) return UninstallerService.FromProfile(Owner.Profile);
            return await Task.Run(UninstallerService.Collect);
        }
        catch (Exception ex)
        {
            Log.Warn(AppKey, "The Uninstaller's list could not be read: " + ex.Message);
            return new List<SoftwareItem>();
        }
    }

    /// <summary>Takes an inventory run (and the Uninstaller's entries) as the page's state. Any thread.</summary>
    internal void ApplyInventory(WingetRun run, List<SoftwareItem> software)
    {
        if (run.Code != 0)
        {
            _inventoryFailed = true;
            _inventoryError = run.ErrorText;
            return;
        }
        SetInventory(WingetClient.ParseInventory(run), software);
    }

    /// <summary>The self-test's way in: a fake inventory, matched and shown like a real one.</summary>
    internal void SetInventory(List<InstalledPackage> installed, List<SoftwareItem> software)
    {
        var dict = new Dictionary<string, InstalledPackage>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in installed) dict.TryAdd(p.Id, p);
        var matches = new Dictionary<string, UninstallMatch>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in installed) matches[p.Id] = UninstallMatcher.Match(p, software, _store);
        _installed = installed.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        _inventory = dict;
        _software = software;
        _matches = matches;
        _inventoryFailed = false;
        _inventoryError = "";
        _inventoryAt = DateTime.Now;
    }

    public IReadOnlyList<InstalledPackage> Installed => _installed;
    public IReadOnlyDictionary<string, UninstallMatch> Matches => _matches;
    public bool HasInventory => _inventory is not null;

    public InstalledPackage? InstalledById(string id) => _inventory?.GetValueOrDefault(id);

    public UninstallMatch? MatchFor(InstalledPackage p) => _matches.GetValueOrDefault(p.Id);

    /// <summary>True when the package was installed for all users (its uninstall entry is under HKLM, or WinGet says Machine).</summary>
    public bool IsMachineWide(InstalledPackage p) =>
        p.Id.StartsWith(@"ARP\Machine\", StringComparison.OrdinalIgnoreCase) ||
        MatchFor(p)?.Item?.RegistryKey.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Why WinGet cannot update or repair this package from here, or null.</summary>
    public string? WingetBlock(InstalledPackage p)
    {
        if (!p.FromWinget || !WingetClient.IsValidId(p.Id)) return "Not from the winget source: WinGet cannot update or repair it. Use its own updater.";
        if (!Owner.IsElevated && IsMachineWide(p)) return "Installed for all users: run Device Advisor as administrator to change it.";
        return null;
    }

    public void RebuildAll()
    {
        BuildCatalogRows();
        BuildInstalledRows();
        BuildUpdateRows();
        BuildAutoRows();
        BuildActions(SelectedTab ?? _catalog);
        UpdateStatusChip();
        UpdateSummary();
    }

    private string PackageStatus(InstalledPackage p)
    {
        if (_busy.ContainsKey(p.Id)) return "Working…";
        if (_results.TryGetValue(p.Id, out var r)) return r;
        if (!p.FromWinget) return "Not from winget";
        return p.UpdateAvailable ? "Update available" : "Up to date";
    }

    private static RowStatus PackageKind(InstalledPackage p, string status) =>
        status.StartsWith("Failed", StringComparison.Ordinal) ? RowStatus.Critical
        : p.UpdateAvailable && p.FromWinget ? RowStatus.Warning
        : p.FromWinget ? RowStatus.Good : RowStatus.None;

    private void BuildInstalledRows()
    {
        _installedTab.Table.Clear();
        foreach (var p in _installed)
        {
            var status = PackageStatus(p);
            _installedTab.Table.Add(new SelectableRow(p, PackageKind(p, status), p.Name, p.Id, p.InstalledVersion,
                p.UpdateAvailable ? p.AvailableVersion : "", status)
            {
                IsSelectable = !_busy.ContainsKey(p.Id),
                DisabledReason = _busy.ContainsKey(p.Id) ? "Working on it." : null
            });
        }
        _installedTab.Table.Notify();
        _installedTab.NotifyEmpty();
        _installedTab.EmptyText = _inventoryFailed ? "The WinGet inventory could not be read: " + _inventoryError : "Press Refresh to read what WinGet sees on this PC.";
        var local = _installed.Count(p => !p.FromWinget);
        _installedTab.Note = _inventoryAt is null ? "" :
            $"{_installed.Count} package(s), read {Fmt.DateTime(_inventoryAt.Value)}." +
            (local > 0 ? $" {local} are local entries WinGet cannot map to its source: Update and Repair skip them, Uninstall still hands them to the Uninstaller." : "");
    }

    private List<InstalledPackage> UpdatablePackages() => _installed.Where(p => p.UpdateAvailable && p.FromWinget).ToList();

    private void BuildUpdateRows()
    {
        _updatesTab.Table.Clear();
        foreach (var p in UpdatablePackages())
        {
            var blocked = WingetBlock(p);
            var status = PackageStatus(p);
            var selectable = blocked is null && !_busy.ContainsKey(p.Id);
            _updatesTab.Table.Add(new SelectableRow(p, PackageKind(p, status), p.Name, p.Id, p.InstalledVersion, p.AvailableVersion, status)
            {
                IsSelectable = selectable,
                DisabledReason = _busy.ContainsKey(p.Id) ? "Working on it." : blocked
            });
        }
        _updatesTab.Table.Notify();
        _updatesTab.NotifyEmpty();
        _updatesTab.EmptyText = _inventoryFailed ? "The WinGet inventory could not be read: " + _inventoryError
            : _inventoryAt is null ? "Press Refresh to look for updates." : "Everything WinGet can update is up to date.";
        _updatesTab.Note = "";
    }

    private void BuildAutoRows()
    {
        _autoTab.Table.Clear();
        var scope = AutoUpdateManager.ActiveScope;
        var s = SafeLoad(scope);
        foreach (var p in _installed.Where(p => p.FromWinget && WingetClient.IsValidId(p.Id)))
            _autoTab.Table.Add(new SelectableRow(p, AutoUpdateManager.IsActiveFor(s, p.Id) ? RowStatus.Good : RowStatus.None,
                p.Name, p.Id, p.InstalledVersion, AutoUpdateManager.Describe(s, p.Id), p.UpdateAvailable ? p.AvailableVersion : ""));
        _autoTab.Table.Notify();
        _autoTab.NotifyEmpty();
        _autoTab.Note = AutoNote();
    }

    /// <summary>The Auto-update tab's status lines: this scope's state and last run, and the machine-wide one read-only for a standard user.</summary>
    public string AutoNote()
    {
        var scope = AutoUpdateManager.ActiveScope;
        var s = SafeLoad(scope);
        var lines = new List<string>
        {
            (scope == AutoUpdateManager.ActiveScope && scope == AutoUpdateScope.Machine ? "Whole PC: " : "Your account: ") + AutoUpdateManager.StatusText(scope, s) + ".",
            s.LastRun.Length > 0 ? $"Last run {s.LastRun}: {s.LastResult}" + (s.LastCode is int c ? $" (exit {c})" : "") : "Not run yet."
        };
        if (s.Enabled && s.TaskExe.Length > 0) lines.Add($"Task \"{AutoUpdateManager.TaskName(scope)}\" runs {s.TaskExe}.");
        if (scope == AutoUpdateScope.User)
        {
            var machine = SafeLoad(AutoUpdateScope.Machine);
            lines.Add("Whole PC (read-only; an administrator changes it): " + AutoUpdateManager.StatusText(AutoUpdateScope.Machine, machine) +
                      (machine.LastRun.Length > 0 ? $"; last run {machine.LastRun}: {machine.LastResult}" : "") + ".");
            if (AutoUpdateManager.IsLimitedAdmin) lines.Add(AutoUpdateManager.LimitedAdminMessage);
        }
        if (!AutoUpdateManager.SourceExe().Installed)
            lines.Add("This copy is not installed under Program Files, so turning auto-update on copies DeviceAdvisor.exe into " + AutoUpdateManager.Folder(scope) + " for the task to run.");
        return string.Join("\n", lines);
    }

    // ==================================================================== actions per tab
    protected override void OnTabChanged(AppTab tab) => BuildActions(tab);

    private void BuildActions(AppTab tab)
    {
        Actions.Clear();
        if (ReferenceEquals(tab, _catalog))
        {
            Actions.Add(new BladeAction("Install selected", "", () => InstallAsync(null), isPrimary: true));
        }
        else if (ReferenceEquals(tab, _installedTab))
        {
            Actions.Add(new BladeAction("Update selected", "", () => UpdateAsync(SelectedPackages(_installedTab)), isPrimary: true));
            Actions.Add(new BladeAction("Repair selected", "", () => RepairAsync(SelectedPackages(_installedTab))));
            Actions.Add(new BladeAction("Uninstall selected", "", () => UninstallAsync(SelectedPackages(_installedTab)), isDestructive: true));
        }
        else if (ReferenceEquals(tab, _updatesTab))
        {
            Actions.Add(new BladeAction("Update selected", "", () => UpdateAsync(SelectedPackages(_updatesTab)), isPrimary: true));
            Actions.Add(new BladeAction("Update all", "", () => UpdateAsync(UpdatablePackages().Where(p => WingetBlock(p) is null).ToList())));
        }
        else if (ReferenceEquals(tab, _autoTab))
        {
            var cannot = AutoUpdateManager.ActiveScope == AutoUpdateScope.User && AutoUpdateManager.IsLimitedAdmin ? "Restart Device Advisor as administrator: Windows will not start it from your own task." : null;
            Actions.Add(new BladeAction("Turn on for every app", "", () => AutoTurnOnAsync(null), isPrimary: cannot is null, disabledReason: cannot));
            Actions.Add(new BladeAction("Turn on for selected", "", () => AutoTurnOnAsync(SelectedPackages(_autoTab).Select(p => p.Id).ToList()), disabledReason: cannot));
            Actions.Add(new BladeAction("Exclude selected", "", () => AutoExcludeAsync(SelectedPackages(_autoTab).Select(p => p.Id).ToList())));
            Actions.Add(new BladeAction("Include selected again", "", () => AutoIncludeAsync(SelectedPackages(_autoTab).Select(p => p.Id).ToList())));
            Actions.Add(new BladeAction("Run now", "", AutoRunNowAsync));
            Actions.Add(new BladeAction("Turn auto-update off", "", AutoTurnOffAsync, isDestructive: true));
        }
        Actions.Add(new BladeAction("Action log", "", () =>
        {
            Owner.ShowBlade(BladeFactory.ActionLogBlade(Owner));
            return Task.CompletedTask;
        }));
        OnPropertyChanged(nameof(HasActions));
    }

    private static List<InstalledPackage> SelectedPackages(AppTab tab) => tab.Table.SelectedRows.Select(r => r.Tag).OfType<InstalledPackage>().ToList();

    // ==================================================================== install, update, repair
    private sealed record WorkItem(string Id, string Name, string Versions, string Locale, string Scope);

    /// <summary>Installs the given apps, or the ticked ones, one after the other.</summary>
    public Task InstallAsync(IReadOnlyList<CatalogApp>? only, BladeViewModel? blade = null, string? locale = null, string? editionId = null)
    {
        if (IsRunning) return Warn("Something is already running on this page. Wait for it to finish first.");
        if (_store is null) return Warn("The catalog is still loading.");
        var apps = (only ?? TickedCatalogApps()).Where(a => a.InWinget).ToList();
        if (apps.Count == 0) return Warn("Tick the apps to install first.");
        var blocked = apps.Where(a => ScopeFor(a).Blocked is not null).ToList();
        var already = apps.Except(blocked).Where(a => a.State is InstallState.Installed or InstallState.UpdateAvailable).ToList();
        var todo = apps.Except(blocked).Except(already).ToList();
        if (todo.Count == 0)
            return Warn(blocked.Count > 0 ? blocked[0].Name + ": " + ScopeFor(blocked[0]).Blocked : "They are all installed already. Updates are on the Updates tab.");

        var items = todo.Select(a =>
        {
            var (scope, _) = ScopeFor(a);
            var id = editionId ?? EditionFor(a);
            var name = id.Equals(a.Id, StringComparison.OrdinalIgnoreCase) ? a.Name : a.Name + ", " + LanguageFamilies.Language(_store.Families.Find(a.Id), id);
            return new WorkItem(id, name, "latest version (" + a.CatalogVersion + " in the catalog)", LocaleFor(id, locale), scope);
        }).ToList();
        var text = $"Install {items.Count} app(s)?\n\n" +
                   Listing(items.Select(i => $"{i.Name} ({i.Id}): {i.Versions}, {ScopeWords(i.Scope)}" + (i.Locale.Length > 0 ? ", " + i.Locale : ""))) +
                   (already.Count > 0 ? "\n\nAlready installed, skipped: " + string.Join(", ", already.Take(8).Select(a => a.Name)) : "") +
                   (blocked.Count > 0 ? "\nNeeds administrator rights, skipped: " + string.Join(", ", blocked.Take(8).Select(a => a.Name)) : "") +
                   "\n\nThey install one after the other, silently, from the WinGet source; each installer is downloaded from the address its manifest lists. " +
                   "WinGet installs the current version, which can be newer than the catalog's." +
                   (items.Any(i => i.Scope.Length == 0) && !Owner.IsElevated ? "\nAn installer that needs administrator rights asks for them." : "") +
                   "\nCancel stops the batch before the next app; the one running is always allowed to finish." +
                   RestorePointLine() + (only is null ? _catalog.Table.HiddenSelectedNote("installed") : "");
        return RunBatch(WingetVerb.Install, items, text, blade);
    }

    /// <summary>Updates the given installed packages.</summary>
    public Task UpdateAsync(IReadOnlyList<InstalledPackage> packages, BladeViewModel? blade = null)
    {
        if (IsRunning) return Warn("Something is already running on this page. Wait for it to finish first.");
        if (packages.Count == 0) return Warn("Tick the apps to update first.");
        var skipped = packages.Where(p => WingetBlock(p) is not null || !p.UpdateAvailable).ToList();
        var todo = packages.Except(skipped).ToList();
        if (todo.Count == 0) return Warn(skipped[0].Name + ": " + (WingetBlock(skipped[0]) ?? "WinGet has no newer version."));
        var items = todo.Select(p => new WorkItem(p.Id, p.Name, p.InstalledVersion + " → " + (p.AvailableVersion.Length > 0 ? p.AvailableVersion : "newer"), "", "")).ToList();
        var text = $"Update {items.Count} app(s)?\n\n" +
                   Listing(items.Select(i => $"{i.Name} ({i.Id}): {i.Versions}")) +
                   (skipped.Count > 0 ? $"\n\nSkipped: {string.Join(", ", skipped.Take(8).Select(p => p.Name))} (not updatable from here)." : "") +
                   "\n\nThey update one after the other, silently. An app that is running may be closed by its installer." +
                   "\nCancel stops the batch before the next app; the one running is always allowed to finish." + RestorePointLine();
        return RunBatch(WingetVerb.Update, items, text, blade);
    }

    /// <summary>Repairs the given installed packages (WinGet runs the installer's repair, or reinstalls).</summary>
    public Task RepairAsync(IReadOnlyList<InstalledPackage> packages, BladeViewModel? blade = null)
    {
        if (IsRunning) return Warn("Something is already running on this page. Wait for it to finish first.");
        if (packages.Count == 0) return Warn("Tick the apps to repair first.");
        var skipped = packages.Where(p => WingetBlock(p) is not null).ToList();
        var todo = packages.Except(skipped).ToList();
        if (todo.Count == 0) return Warn(skipped[0].Name + ": " + WingetBlock(skipped[0]));
        var items = todo.Select(p => new WorkItem(p.Id, p.Name, p.InstalledVersion, "", "")).ToList();
        var text = $"Repair {items.Count} app(s)?\n\n" + Listing(items.Select(i => $"{i.Name} ({i.Id}) {i.Versions}")) +
                   (skipped.Count > 0 ? $"\n\nSkipped: {string.Join(", ", skipped.Take(8).Select(p => p.Name))} (not repairable from here)." : "") +
                   "\n\nWinGet runs each installer's repair (or reinstalls the same version), silently, one after the other." + RestorePointLine();
        return RunBatch(WingetVerb.Repair, items, text, blade);
    }

    /// <summary>Every app by name: one per line, or, past 25, in one wrapped paragraph so the dialog still fits the screen.</summary>
    private static string Listing(IEnumerable<string> lines)
    {
        var list = lines.ToList();
        return list.Count <= 25 ? string.Join("\n", list.Select(l => "• " + l)) : string.Join("; ", list) + ".";
    }

    private string RestorePointLine() =>
        _restorePointSetting.BoolValue ? "\n" + (Owner.IsElevated ? "A restore point is created first." : "No restore point can be made without administrator rights.") : "";

    private static string Verbing(WingetVerb verb) => verb switch
    {
        WingetVerb.Install => "installing",
        WingetVerb.Update => "updating",
        WingetVerb.Repair => "repairing",
        _ => "uninstalling"
    };

    /// <summary>
    /// The safety rail every change goes through: confirmation naming each app and version, a restore point when
    /// set, one action-log line per app, one background task with cancel between apps, then the inventory again.
    /// </summary>
    private Task RunBatch(WingetVerb verb, List<WorkItem> items, string confirmText, BladeViewModel? blade, Action<string>? recorded = null)
    {
        if (!Answered(Confirm(confirmText), verb.ToString(), $"{items.Count} app(s): " + string.Join("; ", items.Take(10).Select(i => i.Id + " " + i.Versions))))
            return Task.CompletedTask;
        // Something may have started while the confirmation was open (the inventory, say): then Run would do nothing,
        // so nothing is marked as working.
        if (IsRunning) return Warn("Something else started on this page while you were deciding. Try again when it finishes.");
        var restore = _restorePointSetting.BoolValue;
        var elevated = Owner.IsElevated;
        foreach (var i in items)
        {
            _busy[i.Id] = 0;
            _results.TryRemove(i.Id, out _);
            _ticked.Remove(i.Id);
        }
        RebuildAll();

        return Run($"{verb} {items.Count} app(s)", "Starting the WinGet module…", (progress, ct) => Task.Run(async () =>
        {
            var notes = new List<string>();
            var lines = new List<string>();
            int failed = 0, cancelled = 0, reboot = 0;
            try
            {
                if (restore)
                {
                    if (!elevated) notes.Add("No restore point: that needs administrator rights.");
                    else
                    {
                        progress.Report("Creating a restore point…");
                        notes.Add(RestorePoints.Create($"Device Advisor: before {Verbing(verb)} {items.Count} app(s)").Message);
                    }
                }
                using var session = WingetClient.Session.Open();
                var n = 0;
                foreach (var i in items)
                {
                    n++;
                    if (ct.IsCancellationRequested)
                    {
                        cancelled++;
                        _results[i.Id] = "Cancelled: not started";
                        _busy.TryRemove(i.Id, out _);
                        lines.Add(i.Name + ": cancelled before it started");
                        continue;
                    }
                    progress.Report($"{n} of {items.Count}: {Verbing(verb)} {i.Name}…");
                    var run = await session.RunAsync(WingetClient.ActionFor(verb), i.Id, i.Locale, i.Scope, CancellationToken.None);
                    var text = WingetClient.Describe(run, verb);
                    _results[i.Id] = text;
                    _busy.TryRemove(i.Id, out _);
                    if (!run.IsSuccess) failed++;
                    if (run.Outcome == WingetOutcome.RebootRequired) reboot++;
                    lines.Add(i.Name + ": " + text);
                    ActionLog.Write(AppKey, verb.ToString(), i.Id, -1, text + $" (exit {run.Code}" + (i.Scope.Length > 0 ? ", scope " + i.Scope : "") + (i.Locale.Length > 0 ? ", locale " + i.Locale : "") + ")");
                    Dispatch(RebuildAll);
                }
                progress.Report("Reading the inventory again…");
                var inventory = await session.RunAsync("inventory", "", ct: CancellationToken.None, timeout: TimeSpan.FromMinutes(10));
                ApplyInventory(inventory, await ReadSoftwareAsync(fresh: true));
            }
            catch (Exception ex)
            {
                Log.Error(AppKey, $"{verb} batch failed", ex);
                notes.Add("Stopped: " + ex.Message);
                foreach (var i in items.Where(i => _busy.ContainsKey(i.Id)))
                {
                    _busy.TryRemove(i.Id, out _);
                    _results[i.Id] = "Failed: " + ex.Message;
                    failed++;
                }
            }
            var done = items.Count - failed - cancelled;
            var summary = $"{done} of {items.Count} done" + (failed > 0 ? $", {failed} failed" : "") + (cancelled > 0 ? $", {cancelled} cancelled" : "") +
                          (reboot > 0 ? $", {reboot} need a restart" : "") + "." +
                          "\n" + string.Join("\n", lines) + (notes.Count > 0 ? "\n" + string.Join("\n", notes) : "");
            recorded?.Invoke(summary);
            return new ActionResult(failed == 0 && cancelled == 0, summary);
        }), after: () =>
        {
            RebuildAll();
            return Task.CompletedTask;
        }, blade: blade);
    }

    private static void Dispatch(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    // ==================================================================== uninstall: the hand-off
    /// <summary>
    /// Opens the Uninstaller with the matched apps ticked, so its leftover scan still runs. An app the Uninstaller's
    /// list has no entry for falls back to a WinGet uninstall, after a confirmation that says no leftover scan follows.
    /// </summary>
    public async Task UninstallAsync(IReadOnlyList<InstalledPackage> packages, BladeViewModel? blade = null)
    {
        if (IsRunning)
        {
            await Warn("Something is already running on this page. Wait for it to finish first.");
            return;
        }
        if (packages.Count == 0)
        {
            await Warn("Tick the apps to uninstall first.");
            return;
        }
        var matched = packages.Select(p => MatchFor(p) is { Item: not null } m ? m : UninstallMatcher.Match(p, _software, _store)).ToList();
        if (matched.Any(m => m.Item is null))
        {
            // The list may predate an install made here or elsewhere: read it again before falling back to WinGet.
            var fresh = await ReadSoftwareAsync(fresh: true);
            if (fresh.Count > 0)
            {
                _software = fresh;
                matched = matched.Select(m => m.Item is not null ? m : UninstallMatcher.Match(m.Package, fresh, _store)).ToList();
                foreach (var m in matched) _matches[m.Package.Id] = m;
            }
        }
        await UninstallMatchedAsync(matched, blade);
    }

    private Task UninstallMatchedAsync(List<UninstallMatch> matched, BladeViewModel? blade)
    {
        var toUninstaller = matched.Where(m => m.Item is not null).ToList();
        var unmatched = matched.Where(m => m.Item is null).Select(m => m.Package).ToList();
        Log.Info(AppKey, $"Uninstall hand-off: {toUninstaller.Count} matched ({string.Join(", ", toUninstaller.Select(m => m.Package.Id + " by " + m.Rule))}), {unmatched.Count} not");

        Task fallback = Task.CompletedTask;
        // Apps with no Uninstaller row that WinGet cannot remove from here either: named to the user, never silently dropped.
        var dropped = unmatched.Where(p => WingetBlock(p) is not null).ToList();
        if (unmatched.Count > 0)
        {
            var possible = unmatched.Where(p => WingetBlock(p) is null).ToList();
            if (possible.Count == 0)
            {
                if (toUninstaller.Count == 0)
                    return Warn("The Uninstaller's list has no entry for " + string.Join(", ", unmatched.Select(p => p.Name)) +
                                ", and WinGet cannot remove it from here (" + WingetBlock(unmatched[0]) + "). Use Settings › Apps.");
            }
            else
            {
                var items = possible.Select(p => new WorkItem(p.Id, p.Name, p.InstalledVersion, "", "")).ToList();
                var text = $"The Uninstaller's list has no entry for {items.Count} app(s). Uninstall them with WinGet instead?\n\n" +
                           Listing(items.Select(i => $"{i.Name} ({i.Id}) {i.Versions}")) +
                           "\n\nNo leftover scan follows a WinGet uninstall: what the app leaves behind stays." +
                           (toUninstaller.Count > 0 ? $"\nThe other {toUninstaller.Count} open in the Uninstaller, ticked, when this is done." : "") +
                           (dropped.Count > 0 ? "\n\nNot handled: " + string.Join("; ", dropped.Select(p => $"{p.Name} ({WingetBlock(p)})")) + ". Use Settings › Apps for these." : "") +
                           "\n\nThis cannot be undone from Device Advisor.";
                fallback = RunBatch(WingetVerb.Uninstall, items, text, blade);
            }
        }
        if (toUninstaller.Count == 0) return fallback;

        var listed = _software;
        var tick = toUninstaller.Select(m => m.Item!).ToList();
        var droppedNoFallback = unmatched.Count > 0 && fallback.IsCompleted ? dropped : new List<InstalledPackage>();
        void HandOff()
        {
            var ticked = tick.Count;
            Owner.OpenApp(UninstallerService.AppKey, page =>
            {
                if (page is UninstallerPageViewModel un) ticked = un.ShowWithTicked(listed, tick, "Installer");
            });
            if (HandOffNotice(droppedNoFallback.Select(p => $"{p.Name} ({WingetBlock(p)})").ToList(), tick.Count, ticked) is { } notice)
                _ = Warn(notice);
        }
        if (fallback.IsCompleted)
        {
            HandOff();
            return Task.CompletedTask;
        }
        return fallback.ContinueWith(_ => Dispatch(HandOff), TaskScheduler.Default);
    }

    /// <summary>What the user is told after the hand-off, or null when everything asked for was ticked and nothing was dropped.</summary>
    internal static string? HandOffNotice(IReadOnlyList<string> dropped, int asked, int ticked)
    {
        var parts = new List<string>();
        if (ticked < asked)
            parts.Add($"{ticked} of {asked} application(s) are ticked in the Uninstaller. The others cannot be ticked from this window " +
                      "(usually they were installed for all users and need administrator rights: restart Device Advisor as administrator).");
        if (dropped.Count > 0)
            parts.Add("Not handled, because the Uninstaller has no entry for them and WinGet cannot remove them from here: " + string.Join("; ", dropped) + ". Use Settings › Apps for these.");
        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    // ==================================================================== auto-update
    private static string AutoConfirmTail(AutoUpdateScope scope)
    {
        var (_, installed) = AutoUpdateManager.SourceExe();
        var tail = scope == AutoUpdateScope.Machine
            ? "\n\nThe task runs as SYSTEM, so it updates apps installed for all users, with no window."
            : "\n\nThe task runs as you, when you are signed in; apps installed for all users cannot be updated by it without administrator rights.";
        if (!installed)
            tail += $"\n\nThis copy of Device Advisor is not installed, so turning this on puts a copy of DeviceAdvisor.exe in {AutoUpdateManager.Folder(scope)} " +
                    "and a scheduled task on this PC: unlike the rest of a portable copy, that stays behind on the PC until auto-update is turned off here.";
        if (scope == AutoUpdateScope.User && SafeLoad(AutoUpdateScope.Machine).Enabled)
            tail += "\n\nThe whole PC's auto-update is already on as well; both would run.";
        return tail;
    }

    public Task AutoTurnOnAsync(IReadOnlyList<string>? ids)
    {
        if (IsRunning) return Warn("Something is already running on this page. Wait for it to finish first.");
        if (ids is not null && ids.Count == 0) return Warn("Tick the apps to cover first.");
        var scope = AutoUpdateManager.ActiveScope;
        var s = SafeLoad(scope);
        var what = ids is null ? "every app WinGet can update" + (s.Excluded.Count > 0 ? $" except the {s.Excluded.Count} excluded" : "") : $"{ids.Count} app(s): " + string.Join(", ", ids.Take(10));
        var text = $"Turn on auto-update for {what}?\n\nIt runs {AutoUpdateManager.ScheduleText(s)} (change the day and time in Settings) and updates them silently." + AutoConfirmTail(scope);
        if (!Answered(Confirm(text), "Auto-update on", what)) return Task.CompletedTask;
        return Run("Turn on auto-update", "Registering the weekly task…", (_, _) => Task.Run(() => AutoUpdateManager.TurnOn(scope, ids)),
            after: () =>
            {
                RebuildAll();
                return Task.CompletedTask;
            });
    }

    public Task AutoExcludeAsync(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) return Warn("Tick the apps to take out of auto-update first.");
        var scope = AutoUpdateManager.ActiveScope;
        return Run("Take apps out of auto-update", "Saving…", (_, _) => Task.Run(() => AutoUpdateManager.Exclude(scope, ids)), after: () =>
        {
            RebuildAll();
            return Task.CompletedTask;
        });
    }

    public Task AutoIncludeAsync(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) return Warn("Tick the excluded apps to put back first.");
        var scope = AutoUpdateManager.ActiveScope;
        return Run("Put apps back into auto-update", "Saving…", (_, _) => Task.Run(() => AutoUpdateManager.Include(scope, ids)), after: () =>
        {
            RebuildAll();
            return Task.CompletedTask;
        });
    }

    public Task AutoTurnOffAsync()
    {
        if (IsRunning) return Warn("Something is already running on this page. Wait for it to finish first.");
        var scope = AutoUpdateManager.ActiveScope;
        var text = $"Turn auto-update off for {AutoUpdateManager.ScopeText(scope)}?\n\nThe scheduled task \"{AutoUpdateManager.TaskName(scope)}\" and the staged copy of DeviceAdvisor.exe are removed. The list of apps and the schedule are kept for next time.";
        if (!Answered(Confirm(text), "Auto-update off", AutoUpdateManager.TaskName(scope))) return Task.CompletedTask;
        return Run("Turn auto-update off", "Removing the task…", (_, _) => Task.Run(() => AutoUpdateManager.TurnOff(scope)), after: () =>
        {
            RebuildAll();
            return Task.CompletedTask;
        });
    }

    /// <summary>One cycle now, in this window: the covered apps with an update, through the usual confirmation.</summary>
    public Task AutoRunNowAsync()
    {
        if (IsRunning) return Warn("Something is already running on this page. Wait for it to finish first.");
        var scope = AutoUpdateManager.ActiveScope;
        var s = SafeLoad(scope);
        if (!s.Enabled) return Warn("Auto-update is off. Turn it on first, or use the Updates tab.");
        if (_inventory is null) return Warn("Press Refresh first, so the run knows what has an update.");
        var ids = AutoUpdateManager.PickCandidates(s, _installed);
        if (ids.Count == 0)
        {
            AutoUpdateManager.RecordRun(scope, AutoUpdateManager.UpToDateMessage + " (run from the Installer page)", 0);
            BuildAutoRows();
            return Warn(AutoUpdateManager.UpToDateMessage);
        }
        var packages = ids.Select(id => _inventory[id]).ToList();
        var items = packages.Select(p => new WorkItem(p.Id, p.Name, p.InstalledVersion + " → " + p.AvailableVersion, "", "")).ToList();
        var text = $"Run auto-update now: update {items.Count} app(s)?\n\n" + Listing(items.Select(i => $"{i.Name} ({i.Id}): {i.Versions}")) +
                   "\n\nThey update one after the other, silently, in this window (not through the scheduled task)." + RestorePointLine();
        return RunBatch(WingetVerb.Update, items, text, null, summary => AutoUpdateManager.RecordRun(scope, summary.Split('\n')[0] + " (run from the Installer page)", summary.Contains("failed") ? WingetRun.FailureCode : 0));
    }

    // ==================================================================== status and summary
    private void UpdateStatusChip()
    {
        if (_store is null) return;
        var parts = new List<string> { $"{_store.BrowseRaw.Length:N0} packages in {_store.Categories.Length} categories" };
        if (_inventoryFailed) parts.Add("the inventory could not be read");
        else if (_inventory is not null)
        {
            parts.Add($"{_installed.Count} installed");
            var updates = _installed.Count(p => p.UpdateAvailable && p.FromWinget);
            if (updates > 0) parts.Add($"{updates} update(s) available");
        }
        var auto = SafeLoad(AutoUpdateManager.ActiveScope);
        if (auto.Enabled) parts.Add("auto-update " + AutoUpdateManager.ScheduleText(auto));
        StatusChip = string.Join(" · ", parts);
        StatusKind = _inventoryFailed ? RowStatus.Warning : RowStatus.Info;
        if (!Owner.IsElevated)
        {
            StatusChip += " · standard user: machine-wide installers need administrator rights";
            StatusKind = RowStatus.Warning;
        }
    }

    protected override void UpdateSummary()
    {
        if (_catalog is null || _installedTab is null || _updatesTab is null || _autoTab is null) return; // the base calls this during the first AddTab
        var tab = SelectedTab ?? _catalog;
        if (ReferenceEquals(tab, _catalog))
        {
            var ticked = _ticked.Count;
            SummaryText = ticked == 0 ? "Nothing selected" : $"{ticked} app(s) selected to install";
            SummaryDetail = $"{_catalog.Table.ItemCount:N0} listed" + (_store is not null ? $" · {_store.BrowseRaw.Length:N0} in the catalog" : "");
            var hidden = ticked - _catalog.Table.SelectedCount;
            Warning = hidden > 0 ? $"{hidden} ticked app(s) are not in the list on screen (another chip or search) and will be installed too." : "";
            return;
        }
        var sel = tab.Table.SelectedCount;
        SummaryText = sel == 0 ? "Nothing selected" : $"{sel} of {tab.Table.ItemCount} selected";
        SummaryDetail = ReferenceEquals(tab, _autoTab) ? AutoUpdateManager.StatusText(AutoUpdateManager.ActiveScope, SafeLoad(AutoUpdateManager.ActiveScope))
            : $"{tab.Table.ItemCount} app(s) listed";
        Warning = "";
    }

    // ==================================================================== helpers
    private Task Warn(string message)
    {
        if (Application.Current?.MainWindow is { IsLoaded: true } w)
            MessageBox.Show(w, message, "Installer", MessageBoxButton.OK, MessageBoxImage.Information);
        else Log.Info(AppKey, message);
        return Task.CompletedTask;
    }

    private static bool Confirm(string text) =>
        Application.Current?.MainWindow is { IsLoaded: true } w &&
        MessageBox.Show(w, text, "Installer", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    public void SelectTabByKey(string key)
    {
        if (Tabs.FirstOrDefault(t => t.Key == key) is { } tab) SelectTab(tab);
    }

    /// <summary>Opens the page on the Updates tab (the Software page's and the vulnerability blade's link).</summary>
    public void ShowUpdates() => SelectTab(_updatesTab);

    // ==================================================================== self-test seams
    internal AppTab CatalogTab => _catalog;
    internal AppTab InstalledTab => _installedTab;
    internal AppTab UpdatesTab => _updatesTab;
    internal AppTab AutoTab => _autoTab;
    internal IReadOnlyCollection<string> TickedIds => _ticked;
}
