using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Installer;

/// <summary>
/// The embedded WinGet catalog: <c>Browse.tsv</c> (one line per package: category, name, ID, latest version, silent
/// flag, in popularity order within each category), <c>Catalog.txt</c> (the Featured list: group|name|ID) and
/// <c>Details.zip</c> (one JSON manifest summary per ID). Ported from AppDeploy. Loaded once, on first use, which is
/// when the Installer page is first created; nothing on Device Advisor's start-up path touches it.
/// </summary>
public sealed class CatalogStore
{
    public const int TopAppsPerCategory = 50;
    public const int SearchLimit = 200;
    public const string OtherCategory = "Other applications";

    private static readonly object LoadGate = new();
    private static CatalogStore? _shared;

    /// <summary>True once the catalog has been read (the self-test checks it stays false until the page opens).</summary>
    public static bool IsLoaded => Volatile.Read(ref _shared) is not null;

    /// <summary>The catalog, read on first use.</summary>
    public static CatalogStore Shared
    {
        get
        {
            if (Volatile.Read(ref _shared) is { } s) return s;
            lock (LoadGate)
            {
                return _shared ??= new CatalogStore();
            }
        }
    }

    public static Task<CatalogStore> LoadAsync() => Task.Run(() => Shared);

    /// <summary>How long the first read took.</summary>
    public TimeSpan LoadTime { get; }

    /// <summary>Featured entries as [group, name, id] ("" when the entry has no WinGet ID).</summary>
    public string[][] FeaturedRaw { get; }

    /// <summary>Browse rows as [category, name, id, version, silent].</summary>
    public string[][] BrowseRaw { get; }

    public Dictionary<string, string[]> PackagesById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public LanguageFamilies Families { get; }
    public string[] Categories { get; }
    public Dictionary<string, int> CategoryTotalCounts { get; } = new(StringComparer.OrdinalIgnoreCase);

    private readonly ZipArchive _details;
    private readonly object _zipGate = new();
    private readonly Dictionary<string, ZipArchiveEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PackageInfo> _infoCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The Featured list's groups, mapped to catalog categories for entries that have no catalog row (BuildCatalog.py's FEATURED_MAP).</summary>
    private static readonly Dictionary<string, string> FeaturedMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Web Browsers"] = "Web & browsers", ["Messaging"] = "Chat & meetings", ["Media"] = "Audio & video",
        [".NET"] = "Runtimes & frameworks", ["Java"] = "Runtimes & frameworks", ["Imaging"] = "Design & imaging",
        ["3D Printing"] = "Design & imaging", ["Documents"] = "Office & writing", ["Security"] = "Privacy & protection",
        ["File Sharing"] = "Files & backup", ["Online Storage"] = "Files & backup", ["Other"] = "Windows administration",
        ["Utilities"] = "Windows administration", ["Compression"] = "Files & backup",
        ["VC++ Redistributables"] = "Runtimes & frameworks", ["Developer Tools"] = "Programming & build tools"
    };

    private CatalogStore()
    {
        var sw = Stopwatch.StartNew();
        FeaturedRaw = ReadLines("Installer.Catalog.txt")
            .Select(line => line.Split('|'))
            .Select(p => new[] { p[0].Trim(), p.Length > 1 ? p[1].Trim() : "", p.Length > 2 ? p[2].Trim() : "" })
            .ToArray();
        BrowseRaw = ReadLines("Installer.Browse.tsv")
            .Select(line => line.Split('\t'))
            .Where(p => p.Length >= 5)
            .ToArray();
        foreach (var row in BrowseRaw) PackagesById.TryAdd(row[2], row);

        Families = new LanguageFamilies(BrowseRaw);
        Categories = BrowseRaw.Select(r => r[0]).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => string.Equals(c, OtherCategory, StringComparison.OrdinalIgnoreCase))
            .ThenBy(c => c, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var cat in Categories)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in BrowseRaw)
                if (string.Equals(r[0], cat, StringComparison.OrdinalIgnoreCase)) seen.Add(KeyOf(r[2]));
            CategoryTotalCounts[cat] = seen.Count;
        }

        _details = new ZipArchive(OpenResource("Installer.Details.zip"), ZipArchiveMode.Read);
        foreach (var entry in _details.Entries) _entries.TryAdd(entry.FullName, entry);
        LoadTime = sw.Elapsed;
        Log.Info("app-install", $"Catalog loaded: {BrowseRaw.Length:N0} packages in {Categories.Length} categories, {FeaturedRaw.Length} Featured entries, {_entries.Count:N0} manifests, {LoadTime.TotalMilliseconds:N0} ms");
    }

    public static Stream OpenResource(string logicalName) =>
        typeof(CatalogStore).Assembly.GetManifestResourceStream(logicalName)
        ?? throw new InvalidOperationException("The embedded resource " + logicalName + " is missing from this build.");

    private static IEnumerable<string> ReadLines(string logicalName)
    {
        using var reader = new StreamReader(OpenResource(logicalName), Encoding.UTF8);
        return reader.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    /// <summary>The row key: a language family's key, otherwise the ID itself.</summary>
    public string KeyOf(string id) => Families.Find(id)?.Key ?? id;

    public int ManifestCount => _entries.Count;

    // ------------------------------------------------------------------ manifests
    /// <summary>
    /// The manifest details for one ID. When <paramref name="expectedVersion"/> differs from the version the details
    /// were built from, only the publisher is kept: the rest describes another release.
    /// </summary>
    public PackageInfo GetMetadata(string? id, string? expectedVersion = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return new PackageInfo();
        PackageInfo info;
        lock (_zipGate)
        {
            if (!_infoCache.TryGetValue(id, out var cached))
            {
                cached = TryRead(id, out _) ?? new PackageInfo();
                _infoCache[id] = cached;
            }
            info = cached;
        }
        if (!string.IsNullOrEmpty(expectedVersion) && info.Version.Length > 0 && info.Version != expectedVersion)
            return new PackageInfo { Publisher = info.Publisher.Length > 0 ? info.Publisher : PackageInfo.InferVendor(id), Version = expectedVersion };
        return info;
    }

    /// <summary>Reads one manifest without caching it; null with the reason when it is missing or does not parse.</summary>
    public PackageInfo? TryRead(string id, out string? error)
    {
        error = null;
        lock (_zipGate)
        {
            if (!_entries.TryGetValue(id, out var entry))
            {
                error = "no manifest in Details.zip";
                return null;
            }
            try
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                return PackageInfo.Parse(reader.ReadToEnd());
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }
    }

    // ------------------------------------------------------------------ rows
    public CatalogApp CreateApp(int rank, string name, string id, string? version, string category, string featuredGroup = "")
    {
        var family = Families.Find(id);
        PackagesById.TryGetValue(id, out var browseRow);
        if (string.IsNullOrEmpty(version) && browseRow is not null) version = browseRow[3];
        var silent = browseRow is not null && browseRow[4] == "1" && browseRow[3] == version;
        var meta = id.Length == 0 ? new PackageInfo() : GetMetadata(id, version);
        if (category.Length == 0) category = browseRow?[0] ?? FeaturedMap.GetValueOrDefault(featuredGroup, OtherCategory);
        var title = family?.Title ?? name;
        return new CatalogApp
        {
            Rank = rank,
            Name = title,
            Id = id,
            DisplayId = family?.Key ?? (id.Length == 0 ? "—" : id),
            Publisher = id.Length == 0 ? "—" : meta.Publisher.Length > 0 ? meta.Publisher : PackageInfo.InferVendor(id),
            Category = category,
            FeaturedGroup = featuredGroup,
            InstallerKind = id.Length == 0 ? "—" : meta.ShortInstallerType(),
            ScopeLabel = id.Length == 0 ? "—" : meta.ScopeSummary(),
            DeclaresMachine = meta.DeclaresMachine(),
            DeclaresUser = meta.DeclaresUser(),
            Silent = silent,
            CatalogVersion = string.IsNullOrWhiteSpace(version) ? "—" : version,
            EditionCount = family?.Members.Length ?? 1,
            State = id.Length == 0 ? InstallState.NotInWinget : InstallState.Checking
        };
    }

    /// <summary>The Featured list in its own order, language families folded, entries with no WinGet ID kept.</summary>
    public List<CatalogApp> GetFeatured()
    {
        var list = new List<CatalogApp>(FeaturedRaw.Length);
        var seenFamilies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rank = 1;
        foreach (var row in FeaturedRaw)
        {
            string group = row[0], name = row[1], id = row[2];
            var family = Families.Find(id);
            if (family is not null && !seenFamilies.Add(family.Key)) continue;
            var version = id.Length > 0 && PackagesById.TryGetValue(id, out var meta) ? meta[3] : "";
            list.Add(CreateApp(rank++, name, id, version, "", group));
        }
        return list;
    }

    /// <summary>One category in popularity order, families folded; its Top 50 unless <paramref name="top50Only"/> is false.</summary>
    public List<CatalogApp> GetCategory(string category, bool top50Only = true)
    {
        var list = new List<CatalogApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rank = 1;
        foreach (var row in BrowseRaw)
        {
            if (!string.Equals(row[0], category, StringComparison.OrdinalIgnoreCase)) continue;
            if (!seen.Add(KeyOf(row[2]))) continue;
            list.Add(CreateApp(rank++, row[1], row[2], row[3], category));
            if (top50Only && list.Count >= TopAppsPerCategory) break;
        }
        return list;
    }

    /// <summary>Every package in the catalog, families folded, category by category.</summary>
    public List<CatalogApp> GetAll()
    {
        var list = new List<CatalogApp>(BrowseRaw.Length);
        foreach (var cat in Categories) list.AddRange(GetCategory(cat, false));
        return list;
    }

    /// <summary>
    /// Searches every entry by name and ID: an exact name or ID first; then a package whose ID (or language family)
    /// ends in the query as its last segment ("firefox" → Mozilla.Firefox, "vlc" → VideoLAN.VLC); then AppDeploy's
    /// order: name or ID prefix, name contains, ID contains. Popularity order within each, families folded (a family
    /// ranks by its best member), at most <paramref name="limit"/> rows.
    /// </summary>
    public List<CatalogApp> Search(string? queryText, int limit = SearchLimit)
    {
        var q = (queryText ?? "").Trim();
        if (q.Length == 0) return new List<CatalogApp>();
        var best = new Dictionary<string, KeyValuePair<long, string[]>>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var row in BrowseRaw)
        {
            index++;
            string name = row[1], id = row[2];
            var key = KeyOf(id);
            var score = 0;
            if (string.Equals(name, q, StringComparison.OrdinalIgnoreCase) || string.Equals(id, q, StringComparison.OrdinalIgnoreCase)) score = 1000;
            else if (LastSegmentIs(id, q) || LastSegmentIs(key, q)) score = 800;
            else if (name.StartsWith(q, StringComparison.OrdinalIgnoreCase) || id.StartsWith(q, StringComparison.OrdinalIgnoreCase)) score = 600;
            else if (name.Contains(q, StringComparison.OrdinalIgnoreCase)) score = 350;
            else if (id.Contains(q, StringComparison.OrdinalIgnoreCase)) score = 250;
            if (score == 0) continue;
            var ranked = score * 100000L - index;
            if (!best.TryGetValue(key, out var held) || ranked > held.Key) best[key] = new KeyValuePair<long, string[]>(ranked, row);
        }
        return best.Values.OrderByDescending(kv => kv.Key).Take(limit)
            .Select((kv, i) => CreateApp(i + 1, kv.Value[1], kv.Value[2], kv.Value[3], kv.Value[0]))
            .ToList();
    }

    private static bool LastSegmentIs(string id, string q)
    {
        var dot = id.LastIndexOf('.');
        return dot >= 0 && id.Length - dot - 1 == q.Length && id.EndsWith(q, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Sets a row's state from an inventory keyed by WinGet ID; a family is installed when any edition is.</summary>
    public void ApplyInventory(CatalogApp app, IReadOnlyDictionary<string, InstalledPackage>? inventory, bool failed)
    {
        if (!app.InWinget)
        {
            app.State = InstallState.NotInWinget;
            return;
        }
        if (inventory is null)
        {
            app.State = failed ? InstallState.Unknown : InstallState.Checking;
            app.InstalledVersion = "";
            app.AvailableVersion = "";
            return;
        }
        var found = new List<InstalledPackage>();
        if (Families.Find(app.Id) is { } family)
        {
            foreach (var member in family.Members)
                if (inventory.TryGetValue(member[2], out var p)) found.Add(p);
        }
        else if (inventory.TryGetValue(app.Id, out var p)) found.Add(p);

        if (found.Count == 0)
        {
            app.State = InstallState.NotInstalled;
            app.InstalledVersion = "";
            app.AvailableVersion = "";
            return;
        }
        app.State = found.Any(p => p.UpdateAvailable) ? InstallState.UpdateAvailable : InstallState.Installed;
        app.InstalledVersion = string.Join(", ", found.Select(p => p.InstalledVersion).Where(v => v.Length > 0).Distinct());
        app.AvailableVersion = string.Join(", ", found.Where(p => p.UpdateAvailable).Select(p => p.AvailableVersion).Where(v => v.Length > 0).Distinct());
    }
}

/// <summary>
/// Finds the Uninstaller's entry for an installed WinGet package, so Uninstall can hand the app over with it ticked
/// (and the leftover scan still runs). Rules, in order: the Apps &amp; features key or Store package WinGet reports for
/// a local entry; the uninstall keys and MSI ProductCodes in the manifest; its MSIX package family; then the display name.
/// </summary>
public static class UninstallMatcher
{
    public const string RuleKey = "Apps & features key";
    public const string RuleStore = "Store package";
    public const string RuleCode = "Manifest product code or key";
    public const string RuleFamily = "Manifest package family";
    public const string RuleName = "Display name";

    public static UninstallMatch Match(InstalledPackage p, IReadOnlyList<SoftwareItem> items, CatalogStore? store)
    {
        // Local entries WinGet could not map: "ARP\Machine\X64\<key>", "ARP\User\X64\<key>", "MSIX\<package full name>".
        if (p.Id.StartsWith(@"ARP\", StringComparison.OrdinalIgnoreCase))
        {
            var parts = p.Id.Split('\\');
            if (parts.Length >= 4)
            {
                var key = string.Join("\\", parts.Skip(3));
                var hive = parts[1].Equals("Machine", StringComparison.OrdinalIgnoreCase) ? "HKLM" : "HKCU";
                var hit = items.FirstOrDefault(i => !i.IsStoreApp && LastSegment(i.RegistryKey).Equals(key, StringComparison.OrdinalIgnoreCase) && i.RegistryKey.StartsWith(hive, StringComparison.OrdinalIgnoreCase))
                          ?? items.FirstOrDefault(i => !i.IsStoreApp && LastSegment(i.RegistryKey).Equals(key, StringComparison.OrdinalIgnoreCase));
                if (hit is not null) return new UninstallMatch(p, hit, RuleKey);
            }
        }
        else if (p.Id.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase))
        {
            var full = p.Id[5..];
            var hit = items.FirstOrDefault(i => i.PackageFullName.Equals(full, StringComparison.OrdinalIgnoreCase))
                      ?? items.FirstOrDefault(i => i.PackageFullName.Length > 0 && FamilyOf(i.PackageFullName).Equals(FamilyOf(full), StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return new UninstallMatch(p, hit, RuleStore);
        }
        else if (store is not null && WingetClient.IsValidId(p.Id))
        {
            var meta = store.GetMetadata(p.Id);
            var codes = meta.AllProductKeys();
            if (codes.Length > 0)
            {
                var hit = items.FirstOrDefault(i => !i.IsStoreApp && codes.Any(c =>
                    c.Equals(i.ProductCode, StringComparison.OrdinalIgnoreCase) || c.Equals(LastSegment(i.RegistryKey), StringComparison.OrdinalIgnoreCase)));
                if (hit is not null) return new UninstallMatch(p, hit, RuleCode);
            }
            var families = meta.PackageFamilies();
            if (families.Length > 0)
            {
                var hit = items.FirstOrDefault(i => i.PackageFullName.Length > 0 && families.Contains(FamilyOf(i.PackageFullName), StringComparer.OrdinalIgnoreCase));
                if (hit is not null) return new UninstallMatch(p, hit, RuleFamily);
            }
        }

        var name = Normalize(p.Name);
        if (name.Length >= 3)
        {
            var publisher = store is not null && WingetClient.IsValidId(p.Id) ? store.GetMetadata(p.Id).Publisher : "";
            var byName = items.Where(i => Normalize(i.Name) == name).ToList();
            var hit = byName.FirstOrDefault(i => publisher.Length > 0 && SamePublisher(publisher, i.Publisher)) ?? (byName.Count == 1 ? byName[0] : null);
            if (hit is not null) return new UninstallMatch(p, hit, RuleName);
        }
        return new UninstallMatch(p, null, "");
    }

    public static string LastSegment(string registryKey)
    {
        var i = registryKey.LastIndexOf('\\');
        return i >= 0 ? registryKey[(i + 1)..] : registryKey;
    }

    /// <summary>"Name_PublisherId" from "Name_Version_Arch_Resource_PublisherId".</summary>
    public static string FamilyOf(string packageFullName)
    {
        var parts = packageFullName.Split('_');
        return parts.Length >= 5 ? parts[0] + "_" + parts[^1] : packageFullName;
    }

    /// <summary>A display name without versions, architectures and punctuation: "Mozilla Firefox (x64 en-US)" and "Mozilla Firefox" both read "mozillafirefox".</summary>
    public static string Normalize(string name)
    {
        var s = System.Text.RegularExpressions.Regex.Replace(name.ToLowerInvariant(), @"\((x64|x86|64-bit|32-bit|arm64)[^)]*\)|\b(x64|x86|64-bit|32-bit)\b|\bv?\d+(\.\d+)+\b", " ");
        return new string(s.Where(char.IsLetterOrDigit).ToArray());
    }

    private static bool SamePublisher(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return false;
        var first = new string(a.ToLowerInvariant().TakeWhile(char.IsLetterOrDigit).ToArray());
        return first.Length >= 3 && b.Contains(first, StringComparison.OrdinalIgnoreCase);
    }
}
