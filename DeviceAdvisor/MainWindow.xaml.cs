using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DeviceAdvisor.Models;
using DeviceAdvisor.ViewModels;

namespace DeviceAdvisor;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly string? _screenshotDir;

    public MainWindow() : this(null)
    {
    }

    public MainWindow(string? screenshotDir)
    {
        _screenshotDir = screenshotDir;
        InitializeComponent();
        Services.ThemeService.Track(this);
        DataContext = _vm;
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        // The Disk Cleaner's advanced sweep goes through the index when one is available, and the crawl when not.
        Services.Apps.IndexFileEnumerator.Install();
        SetUpHotkey();
        await _vm.LoadAsync();
        if (_screenshotDir is not null) await CaptureScreenshotsAsync(_screenshotDir);
    }

    // ------------------------------------------------------------------ global hotkey (Quick Search)
    private const int HotkeyId = 0xDA01;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkF = 0x46;
    private HwndSource? _source;
    private bool _hotkeyRegistered;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    /// <summary>
    /// Win+Shift+F brings the window forward on Quick Search. Off unless the setting asks for it, because a
    /// system-wide hotkey is taken from every other application on the device.
    /// </summary>
    private void SetUpHotkey()
    {
        ViewModels.Apps.QuickSearchPageViewModel.HotkeyChanged = wanted => Dispatcher.Invoke(() => ApplyHotkey(wanted));
        ApplyHotkey(ViewModels.Apps.QuickSearchPageViewModel.HotkeyWanted);
        Closed += (_, _) =>
        {
            Services.Log.Info("ui", "Window closed");
            ApplyHotkey(false);
            Services.Apps.FileIndexService.Clear();
        };
    }

    private void ApplyHotkey(bool wanted)
    {
        try
        {
            _source ??= PresentationSource.FromVisual(this) as HwndSource;
            if (_source is null) return;
            if (wanted == _hotkeyRegistered) return;
            if (wanted)
            {
                if (!RegisterHotKey(_source.Handle, HotkeyId, ModWin | ModShift | ModNoRepeat, VkF)) return;
                _source.AddHook(HotkeyHook);
                _hotkeyRegistered = true;
            }
            else
            {
                UnregisterHotKey(_source.Handle, HotkeyId);
                _source.RemoveHook(HotkeyHook);
                _hotkeyRegistered = false;
            }
        }
        catch
        {
        }
    }

    private IntPtr HotkeyHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_HOTKEY = 0x0312;
        if (msg != WM_HOTKEY || wParam.ToInt32() != HotkeyId) return IntPtr.Zero;
        handled = true;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        _vm.NavigateTo("app-search");
        Dispatcher.BeginInvoke(new Action(() => AppSearchBoxOfCurrentPage()?.Focus()), DispatcherPriority.Input);
        return IntPtr.Zero;
    }

    /// <summary>Finds the app page's own search box in the visual tree so the hotkey can put the caret in it.</summary>
    private System.Windows.Controls.TextBox? AppSearchBoxOfCurrentPage()
    {
        var found = new List<System.Windows.Controls.TextBox>();
        Collect(this, found);
        return found.FirstOrDefault(t => t.Name == "AppSearchBox");

        static void Collect(DependencyObject root, List<System.Windows.Controls.TextBox> into)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is System.Windows.Controls.TextBox box) into.Add(box);
                Collect(child, into);
            }
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Escape && _vm.HasBlade)
        {
            _vm.CloseBlade();
            e.Handled = true;
        }
        else if (e.Key == Key.F5 && _vm.RefreshCommand.CanExecute(null))
        {
            _vm.RefreshCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.E && Keyboard.Modifiers == ModifierKeys.Control && _vm.ExportPdfCommand.CanExecute(null))
        {
            _vm.ExportPdfCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && _vm.ShowSearch)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SearchBox.IsKeyboardFocused)
        {
            _vm.SearchText = "";
            e.Handled = true;
        }
    }

    /// <summary>Double-click on a card row (tunnelling, so the selectable text box does not swallow it).</summary>
    private void OnCardRowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not FrameworkElement { DataContext: InfoRow row }) return;
        _vm.OpenCardRow(row);
        e.Handled = true;
    }

    private void OnBackdropMouseDown(object sender, MouseButtonEventArgs e) => _vm.CloseBlade();

    // ------------------------------------------------------------------ drag files onto an app page (Force Delete)
    private void OnAppPageDragOver(object sender, DragEventArgs e)
    {
        e.Effects = _vm.CurrentPage is ViewModels.Apps.IFileDropTarget && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnAppPageDrop(object sender, DragEventArgs e)
    {
        if (_vm.CurrentPage is ViewModels.Apps.IFileDropTarget target &&
            e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            target.OnFilesDropped(files);
        }
        e.Handled = true;
    }

    /// <summary>
    /// Diagnostic helper: renders every navigation page (and a few blades) to PNG, then closes the window.
    /// DEVICEADVISOR_SHOTS_ONLY=clean captures the Disk Cleaner section alone, so a change there is quick to review.
    /// </summary>
    private async Task CaptureScreenshotsAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var cleanOnly = string.Equals(Environment.GetEnvironmentVariable("DEVICEADVISOR_SHOTS_ONLY"), "clean", StringComparison.OrdinalIgnoreCase);
        var index = 0;
        if (string.Equals(Environment.GetEnvironmentVariable("DEVICEADVISOR_SHOTS_ONLY"), "installer", StringComparison.OrdinalIgnoreCase))
        {
            index = await CaptureInstallerAsync(dir, index);
            Services.Log.Info("screenshots", $"Screenshots finished: {index} page(s) captured to {dir}");
            Close();
            return;
        }
        foreach (var item in cleanOnly ? new List<NavItem>() : _vm.NavItems.Where(n => !n.IsHeader).ToList())
        {
            _vm.SelectedNav = item;
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-{item.Key}.png"));
            index++;
        }

        // The Disk Cleaner app: a real (read-only) scan, then each tab, the settings drawer, a rule blade,
        // the file-type picker, the schedule blade and the Restore Center.
        _vm.NavigateTo("app-clean");
        await SettleAsync();
        if (_vm.CurrentPage is ViewModels.Apps.DiskCleanerPageViewModel cleaner)
        {
            Save(Path.Combine(dir, $"{index:00}-app-clean-before-scan.png"));
            index++;

            var cleanScan = cleaner.ScanAsync();
            await Task.Delay(1200);
            Save(Path.Combine(dir, $"{index:00}-app-clean-scanning.png"));
            index++;
            await Task.WhenAny(cleanScan, Task.Delay(TimeSpan.FromMinutes(3)));
            await SettleAsync();

            foreach (var tab in cleaner.Tabs.ToList())
            {
                cleaner.SelectTabCommand.Execute(tab);
                await SettleAsync();
                Save(Path.Combine(dir, $"{index:00}-app-clean-{tab.Key}.png"));
                index++;
            }

            index = await CaptureCleanerTableAsync(dir, index, cleaner);

            // A real sweep of the ticked drives, so the advanced grid is reviewed with rows in it.
            var advanced = cleaner.Tabs.FirstOrDefault(t => t.Key == "advanced");
            if (advanced is not null)
            {
                cleaner.SelectTabCommand.Execute(advanced);
                await SettleAsync();
                var sweep = cleaner.SweepAsync();
                await Task.WhenAny(sweep, Task.Delay(TimeSpan.FromMinutes(4)));
                await SettleAsync();
                Save(Path.Combine(dir, $"{index:00}-app-clean-advanced-results.png"));
                index++;
            }

            cleaner.SelectTabCommand.Execute(cleaner.Tabs[0]);
            await SettleAsync();
            cleaner.IsSettingsOpen = true;
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-clean-settings.png"));
            index++;
            cleaner.IsSettingsOpen = false;
            await SettleAsync();

            var row = cleaner.Tabs[0].Table.Rows.FirstOrDefault(r => r.IsItem && r.Bytes > 0)
                      ?? cleaner.Tabs[0].Table.Rows.FirstOrDefault(r => r.IsItem);
            if (row is not null)
            {
                cleaner.OpenRowCommand.Execute(row);
                await SettleAsync();
                Save(Path.Combine(dir, $"{index:00}-app-clean-rule-blade.png"));
                index++;
                _vm.CloseBlade();
                await SettleAsync();
            }

            foreach (var (blade, name) in new (BladeViewModel, string)[]
                     {
                         (BladeFactory.RestoreCenter(_vm), "restore-center"),
                         (BladeFactory.SweepRules(_vm, cleaner), "file-types"),
                         (BladeFactory.CleanSchedule(_vm, cleaner), "schedule")
                     })
            {
                _vm.ShowBlade(blade);
                await SettleAsync();
                Save(Path.Combine(dir, $"{index:00}-app-clean-{name}-blade.png"));
                index++;
                _vm.CloseBlade();
                await SettleAsync();
            }
        }

        if (cleanOnly)
        {
            index = await CaptureThemeSwitchAsync(dir, index);
            Services.Log.Info("screenshots", $"Screenshots finished: {index} page(s) captured to {dir}");
            Close();
            return;
        }

        index = await CaptureQuickSearchAsync(dir, index);
        index = await CaptureDuplicateFinderAsync(dir, index);
        index = await CaptureForceDeleteAsync(dir, index);
        index = await CaptureInstallerAsync(dir, index);

        // Blades for a few entity types
        foreach (var key in new[] { "software", "services", "users", "startup", "storage", "compliance", "scanners", "processes", "tasks", "network", "events", "listeners", "certs", "persistence", "extensions" })
        {
            _vm.NavigateTo(key);
            await SettleAsync();
            var section = _vm.Profile?[key];
            var card = section?.Cards.FirstOrDefault(c => c.HasTable && (key != "compliance" || c.Title == "Gaps to address") && (key != "scanners" || c.Title == Services.Collectors.ScannersCollector.CatalogCardTitle))
                       ?? section?.Cards.FirstOrDefault(c => c.HasTable);
            var row = card?.Table?.Rows.FirstOrDefault();
            if (card is null || row is null) continue;
            _vm.OpenRow(new RowActivation(card, row));
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-{key}-blade.png"));
            _vm.CloseBlade();
            index++;
        }

        // The data-recovery cards sit below the fold on the Storage page, so scroll down and capture them too.
        _vm.NavigateTo("storage");
        await SettleAsync();
        foreach (var offset in new[] { 700.0, 1500.0, 2300.0 })
        {
            if (!ScrollPage(offset)) break;
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-storage-recovery-{offset:0}.png"));
            index++;
        }
        ScrollPage(0);
        await SettleAsync();

        // Storage and data-recovery blades: the disk, the volume, a recovery tool, a deleted item, a shadow copy.
        foreach (var (cardTitle, name, pick) in new (string, string, Func<TableRow, bool>)[]
                 {
                     ("Physical disks", "disk", _ => true),
                     ("Volumes", "volume", r => r.Tag is Models.VolumeItem { IsLocalDisk: true }),
                     (Services.Collectors.RecoveryCards.RecoveryCardTitle, "recovery-tool", r => r.Tag is Models.RecoveryToolItem { Key: "photorec" }),
                     (Services.Collectors.RecoveryCards.RecoveryCardTitle, "recovery-winfr", r => r.Tag is Models.RecoveryToolItem { Key: "winfr" }),
                     (Services.Collectors.RecoveryCards.RecycleBinCardTitle, "recycled", _ => true),
                     (Services.Collectors.RecoveryCards.ShadowCardTitle, "shadow-copy", _ => true)
                 })
        {
            _vm.NavigateTo("storage");
            await SettleAsync();
            var section = _vm.Profile?["storage"];
            var card = section?.Cards.FirstOrDefault(c => c.Title == cardTitle && c.HasTable);
            var row = card?.Table?.Rows.FirstOrDefault(r => pick(r)) ?? card?.Table?.Rows.FirstOrDefault();
            if (card is null || row is null) continue;
            _vm.OpenRow(new RowActivation(card, row));
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-{name}-blade.png"));
            _vm.CloseBlade();
            index++;
        }

        // The disk blade with every topic group open, and with every one collapsed, so both states get reviewed.
        foreach (var expanded in new[] { true, false })
        {
            _vm.NavigateTo("storage");
            await SettleAsync();
            var disks = _vm.Profile?["storage"]?.Cards.FirstOrDefault(c => c.Title == "Physical disks" && c.HasTable);
            var diskRow = disks?.Table?.Rows.FirstOrDefault();
            if (disks is null || diskRow is null) break;
            _vm.OpenRow(new RowActivation(disks, diskRow));
            await SettleAsync();
            foreach (var group in _vm.Blade?.Groups ?? Enumerable.Empty<BladeGroup>()) group.IsExpanded = expanded;
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-disk-blade-{(expanded ? "expanded" : "collapsed")}.png"));
            _vm.CloseBlade();
            index++;
        }

        // Live network scan (read-only): sweep the subnet and screenshot the results plus a host blade.
        _vm.NavigateTo("netscan");
        await SettleAsync();
        var scan = _vm.ScanNetworkAsync(true);
        await Task.Delay(1500);
        Save(Path.Combine(dir, $"{index:00}-netscan-scanning.png"));
        index++;
        await Task.WhenAny(scan, Task.Delay(TimeSpan.FromSeconds(90)));
        await SettleAsync();
        Save(Path.Combine(dir, $"{index:00}-netscan-results.png"));
        index++;
        if (_vm.Profile?["netscan"] is { } netscan)
        {
            var card = netscan.Cards.FirstOrDefault(c => c.Title == Services.Collectors.NetworkScanCollector.ResultsCardTitle);
            var row = card?.Table?.Rows.FirstOrDefault(r => r.Tag is Models.HostItem { IsThisDevice: false }) ?? card?.Table?.Rows.FirstOrDefault();
            if (card is not null && row is not null)
            {
                _vm.OpenRow(new RowActivation(card, row));
                await SettleAsync();
                Save(Path.Combine(dir, $"{index:00}-netscan-blade.png"));
                _vm.CloseBlade();
                index++;
            }
        }

        // Optional: exercise a real vendor download (DEVICEADVISOR_TEST_DOWNLOAD=<catalogue key>), then remove it again.
        var testKey = Environment.GetEnvironmentVariable("DEVICEADVISOR_TEST_DOWNLOAD");
        if (!string.IsNullOrEmpty(testKey))
        {
            var item = Services.ScannerService.Catalog().FirstOrDefault(i => i.Key == testKey);
            if (item is not null)
            {
                _vm.NavigateTo("scanners");
                await SettleAsync();
                _vm.OpenEntity("scanners", BladeFactory.EntityKey(item));
                await SettleAsync();
                var download = _vm.DownloadScannerAsync(item);
                await Task.Delay(1200);
                Save(Path.Combine(dir, $"{index:00}-scanner-downloading.png"));
                index++;
                await Task.WhenAny(download, Task.Delay(TimeSpan.FromSeconds(180)));
                await SettleAsync();
                Save(Path.Combine(dir, $"{index:00}-scanner-downloaded.png"));
                index++;
                _vm.CloseBlade();
                File.WriteAllText(Path.Combine(dir, "download-result.txt"), (download.IsCompleted ? "completed" : "timeout") + " | available=" + item.IsAvailable + " | " + item.ExecutablePath + " | " + item.SizeBytes + " bytes | version " + item.Version);
                Services.ScannerService.DeleteDownload(item);
            }
        }

        // Live Windows Update check (read-only) and the blade for the first result
        _vm.NavigateTo("updates");
        await SettleAsync();
        var check = _vm.CheckForUpdatesAsync();
        await Task.Delay(1500);
        Save(Path.Combine(dir, $"{index:00}-updates-checking.png"));
        index++;
        // Move to another page while the check runs: the activity panel keeps showing its progress.
        _vm.NavigateTo("software");
        await SettleAsync();
        Save(Path.Combine(dir, $"{index:00}-activity-panel-while-browsing.png"));
        index++;
        await Task.WhenAny(check, Task.Delay(TimeSpan.FromSeconds(150)));
        _vm.NavigateTo("updates");
        await SettleAsync();
        Save(Path.Combine(dir, $"{index:00}-updates-checked.png"));
        index++;
        if (_vm.UpdateState.Items.Count > 0 && _vm.Profile?["updates"] is { } updates)
        {
            var card = updates.Cards.FirstOrDefault(c => c.Title == Services.Collectors.UpdatesCollector.AvailableCardTitle);
            var row = card?.Table?.Rows.FirstOrDefault();
            if (card is not null && row is not null)
            {
                _vm.OpenRow(new RowActivation(card, row));
                await SettleAsync();
                Save(Path.Combine(dir, $"{index:00}-updates-blade.png"));
                _vm.CloseBlade();
                index++;
            }
        }

        _vm.NavigateTo("security");
        await SettleAsync();
        index = await CaptureThemeSwitchAsync(dir, index);

        Services.Log.Info("screenshots", $"Screenshots finished: {index} page(s) captured to {dir}");
        Close();
    }

    /// <summary>
    /// The Installer, in light and dark: each tab after the (read-only) inventory, the settings drawer, a catalog app
    /// blade, an installed package blade and the category picker. --screenshots runs with WinGet read-only and
    /// auto-update in a throw-away folder (App.UseInstallerTestMode), so nothing here can install anything.
    /// </summary>
    private async Task<int> CaptureInstallerAsync(string dir, int index)
    {
        _vm.NavigateTo(ViewModels.Apps.InstallerPageViewModel.PageKey);
        await SettleAsync();
        if (_vm.CurrentPage is not ViewModels.Apps.InstallerPageViewModel page) return index;
        await Task.WhenAny(page.CatalogReady, Task.Delay(TimeSpan.FromSeconds(60)));
        // Showing the page starts the inventory; wait for it (at most three minutes).
        for (var i = 0; i < 360 && (page.IsRunning || !page.HasInventory); i++) await Task.Delay(500);
        await SettleAsync();
        var original = Services.ThemeService.Current;
        foreach (var theme in new[] { Services.AppTheme.Light, Services.AppTheme.Dark })
        {
            Services.ThemeService.Apply(theme);
            var t = theme == Services.AppTheme.Dark ? "dark" : "light";
            await page.ShowAsync("featured");
            foreach (var tab in page.Tabs.ToList())
            {
                page.SelectTabCommand.Execute(tab);
                await SettleAsync();
                Save(Path.Combine(dir, $"{index:00}-app-install-{tab.Key}-{t}.png"));
                index++;
                // The action bar, summary and tab note sit below the table.
                if (ScrollPage(100000, clamp: true))
                {
                    await SettleAsync();
                    Save(Path.Combine(dir, $"{index:00}-app-install-{tab.Key}-bottom-{t}.png"));
                    index++;
                    ScrollPage(0);
                    await SettleAsync();
                }
            }
            page.SelectTabCommand.Execute(page.Tabs[0]);
            await page.ShowAsync("category", page.Store?.Categories.FirstOrDefault() ?? "");
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-install-category-{t}.png"));
            index++;
            // All and search are the views that add the Category column.
            await page.ShowAsync("all");
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-install-all-{t}.png"));
            index++;
            await page.SearchAsync("firefox");
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-install-search-{t}.png"));
            index++;
            await page.SearchAsync("");
            await page.ShowAsync("featured");
            await SettleAsync();

            page.IsSettingsOpen = true;
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-install-settings-{t}.png"));
            index++;
            page.IsSettingsOpen = false;
            await SettleAsync();

            var appRow = page.Tabs[0].Table.Items.FirstOrDefault(r => r.Tag is Models.CatalogApp { Id: "Mozilla.Firefox" })
                         ?? page.Tabs[0].Table.Items.FirstOrDefault(r => r.Tag is Models.CatalogApp { InWinget: true });
            if (appRow is not null)
            {
                page.OpenRowCommand.Execute(appRow);
                await SettleAsync();
                Save(Path.Combine(dir, $"{index:00}-app-install-app-blade-{t}.png"));
                index++;
                _vm.CloseBlade();
                await SettleAsync();
            }
            var installedTab = page.Tabs.First(x => x.Key == "installed");
            var pkgRow = installedTab.Table.Items.FirstOrDefault(r => r.Tag is Models.InstalledPackage { UpdateAvailable: true, FromWinget: true })
                         ?? installedTab.Table.Items.FirstOrDefault();
            if (pkgRow is not null)
            {
                page.SelectTabCommand.Execute(installedTab);
                page.OpenRowCommand.Execute(pkgRow);
                await SettleAsync();
                Save(Path.Combine(dir, $"{index:00}-app-install-package-blade-{t}.png"));
                index++;
                _vm.CloseBlade();
                await SettleAsync();
            }
            _vm.ShowBlade(BladeFactory.InstallerCategoryBlade(_vm, page));
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-install-categories-blade-{t}.png"));
            index++;
            _vm.CloseBlade();
            await SettleAsync();
        }
        Services.ThemeService.Apply(original);
        page.SelectTabCommand.Execute(page.Tabs[0]);
        await SettleAsync();
        return index;
    }

    /// <summary>
    /// Flips the theme on the open window, captures the page, then flips it back: shows the switch recolours in place
    /// (palette, the dark stock-control styles and the status brushes already on screen) without reopening anything.
    /// </summary>
    private async Task<int> CaptureThemeSwitchAsync(string dir, int index)
    {
        var start = Services.ThemeService.Current;
        var other = start == Services.AppTheme.Dark ? Services.AppTheme.Light : Services.AppTheme.Dark;
        Services.ThemeService.Apply(other);
        await SettleAsync();
        Save(Path.Combine(dir, $"{index:00}-theme-switched-to-{(other == Services.AppTheme.Dark ? "dark" : "light")}.png"));
        index++;
        Services.ThemeService.Apply(start);
        await SettleAsync();
        return index;
    }

    /// <summary>
    /// The Common cleaner grid sorted by Size, largest first (each group header stays above its rules), then filtered
    /// to the Recommended rules from the Safety column menu, then put back as it was. The menu itself lives in a popup,
    /// which is a window of its own and not in the main window picture, so it is rendered off-screen to its own PNG.
    /// </summary>
    private async Task<int> CaptureCleanerTableAsync(string dir, int index, ViewModels.Apps.DiskCleanerPageViewModel cleaner)
    {
        var common = cleaner.Tabs.FirstOrDefault();
        if (common is null) return index;
        cleaner.SelectTabCommand.Execute(common);
        await SettleAsync();

        var grid = FindSelectableTable(this, common.Table);
        if (grid is not null)
        {
            grid.SortBy(1, descending: true);
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-clean-common-sorted-size.png"));
            index++;

            grid.SetColumnFilter(3, new[] { "Recommended" });
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-clean-common-filtered.png"));
            index++;

            grid.SetColumnFilter(3, null);
            grid.ClearSort();
            await SettleAsync();
        }

        try
        {
            var menu = new Controls.ColumnMenu();
            menu.Show(new Controls.ColumnMenuRequest
            {
                Title = common.Table.Columns.ElementAtOrDefault(3) ?? "Safety",
                Column = 3,
                Values = common.Table.DistinctValues(3),
                Allowed = new HashSet<string> { "Recommended" }
            });
            // Page-coloured backdrop, so the card and its shadow read as they do over the page.
            var backdrop = new System.Windows.Controls.Border
            {
                Background = (Brush)FindResource("PageBrush"),
                Padding = new Thickness(12),
                Child = menu
            };
            SaveElement(backdrop, Path.Combine(dir, $"{index:00}-app-clean-column-menu.png"));
            index++;
        }
        catch
        {
        }
        return index;
    }

    private static Controls.SelectableTable? FindSelectableTable(DependencyObject root, SelectableTableData table)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Controls.SelectableTable grid && ReferenceEquals(grid.Table, table)) return grid;
            var found = FindSelectableTable(child, table);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>Lays out an element that is not in the window and writes it to PNG.</summary>
    private static void SaveElement(FrameworkElement element, string path)
    {
        element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        element.Arrange(new Rect(element.DesiredSize));
        element.UpdateLayout();
        var width = (int)Math.Ceiling(element.ActualWidth);
        var height = (int)Math.Ceiling(element.ActualHeight);
        if (width <= 0 || height <= 0) return;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        Services.Log.Info("screenshots", "Captured " + Path.GetFileName(path));
    }

    /// <summary>Quick Search: the page before an index, the build, results mid-typing, a result blade, the settings drawer.</summary>
    private async Task<int> CaptureQuickSearchAsync(string dir, int index)
    {
        _vm.NavigateTo("app-search");
        await SettleAsync();
        if (_vm.CurrentPage is not ViewModels.Apps.QuickSearchPageViewModel search) return index;
        // The drive list is read off the UI thread; wait for it (bounded) so the targets below exist.
        await Task.WhenAny(search.TargetsReady, Task.Delay(TimeSpan.FromSeconds(15)));
        await SettleAsync();

        Save(Path.Combine(dir, $"{index:00}-app-search-before-index.png"));
        index++;

        // One drive is enough to show the app working, and keeps the harness to a few minutes on a slow crawl.
        var system = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\";
        foreach (var target in search.Targets.ToList())
            target.IsChecked = string.Equals(target.Key, system, StringComparison.OrdinalIgnoreCase);
        await SettleAsync();

        var build = search.IndexAsync();
        await Task.Delay(1500);
        Save(Path.Combine(dir, $"{index:00}-app-search-indexing.png"));
        index++;
        await Task.WhenAny(build, Task.Delay(TimeSpan.FromMinutes(5)));
        await SettleAsync();
        Save(Path.Combine(dir, $"{index:00}-app-search-after-index.png"));
        index++;

        foreach (var (query, name) in new[] { ("rep", "typing"), ("ext:dll size:>2mb", "filters") })
        {
            search.SearchNow(query);
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-search-{name}.png"));
            index++;
        }

        var row = search.Tabs[0].Table.Rows.FirstOrDefault(r => r.IsItem);
        if (row is not null)
        {
            search.OpenRowCommand.Execute(row);
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-search-result-blade.png"));
            index++;
            _vm.CloseBlade();
            await SettleAsync();
        }

        _vm.ShowBlade(BladeFactory.SearchSyntax(_vm, search));
        await SettleAsync();
        Save(Path.Combine(dir, $"{index:00}-app-search-syntax-blade.png"));
        index++;
        _vm.CloseBlade();
        await SettleAsync();

        search.IsSettingsOpen = true;
        await SettleAsync();
        Save(Path.Combine(dir, $"{index:00}-app-search-settings.png"));
        index++;
        search.IsSettingsOpen = false;
        await SettleAsync();
        return index;
    }

    /// <summary>
    /// Duplicate Finder: the targets, a scan in flight, grouped results, a row blade with its preview, and the
    /// Restore Center. The scan runs over a seeded tree this method writes into the temp folder and removes again,
    /// so the screenshots are deterministic and no real file is ever read for them.
    /// </summary>
    private async Task<int> CaptureDuplicateFinderAsync(string dir, int index)
    {
        var seed = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-shots-dupes");
        try
        {
            SeedDuplicateTree(seed);
        }
        catch
        {
            return index;
        }

        _vm.NavigateTo("app-dupes");
        await SettleAsync();
        if (_vm.CurrentPage is not ViewModels.Apps.DuplicateFinderPageViewModel dupes)
        {
            TryDelete(seed);
            return index;
        }

        await Task.WhenAny(dupes.TargetsReady, Task.Delay(TimeSpan.FromSeconds(15)));
        foreach (var target in dupes.Targets.ToList()) target.IsChecked = false;
        dupes.AddSeedFolder(seed);
        await SettleAsync();
        Save(Path.Combine(dir, $"{index:00}-app-dupes-targets.png"));
        index++;

        var scan = dupes.ScanAsync();
        await Task.Delay(700);
        Save(Path.Combine(dir, $"{index:00}-app-dupes-scanning.png"));
        index++;
        await Task.WhenAny(scan, Task.Delay(TimeSpan.FromMinutes(2)));
        await SettleAsync();
        Save(Path.Combine(dir, $"{index:00}-app-dupes-results.png"));
        index++;

        // What the screenshot is showing, in words, so a review can check the picture against the data.
        try
        {
            var lines = new List<string>();
            foreach (var group in dupes.Outcome?.Groups ?? new List<Models.DupGroup>())
            {
                lines.Add($"GROUP {group.Key} · {group.Files.Count} row(s) · {group.DistinctCount} distinct · {group.LinkCount} link(s) · {group.SizeBytes} bytes each");
                foreach (var f in group.Files) lines.Add($"    {(f.IsSameFile ? "link " : "file ")}{f.Path} · {f.SizeBytes} · id={f.Identity}");
            }
            lines.Add("table rows: " + dupes.Tabs[0].Table.Rows.Count(r => r.IsItem) + " item(s), " + dupes.Tabs[0].Table.Rows.Count(r => r.IsGroup) + " header(s)");
            File.WriteAllLines(Path.Combine(dir, "app-dupes-outcome.txt"), lines);
        }
        catch
        {
        }

        var tools = dupes.Tabs[0].Tools.FirstOrDefault();
        if (tools is not null)
        {
            tools.Command.Execute(null);
            await SettleAsync();
            ScrollPage(420, clamp: true);
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-dupes-keep-one.png"));
            index++;
            ScrollPage(0);
            await SettleAsync();
        }

        var picture = dupes.Tabs[0].Table.Rows.FirstOrDefault(r => r.IsItem && r.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                      ?? dupes.Tabs[0].Table.Rows.FirstOrDefault(r => r.IsItem);
        if (picture is not null)
        {
            dupes.OpenRowCommand.Execute(picture);
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-dupes-row-blade.png"));
            index++;
            _vm.CloseBlade();
            await SettleAsync();
        }

        _vm.ShowBlade(BladeFactory.KeepRules(_vm, dupes));
        await SettleAsync();
        Save(Path.Combine(dir, $"{index:00}-app-dupes-keep-rules-blade.png"));
        index++;
        _vm.CloseBlade();
        await SettleAsync();

        dupes.IsSettingsOpen = true;
        await SettleAsync();
        Save(Path.Combine(dir, $"{index:00}-app-dupes-settings.png"));
        index++;
        dupes.IsSettingsOpen = false;
        await SettleAsync();

        _vm.ShowBlade(BladeFactory.RestoreCenter(_vm));
        await SettleAsync();
        Save(Path.Combine(dir, $"{index:00}-app-dupes-restore-center.png"));
        index++;
        _vm.CloseBlade();
        await SettleAsync();

        TryDelete(seed);
        return index;
    }

    /// <summary>
    /// Force Delete: the empty drop zone, a populated queue (an ordinary file, a file held open by a child process,
    /// and a hard-blocked system path), the queue after Analyze, an item blade showing its lockers, and the settings
    /// drawer. Everything is a temp file this method seeds and removes; the child process is killed afterwards.
    /// Nothing is ever actually force-deleted for the screenshots.
    /// </summary>
    private async Task<int> CaptureForceDeleteAsync(string dir, int index)
    {
        _vm.NavigateTo("app-unlock");
        await SettleAsync();
        if (_vm.CurrentPage is not ViewModels.Apps.ForceDeletePageViewModel fd) return index;

        Save(Path.Combine(dir, $"{index:00}-app-unlock-empty.png"));
        index++;

        var seed = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-shots-unlock-" + Guid.NewGuid().ToString("N")[..6]);
        System.Diagnostics.Process? holder = null;
        try
        {
            Directory.CreateDirectory(seed);
            var ordinary = Path.Combine(seed, "old report.tmp");
            var locked = Path.Combine(seed, "in use by another program.log");
            File.WriteAllText(ordinary, "an ordinary temporary file");
            File.WriteAllText(locked, "this file is held open by another process");

            // Hold the second file open exclusively from a child process, so Analyze finds a real locker.
            holder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -Command \"$f=[System.IO.File]::Open('" + locked.Replace("'", "''") + "','Open','ReadWrite','None'); Start-Sleep -Seconds 40; $f.Close()\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });

            // A hard-blocked path, to show a Blocked row.
            var blocked = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

            fd.AddPaths(new[] { ordinary, locked, blocked });
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-unlock-queue.png"));
            index++;

            // Wait for the child to take the handle, then Analyze.
            for (var i = 0; i < 30 && !Services.Apps.ForceDeleteService.IsLocked(locked); i++) await Task.Delay(200);
            var analyze = fd.AnalyzeAsync();
            await Task.Delay(600);
            await Task.WhenAny(analyze, Task.Delay(TimeSpan.FromSeconds(30)));
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-unlock-analyzed.png"));
            index++;

            // An item blade showing the lockers and the escalation plan.
            var lockedRow = fd.Tabs[0].Table.Rows.FirstOrDefault(r => r.Tag is Models.ForceDeleteItem it && it.Locks.Count > 0)
                            ?? fd.Tabs[0].Table.Rows.FirstOrDefault(r => r.IsItem);
            if (lockedRow is not null)
            {
                fd.OpenRowCommand.Execute(lockedRow);
                await SettleAsync();
                Save(Path.Combine(dir, $"{index:00}-app-unlock-item-blade.png"));
                index++;
                _vm.CloseBlade();
                await SettleAsync();
            }

            fd.IsSettingsOpen = true;
            await SettleAsync();
            Save(Path.Combine(dir, $"{index:00}-app-unlock-settings.png"));
            index++;
            fd.IsSettingsOpen = false;
            await SettleAsync();
        }
        catch
        {
        }
        finally
        {
            try { if (holder is { HasExited: false }) holder.Kill(true); } catch { }
            TryDelete(seed);
        }
        return index;
    }

    /// <summary>Writes a small tree of known duplicates — three copies of a picture, two of a document, one unique.</summary>
    private static void SeedDuplicateTree(string root)
    {
        TryDelete(root);
        Directory.CreateDirectory(Path.Combine(root, "Camera"));
        Directory.CreateDirectory(Path.Combine(root, "Backup", "Camera"));
        Directory.CreateDirectory(Path.Combine(root, "Empty"));

        var png = MakeSamplePng();
        File.WriteAllBytes(Path.Combine(root, "Camera", "Sunset over the bay.png"), png);
        File.WriteAllBytes(Path.Combine(root, "Backup", "Camera", "Sunset over the bay.png"), png);
        File.WriteAllBytes(Path.Combine(root, "Backup", "Sunset over the bay (copy).png"), png);

        var notes = string.Join(Environment.NewLine, Enumerable.Range(1, 60).Select(i => $"Line {i}: a seeded sample document used only for the screenshot harness."));
        File.WriteAllText(Path.Combine(root, "Meeting notes.txt"), notes);
        File.WriteAllText(Path.Combine(root, "Backup", "Meeting notes.txt"), notes);
        File.WriteAllText(Path.Combine(root, "Camera", "Shot list.txt"), notes + Environment.NewLine + "unique tail");
    }

    private static byte[] MakeSamplePng()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x0F, 0x3C, 0x68), Color.FromRgb(0xE8, 0x8E, 0x3A), 70), null, new Rect(0, 0, 640, 360));
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(0xEE, 0xFF, 0xE8, 0xC0)), null, new Point(470, 235), 52, 52);
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x66, 0x00, 0x18, 0x30)), null, new Rect(0, 280, 640, 80));
        }
        var bitmap = new RenderTargetBitmap(640, 360, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Scrolls the page area (the widest ScrollViewer in the tree, which is the one wrapping the current page's
    /// cards) so a screenshot can show what is below the fold. Returns false when there is nothing left to scroll.
    /// </summary>
    private bool ScrollPage(double offset, bool clamp = false)
    {
        var viewers = new List<System.Windows.Controls.ScrollViewer>();
        Collect(this, viewers);
        var page = viewers.OrderByDescending(v => v.ActualWidth).FirstOrDefault();
        if (page is null || page.ScrollableHeight <= 0) return false;
        // Without clamping, a target past the bottom means "there is no such page" and the caller stops.
        if (!clamp && offset > page.ScrollableHeight + 1) return false;
        page.ScrollToVerticalOffset(clamp ? Math.Min(offset, page.ScrollableHeight) : offset);
        page.UpdateLayout();
        return true;

        static void Collect(DependencyObject root, List<System.Windows.Controls.ScrollViewer> found)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is System.Windows.Controls.ScrollViewer sv) found.Add(sv);
                Collect(child, found);
            }
        }
    }


    private async Task SettleAsync()
    {
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Task.Delay(400);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
    }

    private void Save(string path)
    {
        if (Content is not Visual visual) return;
        var width = (int)Math.Ceiling(ActualWidth);
        var height = (int)Math.Ceiling(ActualHeight);
        if (width <= 0 || height <= 0) return;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        // The root grid has no background of its own (the window paints the page colour behind it), so lay that
        // down first; otherwise the page shows as transparent, which reads as white in both themes.
        var backdrop = new DrawingVisual();
        using (var dc = backdrop.RenderOpen()) dc.DrawRectangle(Background, null, new Rect(0, 0, width, height));
        bitmap.Render(backdrop);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        Services.Log.Info("screenshots", "Captured " + Path.GetFileName(path));
    }
}
