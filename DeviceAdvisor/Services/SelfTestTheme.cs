using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using DeviceAdvisor.Controls;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

public static partial class SelfTest
{
    // ------------------------------------------------------------------ theme
    /// <summary>
    /// Light and dark mode. A brush key missing from one palette renders as nothing in that theme with no error, so
    /// both must define the same keys; each palette must keep text readable on its own surfaces; and a switch must
    /// reach the application resources and the shared status brushes, then put back the theme the run started with.
    /// </summary>
    private static void ThemeChecks()
    {
        const string area = "Theme";
        try
        {
            var light = new ResourceDictionary { Source = new Uri("pack://application:,,,/Styles/Light.xaml", UriKind.Absolute) };
            var dark = new ResourceDictionary { Source = new Uri("pack://application:,,,/Styles/Dark.xaml", UriKind.Absolute) };
            var lightKeys = BrushKeys(light);
            var darkKeys = BrushKeys(dark);
            var notInDark = lightKeys.Except(darkKeys).OrderBy(k => k).ToList();
            var notInLight = darkKeys.Except(lightKeys).OrderBy(k => k).ToList();
            if (notInDark.Count + notInLight.Count == 0) Pass(area + ": palettes", $"{lightKeys.Count} brushes, the same keys in light and dark");
            else Fail(area + ": palettes", $"missing from dark: {Join(notInDark)}; missing from light: {Join(notInLight)}");

            ContrastChecks(area + ": light contrast", light);
            ContrastChecks(area + ": dark contrast", dark);

            // A status binding like the ones on screen: it must take the new palette when the switch refreshes it.
            var start = ThemeService.Current;
            var probe = new TextBlock();
            probe.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = RowStatus.Good, Converter = new StatusToBrushConverter(), ConverterParameter = "text" });
            ThemeService.Apply(AppTheme.Dark);
            StatusToBrushConverter.RefreshBindings(probe);
            var darkOk = Same(Application.Current.TryFindResource("PageBrush"), dark["PageBrush"]) && Same(probe.Foreground, dark["GoodTextBrush"]);
            ThemeService.Apply(AppTheme.Light);
            StatusToBrushConverter.RefreshBindings(probe);
            var lightOk = Same(Application.Current.TryFindResource("PageBrush"), light["PageBrush"]) && Same(probe.Foreground, light["GoodTextBrush"]);
            ThemeService.Apply(start);
            if (darkOk && lightOk && ThemeService.Current == start)
                Pass(area + ": switch", "dark and back to light recolour the page and re-run the status bindings already on screen");
            else
                Fail(area + ": switch", $"dark applied: {darkOk}, light applied: {lightOk}, theme restored: {ThemeService.Current == start}");
        }
        catch (Exception ex)
        {
            Fail(area, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static HashSet<string> BrushKeys(ResourceDictionary d) =>
        d.Keys.OfType<string>().Where(k => d[k] is SolidColorBrush).ToHashSet(StringComparer.Ordinal);

    private static string Join(List<string> keys) => keys.Count == 0 ? "none" : string.Join(", ", keys);

    private static bool Same(object? a, object? b) => a is SolidColorBrush x && b is SolidColorBrush y && x.Color == y.Color;

    /// <summary>WCAG contrast floors: body text 7:1, secondary and status text 4.5:1, hints 3:1.</summary>
    private static void ContrastChecks(string area, ResourceDictionary d)
    {
        var pairs = new (string fg, string bg, double min)[]
        {
            ("InkBrush", "CardBrush", 7), ("MutedBrush", "CardBrush", 4.5), ("FaintBrush", "CardBrush", 3),
            ("AccentBrush", "CardBrush", 4.5), ("GoodTextBrush", "GoodSoftBrush", 4.5), ("WarningTextBrush", "WarningSoftBrush", 4.5),
            ("CriticalTextBrush", "CriticalSoftBrush", 4.5), ("InfoTextBrush", "InfoSoftBrush", 4.5), ("AccentDarkBrush", "AccentLightBrush", 4.5)
        };
        var failures = new List<string>();
        foreach (var (fg, bg, min) in pairs)
        {
            var ratio = Contrast(((SolidColorBrush)d[fg]).Color, ((SolidColorBrush)d[bg]).Color);
            if (ratio < min) failures.Add($"{fg} on {bg} {ratio:0.00} (needs {min})");
        }
        var onFill = Contrast(Colors.White, ((SolidColorBrush)d["AccentFillBrush"]).Color);
        if (onFill < 4.5) failures.Add($"white on AccentFillBrush {onFill:0.00} (needs 4.5)");
        if (failures.Count == 0) Pass(area, $"{pairs.Length + 1} text pairs meet their floors");
        else Fail(area, string.Join("; ", failures));
    }

    private static double Contrast(Color a, Color b)
    {
        static double Channel(byte c)
        {
            var s = c / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }
}
