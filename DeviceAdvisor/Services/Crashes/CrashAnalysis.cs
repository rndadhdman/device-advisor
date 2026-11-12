using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Crashes;

/// <summary>
/// Works out the probable cause of a crash from what a dump holds, without symbols, the way a person reading the dump
/// by hand would start: the driver the triage data names; else the driver whose address range holds a code address the
/// bugcheck reports (the parameter Microsoft documents as the faulting instruction, the exception address, the context's
/// instruction pointer); else the first driver other than the kernel found on the crashing thread's stack. Every answer
/// carries how it was reached, and the wording stays "probably": only a debugger with symbols can be sure.
/// </summary>
public static class CrashAnalysis
{
    /// <summary>Windows' own kernel and HAL: an address inside them names where the crash surfaced, rarely who caused it.</summary>
    private static readonly HashSet<string> Core = new(StringComparer.OrdinalIgnoreCase)
    {
        "ntoskrnl.exe", "ntkrnlmp.exe", "ntkrnlpa.exe", "ntkrpamp.exe", "ntkrla57.exe", "hal.dll", "halmacpi.dll", "halacpi.dll", "halaacpi.dll", "halamd64.dll"
    };

    /// <summary>Bugchecks where the hardware itself reported the failure.</summary>
    private static readonly HashSet<uint> HardwareCodes = new() { 0x124, 0x9C, 0x12B, 0x80, 0x122 };

    public static bool IsCore(string module) => Core.Contains(module);

    public sealed record Cause(string Module, CauseConfidence Confidence, string Reason, DumpModule? Entry);

    /// <summary>The module whose loaded range contains the address, or null.</summary>
    public static DumpModule? FindModule(IEnumerable<DumpModule> modules, ulong address)
    {
        if (address == 0) return null;
        return modules.FirstOrDefault(m => m.Contains(address));
    }

    /// <summary>
    /// The probable cause of a crash. dump may be null (only an event or a report recorded it); isMicrosoft, when given,
    /// says whether a module is Windows' own, so the stack scan can step over Microsoft drivers to a third-party one.
    /// </summary>
    public static Cause Analyze(uint code, ulong[] parameters, DumpInfo? dump, Func<string, bool>? isMicrosoft = null)
    {
        if (HardwareCodes.Contains(code))
            return new Cause("", CauseConfidence.Hardware, "The processor, memory or a device reported a hardware error that could not be corrected. Drivers are not the cause; check cooling, overclocking, the BIOS and the RAM.", null);
        if (BugCheckTable.Kind(code) == BugCheckKind.Manual)
            return new Cause("", CauseConfidence.Manual, "This crash was started on purpose, so it does not point at a driver.", null);
        if (dump is null || dump.Modules.Count == 0)
            return new Cause("", CauseConfidence.Unknown, dump is null
                ? "Without the dump file there is no driver list to match against."
                : dump.TriageError ?? "The dump has no driver list.", null);

        // 1. Named in the triage data.
        if (dump.BrokenDriver.Length > 0)
        {
            var entry = dump.Modules.FirstOrDefault(m => string.Equals(m.Name, dump.BrokenDriver, StringComparison.OrdinalIgnoreCase));
            return new Cause(dump.BrokenDriver, CauseConfidence.NamedInDump, "The dump's triage data names this driver as the one that failed.", entry);
        }

        // 2. A code address from the bugcheck inside a driver. A hit in a third-party driver wins at once; a hit in the
        //    kernel is kept as the last resort.
        Cause? coreHit = null;
        var addresses = new List<(ulong Address, string What)>();
        var table = BugCheckTable.Find(code);
        foreach (var p in table?.AddressParameters ?? Array.Empty<int>())
            if (p is >= 1 and <= 4) addresses.Add((parameters[p - 1], $"Parameter {p} ({ParameterRole(code, p)})"));
        addresses.Add((dump.ExceptionAddress, "The exception address"));
        addresses.Add((dump.ContextIp, "The faulting thread's instruction pointer"));
        foreach (var (address, what) in addresses)
        {
            var m = FindModule(dump.Modules, address);
            if (m is null) continue;
            var reason = $"{what}, 0x{address:X}, is inside {m.Name} (loaded at 0x{m.Base:X}, {m.Size:N0} bytes).";
            if (!IsCore(m.Name)) return new Cause(m.Name, CauseConfidence.AddressMatch, reason, m);
            coreHit ??= new Cause(m.Name, CauseConfidence.AddressMatch,
                reason + " That is Windows' own kernel, where the crash surfaced; the driver that handed it bad data cannot be told from the dump alone.", m);
        }

        // 3. The first non-kernel driver on the crashing thread's stack.
        DumpModule? firstMicrosoft = null;
        foreach (var value in dump.Stack)
        {
            var m = FindModule(dump.Modules, value);
            if (m is null || IsCore(m.Name) || value == m.Base) continue;
            if (isMicrosoft?.Invoke(m.Name) == true)
            {
                firstMicrosoft ??= m;
                continue;
            }
            return new Cause(m.Name, CauseConfidence.OnStack,
                $"{m.Name} is the first driver other than Windows' own found on the crashing thread's stack (0x{value:X}). That makes it a lead, not proof.", m);
        }
        if (coreHit is not null) return coreHit;
        if (firstMicrosoft is not null)
            return new Cause(firstMicrosoft.Name, CauseConfidence.OnStack,
                $"{firstMicrosoft.Name}, a Windows driver, is the first driver other than the kernel found on the crashing thread's stack. That makes it a lead, not proof.", firstMicrosoft);
        return new Cause("", CauseConfidence.Unknown, "No address in the dump falls inside a loaded driver.", null);
    }

    /// <summary>What a code-address parameter is, in Microsoft's words, for the reason text.</summary>
    private static string ParameterRole(uint code, int p) => (code, p) switch
    {
        (0x0A or 0xD1 or 0xC5, 4) => "the address that referenced memory",
        (0x1E or 0x7E or 0x8E or 0x1000007E or 0x1000008E, 2) => "the address where the exception occurred",
        (0x3B, 2) => "the instruction that caused the exception",
        (0x50, 3) or (0xD5, 3) or (0xD6, 3) => "the address that referenced memory",
        (0x116 or 0x117, 2) => "a pointer into the responsible display driver",
        _ => "a code address"
    };
}
