using System.IO;
using System.Runtime.InteropServices;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// The compact per-volume file table the index keeps in memory.
///
/// One entry is a record number, its parent's record number, the record's 16-bit NTFS sequence number, a slice of
/// the shared name pool and 16 bits of file attributes: 26 bytes of struct-of-arrays plus about 32 bytes of UTF-16
/// name, and 4 bytes in the record → slot map. Sizes and modified dates are a separate optional pair of arrays,
/// filled by <see cref="INtfsMetadata"/>. At a million files that is roughly 62 MB, or 78 MB with sizes and dates.
///
/// Full paths are never stored. A path is walked from a slot up the parent chain to the volume root on demand, into
/// a caller-supplied buffer, so a search that never shows a path never builds one.
/// </summary>
public sealed class IndexTable
{
    /// <summary>NTFS puts the volume root at MFT record 5.</summary>
    public const long RootRecord = 5;

    /// <summary>A size nobody has read yet. The $MFT pass fills these, and only these.</summary>
    public const long SizeUnknown = -1;

    /// <summary>
    /// A size the change journal says is out of date. It is only ever refilled through the file system (a stat of
    /// the file), never from a raw $MFT read, which may predate a change the file system has not flushed yet.
    /// </summary>
    public const long SizeChanged = -2;

    /// <summary>How deep a path may be before the walk gives up. Windows' own limit is far shallower than this.</summary>
    private const int MaxDepth = 128;

    private const ushort AttrDirectory = 0x10;
    private const ushort AttrReparse = 0x400;

    private long[] _record;
    private long[] _parentRecord;
    private ushort[] _sequence;
    private int[] _nameOffset;
    private ushort[] _nameLength;
    private ushort[] _attributes;
    private long[]? _size;
    private long[]? _modified;

    private char[] _names;
    private int _nameUsed;
    private int _count;

    /// <summary>
    /// Record number → slot. Dense for the usual case; a record number far beyond what the table's size explains
    /// spills to a map instead, so one stray number cannot make the dense array hundreds of megabytes. The invariant
    /// is simple: a record below the dense array's length lives in the array, anything else in the map.
    /// </summary>
    private int[] _slotByRecord;
    private Dictionary<long, int>? _overflow;

    /// <summary>Slots freed by a delete, reused before the arrays grow again.</summary>
    private readonly Stack<int> _free = new();

    private const long DenseLimit = 1L << 27; // 134 million records; a larger MFT spills to the overflow map

    public IndexTable(int capacity = 1 << 16, int nameCapacity = 1 << 20)
    {
        capacity = Math.Max(16, capacity);
        _record = new long[capacity];
        _parentRecord = new long[capacity];
        _sequence = new ushort[capacity];
        _nameOffset = new int[capacity];
        _nameLength = new ushort[capacity];
        _attributes = new ushort[capacity];
        _names = new char[Math.Max(1024, nameCapacity)];
        _slotByRecord = new int[Math.Max(1024, Math.Min(capacity, 1 << 20))];
        Array.Fill(_slotByRecord, -1);
    }

    /// <summary>Slots in use. Some may be holes left by deletes; <see cref="IsLive"/> says which.</summary>
    public int Count => _count;

    public int LiveCount => _count - _free.Count;

    /// <summary>True once the size and date arrays exist (they may still be partly unknown).</summary>
    public bool HasMetadata => _size is not null;

    /// <summary>
    /// True only when a sizes-and-dates pass has run to the end (or the table came from a crawl, which reads both).
    /// A pass that failed, was cancelled or was saved half-way leaves this false, so the next open runs it again.
    /// </summary>
    public bool MetadataComplete { get; set; }

    /// <summary>The root path this table's entries hang from, e.g. <c>C:\</c>.</summary>
    public string Root { get; set; } = "";

    // ------------------------------------------------------------------ writing
    public int Add(long record, long parentRecord, ReadOnlySpan<char> name, ushort attributes, ushort sequence = 0)
    {
        int slot;
        if (_free.Count > 0) slot = _free.Pop();
        else
        {
            if (_count == _record.Length) Grow();
            slot = _count++;
        }

        if (name.Length > 255) name = name[..255];
        EnsureNameRoom(name.Length);
        name.CopyTo(_names.AsSpan(_nameUsed));

        _record[slot] = record;
        _parentRecord[slot] = parentRecord;
        _sequence[slot] = sequence;
        _nameOffset[slot] = _nameUsed;
        _nameLength[slot] = (ushort)name.Length;
        _attributes[slot] = attributes;
        if (_size is not null)
        {
            _size[slot] = SizeUnknown;
            _modified![slot] = 0;
        }
        _nameUsed += name.Length;
        MapRecord(record, slot);
        return slot;
    }

    /// <summary>Grows the name pool for <paramref name="extra"/> more characters, in long arithmetic so it cannot wrap.</summary>
    private void EnsureNameRoom(int extra)
    {
        var needed = (long)_nameUsed + extra;
        if (needed <= _names.Length) return;
        var size = (long)_names.Length;
        while (size < needed) size *= 2;
        size = Math.Min(size, Array.MaxLength);
        if (size < needed) throw new InvalidOperationException("the name pool is full");
        Array.Resize(ref _names, (int)size);
    }

    /// <summary>Removes one record. The slot becomes a hole and is reused by the next add.</summary>
    public bool Remove(long record)
    {
        var slot = SlotOf(record);
        if (slot < 0) return false;
        UnmapRecord(record);
        _nameLength[slot] = 0;
        _attributes[slot] = 0;
        _record[slot] = -1;
        _parentRecord[slot] = -1;
        _sequence[slot] = 0;
        if (_size is not null)
        {
            _size[slot] = SizeUnknown;
            _modified![slot] = 0;
        }
        _free.Push(slot);
        return true;
    }

    /// <summary>Replaces an entry's name and parent (a rename, or a move to another folder).</summary>
    public bool Rename(long record, long parentRecord, ReadOnlySpan<char> name, ushort attributes, ushort sequence = 0)
    {
        var slot = SlotOf(record);
        if (slot < 0) return false;
        if (name.Length > 255) name = name[..255];
        // Names are append-only: a rename writes the new name at the end of the pool rather than editing in place.
        EnsureNameRoom(name.Length);
        name.CopyTo(_names.AsSpan(_nameUsed));
        _nameOffset[slot] = _nameUsed;
        _nameLength[slot] = (ushort)name.Length;
        _nameUsed += name.Length;
        _parentRecord[slot] = parentRecord;
        _attributes[slot] = attributes;
        if (sequence != 0) _sequence[slot] = sequence;
        return true;
    }

    public void SetAttributes(long record, ushort attributes)
    {
        var slot = SlotOf(record);
        if (slot >= 0) _attributes[slot] = attributes;
    }

    /// <summary>Allocates the size and modified arrays so a metadata pass can fill them.</summary>
    public void EnableMetadata()
    {
        if (_size is not null) return;
        _size = new long[_record.Length];
        _modified = new long[_record.Length];
        Array.Fill(_size, SizeUnknown);
    }

    public void SetMetadata(long record, long size, long modifiedTicks)
    {
        var slot = SlotOf(record);
        if (slot < 0 || _size is null) return;
        _size[slot] = size;
        _modified![slot] = modifiedTicks;
    }

    public void SetMetadataAt(int slot, long size, long modifiedTicks)
    {
        if (_size is null || (uint)slot >= (uint)_count) return;
        _size[slot] = size;
        _modified![slot] = modifiedTicks;
    }

    /// <summary>
    /// The $MFT pass's only way in. Fills an entry only if it is the same file the pass read (the record's sequence
    /// number matches — a record reused for another file since has a new one) and nothing has touched its size yet:
    /// an entry the journal has marked changed, or one already filled through the file system, is newer than a raw
    /// read can be, so it is left alone.
    /// </summary>
    public bool FillIfUnknown(long record, ushort sequence, long size, long modifiedTicks)
    {
        var slot = SlotOf(record);
        if (slot < 0 || _size is null) return false;
        var known = _sequence[slot];
        if (known != 0 && sequence != 0 && known != sequence) return false;
        if (_size[slot] != SizeUnknown) return false;
        _size[slot] = size;
        _modified![slot] = modifiedTicks;
        return true;
    }

    private void Grow()
    {
        var size = (int)Math.Min((long)_record.Length * 2, Array.MaxLength);
        if (size <= _record.Length) throw new InvalidOperationException("the table is full");
        Array.Resize(ref _record, size);
        Array.Resize(ref _parentRecord, size);
        Array.Resize(ref _sequence, size);
        Array.Resize(ref _nameOffset, size);
        Array.Resize(ref _nameLength, size);
        Array.Resize(ref _attributes, size);
        if (_size is not null)
        {
            Array.Resize(ref _size, size);
            Array.Resize(ref _modified!, size);
            for (var i = _count; i < size; i++) _size[i] = SizeUnknown;
        }
    }

    /// <summary>How far the dense record map may grow: generous for any real MFT, bounded for a stray number.</summary>
    private long DenseCap => Math.Max(1L << 20, 16L * Math.Max(_count, 1));

    private void MapRecord(long record, int slot)
    {
        if (record < 0) return;
        if (record >= _slotByRecord.Length && record < DenseLimit && record <= DenseCap) GrowDense(record);
        if (record < _slotByRecord.Length)
        {
            _slotByRecord[record] = slot;
            return;
        }
        (_overflow ??= new Dictionary<long, int>())[record] = slot;
    }

    private void GrowDense(long record)
    {
        var size = (long)_slotByRecord.Length;
        while (size <= record) size *= 2;
        size = Math.Min(size, DenseLimit);
        var old = _slotByRecord.Length;
        Array.Resize(ref _slotByRecord, (int)size);
        Array.Fill(_slotByRecord, -1, old, (int)size - old);
        if (_overflow is null || _overflow.Count == 0) return;
        // Keep the invariant: anything the array now covers moves out of the map.
        foreach (var kv in _overflow.Where(kv => kv.Key < size).ToList())
        {
            _slotByRecord[kv.Key] = kv.Value;
            _overflow.Remove(kv.Key);
        }
    }

    private void UnmapRecord(long record)
    {
        if (record < 0) return;
        if (record < _slotByRecord.Length)
        {
            _slotByRecord[record] = -1;
            return;
        }
        _overflow?.Remove(record);
    }

    // ------------------------------------------------------------------ reading
    public int SlotOf(long record)
    {
        if (record < 0) return -1;
        if (record < _slotByRecord.Length) return _slotByRecord[record];
        return _overflow is not null && _overflow.TryGetValue(record, out var slot) ? slot : -1;
    }

    public bool IsLive(int slot) => (uint)slot < (uint)_count && _nameLength[slot] > 0;

    public ReadOnlySpan<char> NameOf(int slot) => _names.AsSpan(_nameOffset[slot], _nameLength[slot]);

    public ushort AttributesOf(int slot) => _attributes[slot];

    public bool IsDirectory(int slot) => (_attributes[slot] & AttrDirectory) != 0;

    public bool IsReparsePoint(int slot) => (_attributes[slot] & AttrReparse) != 0;

    public long RecordOf(int slot) => _record[slot];

    public ushort SequenceOf(int slot) => _sequence[slot];

    public long SizeOf(int slot) => _size is null ? SizeUnknown : _size[slot];

    public DateTime ModifiedOf(int slot)
    {
        if (_modified is null) return DateTime.MinValue;
        var ticks = _modified[slot];
        if (ticks <= 0 || ticks > DateTime.MaxValue.Ticks) return DateTime.MinValue;
        return new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();
    }

    public long ModifiedTicksOf(int slot) => _modified is null ? 0 : _modified[slot];

    /// <summary>
    /// Writes the full path of a slot into <paramref name="buffer"/>, walking parent records to the volume root.
    ///
    /// Returns false unless the walk actually <b>reached the volume root</b>. A half-built path is worse than no
    /// path: a parent that has gone, a reused record number or a chain deeper than the buffer would otherwise
    /// produce "C:\leafname", or worse a stranger's path — and Quick Search's Delete and Move act on what this
    /// returns. Callers treat false as "this entry has no usable path" and skip it. A parent chain that loops is cut
    /// off by the depth limit, so a damaged table can never make this spin.
    /// </summary>
    public bool TryBuildPath(int slot, Span<char> buffer, out int length)
    {
        length = 0;
        if (!IsLive(slot)) return false;

        // Walk up first, recording the slots, then write forwards.
        Span<int> chain = stackalloc int[MaxDepth];
        var depth = 0;
        var current = slot;
        var reachedRoot = false;
        while (depth < chain.Length)
        {
            chain[depth++] = current;
            if (_record[current] == RootRecord)
            {
                reachedRoot = true;
                break;
            }
            var parent = _parentRecord[current];
            if (parent < 0) break;                     // no parent recorded: the chain is broken
            if (parent == RootRecord)
            {
                reachedRoot = true;                     // the volume root is this entry's parent
                break;
            }
            var parentSlot = SlotOf(parent);
            if (parentSlot < 0 || !IsLive(parentSlot)) break;  // the parent has gone
            if (parentSlot == current) break;                  // a self-parent would loop forever
            current = parentSlot;
        }
        if (!reachedRoot) return false;

        var root = Root.AsSpan();
        if (root.Length > buffer.Length) return false;
        root.CopyTo(buffer);
        var written = root.Length;

        for (var i = depth - 1; i >= 0; i--)
        {
            var s = chain[i];
            if (_record[s] == RootRecord) continue; // the root itself contributes no name
            var name = NameOf(s);
            if (written + name.Length + 1 > buffer.Length) return false;
            name.CopyTo(buffer[written..]);
            written += name.Length;
            if (i > 0) buffer[written++] = '\\';
        }
        length = written;
        return true;
    }

    public string PathOf(int slot)
    {
        Span<char> buffer = stackalloc char[1024];
        return TryBuildPath(slot, buffer, out var length) ? new string(buffer[..length]) : "";
    }

    /// <summary>The folder a slot lives in, without the file name.</summary>
    public string FolderOf(int slot)
    {
        var path = PathOf(slot);
        if (path.Length == 0) return "";
        var cut = path.LastIndexOf('\\');
        return cut <= 2 ? path[..Math.Min(path.Length, 3)] : path[..cut];
    }

    // ------------------------------------------------------------------ persistence
    /// <summary>Version 2 added the sequence numbers and the metadata-complete flag.</summary>
    private const int FormatVersion = 2;

    /// <summary>Largest entry count a saved table may claim: far beyond any real volume, far below an allocation that hurts.</summary>
    private const int MaxSavedCount = 1 << 27;

    /// <summary>Largest valid record number: NTFS file reference numbers are 48 bits.</summary>
    private const long MaxRecord = (1L << 48) - 1;

    /// <summary>
    /// Writes the table. The arrays go out as raw little-endian blocks (byte-for-byte what BinaryWriter would write
    /// per element, only much faster). The caller must hold the owning index's read lock.
    /// </summary>
    public void Write(BinaryWriter w)
    {
        w.Write(FormatVersion);
        w.Write(_count);
        w.Write(_nameUsed);
        w.Write(_size is not null);
        w.Write(MetadataComplete);
        w.Write(Root);
        w.Write(MemoryMarshal.AsBytes(_record.AsSpan(0, _count)));
        w.Write(MemoryMarshal.AsBytes(_parentRecord.AsSpan(0, _count)));
        w.Write(MemoryMarshal.AsBytes(_sequence.AsSpan(0, _count)));
        w.Write(MemoryMarshal.AsBytes(_nameOffset.AsSpan(0, _count)));
        w.Write(MemoryMarshal.AsBytes(_nameLength.AsSpan(0, _count)));
        w.Write(MemoryMarshal.AsBytes(_attributes.AsSpan(0, _count)));
        if (_size is not null)
        {
            w.Write(MemoryMarshal.AsBytes(_size.AsSpan(0, _count)));
            w.Write(MemoryMarshal.AsBytes(_modified!.AsSpan(0, _count)));
        }
        var bytes = MemoryMarshal.AsBytes(_names.AsSpan(0, _nameUsed));
        w.Write(bytes.Length);
        w.Write(bytes);
    }

    /// <summary>Reads a table written by <see cref="Write"/>, reading from the start of a file with no length limit.</summary>
    public static IndexTable Read(BinaryReader r) => Read(r, long.MaxValue);

    /// <summary>
    /// Reads a table back, trusting nothing: <paramref name="available"/> is how many bytes are left in the file, and
    /// every count is checked against it before anything is allocated; then every entry is range-checked — record
    /// and parent numbers, name slices, sizes, dates, free-slot markers, and that no record number appears twice —
    /// before the table is handed out. A file that is checksummed correctly but was not written by this code (or was
    /// written by a different version of it) throws <see cref="InvalidDataException"/>, and the volume is rebuilt,
    /// rather than allocating hundreds of megabytes or producing a table that fails later in every search.
    /// </summary>
    public static IndexTable Read(BinaryReader r, long available)
    {
        var version = r.ReadInt32();
        if (version != FormatVersion) throw new InvalidDataException("index format " + version + " is not supported");
        var count = r.ReadInt32();
        var nameUsed = r.ReadInt32();
        var hasMetadata = r.ReadBoolean();
        var metadataComplete = r.ReadBoolean();
        var root = r.ReadString();

        if (count < 0 || count > MaxSavedCount) throw new InvalidDataException("implausible entry count " + count);
        if (nameUsed < 0 || nameUsed > int.MaxValue / 4) throw new InvalidDataException("implausible name pool size " + nameUsed);
        if (metadataComplete && !hasMetadata) throw new InvalidDataException("metadata marked complete without any metadata");
        var perEntry = 8L + 8 + 2 + 4 + 2 + 2 + (hasMetadata ? 16 : 0);
        if (count * perEntry + 4 + nameUsed * 2L > available) throw new InvalidDataException("the index file is shorter than its counts say");

        var table = new IndexTable(Math.Max(16, count), Math.Max(1024, nameUsed))
        {
            Root = root,
            _count = count,
            MetadataComplete = metadataComplete
        };
        if (hasMetadata) table.EnableMetadata();

        var s = r.BaseStream;
        s.ReadExactly(MemoryMarshal.AsBytes(table._record.AsSpan(0, count)));
        s.ReadExactly(MemoryMarshal.AsBytes(table._parentRecord.AsSpan(0, count)));
        s.ReadExactly(MemoryMarshal.AsBytes(table._sequence.AsSpan(0, count)));
        s.ReadExactly(MemoryMarshal.AsBytes(table._nameOffset.AsSpan(0, count)));
        s.ReadExactly(MemoryMarshal.AsBytes(table._nameLength.AsSpan(0, count)));
        s.ReadExactly(MemoryMarshal.AsBytes(table._attributes.AsSpan(0, count)));
        if (hasMetadata)
        {
            s.ReadExactly(MemoryMarshal.AsBytes(table._size!.AsSpan(0, count)));
            s.ReadExactly(MemoryMarshal.AsBytes(table._modified!.AsSpan(0, count)));
        }
        var byteCount = r.ReadInt32();
        if (byteCount != nameUsed * 2) throw new InvalidDataException("the name pool is " + byteCount + " bytes, expected " + nameUsed * 2);
        s.ReadExactly(MemoryMarshal.AsBytes(table._names.AsSpan(0, nameUsed)));
        table._nameUsed = nameUsed;

        // Check every entry, then rebuild the record → slot map and the free list; neither is written to disk.
        for (var i = 0; i < count; i++)
        {
            var record = table._record[i];
            var length = table._nameLength[i];
            if (record == -1 && length == 0)
            {
                table._free.Push(i);
                continue;
            }
            var offset = table._nameOffset[i];
            if (record < 0 || record > MaxRecord) throw new InvalidDataException($"entry {i} has an invalid record number {record}");
            if (table._parentRecord[i] < -1 || table._parentRecord[i] > MaxRecord) throw new InvalidDataException($"entry {i} has an invalid parent");
            if (length > 255 || offset < 0 || (long)offset + length > nameUsed) throw new InvalidDataException($"entry {i} points outside the name pool");
            if (length == 0 && record != RootRecord) throw new InvalidDataException($"entry {i} has no name");
            if (hasMetadata)
            {
                var size = table._size![i];
                var ticks = table._modified![i];
                if (size < SizeChanged) throw new InvalidDataException($"entry {i} has an invalid size {size}");
                if (ticks < 0 || ticks > DateTime.MaxValue.Ticks) throw new InvalidDataException($"entry {i} has an impossible date");
            }
            if (table.SlotOf(record) >= 0) throw new InvalidDataException($"record {record} appears twice");
            table.MapRecord(record, i);
        }
        return table;
    }
}
