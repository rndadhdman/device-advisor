using System.Windows.Input;

namespace DeviceAdvisor.Models;

public enum RowStatus
{
    None,
    Good,
    Warning,
    Critical,
    Info
}

/// <summary>A single label/value pair shown in a card ("Essentials" style).</summary>
public sealed class InfoRow
{
    public InfoRow(string label, string? value, RowStatus status = RowStatus.None)
    {
        Label = label;
        Value = string.IsNullOrWhiteSpace(value) ? "—" : value.Trim();
        Status = status;
    }

    public string Label { get; }
    public string Value { get; }
    public RowStatus Status { get; }
    public bool HasStatus => Status != RowStatus.None;
    public bool IsEmpty => Value == "—";
}

/// <summary>A tabular block (rows of cells) with optional per-row status, entity tag and column weights.</summary>
public sealed class InfoTable
{
    public InfoTable(params string[] columns)
    {
        Columns = columns.ToList();
    }

    public List<string> Columns { get; }
    public List<TableRow> Rows { get; } = new();

    /// <summary>Relative column widths used by the PDF renderer. Null = equal widths.</summary>
    public double[]? ColumnWeights { get; set; }

    /// <summary>When true a single click (selection) opens the detail blade instead of a double click.</summary>
    public bool ActivateOnSelect { get; set; }

    public bool IsEmpty => Rows.Count == 0;

    public void Add(params string?[] cells) => Add(null, RowStatus.None, cells);

    public void Add(RowStatus status, params string?[] cells) => Add(null, status, cells);

    public void Add(object? tag, RowStatus status, params string?[] cells)
    {
        var normalized = new string[Columns.Count];
        for (var i = 0; i < normalized.Length; i++)
        {
            var c = i < cells.Length ? cells[i] : null;
            normalized[i] = string.IsNullOrWhiteSpace(c) ? "" : c.Trim();
        }
        Rows.Add(new TableRow(normalized, status, tag));
    }
}

public sealed class TableRow
{
    public TableRow(string[] cells, RowStatus status, object? tag = null)
    {
        Cells = cells;
        Status = status;
        Tag = tag;
    }

    public string[] Cells { get; }
    public RowStatus Status { get; }

    /// <summary>The entity behind the row (SoftwareItem, ServiceItem…); drives the management blade.</summary>
    public object? Tag { get; }
}

/// <summary>A command surfaced on a card header (e.g. "Check for updates").</summary>
public sealed class CardAction
{
    public CardAction(string label, string glyph, ICommand command, bool isPrimary = false)
    {
        Label = label;
        Glyph = glyph;
        Command = command;
        IsPrimary = isPrimary;
    }

    public string Label { get; }
    public string Glyph { get; }
    public ICommand Command { get; }
    public bool IsPrimary { get; }
}

/// <summary>A titled block inside a section. Holds rows, a table, or both.</summary>
public sealed class InfoCard
{
    public InfoCard(string title, string? subtitle = null)
    {
        Title = title;
        Subtitle = subtitle;
    }

    public string Title { get; }
    public string? Subtitle { get; set; }
    public List<InfoRow> Rows { get; } = new();
    public InfoTable? Table { get; set; }
    public RowStatus Status { get; set; } = RowStatus.None;
    public string? StatusText { get; set; }
    public string? Note { get; set; }
    public List<CardAction> Actions { get; } = new();
    public bool IsBusy { get; set; }
    public string? BusyText { get; set; }

    public bool HasRows => Rows.Count > 0;
    public bool HasTable => Table is { IsEmpty: false };
    public bool HasNote => !string.IsNullOrWhiteSpace(Note);
    public bool HasStatus => Status != RowStatus.None;
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public bool HasActions => Actions.Count > 0;

    /// <summary>Rows are split into two columns for the "essentials" layout.</summary>
    public IReadOnlyList<InfoRow> LeftRows => Rows.Take((Rows.Count + 1) / 2).ToList();
    public IReadOnlyList<InfoRow> RightRows => Rows.Skip((Rows.Count + 1) / 2).ToList();

    public InfoCard Add(string label, string? value, RowStatus status = RowStatus.None)
    {
        Rows.Add(new InfoRow(label, value, status));
        return this;
    }

    public InfoCard AddIf(bool condition, string label, string? value, RowStatus status = RowStatus.None)
    {
        if (condition) Rows.Add(new InfoRow(label, value, status));
        return this;
    }
}

/// <summary>A top-level report section (one navigation entry, one PDF chapter).</summary>
public sealed class ReportSection
{
    public ReportSection(string key, string title, string glyph, string description)
    {
        Key = key;
        Title = title;
        Glyph = glyph;
        Description = description;
    }

    public string Key { get; }
    public string Title { get; }
    public string Glyph { get; set; }
    public string Description { get; }
    public List<InfoCard> Cards { get; } = new();

    /// <summary>Short one-line summary used on the overview tiles.</summary>
    public string Summary { get; set; } = "";

    public string? Error { get; set; }
    public TimeSpan Elapsed { get; set; }

    public int WarningCount => CountStatus(RowStatus.Warning);
    public int CriticalCount => CountStatus(RowStatus.Critical);

    /// <summary>Counts flagged rows; a tagged entity listed in several tables of the section is counted once.</summary>
    private int CountStatus(RowStatus s)
    {
        var count = Cards.Sum(c => c.Rows.Count(r => r.Status == s));
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var row in Cards.Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows).Where(r => r.Status == s))
        {
            if (row.Tag is null || seen.Add(row.Tag)) count++;
        }
        return count;
    }

    public InfoCard AddCard(string title, string? subtitle = null)
    {
        var card = new InfoCard(title, subtitle);
        Cards.Add(card);
        return card;
    }
}

public sealed class Finding
{
    public Finding(string sectionKey, string sectionTitle, string title, string detail, RowStatus severity)
    {
        SectionKey = sectionKey;
        SectionTitle = sectionTitle;
        Title = title;
        Detail = detail;
        Severity = severity;
    }

    public string SectionKey { get; }
    public string SectionTitle { get; }
    public string Title { get; }
    public string Detail { get; }
    public RowStatus Severity { get; }
}

/// <summary>The complete audit result: headline facts plus every section.</summary>
public sealed class SystemProfile
{
    public DateTime GeneratedAt { get; set; } = DateTime.Now;
    public TimeSpan Duration { get; set; }
    public bool IsElevated { get; set; }

    // Headline facts (filled by collectors, shown on overview + PDF cover)
    public string ComputerName { get; set; } = Environment.MachineName;
    public string UserName { get; set; } = Environment.UserDomainName + "\\" + Environment.UserName;
    public string OsName { get; set; } = "";
    public string OsVersion { get; set; } = "";
    public string OsBuild { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string Model { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string Processor { get; set; } = "";
    public string Memory { get; set; } = "";
    public string Storage { get; set; } = "";
    public string PrimaryIp { get; set; } = "";
    public string Domain { get; set; } = "";
    public string LastBoot { get; set; } = "";
    public string Uptime { get; set; } = "";
    public string BiosVersion { get; set; } = "";

    public int SoftwareCount { get; set; }
    public int UpdateCount { get; set; }
    public DateTime? LastUpdateInstalled { get; set; }

    public int SecurityChecksPassed { get; set; }
    public int SecurityChecksTotal { get; set; }
    public int SecurityScore => SecurityChecksTotal == 0 ? 0 : (int)Math.Round(100.0 * SecurityChecksPassed / SecurityChecksTotal);

    public List<ReportSection> Sections { get; } = new();
    public List<Finding> Findings { get; } = new();

    public ReportSection? this[string key] => Sections.FirstOrDefault(s => s.Key == key);

    public void ReplaceSection(ReportSection section)
    {
        var index = Sections.FindIndex(s => s.Key == section.Key);
        if (index >= 0) Sections[index] = section;
        else Sections.Add(section);
    }
}
