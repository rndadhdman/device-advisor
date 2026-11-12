using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services;

/// <summary>
/// Reads the machine (and current-user) certificate stores and flags what deserves a look: expired or expiring
/// certificates, self-signed certificates in the Personal store, and root CAs that are not part of the Microsoft
/// Trusted Root Program (the ones added by software, proxies or people).
/// </summary>
internal static class CertificateService
{
    public const int ExpiringDays = 60;

    private static readonly (StoreLocation location, StoreName name, string label)[] Stores =
    {
        (StoreLocation.LocalMachine, StoreName.My, "My"),
        (StoreLocation.LocalMachine, StoreName.Root, "Root"),
        (StoreLocation.LocalMachine, StoreName.AuthRoot, "AuthRoot"),
        (StoreLocation.LocalMachine, StoreName.CertificateAuthority, "CA"),
        (StoreLocation.LocalMachine, StoreName.TrustedPublisher, "TrustedPublisher"),
        (StoreLocation.CurrentUser, StoreName.My, "My"),
        (StoreLocation.CurrentUser, StoreName.Root, "Root"),
        (StoreLocation.CurrentUser, StoreName.TrustedPublisher, "TrustedPublisher")
    };

    public static List<CertificateItem> ReadAll(out HashSet<string>? trustedProgram)
    {
        trustedProgram = MicrosoftTrustedRoots();
        var items = new List<CertificateItem>();
        foreach (var (location, name, label) in Stores)
        {
            try
            {
                using var store = new X509Store(name, location);
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                foreach (var cert in store.Certificates)
                {
                    try { items.Add(Convert(cert, label, location, trustedProgram)); }
                    catch { }
                    finally { cert.Dispose(); }
                }
            }
            catch { }
        }
        return items;
    }

    private static CertificateItem Convert(X509Certificate2 cert, string store, StoreLocation location, HashSet<string>? trusted)
    {
        var item = new CertificateItem
        {
            Store = store,
            StoreLocation = location == StoreLocation.LocalMachine ? "Local machine" : "Current user",
            Subject = cert.GetNameInfo(X509NameType.SimpleName, false),
            FriendlyName = cert.FriendlyName,
            Issuer = cert.GetNameInfo(X509NameType.SimpleName, true),
            NotBefore = cert.NotBefore,
            NotAfter = cert.NotAfter,
            Thumbprint = cert.Thumbprint,
            SerialNumber = cert.SerialNumber,
            Algorithm = cert.SignatureAlgorithm.FriendlyName ?? cert.SignatureAlgorithm.Value ?? "",
            KeySize = KeySize(cert),
            IsSelfSigned = cert.SubjectName.RawData.AsSpan().SequenceEqual(cert.IssuerName.RawData)
        };
        try { item.HasPrivateKey = cert.HasPrivateKey; } catch { }
        if (item.Subject.Length == 0) item.Subject = cert.Subject;
        if (item.Issuer.Length == 0) item.Issuer = cert.Issuer;
        try
        {
            foreach (var ext in cert.Extensions)
            {
                if (ext is X509EnhancedKeyUsageExtension eku)
                    item.EnhancedKeyUsage = string.Join(", ", eku.EnhancedKeyUsages.Cast<Oid>().Select(o => o.FriendlyName ?? o.Value));
                else if (ext.Oid?.Value == "2.5.29.17")
                    item.SubjectAlternativeNames = ext.Format(false).Replace("DNS Name=", "").Replace(", ", ", ");
            }
        }
        catch { }

        // Flags, most serious first.
        var days = item.DaysToExpiry;
        if (item.IsRoot && item.HasPrivateKey)
            item.Flag = "Root CA with private key on this device";
        else if (item.IsRoot && KnownBadRoot(item.Subject))
            item.Flag = "Known compromised root";
        else if (item.IsRoot && trusted is not null && !trusted.Contains(item.Thumbprint) && item.IsSelfSigned && !IsMicrosoftRoot(item))
            item.Flag = "Not in the Microsoft Trusted Root Program";
        else if (item.IsExpired && store == "My")
            item.Flag = "Expired";
        else if (days <= ExpiringDays && store == "My")
            item.Flag = $"Expires in {days} day(s)";
        else if (item.IsSelfSigned && store == "My")
            item.Flag = "Self-signed";
        else if (item.Algorithm.Contains("sha1", StringComparison.OrdinalIgnoreCase) && store == "My" && !item.IsExpired)
            item.Flag = "SHA-1 signature";
        else if (item.KeySize > 0 && item.KeySize < 2048 && item.Algorithm.Contains("RSA", StringComparison.OrdinalIgnoreCase) && store is "My" or "CA" && !item.IsExpired)
            item.Flag = $"Weak key ({item.KeySize}-bit RSA)";
        else if (item.IsExpired && item.IsRoot)
            item.Flag = "Expired root";
        return item;
    }

    private static int KeySize(X509Certificate2 cert)
    {
        try { using var rsa = cert.GetRSAPublicKey(); if (rsa is not null) return rsa.KeySize; } catch { }
        try { using var ecdsa = cert.GetECDsaPublicKey(); if (ecdsa is not null) return ecdsa.KeySize; } catch { }
        return 0;
    }

    private static readonly string[] BadRoots = { "Superfish", "eDellRoot", "DSDTestProvider", "PrivDog", "Komodia", "Wajam", "System Alerts", "SecureSSL" };

    public static bool KnownBadRoot(string subject) => BadRoots.Any(b => subject.Contains(b, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ Microsoft CTL
    /// <summary>
    /// SHA-1 thumbprints of every root in the Microsoft Trusted Root Program, read from the CTL Windows caches in the
    /// registry (the same list the AuthRoot auto-update uses). Returns null when it cannot be read so callers can degrade.
    /// </summary>
    public static HashSet<string>? MicrosoftTrustedRoots()
    {
        try
        {
            byte[]? encoded = null;
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            {
                using var hiveKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = hiveKey.OpenSubKey(@"SOFTWARE\Microsoft\SystemCertificates\AuthRoot\AutoUpdate");
                if (key?.GetValue("EncodedCtl") is byte[] bytes && bytes.Length > 0) { encoded = bytes; break; }
            }
            if (encoded is null) return null;
            var thumbprints = ParseCtl(encoded);
            if (thumbprints.Count < 50) return null; // a real CTL has a few hundred roots; anything smaller is suspect
            // Microsoft's own roots are shipped with Windows rather than via the CTL download.
            foreach (var t in MicrosoftShippedRoots) thumbprints.Add(t);
            return thumbprints;
        }
        catch
        {
            return null;
        }
    }

    // Roots that ship in the Windows image (Microsoft's own PKI), which are not listed in the AuthRoot CTL.
    private static readonly string[] MicrosoftShippedRoots =
    {
        "CDD4EEAE6000AC7F40C3802C171E30148030C072", // Microsoft Root Certificate Authority
        "3B1EFD3A66EA28B16697394703A72CA340A05BD5", // Microsoft Root Certificate Authority 2010
        "8F43288AD272F3103B6FB1428485EA3014C0BCFE", // Microsoft Root Certificate Authority 2011
        "A43489159A520F0D93D032CCAF37E7FE20A8B419", // Microsoft Root Authority
        "245C97DF7514E7CF2DF8BE72AE957B9E04741E85", // Copyright (c) 1997 Microsoft Corp.
        "7F88CD7223F3C813818C994614A89C99FA3B5247", // Microsoft Authenticode(tm) Root Authority
        "06F1AA330B927B753A40E68CDF22E34BCBEF3352", // Microsoft ECC TS Root Certificate Authority 2018
        "999A64C37FF47D9FAB95F14769891460EEC4C3C5", // Microsoft ECC Product Root Certificate Authority 2018
        "D4DE20D05E66FC53FE1A50882C78DB2852CAE474", // Baltimore CyberTrust Root
        "A8985D3A65E5E5C4B2D7D66D40C6DD2FB19C5436", // DigiCert Global Root CA
        "0563B8630D62D75ABBC8AB1E4BDFB5A899B24D43", // DigiCert Assured ID Root CA
        "5FB7EE0633E259DBAD0C4C9AE6D38F1A61C7DC25", // DigiCert High Assurance EV Root CA
        "DF3C24F9BFD666761B268073FE06D1CC8D4F82A4", // DigiCert Global Root G2
        "B1BC968BD4F49D622AA89A81F2150152A41D829C", // GlobalSign Root CA
        "2796BAE63F1801E277261BA0D77770028F20EEE4", // Go Daddy Class 2
        "AD7E1C28B064EF8F6003402014C3D0E3370EB58A", // Starfield Class 2
        "742C3192E607E424EB4549542BE1BBC53E6174E2", // VeriSign Class 3 Public Primary CA
        "4EB6D578499B1CCF5F581EAD56BE3D9B6744A5E5", // VeriSign Class 3 Public Primary CA - G5
        "BE36A4562FB2EE05DBB3D32323ADF445084ED656", // Thawte Timestamping CA
        "3679CA35668772304D30A5FB873B0FA77BB70D54", // VeriSign Universal Root
        "DE28F4A4FFE5B92FA3C503D1A349A7F9962A8212", // GeoTrust Global CA
        "2B8F1B57330DBBA2D07A6C51F70EE90DDAB9AD8E", // USERTrust RSA
        "D1EB23A46D17D68FD92564C2F1F1601764D8E349", // AAA Certificate Services
        "B31EB1B740E36C8402DADC37D44DF5D4674952F9", // Entrust Root CA
        "8CF427FD790C3AD166068DE81E57EFBB932272D4", // Entrust Root G2
        "AFE5D244A8D1194230FF479FE2F897BBCD7A8CB4", // COMODO RSA
        "5F3B8CF2F810B37D78B4CEEC1919C37334B9C774", // Microsoft Identity Verification Root Certificate Authority 2020
        "73A5E64A3BFF8316FF0EDCCC618A906E4EAE4D74"  // Microsoft RSA Root Certificate Authority 2017
    };

    /// <summary>Microsoft's own PKI roots ship in the Windows image rather than through the CTL download, so a Microsoft-issued root is never flagged.</summary>
    private static bool IsMicrosoftRoot(CertificateItem c) =>
        c.IsSelfSigned && (c.Subject.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase) || c.Subject.Contains("Microsoft Corp", StringComparison.OrdinalIgnoreCase));

    private const uint X509AsnEncoding = 0x00000001;
    private const uint Pkcs7AsnEncoding = 0x00010000;

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern IntPtr CertCreateCTLContext(uint dwMsgAndCertEncodingType, byte[] pbCtlEncoded, uint cbCtlEncoded);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CertFreeCTLContext(IntPtr pCtlContext);

    [StructLayout(LayoutKind.Sequential)]
    private struct CTL_CONTEXT
    {
        public uint dwMsgAndCertEncodingType;
        public IntPtr pbCtlEncoded;
        public uint cbCtlEncoded;
        public IntPtr pCtlInfo;
        public IntPtr hCertStore;
        public IntPtr hCryptMsg;
        public IntPtr pbCtlContent;
        public uint cbCtlContent;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_BLOB
    {
        public uint cbData;
        public IntPtr pbData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CTL_USAGE
    {
        public uint cUsageIdentifier;
        public IntPtr rgpszUsageIdentifier;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_ALGORITHM_IDENTIFIER
    {
        public IntPtr pszObjId;
        public CRYPT_BLOB Parameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CTL_INFO
    {
        public uint dwVersion;
        public CTL_USAGE SubjectUsage;
        public CRYPT_BLOB ListIdentifier;
        public CRYPT_BLOB SequenceNumber;
        public System.Runtime.InteropServices.ComTypes.FILETIME ThisUpdate;
        public System.Runtime.InteropServices.ComTypes.FILETIME NextUpdate;
        public CRYPT_ALGORITHM_IDENTIFIER SubjectAlgorithm;
        public uint cCTLEntry;
        public IntPtr rgCTLEntry;
        public uint cExtension;
        public IntPtr rgExtension;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CTL_ENTRY
    {
        public CRYPT_BLOB SubjectIdentifier;
        public uint cAttribute;
        public IntPtr rgAttribute;
    }

    private static HashSet<string> ParseCtl(byte[] encoded)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ctx = CertCreateCTLContext(X509AsnEncoding | Pkcs7AsnEncoding, encoded, (uint)encoded.Length);
        if (ctx == IntPtr.Zero) return set;
        try
        {
            var context = Marshal.PtrToStructure<CTL_CONTEXT>(ctx);
            if (context.pCtlInfo == IntPtr.Zero) return set;
            var info = Marshal.PtrToStructure<CTL_INFO>(context.pCtlInfo);
            var entrySize = Marshal.SizeOf<CTL_ENTRY>();
            for (var i = 0; i < info.cCTLEntry; i++)
            {
                var entry = Marshal.PtrToStructure<CTL_ENTRY>(info.rgCTLEntry + i * entrySize);
                if (entry.SubjectIdentifier.cbData == 0 || entry.SubjectIdentifier.pbData == IntPtr.Zero) continue;
                var bytes = new byte[entry.SubjectIdentifier.cbData];
                Marshal.Copy(entry.SubjectIdentifier.pbData, bytes, 0, bytes.Length);
                set.Add(System.Convert.ToHexString(bytes));
            }
        }
        finally
        {
            CertFreeCTLContext(ctx);
        }
        return set;
    }

    // ------------------------------------------------------------------ actions
    public static ActionResult Remove(CertificateItem c)
    {
        try
        {
            var location = c.StoreLocation.StartsWith("Local") ? StoreLocation.LocalMachine : StoreLocation.CurrentUser;
            using var store = new X509Store(c.Store, location);
            store.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, c.Thumbprint, false);
            if (found.Count == 0) return ActionResult.Failure("The certificate is no longer in the store.");
            store.RemoveRange(found);
            return ActionResult.Success($"Removed '{c.Subject}' from {c.StoreLocation} › {StoreLabel(c.Store)}.");
        }
        catch (CryptographicException ex) when (ex.HResult == unchecked((int)0x80070005))
        {
            return ActionResult.Failure("Access denied. Removing from the local machine store requires administrator rights.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult Export(CertificateItem c, string folder)
    {
        try
        {
            var location = c.StoreLocation.StartsWith("Local") ? StoreLocation.LocalMachine : StoreLocation.CurrentUser;
            using var store = new X509Store(c.Store, location);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, c.Thumbprint, false);
            if (found.Count == 0) return ActionResult.Failure("The certificate is no longer in the store.");
            Directory.CreateDirectory(folder);
            var safe = string.Concat(c.Subject.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)).Trim();
            if (safe.Length == 0) safe = c.Thumbprint;
            var file = Path.Combine(folder, safe + ".cer");
            File.WriteAllBytes(file, found[0].Export(X509ContentType.Cert));
            ManagementService.OpenFolder(file);
            return ActionResult.Success("Exported the public certificate to " + file + ".");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static string StoreLabel(string store) => store switch
    {
        "My" => "Personal",
        "Root" => "Trusted Root Certification Authorities",
        "AuthRoot" => "Third-Party Root Certification Authorities",
        "CA" => "Intermediate Certification Authorities",
        "TrustedPublisher" => "Trusted Publishers",
        _ => store
    };
}
