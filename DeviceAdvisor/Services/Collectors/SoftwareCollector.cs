using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Collectors;

internal static class SoftwareCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("software", "Software", "", "Installed applications, Microsoft Store apps and recent installations");

        var apps = new Dictionary<string, SoftwareItem>(StringComparer.OrdinalIgnoreCase);

        ReadUninstallKey(RegistryHive.LocalMachine, RegistryView.Registry64, "64-bit", apps);
        ReadUninstallKey(RegistryHive.LocalMachine, RegistryView.Registry32, "32-bit", apps);
        ReadUninstallKey(RegistryHive.CurrentUser, RegistryView.Registry64, "Current user", apps);
        var storeCount = ReadStoreApps(apps);

        var list = apps.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
        p.SoftwareCount = list.Count;

        var usage = SoftwareUsageService.Read();
        SoftwareUsageService.Apply(usage, list);
        var idle = list.Where(IsIdle).OrderByDescending(a => a.SizeBytes).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var noRecord = list.Count(a => a.Usage?.State == UsageState.NotSeen && !IsIdle(a));

        var summary = s.AddCard("Summary");
        summary.Add("Installed applications", list.Count.ToString())
            .Add("Desktop applications", (list.Count - storeCount).ToString())
            .Add("Microsoft Store apps", storeCount.ToString())
            .Add("Installed in last 30 days", list.Count(a => IsRecent(a.Installed, 30)).ToString())
            .Add("Distinct publishers", list.Select(a => a.Publisher).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count().ToString())
            .Add("Total reported size", Fmt.Bytes(list.Aggregate(0UL, (acc, a) => acc + a.SizeBytes)));

        var topPublishers = list.Where(a => a.Publisher.Length > 0)
            .GroupBy(a => NormalizePublisher(a.Publisher), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Take(6)
            .Select(g => $"{g.Key} ({g.Count()})");
        summary.Add("Top publishers", string.Join(", ", topPublishers));
        summary.Add("Used in the last 30 days", list.Count(a => a.Usage is { State: UsageState.Used, IdleDays: <= 30 }).ToString())
            .Add($"Not used in {IdleMonths} months or more", idle.Count > 0 ? $"{idle.Count} ({Fmt.Bytes(idle.Aggregate(0UL, (acc, a) => acc + a.SizeBytes))})" : "0");
        if (noRecord > 0) summary.Add("No record of running", noRecord.ToString());
        summary.Add("Usage records", usage.SourcesText + (usage.SeesEverything ? "" : " · run as administrator to add Prefetch, which sees every program that runs"),
            usage.SeesEverything ? RowStatus.None : RowStatus.Info);
        summary.Note = "Double-click an application to see its details, when it was last used, and to repair or uninstall it.";

        var recent = list.Where(a => IsRecent(a.Installed, 30)).OrderByDescending(a => a.Installed).Take(30).ToList();
        if (recent.Count > 0)
        {
            var t = new InfoTable("Application", "Version", "Publisher", "Installed") { ColumnWeights = new[] { 2.4, 1.3, 1.8, 0.9 } };
            foreach (var a in recent) t.Add(a, RowStatus.None, a.Name, a.Version, a.Publisher, a.Installed);
            s.AddCard("Recently installed or updated", "Last 30 days, by install folder date").Table = t;
        }

        if (idle.Count > 0)
        {
            var t = new InfoTable("Application", "Last used", "Installed", "Size", "Publisher") { ColumnWeights = new[] { 2.4, 0.9, 0.9, 0.7, 1.6 } };
            foreach (var a in idle) t.Add(a, RowStatus.None, a.Name, a.Usage!.Cell, a.Installed, a.SizeBytes > 0 ? Fmt.Bytes(a.SizeBytes, 0) : "", a.Publisher);
            var card = s.AddCard("Not used recently", $"No program from these has run in {IdleMonths} months or more · largest first");
            card.Table = t;
            card.Note = usage.WindowStart is DateTime since
                ? $"Candidates to uninstall. \"Not seen\" means none of its programs has run since at least {Fmt.Date(since)}, the oldest of this PC's Prefetch records."
                : "Candidates to uninstall, from the dates Windows recorded each program last running.";
        }

        var table = new InfoTable("Application", "Version", "Publisher", "Installed", "Last used", "Size", "Source")
        {
            ColumnWeights = new[] { 2.5, 1.2, 1.7, 0.9, 0.9, 0.7, 0.8 }
        };
        foreach (var a in list)
            table.Add(a, RowStatus.None, a.Name, a.Version, a.Publisher, a.Installed, a.Usage?.Cell ?? "", a.SizeBytes > 0 ? Fmt.Bytes(a.SizeBytes, 0) : "", a.Source);
        s.AddCard("Installed applications", $"{list.Count} application(s)").Table = table;

        var licenseNotes = new List<string>();
        var licenses = LicenseKeyService.Collect(licenseNotes);
        var licCard = s.AddCard(LicensesCardTitle, licenses.Count == 0 ? "None found" : $"{licenses.Count} license(s) · Windows' own key is on the Operating system page");
        if (licenses.Count > 0)
        {
            var lt = new InfoTable("Product", "Key", "License", "Status", "Found in") { ColumnWeights = new[] { 2.0, 2.1, 1.0, 1.4, 1.6 } };
            foreach (var l in licenses) lt.Add(l, l.Severity, l.Product, l.KeyCell, l.License, l.Status, l.FoundIn);
            licCard.Table = lt;
        }
        else
        {
            licCard.Add("Licenses", "No Office, SQL Server, VMware Workstation or WinRAR license was found on this PC.");
        }
        foreach (var n in licenseNotes) licCard.Add("Not read", n, RowStatus.Info);
        licCard.Note = "Product keys are shown in full where the product stores them, as on the Operating system page; treat this report as confidential. " +
                       "Windows licensing keeps only the last five characters of an installed key, and Microsoft 365 is licensed to an account rather than by a key.";

        // Placeholder; the Software page replaces this card after a winget check.
        var winget = s.AddCard(WingetCardTitle, WingetService.IsAvailable ? "Not checked yet" : "winget is not installed");
        winget.Add("Status", WingetService.IsAvailable
            ? "Use Check for upgrades to ask Windows Package Manager which installed applications have newer versions, then upgrade them one by one or all at once."
            : "Windows Package Manager (winget) is not available. Install 'App Installer' from the Microsoft Store to enable one-click upgrades.", RowStatus.Info);

        // Placeholder; the Software page replaces this card after an NVD check.
        var matched = list.Count(a => VulnerabilityService.Match(a) is not null);
        s.AddCard(VulnerabilityCardTitle, "Not checked yet")
            .Add("Status", $"Check {matched} recognised application(s) against the NIST National Vulnerability Database for CVEs affecting the installed version. Only applications with a curated CPE mapping are queried, so results are precise rather than exhaustive.", RowStatus.Info);

        s.Summary = $"{list.Count} applications · {storeCount} Store apps";
        return s;
    }

    public const string WingetCardTitle = "Available upgrades (winget)";
    public const string LicensesCardTitle = "Licenses and product keys";
    public const string VulnerabilityCardTitle = "Known vulnerabilities (NVD)";

    private const int IdleMonths = SoftwareUsageService.IdleThresholdDays / 30;

    /// <summary>Last used long enough ago, or not seen for as long as the records reach back (only Prefetch reaches back far enough).</summary>
    private static bool IsIdle(SoftwareItem a) =>
        a.Usage is { State: UsageState.Used or UsageState.NotSeen, IdleDays: >= SoftwareUsageService.IdleThresholdDays };

    private static bool IsRecent(string installed, int days) =>
        DateTime.TryParseExact(installed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && (DateTime.Now - d).TotalDays <= days;

    private static string NormalizePublisher(string s)
    {
        s = Regex.Replace(s, @"\s*(,|\.)?\s*(Inc|Corp(oration)?|LLC|Ltd|Limited|GmbH|Co)\.?$", "", RegexOptions.IgnoreCase).Trim().TrimEnd(',', '.');
        return s.Length == 0 ? "Unknown" : s;
    }

    internal static void ReadUninstallKey(RegistryHive hive, RegistryView view, string source, Dictionary<string, SoftwareItem> apps)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            const string uninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
            using var root = baseKey.OpenSubKey(uninstallPath);
            if (root is null) return;
            var hiveName = hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
            var viewName = view == RegistryView.Registry32 && Environment.Is64BitOperatingSystem ? @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" : uninstallPath;

            foreach (var sub in root.GetSubKeyNames())
            {
                try
                {
                    using var k = root.OpenSubKey(sub);
                    if (k is null) continue;
                    var name = (k.GetValue("DisplayName") as string)?.Trim();
                    if (string.IsNullOrEmpty(name)) continue;
                    if (name.StartsWith('@')) name = IndirectString.Resolve(name) ?? name;
                    if (k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                    if (k.GetValue("ParentKeyName") is string parent && parent.Length > 0) continue;
                    if (k.GetValue("ReleaseType") is string rt && (rt.Contains("Update", StringComparison.OrdinalIgnoreCase) || rt.Contains("Hotfix", StringComparison.OrdinalIgnoreCase))) continue;
                    if (Regex.IsMatch(name, @"\(KB\d{6,}\)", RegexOptions.IgnoreCase)) continue;
                    if (k.GetValue("UninstallString") is null && k.GetValue("WindowsInstaller") is null && k.GetValue("NoRemove") is null && k.GetValue("DisplayVersion") is null) continue;

                    var item = new SoftwareItem
                    {
                        Name = name,
                        Version = (k.GetValue("DisplayVersion") as string)?.Trim() ?? "",
                        Publisher = (k.GetValue("Publisher") as string)?.Trim() ?? "",
                        Installed = Fmt.RegistryDate(k.GetValue("InstallDate") as string),
                        SizeBytes = k.GetValue("EstimatedSize") is int es ? (ulong)Math.Max(0, es) * 1024 : 0UL,
                        Source = source,
                        InstallLocation = (k.GetValue("InstallLocation") as string)?.Trim().Trim('"') ?? "",
                        InstallSource = (k.GetValue("InstallSource") as string)?.Trim() ?? "",
                        UninstallString = (k.GetValue("UninstallString") as string)?.Trim() ?? "",
                        QuietUninstallString = (k.GetValue("QuietUninstallString") as string)?.Trim() ?? "",
                        ModifyPath = (k.GetValue("ModifyPath") as string)?.Trim() ?? "",
                        HelpLink = (k.GetValue("HelpLink") as string)?.Trim() ?? "",
                        AboutUrl = (k.GetValue("URLInfoAbout") as string)?.Trim() ?? "",
                        DisplayIcon = (k.GetValue("DisplayIcon") as string)?.Trim() ?? "",
                        RegistryKey = $@"{hiveName}\{viewName}\{sub}",
                        IsMsi = k.GetValue("WindowsInstaller") is int wi && wi == 1,
                        NoModify = k.GetValue("NoModify") is int nm && nm == 1,
                        NoRepair = k.GetValue("NoRepair") is int nr && nr == 1,
                        NoRemove = k.GetValue("NoRemove") is int nrm && nrm == 1
                    };
                    if (Regex.IsMatch(sub, @"^\{[0-9A-Fa-f-]{36}\}$")) item.ProductCode = sub;
                    if (!item.IsMsi && item.UninstallString.Contains("msiexec", StringComparison.OrdinalIgnoreCase)) item.IsMsi = true;

                    if (string.IsNullOrEmpty(item.Installed))
                    {
                        try
                        {
                            if (item.InstallLocation.Length > 0 && Directory.Exists(item.InstallLocation))
                                item.Installed = Fmt.Date(Directory.GetCreationTime(item.InstallLocation));
                        }
                        catch
                        {
                        }
                    }

                    var key = name + "|" + item.Version;
                    if (apps.ContainsKey(key)) continue;
                    apps[key] = item;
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

    private static readonly string[] FrameworkPrefixes =
    {
        "Microsoft.VCLibs", "Microsoft.NET.Native", "Microsoft.UI.Xaml", "Microsoft.Services.Store.Engagement",
        "Microsoft.WindowsAppRuntime", "Microsoft.DirectX", "Microsoft.Advertising"
    };

    private static int ReadStoreApps(Dictionary<string, SoftwareItem> apps)
    {
        var count = 0;
        try
        {
            using var root = Reg.Open(RegistryHive.CurrentUser, @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (root is null) return 0;

            // The repository keeps a key per installed version, and an update can leave the old one behind with its
            // folder gone; take one version per package so the version and the name come from what is installed.
            var versions = new List<(string full, bool present)>();
            foreach (var full in root.GetSubKeyNames())
            {
                var parts = full.Split('_');
                if (parts.Length < 4) continue;
                if (FrameworkPrefixes.Any(f => parts[0].StartsWith(f, StringComparison.OrdinalIgnoreCase))) continue;
                var present = false;
                try
                {
                    using var k = root.OpenSubKey(full);
                    present = k?.GetValue("PackageRootFolder") is string folder && folder.Length > 0 && Directory.Exists(folder);
                }
                catch
                {
                }
                versions.Add((full, present));
            }

            foreach (var full in CurrentPackages(versions))
            {
                try
                {
                    // Name_Version_Architecture_ResourceId_PublisherId
                    var parts = full.Split('_');
                    var pkgName = parts[0];
                    var version = parts[1];

                    using var k = root.OpenSubKey(full);
                    var rootFolder = k?.GetValue("PackageRootFolder") as string ?? "";
                    var registryName = k?.GetValue("DisplayName") as string ?? "";
                    var displayName = IndirectString.IsIndirect(registryName) ? "" : registryName.Trim();
                    var manifestName = "";
                    var publisher = "";
                    var isFramework = false;

                    if (rootFolder.Length > 0)
                    {
                        var manifest = Path.Combine(rootFolder, "AppxManifest.xml");
                        if (File.Exists(manifest))
                        {
                            try
                            {
                                var doc = XDocument.Load(manifest);
                                var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
                                var props = doc.Root?.Element(ns + "Properties");
                                isFramework = string.Equals(props?.Element(ns + "Framework")?.Value, "true", StringComparison.OrdinalIgnoreCase);
                                var dn = props?.Element(ns + "DisplayName")?.Value?.Trim() ?? "";
                                if (IndirectString.IsIndirect(dn)) manifestName = dn;
                                else if (dn.Length > 0) displayName = dn;
                                var pd = props?.Element(ns + "PublisherDisplayName")?.Value?.Trim() ?? "";
                                publisher = IndirectString.Resolve(pd, full, pkgName) ?? "";
                                if (publisher.Length == 0)
                                {
                                    var pub = doc.Root?.Element(ns + "Identity")?.Attribute("Publisher")?.Value ?? "";
                                    var cn = Regex.Match(pub, @"CN=([^,]+)");
                                    if (cn.Success && !Regex.IsMatch(cn.Groups[1].Value, @"^[0-9A-F-]{36}$", RegexOptions.IgnoreCase)) publisher = cn.Groups[1].Value.Trim();
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                    if (isFramework) continue;
                    if (displayName.Length == 0)
                        displayName = IndirectString.Resolve(registryName, full, pkgName) ?? IndirectString.Resolve(manifestName, full, pkgName) ?? FallbackPackageName(pkgName, registryName);
                    if (publisher.Length == 0 && pkgName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)) publisher = "Microsoft Corporation";

                    var installed = "";
                    try
                    {
                        if (rootFolder.Length > 0 && Directory.Exists(rootFolder)) installed = Fmt.Date(Directory.GetCreationTime(rootFolder));
                    }
                    catch
                    {
                    }
                    var key = displayName + "|" + version;
                    if (apps.ContainsKey(key)) continue;
                    apps[key] = new SoftwareItem
                    {
                        Name = displayName,
                        Version = version,
                        Publisher = publisher,
                        Installed = installed,
                        Source = "Store",
                        InstallLocation = rootFolder,
                        PackageFullName = full,
                        RegistryKey = @"HKCU\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages\" + full
                    };
                    count++;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return count;
    }

    /// <summary>
    /// One repository key per package: the version whose folder is on disk, newest first; when no version has a folder
    /// left, the newest. Order follows the first appearance of each package.
    /// </summary>
    internal static List<string> CurrentPackages(IEnumerable<(string full, bool present)> versions) =>
        versions
            .GroupBy(v => v.full.Split('_')[0], StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(v => v.present)
                .ThenByDescending(v => Version.TryParse(v.full.Split('_')[1], out var ver) ? ver : new Version(0, 0))
                .First().full)
            .ToList();

    /// <summary>
    /// The name to show when no resource can be loaded. System packages named by a GUID point at a readable resource
    /// map (<c>ms-resource://FilePicker/…</c> → "File Picker"); everything else is spelled out from the package name.
    /// </summary>
    internal static string FallbackPackageName(string pkgName, string? indirectName)
    {
        if (Guid.TryParse(pkgName, out _) && IndirectString.ResourceMap(indirectName) is { } map && !Guid.TryParse(map, out _))
            return FriendlyPackageName(map);
        return FriendlyPackageName(pkgName);
    }

    internal static string FriendlyPackageName(string pkgName)
    {
        var name = pkgName;
        foreach (var prefix in new[] { "Microsoft.Windows.", "Microsoft.", "MicrosoftWindows.", "Windows." })
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.Length > prefix.Length) { name = name.Substring(prefix.Length); break; }
        name = Regex.Replace(name, @"(?<=[a-z])(?=[A-Z])", " ");
        return name.Replace(".", " ");
    }
}
