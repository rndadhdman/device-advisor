namespace DeviceAdvisor.Models;

/// <summary>
/// Value-aware comparison of two table cells, shared by every grid in the app. Sizes compare by bytes
/// ("300 MB" before "1.2 GB"), counts by value ("3,456"), everything else naturally (StrCmpLogicalW), and blank
/// cells ("" or "—") always sink to the bottom whichever way the column is sorted.
/// </summary>
internal static class CellSort
{
    public static int Compare(string? a, string? b, bool descending)
    {
        a ??= "";
        b ??= "";
        var blankA = IsBlank(a);
        var blankB = IsBlank(b);
        if (blankA || blankB) return blankA == blankB ? 0 : blankA ? 1 : -1;

        int result;
        var numericA = TryLeadingNumber(a, out var x);
        var numericB = TryLeadingNumber(b, out var y);
        if (numericA && numericB)
        {
            result = x.CompareTo(y);
            // Same value ("1.2 GB" and "1.2 GB+", or two dates in the same year): the text decides.
            if (result == 0) result = NativeSort.StrCmpLogicalW(a, b);
        }
        else if (numericA != numericB)
        {
            result = numericA ? -1 : 1;
        }
        else
        {
            result = NativeSort.StrCmpLogicalW(a, b);
        }
        return descending ? -result : result;
    }

    /// <summary>
    /// Ascending order for a list of distinct values (the column menu): <see cref="Compare"/>, then ordinal, so two
    /// values that compare equal naturally ("abc" / "ABC") still come out in a fixed order.
    /// </summary>
    public static int CompareDistinct(string a, string b)
    {
        var result = Compare(a, b, descending: false);
        return result != 0 ? result : string.CompareOrdinal(a, b);
    }

    /// <summary>"" and "—" (the app's "no value" marker) are blank; so is whitespace.</summary>
    public static bool IsBlank(string? s)
    {
        if (string.IsNullOrEmpty(s)) return true;
        foreach (var ch in s)
            if (!char.IsWhiteSpace(ch) && ch != '—') return false;
        return true;
    }

    /// <summary>
    /// Reads a number at the start of the string ("3,456", "1.2", "-4") and an optional byte unit after it
    /// (B, KB, MB, GB, TB, PB; binary multiples). Whatever follows ("+", "reclaimable", "copies") is ignored.
    /// Dotted versions and IP addresses are not numbers here; they compare as text.
    /// A hand-rolled scan: this runs inside sorts of tens of thousands of rows.
    /// </summary>
    public static bool TryLeadingNumber(string s, out double value)
    {
        value = 0;
        var i = 0;
        var n = s.Length;
        while (i < n && s[i] == ' ') i++;

        var negative = false;
        if (i < n && s[i] == '-' && i + 1 < n && IsDigit(s[i + 1]))
        {
            negative = true;
            i++;
        }
        if (i >= n || !IsDigit(s[i])) return false;

        double whole = 0;
        while (i < n)
        {
            var c = s[i];
            if (IsDigit(c))
            {
                whole = whole * 10 + (c - '0');
                i++;
            }
            else if (c == ',' && IsThousandsGroup(s, i))
            {
                i++;
            }
            else
            {
                break;
            }
        }

        var fraction = false;
        if (i + 1 < n && s[i] == '.' && IsDigit(s[i + 1]))
        {
            fraction = true;
            i++;
            var scale = 0.1;
            while (i < n && IsDigit(s[i]))
            {
                whole += (s[i] - '0') * scale;
                scale /= 10;
                i++;
            }
        }

        var j = i;
        while (j < n && s[j] == ' ') j++;
        var hasUnit = TryUnit(s, j, out var power);
        // A dot is a decimal point only in a size ("1.2 GB", "512.0 B"), the one place this app writes decimals.
        // Anywhere else it is a version or an IP address ("1.10", "1.10.0", "172.16.0.1"), which the natural text
        // comparison orders correctly ("1.9" before "1.10") and a decimal reading does not.
        if (fraction && !hasUnit) return false;
        if (power > 0) whole *= Math.Pow(1024, power);

        value = negative ? -whole : whole;
        return true;
    }

    private static bool IsDigit(char c) => c >= '0' && c <= '9';

    /// <summary>A comma counts as a thousands separator only when exactly three digits follow it.</summary>
    private static bool IsThousandsGroup(string s, int comma)
    {
        if (comma + 3 >= s.Length) return false;
        if (!IsDigit(s[comma + 1]) || !IsDigit(s[comma + 2]) || !IsDigit(s[comma + 3])) return false;
        return comma + 4 >= s.Length || !IsDigit(s[comma + 4]);
    }

    /// <summary>
    /// True when a byte unit ends the word at <paramref name="at"/> (B, KB, MB, GB, TB, PB; "2 Mbps" has none), with
    /// <paramref name="power"/> 0 for plain bytes and 1 for KB up to 5 for PB.
    /// </summary>
    private static bool TryUnit(string s, int at, out int power)
    {
        power = 0;
        var n = s.Length;
        if (at >= n) return false;
        var first = char.ToUpperInvariant(s[at]);
        if (first == 'B') return at + 1 >= n || !char.IsLetter(s[at + 1]);
        var prefix = first switch
        {
            'K' => 1,
            'M' => 2,
            'G' => 3,
            'T' => 4,
            'P' => 5,
            _ => 0
        };
        if (prefix == 0 || at + 1 >= n || char.ToUpperInvariant(s[at + 1]) != 'B') return false;
        if (at + 2 < n && char.IsLetter(s[at + 2])) return false;
        power = prefix;
        return true;
    }
}
