using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.Services.Installer;
using DeviceAdvisor.ViewModels;
using DeviceAdvisor.ViewModels.Apps;

namespace DeviceAdvisor.Services;

/// <summary>
/// Installer checks (ported from AppDeploy's SmokeTests.ps1). Nothing here installs, updates, repairs or removes a
/// package, registers a task or writes to Program Files: WinGet runs read-only (inventory, search) against the real
/// module, every mutating path runs against a stand-in module the test writes, the Task Scheduler is skipped, and auto-update
/// lives in an isolated folder that is deleted afterwards. RunAsync sets those seams for the whole self-test.
/// </summary>
public static partial class SelfTest
{
    private static string InstallerTestRoot = "";
    private static bool CatalogLoadedAtStart;

    private const string MockStateVariable = "DEVICEADVISOR_MOCK_STATE";
    private const string MockResultVariable = "DEVICEADVISOR_MOCK_RESULT";

    private static async Task InstallerTestsAsync(MainViewModel vm, bool elevated)
    {
        Directory.CreateDirectory(InstallerTestRoot);
        var actionLog = ActionLog.FileOverride;
        ActionLog.FileOverride = Path.Combine(InstallerTestRoot, "actions.log");
        try
        {
            DfCheck("Installer · lazy loading", !CatalogLoadedAtStart,
                CatalogLoadedAtStart ? "the catalog was already loaded before any page was created" : "the catalog was not read at start-up; it loads when the Installer page is first created");
            DfCheck("Installer · safety seams", WingetClient.ReadOnlyMode && AutoUpdateManager.SkipSchtasks && IsUnderTestRoot(AutoUpdateManager.MachineFolder) && IsUnderTestRoot(AutoUpdateManager.Folder(AutoUpdateScope.User)),
                $"WinGet read-only, Task Scheduler skipped, auto-update folders under {InstallerTestRoot}");

            CatalogStore? store = null;
            try
            {
                store = await CatalogStore.LoadAsync();
            }
            catch (Exception ex)
            {
                Fail("Installer · catalog", "the catalog did not load: " + ex.Message);
            }
            if (store is not null)
            {
                DfGuarded("Installer · catalog", () => InstallerCatalog(store));
                DfGuarded("Installer · manifests", () => InstallerManifests(store));
                DfGuarded("Installer · lists", () => InstallerLists(store));
            }
            DfGuarded("Installer · validation", InstallerValidation);
            DfGuarded("Installer · module", InstallerModule);
            await InstallerGuarded("Installer · read-only guard", InstallerReadOnlyGuardAsync);
            await InstallerGuarded("Installer · worker exit codes", InstallerMockWorkerAsync);
            await InstallerGuarded("Installer · live (read-only)", () => InstallerLiveAsync(vm, store));
            if (IsUnderTestRoot(AutoUpdateManager.Folder(AutoUpdateScope.User)) && IsUnderTestRoot(AutoUpdateManager.MachineFolder))
            {
                DfGuarded("Installer · auto-update", () => InstallerAutoUpdate(elevated));
                DfGuarded("Installer · machine folder ACL", () => InstallerAcl(elevated));
                await InstallerGuarded("Installer · headless verbs", () => InstallerHeadlessAsync(elevated));
            }
            else
            {
                Fail("Installer · auto-update", "the auto-update folders are not under the test folder, so nothing was exercised");
            }
            await InstallerGuarded("Installer · page", () => InstallerPageAsync(vm, store, elevated));
        }
        finally
        {
            ActionLog.FileOverride = actionLog;
            AutoUpdateManager.SourceExeOverride = null;
            AutoUpdateManager.LimitedAdminOverride = null;
            AutoUpdateManager.TestTrustee = null;
            Environment.SetEnvironmentVariable(MockStateVariable, null);
            Environment.SetEnvironmentVariable(MockResultVariable, null);
        }
    }

    private static async Task InstallerGuarded(string area, Func<Task> test)
    {
        try
        {
            await test();
        }
        catch (Exception ex)
        {
            Fail(area, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static bool IsUnderTestRoot(string path) =>
        InstallerTestRoot.Length > 0 && Path.GetFullPath(path).StartsWith(Path.GetFullPath(InstallerTestRoot) + "\\", StringComparison.OrdinalIgnoreCase);

    private static void TryDeleteInstallerRoot()
    {
        if (InstallerTestRoot.Length == 0 || !Directory.Exists(InstallerTestRoot)) return;
        try
        {
            // The ACL test leaves nothing locked, but make sure this identity can always remove what it made.
            foreach (var dir in Directory.EnumerateDirectories(InstallerTestRoot, "*", SearchOption.AllDirectories).Reverse().Append(InstallerTestRoot))
                GrantMe(dir);
        }
        catch
        {
        }
        TryDeleteDir(InstallerTestRoot);
    }

    /// <summary>Puts full control for this identity back on a folder it owns (an owner may always change the DACL).</summary>
    private static void GrantMe(string dir)
    {
        var info = new DirectoryInfo(dir);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        using var me = WindowsIdentity.GetCurrent();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(me.User!, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
    }

    // ------------------------------------------------------------------ the catalog
    private static void InstallerCatalog(CatalogStore store)
    {
        const string area = "Installer · catalog";
        var featuredResolving = store.FeaturedRaw.Count(r => r[2].Length > 0 && store.PackagesById.ContainsKey(r[2]));
        var featuredWithId = store.FeaturedRaw.Count(r => r[2].Length > 0);
        Info(area, $"loaded in {store.LoadTime.TotalMilliseconds:N0} ms: {store.BrowseRaw.Length:N0} rows, {store.Categories.Length} categories, {store.ManifestCount:N0} manifests, " +
                   $"{store.Families.Count:N0} language families, Featured {store.FeaturedRaw.Length} entries ({featuredWithId} with an ID, {featuredResolving} resolving to a catalog row)");
        DfCheck(area, store.Categories.Length == 20, $"{store.Categories.Length} categories (expected 20): {string.Join(", ", store.Categories)}");
        DfCheck(area, store.BrowseRaw.Length == 16_653, $"{store.BrowseRaw.Length:N0} catalog rows (expected 16,653)");
        DfCheck(area, store.ManifestCount == store.BrowseRaw.Length, $"{store.ManifestCount:N0} manifests in Details.zip, one per row");
        DfCheck(area, store.FeaturedRaw.Length == 157, $"Featured has {store.FeaturedRaw.Length} entries (expected 157)");
        DfCheck(area, featuredResolving == 145, $"{featuredResolving} Featured entries resolve to a catalog row (expected 145)");
        DfCheck(area, store.Categories[^1] == CatalogStore.OtherCategory, $"\"{CatalogStore.OtherCategory}\" is listed last");

        var badIds = store.BrowseRaw.Where(r => !WingetClient.IsValidId(r[2])).Select(r => r[2]).ToList();
        DfCheck(area, badIds.Count == 0, badIds.Count == 0
            ? $"all {store.BrowseRaw.Length:N0} package IDs pass the ID pattern"
            : $"{badIds.Count} IDs fail the ID pattern: {string.Join(", ", badIds.Take(10))}");
        var badFeatured = store.FeaturedRaw.Where(r => r[2].Length > 0 && !WingetClient.IsValidId(r[2])).Select(r => r[2]).ToList();
        DfCheck(area, badFeatured.Count == 0, $"Featured IDs pass the ID pattern ({badFeatured.Count} fail)");
        var missing = store.FeaturedRaw.Where(r => r[2].Length > 0 && !store.PackagesById.ContainsKey(r[2])).Select(r => r[1] + " (" + r[2] + ")").ToList();
        if (missing.Count > 0) Info(area, $"Featured entries with an ID that is not in the catalog: {string.Join(", ", missing)}");
        var noId = store.FeaturedRaw.Where(r => r[2].Length == 0).Select(r => r[1]).ToList();
        if (noId.Count > 0) Info(area, $"{noId.Count} Featured entries not in WinGet (shown greyed): {string.Join(", ", noId.Take(20))}");
    }

    private static void InstallerManifests(CatalogStore store)
    {
        const string area = "Installer · manifests";
        var sw = Stopwatch.StartNew();
        var failures = new List<string>();
        int installers = 0, noInstallers = 0, silent = 0;
        foreach (var id in store.PackagesById.Keys)
        {
            var info = store.TryRead(id, out var error);
            if (info is null)
            {
                failures.Add(id + ": " + error);
                continue;
            }
            installers += info.Installers.Length;
            if (info.Installers.Length == 0) noInstallers++;
        }
        DfCheck(area, failures.Count == 0, $"every one of {store.PackagesById.Count:N0} manifests parses ({failures.Count} failures) in {sw.ElapsedMilliseconds:N0} ms; {installers:N0} installer variants, {noInstallers} manifests without any" +
                                           (failures.Count > 0 ? ": " + string.Join("; ", failures.Take(5)) : ""));
        silent = store.GetAll().Count(a => a.Silent);
        Info(area, $"{silent:N0} catalog rows have every installer marked silent");

        var seven = store.GetMetadata("7zip.7zip");
        DfCheck(area, seven.Installers.Length > 0 && seven.Publisher.Length > 0 && seven.ScopeSummary() != "—" && seven.ShortInstallerType().Length > 0,
            $"7zip.7zip: {seven.Publisher}, {seven.Version}, {seven.Installers.Length} installer(s), type {seven.ShortInstallerType()}, scope {seven.ScopeSummary()}, architectures {string.Join("/", seven.Architectures())}");
        var app = store.CreateApp(1, "7-Zip", "7zip.7zip", null, "");
        DfCheck(area, app.InstallerKind.Length > 0 && app.ScopeLabel.Length > 0 && app.CatalogVersion.Length > 0,
            $"the 7-Zip row: type {app.InstallerKind}, scope {app.ScopeLabel}, silent {app.SilentText}, latest {app.CatalogVersion}, category {app.Category}");
        var firefox = store.GetMetadata("Mozilla.Firefox");
        Info(area, $"Mozilla.Firefox: {firefox.Installers.Length} installer(s), {firefox.Locales.Length} language(s), scope {firefox.ScopeSummary()}");
        var cmd = PackageInfo.WingetCommand(WingetVerbText.Install, "7zip.7zip", "en-US", "System");
        DfCheck(area, cmd.StartsWith("winget install --id 7zip.7zip --exact --source winget", StringComparison.Ordinal) && cmd.Contains("--scope machine") && cmd.Contains("--silent"),
            "the equivalent command: " + cmd);
        var repair = PackageInfo.WingetCommand(WingetVerbText.Repair, "7zip.7zip", "en-US", "System");
        DfCheck(area, !repair.Contains("--locale") && !repair.Contains("--scope"), "repair takes no language or scope: " + repair);

        // A manifest with odd shapes: numbers and booleans where text is expected, one code instead of a list.
        var odd = PackageInfo.Parse("{\"publisher\":\"X\",\"version\":12,\"installers\":[{\"arch\":\"x64\",\"scope\":\"user\",\"kind\":\"exe\",\"codes\":\"{ABC}\",\"silent\":true}]}");
        DfCheck(area, odd.Version == "12" && odd.Installers.Length == 1 && odd.IsUserScopeOnly(),
            $"lenient parsing: version \"{odd.Version}\", {odd.Installers.Length} installer, user-only {odd.IsUserScopeOnly()}, codes {string.Join(",", odd.AllProductKeys())}");
    }

    private static void InstallerLists(CatalogStore store)
    {
        const string area = "Installer · lists";
        var featured = store.GetFeatured();
        DfCheck(area, featured.Count > 0 && featured.Count <= store.FeaturedRaw.Length, $"Featured lists {featured.Count} row(s) in {featured.Select(f => f.FeaturedGroup).Distinct().Count()} group(s) (language families folded)");

        var wrong = new List<string>();
        foreach (var cat in store.Categories)
        {
            var top = store.GetCategory(cat, true);
            var total = store.CategoryTotalCounts[cat];
            if (top.Count != Math.Min(CatalogStore.TopAppsPerCategory, total)) wrong.Add($"{cat}: {top.Count} of {total}");
        }
        DfCheck(area, wrong.Count == 0, wrong.Count == 0 ? $"each of the {store.Categories.Length} categories shows its top {CatalogStore.TopAppsPerCategory} (or all, when fewer)" : "wrong Top 50: " + string.Join("; ", wrong));

        var sw = Stopwatch.StartNew();
        var other = store.GetCategory(CatalogStore.OtherCategory, false);
        var otherMs = sw.ElapsedMilliseconds;
        DfCheck(area, other.Count == store.CategoryTotalCounts[CatalogStore.OtherCategory], $"Show all in \"{CatalogStore.OtherCategory}\": {other.Count:N0} rows in {otherMs:N0} ms");

        sw.Restart();
        var all = store.GetAll();
        var allMs = sw.ElapsedMilliseconds;
        var sum = store.CategoryTotalCounts.Values.Sum();
        DfCheck(area, all.Count == sum && all.Count > 10_000, $"All: {all.Count:N0} rows (language families folded from {store.BrowseRaw.Length:N0}) in {allMs:N0} ms; the category totals add up to {sum:N0}");
        Info(area, "category sizes: " + string.Join(", ", store.Categories.Select(c => $"{c} {store.CategoryTotalCounts[c]:N0}")));

        // Exact name or ID, then the ID's (or family's) last segment, then AppDeploy's prefix / contains order.
        foreach (var (q, id, top) in new[] { ("7zip", "7zip.7zip", 5), ("firefox", "Mozilla.Firefox", 1), ("Mozilla Firefox", "Mozilla.Firefox", 5), ("notepad++", "Notepad++.Notepad++", 5), ("vlc", "VideoLAN.VLC", 5) })
        {
            sw.Restart();
            var hits = store.Search(q);
            var rank = hits.FindIndex(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase) || store.KeyOf(a.Id).Equals(store.KeyOf(id), StringComparison.OrdinalIgnoreCase));
            DfCheck(area, rank >= 0 && rank < top, $"search \"{q}\": {hits.Count} result(s) in {sw.ElapsedMilliseconds} ms, {id} at #{rank + 1}");
        }
        var broad = store.Search("e");
        DfCheck(area, broad.Count == CatalogStore.SearchLimit, $"a broad search (\"e\") stops at {broad.Count} (cap {CatalogStore.SearchLimit})");
        DfCheck(area, store.Search("").Count == 0 && store.Search("zzqqxxnotapackage").Count == 0, "an empty or unmatched search lists nothing");
    }

    // ------------------------------------------------------------------ validation and the module
    private static void InstallerValidation()
    {
        const string area = "Installer · validation";
        var good = new[] { "7zip.7zip", "Notepad++.Notepad++", "Mozilla.Firefox.de", "Microsoft.VisualStudioCode", "AT&T.Something", "Foo.Bar(x64)" };
        var bad = new[] { "", "-id", "a;b", "x & calc", "a b", "a\"b", "a`b", "$(calc)", "a|b", "a\\b", ".hidden", new string('a', 129), "a\nb" };
        var goodFails = good.Where(g => !WingetClient.IsValidId(g)).ToList();
        var badPasses = bad.Where(WingetClient.IsValidId).ToList();
        DfCheck(area, goodFails.Count == 0 && badPasses.Count == 0,
            $"{good.Length} real IDs accepted, {bad.Length} hostile ones refused" + (goodFails.Count + badPasses.Count > 0 ? $"; wrongly refused {string.Join(", ", goodFails)}; wrongly accepted {string.Join(", ", badPasses)}" : ""));
        DfCheck(area, WingetClient.Validate("install", "7zip.7zip", "en-US", "User") is null && WingetClient.Validate("install", "7zip.7zip", "", "Machine") is not null &&
                      WingetClient.Validate("install", "7zip.7zip", "en US", "") is not null && WingetClient.Validate("format", "7zip.7zip", "", "") is not null &&
                      WingetClient.Validate("search", "notepad++", "", "") is null && WingetClient.Validate("inventory", "", "", "") is null,
            "scope must be User, System or empty; a locale must look like one; unknown actions are refused; a search query is free text");
    }

    private static void InstallerModule()
    {
        const string area = "Installer · module";
        var hash = WingetClient.EmbeddedModuleHash();
        DfCheck(area, hash == WingetClient.ModuleSha512, "the embedded Microsoft.WinGet.Client " + WingetClient.ModuleVersion + " zip matches its SHA-512");
        var script = WingetClient.WorkerScript();
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script)).Length;
        DfCheck(area, encoded < 30_000, $"the worker is {script.Length:N0} characters, {encoded:N0} encoded (the command-line limit is 32,767)");

        string folder;
        using (var session = WingetClient.Session.Open())
        {
            folder = session.Folder;
            var psd1 = Path.Combine(session.ModuleFolder, "Microsoft.WinGet.Client.psd1");
            var files = Directory.GetFiles(session.ModuleFolder, "*", SearchOption.AllDirectories);
            var outside = files.Where(f => !(Path.GetFileName(f).Equals("Microsoft.WinGet.Client.psd1", StringComparison.OrdinalIgnoreCase) ||
                                             f.EndsWith("Format.ps1xml", StringComparison.OrdinalIgnoreCase) ||
                                             Path.GetRelativePath(session.ModuleFolder, f).StartsWith("net48\\", StringComparison.OrdinalIgnoreCase))).ToList();
            DfCheck(area, File.Exists(psd1) && Directory.Exists(Path.Combine(session.ModuleFolder, "net48")) && outside.Count == 0,
                $"extracted {files.Length} file(s) (net48, the manifest and its format file only) to {session.Folder}" + (outside.Count > 0 ? "; unexpected: " + string.Join(", ", outside) : ""));
            var acl = new DirectoryInfo(session.Folder).GetAccessControl(AccessControlSections.Access);
            using var me = WindowsIdentity.GetCurrent();
            var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
            DfCheck(area, acl.AreAccessRulesProtected && rules.Count > 0 && rules.All(r => r.IdentityReference.Equals(me.User) && r.AccessControlType == AccessControlType.Allow),
                $"the temp folder is protected and open to this identity only ({rules.Count} rule(s))");
        }
        DfCheck(area, !Directory.Exists(folder), "the temp folder is removed afterwards");
    }

    private static async Task InstallerReadOnlyGuardAsync()
    {
        const string area = "Installer · read-only guard";
        if (!WingetClient.ReadOnlyMode)
        {
            Fail(area, "the Installer test mode is not on, so the guard is not tested (and nothing else is run)");
            return;
        }
        using var session = WingetClient.Session.Open();
        foreach (var action in new[] { "install", "update", "repair", "uninstall", "update-batch" })
        {
            var sw = Stopwatch.StartNew();
            var run = await session.RunAsync(action, "7zip.7zip");
            DfCheck(area, run.Code == WingetRun.BadArguments && run.Outcome == WingetOutcome.Refused && run.Error.Contains("Refused") && sw.ElapsedMilliseconds < 2000,
                $"{action} with the real module is refused before PowerShell starts (exit {run.Code}, {sw.ElapsedMilliseconds} ms)");
        }
        var bad = await session.RunAsync("detect", "x;calc");
        DfCheck(area, bad.Code == WingetRun.BadArguments, $"a hostile ID is refused with exit 2: {bad.ErrorText}");
    }

    // ------------------------------------------------------------------ the worker against a stand-in module
    private const string MockModule = """
        # Stand-in for Microsoft.WinGet.Client: nothing here installs anything. State and result come from the environment.
        function New-MockResult([bool]$reboot) {
            [pscustomobject]@{ Status = $env:DEVICEADVISOR_MOCK_RESULT; RebootRequired = $reboot; ExtendedErrorCode = ''; InstallerErrorCode = 1603; UninstallerErrorCode = 0 }
        }
        function Get-WinGetPackage {
            param($Id, $Source, $MatchOption)
            $state = $env:DEVICEADVISOR_MOCK_STATE
            if ($Id -and ($Id -ne 'Sample.App' -or $MatchOption -ne 'Equals' -or $Source -ne 'winget')) { throw "mock: unexpected query $Id $Source $MatchOption" }
            if ($state -eq 'absent') { return }
            [pscustomobject]@{ Id = 'Sample.App'; Name = 'Sample App'; InstalledVersion = '1.0'; IsUpdateAvailable = ($state -ne 'current'); AvailableVersions = @('2.0'); Source = 'winget' }
            if (!$Id) { [pscustomobject]@{ Id = 'ARP\Machine\X64\Other'; Name = 'Other'; InstalledVersion = '3'; IsUpdateAvailable = $false; AvailableVersions = @(); Source = '' } }
        }
        function Find-WinGetPackage {
            param($Query, $Source, $Count)
            [pscustomobject]@{ Id = 'Sample.App'; Name = 'Sample App'; Version = '2.0' }
        }
        function Invoke-MockAction($Id, $Source, $MatchOption, $Mode, $Locale, $Scope) {
            if ($Mode -ne 'Silent' -or $Id -ne 'Sample.App' -or $Source -ne 'winget' -or $MatchOption -ne 'Equals') { throw "mock: unexpected arguments $Id $Source $MatchOption $Mode" }
            [Console]::WriteLine("mock locale=$Locale scope=$Scope")
            New-MockResult ($env:DEVICEADVISOR_MOCK_STATE -eq 'reboot')
        }
        function Install-WinGetPackage { param($Id, $Source, $MatchOption, $Mode, $Locale, $Scope, $Confirm) Invoke-MockAction $Id $Source $MatchOption $Mode $Locale $Scope }
        function Update-WinGetPackage { param($Id, $Source, $MatchOption, $Mode, $Locale, $Scope, $Confirm) Invoke-MockAction $Id $Source $MatchOption $Mode $Locale $Scope }
        function Repair-WinGetPackage { param($Id, $Source, $MatchOption, $Mode, $Locale, $Scope, $Confirm) Invoke-MockAction $Id $Source $MatchOption $Mode $Locale $Scope }
        function Uninstall-WinGetPackage { param($Id, $Source, $MatchOption, $Mode, $Locale, $Scope, $Confirm) Invoke-MockAction $Id $Source $MatchOption $Mode $Locale $Scope }
        Export-ModuleMember -Function Get-WinGetPackage, Find-WinGetPackage, Install-WinGetPackage, Update-WinGetPackage, Repair-WinGetPackage, Uninstall-WinGetPackage
        """;

    private static async Task InstallerMockWorkerAsync()
    {
        const string area = "Installer · worker exit codes";
        if (!WingetClient.IsAvailable)
        {
            Skip(area, "Windows PowerShell 5.1 is not on this PC");
            return;
        }
        var mock = Path.Combine(InstallerTestRoot, "mock-module");
        Directory.CreateDirectory(mock);
        File.WriteAllText(Path.Combine(mock, "mock.psm1"), MockModule, new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(mock, "Microsoft.WinGet.Client.psd1"),
            "@{ RootModule = 'mock.psm1'; ModuleVersion = '1.0'; GUID = '32fe883a-f490-4ca6-93ff-b148e6bc6155'; FunctionsToExport = '*' }", new UTF8Encoding(true));

        // AppDeploy's eleven smoke-test cases: action, installed state, the module's result, the exit code expected.
        var cases = new (string Action, string State, string Result, int Code, WingetOutcome Outcome)[]
        {
            ("repair", "older", "Ok", 0, WingetOutcome.Succeeded),
            ("repair", "absent", "Ok", 3, WingetOutcome.Failed),
            ("install", "absent", "Ok", 0, WingetOutcome.Succeeded),
            ("update", "older", "Ok", 0, WingetOutcome.Succeeded),
            ("uninstall", "older", "Ok", 0, WingetOutcome.Succeeded),
            ("install", "absent", "InstallError", 3, WingetOutcome.Failed),
            ("update", "reboot", "Ok", 3010, WingetOutcome.RebootRequired),
            ("install", "current", "InstallError", 0, WingetOutcome.AlreadyInstalled),
            ("update", "current", "InstallError", 0, WingetOutcome.NoUpdate),
            ("update", "absent", "Ok", 3, WingetOutcome.Failed),
            ("uninstall", "absent", "UninstallError", 0, WingetOutcome.AlreadyAbsent)
        };
        using var session = WingetClient.Session.OpenWithModule(mock);
        var wrong = new List<string>();
        var sw = Stopwatch.StartNew();
        foreach (var c in cases)
        {
            Environment.SetEnvironmentVariable(MockStateVariable, c.State);
            Environment.SetEnvironmentVariable(MockResultVariable, c.Result);
            var run = await session.RunAsync(c.Action, "Sample.App");
            if (run.Code != c.Code || run.Outcome != c.Outcome)
                wrong.Add($"{c.Action} {c.State} {c.Result}: exit {run.Code} {run.Outcome}, expected {c.Code} {c.Outcome} ({run.ErrorText})");
        }
        DfCheck(area, wrong.Count == 0, wrong.Count == 0
            ? $"all {cases.Length} AppDeploy cases give the expected exit code and result ({sw.Elapsed.TotalSeconds:N1} s): repair/install/update/uninstall 0, failures 3, reboot 3010, already installed / no update / already absent 0"
            : string.Join("; ", wrong));

        Environment.SetEnvironmentVariable(MockStateVariable, "absent");
        Environment.SetEnvironmentVariable(MockResultVariable, "Ok");
        var scoped = await session.RunAsync("install", "Sample.App", "de-DE", "User");
        DfCheck(area, scoped.Code == 0 && scoped.Output.Contains("mock locale=de-DE scope=User"), "the language and scope reach the module: " + scoped.DataLines.FirstOrDefault());
        var repairScoped = await session.RunAsync("repair", "Sample.App", "de-DE", "User");
        Info(area, $"repair with a language and scope set: exit {repairScoped.Code} (the worker passes neither to Repair; state absent, so 3 is expected)");

        Environment.SetEnvironmentVariable(MockStateVariable, "older");
        var batch = await session.RunAsync("update-batch", "Sample.App;Sample.App");
        Environment.SetEnvironmentVariable(MockStateVariable, "reboot");
        var batchReboot = await session.RunAsync("update-batch", "Sample.App");
        Environment.SetEnvironmentVariable(MockStateVariable, "older");
        Environment.SetEnvironmentVariable(MockResultVariable, "InstallError");
        var batchFail = await session.RunAsync("update-batch", "Sample.App");
        DfCheck(area, batch.Code == 0 && batchReboot.Code == 3010 && batchFail.Code == 3,
            $"update-batch (the weekly run): {batch.Code} done, {batchReboot.Code} restart needed, {batchFail.Code} failed ({batchFail.ErrorText})");

        // One package throwing does not stop the rest of the weekly batch; the failure is reported at the end.
        Environment.SetEnvironmentVariable(MockStateVariable, "older");
        Environment.SetEnvironmentVariable(MockResultVariable, "Ok");
        var batchMixed = await session.RunAsync("update-batch", "Throw.App;Sample.App");
        DfCheck(area, batchMixed.Code == 3 && batchMixed.Output.Contains("update Sample.App succeeded.") && batchMixed.ErrorText.Contains("Throw.App"),
            $"update-batch keeps going past a package that throws: Sample.App updated, exit {batchMixed.Code} ({batchMixed.ErrorText})");

        // An error before any action (here: the module cannot be imported) still exits 3.
        using (var broken = WingetClient.Session.OpenWithModule(Path.Combine(InstallerTestRoot, "no-such-module")))
        {
            var early = await broken.RunAsync("install", "Sample.App");
            DfCheck(area, early.Code == 3 && early.Outcome == WingetOutcome.Failed, $"an error in the worker's prelude exits {early.Code}: {early.ErrorText}");
        }
        // Exit 1 is "not detected" only for detect; from an install, update, repair or uninstall it is a failure.
        var oneFromInstall = new WingetRun(1, "", "") { Action = "install" };
        var oneFromDetect = new WingetRun(1, "", "") { Action = "detect" };
        DfCheck(area, oneFromInstall.Outcome == WingetOutcome.Failed && !oneFromInstall.IsSuccess && oneFromDetect.Outcome == WingetOutcome.NotDetected,
            $"exit 1: install → {oneFromInstall.Outcome}, detect → {oneFromDetect.Outcome}");

        Environment.SetEnvironmentVariable(MockStateVariable, "older");
        var inventory = await session.RunAsync("inventory", "");
        var parsed = WingetClient.ParseInventory(inventory);
        DfCheck(area, inventory.Code == 0 && parsed.Count == 2 && parsed[0] is { Id: "Sample.App", UpdateAvailable: true, AvailableVersion: "2.0", FromWinget: true } && !parsed[1].FromWinget,
            $"inventory parses: {string.Join("; ", parsed.Select(p => $"{p.Id} {p.InstalledVersion}→{p.AvailableVersion} {(p.FromWinget ? "winget" : "local")}"))}");
        var search = WingetClient.ParseSearch(await session.RunAsync("search", "sample"));
        DfCheck(area, search.Count == 1 && search[0].Id == "Sample.App" && search[0].Version == "2.0", "search parses: " + string.Join(", ", search.Select(s => s.Id + " " + s.Version)));

        Environment.SetEnvironmentVariable(MockStateVariable, "absent");
        var detect = await session.RunAsync("detect", "Sample.App");
        DfCheck(area, detect.Code == WingetRun.NotDetectedCode && detect.Outcome == WingetOutcome.NotDetected, $"detect on an absent package exits {detect.Code} (not detected)");

        Environment.SetEnvironmentVariable(MockStateVariable, null);
        Environment.SetEnvironmentVariable(MockResultVariable, null);
    }

    // ------------------------------------------------------------------ the real module, read-only
    private static async Task InstallerLiveAsync(MainViewModel vm, CatalogStore? store)
    {
        const string area = "Installer · live (read-only)";
        if (!WingetClient.IsAvailable)
        {
            Skip(area, "Windows PowerShell 5.1 is not on this PC");
            return;
        }
        using var session = WingetClient.Session.Open();
        var sw = Stopwatch.StartNew();
        var inventory = await session.RunAsync("inventory", "", timeout: TimeSpan.FromMinutes(5));
        if (inventory.Code != 0)
        {
            Skip(area, $"the WinGet inventory could not be read (exit {inventory.Code}): {inventory.ErrorText}");
            return;
        }
        var installed = WingetClient.ParseInventory(inventory);
        var fromWinget = installed.Count(p => p.FromWinget);
        var updates = installed.Count(p => p.UpdateAvailable && p.FromWinget);
        DfCheck(area, installed.Count > 0, $"inventory through the embedded module: {installed.Count} package(s), {fromWinget} from the winget source, {updates} with an update, in {sw.Elapsed.TotalSeconds:N1} s");

        sw.Restart();
        var search = await session.RunAsync("search", "7zip", timeout: TimeSpan.FromMinutes(3));
        if (search.Code != 0)
            Skip(area, $"the online search did not run (exit {search.Code}): {search.ErrorText}");
        else
        {
            var hits = WingetClient.ParseSearch(search);
            DfCheck(area, hits.Any(h => h.Id == "7zip.7zip"), $"online search \"7zip\": {hits.Count} result(s) in {sw.Elapsed.TotalSeconds:N1} s, 7zip.7zip {(hits.Any(h => h.Id == "7zip.7zip") ? "found" : "missing")}");
        }

        // How often Uninstall can hand the app to the Uninstaller with its row ticked, on this PC.
        var software = vm.Profile is not null ? UninstallerService.FromProfile(vm.Profile) : UninstallerService.Collect();
        var matches = installed.Select(p => UninstallMatcher.Match(p, software, store)).ToList();
        var matched = matches.Count(m => m.Item is not null);
        var byRule = matches.Where(m => m.Item is not null).GroupBy(m => m.Rule).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}");
        var wingetMatched = matches.Count(m => m.Item is not null && m.Package.FromWinget);
        Info(area, $"Uninstaller hand-off: {matched} of {installed.Count} installed packages ({Percent(matched, installed.Count)}) match an Uninstaller row; " +
                   $"{wingetMatched} of {fromWinget} winget-source packages ({Percent(wingetMatched, fromWinget)}). By rule: {string.Join(", ", byRule)}. Uninstaller list: {software.Count} entries");
        var unmatched = matches.Where(m => m.Item is null).Select(m => m.Package.Id).ToList();
        if (unmatched.Count > 0) Info(area, $"no Uninstaller row for {unmatched.Count}: {string.Join(", ", unmatched.Take(25))}" + (unmatched.Count > 25 ? " …" : ""));
        var wrongHive = matches.Where(m => m.Item is not null && m.Rule == UninstallMatcher.RuleKey &&
                                           m.Package.Id.StartsWith(@"ARP\Machine\", StringComparison.OrdinalIgnoreCase) != m.Item.RegistryKey.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase)).ToList();
        DfCheck(area, wrongHive.Count == 0, $"Apps & features key matches land in the right hive ({wrongHive.Count} do not)");
    }

    private static string Percent(int part, int whole) => whole == 0 ? "—" : $"{100.0 * part / whole:N0}%";

    // ------------------------------------------------------------------ auto-update (Task Scheduler skipped, isolated folders)
    private static void InstallerAutoUpdate(bool elevated)
    {
        const string area = "Installer · auto-update";
        var bin = Path.Combine(InstallerTestRoot, "bin");
        Directory.CreateDirectory(bin);
        var fakeExe = Path.Combine(bin, "DeviceAdvisor.exe");
        File.WriteAllBytes(fakeExe, Encoding.ASCII.GetBytes("MZ stand-in for the self-test; never run " + Guid.NewGuid()));
        AutoUpdateManager.SourceExeOverride = fakeExe;
        const AutoUpdateScope user = AutoUpdateScope.User;

        // An administrator account that is not elevated cannot start Device Advisor from a task (it asks for
        // elevation, error 740), so the per-user task is refused there; the rest runs as a standard account would.
        Info(area, "this account: " + (AutoUpdateManager.IsLimitedAdmin ? "an administrator, not elevated (the per-user task is refused here)" : elevated ? "elevated" : "a standard user"));
        AutoUpdateManager.LimitedAdminOverride = true;
        var limited = AutoUpdateManager.TurnOn(user, null);
        DfCheck(area, !limited.Ok && limited.Message.Contains("administrator") && !File.Exists(AutoUpdateManager.StagedExe(user)) && !AutoUpdateManager.Load(user).Enabled,
            "an administrator account that is not elevated is told to restart as administrator, nothing staged: " + limited.Message);
        AutoUpdateManager.LimitedAdminOverride = false;

        // Settings round trip.
        var s = new AutoUpdateSettings { Enabled = false, AllApps = false, Included = { "A.One", "B.Two" }, Excluded = { "C.Three" }, Day = "Tuesday", Time = "07:30", LastRun = "x", LastResult = "y", LastCode = 3010 };
        AutoUpdateManager.Save(user, s);
        var back = AutoUpdateManager.Load(user);
        var json = File.ReadAllText(AutoUpdateManager.SettingsFile(user));
        DfCheck(area, back.Included.SequenceEqual(s.Included) && back.Excluded.SequenceEqual(s.Excluded) && back.Day == "Tuesday" && back.Time == "07:30" && back.LastCode == 3010 && json.Contains("\"allApps\""),
            "autoupdate.json round-trips (camelCase): " + AutoUpdateManager.SettingsFile(user));
        File.WriteAllText(AutoUpdateManager.SettingsFile(user), "{\"enabled\":true,\"day\":\"Funday\",\"time\":\"25:99\"}");
        var fixedUp = AutoUpdateManager.Load(user);
        DfCheck(area, fixedUp.Enabled && fixedUp.Day == "Sunday" && fixedUp.Time == "12:00" && fixedUp.Included.Count == 0, "a bad day or time falls back to Sunday 12:00");
        File.Delete(AutoUpdateManager.SettingsFile(user));
        Directory.Delete(AutoUpdateManager.Folder(user));

        // Candidates from a fake inventory.
        var inventory = new List<InstalledPackage>
        {
            new() { Id = "A.One", Name = "A", InstalledVersion = "1", AvailableVersion = "2", UpdateAvailable = true, Source = "winget" },
            new() { Id = "B.Two", Name = "B", InstalledVersion = "1", AvailableVersion = "2", UpdateAvailable = true, Source = "winget" },
            new() { Id = "C.Three", Name = "C", InstalledVersion = "1", UpdateAvailable = false, Source = "winget" },
            new() { Id = "D.Local", Name = "D", InstalledVersion = "1", AvailableVersion = "2", UpdateAvailable = true, Source = "" },
            new() { Id = @"ARP\Machine\X64\E", Name = "E", InstalledVersion = "1", AvailableVersion = "2", UpdateAvailable = true, Source = "winget" }
        };
        var every = AutoUpdateManager.PickCandidates(new AutoUpdateSettings { Enabled = true, AllApps = true, Excluded = { "B.Two" } }, inventory);
        var chosen = AutoUpdateManager.PickCandidates(new AutoUpdateSettings { Enabled = true, Included = { "C.Three", "D.Local", "B.Two" } }, inventory);
        var off = AutoUpdateManager.PickCandidates(new AutoUpdateSettings { Enabled = false, AllApps = true }, inventory);
        DfCheck(area, every.SequenceEqual(new[] { "A.One" }) && chosen.SequenceEqual(new[] { "B.Two" }) && off.Count == 0,
            $"the cycle picks: every app minus excluded → {string.Join(",", every)}; chosen → {string.Join(",", chosen)}; off → none (no update, local and invalid IDs never)");

        // The task definitions (Task Scheduler COM; nothing is registered here).
        var plan = AutoUpdateManager.PlanTask(user, new AutoUpdateSettings { Day = "Wednesday", Time = "18:30" }, @"C:\x\DeviceAdvisor.exe");
        var machinePlan = AutoUpdateManager.PlanTask(AutoUpdateScope.Machine, new AutoUpdateSettings(), @"C:\x\DeviceAdvisor.exe");
        DfCheck(area, plan.Name.StartsWith(AutoUpdateManager.UserTaskPrefix + "-") && plan.Name != machinePlan.Name && plan.DaysOfWeek == 8 && plan.StartBoundary.EndsWith("T18:30:00") &&
                      plan.Exe == @"C:\x\DeviceAdvisor.exe" && plan.Arguments == AutoUpdateManager.RunVerb && plan.UserId is null && plan.LogonType == 3 && plan.RunLevel == 0 &&
                      machinePlan.UserId == "SYSTEM" && machinePlan.LogonType == 5 && machinePlan.RunLevel == 0 && machinePlan.DaysOfWeek == 1 && machinePlan.StartBoundary.EndsWith("T12:00:00") &&
                      new[] { plan, machinePlan }.All(p => p.StartWhenAvailable && !p.DisallowStartIfOnBatteries && !p.StopIfGoingOnBatteries && p.ExecutionTimeLimit == "PT4H"),
            $"task definitions: user \"{plan.Name}\" weekly (Wednesday = {plan.DaysOfWeek}) from {plan.StartBoundary}, this account, no elevation; machine \"{machinePlan.Name}\" as SYSTEM, Sunday 12:00; " +
            "both start when available after a missed run, run on battery, stop after 4 hours");

        // The same definitions built by the real Task Scheduler, read back as XML; nothing is registered, run or deleted.
        try
        {
            string xUser = AutoUpdateManager.DefinitionXml(plan), xMachine = AutoUpdateManager.DefinitionXml(machinePlan);
            bool Has(string xml, string tag, string value) => Regex.IsMatch(xml, $"<{tag}>\\s*{Regex.Escape(value)}\\s*</{tag}>");
            var common = new[] { xUser, xMachine }.All(x => Has(x, "StartWhenAvailable", "true") && Has(x, "DisallowStartIfOnBatteries", "false") &&
                                                         Has(x, "StopIfGoingOnBatteries", "false") && Has(x, "ExecutionTimeLimit", "PT4H") &&
                                                         x.Contains("<ScheduleByWeek>") && Has(x, "WeeksInterval", "1") && Has(x, "Command", @"C:\x\DeviceAdvisor.exe") &&
                                                         Has(x, "Arguments", AutoUpdateManager.RunVerb) && Has(x, "MultipleInstancesPolicy", "IgnoreNew") && !x.Contains("HighestAvailable"));
            // The user task's principal (this account, interactive token) is given at registration; SYSTEM's logon type is implied by its SID.
            DfCheck(area, common && xUser.Contains("<Wednesday />") && !xUser.Contains("<UserId>") && Has(xUser, "StartBoundary", plan.StartBoundary) &&
                          xMachine.Contains("<Sunday />") && (Has(xMachine, "UserId", "S-1-5-18") || Has(xMachine, "UserId", "SYSTEM")) && Has(xMachine, "RunLevel", "LeastPrivilege"),
                "Task Scheduler builds both definitions as planned (XML read back, nothing registered): weekly on the day, start when available, no battery conditions, PT4H, " +
                "one instance at a time, machine as SYSTEM (S-1-5-18) with least privilege, no highest privileges in either");
            var missing = "DeviceAdvisor-SelfTest-" + Guid.NewGuid().ToString("N");
            DfCheck(area, AutoUpdateManager.ReportsNotFound(missing), "a task that does not exist is reported as not found by its HRESULT, not by message text (read-only lookup)");
        }
        catch (Exception ex)
        {
            Fail(area, "Task Scheduler definition check: " + ex.GetType().Name + ": " + ex.Message);
        }

        // The trigger starts at the next occurrence, never earlier today (start-when-available would run it at once).
        var wed1900 = new DateTime(2026, 12, 16, 19, 0, 0); // a Wednesday
        var nexts = new[]
        {
            AutoUpdateManager.NextOccurrence("Wednesday", "18:30", wed1900), AutoUpdateManager.NextOccurrence("Wednesday", "18:30", wed1900.AddHours(-1)),
            AutoUpdateManager.NextOccurrence("Wednesday", "18:30", new DateTime(2026, 12, 16, 18, 30, 0)), AutoUpdateManager.NextOccurrence("Sunday", "12:00", wed1900)
        };
        var expectedNext = new[] { new DateTime(2026, 12, 23, 18, 30, 0), new DateTime(2026, 12, 16, 18, 30, 0), new DateTime(2026, 12, 23, 18, 30, 0), new DateTime(2026, 12, 20, 12, 0, 0) };
        var plannedLate = AutoUpdateManager.PlanTask(user, new AutoUpdateSettings { Day = "Wednesday", Time = "18:30" }, @"C:\x\DeviceAdvisor.exe", wed1900);
        DfCheck(area, nexts.SequenceEqual(expectedNext) && plannedLate.StartBoundary == "2026-12-23T18:30:00",
            "the start boundary is the next occurrence: Wednesday 18:30 set at 19:00 that Wednesday starts the week after (" + plannedLate.StartBoundary +
            "), set at 18:00 starts that day; Sunday from a Wednesday is that Sunday");

        // Dates are written in the invariant (Gregorian) calendar whatever the user's culture: th-TH would say 2569.
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("th-TH");
            var thai = AutoUpdateManager.PlanTask(user, new AutoUpdateSettings { Day = "Monday", Time = "07:15" }, @"C:\x\DeviceAdvisor.exe", wed1900);
            AutoUpdateManager.RecordRun(user, "culture check", 0);
            var lastRun = AutoUpdateManager.Load(user).LastRun;
            DfCheck(area, thai.StartBoundary == "2026-12-21T07:15:00" && Regex.IsMatch(lastRun, @"\A20\d\d-\d\d-\d\d \d\d:\d\d:\d\d\z"),
                $"under th-TH the start boundary is {thai.StartBoundary} and the last run {lastRun} (Gregorian, invariant separators)");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }

        // Per-user task names carry the account SID; a name another account holds gets a plain message.
        using (var me = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            var denied = AutoUpdateManager.RegistrationFailure(plan, new UnauthorizedAccessException("Access is denied."));
            var deniedCom = AutoUpdateManager.RegistrationFailure(plan, new System.Runtime.InteropServices.COMException("Access is denied.", unchecked((int)0x80070005)));
            DfCheck(area, AutoUpdateManager.UserTaskName == AutoUpdateManager.UserTaskPrefix + "-" + me.User?.Value && denied.Contains("already exists") && deniedCom == denied &&
                          AutoUpdateManager.RegistrationFailure(plan, new InvalidOperationException("other")) == "other",
                $"the per-user task is \"{AutoUpdateManager.UserTaskName}\" (account SID, not the user name); access denied on it says: {denied}");
        }

        // Test mode is in-process only: the old environment variables do nothing (an elevated process inherits them
        // from HKCU\Environment, which the user can write). Read-only: only paths and flags are looked at.
        var testFolder = InstallerTestMode.Folder!;
        try
        {
            InstallerTestMode.Leave();
            Environment.SetEnvironmentVariable("DEVICEADVISOR_AUTOUPDATE_DIR", Path.Combine(InstallerTestRoot, "planted"));
            Environment.SetEnvironmentVariable("DEVICEADVISOR_SKIP_SCHTASKS", "1");
            Environment.SetEnvironmentVariable("DEVICEADVISOR_WINGET_READONLY", "1");
            var realMachine = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AutoUpdateManager.MachineFolderName);
            DfCheck(area, AutoUpdateManager.MachineFolder == realMachine && !AutoUpdateManager.SkipSchtasks && !WingetClient.ReadOnlyMode,
                $"outside the self-test and --screenshots the old variables are ignored: the machine folder stays {realMachine}, Task Scheduler is not skipped");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEVICEADVISOR_AUTOUPDATE_DIR", null);
            Environment.SetEnvironmentVariable("DEVICEADVISOR_SKIP_SCHTASKS", null);
            Environment.SetEnvironmentVariable("DEVICEADVISOR_WINGET_READONLY", null);
            InstallerTestMode.Enter(testFolder);
        }
        if (!AutoUpdateManager.SkipSchtasks || !IsUnderTestRoot(AutoUpdateManager.MachineFolder)) throw new InvalidOperationException("The Installer test mode did not come back on.");

        // While off, the choices live in the drafts (apps.json; here the test folder), never in an AutoUpdate folder.
        var draftSchedule = AutoUpdateManager.SetSchedule(user, "Thursday", "06:00");
        var draftExclude = AutoUpdateManager.Exclude(user, new[] { "Z.Draft" });
        var draft = AutoUpdateManager.Load(user);
        DfCheck(area, draftSchedule.Ok && draftExclude.Ok && draft is { Enabled: false, Day: "Thursday", Time: "06:00" } && !Directory.Exists(AutoUpdateManager.Folder(user)),
            $"with auto-update off, the schedule and lists are kept as choices ({AutoUpdateManager.ScheduleText(draft)}) and no AutoUpdate folder is created");
        var machineDraft = AutoUpdateManager.SetSchedule(AutoUpdateScope.Machine, "Monday", "05:00");
        DfCheck(area, machineDraft.Ok && AutoUpdateManager.Load(AutoUpdateScope.Machine).Day == "Monday" && !Directory.Exists(AutoUpdateManager.MachineFolder),
            "the machine-wide schedule is kept the same way while off: the machine folder is not created");

        // Registration, user scope, with the Task Scheduler skipped and a stand-in exe.
        var on = AutoUpdateManager.TurnOn(user, null);
        var staged = AutoUpdateManager.StagedExe(user);
        var afterOn = AutoUpdateManager.Load(user);
        DfCheck(area, on.Ok && File.Exists(staged) && File.ReadAllBytes(staged).SequenceEqual(File.ReadAllBytes(fakeExe)) && afterOn.Enabled && afterOn.AllApps && afterOn.TaskExe == staged && AutoUpdateManager.TaskExists(user),
            "turn on (every app): " + on.Message);
        var reschedule = AutoUpdateManager.SetSchedule(user, "Friday", "09:00");
        var invalid = AutoUpdateManager.SetSchedule(user, "Friday", "9am");
        var afterSchedule = AutoUpdateManager.Load(user);
        DfCheck(area, reschedule.Ok && !invalid.Ok && afterSchedule.Day == "Friday" && afterSchedule.Time == "09:00" && afterSchedule.Enabled,
            $"the schedule changes and re-registers ({AutoUpdateManager.ScheduleText(afterSchedule)}); \"9am\" is refused");
        var exclude = AutoUpdateManager.Exclude(user, new[] { "A.One" });
        var described = AutoUpdateManager.Describe(AutoUpdateManager.Load(user), "A.One");
        var include = AutoUpdateManager.Include(user, new[] { "A.One" });
        var describedAgain = AutoUpdateManager.Describe(AutoUpdateManager.Load(user), "A.One");
        DfCheck(area, exclude.Ok && include.Ok && described == "Excluded" && describedAgain == "On", $"exclude then include again: {described} → {describedAgain}");
        var turnOff = AutoUpdateManager.TurnOff(user);
        var afterOff = AutoUpdateManager.Load(user);
        DfCheck(area, turnOff.Ok && !File.Exists(staged) && !afterOff.Enabled && afterOff.Day == "Friday" && afterOff.TaskExe.Length == 0,
            "turn off removes the staged copy, keeps the schedule: " + turnOff.Message);

        var chosenOn = AutoUpdateManager.TurnOn(user, new[] { "B.Two" });
        var chosenState = AutoUpdateManager.Load(user);
        var lastOut = AutoUpdateManager.Exclude(user, new[] { "B.Two" });
        DfCheck(area, chosenOn.Ok && !chosenState.AllApps && chosenState.Included.SequenceEqual(new[] { "B.Two" }) && !AutoUpdateManager.Load(user).Enabled && lastOut.Message.Contains("turned off"),
            "chosen apps only: taking the last one out turns auto-update off");

        AutoUpdateManager.RecordRun(user, "self-test run", 0);
        var recorded = AutoUpdateManager.Load(user);
        DfCheck(area, recorded.LastResult == "self-test run" && recorded.LastCode == 0 && recorded.LastRun.Length > 0, "a Run now result is recorded as the last run");

        // Staging reads the running image, never just a path.
        if (Environment.ProcessPath is { } self)
        {
            using var running = new FileStream(self, FileMode.Open, FileAccess.Read, FileShare.Read);
            var (match, handlePath, imagePath) = AutoUpdateManager.IsRunningImage(running.SafeFileHandle);
            DfCheck(area, match, $"the running exe, opened with read sharing only, is recognised as the running image ({handlePath})");
            var other = Path.Combine(bin, "other.exe");
            File.WriteAllBytes(other, Encoding.ASCII.GetBytes("MZ another file"));
            string? refused = null;
            try
            {
                using var _ = AutoUpdateManager.OpenSourceImage(other);
            }
            catch (InvalidOperationException ex)
            {
                refused = ex.Message;
            }
            DfCheck(area, refused is not null, "any other file is refused for staging: " + refused);

            // The staging path itself with no stand-in: the real running exe opens and passes (read-only; nothing is copied).
            var stand = AutoUpdateManager.SourceExeOverride;
            AutoUpdateManager.SourceExeOverride = null;
            try
            {
                using var real = AutoUpdateManager.OpenSourceImage(self);
                DfCheck(area, real.CanRead && real.Length > 0 && AutoUpdateManager.IsRunningImage(real.SafeFileHandle).Match,
                    $"with no stand-in, the real exe ({self}) opens for staging and is confirmed as the running image");
            }
            catch (Exception ex)
            {
                Fail(area, "the real running exe was not accepted for staging: " + ex.Message);
            }
            finally
            {
                AutoUpdateManager.SourceExeOverride = stand;
            }
        }

        // "Installed" (run in place) needs more than a Program Files path: the exe and its folders must be safe from
        // other accounts, or a copy is staged.
        var weak = Path.Combine(bin, "weak.exe");
        File.WriteAllBytes(weak, Encoding.ASCII.GetBytes("MZ weak"));
        var weakAcl = new FileInfo(weak).GetAccessControl();
        weakAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        new FileInfo(weak).SetAccessControl(weakAcl);
        var weakProblems = AutoUpdateManager.CheckFile(weak);
        var defender = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Windows Defender\MpCmdRun.exe");
        var defenderProblems = File.Exists(defender) ? AutoUpdateManager.CheckInstalledExe(defender) : null;
        DfCheck(area, weakProblems.Any(p => p.Contains("can change it")) && AutoUpdateManager.CheckInstalledExe(weak).Count > 0 && defenderProblems is null or { Count: 0 },
            $"an exe other accounts can change is refused as an installed copy ({weakProblems.FirstOrDefault()}); a protected one under Program Files passes" +
            (defenderProblems is null ? " (not checked: no stand-in)" : $" ({defender})"));

        // A staged copy the weekly run is using is left for next time; the change still goes through.
        var inUseOn = AutoUpdateManager.TurnOn(user, null);
        File.WriteAllBytes(fakeExe, Encoding.ASCII.GetBytes("MZ newer stand-in " + Guid.NewGuid()));
        ActionResult inUse;
        using (new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read))
            inUse = AutoUpdateManager.SetSchedule(user, "Saturday", "10:00");
        var replaced = AutoUpdateManager.SetSchedule(user, "Saturday", "11:00");
        DfCheck(area, inUseOn.Ok && inUse.Ok && inUse.Message.Contains("in use") && replaced.Ok && File.ReadAllBytes(staged).SequenceEqual(File.ReadAllBytes(fakeExe)),
            "a staged copy in use is left for the next refresh (no error), and replaced once free: " + inUse.Message);

        // Switching to an installed copy removes the staged one (the task then runs the copy under Program Files).
        var installedExe = new[] { @"Windows Defender\MpCmdRun.exe", @"Windows NT\Accessories\wordpad.exe", @"Internet Explorer\iexplore.exe", @"Windows Mail\wab.exe" }
            .Select(p => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), p)).FirstOrDefault(File.Exists);
        if (installedExe is not null)
        {
            AutoUpdateManager.SourceExeOverride = installedExe;
            var switched = AutoUpdateManager.SetSchedule(user, "Saturday", "12:00");
            DfCheck(area, switched.Ok && !File.Exists(staged) && AutoUpdateManager.Load(user).TaskExe == installedExe,
                $"switching to an installed copy points the task at it and removes the stale staged copy ({installedExe}; nothing is run): " + switched.Message);
            AutoUpdateManager.SourceExeOverride = fakeExe;
        }
        else Skip(area, "switching to an installed copy: no stand-in exe under Program Files to point at");
        AutoUpdateManager.TurnOff(user);

        // A development build (DeviceAdvisor.dll beside it) is never staged.
        File.WriteAllText(Path.Combine(bin, "DeviceAdvisor.dll"), "x");
        var dev = AutoUpdateManager.TurnOn(user, null);
        File.Delete(Path.Combine(bin, "DeviceAdvisor.dll"));
        DfCheck(area, !dev.Ok && dev.Message.Contains("development build") && !File.Exists(staged), "a development build is refused: " + dev.Message);
        AutoUpdateManager.TurnOff(user);

        // The machine scope belongs to an elevated Device Advisor.
        if (!elevated)
        {
            var machine = AutoUpdateManager.TurnOn(AutoUpdateScope.Machine, null);
            DfCheck(area, !machine.Ok && machine.Message.Contains("elevated") && !Directory.Exists(AutoUpdateManager.Folder(AutoUpdateScope.Machine)),
                "standard user: the machine-wide auto-update cannot be turned on: " + machine.Message);
            DfCheck(area, AutoUpdateManager.ActiveScope == AutoUpdateScope.User, "standard user: the page manages the per-user task");
        }
        else
        {
            var machine = AutoUpdateManager.TurnOn(AutoUpdateScope.Machine, null);
            var problems = AutoUpdateManager.CheckFolder(AutoUpdateManager.MachineFolder);
            DfCheck(area, machine.Ok && problems.Count == 0 && File.Exists(AutoUpdateManager.StagedExe(AutoUpdateScope.Machine)),
                "elevated: the machine-wide auto-update registers (Task Scheduler skipped) with a staged copy in a protected folder" + (problems.Count > 0 ? ": " + string.Join("; ", problems) : ""));
            AutoUpdateManager.TurnOff(AutoUpdateScope.Machine);
        }
        AutoUpdateManager.SourceExeOverride = null;
        AutoUpdateManager.LimitedAdminOverride = null;
    }

    private static void InstallerAcl(bool elevated)
    {
        const string area = "Installer · machine folder";
        var aclRoot = Path.Combine(InstallerTestRoot, "acl");
        Directory.CreateDirectory(aclRoot);
        using var me = WindowsIdentity.GetCurrent();
        var machine = AutoUpdateManager.MachineFolder;
        DfCheck(area, IsUnderTestRoot(machine) && machine.EndsWith(Path.Combine("ProgramFiles", AutoUpdateManager.MachineFolderName)),
            $"the machine folder is \"{AutoUpdateManager.MachineFolderName}\" under Program Files (here under the test folder: {machine})");

        // This account stands in for Administrators, so a folder made here can pass the check.
        AutoUpdateManager.TestTrustee = me.User;
        try
        {
            // Created afresh: owner set in the security descriptor, inheritance off, Administrators (here: this account)
            // and SYSTEM full control, Users read and execute.
            if (Directory.Exists(machine) && !elevated) Fail(area, "the machine folder already exists in the test folder");
            AutoUpdateManager.EnsureMachineFolder();
            var sec = new DirectoryInfo(machine).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            var rules = sec.GetAccessRules(true, true, typeof(NTAccount)).Cast<FileSystemAccessRule>().Select(r => $"{r.IdentityReference} {r.FileSystemRights}").ToList();
            DfCheck(area, AutoUpdateManager.CheckFolder(machine).Count == 0 && sec.AreAccessRulesProtected,
                $"created with owner {sec.GetOwner(typeof(NTAccount))}, inheritance off: {string.Join(", ", rules)}");

            // Device Advisor's own files go, by name; anything else stays, and so does the folder.
            File.WriteAllText(Path.Combine(machine, AutoUpdateManager.StagedExeName), "MZ stand-in");
            File.WriteAllText(Path.Combine(machine, AutoUpdateManager.SettingsName), "{}");
            File.WriteAllText(Path.Combine(machine, AutoUpdateManager.ActionsLogName), "x");
            Directory.CreateDirectory(Path.Combine(machine, "logs"));
            File.WriteAllText(Path.Combine(machine, "logs", "DeviceAdvisor-2026-12-17.log"), "x");
            File.WriteAllText(Path.Combine(machine, "foreign.txt"), "not Device Advisor's");
            var notes = new List<string>();
            AutoUpdateManager.RemoveOwnFiles(machine, requireTrusted: true, notes);
            var ownGone = !File.Exists(Path.Combine(machine, AutoUpdateManager.StagedExeName)) && !File.Exists(Path.Combine(machine, AutoUpdateManager.SettingsName)) &&
                          !File.Exists(Path.Combine(machine, AutoUpdateManager.ActionsLogName)) && !Directory.Exists(Path.Combine(machine, "logs"));
            DfCheck(area, ownGone && File.Exists(Path.Combine(machine, "foreign.txt")) && Directory.Exists(machine) && notes.Count == 1,
                "removal deletes Device Advisor's own files by name and the empty logs folder; a file it did not make stays, and so does the folder: " + string.Join("; ", notes));

            // A logs folder that is a junction is removed itself, never followed.
            var elsewhere = Path.Combine(aclRoot, "elsewhere");
            Directory.CreateDirectory(elsewhere);
            File.WriteAllText(Path.Combine(elsewhere, "someone-elses.log"), "x");
            if (MakeJunction(Path.Combine(machine, "logs"), elsewhere))
            {
                File.Delete(Path.Combine(machine, "foreign.txt"));
                notes.Clear();
                AutoUpdateManager.RemoveOwnFiles(machine, requireTrusted: true, notes);
                DfCheck(area, File.Exists(Path.Combine(elsewhere, "someone-elses.log")) && !Directory.Exists(machine) && notes.Count == 0,
                    "a logs junction is removed without touching what it points to; the empty folder then goes (non-recursively)");
            }
            else Skip(area, "a junction could not be created for the logs check");
            if (Directory.Exists(machine)) Fail(area, "the machine folder is still there: " + string.Join("; ", Directory.EnumerateFileSystemEntries(machine)));

            // An existing folder that fails the check is refused and left exactly as it is: never re-secured or cleaned.
            Directory.CreateDirectory(machine);
            var planted = new DirectoryInfo(machine).GetAccessControl();
            planted.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(machine).SetAccessControl(planted);
            File.WriteAllText(Path.Combine(machine, AutoUpdateManager.StagedExeName), "MZ planted");
            var before = new DirectoryInfo(machine).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All);
            string? refused = null;
            try
            {
                AutoUpdateManager.EnsureMachineFolder();
            }
            catch (UnauthorizedAccessException ex)
            {
                refused = ex.Message;
            }
            var after = new DirectoryInfo(machine).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All);
            notes.Clear();
            AutoUpdateManager.RemoveOwnFiles(machine, requireTrusted: true, notes);
            DfCheck(area, refused is not null && before == after && File.Exists(Path.Combine(machine, AutoUpdateManager.StagedExeName)) && notes.Count == 1,
                "a folder that is already there with inherited, user-writable permissions is refused, its permissions unchanged, its files untouched (also by removal): " + refused);
            File.Delete(Path.Combine(machine, AutoUpdateManager.StagedExeName));
            Directory.Delete(machine);

            // A junction in its place: refused, never followed.
            var target = Path.Combine(aclRoot, "target");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, AutoUpdateManager.StagedExeName), "MZ someone else's");
            var targetBefore = new DirectoryInfo(target).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All);
            if (MakeJunction(machine, target))
            {
                string? linkRefused = null;
                try
                {
                    AutoUpdateManager.EnsureMachineFolder();
                }
                catch (UnauthorizedAccessException ex)
                {
                    linkRefused = ex.Message;
                }
                notes.Clear();
                AutoUpdateManager.RemoveOwnFiles(machine, requireTrusted: true, notes);
                var targetAfter = new DirectoryInfo(target).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All);
                DfCheck(area, linkRefused is not null && linkRefused.Contains("link") && targetBefore == targetAfter && File.Exists(Path.Combine(target, AutoUpdateManager.StagedExeName)) && notes.Count == 1,
                    "a junction in its place is refused; the folder it points to keeps its permissions and files, removal included: " + linkRefused);
                Directory.Delete(machine);
            }
            else Skip(area, "a junction could not be created for the link check");
        }
        finally
        {
            AutoUpdateManager.TestTrustee = null;
        }

        // The check itself, with nobody standing in for Administrators: a reparse point, a non-administrator owner and a
        // user-writable ACL are each refused.
        var good = Path.Combine(aclRoot, "shaped");
        AutoUpdateManager.TestTrustee = me.User;
        new DirectoryInfo(good).Create(AutoUpdateManager.MachineAcl());
        AutoUpdateManager.TestTrustee = null;
        var ownerProblems = AutoUpdateManager.CheckFolder(good);
        DfCheck(area, ownerProblems.Count >= 1 && ownerProblems.Any(p => p.StartsWith("owned by")),
            "a folder owned by an account that is not Administrators or SYSTEM is refused: " + string.Join("; ", ownerProblems));
        AutoUpdateManager.TestTrustee = me.User;
        var writable = Path.Combine(aclRoot, "user-writable");
        new DirectoryInfo(writable).Create(AutoUpdateManager.MachineAcl());
        var ws = new DirectoryInfo(writable).GetAccessControl();
        ws.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        new DirectoryInfo(writable).SetAccessControl(ws);
        var writableProblems = AutoUpdateManager.CheckFolder(writable);
        var shapedOk = AutoUpdateManager.CheckFolder(good).Count == 0;
        AutoUpdateManager.TestTrustee = null;
        DfCheck(area, shapedOk && writableProblems.Count == 1 && writableProblems[0].Contains("can change it"),
            "the same folder with Users given Modify is refused: " + string.Join("; ", writableProblems));
        var junction = Path.Combine(aclRoot, "junction");
        if (MakeJunction(junction, good))
        {
            var linkProblems = AutoUpdateManager.CheckFolder(junction);
            DfCheck(area, linkProblems.Count == 1 && linkProblems[0].Contains("link"), "a junction is refused, whatever it points to: " + linkProblems[0]);
            Directory.Delete(junction);
        }
        else Skip(area, "a junction could not be created for the reparse-point check");
    }

    private static async Task InstallerHeadlessAsync(bool elevated)
    {
        const string area = "Installer · headless verbs";
        // The cycle with auto-update off returns 0 and starts nothing.
        var scope = AutoUpdateManager.ActiveScope;
        if (AutoUpdateManager.LoadFile(scope) is { Enabled: true })
        {
            Fail(area, "auto-update is on in the test folder, so the cycle was not run");
        }
        else
        {
            var sw = Stopwatch.StartNew();
            var code = await AutoUpdateManager.RunCycleAsync();
            DfCheck(area, code == WingetRun.Ok && sw.ElapsedMilliseconds < 3000,
                $"{AutoUpdateManager.RunVerb} ({AutoUpdateManager.ScopeText(scope)}) with auto-update off exits {code} without starting WinGet ({sw.ElapsedMilliseconds} ms)");
        }

        // The off verb removes Device Advisor's files by name and the folder once empty; something else in it stays.
        var userFolder = AutoUpdateManager.Folder(AutoUpdateScope.User);
        Directory.CreateDirectory(Path.Combine(userFolder, "logs"));
        File.WriteAllText(Path.Combine(userFolder, AutoUpdateManager.StagedExeName), "MZ stand-in");
        File.WriteAllText(Path.Combine(userFolder, AutoUpdateManager.SettingsName), "{}");
        File.WriteAllText(Path.Combine(userFolder, "logs", "DeviceAdvisor-2026-12-17.log"), "x");
        File.WriteAllText(Path.Combine(userFolder, "mine.txt"), "not Device Advisor's");
        var kept = AutoUpdateManager.RemoveEverything();
        var keptOk = File.Exists(Path.Combine(userFolder, "mine.txt")) && !File.Exists(Path.Combine(userFolder, AutoUpdateManager.StagedExeName));
        File.Delete(Path.Combine(userFolder, "mine.txt"));
        var off = AutoUpdateManager.RemoveEverything();
        DfCheck(area, kept == WingetRun.FailureCode && keptOk && off == WingetRun.Ok && !Directory.Exists(userFolder),
            $"{AutoUpdateManager.OffVerb} (what the MSI runs on removal) deletes Device Advisor's files by name, keeps a file it did not make (exit {kept}), and removes the folder once empty (exit {off})");
    }
    // ------------------------------------------------------------------ the page, its blades and the hand-off
    private static async Task InstallerPageAsync(MainViewModel vm, CatalogStore? store, bool elevated)
    {
        const string area = "Installer · page";
        if (vm.AppPage(InstallerPageViewModel.PageKey) is not InstallerPageViewModel page)
        {
            Fail(area, "the page could not be created");
            return;
        }
        if (await Task.WhenAny(page.CatalogReady, Task.Delay(TimeSpan.FromSeconds(60))) != page.CatalogReady || page.Store is null)
        {
            Fail(area, "the catalog did not show within a minute: " + page.StatusChip);
            return;
        }
        store ??= page.Store;
        DfCheck(area, !page.IsRunning, "creating the page starts no WinGet run (it waits until the page is shown)");
        await page.ShowAsync("featured");
        var groups = page.CatalogTab.Table.Rows.Count(r => r.IsGroup);
        var greyed = page.CatalogTab.Table.Items.Where(r => r.Tag is CatalogApp { InWinget: false }).ToList();
        DfCheck(area, page.CatalogTab.Table.ItemCount == store.GetFeatured().Count && groups > 5 && greyed.All(r => !r.IsSelectable && r.DisabledReason?.Contains("Not in WinGet") == true),
            $"Featured: {page.CatalogTab.Table.ItemCount} rows in {groups} groups; {greyed.Count} not in WinGet are greyed with a reason");

        var bigCategory = store.Categories.OrderByDescending(c => store.CategoryTotalCounts[c]).First(c => c != CatalogStore.OtherCategory);
        await page.ShowAsync("category", bigCategory);
        var top = page.CatalogTab.Table.ItemCount;
        var categoryHidden = page.CatalogTab.Table.HiddenColumns.Select(i => page.CatalogTab.Table.Columns[i]).ToList();
        var showAll = page.CatalogTab.Tools.FirstOrDefault(t => t.Label.StartsWith("Show all", StringComparison.Ordinal));
        var sw = Stopwatch.StartNew();
        await page.ShowAsync("category", CatalogStore.OtherCategory, showAll: true);
        var otherMs = sw.ElapsedMilliseconds;
        var otherRows = page.CatalogTab.Table.ItemCount;
        DfCheck(area, top == CatalogStore.TopAppsPerCategory && showAll is not null && otherRows == store.CategoryTotalCounts[CatalogStore.OtherCategory],
            $"{bigCategory}: top {top} with \"{showAll?.Label}\"; Show all in {CatalogStore.OtherCategory}: {otherRows:N0} rows into the table in {otherMs:N0} ms");
        sw.Restart();
        await page.ShowAsync("all");
        DfCheck(area, page.CatalogTab.Table.ItemCount == store.GetAll().Count, $"All: {page.CatalogTab.Table.ItemCount:N0} rows into the table in {sw.ElapsedMilliseconds:N0} ms");
        var allHidden = page.CatalogTab.Table.HiddenColumns.Length;
        await page.SearchAsync("7zip");
        DfCheck(area, page.CurrentMode == "search" && page.CatalogRows.Any(a => a.Id == "7zip.7zip"), $"the search box: \"7zip\" lists {page.CatalogRows.Count} row(s), {page.SearchHint}");
        var searchHidden = page.CatalogTab.Table.HiddenColumns.Length;
        await page.SearchAsync("");
        DfCheck(area, page.CurrentMode == "featured", "clearing the search goes back to Featured");
        var catalogColumns = page.CatalogTab.Table.Columns;
        DfCheck(area, categoryHidden.SequenceEqual(new[] { "Category" }) && allHidden == 0 && searchHidden == 0 && page.CatalogTab.Table.HiddenColumns.Length == 1 &&
                      !catalogColumns.Contains("Silent") && !catalogColumns.Contains("Type"),
            $"catalog columns: {string.Join(", ", catalogColumns)}; Category shows in All and search only, Type and Silent are in the blade");

        // Scope gating on real catalog rows.
        var machineOnly = store.GetAll().FirstOrDefault(a => a.DeclaresMachine && !a.DeclaresUser);
        var userOk = store.GetAll().FirstOrDefault(a => a.DeclaresUser);
        if (machineOnly is not null && userOk is not null)
        {
            var (_, blocked) = page.ScopeFor(machineOnly);
            var (userScope, userBlocked) = page.ScopeFor(userOk);
            if (elevated)
                DfCheck(area, blocked is null && userBlocked is null, $"elevated: {machineOnly.Id} installs {InstallerPageViewModel.ScopeWords(page.ScopeFor(machineOnly).Scope)}, {userOk.Id} {InstallerPageViewModel.ScopeWords(userScope)}");
            else
                DfCheck(area, blocked?.Contains("administrator") == true && userBlocked is null && userScope == "User",
                    $"standard user: machine-only {machineOnly.Id} cannot be ticked (\"{blocked}\"); {userOk.Id} installs for you only");
        }

        // A fake inventory: rows, update gating, matches.
        var fakeSoftware = new List<SoftwareItem>
        {
            new() { Name = "SelfTest Machine App", Publisher = "SelfTest", Version = "1.0", RegistryKey = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\SelfTestMachine" },
            new() { Name = "SelfTest User App", Publisher = "SelfTest", Version = "1.0", RegistryKey = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{11111111-2222-3333-4444-555555555555}", ProductCode = "{11111111-2222-3333-4444-555555555555}" },
            new() { Name = "SelfTest Store App", Publisher = "SelfTest", Version = "1.0", PackageFullName = "SelfTest.Store_1.0.0.0_x64__abcdefghijkl", RegistryKey = @"HKCU\Software\Classes\x" }
        };
        var fakeInstalled = new List<InstalledPackage>
        {
            new() { Id = @"ARP\Machine\X64\SelfTestMachine", Name = "SelfTest Machine App", InstalledVersion = "1.0", Source = "" },
            new() { Id = "SelfTest.UserApp", Name = "SelfTest User App", InstalledVersion = "1.0", AvailableVersion = "2.0", UpdateAvailable = true, Source = "winget" },
            new() { Id = @"MSIX\SelfTest.Store_1.0.0.0_x64__abcdefghijkl", Name = "SelfTest Store App", InstalledVersion = "1.0", Source = "" },
            new() { Id = "SelfTest.Nothing", Name = "Nothing Like It", InstalledVersion = "1.0", AvailableVersion = "1.1", UpdateAvailable = true, Source = "winget" }
        };
        page.SetInventory(fakeInstalled, fakeSoftware);
        page.RebuildAll();
        var rules = fakeInstalled.Select(p => page.MatchFor(p)?.Rule ?? "").ToList();
        DfCheck(area, rules[0] == UninstallMatcher.RuleKey && rules[1] == UninstallMatcher.RuleName && rules[2] == UninstallMatcher.RuleStore && rules[3] == "",
            "hand-off matching: " + string.Join("; ", fakeInstalled.Select((p, i) => p.Id + " → " + (rules[i].Length > 0 ? rules[i] : "no row (WinGet uninstall, after a warning)"))));
        DfCheck(area, page.InstalledTab.Table.ItemCount == 4 && page.UpdatesTab.Table.ItemCount == 2 && page.AutoTab.Table.ItemCount == 2,
            $"tabs from the inventory: Installed {page.InstalledTab.Table.ItemCount}, Updates {page.UpdatesTab.Table.ItemCount}, Auto-update {page.AutoTab.Table.ItemCount} (local entries are left out of the last two)");
        DfCheck(area, page.WingetBlock(fakeInstalled[0])?.Contains("Not from the winget source") == true && page.WingetBlock(fakeInstalled[1]) is null,
            "a local entry cannot be updated or repaired through WinGet; a winget one can");
        Info(area, "Auto-update tab note: " + page.AutoNote().Replace("\n", " | "));

        // The Uninstaller receives the matched rows ticked.
        if (vm.AppPage(UninstallerService.AppKey) is UninstallerPageViewModel un)
        {
            var real = vm.Profile is not null ? UninstallerService.FromProfile(vm.Profile) : new List<SoftwareItem>();
            var pick = real.FirstOrDefault(i => UninstallerService.BlockedReason(i, vm.IsElevated) is null);
            if (pick is not null)
            {
                un.ShowWithTicked(real, new[] { pick }, "self-test");
                var ticked = un.Ticked.Select(t => t.Item.Name).ToList();
                DfCheck(area, ticked.Count == 1 && ticked[0] == pick.Name,
                    $"the hand-off opens the Uninstaller with \"{pick.Name}\" ticked ({ticked.Count} ticked); nothing is run until Uninstall selected");

                // An app installed after the Uninstaller read its list: the hand-off's fresher list is loaded first.
                var newer = new SoftwareItem
                {
                    Name = "Device Advisor self-test entry (not installed)", Publisher = "Device Advisor", Version = "1.0",
                    RegistryKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\DeviceAdvisor.SelfTest.NotInstalled",
                    UninstallString = "\"C:\\DeviceAdvisor-SelfTest-NotInstalled\\uninstall.exe\""
                };
                var withNewer = real.Append(newer).ToList();
                var count = un.ShowWithTicked(withNewer, new[] { newer }, "self-test");
                DfCheck(area, count == 1 && un.Ticked.Single().Item.Name == newer.Name,
                    $"an app missing from the Uninstaller's older list is loaded and ticked ({count} ticked); nothing is run");
                un.Tick(_ => false);
                un.Load(real);
                DfCheck(area, un.ShowWithTicked(real, Array.Empty<SoftwareItem>(), "self-test") == 0, "the stand-in entry is gone again when the real list is loaded back");
            }
            else Skip(area, "the hand-off tick: no Uninstaller entry here can be ticked without administrator rights");
        }
        var fewer = InstallerPageViewModel.HandOffNotice(Array.Empty<string>(), 3, 1);
        var droppedNote = InstallerPageViewModel.HandOffNotice(new[] { "Some App (a local install, not from WinGet)" }, 2, 2);
        DfCheck(area, InstallerPageViewModel.HandOffNotice(Array.Empty<string>(), 2, 2) is null && fewer is not null && fewer.StartsWith("1 of 3") &&
                      droppedNote is not null && droppedNote.Contains("Some App") && !droppedNote.Contains(" of "),
            "after the hand-off the user is told when fewer apps were ticked than asked, and which apps were dropped; nothing when all went through");

        // Blades, in light and dark.
        var original = ThemeService.Current;
        try
        {
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            {
                ThemeService.Apply(theme);
                await page.ShowAsync("featured");
                var withId = page.CatalogTab.Table.Items.First(r => r.Tag is CatalogApp { Id: "7zip.7zip" } || r.Tag is CatalogApp { InWinget: true });
                var withoutId = page.CatalogTab.Table.Items.FirstOrDefault(r => r.Tag is CatalogApp { InWinget: false });
                CheckAppBlade(area + " · " + theme, "CatalogApp", BladeFactory.FromAppRow(vm, page, withId));
                if (withoutId is not null) CheckAppBlade(area + " · " + theme, "CatalogApp", BladeFactory.FromAppRow(vm, page, withoutId));
                CheckAppBlade(area + " · " + theme, "CatalogApp", BladeFactory.CatalogAppBlade(vm, page, store.CreateApp(1, "Mozilla Firefox", "Mozilla.Firefox", null, "")));
                foreach (var row in page.InstalledTab.Table.Items)
                    CheckAppBlade(area + " · " + theme, "InstalledPackage", BladeFactory.FromAppRow(vm, page, row));
                var picker = BladeFactory.InstallerCategoryBlade(vm, page);
                DfCheck(area + " · " + theme, picker.AllActions.Count() == store.Categories.Length + 2, $"the category picker offers Featured, All and {store.Categories.Length} categories");
            }
        }
        finally
        {
            ThemeService.Apply(original);
        }
        // A folded language family: its blade offers the editions, the preferred language picks one, and an installed
        // edition counts as the row being installed.
        var ffRow = store.CreateApp(1, "Mozilla Firefox", "Mozilla.Firefox", null, "");
        var ffFamily = store.Families.Find("Mozilla.Firefox");
        var ffBlade = BladeFactory.CatalogAppBlade(vm, page, ffRow);
        var editions = ffBlade.AllChoices.FirstOrDefault(c => c.Label == "Language edition");
        DfCheck(area, ffFamily is not null && editions is not null && editions.Options.Count == ffFamily.Members.Length,
            $"Mozilla Firefox's blade offers its {ffFamily?.Members.Length ?? 0} language editions ({editions?.Options.Count ?? 0} in the picker, e.g. {string.Join(", ", editions?.Options.Take(3) ?? Array.Empty<string>())})");
        DfCheck(area, page.EditionFor(ffRow, "de-DE") == "Mozilla.Firefox.de" && page.EditionFor(ffRow, "en-GB") == "Mozilla.Firefox.en-GB" &&
                      page.EditionFor(ffRow, "") == "Mozilla.Firefox" && page.EditionFor(store.CreateApp(1, "7-Zip", "7zip.7zip", null, ""), "de-DE") == "7zip.7zip",
            $"the preferred language picks the edition: de-DE → {page.EditionFor(ffRow, "de-DE")}, en-GB → {page.EditionFor(ffRow, "en-GB")}, none → {page.EditionFor(ffRow, "")}; an app without editions keeps its ID");
        var ffDe = new InstalledPackage { Id = "Mozilla.Firefox.de", Name = "Mozilla Firefox (de)", InstalledVersion = "140.0", AvailableVersion = "141.0", UpdateAvailable = true, Source = "winget" };
        page.SetInventory(fakeInstalled.Append(ffDe).ToList(), fakeSoftware);
        var ffInstalled = page.InstalledFor(ffRow);
        var ffBlade2 = BladeFactory.CatalogAppBlade(vm, page, ffRow);
        var update = ffBlade2.AllActions.FirstOrDefault(x => x.Label == "Update");
        DfCheck(area, ffInstalled?.Id == "Mozilla.Firefox.de" && update is { IsEnabled: true },
            $"with only the German edition installed, the Firefox row's blade finds it ({ffInstalled?.Id ?? "none"}) and offers Update ({(update?.IsEnabled == true ? "enabled" : update?.DisabledReason ?? "missing")})");
        page.SetInventory(fakeInstalled, fakeSoftware);
        page.RebuildAll();

        var vulnLabel = "Check for an update (Installer)";
        DfCheck(area, Expected["VulnerabilityItem"].required.Contains(vulnLabel), "the NVD blade's update link points at the Installer");
        var card = SoftwarePageViewModel.BuildWingetCard(vm.WingetState, vm, withActions: true);
        DfCheck(area, card.Actions.Any(a => a.Label == "Open Installer updates"), "the Software page's update card opens the Installer's Updates tab");
        await page.ShowAsync("featured");
    }
}
