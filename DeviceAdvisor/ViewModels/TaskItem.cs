using System.Windows.Input;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;

namespace DeviceAdvisor.ViewModels;

/// <summary>A background operation shown in the activity panel. Lives independently of the blade that started it.</summary>
public sealed class TaskItem : ObservableObject
{
    private string _detail;
    private bool _isRunning = true;
    private RowStatus _status = RowStatus.Info;
    private string? _message;
    private DateTime? _completedAt;
    private readonly TaskCompletionSource<ActionResult> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private bool _cancelRequested;

    public TaskItem(string title, string detail, string glyph, string sectionKey, string entityKey)
    {
        Title = title;
        _detail = detail;
        Glyph = glyph;
        SectionKey = sectionKey;
        EntityKey = entityKey;
        StartedAt = DateTime.Now;
        // Progress<T> captures the UI SynchronizationContext, so reports from worker threads land on the dispatcher.
        Progress = new Progress<string>(text => Detail = text);
    }

    public string Title { get; }
    public string Glyph { get; }
    public string SectionKey { get; }
    public string EntityKey { get; }
    public DateTime StartedAt { get; }
    public IProgress<string> Progress { get; }
    public Task<ActionResult> Completion => _tcs.Task;
    public CancellationToken CancellationToken => _cts.Token;

    /// <summary>Whether the work honours cancellation (scans and downloads do; registry edits do not).</summary>
    public bool Cancellable { get; set; }

    /// <summary>
    /// The result can carry a secret (a Wi-Fi key, a password outcome): it is shown on screen as usual, but the
    /// diagnostic log records only that the task ran, how long it took and whether it worked.
    /// </summary>
    public bool Sensitive { get; set; }
    public bool CanCancel => Cancellable && IsRunning && !_cancelRequested;
    public ICommand? CancelCommand { get; set; }

    public void Cancel()
    {
        if (!IsRunning || _cancelRequested) return;
        _cancelRequested = true;
        Detail = "Cancelling…";
        OnPropertyChanged(nameof(CanCancel));
        _cts.Cancel();
    }

    /// <summary>Optional custom "open" behaviour (e.g. open the exported PDF). Defaults to re-opening the entity's blade.</summary>
    public Func<Task>? OpenAction { get; set; }
    public string OpenLabel { get; set; } = "Open";
    public bool CanOpen => OpenAction is not null || EntityKey.Length > 0 || SectionKey.Length > 0;

    public ICommand? OpenCommand { get; set; }
    public ICommand? DismissCommand { get; set; }

    public string Detail
    {
        get => _detail;
        set => Set(ref _detail, value);
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (Set(ref _isRunning, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(TimeText));
                OnPropertyChanged(nameof(CanDismiss));
                OnPropertyChanged(nameof(CanCancel));
            }
        }
    }

    public RowStatus Status
    {
        get => _status;
        private set
        {
            if (Set(ref _status, value)) OnPropertyChanged(nameof(StatusText));
        }
    }

    public string? Message
    {
        get => _message;
        private set
        {
            if (Set(ref _message, value)) OnPropertyChanged(nameof(HasMessage));
        }
    }

    public bool HasMessage => !string.IsNullOrEmpty(Message);
    public bool CanDismiss => !IsRunning;
    public string StatusText => IsRunning ? "Running" : Status == RowStatus.Good ? "Completed" : "Failed";

    public string TimeText
    {
        get
        {
            if (IsRunning) return "Started " + StartedAt.ToString("HH:mm");
            var duration = (_completedAt ?? DateTime.Now) - StartedAt;
            var d = duration.TotalSeconds < 1 ? "under a second" : duration.TotalMinutes >= 1 ? $"{(int)duration.TotalMinutes} min {duration.Seconds} s" : $"{duration.Seconds} s";
            return $"Finished {_completedAt:HH:mm} · took {d}";
        }
    }

    public void Complete(ActionResult result)
    {
        if (!IsRunning) return;
        _completedAt = DateTime.Now;
        Status = result.Ok ? RowStatus.Good : RowStatus.Critical;
        Message = result.Message;
        IsRunning = false;
        _tcs.TrySetResult(result);
    }
}
