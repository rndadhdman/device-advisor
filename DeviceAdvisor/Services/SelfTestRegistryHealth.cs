using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.AccessControl;
using System.Security.Principal;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.ViewModels;
using DeviceAdvisor.ViewModels.Apps;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DeviceAdvisor.Services;

/// <summary>
/// Registry Health (§3.6 verification). Every fix here runs on keys the test seeds under
/// HKCU\Software\DeviceAdvisor-SelfTest\&lt;random&gt; and removes afterwards, and the fixer is told to refuse anything
/// outside that key. The real registry is only ever scanned, never changed.
/// </summary>
public static partial class SelfTest
{
    private const string RegistryTestParent = @"Software\DeviceAdvisor-SelfTest";

    private static async Task RegistryHealthAsync(MainViewModel vm, bool elevated)
    {
        Step("registry health: path parser");
        RegistryParserGuards();
        Step("registry health: seeded round trip");
        await RegistrySeededRoundTripAsync(vm);
        Step("registry health: value backups");
        await RegistryValueRestoreAsync();
        Step("registry health: cli");
        await RegistryCliAsync();
        Step("registry health: live scan");
        RegistryLiveScan();
        Step("registry health: elevation");
        await RegistryElevationAsync(vm, elevated);
        Step("registry health: done");
    }

    // ================================================================== the path parser, on synthetic strings
    private static void RegistryParserGuards()
    {
        const string area = "Registry Health · parser";
        try
        {
            var exists = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                @"C:\Program Files\Present\app.exe", @"C:\Program Files\Present\x.dll", @"C:\Windows\System32\rundll32.exe",
                @"C:\Windows\System32\present.exe", @"C:\Windows\SysWOW64\only32.dll", @"C:\Windows\System32\shell32.dll",
                @"C:\Program Files (x86)\Only86\app.exe", @"C:\Program Files"
            };
            var denied = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Users\Other\AppData\Local\Secret\app.exe" };
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SystemRoot"] = @"C:\Windows", ["windir"] = @"C:\Windows", ["ProgramFiles"] = @"C:\Program Files", ["ProgramW6432"] = @"C:\Program Files",
                ["ProgramFiles(x86)"] = @"C:\Program Files (x86)", ["APPDATA"] = @"C:\Users\u\AppData\Roaming"
            };
            PathProbe Probe(string p) => denied.Contains(p) ? PathProbe.Unsure : exists.Contains(p) ? PathProbe.Exists : PathProbe.Missing;
            DriveProbe Drive(char c) => c switch { 'C' => DriveProbe.Fixed, 'E' => DriveProbe.Removable, 'N' => DriveProbe.Network, _ => DriveProbe.NotPresent };
            TargetContext Ctx(bool command, bool machine = false, bool wow = false) => new()
            {
                IsCommand = command, MachineWide = machine, Wow64 = wow, Probe = Probe, Drive = Drive, Environment = env, WindowsFolder = @"C:\Windows"
            };

            var cases = new (string Guard, string Raw, TargetContext Ctx, TargetState State, string? Path, string? Reason)[]
            {
                ("env expansion", @"%ProgramFiles%\Gone\app.exe", Ctx(false), TargetState.Missing, @"C:\Program Files\Gone\app.exe", null),
                ("env expansion (present)", @"%ProgramFiles%\Present\app.exe", Ctx(false), TargetState.Present, @"C:\Program Files\Present\app.exe", null),
                ("quoted + arguments", "\"C:\\Program Files\\Gone App\\app.exe\" --flag \"%1\"", Ctx(true), TargetState.Missing, @"C:\Program Files\Gone App\app.exe", null),
                ("quoted + arguments (present)", "\"C:\\Program Files\\Present\\app.exe\" \"%1\"", Ctx(true), TargetState.Present, @"C:\Program Files\Present\app.exe", null),
                ("unquoted with spaces (present)", @"C:\Program Files\Present\app.exe /x %1", Ctx(true), TargetState.Present, @"C:\Program Files\Present\app.exe", null),
                ("unquoted with spaces (missing)", @"C:\Program Files\Gone App\app.exe -a", Ctx(true), TargetState.Missing, @"C:\Program Files\Gone App\app.exe", null),
                ("unquoted, end unclear", @"C:\Program Files\Some Tool\run this", Ctx(true), TargetState.Skipped, null, RegistryTargets.WhyAmbiguous),
                ("shell arguments are not variables", "\"C:\\Gone\\a.exe\" %1 %*", Ctx(true), TargetState.Missing, @"C:\Gone\a.exe", null),
                ("rundll32 checks the DLL", "C:\\Windows\\System32\\rundll32.exe \"C:\\Program Files\\Gone\\x.dll\",Entry", Ctx(true), TargetState.Missing, @"C:\Program Files\Gone\x.dll", null),
                ("rundll32 unquoted DLL with spaces", @"rundll32.exe C:\Program Files\Gone\x.dll,Entry arg", Ctx(true), TargetState.Missing, @"C:\Program Files\Gone\x.dll", null),
                ("rundll32 with a DLL that is there", "rundll32.exe \"C:\\Program Files\\Present\\x.dll\",Entry", Ctx(true), TargetState.Present, @"C:\Program Files\Present\x.dll", null),
                ("rundll32 with a bare DLL", @"rundll32.exe shell32.dll,Control_RunDLL", Ctx(true), TargetState.Skipped, null, RegistryTargets.WhyBareName),
                ("regsvr32 checks the DLL", "regsvr32.exe /s \"C:\\Gone\\y.dll\"", Ctx(true), TargetState.Missing, @"C:\Gone\y.dll", null),
                ("cmd.exe host", @"cmd.exe /c start C:\Gone\z.exe", Ctx(true), TargetState.Skipped, null, RegistryTargets.WhyHost),
                ("msiexec", @"MsiExec.exe /X{12345678-1234-1234-1234-123456789012}", Ctx(true), TargetState.Skipped, null, RegistryTargets.WhyInstaller),
                ("Sysnative → System32", @"C:\Windows\Sysnative\present.exe", Ctx(false), TargetState.Present, @"C:\Windows\System32\present.exe", null),
                ("System32 seen by 32-bit (SysWOW64)", @"C:\Windows\System32\only32.dll", Ctx(false, wow: true), TargetState.Present, @"C:\Windows\SysWOW64\only32.dll", null),
                ("%SystemRoot% entry that is missing", @"%SystemRoot%\System32\gone.dll", Ctx(false), TargetState.Skipped, null, RegistryTargets.WhyWindowsFolder),
                ("\\SystemRoot\\ native path", @"\SystemRoot\System32\drivers\gone.sys", Ctx(true, machine: true), TargetState.Skipped, null, RegistryTargets.WhyWindowsFolder),
                ("\\??\\ native prefix", @"\??\C:\Gone\driver.sys", Ctx(true, machine: true), TargetState.Missing, @"C:\Gone\driver.sys", null),
                ("WindowsApps (MSIX)", @"C:\Program Files\WindowsApps\Pkg_1.0_x64__abc\app.exe", Ctx(false), TargetState.Skipped, null, RegistryTargets.WhyPackaged),
                ("AppX virtualised folder", @"C:\Users\u\AppData\Local\Packages\Pkg_abc\LocalCache\x.exe", Ctx(false), TargetState.Skipped, null, RegistryTargets.WhyPackaged),
                ("drive not connected", @"D:\Games\game.exe", Ctx(false), TargetState.DriveUnavailable, null, null),
                ("removable drive", @"E:\Portable\tool.exe", Ctx(false), TargetState.DriveUnavailable, null, null),
                ("network drive", @"N:\Apps\x.exe", Ctx(false), TargetState.DriveUnavailable, null, null),
                ("UNC path", @"\\server\share\x.exe", Ctx(false), TargetState.DriveUnavailable, null, RegistryTargets.WhyNetwork),
                ("per-user variable, machine-wide", @"%APPDATA%\Gone\x.exe", Ctx(false, machine: true), TargetState.Skipped, null, RegistryTargets.WhyUserVariable),
                ("per-user variable, current user", @"%APPDATA%\Gone\x.exe", Ctx(false), TargetState.Missing, @"C:\Users\u\AppData\Roaming\Gone\x.exe", null),
                ("unset variable", @"%DA_SELFTEST_UNSET%\x.exe", Ctx(false), TargetState.Skipped, null, null),
                ("access denied", @"C:\Users\Other\AppData\Local\Secret\app.exe", Ctx(false), TargetState.Skipped, null, RegistryTargets.WhyAccess),
                ("URL", @"https://example.com/help", Ctx(true), TargetState.NotAPath, null, null),
                ("protocol", @"ms-settings:display", Ctx(true), TargetState.NotAPath, null, null),
                ("CLSID", @"{645FF040-5081-101B-9F08-00AA002F954E}", Ctx(false), TargetState.NotAPath, null, null),
                ("bare program name", @"notepad.exe %1", Ctx(true), TargetState.Skipped, null, RegistryTargets.WhyBareName),
                ("icon index", @"C:\Gone\app.exe,0", Ctx(false), TargetState.Missing, @"C:\Gone\app.exe", null),
                ("indirect string", @"@C:\Program Files\Gone\res.dll,-101", Ctx(false), TargetState.Missing, @"C:\Program Files\Gone\res.dll", null),
                ("indirect string in Windows", @"@%SystemRoot%\system32\shell32.dll,-21787", Ctx(false), TargetState.Present, @"C:\Windows\system32\shell32.dll", null),
                ("%ProgramFiles% from a 32-bit installer", @"%ProgramFiles%\Only86\app.exe", Ctx(false, wow: true), TargetState.Present, @"C:\Program Files (x86)\Only86\app.exe", null),
                ("relative path", @"bin\app.exe", Ctx(false), TargetState.Skipped, null, RegistryTargets.WhyRelative)
            };

            var wrong = new List<string>();
            foreach (var c in cases)
            {
                var r = RegistryTargets.Check(c.Raw, c.Ctx);
                var ok = r.State == c.State
                         && (c.Path is null || string.Equals(r.Path, c.Path, StringComparison.OrdinalIgnoreCase))
                         && (c.Reason is null || r.Reason.StartsWith(c.Reason, StringComparison.Ordinal));
                if (!ok) wrong.Add($"{c.Guard}: \"{c.Raw}\" gave {r.State} \"{r.Path}\" ({r.Reason}), expected {c.State}" + (c.Path is null ? "" : $" \"{c.Path}\"") + (c.Reason is null ? "" : $" ({c.Reason})"));
            }
            if (wrong.Count == 0)
                Pass(area, $"all {cases.Length} guard cases: env expansion, quoted and unquoted commands, rundll32/regsvr32/cmd/msiexec hosts, Sysnative and SysWOW64, %SystemRoot%, \\??\\ and \\SystemRoot\\, WindowsApps and AppX, missing/removable/network drives and UNC, per-user and unset variables, access denied, URLs, bare names, icon indexes, indirect strings, relative paths");
            else
                foreach (var w in wrong) Fail(area, w);

            // Not a single synthetic case that a guard covers may come out as Missing.
            var unsafeMissing = cases.Where(c => c.State != TargetState.Missing && RegistryTargets.Check(c.Raw, c.Ctx).State == TargetState.Missing).ToList();
            if (unsafeMissing.Count == 0) Pass(area + " · no false positives", $"{cases.Count(c => c.State != TargetState.Missing)} guarded strings, none judged missing");
            else Fail(area + " · no false positives", "judged missing: " + string.Join("; ", unsafeMissing.Select(c => c.Guard)));
        }
        catch (Exception ex)
        {
            Fail(area, ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ================================================================== seeded: found, backed up, removed, restored byte for byte
    private static async Task RegistrySeededRoundTripAsync(MainViewModel vm)
    {
        const string area = "Registry Health · seeded";
        var id = Guid.NewGuid().ToString("N")[..8];
        var root = RegistryTestParent + @"\" + id;
        var gone = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-reghealth-" + id, "gone"); // never created
        var dir = TempDir("reghealth");
        var present = Path.Combine(dir, "present.exe");
        var runs = new List<string>();
        var hkcu = Registry.CurrentUser;
        try
        {
            File.WriteAllText(present, "Device Advisor self-test placeholder; never run.");
            var free = FreeDriveLetter();

            void Set(string sub, string name, object value, RegistryValueKind kind = RegistryValueKind.String)
            {
                using var k = hkcu.CreateSubKey(root + "\\" + sub, true);
                k.SetValue(name, value, kind);
            }

            // ---- what must be found ----
            Set(@"Classes\DA.SelfTest.Dead\shell\open\command", "", $"\"{gone}\\dead.exe\" \"%1\"");
            Set(@"Classes\DA.SelfTest.Rundll\shell\open\command", "", $"rundll32.exe \"{gone}\\x.dll\",Entry");
            Set(@"App Paths\da-selftest-dead.exe", "", gone + @"\dead.exe");
            Set(@"App Paths\da-selftest-dead.exe", "Path", gone);
            using (hkcu.CreateSubKey(root + @"\App Paths\da-selftest-empty", true)) { }
            Set(@"Uninstall\DA-SelfTest-Dead", "DisplayName", "Device Advisor self-test (dead)");
            Set(@"Uninstall\DA-SelfTest-Dead", "Publisher", "Device Advisor self-test");
            Set(@"Uninstall\DA-SelfTest-Dead", "UninstallString", $"\"{gone}\\unins000.exe\"");
            Set(@"Uninstall\DA-SelfTest-Dead", "InstallLocation", gone);
            Set("SharedDLLs", gone + @"\orphan.dll", 1, RegistryValueKind.DWord);
            Set("Run", "DA-SelfTest-Dead", $"\"{gone}\\tray.exe\" /min");
            Set("Run", "DA-SelfTest-Changed", $"\"{gone}\\changed.exe\"");
            Set("MuiCache", gone + @"\dead.exe.FriendlyAppName", "Dead app");
            Set("MuiCache", gone + @"\dead.exe.ApplicationCompany", "Nobody");
            Set("Fonts", "DA SelfTest Font (TrueType)", gone + @"\font.ttf");
            Set(@"AppEvents\DASelfTest\SomeEvent\.Current", "", gone + @"\ding.wav", RegistryValueKind.ExpandString);
            Set(@"IFEO\da-selftest.exe", "Debugger", $"\"{gone}\\evil.exe\"");
            Set(@"CLSID\{0DA5E1F0-5E1F-4E57-9E57-5E1F7E570000}", "", "Device Advisor self-test COM");
            Set(@"CLSID\{0DA5E1F0-5E1F-4E57-9E57-5E1F7E570000}\InprocServer32", "", gone + @"\com.dll");
            Set(@"Services\DASelfTestSvc", "ImagePath", $"\"{gone}\\svc.exe\"", RegistryValueKind.ExpandString);
            if (free is not null) Set(@"Classes\DA.SelfTest.Drive\shell\open\command", "", $"\"{free}:\\gone\\app.exe\"");
            Set(@"Classes\DA.SelfTest.Excluded\shell\open\command", "", $"\"{gone}\\excluded.exe\"");

            // ---- decoys that must not be found ----
            Set(@"Classes\DA.SelfTest.Live\shell\open\command", "", $"\"{present}\" \"%1\"");
            Set(@"Classes\DA.SelfTest.Bare\shell\open\command", "", "notepad.exe %1");
            Set(@"Classes\DA.SelfTest.Win\shell\open\command", "", @"%SystemRoot%\System32\da-selftest-gone.exe %1", RegistryValueKind.ExpandString);
            Set(@"Classes\DA.SelfTest.Pkg\shell\open\command", "", "\"C:\\Program Files\\WindowsApps\\DA.SelfTest_1.0_x64__abc\\app.exe\"");
            Set(@"Classes\DA.SelfTest.Delegate\shell\open\command", "", $"\"{gone}\\delegate.exe\"");
            Set(@"Classes\DA.SelfTest.Delegate\shell\open\command", "DelegateExecute", "{11111111-2222-3333-4444-555555555555}");
            // An MSI advertised verb and COM server: the program is not there until first use, and the Darwin descriptor brings it.
            Set(@"Classes\DA.SelfTest.Advertised\shell\open\command", "", $"\"{gone}\\advertised.exe\" \"%1\"");
            Set(@"Classes\DA.SelfTest.Advertised\shell\open\command", "command", new[] { "w_1^VX!!!!!!!!!MKKSkDA_SelfTest>]advertised" }, RegistryValueKind.MultiString);
            Set(@"CLSID\{0DA5E1F0-5E1F-4E57-9E57-5E1F7E570002}", "", "Device Advisor self-test advertised COM");
            Set(@"CLSID\{0DA5E1F0-5E1F-4E57-9E57-5E1F7E570002}\InprocServer32", "", gone + @"\advertised.dll");
            Set(@"CLSID\{0DA5E1F0-5E1F-4E57-9E57-5E1F7E570002}\InprocServer32", "InprocServer32", new[] { "w_1^VX!!!!!!!!!MKKSkDA_SelfTest>]advertised" }, RegistryValueKind.MultiString);
            Set(@"App Paths\da-selftest-live.exe", "", present);
            Set(@"Uninstall\DA-SelfTest-Live", "DisplayName", "Device Advisor self-test (live)");
            Set(@"Uninstall\DA-SelfTest-Live", "UninstallString", $"\"{gone}\\unins000.exe\"");
            Set(@"Uninstall\DA-SelfTest-Live", "InstallLocation", dir); // the folder is still there: not an orphan
            Set(@"Uninstall\DA-SelfTest-Msi", "DisplayName", "Device Advisor self-test (MSI)");
            Set(@"Uninstall\DA-SelfTest-Msi", "UninstallString", "MsiExec.exe /X{0DA5E1F0-5E1F-4E57-9E57-5E1F7E570001}");
            Set(@"Uninstall\DA-SelfTest-Msi", "WindowsInstaller", 1, RegistryValueKind.DWord);
            Set("SharedDLLs", present, 2, RegistryValueKind.DWord);
            Set("SharedDLLs32", @"C:\Windows\System32\da-selftest-gone32.dll", 1, RegistryValueKind.DWord);
            Set("Run", "DA-SelfTest-Live", $"\"{present}\"");
            Set("Fonts", "DA SelfTest Bare (TrueType)", "daselftest.ttf");

            var exclusion = @"HKCU\" + root + @"\Classes\DA.SelfTest.Excluded";
            var roots = RegistryHealthService.Roots.Seeded(root);
            var scan = RegistryHealthService.Scan(new RegistryHealthService.ScanOptions { Roots = roots, Exclusions = new[] { exclusion } }, null, CancellationToken.None);
            bool Has(RegistryCategory c, string name) => scan.Findings.Any(f => f.Category == c && f.Name.Contains(name, StringComparison.OrdinalIgnoreCase));

            var expected = new (RegistryCategory C, string Name)[]
            {
                (RegistryCategory.FileTypeHandler, "DA.SelfTest.Dead"), (RegistryCategory.FileTypeHandler, "DA.SelfTest.Rundll"),
                (RegistryCategory.AppPath, "da-selftest-dead.exe"), (RegistryCategory.EmptyKey, "da-selftest-empty"),
                (RegistryCategory.UninstallEntry, "(dead)"), (RegistryCategory.SharedDll, "orphan.dll"), (RegistryCategory.StartupEntry, "DA-SelfTest-Dead"),
                (RegistryCategory.MuiCache, "dead.exe"), (RegistryCategory.Font, "DA SelfTest Font"), (RegistryCategory.SoundEvent, "SomeEvent"),
                (RegistryCategory.IfeoDebugger, "da-selftest.exe"), (RegistryCategory.ComServer, "self-test COM"), (RegistryCategory.ServiceImage, "DASelfTestSvc")
            };
            var missed = expected.Where(e => !Has(e.C, e.Name)).ToList();
            if (missed.Count == 0)
                Pass(area + " · found", $"all {expected.Length} seeded dead entries found across {expected.Select(e => e.C).Distinct().Count()} categories (dead file-type handler, dead App Path, dead uninstall entry, orphan SharedDLL, and the rest)");
            else
                Fail(area + " · found", "not found: " + string.Join(", ", missed.Select(m => m.C + " " + m.Name)) + $"; found: {string.Join(", ", scan.Findings.Select(f => f.Category + " " + f.Name))}");

            var decoys = new (RegistryCategory C, string Name, string Why)[]
            {
                (RegistryCategory.FileTypeHandler, "DA.SelfTest.Live", "its program is there"), (RegistryCategory.FileTypeHandler, "DA.SelfTest.Bare", "bare name"),
                (RegistryCategory.FileTypeHandler, "DA.SelfTest.Win", "%SystemRoot%"), (RegistryCategory.FileTypeHandler, "DA.SelfTest.Pkg", "WindowsApps"),
                (RegistryCategory.FileTypeHandler, "DA.SelfTest.Delegate", "DelegateExecute"), (RegistryCategory.FileTypeHandler, "DA.SelfTest.Excluded", "excluded"),
                (RegistryCategory.AppPath, "da-selftest-live.exe", "its program is there"), (RegistryCategory.UninstallEntry, "(live)", "its folder is still there"),
                (RegistryCategory.UninstallEntry, "(MSI)", "Windows Installer owns it"), (RegistryCategory.SharedDll, "present.exe", "the file is there"),
                (RegistryCategory.SharedDll, "da-selftest-gone32.dll", "System32 in the 32-bit view"), (RegistryCategory.StartupEntry, "DA-SelfTest-Live", "its program is there"),
                (RegistryCategory.Font, "DA SelfTest Bare", "bare font name"),
                (RegistryCategory.FileTypeHandler, "DA.SelfTest.Advertised", "MSI advertised verb"),
                (RegistryCategory.ComServer, "advertised COM", "MSI advertised COM server")
            };
            var falsePositives = decoys.Where(d => Has(d.C, d.Name)).ToList();
            if (falsePositives.Count == 0)
                Pass(area + " · decoys", $"none of the {decoys.Length} live or guarded decoys was flagged: " + string.Join(", ", decoys.Select(d => d.Why).Distinct()));
            else
                Fail(area + " · decoys", "flagged: " + string.Join(", ", falsePositives.Select(d => d.Name + " (" + d.Why + ")")));
            if (scan.Excluded == 1) Pass(area + " · exclusions", "the excluded handler was hidden and counted (1)");
            else Fail(area + " · exclusions", $"{scan.Excluded} hidden by exclusions, expected 1");

            // Ticking: safe + missing ticked; drive-unavailable, expert and security never.
            var drive = scan.Findings.FirstOrDefault(f => f.Name.Contains("DA.SelfTest.Drive", StringComparison.Ordinal));
            var expertTicked = scan.Findings.Where(f => f.Safety == RegistrySafety.Expert && f.PreChecked).ToList();
            var ifeo = scan.Findings.FirstOrDefault(f => f.Category == RegistryCategory.IfeoDebugger);
            var tickOk = expertTicked.Count == 0 && ifeo is { PreChecked: false, IsFixable: false } &&
                         (free is null || drive is { TargetState: TargetState.DriveUnavailable, PreChecked: false });
            if (tickOk)
                Pass(area + " · ticking", (free is null ? "no free drive letter to test with; " : $"the handler on {free}: is listed as drive not available and unticked; ") +
                                          "expert entries unticked; the IFEO debugger is a security finding that cannot be fixed here");
            else
                Fail(area + " · ticking", $"drive finding: {drive?.TargetState.ToString() ?? "none"} (ticked {drive?.PreChecked}); expert ticked: {expertTicked.Count}; IFEO fixable: {ifeo?.IsFixable}");

            // ---- the page: rows, ticks and the finding blade ----
            if (vm.AppPage(RegistryHealthService.AppKey) is RegistryHealthPageViewModel page)
            {
                page.ShowScan(scan);
                var rows = page.ResultTabs.SelectMany(t => t.Table.Items).ToList();
                var ifeoRow = rows.FirstOrDefault(r => r.Tag is RegistryFinding { Category: RegistryCategory.IfeoDebugger });
                var ticked = rows.Count(r => r.IsChecked == true);
                var wantTicked = scan.Findings.Count(f => f.PreChecked);
                if (ifeoRow is { IsSelectable: false, DisabledReason: not null } && ticked == wantTicked && rows.Count == scan.Findings.Count)
                    Pass(area + " · page", $"{rows.Count} rows in {page.ResultTabs.Sum(t => t.Table.Rows.Count(r => r.IsGroup))} category groups, {ticked} ticked; the IFEO row cannot be ticked: {ifeoRow.DisabledReason}");
                else
                    Fail(area + " · page", $"{rows.Count} rows for {scan.Findings.Count} findings, {ticked} ticked (expected {wantTicked}); IFEO row selectable: {ifeoRow?.IsSelectable}");

                var exp = Expected["RegistryFinding"];
                var handlerRow = rows.First(r => r.Tag is RegistryFinding { Category: RegistryCategory.FileTypeHandler, TargetState: TargetState.Missing });
                var blade = BladeFactory.FromAppRow(vm, page, handlerRow);
                var labels = blade?.AllActions.Select(a => a.Label).ToList() ?? new List<string>();
                var missingActions = exp.required.Where(r => !labels.Contains(r)).ToList();
                var unexpected = labels.Where(l => !exp.required.Contains(l) && !Allowed(exp.optional, l)).ToList();
                var ifeoBlade = ifeoRow is null ? null : BladeFactory.FromAppRow(vm, page, ifeoRow);
                var ifeoLabels = ifeoBlade?.AllActions.Select(a => a.Label).ToList() ?? new List<string>();
                if (blade is not null && missingActions.Count == 0 && unexpected.Count == 0 && labels.Contains("Fix this entry") &&
                    ifeoLabels.Contains("Open the Persistence page") && !ifeoLabels.Contains("Fix this entry"))
                    Pass(area + " · blade", $"\"{blade.Title}\" → {string.Join(", ", labels)}; the IFEO blade → {string.Join(", ", ifeoLabels)}");
                else
                    Fail(area + " · blade", $"missing {string.Join(", ", missingActions)}; not in the checklist {string.Join(", ", unexpected)}; IFEO blade {string.Join(", ", ifeoLabels)}");
            }
            else
            {
                Fail(area + " · page", "the Registry Health page could not be created");
            }

            // ---- fix: the safe, ticked set, with one entry changed after the scan and one outside the test key ----
            var toFix = scan.Findings.Where(f => f.PreChecked).ToList();
            var changedFinding = toFix.First(f => f.Name == "DA-SelfTest-Changed");
            Set("Run", "DA-SelfTest-Changed", $"\"{gone}\\changed-again.exe\""); // the user changed it since the scan
            var outsider = new RegistryFinding
            {
                Category = RegistryCategory.AppPath, Safety = RegistrySafety.Safe, Hive = RegistryHive.CurrentUser,
                KeyPath = RegistryTestParent + "-not-the-test-key-" + id + @"\x.exe", Fix = RegistryFixKind.DeleteKey, TargetState = TargetState.Missing
            };
            var before = Snapshot(root);
            var outcome = await RegistryHealthService.FixAsync(toFix.Append(outsider).ToList(),
                new RegistryHealthService.FixOptions { RestorePointFirst = false, OnlyUnder = root }, null, CancellationToken.None);
            if (outcome.RunId is not null) runs.Add(outcome.RunId);
            var after = RegistryHealthService.Scan(new RegistryHealthService.ScanOptions { Roots = roots, Exclusions = new[] { exclusion } }, null, CancellationToken.None);
            var leftTicked = after.Findings.Where(f => f.PreChecked).Select(f => f.Name).ToList();
            // The changed entry shares the Run key with another fix, so it adds no export of its own.
            var keys = toFix.Where(f => f != changedFinding).Select(f => f.HiveShort + "\\" + f.BackupKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (outcome.Fixed == toFix.Count - 1 && outcome.Changed == 1 && outcome.Refused.Count == 1 && outcome.Failed == 0 &&
                leftTicked.SequenceEqual(new[] { "DA-SelfTest-Changed" }))
                Pass(area + " · fixed", $"{outcome.Fixed} entries removed; the one changed since the scan was left alone ({changedFinding.Outcome}); " +
                                        $"the one outside the test key was refused ({outsider.Outcome}); a rescan finds only the changed one");
            else
                Fail(area + " · fixed", $"{outcome.Summary} Still ticked after a rescan: {string.Join(", ", leftTicked)}; problems: {string.Join(" | ", outcome.Problems.Take(3))}");

            var exports = outcome.RunFolder is null ? Array.Empty<string>() : RegistryBackup.Exports(outcome.RunFolder);
            var run = outcome.RunId is null ? null : FileOps.ListRuns(RegistryHealthService.AppKey).FirstOrDefault(r => r.RunId == outcome.RunId);
            var exportText = string.Join("\n", exports.Select(File.ReadAllText));
            var backedUp = new[] { "DA.SelfTest.Dead", "da-selftest-dead.exe", "DA-SelfTest-Dead", "orphan.dll", "dead.exe.FriendlyAppName", "DA SelfTest Font", "SomeEvent" }
                .All(s => exportText.Contains(s, StringComparison.OrdinalIgnoreCase));
            // Deleted keys are whole-key .reg exports; values removed (or a sound cleared) inside a kept key are value backups.
            var wholeKeys = exports.Count(f => FileOps.RegistryExportKindOf(f) == RegistryExportKind.WholeKey);
            var wantWhole = toFix.Where(f => f != changedFinding && f.Fix == RegistryFixKind.DeleteKey).Select(f => f.BackupKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (run is not null && exports.Length == outcome.Exports && exports.Length == keys && backedUp && wholeKeys == wantWhole && exports.Count(e => FileOps.RegistryExportKindOf(e) == RegistryExportKind.Values) == exports.Length - wholeKeys && FileOps.ReadManifest(run.Folder) is not null)
                Pass(area + " · backup", $"{exports.Length} backups (one per key touched: {wholeKeys} whole-key .reg exports in deleted-keys\\, {exports.Length - wholeKeys} value backups in values\\, none of the Contents kind) holding every seeded entry, in Restore Center run {run.RunId}");
            else
                Fail(area + " · backup", $"run listed: {run is not null}; {exports.Length} exports, {outcome.Exports} reported, {keys} keys expected; whole-key exports {wholeKeys} of {wantWhole}; seeded entries in them: {backedUp}");

            if (run is not null)
            {
                var center = BladeFactory.RestoreCenter(vm);
                var restoreAction = center.AllActions.FirstOrDefault(a => a.Label == "Restore this run" && a.DisabledReason is null);
                if (restoreAction is not null) Pass(area + " · Restore Center", "the run is listed with a one-click \"Restore this run\" that imports its .reg exports");
                else Fail(area + " · Restore Center", "no enabled \"Restore this run\" for a registry-only run");
            }

            // ---- restore through the Restore Center (FileOps.RestoreRun), then compare every value byte for byte ----
            var restored = outcome.RunId is null ? ActionResult.Failure("no run")
                : await Task.Run(() => RegistryBackup.RestoreRun(RegistryHealthService.AppKey, outcome.RunId));
            var afterRestore = Snapshot(root);
            var diff = CompareSnapshots(before, afterRestore);
            if (restored.Ok && diff.Count == 0)
                Pass(area + " · restored", $"{restored.Message} Every key and value under the test key is back, byte for byte ({before.Values.Sum(v => v.Count)} values in {before.Count} keys compared by name, type and raw data)");
            else
                Fail(area + " · restored", restored.Message + " Differences: " + string.Join("; ", diff.Take(6)));

            // Key-level exports should re-export identically; value-level ones may list the values in a new order.
            if (outcome.RunFolder is not null)
            {
                var identical = 0;
                var reordered = new List<string>();
                var check = TempDir("reghealth-reexport");
                try
                {
                    foreach (var file in exports.Where(e => FileOps.RegistryExportKindOf(e) == RegistryExportKind.WholeKey))
                    {
                        var key = RegistryBackup.FirstKey(file);
                        if (key is null) continue;
                        var again = Path.Combine(check, Path.GetFileName(file));
                        await ManagementService.RunAsync("reg.exe", $"export \"{key}\" \"{again}\" /y /reg:64", 60);
                        if (File.Exists(again) && File.ReadAllBytes(again).AsSpan().SequenceEqual(File.ReadAllBytes(file))) identical++;
                        else reordered.Add(key[(key.LastIndexOf('\\') + 1)..]);
                    }
                }
                finally
                {
                    TryDeleteDir(check);
                }
                Info(area + " · re-export", $"{identical} of {wholeKeys} deleted keys re-export to the identical .reg file" +
                                            (reordered.Count > 0 ? "; the rest hold the same values in a new order (an import appends): " + string.Join(", ", reordered) : ""));
            }
        }
        catch (Exception ex)
        {
            Fail(area, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            CleanupRegistryTest(area, root, runs);
            TryDeleteDir(dir);
        }
    }

    // ================================================================== value-level backups: only what the fix touched comes back
    private static async Task RegistryValueRestoreAsync()
    {
        const string area = "Registry Health · value restore";
        var id = Guid.NewGuid().ToString("N")[..8];
        var root = RegistryTestParent + @"\" + id;
        var gone = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-regvalues-" + id, "gone"); // never created
        var runs = new List<string>();
        var hkcu = Registry.CurrentUser;
        var options = new RegistryHealthService.FixOptions { RestorePointFirst = false, OnlyUnder = root };
        RegistryFinding RunFinding(string name, string data) => new()
        {
            Category = RegistryCategory.StartupEntry, Safety = RegistrySafety.Safe, Hive = RegistryHive.CurrentUser, KeyPath = root + @"\Run",
            ValueNames = { name }, Fix = RegistryFixKind.DeleteValues, Name = name, Evidence = data, EvidenceValue = name,
            Target = gone, TargetState = TargetState.Missing, Why = "synthetic"
        };
        object? Value(string name)
        {
            using var k = hkcu.OpenSubKey(root + @"\Run");
            return k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        }
        ActionResult Restore(string? runId, bool replace) =>
            runId is null ? ActionResult.Failure("no run") : RegistryBackup.RestoreRun(RegistryHealthService.AppKey, runId, replace);
        try
        {
            var dataA = $"\"{gone}\\a.exe\" /tray";
            var dataC = $"\"{gone}\\c.exe\"";
            using (var k = hkcu.CreateSubKey(root + @"\Run", true))
            {
                k.SetValue("DA-A", dataA);
                k.SetValue("DA-B", $"\"{gone}\\b.exe\"");
                k.SetValue("DA-C", dataC);
            }

            // ---- the reviewer's case: fix A, remove B by hand later, restore: A comes back and B stays gone ----
            var fixA = await RegistryHealthService.FixAsync(new[] { RunFinding("DA-A", dataA) }, options, null, CancellationToken.None);
            if (fixA.RunId is not null) runs.Add(fixA.RunId);
            var kinds = fixA.RunFolder is null ? new List<RegistryExportKind>() : FileOps.RegistryExports(fixA.RunFolder).Select(FileOps.RegistryExportKindOf).ToList();
            using (var k = hkcu.OpenSubKey(root + @"\Run", true)) k?.DeleteValue("DA-B", false);
            var back = await Task.Run(() => Restore(fixA.RunId, false));
            if (fixA.Fixed == 1 && kinds.SequenceEqual(new[] { RegistryExportKind.Values }) && back.Ok && Value("DA-A") as string == dataA && Value("DA-B") is null)
                Pass(area, "one Run value fixed and backed up as a value backup (not the whole key); B was then removed by hand; the restore put A back exactly and B stayed gone: " + back.Message);
            else
                Fail(area, $"fixed {fixA.Fixed}; backups {string.Join(", ", kinds)}; A now {Value("DA-A") ?? "absent"}; B now {Value("DA-B") ?? "absent"}; {back.Message}");

            // ---- a value changed after the fix is kept without "replace" and put back with it ----
            var fixC = await RegistryHealthService.FixAsync(new[] { RunFinding("DA-C", dataC) }, options, null, CancellationToken.None);
            if (fixC.RunId is not null) runs.Add(fixC.RunId);
            using (var k = hkcu.OpenSubKey(root + @"\Run", true)) k?.SetValue("DA-C", "set by the user after the fix");
            var keep = await Task.Run(() => Restore(fixC.RunId, false));
            var kept = Value("DA-C") as string == "set by the user after the fix" && keep.Message.Contains("changed after the fix", StringComparison.Ordinal);
            var replace = await Task.Run(() => Restore(fixC.RunId, true));
            var replaced = Value("DA-C") as string == dataC;
            if (fixC.Fixed == 1 && kept && replaced && replace.Ok)
                Pass(area + " · changed since", "a value changed after the fix was left alone, and the message says so (" + keep.Message.Replace("\n", " ") + "); with replace it came back exactly");
            else
                Fail(area + " · changed since", $"fixed {fixC.Fixed}; kept without replace: {kept} ({keep.Message}); put back with replace: {replaced} ({replace.Message})");

            // ---- every value type round-trips byte for byte through the shared rail ----
            var kindsKey = root + @"\Kinds";
            using (var k = hkcu.CreateSubKey(kindsKey, true))
            {
                k.SetValue("sz", "plain text");
                k.SetValue("expand", @"%SystemRoot%\System32\x.dll", RegistryValueKind.ExpandString);
                k.SetValue("multi", new[] { "one", "", "three" }, RegistryValueKind.MultiString);
                k.SetValue("dword", unchecked((int)0xDEADBEEF), RegistryValueKind.DWord);
                k.SetValue("qword", 0x0123456789ABCDEFL, RegistryValueKind.QWord);
                k.SetValue("binary", new byte[] { 0, 1, 2, 254, 255 }, RegistryValueKind.Binary);
                k.SetValue("none", new byte[] { 9, 8, 7 }, RegistryValueKind.None);
                k.SetValue("", "the default value");
            }
            // An unknown type and a string without its terminating null can only be written raw.
            RegistryValueBackup.Write(RegistryHive.CurrentUser, kindsKey, "unknown", new RegistryValueBackup.ValueState { Present = true, Kind = 0x99, Data = Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5 }) });
            RegistryValueBackup.Write(RegistryHive.CurrentUser, kindsKey, "sz-unterminated", new RegistryValueBackup.ValueState { Present = true, Kind = 1, Data = Convert.ToBase64String(Encoding.Unicode.GetBytes("abc")) });
            var names = new[] { "sz", "expand", "multi", "dword", "qword", "binary", "none", "", "unknown", "sz-unterminated" };
            var before = Snapshot(kindsKey);
            var run = FileOps.BeginRun(RegistryHealthService.AppKey, DeleteMode.Backup, "Registry Health self-test: value kinds");
            var (saved, file) = RegistryBackup.SaveValues(RegistryHealthService.AppKey, "HKCU", kindsKey, names, run);
            using (var k = hkcu.OpenSubKey(kindsKey, true))
                foreach (var n in names.Where(n => n != "sz")) k!.DeleteValue(n, false);
            using (var k = hkcu.OpenSubKey(kindsKey, true)) k!.SetValue("sz", "", RegistryValueKind.String); // like a sound set to (None)
            if (file is not null) RegistryBackup.RecordValuesAfter(file);
            run.Complete();
            runs.Add(run.RunId);
            var roundTrip = await Task.Run(() => Restore(run.RunId, false));
            var diff = CompareSnapshots(before, Snapshot(kindsKey));
            if (saved.Ok && roundTrip.Ok && diff.Count == 0)
                Pass(area + " · types", $"REG_SZ (also cleared to empty, and one with no terminating null), REG_EXPAND_SZ unexpanded, REG_MULTI_SZ, DWORD, QWORD, BINARY, REG_NONE, an unknown type 0x99 and the default value all came back byte for byte: {roundTrip.Message}");
            else
                Fail(area + " · types", $"saved: {saved.Message}; restore: {roundTrip.Message}; differences: {string.Join("; ", diff.Take(6))}");

            // ---- a run whose every backup failed changed nothing and is not left in the Restore Center ----
            var countBefore = FileOps.ListRuns(RegistryHealthService.AppKey).Count;
            var nothing = await RegistryHealthService.FixAsync(new[] { RunFinding("DA-not-there", dataA) }, options, null, CancellationToken.None);
            if (nothing.RunId is not null) runs.Add(nothing.RunId);
            var countAfter = FileOps.ListRuns(RegistryHealthService.AppKey).Count;
            if (nothing.Fixed == 0 && nothing.Failed == 1 && nothing.RunId is null && countAfter == countBefore)
                Pass(area + " · empty run", "a fix whose backup failed changed nothing and left no empty run in the Restore Center: " + nothing.Problems.FirstOrDefault());
            else
                Fail(area + " · empty run", $"{nothing.Summary} run id: {nothing.RunId ?? "none"}; runs {countBefore} → {countAfter}");
        }
        catch (Exception ex)
        {
            Fail(area, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            CleanupRegistryTest(area, root, runs);
        }
    }

    // ================================================================== the command line
    private static async Task RegistryCliAsync()
    {
        const string area = "CLI --registry-clean";
        var id = Guid.NewGuid().ToString("N")[..8];
        var root = RegistryTestParent + @"\" + id;
        var gone = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-regcli-" + id, "gone");
        var runs = new List<string>();
        var hkcu = Registry.CurrentUser;
        try
        {
            using (var k = hkcu.CreateSubKey(root + @"\Classes\DA.SelfTest.Cli\shell\open\command", true)) k.SetValue("", $"\"{gone}\\cli.exe\" \"%1\"");
            using (var k = hkcu.CreateSubKey(root + @"\App Paths\da-selftest-cli.exe", true)) k.SetValue("", gone + @"\cli.exe");
            using (var k = hkcu.CreateSubKey(root + @"\CLSID\{0DA5E1F0-5E1F-4E57-9E57-5E1F7E57C11E}\InprocServer32", true)) k.SetValue("", gone + @"\cli.dll");
            var roots = RegistryHealthService.Roots.Seeded(root);
            bool Exists(string sub)
            {
                using var k = hkcu.OpenSubKey(root + "\\" + sub);
                return k is not null;
            }

            var usage = new StringWriter();
            var noSafe = await RegistryHealthService.RunHeadlessAsync(false, true, CancellationToken.None, roots, usage, root, restorePointFirst: false);
            var dry = new StringWriter();
            var dryCode = await RegistryHealthService.RunHeadlessAsync(true, false, CancellationToken.None, roots, dry, root, restorePointFirst: false);
            var untouched = Exists(@"Classes\DA.SelfTest.Cli\shell\open") && Exists(@"App Paths\da-selftest-cli.exe");
            if (noSafe == 1 && dryCode == 4 && untouched && dry.ToString().Contains("WOULD FIX", StringComparison.Ordinal))
                Pass(area, "without --safe it refuses (exit 1); with --safe and no --yes it is a dry run (exit 4) that lists " +
                           dry.ToString().Split('\n').Count(l => l.StartsWith("WOULD FIX", StringComparison.Ordinal)) + " entries and changes nothing");
            else
                Fail(area, $"exit {noSafe} without --safe (expected 1), {dryCode} for the dry run (expected 4); seeded keys untouched: {untouched}");

            var real = new StringWriter();
            var code = await RegistryHealthService.RunHeadlessAsync(true, true, CancellationToken.None, roots, real, root, restorePointFirst: false);
            var runId = System.Text.RegularExpressions.Regex.Match(real.ToString(), @" Run (\d{8}-\d{6}-[0-9a-f]{6})\.").Groups[1].Value;
            if (runId.Length > 0) runs.Add(runId);
            var fixedBoth = !Exists(@"Classes\DA.SelfTest.Cli\shell\open") && !Exists(@"App Paths\da-selftest-cli.exe");
            var expertKept = Exists(@"CLSID\{0DA5E1F0-5E1F-4E57-9E57-5E1F7E57C11E}");
            if (code == 0 && fixedBoth && expertKept && runId.Length > 0)
                Pass(area + " --yes", $"exit 0: both safe entries fixed with a backup in run {runId}; the expert COM entry was not touched");
            else
                Fail(area + " --yes", $"exit {code}; safe entries removed: {fixedBoth}; expert kept: {expertKept}; output: {Fmt.Truncate(real.ToString(), 300)}");

            var back = runId.Length == 0 ? ActionResult.Failure("no run") : await Task.Run(() => RegistryBackup.RestoreRun(RegistryHealthService.AppKey, runId));
            if (back.Ok && Exists(@"Classes\DA.SelfTest.Cli\shell\open\command") && Exists(@"App Paths\da-selftest-cli.exe"))
                Pass(area + " · undo", "the command line's run restores from the Restore Center like any other: " + back.Message);
            else
                Fail(area + " · undo", back.Message);
        }
        catch (Exception ex)
        {
            Fail(area, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            CleanupRegistryTest(area, root, runs);
        }
    }

    // ================================================================== the real registry: read only
    private static void RegistryLiveScan()
    {
        const string area = "Registry Health · live scan";
        try
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var scan = RegistryHealthService.Scan(new RegistryHealthService.ScanOptions(), null, CancellationToken.None);
            foreach (var info in RegistryHealthService.Categories)
            {
                var s = scan.StatsFor(info.Category);
                var found = scan.Findings.Count(f => f.Category == info.Category);
                Info(area + " · " + info.Name, $"{s.Checked:N0} checked, {found} listed ({s.DriveUnavailable} drive not available); held back by a guard: {s.SkippedText}");
            }
            foreach (var p in scan.Problems) Info(area, "not read: " + p);

            // Windows' own keys, judged here without the scanner's help: the owner read afresh, the target's folder,
            // packaged apps, Windows' placeholder keys and components.
            var inside = new List<string>();
            foreach (var f in scan.Findings.Where(f => f.Safety == RegistrySafety.Safe))
            {
                var why = new List<string>();
                if (f.Target.Length > 0 && f.Target.StartsWith(windows.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) why.Add("target in " + windows);
                if (f.Target.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)) why.Add("WindowsApps target");
                if (f.Fix == RegistryFixKind.DeleteKey && OwnerSid(f.Hive, f.KeyPath) is { } sid && (sid == RegistryHealthService.TrustedInstallerSid || sid == RegistryHealthService.SystemSid))
                    why.Add("key owned by " + (sid == RegistryHealthService.SystemSid ? "SYSTEM" : "TrustedInstaller"));
                if (f.Category == RegistryCategory.EmptyKey && RegistryHealthService.WindowsUninstallStubs.Contains(f.Name)) why.Add("Windows placeholder key");
                if (f.Category == RegistryCategory.UninstallEntry)
                {
                    using var k = RegistryHealthService.Open(f.Hive, f.KeyPath);
                    if (k?.GetValue("SystemComponent") is int sc && sc == 1) why.Add("a Windows component");
                }
                if (f.KeyPath.StartsWith(@"SYSTEM\", StringComparison.OrdinalIgnoreCase)) why.Add("under HKLM\\SYSTEM");
                if (f.TargetState == TargetState.Missing && f.Target.Length > 0 && (File.Exists(f.Target) || Directory.Exists(f.Target))) why.Add("the target is actually there");
                if (why.Count > 0) inside.Add(f.ShortKey + " (" + string.Join(", ", why) + ")");
            }
            var safe = scan.Findings.Count(f => f.Safety == RegistrySafety.Safe);
            if (inside.Count == 0)
                Pass(area, $"{safe} safe-set finding(s), none inside Windows' own keys; {scan.Findings.Count(f => f.Safety == RegistrySafety.Expert)} expert, " +
                           $"{scan.Findings.Count(f => f.Safety == RegistrySafety.Security)} security; read in {Fmt.Duration(scan.Duration)}. Nothing was fixed.");
            else
                foreach (var line in inside.Take(15)) Fail(area, "a safe finding inside Windows' own keys: " + line);
        }
        catch (Exception ex)
        {
            Fail(area, ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ================================================================== standard user: HKLM fixes disabled with the reason
    private static async Task RegistryElevationAsync(MainViewModel vm, bool elevated)
    {
        const string area = "Registry Health · standard user";
        try
        {
            var hklm = new RegistryFinding
            {
                Category = RegistryCategory.AppPath, Safety = RegistrySafety.Safe, Hive = RegistryHive.LocalMachine, Name = "da-selftest-hklm.exe",
                KeyPath = @"SOFTWARE\DeviceAdvisor-SelfTest-never-created\App Paths\da-selftest-hklm.exe", Fix = RegistryFixKind.DeleteKey,
                TargetState = TargetState.Missing, Why = "synthetic"
            };
            var reason = RegistryHealthService.BlockedReason(hklm, false);
            var outcome = await RegistryHealthService.FixAsync(new[] { hklm }, new RegistryHealthService.FixOptions { RestorePointFirst = false, Elevated = false }, null, CancellationToken.None);
            if (reason is not null && reason.Contains("administrator", StringComparison.OrdinalIgnoreCase) && outcome.Refused.Count == 1 && outcome.Fixed == 0 && outcome.RunId is null)
                Pass(area, "a machine-wide (HKLM) fix is refused without administrator rights, before any backup or change: " + reason);
            else
                Fail(area, $"reason: {reason ?? "none"}; {outcome.Summary}");

            if (elevated)
            {
                Skip(area + " · page", "running as administrator: the disabled HKLM rows are checked by the standard-user run");
                return;
            }
            if (vm.AppPage(RegistryHealthService.AppKey) is not RegistryHealthPageViewModel page) { Fail(area + " · page", "the page could not be created"); return; }
            var result = new RegistryScanResult();
            result.Findings.Add(hklm);
            page.ShowScan(result);
            var row = page.ResultTabs.SelectMany(t => t.Table.Items).FirstOrDefault(r => r.Tag == hklm);
            var bladeRow = row is null ? null : BladeFactory.FromAppRow(vm, page, row);
            var fix = bladeRow?.AllActions.FirstOrDefault(a => a.Label == "Fix this entry");
            if (row is { IsSelectable: false, IsChecked: false } && row.DisabledReason == reason && fix?.DisabledReason == reason &&
                page.StatusChip.Contains("administrator", StringComparison.OrdinalIgnoreCase))
                Pass(area + " · page", $"the HKLM row cannot be ticked and its blade's Fix this entry is disabled, both with the reason; the status chip says \"{page.StatusChip}\"");
            else
                Fail(area + " · page", $"row selectable: {row?.IsSelectable}, reason: {row?.DisabledReason}; blade fix disabled: {fix?.DisabledReason}");
            page.ShowScan(new RegistryScanResult());
            Info(area, "restore points: " + RestorePoints.StatusLine());
        }
        catch (Exception ex)
        {
            Fail(area, ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ================================================================== helpers
    /// <summary>A drive letter with nothing behind it, for the "drive not available" case.</summary>
    private static char? FreeDriveLetter()
    {
        var used = Directory.GetLogicalDrives().Select(d => char.ToUpperInvariant(d[0])).ToHashSet();
        for (var c = 'Q'; c <= 'Y'; c++)
            if (!used.Contains(c)) return c;
        return null;
    }

    private static string? OwnerSid(RegistryHive hive, string path)
    {
        try
        {
            using var key = RegistryHealthService.Open(hive, path);
            return (key?.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(SafeRegistryHandle hKey, string? lpValueName, IntPtr lpReserved, out uint lpType, byte[]? lpData, ref uint lpcbData);

    /// <summary>Every key under a test key with each value's type and raw bytes, read with RegQueryValueEx.</summary>
    private static Dictionary<string, Dictionary<string, (uint Type, byte[] Data)>> Snapshot(string root)
    {
        var snap = new Dictionary<string, Dictionary<string, (uint, byte[])>>(StringComparer.OrdinalIgnoreCase);
        void Walk(RegistryKey key, string rel)
        {
            var values = new Dictionary<string, (uint, byte[])>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in key.GetValueNames())
            {
                uint size = 0;
                RegQueryValueExW(key.Handle, name, IntPtr.Zero, out _, null, ref size);
                var data = new byte[size];
                RegQueryValueExW(key.Handle, name, IntPtr.Zero, out var type, data, ref size);
                values[name] = (type, data);
            }
            snap[rel] = values;
            foreach (var sub in key.GetSubKeyNames())
            {
                using var child = key.OpenSubKey(sub);
                if (child is not null) Walk(child, rel + "\\" + sub);
            }
        }
        using var top = Registry.CurrentUser.OpenSubKey(root);
        if (top is not null) Walk(top, "");
        return snap;
    }

    private static List<string> CompareSnapshots(Dictionary<string, Dictionary<string, (uint Type, byte[] Data)>> a, Dictionary<string, Dictionary<string, (uint Type, byte[] Data)>> b)
    {
        var diff = new List<string>();
        foreach (var key in a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase))
        {
            if (!a.TryGetValue(key, out var va)) { diff.Add("extra key " + key); continue; }
            if (!b.TryGetValue(key, out var vb)) { diff.Add("missing key " + key); continue; }
            foreach (var name in va.Keys.Union(vb.Keys, StringComparer.OrdinalIgnoreCase))
            {
                if (!va.TryGetValue(name, out var x)) { diff.Add($"extra value {key}\\{name}"); continue; }
                if (!vb.TryGetValue(name, out var y)) { diff.Add($"missing value {key}\\{name}"); continue; }
                if (x.Type != y.Type || !x.Data.AsSpan().SequenceEqual(y.Data)) diff.Add($"changed value {key}\\{name}");
            }
        }
        return diff;
    }

    private static void CleanupRegistryTest(string area, string root, List<string> runs)
    {
        // Also any run whose exports name the test key, in case a check failed before it learnt the run id.
        foreach (var item in FileOps.ListRuns(RegistryHealthService.AppKey))
            if (RegistryBackup.Exports(item.Folder).Any(f => RegistryBackup.FirstKey(f)?.Contains(root, StringComparison.OrdinalIgnoreCase) == true))
                runs.Add(item.RunId);
        foreach (var runId in runs.Distinct())
        {
            var item = FileOps.ListRuns(RegistryHealthService.AppKey).FirstOrDefault(r => r.RunId == runId);
            if (item is null) continue;
            var del = FileOps.DeleteRun(item);
            if (!del.Ok) Fail(area, "the test's backup run " + runId + " could not be deleted: " + del.Message);
        }
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(root, false);
            bool emptyParent;
            using (var key = Registry.CurrentUser.OpenSubKey(RegistryTestParent))
                emptyParent = key is { SubKeyCount: 0, ValueCount: 0 };
            if (emptyParent) Registry.CurrentUser.DeleteSubKey(RegistryTestParent, false);
        }
        catch (Exception ex)
        {
            Fail(area, @"the test key HKCU\" + root + " could not be removed: " + ex.Message);
        }
    }
}
