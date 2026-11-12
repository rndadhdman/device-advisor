using System.Management;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services;

/// <summary>
/// The persistence spots the Startup page does not cover: permanent WMI event subscriptions, scheduled tasks that
/// look like they were planted rather than installed, and the classic registry autorun hooks.
/// </summary>
internal static class PersistenceService
{
    private const string SubscriptionScope = @"root\subscription";

    // ------------------------------------------------------------------ WMI subscriptions
    public static (List<WmiSubscriptionItem> items, string? error) WmiSubscriptions()
    {
        var items = new List<WmiSubscriptionItem>();
        try
        {
            var filters = new Dictionary<string, (string name, string query, string ns)>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in Wmi.Query("SELECT * FROM __EventFilter", SubscriptionScope))
                filters[Wmi.Str(f, "__RELPATH")] = (Wmi.Str(f, "Name"), Wmi.Str(f, "Query"), Wmi.Str(f, "EventNamespace"));

            var consumers = new Dictionary<string, (string name, string type, string payload)>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in Wmi.Query("SELECT * FROM __EventConsumer", SubscriptionScope))
            {
                var type = Wmi.Str(c, "__CLASS");
                var payload = type switch
                {
                    "CommandLineEventConsumer" => Fmt.Join(Wmi.Str(c, "ExecutablePath"), Wmi.Str(c, "CommandLineTemplate")),
                    "ActiveScriptEventConsumer" => Fmt.Join(Wmi.Str(c, "ScriptingEngine") + ":", Wmi.Str(c, "ScriptFileName"), Trim(Wmi.Str(c, "ScriptText"), 300)),
                    "LogFileEventConsumer" => Wmi.Str(c, "Filename"),
                    "NTEventLogEventConsumer" => Wmi.Str(c, "SourceName"),
                    "SMTPEventConsumer" => Wmi.Str(c, "ToLine"),
                    _ => ""
                };
                consumers[Wmi.Str(c, "__RELPATH")] = (Wmi.Str(c, "Name"), type, payload);
            }

            foreach (var b in Wmi.Query("SELECT * FROM __FilterToConsumerBinding", SubscriptionScope))
            {
                var filterRef = Wmi.Str(b, "Filter");
                var consumerRef = Wmi.Str(b, "Consumer");
                filters.TryGetValue(filterRef, out var filter);
                consumers.TryGetValue(consumerRef, out var consumer);
                var item = new WmiSubscriptionItem
                {
                    BindingPath = Wmi.Str(b, "__PATH"),
                    FilterName = filter.name.Length > 0 ? filter.name : filterRef,
                    FilterQuery = filter.query,
                    Namespace = filter.ns,
                    ConsumerName = consumer.name.Length > 0 ? consumer.name : consumerRef,
                    ConsumerType = consumer.type.Length > 0 ? consumer.type : consumerRef.Split('.')[0],
                    ConsumerPayload = consumer.payload
                };
                item.IsKnownGood = item.FilterName == "SCM Event Log Filter" && item.ConsumerName == "SCM Event Log Consumer";
                items.Add(item);
            }
            return (items, null);
        }
        catch (Exception ex)
        {
            return (items, ex.Message);
        }
    }

    /// <summary>Removes the binding and, unless other bindings still use them, the filter and consumer behind it.</summary>
    public static ActionResult DeleteSubscription(WmiSubscriptionItem s)
    {
        try
        {
            var scope = new ManagementScope(SubscriptionScope);
            scope.Connect();
            using var binding = new ManagementObject(scope, new ManagementPath(s.BindingPath), null);
            string filterRef = binding["Filter"]?.ToString() ?? "", consumerRef = binding["Consumer"]?.ToString() ?? "";
            binding.Delete();

            var removed = new List<string> { "binding" };
            var remaining = Wmi.Query("SELECT Filter, Consumer FROM __FilterToConsumerBinding", SubscriptionScope);
            if (filterRef.Length > 0 && !remaining.Any(r => string.Equals(Wmi.Str(r, "Filter"), filterRef, StringComparison.OrdinalIgnoreCase)))
            {
                using var f = new ManagementObject(scope, new ManagementPath(filterRef), null);
                f.Delete();
                removed.Add("filter");
            }
            if (consumerRef.Length > 0 && !remaining.Any(r => string.Equals(Wmi.Str(r, "Consumer"), consumerRef, StringComparison.OrdinalIgnoreCase)))
            {
                using var c = new ManagementObject(scope, new ManagementPath(consumerRef), null);
                c.Delete();
                removed.Add("consumer");
            }
            return ActionResult.Success($"Removed the WMI subscription '{s.FilterName}' → '{s.ConsumerName}' ({string.Join(", ", removed)}).");
        }
        catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.AccessDenied)
        {
            return ActionResult.Failure("Access denied. Removing WMI subscriptions requires administrator rights.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    // ------------------------------------------------------------------ scheduled tasks
    private static readonly Regex ScriptHosts = new(@"(^|\\)(powershell(_ise)?|pwsh|cmd|wscript|cscript|mshta|rundll32|regsvr32|certutil|bitsadmin|msiexec|curl|wmic|schtasks|forfiles|conhost)(\.exe)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UserWritable = new(@"\\(Users\\[^\\]+\\(AppData|Downloads|Desktop|Documents|Pictures|Music|Videos)|ProgramData|Windows\\Temp|Temp|Public|Recycler|\$Recycle\.Bin)\\", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EncodedPs = new(@"-(e|ec|enc|encodedcommand)\s+[A-Za-z0-9+/=]{20,}|-w(indowstyle)?\s+hidden|-nop\b|-noprofile|bypass|downloadstring|iex\b|invoke-expression|frombase64string", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Reasons a task looks like persistence rather than an ordinary installed job. Empty means nothing stood out.</summary>
    public static List<string> TaskFlags(ScheduledTaskItem t)
    {
        var flags = new List<string>();
        if (t.IsMicrosoft) return flags;
        var exe = ManagementService.ExecutableFromCommand(t.Action) ?? t.Action;
        var all = t.Action + " " + t.Arguments;
        if (ScriptHosts.IsMatch(exe.Trim('"'))) flags.Add("Runs a script host (" + System.IO.Path.GetFileName(exe.Trim('"')) + ")");
        if (UserWritable.IsMatch(all)) flags.Add("Runs from a user-writable folder");
        if (EncodedPs.IsMatch(all)) flags.Add("Hidden window, encoded or download-and-run arguments");
        if (t.Triggers.Contains("logon", StringComparison.OrdinalIgnoreCase) || t.Triggers.Contains("startup", StringComparison.OrdinalIgnoreCase) || t.Triggers.Contains("boot", StringComparison.OrdinalIgnoreCase))
        {
            if (flags.Count > 0) flags.Add("Triggered at logon or startup");
        }
        if (t.RunAs.Contains("SYSTEM", StringComparison.OrdinalIgnoreCase) && flags.Count > 0) flags.Add("Runs as SYSTEM");
        if (exe.Length > 0 && !exe.Contains('\\') && !ScriptHosts.IsMatch(exe)) { /* bare command found via PATH: unusual but common for installers; leave */ }
        if (t.Author.Length == 0 && t.Description.Length == 0 && flags.Count > 0) flags.Add("No author or description");
        return flags;
    }

    // ------------------------------------------------------------------ registry hooks
    /// <summary>One registry autorun hook. DefaultValue is what "Reset to default" writes (null = delete the value; empty Fix means manual only).</summary>
    public sealed record AutorunHook(string Location, string Name, string Value, string Expected, bool IsDefault, string Why, RegistryHive Hive, string KeyPath, string ValueName, string? DefaultValue, bool CanFix);

    public static List<AutorunHook> RegistryHooks()
    {
        var list = new List<AutorunHook>();
        const string winlogon = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
        var shell = Reg.GetString(RegistryHive.LocalMachine, winlogon, "Shell") ?? "";
        list.Add(new AutorunHook("Winlogon", "Shell", shell, "explorer.exe", shell.Trim().Equals("explorer.exe", StringComparison.OrdinalIgnoreCase), "Replaces or adds to the desktop shell at every sign-in.",
            RegistryHive.LocalMachine, winlogon, "Shell", "explorer.exe", true));
        var userinit = Reg.GetString(RegistryHive.LocalMachine, winlogon, "Userinit") ?? "";
        var userinitOk = Regex.IsMatch(userinit.Trim(), @"^(C:\\Windows\\system32\\)?userinit\.exe,?$", RegexOptions.IgnoreCase);
        list.Add(new AutorunHook("Winlogon", "Userinit", userinit, @"C:\Windows\system32\userinit.exe,", userinitOk, "Anything appended after userinit.exe runs for every user at sign-in.",
            RegistryHive.LocalMachine, winlogon, "Userinit", Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\system32\userinit.exe,", true));
        var userShell = Reg.GetString(RegistryHive.CurrentUser, winlogon, "Shell");
        if (userShell is not null) list.Add(new AutorunHook("Winlogon (current user)", "Shell", userShell, "(not set)", false, "A per-user Shell override is almost never legitimate.",
            RegistryHive.CurrentUser, winlogon, "Shell", null, true));

        const string windows = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows";
        var appInit = Reg.GetString(RegistryHive.LocalMachine, windows, "AppInit_DLLs") ?? "";
        var appInitOn = (Reg.GetInt(RegistryHive.LocalMachine, windows, "LoadAppInit_DLLs") ?? 0) == 1;
        list.Add(new AutorunHook("AppInit_DLLs", "AppInit_DLLs" + (appInitOn ? " (loading enabled)" : " (loading disabled)"), appInit, "(empty)", appInit.Trim().Length == 0, "DLLs listed here are injected into every process that loads user32.dll.",
            RegistryHive.LocalMachine, windows, "AppInit_DLLs", "", true));
        var appInit32 = Reg.GetString(RegistryHive.LocalMachine, windows, "AppInit_DLLs", RegistryView.Registry32) ?? "";
        if (appInit32.Trim().Length > 0) list.Add(new AutorunHook("AppInit_DLLs (32-bit)", "AppInit_DLLs", appInit32, "(empty)", false, "32-bit processes load these DLLs.",
            RegistryHive.LocalMachine, @"SOFTWARE\Wow6432Node\Microsoft\Windows NT\CurrentVersion\Windows", "AppInit_DLLs", "", true));

        // Image File Execution Options debuggers: any Debugger value hijacks the named program.
        try
        {
            using var ifeo = Reg.Open(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options");
            if (ifeo is not null)
            {
                foreach (var sub in ifeo.GetSubKeyNames())
                {
                    using var k = ifeo.OpenSubKey(sub);
                    var dbg = k?.GetValue("Debugger")?.ToString();
                    if (string.IsNullOrWhiteSpace(dbg)) continue;
                    var benign = Regex.IsMatch(dbg, @"(vsjitdebugger|windbg|procdump|drwtsn32|ntsd)", RegexOptions.IgnoreCase);
                    list.Add(new AutorunHook("IFEO debugger", sub, dbg, "(none)", benign, "Whenever " + sub + " starts, this command runs instead and receives the original as an argument.",
                        RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\" + sub, "Debugger", null, true));
                }
            }
        }
        catch { }

        // Silent process exit monitors and Explorer shell extensions are rarer; keep to the LSA packages that load into lsass.
        const string lsa = @"SYSTEM\CurrentControlSet\Control\Lsa";
        var packages = (Reg.GetValue(RegistryHive.LocalMachine, lsa, "Security Packages") as string[] ?? Array.Empty<string>()).Where(p => p.Length > 0 && p != "\"\"").ToList();
        var known = new[] { "kerberos", "msv1_0", "schannel", "wdigest", "tspkg", "pku2u", "cloudap", "negoexts", "negoex", "livessp" };
        var odd = packages.Where(p => !known.Contains(p.Trim().ToLowerInvariant())).ToList();
        list.Add(new AutorunHook("LSA", "Security Packages", string.Join(", ", packages), "Windows defaults only", odd.Count == 0, "Extra packages load into lsass.exe and can capture credentials." + (odd.Count > 0 ? " Unexpected: " + string.Join(", ", odd) : ""),
            RegistryHive.LocalMachine, lsa, "Security Packages", null, false));
        var notif = (Reg.GetValue(RegistryHive.LocalMachine, lsa, "Notification Packages") as string[] ?? Array.Empty<string>()).Where(p => p.Length > 0).ToList();
        var knownNotif = new[] { "scecli", "rassfm" };
        list.Add(new AutorunHook("LSA", "Notification Packages", string.Join(", ", notif), "scecli (rassfm)", notif.All(p => knownNotif.Contains(p.Trim().ToLowerInvariant())), "Password-filter DLLs see every password change in clear text.",
            RegistryHive.LocalMachine, lsa, "Notification Packages", null, false));

        return list;
    }

    /// <summary>Writes the Windows default back (or deletes the value when there is no default).</summary>
    public static ActionResult ResetHook(AutorunHook h)
    {
        if (!h.CanFix) return ActionResult.Failure("This value has to be edited by hand: remove only the unexpected entries.");
        var r = h.DefaultValue is null
            ? ManagementService.DeleteRegistryValue(h.KeyPath, h.ValueName, h.Hive)
            : ManagementService.SetRegistryValue(h.KeyPath, h.ValueName, h.DefaultValue, RegistryValueKind.String, h.Hive);
        return r.Ok ? ActionResult.Success($"{h.Location} {h.ValueName} " + (h.DefaultValue is null ? "was removed." : $"was reset to '{h.DefaultValue}'.") + " Sign out and back in for it to take effect.") : r;
    }

    /// <summary>Opens Registry Editor on the hook's key (regedit reads its start location from LastKey).</summary>
    public static ActionResult OpenInRegedit(AutorunHook h)
    {
        try
        {
            using var regeditBase = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var k = regeditBase.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Applets\Regedit", true);
            k?.SetValue("LastKey", (h.Hive == RegistryHive.LocalMachine ? @"HKEY_LOCAL_MACHINE\" : @"HKEY_CURRENT_USER\") + h.KeyPath, RegistryValueKind.String);
        }
        catch { }
        return ManagementService.Open("regedit.exe");
    }

    private static string Trim(string s, int max)
    {
        s = Regex.Replace(s ?? "", @"\s+", " ").Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }
}
