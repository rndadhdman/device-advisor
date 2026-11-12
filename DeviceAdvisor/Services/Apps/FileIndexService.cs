using System.Diagnostics;
using System.IO;

namespace DeviceAdvisor.Services.Apps;

/// <summary>The result of one search: the rows to show, how many matched in total, and how long it took.</summary>
public sealed class SearchResult
{
    public List<SearchHit> Hits { get; } = new();
    public int Total { get; set; }
    public int Cap { get; set; }
    public TimeSpan Elapsed { get; set; }
    public string? Error { get; set; }

    /// <summary>Set when the search finished but had to give something up — an abandoned regular expression.</summary>
    public string? Warning { get; set; }
    public bool Truncated => Total > Hits.Count;
}

/// <summary>
/// One drive for a page's target list. <see cref="Note"/> is set for a drive that was deliberately not asked
/// anything (a network drive) or did not answer in time; its file system and sizes are then unknown.
/// </summary>
public sealed record DriveRow(string Root, string Label, string FileSystem, bool Ntfs, long Size, long Free, DriveType Type, string? Note);

/// <summary>
/// The index across every chosen root, shared by Quick Search, the Duplicate Finder and the Disk Cleaner's
/// advanced sweep. One <see cref="VolumeIndex"/> per drive or added folder; a search runs over all of them.
/// </summary>
public static class FileIndexService
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, VolumeIndex> Indexes = new(StringComparer.OrdinalIgnoreCase);

    public static IndexOptions Options { get; } = new();

    /// <summary>Every index currently held, ready or not.</summary>
    public static IReadOnlyList<VolumeIndex> All
    {
        get
        {
            lock (Gate) return Indexes.Values.ToList();
        }
    }

    /// <summary>The indexes a search runs over: built, and neither removed, changed nor stuck.</summary>
    public static IReadOnlyList<VolumeIndex> Ready
    {
        get
        {
            lock (Gate) return Indexes.Values.Where(i => i.IsReady && !i.IsStalled).ToList();
        }
    }

    public static VolumeIndex? Find(string root)
    {
        lock (Gate) return Indexes.TryGetValue(Normalise(root), out var index) ? index : null;
    }

    /// <summary>
    /// The index a consumer (the Duplicate Finder, the cleaner's sweep) may read files through, or null. It is the one
    /// place those consumers look a drive up, so none of them starts file-system I/O on a drive known to have stopped
    /// answering: for a dead drive it returns null and <paramref name="dead"/> says why, and an index whose journal read
    /// has stalled is marked dead and dropped right here, exactly as a build would do. Null with no reason means there
    /// is simply no usable index (none built, still building, or the drive was removed) and the caller may crawl.
    /// </summary>
    public static VolumeIndex? UsableIndex(string root, out string? dead)
    {
        dead = null;
        if (VolumeHealth.IsDead(root, out var reason))
        {
            dead = VolumeHealth.Describe(root, reason);
            return null;
        }
        var key = Normalise(root);
        VolumeIndex? index;
        lock (Gate) Indexes.TryGetValue(key, out index);
        if (index is null) return null;
        if (index.IsStalled)
        {
            index.MarkDead("reading its change journal made no progress for " + VolumeIndex.StallLimit.TotalSeconds.ToString("N0") + " seconds");
            Forget(key, index);
            dead = index.Problem ?? VolumeHealth.Describe(root, "not responding");
            return null;
        }
        return index.IsReady ? index : null;
    }

    public static int TotalEntries => Ready.Sum(i => i.Count);

    /// <summary>True when at least one root is indexed straight from the master file table.</summary>
    public static bool AnyMft => Ready.Any(i => i.Mode == IndexMode.Mft);

    private static string Normalise(string root) => (root.EndsWith('\\') ? root : root + "\\").ToUpperInvariant();

    // ==================================================================== drives
    /// <summary>How long one drive may take to say what it is before the list is shown with it marked as not answering.</summary>
    private static readonly TimeSpan DriveProbeTimeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Drives that can be indexed or swept. Safe to call from any thread, and meant to be called off the UI thread:
    /// the drive type is a local lookup and comes first; a network drive is never asked anything (an offline share or
    /// VPN drive would hold the caller for the SMB reconnect timeout); each local drive is asked in parallel with a
    /// time limit, so one sleeping or wedged disk cannot hold up the list; and a drive already known not to respond
    /// is not asked at all.
    /// </summary>
    public static List<DriveRow> Drives(bool includeNetwork = true)
    {
        var rows = new List<DriveRow>();
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch
        {
            return rows;
        }

        var probes = new List<(string root, DriveType type, Task<DriveRow?> task)>();
        foreach (var d in drives)
        {
            string root;
            DriveType type;
            try
            {
                root = d.Name;
                type = d.DriveType;
            }
            catch
            {
                continue;
            }
            var label = root.TrimEnd('\\');
            if (type == DriveType.Network)
            {
                if (includeNetwork) rows.Add(new DriveRow(root, label, "", false, 0, 0, type, "network drive"));
                continue;
            }
            if (type is not (DriveType.Fixed or DriveType.Removable)) continue;
            if (VolumeHealth.IsDead(root))
            {
                rows.Add(new DriveRow(root, label, "", false, 0, 0, type, "not responding"));
                continue;
            }
            var drive = d;
            probes.Add((root, type, Task.Run(() => Probe(drive, type))));
        }

        var deadline = Environment.TickCount64 + (long)DriveProbeTimeout.TotalMilliseconds;
        foreach (var (root, type, task) in probes)
        {
            var left = (int)Math.Max(0, deadline - Environment.TickCount64);
            if (((IAsyncResult)task).AsyncWaitHandle.WaitOne(left))
            {
                if (task.Result is { } row) rows.Add(row);
                continue;
            }
            IndexLog.Write($"drive list: {root} did not answer within {DriveProbeTimeout.TotalSeconds:N0} s; listed as not answering");
            rows.Add(new DriveRow(root, root.TrimEnd('\\'), "", false, 0, 0, type, "did not answer"));
        }
        return rows.OrderBy(r => r.Root, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Asks one local drive what it is. Null for a drive that is not ready (no media, locked).</summary>
    private static DriveRow? Probe(DriveInfo d, DriveType type)
    {
        try
        {
            if (!d.IsReady) return null;
            var root = d.RootDirectory.FullName;
            var fs = d.DriveFormat ?? "";
            var ntfs = fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || fs.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
            return new DriveRow(root, root.TrimEnd('\\'), fs, ntfs, d.TotalSize, d.AvailableFreeSpace, type, null);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The ready drives as tuples, for older callers. Like <see cref="Drives"/>, it may be slow and must not be called
    /// on the UI thread.
    /// </summary>
    public static List<(string root, string label, string fileSystem, bool ntfs, long size, long free)> Volumes() =>
        Drives().Where(r => r.Note is null || r.Type == DriveType.Network)
            .Select(r => (r.Root, r.Label, r.FileSystem, r.Ntfs, r.Size, r.Free)).ToList();

    // ==================================================================== building
    /// <summary>
    /// One build at a time. Quick Search, the Duplicate Finder and the cleaner's sweep can all ask for the index at
    /// once; without this two builders raced over the same root, and the loser's index (with its journal poller)
    /// was never disposed.
    /// </summary>
    private static readonly SemaphoreSlim BuildGate = new(1, 1);

    /// <summary>How long a root's work is given to stop after Cancel before it is left behind.</summary>
    private static readonly TimeSpan CancelWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Makes sure every root given has an index, building or loading the ones that do not, and returns one line per
    /// root for the task result. With <paramref name="dropOthers"/> (Quick Search's own build) roots no longer wanted
    /// are dropped; the Duplicate Finder and the sweep pass false, so asking for one drive never throws away another.
    ///
    /// Each root runs on its own thread under a watchdog. A root that stops making progress (stuck in a call to its
    /// volume that cannot be interrupted) is marked as not responding and left behind, so the build gate is released
    /// and the other roots carry on; Cancel is honoured the same way.
    /// </summary>
    public static List<string> Ensure(IEnumerable<string> roots, IndexOptions options, IProgress<string>? progress, CancellationToken ct,
        bool dropOthers = true)
    {
        var rootList = roots.ToList();
        // Waiting for another build honours Cancel too.
        BuildGate.Wait(ct);
        var throttled = progress is null ? null : new ThrottledProgress(progress);
        try
        {
            IndexLog.Write("ensure: " + string.Join(", ", rootList) + (options.ForceRebuild ? " (rebuild)" : ""));
            var lines = EnsureCore(rootList, options, throttled, ct, dropOthers);
            IndexLog.Write("ensure done: " + string.Join(" | ", lines));
            return lines;
        }
        catch (OperationCanceledException)
        {
            IndexLog.Write("ensure cancelled");
            throw;
        }
        finally
        {
            throttled?.Flush();
            BuildGate.Release();
        }
    }

    private static List<string> EnsureCore(List<string> roots, IndexOptions options, ThrottledProgress? progress, CancellationToken ct, bool dropOthers)
    {
        if (dropOthers)
        {
            var wanted = roots.Select(Normalise).ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<VolumeIndex> drop;
            lock (Gate)
            {
                drop = Indexes.Where(kv => !wanted.Contains(kv.Key)).Select(kv => kv.Value).ToList();
                foreach (var d in drop) Indexes.Remove(Normalise(d.Root));
            }
            foreach (var d in drop) d.Dispose();
        }

        var lines = new List<string>();
        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                lines.Add(EnsureOne(root, options, progress, ct));
            }
            finally
            {
                progress?.Flush();
            }
        }
        return lines;
    }

    private static string EnsureOne(string root, IndexOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        var key = Normalise(root);
        if (options.ForceRebuild) VolumeHealth.Revive(root);
        else if (VolumeHealth.IsDead(root, out var dead))
        {
            // No I/O at all to a volume that stopped answering, until the user asks for a rebuild.
            Forget(key, null);
            return VolumeHealth.Describe(root, dead);
        }

        VolumeIndex? existing;
        lock (Gate) Indexes.TryGetValue(key, out existing);

        if (existing is not null && existing.IsStalled)
        {
            if (!options.ForceRebuild)
            {
                existing.MarkDead("reading its change journal made no progress for " + VolumeIndex.StallLimit.TotalSeconds.ToString("N0") + " seconds");
                Forget(key, existing);
                return existing.Problem ?? VolumeHealth.Describe(root, "not responding");
            }
            // A rebuild is the user saying "try that drive again": drop the stuck index and build afresh, under the
            // watchdog, rather than declaring the drive dead all over again.
            IndexLog.Write($"{existing.Label}: rebuilding in place of an index whose journal read was stuck");
            Forget(key, existing);
            existing = null;
        }

        if (existing is { IsReady: true } && !options.ForceRebuild)
        {
            var catchUp = RunGuarded(existing, "the journal catch-up", t =>
            {
                var r = existing.TryCatchUp(out var n, t, TimeSpan.FromSeconds(5));
                return (result: r, applied: n);
            }, ct, () => Forget(key, existing), out var stalled);
            if (stalled) return existing.Problem ?? VolumeHealth.Describe(root, "not responding");
            switch (catchUp.result)
            {
                case CatchUpResult.Applied:
                case CatchUpResult.Busy:
                    return existing.Label + ": " + existing.Count.ToString("N0") + " entries" +
                           (catchUp.applied > 0 ? $", {catchUp.applied:N0} change(s) applied" : "");
                case CatchUpResult.Dead:
                    Forget(key, existing);
                    return existing.Problem ?? VolumeHealth.Describe(root, "not responding");
                case CatchUpResult.Offline:
                    return existing.Problem ?? existing.Label + " is not available.";
            }
            IndexLog.Write($"{existing.Label}: the journal can no longer be followed; rebuilding");
        }

        if (existing is not null) Forget(key, existing);
        var index = new VolumeIndex(root, IsDriveRoot(root));
        try
        {
            progress?.Report("Indexing " + index.Label + "…");
            var status = RunGuarded(index, "building the index", t => index.Open(options, progress, t), ct, index.Dispose, out var stalled);
            if (stalled) return index.Problem ?? VolumeHealth.Describe(root, "not responding");
            lock (Gate) Indexes[key] = index;
            return index.Label + ": " + status;
        }
        catch (OperationCanceledException)
        {
            index.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            IndexLog.Write($"{index.Label}: failed ({ex.GetType().Name}: {ex.Message})");
            index.Dispose();
            return index.Problem ?? index.Label + ": " + ex.Message;
        }
    }

    /// <summary>Drops a root's index (all of them for the root, when <paramref name="index"/> is null) and disposes it.</summary>
    private static void Forget(string key, VolumeIndex? index)
    {
        VolumeIndex? held;
        lock (Gate)
        {
            if (!Indexes.TryGetValue(key, out held)) return;
            if (index is not null && !ReferenceEquals(held, index)) return;
            Indexes.Remove(key);
        }
        held.Dispose();
    }

    /// <summary>
    /// Runs one root's work on its own thread and waits for it, polling for Cancel and for the work going silent (no
    /// <see cref="VolumeIndex.Beat"/> for <see cref="VolumeIndex.StallLimit"/>). There is no safe way to kill a thread
    /// stuck inside a system call, so a stuck one is left behind: <paramref name="abandon"/> discards its index,
    /// the volume is marked as not responding, and the caller carries on. The token source the work was given is
    /// never disposed while the work might still be using it.
    /// </summary>
    private static T RunGuarded<T>(VolumeIndex index, string phase, Func<CancellationToken, T> work, CancellationToken ct,
        Action abandon, out bool stalled)
    {
        stalled = false;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        index.Beat();
        var task = Task.Factory.StartNew(() => work(cts.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var ended = true;
        try
        {
            while (!WaitFor(task, TimeSpan.FromMilliseconds(250)))
            {
                if (ct.IsCancellationRequested)
                {
                    cts.Cancel();
                    if (WaitFor(task, CancelWait)) break;
                    ended = false;
                    IndexLog.Write($"{index.Label}: {phase} did not stop after Cancel; it is left behind");
                    Observe(task, index.Label, phase);
                    abandon();
                    throw new OperationCanceledException(ct);
                }
                if (index.Silence > VolumeIndex.StallLimit)
                {
                    var reason = phase + " made no progress for " + VolumeIndex.StallLimit.TotalSeconds.ToString("N0") + " seconds";
                    IndexLog.Write($"{index.Label}: {reason}; giving up on it");
                    cts.Cancel();
                    ended = WaitFor(task, CancelWait);
                    if (ended && task.Status == TaskStatus.RanToCompletion)
                    {
                        // It finished after all, inside the grace period: its result is good, so use it.
                        IndexLog.Write($"{index.Label}: {phase} finished after all; using its result");
                        break;
                    }
                    stalled = true;
                    index.MarkDead(reason);
                    Observe(task, index.Label, phase);
                    abandon();
                    return default!;
                }
            }
        }
        finally
        {
            if (ended) cts.Dispose();
        }
        return task.GetAwaiter().GetResult();
    }

    private static bool WaitFor(Task task, TimeSpan timeout) => ((IAsyncResult)task).AsyncWaitHandle.WaitOne(timeout);

    /// <summary>Logs (and so observes) whatever an abandoned piece of work eventually ends with.</summary>
    private static void Observe(Task task, string label, string phase) =>
        task.ContinueWith(t => IndexLog.Write($"{label}: the abandoned {phase} finally ended ({(t.IsFaulted ? t.Exception!.GetBaseException().Message : t.Status.ToString())})"),
            TaskScheduler.Default);

    /// <summary>
    /// Passes progress on at most five times a second, and delivers the last held-back message when a root finishes.
    /// Every report is a message posted to the UI thread, and a crawl of thousands of empty folders used to post one
    /// per folder: enough to bury the dispatcher queue and make the window stop responding while the work was fine.
    /// </summary>
    private sealed class ThrottledProgress : IProgress<string>
    {
        private readonly IProgress<string> _inner;
        private readonly object _gate = new();
        private long _last;
        private string? _pending;

        public ThrottledProgress(IProgress<string> inner) => _inner = inner;

        public void Report(string value)
        {
            lock (_gate)
            {
                var now = Environment.TickCount64;
                if (now - _last < 200)
                {
                    _pending = value;
                    return;
                }
                _last = now;
                _pending = null;
            }
            _inner.Report(value);
        }

        /// <summary>Sends the most recent message that was held back, if any, so a phase never ends on a stale line.</summary>
        public void Flush()
        {
            string? pending;
            lock (_gate)
            {
                pending = _pending;
                _pending = null;
                _last = Environment.TickCount64;
            }
            if (pending is not null) _inner.Report(pending);
        }
    }

    private static bool IsDriveRoot(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            return string.Equals(full.TrimEnd('\\'), Path.GetPathRoot(full)?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Rebuilds the given roots from scratch. This is also the explicit "try that drive again" for a volume marked as
    /// not responding: it is the only thing that lets I/O go to such a volume again.
    /// </summary>
    public static List<string> Rebuild(IEnumerable<string> roots, IndexOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        var list = roots.ToList();
        foreach (var root in list)
        {
            VolumeHealth.Revive(root);
            var index = Find(root);
            if (index is not null) IndexStore.Delete(index);
        }
        var force = new IndexOptions
        {
            IndexMetadata = options.IndexMetadata,
            IncludeHidden = options.IncludeHidden,
            LiveUpdates = options.LiveUpdates,
            ForceRebuild = true,
            JournalPollInterval = options.JournalPollInterval,
            ExcludedFolders = options.ExcludedFolders
        };
        return Ensure(list, force, progress, ct);
    }

    // ==================================================================== searching
    /// <summary>Runs one query across every ready index, newest-first caps applied per search, not per volume.</summary>
    public static SearchResult Search(string text, int cap, bool includeHidden, CancellationToken ct)
    {
        var query = SearchQuery.Parse(text);
        query.IncludeHidden = includeHidden;
        var result = new SearchResult { Cap = cap, Error = query.Error };
        if (query.Error is not null) return result;

        var sw = Stopwatch.StartNew();
        var total = 0;
        query.BeginSearch();
        foreach (var index in Ready)
        {
            ct.ThrowIfCancellationRequested();
            index.Search(query, result.Hits, cap, ref total, ct);
        }
        result.Total = total;
        result.Elapsed = sw.Elapsed;
        if (query.RegexGaveUp) result.Warning = query.RegexProblem;

        // Rows whose size and date were never read get them now: one directory query each, for these rows only, with
        // no index lock held while the file system answers. The values come straight back from the fill; the table is
        // not read again outside its lock.
        var filled = new Dictionary<(VolumeIndex owner, int slot), (long size, DateTime modified)>();
        foreach (var group in result.Hits.Where(h => h is { Size: < 0, IsFolder: false } && h.Owner is not null).GroupBy(h => h.Owner!))
            foreach (var kv in group.Key.FillVisible(group.ToList(), ct))
                filled[(group.Key, kv.Key)] = kv.Value;
        for (var i = 0; i < result.Hits.Count; i++)
        {
            var hit = result.Hits[i];
            if (hit.Owner is null || hit.IsFolder || hit.Size >= 0) continue;
            if (!filled.TryGetValue((hit.Owner, hit.Slot), out var stat)) continue;
            result.Hits[i] = new SearchHit
            {
                Name = hit.Name,
                Path = hit.Path,
                Folder = hit.Folder,
                Size = stat.size,
                Modified = stat.modified,
                IsFolder = hit.IsFolder,
                Volume = hit.Volume,
                Slot = hit.Slot,
                Record = hit.Record,
                Owner = hit.Owner
            };
        }
        return result;
    }

    /// <summary>For the self-test: holds an index as if a build had produced it.</summary>
    internal static void AddForTest(VolumeIndex index)
    {
        lock (Gate) Indexes[Normalise(index.Root)] = index;
    }

    /// <summary>Drops every index and stops every journal reader (used by the self-test and on window close).</summary>
    public static void Clear()
    {
        List<VolumeIndex> all;
        lock (Gate)
        {
            all = Indexes.Values.ToList();
            Indexes.Clear();
        }
        foreach (var index in all) index.Dispose();
    }

    /// <summary>Saves every MFT index that is worth saving, so the next open is a catch-up.</summary>
    public static void SaveAll()
    {
        // Callers run this off the UI thread: a large index is tens of megabytes flushed to disk.
        foreach (var index in Ready)
        {
            try
            {
                IndexStore.Save(index);
            }
            catch
            {
                // Save already logs; a failed save only costs a rebuild next time.
            }
        }
    }

    /// <summary>One short note per root that cannot be searched right now: removed or changed, or not responding.</summary>
    public static List<string> Problems()
    {
        var notes = new List<string>();
        foreach (var index in All)
        {
            if (index.IsStalled || VolumeHealth.IsDead(index.Root)) notes.Add(VolumeHealth.KeyFor(index.Root) + " not responding");
            else if (index.Problem is not null) notes.Add(index.Label + " not available");
            else if (index.JournalStale) notes.Add(index.Label + " no longer updating");
        }
        foreach (var (drive, _) in VolumeHealth.All)
            if (!notes.Any(n => n.StartsWith(drive + " ", StringComparison.OrdinalIgnoreCase)))
                notes.Add(drive + " not responding");
        return notes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>One line describing the state of the index, for a status chip.</summary>
    public static string StatusLine()
    {
        var ready = Ready;
        var problems = Problems();
        var tail = problems.Count == 0 ? "" : " · " + string.Join(" · ", problems) + " (rebuild to retry)";
        if (ready.Count == 0) return "No index yet" + tail;
        var entries = ready.Sum(i => i.Count);
        var mft = ready.Count(i => i.Mode == IndexMode.Mft);
        var mode = mft == ready.Count ? "NTFS index" : mft == 0 ? "Crawled" : $"{mft} of {ready.Count} from the NTFS index";
        var caught = ready.Max(i => i.CaughtUpAt);
        return $"{entries:N0} entries · {mode} · updated {caught:HH:mm:ss}" + tail;
    }
}
