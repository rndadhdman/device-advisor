using System.Diagnostics.Eventing.Reader;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>
/// Reads the security-relevant events of the last seven days from the Windows event logs and normalises them into
/// EventItems grouped by category. Each category is a fixed XPath query so the read stays fast even on busy logs.
/// </summary>
internal static class EventLogService
{
    public const int Days = 7;
    public const int MaxPerCategory = 400;

    public const string FailedLogons = "Failed sign-ins";
    public const string AccountChanges = "Account changes";
    public const string ServiceInstalls = "Service installs";
    public const string DefenderEvents = "Defender events";
    public const string Shutdowns = "Unexpected shutdowns";
    public const string LogTampering = "Audit log cleared";

    public sealed record Category(string Name, string Log, int[] Ids, bool NeedsAdmin);

    public static readonly Category[] Categories =
    {
        new(FailedLogons, "Security", new[] { 4625, 4740, 4776 }, true),
        new(AccountChanges, "Security", new[] { 4720, 4722, 4724, 4726, 4728, 4732, 4733, 4738, 4756 }, true),
        new(ServiceInstalls, "System", new[] { 7045 }, false),
        new(DefenderEvents, "Microsoft-Windows-Windows Defender/Operational", new[] { 1006, 1007, 1008, 1015, 1116, 1117, 1118, 1119, 1005, 2001, 3002, 5001, 5004, 5010, 5012, 5013, 1002 }, false),
        new(Shutdowns, "System", new[] { 6008, 41, 1001, 7034 }, false),
        new(LogTampering, "Security", new[] { 1102 }, true)
    };

    public static readonly Category SystemLogClear = new(LogTampering, "System", new[] { 104 }, false);

    /// <summary>Reads every category. Errors (typically access denied on the Security log) are returned per category.</summary>
    public static Dictionary<string, (List<EventItem> items, string? error)> ReadAll()
    {
        var result = new Dictionary<string, (List<EventItem>, string?)>();
        foreach (var c in Categories)
        {
            var (items, error) = Read(c);
            if (c.Name == LogTampering)
            {
                var (sys, _) = Read(SystemLogClear);
                items.AddRange(sys);
                items = items.OrderByDescending(e => e.Time).ToList();
            }
            result[c.Name] = (items, error);
        }
        return result;
    }

    public static (List<EventItem> items, string? error) Read(Category c)
    {
        var items = new List<EventItem>();
        try
        {
            var ms = (long)TimeSpan.FromDays(Days).TotalMilliseconds;
            var idClause = string.Join(" or ", c.Ids.Select(i => "EventID=" + i));
            var query = new EventLogQuery(c.Log, PathType.LogName, $"*[System[({idClause}) and TimeCreated[timediff(@SystemTime) <= {ms}]]]") { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            for (EventRecord? rec = reader.ReadEvent(); rec is not null && items.Count < MaxPerCategory; rec = reader.ReadEvent())
            {
                using (rec)
                {
                    var item = Convert(rec, c);
                    if (item is not null) items.Add(item);
                }
            }
            return (items, null);
        }
        catch (EventLogNotFoundException)
        {
            return (items, c.Log + " log is not present on this device.");
        }
        catch (UnauthorizedAccessException)
        {
            return (items, c.Log + " log requires administrator rights.");
        }
        catch (EventLogException ex) when (ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase) || ex.HResult == unchecked((int)0x80070005))
        {
            return (items, c.Log + " log requires administrator rights.");
        }
        catch (Exception ex)
        {
            return (items, ex.Message);
        }
    }

    private static EventItem? Convert(EventRecord rec, Category c)
    {
        var item = new EventItem
        {
            Time = rec.TimeCreated?.ToLocalTime() ?? DateTime.MinValue,
            Log = c.Log,
            Provider = rec.ProviderName ?? "",
            EventId = rec.Id,
            Category = c.Name,
            Computer = rec.MachineName ?? "",
            RecordId = rec.RecordId?.ToString() ?? "",
            Level = LevelText(rec)
        };
        try { item.Message = rec.FormatDescription() ?? ""; } catch { item.Message = ""; }
        try
        {
            var xml = XDocument.Parse(rec.ToXml());
            XNamespace ns = xml.Root?.Name.Namespace ?? "";
            foreach (var d in xml.Descendants(ns + "Data"))
            {
                var name = d.Attribute("Name")?.Value;
                if (string.IsNullOrEmpty(name)) continue;
                item.Fields[name] = d.Value.Trim();
            }
            if (item.Fields.Count == 0)
            {
                var i = 0;
                foreach (var d in xml.Descendants(ns + "Data")) item.Fields["Data" + i++] = d.Value.Trim();
            }
        }
        catch { }
        try { item.User = rec.UserId?.Translate(typeof(System.Security.Principal.NTAccount)).Value ?? ""; } catch { item.User = ""; }

        Describe(item);
        return item;
    }

    private static string LevelText(EventRecord rec)
    {
        try { return rec.LevelDisplayName ?? ""; }
        catch { return rec.Level switch { 1 => "Critical", 2 => "Error", 3 => "Warning", 4 => "Information", _ => "" }; }
    }

    private static string F(EventItem e, string key) => e.Fields.TryGetValue(key, out var v) ? v : "";

    /// <summary>Gives each event a short title, a one-line summary and a severity from its structured fields.</summary>
    private static void Describe(EventItem e)
    {
        switch (e.EventId)
        {
            case 4625:
            {
                var user = Fmt.Join(F(e, "TargetDomainName"), F(e, "TargetUserName")).Replace(" ", "\\");
                var reason = LogonFailureReason(F(e, "SubStatus"), F(e, "Status"));
                e.Title = "Failed sign-in: " + F(e, "TargetUserName");
                e.Summary = $"{user} · {LogonType(F(e, "LogonType"))} · from {Fmt.Join(F(e, "WorkstationName"), F(e, "IpAddress") is { Length: > 0 } ip && ip != "-" ? "(" + ip + ")" : "")} · {reason}";
                e.Severity = "Warning";
                break;
            }
            case 4740:
                e.Title = "Account locked out: " + F(e, "TargetUserName");
                e.Summary = $"{F(e, "TargetUserName")} locked out after repeated failures from {F(e, "TargetDomainName")}";
                e.Severity = "Warning";
                break;
            case 4776:
                e.Title = "Credential validation failed: " + F(e, "TargetUserName");
                e.Summary = $"NTLM validation for {F(e, "TargetUserName")} from {F(e, "Workstation")} failed ({LogonFailureReason(F(e, "Status"), "")})";
                e.Severity = "Warning";
                break;
            case 4720:
                e.Title = "Local account created: " + F(e, "TargetUserName");
                e.Summary = $"{F(e, "TargetUserName")} was created by {Fmt.Join(F(e, "SubjectDomainName"), F(e, "SubjectUserName")).Replace(" ", "\\")}";
                e.Severity = "Warning";
                break;
            case 4722:
                e.Title = "Account enabled: " + F(e, "TargetUserName");
                e.Summary = $"{F(e, "TargetUserName")} was enabled by {F(e, "SubjectUserName")}";
                e.Severity = "Info";
                break;
            case 4724:
                e.Title = "Password reset: " + F(e, "TargetUserName");
                e.Summary = $"An attempt was made to reset the password of {F(e, "TargetUserName")} by {F(e, "SubjectUserName")}";
                e.Severity = "Info";
                break;
            case 4726:
                e.Title = "Account deleted: " + F(e, "TargetUserName");
                e.Summary = $"{F(e, "TargetUserName")} was deleted by {F(e, "SubjectUserName")}";
                e.Severity = "Info";
                break;
            case 4738:
                e.Title = "Account changed: " + F(e, "TargetUserName");
                e.Summary = $"{F(e, "TargetUserName")} was changed by {F(e, "SubjectUserName")}";
                e.Severity = "Info";
                break;
            case 4728:
            case 4732:
            case 4756:
            {
                var group = F(e, "TargetUserName");
                var member = F(e, "MemberName");
                var admin = group.Equals("Administrators", StringComparison.OrdinalIgnoreCase) || group.Contains("Admins", StringComparison.OrdinalIgnoreCase);
                e.Title = $"Added to {group}: {ShortMember(member)}";
                e.Summary = $"{ShortMember(member)} was added to {group} by {F(e, "SubjectUserName")}";
                e.Severity = admin ? "Warning" : "Info";
                break;
            }
            case 4733:
                e.Title = $"Removed from {F(e, "TargetUserName")}: {ShortMember(F(e, "MemberName"))}";
                e.Summary = $"{ShortMember(F(e, "MemberName"))} was removed from {F(e, "TargetUserName")} by {F(e, "SubjectUserName")}";
                e.Severity = "Info";
                break;
            case 7045:
            {
                var path = F(e, "ImagePath");
                var name = F(e, "ServiceName");
                var startType = F(e, "StartType");
                var exe = ManagementService.ExecutableFromCommand(path) ?? path;
                var suspicious = LooksUserWritable(exe) || Regex.IsMatch(path, @"(powershell|cmd\.exe|mshta|wscript|cscript|rundll32|regsvr32|\\Temp\\)", RegexOptions.IgnoreCase);
                e.Title = "Service installed: " + name;
                e.Summary = $"{name} ({F(e, "ServiceType")}, {startType}) · {path}";
                e.Severity = suspicious ? "Warning" : "Info";
                break;
            }
            case 6008:
                e.Title = "Unexpected shutdown";
                e.Summary = "The previous system shutdown was unexpected" + (e.Fields.Count >= 2 ? $" (last seen running {F(e, "Data1")} {F(e, "Data0")})" : "");
                e.Severity = "Warning";
                break;
            case 41:
                e.Title = "Kernel-Power: rebooted without clean shutdown";
                e.Summary = "The system rebooted without shutting down cleanly first (power loss, crash or hang)" + (F(e, "BugcheckCode") is { Length: > 0 } bc && bc != "0" ? $" · bugcheck {bc}" : "");
                e.Severity = "Warning";
                break;
            case 1001 when e.Provider.Contains("BugCheck", StringComparison.OrdinalIgnoreCase) || e.Provider.Contains("WER-SystemErrorReporting", StringComparison.OrdinalIgnoreCase):
                e.Title = "Blue screen (bugcheck)";
                e.Summary = "The computer rebooted from a bugcheck: " + (F(e, "param1").Length > 0 ? F(e, "param1") : Trim(e.Message, 160));
                e.Severity = "Critical";
                break;
            case 1001:
                return; // WER 1001 in System is noise; only the BugCheck provider matters.
            case 7034:
                e.Title = "Service crashed: " + F(e, "param1");
                e.Summary = $"The {F(e, "param1")} service terminated unexpectedly ({F(e, "param2")} time(s))";
                e.Severity = "Info";
                break;
            case 1102:
                e.Title = "Security audit log cleared";
                e.Summary = "The Security log was cleared by " + Fmt.Join(F(e, "SubjectDomainName"), F(e, "SubjectUserName")).Replace(" ", "\\");
                e.Severity = "Critical";
                break;
            case 104:
            {
                var channel = F(e, "Channel");
                e.Title = "Event log cleared: " + channel;
                e.Summary = $"The {channel} log was cleared by {F(e, "SubjectDomainName")}\\{F(e, "SubjectUserName")}";
                // Applications clear their own operational channels routinely; only the classic logs matter.
                e.Severity = channel is "Security" or "System" or "Application" ? "Warning" : "Info";
                break;
            }
            // Defender
            case 1006: case 1116:
                e.Title = "Malware detected: " + F(e, "Threat Name");
                e.Summary = $"{F(e, "Threat Name")} ({F(e, "Severity Name")}) in {Trim(F(e, "Path"), 120)}";
                e.Severity = "Critical";
                break;
            case 1007: case 1117:
                e.Title = "Threat action taken: " + F(e, "Threat Name");
                e.Summary = $"{F(e, "Action Name")} on {F(e, "Threat Name")} · {Trim(F(e, "Path"), 120)}";
                e.Severity = "Warning";
                break;
            case 1008: case 1118: case 1119:
                e.Title = "Threat action failed: " + F(e, "Threat Name");
                e.Summary = $"{F(e, "Action Name")} on {F(e, "Threat Name")} failed: {F(e, "Error Description")}";
                e.Severity = "Critical";
                break;
            case 1015:
                e.Title = "Suspicious behaviour detected";
                e.Summary = Trim(e.Message, 200);
                e.Severity = "Warning";
                break;
            case 1005:
                e.Title = "Scan failed";
                e.Summary = $"{F(e, "Scan Type")} scan failed: {F(e, "Error Description")}";
                e.Severity = "Warning";
                break;
            case 1002:
                e.Title = "Scan stopped before completion";
                e.Summary = $"{F(e, "Scan Type")} scan was cancelled by {F(e, "User")}";
                e.Severity = "Info";
                break;
            case 2001:
                e.Title = "Definition update failed";
                e.Summary = $"Security intelligence update failed: {F(e, "Error Description")}";
                e.Severity = "Warning";
                break;
            case 3002:
                e.Title = "Real-time protection error";
                e.Summary = $"{F(e, "Feature Name")}: {F(e, "Error Description")}";
                e.Severity = "Warning";
                break;
            case 5001:
                e.Title = "Real-time protection disabled";
                e.Summary = "Microsoft Defender real-time protection was turned off";
                e.Severity = "Critical";
                break;
            case 5004:
                e.Title = "Real-time protection configuration changed";
                e.Summary = $"{F(e, "Feature Name")} changed to {F(e, "Configuration")}";
                e.Severity = "Info";
                break;
            case 5010:
                e.Title = "Antimalware scanning disabled";
                e.Summary = "Scanning for malware and other potentially unwanted software was disabled";
                e.Severity = "Critical";
                break;
            case 5012:
                e.Title = "Virus scanning disabled";
                e.Summary = "Scanning for viruses was disabled";
                e.Severity = "Critical";
                break;
            case 5013:
                e.Title = "Tamper protection blocked a change";
                e.Summary = Trim(e.Message, 200);
                e.Severity = "Warning";
                break;
            default:
                e.Title = $"{e.Provider} {e.EventId}";
                e.Summary = Trim(e.Message, 200);
                e.Severity = e.Level is "Critical" or "Error" ? "Warning" : "Info";
                break;
        }
        if (e.Title.Length == 0) e.Title = $"Event {e.EventId}";
        if (e.Summary.Length == 0) e.Summary = Trim(e.Message, 200);
    }

    private static string ShortMember(string member)
    {
        // "CN=…" or "DOMAIN\user" or "-": show the friendliest part.
        if (member.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)) return member.Split(',')[0][3..];
        return member == "-" ? "(unknown)" : member;
    }

    private static bool LooksUserWritable(string path) =>
        Regex.IsMatch(path, @"\\(Users\\[^\\]+\\(AppData|Downloads|Desktop|Documents)|ProgramData|Temp|Public)\\", RegexOptions.IgnoreCase);

    private static string Trim(string s, int max)
    {
        s = Regex.Replace(s ?? "", @"\s+", " ").Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    public static string LogonType(string t) => t switch
    {
        "2" => "Interactive (console)",
        "3" => "Network (share / SMB)",
        "4" => "Batch (scheduled task)",
        "5" => "Service",
        "7" => "Unlock",
        "8" => "Network cleartext (IIS basic)",
        "9" => "New credentials (runas /netonly)",
        "10" => "Remote Desktop",
        "11" => "Cached interactive",
        "" => "",
        _ => "Logon type " + t
    };

    public static string LogonFailureReason(string subStatus, string status)
    {
        var code = subStatus.Length > 0 && subStatus != "0x0" ? subStatus : status;
        return code.ToUpperInvariant() switch
        {
            "0XC0000064" => "user name does not exist",
            "0XC000006A" => "wrong password",
            "0XC000006D" => "bad user name or password",
            "0XC000006E" => "account restriction",
            "0XC000006F" => "outside permitted logon hours",
            "0XC0000070" => "workstation restriction",
            "0XC0000071" => "password expired",
            "0XC0000072" => "account disabled",
            "0XC000015B" => "logon type not granted",
            "0XC0000193" => "account expired",
            "0XC0000234" => "account locked out",
            "0XC0000133" => "clock skew too great",
            "0XC0000224" => "must change password",
            "0XC000005E" => "no logon servers available",
            "0XC00002EE" => "unexpected error",
            "" => "unknown reason",
            _ => "status " + code
        };
    }
}
