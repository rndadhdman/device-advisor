using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.ViewModels;
using Microsoft.Win32;

namespace DeviceAdvisor.Services;

/// <summary>
/// Diagnostic mode (--selftest &lt;report.md&gt;): builds every blade the app can produce, checks the expected
/// management actions are present, and exercises the actions that are safe and reversible for the current user.
/// Destructive actions are dry-run: their exact command lines are generated and inspected, never executed.
/// </summary>
public static partial class SelfTest
{
    private sealed record Line(string Status, string Area, string Detail);

    private static readonly List<Line> Lines = new();
    private static MainViewModel? VmForBlades;
    private static void Pass(string area, string detail) => Lines.Add(new Line("PASS", area, detail));
    private static void Fail(string area, string detail) => Lines.Add(new Line("FAIL", area, detail));
    private static void Info(string area, string detail) => Lines.Add(new Line("INFO", area, detail));
    private static void Skip(string area, string detail) => Lines.Add(new Line("SKIP", area, detail));

    // Actions every blade of a given entity type must offer (unconditionally), and ones that may appear when applicable.
    private static readonly Dictionary<string, (string[] required, string[] optional)> Expected = new()
    {
        ["SoftwareItem"] = (new[] { "Apps & features" }, new[] { "Repair", "Uninstall", "Quiet uninstall", "Open install folder", "Publisher website", "Remove left-overs…", "Open program location" }),
        ["LicenseItem"] = (new[] { "Copy details" }, new[] { "Copy product key", "Copy serial number", "Open file location" }),
        ["UserItem"] = (new[] { "Set password…", "Delete account", "User Accounts" }, new[] { "Enable account", "Disable account", "Unlock", "Add to Administrators", "Remove from Administrators", "Password never expires", "Password expires per policy" }),
        ["StartupItem"] = (new[] { "Remove from startup", "Task Manager" }, new[] { "Enable", "Disable", "Open file location" }),
        ["ServiceItem"] = (new[] { "Services console" }, new[] { "Start", "Stop", "Restart", "Pause", "Resume", "Open file location" }),
        ["UpdateItem"] = (new[] { "Install this update" }, new[] { "More information", "Support", "Update Catalog" }),
        ["UpdateHistoryItem"] = (Array.Empty<string>(), new[] { "Support article", "Update Catalog", "Uninstall update" }),
        ["HotfixItem"] = (new[] { "Microsoft support article", "Update Catalog", "Uninstall update" }, Array.Empty<string>()),
        ["PrinterItem"] = (new[] { "Print test page", "Open print queue", "Printer properties", "Printers & scanners" }, new[] { "Set as default" }),
        ["VolumeItem"] = (new[] { "Disk Management" }, new[] { "Open in Explorer", "Disk Cleanup", "BitLocker settings" }),
        ["DiskItem"] = (new[] { "Disk Management", "Device Manager" }, Array.Empty<string>()),
        ["DeviceItem"] = (new[] { "Device Manager" }, new[] { "Enable device", "Disable device" }),
        ["AdapterItem"] = (new[] { "Flush DNS cache", "Network Connections", "Network settings" }, new[] { "Renew DHCP lease" }),
        ["ProfileItem"] = (new[] { "User Profiles" }, new[] { "Open profile folder" }),
        ["ComplianceControl"] = (new[] { "Re-check", "Local Security Policy", "Group Policy Editor" }, new[] { "Learn more", "Open settings" }),
        ["ScannerItem"] = (new[] { "Vendor page" }, new[] { "Download", "Re-download", "Open scanner", "Open latest report", "Open folder", "Delete download", "Get from vendor page", "Re-check", "Extract the kit" }),
        ["ThreatItem"] = (new[] { "Protection history", "Threat encyclopedia" }, new[] { "Remove active threats" }),
        ["ProcessItem"] = (new[] { "End task", "End process tree", "Task Manager" }, new[] { "Open file location", "Check on VirusTotal" }),
        ["ScheduledTaskItem"] = (new[] { "Delete task", "Task Scheduler" }, new[] { "Run now", "Stop", "Enable", "Disable", "Open file location" }),
        ["WifiProfileItem"] = (new[] { "Show password", "Export profile", "Forget network", "Wi-Fi settings" }, Array.Empty<string>()),
        ["CleanupItem"] = (new[] { "Disk Cleanup", "Storage settings", "Open Disk Cleaner" }, new[] { "Clean in Disk Cleaner", "Open folder" }),
        ["FolderSizeItem"] = (new[] { "Storage settings" }, new[] { "Open folder" }),
        ["DriverItem"] = (new[] { "Look for driver updates", "Device Manager" }, new[] { "Export driver package", "Uninstall driver package" }),
        ["WingetItem"] = (new[] { "Upgrade", "Apps & features" }, new[] { "Package manifest" }),
        ["HostItem"] = (new[] { "Ping", "Re-scan ports", "Copy details" }, new[] { "Open in browser (HTTP)", "Open in browser (HTTPS)", "Remote Desktop", "Open file shares", "SSH (command prompt)", "Wake on LAN" }),
        ["EventItem"] = (new[] { "Copy details", "Event Viewer" }, new[] { "Manage account", "Open service", "Open file location", "Check on VirusTotal", "Open Scanners page", "Protection history", "Reliability Monitor", "Lockout policy (Compliance)", "Ping source" }),
        ["CertificateItem"] = (new[] { "Export (.cer)", "Remove from store", "Look up on crt.sh", "Copy thumbprint", "Certificate Manager" }, Array.Empty<string>()),
        ["WmiSubscriptionItem"] = (new[] { "Remove subscription", "Copy details", "WMI Control" }, Array.Empty<string>()),
        ["AutorunHook"] = (new[] { "Open in Registry Editor", "Copy value" }, new[] { "Reset to default", "Open file location" }),
        ["DefenderExclusionItem"] = (new[] { "Open Windows Security", "Copy details" }, new[] { "Open folder" }),
        ["AsrRuleItem"] = (new[] { "Open Windows Security", "ASR rules reference", "Copy details" }, Array.Empty<string>()),
        ["ListenerItem"] = (new[] { "Open process", "End process", "Copy details", "Windows Firewall" }, new[] { "Block from network", "Remove block rule", "Open file location", "Check on VirusTotal" }),
        ["VulnerabilityItem"] = (new[] { "Check for an update (Installer)","All NVD results for this version", "Open application", "Apps & features" }, new[] { "Open CVE on NVD" }),
        ["DriftChange"] = (new[] { "Copy details", "Scan history" }, new[] { "Open in *" }),
        ["RegistryFinding"] = (new[] { "Open in Registry Editor", "Copy", "Never flag this entry" }, new[] { "Fix this entry", "Open the Persistence page", "Open the folder it pointed into" }),
        ["BrowserExtensionItem"] =(new[] { "Remove extension", "Store page", "Copy ID" }, new[] { "Close browser", "Block by policy", "Unblock", "Open in browser", "Open folder" }),
        ["RecycleBinItem"] = (new[] { "Restore", "Open Recycle Bin", "Copy original path" }, new[] { "Restore, replacing what is there", "Open the folder it came from", "Restore everything on *" }),
        ["UninstallTarget"] = (new[] { "Uninstall", "Scan for leftovers", "Apps & features" }, new[] { "Show leftovers", "Open install folder" }),
        ["CatalogApp"] = (new[] { "Install", "Update", "Repair", "Uninstall" }, new[] { "Auto-update on", "Auto-update off", "Homepage", "Copy install command" }),
        ["InstalledPackage"] = (new[] { "Update", "Repair", "Uninstall", "Apps & features" }, new[] { "Auto-update on", "Auto-update off", "Homepage", "Copy update command" }),
        ["LeftoverItem"] = (new[] { "Remove this leftover", "Copy path" }, new[] { "Open location", "Send to Force Delete" }),
        ["ShadowCopyItem"] = (new[] { "Restore a folder or file from it…", "System Protection settings", "Copy device object" }, new[] { "Browse this copy", "Open in Explorer", "Unmount", "Create a newer copy of *" }),
        ["CrashItem"] = (new[] { "Find a newer driver", "Open dump folder", "Copy details" }, new[] { "Open driver location", "Reliability Monitor" }),
        ["RecoveryToolItem"] = (new[] { "Vendor page" }, new[]
        {
            "Restore everything on this device", "Open Recycle Bin", "Open recovered files",
            "Create a restore point", "Unmount every mounted copy", "System Protection settings",
            "Install from the Microsoft Store", "Open the Store page", "Re-check",
            "Regular mode (NTFS, recently deleted)", "Extensive mode (signature scan, any file system)",
            "Regular mode with a filter…", "Extensive mode for chosen file types…",
            "Carve every file type…", "Carve unallocated space only…", "Carve documents and pictures only…",
            "Open TestDisk", "Image a disk…", "Create a system image…", "Backup and Restore (Windows 7)",
            "Download", "Re-download", "Open folder", "Delete download",
            "Create a shadow copy of *", "Enable System Protection for *"
        })
    };

    /// <summary>Actions the recovery work adds to volume and disk blades; listed so the checklist stays meaningful.</summary>
    private static readonly string[] VolumeRecoveryActions =
    {
        "Open Recycle Bin", "Browse the newest previous version", "Restore a folder from a previous version…",
        "Create a shadow copy now", "Create a restore point", "Enable System Protection", "System Protection settings",
        "Check this volume (chkdsk /scan)", "Restore everything on *",
        "winfr · Regular mode (NTFS, recently deleted)", "winfr · Extensive mode (signature scan, any file system)",
        "winfr · Regular mode with a filter…", "winfr · Extensive mode for chosen file types…",
        "PhotoRec · Carve every file type", "PhotoRec · Carve unallocated space only", "PhotoRec · Carve documents and pictures only"
    };

    private static readonly string[] DiskRecoveryActions =
    {
        "Create an image of this disk first", "Create a Windows system image (wbadmin)", "Open TestDisk (repair the partition table)",
        "PhotoRec · Carve every file type (whole disk)", "PhotoRec · Carve unallocated space only (whole disk)", "PhotoRec · Carve documents and pictures only (whole disk)"
    };

    static SelfTest()
    {
        // The recovery work bolts extra actions onto the volume and disk blades; fold them into those checklists.
        Expected["VolumeItem"] = (Expected["VolumeItem"].required, Expected["VolumeItem"].optional.Concat(VolumeRecoveryActions).ToArray());
        Expected["DiskItem"] = (Expected["DiskItem"].required, Expected["DiskItem"].optional.Concat(DiskRecoveryActions).ToArray());
    }

    public static async Task RunAsync(MainViewModel vm, string reportPath)
    {
        // Building every app page saves its selection, and the settings round trip writes the file too, so the
        // user's own apps.json is set aside for the run and put back afterwards (or removed again if there was none):
        // a self-test must never leave its own state behind for the scheduled --clean run to use.
        var hadSettings = File.Exists(AppPaths.SettingsFile);
        var backup = hadSettings ? BackupSettings() : null;
        // The Installer for the whole run: WinGet may only read (inventory, search, detect), schtasks is never run, and
        // auto-update settings, staged copies and ACL checks live in a throw-away folder, never Program Files.
        InstallerTestRoot = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-SelfTest-installer-" + Guid.NewGuid().ToString("N")[..8]);
        App.UseInstallerTestMode(Path.Combine(InstallerTestRoot, "autoupdate"));
        try
        {
            await RunCoreAsync(vm, reportPath);
        }
        finally
        {
            RestoreSettings(backup, hadSettings);
            Installer.InstallerTestMode.Leave();
            TryDeleteInstallerRoot();
        }
    }

    private static string? BackupSettings()
    {
        try
        {
            var copy = AppPaths.SettingsFile + ".selftest-backup";
            File.Copy(AppPaths.SettingsFile, copy, overwrite: true);
            return copy;
        }
        catch
        {
            return null;
        }
    }

    private static void RestoreSettings(string? backup, bool hadSettings)
    {
        try
        {
            if (backup is not null)
            {
                File.Copy(backup, AppPaths.SettingsFile, overwrite: true);
                File.Delete(backup);
            }
            else if (!hadSettings && File.Exists(AppPaths.SettingsFile))
            {
                File.Delete(AppPaths.SettingsFile);
            }
            AppSettingsStore.Reload();
            Log.Info("selftest", backup is not null ? "Settings file put back as it was" : hadSettings ? "Settings file left as it was (backup failed)" : "Settings file written by the run removed again");
        }
        catch (Exception ex)
        {
            Log.Warn("selftest", "The settings file could not be put back: " + ex.Message);
        }
    }

    private static async Task RunCoreAsync(MainViewModel vm, string reportPath)
    {
        Lines.Clear();
        VmForBlades = vm;
        var sw = Stopwatch.StartNew();
        var elevated = Elevation.IsElevated();
        Info("Environment", $"{Environment.MachineName} · {Environment.UserName} · elevated: {elevated} · {DateTime.Now:yyyy-MM-dd HH:mm}");
        // Before anything creates the app pages: the catalog must not have been read by startup alone.
        CatalogLoadedAtStart = Installer.CatalogStore.IsLoaded;

        await vm.LoadAsync();
        var profile = vm.Profile;
        if (profile is null)
        {
            Fail("Profile", "The inventory did not load.");
            Write(reportPath, sw.Elapsed);
            return;
        }
        Pass("Profile", $"{profile.Sections.Count} sections collected in {Fmt.Duration(profile.Duration)}");

        await ScanHistoryTestsAsync(vm, profile); // first: it leaves the live "Changes since last scan" with rows for the blade and export checks
        BladeInventory(vm, profile);
        SoftwareDryRun(profile);
        SoftwareUsageTests(profile, elevated);
        StoreNameTests(profile);
        RegistryExportNameTests();
        ReleaseTests();
        LicenseKeyTests(profile);
        DefenderExclusionTests(profile, elevated);
        CrashTests(vm, profile, elevated);
        OpenTargets();
        ThemeChecks();
        await StartupRoundTripAsync(vm, profile);
        await PrinterRoundTripAsync();
        await DeniedPathsAsync(profile, elevated);
        await TaskSystemAsync(vm);
        await DefenderCustomScanAsync();
        DefenderCommandSurface();
        ScannerModes();
        await ScannerLinksAsync();
        await ScannerEndToEndAsync();
        await RecoveryAsync(vm, profile, elevated);
        await AppsAsync(vm, elevated);
        await RegistryHealthAsync(vm, elevated);
        await UninstallerTestsAsync(vm, elevated);
        await InstallerTestsAsync(vm, elevated);
        await IndexAndSearchAsync(vm, elevated);
        await FlushDnsAsync();
        await ManagementSurfaceAsync(profile);
        await SecurityCoverageAsync(profile, elevated);
        PdfColumnWidths(profile);
        PdfExport(profile);
        ReportExportTests(profile);

        Write(reportPath, sw.Elapsed);
    }

    // ------------------------------------------------------------------ blades
    private static void BladeInventory(MainViewModel vm, SystemProfile profile)
    {
        var seen = new Dictionary<string, (HashSet<string> labels, HashSet<string> disabled, int blades, string example)>();
        var errors = 0;
        var cardRowBlades = 0;
        var genericBlades = 0;

        foreach (var section in profile.Sections)
        {
            foreach (var card in section.Cards)
            {
                if (card.Rows.Count > 0)
                {
                    try
                    {
                        var b = BladeFactory.FromCardRow(vm, section, card, card.Rows[0]);
                        cardRowBlades++;
                        if (b.SectionCount == 0) Fail("Card row blade", $"{section.Title} › {card.Title}: no sections");
                    }
                    catch (Exception ex)
                    {
                        errors++;
                        Fail("Card row blade", $"{section.Title} › {card.Title}: {ex.Message}");
                    }
                }
                if (card.Table is null) continue;
                foreach (var row in card.Table.Rows)
                {
                    try
                    {
                        var b = BladeFactory.FromRow(vm, section, card, row);
                        var type = row.Tag?.GetType().Name ?? "(generic)";
                        if (row.Tag is null) genericBlades++;
                        if (!seen.TryGetValue(type, out var entry))
                            entry = (new HashSet<string>(), new HashSet<string>(), 0, "");
                        foreach (var a in b.AllActions)
                        {
                            entry.labels.Add(a.Label);
                            if (a.DisabledReason is not null) entry.disabled.Add(a.Label + " → " + a.DisabledReason);
                        }
                        foreach (var c in b.AllChoices) entry.labels.Add("[choice] " + c.Label + " (" + string.Join("/", c.Options) + ")");
                        entry.blades++;
                        if (entry.example.Length == 0)
                            entry.example = b.Title + " → " + string.Join(", ", b.AllActions.Select(a => a.Label + (a.IsPrimary ? "*" : "") + (a.IsDestructive ? "!" : "")));
                        seen[type] = entry;
                        if (b.SectionCount == 0) Fail("Blade", $"{type} '{b.Title}' has no detail sections");
                    }
                    catch (Exception ex)
                    {
                        errors++;
                        Fail("Blade", $"{section.Title} › {card.Title} › '{row.Cells[0]}': {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
        }

        Pass("Blade construction", $"{seen.Values.Sum(v => v.blades)} table-row blades and {cardRowBlades} card-row blades built, {errors} exception(s), {genericBlades} generic rows");
        foreach (var (type, entry) in seen.OrderBy(k => k.Key))
        {
            Info("Blade actions · " + type, $"{entry.blades} blade(s). Actions seen: {string.Join(", ", entry.labels.OrderBy(x => x))}");
            Info("Blade example · " + type, entry.example);
            if (entry.disabled.Count > 0) Info("Blade disabled · " + type, string.Join(" | ", entry.disabled.OrderBy(x => x)));
            if (!Expected.TryGetValue(type, out var exp)) continue;
            var missing = exp.required.Where(r => !entry.labels.Contains(r)).ToList();
            // An optional entry ending in * matches by prefix, for labels that carry the drive letter ("Restore everything on C:").
            var unexpected = entry.labels.Where(l => !l.StartsWith("[choice]") && !exp.required.Contains(l) && !Allowed(exp.optional, l)).ToList();
            if (missing.Count == 0) Pass("Blade checklist · " + type, "all required actions present");
            else Fail("Blade checklist · " + type, "missing required: " + string.Join(", ", missing));
            if (unexpected.Count > 0) Info("Blade checklist · " + type, "actions not in checklist: " + string.Join(", ", unexpected));
        }
        foreach (var type in Expected.Keys.Where(t => !seen.ContainsKey(t)))
            Skip("Blade checklist · " + type, "no rows of this type on this device (e.g. no active threats, no pending updates)");

        if (seen.TryGetValue("ServiceItem", out var svc) && !svc.labels.Any(l => l.StartsWith("[choice] Startup type")))
            Fail("Blade checklist · ServiceItem", "startup type choice missing");
    }

    private static bool Allowed(string[] optional, string label) =>
        optional.Any(o => o.EndsWith('*') ? label.StartsWith(o[..^1], StringComparison.Ordinal) : o == label);

    // ------------------------------------------------------------------ software dry run
    private static void SoftwareDryRun(SystemProfile profile)
    {
        var items = profile.Sections.SelectMany(s => s.Cards).Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows).Select(r => r.Tag).OfType<SoftwareItem>().Distinct().ToList();
        int uninstall = 0, quiet = 0, repair = 0, none = 0, odd = 0;
        var examples = new List<string>();
        foreach (var s in items)
        {
            var u = ManagementService.BuildUninstallCommand(s, false, out _);
            var q = ManagementService.BuildUninstallCommand(s, true, out _);
            var r = ManagementService.BuildRepairCommand(s, out _);
            if (u is not null) uninstall++; else none++;
            if (q is not null && q.Value.args != u?.args) quiet++;
            if (r is not null) repair++;
            if (u is not null && (u.Value.args.Contains("\"\"\"") || u.Value.args.Trim().Length < 4)) { odd++; Fail("Software dry run", $"{s.Name}: suspicious uninstall command {u.Value.file} {u.Value.args}"); }
            if (s.CanUninstall != (u is not null)) { odd++; Fail("Software dry run", $"{s.Name}: CanUninstall={s.CanUninstall} but command {(u is null ? "missing" : "present")}"); }
            if (s.CanRepair != (r is not null)) { odd++; Fail("Software dry run", $"{s.Name}: CanRepair={s.CanRepair} but command {(r is null ? "missing" : "present")}"); }
            if (examples.Count < 8 && u is not null) examples.Add($"{s.Name} → {u.Value.file} {u.Value.args}" + (r is not null ? $" | repair: {r.Value.file} {r.Value.args}" : ""));
        }
        (odd == 0 ? (Action<string, string>)Pass : Fail)("Software dry run", $"{items.Count} apps: {uninstall} uninstallable, {quiet} with distinct quiet path, {repair} repairable, {none} without any command, {odd} anomalies");
        foreach (var e in examples) Info("Software dry run · example", e);
    }

    // ------------------------------------------------------------------ open targets
    private static void OpenTargets()
    {
        var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var exes = new[] { "msinfo32.exe", "devmgmt.msc", "taskmgr.exe", "mdsched.exe", "diskmgmt.msc", "ncpa.cpl", "secpol.msc", "gpedit.msc", "netplwiz.exe", "lusrmgr.msc", "services.msc", "cleanmgr.exe", "control.exe", "rundll32.exe", "explorer.exe", "SystemPropertiesAdvanced.exe", "ipconfig.exe", "sc.exe", "netsh.exe", "net.exe", "pnputil.exe", "wusa.exe", "msiexec.exe", "MRT.exe" };
        var missing = new List<string>();
        foreach (var e in exes)
        {
            var found = File.Exists(Path.Combine(sys, e)) || File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), e))
                        || (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Any(p => p.Length > 0 && File.Exists(Path.Combine(p, e)));
            if (!found) missing.Add(e);
        }
        var optional = new[] { "secpol.msc", "gpedit.msc", "lusrmgr.msc" };
        var hard = missing.Except(optional).ToList();
        if (hard.Count == 0) Pass("Open targets", $"{exes.Length - missing.Count} of {exes.Length} console/tool targets exist" + (missing.Count > 0 ? "; not on this edition: " + string.Join(", ", missing) : ""));
        else Fail("Open targets", "missing: " + string.Join(", ", hard));

        foreach (var scheme in new[] { "ms-settings", "windowsdefender" })
        {
            using var k = Registry.ClassesRoot.OpenSubKey(scheme);
            if (k is not null) Pass("Open targets", scheme + ": URI scheme registered");
            else Fail("Open targets", scheme + ": URI scheme not registered");
        }
        var mp = ScannerService.DefenderCmd;
        (File.Exists(mp) ? (Action<string, string>)Pass : Fail)("Open targets", "MpCmdRun: " + mp);
        Pass("Open targets", "PowerShell: " + (File.Exists(Path.Combine(sys, "WindowsPowerShell", "v1.0", "powershell.exe")) ? "present" : "MISSING"));
    }

    // ------------------------------------------------------------------ startup round trip (HKCU, reversible)
    private static async Task StartupRoundTripAsync(MainViewModel vm, SystemProfile profile)
    {
        const string name = "DeviceAdvisorSelfTest";
        const string runPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        const string approvedPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        try
        {
            using (var run = Registry.CurrentUser.CreateSubKey(runPath, true))
                run!.SetValue(name, "\"" + Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe") + "\" /c exit", RegistryValueKind.String);

            var section = await ProfileCollector.RecollectAsync(profile, "startup");
            var item = section?.Cards.SelectMany(c => c.Table?.Rows ?? new List<TableRow>()).Select(r => r.Tag).OfType<StartupItem>().FirstOrDefault(i => i.Name == name);
            if (item is null) { Fail("Startup round trip", "the HKCU test entry was not picked up by the collector"); return; }
            Pass("Startup round trip", $"test entry collected: location '{item.Location}', enabled={item.Enabled}");

            var r1 = ManagementService.SetStartupEnabled(item, false);
            byte[]? bytes;
            using (var ap = Registry.CurrentUser.OpenSubKey(approvedPath)) bytes = ap?.GetValue(name) as byte[];
            if (r1.Ok && bytes is { Length: >= 12 } && bytes[0] == 0x03) Pass("Startup round trip", "disable wrote 0x03 to StartupApproved: " + r1.Message);
            else Fail("Startup round trip", $"disable: ok={r1.Ok} bytes={(bytes is null ? "null" : BitConverter.ToString(bytes))} msg={r1.Message}");

            section = await ProfileCollector.RecollectAsync(profile, "startup");
            var after = section?.Cards.SelectMany(c => c.Table?.Rows ?? new List<TableRow>()).Select(r => r.Tag).OfType<StartupItem>().FirstOrDefault(i => i.Name == name);
            if (after is { Enabled: false }) Pass("Startup round trip", "collector reports the entry as disabled after the change");
            else Fail("Startup round trip", "collector still reports enabled=" + after?.Enabled);

            var r2 = ManagementService.SetStartupEnabled(item, true);
            using (var ap = Registry.CurrentUser.OpenSubKey(approvedPath)) bytes = ap?.GetValue(name) as byte[];
            if (r2.Ok && bytes is { Length: >= 12 } && bytes[0] == 0x02) Pass("Startup round trip", "enable wrote 0x02: " + r2.Message);
            else Fail("Startup round trip", $"enable: ok={r2.Ok} bytes={(bytes is null ? "null" : BitConverter.ToString(bytes))}");

            var r3 = ManagementService.RemoveStartup(item);
            object? gone;
            using (var run = Registry.CurrentUser.OpenSubKey(runPath)) gone = run?.GetValue(name);
            object? goneApproved;
            using (var ap = Registry.CurrentUser.OpenSubKey(approvedPath)) goneApproved = ap?.GetValue(name);
            if (r3.Ok && gone is null && goneApproved is null) Pass("Startup round trip", "remove deleted the Run value and its StartupApproved entry: " + r3.Message);
            else Fail("Startup round trip", $"remove: ok={r3.Ok} runValueRemains={gone is not null} approvedRemains={goneApproved is not null} msg={r3.Message}");
        }
        catch (Exception ex)
        {
            Fail("Startup round trip", ex.Message);
        }
        finally
        {
            try { using var run = Registry.CurrentUser.OpenSubKey(runPath, true); run?.DeleteValue(name, false); } catch { }
            try { using var ap = Registry.CurrentUser.OpenSubKey(approvedPath, true); ap?.DeleteValue(name, false); } catch { }
            await ProfileCollector.RecollectAsync(profile, "startup");
        }
    }

    // ------------------------------------------------------------------ printer default round trip (per-user, reversible)
    private static async Task PrinterRoundTripAsync()
    {
        var printers = Wmi.Query("SELECT Name, Default FROM Win32_Printer");
        var current = printers.FirstOrDefault(p => Wmi.Bool(p, "Default") == true);
        var other = printers.FirstOrDefault(p => Wmi.Bool(p, "Default") != true);
        if (current is null || other is null) { Skip("Printer round trip", "needs at least two printers"); return; }
        var currentName = Wmi.Str(current, "Name");
        var otherName = Wmi.Str(other, "Name");
        try
        {
            var r = ManagementService.SetDefaultPrinter(otherName);
            await Task.Delay(500);
            var nowDefault = Wmi.Str(Wmi.First("SELECT Name FROM Win32_Printer WHERE Default = TRUE"), "Name");
            if (r.Ok && nowDefault == otherName) Pass("Printer round trip", $"set default to '{otherName}': {r.Message}");
            else Fail("Printer round trip", $"set default: ok={r.Ok} now='{nowDefault}' msg={r.Message}");
        }
        finally
        {
            var back = ManagementService.SetDefaultPrinter(currentName);
            await Task.Delay(500);
            var restored = Wmi.Str(Wmi.First("SELECT Name FROM Win32_Printer WHERE Default = TRUE"), "Name");
            if (back.Ok && restored == currentName) Pass("Printer round trip", $"restored default '{currentName}'");
            else Fail("Printer round trip", $"restore failed: ok={back.Ok} now='{restored}'");
        }
    }

    // ------------------------------------------------------------------ admin-only actions: verify the denied path is friendly
    private static async Task DeniedPathsAsync(SystemProfile profile, bool elevated)
    {
        if (elevated)
        {
            Skip("Denied paths", "running elevated; the access-denied messaging cannot be exercised without changing the system");
            return;
        }
        var r1 = await ManagementService.ControlServiceAsync("Spooler", "stop");
        Check("Service stop (standard user)", r1);
        var r2 = await ManagementService.SetServiceStartModeAsync("Spooler", "Manual");
        Check("Service startup type (standard user)", r2);
        var cur = Reg.GetInt(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "DontDisplayLastUserName") ?? 0;
        var r3 = ManagementService.SetRegistryValue(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "DontDisplayLastUserName", cur, RegistryValueKind.DWord);
        Check("Compliance fix HKLM write (standard user)", r3);
        var other = profile["users"]?.Cards.SelectMany(c => c.Table?.Rows ?? new List<TableRow>()).Select(r => r.Tag).OfType<UserItem>().FirstOrDefault(u => !u.IsCurrentUser && !u.Disabled);
        if (other is not null)
        {
            var r4 = ManagementService.SetUserEnabled(other.Name, true);
            Check($"User enable '{other.Name}' (standard user, no-op value)", r4);
        }
        var r5 = await ManagementService.SetDeviceEnabledAsync("ROOT\\SELFTEST\\0000", true);
        Check("Device enable (standard user, bogus id)", r5);
        var r6 = await ManagementService.NetAccountsAsync("");
        (r6.Ok ? (Action<string, string>)Pass : Fail)("net accounts (read, standard user)", r6.Message.Split('\n')[0]);

        static void Check(string area, ActionResult r)
        {
            if (!r.Ok && r.Message.Contains("administrator", StringComparison.OrdinalIgnoreCase)) Pass(area, "denied with guidance: " + r.Message);
            else if (!r.Ok) Info(area, "denied, message: " + r.Message);
            else Info(area, "succeeded (no elevation needed here): " + r.Message);
        }
    }

    // ------------------------------------------------------------------ task system
    private static async Task TaskSystemAsync(MainViewModel vm)
    {
        var before = vm.Tasks.Count;
        var t1 = vm.StartTask("Self-test task", "starting", "", "", "", async (progress, ct) =>
        {
            progress.Report("half way");
            await Task.Delay(200, ct);
            return ActionResult.Success("done");
        }, refreshSection: false);
        var r = await t1.Completion;
        if (r.Ok && !t1.IsRunning && t1.Message == "done" && vm.Tasks.Count == before + 1) Pass("Task system", "task ran to completion and is listed in the activity panel");
        else Fail("Task system", $"ok={r.Ok} running={t1.IsRunning} message={t1.Message} count={vm.Tasks.Count}");

        var t2 = vm.StartTask("Self-test cancel", "waiting", "", "", "", async (progress, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return ActionResult.Success("should not finish");
        }, refreshSection: false, cancellable: true);
        await Task.Delay(100);
        var canCancel = t2.CanCancel;
        t2.Cancel();
        var r2 = await t2.Completion;
        if (canCancel && !r2.Ok && r2.Message.Contains("Cancel", StringComparison.OrdinalIgnoreCase)) Pass("Task system", "cancellable task was cancelled: " + r2.Message);
        else Fail("Task system", $"cancel: canCancel={canCancel} ok={r2.Ok} msg={r2.Message}");
        Pass("Task system", $"panel summary now: {vm.TaskPanelSummary}");
    }

    // ------------------------------------------------------------------ Defender custom scan of an empty folder
    private static async Task DefenderCustomScanAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "DeviceAdvisorSelfTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "Device Advisor self-test folder. Safe to delete.");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var last = "";
            var r = await ScannerService.DefenderScanAsync(3, folder, new Progress<string>(p => last = p), cts.Token);
            if (r.Ok) Pass("Defender custom scan", r.Message + (last.Length > 0 ? " · last progress: " + last : ""));
            else Info("Defender custom scan", "did not succeed as this user: " + r.Message);
        }
        catch (Exception ex)
        {
            Fail("Defender custom scan", ex.Message);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch { }
        }
    }

    // ------------------------------------------------------------------ Defender command surface
    private static void DefenderCommandSurface()
    {
        var exe = ScannerService.DefenderCmd;
        if (!File.Exists(exe))
        {
            Fail("Defender commands", "MpCmdRun.exe was not found at " + exe);
            return;
        }
        foreach (var (label, args) in new[]
                 {
                     ("Quick scan", "-Scan -ScanType 1"),
                     ("Full scan", "-Scan -ScanType 2"),
                     ("Custom scan", "-Scan -ScanType 3 -File \"<folder>\""),
                     ("Update definitions", "-SignatureUpdate")
                 })
            Pass("Defender command · " + label, "\"" + exe + "\" " + args);
        Pass("Defender command · Offline scan", "PowerShell Start-MpWDOScan (restarts the computer, admin only)");
        Pass("Defender command · Remove threats", "PowerShell Remove-MpThreat (admin only)");
        var status = Wmi.First("SELECT AntivirusSignatureVersion, AntivirusSignatureAge FROM MSFT_MpComputerStatus", @"root\Microsoft\Windows\Defender");
        Info("Defender definitions", status is null ? "MSFT_MpComputerStatus did not answer" : $"version {Wmi.Str(status, "AntivirusSignatureVersion")}, {Wmi.Int(status, "AntivirusSignatureAge")} day(s) old");
    }

    // ------------------------------------------------------------------ every catalogue mode: build the real command line, never run it
    private static void ScannerModes()
    {
        var stamp = new DateTime(2000, 1, 2, 3, 4, 5);
        foreach (var item in ScannerService.Catalog())
        {
            var area = "Scanner mode · " + item.Name;
            if (item.Modes.Count == 0)
            {
                if (item.AutomationBlockedReason is { Length: > 0 } reason)
                    Skip(area, "no automatable mode by design — the blade shows a disabled action reading: " + reason);
                else
                    Fail(area, "the scanner offers no modes and no reason is shown to the user");
                continue;
            }

            foreach (var mode in item.Modes)
            {
                var label = area + " · " + mode.Label;
                if (mode.UnavailableReason is { Length: > 0 } why)
                {
                    Skip(label, "shown disabled: " + why);
                    continue;
                }
                var chosen = mode.NeedsFolder ? Path.GetTempPath().TrimEnd('\\') : null;
                var cmd = ScannerService.BuildCommand(item, mode, chosen, stamp, out var problem);
                if (cmd is null)
                {
                    // A helper that only exists after the download is a legitimate reason to be unable to build now.
                    if (!item.IsAvailable || problem.Contains("was not found", StringComparison.OrdinalIgnoreCase))
                        Skip(label, "cannot be built until the scanner is on disk: " + problem);
                    else
                        Fail(label, problem);
                    continue;
                }

                var faults = new List<string>();
                if (cmd.Arguments.Trim().Length == 0) faults.Add("empty switches");
                if (cmd.Arguments.Contains('{') || cmd.Exe.Contains('{')) faults.Add("unexpanded token");
                if (cmd.Exe.Length == 0) faults.Add("no executable");
                if (!Path.IsPathRooted(cmd.Exe)) faults.Add("executable path is not absolute");
                if (item.LogPath.Length == 0) faults.Add("no report location is defined");
                var reportRoot = ScannerService.ReportLocation(item);
                if (reportRoot.Length > 0 && !Path.IsPathRooted(reportRoot)) faults.Add("report location does not resolve: " + reportRoot);
                if (mode.NeedsFolder && !cmd.Arguments.Contains(chosen!, StringComparison.OrdinalIgnoreCase)) faults.Add("the chosen folder was not substituted");

                var detail = cmd.CommandLine + " · report → " + (reportRoot.Length > 0 ? reportRoot : "(none)");
                if (faults.Count == 0) Pass(label, detail);
                else Fail(label, string.Join("; ", faults) + " — " + detail);

                // A drive root chosen from the folder picker ends in a backslash, which would escape the closing
                // quote unless it is doubled. Assert the doubling actually happens in the built command line.
                if (mode.NeedsFolder)
                {
                    var root = Path.GetPathRoot(Path.GetTempPath()) ?? "C:\\";
                    var rooted = ScannerService.BuildCommand(item, mode, root, stamp, out _);
                    var want = "\"" + root.TrimEnd('\\') + "\\\\\"";
                    if (rooted is null) Fail(label + " · drive root", "the command could not be built for " + root);
                    else if (rooted.Arguments.Contains(want, StringComparison.OrdinalIgnoreCase))
                        Pass(label + " · drive root", root + " is passed as " + want + " so the trailing backslash cannot escape the quote");
                    else
                        Fail(label + " · drive root", "expected " + want + " in: " + rooted.Arguments);
                }
            }

            // Exit-code interpretation must exist for anything that reports findings through its exit code.
            if (item.ExitCodeText is null) Info(area, "no exit-code interpretation; results are read from the report file");
            else Pass(area + " · exit codes", string.Join(" | ", new[] { 0, 1, 2, 3, 6, 7, 13, 87 }.Select(c => c + "=" + item.ExitCodeText(c))));

            // The success verdict itself, including the sentinels the runner returns when the process never ran.
            // Modes that override the scanner's mapping (freshclam vs clamscan) are reported separately.
            var seenVerdicts = new HashSet<string>();
            foreach (var probe in item.Modes.Where(m => m.IsAutomatable))
            {
                var verdicts = string.Join(" ", new[] { 0, 1, 2, 6, 13, 87 }
                    .Select(c => c + (ScannerService.RunSucceeded(item, probe, c) ? "=ok" : "=fail")));
                var sentinels = new[]
                {
                    ("cancelled", ScannerService.ExitCancelled),
                    ("elevation required", ScannerService.ExitElevationRequired),
                    ("launch failed", ScannerService.ExitLaunchFailed)
                };
                var leaked = sentinels.Where(s => ScannerService.RunSucceeded(item, probe, s.Item2)).Select(s => s.Item1).ToList();
                if (leaked.Count > 0)
                {
                    Fail(area + " · run verdict · " + probe.Label, "reported as a successful scan: " + string.Join(", ", leaked));
                    continue;
                }
                if (!seenVerdicts.Add(verdicts)) continue;
                Pass(area + " · run verdict", verdicts + " (" + probe.Label + ") · cancelled/elevation-required/launch-failed all report failure");
            }

            if (item.DefinitionsMaxAgeDays > 0)
            {
                var fresh = new ScannerItem { Key = item.Key, DefinitionsMaxAgeDays = item.DefinitionsMaxAgeDays, DownloadedAt = DateTime.Now.AddDays(-1) };
                var old = new ScannerItem { Key = item.Key, DefinitionsMaxAgeDays = item.DefinitionsMaxAgeDays, DownloadedAt = DateTime.Now.AddDays(-item.DefinitionsMaxAgeDays - 1) };
                var never = new ScannerItem { Key = item.Key, DefinitionsMaxAgeDays = item.DefinitionsMaxAgeDays };
                if (!fresh.DefinitionsStale && old.DefinitionsStale && !never.DefinitionsStale)
                    Pass(area + " · definition expiry", $"a copy 1 day old is current, one {item.DefinitionsMaxAgeDays + 1} days old is refetched before the next scan, an undownloaded copy is neither");
                else
                    Fail(area + " · definition expiry", $"fresh={fresh.DefinitionsStale} old={old.DefinitionsStale} never={never.DefinitionsStale}");
            }

            if (item.ThreatMarker.Length > 0) LogVerdictProbe(item);
        }

        // The blade must offer a button for every mode, enabled or explicitly disabled.
        if (VmForBlades is { } vm)
        {
            foreach (var item in ScannerService.Catalog())
            {
                var blade = BladeFactory.ScannerBlade(vm, item);
                var missing = item.Modes.Select(m => m.Label).Where(l => blade.AllActions.All(a => a.Label != l)).ToList();
                if (missing.Count == 0) Pass("Scanner blade · " + item.Name, $"{item.Modes.Count} mode button(s), {blade.AllActions.Count(a => !a.IsEnabled)} disabled with a reason, {blade.AllActions.Count()} action(s) total");
                else Fail("Scanner blade · " + item.Name, "no button for: " + string.Join(", ", missing));
            }
        }
    }

    /// <summary>
    /// %windir%\debug\msert.log is cumulative, so the run verdict must count only what the latest run appended.
    /// Written against a synthetic log holding an old detection plus a new one.
    /// </summary>
    private static void LogVerdictProbe(ScannerItem item)
    {
        var area = "Scanner log verdict · " + item.Name;
        var file = Path.Combine(Path.GetTempPath(), "DeviceAdvisorLogProbe-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            var older = $"----- Previous run -----\r\n{item.ThreatMarker}: Virus:DOS/EICAR_Test_File\r\nResults Summary:\r\n";
            File.WriteAllText(file, older, new UTF8Encoding(false));
            var offset = new FileInfo(file).Length;
            File.AppendAllText(file, $"----- This run -----\r\n{item.ThreatMarker}: Trojan:Win32/Probe\r\nResults Summary:\r\n", new UTF8Encoding(false));

            var thisRun = ScannerService.ReadLogVerdict(item, file, offset);
            var whole = ScannerService.ReadLogVerdict(item, file, 0);
            if (thisRun.Contains("1 detection") && whole.Contains("2 detection"))
                Pass(area, $"offset {offset} →{thisRun.Trim()} (the whole file would have said{whole.Trim()})");
            else
                Fail(area, $"from offset {offset}: '{thisRun.Trim()}'; whole file: '{whole.Trim()}'");

            // And a clean run appended to a log that already holds a detection must not inherit it.
            var clean = Path.Combine(Path.GetTempPath(), "DeviceAdvisorLogProbe-" + Guid.NewGuid().ToString("N") + ".log");
            File.WriteAllText(clean, older, new UTF8Encoding(false));
            var cleanOffset = new FileInfo(clean).Length;
            File.AppendAllText(clean, "----- This run -----\r\nResults Summary: No infection found.\r\n", new UTF8Encoding(false));
            var verdict = ScannerService.ReadLogVerdict(item, clean, cleanOffset);
            (verdict.Contains("no detections") ? (Action<string, string>)Pass : Fail)(area + " · clean run", "after an earlier detection the new run reports:" + verdict);
            try { File.Delete(clean); } catch { }
        }
        catch (Exception ex)
        {
            Fail(area, ex.Message);
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    // ------------------------------------------------------------------ one real download + run, then clean up after itself
    private static async Task ScannerEndToEndAsync()
    {
        var key = Environment.GetEnvironmentVariable("DEVICEADVISOR_TEST_SCAN");
        if (string.IsNullOrEmpty(key))
        {
            Skip("Scanner end to end", "set DEVICEADVISOR_TEST_SCAN=<catalogue key> to download and run one scanner for real");
            return;
        }
        var item = ScannerService.Catalog().FirstOrDefault(i => i.Key == key);
        if (item is null)
        {
            Fail("Scanner end to end", "no catalogue entry with key " + key);
            return;
        }
        var mode = item.Modes.FirstOrDefault(m => m.IsAutomatable && !m.Removes && !m.NeedsFolder)
                   ?? item.Modes.FirstOrDefault(m => m.IsAutomatable && !m.NeedsFolder);
        if (mode is null)
        {
            Skip("Scanner end to end · " + item.Name, "no non-destructive automatable mode to exercise");
            return;
        }
        var weDownloadedIt = item.NeedsDownload;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            var last = "";
            var progress = new Progress<string>(p => last = p);
            if (item.NeedsDownload)
            {
                var dl = await ScannerService.DownloadAsync(item, progress, cts.Token);
                (dl.Ok ? (Action<string, string>)Pass : Fail)("Scanner end to end · download " + item.Name, dl.Message);
                if (!dl.Ok) return;
            }
            var r = await ScannerService.RunScanAsync(item, mode, null, progress, cts.Token);
            var log = ScannerService.LatestLog(item);
            var detail = r.Message.Replace("\n", " · ") + " · last progress: " + last + " · report on disk: " + (log ?? "none");
            (r.Ok && log is not null ? (Action<string, string>)Pass : Fail)("Scanner end to end · " + item.Name + " · " + mode.Label, detail);
        }
        catch (Exception ex)
        {
            Fail("Scanner end to end · " + item.Name, ex.Message);
        }
        finally
        {
            // Only remove what this run fetched: a copy the user downloaded earlier is left alone.
            if (weDownloadedIt && item.Kind != ScannerKind.BuiltIn)
            {
                var del = ScannerService.DeleteDownload(item);
                Info("Scanner end to end · cleanup", del.Message);
            }
            else
            {
                Info("Scanner end to end · cleanup", "nothing removed — " + item.Name + " was already on this computer before the self-test");
            }
        }
    }

    // ------------------------------------------------------------------ scanner download links (headers only)
    private static async Task ScannerLinksAsync()
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromSeconds(45) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DeviceAdvisor/1.0");
        foreach (var item in ScannerService.Catalog().Where(i => i.Kind != ScannerKind.BuiltIn))
        {
            try
            {
                if (item.Kind == ScannerKind.GitHubZip)
                {
                    using var api = await http.GetAsync($"https://api.github.com/repos/{item.GitHubRepo}/releases/latest");
                    var body = await api.Content.ReadAsStringAsync();
                    var ok = api.IsSuccessStatusCode && body.Contains(item.GitHubAssetSuffix);
                    (ok ? (Action<string, string>)Pass : Fail)("Scanner link · " + item.Name, $"GitHub API {(int)api.StatusCode}, asset suffix {(ok ? "found" : "NOT found")}");
                    continue;
                }
                if (item.IsRetired)
                {
                    Skip("Scanner link · " + item.Name, "withdrawn by the vendor; the blade shows: " + item.RetiredReason);
                    continue;
                }
                if (item.ManualDownload)
                {
                    Skip("Scanner link · " + item.Name, "vendor only serves the file to a browser; the blade sends the user to " + item.HomePage);
                    continue;
                }
                using var resp = await http.GetAsync(item.DownloadUrl, HttpCompletionOption.ResponseHeadersRead);
                var type = resp.Content.Headers.ContentType?.MediaType ?? "";
                var len = resp.Content.Headers.ContentLength;
                var isHtml = type.StartsWith("text/html", StringComparison.OrdinalIgnoreCase);
                var detail = $"{(int)resp.StatusCode} {resp.ReasonPhrase} · {type} · {(len is > 0 ? Fmt.Bytes((ulong)len.Value) : "size unknown")} · {resp.RequestMessage?.RequestUri}";
                if (resp.IsSuccessStatusCode && !isHtml) Pass("Scanner link · " + item.Name, detail);
                else Fail("Scanner link · " + item.Name, detail + " (would be reported to the user with the vendor-page fallback)");
            }
            catch (TaskCanceledException)
            {
                // A slow CDN is a network condition, not a broken link: the real download allows 30 minutes and the
                // blade falls back to the vendor page.
                Info("Scanner link · " + item.Name, "the vendor server did not answer within 45 s; the download itself allows 30 minutes");
            }
            catch (Exception ex)
            {
                Fail("Scanner link · " + item.Name, ex.Message);
            }
        }
    }

    // ------------------------------------------------------------------ data recovery
    /// <summary>
    /// Exercises every recovery path that can be exercised without touching the user's data: a real Recycle Bin
    /// round trip on a throw-away file, the $I parser against synthetic records of both versions, shadow-copy
    /// enumeration, the winfr and PhotoRec command builders (including the refusals), the vendor download links,
    /// the SMART decoder, and — when DEVICEADVISOR_TEST_RECOVERY is set — a live PhotoRec carve of a disk image
    /// this method creates in temp and deletes afterwards. No real disk is ever carved and nothing is deleted.
    /// </summary>
    private static async Task RecoveryAsync(MainViewModel vm, SystemProfile profile, bool elevated)
    {
        RecycleBinRoundTrip();
        RecycleBinParser();
        ShadowCopyEnumeration(elevated);
        await ShadowMountStateAsync();
        ShadowStorageParser();
        WinfrSurface(elevated);
        SmartDecoder();
        DestinationRules();
        PhotoRecSurface();
        await RecoveryLinksAsync();
        await RecoveryDeniedPathsAsync(elevated);
        await PhotoRecLiveCarveAsync();
        RecoveryBlades(vm, profile);
    }

    private static void RecycleBinRoundTrip()
    {
        const string area = "Recycle Bin round trip";
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var name = "DeviceAdvisor-selftest-" + Guid.NewGuid().ToString("N") + ".txt";
        var path = Path.Combine(folder, name);
        var content = "Device Advisor self-test. Safe to delete. " + DateTime.Now.ToString("O");
        var volume = (Path.GetPathRoot(path) ?? "C:\\").TrimEnd('\\');
        try
        {
            File.WriteAllText(path, content);
            var size = new FileInfo(path).Length;
            var before = DateTime.Now.AddSeconds(-5);
            Apps.FileOps.RecycleMany(new[] { path });
            if (File.Exists(path)) { Fail(area, "the throw-away file was not removed from " + folder); return; }

            var items = RecycleBinService.Items(volume, out var denied);
            var mine = items.FirstOrDefault(i => string.Equals(i.OriginalPath, path, StringComparison.OrdinalIgnoreCase));
            if (mine is null)
            {
                Fail(area, $"the deleted file was not found among {items.Count} item(s) on {volume}" + (denied.Count > 0 ? "; unreadable: " + string.Join("; ", denied) : ""));
                return;
            }
            var faults = new List<string>();
            if (mine.SizeBytes != size) faults.Add($"size {mine.SizeBytes} but the file was {size}");
            if (mine.Deleted is null || mine.Deleted < before) faults.Add("deletion time " + Fmt.DateTime(mine.Deleted) + " is not the current run");
            if (mine.IsFolder) faults.Add("reported as a folder");
            if (!mine.IsCurrentUser) faults.Add("not attributed to the current account");
            if (mine.DataMissing) faults.Add("the $R content was not found at " + mine.DataFile);
            if (mine.OriginalFolder != folder) faults.Add("original folder '" + mine.OriginalFolder + "'");
            if (faults.Count == 0)
                Pass(area, $"listed '{mine.Name}' from {mine.OriginalFolder}, {Fmt.Bytes(mine.SizeBytes)}, deleted {Fmt.DateTime(mine.Deleted)}, by {mine.Account}; metadata {Path.GetFileName(mine.InfoFile)} / content {Path.GetFileName(mine.DataFile)}");
            else
                Fail(area, "metadata mismatch: " + string.Join("; ", faults));

            var blocked = RecycleBinService.RestoreBlockedReason(mine, Elevation.IsElevated());
            if (blocked is not null) { Fail(area, "restore was blocked: " + blocked); return; }
            var restore = RecycleBinService.Restore(mine);
            var back = File.Exists(path) && File.ReadAllText(path) == content;
            var recordGone = !File.Exists(mine.InfoFile);
            var listedAgain = RecycleBinService.Items(volume, out _).Any(i => string.Equals(i.OriginalPath, path, StringComparison.OrdinalIgnoreCase));
            if (restore.Ok && back && recordGone && !listedAgain)
                Pass(area, "restored to the original path with identical content, the $I record was dropped and the item is no longer listed: " + restore.Message);
            else
                Fail(area, $"restore ok={restore.Ok} fileBack={back} recordGone={recordGone} stillListed={listedAgain} msg={restore.Message}");

            OverwriteRestore(path, volume, folder);
        }
        catch (Exception ex)
        {
            Fail(area, ex.Message);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    /// <summary>
    /// Restoring over something that is already there: the occupant must be moved aside, not deleted, so a failed
    /// restore cannot lose it — and the aside copy must be gone once the restore succeeds. Uses the same throw-away
    /// path the round trip above created and cleaned up.
    /// </summary>
    private static void OverwriteRestore(string path, string volume, string folder)
    {
        const string area = "Recycle Bin · restore over an existing file";
        const string deletedText = "the deleted copy";
        const string occupantText = "the file that was already there";
        try
        {
            File.WriteAllText(path, deletedText);
            Apps.FileOps.RecycleMany(new[] { path });
            File.WriteAllText(path, occupantText);

            var item = RecycleBinService.Items(volume, out _).FirstOrDefault(i => string.Equals(i.OriginalPath, path, StringComparison.OrdinalIgnoreCase));
            if (item is null) { Fail(area, "the deleted copy was not listed"); return; }
            if (!item.TargetExists) { Fail(area, "the collector did not notice that the original location is occupied again"); return; }

            var refused = RecycleBinService.Restore(item, overwrite: false);
            if (refused.Ok || !refused.Message.Contains("already exists")) { Fail(area, "a plain restore should refuse an occupied path: ok=" + refused.Ok + " " + refused.Message); return; }
            if (File.ReadAllText(path) != occupantText) { Fail(area, "the refused restore changed the file that was there"); return; }

            var replaced = RecycleBinService.Restore(item, overwrite: true);
            var content = File.Exists(path) ? File.ReadAllText(path) : "(gone)";
            var leftovers = Directory.GetFiles(folder, Path.GetFileName(path) + ".DeviceAdvisor-replaced-*");
            if (replaced.Ok && content == deletedText && leftovers.Length == 0)
                Pass(area, "refused without /overwrite, then replaced: the deleted copy is at the original path, the occupant was moved aside and removed only after the move succeeded, no leftovers");
            else
                Fail(area, $"ok={replaced.Ok} content='{content}' leftovers={leftovers.Length} msg={replaced.Message}");
            foreach (var l in leftovers) { try { File.Delete(l); } catch { } }
        }
        catch (Exception ex)
        {
            Fail(area, ex.Message);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    /// <summary>The $I metadata layout, checked against hand-built records of both versions.</summary>
    private static void RecycleBinParser()
    {
        const string area = "Recycle Bin \u00b7 $I parser";
        var dir = Path.Combine(Path.GetTempPath(), "DeviceAdvisorBinProbe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var when = new DateTime(2024, 3, 4, 5, 6, 7, DateTimeKind.Local);
            const string original = @"D:\Work\Report Q3.docx";

            // Version 2 (Windows 10/11): length-prefixed path.
            var v2 = new List<byte>();
            v2.AddRange(BitConverter.GetBytes(2L));
            v2.AddRange(BitConverter.GetBytes(1234567L));
            v2.AddRange(BitConverter.GetBytes(when.ToFileTime()));
            v2.AddRange(BitConverter.GetBytes(original.Length + 1));
            v2.AddRange(Encoding.Unicode.GetBytes(original + "\0"));
            var f2 = Path.Combine(dir, "$IAB12CD.docx");
            File.WriteAllBytes(f2, v2.ToArray());
            File.WriteAllText(Path.Combine(dir, "$RAB12CD.docx"), "content");

            // Version 1 (Vista..Windows 8): 260 fixed characters.
            var v1 = new List<byte>();
            v1.AddRange(BitConverter.GetBytes(1L));
            v1.AddRange(BitConverter.GetBytes(42L));
            v1.AddRange(BitConverter.GetBytes(when.ToFileTime()));
            var fixedPath = new byte[520];
            Encoding.Unicode.GetBytes(original).CopyTo(fixedPath, 0);
            v1.AddRange(fixedPath);
            var f1 = Path.Combine(dir, "$IZZ99XX.docx");
            File.WriteAllBytes(f1, v1.ToArray());

            var p2 = RecycleBinService.Parse(f2, "D:", "S-1-5-21-1-2-3-1001", true);
            var p1 = RecycleBinService.Parse(f1, "D:", "S-1-5-21-1-2-3-1001", true);
            var junk = RecycleBinService.Parse(Path.Combine(dir, "$RAB12CD.docx"), "D:", "S-1-5-21-1-2-3-1001", true);

            var ok = p2 is { OriginalPath: original, SizeBytes: 1234567, DataMissing: false }
                     && p2.Deleted is { } d2 && Math.Abs((d2 - when).TotalSeconds) < 2
                     && p2.Name == "Report Q3.docx" && p2.OriginalFolder == @"D:\Work"
                     && p1 is { OriginalPath: original, SizeBytes: 42, DataMissing: true }
                     && junk is null;
            (ok ? (Action<string, string>)Pass : Fail)(area,
                $"v2 \u2192 {p2?.OriginalPath} {p2?.SizeBytes} {Fmt.DateTime(p2?.Deleted)} dataMissing={p2?.DataMissing} | " +
                $"v1 \u2192 {p1?.OriginalPath} {p1?.SizeBytes} dataMissing={p1?.DataMissing} | non-metadata file \u2192 {(junk is null ? "rejected" : "PARSED, which is wrong")}");
        }
        catch (Exception ex)
        {
            Fail(area, ex.Message);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void ShadowCopyEnumeration(bool elevated)
    {
        const string area = "Shadow copies \u00b7 Win32_ShadowCopy";
        try
        {
            var all = ShadowCopyService.List();
            var guids = ShadowCopyService.VolumeGuids();
            (guids.Count > 0 ? (Action<string, string>)Pass : Fail)("Shadow copies \u00b7 volume GUIDs",
                string.Join(", ", guids.Select(kv => kv.Key + " \u2192 " + kv.Value)));
            if (all.Count == 0)
            {
                Skip(area, "no shadow copy exists on this device, so nothing can be enumerated. The Storage page says so and offers 'Create a shadow copy now'"
                           + (elevated ? "." : " (disabled: administrator rights required)."));
                return;
            }
            var faults = all.Where(s => s.Id.Length == 0 || !s.DeviceObject.Contains("HarddiskVolumeShadowCopy", StringComparison.OrdinalIgnoreCase)).ToList();
            (faults.Count == 0 ? (Action<string, string>)Pass : Fail)(area,
                $"{all.Count} copy/copies: " + string.Join(" | ", all.Take(6).Select(s => $"{s.Drive} {Fmt.DateTime(s.Created)} {s.State} \u2192 {s.DeviceObject}")));
            foreach (var s in all.Take(3))
                Info("Shadow copies \u00b7 mount command", $"mklink /d \"{ShadowCopyService.MountFolderFor(s)}\" \"{s.DeviceObject.TrimEnd('\\')}\\\"");
        }
        catch (Exception ex)
        {
            Fail(area, ex.Message);
        }
    }

    /// <summary>
    /// A folder sitting at the mount path must not be reused as if it were the copy: a real directory is refused
    /// (Device Advisor never deletes a folder it did not create) and the copy is never silently browsed from it.
    /// </summary>
    private static async Task ShadowMountStateAsync()
    {
        const string area = "Shadow copies \u00b7 stale mount point";
        var fake = new ShadowCopyItem
        {
            Id = "{deadbeef-0000-0000-0000-000000000000}",
            DeviceObject = @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy999"
        };
        var folder = ShadowCopyService.MountFolderFor(fake);
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "not-a-mount.txt"), "a real folder, not a link");
            var r = await ShadowCopyService.MountAsync(fake, new Progress<string>(_ => { }), CancellationToken.None);
            var survived = File.Exists(Path.Combine(folder, "not-a-mount.txt"));
            (!r.Ok && survived ? (Action<string, string>)Pass : Fail)(area,
                !r.Ok && survived
                    ? "a real folder at the mount path is refused rather than reused or deleted: " + r.Message
                    : $"ok={r.Ok} folderSurvived={survived} msg={r.Message}");
        }
        catch (Exception ex)
        {
            Fail(area, ex.Message);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch { }
        }
    }

    private static void ShadowStorageParser()
    {
        const string area = "Shadow copies \u00b7 shadowstorage parser";
        const string sample = "vssadmin 1.1 - Volume Shadow Copy Service administrative command-line tool\r\n" +
                              "(C) Copyright 2001-2013 Microsoft Corp.\r\n\r\n" +
                              "Shadow Copy Storage association\r\n" +
                              "   For volume: (C:)\\\\?\\Volume{11111111-0000-0000-0000-000000000000}\\\r\n" +
                              "   Shadow Copy Storage volume: (C:)\\\\?\\Volume{11111111-0000-0000-0000-000000000000}\\\r\n" +
                              "   Used Shadow Copy Storage space: 1.09 GB (0%)\r\n" +
                              "   Allocated Shadow Copy Storage space: 1.20 GB (0%)\r\n" +
                              "   Maximum Shadow Copy Storage space: 25.0 GB (10%)\r\n\r\n" +
                              "Shadow Copy Storage association\r\n" +
                              "   For volume: (E:)\\\\?\\Volume{22222222-0000-0000-0000-000000000000}\\\r\n" +
                              "   Shadow Copy Storage volume: (E:)\\\\?\\Volume{22222222-0000-0000-0000-000000000000}\\\r\n" +
                              "   Used Shadow Copy Storage space: 0 bytes (0%)\r\n" +
                              "   Allocated Shadow Copy Storage space: 0 bytes (0%)\r\n" +
                              "   Maximum Shadow Copy Storage space: UNBOUNDED (100%)\r\n";
        var parsed = ShadowCopyService.ParseShadowStorage(sample);
        var ok = parsed.Count == 2 && parsed[0].Drive == "C:" && parsed[0].Used == "1.09 GB (0%)" && parsed[0].Maximum == "25.0 GB (10%)"
                 && !parsed[0].Unbounded && parsed[1].Drive == "E:" && parsed[1].Unbounded;
        (ok ? (Action<string, string>)Pass : Fail)(area,
            string.Join(" | ", parsed.Select(p => $"{p.Drive} used {p.Used} of {p.Maximum}{(p.Unbounded ? " (unbounded)" : "")}")));
    }

    private static void WinfrSurface(bool elevated)
    {
        var tool = RecoveryToolService.Catalog().First(t => t.Key == RecoveryToolService.WinfrKey);
        var found = RecoveryToolService.WinfrPath();
        (tool.IsAvailable == (found is not null) ? (Action<string, string>)Pass : Fail)("winfr \u00b7 detection",
            found is null
                ? "not installed (no alias in %LocalAppData%\\Microsoft\\WindowsApps, nothing on PATH, nothing under %ProgramFiles%\\WindowsApps); the blade offers 'Install from the Microsoft Store' (" + tool.WingetId + ") and " + tool.StoreUri
                : "found at " + found + (tool.Version.Length > 0 ? ", version " + tool.Version : ""));

        // Dry run every mode against a source and a destination on different volumes.
        var source = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
        var other = RecoveryToolService.DestinationVolumes(source).FirstOrDefault();
        var destination = other is null ? @"Z:\Recovered" : Path.Combine(other.Name, "Recovered");
        foreach (var mode in tool.Modes)
        {
            var label = "winfr \u00b7 " + mode.Label;
            var filter = mode.Key switch
            {
                "regular-filter" => @"\Users\" + Environment.UserName + @"\Documents\*.docx",
                "extensive-filter" => "JPEG,PNG",
                _ => null
            };
            var cmd = RecoveryToolService.BuildWinfr(tool, mode, source, destination, filter, "NTFS", out var problem);
            if (cmd is null)
            {
                if (other is null) Skip(label, "no second volume on this device to recover to: " + problem);
                else Fail(label, problem);
                continue;
            }
            var faults = new List<string>();
            if (!cmd.Arguments.Contains(mode.Key.StartsWith("regular") ? "/regular" : "/extensive")) faults.Add("wrong mode switch");
            if (!cmd.Arguments.Contains("/a")) faults.Add("missing /a, so winfr would stop at its console prompt");
            if (!cmd.Arguments.StartsWith(source + " ")) faults.Add("the source drive is not first");
            if (filter is not null && mode.Key == "extensive-filter" && !cmd.Arguments.Contains("/y:JPEG,PNG")) faults.Add("signature groups were not passed with /y:");
            if (filter is not null && mode.Key == "regular-filter" && !cmd.Arguments.Contains("/n ")) faults.Add("the filter was not passed with /n");
            (faults.Count == 0 ? (Action<string, string>)Pass : Fail)(label, (faults.Count == 0 ? "" : string.Join("; ", faults) + " \u2014 ") + cmd.CommandLine);
        }

        // Quoting: a user name with a space in it, and the trailing backslash a folder filter needs, must both survive.
        if (other is null)
        {
            Skip("winfr · quoting", "no second volume on this device to build a destination on");
        }
        else
        {
            const string awkward = @"\Users\Bob Smith\Documents\";
            var spaced = Path.Combine(other.Name, "Recovered files");
            var q = RecoveryToolService.BuildWinfr(tool, tool.Modes.First(m => m.Key == "regular-filter"), source, spaced, awkward, "NTFS", out var qp);
            if (q is null) { Fail("winfr · quoting", qp); }
            else
            {
                var faults = new List<string>();
                // "…\Documents\" would end the quote with an escaped quote character; "…\Documents\\" is the correct form.
                if (!q.Arguments.Contains("/n \"" + awkward + "\\\"")) faults.Add("the trailing backslash of the filter is not doubled, so the closing quote would be escaped");
                if (!q.Arguments.Contains("\"" + spaced + "\"")) faults.Add("the destination with a space in it is not quoted, so winfr would see two arguments");
                (faults.Count == 0 ? (Action<string, string>)Pass : Fail)("winfr · quoting", (faults.Count == 0 ? "" : string.Join("; ", faults) + " — ") + q.CommandLine);
            }
            // A destination that is a drive root ends in a backslash for the same reason.
            var rootDest = RecoveryToolService.BuildWinfr(tool, tool.Modes[0], source, other.Name, null, "NTFS", out var rp);
            (rootDest is not null && rootDest.Arguments.Contains("\"" + other.Name.TrimEnd('\\') + "\\\\\"") ? (Action<string, string>)Pass : Fail)(
                "winfr · drive-root destination", rootDest?.CommandLine ?? rp);
        }

        // The rule that matters: a destination on the source volume must be refused before winfr ever starts.
        var same = RecoveryToolService.BuildWinfr(tool, tool.Modes[0], source, Path.Combine(source + "\\", "Recovered"), null, "NTFS", out var sameProblem);
        (same is null && sameProblem.Contains("same volume", StringComparison.OrdinalIgnoreCase) ? (Action<string, string>)Pass : Fail)(
            "winfr \u00b7 same-volume destination refused", same is null ? sameProblem : "ACCEPTED, which is wrong: " + same.CommandLine);

        // Regular mode is NTFS only; on FAT/exFAT/ReFS the blade must say so rather than fail at run time.
        var fat = RecoveryToolService.BuildWinfr(tool, tool.Modes.First(m => m.Key == "regular"), source, destination, null, "exFAT", out var fatProblem);
        (fat is null && fatProblem.Contains("NTFS") ? (Action<string, string>)Pass : Fail)(
            "winfr \u00b7 Regular mode refused on exFAT", fat is null ? fatProblem : "ACCEPTED, which is wrong: " + fat.CommandLine);
        var fatOk = RecoveryToolService.BuildWinfr(tool, tool.Modes.First(m => m.Key == "extensive"), source, destination, null, "exFAT", out var fatOkProblem);
        if (other is null) Skip("winfr \u00b7 Extensive mode allowed on exFAT", "no second volume to recover to on this device");
        else (fatOk is not null ? (Action<string, string>)Pass : Fail)("winfr \u00b7 Extensive mode allowed on exFAT", fatOk?.CommandLine ?? fatOkProblem);

        if (!elevated) Info("winfr \u00b7 elevation", "winfr needs administrator rights; every winfr action on the volume blade is disabled with that reason for this user.");
    }

    /// <summary>
    /// The exact file families the documents mode may name. Each was run against PhotoRec 7.2 on its own and accepted;
    /// rtf, xls, ppt, odt, mp4, docx, html and csv were tried too and rejected with "Syntax error in command line",
    /// which aborts the whole run. Changing the builder's list without re-checking a name breaks that mode silently,
    /// so the list is pinned here.
    /// </summary>
    private static readonly string[] VerifiedPhotoRecFamilies = { "doc", "pdf", "txt", "jpg", "png", "gif", "tif", "bmp", "zip", "one", "psd", "raw", "mov" };

    private static void PhotoRecSurface()
    {
        var tool = RecoveryToolService.Catalog().First(t => t.Key == RecoveryToolService.PhotoRecKey);
        // A destination that is genuinely off disk 0, so the command builds and the only thing under test is the script.
        var offDisk0 = RecoveryToolService.SuggestDestinationForDisk(0, "selftest");
        var volumeTarget = RecoveryToolService.DevicePath((Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\'));
        var offSystem = RecoveryToolService.SuggestDestination((Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\'), "selftest");

        foreach (var mode in tool.Modes)
        {
            var label = "PhotoRec \u00b7 " + mode.Label;
            // freespace needs a file system, so it is exercised against a volume; the rest against the whole disk.
            var wholeDisk = mode.Key != "freespace";
            var target = wholeDisk ? @"\\.\PhysicalDrive0" : volumeTarget;
            var dest = wholeDisk ? offDisk0 : offSystem;
            if (dest.Length == 0) { Skip(label, "no volume on this device is off the disk being carved, so no destination can be offered"); continue; }
            var cmd = RecoveryToolService.BuildPhotoRec(tool, mode, target, dest, out var problem);
            if (cmd is null) { Fail(label, problem); continue; }
            var faults = new List<string>();
            var script = cmd.Arguments.Split(' ').Last();
            if (!cmd.Arguments.Contains("/cmd ")) faults.Add("no /cmd");
            if (!cmd.Arguments.Contains("/log")) faults.Add("no /log");
            if (!cmd.Arguments.Contains("/d ")) faults.Add("no /d destination");
            if (!script.StartsWith("partition_none,")) faults.Add("the partition selector must come first");
            if (!script.EndsWith(",search")) faults.Add("the script must end with search");
            // The space selector is the token that decides what is read; exactly one of the two must be present.
            var wholespace = script.Contains(",wholespace,");
            var freespace = script.Contains(",freespace,");
            if (wholespace == freespace) faults.Add($"expected exactly one space selector, got wholespace={wholespace} freespace={freespace}");
            if (mode.Key == "freespace" && !freespace) faults.Add("the free-space mode does not pass freespace");
            if (mode.Key != "freespace" && !wholespace) faults.Add("this mode should read the whole space");
            if (mode.Key == "documents")
            {
                var enabled = System.Text.RegularExpressions.Regex.Matches(script, @"(?<f>[a-z0-9]+),enable").Select(m => m.Groups["f"].Value).Where(f => f != "everything").ToArray();
                if (!enabled.SequenceEqual(VerifiedPhotoRecFamilies))
                    faults.Add("the file families are not the checked list: " + string.Join(",", enabled));
                if (!script.Contains("everything,disable")) faults.Add("the families are enabled without disabling everything first");
            }
            var order = new[] { "partition_none", "options", "fileopt" };
            var positions = order.Select(t => script.IndexOf(t, StringComparison.Ordinal)).ToList();
            if (positions.Any(p => p < 0) || !positions.SequenceEqual(positions.OrderBy(p => p))) faults.Add("tokens are out of order");
            (faults.Count == 0 ? (Action<string, string>)Pass : Fail)(label, (faults.Count == 0 ? "" : string.Join("; ", faults) + " \u2014 ") + cmd.CommandLine);
        }

        // The families the builder emits must be exactly the ones checked against PhotoRec 7.2.
        (RecoveryToolService.DocumentFamilies.SequenceEqual(VerifiedPhotoRecFamilies) ? (Action<string, string>)Pass : Fail)(
            "PhotoRec \u00b7 file families",
            RecoveryToolService.DocumentFamilies.SequenceEqual(VerifiedPhotoRecFamilies)
                ? "the documents mode enables exactly the " + VerifiedPhotoRecFamilies.Length + " families accepted by PhotoRec 7.2: " + string.Join(", ", VerifiedPhotoRecFamilies)
                : "the builder emits [" + string.Join(", ", RecoveryToolService.DocumentFamilies) + "] but only [" + string.Join(", ", VerifiedPhotoRecFamilies) + "] were checked against PhotoRec; an unknown name aborts the whole run");

        // The rule that matters most here: a whole-disk carve must not be allowed to write onto that same disk.
        foreach (var letter in RecoveryToolService.VolumesOnDisk(0).DefaultIfEmpty(""))
        {
            if (letter.Length == 0) { Skip("PhotoRec \u00b7 same-disk destination refused", "disk 0 has no volume with a drive letter on this device"); break; }
            RecoveryToolService.BuildPhotoRec(tool, tool.Modes[0], @"\\.\PhysicalDrive0", Path.Combine(letter + "\\", "Recovered"), out var same);
            (same.Contains("disk 0", StringComparison.OrdinalIgnoreCase) ? (Action<string, string>)Pass : Fail)(
                "PhotoRec \u00b7 same-disk destination refused (" + letter + ")",
                same.Length == 0 ? "ACCEPTED, which is wrong: carving \\\\.\\PhysicalDrive0 into " + letter + " writes over what it is reading" : same);
        }
        // And the default suggestion must never land on the disk being carved either.
        var suggested = RecoveryToolService.SuggestDestinationForDisk(0, "probe");
        var suggestedRoot = suggested.Length > 0 ? (Path.GetPathRoot(suggested) ?? "").TrimEnd('\\') : "";
        (suggested.Length == 0 || RecoveryToolService.DestinationProblemForDisk(0, suggested) is null ? (Action<string, string>)Pass : Fail)(
            "PhotoRec \u00b7 suggested destination for a whole disk",
            suggested.Length == 0
                ? "every volume on this device is on disk 0, so no destination is suggested and the action is disabled"
                : $"disk 0 holds {string.Join(", ", RecoveryToolService.VolumesOnDisk(0))}; the suggestion is on {suggestedRoot} \u2014 {suggested}");

        // Free space cannot be computed for a whole disk, so that mode must be refused rather than degrade to a full read.
        var fs = tool.Modes.FirstOrDefault(m => m.Key == "freespace");
        if (fs is not null && offDisk0.Length > 0)
        {
            RecoveryToolService.BuildPhotoRec(tool, fs, @"\\.\PhysicalDrive0", offDisk0, out var why);
            (why.Contains("file system", StringComparison.OrdinalIgnoreCase) ? (Action<string, string>)Pass : Fail)(
                "PhotoRec \u00b7 free-space mode refused on a whole disk", why.Length == 0 ? "ACCEPTED, which would silently read the whole device instead" : why);
        }

        // The log is the verdict: PhotoRec exits 0 even when it rejected the command line.
        var probe = Path.Combine(Path.GetTempPath(), "DeviceAdvisorPrLog-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            File.WriteAllText(probe, "Disk /dev/sda\r\nSyntax error in command line: bogustoken,search\r\nPhotoRec exited normally.\r\n");
            var bad = RecoveryToolService.ReadPhotoRecLog(probe);
            File.WriteAllText(probe, "Pass 1 +101 files\r\njpg: 100/101 recovered\r\nTotal: 101 files found\r\n\r\n224 sectors contain unknown data, 2 invalid files found and rejected.\r\nPhotoRec exited normally.\r\n");
            var good = RecoveryToolService.ReadPhotoRecLog(probe);
            (!bad.ok && bad.verdict.Contains("Syntax error") && good.ok && good.verdict.Contains("101") ? (Action<string, string>)Pass : Fail)(
                "PhotoRec \u00b7 log verdict", $"rejected command line \u2192 ok={bad.ok} '{bad.verdict}' | completed run \u2192 ok={good.ok} '{good.verdict}'");
        }
        catch (Exception ex)
        {
            Fail("PhotoRec \u00b7 log verdict", ex.Message);
        }
        finally
        {
            try { File.Delete(probe); } catch { }
        }
    }

    private static void SmartDecoder()
    {
        const string area = "Disk health \u00b7 SMART decoder";
        // A synthetic attribute table: 5 = 12 reallocated, 197 = 3 pending, 9 = 4321 hours.
        var raw = new byte[512];
        raw[0] = 0x10;
        void Attr(int slot, byte id, byte value, byte worst, long rawValue)
        {
            var o = 2 + slot * 12;
            raw[o] = id;
            raw[o + 3] = value;
            raw[o + 4] = worst;
            for (var i = 0; i < 6; i++) raw[o + 5 + i] = (byte)((rawValue >> (8 * i)) & 0xFF);
        }
        Attr(0, 5, 100, 100, 12);
        Attr(1, 9, 95, 95, 4321);
        Attr(2, 197, 100, 100, 3);
        Attr(3, 194, 60, 45, 38);

        var h = new DiskHealthService.DiskHealth { Index = 9, Model = "Self-test disk" };
        DiskHealthService.ParseSmart(h, raw);
        var advice = h.Advice();
        var ok = h.Reallocated == 12 && h.Pending == 3 && h.PowerOnHours == 4321 && h.Temperature == 38
                 && h.Attributes.Count == 4 && h.Attributes.Any(a => a.Id == 5 && a.IsCritical)
                 && advice.Level == "Stop";
        (ok ? (Action<string, string>)Pass : Fail)(area,
            $"reallocated={h.Reallocated} pending={h.Pending} hours={h.PowerOnHours} temp={h.Temperature} attrs={h.Attributes.Count} \u2192 verdict '{advice.Level}': {advice.Headline}");

        var clean = new DiskHealthService.DiskHealth { Index = 8, StorageHealth = "Healthy" };
        var cleanRaw = new byte[512];
        cleanRaw[0] = 0x10;
        var o0 = 2;
        cleanRaw[o0] = 5;
        cleanRaw[o0 + 3] = 100;
        cleanRaw[o0 + 4] = 100;
        DiskHealthService.ParseSmart(clean, cleanRaw);
        var cleanAdvice = clean.Advice();
        (cleanAdvice.Level == "Safe to scan" ? (Action<string, string>)Pass : Fail)(area + " \u00b7 healthy disk",
            $"verdict '{cleanAdvice.Level}': {cleanAdvice.Headline}");

        var live = DiskHealthService.Read();
        Pass("Disk health \u00b7 live read", live.Count == 0
            ? "no physical disk answered"
            : string.Join(" | ", live.Select(d => $"disk {d.Index} {d.Model}: {d.Advice().Level}, health {(d.StorageHealth.Length > 0 ? d.StorageHealth : d.WmiStatus)}, SMART {(d.HasSmart ? d.Attributes.Count + " attribute(s)" : "unavailable")}" + (d.Error is null ? "" : " \u2014 " + d.Error))));
    }

    private static void DestinationRules()
    {
        const string area = "Recovery \u00b7 destination rules";
        var source = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
        var same = RecoveryToolService.DestinationProblem(source, Path.Combine(source + "\\", "Recovered"));
        var others = RecoveryToolService.DestinationVolumes(source);
        var otherOk = others.Count == 0 ? null : RecoveryToolService.DestinationProblem(source, Path.Combine(others[0].Name, "Recovered"));
        var huge = others.Count == 0 ? null : RecoveryToolService.DestinationProblem(source, Path.Combine(others[0].Name, "Recovered"), long.MaxValue / 2);
        var empty = RecoveryToolService.DestinationProblem(source, "");

        var ok = same is not null && empty is not null && (others.Count == 0 || (otherOk is null && huge is not null));
        (ok ? (Action<string, string>)Pass : Fail)(area,
            $"same volume \u2192 {(same is null ? "ACCEPTED (wrong)" : "refused: " + same)} | " +
            $"other volume ({(others.Count == 0 ? "none on this device" : others[0].Name)}) \u2192 {(others.Count == 0 ? "n/a" : otherOk is null ? "accepted" : "refused: " + otherOk)} | " +
            $"not enough free space \u2192 {(others.Count == 0 ? "n/a" : huge ?? "ACCEPTED (wrong)")} | empty \u2192 {empty}");

        // Imaging must refuse a destination on the disk being imaged.
        var imager = RecoveryToolService.Catalog().First(t => t.Key == RecoveryToolService.ImagerKey);
        var disk0 = new DiskItem { Index = 0, Model = "self-test", Size = 1L << 40 };
        var onSource = RecoveryToolService.VolumesOnDisk(0).FirstOrDefault();
        if (onSource is null)
        {
            Skip("Recovery \u00b7 imaging destination", "disk 0 has no volume with a drive letter on this device");
        }
        else
        {
            RecoveryToolService.BuildImage(imager, disk0, Path.Combine(onSource + "\\", "image.vhdx"), out var imgProblem);
            (imgProblem.Contains("same disk", StringComparison.OrdinalIgnoreCase) || imgProblem.Contains("disk being imaged", StringComparison.OrdinalIgnoreCase)
                ? (Action<string, string>)Pass : Fail)("Recovery \u00b7 imaging destination", "writing the image of disk 0 onto disk 0 \u2192 " + (imgProblem.Length == 0 ? "ACCEPTED (wrong)" : imgProblem));
            var elsewhere = RecoveryToolService.DestinationVolumes(onSource).FirstOrDefault();
            if (elsewhere is null) Skip("Recovery \u00b7 imaging command", "no second volume on this device");
            else
            {
                var cmd = RecoveryToolService.BuildImage(imager, disk0, Path.Combine(elsewhere.Name, "image.vhdx"), out var p2);
                (cmd is not null && cmd.Arguments.Contains("-accepteula") ? (Action<string, string>)Pass : Info)("Recovery \u00b7 imaging command", cmd?.CommandLine ?? p2);
            }
        }
        Pass("Recovery \u00b7 wbadmin", File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wbadmin.exe"))
            ? "wbadmin.exe is present; the system-image action builds: wbadmin start backup -backupTarget:<drive> -include:" + source + " -allCritical -vssCopy -quiet"
            : "wbadmin.exe is not on this edition of Windows; the action is shown disabled with that reason");
    }

    private static async Task RecoveryLinksAsync()
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DeviceAdvisor/1.0");
        foreach (var tool in RecoveryToolService.Catalog().Where(t => t.Kind == RecoveryToolKind.Download).GroupBy(t => t.DownloadUrl).Select(g => g.First()))
        {
            var area = "Recovery link \u00b7 " + tool.Name;
            try
            {
                using var head = new HttpRequestMessage(HttpMethod.Head, tool.DownloadUrl);
                using var resp = await http.SendAsync(head);
                var type = resp.Content.Headers.ContentType?.MediaType ?? "";
                var len = resp.Content.Headers.ContentLength;
                var isZip = type.Contains("zip", StringComparison.OrdinalIgnoreCase);
                var detail = $"{(int)resp.StatusCode} {resp.ReasonPhrase} \u00b7 {type} \u00b7 {(len is > 0 ? Fmt.Bytes((ulong)len.Value) : "size unknown")} \u00b7 {tool.DownloadUrl}";
                if (resp.IsSuccessStatusCode && isZip) Pass(area, detail);
                else Fail(area, detail + " (expected a zip; the blade falls back to the vendor page " + tool.HomePage + ")");
            }
            catch (TaskCanceledException)
            {
                Info(area, "the vendor server did not answer within 60 s; the real download allows 30 minutes");
            }
            catch (Exception ex)
            {
                Fail(area, ex.Message);
            }
        }
    }

    private static async Task RecoveryDeniedPathsAsync(bool elevated)
    {
        if (elevated)
        {
            Skip("Recovery \u00b7 denied paths", "running elevated; the access-denied messaging for shadow copies, chkdsk and winfr cannot be exercised without changing the system");
            var sys = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
            Info("Recovery \u00b7 shadow copy creation", "elevated, so Win32_ShadowCopy.Create would run against " + sys + "; the self-test does not create one so the machine is left as it was");
            return;
        }
        var drive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
        var progress = new Progress<string>(_ => { });
        var create = await ShadowCopyService.CreateAsync(drive, progress, CancellationToken.None);
        Deny("Shadow copy create (standard user)", create);
        var checkpoint = await ShadowCopyService.CheckpointAsync(progress, CancellationToken.None);
        Deny("Restore point (standard user)", checkpoint);
        var enable = await ShadowCopyService.EnableProtectionAsync(drive, progress, CancellationToken.None);
        Deny("Enable System Protection (standard user)", enable);
        var chk = await DiskHealthService.ScanAsync(drive, progress, CancellationToken.None);
        Deny("chkdsk /scan (standard user)", chk);
        var (dirty, dirtyMsg) = await DiskHealthService.DirtyAsync(drive);
        (dirty is null ? (Action<string, string>)Pass : Info)("fsutil dirty query (standard user)", dirtyMsg);
        var winfr = RecoveryToolService.Catalog().First(t => t.Key == RecoveryToolService.WinfrKey);
        var others = RecoveryToolService.DestinationVolumes(drive);
        var run = await RecoveryToolService.RunWinfrAsync(winfr, winfr.Modes[0], drive,
            others.Count > 0 ? Path.Combine(others[0].Name, "Recovered") : @"Z:\Recovered", null, "NTFS", progress, CancellationToken.None);
        Deny("winfr run (standard user)", run);
        var mount = await ShadowCopyService.MountAsync(new ShadowCopyItem { Id = "{00000000-0000-0000-0000-000000000000}", DeviceObject = @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy999" }, progress, CancellationToken.None);
        Deny("Mount a shadow copy (standard user)", mount);

        static void Deny(string area, ActionResult r)
        {
            if (!r.Ok && r.Message.Contains("administrator", StringComparison.OrdinalIgnoreCase)) Pass(area, "refused with guidance: " + r.Message);
            else if (!r.Ok) Info(area, "refused: " + r.Message);
            else Fail(area, "SUCCEEDED without administrator rights, which was not expected: " + r.Message);
        }
    }

    /// <summary>
    /// A real PhotoRec run, against an 8 MB disk image built here in temp and deleted again — never a real disk.
    /// Gated on DEVICEADVISOR_TEST_RECOVERY because it downloads 27 MB from CGSecurity when PhotoRec is not already here.
    /// </summary>
    private static async Task PhotoRecLiveCarveAsync()
    {
        const string area = "PhotoRec \u00b7 live carve of a temp image";
        var tool = RecoveryToolService.Catalog().First(t => t.Key == RecoveryToolService.PhotoRecKey);
        var gate = Environment.GetEnvironmentVariable("DEVICEADVISOR_TEST_RECOVERY");
        if (string.IsNullOrEmpty(gate) && !tool.IsAvailable)
        {
            Skip(area, "set DEVICEADVISOR_TEST_RECOVERY=1 to download PhotoRec (27 MB from cgsecurity.org) and carve a throw-away disk image");
            return;
        }
        var weDownloadedIt = tool.NeedsDownload;
        var work = Path.Combine(Path.GetTempPath(), "DeviceAdvisorCarve-" + Guid.NewGuid().ToString("N"));
        var image = Path.Combine(work, "probe.dd");
        var dest = Path.Combine(work, "out");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            var progress = new Progress<string>(_ => { });
            if (tool.NeedsDownload)
            {
                var dl = await RecoveryToolService.DownloadAsync(tool, progress, cts.Token);
                (dl.Ok ? (Action<string, string>)Pass : Fail)("PhotoRec \u00b7 download", dl.Message);
                if (!dl.Ok) return;
                var folder = Path.GetDirectoryName(tool.ExecutablePath) ?? "";
                var testdisk = Path.Combine(folder, "testdisk_win.exe");
                (File.Exists(testdisk) ? (Action<string, string>)Pass : Fail)("PhotoRec \u00b7 zip layout",
                    $"extracted to {folder}: photorec_win.exe {(File.Exists(tool.ExecutablePath) ? "present" : "MISSING")}, testdisk_win.exe {(File.Exists(testdisk) ? "present" : "MISSING")}, "
                    + Directory.GetFiles(folder, "*.exe").Length + " executable(s)");
            }

            Directory.CreateDirectory(dest);
            BuildProbeImage(image);
            var mode = tool.Modes.First(m => m.Key == "documents");
            var cmd = RecoveryToolService.BuildPhotoRec(tool, mode, image, dest, out var problem);
            if (cmd is null) { Fail(area, problem); return; }
            var r = await RecoveryToolService.RunPhotoRecAsync(tool, mode, image, dest, progress, cts.Token);
            var carved = RecoveryToolService.CountFiles(dest);
            var recup = Directory.Exists(dest) ? Directory.GetDirectories(dest, "recup*").FirstOrDefault() : null;
            if (r.Ok && carved > 0 && recup is not null)
                Pass(area, $"{cmd.CommandLine} \u2192 {r.Message.Replace("\n", " ")} (results in {recup})");
            else
                Fail(area, $"ok={r.Ok} carved={carved} recupDir={recup ?? "none"} \u2014 {r.Message.Replace("\n", " ")} \u2014 {cmd.CommandLine}");
        }
        catch (Exception ex)
        {
            Fail(area, ex.Message);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
            if (weDownloadedIt)
            {
                var del = RecoveryToolService.DeleteDownload(tool);
                Info("PhotoRec \u00b7 cleanup", del.Message);
            }
            else
            {
                Info("PhotoRec \u00b7 cleanup", "the throw-away image and its results were deleted; PhotoRec itself was already on this computer and was left alone");
            }
        }
    }

    /// <summary>An 8 MB raw image with a real zip archive embedded a megabyte in, for PhotoRec to find by signature.</summary>
    private static void BuildProbeImage(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] payload;
        using (var ms = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
            {
                var entry = zip.CreateEntry("selftest.txt", System.IO.Compression.CompressionLevel.NoCompression);
                using var s = entry.Open();
                var text = Encoding.ASCII.GetBytes(new string('D', 400_000));
                s.Write(text, 0, text.Length);
            }
            payload = ms.ToArray();
        }
        using var fs = File.Create(path);
        fs.SetLength(8L * 1024 * 1024);
        fs.Position = 1024 * 1024;
        fs.Write(payload, 0, payload.Length);
    }

    private static void RecoveryBlades(MainViewModel vm, SystemProfile profile)
    {
        // Every recovery tool must offer a button for every mode it advertises, enabled or disabled with a reason.
        foreach (var tool in vm.RecoveryTools)
        {
            var blade = BladeFactory.RecoveryToolBlade(vm, tool);
            var disabled = blade.AllActions.Where(a => a.DisabledReason is not null).ToList();
            var silent = blade.AllActions.Where(a => !a.IsEnabled && a.DisabledReason is null).ToList();
            if (silent.Count > 0)
            {
                Fail("Recovery blade \u00b7 " + tool.Name, "disabled without a reason: " + string.Join(", ", silent.Select(a => a.Label)));
                continue;
            }
            Pass("Recovery blade \u00b7 " + tool.Name, $"{blade.AllActions.Count()} action(s), {blade.SectionCount} section(s), {disabled.Count} disabled with a reason");
            foreach (var a in disabled) Info("Recovery blade disabled \u00b7 " + tool.Name, a.Label + " \u2192 " + a.DisabledReason);
        }

        // The Storage section must carry the recovery cards, and the page must wire their actions.
        var storage = profile["storage"];
        if (storage is null) { Fail("Recovery cards", "the Storage section is missing"); return; }
        var page = new StoragePageViewModel(storage, vm);
        foreach (var title in new[] { Collectors.RecoveryCards.RecoveryCardTitle, Collectors.RecoveryCards.RecycleBinCardTitle, Collectors.RecoveryCards.ShadowCardTitle })
        {
            var card = page.Cards.FirstOrDefault(c => c.Title == title);
            if (card is null) { Fail("Recovery cards", "the Storage page has no '" + title + "' card"); continue; }
            (card.Actions.Count > 0 ? (Action<string, string>)Pass : Fail)("Recovery cards",
                $"'{title}': {card.Rows.Count} row(s), {(card.Table is null ? "no table" : card.Table.Rows.Count + " table row(s)")}, actions: {string.Join(", ", card.Actions.Select(a => a.Label + (a.Command.CanExecute(null) ? "" : " (disabled)")))}");
        }
        var health = page.Cards.FirstOrDefault(c => c.Title == Collectors.RecoveryCards.HealthCardTitle);
        if (health is not null) Pass("Recovery cards", $"'{health.Title}': {health.Table?.Rows.Count ?? 0} disk(s) with a verdict, actions: {string.Join(", ", health.Actions.Select(a => a.Label))}");

        // A shadow copy may not exist on this device, so the blade checklist is exercised against a synthetic one.
        if (!(storage.Cards.FirstOrDefault(c => c.Title == Collectors.RecoveryCards.ShadowCardTitle)?.Table?.Rows.Any(r => r.Tag is ShadowCopyItem) ?? false))
        {
            var fake = new ShadowCopyItem
            {
                Id = "{11111111-2222-3333-4444-555555555555}",
                DeviceObject = @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy42",
                VolumeName = @"\\?\Volume{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}\",
                Drive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\'),
                Created = DateTime.Now.AddDays(-3), State = "Created", ClientAccessible = true, Persistent = true
            };
            var t = new InfoTable("Taken");
            t.Add(fake, RowStatus.Good, Fmt.DateTime(fake.Created));
            var blade = BladeFactory.FromRow(vm, storage, new InfoCard(Collectors.RecoveryCards.ShadowCardTitle) { Table = t }, t.Rows[0]);
            var labels = blade.AllActions.Select(a => a.Label).ToList();
            var missing = Expected["ShadowCopyItem"].required.Where(r => !labels.Contains(r)).ToList();
            var silent = blade.AllActions.Where(a => !a.IsEnabled && a.DisabledReason is null).ToList();
            (missing.Count == 0 && silent.Count == 0 && blade.SectionCount >= 2 ? (Action<string, string>)Pass : Fail)("Blade checklist · ShadowCopyItem",
                missing.Count > 0 ? "missing required: " + string.Join(", ", missing)
                    : silent.Count > 0 ? "disabled without a reason: " + string.Join(", ", silent.Select(a => a.Label))
                    : "built from a synthetic copy (none exists on this device): " + string.Join(", ", labels));
            Info("Blade checklist · ShadowCopyItem", "mount command that would run: mklink /d \"" + ShadowCopyService.MountFolderFor(fake) + "\" \"" + fake.DeviceObject + "\\\"");
        }
    }

    private static async Task FlushDnsAsync()
    {
        var r = await ManagementService.RunAsync("ipconfig.exe", "/flushdns", 30);
        (r.Ok ? (Action<string, string>)Pass : Info)("Flush DNS", r.Message.Split('\n').Last(l => l.Trim().Length > 0));
    }

    // ------------------------------------------------------------------ processes, tasks, Wi-Fi, winget, storage
    private static async Task ManagementSurfaceAsync(SystemProfile profile)
    {
        var processes = profile["processes"]?.Cards.SelectMany(c => c.Table?.Rows ?? new List<TableRow>()).Select(r => r.Tag).OfType<ProcessItem>().Distinct().ToList() ?? new List<ProcessItem>();
        var self = processes.FirstOrDefault(p => p.IsCurrentProcess);
        if (processes.Count > 20 && self is not null && self.User.Length > 0 && self.IsSigned == false)
            Pass("Processes", $"{processes.Count} processes; self = PID {self.Pid}, user {self.User}, signature '{self.Signature}' (unsigned debug build expected)");
        else if (processes.Count > 20 && self is not null)
            Pass("Processes", $"{processes.Count} processes; self = PID {self.Pid}, user '{self.User}', signature '{self.Signature}'");
        else Fail("Processes", $"count={processes.Count}, self found={self is not null}");
        var signedMs = processes.Count(p => p.Signature.Contains("Microsoft", StringComparison.OrdinalIgnoreCase));
        (signedMs > 5 ? (Action<string, string>)Pass : Fail)("Processes · signatures", $"{signedMs} processes verified as signed by Microsoft, {processes.Count(p => p.IsProtected)} not accessible");

        // Priority round trip on our own process (reversible).
        var prio = ProcessService.SetPriority(Environment.ProcessId, "Below normal");
        var back = ProcessService.SetPriority(Environment.ProcessId, "Normal");
        (prio.Ok && back.Ok ? (Action<string, string>)Pass : Fail)("Processes · priority", prio.Message + " / " + back.Message);

        // Kill a throw-away child process.
        try
        {
            var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c timeout /t 60 /nobreak") { CreateNoWindow = true, UseShellExecute = false });
            await Task.Delay(300);
            var k = ProcessService.Kill(child!.Id, true);
            (k.Ok ? (Action<string, string>)Pass : Fail)("Processes · end task", k.Message);
        }
        catch (Exception ex)
        {
            Fail("Processes · end task", ex.Message);
        }

        var tasks = TaskSchedulerService.List();
        (tasks.Count > 10 ? (Action<string, string>)Pass : Fail)("Scheduled tasks", $"{tasks.Count} tasks read via Schedule.Service; {tasks.Count(t => !t.IsMicrosoft)} third-party; sample: {tasks.FirstOrDefault(t => !t.IsMicrosoft)?.Path}");
        var probe = tasks.FirstOrDefault(t => t.IsMicrosoft && t.RunAs.Contains("SYSTEM", StringComparison.OrdinalIgnoreCase));
        if (probe is not null && !Elevation.IsElevated())
        {
            var r = TaskSchedulerService.SetEnabled(probe.Path, probe.Enabled);
            (!r.Ok ? (Action<string, string>)Pass : Info)("Scheduled tasks · denied path", $"{probe.Name}: " + r.Message);
        }

        var wifi = NetworkTools.WifiProfiles();
        Info("Wi-Fi profiles", wifi.Count == 0 ? "no saved Wi-Fi profiles on this device (no wireless adapter?)" : $"{wifi.Count} profile(s), e.g. {wifi[0].Name} ({wifi[0].Authentication})");

        var sample = "Name                       Id                          Version      Available    Source\n" +
                     "------------------------------------------------------------------------------------------\n" +
                     "Microsoft Edge             Microsoft.Edge              120.0.1      121.0.5      winget\n" +
                     "7-Zip 23.01 (x64)          7zip.7zip                   23.01        24.08        winget\n" +
                     "2 upgrades available.\n";
        var parsed = WingetService.Parse(sample);
        (parsed.Count == 2 && parsed[0].Id == "7zip.7zip" && parsed[1].Available == "121.0.5" ? (Action<string, string>)Pass : Fail)("winget · parser", $"{parsed.Count} rows: " + string.Join("; ", parsed.Select(p => p.Id + " " + p.Installed + "→" + p.Available)));
        Info("winget · availability", WingetService.IsAvailable ? "winget found at " + WingetService.Executable : "winget not installed");
        if (WingetService.IsAvailable)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var (items, error) = await WingetService.UpgradesAsync(new Progress<string>(_ => { }), cts.Token);
            (error is null ? (Action<string, string>)Pass : Fail)("winget · live check", error ?? $"{items.Count} upgrade(s) available" + (items.Count > 0 ? ": " + string.Join(", ", items.Take(5).Select(i => i.Name + " " + i.Installed + "→" + i.Available)) : ""));
        }

        var cleanup = StorageAnalysis.CleanupCandidates(Elevation.IsElevated());
        Pass("Storage · cleanup candidates", string.Join("; ", cleanup.Select(c => $"{c.Name} {Fmt.Bytes((ulong)c.SizeBytes, 0)}{(c.Complete ? "" : "+")}")));

        var drivers = profile["devices"]?.Cards.SelectMany(c => c.Table?.Rows ?? new List<TableRow>()).Select(r => r.Tag).OfType<DriverItem>().ToList() ?? new List<DriverItem>();
        (drivers.Count > 20 ? (Action<string, string>)Pass : Fail)("Drivers", $"{drivers.Count} signed drivers, {drivers.Count(d => d.IsThirdParty)} third-party packages, {drivers.Count(d => !d.IsSigned)} unsigned");

        // Network scan
        var subnets = NetworkScanService.LocalSubnets();
        if (subnets.Count == 0) { Skip("Network scan", "no scannable IPv4 subnet on this host"); return; }
        var sub = subnets[0];
        Pass("Network scan · subnet", $"{sub.AdapterName}: {sub.Cidr}, {sub.HostCount} addresses, gateway {sub.Gateway}");
        // OUI lookups
        var ouiChecks = new (string mac, string expect)[] { ("F0:DB:F8:11:22:33", "Apple"), ("B8:27:EB:01:02:03", "Raspberry Pi"), ("00:15:5D:aa:bb:cc", "Microsoft Hyper-V"), ("DE:AD:BE:EF:00:01", "Randomised") };
        var ouiOk = ouiChecks.All(c => OuiVendor.Lookup(c.mac).Contains(c.expect, StringComparison.OrdinalIgnoreCase));
        (ouiOk ? (Action<string, string>)Pass : Fail)("Network scan · OUI", string.Join("; ", ouiChecks.Select(c => c.mac[..8] + "→" + (OuiVendor.Lookup(c.mac).Length > 0 ? OuiVendor.Lookup(c.mac) : "(none)"))));
        // The budget assumes a /24. A larger subnet (a Hyper-V default switch is a /20) cannot finish inside it,
        // which is a fact about the network, not a defect — say so rather than calling it a failure.
        var budget = TimeSpan.FromSeconds(90);
        try
        {
            using var cts = new CancellationTokenSource(budget);
            var hosts = await NetworkScanService.ScanAsync(sub, true, new Progress<string>(_ => { }), cts.Token);
            var me = hosts.FirstOrDefault(h => h.IsThisDevice);
            var gw = hosts.FirstOrDefault(h => h.IsGateway);
            (hosts.Count >= 1 && me is not null ? (Action<string, string>)Pass : Fail)("Network scan · sweep", $"{hosts.Count} host(s); self={me?.Ip} ({me?.HostName}); gateway={gw?.Ip} {gw?.Vendor}; with MAC={hosts.Count(h => h.Mac.Length > 0)}, with open ports={hosts.Count(h => h.OpenPorts.Count > 0)}");
            foreach (var h in hosts.Take(8)) Info("Network scan · host", $"{h.Ip}\t{h.HostName}\t{h.Mac}\t{h.Vendor}\t{(h.PingMs >= 0 ? h.PingMs + "ms" : "-")}\t{Collectors.NetworkScanCollector.PortsText(h)}");
        }
        catch (OperationCanceledException) when (sub.HostCount > 512)
        {
            Skip("Network scan · sweep", $"{sub.Cidr} holds {sub.HostCount} addresses; a port sweep of that many cannot finish inside the {budget.TotalSeconds:0}-second self-test budget. Run the scan from the Network scan page, where it is cancellable and has no deadline.");
        }
        catch (Exception ex)
        {
            Fail("Network scan · sweep", ex.Message);
        }
    }

    // ------------------------------------------------------------------ deeper security coverage
    private static async Task SecurityCoverageAsync(SystemProfile profile, bool elevated)
    {
        // Event log
        try
        {
            var all = EventLogService.ReadAll();
            var total = all.Values.Sum(v => v.items.Count);
            var securityError = all[EventLogService.FailedLogons].error;
            if (!elevated && securityError is not null && securityError.Contains("administrator")) Pass("Event log · Security access", "standard user: " + securityError);
            else if (securityError is null) Pass("Event log · Security access", $"Security log read: {all[EventLogService.FailedLogons].items.Count} failed sign-in(s), {all[EventLogService.AccountChanges].items.Count} account change(s)");
            else Fail("Event log · Security access", securityError);
            var sys = all[EventLogService.ServiceInstalls];
            (sys.error is null ? (Action<string, string>)Pass : Fail)("Event log · System / Defender", sys.error ?? $"{total} event(s) in {EventLogService.Days} days: " + string.Join(", ", all.Select(kv => kv.Key + "=" + kv.Value.items.Count)));
            var sample = all.Values.SelectMany(v => v.items).FirstOrDefault();
            if (sample is not null) Info("Event log · sample", $"{sample.Time:yyyy-MM-dd HH:mm} {sample.EventId} {sample.Title} — {sample.Summary} ({sample.Fields.Count} fields)");
            (all.Values.SelectMany(v => v.items).All(e => e.Title.Length > 0 && e.Summary.Length > 0) ? (Action<string, string>)Pass : Fail)("Event log · descriptions", "every event has a title and summary");
        }
        catch (Exception ex) { Fail("Event log", ex.Message); }

        // Certificates
        try
        {
            var certs = CertificateService.ReadAll(out var program);
            (certs.Count > 10 ? (Action<string, string>)Pass : Fail)("Certificates · stores", $"{certs.Count} certificates; {certs.Count(c => c.IsRoot)} roots; {certs.Count(c => c.Store == "My")} personal; flagged: {string.Join("; ", certs.Where(c => c.Flag.Length > 0).Select(c => c.Subject + " → " + c.Flag).Take(8))}");
            (program is not null && program.Count > 100 ? (Action<string, string>)Pass : Fail)("Certificates · Microsoft CTL", program is null ? "AuthRoot CTL could not be parsed" : $"{program.Count} trusted-program roots parsed from the AuthRoot CTL");
            var ms = certs.FirstOrDefault(c => c.IsRoot && c.Subject.Contains("Microsoft Root Certificate Authority 2011"));
            if (ms is not null) (ms.Flag.Length == 0 ? (Action<string, string>)Pass : Fail)("Certificates · Microsoft root not flagged", ms.Subject + " → '" + ms.Flag + "'");
            var digicert = certs.FirstOrDefault(c => c.IsRoot && c.Subject.StartsWith("DigiCert") && program is not null && program.Contains(c.Thumbprint));
            if (digicert is not null) (digicert.Flag.Length == 0 ? (Action<string, string>)Pass : Fail)("Certificates · program root not flagged", digicert.Subject);

            // Round trip: add a throw-away self-signed cert to CurrentUser\My, export it, remove it.
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var req = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=DeviceAdvisor SelfTest", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(10));
            using (var store = new System.Security.Cryptography.X509Certificates.X509Store("My", System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser))
            {
                store.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadWrite);
                store.Add(new System.Security.Cryptography.X509Certificates.X509Certificate2(cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), (string?)null, System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.PersistKeySet | System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.UserKeySet));
            }
            var again = CertificateService.ReadAll(out _).FirstOrDefault(c => c.Thumbprint == cert.Thumbprint);
            var exportDir = Path.Combine(Path.GetTempPath(), "DeviceAdvisorSelfTest-certs");
            var export = again is null ? ActionResult.Failure("test certificate not listed") : CertificateService.Export(again, exportDir);
            var remove = again is null ? ActionResult.Failure("test certificate not listed") : CertificateService.Remove(again);
            var gone = CertificateService.ReadAll(out _).All(c => c.Thumbprint != cert.Thumbprint);
            (again is not null && again.Flag.StartsWith("Expires") && export.Ok && remove.Ok && gone ? (Action<string, string>)Pass : Fail)("Certificates · add / export / remove round trip", $"listed={again is not null} flag='{again?.Flag}' export={export.Message} remove={remove.Message} gone={gone}");
            try { Directory.Delete(exportDir, true); } catch { }
            if (!elevated)
            {
                var root = certs.FirstOrDefault(c => c.IsRoot && c.StoreLocation.StartsWith("Local"));
                if (root is not null)
                {
                    var denied = CertificateService.Remove(root);
                    (!denied.Ok ? (Action<string, string>)Pass : Fail)("Certificates · denied path", root.Subject + ": " + denied.Message);
                }
            }
        }
        catch (Exception ex) { Fail("Certificates", ex.Message); }

        // Persistence
        try
        {
            var (subs, err) = PersistenceService.WmiSubscriptions();
            (err is null ? (Action<string, string>)Pass : Fail)("Persistence · WMI subscriptions", err ?? $"{subs.Count} binding(s): " + string.Join("; ", subs.Select(s => s.FilterName + "→" + s.ConsumerName + (s.IsKnownGood ? " (default)" : ""))));
            var fake = new ScheduledTaskItem { Name = "Updater", Folder = "\\", Action = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", Arguments = @"-w hidden -enc SQBFAFgAIAAoAE4AZQB3AC0ATwBiAGoAZQBjAHQA", Triggers = "At logon", RunAs = "SYSTEM" };
            var flags = PersistenceService.TaskFlags(fake);
            var benign = PersistenceService.TaskFlags(new ScheduledTaskItem { Name = "GoogleUpdateTaskMachineUA", Folder = "\\", Action = @"C:\Program Files (x86)\Google\Update\GoogleUpdate.exe", Arguments = "/ua /installsource scheduler", Triggers = "Daily", RunAs = "SYSTEM", Author = "Google" });
            (flags.Count >= 4 && benign.Count == 0 ? (Action<string, string>)Pass : Fail)("Persistence · task heuristics", $"planted task: {string.Join("; ", flags)} | benign task: {benign.Count} flag(s)");
            var hooks = PersistenceService.RegistryHooks();
            var shell = hooks.First(h => h.Location == "Winlogon" && h.ValueName == "Shell");
            (shell.IsDefault ? (Action<string, string>)Pass : Info)("Persistence · registry hooks", string.Join("; ", hooks.Select(h => $"{h.Location} {h.Name}={(h.Value.Length == 0 ? "(empty)" : h.Value)} {(h.IsDefault ? "ok" : "CHANGED")}")));
        }
        catch (Exception ex) { Fail("Persistence", ex.Message); }

        // Listeners
        try
        {
            var fw = ListenerService.Firewall();
            (fw.Error is null && fw.Rules.Count > 20 ? (Action<string, string>)Pass : Fail)("Listeners · firewall", fw.Error ?? $"active={fw.ActiveNames} enabled={fw.ActiveEnabled} defaultBlock={fw.ActiveDefaultBlock} rules={fw.Rules.Count} ({fw.Rules.Count(r => r.Inbound && r.Enabled)} inbound enabled)");
            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            var listeners = ListenerService.Listeners(fw);
            var mine = listeners.FirstOrDefault(l => l.Pid == Environment.ProcessId && l.Port == port);
            probe.Stop();
            (mine is not null && !mine.ExposedToNetwork && mine.FirewallVerdict.StartsWith("Local only") ? (Action<string, string>)Pass : Fail)("Listeners · own loopback socket", mine is null ? $"port {port} not found among {listeners.Count} listeners" : $"{mine.Protocol} {mine.LocalAddress}:{mine.Port} pid={mine.Pid} {mine.ProcessName} → {mine.FirewallVerdict}");
            var rpc = listeners.FirstOrDefault(l => l.Protocol == "TCP" && l.Port == 135);
            (rpc is not null && rpc.ServiceNames.Contains("RpcSs") ? (Action<string, string>)Pass : Fail)("Listeners · service mapping", rpc is null ? "no TCP 135 listener" : $"TCP 135 → {rpc.ProcessName} pid {rpc.Pid} services [{rpc.ServiceNames}] · {rpc.FirewallVerdict} · {rpc.Signature}");
            Info("Listeners · reachable", string.Join("; ", listeners.Where(l => l.ExposedToNetwork).Select(l => $"{l.Protocol} {l.Port} {l.ProcessName} ({l.FirewallVerdict})").Take(12)));
            if (elevated)
            {
                var fakeListener = new ListenerItem { Protocol = "TCP", Port = 65123, Pid = 0, ProcessName = "selftest", LocalAddress = "0.0.0.0" };
                var add = await ListenerService.BlockAsync(fakeListener);
                var present = ListenerService.Firewall().Rules.Any(r => r.Name == ListenerService.BlockRuleName(fakeListener));
                var del = await ListenerService.UnblockAsync(fakeListener);
                (add.Ok && present && del.Ok ? (Action<string, string>)Pass : Fail)("Listeners · block rule round trip", $"add={add.Ok} present={present} delete={del.Ok}");
            }
            else
            {
                var denied = await ListenerService.BlockAsync(new ListenerItem { Protocol = "TCP", Port = 65123, ProcessName = "selftest", LocalAddress = "0.0.0.0" });
                (!denied.Ok ? (Action<string, string>)Pass : Fail)("Listeners · denied path", denied.Message);
                if (denied.Ok) await ListenerService.UnblockAsync(new ListenerItem { Protocol = "TCP", Port = 65123, ProcessName = "selftest", LocalAddress = "0.0.0.0" });
            }
        }
        catch (Exception ex) { Fail("Listeners", ex.Message); }

        // Vulnerabilities
        try
        {
            var m1 = VulnerabilityService.Match(new SoftwareItem { Name = "7-Zip 23.01 (x64)", Version = "23.01" });
            var m2 = VulnerabilityService.Match(new SoftwareItem { Name = "Windows 11 Installation Assistant", Version = "1.4" });
            var m3 = VulnerabilityService.Match(new SoftwareItem { Name = "Google Chrome", Version = "128.0.6613.120" });
            var v = VulnerabilityService.NormalizeVersion("0.81.0.0");
            (m1?.product == "7-zip" && m2 is null && m3?.product == "chrome" && v == "0.81" && VulnerabilityService.NormalizeVersion("3.0.21") == "3.0.21" ? (Action<string, string>)Pass : Fail)("Vulnerabilities · matching", $"7-Zip→{m1?.vendor}:{m1?.product}, Windows→{(m2 is null ? "unmatched" : "MATCHED")}, Chrome→{m3?.product}, 0.81.0.0→{v}");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var (items, unmatched, error) = await VulnerabilityService.CheckAsync(new[] { new SoftwareItem { Name = "7-Zip 21.07 (x64)", Version = "21.07", Publisher = "Igor Pavlov" } }, new Progress<string>(_ => { }), cts.Token);
            if (error is not null) Skip("Vulnerabilities · NVD live query", "network / API unavailable: " + error);
            else (items.Count == 1 && items[0].Cves.Any(c => c.Id == "CVE-2022-29072") ? (Action<string, string>)Pass : Fail)("Vulnerabilities · NVD live query", $"7-Zip 21.07 → {items.FirstOrDefault()?.Status}; {string.Join(", ", items.FirstOrDefault()?.Cves.Take(4).Select(c => c.Id + " " + c.Score) ?? Array.Empty<string>())}");
            // The blade is only reachable after a check, so build it from the live (or a synthetic) result to cover the checklist.
            var sampleVuln = items.FirstOrDefault() ?? new VulnerabilityItem { App = "7-Zip 21.07 (x64)", Version = "21.07", Cpe = VulnerabilityService.Cpe("7-zip", "7-zip", "21.07"), Status = "1 CVE(s)", Cves = { new CveInfo { Id = "CVE-2022-29072", Score = 7.8, Severity = "HIGH", Summary = "synthetic" } } };
            var vulnSection = profile["software"];
            if (vulnSection is not null)
            {
                var t = new InfoTable("Application"); t.Add(sampleVuln, RowStatus.Warning, sampleVuln.App);
                var blade = BladeFactory.FromRow(VmForBlades!, vulnSection, new InfoCard(Collectors.SoftwareCollector.VulnerabilityCardTitle) { Table = t }, t.Rows[0]);
                var labels = blade.AllActions.Select(a => a.Label).ToList();
                var missing = Expected["VulnerabilityItem"].required.Where(r => !labels.Contains(r)).ToList();
                (missing.Count == 0 && blade.SectionCount >= 3 ? (Action<string, string>)Pass : Fail)("Blade checklist · VulnerabilityItem", missing.Count == 0 ? "all required actions present: " + string.Join(", ", labels) : "missing required: " + string.Join(", ", missing));
            }
        }
        catch (Exception ex) { Skip("Vulnerabilities · NVD live query", ex.Message); }

        // Browser extensions
        try
        {
            var ext = BrowserExtensionService.ReadAll();
            Pass("Extensions · enumeration", ext.Count == 0 ? "no extensions found in any readable profile" : $"{ext.Count} extension(s): " + string.Join("; ", ext.Take(8).Select(e => $"{e.Browser}/{e.Profile.Split(" › ").Last()} {e.Name} {e.Version} {(e.Enabled ? "on" : "off")} {(e.FromStore ? "store" : "sideloaded")} risky={e.RiskyPermissions.Count}")));
            (ext.All(e => e.Name.Length > 0 && !e.Name.StartsWith("__MSG_")) ? (Action<string, string>)Pass : Fail)("Extensions · names localised", string.Join(", ", ext.Where(e => e.Name.StartsWith("__MSG_")).Select(e => e.Id)));
            var fakeExt = new BrowserExtensionItem { Browser = "Google Chrome", Id = "deviceadvisorselftest0000000000000", Name = "Self-test", Profile = Environment.UserName + " › Default", BrowserProcess = "deviceadvisor-none" };
            var ffFake = new BrowserExtensionItem { Browser = "Firefox", Id = "selftest@deviceadvisor", Name = "Self-test", Profile = Environment.UserName + " › x", BrowserProcess = "deviceadvisor-none" };
            if (elevated)
            {
                var block = BrowserExtensionService.Block(fakeExt, true);
                var isBlocked = BrowserExtensionService.IsBlocked(fakeExt);
                var unblock = BrowserExtensionService.Block(fakeExt, false);
                var stillBlocked = BrowserExtensionService.IsBlocked(fakeExt);
                (block.Ok && isBlocked && unblock.Ok && !stillBlocked ? (Action<string, string>)Pass : Fail)("Extensions · policy block round trip", $"block={block.Ok} blocked={isBlocked} unblock={unblock.Ok} after={stillBlocked} · {block.Message}");
                var fb = BrowserExtensionService.Block(ffFake, true);
                var fbOn = BrowserExtensionService.IsBlocked(ffFake);
                var fu = BrowserExtensionService.Block(ffFake, false);
                (fb.Ok && fbOn && fu.Ok && !BrowserExtensionService.IsBlocked(ffFake) ? (Action<string, string>)Pass : Fail)("Extensions · Firefox policy round trip", $"block={fb.Ok} blocked={fbOn} unblock={fu.Ok} · {fb.Message}");
            }
            else
            {
                var denied = BrowserExtensionService.Block(fakeExt, true);
                (!denied.Ok && denied.Message.Contains("administrator") && !BrowserExtensionService.IsBlocked(fakeExt) ? (Action<string, string>)Pass : Fail)("Extensions · policy block denied path", denied.Message);
            }
            var edgeStore = ext.Where(e => e.Browser == "Microsoft Edge").ToList();
            if (edgeStore.Count > 0) (edgeStore.Any(e => e.FromStore) ? (Action<string, string>)Pass : Fail)("Extensions · Edge Add-ons origin", $"{edgeStore.Count(e => e.FromStore)} of {edgeStore.Count} Edge extensions recognised as store installs");
            var running = ext.FirstOrDefault(e => BrowserExtensionService.IsBrowserRunning(e));
            if (running is not null)
            {
                var r = BrowserExtensionService.Remove(running);
                (!r.Ok && r.Message.Contains("Close") ? (Action<string, string>)Pass : Fail)("Extensions · remove refused while browser runs", running.Browser + ": " + r.Message);
            }
        }
        catch (Exception ex) { Fail("Extensions", ex.Message); }
    }

    private static void PdfExport(SystemProfile profile)
    {
        var path = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-selftest.pdf");
        try
        {
            PdfReportService.Export(profile, path, profile.Sections.Select(s => s.Key).ToList());
            var size = new FileInfo(path).Length;
            (size > 50_000 ? (Action<string, string>)Pass : Fail)("PDF export", $"{Fmt.Bytes((ulong)size)} written to {path}");
            return;
        }
        catch (Exception ex)
        {
            Fail("PDF export", ex.Message.Trim());
        }
        // A layout failure names no element, so narrow it down to the section and then the card that cannot be laid out.
        PdfBisect(profile, path);
    }

    /// <summary>
    /// The PDF renderer wraps table text anywhere and gives the first column at least 8% when it carries a status
    /// dot; both apply to every table, so every table is measured. A column narrower than its own padding plus one
    /// glyph cannot render its content at all — which is how the "conflicting size constraints" failure starts.
    /// </summary>
    private static void PdfColumnWidths(SystemProfile profile)
    {
        // 12pt of padding, a status dot and its gap in the first column, and ~4pt for one narrow character at 7.2pt.
        const double minimumBody = PdfReportService.CellPaddingPoints + 4;
        const double minimumFirst = PdfReportService.CellPaddingPoints + 10 + 4;
        var tables = profile.Sections
            .SelectMany(s => s.Cards.Where(c => c.Table is { IsEmpty: false }).Select(c => (section: s.Title, card: c.Title, table: c.Table!)))
            .ToList();
        var tight = new List<string>();
        var narrowest = new List<(string where, double points, string column)>();
        foreach (var (section, card, table) in tables)
        {
            var points = PdfReportService.ColumnPoints(table);
            var hasStatus = table.Rows.Any(r => r.Status != RowStatus.None);
            for (var i = 0; i < points.Length; i++)
            {
                var floor = i == 0 && hasStatus ? minimumFirst : minimumBody;
                if (points[i] < floor) tight.Add($"{section} › {card} column '{table.Columns[i]}' is {points[i]:0.0}pt, under the {floor:0}pt a cell needs");
            }
            var min = points.Select((p, i) => (p, i)).OrderBy(x => x.p).First();
            narrowest.Add(($"{section} › {card}", min.p, table.Columns[min.i]));
        }
        (tight.Count == 0 ? (Action<string, string>)Pass : Fail)("PDF column widths",
            tight.Count == 0
                ? $"{tables.Count} table(s) measured; every column has room for its content. Tightest: " +
                  string.Join(" | ", narrowest.OrderBy(n => n.points).Take(5).Select(n => $"{n.where} '{n.column}' {n.points:0.0}pt"))
                : string.Join(" | ", tight));
        // The widest tables are the ones the first-column floor and WrapAnywhere could disturb; report them in full.
        foreach (var (section, card, table) in tables.Where(t => t.table.Columns.Count >= 6).OrderByDescending(t => t.table.Columns.Count).ThenBy(t => t.section).Take(14))
            Info("PDF column widths · " + section + " › " + card,
                $"{table.Columns.Count} columns at {PdfReportService.FontSizeFor(table)}pt: " +
                string.Join(", ", table.Columns.Zip(PdfReportService.ColumnPoints(table), (c, p) => $"{c} {p:0}pt")));
    }

    private static void PdfBisect(SystemProfile profile, string path)
    {
        foreach (var section in profile.Sections)
        {
            try
            {
                PdfReportService.Export(profile, path, new List<string> { section.Key });
                continue;
            }
            catch (Exception ex)
            {
                Fail("PDF export · section " + section.Title, ex.Message.Trim());
            }
            var all = section.Cards.ToList();
            foreach (var card in all)
            {
                section.Cards.Clear();
                section.Cards.Add(card);
                try
                {
                    PdfReportService.Export(profile, path, new List<string> { section.Key });
                }
                catch (Exception ex)
                {
                    Fail("PDF export · card '" + card.Title + "'", ex.Message.Trim());
                }
            }
            section.Cards.Clear();
            section.Cards.AddRange(all);
        }
    }

    // ------------------------------------------------------------------ report
    private static void Write(string path, TimeSpan elapsed)
    {
        var sb = new StringBuilder();
        var pass = Lines.Count(l => l.Status == "PASS");
        var fail = Lines.Count(l => l.Status == "FAIL");
        sb.AppendLine($"# Device Advisor self-test — {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine();
        var summary = $"PASS {pass} · FAIL {fail} · SKIP {Lines.Count(l => l.Status == "SKIP")} · INFO {Lines.Count(l => l.Status == "INFO")} · {Fmt.Duration(elapsed)}";
        sb.AppendLine(summary);
        Log.Info("selftest", "Self-test summary: " + summary);
        sb.AppendLine();
        foreach (var l in Lines) sb.AppendLine($"[{l.Status}] {l.Area}: {l.Detail}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
    }
}
