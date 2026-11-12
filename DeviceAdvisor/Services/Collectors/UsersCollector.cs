using System.Security.Principal;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

/// <summary>Resolves local group membership from Win32_GroupUser associations.</summary>
internal static class LocalGroups
{
    private static Dictionary<string, List<string>>? _cache;
    private static readonly object Gate = new();

    public static List<string> Members(string group) =>
        All.TryGetValue(group, out var list) ? list : new List<string>();

    public static IReadOnlyDictionary<string, List<string>> All
    {
        get
        {
            lock (Gate) return _cache ??= Load();
        }
    }

    /// <summary>Drops the cached membership so the next collection sees fresh data.</summary>
    public static void Invalidate()
    {
        lock (Gate) _cache = null;
    }

    private static Dictionary<string, List<string>> Load()
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var machine = Environment.MachineName;
        foreach (var gu in Wmi.Query("SELECT GroupComponent, PartComponent FROM Win32_GroupUser"))
        {
            var group = Wmi.Str(gu, "GroupComponent");
            var part = Wmi.Str(gu, "PartComponent");
            var g = Regex.Match(group, "Domain=\"([^\"]*)\",Name=\"([^\"]*)\"");
            var m = Regex.Match(part, "Domain=\"([^\"]*)\",Name=\"([^\"]*)\"");
            if (!g.Success || !m.Success) continue;
            if (!string.Equals(g.Groups[1].Value, machine, StringComparison.OrdinalIgnoreCase)) continue;
            var groupName = g.Groups[2].Value;
            var memberDomain = m.Groups[1].Value;
            var memberName = m.Groups[2].Value;
            var display = string.Equals(memberDomain, machine, StringComparison.OrdinalIgnoreCase) ? memberName : memberDomain + "\\" + memberName;
            if (!map.TryGetValue(groupName, out var list)) map[groupName] = list = new List<string>();
            if (!list.Contains(display, StringComparer.OrdinalIgnoreCase)) list.Add(display);
        }
        return map;
    }
}

internal static class UsersCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("users", "Users", "", "Local accounts, group membership, logon activity and user profiles");

        var accounts = Wmi.Query("SELECT * FROM Win32_UserAccount WHERE LocalAccount = TRUE");
        var logins = Wmi.Query("SELECT Name, LastLogon, NumberOfLogons, PasswordAge, FullName FROM Win32_NetworkLoginProfile");
        var profiles = Wmi.Query("SELECT SID, LocalPath, LastUseTime, Loaded, Special FROM Win32_UserProfile");
        var admins = LocalGroups.Members("Administrators");
        var machine = Environment.MachineName;

        // ---- Current session ----
        var session = s.AddCard("Current session");
        session.Add("Signed-in user", p.UserName)
            .Add("Administrator rights", p.IsElevated ? "Yes (elevated)" : admins.Contains(Environment.UserName, StringComparer.OrdinalIgnoreCase) ? "Member of Administrators (not elevated)" : "No")
            .Add("User SID", CurrentSid())
            .Add("Profile folder", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            .Add("Interactive", Fmt.YesNo(Environment.UserInteractive))
            .Add("Local administrators group", admins.Count == 0 ? "" : string.Join(", ", admins));
        session.Note = "Double-click an account to enable or disable it, reset its password, change group membership or delete it.";

        // ---- Local accounts ----
        var t = new InfoTable("Account", "Full name", "Status", "Password", "Last logon", "Logons", "Groups")
        {
            ColumnWeights = new[] { 1.3, 1.5, 0.8, 1.2, 1.2, 0.6, 1.8 }
        };
        var enabledCount = 0;
        foreach (var a in accounts.OrderBy(a => Wmi.Bool(a, "Disabled") == true).ThenBy(a => Wmi.Str(a, "Name")))
        {
            var name = Wmi.Str(a, "Name");
            var disabled = Wmi.Bool(a, "Disabled") == true;
            var lockout = Wmi.Bool(a, "Lockout") == true;
            if (!disabled) enabledCount++;
            var login = logins.FirstOrDefault(l => string.Equals(Wmi.Str(l, "Name"), machine + "\\" + name, StringComparison.OrdinalIgnoreCase)
                                                  || string.Equals(Wmi.Str(l, "Name"), name, StringComparison.OrdinalIgnoreCase));
            var groups = LocalGroups.All.Where(kv => kv.Value.Contains(name, StringComparer.OrdinalIgnoreCase)).Select(kv => kv.Key).OrderBy(x => x).ToList();
            var pwd = new List<string>();
            if (Wmi.Bool(a, "PasswordRequired") == false) pwd.Add("not required");
            if (Wmi.Bool(a, "PasswordExpires") == false) pwd.Add("never expires");
            if (Wmi.Bool(a, "PasswordChangeable") == false) pwd.Add("cannot change");
            var sid = Wmi.Str(a, "SID");
            var status = disabled ? "Disabled" : lockout ? "Locked out" : "Enabled";
            var rowStatus = !disabled && (sid.EndsWith("-501") || sid.EndsWith("-500")) ? RowStatus.Warning
                : !disabled && Wmi.Bool(a, "PasswordRequired") == false ? RowStatus.Warning
                : RowStatus.None;

            var item = new UserItem
            {
                Name = name,
                FullName = Wmi.Str(a, "FullName"),
                Description = Wmi.Str(a, "Description"),
                Sid = sid,
                Disabled = disabled,
                Lockout = lockout,
                PasswordRequired = Wmi.Bool(a, "PasswordRequired") ?? true,
                PasswordExpires = Wmi.Bool(a, "PasswordExpires") ?? true,
                PasswordChangeable = Wmi.Bool(a, "PasswordChangeable") ?? true,
                LastLogon = Fmt.DateTime(Wmi.Date(login, "LastLogon")),
                Logons = login is null ? "" : Wmi.Str(login, "NumberOfLogons"),
                Groups = groups
            };

            t.Add(item, rowStatus,
                name,
                item.FullName,
                status,
                pwd.Count == 0 ? "Required" : string.Join(", ", pwd),
                item.LastLogon,
                item.Logons,
                string.Join(", ", groups));
        }
        s.AddCard("Local accounts", $"{accounts.Count} account(s), {enabledCount} enabled").Table = t;

        // ---- Groups ----
        var gt = new InfoTable("Group", "Members") { ColumnWeights = new[] { 1.2, 3.0 } };
        foreach (var kv in LocalGroups.All.Where(kv => kv.Value.Count > 0).OrderBy(kv => kv.Key))
            gt.Add(kv.Key, string.Join(", ", kv.Value));
        if (!gt.IsEmpty) s.AddCard("Local groups with members").Table = gt;

        // ---- Profiles ----
        var pt = new InfoTable("Account", "Profile path", "Last used", "Loaded", "Type") { ColumnWeights = new[] { 1.4, 2.2, 1.0, 0.5, 0.7 } };
        foreach (var pr in profiles.Where(x => Wmi.Bool(x, "Special") != true).OrderByDescending(x => Wmi.Date(x, "LastUseTime")))
        {
            var sid = Wmi.Str(pr, "SID");
            var item = new ProfileItem
            {
                Account = ResolveSid(sid),
                Path = Wmi.Str(pr, "LocalPath"),
                LastUsed = Fmt.DateTime(Wmi.Date(pr, "LastUseTime")),
                Loaded = Wmi.Bool(pr, "Loaded") == true,
                Sid = sid
            };
            pt.Add(item, RowStatus.None,
                item.Account,
                item.Path,
                item.LastUsed,
                Fmt.YesNo(item.Loaded),
                sid.StartsWith("S-1-12-1") ? "Entra ID" : sid.Split('-').Length > 8 && !sid.StartsWith(CurrentMachineSidPrefix()) ? "Domain" : "Local");
        }
        if (!pt.IsEmpty) s.AddCard("User profiles", $"{pt.Rows.Count} profile(s)").Table = pt;

        s.Summary = $"{accounts.Count} local account(s) · {admins.Count} administrator(s)";
        return s;
    }

    private static string CurrentSid()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User?.Value ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static string? _machineSid;

    private static string CurrentMachineSidPrefix()
    {
        if (_machineSid is not null) return _machineSid;
        try
        {
            var admin = Wmi.First("SELECT SID FROM Win32_UserAccount WHERE LocalAccount = TRUE AND SID LIKE '%-500'");
            var sid = Wmi.Str(admin, "SID");
            _machineSid = sid.Length > 4 ? sid.Substring(0, sid.LastIndexOf('-')) : "S-1-5-21-";
        }
        catch
        {
            _machineSid = "S-1-5-21-";
        }
        return _machineSid;
    }

    private static string ResolveSid(string sid)
    {
        try
        {
            return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
        }
        catch
        {
            return sid;
        }
    }
}
