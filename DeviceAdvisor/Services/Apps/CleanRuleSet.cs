using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// The embedded Disk Cleaner rule data (<c>Rules/diskcleaner.json</c>) and everything needed to turn a rule's
/// known-folder-relative locations into concrete paths on this device.
/// </summary>
public static class CleanRuleSet
{
    private sealed class LocationDto
    {
        [JsonPropertyName("base")] public string Base { get; set; } = "";
        [JsonPropertyName("path")] public string Path { get; set; } = "";
        [JsonPropertyName("pattern")] public string Pattern { get; set; } = "*";
        [JsonPropertyName("recursive")] public bool Recursive { get; set; } = true;
        [JsonPropertyName("tables")] public string[] Tables { get; set; } = Array.Empty<string>();
        [JsonPropertyName("where")] public Dictionary<string, string> Where { get; set; } = new();
        [JsonPropertyName("handler")] public string Handler { get; set; } = "";
        [JsonPropertyName("hive")] public string Hive { get; set; } = "";
        [JsonPropertyName("regMode")] public string RegMode { get; set; } = "values";
        [JsonPropertyName("file")] public string File { get; set; } = "";
        [JsonPropertyName("args")] public string Args { get; set; } = "";
    }

    private sealed class RuleDto
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("group")] public string Group { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("description")] public string Description { get; set; } = "";
        [JsonPropertyName("safety")] public string Safety { get; set; } = "Optional";
        [JsonPropertyName("method")] public string Method { get; set; } = "DeleteFiles";
        [JsonPropertyName("needsAdmin")] public bool NeedsAdmin { get; set; }
        [JsonPropertyName("tab")] public string Tab { get; set; } = "common";
        [JsonPropertyName("caution")] public string Caution { get; set; } = "";
        [JsonPropertyName("locations")] public List<LocationDto> Locations { get; set; } = new();
    }

    private sealed class SweepDto
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("description")] public string Description { get; set; } = "";
        [JsonPropertyName("mask")] public string Mask { get; set; } = "";
        [JsonPropertyName("zeroLengthOnly")] public bool ZeroLengthOnly { get; set; }
        [JsonPropertyName("safety")] public string Safety { get; set; } = "Optional";
    }

    private sealed class FileDto
    {
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("rules")] public List<RuleDto> Rules { get; set; } = new();
        [JsonPropertyName("sweep")] public List<SweepDto> Sweep { get; set; } = new();
    }

    private static FileDto? _data;
    private static string? _loadError;

    private static FileDto Data()
    {
        if (_data is not null) return _data;
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("diskcleaner.json", StringComparison.OrdinalIgnoreCase));
            if (name is null) throw new FileNotFoundException("The rule set is not embedded in this build.");
            using var stream = asm.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            _data = JsonSerializer.Deserialize<FileDto>(reader.ReadToEnd(), new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip })
                    ?? new FileDto();
        }
        catch (Exception ex)
        {
            _loadError = ex.Message;
            _data = new FileDto();
        }
        return _data;
    }

    public static string? LoadError
    {
        get
        {
            Data();
            return _loadError;
        }
    }

    /// <summary>A fresh copy of every rule. The caller owns the scan results written into it.</summary>
    public static List<CleanRule> Rules() =>
        Data().Rules.Select(r => new CleanRule
        {
            Id = r.Id,
            Group = r.Group,
            Name = r.Name,
            Description = r.Description,
            Safety = Enum.TryParse<CleanSafety>(r.Safety, true, out var s) ? s : CleanSafety.Optional,
            Method = Enum.TryParse<CleanMethod>(r.Method, true, out var m) ? m : CleanMethod.DeleteFiles,
            NeedsAdmin = r.NeedsAdmin,
            Tab = r.Tab,
            Caution = r.Caution,
            Locations = r.Locations.Select(l => new CleanLocation
            {
                Base = l.Base,
                Path = l.Path,
                Pattern = l.Pattern,
                Recursive = l.Recursive,
                Tables = l.Tables,
                Where = l.Where,
                Handler = l.Handler,
                Hive = l.Hive,
                RegMode = l.RegMode,
                File = l.File,
                Args = l.Args
            }).ToList()
        }).ToList();

    /// <summary>The built-in file-type rules of the advanced cleaner.</summary>
    public static List<SweepRule> SweepRules() =>
        Data().Sweep.Select(s => new SweepRule
        {
            Id = s.Id,
            Name = s.Name,
            Description = s.Description,
            Mask = s.Mask,
            ZeroLengthOnly = s.ZeroLengthOnly,
            Safety = Enum.TryParse<CleanSafety>(s.Safety, true, out var v) ? v : CleanSafety.Optional
        }).ToList();

    /// <summary>The order groups appear in on the Common cleaner tab.</summary>
    public static readonly string[] GroupOrder = { "Windows", "Traces", "Browsers", "Applications", "Slimming" };

    // ------------------------------------------------------------------ path resolution
    /// <summary>Turns a known-folder token into a path, or null when the device has no such folder.</summary>
    public static string? ResolveBase(string token)
    {
        try
        {
            return token switch
            {
                "" => null,
                "Temp" => Path.GetTempPath().TrimEnd('\\'),
                "LocalAppData" => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RoamingAppData" => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "UserProfile" => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Windows" => Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "SystemDrive" => (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\",
                "ProgramData" => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "ProgramFiles" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "ProgramFilesX86" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Public" => Environment.GetEnvironmentVariable("PUBLIC") ?? @"C:\Users\Public",
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Expands a location's path under its base folder. Any segment may be <c>*</c>, which matches every folder at
    /// that level — that is how one rule covers every browser profile without hard-coding "Default", "Profile 1"…
    /// </summary>
    public static List<string> Expand(CleanLocation location)
    {
        var results = new List<string>();
        var root = ResolveBase(location.Base);
        if (root is null) return results;
        var segments = location.Path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var current = new List<string> { root };
        foreach (var segment in segments)
        {
            var next = new List<string>();
            foreach (var dir in current)
            {
                if (segment.Contains('*'))
                {
                    try
                    {
                        foreach (var match in Directory.EnumerateDirectories(dir, segment)) next.Add(match);
                    }
                    catch
                    {
                    }
                }
                else
                {
                    var candidate = Path.Combine(dir, segment);
                    if (Directory.Exists(candidate) || File.Exists(candidate)) next.Add(candidate);
                }
            }
            current = next;
            if (current.Count == 0) break;
        }
        results.AddRange(current);
        return results;
    }

    // ------------------------------------------------------------------ guard rails
    private static readonly string[] NeverTouch = BuildNeverTouch();

    private static string[] BuildNeverTouch()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var list = new List<string>
        {
            Path.Combine(windows, "WinSxS"),
            Path.Combine(windows, "System32"),
            Path.Combine(windows, "SysWOW64"),
            Path.Combine(windows, "servicing"),
            Path.Combine(windows, "assembly"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };
        return list.Where(p => p.Length > 0).Select(p => p.TrimEnd('\\')).ToArray();
    }

    /// <summary>
    /// Folders that are off limits on every drive, not just the system one: a Recycle Bin is undo itself, and
    /// System Volume Information holds the shadow copies and restore points the safety rail depends on.
    /// </summary>
    private static readonly string[] NeverTouchAnyDrive = { "$Recycle.Bin", "$RECYCLE.BIN", "RECYCLER", "System Volume Information" };

    /// <summary>
    /// The hard stop that sits under every delete. WinSxS, System32, the servicing store and Program Files are
    /// never hand-deleted — that is what the Windows cleanup handlers and DISM are for — and neither is any
    /// drive's Recycle Bin or System Volume Information.
    /// </summary>
    public static string? Forbidden(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path).TrimEnd('\\');
        }
        catch
        {
            return "The path could not be resolved.";
        }
        if (full.Length <= 3) return "A drive root is never cleaned.";
        foreach (var bad in NeverTouch)
        {
            if (full.Equals(bad, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(bad + "\\", StringComparison.OrdinalIgnoreCase))
                return "Device Advisor never deletes anything under " + bad + ".";
        }
        foreach (var folder in NeverTouchAnyDrive)
        {
            if (full.Contains("\\" + folder + "\\", StringComparison.OrdinalIgnoreCase) ||
                full.EndsWith("\\" + folder, StringComparison.OrdinalIgnoreCase))
                return "Device Advisor never deletes anything under a drive's " + folder + " folder.";
        }
        return null;
    }
}
