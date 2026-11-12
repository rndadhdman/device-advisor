using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// Registry Health: a report of registry entries that point at files which are no longer there, with fixes that
/// are always backed up first. It is for tidiness and troubleshooting — a dead "Open with" verb, an uninstall entry
/// for a program that is gone — not for speed: no registry clean makes Windows measurably faster, and this one says so.
/// Every scanner reads its keys from a <see cref="Roots"/> list, so the self-test can point the same code at a key it
/// seeded under HKCU instead of the real registry.
/// </summary>
public static class RegistryHealthService
{
    public const string AppKey = "app-registry";

    /// <summary>NT SERVICE\TrustedInstaller: a key it owns belongs to Windows itself and is never flagged.</summary>
    public const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    /// <summary>NT AUTHORITY\SYSTEM, which Windows setup creates its own keys as.</summary>
    public const string SystemSid = "S-1-5-18";

    public const string WhyWindowsKey = "a key Windows owns (TrustedInstaller or SYSTEM)";

    /// <summary>Empty uninstall keys Windows setup leaves on every installation; never flagged, whoever owns them.</summary>
    public static readonly HashSet<string> WindowsUninstallStubs = new(StringComparer.OrdinalIgnoreCase)
    {
        "AddressBook", "Connection Manager", "DirectDrawEx", "DXM_Runtime", "Fontcore", "IE40", "IE4Data", "IE5BAKEX", "IEData",
        "MobileOptionPack", "MPlayer2", "SchedulingAgent", "WIC"
    };
    public const string WhyProtectedProgId = "one of Windows' own file types";
    public const string WhyAdvertised = "advertised by Windows Installer, which reinstalls a missing program on use";

    public const string Framing =
        "A health report with safe, backed-up fixes, for tidiness and troubleshooting. It will not make Windows faster: no registry clean does.";

    public const string ExpertRisk =
        "These can be false positives. Windows and installers register COM servers and services lazily (the file arrives on first use or with " +
        "the next update), a 32-bit program sees System32 and Program Files through WOW64 redirection, and packaged (MSIX) apps see a " +
        "virtualised registry and file system that this scan cannot. Nothing here is ticked for you; fix an entry only when you know the program is gone.";

    // ------------------------------------------------------------------ categories
    public static readonly RegistryCategoryInfo[] Categories =
    {
        new(RegistryCategory.FileTypeHandler, "File-type handlers", RegistrySafety.Safe,
            "Open, Edit and other verbs of a file type whose command runs a program that is no longer installed. Choosing them gives \"Windows cannot find…\".",
            "Removes that one verb (shell\\<verb>), not the file type.", 1),
        new(RegistryCategory.SharedDll, "Shared DLLs", RegistrySafety.Safe,
            "The SharedDLLs list counts how many programs use each shared file. An entry for a file that is gone only misleads the next installer.",
            "Removes the entry from the list.", 2),
        new(RegistryCategory.AppPath, "App Paths", RegistrySafety.Safe,
            "App Paths let Run (Win+R) start a program by name. An entry for a program that is gone makes Run fail with \"cannot find\".",
            "Removes the App Paths key for that program.", 3),
        new(RegistryCategory.UninstallEntry, "Orphaned uninstall entries", RegistrySafety.Safe,
            "Programs listed in Installed apps whose install folder and uninstaller have both gone. Uninstall can only fail for them.",
            "Removes the entry from the list; nothing is uninstalled or run.", 4),
        new(RegistryCategory.StartupEntry, "Startup entries", RegistrySafety.Safe,
            "Run and RunOnce entries that start a program that is no longer there, which fails quietly at every sign-in.",
            "Removes the Run / RunOnce value.", 5),
        new(RegistryCategory.MuiCache, "MUI cache", RegistrySafety.Safe,
            "The display names Explorer cached for programs you have run. Harmless, and the cache rebuilds itself; listed for tidiness.",
            "Removes the cached name.", 6),
        new(RegistryCategory.Font, "Fonts", RegistrySafety.Safe,
            "Font registrations whose font file is gone. Windows' own fonts are never checked.",
            "Removes the registration.", 7),
        new(RegistryCategory.SoundEvent, "Sounds", RegistrySafety.Safe,
            "Sound events (AppEvents) set to a .wav file that is gone, so the event plays nothing or the default beep.",
            "Sets the event to (None), as the Sound control panel does.", 8),
        new(RegistryCategory.EmptyKey, "Empty keys", RegistrySafety.Safe,
            "Keys with no values and no sub-keys, looked for only under App Paths and Uninstall, where an empty key does nothing.",
            "Removes the empty key.", 9),
        new(RegistryCategory.IfeoDebugger, "IFEO debuggers (security)", RegistrySafety.Security,
            "Image File Execution Options \"Debugger\" values run another program instead of the one you start. Developer tools use them; so does malware.",
            "Never fixed here. Review it on the Persistence page, which can reset it.", 10),
        new(RegistryCategory.ComServer, "COM / ActiveX servers (expert)", RegistrySafety.Expert,
            "Class registrations whose InprocServer32 DLL or LocalServer32 program is missing.",
            "Removes the CLSID key.", 11),
        new(RegistryCategory.ServiceImage, "Services (expert)", RegistrySafety.Expert,
            "Services and drivers whose ImagePath points at a file that is missing.",
            "Removes the service's key; Windows forgets the service at the next restart.", 12)
    };

    public static RegistryCategoryInfo InfoFor(RegistryCategory c) => Categories.First(x => x.Category == c);

    // ------------------------------------------------------------------ roots
    /// <summary>One key a scanner reads, always through the 64-bit view; <see cref="Wow64"/> marks a WOW6432Node copy.</summary>
    public sealed record RootRef(RegistryHive Hive, string Path, bool Wow64 = false);

    /// <summary>The keys every scanner reads. <see cref="System"/> is the real registry; <see cref="Seeded"/> is a test key.</summary>
    public sealed class Roots
    {
        public List<RootRef> Handlers { get; init; } = new();
        public List<RootRef> SharedDlls { get; init; } = new();
        public List<RootRef> AppPaths { get; init; } = new();
        public List<RootRef> Uninstall { get; init; } = new();
        public List<RootRef> Run { get; init; } = new();
        public List<RootRef> MuiCache { get; init; } = new();
        public List<RootRef> Fonts { get; init; } = new();
        public List<RootRef> Sounds { get; init; } = new();

        /// <summary>Parents whose direct children are checked for being empty: the short list known to be safe.</summary>
        public List<RootRef> EmptyKeyParents { get; init; } = new();

        public List<RootRef> Ifeo { get; init; } = new();
        public List<RootRef> Clsid { get; init; } = new();
        public List<RootRef> Services { get; init; } = new();

        /// <summary>True for a self-test key, where Windows' own-key guards still run but the protected file-type names do not apply.</summary>
        public bool IsSeeded { get; init; }

        public IEnumerable<RootRef> All => Handlers.Concat(SharedDlls).Concat(AppPaths).Concat(Uninstall).Concat(Run).Concat(MuiCache)
            .Concat(Fonts).Concat(Sounds).Concat(EmptyKeyParents).Concat(Ifeo).Concat(Clsid).Concat(Services);

        public static Roots System()
        {
            const string cv = @"Microsoft\Windows\CurrentVersion";
            var hkcu = RegistryHive.CurrentUser;
            var hklm = RegistryHive.LocalMachine;
            return new Roots
            {
                // HKLM\SOFTWARE\Classes is shared by both views for file types, so there is no WOW6432Node copy to read.
                Handlers = { new(hkcu, @"Software\Classes"), new(hklm, @"SOFTWARE\Classes") },
                SharedDlls = { new(hklm, @"SOFTWARE\" + cv + @"\SharedDLLs"), new(hklm, @"SOFTWARE\WOW6432Node\" + cv + @"\SharedDLLs", true) },
                AppPaths =
                {
                    new(hkcu, @"Software\" + cv + @"\App Paths"), new(hklm, @"SOFTWARE\" + cv + @"\App Paths"),
                    new(hklm, @"SOFTWARE\WOW6432Node\" + cv + @"\App Paths", true)
                },
                Uninstall =
                {
                    new(hkcu, @"Software\" + cv + @"\Uninstall"), new(hklm, @"SOFTWARE\" + cv + @"\Uninstall"),
                    new(hklm, @"SOFTWARE\WOW6432Node\" + cv + @"\Uninstall", true)
                },
                Run =
                {
                    new(hkcu, @"Software\" + cv + @"\Run"), new(hkcu, @"Software\" + cv + @"\RunOnce"),
                    new(hklm, @"SOFTWARE\" + cv + @"\Run"), new(hklm, @"SOFTWARE\" + cv + @"\RunOnce"),
                    new(hklm, @"SOFTWARE\WOW6432Node\" + cv + @"\Run", true), new(hklm, @"SOFTWARE\WOW6432Node\" + cv + @"\RunOnce", true)
                },
                MuiCache = { new(hkcu, @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache") },
                Fonts = { new(hkcu, @"Software\Microsoft\Windows NT\CurrentVersion\Fonts"), new(hklm, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts") },
                Sounds = { new(hkcu, @"AppEvents\Schemes\Apps") },
                EmptyKeyParents =
                {
                    new(hkcu, @"Software\" + cv + @"\App Paths"), new(hklm, @"SOFTWARE\" + cv + @"\App Paths"),
                    new(hklm, @"SOFTWARE\WOW6432Node\" + cv + @"\App Paths", true),
                    new(hkcu, @"Software\" + cv + @"\Uninstall"), new(hklm, @"SOFTWARE\" + cv + @"\Uninstall"),
                    new(hklm, @"SOFTWARE\WOW6432Node\" + cv + @"\Uninstall", true)
                },
                Ifeo =
                {
                    new(hklm, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options"),
                    new(hklm, @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Image File Execution Options", true)
                },
                Clsid =
                {
                    new(hkcu, @"Software\Classes\CLSID"), new(hkcu, @"Software\Classes\WOW6432Node\CLSID", true),
                    new(hklm, @"SOFTWARE\Classes\CLSID"), new(hklm, @"SOFTWARE\Classes\WOW6432Node\CLSID", true)
                },
                Services = { new(hklm, @"SYSTEM\CurrentControlSet\Services") }
            };
        }

        /// <summary>The same layout under one HKCU key the self-test owns.</summary>
        public static Roots Seeded(string hkcuRoot)
        {
            RootRef R(string sub, bool wow = false) => new(RegistryHive.CurrentUser, hkcuRoot + "\\" + sub, wow);
            return new Roots
            {
                IsSeeded = true,
                Handlers = { R("Classes") },
                SharedDlls = { R("SharedDLLs"), R("SharedDLLs32", true) },
                AppPaths = { R("App Paths") },
                Uninstall = { R("Uninstall") },
                Run = { R("Run") },
                MuiCache = { R("MuiCache") },
                Fonts = { R("Fonts") },
                Sounds = { R("AppEvents") },
                EmptyKeyParents = { R("App Paths"), R("Uninstall") },
                Ifeo = { R("IFEO") },
                Clsid = { R("CLSID") },
                Services = { R("Services") }
            };
        }
    }

    // ------------------------------------------------------------------ scan
    public sealed class ScanOptions
    {
        public Roots Roots { get; init; } = Roots.System();
        public bool IncludeExpert { get; init; } = true;
        public IReadOnlyList<string> Exclusions { get; init; } = Array.Empty<string>();
        public Func<string, PathProbe>? Probe { get; init; }
        public Func<char, DriveProbe>? Drive { get; init; }
    }

    /// <summary>Reads every category. Read-only: nothing in the registry or on disk is changed by a scan.</summary>
    public static RegistryScanResult Scan(ScanOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = new RegistryScanResult();
        var scanners = new List<(RegistryCategory Category, Action<Scanner> Run)>
        {
            (RegistryCategory.FileTypeHandler, s => s.Handlers()),
            (RegistryCategory.SharedDll, s => s.SharedDlls()),
            (RegistryCategory.AppPath, s => s.AppPaths()),
            (RegistryCategory.UninstallEntry, s => s.Uninstall()),
            (RegistryCategory.StartupEntry, s => s.Run()),
            (RegistryCategory.MuiCache, s => s.MuiCache()),
            (RegistryCategory.Font, s => s.Fonts()),
            (RegistryCategory.SoundEvent, s => s.Sounds()),
            (RegistryCategory.EmptyKey, s => s.EmptyKeys()),
            (RegistryCategory.IfeoDebugger, s => s.Ifeo())
        };
        if (options.IncludeExpert)
        {
            scanners.Add((RegistryCategory.ComServer, s => s.Clsid()));
            scanners.Add((RegistryCategory.ServiceImage, s => s.Services()));
        }

        var scanner = new Scanner(options, result, ct);
        foreach (var (category, run) in scanners)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report("Checking " + InfoFor(category).Name.ToLowerInvariant() + "…");
            result.StatsFor(category);
            try
            {
                run(scanner);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One category that cannot be read never sinks the rest of the scan.
                result.Problems.Add(InfoFor(category).Name + ": " + ex.Message);
            }
        }

        // The exclusions list hides entries before anyone sees them.
        var excluded = result.Findings.Where(f => IsExcluded(f, options.Exclusions)).ToList();
        foreach (var f in excluded) result.Findings.Remove(f);
        result.Excluded = excluded.Count;
        foreach (var stats in result.Stats.Values)
            stats.Flagged = result.Findings.Count(f => f.Category == stats.Category && f.TargetState != TargetState.DriveUnavailable);
        result.Duration = sw.Elapsed;
        return result;
    }

    /// <summary>True when an exclusion line is a prefix of the entry's key (HKCU\… or HKEY_CURRENT_USER\…) or of the file it points at.</summary>
    public static bool IsExcluded(RegistryFinding f, IEnumerable<string> exclusions)
    {
        foreach (var raw in exclusions)
        {
            var line = raw.Trim().TrimEnd('\\');
            if (line.Length < 4) continue;
            if (StartsWithSegment(f.ShortKey, line) || StartsWithSegment(f.FullKey, line)) return true;
            if (f.Target.Length > 0 && StartsWithSegment(f.Target, line)) return true;
        }
        return false;
    }

    private static bool StartsWithSegment(string text, string prefix) =>
        text.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase) ||
        (prefix.EndsWith('*') && text.StartsWith(prefix[..^1], StringComparison.OrdinalIgnoreCase));

    /// <summary>File types Windows itself defines. Their verbs are Windows' business even when a command looks dead.</summary>
    private static readonly HashSet<string> ProtectedProgIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "*", "AllFilesystemObjects", "Directory", "Drive", "Folder", "exefile", "batfile", "cmdfile", "comfile", "piffile", "lnkfile",
        "regfile", "scrfile", "Unknown", "Network", "NetworkExplorerPlugins", "Printers", "DesktopBackground", "InternetShortcut",
        "LibraryFolder", "Local Settings", "Extensions", "ActivatableClasses", "PackagedCom", "DeviceDisplayObject", "WOW6432Node",
        "CLSID", "Interface", "TypeLib", "AppID", "Installer", "SystemFileAssociations", "MIME", "Media Type", "FileType",
        "CompressedFolder", "Msi.Package", "Msi.Patch", "mscfile", "cplfile", "dllfile", "sysfile", "inffile", "inifile", "txtfile",
        "htmlfile", "VBSFile", "JSFile", "WSFFile", "WSHFile", "ms-settings", "search-ms", "Shell.Application"
    };

    private static readonly Regex ProtectedProgIdPrefix = new(@"^(AppX|AppXc?[0-9a-z]{20,}|Microsoft\.|Windows\.|ms-|MSEdge|CLSID\\|Wow6432Node)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? ProtectedProgIdReason(string progId) =>
        ProtectedProgIds.Contains(progId) || ProtectedProgIdPrefix.IsMatch(progId) ? WhyProtectedProgId : null;

    /// <summary>
    /// True when TrustedInstaller or SYSTEM owns the key, or when its owner cannot be read. Windows setup and servicing
    /// create their keys as one of those two (the empty AddressBook / IE40 / Fontcore uninstall keys are SYSTEM's), while an
    /// installer you run makes keys owned by Administrators or by you. A program installed by a service also gets SYSTEM
    /// keys and is passed over too: when unsure, it is Windows'.
    /// </summary>
    public static bool OwnedByWindows(RegistryKey key)
    {
        try
        {
            var owner = key.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            return owner is SecurityIdentifier sid && (sid.Value == TrustedInstallerSid || sid.Value == SystemSid);
        }
        catch
        {
            return true;
        }
    }

    public static bool OwnedByWindows(RegistryHive hive, string keyPath)
    {
        try
        {
            using var key = Open(hive, keyPath);
            return key is null || OwnedByWindows(key);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Opens a key through the 64-bit view (a 32-bit entry is addressed by its WOW6432Node path); null when it is not there.</summary>
    public static RegistryKey? Open(RegistryHive hive, string path, bool writable = false)
    {
        if (path.Length == 0) return null; // a scanner never works on a hive root
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        return root.OpenSubKey(path, writable);
    }

    /// <summary>A value as text, environment variables left unexpanded; null for binary and numeric data.</summary>
    public static string? Raw(RegistryKey? key, string name)
    {
        try
        {
            return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) switch
            {
                string s => s,
                string[] m => m.FirstOrDefault(x => x.Length > 0),
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The executable a MUI cache value is about: "C:\x\app.exe.FriendlyAppName" → "C:\x\app.exe".</summary>
    public static string MuiPath(string valueName)
    {
        var slash = valueName.LastIndexOf('\\');
        var dot = valueName.LastIndexOf('.');
        if (dot > slash && slash >= 0)
        {
            var head = valueName[..dot];
            if (Path.HasExtension(head)) return head;
        }
        return valueName;
    }

    private static readonly Regex BenignDebugger = new(@"(vsjitdebugger|windbg|procdump|drwtsn32|ntsd|cdb\.exe|devenv)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The scanners, sharing one result and one set of guards.</summary>
    private sealed class Scanner
    {
        private readonly ScanOptions _o;
        private readonly RegistryScanResult _r;
        private readonly CancellationToken _ct;

        public Scanner(ScanOptions o, RegistryScanResult r, CancellationToken ct)
        {
            _o = o;
            _r = r;
            _ct = ct;
        }

        private TargetContext Ctx(RootRef root, bool command) => new()
        {
            IsCommand = command,
            Wow64 = root.Wow64,
            MachineWide = root.Hive == RegistryHive.LocalMachine,
            Probe = _o.Probe ?? RegistryTargets.ProbeFileSystem,
            Drive = _o.Drive ?? RegistryTargets.ProbeDrive
        };

        private static string[] SubKeys(RegistryKey key)
        {
            try { return key.GetSubKeyNames(); } catch { return Array.Empty<string>(); }
        }

        private static string[] Values(RegistryKey key)
        {
            try { return key.GetValueNames(); } catch { return Array.Empty<string>(); }
        }

        /// <summary>Records the verdict: a finding for Missing / drive-unavailable, a tally for everything else.</summary>
        private bool Judge(RegistryCategory category, TargetCheck check)
        {
            var stats = _r.StatsFor(category);
            stats.Checked++;
            switch (check.State)
            {
                case TargetState.Missing:
                    return true;
                case TargetState.DriveUnavailable:
                    stats.DriveUnavailable++;
                    return true;
                case TargetState.Skipped:
                    stats.Skip(check.Reason.Split(" (")[0]);
                    return false;
                case TargetState.NotAPath:
                    stats.Skip("not a file path");
                    return false;
                default:
                    return false;
            }
        }

        /// <summary>The key-level guard: a key Windows owns is never flagged, whatever it points at.</summary>
        private bool WindowsKey(RegistryCategory category, RegistryHive hive, string keyPath)
        {
            if (!OwnedByWindows(hive, keyPath)) return false;
            _r.StatsFor(category).Skip(WhyWindowsKey);
            return true;
        }

        private void Add(RegistryFinding f) => _r.Findings.Add(f);

        private static string DriveNote(TargetCheck c) =>
            c.State == TargetState.DriveUnavailable ? "Drive not available: " + c.Reason + ". Left unticked; it may come back when the drive does." : "";

        // ---- file-type handlers ------------------------------------------------------------------------
        public void Handlers()
        {
            foreach (var root in _o.Roots.Handlers)
            {
                using var classes = Open(root.Hive, root.Path);
                if (classes is null) continue;
                var progIds = new List<string>();
                foreach (var name in SubKeys(classes))
                {
                    if (name.StartsWith('.')) continue;
                    if (name.Equals("Applications", StringComparison.OrdinalIgnoreCase))
                    {
                        using var apps = classes.OpenSubKey(name);
                        if (apps is not null) progIds.AddRange(SubKeys(apps).Select(a => "Applications\\" + a));
                        continue;
                    }
                    if (!_o.Roots.IsSeeded && ProtectedProgIdReason(name) is not null) continue;
                    progIds.Add(name);
                }
                foreach (var progId in progIds)
                {
                    _ct.ThrowIfCancellationRequested();
                    RegistryKey? shell;
                    try { shell = classes.OpenSubKey(progId + @"\shell"); } catch { continue; }
                    if (shell is null) continue;
                    using (shell)
                    {
                        foreach (var verb in SubKeys(shell))
                        {
                            using var command = SafeOpen(shell, verb + @"\command");
                            if (command is null) continue;
                            var raw = Raw(command, "");
                            if (string.IsNullOrWhiteSpace(raw)) continue;
                            // A verb handled by a COM object (DelegateExecute) does not run the command line at all.
                            if (Values(command).Any(v => v.Equals("DelegateExecute", StringComparison.OrdinalIgnoreCase)))
                            {
                                _r.StatsFor(RegistryCategory.FileTypeHandler).Skip("handled by a COM delegate");
                                continue;
                            }
                            // A Windows Installer advertised verb keeps a Darwin descriptor in a value named "command"; the
                            // shell runs that, and Windows Installer puts a missing program back (install on first use).
                            if (Values(command).Any(v => v.Equals("command", StringComparison.OrdinalIgnoreCase)))
                            {
                                _r.StatsFor(RegistryCategory.FileTypeHandler).Skip(WhyAdvertised);
                                continue;
                            }
                            var check = RegistryTargets.Check(raw, Ctx(root, command: true));
                            if (!Judge(RegistryCategory.FileTypeHandler, check)) continue;
                            var keyPath = root.Path + "\\" + progId + @"\shell\" + verb;
                            if (WindowsKey(RegistryCategory.FileTypeHandler, root.Hive, keyPath)) continue;
                            Add(new RegistryFinding
                            {
                                Category = RegistryCategory.FileTypeHandler,
                                Safety = RegistrySafety.Safe,
                                Hive = root.Hive,
                                KeyPath = keyPath,
                                Wow64 = root.Wow64,
                                Fix = RegistryFixKind.DeleteKey,
                                Name = progId.Replace("Applications\\", "") + " › " + verb,
                                Evidence = raw,
                                EvidenceSubKey = "command",
                                EvidenceValue = "",
                                Target = check.Path,
                                TargetState = check.State,
                                Why = $"The \"{verb}\" verb of {progId} runs {check.Path}, which is not there.",
                                Note = DriveNote(check)
                            });
                        }
                    }
                }
            }
        }

        private static RegistryKey? SafeOpen(RegistryKey parent, string sub)
        {
            try { return parent.OpenSubKey(sub); } catch { return null; }
        }

        // ---- SharedDLLs ---------------------------------------------------------------------------------
        public void SharedDlls()
        {
            foreach (var root in _o.Roots.SharedDlls)
            {
                using var key = Open(root.Hive, root.Path);
                if (key is null) continue;
                foreach (var name in Values(key))
                {
                    _ct.ThrowIfCancellationRequested();
                    if (name.Length == 0) continue;
                    var check = RegistryTargets.Check(name, Ctx(root, command: false));
                    if (!Judge(RegistryCategory.SharedDll, check)) continue;
                    Add(new RegistryFinding
                    {
                        Category = RegistryCategory.SharedDll,
                        Safety = RegistrySafety.Safe,
                        Hive = root.Hive,
                        KeyPath = root.Path,
                        Wow64 = root.Wow64,
                        ValueNames = { name },
                        Fix = RegistryFixKind.DeleteValues,
                        Name = Path.GetFileName(name),
                        Evidence = name,
                        EvidenceValue = name,
                        EvidenceIsName = true,
                        Target = check.Path,
                        TargetState = check.State,
                        Why = $"SharedDLLs still counts {name}, but the file is gone.",
                        Note = DriveNote(check)
                    });
                }
            }
        }

        // ---- App Paths ----------------------------------------------------------------------------------
        public void AppPaths()
        {
            foreach (var root in _o.Roots.AppPaths)
            {
                using var key = Open(root.Hive, root.Path);
                if (key is null) continue;
                foreach (var name in SubKeys(key))
                {
                    _ct.ThrowIfCancellationRequested();
                    using var app = SafeOpen(key, name);
                    var raw = Raw(app, "");
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    var check = RegistryTargets.Check(raw, Ctx(root, command: false));
                    if (!Judge(RegistryCategory.AppPath, check)) continue;
                    var keyPath = root.Path + "\\" + name;
                    if (WindowsKey(RegistryCategory.AppPath, root.Hive, keyPath)) continue;
                    Add(new RegistryFinding
                    {
                        Category = RegistryCategory.AppPath,
                        Safety = RegistrySafety.Safe,
                        Hive = root.Hive,
                        KeyPath = keyPath,
                        Wow64 = root.Wow64,
                        Fix = RegistryFixKind.DeleteKey,
                        Name = name,
                        Evidence = raw,
                        Target = check.Path,
                        TargetState = check.State,
                        Why = $"Typing {name} in Run would start {check.Path}, which is not there.",
                        Note = DriveNote(check)
                    });
                }
            }
        }

        // ---- uninstall entries --------------------------------------------------------------------------
        public void Uninstall()
        {
            var stats = _r.StatsFor(RegistryCategory.UninstallEntry);
            foreach (var root in _o.Roots.Uninstall)
            {
                using var key = Open(root.Hive, root.Path);
                if (key is null) continue;
                foreach (var name in SubKeys(key))
                {
                    _ct.ThrowIfCancellationRequested();
                    using var entry = SafeOpen(key, name);
                    if (entry is null) continue;
                    var display = Raw(entry, "DisplayName");
                    if (string.IsNullOrWhiteSpace(display)) continue;
                    if (entry.GetValue("SystemComponent") is int sc && sc == 1) { stats.Checked++; stats.Skip("a Windows component"); continue; }
                    if (entry.GetValue("WindowsInstaller") is int wi && wi == 1) { stats.Checked++; stats.Skip(RegistryTargets.WhyInstaller); continue; }
                    if (Raw(entry, "ParentKeyName") is { Length: > 0 } || Raw(entry, "ReleaseType") is { Length: > 0 })
                    {
                        stats.Checked++;
                        stats.Skip("an update of another program");
                        continue;
                    }
                    var uninstall = Raw(entry, "UninstallString");
                    if (string.IsNullOrWhiteSpace(uninstall)) { stats.Checked++; stats.Skip("no uninstaller recorded"); continue; }
                    var check = RegistryTargets.Check(uninstall, Ctx(root, command: true));
                    if (!Judge(RegistryCategory.UninstallEntry, check)) continue;

                    // Both must be gone: the uninstaller and the install folder (or, when none was recorded, the
                    // uninstaller's own folder). A program that left its folder behind is not an orphan.
                    var location = Raw(entry, "InstallLocation")?.Trim().Trim('"') ?? "";
                    var folder = location.Length > 0 ? location : Path.GetDirectoryName(check.Path) ?? "";
                    var folderCheck = folder.Length == 0 ? new TargetCheck(TargetState.Skipped, "", "no folder") : RegistryTargets.Check(folder, Ctx(root, command: false));
                    if (check.State == TargetState.Missing && folderCheck.State != TargetState.Missing)
                    {
                        stats.Skip(folderCheck.State == TargetState.Present ? "the install folder is still there" : "the install folder could not be judged");
                        continue;
                    }
                    var keyPath = root.Path + "\\" + name;
                    if (WindowsKey(RegistryCategory.UninstallEntry, root.Hive, keyPath)) continue;
                    var f = new RegistryFinding
                    {
                        Category = RegistryCategory.UninstallEntry,
                        Safety = RegistrySafety.Safe,
                        Hive = root.Hive,
                        KeyPath = keyPath,
                        Wow64 = root.Wow64,
                        Fix = RegistryFixKind.DeleteKey,
                        Name = display.Trim(),
                        Evidence = uninstall,
                        EvidenceValue = "UninstallString",
                        Target = check.Path,
                        TargetState = check.State,
                        Why = $"{display.Trim()} is listed as installed, but its uninstaller ({check.Path}) and its folder ({folder}) are both gone.",
                        Note = DriveNote(check)
                    };
                    f.Details.Add(("Display name", display.Trim()));
                    if (Raw(entry, "Publisher") is { Length: > 0 } pub) f.Details.Add(("Publisher", pub));
                    if (Raw(entry, "DisplayVersion") is { Length: > 0 } ver) f.Details.Add(("Version", ver));
                    f.Details.Add(("Install location", location.Length > 0 ? location + " (gone)" : "not recorded; the uninstaller's folder is gone"));
                    Add(f);
                }
            }
        }

        // ---- Run / RunOnce ------------------------------------------------------------------------------
        public void Run()
        {
            foreach (var root in _o.Roots.Run)
            {
                using var key = Open(root.Hive, root.Path);
                if (key is null) continue;
                foreach (var name in Values(key))
                {
                    _ct.ThrowIfCancellationRequested();
                    var raw = Raw(key, name);
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    var check = RegistryTargets.Check(raw, Ctx(root, command: true));
                    if (!Judge(RegistryCategory.StartupEntry, check)) continue;
                    Add(new RegistryFinding
                    {
                        Category = RegistryCategory.StartupEntry,
                        Safety = RegistrySafety.Safe,
                        Hive = root.Hive,
                        KeyPath = root.Path,
                        Wow64 = root.Wow64,
                        ValueNames = { name },
                        Fix = RegistryFixKind.DeleteValues,
                        Name = name.Length == 0 ? "(Default)" : name,
                        Evidence = raw,
                        EvidenceValue = name,
                        Target = check.Path,
                        TargetState = check.State,
                        Why = $"At every sign-in Windows tries to start {check.Path}, which is not there.",
                        Note = DriveNote(check)
                    });
                }
            }
        }

        // ---- MUI cache ----------------------------------------------------------------------------------
        public void MuiCache()
        {
            foreach (var root in _o.Roots.MuiCache)
            {
                using var key = Open(root.Hive, root.Path);
                if (key is null) continue;
                foreach (var group in Values(key).Where(n => n.Contains('\\')).GroupBy(MuiPath, StringComparer.OrdinalIgnoreCase))
                {
                    _ct.ThrowIfCancellationRequested();
                    var check = RegistryTargets.Check(group.Key, Ctx(root, command: false));
                    if (!Judge(RegistryCategory.MuiCache, check)) continue;
                    var names = group.ToList();
                    Add(new RegistryFinding
                    {
                        Category = RegistryCategory.MuiCache,
                        Safety = RegistrySafety.Safe,
                        Hive = root.Hive,
                        KeyPath = root.Path,
                        Wow64 = root.Wow64,
                        ValueNames = names,
                        Fix = RegistryFixKind.DeleteValues,
                        Name = Path.GetFileName(check.Path.Length > 0 ? check.Path : group.Key),
                        Evidence = names[0],
                        EvidenceValue = names[0],
                        EvidenceIsName = true,
                        Target = check.Path,
                        TargetState = check.State,
                        Why = $"Explorer cached a name for {check.Path}, which is not there any more.",
                        Note = DriveNote(check)
                    });
                }
            }
        }

        // ---- fonts --------------------------------------------------------------------------------------
        public void Fonts()
        {
            foreach (var root in _o.Roots.Fonts)
            {
                using var key = Open(root.Hive, root.Path);
                if (key is null) continue;
                foreach (var name in Values(key))
                {
                    _ct.ThrowIfCancellationRequested();
                    var raw = Raw(key, name);
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    // A bare file name is a font in Windows' own Fonts folder: never ours to judge.
                    var check = RegistryTargets.Check(raw, Ctx(root, command: false));
                    if (!Judge(RegistryCategory.Font, check)) continue;
                    Add(new RegistryFinding
                    {
                        Category = RegistryCategory.Font,
                        Safety = RegistrySafety.Safe,
                        Hive = root.Hive,
                        KeyPath = root.Path,
                        Wow64 = root.Wow64,
                        ValueNames = { name },
                        Fix = RegistryFixKind.DeleteValues,
                        Name = name,
                        Evidence = raw,
                        EvidenceValue = name,
                        Target = check.Path,
                        TargetState = check.State,
                        Why = $"The font \"{name}\" is registered to {check.Path}, which is not there.",
                        Note = DriveNote(check)
                    });
                }
            }
        }

        // ---- sounds -------------------------------------------------------------------------------------
        public void Sounds()
        {
            foreach (var root in _o.Roots.Sounds)
            {
                using var apps = Open(root.Hive, root.Path);
                if (apps is null) continue;
                foreach (var app in SubKeys(apps))
                {
                    using var appKey = SafeOpen(apps, app);
                    if (appKey is null) continue;
                    foreach (var ev in SubKeys(appKey))
                    {
                        using var evKey = SafeOpen(appKey, ev);
                        if (evKey is null) continue;
                        foreach (var scheme in SubKeys(evKey))
                        {
                            _ct.ThrowIfCancellationRequested();
                            using var schemeKey = SafeOpen(evKey, scheme);
                            var raw = Raw(schemeKey, "");
                            if (string.IsNullOrWhiteSpace(raw)) continue;
                            if (!raw.Trim().Trim('"').EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                            {
                                _r.StatsFor(RegistryCategory.SoundEvent).Checked++;
                                _r.StatsFor(RegistryCategory.SoundEvent).Skip("not a .wav file");
                                continue;
                            }
                            var check = RegistryTargets.Check(raw, Ctx(root, command: false));
                            if (!Judge(RegistryCategory.SoundEvent, check)) continue;
                            Add(new RegistryFinding
                            {
                                Category = RegistryCategory.SoundEvent,
                                Safety = RegistrySafety.Safe,
                                Hive = root.Hive,
                                KeyPath = root.Path + "\\" + app + "\\" + ev + "\\" + scheme,
                                Wow64 = root.Wow64,
                                ValueNames = { "" },
                                Fix = RegistryFixKind.ClearDefaultValue,
                                Name = app + " › " + ev + (scheme.Equals(".Current", StringComparison.OrdinalIgnoreCase) ? "" : " (" + scheme.TrimStart('.') + ")"),
                                Evidence = raw,
                                Target = check.Path,
                                TargetState = check.State,
                                Why = $"The sound for {ev} is {check.Path}, which is not there.",
                                Note = DriveNote(check)
                            });
                        }
                    }
                }
            }
        }

        // ---- empty keys ---------------------------------------------------------------------------------
        public void EmptyKeys()
        {
            var stats = _r.StatsFor(RegistryCategory.EmptyKey);
            foreach (var root in _o.Roots.EmptyKeyParents)
            {
                using var parent = Open(root.Hive, root.Path);
                if (parent is null) continue;
                foreach (var name in SubKeys(parent))
                {
                    _ct.ThrowIfCancellationRequested();
                    using var child = SafeOpen(parent, name);
                    if (child is null) continue;
                    stats.Checked++;
                    if (child.ValueCount != 0 || child.SubKeyCount != 0) continue;
                    if (WindowsUninstallStubs.Contains(name)) { stats.Skip("one of Windows' own placeholder keys"); continue; }
                    if (OwnedByWindows(child)) { stats.Skip(WhyWindowsKey); continue; }
                    Add(new RegistryFinding
                    {
                        Category = RegistryCategory.EmptyKey,
                        Safety = RegistrySafety.Safe,
                        Hive = root.Hive,
                        KeyPath = root.Path + "\\" + name,
                        Wow64 = root.Wow64,
                        Fix = RegistryFixKind.DeleteKey,
                        Name = name,
                        TargetState = TargetState.NotAPath,
                        Why = "An empty key: no values and no sub-keys. Under " + Path.GetFileName(root.Path) + " it does nothing."
                    });
                }
            }
        }

        // ---- IFEO debuggers (security, never fixed) -----------------------------------------------------
        public void Ifeo()
        {
            var stats = _r.StatsFor(RegistryCategory.IfeoDebugger);
            foreach (var root in _o.Roots.Ifeo)
            {
                using var ifeo = Open(root.Hive, root.Path);
                if (ifeo is null) continue;
                foreach (var name in SubKeys(ifeo))
                {
                    using var k = SafeOpen(ifeo, name);
                    var debugger = Raw(k, "Debugger");
                    stats.Checked++;
                    if (string.IsNullOrWhiteSpace(debugger)) continue;
                    var benign = BenignDebugger.IsMatch(debugger);
                    Add(new RegistryFinding
                    {
                        Category = RegistryCategory.IfeoDebugger,
                        Safety = RegistrySafety.Security,
                        Hive = root.Hive,
                        KeyPath = root.Path + "\\" + name,
                        Wow64 = root.Wow64,
                        ValueNames = { "Debugger" },
                        Fix = RegistryFixKind.None,
                        Name = name,
                        Evidence = debugger,
                        EvidenceValue = "Debugger",
                        Target = debugger,
                        TargetState = TargetState.NotAPath,
                        Why = $"Whenever {name} starts, Windows runs \"{debugger}\" instead and hands it the original.",
                        Note = benign ? "This looks like a developer debugger. Review it on the Persistence page." :
                            "Security issue: review it on the Persistence page, which can reset it. Registry Health never changes it."
                    });
                }
            }
        }

        // ---- COM servers (expert) -----------------------------------------------------------------------
        public void Clsid()
        {
            foreach (var root in _o.Roots.Clsid)
            {
                using var clsids = Open(root.Hive, root.Path);
                if (clsids is null) continue;
                foreach (var id in SubKeys(clsids))
                {
                    _ct.ThrowIfCancellationRequested();
                    if (!id.StartsWith('{')) continue;
                    using var clsid = SafeOpen(clsids, id);
                    if (clsid is null) continue;
                    foreach (var (server, command) in new[] { ("InprocServer32", false), ("LocalServer32", true) })
                    {
                        using var s = SafeOpen(clsid, server);
                        var raw = Raw(s, "");
                        if (s is null || string.IsNullOrWhiteSpace(raw)) continue;
                        // .NET classes are served by mscoree.dll with the real assembly in a value of their own.
                        if (raw.Contains("mscoree.dll", StringComparison.OrdinalIgnoreCase) ||
                            Values(s).Any(v => v.Equals("Assembly", StringComparison.OrdinalIgnoreCase) || v.Equals("CodeBase", StringComparison.OrdinalIgnoreCase)))
                        {
                            _r.StatsFor(RegistryCategory.ComServer).Skip("a .NET class");
                            continue;
                        }
                        // The same Darwin descriptor for an advertised COM server: a value named after the server key.
                        if (Values(s).Any(v => v.Equals(server, StringComparison.OrdinalIgnoreCase)))
                        {
                            _r.StatsFor(RegistryCategory.ComServer).Skip(WhyAdvertised);
                            continue;
                        }
                        var check = RegistryTargets.Check(raw, Ctx(root, command));
                        if (!Judge(RegistryCategory.ComServer, check)) continue;
                        var keyPath = root.Path + "\\" + id;
                        if (WindowsKey(RegistryCategory.ComServer, root.Hive, keyPath)) continue;
                        var friendly = Raw(clsid, "");
                        Add(new RegistryFinding
                        {
                            Category = RegistryCategory.ComServer,
                            Safety = RegistrySafety.Expert,
                            Hive = root.Hive,
                            KeyPath = keyPath,
                            Wow64 = root.Wow64,
                            Fix = RegistryFixKind.DeleteKey,
                            Name = string.IsNullOrWhiteSpace(friendly) ? id : friendly + " " + id,
                            Evidence = raw,
                            EvidenceSubKey = server,
                            Target = check.Path,
                            TargetState = check.State,
                            Why = $"{server} of {id} is {check.Path}, which is not there.",
                            Note = check.State == TargetState.DriveUnavailable ? DriveNote(check) : "Expert: may be registered lazily, or seen differently by 32-bit or packaged programs."
                        });
                        break;
                    }
                }
            }
        }

        // ---- services (expert) --------------------------------------------------------------------------
        public void Services()
        {
            foreach (var root in _o.Roots.Services)
            {
                using var services = Open(root.Hive, root.Path);
                if (services is null) continue;
                foreach (var name in SubKeys(services))
                {
                    _ct.ThrowIfCancellationRequested();
                    using var svc = SafeOpen(services, name);
                    var raw = Raw(svc, "ImagePath");
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    var check = RegistryTargets.Check(raw, Ctx(root, command: true));
                    if (!Judge(RegistryCategory.ServiceImage, check)) continue;
                    var keyPath = root.Path + "\\" + name;
                    if (WindowsKey(RegistryCategory.ServiceImage, root.Hive, keyPath)) continue;
                    var display = Raw(svc, "DisplayName");
                    Add(new RegistryFinding
                    {
                        Category = RegistryCategory.ServiceImage,
                        Safety = RegistrySafety.Expert,
                        Hive = root.Hive,
                        KeyPath = keyPath,
                        Wow64 = root.Wow64,
                        Fix = RegistryFixKind.DeleteKey,
                        Name = display is { Length: > 0 } && !display.StartsWith('@') ? display + " (" + name + ")" : name,
                        Evidence = raw,
                        EvidenceValue = "ImagePath",
                        Target = check.Path,
                        TargetState = check.State,
                        Why = $"The service {name} starts {check.Path}, which is not there.",
                        Note = check.State == TargetState.DriveUnavailable ? DriveNote(check) : "Expert: removing a service key takes effect at the next restart."
                    });
                }
            }
        }
    }

    // ------------------------------------------------------------------ fixing
    /// <summary>Why a finding cannot be fixed right now, in the words the UI shows; null when it can.</summary>
    public static string? BlockedReason(RegistryFinding f, bool elevated)
    {
        if (f.Safety == RegistrySafety.Security)
            return "A security finding is never changed here. Review it on the Persistence page.";
        if (f.Fix == RegistryFixKind.None) return "There is nothing to fix.";
        if (f.IsMachineWide && !elevated)
            return "This entry is machine-wide (HKLM). Changing it needs administrator rights: use “Restart as administrator”.";
        return null;
    }

    public sealed class FixOptions
    {
        /// <summary>Offer System Restore a checkpoint before the first change (needs administrator rights).</summary>
        public bool RestorePointFirst { get; init; } = true;

        /// <summary>Hard limit for the self-test: anything outside this HKCU key is refused, whatever the caller passed.</summary>
        public string? OnlyUnder { get; init; }

        /// <summary>Overrides the elevation check (the self-test's standard-user assertions).</summary>
        public bool? Elevated { get; init; }
    }

    public sealed class FixOutcome
    {
        public int Fixed { get; set; }
        public int Changed { get; set; }
        public int Failed { get; set; }
        public List<(RegistryFinding Finding, string Reason)> Refused { get; } = new();
        public List<string> Problems { get; } = new();
        public string? RunId { get; set; }
        public string? RunFolder { get; set; }
        public int Exports { get; set; }
        public string RestorePoint { get; set; } = "";

        public string Summary =>
            $"{Fixed} entr{(Fixed == 1 ? "y" : "ies")} fixed"
            + (Changed > 0 ? $", {Changed} left alone because they changed since the scan" : "")
            + (Failed > 0 ? $", {Failed} failed" : "")
            + (Refused.Count > 0 ? $", {Refused.Count} not allowed ({Refused[0].Reason})" : "")
            + (Exports > 0 ? $". Backed up first: {Exports} key(s) exported to the Restore Center." : ".");
    }

    /// <summary>
    /// Fixes findings. Each key a fix touches is exported to a .reg file in a new Restore Center run first, and a
    /// key whose export fails is left alone. Each entry is re-read just before it changes and left alone if it no
    /// longer matches what the scan saw.
    /// </summary>
    public static async Task<FixOutcome> FixAsync(IReadOnlyList<RegistryFinding> findings, FixOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        var outcome = new FixOutcome();
        var elevated = options.Elevated ?? Elevation.IsElevated();
        var todo = new List<RegistryFinding>();
        foreach (var f in findings)
        {
            var reason = BlockedReason(f, elevated);
            if (reason is null && options.OnlyUnder is { } only &&
                !(f.Hive == RegistryHive.CurrentUser && f.KeyPath.StartsWith(only + "\\", StringComparison.OrdinalIgnoreCase)))
                reason = "Outside the self-test's own key; refused.";
            if (reason is not null)
            {
                outcome.Refused.Add((f, reason));
                f.Outcome = "Left alone: " + reason;
                continue;
            }
            todo.Add(f);
        }
        if (todo.Count == 0)
        {
            if (outcome.Refused.Count > 0) ActionLog.Write(AppKey, "fix", outcome.Refused.Count + " entr(ies)", 0, "refused: " + outcome.Refused[0].Reason);
            return outcome;
        }

        if (options.RestorePointFirst)
        {
            if (elevated)
            {
                progress?.Report("Creating a restore point…");
                var rp = await Task.Run(() => RestorePoints.Create("Device Advisor: Registry Health fixes"), ct).ConfigureAwait(false);
                outcome.RestorePoint = rp.Message;
            }
            else
            {
                outcome.RestorePoint = "No restore point: creating one needs administrator rights. Every change still has its registry backup.";
            }
        }

        var run = FileOps.BeginRun(AppKey, DeleteMode.Backup, $"Registry Health: {todo.Count} entr{(todo.Count == 1 ? "y" : "ies")}");
        var log = new List<object>();
        try
        {
            foreach (var group in todo.GroupBy(f => f.HiveShort + "\\" + f.BackupKey, StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                var first = group.First();
                progress?.Report("Backing up " + first.ShortKey + "…");
                // A key deleted outright is a whole-key .reg export. Removing or clearing values inside a key that stays
                // backs up only those values, so a restore cannot bring back anything else that left the key later.
                var wholeKey = group.Any(f => f.Fix == RegistryFixKind.DeleteKey);
                string? valueFile = null;
                ActionResult export;
                if (wholeKey)
                    export = await RegistryBackup.ExportKeyAsync(AppKey, first.HiveShort, first.BackupKey, run, true).ConfigureAwait(false);
                else
                    (export, valueFile) = RegistryBackup.SaveValues(AppKey, first.HiveShort, first.BackupKey, group.SelectMany(f => f.ValueNames), run);
                if (!export.Ok)
                {
                    foreach (var f in group)
                    {
                        outcome.Failed++;
                        f.Outcome = "Left alone: its backup export failed — " + export.Message;
                    }
                    outcome.Problems.Add(first.ShortKey + " was left alone because its backup export failed — " + export.Message);
                    continue;
                }
                outcome.Exports++;
                foreach (var f in group)
                {
                    ct.ThrowIfCancellationRequested();
                    var changed = Recheck(f);
                    if (changed is not null)
                    {
                        outcome.Changed++;
                        f.Outcome = "Left alone: " + changed;
                        ActionLog.Write(AppKey, "registry:" + f.Fix, f.ShortKey + " " + f.ValueText, 0, "left alone: " + changed);
                        continue;
                    }
                    var r = Apply(f);
                    ActionLog.Write(AppKey, "registry:" + f.Fix, f.ShortKey + (f.ValueNames.Count > 0 ? " › " + f.ValueText : ""), 0, r.Ok ? "ok" : "failed: " + r.Message);
                    if (r.Ok)
                    {
                        outcome.Fixed++;
                        f.Outcome = "Fixed";
                    }
                    else
                    {
                        outcome.Failed++;
                        f.Outcome = "Failed: " + r.Message;
                        outcome.Problems.Add(f.ShortKey + ": " + r.Message);
                    }
                    log.Add(new { category = f.Category.ToString(), key = f.FullKey, values = f.ValueNames, fix = f.Fix.ToString(), evidence = f.Evidence, target = f.Target, export = wholeKey ? "whole key" : "values", result = f.Outcome });
                }
                if (valueFile is not null) RegistryBackup.RecordValuesAfter(valueFile);
            }
        }
        finally
        {
            try
            {
                if (log.Count > 0)
                    File.WriteAllText(Path.Combine(RegistryBackup.FolderIn(run.Folder), "fixes.json"), JsonSerializer.Serialize(log, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch
            {
            }
            run.Complete();
            // A run that changed nothing (every export failed, or every entry changed since the scan) has nothing to
            // undo, and is not left in the Restore Center.
            if (outcome.Fixed == 0 && run.HasBackupFolder)
            {
                var empty = FileOps.ListRuns(AppKey).FirstOrDefault(r => r.RunId == run.RunId);
                if (empty is not null) FileOps.DeleteRun(empty);
            }
            outcome.RunId = run.HasBackupFolder ? run.RunId : null;
            outcome.RunFolder = run.HasBackupFolder ? run.Folder : null;
            ActionLog.Write(AppKey, "fix", todo.Count + " entr(ies)", 0, outcome.Summary);
        }
        return outcome;
    }

    /// <summary>The parser settings a finding was judged with, so the re-check just before a fix sees it the same way.</summary>
    private static TargetContext ContextFor(RegistryFinding f) => new()
    {
        IsCommand = f.Category is RegistryCategory.FileTypeHandler or RegistryCategory.UninstallEntry or RegistryCategory.StartupEntry or RegistryCategory.ServiceImage
                    || (f.Category == RegistryCategory.ComServer && f.EvidenceSubKey == "LocalServer32"),
        Wow64 = f.Wow64,
        MachineWide = f.IsMachineWide
    };

    /// <summary>Reads the entry again. Null when it is still exactly what the scan saw; otherwise what changed.</summary>
    public static string? Recheck(RegistryFinding f)
    {
        try
        {
            using var key = Open(f.Hive, f.KeyPath);
            if (key is null) return "the key is already gone";
            if (f.Category == RegistryCategory.EmptyKey)
                return key.ValueCount == 0 && key.SubKeyCount == 0 ? null : "the key is no longer empty";
            string? current;
            if (f.EvidenceIsName)
            {
                var names = key.GetValueNames();
                if (!f.ValueNames.Any(n => names.Contains(n, StringComparer.OrdinalIgnoreCase))) return "the value is already gone";
                current = f.Evidence;
            }
            else
            {
                using var sub = f.EvidenceSubKey.Length == 0 ? null : key.OpenSubKey(f.EvidenceSubKey);
                current = Raw(f.EvidenceSubKey.Length == 0 ? key : sub, f.EvidenceValue);
                if (current != f.Evidence) return "its data changed since the scan";
            }
            var path = f.Category == RegistryCategory.MuiCache ? MuiPath(current!) : current;
            var check = RegistryTargets.Check(path, ContextFor(f));
            return check.State is TargetState.Missing or TargetState.DriveUnavailable ? null : "it now points at something that is there (" + check.Reason + ")";
        }
        catch (Exception ex)
        {
            return "it could not be read again: " + ex.Message;
        }
    }

    private static ActionResult Apply(RegistryFinding f)
    {
        try
        {
            switch (f.Fix)
            {
                case RegistryFixKind.DeleteValues:
                {
                    using var key = Open(f.Hive, f.KeyPath, writable: true);
                    if (key is null) return ActionResult.Failure("the key could not be opened for writing");
                    foreach (var name in f.ValueNames) key.DeleteValue(name, false);
                    return ActionResult.Success("removed");
                }
                case RegistryFixKind.ClearDefaultValue:
                {
                    using var key = Open(f.Hive, f.KeyPath, writable: true);
                    if (key is null) return ActionResult.Failure("the key could not be opened for writing");
                    var kind = key.GetValueKind("");
                    key.SetValue("", "", kind == RegistryValueKind.ExpandString ? RegistryValueKind.ExpandString : RegistryValueKind.String);
                    return ActionResult.Success("set to (None)");
                }
                case RegistryFixKind.DeleteKey:
                {
                    var cut = f.KeyPath.LastIndexOf('\\');
                    if (cut <= 0) return ActionResult.Failure("refusing to delete a top-level key");
                    using var parent = Open(f.Hive, f.KeyPath[..cut], writable: true);
                    if (parent is null) return ActionResult.Failure("the parent key could not be opened for writing");
                    parent.DeleteSubKeyTree(f.KeyPath[(cut + 1)..], false);
                    return ActionResult.Success("removed");
                }
                default:
                    return ActionResult.Failure("there is nothing to fix");
            }
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    // ------------------------------------------------------------------ settings
    public static List<string> SavedExclusions() => AppSettingsStore.GetList(AppKey, "exclusions");

    public static bool SavedRestorePointFirst() => AppSettingsStore.GetBool(AppKey, "restorePointFirst", true);

    // ------------------------------------------------------------------ headless
    /// <summary>
    /// DeviceAdvisor.exe --registry-clean --safe [--yes]. Scans the safe categories only, never the expert set, and
    /// fixes nothing without --yes. Exit codes: 0 done (or nothing found), 1 usage or an unexpected error, 2 some
    /// entries need administrator rights and were left alone, 3 a fix or its backup failed, 4 dry run.
    /// </summary>
    public static async Task<int> RunHeadlessAsync(bool safe, bool yes, CancellationToken ct, Roots? roots = null, TextWriter? output = null, string? onlyUnder = null,
        bool? restorePointFirst = null)
    {
        var o = output ?? Console.Out;
        if (!safe)
        {
            o.WriteLine("Usage: DeviceAdvisor.exe --registry-clean --safe [--yes]");
            o.WriteLine("Only the safe categories can be fixed from the command line; expert and security findings never are.");
            ActionLog.Write(AppKey, "cli", "--registry-clean", 0, "refused: --safe was not given");
            return 1;
        }
        var elevated = Elevation.IsElevated();
        var scan = Scan(new ScanOptions { Roots = roots ?? Roots.System(), IncludeExpert = false, Exclusions = SavedExclusions() }, null, ct);
        var candidates = scan.Findings.Where(f => f.PreChecked).ToList();
        var needAdmin = candidates.Where(f => BlockedReason(f, elevated) is not null).ToList();
        var fixable = candidates.Except(needAdmin).ToList();
        foreach (var f in fixable) o.WriteLine((yes ? "FIX        " : "WOULD FIX  ") + f.ShortKey + (f.ValueNames.Count > 0 ? " › " + f.ValueText : "") + " — " + f.Why);
        foreach (var f in needAdmin) o.WriteLine("NEEDS ADMIN " + f.ShortKey + (f.ValueNames.Count > 0 ? " › " + f.ValueText : "") + " — " + f.Why);
        o.WriteLine($"{scan.Findings.Count} finding(s) in {Fmt.Duration(scan.Duration)}; {fixable.Count} safe to fix now, {needAdmin.Count} need administrator rights" +
                    (scan.Excluded > 0 ? $", {scan.Excluded} hidden by your exclusions" : "") + ".");
        if (!yes)
        {
            ActionLog.Write(AppKey, "cli", "--registry-clean --safe", 0, $"dry run: {fixable.Count} would be fixed, {needAdmin.Count} need administrator rights");
            o.WriteLine("Dry run: nothing was changed. Add --yes to fix these, with a .reg backup of every key in the Restore Center.");
            return 4;
        }
        if (fixable.Count == 0)
        {
            ActionLog.Write(AppKey, "cli", "--registry-clean --safe --yes", 0, "nothing to fix" + (needAdmin.Count > 0 ? $"; {needAdmin.Count} need administrator rights" : ""));
            return needAdmin.Count > 0 ? 2 : 0;
        }
        var outcome = await FixAsync(fixable, new FixOptions { RestorePointFirst = restorePointFirst ?? SavedRestorePointFirst(), OnlyUnder = onlyUnder }, null, ct).ConfigureAwait(false);
        if (outcome.RestorePoint.Length > 0) o.WriteLine(outcome.RestorePoint);
        o.WriteLine(outcome.Summary + (outcome.RunId is not null ? " Run " + outcome.RunId + "." : ""));
        foreach (var p in outcome.Problems.Take(10)) o.WriteLine("PROBLEM    " + p);
        ActionLog.Write(AppKey, "cli", "--registry-clean --safe --yes", 0, outcome.Summary);
        if (outcome.Failed > 0 || outcome.Refused.Count > 0) return 3;
        return needAdmin.Count > 0 ? 2 : 0;
    }
}
