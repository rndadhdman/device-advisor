using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using DeviceAdvisor.Models;
using DeviceAdvisor.ViewModels;

namespace DeviceAdvisor.Controls;

/// <summary>
/// The read-only grid behind every card table: value-aware sorting on a header click, an Excel-style menu on every
/// column header (sort, filter by value; Alt+Down opens it from the keyboard), the page filter box, and activation of a row into its blade.
/// </summary>
public partial class TableView : UserControl
{
    public static readonly DependencyProperty TableProperty = DependencyProperty.Register(
        nameof(Table), typeof(InfoTable), typeof(TableView), new PropertyMetadata(null, (d, _) => ((TableView)d).Rebuild()));

    public static readonly DependencyProperty FilterProperty = DependencyProperty.Register(
        nameof(Filter), typeof(string), typeof(TableView), new PropertyMetadata("", (d, _) => ((TableView)d).ApplyFilter()));

    /// <summary>Command invoked with a RowActivation when a row is double-clicked (or clicked, for ActivateOnSelect tables).</summary>
    public static readonly DependencyProperty ActivateCommandProperty = DependencyProperty.Register(
        nameof(ActivateCommand), typeof(ICommand), typeof(TableView), new PropertyMetadata(null));

    /// <summary>The card that owns this table; passed along with the activated row.</summary>
    public static readonly DependencyProperty ContextProperty = DependencyProperty.Register(
        nameof(Context), typeof(object), typeof(TableView), new PropertyMetadata(null));

    /// <summary>Per-column value filters (column to the cells allowed through), folded into the view filter.</summary>
    private readonly Dictionary<int, HashSet<string>> _columnFilters = new();
    private List<TableRow> _rows = new();
    private Dictionary<TableRow, int> _order = new();
    private ListCollectionView? _view;
    private ColumnMenuHost? _menu;
    private int _sortColumn = -1;
    private ListSortDirection _sortDirection = ListSortDirection.Ascending;

    public TableView()
    {
        InitializeComponent();
        // The menu button lives in the header template (Theme.xaml has no code-behind), so its Click is caught here.
        Grid.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnGridButtonClick));
    }

    public InfoTable? Table
    {
        get => (InfoTable?)GetValue(TableProperty);
        set => SetValue(TableProperty, value);
    }

    public string Filter
    {
        get => (string)GetValue(FilterProperty);
        set => SetValue(FilterProperty, value);
    }

    public ICommand? ActivateCommand
    {
        get => (ICommand?)GetValue(ActivateCommandProperty);
        set => SetValue(ActivateCommandProperty, value);
    }

    public object? Context
    {
        get => GetValue(ContextProperty);
        set => SetValue(ContextProperty, value);
    }

    private void Rebuild()
    {
        _menu?.Close();
        Grid.Columns.Clear();
        _sortColumn = -1;
        _columnFilters.Clear();
        var table = Table;
        if (table is null)
        {
            _view = null;
            Grid.ItemsSource = null;
            return;
        }

        var wrapStyle = (Style)FindResource("WrapCellText");
        for (var i = 0; i < table.Columns.Count; i++)
        {
            DataGridColumn column;
            if (i == 0)
            {
                column = new DataGridTemplateColumn
                {
                    CellTemplate = (DataTemplate)FindResource("StatusCellTemplate"),
                    SortMemberPath = "Cells[0]"
                };
            }
            else
            {
                column = new DataGridTextColumn
                {
                    Binding = new Binding($"Cells[{i}]"),
                    ElementStyle = wrapStyle,
                    SortMemberPath = $"Cells[{i}]"
                };
            }
            column.Header = table.Columns[i];
            column.MaxWidth = table.Columns.Count <= 3 ? 720 : 480;
            Grid.Columns.Add(column);
        }

        Grid.Cursor = table.ActivateOnSelect ? Cursors.Hand : null;
        _rows = table.Rows.ToList();
        // The original position of each row: the stable tie-break of every sort.
        _order = new Dictionary<TableRow, int>(_rows.Count);
        for (var i = 0; i < _rows.Count; i++) _order.TryAdd(_rows[i], i);
        _view = new ListCollectionView(_rows);
        ApplyFilter();
        Grid.ItemsSource = _view;
    }

    /// <summary>The search text and the column filters together decide what the view shows.</summary>
    private void ApplyFilter()
    {
        if (_view is null) return;
        var filter = Filter ?? "";
        var terms = filter.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var columns = _columnFilters.ToArray();
        _view.Filter = terms.Length == 0 && columns.Length == 0
            ? null
            : o => o is TableRow r && Matches(r, terms, columns);

        if (terms.Length == 0 && columns.Length == 0)
        {
            CountText.Visibility = Visibility.Collapsed;
        }
        else
        {
            CountText.Text = $"Showing {_view.Count} of {_rows.Count} rows";
            CountText.Visibility = Visibility.Visible;
        }
    }

    private static bool Matches(TableRow row, string[] terms, KeyValuePair<int, HashSet<string>>[] columns)
    {
        foreach (var term in terms)
            if (!row.Cells.Any(c => c is not null && c.Contains(term, StringComparison.OrdinalIgnoreCase))) return false;
        foreach (var (column, allowed) in columns)
            if (!allowed.Contains(Cell(row, column))) return false;
        return true;
    }

    private static string Cell(TableRow? row, int column) =>
        row is not null && column >= 0 && column < row.Cells.Length ? row.Cells[column] ?? "" : "";

    // ------------------------------------------------------------------ sorting
    /// <summary>A header click sorts ascending, and a second click on the same column turns it round.</summary>
    private void OnSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var index = Grid.Columns.IndexOf(e.Column);
        if (index < 0) return;
        SortBy(index, descending: _sortColumn == index && _sortDirection == ListSortDirection.Ascending);
    }

    private void SortBy(int column, bool descending)
    {
        if (_view is null || column < 0 || column >= Grid.Columns.Count) return;
        _sortColumn = column;
        _sortDirection = descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        SyncSortArrows();
        _view.CustomSort = new CellComparer(column, descending, _order);
    }

    /// <summary>Back to the order the collector produced.</summary>
    private void ClearSort()
    {
        _sortColumn = -1;
        SyncSortArrows();
        if (_view is not null) _view.CustomSort = null;
    }

    private void SyncSortArrows()
    {
        for (var i = 0; i < Grid.Columns.Count; i++)
            Grid.Columns[i].SortDirection = i == _sortColumn ? _sortDirection : null;
    }

    // ------------------------------------------------------------------ the header menu
    private void OnGridButtonClick(object sender, RoutedEventArgs e)
    {
        var header = ColumnMenuHost.HeaderFromClick(e);
        if (header?.Column is not { } column) return;
        e.Handled = true;
        OpenMenu(header, column);
    }

    private void OpenMenu(DataGridColumnHeader header, DataGridColumn column)
    {
        _menu ??= new ColumnMenuHost();
        _menu.Toggle(header, () => MenuRequest(column));
    }

    /// <summary>Alt+Down: the menu of the current column (or the first column), as in Excel.</summary>
    private bool OpenMenuFromKeyboard()
    {
        var column = Grid.CurrentColumn ?? Grid.Columns.FirstOrDefault();
        var header = column is null ? null : ColumnMenuHost.HeaderOf(Grid, column);
        if (column is null || header is null) return false;
        OpenMenu(header, column);
        return true;
    }

    private ColumnMenuRequest? MenuRequest(DataGridColumn column)
    {
        var index = Grid.Columns.IndexOf(column);
        if (index < 0 || _view is null) return null;
        return new ColumnMenuRequest
        {
            Title = column.Header as string ?? "",
            Column = index,
            Sort = _sortColumn == index ? _sortDirection : null,
            Values = DistinctValues(index),
            Allowed = _columnFilters.TryGetValue(index, out var allowed) ? allowed : null,
            OnSort = direction =>
            {
                if (direction is null) ClearSort();
                else SortBy(index, direction == ListSortDirection.Descending);
            },
            OnFilter = values => SetColumnFilter(index, values)
        };
    }

    /// <summary>The distinct cells of a column, in ascending cell order.</summary>
    private List<string> DistinctValues(int column)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in _rows) set.Add(Cell(r, column));
        var list = set.ToList();
        list.Sort(CellSort.CompareDistinct);
        return list;
    }

    /// <summary>Null, an empty set, or a set covering every value clears the filter on the column.</summary>
    private void SetColumnFilter(int column, IEnumerable<string>? allowed)
    {
        var set = allowed is null ? null : new HashSet<string>(allowed, StringComparer.Ordinal);
        if (set is null || set.Count == 0 || _rows.All(r => set.Contains(Cell(r, column))))
            _columnFilters.Remove(column);
        else
            _columnFilters[column] = set;
        if (column >= 0 && column < Grid.Columns.Count)
            ColumnMenu.SetIsFiltered(Grid.Columns[column], _columnFilters.ContainsKey(column));
        ApplyFilter();
    }

    // ------------------------------------------------------------------ activation
    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var row = RowFromSource(e.OriginalSource);
        if (row is null) return;
        e.Handled = true;
        Activate(row);
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (Table?.ActivateOnSelect != true) return;
        var row = RowFromSource(e.OriginalSource);
        if (row is null) return;
        Activate(row);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ColumnMenuHost.IsOpenKey(e))
        {
            e.Handled = OpenMenuFromKeyboard();
            return;
        }
        if (e.Key != Key.Enter || Grid.SelectedItem is not TableRow row) return;
        e.Handled = true;
        Activate(row);
    }

    private static TableRow? RowFromSource(object source)
    {
        var d = source as DependencyObject;
        while (d is not null)
        {
            if (d is DataGridColumnHeader || d is ScrollBar || d is Thumb) return null;
            if (d is DataGridRow r) return r.Item as TableRow;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private void Activate(TableRow row)
    {
        var command = ActivateCommand;
        var activation = new RowActivation(Context as InfoCard, row);
        if (command?.CanExecute(activation) == true) command.Execute(activation);
    }

    /// <summary>Let the wheel scroll the page instead of being swallowed by the grid's own ScrollViewer.</summary>
    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled) return;
        e.Handled = true;
        var args = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = MouseWheelEvent,
            Source = sender
        };
        RaiseEvent(args);
    }

    /// <summary>Value-aware cell order (sizes by bytes, blanks last both ways); ties keep the original row order.</summary>
    private sealed class CellComparer : System.Collections.IComparer
    {
        private readonly int _index;
        private readonly bool _descending;
        private readonly Dictionary<TableRow, int> _order;

        public CellComparer(int index, bool descending, Dictionary<TableRow, int> order)
        {
            _index = index;
            _descending = descending;
            _order = order;
        }

        public int Compare(object? x, object? y)
        {
            var a = x as TableRow;
            var b = y as TableRow;
            var result = CellSort.Compare(Cell(a, _index), Cell(b, _index), _descending);
            return result != 0 ? result : Position(a).CompareTo(Position(b));
        }

        private int Position(TableRow? row) => row is not null && _order.TryGetValue(row, out var i) ? i : int.MaxValue;
    }
}
