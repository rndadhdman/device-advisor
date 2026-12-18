using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Installer;
using DeviceAdvisor.ViewModels.Apps;

namespace DeviceAdvisor.ViewModels;

/// <summary>The Installer's blades: a catalog app, an installed package, and the category picker.</summary>
public static partial class BladeFactory
{
    private static BladeViewModel? InstallerRow(MainViewModel owner, InstallerPageViewModel page, object? tag) => tag switch
    {
        CatalogApp a => CatalogAppBlade(owner, page, a),
        InstalledPackage p => InstalledPackageBlade(owner, page, p),
        _ => null
    };

    // ================================================================== a catalog app
    internal static BladeViewModel CatalogAppBlade(MainViewModel owner, InstallerPageViewModel page, CatalogApp a)
    {
        var store = page.Store;
        var meta = store is not null && a.InWinget ? store.GetMetadata(a.Id, a.CatalogVersion == "—" ? null : a.CatalogVersion) : new PackageInfo();
        var installed = a.InWinget ? page.InstalledFor(a) : null;
        var family = a.InWinget ? store?.Families.Find(a.Id) : null;
        var b = new BladeViewModel(owner, "", a.Name)
        {
            TypeKey = "catalogapp",
            Subtitle = Fmt.Join(a.Publisher, a.CatalogVersion != "—" ? "· " + a.CatalogVersion : "", "· " + a.Category),
            Status = a.StatusKind == RowStatus.Info ? RowStatus.None : a.StatusKind,
            StatusText = a.State is InstallState.Checking ? null : a.StatusText
        };

        var about = b.Group("About", "", expanded: true);
        about.Summary = Fmt.Join(a.Publisher, meta.License.Length > 0 ? "· " + meta.License : "");
        var aboutSection = b.AddSection();
        aboutSection.Text = meta.Description.Length > 0 ? meta.Description : a.InWinget ? null : "Not published in WinGet: get it from the publisher's own site.";
        b.AddSection()
            .Add("Publisher", a.Publisher)
            .Add("Homepage", meta.Website)
            .Add("Licence", meta.License)
            .Add("Latest version", a.CatalogVersion != "—" ? a.CatalogVersion + " (in the catalog; WinGet installs the current one)" : null)
            .Add("WinGet ID", a.InWinget ? a.Id : null)
            .Add("Category", a.Category)
            .Add("Featured group", a.FeaturedGroup.Length > 0 ? a.FeaturedGroup : null)
            .Add("Language editions", a.EditionCount > 1 ? $"{a.EditionCount} (separate WinGet IDs, one row here)" : null)
            .Add("Installs", family is not null && page.EditionFor(a) is var edition && !edition.Equals(a.Id, StringComparison.OrdinalIgnoreCase)
                ? edition + " (your preferred language)" : null)
            .Add("Installed edition", installed is not null && !installed.Id.Equals(a.Id, StringComparison.OrdinalIgnoreCase) ? installed.Id : null);

        if (a.InWinget)
        {
            var inst = b.Group("Installers", "");
            inst.Summary = Fmt.Join(meta.ShortInstallerType(), "· " + meta.ScopeSummary(), a.Silent ? "· silent" : "");
            var (scope, blocked) = page.ScopeFor(a);
            b.AddSection()
                .Add("Type", meta.DetailedInstallerType())
                .Add("Scope", meta.ScopeSummary() switch
                {
                    "Machine / user" => "Machine-wide or per user",
                    "Machine" => "Machine-wide (all users)",
                    "User only" => "Per user only",
                    var s => s
                })
                .AddAlways("Silent", a.Silent ? "Yes: every installer of this version is marked silent in its manifest" : "Standard: WinGet asks for a silent install; some installers still show a window")
                .Add("Architectures", string.Join(", ", meta.Architectures()))
                .Add("Languages", meta.Locales.Length > 0 ? string.Join(", ", meta.Locales) : null)
                .AddAlways("Here it installs", blocked ?? ScopeWords(scope, page), blocked is null ? RowStatus.None : RowStatus.Warning);
            var variants = b.AddSection("Variants");
            foreach (var v in meta.Installers.Take(24))
                variants.AddAlways(Fmt.Join(v.Arch.Length > 0 ? v.Arch : "any", v.Locale.Length > 0 ? "· " + v.Locale : ""),
                    Fmt.Join(v.Kind.Length > 0 ? v.Kind : "installer", v.Scope.Length > 0 ? "· " + v.Scope : "", v.Codes.Length > 0 ? "· " + string.Join(", ", v.Codes.Take(2)) : "", v.Family.Length > 0 ? "· " + v.Family : ""));
            if (meta.Installers.Length > 24) variants.AddAlways("…", $"and {meta.Installers.Length - 24} more");
        }

        var here = b.Group("On this PC", "", expanded: installed is not null || a.LastResult.Length > 0);
        here.Summary = a.StatusText;
        here.Status = a.StatusKind == RowStatus.Info ? RowStatus.None : a.StatusKind;
        var auto = SafeAuto();
        b.AddSection()
            .AddAlways("Status", a.StatusText, a.StatusKind == RowStatus.Info ? RowStatus.None : a.StatusKind)
            .Add("Installed version", a.InstalledVersion)
            .Add("Available version", a.AvailableVersion)
            .Add("Last result", a.LastResult)
            .Add("Auto-update", installed is not null ? AutoUpdateManager.Describe(auto, a.Id) : null);

        if (a.InWinget)
        {
            var locale = page.LocaleFor(a);
            var (scope, _) = page.ScopeFor(a);
            var cmd = b.Group("Command", "");
            cmd.Summary = "The winget command that does the same";
            var installId = page.EditionFor(a);
            b.AddSection().Text = PackageInfo.WingetCommand(WingetVerbText.Install, installId, locale, scope);
            b.Add(Copy(b, "Copy install command", () => PackageInfo.WingetCommand(WingetVerbText.Install, installId, locale, scope)));
            b.EndGroup();
        }

        b.Group("Actions", "", expanded: true);
        var notInWinget = a.InWinget ? null : "Not in WinGet.";
        var block = notInWinget ?? page.ScopeFor(a).Blocked;
        var isInstalled = a.State is InstallState.Installed or InstallState.UpdateAvailable;
        b.Add(new BladeAction("Install", "", () => page.InstallAsync(new[] { a }, b), isPrimary: !isInstalled,
            disabledReason: block ?? (isInstalled ? "Already installed." : null)));
        if (a.InWinget && meta.Locales.Length > 1)
            b.Add(new BladeChoice("Install in another language", meta.Locales, page.LocaleFor(a) is { Length: > 0 } l ? l : meta.Locales[0],
                chosen => page.InstallAsync(new[] { a }, b, chosen), "Install"));
        if (family is { Members.Length: > 1 })
        {
            // Language editions are separate WinGet IDs folded into this row: pick one to install.
            var labels = family.Members.Select((m, i) => (i, l: LanguageFamilies.Language(family, m[2])))
                .OrderBy(x => x.i == 0 ? 0 : 1).ThenBy(x => x.l, StringComparer.CurrentCultureIgnoreCase).Select(x => x.l).ToList();
            var byLabel = family.Members.GroupBy(m => LanguageFamilies.Language(family, m[2])).ToDictionary(g => g.Key, g => g.First()[2]);
            labels = labels.Distinct().ToList();
            var current = page.EditionFor(a);
            var start = labels.FirstOrDefault(l => byLabel[l].Equals(current, StringComparison.OrdinalIgnoreCase)) ?? labels[0];
            b.Add(new BladeChoice("Language edition", labels, start,
                chosen => page.InstallAsync(new[] { a }, b, null, byLabel.GetValueOrDefault(chosen, a.Id)), "Install"));
        }
        b.Add(new BladeAction("Update", "", () => installed is null ? Task.CompletedTask : page.UpdateAsync(new[] { installed }, b), isPrimary: a.State == InstallState.UpdateAvailable,
            disabledReason: installed is null ? "Not installed." : !installed.UpdateAvailable ? "Up to date." : page.WingetBlock(installed)));
        b.Add(new BladeAction("Repair", "", () => installed is null ? Task.CompletedTask : page.RepairAsync(new[] { installed }, b),
            disabledReason: installed is null ? "Not installed." : page.WingetBlock(installed)));
        b.Add(new BladeAction("Uninstall", "", () => installed is null ? Task.CompletedTask : page.UninstallAsync(new[] { installed }, b), isDestructive: true,
            disabledReason: installed is null ? "Not installed." : null));
        AddAutoActions(b, page, installed);
        if (meta.Website.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            b.Add(Open("Homepage", "", meta.Website));
        b.EndGroup();
        return b;
    }

    private static string ScopeWords(string scope, InstallerPageViewModel page)
    {
        var words = InstallerPageViewModel.ScopeWords(scope);
        return char.ToUpperInvariant(words[0]) + words[1..] + (scope.Length == 0 ? " (the manifest declares no scope)" : "") +
               (page.Owner.IsElevated ? "" : "; Device Advisor is not running as administrator");
    }

    private static AutoUpdateSettings SafeAuto()
    {
        try
        {
            return AutoUpdateManager.Load(AutoUpdateManager.ActiveScope);
        }
        catch
        {
            return new AutoUpdateSettings();
        }
    }

    private static void AddAutoActions(BladeViewModel b, InstallerPageViewModel page, InstalledPackage? installed)
    {
        var why = installed is null ? "Not installed." : !installed.FromWinget || !WingetClient.IsValidId(installed.Id) ? "Not from the winget source." : null;
        var active = installed is not null && AutoUpdateManager.IsActiveFor(SafeAuto(), installed.Id);
        b.Add(new BladeAction("Auto-update on", "", () => page.AutoTurnOnAsync(new[] { installed!.Id }),
            disabledReason: why ?? (active ? "Already covered." : AutoUpdateManager.ActiveScope == AutoUpdateScope.User && AutoUpdateManager.IsLimitedAdmin ? "Restart Device Advisor as administrator: Windows will not start it from your own task." : null)));
        b.Add(new BladeAction("Auto-update off", "", () => page.AutoExcludeAsync(new[] { installed!.Id }),
            disabledReason: why ?? (!active ? "Not covered." : null)));
    }

    // ================================================================== an installed package
    internal static BladeViewModel InstalledPackageBlade(MainViewModel owner, InstallerPageViewModel page, InstalledPackage p)
    {
        var store = page.Store;
        var inCatalog = store is not null && store.PackagesById.ContainsKey(p.Id);
        var meta = inCatalog ? store!.GetMetadata(p.Id) : new PackageInfo();
        var match = page.MatchFor(p);
        var block = page.WingetBlock(p);
        var b = new BladeViewModel(owner, "", p.Name)
        {
            TypeKey = "installedpackage",
            Subtitle = Fmt.Join(p.Id, p.InstalledVersion.Length > 0 ? "· " + p.InstalledVersion : ""),
            Status = p.UpdateAvailable && p.FromWinget ? RowStatus.Warning : RowStatus.None,
            StatusText = p.UpdateAvailable && p.FromWinget ? "Update available" : null
        };

        var details = b.Group("Details", "", expanded: true);
        details.Summary = Fmt.Join(p.InstalledVersion, p.UpdateAvailable ? "→ " + p.AvailableVersion : "", p.FromWinget ? "· winget" : "· local entry");
        var d = b.AddSection();
        d.Text = meta.Description.Length > 0 ? meta.Description : null;
        b.AddSection()
            .AddAlways("WinGet ID", p.Id)
            .Add("Installed version", p.InstalledVersion)
            .Add("Available version", p.UpdateAvailable ? p.AvailableVersion : null)
            .AddAlways("Source", p.FromWinget ? "winget" : "A local entry WinGet cannot map to its source")
            .Add("Publisher", meta.Publisher)
            .Add("Homepage", meta.Website)
            .Add("Licence", meta.License)
            .Add("Installed for", page.IsMachineWide(p) ? "All users" : match?.Item is not null ? "This account" : null)
            .Add("Cannot be changed here", block, RowStatus.Warning);

        var un = b.Group("Uninstall", "");
        un.Summary = match?.Item is not null ? "Hands over to the Uninstaller (" + match.Rule + ")" : "No Uninstaller entry: a WinGet uninstall, with no leftover scan";
        b.AddSection()
            .AddAlways("Uninstaller entry", match?.Item is { } item ? item.Name + (item.Version.Length > 0 ? " " + item.Version : "") : "Not found")
            .Add("Matched by", match?.Item is not null ? match.Rule : null)
            .Add("Entry", match?.Item?.IsStoreApp == true ? match.Item.PackageFullName : match?.Item?.RegistryKey);

        if (p.FromWinget && WingetClient.IsValidId(p.Id))
        {
            var cmd = b.Group("Command", "");
            cmd.Summary = "The winget command that does the same";
            b.AddSection().Text = PackageInfo.WingetCommand(WingetVerbText.Upgrade, p.Id, null, null);
            b.Add(Copy(b, "Copy update command", () => PackageInfo.WingetCommand(WingetVerbText.Upgrade, p.Id, null, null)));
            b.EndGroup();
        }

        b.Group("Actions", "", expanded: true);
        b.Add(new BladeAction("Update", "", () => page.UpdateAsync(new[] { p }, b), isPrimary: p.UpdateAvailable,
            disabledReason: block ?? (!p.UpdateAvailable ? "Up to date." : null)));
        b.Add(new BladeAction("Repair", "", () => page.RepairAsync(new[] { p }, b), disabledReason: block));
        b.Add(new BladeAction("Uninstall", "", () => page.UninstallAsync(new[] { p }, b), isDestructive: true));
        AddAutoActions(b, page, p);
        if (meta.Website.StartsWith("http", StringComparison.OrdinalIgnoreCase)) b.Add(Open("Homepage", "", meta.Website));
        b.Add(Open("Apps & features", "", "ms-settings:appsfeatures"));
        b.EndGroup();
        return b;
    }

    // ================================================================== the category picker
    public static BladeViewModel InstallerCategoryBlade(MainViewModel owner, InstallerPageViewModel page)
    {
        var store = page.Store!;
        var b = new BladeViewModel(owner, "", "Choose a category")
        {
            TypeKey = "installercategories",
            Glyph = page.Glyph,
            Breadcrumb = "Apps  ›  " + page.Title,
            Subtitle = $"{store.Categories.Length} categories · {store.BrowseRaw.Length:N0} packages"
        };
        b.AddSection().Text = "A category lists its 50 most popular apps first; Show all, on the Catalog tab, lists every one. The Category column's menu filters any list too.";
        b.Group("Lists", "", expanded: true);
        b.Add(new BladeAction("Featured", "", () => Pick(owner, page.ShowAsync("featured")), isPrimary: page.CurrentMode == "featured"));
        b.Add(new BladeAction($"All · {store.BrowseRaw.Length:N0}", "", () => Pick(owner, page.ShowAsync("all"))));
        b.EndGroup();
        b.Group("Categories", "", expanded: true);
        foreach (var cat in store.Categories)
        {
            var c = cat;
            b.Add(new BladeAction($"{c} · {store.CategoryTotalCounts[c]:N0}", "", () => Pick(owner, page.ShowAsync("category", c)),
                isPrimary: page.CurrentMode == "category" && page.CurrentCategory == c));
        }
        b.EndGroup();
        return b;
    }

    private static async Task Pick(MainViewModel owner, Task show)
    {
        owner.CloseBlade();
        await show;
    }
}
