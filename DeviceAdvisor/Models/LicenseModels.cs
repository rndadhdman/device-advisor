namespace DeviceAdvisor.Models;

public enum LicenseKind
{
    /// <summary>The full 25-character key, decoded from the product's own registry entry.</summary>
    ProductKey,
    /// <summary>Only the last five characters, which is all Windows licensing keeps once a key is installed.</summary>
    PartialKey,
    /// <summary>Licensed to a signed-in account (Microsoft 365); there is no key on the device.</summary>
    Subscription,
    /// <summary>A vendor serial number stored as text.</summary>
    Serial,
    /// <summary>A registration file naming who the product is licensed to.</summary>
    Registration
}

/// <summary>One software license found on this PC: a product key, a subscription, a serial or a registration.</summary>
public sealed class LicenseItem
{
    public string Product { get; init; } = "";
    public string Publisher { get; init; } = "";
    public LicenseKind Kind { get; init; }
    /// <summary>The key or serial as shown: in full, "XXXXX-XXXXX-XXXXX-XXXXX-ABCDE" for a partial key, or empty.</summary>
    public string Key { get; set; } = "";
    /// <summary>Channel or license type: Retail, Volume (KMS), Volume (MAK), OEM, Subscription…</summary>
    public string License { get; set; } = "";
    public string Status { get; set; } = "";
    public RowStatus Severity { get; set; }
    /// <summary>Where it was read from, in words.</summary>
    public string FoundIn { get; set; } = "";
    /// <summary>A registry path or file a person could go and look at.</summary>
    public string Location { get; set; } = "";
    /// <summary>Office's Click-to-Run placeholder key, installed until the real license takes over.</summary>
    public bool IsPlaceholder { get; init; }
    public string Note { get; set; } = "";
    public List<(string Label, string Value)> Details { get; } = new();

    public bool HasFullKey => Kind is LicenseKind.ProductKey or LicenseKind.Serial && Key.Length > 0;
    /// <summary>The last five characters of the key, for pairing a full key with Windows licensing's partial one.</summary>
    public string KeyTail => Key.Length >= 5 ? Key[^5..] : "";

    public string KeyCell => Kind switch
    {
        LicenseKind.Subscription => "None (account license)",
        LicenseKind.Registration => Key.Length > 0 ? Key : "Registration file",
        _ => Key
    };
}
