namespace DeviceAdvisor.ViewModels.Apps;

/// <summary>
/// The native apps. Adding one is a single line here plus its page class: the nav entry, the page host and the
/// self-test all read this list. Apps are not collector sections — they do not run during an inventory scan and
/// they are not offered in the PDF section picker.
/// </summary>
public static class AppCatalog
{
    public sealed record AppEntry(string Key, string Title, string Glyph, string Description, Func<MainViewModel, AppPageViewModel> Create);

    public static readonly AppEntry[] Apps =
    {
        new("app-clean", "Disk Cleaner", "",
            "Find and remove the caches, temporary files and traces Windows, your browsers and your applications leave behind",
            vm => new DiskCleanerPageViewModel(vm)),
        new("app-search", "Quick Search", "",
            "Find any file on this device as you type, from an index of the whole volume rather than a search of it",
            vm => new QuickSearchPageViewModel(vm)),
        new("app-dupes", "Duplicate Finder", "",
            "Find files that are copies of one another, decide which copy to keep, and reclaim the rest",
            vm => new DuplicateFinderPageViewModel(vm)),
        new("app-unlock", "Force Delete", "",
            "Remove files and folders Windows will not let go of — locked, in use, read-only or permission-protected — and take ownership when you need to",
            vm => new ForceDeletePageViewModel(vm)),
        new("app-drivers", "Driver Finder", "",
            "Find the latest official drivers for every device in this PC, compare them with what is installed, and download, install or back them up",
            vm => new DriverFinderPageViewModel(vm)),
        new("app-registry", "Registry Health", "",
            "A health report of registry entries that point at files which are gone, with safe, backed-up fixes. For tidiness and troubleshooting, not speed",
            vm => new RegistryHealthPageViewModel(vm)),
        new("app-uninstall", "Uninstaller", "",
            "Remove several applications in one go, one after the other, then clear away the folders, registry keys and shortcuts they leave behind",
            vm => new UninstallerPageViewModel(vm)),
        new(InstallerPageViewModel.PageKey, "Installer", "",
            "Install, update and repair applications from the WinGet catalog, several in one go, and keep them up to date every week",
            vm => new InstallerPageViewModel(vm))
    };

    public static AppEntry? Find(string? key) => key is null ? null : Apps.FirstOrDefault(a => a.Key == key);

    public static bool IsApp(string? key) => Find(key) is not null;
}
