using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Controls;

/// <summary>
/// The results grid the native apps share: a checkbox column with a select-all header, optional collapsible group
/// headers carrying their own checkbox and a one-line summary, per-row status dots, Space to toggle, value-aware
/// sorting on every column (a grouped table keeps each header directly above its children), an Excel-style menu on
/// every column header (sort, filter by value; Alt+Down opens it from the keyboard), the page filter box, and running
/// totals for the summary strip. Same Fluent look as <see cref="TableView"/>.
/// </summary>
public partial class SelectableTable : UserControl
{
    public static readonly DependencyProperty TableProperty = DependencyProperty.Register(
        nameof(Table), typeof(SelectableTableData), typeof(SelectableTable), new PropertyMetadata(null, (d, _) => ((SelectableTable)d).Rebuild()));

    public static readonly DependencyProperty FilterProperty = DependencyProperty.Register(
        nameof(Filter), typeof(string), typeof(SelectableTable), new PropertyMetadata("", (d, _) => ((SelectableTable)d).ApplyFilter()));

    /// <summary>Invoked with a <see cref="SelectableRow"/> when a row is double-clicked (opens its blade).</summary>
    public static readonly DependencyProperty ActivateCommandProperty = DependencyProperty.Register(
        nameof(ActivateCommand), typeof(ICommand), typeof(SelectableTable), new PropertyMetadata(null));

    private ListCollectionView? _view;

    /// <summary>A view taken off the grid by a Clear, waiting to be detached from the rows outside their event.</summary>
    private ListCollectionView? _retired;

    private ColumnMenuHost? _menu;

    /// <summary>The table whose rows this control listens to; null while unloaded.</summary>
    private SelectableTableData? _subscribed;

    /// <summary>
    /// Set by Unloaded (a page or tab switch tears the control out of the tree). While set the control holds no view,
    /// listens to nothing, and a queued refresh does nothing; Loaded attaches again. Clear at first, because Table is
    /// set before the first Loaded and that first Rebuild must attach.
    /// </summary>
    private bool _unloaded;

    private bool _refreshQueued;
    private bool _needsNewView;

    public SelectableTable()
    {
        InitializeComponent();
        // The menu button lives in the header template (Theme.xaml has no code-behind), so its Click is caught here.
        Grid.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnGridButtonClick));
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public SelectableTableData? Table
    {
        get => (SelectableTableData?)GetValue(TableProperty);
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

    // ------------------------------------------------------------------ lifetime
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _unloaded = true;
        _menu?.Close();
        Unsubscribe();
        DetachView();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_unloaded) return; // the first Loaded: Rebuild has already attached
        _unloaded = false;
        if (Table is { } table) Attach(table);
    }

    private void Attach(SelectableTableData table)
    {
        if (!ReferenceEquals(_subscribed, table))
        {
            Unsubscribe();
            table.Rows.CollectionChanged += OnRowsChanged;
            table.PropertyChanged += OnTablePropertyChanged;
            _subscribed = table;
            ApplyHiddenColumns(table);
        }
        CreateView(table);
    }

    private void Unsubscribe()
    {
        if (_subscribed is not null)
        {
            _subscribed.Rows.CollectionChanged -= OnRowsChanged;
            _subscribed.PropertyChanged -= OnTablePropertyChanged;
        }
        _subscribed = null;
    }

    /// <summary>Lets go of the view: off the grid and off the rows, so it neither holds the table nor works on its changes.</summary>
    private void DetachView()
    {
        _retired?.DetachFromSourceCollection();
        _retired = null;
        if (_view is null) return;
        Grid.ItemsSource = null;
        _view.DetachFromSourceCollection();
        _view = null;
    }

    /// <summary>
    /// At a Clear: the view comes off the grid and loses its filter and sort, so the Adds that follow are plain appends
    /// it does next to nothing for. It cannot be detached from the rows here, inside their CollectionChanged: it may
    /// still be due this very notification, and a detached view throws on it. The queued refresh detaches it.
    /// </summary>
    private void RetireView()
    {
        if (_view is null) return;
        Grid.ItemsSource = null;
        using (_view.DeferRefresh())
        {
            _view.Filter = null;
            _view.CustomSort = null;
        }
        _retired = _view;
        _view = null;
    }

    /// <summary>
    /// A fresh view over the rows with the visibility filter and the remembered sort, built in one refresh and then
    /// handed to the grid. Cheaper than letting an old view absorb a rebuild one Add at a time.
    /// </summary>
    private void CreateView(SelectableTableData table)
    {
        DetachView();
        _needsNewView = false;
        var text = Filter ?? "";
        if (table.Filter != text) table.Filter = text; // the setter applies the filter
        else table.ApplyFilter();

        var view = new ListCollectionView(table.Rows);
        using (view.DeferRefresh())
        {
            view.Filter = o => o is SelectableRow r && r.IsVisible;
            if (table.SortColumn >= 0) view.CustomSort = table.CreateComparer(table.SortColumn, table.SortDescending);
        }
        _view = view;
        Grid.ItemsSource = view;
        SyncSortArrows(); // a new item source clears the arrows on the columns
        UpdateCount();
    }

    private void Rebuild()
    {
        Unsubscribe();
        DetachView();
        _menu?.Close();
        Grid.Columns.Clear();
        var table = Table;
        if (table is null) return;

        var check = new DataGridTemplateColumn
        {
            Header = table,
            HeaderTemplate = (DataTemplate)FindResource("CheckHeaderTemplate"),
            CellTemplate = (DataTemplate)FindResource("CheckCellTemplate"),
            Width = new DataGridLength(38),
            CanUserSort = false,
            CanUserResize = false
        };
        ColumnMenu.SetHasMenu(check, false);
        Grid.Columns.Add(check);

        Grid.Columns.Add(new DataGridTemplateColumn
        {
            Header = table.Columns.Count > 0 ? table.Columns[0] : "Item",
            CellTemplate = (DataTemplate)FindResource("NameCellTemplate"),
            Width = Star(table, 0, 2.4),
            SortMemberPath = "Cells[0]"
        });

        var wrapStyle = (Style)FindResource("WrapCellText");
        var trimStyle = (Style)FindResource("TrimCellText");
        for (var i = 1; i < table.Columns.Count; i++)
        {
            Grid.Columns.Add(new DataGridTextColumn
            {
                Header = table.Columns[i],
                Binding = new Binding($"Cells[{i}]"),
                ElementStyle = table.TrimmedColumns.Contains(i) ? trimStyle : wrapStyle,
                SortMemberPath = $"Cells[{i}]",
                Width = Star(table, i, 1.0)
            });
        }
        ApplyHiddenColumns(table);
        SyncFilterGlyphs();

        // The table remembers its sort and filters, so coming back to a tab finds it as it was left.
        if (!_unloaded) Attach(table);
    }

    private void OnTablePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectableTableData.HiddenColumns) && sender is SelectableTableData table && ReferenceEquals(table, Table))
            ApplyHiddenColumns(table);
    }

    /// <summary>Data column i is grid column i + 1 (the checkbox column comes first); the star widths share out the rest.</summary>
    private void ApplyHiddenColumns(SelectableTableData table)
    {
        for (var i = 1; i < table.Columns.Count && i + 1 < Grid.Columns.Count; i++)
            Grid.Columns[i + 1].Visibility = table.HiddenColumns.Contains(i) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Every column is star-sized, so the grid fills its card exactly and never scrolls sideways.</summary>
    private static DataGridLength Star(SelectableTableData table, int index, double fallback) =>
        new(index < table.ColumnWeights.Length && table.ColumnWeights[index] > 0 ? table.ColumnWeights[index] : fallback,
            DataGridLengthUnitType.Star);

    /// <summary>
    /// Row changes are coalesced into one refresh at background priority. A rebuild (a Clear, then thousands of Adds)
    /// retires the view at the Clear, so no filtered view works through the Adds one by one, and a fresh view is built
    /// for the whole batch; that also re-attaches the grid, so no recycled row container draws a row that is gone.
    /// Smaller changes keep the view and only re-sort, with group keys measured afresh.
    /// </summary>
    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_unloaded) return;
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _needsNewView = true;
            RetireView();
        }
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _refreshQueued = false;
            var table = Table;
            if (_unloaded || table is null || !ReferenceEquals(table, _subscribed)) return;
            if (_needsNewView || _view is null) CreateView(table);
            else ApplyFilter(resort: true);
        }));
    }

    /// <summary>
    /// Brings row visibility up to date (search text, column filters, collapsed groups) and refreshes the view.
    /// <paramref name="tableApplied"/>: the table has just applied its filters itself, so only the view refreshes.
    /// <paramref name="resort"/>: rebuild the comparer too (group keys change when rows do).
    /// </summary>
    private void ApplyFilter(bool tableApplied = false, bool resort = false)
    {
        var table = Table;
        if (_unloaded || table is null || _view is null) return;
        var text = Filter ?? "";
        if (table.Filter != text) table.Filter = text; // the setter applies the filter
        else if (!tableApplied) table.ApplyFilter();

        if (resort && table.SortColumn >= 0)
        {
            _view.CustomSort = table.CreateComparer(table.SortColumn, table.SortDescending); // setting it refreshes the view
        }
        else
        {
            try
            {
                _view.Refresh();
            }
            catch
            {
            }
        }
        UpdateCount();
    }

    private void UpdateCount()
    {
        var summary = Table?.FilterSummary ?? "";
        CountText.Text = summary;
        CountText.Visibility = summary.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ sorting
    /// <summary>Sorts by a column of the table (0 is the name column; the checkbox column is not counted).</summary>
    public void SortBy(int tableColumn, bool descending)
    {
        var table = Table;
        if (table is null || tableColumn < 0 || tableColumn >= Grid.Columns.Count - 1) return;
        table.SortColumn = tableColumn;
        table.SortDescending = descending;
        SetViewSort(table.CreateComparer(tableColumn, descending));
        SyncSortArrows();
    }

    /// <summary>Back to the order the rows were added in.</summary>
    public void ClearSort()
    {
        var table = Table;
        if (table is null) return;
        table.SortColumn = -1;
        table.SortDescending = false;
        SetViewSort(null);
        SyncSortArrows();
    }

    private void SetViewSort(System.Collections.IComparer? comparer)
    {
        if (_view is not null) _view.CustomSort = comparer;
    }

    private void SyncSortArrows()
    {
        var table = Table;
        for (var i = 0; i < Grid.Columns.Count; i++)
        {
            Grid.Columns[i].SortDirection = table is not null && i > 0 && table.SortColumn == i - 1
                ? table.SortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending
                : null;
        }
    }

    /// <summary>A header click sorts ascending, and a second click on the same column turns it round.</summary>
    private void OnSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var table = Table;
        if (table is null) return;
        var index = Grid.Columns.IndexOf(e.Column) - 1; // column 0 is the checkbox
        if (index < 0) return;
        SortBy(index, descending: table.SortColumn == index && !table.SortDescending);
    }

    // ------------------------------------------------------------------ column filters and the header menu
    /// <summary>Lets only rows whose cell in the column is one of <paramref name="allowed"/> through; null clears.</summary>
    public void SetColumnFilter(int tableColumn, IEnumerable<string>? allowed)
    {
        var table = Table;
        if (table is null) return;
        table.SetColumnFilter(tableColumn, allowed); // applies the filters
        SyncFilterGlyphs();
        ApplyFilter(tableApplied: true);
    }

    private void SyncFilterGlyphs()
    {
        var table = Table;
        for (var i = 1; i < Grid.Columns.Count; i++)
            ColumnMenu.SetIsFiltered(Grid.Columns[i], table?.IsColumnFiltered(i - 1) == true);
    }

    private void OnGridButtonClick(object sender, RoutedEventArgs e)
    {
        var header = ColumnMenuHost.HeaderFromClick(e);
        if (header?.Column is not { } column) return;
        e.Handled = true;
        OpenMenu(header, column);
    }

    /// <summary>Alt+Down: the menu of the current column (or the first one that has a menu), as in Excel.</summary>
    private bool OpenMenuFromKeyboard()
    {
        var column = Grid.CurrentColumn is { } current && ColumnMenu.GetHasMenu(current)
            ? current
            : Grid.Columns.FirstOrDefault(ColumnMenu.GetHasMenu);
        var header = column is null ? null : ColumnMenuHost.HeaderOf(Grid, column);
        if (column is null || header is null) return false;
        OpenMenu(header, column);
        return true;
    }

    private void OpenMenu(DataGridColumnHeader header, DataGridColumn column)
    {
        _menu ??= new ColumnMenuHost();
        _menu.Toggle(header, () => MenuRequest(column));
    }

    private ColumnMenuRequest? MenuRequest(DataGridColumn column)
    {
        var table = Table;
        var index = Grid.Columns.IndexOf(column) - 1;
        if (table is null || index < 0) return null;
        return new ColumnMenuRequest
        {
            Title = column.Header as string ?? "",
            Column = index,
            Sort = table.SortColumn == index ? table.SortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending : null,
            Values = table.DistinctValues(index),
            Allowed = table.ColumnFilters.TryGetValue(index, out var allowed) ? allowed : null,
            OnSort = direction =>
            {
                if (direction is null) ClearSort();
                else SortBy(index, direction == ListSortDirection.Descending);
            },
            OnFilter = values => SetColumnFilter(index, values)
        };
    }

    // ------------------------------------------------------------------ rows
    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var row = RowFromSource(e.OriginalSource);
        if (row is null || !row.IsGroup) return;
        if (IsInsideCheckBox(e.OriginalSource)) return;
        Table?.SetExpanded(row, !row.IsExpanded); // applies the filters
        ApplyFilter(tableApplied: true);
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var row = RowFromSource(e.OriginalSource);
        if (row is null || row.IsGroup) return;
        e.Handled = true;
        Activate(row);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ColumnMenuHost.IsOpenKey(e))
        {
            e.Handled = OpenMenuFromKeyboard();
            return;
        }
        if (Grid.SelectedItem is not SelectableRow row) return;
        if (e.Key == Key.Space)
        {
            e.Handled = true;
            Table?.Toggle(row);
            if (row.IsGroup) ApplyFilter(tableApplied: true);
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (row.IsGroup)
            {
                Table?.SetExpanded(row, !row.IsExpanded); // applies the filters
                ApplyFilter(tableApplied: true);
            }
            else Activate(row);
        }
    }

    private void Activate(SelectableRow row)
    {
        var command = ActivateCommand;
        if (command?.CanExecute(row) == true) command.Execute(row);
    }

    private static bool IsInsideCheckBox(object source)
    {
        var d = source as DependencyObject;
        while (d is not null)
        {
            if (d is CheckBox) return true;
            if (d is DataGridRow) return false;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    private static SelectableRow? RowFromSource(object source)
    {
        var d = source as DependencyObject;
        while (d is not null)
        {
            if (d is DataGridColumnHeader || d is ScrollBar || d is Thumb) return null;
            if (d is DataGridRow r) return r.Item as SelectableRow;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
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
}
