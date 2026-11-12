using System.Diagnostics;
using System.IO;
using System.Text;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.ViewModels;
using DeviceAdvisor.ViewModels.Apps;
using Microsoft.Data.Sqlite;

namespace DeviceAdvisor.Services;

/// <summary>
/// The self-test for the native apps. Everything destructive here runs on a seeded temp tree the test creates and
/// removes; the only real files it ever touches are ones it wrote itself, and sizing of real caches is read-only.
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// Breadcrumb trail for the app tests. Every step goes to the diagnostic log before it runs, so a step that takes
    /// the process down with it (native COM, P/Invoke) is named there. DEVICEADVISOR_SELFTEST_TRACE=1 also appends it
    /// to a file in the temp folder, as before.
    /// </summary>
    private static void Step(string name)
    {
        Log.Info("selftest", name);
        if (Environment.GetEnvironmentVariable("DEVICEADVISOR_SELFTEST_TRACE") != "1") return;
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "deviceadvisor-selftest-trace.txt"),
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + name + Environment.NewLine);
        }
        catch
        {
        }
    }

    private static async Task AppsAsync(MainViewModel vm, bool elevated)
    {
        Step("rule data");
        RuleDataIntegrity();
        Step("rule dry run");
        RuleDryRun();
        Step("volume cache handlers");
        VolumeCacheHandlers();
        Step("process runner context");
        ProcessRunnerIgnoresCallerContext();
        Step("seeded clean round trip");
        await SeededCleanRoundTripAsync();
        Step("seeded registry clean");
        await SeededRegistryCleanAsync();
        Step("delete policy and guards");
        await PolicyAndGuardsAsync();
        Step("recycle round trip");
        RecycleRoundTrip();
        Step("locked database");
        await LockedDatabaseRefusalAsync();
        Step("schedule");
        ScheduleRoundTrip(elevated);
        Step("cli");
        CliDryRun();
        Step("force delete");
        await ForceDeleteAsync(vm, elevated);
        Step("table behaviour");
        TableBehaviour();
        Step("settings");
        SettingsRoundTrip();
        Step("logging");
        await LoggingAsync(vm);
        Step("app shell");
        AppShell(vm, elevated);
        Step("apps done");
    }

    // ================================================================== app settings
    /// <summary>
    /// apps.json round trip: a list and a bool are set, saved, read back from disk after the cache is dropped, and
    /// the file exists. The test's own key is removed again afterwards.
    /// </summary>
    private static void SettingsRoundTrip()
    {
        const string area = "Settings · round trip";
        const string app = "selftest-settings";
        var list = new[] { "alpha", "with space", "C:" + Path.DirectorySeparatorChar + "Temp" };
        try
        {
            AppSettingsStore.SetList(app, "list", list);
            AppSettingsStore.Set(app, "flag", true);
            AppSettingsStore.Save();
            var saveError = AppSettingsStore.LastSaveError;
            var exists = File.Exists(AppPaths.SettingsFile);
            AppSettingsStore.Reload();
            var readList = AppSettingsStore.GetList(app, "list");
            var readFlag = AppSettingsStore.GetBool(app, "flag", false);
            if (saveError is null && exists && readList.SequenceEqual(list) && readFlag)
                Pass(area, $"a list of {list.Length} and a bool were saved to {AppPaths.SettingsFile} and read back after a reload");
            else
                Fail(area, $"save error: {saveError ?? "none"}; file exists: {exists}; list read back: [{string.Join(", ", readList)}]; bool read back: {readFlag}");
        }
        catch (Exception ex)
        {
            Fail(area, "threw: " + ex.Message);
        }
        finally
        {
            AppSettingsStore.Remove(app);
            AppSettingsStore.Save();
        }
    }

    // ================================================================== the diagnostic log
    /// <summary>
    /// The log beside the exe: the file is where it should be (or the header says why not), the session header is
    /// there, a WARN reaches the disk after Flush, verbose round-trips, and the UI watchdog notices a 4 s block.
    /// </summary>
    private static async Task LoggingAsync(MainViewModel vm)
    {
        const string area = "Logging";
        var id = Guid.NewGuid().ToString("N")[..10];
        Log.Flush();
        var file = Log.CurrentFile;
        var exeLogs = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "", "logs");
        var text = Log.ReadShared(file);

        // 1. Where the file is.
        var besideExe = file.Length > 0 && string.Equals(Path.GetDirectoryName(file), exeLogs, StringComparison.OrdinalIgnoreCase);
        if (!Log.IsEnabled) Fail(area + " · file", "the log is not enabled in this session (no writable folder)");
        else if (!File.Exists(file)) Fail(area + " · file", "today's log file does not exist: " + file);
        else if (besideExe && !Log.IsFallback) Pass(area + " · file", "today's log is beside the exe: " + file);
        else if (Log.IsFallback && text.Contains("(FALLBACK: ", StringComparison.Ordinal))
            Pass(area + " · file", $"the folder beside the exe is not writable, so the log is in the fallback {file}, and the header says so");
        else Fail(area + " · file", $"the log is at {file}, which is neither beside the exe ({exeLogs}) nor a declared fallback");

        // 2. This process's session header.
        var pid = Environment.ProcessId;
        var banner = text.Split('\n').Select(l => l.TrimEnd('\r'))
            .LastOrDefault(l => l.StartsWith("==== Device Advisor ", StringComparison.Ordinal) && l.EndsWith("pid " + pid + " ====", StringComparison.Ordinal));
        var facts = new[] { "| session | Executable: ", "| session | Arguments: ", "| session | Elevated: ", "| session | Windows: ", "| session | Log file: " };
        var missing = facts.Where(f => !text.Contains(f, StringComparison.Ordinal)).ToList();
        if (banner is not null && missing.Count == 0) Pass(area + " · header", "session header present: " + banner);
        else Fail(area + " · header", banner is null ? "no ==== header line for pid " + pid : "header lines missing: " + string.Join(", ", missing));

        // 3. A WARN is on disk once Flush returns.
        var marker = "selftest-warn-" + id;
        Log.Warn("selftest", "Logging check " + marker);
        Log.Flush();
        text = Log.ReadShared(file);
        var warnLine = LogLineWith(text, marker);
        if (warnLine is not null && warnLine.Contains(" | WARN  | ", StringComparison.Ordinal) && warnLine.Contains(" | selftest | ", StringComparison.Ordinal))
            Pass(area + " · write", "Log.Warn reached the file after Log.Flush(): " + warnLine);
        else Fail(area + " · write", warnLine is null ? "the WARN marker was not in the file after Log.Flush()" : "the marker line is malformed: " + warnLine);

        // 4. Verbose on and off, at run time.
        var original = Log.Verbose;
        var onMarker = "selftest-debug-on-" + id;
        var offMarker = "selftest-debug-off-" + id;
        Log.Verbose = true;
        var readOn = Log.Verbose;
        Log.Debug("selftest", "Verbose check " + onMarker);
        Log.Verbose = false;
        var readOff = Log.Verbose;
        Log.Debug("selftest", "Verbose check " + offMarker);
        Log.Verbose = original;
        Log.Flush();
        text = Log.ReadShared(file);
        var onLine = LogLineWith(text, onMarker);
        if (readOn && !readOff && Log.Verbose == original && onLine is not null && onLine.Contains(" | DEBUG | ", StringComparison.Ordinal) && !text.Contains(offMarker, StringComparison.Ordinal))
            Pass(area + " · verbose", "Log.Verbose round-trips: a Debug line is written while it is on and dropped while it is off; restored to " + (original ? "on" : "off"));
        else Fail(area + " · verbose", $"read back on={readOn}, off={readOff}, restored={Log.Verbose == original}; debug-on line {(onLine is null ? "missing" : "present")}; debug-off line {(text.Contains(offMarker, StringComparison.Ordinal) ? "present" : "absent")}");

        // 5. The Diagnostics blade builds and offers what it should.
        try
        {
            var blade = BladeFactory.Diagnostics(vm);
            var labels = blade.AllActions.Select(a => a.Label).ToList();
            var wanted = new[] { "Open log file", "Open log folder", "Copy log path", "Verbose logging: " + (Log.Verbose ? "On" : "Off") };
            var absent = wanted.Where(w => !labels.Contains(w)).ToList();
            var sections = blade.Sections.Where(s => s.HasTitle).Select(s => s.Title!).ToList();
            if (absent.Count == 0 && sections.Contains("Log") && sections.Contains("Session"))
                Pass(area + " · blade", $"Diagnostics blade: sections {string.Join(", ", sections)}; actions {string.Join(", ", labels)}");
            else
                Fail(area + " · blade", "Diagnostics blade is missing " + string.Join(", ", absent.Concat(new[] { "Log", "Session" }.Where(s => !sections.Contains(s)))));
        }
        catch (Exception ex)
        {
            Fail(area + " · blade", "Diagnostics blade threw: " + ex.Message);
        }

        // 6. The UI watchdog.
        await WatchdogAsync(vm, file, area, id);
    }

    /// <summary>
    /// Blocks this (the UI) thread for 4 s and expects the watchdog to WARN while it is blocked and to say when it
    /// answers again. The window is not up in the self-test, so the watchdog is started here and stopped afterwards.
    /// </summary>
    private static async Task WatchdogAsync(MainViewModel vm, string file, string area, string id)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || !dispatcher.CheckAccess())
        {
            Skip(area + " · watchdog", "the self-test is not running on the UI thread, so it cannot block it");
            return;
        }

        var startedHere = !UiWatchdog.IsRunning;
        if (startedHere) UiWatchdog.Start(dispatcher, vm);
        try
        {
            var marker = "selftest-watchdog-" + id;
            Log.Info("selftest", "Watchdog check " + marker);
            await Task.Delay(1500); // let a probe or two go round while the thread is free

            // Block only once a probe is posted and waiting, so the stall it measures is the whole 4 s.
            var wait = Stopwatch.StartNew();
            while (!UiWatchdog.ProbePending && wait.ElapsedMilliseconds < 3000) Thread.Sleep(10);
            Thread.Sleep(4000);

            string? warn = null, again = null, snapshot = null;
            var deadline = Stopwatch.StartNew();
            while (deadline.ElapsedMilliseconds < 6000)
            {
                await Task.Delay(200); // gives the dispatcher back, so the waiting probe runs
                Log.Flush();
                var text = Log.ReadShared(file);
                var at = text.IndexOf(marker, StringComparison.Ordinal);
                if (at < 0) continue;
                var after = text[at..];
                warn = LogLineWith(after, "UI thread unresponsive for ");
                if (warn is null) continue;
                var tail = after[after.IndexOf(warn, StringComparison.Ordinal)..];
                snapshot = LogLineWith(tail, "| watchdog | Snapshot: ");
                again = LogLineWith(tail, "UI thread responsive again after ");
                if (again is not null) break;
            }

            if (warn is not null && again is not null && warn.Contains(" | WARN  | ", StringComparison.Ordinal))
                Pass(area + " · watchdog", "blocking the UI thread for 4 s logged \"" + MessageOf(warn) + "\"" +
                                           (snapshot is null ? "" : ", a snapshot") + ", then \"" + MessageOf(again) + "\"");
            else
                Fail(area + " · watchdog", warn is null
                    ? "no \"UI thread unresponsive\" WARN after blocking the UI thread for 4 s"
                    : "the WARN was logged (" + MessageOf(warn) + ") but no \"responsive again\" line followed");
        }
        finally
        {
            if (startedHere) UiWatchdog.Stop();
        }
    }

    /// <summary>The whole log line that contains <paramref name="needle"/>, or null.</summary>
    private static string? LogLineWith(string text, string needle)
    {
        var i = text.IndexOf(needle, StringComparison.Ordinal);
        if (i < 0) return null;
        var start = text.LastIndexOf('\n', i) + 1;
        var end = text.IndexOf('\n', i);
        return text[start..(end < 0 ? text.Length : end)].TrimEnd('\r');
    }

    /// <summary>The message part of a log line (after the category).</summary>
    private static string MessageOf(string line)
    {
        var parts = line.Split(" | ", 5);
        return parts.Length == 5 ? parts[4] : line;
    }

    // ================================================================== Force Delete
    private static async Task ForceDeleteAsync(MainViewModel vm, bool elevated)
    {
        BlockedPathGuard();
        await JunctionGuardAsync();
        ProtectedProcessGuard();
        await LockerFindAsync();
        await CloseHandlePathAsync(elevated);
        await TakeOwnershipPathAsync(elevated);
        RebootDeferral(elevated);
        FolderRecursionAndModes();
        CliDryRunForceDelete();
        ForceDeleteShell(vm);
        Step("driver finder");
        DriverFinderTests(vm);
    }

    // ---- the hard block list ----------------------------------------------
    private static void BlockedPathGuard()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        var system32 = Path.Combine(windows, "System32");
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\');
        var drive = Path.GetPathRoot(windows) ?? "C:\\";

        var mustBlock = new (string label, string path)[]
        {
            ("System32", system32),
            ("System32\\drivers", Path.Combine(system32, "drivers")),
            ("WinSxS", Path.Combine(windows, "WinSxS")),
            ("the Windows folder", windows),
            ("a running OS binary", Path.Combine(windows, "explorer.exe")),
            ("Program Files", programFiles),
            ("a drive root", drive),
            (".. traversal into System32", Path.Combine(system32, "..", "System32", "drivers")),
            ("a trailing dot on System32", system32 + "."),
            ("a trailing space on System32", system32 + " "),
            ("a \\\\?\\ prefix on System32", @"\\?\" + system32),
            ("an 8.3 short name for Program Files", Path.Combine(drive, "PROGRA~1")),
            ("a UNC path", @"\\server\share\payload.dll"),
            // A second Windows / Program Files on ANOTHER drive (a mounted VHD or dual-boot volume): name-based, so
            // the drive need not exist for the guard to refuse it.
            ("Windows on another drive", @"D:\Windows\System32\drivers\x.sys"),
            ("Program Files on another drive", @"E:\Program Files\Something\app.exe"),
            ("Program Files (x86) on another drive", @"E:\Program Files (x86)\Something\app.exe"),
            ("WinSxS on another drive", @"D:\WinSxS\whatever")
        };

        var leaked = new List<string>();
        foreach (var (label, path) in mustBlock)
            if (ForceDeleteService.Blocked(path, allowUnc: false) is null) leaked.Add(label + " (" + path + ")");

        if (leaked.Count == 0)
            Pass("Force Delete · blocks", $"all {mustBlock.Length} protected paths are refused, and the .., 8.3, trailing-dot/space and \\\\?\\ tricks are normalised away first");
        else
            Fail("Force Delete · blocks", "these were NOT blocked: " + string.Join(", ", leaked));

        // A UNC path is allowed only when the setting is on.
        var uncOff = ForceDeleteService.Blocked(@"\\server\share\x.tmp", allowUnc: false);
        var uncOn = ForceDeleteService.Blocked(@"\\server\share\x.tmp", allowUnc: true);
        if (uncOff is not null && (uncOn is null || !uncOn.Contains("UNC"))) Pass("Force Delete · blocks", "a UNC path is refused by default and permitted only when \u201cAllow network paths\u201d is on");
        else Fail("Force Delete · blocks", $"UNC gating wrong: off={uncOff ?? "allowed"}, on={uncOn ?? "allowed"}");

        // An ordinary temp file is not blocked.
        var ok = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-fd-ok-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        if (ForceDeleteService.Blocked(ok, false) is null) Pass("Force Delete · blocks", "an ordinary temp path is not blocked");
        else Fail("Force Delete · blocks", "an ordinary temp path was blocked in error");
    }

    // ---- junction / symbolic-link guard -----------------------------------
    private static async Task JunctionGuardAsync()
    {
        var dir = TempDir("fd-junction");
        var linkParent = Path.Combine(dir, "links");
        var treeRoot = Path.Combine(dir, "tree");
        var seededTarget = Path.Combine(dir, "precious-target");
        try
        {
            Directory.CreateDirectory(linkParent);
            Directory.CreateDirectory(seededTarget);
            var precious = Path.Combine(seededTarget, "precious.txt");
            File.WriteAllText(precious, "must survive: reached only through a junction");

            // (a) A junction that points AT a protected system folder must be refused on the strength of its target.
            var system32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
            var sysLink = Path.Combine(linkParent, "innocent-name");
            var mk1 = await ManagementService.RunAsync("cmd.exe", $"/d /c mklink /J \"{sysLink}\" \"{system32}\"", 30);
            if (!Directory.Exists(sysLink))
            {
                Skip("Force Delete · junction guard", "a directory junction could not be created here (" + mk1.Message.Split('\n')[0] + ")");
            }
            else
            {
                var reason = ForceDeleteService.Blocked(sysLink, allowUnc: false);
                if (reason is not null && reason.Contains("junction", StringComparison.OrdinalIgnoreCase))
                    Pass("Force Delete · junction guard", "a junction whose target is System32 is refused by its resolved target, not its name: " + reason);
                else
                    Fail("Force Delete · junction guard", "a junction into System32 was NOT blocked (reason=" + (reason ?? "allowed") + ")");
                try { Directory.Delete(sysLink); } catch { } // removes the link only, never System32
                if (Directory.Exists(system32)) Pass("Force Delete · junction guard", "removing the junction left its System32 target untouched");
                else Fail("Force Delete · junction guard", "removing the junction damaged System32");
            }

            // (b) A tree that CONTAINS a junction to a seeded folder must delete nothing inside the target.
            Directory.CreateDirectory(Path.Combine(treeRoot, "sub"));
            File.WriteAllText(Path.Combine(treeRoot, "top.tmp"), "ordinary file in the tree");
            File.WriteAllText(Path.Combine(treeRoot, "sub", "mid.tmp"), "ordinary file in a sub-folder");
            var treeLink = Path.Combine(treeRoot, "sub", "linked");
            var mk2 = await ManagementService.RunAsync("cmd.exe", $"/d /c mklink /J \"{treeLink}\" \"{seededTarget}\"", 30);
            if (!Directory.Exists(treeLink))
            {
                Skip("Force Delete · junction guard", "the in-tree junction could not be created (" + mk2.Message.Split('\n')[0] + ")");
            }
            else
            {
                var r = ForceDeleteService.Delete(treeRoot, new ForceDeleteService.UnlockOptions { Recoverable = false, AllowReboot = false }, null, CancellationToken.None);
                var preciousSurvived = File.Exists(precious);
                var treeGone = !Directory.Exists(treeRoot);
                if (preciousSurvived)
                    Pass("Force Delete · junction guard", "force-deleting a tree that contains a junction removed the tree but nothing inside the junction's target (" + r.Message + ")");
                else
                    Fail("Force Delete · junction guard", "the recursion deleted a file inside the junction target through the link");
                Info("Force Delete · junction guard", $"tree removed = {treeGone}; target file survived = {preciousSurvived}");
            }
        }
        catch (Exception ex)
        {
            Fail("Force Delete · junction guard", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            // Remove any junction links first so tidy-up cannot reach through them.
            foreach (var link in new[] { Path.Combine(linkParent, "innocent-name"), Path.Combine(treeRoot, "sub", "linked") })
                try { if (Directory.Exists(link)) Directory.Delete(link); } catch { }
            TryDeleteDir(dir);
        }
    }

    // ---- protected process guard ------------------------------------------
    private static void ProtectedProcessGuard()
    {
        var pid4 = Lockers.IsCriticalProcess(4, "System");
        var self = Lockers.IsCriticalProcess(Environment.ProcessId, Process.GetCurrentProcess().ProcessName);
        var csrss = Lockers.IsCriticalProcess(9999, "csrss");
        var lsass = Lockers.IsCriticalProcess(9998, "lsass.exe");
        var ordinary = Lockers.IsCriticalProcess(Environment.ProcessId + 1, "notepad");
        // PID 4 and the critical service names are protected; an arbitrary app name is not (the elevation gate and
        // the "can restart" flag decide the rest).
        if (pid4 && csrss && lsass && !ordinary)
            Pass("Force Delete · protected process", "PID 4 and critical services (csrss, lsass, services, winlogon\u2026) are refused for termination by name; an ordinary program is not");
        else
            Fail("Force Delete · protected process", $"pid4={pid4} csrss={csrss} lsass={lsass} ordinary={ordinary}");

        // The shared ProcessService.Kill must refuse the kernel and this process itself, whatever the caller passes.
        var killSystem = ProcessService.Kill(4, false);
        var killSelf = ProcessService.Kill(Environment.ProcessId, false);
        if (!killSystem.Ok && killSystem.Message.Contains("System processes", StringComparison.OrdinalIgnoreCase) &&
            !killSelf.Ok && killSelf.Message.Contains("itself", StringComparison.OrdinalIgnoreCase))
            Pass("Force Delete · protected process", "ProcessService.Kill refuses PID 4 (“" + killSystem.Message + "”) and this process itself — the shared kill path the blades use");
        else
            Fail("Force Delete · protected process", $"Kill guard weak: system=[ok={killSystem.Ok} {killSystem.Message}] self=[ok={killSelf.Ok} {killSelf.Message}]");

        // A lock held by this very process is marked self/protected, so step 3 can never end us.
        var dir = TempDir("fd-self");
        var file = Path.Combine(dir, "held-by-self.dat");
        try
        {
            File.WriteAllText(file, "held open by the self-test process");
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var locks = Lockers.Find(new[] { file }, TimeSpan.FromSeconds(20));
                var mine = locks.FirstOrDefault(l => l.Pid == Environment.ProcessId);
                if (mine is { IsSelf: true, IsProtected: true })
                    Pass("Force Delete · protected process", "a lock this process holds is reported as self and protected, so it is never ended");
                else if (mine is null)
                    Info("Force Delete · protected process", "the self-held lock was not enumerated in the budget; the self/critical guard is asserted above by name");
                else
                    Fail("Force Delete · protected process", $"a self-held lock was not protected: self={mine.IsSelf} protected={mine.IsProtected}");
            }
        }
        catch (Exception ex)
        {
            Fail("Force Delete · protected process", ex.Message);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // ---- Lockers finds the locker -----------------------------------------
    private static async Task LockerFindAsync()
    {
        // First: does the handle enumeration resolve THIS process's own open files? (also the Process-blade feature.)
        var selfDir = TempDir("fd-self-open");
        var selfFile = Path.Combine(selfDir, "held-by-self.dat");
        try
        {
            File.WriteAllText(selfFile, "held open by the self-test");
            using (new FileStream(selfFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                var mine = Lockers.OpenFilesOf(Environment.ProcessId, TimeSpan.FromSeconds(25));
                var target = Lockers.Normalize(selfFile);
                if (mine.Any(p => string.Equals(Lockers.Normalize(p), target, StringComparison.OrdinalIgnoreCase)))
                    Pass("Force Delete · Lockers (OpenFilesOf)", $"handle enumeration resolves this process's own open files ({mine.Count} found) — this drives the Process blade's “Files locked by this process”");
                else
                    Fail("Force Delete · Lockers (OpenFilesOf)", $"enumeration did not resolve a file this process holds open ({mine.Count} file(s) resolved for PID {Environment.ProcessId})");
            }
        }
        catch (Exception ex)
        {
            Fail("Force Delete · Lockers (OpenFilesOf)", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            TryDeleteDir(selfDir);
        }

        var dir = TempDir("fd-lock");
        var file = Path.Combine(dir, "locked-by-child.dat");
        Process? holder = null;
        try
        {
            File.WriteAllText(file, "held open exclusively by a child process");
            holder = StartHolder(file, "None");
            if (!await WaitLockedAsync(file)) { Skip("Force Delete · Lockers", "the child never took an exclusive handle"); return; }

            var rm = Lockers.FindViaRestartManager(new[] { file });
            var handles = Lockers.FindViaHandles(new[] { file }, TimeSpan.FromSeconds(25));

            var handleHit = handles.FirstOrDefault(l => l.Pid == holder!.Id);
            if (handleHit is not null)
                Pass("Force Delete · Lockers (handles)", $"handle enumeration found the child holding it: {handleHit.Describe()} \u2014 closeable={handleHit.CanCloseHandle}");
            else
                Fail("Force Delete · Lockers (handles)", $"handle enumeration did not find PID {holder!.Id} among {handles.Count} File-handle hit(s)");

            var rmHit = rm.FirstOrDefault(l => l.Pid == holder!.Id);
            if (rmHit is not null)
                Pass("Force Delete · Lockers (Restart Manager)", $"Restart Manager named the child: {rmHit.FriendlyName} (PID {rmHit.Pid}, {rmHit.AppType}), can restart = {rmHit.CanRestart}");
            else
                Info("Force Delete · Lockers (Restart Manager)", $"Restart Manager did not report PID {holder!.Id} for a raw FileStream handle on this run; handle enumeration is the reliable fallback and found it");

            // Once the child exits, the file is deletable normally.
            KillHolder(holder);
            for (var i = 0; i < 25 && ForceDeleteService.IsLocked(file); i++) await Task.Delay(200);
            try { File.Delete(file); } catch { }
            if (!File.Exists(file)) Pass("Force Delete · Lockers", "after the child exited, the file deleted normally");
            else Fail("Force Delete · Lockers", "the file was still not deletable after the child exited");
        }
        catch (Exception ex)
        {
            Fail("Force Delete · Lockers", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            KillHolder(holder);
            TryDeleteDir(dir);
        }
    }

    // ---- close-handle path -------------------------------------------------
    private static async Task CloseHandlePathAsync(bool elevated)
    {
        var dir = TempDir("fd-close");
        var file = Path.Combine(dir, "shareable-lock.dat");
        Process? holder = null;
        try
        {
            File.WriteAllText(file, "held with a shareable-but-locking handle");
            holder = StartHolder(file, "Read"); // FileShare.Read still blocks delete (no FILE_SHARE_DELETE)
            if (!await WaitLockedAsync(file)) { Skip("Force Delete · close handle", "the child never took a handle"); return; }

            var locks = Lockers.Find(new[] { file }, TimeSpan.FromSeconds(25));
            var closeable = locks.FirstOrDefault(l => l is { CanCloseHandle: true, IsProtected: false } && l.Pid == holder!.Id);
            if (closeable is null)
            {
                Skip("Force Delete · close handle", "no closeable handle to the child was found (the code path is exercised via the pipeline; DUPLICATE_CLOSE_SOURCE may be restricted here)");
                return;
            }

            var close = Lockers.CloseHandle(closeable);
            if (!close.Ok)
            {
                Skip("Force Delete · close handle", "closing the child's handle was refused" + (elevated ? "" : " (may need administrator rights)") + ": " + close.Message);
                return;
            }
            for (var i = 0; i < 20 && ForceDeleteService.IsLocked(file); i++) await Task.Delay(150);
            try { File.Delete(file); } catch { }
            if (!File.Exists(file)) Pass("Force Delete · close handle", "step 2 closed the remote handle (DUPLICATE_CLOSE_SOURCE) and the delete then succeeded");
            else Fail("Force Delete · close handle", "the handle was closed but the file was still locked");
        }
        catch (Exception ex)
        {
            Fail("Force Delete · close handle", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            KillHolder(holder);
            TryDeleteDir(dir);
        }
    }

    // ---- take ownership / DACL reset --------------------------------------
    private static async Task TakeOwnershipPathAsync(bool elevated)
    {
        var dir = TempDir("fd-own");
        var file = Path.Combine(dir, "access-denied.dat");
        try
        {
            File.WriteAllText(file, "a file whose permissions are reset by take-ownership");

            // Dry run: the attribute-clear + privilege-enable + SetNamedSecurityInfo/SetEntriesInAcl plan is built.
            // This is the assertion the plan requires whether or not the owner change needs elevation.
            var dry = ForceDeleteService.TakeOwnership(file, new ForceDeleteService.UnlockOptions { DryRun = true }, null, CancellationToken.None);
            var plan = dry.Message;
            var built = plan.Contains("SeTakeOwnershipPrivilege") && plan.Contains("SeRestorePrivilege") &&
                        plan.Contains("SetEntriesInAcl") && plan.Contains("SetNamedSecurityInfo") && plan.Contains("Administrators");
            if (built) Pass("Force Delete · take ownership", "the owner-changer plan is built exactly: " + plan);
            else Fail("Force Delete · take ownership", "the dry-run plan did not name the expected APIs: " + plan);

            // Give the file a deny-Everyone DACL, then run the real reset. The owner keeps implicit WRITE_DAC, so the
            // attribute-clear and the SetEntriesInAcl + SetNamedSecurityInfo DACL rebuild run even for a standard user.
            await ManagementService.RunAsync("icacls.exe", $"\"{file}\" /inheritance:r /deny *S-1-1-0:(F)", 30);
            var real = ForceDeleteService.TakeOwnership(file, new ForceDeleteService.UnlockOptions(), null, CancellationToken.None);
            if (real.Status == ForceDeleteStatus.OwnerChanged)
                Pass("Force Delete · take ownership", "the attribute-clear and DACL rebuild ran (SetEntriesInAcl + SetNamedSecurityInfo), replacing the deny ACE: " + real.Message);
            else if (!elevated)
                Skip("Force Delete · take ownership", "the DACL/owner reset needs administrator rights to complete: " + real.Message);
            else
                Fail("Force Delete · take ownership", "elevated, but the reset did not report OwnerChanged: " + real.Message);

            // Read the applied DACL back: it must grant the local Administrators group and must NOT grant Everyone
            // (S-1-1-0). A regression that granted Everyone would delete this test but be caught here.
            if (File.Exists(file))
            {
                var acl = (await ManagementService.RunAsync("icacls.exe", $"\"{file}\"", 20)).Message;
                var grantsAdmins = acl.Contains("Administrators", StringComparison.OrdinalIgnoreCase) || acl.Contains("S-1-5-32-544", StringComparison.OrdinalIgnoreCase);
                var grantsEveryone = acl.Contains("Everyone", StringComparison.OrdinalIgnoreCase) || acl.Contains("S-1-1-0", StringComparison.OrdinalIgnoreCase);
                if (grantsAdmins && !grantsEveryone)
                    Pass("Force Delete · take ownership", "the rebuilt DACL grants the Administrators group and does not grant Everyone (read back with icacls)");
                else
                    Fail("Force Delete · take ownership", $"rebuilt DACL wrong: grantsAdmins={grantsAdmins}, grantsEveryone={grantsEveryone} — {acl.Replace('\n', ' ')}");
            }

            // The reset granted the local Administrators group; making the file deletable by a plain standard user is
            // the elevated-only step, so assert deletability only when elevated.
            var gone = false;
            try { File.Delete(file); gone = !File.Exists(file); } catch { }
            if (gone)
                Pass("Force Delete · take ownership", "after the ownership/DACL reset the file was deletable again");
            else if (!elevated)
                Skip("Force Delete · take ownership", "making the reset file deletable by a standard user needs administrator rights (the reset grants the local Administrators group); the plan and the DACL rebuild are asserted above");
            else
                Fail("Force Delete · take ownership", "elevated, but the file was still not deletable after the reset: " + real.Message);
        }
        catch (Exception ex)
        {
            Fail("Force Delete · take ownership", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try { await ManagementService.RunAsync("icacls.exe", $"\"{file}\" /reset", 20); } catch { }
            TryDeleteDir(dir);
        }
    }

    // ---- reboot deferral ---------------------------------------------------
    private static void RebootDeferral(bool elevated)
    {
        var dir = TempDir("fd-reboot");
        var file = Path.Combine(dir, "delete-at-restart.dat");
        try
        {
            File.WriteAllText(file, "would be scheduled for deletion at the next restart");
            var before = ForceDeleteService.PendingDeletes().Count;

            // Dry run: the MoveFileEx(DELAY_UNTIL_REBOOT) plan and value shape are described, nothing is written.
            var (sched, detail) = ForceDeleteService.ScheduleDeleteOnReboot(file, dryRun: true);
            var afterDry = ForceDeleteService.PendingDeletes().Count;
            if (!sched && detail.Contains("MoveFileEx") && detail.Contains("PendingFileRenameOperations") && detail.Contains(@"\??\") && afterDry == before)
                Pass("Force Delete · reboot deferral", "the delete-at-restart path builds the MoveFileEx call and the \\??\\ + empty-target value shape; the dry run wrote nothing");
            else
                Fail("Force Delete · reboot deferral", $"dry run: sched={sched}, before={before}, after={afterDry}, detail={detail}");

            if (!elevated)
            {
                var (s2, d2) = ForceDeleteService.ScheduleDeleteOnReboot(file, dryRun: false);
                var after2 = ForceDeleteService.PendingDeletes().Count;
                if (!s2 && d2.Contains("administrator", StringComparison.OrdinalIgnoreCase) && after2 == before)
                    Pass("Force Delete · reboot deferral", "as a standard user nothing is written to PendingFileRenameOperations and the reason is stated: " + d2);
                else
                    Fail("Force Delete · reboot deferral", $"standard-user write guard failed: s={s2}, after={after2}, msg={d2}");
            }
            else
            {
                var (s3, _) = ForceDeleteService.ScheduleDeleteOnReboot(file, dryRun: false);
                var listed = ForceDeleteService.PendingDeletes().Any(p => string.Equals(Lockers.Normalize(p), Lockers.Normalize(file), StringComparison.OrdinalIgnoreCase));
                if (s3 && listed) Pass("Force Delete · reboot deferral", "elevated: the file was queued in PendingFileRenameOperations with the \\??\\ value shape");
                else Fail("Force Delete · reboot deferral", $"elevated schedule failed: scheduled={s3}, listed={listed}");
                var cancel = ForceDeleteService.CancelPending(file);
                var stillListed = ForceDeleteService.PendingDeletes().Any(p => string.Equals(Lockers.Normalize(p), Lockers.Normalize(file), StringComparison.OrdinalIgnoreCase));
                if (cancel.Ok && !stillListed) Pass("Force Delete · reboot deferral", "and \u201ccancel pending delete\u201d removed it again from PendingFileRenameOperations");
                else Fail("Force Delete · reboot deferral", "the pending delete could not be cancelled: " + cancel.Message);
            }
        }
        catch (Exception ex)
        {
            Fail("Force Delete · reboot deferral", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // ---- folder recursion + per-item mode ---------------------------------
    private static void FolderRecursionAndModes()
    {
        // Mode selection: an in-profile file recycles, an out-of-profile file is permanent.
        var profileFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "DeviceAdvisor-fd-mode-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        var outsideDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "DeviceAdvisor-fd-mode-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            File.WriteAllText(profileFile, "in profile");
            var inMode = ForceDeleteService.EffectiveMode(profileFile);
            var outMode = ForceDeleteService.EffectiveMode(Path.Combine(outsideDir, "x.tmp"));
            if (inMode == DeleteMode.RecycleBin && outMode == DeleteMode.Permanent)
                Pass("Force Delete · delete mode", "a file inside the profile defaults to the Recycle Bin; one outside it defaults to a permanent delete");
            else
                Fail("Force Delete · delete mode", $"in-profile={inMode}, out-of-profile={outMode}");
        }
        catch (Exception ex)
        {
            Fail("Force Delete · delete mode", ex.Message);
        }
        finally
        {
            try { File.Delete(profileFile); } catch { }
        }

        // Folder recursion on a seeded tree (permanent so nothing lands in the Recycle Bin).
        var root = TempDir("fd-tree");
        try
        {
            var a = Path.Combine(root, "a");
            var b = Path.Combine(root, "a", "b");
            Directory.CreateDirectory(b);
            File.WriteAllText(Path.Combine(root, "top.tmp"), "top");
            File.WriteAllText(Path.Combine(a, "mid.tmp"), "mid");
            File.WriteAllText(Path.Combine(b, "deep.tmp"), "deep");
            var r = ForceDeleteService.Delete(root, new ForceDeleteService.UnlockOptions { Recoverable = false, AllowReboot = false }, null, CancellationToken.None);
            if (r.Ok && !Directory.Exists(root))
                Pass("Force Delete · folder recursion", "a seeded 3-level tree was removed bottom-up: " + r.Message);
            else
                Fail("Force Delete · folder recursion", $"status={r.Status}, exists={Directory.Exists(root)}: {r.Message}");
        }
        catch (Exception ex)
        {
            Fail("Force Delete · folder recursion", ex.Message);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    // ---- CLI dry run -------------------------------------------------------
    private static void CliDryRunForceDelete()
    {
        var dir = TempDir("fd-cli");
        var file = Path.Combine(dir, "cli-dry-run.tmp");
        try
        {
            File.WriteAllText(file, "a seeded file for the CLI dry run");
            var seededCode = ForceDeleteService.RunHeadless(new[] { file }, takeOwnership: false, yes: false);
            var blocked = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var blockedCode = ForceDeleteService.RunHeadless(new[] { blocked }, takeOwnership: false, yes: false);

            var stillThere = File.Exists(file);
            if (seededCode != blockedCode && stillThere)
                Pass("Force Delete · CLI", $"--force-delete dry run returns distinct exit codes (seeded file = {seededCode}, blocked path = {blockedCode}) and deletes nothing without --yes");
            else
                Fail("Force Delete · CLI", $"seededCode={seededCode}, blockedCode={blockedCode}, seeded file still present={stillThere}");
            Info("Force Delete · CLI", "exit codes: 0 done, 2 blocked, 3 failed, 4 dry run (no --yes), 5 does not exist");
        }
        catch (Exception ex)
        {
            Fail("Force Delete · CLI", ex.Message);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // ---- the page + blades -------------------------------------------------
    private static void ForceDeleteShell(MainViewModel vm)
    {
        try
        {
            if (!AppCatalog.IsApp("app-unlock")) { Fail("Force Delete · shell", "app-unlock is not registered in the catalogue"); return; }
            if (vm.AppPage("app-unlock") is not ForceDeletePageViewModel page) { Fail("Force Delete · shell", "the page could not be created"); return; }

            var dir = TempDir("fd-shell");
            var file = Path.Combine(dir, "queued.tmp");
            var blocked = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "kernel32.dll");
            try
            {
                File.WriteAllText(file, "queued for the shell test");
                page.AddPaths(new[] { file, blocked, Path.Combine(dir, "missing.tmp") });
                var items = page.Items;
                var blockedItem = items.FirstOrDefault(i => i.Status == ForceDeleteStatus.Blocked);
                var missingItem = items.FirstOrDefault(i => i.Status == ForceDeleteStatus.DoesNotExist);
                var readyItem = items.FirstOrDefault(i => i.Status == ForceDeleteStatus.Ready);
                if (blockedItem is not null && missingItem is not null && readyItem is not null)
                    Pass("Force Delete · shell", $"queue triages on add: {items.Count} item(s) \u2014 a ready file, a blocked System32 path, and a missing path");
                else
                    Fail("Force Delete · shell", $"triage wrong: blocked={blockedItem is not null}, missing={missingItem is not null}, ready={readyItem is not null}");

                // The item blade: lock list, plan, and the three verbs.
                var row = page.Tabs[0].Table.Rows.FirstOrDefault(r => r.Tag == readyItem);
                var blade = row is null ? null : BladeFactory.FromAppRow(vm, page, row);
                var labels = blade?.AllActions.Select(a => a.Label).ToList() ?? new List<string>();
                var required = new[] { "Analyze", "Unlock & delete", "Take ownership (no delete)", "Remove from queue" };
                var missing = required.Where(x => !labels.Contains(x)).ToList();
                if (blade is not null && missing.Count == 0)
                    Pass("Force Delete · shell", $"the item blade offers: {string.Join(", ", labels)} ({blade.Groups.Count} topic group(s))");
                else
                    Fail("Force Delete · shell", "the item blade is missing: " + string.Join(", ", missing));

                var pending = BladeFactory.ForceDeletePending(vm, page);
                Pass("Force Delete · shell", "the pending-restart blade builds: " + pending.Subtitle);

                var order = AppCatalog.Apps.Select(a => a.Key).ToList();
                // The first five in this order; apps added later (the Uninstaller, Registry Health) come after them.
                if (order.Take(5).SequenceEqual(new[] { "app-clean", "app-search", "app-dupes", "app-unlock", "app-drivers" }))
                    Pass("Force Delete · shell", "nav order is Disk Cleaner, Quick Search, Duplicate Finder, Force Delete, Driver Finder");
                else
                    Fail("Force Delete · shell", "unexpected app order: " + string.Join(", ", order));
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }
        catch (Exception ex)
        {
            Fail("Force Delete · shell", ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ---- helpers -----------------------------------------------------------
    private static string TempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-" + tag + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    private static Process StartHolder(string file, string share) =>
        Process.Start(new ProcessStartInfo("powershell.exe",
            "-NoProfile -NonInteractive -Command \"$f=[System.IO.File]::Open('" + file.Replace("'", "''") + "','Open','ReadWrite','" + share + "'); Start-Sleep -Seconds 30; $f.Close()\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

    private static async Task<bool> WaitLockedAsync(string file)
    {
        for (var i = 0; i < 40; i++)
        {
            if (ForceDeleteService.IsLocked(file)) return true;
            await Task.Delay(250);
        }
        return false;
    }

    private static void KillHolder(Process? holder)
    {
        try { if (holder is { HasExited: false }) holder.Kill(true); } catch { }
    }

    // ------------------------------------------------------------------ rule data
    private static void RuleDataIntegrity()
    {
        if (CleanRuleSet.LoadError is { } error)
        {
            Fail("Disk Cleaner rules", "the embedded rule set did not load: " + error);
            return;
        }
        var rules = CleanRuleSet.Rules();
        if (rules.Count == 0)
        {
            Fail("Disk Cleaner rules", "the embedded rule set is empty");
            return;
        }

        var problems = new List<string>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rules)
        {
            if (r.Id.Length == 0) problems.Add("a rule has no id");
            else if (!ids.Add(r.Id)) problems.Add("duplicate id " + r.Id);
            if (r.Name.Length == 0) problems.Add(r.Id + ": no name");
            if (r.Description.Length < 20) problems.Add(r.Id + ": description too short to be useful");
            if (!CleanRuleSet.GroupOrder.Contains(r.Group)) problems.Add(r.Id + ": unknown group " + r.Group);
            if (r.Method is CleanMethod.DeleteFiles or CleanMethod.EmptyFolder or CleanMethod.SqliteDelete && r.Locations.Count == 0)
                problems.Add(r.Id + ": no locations");
            if (r.Method == CleanMethod.SqliteDelete && r.Locations.Any(l => l.Tables.Length == 0 && l.Where.Count == 0))
                problems.Add(r.Id + ": a SQLite location names no tables");
            if (r.Method == CleanMethod.VolumeCache && r.Locations.Any(l => l.Handler.Length == 0))
                problems.Add(r.Id + ": a handler rule names no handler");
        }

        // The one rule the plan is explicit about: nothing that loses a password, a bookmark or a cookie is Recommended.
        var wrong = rules.Where(r => r.Safety == CleanSafety.Recommended &&
                                     (r.Id.Contains("cookie") || r.Id.Contains("password") || r.Id.Contains("bookmark") ||
                                      r.Name.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
                                      r.Name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                                      r.Name.Contains("bookmark", StringComparison.OrdinalIgnoreCase))).ToList();
        if (wrong.Count > 0) Fail("Disk Cleaner rules", "cookies/passwords/bookmarks must never be Recommended: " + string.Join(", ", wrong.Select(r => r.Id)));
        else Pass("Disk Cleaner rules", "no cookie, password or bookmark rule is Recommended");

        // Nothing may point at a servicing store or Program Files.
        var forbidden = new List<string>();
        foreach (var r in rules.Where(r => r.Method is CleanMethod.DeleteFiles or CleanMethod.EmptyFolder))
        foreach (var l in r.Locations)
        {
            var root = CleanRuleSet.ResolveBase(l.Base);
            if (root is null) continue;
            var probe = Path.Combine(root, l.Path.Replace("*", "_"));
            if (CleanRuleSet.Forbidden(probe) is { } why) forbidden.Add(r.Id + " → " + probe + ": " + why);
        }
        if (forbidden.Count > 0) Fail("Disk Cleaner rules", "rules pointing at protected paths: " + string.Join(" | ", forbidden));
        else Pass("Disk Cleaner rules", "no file rule points inside WinSxS, System32, the servicing store or Program Files");

        var byGroup = string.Join(", ", CleanRuleSet.GroupOrder.Select(g => g + " " + rules.Count(r => r.Group == g)));
        if (problems.Count == 0) Pass("Disk Cleaner rules", $"{rules.Count} rules load cleanly ({byGroup}); {CleanRuleSet.SweepRules().Count} file-type sweep rules");
        else Fail("Disk Cleaner rules", string.Join(" | ", problems.Take(10)));
        Info("Disk Cleaner rules", $"safety split: {rules.Count(r => r.Safety == CleanSafety.Recommended)} Recommended, " +
                                   $"{rules.Count(r => r.Safety == CleanSafety.Optional)} Optional, {rules.Count(r => r.Safety == CleanSafety.Advanced)} Advanced; " +
                                   $"{rules.Count(r => r.NeedsAdmin)} need administrator rights");
    }

    /// <summary>Every rule must resolve to a concrete path list or say in words why it does not apply here.</summary>
    private static void RuleDryRun()
    {
        var rules = CleanRuleSet.Rules();
        var options = new DiskCleanerService.Options { PerRuleBudget = TimeSpan.FromMilliseconds(400), IncludeHandlers = false };
        var failures = new List<string>();
        int resolved = 0, notPresent = 0, adminBlocked = 0;
        var examples = new List<string>();

        foreach (var rule in rules)
        {
            try
            {
                DiskCleanerService.Scan(new[] { rule }, options, null, CancellationToken.None);
            }
            catch (Exception ex)
            {
                failures.Add(rule.Id + ": " + ex.GetType().Name + " " + ex.Message);
                continue;
            }
            if (rule.Unavailable is not null && rule.Unavailable.Contains("Administrator")) adminBlocked++;
            else if (rule.Hits.Count > 0) resolved++;
            else notPresent++;

            // Every location must end up with either a concrete path or a stated reason.
            foreach (var l in rule.Locations.Where(l => l.Resolved.Count == 0 && l.NotPresent is null))
                if (rule.Unavailable is null && rule.Method is not (CleanMethod.RecycleBin or CleanMethod.Command))
                    failures.Add(rule.Id + ": location \"" + l.Describe() + "\" neither resolved nor reported not-present");

            if (examples.Count < 10 && rule.Hits.Count > 0)
                examples.Add($"{rule.Id} → {rule.Hits.Count} path(s), {Fmt.Bytes(rule.SizeBytes)}, first: {rule.Hits[0].Path}");
        }

        if (failures.Count == 0)
            Pass("Disk Cleaner dry run", $"{rules.Count} rules resolved without an exception: {resolved} with something to clean, {notPresent} not present on this device, {adminBlocked} blocked for want of administrator rights");
        else
            Fail("Disk Cleaner dry run", string.Join(" | ", failures.Take(10)));
        foreach (var e in examples) Info("Disk Cleaner dry run · example", e);

        var unexplained = rules.Where(r => r.Hits.Count == 0 && r.Unavailable is null).ToList();
        if (unexplained.Count == 0) Pass("Disk Cleaner dry run", "every rule with nothing to clean says why");
        else Fail("Disk Cleaner dry run", "rules with no hits and no reason: " + string.Join(", ", unexplained.Select(r => r.Id)));
    }

    // ------------------------------------------------------------------ Windows' own handlers
    private static void VolumeCacheHandlers()
    {
        var handlers = VolumeCaches.Enumerate();
        if (handlers.Count == 0)
        {
            Fail("VolumeCaches", "no cleanup handler is registered under HKLM\\...\\Explorer\\VolumeCaches");
            return;
        }
        var volume = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\";
        int sized = 0, failed = 0;
        var lines = new List<string>();
        foreach (var h in handlers.Take(12))
        {
            Step("handler " + h.Key);
            VolumeCaches.Size(h, volume, TimeSpan.FromSeconds(8));
            if (h.Sized) sized++; else failed++;
            lines.Add($"{h.Key}: {(h.Sized ? Fmt.Bytes(h.SpaceUsed) : h.Problem ?? "not sized")}");
        }
        if (sized > 0) Pass("VolumeCaches", $"{handlers.Count} handlers registered; GetSpaceUsed succeeded for {sized} of the first {Math.Min(12, handlers.Count)} (no Purge is ever called here)");
        else Fail("VolumeCaches", $"{handlers.Count} handlers registered but none could be sized ({failed} failures)");
        foreach (var l in lines) Info("VolumeCaches · handler", l);
    }

    // ------------------------------------------------------------------ process runner and the caller's context
    /// <summary>
    /// ManagementService.RunAsync must never resume on the caller's context. Callers block on its result, and when the
    /// Disk Cleaner's registry export did that on the UI thread, the continuation queued behind the blocked thread and
    /// Clean hung for good. Here the caller blocks under a context that queues callbacks and never runs them, so an
    /// await without ConfigureAwait(false) hangs and the join times out. The child pings for about a second, so the
    /// first await always suspends instead of finding the process already gone.
    /// </summary>
    private static void ProcessRunnerIgnoresCallerContext()
    {
        const string area = "Process runner never resumes on the caller's context";
        const string arguments = "/c ping -n 2 127.0.0.1 >nul & echo ok";
        var context = new NeverRunsContext();
        ActionResult? result = null;
        Exception? error = null;
        long elapsedMs = -1;
        var worker = new Thread(() =>
        {
            var previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                var sw = Stopwatch.StartNew();
                // RunAsync's own 10 s timeout sits well inside the 20 s join: a slow child is reported as slow, not as a deadlock.
                result = ManagementService.RunAsync("cmd.exe", arguments, 10).GetAwaiter().GetResult();
                elapsedMs = sw.ElapsedMilliseconds;
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        })
        {
            IsBackground = true, // a runner that never returns must not keep the process alive
            Name = "selftest process runner"
        };
        worker.Start();
        if (!worker.Join(TimeSpan.FromSeconds(20)))
            Fail(area, $"cmd.exe {arguments} had not returned after 20 s while its caller blocked under a context that never runs callbacks " +
                       $"({context.Posted} queued): an await in RunAsync resumes on the caller's context, which deadlocks a blocked UI thread");
        else if (error is not null)
            Fail(area, "threw: " + error.GetType().Name + " " + error.Message);
        else if (result is not { Ok: true })
            Fail(area, $"cmd.exe {arguments} did not succeed within its 10 s timeout: " + (result?.Message ?? "no result"));
        else if (elapsedMs < 500)
            Fail(area, $"cmd.exe {arguments} returned after only {elapsedMs} ms, so no await had to suspend and the check proved nothing (ping -n 2 should take about 1 s)");
        else
            Pass(area, $"cmd.exe {arguments} returned '{result.Message}' after {elapsedMs} ms, so its awaits suspended, while the caller blocked under a context that never runs callbacks ({context.Posted} posted to it)");
    }

    /// <summary>A context that queues every posted callback and never runs one: a UI thread stuck in a wait.</summary>
    private sealed class NeverRunsContext : SynchronizationContext
    {
        private readonly List<SendOrPostCallback> _queued = new();

        public int Posted
        {
            get
            {
                lock (_queued) return _queued.Count;
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_queued) _queued.Add(d);
        }

        public override void Send(SendOrPostCallback d, object? state) =>
            throw new InvalidOperationException("This context never runs callbacks.");

        public override SynchronizationContext CreateCopy() => this;
    }

    // ------------------------------------------------------------------ seeded clean / restore round trip
    private static async Task SeededCleanRoundTripAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-cleaner-" + Guid.NewGuid().ToString("N")[..8]);
        var relative = Path.GetFileName(root);
        try
        {
            // ---- seed: one sample per method the cleaner uses -------------------
            var caches = Path.Combine(root, "cache");
            var jump = Path.Combine(root, "Recent", "AutomaticDestinations");
            var chromium = Path.Combine(root, "Chromium", "User Data", "Default");
            var firefox = Path.Combine(root, "Firefox", "Profiles", "abc.default", "cache2");
            var sweep = Path.Combine(root, "sweep");
            foreach (var d in new[] { caches, jump, chromium, firefox, sweep }) Directory.CreateDirectory(d);

            var expected = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            void Seed(string path, string content)
            {
                File.WriteAllText(path, content, Encoding.UTF8);
                expected[path] = File.ReadAllBytes(path);
            }

            Seed(Path.Combine(caches, "data_1"), "cache payload one");
            Seed(Path.Combine(caches, "data_2"), "cache payload two");
            Directory.CreateDirectory(Path.Combine(caches, "nested"));
            Seed(Path.Combine(caches, "nested", "deep.bin"), "nested cache payload");
            Seed(Path.Combine(jump, "1b4dd67f29cb1962.automaticDestinations-ms"), "jump list payload");
            Seed(Path.Combine(firefox, "entry-A"), "firefox cache2 entry");
            foreach (var mask in new[] { "a.tmp", "b.temp", "c.log", "d.bak", "e.old", "f.dmp", "g.chk", "h.gid", "~$doc.docx", "i.wbk", "MSI1234.LOG" })
                Seed(Path.Combine(sweep, mask), "sweep sample for " + mask);
            File.WriteAllBytes(Path.Combine(sweep, "empty.dat"), Array.Empty<byte>());

            // A real SQLite database shaped like a Chromium History file.
            var history = Path.Combine(chromium, "History");
            CreateHistoryDatabase(history);
            var rowsBefore = CountRows(history, "urls");

            // ---- rules that point at the seeded tree ---------------------------
            var cacheRule = SeedRule("selftest-cache", CleanMethod.EmptyFolder, new CleanLocation { Base = "Temp", Path = relative + "\\cache" });
            var jumpRule = SeedRule("selftest-jumplists", CleanMethod.DeleteFiles,
                new CleanLocation { Base = "Temp", Path = relative + "\\Recent\\AutomaticDestinations", Pattern = "*.automaticDestinations-ms", Recursive = false });
            var firefoxRule = SeedRule("selftest-cache2", CleanMethod.EmptyFolder,
                new CleanLocation { Base = "Temp", Path = relative + "\\Firefox\\Profiles\\*\\cache2" });
            var sqliteRule = SeedRule("selftest-history", CleanMethod.SqliteDelete,
                new CleanLocation { Base = "Temp", Path = relative + "\\Chromium\\User Data\\*\\History", Tables = new[] { "urls", "visits" } });

            var rules = new[] { cacheRule, jumpRule, firefoxRule, sqliteRule };
            var options = new DiskCleanerService.Options { Mode = DeleteMode.Backup, RestorePointFirst = false, IncludeHandlers = false };
            DiskCleanerService.Scan(rules, options, null, CancellationToken.None);

            var scanned = rules.Where(r => r.Hits.Count > 0).ToList();
            if (scanned.Count != 4)
                Fail("Seeded clean", "only " + scanned.Count + " of 4 seeded rules found their files: " +
                                     string.Join(", ", rules.Select(r => r.Id + "=" + r.Hits.Count)));
            else
                Pass("Seeded clean", $"4 seeded rules resolved to {rules.Sum(r => r.Hits.Count)} path(s), {Fmt.Bytes(rules.Sum(r => r.SizeBytes))} measured (glob expansion covered the browser-profile wildcard)");

            // Wildcard expansion specifically.
            if (firefoxRule.Hits.Any(h => h.Path.EndsWith("cache2", StringComparison.OrdinalIgnoreCase)))
                Pass("Seeded clean", "a * path segment expanded to the profile folder (Firefox\\Profiles\\*\\cache2)");
            else
                Fail("Seeded clean", "the * path segment did not expand to the seeded profile folder");

            // ---- clean to backup -----------------------------------------------
            var outcome = await DiskCleanerService.CleanAsync(rules, options, new Progress<string>(), CancellationToken.None);
            var fileRules = new[] { cacheRule, jumpRule, firefoxRule };
            var stillThere = expected.Keys.Where(File.Exists).Where(p => !p.Contains("sweep", StringComparison.OrdinalIgnoreCase)).ToList();
            if (stillThere.Count == 0)
                Pass("Seeded clean", $"everything the file rules matched is gone: {outcome.Files} item(s), {Fmt.Bytes(outcome.Bytes)} — backup run {outcome.BackupRunId}");
            else
                Fail("Seeded clean", "files survived the clean: " + string.Join(", ", stillThere.Take(5)));

            // SQLite: rows gone, file still a valid database.
            var rowsAfter = File.Exists(history) ? CountRows(history, "urls") : -1;
            if (rowsBefore > 0 && rowsAfter == 0)
                Pass("Seeded clean · SQLite", $"{rowsBefore} rows deleted from the seeded History database and it was vacuumed and reopened cleanly");
            else
                Fail("Seeded clean · SQLite", $"rows before {rowsBefore}, after {rowsAfter} (the database should still open and be empty)");

            // ---- restore from the manifest --------------------------------------
            if (outcome.BackupRunId is null)
            {
                Fail("Seeded restore", "the clean wrote no backup run, so nothing can be restored");
            }
            else
            {
                var run = FileOps.ListRuns(DiskCleanerService.AppKey).FirstOrDefault(r => r.RunId == outcome.BackupRunId);
                if (run is null)
                {
                    Fail("Seeded restore", "the backup run " + outcome.BackupRunId + " is not listed in the Restore Center");
                }
                else
                {
                    var restore = FileOps.RestoreRun(run, true, null, CancellationToken.None);
                    var mismatched = new List<string>();
                    var missing = new List<string>();
                    foreach (var (path, bytes) in expected)
                    {
                        if (path.Contains("sweep", StringComparison.OrdinalIgnoreCase)) continue;
                        if (path.EndsWith("History", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!File.Exists(path)) { missing.Add(path); continue; }
                        if (!File.ReadAllBytes(path).SequenceEqual(bytes)) mismatched.Add(path);
                    }
                    if (restore.Ok && missing.Count == 0 && mismatched.Count == 0)
                        Pass("Seeded restore", $"every backed-up file came back byte-identical ({run.Files} file(s), {Fmt.Bytes(run.SizeBytes)}). {restore.Message}");
                    else
                        Fail("Seeded restore", $"{missing.Count} missing, {mismatched.Count} different after restore. {restore.Message}");

                    var del = FileOps.DeleteRun(run);
                    if (del.Ok) Pass("Seeded restore", "the backup run was deleted from the Restore Center afterwards");
                    else Fail("Seeded restore", "the backup run could not be deleted: " + del.Message);
                }
            }

            // ---- the advanced sweep over the same tree ---------------------------
            var sweepRules = CleanRuleSet.SweepRules();
            var found = DiskCleanerService.Sweep(new[] { sweep }, sweepRules, new DiskCleanerService.Options(), new Progress<string>(), CancellationToken.None);
            var masksHit = found.Select(f => f.RuleId).Distinct().Count();
            if (found.Count >= 12 && found.Any(f => f.RuleId == "sweep-zero"))
                Pass("Advanced sweep", $"{found.Count} seeded files matched {masksHit} file-type rule(s), including the zero-byte rule, using the {DiskCleanerService.Enumerator.Name}");
            else
                Fail("Advanced sweep", $"only {found.Count} files matched {masksHit} rule(s); expected one per mask plus the zero-byte file");

            var permanently = DiskCleanerService.CleanFiles(found, new DiskCleanerService.Options { Mode = DeleteMode.Permanent },
                new Progress<string>(), CancellationToken.None);
            var left = Directory.Exists(sweep) ? Directory.GetFiles(sweep).Length : 0;
            if (left == 0) Pass("Advanced sweep", $"{permanently.Files} matched file(s) removed from the seeded tree ({Fmt.Bytes(permanently.Bytes)})");
            else Fail("Advanced sweep", left + " seeded file(s) were left behind");

            // ---- the guard rail --------------------------------------------------
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var guarded = new[]
            {
                Path.Combine(windows, "WinSxS", "anything"),
                Path.Combine(windows, "System32", "drivers"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Some App")
            };
            var unguarded = guarded.Where(p => CleanRuleSet.Forbidden(p) is null).ToList();
            if (unguarded.Count == 0) Pass("Guard rail", "WinSxS, System32 and Program Files are refused by FileOps' guard, whatever a rule says");
            else Fail("Guard rail", "these protected paths were not refused: " + string.Join(", ", unguarded));
        }
        catch (Exception ex)
        {
            Fail("Seeded clean", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
            catch
            {
            }
        }
    }

    private static CleanRule SeedRule(string id, CleanMethod method, CleanLocation location) => new()
    {
        Id = id,
        Group = "Windows",
        Name = "Self-test " + id,
        Description = "A rule the self-test built over its own seeded temp tree.",
        Safety = CleanSafety.Recommended,
        Method = method,
        Tab = "common",
        Locations = new List<CleanLocation> { location }
    };

    private static void CreateHistoryDatabase(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "CREATE TABLE urls (id INTEGER PRIMARY KEY, url TEXT, title TEXT, visit_count INTEGER);" +
            "CREATE TABLE visits (id INTEGER PRIMARY KEY, url INTEGER, visit_time INTEGER);" +
            "CREATE TABLE keyword_search_terms (keyword_id INTEGER, url_id INTEGER, term TEXT);" +
            "INSERT INTO urls (url, title, visit_count) VALUES ('https://example.invalid/a','A',3);" +
            "INSERT INTO urls (url, title, visit_count) VALUES ('https://example.invalid/b','B',1);" +
            "INSERT INTO visits (url, visit_time) VALUES (1, 1);" +
            "INSERT INTO visits (url, visit_time) VALUES (2, 2);";
        cmd.ExecuteNonQuery();
        connection.Close();
        SqliteConnection.ClearAllPools();
    }

    private static int CountRows(string path, string table)
    {
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM \"" + table + "\"";
            var n = Convert.ToInt32(cmd.ExecuteScalar());
            connection.Close();
            SqliteConnection.ClearAllPools();
            return n;
        }
        catch
        {
            return -1;
        }
    }

    // ------------------------------------------------------------------ seeded registry clean
    /// <summary>
    /// The Registry method on keys the test owns under HKCU\Software\DeviceAdvisor-SelfTest\&lt;id&gt;: a "values" rule
    /// clears one key's values and keeps its sub-key, a "subkeys" rule deletes another key's children and keeps its own
    /// values, each behind a .reg export in the run's registry folder, and the run reaches the Restore Center with a
    /// manifest. A key that does not exist cannot be exported, so its rule must be left alone. CleanAsync is awaited
    /// here on the dispatcher thread, as the headless --clean path does, so this is also the end-to-end regression test
    /// for the registry export that blocked on reg.exe and deadlocked that thread.
    /// </summary>
    private static async Task SeededRegistryCleanAsync()
    {
        const string area = "Seeded registry clean";
        const string parent = @"Software\DeviceAdvisor-SelfTest";
        var hkcu = Microsoft.Win32.Registry.CurrentUser;
        var root = parent + @"\" + Guid.NewGuid().ToString("N")[..8];
        var valuesPath = root + @"\Values";
        var subkeysPath = root + @"\Subkeys";
        var options = new DiskCleanerService.Options { Mode = DeleteMode.Backup, RestorePointFirst = false, IncludeHandlers = false };
        var runIds = new List<string>();

        (int values, int subkeys) Shape(string path)
        {
            using var key = hkcu.OpenSubKey(path);
            return key is null ? (-1, -1) : (key.GetValueNames().Count(n => n.Length > 0), key.SubKeyCount);
        }

        string Describe((int values, int subkeys) s) => s.values < 0 ? "missing" : $"{s.values} value(s), {s.subkeys} sub-key(s)";

        try
        {
            // ---- seed: a key with values and one sub-key, and a key with values and two sub-keys that hold values ----
            using (var key = hkcu.CreateSubKey(valuesPath, true))
            {
                for (var i = 1; i <= 3; i++) key.SetValue("selftest-value-" + i, "payload " + i);
                using var kept = key.CreateSubKey("KeptChild", true);
                kept.SetValue("inside", "stays");
            }
            using (var key = hkcu.CreateSubKey(subkeysPath, true))
            {
                key.SetValue("own-1", "stays");
                key.SetValue("own-2", "stays");
                foreach (var child in new[] { "ChildA", "ChildB" })
                {
                    using var sub = key.CreateSubKey(child, true);
                    sub.SetValue("inside", "goes with " + child);
                }
            }

            // ---- a key that is not there: no export, so the rule is left alone and nothing is deleted ----
            var missingRule = SeedRule("selftest-registry-missing", CleanMethod.Registry,
                new CleanLocation { Hive = "HKCU", Path = root + @"\Missing", RegMode = "subkeys" });
            var missing = await DiskCleanerService.CleanAsync(new[] { missingRule }, options, new Progress<string>(), CancellationToken.None);
            runIds.AddRange(missing.BackupRunIds);
            var refusal = missing.Problems.FirstOrDefault(p => p.Contains("was left alone because its backup export failed", StringComparison.Ordinal));
            var valuesBefore = Shape(valuesPath);
            var subkeysBefore = Shape(subkeysPath);
            if (refusal is not null && missing.RulesRun == 0 && missing.Files == 0 && valuesBefore == (3, 1) && subkeysBefore == (2, 2))
                Pass(area + " · missing key", "a key that does not exist was left alone and nothing was deleted: " + refusal);
            else
                Fail(area + " · missing key", $"refusal reported: {refusal ?? "no"}; {missing.RulesRun} rule(s) run, {missing.Files} item(s) removed; " +
                                              $"seeded keys now {Describe(valuesBefore)} and {Describe(subkeysBefore)}; problems: {string.Join(" | ", missing.Problems.Take(3))}");
            if (missing.BackupRunIds.Count > 0)
                Info(area + " · missing key", "the failed export still left run " + string.Join(", ", missing.BackupRunIds) + " (an empty registry folder) in the Restore Center");

            // ---- the two seeded rules, scanned and cleaned in one run ----
            var valuesRule = SeedRule("selftest-registry-values", CleanMethod.Registry, new CleanLocation { Hive = "HKCU", Path = valuesPath, RegMode = "values" });
            var subkeysRule = SeedRule("selftest-registry-subkeys", CleanMethod.Registry, new CleanLocation { Hive = "HKCU", Path = subkeysPath, RegMode = "subkeys" });
            var rules = new[] { valuesRule, subkeysRule };
            DiskCleanerService.Scan(rules, options, null, CancellationToken.None);
            if (valuesRule.Files == 3 && subkeysRule.Files == 2 && rules.All(r => r.Unavailable is null))
                Pass(area, "the scan counted 3 values on the values key and 2 sub-keys on the sub-keys key");
            else
                Fail(area, $"the scan counted {valuesRule.Files} value(s) and {subkeysRule.Files} sub-key(s), expected 3 and 2 ({valuesRule.Unavailable ?? subkeysRule.Unavailable ?? "no reason given"})");

            var outcome = await DiskCleanerService.CleanAsync(rules, options, new Progress<string>(), CancellationToken.None);
            runIds.AddRange(outcome.BackupRunIds);
            var valuesAfter = Shape(valuesPath);
            var subkeysAfter = Shape(subkeysPath);
            if (outcome.Problems.Count == 0 && outcome.RulesRun == 2 && outcome.Files == 5 && valuesAfter == (0, 1) && subkeysAfter == (2, 0))
                Pass(area, "the values rule cleared 3 values and kept the key and its sub-key; the sub-keys rule deleted 2 sub-keys and kept the key and its own values");
            else
                Fail(area, $"after the clean the values key has {Describe(valuesAfter)} (expected 0 and 1), the sub-keys key {Describe(subkeysAfter)} (expected 2 and 0); " +
                           $"{outcome.RulesRun} rule(s) run, {outcome.Files} item(s) removed; problems: {string.Join(" | ", outcome.Problems.Take(3))}");

            var run = outcome.BackupRunId is null ? null : FileOps.ListRuns(DiskCleanerService.AppKey).FirstOrDefault(r => r.RunId == outcome.BackupRunId);
            if (run is null)
            {
                Fail(area + " · backup", "the clean's run " + (outcome.BackupRunId ?? "(none)") + " is not listed in the Restore Center");
            }
            else
            {
                var folder = Path.Combine(run.Folder, "registry");
                var exports = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.reg") : Array.Empty<string>();
                var text = string.Join("\n", exports.Select(File.ReadAllText));
                var backedUp = new[] { "selftest-value-1", "selftest-value-3", "ChildA", "ChildB" }.All(s => text.Contains(s, StringComparison.Ordinal));
                var manifest = FileOps.ReadManifest(run.Folder) is not null;
                if (exports.Length == 2 && backedUp && manifest)
                    Pass(area + " · backup", $"both keys were exported before the delete ({exports.Length} .reg files in {folder}, holding the seeded values and sub-keys) and run {run.RunId} is in the Restore Center with a manifest");
                else
                    Fail(area + " · backup", $"{exports.Length} .reg file(s) in {folder}; seeded names in them: {backedUp}; manifest: {manifest}");
            }
        }
        catch (Exception ex)
        {
            Fail(area, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            foreach (var runId in runIds.Distinct())
            {
                var item = FileOps.ListRuns(DiskCleanerService.AppKey).FirstOrDefault(r => r.RunId == runId);
                if (item is null) continue;
                var del = FileOps.DeleteRun(item);
                if (!del.Ok) Fail(area, "the test's backup run " + runId + " could not be deleted: " + del.Message);
            }
            try
            {
                hkcu.DeleteSubKeyTree(root, false);
                bool emptyParent;
                using (var key = hkcu.OpenSubKey(parent))
                    emptyParent = key is { SubKeyCount: 0, ValueCount: 0 };
                if (emptyParent) hkcu.DeleteSubKey(parent, false);
            }
            catch (Exception ex)
            {
                Fail(area, @"the test key HKCU\" + root + " could not be removed: " + ex.Message);
            }
        }
    }

    // ------------------------------------------------------------------ delete policy, guards and refusals
    /// <summary>
    /// The safety rail itself, on seeded data: the per-file Recycle-Bin-or-backup policy, the Disk Cleaner's
    /// Recycle-Bin-or-delete default that writes no backup, the junction guard, the protected-folder guard on every
    /// drive, the SQLite backup, the Quick Access exclusion, and the refusal to bury a file that is newer than its backup.
    /// </summary>
    private static async Task PolicyAndGuardsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-policy-" + Guid.NewGuid().ToString("N")[..8]);
        var relative = Path.GetFileName(root);
        var outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "DeviceAdvisor-policy-" + Guid.NewGuid().ToString("N")[..8]);
        var junctionTarget = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-target-" + Guid.NewGuid().ToString("N")[..8]);
        string? junctionLink = null;

        try
        {
            // ---- T2: the default policy routes each file by where it lives ------
            var inProfile = Path.Combine(root, "profile");
            Directory.CreateDirectory(inProfile);
            var profileFile = Path.Combine(inProfile, "cache-entry.bin");
            File.WriteAllText(profileFile, "a file inside the user profile");

            string? outsideFile = null;
            try
            {
                Directory.CreateDirectory(outside);
                outsideFile = Path.Combine(outside, "machine-cache.bin");
                File.WriteAllText(outsideFile, "a file outside the user profile");
            }
            catch (Exception ex)
            {
                Skip("Delete policy", "a folder outside the profile could not be created for the test (" + ex.Message + ")");
            }

            var policy = new DiskCleanerService.Options { Mode = DeleteMode.RecycleBin, RestorePointFirst = false, IncludeHandlers = false };
            var run = FileOps.BeginRun("selftest", policy.Mode, "delete policy");
            run.DeleteFile(profileFile);
            if (outsideFile is not null) run.DeleteFile(outsideFile);
            run.Complete();

            var profileGone = !File.Exists(profileFile);
            var recycled = run.Recycled >= 1 && run.RecycledBytes > 0;
            if (profileGone && recycled)
                Pass("Delete policy", $"under the default policy a file inside the profile went to the Recycle Bin ({run.Recycled} item(s), {Fmt.Bytes(run.RecycledBytes)} — reported as moved, not as freed)");
            else
                Fail("Delete policy", $"a profile file should have been recycled: gone={profileGone}, recycled={run.Recycled}");
            TakeBackFromRecycleBin(profileFile);

            if (outsideFile is not null)
            {
                var backedUp = run.BackedUp >= 1 && !File.Exists(outsideFile);
                var manifest = FileOps.ListRuns("selftest").FirstOrDefault(r => r.RunId == run.RunId);
                if (backedUp && manifest is not null && manifest.Files >= 1)
                    Pass("Delete policy", $"and, under the shared default Duplicate Finder and Quick Search use, a file outside the profile was copied to the Restore Center first ({manifest.Files} file(s) in run {manifest.RunId})");
                else
                    Fail("Delete policy", $"a file outside the profile should have produced a manifest: backedUp={run.BackedUp}, manifest={(manifest is null ? "none" : manifest.Files.ToString())}");

                // ---- F1: restoring never buries newer work ----------------------
                if (manifest is not null)
                {
                    File.WriteAllText(outsideFile, "work written after the backup was taken");
                    File.SetLastWriteTimeUtc(outsideFile, DateTime.UtcNow.AddMinutes(5));
                    var restore = FileOps.RestoreRun(manifest, true, null, CancellationToken.None);
                    var kept = File.ReadAllText(outsideFile).StartsWith("work written after", StringComparison.Ordinal);
                    if (kept && restore.Message.Contains("newer", StringComparison.OrdinalIgnoreCase))
                        Pass("Restore · newer file", "\"replace what is there\" left the newer file alone and said so: " + restore.Message.Split('\n')[0]);
                    else
                        Fail("Restore · newer file", $"a file newer than the backup was overwritten (kept={kept}): {restore.Message}");
                    FileOps.DeleteRun(manifest);
                }
            }

            // ---- the Disk Cleaner's default: caches deleted, user files backed up ----
            await CleanerDefaultPolicyAsync(root, relative, outside, policy);

            // ---- S1: a junction is never followed --------------------------------
            Directory.CreateDirectory(junctionTarget);
            var precious = Path.Combine(junctionTarget, "precious.bin");
            File.WriteAllText(precious, "the real folder a junction points at");
            var junctionParent = Path.Combine(root, "junctions");
            Directory.CreateDirectory(junctionParent);
            var link = Path.Combine(junctionParent, "redirected");
            var mk = await ManagementService.RunAsync("cmd.exe", $"/d /c mklink /J \"{link}\" \"{junctionTarget}\"", 30);
            if (Directory.Exists(link)) junctionLink = link;
            if (!Directory.Exists(link))
            {
                Skip("Junction guard", "a directory junction could not be created here (" + mk.Message + "), so the guard could not be exercised");
            }
            else
            {
                var junctionRule = SeedRule("selftest-junction", CleanMethod.EmptyFolder,
                    new CleanLocation { Base = "Temp", Path = relative + "\\junctions" });
                DiskCleanerService.Scan(new[] { junctionRule }, policy, null, CancellationToken.None);
                await DiskCleanerService.CleanAsync(new[] { junctionRule },
                    new DiskCleanerService.Options { Mode = DeleteMode.Permanent, RestorePointFirst = false },
                    new Progress<string>(), CancellationToken.None);
                if (File.Exists(precious))
                    Pass("Junction guard", "a junction inside a cleaned folder was stepped over: the real folder it points at is untouched");
                else
                    Fail("Junction guard", "the clean followed a junction and deleted " + precious);
            }

            // ---- S3 / T3: protected folders on any drive --------------------------
            var guarded = Path.Combine(root, "guard", "$Recycle.Bin");
            Directory.CreateDirectory(guarded);
            var guardedFile = Path.Combine(guarded, "must-survive.tmp");
            File.WriteAllText(guardedFile, "a file below a protected folder name");
            var guardRule = SeedRule("selftest-guard", CleanMethod.EmptyFolder,
                new CleanLocation { Base = "Temp", Path = relative + "\\guard" });
            DiskCleanerService.Scan(new[] { guardRule }, policy, null, CancellationToken.None);
            var guardOutcome = await DiskCleanerService.CleanAsync(new[] { guardRule },
                new DiskCleanerService.Options { Mode = DeleteMode.Permanent, RestorePointFirst = false },
                new Progress<string>(), CancellationToken.None);
            if (File.Exists(guardedFile))
                Pass("Protected folders", "a $Recycle.Bin folder on any drive is refused by the guard, so the file below it survived a clean of its parent");
            else
                Fail("Protected folders", "a file under a $Recycle.Bin folder was deleted: " + guardOutcome.Summary);

            // The sweep must not walk into it either.
            var swept = DiskCleanerService.Sweep(new[] { Path.Combine(root, "guard") }, CleanRuleSet.SweepRules(),
                new DiskCleanerService.Options(), new Progress<string>(), CancellationToken.None);
            if (swept.All(f => !f.Path.Contains("$Recycle.Bin", StringComparison.OrdinalIgnoreCase)))
                Pass("Protected folders", "the advanced sweep walks past $Recycle.Bin and System Volume Information on every drive it is given");
            else
                Fail("Protected folders", "the sweep returned files from inside a $Recycle.Bin folder");

            // A rule aimed at a real protected root resolves to nothing at all.
            var systemRule = SeedRule("selftest-system32", CleanMethod.EmptyFolder, new CleanLocation { Base = "Windows", Path = "System32" });
            DiskCleanerService.Scan(new[] { systemRule }, policy, null, CancellationToken.None);
            if (systemRule.Hits.Count == 0 && systemRule.Unavailable is not null)
                Pass("Protected folders", "a rule pointed at System32 resolves to no paths at all: " + systemRule.Unavailable);
            else
                Fail("Protected folders", $"a rule pointed at System32 resolved to {systemRule.Hits.Count} path(s)");

            // ---- R1: the Quick Access pinned-folders list is kept ------------------
            var quick = Path.Combine(root, "Recent", "AutomaticDestinations");
            Directory.CreateDirectory(quick);
            var pinned = Path.Combine(quick, "f01b4d95cf55d32a.automaticDestinations-ms");
            var ordinary = Path.Combine(quick, "2b53c8c4bfbf4d0e.automaticDestinations-ms");
            File.WriteAllText(pinned, "Quick Access pinned folders");
            File.WriteAllText(ordinary, "an ordinary jump list");
            var jumpRule = SeedRule("selftest-quickaccess", CleanMethod.EmptyFolder,
                new CleanLocation { Base = "Temp", Path = relative + "\\Recent\\AutomaticDestinations" });
            DiskCleanerService.Scan(new[] { jumpRule }, policy, null, CancellationToken.None);
            await DiskCleanerService.CleanAsync(new[] { jumpRule },
                new DiskCleanerService.Options { Mode = DeleteMode.Permanent, RestorePointFirst = false },
                new Progress<string>(), CancellationToken.None);
            if (File.Exists(pinned) && !File.Exists(ordinary))
                Pass("Quick Access", "clearing the jump lists kept f01b4d95cf55d32a.automaticDestinations-ms, the pinned-folders store, and removed the rest");
            else
                Fail("Quick Access", $"pinned list kept={File.Exists(pinned)}, ordinary list removed={!File.Exists(ordinary)}");

            // ---- S4: a browser database is backed up before its rows go ------------
            var dbFolder = Path.Combine(root, "Browser", "User Data", "Default");
            Directory.CreateDirectory(dbFolder);
            var db = Path.Combine(dbFolder, "History");
            CreateHistoryDatabase(db);
            var dbRule = SeedRule("selftest-dbbackup", CleanMethod.SqliteDelete,
                new CleanLocation { Base = "Temp", Path = relative + "\\Browser\\User Data\\*\\History", Tables = new[] { "urls", "visits" } });
            DiskCleanerService.Scan(new[] { dbRule }, policy, null, CancellationToken.None);
            var dbOutcome = await DiskCleanerService.CleanAsync(new[] { dbRule },
                new DiskCleanerService.Options { Mode = DeleteMode.Backup, RestorePointFirst = false },
                new Progress<string>(), CancellationToken.None);
            var afterRows = CountRows(db, "urls");
            var dbRun = dbOutcome.BackupRunId is null ? null : FileOps.ListRuns(DiskCleanerService.AppKey).FirstOrDefault(r => r.RunId == dbOutcome.BackupRunId);
            if (dbRun is not null && afterRows == 0)
            {
                File.Delete(db);
                var restored = FileOps.RestoreRun(dbRun, true, null, CancellationToken.None);
                var rows = CountRows(db, "urls");
                if (restored.Ok && rows == 2)
                    Pass("SQLite backup", "the database was copied into the backup run before its rows were deleted, and restoring it brought the rows back");
                else
                    Fail("SQLite backup", $"restore left {rows} row(s): {restored.Message}");
                FileOps.DeleteRun(dbRun);
            }
            else
            {
                Fail("SQLite backup", $"no backup run was written for the database clean (rows after = {afterRows})");
            }
        }
        catch (Exception ex)
        {
            Fail("Delete policy", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            // Remove the junction itself first, so tidying up cannot reach through it.
            try
            {
                if (junctionLink is not null && Directory.Exists(junctionLink)) Directory.Delete(junctionLink);
            }
            catch
            {
            }
            foreach (var d in new[] { root, outside, junctionTarget })
            {
                try
                {
                    if (Directory.Exists(d)) Directory.Delete(d, true);
                }
                catch
                {
                }
            }
        }
    }

    /// <summary>
    /// The Disk Cleaner's default mode on seeded data. Rule-based cleaning deletes a system cache outside the profile
    /// outright and sends a file in the profile to the Recycle Bin, and writes no run folder for either; a Slimming rule
    /// in the same clean and the advanced sweep still copy an out-of-profile file to the Restore Center first. (A clean
    /// also writes a run for a registry export or a browser-database copy; this seed has neither.)
    /// </summary>
    private static async Task CleanerDefaultPolicyAsync(string root, string relative, string outside, DiskCleanerService.Options policy)
    {
        const string label = "Delete policy · Disk Cleaner";
        var outsideName = Path.GetFileName(outside);
        var cacheFile = Path.Combine(outside, "cleaner", "system-cache.bin");
        var slimFile = Path.Combine(outside, "slim", "component.bin");
        var sweepFile = Path.Combine(outside, "sweep", "report.bak");
        try
        {
            foreach (var file in new[] { cacheFile, slimFile, sweepFile })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "seeded outside the user profile: " + Path.GetFileName(file));
            }
        }
        catch (Exception ex)
        {
            Skip(label, "a folder under " + outside + " could not be created for the test (" + ex.Message + "), so the cleaner's out-of-profile policy was not exercised");
            return;
        }
        var profileFolder = Path.Combine(root, "cleaner-profile");
        Directory.CreateDirectory(profileFolder);
        var profileFile = Path.Combine(profileFolder, "user-cache.bin");
        File.WriteAllText(profileFile, "cache inside the user profile");
        var cacheSize = new FileInfo(cacheFile).Length;
        var profileSize = new FileInfo(profileFile).Length;
        var backups = Path.Combine("Backups", DiskCleanerService.AppKey);
        var written = new List<string>();

        List<string> NewRuns(List<string> before)
        {
            var created = BackupRunFolders(DiskCleanerService.AppKey).Except(before, StringComparer.OrdinalIgnoreCase).ToList();
            written.AddRange(created);
            return created;
        }

        try
        {
            // ---- 1: Common rules delete caches outright and write nothing to Backups ----
            var cacheRule = SeedRule("selftest-default-outside", CleanMethod.DeleteFiles,
                new CleanLocation { Base = "ProgramData", Path = Path.Combine(outsideName, "cleaner") });
            var profileRule = SeedRule("selftest-default-profile", CleanMethod.DeleteFiles,
                new CleanLocation { Base = "Temp", Path = Path.Combine(relative, "cleaner-profile") });
            var rules = new[] { cacheRule, profileRule };
            var before = BackupRunFolders(DiskCleanerService.AppKey);
            DiskCleanerService.Scan(rules, policy, null, CancellationToken.None);
            var cleaned = await DiskCleanerService.CleanAsync(rules, policy, new Progress<string>(), CancellationToken.None);
            var created = NewRuns(before);
            var deletedOutright = cleaned.Bytes - cleaned.RecycledBytes;
            if (!File.Exists(cacheFile) && deletedOutright == cacheSize && cleaned.BackupRunId is null && created.Count == 0)
                Pass(label, $"under the cleaner's default mode a cache file outside the profile was deleted outright ({Fmt.Bytes(cacheSize)}) and no run folder was created in {backups}");
            else
                Fail(label, $"an out-of-profile cache file should be deleted with no backup: gone={!File.Exists(cacheFile)}, deleted outright={deletedOutright} of {cacheSize} bytes, " +
                            $"backup run={cleaned.BackupRunId ?? "none"}, new folder(s) in {backups}={created.Count}");

            if (!File.Exists(profileFile) && cleaned.RecycledBytes == profileSize)
                Pass(label, $"and a file inside the profile still went to the Recycle Bin ({Fmt.Bytes(cleaned.RecycledBytes)} moved)");
            else
                Fail(label, $"a profile file should have been recycled by the cleaner: gone={!File.Exists(profileFile)}, recycled={cleaned.RecycledBytes} of {profileSize} bytes");
            TakeBackFromRecycleBin(profileFile);

            // ---- 2: a Slimming rule in the same clean keeps the Restore Center copy ----
            File.WriteAllText(cacheFile, "seeded outside the user profile again: " + Path.GetFileName(cacheFile));
            var slimRule = SeedRule("selftest-default-slimming", CleanMethod.DeleteFiles,
                new CleanLocation { Base = "ProgramData", Path = Path.Combine(outsideName, "slim") });
            slimRule.Tab = DiskCleanerService.SlimmingTab;
            var mixed = new[] { cacheRule, slimRule };
            before = BackupRunFolders(DiskCleanerService.AppKey);
            DiskCleanerService.Scan(mixed, policy, null, CancellationToken.None);
            var mixedOutcome = await DiskCleanerService.CleanAsync(mixed, policy, new Progress<string>(), CancellationToken.None);
            created = NewRuns(before);
            var kept = (created.Count == 1 ? FileOps.ReadManifest(created[0])?.Files.Select(f => f.Original).ToList() : null) ?? new List<string>();
            var slimKept = kept.Contains(slimFile, StringComparer.OrdinalIgnoreCase);
            var cacheKept = kept.Contains(cacheFile, StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(slimFile) && !File.Exists(cacheFile) && created.Count == 1 && slimKept && !cacheKept &&
                mixedOutcome.BackupRunId is not null && created[0].EndsWith(mixedOutcome.BackupRunId, StringComparison.OrdinalIgnoreCase))
                Pass(label, "a Slimming rule in the same clean went through a run of its own: its out-of-profile file was copied to the Restore Center first, the cache file cleaned beside it was not");
            else
                Fail(label, $"a Slimming rule should keep the Restore Center copy and the cache rule should not: new run(s)={created.Count}, slimming file kept={slimKept}, " +
                            $"cache file kept={cacheKept}, slimming file gone={!File.Exists(slimFile)}, cache file gone={!File.Exists(cacheFile)}, backup run={mixedOutcome.BackupRunId ?? "none"}");

            // ---- 3: the advanced sweep keeps the Restore Center copy -----------
            var info = new FileInfo(sweepFile);
            var hit = new CleanFile
            {
                Name = info.Name, Path = sweepFile, Folder = info.DirectoryName ?? "", SizeBytes = info.Length, Modified = info.LastWriteTime,
                RuleId = "selftest-bak", RuleName = "Backup files (*.bak)", Safety = CleanSafety.Optional
            };
            before = BackupRunFolders(DiskCleanerService.AppKey);
            var sweepOutcome = DiskCleanerService.CleanFiles(new[] { hit }, policy, new Progress<string>(), CancellationToken.None);
            created = NewRuns(before);
            var sweepRun = sweepOutcome.BackupRunId is null ? null : FileOps.ListRuns(DiskCleanerService.AppKey).FirstOrDefault(r => r.RunId == sweepOutcome.BackupRunId);
            if (!File.Exists(sweepFile) && created.Count == 1 && sweepRun is not null && sweepRun.Files == 1)
                Pass(label, "the advanced sweep still copies an out-of-profile hit (*.bak) to the Restore Center before deleting it");
            else
                Fail(label, $"a swept file outside the profile should be backed up first: gone={!File.Exists(sweepFile)}, new run(s)={created.Count}, backup run={sweepOutcome.BackupRunId ?? "none"}, files in it={sweepRun?.Files ?? 0}");
        }
        finally
        {
            // Only the runs this check wrote are removed; nothing else in the Backups folder is touched.
            foreach (var run in FileOps.ListRuns(DiskCleanerService.AppKey).Where(r => written.Contains(r.Folder, StringComparer.OrdinalIgnoreCase)))
                FileOps.DeleteRun(run);
        }
    }

    /// <summary>
    /// Takes a file the self-test recycled back out of the Recycle Bin, so a test run leaves nothing in it. It lands in the
    /// seeded tree again, which is removed afterwards. Paths are compared in their long form, with 8.3 names expanded.
    /// </summary>
    private static void TakeBackFromRecycleBin(string path)
    {
        try
        {
            var wanted = FileOps.LongPath(path);
            var volume = Path.GetPathRoot(wanted)!.TrimEnd(Path.DirectorySeparatorChar);
            var entry = RecycleBinService.Items(volume, out _)
                .FirstOrDefault(i => string.Equals(FileOps.LongPath(i.OriginalPath), wanted, StringComparison.OrdinalIgnoreCase));
            if (entry is not null) RecycleBinService.Restore(entry, true);
        }
        catch
        {
            // Tidying only: a small seeded file left in the Recycle Bin is harmless.
        }
    }

    /// <summary>The run folders an app has in the Backups folder right now, without creating anything.</summary>
    private static List<string> BackupRunFolders(string app)
    {
        try
        {
            var folder = AppPaths.BackupsFor(app);
            return Directory.Exists(folder) ? Directory.GetDirectories(folder).ToList() : new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    // ------------------------------------------------------------------ Recycle Bin round trip
    private static void RecycleRoundTrip()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var file = Path.Combine(profile, "DeviceAdvisor-recycle-selftest-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        var content = "Device Advisor self-test payload " + DateTime.Now.Ticks;
        try
        {
            File.WriteAllText(file, content);
            var original = File.ReadAllBytes(file);

            var run = FileOps.BeginRun("selftest", DeleteMode.RecycleBin, "Recycle Bin round trip");
            run.DeleteFile(file);
            run.Complete();

            if (File.Exists(file))
            {
                Fail("Recycle Bin", "IFileOperation did not remove " + file + (run.Errors.Count > 0 ? ": " + string.Join("; ", run.Errors) : ""));
                File.Delete(file);
                return;
            }

            var volume = Path.GetPathRoot(file)!.TrimEnd('\\');
            var items = RecycleBinService.Items(volume, out _);
            var entry = items.FirstOrDefault(i => string.Equals(i.OriginalPath, file, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                Fail("Recycle Bin", "the deleted file is not listed in " + volume + "\\$Recycle.Bin (" + items.Count + " item(s) read)");
                return;
            }
            Pass("Recycle Bin", $"FileOps' recycle mode put the file in {volume}\\$Recycle.Bin; its $I record reports {entry.OriginalPath}, {Fmt.Bytes(entry.SizeBytes)}, deleted {Fmt.DateTime(entry.Deleted)}");

            var restored = RecycleBinService.Restore(entry, true);
            if (restored.Ok && File.Exists(file) && File.ReadAllBytes(file).SequenceEqual(original))
                Pass("Recycle Bin", "restoring from the Recycle Bin brought it back byte-identical");
            else
                Fail("Recycle Bin", "restore failed: " + restored.Message);
        }
        catch (Exception ex)
        {
            Fail("Recycle Bin", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try
            {
                if (File.Exists(file)) File.Delete(file);
            }
            catch
            {
            }
        }
    }

    // ------------------------------------------------------------------ locked browser database
    private static async Task LockedDatabaseRefusalAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-lock-" + Guid.NewGuid().ToString("N")[..8], "User Data", "Default");
        var root = Path.GetDirectoryName(Path.GetDirectoryName(dir))!;
        var relative = Path.GetFileName(root);
        Process? holder = null;
        try
        {
            Directory.CreateDirectory(dir);
            var db = Path.Combine(dir, "History");
            CreateHistoryDatabase(db);

            holder = Process.Start(new ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -Command \"$f=[System.IO.File]::Open('" + db.Replace("'", "''") + "','Open','ReadWrite','None'); Start-Sleep -Seconds 25; $f.Close()\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });

            // Wait for the child to actually take the handle.
            var locked = false;
            for (var i = 0; i < 40 && !locked; i++)
            {
                await Task.Delay(250);
                locked = DiskCleanerService.IsFileLocked(db);
            }
            if (!locked)
            {
                Skip("Locked database", "the child process never took an exclusive handle on the seeded database, so the refusal could not be exercised");
                return;
            }

            var rule = SeedRule("selftest-locked-history", CleanMethod.SqliteDelete,
                new CleanLocation { Base = "Temp", Path = relative + "\\User Data\\*\\History", Tables = new[] { "urls" } });
            DiskCleanerService.Scan(new[] { rule }, new DiskCleanerService.Options { IncludeHandlers = false }, null, CancellationToken.None);
            var outcome = await DiskCleanerService.CleanAsync(new[] { rule }, new DiskCleanerService.Options { Mode = DeleteMode.Backup, RestorePointFirst = false },
                new Progress<string>(), CancellationToken.None);

            // Let the holder go before counting: our own read would otherwise be refused by its exclusive handle.
            try
            {
                if (holder is { HasExited: false }) holder.Kill(true);
            }
            catch
            {
            }
            for (var i = 0; i < 20 && DiskCleanerService.IsFileLocked(db); i++) await Task.Delay(200);

            var rows = CountRows(db, "urls");
            if (outcome.Problems.Count > 0 && rows == 2)
                Pass("Locked database", "a database held open by another process is refused, not corrupted: " + outcome.Problems[0]);
            else
                Fail("Locked database", $"expected a refusal while the file was locked; problems={outcome.Problems.Count}, rows left={rows}");

            // And the same check the browser rules use, by process name.
            var browserRule = CleanRuleSet.Rules().First(r => r.Id == "chrome-history");
            var owner = DiskCleanerService.LockedBy(browserRule);
            Info("Locked database", "browser process check for chrome-history: " + (owner is null ? "Chrome is not running, so its rules may run" : owner + " is running, so its rules are refused"));
        }
        catch (Exception ex)
        {
            Fail("Locked database", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try
            {
                if (holder is { HasExited: false }) holder.Kill(true);
            }
            catch
            {
            }
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
            catch
            {
            }
        }
    }

    // ------------------------------------------------------------------ schedule round trip
    private static void ScheduleRoundTrip(bool elevated)
    {
        const string name = "Device Advisor self-test";
        var exe = Environment.ProcessPath ?? "DeviceAdvisor.exe";
        try
        {
            var created = TaskSchedulerService.CreateAppTask(name, "Created and removed by the Device Advisor self-test.",
                TaskSchedulerService.ScheduleTriggers[0], exe, "--clean --quiet");
            if (!created.Ok)
            {
                if (!elevated) Skip("Schedule", "the task could not be registered as a standard user: " + created.Message);
                else Fail("Schedule", "the task could not be registered: " + created.Message);
                return;
            }
            var found = TaskSchedulerService.FindAppTask(name);
            if (found is null)
            {
                Fail("Schedule", "the task was registered but cannot be found again");
                return;
            }
            Pass("Schedule", $"created \"{found.Path}\" · trigger {found.Triggers} · action {found.Action} {found.Arguments}");
            var deleted = TaskSchedulerService.DeleteAppTask(name);
            var gone = TaskSchedulerService.FindAppTask(name) is null;
            if (deleted.Ok && gone) Pass("Schedule", "and removed it again, leaving nothing behind");
            else Fail("Schedule", "the task could not be removed: " + deleted.Message);
        }
        catch (Exception ex)
        {
            Fail("Schedule", ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ CLI
    private static void CliDryRun()
    {
        try
        {
            var plain = DiskCleanerService.DescribeHeadless(false);
            var advanced = DiskCleanerService.DescribeHeadless(true);
            if (plain.Contains("rule(s)") && advanced.Contains("--advanced"))
                Pass("CLI --clean", "the headless run resolves its saved selection without touching anything: " + plain);
            else
                Fail("CLI --clean", "the dry run did not describe a selection: " + plain);
            Info("CLI --clean", advanced);

            var saved = DiskCleanerService.SavedRules();
            var defaults = DiskCleanerService.DefaultSelection();
            if (defaults.Count > 0) Pass("CLI --clean", $"a device with no saved selection falls back to {defaults.Count} Recommended rule(s)");
            else Fail("CLI --clean", "the default selection is empty, so --clean would do nothing on a fresh install");
            Info("CLI --clean", $"saved selection: {saved.Count} rule(s); settings file {AppPaths.SettingsFile}");
        }
        catch (Exception ex)
        {
            Fail("CLI --clean", ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ the app shell
    private static void AppShell(MainViewModel vm, bool elevated)
    {
        foreach (var entry in AppCatalog.Apps)
        {
            try
            {
                // An app registered in the catalogue but missing from the navigation cannot be opened at all.
                if (!vm.NavItems.Any(n => n.Key == entry.Key && !n.IsHeader))
                    Fail("App shell · " + entry.Key, entry.Title + " is in the app catalogue but not in the navigation (MainViewModel.NavLayout), so it cannot be opened");
                var page = vm.AppPage(entry.Key);
                if (page is null)
                {
                    Fail("App shell · " + entry.Key, "the page could not be created");
                    continue;
                }
                var tabs = page.Tabs.Count;
                var settings = page.Settings.Count;
                var actions = page.Actions.Count;
                if (tabs == 0 || actions == 0 || settings == 0)
                    Fail("App shell · " + entry.Key, $"incomplete shell: {tabs} tab(s), {actions} action(s), {settings} setting(s)");
                else
                    Pass("App shell · " + entry.Key, $"{entry.Title}: {tabs} tab(s), {page.Targets.Count} target(s), {actions} action(s), {settings} setting(s), status chip \"{page.StatusChip}\"");

                foreach (var tab in page.Tabs)
                    Info("App shell · " + entry.Key, $"tab \"{tab.Title}\": {tab.Table.Rows.Count(r => r.IsGroup)} group(s), {tab.Table.ItemCount} row(s), tools: {string.Join(", ", tab.Tools.Select(t => t.Label))}");

                if (page is not DiskCleanerPageViewModel cleaner) continue;

                // Blades for a rule and for a swept file.
                var ruleRow = cleaner.Tabs.First().Table.Rows.FirstOrDefault(r => r.IsItem);
                if (ruleRow is null)
                {
                    Fail("App blade · CleanRule", "the common cleaner has no rows");
                }
                else
                {
                    var blade = BladeFactory.FromAppRow(vm, cleaner, ruleRow);
                    var labels = blade?.AllActions.Select(a => a.Label).ToList() ?? new List<string>();
                    var required = new[] { "Clean this rule", "Scan again" };
                    var missing = required.Where(r => !labels.Contains(r)).ToList();
                    if (blade is not null && missing.Count == 0 && blade.SectionCount > 0)
                        Pass("App blade · CleanRule", $"\"{blade.Title}\" → {string.Join(", ", labels)} ({blade.Groups.Count} topic group(s))");
                    else
                        Fail("App blade · CleanRule", "missing " + string.Join(", ", missing) + " on " + (blade?.Title ?? "(no blade)"));
                }

                var fileBlade = BladeFactory.FromAppRow(vm, cleaner,
                    new SelectableRow(new CleanFile { Name = "x.tmp", Path = @"C:\Temp\x.tmp", Folder = @"C:\Temp", RuleName = "Temporary files (*.tmp)" }, RowStatus.Info, "x.tmp"));
                if (fileBlade is not null && fileBlade.AllActions.Any(a => a.Label == "Delete this file"))
                    Pass("App blade · CleanFile", $"\"{fileBlade.Title}\" → {string.Join(", ", fileBlade.AllActions.Select(a => a.Label))}");
                else
                    Fail("App blade · CleanFile", "the advanced-cleaner row blade is missing its delete action");

                // The safety blades.
                var restore = BladeFactory.RestoreCenter(vm);
                Pass("App blade · Restore Center", $"{restore.Subtitle}; {restore.Groups.Count} run(s) listed, actions: {string.Join(", ", restore.AllActions.Select(a => a.Label).Distinct())}");
                var log = BladeFactory.ActionLogBlade(vm);
                Pass("App blade · Action log", log.Subtitle + "; " + AppPaths.ActionLogFile);
                var schedule = BladeFactory.CleanSchedule(vm, cleaner);
                if (schedule.AllChoices.Count() == 2 && schedule.AllActions.Any(a => a.Label == "Remove the scheduled run"))
                    Pass("App blade · Schedule", "both trigger choices (" + string.Join(" / ", TaskSchedulerService.ScheduleTriggers) + ") and the removal action are offered");
                else
                    Fail("App blade · Schedule", "the schedule blade is incomplete");
                var sweep = BladeFactory.SweepRules(vm, cleaner);
                Pass("App blade · File types", sweep.Subtitle + "; " + sweep.Groups.Count + " safety group(s)");

                // Admin-only rules must say why they cannot run for a standard user.
                var adminRules = cleaner.Rules.Where(r => r.NeedsAdmin).ToList();
                if (!elevated)
                {
                    var silent = adminRules.Where(r => r.Scanned && r.Unavailable is null).ToList();
                    if (silent.Count == 0)
                        Pass("Standard user", $"all {adminRules.Count} administrator-only rules report their reason and cannot be ticked");
                    else
                        Fail("Standard user", "administrator rules with no reason: " + string.Join(", ", silent.Select(r => r.Id)));
                    Info("Standard user", "restore points: " + RestorePoints.StatusLine());
                }
                else
                {
                    Info("Elevated run", $"{adminRules.Count} administrator-only rules are available; restore points: " + RestorePoints.StatusLine());
                }
            }
            catch (Exception ex)
            {
                Fail("App shell · " + entry.Key, ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    // ------------------------------------------------------------------ the shared results grid
    /// <summary>
    /// The grid the apps share, on an in-memory grouped table: value-aware cell order, group-aware sorting, column
    /// filters (rows, emptied groups, and what the header box reaches), the select-all click cycle, and the distinct
    /// values the column menu lists. A live control laid out off-screen checks the same through the real view.
    /// </summary>
    private static void TableBehaviour()
    {
        const string area = "Table behaviour";

        try
        {
            var cells = new[] { "2 TB", "", "1.2 GB", "—", "300 MB" };
            var asc = cells.ToList();
            asc.Sort((a, b) => CellSort.Compare(a, b, false));
            var desc = cells.ToList();
            desc.Sort((a, b) => CellSort.Compare(a, b, true));
            var ascOk = asc.Take(3).SequenceEqual(new[] { "300 MB", "1.2 GB", "2 TB" }) && asc.Skip(3).All(CellSort.IsBlank);
            var descOk = desc.Take(3).SequenceEqual(new[] { "2 TB", "1.2 GB", "300 MB" }) && desc.Skip(3).All(CellSort.IsBlank);
            var others = CellSort.Compare("3,456", "999", false) > 0
                         && CellSort.Compare("1.2 GB+", "300 MB", false) > 0
                         && CellSort.Compare("3.4 GB reclaimable", "12 KB", false) > 0
                         && CellSort.Compare("2024-05-01 10:00", "2024-11-30 09:00", false) < 0
                         && CellSort.Compare("Optional", "Advanced", false) > 0;
            // Dotted versions and IP addresses are text, not decimals; sizes with a decimal point stay numbers.
            var versions = CellSort.Compare("1.9.0", "1.10.0", false) < 0
                           && CellSort.Compare("3.9.1", "3.11.4", false) < 0
                           && CellSort.Compare("172.2.0.1", "172.16.0.1", false) < 0
                           && CellSort.Compare("1.9", "1.10", false) < 0
                           && CellSort.Compare("2.0", "10.0.19045.1", false) < 0
                           && !CellSort.TryLeadingNumber("1.10", out _)
                           && CellSort.TryLeadingNumber("1.2 GB", out _)
                           && CellSort.TryLeadingNumber("512.0 B", out _)
                           && CellSort.TryLeadingNumber("1,023.9 KB", out _)
                           && CellSort.Compare("1,023.9 KB", "1.2 GB", false) < 0
                           && CellSort.Compare("45 %", "9 %", false) > 0;
            others &= versions;
            if (ascOk && descOk && others)
                Pass(area + " · cell order", $"ascending {Shown(asc, " < ")}; descending {Shown(desc, " > ")}; counts with separators, \"+\" sizes, dates and words order correctly too; 1.9 < 1.10, 1.9.0 < 1.10.0, 3.9.1 < 3.11.4, 172.2.0.1 < 172.16.0.1 (versions and IP addresses compare as text), 512.0 B and 1,023.9 KB < 1.2 GB are numbers, 9 % < 45 %");
            else
                Fail(area + " · cell order", $"ascending {Shown(asc, " < ")}; descending {Shown(desc, " > ")}; other comparisons {(others ? "right" : "wrong")}");
        }
        catch (Exception ex)
        {
            Fail(area + " · cell order", ex.GetType().Name + ": " + ex.Message);
        }

        try
        {
            var table = SampleTable(out _);
            var bySizeUp = Describe(Blocks(Sorted(table, 1, false)));
            var bySizeDown = Describe(Blocks(Sorted(table, 1, true)));
            var byName = Describe(Blocks(Sorted(table, 0, false)));
            var original = Describe(Blocks(Sorted(table, -1, false)));
            var expected = new[]
            {
                "mid[Cache,Temp] other[Prefetch] small[Logs,Thumbnails] big[Updates,Dumps,Admin]",
                "big[Dumps,Updates,Admin] mid[Temp,Cache] small[Thumbnails,Logs] other[Prefetch]",
                "big[Admin,Dumps,Updates] mid[Cache,Temp] other[Prefetch] small[Logs,Thumbnails]",
                "small[Thumbnails,Logs] big[Updates,Dumps,Admin] mid[Cache,Temp] other[Prefetch]"
            };
            var actual = new[] { bySizeUp, bySizeDown, byName, original };
            if (actual.SequenceEqual(expected))
                Pass(area + " · grouped sort", $"each header stays above its children; Size ascending {bySizeUp}; descending {bySizeDown}; Rule (header titles) {byName}; Clear sort {original}");
            else
                Fail(area + " · grouped sort", "got " + string.Join(" | ", actual) + " ; expected " + string.Join(" | ", expected));
        }
        catch (Exception ex)
        {
            Fail(area + " · grouped sort", ex.GetType().Name + ": " + ex.Message);
        }

        try
        {
            var table = SampleTable(out var groups);
            table.SetColumnFilter(3, new[] { "Recommended" });
            var visible = string.Join(",", table.Items.Where(r => r.IsVisible).Select(r => r.Name));
            var groupsShown = string.Join(",", groups.Where(g => g.Value.IsVisible).Select(g => g.Key));
            var summary = table.FilterSummary;
            // A collapsed group is still reached by the header box; a filtered-away row never is.
            table.SetExpanded(groups["mid"], false);
            table.HeaderChecked = true;
            var ticked = string.Join(",", table.SelectedRows.Select(r => r.Name));
            var hiddenTicked = table.HiddenSelectedCount;
            table.SetExpanded(groups["mid"], true);
            table.SetColumnFilter(3, null);
            var restored = table.Items.All(r => r.IsVisible) && groups.Values.All(g => g.IsVisible) && table.FilterSummary.Length == 0;
            var header = table.HeaderChecked;
            table.SetColumnFilter(3, table.DistinctValues(3));
            var everythingClears = !table.IsColumnFiltered(3);

            if (visible == "Thumbnails,Updates,Temp" && groupsShown == "small,big,mid" && summary == "Showing 3 of 8 rows"
                && ticked == "Thumbnails,Updates,Temp" && hiddenTicked == 0 && restored && header is null && everythingClears)
                Pass(area + " · column filter", $"Safety = Recommended shows {visible} (\"{summary}\"), hides the group whose rules all fail it; the header box ticked {ticked} only, a collapsed group included; clearing brings every row back and the header reads partly ticked");
            else
                Fail(area + " · column filter", $"visible {visible}; groups {groupsShown}; \"{summary}\"; header ticked {ticked}; hidden ticked {hiddenTicked}; restored {restored}; header after {header?.ToString() ?? "partly"}; all-values clears {everythingClears}");
        }
        catch (Exception ex)
        {
            Fail(area + " · column filter", ex.GetType().Name + ": " + ex.Message);
        }

        try
        {
            var table = SampleTable(out var groups);
            var big = groups["big"];
            table.Items.First(r => r.Name == "Updates").IsChecked = true;
            var before = big.IsChecked;
            table.Toggle(big);
            var after = big.IsChecked;
            var children = string.Join(",", table.Items.Where(r => r.GroupKey == "big").Select(r => r.Name + "=" + (r.IsChecked == true ? "on" : "off")));
            table.Toggle(big);
            var cleared = big.IsChecked == false && table.Items.Where(r => r.GroupKey == "big").All(r => r.IsChecked != true);
            if (before is null && after == true && children == "Updates=on,Dumps=on,Admin=off" && cleared)
                Pass(area + " · group toggle", $"a partly ticked group goes to fully ticked in one toggle ({children}; Admin cannot be ticked), and the next toggle clears it");
            else
                Fail(area + " · group toggle", $"before {before?.ToString() ?? "partly"}, after {after?.ToString() ?? "partly"}, children {children}, second toggle cleared {cleared}");
        }
        catch (Exception ex)
        {
            Fail(area + " · group toggle", ex.GetType().Name + ": " + ex.Message);
        }

        try
        {
            var table = SampleTable(out _);
            var sizes = string.Join(" | ", table.DistinctValues(1));
            var counts = string.Join(" | ", table.DistinctValues(2).Select(v => v.Length == 0 ? "(blank)" : v));
            var safety = string.Join(" | ", table.DistinctValues(3));
            if (sizes == "5 MB | 10 MB | 40 MB | 300 MB | 900 MB | 1.2 GB | 2 TB | —"
                && counts == "3 | 9 | 12 | 40 | 1,200 | (blank)"
                && safety == "Advanced | Optional | Recommended")
                Pass(area + " · distinct values", $"Size: {sizes}; Items: {counts}; Safety: {safety}");
            else
                Fail(area + " · distinct values", $"Size: {sizes}; Items: {counts}; Safety: {safety}");
        }
        catch (Exception ex)
        {
            Fail(area + " · distinct values", ex.GetType().Name + ": " + ex.Message);
        }

        AddedUnderFilter(area);

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            Skip(area + " · live grid", "no WPF application is running");
            return;
        }
        dispatcher.Invoke(() =>
        {
            LiveCheckBoxes(area);
            LiveGrid(area);
            LiveColumnMenu(area);
            LiveLifetime(area);
        });
    }

    /// <summary>The click cycle of the real checkbox, bound the way the grid binds it (a group row, the header).</summary>
    private static void LiveCheckBoxes(string area)
    {
        try
        {
            var table = SampleTable(out var groups);
            table.Items.First(r => r.Name == "Updates").IsChecked = true;
            var groupBox = BoundBox(groups["big"], nameof(SelectableRow.IsChecked));
            var headerBox = BoundBox(table, nameof(SelectableTableData.HeaderChecked));
            var groupBefore = groupBox.IsChecked;
            Click(groupBox);
            var groupAfter = groups["big"].IsChecked;
            var bigTicked = table.Items.Count(r => r.GroupKey == "big" && r.IsChecked == true);
            var headerBefore = headerBox.IsChecked;
            Click(headerBox);
            var allTicked = table.SelectedCount;
            Click(headerBox);
            var noneTicked = table.SelectedCount;
            if (groupBefore is null && groupAfter == true && bigTicked == 2 && headerBefore is null && allTicked == 7 && noneTicked == 0)
                Pass(area + " · checkbox clicks", "a click on a partly ticked group box ticks its 2 selectable rules; a click on the partly ticked header box ticks all 7 selectable rows, the next clears them");
            else
                Fail(area + " · checkbox clicks", $"group {groupBefore?.ToString() ?? "partly"} -> {groupAfter?.ToString() ?? "partly"} ({bigTicked} ticked); header {headerBefore?.ToString() ?? "partly"} -> {allTicked} ticked -> {noneTicked}");
        }
        catch (Exception ex)
        {
            Fail(area + " · checkbox clicks", ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static DeviceAdvisor.Controls.SelectAllCheckBox BoundBox(object source, string path)
    {
        var box = new DeviceAdvisor.Controls.SelectAllCheckBox();
        box.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            new System.Windows.Data.Binding(path) { Source = source, Mode = System.Windows.Data.BindingMode.TwoWay });
        return box;
    }

    /// <summary>What a mouse click does: the automation toggle runs the same OnToggle.</summary>
    private static void Click(DeviceAdvisor.Controls.SelectAllCheckBox box) =>
        ((System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.CheckBoxAutomationPeer(box)).Toggle();

    /// <summary>
    /// The real SelectableTable, laid out off-screen: a sort through the collection view keeps the rows in place and
    /// each header above its children, a column filter narrows the view and marks the header, and the header template
    /// shows the menu chevron on every data column but not on the checkbox column or the filler.
    /// </summary>
    private static void LiveGrid(string area)
    {
        try
        {
            var table = SampleTable(out _);
            var control = new DeviceAdvisor.Controls.SelectableTable { Table = table };
            control.Measure(new System.Windows.Size(900, 700));
            control.Arrange(new System.Windows.Rect(0, 0, 900, 700));
            control.UpdateLayout();

            control.SortBy(1, descending: true);
            var sorted = Describe(Blocks(control.Grid.Items.Cast<SelectableRow>().ToList()));
            var arrow = control.Grid.Columns[2].SortDirection == System.ComponentModel.ListSortDirection.Descending;
            var rowsStill = string.Join(",", table.Rows.Select(r => r.Name)) == "Small,Thumbnails,Logs,Big,Updates,Dumps,Admin,Mid,Cache,Temp,Other,Prefetch";

            control.SetColumnFilter(3, new[] { "Recommended" });
            var shown = control.Grid.Items.Cast<SelectableRow>().Count(r => r.IsItem);
            var marked = DeviceAdvisor.Controls.ColumnMenu.GetIsFiltered(control.Grid.Columns[4]);
            control.SetColumnFilter(3, null);
            control.ClearSort();
            var cleared = Describe(Blocks(control.Grid.Items.Cast<SelectableRow>().ToList()));
            control.UpdateLayout();

            var headers = Descendants<System.Windows.Controls.Primitives.DataGridColumnHeader>(control).ToList();
            // Visibility, not IsVisible: nothing off-screen is ever IsVisible, so only the template trigger is read here.
            bool HasChevron(System.Windows.Controls.Primitives.DataGridColumnHeader h) =>
                Descendants<System.Windows.Controls.Button>(h).Any(b => Equals(b.Tag, "column-menu") && b.Visibility == System.Windows.Visibility.Visible);
            var withChevron = headers.Count(h => h.Column is not null && HasChevron(h));
            var checkboxHeader = headers.FirstOrDefault(h => ReferenceEquals(h.Column, control.Grid.Columns[0]));
            var noChevronOnCheckbox = checkboxHeader is not null && !HasChevron(checkboxHeader);
            var noChevronOnFiller = headers.Where(h => h.Column is null).All(h => !HasChevron(h));

            var expectedSorted = "big[Dumps,Updates,Admin] mid[Temp,Cache] small[Thumbnails,Logs] other[Prefetch]";
            var expectedCleared = "small[Thumbnails,Logs] big[Updates,Dumps,Admin] mid[Cache,Temp] other[Prefetch]";
            if (headers.Count == 0)
                Skip(area + " · live grid", "the off-screen grid generated no column headers, so the header template was not checked");
            if (sorted == expectedSorted && arrow && rowsStill && shown == 3 && marked && cleared == expectedCleared
                && (headers.Count == 0 || (withChevron == table.Columns.Count && noChevronOnCheckbox && noChevronOnFiller)))
                Pass(area + " · live grid", $"Size descending through the view: {sorted} (rows not moved, arrow shown); Safety filter leaves {shown} rows and marks the header; Clear sort restores {cleared}; menu chevron on {withChevron} of {headers.Count} headers (not the checkbox column or the filler)");
            else
                Fail(area + " · live grid", $"sorted {sorted}; arrow {arrow}; rows unmoved {rowsStill}; filtered rows {shown}; header marked {marked}; cleared {cleared}; chevrons {withChevron} of {headers.Count} (checkbox column clear {noChevronOnCheckbox}, filler clear {noChevronOnFiller})");
        }
        catch (Exception ex)
        {
            Fail(area + " · live grid", ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// The column menu builds from its XAML, lists the values with the current filter ticked, searches, lets Apply
    /// through only what is ticked among the search results, and treats everything ticked as no filter at all.
    /// </summary>
    private static void LiveColumnMenu(string area)
    {
        try
        {
            var table = SampleTable(out _);
            var menu = new DeviceAdvisor.Controls.ColumnMenu();
            var calls = new List<string>();
            DeviceAdvisor.Controls.ColumnMenuRequest Request(IReadOnlySet<string>? allowed) => new()
            {
                Title = "Safety",
                Column = 3,
                Sort = System.ComponentModel.ListSortDirection.Ascending,
                Values = table.DistinctValues(3),
                Allowed = allowed,
                OnFilter = v => calls.Add(v is null ? "clear" : string.Join("+", v.OrderBy(x => x, StringComparer.Ordinal)))
            };
            void Apply() => menu.ApplyButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

            menu.Show(Request(new HashSet<string> { "Recommended" }));
            menu.Measure(new System.Windows.Size(400, 800));
            menu.Arrange(new System.Windows.Rect(0, 0, 400, 800));
            var listed = menu.ValueList.Items.Count;
            var partly = menu.SelectAllBox.IsChecked is null;
            menu.SearchValues.Text = "opt";
            var applyBlocked = !menu.ApplyButton.IsEnabled; // Optional is not ticked, so the search lets nothing through
            menu.SearchValues.Text = "rec";
            var searched = menu.ValueList.Items.Count;
            Apply();
            menu.Show(Request(null));
            var allTicked = menu.SelectAllBox.IsChecked == true;
            Apply();
            var outcome = string.Join(", ", calls);

            if (listed == 3 && partly && applyBlocked && searched == 1 && allTicked && outcome == "Recommended, clear")
                Pass(area + " · column menu", "lists the 3 Safety values with the filter ticked ((Select all) partly ticked); a search narrows the list and Apply lets through only the ticked matches; everything ticked applies as no filter");
            else
                Fail(area + " · column menu", $"listed {listed}; (Select all) partly {partly}; Apply blocked on an unticked search {applyBlocked}; search \"rec\" lists {searched}; all ticked {allTicked}; callbacks {outcome}");
        }
        catch (Exception ex)
        {
            Fail(area + " · column menu", ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// Rows added while a filter is active are judged as they arrive (a table rebuilt off screen never claims that
    /// everything matches), the hidden-ticked note counts them, and OrderedRows gives the list as the grid shows it.
    /// </summary>
    private static void AddedUnderFilter(string area)
    {
        try
        {
            var table = SampleTable(out _);
            table.SetColumnFilter(3, new[] { "Recommended" });
            var late = table.AddGroup("late", "Late");
            var headerHiddenFirst = !late.IsVisible && !late.MatchesFilter;
            var lateAdvanced = new SelectableRow(null, RowStatus.None, "Late Adv", "7 GB", "", "Advanced") { GroupKey = "late", IsChecked = true };
            table.Add(lateAdvanced);
            var headerStillHidden = !late.IsVisible;
            var lateRecommended = new SelectableRow(null, RowStatus.None, "Late Rec", "50 MB", "1", "Recommended") { GroupKey = "late" };
            table.Add(lateRecommended);
            var judged = headerHiddenFirst && headerStillHidden
                         && !lateAdvanced.MatchesFilter && !lateAdvanced.IsVisible
                         && lateRecommended.MatchesFilter && lateRecommended.IsVisible && late.IsVisible;
            var hidden = table.HiddenSelectedCount;
            var note = table.HiddenSelectedNote("removed");
            table.SortColumn = 1;
            table.SortDescending = true;
            var ordered = string.Join(",", table.OrderedRows().Select(r => r.Name));
            table.SortColumn = -1;
            var unsorted = string.Join(",", table.OrderedRows().Select(r => r.Name));

            if (judged && hidden == 1 && note.Contains("1 of them are ticked but hidden") && ordered == "Updates,Late Rec,Temp,Thumbnails"
                && unsorted == "Thumbnails,Updates,Temp,Late Rec")
                Pass(area + " · rows added under a filter", $"a new Advanced row is hidden at once and its group appears only with a Recommended child; the ticked hidden row is counted for the confirmation; the on-screen list is {ordered} sorted by Size, {unsorted} unsorted");
            else
                Fail(area + " · rows added under a filter", $"judged on arrival {judged}; hidden ticked {hidden}; note \"{note.Trim()}\"; ordered {ordered}; unsorted {unsorted}");
        }
        catch (Exception ex)
        {
            Fail(area + " · rows added under a filter", ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// The live grid through a rescan and a page switch: the Clear drops the view, one fresh view (sorted, filtered)
    /// takes the whole batch; Unloaded lets go of the view and the rows; Loaded attaches again.
    /// </summary>
    private static void LiveLifetime(string area)
    {
        try
        {
            var table = SampleTable(out _);
            var control = new DeviceAdvisor.Controls.SelectableTable { Table = table };
            control.Measure(new System.Windows.Size(900, 700));
            control.Arrange(new System.Windows.Rect(0, 0, 900, 700));
            control.SortBy(1, descending: true);
            control.SetColumnFilter(3, new[] { "Recommended", "Optional" });
            var firstView = control.Grid.ItemsSource;

            table.Clear();
            var cleared = control.Grid.ItemsSource is null;
            Fill(table);
            table.RecomputeGroups();
            Pump();
            var secondView = control.Grid.ItemsSource as System.Windows.Data.ListCollectionView;
            var rebuilt = secondView is not null && !ReferenceEquals(secondView, firstView) && secondView.CustomSort is not null
                          && Describe(Blocks(secondView.Cast<SelectableRow>().ToList())) == "big[Updates] mid[Temp,Cache] small[Thumbnails,Logs]";

            control.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.UnloadedEvent));
            var released = control.Grid.ItemsSource is null;
            table.Add(new SelectableRow(null, RowStatus.None, "While away", "1 MB", "", "Recommended") { GroupKey = "other" });
            Pump();
            var stayedAway = control.Grid.ItemsSource is null;
            control.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.LoadedEvent));
            var back = control.Grid.ItemsSource is System.Windows.Data.ListCollectionView third
                       && third.Cast<SelectableRow>().Any(r => r.Name == "While away")
                       && control.Grid.Columns[2].SortDirection == System.ComponentModel.ListSortDirection.Descending;

            if (cleared && rebuilt && released && stayedAway && back)
                Pass(area + " · view lifetime", "a rescan drops the view at the Clear and one fresh view, still sorted and filtered, takes the batch; Unloaded releases the view and the rows; Loaded attaches again with the rows added meanwhile and the sort arrow");
            else
                Fail(area + " · view lifetime", $"dropped at Clear {cleared}; rebuilt sorted and filtered {rebuilt}; released on Unloaded {released}; stayed away {stayedAway}; back on Loaded {back}");
        }
        catch (Exception ex)
        {
            Fail(area + " · view lifetime", ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Runs what is queued on the dispatcher (the grid coalesces row changes into a background refresh).</summary>
    private static void Pump() =>
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

    /// <summary>
    /// Four groups shaped like the Common cleaner: sizes in mixed units, a blank size, a count with a separator, and an
    /// administrator-only rule that cannot be ticked. Added in the order small, big, mid, other.
    /// </summary>
    private static SelectableTableData SampleTable(out Dictionary<string, SelectableRow> groups)
    {
        var table = new SelectableTableData("Rule", "Size", "Items", "Safety");
        groups = Fill(table);
        table.RecomputeGroups();
        return table;
    }

    /// <summary>Adds the sample rows to a table and returns its group headers by key.</summary>
    private static Dictionary<string, SelectableRow> Fill(SelectableTableData table)
    {
        var map = new Dictionary<string, SelectableRow>();
        void Group(string key, string title, params (string Name, string Size, string Items, string Safety, bool Selectable)[] rows)
        {
            map[key] = table.AddGroup(key, title);
            foreach (var r in rows)
                table.Add(new SelectableRow(null, RowStatus.None, r.Name, r.Size, r.Items, r.Safety) { GroupKey = key, IsSelectable = r.Selectable });
        }
        Group("small", "Small", ("Thumbnails", "300 MB", "12", "Recommended", true), ("Logs", "40 MB", "3", "Optional", true));
        Group("big", "Big", ("Updates", "1.2 GB", "1,200", "Recommended", true), ("Dumps", "2 TB", "", "Advanced", true), ("Admin", "—", "", "Advanced", false));
        Group("mid", "Mid", ("Cache", "5 MB", "9", "Optional", true), ("Temp", "900 MB", "40", "Recommended", true));
        Group("other", "Other", ("Prefetch", "10 MB", "", "Advanced", true));
        return map;
    }

    private static List<SelectableRow> Sorted(SelectableTableData table, int column, bool descending)
    {
        var comparer = table.CreateComparer(column, descending);
        var rows = table.Rows.ToList();
        rows.Sort((x, y) => comparer.Compare(x, y));
        return rows;
    }

    /// <summary>The rows as group blocks (key, child names), or null when a row is not directly under its own header.</summary>
    private static List<(string Key, List<string> Children)>? Blocks(List<SelectableRow> rows)
    {
        var blocks = new List<(string Key, List<string> Children)>();
        var seen = new HashSet<string>();
        foreach (var r in rows)
        {
            if (r.IsGroup)
            {
                if (!seen.Add(r.GroupKey)) return null;
                blocks.Add((r.GroupKey, new List<string>()));
            }
            else
            {
                if (blocks.Count == 0 || blocks[^1].Key != r.GroupKey) return null;
                blocks[^1].Children.Add(r.Name);
            }
        }
        return blocks;
    }

    private static string Describe(List<(string Key, List<string> Children)>? blocks) =>
        blocks is null ? "(a header was separated from its rows)" : string.Join(" ", blocks.Select(b => $"{b.Key}[{string.Join(",", b.Children)}]"));

    private static string Shown(IEnumerable<string> cells, string separator) =>
        string.Join(separator, cells.Select(c => c.Length == 0 ? "(blank)" : c));

    private static IEnumerable<T> Descendants<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var d in Descendants<T>(child)) yield return d;
        }
    }
}
