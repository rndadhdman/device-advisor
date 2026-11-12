using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Controls;

/// <summary>True (collapsed) draws the chevron pointing down, false (expanded) points up.</summary>
public sealed class CollapsedToChevronConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? "" : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// Maps a group's colour band index to a stripe brush. Six muted colours cycle, so neighbouring duplicate groups
/// read as separate blocks without the table turning into a rainbow.
/// </summary>
public sealed class BandToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush[] Bands = Build();

    private static SolidColorBrush[] Build()
    {
        var hexes = new[] { "#0078D4", "#8764B8", "#038387", "#CA5010", "#498205", "#C239B3" };
        var brushes = new SolidColorBrush[hexes.Length];
        for (var i = 0; i < hexes.Length; i++)
        {
            brushes[i] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hexes[i]));
            brushes[i].Freeze();
        }
        return brushes;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var band = value is int i ? i : -1;
        return band < 0 ? Brushes.Transparent : Bands[band % Bands.Length];
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// Maps a RowStatus to a brush. Parameter: "fill" (dot colour, default), "text" (readable text colour) or "soft" (badge background).
/// The brushes are the active palette's own (GoodBrush, GoodTextBrush, GoodSoftBrush and so on), frozen like every palette brush.
/// A converter result does not follow a DynamicResource swap by itself, so on a theme switch <see cref="Recolour"/> drops the
/// cache and <see cref="RefreshBindings"/> re-runs just the bindings that use this converter.
/// </summary>
public sealed class StatusToBrushConverter : IValueConverter
{
    private static readonly Dictionary<string, Brush> Cache = new();

    // Every property a status binding targets: Ellipse.Fill, TextBlock / TextBox Foreground, Border.Background.
    private static readonly DependencyProperty[] BrushProperties =
        new[] { Shape.FillProperty, TextElement.ForegroundProperty, Border.BackgroundProperty, Panel.BackgroundProperty, Control.BackgroundProperty }
            .Distinct().ToArray();

    private static Brush Brush(string key)
    {
        if (!Cache.TryGetValue(key, out var b))
        {
            b = Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
            Cache[key] = b;
        }
        return b;
    }

    /// <summary>Forgets the brushes of the previous palette; the next conversion reads the one now in the application resources.</summary>
    public static void Recolour() => Cache.Clear();

    /// <summary>Re-runs every status binding under <paramref name="root"/> (visual tree), so what is on screen takes the new palette.</summary>
    public static void RefreshBindings(DependencyObject root)
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var d = pending.Pop();
            foreach (var dp in BrushProperties)
                if (BindingOperations.GetBindingExpression(d, dp) is { ParentBinding.Converter: StatusToBrushConverter } binding)
                    binding.UpdateTarget();
            if (d is not Visual && d is not System.Windows.Media.Media3D.Visual3D) continue;
            for (var i = VisualTreeHelper.GetChildrenCount(d) - 1; i >= 0; i--) pending.Push(VisualTreeHelper.GetChild(d, i));
        }
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var status = value is RowStatus s ? s : RowStatus.None;
        var mode = parameter as string ?? "fill";
        return (status, mode) switch
        {
            (RowStatus.Good, "text") => Brush("GoodTextBrush"),
            (RowStatus.Good, "soft") => Brush("GoodSoftBrush"),
            (RowStatus.Good, _) => Brush("GoodBrush"),
            (RowStatus.Warning, "text") => Brush("WarningTextBrush"),
            (RowStatus.Warning, "soft") => Brush("WarningSoftBrush"),
            (RowStatus.Warning, _) => Brush("WarningBrush"),
            (RowStatus.Critical, "text") => Brush("CriticalTextBrush"),
            (RowStatus.Critical, "soft") => Brush("CriticalSoftBrush"),
            (RowStatus.Critical, _) => Brush("CriticalBrush"),
            (RowStatus.Info, "text") => Brush("InfoTextBrush"),
            (RowStatus.Info, "soft") => Brush("InfoSoftBrush"),
            (RowStatus.Info, _) => Brush("InfoBrush"),
            (_, "text") => Brush("InkBrush"),
            (_, "soft") => Brush("HoverBrush"),
            _ => Brush("FaintBrush")
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class StatusToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is RowStatus s && s != RowStatus.None ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var b = value is bool v && v;
        if (Invert) b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var present = value is not null && !(value is string s && s.Length == 0);
        if (Invert) present = !present;
        return present ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
