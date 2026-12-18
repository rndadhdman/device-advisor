using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using DeviceAdvisor.Services.Apps;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DeviceAdvisor.Services;

public enum LogLevel
{
    Debug,
    Info,
    Warn,
    Error,
    Fatal
}

/// <summary>
/// The one diagnostic log: <c>logs\DeviceAdvisor-YYYY-MM-DD.log</c> beside the exe, or under
/// <c>%LocalAppData%\DeviceAdvisor\logs</c> when that folder cannot be written. Callers only enqueue; one background
/// thread appends each batch and closes the file again, so Notepad, a second instance or the scheduled <c>--clean</c>
/// run can hold the file open or append to it as well. Nothing here throws, and nothing waits on the disk except
/// <see cref="Flush"/>.
/// </summary>
public static class Log
{
    private const int MaxQueued = 50_000;
    private const long MaxFileBytes = 64L * 1024 * 1024;
    private const int KeepDays = 30;
    private const string FilePrefix = "DeviceAdvisor-";
    private const string FileSuffix = ".log";
    private const int LastLineMax = 300;
    private const int FlushTimeoutMs = 2000;

    /// <summary>One queued write: the formatted text (with its line breaks) and whether Flush waits for it.</summary>
    private readonly record struct Entry(DateTime Time, string Text, bool Counted);

    private static readonly ConcurrentQueue<Entry> Queue = new();
    private static readonly AutoResetEvent Wake = new(false);
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly object InitGate = new();
    private static readonly List<(string Label, string Value)> Facts = new();

    private static int _queued;
    private static long _enqueued;
    private static long _completed;
    private static long _dropped;
    private static volatile bool _disabled;
    private static volatile bool _initialized;
    private static volatile bool _verbose;
    private static int _shutdown;
    private static string _lastLine = "";
    private static string _folder = "";
    private static DateTime _cappedDay = DateTime.MinValue; // writer thread only

    // The length of each file right after this process's last write (writer thread only, seeded by Init). Used only
    // to notice data that is not log text appearing at the end of the file; writes never go to this position.
    private static readonly Dictionary<string, long> KnownEnd = new(StringComparer.OrdinalIgnoreCase);
    private static long _linesWritten;
    private static Thread? _writer;

    // ------------------------------------------------------------------ public surface
    /// <summary>The folder the log is written to (beside the exe, or the fallback).</summary>
    public static string Folder => _folder;

    /// <summary>The folder beside the exe the log is meant to live in, whether or not it could be used.</summary>
    public static string PreferredFolder { get; private set; } = "";

    /// <summary>
    /// Set before <see cref="Init"/> to log to one folder and nowhere else, without reading apps.json: the auto-update
    /// verbs running as SYSTEM, which must not write into the SYSTEM profile.
    /// </summary>
    public static string? ForcedFolder { get; set; }

    /// <summary>Today's file. A new file starts at midnight (local time).</summary>
    public static string CurrentFile => _folder.Length == 0 ? "" : FileFor(_folder, DateTime.Now);

    /// <summary>True when the folder beside the exe could not be written and the log went to %LocalAppData%.</summary>
    public static bool IsFallback { get; private set; }

    /// <summary>True for the copy installed under Program Files, which logs to %LocalAppData% by design (not a fallback).</summary>
    public static bool InstalledCopy { get; private set; }

    /// <summary>Why the folder beside the exe could not be used.</summary>
    public static string FallbackReason { get; private set; } = "";

    /// <summary>False before <see cref="Init"/>, in a <c>--volumecache</c> helper, or when no folder could be written.</summary>
    public static bool IsEnabled => _initialized && !_disabled;

    public static DateTime SessionStarted { get; private set; } = DateTime.Now;

    /// <summary>The facts written in the session header, for the Diagnostics blade.</summary>
    public static IReadOnlyList<(string Label, string Value)> SessionFacts
    {
        get
        {
            lock (Facts) return Facts.ToList();
        }
    }

    /// <summary>The most recent Info-or-above message with its time; the UI watchdog quotes it when the UI locks up.</summary>
    public static string LastLine => Volatile.Read(ref _lastLine);

    /// <summary>Whether Debug lines are written. Settable at run time; persisting the choice is the caller's job.</summary>
    public static bool Verbose
    {
        get => _verbose;
        set
        {
            if (_verbose == value) return;
            _verbose = value;
            Write(LogLevel.Info, "log", "Verbose logging " + (value ? "on" : "off"));
        }
    }

    public static void Debug(string category, string message, Exception? ex = null) => Write(LogLevel.Debug, category, message, ex);
    public static void Info(string category, string message, Exception? ex = null) => Write(LogLevel.Info, category, message, ex);
    public static void Warn(string category, string message, Exception? ex = null) => Write(LogLevel.Warn, category, message, ex);
    public static void Error(string category, string message, Exception? ex = null) => Write(LogLevel.Error, category, message, ex);
    public static void Fatal(string category, string message, Exception? ex = null) => Write(LogLevel.Fatal, category, message, ex);

    /// <summary>Formats the line on the caller's thread and queues it. Never throws, never touches the disk.</summary>
    public static void Write(LogLevel level, string category, string message, Exception? ex = null)
    {
        if (_disabled || (level == LogLevel.Debug && !_verbose)) return;
        try
        {
            var now = DateTime.Now;
            var text = Format(now, level, category, message, ex);
            if (level >= LogLevel.Info && category != "watchdog")
            {
                var clean = Clean(message);
                if (clean.Length > LastLineMax) clean = clean[..LastLineMax] + "…";
                Volatile.Write(ref _lastLine, now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + category + ": " + clean);
            }
            Enqueue(new Entry(now, text, true), level >= LogLevel.Warn);
        }
        catch
        {
            // Logging must never be the reason anything fails.
        }
    }

    // ------------------------------------------------------------------ session
    /// <summary>
    /// Picks the folder, writes the session header and starts the writer. The first statement of
    /// <c>App.OnStartup</c>; a second call does nothing. A <c>--volumecache</c> helper process logs nothing.
    /// </summary>
    public static void Init(string[] args)
    {
        lock (InitGate)
        {
            if (_initialized) return;
            try
            {
                if (args.Any(a => a.Equals("--volumecache", StringComparison.OrdinalIgnoreCase)))
                {
                    // A throw-away helper that drives one cleanup handler; the parent logs its result.
                    _disabled = true;
                    Queue.Clear();
                    return;
                }

                SessionStarted = DateTime.Now;
                var levelSource = VerboseSource(args);
                _verbose = levelSource is not null;
                ChooseFolder();
                if (_disabled) return;
                var previous = PreviousLastLine();
                WriteHeader(args, levelSource, previous);
                _writer = new Thread(WriterLoop) { IsBackground = true, Name = "DeviceAdvisor.Log" };
                _writer.Start();
            }
            catch
            {
                // Still never throws: the app runs without a log rather than not at all.
            }
            finally
            {
                _initialized = true;
            }
        }
    }

    /// <summary>Writes the closing <c>====</c> line and waits (bounded) for everything queued to reach the disk.</summary>
    public static void Shutdown(int exitCode)
    {
        if (_disabled || !_initialized || Interlocked.Exchange(ref _shutdown, 1) == 1) return;
        try
        {
            var now = DateTime.Now;
            var line = $"==== exited (code {exitCode}) after {Fmt.Duration(now - SessionStarted)} · " +
                       $"{now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} · pid {Environment.ProcessId} ====";
            Enqueue(new Entry(now, line + Environment.NewLine, true), urgent: true);
        }
        catch
        {
        }
        Flush();
    }

    /// <summary>Waits up to two seconds for every line queued so far to be written. Used before a crash box and at exit.</summary>
    public static void Flush()
    {
        if (_disabled || _writer is null) return;
        try
        {
            var target = Interlocked.Read(ref _enqueued);
            var sw = Stopwatch.StartNew();
            Wake.Set();
            while (Interlocked.Read(ref _completed) < target && sw.ElapsedMilliseconds < FlushTimeoutMs)
            {
                Thread.Sleep(5);
                Wake.Set();
            }
        }
        catch
        {
        }
    }

    // ------------------------------------------------------------------ reading back (Diagnostics blade, self-test)
    /// <summary>Size of today's file in bytes, or 0.</summary>
    public static long CurrentFileSize()
    {
        try
        {
            var f = CurrentFile;
            return f.Length > 0 && File.Exists(f) ? new FileInfo(f).Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Lines this process has written to the log so far (kept in memory; nothing is read back).</summary>
    public static long LinesWritten => Interlocked.Read(ref _linesWritten);

    /// <summary>The whole file as text, read while the writer (or another instance) may still be appending.</summary>
    public static string ReadShared(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using var fs = OpenShared(path);
            using var reader = new StreamReader(fs, Utf8);
            return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    // ------------------------------------------------------------------ formatting
    private static string Format(DateTime time, LogLevel level, string category, string message, Exception? ex)
    {
        var sb = new StringBuilder(96 + (message?.Length ?? 0));
        sb.Append(time.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(" | ").Append(LevelText(level))
            .Append(" | t").Append(Environment.CurrentManagedThreadId)
            .Append(" | ").Append(Clean(category))
            .Append(" | ").Append(Clean(message))
            .Append(Environment.NewLine);
        if (ex is not null)
        {
            string detail;
            try
            {
                detail = ex.ToString();
            }
            catch
            {
                detail = ex.GetType().FullName + ": " + ex.Message;
            }
            foreach (var raw in detail.Split('\n'))
            {
                var line = raw.TrimEnd('\r').Replace('\0', ' ');
                if (line.Length == 0) continue;
                sb.Append("    ").Append(line).Append(Environment.NewLine);
            }
        }
        return sb.ToString();
    }

    private static string LevelText(LogLevel level) => level switch
    {
        LogLevel.Debug => "DEBUG",
        LogLevel.Info => "INFO ",
        LogLevel.Warn => "WARN ",
        LogLevel.Error => "ERROR",
        _ => "FATAL"
    };

    private static string Clean(string? s) =>
        string.IsNullOrEmpty(s) ? "" : s.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ');

    private static string FileFor(string folder, DateTime day) =>
        Path.Combine(folder, FilePrefix + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + FileSuffix);

    // ------------------------------------------------------------------ queue and writer
    private static void Enqueue(Entry entry, bool urgent)
    {
        if (Interlocked.Increment(ref _queued) > MaxQueued)
        {
            Interlocked.Decrement(ref _queued);
            Interlocked.Increment(ref _dropped);
            return;
        }
        if (entry.Counted) Interlocked.Increment(ref _enqueued);
        Queue.Enqueue(entry);
        if (urgent) Wake.Set();
    }

    private static void WriterLoop()
    {
        try
        {
            Housekeeping();
        }
        catch
        {
        }

        var batch = new List<Entry>(512);
        var failures = 0;
        var backOff = false;
        while (true)
        {
            try
            {
                if (backOff || Queue.IsEmpty) Wake.WaitOne(250);
                backOff = false;
                while (batch.Count < 20_000 && Queue.TryDequeue(out var e))
                {
                    Interlocked.Decrement(ref _queued);
                    batch.Add(e);
                }
                var dropped = Interlocked.Exchange(ref _dropped, 0);
                if (dropped > 0)
                {
                    var now = DateTime.Now;
                    batch.Add(new Entry(now, Format(now, LogLevel.Warn, "log",
                        $"{dropped:N0} line(s) were dropped: more than {MaxQueued:N0} were waiting, or the file could not be written for 10 s", null), false));
                }
                if (batch.Count == 0) continue;
                if (WriteBatch(batch))
                {
                    failures = 0;
                    continue;
                }

                // The file could not be opened (a program holding it without sharing, a drive gone). Try again for
                // about ten seconds, then let these lines go rather than hold them for ever.
                backOff = true;
                if (++failures < 40) continue;
                Interlocked.Add(ref _dropped, batch.Count); // said in a WARN as soon as a write succeeds again
                Complete(batch, batch.Count);
                batch.Clear();
                failures = 0;
            }
            catch
            {
                backOff = true;
            }
        }
    }

    private static void Complete(List<Entry> entries, int count)
    {
        var counted = 0;
        for (var i = 0; i < count; i++)
            if (entries[i].Counted) counted++;
        if (counted > 0) Interlocked.Add(ref _completed, counted);
    }

    /// <summary>Writes the batch, one open-append-close per day it spans. What was written leaves the batch.</summary>
    private static bool WriteBatch(List<Entry> batch)
    {
        var folder = _folder;
        if (folder.Length == 0) return false;
        var done = 0;
        try
        {
            while (done < batch.Count)
            {
                var day = batch[done].Time.Date;
                var end = done;
                while (end < batch.Count && batch[end].Time.Date == day) end++;
                if (!WriteDay(folder, day, batch, done, end)) return false;
                done = end;
            }
            return true;
        }
        finally
        {
            if (done > 0)
            {
                Complete(batch, done);
                batch.RemoveRange(0, done);
            }
        }
    }

    private static bool WriteDay(string folder, DateTime day, List<Entry> batch, int start, int end)
    {
        if (day == _cappedDay) return true; // over the cap: the rest of the day's lines are let go
        var path = FileFor(folder, day);
        try
        {
            // An append-only handle: Windows puts every write at the end of the file as one piece, so this process,
            // a second instance and the scheduled --clean run can all append at once without overwriting each other.
            // Opened and closed per batch, sharing everything, so Notepad can hold the file open meanwhile.
            using var handle = OpenAppend(path);
            using var fs = new FileStream(handle, FileAccess.Write, 1);
            var length = RandomAccess.GetLength(handle);
            var notes = "";
            if (KnownEnd.TryGetValue(path, out var known) && length > known && FindJunk(path, known, length) is var junkAt and >= 0)
            {
                // Something other than log lines appeared after this process's last write. Seen on a cloud-sync
                // virtual drive right after a build (megabytes of NULs). Say so once and carry on; nothing is removed.
                // The junk seldom ends with a line break, so the warning starts a fresh line.
                notes = Environment.NewLine + Format(DateTime.Now, LogLevel.Warn, "log",
                    $"{length - junkAt:N0} bytes of non-log data appeared at offset {junkAt:N0} (file system or virtual drive issue)", null);
            }
            string text;
            if (length >= MaxFileBytes)
            {
                _cappedDay = day;
                var now = DateTime.Now;
                text = Format(now, LogLevel.Warn, "log",
                    $"This file passed {MaxFileBytes / (1024 * 1024)} MB, so nothing more is written to it. Logging resumes with the next day's file.", null);
            }
            else
            {
                var sb = new StringBuilder();
                for (var i = start; i < end; i++) sb.Append(batch[i].Text);
                text = sb.ToString();
            }
            var bytes = Utf8.GetBytes(notes + text);
            fs.Write(bytes, 0, bytes.Length);
            KnownEnd[path] = RandomAccess.GetLength(handle);
            Interlocked.Add(ref _linesWritten, bytes.AsSpan().Count((byte)'\n'));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Opens <paramref name="path"/> for appending only (FILE_APPEND_DATA, no FILE_WRITE_DATA), creating it if needed.
    /// The position a write is given is ignored for such a handle: every write lands at the current end of the file.
    /// </summary>
    private static SafeFileHandle OpenAppend(string path)
    {
        const uint fileAppendData = 0x0004, fileReadAttributes = 0x0080, synchronize = 0x0010_0000;
        const uint shareAll = 0x1 | 0x2 | 0x4; // read, write, delete
        const uint openAlways = 4, fileAttributeNormal = 0x80;
        var handle = CreateFileW(path, fileAppendData | fileReadAttributes | synchronize, shareAll, IntPtr.Zero, openAlways, fileAttributeNormal, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new IOException(new System.ComponentModel.Win32Exception(error).Message + " (" + path + ")", error);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    /// <summary>
    /// Where data that is not log text starts in the bytes another writer added after <paramref name="from"/>, or -1.
    /// Log text starts a line (a timestamp, a banner or a blank line) and never holds a NUL. Only reads the first
    /// 16 KB of the growth; a file it cannot read counts as fine.
    /// </summary>
    private static long FindJunk(string path, long from, long to)
    {
        try
        {
            using var fs = OpenShared(path);
            var count = (int)Math.Min(to - from, 16 * 1024);
            var buffer = new byte[count];
            fs.Seek(from, SeekOrigin.Begin);
            var read = 0;
            while (read < count)
            {
                var n = fs.Read(buffer, read, count - read);
                if (n <= 0) break;
                read += n;
            }
            if (read == 0) return -1;
            if (buffer[0] is not ((byte)'2' or (byte)'=' or (byte)'\r' or (byte)'\n')) return from;
            var nul = Array.IndexOf(buffer, (byte)0, 0, read);
            if (nul < 0) return -1;
            // The junk starts after the last complete line before the first NUL.
            var lineStart = nul == 0 ? 0 : Array.LastIndexOf(buffer, (byte)'\n', nul - 1) + 1;
            return from + lineStart;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>Removes this log's own daily files older than 30 days, judged by the date in the name only.</summary>
    private static void Housekeeping()
    {
        var folder = _folder;
        if (folder.Length == 0 || !Directory.Exists(folder)) return;
        var cutoff = DateTime.Today.AddDays(-KeepDays);
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(folder, FilePrefix + "????-??-??" + FileSuffix))
        {
            var name = Path.GetFileName(file);
            if (name.Length != FilePrefix.Length + 10 + FileSuffix.Length) continue;
            if (!DateTime.TryParseExact(name.Substring(FilePrefix.Length, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date)) continue;
            if (date >= cutoff) continue;
            try
            {
                File.Delete(file);
                removed++;
            }
            catch
            {
            }
        }
        if (removed > 0) Info("log", $"Removed {removed} log file(s) older than {KeepDays} days");
    }

    // ------------------------------------------------------------------ Init helpers
    private static string? VerboseSource(string[] args)
    {
        if (args.Any(a => a.Equals("--verbose", StringComparison.OrdinalIgnoreCase))) return "--verbose";
        if (string.Equals(Environment.GetEnvironmentVariable("DEVICEADVISOR_LOG"), "debug", StringComparison.OrdinalIgnoreCase))
            return "DEVICEADVISOR_LOG=debug";
        if (ForcedFolder is not null) return null;
        try
        {
            if (AppSettingsStore.GetBool("diagnostics", "verbose", false)) return "the Diagnostics setting";
        }
        catch
        {
        }
        return null;
    }

    private static void ChooseFolder()
    {
        if (ForcedFolder is { Length: > 0 } forced)
        {
            PreferredFolder = forced;
            _folder = forced;
            if (!CanWrite(forced, out var whyForced))
            {
                IsFallback = true;
                FallbackReason = whyForced;
                _disabled = true;
            }
            return;
        }
        var exeDir = "";
        try
        {
            exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? "";
        }
        catch
        {
        }
        if (exeDir.Length == 0) exeDir = AppContext.BaseDirectory;
        var localLogs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceAdvisor", "logs");
        if (Apps.AppPaths.IsUnderProgramFiles(exeDir.TrimEnd('\\')) && !File.Exists(Path.Combine(exeDir, Apps.AppPaths.PortableMarker)))
        {
            // The installed copy: an elevated run could write beside the exe, but those files would outlive an uninstall.
            InstalledCopy = true;
            PreferredFolder = localLogs;
            _folder = localLogs;
            if (!CanWrite(localLogs, out var whyLocal))
            {
                IsFallback = true;
                FallbackReason = whyLocal;
                _disabled = true;
            }
            return;
        }
        PreferredFolder = Path.Combine(exeDir, "logs");
        if (CanWrite(PreferredFolder, out var why))
        {
            _folder = PreferredFolder;
            return;
        }

        IsFallback = true;
        FallbackReason = why;
        var fallback = localLogs;
        _folder = fallback;
        if (!CanWrite(fallback, out var why2))
        {
            // Nowhere to write: run without a log rather than queue lines that can never land.
            FallbackReason = why + " The fallback could not be written either: " + why2;
            _disabled = true;
        }
    }

    private static bool CanWrite(string folder, out string reason)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var file = FileFor(folder, DateTime.Now);
            using (var handle = OpenAppend(file))
                KnownEnd[file] = RandomAccess.GetLength(handle);
            reason = "";
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    /// <summary>The last line the previous session wrote, from the newest log file that has any content.</summary>
    private static string PreviousLastLine()
    {
        try
        {
            var files = Directory.GetFiles(_folder, FilePrefix + "*" + FileSuffix)
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(2);
            foreach (var f in files)
            {
                var last = ReadLastLine(f);
                if (last.Length > 0) return last;
            }
        }
        catch
        {
        }
        return "";
    }

    private static string ReadLastLine(string path)
    {
        try
        {
            using var fs = OpenShared(path);
            if (fs.Length == 0) return "";
            var take = (int)Math.Min(fs.Length, 16 * 1024);
            fs.Seek(-take, SeekOrigin.End);
            var buffer = new byte[take];
            var read = 0;
            while (read < take)
            {
                var n = fs.Read(buffer, read, take - read);
                if (n <= 0) break;
                read += n;
            }
            var lines = Utf8.GetString(buffer, 0, read).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();
            if (lines.Count == 0) return "";
            // Prefer the last log line over the tail of an exception's stack trace.
            var last = lines.LastOrDefault(l => !char.IsWhiteSpace(l[0])) ?? lines[^1];
            return last.Trim();
        }
        catch
        {
            return "";
        }
    }

    private static void WriteHeader(string[] args, string? levelSource, string previous)
    {
        var now = SessionStarted;
        var version = ProductVersion();
        var pid = Environment.ProcessId;
        var file = CurrentFile;
        var facts = new List<(string Label, string Value)>
        {
            ("Product", "Device Advisor " + version),
            ("Started", now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
            ("Executable", Environment.ProcessPath ?? "(unknown)"),
            ("Arguments", args.Length == 0 ? "(none)" : string.Join(" ", args.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a))),
            ("Process", $"PID {pid} · {(Environment.Is64BitProcess ? "64-bit" : "32-bit")} process on a {(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")} OS"),
            ("Machine and user", Environment.MachineName + " · " + Environment.UserDomainName + "\\" + Environment.UserName),
            ("Elevated", Elevation.IsElevated() ? "Yes (administrator)" : "No (standard user)"),
            ("Windows", OsText()),
            (".NET", RuntimeInformation.FrameworkDescription),
            ("Culture", CultureInfo.CurrentCulture.Name + " · UI " + CultureInfo.CurrentUICulture.Name),
            ("Log level", _verbose ? "Debug (from " + levelSource + ")" : "Info"),
            ("Log file", file + (IsFallback ? " (FALLBACK: the folder beside the exe could not be written: " + FallbackReason + ")"
                : InstalledCopy ? " (installed copy: logs go to %LocalAppData%, never into Program Files)" : " (beside the exe)")),
            ("Previous session's last line", previous.Length > 0 ? previous : "(none)")
        };
        lock (Facts)
        {
            Facts.Clear();
            Facts.AddRange(facts);
        }

        var hasContent = false;
        try
        {
            hasContent = File.Exists(file) && new FileInfo(file).Length > 0;
        }
        catch
        {
        }
        var banner = $"==== Device Advisor {version} · started {now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} · pid {pid} ====";
        Enqueue(new Entry(now, (hasContent ? Environment.NewLine : "") + banner + Environment.NewLine, true), urgent: false);
        foreach (var (label, value) in facts.Where(f => f.Label is not ("Product" or "Started")))
            Write(LogLevel.Info, "session", label + ": " + value);
    }

    private static string ProductVersion()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrEmpty(info))
            {
                var plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }
            return asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version ?? asm.GetName().Version?.ToString() ?? "?";
        }
        catch
        {
            return "?";
        }
    }

    private static string OsText()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var display = key?.GetValue("DisplayVersion") as string ?? "";
            var edition = key?.GetValue("EditionID") as string ?? "";
            var ubr = key?.GetValue("UBR") is int u ? "." + u.ToString(CultureInfo.InvariantCulture) : "";
            var v = Environment.OSVersion.Version;
            var name = v.Major == 10 && v.Build >= 22000 ? "Windows 11" : v.Major == 10 ? "Windows 10" : "Windows";
            var parts = new[] { name, edition, display }.Where(p => p.Length > 0);
            return string.Join(" ", parts) + $" · build {v.Major}.{v.Minor}.{v.Build}{ubr} · {RuntimeInformation.OSArchitecture}";
        }
        catch
        {
            return RuntimeInformation.OSDescription;
        }
    }
}
