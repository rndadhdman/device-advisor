using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>
/// The report as one self-contained web page, the way Belarc Advisor delivers its own: the cover facts, a summary of
/// findings, a contents list and every selected section with its cards and tables. Styles are inline, there is no
/// script and nothing is loaded from anywhere, so the file can be mailed, archived or opened offline as it is. It
/// follows the reader's light or dark setting and prints cleanly. Every value is HTML-encoded.
/// </summary>
public static class HtmlReportService
{
    public static void Export(SystemProfile profile, string path, IReadOnlyCollection<string> sectionKeys) =>
        File.WriteAllText(path, Render(profile, sectionKeys), new UTF8Encoding(false));

    public static string Render(SystemProfile p, IReadOnlyCollection<string> sectionKeys)
    {
        var sections = p.Sections.Where(s => sectionKeys.Contains(s.Key)).ToList();
        var keys = sections.Select(s => s.Key).ToHashSet();
        var findings = p.Findings.Where(f => keys.Contains(f.SectionKey)).ToList();
        var critical = findings.Count(f => f.Severity == RowStatus.Critical);
        var warnings = findings.Count(f => f.Severity == RowStatus.Warning);
        var generated = p.GeneratedAt.ToString("dddd, d MMMM yyyy 'at' HH:mm", CultureInfo.InvariantCulture);

        var h = new StringBuilder(256 * 1024);
        h.Append("<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n")
         .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n")
         .Append("<meta name=\"generator\" content=\"Device Advisor ").Append(E(JsonReportService.Version)).Append("\">\n")
         .Append("<title>").Append(E(p.ComputerName)).Append(" · Device audit report</title>\n<style>").Append(Css).Append("</style>\n</head>\n<body>\n");

        // ---- cover
        h.Append("<header class=\"hero\"><div class=\"wrap\">")
         .Append("<div class=\"brand\">DEVICE ADVISOR</div>")
         .Append("<h1>Device audit report</h1>")
         .Append("<div class=\"host\">").Append(E(p.ComputerName)).Append("</div>")
         .Append("<div class=\"meta\">Generated ").Append(E(generated)).Append(" · by ").Append(E(p.UserName)).Append(" · ")
         .Append(p.IsElevated ? "Administrator scan" : "Standard user scan").Append("</div>")
         .Append("</div></header>\n<main class=\"wrap\">\n");
        h.Append("<p class=\"confidential\">This report contains hardware identifiers, product keys and account names. Handle as confidential.</p>\n");

        h.Append("<section class=\"glance\"><h2>At a glance</h2><div class=\"tiles\">");
        Tile(h, "Operating system", Fmt.Join(p.OsName, p.OsVersion), p.OsBuild.Length > 0 ? "Build " + p.OsBuild : "");
        Tile(h, "Device", Fmt.Join(p.Manufacturer, p.Model), p.SerialNumber.Length > 0 ? "S/N " + p.SerialNumber : "");
        Tile(h, "Processor", p.Processor, p.Memory.Length > 0 ? p.Memory + " memory" : "");
        var scoreClass = p.SecurityScore >= 85 ? "good" : p.SecurityScore >= 60 ? "warning" : "critical";
        h.Append("<div class=\"tile score s-").Append(scoreClass).Append("\"><div class=\"label\">Security score</div><div class=\"value big\">")
         .Append(p.SecurityScore).Append("%</div><div class=\"sub\">").Append(p.SecurityChecksPassed).Append(" of ").Append(p.SecurityChecksTotal)
         .Append(" checks passed</div></div>");
        Tile(h, "Installed software", p.SoftwareCount.ToString(CultureInfo.InvariantCulture), "applications and Store apps");
        Tile(h, "Windows Update", p.LastUpdateInstalled is null ? "Unknown" : Fmt.DaysAgo(p.LastUpdateInstalled),
            p.LastUpdateInstalled is null ? "" : "last installed " + Fmt.Date(p.LastUpdateInstalled));
        h.Append("</div>");
        h.Append("<div class=\"pills\"><span class=\"pill ").Append(critical > 0 ? "s-critical" : "muted").Append("\">").Append(critical).Append(" critical</span>")
         .Append("<span class=\"pill ").Append(warnings > 0 ? "s-warning" : "muted").Append("\">").Append(warnings).Append(" warnings</span>")
         .Append("<span class=\"pill s-info\">").Append(sections.Count).Append(" sections</span></div></section>\n");

        // ---- contents
        h.Append("<nav class=\"toc\"><h2>Contents</h2><ol><li><a href=\"#findings\">Summary of findings</a></li>");
        foreach (var s in sections)
        {
            h.Append("<li><a href=\"#").Append(Anchor(s)).Append("\">").Append(E(s.Title)).Append("</a>");
            if (s.CriticalCount + s.WarningCount > 0)
                h.Append(" <span class=\"count s-").Append(s.CriticalCount > 0 ? "critical" : "warning").Append("\">").Append(s.CriticalCount + s.WarningCount).Append("</span>");
            if (s.Summary.Length > 0) h.Append("<span class=\"toc-sub\">").Append(E(s.Summary)).Append("</span>");
            h.Append("</li>");
        }
        h.Append("</ol></nav>\n");

        // ---- findings
        h.Append("<section id=\"findings\"><h2>Summary of findings</h2>");
        if (findings.Count == 0)
        {
            h.Append("<p class=\"ok\">No warnings or critical findings were recorded in the selected sections.</p>");
        }
        else
        {
            h.Append("<div class=\"scroll\"><table><thead><tr><th>Severity</th><th>Area</th><th>Item</th><th>Detail</th></tr></thead><tbody>");
            foreach (var f in findings)
            {
                var cls = JsonReportService.StatusName(f.Severity);
                h.Append("<tr class=\"r-").Append(cls).Append("\"><td><span class=\"dot s-").Append(cls).Append("\"></span>")
                 .Append(f.Severity == RowStatus.Critical ? "Critical" : "Warning").Append("</td><td><a href=\"#sec-").Append(E(f.SectionKey)).Append("\">")
                 .Append(E(f.SectionTitle)).Append("</a></td><td>").Append(E(f.Title)).Append("</td><td>").Append(E(f.Detail)).Append("</td></tr>");
            }
            h.Append("</tbody></table></div>");
        }
        h.Append("</section>\n");

        // ---- sections
        foreach (var s in sections) Section(h, s);

        h.Append("</main>\n<footer class=\"wrap\">Device Advisor ").Append(E(JsonReportService.Version)).Append(" · ").Append(E(p.ComputerName))
         .Append(" · ").Append(E(p.GeneratedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)))
         .Append(" · Confidential: contains device identifiers and account details</footer>\n</body>\n</html>\n");
        return h.ToString();
    }

    private static void Tile(StringBuilder h, string label, string value, string sub)
    {
        h.Append("<div class=\"tile\"><div class=\"label\">").Append(E(label)).Append("</div><div class=\"value\">")
         .Append(E(value.Length == 0 ? "—" : value)).Append("</div>");
        if (sub.Length > 0) h.Append("<div class=\"sub\">").Append(E(sub)).Append("</div>");
        h.Append("</div>");
    }

    private static void Section(StringBuilder h, ReportSection s)
    {
        h.Append("<section class=\"section\" id=\"").Append(Anchor(s)).Append("\"><h2>").Append(E(s.Title)).Append("</h2>");
        if (s.Description.Length > 0) h.Append("<p class=\"desc\">").Append(E(s.Description)).Append("</p>");
        if (s.Error is not null) h.Append("<p class=\"error\">Collection failed: ").Append(E(s.Error)).Append("</p>");
        foreach (var card in s.Cards)
        {
            if (!card.HasRows && !card.HasTable && !card.HasNote) continue;
            h.Append("<article class=\"card\"><h3>").Append(E(card.Title));
            if (card.HasStatus) h.Append(" <span class=\"pill s-").Append(JsonReportService.StatusName(card.Status)).Append("\">").Append(E(card.StatusText ?? card.Status.ToString())).Append("</span>");
            h.Append("</h3>");
            if (card.HasSubtitle) h.Append("<p class=\"sub\">").Append(E(card.Subtitle)).Append("</p>");
            if (card.HasRows)
            {
                h.Append("<dl class=\"fields\">");
                foreach (var r in card.Rows)
                {
                    h.Append("<div").Append(r.HasStatus ? " class=\"r-" + JsonReportService.StatusName(r.Status) + "\"" : "").Append("><dt>").Append(E(r.Label)).Append("</dt><dd>");
                    if (r.HasStatus) h.Append("<span class=\"dot s-").Append(JsonReportService.StatusName(r.Status)).Append("\"></span>");
                    h.Append(E(r.Value)).Append("</dd></div>");
                }
                h.Append("</dl>");
            }
            if (card.HasTable) Table(h, card.Table!);
            if (card.HasNote) h.Append("<p class=\"note\">").Append(E(card.Note)).Append("</p>");
            h.Append("</article>");
        }
        h.Append("</section>\n");
    }

    private static void Table(StringBuilder h, InfoTable t)
    {
        var flagged = t.Rows.Any(r => r.Status != RowStatus.None);
        h.Append("<div class=\"scroll\"><table><thead><tr>");
        if (flagged) h.Append("<th class=\"st\"></th>");
        foreach (var c in t.Columns) h.Append("<th>").Append(E(c)).Append("</th>");
        h.Append("</tr></thead><tbody>");
        foreach (var row in t.Rows)
        {
            var cls = JsonReportService.StatusName(row.Status);
            h.Append(row.Status == RowStatus.None ? "<tr>" : "<tr class=\"r-" + cls + "\">");
            if (flagged) h.Append("<td class=\"st\">").Append(row.Status == RowStatus.None ? "" : "<span class=\"dot s-" + cls + "\" title=\"" + cls + "\"></span>").Append("</td>");
            for (var i = 0; i < t.Columns.Count; i++) h.Append("<td>").Append(E(i < row.Cells.Length ? row.Cells[i] : "")).Append("</td>");
            h.Append("</tr>");
        }
        h.Append("</tbody></table></div>");
        if (t.Rows.Count > 0) h.Append("<p class=\"rows\">").Append(t.Rows.Count.ToString("N0", CultureInfo.InvariantCulture)).Append(" row(s)</p>");
    }

    private static string Anchor(ReportSection s) => "sec-" + E(s.Key);

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    private const string Css = """

:root{--bg:#f5f6f8;--panel:#fff;--soft:#f0f3f7;--ink:#1b1b1f;--muted:#5d6470;--faint:#8a919c;--line:#e1e4e9;--accent:#0f6cbd;--deep:#0c3b66;
--good:#107c10;--info:#0f6cbd;--warning:#b55a00;--critical:#c50f1f;--warn-bg:#fff6e5;--crit-bg:#fdecee;--info-bg:#eaf3fb;--good-bg:#edf7ed}
@media (prefers-color-scheme:dark){:root{--bg:#1b1c1f;--panel:#25262a;--soft:#2c2e33;--ink:#ececf0;--muted:#a9afb9;--faint:#7c838e;--line:#3a3d43;
--accent:#62abf5;--deep:#0b2a47;--good:#6ccb5f;--info:#62abf5;--warning:#f0a33a;--critical:#ff6b75;--warn-bg:#3a2e17;--crit-bg:#3d1d21;--info-bg:#18304a;--good-bg:#1d3320}}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--ink);font:14px/1.45 "Segoe UI",system-ui,-apple-system,sans-serif}
.wrap{max-width:1180px;margin:0 auto;padding:0 16px}
a{color:var(--accent);text-decoration:none}a:hover{text-decoration:underline}
.hero{background:var(--deep);color:#fff;padding:36px 0 30px}
.brand{font-size:12px;font-weight:600;letter-spacing:.15em;color:#9cc9f0;border-left:8px solid #0f6cbd;padding-left:10px}
.hero h1{margin:26px 0 4px;font-size:30px;font-weight:600}
.host{font-size:20px;color:#cfe6fa}.meta{margin-top:14px;font-size:13px;color:#bbd7f0}
.confidential{color:var(--faint);font-size:12px;margin:14px 0 0}
h2{font-size:20px;font-weight:600;margin:28px 0 10px}
h3{font-size:15px;font-weight:600;margin:0 0 4px}
.tiles{display:grid;grid-template-columns:repeat(auto-fit,minmax(220px,1fr));gap:12px}
.tile{background:var(--panel);border:1px solid var(--line);border-radius:6px;padding:14px;min-width:0}
.tile .label{font-size:11px;font-weight:600;letter-spacing:.08em;text-transform:uppercase;color:var(--muted)}
.tile .value{margin-top:6px;font-weight:600;overflow-wrap:anywhere}.tile .value.big{font-size:26px}
.tile.score{border-right:6px solid var(--c)}.tile.score .value{color:var(--c)}
.tile .sub{margin-top:3px;font-size:12px;color:var(--muted)}
.pills{margin-top:14px;display:flex;gap:8px;flex-wrap:wrap}
.pill{display:inline-block;padding:2px 10px;border-radius:999px;font-size:12px;font-weight:600;color:#fff;background:var(--c,var(--faint))}
.pill.muted{background:var(--faint)}
.s-good{--c:var(--good)}.s-info{--c:var(--info)}.s-warning{--c:var(--warning)}.s-critical{--c:var(--critical)}.s-none{--c:var(--faint)}
.toc ol{margin:0;padding-left:22px;columns:2 280px}.toc li{margin:3px 0;break-inside:avoid}
.toc-sub{display:block;font-size:12px;color:var(--muted)}
.count{display:inline-block;min-width:20px;text-align:center;border-radius:999px;font-size:11px;font-weight:600;color:#fff;background:var(--c);padding:0 6px}
.section{border-top:1px solid var(--line);margin-top:30px}
.desc{color:var(--muted);margin:-4px 0 12px}
.card{background:var(--panel);border:1px solid var(--line);border-radius:6px;padding:16px 18px;margin:12px 0}
.card .sub{color:var(--muted);font-size:13px;margin:0 0 10px}
.fields{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,420px),1fr));column-gap:28px;margin:8px 0 0}
.fields div{display:grid;grid-template-columns:minmax(120px,40%) 1fr;gap:12px;padding:5px 0;border-bottom:1px solid var(--line)}
.fields dt{color:var(--muted)}.fields dd{margin:0;overflow-wrap:anywhere;white-space:pre-line}
.scroll{overflow-x:auto;margin-top:8px;border:1px solid var(--line);border-radius:4px}
table{border-collapse:collapse;width:100%;font-size:13px}
th{position:sticky;top:0;background:var(--soft);text-align:left;font-weight:600;color:var(--muted);padding:7px 10px;border-bottom:1px solid var(--line);white-space:nowrap}
td{padding:6px 10px;border-bottom:1px solid var(--line);vertical-align:top;overflow-wrap:anywhere;min-width:60px;max-width:520px}
tbody tr:last-child td{border-bottom:0}
th.st,td.st{width:22px;min-width:22px;padding-right:0}
tr.r-warning td{background:var(--warn-bg)}tr.r-critical td{background:var(--crit-bg)}
.fields div.r-warning{background:var(--warn-bg)}.fields div.r-critical{background:var(--crit-bg)}
.dot{display:inline-block;width:9px;height:9px;border-radius:50%;background:var(--c);margin-right:7px;vertical-align:baseline}
.note{color:var(--muted);font-size:12.5px;font-style:italic;margin:10px 0 0}
.rows{color:var(--faint);font-size:12px;margin:4px 0 0}
.ok{color:var(--good)}.error{color:var(--critical)}
footer{color:var(--faint);font-size:12px;padding:30px 16px 40px}
@media print{body{background:#fff;color:#000;font-size:11px}.hero{background:#0c3b66;-webkit-print-color-adjust:exact;print-color-adjust:exact}
.card,.tile{break-inside:avoid-page;border-color:#ccc}.section{break-before:page;border:0}.scroll{overflow:visible;border:0}th{position:static}
tr{break-inside:avoid}a{color:inherit}}

""";
}
