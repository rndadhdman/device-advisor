using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>Windows Package Manager (winget) integration: list available upgrades and apply them.</summary>
public static class WingetService
{
    public static string? Executable
    {
        get
        {
            var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
            if (File.Exists(local)) return local;
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), "winget.exe");
                    if (dir.Trim().Length > 0 && File.Exists(candidate)) return candidate;
                }
                catch { }
            }
            return null;
        }
    }

    public static bool IsAvailable => Executable is not null;

    public static async Task<(List<WingetItem> items, string? error)> UpgradesAsync(IProgress<string> progress, CancellationToken ct)
    {
        var exe = Executable;
        if (exe is null) return (new List<WingetItem>(), "winget is not installed. Install 'App Installer' from the Microsoft Store.");
        var (exit, output, _) = await ScannerService.RunWithHeartbeatAsync(exe, "upgrade --include-unknown --accept-source-agreements --disable-interactivity", null, "winget upgrade", progress, ct);
        if (exit == int.MinValue) return (new List<WingetItem>(), "Cancelled.");
        var items = Parse(output);
        if (items.Count == 0 && exit != 0 && !output.Contains("No installed package found", StringComparison.OrdinalIgnoreCase) && !output.Contains("No applicable", StringComparison.OrdinalIgnoreCase))
            return (items, "winget returned exit code " + exit + ". " + Tail(output, 3));
        return (items, null);
    }

    /// <summary>Parses winget's fixed-width table using the header's column offsets.</summary>
    public static List<WingetItem> Parse(string output)
    {
        var list = new List<WingetItem>();
        var lines = output.Replace("\r", "").Split('\n').Select(StripProgress).ToList();
        var header = lines.FindIndex(l => l.StartsWith("Name") && l.Contains(" Id") && l.Contains("Version"));
        if (header < 0) return list;
        var h = lines[header];
        int idCol = h.IndexOf(" Id", StringComparison.Ordinal) + 1;
        int verCol = h.IndexOf("Version", idCol, StringComparison.Ordinal);
        int availCol = h.IndexOf("Available", verCol, StringComparison.Ordinal);
        int srcCol = h.IndexOf("Source", Math.Max(verCol, availCol), StringComparison.Ordinal);
        if (idCol <= 0 || verCol <= 0) return list;

        for (var i = header + 2; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Trim().Length == 0) break;
            if (line.StartsWith("-")) continue;
            if (Regex.IsMatch(line, @"^\d+ upgrades? available", RegexOptions.IgnoreCase)) break;
            if (line.Length < verCol) continue;
            string Slice(int start, int end) => start >= line.Length ? "" : (end > 0 && end <= line.Length ? line.Substring(start, end - start) : line.Substring(start)).Trim();
            var item = new WingetItem
            {
                Name = Slice(0, idCol),
                Id = Slice(idCol, verCol),
                Installed = Slice(verCol, availCol > 0 ? availCol : srcCol),
                Available = availCol > 0 ? Slice(availCol, srcCol) : "",
                Source = srcCol > 0 ? Slice(srcCol, 0) : ""
            };
            if (item.Id.Length == 0 || item.Available.Length == 0 || item.Available == "Unknown") continue;
            list.Add(item);
        }
        return list.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string StripProgress(string line)
    {
        // winget prints spinner frames and backspaces on the same line; keep the last visible segment.
        var cleaned = Regex.Replace(line, @"[\\\-|/]\s*\x08+", "");
        cleaned = cleaned.Replace("\x08", "");
        var idx = cleaned.LastIndexOf('\r');
        return idx >= 0 ? cleaned.Substring(idx + 1) : cleaned;
    }

    public static async Task<ActionResult> UpgradeAsync(WingetItem item, IProgress<string> progress, CancellationToken ct)
    {
        var exe = Executable;
        if (exe is null) return ActionResult.Failure("winget is not installed.");
        var args = $"upgrade --id \"{item.Id}\" --exact --silent --accept-package-agreements --accept-source-agreements --disable-interactivity --include-unknown";
        var (exit, output, elapsed) = await ScannerService.RunWithHeartbeatAsync(exe, args, null, "winget upgrade " + item.Name, progress, ct);
        if (exit == int.MinValue) return ActionResult.Failure("Cancelled.");
        return Interpret(exit, output, elapsed, item.Name);
    }

    public static async Task<ActionResult> UpgradeAllAsync(IProgress<string> progress, CancellationToken ct)
    {
        var exe = Executable;
        if (exe is null) return ActionResult.Failure("winget is not installed.");
        var (exit, output, elapsed) = await ScannerService.RunWithHeartbeatAsync(exe, "upgrade --all --silent --accept-package-agreements --accept-source-agreements --disable-interactivity --include-unknown", null, "winget upgrade --all", progress, ct);
        if (exit == int.MinValue) return ActionResult.Failure("Cancelled.");
        return Interpret(exit, output, elapsed, "all packages");
    }

    private static ActionResult Interpret(int exit, string output, TimeSpan elapsed, string what)
    {
        var tail = Tail(output, 6);
        return exit switch
        {
            0 => ActionResult.Success($"Upgraded {what} in {Fmt.Duration(elapsed)}.\n{tail}"),
            unchecked((int)0x8A150011) => ActionResult.Failure("The installer needs a restart to finish.\n" + tail),
            unchecked((int)0x8A150010) => ActionResult.Failure("Installation requires administrator rights. Use Restart as administrator.\n" + tail),
            unchecked((int)0x8A15010B) => ActionResult.Failure("The package is already up to date."),
            unchecked((int)0x8A150014) => ActionResult.Failure("No applicable upgrade was found for this package."),
            _ => ActionResult.Failure($"winget exited with 0x{(uint)exit:X8}.\n{tail}")
        };
    }

    private static string Tail(string output, int lines)
    {
        var all = output.Replace("\r", "\n").Split('\n').Select(l => l.Replace("\x08", "").Trim()).Where(l => l.Length > 0 && !Regex.IsMatch(l, @"^[\\\-|/]$")).ToList();
        return string.Join("\n", all.Skip(Math.Max(0, all.Count - lines)));
    }
}
