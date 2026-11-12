using System.IO;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

public enum ReportFormat
{
    Pdf,
    Html,
    Json
}

/// <summary>Writes the report in the format the file name asks for: .html / .htm, .json, and PDF for anything else.</summary>
public static class ReportExport
{
    public static ReportFormat FormatFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => ReportFormat.Html,
        ".json" => ReportFormat.Json,
        _ => ReportFormat.Pdf
    };

    public static string Extension(ReportFormat format) => format switch
    {
        ReportFormat.Html => ".html",
        ReportFormat.Json => ".json",
        _ => ".pdf"
    };

    public static string Name(ReportFormat format) => format switch
    {
        ReportFormat.Html => "HTML",
        ReportFormat.Json => "JSON",
        _ => "PDF"
    };

    public static void Write(SystemProfile profile, string path, IReadOnlyCollection<string> sectionKeys)
    {
        switch (FormatFor(path))
        {
            case ReportFormat.Html:
                HtmlReportService.Export(profile, path, sectionKeys);
                break;
            case ReportFormat.Json:
                JsonReportService.Export(profile, path, sectionKeys);
                break;
            default:
                PdfReportService.Export(profile, path, sectionKeys);
                break;
        }
    }
}
