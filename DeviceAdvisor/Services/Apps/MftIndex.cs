using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeviceAdvisor.Services.Apps;

public enum IndexMode
{
    /// <summary>Bulk-enumerated from the volume's master file table and kept live by the USN change journal.</summary>
    Mft,

    /// <summary>Walked with FindFirstFileEx and kept live by a FileSystemWatcher.</summary>
    Crawl
}

/// <summary>One file or folder a search matched.</summary>
public sealed class SearchHit
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public string Folder { get; init; } = "";
    public long Size { get; init; } = -1;
    public DateTime Modified { get; init; }
    public bool IsFolder { get; init; }
    public string Volume { get; init; } = "";
    internal int Slot { get; init; }

    /// <summary>The record the slot held when the hit was made, so a later fill can tell if the slot has been reused.</summary>
    internal long Record { get; init; } = -1;

    internal VolumeIndex? Owner { get; init; }

    public string Extension
    {
        get
        {
            if (IsFolder) return "";
            var dot = Name.LastIndexOf('.');
            return dot <= 0 || dot == Name.Length - 1 ? "" : Name[(dot + 1)..].ToLowerInvariant();
        }
    }

    public string TypeBucket => IsFolder ? "Folders" : FileTypes.BucketFor(Extension);
}

/// <summary>Type buckets used by the Quick Search filter chips and the duplicate finder's file-type filter.</summary>
public static class FileTypes
{
    public static readonly string[] Buckets = { "Documents", "Pictures", "Video", "Audio", "Archives", "Mail", "Apps", "Folders" };

    private static readonly Dictionary<string, string> Map = Build();

    private static Dictionary<string, string> Build()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Add(map, "Documents", "doc docx docm dot dotx rtf odt txt md pdf xls xlsx xlsm csv ods ppt pptx pps odp one vsd vsdx epub tex log ini json xml yaml yml");
        Add(map, "Pictures", "jpg jpeg png gif bmp tif tiff webp heic heif svg ico raw cr2 cr3 nef arw dng psd ai xcf avif jfif");
        Add(map, "Video", "mp4 m4v mkv avi mov wmv flv webm mpg mpeg mts m2ts 3gp vob ogv rm rmvb");
        Add(map, "Audio", "mp3 wav flac aac m4a ogg oga wma aiff alac opus mid midi amr ape");
        Add(map, "Archives", "zip rar 7z tar gz bz2 xz iso cab arj lz lzma tgz z wim vhd vhdx");
        Add(map, "Mail", "pst ost msg eml mbox olm edb nsf emlx");
        Add(map, "Apps", "exe msi msix appx dll com bat cmd ps1 vbs jar apk sys scr cpl");
        return map;
    }

    private static void Add(Dictionary<string, string> map, string bucket, string extensions)
    {
        foreach (var e in extensions.Split(' ', StringSplitOptions.RemoveEmptyEntries)) map[e] = bucket;
    }

    public static string BucketFor(string extension) =>
        extension.Length > 0 && Map.TryGetValue(extension, out var bucket) ? bucket : "Other";

}

/// <summary>
/// One indexed root: a whole NTFS volume read straight from its master file table, or a folder walked with
/// FindFirstFileEx when that is not possible.
///
/// The MFT path is the one Everything made the standard: open <c>\\.\X:</c> read-only and bulk-enumerate with
/// <c>DeviceIoControl(FSCTL_ENUM_USN_DATA)</c> in 1 MB buffers, which hands back every file reference number, its
/// parent's, its attributes and its name in a handful of seconds — no directory walk, no per-file open. Paths are
/// then built on demand by following parent references to the volume root. The USN change journal keeps the table
/// current afterwards, and the whole table is written to a binary file so the next open is a load plus a catch-up
/// rather than a rebuild.
/// </summary>
public sealed class VolumeIndex : IDisposable
{
    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.SupportsRecursion);
    private CancellationTokenSource? _journalCts;
    private FileSystemWatcher? _watcher;
    private long _nextCrawlRecord = 16;

    /// <summary>Every crawled path (files and folders) to its slot, so a watcher event is a lookup, not a scan.</summary>
    private Dictionary<string, int>? _crawlSlots;

    /// <summary>Crawled folders only, used to resolve a new file's parent.</summary>
    private Dictionary<string, int>? _crawlFolders;

    /// <summary>Which READ_USN_JOURNAL_DATA size this system accepted, remembered so it is only discovered once.</summary>
    private int _readSizeIndex;

    /// <summary>When this index last showed a sign of progress (Environment.TickCount64), for the stall watchdog.</summary>
    private long _lastBeat = Environment.TickCount64;

    /// <summary>When the running journal catch-up started (Environment.TickCount64), or 0 when none is running.</summary>
    private long _catchUpSince;

    /// <summary>
    /// One journal reader at a time: the poller, an explicit catch-up, and the whole of a $MFT sizes pass (so a change
    /// made during the pass is applied after the pass's raw read of that file, never before it).
    /// </summary>
    private readonly SemaphoreSlim _catchUpGate = new(1, 1);

    /// <summary>The last error a journal round got opening the volume, so a volume locked for an hour logs it once.</summary>
    private int _lastOpenError;

    /// <summary>Set when the $MFT sizes pass timed out: it is not tried again until the index is next opened or rebuilt.</summary>
    private volatile bool _sizesPassTimedOut;

    private volatile bool _disposed;
    private volatile bool _ready;

    /// <summary>
    /// How long a root may go without any sign of progress before it is given up on. Longer than VolumeIo's own
    /// watchdog plus its cancel grace, so a stalled volume request is reported by VolumeIo first; this catches the
    /// calls that cannot be made cancellable (opening the volume, asking for its name, a directory listing).
    /// </summary>
    public static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(90);

    /// <summary>How often a removable drive's journal is read (a fixed drive's follows the setting).</summary>
    public static readonly TimeSpan RemovablePollInterval = TimeSpan.FromSeconds(30);

    public VolumeIndex(string root, bool isVolume)
    {
        Root = root.EndsWith('\\') ? root : root + "\\";
        IsVolume = isVolume;
        Table = new IndexTable { Root = Root };
    }

    public string Root { get; }

    /// <summary>True for a drive root indexed as a volume; false for a folder added by hand.</summary>
    public bool IsVolume { get; }

    public string Label => IsVolume ? Root.TrimEnd('\\') : Root.TrimEnd('\\');
    public IndexTable Table { get; private set; }
    public IndexMode Mode { get; private set; } = IndexMode.Crawl;
    public string FileSystem { get; private set; } = "";
    public uint Serial { get; private set; }
    public ulong JournalId { get; private set; }
    public long LastUsn { get; private set; }
    public DateTime BuiltAt { get; private set; }
    public DateTime CaughtUpAt { get; private set; }

    /// <summary>Usable for searches. False while building, and after the drive was removed or stopped responding.</summary>
    public bool IsReady
    {
        get => _ready;
        private set => _ready = value;
    }

    public string Status { get; private set; } = "Not indexed";

    /// <summary>Why the MFT path was not used, when it was not.</summary>
    public string? FallbackReason { get; private set; }

    /// <summary>Why this index cannot be used now (the drive was removed or changed, or stopped responding); null when fine.</summary>
    public string? Problem { get; private set; }

    /// <summary>A removable drive: its journal is read far less often, so the index never blocks "Safely remove".</summary>
    public bool IsRemovable { get; private set; }

    /// <summary>The change journal could no longer be followed (rolled over or recreated): searchable, but no longer updating.</summary>
    public bool JournalStale { get; private set; }

    /// <summary>True once the size and date arrays exist; they may still be partly unknown.</summary>
    public bool HasMetadata => Table.HasMetadata;

    /// <summary>True when a sizes-and-dates pass has run to the end (see <see cref="IndexTable.MetadataComplete"/>).</summary>
    public bool MetadataComplete => Table.MetadataComplete;

    /// <summary>Records progress for the stall watchdog.</summary>
    internal void Beat() => Volatile.Write(ref _lastBeat, Environment.TickCount64);

    /// <summary>How long since the last sign of progress.</summary>
    internal TimeSpan Silence => TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - Volatile.Read(ref _lastBeat)));

    /// <summary>
    /// True when a journal catch-up has been running, with no sign of progress, for longer than the stall limit:
    /// stuck in a call to the volume that cannot be interrupted. Such an index is left out of searches.
    /// </summary>
    public bool IsStalled
    {
        get
        {
            var since = Volatile.Read(ref _catchUpSince);
            return since != 0 && Environment.TickCount64 - since > StallLimit.TotalMilliseconds && Silence > StallLimit;
        }
    }

    /// <summary>The drive was removed, or a different volume now has its letter: the index is kept, but not searched.</summary>
    private void MarkOffline(string reason)
    {
        Problem = reason;
        Status = reason;
        IsReady = false;
        IndexLog.Write($"{Label}: offline: {reason}");
        StopLiveUpdates();
    }

    /// <summary>The volume stopped answering: no more I/O to it until an explicit rebuild.</summary>
    internal void MarkDead(string reason)
    {
        VolumeHealth.MarkDead(Root, reason);
        Problem = VolumeHealth.Describe(Root, reason);
        Status = Problem;
        IsReady = false;
        StopLiveUpdates();
    }

    /// <summary>DriveInfo.IsReady, which asks the device; only ever called off the UI thread, under the stall watchdog.</summary>
    private bool DriveReady()
    {
        try
        {
            return new DriveInfo(Root).IsReady;
        }
        catch
        {
            return false;
        }
    }
    public int Count => Table.LiveCount;
    public TimeSpan BuildTime { get; private set; }

    /// <summary>Entries added or removed by the journal reader since the index was built.</summary>
    public int JournalUpdates { get; private set; }

    public string ModeText => Mode == IndexMode.Mft
        ? "NTFS index (USN)"
        : "Crawled" + (FallbackReason is null ? "" : " — " + FallbackReason);

    // ==================================================================== building
    /// <summary>
    /// Loads the saved index and catches it up from the journal, or builds it from scratch. Returns a one-line
    /// description of what happened for the status chip and the action log.
    /// </summary>
    public string Open(IndexOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        Beat();
        IndexLog.Write($"{Label}: open (volume={IsVolume}, forceRebuild={options.ForceRebuild}, metadata={options.IndexMetadata})");
        if (VolumeHealth.IsDead(Root, out var dead)) throw new IOException(VolumeHealth.Describe(Root, dead));
        try
        {
            return OpenCore(options, progress, ct, sw);
        }
        catch (VolumeIoTimeoutException ex)
        {
            // The device stopped answering. Crawling it would only stall again on the same device, so give up on
            // this volume, stop all I/O to it, and say why rather than falling through to a directory walk.
            IndexLog.Write($"{Label}: gave up: {ex.Message}");
            MarkDead(ex.Message);
            throw;
        }
        catch (OperationCanceledException)
        {
            IndexLog.Write($"{Label}: cancelled");
            throw;
        }
    }

    private string OpenCore(IndexOptions options, IProgress<string>? progress, CancellationToken ct, Stopwatch sw)
    {
        if (IsVolume)
        {
            // GetDriveType is a local lookup that never touches the device; IsReady does ask it, but this runs on the
            // builder's own thread under the stall watchdog, never on the UI thread.
            try
            {
                IsRemovable = new DriveInfo(Root).DriveType == DriveType.Removable;
            }
            catch
            {
                IsRemovable = false;
            }
            if (!DriveReady()) throw new IOException(Label + " is not ready: it is disconnected, locked, or has no media.");
        }
        Beat();
        (FileSystem, Serial) = IsVolume ? IndexNative.VolumeInfo(Root) : ("", 0);
        Beat();
        IndexLog.Write($"{Label}: file system '{FileSystem}', serial {Serial:X8}, removable={IsRemovable}");

        if (IsVolume && !options.ForceRebuild && IndexStore.TryLoad(this, progress))
        {
            Beat();
            var result = CatchUpLogged(ct, out var applied);
            if (result == CatchUpResult.Dead) throw new VolumeIoTimeoutException(Problem ?? Label + " stopped responding.");
            if (result == CatchUpResult.Offline) throw new IOException(Problem ?? Label + " is not available.");
            if (result is CatchUpResult.Applied or CatchUpResult.Busy)
            {
                IsReady = true;
                BuildTime = sw.Elapsed;
                CaughtUpAt = DateTime.Now;
                StartLiveUpdates(options);
                Status = $"{Count:N0} entries loaded in {Fmt.Duration(sw.Elapsed)} · {applied:N0} journal change(s) applied";
                if (options.IndexMetadata && !Table.MetadataComplete) FillMetadata(progress, ct);
                IndexLog.Write($"{Label}: ready from the saved index: {Status}");
                return Status;
            }
            // Stale: the journal cannot bridge the gap, so the saved table is replaced by a fresh enumeration.
        }

        string? reason = null;
        if (IsVolume && CanUseMft(out reason))
        {
            try
            {
                IndexLog.Write($"{Label}: enumerating the master file table");
                BuildFromMft(options, progress, ct);
                Mode = IndexMode.Mft;
                FallbackReason = null;
                IsReady = true;
                BuiltAt = DateTime.Now;
                CaughtUpAt = DateTime.Now;
                BuildTime = sw.Elapsed;
                if (options.IndexMetadata) FillMetadata(progress, ct);
                if (!_disposed)
                {
                    IndexLog.Write($"{Label}: saving the index");
                    IndexStore.Save(this);
                }
                StartLiveUpdates(options);
                Status = $"{Count:N0} entries in {Fmt.Duration(sw.Elapsed)} from the master file table";
                IndexLog.Write($"{Label}: ready: {Status}");
                return Status;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (VolumeIoTimeoutException)
            {
                throw;
            }
            catch (Exception ex)
            {
                IndexLog.Write($"{Label}: MFT path failed ({ex.GetType().Name}: {ex.Message}); falling back to a crawl");
                reason = ex.Message;
            }
        }

        FallbackReason = reason ?? (IsVolume ? null : "a folder, not a volume");
        IndexLog.Write($"{Label}: crawling ({FallbackReason ?? "no reason given"})");
        BuildFromCrawl(options, progress, ct);
        Mode = IndexMode.Crawl;
        IsReady = true;
        BuiltAt = DateTime.Now;
        CaughtUpAt = DateTime.Now;
        BuildTime = sw.Elapsed;
        StartLiveUpdates(options);
        Status = $"{Count:N0} entries in {Fmt.Duration(sw.Elapsed)} by directory crawl"
                 + (FallbackReason is null ? "" : " — " + FallbackReason);
        IndexLog.Write($"{Label}: ready: {Status}");
        return Status;
    }

    private CatchUpResult CatchUpLogged(CancellationToken ct, out int applied)
    {
        IndexLog.Write($"{Label}: journal catch-up from USN {LastUsn}");
        var result = TryCatchUp(out applied, ct, TimeSpan.FromSeconds(30));
        IndexLog.Write($"{Label}: journal catch-up {result}" + (result == CatchUpResult.Applied ? ", " + applied + " change(s)" : ""));
        return result;
    }

    /// <summary>Whether this volume can be read the fast way, and why not when it cannot.</summary>
    public bool CanUseMft(out string? reason)
    {
        reason = null;
        if (!IsVolume)
        {
            reason = "a folder, not a volume";
            return false;
        }
        if (!Elevation.IsElevated())
        {
            reason = "run as administrator for the instant NTFS index";
            return false;
        }
        DriveInfo drive;
        try
        {
            drive = new DriveInfo(Root);
            // The type first: it is a local lookup. IsReady asks the device, and a network drive is never asked.
            if (drive.DriveType == DriveType.Network)
            {
                reason = "network drives have no local change journal";
                return false;
            }
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
            {
                reason = drive.DriveType + " drives are not read directly";
                return false;
            }
            if (!drive.IsReady)
            {
                reason = "the drive is not ready";
                return false;
            }
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
        if (FileSystem.Length == 0) (FileSystem, Serial) = IndexNative.VolumeInfo(Root);
        if (FileSystem.Equals("ReFS", StringComparison.OrdinalIgnoreCase))
        {
            // ReFS has a change journal, but the rest of this engine is NTFS: the table hangs every path off MFT
            // record 5, and $MFT is what the sizes-and-dates pass reads. Rather than half-support it, ReFS is
            // crawled and says so. Making it work properly means its own root discovery and metadata source.
            reason = "ReFS is not laid out like NTFS, so it is crawled rather than read from a master file table";
            return false;
        }
        if (!FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
        {
            reason = (FileSystem.Length == 0 ? "this file system" : FileSystem) + " has no change journal";
            return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ MFT enumeration
    private void BuildFromMft(IndexOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        using var handle = IndexNative.OpenVolume(Root, out var reason);
        if (handle.IsInvalid) throw new IOException(reason ?? "the volume could not be opened");

        Beat();
        var journal = QueryJournal(handle, Root, ct);
        if (journal is null && Elevation.IsElevated())
        {
            CreateJournal(ct);
            using var retry = IndexNative.OpenVolume(Root, out _);
            if (!retry.IsInvalid) journal = QueryJournal(retry, Root, ct);
        }
        if (journal is null) throw new IOException("the volume has no USN change journal and one could not be created");
        Beat();

        JournalId = journal.Value.Id;
        LastUsn = journal.Value.NextUsn;

        var table = new IndexTable(1 << 18, 1 << 22) { Root = Root };
        // The volume root itself: every path walk ends here.
        table.Add(IndexTable.RootRecord, -1, ReadOnlySpan<char>.Empty, 0x10);

        const int bufferSize = 1 << 20;
        var output = Marshal.AllocHGlobal(bufferSize);
        var input = Marshal.AllocHGlobal(32);
        var abandoned = false;
        try
        {
            ulong start = 0;
            // MFT_ENUM_DATA_V1 is 28 bytes of fields that the compiler pads to 32; older systems only know the
            // 24-byte V0. Try the padded size first and step down rather than guessing which one this build wants.
            var sizes = new[] { 32, 28, 24 };
            var sizeIndex = 0;
            var records = 0;
            var sw = Stopwatch.StartNew();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var inputSize = sizes[sizeIndex];
                for (var i = 0; i < 32; i += 8) Marshal.WriteInt64(input, i, 0);
                Marshal.WriteInt64(input, 0, (long)start);
                Marshal.WriteInt64(input, 8, 0);
                Marshal.WriteInt64(input, 16, journal.Value.MaxUsn > 0 ? journal.Value.MaxUsn : long.MaxValue);
                if (inputSize > 24)
                {
                    Marshal.WriteInt16(input, 24, 2);
                    Marshal.WriteInt16(input, 26, 3);
                }

                var answered = VolumeIo.Control(handle, IndexNative.FSCTL_ENUM_USN_DATA, input, inputSize,
                    output, bufferSize, out var returned, out var error, VolumeIo.BulkTimeout, ct, "FSCTL_ENUM_USN_DATA on " + Label);
                Beat();
                if (!answered)
                {
                    if (error == IndexNative.ERROR_HANDLE_EOF) break;
                    if (records == 0 && sizeIndex < sizes.Length - 1 &&
                        error is IndexNative.ERROR_INVALID_PARAMETER or IndexNative.ERROR_NOT_SUPPORTED or IndexNative.ERROR_INVALID_USER_BUFFER)
                    {
                        sizeIndex++;
                        continue;
                    }
                    throw new IOException("FSCTL_ENUM_USN_DATA failed (Win32 error " + error + ")");
                }
                if (returned <= 8) break;
                if (returned > bufferSize) throw new IOException("FSCTL_ENUM_USN_DATA returned more than the buffer holds");

                // The next starting file reference must move forward; if it ever does not, stop rather than read the
                // same stretch of the table for ever.
                var next = (ulong)Marshal.ReadInt64(output, 0);
                if (next <= start)
                {
                    IndexLog.Write($"{Label}: FSCTL_ENUM_USN_DATA did not advance (at {start}); stopping the enumeration");
                    break;
                }
                start = next;
                var offset = 8;
                while (offset + 60 <= returned)
                {
                    var length = Marshal.ReadInt32(output, offset);
                    if (length <= 0 || offset + length > returned) break;
                    AddUsnRecord(table, output + offset, length);
                    offset += length;
                    records++;
                }
                if (progress is not null && records % 100_000 < 4096)
                    progress.Report($"Reading the master file table… {records:N0} entries in {Fmt.Duration(sw.Elapsed)}");
            }
            Table = table;
            IndexLog.Write($"{Label}: {records:N0} MFT entries read in {Fmt.Duration(sw.Elapsed)}");
            if (progress is not null) progress.Report($"{records:N0} entries read in {Fmt.Duration(sw.Elapsed)}.");
        }
        catch (VolumeIoAbandonedException)
        {
            abandoned = true; // the driver still owns both buffers
            throw;
        }
        finally
        {
            if (!abandoned)
            {
                Marshal.FreeHGlobal(output);
                Marshal.FreeHGlobal(input);
            }
        }
    }

    /// <summary>
    /// The fields of one USN record, whichever version it is. NTFS numbers a file with a 48-bit MFT record number
    /// and a 16-bit sequence number in the top bits; the sequence changes when a record is reused, so the index
    /// keys on the record number alone. That mask has to be applied to <b>both</b> layouts: a V3 record's
    /// FILE_ID_128 carries exactly the same 64-bit value in its low half, sequence number included, so reading it
    /// raw would mean the volume root never matched record 5 and every path walk dead-ended at its own leaf.
    /// </summary>
    private readonly record struct UsnFields(long Record, long Parent, int Attributes, int NameOffset, int NameLength, uint Reason, ushort Sequence);

    private const long RecordMask = 0x0000FFFFFFFFFFFF;

    private static bool TryReadUsnRecord(IntPtr p, int length, out UsnFields fields)
    {
        fields = default;
        var major = (int)(ushort)Marshal.ReadInt16(p, 4);
        long record, parent, reference;
        int nameOffset, nameLength, attributes;
        uint reason;
        if (major >= 3)
        {
            if (length < 76) return false;
            // FILE_ID_128: on NTFS the low 64 bits are the same file reference number V2 carries.
            reference = Marshal.ReadInt64(p, 8);
            record = reference & RecordMask;
            parent = Marshal.ReadInt64(p, 24) & RecordMask;
            reason = (uint)Marshal.ReadInt32(p, 56);
            attributes = Marshal.ReadInt32(p, 68);
            nameLength = (ushort)Marshal.ReadInt16(p, 72);
            nameOffset = (ushort)Marshal.ReadInt16(p, 74);
        }
        else
        {
            if (length < 60) return false;
            reference = Marshal.ReadInt64(p, 8);
            record = reference & RecordMask;
            parent = Marshal.ReadInt64(p, 16) & RecordMask;
            reason = (uint)Marshal.ReadInt32(p, 40);
            attributes = Marshal.ReadInt32(p, 52);
            nameLength = (ushort)Marshal.ReadInt16(p, 56);
            nameOffset = (ushort)Marshal.ReadInt16(p, 58);
        }
        if (nameLength <= 0 || nameOffset <= 0 || nameOffset + nameLength > length) return false;
        // The top 16 bits of the reference are the record's sequence number, which changes when the record is reused.
        fields = new UsnFields(record, parent, attributes, nameOffset, nameLength, reason, (ushort)((ulong)reference >> 48));
        return true;
    }

    /// <summary>Exposed so the self-test can parse a synthetic record of either version and check the masking.</summary>
    internal static (long record, long parent, int attributes, string name)? ParseUsnRecordForTest(IntPtr p, int length)
    {
        if (!TryReadUsnRecord(p, length, out var f)) return null;
        unsafe
        {
            return (f.Record, f.Parent, f.Attributes, new string(new ReadOnlySpan<char>((void*)(p + f.NameOffset), f.NameLength / 2)));
        }
    }

    /// <summary>Reads one USN_RECORD_V2 or V3 out of the enumeration buffer into the table.</summary>
    private static void AddUsnRecord(IndexTable table, IntPtr p, int length)
    {
        if (!TryReadUsnRecord(p, length, out var f)) return;
        if (f.Record == IndexTable.RootRecord) return; // already added

        unsafe
        {
            var chars = new ReadOnlySpan<char>((void*)(p + f.NameOffset), f.NameLength / 2);
            table.Add(f.Record, f.Parent, chars, (ushort)(f.Attributes & 0xFFFF), f.Sequence);
        }
    }

    // ------------------------------------------------------------------ journal
    private readonly record struct JournalInfo(ulong Id, long FirstUsn, long NextUsn, long LowestValidUsn, long MaxUsn);

    private static JournalInfo? QueryJournal(SafeFileHandle handle, string root, CancellationToken ct)
    {
        var buffer = Marshal.AllocHGlobal(96);
        var abandoned = false;
        try
        {
            if (!VolumeIo.Control(handle, IndexNative.FSCTL_QUERY_USN_JOURNAL, IntPtr.Zero, 0,
                    buffer, 96, out var returned, out _, VolumeIo.QueryTimeout, ct, "FSCTL_QUERY_USN_JOURNAL on " + root) || returned < 56)
                return null;
            return new JournalInfo(
                (ulong)Marshal.ReadInt64(buffer, 0),
                Marshal.ReadInt64(buffer, 8),
                Marshal.ReadInt64(buffer, 16),
                Marshal.ReadInt64(buffer, 24),
                Marshal.ReadInt64(buffer, 32));
        }
        catch (VolumeIoAbandonedException)
        {
            abandoned = true;
            throw;
        }
        finally
        {
            if (!abandoned) Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// Turns the change journal on when the volume has none. This is the only call in the whole index that is not a
    /// pure read, and it changes no file: <c>FSCTL_CREATE_USN_JOURNAL</c> is the documented way to enable the
    /// journal, the same thing <c>fsutil usn createjournal</c> does. It needs administrator rights and a writable
    /// volume handle, so it is attempted once, only when the journal is genuinely absent.
    /// </summary>
    private void CreateJournal(CancellationToken ct)
    {
        var letter = Root.TrimEnd('\\');
        using var handle = IndexNative.CreateFileW(@"\\.\" + letter,
            IndexNative.GENERIC_READ | 0x40000000 /* GENERIC_WRITE */,
            IndexNative.FILE_SHARE_READ | IndexNative.FILE_SHARE_WRITE, IntPtr.Zero, IndexNative.OPEN_EXISTING,
            IndexNative.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (handle.IsInvalid) return;
        var input = Marshal.AllocHGlobal(16);
        var abandoned = false;
        try
        {
            Marshal.WriteInt64(input, 0, 32L << 20); // MaximumSize
            Marshal.WriteInt64(input, 8, 8L << 20);  // AllocationDelta
            IndexLog.Write($"{Label}: creating the change journal");
            if (VolumeIo.Control(handle, IndexNative.FSCTL_CREATE_USN_JOURNAL, input, 16, IntPtr.Zero, 0, out _, out _,
                    VolumeIo.BulkTimeout, ct, "FSCTL_CREATE_USN_JOURNAL on " + letter))
                ActionLog.Write("app-search", "usn-journal", letter, 0, "created the change journal");
        }
        catch (VolumeIoAbandonedException)
        {
            abandoned = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }
        finally
        {
            if (!abandoned) Marshal.FreeHGlobal(input);
        }
    }

    /// <summary>
    /// Applies everything the journal has recorded since the saved USN. Returns false when the journal has rolled
    /// over or been recreated, which means the saved index is stale and the volume must be enumerated again.
    /// </summary>
    public bool CatchUp(out int applied) => CatchUp(out applied, CancellationToken.None);

    /// <summary>As <see cref="TryCatchUp"/>, true when the index is current (or another reader is making it so).</summary>
    public bool CatchUp(out int applied, CancellationToken ct) =>
        TryCatchUp(out applied, ct, TimeSpan.FromSeconds(30)) is CatchUpResult.Applied or CatchUpResult.Busy;

    /// <summary>
    /// Applies everything the journal has recorded since <see cref="LastUsn"/>. Only one reader runs at a time per
    /// index; <paramref name="wait"/> is how long to wait for another (zero for the poller, which simply skips a
    /// round). A volume that cannot be opened because it has gone, or now holds a different disk, marks the index
    /// offline; one that stops answering marks it dead. Neither is retried until the user asks.
    /// </summary>
    public CatchUpResult TryCatchUp(out int applied, CancellationToken ct, TimeSpan wait)
    {
        applied = 0;
        if (Mode != IndexMode.Mft) return CatchUpResult.Applied;
        if (_disposed) return CatchUpResult.Stale;
        if (VolumeHealth.IsDead(Root)) return CatchUpResult.Dead;
        if (!_catchUpGate.Wait(wait, ct)) return CatchUpResult.Busy;
        Volatile.Write(ref _catchUpSince, Environment.TickCount64);
        Beat();
        try
        {
            using var handle = IndexNative.OpenVolume(Root, out var reason, out var openError);
            Beat();
            if (handle.IsInvalid)
            {
                if (VolumeHealth.IsDead(Root)) return CatchUpResult.Dead;
                switch (openError)
                {
                    case IndexNative.ERROR_FILE_NOT_FOUND or IndexNative.ERROR_PATH_NOT_FOUND or IndexNative.ERROR_INVALID_DRIVE
                        or IndexNative.ERROR_NOT_READY or IndexNative.ERROR_NO_SUCH_DEVICE or IndexNative.ERROR_DEVICE_NOT_CONNECTED:
                        // The drive has gone (unplugged, ejected, no media): the index is kept but not searched.
                        MarkOffline(Label + " is not available (" + (reason ?? "it could not be opened") + "). Reconnect it, then choose Build index.");
                        return CatchUpResult.Offline;
                    case IndexNative.ERROR_ACCESS_DENIED when !Elevation.IsElevated():
                        return CatchUpResult.Stale; // no longer elevated: the saved index cannot be followed, so crawl instead
                    default:
                        // Anything else (the volume locked for a while by chkdsk, a defragmenter or a backup, or a passing
                        // refusal) is tried again next round rather than taken as the drive having gone.
                        if (openError != _lastOpenError)
                            IndexLog.Write($"{Label}: the volume could not be opened just now ({reason}); trying again next round");
                        _lastOpenError = openError;
                        return CatchUpResult.Busy;
                }
            }
            _lastOpenError = 0;
            var journal = QueryJournal(handle, Root, ct);
            Beat();
            if (journal is null) return CatchUpResult.Stale;
            if (journal.Value.Id != JournalId)
            {
                // A different journal: either it was recreated, or this letter now holds a different volume.
                var (_, serial) = IndexNative.VolumeInfo(Root);
                if (Serial != 0 && serial != 0 && serial != Serial)
                {
                    MarkOffline(Label + " now holds a different volume. Choose Build index to index that one.");
                    return CatchUpResult.Offline;
                }
                return CatchUpResult.Stale;
            }
            if (LastUsn < journal.Value.LowestValidUsn) return CatchUpResult.Stale;   // entries we needed have been trimmed
            if (LastUsn > journal.Value.NextUsn) return CatchUpResult.Stale;          // a position this journal never reached
            applied = ReadJournal(handle, journal.Value, ct);
            return CatchUpResult.Applied;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (VolumeIoTimeoutException ex)
        {
            MarkDead(ex.Message);
            return CatchUpResult.Dead;
        }
        catch (Exception ex)
        {
            IndexLog.Write($"{Label}: journal catch-up failed ({ex.GetType().Name}: {ex.Message})");
            return CatchUpResult.Stale;
        }
        finally
        {
            Volatile.Write(ref _catchUpSince, 0);
            _catchUpGate.Release();
        }
    }

    private int ReadJournal(SafeFileHandle handle, JournalInfo journal, CancellationToken ct)
    {
        const int bufferSize = 1 << 16;
        var output = Marshal.AllocHGlobal(bufferSize);
        var input = Marshal.AllocHGlobal(64);
        var abandoned = false;
        var applied = 0;
        // READ_USN_JOURNAL_DATA_V1 is 44 bytes padded to 48; V0 is 40. Same step-down as the enumeration.
        var sizes = new[] { 48, 44, 40 };
        var sizeIndex = _readSizeIndex;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                for (var i = 0; i < 48; i += 8) Marshal.WriteInt64(input, i, 0);
                Marshal.WriteInt64(input, 0, LastUsn);                    // StartUsn
                Marshal.WriteInt32(input, 8, unchecked((int)0xFFFFFFFF)); // ReasonMask: everything
                Marshal.WriteInt32(input, 12, 0);                         // ReturnOnlyOnClose
                // BytesToWaitFor = 0 is essential: anything else makes the call block until that much new journal
                // data exists, which on a quiet volume is for ever.
                Marshal.WriteInt64(input, 16, 0);                         // Timeout
                Marshal.WriteInt64(input, 24, 0);                         // BytesToWaitFor
                Marshal.WriteInt64(input, 32, (long)journal.Id);
                if (sizes[sizeIndex] > 40)
                {
                    Marshal.WriteInt16(input, 40, 2);
                    Marshal.WriteInt16(input, 42, 3);
                }

                var answered = VolumeIo.Control(handle, IndexNative.FSCTL_READ_USN_JOURNAL, input, sizes[sizeIndex],
                    output, bufferSize, out var returned, out var error, VolumeIo.QueryTimeout, ct, "FSCTL_READ_USN_JOURNAL on " + Label);
                Beat();
                if (!answered)
                {
                    if (error == IndexNative.ERROR_JOURNAL_ENTRY_DELETED) throw new IOException("the journal has rolled over");
                    if (error is IndexNative.ERROR_INVALID_PARAMETER or IndexNative.ERROR_INVALID_USER_BUFFER && sizeIndex < sizes.Length - 1)
                    {
                        sizeIndex++;
                        _readSizeIndex = sizeIndex;
                        continue;
                    }
                    throw new IOException("FSCTL_READ_USN_JOURNAL failed (Win32 error " + error + ")");
                }
                _readSizeIndex = sizeIndex;
                if (returned < 8) break;
                if (returned > bufferSize) throw new IOException("FSCTL_READ_USN_JOURNAL returned more than the buffer holds");
                var next = Marshal.ReadInt64(output, 0);
                var offset = 8;
                var seen = 0;
                _lock.EnterWriteLock();
                try
                {
                    while (offset + 60 <= returned)
                    {
                        var length = Marshal.ReadInt32(output, offset);
                        if (length <= 0 || offset + length > returned) break;
                        if (ApplyJournalRecord(output + offset, length)) applied++;
                        offset += length;
                        seen++;
                    }
                }
                finally
                {
                    _lock.ExitWriteLock();
                }
                // The next USN must move forward; a journal that hands back the same position would otherwise be
                // re-read (and re-applied) for ever.
                var advanced = next > LastUsn;
                LastUsn = Math.Max(LastUsn, next);
                if (seen == 0 || !advanced) break;
            }
        }
        catch (VolumeIoAbandonedException)
        {
            abandoned = true; // the driver still owns both buffers
            throw;
        }
        finally
        {
            if (!abandoned)
            {
                Marshal.FreeHGlobal(output);
                Marshal.FreeHGlobal(input);
            }
        }
        JournalUpdates += applied;
        CaughtUpAt = DateTime.Now;
        return applied;
    }

    private bool ApplyJournalRecord(IntPtr p, int length)
    {
        if (!TryReadUsnRecord(p, length, out var f)) return false;
        var record = f.Record;
        var parent = f.Parent;
        var reason = f.Reason;
        var sequence = f.Sequence;

        unsafe
        {
            var name = new ReadOnlySpan<char>((void*)(p + f.NameOffset), f.NameLength / 2);
            var attr = (ushort)(f.Attributes & 0xFFFF);

            if ((reason & IndexNative.USN_REASON_FILE_DELETE) != 0)
            {
                // The delete of an earlier file that used the same record must not remove the file there now.
                var existing = Table.SlotOf(record);
                var known = existing >= 0 ? Table.SequenceOf(existing) : (ushort)0;
                if (known != 0 && sequence != 0 && known != sequence) return false;
                return Table.Remove(record);
            }

            // A close record carries every reason that built up while the file was open, so one record can be a
            // create or a rename AND a data change AND an attribute change (a copy over an existing file, robocopy, a
            // sync client). Each part is applied on its own below; none of them returns early.
            var changed = false;
            var slot = Table.SlotOf(record);
            if ((reason & (IndexNative.USN_REASON_FILE_CREATE | IndexNative.USN_REASON_RENAME_NEW_NAME)) != 0)
            {
                if (slot >= 0)
                {
                    changed |= Table.Rename(record, parent, name, attr, sequence);
                    // A create on a record the table already holds: it was reused without its old file's delete being
                    // seen, so whatever size it held is not this file's.
                    if ((reason & IndexNative.USN_REASON_FILE_CREATE) != 0 && Table.HasMetadata)
                        Table.SetMetadata(record, IndexTable.SizeChanged, 0);
                }
                else
                {
                    slot = Table.Add(record, parent, name, attr, sequence);
                    // New to the index: its size is read through the file system when needed, never filled by a later
                    // raw $MFT pass from a record the file system may not have written out yet.
                    if (Table.HasMetadata) Table.SetMetadataAt(slot, IndexTable.SizeChanged, 0);
                    changed = true;
                }
            }
            // (A record with only RENAME_OLD_NAME carries the old name; the NEW_NAME record that follows has the new one.)

            // Every record carries the file's attributes as they are now. This is how a file that has been dehydrated
            // to a cloud placeholder (REPARSE_POINT_CHANGE) gains its reparse flag in the index, so nothing hashes it.
            if (slot >= 0 && Table.AttributesOf(slot) != attr)
            {
                Table.SetAttributes(record, attr);
                changed = true;
            }

            // A size change reported with the close makes the recorded size stale, whatever else the record says. It
            // is marked changed, not unknown, so only a stat through the file system refills it.
            if (slot >= 0 && Table.HasMetadata
                && (reason & (IndexNative.USN_REASON_DATA_EXTEND | IndexNative.USN_REASON_DATA_OVERWRITE | IndexNative.USN_REASON_DATA_TRUNCATION)) != 0
                && (reason & IndexNative.USN_REASON_CLOSE) != 0)
            {
                Table.SetMetadata(record, IndexTable.SizeChanged, 0);
                changed = true;
            }
            return changed;
        }
    }

    /// <summary>For the self-test: makes this index look as if a journal read has been stuck for longer than the stall limit.</summary>
    internal void SimulateStallForTest()
    {
        var past = Environment.TickCount64 - (long)StallLimit.TotalMilliseconds - 5000;
        Volatile.Write(ref _catchUpSince, past);
        Volatile.Write(ref _lastBeat, past);
        IsReady = true;
    }

    /// <summary>Applies one synthetic journal record under the write lock (for the self-test's combined-reason checks).</summary>
    internal bool ApplyJournalRecordForTest(IntPtr p, int length)
    {
        _lock.EnterWriteLock();
        try
        {
            return ApplyJournalRecord(p, length);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    // ------------------------------------------------------------------ crawl fallback
    private void BuildFromCrawl(IndexOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        var table = new IndexTable(1 << 14, 1 << 18) { Root = Root };
        table.EnableMetadata();
        var rootSlot = table.Add(IndexTable.RootRecord, -1, ReadOnlySpan<char>.Empty, 0x10);
        var slots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [Root.TrimEnd('\\')] = rootSlot };
        var records = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [Root.TrimEnd('\\')] = IndexTable.RootRecord };
        _nextCrawlRecord = 16;

        // Every path in the tree, folders and files alike, so a watcher event finds its entry by name instead of
        // scanning the whole table for it.
        var byPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [Root.TrimEnd('\\')] = rootSlot };
        var excluded = new HashSet<string>(options.ExcludedFolders.Select(f => f.TrimEnd('\\').ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(Root.TrimEnd('\\'));
        var files = 0;
        var entries = 0;
        var sw = Stopwatch.StartNew();

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            Beat();
            var dir = stack.Pop();
            if (excluded.Contains(dir.ToLowerInvariant())) continue;
            var parentRecord = records.TryGetValue(dir, out var pr) ? pr : IndexTable.RootRecord;

            var handle = IndexNative.FindFirstFileExW(dir + @"\*", 1, out var data, 0, IntPtr.Zero, 2);
            if (handle == new IntPtr(-1)) continue;
            try
            {
                do
                {
                    ct.ThrowIfCancellationRequested();
                    if ((++entries & 0xFF) == 0) Beat(); // a folder of a million files is progress too
                    var name = data.cFileName;
                    if (name is "." or "..") continue;
                    var isDir = (data.dwFileAttributes & 0x10) != 0;
                    // A junction, a symlink, or a cloud or offline placeholder folder is listed but never entered:
                    // walking into a placeholder asks the sync provider to fetch its contents from the network,
                    // and that request can block for as long as the provider likes.
                    var isLink = (data.dwFileAttributes & 0x400) != 0 || (data.dwFileAttributes & IndexNative.DoNotHydrate) != 0;
                    if (!options.IncludeHidden && (data.dwFileAttributes & 0x2) != 0) continue;
                    var record = _nextCrawlRecord++;
                    var slot = table.Add(record, parentRecord, name.AsSpan(), (ushort)(data.dwFileAttributes & 0xFFFF));
                    var path = dir + "\\" + name;
                    byPath[path] = slot;
                    if (!isDir)
                    {
                        var size = ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                        var write = ((long)data.ftLastWriteTime.dwHighDateTime << 32) | (uint)data.ftLastWriteTime.dwLowDateTime;
                        table.SetMetadataAt(slot, size, IndexNative.UtcTicks(write));
                        files++;
                        continue;
                    }
                    slots[path] = slot;
                    records[path] = record;
                    table.SetMetadataAt(slot, 0, 0);
                    if (!isLink) stack.Push(path); // never walk a junction: one loop is one wrong answer
                } while (IndexNative.FindNextFileW(handle, out data));
            }
            finally
            {
                IndexNative.FindClose(handle);
            }
            if (progress is not null && files % 20000 < 200)
                progress.Report($"Crawling {Root}… {files:N0} files in {Fmt.Duration(sw.Elapsed)}");
        }
        // A crawl reads every size and date as it goes, so its metadata is complete by construction.
        table.MetadataComplete = true;
        // Swap the finished table in under the write lock: a search or a sweep may be reading the old one.
        _lock.EnterWriteLock();
        try
        {
            _crawlFolders = slots;
            _crawlSlots = byPath;
            Table = table;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
        progress?.Report($"{files:N0} files crawled in {Fmt.Duration(sw.Elapsed)}.");
    }

    // ------------------------------------------------------------------ metadata
    /// <summary>
    /// Runs the optional sizes-and-dates pass. Failing it is not fatal: rows fill lazily instead, and because the
    /// table is only marked complete when the pass reaches the end, the next open runs it again. A volume that stops
    /// answering during the pass is marked dead and the timeout is rethrown, so nothing carries on using it.
    /// </summary>
    public string FillMetadata(IProgress<string>? progress, CancellationToken ct)
    {
        if (Mode != IndexMode.Mft) return "Sizes and dates came from the crawl.";
        if (VolumeHealth.IsDead(Root, out var dead)) return VolumeHealth.Describe(Root, dead);
        if (_sizesPassTimedOut)
            return "Sizes and dates were not read again: part of $MFT did not answer last time. They are filled as rows are shown, and read again when the index is next opened.";
        var reader = new MftMetadataReader();
        if (!reader.CanRead(Root, out var reason)) return reason ?? "$MFT cannot be read here.";

        // The journal is held back for the whole pass: the poller skips its rounds meanwhile, and afterwards replays
        // from where it stood before the pass. So a change made while the pass runs is applied after the pass's (raw,
        // possibly older) read of that file, never before it. The table's write lock is only taken per chunk.
        if (!_catchUpGate.Wait(TimeSpan.FromSeconds(30), ct))
            return "Sizes and dates were not read: the change journal was busy. They will be filled as rows are shown.";
        Volatile.Write(ref _catchUpSince, Environment.TickCount64);
        try
        {
            var sw = Stopwatch.StartNew();
            Beat();
            IndexLog.Write($"{Label}: reading sizes and dates from $MFT");
            var (filled, complete) = reader.Fill(Root, Table, _lock, Beat, progress, ct);
            IndexLog.Write($"{Label}: {filled:N0} sizes and dates read in {Fmt.Duration(sw.Elapsed)}" + (complete ? "" : " (incomplete; it runs again next time)"));
            return $"{filled:N0} sizes and dates read from $MFT in {Fmt.Duration(sw.Elapsed)}" + (complete ? "." : "; the rest will be filled as rows are shown.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (VolumeIoAbandonedException ex)
        {
            // The driver would not even give the request back after it was cancelled: the volume is wedged.
            IndexLog.Write($"{Label}: $MFT sizes pass stopped: {ex.Message}");
            MarkDead(ex.Message);
            throw;
        }
        catch (VolumeIoTimeoutException ex)
        {
            // A slow or unreadable stretch of $MFT (a bad sector being retried) is not a dead drive: every name is
            // indexed already. The sizes stay incomplete, are filled as rows are shown, and the pass runs again the
            // next time the index is opened or rebuilt (not again in this session). If the drive really has stopped
            // answering, the journal reader's own timeout marks it so.
            _sizesPassTimedOut = true;
            IndexLog.Write($"{Label}: $MFT sizes pass timed out ({ex.Message}); the name index is kept and the pass runs again next time");
            return "Sizes and dates could not all be read: part of $MFT did not answer in time. They are filled as rows are shown, and read again next time.";
        }
        catch (Exception ex)
        {
            IndexLog.Write($"{Label}: $MFT sizes pass failed ({ex.GetType().Name}: {ex.Message})");
            return "Sizes and dates could not be read from $MFT (" + ex.Message + "); they will be filled as rows are shown.";
        }
        finally
        {
            Volatile.Write(ref _catchUpSince, 0);
            _catchUpGate.Release();
        }
    }

    /// <summary>
    /// Fills size and date for the rows a result list is about to show, when the bulk pass did not. Each row is looked
    /// up through the file system with no lock held (it is I/O, and may be slow); the results are then written back
    /// under a short write lock, only to entries that still hold the same record. Returns what was read, by slot, so
    /// the caller never has to read the table outside the lock.
    /// </summary>
    public Dictionary<int, (long size, DateTime modified)> FillVisible(IReadOnlyList<SearchHit> hits, CancellationToken ct)
    {
        var read = new Dictionary<int, (long size, DateTime modified)>();
        if (hits.Count == 0 || !IsReady || VolumeHealth.IsDead(Root)) return read;
        var stats = new List<(int slot, long record, long size, long ticks)>(hits.Count);
        foreach (var hit in hits)
        {
            ct.ThrowIfCancellationRequested();
            if (hit.Path.Length == 0 || !IndexNative.StatFileTicks(hit.Path, out var size, out var ticks)) continue;
            stats.Add((hit.Slot, hit.Record, size, ticks));
            read[hit.Slot] = (size, ticks <= 0 ? DateTime.MinValue : new DateTime(ticks, DateTimeKind.Utc).ToLocalTime());
        }
        if (stats.Count == 0) return read;
        _lock.EnterWriteLock();
        try
        {
            Table.EnableMetadata();
            foreach (var (slot, record, size, ticks) in stats)
            {
                // The slot may have been reused, or its entry renamed, while the lock was not held: leave it be.
                if (!Table.IsLive(slot) || Table.RecordOf(slot) != record || Table.SizeOf(slot) >= 0) continue;
                Table.SetMetadataAt(slot, size, ticks);
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
        return read;
    }

    // ------------------------------------------------------------------ live updates
    private void StartLiveUpdates(IndexOptions options)
    {
        StopLiveUpdates();
        if (!options.LiveUpdates || _disposed) return;
        _journalCts = new CancellationTokenSource();
        var ct = _journalCts.Token;

        if (Mode == IndexMode.Mft)
        {
            // A removable drive is read far less often: a volume handle open at the wrong moment makes "Safely
            // remove" refuse the drive. No handle is kept between reads either way.
            var interval = IsRemovable && options.JournalPollInterval < RemovablePollInterval ? RemovablePollInterval : options.JournalPollInterval;
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(interval, ct);
                        // Never queue behind the $MFT pass or an explicit catch-up: skip the round instead.
                        switch (TryCatchUp(out _, ct, TimeSpan.Zero))
                        {
                            case CatchUpResult.Stale:
                                JournalStale = true;
                                Status = "The change journal can no longer be followed (it rolled over or was recreated). Rebuild the index to catch up.";
                                IndexLog.Write($"{Label}: the journal can no longer be followed; live updates stop until a rebuild");
                                return;
                            case CatchUpResult.Offline:
                            case CatchUpResult.Dead:
                                return; // the index has already said why, and stopped its own updates
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch
                    {
                    }
                }
            });
            return;
        }

        try
        {
            _watcher = new FileSystemWatcher(Root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 256 * 1024, // the maximum the API accepts; a busy tree overflows a small one
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
            };
            _watcher.Created += (_, e) => CrawlApply(e.FullPath, null);
            _watcher.Deleted += (_, e) => CrawlRemove(e.FullPath);
            _watcher.Changed += (_, e) => CrawlApply(e.FullPath, null);
            _watcher.Renamed += (_, e) =>
            {
                CrawlRemove(e.OldFullPath);
                CrawlApply(e.FullPath, null);
            };
            _watcher.Error += (_, e) => OnWatcherError(e.GetException(), options);
            _watcher.EnableRaisingEvents = true;
        }
        catch
        {
            _watcher = null;
        }
    }

    /// <summary>
    /// The watcher's buffer overflowed, or Windows dropped the handle. Either way the changes in between are gone,
    /// so the only honest recovery is to walk the root again; carrying on would leave the index quietly wrong.
    /// </summary>
    private void OnWatcherError(Exception error, IndexOptions options)
    {
        if (_rebuilding) return;
        _rebuilding = true;
        Status = "Too many changes at once — re-reading " + Label + "…";
        ActionLog.Write("app-search", "watcher-overflow", Root, 0, error.Message);
        _ = Task.Run(() =>
        {
            try
            {
                BuildFromCrawl(options, null, CancellationToken.None);
                CaughtUpAt = DateTime.Now;
                Status = $"{Count:N0} entries · re-read after the watcher fell behind";
            }
            catch (Exception ex)
            {
                Status = "The index could not be re-read after the watcher fell behind: " + ex.Message;
            }
            finally
            {
                _rebuilding = false;
            }
        });
    }

    private volatile bool _rebuilding;

    private void CrawlApply(string path, long? knownSize)
    {
        var byPath = _crawlSlots;
        var folders = _crawlFolders;
        if (byPath is null || folders is null) return;
        try
        {
            var key = path.TrimEnd('\\');
            var parent = Path.GetDirectoryName(key);
            if (parent is null || !folders.TryGetValue(parent.TrimEnd('\\'), out var parentSlot)) return;
            if (!IndexNative.StatFile(path, out var size, out var modified, out var attributes)) return;
            var name = Path.GetFileName(key);
            _lock.EnterWriteLock();
            try
            {
                var ticks = modified == DateTime.MinValue ? 0 : modified.ToUniversalTime().Ticks;
                if (byPath.TryGetValue(key, out var existing) && Table.IsLive(existing))
                {
                    Table.SetMetadataAt(existing, size, ticks);
                    return;
                }
                var parentRecord = Table.RecordOf(parentSlot);
                var record = _nextCrawlRecord++;
                var slot = Table.Add(record, parentRecord, name.AsSpan(), (ushort)((int)attributes & 0xFFFF));
                Table.SetMetadataAt(slot, size, ticks);
                byPath[key] = slot;
                if ((attributes & FileAttributes.Directory) != 0) folders[key] = slot;
                JournalUpdates++;
                CaughtUpAt = DateTime.Now;
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }
        catch
        {
        }
    }

    private void CrawlRemove(string path)
    {
        var byPath = _crawlSlots;
        var folders = _crawlFolders;
        if (byPath is null || folders is null) return;
        try
        {
            var key = path.TrimEnd('\\');
            _lock.EnterWriteLock();
            try
            {
                if (!byPath.TryGetValue(key, out var slot) || !Table.IsLive(slot)) return;
                Table.Remove(Table.RecordOf(slot));
                byPath.Remove(key);
                folders.Remove(key);
                JournalUpdates++;
                CaughtUpAt = DateTime.Now;
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }
        catch
        {
        }
    }

    public void StopLiveUpdates()
    {
        // Cancel only, never Dispose: the poller may be inside a volume request waiting on this token right now, and
        // a disposed token source is what used to turn a clean cancel into freed-while-pending I/O buffers.
        try
        {
            _journalCts?.Cancel();
        }
        catch
        {
        }
        _journalCts = null;
        try
        {
            if (_watcher is not null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
            }
        }
        catch
        {
        }
        _watcher = null;
    }

    // ------------------------------------------------------------------ searching
    /// <summary>
    /// Runs a compiled query over the name pool. The scan is allocation-free — names are matched as spans straight
    /// out of the pool and a path is only built when the query or the result actually needs one.
    /// </summary>
    public void Search(SearchQuery query, List<SearchHit> into, int cap, ref int total, CancellationToken ct)
    {
        _lock.EnterReadLock();
        try
        {
            Span<char> pathBuffer = stackalloc char[1024];
            var count = Table.Count;
            for (var slot = 0; slot < count; slot++)
            {
                // Often enough that a superseded search stops within a keystroke, cheap enough not to matter.
                if ((slot & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                if (!Table.IsLive(slot)) continue;
                var isFolder = Table.IsDirectory(slot);
                if (!query.IncludeHidden && (Table.AttributesOf(slot) & 0x2) != 0) continue;

                var name = Table.NameOf(slot);
                var pathLength = 0;
                if (query.NeedsPath && !Table.TryBuildPath(slot, pathBuffer, out pathLength)) continue;
                var path = query.NeedsPath ? pathBuffer[..pathLength] : ReadOnlySpan<char>.Empty;

                if (!query.Matches(name, path, Table.SizeOf(slot), Table.ModifiedTicksOf(slot), isFolder)) continue;
                total++;
                if (into.Count >= cap) continue;

                var full = Table.PathOf(slot);
                into.Add(new SearchHit
                {
                    Name = new string(name),
                    Path = full,
                    Folder = full.Length > 3 ? full[..Math.Max(3, full.LastIndexOf('\\'))] : full,
                    Size = isFolder ? -1 : Table.SizeOf(slot),
                    Modified = Table.ModifiedOf(slot),
                    IsFolder = isFolder,
                    Volume = Label,
                    Slot = slot,
                    Record = Table.RecordOf(slot),
                    Owner = this
                });
            }
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Every live file entry, for the duplicate finder and the cleaner's sweep.
    ///
    /// Streamed in batches rather than materialised: a caller that stops early (the sweep's 200,000-match cut-off)
    /// really does stop, and the whole volume never sits in a second list. Each batch is read under the read lock,
    /// because the journal reader is mutating the same table — and growing it swaps the arrays out from under a
    /// reader that is not holding the lock.
    /// </summary>
    public IEnumerable<FoundFile> Files(IEnumerable<string> excludedFolders, CancellationToken ct)
    {
        var excluded = excludedFolders.Select(f => f.TrimEnd('\\')).Where(f => f.Length > 0).ToArray();
        const int batchSize = 4096;
        var batch = new List<FoundFile>(batchSize);
        var slot = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            batch.Clear();
            int next;
            _lock.EnterReadLock();
            try
            {
                next = FillFileBatch(slot, batchSize, excluded, batch);
            }
            finally
            {
                _lock.ExitReadLock();
            }
            foreach (var file in batch)
            {
                if (file.Size >= 0)
                {
                    yield return file;
                    continue;
                }
                // The sizes pass never reached this entry (or the journal says it changed): one directory query
                // settles it rather than guessing, because a rule like "0-byte files" turns on the difference between
                // 0 and unknown. Done here, with no lock held: it is file-system I/O and can be slow.
                ct.ThrowIfCancellationRequested();
                if (!IndexNative.StatFile(file.Path, out var size, out var modified, out var accessed, out _)) continue;
                yield return new FoundFile(file.Path, size, accessed, modified, file.Attributes);
            }
            if (next < 0) yield break;
            slot = next;
        }
    }

    /// <summary>
    /// Fills one batch from <paramref name="start"/>. Returns the slot to resume at, or -1 at the end of the table.
    /// The caller holds the read lock; nothing here does I/O or yields, so the lock is never held across either.
    /// Entries whose size is not known come back with a negative size for the caller to look up.
    /// </summary>
    private int FillFileBatch(int start, int max, string[] excluded, List<FoundFile> into)
    {
        Span<char> buffer = stackalloc char[1024];
        var count = Table.Count;
        for (var slot = start; slot < count; slot++)
        {
            if (into.Count >= max) return slot;
            if (!Table.IsLive(slot) || Table.IsDirectory(slot) || Table.IsReparsePoint(slot)) continue;
            if (!Table.TryBuildPath(slot, buffer, out var length)) continue;
            var path = buffer[..length];
            var skip = false;
            foreach (var e in excluded)
            {
                if (path.Length <= e.Length || !path.StartsWith(e, StringComparison.OrdinalIgnoreCase)) continue;
                if (path[e.Length] == '\\')
                {
                    skip = true;
                    break;
                }
            }
            if (skip) continue;
            var full = new string(path);
            var size = Table.SizeOf(slot);
            var modified = Table.ModifiedOf(slot);
            into.Add(new FoundFile(full, size < 0 ? IndexTable.SizeUnknown : size, DateTime.MinValue, modified, (FileAttributes)Table.AttributesOf(slot)));
        }
        return -1;
    }

    public void Dispose()
    {
        _disposed = true;
        IsReady = false;
        StopLiveUpdates();
        // The lock is deliberately not disposed: a search, a sweep or the journal poller may still be inside it on
        // another thread, and disposing a held ReaderWriterLockSlim throws there (or here). It holds no handle
        // until contended and is reclaimed with the index.
    }

    /// <summary>Runs <paramref name="action"/> under the read lock, so the table cannot change underneath it (used to save).</summary>
    internal void UnderReadLock(Action action)
    {
        _lock.EnterReadLock();
        try
        {
            action();
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    // ---- persistence helpers used by IndexStore -----------------------------
    internal void Restore(IndexTable table, IndexMode mode, ulong journalId, long lastUsn, DateTime builtAt, string fileSystem)
    {
        if (mode is not (IndexMode.Mft or IndexMode.Crawl)) throw new InvalidDataException("unknown index mode " + (int)mode);
        Table = table;
        Table.Root = Root;
        Mode = mode;
        JournalId = journalId;
        LastUsn = lastUsn;
        BuiltAt = builtAt;
        if (fileSystem.Length > 0) FileSystem = fileSystem;
    }
}

/// <summary>What a journal catch-up found.</summary>
public enum CatchUpResult
{
    /// <summary>The journal was read and applied; the index is current.</summary>
    Applied,

    /// <summary>Another reader (the poller, a sizes pass) holds the journal; this call did nothing.</summary>
    Busy,

    /// <summary>The journal cannot bridge the gap (rolled over, recreated, or never reached): rebuild.</summary>
    Stale,

    /// <summary>The drive is gone, or its letter now holds a different volume. The index is kept but not searched.</summary>
    Offline,

    /// <summary>The volume stopped answering. No more I/O to it until an explicit rebuild.</summary>
    Dead
}

/// <summary>How an index is built and kept up to date.</summary>
public sealed class IndexOptions
{
    /// <summary>Read sizes and modified dates out of $MFT as a second pass (default on).</summary>
    public bool IndexMetadata { get; set; } = true;

    public bool IncludeHidden { get; set; } = true;
    public bool LiveUpdates { get; set; } = true;
    public bool ForceRebuild { get; set; }
    public TimeSpan JournalPollInterval { get; set; } = TimeSpan.FromSeconds(2);
    public List<string> ExcludedFolders { get; set; } = new();
}
