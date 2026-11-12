using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace DeviceAdvisor.Controls;

/// <summary>What a grid hands its column menu when the chevron on a header is clicked.</summary>
public sealed class ColumnMenuRequest
{
    public string Title { get; init; } = "";

    /// <summary>The column in the grid data (not the grid column: the selectable table has a checkbox column first).</summary>
    public int Column { get; init; }

    /// <summary>How the grid is sorted by this column right now; null when it is not.</summary>
    public ListSortDirection? Sort { get; init; }

    /// <summary>The distinct cells of the column, already in ascending order; "" stands for blank cells.</summary>
    public IReadOnlyList<string> Values { get; init; } = Array.Empty<string>();

    /// <summary>The values the column filter lets through; null when the column is not filtered.</summary>
    public IReadOnlySet<string>? Allowed { get; init; }

    /// <summary>Sort ascending, descending, or (null) back to the original order.</summary>
    public Action<ListSortDirection?> OnSort { get; init; } = _ => { };

    /// <summary>Filter to these values, or (null) clear the filter on this column.</summary>
    public Action<IReadOnlySet<string>?> OnFilter { get; init; } = _ => { };
}

/// <summary>One value in the filter list of the column menu.</summary>
public sealed class ColumnMenuValue : INotifyPropertyChanged
{
    private bool _isChecked;

    public ColumnMenuValue(string value, bool isChecked)
    {
        Value = value;
        _isChecked = isChecked;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Value { get; }
    public string Display => Value.Length == 0 ? "(Blanks)" : Value;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            Notify();
        }
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// The Excel-style drop-down behind every column header: sort A to Z, Z to A or back to the original order, and a
/// filter by value with a search box, a (Select all) box and one checkbox per distinct value. Hosted in a popup by
/// <see cref="ColumnMenuHost"/>; the grid supplies the values and acts on the callbacks.
/// </summary>
public partial class ColumnMenu : UserControl
{
    /// <summary>More distinct values than this are searchable but not all listed (a 10,000-row path column).</summary>
    public const int ListCap = 2000;

    /// <summary>Room around the card for its shadow; the host offsets the popup by it so the card lines up with the header.</summary>
    public const double ShadowMargin = 12;

    /// <summary>False on columns that get no menu (the checkbox column). Set on the DataGridColumn.</summary>
    public static readonly DependencyProperty HasMenuProperty = DependencyProperty.RegisterAttached(
        "HasMenu", typeof(bool), typeof(ColumnMenu), new PropertyMetadata(true));

    /// <summary>True while a value filter is active on the column; the header shows a filter glyph.</summary>
    public static readonly DependencyProperty IsFilteredProperty = DependencyProperty.RegisterAttached(
        "IsFiltered", typeof(bool), typeof(ColumnMenu), new PropertyMetadata(false));

    public static bool GetHasMenu(DependencyObject d) => (bool)d.GetValue(HasMenuProperty);
    public static void SetHasMenu(DependencyObject d, bool value) => d.SetValue(HasMenuProperty, value);
    public static bool GetIsFiltered(DependencyObject d) => (bool)d.GetValue(IsFilteredProperty);
    public static void SetIsFiltered(DependencyObject d, bool value) => d.SetValue(IsFilteredProperty, value);

    private ColumnMenuRequest? _request;
    private List<ColumnMenuValue> _all = new();
    private List<ColumnMenuValue> _matches = new();

    public ColumnMenu()
    {
        InitializeComponent();
    }

    /// <summary>Raised when the menu is done (a sort, Apply, Clear filter, Escape); the owning grid closes its popup.</summary>
    public event EventHandler? RequestClose;

    /// <summary>Fills the menu for one column.</summary>
    public void Show(ColumnMenuRequest request)
    {
        _request = request;
        SetAccessibleName(request.Title);
        MarkActive(SortAscendingButton, request.Sort == ListSortDirection.Ascending);
        MarkActive(SortDescendingButton, request.Sort == ListSortDirection.Descending);

        _all = request.Values.Select(v => new ColumnMenuValue(v, request.Allowed is null || request.Allowed.Contains(v))).ToList();
        SearchValues.Text = "";
        Narrow();
    }

    /// <summary>Puts the caret in the search box, so typing narrows the list and Escape reaches the menu.</summary>
    public void FocusSearch() =>
        Dispatcher.BeginInvoke(new Action(() =>
        {
            SearchValues.Focus();
            Keyboard.Focus(SearchValues);
        }), System.Windows.Threading.DispatcherPriority.Input);

    private void SetAccessibleName(string title) =>
        System.Windows.Automation.AutomationProperties.SetName(this, title.Length > 0 ? title + " column menu" : "Column menu");

    private void MarkActive(Button button, bool active)
    {
        // A resource reference, not the brush itself, so the item follows a theme switch.
        button.SetResourceReference(ForegroundProperty, active ? "AccentDarkBrush" : "InkBrush");
        button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    /// <summary>The values the search box leaves; the list shows the first <see cref="ListCap"/> of them.</summary>
    private void Narrow()
    {
        var term = SearchValues.Text.Trim();
        _matches = term.Length == 0
            ? _all
            : _all.Where(v => v.Display.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        ValueList.ItemsSource = _matches.Count > ListCap ? _matches.Take(ListCap).ToList() : _matches;

        if (_matches.Count > ListCap)
        {
            ListNote.Text = $"Showing the first {ListCap:N0} of {_matches.Count:N0} values. Search to find the rest.";
            ListNote.Visibility = Visibility.Visible;
        }
        else if (_matches.Count == 0)
        {
            ListNote.Text = _all.Count == 0 ? "This column has no values." : "No values match the search.";
            ListNote.Visibility = Visibility.Visible;
        }
        else
        {
            ListNote.Visibility = Visibility.Collapsed;
        }
        UpdateSelectAll();
    }

    /// <summary>(Select all) speaks for the values the search leaves; Apply needs at least one value to let through.</summary>
    private void UpdateSelectAll()
    {
        var ticked = _matches.Count(v => v.IsChecked);
        SelectAllBox.IsChecked = _matches.Count == 0 || ticked == 0 ? false : ticked == _matches.Count ? true : null;
        SelectAllBox.IsEnabled = _matches.Count > 0;
        ApplyButton.IsEnabled = Allowed().Count > 0;
    }

    /// <summary>
    /// What Apply lets through. While a search is typed that is the ticked values among the matches (as in Excel: type,
    /// then Apply, shows just what was found); otherwise every ticked value.
    /// </summary>
    private HashSet<string> Allowed()
    {
        var source = SearchValues.Text.Trim().Length > 0 ? _matches : _all;
        return source.Where(v => v.IsChecked).Select(v => v.Value).ToHashSet(StringComparer.Ordinal);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => Narrow();

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        var target = SelectAllBox.IsChecked == true;
        foreach (var v in _matches) v.IsChecked = target;
        UpdateSelectAll();
    }

    private void OnValueClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is CheckBox) UpdateSelectAll();
    }

    private void OnSortAscending(object sender, RoutedEventArgs e) => Sort(ListSortDirection.Ascending);
    private void OnSortDescending(object sender, RoutedEventArgs e) => Sort(ListSortDirection.Descending);
    private void OnClearSort(object sender, RoutedEventArgs e) => Sort(null);

    private void Sort(ListSortDirection? direction)
    {
        var request = _request;
        Close();
        request?.OnSort(direction);
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        var request = _request;
        var allowed = Allowed();
        if (request is null || allowed.Count == 0) return;
        Close();
        // Everything ticked is no filter at all.
        request.OnFilter(allowed.Count >= _all.Count ? null : allowed);
    }

    private void OnClearFilter(object sender, RoutedEventArgs e)
    {
        var request = _request;
        Close();
        request?.OnFilter(null);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Enter && e.OriginalSource is TextBox && ApplyButton.IsEnabled)
        {
            // Enter in the search box applies, as in Excel; on a button it presses that button.
            e.Handled = true;
            OnApply(this, e);
        }
    }

    private void Close() => RequestClose?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// The popup a grid keeps for its column menus. The menu button on a header acts as a toggle: a click that arrives
/// just after the popup closed itself (the same click, seen by the button underneath) does not reopen it. When the
/// menu closes, keyboard focus goes back to the grid it was opened from.
/// </summary>
internal sealed class ColumnMenuHost
{
    /// <summary>The Tag the header template puts on its menu button, so the grid can tell it from other clicks.</summary>
    public const string ButtonTag = "column-menu";

    private readonly Popup _popup;
    private readonly ColumnMenu _menu = new();
    private DataGridColumnHeader? _owner;
    private DataGrid? _grid;
    private DateTime _closedAt = DateTime.MinValue;

    public ColumnMenuHost()
    {
        _popup = new Popup
        {
            Child = _menu,
            StaysOpen = false,
            AllowsTransparency = true,
            Placement = PlacementMode.Bottom,
            PopupAnimation = PopupAnimation.None,
            HorizontalOffset = -ColumnMenu.ShadowMargin,
            VerticalOffset = 2 - ColumnMenu.ShadowMargin
        };
        _popup.Closed += (_, _) =>
        {
            _closedAt = DateTime.UtcNow;
            RestoreFocus();
        };
        _menu.RequestClose += (_, _) => _popup.IsOpen = false;
    }

    /// <summary>Alt+Down, the Excel key for a column drop-down.</summary>
    public static bool IsOpenKey(KeyEventArgs e) =>
        (e.Key == Key.System ? e.SystemKey : e.Key) == Key.Down && (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

    /// <summary>The header whose menu button raised this click; null for every other click (checkboxes, cells).</summary>
    public static DataGridColumnHeader? HeaderFromClick(RoutedEventArgs e)
    {
        if (e.OriginalSource is not Button { Tag: ButtonTag } button) return null;
        return Ancestor<DataGridColumnHeader>(button);
    }

    /// <summary>The header a grid is showing for a column (null before the grid has been laid out).</summary>
    public static DataGridColumnHeader? HeaderOf(DependencyObject root, DataGridColumn column)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is DataGridColumnHeader header && ReferenceEquals(header.Column, column)) return header;
            var found = HeaderOf(child, column);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>Opens the menu under a header, or leaves it closed when this click is the one that just closed it.</summary>
    public void Toggle(DataGridColumnHeader header, Func<ColumnMenuRequest?> build)
    {
        if (_popup.IsOpen)
        {
            var same = ReferenceEquals(header, _owner);
            _popup.IsOpen = false;
            if (same) return;
        }
        else if (ReferenceEquals(header, _owner) && (DateTime.UtcNow - _closedAt).TotalMilliseconds < 250)
        {
            return;
        }

        var request = build();
        if (request is null) return;
        _owner = header;
        _grid = Ancestor<DataGrid>(header);
        _menu.Show(request);
        _popup.PlacementTarget = header;
        _popup.IsOpen = true;
        _menu.FocusSearch();
    }

    public void Close() => _popup.IsOpen = false;

    /// <summary>
    /// Gives the keyboard back to the grid, so Space and the arrow keys work straight away, unless it has already been
    /// put somewhere else outside the menu.
    /// </summary>
    private void RestoreFocus()
    {
        var grid = _grid;
        if (grid is null || !grid.IsVisible) return;
        // Decided after the click that closed the menu has landed: if it put the keyboard into a text box underneath,
        // that box keeps it.
        grid.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!grid.IsVisible) return;
            var focused = Keyboard.FocusedElement as DependencyObject;
            if (focused is not null && focused is not Window && Ancestor<ColumnMenu>(focused) is null) return;
            Keyboard.Focus(grid);
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    private static T? Ancestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null and not T)
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }
}
