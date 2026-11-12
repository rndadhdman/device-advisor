using System.Diagnostics;
using System.IO;
using DeviceAdvisor.Services.Apps;

namespace DeviceAdvisor.Services;

/// <summary>
/// Release packaging: one version everywhere (the assembly, the exe's file version that the MSI and Settings > Apps
/// show, the reports), the short form in the title bar, where the data lives for the portable package, the MSI install
/// under Program Files and a bare exe, and that this copy resolves as expected. Pure checks plus read-only live ones.
/// </summary>
public static partial class SelfTest
{
    private static void ReleaseTests()
    {
        DfGuarded("Release · version", () =>
        {
            const string area = "Release · version";
            var exe = Environment.ProcessPath ?? "";
            var file = File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe) : null;
            var fileVersion = file is null ? "" : $"{file.FileMajorPart}.{file.FileMinorPart}.{file.FileBuildPart}";
            DfCheck(area, AppInfo.Version.Length > 0 && JsonReportService.Version == AppInfo.Version && fileVersion == AppInfo.Version,
                $"one version everywhere: {AppInfo.Version} (the exe's file version {fileVersion}, the reports {JsonReportService.Version})");
            DfCheck(area, AppInfo.Short("1.0.0") == "1.0" && AppInfo.Short("2.1.0") == "2.1" && AppInfo.Short("1.2.3") == "1.2.3" &&
                          AppInfo.Short("1.0.0-rc.1") == "1.0.0-rc.1" && AppInfo.Short("10.0.0") == "10.0",
                $"the title bar shows {AppInfo.VersionLabel} (1.0.0 → 1.0, 1.2.3 and pre-releases unchanged)");
        });

        DfGuarded("Release · data folder", () =>
        {
            const string area = "Release · data folder";
            var local = AppPaths.LocalRoot;
            var stick = @"E:\DeviceAdvisor";
            var none = AppPaths.Resolve(stick, markerPresent: false, _ => true);
            var portable = AppPaths.Resolve(stick, markerPresent: true, _ => true);
            var readOnly = AppPaths.Resolve(stick, markerPresent: true, _ => false);
            DfCheck(area, none == (local, false, null) && portable.root == @"E:\DeviceAdvisor\Data" && portable.portable && portable.note is null &&
                          readOnly.root == local && !readOnly.portable && readOnly.note?.Contains("cannot be written") == true,
                "portable.txt beside the exe puts the data in Data beside it; without it, or on a read-only stick (with the reason), it is %LocalAppData%\\DeviceAdvisor");

            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            DfCheck(area, AppPaths.IsUnderProgramFiles(Path.Combine(pf, "Device Advisor")) && AppPaths.IsUnderProgramFiles(Path.Combine(pf86, "Tools")) &&
                          !AppPaths.IsUnderProgramFiles(pf + "X\\Device Advisor") && !AppPaths.IsUnderProgramFiles(@"D:\Tools\Device Advisor") && !AppPaths.IsUnderProgramFiles(""),
                "an exe under Program Files counts as the installed copy (and logs to %LocalAppData%); a look-alike folder name or another drive does not");

            var here = AppPaths.ExeFolder;
            var expected = File.Exists(Path.Combine(here, AppPaths.PortableMarker)) ? "Portable" : AppPaths.IsUnderProgramFiles(here) ? "Installed" : "";
            DfCheck(area, AppInfo.Edition == expected && (AppPaths.IsPortable ? AppPaths.Root.StartsWith(here, StringComparison.OrdinalIgnoreCase) : AppPaths.Root == local || AppPaths.PortableNote is not null),
                $"this copy: {(AppInfo.Edition.Length > 0 ? AppInfo.Edition : "a standalone exe")}, data in {AppPaths.Root}");
            DfCheck(area, ScannerService.RootFolder == Path.Combine(AppPaths.Root, "Scanners") && ScanHistory.DefaultFolder == Path.Combine(AppPaths.Root, "history") &&
                          ShadowCopyService.RootFolder == Path.Combine(local, "Recovery"),
                "downloaded scanners and scan history follow the data folder; shadow-copy mount points stay on this PC (a FAT32 or exFAT stick cannot hold their links)");
        });
    }
}
