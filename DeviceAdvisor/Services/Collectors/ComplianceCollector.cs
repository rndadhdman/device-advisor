using System.Globalization;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Collectors;

/// <summary>
/// Evaluates the device against a catalogue of local security controls and maps each one to
/// CIS Microsoft Windows 11 Benchmark (Level 1), NIST SP 800-53 Rev. 5, NIST CSF 2.0 and the
/// Microsoft Security Baseline. Checks read the registry, WMI and account policy; nothing is changed.
/// </summary>
internal static class ComplianceCollector
{
    public const string Cis = "CIS";
    public const string Nist = "NIST 800-53";
    public const string Csf = "NIST CSF";
    public const string Msb = "MS Baseline";

    public static readonly (string Key, string Title, string Description)[] Frameworks =
    {
        (Cis, "CIS Windows 11 Benchmark", "Center for Internet Security, Microsoft Windows 11 Enterprise Benchmark, Level 1 profile"),
        (Nist, "NIST SP 800-53 Rev. 5", "Security and privacy controls for information systems (moderate baseline families)"),
        (Csf, "NIST CSF 2.0", "Cybersecurity Framework categories (Protect, Detect, Identify)"),
        (Msb, "Microsoft Security Baseline", "Microsoft's recommended configuration for Windows 11")
    };

    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("compliance", "Compliance", "", "Device configuration compared with CIS, NIST 800-53, NIST CSF 2.0 and the Microsoft Security Baseline");

        var controls = ComplianceChecks.Evaluate(p);

        // ---- Overall summary ----
        var pass = controls.Count(c => c.Status == ComplianceStatus.Pass);
        var fail = controls.Count(c => c.Status == ComplianceStatus.Fail);
        var manual = controls.Count(c => c.Status == ComplianceStatus.Manual);
        var na = controls.Count(c => c.Status is ComplianceStatus.NotApplicable or ComplianceStatus.Unknown);
        var scored = pass + fail;
        var score = scored == 0 ? 0 : (int)Math.Round(100.0 * pass / scored);
        var highFails = controls.Count(c => c.Status == ComplianceStatus.Fail && c.Severity == ComplianceSeverity.High);

        var summary = s.AddCard("Compliance summary", $"{controls.Count} controls evaluated against four frameworks");
        summary.Status = score >= 85 ? RowStatus.Good : score >= 60 ? RowStatus.Warning : RowStatus.Critical;
        summary.StatusText = score + "% compliant";
        summary.Add("Overall score", $"{score}% ({pass} of {scored} automated checks pass)", summary.Status)
            .Add("Passing", pass.ToString(), RowStatus.Good)
            .Add("Failing", fail.ToString())
            .Add("High-severity failures", highFails.ToString(), highFails == 0 ? RowStatus.Good : RowStatus.None)
            .Add("Manual verification", manual.ToString(), RowStatus.Info)
            .Add("Not applicable / unknown", na.ToString())
            .Add("Fixable from Device Advisor", controls.Count(c => c.Status == ComplianceStatus.Fail && c.HasFix) + " failing control(s) have a one-click fix");
        summary.Note = "Double-click a control to see why it matters, which framework clauses it satisfies, the current and expected values, and to apply the fix where one is available. Section references follow the CIS Windows 11 Benchmark (Level 1) and are indicative; always confirm against the current benchmark edition.";

        // ---- Per-framework coverage ----
        var fw = new InfoTable("Framework", "Score", "Pass", "Fail", "Manual", "Controls mapped", "Description") { ColumnWeights = new[] { 1.6, 0.7, 0.5, 0.5, 0.6, 0.9, 3.0 } };
        foreach (var (key, title, description) in Frameworks)
        {
            var mapped = controls.Where(c => c.Mappings.Any(m => m.Framework == key)).ToList();
            var fp = mapped.Count(c => c.Status == ComplianceStatus.Pass);
            var ff = mapped.Count(c => c.Status == ComplianceStatus.Fail);
            var fm = mapped.Count(c => c.Status == ComplianceStatus.Manual);
            var fs = fp + ff == 0 ? 0 : (int)Math.Round(100.0 * fp / (fp + ff));
            fw.Add(fs >= 85 ? RowStatus.Good : RowStatus.None,
                title, fs + "%", fp.ToString(), ff.ToString(), fm.ToString(), mapped.Count.ToString(), description);
        }
        s.AddCard("Framework coverage", "How this device scores against each framework's mapped controls").Table = fw;

        // ---- Failing controls first, then everything ----
        var failing = controls.Where(c => c.Status == ComplianceStatus.Fail).OrderByDescending(c => c.Severity).ThenBy(c => c.Id).ToList();
        if (failing.Count > 0)
        {
            var t = NewControlTable();
            foreach (var c in failing) AddControlRow(t, c);
            var card = s.AddCard("Gaps to address", $"{failing.Count} control(s) do not meet the benchmark");
            card.Table = t;
            card.Status = highFails > 0 ? RowStatus.Critical : RowStatus.Warning;
            card.StatusText = highFails > 0 ? highFails + " high severity" : failing.Count + " to review";
        }
        else
        {
            s.AddCard("Gaps to address").Add("Result", "Every automated control passes. Review the manual checks below.", RowStatus.Good);
        }

        var all = NewControlTable();
        foreach (var c in controls.OrderBy(c => c.Category).ThenBy(c => c.Id)) AddControlRow(all, c);
        s.AddCard("All controls", $"{controls.Count} controls across {controls.Select(c => c.Category).Distinct().Count()} categories").Table = all;

        // ---- Manual checks ----
        var manuals = controls.Where(c => c.Status == ComplianceStatus.Manual).ToList();
        if (manuals.Count > 0)
        {
            var t = new InfoTable("Control", "What to verify", "Frameworks") { ColumnWeights = new[] { 1.6, 3.0, 1.6 } };
            foreach (var c in manuals) t.Add(c, RowStatus.Info, c.Title, c.Remediation, c.FrameworksText);
            s.AddCard("Manual verification", "Controls that cannot be fully evaluated from software").Table = t;
        }

        s.Summary = $"{score}% compliant · {fail} gap(s), {highFails} high severity";
        return s;
    }

    private static InfoTable NewControlTable() =>
        new("Status", "Control", "Category", "Severity", "Current", "Expected", "Frameworks") { ColumnWeights = new[] { 0.9, 2.4, 1.1, 0.7, 1.6, 1.6, 2.0 } };

    private static void AddControlRow(InfoTable t, ComplianceControl c)
    {
        var rs = c.Status switch
        {
            ComplianceStatus.Pass => RowStatus.Good,
            ComplianceStatus.Fail => c.Severity switch { ComplianceSeverity.High => RowStatus.Critical, ComplianceSeverity.Medium => RowStatus.Warning, _ => RowStatus.Info },
            ComplianceStatus.Manual => RowStatus.Info,
            ComplianceStatus.Unknown => RowStatus.Info,
            _ => RowStatus.None
        };
        t.Add(c, rs, c.StatusText, c.Id + "  " + c.Title, c.Category, c.Severity.ToString(), c.Actual, c.Expected, c.FrameworksText);
    }
}

/// <summary>The control catalogue. Each check is read-only; fixes are separate delegates run from the blade.</summary>
internal static class ComplianceChecks
{
    private const string Cis = ComplianceCollector.Cis;
    private const string Nist = ComplianceCollector.Nist;
    private const string Csf = ComplianceCollector.Csf;
    private const string Msb = ComplianceCollector.Msb;

    private const string PolSystem = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string PolExplorer = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string Lsa = @"SYSTEM\CurrentControlSet\Control\Lsa";

    private sealed class Ctx
    {
        public SystemProfile Profile = null!;
        public List<ComplianceControl> Controls = new();
        public NetApi.PasswordPolicy? Policy;
        public System.Management.ManagementBaseObject? Defender;
        public System.Management.ManagementBaseObject? MpPref;
        public System.Management.ManagementBaseObject? DeviceGuard;
        public List<System.Management.ManagementBaseObject> Features = new();
        public List<System.Management.ManagementBaseObject> Accounts = new();
        public Dictionary<string, string> BitLocker = new();
        public bool? TpmReady;
        public string TpmSpec = "";
        public int Build;
    }

    public static List<ComplianceControl> Evaluate(SystemProfile p)
    {
        var ctx = new Ctx
        {
            Profile = p,
            Policy = NetApi.GetPasswordPolicy(),
            Defender = Wmi.First("SELECT * FROM MSFT_MpComputerStatus", @"root\Microsoft\Windows\Defender"),
            MpPref = Wmi.First("SELECT * FROM MSFT_MpPreference", @"root\Microsoft\Windows\Defender"),
            DeviceGuard = Wmi.First("SELECT * FROM Win32_DeviceGuard", @"root\Microsoft\Windows\DeviceGuard"),
            Features = Wmi.Query("SELECT Name, InstallState FROM Win32_OptionalFeature WHERE Name = 'SMB1Protocol' OR Name = 'MicrosoftWindowsPowerShellV2Root' OR Name = 'MicrosoftWindowsPowerShellV2' OR Name = 'TelnetClient'"),
            Accounts = Wmi.Query("SELECT Name, Disabled, SID FROM Win32_UserAccount WHERE LocalAccount = TRUE"),
            BitLocker = StorageCollector.BitLockerStatus(),
            Build = int.TryParse(Reg.GetString(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuild"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? b : 0
        };
        if (Wmi.TryQuery("SELECT SpecVersion, IsEnabled_InitialValue FROM Win32_Tpm", @"root\cimv2\Security\MicrosoftTpm", out var tpms, out _))
        {
            var t = tpms.FirstOrDefault();
            ctx.TpmReady = t is not null && Wmi.Bool(t, "IsEnabled_InitialValue") != false;
            ctx.TpmSpec = t is null ? "" : Wmi.Str(t, "SpecVersion").Split(',')[0].Trim();
        }

        Accounts(ctx);
        Uac(ctx);
        Firewall(ctx);
        Malware(ctx);
        Platform(ctx);
        Network(ctx);
        Logging(ctx);
        Updates(ctx);
        return ctx.Controls;
    }

    // ------------------------------------------------------------------ helpers
    private static int? I(string path, string name) => Reg.GetInt(RegistryHive.LocalMachine, path, name);
    private static string? S(string path, string name) => Reg.GetString(RegistryHive.LocalMachine, path, name);

    private static ComplianceControl Add(Ctx ctx, string id, string title, string category, ComplianceSeverity severity, string description,
        string expected, string actual, ComplianceStatus status, string remediation, params (string fw, string reference)[] mappings)
    {
        var c = new ComplianceControl
        {
            Id = id,
            Title = title,
            Category = category,
            Severity = severity,
            Description = description,
            Expected = expected,
            Actual = actual,
            Status = status,
            Remediation = remediation
        };
        foreach (var (fw, reference) in mappings) c.Mappings.Add(new ComplianceMapping(fw, reference));
        ctx.Controls.Add(c);
        return c;
    }

    private static ComplianceStatus Check(bool? pass) => pass switch { true => ComplianceStatus.Pass, false => ComplianceStatus.Fail, null => ComplianceStatus.Unknown };

    private static void RegFix(ComplianceControl c, string label, string confirm, bool restart, params (string path, string name, object value, RegistryValueKind kind)[] values)
    {
        c.FixLabel = label;
        c.FixConfirm = confirm;
        c.FixNeedsRestart = restart;
        c.Fix = () => Task.FromResult(ManagementService.SetRegistryValues(values));
    }

    private static void CmdFix(ComplianceControl c, string label, string confirm, Func<Task<ActionResult>> fix, bool restart = false)
    {
        c.FixLabel = label;
        c.FixConfirm = confirm;
        c.FixNeedsRestart = restart;
        c.Fix = fix;
    }

    private static string OnOff(int? v, int on = 1) => v is null ? "Not configured" : v == on ? "Enabled" : "Disabled (" + v + ")";

    // ------------------------------------------------------------------ 1. Accounts & authentication
    private static void Accounts(Ctx ctx)
    {
        const string cat = "Accounts";
        var pol = ctx.Policy;

        var c = Add(ctx, "ACC-01", "Minimum password length is 14 or more", cat, ComplianceSeverity.High,
            "Short passwords are trivially brute-forced. CIS and the Microsoft baseline require at least 14 characters for local accounts.",
            "14 or more characters", pol is null ? "Unknown" : pol.MinLength + " characters", pol is null ? ComplianceStatus.Unknown : Check(pol.MinLength >= 14),
            "Set the minimum password length to 14 in Local Security Policy (Account Policies > Password Policy) or run: net accounts /minpwlen:14",
            (Cis, "1.1.4"), (Nist, "IA-5(1)"), (Csf, "PR.AA-01"), (Msb, "Password policy"));
        CmdFix(c, "Set minimum length to 14", "Require passwords of at least 14 characters for local accounts? Existing passwords keep working until changed.", () => ManagementService.NetAccountsAsync("/minpwlen:14"));

        c = Add(ctx, "ACC-02", "Password history remembers 24 passwords", cat, ComplianceSeverity.Low,
            "Prevents users from cycling back to a previously used password.",
            "24 or more", pol is null ? "Unknown" : pol.HistoryLength.ToString(), pol is null ? ComplianceStatus.Unknown : Check(pol.HistoryLength >= 24),
            "Run: net accounts /uniquepw:24", (Cis, "1.1.1"), (Nist, "IA-5(1)"), (Csf, "PR.AA-01"));
        CmdFix(c, "Remember 24 passwords", "Enforce a password history of 24?", () => ManagementService.NetAccountsAsync("/uniquepw:24"));

        var maxAge = pol is null ? (uint?)null : pol.MaxAgeSeconds;
        var maxDays = maxAge is null || maxAge == uint.MaxValue ? 0 : (int)(maxAge.Value / 86400);
        c = Add(ctx, "ACC-03", "Maximum password age is 365 days or less", cat, ComplianceSeverity.Low,
            "Passwords that never expire stay valid forever if leaked. CIS accepts up to 365 days; 0 (never) fails.",
            "1–365 days", pol is null ? "Unknown" : maxDays == 0 ? "Never expires" : maxDays + " days", pol is null ? ComplianceStatus.Unknown : Check(maxDays is > 0 and <= 365),
            "Run: net accounts /maxpwage:365", (Cis, "1.1.2"), (Nist, "IA-5(1)"), (Csf, "PR.AA-01"));
        CmdFix(c, "Set maximum age to 365 days", "Make local passwords expire after 365 days?", () => ManagementService.NetAccountsAsync("/maxpwage:365"));

        c = Add(ctx, "ACC-04", "Account lockout threshold is 5 or fewer attempts", cat, ComplianceSeverity.High,
            "Without a lockout threshold an attacker can guess passwords indefinitely.",
            "1–5 invalid attempts", pol is null ? "Unknown" : pol.LockoutThreshold == 0 ? "Never locks out" : pol.LockoutThreshold + " attempts", pol is null ? ComplianceStatus.Unknown : Check(pol.LockoutThreshold is > 0 and <= 5),
            "Run: net accounts /lockoutthreshold:5 /lockoutduration:15 /lockoutwindow:15", (Cis, "1.2.2"), (Nist, "AC-7"), (Csf, "PR.AA-03"), (Msb, "Account lockout"));
        CmdFix(c, "Lock out after 5 attempts", "Lock local accounts for 15 minutes after 5 failed sign-ins?", () => ManagementService.NetAccountsAsync("/lockoutthreshold:5 /lockoutduration:15 /lockoutwindow:15"));

        c = Add(ctx, "ACC-05", "Account lockout duration is 15 minutes or more", cat, ComplianceSeverity.Medium,
            "Locked accounts should stay locked long enough to slow down automated guessing.",
            "15 minutes or more (or until unlocked)", pol is null ? "Unknown" : pol.LockoutThreshold == 0 ? "Lockout not enabled" : pol.LockoutDurationSeconds == uint.MaxValue ? "Until an administrator unlocks" : (pol.LockoutDurationSeconds / 60) + " minutes",
            pol is null ? ComplianceStatus.Unknown : pol.LockoutThreshold == 0 ? ComplianceStatus.Fail : Check(pol.LockoutDurationSeconds == uint.MaxValue || pol.LockoutDurationSeconds >= 900),
            "Run: net accounts /lockoutduration:15 /lockoutwindow:15", (Cis, "1.2.1"), (Nist, "AC-7"), (Csf, "PR.AA-03"));
        CmdFix(c, "Set lockout to 15 minutes", "Set the lockout duration and observation window to 15 minutes?", () => ManagementService.NetAccountsAsync("/lockoutthreshold:5 /lockoutduration:15 /lockoutwindow:15"));

        var guest = ctx.Accounts.FirstOrDefault(a => Wmi.Str(a, "SID").EndsWith("-501"));
        var guestDisabled = guest is null ? (bool?)null : Wmi.Bool(guest, "Disabled") == true;
        c = Add(ctx, "ACC-06", "Guest account is disabled", cat, ComplianceSeverity.High,
            "The Guest account allows anonymous, password-less access to the computer.",
            "Disabled", guest is null ? "Not present" : guestDisabled == true ? "Disabled" : "Enabled", guest is null ? ComplianceStatus.NotApplicable : Check(guestDisabled),
            "Disable the Guest account: net user Guest /active:no", (Cis, "2.3.1 (Guest account status)"), (Nist, "AC-2"), (Csf, "PR.AA-01"), (Msb, "Accounts"));
        if (guest is not null) CmdFix(c, "Disable Guest", "Disable the Guest account?", () => ManagementService.RunAsync("net.exe", $"user \"{Wmi.Str(guest, "Name")}\" /active:no", 30));

        var admin = ctx.Accounts.FirstOrDefault(a => Wmi.Str(a, "SID").EndsWith("-500"));
        var adminDisabled = admin is null ? (bool?)null : Wmi.Bool(admin, "Disabled") == true;
        var otherAdmins = LocalGroups.Members("Administrators").Where(m => !string.Equals(m, Wmi.Str(admin, "Name"), StringComparison.OrdinalIgnoreCase)).ToList();
        c = Add(ctx, "ACC-07", "Built-in Administrator account is disabled", cat, ComplianceSeverity.Medium,
            "The well-known Administrator account (RID 500) is a standing target for password attacks and cannot be locked out by default.",
            "Disabled", admin is null ? "Not present" : adminDisabled == true ? "Disabled" : "Enabled", admin is null ? ComplianceStatus.NotApplicable : Check(adminDisabled),
            "Disable the built-in Administrator once another administrator account exists: net user Administrator /active:no",
            (Cis, "2.3.1 (Administrator account status)"), (Nist, "AC-2, AC-6"), (Csf, "PR.AA-05"));
        if (admin is not null && otherAdmins.Count > 0)
            CmdFix(c, "Disable built-in Administrator", $"Disable the built-in Administrator account? Other administrators remain: {string.Join(", ", otherAdmins)}.", () => ManagementService.RunAsync("net.exe", $"user \"{Wmi.Str(admin, "Name")}\" /active:no", 30));

        var lastUser = I(PolSystem, "DontDisplayLastUserName");
        c = Add(ctx, "ACC-08", "Last signed-in user name is not displayed", cat, ComplianceSeverity.Low,
            "Hiding the previous user name on the sign-in screen denies an attacker half of the credential.",
            "Enabled", OnOff(lastUser), Check(lastUser == 1),
            "Policy: Interactive logon: Don't display last signed-in = Enabled", (Cis, "2.3.7.2"), (Nist, "AC-8"), (Csf, "PR.AA-01"));
        RegFix(c, "Hide last user name", "Stop showing the last signed-in user on the sign-in screen?", false, (PolSystem, "DontDisplayLastUserName", 1, RegistryValueKind.DWord));

        var inactivity = I(PolSystem, "InactivityTimeoutSecs");
        c = Add(ctx, "ACC-09", "Machine locks after 15 minutes of inactivity", cat, ComplianceSeverity.Medium,
            "An unattended, unlocked session gives anyone at the keyboard the signed-in user's access.",
            "900 seconds or less (not 0)", inactivity is null ? "Not configured" : inactivity + " seconds", Check(inactivity is > 0 and <= 900),
            "Policy: Interactive logon: Machine inactivity limit = 900 seconds", (Cis, "2.3.7.3"), (Nist, "AC-11"), (Csf, "PR.AA-06"), (Msb, "Interactive logon"));
        RegFix(c, "Lock after 15 minutes", "Lock the screen automatically after 15 minutes of inactivity?", false, (PolSystem, "InactivityTimeoutSecs", 900, RegistryValueKind.DWord));

        var cad = I(PolSystem, "DisableCAD");
        c = Add(ctx, "ACC-10", "Ctrl+Alt+Del is required to sign in", cat, ComplianceSeverity.Low,
            "The secure attention sequence guarantees the sign-in dialog is Windows itself and not a credential-stealing look-alike.",
            "Required (DisableCAD = 0)", cad is null ? "Not configured (Windows default: not required on client)" : cad == 0 ? "Required" : "Not required", Check(cad == 0),
            "Policy: Interactive logon: Do not require CTRL+ALT+DEL = Disabled", (Cis, "2.3.7.1"), (Nist, "IA-2"), (Csf, "PR.AA-01"));
        RegFix(c, "Require Ctrl+Alt+Del", "Require Ctrl+Alt+Del before the sign-in screen?", false, (PolSystem, "DisableCAD", 0, RegistryValueKind.DWord));

        var autoLogon = S(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "AutoAdminLogon") == "1";
        c = Add(ctx, "ACC-11", "Automatic sign-in is disabled", cat, ComplianceSeverity.High,
            "Auto-logon stores a password in the registry and signs in without authentication whenever the PC starts.",
            "Disabled", autoLogon ? "Enabled" : "Disabled", Check(!autoLogon),
            "Set AutoAdminLogon to 0 and remove DefaultPassword under HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon", (Nist, "IA-2"), (Csf, "PR.AA-03"), (Msb, "Winlogon"));
        if (autoLogon) CmdFix(c, "Disable automatic sign-in", "Turn off automatic sign-in and remove the stored password?", () =>
        {
            var r = ManagementService.SetRegistryValue(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "AutoAdminLogon", "0", RegistryValueKind.String);
            if (r.Ok) ManagementService.DeleteRegistryValue(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "DefaultPassword");
            return Task.FromResult(r);
        });

        var admins = LocalGroups.Members("Administrators");
        Add(ctx, "ACC-12", "Local administrators are limited", cat, ComplianceSeverity.Low,
            "Every member of Administrators can disable protections and read all data. Day-to-day accounts should be standard users.",
            "Two or fewer members, none used for daily work", admins.Count + " member(s): " + string.Join(", ", admins), ComplianceStatus.Manual,
            "Review the Administrators group in Users and remove accounts that do not need full control.", (Nist, "AC-6(5)"), (Csf, "PR.AA-05"), (Cis, "Least privilege (guidance)"));
    }

    // ------------------------------------------------------------------ 2. User Account Control
    private static void Uac(Ctx ctx)
    {
        const string cat = "User Account Control";
        var lua = I(PolSystem, "EnableLUA");
        var c = Add(ctx, "UAC-01", "User Account Control is enabled", cat, ComplianceSeverity.High,
            "UAC keeps administrators running with a standard token until elevation is approved, blocking silent privilege abuse.",
            "Enabled", OnOff(lua), Check(lua == 1),
            "Policy: Run all administrators in Admin Approval Mode = Enabled (restart required)", (Cis, "2.3.17.6"), (Nist, "AC-6(2)"), (Csf, "PR.AA-05"), (Msb, "UAC"));
        RegFix(c, "Enable UAC", "Enable User Account Control? A restart is required for it to take effect.", true, (PolSystem, "EnableLUA", 1, RegistryValueKind.DWord));

        var consent = I(PolSystem, "ConsentPromptBehaviorAdmin");
        c = Add(ctx, "UAC-02", "Administrators are prompted on the secure desktop", cat, ComplianceSeverity.Medium,
            "Prompting for consent or credentials on the secure desktop stops malware from clicking through or spoofing the elevation dialog.",
            "Prompt for consent (2) or credentials (1) on the secure desktop", consent switch { null => "Not configured (default 5)", 0 => "Elevate without prompting", 1 => "Prompt for credentials on secure desktop", 2 => "Prompt for consent on secure desktop", 3 => "Prompt for credentials", 4 => "Prompt for consent", 5 => "Prompt for consent for non-Windows binaries", _ => consent.ToString()! },
            Check(consent is 1 or 2),
            "Policy: Behavior of the elevation prompt for administrators in Admin Approval Mode = Prompt for consent on the secure desktop", (Cis, "2.3.17.2"), (Nist, "AC-6"), (Csf, "PR.AA-05"), (Msb, "UAC"));
        RegFix(c, "Prompt for consent on secure desktop", "Always prompt administrators for consent on the secure desktop?", false, (PolSystem, "ConsentPromptBehaviorAdmin", 2, RegistryValueKind.DWord));

        var secureDesktop = I(PolSystem, "PromptOnSecureDesktop");
        c = Add(ctx, "UAC-03", "Elevation prompts switch to the secure desktop", cat, ComplianceSeverity.Medium,
            "The secure desktop isolates the UAC prompt from other applications so it cannot be automated or overlaid.",
            "Enabled", OnOff(secureDesktop), Check(secureDesktop is null or 1),
            "Policy: Switch to the secure desktop when prompting for elevation = Enabled", (Cis, "2.3.17.7"), (Nist, "AC-6"), (Msb, "UAC"));
        RegFix(c, "Use the secure desktop", "Show elevation prompts on the secure desktop?", false, (PolSystem, "PromptOnSecureDesktop", 1, RegistryValueKind.DWord));

        var user = I(PolSystem, "ConsentPromptBehaviorUser");
        c = Add(ctx, "UAC-04", "Standard users cannot elevate by entering credentials", cat, ComplianceSeverity.Low,
            "Automatically denying elevation for standard users prevents credential prompts that train users to type admin passwords into arbitrary dialogs.",
            "Automatically deny (0)", user switch { null => "Not configured (default: prompt for credentials)", 0 => "Automatically deny", 1 => "Prompt for credentials on secure desktop", 3 => "Prompt for credentials", _ => user.ToString()! }, Check(user == 0),
            "Policy: Behavior of the elevation prompt for standard users = Automatically deny elevation requests", (Cis, "2.3.17.3"), (Nist, "AC-6"));
        RegFix(c, "Deny standard-user elevation", "Standard users will no longer be able to elevate by typing an administrator password. Continue?", false, (PolSystem, "ConsentPromptBehaviorUser", 0, RegistryValueKind.DWord));

        var filter = I(PolSystem, "FilterAdministratorToken");
        c = Add(ctx, "UAC-05", "Built-in Administrator runs in Admin Approval Mode", cat, ComplianceSeverity.Medium,
            "By default the built-in Administrator bypasses UAC entirely; this setting makes it behave like any other administrator.",
            "Enabled", OnOff(filter), Check(filter == 1),
            "Policy: Admin Approval Mode for the Built-in Administrator account = Enabled", (Cis, "2.3.17.1"), (Nist, "AC-6"), (Msb, "UAC"));
        RegFix(c, "Enable for built-in Administrator", "Apply Admin Approval Mode to the built-in Administrator account?", true, (PolSystem, "FilterAdministratorToken", 1, RegistryValueKind.DWord));

        var installer = I(PolSystem, "EnableInstallerDetection");
        c = Add(ctx, "UAC-06", "Application installations are detected and prompt for elevation", cat, ComplianceSeverity.Low,
            "Installer detection ensures setup programs cannot run silently under a standard token.",
            "Enabled", OnOff(installer), Check(installer is null or 1),
            "Policy: Detect application installations and prompt for elevation = Enabled", (Cis, "2.3.17.4"), (Nist, "CM-11"));
        RegFix(c, "Enable installer detection", "Detect application installations and prompt for elevation?", false, (PolSystem, "EnableInstallerDetection", 1, RegistryValueKind.DWord));

        var virt = I(PolSystem, "EnableVirtualization");
        c = Add(ctx, "UAC-07", "File and registry write failures are virtualized", cat, ComplianceSeverity.Low,
            "Redirects legacy applications that write to protected locations instead of failing or requiring elevation.",
            "Enabled", OnOff(virt), Check(virt is null or 1),
            "Policy: Virtualize file and registry write failures to per-user locations = Enabled", (Cis, "2.3.17.8"), (Nist, "CM-7"));
        RegFix(c, "Enable virtualization", "Virtualize write failures to per-user locations?", false, (PolSystem, "EnableVirtualization", 1, RegistryValueKind.DWord));
    }

    // ------------------------------------------------------------------ 3. Firewall
    private static void Firewall(Ctx ctx)
    {
        const string cat = "Firewall";
        var profiles = new (string name, string key, string netsh, string cis)[] { ("Domain", "DomainProfile", "domainprofile", "9.1.1"), ("Private", "StandardProfile", "privateprofile", "9.2.1"), ("Public", "PublicProfile", "publicprofile", "9.3.1") };
        var n = 1;
        foreach (var (name, key, netsh, cis) in profiles)
        {
            var policy = I($@"SOFTWARE\Policies\Microsoft\WindowsFirewall\{key}", "EnableFirewall");
            var local = I($@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\{key}", "EnableFirewall");
            var enabled = (policy ?? local) switch { 1 => true, 0 => false, _ => (bool?)null };
            var c = Add(ctx, $"FW-0{n}", $"Windows Firewall is on for the {name} profile", cat, ComplianceSeverity.High,
                "The host firewall is the last line of defence against inbound network attacks and lateral movement.",
                "On", enabled is null ? "Unknown" : enabled.Value ? "On" : "Off", Check(enabled),
                $"Run: netsh advfirewall set {netsh} state on", (Cis, cis), (Nist, "SC-7"), (Csf, "PR.IR-01"), (Msb, "Firewall"));
            var captured = netsh;
            CmdFix(c, $"Turn on {name} profile", $"Turn on Windows Firewall for the {name} profile?", () => ManagementService.NetshFirewallAsync($"set {captured} state on"));
            n++;
        }

        var inbound = I(@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\PublicProfile", "DefaultInboundAction")
                      ?? I(@"SOFTWARE\Policies\Microsoft\WindowsFirewall\PublicProfile", "DefaultInboundAction");
        var cb = Add(ctx, "FW-04", "Public profile blocks inbound connections by default", cat, ComplianceSeverity.High,
            "On untrusted networks every unsolicited inbound connection should be dropped unless a rule explicitly allows it.",
            "Block (default)", inbound switch { null => "Block (Windows default)", 1 => "Block", 0 => "Allow", _ => inbound.ToString()! }, Check(inbound is null or 1),
            "Run: netsh advfirewall set publicprofile firewallpolicy blockinbound,allowoutbound", (Cis, "9.3.2"), (Nist, "SC-7(5)"), (Csf, "PR.IR-01"), (Msb, "Firewall"));
        CmdFix(cb, "Block inbound on Public", "Block unsolicited inbound connections on the Public profile?", () => ManagementService.NetshFirewallAsync("set publicprofile firewallpolicy blockinbound,allowoutbound"));

        var log = I(@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\PublicProfile\Logging", "LogDroppedPackets")
                  ?? I(@"SOFTWARE\Policies\Microsoft\WindowsFirewall\PublicProfile\Logging", "LogDroppedPackets");
        var cl = Add(ctx, "FW-05", "Public profile logs dropped packets", cat, ComplianceSeverity.Low,
            "Firewall logs are often the only record of a scan or attack against the device.",
            "Enabled", OnOff(log), Check(log == 1),
            "Run: netsh advfirewall set publicprofile logging droppedconnections enable", (Cis, "9.3.7"), (Nist, "AU-12"), (Csf, "DE.CM-01"));
        CmdFix(cl, "Log dropped packets", "Log dropped packets for the Public profile?", () => ManagementService.NetshFirewallAsync("set publicprofile logging droppedconnections enable"));
    }

    // ------------------------------------------------------------------ 4. Malware protection
    private static void Malware(Ctx ctx)
    {
        const string cat = "Malware protection";
        var d = ctx.Defender;
        var pref = ctx.MpPref;

        var rtp = Wmi.Bool(d, "RealTimeProtectionEnabled");
        var c = Add(ctx, "AV-01", "Real-time antimalware protection is on", cat, ComplianceSeverity.High,
            "Real-time scanning stops known malware before it executes.",
            "Enabled", d is null ? "Defender status unavailable" : Fmt.EnabledDisabled(rtp), d is null ? ComplianceStatus.Unknown : Check(rtp),
            "Turn on real-time protection in Windows Security, or: Set-MpPreference -DisableRealtimeMonitoring $false", (Cis, "18 · Turn off real-time protection = Disabled"), (Nist, "SI-3"), (Csf, "DE.CM-09"), (Msb, "Defender Antivirus"));
        CmdFix(c, "Turn on real-time protection", "Enable Microsoft Defender real-time protection?", () => ManagementService.RunPowerShellAsync("Set-MpPreference -DisableRealtimeMonitoring $false; 'Real-time protection enabled.'"));

        var sigAge = Wmi.Int(d, "AntivirusSignatureAge");
        c = Add(ctx, "AV-02", "Antimalware definitions are current", cat, ComplianceSeverity.High,
            "Out-of-date definitions miss recent threats.",
            "Updated within 7 days", d is null ? "Unknown" : sigAge + " day(s) old", d is null ? ComplianceStatus.Unknown : Check(sigAge <= 7),
            "Run: Update-MpSignature", (Nist, "SI-3(2)"), (Csf, "DE.CM-09"), (Msb, "Defender Antivirus"));
        CmdFix(c, "Update definitions now", "Download the latest Microsoft Defender definitions?", () => ManagementService.RunPowerShellAsync("Update-MpSignature; 'Definitions updated.'"));

        var tamper = Wmi.Bool(d, "IsTamperProtected");
        Add(ctx, "AV-03", "Tamper protection is on", cat, ComplianceSeverity.Medium,
            "Prevents malware and scripts from turning Defender off or changing its settings.",
            "Enabled", d is null ? "Unknown" : Fmt.EnabledDisabled(tamper), d is null ? ComplianceStatus.Unknown : Check(tamper),
            "Windows Security > Virus & threat protection > Manage settings > Tamper Protection (cannot be set by script).", (Nist, "SI-3, CM-6"), (Csf, "PR.PS-01"), (Msb, "Defender Antivirus"))
            .LearnMoreUrl = "windowsdefender://threatsettings";

        var maps = Wmi.Int(pref, "MAPSReporting");
        c = Add(ctx, "AV-04", "Cloud-delivered protection is enabled", cat, ComplianceSeverity.Medium,
            "Cloud protection blocks new threats within seconds of Microsoft seeing them, long before a definition update.",
            "Advanced (2)", pref is null ? "Preferences unavailable" : maps switch { 0 => "Disabled", 1 => "Basic", 2 => "Advanced", _ => maps.ToString() }, pref is null ? ComplianceStatus.Unknown : Check(maps == 2),
            "Run: Set-MpPreference -MAPSReporting Advanced", (Cis, "18 · Join Microsoft MAPS = Advanced"), (Nist, "SI-3"), (Csf, "DE.CM-09"), (Msb, "Defender Antivirus"));
        CmdFix(c, "Enable cloud protection", "Enable Microsoft Defender cloud-delivered protection (Advanced MAPS)?", () => ManagementService.RunPowerShellAsync("Set-MpPreference -MAPSReporting Advanced; Set-MpPreference -SubmitSamplesConsent SendSafeSamples; 'Cloud protection enabled.'"));

        var pua = Wmi.Int(pref, "PUAProtection");
        c = Add(ctx, "AV-05", "Potentially unwanted application protection is on", cat, ComplianceSeverity.Medium,
            "Blocks adware, bundlers and crypto-miners that are not classed as malware but degrade security.",
            "Enabled (1)", pref is null ? "Unknown" : pua switch { 0 => "Disabled", 1 => "Enabled", 2 => "Audit", _ => pua.ToString() }, pref is null ? ComplianceStatus.Unknown : Check(pua == 1),
            "Run: Set-MpPreference -PUAProtection Enabled", (Cis, "18 · Configure detection for potentially unwanted applications = Block"), (Nist, "SI-3"), (Csf, "DE.CM-09"), (Msb, "Defender Antivirus"));
        CmdFix(c, "Block unwanted apps", "Block potentially unwanted applications?", () => ManagementService.RunPowerShellAsync("Set-MpPreference -PUAProtection Enabled; 'PUA protection enabled.'"));

        var np = Wmi.Int(pref, "EnableNetworkProtection");
        c = Add(ctx, "AV-06", "Network protection blocks malicious destinations", cat, ComplianceSeverity.Medium,
            "Network protection stops applications from reaching known phishing, exploit and command-and-control hosts.",
            "Block (1)", pref is null ? "Unknown" : np switch { 0 => "Disabled", 1 => "Block", 2 => "Audit", _ => np.ToString() }, pref is null ? ComplianceStatus.Unknown : Check(np == 1),
            "Run: Set-MpPreference -EnableNetworkProtection Enabled", (Cis, "18 · Prevent users and apps from accessing dangerous websites = Block"), (Nist, "SC-7, SI-3"), (Csf, "PR.PS-05"), (Msb, "Exploit Guard"));
        CmdFix(c, "Enable network protection", "Turn on Defender network protection in block mode?", () => ManagementService.RunPowerShellAsync("Set-MpPreference -EnableNetworkProtection Enabled; 'Network protection enabled.'"));

        var ssPolicy = I(@"SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen");
        var ssLocal = S(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled");
        var ssOn = ssPolicy == 1 || (ssPolicy is null && ssLocal is "Warn" or "Block" or "RequireAdmin" or "Prompt");
        c = Add(ctx, "AV-07", "SmartScreen checks apps and files", cat, ComplianceSeverity.Medium,
            "SmartScreen warns before running unrecognised downloads and blocks known malicious files.",
            "Warn or Block", ssPolicy == 1 ? "Enabled by policy" : ssPolicy == 0 ? "Disabled by policy" : ssLocal ?? "Not configured (default: Warn)", Check(ssOn || (ssPolicy is null && ssLocal is null)),
            "Windows Security > App & browser control > Check apps and files = Warn", (Cis, "18 · Configure Windows Defender SmartScreen = Warn and prevent bypass"), (Nist, "SI-3, SI-4"), (Csf, "PR.PS-05"), (Msb, "SmartScreen"));
        RegFix(c, "Turn on SmartScreen", "Enable SmartScreen for apps and files?", false, (@"SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen", 1, RegistryValueKind.DWord), (@"SOFTWARE\Policies\Microsoft\Windows\System", "ShellSmartScreenLevel", "Warn", RegistryValueKind.String));

        var asrActions = Wmi.Str(pref, "AttackSurfaceReductionRules_Actions");
        var asrCount = asrActions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Count(a => a == "1");
        Add(ctx, "AV-08", "Attack surface reduction rules are configured", cat, ComplianceSeverity.Medium,
            "ASR rules block common malware techniques such as Office macros launching child processes or credential theft from LSASS.",
            "Rules configured in block mode", pref is null ? "Unknown" : asrCount == 0 ? "No rules in block mode" : asrCount + " rule(s) in block mode", pref is null ? ComplianceStatus.Unknown : Check(asrCount > 0),
            "Configure ASR rules via Intune or: Set-MpPreference -AttackSurfaceReductionRules_Ids <GUID> -AttackSurfaceReductionRules_Actions Enabled. Test in audit mode first.",
            (Cis, "18 · Configure Attack Surface Reduction rules = Enabled"), (Nist, "SI-3, CM-7"), (Csf, "PR.PS-05"), (Msb, "Exploit Guard"))
            .LearnMoreUrl = "https://learn.microsoft.com/defender-endpoint/attack-surface-reduction-rules-reference";
    }

    // ------------------------------------------------------------------ 5. Platform & encryption
    private static void Platform(Ctx ctx)
    {
        const string cat = "Platform and encryption";
        var systemDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
        string? osBl = ctx.BitLocker.TryGetValue(systemDrive, out var v) ? v : null;
        var c = Add(ctx, "ENC-01", "System drive is encrypted with BitLocker", cat, ComplianceSeverity.High,
            "Full-volume encryption protects data on a lost or stolen device and is required by every data-protection regime.",
            "Protection on", ctx.BitLocker.Count == 0 ? (ctx.Profile.IsElevated ? "BitLocker not available" : "Requires administrator rights to read") : osBl ?? "Not encrypted",
            ctx.BitLocker.Count == 0 ? ComplianceStatus.Unknown : Check(osBl?.StartsWith("On") == true),
            "Turn on BitLocker for the system drive (Control Panel > BitLocker Drive Encryption) and back up the recovery key.", (Cis, "18 · BitLocker: Operating system drives"), (Nist, "SC-28(1)"), (Csf, "PR.DS-01"), (Msb, "BitLocker"));
        c.LearnMoreUrl = "control.exe|/name Microsoft.BitLockerDriveEncryption";

        Add(ctx, "ENC-02", "TPM 2.0 is present and enabled", cat, ComplianceSeverity.Medium,
            "The TPM anchors BitLocker keys, Windows Hello and measured boot in hardware.",
            "TPM 2.0 enabled", ctx.TpmReady is null ? "Requires administrator rights to read" : ctx.TpmReady == false ? "Not present or disabled" : "Present, specification " + ctx.TpmSpec,
            ctx.TpmReady is null ? ComplianceStatus.Unknown : Check(ctx.TpmReady == true && ctx.TpmSpec.StartsWith("2")),
            "Enable the TPM (fTPM / PTT) in firmware setup.", (Nist, "SC-12, SI-7"), (Csf, "PR.PS-01"), (Msb, "Hardware requirements"));

        var secureBoot = I(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled");
        Add(ctx, "ENC-03", "Secure Boot is enabled", cat, ComplianceSeverity.High,
            "Secure Boot stops rootkits and unsigned boot loaders from running before Windows starts.",
            "Enabled", secureBoot switch { 1 => "Enabled", 0 => "Disabled", _ => "Not supported / legacy BIOS" }, secureBoot is null ? ComplianceStatus.Manual : Check(secureBoot == 1),
            "Enable Secure Boot in UEFI firmware setup (requires GPT / UEFI boot mode).", (Nist, "SI-7(9)"), (Csf, "PR.PS-01"), (Msb, "Secure Boot"));

        var dg = ctx.DeviceGuard;
        var running = Wmi.Str(dg, "SecurityServicesRunning").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
        var vbs = Wmi.Int(dg, "VirtualizationBasedSecurityStatus");
        Add(ctx, "ENC-04", "Virtualization-based security is running", cat, ComplianceSeverity.Medium,
            "VBS isolates secrets and kernel integrity checks in a hypervisor-protected container.",
            "Running", dg is null ? "Unknown" : vbs switch { 2 => "Running", 1 => "Enabled, not running", _ => "Not enabled" }, dg is null ? ComplianceStatus.Unknown : Check(vbs == 2),
            "Policy: Turn On Virtualization Based Security = Enabled (requires UEFI, Secure Boot and virtualization extensions).", (Cis, "18 · Turn On Virtualization Based Security"), (Nist, "SI-7, SC-39"), (Csf, "PR.PS-01"), (Msb, "Device Guard"));

        var hvci = running.Contains("2");
        c = Add(ctx, "ENC-05", "Memory integrity (HVCI) is enabled", cat, ComplianceSeverity.Medium,
            "Hypervisor-enforced code integrity blocks unsigned or vulnerable kernel drivers from loading.",
            "Running", dg is null ? "Unknown" : hvci ? "Running" : "Off", dg is null ? ComplianceStatus.Unknown : Check(hvci),
            "Windows Security > Device security > Core isolation > Memory integrity = On (restart required; incompatible drivers must be updated first).", (Cis, "18 · Virtualization Based Protection of Code Integrity = Enabled with UEFI lock"), (Nist, "SI-7"), (Csf, "PR.PS-01"), (Msb, "Device Guard"));
        RegFix(c, "Enable memory integrity", "Enable memory integrity (HVCI)? Windows will check driver compatibility at the next restart; unsigned or incompatible drivers can prevent it from turning on.", true,
            (@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", 1, RegistryValueKind.DWord),
            (@"SYSTEM\CurrentControlSet\Control\DeviceGuard", "EnableVirtualizationBasedSecurity", 1, RegistryValueKind.DWord));

        var credGuard = running.Contains("1");
        c = Add(ctx, "ENC-06", "Credential Guard is running", cat, ComplianceSeverity.Medium,
            "Credential Guard keeps NTLM hashes and Kerberos tickets out of reach of tools like Mimikatz.",
            "Running", dg is null ? "Unknown" : credGuard ? "Running" : "Off", dg is null ? ComplianceStatus.Unknown : Check(credGuard),
            "Policy: Credential Guard Configuration = Enabled with UEFI lock (restart required).", (Cis, "18 · Credential Guard Configuration = Enabled"), (Nist, "IA-5(7), SC-39"), (Csf, "PR.AA-01"), (Msb, "Device Guard"));
        RegFix(c, "Enable Credential Guard", "Enable Credential Guard? A restart is required. Some legacy authentication scenarios (NTLMv1, unconstrained delegation) will stop working.", true,
            (Lsa, "LsaCfgFlags", 1, RegistryValueKind.DWord),
            (@"SYSTEM\CurrentControlSet\Control\DeviceGuard", "EnableVirtualizationBasedSecurity", 1, RegistryValueKind.DWord));

        var ppl = I(Lsa, "RunAsPPL");
        c = Add(ctx, "ENC-07", "LSA runs as a protected process", cat, ComplianceSeverity.Medium,
            "LSA protection stops non-protected processes from injecting into or dumping the memory of lsass.exe.",
            "Enabled (1 or 2)", ppl is 1 or 2 ? "Enabled" : "Not configured", Check(ppl is 1 or 2),
            "Set HKLM\\SYSTEM\\CurrentControlSet\\Control\\Lsa\\RunAsPPL = 1 (restart required).", (Cis, "18 · Configures LSASS to run as a protected process = Enabled with UEFI Lock"), (Nist, "SC-39, IA-5"), (Csf, "PR.AA-01"), (Msb, "LSA"));
        RegFix(c, "Enable LSA protection", "Run LSA as a protected process? A restart is required.", true, (Lsa, "RunAsPPL", 1, RegistryValueKind.DWord));

        var wdigest = I(@"SYSTEM\CurrentControlSet\Control\SecurityProviders\WDigest", "UseLogonCredential");
        c = Add(ctx, "ENC-08", "WDigest credential caching is disabled", cat, ComplianceSeverity.High,
            "When enabled, WDigest keeps clear-text passwords in memory where credential-dumping tools can read them.",
            "Disabled (0)", wdigest is null ? "Not configured (default: disabled)" : wdigest == 0 ? "Disabled" : "Enabled", Check(wdigest is null or 0),
            "Set HKLM\\SYSTEM\\CurrentControlSet\\Control\\SecurityProviders\\WDigest\\UseLogonCredential = 0", (Cis, "18 · WDigest Authentication = Disabled"), (Nist, "IA-5(7)"), (Csf, "PR.AA-01"), (Msb, "MS Security Guide"));
        RegFix(c, "Disable WDigest caching", "Disable WDigest clear-text credential caching?", false, (@"SYSTEM\CurrentControlSet\Control\SecurityProviders\WDigest", "UseLogonCredential", 0, RegistryValueKind.DWord));
    }

    // ------------------------------------------------------------------ 6. Network & protocols
    private static void Network(Ctx ctx)
    {
        const string cat = "Network and protocols";
        string Feature(string name)
        {
            var f = ctx.Features.FirstOrDefault(x => Wmi.Str(x, "Name") == name);
            if (f is null) return ctx.Features.Count > 0 ? "Absent" : "Unknown";
            return Wmi.Int(f, "InstallState") switch { 1 => "Enabled", 2 => "Disabled", 3 => "Absent", _ => "Unknown" };
        }

        var smb1 = Feature("SMB1Protocol");
        var smb1Server = I(@"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "SMB1");
        var c = Add(ctx, "NET-01", "SMBv1 is removed", cat, ComplianceSeverity.High,
            "SMBv1 is the protocol exploited by WannaCry and NotPetya; it has no place on a modern network.",
            "Disabled or absent", smb1 == "Unknown" ? (smb1Server == 0 ? "Server disabled" : "Unknown") : smb1, smb1 == "Unknown" && smb1Server is null ? ComplianceStatus.Unknown : Check(smb1 is "Disabled" or "Absent" || smb1Server == 0),
            "Run: Disable-WindowsOptionalFeature -Online -FeatureName SMB1Protocol", (Cis, "18 · Configure SMB v1 server = Disabled"), (Nist, "CM-7(1), SC-8"), (Csf, "PR.PS-01"), (Msb, "MS Security Guide"));
        CmdFix(c, "Remove SMBv1", "Remove the SMBv1 feature? Very old devices (Windows XP era NAS, printers) that rely on it will stop connecting.", () => ManagementService.DisableOptionalFeatureAsync("SMB1Protocol"), restart: true);

        var clientSign = I(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "RequireSecuritySignature");
        c = Add(ctx, "NET-02", "SMB client requires signing", cat, ComplianceSeverity.Medium,
            "SMB signing prevents relay and man-in-the-middle attacks on file-sharing traffic.",
            "Always (1)", OnOff(clientSign), Check(clientSign == 1),
            "Policy: Microsoft network client: Digitally sign communications (always) = Enabled", (Cis, "2.3.8.1"), (Nist, "SC-8(1)"), (Csf, "PR.DS-02"), (Msb, "SMB"));
        RegFix(c, "Require client signing", "Require SMB signing for outgoing connections? Servers that cannot sign will be unreachable.", false, (@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "RequireSecuritySignature", 1, RegistryValueKind.DWord));

        var serverSign = I(@"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "RequireSecuritySignature");
        c = Add(ctx, "NET-03", "SMB server requires signing", cat, ComplianceSeverity.Medium,
            "Protects shares hosted on this device from relay attacks.",
            "Always (1)", OnOff(serverSign), Check(serverSign == 1),
            "Policy: Microsoft network server: Digitally sign communications (always) = Enabled", (Cis, "2.3.9.2"), (Nist, "SC-8(1)"), (Csf, "PR.DS-02"), (Msb, "SMB"));
        RegFix(c, "Require server signing", "Require SMB signing for incoming connections to this device's shares?", false, (@"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "RequireSecuritySignature", 1, RegistryValueKind.DWord));

        var guestAuth = I(@"SOFTWARE\Policies\Microsoft\Windows\LanmanWorkstation", "AllowInsecureGuestAuth");
        var guestDefaultOff = ctx.Build >= 26100;
        c = Add(ctx, "NET-04", "Insecure guest logons to SMB shares are disabled", cat, ComplianceSeverity.Medium,
            "Guest access to shares has no authentication and no protection against tampering.",
            "Disabled (0)", guestAuth is null ? (guestDefaultOff ? "Not configured (default: disabled on this build)" : "Not configured (default: allowed)") : guestAuth == 0 ? "Disabled" : "Enabled", Check(guestAuth == 0 || (guestAuth is null && guestDefaultOff)),
            "Policy: Enable insecure guest logons = Disabled", (Cis, "18 · Enable insecure guest logons = Disabled"), (Nist, "IA-2, AC-3"), (Csf, "PR.AA-03"), (Msb, "Lanman Workstation"));
        RegFix(c, "Disable insecure guest logons", "Block guest (unauthenticated) access to SMB shares?", false, (@"SOFTWARE\Policies\Microsoft\Windows\LanmanWorkstation", "AllowInsecureGuestAuth", 0, RegistryValueKind.DWord));

        var llmnr = I(@"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient", "EnableMulticast");
        c = Add(ctx, "NET-05", "LLMNR name resolution is disabled", cat, ComplianceSeverity.Medium,
            "LLMNR lets any host on the LAN answer name lookups and is a standard way to capture credential hashes.",
            "Disabled (0)", llmnr is null ? "Not configured (default: enabled)" : llmnr == 0 ? "Disabled" : "Enabled", Check(llmnr == 0),
            "Policy: Turn off multicast name resolution = Enabled", (Cis, "18 · Turn off multicast name resolution = Enabled"), (Nist, "CM-7, SC-20"), (Csf, "PR.PS-01"), (Msb, "DNS Client"));
        RegFix(c, "Disable LLMNR", "Turn off multicast (LLMNR) name resolution?", false, (@"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient", "EnableMulticast", 0, RegistryValueKind.DWord));

        var anonSam = I(Lsa, "RestrictAnonymousSAM");
        c = Add(ctx, "NET-06", "Anonymous enumeration of SAM accounts is blocked", cat, ComplianceSeverity.Medium,
            "Stops unauthenticated users from listing the local accounts on this device.",
            "Enabled (1)", anonSam is null ? "Not configured (default: enabled)" : OnOff(anonSam), Check(anonSam is null or 1),
            "Policy: Network access: Do not allow anonymous enumeration of SAM accounts = Enabled", (Cis, "2.3.10.2"), (Nist, "AC-3, AC-14"), (Csf, "PR.AA-03"), (Msb, "Network access"));
        RegFix(c, "Block anonymous SAM enumeration", "Block anonymous enumeration of local accounts?", false, (Lsa, "RestrictAnonymousSAM", 1, RegistryValueKind.DWord));

        var anon = I(Lsa, "RestrictAnonymous");
        c = Add(ctx, "NET-07", "Anonymous enumeration of accounts and shares is blocked", cat, ComplianceSeverity.Medium,
            "Blocks null-session listing of shares and accounts, a classic reconnaissance step.",
            "Enabled (1)", OnOff(anon), Check(anon == 1),
            "Policy: Network access: Do not allow anonymous enumeration of SAM accounts and shares = Enabled", (Cis, "2.3.10.3"), (Nist, "AC-3, AC-14"), (Csf, "PR.AA-03"), (Msb, "Network access"));
        RegFix(c, "Block anonymous enumeration", "Block anonymous enumeration of accounts and shares?", false, (Lsa, "RestrictAnonymous", 1, RegistryValueKind.DWord));

        var lm = I(Lsa, "LmCompatibilityLevel");
        c = Add(ctx, "NET-08", "Only NTLMv2 is sent and LM/NTLM are refused", cat, ComplianceSeverity.Medium,
            "LM and NTLMv1 responses can be cracked or relayed trivially; level 5 sends NTLMv2 only and refuses the legacy protocols.",
            "Send NTLMv2 response only, refuse LM & NTLM (5)", lm is null ? "Not configured (default 3: NTLMv2 only)" : "Level " + lm, Check(lm == 5),
            "Policy: Network security: LAN Manager authentication level = Send NTLMv2 response only. Refuse LM & NTLM", (Cis, "2.3.11.7"), (Nist, "IA-5(1), SC-8"), (Csf, "PR.AA-01"), (Msb, "Network security"));
        RegFix(c, "Set NTLMv2 only (level 5)", "Refuse LM and NTLMv1 authentication? Very old devices that only speak NTLMv1 will fail to authenticate.", false, (Lsa, "LmCompatibilityLevel", 5, RegistryValueKind.DWord));

        var noLm = I(Lsa, "NoLMHash");
        c = Add(ctx, "NET-09", "LAN Manager password hashes are not stored", cat, ComplianceSeverity.Medium,
            "LM hashes are weak enough to be cracked in minutes.",
            "Enabled (1)", noLm is null ? "Not configured (default: enabled)" : OnOff(noLm), Check(noLm is null or 1),
            "Policy: Network security: Do not store LAN Manager hash value on next password change = Enabled", (Cis, "2.3.11.5"), (Nist, "IA-5(1)"), (Csf, "PR.AA-01"), (Msb, "Network security"));
        RegFix(c, "Stop storing LM hashes", "Stop storing LAN Manager hashes?", false, (Lsa, "NoLMHash", 1, RegistryValueKind.DWord));

        var rdpDenied = I(@"SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections");
        var nla = I(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp", "UserAuthentication");
        var rdpOn = rdpDenied == 0;
        c = Add(ctx, "NET-10", "Remote Desktop requires Network Level Authentication", cat, ComplianceSeverity.High,
            "NLA authenticates the user before a session is created, blocking pre-auth exploits such as BlueKeep.",
            "Required when Remote Desktop is enabled", !rdpOn ? "Remote Desktop is disabled" : nla == 1 ? "Required" : "Not required", !rdpOn ? ComplianceStatus.NotApplicable : Check(nla == 1),
            "Policy: Require user authentication for remote connections by using Network Level Authentication = Enabled", (Cis, "18 · Require user authentication for remote connections (NLA) = Enabled"), (Nist, "AC-17, IA-2"), (Csf, "PR.AA-03"), (Msb, "Remote Desktop"));
        if (rdpOn) RegFix(c, "Require NLA", "Require Network Level Authentication for Remote Desktop?", false, (@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp", "UserAuthentication", 1, RegistryValueKind.DWord));

        var rr = Wmi.First("SELECT StartMode, State FROM Win32_Service WHERE Name = 'RemoteRegistry'");
        var rrMode = Wmi.Str(rr, "StartMode");
        c = Add(ctx, "NET-11", "Remote Registry service is disabled", cat, ComplianceSeverity.Low,
            "Remote Registry lets remote users read and change the registry over the network; it should be off on workstations.",
            "Disabled", rr is null ? "Not installed" : rrMode + (Wmi.Str(rr, "State") == "Running" ? " (running)" : ""), rr is null ? ComplianceStatus.NotApplicable : Check(rrMode == "Disabled"),
            "Set the Remote Registry service startup type to Disabled.", (Cis, "5 · Remote Registry (RemoteRegistry) = Disabled"), (Nist, "CM-7"), (Csf, "PR.PS-01"), (Msb, "Services"));
        if (rr is not null) CmdFix(c, "Disable Remote Registry", "Stop and disable the Remote Registry service?", async () =>
        {
            await ManagementService.ControlServiceAsync("RemoteRegistry", "stop");
            return await ManagementService.SetServiceStartModeAsync("RemoteRegistry", "Disabled");
        });

        var autorunTypes = I(PolExplorer, "NoDriveTypeAutoRun");
        var noAutorun = I(PolExplorer, "NoAutorun");
        c = Add(ctx, "NET-12", "AutoPlay and AutoRun are disabled", cat, ComplianceSeverity.Medium,
            "AutoRun lets removable media launch code the moment it is inserted.",
            "NoDriveTypeAutoRun = 255 and NoAutorun = 1", $"NoDriveTypeAutoRun = {(autorunTypes?.ToString() ?? "not set")}, NoAutorun = {(noAutorun?.ToString() ?? "not set")}", Check(autorunTypes == 255 && noAutorun == 1),
            "Policy: Turn off Autoplay = Enabled (All drives); Set the default behavior for AutoRun = Do not execute any autorun commands", (Cis, "18 · Turn off Autoplay = Enabled: All drives"), (Nist, "CM-7, MP-7"), (Csf, "PR.PS-01"), (Msb, "AutoPlay"));
        RegFix(c, "Disable AutoPlay", "Turn off AutoPlay and AutoRun for all drives?", false, (PolExplorer, "NoDriveTypeAutoRun", 255, RegistryValueKind.DWord), (PolExplorer, "NoAutorun", 1, RegistryValueKind.DWord));

        var telnet = Feature("TelnetClient");
        c = Add(ctx, "NET-13", "Telnet client is not installed", cat, ComplianceSeverity.Low,
            "Telnet sends credentials in clear text and is unnecessary on a modern workstation.",
            "Absent or disabled", telnet, telnet == "Unknown" ? ComplianceStatus.Unknown : Check(telnet is "Absent" or "Disabled"),
            "Run: Disable-WindowsOptionalFeature -Online -FeatureName TelnetClient", (Nist, "CM-7(1)"), (Csf, "PR.PS-01"), (Cis, "Reduce attack surface (guidance)"));
        if (telnet == "Enabled") CmdFix(c, "Remove Telnet client", "Remove the Telnet client feature?", () => ManagementService.DisableOptionalFeatureAsync("TelnetClient"));
    }

    // ------------------------------------------------------------------ 7. Logging & monitoring
    private static void Logging(Ctx ctx)
    {
        const string cat = "Logging and monitoring";
        var sbl = I(@"SOFTWARE\Policies\Microsoft\Windows\PowerShell\ScriptBlockLogging", "EnableScriptBlockLogging");
        var c = Add(ctx, "LOG-01", "PowerShell script block logging is enabled", cat, ComplianceSeverity.Medium,
            "Records the content of every PowerShell script block, the primary evidence trail for fileless attacks.",
            "Enabled", OnOff(sbl), Check(sbl == 1),
            "Policy: Turn on PowerShell Script Block Logging = Enabled", (Cis, "18 · Turn on PowerShell Script Block Logging = Enabled"), (Nist, "AU-2, AU-12"), (Csf, "DE.CM-09"), (Msb, "PowerShell"));
        RegFix(c, "Enable script block logging", "Log PowerShell script blocks to the event log?", false, (@"SOFTWARE\Policies\Microsoft\Windows\PowerShell\ScriptBlockLogging", "EnableScriptBlockLogging", 1, RegistryValueKind.DWord));

        var psv2Root = ctx.Features.FirstOrDefault(x => Wmi.Str(x, "Name") == "MicrosoftWindowsPowerShellV2Root");
        var psv2 = ctx.Features.FirstOrDefault(x => Wmi.Str(x, "Name") == "MicrosoftWindowsPowerShellV2");
        var psv2State = (psv2 ?? psv2Root) is null ? (ctx.Features.Count > 0 ? "Absent" : "Unknown") : Wmi.Int(psv2 ?? psv2Root, "InstallState") switch { 1 => "Enabled", 2 => "Disabled", 3 => "Absent", _ => "Unknown" };
        c = Add(ctx, "LOG-02", "PowerShell 2.0 engine is removed", cat, ComplianceSeverity.Medium,
            "The legacy 2.0 engine bypasses script block logging, AMSI and constrained language mode.",
            "Disabled or absent", psv2State, psv2State == "Unknown" ? ComplianceStatus.Unknown : Check(psv2State is "Disabled" or "Absent"),
            "Run: Disable-WindowsOptionalFeature -Online -FeatureName MicrosoftWindowsPowerShellV2Root", (Nist, "CM-7(1), AU-12"), (Csf, "PR.PS-01"), (Msb, "Attack surface"));
        if (psv2State == "Enabled") CmdFix(c, "Remove PowerShell 2.0", "Remove the PowerShell 2.0 engine?", () => ManagementService.DisableOptionalFeatureAsync("MicrosoftWindowsPowerShellV2Root"));

        var secPolicy = I(@"SOFTWARE\Policies\Microsoft\Windows\EventLog\Security", "MaxSize");
        var secLocal = I(@"SYSTEM\CurrentControlSet\Services\EventLog\Security", "MaxSize");
        var secKb = secPolicy ?? (secLocal is null ? 20480 : secLocal.Value / 1024);
        c = Add(ctx, "LOG-03", "Security event log holds at least 192 MB", cat, ComplianceSeverity.Low,
            "A small security log wraps within hours on a busy machine, destroying evidence before anyone looks.",
            "196,608 KB or more", secKb.ToString("N0") + " KB", Check(secKb >= 196608),
            "Policy: Event Log Service > Security > Specify the maximum log file size (KB) = 196608", (Cis, "18 · Security: Specify the maximum log file size (KB) = 196,608 or greater"), (Nist, "AU-4"), (Csf, "DE.CM-09"), (Msb, "Event Log"));
        RegFix(c, "Set security log to 192 MB", "Raise the Security event log maximum size to 196,608 KB?", false, (@"SOFTWARE\Policies\Microsoft\Windows\EventLog\Security", "MaxSize", 196608, RegistryValueKind.DWord));

        var cmdline = I(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System\Audit", "ProcessCreationIncludeCmdLine_Enabled");
        c = Add(ctx, "LOG-04", "Process creation events include the command line", cat, ComplianceSeverity.Medium,
            "Without the command line, process-creation audit events (4688) show only the executable name, hiding what was actually run.",
            "Enabled", OnOff(cmdline), Check(cmdline == 1),
            "Policy: Include command line in process creation events = Enabled (plus audit of process creation)", (Cis, "18 · Include command line in process creation events = Enabled"), (Nist, "AU-3(1)"), (Csf, "DE.CM-09"), (Msb, "Audit"));
        RegFix(c, "Include command line in audit events", "Include the full command line in process creation audit events?", false, (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System\Audit", "ProcessCreationIncludeCmdLine_Enabled", 1, RegistryValueKind.DWord));
    }

    // ------------------------------------------------------------------ 8. Updates & maintenance
    private static void Updates(Ctx ctx)
    {
        const string cat = "Updates and maintenance";
        var noAuto = I(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate");
        var au = I(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "AUOptions");
        var c = Add(ctx, "UPD-01", "Automatic updates are not disabled", cat, ComplianceSeverity.High,
            "Devices that do not receive updates automatically fall behind on security patches within weeks.",
            "Automatic updates enabled", noAuto == 1 ? "Disabled by policy" : au == 1 ? "Never check for updates (policy)" : "Enabled", Check(noAuto != 1 && au != 1),
            "Policy: Configure Automatic Updates = Enabled (option 4) or Not Configured", (Cis, "18 · Configure Automatic Updates = Enabled"), (Nist, "SI-2"), (Csf, "PR.PS-02"), (Msb, "Windows Update"));
        if (noAuto == 1 || au == 1) CmdFix(c, "Re-enable automatic updates", "Remove the policy that disables automatic updates? Windows will resume downloading and installing updates on its own.", () =>
        {
            var r1 = ManagementService.DeleteRegistryValue(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate");
            if (!r1.Ok) return Task.FromResult(r1);
            return Task.FromResult(ManagementService.SetRegistryValue(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "AUOptions", 4, RegistryValueKind.DWord));
        });

        var last = UpdatesCollector.LastOsUpdate.Value;
        var days = last is null ? (int?)null : (int)(DateTime.Now - last.Value).TotalDays;
        Add(ctx, "UPD-02", "Operating system updates installed within 30 days", cat, ComplianceSeverity.High,
            "Monthly cumulative updates fix actively exploited vulnerabilities; NIST expects flaw remediation within an organisation-defined period, commonly 30 days.",
            "Last update 30 days ago or less", last is null ? "No update history" : $"{Fmt.Date(last)} ({days} days ago)", days is null ? ComplianceStatus.Unknown : Check(days <= 30),
            "Open Windows Update in Device Advisor, check for updates and install everything pending.", (Nist, "SI-2(2)"), (Csf, "PR.PS-02"), (Cis, "Patch management (guidance)"), (Msb, "Windows Update"))
            .LearnMoreUrl = "ms-settings:windowsupdate";

        var wu = Wmi.First("SELECT StartMode FROM Win32_Service WHERE Name = 'wuauserv'");
        c = Add(ctx, "UPD-03", "Windows Update service is not disabled", cat, ComplianceSeverity.High,
            "A disabled Windows Update service silently stops all patching.",
            "Manual or Automatic", Wmi.Str(wu, "StartMode"), wu is null ? ComplianceStatus.Unknown : Check(Wmi.Str(wu, "StartMode") != "Disabled"),
            "Set the Windows Update service startup type to Manual.", (Nist, "SI-2"), (Csf, "PR.PS-02"), (Msb, "Services"));
        if (Wmi.Str(wu, "StartMode") == "Disabled") CmdFix(c, "Enable Windows Update service", "Set the Windows Update service back to Manual start?", () => ManagementService.SetServiceStartModeAsync("wuauserv", "Manual"));

        Add(ctx, "UPD-04", "Windows version is still supported", cat, ComplianceSeverity.High,
            "Unsupported versions receive no security fixes at all.",
            "Windows 11 (build 22000 or later)", ctx.Build == 0 ? "Unknown" : "Build " + ctx.Build, ctx.Build == 0 ? ComplianceStatus.Unknown : Check(ctx.Build >= 22000),
            "Upgrade to a supported Windows 11 release.", (Nist, "SA-22, SI-2"), (Csf, "ID.AM-08"), (Cis, "Supported OS (guidance)"))
            .LearnMoreUrl = "https://learn.microsoft.com/windows/release-health/";
    }
}
