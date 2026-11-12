using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace DeviceAdvisor.Services;

/// <summary>Thin, exception-safe wrapper over System.Management.</summary>
internal static class Wmi
{
    public const string Cimv2 = @"root\cimv2";

    public static List<ManagementBaseObject> Query(string wql, string scope = Cimv2)
    {
        TryQuery(wql, scope, out var list, out _);
        return list;
    }

    public static bool TryQuery(string wql, string scope, out List<ManagementBaseObject> results, out string? error)
    {
        results = new List<ManagementBaseObject>();
        error = null;
        try
        {
            var options = new EnumerationOptions { ReturnImmediately = true, Timeout = TimeSpan.FromSeconds(30) };
            using var searcher = new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(wql), options);
            using var collection = searcher.Get();
            foreach (var o in collection) results.Add(o);
            return true;
        }
        catch (ManagementException ex)
        {
            error = ex.ErrorCode == ManagementStatus.AccessDenied ? "Access denied (administrator rights required)" : ex.Message;
        }
        catch (UnauthorizedAccessException)
        {
            error = "Access denied (administrator rights required)";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        return false;
    }

    public static ManagementBaseObject? First(string wql, string scope = Cimv2) => Query(wql, scope).FirstOrDefault();

    public static string Str(ManagementBaseObject? o, string property)
    {
        if (o is null) return "";
        try
        {
            var v = o[property];
            return v switch
            {
                null => "",
                string s => s.Trim(),
                string[] arr => string.Join(", ", arr.Where(x => !string.IsNullOrWhiteSpace(x))),
                Array arr => string.Join(", ", arr.Cast<object>().Select(x => x?.ToString())),
                _ => v.ToString()?.Trim() ?? ""
            };
        }
        catch
        {
            return "";
        }
    }

    public static ulong ULong(ManagementBaseObject? o, string property)
    {
        if (o is null) return 0;
        try
        {
            var v = o[property];
            return v is null ? 0 : Convert.ToUInt64(v, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    public static long Long(ManagementBaseObject? o, string property)
    {
        if (o is null) return 0;
        try
        {
            var v = o[property];
            return v is null ? 0 : Convert.ToInt64(v, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    public static int Int(ManagementBaseObject? o, string property) => (int)Long(o, property);

    public static bool? Bool(ManagementBaseObject? o, string property)
    {
        if (o is null) return null;
        try
        {
            var v = o[property];
            return v switch
            {
                null => null,
                bool b => b,
                _ => Convert.ToBoolean(v, CultureInfo.InvariantCulture)
            };
        }
        catch
        {
            return null;
        }
    }

    public static DateTime? Date(ManagementBaseObject? o, string property)
    {
        var s = Str(o, property);
        if (string.IsNullOrEmpty(s)) return null;
        try
        {
            return ManagementDateTimeConverter.ToDateTime(s);
        }
        catch
        {
            return null;
        }
    }

    public static bool Has(ManagementBaseObject? o, string property)
    {
        if (o is null) return false;
        try
        {
            foreach (var p in o.Properties)
                if (string.Equals(p.Name, property, StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch
        {
        }
        return false;
    }
}

/// <summary>Exception-safe registry reads.</summary>
internal static class Reg
{
    public static string? GetString(RegistryHive hive, string path, string name, RegistryView view = RegistryView.Registry64)
    {
        var v = GetValue(hive, path, name, view);
        return v switch
        {
            null => null,
            string s => s,
            string[] arr => string.Join(", ", arr),
            _ => v.ToString()
        };
    }

    public static int? GetInt(RegistryHive hive, string path, string name, RegistryView view = RegistryView.Registry64)
    {
        var v = GetValue(hive, path, name, view);
        if (v is null) return null;
        try
        {
            return Convert.ToInt32(v, CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    public static object? GetValue(RegistryHive hive, string path, string name, RegistryView view = RegistryView.Registry64)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(path, false);
            return key?.GetValue(name);
        }
        catch
        {
            return null;
        }
    }

    public static RegistryKey? Open(RegistryHive hive, string path, RegistryView view = RegistryView.Registry64)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            return baseKey.OpenSubKey(path, false);
        }
        catch
        {
            return null;
        }
    }

    public static bool KeyExists(RegistryHive hive, string path, RegistryView view = RegistryView.Registry64)
    {
        using var k = Open(hive, path, view);
        return k is not null;
    }
}

/// <summary>Formatting helpers for human-readable values.</summary>
internal static class Fmt
{
    /// <summary>Clips a string to <paramref name="max"/> characters, adding an ellipsis when it had to cut.</summary>
    public static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";

    public static string Bytes(ulong bytes, int decimals = 1)
    {
        if (bytes == 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString("N" + decimals, CultureInfo.InvariantCulture) + " " + units[unit];
    }

    public static string Bytes(long bytes, int decimals = 1) => bytes < 0 ? "—" : Bytes((ulong)bytes, decimals);

    public static string Gb(ulong bytes) => (bytes / 1024.0 / 1024.0 / 1024.0).ToString("N1", CultureInfo.InvariantCulture) + " GB";

    public static string Date(DateTime? d) => d is null ? "" : d.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string DateTime(DateTime? d) => d is null ? "" : d.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public static string YesNo(bool? b) => b is null ? "" : b.Value ? "Yes" : "No";

    public static string OnOff(bool? b) => b is null ? "" : b.Value ? "On" : "Off";

    public static string EnabledDisabled(bool? b) => b is null ? "" : b.Value ? "Enabled" : "Disabled";

    public static string Duration(TimeSpan t)
    {
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays}d {t.Hours}h {t.Minutes}m";
        if (t.TotalHours >= 1) return $"{t.Hours}h {t.Minutes}m";
        return $"{t.Minutes}m {t.Seconds}s";
    }

    public static string Mhz(long mhz) => mhz <= 0 ? "" : mhz >= 1000
        ? (mhz / 1000.0).ToString("0.00", CultureInfo.InvariantCulture) + " GHz"
        : mhz + " MHz";

    public static string Percent(double v) => v.ToString("0", CultureInfo.InvariantCulture) + "%";

    public static string Join(params string?[] parts) =>
        string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    public static string DaysAgo(DateTime? d)
    {
        if (d is null) return "";
        var days = (int)(System.DateTime.Now - d.Value).TotalDays;
        return days switch
        {
            < 0 => "in the future",
            0 => "today",
            1 => "yesterday",
            _ => days + " days ago"
        };
    }

    /// <summary>Registry install dates come as yyyyMMdd; normalise to yyyy-MM-dd.</summary>
    public static string RegistryDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = s.Trim();
        if (s.Length == 8 && System.DateTime.TryParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return Date(d);
        if (System.DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d2))
            return Date(d2);
        return s;
    }
}

internal static class Elevation
{
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Native account-policy lookups (NetUserModalsGet).</summary>
internal static class NetApi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct USER_MODALS_INFO_0
    {
        public uint MinPasswordLength;
        public uint MaxPasswordAge;
        public uint MinPasswordAge;
        public uint ForceLogoff;
        public uint PasswordHistoryLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USER_MODALS_INFO_3
    {
        public uint LockoutDuration;
        public uint LockoutObservationWindow;
        public uint LockoutThreshold;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserModalsGet(string? serverName, int level, out IntPtr buffer);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    public sealed record PasswordPolicy(
        uint MinLength,
        uint MaxAgeSeconds,
        uint MinAgeSeconds,
        uint HistoryLength,
        uint LockoutThreshold,
        uint LockoutDurationSeconds,
        uint LockoutWindowSeconds);

    public static PasswordPolicy? GetPasswordPolicy()
    {
        try
        {
            if (NetUserModalsGet(null, 0, out var p0) != 0) return null;
            var i0 = Marshal.PtrToStructure<USER_MODALS_INFO_0>(p0);
            NetApiBufferFree(p0);

            uint threshold = 0, duration = 0, window = 0;
            if (NetUserModalsGet(null, 3, out var p3) == 0)
            {
                var i3 = Marshal.PtrToStructure<USER_MODALS_INFO_3>(p3);
                NetApiBufferFree(p3);
                threshold = i3.LockoutThreshold;
                duration = i3.LockoutDuration;
                window = i3.LockoutObservationWindow;
            }

            return new PasswordPolicy(i0.MinPasswordLength, i0.MaxPasswordAge, i0.MinPasswordAge, i0.PasswordHistoryLength, threshold, duration, window);
        }
        catch
        {
            return null;
        }
    }

    public static string AgeText(uint seconds)
    {
        if (seconds == uint.MaxValue || seconds == 0) return "Never";
        var days = seconds / 86400.0;
        return days >= 1 ? days.ToString("0", CultureInfo.InvariantCulture) + " days" : (seconds / 60) + " minutes";
    }
}
