using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// Where the index gets sizes and modified dates from. <c>FSCTL_ENUM_USN_DATA</c> gives names, parents and
/// attributes but neither a size nor a date, so this is a second, optional pass.
/// </summary>
public interface INtfsMetadata
{
    string Name { get; }

    /// <summary>True when this source can serve the volume at all (file system, elevation, handle).</summary>
    bool CanRead(string root, out string? reason);

    /// <summary>
    /// Fills size and modified date for as many entries of the table as it can. Returns how many it filled.
    /// Anything it leaves alone keeps an unknown size and is filled lazily, per visible row, by the caller.
    /// </summary>
    int Fill(string root, IndexTable table, IProgress<string>? progress, CancellationToken ct);
}

/// <summary>
/// Reads sizes and dates straight out of <c>$MFT</c> through the read-only volume handle: the boot sector gives the
/// cluster geometry and the MFT's first cluster, record 0's <c>$DATA</c> run list gives the MFT's extents, and each
/// FILE record's <c>$STANDARD_INFORMATION</c> and unnamed <c>$DATA</c> give the date and the size.
///
/// Only what the index needs is implemented here — enough of the on-disk format to walk records and two attributes.
/// It never writes: the handle is <c>GENERIC_READ</c> and every operation is a read.
///
/// A raw read bypasses the file system's cache, so what it sees can be older than what the file system knows. Two
/// rules keep that from ever reaching the table: a record is only applied to the entry it really belongs to (its
/// self-reference and its sequence number must match), and only to an entry whose size nobody has set yet (see
/// <see cref="IndexTable.FillIfUnknown"/>). The caller also holds the journal back for the whole pass, so any change
/// made while it runs is applied after it, not before.
/// </summary>
public sealed class MftMetadataReader : INtfsMetadata
{
    /// <summary>NTFS's update-sequence stride: always 512 bytes, whatever the disk's sector size.</summary>
    private const int FixupStride = 512;

    public string Name => "$MFT";

    public bool CanRead(string root, out string? reason)
    {
        reason = null;
        var (fs, _) = IndexNative.VolumeInfo(root);
        if (!fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
        {
            reason = fs.Length == 0 ? "The file system could not be read." : fs + " does not have an $MFT to read.";
            return false;
        }
        if (!Elevation.IsElevated())
        {
            reason = "Reading $MFT needs administrator rights.";
            return false;
        }
        return true;
    }

    public int Fill(string root, IndexTable table, IProgress<string>? progress, CancellationToken ct) =>
        Fill(root, table, null, null, progress, ct).filled;

    /// <summary>
    /// Runs the pass. <paramref name="gate"/>'s write lock is taken only while each parsed chunk is copied into the
    /// table, never across a disk read. <paramref name="heartbeat"/> is called once per chunk so the caller's
    /// watchdog can tell a slow disk from a stuck one. <c>complete</c> is true only if every cluster of $MFT was read;
    /// the table's <see cref="IndexTable.MetadataComplete"/> is set to match.
    /// </summary>
    public (int filled, bool complete) Fill(string root, IndexTable table, ReaderWriterLockSlim? gate, Action? heartbeat,
        IProgress<string>? progress, CancellationToken ct)
    {
        using var handle = IndexNative.OpenVolume(root, out var reason);
        if (handle.IsInvalid) throw new IOException(reason ?? "the volume could not be opened");
        return Fill(handle, root, table, gate, heartbeat, progress, ct);
    }

    internal (int filled, bool complete) Fill(SafeFileHandle handle, string root, IndexTable table, ReaderWriterLockSlim? gate,
        Action? heartbeat, IProgress<string>? progress, CancellationToken ct)
    {
        var geometry = ReadBootSector(handle, root, ct);
        heartbeat?.Invoke();
        var runs = ReadMftRuns(handle, root, geometry, ct);
        heartbeat?.Invoke();
        if (runs.Count == 0) return (0, false);

        Locked(gate, table.EnableMetadata);
        var recordSize = geometry.FileRecordSize;
        var clusterSize = geometry.ClusterSize;

        // Read a megabyte of MFT at a time, which is 1,024 records at the usual 1 KB record size.
        var chunkClusters = Math.Max(1, (1 << 20) / clusterSize);
        var chunkBytes = chunkClusters * clusterSize;
        var buffer = Marshal.AllocHGlobal(chunkBytes);
        var abandoned = false;
        var filled = 0;
        var complete = false;
        var perChunk = Math.Max(1, chunkBytes / recordSize);
        var records = new long[perChunk];
        var sequences = new ushort[perChunk];
        var sizes = new long[perChunk];
        var dates = new long[perChunk];
        try
        {
            long vcn = 0;
            var totalClusters = runs.Sum(r => r.Length);
            while (true)
            {
                if (vcn >= totalClusters)
                {
                    complete = true;
                    break;
                }
                ct.ThrowIfCancellationRequested();
                var take = (int)Math.Min(chunkClusters, totalClusters - vcn);
                // A chunk must not straddle two extents: shorten it to the end of the run it starts in.
                var (lcn, runRemaining) = Locate(runs, vcn);
                if (lcn < 0) break;
                take = (int)Math.Min(take, runRemaining);
                var bytes = take * clusterSize;
                // A short read would leave the previous chunk's records in the tail of the buffer, and parsing
                // those again would stamp the wrong sizes on the wrong files: only a complete chunk is used, and a
                // chunk that cannot be read ends the pass as incomplete (it is tried again on the next open).
                if (!ReadAt(handle, lcn * (long)clusterSize, buffer, bytes, ct, "$MFT read on " + root))
                {
                    IndexLog.Write($"{root}: $MFT could not be read at cluster {lcn}; the sizes pass stops incomplete");
                    break;
                }
                heartbeat?.Invoke();

                var firstRecord = vcn * clusterSize / recordSize;
                var parsed = 0;
                for (var i = 0; i < bytes / recordSize && parsed < perChunk; i++)
                {
                    var expected = firstRecord + i;
                    if (!ParseRecord(buffer + i * recordSize, recordSize, expected, out var sequence, out var size, out var modified)) continue;
                    records[parsed] = expected;
                    sequences[parsed] = sequence;
                    sizes[parsed] = size;
                    dates[parsed] = modified;
                    parsed++;
                }
                var applied = 0;
                Locked(gate, () =>
                {
                    for (var i = 0; i < parsed; i++)
                        if (table.FillIfUnknown(records[i], sequences[i], sizes[i], dates[i]))
                            applied++;
                });
                filled += applied;
                vcn += take;
                if (progress is not null && vcn % (chunkClusters * 32L) < chunkClusters)
                    progress.Report($"Reading sizes and dates from $MFT… {filled:N0} entries");
            }
            if (complete) Locked(gate, () => table.MetadataComplete = true);
        }
        catch (VolumeIoAbandonedException)
        {
            abandoned = true; // the driver still owns the buffer
            throw;
        }
        finally
        {
            if (!abandoned) Marshal.FreeHGlobal(buffer);
        }
        return (filled, complete);
    }

    private static void Locked(ReaderWriterLockSlim? gate, Action action)
    {
        if (gate is null)
        {
            action();
            return;
        }
        gate.EnterWriteLock();
        try
        {
            action();
        }
        finally
        {
            gate.ExitWriteLock();
        }
    }

    // ------------------------------------------------------------------ geometry
    private readonly record struct Geometry(int BytesPerSector, int ClusterSize, long MftStartLcn, int FileRecordSize);

    /// <summary>
    /// The BPB's sectors-per-cluster byte: a plain count up to 0x80; above that (clusters beyond 64 KB, which
    /// Windows allows up to 2 MB) it is a negative power of two, so 0xF4 means 2^(256-244) = 4,096 sectors.
    /// </summary>
    internal static long SectorsPerCluster(byte raw) => raw <= 0x80 ? raw : 1L << Math.Min(62, 256 - raw);

    private static Geometry ReadBootSector(SafeFileHandle handle, string root, CancellationToken ct)
    {
        var buffer = Marshal.AllocHGlobal(4096);
        var abandoned = false;
        try
        {
            if (!ReadAt(handle, 0, buffer, 4096, ct, "boot sector read on " + root)) throw new IOException("the boot sector could not be read");
            var bytesPerSector = (int)(ushort)Marshal.ReadInt16(buffer, 0x0B);
            var sectorsPerCluster = SectorsPerCluster(Marshal.ReadByte(buffer, 0x0D));
            var mftStart = Marshal.ReadInt64(buffer, 0x30);
            var raw = (sbyte)Marshal.ReadByte(buffer, 0x40);
            if (bytesPerSector is < 256 or > 8192 || (bytesPerSector & (bytesPerSector - 1)) != 0)
                throw new IOException("the boot sector does not look like NTFS");
            if (sectorsPerCluster <= 0) throw new IOException("the boot sector reports no sectors per cluster");
            var clusterSize = bytesPerSector * sectorsPerCluster;
            if (clusterSize > 1 << 21) throw new IOException("the boot sector reports an implausible cluster size");
            // Clusters-per-record: positive is a count of clusters, negative is a power of two in bytes.
            long recordSize = raw > 0 ? raw * clusterSize : raw < 0 && raw >= -31 ? 1L << -raw : 0;
            if (recordSize is < 512 or > 65536 || (recordSize & (recordSize - 1)) != 0)
                throw new IOException("the boot sector reports an implausible file record size");
            if (mftStart <= 0) throw new IOException("the boot sector does not say where $MFT starts");
            return new Geometry(bytesPerSector, (int)clusterSize, mftStart, (int)recordSize);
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

    private readonly record struct Run(long Lcn, long Length);

    /// <summary>Record 0 of the MFT describes the MFT itself; its unnamed $DATA run list is where every other record lives.</summary>
    private static List<Run> ReadMftRuns(SafeFileHandle handle, string root, Geometry geometry, CancellationToken ct)
    {
        // Volume reads must be whole sectors: read at least one sector even when a record is smaller.
        var readSize = Math.Max(geometry.FileRecordSize, geometry.BytesPerSector);
        var buffer = Marshal.AllocHGlobal(readSize);
        var abandoned = false;
        try
        {
            if (!ReadAt(handle, geometry.MftStartLcn * geometry.ClusterSize, buffer, readSize, ct, "$MFT record 0 read on " + root))
                return new List<Run>();
            if (!ApplyFixups(buffer, geometry.FileRecordSize)) return new List<Run>();

            var offset = (int)(ushort)Marshal.ReadInt16(buffer, 0x14);
            while (offset > 0 && offset + 16 < geometry.FileRecordSize)
            {
                var type = Marshal.ReadInt32(buffer, offset);
                if (type == -1 || type == 0) break;
                var length = Marshal.ReadInt32(buffer, offset + 4);
                if (length <= 0 || offset + length > geometry.FileRecordSize) break;
                var nonResident = Marshal.ReadByte(buffer, offset + 8) != 0;
                var nameLength = Marshal.ReadByte(buffer, offset + 9);
                if (type == 0x80 && nameLength == 0 && nonResident)
                {
                    if (offset + 0x22 > geometry.FileRecordSize) break;
                    var mappingOffset = (int)(ushort)Marshal.ReadInt16(buffer, offset + 0x20);
                    if (mappingOffset <= 0 || mappingOffset >= length) break;
                    return DecodeRunList(buffer + offset + mappingOffset, length - mappingOffset);
                }
                offset += length;
            }
            return new List<Run>();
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

    /// <summary>NTFS mapping pairs: a nibble-pair header then a signed length and a signed LCN delta.</summary>
    private static List<Run> DecodeRunList(IntPtr p, int maxBytes)
    {
        var runs = new List<Run>();
        var offset = 0;
        long lcn = 0;
        while (offset < maxBytes)
        {
            var header = Marshal.ReadByte(p, offset++);
            if (header == 0) break;
            var lengthBytes = header & 0x0F;
            var offsetBytes = (header >> 4) & 0x0F;
            // Fields wider than 8 bytes do not fit a long: that is a corrupt run list, not a big volume.
            if (lengthBytes == 0 || lengthBytes > 8 || offsetBytes > 8 || offset + lengthBytes + offsetBytes > maxBytes) break;

            long length = 0;
            for (var i = 0; i < lengthBytes; i++) length |= (long)Marshal.ReadByte(p, offset + i) << (i * 8);
            offset += lengthBytes;

            if (offsetBytes == 0)
            {
                // A sparse run: no clusters on disk. The MFT itself is never sparse, so stop.
                break;
            }
            long delta = 0;
            for (var i = 0; i < offsetBytes; i++) delta |= (long)Marshal.ReadByte(p, offset + i) << (i * 8);
            // Sign-extend the delta from its byte width.
            var shift = 64 - offsetBytes * 8;
            delta = delta << shift >> shift;
            offset += offsetBytes;

            lcn += delta;
            if (length <= 0 || lcn < 0) break;
            runs.Add(new Run(lcn, length));
        }
        return runs;
    }

    private static (long lcn, long remaining) Locate(List<Run> runs, long vcn)
    {
        long seen = 0;
        foreach (var run in runs)
        {
            if (vcn < seen + run.Length) return (run.Lcn + (vcn - seen), seen + run.Length - vcn);
            seen += run.Length;
        }
        return (-1, 0);
    }

    // ------------------------------------------------------------------ records
    /// <summary>
    /// Undoes the update-sequence fix-ups: NTFS stamps the last two bytes of every 512-byte stride of a record with a
    /// check value and keeps the real bytes in an array at the top of the record. The stride is 512 on every disk,
    /// 4K-sector ones included; using the sector size instead skipped most fix-ups there and wrote one to the wrong
    /// place. A stride whose check value does not match means a torn or half-written record, which is skipped.
    /// </summary>
    internal static bool ApplyFixups(IntPtr p, int size)
    {
        if (size < FixupStride || Marshal.ReadInt32(p, 0) != 0x454C4946) return false; // "FILE"
        var usaOffset = (int)(ushort)Marshal.ReadInt16(p, 0x04);
        var usaCount = (int)(ushort)Marshal.ReadInt16(p, 0x06);
        if (usaCount < 2 || (usaOffset & 1) != 0 || usaOffset < 0x28 || usaOffset + usaCount * 2 > size) return false;
        if ((long)(usaCount - 1) * FixupStride > size) return false;
        var check = Marshal.ReadInt16(p, usaOffset);
        for (var i = 1; i < usaCount; i++)
        {
            var strideEnd = i * FixupStride - 2;
            if (Marshal.ReadInt16(p, strideEnd) != check) return false;
            Marshal.WriteInt16(p, strideEnd, Marshal.ReadInt16(p, usaOffset + i * 2));
        }
        return true;
    }

    /// <summary>
    /// Parses one FILE record. Besides the fix-ups it checks that the record really is record
    /// <paramref name="expected"/> (NTFS 3.1 records carry their own number at 0x2C; a mismatch means the read landed
    /// somewhere else, or the buffer is misaligned) and returns its sequence number (0x10), which changes whenever
    /// the record is reused for another file.
    /// </summary>
    internal static bool ParseRecord(IntPtr p, int size, long expected, out ushort sequence, out long fileSize, out long modifiedTicks)
    {
        sequence = 0;
        fileSize = IndexTable.SizeUnknown;
        modifiedTicks = 0;
        if (!ApplyFixups(p, size)) return false;

        var flags = (int)(ushort)Marshal.ReadInt16(p, 0x16);
        if ((flags & 0x01) == 0) return false;            // not in use
        if (Marshal.ReadInt64(p, 0x20) != 0) return false; // an extension record; its base carries the data
        var usaOffset = (int)(ushort)Marshal.ReadInt16(p, 0x04);
        if (usaOffset >= 0x30 && (uint)Marshal.ReadInt32(p, 0x2C) != (uint)(expected & 0xFFFFFFFF)) return false;
        sequence = (ushort)Marshal.ReadInt16(p, 0x10);

        var isDirectory = (flags & 0x02) != 0;
        var offset = (int)(ushort)Marshal.ReadInt16(p, 0x14);
        var found = false;
        // Every field read below lies inside the attribute header; the loop and each branch check the record's
        // own bounds first, so a corrupt length or offset can never walk off the end of the buffer.
        while (offset > 0 && offset + 24 <= size)
        {
            var type = Marshal.ReadInt32(p, offset);
            if (type == -1 || type == 0) break;
            var length = Marshal.ReadInt32(p, offset + 4);
            if (length <= 0 || offset + length > size) break;
            var nonResident = Marshal.ReadByte(p, offset + 8) != 0;
            var nameLength = Marshal.ReadByte(p, offset + 9);

            if (type == 0x10 && !nonResident)
            {
                var valueOffset = (int)(ushort)Marshal.ReadInt16(p, offset + 0x14);
                if (valueOffset > 0 && offset + valueOffset + 16 <= size)
                {
                    modifiedTicks = IndexNative.UtcTicks(Marshal.ReadInt64(p, offset + valueOffset + 8));
                    found = true;
                }
            }
            else if (type == 0x80 && nameLength == 0 && offset + (nonResident ? 0x38 : 0x14) <= size)
            {
                fileSize = nonResident
                    ? Marshal.ReadInt64(p, offset + 0x30)   // DataSize of the non-resident header
                    : (uint)Marshal.ReadInt32(p, offset + 0x10);
                if (fileSize < 0) fileSize = IndexTable.SizeUnknown;
                found = true;
            }
            offset += length;
        }
        if (isDirectory) fileSize = 0;
        return found;
    }

    /// <summary>
    /// Reads exactly <paramref name="count"/> bytes at <paramref name="offset"/> through the overlapped, watchdogged
    /// path. False on any error or short read; a stalled device throws <see cref="VolumeIoTimeoutException"/>.
    /// </summary>
    private static bool ReadAt(SafeFileHandle handle, long offset, IntPtr buffer, int count, CancellationToken ct, string what)
    {
        if (offset < 0) return false;
        var read = 0;
        while (read < count)
        {
            if (!VolumeIo.Read(handle, offset + read, buffer + read, count - read, out var chunk, out _, VolumeIo.BulkTimeout, ct, what)
                || chunk <= 0)
                return false;
            read += chunk;
        }
        return true;
    }
}

/// <summary>
/// The fallback: one <c>FindFirstFileEx</c> per path. Far slower over a whole volume, so it is used only for the
/// rows a result list is about to show, and on volumes whose $MFT cannot be read.
/// </summary>
public sealed class Win32Metadata : INtfsMetadata
{
    public string Name => "FindFirstFileEx";

    public bool CanRead(string root, out string? reason)
    {
        reason = null;
        return true;
    }

    /// <summary>Only ever used on demand: filling a whole volume this way would take minutes, so it fills nothing.</summary>
    public int Fill(string root, IndexTable table, IProgress<string>? progress, CancellationToken ct) => 0;
}
