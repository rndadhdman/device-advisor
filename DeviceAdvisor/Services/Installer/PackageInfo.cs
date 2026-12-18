using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeviceAdvisor.Services.Installer;

/// <summary>
/// Language editions of one product published as separate WinGet IDs ("Mozilla.Firefox.de", "Mozilla.Firefox.fr"…),
/// folded into one catalog row. Ported from AppDeploy.
/// </summary>
public sealed class LanguageFamilies
{
    public sealed class Family
    {
        public string Title { get; init; } = "";
        public string Key { get; init; } = "";

        /// <summary>The Browse.tsv rows of every edition, the baseline ID first when there is one.</summary>
        public string[][] Members { get; init; } = Array.Empty<string[]>();
    }

    private static readonly string[] Exceptions = { "Lexicool.Lexibar", "Sumdog.Yenka", "KOG.Elsworld", "TRUSTSING.iDefender" };
    private readonly Dictionary<string, Family> _byId = new(StringComparer.OrdinalIgnoreCase);

    public LanguageFamilies(string[][] browse)
    {
        var lookup = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in browse) lookup.TryAdd(r[2], r);

        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var variants = new List<KeyValuePair<string, string[]>>();
        foreach (var row in browse)
        {
            var id = row[2];
            string key;
            if (id.StartsWith("VisionAid.IvonaVoicePack.", StringComparison.OrdinalIgnoreCase))
            {
                key = "VisionAid.IvonaVoicePack";
                titles[key] = "VisionAid Ivona Voice Pack";
            }
            else if (id.StartsWith("VisionAid.NuanceVocalizerVoicePack.", StringComparison.OrdinalIgnoreCase))
            {
                key = "VisionAid.NuanceVocalizerVoicePack";
                titles[key] = "VisionAid Nuance Vocalizer Voice Pack";
            }
            else
            {
                var dot = id.LastIndexOf('.');
                if (dot < 1) continue;
                string prefix = id[..dot], suffix = id[(dot + 1)..];
                if (!prefix.Contains('.') || !Regex.IsMatch(suffix, "^[A-Za-z]{2}(-[A-Za-z]{2,4})?$")) continue;
                if (!IsCulture(suffix)) continue;
                if (!row[1].EndsWith("(" + suffix + ")", StringComparison.OrdinalIgnoreCase) && !Exceptions.Contains(prefix)) continue;
                key = prefix;
                titles[key] = prefix == "Lexicool.Lexibar" ? "Lexibar"
                    : prefix == "TRUSTSING.iDefender" ? "iDefender"
                    : Regex.Replace(row[1], @"\s*\([^()]+\)$", "").Trim();
            }
            variants.Add(new KeyValuePair<string, string[]>(key, row));
        }

        foreach (var group in variants.GroupBy(v => v.Key, StringComparer.OrdinalIgnoreCase))
        {
            var members = group.Select(v => v.Value).ToList();
            lookup.TryGetValue(group.Key, out var baseline);
            if (baseline is not null) members.Insert(0, baseline);
            if (members.Count < 2) continue;
            var rawTitle = baseline is not null && group.Key != "TRUSTSING.iDefender" ? baseline[1] : titles[group.Key];
            rawTitle = Regex.Replace(rawTitle, @"\s*\([A-Za-z]{2}(?:-[A-Za-z]{2,4})?\)$", "").Trim();
            var family = new Family { Key = group.Key, Title = rawTitle, Members = members.ToArray() };
            foreach (var member in members) _byId[member[2]] = family;
        }
    }

    public int Count => _byId.Values.Distinct().Count();

    public Family? Find(string? id) => string.IsNullOrEmpty(id) ? null : _byId.GetValueOrDefault(id);

    /// <summary>"German (de)" for one edition's ID, or "Default package (…)" for the baseline.</summary>
    public static string Language(Family? family, string id)
    {
        if (family is null || string.Equals(id, family.Key, StringComparison.OrdinalIgnoreCase)) return "Default package (" + id + ")";
        var suffix = id[(family.Key.Length + 1)..];
        if (family.Key.StartsWith("VisionAid.", StringComparison.OrdinalIgnoreCase)) return suffix.Replace(".", " / ");
        try
        {
            return CultureInfo.GetCultureInfo(suffix).EnglishName + " (" + suffix + ")";
        }
        catch (CultureNotFoundException)
        {
            return suffix;
        }
    }

    private static bool IsCulture(string name)
    {
        try
        {
            CultureInfo.GetCultureInfo(name);
            return true;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }
}

/// <summary>One installer a manifest publishes: its architecture, locale, scope, type, uninstall keys and MSIX family.</summary>
public sealed class InstallerVariant
{
    public string Arch { get; init; } = "";
    public string Locale { get; init; } = "";
    public string Scope { get; init; } = "";
    public string Kind { get; init; } = "";

    /// <summary>Apps &amp; features registry key names and MSI ProductCodes the installer creates.</summary>
    public string[] Codes { get; init; } = Array.Empty<string>();

    /// <summary>The MSIX package family name, for MSIX installers.</summary>
    public string Family { get; init; } = "";
}

/// <summary>
/// One package's manifest details from <c>Details.zip</c> (the latest version only), ported from AppDeploy without
/// its Intune and detection-script members.
/// </summary>
public sealed class PackageInfo
{
    public string Publisher { get; init; } = "";
    public string Version { get; init; } = "";
    public string Description { get; init; } = "";
    public string Website { get; init; } = "";
    public string License { get; init; } = "";
    public InstallerVariant[] Installers { get; init; } = Array.Empty<InstallerVariant>();

    /// <summary>
    /// Reads one Details.zip entry. The manifests come from YAML, so a value that should be text can arrive as a
    /// number or a boolean ("License: 2.0"); every scalar is taken as text and a missing value as "".
    /// </summary>
    public static PackageInfo Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("The entry is not a JSON object.");
        var installers = new List<InstallerVariant>();
        if (Prop(root, "Installers") is { ValueKind: JsonValueKind.Array } list)
            foreach (var i in list.EnumerateArray())
            {
                if (i.ValueKind != JsonValueKind.Object) continue;
                installers.Add(new InstallerVariant
                {
                    Arch = Text(Prop(i, "Arch")),
                    Locale = Text(Prop(i, "Locale")),
                    Scope = Text(Prop(i, "Scope")),
                    Kind = Text(Prop(i, "Kind")),
                    Codes = Texts(Prop(i, "Codes")),
                    Family = Text(Prop(i, "Family"))
                });
            }
        return new PackageInfo
        {
            Publisher = Text(Prop(root, "Publisher")),
            Version = Text(Prop(root, "Version")),
            Description = Text(Prop(root, "Description")),
            Website = Text(Prop(root, "Website")),
            License = Text(Prop(root, "License")),
            Installers = installers.ToArray()
        };
    }

    private static JsonElement? Prop(JsonElement e, string name)
    {
        foreach (var p in e.EnumerateObject())
            if (p.NameEquals(name) || string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    private static string Text(JsonElement? e) => e is not { } v ? "" : v.ValueKind switch
    {
        JsonValueKind.String => v.GetString() ?? "",
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
        _ => ""
    };

    private static string[] Texts(JsonElement? e) => e switch
    {
        { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Select(x => Text(x)).Where(s => s.Length > 0).ToArray(),
        { } single when Text(single) is { Length: > 0 } s => new[] { s },
        _ => Array.Empty<string>()
    };

    // ------------------------------------------------------------------ views over the installers
    public InstallerVariant[] ForLocale(string? locale) =>
        Installers.Where(i => string.IsNullOrEmpty(locale) || string.Equals(i.Locale, locale, StringComparison.OrdinalIgnoreCase)).ToArray();

    public static string[] Distinct(IEnumerable<string?> values) =>
        values.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>The locales the manifest publishes installers for, for the blade's locale picker.</summary>
    public string[] Locales => Distinct(Installers.Select(i => i.Locale)).OrderBy(l => l, StringComparer.OrdinalIgnoreCase).ToArray();

    public bool HasLocale(string? locale) => !string.IsNullOrEmpty(locale) && Installers.Any(i => string.Equals(i.Locale, locale, StringComparison.OrdinalIgnoreCase));

    public string[] Architectures(string? locale = null) => Distinct(ForLocale(locale).Select(i => i.Arch));

    public bool DeclaresMachine(string? locale = null) => ForLocale(locale).Any(i => string.Equals(i.Scope, "machine", StringComparison.OrdinalIgnoreCase));

    public bool DeclaresUser(string? locale = null) => ForLocale(locale).Any(i => string.Equals(i.Scope, "user", StringComparison.OrdinalIgnoreCase));

    public string ShortInstallerType(string? locale = null)
    {
        var kinds = Distinct(ForLocale(locale).Select(i => i.Kind));
        if (kinds.Length == 0) return "Win32 app";
        var mapped = kinds.Select(MapKindShort).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return mapped.Length == 1 ? mapped[0] : string.Join(" / ", mapped.Take(2));
    }

    public string DetailedInstallerType(string? locale = null)
    {
        var kinds = Distinct(ForLocale(locale).Select(i => i.Kind));
        if (kinds.Length == 0) return "Win32 installer managed by WinGet";
        return string.Join(", ", kinds.Select(MapKindLong).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static string MapKindShort(string kind) => kind.ToLowerInvariant() switch
    {
        "msi" or "wix" => "Win32 (MSI)",
        "msix" or "appx" => "MSIX",
        "inno" => "Win32 (Inno)",
        "nullsoft" => "Win32 (NSIS)",
        "burn" => "Win32 (Burn)",
        "portable" => "Portable",
        "zip" => "Win32 (ZIP)",
        "exe" => "Win32 (EXE)",
        _ => "Win32 (" + kind.ToUpperInvariant() + ")"
    };

    private static string MapKindLong(string kind) => kind.ToLowerInvariant() switch
    {
        "msi" => "Windows Installer (MSI)",
        "wix" => "WiX Windows Installer (MSI)",
        "msix" => "MSIX package",
        "appx" => "AppX package",
        "inno" => "Inno Setup executable (EXE)",
        "nullsoft" => "Nullsoft Scriptable Install System (NSIS EXE)",
        "burn" => "WiX Burn bootstrapper (EXE)",
        "portable" => "Portable executable",
        "zip" => "Compressed archive installer (ZIP)",
        "exe" => "Standard Win32 executable (EXE)",
        _ => string.IsNullOrWhiteSpace(kind) ? "Win32 installer" : kind.ToUpperInvariant()
    };

    /// <summary>"Machine / user", "Machine", "User only", or "Not declared" when the manifest gives no scope.</summary>
    public string ScopeSummary(string? locale = null)
    {
        bool machine = DeclaresMachine(locale), user = DeclaresUser(locale);
        if (machine && user) return "Machine / user";
        if (machine) return "Machine";
        if (user) return "User only";
        return Installers.Length > 0 ? "Not declared" : "—";
    }

    public bool IsUserScopeOnly(string? locale = null)
    {
        var scopes = Distinct(ForLocale(locale).Select(i => i.Scope));
        return scopes.Length > 0 && scopes.All(s => string.Equals(s, "user", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Every Apps &amp; features key and MSI ProductCode the installers declare.</summary>
    public string[] AllProductKeys(string? locale = null) => Distinct(ForLocale(locale).SelectMany(i => i.Codes));

    public string[] PackageFamilies(string? locale = null) => Distinct(ForLocale(locale).Select(i => i.Family));

    /// <summary>"7zip" for "7zip.7zip": the publisher when the manifest names none.</summary>
    public static string InferVendor(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "—";
        var dot = id.IndexOf('.');
        return dot > 0 ? id[..dot] : id;
    }

    /// <summary>An ID as a command-line argument, quoted when it has anything but letters, digits and ._+-.</summary>
    public static string CommandId(string id) => Regex.IsMatch(id, @"\A[A-Za-z0-9._+-]+\z") ? id : "\"" + id + "\"";

    /// <summary>The <c>winget</c> command that does the same as an action here, for the blade's Copy button.</summary>
    public static string WingetCommand(WingetVerbText verb, string id, string? locale, string? scope)
    {
        var parts = new List<string> { "winget", verb.Text, "--id", CommandId(id), "--exact", "--source", "winget" };
        if (verb.TakesLocale && !string.IsNullOrEmpty(locale)) parts.AddRange(new[] { "--locale", locale });
        if (verb.TakesScope && !string.IsNullOrEmpty(scope)) parts.AddRange(new[] { "--scope", scope.Equals("System", StringComparison.OrdinalIgnoreCase) ? "machine" : "user" });
        parts.Add("--silent");
        if (verb.Text is "install" or "upgrade") parts.AddRange(new[] { "--accept-package-agreements", "--accept-source-agreements" });
        return string.Join(" ", parts);
    }
}

/// <summary>A verb as <c>winget.exe</c> spells it, and which options it takes.</summary>
public sealed record WingetVerbText(string Text, bool TakesLocale, bool TakesScope)
{
    public static readonly WingetVerbText Install = new("install", true, true);
    public static readonly WingetVerbText Upgrade = new("upgrade", true, true);
    public static readonly WingetVerbText Repair = new("repair", false, false);
    public static readonly WingetVerbText Uninstall = new("uninstall", false, false);
}
