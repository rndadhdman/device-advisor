using System.Reflection;
using DeviceAdvisor.Services.Apps;

namespace DeviceAdvisor.Services;

/// <summary>
/// The product version and how this copy was shipped, in one place for the window, the log, the reports and the
/// installer. The version comes from <c>&lt;Version&gt;</c> in the project file, so a release changes it there only.
/// </summary>
public static class AppInfo
{
    /// <summary>The three-part version, "1.0.0".</summary>
    public static string Version { get; } = ReadVersion();

    /// <summary>The short version for the title bar: "1.0" for 1.0.0, "1.2.3" otherwise.</summary>
    public static string ShortVersion { get; } = Short(Version);

    /// <summary>Drops a trailing ".0" patch number: 1.0.0 → 1.0, 2.1.0 → 2.1; 1.2.3 and 1.0.0-rc.1 stay as they are.</summary>
    internal static string Short(string version) =>
        version.Count(c => c == '.') == 2 && version.EndsWith(".0", StringComparison.Ordinal) ? version[..^2] : version;

    /// <summary>"Portable", "Installed" or "" (a bare exe run from anywhere else).</summary>
    public static string Edition => AppPaths.IsPortable ? "Portable" : AppPaths.IsInstalled ? "Installed" : "";

    /// <summary>What the title bar shows after the product name: "1.0", or "1.0 · Portable".</summary>
    public static string VersionLabel => Edition.Length > 0 ? ShortVersion + " · " + Edition : ShortVersion;

    /// <summary>The tooltip: the full version, the exe and where the data lives.</summary>
    public static string VersionDetails =>
        $"Device Advisor {Version}" + (Edition.Length > 0 ? $" ({Edition.ToLowerInvariant()})" : "") + Environment.NewLine +
        $"Program: {Environment.ProcessPath}" + Environment.NewLine +
        $"Data: {AppPaths.Root}" + (AppPaths.PortableNote is { } note ? Environment.NewLine + note : "");

    private static string ReadVersion()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrEmpty(info))
            {
                var plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }
            return asm.GetName().Version?.ToString(3) ?? "1.0.0";
        }
        catch
        {
            return "1.0.0";
        }
    }
}
