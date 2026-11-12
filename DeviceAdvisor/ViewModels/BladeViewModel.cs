using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;

namespace DeviceAdvisor.ViewModels;

/// <summary>Parameter passed when a table row is activated (double-click, or single click on select-to-open tables).</summary>
public sealed record RowActivation(InfoCard? Card, TableRow Row);

public sealed class BladeSection
{
    public BladeSection(string? title = null)
    {
        Title = title;
    }

    public string? Title { get; }
    public List<InfoRow> Rows { get; } = new();
    public string? Text { get; set; }
    public bool HasTitle => !string.IsNullOrEmpty(Title);
    public bool HasRows => Rows.Count > 0;
    public bool HasText => !string.IsNullOrWhiteSpace(Text);

    /// <summary>A heading with nothing under it (every row was empty on this device) is not drawn.</summary>
    public bool HasContent => HasRows || HasText;

    public BladeSection Add(string label, string? value, RowStatus status = RowStatus.None)
    {
        if (!string.IsNullOrWhiteSpace(value)) Rows.Add(new InfoRow(label, value, status));
        return this;
    }

    public BladeSection AddAlways(string label, string? value, RowStatus status = RowStatus.None)
    {
        Rows.Add(new InfoRow(label, value, status));
        return this;
    }
}

public sealed class BladeAction : ObservableObject
{
    private bool _isEnabled = true;

    public BladeAction(string label, string glyph, Func<Task> execute, bool isPrimary = false, bool isDestructive = false, string? confirm = null, string? disabledReason = null)
    {
        Label = label;
        Glyph = glyph;
        Execute = execute;
        IsPrimary = isPrimary;
        IsDestructive = isDestructive;
        Confirm = confirm;
        DisabledReason = disabledReason;
        if (disabledReason is not null) _isEnabled = false;
        Command = new AsyncRelayCommand(RunAsync, () => IsEnabled);
    }

    public string Label { get; }
    public string Glyph { get; }
    public Func<Task> Execute { get; }
    public bool IsPrimary { get; }
    public bool IsDestructive { get; }
    public string? Confirm { get; }
    public string? DisabledReason { get; }
    public string ToolTip => DisabledReason ?? Label;
    public ICommand Command { get; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set => Set(ref _isEnabled, value);
    }

    private async Task RunAsync()
    {
        var where = Where();
        if (Confirm is not null)
        {
            var answer = MessageBox.Show(Application.Current.MainWindow, Confirm, Label, MessageBoxButton.YesNo,
                IsDestructive ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                Log.Info("action", Label + ": declined" + where);
                return;
            }
        }
        Log.Info("action", Label + (Confirm is not null ? ": confirmed" : "") + where);
        try
        {
            await Execute();
        }
        catch (Exception ex)
        {
            // Rethrown so the behaviour is unchanged; the dispatcher's handler logs the stack (FATAL), so only the message here.
            Log.Error("action", Label + " failed" + where + ": " + ex.Message);
            throw;
        }
    }

    /// <summary>Which blade or app page the button sits on, when that is cheap to find out; best effort, never throws.</summary>
    private string Where()
    {
        try
        {
            if (Application.Current?.MainWindow?.DataContext is not MainViewModel vm) return "";
            if (vm.Blade is { } blade && blade.AllActions.Contains(this))
                return " · blade " + blade.Title + (blade.EntityKey.Length > 0 ? " [" + blade.EntityKey + "]" : "");
            if (vm.CurrentPage is Apps.AppPageViewModel page &&
                (page.Actions.Contains(this) || page.TargetActions.Contains(this) || page.Tabs.Any(t => t.Tools.Contains(this))))
                return " · " + page.Title;
        }
        catch
        {
        }
        return "";
    }
}

public sealed class BladeChoice : ObservableObject
{
    private string _selected;

    public BladeChoice(string label, IEnumerable<string> options, string selected, Func<string, Task> apply, string applyLabel = "Apply")
    {
        Label = label;
        Options = options.ToList();
        _selected = selected;
        ApplyLabel = applyLabel;
        ApplyCommand = new AsyncRelayCommand(() => apply(Selected));
    }

    public string Label { get; }
    public List<string> Options { get; }
    public string ApplyLabel { get; }
    public ICommand ApplyCommand { get; }

    public string Selected
    {
        get => _selected;
        set => Set(ref _selected, value);
    }
}

/// <summary>
/// One collapsible topic inside a blade: its own detail sections, choices and action buttons.
/// Blades that do not opt in keep using the flat <see cref="BladeViewModel.Sections"/> collections.
/// </summary>
public sealed class BladeGroup : ObservableObject
{
    private bool _isExpanded;
    private string? _summary;

    internal BladeGroup(string title, string glyph, string stateKey)
    {
        Title = title;
        Glyph = glyph;
        StateKey = stateKey;
        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        ExpandCommand = new RelayCommand(() => IsExpanded = true);
    }

    public string Title { get; }
    public string Glyph { get; }
    internal string StateKey { get; }

    /// <summary>One line shown in the header, so a collapsed group still says what is inside it.</summary>
    public string? Summary
    {
        get => _summary;
        set
        {
            if (Set(ref _summary, value)) OnPropertyChanged(nameof(HasSummary));
        }
    }

    public RowStatus Status { get; set; } = RowStatus.None;
    public bool HasStatus => Status != RowStatus.None;
    public bool HasGlyph => Glyph.Length > 0;
    public bool HasSummary => !string.IsNullOrWhiteSpace(Summary);

    public ObservableCollection<BladeSection> Sections { get; } = new();
    public ObservableCollection<BladeChoice> Choices { get; } = new();
    public ObservableCollection<BladeAction> Actions { get; } = new();
    public bool HasActions => Actions.Count > 0;
    public bool HasChoices => Choices.Count > 0;

    /// <summary>A group whose content turned out not to apply on this device is not shown at all.</summary>
    public bool HasContent => Actions.Count > 0 || Choices.Count > 0 || Sections.Any(s => s.HasContent);

    public ICommand ToggleCommand { get; }
    public ICommand ExpandCommand { get; }
    public string Chevron => IsExpanded ? "\uE70E" : "\uE70D";

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!Set(ref _isExpanded, value)) return;
            OnPropertyChanged(nameof(Chevron));
            BladeViewModel.RememberGroup(StateKey, value);
        }
    }

    /// <summary>Opens or closes the group without recording it as the user's choice (builder default).</summary>
    public void PreferExpanded(bool expanded)
    {
        if (BladeViewModel.WasRemembered(StateKey) || _isExpanded == expanded) return;
        _isExpanded = expanded;
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(Chevron));
    }

    internal void InitExpanded(bool expanded) => _isExpanded = expanded;
}

/// <summary>The right-hand management blade: details, choices and actions for one entity.</summary>
public sealed class BladeViewModel : ObservableObject
{
    private bool _isBusy;
    private string _busyText = "";
    private string? _message;
    private RowStatus _messageStatus = RowStatus.Info;
    private TaskItem? _task;

    public BladeViewModel(MainViewModel owner, string sectionKey, string title)
    {
        Owner = owner;
        SectionKey = sectionKey;
        Title = title;
    }

    public MainViewModel Owner { get; }
    public string SectionKey { get; }
    public string Title { get; }
    public string Subtitle { get; set; } = "";
    public string Glyph { get; set; } = "";
    public string Breadcrumb { get; set; } = "";
    public RowStatus Status { get; set; } = RowStatus.None;
    public string? StatusText { get; set; }
    public bool HasStatus => Status != RowStatus.None && !string.IsNullOrEmpty(StatusText);

    /// <summary>Identity used to find the same entity again after the section is re-collected.</summary>
    public string EntityKey { get; set; } = "";

    public object? Entity { get; set; }

    // ---- preview -----------------------------------------------------------
    /// <summary>A thumbnail for blades whose subject is a picture (the duplicate finder, Quick Search).</summary>
    public System.Windows.Media.ImageSource? PreviewImage { get; set; }

    /// <summary>The first few lines of a text file, or a short description of what the file is.</summary>
    public string PreviewText { get; set; } = "";

    public string PreviewCaption { get; set; } = "";
    public bool HasPreviewImage => PreviewImage is not null;
    public bool HasPreviewText => PreviewText.Length > 0;
    public bool HasPreview => HasPreviewImage || HasPreviewText;

    /// <summary>Sets the status once the blade is showing (a fact learned off the UI thread), and tells the view.</summary>
    public void SetStatus(RowStatus status, string? text)
    {
        Status = status;
        StatusText = text;
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
    }

    /// <summary>Sets the preview once the blade is showing (it is loaded off the UI thread), and tells the view.</summary>
    public void SetPreview(System.Windows.Media.ImageSource? image, string text, string caption)
    {
        PreviewImage = image;
        PreviewText = text;
        PreviewCaption = caption;
        OnPropertyChanged(nameof(PreviewImage));
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(PreviewCaption));
        OnPropertyChanged(nameof(HasPreviewImage));
        OnPropertyChanged(nameof(HasPreviewText));
        OnPropertyChanged(nameof(HasPreview));
    }

    public ObservableCollection<BladeSection> Sections { get; } = new();
    public ObservableCollection<BladeChoice> Choices { get; } = new();
    public ObservableCollection<BladeAction> Actions { get; } = new();
    public ObservableCollection<BladeGroup> Groups { get; } = new();
    public bool HasActions => Actions.Count > 0;
    public bool HasChoices => Choices.Count > 0;
    public bool HasGroups => Groups.Count > 0;

    /// <summary>Everything the blade offers, wherever it sits, for the self-test and for the busy toggle.</summary>
    public IEnumerable<BladeAction> AllActions => Actions.Concat(Groups.SelectMany(g => g.Actions));
    public IEnumerable<BladeChoice> AllChoices => Choices.Concat(Groups.SelectMany(g => g.Choices));
    public int SectionCount => Sections.Count + Groups.Sum(g => g.Sections.Count);

    // ---- topic groups ------------------------------------------------------
    /// <summary>Expanded / collapsed choices the user made this session, kept per (blade type, group title).</summary>
    private static readonly Dictionary<string, bool> GroupState = new(StringComparer.Ordinal);

    internal static void RememberGroup(string key, bool expanded)
    {
        if (key.Length > 0) GroupState[key] = expanded;
    }

    internal static bool WasRemembered(string key) => key.Length > 0 && GroupState.ContainsKey(key);

    /// <summary>Distinguishes blades that share a section key (disk and volume are both "storage").</summary>
    public string TypeKey { get; set; } = "";

    private BladeGroup? _current;

    /// <summary>
    /// Starts a topic group. Sections, choices and actions added afterwards land inside it until the next
    /// <see cref="Group"/> or <see cref="Use"/> call. The first group of a blade opens by default.
    /// </summary>
    public BladeGroup Group(string title, string glyph = "", bool expanded = false)
    {
        var g = new BladeGroup(title, glyph, (TypeKey.Length > 0 ? TypeKey : SectionKey) + "|" + title);
        g.InitExpanded(GroupState.TryGetValue(g.StateKey, out var remembered) ? remembered : expanded || Groups.Count == 0);
        Groups.Add(g);
        _current = g;
        return g;
    }

    /// <summary>Continues an existing group (for content produced by a helper further down the builder).</summary>
    public BladeGroup Use(BladeGroup group)
    {
        _current = group;
        return group;
    }

    /// <summary>Back to the flat, ungrouped collections.</summary>
    public void EndGroup() => _current = null;

    public void Add(BladeAction action) => (_current?.Actions ?? Actions).Add(action);

    public void Add(BladeChoice choice) => (_current?.Choices ?? Choices).Add(choice);

    /// <summary>The background task this blade is currently mirroring, if any.</summary>
    public TaskItem? ActiveTask => _task;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                foreach (var a in AllActions) a.IsEnabled = !value && a.DisabledReason is null;
                RelayCommand.Refresh();
            }
        }
    }

    public string BusyText
    {
        get => _busyText;
        private set => Set(ref _busyText, value);
    }

    public string? Message
    {
        get => _message;
        set
        {
            if (Set(ref _message, value)) OnPropertyChanged(nameof(HasMessage));
        }
    }

    public RowStatus MessageStatus
    {
        get => _messageStatus;
        set => Set(ref _messageStatus, value);
    }

    public bool HasMessage => !string.IsNullOrEmpty(Message);

    public BladeSection AddSection(string? title = null)
    {
        var s = new BladeSection(title);
        (_current?.Sections ?? Sections).Add(s);
        return s;
    }

    public void SetMessage(ActionResult result)
    {
        MessageStatus = result.Ok ? RowStatus.Good : RowStatus.Critical;
        Message = result.Message;
    }

    public void SetMessage(string message, RowStatus status)
    {
        MessageStatus = status;
        Message = message;
    }

    /// <summary>Mirror a background task: busy strip while it runs, result message when it finishes.</summary>
    public void AttachTask(TaskItem task)
    {
        DetachTask();
        _task = task;
        task.PropertyChanged += OnTaskChanged;
        SyncFromTask();
    }

    public void DetachTask()
    {
        if (_task is null) return;
        _task.PropertyChanged -= OnTaskChanged;
        _task = null;
        IsBusy = false;
    }

    private void OnTaskChanged(object? sender, PropertyChangedEventArgs e) => SyncFromTask();

    private void SyncFromTask()
    {
        if (_task is null) return;
        if (_task.IsRunning)
        {
            IsBusy = true;
            BusyText = _task.Detail;
            Message = null;
        }
        else
        {
            IsBusy = false;
            if (_task.Message is not null) SetMessage(_task.Message, _task.Status);
        }
    }

    /// <summary>
    /// Starts a management action as a background task. The blade shows its progress while open; the activity panel
    /// takes over when it is closed. <paramref name="sensitive"/> keeps the result (a Wi-Fi key) out of the diagnostic log.
    /// </summary>
    public Task RunAsync(string busyText, Func<Task<ActionResult>> action, bool refreshSection = true, bool sensitive = false)
    {
        if (IsBusy) return Task.CompletedTask;
        var task = Owner.StartTask(Title, busyText, Glyph, SectionKey, EntityKey, (_, _) => action(), refreshSection, sensitive: sensitive);
        AttachTask(task);
        return task.Completion;
    }

    public Task RunAsync(string busyText, Func<ActionResult> action, bool refreshSection = true, bool sensitive = false) =>
        RunAsync(busyText, () => Task.FromResult(action()), refreshSection, sensitive);
}
