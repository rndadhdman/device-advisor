using System.Numerics;

namespace DeviceAdvisor.Services;

/// <summary>
/// The 25-character Microsoft product key packed into a <c>DigitalProductId</c> blob: 15 bytes holding a base-24 number
/// over the 24-letter alphabet <c>BCDFGHJKMPQRTVWXY2346789</c>, most significant digit first. N is not in it: from
/// Windows 8 (and Office 2013, SQL Server 2012) a key contains one N, bit 3 of the top byte flags that, the first decoded
/// digit then gives the N's position, and the remaining 24 digits are the key without it.
///
/// Where the 15 bytes sit depends on the product: offset 52 in Windows' own and in Office 2010 and earlier, 0x328 (808)
/// in Office 2013 and later, 0 in SQL Server 2012 and later.
/// </summary>
internal static class ProductKey
{
    // 24 letters for base 24. (Before this class, the Operating system collector had an N in here too, which shifted
    // every character after M by one place.)
    private const string Digits = "BCDFGHJKMPQRTVWXY2346789";

    public const int WindowsOffset = 52;
    public const int Office2013Offset = 0x328;

    /// <summary>The key as XXXXX-XXXXX-XXXXX-XXXXX-XXXXX, or null when the blob is too short or holds no key.</summary>
    public static string? Decode(byte[]? blob, int offset)
    {
        if (blob is null || offset < 0 || blob.Length < offset + 15) return null;
        var data = new byte[15];
        Array.Copy(blob, offset, data, 0, 15);
        if (data.All(b => b == 0)) return null;

        // Bit 3 of the top byte. The number itself never reaches it (24^25 < 2^115), so a key without an N leaves it clear.
        var hasN = (data[14] & 0x08) != 0;
        data[14] &= 0xF7;

        var chars = new char[25];
        var last = 0;
        for (var i = 24; i >= 0; i--)
        {
            var current = 0;
            for (var j = 14; j >= 0; j--)
            {
                current = (current << 8) | data[j];
                data[j] = (byte)(current / 24);
                current %= 24;
            }
            chars[i] = Digits[current];
            last = current;
        }

        var key = new string(chars);
        if (hasN)
        {
            if (last > 24) return null;
            key = key.Substring(1, last) + "N" + key[(last + 1)..];
        }
        return key.Length == 25 ? string.Join("-", Enumerable.Range(0, 5).Select(i => key.Substring(i * 5, 5))) : null;
    }

    /// <summary>
    /// The inverse, for the self-test: a key packed into <paramref name="size"/> bytes at <paramref name="offset"/>.
    /// <paramref name="newFormat"/> says whether the key has the Windows 8 N (older keys have no N at all).
    /// </summary>
    internal static byte[] Encode(string key, int offset, int size, bool newFormat)
    {
        var k = key.Replace("-", "").ToUpperInvariant();
        if (k.Length != 25) throw new ArgumentException("A product key has 25 characters.", nameof(key));
        var n = newFormat ? k.IndexOf('N') : -1;
        if (newFormat && n < 0) throw new ArgumentException("A Windows 8 format key contains an N.", nameof(key));
        var raw = n >= 0 ? Digits[n] + k.Remove(n, 1) : k;
        var value = BigInteger.Zero;
        foreach (var c in raw)
        {
            var d = Digits.IndexOf(c);
            if (d < 0) throw new ArgumentException($"'{c}' is not a product key character.", nameof(key));
            value = value * 24 + d;
        }
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        var blob = new byte[size];
        Array.Copy(bytes, 0, blob, offset, Math.Min(bytes.Length, 15));
        if (n >= 0) blob[offset + 14] |= 0x08;
        return blob;
    }
}
