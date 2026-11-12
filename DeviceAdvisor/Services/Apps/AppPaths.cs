using System.IO;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// Every folder and file the native apps write to, in one place. Where the data lives depends on how the exe was
/// shipped: the portable package carries a <c>portable.txt</c> beside the exe, and then everything goes to a
/// <c>Data</c> folder next to it, so the whole app travels on a USB stick. Otherwise (the MSI install, or a bare exe)
/// it is the per-user <c>%LocalAppData%\DeviceAdvisor</c>, which an uninstall leaves alone.
/// </summary>
public static class AppPaths
{
    /// <summary>The file whose presence beside the exe turns portable mode on. Its content does not matter.</summary>
    public const string PortableMarker = "portable.txt";

    /// <summary>The folder the running exe is in.</summary>
    public static string ExeFolder { get; } = FindExeFolder();

    private static readonly (string root, bool portable, string? note) Layout = Resolve(ExeFolder, File.Exists(Path.Combine(ExeFolder, PortableMarker)), CanWrite);

    /// <summary>The per-user data folder, %LocalAppData%\DeviceAdvisor.</summary>
    public static string LocalRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceAdvisor");

    public static string Root => Layout.root;

    /// <summary>True when the data lives in the portable <c>Data</c> folder beside the exe.</summary>
    public static bool IsPortable => Layout.portable;

    /// <summary>Why a portable copy fell back to %LocalAppData% (its folder could not be written), or null.</summary>
    public static string? PortableNote => Layout.note;

    /// <summary>
    /// True for a copy that lives under Program Files, which is what the MSI installs. Such a copy never writes beside
    /// itself: an elevated run could, but the files would outlive an uninstall.
    /// </summary>
    public static bool IsInstalled => !IsPortable && IsUnderProgramFiles(ExeFolder);

    /// <summary>
    /// Where the data goes, for a given exe folder: the portable <c>Data</c> folder when the marker is there and the
    /// folder can be written (a read-only stick or share falls back, with the reason), otherwise %LocalAppData%.
    /// </summary>
    internal static (string root, bool portable, string? note) Resolve(string exeFolder, bool markerPresent, Func<string, bool> canWrite)
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceAdvisor");
        if (!markerPresent || exeFolder.Length == 0) return (local, false, null);
        var data = Path.Combine(exeFolder, "Data");
        return canWrite(data)
            ? (data, true, null)
            : (local, false, $"{PortableMarker} is present, but {data} cannot be written, so the data is kept in {local} instead.");
    }

    internal static bool IsUnderProgramFiles(string folder)
    {
        if (folder.Length == 0) return false;
        foreach (var special in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            var pf = Environment.GetFolderPath(special).TrimEnd('\\');
            if (pf.Length > 0 && (folder.Equals(pf, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(pf + "\\", StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    /// <summary>Per-app settings, one JSON object per app key.</summary>
    public static string SettingsFile => Path.Combine(Root, "apps.json");

    /// <summary>Append-only log of every destructive action.</summary>
    public static string ActionLogFile => Path.Combine(Root, "actions.log");

    public static string BackupRoot => Path.Combine(Root, "Backups");

    public static string BackupsFor(string app) => Path.Combine(BackupRoot, app);

    public static string BackupRun(string app, string runId) => Path.Combine(BackupsFor(app), runId);

    public static string ManifestIn(string runFolder) => Path.Combine(runFolder, "manifest.json");

    public static string EnsureRoot()
    {
        Directory.CreateDirectory(Root);
        return Root;
    }

    /// <summary>A run identifier that sorts chronologically and is safe as a folder name.</summary>
    public static string NewRunId() => DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];

    private static string FindExeFolder()
    {
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrEmpty(dir)) return dir.TrimEnd('\\');
        }
        catch
        {
        }
        return AppContext.BaseDirectory.TrimEnd('\\');
    }

    /// <summary>Creates the folder if needed and writes and removes a probe file, the only reliable test on a stick or share.</summary>
    private static bool CanWrite(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, ".write-test-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
