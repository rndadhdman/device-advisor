using System.IO;
using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Apps;

namespace DeviceAdvisor.Services;

/// <summary>
/// Saves every completed scan to <c>%LocalAppData%\DeviceAdvisor\history</c> and puts "Changes since last scan" at the
/// top of the report. Each scan is two gzip files: the report in the JSON export format (deviceadvisor.report/1, with
/// every product key cut to its last five characters) and the comparison snapshot beside it (deviceadvisor.snapshot/1),
/// which is what an older scan is compared from. The 30 newest scans are kept, within 100 MB. The self-test never
/// touches the real folder: a process started with --selftest uses a folder of its own in %TEMP%.
/// </summary>
public static class ScanHistory
{
    public const string SectionKey = "changes";
    public const string SectionTitle = "Changes since last scan";
    public const string Glyph = "";
    public const int DefaultKeep = 30;
    public const long DefaultMaxBytes = 100L * 1024 * 1024;

    private const string SettingsApp = "history";
    private const string ReportSuffix = ".report.json.gz";
    private const string SnapshotSuffix = ".snapshot.json.gz";

    /// <summary>How many scans and bytes are kept; the self-test lowers them to check the pruning.</summary>
    internal static int Keep { get; set; } = DefaultKeep;
    internal static long MaxBytes { get; set; } = DefaultMaxBytes;

    /// <summary>Points the history somewhere else (the self-test's temp folders). Null means the default.</summary>
    public static string? FolderOverride { get; set; }

    public static string DefaultFolder => Path.Combine(AppPaths.Root, "history");

    /// <summary>Where a --selftest process keeps its history, so a test run never writes the real one.</summary>
    public static string SelfTestFolder => Path.Combine(Path.GetTempPath(), "DeviceAdvisor-selftest-history-" + Environment.ProcessId);

    public static string Folder => FolderOverride ?? (HasArg("--selftest") ? SelfTestFolder : DefaultFolder);

    /// <summary>History is on unless turned off in the Scan history blade (apps.json, "history" → "enabled").</summary>
    public static bool Enabled => AppSettingsStore.GetBool(SettingsApp, "enabled", true);

    /// <summary>Turns history on or off and saves the choice; returns why it could not be saved, or null.</summary>
    public static string? SetEnabled(bool on)
    {
        AppSettingsStore.Set(SettingsApp, "enabled", on);
        AppSettingsStore.Save();
        Log.Info("history", "Scan history turned " + (on ? "on" : "off"));
        return AppSettingsStore.LastSaveError;
    }

    /// <summary>--screenshots renders pages for documentation; it compares but never adds to the history.</summary>
    private static bool CanSave => !HasArg("--screenshots");

    private static bool HasArg(string arg) =>
        Environment.GetCommandLineArgs().Any(a => a.Equals(arg, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ the live comparison
    private static readonly object Gate = new();
    private static string? _currentId;
    private static string? _baselineId;
    private static DriftSnapshot? _baseline;
    private static string? _status;

    /// <summary>The saved entry of the scan on screen, and the one it is compared with.</summary>
    public static string? CurrentScanId { get { lock (Gate) return _currentId; } }
    public static string? BaselineId { get { lock (Gate) return _baselineId; } }

    /// <summary>The live comparison, set aside and put back by the self-test around its synthetic scans.</summary>
    internal static (string? current, string? baselineId, DriftSnapshot? baseline, string? status) State
    {
        get { lock (Gate) return (_currentId, _baselineId, _baseline, _status); }
        set { lock (Gate) (_currentId, _baselineId, _baseline, _status) = value; }
    }

    /// <summary>
    /// Called once a full scan has its sections and findings: compares it with the previous saved scan of this PC,
    /// saves it, and inserts "Changes since last scan" as the first section. Never throws: a failure becomes the
    /// section's error, and the scan itself is unaffected.
    /// </summary>
    public static void AfterScan(SystemProfile profile)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ReportSection section;
        try
        {
            var current = DriftService.Snapshot(profile);
            if (!Enabled)
            {
                lock (Gate) { _currentId = null; _baselineId = null; _baseline = null; _status = OffStatus; }
                section = DriftService.BuildSection(null, OffStatus, UsageLine());
            }
            else
            {
                var previous = List().Where(e => e.ComputerName.Equals(profile.ComputerName, StringComparison.OrdinalIgnoreCase) && e.GeneratedAt < profile.GeneratedAt)
                    .OrderByDescending(e => e.GeneratedAt).FirstOrDefault();
                var baseline = previous is null ? null : LoadSnapshot(previous);
                var saved = CanSave ? Save(profile, current) : null;
                var status = previous is null ? (saved is not null ? FirstStatus : "No scan of this PC has been saved yet, so there is nothing to compare with.")
                    : baseline is null ? "The previous saved scan could not be read, so there is nothing to compare with." : null;
                lock (Gate) { _currentId = saved?.Id; _baselineId = baseline is null ? null : previous!.Id; _baseline = baseline; _status = status; }
                section = baseline is null
                    ? DriftService.BuildSection(null, status, UsageLine())
                    : DriftService.BuildSection(DriftService.Diff(baseline, current), null, UsageLine());
                var changes = section.Cards.Where(c => c.Table is not null).Sum(c => c.Table!.Rows.Count);
                Log.Info("history", (saved is null ? "Scan not saved" + (CanSave ? " (the save failed)" : " (screenshot run)") : "Scan saved as " + saved.Id) +
                                    (baseline is null ? "; " + (previous is null ? "first saved scan" : "previous scan unreadable") : $"; compared with {previous!.Id}: {changes} change(s)") +
                                    $" in {sw.ElapsedMilliseconds} ms");
            }
        }
        catch (Exception ex)
        {
            Log.Error("history", "Scan history failed: " + ex.Message, ex);
            section = DriftService.BuildSection(null, "The scan could not be compared with the history: " + ex.Message, "");
            section.Error = ex.Message;
        }
        section.Elapsed = sw.Elapsed;
        var existing = profile.Sections.FindIndex(s => s.Key == SectionKey);
        if (existing >= 0) profile.Sections.RemoveAt(existing);
        profile.Sections.Insert(0, section);
        ProfileCollector.BuildFindings(profile);
    }

    private const string FirstStatus = "This is the first saved scan of this PC. The next scan is compared with it.";
    private const string OffStatus = "Scan history is off, so this scan was not saved or compared with an earlier one. Turn it on in Scan history.";

    /// <summary>
    /// Rebuilds "Changes since last scan" of a live profile against the scan it is compared with, after a management
    /// action changed a section or the user picked another scan. Does nothing to a profile without that section.
    /// </summary>
    public static ReportSection? Recompare(SystemProfile profile)
    {
        if (profile[SectionKey] is null) return null;
        try
        {
            DriftSnapshot? baseline;
            string? status;
            lock (Gate)
            {
                baseline = _baseline;
                status = _status;
            }
            var section = baseline is null
                ? DriftService.BuildSection(null, status ?? "There is no earlier scan to compare with.", UsageLine())
                : DriftService.BuildSection(DriftService.Diff(baseline, DriftService.Snapshot(profile)), null, UsageLine());
            profile.ReplaceSection(section);
            return section;
        }
        catch (Exception ex)
        {
            Log.Warn("history", "Could not refresh the scan comparison: " + ex.Message, ex);
            return profile[SectionKey];
        }
    }

    /// <summary>Makes a saved scan the one the live profile is compared with. False when it cannot be read.</summary>
    public static bool CompareWith(string id)
    {
        var entry = List().FirstOrDefault(e => e.Id == id);
        var snap = entry is null ? null : LoadSnapshot(entry);
        if (snap is null) return false;
        lock (Gate)
        {
            _baselineId = id;
            _baseline = snap;
            _status = null;
        }
        Log.Info("history", "Comparing with the saved scan " + id);
        return true;
    }

    // ------------------------------------------------------------------ store
    /// <summary>
    /// Saves a profile (all sections but "changes") and its snapshot, then prunes. Product keys are cut to their last
    /// five characters on the way out. Returns null when it could not be written.
    /// </summary>
    public static ScanHistoryEntry? Save(SystemProfile profile, DriftSnapshot? snapshot = null)
    {
        try
        {
            var folder = Folder;
            Directory.CreateDirectory(folder);
            snapshot ??= DriftService.Snapshot(profile);
            var id = profile.GeneratedAt.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
            var reportPath = Path.Combine(folder, "scan-" + id + ReportSuffix);
            var snapshotPath = Path.Combine(folder, "scan-" + id + SnapshotSuffix);
            var secrets = SecretsIn(profile);
            string Clean(string s) => Sanitize(s, secrets);

            using (var ms = new MemoryStream())
            {
                var keys = profile.Sections.Where(s => s.Key != SectionKey).Select(s => s.Key).ToList();
                JsonReportService.Write(profile, ms, keys);
                WriteGzip(reportPath, gz =>
                {
                    using var w = new Utf8JsonWriter(gz, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                    CopySanitized(ms.GetBuffer().AsSpan(0, (int)ms.Length), w, Clean);
                    w.Flush();
                });
            }
            // The snapshot goes last: a scan only counts once both files are there.
            WriteGzip(snapshotPath, gz => DriftService.WriteSnapshot(snapshot, Path.GetFileName(reportPath), gz, Clean));

            var entry = new ScanHistoryEntry
            {
                Id = id,
                GeneratedAt = profile.GeneratedAt,
                ComputerName = profile.ComputerName,
                Elevated = profile.IsElevated,
                ItemCount = snapshot.Items.Count,
                ReportPath = reportPath,
                SnapshotPath = snapshotPath,
                Bytes = new FileInfo(reportPath).Length + new FileInfo(snapshotPath).Length
            };
            Prune();
            return entry;
        }
        catch (Exception ex)
        {
            Log.Warn("history", "The scan could not be saved to the history: " + ex.Message, ex);
            return null;
        }
    }

    /// <summary>Writes through a temp file and renames, so a crash never leaves half a scan that looks whole.</summary>
    private static void WriteGzip(string path, Action<Stream> write)
    {
        var tmp = path + ".tmp";
        using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var gz = new GZipStream(file, CompressionLevel.Optimal))
            write(gz);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>The saved scans, newest first. A file that cannot be read is skipped.</summary>
    public static List<ScanHistoryEntry> List()
    {
        var list = new List<ScanHistoryEntry>();
        var folder = Folder;
        if (!Directory.Exists(folder)) return list;
        foreach (var snapPath in Directory.EnumerateFiles(folder, "scan-*" + SnapshotSuffix))
        {
            try
            {
                var name = Path.GetFileName(snapPath);
                var id = name.Substring(5, name.Length - 5 - SnapshotSuffix.Length);
                var reportPath = Path.Combine(folder, "scan-" + id + ReportSuffix);
                if (!File.Exists(reportPath)) continue;
                using var doc = JsonDocument.Parse(OpenGzip(snapPath));
                var root = doc.RootElement;
                if (!root.TryGetProperty("schema", out var schema) || schema.GetString() != DriftService.SnapshotSchema) continue;
                list.Add(new ScanHistoryEntry
                {
                    Id = id,
                    GeneratedAt = root.TryGetProperty("generatedAt", out var g) && g.TryGetDateTimeOffset(out var at) ? at.LocalDateTime : File.GetLastWriteTime(snapPath),
                    ComputerName = root.TryGetProperty("computerName", out var c) ? c.GetString() ?? "" : "",
                    Elevated = root.TryGetProperty("elevated", out var e) && e.ValueKind == JsonValueKind.True,
                    ItemCount = root.TryGetProperty("itemCount", out var n) && n.TryGetInt32(out var count) ? count : 0,
                    ReportPath = reportPath,
                    SnapshotPath = snapPath,
                    Bytes = new FileInfo(reportPath).Length + new FileInfo(snapPath).Length
                });
            }
            catch (Exception ex)
            {
                Log.Debug("history", "Skipped an unreadable saved scan " + snapPath + ": " + ex.Message);
            }
        }
        return list.OrderByDescending(e => e.GeneratedAt).ThenByDescending(e => e.Id, StringComparer.Ordinal).ToList();
    }

    public static DriftSnapshot? LoadSnapshot(ScanHistoryEntry entry)
    {
        try
        {
            using var s = OpenGzip(entry.SnapshotPath);
            return DriftService.ReadSnapshot(s);
        }
        catch (Exception ex)
        {
            Log.Warn("history", "Could not read the saved scan " + entry.Id + ": " + ex.Message);
            return null;
        }
    }

    /// <summary>The stored report of a scan, as JSON text (for the self-test and anyone curious).</summary>
    public static string ReadReport(ScanHistoryEntry entry)
    {
        using var s = OpenGzip(entry.ReportPath);
        using var reader = new StreamReader(s);
        return reader.ReadToEnd();
    }

    private static Stream OpenGzip(string path)
    {
        var ms = new MemoryStream();
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var gz = new GZipStream(file, CompressionMode.Decompress))
            gz.CopyTo(ms);
        ms.Position = 0;
        return ms;
    }

    /// <summary>
    /// Keeps the <see cref="Keep"/> newest scans, then drops the oldest until the folder is within <see cref="MaxBytes"/>
    /// (the newest scan always stays). Half-written files older than ten minutes go too. Returns how many scans it removed.
    /// </summary>
    public static int Prune()
    {
        var removed = 0;
        try
        {
            var entries = List();
            foreach (var e in entries.Skip(Keep))
                if (DeleteEntry(e)) removed++;
            var kept = entries.Take(Keep).ToList();
            var total = kept.Sum(e => e.Bytes);
            for (var i = kept.Count - 1; i > 0 && total > MaxBytes; i--)
            {
                if (DeleteEntry(kept[i])) removed++;
                total -= kept[i].Bytes;
            }

            var folder = Folder;
            var cutoff = DateTime.Now.AddMinutes(-10);
            var live = new HashSet<string>(List().SelectMany(e => new[] { e.ReportPath, e.SnapshotPath }), StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.EnumerateFiles(folder, "scan-*"))
            {
                if (live.Contains(f) || File.GetLastWriteTime(f) > cutoff) continue;
                if (!f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase)) continue;
                TryDelete(f);
            }
            if (removed > 0) Log.Info("history", $"Pruned {removed} old scan(s); keeping {Math.Min(entries.Count, Keep)} at most, within {Fmt.Bytes(MaxBytes)}");
        }
        catch (Exception ex)
        {
            Log.Warn("history", "Pruning the scan history failed: " + ex.Message);
        }
        return removed;
    }

    private static bool DeleteEntry(ScanHistoryEntry e) => TryDelete(e.SnapshotPath) & TryDelete(e.ReportPath);

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Deletes every saved scan (only this feature's own files) and forgets the comparison. Returns what went.</summary>
    public static (int scans, long bytes, string? error) DeleteAll()
    {
        var folder = Folder;
        var scans = 0;
        long bytes = 0;
        string? error = null;
        try
        {
            if (Directory.Exists(folder))
            {
                scans = Directory.EnumerateFiles(folder, "scan-*" + SnapshotSuffix).Count();
                foreach (var f in Directory.EnumerateFiles(folder, "scan-*"))
                {
                    if (!f.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                    var length = new FileInfo(f).Length;
                    if (TryDelete(f)) bytes += length;
                    else error ??= "Some files could not be deleted: " + Path.GetFileName(f);
                }
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        lock (Gate)
        {
            _currentId = null;
            _baselineId = null;
            _baseline = null;
            _status = "The saved scans were deleted. The next scan starts a new history.";
        }
        ActionLog.Write("history", "delete all", folder, bytes, error is null ? $"deleted {scans} scan(s)" : "partly: " + error);
        return (scans, bytes, error);
    }

    /// <summary>"12 scans · 4.3 MB · folder", from the file sizes alone.</summary>
    public static string UsageLine()
    {
        var folder = Folder;
        try
        {
            if (!Directory.Exists(folder)) return "None yet · " + folder;
            var files = Directory.EnumerateFiles(folder, "scan-*.json.gz").Select(f => new FileInfo(f)).ToList();
            var scans = files.Count(f => f.Name.EndsWith(SnapshotSuffix, StringComparison.OrdinalIgnoreCase));
            return $"{scans} scan(s) · {Fmt.Bytes(files.Sum(f => f.Length))} · {folder}";
        }
        catch
        {
            return folder;
        }
    }

    // ------------------------------------------------------------------ keeping product keys out
    /// <summary>A 25-character key in five groups of five.</summary>
    private static readonly Regex KeyPattern = new(@"\b[A-Z0-9]{5}(?:-[A-Z0-9]{5}){4}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Every full key or serial the profile shows: license rows and the Operating system page's key fields.</summary>
    internal static HashSet<string> SecretsIn(SystemProfile p)
    {
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in p.Sections)
        foreach (var card in section.Cards)
        {
            foreach (var row in card.Rows)
                if (row.Label.Contains("product key", StringComparison.OrdinalIgnoreCase) && !row.Label.StartsWith("Partial", StringComparison.OrdinalIgnoreCase) &&
                    !row.IsEmpty && !row.Value.StartsWith("XXXXX", StringComparison.Ordinal) && row.Value.Length >= 8)
                    secrets.Add(row.Value);
            if (card.Table is null) continue;
            foreach (var tr in card.Table.Rows)
                if (tr.Tag is LicenseItem { HasFullKey: true } li && li.Key.Trim().Length >= 8)
                    secrets.Add(li.Key.Trim());
        }
        return secrets;
    }

    /// <summary>Replaces each full key in <paramref name="value"/> with its last five characters, as Windows licensing shows a key.</summary>
    internal static string Sanitize(string value, IReadOnlyCollection<string> secrets)
    {
        if (value.Length < 8) return value;
        foreach (var secret in secrets)
            if (value.Contains(secret, StringComparison.OrdinalIgnoreCase)) value = value.Replace(secret, MaskKey(secret), StringComparison.OrdinalIgnoreCase);
        if (value.Length >= 29 && value.Contains('-'))
            value = KeyPattern.Replace(value, m => m.Value.StartsWith("XXXXX", StringComparison.OrdinalIgnoreCase) ? m.Value : MaskKey(m.Value));
        return value;
    }

    /// <summary>"XXXXX-XXXXX-XXXXX-XXXXX-ABCDE" for a product key, "…ABCDE" for any other serial.</summary>
    public static string MaskKey(string key)
    {
        key = key.Trim();
        var tail = key.Length >= 5 ? key[^5..] : key;
        return KeyPattern.IsMatch(key) && key.Length == 29 ? "XXXXX-XXXXX-XXXXX-XXXXX-" + tail : "…" + tail;
    }

    /// <summary>Copies JSON token by token, passing every string value through <paramref name="clean"/>.</summary>
    internal static void CopySanitized(ReadOnlySpan<byte> json, Utf8JsonWriter w, Func<string, string> clean)
    {
        var r = new Utf8JsonReader(json);
        while (r.Read())
        {
            switch (r.TokenType)
            {
                case JsonTokenType.StartObject: w.WriteStartObject(); break;
                case JsonTokenType.EndObject: w.WriteEndObject(); break;
                case JsonTokenType.StartArray: w.WriteStartArray(); break;
                case JsonTokenType.EndArray: w.WriteEndArray(); break;
                case JsonTokenType.PropertyName: w.WritePropertyName(clean(r.GetString()!)); break;
                case JsonTokenType.String: w.WriteStringValue(clean(r.GetString()!)); break;
                case JsonTokenType.Number: w.WriteRawValue(r.ValueSpan, skipInputValidation: true); break;
                case JsonTokenType.True: w.WriteBooleanValue(true); break;
                case JsonTokenType.False: w.WriteBooleanValue(false); break;
                case JsonTokenType.Null: w.WriteNullValue(); break;
            }
        }
    }
}
