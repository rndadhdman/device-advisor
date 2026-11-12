using System.IO;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>Ping / traceroute / DNS helpers and Wi-Fi profile management through netsh.</summary>
public static class NetworkTools
{
    public static async Task<ActionResult> PingAsync(string host, IProgress<string> progress, CancellationToken ct)
    {
        var (exit, output, elapsed) = await ScannerService.RunWithHeartbeatAsync("ping.exe", $"-n 4 -w 2000 {Quote(host)}", null, "Ping " + host, progress, ct);
        if (exit == int.MinValue) return ActionResult.Failure("Cancelled.");
        var summary = Regex.Match(output, @"Average = (\d+ms)").Groups[1].Value;
        var loss = Regex.Match(output, @"\((\d+)% loss\)").Groups[1].Value;
        var ok = exit == 0 && loss != "100";
        return new ActionResult(ok, (ok ? $"{host} replied" + (summary.Length > 0 ? ", average " + summary : "") + (loss.Length > 0 ? $", {loss}% loss" : "") : $"{host} did not reply") + "\n" + Tail(output, 8));
    }

    public static async Task<ActionResult> TracerouteAsync(string host, IProgress<string> progress, CancellationToken ct)
    {
        var (exit, output, _) = await ScannerService.RunWithHeartbeatAsync("tracert.exe", $"-d -h 20 -w 1500 {Quote(host)}", null, "Traceroute " + host, progress, ct);
        if (exit == int.MinValue) return ActionResult.Failure("Cancelled.");
        var hops = Regex.Matches(output, @"^\s*\d+\s", RegexOptions.Multiline).Count;
        return new ActionResult(exit == 0, $"Traceroute to {host}: {hops} hop(s)\n" + Tail(output, 25));
    }

    public static async Task<ActionResult> DnsLookupAsync(string host, IProgress<string> progress, CancellationToken ct)
    {
        var (exit, output, _) = await ScannerService.RunWithHeartbeatAsync("nslookup.exe", Quote(host), null, "DNS lookup " + host, progress, ct);
        if (exit == int.MinValue) return ActionResult.Failure("Cancelled.");
        var addresses = Regex.Matches(output, @"Address(?:es)?:\s+([0-9a-fA-F.:]+)").Select(m => m.Groups[1].Value).Skip(1).ToList();
        return new ActionResult(addresses.Count > 0, (addresses.Count > 0 ? $"{host} resolves to {string.Join(", ", addresses)}" : $"{host} could not be resolved") + "\n" + Tail(output, 10));
    }

    private static string Quote(string s) => "\"" + s.Replace("\"", "").Trim() + "\"";

    private static string Tail(string output, int lines)
    {
        var all = output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();
        return string.Join("\n", all.Skip(Math.Max(0, all.Count - lines)));
    }

    // ------------------------------------------------------------------ Wi-Fi profiles
    public static List<WifiProfileItem> WifiProfiles()
    {
        var list = new List<WifiProfileItem>();
        try
        {
            var r = RunSync("netsh.exe", "wlan show profiles");
            var iface = "";
            foreach (var raw in r.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                var im = Regex.Match(line, @"Profiles on interface (.+):");
                if (im.Success) { iface = im.Groups[1].Value.Trim(); continue; }
                var m = Regex.Match(line, @"^\s*(All User Profile|Current User Profile)\s*:\s*(.+)$");
                if (!m.Success) continue;
                list.Add(new WifiProfileItem { Name = m.Groups[2].Value.Trim(), AllUsers = m.Groups[1].Value.StartsWith("All"), Interface = iface });
            }
            foreach (var p in list)
            {
                var d = RunSync("netsh.exe", $"wlan show profile name=\"{p.Name}\"");
                p.Authentication = Regex.Match(d, @"Authentication\s*:\s*(.+)").Groups[1].Value.Trim();
                p.Cipher = Regex.Match(d, @"Cipher\s*:\s*(.+)").Groups[1].Value.Trim();
                p.ConnectionMode = Regex.Match(d, @"Connection mode\s*:\s*(.+)").Groups[1].Value.Trim();
            }
        }
        catch
        {
        }
        return list;
    }

    public static ActionResult WifiPassword(string profile)
    {
        var d = RunSync("netsh.exe", $"wlan show profile name=\"{profile}\" key=clear");
        var key = Regex.Match(d, @"Key Content\s*:\s*(.+)").Groups[1].Value.Trim();
        if (key.Length > 0) return ActionResult.Success($"Password for '{profile}': {key}");
        if (d.Contains("not found", StringComparison.OrdinalIgnoreCase)) return ActionResult.Failure("The profile was not found.");
        return ActionResult.Failure("The key is not readable (open networks have no key; all-user profiles need administrator rights).");
    }

    public static ActionResult WifiForget(string profile)
    {
        var d = RunSync("netsh.exe", $"wlan delete profile name=\"{profile}\"");
        return d.Contains("deleted", StringComparison.OrdinalIgnoreCase) ? ActionResult.Success($"Profile '{profile}' was removed.") : ActionResult.Failure(d.Trim());
    }

    public static ActionResult WifiExport(string profile, string folder)
    {
        Directory.CreateDirectory(folder);
        var d = RunSync("netsh.exe", $"wlan export profile name=\"{profile}\" folder=\"{folder}\" key=clear");
        return d.Contains("successfully", StringComparison.OrdinalIgnoreCase) ? ActionResult.Success($"Profile exported to {folder}.") : ActionResult.Failure(d.Trim());
    }

    private static string RunSync(string file, string args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(30000);
            return output;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
