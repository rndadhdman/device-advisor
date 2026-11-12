using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using DeviceAdvisor.Controls;
using DeviceAdvisor.Services.Apps;

namespace DeviceAdvisor.Services;

public enum AppTheme
{
    Light,
    Dark
}

/// <summary>
/// Light and dark mode. Every brush in the UI is a DynamicResource onto the palette dictionary App.xaml merges first
/// (Styles/Light.xaml or Styles/Dark.xaml), so switching replaces that one dictionary and the open window recolours in
/// place: the scan, an open blade and table selections all stay. The status colours handed out by
/// <see cref="StatusToBrushConverter"/> are repainted alongside, and each window's title bar follows through DWM.
/// The choice is kept in apps.json under "ui"; <c>--theme light|dark</c> on the command line overrides it for one run.
/// </summary>
public static class ThemeService
{
    private const string SettingsKey = "ui";
    private static readonly Uri LightSource = new("pack://application:,,,/Styles/Light.xaml", UriKind.Absolute);
    private static readonly Uri DarkSource = new("pack://application:,,,/Styles/Dark.xaml", UriKind.Absolute);
    private static ResourceDictionary? _light;
    private static ResourceDictionary? _dark;

    public static AppTheme Current { get; private set; } = AppTheme.Light;

    /// <summary>Raised on the UI thread after a switch.</summary>
    public static event Action? Changed;

    /// <summary>Applies the starting theme: <c>--theme</c> when given, otherwise the saved choice, otherwise light.</summary>
    public static void Initialize(string[] args)
    {
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler(OnContextMenuOpened));
        var theme = Parse(AppSettingsStore.GetString(SettingsKey, "theme", "light")) ?? AppTheme.Light;
        var i = Array.FindIndex(args, a => a.Equals("--theme", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < args.Length)
        {
            if (Parse(args[i + 1]) is { } forced) theme = forced;
            else Log.Warn("ui", "--theme expects light or dark, not '" + args[i + 1] + "'");
        }
        Apply(theme);
    }

    /// <summary>The top-bar switch: flips the theme and saves the choice.</summary>
    public static void Toggle()
    {
        var next = Current == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark;
        Apply(next);
        AppSettingsStore.Set(SettingsKey, "theme", next == AppTheme.Dark ? "dark" : "light");
        AppSettingsStore.Save();
    }

    /// <summary>Puts one palette in place without saving it (startup, the self-test).</summary>
    public static void Apply(AppTheme theme)
    {
        var app = Application.Current;
        if (app is null) return;
        var merged = app.Resources.MergedDictionaries;
        // App.xaml merges Light.xaml first; keep hold of that instance so switching back reuses it.
        _light ??= merged.FirstOrDefault(d => IsPaletteSource(d, "Light.xaml"));
        var palette = theme == AppTheme.Dark
            ? _dark ??= new ResourceDictionary { Source = DarkSource }
            : _light ??= new ResourceDictionary { Source = LightSource };

        var current = merged.FirstOrDefault(IsPalette);
        if (current is null) merged.Insert(0, palette);
        else if (!ReferenceEquals(current, palette)) merged[merged.IndexOf(current)] = palette;
        // A second palette later in the list would win over the first; there should never be one, but drop it if so.
        for (var i = merged.Count - 1; i >= 0; i--)
            if (!ReferenceEquals(merged[i], palette) && IsPalette(merged[i])) merged.RemoveAt(i);

        var changed = Current != theme;
        Current = theme;
        StatusToBrushConverter.Recolour();
        foreach (Window window in app.Windows)
        {
            StatusToBrushConverter.RefreshBindings(window);
            ApplyTitleBar(window);
        }
        if (changed)
        {
            Log.Info("ui", "Theme: " + (theme == AppTheme.Dark ? "dark" : "light"));
            Changed?.Invoke();
        }
    }

    private static bool IsPalette(ResourceDictionary d) =>
        ReferenceEquals(d, _light) || ReferenceEquals(d, _dark) || IsPaletteSource(d, "Light.xaml") || IsPaletteSource(d, "Dark.xaml");

    private static bool IsPaletteSource(ResourceDictionary d, string file) =>
        d.Source?.OriginalString.EndsWith("Styles/" + file, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Call from a window's constructor: its title bar takes the current theme as soon as it has a handle.</summary>
    public static void Track(Window window) => window.SourceInitialized += (_, _) => ApplyTitleBar(window);

    /// <summary>
    /// The text boxes' Cut / Copy / Paste menu is a private ContextMenu subclass that WPF builds on each right-click, and
    /// implicit styles only match the exact type, so Dark.xaml's menu styles never reach it. In dark mode they are put
    /// on here as it opens; light mode keeps the Windows menu. Menus that carry a style of their own are left alone.
    /// </summary>
    private static void OnContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (Current != AppTheme.Dark || sender is not ContextMenu menu || menu.ReadLocalValue(FrameworkElement.StyleProperty) != DependencyProperty.UnsetValue) return;
        if (Application.Current?.TryFindResource("DarkContextMenu") is not Style menuStyle) return;
        menu.Style = menuStyle;
        var itemStyle = Application.Current.TryFindResource("DarkMenuItem") as Style;
        var separatorStyle = Application.Current.TryFindResource("DarkMenuSeparator") as Style;
        foreach (var item in menu.Items)
        {
            if (item is MenuItem { HasItems: false } menuItem && itemStyle is not null && menuItem.ReadLocalValue(FrameworkElement.StyleProperty) == DependencyProperty.UnsetValue)
                menuItem.Style = itemStyle;
            else if (item is Separator separator && separatorStyle is not null && separator.ReadLocalValue(FrameworkElement.StyleProperty) == DependencyProperty.UnsetValue)
                separator.Style = separatorStyle;
        }
    }

    // DWMWA_USE_IMMERSIVE_DARK_MODE: 20 from Windows 10 20H1, 19 on the builds before it. Older systems ignore both.
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmUseImmersiveDarkModeBefore20H1 = 19;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010, SwpFrameChanged = 0x0020;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    private static void ApplyTitleBar(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var dark = Current == AppTheme.Dark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkMode, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkModeBefore20H1, ref dark, sizeof(int));
            // A window already on screen repaints its frame only when asked to.
            if (window.IsVisible)
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
        catch (Exception ex)
        {
            Log.Debug("ui", "Title bar colour not applied: " + ex.Message);
        }
    }

    private static AppTheme? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "dark" => AppTheme.Dark,
        "light" => AppTheme.Light,
        _ => null
    };
}
