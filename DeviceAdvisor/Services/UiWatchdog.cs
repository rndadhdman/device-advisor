using System.Diagnostics;
using System.Globalization;
using System.Windows.Threading;
using DeviceAdvisor.ViewModels;

namespace DeviceAdvisor.Services;

/// <summary>
/// Lockup detection. A background thread posts a no-op to the UI dispatcher once a second and times how long it
/// takes to run. Past 3 s it writes a WARN (with the last thing the log heard and a snapshot of what is running),
/// repeats it every 10 s while the UI stays stuck, and says when the UI answers again. A round trip of 1 to 3 s is
/// noted at Info, at most once every 30 s. When the UI is healthy the cost is one queued delegate a second.
/// </summary>
public static class UiWatchdog
{
    private const int IntervalMs = 1000;
    private const int BlockedMs = 3000;
    private const int RepeatMs = 10_000;
    private const int BusyMs = 1000;
    private static readonly TimeSpan BusyQuiet = TimeSpan.FromSeconds(30);

    private static readonly object Gate = new();
    private static Thread? _thread;
    private static ManualResetEventSlim? _stop;
    private static MainViewModel? _vm;
    private static volatile bool _probePending;

    /// <summary>True while the watchdog thread is running.</summary>
    public static bool IsRunning
    {
        get
        {
            lock (Gate) return _thread is not null;
        }
    }

    /// <summary>True while a probe has been posted to the dispatcher and has not run yet (the self-test waits on it).</summary>
    public static bool ProbePending => _probePending;

    /// <summary>
    /// Starts watching <paramref name="dispatcher"/>; <paramref name="vm"/> supplies the running tasks for the snapshot.
    /// A second call while running only updates the view model.
    /// </summary>
    public static void Start(Dispatcher dispatcher, MainViewModel? vm)
    {
        lock (Gate)
        {
            if (vm is not null) _vm = vm;
            if (_thread is not null) return;
            var stop = new ManualResetEventSlim(false);
            _stop = stop;
            _thread = new Thread(() => Loop(dispatcher, stop))
            {
                IsBackground = true, // never keeps the process alive
                Name = "DeviceAdvisor.UiWatchdog"
            };
            _thread.Start();
        }
        Log.Debug("watchdog", "UI watchdog started");
    }

    /// <summary>Stops the thread (bounded wait). Called at exit, and by the self-test after its own run.</summary>
    public static void Stop()
    {
        Thread? thread;
        ManualResetEventSlim? stop;
        lock (Gate)
        {
            thread = _thread;
            stop = _stop;
            _thread = null;
            _stop = null;
        }
        if (thread is null) return;
        try
        {
            stop?.Set();
            if (!ReferenceEquals(Thread.CurrentThread, thread)) thread.Join(500);
        }
        catch
        {
        }
        _probePending = false;
        Log.Debug("watchdog", "UI watchdog stopped");
    }

    private static void Loop(Dispatcher dispatcher, ManualResetEventSlim stop)
    {
        try
        {
            var answered = new ManualResetEventSlim(false);
            var handles = new[] { stop.WaitHandle, answered.WaitHandle };
            long answeredAt = 0;
            Action probe = () =>
            {
                Interlocked.Exchange(ref answeredAt, Stopwatch.GetTimestamp());
                _probePending = false;
                answered.Set();
            };
            var lastBusy = DateTime.MinValue;

            while (!stop.IsSet)
            {
                if (stop.Wait(IntervalMs)) return;
                if (dispatcher.HasShutdownStarted) return;

                answered.Reset();
                var posted = Stopwatch.GetTimestamp();
                _probePending = true;
                dispatcher.BeginInvoke(DispatcherPriority.Normal, probe);

                var signalled = WaitHandle.WaitAny(handles, BlockedMs);
                if (signalled == 0) return;
                if (signalled == 1)
                {
                    var took = Seconds(posted, Interlocked.Read(ref answeredAt));
                    if (took * 1000 >= BusyMs && DateTime.UtcNow - lastBusy >= BusyQuiet)
                    {
                        lastBusy = DateTime.UtcNow;
                        Log.Info("watchdog", $"UI thread was busy for {Fmt1(took)} s");
                    }
                    continue;
                }

                // Timed out: the UI thread has not run the probe for 3 s.
                if (dispatcher.HasShutdownStarted || stop.IsSet) return;
                Log.Warn("watchdog", $"UI thread unresponsive for {Fmt1(Seconds(posted, Stopwatch.GetTimestamp()))} s. Last activity: {Last()}");
                Log.Warn("watchdog", Snapshot());
                while (true)
                {
                    signalled = WaitHandle.WaitAny(handles, RepeatMs);
                    if (signalled == 0) return;
                    if (signalled == 1) break;
                    if (dispatcher.HasShutdownStarted) return;
                    Log.Warn("watchdog", $"UI thread still unresponsive, {Fmt1(Seconds(posted, Stopwatch.GetTimestamp()))} s so far. Last activity: {Last()}");
                }
                Log.Info("watchdog", $"UI thread responsive again after {Fmt1(Seconds(posted, Interlocked.Read(ref answeredAt)))} s");
                lastBusy = DateTime.UtcNow; // the recovery line already says so; no "was busy" straight after
            }
        }
        catch (Exception ex)
        {
            Log.Error("watchdog", "The UI watchdog stopped unexpectedly", ex);
        }
    }

    /// <summary>What was running when the UI stopped answering: tasks, the thread pool, memory and handles.</summary>
    private static string Snapshot()
    {
        var parts = new List<string>();
        try
        {
            MainViewModel? vm;
            lock (Gate) vm = _vm;
            if (vm is not null)
            {
                // The collection only changes on the UI thread, which is the one that is stuck; a torn read is caught.
                var running = vm.Tasks.ToArray().Where(t => t.IsRunning).ToList();
                parts.Add(running.Count == 0
                    ? "no running tasks"
                    : running.Count + " running task(s): " + string.Join("; ", running.Select(t =>
                        $"{t.Title} ({t.Detail}, {Fmt1((DateTime.Now - t.StartedAt).TotalSeconds)} s)")));
            }
        }
        catch
        {
            parts.Add("running tasks unavailable");
        }
        try
        {
            parts.Add($"thread pool {ThreadPool.ThreadCount} thread(s), {ThreadPool.PendingWorkItemCount} queued item(s)");
        }
        catch
        {
        }
        try
        {
            using var p = Process.GetCurrentProcess();
            parts.Add($"working set {Fmt.Bytes(p.WorkingSet64)}, {p.HandleCount:N0} handle(s), {p.Threads.Count} thread(s)");
        }
        catch
        {
        }
        return "Snapshot: " + string.Join(" · ", parts);
    }

    private static string Last()
    {
        var last = Log.LastLine;
        return last.Length > 0 ? last : "(nothing logged yet)";
    }

    private static double Seconds(long from, long to) =>
        Math.Max(0, to - from) / (double)Stopwatch.Frequency;

    private static string Fmt1(double seconds) => seconds.ToString("0.0", CultureInfo.InvariantCulture);
}
