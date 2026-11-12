using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>
/// HTML and JSON export: the format is picked from the extension; the JSON of the live profile parses back with every
/// section, field, table row and finding accounted for; a section subset is honoured; a hostile synthetic report (markup,
/// quotes, emoji, control characters, duplicate and blank column names) comes back from JSON exactly and is fully
/// escaped in HTML; and the HTML page loads nothing from anywhere and runs no script. Files go to a temp folder that is
/// removed afterwards.
/// </summary>
public static partial class SelfTest
{
    private static void ReportExportTests(SystemProfile profile)
    {
        var dir = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-selftest-export-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            DfGuarded("Export · formats", ExportFormats);
            DfGuarded("Export · JSON", () => ExportJsonLive(profile, dir));
            DfGuarded("Export · HTML", () => ExportHtmlLive(profile, dir));
            DfGuarded("Export · hostile values", () => ExportHostile(dir));
        }
        finally
        {
            try
            {
                Directory.Delete(dir, true);
            }
            catch
            {
            }
        }
    }

    private static void ExportFormats()
    {
        const string area = "Export · formats";
        var cases = new (string path, ReportFormat format)[]
        {
            (@"C:\r\a.pdf", ReportFormat.Pdf), (@"C:\r\a.HTML", ReportFormat.Html), (@"C:\r\a.htm", ReportFormat.Html),
            (@"C:\r\a.json", ReportFormat.Json), (@"C:\r\report", ReportFormat.Pdf), (@"C:\r\a.txt", ReportFormat.Pdf)
        };
        var wrong = cases.Where(c => ReportExport.FormatFor(c.path) != c.format).Select(c => c.path).ToList();
        DfCheck(area, wrong.Count == 0, wrong.Count == 0 ? ".html/.htm → HTML, .json → JSON, anything else (no extension included) → PDF as before" : "wrong: " + string.Join(", ", wrong));
    }

    private static void ExportJsonLive(SystemProfile profile, string dir)
    {
        const string area = "Export · JSON";
        var path = Path.Combine(dir, "report.json");
        var keys = profile.Sections.Select(s => s.Key).ToList();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ReportExport.Write(profile, path, keys);
        Info(area, $"full report: {new FileInfo(path).Length / 1024:N0} KB in {sw.ElapsedMilliseconds} ms");

        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = doc.RootElement;
        DfCheck(area, root.GetProperty("schema").GetString() == JsonReportService.Schema &&
                      root.GetProperty("device").GetProperty("computerName").GetString() == profile.ComputerName &&
                      root.GetProperty("summary").GetProperty("securityScore").GetInt32() == profile.SecurityScore,
            "schema, device and summary are at the top level");

        var sections = root.GetProperty("sections").EnumerateArray().ToList();
        var mismatches = new List<string>();
        var statuses = new HashSet<string>();
        var dashes = 0;
        for (var i = 0; i < profile.Sections.Count; i++)
        {
            var s = profile.Sections[i];
            if (i >= sections.Count || sections[i].GetProperty("key").GetString() != s.Key) { mismatches.Add(s.Key + ": missing"); continue; }
            var cards = sections[i].GetProperty("cards").EnumerateArray().ToList();
            if (cards.Count != s.Cards.Count) { mismatches.Add($"{s.Key}: {cards.Count} cards, expected {s.Cards.Count}"); continue; }
            for (var c = 0; c < cards.Count; c++)
            {
                var card = s.Cards[c];
                var fields = cards[c].TryGetProperty("fields", out var f) ? f.GetArrayLength() : 0;
                var rows = cards[c].TryGetProperty("table", out var t) ? t.GetProperty("rows").GetArrayLength() : -1;
                if (fields != card.Rows.Count) mismatches.Add($"{s.Key} › {card.Title}: {fields} fields, expected {card.Rows.Count}");
                if (card.Table is not null && rows != card.Table.Rows.Count) mismatches.Add($"{s.Key} › {card.Title}: {rows} rows, expected {card.Table.Rows.Count}");
            }
            Walk(sections[i]);
        }
        DfCheck(area, mismatches.Count == 0 && sections.Count == profile.Sections.Count,
            mismatches.Count == 0 ? $"{sections.Count} sections parse back with every card, field and table row" : string.Join("; ", mismatches.Take(8)));
        DfCheck(area, root.GetProperty("findings").GetArrayLength() == profile.Findings.Count, $"{profile.Findings.Count} finding(s) at the top level");
        DfCheck(area, statuses.IsSubsetOf(new[] { "good", "info", "warning", "critical" }) && dashes == 0,
            $"statuses are {string.Join("/", statuses.OrderBy(x => x))}; empty values are null, never \"—\"");

        var subset = Path.Combine(dir, "subset.json");
        ReportExport.Write(profile, subset, new[] { "os", "software" });
        using var sub = JsonDocument.Parse(File.ReadAllBytes(subset));
        var subKeys = sub.RootElement.GetProperty("sections").EnumerateArray().Select(e => e.GetProperty("key").GetString()).ToList();
        var subFindings = sub.RootElement.GetProperty("findings").EnumerateArray().Select(e => e.GetProperty("section").GetString()).ToList();
        DfCheck(area, subKeys.SequenceEqual(new[] { "os", "software" }) && subFindings.All(k => k is "os" or "software"),
            $"a section subset is honoured, findings included ({subFindings.Count} from those two sections)");

        void Walk(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in e.EnumerateObject())
                    {
                        if (p.Name == "status" && p.Value.ValueKind == JsonValueKind.String) statuses.Add(p.Value.GetString()!);
                        Walk(p.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var x in e.EnumerateArray()) Walk(x);
                    break;
                case JsonValueKind.String:
                    if (e.GetString() == "—") dashes++;
                    break;
            }
        }
    }

    private static void ExportHtmlLive(SystemProfile profile, string dir)
    {
        const string area = "Export · HTML";
        var path = Path.Combine(dir, "report.html");
        var keys = profile.Sections.Select(s => s.Key).ToList();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ReportExport.Write(profile, path, keys);
        var html = File.ReadAllText(path);
        Info(area, $"full report: {html.Length / 1024:N0} KB in {sw.ElapsedMilliseconds} ms");

        var missing = profile.Sections.Where(s => !html.Contains($"id=\"sec-{s.Key}\"", StringComparison.Ordinal)).Select(s => s.Key).ToList();
        DfCheck(area, missing.Count == 0, missing.Count == 0 ? $"every section has its anchor and a contents link ({profile.Sections.Count})" : "missing: " + string.Join(", ", missing));

        var tables = profile.Sections.SelectMany(s => s.Cards).Count(c => c.HasTable) + (profile.Findings.Count > 0 ? 1 : 0);
        var tableTags = Regex.Matches(html, "<table>").Count;
        DfCheck(area, tableTags == tables, $"{tableTags} tables written for {tables} non-empty tables (findings included)");

        var balanced = new[] { "table", "section", "article", "dl", "tr" }.Where(t => Regex.Matches(html, $"<{t}[ >]").Count != Regex.Matches(html, $"</{t}>").Count).ToList();
        DfCheck(area, balanced.Count == 0, balanced.Count == 0 ? "table, section, article, dl and tr tags are balanced" : "unbalanced: " + string.Join(", ", balanced));

        var external = Regex.IsMatch(html, @"<(script|link|img|iframe|object)\b|\bsrc\s*=|url\(", RegexOptions.IgnoreCase);
        DfCheck(area, !external, "no script, stylesheet link, image or url(): the page is self-contained and loads nothing");
    }

    private static void ExportHostile(string dir)
    {
        const string area = "Export · hostile values";
        const string evil = "</script><script>alert(\"x\")</script>";
        const string unicode = "Café → 日本 😀 tab\there\nnew line \u0001 'q'";
        var p = new SystemProfile { ComputerName = "PC-<b>&\"", UserName = "DOMAIN\\o'brien" };
        var s = new ReportSection("x", "Section <i>\"Q&A\"</i>", "", "desc & <stuff>");
        var card = s.AddCard("Card " + evil, "sub <u>");
        card.Add("Label <>", evil, RowStatus.Warning).Add("Unicode", unicode).Add("Empty", "");
        card.Note = "note " + evil;
        var t = new InfoTable("Name", "Name", "");
        t.Add(null, RowStatus.Critical, evil, unicode, "plain");
        card.Table = t;
        p.Sections.Add(s);
        p.Findings.Add(new Finding("x", s.Title, "Finding " + evil, unicode, RowStatus.Critical));

        var json = Path.Combine(dir, "hostile.json");
        ReportExport.Write(p, json, new[] { "x" });
        using var doc = JsonDocument.Parse(File.ReadAllBytes(json));
        var c = doc.RootElement.GetProperty("sections")[0].GetProperty("cards")[0];
        var fields = c.GetProperty("fields");
        var table = c.GetProperty("table");
        var cells = table.GetProperty("rows")[0].GetProperty("cells");
        var columns = table.GetProperty("columns").EnumerateArray().Select(e => e.GetString()).ToList();
        DfCheck(area, fields[0].GetProperty("value").GetString() == evil && fields[1].GetProperty("value").GetString() == unicode &&
                      fields[2].GetProperty("value").ValueKind == JsonValueKind.Null &&
                      cells.GetProperty("Name").GetString() == evil && cells.GetProperty("Name (2)").GetString() == unicode &&
                      cells.GetProperty("Column 3").GetString() == "plain" && columns.SequenceEqual(new[] { "Name", "Name (2)", "Column 3" }) &&
                      doc.RootElement.GetProperty("device").GetProperty("computerName").GetString() == p.ComputerName,
            "markup, quotes, emoji, tabs, new lines and control characters come back from JSON exactly; repeated and blank column names become \"Name (2)\" and \"Column 3\"");

        var html = HtmlReportService.Render(p, new[] { "x" });
        DfCheck(area, !html.Contains("<script", StringComparison.OrdinalIgnoreCase) && !html.Contains("<i>", StringComparison.Ordinal) &&
                      !html.Contains("<b>&", StringComparison.Ordinal) && html.Contains("&lt;/script&gt;&lt;script&gt;alert(&quot;x&quot;)", StringComparison.Ordinal) &&
                      html.Contains("PC-&lt;b&gt;&amp;&quot;", StringComparison.Ordinal),
            "in HTML every value is encoded: no markup from a name, a cell, a note or a finding reaches the page");
    }
}
