using System.IO;
using DeviceAdvisor.Services.Apps;

namespace DeviceAdvisor.Services;

/// <summary>
/// Registry export names: a long key path is cut and hashed so a run folder stays under MAX_PATH, two long keys that
/// share a prefix stay apart, and an export never replaces another one in the same run (two keys can map to one name,
/// and reg.exe's <c>/y</c> would otherwise drop the earlier backup). Works in a temp folder; nothing is exported.
/// </summary>
public static partial class SelfTest
{
    private static void RegistryExportNameTests()
    {
        DfGuarded("Restore · export names", () =>
        {
            const string area = "Restore · export names";
            var dir = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-selftest-regnames-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            try
            {
                var shortFile = DiskCleanerService.RegistryExportFile(dir, "HKCU", @"Software\Vendor\App");
                DfCheck(area, Path.GetFileName(shortFile) == "HKCU_Software_Vendor_App.reg", $"a short key keeps its readable name ({Path.GetFileName(shortFile)})");

                var deep = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages\" + new string('x', 120);
                var a = DiskCleanerService.RegistryExportFile(dir, "HKCU", deep + @"\One");
                var b = DiskCleanerService.RegistryExportFile(dir, "HKCU", deep + @"\Two");
                var nameA = Path.GetFileNameWithoutExtension(a);
                DfCheck(area, nameA.Length <= DiskCleanerService.MaxExportName && nameA.Contains('~') && a != b,
                    $"a {deep.Length + 4}-character key becomes a {nameA.Length}-character name with a hash, and two long keys with one prefix stay apart");

                File.WriteAllText(shortFile, "first");
                var clash = DiskCleanerService.RegistryExportFile(dir, "HKCU", @"Software\Vendor_App");
                File.WriteAllText(clash, "second");
                var third = DiskCleanerService.RegistryExportFile(dir, "HKCU", @"Software\Vendor\App");
                DfCheck(area, clash != shortFile && third != shortFile && third != clash && File.ReadAllText(shortFile) == "first",
                    $"an existing export is never replaced: Vendor\\App and Vendor_App, then the same key again, get {Path.GetFileName(clash)} and {Path.GetFileName(third)}");
            }
            finally
            {
                try
                {
                    Directory.Delete(dir, true);
                }
                catch
                {
                }
            }
        });
    }
}
