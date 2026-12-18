using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using DeviceAdvisor.Services;

namespace DeviceAdvisor.Models;

// =====================================================================================
// Shared models for the native "apps" (Disk Cleaner, and the ones that follow it).
// They live in Models so both the XAML templates and the view models can use them.
// =====================================================================================

/// <summary>How dangerous a rule is. Only <see cref="Recommended"/> is pre-selected.</summary>
public enum CleanSafety
{
    Recommended,
    Optional,
    Advanced
}

/// <summary>How a rule removes what it finds.</summary>
public enum CleanMethod
{
    /// <summary>Delete files matching a mask under the location, leaving the folder itself.</summary>
    DeleteFiles,

    /// <summary>Delete everything inside the folder, sub-folders included, leaving the folder itself.</summary>
    EmptyFolder,

    /// <summary>Delete rows from named tables of a SQLite database, then VACUUM it.</summary>
    SqliteDelete,

    /// <summary>Hand the work to one of Windows' own cleanup handlers (IEmptyVolumeCache2).</summary>
    VolumeCache,

    /// <summary>Remove values or sub-keys from a registry key.</summary>
    Registry,

    /// <summary>Empty the Recycle Bin.</summary>
    RecycleBin,

    /// <summary>Run a documented Windows command (DISM component cleanup).</summary>
    Command
}

/// <summary>How files are removed once a rule has decided what to remove.</summary>
public enum DeleteMode
{
    /// <summary>Send to the Recycle Bin with IFileOperation (recoverable from Explorer).</summary>
    RecycleBin,

    /// <summary>Copy to the backup folder with a manifest first, then delete (recoverable from the Restore Center).</summary>
    Backup,

    /// <summary>Delete outright. Nothing is kept.</summary>
    Permanent,

    /// <summary>Overwrite the bytes once with zeros, then delete.</summary>
    Secure
}

/// <summary>One place a rule looks at. Path segments may contain <c>*</c>, which expands to every matching folder.</summary>
public sealed class CleanLocation
{
    /// <summary>Known-folder token: LocalAppData, RoamingAppData, UserProfile, Windows, SystemDrive, ProgramData, Temp, ProgramFiles, ProgramFilesX86, Public.</summary>
    public string Base { get; set; } = "";

    /// <summary>Path under the base folder. Any segment may be a <c>*</c> wildcard (browser profiles, user folders).</summary>
    public string Path { get; set; } = "";

    /// <summary>File mask inside the resolved folder.</summary>
    public string Pattern { get; set; } = "*";

    public bool Recursive { get; set; } = true;

    /// <summary>Tables whose rows are all deleted for <see cref="CleanMethod.SqliteDelete"/>.</summary>
    public string[] Tables { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Tables where only the rows matching a condition go, keyed by table name. Firefox keeps bookmarks and
    /// history in one table, so its history rule deletes only the pages nothing else refers to.
    /// </summary>
    public Dictionary<string, string> Where { get; set; } = new();

    /// <summary>VolumeCaches sub-key name for <see cref="CleanMethod.VolumeCache"/>.</summary>
    public string Handler { get; set; } = "";

    /// <summary>HKCU or HKLM for <see cref="CleanMethod.Registry"/>.</summary>
    public string Hive { get; set; } = "";

    /// <summary>"values" (clear the key's values) or "subkeys" (delete the key's children).</summary>
    public string RegMode { get; set; } = "values";

    public string File { get; set; } = "";
    public string Args { get; set; } = "";

    /// <summary>The concrete folders / files this location resolved to during the last scan.</summary>
    public List<string> Resolved { get; } = new();

    /// <summary>Why it resolved to nothing, when it did.</summary>
    public string? NotPresent { get; set; }

    public string Describe() =>
        Handler.Length > 0 ? "Windows cleanup handler: " + Handler
        : Hive.Length > 0 ? Hive + "\\" + Path + (RegMode == "subkeys" ? " (sub-keys)" : " (values)")
        : File.Length > 0 ? File + " " + Args
        : (Base.Length > 0 ? "%" + Base + "%\\" : "") + Path + (Pattern is { Length: > 0 } and not "*" ? "\\" + Pattern : "");
}

/// <summary>One concrete thing a rule found: a folder with its measured size, or a single file / database.</summary>
public sealed class CleanHit
{
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public int Files { get; set; }
    public bool Complete { get; set; } = true;
    public CleanLocation? Location { get; set; }
}

/// <summary>One cleaning rule, loaded from the embedded rule set.</summary>
public sealed class CleanRule
{
    public string Id { get; set; } = "";
    public string Group { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public CleanSafety Safety { get; set; } = CleanSafety.Optional;
    public CleanMethod Method { get; set; } = CleanMethod.DeleteFiles;
    public List<CleanLocation> Locations { get; set; } = new();
    public bool NeedsAdmin { get; set; }

    /// <summary>"common" (Common cleaner tab) or "slimming" (Slimming tab).</summary>
    public string Tab { get; set; } = "common";

    /// <summary>Extra sentence shown in the blade and the confirmation, e.g. "you will be signed out of websites".</summary>
    public string Caution { get; set; } = "";

    // ---- scan results -------------------------------------------------------
    public List<CleanHit> Hits { get; } = new();
    public long SizeBytes { get; set; }
    public int Files { get; set; }
    public bool Complete { get; set; } = true;
    public bool Scanned { get; set; }

    /// <summary>Set when the rule cannot run on this device (not installed, needs administrator…).</summary>
    public string? Unavailable { get; set; }

    public string SafetyText => Safety switch
    {
        CleanSafety.Recommended => "Recommended",
        CleanSafety.Optional => "Optional",
        _ => "Advanced"
    };

    public RowStatus SafetyStatus => Safety switch
    {
        CleanSafety.Recommended => RowStatus.Good,
        CleanSafety.Optional => RowStatus.Info,
        _ => RowStatus.Warning
    };

    public string MethodText => Method switch
    {
        CleanMethod.DeleteFiles => "Delete matching files",
        CleanMethod.EmptyFolder => "Empty the folder",
        CleanMethod.SqliteDelete => "Delete database rows, then VACUUM",
        CleanMethod.VolumeCache => "Windows cleanup handler",
        CleanMethod.Registry => "Remove registry values",
        CleanMethod.RecycleBin => "Empty the Recycle Bin",
        _ => "Run a Windows command"
    };
}

/// <summary>A file found by the advanced (file-type) sweep.</summary>
public sealed class CleanFile
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Folder { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime Accessed { get; set; }
    public DateTime Modified { get; set; }
    public string RuleId { get; set; } = "";
    public string RuleName { get; set; } = "";
    public CleanSafety Safety { get; set; } = CleanSafety.Optional;
}

/// <summary>A rule of the advanced cleaner: a file mask (or the 0-byte test) swept across chosen drives.</summary>
public sealed class SweepRule
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Mask { get; set; } = "";
    public bool ZeroLengthOnly { get; set; }
    public CleanSafety Safety { get; set; } = CleanSafety.Optional;
    public bool UserDefined { get; set; }

    /// <summary>Ticked in the advanced cleaner's file-type list; persisted with the rest of the selection.</summary>
    public bool Selected { get; set; }

    public string SafetyText => Safety switch
    {
        CleanSafety.Recommended => "Recommended",
        CleanSafety.Optional => "Optional",
        _ => "Advanced"
    };
}

// =====================================================================================
// Duplicate Finder
// =====================================================================================

/// <summary>How two files are decided to be the same.</summary>
public enum DupMode
{
    /// <summary>Same name and same size. Fast, and the only mode that can be wrong about it.</summary>
    NameAndSize,

    /// <summary>Same size, then the same XxHash128 of the first and last 64 KB. The default.</summary>
    Partial,

    /// <summary>Same size, same sample, then the same hash of every byte.</summary>
    Full
}

/// <summary>Which copy of a duplicate group "Keep one" leaves behind.</summary>
public enum KeepRule
{
    NewestCreated,
    OldestCreated,
    NewestModified,
    OldestModified,
    ShortestPath,
    PreferFolder
}

/// <summary>One file inside a duplicate group.</summary>
public sealed class DupFile
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string Folder { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime Created { get; set; }
    public DateTime Modified { get; set; }

    /// <summary>Volume serial plus 128-bit file id: two paths with the same identity are one file on disk.</summary>
    public string? Identity { get; set; }

    /// <summary>
    /// True when another row in the group is the same file reached by a second name — a hard link or a reflink.
    /// These are listed so you can see them, never counted as reclaimable and never selected for deletion.
    /// </summary>
    public bool IsSameFile { get; set; }

    public string GroupKey { get; set; } = "";

    /// <summary>The group this copy was found in (set by the scan), so a delete can check the copy being kept.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DupGroup? Group { get; set; }
}

/// <summary>A set of files the scan decided are copies of one another.</summary>
public sealed class DupGroup
{
    public string Key { get; set; } = "";
    public List<DupFile> Files { get; } = new();
    public long SizeBytes { get; set; }

    /// <summary>Distinct files on disk — hard links to one file count once.</summary>
    public int DistinctCount => Files.Count(f => !f.IsSameFile);

    /// <summary>What deleting all but one copy would free.</summary>
    public long ReclaimableBytes => SizeBytes * Math.Max(0, DistinctCount - 1);

    public int LinkCount => Files.Count(f => f.IsSameFile);

    /// <summary>Colour band index, so neighbouring groups read as separate blocks.</summary>
    public int Band { get; set; }

    public string Summary =>
        $"{DistinctCount} copies · {Fmt.Bytes(SizeBytes)} each · {Fmt.Bytes(ReclaimableBytes)} reclaimable"
        + (LinkCount > 0 ? $" · {LinkCount} hard link(s)" : "");
}

/// <summary>An empty folder found alongside the duplicates.</summary>
public sealed class EmptyFolderItem
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime Modified { get; set; }
}

/// <summary>One entry in the Restore Center: a backup folder written before a destructive action.</summary>
public sealed class BackupRunItem
{
    public string RunId { get; set; } = "";
    public string App { get; set; } = "";
    public string Folder { get; set; } = "";
    public DateTime Created { get; set; }
    public int Files { get; set; }
    public long SizeBytes { get; set; }
    public string Note { get; set; } = "";
    public bool Restored { get; set; }
}

// =====================================================================================
// Selectable table: the results grid the apps share.
// =====================================================================================

public enum SelectableRowKind
{
    Item,
    Group
}

public sealed class SelectableRow : INotifyPropertyChanged
{
    private bool? _isChecked = false;
    private bool _isExpanded = true;
    private bool _isVisible = true;
    private string _summary = "";

    public SelectableRow(object? tag, RowStatus status, params string[] cells)
    {
        Tag = tag;
        Status = status;
        Cells = cells;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public object? Tag { get; }
    public string[] Cells { get; set; }
    public RowStatus Status { get; set; }
    public SelectableRowKind Kind { get; set; } = SelectableRowKind.Item;

    /// <summary>Group this row belongs to (items) or identifies (group headers).</summary>
    public string GroupKey { get; set; } = "";

    /// <summary>Bytes this row accounts for, so the summary strip can total a selection.</summary>
    public long Bytes { get; set; }

    /// <summary>
    /// Colour band, so a long list of duplicate groups reads as separate blocks rather than one wall of rows.
    /// -1 draws no stripe, which is what every other table does.
    /// </summary>
    public int Band { get; set; } = -1;

    public bool HasBand => Band >= 0;

    /// <summary>True when the row may not be ticked (nothing to clean, or not available on this device).</summary>
    public bool IsSelectable { get; set; } = true;

    public string? DisabledReason { get; set; }

    /// <summary>Raised by the owning table; the table wires this up.</summary>
    internal Action<SelectableRow>? OnCheckedChanged;

    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            Notify(nameof(IsChecked));
            OnCheckedChanged?.Invoke(this);
        }
    }

    /// <summary>Sets the value without telling the table (used while the table is recomputing).</summary>
    internal void SetCheckedQuiet(bool? value)
    {
        if (_isChecked == value) return;
        _isChecked = value;
        Notify(nameof(IsChecked));
    }

    public bool IsGroup => Kind == SelectableRowKind.Group;
    public bool IsItem => Kind == SelectableRowKind.Item;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            Notify(nameof(IsExpanded));
            Notify(nameof(Chevron));
        }
    }

    public string Chevron => IsExpanded ? "" : "";

    /// <summary>One line shown on a group header ("12 items · 3.4 GB").</summary>
    public string Summary
    {
        get => _summary;
        set
        {
            if (_summary == value) return;
            _summary = value;
            Notify(nameof(Summary));
            Notify(nameof(HasSummary));
        }
    }

    public bool HasSummary => _summary.Length > 0;

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (_isVisible == value) return;
            _isVisible = value;
            Notify(nameof(IsVisible));
        }
    }

    /// <summary>
    /// True when the row passes the search text and the column filters, whether or not its group is collapsed.
    /// <see cref="IsVisible"/> is this and an open group.
    /// </summary>
    public bool MatchesFilter { get; set; } = true;

    /// <summary>Insertion order, set by the owning table: the stable tie-break of every sort, and what Clear sort restores.</summary>
    internal int Sequence { get; set; }

    public string Name => Cells.Length > 0 ? Cells[0] : "";
    public double Indent => Kind == SelectableRowKind.Group ? 0 : 22;

    public string Cell1 => Cells.Length > 1 ? Cells[1] : "";
    public string Cell2 => Cells.Length > 2 ? Cells[2] : "";
    public string Cell3 => Cells.Length > 3 ? Cells[3] : "";
    public string Cell4 => Cells.Length > 4 ? Cells[4] : "";
    public string Cell5 => Cells.Length > 5 ? Cells[5] : "";

    public void Refresh()
    {
        Notify(nameof(Cells));
        Notify(nameof(Name));
        Notify(nameof(Cell1));
        Notify(nameof(Cell2));
        Notify(nameof(Cell3));
        Notify(nameof(Cell4));
        Notify(nameof(Cell5));
        Notify(nameof(Status));
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// The data behind <see cref="DeviceAdvisor.Controls.SelectableTable"/>: rows with checkboxes, optional
/// collapsible group headers, per-column value filters, and running totals for the summary strip.
/// Rows stay in the order they were added; sorting is a view over them (<see cref="CreateComparer"/>).
/// </summary>
public sealed class SelectableTableData : INotifyPropertyChanged
{
    private readonly Dictionary<int, IReadOnlySet<string>> _columnFilters = new();
    private readonly Dictionary<string, SelectableRow> _headers = new(StringComparer.Ordinal);
    private string _filter = "";
    private string[] _terms = Array.Empty<string>();
    private bool _updating;
    private int _nextSequence;

    public SelectableTableData(params string[] columns)
    {
        Columns = columns.ToList();
    }

    /// <summary>
    /// Relative width of each column. Every column is star-sized from these, so the grid always fits its card and
    /// no column can be squeezed to nothing by a neighbour full of long paths.
    /// </summary>
    public double[] ColumnWeights { get; init; } = Array.Empty<double>();

    /// <summary>Columns whose text is trimmed with an ellipsis rather than wrapped (paths, long locations).</summary>
    public int[] TrimmedColumns { get; init; } = Array.Empty<int>();

    private int[] _hiddenColumns = Array.Empty<int>();

    /// <summary>
    /// Columns left out of the grid for now, for a view in which they would say the same thing on every row (the
    /// first column always shows). The cells stay in the rows, so filters, sorting and export are unaffected.
    /// </summary>
    public int[] HiddenColumns
    {
        get => _hiddenColumns;
        set
        {
            var next = value.Where(i => i > 0).Distinct().OrderBy(i => i).ToArray();
            if (next.SequenceEqual(_hiddenColumns)) return;
            _hiddenColumns = next;
            // A hidden column has no header to clear its filter or sort from, so it keeps neither.
            if (next.Contains(SortColumn)) SortColumn = -1;
            if (next.Count(_columnFilters.Remove) > 0) ApplyFilter();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HiddenColumns)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? SelectionChanged;

    public List<string> Columns { get; }
    public ObservableCollection<SelectableRow> Rows { get; } = new();

    public IEnumerable<SelectableRow> Items => Rows.Where(r => r.IsItem);
    public IReadOnlyList<SelectableRow> SelectedRows => Items.Where(r => r.IsChecked == true).ToList();

    public int SelectedCount => Items.Count(r => r.IsChecked == true);
    public long SelectedBytes => Items.Where(r => r.IsChecked == true).Sum(r => r.Bytes);
    public int ItemCount => Items.Count();
    public long TotalBytes => Items.Sum(r => r.Bytes);

    /// <summary>
    /// The column the grid is sorted by (-1: the order the rows were added) and its direction. The grid owns the
    /// sort; it is remembered here so switching tabs and back, or a rescan, keeps it.
    /// </summary>
    public int SortColumn { get; set; } = -1;

    public bool SortDescending { get; set; }

    /// <summary>
    /// The rows the header checkbox speaks for: every row that passes the filters, collapsed groups included.
    /// With a filter active, ticking the header must not reach out and select rules the user has filtered away.
    /// </summary>
    private IEnumerable<SelectableRow> HeaderScope => Items.Where(r => r.IsSelectable && r.MatchesFilter);

    /// <summary>Rows that are ticked but currently filtered out of view — the Clean confirmation names them.</summary>
    public int HiddenSelectedCount => Items.Count(r => r.IsChecked == true && !r.MatchesFilter);

    /// <summary>Tri-state value for the header checkbox, over the rows that pass the filters only.</summary>
    public bool? HeaderChecked
    {
        get
        {
            var scope = HeaderScope.ToList();
            if (scope.Count == 0) return false;
            if (scope.All(r => r.IsChecked == true)) return true;
            if (scope.All(r => r.IsChecked != true)) return false;
            return null;
        }
        set
        {
            var target = value == true;
            _updating = true;
            foreach (var r in HeaderScope.ToList()) r.SetCheckedQuiet(target);
            _updating = false;
            RecomputeGroups();
            Notify();
        }
    }

    public string Filter
    {
        get => _filter;
        set
        {
            if (_filter == value) return;
            _filter = value ?? "";
            _terms = _filter.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            ApplyFilter();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Filter)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FilterSummary)));
        }
    }

    /// <summary>"Showing X of Y rows" while the search text or a column filter narrows the list; empty otherwise.</summary>
    public string FilterSummary
    {
        get
        {
            if (!HasActiveFilter) return "";
            var shown = Items.Count(r => r.MatchesFilter);
            return $"Showing {shown} of {ItemCount} rows";
        }
    }

    // ------------------------------------------------------------------ column filters
    /// <summary>Per-column value filters (column index to the cell values allowed through).</summary>
    public IReadOnlyDictionary<int, IReadOnlySet<string>> ColumnFilters => _columnFilters;

    public bool IsColumnFiltered(int column) => _columnFilters.ContainsKey(column);

    /// <summary>True while the search text or any column filter is narrowing the rows.</summary>
    public bool HasActiveFilter => _columnFilters.Count > 0 || _terms.Length > 0;

    /// <summary>
    /// Lets only rows whose cell in <paramref name="column"/> is one of <paramref name="allowed"/> through. Null, an
    /// empty set, or a set that covers every value present clears the filter on that column.
    /// </summary>
    public void SetColumnFilter(int column, IEnumerable<string>? allowed)
    {
        var set = allowed is null ? null : new HashSet<string>(allowed, StringComparer.Ordinal);
        if (set is null || set.Count == 0 || Items.All(r => set.Contains(Cell(r, column))))
            _columnFilters.Remove(column);
        else
            _columnFilters[column] = set;
        ApplyFilter();
    }

    public void ClearColumnFilters()
    {
        if (_columnFilters.Count == 0) return;
        _columnFilters.Clear();
        ApplyFilter();
    }

    /// <summary>The distinct cells of a column over the item rows (not group headers), in ascending cell order.</summary>
    public IReadOnlyList<string> DistinctValues(int column)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in Items) set.Add(Cell(r, column));
        var list = set.ToList();
        list.Sort(CellSort.CompareDistinct);
        return list;
    }

    internal static string Cell(SelectableRow row, int column) =>
        column >= 0 && column < row.Cells.Length ? row.Cells[column] ?? "" : "";


    /// <summary>
    /// The item rows that pass the filters, in the order the grid shows them: its sort, or the order they were added.
    /// What an export or a report of "the list on screen" should walk.
    /// </summary>
    public IReadOnlyList<SelectableRow> OrderedRows()
    {
        var rows = Items.Where(r => r.MatchesFilter).ToList();
        if (SortColumn >= 0) rows.Sort((IComparer<SelectableRow>)CreateComparer(SortColumn, SortDescending));
        return rows;
    }

    /// <summary>
    /// A line for a confirmation when some ticked rows are hidden by the search box or a column filter, so nobody acts
    /// on rows they cannot see without being told; "" when none are. <paramref name="done"/> completes
    /// "... and will be {done} too" ("cleaned", "removed").
    /// </summary>
    public string HiddenSelectedNote(string done)
    {
        var hidden = HiddenSelectedCount;
        return hidden == 0 ? "" : $"\n\n{hidden} of them are ticked but hidden by the current filter and will be {done} too.";
    }

    // ------------------------------------------------------------------ rows and selection
    public void Add(SelectableRow row)
    {
        row.OnCheckedChanged = OnRowChecked;
        row.Sequence = _nextSequence++;
        if (row.IsGroup) _headers.TryAdd(row.GroupKey, row);
        // Under an active filter a new row is judged now, not at the next refresh or when the table is next shown, so
        // the table never claims that everything matches (the hidden-ticked count, the header and group boxes).
        if (HasActiveFilter) Judge(row);
        Rows.Add(row);
    }

    public void Clear()
    {
        Rows.Clear();
        _headers.Clear();
        _nextSequence = 0;
    }

    /// <summary>Applies the filters to one new row. A group header shows once a child that passes them arrives.</summary>
    private void Judge(SelectableRow row)
    {
        if (row.IsGroup)
        {
            row.MatchesFilter = false;
            row.IsVisible = false;
            return;
        }
        var matches = Matches(row, _terms);
        var header = _headers.TryGetValue(row.GroupKey, out var h) ? h : null;
        row.MatchesFilter = matches;
        row.IsVisible = matches && header?.IsExpanded != false;
        if (matches && header is not null)
        {
            header.MatchesFilter = true;
            header.IsVisible = true;
        }
    }

    public SelectableRow AddGroup(string key, string title)
    {
        var g = new SelectableRow(null, RowStatus.None, title) { Kind = SelectableRowKind.Group, GroupKey = key };
        Add(g);
        return g;
    }

    private void OnRowChecked(SelectableRow row)
    {
        if (_updating) return;
        _updating = true;
        try
        {
            if (row.IsGroup)
            {
                var target = row.IsChecked == true;
                foreach (var r in GroupScope(row.GroupKey)) r.SetCheckedQuiet(target);
            }
        }
        finally
        {
            _updating = false;
        }
        RecomputeGroups();
        Notify();
    }

    /// <summary>
    /// The children a group header speaks for: the selectable ones that pass the filters. A collapsed group is still
    /// ticked from its header; a row the filters have taken away never is.
    /// </summary>
    private List<SelectableRow> GroupScope(string groupKey) =>
        Items.Where(r => r.GroupKey == groupKey && r.IsSelectable && r.MatchesFilter).ToList();

    /// <summary>Re-derives every group header tri-state from its children, in one pass over the rows.</summary>
    public void RecomputeGroups()
    {
        _updating = true;
        try
        {
            var tally = new Dictionary<string, (int Scope, int Ticked)>(StringComparer.Ordinal);
            foreach (var r in Rows)
            {
                if (!r.IsItem || !r.IsSelectable || !r.MatchesFilter) continue;
                var key = r.GroupKey;
                tally.TryGetValue(key, out var t);
                tally[key] = (t.Scope + 1, t.Ticked + (r.IsChecked == true ? 1 : 0));
            }
            foreach (var g in Rows)
            {
                if (!g.IsGroup) continue;
                tally.TryGetValue(g.GroupKey, out var t);
                g.SetCheckedQuiet(t.Scope == 0 ? false
                    : t.Ticked == t.Scope ? true
                    : t.Ticked == 0 ? false
                    : null);
            }
        }
        finally
        {
            _updating = false;
        }
    }

    /// <summary>Ticks rows chosen by a predicate and clears the rest.</summary>
    public void SelectWhere(Func<SelectableRow, bool> predicate)
    {
        _updating = true;
        foreach (var r in Items) r.SetCheckedQuiet(r.IsSelectable && predicate(r));
        _updating = false;
        RecomputeGroups();
        Notify();
    }

    /// <summary>Space on a row, or a click on its box: anything but fully ticked becomes ticked, ticked becomes clear.</summary>
    public void Toggle(SelectableRow row)
    {
        if (!row.IsGroup && !row.IsSelectable) return;
        row.IsChecked = row.IsChecked != true;
    }

    public void SetExpanded(SelectableRow group, bool expanded)
    {
        group.IsExpanded = expanded;
        ApplyFilter();
    }

    /// <summary>
    /// Applies the search text, the column filters and the collapsed groups to row visibility. A row matches when
    /// every search term is found in some cell and its cell is allowed by every column filter; it is visible when it
    /// matches and its group is open. A group whose children all fail the filters disappears with them.
    /// </summary>
    public void ApplyFilter()
    {
        var terms = _terms;
        var active = terms.Length > 0 || _columnFilters.Count > 0;
        var collapsed = Rows.Where(r => r.IsGroup && !r.IsExpanded).Select(r => r.GroupKey).ToHashSet(StringComparer.Ordinal);
        var groupsWithMatches = active ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (var r in Rows)
        {
            if (r.IsGroup) continue;
            var matches = !active || Matches(r, terms);
            r.MatchesFilter = matches;
            r.IsVisible = matches && !collapsed.Contains(r.GroupKey);
            if (matches) groupsWithMatches?.Add(r.GroupKey);
        }
        foreach (var g in Rows)
        {
            if (!g.IsGroup) continue;
            g.MatchesFilter = groupsWithMatches is null || groupsWithMatches.Contains(g.GroupKey);
            g.IsVisible = g.MatchesFilter;
        }
        // The group boxes speak for the rows that pass the filters, so their tri-state follows the filters too.
        RecomputeGroups();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FilterSummary)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HeaderChecked)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HiddenSelectedCount)));
    }

    private bool Matches(SelectableRow row, string[] terms)
    {
        foreach (var term in terms)
        {
            var hit = false;
            foreach (var cell in row.Cells)
            {
                if (cell is not null && cell.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    hit = true;
                    break;
                }
            }
            if (!hit) return false;
        }
        foreach (var (column, allowed) in _columnFilters)
            if (!allowed.Contains(Cell(row, column))) return false;
        return true;
    }

    /// <summary>
    /// A comparer for the grid <c>ListCollectionView.CustomSort</c>; the rows themselves never move.
    /// <paramref name="column"/> below 0 restores the order the rows were added in. On a grouped table each header
    /// stays directly above its own children: groups are ordered by the header cell for the column when it has one
    /// (Duplicate Finder headers carry copies, size and reclaimable), otherwise by their best child (smallest
    /// ascending, largest descending), and the children sort within their group. Ties keep insertion order.
    /// </summary>
    public System.Collections.IComparer CreateComparer(int column, bool descending) => new RowComparer(this, column, descending);

    public void Notify()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HiddenSelectedCount)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedCount)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedBytes)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HeaderChecked)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ItemCount)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TotalBytes)));
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class RowComparer : System.Collections.IComparer, IComparer<SelectableRow>
    {
        private readonly SelectableTableData _table;
        private readonly int _column;
        private readonly bool _descending;

        /// <summary>Group key to (the cell the group sorts by, the position of its header), measured up front.</summary>
        private readonly Dictionary<string, (string Cell, int Sequence)> _groups = new(StringComparer.Ordinal);

        public RowComparer(SelectableTableData table, int column, bool descending)
        {
            _table = table;
            _column = column;
            _descending = descending;
            if (column >= 0 && table.Rows.Any(r => r.IsGroup)) Measure(null);
        }

        /// <summary>Works out the sort cell of every group in one pass (or of one group, when a new one turns up later).</summary>
        private void Measure(string? only)
        {
            var headers = new Dictionary<string, SelectableRow>(StringComparer.Ordinal);
            var best = new Dictionary<string, (string Cell, int Sequence)>(StringComparer.Ordinal);
            foreach (var r in _table.Rows)
            {
                var key = r.GroupKey;
                if (only is not null && key != only) continue;
                if (r.IsGroup)
                {
                    headers.TryAdd(key, r);
                    continue;
                }
                var cell = Cell(r, _column);
                best[key] = best.TryGetValue(key, out var b)
                    ? (CellSort.Compare(cell, b.Cell, _descending) < 0 ? cell : b.Cell, Math.Min(b.Sequence, r.Sequence))
                    : (cell, r.Sequence);
            }
            foreach (var (key, header) in headers)
            {
                var own = Cell(header, _column);
                _groups[key] = (CellSort.IsBlank(own) && best.TryGetValue(key, out var b) ? b.Cell : own, header.Sequence);
            }
            foreach (var (key, b) in best)
                if (!headers.ContainsKey(key)) _groups[key] = b;
        }

        private (string Cell, int Sequence) Group(string key)
        {
            if (_groups.TryGetValue(key, out var g)) return g;
            Measure(key);
            if (!_groups.TryGetValue(key, out g)) g = ("", int.MaxValue);
            _groups[key] = g;
            return g;
        }

        public int Compare(object? x, object? y) => Compare(x as SelectableRow, y as SelectableRow);

        public int Compare(SelectableRow? x, SelectableRow? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return 1;
            if (y is null) return -1;
            if (_column < 0) return x.Sequence.CompareTo(y.Sequence);

            var kx = x.GroupKey;
            var ky = y.GroupKey;
            if (!string.Equals(kx, ky, StringComparison.Ordinal))
            {
                var gx = Group(kx);
                var gy = Group(ky);
                var order = CellSort.Compare(gx.Cell, gy.Cell, _descending);
                if (order == 0) order = gx.Sequence.CompareTo(gy.Sequence);
                return order != 0 ? order : string.CompareOrdinal(kx, ky);
            }

            if (x.IsGroup != y.IsGroup) return x.IsGroup ? -1 : 1;
            var result = CellSort.Compare(Cell(x, _column), Cell(y, _column), _descending);
            return result != 0 ? result : x.Sequence.CompareTo(y.Sequence);
        }
    }
}

internal static class NativeSort
{
    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public static extern int StrCmpLogicalW(string a, string b);
}
