using System.Buffers.Binary;
using System.IO;
using System.Text;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Crashes;

/// <summary>
/// Reads a Windows kernel crash dump (C:\Windows\Minidump\*.dmp, C:\Windows\MEMORY.DMP). These are not the
/// user-mode MDMP format: they open with a DUMP_HEADER ("PAGEDU64" on 64-bit Windows, "PAGEDUMP" on 32-bit) that holds
/// the bugcheck code and its four parameters, and a small dump follows it with a TRIAGE_DUMP header pointing at the
/// loaded-driver list, the string pool of driver names, the faulting thread's context, exception and stack.
///
/// Layout, cross-checked between Volatility's crash-dump vtypes, the dumplib 010 Editor template (DMPTemplate.bt),
/// ReactOS's KLDR_DATA_TABLE_ENTRY and dumpchk output of real dumps (ContextOffset 0x348, ExceptionOffset 0xF00):
///   DUMP_HEADER64 (0x2000 bytes): MachineImageType 0x30, BugCheckCode 0x38, parameters 0x40..0x58, ContextRecord 0x348,
///     Exception 0xF00, DumpType 0xF98, SystemTime 0xFA8. Triage header at 0x2000.
///   DUMP_HEADER32 (0x1000 bytes): MachineImageType 0x20, BugCheckCode 0x28, parameters 0x2C..0x38, ContextRecord 0x320,
///     Exception 0x7D0, DumpType 0xF88, SystemTime 0xFC0. Triage header at 0x1000.
///   TRIAGE_DUMP: ContextOffset 0x0C, ExceptionOffset 0x10, CallStackOffset 0x28, SizeOfCallStack 0x2C,
///     DriverListOffset 0x30, DriverCount 0x34, StringPoolOffset 0x38, StringPoolSize 0x3C, BrokenDriverOffset 0x40.
///     Every offset is from the start of the file.
///   DUMP_DRIVER_ENTRY64 (0x90): name offset 0x00, DllBase 0x38, SizeOfImage 0x48, TimeDateStamp 0x88.
///   DUMP_DRIVER_ENTRY32 (0x4C): name offset 0x00, DllBase 0x1C, SizeOfImage 0x24, TimeDateStamp 0x48.
///   DUMP_STRING: a ULONG length in characters, then that many UTF-16 characters and a terminating NUL.
/// Only those pieces are read, each one bounds-checked against the file length; a malformed file yields an error, never
/// an exception. A header that reads but a triage section that does not keeps the bugcheck code and says why.
/// </summary>
public static class CrashDumpParser
{
    public const int Header64Size = 0x2000;
    public const int Header32Size = 0x1000;
    public const int Driver64Size = 0x90;
    public const int Driver32Size = 0x4C;
    public const int TriageHeaderSize = 0x48;
    public const int MaxDrivers = 2048;
    public const int MaxNameChars = 260;
    public const int MaxStackBytes = 0x10000;

    public const uint DumpTypeTriage = 4;

    /// <summary>Parses a dump file without ever throwing. headerOnly reads the DUMP_HEADER and nothing after it.</summary>
    public static DumpInfo? Parse(string path, bool headerOnly, out string? error)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
            return Parse(fs, headerOnly, out error);
        }
        catch (UnauthorizedAccessException)
        {
            error = "Reading crash dumps needs administrator rights.";
            return null;
        }
        catch (FileNotFoundException)
        {
            error = "The dump file is no longer there.";
            return null;
        }
        catch (Exception ex)
        {
            error = "The dump could not be opened: " + ex.Message;
            return null;
        }
    }

    public static DumpInfo? Parse(Stream s, bool headerOnly, out string? error)
    {
        try
        {
            return ParseCore(s, headerOnly, out error);
        }
        catch (Exception ex)
        {
            error = "The dump could not be read: " + ex.Message;
            return null;
        }
    }

    private static DumpInfo? ParseCore(Stream s, bool headerOnly, out string? error)
    {
        error = null;
        var length = s.Length;
        var magic = ReadAt(s, 0, 8);
        if (magic is null)
        {
            error = "The file is too short to be a crash dump.";
            return null;
        }
        var sig = Encoding.ASCII.GetString(magic);
        if (sig.StartsWith("MDMP", StringComparison.Ordinal))
        {
            error = "This is an application (user-mode) dump, not a Windows crash dump.";
            return null;
        }
        bool is64;
        if (sig == "PAGEDU64") is64 = true;
        else if (sig == "PAGEDUMP") is64 = false;
        else
        {
            error = "The file does not start with a crash dump header (PAGEDU64 or PAGEDUMP).";
            return null;
        }

        var headerSize = is64 ? Header64Size : Header32Size;
        var h = ReadAt(s, 0, headerSize);
        if (h is null)
        {
            error = $"The dump header is cut short ({length:N0} of {headerSize:N0} bytes).";
            return null;
        }

        var info = new DumpInfo { Is64Bit = is64, FileSize = length };
        info.MajorVersion = U32(h, 0x08);
        info.MinorVersion = U32(h, 0x0C);
        if (is64)
        {
            info.MachineType = U32(h, 0x30);
            info.BugCheckCode = U32(h, 0x38);
            for (var i = 0; i < 4; i++) info.Parameters[i] = U64(h, 0x40 + 8 * i);
            info.DumpType = U32(h, 0xF98);
            info.CrashTimeUtc = FileTime(U64(h, 0xFA8));
            info.ExceptionCode = U32(h, 0xF00);
            info.ExceptionAddress = U64(h, 0xF00 + 0x10);
            info.ContextIp = ContextIp(h, 0x348, info.MachineType, is64);
        }
        else
        {
            info.MachineType = U32(h, 0x20);
            info.BugCheckCode = U32(h, 0x28);
            for (var i = 0; i < 4; i++) info.Parameters[i] = U32(h, 0x2C + 4 * i);
            info.DumpType = U32(h, 0xF88);
            info.CrashTimeUtc = FileTime(U64(h, 0xFC0));
            info.ExceptionCode = U32(h, 0x7D0);
            info.ExceptionAddress = U32(h, 0x7D0 + 0x0C);
            info.ContextIp = ContextIp(h, 0x320, info.MachineType, is64);
        }

        if (headerOnly) return info;
        if (info.DumpType != DumpTypeTriage)
        {
            info.TriageError = info.DumpTypeText + ": only the header is read; a full or kernel dump needs a debugger to name the driver.";
            return info;
        }
        info.TriageError = ReadTriage(s, info, headerSize);
        info.HasTriage = info.TriageError is null;
        return info;
    }

    /// <summary>Reads the TRIAGE_DUMP section. Returns why it could not be read, or null.</summary>
    private static string? ReadTriage(Stream s, DumpInfo info, int at)
    {
        var length = s.Length;
        var t = ReadAt(s, at, TriageHeaderSize + 8);
        if (t is null) return "The triage section is missing or cut short.";

        var contextOffset = U32(t, 0x0C);
        var exceptionOffset = U32(t, 0x10);
        var callStackOffset = U32(t, 0x28);
        var sizeOfCallStack = U32(t, 0x2C);
        var driverListOffset = U32(t, 0x30);
        var driverCount = U32(t, 0x34);
        var stringPoolOffset = U32(t, 0x38);
        var stringPoolSize = U32(t, 0x3C);
        var brokenDriverOffset = U32(t, 0x40);

        // Context and exception of the faulting thread: optional, each read only if it fits.
        var ctxSize = info.Is64Bit ? 0x110 : 0xC8;
        if (contextOffset != 0 && ReadAt(s, contextOffset, ctxSize) is { } ctx)
        {
            var ip = ContextIp(ctx, 0, info.MachineType, info.Is64Bit);
            if (ip != 0) info.ContextIp = ip;
        }
        if (exceptionOffset != 0 && ReadAt(s, exceptionOffset, info.Is64Bit ? 0x18 : 0x10) is { } ex)
        {
            info.ExceptionCode = U32(ex, 0);
            info.ExceptionAddress = info.Is64Bit ? U64(ex, 0x10) : U32(ex, 0x0C);
        }

        // The driver list.
        if (driverCount > MaxDrivers) return $"The triage header claims {driverCount:N0} drivers, which is not plausible; the file is damaged.";
        var entrySize = info.Is64Bit ? Driver64Size : Driver32Size;
        if (driverCount > 0)
        {
            if (driverListOffset < at || driverListOffset + (long)driverCount * entrySize > length)
                return "The driver list points outside the file; the file is damaged or cut short.";
            var list = ReadAt(s, driverListOffset, (int)(driverCount * entrySize));
            if (list is null) return "The driver list could not be read.";
            var pool = stringPoolSize > 0 && stringPoolOffset >= at && stringPoolOffset + (long)stringPoolSize <= length
                ? (Offset: (long)stringPoolOffset, Size: (long)stringPoolSize)
                : (Offset: (long)at, Size: length - at);
            for (var i = 0; i < driverCount; i++)
            {
                var e = i * entrySize;
                var nameOffset = U32(list, e);
                var m = new DumpModule
                {
                    Base = info.Is64Bit ? U64(list, e + 0x38) : U32(list, e + 0x1C),
                    Size = U32(list, e + (info.Is64Bit ? 0x48 : 0x24)),
                    TimeDateStamp = U32(list, e + (info.Is64Bit ? 0x88 : 0x48)),
                    Name = nameOffset >= pool.Offset && nameOffset < pool.Offset + pool.Size ? ReadDumpString(s, nameOffset) ?? "" : ""
                };
                if (m.Name.Length == 0) m.Name = "(unnamed driver " + (i + 1) + ")";
                info.Modules.Add(m);
            }
        }

        // The driver the triage header names: an entry in the list, or a name in the string pool.
        if (brokenDriverOffset != 0)
        {
            var rel = (long)brokenDriverOffset - driverListOffset;
            if (driverCount > 0 && rel >= 0 && rel % entrySize == 0 && rel / entrySize < driverCount)
                info.BrokenDriver = info.Modules[(int)(rel / entrySize)].Name;
            else if (ReadDumpString(s, brokenDriverOffset) is { } named && LooksLikeModule(named))
                info.BrokenDriver = named;
        }

        // The faulting thread's stack, as pointer-sized values.
        if (callStackOffset != 0 && sizeOfCallStack > 0)
        {
            var size = (int)Math.Min(sizeOfCallStack, (uint)MaxStackBytes);
            var ptr = info.Is64Bit ? 8 : 4;
            size -= size % ptr;
            if (size > 0 && ReadAt(s, callStackOffset, size) is { } stack)
                for (var o = 0; o + ptr <= stack.Length; o += ptr)
                    info.Stack.Add(info.Is64Bit ? U64(stack, o) : U32(stack, o));
        }
        return null;
    }

    /// <summary>The instruction pointer in a CONTEXT record for the dump's processor.</summary>
    private static ulong ContextIp(byte[] b, int at, uint machine, bool is64)
    {
        if (!is64) return Fits(b, at + 0xB8, 4) ? U32(b, at + 0xB8) : 0;
        if (machine == 0xAA64) return Fits(b, at + 0x108, 8) ? U64(b, at + 0x108) : 0; // ARM64 CONTEXT.Pc
        return Fits(b, at + 0xF8, 8) ? U64(b, at + 0xF8) : 0;                          // AMD64 CONTEXT.Rip
    }

    /// <summary>Reads a DUMP_STRING (ULONG character count, UTF-16 text). Null when it does not fit or is not text.</summary>
    internal static string? ReadDumpString(Stream s, long offset)
    {
        var len = ReadAt(s, offset, 4);
        if (len is null) return null;
        var chars = U32(len, 0);
        if (chars == 0 || chars > 32768) return null;
        var take = (int)Math.Min(chars, (uint)MaxNameChars);
        var avail = s.Length - (offset + 4);
        if (avail < 2) return null;
        take = (int)Math.Min(take, avail / 2);
        var raw = ReadAt(s, offset + 4, take * 2);
        if (raw is null) return null;
        var text = Encoding.Unicode.GetString(raw);
        var nul = text.IndexOf('\0');
        if (nul >= 0) text = text[..nul];
        if (text.Length == 0 || text.Any(c => char.IsControl(c))) return null;
        var slash = text.LastIndexOf('\\');
        return (slash >= 0 ? text[(slash + 1)..] : text).Trim();
    }

    private static bool LooksLikeModule(string name) =>
        name.EndsWith(".sys", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads exactly count bytes at offset, or null when any of them lies outside the stream.</summary>
    internal static byte[]? ReadAt(Stream s, long offset, int count)
    {
        if (offset < 0 || count < 0 || offset > s.Length || s.Length - offset < count) return null;
        var buffer = new byte[count];
        s.Seek(offset, SeekOrigin.Begin);
        var read = 0;
        while (read < count)
        {
            var n = s.Read(buffer, read, count - read);
            if (n <= 0) return null;
            read += n;
        }
        return buffer;
    }

    private static bool Fits(byte[] b, int at, int size) => at >= 0 && at + size <= b.Length;
    private static uint U32(byte[] b, int at) => Fits(b, at, 4) ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at)) : 0;
    private static ulong U64(byte[] b, int at) => Fits(b, at, 8) ? BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(at)) : 0;

    /// <summary>A FILETIME as UTC, or null when it is not a plausible crash time.</summary>
    private static DateTime? FileTime(ulong ft)
    {
        if (ft == 0 || ft > (ulong)DateTime.MaxValue.ToFileTimeUtc()) return null;
        var t = DateTime.FromFileTimeUtc((long)ft);
        return t.Year is >= 2000 and <= 2200 ? t : null;
    }
}
