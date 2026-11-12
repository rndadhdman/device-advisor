using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

/// <summary>
/// The "Data recovery" block of the Storage page: what can still be recovered on this device (Recycle Bin, shadow
/// copies), which tools are available to recover it, and whether the disks are healthy enough to scan directly.
/// Everything here is read-only.
/// </summary>
internal static class RecoveryCards
{
    public const string RecoveryCardTitle = "Data recovery";
    public const string RecycleBinCardTitle = "Recycle Bin";
    public const string ShadowCardTitle = "Previous versions (shadow copies)";

    /// <summary>Most recent deleted items listed on the Storage page; the rest are reachable from the Recycle Bin itself.</summary>
    public const int MaxBinRows = 400;

    public static void Add(ReportSection section, SystemProfile profile)
    {
        var elevated = profile.IsElevated;
        var bin = SafeBinItems(out var denied);
        var binSummary = RecycleBinService.Summary();
        var shadows = SafeShadows();
        var tools = RecoveryToolService.Catalog();
        var health = SafeHealth();
        var protection = SafeProtection(elevated);

        // ---------------------------------------------------------------- overview card
        var card = section.AddCard(RecoveryCardTitle, "What can still be recovered on this device, and with what");
        var binBytes = binSummary.Ok ? binSummary.Bytes : bin.Sum(i => Math.Max(0, i.SizeBytes));
        var binCount = binSummary.Ok ? binSummary.Items : bin.Count;
        card.Add("Recycle Bin", binCount == 0
                ? "Empty — nothing waiting to be undeleted"
                : $"{binCount:N0} item(s), {Fmt.Bytes(binBytes)}, on " + string.Join(", ", bin.Select(i => i.Volume).Distinct().DefaultIfEmpty("this device")),
            binCount > 0 ? RowStatus.Info : RowStatus.None);
        card.Add("Shadow copies", shadows.Count == 0
                ? "None. Nothing can be recovered from a previous version until System Protection has taken one."
                : $"{shadows.Count} across {shadows.Select(s => s.Drive.Length > 0 ? s.Drive : s.VolumeName).Distinct().Count()} volume(s); newest {Fmt.DateTime(shadows[0].Created)}",
            shadows.Count == 0 ? RowStatus.Warning : RowStatus.Good);
        card.Add("System Protection", ProtectionText(protection, shadows), ProtectionStatus(protection, shadows));
        if (protection.Storage.Count > 0)
            card.Add("Space reserved for previous versions", string.Join(" · ", protection.Storage.Select(s => $"{s.Drive} {s.Used} used of {s.Maximum}")));
        var winfr = tools.First(t => t.Key == RecoveryToolService.WinfrKey);
        card.Add("Windows File Recovery (winfr)", winfr.IsAvailable
            ? "Installed — deleted files can be recovered from NTFS (Regular) or any file system (Extensive)"
            : "Not installed. Install it free from the Microsoft Store to undelete files that are no longer in the Recycle Bin.", winfr.IsAvailable ? RowStatus.Good : RowStatus.Info);
        var photorec = tools.First(t => t.Key == RecoveryToolService.PhotoRecKey);
        card.Add("PhotoRec / TestDisk", photorec.IsAvailable
            ? "Downloaded " + photorec.Version + " — raw carving and partition repair are available"
            : "Not downloaded. Fetched from cgsecurity.org on demand for raw carving when the file system itself is gone.", photorec.IsAvailable ? RowStatus.Good : RowStatus.None);
        var imager = tools.First(t => t.Key == RecoveryToolService.ImagerKey);
        card.Add("Imaging", imager.IsAvailable
            ? "Disk2vhd " + imager.Version + " is ready — image a disk before recovering from it"
            : "Disk2vhd is not downloaded. Best practice is to image a failing disk first and recover from the copy.", imager.IsAvailable ? RowStatus.Good : RowStatus.None);
        var worst = health.Select(h => h.Advice()).OrderBy(v => v.Level == "Stop" ? 0 : v.Level == "Image first" ? 1 : 2).FirstOrDefault();
        if (worst is not null)
            card.Add("Disk health verdict", worst.Level + " — " + worst.Headline, worst.Status);
        var dirty = ReadDirtyBits();
        card.Add("File system state", dirty.text, dirty.status);
        if (!elevated)
            card.Add("Scan mode", "Running as a standard user: shadow copies cannot be created or mounted, SMART attributes and chkdsk are unavailable, and only this account's deleted items are listed.", RowStatus.Warning);

        var toolTable = new InfoTable("Tool", "Recovers", "Status", "Administrator") { ColumnWeights = new[] { 2.0, 2.6, 2.0, 1.0 } };
        foreach (var t in tools)
            toolTable.Add(t, t.IsAvailable ? RowStatus.Good : t.Kind == RecoveryToolKind.Builtin ? RowStatus.Warning : RowStatus.None,
                t.Name, t.Purpose, t.StatusText, t.RequiresAdmin ? "Required" : "No");
        card.Table = toolTable;
        card.Status = binCount > 0 || shadows.Count > 0 ? RowStatus.Good : RowStatus.Info;
        card.StatusText = binCount > 0 || shadows.Count > 0 ? "Recovery possible" : "Nothing staged";
        card.Note = "Double-click a tool for what it does, how it is driven and the actions it offers. Recovered files always go to a different volume than the one being read.";

        // ---------------------------------------------------------------- Recycle Bin card
        var binCard = section.AddCard(RecycleBinCardTitle, binCount == 0 ? "Empty" : $"{binCount:N0} item(s) · {Fmt.Bytes(binBytes)}");
        if (bin.Count == 0)
        {
            binCard.Add("Status", denied.Count > 0
                ? "No items this account can read. " + string.Join("; ", denied.Take(3))
                : "Nothing is in the Recycle Bin on any volume. Files removed with Shift+Delete never go there — use Windows File Recovery or PhotoRec for those.", denied.Count > 0 ? RowStatus.Info : RowStatus.None);
        }
        else
        {
            var t = new InfoTable("Name", "Original location", "Drive", "Type", "Size", "Deleted", "Account") { ColumnWeights = new[] { 2.0, 3.2, 0.6, 0.7, 0.8, 1.2, 1.4 } };
            foreach (var i in bin.Take(MaxBinRows))
                t.Add(i, i.DataMissing ? RowStatus.Warning : RowStatus.None,
                    Ellipsis(i.Name, 46), Ellipsis(i.OriginalFolder, 62), i.Volume, i.Kind,
                    i.SizeBytes > 0 ? Fmt.Bytes(i.SizeBytes) : "", Fmt.DateTime(i.Deleted), i.IsCurrentUser ? "You" : i.Account);
            binCard.Table = t;
            binCard.Note = (bin.Count > MaxBinRows ? $"The {MaxBinRows} most recently deleted items of {bin.Count} are listed. " : "")
                           + "Double-click an item to put it back where it came from. Items marked with a warning have lost their content ($R file) and only the metadata record is left."
                           + (denied.Count > 0 ? " Some folders could not be read: " + string.Join("; ", denied.Take(3)) : "");
        }

        // ---------------------------------------------------------------- shadow copies card
        var shadowCard = section.AddCard(ShadowCardTitle, shadows.Count == 0 ? "None" : $"{shadows.Count} copy/copies");
        if (shadows.Count == 0)
        {
            shadowCard.Add("Status", protection.GloballyDisabled
                ? "System Protection is switched off on this device, so Windows keeps no previous versions. Turn it on from a volume to start keeping them."
                : "No shadow copies exist yet. Turn System Protection on for a volume, or create a copy now, so today's files can be recovered later.", RowStatus.Warning);
        }
        else
        {
            var t = new InfoTable("Taken", "Volume", "Age", "State", "Client accessible", "Persistent", "Mounted at", "ID") { ColumnWeights = new[] { 1.4, 0.8, 1.0, 1.0, 1.0, 0.8, 2.0, 2.0 } };
            foreach (var s in shadows)
                t.Add(s, s.ClientAccessible ? RowStatus.Good : RowStatus.None,
                    Fmt.DateTime(s.Created), s.Drive.Length > 0 ? s.Drive : "(no letter)", s.Age, s.State,
                    Fmt.YesNo(s.ClientAccessible), Fmt.YesNo(s.Persistent), s.MountPoint, s.Id);
            shadowCard.Table = t;
            shadowCard.Note = "Double-click a copy to browse it, restore a folder out of it, or unmount it. Device Advisor never deletes a shadow copy.";
        }

        // ---------------------------------------------------------------- disk health card rows folded into the disks table's blade
        if (health.Count > 0)
        {
            var hc = section.AddCard(HealthCardTitle, "SMART and file-system signals that decide how a recovery should be attempted");
            var t = new InfoTable("Disk", "Model", "Health", "Reallocated", "Pending", "Uncorrectable", "Hours", "Verdict") { ColumnWeights = new[] { 0.9, 2.4, 1.0, 1.0, 0.9, 1.1, 0.8, 2.6 } };
            foreach (var h in health)
            {
                var v = h.Advice();
                t.Add(null, v.Status,
                    "Disk " + h.Index, h.Model,
                    h.StorageHealth.Length > 0 ? h.StorageHealth : h.WmiStatus,
                    h.Reallocated >= 0 ? h.Reallocated.ToString("N0") : "—",
                    h.Pending >= 0 ? h.Pending.ToString("N0") : "—",
                    h.Uncorrectable >= 0 ? h.Uncorrectable.ToString("N0") : "—",
                    h.PowerOnHours >= 0 ? h.PowerOnHours.ToString("N0") : "—",
                    v.Level + " — " + v.Headline);
            }
            hc.Table = t;
            hc.Note = elevated
                ? "SMART attributes come from MSStorageDriver_FailurePredictData; NVMe drives and USB enclosures often report nothing, which is not itself a fault. Double-click a disk in Physical disks for the full attribute list and the recovery actions."
                : "SMART attributes need administrator rights, so only the Windows health status is shown. Use Restart as administrator for the full picture.";
        }
    }

    public const string HealthCardTitle = "Disk health for recovery";

    /// <summary>
    /// Reads the NTFS dirty bit for every local volume once, at collect time, so the blades can show it without
    /// shelling out on the UI thread. A dirty volume is the strongest signal that nothing should be written to it.
    /// </summary>
    private static (string text, RowStatus status) ReadDirtyBits()
    {
        var dirty = new List<string>();
        var clean = new List<string>();
        var unknown = "";
        foreach (var drive in RecycleBinService.Volumes())
        {
            try
            {
                var (state, message) = DiskHealthService.DirtyAsync(drive).GetAwaiter().GetResult();
                if (state == true) dirty.Add(drive);
                else if (state == false) clean.Add(drive);
                else unknown = message;
            }
            catch
            {
            }
        }
        if (dirty.Count > 0)
            return (string.Join(", ", dirty) + " " + (dirty.Count == 1 ? "is" : "are") + " marked dirty: Windows has recorded a problem and will check "
                    + (dirty.Count == 1 ? "it" : "them") + " at the next restart. Run chkdsk before recovering anything, and image the disk first if the data matters.", RowStatus.Warning);
        if (clean.Count > 0) return ("No volume is marked dirty (" + string.Join(", ", clean) + " checked with fsutil dirty query).", RowStatus.Good);
        return (unknown.Length > 0 ? unknown : "The dirty bit could not be read.", RowStatus.Info);
    }

    /// <summary>Keeps one long path from stretching a table column; the blade always shows the full value.</summary>
    private static string Ellipsis(string s, int max) =>
        s.Length <= max ? s : s.Substring(0, max / 2 - 1) + "…" + s.Substring(s.Length - (max / 2 - 2));

    private static string ProtectionText(ShadowCopyService.ProtectionState p, List<ShadowCopyItem> shadows)
    {
        if (p.GloballyDisabled) return "Disabled for this device (DisableSR). Windows keeps no restore points or previous versions.";
        var bits = new List<string>();
        if (p.RestorePoints >= 0) bits.Add(p.RestorePoints == 0 ? "no restore points" : p.RestorePoints + " restore point(s)");
        if (p.Storage.Count > 0) bits.Add("protected volumes: " + string.Join(", ", p.Storage.Select(s => s.Drive)));
        else if (shadows.Count > 0) bits.Add("shadow copies exist, so it is on for at least one volume");
        if (p.Error is not null) bits.Add(p.Error);
        return bits.Count == 0 ? "Unknown" : string.Join(" · ", bits);
    }

    private static RowStatus ProtectionStatus(ShadowCopyService.ProtectionState p, List<ShadowCopyItem> shadows)
    {
        if (p.GloballyDisabled) return RowStatus.Warning;
        if (p.Storage.Count > 0 || shadows.Count > 0) return RowStatus.Good;
        return RowStatus.Warning;
    }

    private static List<RecycleBinItem> SafeBinItems(out List<string> denied)
    {
        try
        {
            return RecycleBinService.Items(null, out denied);
        }
        catch (Exception ex)
        {
            denied = new List<string> { ex.Message };
            return new List<RecycleBinItem>();
        }
    }

    private static List<ShadowCopyItem> SafeShadows()
    {
        try
        {
            return ShadowCopyService.List();
        }
        catch
        {
            return new List<ShadowCopyItem>();
        }
    }

    private static List<DiskHealthService.DiskHealth> SafeHealth()
    {
        try
        {
            return DiskHealthService.Read();
        }
        catch
        {
            return new List<DiskHealthService.DiskHealth>();
        }
    }

    private static ShadowCopyService.ProtectionState SafeProtection(bool elevated)
    {
        try
        {
            // Safe from any thread: ProtectionAsync and RunAsync never resume on the caller's context (ConfigureAwait(false)),
            // so waiting for vssadmin here cannot deadlock.
            return ShadowCopyService.ProtectionAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            return new ShadowCopyService.ProtectionState(false, -1, new List<ShadowStorageItem>(), ex.Message);
        }
    }
}
