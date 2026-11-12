using System.IO;
using System.Text;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>
/// Software "last used": the ROT13 and counter layout of UserAssist, known-folder names, both version-30 Prefetch
/// layouts parsed raw and through a real Xpress-Huffman round trip (<c>RtlCompressBuffer</c> → <c>MAM</c> header →
/// <c>RtlDecompressBufferEx</c>), NT volume paths to drive letters, the matching rules on synthetic applications, and
/// the live records of this PC. Read-only: nothing is written outside a temp buffer.
/// </summary>
public static partial class SelfTest
{
    private static void SoftwareUsageTests(SystemProfile profile, bool elevated)
    {
        DfGuarded("Usage · UserAssist", UsageUserAssist);
        DfGuarded("Usage · Prefetch", UsagePrefetch);
        DfGuarded("Usage · volume paths", UsageVolumePaths);
        DfGuarded("Usage · matching", UsageMatching);
        DfGuarded("Usage · live", () => UsageLive(profile, elevated));
    }

    private static void UsageUserAssist()
    {
        const string area = "Usage · UserAssist";
        DfCheck(area, SoftwareUsageService.Rot13("HRZR_PGYFRFFVBA") == "UEME_CTLSESSION" && SoftwareUsageService.Rot13(SoftwareUsageService.Rot13("Notepad++ 8.6")) == "Notepad++ 8.6",
            "ROT13 decodes value names and leaves digits and punctuation alone");

        var data = new byte[72];
        BitConverter.GetBytes(7).CopyTo(data, 4);
        var when = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        BitConverter.GetBytes(when.ToFileTimeUtc()).CopyTo(data, 60);
        var parsed = SoftwareUsageService.ParseUserAssistValue(data);
        DfCheck(area, parsed is { count: 7 } && parsed.Value.lastRunUtc == when, $"72-byte counter: run count 7 and last run {when:yyyy-MM-dd HH:mm} UTC read back ({parsed?.count}, {parsed?.lastRunUtc:yyyy-MM-dd HH:mm})");
        DfCheck(area, SoftwareUsageService.ParseUserAssistValue(new byte[72]) is null && SoftwareUsageService.ParseUserAssistValue(new byte[16]) is null,
            "a counter with no time, and the 16-byte XP layout, are skipped");

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var resolved = SoftwareUsageService.ResolveUserAssistName(@"{6D809377-6AF0-444B-8957-A3773F02200E}\7-Zip\7zFM.exe");
        DfCheck(area, string.Equals(resolved, Path.Combine(pf, @"7-Zip\7zFM.exe"), StringComparison.OrdinalIgnoreCase),
            $"the Program Files known-folder GUID resolves ({resolved})");
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        var lnk = SoftwareUsageService.ResolveUserAssistName(@"{A77F5D77-2E2B-44C3-A6A2-ABA601054A51}\Discord.lnk");
        DfCheck(area, string.Equals(lnk, Path.Combine(programs, "Discord.lnk"), StringComparison.OrdinalIgnoreCase) &&
                      SoftwareUsageService.ResolveUserAssistName("UEME_CTLCUACount:ctor") is null &&
                      SoftwareUsageService.ResolveUserAssistName("MSEdge") == "MSEdge",
            $"a shortcut under a known folder resolves to the shortcut ({lnk}); app ids are kept; Explorer's bookkeeping is skipped");

        // Shortcuts and desktop app ids, with the shortcut reader and the app id map stubbed.
        var discordLnk = Path.Combine(programs, "Discord.lnk");
        (string? target, string? appId) Read(string p) => p == discordLnk ? (@"C:\Users\someone\AppData\Local\Discord\Update.exe", "com.squirrel.Discord.Discord") : (null, null);
        var appIds = new Dictionary<string, (string target, string shortcut)>(StringComparer.OrdinalIgnoreCase)
        {
            ["MSEdge"] = (@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Microsoft Edge.lnk")
        };
        var viaLnk = SoftwareUsageService.ClassifyUserAssist(discordLnk, Read, appIds);
        var viaId = SoftwareUsageService.ClassifyUserAssist("MSEdge", Read, appIds);
        var store = SoftwareUsageService.ClassifyUserAssist("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", Read, appIds);
        var path = SoftwareUsageService.ClassifyUserAssist(@"D:\Tools\x.exe", Read, appIds);
        DfCheck(area, viaLnk is { via: not null } && viaLnk.Value.target.EndsWith(@"Discord\Update.exe") && viaId?.target.EndsWith("msedge.exe") == true && viaId.Value.via is not null &&
                      store is { via: null } && path?.target == @"D:\Tools\x.exe",
            "a shortcut becomes its target, a desktop app id becomes its Start menu shortcut's program, Store ids and paths pass through");
        DfCheck(area, SoftwareUsageService.ClassifyUserAssist("Microsoft.Windows.Explorer", Read, appIds) is null &&
                      SoftwareUsageService.ClassifyUserAssist(Path.Combine(programs, "Missing.lnk"), Read, appIds) is null,
            "an app id no shortcut carries, and a shortcut that cannot be read, are skipped");

        // The real shell link object, on whatever Start menu shortcuts this PC has.
        var sample = new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), programs }
            .Where(Directory.Exists)
            .SelectMany(f => Directory.EnumerateFiles(f, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true }))
            .Take(40).ToList();
        var readable = sample.Select(s => (s, r: SoftwareUsageService.ShortcutReader.Read(s))).Where(x => x.r.target is not null).ToList();
        if (sample.Count == 0) Skip(area, "no Start menu shortcuts to read");
        else
        {
            DfCheck(area, readable.Count > 0, $"ShellLink read {readable.Count} of {sample.Count} Start menu shortcut(s) to a target ({readable.Count(x => x.r.appId is not null)} with an app id)");
            foreach (var x in readable.Where(x => x.r.appId is not null).Take(3))
                Info(area, $"{Path.GetFileName(x.s)} → {x.r.target} · app id {x.r.appId}");
        }
        Info(area, $"app ids from shortcuts on this PC: {SoftwareUsageService.AppIdShortcutCount}");
    }

    /// <summary>A version-30 Prefetch body: header, eight run-time slots, run count, and a file-name list.</summary>
    private static byte[] SyntheticPrefetch(bool variant1, string exe, string[] files, DateTime[] runsUtc, int runCount)
    {
        var data = new byte[0x600];
        BitConverter.GetBytes(30u).CopyTo(data, 0);
        BitConverter.GetBytes(0x41434353u).CopyTo(data, 4);
        Encoding.Unicode.GetBytes(exe).CopyTo(data, 0x10);
        BitConverter.GetBytes(variant1 ? 0x130u : 0x128u).CopyTo(data, 0x54);
        for (var i = 0; i < runsUtc.Length; i++) BitConverter.GetBytes(runsUtc[i].ToFileTimeUtc()).CopyTo(data, 0x80 + i * 8);
        BitConverter.GetBytes(runCount).CopyTo(data, variant1 ? 0xD0 : 0xC8);
        var strings = Encoding.Unicode.GetBytes(string.Concat(files.Select(f => f + "\0")));
        BitConverter.GetBytes(0x200u).CopyTo(data, 0x64);
        BitConverter.GetBytes((uint)strings.Length).CopyTo(data, 0x68);
        strings.CopyTo(data, 0x200);
        return data;
    }

    private static void UsagePrefetch()
    {
        const string area = "Usage · Prefetch";
        var exePath = @"\VOLUME{01d9aaaaaaaaaaaa-1a2b3c4d}\PROGRAM FILES\NOTEPAD++\NOTEPAD++.EXE";
        var files = new[] { @"\VOLUME{01d9aaaaaaaaaaaa-1a2b3c4d}\WINDOWS\SYSTEM32\NTDLL.DLL", exePath, @"\VOLUME{01d9aaaaaaaaaaaa-1a2b3c4d}\PROGRAM FILES\NOTEPAD++\SCILEXER.DLL" };
        var newest = new DateTime(2026, 11, 10, 9, 30, 0, DateTimeKind.Utc);
        var runs = new[] { newest, newest.AddDays(-3), newest.AddDays(-40) };

        foreach (var variant1 in new[] { true, false })
        {
            var body = SyntheticPrefetch(variant1, "NOTEPAD++.EXE", files, runs, 42);
            var info = SoftwareUsageService.ParsePrefetch(body);
            DfCheck(area, info is { Version: 30, ExeName: "NOTEPAD++.EXE", RunCount: 42 } && info.ExePath == exePath && info.LastRunsUtc.Count == 3 && info.LastRunsUtc.Max() == newest && info.Files.Count == 3,
                $"version 30 ({(variant1 ? "metrics at 0x130, count at 0xD0" : "metrics at 0x128, count at 0xC8")}): name, full path, 3 run times, run count 42 " +
                $"→ {info?.ExeName}, {info?.ExePath}, {info?.LastRunsUtc.Count}, {info?.RunCount}");
        }

        var plain = SyntheticPrefetch(false, "NOTEPAD++.EXE", files, runs, 42);
        var compressed = SoftwareUsageService.CompressAsPrefetch(plain);
        if (compressed is null)
        {
            Fail(area, "RtlCompressBuffer (Xpress Huffman) is not available, so the MAM round trip could not run");
        }
        else
        {
            var info = SoftwareUsageService.ParsePrefetch(compressed);
            DfCheck(area, info is { RunCount: 42 } && info.ExePath == exePath && info.LastRunsUtc.Max() == newest,
                $"MAM round trip: {plain.Length:N0} bytes compressed to {compressed.Length:N0} with Xpress Huffman, decompressed by RtlDecompressBufferEx and parsed back");
            var corrupt = (byte[])compressed.Clone();
            for (var i = 12; i < corrupt.Length; i++) corrupt[i] ^= 0x5A;
            DfCheck(area, SoftwareUsageService.ParsePrefetch(corrupt) is null, "a damaged compressed file is rejected, not misread");
        }
        DfCheck(area, SoftwareUsageService.ParsePrefetch(new byte[0x200]) is null, "a buffer without the SCCA signature is rejected");

        var truncated = SyntheticPrefetch(true, "MICROSOFTEDGEUPDATEBROKERHOST.EXE"[..29], new[] { @"\VOLUME{01d9aaaaaaaaaaaa-1a2b3c4d}\APPS\MICROSOFTEDGEUPDATEBROKERHOST.EXE" }, runs, 1);
        var t = SoftwareUsageService.ParsePrefetch(truncated);
        DfCheck(area, t?.ExePath?.EndsWith("MICROSOFTEDGEUPDATEBROKERHOST.EXE") == true, "a name cut at 29 characters still finds its full path");
    }

    private static void UsageVolumePaths()
    {
        const string area = "Usage · volume paths";
        var map = SoftwareUsageService.VolumePathMapper.ForTest();
        map.AddForTest(@"\Device\HarddiskVolume99", "1A2B3C4D", "Q:");
        var a = map.ToDosPath(@"\VOLUME{01d9aaaaaaaaaaaa-1a2b3c4d}\PROGRAM FILES\NOTEPAD++\NOTEPAD++.EXE");
        var b = map.ToDosPath(@"\Device\HarddiskVolume99\Tools\a.exe");
        var c = map.ToDosPath(@"\Device\HarddiskVolume7\Tools\a.exe");
        DfCheck(area, a == @"Q:\PROGRAM FILES\NOTEPAD++\NOTEPAD++.EXE" && b == @"Q:\Tools\a.exe" && c is null,
            $"Prefetch \\VOLUME{{…-serial}} and BAM \\Device\\HarddiskVolumeN map to the drive letter; an unknown volume maps to nothing ({a} · {b} · {c ?? "null"})");

        var live = new SoftwareUsageService.VolumePathMapper();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Info(area, $"live map: {windows[..2]} → {(live.ToDosPath(windows) ?? "?")} (a drive path passes through unchanged)");
    }

    private static UsageSnapshot TestSnapshot(bool prefetch, params UsageRecord[] records)
    {
        var snap = new UsageSnapshot { ReadAt = new DateTime(2026, 11, 11, 12, 0, 0) };
        snap.Records.AddRange(records);
        snap.UserAssistRead = true;
        snap.UserAssistUsers = 1;
        if (prefetch)
        {
            snap.PrefetchRead = true;
            snap.PrefetchFiles = 300;
            snap.PrefetchOldest = new DateTime(2026, 1, 1);
        }
        return snap;
    }

    private static void UsageMatching()
    {
        const string area = "Usage · matching";
        static UsageRecord R(string target, int y, int m, int d, UsageSource src = UsageSource.Prefetch, int? n = null) => new(target, new DateTime(y, m, d, 10, 0, 0), n, src, "");
        bool Yes(string _) => true;
        bool No(string _) => false;

        var foo = new SoftwareItem { Name = "Foo", InstallLocation = @"C:\Program Files\Foo" };
        var baz = new SoftwareItem { Name = "Baz", DisplayIcon = "\"C:\\Program Files (x86)\\Baz\\baz.exe\",0" };
        var broad = new SoftwareItem { Name = "Broad", InstallLocation = @"C:\Program Files\" };
        var squirrel = new SoftwareItem { Name = "Chat", UninstallString = @"C:\Users\someone\AppData\Local\Chat\Update.exe --uninstall" };
        var store = new SoftwareItem
        {
            Name = "Notes", PackageFullName = "Contoso.Notes_2.1.0.0_x64__abc123xyz",
            InstallLocation = @"C:\Program Files\WindowsApps\Contoso.Notes_2.1.0.0_x64__abc123xyz"
        };
        var snap = TestSnapshot(true,
            R(@"C:\Program Files\Foo\foo.exe", 2026, 3, 1, n: 12),
            R(@"C:\Program Files\Foo\unins000.exe", 2026, 11, 1),
            R(@"C:\PROGRAM FILES (X86)\BAZ\BAZ.EXE", 2026, 11, 10),
            R(@"C:\Program Files\Bar\bar.exe", 2026, 11, 10, UsageSource.Bam),
            R(@"C:\Users\someone\AppData\Local\Chat\app-1.0.9\Chat.exe", 2026, 11, 2, UsageSource.Bam),
            R(@"C:\Users\someone\AppData\Local\Chat\Update.exe", 2026, 11, 11, UsageSource.Bam),
            R("Contoso.Notes_abc123xyz!App", 2026, 11, 9, UsageSource.UserAssist, 3),
            R(@"C:\Program Files\WindowsApps\Contoso.Notes_2.0.0.0_x64__abc123xyz\Notes.exe", 2026, 10, 1));

        var u = SoftwareUsageService.Resolve(foo, snap, Yes, Yes);
        DfCheck(area, u is { State: UsageState.Used, Latest.RunCount: 12 } && u.LastUsed == new DateTime(2026, 3, 1, 10, 0, 0) && u.IdleDays >= 180,
            $"install location: foo.exe counts, its uninstaller running later does not → {u.State} {Fmt.Date(u.LastUsed)}, idle {u.IdleDays} days");
        u = SoftwareUsageService.Resolve(baz, snap, Yes, Yes);
        DfCheck(area, u.State == UsageState.Used && u.LastUsed?.Day == 10, $"display icon folder, upper-case Prefetch path → {u.State} {Fmt.Date(u.LastUsed)}");
        u = SoftwareUsageService.Resolve(broad, snap, Yes, Yes);
        DfCheck(area, u.State == UsageState.Unknown && u.Folders.Count == 0, $"an install location of Program Files itself is refused, not matched to every program in it → {u.State}");
        u = SoftwareUsageService.Resolve(squirrel, snap, Yes, Yes);
        DfCheck(area, u.State == UsageState.Used && u.Latest?.FileName == "Chat.exe", $"uninstaller folder in AppData; its Update.exe is not usage → {u.State} via {u.Latest?.FileName}");
        var viaShortcut = TestSnapshot(true, new UsageRecord(@"C:\Users\someone\AppData\Local\Chat\Update.exe", new DateTime(2026, 11, 5), 2, UsageSource.UserAssist, "", @"C:\x\Chat.lnk"));
        u = SoftwareUsageService.Resolve(squirrel, viaShortcut, Yes, Yes);
        DfCheck(area, u.State == UsageState.Used && u.Latest?.Via is not null, $"the same Update.exe started from the app's own shortcut does count → {u.State}");
        u = SoftwareUsageService.Resolve(store, snap, Yes, Yes);
        DfCheck(area, u.State == UsageState.Used && u.Latest?.Source == UsageSource.UserAssist && u.Records.Count == 2,
            $"Store app: its app id and a program in an older version's folder both count → {u.Records.Count} record(s), latest from {u.Latest?.Source}");

        var qux = new SoftwareItem { Name = "Qux", UninstallString = @"""C:\Program Files\Qux\uninstall\uninst.exe"" /S" };
        u = SoftwareUsageService.Resolve(qux, snap, Yes, Yes);
        DfCheck(area, u.State == UsageState.NotSeen && u.IdleDays >= 300 && u.Folders.SequenceEqual(new[] { @"C:\Program Files\Qux" }),
            $"no record, Prefetch back to 2026-01-01 → {u.State} for at least {u.IdleDays} days (folder from the uninstaller's parent: {string.Join(";", u.Folders)})");
        u = SoftwareUsageService.Resolve(qux, TestSnapshot(false), Yes, Yes);
        DfCheck(area, u.State == UsageState.NotSeen && u.IdleDays is null, "with UserAssist only, \"not seen\" carries no idle time, so it is never listed as unused for months");
        u = SoftwareUsageService.Resolve(qux, snap, No, Yes);
        DfCheck(area, u.State == UsageState.NoPrograms && u.Cell == "—", $"a folder with no program to start → {u.State}");
        u = SoftwareUsageService.Resolve(qux, snap, Yes, No);
        DfCheck(area, u.State == UsageState.Unknown && u.Note.Contains("no longer there"), "a folder that is gone is reported as a left-over entry, not as unused");
        var burn = new SoftwareItem { Name = "Runtime", UninstallString = "\"C:\\ProgramData\\Package Cache\\{11111111-2222-3333-4444-555555555555}\\vc_redist.x64.exe\" /uninstall" };
        u = SoftwareUsageService.Resolve(burn, snap, Yes, Yes);
        DfCheck(area, u.State == UsageState.Unknown && u.Folders.Count == 0, "an uninstaller in the package cache gives no folder");

        var shared = new[] { @"C:\", @"C:\Program Files", @"C:\Users", @"C:\Users\other\AppData\Local", @"C:\Users\other\AppData\Local\Programs", @"C:\Windows\Installer\{x}" };
        var own = new[] { @"C:\Program Files\Foo", @"C:\Users\other\AppData\Local\Programs\Microsoft VS Code", @"D:\Games\Thing" };
        var wrong = shared.Where(f => !SoftwareUsageService.IsShared(f)).Concat(own.Where(SoftwareUsageService.IsShared)).ToList();
        DfCheck(area, wrong.Count == 0, wrong.Count == 0 ? $"{shared.Length} shared folders refused, {own.Length} application folders kept" : "misjudged: " + string.Join(", ", wrong));

        var ignored = new[] { "unins000.exe", "uninstall.exe", "setup.exe", "GoogleUpdate.exe", "crashpad_handler.exe", "elevation_service.exe" };
        var kept = new[] { "chrome.exe", "Code.exe", "notepad++.exe", "7zFM.exe" };
        var bad = ignored.Where(n => !SoftwareUsageService.IsIgnoredProgram(n)).Concat(kept.Where(SoftwareUsageService.IsIgnoredProgram)).ToList();
        DfCheck(area, bad.Count == 0, bad.Count == 0 ? "uninstallers, setup, updaters and crash handlers are not usage; the applications themselves are" : "misjudged: " + string.Join(", ", bad));

        var paths = new[]
        {
            (@"C:\Program Files\Foo\foo.exe,0", @"C:\Program Files\Foo\foo.exe"),
            ("\"C:\\x y\\a.exe\" /S", @"C:\x y\a.exe"),
            (@"C:\Tools\b.exe --uninstall", @"C:\Tools\b.exe"),
            ("MsiExec.exe /X{1}", null)
        };
        var cmdWrong = paths.Where(p => SoftwareUsageService.CommandPath(p.Item1) != p.Item2).Select(p => p.Item1).ToList();
        DfCheck(area, cmdWrong.Count == 0, cmdWrong.Count == 0 ? "command lines and \"path,icon\" values give their program path" : "wrong path for: " + string.Join(" | ", cmdWrong));
    }

    private static void UsageLive(SystemProfile profile, bool elevated)
    {
        const string area = "Usage · live";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var snap = SoftwareUsageService.Read();
        Info(area, $"read in {sw.ElapsedMilliseconds} ms: {snap.Records.Count:N0} record(s) · {snap.SourcesText}" +
                   (snap.PrefetchOldest is DateTime o ? $" · Prefetch reaches back to {Fmt.Date(o)}" : ""));
        foreach (var (name, note) in new[] { ("Prefetch", snap.PrefetchNote), ("BAM", snap.BamNote), ("UserAssist", snap.UserAssistNote) })
            if (note.Length > 0) Info(area, name + ": " + note);

        if (elevated)
        {
            DfCheck(area, snap.PrefetchRead && snap.Records.Any(r => r.Source == UsageSource.Prefetch),
                $"elevated: Prefetch read ({snap.PrefetchFiles} parsed, {snap.PrefetchUnreadable} unreadable, {snap.Records.Count(r => r.Source == UsageSource.Prefetch)} mapped to a drive path)");
            if (snap.PrefetchFiles > 0) DfCheck(area, snap.PrefetchUnreadable * 10 < snap.PrefetchFiles + snap.PrefetchUnreadable, "at most one Prefetch file in ten is unreadable");
            DfCheck(area, snap.BamRead, "elevated: Background Activity Moderator read" + (snap.BamNote.Length > 0 ? " (" + snap.BamNote + ")" : ""));
        }
        else
        {
            DfCheck(area, !snap.PrefetchRead && snap.PrefetchNote.Contains("administrator"), "not elevated: Prefetch is skipped and says it needs administrator rights");
            Skip(area, "Prefetch and BAM parsing on real files needs administrator rights; run --selftest elevated to cover them");
        }
        DfCheck(area, snap.UserAssistRead, $"UserAssist read for {snap.UserAssistUsers} account(s)");
        DfCheck(area, snap.Records.All(r => r.LastRun <= DateTime.Now.AddDays(2)), "no record is dated in the future");

        var items = profile["software"]?.Cards.Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows).Select(r => r.Tag).OfType<SoftwareItem>().Distinct().ToList() ?? new();
        var missing = items.Count(i => i.Usage is null);
        DfCheck(area, items.Count > 0 && missing == 0, $"{items.Count} application(s) carry a usage verdict ({missing} without)");
        var byState = items.Where(i => i.Usage is not null).GroupBy(i => i.Usage!.State).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}");
        Info(area, "verdicts: " + string.Join(", ", byState));
        foreach (var i in items.Where(i => i.Usage?.State == UsageState.Used).OrderByDescending(i => i.Usage!.LastUsed).Take(6))
            Info(area, $"{i.Name} → {Fmt.DateTime(i.Usage!.LastUsed)} · {i.Usage.Latest?.FileName} · {i.Usage.Latest?.Source}");
        foreach (var i in items.Where(i => i.Usage?.State == UsageState.NotSeen).Take(6))
            Info(area, $"{i.Name} → not seen · {string.Join("; ", i.Usage!.Folders)}");

        var table = profile["software"]?.Cards.FirstOrDefault(c => c.Title == "Installed applications")?.Table;
        DfCheck(area, table is not null && table.Columns.Contains("Last used"), "the Installed applications table has a Last used column");
    }
}
