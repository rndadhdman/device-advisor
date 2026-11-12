using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class StorageCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("storage", "Storage", "", "Physical disks, volumes, free space, optical drives and encryption");

        var disks = Wmi.Query("SELECT * FROM Win32_DiskDrive");
        var physical = Wmi.Query("SELECT * FROM MSFT_PhysicalDisk", @"root\microsoft\windows\storage");
        var volumes = Wmi.Query("SELECT * FROM Win32_LogicalDisk");
        var optical = Wmi.Query("SELECT * FROM Win32_CDROMDrive");
        var bitlocker = BitLockerStatus();

        // ---- Physical disks ----
        var diskTable = new InfoTable("Disk", "Model", "Type", "Bus", "Capacity", "Partitions", "Serial number", "Firmware", "Health")
        {
            ColumnWeights = new[] { 0.5, 2.2, 0.7, 0.7, 0.9, 0.7, 1.5, 0.9, 0.8 }
        };
        ulong totalCapacity = 0;
        foreach (var d in disks.OrderBy(d => Wmi.Int(d, "Index")))
        {
            var index = Wmi.Int(d, "Index");
            var pd = physical.FirstOrDefault(x => Wmi.Str(x, "DeviceId") == index.ToString());
            var size = Wmi.ULong(d, "Size");
            totalCapacity += size;

            var mediaType = pd is null ? MediaFromDescription(Wmi.Str(d, "MediaType")) : Wmi.Int(pd, "MediaType") switch
            {
                3 => "HDD",
                4 => "SSD",
                5 => "SCM",
                _ => MediaFromDescription(Wmi.Str(d, "MediaType"))
            };
            var bus = pd is null ? Wmi.Str(d, "InterfaceType") : BusType(Wmi.Int(pd, "BusType"), Wmi.Str(d, "InterfaceType"));
            var (health, healthStatus) = pd is null ? ("", RowStatus.None) : Wmi.Int(pd, "HealthStatus") switch
            {
                0 => ("Healthy", RowStatus.Good),
                1 => ("Warning", RowStatus.Warning),
                2 => ("Unhealthy", RowStatus.Critical),
                5 => ("Unknown", RowStatus.None),
                _ => ("", RowStatus.None)
            };
            var serial = Wmi.Str(d, "SerialNumber");
            if (string.IsNullOrEmpty(serial) && pd is not null) serial = Wmi.Str(pd, "SerialNumber");

            var diskItem = new DiskItem
            {
                Index = index,
                Model = Wmi.Str(d, "Model"),
                MediaType = mediaType,
                Bus = bus,
                Size = size,
                Serial = serial,
                Firmware = Wmi.Str(d, "FirmwareRevision"),
                Health = health,
                DeviceId = Wmi.Str(d, "PNPDeviceID"),
                Status = Wmi.Str(d, "Status"),
                Partitions = Wmi.Int(d, "Partitions")
            };
            diskTable.Add(diskItem, healthStatus,
                "Disk " + index,
                diskItem.Model,
                mediaType,
                bus,
                Fmt.Bytes(size),
                Wmi.Str(d, "Partitions"),
                serial,
                diskItem.Firmware,
                health);
        }

        // ---- Volumes ----
        var volTable = new InfoTable("Drive", "Label", "Type", "File system", "Capacity", "Free", "Used", "BitLocker")
        {
            ColumnWeights = new[] { 0.6, 1.6, 0.9, 0.9, 0.9, 0.9, 1.4, 1.4 }
        };
        ulong totalFixed = 0, freeFixed = 0;
        foreach (var v in volumes.OrderBy(v => Wmi.Str(v, "DeviceID")))
        {
            var driveType = Wmi.Int(v, "DriveType");
            var typeName = driveType switch
            {
                2 => "Removable",
                3 => "Local disk",
                4 => "Network",
                5 => "CD/DVD",
                6 => "RAM disk",
                _ => "Unknown"
            };
            var size = Wmi.ULong(v, "Size");
            var free = Wmi.ULong(v, "FreeSpace");
            var id = Wmi.Str(v, "DeviceID");
            var status = RowStatus.None;
            var usedText = "";
            if (size > 0)
            {
                var usedPct = 100.0 * (size - free) / size;
                usedText = Fmt.Percent(usedPct);
                if (driveType == 3)
                {
                    totalFixed += size;
                    freeFixed += free;
                    if (free < size * 0.05) status = RowStatus.Critical;
                    else if (free < size * 0.10) status = RowStatus.Warning;
                    if (status != RowStatus.None) usedText += " — low free space";
                }
            }

            var bl = bitlocker.TryGetValue(id.TrimEnd('\\'), out var blText) ? blText : (driveType == 3 ? (bitlocker.Count == 0 ? "n/a" : "Not encrypted") : "");
            var volItem = new VolumeItem
            {
                Drive = id,
                Label = Wmi.Str(v, "VolumeName"),
                FileSystem = Wmi.Str(v, "FileSystem"),
                DriveType = driveType,
                Size = size,
                Free = free,
                BitLocker = bl,
                VolumeSerial = Wmi.Str(v, "VolumeSerialNumber")
            };
            volTable.Add(volItem, status,
                id,
                Wmi.Str(v, "VolumeName"),
                typeName + (driveType == 4 ? " (" + Wmi.Str(v, "ProviderName") + ")" : ""),
                Wmi.Str(v, "FileSystem"),
                size > 0 ? Fmt.Bytes(size) : "",
                size > 0 ? Fmt.Bytes(free) : "",
                usedText,
                bl);
        }

        p.Storage = totalFixed > 0 ? $"{Fmt.Bytes(freeFixed, 0)} free of {Fmt.Bytes(totalFixed, 0)}" : "";

        var summary = s.AddCard("Summary");
        summary.Add("Physical disks", disks.Count.ToString())
            .Add("Total raw capacity", Fmt.Bytes(totalCapacity))
            .Add("Local volume capacity", Fmt.Bytes(totalFixed))
            .Add("Local free space", totalFixed == 0 ? "" : $"{Fmt.Bytes(freeFixed)} ({Fmt.Percent(100.0 * freeFixed / totalFixed)} free)",
                totalFixed > 0 && freeFixed < totalFixed * 0.10 ? RowStatus.Warning : RowStatus.None)
            .Add("Solid state disks", physical.Count(x => Wmi.Int(x, "MediaType") == 4).ToString())
            .Add("Hard disk drives", physical.Count(x => Wmi.Int(x, "MediaType") == 3).ToString())
            .Add("Optical drives", optical.Count.ToString());

        s.AddCard("Physical disks").Table = diskTable;
        var volCard = s.AddCard("Volumes");
        volCard.Table = volTable;
        volCard.Note = (bitlocker.Count == 0 && !p.IsElevated ? "BitLocker status requires administrator rights. " : "") + "Double-click a volume to open it, run Disk Cleanup or manage BitLocker.";

        // ---- Data recovery (Recycle Bin, shadow copies, tools, disk health) ----
        RecoveryCards.Add(s, p);

        if (optical.Count > 0)
        {
            var opt = new InfoTable("Drive", "Name", "Media type", "Manufacturer", "Media loaded");
            foreach (var o in optical)
                opt.Add(Wmi.Str(o, "Drive"), Wmi.Str(o, "Name"), Wmi.Str(o, "MediaType"), Wmi.Str(o, "Manufacturer"), Fmt.YesNo(Wmi.Bool(o, "MediaLoaded")));
            s.AddCard("Optical drives").Table = opt;
        }

        // ---- Cleanup candidates ----
        var cleanup = StorageAnalysis.CleanupCandidates(p.IsElevated);
        var ct = new InfoTable("Location", "Size", "Files", "Path", "Can clean") { ColumnWeights = new[] { 1.8, 0.7, 0.6, 3.0, 1.2 } };
        foreach (var c in cleanup.OrderByDescending(c => c.SizeBytes))
            ct.Add(c, c.SizeBytes > 1L << 30 && c.CanClean ? RowStatus.Warning : RowStatus.None,
                c.Name, c.SizeBytes > 0 ? Fmt.Bytes((ulong)c.SizeBytes, 1) + (c.Complete ? "" : "+") : (c.Complete ? "0 B" : "?"), c.Files > 0 ? c.Files.ToString("N0") + (c.Complete ? "" : "+") : "", c.Path,
                c.CanClean ? (c.NeedsAdmin ? "Yes (admin)" : "Yes") : "Manual");
        var cleanupCard = s.AddCard(CleanupCardTitle, $"{Fmt.Bytes((ulong)cleanup.Sum(c => c.SizeBytes))} in the usual places · cleaning happens in the Disk Cleaner app");
        cleanupCard.Table = ct;
        cleanupCard.Note = "A quick look at the best-known locations, for the report. The Disk Cleaner app (Apps in the navigation) covers these and around ninety more rules, " +
                           "measures each one; its rule-based cleaning deletes system caches outright and sends files in your profile to the Recycle Bin, while the advanced sweep and Slimming rules still copy out-of-profile files to the Restore Center first. Sizes marked + were still counting when the time budget ran out.";

        // Placeholder; the Storage page replaces this card after an on-demand analysis.
        s.AddCard(LargestCardTitle, "Not analysed yet").Add("Status", "Use Analyze system drive to measure every second-level folder and list the largest. This can take a few minutes on large drives and runs in the background.", RowStatus.Info);

        s.Summary = $"{disks.Count} disk(s) · " + (string.IsNullOrEmpty(p.Storage) ? Fmt.Bytes(totalCapacity) : p.Storage);
        return s;
    }

    public const string CleanupCardTitle = "Cleanup candidates";
    public const string LargestCardTitle = "Largest folders";

    /// <summary>Drive letter → BitLocker description. Empty when the provider is unavailable (non-admin).</summary>
    internal static Dictionary<string, string> BitLockerStatus()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Wmi.TryQuery("SELECT * FROM Win32_EncryptableVolume", @"root\cimv2\Security\MicrosoftVolumeEncryption", out var vols, out _))
            return result;

        foreach (var v in vols)
        {
            var letter = Wmi.Str(v, "DriveLetter");
            if (string.IsNullOrEmpty(letter)) continue;
            var protection = Wmi.Int(v, "ProtectionStatus");
            var method = Wmi.Int(v, "EncryptionMethod") switch
            {
                0 => "not encrypted",
                1 => "AES-128 + diffuser",
                2 => "AES-256 + diffuser",
                3 => "AES-128",
                4 => "AES-256",
                5 => "Hardware encryption",
                6 => "XTS-AES-128",
                7 => "XTS-AES-256",
                _ => ""
            };
            var text = protection switch
            {
                1 => "On (" + method + ")",
                0 => Wmi.Int(v, "EncryptionMethod") == 0 ? "Off" : "Suspended (" + method + ")",
                _ => "Unknown"
            };
            result[letter] = text;
        }
        return result;
    }

    private static string MediaFromDescription(string s)
    {
        if (s.Contains("Fixed", StringComparison.OrdinalIgnoreCase)) return "Fixed";
        if (s.Contains("Removable", StringComparison.OrdinalIgnoreCase)) return "Removable";
        if (s.Contains("External", StringComparison.OrdinalIgnoreCase)) return "External";
        return s;
    }

    private static string BusType(int bus, string fallback) => bus switch
    {
        1 => "SCSI",
        2 => "ATAPI",
        3 => "ATA",
        4 => "IEEE 1394",
        5 => "SSA",
        6 => "Fibre Channel",
        7 => "USB",
        8 => "RAID",
        9 => "iSCSI",
        10 => "SAS",
        11 => "SATA",
        12 => "SD",
        13 => "MMC",
        14 => "Virtual",
        15 => "File-backed virtual",
        16 => "Storage Spaces",
        17 => "NVMe",
        18 => "SCM",
        19 => "UFS",
        _ => fallback
    };
}
