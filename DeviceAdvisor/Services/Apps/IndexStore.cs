using System.Buffers.Binary;
using System.IO;
using System.IO.Hashing;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// The index on disk: one binary file per volume under <c>%LocalAppData%\DeviceAdvisor\Index</c>, named by the
/// volume serial number. The header carries the format version, the serial, the journal identifier and the last USN
/// applied, so opening an app later is a load plus a journal catch-up instead of a fresh enumeration.
///
/// File layout (version 4): magic, version, payload length, XxHash64 of the payload, then the payload. A save goes
/// to a temporary file that is flushed to the disk before it is renamed over the old one, so a crash, a kill or a
/// power cut mid-save leaves either the old index or the new one, never half of one. A load checks the length and
/// the hash before parsing anything, and every count and offset inside is range-checked, so a damaged file is
/// discarded (and the volume rebuilt) instead of being trusted.
/// </summary>
public static class IndexStore
{
    private const uint Magic = 0x58494144; // "DAIX"
    private const int Version = 4; // 4: the table carries sequence numbers and a metadata-complete flag
    private const int HeaderSize = 4 + 4 + 8 + 8;

    /// <summary>Only one save at a time: two saves of the same volume would otherwise share a temporary file.</summary>
    private static readonly object SaveGate = new();

    public static string Folder => Path.Combine(AppPaths.Root, "Index");

    public static string FileFor(VolumeIndex index) =>
        Path.Combine(Folder, (index.Serial != 0 ? index.Serial.ToString("X8") : Sanitise(index.Root)) + ".idx");

    private static string Sanitise(string root)
    {
        var name = root.Replace('\\', '_').Replace(':', '_').Replace('/', '_');
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Trim('_');
    }

    public static bool Save(VolumeIndex index) => SaveTo(index, FileFor(index));

    /// <summary>Saves to a given file (the self-test points this at a temp folder).</summary>
    internal static bool SaveTo(VolumeIndex index, string file)
    {
        if (!index.IsVolume || index.Mode != IndexMode.Mft) return false;
        var temp = file + ".tmp";
        lock (SaveGate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16))
                {
                    // Serialised under the read lock, so the journal reader cannot change the table half-way through
                    // (a table saved while it was changing is exactly the "damaged index" this format guards against).
                    // That part is memory-speed writes into the file cache; the flush to the disk, the slow part, is
                    // done after the lock has been released.
                    index.UnderReadLock(() => WritePayload(index, stream));
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, file, overwrite: true); // a rename on the same volume: atomic
                IndexLog.Write($"{index.Label}: index saved to {file} ({new FileInfo(file).Length:N0} bytes)");
                return true;
            }
            catch (Exception ex)
            {
                IndexLog.Write($"{index.Label}: saving the index failed ({ex.GetType().Name}: {ex.Message})");
                TryDelete(temp);
                return false;
            }
        }
    }

    private static void WritePayload(VolumeIndex index, FileStream stream)
    {
        stream.Write(new byte[HeaderSize]); // placeholder, patched below once the payload is known
        var hashing = new HashingWriteStream(stream);
        using (var w = new BinaryWriter(hashing, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(index.Serial);
            w.Write(index.JournalId);
            w.Write(index.LastUsn);
            w.Write((int)index.Mode);
            w.Write(index.Root);
            w.Write(index.FileSystem);
            w.Write(index.BuiltAt.ToBinary());
            index.Table.Write(w);
        }

        Span<byte> header = stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], Version);
        BinaryPrimitives.WriteInt64LittleEndian(header[8..], hashing.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(header[16..], hashing.Hash.GetCurrentHashAsUInt64());
        stream.Position = 0;
        stream.Write(header);
        stream.Flush(); // into the OS; the caller flushes to the disk outside the lock
    }

    /// <summary>Reads the saved table back. Anything wrong with the file is treated as "no saved index" and the file is removed.</summary>
    public static bool TryLoad(VolumeIndex index, IProgress<string>? progress) => TryLoad(index, progress, FileFor(index));

    internal static bool TryLoad(VolumeIndex index, IProgress<string>? progress, string file)
    {
        TryDelete(file + ".tmp"); // left behind by a save that never finished
        if (!File.Exists(file)) return false;
        try
        {
            progress?.Report("Loading the saved index for " + index.Label + "…");
            IndexLog.Write($"{index.Label}: loading the saved index {file}");
            if (!TryLoadFrom(file, index, out var problem))
            {
                IndexLog.Write($"{index.Label}: saved index not used: {problem}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            IndexLog.Write($"{index.Label}: saved index is damaged ({ex.GetType().Name}: {ex.Message}); discarding it");
            TryDelete(file);
            return false;
        }
    }

    /// <summary>
    /// Validates and loads one index file. Returns false (with the reason) for a file that is fine but belongs to
    /// something else; throws <see cref="InvalidDataException"/> for one that is damaged. Exposed for the self-test.
    /// </summary>
    internal static bool TryLoadFrom(string file, VolumeIndex index, out string? problem)
    {
        problem = null;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        if (stream.Length < HeaderSize) throw new InvalidDataException("the file is shorter than its header");
        Span<byte> header = stackalloc byte[HeaderSize];
        stream.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic) throw new InvalidDataException("not an index file");
        var version = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        if (version != Version)
        {
            problem = "format " + version + " is not the current " + Version;
            TryDeleteQuietly(stream, file);
            return false;
        }
        var length = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
        var expected = BinaryPrimitives.ReadUInt64LittleEndian(header[16..]);
        if (length != stream.Length - HeaderSize)
            throw new InvalidDataException($"the payload should be {length:N0} bytes but the file holds {stream.Length - HeaderSize:N0}; it was not written completely");

        // Hash the payload before believing a single number in it.
        var hash = new XxHash64();
        var buffer = new byte[1 << 20];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) hash.Append(buffer.AsSpan(0, read));
        if (hash.GetCurrentHashAsUInt64() != expected) throw new InvalidDataException("the checksum does not match; the file is damaged");

        stream.Position = HeaderSize;
        using var r = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        var serial = r.ReadUInt32();
        if (index.Serial != 0 && serial != index.Serial)
        {
            problem = "it belongs to another volume";
            return false;
        }
        var journalId = r.ReadUInt64();
        var lastUsn = r.ReadInt64();
        var mode = (IndexMode)r.ReadInt32();
        var root = r.ReadString();
        if (!string.Equals(root.TrimEnd('\\'), index.Root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            problem = "it was saved for " + root;
            return false;
        }
        var fileSystem = r.ReadString();
        var builtAt = DateTime.FromBinary(r.ReadInt64());
        if (lastUsn < 0) throw new InvalidDataException("negative USN");
        var table = IndexTable.Read(r, stream.Length - stream.Position);
        if (stream.Position != stream.Length) throw new InvalidDataException("unexpected bytes after the table");
        index.Restore(table, mode, journalId, lastUsn, builtAt, fileSystem);
        return true;
    }

    private static void TryDeleteQuietly(Stream open, string file)
    {
        open.Dispose();
        TryDelete(file);
    }

    private static void TryDelete(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch
        {
        }
    }

    public static void Delete(VolumeIndex index)
    {
        TryDelete(FileFor(index));
        TryDelete(FileFor(index) + ".tmp");
    }

    /// <summary>Total size of every saved index, for the settings drawer.</summary>
    public static long SizeOnDisk()
    {
        try
        {
            if (!Directory.Exists(Folder)) return 0;
            return Directory.EnumerateFiles(Folder, "*.idx").Sum(f =>
            {
                try
                {
                    return new FileInfo(f).Length;
                }
                catch
                {
                    return 0L;
                }
            });
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>A write-only pass-through that hashes and counts every byte on its way to the file.</summary>
    private sealed class HashingWriteStream : Stream
    {
        private readonly Stream _inner;

        public HashingWriteStream(Stream inner) => _inner = inner;

        public XxHash64 Hash { get; } = new();
        public override long Length => _written;
        private long _written;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;

        public override long Position
        {
            get => _written;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Hash.Append(buffer);
            _inner.Write(buffer);
            _written += buffer.Length;
        }

        public override void WriteByte(byte value) => Write(new ReadOnlySpan<byte>(new[] { value }));
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
