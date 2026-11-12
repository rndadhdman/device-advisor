using System.Globalization;
using System.Net;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Collectors;

internal static class OperatingSystemCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("os", "Operating system", "", "Windows edition, build, identity and licensing");

        var os = Wmi.First("SELECT * FROM Win32_OperatingSystem");
        var cs = Wmi.First("SELECT * FROM Win32_ComputerSystem");

        const string cvPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        var caption = Wmi.Str(os, "Caption").Replace("Microsoft ", "").Trim();
        if (string.IsNullOrEmpty(caption)) caption = Reg.GetString(RegistryHive.LocalMachine, cvPath, "ProductName") ?? "Windows";
        var displayVersion = Reg.GetString(RegistryHive.LocalMachine, cvPath, "DisplayVersion")
                             ?? Reg.GetString(RegistryHive.LocalMachine, cvPath, "ReleaseId") ?? "";
        var currentBuild = Reg.GetString(RegistryHive.LocalMachine, cvPath, "CurrentBuild") ?? Wmi.Str(os, "BuildNumber");
        var ubr = Reg.GetInt(RegistryHive.LocalMachine, cvPath, "UBR");
        var fullBuild = ubr is null ? currentBuild : $"{currentBuild}.{ubr}";
        var edition = Reg.GetString(RegistryHive.LocalMachine, cvPath, "EditionID") ?? "";
        var installDate = Wmi.Date(os, "InstallDate");
        var lastBoot = Wmi.Date(os, "LastBootUpTime");
        var uptime = lastBoot is null ? TimeSpan.Zero : DateTime.Now - lastBoot.Value;
        var osVersion = Wmi.Str(os, "Version");

        p.OsName = caption;
        p.OsVersion = displayVersion;
        p.OsBuild = fullBuild;
        p.LastBoot = Fmt.DateTime(lastBoot);
        p.Uptime = Fmt.Duration(uptime);

        var buildNumber = int.TryParse(currentBuild, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? b : 0;
        var supportStatus = RowStatus.None;
        var supportText = "";
        if (buildNumber > 0 && buildNumber < 22000)
        {
            supportStatus = RowStatus.Critical;
            supportText = "Windows 10 reached end of support on 14 Oct 2025";
        }
        else if (buildNumber >= 22000)
        {
            supportStatus = RowStatus.Good;
            supportText = "Supported";
        }

        var windows = s.AddCard("Windows");
        windows.Add("Edition", caption)
            .Add("Version", displayVersion)
            .Add("Build", $"{osVersion} (OS build {fullBuild})")
            .Add("Edition ID", edition)
            .Add("Architecture", Wmi.Str(os, "OSArchitecture"))
            .AddIf(!string.IsNullOrEmpty(supportText), "Support status", supportText, supportStatus)
            .Add("Install date", Fmt.DateTime(installDate))
            .Add("Last boot", Fmt.DateTime(lastBoot))
            .Add("Uptime", Fmt.Duration(uptime))
            .Add("Windows directory", Wmi.Str(os, "WindowsDirectory"))
            .Add("System drive", Wmi.Str(os, "SystemDrive"))
            .Add("System locale", CultureInfo.InstalledUICulture.DisplayName)
            .Add("Time zone", TimeZoneInfo.Local.DisplayName)
            .Add("Registered owner", Wmi.Str(os, "RegisteredUser"))
            .Add("Organization", Wmi.Str(os, "Organization"))
            .Add("Product ID", Wmi.Str(os, "SerialNumber"))
            .Add("Boot device", Wmi.Str(os, "BootDevice"));

        // ---- Identity ----
        var partOfDomain = Wmi.Bool(cs, "PartOfDomain") ?? false;
        var domain = Wmi.Str(cs, "Domain");
        var workgroup = Wmi.Str(cs, "Workgroup");
        var role = Wmi.Int(cs, "DomainRole") switch
        {
            0 => "Standalone workstation",
            1 => "Member workstation",
            2 => "Standalone server",
            3 => "Member server",
            4 => "Backup domain controller",
            5 => "Primary domain controller",
            _ => ""
        };
        p.Domain = partOfDomain ? domain : string.IsNullOrEmpty(workgroup) ? "" : workgroup + " (workgroup)";

        string hostName;
        try
        {
            hostName = Dns.GetHostName();
        }
        catch
        {
            hostName = Environment.MachineName;
        }

        var entra = ReadEntraJoin();

        var identity = s.AddCard("Computer identity");
        identity.Add("Computer name", Environment.MachineName)
            .Add("DNS host name", Wmi.Str(cs, "DNSHostName").Length > 0 ? Wmi.Str(cs, "DNSHostName") : hostName)
            .Add(partOfDomain ? "Domain" : "Workgroup", partOfDomain ? domain : workgroup)
            .Add("Domain role", role)
            .Add("Microsoft Entra joined", entra.joined ? "Yes" : "No", entra.joined ? RowStatus.Info : RowStatus.None)
            .AddIf(entra.joined, "Entra tenant ID", entra.tenantId)
            .AddIf(entra.joined && !string.IsNullOrEmpty(entra.userEmail), "Joined by", entra.userEmail)
            .Add("Current user", p.UserName)
            .Add("Running as administrator", p.IsElevated ? "Yes" : "No", p.IsElevated ? RowStatus.Good : RowStatus.Warning)
            .Add("Hypervisor present", Fmt.YesNo(Wmi.Bool(cs, "HypervisorPresent")))
            .Add("Pending reboot", PendingReboot() ? "Yes" : "No", PendingReboot() ? RowStatus.Warning : RowStatus.Good);

        // ---- Licensing ----
        var lic = s.AddCard("Windows licensing");
        var product = Wmi.First(
            "SELECT Name, Description, LicenseStatus, PartialProductKey, GracePeriodRemaining, LicenseFamily " +
            "FROM SoftwareLicensingProduct WHERE ApplicationID='55c92734-d682-4d71-983e-d6ec3f16059f' AND PartialProductKey <> NULL");
        if (product is not null)
        {
            var status = Wmi.Int(product, "LicenseStatus");
            var (text, rs) = status switch
            {
                0 => ("Unlicensed", RowStatus.Critical),
                1 => ("Licensed (activated)", RowStatus.Good),
                2 => ("Initial grace period", RowStatus.Warning),
                3 => ("Additional grace period", RowStatus.Warning),
                4 => ("Non-genuine grace period", RowStatus.Critical),
                5 => ("Notification mode", RowStatus.Critical),
                6 => ("Extended grace period", RowStatus.Warning),
                _ => ("Unknown", RowStatus.None)
            };
            lic.Add("Activation status", text, rs)
                .Add("License channel", Wmi.Str(product, "Description"))
                .Add("License family", Wmi.Str(product, "LicenseFamily"))
                .Add("Partial product key", "XXXXX-XXXXX-XXXXX-XXXXX-" + Wmi.Str(product, "PartialProductKey"));
            var grace = Wmi.Int(product, "GracePeriodRemaining");
            if (grace > 0) lic.Add("Grace period remaining", (grace / 1440) + " days");
        }
        else
        {
            lic.Add("Activation status", "Could not be determined", RowStatus.Info);
        }

        var svc = Wmi.First("SELECT OA3xOriginalProductKey, OA3xOriginalProductKeyDescription, KeyManagementServiceMachine FROM SoftwareLicensingService");
        var oemKey = Wmi.Str(svc, "OA3xOriginalProductKey");
        if (!string.IsNullOrEmpty(oemKey))
        {
            lic.Add("OEM product key (firmware)", oemKey)
                .Add("OEM key description", Wmi.Str(svc, "OA3xOriginalProductKeyDescription"));
        }
        var kms = Wmi.Str(svc, "KeyManagementServiceMachine");
        if (!string.IsNullOrEmpty(kms)) lic.Add("KMS server", kms);

        var regKey = DecodeRegistryProductKey();
        if (!string.IsNullOrEmpty(regKey)) lic.Add("Product key (registry)", regKey);
        lic.Note = "Registry product keys on Windows 8 and later are frequently generic placeholder keys; the firmware OEM key, when present, is the key bound to this device.";

        s.Summary = Fmt.Join(caption, displayVersion) + " · build " + fullBuild;
        return s;
    }

    private static (bool joined, string tenantId, string userEmail) ReadEntraJoin()
    {
        try
        {
            using var join = Reg.Open(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\CloudDomainJoin\JoinInfo");
            var names = join?.GetSubKeyNames();
            if (names is null || names.Length == 0) return (false, "", "");
            using var info = join!.OpenSubKey(names[0]);
            return (true, info?.GetValue("TenantId") as string ?? "", info?.GetValue("UserEmail") as string ?? "");
        }
        catch
        {
            return (false, "", "");
        }
    }

    private static bool PendingReboot()
    {
        return Reg.KeyExists(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")
               || Reg.KeyExists(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")
               || Reg.GetValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations") is not null;
    }

    /// <summary>Decodes the DigitalProductId blob (Windows 7 – 11 encoding, including the "N" variant).</summary>
    private static string? DecodeRegistryProductKey()
    {
        try
        {
            return ProductKey.Decode(Reg.GetValue(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DigitalProductId") as byte[], ProductKey.WindowsOffset);
        }
        catch
        {
            return null;
        }
    }
}
