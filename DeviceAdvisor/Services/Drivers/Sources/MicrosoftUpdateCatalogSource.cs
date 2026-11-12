using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers.Sources;

/// <summary>
/// The Microsoft Update Catalog website as the universal fallback (verified 2026-11-11, no cookies or headers):
///   GET  https://www.catalog.update.microsoft.com/Search.aspx?q=&lt;hardware id&gt;          → results table, newest first
///   GET  https://www.catalog.update.microsoft.com/ScopedViewInline.aspx?updateid=&lt;guid&gt;  → "Supported Hardware IDs"
///   POST https://www.catalog.update.microsoft.com/DownloadDialog.aspx (updateIDs=[…])      → .cab URL + SHA-1 + SHA-256 (base64)
/// Many catalog entries target one PC maker's SUBSYS values, so a result is only offered when one of its supported
/// hardware ids equals one of the device's own ids. Bounded: at most 40 devices per scan (devices without a working
/// driver first, then chips no other source covers), three at a time, 25 s per request, no new device after 60 s and
/// a hard stop at 80 s (partial results are kept), and every answer cached by hardware id / update id.
/// </summary>
public sealed partial class MicrosoftUpdateCatalogSource : IDriverSource
{
    internal const string Base = "https://www.catalog.update.microsoft.com/";
    private const int MaxDevices = 40;
    private const int Concurrency = 3;
    private const int DetailsPerQuery = 4;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);      // no new device after this
    private static readonly TimeSpan HardStop = TimeSpan.FromSeconds(80);    // requests still running are cut off (the scan allows 90 s per source)

    public string Key => "msucatalog";
    public string Name => "Microsoft Update Catalog";

    public string Description =>
        "Searches the Microsoft Update Catalog by each device's hardware id and offers a driver only when the catalog lists that exact id; covers chips no maker source does (Realtek, MediaTek, Qualcomm, Synaptics …).";

    public int Priority => 50;

    public IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { "catalog.s.download.windowsupdate.com", ".download.windowsupdate.com", "catalog.update.microsoft.com" };

    public string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices) =>
        Candidates(devices).Count == 0 ? "No device with a hardware id to look up" : null;

    // ================================================================== which devices
    internal sealed record Lookup(string Key, List<string> Queries, List<DeviceRecord> Devices, int Rank);

    // Chip makers no dedicated source in Driver Finder covers.
    private static readonly HashSet<string> Uncovered = new(StringComparer.OrdinalIgnoreCase)
    {
        "10EC", "0BDA",           // Realtek
        "17CB", "168C", "0CF3",   // Qualcomm / Atheros
        "14C3", "0E8D",           // MediaTek
        "14E4", "0A5C",           // Broadcom
        "06CB", "04F3", "27C6",   // Synaptics, ELAN, Goodix
        "1B21", "1912", "1B4B",   // ASMedia, Renesas, Marvell
        "1217", "1179", "8564"    // O2 Micro, Toshiba, Transcend card readers
    };

    private static readonly string[] AcpiVendorPrefixes = { @"ACPI\ELAN", @"ACPI\SYNA", @"ACPI\GDIX", @"ACPI\MSFT0001", @"ACPI\QCOM", @"ACPI\INT34", @"ACPI\INTC", @"ACPI\AMDI", @"ACPI\RTK", @"ACPI\10EC" };

    /// <summary>The devices worth a catalog search, one entry per distinct id, most useful first, at most 40.</summary>
    internal static List<Lookup> Candidates(IReadOnlyList<DeviceRecord> devices)
    {
        var groups = new Dictionary<string, Lookup>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in devices)
        {
            if (!d.IsPresent || d.IsSystemPlumbing || d.HardwareIds.Count == 0) continue;
            if (d.Bus is DeviceBus.Software or DeviceBus.Display or DeviceBus.Hid or DeviceBus.Bluetooth or DeviceBus.Storage or DeviceBus.Printer) continue;
            var acpi = d.Bus == DeviceBus.Acpi && AcpiVendorPrefixes.Any(p => d.HardwareIds[0].StartsWith(p, StringComparison.OrdinalIgnoreCase));
            if (d.VendorId.Length == 0 && !acpi) continue;
            var queries = Queries(d);
            if (queries.Count == 0) continue;
            var rank = Rank(d);
            if (groups.TryGetValue(queries[0], out var g))
            {
                g.Devices.Add(d);
                if (rank < g.Rank) groups[queries[0]] = g with { Rank = rank };
            }
            else groups[queries[0]] = new Lookup(queries[0], queries, new List<DeviceRecord> { d }, rank);
        }
        return groups.Values.OrderBy(g => g.Rank).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Take(MaxDevices).ToList();
    }

    /// <summary>0 = no working driver, 1 = uncovered chip maker, 2 = maker driver from a covered vendor's minor device, 3 = the rest, 5 = GPUs other sources cover.</summary>
    private static int Rank(DeviceRecord d)
    {
        if (d.HasNoDriver || d.ProblemCode != 0) return 0;
        var v = d.VendorId.ToUpperInvariant();
        if (Uncovered.Contains(v) || d.Bus == DeviceBus.Acpi) return 1;
        var gpu = string.Equals(d.Class, "Display", StringComparison.OrdinalIgnoreCase);
        if (gpu && v is "10DE" or "1002" or "8086") return 5;
        if (v is "8086" && !(d.Class is "Net" or "Bluetooth")) return 2; // chipset / ME / serial IO: not in Intel's DSA feed
        if (d.IsInboxDriver && string.Equals(d.Class, "System", StringComparison.OrdinalIgnoreCase)) return 4; // PCI bridges on Windows' own driver
        return 3;
    }

    /// <summary>Search texts, most specific first: VEN&amp;DEV&amp;SUBSYS then VEN&amp;DEV (PCI, HD Audio), VID&amp;PID (USB), the first id elsewhere.</summary>
    internal static List<string> Queries(DeviceRecord d)
    {
        var first = d.HardwareIds[0].ToUpperInvariant();
        var list = new List<string>();
        var bus = first.Contains('\\') ? first[..first.IndexOf('\\')] : "";
        var parts = SourceKit.StripBus(first).Split('&');
        string Join(params string[] prefixes) =>
            bus + "\\" + string.Join("&", prefixes.Select(p => parts.FirstOrDefault(x => x.StartsWith(p, StringComparison.Ordinal))).Where(x => x is not null));
        switch (bus)
        {
            case "PCI":
                if (parts.Any(p => p.StartsWith("SUBSYS_", StringComparison.Ordinal)) && !parts.Any(p => p == "SUBSYS_00000000")) list.Add(Join("VEN_", "DEV_", "SUBSYS_"));
                list.Add(Join("VEN_", "DEV_"));
                break;
            case "HDAUDIO":
                if (parts.Any(p => p.StartsWith("SUBSYS_", StringComparison.Ordinal))) list.Add(Join("FUNC_", "VEN_", "DEV_", "SUBSYS_"));
                list.Add(Join("FUNC_", "VEN_", "DEV_"));
                break;
            case "USB":
                if (parts.Any(p => p.StartsWith("VID_", StringComparison.Ordinal)) && parts.Any(p => p.StartsWith("PID_", StringComparison.Ordinal)))
                    list.Add(Join("VID_", "PID_") + (parts.FirstOrDefault(p => p.StartsWith("MI_", StringComparison.Ordinal)) is { } mi ? "&" + mi : ""));
                break;
            default:
                list.Add(first);
                break;
        }
        return list.Where(q => q.Length > 4).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ================================================================== query
    public async Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct)
    {
        var lookups = Candidates(context.Devices);
        var sw = Stopwatch.StartNew();
        var offers = new List<DriverOffer>();
        var gate = new SemaphoreSlim(Concurrency);
        var state = new RunState();
        var endpoint = Base + "Search.aspx";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(HardStop);
        var work = deadline.Token;

        var tasks = lookups.Select(async l =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Quick to give up: past the budget, or three failures before any answer, the rest are skipped.
                if (sw.Elapsed > Budget || work.IsCancellationRequested || (Volatile.Read(ref state.Failures) >= 3 && Volatile.Read(ref state.Answers) == 0))
                {
                    Interlocked.Increment(ref state.Skipped);
                    return;
                }
                context.Progress?.Report($"Searching the catalog for {l.Devices[0].Name}…");
                var offer = await LookupAsync(l, context, state, ct, work).ConfigureAwait(false);
                if (offer is not null)
                    lock (offers) offers.Add(offer);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        gate.Dispose();

        SourceKit.KeepAllowed(offers, AllowedDownloadHosts);
        ct.ThrowIfCancellationRequested();
        if (state.Answers == 0 && state.Failures > 0)
            return DriverSourceResult.Failed(this, "The Microsoft Update Catalog did not answer: " + state.LastError, endpoint);
        var text = $"Searched {lookups.Count - state.Skipped} of {lookups.Count} device id(s); {offers.Count} exact match(es)" +
                   (state.Failures > 0 ? $"; {state.Failures} request(s) failed ({state.LastError})" : "") +
                   (state.Skipped + state.CutOff > 0 ? $"; {state.Skipped + state.CutOff} not finished within the time budget" : "");
        Log.Info("app-drivers", "Microsoft Update Catalog: " + text);
        return SourceKit.Ok(this, text, offers, endpoint);
    }

    private sealed class RunState
    {
        public int Answers;
        public int Failures;
        public int Skipped;
        public int CutOff;
        public string LastError = "";
    }

    private static async Task<DriverOffer?> LookupAsync(Lookup l, DriverQueryContext context, RunState state, CancellationToken ct, CancellationToken work)
    {
        var ids = MatchableIds(l.Devices);
        foreach (var q in l.Queries)
        {
            var html = await GetAsync(Base + "Search.aspx?q=" + Uri.EscapeDataString(q), "msucatalog-q-" + q.ToLowerInvariant() + ".html", context.CatalogTtl, state, ct, work).ConfigureAwait(false);
            if (html is null) return null;
            var rows = ParseSearch(html).Where(r => IsDriver(r) && AppliesToOs(r.Products, context.Identity)).ToList();
            foreach (var row in Distinct(Order(rows, context.Identity)).Take(DetailsPerQuery))
            {
                ct.ThrowIfCancellationRequested();
                var detailsHtml = await GetAsync(Base + "ScopedViewInline.aspx?updateid=" + row.UpdateId, "msucatalog-d-" + row.UpdateId + ".html", TimeSpan.FromDays(30), state, ct, work).ConfigureAwait(false);
                if (detailsHtml is null) return null;
                var details = ParseDetails(detailsHtml);
                if (!ArchitectureFits(details.Architecture, context.Identity)) continue;
                var hit = details.HardwareIds.FirstOrDefault(h => ids.Contains(h));
                if (hit is null) continue;
                var files = await DownloadInfoAsync(row.UpdateId, state, ct, work).ConfigureAwait(false);
                return BuildOffer(row, details, hit, files.FirstOrDefault(f => f.Url.EndsWith(".cab", StringComparison.OrdinalIgnoreCase)), l.Devices);
            }
        }
        return null;
    }

    /// <summary>The device ids a catalog id may equal: every hardware id, and compatible ids that still name the device (DEV_/PID_), upper-case.</summary>
    internal static HashSet<string> MatchableIds(IEnumerable<DeviceRecord> devices)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in devices)
        {
            foreach (var h in d.HardwareIds) set.Add(h.ToUpperInvariant());
            foreach (var c in d.CompatibleIds)
                if (c.Contains("&DEV_", StringComparison.OrdinalIgnoreCase) || c.Contains("&PID_", StringComparison.OrdinalIgnoreCase)) set.Add(c.ToUpperInvariant());
        }
        return set;
    }

    private static async Task<string?> GetAsync(string url, string cacheName, TimeSpan ttl, RunState state, CancellationToken ct, CancellationToken work)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(work);
        t.CancelAfter(RequestTimeout);
        try
        {
            var text = await DriverHttp.GetCachedStringAsync(url, DriverHttp.SafeName(cacheName), ttl, t.Token).ConfigureAwait(false);
            if (text.Contains("Error.aspx", StringComparison.OrdinalIgnoreCase) && !text.Contains("catalogBody", StringComparison.OrdinalIgnoreCase))
            {
                SourceKit.Invalidate(DriverHttp.SafeName(cacheName));
                throw new InvalidDataException("the catalog answered with its error page");
            }
            Interlocked.Increment(ref state.Answers);
            return text;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (work.IsCancellationRequested)
            {
                Interlocked.Increment(ref state.CutOff);
                return null;
            }
            Interlocked.Increment(ref state.Failures);
            state.LastError = "no answer within " + RequestTimeout.TotalSeconds + " s";
            return null;
        }
        catch (Exception ex) when (SourceKit.IsOrdinary(ex))
        {
            Interlocked.Increment(ref state.Failures);
            state.LastError = ex.Message;
            Log.Warn("app-drivers", "Microsoft Update Catalog request failed: " + ex.Message);
            return null;
        }
    }

    private static async Task<List<CatalogFile>> DownloadInfoAsync(string updateId, RunState state, CancellationToken ct, CancellationToken work)
    {
        var cacheName = "msucatalog-dl-" + updateId + ".txt";
        var text = SourceKit.ReadCache(cacheName, TimeSpan.FromDays(7));
        if (text is null)
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(work);
            t.CancelAfter(RequestTimeout);
            try
            {
                var body = "[{\"size\":0,\"languages\":\"\",\"uidInfo\":\"" + updateId + "\",\"updateID\":\"" + updateId + "\"}]";
                text = await DriverHttp.PostStringAsync(Base + "DownloadDialog.aspx",
                    DriverHttp.Form(("updateIDs", body), ("updateIDsBlockedForImport", ""), ("wsusApiPresent", ""), ("contentImport", ""), ("sku", ""),
                        ("serverName", ""), ("ssl", ""), ("portNumber", ""), ("version", "")), t.Token).ConfigureAwait(false);
                Interlocked.Increment(ref state.Answers);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (work.IsCancellationRequested)
                {
                    Interlocked.Increment(ref state.CutOff);
                    return new List<CatalogFile>();
                }
                Interlocked.Increment(ref state.Failures);
                state.LastError = "download dialog: no answer within " + RequestTimeout.TotalSeconds + " s";
                return new List<CatalogFile>();
            }
            catch (Exception ex) when (SourceKit.IsOrdinary(ex))
            {
                Interlocked.Increment(ref state.Failures);
                state.LastError = "download dialog: " + ex.Message;
                return new List<CatalogFile>();
            }
            var parsed = ParseDownloadDialog(text);
            if (parsed.Count > 0) SourceKit.WriteCache(cacheName, text);
            return parsed;
        }
        return ParseDownloadDialog(text);
    }

    // ================================================================== parsing
    internal sealed record CatalogRow(string UpdateId, string Title, string Products, string Classification, DateTime? LastUpdated, string Version, long Size);

    internal sealed record CatalogDetails(string Title, string Version, DateTime? VersionDate, string DriverClass, string Architecture, string Provider, List<string> HardwareIds);

    internal sealed record CatalogFile(string Url, string Sha1, string Sha256);

    /// <summary>The rows of a Search.aspx results table.</summary>
    internal static List<CatalogRow> ParseSearch(string html)
    {
        var rows = new List<CatalogRow>();
        if (string.IsNullOrEmpty(html) || html.Contains("ctl00_catalogBody_noResultText", StringComparison.Ordinal)) return rows;
        foreach (Match m in RowStart().Matches(html))
        {
            var guid = m.Groups[1].Value;
            var start = m.Index;
            var end = html.IndexOf("</tr>", start, StringComparison.OrdinalIgnoreCase);
            if (end < 0) end = html.Length;
            var row = html[start..end];
            string Cell(int n)
            {
                var c = Regex.Match(row, "id=\"" + Regex.Escape(guid) + "_C" + n + "_R\\d+\">(.*?)</td>", RegexOptions.Singleline);
                return c.Success ? SourceKit.Text(c.Groups[1].Value) : "";
            }
            var size = Regex.Match(row, "id=\"" + Regex.Escape(guid) + "_originalSize\">(\\d+)<");
            rows.Add(new CatalogRow(guid, Cell(1), Cell(2), Cell(3),
                SourceKit.Date(Cell(4), "M/d/yyyy", "MM/dd/yyyy"), Cell(5),
                size.Success && long.TryParse(size.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0));
        }
        return rows;
    }

    /// <summary>The fields of a ScopedViewInline.aspx details page, including every supported hardware id (upper-case).</summary>
    internal static CatalogDetails ParseDetails(string html)
    {
        string Span(string id)
        {
            var m = Regex.Match(html, "<span id=\"ScopedViewHandler_" + id + "\"[^>]*>(.*?)</span>", RegexOptions.Singleline);
            return m.Success ? SourceKit.Text(m.Groups[1].Value) : "";
        }
        var arch = "";
        var a = Regex.Match(html, "ScopedViewHandler_labelArchitecture_Separator\"[^>]*>.*?</span>(.*?)</div>", RegexOptions.Singleline);
        if (a.Success) arch = SourceKit.Text(a.Groups[1].Value);
        var ids = new List<string>();
        var box = html.IndexOf("id=\"driverhwIDs\"", StringComparison.Ordinal);
        if (box >= 0)
        {
            var boxEnd = html.IndexOf("ScopedViewHandler_", box + 20, StringComparison.Ordinal);
            var segment = html[box..(boxEnd > box ? boxEnd : html.Length)];
            foreach (Match m in HwidDiv().Matches(segment))
            {
                var id = WebUtility.HtmlDecode(m.Groups[1].Value).Trim().ToUpperInvariant();
                if (id.Length > 0 && !ids.Contains(id)) ids.Add(id);
            }
        }
        return new CatalogDetails(Span("titleText"), Span("version"), SourceKit.Date(Span("versionDate"), "M/d/yyyy", "MM/dd/yyyy"), Span("driverClass"), arch,
            Span("driverProvider"), ids);
    }

    /// <summary>The files in a DownloadDialog.aspx answer (URL plus SHA-1 / SHA-256 converted from base64 to hex).</summary>
    internal static List<CatalogFile> ParseDownloadDialog(string html)
    {
        var byIndex = new SortedDictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (Match m in DialogField().Matches(html ?? ""))
        {
            var key = m.Groups[1].Value + "/" + m.Groups[2].Value;
            if (!byIndex.TryGetValue(key, out var f)) byIndex[key] = f = new Dictionary<string, string>(StringComparer.Ordinal);
            f[m.Groups[3].Value] = m.Groups[4].Value;
        }
        var list = new List<CatalogFile>();
        foreach (var f in byIndex.Values)
            if (f.TryGetValue("url", out var url) && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                list.Add(new CatalogFile(url, SourceKit.HexFromBase64(f.GetValueOrDefault("digest")), SourceKit.HexFromBase64(f.GetValueOrDefault("sha256"))));
        return list;
    }

    private static bool IsDriver(CatalogRow r) =>
        r.Classification.StartsWith("Driver", StringComparison.OrdinalIgnoreCase) || r.Classification.Contains("Firmware", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Does a row's "Products" text cover this Windows? "Windows 11 Client, version 24H2 and later" needs that release
    /// or newer; any Windows 10 product (1903 and later, Anniversary Update …) installs on Windows 10 and 11.
    /// </summary>
    internal static bool AppliesToOs(string products, SystemIdentity id)
    {
        var p = products ?? "";
        if (id.IsWindows11)
        {
            var releases = Win11Release().Matches(p);
            if (releases.Count > 0)
            {
                foreach (Match m in releases)
                    if (id.OsBuild >= MinBuild(m.Groups[1].Value)) return true;
            }
            else if (p.Contains("Windows 11", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return p.Contains("Windows 10", StringComparison.OrdinalIgnoreCase) && id.OsBuild >= 10240;
    }

    private static int MinBuild(string release) => release.ToUpperInvariant() switch
    {
        "21H2" => 22000,
        "22H2" => 22621,
        "23H2" => 22631,
        "24H2" => 26100,
        "25H2" => 26200,
        _ => 26201 // a release newer than this table: any build after 25H2
    };

    private static bool ArchitectureFits(string arch, SystemIdentity id)
    {
        var a = arch.ToUpperInvariant();
        if (a.Length == 0 || a == "N/A" || a.Contains("AMD64") && !id.IsArm64 || a.Contains("ARM64") && id.IsArm64) return true;
        return a.Contains("X86") && !id.Is64Bit;
    }

    /// <summary>Newest version first (dates break ties); a row naming Windows 11 before a Windows 10 row of the same version on Windows 11.</summary>
    private static List<CatalogRow> Order(List<CatalogRow> rows, SystemIdentity id)
    {
        var list = rows.ToList();
        list.Sort((a, b) =>
        {
            var c = DriverVersion.Compare(b.Version, a.Version);
            if (c is not null && c != 0) return c.Value;
            var w = (id.IsWindows11 && b.Products.Contains("Windows 11", StringComparison.OrdinalIgnoreCase) ? 1 : 0) -
                    (id.IsWindows11 && a.Products.Contains("Windows 11", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
            if (w != 0) return w;
            return Nullable.Compare(b.LastUpdated, a.LastUpdated);
        });
        return list;
    }

    private static IEnumerable<CatalogRow> Distinct(IEnumerable<CatalogRow> rows)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
            if (seen.Add(r.Title + "|" + r.Version))
                yield return r;
    }

    internal static DriverOffer BuildOffer(CatalogRow row, CatalogDetails details, string matchedId, CatalogFile? file, IReadOnlyList<DeviceRecord> devices)
    {
        var firmware = row.Classification.Contains("Firmware", StringComparison.OrdinalIgnoreCase) || details.DriverClass.Equals("Firmware", StringComparison.OrdinalIgnoreCase);
        var noDriver = devices.Any(d => d.HasNoDriver);
        var version = details.Version.Length > 0 ? details.Version : row.Version;
        var offer = new DriverOffer
        {
            SourceKey = "msucatalog",
            SourceName = "Microsoft Update Catalog",
            Title = row.Title,
            Description = $"{row.Classification}: {row.Title}" + (details.Provider.Length > 0 ? $", from {details.Provider}" : "") + ".",
            Category = firmware ? DriverCategory.Firmware : DriverCategory.Driver,
            Version = version,
            WindowsDriverVersion = version,
            ReleaseDate = details.VersionDate ?? row.LastUpdated,
            DownloadUrl = file?.Url ?? "",
            InfoUrl = Base + "ScopedViewInline.aspx?updateid=" + row.UpdateId,
            SizeBytes = row.Size,
            Sha1 = file?.Sha1 ?? "",
            Sha256 = file?.Sha256 ?? "",
            InstallKind = file is null ? DriverInstallKind.Manual : DriverInstallKind.Cab,
            Importance = noDriver ? DriverImportance.Recommended : DriverImportance.Optional,
            ClassHint = details.DriverClass,
            OsApplies = Fmt.Truncate(row.Products, 120),
            Notes = $"The catalog lists this package for {matchedId}." + (file is null ? " Its download link could not be read; open the catalog page." : "")
        };
        offer.HardwareIds.Add(matchedId);
        foreach (var d in devices) offer.ForInstanceIds.Add(d.InstanceId);
        return offer;
    }

    [GeneratedRegex(@"<tr id=""([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})_R\d+""")]
    private static partial Regex RowStart();

    [GeneratedRegex(@"<div style=""padding-bottom: 0\.3em;"">\s*([^<]+?)\s*</div>")]
    private static partial Regex HwidDiv();

    [GeneratedRegex(@"downloadInformation\[(\d+)\]\.files\[(\d+)\]\.(url|digest|sha256)\s*=\s*'([^']*)'")]
    private static partial Regex DialogField();

    [GeneratedRegex(@"Windows 11[^,]*?,\s*version\s+(\d\dH\d)\s+and later", RegexOptions.IgnoreCase)]
    private static partial Regex Win11Release();

    // ------------------------------------------------------------------ self-test
    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck()
    {
        var rows = ParseSearch(MicrosoftUpdateCatalogFixtures.Search);
        yield return ("search parse", rows.Count == 2 && rows[0].UpdateId == "b0294906-5a2d-4c3f-a0f7-421b482dd84a" && rows[0].Title == "NVIDIA Display Driver Update (32.0.16.1088)"
                                      && rows[0].Classification == "Drivers (Video)" && rows[0].LastUpdated == new DateTime(2026, 7, 21) && rows[0].Version == "32.0.16.1088"
                                      && rows[0].Size == 1235887641 && rows[1].Products.Contains("Windows 11", StringComparison.Ordinal),
            string.Join("; ", rows.Select(r => $"{r.UpdateId[..8]} {r.Title} | {r.Products} | {r.Classification} | {r.LastUpdated:yyyy-MM-dd} | {r.Version} | {r.Size}")));
        yield return ("no results", ParseSearch(MicrosoftUpdateCatalogFixtures.NoResults).Count == 0, "noResultText → 0 rows");

        var win11 = new SystemIdentity { OsBuild = 26100, Is64Bit = true };
        var win11old = new SystemIdentity { OsBuild = 22621, Is64Bit = true };
        yield return ("os filter", AppliesToOs(rows[0].Products, win11) && AppliesToOs(rows[1].Products, win11) && !AppliesToOs(rows[1].Products, win11old)
                                   && !AppliesToOs("Windows 7, Windows 8.1", win11),
            "Win10 1903+ row fits 24H2; a \"Windows 11 … 24H2 and later\" row fits 24H2, not 22H2");

        var details = ParseDetails(MicrosoftUpdateCatalogFixtures.Details);
        yield return ("details parse", details.Version == "32.0.16.1088" && details.DriverClass == "Video" && details.Architecture == "AMD64" && details.HardwareIds.Count == 3
                                       && details.HardwareIds[0] == @"PCI\VEN_10DE&DEV_2684&SUBSYS_51001462" && details.VersionDate == new DateTime(2026, 7, 22),
            $"{details.Title} {details.Version} {details.VersionDate:yyyy-MM-dd} {details.DriverClass} {details.Architecture}; ids {string.Join(", ", details.HardwareIds)}");

        var files = ParseDownloadDialog(MicrosoftUpdateCatalogFixtures.Dialog);
        yield return ("download dialog", files.Count == 1 && files[0].Url.StartsWith("https://catalog.s.download.windowsupdate.com/", StringComparison.Ordinal)
                                         && files[0].Sha1 == "6FCF0B1825FD994E35DB06D795543EE581D04A07" && files[0].Sha256.Length == 64,
            files.Count == 0 ? "no files" : $"{files[0].Url} sha1 {files[0].Sha1} sha256 {files[0].Sha256}");

        var msi = new DeviceRecord
        {
            InstanceId = @"PCI\VEN_10DE&DEV_2684&SUBSYS_51001462&REV_A1\4&1", Name = "NVIDIA GeForce RTX 4090", Class = "Display", VendorId = "10DE", ProductId = "2684", Bus = DeviceBus.Pci,
            HardwareIds = { @"PCI\VEN_10DE&DEV_2684&SUBSYS_51001462&REV_A1", @"PCI\VEN_10DE&DEV_2684&SUBSYS_51001462" }, CompatibleIds = { @"PCI\VEN_10DE&DEV_2684", @"PCI\VEN_10DE&CC_030000" }
        };
        var other = new DeviceRecord { HardwareIds = { @"PCI\VEN_10DE&DEV_2684&SUBSYS_88881043&REV_A1", @"PCI\VEN_10DE&DEV_2684&SUBSYS_88881043" }, CompatibleIds = { @"PCI\VEN_10DE&DEV_2684", @"PCI\VEN_10DE&CC_030000" } };
        var hitMsi = details.HardwareIds.FirstOrDefault(h => MatchableIds(new[] { msi }).Contains(h));
        var hitOther = details.HardwareIds.FirstOrDefault(h => MatchableIds(new[] { other }).Contains(h));
        yield return ("exact hwid only", hitMsi == @"PCI\VEN_10DE&DEV_2684&SUBSYS_51001462" && hitOther is null && !MatchableIds(new[] { other }).Contains(@"PCI\VEN_10DE&CC_030000"),
            $"MSI card → {hitMsi}; another maker's card (SUBSYS 88881043) → {hitOther ?? "no match"}");

        var q = Queries(msi);
        var hd = Queries(new DeviceRecord { HardwareIds = { @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_14629E71&REV_1005" } });
        var usb = Queries(new DeviceRecord { HardwareIds = { @"USB\VID_0E8D&PID_0616&REV_0100&MI_00" } });
        yield return ("queries", q.SequenceEqual(new[] { @"PCI\VEN_10DE&DEV_2684&SUBSYS_51001462", @"PCI\VEN_10DE&DEV_2684" })
                                 && hd.SequenceEqual(new[] { @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_14629E71", @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897" })
                                 && usb.SequenceEqual(new[] { @"USB\VID_0E8D&PID_0616&MI_00" }),
            string.Join(" | ", q.Concat(hd).Concat(usb)));

        var offer = BuildOffer(rows[0], details, hitMsi ?? "", files.FirstOrDefault(), new[] { msi });
        yield return ("offer", offer.InstallKind == DriverInstallKind.Cab && offer.HardwareIds.SequenceEqual(new[] { @"PCI\VEN_10DE&DEV_2684&SUBSYS_51001462" })
                               && offer.Sha256.Length == 64 && DriverHttp.IsAllowedHost(offer.DownloadUrl, new MicrosoftUpdateCatalogSource().AllowedDownloadHosts),
            $"{offer.Title} {offer.Version} {offer.InstallKind} {offer.DownloadUrl}");
    }
}

/// <summary>Trimmed real pages from www.catalog.update.microsoft.com (research samples, 2026-11-11).</summary>
internal static class MicrosoftUpdateCatalogFixtures
{
    // samples-b\mucatalog\search_2684.html: the first result row verbatim; the second row is built in the same layout with
    // the update id of the details sample and a Windows 11 product text as the research notes quote it.
    internal const string Search = """
        <span id="ctl00_catalogBody_searchDuration">1 - 25 of 339 (page 1 of 14)</span>
        <table>
        	<tr id="b0294906-5a2d-4c3f-a0f7-421b482dd84a_R1" style="border-width:0px;">
        		<td class="resultsbottomBorder resultspadding resultsIconWidth " id="b0294906-5a2d-4c3f-a0f7-421b482dd84a_C0_R1">
                            </td><td class="resultsbottomBorder resultspadding" id="b0294906-5a2d-4c3f-a0f7-421b482dd84a_C1_R1">
                                <a id='b0294906-5a2d-4c3f-a0f7-421b482dd84a_link' href= "javascript:void(0);" onclick='goToDetails("b0294906-5a2d-4c3f-a0f7-421b482dd84a");' class="contentTextItemSpacerNoBreakLink">
                                    NVIDIA Display Driver Update (32.0.16.1088)
                                </a>
                            </td><td class="resultsbottomBorder resultspadding" id="b0294906-5a2d-4c3f-a0f7-421b482dd84a_C2_R1">
                                Windows 10,  version 1903 and later,  Servicing Drivers, Windows 10,  version 1903 and later,  Upgrade &amp; Servicing Drivers
                            </td><td class="resultsbottomBorder resultspadding" id="b0294906-5a2d-4c3f-a0f7-421b482dd84a_C3_R1">
                                Drivers (Video)
                            </td><td class="resultsbottomBorder resultspadding " id="b0294906-5a2d-4c3f-a0f7-421b482dd84a_C4_R1">
                                7/21/2026
                            </td><td class="resultsbottomBorder resultspadding" id="b0294906-5a2d-4c3f-a0f7-421b482dd84a_C5_R1">
                                32.0.16.1088
                            </td><td class="resultsbottomBorder resultspadding resultsSizeWidth" id="b0294906-5a2d-4c3f-a0f7-421b482dd84a_C6_R1">
                               <span id="b0294906-5a2d-4c3f-a0f7-421b482dd84a_size">1178.6 MB</span>
                               <span class="noDisplay" id="b0294906-5a2d-4c3f-a0f7-421b482dd84a_originalSize">1235887641</span>
                            </td><td class="resultsbottomBorder resultsButtonWidth" id="b0294906-5a2d-4c3f-a0f7-421b482dd84a_C7_R1">
                                    <input id="b0294906-5a2d-4c3f-a0f7-421b482dd84a" class="flatBlueButtonDownload focus-only" type="button" value='Download' />
                                </td>
        	</tr><tr id="ff141781-da2f-4407-9101-4253bbfa59e4_R2" style="border-width:0px;">
        		<td class="resultsbottomBorder resultspadding resultsIconWidth " id="ff141781-da2f-4407-9101-4253bbfa59e4_C0_R2">
                            </td><td class="resultsbottomBorder resultspadding" id="ff141781-da2f-4407-9101-4253bbfa59e4_C1_R2">
                                <a id='ff141781-da2f-4407-9101-4253bbfa59e4_link' href= "javascript:void(0);" onclick='goToDetails("ff141781-da2f-4407-9101-4253bbfa59e4");' class="contentTextItemSpacerNoBreakLink">
                                    NVIDIA Display Driver Update (32.0.16.1088)
                                </a>
                            </td><td class="resultsbottomBorder resultspadding" id="ff141781-da2f-4407-9101-4253bbfa59e4_C2_R2">
                                Windows 11 Client, version 24H2 and later, Servicing Drivers, Windows 11 Client, version 24H2 and later, Upgrade &amp; Servicing Drivers
                            </td><td class="resultsbottomBorder resultspadding" id="ff141781-da2f-4407-9101-4253bbfa59e4_C3_R2">
                                Drivers (Video)
                            </td><td class="resultsbottomBorder resultspadding " id="ff141781-da2f-4407-9101-4253bbfa59e4_C4_R2">
                                7/21/2026
                            </td><td class="resultsbottomBorder resultspadding" id="ff141781-da2f-4407-9101-4253bbfa59e4_C5_R2">
                                32.0.16.1088
                            </td><td class="resultsbottomBorder resultspadding resultsSizeWidth" id="ff141781-da2f-4407-9101-4253bbfa59e4_C6_R2">
                               <span id="ff141781-da2f-4407-9101-4253bbfa59e4_size">1178.6 MB</span>
                               <span class="noDisplay" id="ff141781-da2f-4407-9101-4253bbfa59e4_originalSize">1235887641</span>
                            </td><td class="resultsbottomBorder resultsButtonWidth" id="ff141781-da2f-4407-9101-4253bbfa59e4_C7_R2">
                                    <input id="ff141781-da2f-4407-9101-4253bbfa59e4" class="flatBlueButtonDownload focus-only" type="button" value='Download' />
                                </td>
        	</tr>
        </table>
        """;

    internal const string NoResults = """
        <span id="ctl00_catalogBody_noResultText">We did not find any results for "PCI\VEN_FFFF&amp;DEV_0001".</span>
        """;

    // samples-b\mucatalog\details.html: title, architecture, class, version and the first three supported hardware ids.
    internal const string Details = """
            <div class="textBottomSpacer labelTitle" id="titleDiv">
                <span id="ScopedViewHandler_titleText">NVIDIA Display Driver Update (32.0.16.1088)</span>
            </div>
                                <div id="archDiv">
                                    <span id="ScopedViewHandler_labelArchitecture_Separator" class="labelTitle">Architecture:</span>

                                            AMD64

                                </div>
                                    <div id="driverClassDiv">
                                        <span id="ScopedViewHandler_labelDriverClass_Separator" class="labelTitle">Driver Class:</span>
                                        <span id="ScopedViewHandler_driverClass">Video</span>
                                    </div>
                                    <div id="driverProviderDiv">
                                        <span id="ScopedViewHandler_labelDriverProvider_Separator" class="labelTitle">Driver Provider:</span>
                                        <span id="ScopedViewHandler_driverProvider">NVIDIA</span>
                                    </div>
                                    <div id="versionDiv">
                                        <span id="ScopedViewHandler_labelDriverVersion_Separator" class="labelTitle">Version:</span>
                                        <span id="ScopedViewHandler_version">32.0.16.1088</span>
                                    </div>
                                    <div id="versionDateDiv" class="textDoubleSpacer">
                                        <span id="ScopedViewHandler_labelDriverVersionDate_Separator" class="labelTitle">Version Date:</span>
                                        <span id="ScopedViewHandler_versionDate">7/22/2026</span>
                                    </div>
            <div id="packageBox" style="display: none">
                <div id="ScopedViewHandler_driverPackage">
                    <div class="tabBodyContentBox tabDriverPackageBodyContentBox boxTitleContainer">
                        <span id="ScopedViewHandler_labelSupportedHWIDs" class="boxTitleDetails">Supported Hardware IDs</span>
                        <div class="tabDriverPackageContentBox" id="driverhwIDs" TABINDEX="1">
                                    <div style="padding-bottom: 0.3em;">
                                        pci\ven_10de&amp;dev_2684&amp;subsys_51001462
                                    </div>
                                    <div style="padding-bottom: 0.3em;">
                                        pci\ven_10de&amp;dev_2684&amp;subsys_51021462
                                    </div>
                                    <div style="padding-bottom: 0.3em;">
                                        pci\ven_10de&amp;dev_2684&amp;subsys_51031462
                                    </div>
                        </div>
                    </div>
                </div>
            </div>
        """;

    // samples-b\mucatalog\downloaddialog.html: the script block.
    internal const string Dialog = """
        downloadInformation[0] = new Object();
        downloadInformation[0].updateID ='ff141781-da2f-4407-9101-4253bbfa59e4';
        downloadInformation[0].isHotFix =false;
        downloadInformation[0].enTitle ='NVIDIA Display Driver Update (32.0.16.1088)';
        downloadInformation[0].files = new Array();
        downloadInformation[0].files[0] = new Object();
        downloadInformation[0].files[0].url = 'https://catalog.s.download.windowsupdate.com/c/msdownload/update/driver/drvs/2026/09/2c2d107b-783d-4864-bb2a-65500c214ca2_6fcf0b1825fd994e35db06d795543ee581d04a07.cab';
        downloadInformation[0].files[0].digest = 'b88LGCX9mU412wbXlVQ+5YHQSgc=';
        downloadInformation[0].files[0].sha256 = 'tQvAkOV2phPJoSYzUCFthi5XCuuoeS9EZd+Zi59AOis=';
        downloadInformation[0].files[0].architectures = '';
        downloadInformation[0].files[0].fileName = '2c2d107b-783d-4864-bb2a-65500c214ca2_6fcf0b1825fd994e35db06d795543ee581d04a07.cab';
        """;
}
