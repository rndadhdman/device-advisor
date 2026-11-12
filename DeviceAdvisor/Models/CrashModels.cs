namespace DeviceAdvisor.Models;

/// <summary>Where a crash record came from. A crash seen in several places lists every one.</summary>
public enum CrashSource
{
    Minidump,
    MemoryDump,
    BugCheckEvent,
    KernelPowerEvent,
    WerReport
}

/// <summary>How sure the probable cause is, strongest first.</summary>
public enum CauseConfidence
{
    /// <summary>The dump's own triage data names the driver.</summary>
    NamedInDump,

    /// <summary>The Windows Error Reporting report of the crash names the driver (no dump to check it against).</summary>
    NamedInReport,

    /// <summary>A code address from the bugcheck (a parameter, the exception or the faulting instruction) lies inside the driver.</summary>
    AddressMatch,

    /// <summary>The driver is the first one found on the crashing thread's stack: a lead, not a verdict.</summary>
    OnStack,

    /// <summary>The bugcheck itself says the hardware reported the error (WHEA, machine check).</summary>
    Hardware,

    /// <summary>The crash was started on purpose (power button hold, keyboard crash, debugger).</summary>
    Manual,

    Unknown
}

/// <summary>One loaded driver from a dump's triage driver list.</summary>
public sealed class DumpModule
{
    public string Name { get; set; } = "";
    public ulong Base { get; set; }
    public uint Size { get; set; }
    public uint TimeDateStamp { get; set; }
    public ulong End => Base + Size;
    public bool Contains(ulong address) => Size > 0 && address >= Base && address < Base + Size;
}

/// <summary>
/// What could be read from a kernel crash dump: the DUMP_HEADER (bugcheck code, parameters, time) and, for a small
/// (triage) dump, the loaded-driver list, the faulting thread's context and exception, and its stack.
/// </summary>
public sealed class DumpInfo
{
    public bool Is64Bit { get; set; }
    public uint MachineType { get; set; }
    public uint MajorVersion { get; set; }
    public uint MinorVersion { get; set; }
    public uint DumpType { get; set; }
    public uint BugCheckCode { get; set; }
    public ulong[] Parameters { get; set; } = new ulong[4];
    public DateTime? CrashTimeUtc { get; set; }
    public long FileSize { get; set; }

    public List<DumpModule> Modules { get; set; } = new();

    /// <summary>The instruction pointer of the context record (usually inside KeBugCheckEx itself).</summary>
    public ulong ContextIp { get; set; }

    public uint ExceptionCode { get; set; }
    public ulong ExceptionAddress { get; set; }

    /// <summary>Pointer-sized values from the triage call stack, capped.</summary>
    public List<ulong> Stack { get; set; } = new();

    /// <summary>The driver the triage header points at (BrokenDriverOffset), when it resolves to one.</summary>
    public string BrokenDriver { get; set; } = "";

    public bool HasTriage { get; set; }

    /// <summary>Why the triage section was not (fully) read; the header values are still good.</summary>
    public string? TriageError { get; set; }

    public string DumpTypeText => DumpType switch
    {
        1 => "Complete memory dump",
        2 => "Kernel memory dump",
        3 => "Header only",
        4 => "Small memory dump (minidump)",
        5 => "Complete memory dump (bitmap)",
        6 => "Kernel memory dump (bitmap)",
        7 => "Automatic memory dump",
        _ => "Dump type " + DumpType
    };

    public string MachineText => MachineType switch
    {
        0x8664 => "x64",
        0x14C => "x86",
        0xAA64 => "ARM64",
        0x1C4 => "ARM",
        _ => MachineType == 0 ? "" : "0x" + MachineType.ToString("X")
    };
}

/// <summary>The driver file behind a probable cause, with what this PC knows about it now.</summary>
public sealed class CrashDriver
{
    public string FileName { get; set; } = "";
    public string Path { get; set; } = "";
    public string Version { get; set; } = "";
    public string Company { get; set; } = "";
    public string Description { get; set; } = "";
    public string Product { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string DeviceInstanceId { get; set; } = "";
    public string DeviceDriverVersion { get; set; } = "";
    public string DeviceDriverProvider { get; set; } = "";
    public DateTime? DeviceDriverDate { get; set; }
    public int DeviceCount { get; set; }

    /// <summary>The PE link time of the file on disk now, and the one the dump recorded at the time of the crash.</summary>
    public uint FileTimeStamp { get; set; }

    public uint DumpTimeStamp { get; set; }

    public bool IsMicrosoft => Company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
    public bool FileFound => Path.Length > 0;
    public bool ChangedSinceCrash => DumpTimeStamp != 0 && FileTimeStamp != 0 && DumpTimeStamp != FileTimeStamp;
}

/// <summary>One crash (bugcheck), merged from every place that recorded it.</summary>
public sealed class CrashItem
{
    /// <summary>When it happened. From a dump this is the crash itself; from an event or a report it is when Windows logged it after restarting.</summary>
    public DateTime Time { get; set; }

    public bool TimeIsCrashTime { get; set; }
    public uint Code { get; set; }
    public ulong[] Parameters { get; set; } = new ulong[4];
    public bool HasParameters { get; set; }
    public List<CrashSource> Sources { get; set; } = new();

    public string DumpPath { get; set; } = "";
    public string ReportFolder { get; set; } = "";
    public string EventRecordId { get; set; } = "";

    /// <summary>Every System log record (1001, Kernel-Power 41) folded into this crash, so the Event log rows can defer to it.</summary>
    public List<string> EventRecordIds { get; set; } = new();

    public string ReportId { get; set; } = "";

    /// <summary>Info for an old crash, Warning for a recent one, Critical when crashes repeat; see CrashService.AssignSeverity.</summary>
    public RowStatus Status { get; set; } = RowStatus.Info;

    public string StatusReason { get; set; } = "";

    public DumpInfo? Dump { get; set; }

    /// <summary>Why the dump this crash names could not be read ("needs administrator rights", "deleted").</summary>
    public string DumpNote { get; set; } = "";

    public string CauseModule { get; set; } = "";
    public CauseConfidence Confidence { get; set; } = CauseConfidence.Unknown;
    public string CauseReason { get; set; } = "";
    public CrashDriver? Driver { get; set; }

    public string CodeText => "0x" + Code.ToString("X");
    public string SourcesText => string.Join(" + ", Sources.Select(SourceText));

    public static string SourceText(CrashSource s) => s switch
    {
        CrashSource.Minidump => "Minidump",
        CrashSource.MemoryDump => "MEMORY.DMP",
        CrashSource.BugCheckEvent => "Event 1001",
        CrashSource.KernelPowerEvent => "Kernel-Power 41",
        CrashSource.WerReport => "WER report",
        _ => s.ToString()
    };

    public static string ConfidenceText(CauseConfidence c) => c switch
    {
        CauseConfidence.NamedInDump => "Named in the dump",
        CauseConfidence.NamedInReport => "Named in the WER report",
        CauseConfidence.AddressMatch => "Address match",
        CauseConfidence.OnStack => "On the stack (a lead)",
        CauseConfidence.Hardware => "Hardware reported it",
        CauseConfidence.Manual => "Started on purpose",
        _ => "Unknown"
    };
}

/// <summary>Everything one crash scan found, and why some places could not be read.</summary>
public sealed class CrashScan
{
    public List<CrashItem> Crashes { get; set; } = new();
    public string MinidumpNote { get; set; } = "";
    public string MemoryDumpNote { get; set; } = "";
    public string EventNote { get; set; } = "";
    public string WerNote { get; set; } = "";
    public int MinidumpsRead { get; set; }
    public int MinidumpsFailed { get; set; }
    public int LiveReports { get; set; }
    public bool Elevated { get; set; }
}
