using System.Globalization;
using System.Runtime.InteropServices;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Drivers;

/// <summary>
/// Reads who this machine is (maker, model, SKU, board, BIOS, Windows build) from WMI and the registry, and
/// normalises the maker strings into <see cref="OemVendor"/>. <see cref="FromValues"/> builds the same object from
/// plain strings so the normalisation can be tested without the hardware.
/// </summary>
public static class SystemIdentityReader
{
    /// <summary>Reads the identity of this PC. Never throws; a value WMI cannot give stays empty.</summary>
    public static SystemIdentity Read()
    {
        var cs = Wmi.First("SELECT Manufacturer, Model, SystemSKUNumber, SystemFamily FROM Win32_ComputerSystem");
        var csp = Wmi.First("SELECT Name, Version FROM Win32_ComputerSystemProduct");
        var board = Wmi.First("SELECT Manufacturer, Product FROM Win32_BaseBoard");
        var bios = Wmi.First("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate, SerialNumber FROM Win32_BIOS");
        var os = Wmi.First("SELECT Caption, Version, BuildNumber FROM Win32_OperatingSystem");

        var id = new SystemIdentity
        {
            RawManufacturer = Wmi.Str(cs, "Manufacturer"),
            Model = Wmi.Str(cs, "Model"),
            SystemSku = Wmi.Str(cs, "SystemSKUNumber"),
            SystemFamily = Wmi.Str(cs, "SystemFamily"),
            ProductName = Wmi.Str(csp, "Name"),
            ProductVersion = Wmi.Str(csp, "Version"),
            BaseBoardManufacturer = Wmi.Str(board, "Manufacturer"),
            BaseBoardProduct = Wmi.Str(board, "Product"),
            BiosVendor = Wmi.Str(bios, "Manufacturer"),
            BiosVersion = Wmi.Str(bios, "SMBIOSBIOSVersion"),
            BiosDate = Wmi.Date(bios, "ReleaseDate"),
            SerialNumber = Wmi.Str(bios, "SerialNumber"),
            OsCaption = Wmi.Str(os, "Caption"),
            OsVersion = Wmi.Str(os, "Version"),
            Is64Bit = Environment.Is64BitOperatingSystem,
            IsArm64 = RuntimeInformation.OSArchitecture == Architecture.Arm64
        };
        id.OsBuild = int.TryParse(Wmi.Str(os, "BuildNumber"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var build)
            ? build
            : Environment.OSVersion.Version.Build;
        if (id.OsVersion.Length == 0) id.OsVersion = Environment.OSVersion.Version.ToString(3);
        id.OsDisplayVersion = Reg.GetString(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion")
                              ?? Reg.GetString(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ReleaseId") ?? "";
        Complete(id);
        Log.Info("app-drivers", $"Identity: {id.DisplayName} · vendor {id.Vendor} · board {id.BoardVendor}{(id.IsCustomBuild ? " (custom build)" : "")} · " +
                                $"BIOS {id.BiosVersion} · {id.OsCaption} {id.OsDisplayVersion} build {id.OsBuild}");
        return id;
    }

    /// <summary>Builds an identity from plain values (the self-test and anything that has the strings already).</summary>
    public static SystemIdentity FromValues(string manufacturer, string model, string boardManufacturer = "", string boardProduct = "",
        string sku = "", string family = "", string productVersion = "", string biosVersion = "", DateTime? biosDate = null, int osBuild = 22631)
    {
        var id = new SystemIdentity
        {
            RawManufacturer = manufacturer.Trim(),
            Model = model.Trim(),
            SystemSku = sku,
            SystemFamily = family,
            ProductVersion = productVersion,
            BaseBoardManufacturer = boardManufacturer.Trim(),
            BaseBoardProduct = boardProduct.Trim(),
            BiosVersion = biosVersion,
            BiosDate = biosDate,
            OsBuild = osBuild,
            OsVersion = "10.0." + osBuild.ToString(CultureInfo.InvariantCulture)
        };
        Complete(id);
        return id;
    }

    /// <summary>Fills the derived fields: vendor, board vendor, custom-build flag, Lenovo machine type.</summary>
    public static void Complete(SystemIdentity id)
    {
        var systemPlaceholder = IsPlaceholder(id.RawManufacturer);
        id.Vendor = systemPlaceholder ? OemVendor.Unknown : Normalize(id.RawManufacturer);
        id.BoardVendor = IsPlaceholder(id.BaseBoardManufacturer) ? OemVendor.Unknown : Normalize(id.BaseBoardManufacturer);

        // A white-box PC: the system maker is a firmware placeholder. A board maker's own desktop board that fills the
        // system fields with its board code (MSI "MS-7E71" on a "PRO B850M … (MS-7E71)" board, Gigabyte "B650 AORUS ELITE"
        // on the same board) is a custom build too: there is no system model to look up, only the board.
        var boardMakerDesktop = id.Vendor is OemVendor.Msi or OemVendor.Asus or OemVendor.Gigabyte or OemVendor.AsRock
                                && id.Vendor == id.BoardVendor
                                && id.Model.Length > 0 && id.BaseBoardProduct.Contains(id.Model, StringComparison.OrdinalIgnoreCase)
                                && (IsPlaceholder(id.SystemFamily) || IsPlaceholder(id.SystemSku));
        // Vendor stays Unknown on a white-box PC (sources for board makers read BoardVendor).
        id.IsCustomBuild = systemPlaceholder || (IsPlaceholder(id.Model) && id.BoardVendor != OemVendor.Unknown) || boardMakerDesktop;

        id.LenovoMachineType = id.Vendor == OemVendor.Lenovo && id.Model.Length >= 4 ? id.Model[..4].ToUpperInvariant() : "";
    }

    /// <summary>Maps a manufacturer string from SMBIOS to the PC maker.</summary>
    public static OemVendor Normalize(string? manufacturer)
    {
        if (IsPlaceholder(manufacturer)) return OemVendor.Unknown;
        var m = manufacturer!.Trim().ToLowerInvariant();
        if (m.Contains("dell") || m.Contains("alienware")) return OemVendor.Dell;
        if (m.Contains("hewlett") || m == "hp" || m.StartsWith("hp ", StringComparison.Ordinal) || m.StartsWith("hp,", StringComparison.Ordinal)
            || m.StartsWith("hp inc", StringComparison.Ordinal)) return OemVendor.HP;
        if (m.Contains("lenovo")) return OemVendor.Lenovo;
        if (m.Contains("microsoft")) return OemVendor.Microsoft;
        if (m.Contains("asrock")) return OemVendor.AsRock;
        if (m.Contains("asus")) return OemVendor.Asus;
        if (m.StartsWith("acer", StringComparison.Ordinal)) return OemVendor.Acer;
        if (m.Contains("micro-star") || m.Contains("micro star") || m == "msi" || m.StartsWith("msi ", StringComparison.Ordinal)) return OemVendor.Msi;
        if (m.Contains("samsung")) return OemVendor.Samsung;
        if (m.Contains("dynabook") || m.Contains("toshiba")) return OemVendor.Dynabook;
        if (m.Contains("gigabyte")) return OemVendor.Gigabyte;
        if (m.Contains("razer")) return OemVendor.Razer;
        if (m.StartsWith("apple", StringComparison.Ordinal)) return OemVendor.Apple;
        return OemVendor.Other;
    }

    private static readonly string[] Placeholders =
    {
        "system manufacturer", "system product name", "to be filled by o.e.m.", "to be filled by oem", "default string", "o.e.m.", "oem",
        "not applicable", "not specified", "none", "n/a", "x.x", "type1productconfigid", "sku", "system sku", "system version", "invalid"
    };

    /// <summary>True for the firmware placeholders white-box boards leave in the SMBIOS system fields.</summary>
    public static bool IsPlaceholder(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var v = value.Trim().ToLowerInvariant();
        return Placeholders.Contains(v) || v.StartsWith("to be filled", StringComparison.Ordinal);
    }
}
