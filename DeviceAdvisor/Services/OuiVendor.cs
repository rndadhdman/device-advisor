namespace DeviceAdvisor.Services;

/// <summary>
/// Maps a MAC address to its manufacturer using the IEEE OUI (first three octets). This is a curated
/// subset of the most common vendors on home and office networks rather than the full IEEE registry,
/// so an unrecognised prefix returns an empty string rather than a wrong guess.
/// </summary>
internal static class OuiVendor
{
    public static string Lookup(string mac)
    {
        if (string.IsNullOrEmpty(mac)) return "";
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length < 6) return "";
        // Locally administered addresses (2nd-least-significant bit of the first octet) are randomised.
        if (byte.TryParse(hex[..2], System.Globalization.NumberStyles.HexNumber, null, out var first) && (first & 0x02) != 0)
            return "Randomised / locally administered";
        return Map.TryGetValue(hex[..6], out var vendor) ? vendor : "";
    }

    // Lazy so it is built the first time it is used, after Entries is initialised (avoids static field ordering issues).
    private static readonly Lazy<Dictionary<string, string>> MapLazy = new(() =>
    {
        var m = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in Entries) m[k] = v;
        return m;
    });

    private static Dictionary<string, string> Map => MapLazy.Value;

    private static readonly (string, string)[] Entries =
    {
        // Apple
        ("001451", "Apple"), ("0017F2", "Apple"), ("0019E3", "Apple"), ("001B63", "Apple"), ("001EC2", "Apple"),
        ("002332", "Apple"), ("0025BC", "Apple"), ("003065", "Apple"), ("0050E4", "Apple"), ("109ADD", "Apple"),
        ("14109F", "Apple"), ("24A074", "Apple"), ("28E02C", "Apple"), ("3C0754", "Apple"), ("40331A", "Apple"),
        ("4C57CA", "Apple"), ("5855CA", "Apple"), ("609217", "Apple"), ("68967B", "Apple"), ("7CD1C3", "Apple"),
        ("8863DF", "Apple"), ("9027E4", "Apple"), ("A45E60", "Apple"), ("ACBC32", "Apple"), ("B8E856", "Apple"),
        ("D0817A", "Apple"), ("DC2B2A", "Apple"), ("F0DBF8", "Apple"), ("F82793", "Apple"),
        // Samsung
        ("0000F0", "Samsung"), ("0015B9", "Samsung"), ("0021D1", "Samsung"), ("002566", "Samsung"), ("08373D", "Samsung"),
        ("1449E0", "Samsung"), ("1C5A3E", "Samsung"), ("2013E0", "Samsung"), ("34BE00", "Samsung"), ("5001BB", "Samsung"),
        ("5CF6DC", "Samsung"), ("8425DB", "Samsung"), ("8C71F8", "Samsung"), ("A00798", "Samsung"), ("BC8CCD", "Samsung"),
        ("D0176A", "Samsung"), ("E8039A", "Samsung"), ("F008F1", "Samsung"),
        // Intel
        ("001111", "Intel"), ("001320", "Intel"), ("001B21", "Intel"), ("001E67", "Intel"), ("0024D7", "Intel"),
        ("3C9704", "Intel"), ("48F17F", "Intel"), ("5CE0C5", "Intel"), ("7C7A91", "Intel"), ("8086F2", "Intel"),
        ("94659C", "Intel"), ("A0A8CD", "Intel"), ("B4D5BD", "Intel"), ("E4A471", "Intel"), ("F8597E", "Intel"),
        // ASUSTeK
        ("001BFC", "ASUSTeK"), ("002354", "ASUSTeK"), ("1C872C", "ASUSTeK"), ("2C4D54", "ASUSTeK"), ("3085A9", "ASUSTeK"),
        ("50465D", "ASUSTeK"), ("704D7B", "ASUSTeK"), ("9C5C8E", "ASUSTeK"), ("AC220B", "ASUSTeK"), ("BCEE7B", "ASUSTeK"),
        ("D850E6", "ASUSTeK"), ("F832E4", "ASUSTeK"),
        // Dell
        ("00065B", "Dell"), ("000874", "Dell"), ("000BDB", "Dell"), ("0014C2", "Dell"), ("001C23", "Dell"),
        ("0024E8", "Dell"), ("18A99B", "Dell"), ("24B6FD", "Dell"), ("544249", "Dell"), ("B8CA3A", "Dell"),
        ("D067E5", "Dell"), ("F04DA2", "Dell"), ("F8BC12", "Dell"),
        // HP / HPE
        ("001321", "Hewlett-Packard"), ("0019BB", "Hewlett-Packard"), ("001F29", "Hewlett-Packard"), ("002481", "Hewlett-Packard"),
        ("009C02", "Hewlett-Packard"), ("3822D6", "Hewlett-Packard"), ("3C52A1", "Hewlett-Packard"), ("9457A5", "Hewlett-Packard"),
        ("A0481C", "Hewlett-Packard"), ("B499BA", "Hewlett-Packard"), ("D89D67", "Hewlett-Packard"), ("E8393E", "Hewlett-Packard"),
        // Lenovo
        ("00590F", "Lenovo"), ("08D40C", "Lenovo"), ("1C697A", "Lenovo"), ("50EBF6", "Lenovo"), ("7C8AE1", "Lenovo"), ("A4B1C1", "Lenovo"),
        // Microsoft
        ("0003FF", "Microsoft"), ("000D3A", "Microsoft"), ("0017FA", "Microsoft"), ("281878", "Microsoft"), ("3C8375", "Microsoft"),
        ("485073", "Microsoft"), ("5CBA37", "Microsoft"), ("7CED8D", "Microsoft"), ("9CB6D0", "Microsoft"), ("C83F26", "Microsoft"),
        // Networking gear
        ("000C29", "VMware"), ("005056", "VMware"), ("001C14", "VMware"), ("0050C2", "VMware"),
        ("00155D", "Microsoft Hyper-V"), ("001C42", "Parallels"), ("080027", "VirtualBox"), ("525400", "QEMU / KVM"),
        ("001018", "Broadcom"), ("001A2B", "Cisco"), ("00259C", "Cisco"), ("380E4D", "Cisco"), ("6400F1", "Cisco"),
        ("E0553D", "Cisco Meraki"), ("001279", "Juniper"), ("00095B", "Netgear"), ("001B2F", "Netgear"), ("008EF2", "Netgear"),
        ("204E7F", "Netgear"), ("2C3033", "Netgear"), ("A040A0", "Netgear"), ("C03F0E", "Netgear"),
        ("001349", "TP-Link"), ("14CC20", "TP-Link"), ("2887BA", "TP-Link"), ("50C7BF", "TP-Link"), ("6466B3", "TP-Link"),
        ("A42BB0", "TP-Link"), ("EC086B", "TP-Link"), ("F4EC38", "TP-Link"),
        ("0018E7", "D-Link"), ("00179A", "D-Link"), ("1CBDB9", "D-Link"), ("340804", "D-Link"), ("C8BE19", "D-Link"),
        ("802AA8", "Ubiquiti"), ("24A43C", "Ubiquiti"), ("68D79A", "Ubiquiti"), ("788A20", "Ubiquiti"), ("FCECDA", "Ubiquiti"),
        ("245A4C", "Ubiquiti"), ("B4FBE4", "Ubiquiti"), ("0418D6", "Ubiquiti"),
        ("001A11", "Google"), ("3C5AB4", "Google"), ("544A00", "Google"), ("A47733", "Google"),
        ("F4F5D8", "Google"), ("F4F5E8", "Google"),
        ("FCA183", "Amazon"), ("44650D", "Amazon"), ("68370E", "Amazon"), ("747548", "Amazon"), ("F0272D", "Amazon"),
        ("6CF37F", "Aruba"), ("94B40F", "Aruba"), ("D8C7C8", "Aruba"),
        // Printers / IoT / media
        ("3C2AF4", "Brother"), ("001BA9", "Brother"), ("008077", "Brother"), ("0026AB", "Seiko Epson"), ("A4B197", "Seiko Epson"),
        ("001E8F", "Canon"), ("2C9EFC", "Canon"), ("F48E92", "Canon"), ("000148", "Xerox"),
        ("001599", "Sony"), ("0013A9", "Sony"), ("FCF152", "Sony"), ("001132", "Synology"),
        ("000E58", "Sonos"), ("347E5C", "Sonos"), ("5CAAFD", "Sonos"), ("B8E937", "Sonos"),
        ("ECB5FA", "Philips Hue"), ("001374", "Raspberry Pi"),
        ("B827EB", "Raspberry Pi"), ("DCA632", "Raspberry Pi"), ("E45F01", "Raspberry Pi"), ("2CCF67", "Raspberry Pi"),
        ("18B430", "Nest"), ("641666", "Roku"), ("08052B", "Roku"), ("B0A737", "Roku"), ("CC6DA0", "Roku"),
        ("D0037F", "TP-Link Tapo"), ("001788", "Signify (Philips Hue)"), ("7C2EBD", "Espressif (ESP)"), ("240AC4", "Espressif (ESP)"),
        ("3C71BF", "Espressif (ESP)"), ("A020A6", "Espressif (ESP)"), ("DC4F22", "Espressif (ESP)"), ("ECFABC", "Espressif (ESP)"),
        ("001A79", "Ubiquiti mFi"), ("000E8F", "Sercomm"), ("A0F3C1", "TP-Link"), ("4CEDFB", "ASUSTeK"), ("9C305B", "Hon Hai (Foxconn)"),
        ("00E04C", "Realtek"), ("52540A", "Realtek"), ("001C25", "Hon Hai (Foxconn)"), ("002268", "Hon Hai (Foxconn)")
    };
}
