using System.IO;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Collectors;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// The Uninstaller's engine: which applications can be removed from here and why not, running one uninstaller and
/// deciding honestly whether it worked, and the leftover scan and removal that follow. Built on the Software
/// collector's entries; every removal goes through the shared safety rail (<see cref="FileOps"/>, the .reg export the
/// Disk Cleaner uses, the action log).
/// </summary>
public static class UninstallerService
{
    public const string AppKey = "app-uninstall";

    /// <summary>"Large" in the quick filter: half a gigabyte or more, as the uninstall entry reports it.</summary>
    public const ulong LargeBytes = 500UL * 1024 * 1024;

    public sealed class Options
    {
        /// <summary>Use the publisher's silent command where there is one, and /qb for Windows Installer.</summary>
        public bool Quiet { get; set; }

        /// <summary>How long one uninstaller (and everything it starts) may run before Device Advisor stops waiting.</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(30);

        /// <summary>How long to keep looking for the uninstall entry to disappear after the processes have finished.</summary>
        public TimeSpan Settle { get; set; } = TimeSpan.FromSeconds(15);
    }

    // ================================================================== the list
    /// <summary>The applications the Software collector found, from the inventory already loaded.</summary>
    public static List<SoftwareItem> FromProfile(SystemProfile? profile)
    {
        var section = profile?["software"];
        if (section is null) return new List<SoftwareItem>();
        var card = section.Cards.FirstOrDefault(c => c.Title == "Installed applications") ?? section.Cards.FirstOrDefault(c => c.Table?.Rows.Any(r => r.Tag is SoftwareItem) == true);
        return card?.Table?.Rows.Select(r => r.Tag).OfType<SoftwareItem>().Distinct().ToList() ?? new List<SoftwareItem>();
    }

    /// <summary>A fresh read through the Software collector, for when no inventory is loaded.</summary>
    public static List<SoftwareItem> Collect()
    {
        try
        {
            var profile = new SystemProfile { IsElevated = Elevation.IsElevated() };
            var section = SoftwareCollector.Collect(profile);
            profile.ReplaceSection(section);
            return FromProfile(profile);
        }
        catch (Exception ex)
        {
            Log.Warn(AppKey, "The application list could not be read: " + ex.Message);
            return new List<SoftwareItem>();
        }
    }

    /// <summary>
    /// Why an application cannot be ticked for uninstalling here, or null. A machine-wide entry (HKLM) needs
    /// administrator rights: its uninstaller writes to Program Files and HKLM, and Device Advisor never raises a UAC
    /// prompt on its own, so the row says so instead.
    /// </summary>
    public static string? BlockedReason(SoftwareItem s, bool elevated)
    {
        if (s.NoRemove) return "The publisher marked this application as not removable.";
        if (!s.CanUninstall) return "This application does not register an uninstall command.";
        if (!s.IsStoreApp && s.RegistryKey.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) && !elevated)
            return "Installed for all users (its uninstall entry is in HKLM), so removing it needs administrator rights. Use “Restart as administrator”.";
        return null;
    }

    /// <summary>Not used in 6 months: the same rule as the Software page's "Not used recently" card.</summary>
    public static bool IsIdle(SoftwareItem s) =>
        s.Usage is { State: UsageState.Used or UsageState.NotSeen, IdleDays: >= SoftwareUsageService.IdleThresholdDays };

    public static bool IsLarge(SoftwareItem s) => s.SizeBytes >= LargeBytes;

    // ================================================================== the uninstall entry
    /// <summary>
    /// Whether the uninstall entry is still in the registry. That entry is what Settings and every uninstaller go by,
    /// so its disappearance is the evidence that an uninstall finished, whatever the exit code said.
    /// </summary>
    public static bool EntryExists(SoftwareItem s)
    {
        if (s.IsStoreApp) return StorePackageRegistered(s.PackageFullName);
        var (hive, path) = SplitRegistryPath(s.RegistryKey);
        if (hive is null || path.Length == 0) return false;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive.Value, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(path);
            return key is not null;
        }
        catch
        {
            return true; // unreadable is not "gone"
        }
    }

    private static bool StorePackageRegistered(string full)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages\" + full);
            return key is not null;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>"HKLM\SOFTWARE\Foo" → (LocalMachine, "SOFTWARE\Foo"). WOW6432Node paths are literal in the 64-bit view.</summary>
    public static (RegistryHive? hive, string path) SplitRegistryPath(string full)
    {
        var slash = full.IndexOf('\\');
        if (slash <= 0) return (null, "");
        RegistryHive? hive = full[..slash].ToUpperInvariant() switch
        {
            "HKLM" or "HKEY_LOCAL_MACHINE" => RegistryHive.LocalMachine,
            "HKCU" or "HKEY_CURRENT_USER" => RegistryHive.CurrentUser,
            _ => null
        };
        return (hive, full[(slash + 1)..].Trim('\\'));
    }

    // ================================================================== one uninstall
    /// <summary>
    /// Runs one application's uninstaller and waits for it and every process it starts, then checks the registry.
    /// Never two at once: Windows Installer refuses a second package while one runs (error 1618), and two uninstallers
    /// sharing a folder or a runtime can each break the other. The batch on the page calls this one item at a time.
    /// </summary>
    public static void UninstallOne(UninstallTarget t, Options options, IProgress<string>? progress)
    {
        var s = t.Item;
        var started = DateTime.Now;
        var cmd = UninstallCommands.Build(s, options.Quiet, SafeExists);
        t.CommandUsed = cmd.Display;
        t.ExitCode = null;
        if (!cmd.CanRun)
        {
            Finish(UninstallStatus.Failed, cmd.Reason ?? "There is no uninstall command.");
            return;
        }

        ActionLog.Write(AppKey, "uninstall:start", s.Name + " " + s.Version, (long)s.SizeBytes, cmd.CommandLine);
        progress?.Report("Running the uninstaller for " + s.Name + "…");
        // A console script in quiet mode, and the Store removal, have nothing to show. A GUI uninstaller shows its own
        // window either way. The working folder is %TEMP%, so the process never holds the install folder open.
        var hidden = cmd.Kind == UninstallKind.Store || (cmd.Kind == UninstallKind.Script && options.Quiet);
        var run = JobProcess.Run(cmd.Application, cmd.CommandLine, hidden, options.Timeout, progress, Path.GetTempPath());
        t.ExitCode = run.ExitCode;
        if (!run.Started)
        {
            Finish(UninstallStatus.Failed, run.Error ?? "The uninstaller could not be started.");
            return;
        }
        if (run.TimedOut)
        {
            Finish(UninstallStatus.Failed, $"The uninstaller is still running after {options.Timeout.TotalMinutes:0} minutes. Device Advisor stopped waiting " +
                                           "and left it running; finish it in its own window, then refresh the list.");
            return;
        }

        var handOver = run.OutlivedByChildren
            ? $" Its uninstaller handed over to another process and exited; Device Advisor waited for all {run.ProcessesSeen} process(es) to finish."
            : "";
        progress?.Report("Checking that " + s.Name + " is gone…");
        var gone = WaitUntilGone(s, cmd.Kind == UninstallKind.Store ? TimeSpan.FromSeconds(3) : options.Settle);
        var code = run.ExitCode ?? 0;

        if (cmd.Kind == UninstallKind.Store)
        {
            if (code == 0) Finish(UninstallStatus.Removed, "Removed for this account by Remove-AppxPackage.");
            else if (code == 3) Finish(UninstallStatus.StillInstalled, "Remove-AppxPackage finished, but Windows still lists the package for this account.");
            else Finish(UninstallStatus.Failed, $"Remove-AppxPackage failed (exit code {code}). Some built-in apps cannot be removed for one account.");
            return;
        }

        if (gone)
        {
            var restart = code is 3010 or 1641 ? " Windows needs a restart to finish removing it." : "";
            Finish(UninstallStatus.Removed, "Removed: its uninstall entry is gone." + restart + handOver);
            return;
        }

        switch (code)
        {
            case 1602 or 1223:
                Finish(UninstallStatus.Cancelled, "The uninstaller was cancelled in its own window (exit code " + code + "). Nothing was removed.");
                break;
            case 3010 or 1641:
                Finish(UninstallStatus.StillInstalled, "The uninstaller finished and asked for a restart; the entry will go once Windows has restarted.");
                break;
            case 1605:
                Finish(UninstallStatus.StillInstalled, "Windows Installer says this product is not installed, but its uninstall entry is still there: a left-over entry. Scan for leftovers to remove it.");
                break;
            case 1618:
                Finish(UninstallStatus.Failed, "Another installation was in progress, so Windows Installer refused to start (exit code 1618). Try again when it has finished.");
                break;
            case 5 or 740:
                Finish(UninstallStatus.Failed, "The uninstaller needs administrator rights (exit code " + code + "). Use “Restart as administrator”.");
                break;
            default:
                Finish(UninstallStatus.StillInstalled, $"The uninstaller finished (exit code {code}) but the uninstall entry is still there: it was declined, " +
                                                       "it failed, or it finishes after a restart." + handOver);
                break;
        }

        void Finish(UninstallStatus status, string result)
        {
            t.Status = status;
            t.Result = result;
            t.FinishedAt = DateTime.Now;
            t.Took = DateTime.Now - started;
            ActionLog.Write(AppKey, "uninstall", s.Name + " " + s.Version, status == UninstallStatus.Removed ? (long)s.SizeBytes : 0,
                status + (t.ExitCode is int ec ? " (exit " + ec + ")" : "") + ": " + result);
        }
    }

    private static bool WaitUntilGone(SoftwareItem s, TimeSpan settle)
    {
        var until = DateTime.UtcNow + settle;
        while (true)
        {
            if (!EntryExists(s)) return true;
            if (DateTime.UtcNow >= until) return false;
            Thread.Sleep(500);
        }
    }

    private static bool SafeExists(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    // ================================================================== leftovers: names
    private static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Microsoft Corporation", "Windows", "Common Files", "Programs", "Program Files", "Packages", "Temp", "Tmp",
        "App", "Apps", "Application", "Applications", "Software", "Data", "Cache", "Caches", "Config", "Settings", "Tools", "Update",
        "Updater", "Installer", "Setup", "Classes", "Policies", "Wow6432Node", "Users", "User", "Default", "Shared", "Common", "Logs",
        "Local", "Roaming", "LocalLow", "Documents", "Downloads", "Desktop", "Start Menu", "Startup", "System", "Drivers", "Runtime",
        "Unknown", "Publisher",
        "bin", "lib", "x64", "x86", "Program", "Current", "Latest", "Uninstall", "Plugins", "Resources", "Help", "Driver", "Service", "Client"
    };

    /// <summary>A publisher as folders are named after it: "Foo Software, Inc." → "Foo Software".</summary>
    public static string NormalizePublisher(string publisher)
    {
        var p = Regex.Replace(publisher.Trim(), @"\s*(,|\.)?\s*(Inc|Corp(oration)?|LLC|Ltd|Limited|GmbH|Co|S\.?A|B\.?V|AG|AB|Pty|Srl|s\.r\.o)\.?$", "", RegexOptions.IgnoreCase);
        return p.Trim().TrimEnd(',', '.').Trim();
    }

    /// <summary>A product as folders are named after it: "Foo Editor 4.2.1 (x64)" → "Foo Editor".</summary>
    public static string NormalizeProduct(string name)
    {
        var n = Regex.Replace(name.Trim(), @"\s*[\(\[]?\b(x64|x86|64-bit|32-bit|amd64|arm64|win64|win32)\b[\)\]]?", "", RegexOptions.IgnoreCase);
        n = Regex.Replace(n, @"\s+(v|version\s*)?\d+(\.\d+)+[a-z0-9.\-]*$", "", RegexOptions.IgnoreCase);
        n = Regex.Replace(n, @"\s+-\s*$", "");
        return n.Trim();
    }

    private static bool Distinctive(string name) => name.Length >= 3 && !GenericNames.Contains(name) && !Regex.IsMatch(name, @"^[\d.\s]+$");

    /// <summary>The kinds of name match, from the one most tied to this application to the least.</summary>
    private enum NameRule
    {
        /// <summary>The full display name with its version ("Python 3.12.1 (64-bit)"): it names this release. Anchored.</summary>
        FullVersioned,

        /// <summary>A specific publisher's folder or key holding one named after the product ("JetBrains\PyCharm"). Anchored.</summary>
        PublisherProduct,

        /// <summary>The product name alone, or without its version ("Python"): other versions and products share it.</summary>
        BareProduct,

        /// <summary>The publisher alone.</summary>
        PublisherOnly
    }

    /// <summary>True when the display name carries a version ("Foo 4.2.1", "Bar 2024"), so it names one release.</summary>
    public static bool HasVersion(string name) => Regex.IsMatch(name, @"\b\d+(\.\d+)+\b|\b(19|20)\d{2}\b");

    /// <summary>
    /// The names a product's folders and keys may carry, each with the rule it stands for: the display name (anchored
    /// only when it has a version in it), that name without version or architecture, and the last part of the install
    /// location (both bare). Not the icon's or uninstaller's folder, whose names ("bin", "uninstall") say nothing.
    /// </summary>
    private static List<(string name, NameRule rule)> ProductNames(SoftwareItem s)
    {
        var list = new List<(string, NameRule)>();
        void Add(string? n, NameRule rule)
        {
            n = n?.Trim();
            if (string.IsNullOrEmpty(n) || n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !Distinctive(n)) return;
            if (!list.Any(x => x.Item1.Equals(n, StringComparison.OrdinalIgnoreCase))) list.Add((n, rule));
        }
        Add(s.Name, HasVersion(s.Name) ? NameRule.FullVersioned : NameRule.BareProduct);
        Add(NormalizeProduct(s.Name), NameRule.BareProduct);
        if (!s.IsStoreApp && s.InstallLocation.Length > 0)
        {
            try
            {
                Add(Path.GetFileName(Environment.ExpandEnvironmentVariables(s.InstallLocation.Trim().Trim('"')).TrimEnd('\\')), NameRule.BareProduct);
            }
            catch
            {
            }
        }
        return list;
    }

    /// <summary>This application's own version numbers, digits only ("3.12.1" → "3121"), to tell its data from other versions'.</summary>
    private static List<string> VersionDigits(SoftwareItem s) =>
        Regex.Matches(s.Name + " " + s.Version, @"\d+(?:\.\d+)+").Select(m => m.Value.Replace(".", "")).Where(d => d.Length >= 2).Distinct().ToList();

    /// <summary>
    /// What, inside a matched folder or key (two levels down) or beside it, looks like another version's or another
    /// product's data: a version number that is not this application's ("PythonCore\3.11", a sibling "Python311"), or the
    /// name of another installed application or publisher. Returned as short descriptions, at most four.
    /// </summary>
    private static List<string> Traces(string matchedName, IEnumerable<string> children, IEnumerable<string> siblings, List<string> versions,
        IReadOnlyCollection<string> otherNames)
    {
        var traces = new List<string>();
        bool OtherVersion(string text)
        {
            if (versions.Count == 0) return false; // an application with no version cannot tell its own data from another's
            foreach (Match m in Regex.Matches(text, @"\d+(?:\.\d+)+|\d{2,}"))
            {
                var digits = m.Value.Replace(".", "");
                if (digits is "32" or "64" or "86") continue; // bitness, not a version
                if (!versions.Any(v => v.StartsWith(digits, StringComparison.Ordinal) || digits.StartsWith(v, StringComparison.Ordinal))) return true;
            }
            return false;
        }
        foreach (var child in children)
        {
            var leaf = child[(child.LastIndexOf('\\') + 1)..];
            if (OtherVersion(child) || otherNames.Any(o => leaf.Equals(o, StringComparison.OrdinalIgnoreCase)))
                traces.Add(child);
            if (traces.Count >= 4) return traces;
        }
        foreach (var sibling in siblings)
        {
            if (sibling.Length <= matchedName.Length || !sibling.StartsWith(matchedName, StringComparison.OrdinalIgnoreCase)) continue;
            if (OtherVersion(sibling[matchedName.Length..])) traces.Add(sibling + " beside it");
            if (traces.Count >= 4) break;
        }
        return traces;
    }

    /// <summary>The folder's sub-folders two levels down ("PythonCore\3.11") and the folders beside it, capped.</summary>
    private static (List<string> children, List<string> siblings) FolderNeighbours(string path)
    {
        var children = new List<string>();
        var siblings = new List<string>();
        try
        {
            foreach (var d in Directory.EnumerateDirectories(path).Take(50))
            {
                var name = Path.GetFileName(d);
                children.Add(name);
                try
                {
                    children.AddRange(Directory.EnumerateDirectories(d).Take(20).Select(g => name + "\\" + Path.GetFileName(g)));
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        try
        {
            if (Path.GetDirectoryName(path) is { } parent) siblings.AddRange(Directory.EnumerateDirectories(parent).Take(200).Select(Path.GetFileName)!);
        }
        catch
        {
        }
        return (children, siblings);
    }

    /// <summary>The key's sub-keys two levels down and the keys beside it, capped.</summary>
    private static (List<string> children, List<string> siblings) KeyNeighbours(RegistryHive hive, string sub)
    {
        var children = new List<string>();
        var siblings = new List<string>();
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using (var key = baseKey.OpenSubKey(sub))
            {
                foreach (var name in key?.GetSubKeyNames().Take(50) ?? Enumerable.Empty<string>())
                {
                    children.Add(name);
                    try
                    {
                        using var child = key!.OpenSubKey(name);
                        children.AddRange((child?.GetSubKeyNames() ?? Array.Empty<string>()).Take(20).Select(g => name + "\\" + g));
                    }
                    catch
                    {
                    }
                }
            }
            var slash = sub.LastIndexOf('\\');
            if (slash > 0)
            {
                using var parent = baseKey.OpenSubKey(sub[..slash]);
                siblings.AddRange((parent?.GetSubKeyNames() ?? Array.Empty<string>()).Take(400));
            }
        }
        catch
        {
        }
        return (children, siblings);
    }

    private static readonly List<string> DefaultRegistryRoots = new() { @"HKCU\Software", @"HKLM\SOFTWARE", @"HKLM\SOFTWARE\WOW6432Node" };

    // ================================================================== leftovers: the scan
    /// <summary>The places the scan looks, so the self-test can point it at a sandbox. Null members mean "this PC's own".</summary>
    public sealed class ScanScope
    {
        public List<string>? FolderBases { get; init; }
        public List<string>? ShortcutFolders { get; init; }

        /// <summary>Where <c>&lt;Publisher&gt;\&lt;Product&gt;</c> keys are looked for ("HKCU\Software" and the HKLM views by default).</summary>
        public List<string>? RegistryRoots { get; init; }

        public bool Registry { get; init; } = true;
        public bool Services { get; init; } = true;
        public bool Tasks { get; init; } = true;
    }

    /// <summary>
    /// What an application left behind, found from what its uninstall entry said before it went: its install folder,
    /// folders under AppData, LocalAppData, LocalLow, ProgramData and Program Files named after it, its registry keys
    /// (the uninstall entry, <c>Software\&lt;Publisher&gt;\&lt;Product&gt;</c> under HKCU and HKLM), Start menu and desktop
    /// shortcuts into its folder, and services or scheduled tasks that run a program from it. Each match says which rule
    /// found it. Only a match anchored to this application starts ticked: its own install location or uninstaller folder;
    /// a folder or key named with its full name when that name carries a version; or a specific publisher's
    /// <c>&lt;Publisher&gt;\&lt;Product&gt;</c>. Everything resting on a bare or stripped product name is "Check first", and so is
    /// an anchored match that holds other versions' or products' data, or whose name is the start of another installed
    /// application's name ("Python" and "Python Launcher"). <paramref name="others"/> are the applications still installed.
    /// </summary>
    public static List<LeftoverItem> ScanLeftovers(SoftwareItem s, IReadOnlyCollection<SoftwareItem> others, bool elevated, ScanScope? scope = null,
        CancellationToken ct = default)
    {
        scope ??= new ScanScope();
        var found = new List<LeftoverItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installFolders = SoftwareUsageService.CandidateFolders(s);
        // The folders the entry ties to itself: install location and uninstaller, not the icon (which can sit anywhere).
        var anchorFolders = SoftwareUsageService.CandidateFolders(new SoftwareItem
        {
            InstallLocation = s.InstallLocation, UninstallString = s.UninstallString, QuietUninstallString = s.QuietUninstallString, PackageFullName = s.PackageFullName
        });
        var products = ProductNames(s);
        var publisher = NormalizePublisher(s.Publisher);
        var publisherOk = Distinctive(publisher);
        var microsoft = publisher.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase);
        var publisherSpecific = publisherOk && !microsoft;
        var rest = others.Where(o => !ReferenceEquals(o, s)).ToList();
        var otherFolders = rest.SelectMany(SoftwareUsageService.CandidateFolders).ToList();
        var sharedPublisher = rest.Any(o => string.Equals(NormalizePublisher(o.Publisher), publisher, StringComparison.OrdinalIgnoreCase));
        var versions = VersionDigits(s);
        var otherNames = rest.SelectMany(o => new[] { o.Name, NormalizeProduct(o.Name), NormalizePublisher(o.Publisher) })
            .Where(n => n.Length >= 4 && Distinctive(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        void Add(LeftoverItem item)
        {
            if (!seen.Add(item.Kind + "|" + item.Path)) return;
            found.Add(item);
        }

        // Another installed application whose name starts with this one ("Python" → "Python Launcher", "Python 3.11.9").
        string? PrefixOfOther(string name) => rest.FirstOrDefault(o => !o.Name.Equals(s.Name, StringComparison.OrdinalIgnoreCase) &&
            (o.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase) || NormalizeProduct(o.Name).Equals(name, StringComparison.OrdinalIgnoreCase)))?.Name;

        // How sure a name match is, and an explanation that names the rule it hit.
        (LeftoverConfidence confidence, string reason) Judge(string name, NameRule rule, bool isKey, string where, (List<string> children, List<string> siblings) around)
        {
            var what = isKey ? "A registry key" : "A folder";
            var basis = rule switch
            {
                NameRule.FullVersioned => $"named with the application's full name, version included ({name}){where}",
                NameRule.PublisherProduct => $"named after its publisher and product ({publisher}\\{name}){where}",
                NameRule.BareProduct => $"named after the product alone ({name}){where}, with no version or publisher to tie it to this release",
                _ => $"named after the publisher alone ({publisher}){where}"
            };
            var notes = new List<string>();
            var anchored = rule == NameRule.FullVersioned || (rule == NameRule.PublisherProduct && publisherSpecific);
            if (rule == NameRule.PublisherProduct && microsoft) notes.Add("Microsoft products share folder and key names, so it may belong to another one.");
            if (rule == NameRule.BareProduct) notes.Add("Other versions and other products can use the same name.");
            if (rule == NameRule.PublisherOnly) notes.Add("No other installed application is from this publisher, but it may hold something else of theirs.");
            var other = rule == NameRule.PublisherOnly ? null : PrefixOfOther(name);
            if (other is not null) notes.Add($"\"{name}\" is also the start of another installed application's name ({other}), so it may be that one's.");
            var traces = Traces(name, around.children, around.siblings, versions, otherNames);
            if (traces.Count > 0) notes.Add("It also holds what look like other versions' or products' data: " + string.Join(", ", traces) + ".");
            var confidence = anchored && other is null && traces.Count == 0 ? LeftoverConfidence.Likely : LeftoverConfidence.Uncertain;
            return (confidence, what + " " + basis + "." + (notes.Count > 0 ? " " + string.Join(" ", notes) : "") +
                                (confidence == LeftoverConfidence.Uncertain ? " Check it first." : ""));
        }

        // Still used by an application that is installed: never a leftover.
        bool InUse(string folder) => otherFolders.Any(o => o.Equals(folder, StringComparison.OrdinalIgnoreCase) || SoftwareUsageService.IsUnder(o, folder) ||
                                                          SoftwareUsageService.IsUnder(folder, o));

        // ---- 1. the folder(s) the entry named ----
        foreach (var folder in installFolders)
        {
            ct.ThrowIfCancellationRequested();
            if (!SafeDirExists(folder) || InUse(folder)) continue;
            var guard = FolderGuard(folder, elevated);
            if (guard.refuse) continue;
            var anchored = anchorFolders.Contains(folder, StringComparer.OrdinalIgnoreCase);
            Add(new LeftoverItem
            {
                Kind = LeftoverKind.Folder, Path = folder, Name = Path.GetFileName(folder), App = s.Name,
                Confidence = anchored ? LeftoverConfidence.Certain : LeftoverConfidence.Uncertain,
                Reason = anchored
                    ? "Its uninstall entry named this folder as its install location or its uninstaller's folder, and the folder is still there after the uninstall."
                    : "Only its uninstall entry's icon points into this folder; nothing else ties the folder to this application. Check it first.",
                SizeBytes = FolderSize(folder), BlockedReason = guard.reason
            });
        }

        // ---- 2. folders named after the product and the publisher ----
        var bases = scope.FolderBases ?? DefaultFolderBases();
        foreach (var root in bases)
        {
            ct.ThrowIfCancellationRequested();
            if (!SafeDirExists(root)) continue;
            var where = " in " + Describe(root);
            foreach (var (name, rule) in products)
            {
                if (publisherOk) TryFolder(Path.Combine(root, publisher, name), name, NameRule.PublisherProduct, where);
                TryFolder(Path.Combine(root, name), name, rule, where);
            }
            if (publisherSpecific && !sharedPublisher) TryFolder(Path.Combine(root, publisher), publisher, NameRule.PublisherOnly, where);
        }

        void TryFolder(string path, string name, NameRule rule, string where)
        {
            if (!SafeDirExists(path) || InUse(path)) return;
            var guard = FolderGuard(path, elevated);
            if (guard.refuse) return;
            var (confidence, reason) = Judge(name, rule, false, where, FolderNeighbours(path));
            Add(new LeftoverItem
            {
                Kind = LeftoverKind.Folder, Path = path, Name = Path.GetFileName(path), App = s.Name, Confidence = confidence, Reason = reason,
                SizeBytes = FolderSize(path), BlockedReason = guard.reason
            });
        }

        // A Store app's per-user data folder, named by its package family: anchored.
        if (s.IsStoreApp && SoftwareUsageService.PackageFamily(s.PackageFullName) is { } family && scope.FolderBases is null)
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", family);
            if (SafeDirExists(data) && !FolderGuard(data, elevated).refuse)
                Add(new LeftoverItem
                {
                    Kind = LeftoverKind.Folder, Path = data, Name = family, App = s.Name, Confidence = LeftoverConfidence.Certain,
                    Reason = "This app's own data folder (LocalAppData\\Packages\\" + family + "), named by its package. Windows normally removes it with the package.",
                    SizeBytes = FolderSize(data)
                });
        }

        // ---- 3. registry keys ----
        if (scope.Registry)
        {
            ct.ThrowIfCancellationRequested();
            if (!s.IsStoreApp && s.RegistryKey.Length > 0 && EntryExists(s))
            {
                var uninstaller = SoftwareUsageService.CommandPath(s.UninstallString) ?? SoftwareUsageService.CommandPath(s.QuietUninstallString);
                var orphan = uninstaller is not null && !SafeFileExists(uninstaller);
                AddKey(s.RegistryKey, orphan ? LeftoverConfidence.Likely : LeftoverConfidence.Uncertain,
                    orphan
                        ? "Its own uninstall entry is still in the registry, but the uninstaller it names is gone, so the entry is orphaned."
                        : "Its own uninstall entry is still in the registry. Remove it only if the application really is gone. Check it first.");
            }
            foreach (var hiveRoot in scope.RegistryRoots ?? DefaultRegistryRoots)
            {
                foreach (var (name, rule) in products)
                {
                    if (publisherOk) TryKey(hiveRoot + "\\" + publisher + "\\" + name, name, NameRule.PublisherProduct);
                    TryKey(hiveRoot + "\\" + name, name, rule);
                }
                if (publisherSpecific && !sharedPublisher) TryKey(hiveRoot + "\\" + publisher, publisher, NameRule.PublisherOnly);
            }
        }

        void TryKey(string path, string name, NameRule rule)
        {
            var (hive, sub) = SplitRegistryPath(path);
            if (hive is null || sub.Length == 0 || !KeyExists(hive.Value, sub)) return;
            var (confidence, reason) = Judge(name, rule, true, "", KeyNeighbours(hive.Value, sub));
            AddKey(path, confidence, reason);
        }

        void AddKey(string path, LeftoverConfidence confidence, string reason)
        {
            var (hive, sub) = SplitRegistryPath(path);
            if (hive is null || sub.Length == 0 || !KeyExists(hive.Value, sub)) return;
            Add(new LeftoverItem
            {
                Kind = LeftoverKind.RegistryKey, Path = path, Name = path[(path.LastIndexOf('\\') + 1)..], App = s.Name, Confidence = confidence, Reason = reason,
                BlockedReason = hive == RegistryHive.LocalMachine && !elevated ? "A machine-wide (HKLM) key: removing it needs administrator rights." : null
            });
        }

        static bool KeyExists(RegistryHive hive, string sub)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(sub);
                return key is not null;
            }
            catch
            {
                return false;
            }
        }

        // ---- 4. shortcuts ----
        var shortcutRoots = scope.ShortcutFolders ?? DefaultShortcutFolders();
        foreach (var root in shortcutRoots)
        {
            ct.ThrowIfCancellationRequested();
            if (!SafeDirExists(root)) continue;
            var common = !FileOps.IsInUserProfile(root);
            IEnumerable<string> links;
            try
            {
                links = FileOps.EnumerateFiles(root, "*.lnk", recursive: true).Take(5000).ToList();
            }
            catch
            {
                continue;
            }
            foreach (var lnk in links)
            {
                var (target, _) = SoftwareUsageService.ShortcutReader.Read(lnk);
                var name = Path.GetFileNameWithoutExtension(lnk);
                var into = target is not null && anchorFolders.Any(f => SoftwareUsageService.IsUnder(target, f) || target.Equals(f, StringComparison.OrdinalIgnoreCase));
                var broken = target is null || (target.Length > 3 && target[1] == ':' && !SafeFileExists(target) && !SafeDirExists(target));
                var named = products.FirstOrDefault(p => name.Equals(p.name, StringComparison.OrdinalIgnoreCase));
                if (!into && !(broken && named.name is not null)) continue;
                // A broken shortcut is only tied to this application by its name: the full versioned name, or nothing.
                var versionedName = named.rule == NameRule.FullVersioned && PrefixOfOther(named.name ?? "") is null;
                Add(new LeftoverItem
                {
                    Kind = LeftoverKind.Shortcut, Path = lnk, Name = name, App = s.Name,
                    Confidence = into ? LeftoverConfidence.Certain : versionedName ? LeftoverConfidence.Likely : LeftoverConfidence.Uncertain,
                    Reason = into
                        ? "A shortcut that starts " + target + ", inside the removed install folder."
                        : versionedName
                            ? "A shortcut named with the application's full name, version included, that points at a program that is no longer there."
                            : "A shortcut named after the product alone that points at a program that is no longer there; another version or product may have made it. Check it first.",
                    Detail = target ?? "",
                    BlockedReason = common && !elevated ? "A shortcut for all users: removing it needs administrator rights." : null
                });
            }
        }

        // ---- 5. services and scheduled tasks that run a program from its folder ----
        if (scope.Services && anchorFolders.Count > 0) ScanServices(s, anchorFolders, elevated, Add, ct);
        if (scope.Tasks && anchorFolders.Count > 0) ScanTasks(s, anchorFolders, elevated, Add, ct);

        return found;
    }

    private static void ScanServices(SoftwareItem s, List<string> folders, bool elevated, Action<LeftoverItem> add, CancellationToken ct)
    {
        try
        {
            using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (services is null) return;
            foreach (var name in services.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var key = services.OpenSubKey(name);
                    if (key?.GetValue("ImagePath") is not string image) continue;
                    var program = SoftwareUsageService.CommandPath(image);
                    if (program is null || !folders.Any(f => SoftwareUsageService.IsUnder(program, f))) continue;
                    var present = SafeFileExists(program);
                    add(new LeftoverItem
                    {
                        Kind = LeftoverKind.Service, Path = name, Name = (key.GetValue("DisplayName") as string)?.Trim() is { Length: > 0 } dn && !dn.StartsWith('@') ? dn : name,
                        App = s.Name, Detail = image,
                        Confidence = present ? LeftoverConfidence.Uncertain : LeftoverConfidence.Likely,
                        Reason = present
                            ? "A service whose program (" + program + ") is in the application's folder and is still there. Check it is not needed before removing it."
                            : "A service whose program (" + program + ") was in the application's folder and is gone, so the service can no longer start.",
                        BlockedReason = elevated ? null : "Removing a service needs administrator rights."
                    });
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

    private static void ScanTasks(SoftwareItem s, List<string> folders, bool elevated, Action<LeftoverItem> add, CancellationToken ct)
    {
        List<ScheduledTaskItem> tasks;
        try
        {
            tasks = TaskSchedulerService.List();
        }
        catch
        {
            return;
        }
        foreach (var task in tasks)
        {
            ct.ThrowIfCancellationRequested();
            var program = SoftwareUsageService.CommandPath(task.Action.StartsWith('"') ? task.Action : "\"" + task.Action + "\"") ?? SoftwareUsageService.CommandPath(task.Action);
            if (program is null || !folders.Any(f => SoftwareUsageService.IsUnder(program, f))) continue;
            var present = SafeFileExists(program);
            var system = Regex.IsMatch(task.RunAs, @"^(SYSTEM|S-1-5-18|NT AUTHORITY\\|LOCAL SERVICE|NETWORK SERVICE)", RegexOptions.IgnoreCase);
            add(new LeftoverItem
            {
                Kind = LeftoverKind.ScheduledTask, Path = task.Path, Name = task.Name, App = s.Name, Detail = task.Action + (task.Arguments.Length > 0 ? " " + task.Arguments : ""),
                Confidence = present ? LeftoverConfidence.Uncertain : LeftoverConfidence.Likely,
                Reason = present
                    ? "A scheduled task that runs " + program + " from the application's folder, which is still there. Check it first."
                    : "A scheduled task that runs " + program + ", which was in the application's folder and is gone.",
                BlockedReason = system && !elevated ? "A task that runs as a system account: removing it needs administrator rights." : null
            });
        }
    }

    /// <summary>
    /// Whether a folder may be offered at all (refuse) and whether it can be removed by this account (reason). Folders
    /// that stand for many applications, Windows itself, a drive root, a junction and Device Advisor's own folders are
    /// never offered. Program Files and ProgramData need administrator rights.
    /// </summary>
    public static (bool refuse, string? reason) FolderGuard(string folder, bool elevated)
    {
        string full;
        try
        {
            full = Path.GetFullPath(folder).TrimEnd('\\');
        }
        catch
        {
            return (true, null);
        }
        if (full.Length <= 3 || SoftwareUsageService.IsShared(full) || FileOps.IsReparsePoint(full)) return (true, null);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length > 0 && (full.Equals(windows, StringComparison.OrdinalIgnoreCase) || SoftwareUsageService.IsUnder(full, windows))) return (true, null);
        if (SoftwareUsageService.IsUnder(full, AppPaths.Root) || full.Equals(AppPaths.Root, StringComparison.OrdinalIgnoreCase)) return (true, null);
        var self = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "";
        if (self.Length > 0 && (full.Equals(self, StringComparison.OrdinalIgnoreCase) || SoftwareUsageService.IsUnder(self, full))) return (true, null);
        if (FileOps.IsInUserProfile(full) || elevated) return (false, null);
        return (false, "Outside your profile (" + Describe(Path.GetDirectoryName(full) ?? full) + "): removing it needs administrator rights.");
    }

    private static List<string> DefaultFolderBases()
    {
        var list = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow"),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };
        return list.Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> DefaultShortcutFolders() => new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
        }.Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string Describe(string root)
    {
        var map = new (Environment.SpecialFolder folder, string name)[]
        {
            (Environment.SpecialFolder.ApplicationData, "AppData"), (Environment.SpecialFolder.LocalApplicationData, "LocalAppData"),
            (Environment.SpecialFolder.CommonApplicationData, "ProgramData"), (Environment.SpecialFolder.ProgramFiles, "Program Files"),
            (Environment.SpecialFolder.ProgramFilesX86, "Program Files (x86)")
        };
        foreach (var (folder, name) in map)
            if (string.Equals(Environment.GetFolderPath(folder).TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return name;
        return root;
    }

    private static long FolderSize(string folder)
    {
        long total = 0;
        var n = 0;
        try
        {
            foreach (var f in FileOps.EnumerateFiles(folder, "*", true))
            {
                try { total += new FileInfo(f).Length; } catch { }
                if (++n > 20000) break;
            }
        }
        catch
        {
        }
        return total;
    }

    private static bool SafeDirExists(string p) { try { return Directory.Exists(p); } catch { return false; } }
    private static bool SafeFileExists(string p) { try { return File.Exists(p); } catch { return false; } }

    // ================================================================== leftovers: removal
    public sealed class RemoveOutcome
    {
        public int Removed { get; set; }
        public int Failed { get; set; }
        public long Bytes { get; set; }
        public string? RunId { get; set; }

        /// <summary>Files and folders still there afterwards that Force Delete may take on (in use or locked).</summary>
        public List<string> Locked { get; } = new();

        public List<string> Problems { get; } = new();

        /// <summary>How many of the removed files and folders went to the Recycle Bin rather than into the run's backup.</summary>
        public int Recycled { get; set; }

        public string Summary => $"{Removed} leftover(s) removed" + (Bytes > 0 ? $" ({Fmt.Bytes(Bytes)})" : "") +
                                 (Failed > 0 ? $", {Failed} could not be removed" : "") + "." +
                                 (Recycled > 0 ? $" {Recycled} of them went to the Recycle Bin." : "") +
                                 (RunId is not null ? " Restoring the run in the Restore Center puts back what was removed" +
                                                      (Recycled > 0 ? ", taking those out of the Recycle Bin while they are still in it." : ".") : "");
    }

    /// <summary>
    /// Removes the chosen leftovers through the safety rail. Files and folders go through <see cref="FileOps"/>
    /// (<paramref name="mode"/>: the Recycle Bin inside your profile and a backup outside it, by default); every
    /// registry key, and every service's key, is exported to a .reg file in the same run before it is deleted, and a key
    /// whose export failed is left alone; a scheduled task's definition is saved as XML in the run first. Afterwards a
    /// file or folder that is still there is reported, and handed to Force Delete when it is the kind Force Delete takes.
    /// </summary>
    public static async Task<RemoveOutcome> RemoveLeftoversAsync(IReadOnlyList<LeftoverItem> items, DeleteMode mode, IProgress<string>? progress, CancellationToken ct)
    {
        var outcome = new RemoveOutcome();
        var apps = string.Join(", ", items.Select(i => i.App).Distinct().Take(4));
        var run = FileOps.BeginRun(AppKey, mode, "Leftovers of " + apps);
        var cancelled = false;
        var fileItems = new List<LeftoverItem>();
        try
        {
            // Deepest first, so a key or folder is never removed from under one of its own children in the list.
            foreach (var item in items.Where(i => !i.Removed && i.BlockedReason is null)
                         .OrderBy(i => i.Kind switch { LeftoverKind.ScheduledTask => 0, LeftoverKind.Service => 1, LeftoverKind.Shortcut or LeftoverKind.File => 2, LeftoverKind.Folder => 3, _ => 4 })
                         .ThenByDescending(i => i.Path.Length))
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report("Removing " + item.Name + "…");
                try
                {
                    switch (item.Kind)
                    {
                        case LeftoverKind.Folder:
                            if (FolderGuard(item.Path, Elevation.IsElevated()).refuse) { item.Outcome = "Left alone: this folder is protected."; outcome.Failed++; break; }
                            item.SizeBytes = item.SizeBytes > 0 ? item.SizeBytes : FolderSize(item.Path);
                            run.DeleteDirectory(item.Path);
                            fileItems.Add(item);
                            break;

                        case LeftoverKind.File or LeftoverKind.Shortcut:
                            run.DeleteFile(item.Path);
                            fileItems.Add(item);
                            break;

                        case LeftoverKind.RegistryKey:
                            await RemoveKeyAsync(item, run, outcome).ConfigureAwait(false);
                            break;

                        case LeftoverKind.Service:
                            await RemoveServiceAsync(item, run, outcome).ConfigureAwait(false);
                            break;

                        case LeftoverKind.ScheduledTask:
                            RemoveTask(item, run, outcome);
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    item.Outcome = "Failed: " + ex.Message;
                    outcome.Failed++;
                    outcome.Problems.Add(item.Path + ": " + ex.Message);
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
            // A run whose leftovers all go to the Recycle Bin would otherwise leave no run at all; it gets a folder (and so
            // a manifest) to hold the record of what went where, so the Restore Center can list and restore it.
            var toBin = fileItems.Where(i => FileOps.ModeFor(i.Path, mode) == DeleteMode.RecycleBin).ToList();
            var binAt = DateTime.Now;
            if (toBin.Count > 0 && !cancelled)
            {
                try { Directory.CreateDirectory(run.Folder); } catch { }
            }
            run.Complete(recycleQueued: !cancelled);
            if (run.HasBackupFolder) outcome.RunId = run.RunId;
            foreach (var e in run.Errors.Take(10)) outcome.Problems.Add(e);
            var recycled = new List<RecycledRecord>();
            foreach (var item in fileItems)
            {
                var still = SafeDirExists(item.Path) || SafeFileExists(item.Path);
                if (!still)
                {
                    item.Removed = true;
                    var inBin = toBin.Contains(item);
                    item.Outcome = mode == DeleteMode.Permanent ? "Deleted." : inBin ? "Moved to the Recycle Bin. Restoring this run in the Restore Center takes it back out." : "Backed up to the Restore Center, then deleted.";
                    if (inBin) recycled.Add(new RecycledRecord { Path = item.Path, Kind = item.KindText, RemovedAt = binAt });
                    outcome.Removed++;
                    outcome.Bytes += item.SizeBytes;
                }
                else
                {
                    outcome.Failed++;
                    var forceable = ForceDeleteService.Blocked(item.Path) is null;
                    item.Outcome = cancelled ? "Left in place: the removal was stopped."
                        : forceable ? "Could not be removed: something is using it or it is locked. Send it to Force Delete."
                        : "Could not be removed: something is using it or it is locked. Force Delete does not act on this location.";
                    if (forceable && !cancelled) outcome.Locked.Add(item.Path);
                }
            }
            outcome.Recycled = recycled.Count;
            if (recycled.Count > 0 && outcome.RunId is not null)
            {
                try
                {
                    File.WriteAllText(Path.Combine(run.Folder, RecycledFile), System.Text.Json.JsonSerializer.Serialize(recycled, RecycledJson));
                }
                catch (Exception ex)
                {
                    outcome.Problems.Add("The list of what went to the Recycle Bin could not be saved with the run: " + ex.Message);
                }
            }
            ActionLog.Write(AppKey, "leftovers", apps, outcome.Bytes, outcome.Summary);
        }
        return outcome;
    }

    // ================================================================== leftovers in the Recycle Bin
    /// <summary>The file in a run folder that lists the leftovers sent to the Recycle Bin (they have no copy in the run).</summary>
    public const string RecycledFile = "recycled.json";

    private static readonly System.Text.Json.JsonSerializerOptions RecycledJson = new() { WriteIndented = true };

    /// <summary>One leftover that went to the Recycle Bin: where it was, and when it was sent.</summary>
    public sealed class RecycledRecord
    {
        public string Path { get; set; } = "";
        public string Kind { get; set; } = "";
        public DateTime RemovedAt { get; set; }
    }

    /// <summary>What a run sent to the Recycle Bin, or an empty list.</summary>
    public static List<RecycledRecord> RecycledIn(string runFolder)
    {
        try
        {
            var file = Path.Combine(runFolder, RecycledFile);
            return File.Exists(file)
                ? System.Text.Json.JsonSerializer.Deserialize<List<RecycledRecord>>(File.ReadAllText(file)) ?? new List<RecycledRecord>()
                : new List<RecycledRecord>();
        }
        catch
        {
            return new List<RecycledRecord>();
        }
    }

    /// <summary>
    /// Takes a run's leftovers back out of the Recycle Bin, through the same restore the Data recovery card uses: each
    /// record is matched to the bin item with that original path deleted at or after the removal (newest first), and moved
    /// back. One that is no longer in the bin (emptied, or restored already) is reported, never guessed at; without
    /// <paramref name="overwrite"/>, something now at the original path is left alone.
    /// </summary>
    public static ActionResult RestoreRecycled(BackupRunItem run, bool overwrite)
    {
        var records = RecycledIn(run.Folder);
        if (records.Count == 0) return ActionResult.Success("Nothing from this run went to the Recycle Bin.");
        int restored = 0, gone = 0, failed = 0;
        var problems = new List<string>();
        var byVolume = new Dictionary<string, List<RecycleBinItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in records)
        {
            var volume = (Path.GetPathRoot(r.Path) ?? "").TrimEnd('\\');
            if (!byVolume.TryGetValue(volume, out var bin))
                byVolume[volume] = bin = RecycleBinService.Items(volume, out _);
            var wanted = FileOps.LongPath(r.Path);
            var match = bin.Where(b => b.IsCurrentUser && !b.DataMissing && FileOps.LongPath(b.OriginalPath).Equals(wanted, StringComparison.OrdinalIgnoreCase) &&
                                       (b.Deleted is null || b.Deleted >= r.RemovedAt.AddMinutes(-2)))
                .OrderByDescending(b => b.Deleted ?? DateTime.MinValue).FirstOrDefault();
            if (match is null)
            {
                gone++;
                problems.Add(r.Path + ": no longer in the Recycle Bin (it was emptied, or this was restored already).");
                continue;
            }
            var result = RecycleBinService.Restore(match, overwrite);
            ActionLog.Write(AppKey, "restore:recyclebin", r.Path, match.SizeBytes, result.Ok ? "ok" : result.Message);
            if (result.Ok)
            {
                restored++;
                bin.Remove(match);
            }
            else
            {
                failed++;
                problems.Add(r.Path + ": " + result.Message);
            }
        }
        var message = $"{restored} item(s) taken back out of the Recycle Bin" + (gone > 0 ? $", {gone} no longer there" : "") + (failed > 0 ? $", {failed} could not be restored" : "") + ".";
        if (problems.Count > 0) message += "\n" + string.Join("\n", problems.Take(5));
        return new ActionResult(failed == 0 && gone == 0, message);
    }

    private static async Task RemoveKeyAsync(LeftoverItem item, FileOps.Run run, RemoveOutcome outcome)
    {
        var (hive, sub) = SplitRegistryPath(item.Path);
        if (hive is null || sub.Length == 0 || IsProtectedKey(sub))
        {
            item.Outcome = "Left alone: this key is protected.";
            outcome.Failed++;
            return;
        }
        var export = await DiskCleanerService.ExportRegistryKeyAsync(hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU", sub, run, AppKey,
            RegistryExportKind.WholeKey).ConfigureAwait(false);
        if (!export.Ok)
        {
            item.Outcome = "Left alone, because its backup export failed: " + export.Message;
            outcome.Failed++;
            return;
        }
        using var baseKey = RegistryKey.OpenBaseKey(hive.Value, RegistryView.Registry64);
        baseKey.DeleteSubKeyTree(sub, false);
        using var check = baseKey.OpenSubKey(sub);
        if (check is null)
        {
            item.Removed = true;
            item.Outcome = "Exported to a .reg file in the Restore Center, then deleted.";
            outcome.Removed++;
            ActionLog.Write(AppKey, "registry:delete", item.Path, 0, "ok");
        }
        else
        {
            item.Outcome = "Exported, but the key could not be deleted.";
            outcome.Failed++;
            ActionLog.Write(AppKey, "registry:delete", item.Path, 0, "still present");
        }
    }

    /// <summary>Keys nothing here may ever delete, whatever a name match says.</summary>
    private static bool IsProtectedKey(string sub)
    {
        var s = sub.TrimEnd('\\');
        var depth = s.Split('\\').Length;
        if (depth < 2) return true; // "Software" itself
        return Regex.IsMatch(s, @"^SOFTWARE(\\WOW6432Node)?\\(Microsoft|Classes|Policies|Wow6432Node|Clients|RegisteredApplications)$", RegexOptions.IgnoreCase) ||
               Regex.IsMatch(s, @"^SOFTWARE(\\WOW6432Node)?\\Microsoft\\Windows(\\CurrentVersion(\\Uninstall)?)?$", RegexOptions.IgnoreCase) ||
               Regex.IsMatch(s, @"^SYSTEM(\\|$)", RegexOptions.IgnoreCase);
    }

    private static async Task RemoveServiceAsync(LeftoverItem item, FileOps.Run run, RemoveOutcome outcome)
    {
        if (!Regex.IsMatch(item.Path, @"^[A-Za-z0-9_.\-]{1,256}$"))
        {
            item.Outcome = "Left alone: the service name has characters it should not.";
            outcome.Failed++;
            return;
        }
        var export = await DiskCleanerService.ExportRegistryKeyAsync("HKLM", @"SYSTEM\CurrentControlSet\Services\" + item.Path, run, AppKey,
            RegistryExportKind.WholeKey).ConfigureAwait(false);
        if (!export.Ok)
        {
            item.Outcome = "Left alone, because its backup export failed: " + export.Message;
            outcome.Failed++;
            return;
        }
        var r = await ManagementService.RunAsync("sc.exe", "delete \"" + item.Path + "\"", 60).ConfigureAwait(false);
        ActionLog.Write(AppKey, "service:delete", item.Path, 0, r.Ok ? "ok" : r.Message);
        if (r.Ok)
        {
            item.Removed = true;
            item.Outcome = "Deleted (its registry key is exported to the Restore Center; a restart may be needed to finish).";
            outcome.Removed++;
        }
        else
        {
            item.Outcome = "Could not be deleted: " + r.Message;
            outcome.Failed++;
        }
    }

    private static void RemoveTask(LeftoverItem item, FileOps.Run run, RemoveOutcome outcome)
    {
        try
        {
            var xml = TaskXml(item.Path);
            if (xml is null)
            {
                item.Outcome = "Left alone: its definition could not be saved first.";
                outcome.Failed++;
                return;
            }
            var folder = Path.Combine(run.Folder, "tasks");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, string.Concat(item.Path.Trim('\\').Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == '\\' ? '_' : c)) + ".xml");
            File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
        }
        catch (Exception ex)
        {
            item.Outcome = "Left alone: its definition could not be saved first (" + ex.Message + ").";
            outcome.Failed++;
            return;
        }
        var r = TaskSchedulerService.Delete(item.Path);
        ActionLog.Write(AppKey, "task:delete", item.Path, 0, r.Ok ? "ok" : r.Message);
        if (r.Ok)
        {
            item.Removed = true;
            item.Outcome = "Deleted. Its definition is saved as XML in the Restore Center run's tasks folder; import it in Task Scheduler to bring it back.";
            outcome.Removed++;
        }
        else
        {
            item.Outcome = "Could not be deleted: " + r.Message;
            outcome.Failed++;
        }
    }

    private static string? TaskXml(string path)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return null;
            dynamic svc = Activator.CreateInstance(type)!;
            svc.Connect();
            var idx = path.LastIndexOf('\\');
            var folder = idx <= 0 ? "\\" : path[..idx];
            dynamic task = svc.GetFolder(folder).GetTask(path[(idx + 1)..]);
            return (string)task.Xml;
        }
        catch
        {
            return null;
        }
    }
}
