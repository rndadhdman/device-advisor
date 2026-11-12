using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services;

/// <summary>
/// When each installed application was last used, read from the three records Windows keeps of programs running:
///
/// <list type="bullet">
/// <item><b>Prefetch</b> (<c>C:\Windows\Prefetch\*.pf</c>, administrator): one file per program with its full path,
/// its last eight run times and a run count. Windows 10 and 11 store them Xpress-Huffman compressed behind a
/// <c>MAM</c> header, undone with <c>RtlDecompressBufferEx</c>. Up to 1,024 programs, least recently run evicted
/// first, so the oldest entry says how far back a "not seen" verdict can reach.</item>
/// <item><b>Background Activity Moderator</b> (<c>HKLM\SYSTEM\…\bam\State\UserSettings\&lt;SID&gt;</c>,
/// administrator): per account, the NT path of each program and the last time it ran.</item>
/// <item><b>UserAssist</b> (<c>HKCU\…\Explorer\UserAssist\{GUID}\Count</c>, any user): ROT13-named counters of what
/// was started from Start, the taskbar, the desktop or Explorer, with a run count and the last time.</item>
/// </list>
///
/// A record is tied to an application when its program sits in a folder the application's uninstall entry names
/// (install location, display icon, uninstaller) or, for a Store app, in its package. Uninstallers, updaters, setup
/// and crash handlers do not count as using an application. Everything here only reads; nothing is changed.
/// </summary>
public static class SoftwareUsageService
{
    /// <summary>Applications idle this long or longer are listed as candidates to remove.</summary>
    public const int IdleThresholdDays = 180;

    public static string PrefetchFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Prefetch");

    // ================================================================== reading the records
    /// <summary>Reads every source it can. Never throws: a source that fails says why in its note.</summary>
    public static UsageSnapshot Read()
    {
        var snap = new UsageSnapshot();
        VolumePathMapper mapper;
        try
        {
            mapper = new VolumePathMapper();
        }
        catch (Exception ex)
        {
            Log.Warn("usage", "Volume map failed: " + ex.Message);
            mapper = VolumePathMapper.Empty;
        }
        Guard("Prefetch", () => ReadPrefetch(snap, mapper), n => snap.PrefetchNote = n);
        Guard("BAM", () => ReadBam(snap, mapper), n => snap.BamNote = n);
        Guard("UserAssist", () => ReadUserAssist(snap), n => snap.UserAssistNote = n);
        Log.Debug("usage", $"Usage records: {snap.Records.Count} · {snap.SourcesText}" +
                           (snap.PrefetchNote.Length > 0 ? " · Prefetch: " + snap.PrefetchNote : "") +
                           (snap.BamNote.Length > 0 ? " · BAM: " + snap.BamNote : ""));
        return snap;
    }

    private static void Guard(string what, Action read, Action<string> note)
    {
        try
        {
            read();
        }
        catch (Exception ex)
        {
            note(ex.Message);
            Log.Warn("usage", $"{what} could not be read: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ Prefetch
    private static void ReadPrefetch(UsageSnapshot snap, VolumePathMapper mapper)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(PrefetchFolder, "*.pf");
        }
        catch (UnauthorizedAccessException)
        {
            snap.PrefetchNote = "Needs administrator rights";
            return;
        }
        catch (DirectoryNotFoundException)
        {
            snap.PrefetchNote = "There is no Prefetch folder: prefetching is turned off";
            return;
        }
        if (files.Length == 0)
        {
            snap.PrefetchNote = PrefetcherDisabled() ? "Prefetching is turned off on this PC" : "The Prefetch folder is empty (it was cleared recently)";
            return;
        }

        DateTime? oldest = null;
        foreach (var file in files)
        {
            PrefetchInfo? info = null;
            try
            {
                info = ParsePrefetch(ReadShared(file));
            }
            catch
            {
            }
            if (info is null || info.LastRunsUtc.Count == 0)
            {
                snap.PrefetchUnreadable++;
                continue;
            }
            snap.PrefetchFiles++;
            var last = info.LastRunsUtc.Max().ToLocalTime();
            if (oldest is null || last < oldest) oldest = last;
            var path = info.ExePath is null ? null : mapper.ToDosPath(info.ExePath);
            if (path is null) continue;
            snap.Records.Add(new UsageRecord(path, last, info.RunCount > 0 ? info.RunCount : null, UsageSource.Prefetch, ""));
        }
        snap.PrefetchOldest = oldest;
        snap.PrefetchRead = snap.PrefetchFiles > 0;
        if (!snap.PrefetchRead) snap.PrefetchNote = $"None of the {files.Length} Prefetch files could be read";
        else if (snap.PrefetchUnreadable > 0) snap.PrefetchNote = $"{snap.PrefetchUnreadable} of {files.Length} files could not be read";
    }

    private static byte[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > 16 * 1024 * 1024) throw new IOException("too large for a Prefetch file");
        var buffer = new byte[fs.Length];
        fs.ReadExactly(buffer);
        return buffer;
    }

    private static bool PrefetcherDisabled() =>
        Reg.GetInt(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters", "EnablePrefetcher") == 0;

    internal sealed record PrefetchInfo(int Version, string ExeName, string? ExePath, IReadOnlyList<DateTime> LastRunsUtc, int RunCount, IReadOnlyList<string> Files);

    private const uint SccaSignature = 0x41434353; // "SCCA"

    /// <summary>
    /// Parses a Prefetch file, compressed (Windows 10/11 <c>MAM</c>) or not (Windows 7/8, and the decompressed
    /// buffer). Versions 17 (XP), 23 (7), 26 (8.1) and 30/31 (10/11). Returns null for anything else.
    /// </summary>
    internal static PrefetchInfo? ParsePrefetch(byte[] raw)
    {
        var data = raw;
        if (raw.Length >= 8 && raw[0] == (byte)'M' && raw[1] == (byte)'A' && raw[2] == (byte)'M')
        {
            // MAM + format byte (0x04 Xpress Huffman); the high bit means a CRC32 follows the size.
            var format = (ushort)(raw[3] & 0x7F);
            var offset = (raw[3] & 0x80) != 0 ? 12 : 8;
            var size = BitConverter.ToUInt32(raw, 4);
            if (size < 0x100 || size > 64 * 1024 * 1024 || raw.Length <= offset) return null;
            data = Decompress(format, raw.AsSpan(offset).ToArray(), (int)size);
            if (data is null) return null;
        }
        if (data.Length < 0x100 || BitConverter.ToUInt32(data, 4) != SccaSignature) return null;

        var version = (int)BitConverter.ToUInt32(data, 0);
        var exe = Utf16Z(data, 0x10, 60);
        var times = new List<DateTime>();
        int count;
        switch (version)
        {
            case 17:
                AddTime(data, 0x78, times);
                count = BitConverter.ToInt32(data, 0x90);
                break;
            case 23:
                AddTime(data, 0x80, times);
                count = BitConverter.ToInt32(data, 0x98);
                break;
            case 26:
                for (var i = 0; i < 8; i++) AddTime(data, 0x80 + i * 8, times);
                count = BitConverter.ToInt32(data, 0xD0);
                break;
            case 30:
            case 31:
                for (var i = 0; i < 8; i++) AddTime(data, 0x80 + i * 8, times);
                // Two layouts share version 30: the file-metrics array starts at 0x130 in the first, 0x128 in the second.
                count = BitConverter.ToInt32(data, BitConverter.ToUInt32(data, 0x54) == 0x130 ? 0xD0 : 0xC8);
                break;
            default:
                return null;
        }
        if (count < 0 || count > 10_000_000) count = 0;

        var files = new List<string>();
        var strOffset = BitConverter.ToUInt32(data, 0x64);
        var strSize = BitConverter.ToUInt32(data, 0x68);
        if (strOffset > 0 && strOffset < data.Length && strSize > 0)
        {
            var end = (int)Math.Min(data.Length, (long)strOffset + strSize);
            var start = (int)strOffset;
            for (var i = start; i + 1 < end; i += 2)
            {
                if (data[i] != 0 || data[i + 1] != 0) continue;
                if (i > start) files.Add(Encoding.Unicode.GetString(data, start, i - start));
                start = i + 2;
            }
        }

        // The header holds the name only (up to 29 characters); the full path is the matching entry in the file list.
        string? exePath = null;
        if (exe.Length > 0)
        {
            exePath = files.FirstOrDefault(f => f.EndsWith("\\" + exe, StringComparison.OrdinalIgnoreCase))
                      ?? files.FirstOrDefault(f => f.EndsWith(".EXE", StringComparison.OrdinalIgnoreCase) &&
                                                   Path.GetFileName(f).StartsWith(exe, StringComparison.OrdinalIgnoreCase));
        }
        return new PrefetchInfo(version, exe, exePath, times, count, files);
    }

    private static void AddTime(byte[] data, int offset, List<DateTime> times)
    {
        if (TryFileTime(BitConverter.ToInt64(data, offset), out var utc)) times.Add(utc);
    }

    private static bool TryFileTime(long ft, out DateTime utc)
    {
        utc = default;
        if (ft <= 0) return false;
        try
        {
            utc = DateTime.FromFileTimeUtc(ft);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
        return utc.Year >= 2000 && utc <= DateTime.UtcNow.AddDays(2);
    }

    private static string Utf16Z(byte[] data, int offset, int maxBytes)
    {
        var len = 0;
        while (len + 1 < maxBytes && offset + len + 1 < data.Length && (data[offset + len] != 0 || data[offset + len + 1] != 0)) len += 2;
        return Encoding.Unicode.GetString(data, offset, len);
    }

    internal const ushort CompressionFormatXpressHuff = 4;

    internal static byte[]? Decompress(ushort format, byte[] compressed, int size)
    {
        if (RtlGetCompressionWorkSpaceSize(format, out var bufferWs, out var fragmentWs) != 0) return null;
        var work = new byte[Math.Max(bufferWs, fragmentWs)];
        var output = new byte[size];
        var status = RtlDecompressBufferEx(format, output, (uint)size, compressed, (uint)compressed.Length, out var final, work);
        if (status != 0 || final == 0) return null;
        return final == size ? output : output.AsSpan(0, (int)final).ToArray();
    }

    /// <summary>The inverse, for the self-test: wraps <paramref name="data"/> the way Windows 10 writes a Prefetch file.</summary>
    internal static byte[]? CompressAsPrefetch(byte[] data)
    {
        if (RtlGetCompressionWorkSpaceSize(CompressionFormatXpressHuff, out var bufferWs, out _) != 0) return null;
        var work = new byte[bufferWs];
        var output = new byte[data.Length + 8192];
        if (RtlCompressBuffer(CompressionFormatXpressHuff, data, (uint)data.Length, output, (uint)output.Length, 4096, out var final, work) != 0) return null;
        var file = new byte[8 + final];
        file[0] = (byte)'M';
        file[1] = (byte)'A';
        file[2] = (byte)'M';
        file[3] = 0x04;
        BitConverter.GetBytes((uint)data.Length).CopyTo(file, 4);
        Array.Copy(output, 0, file, 8, final);
        return file;
    }

    [DllImport("ntdll.dll")]
    private static extern int RtlGetCompressionWorkSpaceSize(ushort format, out uint bufferWorkSpaceSize, out uint fragmentWorkSpaceSize);

    [DllImport("ntdll.dll")]
    private static extern int RtlDecompressBufferEx(ushort format, byte[] uncompressed, uint uncompressedSize, byte[] compressed, uint compressedSize, out uint finalSize, byte[] workSpace);

    [DllImport("ntdll.dll")]
    private static extern int RtlCompressBuffer(ushort format, byte[] uncompressed, uint uncompressedSize, byte[] compressed, uint compressedSize, uint chunkSize, out uint finalSize, byte[] workSpace);

    // ------------------------------------------------------------------ Background Activity Moderator
    private static readonly string[] BamRoots =
    {
        @"SYSTEM\CurrentControlSet\Services\bam\State\UserSettings", // Windows 10 1809 and later
        @"SYSTEM\CurrentControlSet\Services\bam\UserSettings"
    };

    private static void ReadBam(UsageSnapshot snap, VolumePathMapper mapper)
    {
        var denied = false;
        foreach (var path in BamRoots)
        {
            RegistryKey? root;
            try
            {
                root = Registry.LocalMachine.OpenSubKey(path);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
            {
                denied = true;
                continue;
            }
            if (root is null) continue;
            using (root)
            {
                foreach (var sid in root.GetSubKeyNames())
                {
                    try
                    {
                        using var k = root.OpenSubKey(sid);
                        if (k is null) continue;
                        var user = AccountName(sid);
                        var any = false;
                        foreach (var name in k.GetValueNames())
                        {
                            if (k.GetValue(name) is not byte[] b || b.Length < 8) continue;
                            if (!TryFileTime(BitConverter.ToInt64(b, 0), out var utc)) continue;
                            var target = name.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) ? mapper.ToDosPath(name) : name;
                            if (string.IsNullOrEmpty(target)) continue;
                            snap.Records.Add(new UsageRecord(target, utc.ToLocalTime(), null, UsageSource.Bam, user));
                            any = true;
                        }
                        if (any) snap.BamUsers++;
                    }
                    catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
                    {
                        denied = true;
                    }
                }
            }
            snap.BamRead = snap.BamUsers > 0;
            if (!snap.BamRead) snap.BamNote = denied ? "Needs administrator rights" : "It holds no records";
            return;
        }
        snap.BamNote = denied ? "Needs administrator rights" : "Not present on this version of Windows";
    }

    // ------------------------------------------------------------------ UserAssist
    private const string UserAssistPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";

    private static void ReadUserAssist(UsageSnapshot snap)
    {
        var current = WindowsIdentity.GetCurrent();
        var currentSid = current.User?.Value ?? "";
        var currentProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var hives = new List<(RegistryKey key, string user, string? profile, bool owned)> { (Registry.CurrentUser, current.Name, currentProfile, false) };

        // Other accounts that are signed in have their hive loaded under HKEY_USERS (readable as administrator).
        try
        {
            foreach (var sid in Registry.Users.GetSubKeyNames())
            {
                if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase) || sid == currentSid) continue;
                try
                {
                    var k = Registry.Users.OpenSubKey(sid);
                    if (k is not null) hives.Add((k, AccountName(sid), ProfilePath(sid), true));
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
            foreach (var (key, user, profile, owned) in hives)
            {
                try
                {
                    var added = ReadUserAssistHive(key, user, profile, currentProfile, snap.Records);
                    if (added > 0) snap.UserAssistUsers++;
                }
                catch
                {
                }
            }
        }
        finally
        {
            foreach (var h in hives.Where(h => h.owned)) h.key.Dispose();
        }
        snap.UserAssistRead = snap.UserAssistUsers > 0;
        if (!snap.UserAssistRead) snap.UserAssistNote = "No UserAssist records (Explorer's program tracking may be turned off)";
    }

    private static int ReadUserAssistHive(RegistryKey hive, string user, string? profile, string currentProfile, List<UsageRecord> into)
    {
        using var root = hive.OpenSubKey(UserAssistPath);
        if (root is null) return 0;
        var added = 0;
        foreach (var guid in root.GetSubKeyNames())
        {
            using var count = root.OpenSubKey(guid + @"\Count");
            if (count is null) continue;
            foreach (var name in count.GetValueNames())
            {
                if (count.GetValue(name) is not byte[] data) continue;
                var parsed = ParseUserAssistValue(data);
                if (parsed is null) continue;
                var resolved = ResolveUserAssistName(Rot13(name));
                if (resolved is null) continue;
                if (profile is not null && !string.Equals(profile, currentProfile, StringComparison.OrdinalIgnoreCase) &&
                    resolved.StartsWith(currentProfile + "\\", StringComparison.OrdinalIgnoreCase))
                    resolved = profile + resolved[currentProfile.Length..]; // a profile-relative known folder, resolved for this account
                var program = ClassifyUserAssist(resolved, ShortcutReader.Read, AppIdShortcuts.Value);
                if (program is null) continue;
                into.Add(new UsageRecord(program.Value.target, parsed.Value.lastRunUtc.ToLocalTime(), parsed.Value.count > 0 ? parsed.Value.count : null,
                    UsageSource.UserAssist, user, program.Value.via));
                added++;
            }
        }
        return added;
    }

    /// <summary>
    /// What a resolved UserAssist name stands for: a program path as it is; a Store app id as it is; a shortcut
    /// (".lnk") as the program it points at; and a desktop app id ("MSEdge", "Microsoft.Office.OUTLOOK.EXE.15") as
    /// the program of the Start menu or taskbar shortcut that carries that id. Null when it cannot be tied to a program.
    /// </summary>
    internal static (string target, string? via)? ClassifyUserAssist(string resolved, Func<string, (string? target, string? appId)> readShortcut,
        IReadOnlyDictionary<string, (string target, string shortcut)> appIds)
    {
        if (resolved.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsDrivePath(resolved)) return null;
            var target = readShortcut(resolved).target;
            return target is not null && IsDrivePath(target) && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? (target, resolved) : null;
        }
        if (IsDrivePath(resolved)) return (resolved, null);
        if (IsStoreAppId(resolved)) return (resolved, null);
        return appIds.TryGetValue(resolved, out var hit) ? (hit.target, hit.shortcut) : null;
    }

    private static bool IsDrivePath(string s) => s.Length > 3 && s[1] == ':' && s[2] == '\\';

    private static bool IsStoreAppId(string s)
    {
        var bang = s.IndexOf('!');
        return bang > 0 && s.LastIndexOf('_', bang) > 0;
    }

    /// <summary>App id → program, from every Start menu, desktop and pinned-taskbar shortcut that carries an app id.</summary>
    private static readonly Lazy<IReadOnlyDictionary<string, (string target, string shortcut)>> AppIdShortcuts = new(BuildAppIdShortcuts);

    internal static int AppIdShortcutCount => AppIdShortcuts.Value.Count;

    private static IReadOnlyDictionary<string, (string target, string shortcut)> BuildAppIdShortcuts()
    {
        var map = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var folders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(appData, @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"),
            Path.Combine(appData, @"Microsoft\Internet Explorer\Quick Launch\User Pinned\StartMenu")
        };
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var read = 0;
        foreach (var folder in folders.Where(f => f.Length > 0 && Directory.Exists(f)))
        {
            foreach (var lnk in Directory.EnumerateFiles(folder, "*.lnk", options))
            {
                if (++read > 2000) break;
                var (target, appId) = ShortcutReader.Read(lnk);
                if (string.IsNullOrEmpty(appId) || target is null || !IsDrivePath(target)) continue;
                map.TryAdd(appId, (target, lnk));
            }
        }
        Log.Debug("usage", $"Shortcut app ids: {map.Count} from {read} shortcut(s)");
        return map;
    }

    /// <summary>Reads a shortcut's target and its app id (System.AppUserModel.ID) through the shell's own ShellLink object.</summary>
    internal static class ShortcutReader
    {
        private static readonly Guid ShellLinkClsid = new("00021401-0000-0000-C000-000000000046");
        private static readonly Guid AppUserModelFmtid = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        private const uint SlgpRawPath = 0x4;
        private const ushort VtLpwstr = 31;

        public static (string? target, string? appId) Read(string lnk)
        {
            object? link = null;
            try
            {
                var type = Type.GetTypeFromCLSID(ShellLinkClsid);
                if (type is null) return (null, null);
                link = Activator.CreateInstance(type);
                if (link is null) return (null, null);
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(lnk, 0);
                var sb = new StringBuilder(1024);
                ((IShellLinkW)link).GetPath(sb, sb.Capacity, IntPtr.Zero, SlgpRawPath);
                var target = sb.Length > 0 ? Environment.ExpandEnvironmentVariables(sb.ToString()) : null;

                string? appId = null;
                if (link is IPropertyStore store)
                {
                    var key = new PropertyKey { FormatId = AppUserModelFmtid, PropertyId = 5 };
                    if (store.GetValue(ref key, out var value) == 0)
                    {
                        if (value.Vt == VtLpwstr && value.Pointer != IntPtr.Zero) appId = Marshal.PtrToStringUni(value.Pointer);
                        PropVariantClear(ref value);
                    }
                }
                return (target, string.IsNullOrWhiteSpace(appId) ? null : appId);
            }
            catch
            {
                return (null, null);
            }
            finally
            {
                if (link is not null && Marshal.IsComObject(link)) Marshal.ReleaseComObject(link);
            }
        }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            // Only the first method is called; the rest of the vtable is never reached.
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, IntPtr findData, uint flags);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            public Guid FormatId;
            public uint PropertyId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropVariant
        {
            public ushort Vt;
            private ushort _r1, _r2, _r3;
            public IntPtr Pointer;
            private IntPtr _second;
        }

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant value);
    }

    /// <summary>The 72-byte counter Windows 7 and later write: run count at 4, last run (FILETIME, UTC) at 60.</summary>
    internal static (int count, DateTime lastRunUtc)? ParseUserAssistValue(byte[] data)
    {
        if (data.Length < 68) return null;
        if (!TryFileTime(BitConverter.ToInt64(data, 60), out var utc)) return null;
        return (BitConverter.ToInt32(data, 4), utc);
    }

    /// <summary>
    /// A decoded UserAssist name with its known folder resolved: "{known folder GUID}\rest" becomes a drive path (of
    /// a program or a shortcut); drive paths and app ids ("Family_publisherid!App", "MSEdge") are kept as they are.
    /// Explorer's own bookkeeping entries, and a known folder this PC does not have, come back null.
    /// </summary>
    internal static string? ResolveUserAssistName(string decoded)
    {
        if (decoded.Length == 0 || decoded.StartsWith("UEME_", StringComparison.OrdinalIgnoreCase)) return null;
        if (decoded.Length > 39 && decoded[0] == '{' && decoded[37] == '}' && Guid.TryParse(decoded[..38], out var folderId))
        {
            var folder = KnownFolder(folderId);
            return folder is null ? null : Path.Combine(folder, decoded[38..].TrimStart('\\'));
        }
        return decoded;
    }

    internal static string Rot13(string s)
    {
        var chars = s.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (c is >= 'a' and <= 'z') chars[i] = (char)('a' + (c - 'a' + 13) % 26);
            else if (c is >= 'A' and <= 'Z') chars[i] = (char)('A' + (c - 'A' + 13) % 26);
        }
        return new string(chars);
    }

    private static readonly Dictionary<Guid, string?> KnownFolders = new();

    private static string? KnownFolder(Guid id)
    {
        lock (KnownFolders)
        {
            if (KnownFolders.TryGetValue(id, out var cached)) return cached;
            string? path = null;
            try
            {
                if (SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var p) == 0)
                {
                    path = Marshal.PtrToStringUni(p);
                    Marshal.FreeCoTaskMem(p);
                }
            }
            catch
            {
            }
            KnownFolders[id] = path;
            return path;
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    private static string AccountName(string sid)
    {
        try
        {
            return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
        }
        catch
        {
            return sid;
        }
    }

    private static string? ProfilePath(string sid)
    {
        var p = Reg.GetString(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid, "ProfileImagePath");
        return string.IsNullOrEmpty(p) ? null : Environment.ExpandEnvironmentVariables(p).TrimEnd('\\');
    }

    // ================================================================== tying records to applications
    /// <summary>Works out every application's usage. Folders are checked for programs only when nothing matched.</summary>
    public static void Apply(UsageSnapshot snap, IEnumerable<SoftwareItem> items)
    {
        var paths = snap.Records.Where(CountsAsUse).ToList();
        var ids = snap.Records.Where(r => !r.IsPath).ToList();
        foreach (var s in items)
        {
            try
            {
                s.Usage = Resolve(s, snap, paths, ids, HasPrograms, Directory.Exists);
            }
            catch (Exception ex)
            {
                s.Usage = new SoftwareUsage { State = UsageState.Unknown, Note = "Its usage could not be worked out: " + ex.Message };
            }
        }
    }

    internal static SoftwareUsage Resolve(SoftwareItem s, UsageSnapshot snap, Func<string, bool> hasPrograms, Func<string, bool> folderExists) =>
        Resolve(s, snap, snap.Records.Where(CountsAsUse).ToList(), snap.Records.Where(r => !r.IsPath).ToList(), hasPrograms, folderExists);

    /// <summary>
    /// A program path that says the application was used. An uninstaller or updater running does not, except when
    /// it was started from the application's own shortcut: some launch through one (Squirrel apps' Update.exe).
    /// </summary>
    private static bool CountsAsUse(UsageRecord r) => r.IsPath && (r.Via is not null || !IsIgnoredProgram(r.FileName));

    private static SoftwareUsage Resolve(SoftwareItem s, UsageSnapshot snap, List<UsageRecord> paths, List<UsageRecord> ids,
        Func<string, bool> hasPrograms, Func<string, bool> folderExists)
    {
        var folders = CandidateFolders(s);
        var family = s.IsStoreApp ? PackageFamily(s.PackageFullName) : null;

        var matches = new List<UsageRecord>();
        foreach (var r in paths)
            if (folders.Any(f => IsUnder(r.Target, f)) || (family is not null && IsInPackage(r.Target, family)))
                matches.Add(r);
        if (family is not null)
            foreach (var r in ids)
                if (r.Target.Equals(family, StringComparison.OrdinalIgnoreCase) || r.Target.StartsWith(family + "!", StringComparison.OrdinalIgnoreCase))
                    matches.Add(r);

        var records = matches
            .GroupBy(r => (r.Target.ToUpperInvariant(), r.Source))
            .Select(g => g.OrderByDescending(x => x.LastRun).First())
            .OrderByDescending(r => r.LastRun)
            .ToList();

        if (records.Count > 0)
        {
            var latest = records[0];
            return new SoftwareUsage
            {
                State = UsageState.Used,
                LastUsed = latest.LastRun,
                Latest = latest,
                Records = records,
                Folders = folders,
                IdleDays = Math.Max(0, (int)(snap.ReadAt - latest.LastRun).TotalDays),
                Note = $"{latest.FileName} last ran on {Fmt.DateTime(latest.LastRun)}, according to {SourceName(latest.Source)}."
            };
        }

        if (folders.Count == 0 && family is null)
            return new SoftwareUsage { State = UsageState.Unknown, Note = "Its uninstall entry names no install folder, so its programs cannot be recognised." };
        var existing = folders.Where(folderExists).ToList();
        if (existing.Count == 0)
            return new SoftwareUsage { State = UsageState.Unknown, Folders = folders, Note = "The folder its uninstall entry names is no longer there; the entry may be left over from an earlier uninstall." };
        if (!existing.Any(hasPrograms))
            return new SoftwareUsage { State = UsageState.NoPrograms, Folders = folders, Note = "Its folder holds no program you would start: it is a runtime, driver, library or add-in that other programs use." };
        if (!snap.AnyRead)
            return new SoftwareUsage { State = UsageState.Unknown, Folders = folders, Note = "None of Windows' records of programs running could be read on this PC." };
        if (snap.WindowStart is DateTime since)
            return new SoftwareUsage
            {
                State = UsageState.NotSeen,
                Folders = folders,
                IdleDays = Math.Max(0, (int)(snap.ReadAt - since).TotalDays),
                Note = $"None of its programs has run since at least {Fmt.Date(since)}, as far back as this PC's Prefetch records go."
            };
        return new SoftwareUsage
        {
            State = UsageState.NotSeen,
            Folders = folders,
            Note = "None of its programs has been started from Start, the taskbar, the desktop or Explorer. A program started any other way " +
                   "(by another program, a service or at sign-in) is only seen with administrator rights, which add Windows' Prefetch records."
        };
    }

    public static string SourceName(UsageSource source) => source switch
    {
        UsageSource.Prefetch => "Prefetch",
        UsageSource.Bam => "the Background Activity Moderator",
        _ => "UserAssist (Start, taskbar, desktop and Explorer)"
    };

    /// <summary>Programs whose running says nothing about the application being used.</summary>
    private static readonly Regex IgnoredProgram = new(
        @"^(unins\d*|.*uninst.*|.*setup.*|.*install.*|.*update.*|.*crash.*|.*bugreport.*|werfault|elevation_service|maintenanceservice)\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsIgnoredProgram(string fileName) => IgnoredProgram.IsMatch(fileName);

    /// <summary>
    /// The folders an application's programs live in: its install location, the folder of its display icon and the
    /// folder of its uninstaller (the parent, when that is an "uninstall" subfolder). Folders shared by many
    /// applications (Program Files, a profile's AppData, Windows) and installer caches never qualify.
    /// </summary>
    internal static List<string> CandidateFolders(SoftwareItem s)
    {
        var list = new List<string>();

        void Add(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return;
            string full;
            try
            {
                full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(folder.Trim().Trim('"'))).TrimEnd('\\');
            }
            catch
            {
                return;
            }
            if (full.Length < 4 || full[1] != ':' || IsShared(full)) return;
            if (!list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
        }

        var location = s.InstallLocation;
        if (location.Length > 0)
        {
            var exp = Environment.ExpandEnvironmentVariables(location.Trim().Trim('"'));
            Add(Path.HasExtension(exp) && exp.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(exp) : exp);
        }
        var icon = CommandPath(s.DisplayIcon);
        if (icon is not null) Add(Path.GetDirectoryName(icon));
        if (!s.IsStoreApp)
        {
            var uninstaller = CommandPath(s.UninstallString) ?? CommandPath(s.QuietUninstallString);
            if (uninstaller is not null && !IsSystemTool(uninstaller))
            {
                var dir = Path.GetDirectoryName(uninstaller);
                if (dir is not null && Regex.IsMatch(Path.GetFileName(dir), @"^_?(uninst(all)?|uninstaller)$", RegexOptions.IgnoreCase)) dir = Path.GetDirectoryName(dir);
                Add(dir);
            }
        }
        return list;
    }

    private static bool IsSystemTool(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The executable a command line or a "path,iconindex" value starts with, or null.</summary>
    internal static string? CommandPath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var c = Environment.ExpandEnvironmentVariables(command.Trim());
        string path;
        if (c.StartsWith('"'))
        {
            var close = c.IndexOf('"', 1);
            if (close < 0) return null;
            path = c[1..close];
        }
        else
        {
            var exe = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exe > 0) path = c[..(exe + 4)];
            else
            {
                var comma = c.LastIndexOf(',');
                path = comma > 0 && int.TryParse(c[(comma + 1)..].Trim(), out _) ? c[..comma] : c;
            }
        }
        path = path.Trim();
        return path.Length > 3 && path[1] == ':' && path[2] == '\\' ? path : null;
    }

    private static readonly Lazy<HashSet<string>> SharedFolders = new(() =>
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try
            {
                set.Add(Path.GetFullPath(p).TrimEnd('\\'));
            }
            catch
            {
            }
        }
        foreach (var f in new[]
                 {
                     Environment.SpecialFolder.Windows, Environment.SpecialFolder.System, Environment.SpecialFolder.SystemX86,
                     Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                     Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonProgramFilesX86,
                     Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.UserProfile,
                     Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData,
                     Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.CommonDesktopDirectory,
                     Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu
                 })
            Add(Environment.GetFolderPath(f));
        Add(Environment.GetEnvironmentVariable("ProgramW6432"));
        Add(Environment.GetEnvironmentVariable("CommonProgramW6432"));
        Add(Environment.GetEnvironmentVariable("PUBLIC"));
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (pf.Length > 0) Add(Path.Combine(pf, "WindowsApps"));
        return set;
    });

    /// <summary>A folder too broad to stand for one application, or one that only ever holds installers.</summary>
    internal static bool IsShared(string folder)
    {
        var f = folder.TrimEnd('\\');
        if (f.Length <= 3) return true;
        foreach (var shared in SharedFolders.Value)
            if (shared.Equals(f, StringComparison.OrdinalIgnoreCase) || shared.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase))
                return true;
        // Any account's profile, AppData and AppData\Local\Programs, not only this one's.
        if (Regex.IsMatch(f, @"^[A-Za-z]:\\Users(\\[^\\]+(\\AppData(\\(Local|Roaming|LocalLow)(\\(Programs|Microsoft|Temp))?)?)?)?$", RegexOptions.IgnoreCase)) return true;
        // Installer caches: the MSI cache, Burn's package cache, InstallShield's uninstall data, Windows' own folders.
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var under in new[] { Path.Combine(windows, "Installer"), Path.Combine(windows, "System32"), Path.Combine(windows, "SysWOW64"), Path.Combine(windows, "WinSxS") })
            if (IsUnder(f, under) || f.Equals(under, StringComparison.OrdinalIgnoreCase)) return true;
        return f.Contains(@"\Package Cache", StringComparison.OrdinalIgnoreCase) ||
               f.Contains(@"\InstallShield Installation Information", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsUnder(string path, string folder) =>
        path.Length > folder.Length + 1 && path[folder.Length] == '\\' && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>"Name_Version_Arch_ResourceId_PublisherId" → "Name_PublisherId".</summary>
    internal static string? PackageFamily(string packageFullName)
    {
        var parts = packageFullName.Split('_');
        return parts.Length >= 5 ? parts[0] + "_" + parts[^1] : null;
    }

    /// <summary>True when a path is inside any installed version of the package family (…\WindowsApps\Name_*_PublisherId\…).</summary>
    internal static bool IsInPackage(string path, string family)
    {
        var at = path.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return false;
        var start = at + @"\WindowsApps\".Length;
        var end = path.IndexOf('\\', start);
        if (end < 0) return false;
        var folder = path[start..end];
        var sep = family.LastIndexOf('_');
        var name = family[..sep];
        var publisher = family[(sep + 1)..];
        return folder.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase) && folder.EndsWith("_" + publisher, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether a folder holds a program someone would start (a Store package: whether it declares an app).</summary>
    internal static bool HasPrograms(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return false;
            var manifest = Path.Combine(folder, "AppxManifest.xml");
            if (File.Exists(manifest)) return File.ReadAllText(manifest).Contains("<Application ", StringComparison.Ordinal);
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 4,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var f in Directory.EnumerateFiles(folder, "*.exe", options))
                if (!IsIgnoredProgram(Path.GetFileName(f))) return true;
        }
        catch
        {
        }
        return false;
    }

    // ================================================================== NT paths to drive letters
    /// <summary>Turns "\Device\HarddiskVolume3\…" (BAM) and "\VOLUME{created-serial}\…" (Prefetch) into "C:\…".</summary>
    internal sealed class VolumePathMapper
    {
        private readonly Dictionary<string, string> _devices = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _serials = new(StringComparer.OrdinalIgnoreCase);

        public static readonly VolumePathMapper Empty = new(false);

        /// <summary>A map with no drives in it, for the self-test to fill with <see cref="AddForTest"/>.</summary>
        internal static VolumePathMapper ForTest() => new(false);

        public VolumePathMapper() : this(true)
        {
        }

        private VolumePathMapper(bool load)
        {
            if (!load) return;
            foreach (var d in DriveInfo.GetDrives())
            {
                var letter = d.Name[..2];
                try
                {
                    var sb = new StringBuilder(512);
                    if (QueryDosDevice(letter, sb, sb.Capacity) > 0) _devices[sb.ToString()] = letter;
                    if (GetVolumeInformation(d.Name, null, 0, out var serial, out _, out _, null, 0))
                        _serials[serial.ToString("X8")] = letter;
                }
                catch
                {
                }
            }
        }

        internal void AddForTest(string device, string serialHex, string letter)
        {
            _devices[device] = letter;
            _serials[serialHex.PadLeft(8, '0')] = letter;
        }

        public string? ToDosPath(string nt)
        {
            if (nt.Length > 2 && nt[1] == ':') return nt;
            if (nt.StartsWith(@"\VOLUME{", StringComparison.OrdinalIgnoreCase))
            {
                var close = nt.IndexOf('}');
                if (close < 0) return null;
                var inner = nt[8..close];
                var dash = inner.LastIndexOf('-');
                var serial = (dash >= 0 ? inner[(dash + 1)..] : inner).PadLeft(8, '0');
                return _serials.TryGetValue(serial, out var letter) ? letter + nt[(close + 1)..] : null;
            }
            if (nt.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            {
                var slash = nt.IndexOf('\\', 8);
                var device = slash < 0 ? nt : nt[..slash];
                return _devices.TryGetValue(device, out var letter) ? letter + (slash < 0 ? "\\" : nt[slash..]) : null;
            }
            return null;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int QueryDosDevice(string deviceName, StringBuilder targetPath, int max);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeInformation(string root, StringBuilder? volumeName, int volumeNameSize, out uint serialNumber,
            out uint maxComponentLength, out uint flags, StringBuilder? fileSystemName, int fileSystemNameSize);
    }
}
