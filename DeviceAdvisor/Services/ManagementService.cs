using System.Diagnostics;
using System.DirectoryServices.AccountManagement;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services;

public sealed record ActionResult(bool Ok, string Message)
{
    public static ActionResult Success(string message) => new(true, message);
    public static ActionResult Failure(string message) => new(false, message);
    public static ActionResult FromException(Exception ex) => new(false, Friendly(ex));

    private static string Friendly(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Access denied. Run Device Advisor as an administrator.",
        PrincipalOperationException pe when pe.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) => "Access denied. Run Device Advisor as an administrator.",
        System.ComponentModel.Win32Exception w when w.NativeErrorCode == 5 => "Access denied. Run Device Advisor as an administrator.",
        InvalidOperationException io when io.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 5 } => "Access denied. Run Device Advisor as an administrator.",
        _ => ex.Message
    };
}

/// <summary>Executes the management actions offered by the blade. Every method is exception-safe and returns a result message.</summary>
public static class ManagementService
{
    // ------------------------------------------------------------------ processes
    /// <summary>
    /// Runs a process and collects its output. Every await in this class uses ConfigureAwait(false): callers block on
    /// this result (the restore-point fallback), and a continuation posted back to a blocked UI thread never runs.
    /// </summary>
    public static async Task<ActionResult> RunAsync(string file, string arguments, int timeoutSeconds = 900, params int[] okExitCodes)
    {
        try
        {
            var psi = new ProcessStartInfo(file, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using var p = Process.Start(psi);
            if (p is null) return ActionResult.Failure("The process could not be started.");
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return ActionResult.Failure("The operation is still running in the background (timed out waiting for it to finish).");
            }
            var output = (await stdout.ConfigureAwait(false) + "\n" + await stderr.ConfigureAwait(false)).Trim();
            var ok = p.ExitCode == 0 || okExitCodes.Contains(p.ExitCode);
            var text = output.Length > 0 ? Fmt.Truncate(output, 600) : "";
            if (p.ExitCode == 3010) text = "Completed. A restart is required to finish. " + text;
            else if (p.ExitCode == 1602 || p.ExitCode == 1223) return ActionResult.Failure("Cancelled by the user.");
            else if (p.ExitCode == 5) return ActionResult.Failure("Access denied. Run Device Advisor as an administrator.");
            else if (!ok) text = $"Exit code {p.ExitCode}. {text}".Trim();
            return new ActionResult(ok, text.Length > 0 ? text : "Completed.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult Open(string target, string? arguments = null)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target, arguments ?? "") { UseShellExecute = true });
            return ActionResult.Success("Opened.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult OpenFolder(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
                return ActionResult.Success("Opened.");
            }
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
                return ActionResult.Success("Opened.");
            }
            return ActionResult.Failure("The folder does not exist: " + path);
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>Extracts the executable path from a command line such as "C:\x\a.exe" /flag or C:\x\a.exe /flag.</summary>
    public static string? ExecutableFromCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        command = Environment.ExpandEnvironmentVariables(command.Trim());
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            return end > 1 ? command.Substring(1, end - 1) : null;
        }
        var m = Regex.Match(command, @"^(.+?\.(exe|cmd|bat|com|lnk|msi|vbs|ps1))(\s|$)", RegexOptions.IgnoreCase);
        if (m.Success) return m.Groups[1].Value;
        var space = command.IndexOf(' ');
        return space > 0 ? command.Substring(0, space) : command;
    }

    // ------------------------------------------------------------------ software
    /// <summary>Resolves the exact process and arguments an uninstall would run, or null with a reason.</summary>
    public static (string file, string args)? BuildUninstallCommand(SoftwareItem s, bool quiet, out string? reason)
    {
        reason = null;
        if (s.IsStoreApp)
            return ("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Remove-AppxPackage -Package '" + s.PackageFullName + "'\"");

        if (s.IsMsi && s.ProductCode.Length > 0)
            return ("msiexec.exe", "/x " + s.ProductCode + (quiet ? " /passive /norestart" : ""));

        var command = quiet && s.QuietUninstallString.Length > 0 ? s.QuietUninstallString : s.UninstallString;
        if (command.Length == 0)
        {
            reason = "This application does not register an uninstall command.";
            return null;
        }

        var msi = Regex.Match(command, @"msiexec(\.exe)?\s+/[ixIX]\s*(\{[0-9A-Fa-f-]{36}\})", RegexOptions.IgnoreCase);
        if (msi.Success)
            return ("msiexec.exe", "/x " + msi.Groups[2].Value + (quiet ? " /passive /norestart" : ""));

        return ("cmd.exe", "/d /c \"" + command + "\"");
    }

    public static (string file, string args)? BuildRepairCommand(SoftwareItem s, out string? reason)
    {
        reason = null;
        if (s.IsStoreApp)
            return ("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Reset-AppxPackage -Package '" + s.PackageFullName + "'\"");

        if (s.IsMsi && s.ProductCode.Length > 0 && !s.NoRepair)
            return ("msiexec.exe", "/f " + s.ProductCode);

        if (s.ModifyPath.Length > 0 && !s.NoModify)
        {
            var msi = Regex.Match(s.ModifyPath, @"msiexec(\.exe)?\s+/[ixIX]\s*(\{[0-9A-Fa-f-]{36}\})", RegexOptions.IgnoreCase);
            if (msi.Success && s.NoRepair)
            {
                reason = "The publisher marked this Windows Installer package as not repairable.";
                return null;
            }
            return msi.Success ? ("msiexec.exe", "/f " + msi.Groups[2].Value) : ("cmd.exe", "/d /c \"" + s.ModifyPath + "\"");
        }

        reason = s.NoRepair || s.NoModify ? "The publisher marked this application as not repairable or modifiable." : "This application does not register a repair or modify command.";
        return null;
    }

    public static Task<ActionResult> UninstallSoftwareAsync(SoftwareItem s, bool quiet)
    {
        var cmd = BuildUninstallCommand(s, quiet, out var reason);
        if (cmd is null) return Task.FromResult(ActionResult.Failure(reason ?? "No uninstall command."));
        return RunAsync(cmd.Value.file, cmd.Value.args, 900, 3010, 1641);
    }

    public static Task<ActionResult> RepairSoftwareAsync(SoftwareItem s)
    {
        var cmd = BuildRepairCommand(s, out var reason);
        if (cmd is null) return Task.FromResult(ActionResult.Failure(reason ?? "No repair command."));
        return RunAsync(cmd.Value.file, cmd.Value.args, 900, 3010, 1641);
    }

    // ------------------------------------------------------------------ users
    private static UserPrincipal FindUser(PrincipalContext ctx, string name) =>
        UserPrincipal.FindByIdentity(ctx, IdentityType.SamAccountName, name) ?? throw new InvalidOperationException($"The account '{name}' was not found.");

    public static ActionResult SetUserEnabled(string name, bool enabled)
    {
        try
        {
            using var ctx = new PrincipalContext(ContextType.Machine);
            using var user = FindUser(ctx, name);
            user.Enabled = enabled;
            user.Save();
            return ActionResult.Success(enabled ? $"{name} is now enabled." : $"{name} is now disabled.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult UnlockUser(string name)
    {
        try
        {
            using var ctx = new PrincipalContext(ContextType.Machine);
            using var user = FindUser(ctx, name);
            user.UnlockAccount();
            return ActionResult.Success($"{name} has been unlocked.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult SetUserPassword(string name, string password, bool mustChange)
    {
        try
        {
            using var ctx = new PrincipalContext(ContextType.Machine);
            using var user = FindUser(ctx, name);
            user.SetPassword(password);
            if (mustChange) user.ExpirePasswordNow();
            user.Save();
            return ActionResult.Success($"The password for {name} was changed." + (mustChange ? " They must change it at next sign-in." : ""));
        }
        catch (PasswordException ex)
        {
            return ActionResult.Failure("The password does not meet the policy requirements. " + ex.Message);
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult SetUserPasswordNeverExpires(string name, bool neverExpires)
    {
        try
        {
            using var ctx = new PrincipalContext(ContextType.Machine);
            using var user = FindUser(ctx, name);
            user.PasswordNeverExpires = neverExpires;
            user.Save();
            return ActionResult.Success(neverExpires ? "The password is now set to never expire." : "The password now expires according to policy.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult SetUserAdministrator(string name, bool admin)
    {
        try
        {
            using var ctx = new PrincipalContext(ContextType.Machine);
            using var user = FindUser(ctx, name);
            using var group = GroupPrincipal.FindByIdentity(ctx, IdentityType.Sid, "S-1-5-32-544") ?? throw new InvalidOperationException("The Administrators group was not found.");
            if (admin) group.Members.Add(user);
            else group.Members.Remove(user);
            group.Save();
            return ActionResult.Success(admin ? $"{name} was added to Administrators." : $"{name} was removed from Administrators.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult DeleteUser(string name)
    {
        try
        {
            using var ctx = new PrincipalContext(ContextType.Machine);
            using var user = FindUser(ctx, name);
            user.Delete();
            return ActionResult.Success($"The account {name} was deleted. Its profile folder was left in place.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    // ------------------------------------------------------------------ startup
    private static (RegistryHive hive, string approvedPath, string valueName, string? folder) ResolveStartup(StartupItem item)
    {
        const string approvedRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
        return item.Location switch
        {
            Collectors.StartupCollector.UserFolder => (RegistryHive.CurrentUser, approvedRoot + "StartupFolder", item.Name, Environment.GetFolderPath(Environment.SpecialFolder.Startup)),
            Collectors.StartupCollector.CommonFolder => (RegistryHive.LocalMachine, approvedRoot + "StartupFolder", item.Name, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup)),
            Collectors.StartupCollector.HklmRun32 => (RegistryHive.LocalMachine, approvedRoot + "Run32", item.Name, null),
            Collectors.StartupCollector.HklmRun or Collectors.StartupCollector.HklmRunOnce => (RegistryHive.LocalMachine, approvedRoot + "Run", item.Name, null),
            _ => (RegistryHive.CurrentUser, approvedRoot + "Run", item.Name, null)
        };
    }

    private static (RegistryView view, string path) RunKeyPath(StartupItem item) => item.Location switch
    {
        Collectors.StartupCollector.HklmRun32 => (RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
        Collectors.StartupCollector.HklmRunOnce or Collectors.StartupCollector.HkcuRunOnce => (RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce"),
        _ => (RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run")
    };

    public static ActionResult SetStartupEnabled(StartupItem item, bool enabled)
    {
        try
        {
            var (hive, path, valueName, _) = ResolveStartup(item);
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.CreateSubKey(path, true) ?? throw new UnauthorizedAccessException();
            var bytes = new byte[12];
            bytes[0] = enabled ? (byte)0x02 : (byte)0x03;
            if (!enabled) BitConverter.GetBytes(DateTime.Now.ToFileTime()).CopyTo(bytes, 4);
            key.SetValue(valueName, bytes, RegistryValueKind.Binary);
            return ActionResult.Success(enabled ? $"{item.Name} will run at sign-in." : $"{item.Name} will no longer run at sign-in.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult RemoveStartup(StartupItem item)
    {
        try
        {
            var (hive, approvedPath, valueName, folder) = ResolveStartup(item);
            if (folder is not null)
            {
                var file = Path.Combine(folder, valueName);
                if (!File.Exists(file)) return ActionResult.Failure("The startup shortcut was not found: " + file);
                var (moved, recycleError) = Apps.FileOps.RecycleMany(new[] { file });
                if (recycleError is not null) return ActionResult.Failure("The startup shortcut could not be removed: " + recycleError);
                if (moved == 0) return ActionResult.Failure("The startup shortcut could not be removed: " + file);
            }
            else
            {
                var (view, runPath) = RunKeyPath(item);
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var run = baseKey.OpenSubKey(runPath, true) ?? throw new UnauthorizedAccessException();
                run.DeleteValue(item.Name, false);
            }
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var approved = baseKey.OpenSubKey(approvedPath, true);
                approved?.DeleteValue(valueName, false);
            }
            catch
            {
            }
            return ActionResult.Success($"{item.Name} was removed from startup." + (folder is not null ? " The shortcut was sent to the Recycle Bin." : ""));
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    // ------------------------------------------------------------------ services
    public static Task<ActionResult> ControlServiceAsync(string name, string action) => Task.Run(() =>
    {
        try
        {
            using var sc = new ServiceController(name);
            var timeout = TimeSpan.FromSeconds(45);
            switch (action)
            {
                case "start":
                    if (sc.Status == ServiceControllerStatus.Running) return ActionResult.Success("The service is already running.");
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, timeout);
                    return ActionResult.Success($"{sc.DisplayName} started.");
                case "stop":
                    if (sc.Status == ServiceControllerStatus.Stopped) return ActionResult.Success("The service is already stopped.");
                    if (!sc.CanStop) return ActionResult.Failure("This service does not accept stop requests.");
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
                    return ActionResult.Success($"{sc.DisplayName} stopped.");
                case "restart":
                    if (sc.Status != ServiceControllerStatus.Stopped)
                    {
                        if (!sc.CanStop) return ActionResult.Failure("This service does not accept stop requests.");
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
                    }
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, timeout);
                    return ActionResult.Success($"{sc.DisplayName} restarted.");
                case "pause":
                    if (!sc.CanPauseAndContinue) return ActionResult.Failure("This service cannot be paused.");
                    sc.Pause();
                    sc.WaitForStatus(ServiceControllerStatus.Paused, timeout);
                    return ActionResult.Success($"{sc.DisplayName} paused.");
                case "resume":
                    sc.Continue();
                    sc.WaitForStatus(ServiceControllerStatus.Running, timeout);
                    return ActionResult.Success($"{sc.DisplayName} resumed.");
                default:
                    return ActionResult.Failure("Unknown action.");
            }
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            return ActionResult.Failure("The service did not change state within 45 seconds.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    });

    public static Task<ActionResult> SetServiceStartModeAsync(string name, string mode)
    {
        var arg = mode switch
        {
            "Automatic" => "auto",
            "Automatic (delayed)" => "delayed-auto",
            "Manual" => "demand",
            "Disabled" => "disabled",
            _ => null
        };
        if (arg is null) return Task.FromResult(ActionResult.Failure("Unknown startup type."));
        return RunAsync("sc.exe", $"config \"{name}\" start= {arg}", 60).ContinueWith(t =>
            t.Result.Ok ? ActionResult.Success($"Startup type set to {mode}.") : t.Result);
    }

    // ------------------------------------------------------------------ printers
    public static ActionResult SetDefaultPrinter(string name) => InvokePrinter(name, "SetDefaultPrinter", $"{name} is now the default printer.");

    public static ActionResult PrintTestPage(string name) => InvokePrinter(name, "PrintTestPage", "A test page was sent to the printer.");

    private static ActionResult InvokePrinter(string name, string method, string success)
    {
        try
        {
            using var printer = new ManagementObject($"Win32_Printer.DeviceID='{name.Replace("'", "\\'")}'");
            var rc = Convert.ToInt32(printer.InvokeMethod(method, null));
            return rc == 0 ? ActionResult.Success(success) : ActionResult.Failure($"The printer returned error {rc}.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    // ------------------------------------------------------------------ devices & hotfixes
    public static async Task<ActionResult> SetDeviceEnabledAsync(string instanceId, bool enabled)
    {
        var r = await RunAsync("pnputil.exe", (enabled ? "/enable-device " : "/disable-device ") + "\"" + instanceId + "\"", 60, 3010).ConfigureAwait(false);
        if (!r.Ok) return r;
        // pnputil exits 0 even when it silently does nothing (e.g. without administrator rights); insist on a confirmation line.
        if (r.Message.Contains("success", StringComparison.OrdinalIgnoreCase) || r.Message.Contains("restart", StringComparison.OrdinalIgnoreCase))
            return ActionResult.Success((enabled ? "Device enabled." : "Device disabled.") + " " + r.Message.Split('\n').Last(l => l.Trim().Length > 0));
        return ActionResult.Failure("pnputil did not confirm the change" + (Elevation.IsElevated() ? ": " + r.Message : ". Administrator rights are required; use Restart as administrator."));
    }

    public static Task<ActionResult> UninstallHotfixAsync(string kb)
    {
        var digits = Regex.Match(kb, @"\d{6,}").Value;
        if (digits.Length == 0) return Task.FromResult(ActionResult.Failure("No KB number is associated with this entry."));
        return RunAsync("wusa.exe", $"/uninstall /kb:{digits}", 1800, 3010, 2359303);
    }

    // ------------------------------------------------------------------ policy / configuration helpers (compliance fixes)
    public static ActionResult SetRegistryValue(string path, string name, object value, RegistryValueKind kind, RegistryHive hive = RegistryHive.LocalMachine)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.CreateSubKey(path, true) ?? throw new UnauthorizedAccessException();
            key.SetValue(name, value, kind);
            return ActionResult.Success($"Set {name} = {value}.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult DeleteRegistryValue(string path, string name, RegistryHive hive = RegistryHive.LocalMachine)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(path, true);
            key?.DeleteValue(name, false);
            return ActionResult.Success($"Removed {name}.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>Applies several registry values in order; stops at the first failure.</summary>
    public static ActionResult SetRegistryValues(params (string path, string name, object value, RegistryValueKind kind)[] values)
    {
        foreach (var (path, name, value, kind) in values)
        {
            var r = SetRegistryValue(path, name, value, kind);
            if (!r.Ok) return r;
        }
        return ActionResult.Success("Setting applied.");
    }

    public static Task<ActionResult> RunPowerShellAsync(string script, int timeoutSeconds = 600) =>
        RunAsync("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + script.Replace("\"", "\\\"") + "\"", timeoutSeconds, 3010);

    public static Task<ActionResult> NetAccountsAsync(string arguments) => RunAsync("net.exe", "accounts " + arguments, 60);

    public static Task<ActionResult> NetshFirewallAsync(string arguments) => RunAsync("netsh.exe", "advfirewall " + arguments, 60);

    public static Task<ActionResult> DisableOptionalFeatureAsync(string featureName) =>
        RunPowerShellAsync($"Disable-WindowsOptionalFeature -Online -FeatureName {featureName} -NoRestart | Out-Null; 'Feature {featureName} disabled.'", 900);

    // ------------------------------------------------------------------ self
    public static ActionResult RestartElevated()
    {
        try
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the executable.");
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
            return ActionResult.Success("Restarting…");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }
}
