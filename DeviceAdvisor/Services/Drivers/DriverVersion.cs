using System.Globalization;
using System.Text.RegularExpressions;

namespace DeviceAdvisor.Services.Drivers;

/// <summary>
/// Version parsing and comparison for driver, BIOS and firmware versions as vendors actually write them:
/// "31.0.101.5590", "A23", "1.17.0", "N2XET41W (1.31)", "566.36", "6.0.9600.1", "v2.3", "F.52".
/// </summary>
public static partial class DriverVersion
{
    /// <summary>
    /// Compares two version strings. Returns &lt;0 when a is older, 0 when equal, &gt;0 when a is newer, and null when
    /// the two cannot be compared honestly (different shapes, e.g. "A23" vs "1.4.2"). Callers fall back to dates.
    /// </summary>
    public static int? Compare(string? a, string? b)
    {
        a = Clean(a);
        b = Clean(b);
        if (a.Length == 0 || b.Length == 0) return null;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return 0;

        // Dell BIOS style: A01, A23 (letter + number)
        var la = LetterNumber().Match(a);
        var lb = LetterNumber().Match(b);
        if (la.Success && lb.Success && string.Equals(la.Groups[1].Value, lb.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
            return int.Parse(la.Groups[2].Value, CultureInfo.InvariantCulture).CompareTo(int.Parse(lb.Groups[2].Value, CultureInfo.InvariantCulture));

        var pa = Numbers(a);
        var pb = Numbers(b);
        if (pa.Count == 0 || pb.Count == 0) return null;

        // Dotted numeric: compare part by part, missing parts are 0 ("1.2" == "1.2.0").
        if (IsDotted(a) && IsDotted(b))
        {
            var n = Math.Max(pa.Count, pb.Count);
            for (var i = 0; i < n; i++)
            {
                var x = i < pa.Count ? pa[i] : 0;
                var y = i < pb.Count ? pb[i] : 0;
                if (x != y) return x.CompareTo(y);
            }
            return 0;
        }

        // Same non-numeric prefix (e.g. Lenovo "N2XET41W" vs "N2XET45W", HP "F.52" vs "F.60"): compare the numbers.
        var prefixA = Prefix(a);
        var prefixB = Prefix(b);
        if (prefixA.Length > 0 && string.Equals(prefixA, prefixB, StringComparison.OrdinalIgnoreCase))
        {
            var n = Math.Min(pa.Count, pb.Count);
            for (var i = 0; i < n; i++)
                if (pa[i] != pb[i]) return pa[i].CompareTo(pb[i]);
            return pa.Count.CompareTo(pb.Count);
        }
        return null;
    }

    /// <summary>True when <paramref name="offered"/> is strictly newer than <paramref name="installed"/>; dates break a version tie-less comparison.</summary>
    public static bool IsNewer(string offered, DateTime? offeredDate, string installed, DateTime? installedDate)
    {
        var c = Compare(offered, installed);
        if (c is not null) return c > 0;
        // Versions are not comparable: fall back to dates, needing a clear gap so timezone noise is not an "update".
        return offeredDate is { } od && installedDate is { } id && (od.Date - id.Date).TotalDays >= 2;
    }

    /// <summary>
    /// NVIDIA's Windows driver version (32.0.15.6636) to its marketing version (566.36): the last digit of the third
    /// part followed by the fourth part, split as XXX.YY.
    /// </summary>
    public static string NvidiaMarketingFromWindows(string windowsVersion)
    {
        var parts = Clean(windowsVersion).Split('.');
        if (parts.Length != 4 || parts[2].Length == 0 || parts[3].Length == 0) return "";
        var digits = parts[2][^1] + parts[3].PadLeft(4, '0');
        return digits.Length == 5 ? digits[..3] + "." + digits[3..] : "";
    }

    /// <summary>Strips "v", "Version", wrapping brackets and trailing labels so "v1.2.3 (WHQL)" → "1.2.3".</summary>
    public static string Clean(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return "";
        var s = v.Trim();
        s = Regex.Replace(s, @"^(version|ver\.?|v)\s*", "", RegexOptions.IgnoreCase);
        var paren = s.IndexOf(" (", StringComparison.Ordinal);
        if (paren > 0) s = s[..paren];
        var space = s.IndexOf(' ');
        if (space > 0 && IsDotted(s[..space])) s = s[..space];
        return s.Trim().TrimEnd(',', ';');
    }

    private static bool IsDotted(string s) => DottedNumeric().IsMatch(s);

    private static string Prefix(string s)
    {
        var m = LeadingNonDigits().Match(s);
        return m.Success ? m.Value : "";
    }

    private static List<long> Numbers(string s)
    {
        var list = new List<long>();
        foreach (Match m in Digits().Matches(s))
            if (long.TryParse(m.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) list.Add(n);
        return list;
    }

    [GeneratedRegex(@"^([A-Za-z])(\d{1,3})$")]
    private static partial Regex LetterNumber();

    [GeneratedRegex(@"^\d+(\.\d+)*$")]
    private static partial Regex DottedNumeric();

    [GeneratedRegex(@"^[^\d]+")]
    private static partial Regex LeadingNonDigits();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();
}
