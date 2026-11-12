using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>
/// The report as JSON, for scripts and RMM tools: the same sections, cards, label/value fields and tables the app and
/// the PDF show, plus the device facts and findings at the top level. Schema "deviceadvisor.report/1":
///
/// <code>
/// { schema, generator {name, version}, generatedAt, durationSeconds, elevated,
///   device {computerName, userName, os {name, version, build}, manufacturer, model, serialNumber, biosVersion,
///           processor, memory, storage, primaryIp, domain, lastBoot, uptime},
///   summary {softwareCount, updateCount, lastUpdateInstalled, securityScore, securityChecksPassed,
///            securityChecksTotal, critical, warnings, sections},
///   findings [{section, sectionTitle, severity, title, detail}],
///   sections [{key, title, description, summary, error, elapsedSeconds, critical, warnings,
///              cards [{title, subtitle, status, note,
///                      fields [{label, value, status}],
///                      table {columns [..], rows [{status, cells {column: value}}]}}]}] }
/// </code>
///
/// Statuses are "good", "info", "warning" or "critical" and left out when there is none. An empty value is null.
/// Dates are ISO 8601 with the local offset. Card titles and column names are the ones on screen, so a script can
/// select by them (they are stable between versions unless the README says otherwise).
/// </summary>
public static class JsonReportService
{
    public const string Schema = "deviceadvisor.report/1";

    public static void Export(SystemProfile profile, string path, IReadOnlyCollection<string> sectionKeys)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        Write(profile, stream, sectionKeys);
    }

    public static void Write(SystemProfile p, Stream stream, IReadOnlyCollection<string> sectionKeys)
    {
        var sections = p.Sections.Where(s => sectionKeys.Contains(s.Key)).ToList();
        var keys = sections.Select(s => s.Key).ToHashSet();
        var findings = p.Findings.Where(f => keys.Contains(f.SectionKey)).ToList();

        // Relaxed escaping keeps names and paths readable ("é", "→", "<"); the file is data, never embedded in a page.
        using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        w.WriteStartObject();
        w.WriteString("schema", Schema);
        w.WriteStartObject("generator");
        w.WriteString("name", "Device Advisor");
        w.WriteString("version", Version);
        w.WriteEndObject();
        w.WriteString("generatedAt", new DateTimeOffset(p.GeneratedAt));
        w.WriteNumber("durationSeconds", Math.Round(p.Duration.TotalSeconds, 1));
        w.WriteBoolean("elevated", p.IsElevated);

        w.WriteStartObject("device");
        Str(w, "computerName", p.ComputerName);
        Str(w, "userName", p.UserName);
        w.WriteStartObject("os");
        Str(w, "name", p.OsName);
        Str(w, "version", p.OsVersion);
        Str(w, "build", p.OsBuild);
        w.WriteEndObject();
        Str(w, "manufacturer", p.Manufacturer);
        Str(w, "model", p.Model);
        Str(w, "serialNumber", p.SerialNumber);
        Str(w, "biosVersion", p.BiosVersion);
        Str(w, "processor", p.Processor);
        Str(w, "memory", p.Memory);
        Str(w, "storage", p.Storage);
        Str(w, "primaryIp", p.PrimaryIp);
        Str(w, "domain", p.Domain);
        Str(w, "lastBoot", p.LastBoot);
        Str(w, "uptime", p.Uptime);
        w.WriteEndObject();

        w.WriteStartObject("summary");
        w.WriteNumber("softwareCount", p.SoftwareCount);
        w.WriteNumber("updateCount", p.UpdateCount);
        if (p.LastUpdateInstalled is DateTime lu) w.WriteString("lastUpdateInstalled", new DateTimeOffset(lu));
        else w.WriteNull("lastUpdateInstalled");
        w.WriteNumber("securityScore", p.SecurityScore);
        w.WriteNumber("securityChecksPassed", p.SecurityChecksPassed);
        w.WriteNumber("securityChecksTotal", p.SecurityChecksTotal);
        w.WriteNumber("critical", findings.Count(f => f.Severity == RowStatus.Critical));
        w.WriteNumber("warnings", findings.Count(f => f.Severity == RowStatus.Warning));
        w.WriteNumber("sections", sections.Count);
        w.WriteEndObject();

        w.WriteStartArray("findings");
        foreach (var f in findings)
        {
            w.WriteStartObject();
            w.WriteString("section", f.SectionKey);
            w.WriteString("sectionTitle", f.SectionTitle);
            Status(w, f.Severity);
            Str(w, "title", f.Title);
            Str(w, "detail", f.Detail);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartArray("sections");
        foreach (var s in sections) WriteSection(w, s);
        w.WriteEndArray();

        w.WriteEndObject();
        w.Flush();
    }

    private static void WriteSection(Utf8JsonWriter w, ReportSection s)
    {
        w.WriteStartObject();
        w.WriteString("key", s.Key);
        w.WriteString("title", s.Title);
        Str(w, "description", s.Description);
        Str(w, "summary", s.Summary);
        Str(w, "error", s.Error);
        w.WriteNumber("elapsedSeconds", Math.Round(s.Elapsed.TotalSeconds, 2));
        w.WriteNumber("critical", s.CriticalCount);
        w.WriteNumber("warnings", s.WarningCount);
        w.WriteStartArray("cards");
        foreach (var card in s.Cards)
        {
            w.WriteStartObject();
            w.WriteString("title", card.Title);
            Str(w, "subtitle", card.Subtitle);
            Status(w, card.Status);
            Str(w, "note", card.Note);
            if (card.Rows.Count > 0)
            {
                w.WriteStartArray("fields");
                foreach (var r in card.Rows)
                {
                    w.WriteStartObject();
                    w.WriteString("label", r.Label);
                    Str(w, "value", r.IsEmpty ? null : r.Value);
                    Status(w, r.Status);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            if (card.Table is { } t) WriteTable(w, t);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteTable(Utf8JsonWriter w, InfoTable t)
    {
        var names = ColumnNames(t.Columns);
        w.WriteStartObject("table");
        w.WriteStartArray("columns");
        foreach (var n in names) w.WriteStringValue(n);
        w.WriteEndArray();
        w.WriteStartArray("rows");
        foreach (var row in t.Rows)
        {
            w.WriteStartObject();
            Status(w, row.Status);
            w.WriteStartObject("cells");
            for (var i = 0; i < names.Count; i++) Str(w, names[i], i < row.Cells.Length ? row.Cells[i] : null);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary>Column names as object keys: a blank one becomes "Column 3", a repeated one "Name (2)".</summary>
    internal static List<string> ColumnNames(IReadOnlyList<string> columns)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var names = new List<string>(columns.Count);
        for (var i = 0; i < columns.Count; i++)
        {
            var name = string.IsNullOrWhiteSpace(columns[i]) ? "Column " + (i + 1) : columns[i].Trim();
            var unique = name;
            for (var n = 2; !seen.Add(unique); n++) unique = $"{name} ({n})";
            names.Add(unique);
        }
        return names;
    }

    private static void Str(Utf8JsonWriter w, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "—") w.WriteNull(name);
        else w.WriteString(name, value);
    }

    private static void Status(Utf8JsonWriter w, RowStatus status)
    {
        if (status != RowStatus.None) w.WriteString("status", StatusName(status));
    }

    public static string StatusName(RowStatus status) => status switch
    {
        RowStatus.Good => "good",
        RowStatus.Info => "info",
        RowStatus.Warning => "warning",
        RowStatus.Critical => "critical",
        _ => "none"
    };

    internal static string Version => AppInfo.Version;
}
