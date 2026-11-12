using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services;

/// <summary>
/// Enumerates extensions in every Chromium (Edge, Chrome, Brave, Vivaldi, Opera) and Firefox profile of each user
/// whose profile folder is readable, flags risky permissions, and removes or policy-blocks them on request.
/// </summary>
internal static class BrowserExtensionService
{
    public sealed record Browser(string Name, string ProcessName, string RelativeUserData, bool IsFirefox, bool ProfileIsRoot, string PolicyKey, string ExeAppPath);

    public static readonly Browser[] Browsers =
    {
        new("Microsoft Edge", "msedge", @"AppData\Local\Microsoft\Edge\User Data", false, false, @"SOFTWARE\Policies\Microsoft\Edge", "msedge.exe"),
        new("Google Chrome", "chrome", @"AppData\Local\Google\Chrome\User Data", false, false, @"SOFTWARE\Policies\Google\Chrome", "chrome.exe"),
        new("Brave", "brave", @"AppData\Local\BraveSoftware\Brave-Browser\User Data", false, false, @"SOFTWARE\Policies\BraveSoftware\Brave", "brave.exe"),
        new("Vivaldi", "vivaldi", @"AppData\Local\Vivaldi\User Data", false, false, @"SOFTWARE\Policies\Vivaldi", "vivaldi.exe"),
        new("Opera", "opera", @"AppData\Roaming\Opera Software\Opera Stable", false, true, @"SOFTWARE\Policies\Opera Software\Opera", "opera.exe"),
        new("Firefox", "firefox", @"AppData\Roaming\Mozilla\Firefox\Profiles", true, false, @"SOFTWARE\Policies\Mozilla\Firefox", "firefox.exe")
    };

    private static readonly string[] RiskyPermissions =
    {
        "<all_urls>", "*://*/*", "http://*/*", "https://*/*", "file:///*", "webRequest", "webRequestBlocking", "declarativeNetRequest", "declarativeNetRequestWithHostAccess",
        "cookies", "history", "tabs", "clipboardRead", "nativeMessaging", "debugger", "proxy", "management", "scripting", "downloads", "privacy", "contentSettings",
        "webNavigation", "browsingData", "identity", "pageCapture", "desktopCapture", "tabCapture", "geolocation", "enterprise.platformKeys", "certificateProvider"
    };

    // ------------------------------------------------------------------ enumeration
    public static List<BrowserExtensionItem> ReadAll()
    {
        var items = new List<BrowserExtensionItem>();
        foreach (var userDir in UserProfileDirs())
        {
            var user = Path.GetFileName(userDir);
            foreach (var b in Browsers)
            {
                var root = Path.Combine(userDir, b.RelativeUserData);
                if (!Directory.Exists(root)) continue;
                try
                {
                    if (b.IsFirefox) foreach (var profile in Directory.EnumerateDirectories(root)) ReadFirefoxProfile(b, user, profile, items);
                    else if (b.ProfileIsRoot) ReadChromiumProfile(b, user, root, items);
                    else
                        foreach (var profile in Directory.EnumerateDirectories(root))
                            if (File.Exists(Path.Combine(profile, "Secure Preferences")) || File.Exists(Path.Combine(profile, "Preferences")))
                                ReadChromiumProfile(b, user, profile, items);
                }
                catch { }
            }
        }
        var forced = ForcedIds();
        foreach (var i in items)
            if (forced.TryGetValue(i.Browser, out var set) && set.Contains(i.Id)) i.ForcedByPolicy = true;
        return items.OrderBy(i => i.Browser).ThenBy(i => i.Profile).ThenBy(i => i.Name).ToList();
    }

    private static IEnumerable<string> UserProfileDirs()
    {
        var mine = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { mine };
        yield return mine;
        var usersRoot = Path.GetDirectoryName(mine);
        if (usersRoot is null) yield break;
        IEnumerable<string> others;
        try { others = Directory.EnumerateDirectories(usersRoot).ToList(); } catch { yield break; }
        foreach (var d in others)
        {
            if (!seen.Add(d)) continue;
            var name = Path.GetFileName(d);
            if (name is "Public" or "Default" or "Default User" or "All Users") continue;
            bool readable;
            try { readable = Directory.Exists(Path.Combine(d, "AppData")) && Directory.EnumerateDirectories(Path.Combine(d, "AppData")).Any(); } catch { readable = false; }
            if (readable) yield return d;
        }
    }

    private static void ReadChromiumProfile(Browser b, string user, string profileDir, List<BrowserExtensionItem> items)
    {
        var profileName = b.ProfileIsRoot ? "Default" : Path.GetFileName(profileDir);
        var settings = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in new[] { "Secure Preferences", "Preferences" })
        {
            try
            {
                var path = Path.Combine(profileDir, file);
                if (!File.Exists(path)) continue;
                var node = JsonNode.Parse(File.ReadAllText(path));
                if (node?["extensions"]?["settings"] is JsonObject s)
                    foreach (var (id, val) in s)
                        if (val is JsonObject o && !settings.ContainsKey(id)) settings[id] = o;
            }
            catch { }
        }

        var extRoot = Path.Combine(profileDir, "Extensions");
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(extRoot))
        {
            foreach (var idDir in Directory.EnumerateDirectories(extRoot))
            {
                var id = Path.GetFileName(idDir);
                if (id.Equals("Temp", StringComparison.OrdinalIgnoreCase)) continue;
                string? versionDir = null;
                try { versionDir = Directory.EnumerateDirectories(idDir).Where(v => File.Exists(Path.Combine(v, "manifest.json"))).OrderByDescending(v => v).FirstOrDefault(); } catch { }
                if (versionDir is null) continue;
                var item = FromManifest(b, user, profileName, profileDir, id, versionDir);
                if (item is null) continue;
                settings.TryGetValue(id, out var s);
                ApplyChromiumSettings(item, s);
                if (s?["location"]?.GetValue<int>() is 5 or 10) continue; // component extensions
                items.Add(item);
                listed.Add(id);
            }
        }
        // Extensions that live outside the Extensions folder (unpacked / developer mode) still have a settings entry with a path.
        foreach (var (id, s) in settings)
        {
            if (listed.Contains(id)) continue;
            var path = s["path"]?.GetValue<string>() ?? "";
            if (path.Length == 0 || !Path.IsPathRooted(path) || !File.Exists(Path.Combine(path, "manifest.json"))) continue;
            var item = FromManifest(b, user, profileName, profileDir, id, path);
            if (item is null) continue;
            ApplyChromiumSettings(item, s);
            item.FromStore = false;
            items.Add(item);
        }
    }

    private static void ApplyChromiumSettings(BrowserExtensionItem item, JsonObject? s)
    {
        if (s is null) return;
        item.Enabled = (s["state"]?.GetValue<int>() ?? 1) == 1;
        // from_webstore is only set for the Chrome Web Store; Edge Add-ons installs are recognised by the manifest update_url.
        item.FromStore = item.FromStore || (s["from_webstore"]?.GetValue<bool>() ?? false);
        var location = s["location"]?.GetValue<int>() ?? 1;
        if (location is 7 or 9) item.ForcedByPolicy = true;
        if (s["install_time"]?.GetValue<string>() is { Length: > 0 } t && long.TryParse(t, out var micro))
        {
            try { item.InstalledAt = Fmt.DateTime(DateTime.FromFileTimeUtc(micro * 10).ToLocalTime()); } catch { }
        }
        var granted = s["granted_permissions"];
        if (granted is JsonObject g)
        {
            var extra = new List<string>();
            foreach (var key in new[] { "api", "explicit_host", "scriptable_host" })
                if (g[key] is JsonArray arr) extra.AddRange(arr.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0));
            foreach (var p in extra) if (!item.Permissions.Contains(p)) item.Permissions.Add(p);
        }
        item.RiskyPermissions = item.Permissions.Where(IsRisky).Distinct().ToList();
    }

    private static BrowserExtensionItem? FromManifest(Browser b, string user, string profileName, string profileDir, string id, string versionDir)
    {
        try
        {
            var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(versionDir, "manifest.json"))) as JsonObject;
            if (manifest is null) return null;
            var item = new BrowserExtensionItem
            {
                Browser = b.Name,
                Profile = user + " › " + profileName,
                Id = id,
                Version = manifest["version"]?.GetValue<string>() ?? "",
                Path = versionDir,
                BrowserProcess = b.ProcessName,
                BrowserExe = BrowserExe(b),
                Homepage = manifest["homepage_url"]?.GetValue<string>() ?? "",
                FromStore = manifest["update_url"]?.GetValue<string>()?.Contains("google.com/service/update2/crx") == true || manifest["update_url"]?.GetValue<string>()?.Contains("edge.microsoft.com") == true
            };
            item.Name = Localize(manifest["name"]?.GetValue<string>() ?? id, manifest, versionDir);
            item.Description = Localize(manifest["description"]?.GetValue<string>() ?? "", manifest, versionDir);
            foreach (var key in new[] { "permissions", "host_permissions", "optional_permissions" })
                if (manifest[key] is JsonArray arr)
                    foreach (var p in arr)
                        if (p is JsonValue v && v.TryGetValue<string>(out var str) && str.Length > 0 && (key != "optional_permissions")) item.Permissions.Add(str);
            item.RiskyPermissions = item.Permissions.Where(IsRisky).Distinct().ToList();
            return item;
        }
        catch
        {
            return null;
        }
    }

    private static string Localize(string value, JsonObject manifest, string dir)
    {
        if (!value.StartsWith("__MSG_") || !value.EndsWith("__")) return value;
        var key = value[6..^2];
        var locales = new List<string>();
        if (manifest["default_locale"]?.GetValue<string>() is { Length: > 0 } dl) locales.Add(dl);
        locales.AddRange(new[] { "en", "en_US", "en_GB" });
        foreach (var locale in locales.Distinct())
        {
            try
            {
                var file = Path.Combine(dir, "_locales", locale, "messages.json");
                if (!File.Exists(file)) continue;
                var msgs = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
                if (msgs is null) continue;
                foreach (var (k, v) in msgs)
                    if (k.Equals(key, StringComparison.OrdinalIgnoreCase) && v?["message"]?.GetValue<string>() is { } m) return m;
            }
            catch { }
        }
        return value;
    }

    private static void ReadFirefoxProfile(Browser b, string user, string profileDir, List<BrowserExtensionItem> items)
    {
        var file = Path.Combine(profileDir, "extensions.json");
        if (!File.Exists(file)) return;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
            if (root?["addons"] is not JsonArray addons) return;
            foreach (var a in addons.OfType<JsonObject>())
            {
                if ((a["type"]?.GetValue<string>() ?? "") != "extension") continue;
                var location = a["location"]?.GetValue<string>() ?? "";
                if (location is "app-builtin" or "app-system-defaults" or "app-system-addons" or "app-system-share" or "app-system-local") continue;
                var id = a["id"]?.GetValue<string>() ?? "";
                if (id.Length == 0) continue;
                var item = new BrowserExtensionItem
                {
                    Browser = b.Name,
                    Profile = user + " › " + Path.GetFileName(profileDir),
                    Id = id,
                    Version = a["version"]?.GetValue<string>() ?? "",
                    Name = a["defaultLocale"]?["name"]?.GetValue<string>() ?? a["locale"]?["name"]?.GetValue<string>() ?? id,
                    Description = a["defaultLocale"]?["description"]?.GetValue<string>() ?? "",
                    Enabled = (a["active"]?.GetValue<bool>() ?? true) && !(a["userDisabled"]?.GetValue<bool>() ?? false),
                    Path = a["path"]?.GetValue<string>() ?? "",
                    Homepage = a["defaultLocale"]?["homepageURL"]?.GetValue<string>() ?? "",
                    BrowserProcess = b.ProcessName,
                    BrowserExe = BrowserExe(b),
                    FromStore = (a["sourceURI"]?.GetValue<string>() ?? "").Contains("addons.mozilla.org") || (a["signedState"]?.GetValue<int>() ?? 0) >= 2,
                    ForcedByPolicy = location == "app-policy" || (a["installTelemetryInfo"]?["source"]?.GetValue<string>() ?? "") == "enterprise-policy"
                };
                if (a["installDate"]?.GetValue<long>() is { } ms && ms > 0) item.InstalledAt = Fmt.DateTime(DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime);
                if (a["userPermissions"] is JsonObject up)
                {
                    if (up["permissions"] is JsonArray perms) item.Permissions.AddRange(perms.Select(p => p?.ToString() ?? "").Where(p => p.Length > 0));
                    if (up["origins"] is JsonArray origins) item.Permissions.AddRange(origins.Select(p => p?.ToString() ?? "").Where(p => p.Length > 0));
                }
                item.RiskyPermissions = item.Permissions.Where(IsRisky).Distinct().ToList();
                items.Add(item);
            }
        }
        catch { }
    }

    private static bool IsRisky(string p) => RiskyPermissions.Contains(p, StringComparer.OrdinalIgnoreCase) || p.EndsWith("://*/*") || p == "*://*/*";

    private static string BrowserExe(Browser b)
    {
        try
        {
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                var path = Reg.GetString(hive, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + b.ExeAppPath, "");
                if (path is { Length: > 0 } && File.Exists(path.Trim('"'))) return path.Trim('"');
            }
        }
        catch { }
        return "";
    }

    private static Dictionary<string, HashSet<string>> ForcedIds()
    {
        var map = new Dictionary<string, HashSet<string>>();
        foreach (var b in Browsers)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            {
                try
                {
                    using var k = Reg.Open(hive, b.PolicyKey + @"\ExtensionInstallForcelist");
                    if (k is null) continue;
                    foreach (var name in k.GetValueNames())
                        if (k.GetValue(name)?.ToString() is { Length: > 0 } v) set.Add(v.Split(';')[0].Trim());
                }
                catch { }
            }
            map[b.Name] = set;
        }
        return map;
    }

    // ------------------------------------------------------------------ actions
    public static bool IsBrowserRunning(BrowserExtensionItem i) => Process.GetProcessesByName(i.BrowserProcess).Length > 0;

    public static Task<ActionResult> CloseBrowserAsync(BrowserExtensionItem i) => Task.Run(async () =>
    {
        try
        {
            var procs = Process.GetProcessesByName(i.BrowserProcess);
            if (procs.Length == 0) return ActionResult.Success(i.Browser + " is not running.");
            foreach (var p in procs) { try { p.CloseMainWindow(); } catch { } }
            await Task.Delay(2500);
            foreach (var p in Process.GetProcessesByName(i.BrowserProcess)) { try { p.Kill(true); } catch { } }
            await Task.Delay(800);
            return Process.GetProcessesByName(i.BrowserProcess).Length == 0 ? ActionResult.Success(i.Browser + " was closed.") : ActionResult.Failure("Some " + i.Browser + " processes could not be closed.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    });

    public static ActionResult Remove(BrowserExtensionItem i)
    {
        if (IsBrowserRunning(i)) return ActionResult.Failure("Close " + i.Browser + " first (use Close browser), then remove the extension.");
        try
        {
            return i.IsFirefox ? RemoveFirefox(i) : RemoveChromium(i);
        }
        catch (UnauthorizedAccessException)
        {
            return ActionResult.Failure("Access denied. Another user's profile can only be changed when running as administrator.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    private static ActionResult RemoveChromium(BrowserExtensionItem i)
    {
        // Path is <profile>\Extensions\<id>\<version> (or an unpacked folder elsewhere).
        var profileDir = ProfileDirFromPath(i);
        if (profileDir is null) return ActionResult.Failure("Could not locate the browser profile for this extension.");
        var removed = new List<string>();
        var extDir = Path.Combine(profileDir, "Extensions", i.Id);
        if (Directory.Exists(extDir)) { Directory.Delete(extDir, true); removed.Add("extension files"); }
        foreach (var sub in new[] { "Local Extension Settings", "Sync Extension Settings", "Extension Scripts", "Extension Rules", "Managed Extension Settings" })
        {
            var d = Path.Combine(profileDir, sub, i.Id);
            if (Directory.Exists(d)) { try { Directory.Delete(d, true); } catch { } }
        }
        foreach (var file in new[] { "Secure Preferences", "Preferences" })
        {
            var path = Path.Combine(profileDir, file);
            if (!File.Exists(path)) continue;
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (node is null) continue;
            var changed = false;
            if (node["extensions"]?["settings"] is JsonObject settings && settings.ContainsKey(i.Id)) { settings.Remove(i.Id); changed = true; }
            if (node["protection"]?["macs"]?["extensions"]?["settings"] is JsonObject macs && macs.ContainsKey(i.Id)) { macs.Remove(i.Id); changed = true; }
            if (node["extensions"]?["pinned_extensions"] is JsonArray pinned)
            {
                for (var k = pinned.Count - 1; k >= 0; k--)
                    if (pinned[k]?.ToString() == i.Id) { pinned.RemoveAt(k); changed = true; }
            }
            if (changed)
            {
                File.Copy(path, path + ".deviceadvisor.bak", true);
                File.WriteAllText(path, node.ToJsonString());
                removed.Add(file);
            }
        }
        if (removed.Count == 0) return ActionResult.Failure("Nothing was found to remove; the extension may already be gone.");
        var note = i.FromStore ? " If the profile syncs with an account, sync can bring it back; Block by policy prevents that." : "";
        return ActionResult.Success($"Removed '{i.Name}' from {i.Browser} ({string.Join(", ", removed)}).{note}");
    }

    private static ActionResult RemoveFirefox(BrowserExtensionItem i)
    {
        var profileDir = ProfileDirFromPath(i);
        if (profileDir is null) return ActionResult.Failure("Could not locate the Firefox profile for this extension.");
        var removed = new List<string>();
        if (i.Path.Length > 0 && File.Exists(i.Path)) { File.Delete(i.Path); removed.Add("add-on file"); }
        else if (i.Path.Length > 0 && Directory.Exists(i.Path)) { Directory.Delete(i.Path, true); removed.Add("add-on folder"); }
        var file = Path.Combine(profileDir, "extensions.json");
        if (File.Exists(file))
        {
            var root = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
            if (root?["addons"] is JsonArray addons)
            {
                var before = addons.Count;
                for (var k = addons.Count - 1; k >= 0; k--)
                    if (addons[k]?["id"]?.GetValue<string>() == i.Id) addons.RemoveAt(k);
                if (addons.Count != before)
                {
                    File.Copy(file, file + ".deviceadvisor.bak", true);
                    File.WriteAllText(file, root.ToJsonString());
                    removed.Add("extensions.json entry");
                }
            }
        }
        // Firefox rebuilds addonStartup.json.lz4 from extensions.json and the files on disk at the next start.
        var startup = Path.Combine(profileDir, "addonStartup.json.lz4");
        if (File.Exists(startup)) { try { File.Delete(startup); } catch { } }
        if (removed.Count == 0) return ActionResult.Failure("Nothing was found to remove; the add-on may already be gone.");
        return ActionResult.Success($"Removed '{i.Name}' from Firefox ({string.Join(", ", removed)}).");
    }

    private static string? ProfileDirFromPath(BrowserExtensionItem i)
    {
        if (i.IsFirefox)
        {
            // <profile>\extensions\<id>.xpi
            var dir = Path.GetDirectoryName(i.Path);
            var parent = dir is null ? null : Path.GetDirectoryName(dir);
            if (parent is not null && File.Exists(Path.Combine(parent, "extensions.json"))) return parent;
            return null;
        }
        // <profile>\Extensions\<id>\<version>
        var d = i.Path;
        for (var n = 0; n < 4 && d is not null; n++)
        {
            if (File.Exists(Path.Combine(d, "Preferences")) || File.Exists(Path.Combine(d, "Secure Preferences"))) return d;
            d = Path.GetDirectoryName(d);
        }
        // Unpacked extension: find the profile that lists it.
        var userProfile = i.Profile.Split(" › ")[0];
        var usersRoot = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var b = Browsers.FirstOrDefault(x => x.Name == i.Browser);
        if (usersRoot is null || b is null) return null;
        var root = Path.Combine(usersRoot, userProfile, b.RelativeUserData);
        var profileName = i.Profile.Split(" › ").Last();
        var candidate = b.ProfileIsRoot ? root : Path.Combine(root, profileName);
        return Directory.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// Adds the extension id to the browser's ExtensionInstallBlocklist policy (HKLM) so the browser disables and removes it.
    /// Policy keys, including the HKCU ones, are write-protected for standard users, so this needs administrator rights.
    /// </summary>
    public static ActionResult Block(BrowserExtensionItem i, bool block)
    {
        var b = Browsers.FirstOrDefault(x => x.Name == i.Browser);
        if (b is null) return ActionResult.Failure("Unknown browser.");
        if (!Elevation.IsElevated()) return ActionResult.Failure("Access denied. Browser policies can only be written as administrator (Windows protects the Policies keys); use Restart as administrator in the top bar.");
        if (b.IsFirefox) return BlockFirefox(i, b, block);
        const RegistryHive hive = RegistryHive.LocalMachine;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.CreateSubKey(b.PolicyKey + @"\ExtensionInstallBlocklist", true);
            if (key is null) return ActionResult.Failure("Could not open the policy key.");
            var existing = key.GetValueNames().Where(n => key.GetValue(n)?.ToString() == i.Id).ToList();
            if (block)
            {
                if (existing.Count > 0) return ActionResult.Success(i.Name + " is already blocked by policy.");
                var next = Enumerable.Range(1, 500).First(n => key.GetValue(n.ToString()) is null);
                key.SetValue(next.ToString(), i.Id, RegistryValueKind.String);
                return ActionResult.Success($"Blocked '{i.Name}' by policy for all users. {i.Browser} disables and removes it at its next start and refuses to reinstall it.");
            }
            foreach (var n in existing) key.DeleteValue(n, false);
            return existing.Count > 0 ? ActionResult.Success($"Removed the policy block for '{i.Name}'.") : ActionResult.Success("No policy block was present.");
        }
        catch (UnauthorizedAccessException)
        {
            return ActionResult.Failure("Access denied writing the policy key.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    private static ActionResult BlockFirefox(BrowserExtensionItem i, Browser b, bool block)
    {
        // Firefox policy: SOFTWARE\Policies\Mozilla\Firefox\ExtensionSettings (JSON string) — {"<id>": {"installation_mode": "blocked"}}
        const RegistryHive hive = RegistryHive.LocalMachine;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.CreateSubKey(b.PolicyKey, true);
            if (key is null) return ActionResult.Failure("Could not open the policy key.");
            var json = key.GetValue("ExtensionSettings")?.ToString();
            var obj = (string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject) ?? new JsonObject();
            if (block)
            {
                obj[i.Id] = new JsonObject { ["installation_mode"] = "blocked" };
                key.SetValue("ExtensionSettings", obj.ToJsonString(), RegistryValueKind.String);
                return ActionResult.Success($"Blocked '{i.Name}' by policy. Firefox disables it at its next start and refuses to reinstall it.");
            }
            var had = obj.Remove(i.Id);
            if (obj.Count == 0) key.DeleteValue("ExtensionSettings", false); else key.SetValue("ExtensionSettings", obj.ToJsonString(), RegistryValueKind.String);
            return had ? ActionResult.Success($"Removed the policy block for '{i.Name}'.") : ActionResult.Success("No policy block was present.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static bool IsBlocked(BrowserExtensionItem i)
    {
        var b = Browsers.FirstOrDefault(x => x.Name == i.Browser);
        if (b is null) return false;
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            try
            {
                if (b.IsFirefox)
                {
                    var json = Reg.GetString(hive, b.PolicyKey, "ExtensionSettings");
                    if (!string.IsNullOrWhiteSpace(json) && JsonNode.Parse(json) is JsonObject o && o[i.Id]?["installation_mode"]?.GetValue<string>() == "blocked") return true;
                    continue;
                }
                using var k = Reg.Open(hive, b.PolicyKey + @"\ExtensionInstallBlocklist");
                if (k is null) continue;
                foreach (var n in k.GetValueNames())
                {
                    var v = k.GetValue(n)?.ToString() ?? "";
                    if (v == i.Id || v == "*") return true;
                }
            }
            catch { }
        }
        return false;
    }

    /// <summary>Opens the browser's own extension manager on this extension.</summary>
    public static ActionResult OpenInBrowser(BrowserExtensionItem i)
    {
        if (i.BrowserExe.Length == 0) return ActionResult.Failure(i.Browser + " executable was not found.");
        var url = i.IsFirefox ? "about:addons" : i.Browser.StartsWith("Microsoft Edge") ? "edge://extensions/?id=" + i.Id : "chrome://extensions/?id=" + i.Id;
        return ManagementService.Open(i.BrowserExe, url);
    }
}
