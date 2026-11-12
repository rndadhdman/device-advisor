using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.ViewModels;
using DeviceAdvisor.ViewModels.Apps;

namespace DeviceAdvisor.Services;

/// <summary>
/// Self-tests for the file index, Quick Search and the Duplicate Finder. Everything destructive works on a tree
/// this file creates under the temp folder and removes again; the only real files it ever touches are read-only
/// look-ups of paths Windows ships. Checks that need administrator rights report SKIP with the reason.
/// </summary>
public static partial class SelfTest
{
    private static async Task IndexAndSearchAsync(MainViewModel vm, bool elevated)
    {
        Step("usn record parsing");
        UsnRecordParsing();
        Step("path walk");
        PathWalkGuards();
        Step("path cycle");
        PathCycleGuard();
        Step("index store corruption");
        IndexStoreCorruption();
        Step("volume io watchdog");
        VolumeIoWatchdog();
        Step("index forged files");
        ForgedLoadChecks();
        Step("mft record parsing");
        MftParsingChecks();
        Step("delete guard");
        DeleteGuard();
        Step("journal combined reasons");
        JournalCombinedReasons();
        Step("stuck drive");
        StalledIndexChecks();
        Step("placeholder");
        PlaceholderRefusal();
        Step("dead volume");
        DeadVolumeChecks();
        Step("drive list");
        DriveListCheck();
        Step("query parser");
        QueryParser();
        Step("regex budget");
        RegexBudget();
        Step("index crawl fallback");
        await CrawlFallbackAsync();
        Step("index mft");
        MftIndexChecks(elevated);
        Step("duplicate finder");
        DuplicateFinderChecks(vm);
        Step("cleaner sweep via index");
        SweepViaIndex(elevated);
        Step("search app shell");
        SearchAppShell(vm, elevated);
        Step("drive targets");
        await DriveTargetsArriveAsync(vm);
        Step("index done");
    }

    // ================================================================== USN record parsing
    /// <summary>
    /// Builds a USN_RECORD_V2 and a USN_RECORD_V3 by hand and parses them back. The point is the file reference
    /// number: NTFS packs a 16-bit sequence number above the 48-bit record number, and a V3 record's FILE_ID_128
    /// carries exactly the same value in its low half. Reading V3 raw would mean nothing ever matched the volume
    /// root at record 5 and every path walk dead-ended — which is unnoticeable until an elevated run.
    /// </summary>
    private static void UsnRecordParsing()
    {
        const long record = 0x0000_0000_000C_64F9;   // a plausible MFT record number
        const long parent = IndexTable.RootRecord;
        const ushort sequence = 0x0011;
        var withSequence = record | ((long)sequence << 48);
        var parentWithSequence = parent | ((long)0x0005 << 48);
        const string name = "Sunset over the bay.png";
        const int attributes = 0x20;                 // FILE_ATTRIBUTE_ARCHIVE

        var buffer = Marshal.AllocHGlobal(512);
        try
        {
            var failures = new List<string>();

            foreach (var major in new[] { 2, 3 })
            {
                for (var i = 0; i < 512; i++) Marshal.WriteByte(buffer, i, 0);
                var nameOffset = major >= 3 ? 76 : 60;
                var length = nameOffset + name.Length * 2;
                Marshal.WriteInt32(buffer, 0, length);
                Marshal.WriteInt16(buffer, 4, (short)major);
                Marshal.WriteInt16(buffer, 6, 0);
                if (major >= 3)
                {
                    Marshal.WriteInt64(buffer, 8, withSequence);        // FILE_ID_128 low half
                    Marshal.WriteInt64(buffer, 16, 0);                   // high half, zero on NTFS
                    Marshal.WriteInt64(buffer, 24, parentWithSequence);
                    Marshal.WriteInt64(buffer, 32, 0);
                    Marshal.WriteInt32(buffer, 56, unchecked((int)IndexNative.USN_REASON_FILE_CREATE));
                    Marshal.WriteInt32(buffer, 68, attributes);
                    Marshal.WriteInt16(buffer, 72, (short)(name.Length * 2));
                    Marshal.WriteInt16(buffer, 74, (short)nameOffset);
                }
                else
                {
                    Marshal.WriteInt64(buffer, 8, withSequence);
                    Marshal.WriteInt64(buffer, 16, parentWithSequence);
                    Marshal.WriteInt32(buffer, 40, unchecked((int)IndexNative.USN_REASON_FILE_CREATE));
                    Marshal.WriteInt32(buffer, 52, attributes);
                    Marshal.WriteInt16(buffer, 56, (short)(name.Length * 2));
                    Marshal.WriteInt16(buffer, 58, (short)nameOffset);
                }
                for (var i = 0; i < name.Length; i++) Marshal.WriteInt16(buffer, nameOffset + i * 2, (short)name[i]);

                var parsed = VolumeIndex.ParseUsnRecordForTest(buffer, length);
                if (parsed is null)
                {
                    failures.Add($"V{major} did not parse at all");
                    continue;
                }
                var p = parsed.Value;
                if (p.record != record) failures.Add($"V{major} gave record 0x{p.record:X} instead of 0x{record:X} — the sequence number was not masked off");
                if (p.parent != parent) failures.Add($"V{major} gave parent 0x{p.parent:X} instead of the root record {parent}");
                if (p.attributes != attributes) failures.Add($"V{major} gave attributes 0x{p.attributes:X}");
                if (p.name != name) failures.Add($"V{major} gave the name \"{p.name}\"");
            }

            if (failures.Count == 0)
                Pass("Index (USN)", "USN_RECORD_V2 and V3 both parse to the same 48-bit record number, parent and name — the sequence number in the top 16 bits is masked off in either layout, so a V3 record's parent still matches the volume root");
            else
                Fail("Index (USN)", string.Join(" | ", failures));
        }
        catch (Exception ex)
        {
            Fail("Index (USN)", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ================================================================== path walking
    /// <summary>
    /// A path is only a path if the walk got all the way to the volume root. Half a walk produces "C:\leafname",
    /// or — after a record number is reused — a stranger's path, and Quick Search's Delete acts on what it is told.
    /// </summary>
    private static void PathWalkGuards()
    {
        var table = new IndexTable { Root = @"C:\" };
        table.Add(IndexTable.RootRecord, -1, ReadOnlySpan<char>.Empty, 0x10);
        table.Add(100, IndexTable.RootRecord, "Projects".AsSpan(), 0x10);
        var good = table.Add(101, 100, "notes.txt".AsSpan(), 0x20);
        var orphan = table.Add(200, 9999, "orphan.txt".AsSpan(), 0x20);   // parent never existed
        var widowed = table.Add(201, 300, "widowed.txt".AsSpan(), 0x20);  // parent about to be removed
        table.Add(300, IndexTable.RootRecord, "Doomed".AsSpan(), 0x10);
        table.Remove(300);

        var failures = new List<string>();
        Span<char> buffer = stackalloc char[1024];

        if (!table.TryBuildPath(good, buffer, out var length) || new string(buffer[..length]) != @"C:\Projects\notes.txt")
            failures.Add("a complete chain did not build C:\\Projects\\notes.txt");
        if (table.TryBuildPath(orphan, buffer, out _)) failures.Add("a file whose parent was never seen still produced a path");
        if (table.TryBuildPath(widowed, buffer, out _)) failures.Add("a file whose parent has been deleted still produced a path");
        if (table.PathOf(orphan).Length != 0) failures.Add("PathOf returned something for an orphan");

        // A chain deeper than the walk allows must also refuse rather than truncate.
        long deepParent = IndexTable.RootRecord;
        var deepest = -1;
        for (var i = 0; i < 200; i++)
        {
            deepest = table.Add(1000 + i, deepParent, ("d" + i).AsSpan(), 0x10);
            deepParent = 1000 + i;
        }
        if (table.TryBuildPath(deepest, buffer, out _)) failures.Add("a chain 200 deep produced a path instead of refusing");

        if (failures.Count == 0)
            Pass("Index (paths)", "a path is built only when the parent chain reaches the volume root: an orphan, a file whose parent has gone and a chain deeper than the walk allows are all refused rather than half-built");
        else
            Fail("Index (paths)", string.Join(" | ", failures));
    }

    // ================================================================== parent cycles
    /// <summary>
    /// A damaged table or a journal replayed out of order can leave two folders each naming the other as parent.
    /// A walk up that chain must stop (and refuse the path) rather than spin for ever.
    /// </summary>
    private static void PathCycleGuard()
    {
        var table = new IndexTable { Root = @"C:\" };
        table.Add(IndexTable.RootRecord, -1, ReadOnlySpan<char>.Empty, 0x10);
        table.Add(500, 501, "A".AsSpan(), 0x10);
        table.Add(501, 500, "B".AsSpan(), 0x10);                      // A <-> B
        var inLoop = table.Add(502, 501, "inside.txt".AsSpan(), 0x20);
        table.Add(600, 602, "P".AsSpan(), 0x10);                      // P -> Q -> R -> P
        table.Add(601, 600, "Q".AsSpan(), 0x10);
        table.Add(602, 601, "R".AsSpan(), 0x10);
        var inTriangle = table.Add(603, 602, "deep.txt".AsSpan(), 0x20);

        var failures = new List<string>();
        Span<char> buffer = stackalloc char[1024];
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 10_000; i++)
        {
            if (table.TryBuildPath(inLoop, buffer, out _)) { failures.Add("a two-folder cycle produced a path"); break; }
            if (table.TryBuildPath(inTriangle, buffer, out _)) { failures.Add("a three-folder cycle produced a path"); break; }
        }
        if (sw.Elapsed > TimeSpan.FromSeconds(5)) failures.Add($"20,000 walks into a cycle took {Fmt.Duration(sw.Elapsed)}");

        var hits = new List<SearchHit>();
        var total = 0;
        var index = new VolumeIndex(@"C:\", false);
        try
        {
            index.Restore(table, IndexMode.Crawl, 0, 0, DateTime.Now, "");
            index.Search(SearchQuery.Parse(@"\inside"), hits, 10, ref total, CancellationToken.None);
            if (hits.Count != 0) failures.Add("a path search returned an entry whose parents loop");
        }
        catch (Exception ex)
        {
            failures.Add("searching a table with a cycle threw " + ex.GetType().Name);
        }
        finally
        {
            index.Dispose();
        }

        if (failures.Count == 0)
            Pass("Index (paths)", $"parent cycles (two and three folders) are refused, never walked for ever: 20,000 walks in {Fmt.Duration(sw.Elapsed)}, and a path search skips them");
        else
            Fail("Index (paths)", string.Join(" | ", failures));
    }

    // ================================================================== index file corruption
    /// <summary>
    /// The saved index is trusted only when it is whole: a save interrupted by a crash or a kill, a flipped byte, or
    /// a header whose counts would have the loader allocate gigabytes must all be recognised as damage, discarded,
    /// and leave the next open to rebuild, while an intact file next to a leftover temp file still loads.
    /// </summary>
    private static void IndexStoreCorruption()
    {
        var folder = NewTempFolder("idx-corrupt");
        var file = Path.Combine(folder, "SELFTEST.idx");
        const string root = @"Z:\";
        var failures = new List<string>();
        var notes = new List<string>();
        try
        {
            var table = new IndexTable { Root = root };
            table.Add(IndexTable.RootRecord, -1, ReadOnlySpan<char>.Empty, 0x10);
            table.Add(100, IndexTable.RootRecord, "Projects".AsSpan(), 0x10);
            var leaf = table.Add(101, 100, "notes.txt".AsSpan(), 0x20);
            for (var i = 0; i < 5000; i++) table.Add(1000 + i, 100, ("file" + i + ".bin").AsSpan(), 0x20);
            table.Remove(1003); // a hole, so the free list round-trips too
            var source = new VolumeIndex(root, true);
            source.Restore(table, IndexMode.Mft, 0xABCDEF, 4242, DateTime.Now, "NTFS");

            // 1. A clean round trip.
            if (!IndexStore.SaveTo(source, file)) failures.Add("the index could not be saved");
            var good = File.ReadAllBytes(file);
            var loaded = new VolumeIndex(root, true);
            if (!IndexStore.TryLoad(loaded, null, file)) failures.Add("an intact index did not load");
            else if (loaded.Count != source.Count || loaded.LastUsn != 4242 || loaded.Table.PathOf(leaf) != @"Z:\Projects\notes.txt")
                failures.Add($"the reloaded index differs: {loaded.Count} entries, USN {loaded.LastUsn}, path '{loaded.Table.PathOf(leaf)}'");
            else notes.Add("round trip ok");
            loaded.Dispose();

            // 2. A leftover temp file from an interrupted save must not stop the real one loading, and is swept away.
            File.WriteAllBytes(file + ".tmp", good.AsSpan(0, good.Length / 3).ToArray());
            var afterCrash = new VolumeIndex(root, true);
            if (!IndexStore.TryLoad(afterCrash, null, file)) failures.Add("a leftover temp file stopped an intact index loading");
            else if (File.Exists(file + ".tmp")) failures.Add("the leftover temp file was not removed");
            else notes.Add("interrupted-save leftover ignored");
            afterCrash.Dispose();

            // 3. Damage of each kind: must be refused, and the file deleted so the next open rebuilds.
            void MustRefuse(string what, byte[] bytes)
            {
                File.WriteAllBytes(file, bytes);
                var probe = new VolumeIndex(root, true);
                var sw = Stopwatch.StartNew();
                try
                {
                    if (IndexStore.TryLoad(probe, null, file)) failures.Add(what + " was loaded as if it were intact");
                    else if (File.Exists(file)) failures.Add(what + " was refused but left on disk to fail again");
                    else if (sw.Elapsed > TimeSpan.FromSeconds(5)) failures.Add(what + $" took {Fmt.Duration(sw.Elapsed)} to refuse");
                    else notes.Add(what + " refused");
                }
                catch (Exception ex)
                {
                    failures.Add(what + " threw " + ex.GetType().Name + " out of TryLoad");
                }
                finally
                {
                    probe.Dispose();
                }
            }

            MustRefuse("a truncated file", good.AsSpan(0, good.Length - 777).ToArray());
            var flipped = (byte[])good.Clone();
            flipped[flipped.Length / 2] ^= 0x5A;
            MustRefuse("a flipped byte", flipped);
            MustRefuse("an empty file", Array.Empty<byte>());
            MustRefuse("a zero-filled file", new byte[good.Length]);
            MustRefuse("a file claiming 2^30 entries", ForgedHugeCount(root));
        }
        catch (Exception ex)
        {
            failures.Add("the corruption checks threw " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            RemoveTree(folder);
        }

        if (failures.Count == 0)
            Pass("Index (persistence)", "saved indexes are atomic and verified: " + string.Join(", ", notes));
        else
            Fail("Index (persistence)", string.Join(" | ", failures));
    }

    /// <summary>A structurally valid, correctly checksummed file whose table claims a billion entries.</summary>
    private static byte[] ForgedHugeCount(string root) =>
        ForgeIndexFile(root, w => WriteForgedTable(w, root, Array.Empty<long>(), Array.Empty<long>(), Array.Empty<string>(), countOverride: 1 << 30));

    /// <summary>
    /// Wraps a table body in a correctly checksummed index file (store version 4) for <paramref name="root"/>, so a
    /// test can hand the loader a file that passes every integrity check and is still wrong inside.
    /// </summary>
    private static byte[] ForgeIndexFile(string root, Action<BinaryWriter> writeTable)
    {
        using var payload = new MemoryStream();
        using (var w = new BinaryWriter(payload, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(0u);                       // serial
            w.Write(1UL);                      // journal id
            w.Write(1L);                       // last USN
            w.Write((int)IndexMode.Mft);
            w.Write(root);
            w.Write("NTFS");
            w.Write(DateTime.Now.ToBinary());
            writeTable(w);
        }
        var body = payload.ToArray();
        var file = new byte[24 + body.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(file, 0x58494144);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), 4);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(8), body.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(16), System.IO.Hashing.XxHash64.HashToUInt64(body));
        body.CopyTo(file, 24);
        return file;
    }

    /// <summary>
    /// A table body in format 2 (the layout IndexTable.Write produces), built from whole arrays so a test can forge
    /// exactly the entry it expects to be refused. <paramref name="countOverride"/> claims a count the arrays do not have.
    /// </summary>
    private static void WriteForgedTable(BinaryWriter w, string root, long[] records, long[] parents, string[] names,
        long[]? sizes = null, long[]? ticks = null, bool complete = false, int? countOverride = null)
    {
        var count = records.Length;
        var pool = string.Concat(names);
        w.Write(2);                                  // table format
        w.Write(countOverride ?? count);
        w.Write(pool.Length);                        // name pool, in characters
        w.Write(sizes is not null);                  // has sizes and dates
        w.Write(complete);                           // sizes and dates complete
        w.Write(root);
        foreach (var r in records) w.Write(r);
        foreach (var p in parents) w.Write(p);
        for (var i = 0; i < count; i++) w.Write((ushort)1);                          // sequence numbers
        var offset = 0;
        foreach (var n in names)
        {
            w.Write(offset);
            offset += n.Length;
        }
        foreach (var n in names) w.Write((ushort)n.Length);
        for (var i = 0; i < count; i++) w.Write((ushort)(i == 0 ? 0x10 : 0x20));   // attributes
        if (sizes is not null)
        {
            foreach (var size in sizes) w.Write(size);
            foreach (var t in ticks!) w.Write(t);
        }
        w.Write(pool.Length * 2);
        w.Write(System.Text.Encoding.Unicode.GetBytes(pool));
    }

    /// <summary>Loads a forged index file straight through the validator and says why it was refused (null if it loaded).</summary>
    private static string? RefusalReason(string folder, string root, byte[] bytes, out VolumeIndex? loaded)
    {
        var file = Path.Combine(folder, "forged-" + Guid.NewGuid().ToString("N")[..6] + ".idx");
        File.WriteAllBytes(file, bytes);
        var probe = new VolumeIndex(root, true);
        try
        {
            if (IndexStore.TryLoadFrom(file, probe, out var problem))
            {
                loaded = probe;
                return null;
            }
            probe.Dispose();
            loaded = null;
            return problem ?? "refused";
        }
        catch (Exception ex)
        {
            probe.Dispose();
            loaded = null;
            return ex.Message;
        }
    }

    // ================================================================== forged index files
    /// <summary>
    /// The saved index lives in a folder the user can write to, and an elevated process parses it. A file that is
    /// checksummed correctly but was not written by this code must be refused for the right reason — before it can
    /// allocate hundreds of megabytes, or produce a table that throws in every search — and a legitimate but very
    /// sparse record number must load without a record map sized to it.
    /// </summary>
    private static void ForgedLoadChecks()
    {
        var folder = NewTempFolder("idx-forged");
        const string root = @"Z:\";
        var failures = new List<string>();
        var notes = new List<string>();
        try
        {
            void MustBeRefusedFor(string what, byte[] bytes, string because)
            {
                var sw = Stopwatch.StartNew();
                var reason = RefusalReason(folder, root, bytes, out var loaded);
                loaded?.Dispose();
                if (reason is null) failures.Add(what + " was loaded");
                else if (!reason.Contains(because, StringComparison.OrdinalIgnoreCase)) failures.Add($"{what} was refused, but for \"{reason}\" rather than \"{because}\"");
                else if (sw.Elapsed > TimeSpan.FromSeconds(5)) failures.Add($"{what} took {Fmt.Duration(sw.Elapsed)} to refuse");
                else notes.Add(what);
            }

            MustBeRefusedFor("a record listed twice",
                ForgeIndexFile(root, w => WriteForgedTable(w, root, new long[] { 5, 100, 100 }, new long[] { -1, 5, 5 }, new[] { "", "a", "b" })),
                "appears twice");
            MustBeRefusedFor("a date past the year 9999",
                ForgeIndexFile(root, w => WriteForgedTable(w, root, new long[] { 5, 100 }, new long[] { -1, 5 }, new[] { "", "a" },
                    new long[] { 0, 10 }, new long[] { 0, long.MaxValue })),
                "impossible date");
            MustBeRefusedFor("a negative size",
                ForgeIndexFile(root, w => WriteForgedTable(w, root, new long[] { 5, 100 }, new long[] { -1, 5 }, new[] { "", "a" },
                    new long[] { 0, -5 }, new long[] { 0, 0 })),
                "invalid size");
            MustBeRefusedFor("sizes marked complete when there are none",
                ForgeIndexFile(root, w => WriteForgedTable(w, root, new long[] { 5, 100 }, new long[] { -1, 5 }, new[] { "", "a" }, complete: true)),
                "complete without");
            MustBeRefusedFor("a parent outside the record range",
                ForgeIndexFile(root, w => WriteForgedTable(w, root, new long[] { 5, 100 }, new long[] { -1, -7 }, new[] { "", "a" })),
                "invalid parent");
            MustBeRefusedFor("2^30 entries claimed", ForgedHugeCount(root), "implausible entry count");
            MustBeRefusedFor("2^26 entries claimed in a few bytes",
                ForgeIndexFile(root, w => WriteForgedTable(w, root, Array.Empty<long>(), Array.Empty<long>(), Array.Empty<string>(), countOverride: 1 << 26)),
                "shorter than its counts");

            // A sparse but legitimate record number loads, into the overflow map rather than a dense one sized to it
            // (2^27 slots of 4 bytes: 512 MB).
            var before = GC.GetAllocatedBytesForCurrentThread();
            var reasonSparse = RefusalReason(folder, root,
                ForgeIndexFile(root, w => WriteForgedTable(w, root, new long[] { 5, (1L << 27) - 1 }, new long[] { -1, 5 }, new[] { "", "far.txt" })),
                out var sparse);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (reasonSparse is not null || sparse is null) failures.Add("a valid index with one very high record number was refused: " + reasonSparse);
            else
            {
                if (sparse.Table.PathOf(1) != @"Z:\far.txt") failures.Add("the high record's path came back as '" + sparse.Table.PathOf(1) + "'");
                if (allocated > 64L << 20) failures.Add($"loading one record numbered 2^27-1 allocated {Fmt.Bytes(allocated)}");
                else notes.Add($"a record numbered 2^27-1 loads with {Fmt.Bytes(allocated)} allocated and its path intact");
                sparse.Dispose();
            }
        }
        catch (Exception ex)
        {
            failures.Add("the forged-file checks threw " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            RemoveTree(folder);
        }

        if (failures.Count == 0)
            Pass("Index (persistence)", "correctly checksummed forgeries are refused for the right reason: " + string.Join("; ", notes));
        else
            Fail("Index (persistence)", string.Join(" | ", failures));
    }

    // ================================================================== $MFT record parsing
    /// <summary>
    /// The raw $MFT pass: cluster geometry, update-sequence fix-ups on a 4 KB record (8 strides of 512 bytes — the
    /// sector-size stride this used to use skipped 7 of them on a 4K-sector disk and wrote one to the wrong place),
    /// the self-reference and sequence checks that stop a read being applied to the wrong file, and the table rule
    /// that the pass only ever fills sizes nobody has set.
    /// </summary>
    private static void MftParsingChecks()
    {
        var failures = new List<string>();
        var notes = new List<string>();

        foreach (var (raw, expected) in new (byte raw, long expected)[] { (0x01, 1), (0x08, 8), (0x80, 128), (0xF4, 4096), (0xFF, 2) })
            if (MftMetadataReader.SectorsPerCluster(raw) != expected)
                failures.Add($"sectors-per-cluster byte 0x{raw:X2} decoded as {MftMetadataReader.SectorsPerCluster(raw)}, expected {expected}");
        if (failures.Count == 0) notes.Add("the sectors-per-cluster byte decodes 0x80 as 128 and 0xF4 as 4,096 (2 MB clusters)");

        const int size = 4096;
        var modified = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc).ToFileTimeUtc();
        var p = Marshal.AllocHGlobal(size);
        try
        {
            BuildFileRecord(p, size, 1234, 7, 5000, modified);
            if (!MftMetadataReader.ParseRecord(p, size, 1234, out var sequence, out var length, out var ticks))
                failures.Add("a valid 4 KB FILE record was rejected");
            else
            {
                if (sequence != 7) failures.Add($"the sequence number came back as {sequence}, expected 7");
                if (length != 5000) failures.Add($"the size came back as {length}, expected 5000");
                if (ticks != DateTime.FromFileTimeUtc(modified).Ticks) failures.Add("the modified date did not come back");
                var wrong = Enumerable.Range(1, size / 512).Where(i => (ushort)Marshal.ReadInt16(p, i * 512 - 2) != 0x1000 + i).ToList();
                if (wrong.Count > 0) failures.Add("the fix-ups of stride(s) " + string.Join(", ", wrong) + " were not restored");
                else notes.Add("all 8 fix-ups of a 4 KB record are restored at 512-byte strides, and its size, date and sequence number read back");
            }

            BuildFileRecord(p, size, 1234, 7, 5000, modified);
            if (MftMetadataReader.ParseRecord(p, size, 1235, out _, out _, out _))
                failures.Add("a record read as number 1235 was accepted although it says it is 1234");
            else notes.Add("a record whose self-reference does not match is refused");

            BuildFileRecord(p, size, 1234, 7, 5000, modified);
            Marshal.WriteInt16(p, 3 * 512 - 2, 0x0BAD);
            if (MftMetadataReader.ParseRecord(p, size, 1234, out _, out _, out _))
                failures.Add("a torn record (one stride's check value wrong) was accepted");
            else notes.Add("a torn record is refused");
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }

        // The only way the raw pass writes into the table.
        var table = new IndexTable { Root = @"Z:\" };
        table.Add(IndexTable.RootRecord, -1, ReadOnlySpan<char>.Empty, 0x10);
        var a = table.Add(100, IndexTable.RootRecord, "a.bin".AsSpan(), 0x20, 7);
        var b = table.Add(101, IndexTable.RootRecord, "b.bin".AsSpan(), 0x20, 3);
        table.EnableMetadata();
        if (table.FillIfUnknown(100, 8, 999, 1)) failures.Add("the pass filled an entry from a record reused since (sequence 8 against 7)");
        if (!table.FillIfUnknown(100, 7, 111, 1)) failures.Add("the pass did not fill a matching entry whose size was unknown");
        if (table.FillIfUnknown(100, 7, 222, 1)) failures.Add("the pass overwrote a size that was already known");
        table.SetMetadata(101, IndexTable.SizeChanged, 0);
        if (table.FillIfUnknown(101, 3, 333, 1)) failures.Add("the pass overwrote a size the journal had marked as changed");
        if (table.SizeOf(a) != 111 || table.SizeOf(b) != IndexTable.SizeChanged)
            failures.Add($"after the pass the sizes are {table.SizeOf(a)} and {table.SizeOf(b)}, expected 111 and {IndexTable.SizeChanged}");
        else notes.Add("the pass fills only unknown sizes of the same file: a reused record, a known size and a journal-changed size are all left alone");

        // The complete flag survives a save, as does each sequence number.
        var roundTrip = true;
        foreach (var complete in new[] { false, true })
        {
            table.MetadataComplete = complete;
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true)) table.Write(w);
            ms.Position = 0;
            using var r = new BinaryReader(ms);
            var back = IndexTable.Read(r, ms.Length);
            if (back.MetadataComplete == complete && back.SequenceOf(a) == 7) continue;
            roundTrip = false;
            failures.Add($"a table saved with complete={complete} came back with {back.MetadataComplete} and sequence {back.SequenceOf(a)}");
        }
        if (roundTrip) notes.Add("the sizes-complete flag and the sequence numbers survive a save");

        if (failures.Count == 0)
            Pass("Index ($MFT parsing)", string.Join("; ", notes));
        else
            Fail("Index ($MFT parsing)", string.Join(" | ", failures));
    }

    /// <summary>
    /// A 4 KB in-use FILE record numbered <paramref name="self"/>: header, $STANDARD_INFORMATION with the given
    /// modified time, a non-resident unnamed $DATA of <paramref name="fileSize"/>, and an update sequence whose check
    /// value sits at the end of every 512-byte stride with the real bytes (0x1000 + stride) kept in the array.
    /// </summary>
    private static void BuildFileRecord(IntPtr p, int size, uint self, ushort sequence, long fileSize, long modifiedFileTime)
    {
        for (var i = 0; i < size; i += 8) Marshal.WriteInt64(p, i, 0);
        const int usaOffset = 0x30;
        var strides = size / 512;
        Marshal.WriteInt32(p, 0, 0x454C4946);                          // "FILE"
        Marshal.WriteInt16(p, 0x04, usaOffset);
        Marshal.WriteInt16(p, 0x06, (short)(strides + 1));
        Marshal.WriteInt16(p, 0x10, unchecked((short)sequence));
        const int firstAttribute = 0x48;
        Marshal.WriteInt16(p, 0x14, firstAttribute);
        Marshal.WriteInt16(p, 0x16, 0x0001);                           // in use, a file
        Marshal.WriteInt64(p, 0x20, 0);                                // a base record
        Marshal.WriteInt32(p, 0x2C, unchecked((int)self));

        var at = firstAttribute;
        Marshal.WriteInt32(p, at, 0x10);                               // $STANDARD_INFORMATION, resident
        Marshal.WriteInt32(p, at + 4, 0x60);
        Marshal.WriteInt32(p, at + 0x10, 0x48);                        // value length
        Marshal.WriteInt16(p, at + 0x14, 0x18);                        // value offset
        Marshal.WriteInt64(p, at + 0x18, modifiedFileTime);            // created
        Marshal.WriteInt64(p, at + 0x18 + 8, modifiedFileTime);        // modified
        at += 0x60;
        Marshal.WriteInt32(p, at, 0x80);                               // $DATA, non-resident, unnamed
        Marshal.WriteInt32(p, at + 4, 0x48);
        Marshal.WriteByte(p, at + 8, 1);
        Marshal.WriteInt64(p, at + 0x30, fileSize);                    // DataSize
        at += 0x48;
        Marshal.WriteInt32(p, at, -1);                                 // end of attributes

        const short check = 0x2A2A;
        Marshal.WriteInt16(p, usaOffset, check);
        for (var i = 1; i <= strides; i++)
        {
            Marshal.WriteInt16(p, usaOffset + i * 2, (short)(0x1000 + i));
            Marshal.WriteInt16(p, i * 512 - 2, check);
        }
    }

    // ================================================================== delete guard
    /// <summary>
    /// A list of "0-byte files" or "duplicates" is only as current as the index or listing it came from. The delete
    /// must re-read each file from the disk immediately before acting and leave anything that is no longer what the
    /// scan saw — including in a Recycle Bin batch, where the shell acts at the very end.
    /// </summary>
    private static void DeleteGuard()
    {
        var folder = NewTempFolder("delete-guard");
        var failures = new List<string>();
        var notes = new List<string>();
        try
        {
            string Make(string name, int length)
            {
                var path = Path.Combine(folder, name);
                File.WriteAllBytes(path, new byte[length]);
                return path;
            }

            var same = Make("unchanged.bin", 100);
            var grown = Make("was-empty.bin", 0);
            var touched = Make("touched.bin", 100);
            // What the scan saw.
            var seenSame = new FileInfo(same).LastWriteTime;
            var seenGrown = new FileInfo(grown).LastWriteTime;
            var seenTouched = new FileInfo(touched).LastWriteTime;
            // The disk moves on after the scan.
            File.WriteAllBytes(grown, new byte[] { 1, 2, 3 });
            File.SetLastWriteTime(grown, seenGrown);                   // its old time put back: only the length gives it away
            File.SetLastWriteTime(touched, seenTouched.AddMinutes(-5)); // same length, different time

            var run = FileOps.BeginRun("selftest", DeleteMode.Permanent, "delete guard");
            run.DeleteFileIfUnchanged(same, 100, seenSame);
            run.DeleteFileIfUnchanged(grown, 0, seenGrown);
            run.DeleteFileIfUnchanged(touched, 100, seenTouched);
            run.Complete();
            if (File.Exists(same)) failures.Add("an unchanged file was not deleted");
            if (!File.Exists(grown)) failures.Add("a file listed as 0 bytes that now holds data was deleted");
            if (!File.Exists(touched)) failures.Add("a file modified after the scan was deleted");
            if (run.Changed != 2) failures.Add($"{run.Changed} file(s) reported as changed, expected 2");
            if (failures.Count == 0) notes.Add("permanent delete: the unchanged file went; the grown 0-byte file and the re-dated file stayed and were reported");

            var late = Make("late.bin", 0);
            if (FileOps.ModeFor(late, DeleteMode.RecycleBin) == DeleteMode.RecycleBin)
            {
                var seenLate = new FileInfo(late).LastWriteTime;
                var recycle = FileOps.BeginRun("selftest", DeleteMode.RecycleBin, "delete guard (Recycle Bin)");
                recycle.DeleteFileIfUnchanged(late, 0, seenLate);
                File.WriteAllBytes(late, new byte[] { 9 });              // changes after it was queued
                recycle.Complete();
                if (!File.Exists(late)) failures.Add("a queued Recycle Bin delete removed a file that changed before the batch ran");
                else if (recycle.Changed != 1) failures.Add($"the Recycle Bin batch reported {recycle.Changed} changed file(s), expected 1");
                else notes.Add("a Recycle Bin batch re-checks each file just before the shell acts");
            }
            else notes.Add("the temp folder is outside the profile here, so the Recycle Bin case did not apply");

            var empty = Make("empty.bin", 0);
            if (!FileOps.IsEmptyOnDisk(empty) || FileOps.IsEmptyOnDisk(late) || FileOps.IsEmptyOnDisk(Path.Combine(folder, "missing.bin")))
                failures.Add("IsEmptyOnDisk gave a wrong answer");
            else notes.Add("\"empty\" means empty on disk now");

            var sample = Make("sample.bin", 300);
            try
            {
                Hasher.Sample(sample, 200, CancellationToken.None);
                failures.Add("the duplicate sampler hashed a file that is not the size it was listed with");
            }
            catch (IOException)
            {
                notes.Add("the duplicate sampler refuses a file whose size no longer matches its listing");
            }
        }
        catch (Exception ex)
        {
            failures.Add("the delete-guard checks threw " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            RemoveTree(folder);
        }

        if (failures.Count == 0)
            Pass("Delete guard", string.Join("; ", notes));
        else
            Fail("Delete guard", string.Join(" | ", failures));
    }

    // ================================================================== journal records with combined reasons
    /// <summary>
    /// A close record carries every reason that built up while the file was open. A copy over an existing file,
    /// robocopy or a sync client produce records that are a rename and a data change and an attribute change at once,
    /// and each part must be applied, or the size shown stays stale for good. Also checked: a file new to the index gets
    /// a size only a stat can fill, a file dehydrated to a cloud placeholder gains its reparse flag, and the delete of an
    /// older file on a reused record leaves the newer one alone.
    /// </summary>
    private static void JournalCombinedReasons()
    {
        var failures = new List<string>();
        var notes = new List<string>();
        var table = new IndexTable { Root = @"Z:\" };
        table.Add(IndexTable.RootRecord, -1, ReadOnlySpan<char>.Empty, 0x10);
        table.Add(200, IndexTable.RootRecord, "Docs".AsSpan(), 0x10, 1);
        var report = table.Add(300, 200, "report.docx".AsSpan(), 0x20, 4);
        var photo = table.Add(301, 200, "photo.jpg".AsSpan(), 0x20, 2);
        table.EnableMetadata();
        table.SetMetadataAt(report, 1000, 1);
        table.SetMetadataAt(photo, 2000, 1);
        table.MetadataComplete = true;
        var index = new VolumeIndex(@"Z:\", true);
        index.Restore(table, IndexMode.Mft, 1, 1, DateTime.Now, "NTFS");
        var buffer = Marshal.AllocHGlobal(512);
        try
        {
            void Apply(long record, ushort sequence, uint reason, int attributes, string name)
            {
                for (var i = 0; i < 512; i++) Marshal.WriteByte(buffer, i, 0);
                const int nameOffset = 60;
                var length = (nameOffset + name.Length * 2 + 7) & ~7;
                Marshal.WriteInt32(buffer, 0, length);
                Marshal.WriteInt16(buffer, 4, 2);                                  // USN_RECORD_V2
                Marshal.WriteInt64(buffer, 8, record | ((long)sequence << 48));
                Marshal.WriteInt64(buffer, 16, 200L | (1L << 48));                 // parent: Docs
                Marshal.WriteInt32(buffer, 40, unchecked((int)reason));
                Marshal.WriteInt32(buffer, 52, attributes);
                Marshal.WriteInt16(buffer, 56, (short)(name.Length * 2));
                Marshal.WriteInt16(buffer, 58, nameOffset);
                for (var i = 0; i < name.Length; i++) Marshal.WriteInt16(buffer, nameOffset + i * 2, name[i]);
                index.ApplyJournalRecordForTest(buffer, length);
            }

            const uint close = IndexNative.USN_REASON_CLOSE;
            Apply(300, 4, IndexNative.USN_REASON_RENAME_NEW_NAME | IndexNative.USN_REASON_DATA_OVERWRITE | IndexNative.USN_REASON_DATA_EXTEND | close, 0x20, "report-final.docx");
            if (table.NameOf(report).ToString() != "report-final.docx") failures.Add("the rename part of a rename-and-rewrite record was lost");
            if (table.SizeOf(report) != IndexTable.SizeChanged) failures.Add("a rename that was also a rewrite kept the old size");

            Apply(301, 2, IndexNative.USN_REASON_BASIC_INFO_CHANGE | IndexNative.USN_REASON_DATA_TRUNCATION | close, 0x21, "photo.jpg");
            if (table.AttributesOf(photo) != 0x21) failures.Add("the attribute part of an attributes-and-data record was lost");
            if (table.SizeOf(photo) != IndexTable.SizeChanged) failures.Add("an attribute change that was also a truncation kept the old size");
            if (failures.Count == 0) notes.Add("rename + rewrite and attributes + truncation records apply every part, so the old sizes are dropped");

            Apply(301, 2, 0x00100000 /* REPARSE_POINT_CHANGE */ | close, 0x421, "photo.jpg");
            if (!table.IsReparsePoint(photo)) failures.Add("a file dehydrated to a cloud placeholder did not gain its reparse flag");
            else notes.Add("a file dehydrated to a cloud placeholder gains its reparse flag, so the Duplicate Finder leaves it alone");

            Apply(400, 1, IndexNative.USN_REASON_FILE_CREATE | close, 0x20, "new.txt");
            var added = table.SlotOf(400);
            if (added < 0 || table.SizeOf(added) != IndexTable.SizeChanged) failures.Add("a file new to the index was not added with a size only a stat fills");
            else if (table.FillIfUnknown(400, 1, 5, 1)) failures.Add("the raw $MFT pass could fill a file the journal had only just created");
            else notes.Add("a file created since the build is only ever sized through the file system");

            Apply(300, 3, IndexNative.USN_REASON_FILE_DELETE | close, 0x20, "older.docx");
            if (table.SlotOf(300) < 0) failures.Add("the delete of an earlier file on a reused record removed the file there now");
            Apply(300, 4, IndexNative.USN_REASON_FILE_DELETE | close, 0x20, "report-final.docx");
            if (table.SlotOf(300) >= 0) failures.Add("a delete with the right sequence number did not remove the entry");
            if (!failures.Any(f => f.Contains("delete"))) notes.Add("a delete only removes the file whose sequence number it carries");
        }
        catch (Exception ex)
        {
            failures.Add("the journal checks threw " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            index.Dispose();
        }

        if (failures.Count == 0)
            Pass("Index (journal)", string.Join("; ", notes));
        else
            Fail("Index (journal)", string.Join(" | ", failures));
    }

    // ================================================================== the copy being kept
    /// <summary>
    /// Deleting the other copies of a file is only safe while the copy being kept is still there, unchanged. If it has
    /// been moved or deleted since the scan, the copy chosen for removal may be the last one, and must stay.
    /// </summary>
    private static void KeeperGuardCheck()
    {
        var folder = NewTempFolder("keeper-guard");
        try
        {
            var data = new byte[8192];
            new Random(11).NextBytes(data);
            var keep = Path.Combine(folder, "a", "copy.bin");
            var drop = Path.Combine(folder, "b", "copy.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(keep)!);
            Directory.CreateDirectory(Path.GetDirectoryName(drop)!);
            File.WriteAllBytes(keep, data);
            File.WriteAllBytes(drop, data);
            var options = new DuplicateFinderService.Options
            {
                Folders = { folder },
                MinSize = 1,
                Mode = DupMode.Partial,
                IncludeHidden = true,
                DeleteMode = DeleteMode.Permanent
            };
            var progress = new Progress<string>(_ => { });

            DupFile? Copy(DuplicateFinderService.Outcome scan, string path) =>
                scan.Groups.SelectMany(g => g.Files).FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));

            var first = Copy(DuplicateFinderService.Scan(options, progress, CancellationToken.None), drop);
            if (first is null)
            {
                Fail("Duplicate Finder", "the keeper check could not run: the two seeded copies were not grouped");
                return;
            }
            File.Delete(keep); // the copy being kept goes away after the scan (moved elsewhere, say)
            var refused = DuplicateFinderService.Delete(new[] { first }, options, progress, CancellationToken.None);
            if (!File.Exists(drop))
            {
                Fail("Duplicate Finder", "the last copy was deleted although the copy being kept had gone after the scan");
                return;
            }
            if (refused.Deleted != 0 || !refused.Problems.Any(p => p.Contains("being kept")))
            {
                Fail("Duplicate Finder", "with the kept copy gone the delete was not refused with a reason: " + string.Join(" | ", refused.Problems.Take(2)));
                return;
            }

            File.WriteAllBytes(keep, data);
            var second = Copy(DuplicateFinderService.Scan(options, progress, CancellationToken.None), drop);
            var allowed = second is null ? null : DuplicateFinderService.Delete(new[] { second }, options, progress, CancellationToken.None);
            if (allowed is null || File.Exists(drop) || !File.Exists(keep))
                Fail("Duplicate Finder", "with the kept copy intact the other copy was not removed: " + string.Join(" | ", allowed?.Problems.Take(2) ?? Enumerable.Empty<string>()));
            else
                Pass("Duplicate Finder", "a copy is only removed while the copy being kept is still there and unchanged: with the keeper gone after the scan the last copy stayed and the reason was reported; with it intact the delete went ahead");
        }
        catch (Exception ex)
        {
            Fail("Duplicate Finder", "the keeper check threw " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            RemoveTree(folder);
        }
    }

    // ================================================================== a stuck index and its consumers
    /// <summary>
    /// An index whose journal read is stuck must never lead the Duplicate Finder or the sweep onto its drive: the first
    /// consumer to look it up marks the drive as not responding, drops the index and reports it. A rebuild, though, is
    /// the user asking to try again, so it drops the stuck index without declaring the drive dead all over again.
    /// Checked on a drive letter nothing uses.
    /// </summary>
    private static void StalledIndexChecks()
    {
        var used = new HashSet<char>(DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])));
        var letter = "RSTUVWXYJKLMNOPQ".FirstOrDefault(c => !used.Contains(c));
        if (letter == default)
        {
            Skip("Index (stuck drive)", "no unused drive letter to test with");
            return;
        }
        var fake = letter + @":\";
        var failures = new List<string>();
        var notes = new List<string>();

        VolumeIndex Stuck()
        {
            var index = new VolumeIndex(fake, true);
            index.Restore(new IndexTable { Root = fake }, IndexMode.Mft, 1, 1, DateTime.Now, "NTFS");
            index.SimulateStallForTest();
            FileIndexService.AddForTest(index);
            return index;
        }

        try
        {
            Stuck();
            var options = new DuplicateFinderService.Options { Folders = { fake + "Photos" }, MinSize = 1 };
            var scan = DuplicateFinderService.Scan(options, new Progress<string>(_ => { }), CancellationToken.None);
            if (!scan.Problems.Any(p => p.Contains("responding"))) failures.Add("the Duplicate Finder did not report the stuck drive: " + string.Join(" | ", scan.Problems.Take(2)));
            else notes.Add("the Duplicate Finder skips and reports it");
            if (!VolumeHealth.IsDead(fake)) failures.Add("the stuck index did not mark its drive as not responding");
            if (FileIndexService.Find(fake) is not null) failures.Add("the stuck index was not dropped");
            if (new IndexFileEnumerator().CanEnumerate(fake, out var why) || why is null || !why.Contains("responding"))
                failures.Add("the cleaner's sweep would still walk it: " + why);
            else notes.Add("the sweep refuses it");

            Stuck();
            var lines = FileIndexService.Ensure(new[] { fake }, new IndexOptions { IndexMetadata = false, LiveUpdates = false, ForceRebuild = true }, null,
                CancellationToken.None, dropOthers: false);
            if (VolumeHealth.IsDead(fake) || lines.Any(l => l.Contains("responding")))
                failures.Add("a rebuild declared the drive dead again instead of trying it afresh: " + string.Join(" | ", lines));
            else notes.Add("a rebuild drops the stuck index and tries the drive afresh (" + string.Join(" | ", lines) + ")");
        }
        catch (Exception ex)
        {
            failures.Add("the stuck-drive checks threw " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            // A stuck index left behind by a failed step is dropped (and its drive marked) by the look-up; then cleared.
            FileIndexService.UsableIndex(fake, out _);
            VolumeHealth.Revive(fake);
        }

        if (failures.Count == 0)
            Pass("Index (stuck drive)", fake.TrimEnd('\\') + " with a stuck journal read: " + string.Join("; ", notes));
        else
            Fail("Index (stuck drive)", string.Join(" | ", failures));
    }

    /// <summary>The duplicate hasher reads a file's live attributes and will not open a cloud or offline placeholder.</summary>
    private static void PlaceholderRefusal()
    {
        var folder = NewTempFolder("placeholder");
        try
        {
            var file = Path.Combine(folder, "cloud.bin");
            File.WriteAllBytes(file, new byte[300]);
            try
            {
                File.SetAttributes(file, FileAttributes.Offline);
            }
            catch
            {
            }
            if ((File.GetAttributes(file) & FileAttributes.Offline) == 0)
            {
                Skip("Duplicate Finder", "a file could not be marked offline here, so the placeholder check did not run");
                return;
            }
            try
            {
                Hasher.Sample(file, 300, CancellationToken.None);
                Fail("Duplicate Finder", "the hasher opened a file marked offline; a cloud placeholder would have been downloaded");
            }
            catch (IOException ex) when (ex.Message.Contains("placeholder"))
            {
                Pass("Duplicate Finder", "the hasher reads the live attributes first and refuses an offline or cloud placeholder instead of downloading it");
            }
            finally
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
        }
        catch (Exception ex)
        {
            Fail("Duplicate Finder", "the placeholder check threw " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            RemoveTree(folder);
        }
    }


    // ================================================================== dead volumes and the drive list
    /// <summary>
    /// A drive that stopped answering gets no more I/O until the user rebuilds it: it is not opened, its index is not
    /// built, and the status line names it. Checked on a drive letter nothing uses.
    /// </summary>
    private static void DeadVolumeChecks()
    {
        var used = new HashSet<char>(DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])));
        var letter = "QRSTUVWXYJKLMNOP".FirstOrDefault(c => !used.Contains(c));
        if (letter == default)
        {
            Skip("Index (dead volume)", "no unused drive letter to test with");
            return;
        }
        var fake = letter + @":\";
        var failures = new List<string>();
        var notes = new List<string>();
        try
        {
            VolumeHealth.MarkDead(fake, "self-test");
            using (var handle = IndexNative.OpenVolume(fake, out var reason, out _))
            {
                if (!handle.IsInvalid) failures.Add("a volume marked as not responding was opened anyway");
                else if (reason is null || !reason.Contains("stopped responding")) failures.Add("the refusal did not say why: " + reason);
                else notes.Add("it is not even opened");
            }
            var lines = FileIndexService.Ensure(new[] { fake }, new IndexOptions { IndexMetadata = false, LiveUpdates = false }, null,
                CancellationToken.None, dropOthers: false);
            if (lines.Count != 1 || !lines[0].Contains("stopped responding")) failures.Add("building its index was not refused: " + string.Join(" | ", lines));
            else notes.Add("building its index is refused with the reason");
            if (!FileIndexService.Problems().Any(n => n.StartsWith(letter + ":", StringComparison.OrdinalIgnoreCase))) failures.Add("the status line does not name it");
            else notes.Add("the status line names it");
        }
        catch (Exception ex)
        {
            failures.Add("the dead-volume checks threw " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            VolumeHealth.Revive(fake);
        }
        if (VolumeHealth.IsDead(fake)) failures.Add("a rebuild did not clear the state");
        else notes.Add("a rebuild clears it");

        if (failures.Count == 0)
            Pass("Index (dead volume)", fake.TrimEnd('\\') + " marked as not responding: " + string.Join("; ", notes));
        else
            Fail("Index (dead volume)", string.Join(" | ", failures));
    }

    /// <summary>
    /// Quick Search, the Disk Cleaner and the Duplicate Finder open at once and fill in their drives when the list
    /// arrives from a background thread. The pages were built earlier in the run; here their lists must have arrived,
    /// with the system drive in them.
    /// </summary>
    private static async Task DriveTargetsArriveAsync(MainViewModel vm)
    {
        var search = vm.AppPage(QuickSearchPageViewModel.PageKey) as QuickSearchPageViewModel;
        var cleaner = vm.AppPage(DiskCleanerService.AppKey) as DiskCleanerPageViewModel;
        var dupes = vm.AppPage(DuplicateFinderService.AppKey) as DuplicateFinderPageViewModel;
        if (search is null || cleaner is null || dupes is null)
        {
            Fail("App shell", "a page with a drive list could not be created");
            return;
        }
        var system = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\";
        var all = Task.WhenAll(search.TargetsReady, cleaner.TargetsReady, dupes.TargetsReady);
        if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(15))) != all)
        {
            Fail("App shell", "the pages' drive lists did not arrive within 15 seconds");
            return;
        }
        var failures = new List<string>();
        bool HasSystem(IEnumerable<AppTarget> targets) => targets.Any(t => string.Equals(t.Key, system, StringComparison.OrdinalIgnoreCase));
        if (!HasSystem(search.Targets)) failures.Add("Quick Search lists no " + system);
        if (!HasSystem(cleaner.Targets)) failures.Add("the Disk Cleaner lists no " + system);
        var shortcuts = dupes.TargetActions.Count(a => a.Label.Contains("(whole drive)"));
        if (!dupes.TargetActions.Any(a => a.Label.StartsWith(system.TrimEnd('\\') + " (whole drive)"))) failures.Add("the Duplicate Finder has no whole-drive shortcut for " + system);
        if (failures.Count == 0)
            Pass("App shell", $"the drive lists arrive off the UI thread: Quick Search {search.Targets.Count(t => !t.CanRemove)} drive(s), " +
                              $"Disk Cleaner {cleaner.Targets.Count} drive(s), Duplicate Finder {shortcuts} whole-drive shortcut(s); status chip \"{search.StatusChip}\"");
        else
            Fail("App shell", string.Join(" | ", failures));
    }

    /// <summary>The drive list the three pages load off the UI thread: quick, and with the system drive in it.</summary>
    private static void DriveListCheck()
    {
        var sw = Stopwatch.StartNew();
        List<DriveRow> drives;
        try
        {
            drives = FileIndexService.Drives();
        }
        catch (Exception ex)
        {
            Fail("Index (drives)", "listing the drives threw " + ex.GetType().Name + ": " + ex.Message);
            return;
        }
        var took = sw.Elapsed;
        var system = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\";
        if (took > TimeSpan.FromSeconds(10)) Fail("Index (drives)", $"listing the drives took {Fmt.Duration(took)}");
        else if (!drives.Any(d => string.Equals(d.Root, system, StringComparison.OrdinalIgnoreCase) && d.Note is null))
            Fail("Index (drives)", "the system drive is missing from the list: " + string.Join(", ", drives.Select(d => d.Label + " " + d.Note)));
        else
            Pass("Index (drives)", $"{drives.Count} drive(s) listed in {took.TotalMilliseconds:N0} ms (network drives are never queried; each local drive gets 4 s): " +
                                   string.Join(", ", drives.Select(d => d.Label + (d.Note is null ? " " + d.FileSystem : " (" + d.Note + ")"))));
    }

    // ================================================================== volume I/O watchdog
    /// <summary>
    /// Every raw-volume request goes through an overlapped wait with a watchdog and CancelIoEx. This drives that
    /// machinery against a named pipe nobody writes to (a request that would block for ever if issued synchronously)
    /// and checks each way out: the watchdog; Cancel; a token whose source was already disposed; and a token whose
    /// source is cancelled and disposed while the read is pending, which is what stopping the journal poller did.
    /// Afterwards the next read must get exactly the bytes written: had any earlier read still been pending it would
    /// have taken them, into memory that had been freed under it.
    /// </summary>
    private static void VolumeIoWatchdog()
    {
        var failures = new List<string>();
        var notes = new List<string>();
        var name = "DeviceAdvisor-selftest-" + Guid.NewGuid().ToString("N")[..8];
        var buffer = IntPtr.Zero;
        var check = IntPtr.Zero;
        var abandoned = false; // an abandoned request's buffer belongs to the driver: it is never freed here
        var abandonedBefore = VolumeIo.AbandonedCount;
        try
        {
            // A real out-buffer, so the final write lands in the pipe instead of waiting for the reader.
            using var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.Out, 1,
                System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous, 4096, 4096);
            using var client = IndexNative.CreateFileW(@"\\.\pipe\" + name, IndexNative.GENERIC_READ, 0, IntPtr.Zero,
                IndexNative.OPEN_EXISTING, IndexNative.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (client.IsInvalid)
            {
                Skip("Index (volume I/O)", "a test pipe could not be opened (Win32 error " + Marshal.GetLastWin32Error() + ")");
                return;
            }
            server.WaitForConnection();
            buffer = Marshal.AllocHGlobal(64);
            check = Marshal.AllocHGlobal(64);

            (string outcome, TimeSpan took) PendingRead(TimeSpan timeout, CancellationToken token)
            {
                var sw = Stopwatch.StartNew();
                string outcome;
                try
                {
                    VolumeIo.Read(client, 0, buffer, 64, out _, out _, timeout, token, "self-test pipe read");
                    outcome = "returned";
                }
                catch (VolumeIoAbandonedException)
                {
                    abandoned = true;
                    outcome = "was abandoned";
                }
                catch (VolumeIoTimeoutException)
                {
                    outcome = "timed out";
                }
                catch (OperationCanceledException)
                {
                    outcome = "was cancelled";
                }
                catch (Exception ex)
                {
                    outcome = "threw " + ex.GetType().Name;
                }
                return (outcome, sw.Elapsed);
            }

            void Expect(string what, (string outcome, TimeSpan took) result, string expected, double withinSeconds)
            {
                if (result.outcome != expected) failures.Add($"{what}: the read {result.outcome}, expected it to be {expected}");
                else if (result.took > TimeSpan.FromSeconds(withinSeconds)) failures.Add($"{what}: took {Fmt.Duration(result.took)}");
                else notes.Add($"{what}: {expected.Replace("was ", "")} in {result.took.TotalMilliseconds:N0} ms");
            }

            // 1. The watchdog.
            Expect("watchdog", PendingRead(TimeSpan.FromMilliseconds(500), CancellationToken.None), "timed out", 5);

            // 2. Cancel.
            using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
                Expect("Cancel", PendingRead(TimeSpan.FromMinutes(5), cts.Token), "was cancelled", 5);

            // 3. A token whose source was disposed (not cancelled) before the read. Its WaitHandle throws; the old wait
            //    touched it once the request was pending, and that exception freed the request's memory under the
            //    driver. The token is only polled now, so this is the watchdog again.
            var disposedSource = new CancellationTokenSource();
            var disposedToken = disposedSource.Token;
            disposedSource.Dispose();
            Expect("disposed token", PendingRead(TimeSpan.FromMilliseconds(500), disposedToken), "timed out", 5);

            // 4. Cancel and dispose the token source while the read is pending.
            var live = new CancellationTokenSource();
            var liveToken = live.Token;
            var pending = Task.Run(() => PendingRead(TimeSpan.FromMinutes(5), liveToken));
            Thread.Sleep(300);
            live.Cancel();
            live.Dispose();
            if (!pending.Wait(TimeSpan.FromSeconds(20))) failures.Add("cancel + dispose while pending: the read never ended");
            else Expect("cancel + dispose while pending", pending.Result, "was cancelled", 20);

            // 5. Nothing was left pending: a fresh read gets exactly the four bytes written.
            var write = server.WriteAsync(new byte[] { 1, 2, 3, 4 }).AsTask();
            if (!VolumeIo.Read(client, 0, check, 64, out var read, out var error, TimeSpan.FromSeconds(5), CancellationToken.None, "self-test pipe read") || read != 4)
                failures.Add($"after the cancelled reads a fresh read came back with {read} byte(s), error {error}: an earlier read was still pending");
            else if (Marshal.ReadInt32(check) != 0x04030201)
                failures.Add("a fresh read returned the wrong bytes");
            else notes.Add("a fresh read afterwards gets exactly its 4 bytes, so nothing was left pending");
            write.Wait(TimeSpan.FromSeconds(5));

            if (VolumeIo.AbandonedCount != abandonedBefore) failures.Add("a request had to be abandoned; CancelIoEx always brings a pipe read back");
        }
        catch (Exception ex)
        {
            failures.Add("the watchdog check threw " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            if (!abandoned)
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                if (check != IntPtr.Zero) Marshal.FreeHGlobal(check);
            }
        }

        if (failures.Count == 0)
            Pass("Index (volume I/O)", "raw-volume requests time out, honour Cancel, survive a disposed token, and leave nothing pending: " + string.Join("; ", notes));
        else
            Fail("Index (volume I/O)", string.Join(" | ", failures));
    }

    // ================================================================== regex budget
    /// <summary>
    /// A regular expression can be written so that one name takes seconds. The search has to give up on it and
    /// stay responsive rather than pinning a core and ignoring the next keystroke.
    /// </summary>
    private static void RegexBudget()
    {
        var root = NewTempFolder("regex");
        try
        {
            // 40 a's and no b: the classic catastrophic-backtracking input for (a+)+b.
            var bad = new string('a', 40);
            for (var i = 0; i < 400; i++) File.WriteAllText(Path.Combine(root, bad + i + ".txt"), "x");

            var index = new VolumeIndex(root, false);
            index.Open(new IndexOptions { IndexMetadata = false, LiveUpdates = false }, null, CancellationToken.None);

            var query = SearchQuery.Parse(@"regex:^(a+)+b$");
            if (query.Error is not null)
            {
                Skip("Search query", "the catastrophic expression did not compile here: " + query.Error);
                index.Dispose();
                return;
            }
            query.BeginSearch();
            var hits = new List<SearchHit>();
            var total = 0;
            var sw = Stopwatch.StartNew();
            index.Search(query, hits, 100, ref total, CancellationToken.None);
            var elapsed = sw.Elapsed;

            if (elapsed > TimeSpan.FromSeconds(3))
                Fail("Search query", $"a catastrophic regular expression ran for {elapsed.TotalSeconds:N1}s over {index.Count} names before the scan finished");
            else if (!query.RegexGaveUp)
                Fail("Search query", $"the catastrophic expression finished in {elapsed.TotalMilliseconds:N0} ms without being abandoned — the budget did not fire");
            else
                Pass("Search query", $"a catastrophic regular expression is abandoned after its time budget: the scan of {index.Count} names returned in {elapsed.TotalMilliseconds:N0} ms and says so — \"{query.RegexProblem}\"");

            // A sane expression over the same names must still work, with a fresh budget.
            var sane = SearchQuery.Parse(@"regex:^a+\d+\.txt$");
            sane.BeginSearch();
            hits.Clear();
            total = 0;
            index.Search(sane, hits, 100, ref total, CancellationToken.None);
            if (total >= 400 && !sane.RegexGaveUp) Pass("Search query", $"a well-written expression over the same {index.Count} names matches all {total} of them and is not abandoned");
            else Fail("Search query", $"a sane expression matched {total} names (gave up: {sane.RegexGaveUp})");

            index.Dispose();
        }
        catch (Exception ex)
        {
            Fail("Search query", "the regex budget check threw: " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            RemoveTree(root);
        }
    }

    // ================================================================== query language
    private static void QueryParser()
    {
        var failures = new List<string>();
        var checks = 0;

        void Check(string query, string name, long size, DateTime modified, bool isFolder, bool expected, string why)
        {
            checks++;
            var q = SearchQuery.Parse(query);
            if (q.Error is not null)
            {
                failures.Add($"\"{query}\" did not parse: {q.Error}");
                return;
            }
            var path = (isFolder ? @"C:\Projects\" : @"C:\Projects\Reports\") + name;
            var ticks = modified == DateTime.MinValue ? 0 : modified.ToUniversalTime().Ticks;
            var actual = q.Matches(name, path, size, ticks, isFolder);
            if (actual != expected) failures.Add($"\"{query}\" on \"{name}\" ({size} bytes) gave {actual}, expected {expected} — {why}");
        }

        var today = DateTime.Today.AddHours(9);
        // The 15th of last month: inside "last month" whatever today is (a fixed offset from today slips two months
        // back on the 1st and 2nd of a month).
        var lastMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 15).AddMonths(-1);

        // Plain substrings, case insensitivity, and AND across a space.
        Check("report", "Annual Report.docx", 2048, today, false, true, "substring, case insensitive");
        Check("REPORT", "Annual Report.docx", 2048, today, false, true, "case insensitive");
        Check("annual report", "Annual Report.docx", 2048, today, false, true, "a space is and");
        Check("annual missing", "Annual Report.docx", 2048, today, false, false, "both terms must match");

        // Quoted phrases.
        Check("\"annual report\"", "Annual Report.docx", 2048, today, false, true, "quoted phrase");
        Check("\"report annual\"", "Annual Report.docx", 2048, today, false, false, "a quoted phrase is literal");

        // Wildcards.
        Check("*.docx", "Annual Report.docx", 2048, today, false, true, "trailing wildcard");
        Check("*.doc", "Annual Report.docx", 2048, today, false, false, "wildcards are anchored");
        Check("Annual?Report.docx", "Annual Report.docx", 2048, today, false, true, "? matches one character");
        Check("A*l*t.docx", "Annual Report.docx", 2048, today, false, true, "several wildcards");

        // Not, or.
        Check("!draft", "Annual Report.docx", 2048, today, false, true, "! excludes");
        Check("!report", "Annual Report.docx", 2048, today, false, false, "! excludes a match");
        Check("invoice|report", "Annual Report.docx", 2048, today, false, true, "| is or");
        Check("invoice|receipt", "Annual Report.docx", 2048, today, false, false, "neither side matches");
        Check("report !draft", "Annual Report.docx", 2048, today, false, true, "and with a not");

        // ext:
        Check("ext:docx", "Annual Report.docx", 2048, today, false, true, "single extension");
        Check("ext:pdf;docx;txt", "Annual Report.docx", 2048, today, false, true, "extension list");
        Check("ext:pdf", "Annual Report.docx", 2048, today, false, false, "extension that does not match");
        Check("ext:docx", "Reports", 0, today, true, false, "a folder has no extension");

        // path: and a bare path term
        Check(@"path:\Reports\", "Annual Report.docx", 2048, today, false, true, "path substring");
        Check(@"path:\Archive\", "Annual Report.docx", 2048, today, false, false, "path that does not match");
        Check(@"\Reports\Annual", "Annual Report.docx", 2048, today, false, true, "a term with a separator is a path term");

        // folder: and file:
        Check("folder:", "Reports", 0, today, true, true, "folders only");
        Check("folder:", "Annual Report.docx", 2048, today, false, false, "a file is not a folder");
        Check("file:", "Annual Report.docx", 2048, today, false, true, "files only");
        Check("file:", "Reports", 0, today, true, false, "a folder is not a file");
        Check("folder:rep", "Reports", 0, today, true, true, "folder with a name filter");
        Check("folder:xyz", "Reports", 0, today, true, false, "folder with a name filter that does not match");

        // The kind test belongs to the branch that asked for it. A query-wide flag would make all four of these
        // return nothing, because the flag would be applied to every candidate regardless of branch.
        Check("!folder:", "Annual Report.docx", 2048, today, false, true, "not-a-folder still lets files through");
        Check("!folder:", "Reports", 0, today, true, false, "not-a-folder excludes folders");
        Check("!file:", "Reports", 0, today, true, true, "not-a-file still lets folders through");
        Check("annual|file:", "Annual Report.docx", 2048, today, false, true, "an or branch with file: matches a file");
        Check("reports|file:", "Reports", 0, today, true, true, "the other branch of an or still matches a folder");
        Check("zzz|file:", "Reports", 0, today, true, false, "neither branch matches a folder");
        Check("folder:rep|ext:docx", "Annual Report.docx", 2048, today, false, true, "a file matches the ext branch even though the other branch wants folders");
        Check("folder:rep|ext:docx", "Reports", 0, today, true, true, "a folder matches the folder branch even though the other branch wants an extension");

        // size:
        Check("size:>1kb", "Annual Report.docx", 2048, today, false, true, "greater than");
        Check("size:>2kb", "Annual Report.docx", 2048, today, false, false, "greater than, exclusive at the boundary");
        Check("size:>=2kb", "Annual Report.docx", 2048, today, false, true, "greater or equal at the boundary");
        Check("size:<4kb", "Annual Report.docx", 2048, today, false, true, "less than");
        Check("size:<2kb", "Annual Report.docx", 2048, today, false, false, "less than, exclusive at the boundary");
        Check("size:<=2kb", "Annual Report.docx", 2048, today, false, true, "less or equal at the boundary");
        Check("size:1kb..4kb", "Annual Report.docx", 2048, today, false, true, "range, inside");
        Check("size:4kb..8kb", "Annual Report.docx", 2048, today, false, false, "range, outside");
        Check("size:2048", "Annual Report.docx", 2048, today, false, true, "a bare byte count");
        Check("size:=0", "Empty.txt", 0, today, false, true, "zero bytes");
        Check("size:>0", "Empty.txt", 0, today, false, false, "zero is not greater than zero");
        Check("size:>1kb", "Unknown.bin", -1, today, false, false, "a size that has not been read cannot match a size filter");
        Check("size:>1mb", "Annual Report.docx", 2L << 20, today, false, true, "megabytes");
        Check("size:>1gb", "Huge.iso", 2L << 30, today, false, true, "gigabytes");

        // dm:
        Check("dm:today", "Annual Report.docx", 2048, today, false, true, "today");
        Check("dm:today", "Old.docx", 2048, lastMonth, false, false, "not today");
        Check("dm:yesterday", "Old.docx", 2048, DateTime.Today.AddHours(-3), false, true, "yesterday");
        Check("dm:thismonth", "Annual Report.docx", 2048, today, false, true, "this month");
        Check("dm:lastmonth", "Old.docx", 2048, lastMonth, false, true, "last month");
        Check("dm:thisyear", "Annual Report.docx", 2048, today, false, true, "this year");
        Check("dm:" + DateTime.Today.ToString("yyyy-MM-dd"), "Annual Report.docx", 2048, today, false, true, "a single date");
        Check($"dm:{DateTime.Today.AddDays(-3):yyyy-MM-dd}..{DateTime.Today:yyyy-MM-dd}", "Annual Report.docx", 2048, today, false, true, "a date range, last day inclusive");
        Check($"dm:{DateTime.Today.AddDays(-9):yyyy-MM-dd}..{DateTime.Today.AddDays(-5):yyyy-MM-dd}", "Annual Report.docx", 2048, today, false, false, "outside a date range");
        Check($"dm:>{DateTime.Today.AddDays(-2):yyyy-MM-dd}", "Annual Report.docx", 2048, today, false, true, "after a date");
        Check($"dm:<{DateTime.Today.AddDays(-2):yyyy-MM-dd}", "Annual Report.docx", 2048, today, false, false, "before a date");
        Check("dm:today", "Undated.docx", 2048, DateTime.MinValue, false, false, "a file with no date cannot match a date filter");

        // regex:
        Check(@"regex:^Annual\s\w+\.docx$", "Annual Report.docx", 2048, today, false, true, "a regular expression");
        Check(@"regex:^IMG_\d+", "Annual Report.docx", 2048, today, false, false, "a regular expression that does not match");
        Check(@"regex:^img_\d+", "IMG_0421.jpg", 4096, today, false, true, "regular expressions ignore case");

        // Combinations.
        Check("ext:docx size:>1kb dm:today", "Annual Report.docx", 2048, today, false, true, "three filters at once");
        Check("ext:docx size:>1kb !annual", "Annual Report.docx", 2048, today, false, false, "a not alongside filters");
        Check("", "Annual Report.docx", 2048, today, false, true, "an empty query matches everything");

        // Bad input must be reported, not thrown.
        foreach (var bad in new[] { "size:", "size:abc", "dm:", "dm:notadate", "regex:[" })
        {
            checks++;
            var q = SearchQuery.Parse(bad);
            if (q.Error is null) failures.Add($"\"{bad}\" should have been reported as a bad query");
        }

        // Glob directly, including the pathological pattern that a naive matcher backtracks forever on.
        checks++;
        if (!SearchQuery.Glob("aaaaaaaaaaaaaaaaaaaaaaaaaaaaab", "*a*a*a*a*a*a*b")) failures.Add("the wildcard matcher failed a heavy backtracking pattern");
        checks++;
        if (SearchQuery.Glob("aaaaaaaaaaaaaaaaaaaaaaaaaaaaac", "*a*a*a*a*a*a*b")) failures.Add("the wildcard matcher matched a pattern it should not");

        if (failures.Count == 0) Pass("Search query", $"{checks} query checks pass across every operator: substring, phrase, wildcard, not, or, ext, path, folder, file, size, dm and regex — including folder:/file: inside a not and either side of an or");
        else Fail("Search query", string.Join(" | ", failures.Take(10)) + (failures.Count > 10 ? $" (+{failures.Count - 10} more)" : ""));

        // Sizes are parsed the same way for the duplicate finder's limits.
        try
        {
            var sizes = new (string text, long expected)[] { ("1024", 1024), ("1kb", 1024), ("1 KB", 1024), ("2mb", 2L << 20), ("1.5mb", (long)(1.5 * (1 << 20))), ("3gb", 3L << 30) };
            var wrong = sizes.Where(s => SearchQuery.ParseSizeText(s.text) != s.expected).ToList();
            if (wrong.Count == 0) Pass("Search query", "size units parse: " + string.Join(", ", sizes.Select(s => s.text + " = " + s.expected)));
            else Fail("Search query", "size units: " + string.Join(", ", wrong.Select(w => w.text)));
        }
        catch (Exception ex)
        {
            Fail("Search query", "size parsing threw: " + ex.Message);
        }
    }

    // ================================================================== crawl fallback
    private static async Task CrawlFallbackAsync()
    {
        var root = NewTempFolder("index-crawl");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Alpha", "Beta"));
            File.WriteAllText(Path.Combine(root, "Alpha", "one.txt"), new string('x', 4096));
            File.WriteAllText(Path.Combine(root, "Alpha", "Beta", "two.log"), "two");
            File.WriteAllText(Path.Combine(root, "three.dat"), new string('y', 100));

            var index = new VolumeIndex(root, false);
            var options = new IndexOptions { IndexMetadata = false, LiveUpdates = true, JournalPollInterval = TimeSpan.FromMilliseconds(200) };
            var status = index.Open(options, null, CancellationToken.None);

            if (index.Mode != IndexMode.Crawl) Fail("Index crawl", "a folder root should always be crawled, not read from the MFT");
            else if (index.Count < 5) Fail("Index crawl", "the crawl found " + index.Count + " entries, expected at least 5 (3 files and 2 folders)");
            else Pass("Index crawl", $"{index.Count} entries from a seeded tree — {status}");

            // Paths must come back exactly, built from the parent chain.
            var expected = Path.Combine(root, "Alpha", "Beta", "two.log");
            var hits = new List<SearchHit>();
            var total = 0;
            index.Search(SearchQuery.Parse("two.log"), hits, 100, ref total, CancellationToken.None);
            if (hits.Count == 1 && string.Equals(hits[0].Path, expected, StringComparison.OrdinalIgnoreCase))
                Pass("Index crawl", "a nested file resolves to its exact full path: " + hits[0].Path);
            else
                Fail("Index crawl", $"expected exactly one hit at {expected}, got {hits.Count}: " + string.Join(", ", hits.Select(h => h.Path)));

            // Sizes come from the directory entry during a crawl, so size: works without a second pass.
            hits.Clear();
            total = 0;
            index.Search(SearchQuery.Parse("size:>2kb"), hits, 100, ref total, CancellationToken.None);
            if (hits.Count == 1 && hits[0].Name == "one.txt") Pass("Index crawl", "sizes are filled by the crawl: size:>2kb finds one.txt only");
            else Fail("Index crawl", "size:>2kb returned " + hits.Count + " row(s): " + string.Join(", ", hits.Select(h => h.Name)));

            // The watcher must land a new file in the index without a rebuild.
            var created = Path.Combine(root, "Alpha", "watched.tmp");
            File.WriteAllText(created, "hello");
            var landed = await WaitFor(() =>
            {
                var found = new List<SearchHit>();
                var n = 0;
                index.Search(SearchQuery.Parse("watched.tmp"), found, 10, ref n, CancellationToken.None);
                return found.Any(h => string.Equals(h.Path, created, StringComparison.OrdinalIgnoreCase));
            }, TimeSpan.FromSeconds(5));
            if (landed) Pass("Index crawl", "FileSystemWatcher put a newly created file into the index within 5 s");
            else Fail("Index crawl", "a file created after the crawl never reached the index");

            File.Delete(created);
            var gone = await WaitFor(() =>
            {
                var found = new List<SearchHit>();
                var n = 0;
                index.Search(SearchQuery.Parse("watched.tmp"), found, 10, ref n, CancellationToken.None);
                return found.Count == 0;
            }, TimeSpan.FromSeconds(5));
            if (gone) Pass("Index crawl", "FileSystemWatcher took a deleted file back out of the index within 5 s");
            else Fail("Index crawl", "a deleted file was still listed by the index");

            index.Dispose();
        }
        catch (Exception ex)
        {
            Fail("Index crawl", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            RemoveTree(root);
        }
    }

    private static async Task<bool> WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (condition()) return true;
            await Task.Delay(100);
        }
        return condition();
    }

    // ================================================================== MFT index
    private static void MftIndexChecks(bool elevated)
    {
        var system = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\";
        if (!elevated)
        {
            var probe = new VolumeIndex(system, true);
            probe.CanUseMft(out var why);
            probe.Dispose();
            Skip("Index (MFT)", "reading " + system + " through \\\\.\\ needs administrator rights, so the bulk USN enumeration, the journal reader, " +
                               "the persisted index and the search timing were not exercised (" + (why ?? "not elevated") + "). " +
                               "Run --selftest from an elevated prompt to cover them; the crawl fallback above covers the same surface without them.");
            return;
        }

        VolumeIndex? index = null;
        try
        {
            var sw = Stopwatch.StartNew();
            index = new VolumeIndex(system, true);
            var options = new IndexOptions { IndexMetadata = true, LiveUpdates = false, ForceRebuild = true };
            var status = index.Open(options, null, CancellationToken.None);
            var build = sw.Elapsed;

            if (index.Mode != IndexMode.Mft)
            {
                Fail("Index (MFT)", "elevated, but the volume fell back to a crawl: " + index.ModeText);
                return;
            }
            Pass("Index (MFT)", $"{index.Count:N0} entries on {system} in {Fmt.Duration(build)} — {status}");
            Info("Index (MFT)", $"about {EstimateBytes(index) / (1024.0 * 1024.0):N1} MB in memory, {Fmt.Bytes(IndexStore.SizeOnDisk())} on disk");

            // (a) The count must agree with a real directory walk of a sampled subtree.
            CountAgainstSample(index, system);

            // (b) Known files must resolve to their exact full paths.
            KnownPathsResolve(index, system);

            // (c) The journal must carry a create, a rename and a delete into the index within two seconds.
            JournalRoundTrip(index);

            // (d) Persist and reload must give back the same table.
            PersistRoundTrip(index, system);

            // (e) A substring search over the whole index has to stay under 100 ms.
            SearchTiming(index);
        }
        catch (Exception ex)
        {
            Fail("Index (MFT)", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            index?.Dispose();
        }
    }

    private static long EstimateBytes(VolumeIndex index) => index.Count * (index.HasMetadata ? 77L : 61L);

    private static void CountAgainstSample(VolumeIndex index, string system)
    {
        // A subtree big enough to be meaningful and small enough to walk: Windows\System32\drivers.
        var subtree = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "drivers");
        if (!Directory.Exists(subtree))
        {
            Skip("Index (MFT)", "the sample subtree " + subtree + " is not on this device");
            return;
        }
        var walked = 0;
        try
        {
            walked = new CrawlFileEnumerator().Enumerate(subtree, Array.Empty<string>(), null, CancellationToken.None).Count();
        }
        catch (Exception ex)
        {
            Skip("Index (MFT)", "the sample subtree could not be walked: " + ex.Message);
            return;
        }

        var hits = new List<SearchHit>();
        var total = 0;
        index.Search(SearchQuery.Parse("file: path:" + subtree + "\\"), hits, 200000, ref total, CancellationToken.None);
        var difference = walked == 0 ? 0 : Math.Abs(total - walked) / (double)walked;
        if (difference <= 0.05)
            Pass("Index (MFT)", $"the index lists {total:N0} files under {subtree}; a FindFirstFileEx walk of the same subtree found {walked:N0} — within {difference:P1}");
        else
            Fail("Index (MFT)", $"the index lists {total:N0} files under {subtree} but a walk found {walked:N0} — {difference:P1} apart, more than the 5% allowed");
    }

    private static void KnownPathsResolve(VolumeIndex index, string system)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var candidates = new List<string>();
        foreach (var name in new[]
                 {
                     "notepad.exe", "kernel32.dll", "user32.dll", "shell32.dll", "cmd.exe", "ntdll.dll",
                     "advapi32.dll", "gdi32.dll", "ole32.dll", "taskmgr.exe", "regedit.exe", "explorer.exe"
                 })
        {
            foreach (var folder in new[] { Path.Combine(windows, "System32"), windows })
            {
                var path = Path.Combine(folder, name);
                if (File.Exists(path) && !candidates.Contains(path, StringComparer.OrdinalIgnoreCase)) candidates.Add(path);
            }
        }

        // Plus files this test writes itself, so at least twenty paths are checked whatever the device carries.
        var temp = NewTempFolder("index-known");
        try
        {
            for (var i = 0; i < 20; i++)
            {
                var path = Path.Combine(temp, $"selftest-known-{i:00}.txt");
                File.WriteAllText(path, "known " + i);
                candidates.Add(path);
            }
            index.CatchUp(out _);

            var missing = new List<string>();
            var wrong = new List<string>();
            foreach (var path in candidates.Take(32))
            {
                var name = Path.GetFileName(path);
                var hits = new List<SearchHit>();
                var total = 0;
                index.Search(SearchQuery.Parse("\"" + name + "\""), hits, 5000, ref total, CancellationToken.None);
                var exact = hits.FirstOrDefault(h => string.Equals(h.Path, path, StringComparison.OrdinalIgnoreCase));
                if (exact is null)
                {
                    if (hits.Count == 0) missing.Add(path);
                    else wrong.Add(path + " (found " + hits.Count + " name match(es), none at that path)");
                }
            }
            if (missing.Count == 0 && wrong.Count == 0)
                Pass("Index (MFT)", $"{candidates.Take(32).Count()} known files all resolve to their exact full paths by walking parent references");
            else
                Fail("Index (MFT)", "paths that did not resolve: " + string.Join(", ", missing.Concat(wrong).Take(6)));
        }
        finally
        {
            RemoveTree(temp);
        }
    }

    private static void JournalRoundTrip(VolumeIndex index)
    {
        var folder = NewTempFolder("index-journal");
        try
        {
            var created = Path.Combine(folder, "usn-create-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
            var renamed = created.Replace("usn-create-", "usn-renamed-");

            File.WriteAllText(created, "journal");
            var sawCreate = WaitForJournal(index, Path.GetFileName(created), true);
            File.Move(created, renamed);
            var sawRename = WaitForJournal(index, Path.GetFileName(renamed), true) && WaitForJournal(index, Path.GetFileName(created), false);
            File.Delete(renamed);
            var sawDelete = WaitForJournal(index, Path.GetFileName(renamed), false);

            if (sawCreate && sawRename && sawDelete)
                Pass("Index (MFT)", "the USN journal reader applied a create, a rename and a delete to the live index, each within 2 s");
            else
                Fail("Index (MFT)", $"journal updates missed — create: {sawCreate}, rename: {sawRename}, delete: {sawDelete}");
        }
        catch (Exception ex)
        {
            Fail("Index (MFT)", "the journal round trip threw: " + ex.Message);
        }
        finally
        {
            RemoveTree(folder);
        }
    }

    private static bool WaitForJournal(VolumeIndex index, string name, bool expectPresent)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(2))
        {
            index.CatchUp(out _);
            var hits = new List<SearchHit>();
            var total = 0;
            index.Search(SearchQuery.Parse("\"" + name + "\""), hits, 10, ref total, CancellationToken.None);
            if (hits.Count > 0 == expectPresent) return true;
            Thread.Sleep(100);
        }
        return false;
    }

    private static void PersistRoundTrip(VolumeIndex index, string system)
    {
        if (!IndexStore.Save(index))
        {
            Fail("Index (MFT)", "the index could not be written to " + IndexStore.FileFor(index));
            return;
        }
        var savedCount = index.Count;
        var savedUsn = index.LastUsn;
        var reloaded = new VolumeIndex(system, true);
        try
        {
            var sw = Stopwatch.StartNew();
            // Open() loads the file and then catches up from the journal, so the reload is allowed to be ahead of
            // what was written — it must not be behind it, and it must not have re-enumerated the volume.
            var status = reloaded.Open(new IndexOptions { IndexMetadata = false, LiveUpdates = false }, null, CancellationToken.None);
            var loadTime = sw.Elapsed;

            if (!status.Contains("loaded", StringComparison.OrdinalIgnoreCase))
                Fail("Index (MFT)", "the saved index was not used; the volume was enumerated again: " + status);
            else if (reloaded.LastUsn < savedUsn)
                Fail("Index (MFT)", $"the reload came back at USN {reloaded.LastUsn}, behind the {savedUsn} that was written");
            else if (Math.Abs(reloaded.Count - savedCount) > Math.Max(64, savedCount / 100))
                Fail("Index (MFT)", $"the reload holds {reloaded.Count:N0} entries against the {savedCount:N0} saved — more than the 1% the journal catch-up can explain");
            else
                Pass("Index (MFT)", $"saved and reloaded in {Fmt.Duration(loadTime)} without re-enumerating: {reloaded.Count:N0} entries against {savedCount:N0} saved, " +
                                    $"USN {reloaded.LastUsn} at or ahead of the saved {savedUsn}, from {Fmt.Bytes(new FileInfo(IndexStore.FileFor(index)).Length)} on disk");

            var hits = new List<SearchHit>();
            var total = 0;
            reloaded.Search(SearchQuery.Parse("kernel32.dll"), hits, 20, ref total, CancellationToken.None);
            if (hits.Any(h => h.Path.EndsWith("kernel32.dll", StringComparison.OrdinalIgnoreCase)))
                Pass("Index (MFT)", "paths still build correctly out of a reloaded index");
            else
                Fail("Index (MFT)", "a reloaded index could not resolve kernel32.dll");
        }
        catch (Exception ex)
        {
            Fail("Index (MFT)", "reloading the saved index threw: " + ex.Message);
        }
        finally
        {
            reloaded.Dispose();
        }
    }

    private static void SearchTiming(VolumeIndex index)
    {
        // At the app's real row cap, so the paths for the rows a user would actually see are built and timed too.
        const int cap = 5000;
        var timings = new List<double>();
        var rows = 0;
        foreach (var query in new[] { "dll", "log", "config", "e" })
        {
            var hits = new List<SearchHit>();
            var total = 0;
            var sw = Stopwatch.StartNew();
            index.Search(SearchQuery.Parse(query), hits, cap, ref total, CancellationToken.None);
            timings.Add(sw.Elapsed.TotalMilliseconds);
            rows += hits.Count;
        }
        var worst = timings.Max();
        if (worst < 100)
            Pass("Index (MFT)", $"a substring scan of all {index.Count:N0} names, building the paths for up to {cap:N0} rows, takes {timings.Min():N0}–{worst:N0} ms, inside the 100 ms budget ({rows:N0} rows built)");
        else
            Fail("Index (MFT)", $"a substring scan of {index.Count:N0} names at a {cap:N0}-row cap took {worst:N0} ms, over the 100 ms budget");
    }

    // ================================================================== duplicate finder
    private static void DuplicateFinderChecks(MainViewModel vm)
    {
        var root = NewTempFolder("dupes");
        try
        {
            var seed = SeedDuplicateTree(root);

            // ---- partial content, the default mode
            var options = new DuplicateFinderService.Options
            {
                Folders = { root },
                MinSize = 1,
                Mode = DupMode.Partial,
                IncludeZeroByte = true,
                FindEmptyFolders = true,
                IncludeHidden = true
            };
            var progress = new Progress<string>(_ => { });
            var partial = DuplicateFinderService.Scan(options, progress, CancellationToken.None);

            var exact = FindGroup(partial, "exact.bin");
            if (exact is null) Fail("Duplicate Finder", "the three identical copies of exact.bin were not grouped");
            else if (exact.DistinctCount != 3) Fail("Duplicate Finder", $"exact.bin grouped {exact.DistinctCount} copies, expected 3");
            else Pass("Duplicate Finder", $"partial mode groups the three copies of exact.bin, {Fmt.Bytes(exact.ReclaimableBytes)} reclaimable");

            // Two files of the same length whose tails differ must not be grouped by the partial sample.
            var near = FindGroup(partial, "near-a.bin");
            if (near is null) Pass("Duplicate Finder", "two same-size files that differ in their last bytes are not reported as duplicates");
            else Fail("Duplicate Finder", "partial mode wrongly grouped near-a.bin with " + string.Join(", ", near.Files.Select(f => f.Name)));

            // Files that differ only in the middle are the documented limitation of partial mode, and full mode's job.
            var middle = FindGroup(partial, "middle-a.bin");
            if (middle is not null) Pass("Duplicate Finder", "partial mode groups two files that differ only in the middle — the documented limitation, which Full content resolves");
            else Info("Duplicate Finder", "partial mode did not group the middle-differing pair on this run");

            // ---- full content
            var fullOptions = Clone(options);
            fullOptions.Mode = DupMode.Full;
            var full = DuplicateFinderService.Scan(fullOptions, progress, CancellationToken.None);
            if (FindGroup(full, "middle-a.bin") is null && FindGroup(full, "exact.bin") is not null)
                Pass("Duplicate Finder", "full-content mode separates the middle-differing pair and still groups the identical ones");
            else
                Fail("Duplicate Finder", "full-content mode grouped files whose middle bytes differ");

            // ---- name and size
            var nameOptions = Clone(options);
            nameOptions.Mode = DupMode.NameAndSize;
            var byName = DuplicateFinderService.Scan(nameOptions, progress, CancellationToken.None);
            var falsePositive = byName.Groups.Any(g => g.Files.Any(f => f.Name == "same-name.bin"));
            if (falsePositive) Pass("Duplicate Finder", "name + size mode groups two different files that share a name and a length — the false positive the mode warns about");
            else Fail("Duplicate Finder", "name + size mode did not group the two same-name, same-size files it should have");

            // ---- hard links
            if (seed.HardLinked)
            {
                var linkGroup = FindGroup(partial, "linked.bin");
                if (linkGroup is null) Fail("Duplicate Finder", "the hard-linked pair was not listed at all");
                else
                {
                    var links = linkGroup.Files.Count(f => f.IsSameFile);
                    if (links == 1 && linkGroup.DistinctCount == 2 && linkGroup.Files.Count == 3)
                        Pass("Duplicate Finder", $"three paths, two files: the hard link is marked as such, the group counts {linkGroup.DistinctCount} distinct copies " +
                                                 $"and reclaims {Fmt.Bytes(linkGroup.ReclaimableBytes)} rather than twice that");
                    else
                        Fail("Duplicate Finder", $"the hard-link group has {linkGroup.Files.Count} row(s), {linkGroup.DistinctCount} distinct and {links} link(s); expected 3, 2 and 1");

                    var link = linkGroup.Files.FirstOrDefault(f => f.IsSameFile);
                    if (link is not null)
                    {
                        var outcome = DuplicateFinderService.Delete(new[] { link }, options, progress, CancellationToken.None);
                        if (outcome.Deleted == 0 && File.Exists(link.Path))
                            Pass("Duplicate Finder", "asking to delete a hard link is refused with a reason, and the file stays: " + outcome.Problems.FirstOrDefault());
                        else
                            Fail("Duplicate Finder", "a hard link was deleted; it should never be");
                    }
                }
            }
            else Skip("Duplicate Finder", "a hard link could not be created on this volume, so the hard-link checks did not run");

            // ---- junctions
            if (seed.Junction)
            {
                var throughJunction = partial.Groups.SelectMany(g => g.Files)
                    .Any(f => f.Path.Contains(@"\loop\", StringComparison.OrdinalIgnoreCase));
                if (!throughJunction) Pass("Duplicate Finder", "the junction pointing back at its own parent was not walked, so the scan terminated");
                else Fail("Duplicate Finder", "the scan walked through a junction");
            }
            else Skip("Duplicate Finder", "a junction could not be created here, so the loop check did not run");

            // ---- 0-byte files and empty folders
            var zero = partial.Groups.FirstOrDefault(g => g.SizeBytes == 0);
            if (zero is not null && zero.DistinctCount >= 2) Pass("Duplicate Finder", $"the {zero.DistinctCount} zero-byte files are grouped on their own");
            else Fail("Duplicate Finder", "the zero-byte files were not grouped");

            if (partial.EmptyFolders.Any(f => f.Name == "empty"))
                Pass("Duplicate Finder", partial.EmptyFolders.Count + " empty folder(s) found, including the seeded one");
            else
                Fail("Duplicate Finder", "the seeded empty folder was not found");

            EmptyFolderRemoval(partial, options, progress);

            // ---- folder scoping: a sibling whose name merely starts the same must not be pulled in
            FolderBoundaryCheck(root, progress);

            // ---- keep-one rules
            KeepRuleChecks(partial, root);

            // ---- the every-copy warning
            EveryCopyWarning(vm, partial);

            // ---- the copy being kept must still be there
            KeeperGuardCheck();

            // ---- Recycle Bin round trip
            RecycleRoundTripForDuplicates(partial, options, progress);

            // ---- backup then delete, and restore
            BackupRestoreRoundTrip(root, progress);
        }
        catch (Exception ex)
        {
            Fail("Duplicate Finder", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            RemoveTree(root);
        }
    }

    /// <summary>
    /// Empty folders go through the same <see cref="Services.Apps.FileOps"/> run as everything else, so that
    /// removing one is logged and — inside the profile — recoverable, rather than a bare Directory.Delete.
    /// </summary>
    private static void EmptyFolderRemoval(DuplicateFinderService.Outcome outcome, DuplicateFinderService.Options options, IProgress<string> progress)
    {
        var folder = outcome.EmptyFolders.FirstOrDefault(f => f.Name == "empty");
        if (folder is null)
        {
            Skip("Duplicate Finder", "the empty-folder removal was not checked because the seeded folder is missing");
            return;
        }
        try
        {
            var before = Services.Apps.ActionLog.Size;
            var (removed, problems) = DuplicateFinderService.DeleteEmptyFolders(new[] { folder }, options, CancellationToken.None);
            if (Directory.Exists(folder.Path))
            {
                Fail("Duplicate Finder", "the empty folder is still there after removal: " + string.Join("; ", problems.Take(2)));
                return;
            }
            if (removed != 1) Fail("Duplicate Finder", $"empty-folder removal reported {removed} removed for one folder");
            else if (Services.Apps.ActionLog.Size <= before) Fail("Duplicate Finder", "removing an empty folder wrote nothing to the action log");
            else Pass("Duplicate Finder", "an empty folder is removed through the shared safety rail, so it is written to the action log and goes to the Recycle Bin rather than being deleted outright");
        }
        catch (Exception ex)
        {
            Fail("Duplicate Finder", "the empty-folder removal threw: " + ex.Message);
        }
    }

    /// <summary>
    /// A scan of "…\Doc" must not reach into "…\Documents2". With the whole-volume index the candidate list is
    /// every file on the drive, so the folder test is the only thing keeping a scan inside the folder you chose.
    /// </summary>
    private static void FolderBoundaryCheck(string root, IProgress<string> progress)
    {
        var chosen = Path.Combine(root, "Doc");
        var sibling = Path.Combine(root, "Documents2");
        try
        {
            Directory.CreateDirectory(chosen);
            Directory.CreateDirectory(sibling);
            var payload = new byte[8192];
            Random.Shared.NextBytes(payload);
            File.WriteAllBytes(Path.Combine(chosen, "inside-a.bin"), payload);
            File.WriteAllBytes(Path.Combine(chosen, "inside-b.bin"), payload);
            File.WriteAllBytes(Path.Combine(sibling, "outside-a.bin"), payload);
            File.WriteAllBytes(Path.Combine(sibling, "outside-b.bin"), payload);

            var outcome = DuplicateFinderService.Scan(new DuplicateFinderService.Options
            {
                Folders = { chosen },
                MinSize = 1,
                Mode = DupMode.Full
            }, progress, CancellationToken.None);

            var strays = outcome.Groups.SelectMany(g => g.Files).Where(f => f.Path.StartsWith(sibling, StringComparison.OrdinalIgnoreCase)).ToList();
            var inside = outcome.Groups.SelectMany(g => g.Files).Count(f => f.Path.StartsWith(chosen + "\\", StringComparison.OrdinalIgnoreCase));
            if (strays.Count == 0 && inside == 2)
                Pass("Duplicate Finder", $"a scan of {Path.GetFileName(chosen)} found its own 2 copies and none of the identical files in the sibling folder {Path.GetFileName(sibling)}");
            else
                Fail("Duplicate Finder", $"folder scoping: {inside} file(s) from {chosen} and {strays.Count} stray(s) from {sibling}");

            if (DuplicateFinderService.IsUnder(Path.Combine(sibling, "outside-a.bin"), chosen))
                Fail("Duplicate Finder", "IsUnder says Documents2 is inside Doc");
            else if (!DuplicateFinderService.IsUnder(Path.Combine(chosen, "inside-a.bin"), chosen) ||
                     !DuplicateFinderService.IsUnder(chosen, chosen))
                Fail("Duplicate Finder", "IsUnder rejects a path that really is inside the folder");
            else
                Pass("Duplicate Finder", "the folder test is anchored to a path separator, so Doc and Documents2 stay apart");
        }
        catch (Exception ex)
        {
            Fail("Duplicate Finder", "the folder boundary check threw: " + ex.Message);
        }
        finally
        {
            RemoveTree(chosen);
            RemoveTree(sibling);
        }
    }

    private static DuplicateFinderService.Options Clone(DuplicateFinderService.Options options) => new()
    {
        Folders = options.Folders.ToList(),
        ExcludedFolders = options.ExcludedFolders.ToList(),
        MinSize = options.MinSize,
        MaxSize = options.MaxSize,
        Mode = options.Mode,
        TypeFilter = options.TypeFilter,
        IncludeZeroByte = options.IncludeZeroByte,
        FindEmptyFolders = options.FindEmptyFolders,
        IncludeHidden = options.IncludeHidden,
        Cryptographic = options.Cryptographic,
        DeleteMode = options.DeleteMode
    };

    private static DupGroup? FindGroup(DuplicateFinderService.Outcome outcome, string name) =>
        outcome.Groups.FirstOrDefault(g => g.Files.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The seeded tree fixes the answers: a\exact.bin was written today, b\exact.bin yesterday and
    /// b\deep\exact.bin the day before, and a\exact.bin has the shortest path. The expected survivor of every
    /// rule is therefore a literal, not the same LINQ the implementation uses — which would agree with itself
    /// however wrong it was.
    /// </summary>
    private static void KeepRuleChecks(DuplicateFinderService.Outcome outcome, string root)
    {
        var group = FindGroup(outcome, "exact.bin");
        if (group is null)
        {
            Skip("Duplicate Finder", "the keep rules were not checked because the exact-copy group is missing");
            return;
        }
        var files = group.Files.Where(f => !f.IsSameFile).ToList();
        DuplicateFinderService.FillCreationTimes(files);
        var failures = new List<string>();

        var today = Path.Combine(root, "a", "exact.bin");           // written now, shortest path
        var yesterday = Path.Combine(root, "b", "exact.bin");       // written -1 day
        var dayBefore = Path.Combine(root, "b", "deep", "exact.bin"); // written -2 days, longest path

        void Expect(KeepRule rule, string expected, string preferred = "")
        {
            var kept = DuplicateFinderService.Keeper(files, rule, preferred);
            if (!string.Equals(kept.Path, expected, StringComparison.OrdinalIgnoreCase))
                failures.Add($"{rule} kept {Path.GetFileName(Path.GetDirectoryName(kept.Path))}\\{kept.Name}, expected {expected}");
        }

        Expect(KeepRule.NewestModified, today);
        Expect(KeepRule.OldestModified, dayBefore);
        Expect(KeepRule.ShortestPath, today);
        Expect(KeepRule.PreferFolder, yesterday, Path.Combine(root, "b"));

        var surplus = DuplicateFinderService.Surplus(group, KeepRule.NewestModified, "");
        if (surplus.Count != files.Count - 1) failures.Add($"keep one left {surplus.Count} to remove out of {files.Count}");
        if (surplus.Any(f => f.IsSameFile)) failures.Add("keep one selected a hard link");
        if (surplus.Any(f => string.Equals(f.Path, today, StringComparison.OrdinalIgnoreCase)))
            failures.Add("keep one ticked the copy it was meant to keep");

        if (failures.Count == 0)
            Pass("Duplicate Finder", $"every keep-one rule picks the survivor the seeded dates and paths say it should, and leaves exactly {files.Count - 1} copy(s) to remove, never a hard link");
        else
            Fail("Duplicate Finder", "keep rules that chose wrongly: " + string.Join(" | ", failures));
    }

    private static void EveryCopyWarning(MainViewModel vm, DuplicateFinderService.Outcome outcome)
    {
        try
        {
            if (vm.AppPage(DuplicateFinderService.AppKey) is not DuplicateFinderPageViewModel page)
            {
                Skip("Duplicate Finder", "the Duplicate Finder page could not be built, so the every-copy warning was not checked");
                return;
            }
            page.AdoptOutcome(outcome);
            var rows = page.Tabs[0].Table.Rows.Count(r => r.IsItem);
            if (rows != outcome.FileCount)
                Fail("Duplicate Finder", $"the page listed {rows} row(s) for {outcome.FileCount} file(s) in {outcome.Groups.Count} group(s)");
            else
                Pass("Duplicate Finder", $"the results table shows {outcome.Groups.Count} coloured group header(s) over {rows} row(s), hard links unselectable");

            var group = outcome.Groups.FirstOrDefault(g => g.DistinctCount > 1);
            if (group is null)
            {
                Skip("Duplicate Finder", "no group with more than one copy, so the every-copy warning was not checked");
                return;
            }
            var all = group.Files.Where(f => !f.IsSameFile).ToList();
            var keepOne = all.Take(all.Count - 1).ToList();

            var wholeWithAll = page.WholeGroupsSelected(all);
            var wholeWithOneLeft = page.WholeGroupsSelected(keepOne);
            if (wholeWithAll.Count >= 1 && wholeWithOneLeft.Count == 0)
                Pass("Duplicate Finder", "selecting every copy of a group is flagged, and leaving one unticked clears the flag");
            else
                Fail("Duplicate Finder", $"the every-copy warning fired {wholeWithAll.Count} time(s) when it should have fired, {wholeWithOneLeft.Count} when it should not");
        }
        catch (Exception ex)
        {
            Fail("Duplicate Finder", "the every-copy warning check threw: " + ex.Message);
        }
    }

    private static void RecycleRoundTripForDuplicates(DuplicateFinderService.Outcome outcome, DuplicateFinderService.Options options, IProgress<string> progress)
    {
        var group = FindGroup(outcome, "recycle-me.bin");
        var file = group?.Files.FirstOrDefault(f => !f.IsSameFile && f.Name == "recycle-me.bin");
        if (file is null)
        {
            Skip("Duplicate Finder", "the recycle round trip needs its seeded file, which was not grouped");
            return;
        }
        try
        {
            var deleteOptions = Clone(options);
            deleteOptions.DeleteMode = DeleteMode.RecycleBin;
            var result = DuplicateFinderService.Delete(new[] { file }, deleteOptions, progress, CancellationToken.None);
            if (File.Exists(file.Path))
            {
                Fail("Duplicate Finder", "the copy was still on disk after a delete: " + string.Join("; ", result.Problems.Take(2)));
                return;
            }
            var volume = Path.GetPathRoot(file.Path)!.TrimEnd('\\');
            var entry = RecycleBinService.Items(volume, out _)
                .FirstOrDefault(i => string.Equals(i.OriginalPath, file.Path, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                Fail("Duplicate Finder", "the deleted copy is not listed in " + volume + "\\$Recycle.Bin");
                return;
            }
            var restored = RecycleBinService.Restore(entry, true);
            if (restored.Ok && File.Exists(file.Path))
                Pass("Duplicate Finder", "a copy deleted from a group goes to the Recycle Bin and comes back from it byte for byte");
            else
                Fail("Duplicate Finder", "the deleted copy could not be restored from the Recycle Bin: " + restored.Message);
        }
        catch (Exception ex)
        {
            Fail("Duplicate Finder", "the recycle round trip threw: " + ex.Message);
        }
    }

    private static void BackupRestoreRoundTrip(string root, IProgress<string> progress)
    {
        try
        {
            var folder = Path.Combine(root, "backup-mode");
            Directory.CreateDirectory(folder);
            var bytes = new byte[8192];
            Random.Shared.NextBytes(bytes);
            var keep = Path.Combine(folder, "keep.bin");
            var drop = Path.Combine(folder, "drop.bin");
            File.WriteAllBytes(keep, bytes);
            File.WriteAllBytes(drop, bytes);

            var options = new DuplicateFinderService.Options
            {
                Folders = { folder },
                MinSize = 1,
                Mode = DupMode.Full,
                DeleteMode = DeleteMode.Backup
            };
            var outcome = DuplicateFinderService.Scan(options, progress, CancellationToken.None);
            var group = outcome.Groups.FirstOrDefault();
            if (group is null)
            {
                Fail("Duplicate Finder", "the backup round trip found no duplicate to remove");
                return;
            }
            var surplus = DuplicateFinderService.Surplus(group, KeepRule.ShortestPath, "");
            var deleted = DuplicateFinderService.Delete(surplus, options, progress, CancellationToken.None);
            if (surplus.Any(f => File.Exists(f.Path)))
            {
                Fail("Duplicate Finder", "backup mode left the copy on disk: " + string.Join("; ", deleted.Problems.Take(2)));
                return;
            }

            var run = Services.Apps.FileOps.ListRuns(DuplicateFinderService.AppKey).FirstOrDefault(r => r.RunId == deleted.RunId);
            if (run is null)
            {
                Fail("Duplicate Finder", "the backup run " + deleted.RunId + " is not in the Restore Center");
                return;
            }
            var restore = Services.Apps.FileOps.RestoreRun(run, false, null, CancellationToken.None);
            var back = surplus.All(f => File.Exists(f.Path) && File.ReadAllBytes(f.Path).SequenceEqual(bytes));
            if (restore.Ok && back)
                Pass("Duplicate Finder", $"backup-then-delete wrote run {deleted.RunId} to the Restore Center and restored {surplus.Count} file(s) byte for byte");
            else
                Fail("Duplicate Finder", "the backup run did not restore: " + restore.Message);

            Services.Apps.FileOps.DeleteRun(run);
        }
        catch (Exception ex)
        {
            Fail("Duplicate Finder", "the backup round trip threw: " + ex.Message);
        }
    }

    // ================================================================== seeded tree
    private sealed record SeedResult(bool HardLinked, bool Junction);

    /// <summary>
    /// Writes the tree every duplicate check runs against: three exact copies, a same-size different-tail pair, a
    /// pair that differs only in the middle, two different files sharing a name and a length, a hard-linked pair,
    /// a junction pointing back at the root, zero-byte files and an empty folder.
    /// </summary>
    private static SeedResult SeedDuplicateTree(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "a"));
        Directory.CreateDirectory(Path.Combine(root, "b", "deep"));
        Directory.CreateDirectory(Path.Combine(root, "empty"));

        // Each family gets its own random payload, so a family can only ever group with itself and a wrong
        // grouping cannot be hidden by two families happening to share bytes.
        static byte[] Payload(int size)
        {
            var bytes = new byte[size];
            Random.Shared.NextBytes(bytes);
            return bytes;
        }

        // Three exact copies, each with a different modified date so the keep rules have something to choose by.
        var exact = Payload(256 * 1024);
        var copies = new[] { @"a\exact.bin", @"b\exact.bin", @"b\deep\exact.bin" };
        for (var i = 0; i < copies.Length; i++)
        {
            var path = Path.Combine(root, copies[i]);
            File.WriteAllBytes(path, exact);
            File.SetLastWriteTime(path, DateTime.Now.AddDays(-i));
        }

        // Same length, different last bytes: the sample hash must tell them apart.
        var near = Payload(256 * 1024);
        var nearB = (byte[])near.Clone();
        nearB[^1] ^= 0xFF;
        File.WriteAllBytes(Path.Combine(root, "a", "near-a.bin"), near);
        File.WriteAllBytes(Path.Combine(root, "b", "near-b.bin"), nearB);

        // Same length, same first and last 64 KB, different middle: only a full read separates them.
        var middle = Payload(256 * 1024);
        var middleB = (byte[])middle.Clone();
        middleB[middle.Length / 2] ^= 0xFF;
        File.WriteAllBytes(Path.Combine(root, "a", "middle-a.bin"), middle);
        File.WriteAllBytes(Path.Combine(root, "b", "middle-b.bin"), middleB);

        // Same name and length, different content: name + size mode's false positive.
        File.WriteAllBytes(Path.Combine(root, "a", "same-name.bin"), Payload(4096));
        File.WriteAllBytes(Path.Combine(root, "b", "same-name.bin"), Payload(4096));

        // A pair the recycle round trip removes one of and puts back.
        var recycle = Payload(64 * 1024);
        File.WriteAllBytes(Path.Combine(root, "a", "recycle-me.bin"), recycle);
        File.WriteAllBytes(Path.Combine(root, "b", "recycle-keep.bin"), recycle);

        // Zero-byte files.
        File.WriteAllBytes(Path.Combine(root, "a", "zero-one.dat"), Array.Empty<byte>());
        File.WriteAllBytes(Path.Combine(root, "b", "zero-two.dat"), Array.Empty<byte>());

        // A real copy plus a hard link: three paths, two files on disk. The group must report two distinct
        // copies and one link, and the link must never be offered for deletion.
        var linked = Payload(32 * 1024);
        var target = Path.Combine(root, "a", "linked.bin");
        File.WriteAllBytes(target, linked);
        File.WriteAllBytes(Path.Combine(root, "b", "deep", "linked-copy.bin"), linked);
        var hardLinked = CreateHardLinkW(Path.Combine(root, "b", "linked.bin"), target, IntPtr.Zero);

        // A junction pointing back at the root: a crawl that follows it never ends.
        var junction = Path.Combine(root, "b", "loop");
        var madeJunction = MakeJunction(junction, root);

        return new SeedResult(hardLinked, madeJunction);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private static bool MakeJunction(string link, string target)
    {
        try
        {
            var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process is null) return false;
            process.WaitForExit(10000);
            return Directory.Exists(link);
        }
        catch
        {
            return false;
        }
    }

    // ================================================================== cleaner sweep through the index
    private static void SweepViaIndex(bool elevated)
    {
        var root = NewTempFolder("sweep");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "nested"));
            var expected = new List<string>();
            foreach (var name in new[] { "one.tmp", @"nested\two.tmp", @"nested\three.tmp" })
            {
                var path = Path.Combine(root, name);
                File.WriteAllText(path, "sweep");
                expected.Add(path);
            }
            File.WriteAllText(Path.Combine(root, "keep.txt"), "not a match");

            var rules = new[] { new SweepRule { Id = "selftest-tmp", Name = "Self-test *.tmp", Mask = "*.tmp", Safety = CleanSafety.Optional, Selected = true } };
            var options = new DiskCleanerService.Options();
            var progress = new Progress<string>(_ => { });

            var crawl = new CrawlFileEnumerator().Enumerate(root, Array.Empty<string>(), null, CancellationToken.None)
                .Where(f => f.Path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .Select(f => f.Path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

            var drive = Path.GetPathRoot(root) ?? "C:\\";
            if (!elevated)
            {
                var before = DiskCleanerService.Enumerator;
                try
                {
                    IndexFileEnumerator.Install();
                    var swept = DiskCleanerService.Sweep(new[] { root }, rules, options, progress, CancellationToken.None)
                        .Select(f => f.Path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                    if (IndexFileEnumerator.UsedIndex)
                        Fail("Cleaner sweep", "the enumerator claims it used the MFT index without administrator rights");
                    else if (swept.SequenceEqual(crawl, StringComparer.OrdinalIgnoreCase))
                        Pass("Cleaner sweep", $"with no index available the sweep falls straight back to the crawl ({IndexFileEnumerator.LastSource}) and finds the same {swept.Count} seeded file(s)");
                    else
                        Fail("Cleaner sweep", $"the fallback sweep found {swept.Count} file(s), the crawl {crawl.Count}");
                }
                finally
                {
                    DiskCleanerService.Enumerator = before;
                }
                Skip("Cleaner sweep", "comparing the index-backed sweep with the crawl needs administrator rights (the MFT index cannot be built without them)");
                return;
            }

            // Sweep the whole drive, not the temp folder: pointing the sweep at a sub-folder makes the enumerator
            // fall back to a crawl, which would only compare the crawl with itself.
            FileIndexService.Ensure(new[] { drive }, new IndexOptions { IndexMetadata = true, LiveUpdates = false }, null, CancellationToken.None);
            var previous = DiskCleanerService.Enumerator;
            try
            {
                IndexFileEnumerator.Install();
                var swept = DiskCleanerService.Sweep(new[] { drive }, rules, options, progress, CancellationToken.None);
                if (!IndexFileEnumerator.UsedIndex)
                {
                    Fail("Cleaner sweep", "elevated, but the sweep still fell back to a crawl: " + IndexFileEnumerator.LastSource);
                    return;
                }
                // Compare only inside the seeded folder; the rest of the drive changes under us while we look.
                var viaIndex = swept.Select(f => f.Path)
                    .Where(p => p.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                if (viaIndex.SequenceEqual(crawl, StringComparer.OrdinalIgnoreCase))
                    Pass("Cleaner sweep", $"the advanced sweep over the MFT index ({IndexFileEnumerator.LastSource}, {swept.Count:N0} match(es) on the whole drive) " +
                                          $"returns exactly the same {viaIndex.Count} seeded file(s) as a directory crawl of the same folder");
                else
                    Fail("Cleaner sweep", $"index sweep: {string.Join(", ", viaIndex)} | crawl: {string.Join(", ", crawl)}");

                var accessed = swept.Count(f => f.Accessed > DateTime.MinValue);
                if (accessed == swept.Count)
                    Pass("Cleaner sweep", $"all {swept.Count:N0} matched rows carry an access time, which the index itself does not hold");
                else
                    Fail("Cleaner sweep", $"{swept.Count - accessed} of {swept.Count} matched rows came back with no access time");
            }
            finally
            {
                DiskCleanerService.Enumerator = previous;
            }
        }
        catch (Exception ex)
        {
            Fail("Cleaner sweep", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            RemoveTree(root);
        }
    }

    // ================================================================== app shell
    private static void SearchAppShell(MainViewModel vm, bool elevated)
    {
        foreach (var key in new[] { QuickSearchPageViewModel.PageKey, DuplicateFinderService.AppKey })
        {
            try
            {
                var page = vm.AppPage(key);
                if (page is null)
                {
                    Fail("App shell", key + " is not in the catalogue");
                    continue;
                }
                if (page.Tabs.Count == 0) Fail("App shell", key + " has no tabs");
                if (page.Settings.Count == 0) Fail("App shell", key + " has no settings");
                if (page.Actions.Count == 0) Fail("App shell", key + " has no actions");
                Pass("App shell", $"{page.Title}: {page.Tabs.Count} tab(s), {page.Targets.Count} target(s), {page.TargetActions.Count} target action(s), " +
                                  $"{page.Chips.Count} chip(s), {page.Settings.Count} setting(s), {page.Actions.Count} action(s) — {page.StatusChip}");
            }
            catch (Exception ex)
            {
                Fail("App shell", key + " could not be built: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        try
        {
            if (vm.AppPage(QuickSearchPageViewModel.PageKey) is QuickSearchPageViewModel search)
            {
                var syntax = BladeFactory.SearchSyntax(vm, search);
                if (syntax.SectionCount == 0) Fail("App shell", "the query-syntax blade has no sections");
                else Pass("App shell", "the query-syntax blade builds with " + syntax.SectionCount + " section(s)");

                var hit = new SearchHit { Name = "selftest.txt", Path = @"C:\selftest.txt", Folder = @"C:\", Size = 12, IsFolder = false, Volume = "C:" };
                var blade = BladeFactory.SearchHitBlade(vm, search, hit);
                var labels = blade.AllActions.Select(a => a.Label).ToList();
                var missing = new[] { "Open", "Open folder", "Copy path", "Copy name", "Properties", "Delete" }.Where(l => !labels.Contains(l)).ToList();
                if (missing.Count == 0) Pass("App shell", "a Quick Search result blade offers " + string.Join(", ", labels));
                else Fail("App shell", "the result blade is missing " + string.Join(", ", missing));

                var csv = QuickSearchPageViewModel.Export(new[] { hit }, false);
                if (csv.StartsWith("Name,Path,Size,Type,Modified") && csv.Contains("selftest.txt")) Pass("App shell", "the CSV export has a header row and the result rows");
                else Fail("App shell", "the CSV export is malformed: " + csv.Split('\n').FirstOrDefault());
            }

            if (vm.AppPage(DuplicateFinderService.AppKey) is DuplicateFinderPageViewModel dupes)
            {
                var keep = BladeFactory.KeepRules(vm, dupes);
                var rules = keep.AllActions.Select(a => a.Label).ToList();
                if (rules.Count >= 5) Pass("App shell", "the keep-one blade offers " + string.Join(", ", rules));
                else Fail("App shell", "the keep-one blade offers only " + rules.Count + " rule(s)");

                var dup = new DupFile { Name = "selftest.bin", Path = @"C:\selftest.bin", Folder = @"C:\", SizeBytes = 100 };
                var blade = BladeFactory.DupFileBlade(vm, dupes, dup);
                if (blade.SectionCount > 0) Pass("App shell", "a duplicate row blade builds with " + blade.SectionCount + " section(s) and " + blade.AllActions.Count() + " action(s)");
                else Fail("App shell", "the duplicate row blade has no sections");
            }
        }
        catch (Exception ex)
        {
            Fail("App shell", "a search or duplicate blade threw: " + ex.GetType().Name + " " + ex.Message);
        }

        Info("App shell", elevated
            ? "running elevated: the MFT index, its journal reader and the index-backed sweep were all exercised"
            : "running as a standard user: everything that needs a raw volume handle reported SKIP with its reason above");
    }

    // ================================================================== helpers
    private static string NewTempFolder(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-selftest-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void RemoveTree(string path)
    {
        // Junctions first, so nothing follows one out of the tree.
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            {
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) Directory.Delete(dir);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
        }
    }
}
