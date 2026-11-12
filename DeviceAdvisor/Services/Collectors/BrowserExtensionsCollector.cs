using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class BrowserExtensionsCollector
{
    public const string ExtensionsCardTitle = "Installed extensions";

    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("extensions", "Browser extensions", "", "Extensions in every Edge, Chrome, Brave, Vivaldi, Opera and Firefox profile, with the permissions they hold");

        var items = BrowserExtensionService.ReadAll();
        var browsers = BrowserExtensionService.Browsers.Where(b => System.IO.Directory.Exists(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), b.RelativeUserData))).Select(b => b.Name).ToList();
        var risky = items.Where(i => i.Enabled && i.RiskyPermissions.Count > 0).ToList();
        var sideloaded = items.Where(i => i.Enabled && !i.FromStore && !i.ForcedByPolicy).ToList();

        var summary = s.AddCard("Summary");
        summary.Add("Browsers found", browsers.Count == 0 ? "None" : string.Join(", ", browsers))
            .Add("Extensions", items.Count == 0 ? "None" : $"{items.Count} ({items.Count(i => i.Enabled)} enabled)")
            .Add("Profiles scanned", items.Select(i => i.Browser + " " + i.Profile).Distinct().Count().ToString());
        foreach (var g in items.GroupBy(i => i.Browser).OrderBy(g => g.Key))
            summary.Add(g.Key, $"{g.Count()} extension(s) · {g.Count(i => i.Enabled)} enabled · {g.Count(i => i.RiskyPermissions.Count > 0)} with broad permissions");
        summary.Add("Broad permissions (enabled)", risky.Count == 0 ? "None" : risky.Count.ToString(), risky.Count == 0 ? RowStatus.Good : RowStatus.Info)
            .Add("Not from a store (enabled)", sideloaded.Count == 0 ? "None" : string.Join(", ", sideloaded.Select(i => i.Name).Distinct().Take(6)), sideloaded.Count == 0 ? RowStatus.Good : RowStatus.Warning)
            .Add("Forced by policy", items.Count(i => i.ForcedByPolicy) == 0 ? "None" : items.Count(i => i.ForcedByPolicy).ToString());
        summary.Note = "Extensions run inside the browser with whatever access they were granted; 'read and change all your data on all websites' is the one to watch. Double-click an extension to see its permissions, open it in the browser, remove it or block it by policy.";

        if (items.Count > 0)
        {
            var t = new InfoTable("Extension", "Browser", "Profile", "Version", "Enabled", "Source", "Broad permissions", "Installed") { ColumnWeights = new[] { 2.2, 1.1, 1.4, 0.8, 0.6, 1.0, 2.6, 1.0 } };
            foreach (var i in items.OrderBy(i => i.Enabled ? 0 : 1).ThenByDescending(i => i.RiskyPermissions.Count).ThenBy(i => i.Name))
            {
                var status = !i.Enabled ? RowStatus.None
                    : !i.FromStore && !i.ForcedByPolicy ? RowStatus.Warning
                    : i.RiskyPermissions.Count > 0 ? RowStatus.Info
                    : RowStatus.None;
                t.Add(i, status, i.Name, i.Browser, i.Profile, i.Version, i.Enabled ? "Yes" : "No", i.ForcedByPolicy ? "Policy" : i.FromStore ? "Store" : "Sideloaded", string.Join(", ", i.RiskyPermissions.Take(5)) + (i.RiskyPermissions.Count > 5 ? ", …" : ""), i.InstalledAt);
            }
            s.AddCard(ExtensionsCardTitle, $"{items.Count} extension(s)").Table = t;
        }
        else
        {
            s.AddCard(ExtensionsCardTitle, "None found").Add("Status", browsers.Count == 0 ? "No supported browser profile was found for the current user." : "No extensions are installed in the browser profiles that could be read.", RowStatus.Good);
        }

        s.Summary = items.Count == 0 ? "No extensions" : $"{items.Count} extensions · {risky.Count} with broad permissions" + (sideloaded.Count > 0 ? $" · {sideloaded.Count} sideloaded" : "");
        return s;
    }
}
