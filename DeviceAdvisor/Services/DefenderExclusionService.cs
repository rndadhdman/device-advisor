using System.IO;
using System.Security;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services;

/// <summary>
/// Reads Microsoft Defender's exclusions, attack surface reduction rules and controlled folder access settings, from
/// local settings and from policy, and rates each exclusion. Malware often adds itself to the exclusion list, so this
/// is a persistence check. Read-only by design: nothing here calls Set-, Add- or Remove-MpPreference or writes to the
/// registry. Without administrator rights Windows hides the local exclusion list, and that is reported as hidden,
/// never as "no exclusions".
/// </summary>
internal static class DefenderExclusionService
{
    public const string DefenderNamespace = @"root\Microsoft\Windows\Defender";
    private const string LocalKey = @"SOFTWARE\Microsoft\Windows Defender";
    private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows Defender";
    private const string MdmKey = @"SOFTWARE\Microsoft\PolicyManager\current\device\Defender";
    private const string MdmMirrorKey = PolicyKey + @"\Policy Manager";
    private const string ExploitGuard = @"\Windows Defender Exploit Guard";

    /// <summary>The marker MSFT_MpPreference puts in place of each exclusion list for an account that is not an administrator.</summary>
    public const string HiddenMarkerPrefix = "N/A: Must be an administrator";

    public const string SourceWmi = "Defender settings (WMI)";
    public const string SourceLocalRegistry = "Exclusion keys (registry)";
    public const string SourceGroupPolicy = "Group Policy";
    public const string SourceMdm = "Intune / MDM";

    // ================================================================== ASR rules
    /// <summary>
    /// Every rule in Microsoft's ASR rules reference (learn.microsoft.com/defender-endpoint/attack-surface-reduction-rules-reference,
    /// checked November 2026), by GUID. A GUID that is not here is shown as an unknown rule, never dropped.
    /// </summary>
    public static readonly (string Id, string Name)[] AsrRuleTable =
    {
        ("56a863a9-875e-4185-98a7-b882c64b5ce5", "Block abuse of exploited vulnerable signed drivers"),
        ("7674ba52-37eb-4a4f-a9a1-f0f9a1619a2c", "Block Adobe Reader from creating child processes"),
        ("d4f940ab-401b-4efc-aadc-ad5f3c50688a", "Block all Office applications from creating child processes"),
        ("9e6c4e1f-7d60-472f-ba1a-a39ef669e4b2", "Block credential stealing from the Windows local security authority subsystem (lsass.exe)"),
        ("be9ba2d9-53ea-4cdc-84e5-9b1eeee46550", "Block executable content from email client and webmail"),
        ("01443614-cd74-433a-b99e-2ecdc07bfc25", "Block executable files from running unless they meet a prevalence, age, or trusted list criterion"),
        ("5beb7efe-fd9a-4556-801d-275e5ffc04cc", "Block execution of potentially obfuscated scripts"),
        ("d3e037e1-3eb8-44c8-a917-57927947596d", "Block JavaScript or VBScript from launching downloaded executable content"),
        ("3b576869-a4ec-4529-8536-b80a7769e899", "Block Office applications from creating executable content"),
        ("75668c1f-73b5-4cf0-bb93-3ecf5cb7cc84", "Block Office applications from injecting code into other processes"),
        ("26190899-1602-49e8-8b27-eb1d0a1ce869", "Block Office communication application from creating child processes"),
        ("e6db77e5-3df2-4cf1-b95a-636979351e5b", "Block persistence through WMI event subscription"),
        ("d1e49aac-8f56-4280-b9ba-993a6d77406c", "Block process creations originating from PSExec and WMI commands"),
        ("33ddedf1-c6e0-47cb-833e-de6133960387", "Block rebooting machine in Safe Mode"),
        ("b2b3f03d-6a65-4f7b-a9c7-1c7ef74a9ba4", "Block untrusted and unsigned processes that run from USB"),
        ("c0033c00-d16d-4114-a5a0-dc9b3a7d2ceb", "Block use of copied or impersonated system tools"),
        ("a8f5898e-1dc8-49a9-9878-85004b8a61e6", "Block Webshell creation for Servers"),
        ("92e97fa1-2edf-4476-bdd6-9dd0b4dddc7b", "Block Win32 API calls from Office macros"),
        ("c1db55ab-c21a-4637-bb3f-a12568109d35", "Use advanced protection against ransomware")
    };

    public const string AsrReferenceUrl = "https://learn.microsoft.com/en-us/defender-endpoint/attack-surface-reduction-rules-reference";

    /// <summary>Defender's stored values: 0 off, 1 block, 2 audit, 5 not configured, 6 warn.</summary>
    public static AsrMode ModeFromValue(int v) => v switch
    {
        0 => AsrMode.Off,
        1 => AsrMode.Block,
        2 => AsrMode.Audit,
        5 => AsrMode.NotConfigured,
        6 => AsrMode.Warn,
        _ => AsrMode.Unknown
    };

    /// <summary>The MDM form of the rule list: "guid=1|guid=2".</summary>
    public static Dictionary<string, int> ParseMdmAsr(string? value)
    {
        var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (value ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (int.TryParse(part[(eq + 1)..].Trim(), out var mode)) d[NormalizeGuid(part[..eq])] = mode;
        }
        return d;
    }

    private static string NormalizeGuid(string s) => Guid.TryParse(s.Trim().Trim('{', '}'), out var g) ? g.ToString("D") : s.Trim().ToLowerInvariant();

    /// <summary>"Controlled folder access" setting values.</summary>
    public static string CfaModeText(int? v) => v switch
    {
        null => "Not configured",
        0 => "Off",
        1 => "On (block)",
        2 => "Audit",
        3 => "Block disk modification only",
        4 => "Audit disk modification only",
        _ => "Unknown (" + v + ")"
    };

    // ================================================================== risk rules
    /// <summary>One way an exclusion can be risky. The table below is the whole policy; the first rule of the highest risk gives the reason.</summary>
    internal sealed record ExclusionRule(string Id, RowStatus Risk, string Reason, DefenderExclusionKind[] Kinds, Func<ExclusionSubject, bool> Match);

    /// <summary>An exclusion prepared for the rules: the literal value, a canonical lower-case path, and what is known about the file.</summary>
    internal sealed record ExclusionSubject(DefenderExclusionKind Kind, string Literal, string Norm, string Core, string FileName, string Extension,
        DefenderSource Source, bool? Exists, bool? Signed)
    {
        public bool LocalOnly => (Source & (DefenderSource.GroupPolicy | DefenderSource.Mdm)) == 0;
        public bool UserWritable => IsUserWritable(Norm);
    }

    private static readonly DefenderExclusionKind[] PathKinds = { DefenderExclusionKind.Path, DefenderExclusionKind.AsrOnlyPath };
    private static readonly DefenderExclusionKind[] ProgramKinds = { DefenderExclusionKind.Process, DefenderExclusionKind.ControlledFolderApp };
    private static readonly DefenderExclusionKind[] PathAndProgramKinds = { DefenderExclusionKind.Path, DefenderExclusionKind.AsrOnlyPath, DefenderExclusionKind.Process, DefenderExclusionKind.ControlledFolderApp };
    private static readonly DefenderExclusionKind[] ExtensionKind = { DefenderExclusionKind.Extension };

    /// <summary>Script hosts and Windows tools that run other code (living-off-the-land binaries).</summary>
    public static readonly HashSet<string> ScriptHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "powershell_ise", "pwsh", "cmd", "wscript", "cscript", "mshta", "rundll32", "regsvr32", "msbuild",
        "installutil", "regasm", "regsvcs", "msiexec", "certutil", "bitsadmin", "wmic", "cmstp", "msxsl", "odbcconf",
        "forfiles", "hh", "mavinject", "msdt", "pcalua", "scriptrunner", "syncappvpublishingserver", "wsl", "bash",
        "conhost", "explorer", "svchost", "dllhost", "python", "pythonw", "node"
    };

    /// <summary>File types that run code when opened.</summary>
    public static readonly HashSet<string> RunnableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "exe", "dll", "ps1", "psm1", "psd1", "js", "jse", "vbs", "vbe", "wsf", "wsh", "bat", "cmd", "scr", "hta", "com", "pif", "cpl", "msi", "msp", "sys", "ocx"
    };

    /// <summary>File types that carry code inside them: archives, disk images, macro documents, shortcuts.</summary>
    public static readonly HashSet<string> ContainerExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "zip", "rar", "7z", "cab", "iso", "img", "vhd", "vhdx", "docm", "xlsm", "pptm", "dotm", "xlam", "lnk", "jar", "appx", "msix"
    };

    private static readonly Regex DriveRoot = new(@"^([a-z]:)?$", RegexOptions.Compiled);
    private static readonly Regex UsersRoot = new(@"^[a-z]:\\users$", RegexOptions.Compiled);
    private static readonly Regex ProfileRoot = new(@"^[a-z]:\\users\\[^\\]+$", RegexOptions.Compiled);
    private static readonly Regex SystemFolder = new(@"^[a-z]:\\(windows|windows\\system32|windows\\syswow64|program files|program files \(x86\))$", RegexOptions.Compiled);
    private static readonly Regex TempFolder = new(@"(^|\\)(temp|tmp)(\\|$)", RegexOptions.Compiled);
    private static readonly Regex Downloads = new(@"(^|\\)downloads(\\|$)", RegexOptions.Compiled);
    private static readonly Regex AppData = new(@"(^|\\)appdata(\\|$)", RegexOptions.Compiled);
    private static readonly Regex PublicProfile = new(@"^[a-z]:\\users\\public(\\|$)", RegexOptions.Compiled);
    private static readonly Regex ProgramDataRoot = new(@"^[a-z]:\\programdata$", RegexOptions.Compiled);
    private static readonly Regex ProgramData = new(@"^[a-z]:\\programdata(\\|$)", RegexOptions.Compiled);
    private static readonly Regex RecycleBin = new(@"(^|\\)(\$recycle\.bin|recycler)(\\|$)", RegexOptions.Compiled);
    private static readonly Regex InProfile = new(@"^[a-z]:\\users\\[^\\]+\\", RegexOptions.Compiled);

    public static readonly ExclusionRule[] Rules =
    {
        // ---- Critical: the exclusion covers places or programs malware uses.
        new("drive-root", RowStatus.Critical, "Excludes a whole drive, so nothing on it is scanned.", PathKinds, x => DriveRoot.IsMatch(x.Core)),
        new("users-root", RowStatus.Critical, "Excludes every user profile on the device.", PathKinds, x => UsersRoot.IsMatch(x.Core)),
        new("public-profile", RowStatus.Critical, "The Public profile is writable by every account.", PathKinds, x => PublicProfile.IsMatch(x.Norm)),
        new("profile-root", RowStatus.Critical, "Excludes a whole user profile, which that user and anything they run can write to.", PathKinds, x => ProfileRoot.IsMatch(x.Core)),
        new("system-folder", RowStatus.Critical, "Excludes a whole Windows or Program Files folder.", PathKinds, x => SystemFolder.IsMatch(x.Core)),
        new("temp", RowStatus.Critical, "Temp folders are writable by any program and are where downloaded malware usually lands first.", PathKinds, x => TempFolder.IsMatch(x.Norm)),
        new("downloads", RowStatus.Critical, "Downloads holds files fetched from the internet.", PathKinds, x => Downloads.IsMatch(x.Norm)),
        new("appdata", RowStatus.Critical, "AppData is writable by the user and anything they run; malware installs itself there.", PathKinds, x => AppData.IsMatch(x.Norm)),
        new("programdata-root", RowStatus.Critical, "The root of ProgramData is writable by standard users.", PathKinds, x => ProgramDataRoot.IsMatch(x.Core)),
        new("recycle-bin", RowStatus.Critical, "The Recycle Bin is writable by every user and a known hiding place.", PathKinds, x => RecycleBin.IsMatch(x.Norm)),
        new("script-host", RowStatus.Critical, "A script host or Windows tool that runs other code: trusting it trusts whatever it runs.", ProgramKinds, x => ScriptHosts.Contains(x.FileName)),
        new("runnable-extension", RowStatus.Critical, "Files of this type run code, and an extension exclusion skips them in every folder.", ExtensionKind, x => RunnableExtensions.Contains(x.Extension)),

        // ---- Warning: broader or less certain than it looks.
        new("wildcard", RowStatus.Warning, "Contains a wildcard, so it can match more than intended.", PathAndProgramKinds, x => x.Literal.IndexOfAny(new[] { '*', '?' }) >= 0),
        new("missing", RowStatus.Warning, "The path does not exist on this device: left over, or prepared for something to be dropped there later.", PathAndProgramKinds, x => x.Exists == false),
        new("cfa-user-writable", RowStatus.Warning, "Allowed to change protected folders from a user-writable folder, so anything that replaces this file gets the same right.",
            new[] { DefenderExclusionKind.ControlledFolderApp }, x => x.Literal.Contains('\\') && x.UserWritable),
        new("local-user-writable-program", RowStatus.Warning, "Added on this device (not by policy) for a program in a user-writable folder: anything that replaces that file is trusted.",
            new[] { DefenderExclusionKind.Process }, x => x.LocalOnly && x.Literal.Contains('\\') && x.UserWritable),
        new("local-unsigned-program", RowStatus.Warning, "Added on this device (not by policy) for a program that is not signed.", ProgramKinds, x => x.LocalOnly && x.Signed == false),
        new("bare-process-name", RowStatus.Warning, "Only a file name: a program with this name is trusted in any folder, user-writable ones included.",
            new[] { DefenderExclusionKind.Process }, x => x.LocalOnly && !x.Literal.Contains('\\')),
        new("profile-subfolder", RowStatus.Warning, "Inside a user profile: that user, and anything they run, can write there.", PathKinds, x => InProfile.IsMatch(x.Norm)),
        new("container-extension", RowStatus.Warning, "Archives, disk images, macro documents and shortcuts often carry malware.", ExtensionKind, x => ContainerExtensions.Contains(x.Extension)),

        // ---- Info: worth knowing, not a finding.
        new("ip-address", RowStatus.Info, "Network traffic to and from this address is not inspected by network protection.", new[] { DefenderExclusionKind.IpAddress }, _ => true),
        new("policy-program", RowStatus.Info, "Set by policy for a program that is unsigned or in a user-writable folder; whoever owns the policy should know why.",
            ProgramKinds, x => !x.LocalOnly && (x.Signed == false || (x.Literal.Contains('\\') && x.UserWritable) || !x.Literal.Contains('\\'))),
        new("programdata-subfolder", RowStatus.Info, "A ProgramData subfolder; some installers leave these writable by standard users.", PathKinds, x => ProgramData.IsMatch(x.Norm))
    };

    /// <summary>The reason given when no rule matched.</summary>
    public static string DefaultReason(DefenderExclusionKind kind) => kind switch
    {
        DefenderExclusionKind.Path => "A specific folder or file. Check that you recognize it.",
        DefenderExclusionKind.AsrOnlyPath => "Skipped by attack surface reduction rules only; the antivirus still scans it.",
        DefenderExclusionKind.Extension => "A file type that does not normally run code.",
        DefenderExclusionKind.Process => "Files this program opens are not scanned. Check that you recognize it.",
        DefenderExclusionKind.ControlledFolderApp => "Allowed to change files in protected folders.",
        _ => "Not scanned."
    };

    /// <summary>File and folder checks, swappable so the classifier can be tested on synthetic data.</summary>
    internal sealed class ExclusionContext
    {
        public Func<string, bool> PathExists { get; init; } = p => File.Exists(p) || Directory.Exists(p);
        public Func<string, (bool? Signed, string Text)> Signature { get; init; } = p =>
        {
            var (text, signed) = ProcessService.Signature(p);
            return text.StartsWith("Could not verify", StringComparison.Ordinal) ? (null, text) : (signed, text);
        };
        public Func<string, string> Expand { get; init; } = Environment.ExpandEnvironmentVariables;
        public string WindowsFolder { get; init; } = (Environment.GetFolderPath(Environment.SpecialFolder.Windows) ?? @"C:\Windows").TrimEnd('\\');
        public static ExclusionContext Live { get; } = new();
    }

    // ================================================================== normalization
    /// <summary>
    /// Environment variables mapped to a canonical, lower-case path for classification. User folders use "*" for the
    /// user name: Defender expands variables as SYSTEM, so the current user's value would be the wrong answer anyway.
    /// </summary>
    private static readonly Dictionary<string, string> CanonicalVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["systemdrive"] = "c:", ["homedrive"] = "c:", ["windir"] = @"c:\windows", ["systemroot"] = @"c:\windows",
        ["programdata"] = @"c:\programdata", ["allusersprofile"] = @"c:\programdata", ["public"] = @"c:\users\public",
        ["userprofile"] = @"c:\users\*", ["homepath"] = @"\users\*", ["onedrive"] = @"c:\users\*\onedrive",
        ["appdata"] = @"c:\users\*\appdata\roaming", ["localappdata"] = @"c:\users\*\appdata\local",
        ["temp"] = @"c:\users\*\appdata\local\temp", ["tmp"] = @"c:\users\*\appdata\local\temp",
        ["programfiles"] = @"c:\program files", ["programw6432"] = @"c:\program files", ["programfiles(x86)"] = @"c:\program files (x86)"
    };

    private static readonly Regex Variable = new(@"%([^%\\]+)%", RegexOptions.Compiled);

    /// <summary>The value with surrounding quotes, a \\?\ prefix and forward slashes dealt with; case and variables kept.</summary>
    public static string Literal(string raw)
    {
        var s = (raw ?? "").Trim();
        while (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\''))) s = s[1..^1].Trim();
        s = s.Trim('"').Trim().Replace('/', '\\');
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) s = s[4..];
        return s;
    }

    /// <summary>Lower case, canonical variables, single backslashes, no trailing backslash ("C:\" becomes "c:").</summary>
    public static string Normalize(string raw)
    {
        var s = Variable.Replace(Literal(raw), m => CanonicalVariables.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value).ToLowerInvariant();
        var unc = s.StartsWith(@"\\", StringComparison.Ordinal);
        s = Regex.Replace(s, @"\\{2,}", @"\");
        if (unc) s = @"\" + s;
        return s.TrimEnd('\\');
    }

    /// <summary>The path with trailing "\*" or "\*.*" removed, so "C:\*" counts as the whole drive.</summary>
    public static string Core(string norm)
    {
        var s = norm;
        while (true)
        {
            if (s.EndsWith(@"\*.*", StringComparison.Ordinal)) s = s[..^4];
            else if (s.EndsWith(@"\*", StringComparison.Ordinal)) s = s[..^2];
            else if (s is "*" or "*.*") s = "";
            else return s;
        }
    }

    /// <summary>"*.exe", ".exe" and "exe" all mean the same extension.</summary>
    public static string ExtensionOf(string raw) => Literal(raw).TrimStart('*').TrimStart('.').Trim().ToLowerInvariant();

    /// <summary>Folders a standard user (or anything they run) can write to.</summary>
    public static bool IsUserWritable(string norm) =>
        TempFolder.IsMatch(norm) || Downloads.IsMatch(norm) || AppData.IsMatch(norm) || PublicProfile.IsMatch(norm) ||
        ProgramData.IsMatch(norm) || RecycleBin.IsMatch(norm) || InProfile.IsMatch(norm) || UsersRoot.IsMatch(Core(norm)) || ProfileRoot.IsMatch(Core(norm));

    private static int Rank(RowStatus s) => s switch { RowStatus.Critical => 3, RowStatus.Warning => 2, RowStatus.Info => 1, _ => 0 };

    /// <summary>Fills in the item's risk, reason, resolved path, existence and signature.</summary>
    public static void Assess(DefenderExclusionItem item, ExclusionContext? ctx = null)
    {
        ctx ??= ExclusionContext.Live;
        var literal = Literal(item.Value);
        var norm = Normalize(item.Value);
        var fileName = norm.Length == 0 ? "" : norm[(norm.LastIndexOf('\\') + 1)..];
        if (fileName.EndsWith(".exe", StringComparison.Ordinal)) fileName = fileName[..^4];

        bool? exists = null, signed = null;
        var pathLike = item.Kind is DefenderExclusionKind.Path or DefenderExclusionKind.AsrOnlyPath
                       || (item.Kind is DefenderExclusionKind.Process or DefenderExclusionKind.ControlledFolderApp && literal.Contains('\\'));
        if (pathLike && literal.IndexOfAny(new[] { '*', '?' }) < 0)
        {
            try
            {
                var expanded = ctx.Expand(literal);
                if (!expanded.Contains('%'))
                {
                    item.ResolvedPath = expanded;
                    exists = ctx.PathExists(expanded);
                    // Windows' own programs are catalog-signed, which an embedded-signature check reports as unsigned.
                    var inWindows = expanded.StartsWith(ctx.WindowsFolder + @"\", StringComparison.OrdinalIgnoreCase);
                    if (exists == true && item.Kind is DefenderExclusionKind.Process or DefenderExclusionKind.ControlledFolderApp && !inWindows)
                    {
                        var (s, text) = ctx.Signature(expanded);
                        signed = s;
                        item.Signature = text;
                    }
                    else if (inWindows && item.Kind is DefenderExclusionKind.Process or DefenderExclusionKind.ControlledFolderApp) item.Signature = "Windows component (catalog-signed, not checked)";
                }
            }
            catch
            {
                exists = null;
            }
        }
        item.Exists = exists;

        var subject = new ExclusionSubject(item.Kind, literal, norm, Core(norm), fileName, ExtensionOf(item.Value), item.Source, exists, signed);
        var hits = Rules.Where(r => r.Kinds.Contains(item.Kind) && SafeMatch(r, subject)).ToList();
        item.RuleIds.Clear();
        item.OtherReasons.Clear();
        if (hits.Count == 0)
        {
            item.Risk = RowStatus.Info;
            item.Reason = DefaultReason(item.Kind) + (item.IsPolicy ? " Set by policy." : "");
            return;
        }
        var top = hits.OrderByDescending(h => Rank(h.Risk)).First();
        item.Risk = top.Risk;
        item.Reason = top.Reason;
        item.RuleIds.AddRange(hits.Select(h => h.Id));
        item.OtherReasons.AddRange(hits.Where(h => h != top).Select(h => h.Reason).Distinct());

        // An ASR-only exclusion still gets scanned by the antivirus, so it is never worse than a warning.
        if (item.Kind == DefenderExclusionKind.AsrOnlyPath && item.Risk == RowStatus.Critical)
        {
            item.Risk = RowStatus.Warning;
            item.Reason = "For ASR rules only (the antivirus still scans it): " + char.ToLowerInvariant(item.Reason[0]) + item.Reason[1..];
        }
    }

    private static bool SafeMatch(ExclusionRule r, ExclusionSubject s)
    {
        try
        {
            return r.Match(s);
        }
        catch
        {
            return false;
        }
    }

    // ================================================================== raw reads
    /// <summary>What each source said, before merging. Filled by <see cref="ReadRaw"/>, or by hand in the self-test.</summary>
    internal sealed class DefenderRaw
    {
        public readonly List<(DefenderExclusionKind Kind, string Value, DefenderSource Source)> Entries = new();
        public readonly List<DefenderSourceRead> Sources = new();
        /// <summary>A local source answered with Windows' "must be an administrator" marker or access denied.</summary>
        public bool LocalHidden;
        /// <summary>A local source returned the real list (possibly empty).</summary>
        public bool LocalRead;
        public readonly Dictionary<string, int> AsrLocal = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> AsrGroupPolicy = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> AsrMdm = new(StringComparer.OrdinalIgnoreCase);
        public int? CfaLocal, CfaGroupPolicy, CfaMdm;
        public bool CfaAppsHidden;
        public readonly List<(string Folder, DefenderSource Source)> CfaFolders = new();
        public bool DefenderWmiAvailable;
        public string RunningMode = "";
        public readonly List<(string Name, bool Enabled)> Antivirus = new();
    }

    /// <summary>True when a WMI list is Windows' placeholder for "you are not allowed to see this".</summary>
    public static bool IsHiddenMarker(IEnumerable<string>? values) =>
        values is not null && values.Any(v => v is not null && v.TrimStart().StartsWith(HiddenMarkerPrefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>An ACL-protected key throws SecurityException (or UnauthorizedAccessException); that is "hidden", not a failure.</summary>
    public static DefenderReadState ReadErrorState(Exception ex) =>
        ex is SecurityException or UnauthorizedAccessException ? DefenderReadState.Hidden : DefenderReadState.Failed;

    public static DefenderSnapshot Read()
    {
        var raw = ReadRaw();
        return Build(raw, ExclusionContext.Live);
    }

    public static DefenderRaw ReadRaw()
    {
        var raw = new DefenderRaw();
        ReadDefenderState(raw);
        ReadWmi(raw);
        ReadLocalRegistry(raw);
        ReadGroupPolicy(raw);
        ReadMdm(raw);
        return raw;
    }

    private static void ReadDefenderState(DefenderRaw raw)
    {
        try
        {
            if (Wmi.TryQuery("SELECT AMRunningMode FROM MSFT_MpComputerStatus", DefenderNamespace, out var status, out _) && status.Count > 0)
            {
                raw.DefenderWmiAvailable = true;
                raw.RunningMode = Wmi.Str(status[0], "AMRunningMode");
            }
        }
        catch { }
        try
        {
            foreach (var pr in Wmi.Query("SELECT displayName, productState FROM AntiVirusProduct", @"root\SecurityCenter2"))
                raw.Antivirus.Add((Wmi.Str(pr, "displayName"), (Wmi.Int(pr, "productState") & 0x1000) != 0));
        }
        catch { }
    }

    private static List<string> Strings(object? v) => v switch
    {
        null => new List<string>(),
        string s => s.Trim().Length == 0 ? new List<string>() : new List<string> { s.Trim() },
        string[] arr => arr.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList(),
        Array arr => arr.Cast<object?>().Select(x => x?.ToString()?.Trim() ?? "").Where(x => x.Length > 0).ToList(),
        _ => new List<string> { v.ToString() ?? "" }
    };

    private static void ReadWmi(DefenderRaw raw)
    {
        try
        {
            if (!Wmi.TryQuery("SELECT * FROM MSFT_MpPreference", DefenderNamespace, out var list, out var error))
            {
                raw.Sources.Add(new DefenderSourceRead(SourceWmi, DefenderReadState.Failed, error ?? "Defender's WMI provider did not answer"));
                return;
            }
            var o = list.FirstOrDefault();
            if (o is null)
            {
                raw.Sources.Add(new DefenderSourceRead(SourceWmi, DefenderReadState.NotConfigured, "Defender returned no preferences"));
                return;
            }
            var hidden = false;
            var count = 0;
            foreach (var (prop, kind) in new[]
                     {
                         ("ExclusionPath", DefenderExclusionKind.Path), ("ExclusionExtension", DefenderExclusionKind.Extension),
                         ("ExclusionProcess", DefenderExclusionKind.Process), ("ExclusionIpAddress", DefenderExclusionKind.IpAddress),
                         ("AttackSurfaceReductionOnlyExclusions", DefenderExclusionKind.AsrOnlyPath),
                         ("ControlledFolderAccessAllowedApplications", DefenderExclusionKind.ControlledFolderApp)
                     })
            {
                List<string> values;
                try { values = Strings(o[prop]); }
                catch { continue; }
                if (IsHiddenMarker(values))
                {
                    if (kind == DefenderExclusionKind.ControlledFolderApp) raw.CfaAppsHidden = true;
                    else hidden = true;
                    continue;
                }
                foreach (var v in values) raw.Entries.Add((kind, v, DefenderSource.Local));
                count += values.Count;
            }

            try
            {
                var ids = Strings(o["AttackSurfaceReductionRules_Ids"]);
                var actions = Strings(o["AttackSurfaceReductionRules_Actions"]);
                for (var i = 0; i < ids.Count; i++)
                    if (i < actions.Count && int.TryParse(actions[i], out var mode)) raw.AsrLocal[NormalizeGuid(ids[i])] = mode;
            }
            catch { }
            try
            {
                if (o["EnableControlledFolderAccess"] is { } cfa) raw.CfaLocal = Convert.ToInt32(cfa);
            }
            catch { }
            try
            {
                var folders = Strings(o["ControlledFolderAccessProtectedFolders"]);
                if (!IsHiddenMarker(folders)) foreach (var f in folders) raw.CfaFolders.Add((f, DefenderSource.Local));
            }
            catch { }

            if (hidden) raw.LocalHidden = true;
            else raw.LocalRead = true;
            raw.Sources.Add(hidden
                ? new DefenderSourceRead(SourceWmi, DefenderReadState.Hidden, "Windows answered \"" + HiddenMarkerPrefix + " to view exclusions\"")
                : new DefenderSourceRead(SourceWmi, DefenderReadState.Read, count + " entr" + (count == 1 ? "y" : "ies")));
        }
        catch (Exception ex)
        {
            raw.Sources.Add(new DefenderSourceRead(SourceWmi, DefenderReadState.Failed, ex.Message));
        }
    }

    /// <summary>One registry key's values (name, data), or why it could not be read. Never writes, never creates.</summary>
    internal static (List<(string Name, object? Data)> Values, DefenderReadState State, string Detail) ReadValues(string path)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var k = hklm.OpenSubKey(path, false);
            if (k is null) return (new(), DefenderReadState.NotConfigured, "not set");
            var values = k.GetValueNames().Where(n => n.Length > 0).Select(n => (n, k.GetValue(n))).ToList();
            return (values, DefenderReadState.Read, values.Count + " value(s)");
        }
        catch (Exception ex)
        {
            var state = ReadErrorState(ex);
            return (new(), state, state == DefenderReadState.Hidden ? "access denied (protected from accounts that are not administrators)" : ex.Message);
        }
    }

    /// <summary>Tallies several keys into one source line: hidden beats read beats not configured.</summary>
    private sealed class Tally
    {
        public int Read, Hidden, Failed, Entries;
        public string? FirstError;

        public void Add(DefenderReadState state, string detail)
        {
            switch (state)
            {
                case DefenderReadState.Read: Read++; break;
                case DefenderReadState.Hidden: Hidden++; break;
                case DefenderReadState.Failed: Failed++; FirstError ??= detail; break;
            }
        }

        public DefenderSourceRead Result(string name) =>
            Hidden > 0 ? new DefenderSourceRead(name, DefenderReadState.Hidden, "access denied (protected from accounts that are not administrators)" + (Entries > 0 ? $"; {Entries} entr{(Entries == 1 ? "y" : "ies")} readable elsewhere" : ""))
            : Read > 0 ? new DefenderSourceRead(name, DefenderReadState.Read, Entries + " entr" + (Entries == 1 ? "y" : "ies"))
            : Failed > 0 ? new DefenderSourceRead(name, DefenderReadState.Failed, FirstError ?? "could not be read")
            : new DefenderSourceRead(name, DefenderReadState.NotConfigured, "not set");
    }

    private static readonly (string Sub, DefenderExclusionKind Kind)[] ExclusionKeys =
    {
        ("Paths", DefenderExclusionKind.Path), ("Extensions", DefenderExclusionKind.Extension),
        ("Processes", DefenderExclusionKind.Process), ("IpAddresses", DefenderExclusionKind.IpAddress)
    };

    private static void ReadNames(DefenderRaw raw, Tally tally, string path, DefenderExclusionKind kind, DefenderSource source)
    {
        var (values, state, detail) = ReadValues(path);
        tally.Add(state, detail);
        foreach (var (name, _) in values)
        {
            raw.Entries.Add((kind, name, source));
            tally.Entries++;
        }
    }

    private static void ReadLocalRegistry(DefenderRaw raw)
    {
        var t = new Tally();
        try
        {
            foreach (var (sub, kind) in ExclusionKeys) ReadNames(raw, t, LocalKey + @"\Exclusions\" + sub, kind, DefenderSource.Local);
            ReadNames(raw, t, LocalKey + @"\Exclusions\TemporaryPaths", DefenderExclusionKind.Path, DefenderSource.Temporary);
            // An administrator can read the keys; the "Exclusions" key itself existing with no values means "none".
            if (t.Hidden > 0) raw.LocalHidden = true;
            else if (t.Read > 0) raw.LocalRead = true;
        }
        catch (Exception ex)
        {
            t.Add(DefenderReadState.Failed, ex.Message);
        }
        try
        {
            var (asr, _, _) = ReadValues(LocalKey + ExploitGuard + @"\ASR\Rules");
            foreach (var (name, data) in asr)
                if (int.TryParse(data?.ToString(), out var mode)) raw.AsrLocal.TryAdd(NormalizeGuid(name), mode);
            ReadNames(raw, t, LocalKey + ExploitGuard + @"\ASR\ASROnlyExclusions", DefenderExclusionKind.AsrOnlyPath, DefenderSource.Local);
        }
        catch { }
        try
        {
            ReadNames(raw, t, LocalKey + ExploitGuard + @"\Controlled Folder Access\AllowedApplications", DefenderExclusionKind.ControlledFolderApp, DefenderSource.Local);
        }
        catch { }
        raw.Sources.Add(t.Result(SourceLocalRegistry));
    }

    private static void ReadGroupPolicy(DefenderRaw raw)
    {
        var t = new Tally();
        try
        {
            foreach (var (sub, kind) in ExclusionKeys) ReadNames(raw, t, PolicyKey + @"\Exclusions\" + sub, kind, DefenderSource.GroupPolicy);
        }
        catch (Exception ex) { t.Add(DefenderReadState.Failed, ex.Message); }
        try
        {
            var (asr, state, detail) = ReadValues(PolicyKey + ExploitGuard + @"\ASR\Rules");
            t.Add(state, detail);
            foreach (var (name, data) in asr)
                if (int.TryParse(data?.ToString(), out var mode))
                {
                    raw.AsrGroupPolicy[NormalizeGuid(name)] = mode;
                    t.Entries++;
                }
            ReadNames(raw, t, PolicyKey + ExploitGuard + @"\ASR\ASROnlyExclusions", DefenderExclusionKind.AsrOnlyPath, DefenderSource.GroupPolicy);
        }
        catch (Exception ex) { t.Add(DefenderReadState.Failed, ex.Message); }
        try
        {
            const string cfa = PolicyKey + ExploitGuard + @"\Controlled Folder Access";
            var (values, state, detail) = ReadValues(cfa);
            t.Add(state, detail);
            var v = values.FirstOrDefault(x => x.Name.Equals("EnableControlledFolderAccess", StringComparison.OrdinalIgnoreCase)).Data;
            if (v is not null && int.TryParse(v.ToString(), out var mode)) raw.CfaGroupPolicy = mode;
            ReadNames(raw, t, cfa + @"\AllowedApplications", DefenderExclusionKind.ControlledFolderApp, DefenderSource.GroupPolicy);
            var (folders, fState, fDetail) = ReadValues(cfa + @"\ProtectedFolders");
            t.Add(fState, fDetail);
            foreach (var (name, _) in folders) raw.CfaFolders.Add((name, DefenderSource.GroupPolicy));
        }
        catch (Exception ex) { t.Add(DefenderReadState.Failed, ex.Message); }
        raw.Sources.Add(t.Result(SourceGroupPolicy));
    }

    private static void ReadMdm(DefenderRaw raw)
    {
        var t = new Tally();
        var mirrorHidden = false;
        // Intune writes the Policy CSP's current values to MdmKey, which decides the state shown. Defender keeps its own
        // mirror under Policies\…\Policy Manager; it exists (and is protected) on unmanaged PCs too, so it only adds entries.
        foreach (var key in new[] { MdmKey, MdmMirrorKey })
        {
            try
            {
                var (values, state, detail) = ReadValues(key);
                if (key == MdmKey) t.Add(state, detail);
                else mirrorHidden = state == DefenderReadState.Hidden;
                string? Get(string name) => values.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Data?.ToString();
                void Split(string name, DefenderExclusionKind kind)
                {
                    foreach (var part in (Get(name) ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        raw.Entries.Add((kind, part, DefenderSource.Mdm));
                        t.Entries++;
                    }
                }
                Split("ExcludedPaths", DefenderExclusionKind.Path);
                Split("ExcludedExtensions", DefenderExclusionKind.Extension);
                Split("ExcludedProcesses", DefenderExclusionKind.Process);
                Split("AttackSurfaceReductionOnlyExclusions", DefenderExclusionKind.AsrOnlyPath);
                Split("ControlledFolderAccessAllowedApplications", DefenderExclusionKind.ControlledFolderApp);
                foreach (var (id, mode) in ParseMdmAsr(Get("AttackSurfaceReductionRules")))
                {
                    raw.AsrMdm[id] = mode;
                    t.Entries++;
                }
                if (int.TryParse(Get("EnableControlledFolderAccess"), out var cfa)) raw.CfaMdm ??= cfa;
                foreach (var f in (Get("ControlledFolderAccessProtectedFolders") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    raw.CfaFolders.Add((f, DefenderSource.Mdm));
            }
            catch (Exception ex) { if (key == MdmKey) t.Add(DefenderReadState.Failed, ex.Message); }
        }
        var result = t.Result(SourceMdm);
        if (mirrorHidden) result = result with { Detail = result.Detail + "; Defender's own copy (Policy Manager) is protected" };
        raw.Sources.Add(result);
    }

    // ================================================================== merge
    private static string DedupeKey(DefenderExclusionKind kind, string value) =>
        kind + "|" + (kind == DefenderExclusionKind.Extension ? ExtensionOf(value) : Literal(value).ToLowerInvariant().TrimEnd('\\'));

    /// <summary>Merges what every source said into one list per kind, rates each entry, and works out the ASR and Defender picture.</summary>
    internal static DefenderSnapshot Build(DefenderRaw raw, ExclusionContext ctx)
    {
        var s = new DefenderSnapshot();
        s.Sources.AddRange(raw.Sources);
        s.ExclusionsHidden = raw.LocalHidden && !raw.LocalRead;
        s.CfaAppsHidden = raw.CfaAppsHidden && !raw.Entries.Any(e => e.Kind == DefenderExclusionKind.ControlledFolderApp && e.Source == DefenderSource.Local);

        var merged = new Dictionary<string, DefenderExclusionItem>(StringComparer.Ordinal);
        foreach (var (kind, value, source) in raw.Entries)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var key = DedupeKey(kind, value);
            if (merged.TryGetValue(key, out var existing)) existing.Source |= source;
            else merged[key] = new DefenderExclusionItem { Kind = kind, Value = value.Trim(), Source = source };
        }
        foreach (var item in merged.Values)
        {
            Assess(item, ctx);
            if (item.Kind == DefenderExclusionKind.ControlledFolderApp) s.CfaAllowedApps.Add(item);
            else s.Exclusions.Add(item);
        }

        // ASR: policy beats local; Group Policy is listed first because it wins a conflict with MDM on most builds.
        s.AsrKnownTotal = AsrRuleTable.Length;
        var ids = AsrRuleTable.Select(r => r.Id).Concat(raw.AsrLocal.Keys).Concat(raw.AsrGroupPolicy.Keys).Concat(raw.AsrMdm.Keys)
            .Select(NormalizeGuid).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var id in ids)
        {
            var known = AsrRuleTable.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            var rule = new AsrRuleItem { Id = id, Name = known.Name ?? "Unknown rule", IsKnown = known.Name is not null };
            if (raw.AsrLocal.TryGetValue(id, out var l)) rule.LocalMode = ModeFromValue(l);
            if (raw.AsrGroupPolicy.TryGetValue(id, out var g)) rule.GroupPolicyMode = ModeFromValue(g);
            if (raw.AsrMdm.TryGetValue(id, out var m)) rule.MdmMode = ModeFromValue(m);
            ResolveAsr(rule);
            s.AsrRules.Add(rule);
        }

        s.CfaMode = raw.CfaGroupPolicy ?? raw.CfaMdm ?? raw.CfaLocal;
        s.CfaSource = raw.CfaGroupPolicy is not null ? DefenderSource.GroupPolicy : raw.CfaMdm is not null ? DefenderSource.Mdm : raw.CfaLocal is not null ? DefenderSource.Local : DefenderSource.None;
        s.CfaProtectedFolders.AddRange(raw.CfaFolders.Select(f => f.Folder).Distinct(StringComparer.OrdinalIgnoreCase));

        ResolveRole(raw, s);
        return s;
    }

    private static bool IsOn(AsrMode? m) => m is AsrMode.Block or AsrMode.Audit or AsrMode.Warn;

    /// <summary>The mode in force, where it comes from, and the one case worth a warning: policy on, local setting off.</summary>
    internal static void ResolveAsr(AsrRuleItem rule)
    {
        if (rule.GroupPolicyMode is { } g && g != AsrMode.NotConfigured) { rule.Mode = g; rule.Source = DefenderSource.GroupPolicy; }
        else if (rule.MdmMode is { } m && m != AsrMode.NotConfigured) { rule.Mode = m; rule.Source = DefenderSource.Mdm; }
        else if (rule.LocalMode is { } l) { rule.Mode = l; rule.Source = l == AsrMode.NotConfigured ? DefenderSource.None : DefenderSource.Local; }
        else { rule.Mode = AsrMode.NotConfigured; rule.Source = DefenderSource.None; }

        var policy = IsOn(rule.GroupPolicyMode) ? rule.GroupPolicyMode : IsOn(rule.MdmMode) ? rule.MdmMode : null;
        if (policy is not null && rule.LocalMode == AsrMode.Off)
        {
            rule.Status = RowStatus.Warning;
            rule.Note = $"Policy sets this rule to {DefenderModelText.Mode(policy.Value)}, but the local setting turns it off. Policy normally wins, but someone or something switched it off on this device.";
        }
        else if (!rule.IsKnown)
        {
            rule.Status = RowStatus.Info;
            rule.Note = "This GUID is not in Microsoft's published list of ASR rules: a retired or preview rule, or a mistyped policy value.";
        }
        else rule.Status = rule.Mode == AsrMode.NotConfigured ? RowStatus.None : RowStatus.Info;
    }

    private static bool IsDefenderName(string name) =>
        name.Contains("Defender", StringComparison.OrdinalIgnoreCase) && (name.Contains("Windows", StringComparison.OrdinalIgnoreCase) || name.Contains("Microsoft", StringComparison.OrdinalIgnoreCase));

    internal static void ResolveRole(DefenderRaw raw, DefenderSnapshot s)
    {
        s.RunningMode = raw.RunningMode;
        s.OtherAntivirus.AddRange(raw.Antivirus.Where(a => a.Enabled && !IsDefenderName(a.Name)).Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase));
        var others = s.OtherAntivirus.Count > 0 ? string.Join(", ", s.OtherAntivirus) : "";
        var mode = raw.RunningMode;
        if (!raw.DefenderWmiAvailable)
            s.Role = s.OtherAntivirus.Count > 0 ? DefenderRole.NotRunning : DefenderRole.Unknown;
        else if (mode.Contains("passive", StringComparison.OrdinalIgnoreCase) || mode.Contains("EDR", StringComparison.OrdinalIgnoreCase))
            s.Role = DefenderRole.Passive;
        else if (mode.Equals("Normal", StringComparison.OrdinalIgnoreCase))
            s.Role = DefenderRole.Active;
        else
            s.Role = mode.Length == 0 ? DefenderRole.Unknown : DefenderRole.NotRunning;

        s.RoleNote = s.Role switch
        {
            DefenderRole.Active => "Microsoft Defender is the active antivirus, so these exclusions and rules are in force.",
            DefenderRole.Passive => "Microsoft Defender is in passive mode (" + mode + ")" + (others.Length > 0 ? " and " + others + " is the active antivirus" : "") +
                                    ". Its exclusions only affect Defender's own periodic and EDR scans, and attack surface reduction rules and controlled folder access do not run in passive mode. Check the active antivirus's own exclusion list too.",
            DefenderRole.NotRunning => "Microsoft Defender Antivirus is not running" + (others.Length > 0 ? "; " + others + " is the active antivirus" : "") +
                                       ". The settings below are stored but not used, and the active antivirus keeps its own exclusion list, which Device Advisor does not read.",
            _ => "Device Advisor could not tell whether Microsoft Defender is the active antivirus" + (others.Length > 0 ? " (Security Center reports " + others + ")" : "") + "."
        };
    }

    /// <summary>"8 of 19 rules in Block mode", plus the Audit and Warn counts when there are any.</summary>
    public static string AsrSummary(DefenderSnapshot s)
    {
        var known = s.AsrRules.Where(r => r.IsKnown).ToList();
        int block = known.Count(r => r.Mode == AsrMode.Block), audit = known.Count(r => r.Mode == AsrMode.Audit), warn = known.Count(r => r.Mode == AsrMode.Warn);
        var text = $"{block} of {s.AsrKnownTotal} rules in Block mode";
        if (audit > 0) text += $", {audit} in Audit";
        if (warn > 0) text += $", {warn} in Warn";
        return text;
    }
}
