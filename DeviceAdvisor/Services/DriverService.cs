using System.IO;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>Signed-driver inventory (Win32_PnPSignedDriver) and pnputil-based driver package management.</summary>
public static class DriverService
{
    public static List<DriverItem> List()
    {
        var list = new List<DriverItem>();
        foreach (var d in Wmi.Query("SELECT DeviceName, DeviceID, DeviceClass, DriverVersion, DriverDate, DriverProviderName, IsSigned, Signer, InfName, Manufacturer, Description, HardWareID FROM Win32_PnPSignedDriver WHERE DeviceName IS NOT NULL"))
        {
            var item = new DriverItem
            {
                DeviceName = Wmi.Str(d, "DeviceName"),
                DeviceId = Wmi.Str(d, "DeviceID"),
                DeviceClass = Wmi.Str(d, "DeviceClass"),
                Version = Wmi.Str(d, "DriverVersion"),
                Date = Wmi.Date(d, "DriverDate"),
                Provider = Wmi.Str(d, "DriverProviderName"),
                IsSigned = Wmi.Bool(d, "IsSigned") ?? false,
                Signer = Wmi.Str(d, "Signer"),
                InfName = Wmi.Str(d, "InfName"),
                Manufacturer = Wmi.Str(d, "Manufacturer"),
                Description = Wmi.Str(d, "Description"),
                HardwareId = Wmi.Str(d, "HardWareID")
            };
            if (item.DeviceName.Length == 0) continue;
            list.Add(item);
        }
        return list.OrderBy(d => d.Provider.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)).ThenBy(d => d.DeviceClass).ThenBy(d => d.DeviceName).ToList();
    }

    public static Task<ActionResult> ExportAsync(DriverItem d, string folder)
    {
        if (!d.IsThirdParty) return Task.FromResult(ActionResult.Failure("Only third-party (oemNN.inf) driver packages can be exported."));
        Directory.CreateDirectory(folder);
        return ManagementService.RunAsync("pnputil.exe", $"/export-driver {d.InfName} \"{folder}\"", 120);
    }

    public static Task<ActionResult> UninstallPackageAsync(DriverItem d)
    {
        if (!d.IsThirdParty) return Task.FromResult(ActionResult.Failure("Inbox Windows drivers cannot be removed."));
        return ManagementService.RunAsync("pnputil.exe", $"/delete-driver {d.InfName} /uninstall /force", 300, 3010);
    }

    public static string ExportFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DeviceAdvisor", "Drivers");
}
