using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Views;
using Microsoft.Win32;

namespace DeviceAdvisor.ViewModels;

/// <summary>Result of the last live Windows Update search; survives navigation between pages.</summary>
public sealed class UpdateSearchState
{
    public List<UpdateItem> Items { get; set; } = new();
    public DateTime? CheckedAt { get; set; }
    public bool IsChecking { get; set; }
    public string Progress { get; set; } = "";
    public string? Error { get; set; }
}

public sealed class WingetState
{
    public List<WingetItem> Items { get; set; } = new();
    public DateTime? CheckedAt { get; set; }
    public bool IsChecking { get; set; }
    public string Progress { get; set; } = "";
    public string? Error { get; set; }
}

public sealed class VulnerabilityState
{
    public List<VulnerabilityItem> Items { get; set; } = new();
    public int Unmatched { get; set; }
    public DateTime? CheckedAt { get; set; }
    public bool IsChecking { get; set; }
    public string Progress { get; set; } = "";
    public string? Error { get; set; }
}

public sealed class StorageAnalysisState
{
    public List<FolderSizeItem> Items { get; set; } = new();
    public DateTime? AnalyzedAt { get; set; }
    public bool IsRunning { get; set; }
    public string Progress { get; set; } = "";
    public string? Error { get; set; }
    public string Root { get; set; } = "";
}

public sealed class NetworkScanState
{
    public List<HostItem> Hosts { get; set; } = new();
    public DateTime? ScannedAt { get; set; }
    public bool IsScanning { get; set; }
    public bool PortsScanned { get; set; }
    public string Progress { get; set; } = "";
    public string? Error { get; set; }
    public NetworkScanService.Subnet? Subnet { get; set; }
}

public sealed class MainViewModel : ObservableObject
{
    private static readonly (string header, string[] keys)[] NavLayout =
    {
        ("Hardware", new[] { "os", "device", "cpu", "memory", "storage", "display", "network", "netscan", "devices", "printers" }),
        ("Security", new[] { "security", "compliance", "events", "listeners", "certs", "persistence", "updates", "scanners" }),
        ("Apps", new[] { "app-clean", "app-search", "app-dupes", "app-unlock", "app-drivers", "app-install", "app-uninstall", "app-registry" }),
        ("Software and accounts", new[] { "software", "users", "startup", "services", "processes", "tasks", "extensions" })
    };

    private SystemProfile? _profile;
    private NavItem? _selectedNav;
    private PageViewModel? _currentPage;
    private BladeViewModel? _blade;
    private bool _isBusy;
    private string _busyTitle = "Scanning this device";
    private string _busyText = "";
    private double _progress;
    private string _searchText = "";
    private bool _isNavCollapsed;
    private bool _isTaskPanelOpen;
    private string? _statusMessage;
    private string? _lastExportPath;
    private bool _statusIsError;
    private CancellationTokenSource? _cts;

    public MainViewModel()
    {
        RefreshCommand = new AsyncRelayCommand(LoadAsync, () => !IsBusy && !HasRunningTasks);
        ExportPdfCommand = new AsyncRelayCommand(ExportPdfAsync, () => !IsBusy && Profile is not null);
        ToggleNavCommand = new RelayCommand(() => IsNavCollapsed = !IsNavCollapsed);
        NavigateCommand = new RelayCommand(p => NavigateTo(p as string));
        OpenExportCommand = new RelayCommand(() => OpenPath(LastExportPath), () => LastExportPath is not null && File.Exists(LastExportPath));
        OpenExportFolderCommand = new RelayCommand(() => RevealInExplorer(LastExportPath), () => LastExportPath is not null && File.Exists(LastExportPath));
        DismissStatusCommand = new RelayCommand(() => StatusMessage = null);
        ClearSearchCommand = new RelayCommand(() => SearchText = "");
        OpenRowCommand = new RelayCommand(p => { if (p is RowActivation a) OpenRow(a); });
        CloseBladeCommand = new RelayCommand(CloseBlade);
        RestartElevatedCommand = new RelayCommand(RestartElevated, () => !IsElevated);
        ToggleTaskPanelCommand = new RelayCommand(() => IsTaskPanelOpen = !IsTaskPanelOpen);
        ToggleThemeCommand = new RelayCommand(ThemeService.Toggle);
        ThemeService.Changed += () => OnPropertyChanged(nameof(IsDarkTheme));
        ClearCompletedTasksCommand = new RelayCommand(ClearCompletedTasks, () => Tasks.Any(t => !t.IsRunning));
        OpenWebsiteCommand = new RelayCommand(() => ManagementService.Open(WebsiteUrl));
        OpenLogCommand = new AsyncRelayCommand(OpenLogAsync);
        DiagnosticsCommand = new RelayCommand(() =>
        {
            Log.Info("ui", "Diagnostics opened");
            ShowBlade(BladeFactory.Diagnostics(this));
        });

        NavItems.Add(new NavItem("overview", "Overview", ""));
        NavItems.Add(new NavItem(ScanHistory.SectionKey, ScanHistory.SectionTitle, ScanHistory.Glyph));
        foreach (var (header, keys) in NavLayout)
        {
            NavItems.Add(new NavItem("header:" + header, header, "", isHeader: true));
            foreach (var key in keys)
            {
                if (Apps.AppCatalog.Find(key) is { } app)
                {
                    NavItems.Add(new NavItem(app.Key, app.Title, app.Glyph));
                    continue;
                }
                var meta = ProfileCollector.SectionCatalog.First(s => s.Key == key);
                NavItems.Add(new NavItem(meta.Key, meta.Title, meta.Glyph));
            }
        }

        StartClock();
    }

    // ------------------------------------------------------------------ status bar
    private DispatcherTimer? _clockTimer;
    private string _clockText = FormatClock();

    /// <summary>Date and time shown at the left of the status bar; ticks once a second.</summary>
    public string ClockText
    {
        get => _clockText;
        private set => Set(ref _clockText, value);
    }

    public string WebsiteText => "therandomadmin.com";
    public string WebsiteUrl => "https://therandomadmin.com";

    private static string FormatClock() => DateTime.Now.ToString("dddd, d MMMM yyyy  ·  HH:mm:ss");

    private void StartClock()
    {
        // Only meaningful when a dispatcher is running (the window); headless modes skip it harmlessly.
        if (Application.Current is null) return;
        _clockTimer = new DispatcherTimer(DispatcherPriority.Background, Application.Current.Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _clockTimer.Tick += (_, _) => ClockText = FormatClock();
        _clockTimer.Start();
    }

    public ObservableCollection<NavItem> NavItems { get; } = new();
    public ObservableCollection<TaskItem> Tasks { get; } = new();
    public UpdateSearchState UpdateState { get; } = new();

    public ICommand RefreshCommand { get; }
    public ICommand ExportPdfCommand { get; }
    public ICommand ToggleNavCommand { get; }
    public ICommand NavigateCommand { get; }
    public ICommand OpenExportCommand { get; }
    public ICommand OpenExportFolderCommand { get; }
    public ICommand DismissStatusCommand { get; }
    public ICommand ClearSearchCommand { get; }
    public ICommand OpenRowCommand { get; }
    public ICommand CloseBladeCommand { get; }
    public ICommand RestartElevatedCommand { get; }
    public ICommand ToggleTaskPanelCommand { get; }
    public ICommand ToggleThemeCommand { get; }
    public ICommand ClearCompletedTasksCommand { get; }
    public ICommand OpenWebsiteCommand { get; }
    public ICommand OpenLogCommand { get; }
    public ICommand DiagnosticsCommand { get; }

    /// <summary>Today's diagnostic log, shown as the tooltip of the Activity panel's "Open log" link.</summary>
    public string LogFilePath => Log.CurrentFile.Length > 0 ? Log.CurrentFile : "The log is not available in this session.";

    /// <summary>Shows today's log file selected in Explorer, once what is queued has reached it (waited for off the UI thread).</summary>
    private async Task OpenLogAsync()
    {
        var file = Log.CurrentFile;
        Log.Info("ui", "Open log: " + file);
        await Task.Run(Log.Flush);
        var r = ManagementService.OpenFolder(file);
        if (!r.Ok) ShowStatus("Could not open the log: " + r.Message, isError: true);
    }

    public SystemProfile? Profile
    {
        get => _profile;
        private set
        {
            if (Set(ref _profile, value))
            {
                OnPropertyChanged(nameof(HasProfile));
                OnPropertyChanged(nameof(ComputerName));
                OnPropertyChanged(nameof(UserName));
                OnPropertyChanged(nameof(ElevationText));
                OnPropertyChanged(nameof(IsElevated));
                OnPropertyChanged(nameof(ShowRestartElevated));
                OnPropertyChanged(nameof(GeneratedText));
            }
        }
    }

    public bool HasProfile => Profile is not null;
    public string ComputerName => Profile?.ComputerName ?? Environment.MachineName;
    public string UserName => Profile?.UserName ?? Environment.UserDomainName + "\\" + Environment.UserName;
    public bool IsElevated => Profile?.IsElevated ?? Elevation.IsElevated();
    public bool ShowRestartElevated => !IsElevated;
    public string ElevationText => IsElevated ? "Administrator" : "Standard user";
    public string GeneratedText => Profile is null ? "" : "Scanned " + Profile.GeneratedAt.ToString("yyyy-MM-dd HH:mm");

    private bool _suppressNavSelection;

    public NavItem? SelectedNav
    {
        get => _selectedNav;
        set
        {
            if (_suppressNavSelection) return;
            if (value is { IsHeader: true }) return;
            if (Set(ref _selectedNav, value))
            {
                CloseBlade();
                ShowPage(value);
            }
        }
    }

    public PageViewModel? CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (Set(ref _currentPage, value))
            {
                SearchText = "";
                OnPropertyChanged(nameof(ShowSearch));
            }
        }
    }

    public bool ShowSearch => CurrentPage?.ShowSearch ?? false;

    public BladeViewModel? Blade
    {
        get => _blade;
        private set
        {
            var old = _blade;
            if (Set(ref _blade, value))
            {
                old?.DetachTask();
                OnPropertyChanged(nameof(HasBlade));
                LogBladeChange(old, value);
            }
        }
    }

    /// <summary>Every way a blade opens or closes goes through <see cref="Blade"/>, so this is where it is logged.</summary>
    private static void LogBladeChange(BladeViewModel? old, BladeViewModel? now)
    {
        if (now is null)
        {
            if (old is not null) Log.Info("blade", "Closed blade " + Describe(old));
            return;
        }
        // A section refresh rebuilds the blade that is showing; that is not the user opening something.
        if (old is not null && old.EntityKey.Length > 0 && old.EntityKey == now.EntityKey && old.TypeKey == now.TypeKey)
            Log.Debug("blade", "Rebuilt blade " + Describe(now));
        else
            Log.Info("blade", "Opened blade " + Describe(now));

        static string Describe(BladeViewModel b) =>
            "[" + (b.TypeKey.Length > 0 ? b.TypeKey : b.SectionKey.Length > 0 ? b.SectionKey : "-") + "] " + b.Title +
            (b.EntityKey.Length > 0 ? " (" + b.EntityKey + ")" : "");
    }

    public bool HasBlade => Blade is not null;

    // ------------------------------------------------------------------ activity panel
    public bool IsTaskPanelOpen
    {
        get => _isTaskPanelOpen;
        set => Set(ref _isTaskPanelOpen, value);
    }

    public int RunningTaskCount => Tasks.Count(t => t.IsRunning);
    public bool HasRunningTasks => RunningTaskCount > 0;
    public bool HasTasks => Tasks.Count > 0;
    public string TaskPanelSummary => RunningTaskCount switch
    {
        0 => Tasks.Count == 0 ? "No activity yet" : Tasks.Count == 1 ? "1 completed" : $"{Tasks.Count(t => !t.IsRunning)} completed",
        1 => "1 running",
        _ => $"{RunningTaskCount} running"
    };

    private void NotifyTaskCounts()
    {
        OnPropertyChanged(nameof(RunningTaskCount));
        OnPropertyChanged(nameof(HasRunningTasks));
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(TaskPanelSummary));
        RelayCommand.Refresh();
    }

    /// <summary>Registers and starts a background task. The work runs to completion even if the blade or page that started it goes away.</summary>
    public TaskItem StartTask(string title, string detail, string glyph, string sectionKey, string entityKey,
        Func<IProgress<string>, CancellationToken, Task<ActionResult>> work, bool refreshSection, Func<Task>? afterCompletion = null, bool cancellable = false,
        bool sensitive = false)
    {
        var task = new TaskItem(title, detail, glyph, sectionKey, entityKey) { Cancellable = cancellable, Sensitive = sensitive };
        task.CancelCommand = new RelayCommand(task.Cancel, () => task.CanCancel);
        task.DismissCommand = new RelayCommand(() => DismissTask(task), () => !task.IsRunning);
        task.OpenCommand = new AsyncRelayCommand(() => OpenTaskAsync(task));
        Tasks.Insert(0, task);
        NotifyTaskCounts();

        // If no blade is showing this task, surface the activity panel so the progress stays visible.
        if (Blade is null || Blade.EntityKey != entityKey || entityKey.Length == 0) IsTaskPanelOpen = true;

        Log.Info("task", "Task started: " + title + (detail.Length > 0 ? ": " + detail : "") + (entityKey.Length > 0 ? " [" + entityKey + "]" : ""));
        _ = RunTaskAsync(task, work, refreshSection, afterCompletion);
        return task;
    }

    private async Task RunTaskAsync(TaskItem task, Func<IProgress<string>, CancellationToken, Task<ActionResult>> work, bool refreshSection, Func<Task>? afterCompletion)
    {
        ActionResult result;
        var sw = Stopwatch.StartNew();
        var trail = new TaskBreadcrumbs(task);
        string Took() => sw.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s";
        // A sensitive result (a Wi-Fi key) stays on screen only; it must not reach the file or Log.LastLine.
        string Shown(string message) => task.Sensitive ? "result withheld (sensitive)" : message;
        try
        {
            result = await work(trail, task.CancellationToken);
            trail.Finish();
            if (!result.Ok && task.CancellationToken.IsCancellationRequested)
                Log.Info("task", $"Task cancelled after {Took()}: {task.Title}: {Shown(result.Message)}");
            else if (result.Ok)
                Log.Info("task", $"Task finished in {Took()}: {task.Title}: {Shown(result.Message)}");
            else
                Log.Warn("task", $"Task finished with a problem after {Took()}: {task.Title}: {Shown(result.Message)}");
        }
        catch (OperationCanceledException)
        {
            trail.Finish();
            Log.Info("task", $"Task cancelled after {Took()}: {task.Title}");
            result = ActionResult.Failure("Cancelled.");
        }
        catch (Exception ex)
        {
            // Logged here because the friendly message the panel shows drops the exception type and stack.
            trail.Finish();
            if (task.Sensitive)
                Log.Error("task", $"Task failed after {Took()}: {task.Title}: {ex.GetType().Name} (details withheld, sensitive)");
            else
                Log.Error("task", $"Task failed after {Took()}: {task.Title}: {ex.Message}", ex);
            result = ActionResult.FromException(ex);
        }
        task.Complete(result);
        NotifyTaskCounts();

        try
        {
            if (refreshSection && task.SectionKey.Length > 0) await RefreshSectionAsync(task.SectionKey, keepBlade: true);
            if (afterCompletion is not null) await afterCompletion();
        }
        catch (Exception ex)
        {
            Log.Error("task", "The view could not be refreshed after " + task.Title + ": " + ex.Message, ex);
            StatusIsError = true;
            StatusMessage = "The view could not be refreshed: " + ex.Message;
        }
    }

    /// <summary>
    /// Passes progress through to the task and leaves a trail in the log: the latest step at most once every 5 s per
    /// task (a timer writes the last step before a stall, so a hang shows where it stopped), and the final one at the end.
    /// </summary>
    private sealed class TaskBreadcrumbs : IProgress<string>
    {
        private const long QuietMs = 5000;
        private readonly TaskItem _task;
        private readonly object _gate = new();
        private string? _latest;
        private string? _logged;
        private long _lastLogged = long.MinValue / 2;
        private System.Threading.Timer? _timer;
        private bool _done;

        public TaskBreadcrumbs(TaskItem task) => _task = task;

        public void Report(string value)
        {
            _task.Progress.Report(value);
            lock (_gate)
            {
                if (_done) return;
                _latest = value;
                var since = Environment.TickCount64 - _lastLogged;
                if (since >= QuietMs) Write();
                else _timer ??= new System.Threading.Timer(_ => OnTimer(), null, QuietMs - since, Timeout.Infinite);
            }
        }

        public void Finish()
        {
            lock (_gate)
            {
                if (_done) return;
                _done = true;
                _timer?.Dispose();
                _timer = null;
                Write();
            }
        }

        private void OnTimer()
        {
            lock (_gate)
            {
                _timer?.Dispose();
                _timer = null;
                if (!_done) Write();
            }
        }

        private void Write()
        {
            if (_task.Sensitive || _latest is null || _latest == _logged) return;
            _logged = _latest;
            _lastLogged = Environment.TickCount64;
            Log.Info("task", _task.Title + ": " + _latest);
        }
    }

    private void DismissTask(TaskItem task)
    {
        Tasks.Remove(task);
        NotifyTaskCounts();
        if (Tasks.Count == 0) IsTaskPanelOpen = false;
    }

    private void ClearCompletedTasks()
    {
        foreach (var t in Tasks.Where(t => !t.IsRunning).ToList()) Tasks.Remove(t);
        NotifyTaskCounts();
        if (Tasks.Count == 0) IsTaskPanelOpen = false;
    }

    private async Task OpenTaskAsync(TaskItem task)
    {
        if (task.OpenAction is not null)
        {
            await task.OpenAction();
            return;
        }
        if (task.SectionKey.Length > 0) NavigateTo(task.SectionKey);
        if (task.EntityKey.Length > 0) OpenEntity(task.SectionKey, task.EntityKey);
    }

    /// <summary>When a blade opens or is rebuilt, mirror any task still running (or the latest finished one) for the same entity.</summary>
    private void AttachTasksToBlade(BladeViewModel blade)
    {
        if (blade.EntityKey.Length == 0) return;
        var related = Tasks.Where(t => t.EntityKey == blade.EntityKey).ToList();
        var running = related.FirstOrDefault(t => t.IsRunning);
        if (running is not null)
        {
            blade.AttachTask(running);
            return;
        }
        var latest = related.FirstOrDefault();
        if (latest is not null && latest.Message is not null && (DateTime.Now - latest.StartedAt).TotalMinutes < 10)
            blade.SetMessage(latest.Message, latest.Status);
    }

    // ------------------------------------------------------------------ busy overlay (full scan only)
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value)) RelayCommand.Refresh();
        }
    }

    public string BusyTitle
    {
        get => _busyTitle;
        private set => Set(ref _busyTitle, value);
    }

    public string BusyText
    {
        get => _busyText;
        private set => Set(ref _busyText, value);
    }

    public double Progress
    {
        get => _progress;
        private set
        {
            if (Set(ref _progress, value)) OnPropertyChanged(nameof(ProgressText));
        }
    }

    public string ProgressText => Progress.ToString("0") + "%";

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (Set(ref _searchText, value)) OnPropertyChanged(nameof(HasSearchText));
        }
    }

    public bool HasSearchText => SearchText.Length > 0;

    public bool IsNavCollapsed
    {
        get => _isNavCollapsed;
        set
        {
            if (Set(ref _isNavCollapsed, value)) OnPropertyChanged(nameof(NavWidth));
        }
    }

    public double NavWidth => IsNavCollapsed ? 48 : 236;

    /// <summary>Drives the top-bar switch: a moon while light, a sun while dark.</summary>
    public bool IsDarkTheme => ThemeService.Current == AppTheme.Dark;

    public string? StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (Set(ref _statusMessage, value)) OnPropertyChanged(nameof(HasStatus));
        }
    }

    public bool HasStatus => StatusMessage is not null;

    /// <summary>Puts a line in the status bar. The one way anything outside this class reports a result there.</summary>
    public void ShowStatus(string? message, bool isError = false)
    {
        StatusIsError = isError;
        StatusMessage = message;
    }

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => Set(ref _statusIsError, value);
    }

    public string? LastExportPath
    {
        get => _lastExportPath;
        private set
        {
            if (Set(ref _lastExportPath, value)) RelayCommand.Refresh();
        }
    }

    // ------------------------------------------------------------------ scanning
    public async Task LoadAsync()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        CloseBlade();
        Log.Info("profile", Profile is null ? "Inventory scan started" : "Inventory refresh started");
        IsBusy = true;
        BusyTitle = Profile is null ? "Scanning this device" : "Refreshing inventory";
        BusyText = "Starting inventory…";
        Progress = 0;
        StatusMessage = null;

        var progress = new Progress<CollectProgress>(p =>
        {
            Progress = 100.0 * p.Completed / Math.Max(1, p.Total);
            BusyText = p.Message;
        });

        try
        {
            var profile = await ProfileCollector.CollectAsync(progress, ct);
            if (ct.IsCancellationRequested) return;

            Profile = profile;
            RefreshNavBadges();

            var currentKey = CurrentPage?.Key ?? "overview";
            _selectedNav = null;
            SelectedNav = NavItems.FirstOrDefault(n => n.Key == currentKey) ?? NavItems[0];
        }
        catch (OperationCanceledException)
        {
            Log.Info("profile", "Inventory scan cancelled");
        }
        catch (Exception ex)
        {
            Log.Error("profile", "The inventory could not be completed: " + ex.Message, ex);
            StatusIsError = true;
            StatusMessage = "The inventory could not be completed: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RefreshNavBadges()
    {
        if (Profile is null) return;
        foreach (var item in NavItems.Where(n => !n.IsHeader))
            item.Section = Profile[item.Key];
        // Re-issue the collection so the badges re-bind. The two-way selection binding fires while the list is
        // empty, so ignore it until the items are back.
        var snapshot = NavItems.ToList();
        var selected = _selectedNav;
        _suppressNavSelection = true;
        try
        {
            NavItems.Clear();
            foreach (var n in snapshot) NavItems.Add(n);
        }
        finally
        {
            _suppressNavSelection = false;
        }
        _selectedNav = selected;
        OnPropertyChanged(nameof(SelectedNav));
    }

    private void ShowPage(NavItem? item)
    {
        if (item is null || Profile is null) return;
        Log.Info("nav", $"Opened page {item.Title} ({item.Key})");
        if (item.Key == "overview")
        {
            CurrentPage = new OverviewPageViewModel(Profile, NavigateCommand);
            return;
        }
        if (Apps.AppCatalog.IsApp(item.Key))
        {
            CurrentPage = AppPage(item.Key);
            return;
        }
        var section = Profile[item.Key];
        if (section is null) return;
        CurrentPage = CreatePage(section);
    }

    // ------------------------------------------------------------------ native apps
    private readonly Dictionary<string, Apps.AppPageViewModel> _appPages = new(StringComparer.Ordinal);

    /// <summary>An app page, created once and kept so its scan results and ticks survive navigation.</summary>
    public Apps.AppPageViewModel? AppPage(string key)
    {
        if (Apps.AppCatalog.Find(key) is not { } entry) return null;
        if (_appPages.TryGetValue(key, out var existing)) return existing;
        var page = entry.Create(this);
        _appPages[key] = page;
        return page;
    }

    /// <summary>Navigates to an app, optionally configuring it first (the Storage page's "Clean now" redirect).</summary>
    public void OpenApp(string key, Action<Apps.AppPageViewModel>? configure = null)
    {
        var page = AppPage(key);
        if (page is null) return;
        configure?.Invoke(page);
        NavigateTo(key);
    }

    /// <summary>The one place for application updates: the Installer's Updates tab (the Software page and the NVD blade link here).</summary>
    public void OpenInstallerUpdates()
    {
        CloseBlade();
        OpenApp(Apps.InstallerPageViewModel.PageKey, p => (p as Apps.InstallerPageViewModel)?.ShowUpdates());
    }

    private PageViewModel CreatePage(ReportSection section) => section.Key switch
    {
        "updates" => new UpdatesPageViewModel(section, this),
        "scanners" => new ScannersPageViewModel(section, this),
        "software" => new SoftwarePageViewModel(section, this),
        "storage" => new StoragePageViewModel(section, this),
        "network" => new NetworkPageViewModel(section, this),
        "netscan" => new NetworkScanPageViewModel(section, this),
        ScanHistory.SectionKey => new ChangesPageViewModel(section, this),
        _ => new SectionPageViewModel(section)
    };

    // ------------------------------------------------------------------ network scan
    public NetworkScanState NetScanState { get; } = new();

    public Task ScanNetworkAsync(bool scanPorts)
    {
        if (NetScanState.IsScanning) return Task.CompletedTask;
        var subnet = NetworkScanService.LocalSubnets().FirstOrDefault();
        if (subnet is null)
        {
            StatusIsError = true;
            StatusMessage = "No scannable IPv4 network was found. Connect to a network and refresh.";
            return Task.CompletedTask;
        }
        NetScanState.IsScanning = true;
        NetScanState.Subnet = subnet;
        NetScanState.Error = null;
        (CurrentPage as NetworkScanPageViewModel)?.ApplyState();
        var task = StartTask("Scanning " + subnet.Cidr, "Starting…", "", "netscan", "", (progress, ct) =>
        {
            var relay = new Progress<string>(m => { NetScanState.Progress = m; progress.Report(m); });
            try
            {
                return ScanCore(subnet, scanPorts, relay, ct);
            }
            finally
            {
                NetScanState.IsScanning = false;
            }
        }, refreshSection: false, afterCompletion: () =>
        {
            (CurrentPage as NetworkScanPageViewModel)?.ApplyState();
            if (Profile?["netscan"] is { } section && NetScanState.ScannedAt is not null && NetScanState.Subnet is not null)
            {
                var card = Services.Collectors.NetworkScanCollector.BuildResultsCard(NetScanState.Hosts, NetScanState.Subnet, NetScanState.ScannedAt.Value);
                var idx = section.Cards.FindIndex(c => c.Title == Services.Collectors.NetworkScanCollector.ResultsCardTitle);
                if (idx >= 0) section.Cards[idx] = card;
                RefreshNavBadges();
            }
            return Task.CompletedTask;
        }, cancellable: true);
        task.OpenAction = () => { NavigateTo("netscan"); return Task.CompletedTask; };
        task.OpenLabel = "View results";
        return task.Completion;
    }

    private async Task<ActionResult> ScanCore(NetworkScanService.Subnet subnet, bool scanPorts, IProgress<string> progress, CancellationToken ct)
    {
        try
        {
            var hosts = await NetworkScanService.ScanAsync(subnet, scanPorts, progress, ct);
            NetScanState.Hosts = hosts;
            NetScanState.ScannedAt = DateTime.Now;
            NetScanState.PortsScanned = scanPorts;
            return ActionResult.Success(hosts.Count == 0 ? "No other devices responded." : hosts.Count == 1 ? "1 device found." : $"{hosts.Count} devices found.");
        }
        catch (OperationCanceledException)
        {
            NetScanState.Error = "Cancelled.";
            return ActionResult.Failure("Cancelled.");
        }
        catch (Exception ex)
        {
            NetScanState.Error = ex.Message;
            return ActionResult.Failure(ex.Message);
        }
    }

    public Task RescanHostAsync(HostItem host, BladeViewModel? blade)
    {
        var subnet = NetScanState.Subnet ?? NetworkScanService.LocalSubnets().FirstOrDefault();
        if (subnet is null) return Task.CompletedTask;
        var task = StartTask("Re-scan " + host.Ip, "Probing…", "", "netscan", BladeFactory.EntityKey(host), async (progress, ct) =>
        {
            var fresh = await NetworkScanService.ScanAsync(subnet with { Network = host.IpSort - 1, Broadcast = host.IpSort + 1 }, true, progress, ct);
            var updated = fresh.FirstOrDefault(h => h.Ip == host.Ip);
            if (updated is null) return ActionResult.Failure(host.Ip + " did not respond this time.");
            var i = NetScanState.Hosts.FindIndex(h => h.Ip == host.Ip);
            if (i >= 0) NetScanState.Hosts[i] = updated; else NetScanState.Hosts.Add(updated);
            return ActionResult.Success($"{host.Ip}: {(updated.PingMs >= 0 ? updated.PingMs + " ms" : "no ping")}, {updated.OpenPorts.Count} open port(s)" + (updated.OpenPorts.Count > 0 ? ": " + Services.Collectors.NetworkScanCollector.PortsText(updated) : "") + ".");
        }, refreshSection: false, afterCompletion: () =>
        {
            if (Profile?["netscan"] is { } section && NetScanState.ScannedAt is not null && NetScanState.Subnet is not null)
            {
                var card = Services.Collectors.NetworkScanCollector.BuildResultsCard(NetScanState.Hosts, NetScanState.Subnet, NetScanState.ScannedAt.Value);
                var idx = section.Cards.FindIndex(c => c.Title == Services.Collectors.NetworkScanCollector.ResultsCardTitle);
                if (idx >= 0) section.Cards[idx] = card;
            }
            return Task.CompletedTask;
        }, cancellable: true);
        blade?.AttachTask(task);
        return task.Completion;
    }

    // ------------------------------------------------------------------ winget
    public WingetState WingetState { get; } = new();

    public Task CheckWingetAsync()
    {
        if (WingetState.IsChecking) return Task.CompletedTask;
        WingetState.IsChecking = true;
        WingetState.Error = null;
        (CurrentPage as SoftwarePageViewModel)?.ApplyState();
        var task = StartTask("Checking for winget upgrades", "Starting winget…", "", "software", "", async (progress, ct) =>
        {
            var relay = new Progress<string>(m => { WingetState.Progress = m; progress.Report(m); (CurrentPage as SoftwarePageViewModel)?.ApplyState(); });
            try
            {
                var (items, error) = await WingetService.UpgradesAsync(relay, ct);
                WingetState.Items = items;
                WingetState.Error = error;
                WingetState.CheckedAt = DateTime.Now;
                return error is null ? ActionResult.Success(items.Count == 0 ? "Everything winget knows about is up to date." : items.Count == 1 ? "1 upgrade available." : $"{items.Count} upgrades available.") : ActionResult.Failure(error);
            }
            finally
            {
                WingetState.IsChecking = false;
            }
        }, refreshSection: false, afterCompletion: () =>
        {
            (CurrentPage as SoftwarePageViewModel)?.ApplyState();
            if (Profile?["software"] is { } section && WingetState.Error is null && WingetState.CheckedAt is not null)
            {
                var card = SoftwarePageViewModel.BuildWingetCard(WingetState, this, withActions: false);
                var idx = section.Cards.FindIndex(c => c.Title == Services.Collectors.SoftwareCollector.WingetCardTitle);
                if (idx >= 0) section.Cards[idx] = card;
            }
            return Task.CompletedTask;
        }, cancellable: true);
        task.OpenAction = () => { NavigateTo("software"); return Task.CompletedTask; };
        task.OpenLabel = "View software";
        return task.Completion;
    }

    // ------------------------------------------------------------------ vulnerabilities (NVD)
    public VulnerabilityState VulnState { get; } = new();

    public Task CheckVulnerabilitiesAsync()
    {
        if (VulnState.IsChecking) return Task.CompletedTask;
        var software = Profile?["software"]?.Cards.Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows).Select(r => r.Tag).OfType<SoftwareItem>().Distinct().ToList() ?? new List<SoftwareItem>();
        VulnState.IsChecking = true;
        VulnState.Error = null;
        VulnState.Progress = "Matching applications…";
        (CurrentPage as SoftwarePageViewModel)?.ApplyState();
        var task = StartTask("Checking for known vulnerabilities", "Matching applications…", "", "software", "", async (progress, ct) =>
        {
            var relay = new Progress<string>(m => { VulnState.Progress = m; progress.Report(m); (CurrentPage as SoftwarePageViewModel)?.ApplyState(); });
            try
            {
                var (items, unmatched, error) = await VulnerabilityService.CheckAsync(software, relay, ct);
                VulnState.Items = items;
                VulnState.Unmatched = unmatched;
                VulnState.Error = error;
                VulnState.CheckedAt = DateTime.Now;
                var affected = items.Count(i => i.Cves.Count > 0);
                return error is null
                    ? ActionResult.Success(items.Count == 0 ? "No installed application is in the NVD catalogue." : affected == 0 ? $"{items.Count} application(s) checked, no known CVEs for the installed versions." : $"{affected} of {items.Count} checked application(s) have known CVEs.")
                    : ActionResult.Failure(error);
            }
            finally
            {
                VulnState.IsChecking = false;
            }
        }, refreshSection: false, afterCompletion: () =>
        {
            (CurrentPage as SoftwarePageViewModel)?.ApplyState();
            if (Profile?["software"] is { } section && VulnState.CheckedAt is not null)
            {
                var card = SoftwarePageViewModel.BuildVulnerabilityCard(VulnState, this, withActions: false);
                var idx = section.Cards.FindIndex(c => c.Title == Services.Collectors.SoftwareCollector.VulnerabilityCardTitle);
                if (idx >= 0) section.Cards[idx] = card;
                ProfileCollector.BuildFindings(Profile);
                RefreshNavBadges();
            }
            return Task.CompletedTask;
        }, cancellable: true);
        task.OpenAction = () => { NavigateTo("software"); return Task.CompletedTask; };
        task.OpenLabel = "View results";
        return task.Completion;
    }

    public Task UpgradeWingetAsync(WingetItem item, BladeViewModel? blade)
    {
        var task = StartTask("Upgrade " + item.Name, "Starting winget…", "", "software", BladeFactory.EntityKey(item),
            (progress, ct) => WingetService.UpgradeAsync(item, progress, ct), refreshSection: true, afterCompletion: CheckWingetAsync, cancellable: true);
        blade?.AttachTask(task);
        return task.Completion;
    }

    public Task UpgradeAllWingetAsync()
    {
        var task = StartTask("Upgrade all winget packages", "Starting winget…", "", "software", "",
            (progress, ct) => WingetService.UpgradeAllAsync(progress, ct), refreshSection: true, afterCompletion: CheckWingetAsync, cancellable: true);
        return task.Completion;
    }

    // ------------------------------------------------------------------ storage
    public StorageAnalysisState StorageState { get; } = new();

    public Task AnalyzeStorageAsync()
    {
        if (StorageState.IsRunning) return Task.CompletedTask;
        var root = Environment.GetEnvironmentVariable("SystemDrive") + "\\";
        StorageState.IsRunning = true;
        StorageState.Root = root;
        StorageState.Error = null;
        (CurrentPage as StoragePageViewModel)?.ApplyState();
        var task = StartTask("Analyzing " + root, "Listing folders…", "", "storage", "", (progress, ct) =>
        {
            var relay = new Progress<string>(m => { StorageState.Progress = m; progress.Report(m); });
            try
            {
                var items = StorageAnalysis.LargestFolders(root, 30, relay, ct);
                StorageState.Items = items;
                StorageState.AnalyzedAt = DateTime.Now;
                return Task.FromResult(ActionResult.Success($"Measured the largest folders on {root}."));
            }
            catch (OperationCanceledException)
            {
                StorageState.Error = "Cancelled.";
                return Task.FromResult(ActionResult.Failure("Cancelled."));
            }
            finally
            {
                StorageState.IsRunning = false;
            }
        }, refreshSection: false, afterCompletion: () =>
        {
            (CurrentPage as StoragePageViewModel)?.ApplyState();
            if (Profile?["storage"] is { } section && StorageState.AnalyzedAt is not null)
            {
                var card = StoragePageViewModel.BuildLargestCard(StorageState, this, withActions: false);
                var idx = section.Cards.FindIndex(c => c.Title == Services.Collectors.StorageCollector.LargestCardTitle);
                if (idx >= 0) section.Cards[idx] = card;
            }
            return Task.CompletedTask;
        }, cancellable: true);
        task.OpenAction = () => { NavigateTo("storage"); return Task.CompletedTask; };
        task.OpenLabel = "View storage";
        return task.Completion;
    }

    // ------------------------------------------------------------------ data recovery
    private List<RecoveryToolItem>? _recoveryTools;

    /// <summary>The recovery-tool catalogue with its local state, rebuilt whenever a recovery action changes it.</summary>
    public IReadOnlyList<RecoveryToolItem> RecoveryTools => _recoveryTools ??= RecoveryToolService.Catalog();

    public RecoveryToolItem RecoveryTool(string key) =>
        RecoveryTools.FirstOrDefault(t => t.Key == key) ?? new RecoveryToolItem { Key = key, Name = key };

    public void InvalidateRecovery() => _recoveryTools = null;

    public DiskHealthService.DiskHealth? HealthForDisk(int index) =>
        DiskHealthService.CachedOrRead().FirstOrDefault(h => h.Index == index);

    /// <summary>The physical disk a drive letter sits on, so the volume blade can show the same health verdict.</summary>
    public DiskHealthService.DiskHealth? HealthForVolume(string drive)
    {
        var letter = drive.TrimEnd('\\');
        foreach (var h in DiskHealthService.CachedOrRead())
        {
            if (RecoveryToolService.VolumesOnDisk(h.Index).Any(v => string.Equals(v, letter, StringComparison.OrdinalIgnoreCase))) return h;
        }
        return null;
    }

    /// <summary>System Protection for one volume, in words, with whether it is on so buttons carry the right reason.</summary>
    public (string text, RowStatus status, bool enabled) ProtectionFor(string drive)
    {
        var letter = drive.TrimEnd('\\');
        var p = ShadowCopyService.CachedOrCheap();
        if (p.GloballyDisabled)
            return ("Disabled for this device (DisableSR): Windows keeps no restore points or previous versions.", RowStatus.Warning, false);
        var storage = p.Storage.FirstOrDefault(s => string.Equals(s.Drive, letter, StringComparison.OrdinalIgnoreCase));
        if (storage is not null)
            return ($"On for {letter} — {storage.Used} used of {storage.Maximum} reserved on {storage.OnDrive}", RowStatus.Good, true);
        var hasCopies = false;
        try
        {
            hasCopies = ShadowCopyService.List(letter).Count > 0;
        }
        catch
        {
        }
        if (hasCopies) return ($"On for {letter} (shadow copies exist)" + (p.Error is null ? "" : "; " + p.Error), RowStatus.Good, true);
        if (p.Error is not null && !IsElevated) return ($"Unknown for {letter}. {p.Error}", RowStatus.Info, false);
        return ($"Off for {letter}: no space is reserved and no previous versions are kept.", RowStatus.Warning, false);
    }

    /// <summary>Asks for a destination folder and refuses one on the volume being recovered from.</summary>
    private string? AskDestination(string title, string sourceVolume, string subfolder) =>
        AskDestination(title, subfolder, RecoveryToolService.SuggestDestination(sourceVolume, subfolder),
            chosen => RecoveryToolService.DestinationProblem(sourceVolume, chosen));

    /// <summary>
    /// The same, for a whole physical disk: every volume on that disk is refused, not just one, because a carve of
    /// \\.\PhysicalDriveN writes over the unallocated space it is reading if it lands anywhere on the same disk.
    /// </summary>
    private string? AskDestinationOffDisk(string title, int diskIndex, string subfolder) =>
        AskDestination(title, subfolder, RecoveryToolService.SuggestDestinationForDisk(diskIndex, subfolder),
            chosen => RecoveryToolService.DestinationProblemForDisk(diskIndex, chosen));

    private string? AskDestination(string title, string subfolder, string suggestion, Func<string, string?> validate)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        try
        {
            var parent = suggestion.Length > 0 ? Path.GetDirectoryName(suggestion) : null;
            if (parent is { Length: > 0 })
            {
                Directory.CreateDirectory(parent);
                dialog.InitialDirectory = parent;
            }
        }
        catch
        {
        }
        if (dialog.ShowDialog(Application.Current?.MainWindow) != true) return null;
        var chosen = dialog.FolderName;
        var problem = validate(chosen);
        if (problem is not null)
        {
            MessageBox.Show(Application.Current?.MainWindow, problem, title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        var stamped = Path.Combine(chosen, "DeviceAdvisor-" + subfolder + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        try
        {
            Directory.CreateDirectory(stamped);
        }
        catch (Exception ex)
        {
            MessageBox.Show(Application.Current?.MainWindow, "The destination folder could not be created: " + ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        return stamped;
    }

    /// <summary>Registers a recovery task; its Open button jumps to the recovered files when there are any.</summary>
    private TaskItem StartRecovery(string title, string detail, string glyph, string entityKey,
        Func<IProgress<string>, CancellationToken, Task<ActionResult>> work, string? openPath, BladeViewModel? blade, bool refreshSection = true)
    {
        var task = StartTask(title, detail, glyph, "storage", entityKey, work, refreshSection, afterCompletion: () =>
        {
            InvalidateRecovery();
            return Task.CompletedTask;
        }, cancellable: true);
        if (openPath is { Length: > 0 })
        {
            task.OpenAction = () =>
            {
                ManagementService.OpenFolder(openPath);
                return Task.CompletedTask;
            };
            task.OpenLabel = "Open recovered files";
        }
        blade?.AttachTask(task);
        return task;
    }

    public Task RestoreRecycleItemAsync(RecycleBinItem item, bool overwrite, BladeViewModel? blade) =>
        StartRecovery("Restore " + item.Name, "Moving it back to " + item.OriginalFolder + "…", "",
            BladeFactory.EntityKey(item), (_, _) => Task.FromResult(RecycleBinService.Restore(item, overwrite)),
            item.OriginalFolder, blade).Completion;

    public Task RestoreRecycleBinAsync(string? volume, BladeViewModel? blade)
    {
        var where = volume is { Length: > 0 } ? volume : "every volume";
        return StartRecovery("Restore the Recycle Bin on " + where, "Reading the deleted items…", "", "",
            (progress, ct) =>
            {
                var items = RecycleBinService.Items(volume, out _);
                return RecycleBinService.RestoreAllAsync(items, progress, ct);
            }, null, blade).Completion;
    }

    public Task MountShadowAsync(ShadowCopyItem? sc, BladeViewModel? blade, bool openExplorer)
    {
        if (sc is null) return Task.CompletedTask;
        var folder = ShadowCopyService.MountFolderFor(sc);
        return StartRecovery("Browse the " + Fmt.DateTime(sc.Created) + " copy", "Mounting…", "", BladeFactory.EntityKey(sc),
            async (progress, ct) =>
            {
                var r = await ShadowCopyService.MountAsync(sc, progress, ct);
                if (r.Ok && openExplorer) ManagementService.OpenFolder(folder);
                return r;
            }, folder, blade).Completion;
    }

    public Task UnmountShadowAsync(ShadowCopyItem sc, BladeViewModel? blade) =>
        StartRecovery("Unmount the " + Fmt.DateTime(sc.Created) + " copy", "Removing the link…", "", BladeFactory.EntityKey(sc),
            (_, _) => Task.FromResult(ShadowCopyService.Unmount(sc)), null, blade).Completion;

    public Task RestoreFromShadowAsync(ShadowCopyItem? sc, BladeViewModel? blade)
    {
        if (sc is null) return Task.CompletedTask;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = Path.GetPathRoot(home) ?? "";
        var relative = home.Length > root.Length ? home.Substring(root.Length) : "";
        var path = InputDialog.Ask("Restore from a previous version",
            $"Path inside {(sc.Drive.Length > 0 ? sc.Drive : "the volume")} to restore, as it was on {Fmt.DateTime(sc.Created)}.\nLeave the drive letter off, for example Users\\{Environment.UserName}\\Documents. A single file works too.",
            relative, "Choose destination…");
        if (string.IsNullOrWhiteSpace(path)) return Task.CompletedTask;
        var destination = AskDestination("Where should the recovered copy go?", sc.Drive, "previous-version");
        if (destination is null) return Task.CompletedTask;
        return StartRecovery("Restore " + path + " from " + Fmt.DateTime(sc.Created), "Mounting the copy…", "", BladeFactory.EntityKey(sc),
            (progress, ct) => ShadowCopyService.RestoreAsync(sc, path, destination, progress, ct), destination, blade).Completion;
    }

    public Task CreateShadowCopyAsync(string volume, BladeViewModel? blade) =>
        StartRecovery("Create a shadow copy of " + volume, "Asking the Volume Shadow Copy Service…", "", "",
            (progress, ct) => ShadowCopyService.CreateAsync(volume, progress, ct), null, blade).Completion;

    public Task CreateRestorePointAsync(BladeViewModel? blade) =>
        StartRecovery("Create a restore point", "Asking Windows for a checkpoint…", "", "",
            (progress, ct) => ShadowCopyService.CheckpointAsync(progress, ct), null, blade).Completion;

    public Task EnableProtectionAsync(string volume, BladeViewModel? blade) =>
        StartRecovery("Enable System Protection for " + volume, "Turning it on…", "", "",
            (progress, ct) => ShadowCopyService.EnableProtectionAsync(volume, progress, ct), null, blade).Completion;

    public Task CheckVolumeAsync(string volume, BladeViewModel? blade) =>
        StartRecovery("chkdsk " + volume + " /scan", "Starting the read-only scan…", "", "",
            (progress, ct) => DiskHealthService.ScanAsync(volume, progress, ct), null, blade, refreshSection: false).Completion;

    // ---- Windows File Recovery
    public Task RunWinfrAsync(RecoveryToolItem tool, RecoveryMode mode, string volume, string fileSystem, BladeViewModel? blade)
    {
        string? filter = null;
        if (mode.Key.EndsWith("-filter"))
        {
            filter = InputDialog.Ask("winfr filter",
                mode.Key == "extensive-filter"
                    ? "Signature groups (" + string.Join(", ", RecoveryToolService.SignatureGroups) + "), or file patterns such as *.docx.\nSeparate several with commas."
                    : "Folder, file name or pattern to look for, for example \\Users\\" + Environment.UserName + "\\Documents\\ or *.docx.\nSeparate several with commas.",
                mode.Key == "extensive-filter" ? "JPEG,PNG,PDF" : "\\Users\\" + Environment.UserName + "\\Documents\\", "Choose destination…");
            if (string.IsNullOrWhiteSpace(filter)) return Task.CompletedTask;
        }
        var destination = AskDestination("Where should the recovered files go? (not " + volume + ")", volume, "winfr-" + volume.TrimEnd(':'));
        if (destination is null) return Task.CompletedTask;

        var check = RecoveryToolService.BuildWinfr(tool, mode, volume, destination, filter, fileSystem, out var problem);
        if (check is null)
        {
            MessageBox.Show(Application.Current?.MainWindow, problem, "Windows File Recovery", MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }
        return StartRecovery("winfr " + volume + " · " + mode.Label, "Starting winfr…", "", BladeFactory.EntityKey(tool),
            (progress, ct) => RecoveryToolService.RunWinfrAsync(tool, mode, volume, destination, filter, fileSystem, progress, ct), destination, blade).Completion;
    }

    public Task RunWinfrFromToolAsync(RecoveryToolItem tool, RecoveryMode mode, BladeViewModel? blade)
    {
        var volume = AskVolume("Windows File Recovery", "Which drive should be searched for deleted files?");
        if (volume is null) return Task.CompletedTask;
        return RunWinfrAsync(tool, mode, volume, DiskHealthService.FileSystem(volume), blade);
    }

    public Task InstallWinfrAsync(RecoveryToolItem tool, BladeViewModel? blade) =>
        StartRecovery("Install Windows File Recovery", "Asking winget…", "", BladeFactory.EntityKey(tool),
            (progress, ct) => RecoveryToolService.InstallWinfrAsync(tool, progress, ct), null, blade).Completion;

    // ---- PhotoRec, TestDisk and imaging
    public Task DownloadRecoveryToolAsync(RecoveryToolItem tool, BladeViewModel? blade) =>
        StartRecovery("Download " + tool.Name, "Connecting to " + tool.Vendor + "…", "", BladeFactory.EntityKey(tool),
            (progress, ct) => RecoveryToolService.DownloadAsync(tool, progress, ct), null, blade).Completion;

    public Task RunPhotoRecAsync(RecoveryToolItem tool, RecoveryMode mode, string target, string label, string sourceVolume, BladeViewModel? blade)
    {
        // A whole-disk carve must stay off every volume of that disk, not just off one drive letter.
        var disk = RecoveryToolService.PhysicalDriveIndex(target);
        var subfolder = "photorec-" + label.TrimEnd(':');
        var destination = disk is { } index
            ? AskDestinationOffDisk($"Where should the carved files go? (not on disk {index}: {string.Join(", ", RecoveryToolService.VolumesOnDisk(index))})", index, subfolder)
            : AskDestination("Where should the carved files go?" + (sourceVolume.Length > 0 ? " (not " + sourceVolume + ")" : ""), sourceVolume, subfolder);
        if (destination is null) return Task.CompletedTask;
        var check = RecoveryToolService.BuildPhotoRec(tool, mode, target, destination, out var problem);
        if (check is null)
        {
            MessageBox.Show(Application.Current?.MainWindow, problem, "PhotoRec", MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }
        return StartRecovery("PhotoRec " + label + " · " + mode.Label, tool.NeedsDownload ? "Downloading PhotoRec first…" : "Starting PhotoRec…", "",
            BladeFactory.EntityKey(tool), async (progress, ct) =>
            {
                if (tool.NeedsDownload)
                {
                    var dl = await RecoveryToolService.DownloadAsync(tool, progress, ct);
                    if (!dl.Ok) return dl;
                }
                return await RecoveryToolService.RunPhotoRecAsync(tool, mode, target, destination, progress, ct);
            }, destination, blade).Completion;
    }

    public Task RunPhotoRecFromToolAsync(RecoveryToolItem tool, RecoveryMode mode, BladeViewModel? blade)
    {
        var answer = AskVolume("PhotoRec", "Which drive should PhotoRec carve? Enter a drive letter, or 'disk 0' (any disk number) to read a whole physical disk.", allowDisk: true);
        if (answer is null) return Task.CompletedTask;
        var diskMatch = System.Text.RegularExpressions.Regex.Match(answer, @"^disk\s*(\d+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (diskMatch.Success)
        {
            var index = int.Parse(diskMatch.Groups[1].Value);
            return RunPhotoRecAsync(tool, mode, RecoveryToolService.DevicePath(index), "disk" + index, "", blade);
        }
        return RunPhotoRecAsync(tool, mode, RecoveryToolService.DevicePath(answer), answer.TrimEnd(':'), answer, blade);
    }

    public Task OpenTestDiskAsync(RecoveryToolItem tool, BladeViewModel? blade) =>
        StartRecovery("Open TestDisk", tool.NeedsDownload ? "Downloading TestDisk first…" : "Starting TestDisk…", "",
            BladeFactory.EntityKey(tool), async (progress, ct) =>
            {
                if (tool.NeedsDownload)
                {
                    var dl = await RecoveryToolService.DownloadAsync(tool, progress, ct);
                    if (!dl.Ok) return dl;
                }
                var r = RecoveryToolService.Launch(tool);
                return r.Ok
                    ? ActionResult.Success("TestDisk is open in its own window. Every partition-table change is a decision taken there; Device Advisor makes none of them.")
                    : r;
            }, null, blade).Completion;

    public Task CreateDiskImageAsync(DiskItem disk, BladeViewModel? blade)
    {
        var imager = RecoveryTool(RecoveryToolService.ImagerKey);
        var volumes = RecoveryToolService.VolumesOnDisk(disk.Index);
        var source = volumes.FirstOrDefault() ?? "";
        var folder = AskDestination($"Where should the image of disk {disk.Index} go? (not on disk {disk.Index})", source, "image-disk" + disk.Index);
        if (folder is null) return Task.CompletedTask;
        var file = Path.Combine(folder, $"disk{disk.Index}-{DateTime.Now:yyyyMMdd-HHmmss}.vhdx");
        var check = RecoveryToolService.BuildImage(imager, disk, file, out var problem);
        if (check is null)
        {
            MessageBox.Show(Application.Current?.MainWindow, problem, "Create a disk image", MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }
        return StartRecovery($"Image disk {disk.Index}", imager.NeedsDownload ? "Downloading Disk2vhd first…" : "Starting Disk2vhd…", "",
            BladeFactory.EntityKey(disk), async (progress, ct) =>
            {
                if (imager.NeedsDownload)
                {
                    var dl = await RecoveryToolService.DownloadAsync(imager, progress, ct);
                    if (!dl.Ok) return dl;
                }
                return await RecoveryToolService.CreateImageAsync(imager, disk, file, progress, ct);
            }, folder, blade).Completion;
    }

    public Task CreateDiskImageFromToolAsync(RecoveryToolItem tool, BladeViewModel? blade)
    {
        var disks = Profile?["storage"]?.Cards.Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows)
                        .Select(r => r.Tag).OfType<DiskItem>().Distinct().ToList() ?? new List<DiskItem>();
        if (disks.Count == 0)
        {
            MessageBox.Show(Application.Current?.MainWindow, "No physical disk was found in the current inventory. Refresh the Storage page and try again.", tool.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }
        var answer = InputDialog.Ask("Image a disk",
            "Which physical disk should be imaged?\n" + string.Join("\n", disks.Select(d => $"  {d.Index} — {d.Model} ({Fmt.Bytes(d.Size)}, volumes {string.Join(" ", RecoveryToolService.VolumesOnDisk(d.Index))})")),
            disks[0].Index.ToString(), "Choose destination…");
        if (answer is null || !int.TryParse(answer.Trim(), out var index)) return Task.CompletedTask;
        var disk = disks.FirstOrDefault(d => d.Index == index);
        if (disk is null)
        {
            MessageBox.Show(Application.Current?.MainWindow, "There is no disk " + index + " on this device.", tool.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }
        return CreateDiskImageAsync(disk, blade);
    }

    public Task SystemImageAsync(BladeViewModel? blade)
    {
        var systemDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
        var target = AskVolume("Windows system image", "Which drive should the system image be written to? It must not be " + systemDrive + ".");
        if (target is null) return Task.CompletedTask;
        if (string.Equals(target, systemDrive, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(Application.Current?.MainWindow, $"A system image cannot be written to {systemDrive}, the volume it is imaging. Choose another disk.", "Windows system image", MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }
        return StartRecovery("System image to " + target, "Starting wbadmin…", "", "",
            (progress, ct) => RecoveryToolService.SystemImageAsync(target, progress, ct), target + "\\WindowsImageBackup", blade, refreshSection: false).Completion;
    }

    /// <summary>Asks for a drive letter, listing what is on this device, and normalises the answer to "X:".</summary>
    private string? AskVolume(string title, string prompt, bool allowDisk = false)
    {
        var drives = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.IsReady)
                        drives.Add($"  {d.Name.TrimEnd('\\')} — {(d.VolumeLabel.Length > 0 ? d.VolumeLabel + ", " : "")}{d.DriveFormat}, {Fmt.Bytes((ulong)d.AvailableFreeSpace)} free of {Fmt.Bytes((ulong)d.TotalSize)}");
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        var answer = InputDialog.Ask(title, prompt + (drives.Count > 0 ? "\n\n" + string.Join("\n", drives) : ""),
            (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\'), "Continue…");
        if (string.IsNullOrWhiteSpace(answer)) return null;
        answer = answer.Trim().TrimEnd('\\');
        if (System.Text.RegularExpressions.Regex.IsMatch(answer, @"^disk\s*\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            if (allowDisk) return answer;
            MessageBox.Show(Application.Current?.MainWindow, "This action works on a volume, not a whole disk. Enter a drive letter.", title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        if (answer.Length == 1) answer += ":";
        if (!System.Text.RegularExpressions.Regex.IsMatch(answer, "^[A-Za-z]:$"))
        {
            MessageBox.Show(Application.Current?.MainWindow, "'" + answer + "' is not a drive letter.", title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        return answer.ToUpperInvariant();
    }

    // ------------------------------------------------------------------ network tools
    public Task NetworkToolAsync(string tool, string? defaultHost, BladeViewModel? blade)
    {
        var (title, prompt, glyph) = tool switch
        {
            "ping" => ("Ping", "Host name or IP address to ping (4 echo requests).", ""),
            "tracert" => ("Traceroute", "Host name or IP address to trace the route to (up to 20 hops).", ""),
            _ => ("DNS lookup", "Host name to resolve with the configured DNS servers.", "")
        };
        var host = Views.InputDialog.Ask(title, prompt, defaultHost ?? "", title);
        if (string.IsNullOrWhiteSpace(host)) return Task.CompletedTask;
        var task = StartTask($"{title} {host}", "Starting…", glyph, "network", blade?.EntityKey ?? "", (progress, ct) => tool switch
        {
            "ping" => NetworkTools.PingAsync(host, progress, ct),
            "tracert" => NetworkTools.TracerouteAsync(host, progress, ct),
            _ => NetworkTools.DnsLookupAsync(host, progress, ct)
        }, refreshSection: false, cancellable: true);
        blade?.AttachTask(task);
        return task.Completion;
    }

    // ------------------------------------------------------------------ scanners
    public Task DefenderScanAsync(int scanType, string? path = null)
    {
        var label = scanType switch { 1 => "Defender quick scan", 2 => "Defender full scan", _ => "Defender custom scan" };
        var task = StartTask(label, "Starting…", "\uE721", "scanners", "",
            (progress, ct) => ScannerService.DefenderScanAsync(scanType, path, progress, ct), refreshSection: true, cancellable: true);
        task.OpenAction = () => { NavigateTo("scanners"); return Task.CompletedTask; };
        task.OpenLabel = "View scanners";
        return task.Completion;
    }

    public Task DefenderCustomScanAsync()
    {
        var dialog = new OpenFolderDialog { Title = "Choose a folder for Microsoft Defender to scan", Multiselect = false };
        if (dialog.ShowDialog(Application.Current.MainWindow) != true) return Task.CompletedTask;
        return DefenderScanAsync(3, dialog.FolderName);
    }

    public Task DefenderUpdateAsync()
    {
        var task = StartTask("Defender definition update", "Contacting Microsoft…", "\uE895", "scanners", "",
            (progress, ct) => ScannerService.DefenderUpdateAsync(progress, ct), refreshSection: true, cancellable: true);
        return task.Completion;
    }

    public Task DefenderOfflineScanAsync()
    {
        var answer = MessageBox.Show(Application.Current.MainWindow,
            "Microsoft Defender Offline restarts the computer immediately and scans before Windows loads (about 15 minutes)." + "\n\n" + "Save your work first. Restart now?",
            "Defender Offline scan", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return Task.CompletedTask;
        var task = StartTask("Defender Offline scan", "Scheduling restart…", "\uE721", "scanners", "", (_, _) => ScannerService.DefenderOfflineScanAsync(), refreshSection: false);
        return task.Completion;
    }

    public Task RemoveThreatsAsync()
    {
        var task = StartTask("Remove active threats", "Asking Defender to remediate…", "\uE74D", "scanners", "", (_, _) => ScannerService.DefenderRemoveThreatsAsync(), refreshSection: true);
        return task.Completion;
    }

    public Task DownloadScannerAsync(ScannerItem item)
    {
        var task = StartTask("Download " + item.Name, "Connecting to " + item.Vendor + "…", "\uE896", "scanners", BladeFactory.EntityKey(item),
            (progress, ct) => ScannerService.DownloadAsync(item, progress, ct), refreshSection: true, cancellable: true);
        return task.Completion;
    }

    /// <summary>Extracts a scanner that ships as a self-extracting archive (Emsisoft Emergency Kit).</summary>
    public Task ExtractScannerAsync(ScannerItem item)
    {
        var task = StartTask("Extract " + item.Name, "Unpacking…", "", "scanners", BladeFactory.EntityKey(item),
            (progress, ct) => ScannerService.ExtractAsync(item, progress, ct), refreshSection: true, cancellable: true);
        return task.Completion;
    }

    /// <summary>Downloads the scanner if needed, prompts for a folder when the mode needs one, then runs it as a cancellable task.</summary>
    public Task RunScannerAsync(ScannerItem item, ScanMode mode)
    {
        if (mode.UnavailableReason is { } blocked)
        {
            MessageBox.Show(Application.Current.MainWindow, blocked, item.Name + " · " + mode.Label, MessageBoxButton.OK, MessageBoxImage.Information);
            return Task.CompletedTask;
        }
        string? chosen = null;
        if (mode.NeedsFolder)
        {
            var dialog = new OpenFolderDialog { Title = "Choose a folder to scan with " + item.Name, Multiselect = false };
            if (dialog.ShowDialog(Application.Current.MainWindow) != true) return Task.CompletedTask;
            chosen = dialog.FolderName;
        }
        var task = StartTask(item.Name + " · " + mode.Label, item.NeedsDownload ? "Downloading first…" : "Starting…", "\uE721", "scanners", BladeFactory.EntityKey(item),
            async (progress, ct) =>
            {
                if (item.NeedsDownload)
                {
                    var dl = await ScannerService.DownloadAsync(item, progress, ct);
                    if (!dl.Ok) return dl;
                }
                return await ScannerService.RunScanAsync(item, mode, chosen, progress, ct);
            }, refreshSection: true, cancellable: true);
        task.OpenAction = () => { NavigateTo("scanners"); OpenEntity("scanners", BladeFactory.EntityKey(item)); return Task.CompletedTask; };
        task.OpenLabel = "View scanner";
        return task.Completion;
    }

    public void NavigateTo(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        var item = NavItems.FirstOrDefault(n => n.Key == key && !n.IsHeader);
        if (item is not null) SelectedNav = item;
    }

    /// <summary>Re-collects one section after a management action and refreshes the page (and blade) showing it.</summary>
    public async Task RefreshSectionAsync(string key, bool keepBlade)
    {
        if (Profile is null) return;
        var section = await ProfileCollector.RecollectAsync(Profile, key);
        if (section is null) return;
        var old = Blade;
        RefreshNavBadges();

        if (CurrentPage?.Key == key)
            CurrentPage = CreatePage(section);
        else if (CurrentPage is OverviewPageViewModel)
            CurrentPage = new OverviewPageViewModel(Profile, NavigateCommand);

        if (!keepBlade || old is null || old.SectionKey != key || !ReferenceEquals(old, Blade)) return;
        if (old.EntityKey.Length == 0) return; // progress-only blade (e.g. "Install all"); keep as is
        var located = FindRow(section, old.EntityKey);
        if (located is null)
        {
            old.SetMessage((old.Message ?? "") + (old.Message is null ? "" : " ") + "This item is no longer listed.", old.MessageStatus == RowStatus.Critical ? RowStatus.Critical : RowStatus.Good);
            foreach (var a in old.AllActions.Where(a => a.IsDestructive || a.IsPrimary)) a.IsEnabled = false;
            return;
        }
        var fresh = BladeFactory.FromRow(this, section, located.Value.card, located.Value.row);
        fresh.Message = old.Message;
        fresh.MessageStatus = old.MessageStatus;
        Blade = fresh;
        AttachTasksToBlade(fresh);
    }

    private static (InfoCard card, TableRow row)? FindRow(ReportSection section, string entityKey)
    {
        foreach (var card in section.Cards)
        {
            if (card.Table is null) continue;
            foreach (var row in card.Table.Rows)
                if (BladeFactory.EntityKey(row.Tag) == entityKey) return (card, row);
        }
        return null;
    }

    // ------------------------------------------------------------------ blade
    public void OpenRow(RowActivation activation)
    {
        if (Profile is null || CurrentPage is null) return;
        var section = Profile[CurrentPage.Key];
        if (section is null) return;
        var blade = BladeFactory.FromRow(this, section, activation.Card, activation.Row);
        Blade = blade;
        AttachTasksToBlade(blade);
    }

    public void OpenEntity(string sectionKey, string entityKey)
    {
        var section = Profile?[sectionKey];
        if (section is null) return;
        var located = FindRow(section, entityKey);
        if (located is null) return;
        var blade = BladeFactory.FromRow(this, section, located.Value.card, located.Value.row);
        Blade = blade;
        AttachTasksToBlade(blade);
    }

    public void OpenCardRow(InfoRow row)
    {
        if (Profile is null) return;
        foreach (var section in Profile.Sections)
        foreach (var card in section.Cards)
            if (card.Rows.Contains(row))
            {
                Blade = BladeFactory.FromCardRow(this, section, card, row);
                return;
            }
    }

    public void ShowBlade(BladeViewModel blade) => Blade = blade;

    /// <summary>Closes the blade. A task it was mirroring keeps running and becomes visible in the activity panel.</summary>
    public void CloseBlade()
    {
        if (Blade is null) return;
        var wasRunning = Blade.ActiveTask is { IsRunning: true };
        Blade = null;
        if (wasRunning) IsTaskPanelOpen = true;
    }

    private void RestartElevated()
    {
        Log.Info("app", "Restart as administrator requested");
        var r = ManagementService.RestartElevated();
        if (r.Ok)
        {
            Log.Info("app", "The elevated instance was started; this one is closing");
            Application.Current.Shutdown();
        }
        else
        {
            Log.Warn("app", "Restart as administrator failed: " + r.Message);
            StatusIsError = true;
            StatusMessage = "Could not restart as administrator: " + r.Message;
        }
    }

    // ------------------------------------------------------------------ Windows Update
    public Task CheckForUpdatesAsync()
    {
        if (UpdateState.IsChecking) return Task.CompletedTask;
        UpdateState.IsChecking = true;
        UpdateState.Error = null;
        UpdateState.Progress = "Connecting to Windows Update…";
        (CurrentPage as UpdatesPageViewModel)?.ApplyState();

        var task = StartTask("Checking for updates", "Connecting to Windows Update…", "", "updates", "", async (progress, _) =>
        {
            var relay = new Progress<string>(msg =>
            {
                UpdateState.Progress = msg;
                progress.Report(msg);
                (CurrentPage as UpdatesPageViewModel)?.ApplyState();
            });
            try
            {
                var items = await WindowsUpdateService.SearchAsync(relay, CancellationToken.None);
                UpdateState.Items = items;
                UpdateState.CheckedAt = DateTime.Now;
                return ActionResult.Success(items.Count == 0 ? "This device is up to date." : items.Count == 1 ? "1 update is available." : $"{items.Count} updates are available.");
            }
            catch (Exception ex)
            {
                UpdateState.Error = ex is System.Runtime.InteropServices.COMException com ? WindowsUpdateService.Hresult(com.HResult) : ex.Message;
                return ActionResult.Failure(UpdateState.Error);
            }
            finally
            {
                UpdateState.IsChecking = false;
            }
        }, refreshSection: false, afterCompletion: () =>
        {
            (CurrentPage as UpdatesPageViewModel)?.ApplyState();
            // Keep the profile's section in sync so a PDF export includes the live result.
            if (Profile?["updates"] is { } section && UpdateState.CheckedAt is not null && UpdateState.Error is null)
            {
                var card = Services.Collectors.UpdatesCollector.BuildAvailableCard(UpdateState.Items, UpdateState.CheckedAt.Value);
                var idx = section.Cards.FindIndex(c => c.Title == Services.Collectors.UpdatesCollector.AvailableCardTitle);
                if (idx >= 0) section.Cards[idx] = card;
                ProfileCollector.BuildFindings(Profile);
                RefreshNavBadges();
            }
            return Task.CompletedTask;
        });
        task.OpenAction = () => { NavigateTo("updates"); return Task.CompletedTask; };
        task.OpenLabel = "View updates";
        return task.Completion;
    }

    /// <summary>Downloads and installs the given updates as a background task, mirrored in the given blade while it stays open.</summary>
    public Task InstallUpdatesAsync(IReadOnlyList<UpdateItem> items, BladeViewModel? blade)
    {
        if (items.Count == 0) return Task.CompletedTask;
        var title = items.Count == 1 ? "Installing " + (items[0].Kb.Length > 0 ? items[0].Kb : "update") : $"Installing {items.Count} updates";
        var entityKey = items.Count == 1 ? BladeFactory.EntityKey(items[0]) : "";

        var task = StartTask(title, "Preparing…", "", "updates", entityKey, async (progress, _) =>
        {
            var outcome = await WindowsUpdateService.InstallAsync(items, progress, CancellationToken.None);
            var lines = outcome.Results.Select(r => "• " + r.Title + ": " + r.Result);
            var message = outcome.Summary + (outcome.Results.Count > 1 ? "\n" + string.Join("\n", lines) : "");
            return new ActionResult(outcome.Succeeded, message);
        }, refreshSection: true, afterCompletion: CheckForUpdatesAsync);
        task.OpenAction = () => { NavigateTo("updates"); return Task.CompletedTask; };
        task.OpenLabel = "View updates";

        if (blade is not null)
        {
            blade.AttachTask(task);
        }
        else if (items.Count > 1)
        {
            var progressBlade = new BladeViewModel(this, "updates", title)
            {
                Subtitle = "Windows Update",
                Glyph = "",
                Breadcrumb = "Windows Update  ›  Available updates"
            };
            var list = progressBlade.AddSection("Updates being installed");
            foreach (var u in items) list.Add(u.Title, Fmt.Join(u.Kb, u.SizeBytes > 0 ? "· " + Fmt.Bytes((ulong)u.SizeBytes) : ""));
            progressBlade.AddSection("Tip").Text = "You can close this panel and keep using Device Advisor. Progress continues in the activity panel on the right.";
            progressBlade.AttachTask(task);
            Blade = progressBlade;
        }
        return task.Completion;
    }

    // ------------------------------------------------------------------ export
    private Task ExportPdfAsync()
    {
        if (Profile is null) return Task.CompletedTask;
        var owner = Application.Current.MainWindow;

        var dialog = new ExportDialog(Profile.Sections) { Owner = owner };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        var keys = dialog.SelectedKeys;
        if (keys.Count == 0) return Task.CompletedTask;
        var format = dialog.SelectedFormat;
        var ext = ReportExport.Extension(format);

        var save = new SaveFileDialog
        {
            Title = "Export device audit report",
            Filter = format switch
            {
                ReportFormat.Html => "Web page (*.html)|*.html",
                ReportFormat.Json => "JSON data (*.json)|*.json",
                _ => "PDF document (*.pdf)|*.pdf"
            },
            DefaultExt = ext,
            AddExtension = true,
            FileName = $"DeviceAdvisor-{Sanitize(Profile.ComputerName)}-{Profile.GeneratedAt:yyyyMMdd-HHmm}{ext}",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (save.ShowDialog(owner) != true) return Task.CompletedTask;

        var profile = Profile;
        // The format chosen in the dialog wins over whatever extension was typed.
        var path = ReportExport.FormatFor(save.FileName) == format ? save.FileName : save.FileName + ext;
        var name = ReportExport.Name(format);
        StatusMessage = null;
        TaskItem? exportTask = null;
        var task = StartTask($"Exporting {name} report", $"Writing {keys.Count} section(s)…", "", "", "", async (progress, _) =>
        {
            await Task.Run(() => ReportExport.Write(profile, path, keys));
            return ActionResult.Success("Saved to " + path);
        }, refreshSection: false, afterCompletion: () =>
        {
            if (exportTask is { Status: RowStatus.Good })
            {
                LastExportPath = path;
                StatusIsError = false;
                StatusMessage = "Report exported to " + path;
                if (dialog.OpenAfterExport) OpenPath(path);
            }
            return Task.CompletedTask;
        });
        exportTask = task;
        task.OpenAction = () => { OpenPath(path); return Task.CompletedTask; };
        task.OpenLabel = "Open " + name;
        return Task.CompletedTask;
    }

    private static string Sanitize(string s) => string.Concat(s.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));

    private static void OpenPath(string? path)
    {
        if (path is null || !File.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private static void RevealInExplorer(string? path)
    {
        if (path is null || !File.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
        }
        catch
        {
        }
    }
}
