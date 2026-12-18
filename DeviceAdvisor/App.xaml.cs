using System.IO;
using System.Windows;
using System.Windows.Threading;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Installer;

namespace DeviceAdvisor;

public partial class App : Application
{
    /// <summary>True for the auto-update verbs: no window, no message box, ever (they may run as SYSTEM in session 0).</summary>
    private static bool _headless;

    protected override async void OnStartup(StartupEventArgs e)
    {
        // The scheduled auto-update run (and the MSI's clean-up) come first, before anything that assumes a desktop, a
        // theme or a user profile: as SYSTEM they log to the machine AutoUpdate folder and never read apps.json.
        var autoVerb = e.Args.FirstOrDefault(a => a.Equals(AutoUpdateManager.RunVerb, StringComparison.OrdinalIgnoreCase) ||
                                                  a.Equals(AutoUpdateManager.OffVerb, StringComparison.OrdinalIgnoreCase));
        if (autoVerb is not null)
        {
            await RunAutoUpdateVerbAsync(e, autoVerb.ToLowerInvariant());
            return;
        }

        Log.Init(e.Args);
        // The handlers go on before anything else can throw, so even a startup failure reaches the log.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("app", "Unobserved task exception: " + args.Exception.GetBaseException().Message, args.Exception);
            args.SetObserved();
        };
        // A process that ends without OnExit (Environment.Exit, a session ending) still gets its closing line;
        // Log.Shutdown runs once, whichever comes first.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Log.Shutdown(Environment.ExitCode);

        base.OnStartup(e);
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        QuestPDF.Settings.CheckIfAllTextGlyphsAreAvailable = false;

        var args = e.Args;
        UseUtf8Console(args);

        // Headless mode: DeviceAdvisor.exe --export "C:\path\report.pdf" [--export report.html] [--export report.json]
        // The format follows the extension (.html / .htm, .json, PDF otherwise); one scan feeds every file.
        var exportPaths = new List<string>();
        for (var i = 0; i + 1 < args.Length; i++)
            if (args[i].Equals("--export", StringComparison.OrdinalIgnoreCase)) exportPaths.Add(args[++i]);
        if (exportPaths.Count > 0)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var paths = exportPaths.Select(Path.GetFullPath).ToList();
            Log.Info("cli", "--export started: " + string.Join(", ", paths));
            Environment.ExitCode = 0;
            SystemProfile? profile = null;
            try
            {
                profile = await ProfileCollector.CollectAsync(null, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                Log.Error("cli", "--export failed: the inventory did not load: " + ex.Message, ex);
                foreach (var path in paths) WriteExportError(path, ex);
            }
            if (profile is not null)
            {
                var keys = profile.Sections.Select(s => s.Key).ToList();
                foreach (var path in paths)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        ReportExport.Write(profile, path, keys);
                        Log.Info("cli", $"--export: {ReportExport.Name(ReportExport.FormatFor(path))}, {profile.Sections.Count} section(s) written to {path}");
                    }
                    catch (Exception ex)
                    {
                        Environment.ExitCode = 1;
                        Log.Error("cli", $"--export failed for {path}: {ex.Message}", ex);
                        WriteExportError(path, ex);
                    }
                }
            }
            CliExit("--export");
            return;
        }

        // Internal: DeviceAdvisor.exe --volumecache <size|purge> <handler key> <volume>
        // Drives one of Windows' own cleanup handlers in a throw-away process, because several of them fault when
        // they are called by anything but cleanmgr.exe and must not be able to take the app down.
        var vcIndex = Array.FindIndex(args, a => a.Equals("--volumecache", StringComparison.OrdinalIgnoreCase));
        if (vcIndex >= 0 && vcIndex + 2 < args.Length)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                Environment.ExitCode = Services.Apps.VolumeCaches.RunIsolated(
                    args[vcIndex + 1], args[vcIndex + 2],
                    vcIndex + 3 < args.Length ? args[vcIndex + 3] : "",
                    vcIndex + 4 < args.Length ? args[vcIndex + 4] : "");
            }
            catch (Exception ex)
            {
                Console.Out.WriteLine("ERROR=" + ex.Message);
                Environment.ExitCode = 1;
            }
            Shutdown();
            return;
        }

        // Headless clean: DeviceAdvisor.exe --clean [--advanced] [--quiet]
        // Runs the selection saved by the Disk Cleaner page, writes one line to the action log and exits.
        if (args.Any(a => a.Equals("--clean", StringComparison.OrdinalIgnoreCase)))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var advanced = args.Any(a => a.Equals("--advanced", StringComparison.OrdinalIgnoreCase));
            var quiet = args.Any(a => a.Equals("--quiet", StringComparison.OrdinalIgnoreCase));
            Log.Info("cli", "--clean started" + (advanced ? " (--advanced)" : "") + (quiet ? " (--quiet)" : ""));
            try
            {
                var (code, line) = await Services.Apps.DiskCleanerService.RunHeadlessAsync(advanced, quiet, CancellationToken.None);
                Environment.ExitCode = code;
                Log.Info("cli", "--clean finished: " + line);
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                Log.Error("cli", "--clean failed: " + ex.Message, ex);
                Services.Apps.ActionLog.Write("app-clean", "cli", advanced ? "--clean --advanced" : "--clean", 0, "failed: " + ex.Message);
                if (!quiet) Console.Error.WriteLine(ex.Message);
            }
            CliExit("--clean");
            return;
        }

        // Headless force delete: DeviceAdvisor.exe --force-delete "<path>" ["<path>" ...] [--take-ownership] [--yes] [--allow-unc]
        // Runs the same unlock/delete ladder with no window. A blocked path is never deleted, even with --yes.
        var fdIndex = Array.FindIndex(args, a => a.Equals("--force-delete", StringComparison.OrdinalIgnoreCase));
        if (fdIndex >= 0)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var takeOwnership = args.Any(a => a.Equals("--take-ownership", StringComparison.OrdinalIgnoreCase));
            var yes = args.Any(a => a.Equals("--yes", StringComparison.OrdinalIgnoreCase));
            var allowUnc = args.Any(a => a.Equals("--allow-unc", StringComparison.OrdinalIgnoreCase));
            var paths = args.Skip(fdIndex + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
            Log.Info("cli", $"--force-delete started: {paths.Count} path(s)" + (takeOwnership ? " --take-ownership" : "") +
                            (yes ? " --yes" : " (dry run)") + (allowUnc ? " --allow-unc" : "") +
                            (paths.Count > 0 ? ": " + string.Join("; ", paths) : ""));
            try
            {
                if (paths.Count == 0)
                {
                    Log.Warn("cli", "--force-delete: no path was given");
                    Console.Error.WriteLine("Usage: DeviceAdvisor.exe --force-delete \"<path>\" [\"<path>\" ...] [--take-ownership] [--yes] [--allow-unc]");
                    Environment.ExitCode = 1;
                }
                else
                {
                    Environment.ExitCode = Services.Apps.ForceDeleteService.RunHeadless(paths, takeOwnership, yes, allowUnc);
                }
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                Log.Error("cli", "--force-delete failed: " + ex.Message, ex);
                Services.Apps.ActionLog.Write("app-unlock", "cli", "--force-delete", 0, "failed: " + ex.Message);
                Console.Error.WriteLine(ex.Message);
            }
            CliExit("--force-delete");
            return;
        }

        // Headless registry fix: DeviceAdvisor.exe --registry-clean --safe [--yes]
        // Safe categories only, every key backed up first; a dry run unless --yes is given.
        if (args.Any(a => a.Equals("--registry-clean", StringComparison.OrdinalIgnoreCase)))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var safe = args.Any(a => a.Equals("--safe", StringComparison.OrdinalIgnoreCase));
            var yes = args.Any(a => a.Equals("--yes", StringComparison.OrdinalIgnoreCase));
            Log.Info("cli", "--registry-clean started" + (safe ? " --safe" : "") + (yes ? " --yes" : " (dry run)"));
            try
            {
                Environment.ExitCode = await Services.Apps.RegistryHealthService.RunHeadlessAsync(safe, yes, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                Log.Error("cli", "--registry-clean failed: " + ex.Message, ex);
                Services.Apps.ActionLog.Write(Services.Apps.RegistryHealthService.AppKey, "cli", "--registry-clean", 0, "failed: " + ex.Message);
                Console.Error.WriteLine(ex.Message);
            }
            CliExit("--registry-clean");
            return;
        }

        // Diagnostic mode: DeviceAdvisor.exe --selftest "C:\path\report.md" (builds every blade, exercises safe actions, writes a report)
        var selfTestIndex = Array.FindIndex(args, a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase));
        if (selfTestIndex >= 0 && selfTestIndex + 1 < args.Length)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var report = Path.GetFullPath(args[selfTestIndex + 1]);
            Log.Info("cli", "--selftest started: report " + report);
            try
            {
                await SelfTest.RunAsync(new ViewModels.MainViewModel(), report);
                Environment.ExitCode = 0;
                Log.Info("cli", "--selftest finished: report written to " + report);
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                Log.Error("cli", "--selftest failed: " + ex.Message, ex);
                try { File.WriteAllText(report + ".error.txt", ex.ToString()); } catch { }
            }
            CliExit("--selftest");
            return;
        }

        // Diagnostic mode: DeviceAdvisor.exe --screenshots "C:\path\dir" (renders every page to PNG, then exits)
        var shotsIndex = Array.FindIndex(args, a => a.Equals("--screenshots", StringComparison.OrdinalIgnoreCase));
        var screenshotDir = shotsIndex >= 0 && shotsIndex + 1 < args.Length ? Path.GetFullPath(args[shotsIndex + 1]) : null;
        if (screenshotDir is not null) Log.Info("cli", "--screenshots started: " + screenshotDir);

        // Screenshots drive the Installer page too: WinGet may only read, and auto-update stays in a throw-away folder
        // with Task Scheduler skipped (in-process; never from the environment).
        if (screenshotDir is not null) UseInstallerTestMode(Path.Combine(screenshotDir, "autoupdate-test"));

        // Before the window exists, so it opens in the saved theme rather than switching after it is shown.
        ThemeService.Initialize(args);
        var window = new MainWindow(screenshotDir);
        MainWindow = window;
        window.Show();
        Log.Info("app", "Main window shown");
        // An elevated start refreshes the machine auto-update task's staged copy when this exe is newer.
        if (screenshotDir is null) _ = Task.Run(AutoUpdateManager.RefreshStagedCopyAtStartup);
        // Lockup detection runs only while there is a window to lock up; OnExit stops it.
        UiWatchdog.Start(Dispatcher, window.DataContext as ViewModels.MainViewModel);
    }

    /// <summary>
    /// The headless modes print paths and text with "—" and "›" in them. Console.Out would encode them in the console's
    /// code page, so a redirected --registry-clean, --force-delete or --clean showed "?" marks; stdout and stderr are
    /// written as UTF-8 (no byte-order mark) instead. --volumecache is left alone: its output is read back by the
    /// parent process with the default encoding, and the two must keep matching.
    /// </summary>
    private static void UseUtf8Console(string[] args)
    {
        if (args.Any(a => a.Equals("--volumecache", StringComparison.OrdinalIgnoreCase))) return;
        try
        {
            var utf8 = new System.Text.UTF8Encoding(false);
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
        }
        catch
        {
            // No standard handles (an ordinary windowed start): nothing to fix.
        }
    }

    /// <summary>
    /// DeviceAdvisor.exe --winget-autoupdate: one auto-update cycle (the weekly task), exit 0 / 3 / 3010.
    /// DeviceAdvisor.exe --winget-autoupdate-off: removes the tasks, the staged copies and Device Advisor's files in the AutoUpdate folders (the MSI
    /// runs it on removal), exit 0 / 3. Neither shows a window or a message box; every failure goes to the log.
    /// </summary>
    private async Task RunAutoUpdateVerbAsync(StartupEventArgs e, string verb)
    {
        _headless = true;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            if (AutoUpdateManager.IsSystem)
            {
                var machine = AutoUpdateManager.MachineFolder;
                // Only into the machine folder when it passes the trust check; otherwise (and for the off verb, which
                // deletes that folder) the system temp folder.
                var useMachine = verb == AutoUpdateManager.RunVerb && AutoUpdateManager.CheckFolder(machine).Count == 0;
                var root = useMachine ? machine : Path.Combine(Path.GetTempPath(), "DeviceAdvisor");
                Log.ForcedFolder = Path.Combine(root, AutoUpdateManager.LogsFolderName);
                Services.Apps.ActionLog.FileOverride = Path.Combine(root, AutoUpdateManager.ActionsLogName);
            }
        }
        catch
        {
        }
        Log.Init(e.Args);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("app", "Unobserved task exception: " + args.Exception.GetBaseException().Message, args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Log.Shutdown(Environment.ExitCode);
        base.OnStartup(e);
        Log.Info("cli", $"{verb} started as {Environment.UserName}" + (AutoUpdateManager.IsSystem ? " (SYSTEM)" : "") + $", exe {Environment.ProcessPath}");
        try
        {
            Environment.ExitCode = verb == AutoUpdateManager.RunVerb
                ? await AutoUpdateManager.RunCycleAsync()
                : await Task.Run(AutoUpdateManager.RemoveEverything);
        }
        catch (Exception ex)
        {
            Environment.ExitCode = 3;
            Log.Error("cli", verb + " failed: " + ex.Message, ex);
        }
        CliExit(verb);
    }

    /// <summary>The self-test and --screenshots: WinGet may only read, Task Scheduler is never touched, auto-update lives in <paramref name="folder"/>.</summary>
    internal static void UseInstallerTestMode(string folder)
    {
        Services.Installer.InstallerTestMode.Enter(folder);
    }

    /// <summary>A failed --export leaves &lt;file&gt;.error.txt beside the file it could not write.</summary>
    private static void WriteExportError(string path, Exception ex)
    {
        try
        {
            File.WriteAllText(path + ".error.txt", ex.ToString());
        }
        catch
        {
        }
    }

    /// <summary>Every headless mode ends here: its exit code goes to the log, then the app shuts down.</summary>
    private void CliExit(string mode)
    {
        Log.Info("cli", $"{mode} exit code {Environment.ExitCode}");
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        UiWatchdog.Stop();
        // The headless modes set Environment.ExitCode and call Shutdown() without a code; log what the process returns.
        Log.Shutdown(e.ApplicationExitCode != 0 ? e.ApplicationExitCode : Environment.ExitCode);
        base.OnExit(e);
    }

    /// <summary>Last chance for an exception on a worker thread; the process is usually ending, so flush first.</summary>
    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        Log.Fatal("app", "Unhandled exception" + (e.IsTerminating ? " (the process is ending)" : "") + ": " +
                         (ex?.Message ?? e.ExceptionObject?.ToString() ?? "unknown"), ex);
        Log.Flush();
    }

    /// <summary>The central catch for async void command handlers: log it, get it onto the disk, then tell the user.</summary>
    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Fatal("app", "Unhandled exception on the UI thread: " + e.Exception.Message, e.Exception);
        Log.Flush();
        if (_headless)
        {
            // No one can answer a message box in session 0: end the run with a failure instead of hanging.
            e.Handled = true;
            Environment.ExitCode = 3;
            Current?.Shutdown(3);
            return;
        }
        MessageBox.Show(
            "An unexpected error occurred.\n\n" + e.Exception.Message,
            "Device Advisor",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
