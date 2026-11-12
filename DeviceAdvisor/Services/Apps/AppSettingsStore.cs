using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// Per-app settings in one file, <c>%LocalAppData%\DeviceAdvisor\apps.json</c>, as one JSON object per app key.
/// A malformed or missing file is treated as empty rather than as an error, so an app always opens.
/// </summary>
public static class AppSettingsStore
{
    private static readonly object Gate = new();
    private static JsonObject? _cache;
    private static string? _lastSaveError;

    // Copied from Default so it carries a TypeInfoResolver: a bare new JsonSerializerOptions() throws when a value
    // node needs the resolver to serialise itself.
    private static readonly JsonSerializerOptions SaveOptions = new(JsonSerializerOptions.Default) { WriteIndented = true };

    /// <summary>Why the last <see cref="Save"/> failed, or null when it worked (the self-test and the Diagnostics blade read it).</summary>
    public static string? LastSaveError => _lastSaveError;

    private static JsonObject Root()
    {
        if (_cache is not null) return _cache;
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var text = File.ReadAllText(AppPaths.SettingsFile);
                _cache = JsonNode.Parse(text) as JsonObject ?? new JsonObject();
            }
            else _cache = new JsonObject();
        }
        catch
        {
            _cache = new JsonObject();
        }
        return _cache;
    }

    /// <summary>The settings object for one app key, created on first use.</summary>
    public static JsonObject For(string app)
    {
        lock (Gate)
        {
            var root = Root();
            if (root[app] is JsonObject existing) return existing;
            var o = new JsonObject();
            root[app] = o;
            return o;
        }
    }

    public static void Save()
    {
        lock (Gate)
        {
            try
            {
                AppPaths.EnsureRoot();
                File.WriteAllText(AppPaths.SettingsFile, Root().ToJsonString(SaveOptions));
                Log.Debug("settings", "Settings saved");
                _lastSaveError = null;
            }
            catch (Exception ex)
            {
                // Once with the exception; the same failure again (every tick saves) only with verbose logging.
                if (ex.Message == _lastSaveError)
                {
                    Log.Debug("settings", "Settings could not be saved (again): " + ex.Message);
                }
                else
                {
                    _lastSaveError = ex.Message;
                    Log.Warn("settings", "Settings could not be saved to " + AppPaths.SettingsFile + ": " + ex.Message, ex);
                }
            }
        }
    }

    /// <summary>Forgets the cached copy so the next read comes from disk (used by the CLI and the self-test).</summary>
    public static void Reload()
    {
        lock (Gate)
        {
            _cache = null;
        }
    }

    // ---- typed helpers ------------------------------------------------------
    public static bool GetBool(string app, string key, bool fallback)
    {
        try
        {
            return For(app)[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    public static string GetString(string app, string key, string fallback)
    {
        try
        {
            return For(app)[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    public static List<string> GetList(string app, string key)
    {
        var list = new List<string>();
        try
        {
            if (For(app)[key] is JsonArray arr)
                foreach (var n in arr)
                    if (n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0) list.Add(s);
        }
        catch
        {
        }
        return list;
    }

    public static void Set(string app, string key, bool value) => For(app)[key] = value;

    public static void Set(string app, string key, string value) => For(app)[key] = value;

    /// <summary>Drops one app's settings object (the self-test removes the one it wrote).</summary>
    public static void Remove(string app)
    {
        lock (Gate)
        {
            Root().Remove(app);
        }
    }

    public static void SetList(string app, string key, IEnumerable<string> values)
    {
        var arr = new JsonArray();
        // JsonValue.Create, not the generic Add<T>: a generic value needs a resolver from whatever options it is
        // later written with, which made every Save fail for the rest of the session.
        foreach (var v in values) arr.Add(JsonValue.Create(v));
        For(app)[key] = arr;
    }
}
