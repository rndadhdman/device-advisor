using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DeviceAdvisor.Models;

/// <summary>How a lock on a file was discovered.</summary>
public enum LockKind
{
    /// <summary>Reported by the Restart Manager (friendly name, restartability).</summary>
    RestartManager,

    /// <summary>Found by enumerating open handles (a raw handle that can be closed).</summary>
    Handle
}

/// <summary>One process holding one file open, as reported by <see cref="DeviceAdvisor.Services.Apps.Lockers"/>.</summary>
public sealed class FileLock
{
    public string Path { get; set; } = "";
    public int Pid { get; set; }
    public string ProcessName { get; set; } = "";
    public string FriendlyName { get; set; } = "";
    public string? ServiceName { get; set; }

    /// <summary>Restart Manager's classification: Application, Windows service, Windows Explorer, Console…</summary>
    public string AppType { get; set; } = "";

    public LockKind LockType { get; set; }

    /// <summary>True when a raw handle was found that can be closed with DUPLICATE_CLOSE_SOURCE.</summary>
    public bool CanCloseHandle { get; set; }

    /// <summary>Restart Manager's "this application can be restarted" flag.</summary>
    public bool CanRestart { get; set; }

    public bool IsSelf { get; set; }

    /// <summary>PID ≤ 4, this process, or a critical system process by name — never terminated or closed.</summary>
    public bool IsProtected { get; set; }

    /// <summary>The handle value inside the owning process, kept so it can be closed remotely. Not for display.</summary>
    public IntPtr RawHandle { get; set; }

    public string Describe()
    {
        var who = FriendlyName.Length > 0 && !string.Equals(FriendlyName, ProcessName, StringComparison.OrdinalIgnoreCase)
            ? $"{FriendlyName} ({ProcessName}, PID {Pid})"
            : $"{ProcessName} (PID {Pid})";
        if (ServiceName is { Length: > 0 }) who += " · service " + ServiceName;
        return who;
    }
}

/// <summary>The state of one queued Force Delete target.</summary>
public enum ForceDeleteStatus
{
    Ready,
    Analyzed,
    LockedBy,
    AccessDenied,
    UnlockedAndDeleted,
    Deleted,
    ScheduledForRestart,
    OwnerChanged,
    Failed,
    Blocked,
    DoesNotExist
}

/// <summary>One file or folder queued in the Force Delete app.</summary>
public sealed class ForceDeleteItem : INotifyPropertyChanged
{
    private ForceDeleteStatus _status = ForceDeleteStatus.Ready;
    private string _statusText = "Ready";
    private string _lockedByText = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Path { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public bool IsDirectory { get; init; }
    public long SizeBytes { get; set; }

    /// <summary>Set when the path is on the hard-block list; the item is queued as Blocked and never acted on.</summary>
    public string? BlockedReason { get; set; }

    /// <summary>The processes holding the item open, from the last Analyze.</summary>
    public List<FileLock> Locks { get; set; } = new();

    /// <summary>The last step the pipeline reported reaching (for the blade and the action log).</summary>
    public string StepReached { get; set; } = "";

    public ForceDeleteStatus Status
    {
        get => _status;
        set { if (_status != value) { _status = value; Notify(); Notify(nameof(StatusKind)); } }
    }

    public string StatusText
    {
        get => _statusText;
        set { if (_statusText != value) { _statusText = value; Notify(); } }
    }

    public string LockedByText
    {
        get => _lockedByText;
        set { if (_lockedByText != value) { _lockedByText = value; Notify(); } }
    }

    public RowStatus StatusKind => Status switch
    {
        ForceDeleteStatus.Deleted or ForceDeleteStatus.UnlockedAndDeleted or ForceDeleteStatus.OwnerChanged => RowStatus.Good,
        ForceDeleteStatus.ScheduledForRestart or ForceDeleteStatus.LockedBy or ForceDeleteStatus.AccessDenied => RowStatus.Warning,
        ForceDeleteStatus.Failed or ForceDeleteStatus.Blocked => RowStatus.Critical,
        ForceDeleteStatus.DoesNotExist => RowStatus.Info,
        _ => RowStatus.None
    };

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
