using System.IO;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.Services.Collectors;
using DeviceAdvisor.ViewModels;
using DeviceAdvisor.ViewModels.Apps;
using Microsoft.Win32;

namespace DeviceAdvisor.Services;

/// <summary>
/// Uninstaller checks. Command parsing and building run on synthetic strings. The end-to-end run uninstalls only an
/// entry the test seeds itself under HKCU\...\Uninstall\DeviceAdvisor-SelfTest-&lt;random&gt;, whose "uninstaller" is a
/// .cmd the test writes; no real program's uninstaller is ever started, and everything seeded is removed afterwards.
/// </summary>
public static partial class SelfTest
{
    private const string UninstallRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string SelfTestKeyParent = @"Software\DeviceAdvisor-SelfTest";
    private const string SelfTestPublisher = "DeviceAdvisor-SelfTest";

    private static async Task UninstallerTestsAsync(MainViewModel vm, bool elevated)
    {
        DfGuarded("Uninstaller · parsing", UninstallerParsing);
        DfGuarded("Uninstaller · commands", UninstallerCommandBuilding);
        DfGuarded("Uninstaller · rules", () => UninstallerRules(elevated));
        DfGuarded("Uninstaller · page", () => UninstallerPage(vm, elevated));
        DfGuarded("Uninstaller · cancel", () => UninstallerCancel(vm));
        try
        {
            await UninstallerEndToEndAsync(vm, elevated);
        }
        catch (Exception ex)
        {
            Fail("Uninstaller · end to end", ex.GetType().Name + ": " + ex.Message);
        }
        try
        {
            await UninstallerStatusesAsync();
        }
        catch (Exception ex)
        {
            Fail("Uninstaller · statuses", ex.GetType().Name + ": " + ex.Message);
        }
        try
        {
            await RegistryRestoreKindsAsync();
        }
        catch (Exception ex)
        {
            Fail("Restore · registry", ex.GetType().Name + ": " + ex.Message);
        }
        DfGuarded("Uninstaller · anchored matches", () => UninstallerAnchoredMatches(elevated));
        try
        {
            await UninstallerRecycleBinRestoreAsync();
        }
        catch (Exception ex)
        {
            Fail("Uninstaller · Recycle Bin restore", ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ only anchored matches start ticked
    /// <summary>
    /// "Python 3.12.1 (64-bit)" uninstalled while "Python 3.11.9 (64-bit)" and "Python Launcher" stay. Seeded under a temp
    /// sandbox and HKCU\Software\DeviceAdvisor-SelfTest\&lt;random&gt;\Software: a bare "Python" folder and key holding other
    /// versions' data, the publisher's "Python" (the start of other products' names), a full-name folder holding a 3.11
    /// folder, and a clean publisher\full-name folder and key. Only the install folder and the clean anchored matches may
    /// start ticked.
    /// </summary>
    private static void UninstallerAnchoredMatches(bool elevated)
    {
        const string area = "Uninstaller · anchored matches";
        const string psf = "Python Software Foundation";
        const string full = "Python 3.12.1 (64-bit)";
        var token = Guid.NewGuid().ToString("N")[..8];
        var sandbox = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-SelfTest-py-" + token);
        var appData = Path.Combine(sandbox, "AppData");
        var install = Path.Combine(sandbox, "Programs", "Python312");
        var keyRoot = SelfTestKeyParent + "\\" + token;
        var hkcu = Registry.CurrentUser;
        try
        {
            Directory.CreateDirectory(install);
            File.WriteAllText(Path.Combine(install, "python.exe"), "not a program");
            foreach (var d in new[] { @"Python\Python311\site-packages", @"Python\Python312\site-packages", psf + @"\Python", full + @"\3.11", psf + "\\" + full })
                Directory.CreateDirectory(Path.Combine(appData, d));
            foreach (var k in new[] { @"Software\Python\PythonCore\3.11", @"Software\Python\PythonCore\3.12", @"Software\Python\ContinuumAnalytics" })
                hkcu.CreateSubKey(keyRoot + "\\" + k, true)?.Dispose();
            using (var k = hkcu.CreateSubKey(keyRoot + @"\Software\" + psf + "\\" + full, true)) k.SetValue("selftest", "seeded");

            var s = new SoftwareItem { Name = full, Version = "3.12.1150.0", Publisher = psf, InstallLocation = install };
            var others = new List<SoftwareItem>
            {
                new() { Name = "Python 3.11.9 (64-bit)", Version = "3.11.9150.0", Publisher = psf, InstallLocation = Path.Combine(sandbox, "Programs", "Python311") },
                new() { Name = "Python Launcher", Version = "3.12.1150.0", Publisher = psf }
            };
            var scope = new UninstallerService.ScanScope
            {
                FolderBases = new List<string> { appData }, ShortcutFolders = new List<string>(),
                RegistryRoots = new List<string> { @"HKCU\" + keyRoot + @"\Software" }, Services = false, Tasks = false
            };
            var found = UninstallerService.ScanLeftovers(s, others, elevated, scope);
            LeftoverItem? Get(string path) => found.FirstOrDefault(l => l.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            string Show(LeftoverItem? l) => l is null ? "not found" : l.ConfidenceText;

            var own = Get(install);
            DfCheck(area, own is { Confidence: LeftoverConfidence.Certain } && own.Reason.Contains("install location"),
                "the application's own install folder starts ticked (certain): " + own?.Reason);

            var bare = Get(Path.Combine(appData, "Python"));
            var bareKey = Get(@"HKCU\" + keyRoot + @"\Software\Python");
            DfCheck(area, bare is { Confidence: LeftoverConfidence.Uncertain } && bare.Reason.Contains("product alone") && bare.Reason.Contains("Python311") &&
                          bareKey is { Confidence: LeftoverConfidence.Uncertain } && bareKey.Reason.Contains("product alone") && bareKey.Reason.Contains(@"PythonCore\3.11"),
                $"a bare \"Python\" folder ({Show(bare)}) and key ({Show(bareKey)}) are \"Check first\", and say they rest on the product name and hold other versions: {bareKey?.Reason}");

            var prefix = Get(Path.Combine(appData, psf, "Python"));
            DfCheck(area, prefix is { Confidence: LeftoverConfidence.Uncertain } && prefix.Reason.Contains("start of another installed application's name"),
                $"the publisher's \"Python\" folder is \"Check first\" because other installed products' names start with it ({Show(prefix)}): {prefix?.Reason}");

            var mixed = Get(Path.Combine(appData, full));
            DfCheck(area, mixed is { Confidence: LeftoverConfidence.Uncertain } && mixed.Reason.Contains("version included") && mixed.Reason.Contains("3.11"),
                $"a full-name folder that holds a 3.11 folder is \"Check first\" ({Show(mixed)}): {mixed?.Reason}");

            var anchoredFolder = Get(Path.Combine(appData, psf, full));
            var anchoredKey = Get(@"HKCU\" + keyRoot + @"\Software\" + psf + "\\" + full);
            DfCheck(area, anchoredFolder is { Confidence: LeftoverConfidence.Likely } && anchoredKey is { Confidence: LeftoverConfidence.Likely } &&
                          anchoredKey.Reason.Contains("publisher and product"),
                $"a clean {psf}\\{full} folder ({Show(anchoredFolder)}) and key ({Show(anchoredKey)}) are anchored to this release and start ticked");

            var ticked = found.Where(l => l.Confidence != LeftoverConfidence.Uncertain).Select(l => l.Path).ToList();
            DfCheck(area, ticked.Count == 3 && !found.Any(l => l.Path.EndsWith("\\" + psf, StringComparison.OrdinalIgnoreCase)),
                $"exactly 3 of {found.Count} matches would start ticked, and the publisher folder is not offered while other products of it are installed: " +
                string.Join(" | ", found.Select(l => Path.GetFileName(l.Path) + " " + l.ConfidenceText)));
        }
        finally
        {
            TryDeleteDir(sandbox);
            try
            {
                hkcu.DeleteSubKeyTree(keyRoot, false);
                bool emptyParent;
                using (var key = hkcu.OpenSubKey(SelfTestKeyParent))
                    emptyParent = key is { SubKeyCount: 0, ValueCount: 0 };
                if (emptyParent) hkcu.DeleteSubKey(SelfTestKeyParent, false);
            }
            catch (Exception ex)
            {
                Fail(area, @"the test key HKCU\" + keyRoot + " could not be removed: " + ex.Message);
            }
        }
    }

    // ------------------------------------------------------------------ leftovers sent to the Recycle Bin come back
    /// <summary>
    /// A seeded leftover folder in temp (inside the profile) removed in the default mode goes to the Recycle Bin; the run
    /// records it, the Restore Center lists it, and restoring the run takes it back out of the Recycle Bin.
    /// </summary>
    private static async Task UninstallerRecycleBinRestoreAsync()
    {
        const string area = "Uninstaller · Recycle Bin restore";
        var root = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-SelfTest-bin-" + Guid.NewGuid().ToString("N")[..8]);
        var folder = Path.Combine(root, "Leftover");
        var file = Path.Combine(folder, "settings.ini");
        string? runId = null;
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(file, "[seeded]\nvalue=1\n");
            var leftover = new LeftoverItem
            {
                Kind = LeftoverKind.Folder, Path = folder, Name = "Leftover", App = "Self-test", Confidence = LeftoverConfidence.Certain, Reason = "Seeded by the self-test."
            };
            var outcome = await UninstallerService.RemoveLeftoversAsync(new[] { leftover }, DeleteMode.RecycleBin, null, CancellationToken.None);
            runId = outcome.RunId;
            var run = runId is null ? null : FileOps.ListRuns(UninstallerService.AppKey).FirstOrDefault(r => r.RunId == runId);
            var recorded = run is null ? new List<UninstallerService.RecycledRecord>() : UninstallerService.RecycledIn(run.Folder);
            DfCheck(area, !Directory.Exists(folder) && outcome.Recycled == 1 && run is not null && recorded.Count == 1 &&
                          outcome.Summary.Contains("Recycle Bin") && leftover.Outcome.Contains("Recycle Bin"),
                "a leftover inside the profile went to the Recycle Bin, and the run in the Restore Center records it: " + outcome.Summary);
            if (run is null) return;

            var blade = BladeFactory.RestoreCenter(VmForBlades!);
            var listed = blade.Groups.SelectMany(g => g.Sections).Any(sec => sec.Title == "Sent to the Recycle Bin" && sec.Rows.Any(r => r.Value == folder));
            DfCheck(area, listed, "the Restore Center blade lists it under \"Sent to the Recycle Bin\" and says how it comes back");

            var restored = await Task.Run(() => UninstallerService.RestoreRecycled(run, overwrite: false));
            DfCheck(area, restored.Ok && File.Exists(file) && File.ReadAllText(file) == "[seeded]\nvalue=1\n",
                "restoring the run takes the folder back out of the Recycle Bin with its content: " + restored.Message.Split('\n')[0]);
            var again = UninstallerService.RestoreRecycled(run, overwrite: false);
            DfCheck(area, !again.Ok && again.Message.Contains("no longer"), "a second restore says it is no longer in the Recycle Bin rather than guessing: " + again.Message.Split('\n')[0]);
        }
        finally
        {
            if (!Directory.Exists(folder)) TakeBackFromRecycleBin(folder);
            TryDeleteDir(root);
            if (runId is not null && FileOps.ListRuns(UninstallerService.AppKey).FirstOrDefault(r => r.RunId == runId) is { } item && !FileOps.DeleteRun(item).Ok)
                Fail(area, "the test's run " + runId + " could not be deleted");
        }
    }

    // ------------------------------------------------------------------ restoring the two kinds of registry export
    /// <summary>
    /// (a) A Disk Cleaner clear, through the real rule path: values and sub-keys deleted inside keys that stay. Restored
    /// without "replace", everything comes back value for value, because the key being there is the normal case.
    /// (b) A whole key deleted through the Uninstaller's leftover removal, then recreated with another value: left alone
    /// without "replace", merged back with it. All under HKCU\Software\DeviceAdvisor-SelfTest\&lt;random&gt;.
    /// </summary>
    private static async Task RegistryRestoreKindsAsync()
    {
        const string area = "Restore · registry";
        var hkcu = Registry.CurrentUser;
        var root = SelfTestKeyParent + "\\" + Guid.NewGuid().ToString("N")[..8];
        var valuesPath = root + @"\Values";
        var subkeysPath = root + @"\Subkeys";
        var wholePath = root + @"\Whole";
        var runs = new List<(string app, string id)>();
        try
        {
            // ---- (a) contents cleared by the Disk Cleaner, key kept ----
            using (var key = hkcu.CreateSubKey(valuesPath, true))
            {
                for (var i = 1; i <= 3; i++) key.SetValue("selftest-value-" + i, "payload " + i);
                key.SetValue("selftest-number", 42, RegistryValueKind.DWord);
                using var kept = key.CreateSubKey("KeptChild", true);
                kept.SetValue("inside", "stays");
            }
            using (var key = hkcu.CreateSubKey(subkeysPath, true))
            {
                key.SetValue("own", "stays");
                foreach (var child in new[] { "ChildA", "ChildB" })
                {
                    using var sub = key.CreateSubKey(child, true);
                    sub.SetValue("inside", "goes with " + child);
                }
            }
            var rules = new[]
            {
                SeedRule("selftest-restore-values", CleanMethod.Registry, new CleanLocation { Hive = "HKCU", Path = valuesPath, RegMode = "values" }),
                SeedRule("selftest-restore-subkeys", CleanMethod.Registry, new CleanLocation { Hive = "HKCU", Path = subkeysPath, RegMode = "subkeys" })
            };
            var options = new DiskCleanerService.Options { Mode = DeleteMode.Backup, RestorePointFirst = false, IncludeHandlers = false };
            DiskCleanerService.Scan(rules, options, null, CancellationToken.None);
            var outcome = await DiskCleanerService.CleanAsync(rules, options, new Progress<string>(), CancellationToken.None);
            runs.AddRange(outcome.BackupRunIds.Select(id => (DiskCleanerService.AppKey, id)));
            string? Value(string path, string name)
            {
                using var k = hkcu.OpenSubKey(path);
                return k?.GetValue(name)?.ToString();
            }
            bool Exists(string path)
            {
                using var k = hkcu.OpenSubKey(path);
                return k is not null;
            }
            var cleared = Value(valuesPath, "selftest-value-1") is null && !Exists(subkeysPath + @"\ChildA") && Exists(valuesPath) && Exists(subkeysPath);
            var run = outcome.BackupRunId is null ? null : FileOps.ListRuns(DiskCleanerService.AppKey).FirstOrDefault(r => r.RunId == outcome.BackupRunId);
            var kinds = run is null ? new List<RegistryExportKind>() : FileOps.RegistryExports(run.Folder).Select(FileOps.RegistryExportKindOf).ToList();
            DfCheck(area, cleared && run is not null && kinds.Count == 2 && kinds.All(k => k == RegistryExportKind.Contents),
                $"the Disk Cleaner cleared values and sub-keys inside two kept keys, and its {kinds.Count} export(s) are contents exports (cleared: {cleared})");
            if (run is not null)
            {
                var restore = await Task.Run(() => FileOps.RestoreRun(run, overwrite: false, null, CancellationToken.None));
                var back = Enumerable.Range(1, 3).All(i => Value(valuesPath, "selftest-value-" + i) == "payload " + i) && Value(valuesPath, "selftest-number") == "42" &&
                           Value(valuesPath + @"\KeptChild", "inside") == "stays" && Value(subkeysPath, "own") == "stays" &&
                           Value(subkeysPath + @"\ChildA", "inside") == "goes with ChildA" && Value(subkeysPath + @"\ChildB", "inside") == "goes with ChildB";
                DfCheck(area, restore.Ok && back && restore.Message.Contains("2 registry key(s) merged back"),
                    "a Disk Cleaner registry clear restored without \"replace\" comes back value for value, although its keys are still there: " + restore.Message.Split('\n')[0]);
            }

            // ---- (b) a whole key deleted by the Uninstaller, then recreated ----
            using (var key = hkcu.CreateSubKey(wholePath, true))
            {
                key.SetValue("Theme", "dark");
                key.SetValue("OnlyInBackup", "yes");
            }
            var leftover = new LeftoverItem
            {
                Kind = LeftoverKind.RegistryKey, Path = @"HKCU\" + wholePath, Name = "Whole", App = "Self-test", Confidence = LeftoverConfidence.Likely,
                Reason = "A key the self-test seeded."
            };
            var removal = await UninstallerService.RemoveLeftoversAsync(new[] { leftover }, DeleteMode.Backup, null, CancellationToken.None);
            if (removal.RunId is not null) runs.Add((UninstallerService.AppKey, removal.RunId));
            var wholeRun = removal.RunId is null ? null : FileOps.ListRuns(UninstallerService.AppKey).FirstOrDefault(r => r.RunId == removal.RunId);
            var wholeKinds = wholeRun is null ? new List<RegistryExportKind>() : FileOps.RegistryExports(wholeRun.Folder).Select(FileOps.RegistryExportKindOf).ToList();
            DfCheck(area, leftover.Removed && !Exists(wholePath) && wholeKinds.SequenceEqual(new[] { RegistryExportKind.WholeKey }),
                "the Uninstaller deleted the whole key and recorded its export as a whole-key export");
            if (wholeRun is null) return;

            using (var key = hkcu.CreateSubKey(wholePath, true)) key.SetValue("Theme", "light");
            var keep = await Task.Run(() => FileOps.RestoreRun(wholeRun, overwrite: false, null, CancellationToken.None));
            DfCheck(area, Value(wholePath, "Theme") == "light" && Value(wholePath, "OnlyInBackup") is null && keep.Message.Contains("left alone because the key is there again"),
                "without \"replace\", a deleted key that exists again is left alone: " + keep.Message.Split('\n')[0]);
            var replace = await Task.Run(() => FileOps.RestoreRun(wholeRun, overwrite: true, null, CancellationToken.None));
            DfCheck(area, replace.Ok && Value(wholePath, "Theme") == "dark" && Value(wholePath, "OnlyInBackup") == "yes",
                "with \"replace\", it is merged back over the recreated key: " + replace.Message.Split('\n')[0]);
        }
        finally
        {
            foreach (var (app, id) in runs.Distinct())
            {
                var item = FileOps.ListRuns(app).FirstOrDefault(r => r.RunId == id);
                if (item is not null && !FileOps.DeleteRun(item).Ok) Fail(area, "the test's backup run " + id + " could not be deleted");
            }
            try
            {
                hkcu.DeleteSubKeyTree(root, false);
                bool emptyParent;
                using (var key = hkcu.OpenSubKey(SelfTestKeyParent))
                    emptyParent = key is { SubKeyCount: 0, ValueCount: 0 };
                if (emptyParent) hkcu.DeleteSubKey(SelfTestKeyParent, false);
            }
            catch (Exception ex)
            {
                Fail(area, @"the test key HKCU\" + root + " could not be removed: " + ex.Message);
            }
        }
    }

    // ------------------------------------------------------------------ UninstallString parsing
    private static void UninstallerParsing()
    {
        const string area = "Uninstaller · parsing";
        var cases = new (string input, string program, string args)[]
        {
            ("\"C:\\Program Files\\Foo\\unins000.exe\"", @"C:\Program Files\Foo\unins000.exe", ""),
            ("\"C:\\Program Files\\Foo\\uninst.exe\" /S", @"C:\Program Files\Foo\uninst.exe", "/S"),
            (@"C:\Program Files\Foo Bar\uninstall.exe /quiet /norestart", @"C:\Program Files\Foo Bar\uninstall.exe", "/quiet /norestart"),
            (@"C:\Program Files (x86)\Foo\Update.exe --uninstall -s", @"C:\Program Files (x86)\Foo\Update.exe", "--uninstall -s"),
            ("MsiExec.exe /I{12345678-90AB-CDEF-1234-567890ABCDEF}", "MsiExec.exe", "/I{12345678-90AB-CDEF-1234-567890ABCDEF}"),
            ("rundll32.exe \"C:\\Program Files\\X\\x.dll\",Uninstall", "rundll32.exe", "\"C:\\Program Files\\X\\x.dll\",Uninstall"),
            (@"C:\Tools\remove.cmd /all", @"C:\Tools\remove.cmd", "/all"),
            ("  \"C:\\A\\b.exe\"   /x  ", @"C:\A\b.exe", "/x")
        };
        var wrong = new List<string>();
        foreach (var (input, program, args) in cases)
        {
            var r = UninstallCommands.Split(input);
            if (r is null || r.Value.program != program || r.Value.args != args)
                wrong.Add($"[{input}] → {(r is null ? "null" : "[" + r.Value.program + "] [" + r.Value.args + "]")}");
        }
        DfCheck(area, wrong.Count == 0, wrong.Count == 0
            ? $"{cases.Length} command lines split into program and arguments: quoted, unquoted with spaces, bare names, scripts"
            : "wrong split: " + string.Join(" | ", wrong));

        // An unquoted path where an earlier ".exe " is only part of a folder name: the file that exists wins.
        const string tricky = @"C:\Tools\a.exe dir\b.exe /x";
        var plain = UninstallCommands.Split(tricky);
        var probed = UninstallCommands.Split(tricky, p => p == @"C:\Tools\a.exe dir\b.exe");
        DfCheck(area, plain?.program == @"C:\Tools\a.exe" && probed?.program == @"C:\Tools\a.exe dir\b.exe" && probed?.args == "/x",
            $"an ambiguous unquoted path takes the candidate that exists ({probed?.program}), and the first one without a probe ({plain?.program})");

        var env = UninstallCommands.Split(@"%SystemRoot%\un.exe /S");
        DfCheck(area, string.Equals(env?.program, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "un.exe"), StringComparison.OrdinalIgnoreCase),
            "environment variables are expanded: " + env?.program);

        DfCheck(area, UninstallCommands.Split("\"C:\\x\\un.exe /S") is null && UninstallCommands.Split("") is null && UninstallCommands.Split("\"\" /S") is null &&
                      UninstallCommands.Split(null) is null,
            "an unterminated quote, empty quotes and an empty command are refused rather than guessed at");

        const string g = "{12345678-90AB-CDEF-1234-567890ABCDEF}";
        var codes = new[]
        {
            UninstallCommands.MsiProductCode("MsiExec.exe /I" + g.ToLowerInvariant()),
            UninstallCommands.MsiProductCode("MsiExec.exe /X" + g),
            UninstallCommands.MsiProductCode("\"C:\\Windows\\System32\\msiexec.exe\" /x " + g + " /qn"),
            UninstallCommands.MsiProductCode("msiexec /uninstall " + g)
        };
        DfCheck(area, codes.All(c => c == g),
            "the product code is read after /I, /X, /x with a space and /uninstall, by name or full path: " + string.Join(", ", codes.Select(c => c ?? "null")));
        DfCheck(area, UninstallCommands.MsiProductCode(@"C:\Program Files\Foo\setup.exe /x " + g) is null && UninstallCommands.MsiProductCode("MsiExec.exe /I") is null,
            "a product code is only taken from msiexec itself, and msiexec without one gives none");
    }

    // ------------------------------------------------------------------ command building
    private static void UninstallerCommandBuilding()
    {
        const string area = "Uninstaller · commands";
        const string g = "{12345678-90AB-CDEF-1234-567890ABCDEF}";
        var msiexec = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");

        // MSI: an /I in the registered command becomes /X; quiet mode adds /qb /norestart.
        var msiByString = new SoftwareItem { Name = "Foo", IsMsi = true, UninstallString = "MsiExec.exe /I" + g };
        var i = UninstallCommands.Build(msiByString, quiet: false);
        var q = UninstallCommands.Build(msiByString, quiet: true);
        DfCheck(area, i.Kind == UninstallKind.Msi && i.Arguments == "/x " + g && i.Application == msiexec && !i.Silent &&
                      q.Arguments == "/x " + g + " /qb /norestart" && q.Silent,
            $"MsiExec.exe /I{{…}} becomes \"{i.CommandLine}\", and in quiet mode \"{q.Arguments}\"");

        var msiByCode = new SoftwareItem { Name = "Foo", IsMsi = true, ProductCode = g, UninstallString = "" };
        var c = UninstallCommands.Build(msiByCode, quiet: true);
        DfCheck(area, c.Kind == UninstallKind.Msi && c.Arguments.StartsWith("/x " + g) && c.Source.StartsWith("ProductCode"),
            "a Windows Installer entry with only a product code is removed with msiexec /x: " + c.CommandLine);

        // Quiet mode prefers the publisher's QuietUninstallString, even for an MSI.
        var both = new SoftwareItem { Name = "Bar", UninstallString = "\"C:\\Bar\\un.exe\"", QuietUninstallString = "\"C:\\Bar\\un.exe\" /S" };
        var bi = UninstallCommands.Build(both, quiet: false);
        var bq = UninstallCommands.Build(both, quiet: true);
        DfCheck(area, bi.Kind == UninstallKind.Program && bi.Arguments == "" && bi.Source == "UninstallString" && !bi.Silent &&
                      bq.Arguments == "/S" && bq.Source == "QuietUninstallString" && bq.Silent && bq.CommandLine == "\"C:\\Bar\\un.exe\" /S" && bq.Application == @"C:\Bar\un.exe",
            $"interactive runs UninstallString, quiet runs QuietUninstallString ({bq.CommandLine})");
        var quietMsi = new SoftwareItem { Name = "Baz", IsMsi = true, ProductCode = g, QuietUninstallString = "MsiExec.exe /X" + g + " /qn" };
        var qm = UninstallCommands.Build(quietMsi, quiet: true);
        DfCheck(area, qm.Kind == UninstallKind.Msi && qm.Source.StartsWith("QuietUninstallString") && qm.Arguments == "/x " + g + " /qb /norestart",
            "an msiexec QuietUninstallString is normalised to /x … /qb /norestart too: " + qm.Arguments);

        var noQuiet = new SoftwareItem { Name = "Qux", UninstallString = "\"C:\\Qux\\un.exe\"" };
        var nq = UninstallCommands.Build(noQuiet, quiet: true);
        DfCheck(area, nq.Kind == UninstallKind.Program && nq.Source == "UninstallString" && !nq.Silent,
            "quiet mode without a QuietUninstallString falls back to UninstallString and is not reported as silent");
        var onlyQuiet = new SoftwareItem { Name = "Q", QuietUninstallString = "\"C:\\Q\\un.exe\" /S" };
        DfCheck(area, UninstallCommands.Build(onlyQuiet, quiet: false) is { Kind: UninstallKind.None, Reason: { } r1 } && r1.Contains("quiet mode") &&
                      UninstallCommands.Build(onlyQuiet, quiet: true).Kind == UninstallKind.Program,
            "an entry with only a quiet command asks for quiet mode instead of running it interactively");

        var script = UninstallCommands.FromString(@"C:\A B\remove.cmd /all", quiet: false, "UninstallString");
        DfCheck(area, script.Kind == UninstallKind.Script && script.CommandLine.EndsWith("/d /c \"\"C:\\A B\\remove.cmd\" /all\"") &&
                      script.Application!.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase),
            "a .cmd runs through cmd.exe /d /c with its path quoted: " + script.CommandLine);
        var bare = UninstallCommands.FromString("rundll32.exe \"C:\\X\\x.dll\",Uninstall", false, "UninstallString");
        DfCheck(area, bare.Kind == UninstallKind.Program && bare.Application is null && bare.CommandLine == "\"rundll32.exe\" \"C:\\X\\x.dll\",Uninstall",
            "a bare program name is left for Windows to find, never handed to a shell: " + bare.CommandLine);

        const string pkg = "Microsoft.Foo_1.2.3.0_x64__8wekyb3d8bbwe";
        var store = UninstallCommands.Build(new SoftwareItem { Name = "Foo", PackageFullName = pkg }, quiet: false);
        DfCheck(area, store.Kind == UninstallKind.Store && store.CommandLine.Contains("Remove-AppxPackage -Package '" + pkg + "'") && store.CommandLine.Contains("exit 3"),
            "a Store app is removed with Remove-AppxPackage and checked with Get-AppxPackage afterwards");
        var hostile = UninstallCommands.Build(new SoftwareItem { Name = "Evil", PackageFullName = "Foo';Remove-Item C:\\ -Recurse;'" }, quiet: false);
        DfCheck(area, hostile.Kind == UninstallKind.None, "a package name with quotes or semicolons is never passed to PowerShell: " + hostile.Reason);

        DfCheck(area, UninstallCommands.Build(new SoftwareItem { Name = "N", NoRemove = true, UninstallString = "\"C:\\N\\u.exe\"" }, false).Kind == UninstallKind.None &&
                      UninstallCommands.Build(new SoftwareItem { Name = "E" }, false).Kind == UninstallKind.None &&
                      UninstallCommands.FromString("msiexec.exe /qb", false, "UninstallString").Kind == UninstallKind.None,
            "not removable, no command, and an msiexec command with no product code all give no command, with a reason");
    }

    // ------------------------------------------------------------------ names, guards, admin
    private static void UninstallerRules(bool elevated)
    {
        const string area = "Uninstaller · rules";
        DfCheck(area, UninstallerService.NormalizeProduct("Foo Editor 4.2.1 (x64)") == "Foo Editor" &&
                      UninstallerService.NormalizeProduct("Bar Tool v2.0") == "Bar Tool" &&
                      UninstallerService.NormalizePublisher("Foo Software, Inc.") == "Foo Software" &&
                      UninstallerService.NormalizePublisher("Baz GmbH") == "Baz",
            "product and publisher names are trimmed the way their folders are named (\"Foo Editor 4.2.1 (x64)\" → \"Foo Editor\")");

        var hklm = new SoftwareItem { Name = "Machine", UninstallString = "\"C:\\M\\u.exe\"", RegistryKey = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Machine" };
        var hkcu = new SoftwareItem { Name = "User", UninstallString = "\"C:\\U\\u.exe\"", RegistryKey = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\User" };
        var unelevated = UninstallerService.BlockedReason(hklm, elevated: false);
        DfCheck(area, unelevated?.Contains("administrator rights") == true && unelevated.Contains("HKLM") && UninstallerService.BlockedReason(hklm, elevated: true) is null &&
                      UninstallerService.BlockedReason(hkcu, elevated: false) is null,
            "an entry for all users (HKLM) is blocked for a standard user with the reason: \"" + unelevated + "\"; a per-user entry is not");
        DfCheck(area, UninstallerService.BlockedReason(new SoftwareItem { Name = "X", NoRemove = true, UninstallString = "x.exe" }, true)?.Contains("not removable") == true &&
                      UninstallerService.BlockedReason(new SoftwareItem { Name = "Y" }, true)?.Contains("uninstall command") == true,
            "not removable, and no uninstall command, are blocked with their reasons");

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var refused = new[] { pf, win, Path.Combine(win, "System32"), Path.GetPathRoot(win)!, local, AppPaths.Root }
            .Where(p => !UninstallerService.FolderGuard(p, elevated: true).refuse).ToList();
        DfCheck(area, refused.Count == 0, refused.Count == 0
            ? "Program Files, Windows, System32, a drive root, LocalAppData and Device Advisor's own folder are never offered as leftovers"
            : "offered when they must not be: " + string.Join(", ", refused));
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SomeVendorApp");
        var (_, reason) = UninstallerService.FolderGuard(data, elevated: false);
        DfCheck(area, reason?.Contains("administrator") == true && UninstallerService.FolderGuard(data, elevated: true).reason is null,
            "a folder outside your profile needs administrator rights, and says so: " + reason);
    }

    // ------------------------------------------------------------------ the page: quick filters, blocked rows, blades
    private static void UninstallerPage(MainViewModel vm, bool elevated)
    {
        const string area = "Uninstaller · page";
        if (vm.AppPage(UninstallerService.AppKey) is not UninstallerPageViewModel page)
        {
            Fail(area, "the Uninstaller page could not be created");
            return;
        }
        var real = UninstallerService.FromProfile(vm.Profile);
        try
        {
            var idle = new SoftwareUsage { State = UsageState.Used, LastUsed = DateTime.Now.AddDays(-400), IdleDays = 400 };
            var recent = new SoftwareUsage { State = UsageState.Used, LastUsed = DateTime.Now.AddDays(-2), IdleDays = 2 };
            var items = new List<SoftwareItem>
            {
                new() { Name = "SelfTest Big Idle", Publisher = "A", SizeBytes = 2UL << 30, Usage = idle, UninstallString = "\"C:\\A\\u.exe\"", RegistryKey = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\A" },
                new() { Name = "SelfTest Machine", Publisher = "B", SizeBytes = 10UL << 20, Usage = recent, UninstallString = "\"C:\\B\\u.exe\"", RegistryKey = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\B" },
                new() { Name = "SelfTest Store", Publisher = "C", PackageFullName = "SelfTest.Store_1.0.0.0_x64__abcdefghijkl", RegistryKey = @"HKCU\Software\Classes\x" },
                new() { Name = "SelfTest Fixed", Publisher = "D", NoRemove = true, UninstallString = "\"C:\\D\\u.exe\"", RegistryKey = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\D" }
            };
            page.Load(items);
            var counts = new Dictionary<string, int>();
            foreach (var chip in new[] { "idle", "large", "store", "desktop" })
            {
                page.SetChip("all");
                page.SetChip(chip);
                counts[chip] = page.AppsTab.Table.ItemCount;
            }
            page.SetChip("all");
            page.SetChip("idle");
            page.SetChip("large");
            var both = page.AppsTab.Table.ItemCount;
            page.SetChip("all");
            var all = page.AppsTab.Table.ItemCount;
            DfCheck(area, counts["idle"] == 1 && counts["large"] == 1 && counts["store"] == 1 && counts["desktop"] == 3 && both == 1 && all == 4,
                $"quick filters: not used in 6 months {counts["idle"]}, large {counts["large"]}, Store {counts["store"]}, desktop {counts["desktop"]}, idle and large together {both}, all {all}");

            var machineRow = page.AppsTab.Table.Items.First(r => r.Tag is UninstallTarget { Item.Name: "SelfTest Machine" });
            var fixedRow = page.AppsTab.Table.Items.First(r => r.Tag is UninstallTarget { Item.Name: "SelfTest Fixed" });
            if (elevated)
                DfCheck(area, machineRow.IsSelectable, "elevated: an all-users application can be ticked");
            else
                DfCheck(area, !machineRow.IsSelectable && machineRow.DisabledReason?.Contains("administrator rights") == true && machineRow.Cells[6] == "Needs administrator",
                    "standard user: an all-users application cannot be ticked, its status says \"Needs administrator\" and the row gives the reason");
            DfCheck(area, !fixedRow.IsSelectable && fixedRow.DisabledReason?.Contains("not removable") == true, "an application marked not removable cannot be ticked");

            // A tick survives a quick filter that hides its row, and the summary says it is hidden.
            page.Tick(t => t.Item.Name == "SelfTest Big Idle" || t.Item.Name == "SelfTest Fixed");
            page.SetChip("store");
            var hiddenWarning = page.Warning;
            page.SetChip("all");
            DfCheck(area, page.Ticked.Count == 1 && page.Ticked.First().Item.Name == "SelfTest Big Idle" && hiddenWarning.Contains("hidden by the quick filters"),
                "ticks are kept by application, not by row: a filter that hides a ticked one keeps it and warns; the unremovable one is never ticked");

            // Blades and their checklists.
            var targetBlade = BladeFactory.FromAppRow(vm, page, page.AppsTab.Table.Items.First(r => r.Tag is UninstallTarget { Item.Name: "SelfTest Big Idle" }));
            CheckAppBlade(area, "UninstallTarget", targetBlade);
            var leftover = new LeftoverItem
            {
                Kind = LeftoverKind.RegistryKey, Path = @"HKCU\Software\DeviceAdvisor-SelfTest\none", Name = "none", App = "SelfTest Big Idle",
                Confidence = LeftoverConfidence.Likely, Reason = "A settings key named after its publisher and product."
            };
            var leftoverBlade = BladeFactory.FromAppRow(vm, page, new SelectableRow(leftover, RowStatus.None, "none"));
            CheckAppBlade(area, "LeftoverItem", leftoverBlade);
        }
        finally
        {
            page.Tick(_ => false);
            page.Load(real);
        }
    }

    private static void CheckAppBlade(string area, string type, BladeViewModel? blade)
    {
        if (blade is null)
        {
            Fail(area, type + ": no blade");
            return;
        }
        var labels = blade.AllActions.Select(a => a.Label).ToList();
        var (required, optional) = Expected[type];
        var missing = required.Where(r => !labels.Contains(r)).ToList();
        var unexpected = labels.Where(l => !required.Contains(l) && !Allowed(optional, l)).ToList();
        DfCheck(area, missing.Count == 0 && blade.SectionCount > 0,
            $"{type} blade \"{blade.Title}\" → {string.Join(", ", labels)}" + (missing.Count > 0 ? "; missing " + string.Join(", ", missing) : ""));
        if (unexpected.Count > 0) Info(area, type + " actions not in the checklist: " + string.Join(", ", unexpected));
    }

    // ------------------------------------------------------------------ cancel between items
    /// <summary>A batch whose token is already cancelled starts nothing and reports every item as cancelled.</summary>
    private static void UninstallerCancel(MainViewModel vm)
    {
        const string area = "Uninstaller · cancel";
        if (vm.AppPage(UninstallerService.AppKey) is not UninstallerPageViewModel page) return;
        var marker = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-SelfTest-cancel-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        // The command would create a file if it ever ran; it must not.
        var targets = Enumerable.Range(1, 3).Select(n => new UninstallTarget(new SoftwareItem
        {
            Name = "SelfTest cancel " + n,
            UninstallString = "cmd.exe /d /c echo ran > \"" + marker + "\"",
            RegistryKey = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\DeviceAdvisor-SelfTest-none-" + n
        })).ToList();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = page.RunBatch(targets, new UninstallerService.Options { Quiet = true }, restorePoint: false, scan: false, elevated: false,
            new Progress<string>(), cts.Token);
        DfCheck(area, targets.All(t => t.Status == UninstallStatus.Cancelled && t.Result.Contains("stopped before")) && !File.Exists(marker) && !result.Ok,
            "a cancelled batch starts nothing more and reports each remaining application as cancelled: " + result.Message.Split('\n')[0]);
        try { File.Delete(marker); } catch { }
    }

    // ------------------------------------------------------------------ the seeded end-to-end run
    /// <summary>
    /// The real pipeline on a fake application: read through the Software collector, uninstall (its .cmd deletes the
    /// main file, then hands over to a child that deletes the uninstall entry two seconds after the .cmd has exited, so
    /// the wait for the process tree is what is tested), scan for leftovers, remove them through the backup rail,
    /// restore them from the Restore Center, and clean everything up whatever happened.
    /// </summary>
    private static async Task UninstallerEndToEndAsync(MainViewModel vm, bool elevated)
    {
        const string area = "Uninstaller · end to end";
        var token = "DA" + Guid.NewGuid().ToString("N")[..10];
        var entryName = "DeviceAdvisor-SelfTest-" + token;
        var entryPath = UninstallRoot + "\\" + entryName;
        var settingsPath = SelfTestKeyParent + "\\" + token;
        var folder = Path.Combine(Path.GetTempPath(), entryName);
        var sandbox = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-SelfTest-appdata-" + token);
        var sandboxData = Path.Combine(sandbox, SelfTestPublisher, token);
        var hkcu = Registry.CurrentUser;
        var runIds = new List<string>();

        try
        {
            // ---- seed ----
            Directory.CreateDirectory(Path.Combine(folder, "data"));
            Directory.CreateDirectory(sandboxData);
            File.WriteAllText(Path.Combine(folder, "app.exe"), "the fake application's main file (not a program)");
            File.WriteAllText(Path.Combine(folder, "settings.ini"), "[ui]\ntheme=dark\n");
            var cache = new byte[4096];
            new Random(7).NextBytes(cache);
            File.WriteAllBytes(Path.Combine(folder, "data", "cache.bin"), cache);
            File.WriteAllText(Path.Combine(sandboxData, "settings.json"), "{\"seeded\":true}");
            var cmd = Path.Combine(folder, "uninstall.cmd");
            File.WriteAllText(cmd,
                "@echo off\r\n" +
                "del /f /q \"" + Path.Combine(folder, "app.exe") + "\"\r\n" +
                "start \"\" /b cmd /d /c \"ping -n 3 127.0.0.1 >nul & reg delete HKCU\\" + entryPath + " /f >nul 2>&1\"\r\n" +
                "exit /b 0\r\n");
            var seeded = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in new[] { Path.Combine(folder, "settings.ini"), Path.Combine(folder, "data", "cache.bin"), cmd, Path.Combine(sandboxData, "settings.json") })
                seeded[f] = File.ReadAllBytes(f);

            using (var key = hkcu.CreateSubKey(entryPath, true))
            {
                key.SetValue("DisplayName", token);
                key.SetValue("DisplayVersion", "1.0");
                key.SetValue("Publisher", SelfTestPublisher);
                key.SetValue("InstallLocation", folder);
                key.SetValue("UninstallString", "\"" + cmd + "\"");
                key.SetValue("EstimatedSize", 12, RegistryValueKind.DWord);
                key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            using (var key = hkcu.CreateSubKey(settingsPath, true))
            {
                key.SetValue("Theme", "dark");
                using var sub = key.CreateSubKey("Recent", true);
                sub.SetValue("1", "a seeded recent file");
            }

            // ---- read it through the Software collector ----
            var dict = new Dictionary<string, SoftwareItem>(StringComparer.OrdinalIgnoreCase);
            SoftwareCollector.ReadUninstallKey(RegistryHive.CurrentUser, RegistryView.Registry64, "Current user", dict);
            var item = dict.Values.FirstOrDefault(i => i.RegistryKey.EndsWith("\\" + entryName, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                Fail(area, "the seeded entry " + entryName + " was not read by the Software collector");
                return;
            }
            DfCheck(area, item.Name == token && item.Publisher == SelfTestPublisher && item.UninstallString.Contains("uninstall.cmd") &&
                          UninstallerService.BlockedReason(item, elevated) is null && UninstallerService.EntryExists(item),
                "the Software collector read the seeded entry, and as a per-user entry it is not blocked");

            var command = UninstallCommands.Build(item, quiet: true, File.Exists);
            DfCheck(area, command.Kind == UninstallKind.Script && command.Program.Equals(cmd, StringComparison.OrdinalIgnoreCase),
                "its UninstallString is a .cmd, so it runs through cmd.exe: " + command.CommandLine);
            // Belt and braces: the only thing this test ever runs is the script it wrote.
            if (!command.Program.Equals(cmd, StringComparison.OrdinalIgnoreCase))
            {
                Fail(area, "refusing to run anything but the seeded script");
                return;
            }

            // ---- uninstall ----
            var target = new UninstallTarget(item);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await Task.Run(() => UninstallerService.UninstallOne(target, new UninstallerService.Options { Quiet = true, Timeout = TimeSpan.FromMinutes(2), Settle = TimeSpan.FromSeconds(5) }, null));
            sw.Stop();
            DfCheck(area, target.Status == UninstallStatus.Removed && !UninstallerService.EntryExists(item) && !File.Exists(Path.Combine(folder, "app.exe")),
                $"uninstalled: {target.Status} in {sw.Elapsed.TotalSeconds:0.0} s, the uninstall entry and the main file are gone — {target.Result}");
            DfCheck(area, target.Result.Contains("handed over") && sw.Elapsed.TotalSeconds >= 1.5,
                "the .cmd exited at once and its child deleted the entry two seconds later; the job object kept Device Advisor waiting for the child");
            DfCheck(area, ActionLog.Tail(20).Any(l => l.Contains(UninstallerService.AppKey) && l.Contains("uninstall") && l.Contains(token)),
                "the uninstall is in the action log");

            // ---- leftover scan ----
            var others = UninstallerService.FromProfile(vm.Profile);
            var scope = new UninstallerService.ScanScope { FolderBases = new List<string> { sandbox }, ShortcutFolders = new List<string>() };
            var found = await Task.Run(() => UninstallerService.ScanLeftovers(item, others, elevated, scope));
            string Has(LeftoverKind kind, string path, LeftoverConfidence confidence) =>
                found.Any(l => l.Kind == kind && l.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && l.Confidence == confidence) ? "" : $" missing {kind} {path} ({confidence});";
            var missing = Has(LeftoverKind.Folder, folder.TrimEnd('\\'), LeftoverConfidence.Certain)
                          + Has(LeftoverKind.Folder, sandboxData, LeftoverConfidence.Likely)
                          + Has(LeftoverKind.Folder, Path.Combine(sandbox, SelfTestPublisher), LeftoverConfidence.Uncertain)
                          + Has(LeftoverKind.RegistryKey, @"HKCU\Software\" + SelfTestPublisher + "\\" + token, LeftoverConfidence.Likely)
                          + Has(LeftoverKind.RegistryKey, @"HKCU\Software\" + SelfTestPublisher, LeftoverConfidence.Uncertain);
            DfCheck(area, missing.Length == 0,
                missing.Length == 0
                    ? $"the scan found the install folder (certain), the publisher\\product folder and key (likely), and the publisher-only folder and key (check first): {found.Count} item(s)"
                    : "leftover scan:" + missing + " found: " + string.Join(" | ", found.Select(l => $"{l.Kind} {l.Path} {l.Confidence}")));
            var outside = found.Where(l => !l.Path.Contains(SelfTestPublisher, StringComparison.OrdinalIgnoreCase)).ToList();
            DfCheck(area, outside.Count == 0 && found.All(l => l.Reason.Length > 20),
                outside.Count == 0 ? "every match is inside what the test seeded, and each one says why it was listed" : "matched outside the seed: " + string.Join(", ", outside.Select(l => l.Path)));
            if (outside.Count > 0) return; // never remove anything the test did not create

            // What the page would tick: certain and likely only, and only what this test seeded.
            var ticked = found.Where(l => l.Confidence != LeftoverConfidence.Uncertain && l.BlockedReason is null && l.Path.Contains(token, StringComparison.OrdinalIgnoreCase)).ToList();
            DfCheck(area, ticked.Count == 3 && found.Where(l => l.Confidence == LeftoverConfidence.Uncertain).All(l => !ticked.Contains(l)),
                $"{ticked.Count} leftover(s) start ticked; the \"check first\" matches do not");

            // ---- remove through the backup rail ----
            var outcome = await UninstallerService.RemoveLeftoversAsync(ticked, DeleteMode.Backup, null, CancellationToken.None);
            if (outcome.RunId is not null) runIds.Add(outcome.RunId);
            bool KeyExists(string p) { using var k = hkcu.OpenSubKey(p); return k is not null; }
            DfCheck(area, outcome.Failed == 0 && outcome.Removed == 3 && !Directory.Exists(folder) && !Directory.Exists(sandboxData) && !KeyExists(settingsPath) &&
                          Directory.Exists(Path.Combine(sandbox, SelfTestPublisher)) && KeyExists(SelfTestKeyParent),
                "removed: both folders and the settings key are gone, the unticked publisher folder and key are untouched — " + outcome.Summary +
                (outcome.Problems.Count > 0 ? " " + string.Join(" | ", outcome.Problems.Take(3)) : ""));
            var run = outcome.RunId is null ? null : FileOps.ListRuns(UninstallerService.AppKey).FirstOrDefault(r => r.RunId == outcome.RunId);
            var exports = run is null ? new List<string>() : FileOps.RegistryExports(run.Folder);
            DfCheck(area, run is not null && run.Files == seeded.Count && exports.Count == 1 &&
                          FileOps.RegistryExportKey(exports[0])?.EndsWith(@"\" + SelfTestPublisher + "\\" + token, StringComparison.OrdinalIgnoreCase) == true,
                run is null ? "the removal left no run in the Restore Center"
                    : $"run {run.RunId} is in the Restore Center with {run.Files} file(s) and {exports.Count} .reg export of the settings key");
            if (run is null) return;

            // ---- restore from the Restore Center ----
            var restore = await Task.Run(() => FileOps.RestoreRun(run, overwrite: false, null, CancellationToken.None));
            var differ = seeded.Where(kv => !File.Exists(kv.Key) || !File.ReadAllBytes(kv.Key).AsSpan().SequenceEqual(kv.Value)).Select(kv => kv.Key).ToList();
            string? theme, recentValue;
            using (var k = hkcu.OpenSubKey(settingsPath))
            {
                theme = k?.GetValue("Theme") as string;
                using var r = k?.OpenSubKey("Recent");
                recentValue = r?.GetValue("1") as string;
            }
            DfCheck(area, restore.Ok && differ.Count == 0 && theme == "dark" && recentValue == "a seeded recent file",
                restore.Ok && differ.Count == 0
                    ? "restored from the Restore Center: every file is back byte for byte and the settings key with its value and sub-key — " + restore.Message.Split('\n')[0]
                    : $"restore: {restore.Message}; files that differ: {string.Join(", ", differ)}; key value: {theme ?? "missing"}");

            // Restoring again without "replace" leaves the key that is there alone.
            var again = await Task.Run(() => FileOps.RestoreRun(run, overwrite: false, null, CancellationToken.None));
            DfCheck(area, again.Message.Contains("left alone because the key is there again"), "a second restore leaves a key that is back alone: " + again.Message.Split('\n')[0]);
        }
        finally
        {
            foreach (var runId in runIds)
            {
                var r = FileOps.ListRuns(UninstallerService.AppKey).FirstOrDefault(x => x.RunId == runId);
                if (r is not null && !FileOps.DeleteRun(r).Ok) Fail(area, "the test's backup run " + runId + " could not be deleted");
            }
            TryDeleteDir(folder);
            TryDeleteDir(sandbox);
            try
            {
                hkcu.DeleteSubKeyTree(entryPath, false);
                hkcu.DeleteSubKeyTree(settingsPath, false);
                bool emptyParent;
                using (var key = hkcu.OpenSubKey(SelfTestKeyParent))
                    emptyParent = key is { SubKeyCount: 0, ValueCount: 0 };
                if (emptyParent) hkcu.DeleteSubKey(SelfTestKeyParent, false);
            }
            catch (Exception ex)
            {
                Fail(area, "the seeded registry keys could not be removed: " + ex.Message);
            }
            var left = (Directory.Exists(folder) ? 1 : 0) + (Directory.Exists(sandbox) ? 1 : 0) + (hkcu.OpenSubKey(entryPath) is null ? 0 : 1) + (hkcu.OpenSubKey(settingsPath) is null ? 0 : 1);
            DfCheck(area, left == 0, left == 0 ? "everything the test seeded is gone again" : left + " seeded item(s) are still there");
        }
    }

    /// <summary>
    /// "Still installed" and "cancelled": a seeded uninstaller that exits 0 without removing anything, then one that
    /// exits 1602 (the Windows Installer code for "the user cancelled").
    /// </summary>
    private static async Task UninstallerStatusesAsync()
    {
        const string area = "Uninstaller · statuses";
        var token = "DA" + Guid.NewGuid().ToString("N")[..10];
        var entryName = "DeviceAdvisor-SelfTest-" + token;
        var entryPath = UninstallRoot + "\\" + entryName;
        var folder = Path.Combine(Path.GetTempPath(), entryName);
        try
        {
            Directory.CreateDirectory(folder);
            var cmd = Path.Combine(folder, "uninstall.cmd");
            using (var key = Registry.CurrentUser.CreateSubKey(entryPath, true))
            {
                key.SetValue("DisplayName", token);
                key.SetValue("Publisher", SelfTestPublisher);
                key.SetValue("UninstallString", "\"" + cmd + "\"");
            }
            var item = new SoftwareItem { Name = token, UninstallString = "\"" + cmd + "\"", RegistryKey = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + entryName };
            var options = new UninstallerService.Options { Quiet = true, Timeout = TimeSpan.FromMinutes(1), Settle = TimeSpan.FromSeconds(1) };

            File.WriteAllText(cmd, "@echo off\r\nexit /b 0\r\n");
            var declined = new UninstallTarget(item);
            await Task.Run(() => UninstallerService.UninstallOne(declined, options, null));
            DfCheck(area, declined.Status == UninstallStatus.StillInstalled && declined.ExitCode == 0 && UninstallerService.EntryExists(item),
                "an uninstaller that exits 0 but leaves its entry is reported as still installed: " + declined.Result);

            File.WriteAllText(cmd, "@echo off\r\nexit /b 1602\r\n");
            var cancelled = new UninstallTarget(item);
            await Task.Run(() => UninstallerService.UninstallOne(cancelled, options, null));
            DfCheck(area, cancelled.Status == UninstallStatus.Cancelled && cancelled.ExitCode == 1602,
                "an uninstaller that reports 1602 is reported as cancelled: " + cancelled.Result);

            var missing = new UninstallTarget(new SoftwareItem
            {
                Name = token, UninstallString = "\"" + Path.Combine(folder, "not-there.exe") + "\"", RegistryKey = item.RegistryKey
            });
            await Task.Run(() => UninstallerService.UninstallOne(missing, options, null));
            DfCheck(area, missing.Status == UninstallStatus.Failed && missing.Result.Contains("not there"),
                "an uninstaller that is gone is reported as failed, with the reason: " + missing.Result);
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(entryPath, false); } catch { }
            TryDeleteDir(folder);
        }
    }
}
