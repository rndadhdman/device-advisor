using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Collectors;

namespace DeviceAdvisor.Services;

/// <summary>
/// Store app names: the sources tried for each form of indirect string (registry <c>@{…}</c>, a manifest's bare and
/// path <c>ms-resource:</c>, absolute <c>ms-resource://</c>), the fall-backs when nothing loads, one version per
/// package with the installed one preferred, a real load from this PC's Calculator or Settings package, and the live
/// software list carrying no raw resource strings. Read-only.
/// </summary>
public static partial class SelfTest
{
    private static void StoreNameTests(SystemProfile profile)
    {
        DfGuarded("Store names · sources", StoreNameSources);
        DfGuarded("Store names · versions", StoreNameVersions);
        DfGuarded("Store names · live", () => StoreNamesLive(profile));
    }

    private static void StoreNameSources()
    {
        const string area = "Store names · sources";
        const string full = "Microsoft.WindowsCalculator_11.2405.2.0_x64__8wekyb3d8bbwe";
        const string name = "Microsoft.WindowsCalculator";

        var registry = "@{" + full + "?ms-resource://Microsoft.WindowsCalculator/Resources/AppStoreName}";
        DfCheck(area, IndirectString.Candidates(registry, null, null).SequenceEqual(new[] { registry }),
            "a registry @{…} value is loaded as it is, with no package needed");

        var bare = IndirectString.Candidates("ms-resource:AppStoreName", full, name).ToList();
        DfCheck(area, bare.Count == 3 && bare[0] == "@{" + full + "?ms-resource://Microsoft.WindowsCalculator/Resources/AppStoreName}" &&
                      bare[1] == "@{" + full + "?ms-resource://Microsoft.WindowsCalculator/AppStoreName}",
            "a manifest's bare key is tried under the package's Resources map first, then at the package root");

        var path = IndirectString.Candidates("ms-resource:Clipchamp/AppName", "Clipchamp.Clipchamp_4.4_x64__yxz", "Clipchamp.Clipchamp").First();
        var absolute = IndirectString.Candidates("ms-resource://Other.Map/Resources/Name", full, name).ToList();
        DfCheck(area, path == "@{Clipchamp.Clipchamp_4.4_x64__yxz?ms-resource://Clipchamp.Clipchamp/Resources/Clipchamp/AppName}" &&
                      absolute.SequenceEqual(new[] { "@{" + full + "?ms-resource://Other.Map/Resources/Name}" }),
            "a key with a path keeps it; an absolute ms-resource:// URI is wrapped unchanged");
        DfCheck(area, !IndirectString.Candidates("ms-resource:AppName", null, name).Any() && !IndirectString.Candidates("ms-resource:", full, name).Any(),
            "a manifest key without its package, or an empty key, gives nothing to try");

        // The loader stubbed: the second source answers, a loader that echoes another resource string is not trusted.
        var tried = new List<string>();
        var loaded = IndirectString.Resolve("ms-resource:AppStoreName", full, name, s => { tried.Add(s); return tried.Count == 2 ? "  Windows Calculator " : null; });
        var echo = IndirectString.Resolve("ms-resource:AppStoreName", full, name, _ => "ms-resource:Other");
        DfCheck(area, loaded == "Windows Calculator" && tried.Count == 2 && echo is null &&
                      IndirectString.Resolve("Paint", full, name, _ => "never") == "Paint" && IndirectString.Resolve("", full, name, _ => "x") is null,
            "sources are tried until one loads (trimmed); a result that is itself indirect is rejected; a plain name passes through");

        DfCheck(area, SoftwareCollector.FallbackPackageName("1527c705-839a-4832-9118-54d4Bd6a0c89",
                          "@{1527c705-839a-4832-9118-54d4Bd6a0c89_10.0.19640.1000_neutral_neutral_cw5n1h2txyewy?ms-resource://FilePicker/Resources/AppxManifest_DisplayName}") == "File Picker" &&
                      SoftwareCollector.FallbackPackageName("Microsoft.WindowsAlarms", "ms-resource:AppName") == "Windows Alarms" &&
                      SoftwareCollector.FallbackPackageName("Microsoft.Windows.ShellExperienceHost", "@{x?ms-resource://Microsoft.Windows.ShellExperienceHost/r}") == "Shell Experience Host",
            "when nothing loads, a GUID-named package takes its resource map's name (File Picker) and others are spelled out from the package name");
    }

    private static void StoreNameVersions()
    {
        const string area = "Store names · versions";
        var picked = SoftwareCollector.CurrentPackages(new[]
        {
            ("Microsoft.ECApp_10.0.26100.4061_neutral__8wekyb3d8bbwe", false),
            ("Microsoft.Paint_11.2.0.0_x64__8wekyb3d8bbwe", true),
            ("Microsoft.ECApp_10.0.26100.9549_neutral__8wekyb3d8bbwe", true),
            ("Microsoft.Paint_11.10.0.0_x64__8wekyb3d8bbwe", true),
            ("Gone.App_2.0.0.0_x64__abc", false),
            ("Gone.App_10.0.0.0_x64__abc", false),
            ("Microsoft.Old_9.0.0.0_x64__abc", true),
            ("Microsoft.Old_12.0.0.0_x64__abc", false)
        });
        DfCheck(area, picked.SequenceEqual(new[]
            {
                "Microsoft.ECApp_10.0.26100.9549_neutral__8wekyb3d8bbwe", "Microsoft.Paint_11.10.0.0_x64__8wekyb3d8bbwe",
                "Gone.App_10.0.0.0_x64__abc", "Microsoft.Old_9.0.0.0_x64__abc"
            }),
            "one version per package: the installed one, newest by number (11.10 over 11.2); the newest when none is on disk; an installed old one over a newer leftover");
    }

    private static void StoreNamesLive(SystemProfile profile)
    {
        const string area = "Store names · live";
        var sample = new[] { "Microsoft.WindowsCalculator", "windows.immersivecontrolpanel", "Microsoft.WindowsNotepad" };
        var probe = false;
        try
        {
            using var root = Reg.Open(Microsoft.Win32.RegistryHive.CurrentUser, @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            var full = root?.GetSubKeyNames().FirstOrDefault(n => sample.Any(s => n.StartsWith(s + "_", StringComparison.OrdinalIgnoreCase)));
            if (full is not null)
            {
                using var k = root!.OpenSubKey(full);
                var raw = k?.GetValue("DisplayName") as string;
                if (IndirectString.IsIndirect(raw))
                {
                    probe = true;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var text = IndirectString.Resolve(raw, full, full.Split('_')[0]);
                    DfCheck(area, !string.IsNullOrEmpty(text) && !IndirectString.IsIndirect(text),
                        $"SHLoadIndirectString loads {full.Split('_')[0]} as \"{text}\" in {sw.ElapsedMilliseconds} ms");
                }
            }
        }
        catch (Exception ex)
        {
            Fail(area, "probe: " + ex.Message);
            return;
        }
        if (!probe) Skip(area, "no Calculator, Settings or Notepad package with an indirect name to load");

        var items = profile["software"]?.Cards.Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows).Select(r => r.Tag).OfType<SoftwareItem>().Distinct().ToList() ?? new();
        var store = items.Where(i => i.Source == "Store").ToList();
        var raw2 = store.Where(i => i.Name.Contains("ms-resource", StringComparison.OrdinalIgnoreCase) || i.Name.StartsWith('@') || Guid.TryParse(i.Name, out _)).Select(i => i.Name).ToList();
        DfCheck(area, raw2.Count == 0,
            raw2.Count == 0 ? $"{store.Count} Store apps listed, none with a raw resource string or a bare GUID for a name" : "raw names: " + string.Join(", ", raw2.Take(5)));
        var publishers = store.Count(i => i.Publisher.Contains("ms-resource", StringComparison.OrdinalIgnoreCase));
        DfCheck(area, publishers == 0, "no Store publisher is a raw resource string");
        var dupes = store.GroupBy(i => i.PackageFullName.Split('_')[0], StringComparer.OrdinalIgnoreCase).Where(g => g.Key.Length > 0 && g.Count() > 1).Select(g => g.Key).ToList();
        DfCheck(area, dupes.Count == 0, dupes.Count == 0 ? "each Store package is listed once" : "listed more than once: " + string.Join(", ", dupes));
    }
}
