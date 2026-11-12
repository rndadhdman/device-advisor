namespace DeviceAdvisor.Services.Crashes;

/// <summary>What kind of failure a bugcheck code usually points at, which decides how a probable cause is worded.</summary>
public enum BugCheckKind
{
    Driver,
    Hardware,
    Memory,
    Storage,
    Display,
    System,
    Manual
}

/// <summary>One bugcheck code: its name, a plain-English meaning, and which parameters (1-based) are code addresses.</summary>
public sealed record BugCheck(uint Code, string Name, string Meaning, BugCheckKind Kind, int[] AddressParameters);

/// <summary>
/// Names and plain-English meanings of the bugcheck (stop) codes, from Microsoft's Bug Check Code Reference. The common
/// ones carry a meaning and say which parameter is an address inside the code that failed; the rest carry only their
/// name. Codes that are only ever used for live kernel reports (the PC did not restart) are listed apart, so a WER
/// "Kernel_…" report of one of those is not counted as a crash.
/// </summary>
public static class BugCheckTable
{
    private static readonly Dictionary<uint, BugCheck> Table = Build();

    /// <summary>Live kernel dump codes (Microsoft's Kernel Live Dump Code Reference): Windows recovered without restarting.</summary>
    public static readonly HashSet<uint> LiveDumpOnly = new()
    {
        0xAB, 0x141, 0x142, 0x156, 0x15C, 0x15D, 0x15E, 0x15F, 0x161, 0x165, 0x166, 0x167, 0x168, 0x169, 0x16A, 0x16B, 0x16F,
        0x175, 0x179, 0x17C, 0x17D, 0x187, 0x188, 0x190, 0x193, 0x195, 0x198, 0x19D, 0x1A1, 0x1A3, 0x1A4, 0x1A5, 0x1A6, 0x1A7,
        0x1A8, 0x1A9, 0x1B0, 0x1B8, 0x1C4, 0x1C5, 0x1C9, 0x1CC, 0x1D1, 0x1D4, 0x1E1, 0x1F5, 0x21C8
    };

    /// <summary>Codes used both for live kernel reports and for real crashes; a report of one needs another record to count.</summary>
    public static readonly HashSet<uint> LiveOrCrash = new() { 0x117, 0x124, 0x144, 0x164 };

    public static BugCheck? Find(uint code) => Table.TryGetValue(code, out var b) ? b : null;

    public static string Name(uint code) => Find(code)?.Name ?? "Unknown bugcheck";

    /// <summary>"DRIVER_IRQL_NOT_LESS_OR_EQUAL (0xD1)", or "Bugcheck 0x1234" for a code not in the table.</summary>
    public static string Title(uint code) => Find(code) is { } b ? $"{b.Name} (0x{code:X})" : $"Bugcheck 0x{code:X}";

    public static string Meaning(uint code) =>
        Find(code) is { Meaning.Length: > 0 } b ? b.Meaning : "Windows stopped to protect itself. This code is not one of the common ones; search Microsoft's bug check reference for it.";

    public static BugCheckKind Kind(uint code) => Find(code)?.Kind ?? BugCheckKind.System;

    public static int Count => Table.Count;

    private static Dictionary<uint, BugCheck> Build()
    {
        var t = new Dictionary<uint, BugCheck>();
        void D(uint code, string name, BugCheckKind kind, string meaning, params int[] addressParams) => t[code] = new BugCheck(code, name, meaning, kind, addressParams);
        void N(uint code, string name, BugCheckKind kind = BugCheckKind.System) => t[code] = new BugCheck(code, name, "", kind, Array.Empty<int>());

        // ---- the common ones, with what they mean ----------------------------------------------------------------
        D(0x0A, "IRQL_NOT_LESS_OR_EQUAL", BugCheckKind.Driver, "Kernel code touched memory it was not allowed to at that moment (a bad or paged-out address at raised IRQL). Almost always a driver; occasionally faulty memory.", 4);
        D(0x19, "BAD_POOL_HEADER", BugCheckKind.Memory, "A block of kernel memory (pool) was found damaged. A driver wrote past its own buffer; faulty RAM can do the same.");
        D(0x1A, "MEMORY_MANAGEMENT", BugCheckKind.Memory, "The memory manager found its own records inconsistent. Usually faulty or overclocked RAM, sometimes a driver corrupting memory. Run Windows Memory Diagnostic.");
        D(0x1E, "KMODE_EXCEPTION_NOT_HANDLED", BugCheckKind.Driver, "Kernel code hit an error (an exception) that nothing caught. Parameter 2 is the address where it happened.", 2);
        D(0x24, "NTFS_FILE_SYSTEM", BugCheckKind.Storage, "The NTFS file system driver hit a problem it could not recover from: disk errors, file-system damage, or a filter driver (antivirus, backup).");
        D(0x3B, "SYSTEM_SERVICE_EXCEPTION", BugCheckKind.Driver, "An error happened while Windows was carrying out a request from a program. Graphics, antivirus and anti-cheat drivers are frequent causes. Parameter 2 is the faulting instruction.", 2);
        D(0x3D, "INTERRUPT_EXCEPTION_NOT_HANDLED", BugCheckKind.Driver, "An exception happened while a device's interrupt was being handled.");
        D(0x4E, "PFN_LIST_CORRUPT", BugCheckKind.Memory, "The memory manager's page list is damaged. A driver handing back memory wrongly, or faulty RAM.");
        D(0x50, "PAGE_FAULT_IN_NONPAGED_AREA", BugCheckKind.Driver, "Kernel code referred to memory that does not exist. A driver bug, damaged system files, or faulty RAM. Parameter 3 is the instruction that referred to it, when known.", 3);
        D(0x77, "KERNEL_STACK_INPAGE_ERROR", BugCheckKind.Storage, "Part of the kernel could not be read back from the page file. Check the disk (SMART, cables) and the storage driver.");
        D(0x7A, "KERNEL_DATA_INPAGE_ERROR", BugCheckKind.Storage, "Kernel data could not be read back from the page file. Usually a failing disk, a loose cable or a storage driver; also faulty RAM.");
        D(0x7B, "INACCESSIBLE_BOOT_DEVICE", BugCheckKind.Storage, "Windows lost access to the drive it starts from: a storage controller setting changed in the firmware (AHCI / RAID / VMD), a storage driver, or a failing disk.");
        D(0x7E, "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED", BugCheckKind.Driver, "A system thread hit an error nothing caught. Parameter 2 is the address where it happened, usually inside the driver at fault.", 2);
        D(0x7F, "UNEXPECTED_KERNEL_MODE_TRAP", BugCheckKind.Hardware, "The processor raised a trap the kernel could not handle: often a kernel stack overflow from a driver, or a hardware fault (overclocking, overheating, RAM).");
        D(0x8E, "KERNEL_MODE_EXCEPTION_NOT_HANDLED", BugCheckKind.Driver, "Kernel code hit an error nothing caught. Parameter 2 is the address where it happened.", 2);
        D(0x9C, "MACHINE_CHECK_EXCEPTION", BugCheckKind.Hardware, "The processor reported a hardware error (older Windows). Overheating, overclocking, power or a failing component.");
        D(0x9F, "DRIVER_POWER_STATE_FAILURE", BugCheckKind.Driver, "A driver did not finish going to sleep or waking up in time. Common after sleep or hibernate; update the device's driver (often network, USB, graphics or storage).");
        D(0xA0, "INTERNAL_POWER_ERROR", BugCheckKind.System, "The power manager hit a fatal error, often while hibernating. Firmware (BIOS) and chipset drivers are the usual suspects.");
        D(0xA5, "ACPI_BIOS_ERROR", BugCheckKind.Hardware, "The PC's firmware (BIOS / UEFI) gave Windows power-management information it cannot use. Look for a BIOS update from the PC maker.");
        D(0xBE, "ATTEMPTED_WRITE_TO_READONLY_MEMORY", BugCheckKind.Driver, "A driver tried to write to memory that is read-only.");
        D(0xC1, "SPECIAL_POOL_DETECTED_MEMORY_CORRUPTION", BugCheckKind.Driver, "Driver Verifier's special pool caught a driver writing outside its memory.");
        D(0xC2, "BAD_POOL_CALLER", BugCheckKind.Driver, "A driver asked for or freed kernel memory incorrectly (freeing twice, wrong size, at the wrong moment).");
        D(0xC4, "DRIVER_VERIFIER_DETECTED_VIOLATION", BugCheckKind.Driver, "Driver Verifier caught a driver breaking the rules. Driver Verifier is turned on; turn it off with \"verifier /reset\" once the driver is identified.");
        D(0xC5, "DRIVER_CORRUPTED_EXPOOL", BugCheckKind.Driver, "A driver damaged kernel memory, then the kernel tripped over it. Parameter 4 is the address that referred to it.", 4);
        D(0xC9, "DRIVER_VERIFIER_IOMANAGER_VIOLATION", BugCheckKind.Driver, "Driver Verifier caught a driver mishandling an I/O request.");
        D(0xCE, "DRIVER_UNLOADED_WITHOUT_CANCELLING_PENDING_OPERATIONS", BugCheckKind.Driver, "A driver unloaded while work it had queued was still pending, and that work then ran.");
        D(0xD1, "DRIVER_IRQL_NOT_LESS_OR_EQUAL", BugCheckKind.Driver, "A driver touched memory it was not allowed to at that moment. Parameter 4 is the instruction that did it, which names the driver. Network, Wi-Fi, graphics, VPN and antivirus drivers are common causes.", 4);
        D(0xD5, "DRIVER_PAGE_FAULT_IN_FREED_SPECIAL_POOL", BugCheckKind.Driver, "A driver used memory after freeing it (caught by Driver Verifier).", 3);
        D(0xD6, "DRIVER_PAGE_FAULT_BEYOND_END_OF_ALLOCATION", BugCheckKind.Driver, "A driver read or wrote past the end of its memory (caught by Driver Verifier).", 3);
        D(0xE2, "MANUALLY_INITIATED_CRASH", BugCheckKind.Manual, "Someone started this crash on purpose (the keyboard crash shortcut or a debugger). Not a fault.");
        D(0xEA, "THREAD_STUCK_IN_DEVICE_DRIVER", BugCheckKind.Display, "A thread was stuck in a device driver, almost always the graphics driver waiting for the graphics card.");
        D(0xED, "UNMOUNTABLE_BOOT_VOLUME", BugCheckKind.Storage, "Windows could not mount the drive it starts from: file-system damage, a failing disk or a storage driver.");
        D(0xEF, "CRITICAL_PROCESS_DIED", BugCheckKind.System, "A process Windows cannot run without stopped. Damaged system files, a failing disk, malware or security software interfering. Try sfc /scannow and DISM.");
        D(0xF4, "CRITICAL_OBJECT_TERMINATION", BugCheckKind.Storage, "A critical process or thread ended unexpectedly, often because the system disk stopped answering.");
        D(0xF7, "DRIVER_OVERRAN_STACK_BUFFER", BugCheckKind.Driver, "A driver overran a buffer on its stack (a stack-cookie check caught it).");
        D(0xFC, "ATTEMPTED_EXECUTE_OF_NOEXECUTE_MEMORY", BugCheckKind.Driver, "Kernel code tried to run instructions from memory marked as data. A driver bug, or malware.");
        D(0xFE, "BUGCODE_USB_DRIVER", BugCheckKind.Driver, "The USB stack hit an error, often a USB device or its driver misbehaving.");
        D(0x101, "CLOCK_WATCHDOG_TIMEOUT", BugCheckKind.Hardware, "One processor core stopped responding. Overclocking, overheating, a BIOS that needs updating, or a failing CPU.");
        D(0x109, "CRITICAL_STRUCTURE_CORRUPTION", BugCheckKind.System, "Kernel Patch Protection found core kernel code or data changed. A driver patching the kernel (old antivirus, cheat or hacking tools), malware, or faulty RAM.");
        D(0x10D, "WDF_VIOLATION", BugCheckKind.Driver, "A driver built on the Windows Driver Framework broke its rules.");
        D(0x10E, "VIDEO_MEMORY_MANAGEMENT_INTERNAL", BugCheckKind.Display, "The graphics memory manager hit an inconsistency. Update or reinstall the graphics driver.");
        D(0x113, "VIDEO_DXGKRNL_FATAL_ERROR", BugCheckKind.Display, "The DirectX graphics kernel found a fatal error, usually from the graphics driver.");
        D(0x116, "VIDEO_TDR_FAILURE", BugCheckKind.Display, "The graphics card stopped responding and the driver could not be reset. Parameter 2 points into the graphics driver. Update it; check for overheating and overclocking.", 2);
        D(0x117, "VIDEO_TDR_TIMEOUT_DETECTED", BugCheckKind.Display, "The graphics card stopped responding (Windows usually recovers and writes only a live report). Parameter 2 points into the graphics driver.", 2);
        D(0x119, "VIDEO_SCHEDULER_INTERNAL_ERROR", BugCheckKind.Display, "The graphics scheduler found a fatal problem, usually in the graphics driver.");
        D(0x124, "WHEA_UNCORRECTABLE_ERROR", BugCheckKind.Hardware, "The hardware reported an error it could not correct (Windows Hardware Error Architecture): processor, memory, the PCIe bus or power. Not a driver bug. Check temperatures, undo overclocking, update the BIOS and test the RAM.");
        D(0x12B, "FAULTY_HARDWARE_CORRUPTED_PAGE", BugCheckKind.Hardware, "Memory changed on its own. Faulty RAM: run Windows Memory Diagnostic.");
        D(0x133, "DPC_WATCHDOG_VIOLATION", BugCheckKind.Driver, "A driver ran too long without letting Windows do anything else. Storage (SATA / NVMe) and network drivers, and old SSD firmware, are common causes.");
        D(0x139, "KERNEL_SECURITY_CHECK_FAILURE", BugCheckKind.Driver, "The kernel found one of its data structures damaged (a list or buffer check failed). Usually a driver; also faulty RAM.");
        D(0x13A, "KERNEL_MODE_HEAP_CORRUPTION", BugCheckKind.Driver, "Kernel heap memory was damaged, usually by a driver.");
        D(0x144, "BUGCODE_USB3_DRIVER", BugCheckKind.Driver, "The USB 3 stack found a USB device or driver misbehaving.");
        D(0x154, "UNEXPECTED_STORE_EXCEPTION", BugCheckKind.Storage, "The memory compression store hit an error, often because the disk holding the page file failed to answer. Check the disk and its driver.");
        D(0x15F, "CONNECTED_STANDBY_WATCHDOG_TIMEOUT_LIVEDUMP", BugCheckKind.System, "A device did not finish entering or leaving modern standby in time.");
        D(0x164, "WIN32K_CRITICAL_FAILURE", BugCheckKind.System, "The window manager (win32k) hit a fatal error.");
        D(0x18B, "SECURE_KERNEL_ERROR", BugCheckKind.System, "The secure kernel (virtualization-based security) hit a fatal error.");
        D(0x1C8, "MANUALLY_INITIATED_POWER_BUTTON_HOLD", BugCheckKind.Manual, "The power button was held down long enough to force a crash dump. Not a fault in itself; the PC may have been hung before.");
        D(0x1000007E, "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED_M", BugCheckKind.Driver, "A system thread hit an error nothing caught. Parameter 2 is the address where it happened.", 2);
        D(0x1000008E, "KERNEL_MODE_EXCEPTION_NOT_HANDLED_M", BugCheckKind.Driver, "Kernel code hit an error nothing caught. Parameter 2 is the address where it happened.", 2);
        D(0x100000EA, "THREAD_STUCK_IN_DEVICE_DRIVER_M", BugCheckKind.Display, "A thread was stuck in a device driver, almost always the graphics driver.");
        D(0xC000021A, "WINLOGON_FATAL_ERROR", BugCheckKind.System, "A core user-mode process (Winlogon or CSRSS) failed. Damaged system files or a bad update.");
        D(0xDEADDEAD, "MANUALLY_INITIATED_CRASH1", BugCheckKind.Manual, "Someone started this crash on purpose. Not a fault.");

        // ---- names only ------------------------------------------------------------------------------------------
        N(0x01, "APC_INDEX_MISMATCH", BugCheckKind.Driver);
        N(0x02, "DEVICE_QUEUE_NOT_BUSY");
        N(0x03, "INVALID_AFFINITY_SET");
        N(0x04, "INVALID_DATA_ACCESS_TRAP");
        N(0x08, "IRQL_NOT_DISPATCH_LEVEL", BugCheckKind.Driver);
        N(0x09, "IRQL_NOT_GREATER_OR_EQUAL", BugCheckKind.Driver);
        N(0x0D, "MUTEX_LEVEL_NUMBER_VIOLATION", BugCheckKind.Driver);
        N(0x0F, "SPIN_LOCK_ALREADY_OWNED", BugCheckKind.Driver);
        N(0x10, "SPIN_LOCK_NOT_OWNED", BugCheckKind.Driver);
        N(0x12, "TRAP_CAUSE_UNKNOWN", BugCheckKind.Hardware);
        N(0x18, "REFERENCE_BY_POINTER", BugCheckKind.Driver);
        N(0x1B, "PFN_SHARE_COUNT", BugCheckKind.Memory);
        N(0x1C, "PFN_REFERENCE_COUNT", BugCheckKind.Memory);
        N(0x1D, "NO_SPIN_LOCK_AVAILABLE");
        N(0x20, "KERNEL_APC_PENDING_DURING_EXIT", BugCheckKind.Driver);
        N(0x22, "FILE_SYSTEM", BugCheckKind.Storage);
        N(0x23, "FAT_FILE_SYSTEM", BugCheckKind.Storage);
        N(0x27, "RDR_FILE_SYSTEM", BugCheckKind.Storage);
        N(0x2E, "DATA_BUS_ERROR", BugCheckKind.Hardware);
        N(0x31, "PHASE0_INITIALIZATION_FAILED");
        N(0x32, "PHASE1_INITIALIZATION_FAILED");
        N(0x34, "CACHE_MANAGER", BugCheckKind.Storage);
        N(0x35, "NO_MORE_IRP_STACK_LOCATIONS", BugCheckKind.Driver);
        N(0x3F, "NO_MORE_SYSTEM_PTES", BugCheckKind.Driver);
        N(0x44, "MULTIPLE_IRP_COMPLETE_REQUESTS", BugCheckKind.Driver);
        N(0x49, "PAGE_FAULT_WITH_INTERRUPTS_OFF", BugCheckKind.Driver);
        N(0x4A, "IRQL_GT_ZERO_AT_SYSTEM_SERVICE", BugCheckKind.Driver);
        N(0x4C, "FATAL_UNHANDLED_HARD_ERROR");
        N(0x4D, "NO_PAGES_AVAILABLE", BugCheckKind.Memory);
        N(0x4F, "NDIS_INTERNAL_ERROR", BugCheckKind.Driver);
        N(0x51, "REGISTRY_ERROR", BugCheckKind.Storage);
        N(0x53, "NO_BOOT_DEVICE", BugCheckKind.Storage);
        N(0x5A, "CRITICAL_SERVICE_FAILED");
        N(0x5C, "HAL_INITIALIZATION_FAILED");
        N(0x67, "CONFIG_INITIALIZATION_FAILED");
        N(0x69, "IO1_INITIALIZATION_FAILED", BugCheckKind.Storage);
        N(0x6B, "PROCESS1_INITIALIZATION_FAILED");
        N(0x74, "BAD_SYSTEM_CONFIG_INFO", BugCheckKind.Storage);
        N(0x76, "PROCESS_HAS_LOCKED_PAGES", BugCheckKind.Driver);
        N(0x79, "MISMATCHED_HAL");
        N(0x7C, "BUGCODE_NDIS_DRIVER", BugCheckKind.Driver);
        N(0x80, "NMI_HARDWARE_FAILURE", BugCheckKind.Hardware);
        N(0x8B, "MBR_CHECKSUM_MISMATCH", BugCheckKind.Storage);
        N(0x93, "INVALID_KERNEL_HANDLE", BugCheckKind.Driver);
        N(0x96, "INVALID_WORK_QUEUE_ITEM", BugCheckKind.Driver);
        N(0x9A, "SYSTEM_LICENSE_VIOLATION");
        N(0xA1, "PCI_BUS_DRIVER_INTERNAL", BugCheckKind.Hardware);
        N(0xA2, "MEMORY_IMAGE_CORRUPT", BugCheckKind.Memory);
        N(0xA3, "ACPI_DRIVER_INTERNAL", BugCheckKind.Hardware);
        N(0xA7, "BAD_EXHANDLE", BugCheckKind.Driver);
        N(0xAB, "SESSION_HAS_VALID_POOL_ON_EXIT", BugCheckKind.Driver);
        N(0xAC, "HAL_MEMORY_ALLOCATION");
        N(0xB4, "VIDEO_DRIVER_INIT_FAILURE", BugCheckKind.Display);
        N(0xB8, "ATTEMPTED_SWITCH_FROM_DPC", BugCheckKind.Driver);
        N(0xB9, "CHIPSET_DETECTED_ERROR", BugCheckKind.Hardware);
        N(0xBC, "NETWORK_BOOT_DUPLICATE_ADDRESS");
        N(0xBD, "INVALID_HIBERNATED_STATE");
        N(0xBF, "MUTEX_ALREADY_OWNED", BugCheckKind.Driver);
        N(0xC6, "DRIVER_CAUGHT_MODIFYING_FREED_POOL", BugCheckKind.Driver);
        N(0xC7, "TIMER_OR_DPC_INVALID", BugCheckKind.Driver);
        N(0xC8, "IRQL_UNEXPECTED_VALUE", BugCheckKind.Driver);
        N(0xCA, "PNP_DETECTED_FATAL_ERROR", BugCheckKind.Driver);
        N(0xCB, "DRIVER_LEFT_LOCKED_PAGES_IN_PROCESS", BugCheckKind.Driver);
        N(0xCC, "PAGE_FAULT_IN_FREED_SPECIAL_POOL", BugCheckKind.Driver);
        N(0xCD, "PAGE_FAULT_BEYOND_END_OF_ALLOCATION", BugCheckKind.Driver);
        N(0xCF, "TERMINAL_SERVER_DRIVER_MADE_INCORRECT_MEMORY_REFERENCE", BugCheckKind.Driver);
        N(0xD0, "DRIVER_CORRUPTED_MMPOOL", BugCheckKind.Driver);
        N(0xD2, "BUGCODE_ID_DRIVER", BugCheckKind.Driver);
        N(0xD3, "DRIVER_PORTION_MUST_BE_NONPAGED", BugCheckKind.Driver);
        N(0xD4, "SYSTEM_SCAN_AT_RAISED_IRQL_CAUGHT_IMPROPER_DRIVER_UNLOAD", BugCheckKind.Driver);
        N(0xD7, "DRIVER_UNMAPPING_INVALID_VIEW", BugCheckKind.Driver);
        N(0xD8, "DRIVER_USED_EXCESSIVE_PTES", BugCheckKind.Driver);
        N(0xDA, "SYSTEM_PTE_MISUSE", BugCheckKind.Driver);
        N(0xDB, "DRIVER_CORRUPTED_SYSPTES", BugCheckKind.Driver);
        N(0xDC, "DRIVER_INVALID_STACK_ACCESS", BugCheckKind.Driver);
        N(0xDE, "POOL_CORRUPTION_IN_FILE_AREA", BugCheckKind.Driver);
        N(0xE0, "ACPI_BIOS_FATAL_ERROR", BugCheckKind.Hardware);
        N(0xE1, "WORKER_THREAD_RETURNED_AT_BAD_IRQL", BugCheckKind.Driver);
        N(0xE3, "RESOURCE_NOT_OWNED", BugCheckKind.Driver);
        N(0xE4, "WORKER_INVALID", BugCheckKind.Driver);
        N(0xE6, "DRIVER_VERIFIER_DMA_VIOLATION", BugCheckKind.Driver);
        N(0xE7, "INVALID_FLOATING_POINT_STATE", BugCheckKind.Driver);
        N(0xF0, "STORAGE_MINIPORT_ERROR", BugCheckKind.Storage);
        N(0xF1, "SCSI_VERIFIER_DETECTED_VIOLATION", BugCheckKind.Storage);
        N(0xF2, "HARDWARE_INTERRUPT_STORM", BugCheckKind.Hardware);
        N(0xF3, "DISORDERLY_SHUTDOWN");
        N(0xF5, "FLTMGR_FILE_SYSTEM", BugCheckKind.Storage);
        N(0xF6, "PCI_VERIFIER_DETECTED_VIOLATION", BugCheckKind.Driver);
        N(0xF9, "DRIVER_RETURNED_STATUS_REPARSE_FOR_VOLUME_OPEN", BugCheckKind.Driver);
        N(0xFA, "HTTP_DRIVER_CORRUPTED", BugCheckKind.Driver);
        N(0xFD, "DIRTY_NOWRITE_PAGES_CONGESTION", BugCheckKind.Storage);
        N(0xFF, "RESERVE_QUEUE_OVERFLOW");
        N(0x100, "LOADER_BLOCK_MISMATCH");
        N(0x102, "DPC_WATCHDOG_TIMEOUT", BugCheckKind.Driver);
        N(0x103, "MUP_FILE_SYSTEM", BugCheckKind.Storage);
        N(0x108, "THIRD_PARTY_FILE_SYSTEM_FAILURE", BugCheckKind.Storage);
        N(0x10F, "RESOURCE_MANAGER_EXCEPTION_NOT_HANDLED");
        N(0x111, "RECURSIVE_NMI", BugCheckKind.Hardware);
        N(0x112, "MSRPC_STATE_VIOLATION");
        N(0x114, "VIDEO_SHADOW_DRIVER_FATAL_ERROR", BugCheckKind.Display);
        N(0x11B, "DRIVER_RETURNED_HOLDING_CANCEL_LOCK", BugCheckKind.Driver);
        N(0x11C, "ATTEMPTED_WRITE_TO_CM_PROTECTED_STORAGE", BugCheckKind.Driver);
        N(0x11D, "EVENT_TRACING_FATAL_ERROR");
        N(0x11E, "TOO_MANY_RECURSIVE_FAULTS");
        N(0x11F, "INVALID_DRIVER_HANDLE", BugCheckKind.Driver);
        N(0x120, "BITLOCKER_FATAL_ERROR", BugCheckKind.Storage);
        N(0x121, "DRIVER_VIOLATION", BugCheckKind.Driver);
        N(0x122, "WHEA_INTERNAL_ERROR", BugCheckKind.Hardware);
        N(0x123, "CRYPTO_SELF_TEST_FAILURE");
        N(0x125, "NMR_INVALID_STATE", BugCheckKind.Driver);
        N(0x126, "NETIO_INVALID_POOL_CALLER", BugCheckKind.Driver);
        N(0x127, "PAGE_NOT_ZERO", BugCheckKind.Memory);
        N(0x12C, "EXFAT_FILE_SYSTEM", BugCheckKind.Storage);
        N(0x12E, "INVALID_MDL_RANGE", BugCheckKind.Driver);
        N(0x131, "INVALID_EXTENDED_PROCESSOR_STATE", BugCheckKind.Hardware);
        N(0x132, "RESOURCE_OWNER_POINTER_INVALID", BugCheckKind.Driver);
        N(0x135, "REGISTRY_FILTER_DRIVER_EXCEPTION", BugCheckKind.Driver);
        N(0x137, "WIN32K_HANDLE_MANAGER");
        N(0x138, "GPIO_CONTROLLER_DRIVER_ERROR", BugCheckKind.Driver);
        N(0x13B, "PASSIVE_INTERRUPT_ERROR", BugCheckKind.Driver);
        N(0x13C, "INVALID_IO_BOOST_STATE", BugCheckKind.Driver);
        N(0x13D, "CRITICAL_INITIALIZATION_FAILURE");
        N(0x140, "STORAGE_DEVICE_ABNORMALITY_DETECTED", BugCheckKind.Storage);
        N(0x141, "VIDEO_ENGINE_TIMEOUT_DETECTED", BugCheckKind.Display);
        N(0x142, "VIDEO_TDR_APPLICATION_BLOCKED", BugCheckKind.Display);
        N(0x143, "PROCESSOR_DRIVER_INTERNAL", BugCheckKind.Hardware);
        N(0x145, "SECURE_BOOT_VIOLATION");
        N(0x147, "ABNORMAL_RESET_DETECTED", BugCheckKind.Hardware);
        N(0x149, "REFS_FILE_SYSTEM", BugCheckKind.Storage);
        N(0x14A, "KERNEL_WMI_INTERNAL");
        N(0x14B, "SOC_SUBSYSTEM_FAILURE", BugCheckKind.Hardware);
        N(0x14C, "FATAL_ABNORMAL_RESET_ERROR", BugCheckKind.Hardware);
        N(0x14D, "EXCEPTION_SCOPE_INVALID", BugCheckKind.Driver);
        N(0x14E, "SOC_CRITICAL_DEVICE_REMOVED", BugCheckKind.Hardware);
        N(0x14F, "PDC_WATCHDOG_TIMEOUT");
        N(0x150, "TCPIP_AOAC_NIC_ACTIVE_REFERENCE_LEAK", BugCheckKind.Driver);
        N(0x151, "UNSUPPORTED_INSTRUCTION_MODE");
        N(0x152, "INVALID_PUSH_LOCK_FLAGS", BugCheckKind.Driver);
        N(0x153, "KERNEL_LOCK_ENTRY_LEAKED_ON_THREAD_TERMINATION", BugCheckKind.Driver);
        N(0x155, "OS_DATA_TAMPERING");
        N(0x156, "WINSOCK_DETECTED_HUNG_CLOSESOCKET_LIVEDUMP");
        N(0x157, "KERNEL_THREAD_PRIORITY_FLOOR_VIOLATION", BugCheckKind.Driver);
        N(0x158, "ILLEGAL_IOMMU_PAGE_FAULT", BugCheckKind.Driver);
        N(0x159, "HAL_ILLEGAL_IOMMU_PAGE_FAULT", BugCheckKind.Driver);
        N(0x15A, "SDBUS_INTERNAL_ERROR", BugCheckKind.Driver);
        N(0x15B, "WORKER_THREAD_RETURNED_WITH_SYSTEM_PAGE_PRIORITY_ACTIVE", BugCheckKind.Driver);
        N(0x15C, "PDC_WATCHDOG_TIMEOUT_LIVEDUMP");
        N(0x15D, "SOC_SUBSYSTEM_FAILURE_LIVEDUMP", BugCheckKind.Hardware);
        N(0x15E, "BUGCODE_NDIS_DRIVER_LIVE_DUMP", BugCheckKind.Driver);
        N(0x160, "WIN32K_ATOMIC_CHECK_FAILURE");
        N(0x161, "LIVE_SYSTEM_DUMP");
        N(0x162, "KERNEL_AUTO_BOOST_INVALID_LOCK_RELEASE", BugCheckKind.Driver);
        N(0x163, "WORKER_THREAD_TEST_CONDITION");
        N(0x16C, "INVALID_RUNDOWN_PROTECTION_FLAGS", BugCheckKind.Driver);
        N(0x16D, "INVALID_SLOT_ALLOCATOR_FLAGS", BugCheckKind.Driver);
        N(0x16E, "ERESOURCE_INVALID_RELEASE", BugCheckKind.Driver);
        N(0x171, "CRYPTO_LIBRARY_INTERNAL_ERROR");
        N(0x175, "PREVIOUS_FATAL_ABNORMAL_RESET_ERROR", BugCheckKind.Hardware);
        N(0x178, "ELAM_DRIVER_DETECTED_FATAL_ERROR", BugCheckKind.Driver);
        N(0x17E, "MICROCODE_REVISION_MISMATCH", BugCheckKind.Hardware);
        N(0x187, "VIDEO_DWMINIT_TIMEOUT_FALLBACK_BDD", BugCheckKind.Display);
        N(0x189, "BAD_OBJECT_HEADER", BugCheckKind.Driver);
        N(0x18C, "HYPERGUARD_VIOLATION");
        N(0x18D, "SECURE_FAULT_UNHANDLED");
        N(0x18E, "KERNEL_PARTITION_REFERENCE_VIOLATION", BugCheckKind.Driver);
        N(0x190, "WIN32K_CRITICAL_FAILURE_LIVEDUMP");
        N(0x191, "PF_DETECTED_CORRUPTION", BugCheckKind.Storage);
        N(0x192, "KERNEL_AUTO_BOOST_LOCK_ACQUISITION_WITH_RAISED_IRQL", BugCheckKind.Driver);
        N(0x193, "VIDEO_DXGKRNL_LIVEDUMP", BugCheckKind.Display);
        N(0x195, "SMB_SERVER_LIVEDUMP");
        N(0x196, "LOADER_ROLLBACK_DETECTED");
        N(0x197, "WIN32K_SECURITY_FAILURE");
        N(0x198, "UFX_LIVEDUMP");
        N(0x199, "KERNEL_STORAGE_SLOT_IN_USE", BugCheckKind.Driver);
        N(0x19C, "WIN32K_POWER_WATCHDOG_TIMEOUT");
        N(0x1A1, "WIN32K_CALLOUT_WATCHDOG_LIVEDUMP");
        N(0x1A2, "WIN32K_CALLOUT_WATCHDOG_BUGCHECK");
        N(0x1A3, "CALL_HAS_NOT_RETURNED_WATCHDOG_TIMEOUT_LIVEDUMP");
        N(0x1A4, "DRIPS_SW_HW_DIVERGENCE_LIVEDUMP");
        N(0x1A5, "USB_DRIPS_BLOCKER_SURPRISE_REMOVAL_LIVEDUMP");
        N(0x1A6, "BLUETOOTH_ERROR_RECOVERY_LIVEDUMP");
        N(0x1A7, "SMB_REDIRECTOR_LIVEDUMP");
        N(0x1A8, "VIDEO_DXGKRNL_BLACK_SCREEN_LIVEDUMP", BugCheckKind.Display);
        N(0x1A9, "DIRECTED_FX_TRANSITION_LIVEDUMP");
        N(0x1AA, "EXCEPTION_ON_INVALID_STACK", BugCheckKind.Driver);
        N(0x1AB, "UNWIND_ON_INVALID_STACK", BugCheckKind.Driver);
        N(0x1B0, "VIDEO_MINIPORT_FAILED_LIVEDUMP", BugCheckKind.Display);
        N(0x1B8, "VIDEO_MINIPORT_BLACK_SCREEN_LIVEDUMP", BugCheckKind.Display);
        N(0x1C4, "DRIVER_VERIFIER_DETECTED_VIOLATION_LIVEDUMP", BugCheckKind.Driver);
        N(0x1C5, "IO_THREADPOOL_DEADLOCK_LIVEDUMP");
        N(0x1C6, "FAST_ERESOURCE_PRECONDITION_VIOLATION", BugCheckKind.Driver);
        N(0x1C7, "STORE_DATA_STRUCTURE_CORRUPTION", BugCheckKind.Memory);
        N(0x1C9, "USER_MODE_HEALTH_MONITOR_LIVEDUMP");
        N(0x1CA, "SYNTHETIC_WATCHDOG_TIMEOUT");
        N(0x1CB, "INVALID_SILO_DETACH", BugCheckKind.Driver);
        N(0x1CC, "EXRESOURCE_TIMEOUT_LIVEDUMP");
        N(0x1CD, "INVALID_CALLBACK_STACK_ADDRESS", BugCheckKind.Driver);
        N(0x1CE, "INVALID_KERNEL_STACK_ADDRESS", BugCheckKind.Driver);
        N(0x1CF, "HARDWARE_WATCHDOG_TIMEOUT", BugCheckKind.Hardware);
        N(0x1D0, "ACPI_FIRMWARE_WATCHDOG_TIMEOUT", BugCheckKind.Hardware);
        N(0x1D1, "TELEMETRY_ASSERTS_LIVEDUMP");
        N(0x1D2, "WORKER_THREAD_INVALID_STATE", BugCheckKind.Driver);
        N(0x1D3, "WFP_INVALID_OPERATION", BugCheckKind.Driver);
        N(0x1D4, "UCMUCSI_LIVEDUMP");
        N(0x1D5, "DRIVER_PNP_WATCHDOG", BugCheckKind.Driver);
        N(0x1D6, "WORKER_THREAD_RETURNED_WITH_NON_DEFAULT_WORKLOAD_CLASS", BugCheckKind.Driver);
        N(0x1D7, "EFS_FATAL_ERROR");
        N(0x1D8, "UCMUCSI_FAILURE", BugCheckKind.Driver);
        N(0x1D9, "HAL_IOMMU_INTERNAL_ERROR", BugCheckKind.Hardware);
        N(0x1DA, "HAL_BLOCKED_PROCESSOR_INTERNAL_ERROR", BugCheckKind.Hardware);
        N(0x1DB, "IPI_WATCHDOG_TIMEOUT", BugCheckKind.Hardware);
        N(0x1DC, "DMA_COMMON_BUFFER_VECTOR_ERROR", BugCheckKind.Driver);
        N(0x1DD, "BUGCODE_MBBADAPTER_DRIVER", BugCheckKind.Driver);
        N(0x1DE, "BUGCODE_WIFIADAPTER_DRIVER", BugCheckKind.Driver);
        N(0x1DF, "PROCESSOR_START_TIMEOUT", BugCheckKind.Hardware);
        N(0x1E1, "DEVICE_DIAGNOSTIC_LOG_LIVEDUMP");
        N(0x1E4, "VIDEO_DXGKRNL_SYSMM_FATAL_ERROR", BugCheckKind.Display);
        N(0x1E9, "ILLEGAL_ATS_INITIALIZATION", BugCheckKind.Driver);
        N(0x1EA, "SECURE_PCI_CONFIG_SPACE_ACCESS_VIOLATION", BugCheckKind.Driver);
        N(0x1EB, "DAM_WATCHDOG_TIMEOUT");
        N(0x1ED, "HANDLE_ERROR_ON_CRITICAL_THREAD");
        N(0x1F5, "APPLICATION_HANG_KERNEL_LIVEDUMP");
        N(0x20001, "HYPERVISOR_ERROR", BugCheckKind.Hardware);
        N(0x21C8, "MANUALLY_INITIATED_BLACKSCREEN_HOTKEY_LIVE_DUMP", BugCheckKind.Manual);
        N(0x1000007F, "UNEXPECTED_KERNEL_MODE_TRAP_M", BugCheckKind.Hardware);
        N(0x4000008A, "THREAD_TERMINATE_HELD_MUTEX", BugCheckKind.Driver);
        N(0xC0000218, "STATUS_CANNOT_LOAD_REGISTRY_FILE", BugCheckKind.Storage);
        N(0xC0000221, "STATUS_IMAGE_CHECKSUM_MISMATCH", BugCheckKind.Storage);
        return t;
    }
}
