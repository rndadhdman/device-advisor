using System.Collections.ObjectModel;
using System.Windows.Input;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;

namespace DeviceAdvisor.ViewModels.Apps;

/// <summary>One entry in the target bar: a checkbox (a drive, a profile) or a free-text box (a folder, a mask).</summary>
public sealed class AppTarget : ObservableObject
{
    private bool _isChecked;
    private string _text = "";

    public AppTarget(string key, string label, bool isChecked, string? detail = null)
    {
        Key = key;
        Label = label;
        _isChecked = isChecked;
        Detail = detail ?? "";
    }

    public string Key { get; }
    public string Label { get; }
    public string Detail { get; }
    public bool HasDetail => Detail.Length > 0;
    public bool IsText { get; init; }
    public bool IsCheck => !IsText;

    /// <summary>Set for targets the user added by hand (a folder), which can be taken off the list again.</summary>
    public Action<AppTarget>? Remove { get; set; }

    public bool CanRemove => Remove is not null;

    public System.Windows.Input.ICommand RemoveCommand => _removeCommand ??= new RelayCommand(() => Remove?.Invoke(this));

    private System.Windows.Input.ICommand? _removeCommand;

    /// <summary>A reason the target cannot be used, shown under its label (a drive that needs administrator rights).</summary>
    public string Note
    {
        get => _note;
        set
        {
            if (Set(ref _note, value)) OnPropertyChanged(nameof(HasNote));
        }
    }

    private string _note = "";

    public bool HasNote => Note.Length > 0;

    /// <summary>Raised so the page can save the selection and update its status chip.</summary>
    public Action? Changed { get; set; }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (Set(ref _isChecked, value)) Changed?.Invoke();
        }
    }

    public string Text
    {
        get => _text;
        set
        {
            if (Set(ref _text, value)) Changed?.Invoke();
        }
    }
}

/// <summary>A quick filter above an app's results: a type bucket, a keep rule, a mode. Toggled or chosen.</summary>
public sealed class AppChip : ObservableObject
{
    private bool _isActive;
    private string _count = "";

    public AppChip(string key, string label, Action<AppChip> clicked)
    {
        Key = key;
        Label = label;
        Command = new RelayCommand(() => clicked(this));
    }

    public string Key { get; }
    public string Label { get; }
    public ICommand Command { get; }

    public bool IsActive
    {
        get => _isActive;
        set => Set(ref _isActive, value);
    }

    /// <summary>How many rows this chip would show, shown beside its label.</summary>
    public string Count
    {
        get => _count;
        set
        {
            if (Set(ref _count, value)) OnPropertyChanged(nameof(HasCount));
        }
    }

    public bool HasCount => Count.Length > 0;
}

public enum AppSettingKind
{
    Bool,
    Text,
    Choice
}

/// <summary>One control in an app's settings drawer, persisted to apps.json under the app's key.</summary>
public sealed class AppSetting : ObservableObject
{
    private bool _boolValue;
    private string _textValue = "";
    private string _choice = "";

    public AppSetting(string key, string label, string description, AppSettingKind kind)
    {
        Key = key;
        Label = label;
        Description = description;
        Kind = kind;
    }

    public string Key { get; }
    public string Label { get; }
    public string Description { get; }
    public AppSettingKind Kind { get; }
    public List<string> Options { get; init; } = new();
    public string Placeholder { get; init; } = "";
    public bool IsBool => Kind == AppSettingKind.Bool;
    public bool IsText => Kind == AppSettingKind.Text;
    public bool IsChoice => Kind == AppSettingKind.Choice;
    public bool HasDescription => Description.Length > 0;
    public Action? Changed { get; set; }

    public bool BoolValue
    {
        get => _boolValue;
        set
        {
            if (Set(ref _boolValue, value)) Changed?.Invoke();
        }
    }

    public string TextValue
    {
        get => _textValue;
        set
        {
            if (Set(ref _textValue, value)) Changed?.Invoke();
        }
    }

    public string Choice
    {
        get => _choice;
        set
        {
            if (Set(ref _choice, value)) Changed?.Invoke();
        }
    }

    /// <summary>The lines of a multi-line text setting (exclusions, masks, cookie domains).</summary>
    public IEnumerable<string> Lines =>
        TextValue.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>One tab of an app workspace, with its own results table and its own quick actions.</summary>
public sealed class AppTab : ObservableObject
{
    private bool _isSelected;
    private string _note = "";
    private string _emptyText = "Run a scan to see what is here.";

    public AppTab(string key, string title, string description, SelectableTableData table)
    {
        Key = key;
        Title = title;
        Description = description;
        Table = table;
    }

    public string Key { get; }
    public string Title { get; }
    public string Description { get; }
    public SelectableTableData Table { get; }
    public ObservableCollection<BladeAction> Tools { get; } = new();
    public bool HasTools => Tools.Count > 0;

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    public string Note
    {
        get => _note;
        set
        {
            if (Set(ref _note, value)) OnPropertyChanged(nameof(HasNote));
        }
    }

    public bool HasNote => Note.Length > 0;

    /// <summary>Shown instead of the grid before the first scan.</summary>
    public string EmptyText
    {
        get => _emptyText;
        set
        {
            if (Set(ref _emptyText, value)) OnPropertyChanged(nameof(IsEmpty));
        }
    }

    public bool IsEmpty => Table.Rows.Count == 0;

    public void NotifyEmpty() => OnPropertyChanged(nameof(IsEmpty));
}

/// <summary>
/// The shell every native app page shares: header chip, target bar, one primary Scan/Run command that runs as a
/// <see cref="TaskItem"/> in the Activity panel, tabbed results, a summary strip, an action bar, and a settings
/// drawer persisted to <c>%LocalAppData%\DeviceAdvisor\apps.json</c>.
/// </summary>
public abstract class AppPageViewModel : PageViewModel
{
    private string _statusChip = "";
    private RowStatus _statusKind = RowStatus.Info;
    private bool _isRunning;
    private string _runDetail = "";
    private string _summaryText = "";
    private string _summaryDetail = "";
    private string _warning = "";
    private bool _isSettingsOpen;
    private AppTab? _selectedTab;
    private TaskItem? _task;

    protected AppPageViewModel(MainViewModel owner, string key, string title, string description, string glyph)
    {
        Owner = owner;
        Key = key;
        Title = title;
        Description = description;
        Glyph = glyph;
        PrimaryCommand = new AsyncRelayCommand(RunPrimaryAsync, () => !IsRunning);
        CancelCommand = new RelayCommand(() => _task?.Cancel(), () => _task is { CanCancel: true });
        ToggleSettingsCommand = new RelayCommand(() => IsSettingsOpen = !IsSettingsOpen);
        CloseSettingsCommand = new RelayCommand(() =>
        {
            PersistSettings();
            IsSettingsOpen = false;
        });
        SelectTabCommand = new RelayCommand(p =>
        {
            if (p is AppTab tab) SelectTab(tab);
        });
        OpenRowCommand = new RelayCommand(p =>
        {
            if (p is SelectableRow row && row.Tag is not null) OpenRow(row);
        });
    }

    public MainViewModel Owner { get; }
    public sealed override string Key { get; }
    public sealed override string Title { get; }
    public sealed override string Description { get; }
    public sealed override string Glyph { get; }
    public override bool ShowSearch => true;

    /// <summary>The app key used for settings, backups and the action log.</summary>
    public string AppKey => Key;

    // ---- header ------------------------------------------------------------
    public string StatusChip
    {
        get => _statusChip;
        protected set
        {
            if (Set(ref _statusChip, value)) OnPropertyChanged(nameof(HasStatusChip));
        }
    }

    public bool HasStatusChip => StatusChip.Length > 0;

    public RowStatus StatusKind
    {
        get => _statusKind;
        protected set => Set(ref _statusKind, value);
    }

    // ---- target bar --------------------------------------------------------
    public ObservableCollection<AppTarget> Targets { get; } = new();
    public bool HasTargets => Targets.Count > 0 || TargetActions.Count > 0;
    public string TargetLabel { get; protected set; } = "";

    /// <summary>Buttons alongside the targets: "Add folder…", the quick adds, "Rebuild index".</summary>
    public ObservableCollection<BladeAction> TargetActions { get; } = new();

    public bool HasTargetActions => TargetActions.Count > 0;

    private bool _targetsCollapsed;

    /// <summary>
    /// The target bar folds to a single line once it has done its job, so a results-led app (Quick Search) is not
    /// pushed below the fold by a list of drives that will not change again.
    /// </summary>
    public bool TargetsCollapsed
    {
        get => _targetsCollapsed;
        set
        {
            if (Set(ref _targetsCollapsed, value)) OnPropertyChanged(nameof(TargetsExpanded));
        }
    }

    public bool TargetsExpanded => !_targetsCollapsed;

    private string _targetSummary = "";

    /// <summary>What the target bar says about itself while it is folded away.</summary>
    public string TargetSummary
    {
        get => _targetSummary;
        protected set => Set(ref _targetSummary, value);
    }

    public ICommand ToggleTargetsCommand => _toggleTargets ??= new RelayCommand(() => TargetsCollapsed = !TargetsCollapsed);

    private ICommand? _toggleTargets;

    // ---- search box in the app header --------------------------------------
    private string _searchBoxText = "";

    /// <summary>Apps that search as you type (Quick Search) show a large box of their own above the results.</summary>
    public bool HasSearchBox { get; protected set; }

    public string SearchPlaceholder { get; protected set; } = "";

    public string SearchBoxText
    {
        get => _searchBoxText;
        set
        {
            if (Set(ref _searchBoxText, value)) OnSearchTextChanged(value);
        }
    }

    protected virtual void OnSearchTextChanged(string text)
    {
    }

    private string _searchHint = "";

    /// <summary>One line under the search box: the timing, the syntax error, the result count.</summary>
    public string SearchHint
    {
        get => _searchHint;
        protected set
        {
            if (Set(ref _searchHint, value)) OnPropertyChanged(nameof(HasSearchHint));
        }
    }

    public bool HasSearchHint => SearchHint.Length > 0;

    private RowStatus _searchHintKind = RowStatus.Info;

    public RowStatus SearchHintKind
    {
        get => _searchHintKind;
        protected set => Set(ref _searchHintKind, value);
    }

    // ---- quick filter chips -------------------------------------------------
    public ObservableCollection<AppChip> Chips { get; } = new();
    public bool HasChips => Chips.Count > 0;

    // ---- primary command ---------------------------------------------------
    public string PrimaryLabel { get; protected set; } = "Scan";
    public string PrimaryGlyph { get; protected set; } = "";
    public ICommand PrimaryCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand ToggleSettingsCommand { get; }
    public ICommand CloseSettingsCommand { get; }
    public ICommand SelectTabCommand { get; }
    public ICommand OpenRowCommand { get; }
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (Set(ref _isRunning, value)) RelayCommand.Refresh();
        }
    }

    public string RunDetail
    {
        get => _runDetail;
        private set => Set(ref _runDetail, value);
    }

    // ---- tabs and results ---------------------------------------------------
    public ObservableCollection<AppTab> Tabs { get; } = new();
    public bool HasTabs => Tabs.Count > 1;

    public AppTab? SelectedTab
    {
        get => _selectedTab;
        private set
        {
            if (Set(ref _selectedTab, value)) OnPropertyChanged(nameof(HasSelectedTab));
        }
    }

    public bool HasSelectedTab => SelectedTab is not null;

    protected void SelectTab(AppTab tab)
    {
        if (!ReferenceEquals(SelectedTab, tab)) Log.Debug(Key, "Tab: " + tab.Title);
        foreach (var t in Tabs) t.IsSelected = ReferenceEquals(t, tab);
        SelectedTab = tab;
        OnTabChanged(tab);
        UpdateSummary();
    }

    protected virtual void OnTabChanged(AppTab tab)
    {
    }

    protected AppTab AddTab(AppTab tab)
    {
        tab.Table.SelectionChanged += (_, _) => UpdateSummary();
        Tabs.Add(tab);
        if (Tabs.Count == 1) SelectTab(tab);
        OnPropertyChanged(nameof(HasTabs));
        return tab;
    }

    // ---- summary strip and action bar --------------------------------------
    public string SummaryText
    {
        get => _summaryText;
        protected set => Set(ref _summaryText, value);
    }

    public string SummaryDetail
    {
        get => _summaryDetail;
        protected set => Set(ref _summaryDetail, value);
    }

    /// <summary>Shown in amber under the summary when the selection needs a second look.</summary>
    public string Warning
    {
        get => _warning;
        protected set
        {
            if (Set(ref _warning, value)) OnPropertyChanged(nameof(HasWarning));
        }
    }

    public bool HasWarning => Warning.Length > 0;

    public ObservableCollection<BladeAction> Actions { get; } = new();
    public bool HasActions => Actions.Count > 0;

    protected virtual void UpdateSummary()
    {
        var table = SelectedTab?.Table;
        if (table is null) return;
        SummaryText = table.SelectedCount == 0
            ? "Nothing selected"
            : $"{table.SelectedCount:N0} of {table.ItemCount:N0} selected · {Fmt.Bytes(table.SelectedBytes)}";
        SummaryDetail = $"{table.ItemCount:N0} item(s) listed · {Fmt.Bytes(table.TotalBytes)} in total";
    }

    // ---- settings drawer ----------------------------------------------------
    public ObservableCollection<AppSetting> Settings { get; } = new();

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        set
        {
            if (Set(ref _isSettingsOpen, value)) Log.Debug(Key, "Settings " + (value ? "opened" : "closed"));
        }
    }

    protected AppSetting AddSetting(AppSetting setting)
    {
        setting.Changed = PersistSettings;
        Settings.Add(setting);
        return setting;
    }

    /// <summary>Writes the drawer's values back to apps.json. Called whenever a setting changes and on close.</summary>
    protected abstract void PersistSettings();

    // ---- running work -------------------------------------------------------
    /// <summary>The app's primary verb. Implementations call <see cref="Run"/>.</summary>
    protected abstract Task RunPrimaryAsync();

    /// <summary>
    /// Starts work as a background <see cref="TaskItem"/> so it lands in the Activity panel with progress and cancel,
    /// and on the blade that started it, when there is one.
    /// </summary>
    protected Task Run(string title, string detail, Func<IProgress<string>, CancellationToken, Task<ActionResult>> work, Func<Task>? after = null,
        BladeViewModel? blade = null)
    {
        if (IsRunning) return Task.CompletedTask;
        IsRunning = true;
        RunDetail = detail;
        var task = Owner.StartTask(title, detail, Glyph, "", "app|" + Key, async (progress, ct) =>
        {
            var relay = new Progress<string>(m =>
            {
                RunDetail = m;
                progress.Report(m);
            });
            try
            {
                return await work(relay, ct);
            }
            finally
            {
                IsRunning = false;
            }
        }, refreshSection: false, afterCompletion: async () =>
        {
            IsRunning = false;
            if (after is not null) await after();
            UpdateSummary();
        }, cancellable: true);
        _task = task;
        task.OpenAction = () =>
        {
            Owner.NavigateTo(Key);
            return Task.CompletedTask;
        };
        task.OpenLabel = "Open " + Title;
        blade?.AttachTask(task);
        return task.Completion;
    }

    /// <summary>
    /// Writes the user's answer to a destructive confirmation to the log, one line at the moment they answer
    /// ("Clean confirmed: 3 rule(s), 1.2 GB"), and passes the answer through.
    /// </summary>
    protected bool Answered(bool yes, string verb, string what)
    {
        Log.Info(Key, verb + (yes ? " confirmed: " : " declined: ") + what);
        return yes;
    }

    /// <summary>Double-click on a results row: build and show the blade for whatever the row carries.</summary>
    protected virtual void OpenRow(SelectableRow row)
    {
        var blade = BladeFactory.FromAppRow(Owner, this, row);
        if (blade is not null) Owner.ShowBlade(blade);
    }
}
