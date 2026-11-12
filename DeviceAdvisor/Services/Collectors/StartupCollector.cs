using System.IO;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Collectors;

/// <summary>
/// Enumerates startup entries directly from the registry Run keys and the startup folders, so the
/// Location strings are canonical and the enable/disable state (Task Manager's StartupApproved) maps exactly.
/// </summary>
internal static class StartupCollector
{
    public const string HklmRun = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    public const string HklmRun32 = @"HKLM\SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Run";
    public const string HklmRunOnce = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce";
    public const string HkcuRun = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    public const string HkcuRunOnce = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce";
    public const string UserFolder = "Startup";
    public const string CommonFolder = "Common Startup";

    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("startup", "Startup", "", "Programs that run at sign-in, from the registry and startup folders");

        var items = new List<StartupItem>();
        var approved = ReadStartupApproval();

        ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", HklmRun, "Public", items);
        if (Environment.Is64BitOperatingSystem)
            ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", HklmRun32, "Public", items);
        ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", HklmRunOnce, "Public", items);
        ReadRunKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", HkcuRun, Environment.UserName, items);
        ReadRunKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", HkcuRunOnce, Environment.UserName, items);
        ReadFolder(Environment.GetFolderPath(Environment.SpecialFolder.Startup), UserFolder, Environment.UserName, items);
        ReadFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), CommonFolder, "Public", items);

        foreach (var item in items)
            item.Enabled = !(approved.TryGetValue(ApprovalKey(item.Location, item.Name), out var disabled) && disabled);

        var enabledCount = items.Count(i => i.Enabled);
        var t = new InfoTable("Program", "Command", "Location", "User", "Enabled") { ColumnWeights = new[] { 1.5, 3.2, 1.3, 1.0, 0.6 } };
        foreach (var item in items.OrderBy(i => i.Location).ThenBy(i => i.Name))
            t.Add(item, item.Enabled ? RowStatus.None : RowStatus.Info, item.Name, item.Command, FriendlyLocation(item.Location), item.User, item.Enabled ? "Yes" : "No");

        var card = s.AddCard("Startup programs", $"{items.Count} item(s), {enabledCount} enabled");
        if (items.Count == 0) card.Add("Status", "No startup programs registered", RowStatus.Info);
        else card.Table = t;
        card.Note = "Double-click an item to enable, disable or remove it. Machine-wide items need administrator rights.";

        s.Summary = $"{items.Count} startup item(s) · {enabledCount} enabled";
        return s;
    }

    private static void ReadRunKey(RegistryHive hive, RegistryView view, string path, string location, string user, List<StartupItem> items)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(path);
            if (key is null) return;
            foreach (var name in key.GetValueNames())
            {
                if (name.Length == 0) continue;
                var command = key.GetValue(name)?.ToString() ?? "";
                if (command.Length == 0) continue;
                items.Add(new StartupItem { Name = name, Command = command, Location = location, User = user });
            }
        }
        catch
        {
        }
    }

    private static void ReadFolder(string folder, string location, string user, List<StartupItem> items)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var name = Path.GetFileName(file);
                if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                items.Add(new StartupItem { Name = name, Command = file, Location = location, User = user });
            }
        }
        catch
        {
        }
    }

    /// <summary>Key into the StartupApproved map: hive|subkey|value name.</summary>
    internal static string ApprovalKey(string location, string name) => location switch
    {
        HklmRun => "HKLM|Run|" + name,
        HklmRun32 => "HKLM|Run32|" + name,
        HkcuRun => "HKCU|Run|" + name,
        CommonFolder => "HKLM|StartupFolder|" + name,
        UserFolder => "HKCU|StartupFolder|" + name,
        _ => location + "|" + name
    };

    internal static string FriendlyLocation(string loc) => loc switch
    {
        HklmRun => "Registry (all users)",
        HklmRun32 => "Registry (all users, 32-bit)",
        HklmRunOnce => "Registry RunOnce (all users)",
        HkcuRun => "Registry (current user)",
        HkcuRunOnce => "Registry RunOnce (current user)",
        CommonFolder => "Startup folder (all users)",
        UserFolder => "Startup folder (current user)",
        _ => loc
    };

    /// <summary>Task Manager stores per-item enable state in StartupApproved. First byte 2/6 = enabled, 3 = disabled.</summary>
    private static Dictionary<string, bool> ReadStartupApproval()
    {
        var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var paths = new (RegistryHive hive, string sub, string prefix)[]
        {
            (RegistryHive.CurrentUser, "Run", "HKCU|Run|"),
            (RegistryHive.CurrentUser, "Run32", "HKCU|Run32|"),
            (RegistryHive.CurrentUser, "StartupFolder", "HKCU|StartupFolder|"),
            (RegistryHive.LocalMachine, "Run", "HKLM|Run|"),
            (RegistryHive.LocalMachine, "Run32", "HKLM|Run32|"),
            (RegistryHive.LocalMachine, "StartupFolder", "HKLM|StartupFolder|")
        };
        foreach (var (hive, sub, prefix) in paths)
        {
            try
            {
                using var k = Reg.Open(hive, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\" + sub);
                if (k is null) continue;
                foreach (var name in k.GetValueNames())
                {
                    if (k.GetValue(name) is byte[] bytes && bytes.Length > 0)
                        map[prefix + name] = (bytes[0] & 1) == 1;
                }
            }
            catch
            {
            }
        }
        return map;
    }
}
