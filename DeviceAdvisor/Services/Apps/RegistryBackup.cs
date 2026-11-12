using System.IO;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// Registry Health's seam onto the shared registry half of the safety rail. The export is
/// <see cref="DiskCleanerService.ExportRegistryKeyAsync"/> (the same one the Disk Cleaner and the Uninstaller use) and
/// the way back is the Restore Center's <see cref="FileOps.RestoreRun"/>, which merges every export of a run back with
/// <c>reg import</c>. The export gates the change: no export, no change.
/// </summary>
public static class RegistryBackup
{
    /// <summary>The folder that holds a run's contents exports (and, below it, deleted-keys\ for whole keys).</summary>
    public static string FolderIn(string runFolder) => FileOps.RegistryExportFolder(runFolder, RegistryExportKind.Contents);

    /// <summary>
    /// Writes a .reg export of one key (and everything under it) into the run before it changes.
    /// </summary>
    /// <param name="hive">HKCU or HKLM.</param>
    /// <param name="wholeKeyDeleted">
    /// True when the fix deletes the key itself (a whole-key export, which the Restore Center leaves alone if the key
    /// exists again); false when it removes or clears values inside a key that stays (a contents export, always merged back).
    /// </param>
    public static Task<ActionResult> ExportKeyAsync(string app, string hive, string keyPath, FileOps.Run run, bool wholeKeyDeleted) =>
        DiskCleanerService.ExportRegistryKeyAsync(hive, keyPath, run, app, wholeKeyDeleted ? RegistryExportKind.WholeKey : RegistryExportKind.Contents);

    /// <summary>
    /// Backs up only the named values of a key that stays (a value removed, a sound set to (None)): their exact type
    /// and bytes, in the run's <c>registry\values</c> folder. Call <see cref="RecordValuesAfter"/> once they have changed.
    /// </summary>
    public static (ActionResult Result, string? File) SaveValues(string app, string hive, string keyPath, IEnumerable<string> names, FileOps.Run run)
    {
        var (r, file) = RegistryValueBackup.Save(app, hive, keyPath, names, run);
        return (r, r.Ok ? file : null);
    }

    /// <summary>Records what the fix left in each backed-up value, so a restore leaves alone any that changed later.</summary>
    public static void RecordValuesAfter(string file) => RegistryValueBackup.RecordAfter(file);

    /// <summary>Every registry backup a run holds, of every kind.</summary>
    public static string[] Exports(string runFolder) => FileOps.RegistryExports(runFolder).ToArray();

    /// <summary>The first key an export names, which says which hive it writes to on import.</summary>
    public static string? FirstKey(string regFile) => FileOps.RegistryExportKey(regFile);

    public static bool IsMachineWide(string regFile) =>
        FirstKey(regFile)?.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Why a registry-only run cannot be put back right now, or null when it can.</summary>
    public static string? RestoreBlockedReason(string runFolder, bool elevated)
    {
        var exports = Exports(runFolder);
        if (exports.Length == 0) return null;
        if (!elevated && exports.All(IsMachineWide))
            return "Every key in this run is machine-wide (HKLM); merging it back needs administrator rights. Use “Restart as administrator”.";
        return null;
    }

    /// <summary>The Restore Center's restore of a run, found by its id. What "Restore this run" does.</summary>
    public static ActionResult RestoreRun(string app, string runId, bool overwrite = false)
    {
        var run = FileOps.ListRuns(app).FirstOrDefault(r => r.RunId == runId);
        return run is null
            ? ActionResult.Failure("Run " + runId + " is not in the Restore Center.")
            : FileOps.RestoreRun(run, overwrite, null, CancellationToken.None);
    }
}
