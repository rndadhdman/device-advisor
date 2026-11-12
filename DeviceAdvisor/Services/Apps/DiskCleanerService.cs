using System.Diagnostics;
using System.IO;
using System.Text;
using DeviceAdvisor.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Apps;

/// <summary>Everything the Disk Cleaner does: resolve rules, size them, and carry them out through <see cref="FileOps"/>.</summary>
public static class DiskCleanerService
{
    public const string AppKey = "app-clean";

    /// <summary>What the settings drawer and the CLI both feed into a scan or a clean.</summary>
    public sealed class Options
    {
        public DeleteMode Mode { get; set; } = DeleteMode.RecycleBin;
        public bool RestorePointFirst { get; set; } = true;
        public List<string> ExcludedFolders { get; set; } = new();
        public List<string> ExcludedMasks { get; set; } = new();
        public List<string> KeptCookieDomains { get; set; } = new();
        public TimeSpan PerRuleBudget { get; set; } = TimeSpan.FromSeconds(6);
        public TimeSpan HandlerBudget { get; set; } = TimeSpan.FromSeconds(12);
        public bool IncludeHandlers { get; set; } = true;

        public static Options FromSettings()
        {
            var mode = AppSettingsStore.GetString(AppKey, "deleteMode", nameof(DeleteMode.RecycleBin));
            return new Options
            {
                Mode = Enum.TryParse<DeleteMode>(mode, true, out var m) ? m : DeleteMode.RecycleBin,
                RestorePointFirst = AppSettingsStore.GetBool(AppKey, "restorePointFirst", true),
                ExcludedFolders = AppSettingsStore.GetList(AppKey, "excludedFolders"),
                ExcludedMasks = AppSettingsStore.GetList(AppKey, "excludedMasks"),
                KeptCookieDomains = AppSettingsStore.GetList(AppKey, "keptCookieDomains"),
                IncludeHandlers = AppSettingsStore.GetBool(AppKey, "includeHandlers", true)
            };
        }

        public bool IsExcluded(string path)
        {
            foreach (var folder in ExcludedFolders)
            {
                if (folder.Length == 0) continue;
                if (path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ||
                    path.Equals(folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;
            }
            var name = Path.GetFileName(path);
            foreach (var mask in ExcludedMasks)
            {
                if (mask.Length == 0) continue;
                if (SearchQuery.Glob(name, mask)) return true;
            }
            return false;
        }
    }

    // ==================================================================== scan
    /// <summary>
    /// Resolves every rule to concrete paths and measures them. Sizing is time-boxed per rule, exactly like the
    /// Storage page's cleanup candidates, so a scan stays interactive on a full disk.
    /// </summary>
    public static void Scan(IReadOnlyList<CleanRule> rules, Options options, IProgress<string>? progress, CancellationToken ct)
    {
        var elevated = Elevation.IsElevated();
        var systemDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
        var handlers = options.IncludeHandlers ? VolumeCaches.Enumerate() : new List<VolumeCaches.Handler>();
        var done = 0;

        foreach (var rule in rules)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            progress?.Report($"Measuring {done} of {rules.Count}: {rule.Name}");
            rule.Hits.Clear();
            rule.SizeBytes = 0;
            rule.Files = 0;
            rule.Complete = true;
            rule.Unavailable = null;
            rule.Scanned = true;

            if (rule.NeedsAdmin && !elevated)
            {
                rule.Unavailable = "Administrator rights are required; restart Device Advisor as administrator to include this rule.";
                continue;
            }

            switch (rule.Method)
            {
                case CleanMethod.RecycleBin:
                    ScanRecycleBin(rule);
                    break;

                case CleanMethod.VolumeCache:
                    ScanHandler(rule, handlers, systemDrive + "\\", options.HandlerBudget);
                    break;

                case CleanMethod.Registry:
                    ScanRegistry(rule);
                    break;

                case CleanMethod.Command:
                    // A command rule resolves to a command line, not to paths, and how much it will free is only
                    // known once Windows has run it. Record the resolution so the rule is never silently blank.
                    foreach (var l in rule.Locations)
                    {
                        var line = (l.File + " " + l.Args).Trim();
                        l.Resolved.Add(line);
                        rule.Hits.Add(new CleanHit { Path = line, SizeBytes = 0, Complete = false, Location = l });
                    }
                    rule.Complete = false;
                    break;

                case CleanMethod.SqliteDelete:
                    ScanSqlite(rule, options, ct);
                    break;

                default:
                    ScanFiles(rule, options, ct);
                    break;
            }
        }
        progress?.Report($"Measured {rules.Count} rules.");
    }

    private static void ScanFiles(CleanRule rule, Options options, CancellationToken ct)
    {
        foreach (var location in rule.Locations)
        {
            location.Resolved.Clear();
            location.NotPresent = null;
            var root = CleanRuleSet.ResolveBase(location.Base);
            if (root is null)
            {
                location.NotPresent = "This device has no " + location.Base + " folder.";
                continue;
            }
            var expanded = CleanRuleSet.Expand(location);
            if (expanded.Count == 0)
            {
                location.NotPresent = "Not present: " + Path.Combine(root, location.Path);
                continue;
            }
            foreach (var path in expanded)
            {
                ct.ThrowIfCancellationRequested();
                var forbidden = CleanRuleSet.Forbidden(path);
                if (forbidden is not null)
                {
                    location.NotPresent = forbidden;
                    continue;
                }
                if (options.IsExcluded(path))
                {
                    location.NotPresent = "Excluded in settings.";
                    continue;
                }
                location.Resolved.Add(path);
                var (bytes, files, complete) = File.Exists(path)
                    ? (SafeLength(path), 1, true)
                    : StorageAnalysis.FolderSize(path, options.PerRuleBudget, ct, location.Pattern);
                rule.Hits.Add(new CleanHit { Path = path, SizeBytes = bytes, Files = files, Complete = complete, Location = location });
                rule.SizeBytes += bytes;
                rule.Files += files;
                if (!complete) rule.Complete = false;
            }
        }
        if (rule.Hits.Count == 0 && rule.Unavailable is null)
            rule.Unavailable = rule.Locations.Select(l => l.NotPresent).FirstOrDefault(n => n is not null) ?? "Nothing of this kind is present on this device.";
    }

    private static void ScanSqlite(CleanRule rule, Options options, CancellationToken ct)
    {
        foreach (var location in rule.Locations)
        {
            location.Resolved.Clear();
            location.NotPresent = null;
            var expanded = CleanRuleSet.Expand(location).Where(File.Exists).ToList();
            if (expanded.Count == 0)
            {
                location.NotPresent = "Not present: " + (CleanRuleSet.ResolveBase(location.Base) ?? location.Base) + "\\" + location.Path;
                continue;
            }
            foreach (var db in expanded)
            {
                ct.ThrowIfCancellationRequested();
                if (options.IsExcluded(db))
                {
                    location.NotPresent = "Excluded in settings.";
                    continue;
                }
                location.Resolved.Add(db);
                var size = SafeLength(db);
                rule.Hits.Add(new CleanHit { Path = db, SizeBytes = size, Files = 1, Location = location });
                rule.SizeBytes += size;
                rule.Files++;
            }
        }
        if (rule.Hits.Count == 0 && rule.Unavailable is null)
            rule.Unavailable = "This browser profile is not present on this device.";
        else if (LockedBy(rule) is { } owner)
            rule.Unavailable = owner + " is running and holds these databases open. Close it and scan again.";
    }

    private static void ScanRegistry(CleanRule rule)
    {
        var values = 0;
        foreach (var location in rule.Locations)
        {
            location.Resolved.Clear();
            location.NotPresent = null;
            using var key = OpenRegistry(location, false);
            if (key is null)
            {
                location.NotPresent = "Not present: " + location.Hive + "\\" + location.Path;
                continue;
            }
            location.Resolved.Add(location.Hive + "\\" + location.Path);
            try
            {
                values += location.RegMode == "subkeys" ? key.SubKeyCount : key.GetValueNames().Count(n => n.Length > 0);
            }
            catch
            {
            }
        }
        rule.Files = values;
        rule.SizeBytes = 0;
        if (rule.Hits.Count == 0 && values > 0)
            rule.Hits.Add(new CleanHit { Path = string.Join(", ", rule.Locations.SelectMany(l => l.Resolved)), Files = values });
        if (values == 0) rule.Unavailable = "There is nothing recorded here right now.";
    }

    private static void ScanRecycleBin(CleanRule rule)
    {
        var summary = RecycleBinService.Summary();
        var items = (int)Math.Min(int.MaxValue, summary.Items);
        rule.SizeBytes = summary.Bytes;
        rule.Files = items;
        rule.Hits.Add(new CleanHit { Path = "Recycle Bin (every drive)", SizeBytes = summary.Bytes, Files = items });
        if (items == 0) rule.Unavailable = "The Recycle Bin is already empty.";
    }

    private static void ScanHandler(CleanRule rule, List<VolumeCaches.Handler> handlers, string volume, TimeSpan budget)
    {
        foreach (var location in rule.Locations)
        {
            location.Resolved.Clear();
            location.NotPresent = null;
            var handler = handlers.FirstOrDefault(h => string.Equals(h.Key, location.Handler, StringComparison.OrdinalIgnoreCase));
            if (handler is null)
            {
                location.NotPresent = "Windows does not register a \"" + location.Handler + "\" cleanup handler on this device.";
                rule.Unavailable = location.NotPresent;
                continue;
            }
            location.Resolved.Add("VolumeCaches\\" + handler.Key + " → " + handler.Clsid);
            VolumeCaches.Size(handler, volume, budget);
            if (handler.Sized)
            {
                rule.SizeBytes += handler.SpaceUsed;
                rule.Hits.Add(new CleanHit { Path = handler.DisplayName, SizeBytes = handler.SpaceUsed, Files = 0, Location = location });
            }
            else
            {
                rule.Complete = false;
                rule.Hits.Add(new CleanHit { Path = handler.DisplayName, SizeBytes = 0, Complete = false, Location = location });
                if (handler.Problem is not null) location.NotPresent = handler.Problem;
            }
        }
    }

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return 0;
        }
    }

    private static RegistryKey? OpenRegistry(CleanLocation location, bool writable)
    {
        try
        {
            var baseKey = location.Hive.Equals("HKLM", StringComparison.OrdinalIgnoreCase) ? Registry.LocalMachine : Registry.CurrentUser;
            return baseKey.OpenSubKey(location.Path, writable);
        }
        catch
        {
            return null;
        }
    }

    // ==================================================================== browser locks
    /// <summary>
    /// The browsers whose profiles the SQLite rules touch, keyed by a fragment of the profile path rather than by
    /// the rule's id: what matters is whose database this is, not what the rule happens to be called. Each entry
    /// lists every process that holds that profile open — WebView2 shares Edge's profile machinery, and a running
    /// msedgewebview2.exe is just as fatal to a mid-flight DELETE as the browser itself.
    /// </summary>
    private static readonly (string pathFragment, string[] processes, string name)[] Browsers =
    {
        (@"\Microsoft\Edge\", new[] { "msedge", "msedgewebview2" }, "Microsoft Edge"),
        (@"\Microsoft\EdgeWebView\", new[] { "msedgewebview2", "msedge" }, "the Edge WebView2 runtime"),
        (@"\Google\Chrome\", new[] { "chrome" }, "Google Chrome"),
        (@"\BraveSoftware\", new[] { "brave" }, "Brave"),
        (@"\Vivaldi\", new[] { "vivaldi" }, "Vivaldi"),
        (@"\Opera Software\", new[] { "opera", "opera_gx" }, "Opera"),
        (@"\Mozilla\Firefox\", new[] { "firefox" }, "Firefox")
    };

    /// <summary>The browser holding a rule's databases open, or null when none of them is running.</summary>
    public static string? LockedBy(CleanRule rule)
    {
        var paths = rule.Hits.Select(h => h.Path)
            .Concat(rule.Locations.Select(l => l.Base + "\\" + l.Path))
            .ToList();
        foreach (var (fragment, processes, name) in Browsers)
        {
            if (!paths.Any(p => p.Contains(fragment, StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var process in processes)
            {
                try
                {
                    if (Process.GetProcessesByName(process).Length > 0) return name;
                }
                catch
                {
                }
            }
        }
        return null;
    }

    /// <summary>The honest test: can this process open the database for exclusive use right now?</summary>
    public static bool IsFileLocked(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ==================================================================== clean
    public sealed class CleanOutcome
    {
        public int RulesRun { get; set; }
        public int RulesSkipped { get; set; }

        /// <summary>Everything removed from where it was, including what only moved into the Recycle Bin.</summary>
        public long Bytes { get; set; }

        /// <summary>The part of <see cref="Bytes"/> that is in the Recycle Bin and still takes up disk space.</summary>
        public long RecycledBytes { get; set; }

        public int Files { get; set; }
        public List<string> Notes { get; } = new();
        public List<string> Problems { get; } = new();
        /// <summary>The first run of this clean that kept anything in the Backups folder; <see cref="BackupRunIds"/> lists them all.</summary>
        public string? BackupRunId { get; set; }

        /// <summary>Every run of this clean that kept something: the rules run and, when Slimming rules ran, theirs.</summary>
        public List<string> BackupRunIds { get; } = new();
        public string? RestorePoint { get; set; }

        /// <summary>
        /// Says what was actually reclaimed and what merely moved. Counting a file in the Recycle Bin as freed
        /// space would be a lie: it is still on the disk until the bin is emptied.
        /// </summary>
        public string Summary
        {
            get
            {
                var freed = Bytes - RecycledBytes;
                var head = RecycledBytes > 0 && freed > 0
                    ? $"{Fmt.Bytes(freed)} freed and {Fmt.Bytes(RecycledBytes)} moved to the Recycle Bin"
                    : RecycledBytes > 0
                        ? $"{Fmt.Bytes(RecycledBytes)} moved to the Recycle Bin (still on the disk until it is emptied)"
                        : $"{Fmt.Bytes(freed)} freed";
                return $"{head} from {RulesRun} rule(s), {Files:N0} item(s) removed"
                       + (RulesSkipped > 0 ? $", {RulesSkipped} skipped" : "") + ".";
            }
        }
    }

    /// <summary>The Slimming tab's key. Those rules remove Windows components and shared content, not caches.</summary>
    public const string SlimmingTab = "slimming";

    public static bool IsSlimming(CleanRule rule) => string.Equals(rule.Tab, SlimmingTab, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Runs the chosen rules. Under the default <see cref="DeleteMode.RecycleBin"/> mode, rule-based cleaning deletes
    /// system caches outright and sends files in your profile to the Recycle Bin: what the rules reach outside the
    /// profile (the Delivery Optimization cache, Windows Temp, Prefetch, CBS and DISM logs) is disposable, and copying
    /// it into the Backups folder first cost gigabytes per clean. Slimming rules remove Windows components and content
    /// in the Public profile instead, so they go through a run of their own that still copies out-of-profile files to
    /// the Restore Center first, as the advanced sweep does. An explicit Backup mode backs up every file either way,
    /// and the registry exports and browser databases a clean edits are kept in the run folder. Each run is one
    /// Restore Center entry, so a clean writes at most two.
    /// </summary>
    public static async Task<CleanOutcome> CleanAsync(IReadOnlyList<CleanRule> rules, Options options, IProgress<string> progress, CancellationToken ct)
    {
        var outcome = new CleanOutcome();
        if (rules.Count == 0)
        {
            outcome.Notes.Add("Nothing was selected.");
            return outcome;
        }

        if (options.RestorePointFirst && rules.Any(r => r.Safety != CleanSafety.Recommended || r.NeedsAdmin))
        {
            progress.Report("Creating a restore point first…");
            var rp = RestorePoints.Create("Device Advisor — Disk Cleaner");
            outcome.RestorePoint = rp.Message;
            outcome.Notes.Add(rp.Created ? rp.Message : "No restore point: " + rp.Message);
        }

        // Neither run creates anything on disk until it has something to keep.
        var slimCount = rules.Count(IsSlimming);
        var run = FileOps.BeginRun(AppKey, options.Mode, "Disk Cleaner — " + (rules.Count - slimCount) + " rule(s)",
            outsideProfile: DeleteMode.Permanent);
        var slimRun = FileOps.BeginRun(AppKey, options.Mode, "Disk Cleaner (Slimming) — " + slimCount + " rule(s)");
        var systemDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\";
        var handlers = VolumeCaches.Enumerate();
        var index = 0;

        // The Windows Update download folder belongs to services that hold it open. Stop them once, before the
        // loop, and only restart the ones that actually stopped.
        var stopped = new List<string>();
        var cancelled = false;
        try
        {
            if (rules.Any(r => r.Id == "slim-softwaredistribution"))
            {
                foreach (var service in new[] { "wuauserv", "bits", "cryptsvc", "dosvc" })
                {
                    progress.Report("Stopping " + service + "…");
                    var r = await ManagementService.ControlServiceAsync(service, "stop");
                    if (r.Ok) stopped.Add(service);
                    else outcome.Notes.Add(service + " could not be stopped: " + r.Message + " Files it holds open will be skipped.");
                }
            }

            foreach (var rule in rules)
            {
                ct.ThrowIfCancellationRequested();
                index++;
                progress.Report($"{index} of {rules.Count}: {rule.Name}");

                if (rule.NeedsAdmin && !Elevation.IsElevated())
                {
                    outcome.RulesSkipped++;
                    outcome.Problems.Add(rule.Name + ": administrator rights are required.");
                    continue;
                }

                var target = IsSlimming(rule) ? slimRun : run;
                try
                {
                    switch (rule.Method)
                    {
                        case CleanMethod.RecycleBin:
                            var before = RecycleBinService.Summary();
                            // On an STA thread of its own, as FileOps.RecycleMany does: the shell misbehaves on a pooled MTA thread.
                            var rc = FileOps.RunSta(EmptyRecycleBin);
                            if (rc)
                            {
                                outcome.Bytes += before.Bytes;
                                outcome.Files += (int)Math.Min(int.MaxValue, before.Items);
                                outcome.RulesRun++;
                                ActionLog.Write(AppKey, "empty-recycle-bin", "all drives", before.Bytes, "ok");
                            }
                            else
                            {
                                outcome.RulesSkipped++;
                                outcome.Problems.Add("The Recycle Bin could not be emptied.");
                                ActionLog.Write(AppKey, "empty-recycle-bin", "all drives", 0, "failed");
                            }
                            break;

                        case CleanMethod.VolumeCache:
                            var any = false;
                            foreach (var location in rule.Locations)
                            {
                                var handler = handlers.FirstOrDefault(h => string.Equals(h.Key, location.Handler, StringComparison.OrdinalIgnoreCase));
                                if (handler is null)
                                {
                                    outcome.Problems.Add(rule.Name + ": no such Windows handler.");
                                    continue;
                                }
                                handler.SpaceUsed = rule.Hits.FirstOrDefault(h => h.Location == location)?.SizeBytes ?? -1;
                                var r = VolumeCaches.Purge(handler, systemDrive, TimeSpan.FromMinutes(10));
                                outcome.Notes.Add(r.Message);
                                if (r.Ok)
                                {
                                    any = true;
                                    outcome.Bytes += Math.Max(0, handler.SpaceUsed);
                                }
                                else outcome.Problems.Add(r.Message);
                            }
                            if (any) outcome.RulesRun++; else outcome.RulesSkipped++;
                            break;

                        case CleanMethod.Command:
                            var command = rule.Locations.FirstOrDefault();
                            if (command is null || command.File.Length == 0)
                            {
                                outcome.RulesSkipped++;
                                break;
                            }
                            progress.Report(rule.Name + " — this can take several minutes…");
                            var cr = await ManagementService.RunAsync(command.File, command.Args, 3600, 3010);
                            ActionLog.Write(AppKey, "command", command.File + " " + command.Args, 0, cr.Ok ? "ok" : cr.Message);
                            outcome.Notes.Add(rule.Name + ": " + cr.Message);
                            if (cr.Ok) outcome.RulesRun++;
                            else
                            {
                                outcome.RulesSkipped++;
                                outcome.Problems.Add(rule.Name + ": " + cr.Message);
                            }
                            break;

                        case CleanMethod.Registry:
                            var removed = await CleanRegistryAsync(rule, target, outcome.Problems);
                            outcome.Files += removed;
                            if (removed > 0) outcome.RulesRun++; else outcome.RulesSkipped++;
                            break;

                        case CleanMethod.SqliteDelete:
                            var (rows, problem) = CleanSqlite(rule, options, target, progress, ct);
                            if (problem is not null)
                            {
                                outcome.RulesSkipped++;
                                outcome.Problems.Add(rule.Name + ": " + problem);
                            }
                            else
                            {
                                outcome.Files += rows;
                                outcome.RulesRun++;
                                outcome.Notes.Add(rule.Name + ": " + rows + " row(s) removed and the database compacted.");
                            }
                            break;

                        default:
                            // Files removed here are counted once, through the run's own totals, below.
                            CleanRuleFiles(rule, options, target, progress, ct);
                            outcome.RulesRun++;
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    outcome.RulesSkipped++;
                    outcome.Problems.Add(rule.Name + ": " + ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            throw;
        }
        finally
        {
            // On success and on cancellation alike: the services this clean stopped are started again, and every run
            // writes its manifest, so nothing already copied into Backups is left without one. A cancelled clean sends
            // nothing more to the Recycle Bin, and the cancellation itself still reaches the caller.
            stopped.Reverse();
            foreach (var service in stopped)
            {
                try
                {
                    progress.Report("Starting " + service + " again…");
                    var started = await ManagementService.ControlServiceAsync(service, "start");
                    if (!started.Ok) outcome.Problems.Add(service + " could not be started again: " + started.Message);
                }
                catch (Exception ex)
                {
                    outcome.Problems.Add(service + " could not be started again: " + ex.Message);
                }
            }

            foreach (var part in new[] { run, slimRun })
            {
                try
                {
                    part.Complete(recycleQueued: !cancelled);
                }
                catch (Exception ex)
                {
                    outcome.Problems.Add("The clean could not be finished cleanly: " + ex.Message);
                }
                outcome.Bytes += part.Bytes;
                outcome.RecycledBytes += part.RecycledBytes;
                outcome.Files += part.Deleted;
                if (part.HasBackupFolder) outcome.BackupRunIds.Add(part.RunId);
                foreach (var e in part.Errors.Take(10)) outcome.Problems.Add(e);
            }
            outcome.BackupRunId = outcome.BackupRunIds.FirstOrDefault();
            var stoppedAt = cancelled
                ? $"Cancelled after {index} of {rules.Count} rule(s) had started" +
                  (outcome.BackupRunIds.Count > 0 ? "; what was already backed up is in the Restore Center (" + string.Join(", ", outcome.BackupRunIds) + ")." : ".")
                : null;
            if (stoppedAt is not null) outcome.Problems.Add(stoppedAt);
            ActionLog.Write(AppKey, "clean", rules.Count + " rule(s)", outcome.Bytes, stoppedAt is null ? outcome.Summary : stoppedAt + " " + outcome.Summary);
        }
        return outcome;
    }

    private static void CleanRuleFiles(CleanRule rule, Options options, FileOps.Run run, IProgress<string> progress, CancellationToken ct)
    {
        foreach (var hit in rule.Hits)
        {
            ct.ThrowIfCancellationRequested();
            var path = hit.Path;
            var forbidden = CleanRuleSet.Forbidden(path);
            if (forbidden is not null) continue;

            if (File.Exists(path))
            {
                if (!options.IsExcluded(path) && !IsKeptByName(path)) run.DeleteFile(path);
                continue;
            }
            if (!Directory.Exists(path)) continue;
            if (FileOps.IsReparsePoint(path)) continue; // the rule's folder is itself a junction: leave it alone

            var pattern = hit.Location?.Pattern is { Length: > 0 } p ? p : "*";
            var recursive = hit.Location?.Recursive ?? true;
            // Walked with FileOps.EnumerateFiles, which never steps through a junction or symbolic link:
            // a cache folder redirected onto another drive must not be deleted at its real target.
            List<string> found;
            try
            {
                found = FileOps.EnumerateFiles(path, pattern, recursive).ToList();
            }
            catch
            {
                continue;
            }
            var n = 0;
            foreach (var f in found)
            {
                ct.ThrowIfCancellationRequested();
                if (options.IsExcluded(f) || IsKeptByName(f)) continue;
                if (CleanRuleSet.Forbidden(f) is not null) continue;
                run.DeleteFile(f);
                if (++n % 250 == 0) progress.Report($"{rule.Name}: {n:N0} files…");
            }
            // EmptyFolder also takes the now-empty sub-folders with it, leaving the folder itself in place.
            if (rule.Method == CleanMethod.EmptyFolder)
            {
                try
                {
                    foreach (var d in Directory.EnumerateDirectories(path).ToList())
                    {
                        if (options.IsExcluded(d) || CleanRuleSet.Forbidden(d) is not null) continue;
                        if (FileOps.IsReparsePoint(d)) continue;
                        try
                        {
                            // Not recursive: if something landed in it since the check above, the delete fails and
                            // the folder (and whatever is in it) stays.
                            if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d, false);
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            }
        }
    }

    /// <summary>
    /// Files that live inside a folder a rule empties but are not cache at all. The Quick Access pinned-folders
    /// list is one: it is a jump list by file type, and deleting it loses every folder the user pinned.
    /// </summary>
    private static readonly HashSet<string> AlwaysKeep = new(StringComparer.OrdinalIgnoreCase)
    {
        "f01b4d95cf55d32a.automaticDestinations-ms", // Quick Access: pinned and frequent folders
        "5f7b5f1e01b83767.automaticDestinations-ms"  // Quick Access: recent files shown in Explorer's Home
    };

    public static bool IsKeptByName(string path) => AlwaysKeep.Contains(Path.GetFileName(path));

    private static async Task<int> CleanRegistryAsync(CleanRule rule, FileOps.Run run, List<string> problems)
    {
        var removed = 0;
        foreach (var location in rule.Locations)
        {
            // No backup, no delete: the .reg export is the only way back for a registry change.
            var export = await ExportRegistryAsync(location, run).ConfigureAwait(false);
            if (!export.Ok)
            {
                problems.Add(rule.Name + ": " + location.Hive + "\\" + location.Path +
                             " was left alone because its backup export failed — " + export.Message);
                continue;
            }
            try
            {
                var baseKey = location.Hive.Equals("HKLM", StringComparison.OrdinalIgnoreCase) ? Registry.LocalMachine : Registry.CurrentUser;
                using var key = baseKey.OpenSubKey(location.Path, true);
                if (key is null) continue;
                if (location.RegMode == "subkeys")
                {
                    foreach (var name in key.GetSubKeyNames())
                    {
                        try
                        {
                            key.DeleteSubKeyTree(name, false);
                            removed++;
                        }
                        catch
                        {
                        }
                    }
                }
                else
                {
                    foreach (var name in key.GetValueNames().Where(n => n.Length > 0))
                    {
                        try
                        {
                            key.DeleteValue(name, false);
                            removed++;
                        }
                        catch
                        {
                        }
                    }
                }
                ActionLog.Write(AppKey, "registry:" + location.RegMode, location.Hive + "\\" + location.Path, 0, removed + " removed");
            }
            catch (Exception ex)
            {
                ActionLog.Write(AppKey, "registry:" + location.RegMode, location.Hive + "\\" + location.Path, 0, "failed: " + ex.Message);
            }
        }
        return removed;
    }

    /// <summary>
    /// Writes a .reg export of a key into the run's backup folder. Its result gates the delete: a registry
    /// change with no export behind it has no way back, so the location is left alone instead.
    /// </summary>
    private static Task<ActionResult> ExportRegistryAsync(CleanLocation location, FileOps.Run run) =>
        ExportRegistryKeyAsync(location.Hive, location.Path, run, AppKey);

    /// <summary>
    /// The same .reg export for any key ("HKCU" or "HKLM" plus a path), logged under <paramref name="app"/>; its result
    /// gates the delete. <see cref="FileOps.RestoreRun"/> merges these exports back. The caller says what it is about to
    /// delete with <paramref name="kind"/>:
    /// <see cref="RegistryExportKind.Contents"/> (the default) when the key itself stays and only values or sub-keys
    /// inside it go, as the Disk Cleaner's rules do: a restore always merges it back, since <c>reg import</c> only adds
    /// back what the export holds. <see cref="RegistryExportKind.WholeKey"/> when the key itself is deleted, as the
    /// Uninstaller's leftovers are: a restore without "replace" leaves the key alone if it exists again. The kind is
    /// recorded by folder: <c>&lt;run&gt;\registry</c> for contents, <c>&lt;run&gt;\registry\deleted-keys</c> for whole keys.
    /// </summary>
    public static async Task<ActionResult> ExportRegistryKeyAsync(string hive, string path, FileOps.Run run, string app,
        RegistryExportKind kind = RegistryExportKind.Contents)
    {
        try
        {
            var folder = FileOps.RegistryExportFolder(run.Folder, kind);
            Directory.CreateDirectory(folder);
            var file = RegistryExportFile(folder, hive, path);
            var target = hive.Equals("HKLM", StringComparison.OrdinalIgnoreCase) ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER";
            var r = await ManagementService.RunAsync("reg.exe", $"export \"{target}\\{path}\" \"{file}\" /y", 60).ConfigureAwait(false);
            // reg.exe can report success and still write nothing when the key has no values of its own.
            if (r.Ok && !File.Exists(file)) r = ActionResult.Failure("reg.exe wrote no export file.");
            ActionLog.Write(app, "registry-export", file, 0, r.Ok ? "ok" : r.Message);
            return r;
        }
        catch (Exception ex)
        {
            ActionLog.Write(app, "registry-export", hive + "\\" + path, 0, "failed: " + ex.Message);
            return ActionResult.FromException(ex);
        }
    }

    private static string Sanitize(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    /// <summary>The longest export name kept as it is; a longer key path is cut and given a hash, to stay under MAX_PATH.</summary>
    internal const int MaxExportName = 120;

    /// <summary>
    /// A file for one export that never replaces another export in the run. The name is the key path made safe for a
    /// file name; a long path is cut and given a hash of the full key, so the run folder stays under MAX_PATH. Two keys
    /// can still map to one name (<c>Foo\Bar</c> and <c>Foo_Bar</c>), and the same key can be exported twice in a run, so
    /// an existing file gets a numbered sibling instead of being overwritten: reg.exe's <c>/y</c> would otherwise
    /// throw away the earlier backup, which is the one that holds the state before the first change.
    /// </summary>
    internal static string RegistryExportFile(string folder, string hive, string path)
    {
        var name = Sanitize(hive + "_" + path);
        if (name.Length > MaxExportName)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes((hive + "\\" + path).ToUpperInvariant()));
            name = name[..(MaxExportName - 9)].TrimEnd('_', ' ', '.') + "~" + Convert.ToHexString(hash, 0, 4);
        }
        var file = Path.Combine(folder, name + ".reg");
        for (var n = 2; File.Exists(file); n++) file = Path.Combine(folder, $"{name} ({n}).reg");
        return file;
    }

    private static (int rows, string? problem) CleanSqlite(CleanRule rule, Options options, FileOps.Run run, IProgress<string> progress, CancellationToken ct)
    {
        var owner = LockedBy(rule);
        if (owner is not null)
            return (0, owner + " is running. Close it before cleaning its databases — deleting rows under a live browser corrupts the profile.");

        var total = 0;
        foreach (var hit in rule.Hits)
        {
            ct.ThrowIfCancellationRequested();
            var db = hit.Path;
            if (!File.Exists(db)) continue;
            if (IsFileLocked(db))
                return (total, "The database " + Path.GetFileName(db) + " is held open by another process.");

            var tables = hit.Location?.Tables ?? Array.Empty<string>();
            var conditional = hit.Location?.Where ?? new Dictionary<string, string>();
            if (tables.Length == 0 && conditional.Count == 0) continue;

            // Rows are edited in place, so the file itself is the only way back: copy it, and its write-ahead
            // log with it, into the run's backup before the first DELETE.
            if (!run.BackupOnly(db))
                return (total, Path.GetFileName(db) + " could not be copied to the backup folder, so it was left untouched.");
            foreach (var side in new[] { db + "-wal", db + "-shm" })
                if (File.Exists(side)) run.BackupOnly(side);

            try
            {
                progress.Report(rule.Name + ": " + Path.GetFileName(db) + "…");
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = db,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false
                }.ToString());
                connection.Open();

                var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var list = connection.CreateCommand())
                {
                    list.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
                    using var reader = list.ExecuteReader();
                    while (reader.Read()) present.Add(reader.GetString(0));
                }

                foreach (var table in tables)
                {
                    if (!present.Contains(table)) continue;
                    using var delete = connection.CreateCommand();
                    // Cookie domains the user chose to keep survive the delete.
                    if (table is "cookies" or "moz_cookies" && options.KeptCookieDomains.Count > 0)
                    {
                        var column = table == "cookies" ? "host_key" : "host";
                        var clauses = new List<string>();
                        for (var i = 0; i < options.KeptCookieDomains.Count; i++)
                        {
                            clauses.Add($"{column} NOT LIKE @d{i}");
                            delete.Parameters.AddWithValue("@d" + i, "%" + options.KeptCookieDomains[i] + "%");
                        }
                        delete.CommandText = $"DELETE FROM \"{table}\" WHERE " + string.Join(" AND ", clauses);
                    }
                    else delete.CommandText = $"DELETE FROM \"{table}\"";
                    total += delete.ExecuteNonQuery();
                }

                // Tables where only some rows go: Firefox stores bookmarks and history in moz_places together,
                // and a bookmarked page keeps foreign_count above zero, so the condition spares it.
                foreach (var (table, condition) in conditional)
                {
                    if (!present.Contains(table)) continue;
                    using var delete = connection.CreateCommand();
                    delete.CommandText = $"DELETE FROM \"{table}\" WHERE {condition}";
                    total += delete.ExecuteNonQuery();
                }

                using (var vacuum = connection.CreateCommand())
                {
                    vacuum.CommandText = "VACUUM";
                    vacuum.ExecuteNonQuery();
                }
                // Fold the write-ahead log back into the database and truncate it, so the deleted rows are
                // really gone and the -wal/-shm files left beside it are not mistaken for uncleaned data.
                using (var checkpoint = connection.CreateCommand())
                {
                    checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                    try
                    {
                        checkpoint.ExecuteNonQuery();
                    }
                    catch
                    {
                        // A database in rollback-journal mode has no WAL to checkpoint.
                    }
                }
                connection.Close();
                SqliteConnection.ClearAllPools();

                foreach (var side in new[] { db + "-wal", db + "-shm" })
                {
                    try
                    {
                        if (File.Exists(side) && new FileInfo(side).Length == 0) File.Delete(side);
                    }
                    catch
                    {
                    }
                }
                ActionLog.Write(AppKey, "sqlite", db, 0, total + " row(s), vacuumed and checkpointed");
            }
            catch (Exception ex)
            {
                ActionLog.Write(AppKey, "sqlite", db, 0, "failed: " + ex.Message);
                return (total, Path.GetFileName(db) + ": " + ex.Message);
            }
        }
        return (total, null);
    }

    private static bool EmptyRecycleBin()
    {
        try
        {
            return SHEmptyRecycleBin(IntPtr.Zero, null, 0x1 | 0x2 | 0x4) == 0;
        }
        catch
        {
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? root, uint flags);

    // ==================================================================== advanced (file-type) sweep
    /// <summary>The enumerator the advanced sweep uses. Swapped for the MFT index without touching this file's callers.</summary>
    public static IFileEnumerator Enumerator { get; set; } = new CrawlFileEnumerator();

    /// <summary>
    /// Folders the sweep never walks into: servicing stores, live application state, and — on every drive it is
    /// given, not only the system one — that drive's Recycle Bin and System Volume Information.
    /// </summary>
    public static IEnumerable<string> DefaultSweepExclusions(IEnumerable<string>? roots = null)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        yield return Path.Combine(windows, "WinSxS");
        yield return Path.Combine(windows, "System32");
        yield return Path.Combine(windows, "SysWOW64");
        yield return Path.Combine(windows, "servicing");
        yield return Path.Combine(windows, "assembly");
        yield return Path.Combine(windows, "SoftwareDistribution");
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        var systemDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\";
        foreach (var root in (roots ?? Enumerable.Empty<string>()).Append(systemDrive).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string drive;
            try
            {
                drive = Path.GetPathRoot(Path.GetFullPath(root)) ?? root;
            }
            catch
            {
                continue;
            }
            yield return Path.Combine(drive, "$Recycle.Bin");
            yield return Path.Combine(drive, "System Volume Information");
            yield return Path.Combine(drive, "$RECYCLE.BIN");
        }
    }

    /// <summary>Sweeps whole drives for the chosen file-type rules.</summary>
    public static List<CleanFile> Sweep(IReadOnlyList<string> drives, IReadOnlyList<SweepRule> rules, Options options,
        IProgress<string> progress, CancellationToken ct)
    {
        var results = new List<CleanFile>();
        if (rules.Count == 0 || drives.Count == 0) return results;
        var exclusions = DefaultSweepExclusions(drives).Concat(options.ExcludedFolders).ToList();

        foreach (var drive in drives)
        {
            ct.ThrowIfCancellationRequested();
            // Whichever enumerator is installed, a drive that has stopped answering is reported and never walked.
            FileIndexService.UsableIndex(drive, out var dead);
            if (dead is not null)
            {
                progress.Report(drive + ": " + dead);
                continue;
            }
            if (!Enumerator.CanEnumerate(drive, out var reason))
            {
                progress.Report(drive + ": " + reason);
                continue;
            }
            progress.Report("Sweeping " + drive + " with the " + Enumerator.Name + "…");
            foreach (var file in Enumerator.Enumerate(drive, exclusions, progress, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (options.IsExcluded(file.Path)) continue;
                if (CleanRuleSet.Forbidden(file.Path) is not null) continue;
                var name = Path.GetFileName(file.Path);
                foreach (var rule in rules)
                {
                    // A size of 0 from the index or a directory listing can be out of date: a file only counts as
                    // empty if the file system says so now. (The delete checks again, immediately before it acts.)
                    var match = rule.ZeroLengthOnly
                        ? file.Size == 0 && FileOps.IsEmptyOnDisk(file.Path)
                        : rule.Mask.Length == 0 || SearchQuery.Glob(name, rule.Mask);
                    if (!match) continue;
                    // The MFT index does not carry an access time. Reading one for every file on a volume would
                    // cost more than the sweep itself, so it is read here, for the handful that actually matched.
                    var accessed = file.Accessed;
                    if (accessed == DateTime.MinValue) IndexNative.StatFile(file.Path, out _, out _, out accessed, out _);
                    results.Add(new CleanFile
                    {
                        Name = name,
                        Path = file.Path,
                        Folder = Path.GetDirectoryName(file.Path) ?? "",
                        SizeBytes = file.Size,
                        Accessed = accessed,
                        Modified = file.Modified,
                        RuleId = rule.Id,
                        RuleName = rule.Name,
                        Safety = rule.Safety
                    });
                    break;
                }
                if (results.Count >= 200000)
                {
                    progress.Report("Stopped at 200,000 matches; narrow the rules or the drives.");
                    return results;
                }
            }
        }
        progress.Report($"{results.Count:N0} file(s) matched.");
        return results;
    }

    /// <summary>
    /// Deletes files the advanced sweep found, through the same safety rail as everything else. The sweep walks whole
    /// drives (other accounts' folders, USB sticks) for *.bak, *.old, ~$*, 0-byte files and masks the user added:
    /// user files, not caches. So it keeps the shared default: under the default mode a file outside the profile is
    /// copied to the Restore Center first.
    /// </summary>
    public static CleanOutcome CleanFiles(IReadOnlyList<CleanFile> files, Options options, IProgress<string> progress, CancellationToken ct)
    {
        var outcome = new CleanOutcome();
        var run = FileOps.BeginRun(AppKey, options.Mode, "Disk Cleaner (advanced) — " + files.Count + " file(s)");
        var n = 0;
        var cancelled = false;
        try
        {
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                if (CleanRuleSet.Forbidden(f.Path) is not null || options.IsExcluded(f.Path)) continue;
                // Only if it is still the file the sweep listed: same length (for the 0-byte rule, still empty) and, when
                // the sweep knew it, the same last-write time. Anything else is left alone and reported.
                run.DeleteFileIfUnchanged(f.Path, f.SizeBytes, f.Modified);
                if (++n % 200 == 0) progress.Report($"Removed {n:N0} of {files.Count:N0} files…");
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            throw;
        }
        finally
        {
            // On cancellation too: the manifest is written for whatever was already backed up, nothing more goes to
            // the Recycle Bin, and the cancellation still reaches the caller.
            try
            {
                run.Complete(recycleQueued: !cancelled);
            }
            catch (Exception ex)
            {
                outcome.Problems.Add("The clean could not be finished cleanly: " + ex.Message);
            }
            outcome.RulesRun = files.Select(f => f.RuleId).Distinct().Count();
            outcome.Files = run.Deleted;
            outcome.Bytes = run.Bytes;
            outcome.RecycledBytes = run.RecycledBytes;
            outcome.RulesSkipped = run.Skipped;
            if (run.HasBackupFolder)
            {
                outcome.BackupRunId = run.RunId;
                outcome.BackupRunIds.Add(run.RunId);
            }
            foreach (var e in run.Errors.Take(10)) outcome.Problems.Add(e);
            var stoppedAt = cancelled
                ? $"Cancelled after {n:N0} of {files.Count:N0} file(s)" +
                  (outcome.BackupRunId is not null ? "; what was already backed up is in the Restore Center (" + outcome.BackupRunId + ")." : ".")
                : null;
            if (stoppedAt is not null) outcome.Problems.Add(stoppedAt);
            ActionLog.Write(AppKey, "clean-advanced", files.Count + " file(s)", outcome.Bytes, stoppedAt is null ? outcome.Summary : stoppedAt + " " + outcome.Summary);
        }
        return outcome;
    }

    // ==================================================================== selection persistence
    public static void SaveSelection(IEnumerable<string> ruleIds, IEnumerable<string> sweepIds, IEnumerable<string> drives)
    {
        AppSettingsStore.SetList(AppKey, "selectedRules", ruleIds);
        AppSettingsStore.SetList(AppKey, "selectedSweep", sweepIds);
        AppSettingsStore.SetList(AppKey, "sweepDrives", drives);
        AppSettingsStore.Save();
    }

    public static List<string> SavedRules() => AppSettingsStore.GetList(AppKey, "selectedRules");

    public static List<string> SavedSweep() => AppSettingsStore.GetList(AppKey, "selectedSweep");

    public static List<string> SavedDrives() => AppSettingsStore.GetList(AppKey, "sweepDrives");

    /// <summary>The rules a fresh install starts with: everything marked Recommended.</summary>
    public static List<string> DefaultSelection() =>
        CleanRuleSet.Rules().Where(r => r.Safety == CleanSafety.Recommended && r.Tab == "common").Select(r => r.Id).ToList();

    /// <summary>The file-type rules a fresh install sweeps for: the Recommended ones.</summary>
    public static List<SweepRule> DefaultSweepSelection() =>
        CleanRuleSet.SweepRules().Where(s => s.Safety == CleanSafety.Recommended).ToList();

    // ==================================================================== headless run (--clean)
    /// <summary>The CLI path: scan the saved selection, clean it, and return one line for the log and a exit code.</summary>
    public static async Task<(int exitCode, string line)> RunHeadlessAsync(bool advanced, bool quiet, CancellationToken ct)
    {
        AppSettingsStore.Reload();
        var options = Options.FromSettings();
        var progress = new Progress<string>(m =>
        {
            if (!quiet) Console.WriteLine(m);
        });

        var saved = SavedRules();
        if (saved.Count == 0) saved = DefaultSelection();
        var rules = CleanRuleSet.Rules().Where(r => saved.Contains(r.Id)).ToList();
        Scan(rules, options, progress, ct);
        var runnable = rules.Where(r => r.Unavailable is null).ToList();
        var notApplicable = rules.Where(r => r.Unavailable is not null).ToList();
        var outcome = await CleanAsync(runnable, options, progress, ct);
        foreach (var r in notApplicable.Take(5)) outcome.Problems.Add(r.Name + ": " + r.Unavailable);

        if (advanced)
        {
            // A whole-drive sweep is never assumed. Without a selection saved from the app there is nothing to
            // say which file types the user meant, and guessing here would delete files nobody chose.
            var sweepIds = SavedSweep();
            var drives = SavedDrives();
            if (sweepIds.Count == 0 || drives.Count == 0)
            {
                var why = "--advanced did nothing: no file types" + (drives.Count == 0 ? " and no drives" : "") +
                          " are saved. Choose them on the Disk Cleaner page first.";
                outcome.Notes.Add(why);
                ActionLog.Write(AppKey, "cli", "--clean --advanced", 0, why);
                if (!quiet) Console.WriteLine(why);
            }
            else
            {
                var sweepRules = CleanRuleSet.SweepRules().Where(s => sweepIds.Contains(s.Id)).ToList();
                var found = Sweep(drives, sweepRules, options, progress, ct);
                var second = CleanFiles(found, options, progress, ct);
                outcome.Files += second.Files;
                outcome.Bytes += second.Bytes;
                outcome.RecycledBytes += second.RecycledBytes;
                outcome.RulesRun += second.RulesRun;
                foreach (var p in second.Problems) outcome.Problems.Add(p);
            }
        }

        var line = $"--clean{(advanced ? " --advanced" : "")}: {outcome.Summary}" +
                   (notApplicable.Count > 0 ? $" {notApplicable.Count} selected rule(s) did not apply here." : "") +
                   (outcome.Problems.Count > 0 ? " " + string.Join("; ", outcome.Problems.Take(3)) : "");
        ActionLog.Write(AppKey, "cli", advanced ? "--clean --advanced" : "--clean", outcome.Bytes, line);
        if (!quiet) Console.WriteLine(line);
        // A run that cleaned nothing because nothing applied is not a failure; one that could not run at all is.
        return (outcome.RulesRun == 0 && runnable.Count > 0 ? 1 : 0, line);
    }

    /// <summary>A dry run of the CLI: what it would do, without doing it. Used by the self-test.</summary>
    public static string DescribeHeadless(bool advanced)
    {
        AppSettingsStore.Reload();
        var saved = SavedRules();
        if (saved.Count == 0) saved = DefaultSelection();
        var options = Options.FromSettings();
        var sb = new StringBuilder();
        sb.Append("--clean").Append(advanced ? " --advanced" : "").Append(": ");
        sb.Append(saved.Count).Append(" rule(s), mode ").Append(options.Mode);
        sb.Append(", restore point ").Append(options.RestorePointFirst ? "on" : "off");
        if (advanced)
        {
            var sweep = SavedSweep();
            var drives = SavedDrives();
            sb.Append(sweep.Count == 0 || drives.Count == 0
                ? ", the sweep would do nothing: no file types or drives are saved"
                : $", sweep rules {sweep.Count} over {string.Join(" ", drives)}");
        }
        return sb.ToString();
    }
}
