using System.IO;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>
/// The disk-health signals that decide how a recovery should be attempted: SMART reallocated and pending sectors,
/// the Storage Spaces reliability counters, the NTFS dirty bit and a read-only chkdsk scan. Everything here is
/// read-only; nothing repairs, writes or changes a disk.
/// </summary>
public static class DiskHealthService
{
    public sealed record SmartAttribute(int Id, string Name, int Value, int Worst, long Raw, bool IsCritical);

    public sealed record Verdict(string Level, string Headline, string Advice)
    {
        public RowStatus Status => Level switch
        {
            "Stop" => RowStatus.Critical,
            "Image first" => RowStatus.Warning,
            _ => RowStatus.Good
        };
    }

    public sealed class DiskHealth
    {
        public int Index { get; set; }
        public string Model { get; set; } = "";
        public string PnpDeviceId { get; set; } = "";
        public string WmiStatus { get; set; } = "";
        public string StorageHealth { get; set; } = "";
        public string OperationalStatus { get; set; } = "";
        public bool? PredictFailure { get; set; }
        public long Reallocated { get; set; } = -1;
        public long Pending { get; set; } = -1;
        public long Uncorrectable { get; set; } = -1;
        public long ReportedUncorrectable { get; set; } = -1;
        public long CommandTimeouts { get; set; } = -1;
        public long PowerOnHours { get; set; } = -1;
        public int Wear { get; set; } = -1;
        public int Temperature { get; set; } = -1;
        public long ReadErrorsUncorrected { get; set; } = -1;
        public string Source { get; set; } = "";
        public string? Error { get; set; }
        public List<SmartAttribute> Attributes { get; } = new();

        public bool HasSmart => Attributes.Count > 0 || Reallocated >= 0 || Pending >= 0;

        /// <summary>Plain-English recommendation shown in the recovery card and on the disk blade.</summary>
        public Verdict Advice()
        {
            if (PredictFailure == true)
                return new Verdict("Stop", "This disk is predicting its own failure (SMART).",
                    "Stop writing to this disk now. Take a sector-by-sector image first and recover from the image, not from the disk — every further write reduces what can be recovered and can finish the drive off.");
            if (Reallocated > 0 || Pending > 0 || Uncorrectable > 0)
                return new Verdict("Stop", $"SMART reports {(Reallocated > 0 ? Reallocated + " reallocated sector(s)" : "")}{(Reallocated > 0 && Pending > 0 ? " and " : "")}{(Pending > 0 ? Pending + " sector(s) pending reallocation" : "")}{(Uncorrectable > 0 && Reallocated <= 0 && Pending <= 0 ? Uncorrectable + " offline uncorrectable sector(s)" : "")}.",
                    "The surface is losing sectors. Stop writing to this disk, image it while it still reads, and carve the image rather than the drive.");
            if (StorageHealth is "Warning" or "Unhealthy" || WmiStatus.Contains("Pred Fail", StringComparison.OrdinalIgnoreCase))
                return new Verdict("Stop", "Windows reports this disk as " + (StorageHealth.Length > 0 ? StorageHealth.ToLowerInvariant() : WmiStatus) + ".",
                    "Stop writing to this disk and take an image before attempting anything else.");
            if (Wear >= 90)
                return new Verdict("Image first", $"This SSD reports {Wear}% of its write endurance used.",
                    "The drive is near the end of its rated life. Image it before running a deep scan, and replace it.");
            if (!HasSmart)
                return new Verdict("Safe to scan", "No SMART data is available for this disk" + (Elevation.IsElevated() ? " (NVMe drives and USB bridges often do not expose it)." : "; reading it requires administrator rights."),
                    "Nothing suggests a hardware problem, but nothing rules one out either. Recovery scans only read, so they are safe to run; image the disk first if the data is irreplaceable.");
            return new Verdict("Safe to scan", "SMART reports no reallocated or pending sectors.",
                "The disk reads cleanly, so a deep scan can run against it directly. Recover to a different volume so nothing overwrites what you are trying to get back.");
        }
    }

    /// <summary>
    /// Reads SMART for every physical disk. MSStorageDriver_FailurePredictData carries the raw 512-byte attribute
    /// table (30 records of 12 bytes after a 2-byte revision); MSFT_StorageReliabilityCounter covers NVMe drives that
    /// answer no ATA SMART at all. Both need administrator rights.
    /// </summary>
    /// <summary>The last reading, kept so blades built on the UI thread do not re-run four WMI queries each time.</summary>
    public static List<DiskHealth>? Cached { get; private set; }

    public static List<DiskHealth> CachedOrRead()
    {
        if (Cached is not null) return Cached;
        try
        {
            return Read();
        }
        catch
        {
            return new List<DiskHealth>();
        }
    }

    public static List<DiskHealth> Read()
    {
        var result = new List<DiskHealth>();
        var predictStatus = Wmi.Query("SELECT * FROM MSStorageDriver_FailurePredictStatus", @"root\wmi");
        var predictData = Wmi.Query("SELECT * FROM MSStorageDriver_FailurePredictData", @"root\wmi");
        var physical = Wmi.Query("SELECT * FROM MSFT_PhysicalDisk", @"root\microsoft\windows\storage");
        var reliability = Wmi.Query("SELECT * FROM MSFT_StorageReliabilityCounter", @"root\microsoft\windows\storage");

        foreach (var d in Wmi.Query("SELECT Index, Model, PNPDeviceID, Status FROM Win32_DiskDrive").OrderBy(d => Wmi.Int(d, "Index")))
        {
            var index = Wmi.Int(d, "Index");
            var pnp = Wmi.Str(d, "PNPDeviceID");
            var h = new DiskHealth
            {
                Index = index,
                Model = Wmi.Str(d, "Model"),
                PnpDeviceId = pnp,
                WmiStatus = Wmi.Str(d, "Status")
            };

            var pd = physical.FirstOrDefault(x => Wmi.Str(x, "DeviceId") == index.ToString());
            if (pd is not null)
            {
                h.StorageHealth = Wmi.Int(pd, "HealthStatus") switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => "" };
                h.OperationalStatus = Wmi.Str(pd, "OperationalStatus");
                var rel = reliability.FirstOrDefault(r => Wmi.Str(r, "DeviceId") == Wmi.Str(pd, "DeviceId") || Wmi.Str(r, "__PATH").Contains("ObjectId=\"{" + Wmi.Str(pd, "ObjectId"), StringComparison.OrdinalIgnoreCase));
                if (rel is not null)
                {
                    h.Wear = SafeInt(rel, "Wear");
                    h.Temperature = SafeInt(rel, "Temperature");
                    h.PowerOnHours = SafeLong(rel, "PowerOnHours");
                    h.ReadErrorsUncorrected = SafeLong(rel, "ReadErrorsUncorrected");
                    h.Source = "MSFT_StorageReliabilityCounter";
                }
            }

            var status = predictStatus.FirstOrDefault(s => Match(Wmi.Str(s, "InstanceName"), pnp));
            if (status is not null) h.PredictFailure = Wmi.Bool(status, "PredictFailure");

            var data = predictData.FirstOrDefault(s => Match(Wmi.Str(s, "InstanceName"), pnp));
            if (data is not null)
            {
                try
                {
                    if (data["VendorSpecific"] is byte[] raw) ParseSmart(h, raw);
                }
                catch
                {
                }
            }
            else if (h.PredictFailure is null && !Elevation.IsElevated())
            {
                h.Error = "SMART attributes require administrator rights (root\\wmi MSStorageDriver_FailurePredictData).";
            }
            result.Add(h);
        }
        Cached = result;
        return result;
    }

    private static bool Match(string instanceName, string pnp)
    {
        if (instanceName.Length == 0 || pnp.Length == 0) return false;
        // InstanceName is the PNP device id with an interface suffix, e.g. "SCSI\Disk&Ven...\5&12&0&000000_0".
        var trimmed = instanceName.EndsWith("_0", StringComparison.Ordinal) ? instanceName[..^2] : instanceName;
        return trimmed.Equals(pnp, StringComparison.OrdinalIgnoreCase) || instanceName.StartsWith(pnp, StringComparison.OrdinalIgnoreCase);
    }

    private static int SafeInt(System.Management.ManagementBaseObject o, string p) => Wmi.Has(o, p) ? Wmi.Int(o, p) : -1;
    private static long SafeLong(System.Management.ManagementBaseObject o, string p) => Wmi.Has(o, p) ? Wmi.Long(o, p) : -1;

    /// <summary>The attributes worth naming; everything else is reported by number.</summary>
    internal static string AttributeName(int id) => id switch
    {
        1 => "Raw read error rate", 3 => "Spin-up time", 4 => "Start/stop count", 5 => "Reallocated sectors",
        7 => "Seek error rate", 9 => "Power-on hours", 10 => "Spin retry count", 12 => "Power cycle count",
        170 => "Reserved block count", 171 => "Program fail count", 172 => "Erase fail count", 173 => "Wear levelling count",
        174 => "Unexpected power loss", 175 => "Program fail count (chip)", 177 => "Wear range delta", 179 => "Used reserved block count",
        181 => "Program fail count (total)", 182 => "Erase fail count (total)", 183 => "SATA downshift errors",
        184 => "End-to-end error", 187 => "Reported uncorrectable errors", 188 => "Command timeout",
        190 => "Airflow temperature", 191 => "G-sense error rate", 192 => "Unsafe shutdown count", 193 => "Load/unload cycles",
        194 => "Temperature", 195 => "Hardware ECC recovered", 196 => "Reallocation events",
        197 => "Current pending sectors", 198 => "Offline uncorrectable sectors", 199 => "UltraDMA CRC errors",
        200 => "Write error rate", 231 => "SSD life left", 232 => "Endurance remaining", 233 => "Media wear-out indicator",
        241 => "Total LBAs written", 242 => "Total LBAs read", 246 => "Total host sector writes",
        _ => "Attribute " + id
    };

    /// <summary>Attributes whose non-zero raw value means the media is failing.</summary>
    private static bool IsCritical(int id) => id is 5 or 10 or 184 or 187 or 188 or 196 or 197 or 198 or 201;

    internal static void ParseSmart(DiskHealth h, byte[] raw)
    {
        if (raw.Length < 14) return;
        h.Source = h.Source.Length > 0 ? h.Source + " + SMART" : "MSStorageDriver_FailurePredictData";
        for (var offset = 2; offset + 12 <= raw.Length; offset += 12)
        {
            var id = raw[offset];
            if (id == 0) continue;
            var value = raw[offset + 3];
            var worst = raw[offset + 4];
            long rawValue = 0;
            for (var i = 0; i < 6; i++) rawValue |= (long)raw[offset + 5 + i] << (8 * i);
            h.Attributes.Add(new SmartAttribute(id, AttributeName(id), value, worst, rawValue, IsCritical(id)));
            switch (id)
            {
                case 5: h.Reallocated = rawValue; break;
                case 9: if (h.PowerOnHours < 0) h.PowerOnHours = rawValue & 0xFFFFFFFF; break;
                case 187: h.ReportedUncorrectable = rawValue; break;
                case 188: h.CommandTimeouts = rawValue & 0xFFFF; break;
                case 194: if (h.Temperature < 0) h.Temperature = (int)(rawValue & 0xFF); break;
                case 197: h.Pending = rawValue; break;
                case 198: h.Uncorrectable = rawValue; break;
                case 231:
                case 233: if (h.Wear < 0 && value <= 100) h.Wear = 100 - value; break;
            }
        }
    }

    // ------------------------------------------------------------------ file system state
    /// <summary>fsutil dirty query &lt;drive&gt; — a dirty volume needs chkdsk before anything else is attempted. Needs admin.</summary>
    public static async Task<(bool? dirty, string message)> DirtyAsync(string volume)
    {
        var drive = volume.TrimEnd('\\');
        if (!Elevation.IsElevated()) return Remember(drive, (null, "Reading the dirty bit requires administrator rights (fsutil dirty query)."));
        var r = await ManagementService.RunAsync("fsutil.exe", "dirty query " + drive, 60, 1).ConfigureAwait(false);
        var text = r.Message.Trim();
        if (text.Contains("is NOT Dirty", StringComparison.OrdinalIgnoreCase)) return Remember(drive, (false, text));
        if (text.Contains("is Dirty", StringComparison.OrdinalIgnoreCase)) return Remember(drive, (true, text));
        return Remember(drive, (null, text.Length > 0 ? text : "fsutil gave no answer."));
    }

    private static readonly Dictionary<string, (bool? dirty, string message)> DirtyCache = new(StringComparer.OrdinalIgnoreCase);

    private static (bool? dirty, string message) Remember(string drive, (bool? dirty, string message) result)
    {
        lock (DirtyCache) DirtyCache[drive] = result;
        return result;
    }

    /// <summary>The dirty bit as the collector last read it; blades are built on the UI thread and must not shell out.</summary>
    public static (bool? dirty, string message) DirtyCached(string volume)
    {
        lock (DirtyCache)
        {
            if (DirtyCache.TryGetValue(volume.TrimEnd('\\'), out var v)) return v;
        }
        return (null, Elevation.IsElevated() ? "Not read yet; use Re-check on the Data recovery card." : "Reading the dirty bit requires administrator rights (fsutil dirty query).");
    }

    /// <summary>Text for the dirty bit, and whether it should be shown as a warning.</summary>
    public static (string text, RowStatus status) DirtyText(string volume)
    {
        var (dirty, message) = DirtyCached(volume);
        return dirty switch
        {
            true => ($"{volume.TrimEnd('\\')} is marked dirty: Windows has recorded a problem and will check it at the next restart. Run chkdsk before recovering anything, and image the disk first if the data matters.", RowStatus.Warning),
            false => ("Clean — the volume is not flagged for a check at the next restart.", RowStatus.Good),
            _ => (message, RowStatus.Info)
        };
    }

    /// <summary>
    /// chkdsk /scan — the online, read-only NTFS scan. It never repairs and never dismounts the volume, but it does
    /// take minutes on a large disk, so it runs as a cancellable background task.
    /// </summary>
    public static async Task<ActionResult> ScanAsync(string volume, IProgress<string> progress, CancellationToken ct)
    {
        if (!Elevation.IsElevated()) return ActionResult.Failure("chkdsk /scan requires administrator rights. Use Restart as administrator in the top bar.");
        var drive = volume.TrimEnd('\\');
        progress.Report("chkdsk " + drive + " /scan — read-only online scan…");
        var (exit, output, elapsed) = await ScannerService.RunWithHeartbeatAsync("chkdsk.exe", drive + " /scan /perf", null, "chkdsk " + drive, progress, ct);
        if (exit == ScannerService.ExitCancelled) return ActionResult.Failure("Cancelled after " + Fmt.Duration(elapsed) + ".");
        if (ScannerService.IsSentinelExit(exit)) return ActionResult.Failure("chkdsk could not be started. " + output);
        var tail = string.Join("\n", output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).TakeLast(6));
        // chkdsk: 0 = no problems, 1 = problems found and fixed, 2 = could not check / cleanup needed, 3 = could not check.
        var meaning = exit switch
        {
            0 => "No problems were found on " + drive + ".",
            1 => "Problems were found. Run chkdsk " + drive + " /spotfix (or /f from a restart) to repair them — but image the disk first if the data matters.",
            2 => "The scan could not complete; the volume may need to be checked at restart.",
            3 => "The volume could not be checked.",
            _ => "chkdsk finished with exit code " + exit + "."
        };
        return new ActionResult(exit == 0, $"{meaning} Took {Fmt.Duration(elapsed)}.\n{tail}");
    }

    /// <summary>File system of a volume, used to decide which recovery modes apply.</summary>
    public static string FileSystem(string volume)
    {
        try
        {
            var d = new DriveInfo(volume.TrimEnd('\\') + "\\");
            return d.IsReady ? d.DriveFormat : "";
        }
        catch
        {
            return "";
        }
    }
}
