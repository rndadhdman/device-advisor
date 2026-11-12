using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DeviceAdvisor.Services;

/// <summary>
/// Resolves the indirect strings Windows keeps in place of display names: the registry's
/// <c>@{Package_FullName?ms-resource://Name/Resources/Key}</c>, a package manifest's bare <c>ms-resource:Key</c> (which
/// is relative to the package's own resources), and the classic <c>@file.dll,-123</c>. Everything goes through
/// <c>SHLoadIndirectString</c>, which reads the package's resources.pri in the user's language; a string that cannot
/// be loaded (a package version that is gone, a missing resource) comes back null so the caller can fall back.
/// </summary>
internal static class IndirectString
{
    private const string Scheme = "ms-resource:";

    public static bool IsIndirect(string? value) =>
        !string.IsNullOrEmpty(value) && (value.StartsWith('@') || value.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase));

    /// <summary>The loaded text, the value itself when it is not indirect, or null when nothing could be loaded.</summary>
    public static string? Resolve(string? value, string? packageFullName = null, string? packageName = null) =>
        Resolve(value, packageFullName, packageName, Load);

    internal static string? Resolve(string? value, string? packageFullName, string? packageName, Func<string, string?> load)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!IsIndirect(value)) return value.Trim();
        foreach (var source in Candidates(value, packageFullName, packageName))
        {
            var text = load(source)?.Trim();
            if (!string.IsNullOrEmpty(text) && !IsIndirect(text)) return text;
        }
        return null;
    }

    /// <summary>
    /// The sources to try, in order. An <c>@…</c> value is complete already. A manifest's <c>ms-resource:</c> needs the
    /// package it belongs to: a bare key lives under the package's <c>Resources</c> map, a key with a path may be
    /// relative to <c>Resources</c> or to the package root, and <c>ms-resource://…</c> is already absolute.
    /// </summary>
    internal static IEnumerable<string> Candidates(string value, string? packageFullName, string? packageName)
    {
        if (value.StartsWith('@'))
        {
            yield return value;
            yield break;
        }
        if (string.IsNullOrEmpty(packageFullName) || string.IsNullOrEmpty(packageName)) yield break;

        var key = value[Scheme.Length..];
        if (key.StartsWith("//", StringComparison.Ordinal))
        {
            yield return Wrap(packageFullName, value);
            yield break;
        }
        key = key.TrimStart('/');
        if (key.Length == 0) yield break;
        yield return Wrap(packageFullName, $"ms-resource://{packageName}/Resources/{key}");
        yield return Wrap(packageFullName, $"ms-resource://{packageName}/{key}");
        yield return Wrap(packageFullName, Scheme + key);
    }

    /// <summary>The resource map an indirect string points into (<c>FilePicker</c> for <c>…?ms-resource://FilePicker/Resources/…</c>).</summary>
    public static string? ResourceMap(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var m = Regex.Match(value, @"ms-resource://([^/?}]+)/", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string Wrap(string packageFullName, string uri) => "@{" + packageFullName + "?" + uri + "}";

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);

    private static string? Load(string source)
    {
        try
        {
            var buffer = new StringBuilder(1024);
            return SHLoadIndirectString(source, buffer, buffer.Capacity, IntPtr.Zero) == 0 ? buffer.ToString() : null;
        }
        catch
        {
            return null;
        }
    }
}
