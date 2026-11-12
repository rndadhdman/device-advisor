using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Collectors;
using DeviceAdvisor.ViewModels;
using Microsoft.Win32;

namespace DeviceAdvisor.Services;

/// <summary>
/// Scan history and drift: a diff of two synthetic profiles covering every category (new, removed, changed and
/// unchanged rows, reordered rows, new PIDs); identity stability on the live profile; the store / load round trip with
/// retention, the size cap and product-key stripping in temp folders; history turned off; the section's JSON, HTML and
/// PDF export. Then the live comparison is pointed at a seeded older scan so the blade checks and every later export
/// run on a "Changes since last scan" that has rows. Nothing touches %LocalAppData%\DeviceAdvisor\history: a
/// --selftest process keeps its history in %TEMP%, and the temp folders are removed afterwards.
/// </summary>
public static partial class SelfTest
{
    private static async Task ScanHistoryTestsAsync(MainViewModel vm, SystemProfile profile)
    {
        var root = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-selftest-drift-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        var liveState = ScanHistory.State;
        try
        {
            DfGuarded("History · folder", () => HistoryFolder(profile));
            DfGuarded("History · diff", HistoryDiff);
            DfGuarded("History · section", () => HistorySection(root));
            DfGuarded("History · store", () => HistoryStore(root));
            DfGuarded("History · retention", () => HistoryRetention(root));
            DfGuarded("History · scan flow", () => HistoryScanFlow(root));
        }
        finally
        {
            ScanHistory.FolderOverride = null;
            ScanHistory.Keep = ScanHistory.DefaultKeep;
            ScanHistory.MaxBytes = ScanHistory.DefaultMaxBytes;
            ScanHistory.State = liveState;
            try { Directory.Delete(root, true); } catch { }
        }

        try
        {
            HistoryLiveIdentity(profile);
            await HistoryRecollectStabilityAsync(profile);
            await HistoryLiveSeedAsync(vm, profile);
        }
        catch (Exception ex)
        {
            Fail("History · live", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            // The live comparison keeps its baseline in memory, so the self-test's own history folder can go now.
            try
            {
                if (Directory.Exists(ScanHistory.SelfTestFolder)) Directory.Delete(ScanHistory.SelfTestFolder, true);
            }
            catch
            {
            }
        }
    }

    // ------------------------------------------------------------------ the folder
    private static void HistoryFolder(SystemProfile profile)
    {
        const string area = "History · folder";
        DfCheck(area, ScanHistory.Folder == ScanHistory.SelfTestFolder && !ScanHistory.Folder.StartsWith(ScanHistory.DefaultFolder, StringComparison.OrdinalIgnoreCase),
            "a --selftest process keeps its history in " + ScanHistory.SelfTestFolder + ", never in " + ScanHistory.DefaultFolder);
        var started = Process.GetCurrentProcess().StartTime;
        var touched = Directory.Exists(ScanHistory.DefaultFolder)
            ? Directory.EnumerateFiles(ScanHistory.DefaultFolder).Count(f => File.GetLastWriteTime(f) >= started)
            : 0;
        DfCheck(area, touched == 0, touched == 0 ? "nothing in the real history folder was written by this run" : $"{touched} file(s) in the real history folder were written during this run");
        DfCheck(area, profile.Sections.Count > 0 && profile.Sections[0].Key == ScanHistory.SectionKey,
            "\"Changes since last scan\" is the first section of the live profile" + (profile.Sections.Count > 0 ? "" : " (no sections)"));
        if (!ScanHistory.Enabled)
        {
            Skip(area, "scan history is turned off in this PC's settings, so the live scan was not saved");
            return;
        }
        var entry = ScanHistory.List().FirstOrDefault(e => e.Id == ScanHistory.CurrentScanId);
        DfCheck(area, entry is not null && entry.ReportPath.StartsWith(ScanHistory.SelfTestFolder, StringComparison.OrdinalIgnoreCase),
            entry is null ? "the live scan was not saved" : $"the live scan was saved: {Fmt.Bytes(entry.Bytes)} for the report and snapshot, {entry.ItemCount} compared item(s)");
        if (entry is null) return;

        // The live product keys never reach the stored files. Keys are only ever named by count and length.
        var secrets = ScanHistory.SecretsIn(profile);
        var report = ScanHistory.ReadReport(entry);
        var snapshotText = GzipText(entry.SnapshotPath);
        var leaked = secrets.Count(k => report.Contains(k, StringComparison.OrdinalIgnoreCase) || snapshotText.Contains(k, StringComparison.OrdinalIgnoreCase));
        if (secrets.Count == 0) Info(area, "no full product key or serial on this PC to check the stored report against (the synthetic check below covers it)");
        else DfCheck(area, leaked == 0, leaked == 0 ? $"{secrets.Count} full key(s) or serial(s) on this PC, none in the stored report or snapshot" : $"{leaked} of {secrets.Count} full key(s) reached the stored files");

        using var doc = JsonDocument.Parse(report);
        var keys = doc.RootElement.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("key").GetString()).ToList();
        var expected = profile.Sections.Where(s => s.Key != ScanHistory.SectionKey).Select(s => s.Key).ToList();
        DfCheck(area, doc.RootElement.GetProperty("schema").GetString() == JsonReportService.Schema && keys.SequenceEqual(expected),
            $"the stored report is the JSON export ({JsonReportService.Schema}) with all {expected.Count} inventory sections and without the changes section");
    }

    private static string GzipText(string path)
    {
        using var file = File.OpenRead(path);
        using var gz = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress);
        using var reader = new StreamReader(gz);
        return reader.ReadToEnd();
    }

    // ------------------------------------------------------------------ synthetic profiles
    private const string SynthKey = "VK7JG-NPHTM-C97JM-9MPGT-3V66T";
    private const string SynthOfficeKey = "NMMKJ-6RK4F-KMJVX-8D9MJ-6MWKP";
    private const string SynthSerial = "VMW-SERIAL-0123456789QWERT";

    /// <summary>Every change kind the diff has to find between the two synthetic scans: category, kind, name, severity.</summary>
    private static readonly (string cat, DriftKind kind, string name, RowStatus sev)[] ExpectedDrift =
    {
        ("admins", DriftKind.Added, "mallory", RowStatus.Warning),
        ("admins", DriftKind.Removed, "CONTOSO\\Domain Admins", RowStatus.Info),
        ("admins", DriftKind.Changed, "Administrator", RowStatus.Warning),
        ("certs", DriftKind.Added, "CN=Proxy Root", RowStatus.Warning),
        ("certs", DriftKind.Added, "CN=Auto Root", RowStatus.Info),
        ("certs", DriftKind.Removed, "CN=Gone Root", RowStatus.Info),
        ("persistence-wmi", DriftKind.Added, "Persist → PersistScript", RowStatus.Warning),
        ("persistence-wmi", DriftKind.Changed, "Updater → UpdaterCmd", RowStatus.Warning),
        ("persistence-tasks", DriftKind.Added, "\\Evil\\Beacon", RowStatus.Warning),
        ("persistence-tasks", DriftKind.Removed, "\\Old\\Cleanup", RowStatus.Info),
        ("persistence-hooks", DriftKind.Changed, "Winlogon › Userinit", RowStatus.Warning),
        ("defender-local", DriftKind.Added, @"Path: C:\Users\Public", RowStatus.Critical),
        ("defender-policy", DriftKind.Added, "Extension: .log", RowStatus.Warning),
        ("defender-policy", DriftKind.Removed, "Process: backup.exe", RowStatus.Info),
        ("asr", DriftKind.Changed, DefenderExclusionService.AsrRuleTable[0].Name, RowStatus.Warning),
        ("asr", DriftKind.Changed, DefenderExclusionService.AsrRuleTable[1].Name, RowStatus.Info),
        ("listeners", DriftKind.Added, "TCP 8080 · python.exe", RowStatus.Info),
        ("listeners", DriftKind.Added, "TCP 9000 · node.exe", RowStatus.Warning),
        ("listeners", DriftKind.Changed, "TCP 3389 · svchost.exe", RowStatus.Warning),
        ("listeners", DriftKind.Removed, "UDP 5353 · chrome.exe", RowStatus.Info),
        ("startup", DriftKind.Added, "Helper", RowStatus.Warning),
        ("startup", DriftKind.Changed, "Updater", RowStatus.Info),
        ("startup", DriftKind.Removed, "OldTool.lnk", RowStatus.Info),
        ("software", DriftKind.Changed, "App One", RowStatus.Info),
        ("software", DriftKind.Added, "New App", RowStatus.Info),
        ("software", DriftKind.Added, "App Two", RowStatus.Info),
        ("software", DriftKind.Removed, "Old App", RowStatus.Info),
        ("services", DriftKind.Added, "New Service", RowStatus.Info),
        ("services", DriftKind.Removed, "Old Service", RowStatus.Info)
    };

    /// <summary>
    /// A profile with every compared category. <paramref name="after"/> is the later scan; <paramref name="shuffle"/>
    /// reverses every table and gives every process a new PID, which must change nothing.
    /// </summary>
    private static int FlaggedDrift => ExpectedDrift.Count(e => e.sev is RowStatus.Warning or RowStatus.Critical);

    private static SystemProfile SynthProfile(bool after, bool shuffle = false, DateTime? at = null, bool withKeys = false, bool hideLocalExclusions = false)
    {
        var p = new SystemProfile { GeneratedAt = at ?? new DateTime(2026, 11, after ? 10 : 3, 9, 30, 0), ComputerName = "SELFTEST-PC", IsElevated = true };
        var pid = shuffle ? 1000 : 0;

        // Users: Administrators membership, and the built-in Administrator enabled again in the later scan.
        var users = new ReportSection("users", "Users", "", "");
        var accounts = new InfoTable("Account", "Full name", "Status", "Password", "Last logon", "Logons", "Groups");
        var userItems = new List<UserItem>
        {
            new() { Name = "Administrator", Sid = "S-1-5-21-1-2-3-500", Disabled = !after, Groups = new() { "Administrators" } },
            new() { Name = "alice", FullName = "Alice", Sid = "S-1-5-21-1-2-3-1001", Groups = new() { "Administrators", "Users" }, LastLogon = after ? "2026-11-10 08:00" : "2026-11-02 08:00" }
        };
        if (after) userItems.Add(new UserItem { Name = "mallory", Sid = "S-1-5-21-1-2-3-1002", Groups = new() { "Administrators" } });
        foreach (var u in Order(userItems)) accounts.Add(u, RowStatus.None, u.Name, u.FullName, u.Disabled ? "Disabled" : "Enabled", "Required", u.LastLogon, "", string.Join(", ", u.Groups));
        users.AddCard("Local accounts").Table = accounts;
        var groups = new InfoTable("Group", "Members");
        groups.Add("Administrators", after ? "alice, mallory, Administrator" : "Administrator, alice, CONTOSO\\Domain Admins");
        groups.Add("Users", "alice");
        users.AddCard("Local groups with members").Table = groups;
        p.Sections.Add(users);

        // Certificates: one root kept (in two stores later on), one gone, one new outside the Microsoft program.
        var certs = new ReportSection("certs", "Certificates", "", "");
        var roots = new InfoTable("Subject", "Issuer", "Store", "Expires", "Flag");
        var certItems = new List<CertificateItem>
        {
            new() { Store = "Root", StoreLocation = "LocalMachine", Subject = "CN=Keep Root", Thumbprint = "AA11BB22CC33DD44EE55FF6677889900AABBCCDD" }
        };
        if (after)
        {
            certItems.Add(new CertificateItem { Store = "AuthRoot", StoreLocation = "LocalMachine", Subject = "CN=Keep Root", Thumbprint = "AA11BB22CC33DD44EE55FF6677889900AABBCCDD" });
            certItems.Add(new CertificateItem { Store = "Root", StoreLocation = "CurrentUser", Subject = "CN=Proxy Root", Thumbprint = "1234567890ABCDEF1234567890ABCDEF12345678", Flag = "Not in the Microsoft Trusted Root Program" });
            // What Windows' automatic root update adds: a program member, so no flag on the Certificates page.
            certItems.Add(new CertificateItem { Store = "AuthRoot", StoreLocation = "LocalMachine", Subject = "CN=Auto Root", Thumbprint = "0F0E0D0C0B0A09080706050403020100AABBCCDD" });
        }
        else certItems.Add(new CertificateItem { Store = "Root", StoreLocation = "LocalMachine", Subject = "CN=Gone Root", Thumbprint = "FEDCBA0987654321FEDCBA0987654321FEDCBA09" });
        foreach (var c in Order(certItems)) roots.Add(c, RowStatus.None, c.Subject, "(self-signed)", c.StoreLocation, "2030-01-01", c.Flag);
        certs.AddCard("Summary").Add("Microsoft Trusted Root Program list", "412 roots");
        certs.AddCard("Trusted root certification authorities").Table = roots;
        p.Sections.Add(certs);

        // Persistence: the Windows default subscription unchanged, one whose payload changes, one new; tasks; hooks.
        var persistence = new ReportSection("persistence", "Persistence", "", "");
        var wmi = new InfoTable("Filter", "Consumer", "Type", "Runs", "Trigger query");
        var subs = new List<WmiSubscriptionItem>
        {
            new() { Namespace = @"root\subscription", FilterName = "SCM Event Log Filter", ConsumerName = "SCM Event Log Consumer", ConsumerType = "NTEventLogEventConsumer", ConsumerPayload = "event log", IsKnownGood = true },
            new() { Namespace = @"root\subscription", FilterName = "Updater", ConsumerName = "UpdaterCmd", ConsumerType = "CommandLineEventConsumer", ConsumerPayload = after ? "powershell.exe -enc SQBFAFgA" : @"C:\Tools\update.exe" }
        };
        if (after) subs.Add(new WmiSubscriptionItem { Namespace = @"root\subscription", FilterName = "Persist", ConsumerName = "PersistScript", ConsumerType = "ActiveScriptEventConsumer", ConsumerPayload = "VBScript" });
        foreach (var w in Order(subs)) wmi.Add(w, RowStatus.None, w.FilterName, w.ConsumerName, w.ConsumerType, w.ConsumerPayload, "SELECT * FROM __InstanceModificationEvent");
        persistence.AddCard(PersistenceCollector.WmiCardTitle).Table = wmi;
        var tasks = new InfoTable("Task", "Folder", "Why it stands out", "Run as", "Action");
        var task = after
            ? new ScheduledTaskItem { Name = "Beacon", Folder = @"\Evil", Path = @"\Evil\Beacon", Action = "powershell.exe", Arguments = "-w hidden -enc AAAA", RunAs = "SYSTEM" }
            : new ScheduledTaskItem { Name = "Cleanup", Folder = @"\Old", Path = @"\Old\Cleanup", Action = "cmd.exe", Arguments = "/c del %TEMP%\\*", RunAs = "alice" };
        tasks.Add(task, RowStatus.None, task.Name, task.Folder, "script host", task.RunAs, task.Action + " " + task.Arguments);
        persistence.AddCard(PersistenceCollector.TasksCardTitle).Table = tasks;
        var hooks = new InfoTable("Location", "Value", "Current", "Expected");
        var hookItems = new List<PersistenceService.AutorunHook>
        {
            new("Winlogon", "Shell", "explorer.exe", "explorer.exe", true, "", RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "Shell", "explorer.exe", true),
            after
                ? new("Winlogon", "Userinit", @"C:\Windows\system32\userinit.exe,C:\Users\Public\evil.exe", @"C:\Windows\system32\userinit.exe,", false, "", RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "Userinit", @"C:\Windows\system32\userinit.exe,", true)
                : new("Winlogon", "Userinit", @"C:\Windows\system32\userinit.exe,", @"C:\Windows\system32\userinit.exe,", true, "", RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "Userinit", @"C:\Windows\system32\userinit.exe,", true)
        };
        foreach (var h in Order(hookItems)) hooks.Add(h, RowStatus.None, h.Location, h.Name, h.Value, h.Expected);
        persistence.AddCard(PersistenceCollector.HooksCardTitle).Table = hooks;

        // Defender: the same local folder written two ways (unchanged), a new Critical local exclusion, a new policy
        // extension, a policy process gone; ASR rule 1 Block → Off, rule 2 Audit → Block, rule 3 untouched.
        var defender = new DefenderSnapshot { ExclusionsHidden = hideLocalExclusions, Role = DefenderRole.Active };
        var localState = hideLocalExclusions ? DefenderReadState.Hidden : DefenderReadState.Read;
        defender.Sources.Add(new DefenderSourceRead(DefenderExclusionService.SourceWmi, localState, ""));
        defender.Sources.Add(new DefenderSourceRead(DefenderExclusionService.SourceLocalRegistry, localState, ""));
        defender.Sources.Add(new DefenderSourceRead(DefenderExclusionService.SourceGroupPolicy, DefenderReadState.Read, ""));
        defender.Sources.Add(new DefenderSourceRead(DefenderExclusionService.SourceMdm, DefenderReadState.NotConfigured, ""));
        if (!hideLocalExclusions)
        {
            defender.Exclusions.Add(new DefenderExclusionItem { Kind = DefenderExclusionKind.Path, Value = after ? @"C:\Program Files\Contoso" : "\"%ProgramFiles%\\Contoso\\\"", Source = DefenderSource.Local, Risk = RowStatus.Info, Reason = "A folder." });
            if (after) defender.Exclusions.Add(new DefenderExclusionItem { Kind = DefenderExclusionKind.Path, Value = @"C:\Users\Public", Source = DefenderSource.Local, Risk = RowStatus.Critical, Reason = "The Public profile is writable by every account." });
        }
        defender.Exclusions.Add(after
            ? new DefenderExclusionItem { Kind = DefenderExclusionKind.Extension, Value = ".log", Source = DefenderSource.GroupPolicy, Risk = RowStatus.Info, Reason = "An extension." }
            : new DefenderExclusionItem { Kind = DefenderExclusionKind.Process, Value = "backup.exe", Source = DefenderSource.GroupPolicy, Risk = RowStatus.Warning, Reason = "Only a file name." });
        var asrTable = DefenderExclusionService.AsrRuleTable;
        defender.AsrRules.Add(new AsrRuleItem { Id = asrTable[0].Id, Name = asrTable[0].Name, IsKnown = true, Mode = after ? AsrMode.Off : AsrMode.Block, Source = DefenderSource.Local });
        defender.AsrRules.Add(new AsrRuleItem { Id = asrTable[1].Id, Name = asrTable[1].Name, IsKnown = true, Mode = after ? AsrMode.Block : AsrMode.Audit, Source = DefenderSource.GroupPolicy });
        defender.AsrRules.Add(new AsrRuleItem { Id = asrTable[2].Id, Name = asrTable[2].Name, IsKnown = true });
        DefenderExclusionCards.AddTo(persistence, defender);
        p.Sections.Add(persistence);

        // Listeners: a port that became reachable, one new, one gone, and dynamic RPC ports whose numbers change.
        var listeners = new ReportSection("listeners", "Open ports", "", "");
        var tcp = new InfoTable("Port", "Service", "Bound to", "Process", "PID", "Windows service", "Firewall", "Signature");
        var udp = new InfoTable("Port", "Service", "Bound to", "Process", "PID", "Windows service", "Firewall", "Signature");
        var tcpItems = new List<ListenerItem>
        {
            new() { Protocol = "TCP", LocalAddress = "0.0.0.0", Port = 445, Pid = 4, ProcessName = "System", ExposedToNetwork = true, WellKnown = "SMB" },
            new() { Protocol = "TCP", LocalAddress = "0.0.0.0", Port = 3389, Pid = 1100 + pid, ProcessName = "svchost.exe", ExposedToNetwork = after, WellKnown = "RDP" },
            new() { Protocol = "TCP", LocalAddress = "0.0.0.0", Port = after ? 49702 : 49668, Pid = 900 + pid + (after ? 12 : 0), ProcessName = "lsass.exe" }
        };
        if (after)
        {
            tcpItems.Add(new ListenerItem { Protocol = "TCP", LocalAddress = "::", Port = 445, Pid = 4, ProcessName = "System", ExposedToNetwork = true, WellKnown = "SMB" });
            tcpItems.Add(new ListenerItem { Protocol = "TCP", LocalAddress = "127.0.0.1", Port = 8080, Pid = 7000 + pid, ProcessName = "python.exe" });
            tcpItems.Add(new ListenerItem { Protocol = "TCP", LocalAddress = "::1", Port = 8080, Pid = 7000 + pid, ProcessName = "python.exe" });
            // Bound to every address but blocked by the firewall: still a warning, the binding is what counts.
            tcpItems.Add(new ListenerItem { Protocol = "TCP", LocalAddress = "0.0.0.0", Port = 9000, Pid = 7100 + pid, ProcessName = "node.exe" });
        }
        else tcpItems.Add(new ListenerItem { Protocol = "TCP", LocalAddress = "0.0.0.0", Port = 49669, Pid = 900, ProcessName = "lsass.exe" });
        foreach (var l in Order(tcpItems)) tcp.Add(l, RowStatus.None, l.Port.ToString(), l.WellKnown, l.LocalAddress, l.ProcessName, l.Pid.ToString(), "", "", "");
        if (!after) udp.Add(new ListenerItem { Protocol = "UDP", LocalAddress = "0.0.0.0", Port = 5353, Pid = 5000, ProcessName = "chrome.exe" }, RowStatus.None, "5353", "mDNS", "0.0.0.0", "chrome.exe", "5000", "", "", "");
        listeners.AddCard(ListenersCollector.TcpCardTitle).Table = tcp;
        listeners.AddCard(ListenersCollector.UdpCardTitle).Table = udp;
        p.Sections.Add(listeners);

        // Startup: one unchanged, one whose command changes, one gone, one new.
        var startup = new ReportSection("startup", "Startup", "", "");
        var st = new InfoTable("Program", "Command", "Location", "User", "Enabled");
        var stItems = new List<StartupItem>
        {
            new() { Name = "OneDrive", Command = @"C:\Program Files\Microsoft OneDrive\OneDrive.exe /background" + (withKeys ? " /key " + SynthKey : ""), Location = StartupCollector.HkcuRun, User = "alice", Enabled = true },
            new() { Name = "Updater", Command = after ? @"C:\Tools\upd.exe --silent" : @"C:\Tools\upd.exe", Location = StartupCollector.HklmRun, User = "Public", Enabled = true }
        };
        stItems.Add(after
            ? new StartupItem { Name = "Helper", Command = @"C:\Users\alice\AppData\Roaming\helper.exe", Location = StartupCollector.HkcuRun, User = "alice", Enabled = true }
            : new StartupItem { Name = "OldTool.lnk", Command = @"C:\Users\alice\Start Menu\OldTool.lnk", Location = StartupCollector.UserFolder, User = "alice", Enabled = true });
        foreach (var s in Order(stItems)) st.Add(s, RowStatus.None, s.Name, s.Command, s.Location, s.User, "Yes");
        startup.AddCard("Startup programs").Table = st;
        p.Sections.Add(startup);

        // Software: an upgrade, an unchanged app, the same name from another publisher, one gone, one new, a duplicate.
        var software = new ReportSection("software", "Software", "", "");
        var apps = new InfoTable("Application", "Version", "Publisher", "Installed", "Last used", "Size", "Source");
        var appItems = new List<SoftwareItem>
        {
            new() { Name = "App One", Version = after ? "2.0" : "1.0", Publisher = "Contoso", Source = "64-bit" },
            new() { Name = "App Two", Version = "3.1", Publisher = "Fabrikam", Source = "64-bit", Installed = after ? "2026-11-09" : "2026-01-01" },
            new() { Name = "Dup App", Version = "1.0", Publisher = "Contoso", Source = "64-bit" },
            new() { Name = "Dup App", Version = "1.0", Publisher = "Contoso", Source = "32-bit" }
        };
        if (after)
        {
            appItems.Add(new SoftwareItem { Name = "New App", Version = "1.0", Publisher = "Northwind", Source = "Current user" });
            appItems.Add(new SoftwareItem { Name = "App Two", Version = "1.0", Publisher = "Other Corp", Source = "32-bit" });
        }
        else appItems.Add(new SoftwareItem { Name = "Old App", Version = "0.9", Publisher = "Contoso", Source = "32-bit" });
        foreach (var a in Order(appItems)) apps.Add(a, RowStatus.None, a.Name, a.Version, a.Publisher, a.Installed, "", "", a.Source);
        software.AddCard("Installed applications").Table = apps;
        if (withKeys)
        {
            var lic = new InfoTable("Product", "Key", "License", "Status", "Found in");
            var office = new LicenseItem { Product = "Office Professional Plus 2016", Kind = LicenseKind.ProductKey, Key = SynthOfficeKey, License = "Volume (MAK)" };
            var vmware = new LicenseItem { Product = "VMware Workstation", Kind = LicenseKind.Serial, Key = SynthSerial, License = "Retail" };
            lic.Add(office, RowStatus.None, office.Product, office.KeyCell, office.License, "Licensed", "Office registry");
            lic.Add(vmware, RowStatus.None, vmware.Product, vmware.KeyCell, vmware.License, "", "Registry");
            software.AddCard(SoftwareCollector.LicensesCardTitle).Table = lic;
        }
        p.Sections.Add(software);

        // Services: per-user services keep their identity across sessions.
        var services = new ReportSection("services", "Services", "", "");
        var sv = new InfoTable("Name", "Display name", "State", "Startup", "Account", "Path");
        var svItems = new List<ServiceItem>
        {
            new() { Name = "Svc1", DisplayName = "Service One", PathName = @"C:\Windows\svc1.exe", StartMode = "Auto", StartName = "LocalSystem", State = after ? "Stopped" : "Running", ProcessId = 400 + pid },
            new() { Name = after ? "CDPUserSvc_9f8e7c" : "CDPUserSvc_1a2b3", DisplayName = "Connected Devices Platform User Service" + (after ? "_9f8e7c" : "_1a2b3"), PathName = @"C:\Windows\system32\svchost.exe -k UnistackSvcGroup", StartMode = "Auto" }
        };
        svItems.Add(after
            ? new ServiceItem { Name = "NewSvc", DisplayName = "New Service", PathName = @"C:\Program Files\New\new.exe", StartMode = "Manual" }
            : new ServiceItem { Name = "OldSvc", DisplayName = "Old Service", PathName = @"C:\Program Files\Old\old.exe", StartMode = "Manual" });
        foreach (var s in Order(svItems)) sv.Add(s, RowStatus.None, s.Name, s.DisplayName, s.State, s.StartMode, s.StartName, s.PathName);
        services.AddCard("All services").Table = sv;
        p.Sections.Add(services);

        if (withKeys)
        {
            var os = new ReportSection("os", "Operating system", "", "");
            os.AddCard("Licensing").Add("Partial product key", "XXXXX-XXXXX-XXXXX-XXXXX-3V66T").Add("Product key (registry)", SynthKey);
            p.Sections.Insert(0, os);
        }
        return p;

        IEnumerable<T> Order<T>(List<T> items) => shuffle ? Enumerable.Reverse(items) : items;
    }

    private static HashSet<string> Tuples(DriftReport r) =>
        r.Changes.Select(c => $"{c.Category}|{c.Kind}|{c.Name}|{c.Severity}").ToHashSet(StringComparer.Ordinal);

    // ------------------------------------------------------------------ the diff
    private static void HistoryDiff()
    {
        const string area = "History · diff";
        var before = DriftService.Snapshot(SynthProfile(after: false));
        var after = DriftService.Snapshot(SynthProfile(after: true));
        DfCheck(area, before.Categories.Count == DriftService.Categories.Length && after.Categories.Count == DriftService.Categories.Length,
            $"both synthetic scans cover all {DriftService.Categories.Length} categories: {string.Join(", ", DriftService.Categories.Select(c => c.Key))}");

        var diff = DriftService.Diff(before, after);
        var got = Tuples(diff);
        var want = ExpectedDrift.Select(e => $"{e.cat}|{e.kind}|{e.name}|{e.sev}").ToHashSet(StringComparer.Ordinal);
        var missing = want.Except(got).ToList();
        var extra = got.Except(want).ToList();
        DfCheck(area, missing.Count == 0 && extra.Count == 0,
            missing.Count == 0 && extra.Count == 0
                ? $"{diff.Changes.Count} changes found exactly: {diff.Added} new, {diff.Removed} removed, {diff.ChangedCount} changed, in every category"
                : "missing: " + string.Join("; ", missing) + " · unexpected: " + string.Join("; ", extra));
        foreach (var cat in DriftService.Categories)
        {
            var kinds = diff.Changes.Where(c => c.Category == cat.Key).Select(c => c.KindText).Distinct().ToList();
            Info(area + " · " + cat.Key, kinds.Count == 0 ? "no change" : string.Join(", ", kinds));
        }

        // New roots: a warning only when the Certificates page itself would flag them; new ports: by what they are bound to.
        var proxy = diff.Changes.Single(c => c.Name == "CN=Proxy Root");
        var auto = diff.Changes.Single(c => c.Name == "CN=Auto Root");
        DfCheck(area, proxy.Severity == RowStatus.Warning && auto.Severity == RowStatus.Info &&
                      BladeFactory.Assessment(auto) == "Added by Windows' automatic root update; in the Microsoft Trusted Root Program." &&
                      BladeFactory.Assessment(proxy)!.Contains("Not in the Microsoft Trusted Root Program"),
            "a new root outside the Microsoft program is a Warning; a new program member (automatic root update) is Info, and the blade says why");
        var unknown = SynthProfile(after: true);
        var programRow = unknown["certs"]!.Cards.First(c => c.Title == "Summary");
        programRow.Rows.Clear();
        programRow.Add("Microsoft Trusted Root Program list", "Not available (could not read the AuthRoot CTL); roots are checked against known-bad names only", RowStatus.Info);
        var unknownDiff = DriftService.Diff(before, DriftService.Snapshot(unknown));
        DfCheck(area, unknownDiff.Changes.Single(c => c.Name == "CN=Auto Root").Severity == RowStatus.Warning,
            "when the program list could not be read, a new root cannot be confirmed as a member and stays a Warning");
        var loop = diff.Changes.Single(c => c.Name == "TCP 8080 · python.exe");
        var any = diff.Changes.Single(c => c.Name == "TCP 9000 · node.exe");
        var opened = diff.Changes.Single(c => c.Name == "TCP 3389 · svchost.exe");
        DfCheck(area, loop.Severity == RowStatus.Info && loop.After == DriftService.LoopbackOnly && any.Severity == RowStatus.Warning && opened.Severity == RowStatus.Warning &&
                      BladeFactory.Assessment(loop)!.StartsWith("Bound to loopback only"),
            "a new port on 127.0.0.1 and ::1 only is Info; a new port on 0.0.0.0 is a Warning even with the firewall blocking it; a port that became reachable stays a Warning");

        // Unchanged rows: not listed, though their row order, PIDs, last logon, install date and service state differ.
        var unchanged = new[] { "alice", "CN=Keep Root", "SCM Event Log Filter → SCM Event Log Consumer", "Winlogon › Shell", "TCP 445 · System",
            "TCP dynamic ports · lsass.exe", "OneDrive", "Dup App", "Service One", "Connected Devices Platform User Service",
            @"Path: C:\Program Files\Contoso", DefenderExclusionService.AsrRuleTable[2].Name };
        var listed = unchanged.Where(n => diff.Changes.Any(c => c.Name == n)).ToList();
        DfCheck(area, listed.Count == 0, listed.Count == 0
            ? "unchanged items are not listed: same account, root in a second store, default WMI subscription and hook, SMB on IPv4 and IPv6, RPC on new dynamic ports, a duplicate application, a service in another state, a per-user service with a new suffix, an exclusion written with %ProgramFiles%, quotes and a trailing slash, an untouched ASR rule"
            : "listed although unchanged: " + string.Join(", ", listed));

        var shuffled = DriftService.Snapshot(SynthProfile(after: true, shuffle: true, at: DateTime.Now));
        var same = DriftService.Diff(after, shuffled);
        DfCheck(area, same.Changes.Count == 0, same.Changes.Count == 0
            ? "identity stability: the same scan with every table reversed, new PIDs and a new time gives no changes"
            : "changes from reordering alone: " + string.Join("; ", same.Changes.Select(c => c.Category + " " + c.Name)));

        var self = DriftService.Diff(before, before);
        DfCheck(area, self.Changes.Count == 0 && self.Compared.Count == DriftService.Categories.Length, "a scan compared with itself gives no changes");

        // A category one scan could not read is left out, never shown as everything removed.
        var broken = SynthProfile(after: true);
        broken["software"]!.Error = "Access denied";
        var wmiCard = broken["persistence"]!.Cards.First(c => c.Title == PersistenceCollector.WmiCardTitle);
        wmiCard.Table = null;
        wmiCard.Add("Error", "Access denied", RowStatus.Info);
        var partial = DriftService.Diff(before, DriftService.Snapshot(broken));
        DfCheck(area, partial.NotCompared.Contains("software") && partial.NotCompared.Contains("persistence-wmi") &&
                      !partial.Changes.Any(c => c.Category is "software" or "persistence-wmi") && partial.Changes.Any(c => c.Category == "admins"),
            "a section that failed (software) and a card that could not be read (WMI) are not compared; the other categories still are");

        // Defender: a new Critical exclusion is a Critical change, a new Info-risk one a Warning; Block → Off is a Warning.
        var critical = diff.Changes.Single(c => c.Category == "defender-local" && c.Kind == DriftKind.Added);
        var infoRisk = diff.Changes.Single(c => c.Category == "defender-policy" && c.Kind == DriftKind.Added);
        var asrOff = diff.Changes.Single(c => c.Category == "asr" && c.Before == "Block");
        DfCheck(area, critical.Severity == RowStatus.Critical && infoRisk.Severity == RowStatus.Warning && asrOff.After == "Off" && asrOff.Severity == RowStatus.Warning &&
                      BladeFactory.Assessment(critical)!.Contains("classic sign of malware") &&
                      DriftService.FindLive(SynthProfile(after: true), critical) is { sectionKey: "persistence", row.Tag: DefenderExclusionItem },
            "a new Critical-risk exclusion is a Critical change and a new Info-risk one a Warning, the blade says what an unexplained exclusion means and opens it on the Persistence page; an ASR rule from Block to Off is a Warning, Audit to Block is Info");

        // Without administrator rights the local list is hidden: left out, never "removed"; policy entries still compared.
        var hidden = DriftService.Diff(before, DriftService.Snapshot(SynthProfile(after: true, hideLocalExclusions: true)));
        var hiddenSection = DriftService.BuildSection(hidden, null, "");
        DfCheck(area, hidden.NotCompared.Contains("defender-local") && !hidden.Changes.Any(c => c.Category == "defender-local") &&
                      hidden.Changes.Count(c => c.Category == "defender-policy") == 2 &&
                      hiddenSection.Cards[0].Rows.Any(r => r.Label == "Left out" && r.Value.Contains("local Defender exclusions")),
            "a scan whose local exclusions were hidden leaves them out (named in the summary's Left out line) rather than showing them removed; policy exclusions are still compared");
    }

    // ------------------------------------------------------------------ the section and its export
    private static void HistorySection(string root)
    {
        const string area = "History · section";
        var before = DriftService.Snapshot(SynthProfile(after: false));
        var p = SynthProfile(after: true);
        var diff = DriftService.Diff(before, DriftService.Snapshot(p));
        var section = DriftService.BuildSection(diff, null, "2 scan(s)");
        p.Sections.Insert(0, section);
        ProfileCollector.BuildFindings(p);

        var cards = section.Cards.Select(c => c.Title).ToList();
        var wantCards = new[] { DriftService.SummaryCardTitle, "Local administrators", "Trusted root certificates", "Persistence", "Defender exclusions", "Attack surface reduction", "Listening ports", "Startup programs", "Software", "Services" };
        var summary = section.Cards[0];
        DfCheck(area, cards.SequenceEqual(wantCards) && section.Cards.Skip(1).Sum(c => c.Table!.Rows.Count) == ExpectedDrift.Length,
            $"a summary card, then one card per category that changed, security first: {string.Join(", ", cards.Skip(1))}");
        DfCheck(area, summary.Subtitle == "Compared with the scan of 2026-11-03 09:30: 13 new, 8 removed, 8 changed",
            "summary line: \"" + summary.Subtitle + "\"");
        var drift = p.Findings.Where(f => f.SectionKey == ScanHistory.SectionKey).ToList();
        var wantWarnings = FlaggedDrift;
        DfCheck(area, drift.Count == wantWarnings && drift.All(f => f.Severity is RowStatus.Warning or RowStatus.Critical) &&
                      drift.Count(f => f.Severity == RowStatus.Critical) == 1 &&
                      drift.Any(f => f.Title == "Local administrators: mallory") && !drift.Any(f => f.Title.StartsWith("Software:")),
            $"{drift.Count} security-relevant changes reach Findings (new administrator, root, persistence, port, startup program); new software and removals stay Info");

        var first = DriftService.BuildSection(null, "This is the first saved scan of this PC. The next scan is compared with it.", "1 scan(s)");
        var nothing = DriftService.BuildSection(DriftService.Diff(before, before), null, "2 scan(s)");
        DfCheck(area, first.Cards.Count == 1 && first.Summary == "First saved scan" && first.Cards[0].Rows[0].Value.StartsWith("This is the first") &&
                      nothing.Cards.Count == 1 && nothing.Cards[0].Rows.Any(r => r.Label == "Changes" && r.Value == "Nothing changed" && r.Status == RowStatus.Good),
            "a first scan and a scan with nothing changed each say so in words, with no empty cards");

        // Export: JSON parses back with every row; HTML has the section and its tables; the PDF lays it out.
        using var ms = new MemoryStream();
        JsonReportService.Write(p, ms, new[] { ScanHistory.SectionKey });
        using var doc = JsonDocument.Parse(ms.ToArray());
        var js = doc.RootElement.GetProperty("sections")[0];
        var rows = js.GetProperty("cards").EnumerateArray().Where(c => c.TryGetProperty("table", out _)).Sum(c => c.GetProperty("table").GetProperty("rows").GetArrayLength());
        var columns = js.GetProperty("cards")[1].GetProperty("table").GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList();
        DfCheck(area, js.GetProperty("key").GetString() == ScanHistory.SectionKey && rows == ExpectedDrift.Length &&
                      doc.RootElement.GetProperty("findings").GetArrayLength() == wantWarnings && columns.SequenceEqual(new[] { "Item", "Change", "Before", "After", "Details" }),
            $"JSON export: section \"{ScanHistory.SectionKey}\" with {rows} change rows (Item, Change, Before, After, Details) and its {wantWarnings} findings");
        var html = HtmlReportService.Render(p, new[] { ScanHistory.SectionKey });
        var tables = Regex.Matches(html, "<table>").Count;
        DfCheck(area, html.Contains($"id=\"sec-{ScanHistory.SectionKey}\"", StringComparison.Ordinal) && tables == wantCards.Length - 1 + 1 &&
                      html.Contains("Compared with the scan of 2026-11-03 09:30", StringComparison.Ordinal),
            $"HTML export: the section anchor, the summary line and {tables} tables ({wantCards.Length - 1} change cards and the findings)");
        var pdf = Path.Combine(root, "changes.pdf");
        PdfReportService.Export(p, pdf, new List<string> { ScanHistory.SectionKey });
        DfCheck(area, new FileInfo(pdf).Length > 1000, $"PDF export of the section: {new FileInfo(pdf).Length / 1024:N0} KB");
    }

    // ------------------------------------------------------------------ store and load
    private static void HistoryStore(string root)
    {
        const string area = "History · store";
        ScanHistory.FolderOverride = Path.Combine(root, "store");
        var a = SynthProfile(after: false, withKeys: true);
        var b = SynthProfile(after: true, withKeys: true);
        var ea = ScanHistory.Save(a);
        var eb = ScanHistory.Save(b);
        DfCheck(area, ea is not null && eb is not null && File.Exists(ea.ReportPath) && File.Exists(ea.SnapshotPath) &&
                      ea.ReportPath.EndsWith(".report.json.gz") && ea.SnapshotPath.EndsWith(".snapshot.json.gz"),
            "each scan is two gzip files in the history folder: the report and its snapshot");
        if (ea is null || eb is null) return;

        var list = ScanHistory.List();
        DfCheck(area, list.Count == 2 && list[0].Id == eb.Id && list[1].GeneratedAt == a.GeneratedAt && list[1].Elevated && list[1].ComputerName == "SELFTEST-PC",
            "listed newest first, with the time, computer and rights each was scanned with");

        var report = ScanHistory.ReadReport(ea);
        var snapshot = GzipText(ea.SnapshotPath);
        var full = new[] { SynthKey, SynthOfficeKey, SynthSerial };
        var leaks = full.Where(k => report.Contains(k, StringComparison.OrdinalIgnoreCase) || snapshot.Contains(k, StringComparison.OrdinalIgnoreCase)).ToList();
        DfCheck(area, leaks.Count == 0 && report.Contains("XXXXX-XXXXX-XXXXX-XXXXX-6MWKP") && report.Contains("XXXXX-XXXXX-XXXXX-XXXXX-3V66T") &&
                      report.Contains("…QWERT") && snapshot.Contains("/key XXXXX-XXXXX-XXXXX-XXXXX-3V66T"),
            leaks.Count == 0
                ? "no full product key or serial is stored: the licenses card, the Operating system key field and a key inside a startup command keep only their last five characters"
                : $"{leaks.Count} full key(s) reached the stored files");
        using (var doc = JsonDocument.Parse(report))
            DfCheck(area, doc.RootElement.GetProperty("schema").GetString() == JsonReportService.Schema &&
                          doc.RootElement.GetProperty("sections").GetArrayLength() == a.Sections.Count,
                "the stored report parses as " + JsonReportService.Schema + " with every section");

        var la = ScanHistory.LoadSnapshot(list[1]);
        var lb = ScanHistory.LoadSnapshot(list[0]);
        var live = DriftService.Diff(DriftService.Snapshot(a), DriftService.Snapshot(b));
        var stored = la is null || lb is null ? null : DriftService.Diff(la, lb);
        DfCheck(area, stored is not null && Tuples(stored).SetEquals(Tuples(live)) && stored.Changes.Count == ExpectedDrift.Length,
            stored is null ? "the saved snapshots could not be read back" : $"two stored scans compare exactly like the live ones: {stored.Changes.Count} changes");
        var roundTrip = la is null ? null : DriftService.Diff(la, DriftService.Snapshot(a));
        DfCheck(area, roundTrip is not null && roundTrip.Changes.Count == 0 && la!.Items.Count == DriftService.Snapshot(a).Items.Count,
            "a scan compared with its own stored copy gives no changes (the key inside the command is masked the same way in both)");

        // A damaged file is skipped, not fatal.
        File.WriteAllText(Path.Combine(ScanHistory.Folder, "scan-20200101-000000-bad000.snapshot.json.gz"), "not gzip");
        File.WriteAllText(Path.Combine(ScanHistory.Folder, "scan-20200101-000000-bad000.report.json.gz"), "not gzip");
        DfCheck(area, ScanHistory.List().Count == 2, "a damaged saved scan is skipped when listing");

        var (scans, bytes, error) = ScanHistory.DeleteAll();
        DfCheck(area, error is null && scans == 3 && !Directory.Exists(ScanHistory.Folder) && ScanHistory.List().Count == 0,
            $"Delete all removes every saved scan ({scans}, {Fmt.Bytes(bytes)}) and the empty folder");
    }

    private static void HistoryRetention(string root)
    {
        const string area = "History · retention";
        ScanHistory.FolderOverride = Path.Combine(root, "retention");
        var start = new DateTime(2026, 1, 1, 12, 0, 0);
        for (var i = 0; i < ScanHistory.DefaultKeep + 2; i++)
        {
            var p = new SystemProfile { GeneratedAt = start.AddMinutes(i), ComputerName = "SELFTEST-PC" };
            var s = new ReportSection("startup", "Startup", "", "");
            s.AddCard("Startup programs").Add("Status", "No startup programs registered", RowStatus.Info);
            p.Sections.Add(s);
            ScanHistory.Save(p);
        }
        var list = ScanHistory.List();
        DfCheck(area, list.Count == ScanHistory.DefaultKeep && list[0].GeneratedAt == start.AddMinutes(ScanHistory.DefaultKeep + 1) && list[^1].GeneratedAt == start.AddMinutes(2),
            $"after {ScanHistory.DefaultKeep + 2} scans the {ScanHistory.DefaultKeep} newest are kept and the two oldest are gone");

        ScanHistory.MaxBytes = list.Take(5).Sum(e => e.Bytes);
        ScanHistory.Prune();
        var capped = ScanHistory.List();
        DfCheck(area, capped.Count == 5 && capped[0].Id == list[0].Id && capped.Sum(e => e.Bytes) <= ScanHistory.MaxBytes,
            $"with the size cap at {Fmt.Bytes(ScanHistory.MaxBytes)} the oldest go first until the rest fit ({capped.Count} left, the newest kept)");
        ScanHistory.MaxBytes = 1;
        ScanHistory.Prune();
        DfCheck(area, ScanHistory.List().Count == 1, "the newest scan stays even when it alone is over the cap");
        ScanHistory.MaxBytes = ScanHistory.DefaultMaxBytes;

        var stale = Path.Combine(ScanHistory.Folder, "scan-20250101-000000-old000.report.json.gz.tmp");
        var fresh = Path.Combine(ScanHistory.Folder, "scan-20250101-000000-new000.report.json.gz.tmp");
        File.WriteAllText(stale, "half");
        File.WriteAllText(fresh, "half");
        File.SetLastWriteTime(stale, DateTime.Now.AddHours(-1));
        ScanHistory.Prune();
        DfCheck(area, !File.Exists(stale) && File.Exists(fresh), "a half-written file older than ten minutes is cleaned up; one being written now is left alone");
        ScanHistory.DeleteAll();
    }

    /// <summary>The path a real scan takes: first scan, second scan compared, a management action, history off.</summary>
    private static void HistoryScanFlow(string root)
    {
        const string area = "History · scan flow";
        ScanHistory.FolderOverride = Path.Combine(root, "flow");
        var a = SynthProfile(after: false);
        ScanHistory.AfterScan(a);
        DfCheck(area, a.Sections[0].Key == ScanHistory.SectionKey && a.Sections[0].Summary == "First saved scan" && ScanHistory.List().Count == 1,
            "the first scan is saved and says it is the first");

        var b = SynthProfile(after: true);
        ScanHistory.AfterScan(b);
        var section = b[ScanHistory.SectionKey]!;
        var rows = section.Cards.Where(c => c.Table is not null).Sum(c => c.Table!.Rows.Count);
        DfCheck(area, b.Sections[0] == section && rows == ExpectedDrift.Length && ScanHistory.List().Count == 2 && ScanHistory.BaselineId == ScanHistory.List()[1].Id &&
                      b.Findings.Count(f => f.SectionKey == ScanHistory.SectionKey) == FlaggedDrift,
            $"the next scan is compared with the previous one ({rows} changes) and its warnings are in Findings");

        // A management action re-collects a section; the comparison follows it.
        var startup = b["startup"]!;
        var table = startup.Cards[0].Table!;
        var helper = table.Rows.First(r => r.Tag is StartupItem { Name: "Helper" });
        table.Rows.Remove(helper);
        ScanHistory.Recompare(b);
        var after = b[ScanHistory.SectionKey]!.Cards.Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows).Select(r => r.Tag).OfType<DriftChange>().ToList();
        DfCheck(area, after.Count == ExpectedDrift.Length - 1 && !after.Any(c => c.Name == "Helper"),
            "after the new startup program is removed, it drops out of the changes on the next refresh");

        var older = ScanHistory.List()[1];
        DfCheck(area, ScanHistory.CompareWith(older.Id) && !ScanHistory.CompareWith("no-such-scan"), "an older scan can be chosen to compare with; a missing one is refused");

        var was = ScanHistory.Enabled;
        Apps.AppSettingsStore.Set("history", "enabled", false); // in memory only; the run puts apps.json back anyway
        try
        {
            var c = SynthProfile(after: true, at: new DateTime(2026, 11, 11, 9, 0, 0));
            ScanHistory.AfterScan(c);
            DfCheck(area, ScanHistory.List().Count == 2 && c[ScanHistory.SectionKey]!.Summary == "Scan history is off" &&
                          c[ScanHistory.SectionKey]!.Cards[0].Rows[0].Value.StartsWith("Scan history is off"),
                "with history turned off a scan is neither saved nor compared, and the section says so");
        }
        finally
        {
            Apps.AppSettingsStore.Set("history", "enabled", was);
        }
        ScanHistory.DeleteAll();
    }

    // ------------------------------------------------------------------ live
    private static void HistoryLiveIdentity(SystemProfile profile)
    {
        const string area = "History · live identity";
        var snap = DriftService.Snapshot(profile);
        Info(area, $"categories read: {string.Join(", ", snap.Categories)}; " +
                   string.Join(", ", DriftService.Categories.Select(c => c.Key + " " + snap.Items.Count(i => i.Category == c.Key))));
        var missing = DriftService.Categories.Select(c => c.Key).Except(snap.Categories).ToList();
        if (missing.Count > 0) Info(area, "not readable on this run (left out of comparisons): " + string.Join(", ", missing));
        var self = DriftService.Diff(snap, DriftService.Snapshot(profile));
        DfCheck(area, self.Changes.Count == 0, "the live profile compared with itself gives no changes");

        var entry = ScanHistory.List().FirstOrDefault(e => e.Id == ScanHistory.CurrentScanId);
        if (entry is null)
        {
            Skip(area, ScanHistory.Enabled ? "the live scan was not saved" : "scan history is turned off on this PC");
            return;
        }
        var stored = ScanHistory.LoadSnapshot(entry);
        var diff = stored is null ? null : DriftService.Diff(stored, snap);
        DfCheck(area, diff is not null && diff.Changes.Count == 0 && stored!.Items.Count == snap.Items.Count,
            diff is null ? "the saved live snapshot could not be read" : diff.Changes.Count == 0
                ? $"the live profile compared with its own saved copy gives no changes ({snap.Items.Count} items)"
                : "changes against its own saved copy: " + string.Join("; ", diff.Changes.Take(5).Select(c => c.Category + " " + c.Name)));
    }

    /// <summary>A second collection of the slow-moving sections must list the same identities.</summary>
    private static async Task HistoryRecollectStabilityAsync(SystemProfile profile)
    {
        const string area = "History · re-collection";
        var fresh = new SystemProfile { GeneratedAt = DateTime.Now, IsElevated = profile.IsElevated, ComputerName = profile.ComputerName };
        foreach (var key in new[] { "software", "users", "startup", "certs", "services", "persistence", "listeners" })
            await ProfileCollector.RecollectAsync(fresh, key);
        var diff = DriftService.Diff(DriftService.Snapshot(profile), DriftService.Snapshot(fresh));
        var stable = diff.Changes.Where(c => c.Category != "listeners").ToList();
        DfCheck(area, stable.Count == 0, stable.Count == 0
            ? $"collecting software, users, startup, certificates, services and persistence again gives the same identities ({diff.Compared.Count} categories compared)"
            : "changed between two collections a minute apart: " + string.Join("; ", stable.Take(6).Select(c => $"{c.Category} {c.KindText} {c.Name}")));
        var ports = diff.Changes.Where(c => c.Category == "listeners").ToList();
        Info(area, ports.Count == 0 ? "listening ports: the same on a second collection"
            : $"listening ports moved between the two collections (programs start and stop): {string.Join("; ", ports.Take(5).Select(c => c.KindText + " " + c.Name))}");
    }

    /// <summary>
    /// Points the live comparison at a seeded older scan (the live snapshot with a few things taken away, changed or
    /// added), so the live "Changes since last scan" has rows for the blade checks and every later export.
    /// </summary>
    private static async Task HistoryLiveSeedAsync(MainViewModel vm, SystemProfile profile)
    {
        const string area = "History · live";
        if (!ScanHistory.Enabled || ScanHistory.CurrentScanId is null)
        {
            Skip(area, "scan history is turned off on this PC, so the live comparison was not seeded");
            return;
        }
        var snap = DriftService.Snapshot(profile);
        var seeded = new DriftSnapshot { GeneratedAt = profile.GeneratedAt.AddDays(-1), ComputerName = profile.ComputerName, Elevated = profile.IsElevated };
        seeded.Categories.AddRange(snap.Categories);
        var expected = new List<(string cat, DriftKind kind, string id)>();
        var drop = new HashSet<DriftItem>();
        foreach (var cat in new[] { "software", "admins", "certs", "startup" })
        {
            var first = snap.Items.FirstOrDefault(i => i.Category == cat);
            if (first is null) continue;
            drop.Add(first);
            expected.Add((cat, DriftKind.Added, first.Id));
        }
        var bumped = snap.Items.Where(i => i.Category == "software" && !drop.Contains(i) && i.Value.Length > 0).Skip(1).FirstOrDefault();
        foreach (var i in snap.Items.Where(i => !drop.Contains(i)))
            seeded.Items.Add(i == bumped ? new DriftItem { Category = i.Category, Id = i.Id, Name = i.Name, Value = "0.0.0-selftest", Detail = i.Detail } : i);
        if (bumped is not null) expected.Add(("software", DriftKind.Changed, bumped.Id));
        seeded.Items.Add(new DriftItem { Category = "software", Id = "device advisor self-test app|device advisor", Name = "Device Advisor self-test app", Value = "1.0", Detail = "Device Advisor" });
        expected.Add(("software", DriftKind.Removed, "device advisor self-test app|device advisor"));

        var holder = new SystemProfile { GeneratedAt = seeded.GeneratedAt, ComputerName = profile.ComputerName, IsElevated = profile.IsElevated };
        var saved = ScanHistory.Save(holder, seeded);
        DfCheck(area, saved is not null && ScanHistory.CompareWith(saved.Id), "a seeded older scan was saved in the self-test's history and chosen to compare with");
        if (saved is null) return;

        await vm.RefreshSectionAsync(ScanHistory.SectionKey, keepBlade: false);
        var section = profile[ScanHistory.SectionKey];
        var changes = section?.Cards.Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows).Select(r => r.Tag).OfType<DriftChange>().ToList() ?? new();
        var got = changes.Select(c => (c.Category, c.Kind, c.Id)).ToHashSet();
        DfCheck(area, profile.Sections[0] == section && expected.All(e => got.Contains(e)) && changes.Count == expected.Count,
            $"the live page now shows {changes.Count} change(s) against it: {string.Join(", ", changes.Select(c => c.Category + " " + c.KindText.ToLowerInvariant()))}");

        var added = changes.FirstOrDefault(c => c.Kind == DriftKind.Added);
        if (added is not null)
        {
            var live = DriftService.FindLive(profile, added);
            var row = section!.Cards.SelectMany(c => c.Table?.Rows ?? new List<TableRow>()).First(r => r.Tag == added);
            var blade = BladeFactory.FromRow(vm, section, null, row);
            DfCheck(area, live is not null && blade.AllActions.Any(a => a.Label.StartsWith("Open in ")) && blade.AllActions.Any(a => a.Label == "Copy details"),
                $"a new item's blade opens it on its own page ({live?.sectionKey ?? "not found"}): " + string.Join(", ", blade.AllActions.Select(a => a.Label)));
        }

        var history = BladeFactory.ScanHistoryBlade(vm);
        var labels = history.AllActions.Select(a => a.Label).ToList();
        DfCheck(area, labels.Contains("Turn history off") && labels.Contains("Delete all saved scans") && labels.Contains("Open history folder") &&
                      history.AllChoices.Any(c => c.Label == "Compare with" && c.Options.Count >= 1) &&
                      history.AllActions.First(a => a.Label == "Delete all saved scans") is { IsDestructive: true, Confirm: not null },
            "the Scan history blade offers Compare with (" + history.AllChoices.FirstOrDefault()?.Options.Count + " older scan(s)), Turn history off, Delete all saved scans (confirmed) and Open history folder");
    }
}
