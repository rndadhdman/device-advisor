using System.Globalization;
using DeviceAdvisor.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace DeviceAdvisor.Services;

/// <summary>Renders the SystemProfile into a styled PDF using QuestPDF.</summary>
public static class PdfReportService
{
    private const string Accent = "#0078D4";
    private const string AccentDark = "#004E8C";
    private const string AccentDeep = "#00335C";
    private const string Ink = "#242424";
    private const string Muted = "#605E5C";
    private const string Faint = "#8A8886";
    private const string Line = "#E1DFDD";
    private const string Panel = "#F3F2F1";
    private const string PanelSoft = "#FAF9F8";
    private const string Good = "#107C10";
    private const string Warning = "#C19C00";
    private const string WarningText = "#8A6D00";
    private const string Critical = "#D13438";
    private const string Info = "#0078D4";
    private const string Font = "Segoe UI";

    public static void Export(SystemProfile profile, string path, IReadOnlyCollection<string> sectionKeys)
    {
        var sections = profile.Sections.Where(s => sectionKeys.Contains(s.Key)).ToList();

        Document.Create(container =>
        {
            // ---------- Cover ----------
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(0);
                page.PageColor(Colors.White);
                page.DefaultTextStyle(x => x.FontFamily(Font).FontSize(10).FontColor(Ink));
                page.Content().Element(c => ComposeCover(c, profile, sections));
            });

            // ---------- Body ----------
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.MarginHorizontal(42);
                page.MarginTop(34);
                page.MarginBottom(34);
                page.PageColor(Colors.White);
                page.DefaultTextStyle(x => x.FontFamily(Font).FontSize(9).FontColor(Ink).LineHeight(1.25f));

                page.Header().Element(c => ComposeHeader(c, profile));
                page.Footer().Element(c => ComposeFooter(c, profile));
                page.Content().Column(col =>
                {
                    col.Item().Element(c => ComposeContents(c, sections));
                    col.Item().PageBreak();
                    col.Item().Element(c => ComposeEssentialsAndFindings(c, profile, sections));

                    foreach (var section in sections)
                    {
                        col.Item().PageBreak();
                        col.Item().Element(c => ComposeSection(c, section));
                    }
                });
            });
        }).GeneratePdf(path);
    }

    // =====================================================================
    // Cover
    // =====================================================================
    private static void ComposeCover(IContainer container, SystemProfile p, List<ReportSection> sections)
    {
        container.Extend().Layers(layers =>
        {
            layers.Layer().AlignBottom().PaddingHorizontal(48).PaddingBottom(34).Row(r =>
            {
                r.RelativeItem().Text("This report contains hardware identifiers, product keys and account names. Handle as confidential.").FontSize(7.5f).FontColor(Faint);
                r.AutoItem().Text("Device Advisor 1.0").FontSize(7.5f).FontColor(Faint);
            });

            layers.PrimaryLayer().Element(c => ComposeCoverBody(c, p, sections));
        });
    }

    private static void ComposeCoverBody(IContainer container, SystemProfile p, List<ReportSection> sections)
    {
        container.Column(col =>
        {
            col.Item().Background(AccentDeep).Height(300).Padding(48).Column(hero =>
            {
                hero.Item().Row(r =>
                {
                    r.ConstantItem(10).Height(28).Background(Accent);
                    r.ConstantItem(12);
                    r.RelativeItem().AlignMiddle().Text("DEVICE ADVISOR").FontSize(11).SemiBold().FontColor("#9CC9F0").LetterSpacing(0.15f);
                });
                hero.Item().PaddingTop(56).Text("Device audit report").FontSize(30).SemiBold().FontColor(Colors.White);
                hero.Item().PaddingTop(6).Text(p.ComputerName).FontSize(20).FontColor("#CFE6FA");
                hero.Item().PaddingTop(28).Text(t =>
                {
                    t.DefaultTextStyle(x => x.FontSize(10).FontColor("#BBD7F0"));
                    t.Span("Generated ").FontColor("#8FB8DD");
                    t.Span(p.GeneratedAt.ToString("dddd, d MMMM yyyy 'at' HH:mm", CultureInfo.InvariantCulture));
                    t.Span("   ·   ").FontColor("#8FB8DD");
                    t.Span("By ").FontColor("#8FB8DD");
                    t.Span(p.UserName);
                    t.Span("   ·   ").FontColor("#8FB8DD");
                    t.Span(p.IsElevated ? "Administrator scan" : "Standard user scan");
                });
            });

            col.Item().Padding(48).Column(body =>
            {
                body.Item().Text("At a glance").FontSize(12).SemiBold().FontColor(AccentDark);
                body.Item().PaddingTop(10).Row(r =>
                {
                    r.Spacing(12);
                    r.RelativeItem().Element(c => StatTile(c, "Operating system", Join(p.OsName, p.OsVersion), "Build " + p.OsBuild));
                    r.RelativeItem().Element(c => StatTile(c, "Device", Join(p.Manufacturer, p.Model), p.SerialNumber.Length > 0 ? "S/N " + p.SerialNumber : ""));
                    r.RelativeItem().Element(c => StatTile(c, "Processor", p.Processor, p.Memory.Length > 0 ? p.Memory + " memory" : ""));
                });
                body.Item().PaddingTop(12).Row(r =>
                {
                    r.Spacing(12);
                    r.RelativeItem().Element(c => ScoreTile(c, p));
                    r.RelativeItem().Element(c => StatTile(c, "Installed software", p.SoftwareCount.ToString(CultureInfo.InvariantCulture), "applications and Store apps"));
                    r.RelativeItem().Element(c => StatTile(c, "Windows Update", p.LastUpdateInstalled is null ? "Unknown" : Fmt.DaysAgo(p.LastUpdateInstalled), p.LastUpdateInstalled is null ? "" : "last installed " + Fmt.Date(p.LastUpdateInstalled)));
                });

                var critical = p.Findings.Count(f => f.Severity == RowStatus.Critical);
                var warnings = p.Findings.Count(f => f.Severity == RowStatus.Warning);
                body.Item().PaddingTop(26).Text("Findings").FontSize(12).SemiBold().FontColor(AccentDark);
                body.Item().PaddingTop(8).Row(r =>
                {
                    r.Spacing(10);
                    r.AutoItem().Element(c => Pill(c, critical + " critical", critical > 0 ? Critical : Faint));
                    r.AutoItem().Element(c => Pill(c, warnings + " warnings", warnings > 0 ? Warning : Faint));
                    r.AutoItem().Element(c => Pill(c, sections.Count + " sections", Accent));
                    r.RelativeItem();
                });

                body.Item().PaddingTop(26).Text("Report contents").FontSize(12).SemiBold().FontColor(AccentDark);
                body.Item().PaddingTop(8).Text(string.Join("  ·  ", sections.Select(s => s.Title))).FontSize(9).FontColor(Muted).LineHeight(1.5f);
            });
        });
    }

    private static void StatTile(IContainer c, string label, string value, string sub)
    {
        c.Background(PanelSoft).Border(1).BorderColor(Line).Padding(14).MinHeight(78).Column(col =>
        {
            col.Item().Text(label.ToUpperInvariant()).FontSize(7.5f).SemiBold().FontColor(Muted).LetterSpacing(0.08f);
            col.Item().PaddingTop(6).Text(value.Length == 0 ? "—" : value).FontSize(11).SemiBold().FontColor(Ink);
            if (sub.Length > 0) col.Item().PaddingTop(3).Text(sub).FontSize(8).FontColor(Muted);
        });
    }

    private static void ScoreTile(IContainer c, SystemProfile p)
    {
        var color = p.SecurityScore >= 85 ? Good : p.SecurityScore >= 60 ? Warning : Critical;
        c.Background(PanelSoft).Border(1).BorderColor(Line).Padding(14).MinHeight(78).Row(r =>
        {
            r.RelativeItem().Column(col =>
            {
                col.Item().Text("SECURITY SCORE").FontSize(7.5f).SemiBold().FontColor(Muted).LetterSpacing(0.08f);
                col.Item().PaddingTop(6).Text(p.SecurityScore + "%").FontSize(20).SemiBold().FontColor(color);
                col.Item().PaddingTop(2).Text($"{p.SecurityChecksPassed} of {p.SecurityChecksTotal} checks passed").FontSize(8).FontColor(Muted);
            });
            r.ConstantItem(6).Background(color);
        });
    }

    private static void Pill(IContainer c, string text, string color)
    {
        c.Background(color).PaddingVertical(4).PaddingHorizontal(10).Text(text).FontSize(8.5f).SemiBold().FontColor(Colors.White);
    }

    // =====================================================================
    // Header / footer
    // =====================================================================
    private static void ComposeHeader(IContainer c, SystemProfile p)
    {
        c.PaddingBottom(10).BorderBottom(1).BorderColor(Line).Row(r =>
        {
            r.RelativeItem().Text(t =>
            {
                t.Span("Device Advisor").FontSize(8.5f).SemiBold().FontColor(AccentDark);
                t.Span("  ·  Device audit report").FontSize(8.5f).FontColor(Muted);
            });
            r.RelativeItem().AlignRight().Text(p.ComputerName + "  ·  " + p.GeneratedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).FontSize(8.5f).FontColor(Muted);
        });
    }

    private static void ComposeFooter(IContainer c, SystemProfile p)
    {
        c.PaddingTop(8).BorderTop(1).BorderColor(Line).Row(r =>
        {
            r.RelativeItem().Text("Confidential — contains device identifiers and account details").FontSize(7.5f).FontColor(Faint);
            r.RelativeItem().AlignRight().Text(t =>
            {
                t.DefaultTextStyle(x => x.FontSize(7.5f).FontColor(Faint));
                t.Span("Page ");
                t.CurrentPageNumber();
                t.Span(" of ");
                t.TotalPages();
            });
        });
    }

    // =====================================================================
    // Contents & findings
    // =====================================================================
    private static void ComposeContents(IContainer c, List<ReportSection> sections)
    {
        c.Column(col =>
        {
            col.Item().Element(x => PageTitle(x, "Contents", "Sections included in this report"));
            col.Item().PaddingTop(14).Column(list =>
            {
                list.Item().SectionLink("findings").PaddingVertical(6).BorderBottom(1).BorderColor(Line).Row(r =>
                {
                    r.RelativeItem().Text("Essentials and summary of findings").FontSize(10).SemiBold().FontColor(Ink);
                    r.AutoItem().Text(t =>
                    {
                        t.DefaultTextStyle(x => x.FontSize(10).FontColor(Muted));
                        t.BeginPageNumberOfSection("findings");
                    });
                });
                var n = 1;
                foreach (var s in sections)
                {
                    var key = s.Key;
                    list.Item().SectionLink(key).PaddingVertical(6).BorderBottom(1).BorderColor(Line).Row(r =>
                    {
                        r.ConstantItem(24).Text(n.ToString(CultureInfo.InvariantCulture)).FontSize(10).FontColor(Accent).SemiBold();
                        r.RelativeItem().Column(cc =>
                        {
                            cc.Item().Text(s.Title).FontSize(10).SemiBold().FontColor(Ink);
                            if (s.Description.Length > 0) cc.Item().Text(s.Description).FontSize(8).FontColor(Muted);
                        });
                        r.AutoItem().AlignMiddle().Text(t =>
                        {
                            t.DefaultTextStyle(x => x.FontSize(10).FontColor(Muted));
                            t.BeginPageNumberOfSection(key);
                        });
                    });
                    n++;
                }
            });
        });
    }

    private static void ComposeEssentialsAndFindings(IContainer c, SystemProfile p, List<ReportSection> sections)
    {
        c.Section("findings").Column(col =>
        {
            col.Item().Element(x => PageTitle(x, "Essentials", "Key facts about this device"));
            col.Item().PaddingTop(12).Border(1).BorderColor(Line).Padding(10).Element(x => EssentialsTable(x, new[]
            {
                new InfoRow("Computer name", p.ComputerName),
                new InfoRow("Operating system", Join(p.OsName, p.OsVersion) + " (build " + p.OsBuild + ")"),
                new InfoRow("Domain / workgroup", p.Domain),
                new InfoRow("Manufacturer", p.Manufacturer),
                new InfoRow("Model", p.Model),
                new InfoRow("Serial number", p.SerialNumber),
                new InfoRow("Processor", p.Processor),
                new InfoRow("Memory", p.Memory),
                new InfoRow("Storage", p.Storage),
                new InfoRow("Primary IP address", p.PrimaryIp),
                new InfoRow("BIOS version", p.BiosVersion),
                new InfoRow("Last boot", p.LastBoot + (p.Uptime.Length > 0 ? " (up " + p.Uptime + ")" : "")),
                new InfoRow("Scanned by", p.UserName),
                new InfoRow("Scan duration", Fmt.Duration(p.Duration))
            }));

            var keys = sections.Select(s => s.Key).ToHashSet();
            var findings = p.Findings.Where(f => keys.Contains(f.SectionKey)).ToList();

            col.Item().PaddingTop(26).Element(x => PageTitle(x, "Summary of findings", "Items that need attention, most severe first"));
            if (findings.Count == 0)
            {
                col.Item().PaddingTop(14).Background(PanelSoft).Border(1).BorderColor(Line).Padding(14)
                    .Text("No warnings or critical findings were recorded in the selected sections.").FontSize(10).FontColor(Good);
                return;
            }

            col.Item().PaddingTop(14).Table(table =>
            {
                table.ColumnsDefinition(cd =>
                {
                    cd.ConstantColumn(64);
                    cd.RelativeColumn(1.1f);
                    cd.RelativeColumn(2.0f);
                    cd.RelativeColumn(2.8f);
                });
                table.Header(h =>
                {
                    h.Cell().Element(HeaderCell).Text("Severity");
                    h.Cell().Element(HeaderCell).Text("Area");
                    h.Cell().Element(HeaderCell).Text("Item");
                    h.Cell().Element(HeaderCell).Text("Detail");
                });
                foreach (var f in findings)
                {
                    var color = f.Severity == RowStatus.Critical ? Critical : WarningText;
                    table.Cell().Element(BodyCell).Row(r =>
                    {
                        r.AutoItem().AlignMiddle().PaddingRight(4).Element(x => Dot(x, f.Severity == RowStatus.Critical ? Critical : Warning));
                        r.RelativeItem().Text(f.Severity == RowStatus.Critical ? "Critical" : "Warning").SemiBold().FontColor(color);
                    });
                    table.Cell().Element(BodyCell).Text(f.SectionTitle).FontColor(Muted);
                    table.Cell().Element(BodyCell).Text(f.Title).SemiBold();
                    table.Cell().Element(BodyCell).Text(f.Detail);
                }
            });
        });
    }

    // =====================================================================
    // Sections
    // =====================================================================
    private static void ComposeSection(IContainer c, ReportSection s)
    {
        c.Section(s.Key).Column(col =>
        {
            col.Item().Element(x => PageTitle(x, s.Title, s.Description));
            col.Spacing(0);

            foreach (var card in s.Cards)
            {
                if (card.HasTable)
                {
                    col.Item().PaddingTop(14).Element(x => ComposeTableCard(x, card));
                }
                else
                {
                    col.Item().PaddingTop(14).ShowEntire().Element(x => ComposeRowsCard(x, card));
                }
            }
        });
    }

    private static void PageTitle(IContainer c, string title, string subtitle)
    {
        c.Column(col =>
        {
            col.Item().Row(r =>
            {
                r.ConstantItem(4).Background(Accent);
                r.ConstantItem(10);
                r.RelativeItem().Column(t =>
                {
                    t.Item().Text(title).FontSize(18).SemiBold().FontColor(AccentDeep);
                    if (subtitle.Length > 0) t.Item().PaddingTop(2).Text(subtitle).FontSize(9).FontColor(Muted);
                });
            });
        });
    }

    private static void CardHeader(IContainer c, InfoCard card)
    {
        c.Background(Panel).PaddingVertical(6).PaddingHorizontal(10).Row(r =>
        {
            r.RelativeItem().Column(col =>
            {
                col.Item().Text(card.Title).FontSize(10.5f).SemiBold().FontColor(Ink);
                if (card.HasSubtitle) col.Item().Text(card.Subtitle!).FontSize(8).FontColor(Muted);
            });
            if (card.HasStatus)
            {
                r.AutoItem().AlignMiddle().Row(sr =>
                {
                    sr.AutoItem().AlignMiddle().PaddingRight(4).Element(x => Dot(x, StatusColor(card.Status)));
                    sr.AutoItem().Text(card.StatusText ?? card.Status.ToString()).FontSize(8.5f).SemiBold().FontColor(StatusTextColor(card.Status));
                });
            }
        });
    }

    private static void ComposeRowsCard(IContainer c, InfoCard card)
    {
        c.Border(1).BorderColor(Line).Column(col =>
        {
            col.Item().Element(x => CardHeader(x, card));
            if (card.HasRows) col.Item().Padding(10).Element(x => EssentialsTable(x, card.Rows));
            if (card.HasNote) col.Item().PaddingHorizontal(10).PaddingBottom(8).Text(card.Note!).FontSize(7.5f).Italic().FontColor(Muted);
        });
    }

    private static void ComposeTableCard(IContainer c, InfoCard card)
    {
        c.Column(col =>
        {
            col.Item().EnsureSpace(90).Column(top =>
            {
                top.Item().Border(1).BorderColor(Line).Column(inner =>
                {
                    inner.Item().Element(x => CardHeader(x, card));
                    if (card.HasRows) inner.Item().Padding(10).Element(x => EssentialsTable(x, card.Rows));
                });
            });
            col.Item().Element(x => DataTable(x, card.Table!));
            if (card.HasNote) col.Item().PaddingTop(4).Text(card.Note!).FontSize(7.5f).Italic().FontColor(Muted);
        });
    }

    private static void EssentialsTable(IContainer c, IReadOnlyList<InfoRow> rows)
    {
        var left = rows.Take((rows.Count + 1) / 2).ToList();
        var right = rows.Skip((rows.Count + 1) / 2).ToList();

        c.Table(table =>
        {
            table.ColumnsDefinition(cd =>
            {
                cd.RelativeColumn(1.05f);
                cd.RelativeColumn(1.55f);
                cd.ConstantColumn(14);
                cd.RelativeColumn(1.05f);
                cd.RelativeColumn(1.55f);
            });

            for (var i = 0; i < left.Count; i++)
            {
                RowCells(table, left[i]);
                table.Cell().Text("");
                if (i < right.Count) RowCells(table, right[i]);
                else
                {
                    table.Cell().Text("");
                    table.Cell().Text("");
                }
            }
        });
    }

    private static void RowCells(TableDescriptor table, InfoRow row)
    {
        table.Cell().PaddingVertical(2.5f).PaddingRight(6).Text(row.Label).FontSize(8.5f).FontColor(Muted).WrapAnywhere();
        table.Cell().PaddingVertical(2.5f).Row(r =>
        {
            if (row.HasStatus) r.AutoItem().AlignMiddle().PaddingRight(4).Element(x => Dot(x, StatusColor(row.Status)));
            // A registry path, a device object or a long file name is one unbreakable word; without WrapAnywhere
            // QuestPDF refuses the whole layout rather than breaking it.
            var span = r.RelativeItem().Text(row.Value).FontSize(8.5f).FontColor(row.HasStatus ? StatusTextColor(row.Status) : Ink).WrapAnywhere();
            if (row.Status == RowStatus.Critical) span.SemiBold();
        });
    }

    internal static float FontSizeFor(InfoTable t) => t.Columns.Count >= 7 ? 7.2f : t.Columns.Count >= 5 ? 7.8f : 8.5f;

    /// <summary>Width of the page area a data table is laid out in, in points (A4 portrait less the page margins).</summary>
    internal const double TableWidthPoints = 515;

    /// <summary>Horizontal padding BodyCell adds inside every cell, in points.</summary>
    internal const double CellPaddingPoints = 12;

    /// <summary>
    /// The relative column widths the table will actually be laid out with. Shared with --selftest, which measures
    /// every table in the profile against it so a column can never be squeezed narrower than its own padding.
    /// </summary>
    internal static double[] ColumnWeights(InfoTable t)
    {
        var weights = t.ColumnWeights is { Length: > 0 } && t.ColumnWeights.Length == t.Columns.Count
            ? t.ColumnWeights.ToArray()
            : Enumerable.Repeat(1.0, t.Columns.Count).ToArray();

        // The first column also carries the status dot, so a very narrow one leaves no room at all for its text and
        // QuestPDF rejects the layout outright. Give it at least 8% of the table.
        if (t.Rows.Any(r => r.Status != RowStatus.None))
        {
            var total = weights.Sum();
            var minimum = total * 0.08;
            if (weights[0] < minimum)
            {
                var rest = total - weights[0];
                var scale = rest > 0 ? (total - minimum) / rest : 1;
                weights[0] = minimum;
                for (var i = 1; i < weights.Length; i++) weights[i] *= scale;
            }
        }
        return weights;
    }

    /// <summary>Points each column gets, so the narrowest can be checked against what a cell needs to render at all.</summary>
    internal static double[] ColumnPoints(InfoTable t)
    {
        var weights = ColumnWeights(t);
        var total = weights.Sum();
        return total <= 0 ? weights : weights.Select(w => w / total * TableWidthPoints).ToArray();
    }

    private static void DataTable(IContainer c, InfoTable t)
    {
        var weights = ColumnWeights(t);
        var fontSize = FontSizeFor(t);

        c.Border(1).BorderColor(Line).Table(table =>
        {
            table.ColumnsDefinition(cd =>
            {
                foreach (var w in weights) cd.RelativeColumn((float)w);
            });

            table.Header(h =>
            {
                foreach (var col in t.Columns)
                    h.Cell().Element(HeaderCell).Text(col).FontSize(fontSize).WrapAnywhere();
            });

            var index = 0;
            foreach (var row in t.Rows)
            {
                var zebra = index % 2 == 1;
                var status = row.Status;
                for (var i = 0; i < row.Cells.Length; i++)
                {
                    var cell = table.Cell().Element(x => BodyCell(x, zebra));
                    if (i == 0 && status != RowStatus.None)
                    {
                        cell.Row(r =>
                        {
                            r.AutoItem().AlignMiddle().PaddingRight(4).Element(x => Dot(x, StatusColor(status)));
                            // WrapAnywhere: a long path or file name is one unbreakable word, and without this
                            // QuestPDF refuses the layout with "conflicting size constraints" instead of wrapping it.
                            var span = r.RelativeItem().Text(row.Cells[i]).FontSize(fontSize).FontColor(StatusTextColor(status)).WrapAnywhere();
                            if (status == RowStatus.Critical) span.SemiBold();
                        });
                    }
                    else
                    {
                        cell.Text(row.Cells[i]).FontSize(fontSize).WrapAnywhere();
                    }
                }
                index++;
            }
        });
    }

    private static IContainer HeaderCell(IContainer c) =>
        c.Background(Panel).BorderBottom(1).BorderColor(Line).PaddingVertical(5).PaddingHorizontal(6)
            .DefaultTextStyle(x => x.SemiBold().FontColor(AccentDeep));

    private static IContainer BodyCell(IContainer c) => BodyCell(c, false);

    private static IContainer BodyCell(IContainer c, bool zebra) =>
        c.Background(zebra ? PanelSoft : Colors.White).BorderBottom(0.5f).BorderColor(Line).PaddingVertical(3.5f).PaddingHorizontal(6);

    private static void Dot(IContainer c, string color)
    {
        c.Width(6).Height(6).Svg($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"6\" height=\"6\" viewBox=\"0 0 6 6\"><circle cx=\"3\" cy=\"3\" r=\"3\" fill=\"{color}\"/></svg>");
    }

    private static string StatusColor(RowStatus s) => s switch
    {
        RowStatus.Good => Good,
        RowStatus.Warning => Warning,
        RowStatus.Critical => Critical,
        RowStatus.Info => Info,
        _ => Faint
    };

    private static string StatusTextColor(RowStatus s) => s switch
    {
        RowStatus.Good => Good,
        RowStatus.Warning => WarningText,
        RowStatus.Critical => Critical,
        RowStatus.Info => Info,
        _ => Ink
    };

    private static string Join(params string[] parts) => string.Join(" ", parts.Where(x => !string.IsNullOrWhiteSpace(x)));
}
