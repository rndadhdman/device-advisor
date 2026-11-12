using System.Buffers.Binary;
using System.IO;
using System.Text;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Collectors;
using DeviceAdvisor.Services.Crashes;
using DeviceAdvisor.ViewModels;
using DeviceAdvisor.ViewModels.Apps;

namespace DeviceAdvisor.Services;

/// <summary>
/// Crash analysis: synthetic kernel dumps (64- and 32-bit, header plus a triage section with a driver list, string pool
/// and stack) built here and parsed back; truncated, corrupt and random files rejected without an exception; the
/// probable-cause rules (named, address match, kernel-only, stack); the bugcheck table; the fallbacks (event 1001,
/// Kernel-Power 41, WER folder names and Report.wer) and how they merge; the card, the blade and the Driver Finder link;
/// then the live scan, which reads real dumps only when elevated.
/// </summary>
public static partial class SelfTest
{
    private static void CrashTests(MainViewModel vm, SystemProfile profile, bool elevated)
    {
        DfGuarded("Crashes · dump parser", CrashParserRoundTrip);
        DfGuarded("Crashes · damaged dumps", CrashParserDamaged);
        DfGuarded("Crashes · dump folder", CrashDumpFolder);
        DfGuarded("Crashes · probable cause", CrashCauseRules);
        DfGuarded("Crashes · bugcheck table", CrashTable);
        DfGuarded("Crashes · fallbacks", CrashFallbacks);
        DfGuarded("Crashes · Kernel-Power 41", CrashKernelPowerZero);
        DfGuarded("Crashes · severity", CrashSeverityRules);
        DfGuarded("Crashes · one finding", CrashOneFinding);
        DfGuarded("Crashes · card and blade", () => CrashCardAndBlade(vm));
        DfGuarded("Crashes · driver files", CrashDriverFiles);
        DfGuarded("Crashes · live", () => CrashLive(profile, elevated));
    }

    // ---- synthetic dumps ------------------------------------------------------------------------------------------
    private sealed record SynthDriver(string Name, ulong Base, uint Size, uint TimeDateStamp);

    private sealed record SynthDump(byte[] Bytes, int TriageOffset, int ListOffset, int PoolOffset, int StackOffset);

    /// <summary>A kernel small dump laid out as the parser expects: header, TRIAGE_DUMP, driver list, string pool, stack.</summary>
    private static SynthDump BuildDump(bool is64, uint code, ulong[] p, SynthDriver[] drivers, ulong[]? stack = null, int brokenIndex = -1,
        ulong contextIp = 0, ulong exceptionAddress = 0, DateTime? timeUtc = null)
    {
        var hs = is64 ? CrashDumpParser.Header64Size : CrashDumpParser.Header32Size;
        var entry = is64 ? CrashDumpParser.Driver64Size : CrashDumpParser.Driver32Size;
        var listOff = hs + 0x100;
        var poolOff = listOff + drivers.Length * entry;
        var pool = new MemoryStream();
        var nameOffsets = new int[drivers.Length];
        for (var i = 0; i < drivers.Length; i++)
        {
            nameOffsets[i] = poolOff + (int)pool.Length;
            var text = Encoding.Unicode.GetBytes(drivers[i].Name + "\0");
            pool.Write(BitConverter.GetBytes((uint)drivers[i].Name.Length));
            pool.Write(text);
            while (pool.Length % 8 != 0) pool.WriteByte(0);
        }
        var stackOff = poolOff + (int)pool.Length + 16;
        var ptr = is64 ? 8 : 4;
        var stackBytes = (stack?.Length ?? 0) * ptr;
        var b = new byte[stackOff + stackBytes + 16];
        Encoding.ASCII.GetBytes(is64 ? "PAGEDU64" : "PAGEDUMP").CopyTo(b, 0);
        W32(b, 0x08, 0xF);
        W32(b, 0x0C, 26100);
        var ft = (ulong)(timeUtc ?? new DateTime(2026, 11, 10, 14, 5, 0, DateTimeKind.Utc)).ToFileTimeUtc();
        if (is64)
        {
            W32(b, 0x30, 0x8664);
            W32(b, 0x38, code);
            for (var i = 0; i < 4; i++) W64(b, 0x40 + 8 * i, p[i]);
            W32(b, 0xF98, 4);
            W64(b, 0xFA8, ft);
            W64(b, 0x348 + 0xF8, contextIp);
            W64(b, 0xF00 + 0x10, exceptionAddress);
        }
        else
        {
            W32(b, 0x20, 0x14C);
            W32(b, 0x28, code);
            for (var i = 0; i < 4; i++) W32(b, 0x2C + 4 * i, (uint)p[i]);
            W32(b, 0xF88, 4);
            W64(b, 0xFC0, ft);
            W32(b, 0x320 + 0xB8, (uint)contextIp);
            W32(b, 0x7D0 + 0x0C, (uint)exceptionAddress);
        }
        var t = hs;
        W32(b, t + 0x04, (uint)b.Length);
        W32(b, t + 0x0C, is64 ? 0x348u : 0x320u);
        W32(b, t + 0x10, is64 ? 0xF00u : 0x7D0u);
        W32(b, t + 0x28, stack is null ? 0u : (uint)stackOff);
        W32(b, t + 0x2C, (uint)stackBytes);
        W32(b, t + 0x30, (uint)listOff);
        W32(b, t + 0x34, (uint)drivers.Length);
        W32(b, t + 0x38, (uint)poolOff);
        W32(b, t + 0x3C, (uint)pool.Length);
        W32(b, t + 0x40, brokenIndex >= 0 ? (uint)(listOff + brokenIndex * entry) : 0u);
        for (var i = 0; i < drivers.Length; i++)
        {
            var e = listOff + i * entry;
            W32(b, e, (uint)nameOffsets[i]);
            if (is64)
            {
                W64(b, e + 0x38, drivers[i].Base);
                W32(b, e + 0x48, drivers[i].Size);
                W32(b, e + 0x88, drivers[i].TimeDateStamp);
            }
            else
            {
                W32(b, e + 0x1C, (uint)drivers[i].Base);
                W32(b, e + 0x24, drivers[i].Size);
                W32(b, e + 0x48, drivers[i].TimeDateStamp);
            }
        }
        pool.ToArray().CopyTo(b, poolOff);
        for (var i = 0; i < (stack?.Length ?? 0); i++)
            if (is64) W64(b, stackOff + i * 8, stack![i]);
            else W32(b, stackOff + i * 4, (uint)stack![i]);
        return new SynthDump(b, t, listOff, poolOff, stackOff);
    }

    private static void W32(byte[] b, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
    private static void W64(byte[] b, int at, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(at), v);

    private static readonly SynthDriver[] Drivers64 =
    {
        new("ntoskrnl.exe", 0xFFFFF80612000000, 0x1047000, 0x6F1A2B3C),
        new("hal.dll", 0xFFFFF80611E00000, 0x6000, 0x5A1B2C3D),
        new("nvlddmkm.sys", 0xFFFFF80634A00000, 0x2E6C000, 0x672F1E00),
        new("Netwtw10.sys", 0xFFFFF8063A100000, 0x5C2000, 0x64A0B0C0)
    };

    private static DumpInfo? ParseBytes(byte[] bytes, out string? error) => CrashDumpParser.Parse(new MemoryStream(bytes, writable: false), false, out error);

    private static void CrashParserRoundTrip()
    {
        const string area = "Crashes · dump parser";
        var p = new ulong[] { 0xFFFFC00012345678, 2, 0, Drivers64[2].Base + 0x1A2B3C };
        var time = new DateTime(2026, 11, 9, 21, 14, 33, DateTimeKind.Utc);
        var d = BuildDump(true, 0xD1, p, Drivers64, timeUtc: time);
        var info = ParseBytes(d.Bytes, out var error);
        if (info is null) { Fail(area, "the synthetic 64-bit dump did not parse: " + error); return; }
        DfCheck(area, info.Is64Bit && info.BugCheckCode == 0xD1 && info.Parameters.SequenceEqual(p) && info.DumpType == 4 && info.MachineType == 0x8664,
            $"64-bit header: code 0x{info.BugCheckCode:X}, parameters {string.Join(", ", info.Parameters.Select(x => "0x" + x.ToString("X")))}, dump type {info.DumpType}, machine {info.MachineText}");
        DfCheck(area, info.CrashTimeUtc == time, "crash time read from SystemTime: " + info.CrashTimeUtc?.ToString("u"));
        var listOk = info.Modules.Count == Drivers64.Length && info.Modules.Zip(Drivers64).All(z => z.First.Name == z.Second.Name && z.First.Base == z.Second.Base && z.First.Size == z.Second.Size && z.First.TimeDateStamp == z.Second.TimeDateStamp);
        DfCheck(area, info.HasTriage && listOk, $"triage driver list: {info.Modules.Count} driver(s) with names from the string pool, bases, sizes and link times ({string.Join(", ", info.Modules.Select(m => m.Name))})");
        var cause = CrashAnalysis.Analyze(info.BugCheckCode, info.Parameters, info);
        DfCheck(area, cause.Module == "nvlddmkm.sys" && cause.Confidence == CauseConfidence.AddressMatch, $"0xD1 parameter 4 inside nvlddmkm.sys → {cause.Module} ({cause.Confidence}): {cause.Reason}");

        // 32-bit: PAGEDUMP header, 32-bit parameters, smaller driver entries.
        var d32Drivers = new[] { new SynthDriver("ntoskrnl.exe", 0x82000000, 0x400000, 1), new SynthDriver("bar.sys", 0x8C100000, 0x20000, 2) };
        var p32 = new ulong[] { 0xC0000005, 0x8C10ABCD, 0x9ABC0000, 0x9ABC0100 };
        var d32 = BuildDump(false, 0x7E, p32, d32Drivers);
        var info32 = ParseBytes(d32.Bytes, out error);
        if (info32 is null) { Fail(area, "the synthetic 32-bit dump did not parse: " + error); return; }
        var cause32 = CrashAnalysis.Analyze(info32.BugCheckCode, info32.Parameters, info32);
        DfCheck(area, !info32.Is64Bit && info32.BugCheckCode == 0x7E && info32.Parameters.SequenceEqual(p32) && info32.Modules.Count == 2 && info32.Modules[1].Name == "bar.sys"
                      && cause32.Module == "bar.sys" && cause32.Confidence == CauseConfidence.AddressMatch,
            $"32-bit dump: code 0x{info32.BugCheckCode:X}, {info32.Modules.Count} drivers, parameter 2 → {cause32.Module} ({cause32.Confidence})");

        // MEMORY.DMP is read for its header only.
        var head = CrashDumpParser.Parse(new MemoryStream(d.Bytes), headerOnly: true, out _);
        DfCheck(area, head is { BugCheckCode: 0xD1, Modules.Count: 0, HasTriage: false }, "header-only read (MEMORY.DMP) gives the code and touches nothing after the header");
    }

    private static void CrashParserDamaged()
    {
        const string area = "Crashes · damaged dumps";
        var p = new ulong[] { 1, 2, 3, Drivers64[3].Base + 0x10 };
        var good = BuildDump(true, 0x0A, p, Drivers64, stack: new ulong[] { 1, 2, Drivers64[3].Base + 0x40 });
        var bytes = good.Bytes;

        // Every cut: below the header → rejected; inside the triage data → the code survives and the triage error says why.
        var cuts = new[] { 0, 3, 7, 8, 100, 0xFFF, 0x1FFF, 0x2000, 0x2010, 0x2047, good.ListOffset + 5, good.ListOffset + CrashDumpParser.Driver64Size * 2 + 1, good.PoolOffset + 3, bytes.Length - 9, bytes.Length - 1 };
        var wrong = new List<string>();
        foreach (var cut in cuts)
        {
            try
            {
                var info = ParseBytes(bytes[..cut], out var error);
                if (cut < CrashDumpParser.Header64Size)
                {
                    if (info is not null || string.IsNullOrEmpty(error)) wrong.Add($"{cut} bytes: accepted");
                }
                else if (info is null || info.BugCheckCode != 0x0A) wrong.Add($"{cut} bytes: header lost ({error})");
                else if (cut < good.PoolOffset && info.HasTriage && info.Modules.Count == Drivers64.Length) wrong.Add($"{cut} bytes: driver list read past the end");
            }
            catch (Exception ex)
            {
                wrong.Add($"{cut} bytes: {ex.GetType().Name}");
            }
        }
        DfCheck(area, wrong.Count == 0, wrong.Count == 0 ? $"{cuts.Length} truncations: below 0x2000 bytes rejected with a reason, above it the bugcheck code kept and the cut-off triage data reported, never an exception" : string.Join("; ", wrong));

        // Corrupt fields.
        var checks = new List<(string What, byte[] Data, Func<DumpInfo?, string?, bool> Ok)>();
        var hugeCount = (byte[])bytes.Clone();
        W32(hugeCount, good.TriageOffset + 0x34, 0xFFFFFFFF);
        checks.Add(("driver count 0xFFFFFFFF", hugeCount, (i, _) => i is { BugCheckCode: 0x0A, Modules.Count: 0, TriageError: not null }));
        var farList = (byte[])bytes.Clone();
        W32(farList, good.TriageOffset + 0x30, 0x7FFFFFF0);
        checks.Add(("driver list beyond the end", farList, (i, _) => i is { Modules.Count: 0, TriageError: not null }));
        var badName = (byte[])bytes.Clone();
        W32(badName, good.ListOffset, 0xFFFFFF00);
        checks.Add(("name offset outside the file", badName, (i, _) => i is { Modules.Count: 4 } && i.Modules[0].Name.StartsWith("(unnamed")));
        var longName = (byte[])bytes.Clone();
        W32(longName, good.PoolOffset, 0x7FFFFFFF);
        checks.Add(("name length 0x7FFFFFFF", longName, (i, _) => i is { Modules.Count: 4 }));
        var bigStack = (byte[])bytes.Clone();
        W32(bigStack, good.TriageOffset + 0x2C, 0xFFFFFFF0);
        checks.Add(("stack size 0xFFFFFFF0", bigStack, (i, _) => i is { Modules.Count: 4 } && i.Stack.Count == 0));
        var mdmp = new byte[64];
        Encoding.ASCII.GetBytes("MDMP").CopyTo(mdmp, 0);
        checks.Add(("a user-mode MDMP file", mdmp, (i, e) => i is null && e!.Contains("user-mode")));
        var noise = new byte[0x3000];
        new Random(7).NextBytes(noise);
        checks.Add(("random bytes", noise, (i, e) => i is null && e is not null));
        var notTriage = (byte[])bytes.Clone();
        W32(notTriage, 0xF98, 1);
        checks.Add(("a complete dump (type 1)", notTriage, (i, _) => i is { DumpType: 1, Modules.Count: 0, HasTriage: false }));
        foreach (var (what, data, ok) in checks)
        {
            try
            {
                var info = ParseBytes(data, out var error);
                DfCheck(area, ok(info, error), $"{what}: {(info is null ? "rejected — " + error : $"code 0x{info.BugCheckCode:X}, {info.Modules.Count} driver(s), triage: {info.TriageError ?? "read"}")}");
            }
            catch (Exception ex)
            {
                Fail(area, $"{what}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // Random damage anywhere in the file: never an exception.
        var rng = new Random(20261111);
        var thrown = 0;
        for (var i = 0; i < 400; i++)
        {
            var copy = (byte[])bytes.Clone();
            for (var k = 0; k < 8; k++) copy[rng.Next(copy.Length)] = (byte)rng.Next(256);
            // Aim some of the damage at the triage header, where the offsets are.
            W32(copy, good.TriageOffset + 4 * rng.Next(0x12), (uint)rng.Next());
            try { _ = CrashDumpParser.Parse(new MemoryStream(copy), false, out _); }
            catch { thrown++; }
        }
        DfCheck(area, thrown == 0, $"400 randomly damaged copies parsed without an exception ({thrown} threw)");
    }

    /// <summary>The folder reader end to end on files in a temp folder: a good dump, a damaged one, then cause and driver.</summary>
    private static void CrashDumpFolder()
    {
        const string area = "Crashes · dump folder";
        var folder = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-SelfTest-Crash-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            var p = new ulong[] { 0xFFFFC00012345678, 2, 0, Drivers64[2].Base + 0x400 };
            File.WriteAllBytes(Path.Combine(folder, "111026-11234-01.dmp"), BuildDump(true, 0xD1, p, Drivers64).Bytes);
            File.WriteAllBytes(Path.Combine(folder, "111126-22222-01.dmp"), new byte[0x1800]);
            var scan = new CrashScan();
            var items = new List<CrashItem>();
            CrashService.ReadMinidumps(scan, items, folder);
            var resolver = new CrashService.DriverResolver();
            foreach (var c in items) CrashService.Finish(c, resolver);
            var c0 = items.FirstOrDefault();
            DfCheck(area, scan.MinidumpsRead == 1 && scan.MinidumpsFailed == 1 && items.Count == 1 && c0 is { Code: 0xD1, CauseModule: "nvlddmkm.sys", Confidence: CauseConfidence.AddressMatch, TimeIsCrashTime: true }
                          && c0.Driver?.FileName == "nvlddmkm.sys" && c0.Driver.DumpTimeStamp == Drivers64[2].TimeDateStamp,
                $"temp folder of 2 dumps: {scan.MinidumpsRead} read, {scan.MinidumpsFailed} damaged one named in the note ({scan.MinidumpNote}); cause {c0?.CauseModule} ({c0?.Confidence}), driver file on this PC: {(c0?.Driver?.FileFound == true ? c0.Driver.Path : "not installed")}");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { }
        }
    }

    private static void CrashCauseRules()
    {
        const string area = "Crashes · probable cause";
        DfCheck(area, CrashAnalysis.FindModule(new[] { new DumpModule { Name = "a.sys", Base = 0x1000, Size = 0x100 } }, 0x10FF)?.Name == "a.sys"
                      && CrashAnalysis.FindModule(new[] { new DumpModule { Name = "a.sys", Base = 0x1000, Size = 0x100 } }, 0x1100) is null
                      && CrashAnalysis.FindModule(new[] { new DumpModule { Name = "a.sys", Base = 0x1000, Size = 0x100 } }, 0xFFF) is null,
            "address-range match: the last byte of a driver is inside it, the first byte after it and the byte before it are not");

        var named = ParseBytes(BuildDump(true, 0x9F, new ulong[] { 3, 0, 0, 0 }, Drivers64, brokenIndex: 3).Bytes, out _);
        var c1 = CrashAnalysis.Analyze(0x9F, named!.Parameters, named);
        DfCheck(area, c1.Module == "Netwtw10.sys" && c1.Confidence == CauseConfidence.NamedInDump, $"BrokenDriverOffset pointing at an entry → {c1.Module} ({c1.Confidence})");

        var kernel = ParseBytes(BuildDump(true, 0xD1, new ulong[] { 0, 2, 0, Drivers64[0].Base + 0x500 }, Drivers64).Bytes, out _);
        var c2 = CrashAnalysis.Analyze(0xD1, kernel!.Parameters, kernel);
        DfCheck(area, c2.Module == "ntoskrnl.exe" && c2.Confidence == CauseConfidence.AddressMatch && c2.Reason.Contains("Windows' own kernel"),
            "an address in the kernel itself is reported as the kernel, with a warning that the real culprit is not known");

        var stack = new[] { 0x10UL, Drivers64[0].Base + 0x20, Drivers64[3].Base, Drivers64[2].Base + 0x99, Drivers64[3].Base + 0x77 };
        var onStack = ParseBytes(BuildDump(true, 0x133, new ulong[] { 1, 0x1E00, 0, 0 }, Drivers64, stack: stack, contextIp: Drivers64[0].Base + 0x10).Bytes, out _);
        var c3 = CrashAnalysis.Analyze(0x133, onStack!.Parameters, onStack);
        DfCheck(area, c3.Module == "nvlddmkm.sys" && c3.Confidence == CauseConfidence.OnStack,
            $"no address parameter: the kernel IP is passed over and the first other driver on the stack (not a bare module base) is the lead → {c3.Module} ({c3.Confidence})");
        var c4 = CrashAnalysis.Analyze(0x133, onStack.Parameters, onStack, name => name == "nvlddmkm.sys");
        DfCheck(area, c4.Module == "Netwtw10.sys", "with a Microsoft-driver test, Windows' own drivers on the stack are stepped over → " + c4.Module);

        var exc = ParseBytes(BuildDump(true, 0x3B, new ulong[] { 0xC0000005, 0x1234, 0, 0 }, Drivers64, exceptionAddress: Drivers64[3].Base + 0x88).Bytes, out _);
        DfCheck(area, CrashAnalysis.Analyze(0x3B, exc!.Parameters, exc).Module == "Netwtw10.sys", "a parameter outside every driver falls through to the exception address");

        var whea = CrashAnalysis.Analyze(0x124, new ulong[4], named);
        var manual = CrashAnalysis.Analyze(0x1C8, new ulong[4], null);
        var none = CrashAnalysis.Analyze(0xD1, new ulong[] { 0, 2, 0, 0xFFFFF80634A00010 }, null);
        DfCheck(area, whea.Confidence == CauseConfidence.Hardware && whea.Module.Length == 0 && manual.Confidence == CauseConfidence.Manual && none.Confidence == CauseConfidence.Unknown,
            "WHEA (0x124) is hardware, never a driver; a power-button crash is manual; no dump means unknown");
    }

    private static void CrashTable()
    {
        const string area = "Crashes · bugcheck table";
        var common = new uint[] { 0x0A, 0x1A, 0x1E, 0x3B, 0x50, 0x7E, 0x7F, 0x9F, 0xC2, 0xD1, 0xEF, 0x116, 0x117, 0x124, 0x133, 0x139, 0x154, 0x19, 0x7A, 0xFC, 0x101, 0x109 };
        var missing = common.Where(c => BugCheckTable.Find(c) is not { Name.Length: > 0, Meaning.Length: > 20 }).Select(c => "0x" + c.ToString("X")).ToList();
        DfCheck(area, missing.Count == 0, missing.Count == 0 ? $"{common.Length} common codes have a name and a plain-English meaning ({BugCheckTable.Count} codes in the table)" : "no meaning for " + string.Join(", ", missing));
        DfCheck(area, BugCheckTable.Title(0xD1) == "DRIVER_IRQL_NOT_LESS_OR_EQUAL (0xD1)" && BugCheckTable.Title(0x124) == "WHEA_UNCORRECTABLE_ERROR (0x124)" && BugCheckTable.Name(0x0A) == "IRQL_NOT_LESS_OR_EQUAL",
            "titles: " + BugCheckTable.Title(0xD1) + "; " + BugCheckTable.Title(0x124));
        DfCheck(area, BugCheckTable.Title(0x12345) == "Bugcheck 0x12345" && BugCheckTable.Meaning(0x12345).Length > 0, "an unknown code shows its hex: " + BugCheckTable.Title(0x12345));
        DfCheck(area, BugCheckTable.Find(0xD1)!.AddressParameters.SequenceEqual(new[] { 4 }) && BugCheckTable.Find(0x1E)!.AddressParameters.SequenceEqual(new[] { 2 }) && BugCheckTable.Find(0x116)!.AddressParameters.SequenceEqual(new[] { 2 }),
            "address parameters: 0xD1 → 4, 0x1E → 2, 0x116 → 2");
        DfCheck(area, BugCheckTable.LiveDumpOnly.Contains(0x1CC) && BugCheckTable.LiveDumpOnly.Contains(0x141) && !BugCheckTable.LiveDumpOnly.Contains(0xD1) && BugCheckTable.LiveOrCrash.Contains(0x124),
            "live kernel report codes (0x141, 0x1CC) are told apart from crashes; 0x124 can be either");
    }

    private static void CrashFallbacks()
    {
        const string area = "Crashes · fallbacks";
        const string message = "The computer has rebooted from a bugcheck.  The bugcheck was: 0x000000d1 (0x0000000000000000, 0x0000000000000002, 0x0000000000000000, 0xfffff80634bc1d2e). A dump was saved in: C:\\WINDOWS\\Minidump\\111026-11234-01.dmp. Report Id: 4f9a7c2e-1b3d-4e5f-8a9b-0c1d2e3f4a5b.";
        var ev = CrashFallback.Parse1001(message);
        DfCheck(area, ev is { Code: 0xD1 } && ev.Parameters.SequenceEqual(new ulong[] { 0, 2, 0, 0xfffff80634bc1d2e }) && ev.DumpPath == @"C:\WINDOWS\Minidump\111026-11234-01.dmp" && ev.ReportId == "4f9a7c2e-1b3d-4e5f-8a9b-0c1d2e3f4a5b",
            $"event 1001 message: code 0x{ev?.Code:X}, 4 parameters, dump {ev?.DumpPath}, report {ev?.ReportId}");
        var fromFields = CrashFallback.Parse1001("0x00000124 (0x0000000000000000, 0xffffa0012f4b2028, 0x00000000be000000, 0x0000000000800400)", @"C:\Windows\MEMORY.DMP", "a1b2c3d4-0000-1111-2222-333344445555");
        DfCheck(area, fromFields is { Code: 0x124, DumpPath: @"C:\Windows\MEMORY.DMP" } && fromFields.Parameters[2] == 0xbe000000, "event 1001 param1/param2/param3 fields parse the same way");
        DfCheck(area, CrashFallback.Parse1001("The computer has rebooted.") is null && CrashFallback.Parse1001(null) is null && CrashFallback.Parse1001("0xZZ (0x1, 0x2)") is null,
            "a 1001 message without a bugcheck is rejected");

        var kp = CrashFallback.ParseKernelPower41(new Dictionary<string, string> { ["BugcheckCode"] = "209", ["BugcheckParameter1"] = "0x0", ["BugcheckParameter2"] = "0x2", ["BugcheckParameter3"] = "0x0", ["BugcheckParameter4"] = "0xfffff80634bc1d2e" });
        var kpClean = CrashFallback.ParseKernelPower41(new Dictionary<string, string> { ["BugcheckCode"] = "0" });
        DfCheck(area, kp is { Code: 0xD1 } && kp.Parameters[3] == 0xfffff80634bc1d2e && kpClean is null, "Kernel-Power 41: decimal 209 → 0xD1 with its parameters; BugcheckCode 0 (a power loss) is not a crash");

        var folders = new (string Name, uint Code, string Module, bool Live, bool Confirm)?[]
        {
            ("Kernel_d1_5e22ce79a52e33557eefd164a542cb9940fb7dfc_00000000_cab_f4f5426d-f7e9-44cc-90d0-a57934b516b2", 0xD1, "", false, false),
            ("Kernel_1cc_5e22ce79a52e33557eefd164a542cb9940fb7dfc_00000000_cab_f4f5426d", 0x1CC, "", true, false),
            ("LiveKernelEvent_141_e3f4a5b6c7d8_00000000_cab_1234", 0x141, "", true, false),
            ("Kernel_116_nvlddmkm.sys_8d2c1f00_cab_77", 0x116, "nvlddmkm.sys", false, false),
            ("BlueScreen_124_GenuineIntel_cab_9", 0x124, "GenuineIntel", false, false),
            ("Kernel_124_a4c25a34ce8e7b4fd3c5b72e9a37a5b6b3a3bd90_00000000_cab_9", 0x124, "", false, true),
            ("Kernel_7e_rtwlane_00000000_cab_5", 0x7E, "rtwlane", false, false)
        };
        var bad = new List<string>();
        foreach (var f in folders)
        {
            var r = CrashFallback.ParseWerFolderName(f!.Value.Name);
            if (r is null || r.Code != f.Value.Code || r.Module != f.Value.Module || r.IsLive != f.Value.Live || r.NeedsConfirmation != f.Value.Confirm)
                bad.Add($"{f.Value.Name[..Math.Min(24, f.Value.Name.Length)]}…: {(r is null ? "null" : $"0x{r.Code:X} '{r.Module}' live={r.IsLive} confirm={r.NeedsConfirmation}")}");
        }
        DfCheck(area, bad.Count == 0 && CrashFallback.ParseWerFolderName("AppCrash_foo.exe_1234") is null && CrashFallback.ParseWerFolderName("Kernel_zz_1") is null,
            bad.Count == 0 ? $"{folders.Length} WER folder names: code, module, live-report and needs-confirmation read; application reports ignored" : string.Join("; ", bad));

        var wer = CrashFallback.ParseReportWer("Version=1\r\nEventType=BlueScreen\r\nEventTime=134072915000000000\r\nSig[0].Name=BCCode\r\nSig[0].Value=116\r\nSig[1].Name=BCP1\r\nSig[1].Value=FFFFC30F5F3B4010\r\nSig[2].Name=BCP2\r\nSig[2].Value=FFFFF80634A01234\r\nSig[3].Name=BCP3\r\nSig[3].Value=0\r\nSig[4].Name=BCP4\r\nSig[4].Value=2\r\nResponse.BucketId=0x116_IMAGE_nvlddmkm.sys\r\n");
        DfCheck(area, wer is { EventType: "BlueScreen", Code: 0x116, Module: "nvlddmkm.sys" } && wer.Parameters![1] == 0xFFFFF80634A01234 && wer.EventTimeUtc?.Year == 2025,
            $"Report.wer: {wer.EventType}, code 0x{wer.Code:X}, module {wer.Module}, parameter 2 0x{wer.Parameters?[1]:X}");

        // Merging: the dump, its 1001 event and its Kernel-Power 41 are one crash.
        var crashTime = new DateTime(2026, 11, 10, 9, 4, 0);
        var dumpInfo = new DumpInfo { BugCheckCode = 0xD1, Parameters = new ulong[] { 0, 2, 0, 0xfffff80634bc1d2e } };
        var items = new List<CrashItem> { CrashService.FromDump(dumpInfo, @"C:\Windows\Minidump\111026-11234-01.dmp", crashTime, CrashSource.Minidump) };
        CrashService.AddEvent(items, ev!, crashTime.AddMinutes(3), "1", CrashSource.BugCheckEvent, elevated: false);
        CrashService.AddEvent(items, kp!, crashTime.AddMinutes(3), "2", CrashSource.KernelPowerEvent, elevated: false);
        var other = CrashService.AddEvent(items, fromFields!, crashTime.AddDays(-3), "3", CrashSource.BugCheckEvent, elevated: false);
        DfCheck(area, items.Count == 2 && items[0].Sources.Count == 3 && other.Dump is null && other.DumpNote.Contains("administrator"),
            $"merge: dump + event 1001 + Kernel-Power 41 → one crash ({items[0].SourcesText}); an unrelated 1001 stays separate and says its dump needs administrator rights");
    }

    private const string WerProvider = "Microsoft-Windows-WER-SystemErrorReporting";
    private const string PowerProvider = "Microsoft-Windows-Kernel-Power";

    /// <summary>A Kernel-Power 41 counts as a crash only with a non-zero BugcheckCode; through the same handler the live scan uses.</summary>
    private static void CrashKernelPowerZero()
    {
        const string area = "Crashes · Kernel-Power 41";
        var items = new List<CrashItem>();
        var t = DateTime.Now.AddDays(-1);
        var zero = CrashService.HandleEvent(items, 41, PowerProvider, new Dictionary<string, string> { ["BugcheckCode"] = "0", ["BugcheckParameter1"] = "0x0" }, () => "", t, "1", false);
        var missing = CrashService.HandleEvent(items, 41, PowerProvider, new Dictionary<string, string> { ["SleepInProgress"] = "6" }, () => "", t, "2", false);
        var junk = CrashService.HandleEvent(items, 41, PowerProvider, new Dictionary<string, string> { ["BugcheckCode"] = "abc" }, () => "", t, "3", false);
        DfCheck(area, zero is null && missing is null && junk is null && items.Count == 0,
            "a 41 with BugcheckCode 0 (power loss or forced reset), with no code, or with a damaged one creates no crash");
        var real = CrashService.HandleEvent(items, 41, PowerProvider, new Dictionary<string, string> { ["BugcheckCode"] = "308", ["BugcheckParameter1"] = "0x1" }, () => "", t, "4", false);
        DfCheck(area, real == CrashSource.KernelPowerEvent && items.Count == 1 && items[0].Code == 0x134 && items[0].EventRecordIds.SequenceEqual(new[] { "4" }),
            $"a 41 with BugcheckCode 308 is a crash: 0x{items.FirstOrDefault()?.Code:X}, source {items.FirstOrDefault()?.SourcesText}");
    }

    private static CrashItem SevCrash(int daysAgo, uint code, string module) => new()
    {
        Time = DateTime.Now.AddDays(-daysAgo).AddMinutes(-code),
        Code = code,
        CauseModule = module,
        Sources = new List<CrashSource> { CrashSource.Minidump }
    };

    private static void CrashSeverityRules()
    {
        const string area = "Crashes · severity";
        string Statuses(List<CrashItem> list) => string.Join(", ", list.Select(c => c.Status));

        var one = new List<CrashItem> { SevCrash(3, 0xD1, "a.sys"), SevCrash(60, 0xD1, "a.sys") };
        CrashService.AssignSeverity(one, DateTime.Now);
        DfCheck(area, one[0].Status == RowStatus.Warning && one[1].Status == RowStatus.Info,
            "one crash in 30 days is Warning; the same driver 60 days ago is Info and does not count towards a repeat: " + Statuses(one));

        var three = new List<CrashItem> { SevCrash(1, 0xD1, "a.sys"), SevCrash(5, 0x3B, "b.sys"), SevCrash(20, 0x1A, "") };
        CrashService.AssignSeverity(three, DateTime.Now);
        DfCheck(area, three.All(c => c.Status == RowStatus.Critical) && three[0].StatusReason.StartsWith("3 crashes"),
            "3 different crashes in 30 days are all Critical: " + three[0].StatusReason);

        var sameDriver = new List<CrashItem> { SevCrash(2, 0xD1, "nvlddmkm.sys"), SevCrash(25, 0x116, "NVLDDMKM.SYS"), SevCrash(40, 0x116, "nvlddmkm.sys") };
        CrashService.AssignSeverity(sameDriver, DateTime.Now);
        DfCheck(area, sameDriver[0].Status == RowStatus.Critical && sameDriver[1].Status == RowStatus.Critical && sameDriver[2].Status == RowStatus.Info,
            "the same probable driver twice in 30 days (different codes) is Critical: " + sameDriver[0].StatusReason);

        var sameCode = new List<CrashItem> { SevCrash(2, 0x124, ""), SevCrash(9, 0x124, "") };
        var differentCode = new List<CrashItem> { SevCrash(2, 0x124, ""), SevCrash(9, 0xEF, "") };
        var twoDrivers = new List<CrashItem> { SevCrash(2, 0xD1, "a.sys"), SevCrash(9, 0xD1, "b.sys") };
        CrashService.AssignSeverity(sameCode, DateTime.Now);
        CrashService.AssignSeverity(differentCode, DateTime.Now);
        CrashService.AssignSeverity(twoDrivers, DateTime.Now);
        DfCheck(area, sameCode.All(c => c.Status == RowStatus.Critical) && differentCode.All(c => c.Status == RowStatus.Warning) && twoDrivers.All(c => c.Status == RowStatus.Warning),
            $"no driver named: the same code twice is Critical ({sameCode[0].StatusReason}); two codes, or the same code from two different drivers, stay Warning");
    }

    /// <summary>The real Event log page builder on synthetic events: a bugcheck the Crashes card covers is one finding, not two.</summary>
    private static void CrashOneFinding()
    {
        const string area = "Crashes · one finding";
        Dictionary<string, (List<EventItem> items, string? error)> Empty() =>
            EventLogService.Categories.ToDictionary(c => c.Name, _ => (new List<EventItem>(), (string?)null));
        var now = DateTime.Now;
        const string param1 = "0x000000d1 (0x0000000000000000, 0x0000000000000002, 0x0000000000000000, 0xfffff80634bc1d2e)";
        EventItem BugCheck(string id) => new()
        {
            Time = now.AddDays(-2), Log = "System", Provider = WerProvider, EventId = 1001, Category = EventLogService.Shutdowns, RecordId = id,
            Title = "Blue screen (bugcheck)", Summary = "The computer rebooted from a bugcheck: " + param1, Severity = "Critical",
            Fields = { ["param1"] = param1, ["param2"] = @"C:\WINDOWS\Minidump\selftest-01.dmp", ["param3"] = "4f9a7c2e-1b3d-4e5f-8a9b-0c1d2e3f4a5b" }
        };
        EventItem Power(string id, string code) => new()
        {
            Time = now.AddDays(-2), Log = "System", Provider = PowerProvider, EventId = 41, Category = EventLogService.Shutdowns, RecordId = id,
            Title = "Kernel-Power: rebooted without clean shutdown", Summary = "The system rebooted without shutting down cleanly first" + (code == "0" ? "" : " · bugcheck " + code), Severity = "Warning",
            Fields = { ["BugcheckCode"] = code, ["BugcheckParameter1"] = "0x0", ["BugcheckParameter2"] = "0x2", ["BugcheckParameter3"] = "0x0", ["BugcheckParameter4"] = "0xfffff80634bc1d2e" }
        };
        CrashScan ScanOf(IEnumerable<EventItem> events)
        {
            var items = new List<CrashItem>();
            foreach (var e in events.OrderBy(e => e.EventId == 41))
                CrashService.HandleEvent(items, e.EventId, e.Provider, e.Fields, () => e.Summary, e.Time, e.RecordId, false);
            var scan = new CrashScan { Crashes = items, MinidumpNote = "n", MemoryDumpNote = "n", EventNote = "n", WerNote = "n" };
            CrashService.AssignSeverity(scan.Crashes, now);
            return scan;
        }
        List<Finding> Findings(ReportSection s)
        {
            var profile = new SystemProfile();
            profile.Sections.Add(s);
            ProfileCollector.BuildFindings(profile);
            return profile.Findings;
        }

        // A: a bugcheck seen as event 1001 only. Before: a Critical 1001 row and a Crashes row; now one finding.
        var a = Empty();
        var ev = BugCheck("9001");
        a[EventLogService.Shutdowns].items.Add(ev);
        var fa = Findings(Collectors.EventLogCollector.Build(a, ScanOf(new[] { ev })));
        DfCheck(area, fa.Count == 1 && fa[0].Title.StartsWith("Crashes: DRIVER_IRQL_NOT_LESS_OR_EQUAL") && ev.Severity == "Info" && ev.Summary.StartsWith(CrashCards.CoveredPrefix),
            $"a 1001 the Crashes card covers: {fa.Count} finding(s) ({string.Join("; ", fa.Select(f => f.Title))}); the 1001 row stays for context as Info: \"{ev.Summary[..Math.Min(60, ev.Summary.Length)]}…\"");

        // B: the same crash also logged as a 41 with its code, beside a 41 with code 0, a 6008 and a 1001 nothing covers.
        var b = Empty();
        var bug = BugCheck("9101");
        var powerWithCode = Power("9102", "209");
        var powerLoss = Power("9103", "0");
        var dirty = new EventItem { Time = now.AddDays(-4), Log = "System", Provider = "EventLog", EventId = 6008, Category = EventLogService.Shutdowns, RecordId = "9104", Title = "Unexpected shutdown", Summary = "The previous system shutdown was unexpected", Severity = "Warning" };
        var stray = BugCheck("9105");
        b[EventLogService.Shutdowns].items.AddRange(new[] { bug, powerWithCode, powerLoss, dirty, stray });
        var section = Collectors.EventLogCollector.Build(b, ScanOf(new[] { bug, powerWithCode, powerLoss }));
        var fb = Findings(section);
        var crashFindings = fb.Count(f => f.Title.StartsWith("Crashes: "));
        DfCheck(area, crashFindings == 1 && bug.Severity == "Info" && powerWithCode.Severity == "Info" && powerLoss.Severity == "Warning" && dirty.Severity == "Warning" && stray.Severity == "Critical",
            $"1001 and its 41 (code 209) defer to the one Crashes finding; the 41 with code 0 and the 6008 keep Warning; a 1001 no crash covers keeps Critical. Findings: {string.Join("; ", fb.Select(f => f.Title))}");
    }

    private static CrashItem SampleCrash(bool recent, bool withDriver)
    {
        var c = new CrashItem
        {
            Time = recent ? DateTime.Now.AddDays(-2) : DateTime.Now.AddDays(-90),
            TimeIsCrashTime = true,
            Code = withDriver ? 0xD1u : 0x1Au,
            Parameters = new ulong[] { 0, 2, 0, 0xFFFFF80634A01234 },
            HasParameters = true,
            Sources = new List<CrashSource> { CrashSource.Minidump, CrashSource.BugCheckEvent },
            DumpPath = Path.Combine(CrashService.MinidumpFolder, "selftest-000000-00000-01.dmp"),
            Confidence = withDriver ? CauseConfidence.AddressMatch : CauseConfidence.Unknown,
            CauseReason = withDriver ? "Parameter 4 is inside nvlddmkm.sys." : "No address in the dump falls inside a loaded driver."
        };
        if (withDriver)
        {
            c.CauseModule = "nvlddmkm.sys";
            c.Driver = new CrashDriver { FileName = "nvlddmkm.sys", Company = "NVIDIA Corporation", Version = "32.0.15.6636", DeviceName = "Self-test display adapter", DeviceInstanceId = @"PCI\VEN_10DE&DEV_0000\SELFTEST" };
        }
        return c;
    }

    private static void CrashCardAndBlade(MainViewModel vm)
    {
        const string area = "Crashes · card and blade";
        var section = new ReportSection("events", "Event log", "", "");
        var scan = new CrashScan { Crashes = { SampleCrash(true, true), SampleCrash(false, false) }, MinidumpNote = "2 of 2 dump(s) read.", EventNote = "x", WerNote = "y", MemoryDumpNote = "z", Elevated = true };
        CrashService.AssignSeverity(scan.Crashes, DateTime.Now);
        var card = CrashCards.Build(section, scan);
        var rows = card.Table?.Rows ?? new List<TableRow>();
        DfCheck(area, card.Title == "Crashes" && rows.Count == 2 && rows[0].Status == RowStatus.Warning && rows[1].Status == RowStatus.Info
                      && rows[0].Cells[0] == "DRIVER_IRQL_NOT_LESS_OR_EQUAL (0xD1)" && rows[0].Cells[2].StartsWith("nvlddmkm.sys (Self-test display adapter)") && rows[0].Cells[4] == "Minidump + Event 1001",
            $"card: a recent crash is a Warning row, an old one Info; cells: {string.Join(" | ", rows.FirstOrDefault()?.Cells ?? Array.Empty<string>())}");
        var profile = new SystemProfile();
        profile.Sections.Add(section);
        ProfileCollector.BuildFindings(profile);
        DfCheck(area, profile.Findings.Count(f => f.Title.StartsWith("Crashes: ")) == 1, "the recent crash reaches Findings, the old one does not: " + string.Join("; ", profile.Findings.Select(f => f.Title)));

        var empty = CrashCards.Build(new ReportSection("events", "Event log", "", ""), new CrashScan { MinidumpNote = "The Minidump folder can only be read as administrator.", MemoryDumpNote = "No MEMORY.DMP", EventNote = "System log: 0", WerNote = "0 reports" });
        DfCheck(area, empty.Table is null && empty.Rows.Any(r => r.Label == "Minidumps" && r.Value.Contains("administrator")) && empty.Rows.Count >= 5 && empty.HasNote,
            "with nothing readable the card says why, place by place: " + string.Join(" · ", empty.Rows.Select(r => r.Label)));

        var blade = BladeFactory.FromRow(vm, section, card, rows[0]);
        var labels = blade.AllActions.Select(a => a.Label).ToList();
        var exp = Expected["CrashItem"];
        var missing = exp.required.Where(r => !labels.Contains(r)).ToList();
        DfCheck(area, missing.Count == 0 && blade.SectionCount > 0, missing.Count == 0 ? "blade actions: " + string.Join(", ", labels) : "missing " + string.Join(", ", missing));
        var open = blade.AllActions.First(a => a.Label == "Open dump folder");
        DfCheck(area, vm.IsElevated || open.DisabledReason?.Contains("administrator") == true, "Open dump folder as a standard user: " + (open.DisabledReason ?? "enabled (elevated)"));
        var unknown = BladeFactory.FromRow(vm, section, card, rows[1]);
        var find = unknown.AllActions.First(a => a.Label == "Find a newer driver");
        DfCheck(area, find.DisabledReason is { Length: > 0 }, "Find a newer driver with no driver named: disabled — " + find.DisabledReason);
        var text = BladeFactory.CrashDetails(scan.Crashes[0]);
        DfCheck(area, text.Contains("0xD1") && text.Contains("nvlddmkm.sys") && text.Contains("0xFFFFF80634A01234"), "Copy details carries the code, the parameters and the driver");
        DfCheck(area, BladeFactory.EntityKey(scan.Crashes[0]).StartsWith("crash|"), "entity key " + BladeFactory.EntityKey(scan.Crashes[0]));

        // The way into Driver Finder: navigates there, filters to the device, and says what to do next.
        var before = vm.SelectedNav?.Key;
        try
        {
            BladeFactory.OpenDriverFinderFor(vm, blade, scan.Crashes[0]).GetAwaiter().GetResult();
            DfCheck(area, vm.CurrentPage is DriverFinderPageViewModel && vm.SearchText == "Self-test display adapter",
                $"Find a newer driver opens Driver Finder filtered to the device (page {vm.CurrentPage?.GetType().Name}, filter '{vm.SearchText}')");
        }
        finally
        {
            vm.NavigateTo(before ?? "overview");
            vm.SearchText = "";
            vm.ShowStatus(null);
        }
    }

    private static void CrashDriverFiles()
    {
        const string area = "Crashes · driver files";
        var r = new CrashService.DriverResolver();
        var nt = r.Resolve("ntoskrnl.exe", 0);
        DfCheck(area, nt.FileFound && nt.IsMicrosoft && nt.Version.Length > 0 && nt.FileTimeStamp != 0,
            $"ntoskrnl.exe → {nt.Path}, {nt.Version}, {nt.Company}, link time 0x{nt.FileTimeStamp:X}");
        var disk = r.Resolve("disk.sys", 1);
        if (disk.FileFound)
            Pass(area, $"disk.sys → service '{disk.ServiceName}', {disk.Version}, device '{disk.DeviceName}' ({disk.DeviceCount} device(s)); changed since the crash: {disk.ChangedSinceCrash}");
        else Info(area, "disk.sys was not found on this PC");
        var gone = r.Resolve("selftest-no-such-driver.sys", 0);
        DfCheck(area, !gone.FileFound && gone.Version.Length == 0, "a driver that is not on this PC resolves to its name only");
        DfCheck(area, CrashService.DriverResolver.NormalizeImagePath(@"\SystemRoot\System32\drivers\x.sys").EndsWith(@"\System32\drivers\x.sys", StringComparison.OrdinalIgnoreCase)
                      && CrashService.DriverResolver.NormalizeImagePath(@"System32\DriverStore\FileRepository\a\b.sys").Contains(@"\System32\DriverStore\", StringComparison.OrdinalIgnoreCase)
                      && CrashService.DriverResolver.NormalizeImagePath(@"\??\C:\Tools\c.sys") == @"C:\Tools\c.sys",
            @"service image paths: \SystemRoot\…, System32\… and \??\C:\… resolve to full paths");
    }

    private static void CrashLive(SystemProfile profile, bool elevated)
    {
        const string area = "Crashes · live";
        var card = profile["events"]?.Cards.FirstOrDefault(c => c.Title == CrashCards.CardTitle);
        DfCheck(area, card is not null, card is null ? "the Event log page has no Crashes card" : $"the Event log page has a Crashes card: {card.Subtitle}; {string.Join(" · ", card.Rows.Select(r => r.Label + ": " + r.Value))}");
        var scan = CrashService.Scan();
        Info(area, $"{scan.Crashes.Count} crash(es); minidumps: {scan.MinidumpNote} MEMORY.DMP: {scan.MemoryDumpNote} Events: {scan.EventNote} WER: {scan.WerNote}");
        foreach (var c in scan.Crashes.Take(5))
            Info(area, $"{Fmt.DateTime(c.Time)} {BugCheckTable.Title(c.Code)} · {CrashCards.CauseText(c)} · {CrashItem.ConfidenceText(c.Confidence)} · {c.SourcesText}");

        if (!elevated)
        {
            Skip(area, "reading C:\\Windows\\Minidump and MEMORY.DMP needs administrator rights; the self-test runs as a standard user");
            DfCheck(area, scan.MinidumpNote.Length > 0, "as a standard user the card says why the dumps were not read: " + scan.MinidumpNote);
            return;
        }
        if (scan.MinidumpsRead == 0)
        {
            Skip(area, "no minidump on this PC to parse (" + scan.MinidumpNote + ")");
            return;
        }
        var fromDumps = scan.Crashes.Where(c => c.Dump is not null && c.Sources.Contains(CrashSource.Minidump)).ToList();
        var noDrivers = fromDumps.Where(c => c.Dump!.DumpType == CrashDumpParser.DumpTypeTriage && c.Dump.Modules.Count == 0).ToList();
        DfCheck(area, scan.MinidumpsFailed == 0 && noDrivers.Count == 0 && fromDumps.All(c => c.Code != 0),
            $"{scan.MinidumpsRead} real minidump(s) parsed, {scan.MinidumpsFailed} unreadable, {fromDumps.Sum(c => c.Dump!.Modules.Count)} driver entries, " +
            $"{fromDumps.Count(c => c.Confidence is CauseConfidence.NamedInDump or CauseConfidence.AddressMatch)} with a named or address-matched driver");
    }
}
