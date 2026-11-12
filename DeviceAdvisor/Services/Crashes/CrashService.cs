using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Text;
using System.Xml.Linq;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Crashes;

/// <summary>
/// Finds the crashes (bugchecks) this PC has had and what probably caused each one. The small dumps in
/// C:\Windows\Minidump are read first (administrator only), plus the header of C:\Windows\MEMORY.DMP; then event 1001
/// and Kernel-Power 41 in the System log and the WER kernel reports fill in crashes whose dump is gone or unreadable.
/// One crash recorded in several places becomes one item listing every source. Never throws.
/// </summary>
public static class CrashService
{
    public const int Days = 365;
    public const int RecentDays = 30;
    public const int MaxDumps = 50;
    public const int MaxCrashes = 50;
    private const int MaxEvents = 200;

    private static string WinDir => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    public static string MinidumpFolder => Path.Combine(WinDir, "Minidump");
    public static string MemoryDumpPath => Path.Combine(WinDir, "MEMORY.DMP");

    public static string[] WerFolders
    {
        get
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows", "WER");
            return new[] { Path.Combine(root, "ReportArchive"), Path.Combine(root, "ReportQueue") };
        }
    }

    public static bool IsRecent(CrashItem c) => c.Time >= DateTime.Now.AddDays(-RecentDays);

    /// <summary>True when a path is inside the Windows folder, where Explorer would offer to change permissions for a standard user.</summary>
    public static bool IsUnderWindows(string path) =>
        path.Length > 0 && Path.GetFullPath(path).StartsWith(WinDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    public static CrashScan Scan()
    {
        var sw = Stopwatch.StartNew();
        var scan = new CrashScan { Elevated = Elevation.IsElevated() };
        var items = new List<CrashItem>();
        try { ReadMinidumps(scan, items); } catch (Exception ex) { scan.MinidumpNote = "The Minidump folder could not be read: " + ex.Message; }
        try { ReadMemoryDump(scan, items); } catch (Exception ex) { scan.MemoryDumpNote = "MEMORY.DMP could not be read: " + ex.Message; }
        try { ReadEvents(scan, items); } catch (Exception ex) { scan.EventNote = "The System log could not be read: " + ex.Message; }
        try { ReadWer(scan, items); } catch (Exception ex) { scan.WerNote = "The error reports could not be read: " + ex.Message; }

        var resolver = new DriverResolver();
        foreach (var c in items)
        {
            try { Finish(c, resolver); }
            catch (Exception ex) { c.CauseReason = "The cause could not be worked out: " + ex.Message; }
        }
        scan.Crashes = items.OrderByDescending(c => c.Time).Take(MaxCrashes).ToList();
        AssignSeverity(scan.Crashes, DateTime.Now);
        Log.Info("crash", $"Crash scan: {scan.Crashes.Count} crash(es); {scan.MinidumpsRead} minidump(s) read, {scan.MinidumpsFailed} unreadable; " +
                          $"{scan.LiveReports} live kernel report(s) not counted; elevated {scan.Elevated}; {sw.ElapsedMilliseconds} ms");
        return scan;
    }

    // ------------------------------------------------------------------ dumps
    /// <summary>Reads the dumps in a folder (the Minidump folder; the self-test passes a temp folder of synthetic ones).</summary>
    internal static void ReadMinidumps(CrashScan scan, List<CrashItem> items, string? folderOverride = null)
    {
        var folder = folderOverride ?? MinidumpFolder;
        if (!Directory.Exists(folder))
        {
            scan.MinidumpNote = "There is no Minidump folder: Windows has not saved a small dump on this PC, or it has been cleaned up.";
            return;
        }
        string[] files;
        try
        {
            files = Directory.GetFiles(folder, "*.dmp");
        }
        catch (UnauthorizedAccessException)
        {
            scan.MinidumpNote = "The Minidump folder can only be read as administrator. Use Restart as administrator to read the dumps and name the drivers.";
            return;
        }
        if (files.Length == 0)
        {
            scan.MinidumpNote = "The Minidump folder is empty: the dumps were deleted (Disk Cleanup and Storage Sense remove them) or none was written.";
            return;
        }
        var newest = files.Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc).Take(MaxDumps).ToList();
        var failures = new List<string>();
        foreach (var f in newest)
        {
            var dump = CrashDumpParser.Parse(f.FullName, headerOnly: false, out var error);
            if (dump is null)
            {
                scan.MinidumpsFailed++;
                failures.Add(f.Name + ": " + error);
                continue;
            }
            scan.MinidumpsRead++;
            items.Add(FromDump(dump, f.FullName, f.LastWriteTime, CrashSource.Minidump));
        }
        scan.MinidumpNote = $"{scan.MinidumpsRead} of {files.Length} dump(s) read" + (files.Length > MaxDumps ? $" (the newest {MaxDumps})" : "") +
                            (failures.Count > 0 ? ". Not read: " + string.Join("; ", failures.Take(3)) : ".");
        if (failures.Count > 0) Log.Warn("crash", "Unreadable minidump(s): " + string.Join("; ", failures));
    }

    private static void ReadMemoryDump(CrashScan scan, List<CrashItem> items)
    {
        var path = MemoryDumpPath;
        var fi = new FileInfo(path);
        if (!fi.Exists)
        {
            scan.MemoryDumpNote = "No MEMORY.DMP (the larger dump Windows keeps of the last crash).";
            return;
        }
        var dump = CrashDumpParser.Parse(path, headerOnly: true, out var error);
        if (dump is null)
        {
            scan.MemoryDumpNote = error?.Contains("administrator") == true
                ? $"MEMORY.DMP ({Fmt.Bytes(fi.Length)}, written {Fmt.DateTime(fi.LastWriteTime)}) is there, so Windows crashed at least once; reading it needs administrator rights."
                : $"MEMORY.DMP ({Fmt.Bytes(fi.Length)}, written {Fmt.DateTime(fi.LastWriteTime)}) is there but was not read: {error}";
            return;
        }
        scan.MemoryDumpNote = $"MEMORY.DMP ({Fmt.Bytes(fi.Length)}, {dump.DumpTypeText}): header read; it has no triage driver list, so a debugger is needed to name the driver from it alone.";
        var time = dump.CrashTimeUtc?.ToLocalTime() ?? fi.LastWriteTime;
        var match = Match(items, dump.BugCheckCode, dump.Parameters, time, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15));
        if (match is not null)
        {
            if (!match.Sources.Contains(CrashSource.MemoryDump)) match.Sources.Add(CrashSource.MemoryDump);
            return;
        }
        var item = FromDump(dump, path, fi.LastWriteTime, CrashSource.MemoryDump);
        items.Add(item);
    }

    internal static CrashItem FromDump(DumpInfo dump, string path, DateTime fileTime, CrashSource source) => new()
    {
        Time = dump.CrashTimeUtc?.ToLocalTime() ?? fileTime,
        TimeIsCrashTime = dump.CrashTimeUtc is not null,
        Code = dump.BugCheckCode,
        Parameters = (ulong[])dump.Parameters.Clone(),
        HasParameters = true,
        Sources = new List<CrashSource> { source },
        DumpPath = path,
        Dump = dump
    };

    // ------------------------------------------------------------------ events
    private static void ReadEvents(CrashScan scan, List<CrashItem> items)
    {
        var ms = (long)TimeSpan.FromDays(Days).TotalMilliseconds;
        var query = new EventLogQuery("System", PathType.LogName, $"*[System[(EventID=1001 or EventID=41) and TimeCreated[timediff(@SystemTime) <= {ms}]]]") { ReverseDirection = true };
        int bugchecks = 0, power = 0, read = 0; // power counts only 41s with a non-zero BugcheckCode
        try
        {
            using var reader = new EventLogReader(query);
            for (var rec = reader.ReadEvent(); rec is not null && read < MaxEvents * 4; rec = reader.ReadEvent())
            {
                using (rec)
                {
                    read++;
                    var record = rec;
                    var added = HandleEvent(items, rec.Id, rec.ProviderName ?? "", Fields(rec), () =>
                    {
                        try { return record.FormatDescription() ?? ""; } catch { return ""; }
                    }, rec.TimeCreated?.ToLocalTime() ?? DateTime.MinValue, rec.RecordId?.ToString() ?? "", scan.Elevated);
                    if (added == CrashSource.BugCheckEvent) bugchecks++;
                    else if (added == CrashSource.KernelPowerEvent) power++;
                }
            }
            scan.EventNote = $"System log, last {Days} days: {bugchecks} bugcheck event(s) (1001), {power} restart(s) after a bugcheck (Kernel-Power 41).";
        }
        catch (EventLogNotFoundException)
        {
            scan.EventNote = "The System log is not present.";
        }
        catch (UnauthorizedAccessException)
        {
            scan.EventNote = "The System log could not be read (access denied).";
        }
    }

    /// <summary>The provider of event 1001 for a bugcheck: Microsoft-Windows-WER-SystemErrorReporting, whose legacy source name is "BugCheck".</summary>
    public static bool IsBugCheckProvider(string provider) =>
        provider.Contains("WER-SystemErrorReporting", StringComparison.OrdinalIgnoreCase) || provider.Contains("BugCheck", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// One System log event: a 1001 bugcheck event, or a Kernel-Power 41 whose BugcheckCode is not zero, becomes or joins
    /// a crash. A 41 with code 0 (power loss, a held power button, a hard reset) is not a bugcheck and adds nothing.
    /// Returns what was added, or null.
    /// </summary>
    internal static CrashSource? HandleEvent(List<CrashItem> items, int eventId, string provider, IReadOnlyDictionary<string, string> fields, Func<string> message,
        DateTime time, string recordId, bool elevated)
    {
        if (eventId == 1001 && IsBugCheckProvider(provider))
        {
            var text = fields.TryGetValue("param1", out var p1) && p1.Length > 0 ? p1 : message();
            var ev = CrashFallback.Parse1001(text, fields.GetValueOrDefault("param2"), fields.GetValueOrDefault("param3")) ?? CrashFallback.Parse1001(message());
            if (ev is null) return null;
            AddEvent(items, ev, time, recordId, CrashSource.BugCheckEvent, elevated);
            return CrashSource.BugCheckEvent;
        }
        if (eventId == 41 && provider.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase))
        {
            var ev = CrashFallback.ParseKernelPower41(fields);
            if (ev is null) return null;
            AddEvent(items, ev, time, recordId, CrashSource.KernelPowerEvent, elevated);
            return CrashSource.KernelPowerEvent;
        }
        return null;
    }

    /// <summary>
    /// Severity of each crash row. Older than 30 days: Info. In the last 30 days: Warning, or Critical when crashes
    /// repeat: 3 or more in 30 days, or the same probable driver twice (the same bugcheck code twice when no driver is
    /// named), because a repeating crash is the one that needs action.
    /// </summary>
    public static void AssignSeverity(IList<CrashItem> crashes, DateTime now)
    {
        var recent = crashes.Where(c => c.Time >= now.AddDays(-RecentDays)).ToList();
        foreach (var c in crashes)
        {
            c.Status = RowStatus.Info;
            c.StatusReason = $"More than {RecentDays} days ago.";
        }
        foreach (var c in recent)
        {
            var sameDriver = c.CauseModule.Length > 0 ? recent.Count(o => string.Equals(o.CauseModule, c.CauseModule, StringComparison.OrdinalIgnoreCase)) : 0;
            var sameCode = c.CauseModule.Length == 0 ? recent.Count(o => o.CauseModule.Length == 0 && o.Code == c.Code) : 0;
            (c.Status, c.StatusReason) = sameDriver >= 2 ? (RowStatus.Critical, $"{c.CauseModule} is the probable cause of {sameDriver} crashes in the last {RecentDays} days.")
                : sameCode >= 2 ? (RowStatus.Critical, $"{BugCheckTable.Title(c.Code)} happened {sameCode} times in the last {RecentDays} days.")
                : recent.Count >= 3 ? (RowStatus.Critical, $"{recent.Count} crashes in the last {RecentDays} days.")
                : (RowStatus.Warning, $"A crash in the last {RecentDays} days.");
        }
    }

    private static Dictionary<string, string> Fields(EventRecord rec)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var xml = XDocument.Parse(rec.ToXml());
            XNamespace ns = xml.Root?.Name.Namespace ?? "";
            var i = 0;
            foreach (var d in xml.Descendants(ns + "Data"))
            {
                var name = d.Attribute("Name")?.Value;
                fields[string.IsNullOrEmpty(name) ? "param" + ++i : name] = d.Value.Trim();
            }
        }
        catch
        {
        }
        return fields;
    }

    /// <summary>
    /// Folds one event into the list: into the dump it names, or a crash with the same code shortly before it (both
    /// events are logged after the restart, so the crash itself is earlier), or as a crash of its own.
    /// </summary>
    internal static CrashItem AddEvent(List<CrashItem> items, CrashFallback.BugCheckEvent ev, DateTime time, string recordId, CrashSource source, bool elevated)
    {
        CrashItem? match = null;
        if (ev.DumpPath.Length > 0)
        {
            var name = Path.GetFileName(ev.DumpPath);
            match = items.FirstOrDefault(c => c.DumpPath.Length > 0 && string.Equals(Path.GetFileName(c.DumpPath), name, StringComparison.OrdinalIgnoreCase));
        }
        match ??= Match(items, ev.Code, source == CrashSource.KernelPowerEvent && ev.Parameters.All(p => p == 0) ? null : ev.Parameters, time, TimeSpan.FromHours(2), TimeSpan.FromMinutes(10));
        if (match is not null)
        {
            if (!match.Sources.Contains(source)) match.Sources.Add(source);
            if (recordId.Length > 0 && !match.EventRecordIds.Contains(recordId)) match.EventRecordIds.Add(recordId);
            if (source == CrashSource.BugCheckEvent)
            {
                match.EventRecordId = recordId;
                if (ev.ReportId.Length > 0) match.ReportId = ev.ReportId;
                if (match.DumpPath.Length == 0 && ev.DumpPath.Length > 0) match.DumpPath = ev.DumpPath;
            }
            if (!match.HasParameters && ev.Parameters.Any(p => p != 0))
            {
                match.Parameters = ev.Parameters;
                match.HasParameters = true;
            }
            return match;
        }
        var item = new CrashItem
        {
            Time = time,
            TimeIsCrashTime = false,
            Code = ev.Code,
            Parameters = ev.Parameters,
            HasParameters = source == CrashSource.BugCheckEvent || ev.Parameters.Any(p => p != 0),
            Sources = new List<CrashSource> { source },
            DumpPath = ev.DumpPath,
            ReportId = ev.ReportId,
            EventRecordId = source == CrashSource.BugCheckEvent ? recordId : "",
            EventRecordIds = recordId.Length > 0 ? new List<string> { recordId } : new List<string>()
        };
        if (ev.DumpPath.Length > 0)
            item.DumpNote = elevated
                ? (File.Exists(ev.DumpPath) ? "The dump it names could not be read." : "The dump it names has been deleted.")
                : "The dump it names can only be read as administrator (if it is still there).";
        items.Add(item);
        return item;
    }

    /// <summary>A crash with the same code (and parameters, when both are known) whose time is within the window around time.</summary>
    internal static CrashItem? Match(List<CrashItem> items, uint code, ulong[]? parameters, DateTime time, TimeSpan before, TimeSpan after) =>
        items.Where(c => c.Code == code && c.Time >= time - before && c.Time <= time + after
                         && (parameters is null || !c.HasParameters || c.Parameters.SequenceEqual(parameters)))
            .OrderBy(c => Math.Abs((c.Time - time).Ticks))
            .FirstOrDefault();

    // ------------------------------------------------------------------ WER
    private static void ReadWer(CrashScan scan, List<CrashItem> items)
    {
        var found = 0;
        var notes = new List<string>();
        foreach (var root in WerFolders)
        {
            if (!Directory.Exists(root)) continue;
            string[] dirs;
            try
            {
                dirs = Directory.GetDirectories(root);
            }
            catch (UnauthorizedAccessException)
            {
                notes.Add(Path.GetFileName(root) + " needs administrator rights");
                continue;
            }
            foreach (var dir in dirs)
            {
                var parsed = CrashFallback.ParseWerFolderName(Path.GetFileName(dir));
                if (parsed is null) continue;
                var time = SafeCreationTime(dir);
                var report = ReadReportWer(dir);
                var code = report?.Code ?? parsed.Code;
                var module = report?.Module is { Length: > 0 } rm ? rm : parsed.Module;
                var isBlueScreen = report?.EventType.Equals("BlueScreen", StringComparison.OrdinalIgnoreCase) == true;
                var isLive = report?.EventType.Contains("LiveKernel", StringComparison.OrdinalIgnoreCase) == true || (!isBlueScreen && parsed.IsLive);
                if (report?.EventTimeUtc is { } et) time = et.ToLocalTime();
                var match = isLive ? null : Match(items, code, null, time, TimeSpan.FromDays(1), TimeSpan.FromHours(1));
                if (isLive || (parsed.NeedsConfirmation && !isBlueScreen && match is null))
                {
                    scan.LiveReports++;
                    continue;
                }
                found++;
                if (match is not null)
                {
                    if (!match.Sources.Contains(CrashSource.WerReport)) match.Sources.Add(CrashSource.WerReport);
                    match.ReportFolder = dir;
                    if (match.Dump is null && module.Length > 0 && match.CauseModule.Length == 0) match.CauseModule = module;
                    continue;
                }
                items.Add(new CrashItem
                {
                    Time = time,
                    Code = code,
                    Parameters = report?.Parameters ?? new ulong[4],
                    HasParameters = report?.Parameters is not null,
                    Sources = new List<CrashSource> { CrashSource.WerReport },
                    ReportFolder = dir,
                    CauseModule = module
                });
            }
        }
        scan.WerNote = $"{found} kernel crash report(s) from Windows Error Reporting" +
                       (scan.LiveReports > 0 ? $"; {scan.LiveReports} live kernel report(s) not counted (Windows recovered without restarting)" : "") +
                       (notes.Count > 0 ? "; " + string.Join(", ", notes) : "") + ".";
    }

    private static DateTime SafeCreationTime(string dir)
    {
        try { return Directory.GetCreationTime(dir); } catch { return DateTime.MinValue; }
    }

    /// <summary>Report.wer is UTF-16; a standard user usually cannot open a system report, which is fine.</summary>
    private static CrashFallback.WerReport? ReadReportWer(string dir)
    {
        try
        {
            var path = Path.Combine(dir, "Report.wer");
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length > 4 * 1024 * 1024) return null;
            using var sr = new StreamReader(fs, Encoding.Unicode, detectEncodingFromByteOrderMarks: true);
            return CrashFallback.ParseReportWer(sr.ReadToEnd());
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ cause and driver
    internal static void Finish(CrashItem c, DriverResolver resolver)
    {
        var namedByReport = c.Dump is null && c.CauseModule.Length > 0;
        if (namedByReport)
        {
            c.Confidence = CauseConfidence.NamedInReport;
            c.CauseReason = "The Windows Error Reporting report of this crash names this driver; there is no dump to check it against.";
        }
        else
        {
            var cause = CrashAnalysis.Analyze(c.Code, c.Parameters, c.Dump, resolver.IsMicrosoft);
            c.CauseModule = cause.Module;
            c.Confidence = cause.Confidence;
            c.CauseReason = cause.Confidence == CauseConfidence.Unknown && c.Dump is null && c.DumpNote.Length > 0
                ? c.DumpNote + " Without it there is no driver list to match against."
                : cause.Reason;
            if (cause.Entry is not null) c.CauseModule = cause.Entry.Name;
        }
        if (c.CauseModule.Length > 0)
        {
            var stamp = c.Dump?.Modules.FirstOrDefault(m => string.Equals(m.Name, c.CauseModule, StringComparison.OrdinalIgnoreCase))?.TimeDateStamp ?? 0;
            c.Driver = resolver.Resolve(c.CauseModule, stamp);
        }
    }

    /// <summary>Maps a driver file name to its file on disk, its version and company, its service and the device that uses it. Cached per scan.</summary>
    public sealed class DriverResolver
    {
        private Dictionary<string, (string Service, string Path)>? _services;
        private readonly Dictionary<string, CrashDriver> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CrashDriver> _resolved = new(StringComparer.OrdinalIgnoreCase);

        public bool IsMicrosoft(string module) => FileInfo(module).IsMicrosoft;

        public CrashDriver Resolve(string module, uint dumpTimeStamp)
        {
            var key = module + "|" + dumpTimeStamp;
            if (_resolved.TryGetValue(key, out var done)) return done;
            var f = FileInfo(module);
            var d = new CrashDriver
            {
                FileName = f.FileName, Path = f.Path, Version = f.Version, Company = f.Company, Description = f.Description, Product = f.Product,
                ServiceName = f.ServiceName, FileTimeStamp = f.FileTimeStamp, DumpTimeStamp = dumpTimeStamp
            };
            if (d.ServiceName.Length > 0) FindDevice(d);
            _resolved[key] = d;
            return d;
        }

        private CrashDriver FileInfo(string module)
        {
            var name = Path.GetFileName(module.Trim());
            if (!Path.HasExtension(name)) name += ".sys";
            if (_files.TryGetValue(name, out var cached)) return cached;
            var d = new CrashDriver { FileName = name };
            try
            {
                _services ??= LoadServices();
                string? path = null;
                if (_services.TryGetValue(name, out var svc))
                {
                    d.ServiceName = svc.Service;
                    if (File.Exists(svc.Path)) path = svc.Path;
                }
                var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
                path ??= new[] { Path.Combine(sys, "drivers", name), Path.Combine(sys, name) }.FirstOrDefault(File.Exists);
                if (path is not null)
                {
                    d.Path = path;
                    var vi = FileVersionInfo.GetVersionInfo(path);
                    d.Version = vi.FileMajorPart + vi.FileMinorPart + vi.FileBuildPart + vi.FilePrivatePart > 0
                        ? $"{vi.FileMajorPart}.{vi.FileMinorPart}.{vi.FileBuildPart}.{vi.FilePrivatePart}"
                        : (vi.FileVersion ?? "").Trim();
                    d.Company = (vi.CompanyName ?? "").Trim();
                    d.Description = (vi.FileDescription ?? "").Trim();
                    d.Product = (vi.ProductName ?? "").Trim();
                    d.FileTimeStamp = PeTimeStamp(path);
                }
            }
            catch (Exception ex)
            {
                Log.Debug("crash", $"Driver file {name} could not be inspected: {ex.Message}");
            }
            _files[name] = d;
            return d;
        }

        /// <summary>Every kernel and file-system driver service, by the file name of its image.</summary>
        private static Dictionary<string, (string, string)> LoadServices()
        {
            var map = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (root is null) return map;
            foreach (var name in root.GetSubKeyNames())
            {
                try
                {
                    using var k = root.OpenSubKey(name);
                    if (k?.GetValue("Type") is not int type || (type & 0x3) == 0) continue;
                    var image = k.GetValue("ImagePath") as string;
                    var path = image is { Length: > 0 } ? NormalizeImagePath(image) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", name + ".sys");
                    var file = Path.GetFileName(path);
                    if (file.Length > 0 && !map.ContainsKey(file)) map[file] = (name, path);
                }
                catch
                {
                }
            }
            return map;
        }

        /// <summary>\SystemRoot\…, System32\…, \??\C:\… and quoted paths, as a full path.</summary>
        public static string NormalizeImagePath(string image)
        {
            var p = Environment.ExpandEnvironmentVariables(image.Trim().Trim('"'));
            if (p.StartsWith(@"\??\", StringComparison.Ordinal)) p = p[4..];
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (p.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) p = Path.Combine(win, p[12..]);
            else if (p.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase) || p.StartsWith(@"SysWOW64\", StringComparison.OrdinalIgnoreCase)) p = Path.Combine(win, p);
            return p;
        }

        /// <summary>The device (Win32_PnPEntity.Service) that uses the driver's service, and its bound driver package.</summary>
        private static void FindDevice(CrashDriver d)
        {
            try
            {
                var svc = d.ServiceName.Replace("\\", "\\\\").Replace("'", "\\'");
                if (!Wmi.TryQuery($"SELECT Name, PNPDeviceID, Present FROM Win32_PnPEntity WHERE Service = '{svc}'", Wmi.Cimv2, out var devices, out _)
                    && !Wmi.TryQuery($"SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE Service = '{svc}'", Wmi.Cimv2, out devices, out _))
                    return;
                d.DeviceCount = devices.Count;
                var dev = devices.OrderByDescending(o => Wmi.Bool(o, "Present") ?? true).FirstOrDefault();
                if (dev is null) return;
                d.DeviceName = Wmi.Str(dev, "Name");
                d.DeviceInstanceId = Wmi.Str(dev, "PNPDeviceID");
                if (d.DeviceInstanceId.Length == 0) return;
                var id = d.DeviceInstanceId.Replace("\\", "\\\\").Replace("'", "\\'");
                var s = Wmi.First($"SELECT DriverVersion, DriverProviderName, DriverDate FROM Win32_PnPSignedDriver WHERE DeviceID = '{id}'");
                if (s is null) return;
                d.DeviceDriverVersion = Wmi.Str(s, "DriverVersion");
                d.DeviceDriverProvider = Wmi.Str(s, "DriverProviderName");
                d.DeviceDriverDate = Wmi.Date(s, "DriverDate");
            }
            catch (Exception ex)
            {
                Log.Debug("crash", $"Device for service {d.ServiceName} could not be found: {ex.Message}");
            }
        }

        /// <summary>The PE header's TimeDateStamp, read from the first 4 KB of the file.</summary>
        public static uint PeTimeStamp(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var head = new byte[4096];
                var n = fs.Read(head, 0, head.Length);
                if (n < 0x40 || head[0] != 'M' || head[1] != 'Z') return 0;
                var pe = BitConverter.ToInt32(head, 0x3C);
                if (pe <= 0 || pe + 12 > n || head[pe] != 'P' || head[pe + 1] != 'E') return 0;
                return BitConverter.ToUInt32(head, pe + 8);
            }
            catch
            {
                return 0;
            }
        }
    }
}
