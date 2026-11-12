using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// Finds files that are copies of one another. The funnel is the cheap-to-expensive one: only files of the same
/// size can be duplicates, only files whose first and last 64 KB hash alike are worth reading in full, and only
/// then is every byte compared. Hard links and reflinks are recognised by their 128-bit file identity and are never
/// reported as something to delete — they are already one file on disk.
/// </summary>
public static class DuplicateFinderService
{
    public const string AppKey = "app-dupes";

    public sealed class Options
    {
        public List<string> Folders { get; set; } = new();
        public List<string> ExcludedFolders { get; set; } = new();
        public long MinSize { get; set; } = 1024;
        public long MaxSize { get; set; } = long.MaxValue;
        public DupMode Mode { get; set; } = DupMode.Partial;

        /// <summary>"All", one of the type buckets, or a semicolon-separated list of masks.</summary>
        public string TypeFilter { get; set; } = "All";

        public bool IncludeZeroByte { get; set; }
        public bool FindEmptyFolders { get; set; }
        public bool IncludeHidden { get; set; }

        /// <summary>SHA-256 instead of XxHash128 for the full-content mode.</summary>
        public bool Cryptographic { get; set; }

        public DeleteMode DeleteMode { get; set; } = DeleteMode.RecycleBin;

        private string[]? _masks;

        public bool Accepts(string name, long size)
        {
            if (size < MinSize && !(IncludeZeroByte && size == 0)) return false;
            if (size > MaxSize) return false;
            if (TypeFilter is "All" or "") return true;

            if (FileTypes.Buckets.Contains(TypeFilter, StringComparer.OrdinalIgnoreCase))
            {
                var dot = name.LastIndexOf('.');
                var ext = dot <= 0 || dot == name.Length - 1 ? "" : name[(dot + 1)..];
                return FileTypes.BucketFor(ext.ToLowerInvariant()).Equals(TypeFilter, StringComparison.OrdinalIgnoreCase);
            }

            _masks ??= TypeFilter.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var mask in _masks)
                if (SearchQuery.Glob(name, mask))
                    return true;
            return false;
        }
    }

    /// <summary>The default exclusions: places where "duplicates" are the point, or where nothing may be touched.</summary>
    public static IEnumerable<string> DefaultExclusions(bool includeAppData)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        yield return windows;
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        yield return Path.Combine(windows, "WinSxS");
        if (includeAppData) yield return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var drive in DriveRoots())
        {
            yield return Path.Combine(drive, "$Recycle.Bin");
            yield return Path.Combine(drive, "System Volume Information");
        }
    }

    /// <summary>Folder names never walked into, wherever they sit.</summary>
    public static readonly string[] DefaultExcludedNames = { ".git", "node_modules", "$RECYCLE.BIN", "System Volume Information" };

    private static IEnumerable<string> DriveRoots()
    {
        var roots = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    // The type alone: it is a local lookup that never touches the drive. These are only exclusion
                    // strings, and asking a drive whether it is ready is exactly what hangs on a wedged one.
                    if (d.DriveType is DriveType.Fixed) roots.Add(d.Name);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return roots;
    }

    public sealed class Outcome
    {
        public List<DupGroup> Groups { get; } = new();
        public List<EmptyFolderItem> EmptyFolders { get; } = new();
        public int Scanned { get; set; }
        public int Compared { get; set; }
        public int Hashed { get; set; }
        public int Links { get; set; }
        public TimeSpan Elapsed { get; set; }
        public bool UsedIndex { get; set; }
        public List<string> Problems { get; } = new();

        public long Reclaimable => Groups.Sum(g => g.ReclaimableBytes);
        public int FileCount => Groups.Sum(g => g.Files.Count);

        public string Summary =>
            $"{Groups.Count:N0} group(s) · {FileCount:N0} file(s) · {Fmt.Bytes(Reclaimable)} reclaimable"
            + (EmptyFolders.Count > 0 ? $" · {EmptyFolders.Count:N0} empty folder(s)" : "");
    }

    // ==================================================================== scanning
    public static Outcome Scan(Options options, IProgress<string> progress, CancellationToken ct)
    {
        var outcome = new Outcome();
        var sw = Stopwatch.StartNew();
        var candidates = Gather(options, outcome, progress, ct);
        outcome.Scanned = candidates.Count;
        progress.Report($"{candidates.Count:N0} file(s) to compare…");

        // Step one, free: only files of the same size (and, in the fast mode, the same name) can be copies.
        var buckets = candidates
            .GroupBy(f => options.Mode == DupMode.NameAndSize
                ? f.SizeBytes + "|" + f.Name.ToLowerInvariant()
                : f.SizeBytes.ToString())
            .Where(g => g.Count() > 1)
            .ToList();
        outcome.Compared = buckets.Sum(b => b.Count());
        progress.Report($"{outcome.Compared:N0} file(s) share a size…");

        var groups = new List<DupGroup>();
        if (options.Mode == DupMode.NameAndSize)
        {
            foreach (var bucket in buckets)
                groups.Add(MakeGroup(bucket.Key, bucket.ToList(), bucket.First().SizeBytes));
        }
        else
        {
            var parallelism = Parallelism(options.Folders);
            progress.Report($"Hashing with {parallelism} thread(s)…");
            var sampled = new ConcurrentDictionary<string, ConcurrentBag<DupFile>>();
            var hashed = 0;
            var problems = new ConcurrentBag<string>();

            Parallel.ForEach(buckets, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct }, bucket =>
            {
                var size = bucket.First().SizeBytes;
                foreach (var file in bucket)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        // Every file in the "empty" group looks identical to every other, so a listed size of 0 (which
                        // can be out of date) is confirmed with the file system before a file is put there.
                        var key = size == 0
                            ? FileOps.IsEmptyOnDisk(file.Path) ? "empty" : throw new IOException("it is not empty on disk; the listed size was out of date")
                            : Hasher.Sample(file.Path, size, ct);
                        sampled.GetOrAdd(size + ":" + key, _ => new ConcurrentBag<DupFile>()).Add(file);
                        var done = Interlocked.Increment(ref hashed);
                        if (done % 500 == 0) progress.Report($"Sampled {done:N0} of {outcome.Compared:N0} files…");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        problems.Add(file.Path + ": " + ex.Message);
                    }
                }
            });
            outcome.Hashed = hashed;
            foreach (var p in problems.Take(20)) outcome.Problems.Add(p);

            var survivors = sampled.Where(kv => kv.Value.Count > 1).ToList();
            if (options.Mode == DupMode.Partial)
            {
                foreach (var kv in survivors)
                {
                    var files = kv.Value.ToList();
                    groups.Add(MakeGroup(kv.Key, files, files[0].SizeBytes));
                }
            }
            else
            {
                var full = new ConcurrentDictionary<string, ConcurrentBag<DupFile>>();
                var fullProblems = new ConcurrentBag<string>();
                var read = 0;
                Parallel.ForEach(survivors, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct }, kv =>
                {
                    foreach (var file in kv.Value)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            var key = file.SizeBytes == 0
                                ? FileOps.IsEmptyOnDisk(file.Path) ? "empty" : throw new IOException("it is not empty on disk; the listed size was out of date")
                                : Hasher.Full(file.Path, options.Cryptographic, ct, file.SizeBytes);
                            full.GetOrAdd(file.SizeBytes + ":" + key, _ => new ConcurrentBag<DupFile>()).Add(file);
                            var done = Interlocked.Increment(ref read);
                            if (done % 200 == 0) progress.Report($"Read {done:N0} of {survivors.Sum(s => s.Value.Count):N0} files in full…");
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            fullProblems.Add(file.Path + ": " + ex.Message);
                        }
                    }
                });
                foreach (var p in fullProblems.Take(20)) outcome.Problems.Add(p);
                foreach (var kv in full.Where(k => k.Value.Count > 1))
                {
                    var files = kv.Value.ToList();
                    groups.Add(MakeGroup(kv.Key, files, files[0].SizeBytes));
                }
            }
        }

        // Hard links and reflinks: two names for one file on disk. Deleting one frees nothing, so mark them.
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            MarkSameFile(group);
            outcome.Links += group.LinkCount;
        }

        var band = 0;
        foreach (var group in groups.Where(g => g.DistinctCount > 1).OrderByDescending(g => g.ReclaimableBytes))
        {
            group.Band = band++ % 6;
            outcome.Groups.Add(group);
        }

        if (options.FindEmptyFolders) FindEmptyFolders(options, outcome, progress, ct);
        outcome.Elapsed = sw.Elapsed;
        progress.Report(outcome.Summary);
        return outcome;
    }

    private static DupGroup MakeGroup(string key, List<DupFile> files, long size)
    {
        var group = new DupGroup { Key = key, SizeBytes = size };
        foreach (var f in files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            f.GroupKey = key;
            f.Group = group;
            group.Files.Add(f);
        }
        return group;
    }

    /// <summary>Gives every row its file identity and flags the ones that are a second name for a file already listed.</summary>
    private static void MarkSameFile(DupGroup group)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in group.Files)
        {
            file.Identity ??= IndexNative.FileIdentity(file.Path);
            if (file.Identity is null) continue;
            if (!seen.Add(file.Identity)) file.IsSameFile = true;
        }
    }

    // ------------------------------------------------------------------ candidates
    private static List<DupFile> Gather(Options options, Outcome outcome, IProgress<string> progress, CancellationToken ct)
    {
        var files = new List<DupFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excluded = options.ExcludedFolders.Concat(DefaultExclusions(false)).Select(e => e.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var excludedNames = new HashSet<string>(DefaultExcludedNames, StringComparer.OrdinalIgnoreCase);

        foreach (var folder in options.Folders)
        {
            ct.ThrowIfCancellationRequested();
            // Before anything touches the folder: a drive that has stopped answering (or whose index has just been
            // found stalled) is skipped and reported, never walked, stat'ed or hashed.
            var root = RootOf(folder);
            if (root is not null)
            {
                FileIndexService.UsableIndex(root, out var dead);
                if (dead is not null)
                {
                    outcome.Problems.Add(folder + ": " + dead);
                    continue;
                }
            }
            if (!Directory.Exists(folder))
            {
                outcome.Problems.Add(folder + ": the folder is not there.");
                continue;
            }
            progress.Report("Listing " + folder + "…");
            foreach (var found in Enumerate(folder, excluded, options, outcome, progress, ct))
            {
                ct.ThrowIfCancellationRequested();
                var path = found.Path;
                // Anchored to a path boundary. A whole-volume index hands back every file, and a bare StartsWith
                // would pull C:\Documents2\… into a scan of C:\Doc.
                if (!IsUnder(path, folder)) continue;
                if (IsExcluded(path, excluded, excludedNames)) continue;
                if ((found.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (!options.IncludeHidden && (found.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                var name = Path.GetFileName(path);
                if (!options.Accepts(name, found.Size)) continue;
                if (!seen.Add(path)) continue;
                files.Add(new DupFile
                {
                    Path = path,
                    Name = name,
                    Folder = Path.GetDirectoryName(path) ?? "",
                    SizeBytes = found.Size,
                    Modified = found.Modified
                });
                if (files.Count % 25000 == 0) progress.Report($"{files.Count:N0} candidate file(s)…");
            }
        }
        return files;
    }

    /// <summary>The index when the folder sits on an indexed volume, a directory crawl otherwise.</summary>
    private static IEnumerable<FoundFile> Enumerate(string folder, List<string> excluded, Options options, Outcome outcome,
        IProgress<string> progress, CancellationToken ct)
    {
        var root = RootOf(folder);
        string? dead = null;
        var index = root is null ? null : FileIndexService.UsableIndex(root, out dead);
        if (dead is not null)
        {
            outcome.Problems.Add(folder + ": " + dead);
            return Enumerable.Empty<FoundFile>();
        }
        if (index is { Mode: IndexMode.Mft })
        {
            outcome.UsedIndex = true;
            progress.Report($"Using the NTFS index for {root} ({index.Count:N0} entries)…");
            return index.Files(excluded, ct);
        }
        return new CrawlFileEnumerator().Enumerate(folder, excluded, progress, ct);
    }

    /// <summary>The drive a folder is on, worked out from the path alone (no I/O), or null for a path that makes no sense.</summary>
    private static string? RootOf(string folder)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(folder));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> itself or sits under it.</summary>
    public static bool IsUnder(string path, string folder)
    {
        var root = folder.TrimEnd('\\');
        if (root.Length == 0) return false;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
        return path.Length == root.Length || path[root.Length] == '\\';
    }

    private static bool IsExcluded(string path, List<string> excluded, HashSet<string> names)
    {
        foreach (var e in excluded)
        {
            if (e.Length == 0) continue;
            if (path.Length > e.Length && path.StartsWith(e, StringComparison.OrdinalIgnoreCase) && path[e.Length] == '\\') return true;
        }
        foreach (var segment in path.Split('\\'))
            if (names.Contains(segment))
                return true;
        return false;
    }

    private static void FindEmptyFolders(Options options, Outcome outcome, IProgress<string> progress, CancellationToken ct)
    {
        progress.Report("Looking for empty folders…");
        var excluded = options.ExcludedFolders.Select(e => e.TrimEnd('\\')).ToList();
        var names = new HashSet<string>(DefaultExcludedNames, StringComparer.OrdinalIgnoreCase);
        foreach (var folder in options.Folders)
        {
            // Gather has already reported a drive that is not responding; it is not walked a second time here.
            if (VolumeHealth.IsDead(folder) || !Directory.Exists(folder)) continue;
            var stack = new Stack<string>();
            stack.Push(folder.TrimEnd('\\'));
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = stack.Pop();
                if (IsExcluded(dir + "\\", excluded, names)) continue;
                string[] subs;
                try
                {
                    subs = Directory.GetDirectories(dir);
                    if (subs.Length == 0 && Directory.GetFiles(dir).Length == 0 && !string.Equals(dir, folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        outcome.EmptyFolders.Add(new EmptyFolderItem
                        {
                            Path = dir,
                            Name = Path.GetFileName(dir),
                            Modified = Directory.GetLastWriteTime(dir)
                        });
                }
                catch
                {
                    continue;
                }
                foreach (var sub in subs)
                {
                    if (FileOps.IsReparsePoint(sub)) continue;
                    stack.Push(sub);
                }
            }
        }
    }

    /// <summary>One reader on a spinning disk, one per core on solid state: seeking is what costs on an HDD.</summary>
    public static int Parallelism(IEnumerable<string> folders)
    {
        var roots = folders.Select(f =>
        {
            try
            {
                return Path.GetPathRoot(Path.GetFullPath(f)) ?? "";
            }
            catch
            {
                return "";
            }
        }).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
            if (IndexNative.HasSeekPenalty(root))
                return 1;
        return Math.Max(2, Math.Min(Environment.ProcessorCount, 8));
    }

    // ==================================================================== keep one
    /// <summary>
    /// Picks the copy to keep in a group and returns the ones to remove. Files that are a second name for a file
    /// already in the group are never returned: deleting them frees nothing.
    /// </summary>
    public static List<DupFile> Surplus(DupGroup group, KeepRule rule, string preferredFolder)
    {
        var distinct = group.Files.Where(f => !f.IsSameFile).ToList();
        if (distinct.Count < 2) return new List<DupFile>();
        var keeper = Keeper(distinct, rule, preferredFolder);
        return distinct.Where(f => !ReferenceEquals(f, keeper)).ToList();
    }

    public static DupFile Keeper(List<DupFile> files, KeepRule rule, string preferredFolder) => rule switch
    {
        KeepRule.NewestCreated => files.OrderByDescending(f => f.Created).ThenBy(f => f.Path.Length).First(),
        KeepRule.OldestCreated => files.OrderBy(f => f.Created).ThenBy(f => f.Path.Length).First(),
        KeepRule.NewestModified => files.OrderByDescending(f => f.Modified).ThenBy(f => f.Path.Length).First(),
        KeepRule.OldestModified => files.OrderBy(f => f.Modified).ThenBy(f => f.Path.Length).First(),
        KeepRule.ShortestPath => files.OrderBy(f => f.Path.Length).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).First(),
        _ => files.OrderByDescending(f => preferredFolder.Length > 0 && f.Path.StartsWith(preferredFolder, StringComparison.OrdinalIgnoreCase))
            .ThenBy(f => f.Path.Length).First()
    };

    /// <summary>Fills creation times, which neither the index nor the crawl carries, for the rows about to be judged.</summary>
    public static void FillCreationTimes(IEnumerable<DupFile> files)
    {
        foreach (var f in files)
        {
            if (f.Created > DateTime.MinValue) continue;
            if (VolumeHealth.IsDead(f.Path)) continue; // a drive that has stopped answering is not asked
            try
            {
                f.Created = File.GetCreationTime(f.Path);
                if (f.Modified == DateTime.MinValue) f.Modified = File.GetLastWriteTime(f.Path);
            }
            catch
            {
            }
        }
    }

    public static string ModeText(DupMode mode) => mode switch
    {
        DupMode.NameAndSize => "Name and size — fast, and the only mode that can be wrong: two different files can share a name and a length.",
        DupMode.Full => "Full content — every byte of every candidate is read. The slowest and the most certain.",
        _ => "Partial content — same size, then the same hash of the first and last 64 KB. Wrong only if two files differ solely in the middle."
    };

    // ==================================================================== deleting
    public sealed class DeleteOutcome
    {
        public int Deleted { get; set; }
        public int Skipped { get; set; }
        public long Bytes { get; set; }
        public long RecycledBytes { get; set; }
        public string RunId { get; set; } = "";
        public List<string> Problems { get; } = new();

        public string Summary =>
            $"{Deleted:N0} file(s) removed, {Fmt.Bytes(Bytes - RecycledBytes)} reclaimed"
            + (RecycledBytes > 0 ? $" and {Fmt.Bytes(RecycledBytes)} moved to the Recycle Bin" : "")
            + (Skipped > 0 ? $", {Skipped} left alone" : "") + ".";
    }

    /// <summary>Removes the chosen copies through the shared safety rail.</summary>
    public static DeleteOutcome Delete(IReadOnlyList<DupFile> files, Options options, IProgress<string> progress, CancellationToken ct)
    {
        var outcome = new DeleteOutcome();
        // Before anything is removed: in every group losing a copy, a copy that stays must still be on disk and still be
        // what the scan compared. If it has been moved, deleted or edited since, the copies chosen for removal may be the
        // last of that content, so that whole group is left alone and reported.
        var keeperProblems = KeeperProblems(files);
        var run = FileOps.BeginRun(AppKey, options.DeleteMode, "Duplicate Finder — " + files.Count + " copy(s)");
        outcome.RunId = run.RunId;
        var n = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (file.IsSameFile)
            {
                outcome.Skipped++;
                outcome.Problems.Add(file.Path + ": this is a second name for a file already in the group, so it was left alone.");
                continue;
            }
            if (file.Group is not null && keeperProblems.TryGetValue(file.Group, out var keeperProblem))
            {
                outcome.Skipped++;
                outcome.Problems.Add(file.Path + ": left alone, because " + keeperProblem + ". Scan again before removing it.");
                ActionLog.Write(AppKey, "delete:skipped", file.Path, file.SizeBytes, keeperProblem);
                continue;
            }
            if (CleanRuleSet.Forbidden(file.Path) is { } why)
            {
                outcome.Skipped++;
                outcome.Problems.Add(file.Path + ": " + why);
                continue;
            }
            // Only if it is still the file the scan compared: same length and last-write time, read from the disk now.
            run.DeleteFileIfUnchanged(file.Path, file.SizeBytes, file.Modified);
            if (++n % 100 == 0) progress.Report($"Removed {n:N0} of {files.Count:N0}…");
        }
        run.Complete();
        outcome.Deleted = run.Deleted;
        outcome.Skipped += run.Skipped;
        outcome.Bytes = run.Bytes;
        outcome.RecycledBytes = run.RecycledBytes;
        foreach (var e in run.Errors.Take(10)) outcome.Problems.Add(e);
        ActionLog.Write(AppKey, "duplicates", files.Count + " file(s)", outcome.Bytes, outcome.Summary);
        return outcome;
    }

    /// <summary>
    /// The groups whose kept copy can no longer be vouched for, and why. The copies kept are the group's distinct files
    /// that are not being removed; at least one of them must still exist with the length and last-write time the scan
    /// saw. A group where every copy was chosen has nothing kept to check — that is the user's explicit decision, and
    /// the page warns about it before it gets here.
    /// </summary>
    private static Dictionary<DupGroup, string> KeeperProblems(IReadOnlyList<DupFile> files)
    {
        var chosen = new HashSet<DupFile>(files);
        var problems = new Dictionary<DupGroup, string>();
        foreach (var group in files.Select(f => f.Group).OfType<DupGroup>().Distinct())
        {
            var kept = group.Files.Where(f => !f.IsSameFile && !chosen.Contains(f)).ToList();
            if (kept.Count == 0) continue;
            string? first = null;
            var intact = false;
            foreach (var keeper in kept)
            {
                var why = KeeperMismatch(keeper);
                if (why is null)
                {
                    intact = true;
                    break;
                }
                first ??= "the copy being kept, " + keeper.Path + ", " + why;
            }
            if (!intact) problems[group] = first!;
        }
        return problems;
    }

    /// <summary>Why a kept copy is not the file the scan compared any more, or null when it still is.</summary>
    private static string? KeeperMismatch(DupFile keeper)
    {
        // A kept copy on a drive that has stopped answering cannot be vouched for, and is not asked.
        if (VolumeHealth.IsDead(keeper.Path)) return "is on a drive that is not responding";
        try
        {
            var info = new FileInfo(keeper.Path);
            if (!info.Exists) return "is no longer there";
            return FileOps.Run.Mismatch(info, keeper.SizeBytes, keeper.Modified) is { } why ? "has changed since the scan (" + why + ")" : null;
        }
        catch (Exception ex)
        {
            return "could not be checked (" + ex.Message + ")";
        }
    }

    /// <summary>
    /// Removes empty folders, deepest first so a folder emptied by the pass above it also goes. It goes through
    /// the same <see cref="FileOps"/> run as everything else, so it is logged and — inside your profile — lands in
    /// the Recycle Bin where it can be put back.
    /// </summary>
    public static (int removed, List<string> problems) DeleteEmptyFolders(IReadOnlyList<EmptyFolderItem> folders, Options options, CancellationToken ct)
    {
        var problems = new List<string>();
        var run = FileOps.BeginRun(AppKey, options.DeleteMode, "Duplicate Finder — " + folders.Count + " empty folder(s)");
        var asked = 0;
        foreach (var folder in folders.OrderByDescending(f => f.Path.Length))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (CleanRuleSet.Forbidden(folder.Path) is { } why)
                {
                    problems.Add(folder.Path + ": " + why);
                    continue;
                }
                if (!Directory.Exists(folder.Path)) continue;
                if (Directory.EnumerateFileSystemEntries(folder.Path).Any())
                {
                    problems.Add(folder.Path + ": something has been put in it since the scan.");
                    continue;
                }
                if (run.DeleteDirectory(folder.Path)) asked++;
            }
            catch (Exception ex)
            {
                problems.Add(folder.Path + ": " + ex.Message);
            }
        }
        run.Complete();
        problems.AddRange(run.Errors.Take(10));
        // Recycle-Bin removals are performed in one batch by Complete(), so count what actually went.
        var removed = folders.Count(f => !Directory.Exists(f.Path));
        return (Math.Min(removed, asked), problems);
    }

    // ==================================================================== settings
    public static List<string> SavedFolders() => AppSettingsStore.GetList(AppKey, "folders");

    public static void SaveFolders(IEnumerable<string> folders)
    {
        AppSettingsStore.SetList(AppKey, "folders", folders);
        AppSettingsStore.Save();
    }

    /// <summary>The quick adds offered when the folder list is empty.</summary>
    public static IEnumerable<(string label, string path)> QuickAdds()
    {
        foreach (var (label, folder) in new[]
                 {
                     ("Desktop", Environment.SpecialFolder.DesktopDirectory),
                     ("Documents", Environment.SpecialFolder.MyDocuments),
                     ("Pictures", Environment.SpecialFolder.MyPictures),
                     ("Music", Environment.SpecialFolder.MyMusic),
                     ("Videos", Environment.SpecialFolder.MyVideos)
                 })
        {
            string path;
            try
            {
                path = Environment.GetFolderPath(folder);
            }
            catch
            {
                continue;
            }
            if (path.Length > 0 && Directory.Exists(path)) yield return (label, path);
        }
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloads)) yield return ("Downloads", downloads);
    }
}
