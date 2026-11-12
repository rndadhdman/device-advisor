using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Apps;

/// <summary>What the file system said about one path: there, not there, or it would not say.</summary>
public enum PathProbe
{
    Exists,
    Missing,
    Unsure
}

/// <summary>What kind of drive a letter is, for the "drive not available" guard.</summary>
public enum DriveProbe
{
    Fixed,
    NotPresent,
    Removable,
    Network,
    NotReady
}

/// <summary>
/// Everything the parser needs to know about where a value came from, plus seams for the file system and the drive
/// table so the self-test can feed it synthetic strings on any PC.
/// </summary>
public sealed class TargetContext
{
    /// <summary>The value is a command line (program plus arguments), not a bare path.</summary>
    public bool IsCommand { get; init; }

    /// <summary>The entry lives in the 32-bit view: a 32-bit program reading it sees System32 as SysWOW64, %ProgramFiles% as Program Files (x86).</summary>
    public bool Wow64 { get; init; }

    /// <summary>The entry is machine-wide (HKLM), so a per-user variable such as %APPDATA% means a different folder for every user.</summary>
    public bool MachineWide { get; init; }

    public Func<string, PathProbe> Probe { get; init; } = RegistryTargets.ProbeFileSystem;
    public Func<char, DriveProbe> Drive { get; init; } = RegistryTargets.ProbeDrive;

    /// <summary>Environment variables to expand with; null uses the process environment.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    public string WindowsFolder { get; init; } = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
}

/// <summary>
/// The false-positive guards. Turns a registry value into "the file it points at" and decides, conservatively,
/// whether that file is really gone. When anything about the value is unclear the answer is Skipped, not Missing:
/// a registry tool that deletes a live entry is worse than none.
/// </summary>
public static class RegistryTargets
{
    // ------------------------------------------------------------------ reasons (also the self-test's vocabulary)
    public const string WhyWindowsFolder = "inside Windows' own folder";
    public const string WhyPackaged = "a packaged (MSIX / Store) app";
    public const string WhyBareName = "a bare file name found through the search path";
    public const string WhyRelative = "a relative path";
    public const string WhyUserVariable = "a per-user variable in a machine-wide entry";
    public const string WhyUnsetVariable = "an environment variable that is not set here";
    public const string WhyAccess = "could not be read (access denied or not ready)";
    public const string WhyAmbiguous = "could not tell where the program name ends";
    public const string WhyHost = "a command host whose argument cannot be checked safely";
    public const string WhyInstaller = "Windows Installer owns it";
    public const string WhyBadChars = "not a valid file name";
    public const string WhyNetwork = "a network path";
    public const string WhyDrive = "drive not available";

    private static readonly string[] UserVariables =
    {
        "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "HOMEPATH", "HOMEDRIVE", "HOMESHARE", "USERNAME", "USERDOMAIN",
        "ONEDRIVE", "ONEDRIVECONSUMER", "ONEDRIVECOMMERCIAL"
    };

    private static readonly Regex Variable = new(@"%([^%\\/:*?""<>|\s]+)%", RegexOptions.Compiled);
    private static readonly Regex Scheme = new(@"^[a-z][a-z0-9+.\-]+:", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex IconIndex = new(@"^(?<p>.+\.[a-z0-9]{1,5})\s*,\s*-?\d+\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ResourceIndex = new(@",\s*-?\d+\s*$", RegexOptions.Compiled);
    private static readonly Regex ExeExtension = new(@"\.(exe|dll|com|bat|cmd|cpl|scr|msc|ocx|sys|ax|drv|vbs|vbe|js|jse|wsf|wsh|ps1|msi|lnk|pif|tlb|olb|ttf|ttc|otf|fon|fnt|wav|mp3|ico)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Folders packaged apps live in or are virtualised into; their files are not visible as ordinary paths.</summary>
    private static readonly string[] PackagedMarkers =
    {
        @"\WindowsApps\", @"\Program Files\ModifiableWindowsApps\", @"\AppData\Local\Packages\", @"\SystemApps\", @"\InfusedApps\",
        @"\AppData\Local\Microsoft\WindowsApps"
    };

    // ------------------------------------------------------------------ entry point
    /// <summary>Works out what a registry value points at and whether it is there.</summary>
    public static TargetCheck Check(string? raw, TargetContext ctx)
    {
        var s = (raw ?? "").Replace("\0", "").Trim();
        if (s.Length == 0) return new TargetCheck(TargetState.NotAPath, "", "empty");

        // An indirect string ("@%SystemRoot%\system32\shell32.dll,-21787") names a resource inside a file.
        if (s.StartsWith('@'))
        {
            s = ResourceIndex.Replace(s[1..], "").Trim();
            if (s.Length == 0) return new TargetCheck(TargetState.NotAPath, "", "empty");
        }

        if (!TryExpand(s, ctx, out var expanded, out var hadProgramFiles, out var why))
            return new TargetCheck(TargetState.Skipped, s, why);
        s = Normalise(expanded, ctx);

        if (LooksLikeNonPath(s)) return new TargetCheck(TargetState.NotAPath, s, "not a file path");

        string target;
        if (ctx.IsCommand)
        {
            var split = SplitCommand(s, ctx);
            if (split.Reason is not null) return new TargetCheck(TargetState.Skipped, s, split.Reason);
            var hosted = HostedTarget(split.Program, split.Arguments);
            if (hosted.Reason is not null) return new TargetCheck(TargetState.Skipped, split.Program, hosted.Reason);
            target = hosted.Target ?? split.Program;
        }
        else
        {
            target = StripIconIndex(Unquote(s));
        }

        return CheckPath(target, ctx, hadProgramFiles);
    }

    /// <summary>The part of <see cref="Check"/> that judges one plain path.</summary>
    public static TargetCheck CheckPath(string path, TargetContext ctx, bool hadProgramFilesVariable = false)
    {
        var p = Unquote(path).Trim();
        if (p.Length == 0) return new TargetCheck(TargetState.NotAPath, "", "empty");
        if (p.StartsWith(@"\\", StringComparison.Ordinal)) return new TargetCheck(TargetState.DriveUnavailable, p, WhyNetwork);
        if (!p.Contains('\\') && !p.Contains('/')) return new TargetCheck(TargetState.Skipped, p, WhyBareName);
        if (p.IndexOfAny(new[] { '*', '?', '"', '<', '>', '|' }) >= 0) return new TargetCheck(TargetState.Skipped, p, WhyBadChars);
        if (p.Length < 3 || !char.IsAsciiLetter(p[0]) || p[1] != ':' || p[2] != '\\') return new TargetCheck(TargetState.Skipped, p, WhyRelative);
        if (p.IndexOf(':', 2) >= 0) return new TargetCheck(TargetState.Skipped, p, WhyBadChars); // an NTFS stream or junk
        if (IsPackaged(p)) return new TargetCheck(TargetState.Skipped, p, WhyPackaged);

        switch (ctx.Drive(char.ToUpperInvariant(p[0])))
        {
            case DriveProbe.NotPresent: return new TargetCheck(TargetState.DriveUnavailable, p, WhyDrive + $" ({char.ToUpperInvariant(p[0])}: is not connected)");
            case DriveProbe.Removable: return new TargetCheck(TargetState.DriveUnavailable, p, WhyDrive + $" ({char.ToUpperInvariant(p[0])}: is a removable drive)");
            case DriveProbe.Network: return new TargetCheck(TargetState.DriveUnavailable, p, WhyDrive + $" ({char.ToUpperInvariant(p[0])}: is a network drive)");
            case DriveProbe.NotReady: return new TargetCheck(TargetState.DriveUnavailable, p, WhyDrive + $" ({char.ToUpperInvariant(p[0])}: is not ready)");
        }

        var unsure = false;
        foreach (var candidate in Variants(p, ctx, hadProgramFilesVariable))
        {
            switch (ctx.Probe(candidate))
            {
                case PathProbe.Exists: return new TargetCheck(TargetState.Present, candidate, "found");
                case PathProbe.Unsure: unsure = true; break;
            }
        }
        if (unsure) return new TargetCheck(TargetState.Skipped, p, WhyAccess);
        // Missing, but in Windows' own folder: servicing, features on demand and file-system redirection decide what is
        // there, and a 32-bit or packaged reader may see a different file. Windows' entries are never ours to judge.
        if (IsUnder(p, ctx.WindowsFolder)) return new TargetCheck(TargetState.Skipped, p, WhyWindowsFolder);
        return new TargetCheck(TargetState.Missing, p, "not found");
    }

    // ------------------------------------------------------------------ pieces
    /// <summary>Expands %variables%, refusing the ones that would be guesses.</summary>
    private static bool TryExpand(string s, TargetContext ctx, out string expanded, out bool hadProgramFiles, out string why)
    {
        expanded = s;
        why = "";
        hadProgramFiles = false;
        var names = Variable.Matches(s).Select(m => m.Groups[1].Value).ToList();
        if (names.Count == 0) return true;
        foreach (var name in names)
        {
            var upper = name.ToUpperInvariant();
            if (upper is "PROGRAMFILES" or "COMMONPROGRAMFILES" or "PROGRAMFILES(X86)" or "COMMONPROGRAMFILES(X86)") hadProgramFiles = true;
            if (ctx.MachineWide && UserVariables.Contains(upper)) { why = WhyUserVariable; return false; }
        }
        expanded = Variable.Replace(s, m =>
        {
            var name = m.Groups[1].Value;
            // Shell arguments such as %1 and %L are placeholders, not variables.
            if (name.All(char.IsDigit) || name.Length == 1) return m.Value;
            var value = Env(ctx, name);
            return string.IsNullOrEmpty(value) ? m.Value : value;
        });
        var left = Variable.Matches(expanded).Select(m => m.Groups[1].Value)
            .Where(n => !(n.All(char.IsDigit) || n.Length == 1)).ToList();
        if (left.Count > 0) { why = WhyUnsetVariable + " (%" + left[0] + "%)"; return false; }
        return true;
    }

    private static string? Env(TargetContext ctx, string name)
    {
        var value = ctx.Environment is null
            ? System.Environment.GetEnvironmentVariable(name)
            : ctx.Environment.FirstOrDefault(k => string.Equals(k.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        return string.IsNullOrEmpty(value) ? null : value.TrimEnd('\\');
    }

    /// <summary>Native-path prefixes services and drivers use, folded into ordinary Win32 paths.</summary>
    private static string Normalise(string s, TargetContext ctx)
    {
        if (s.StartsWith(@"\??\", StringComparison.Ordinal)) s = s[4..];
        if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) s = @"\\" + s[8..];
        else if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) s = s[4..];
        if (s.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) s = ctx.WindowsFolder.TrimEnd('\\') + s[11..];
        else if (s.StartsWith(@"SystemRoot\", StringComparison.OrdinalIgnoreCase)) s = ctx.WindowsFolder.TrimEnd('\\') + "\\" + s[11..];
        // A driver's ImagePath is often relative to the Windows folder ("System32\drivers\x.sys").
        else if (s.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase) || s.StartsWith(@"SysWOW64\", StringComparison.OrdinalIgnoreCase))
            s = ctx.WindowsFolder.TrimEnd('\\') + "\\" + s;
        return s;
    }

    private static bool LooksLikeNonPath(string s)
    {
        var t = s.TrimStart('"');
        if (t.StartsWith('{') || t.StartsWith("::", StringComparison.Ordinal)) return true;
        // "http:", "ms-settings:", "shell:" — but not "C:\…" (a drive letter is one character).
        return Scheme.IsMatch(t);
    }

    private static string Unquote(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && s[0] == '"')
        {
            var end = s.IndexOf('"', 1);
            return end > 0 ? s.Substring(1, end - 1) : s.Trim('"');
        }
        return s;
    }

    private static string StripIconIndex(string s)
    {
        var m = IconIndex.Match(s);
        return m.Success ? m.Groups["p"].Value : s;
    }

    /// <summary>
    /// Splits a command line into the program and its arguments the way CreateProcess does: a quoted program ends
    /// at its closing quote; an unquoted one is tried at every space, shortest first, and the first that exists
    /// wins. When none exists, the program is the shortest prefix that ends in an executable extension, and if no
    /// prefix does, the command is left alone rather than guessed at.
    /// </summary>
    public static (string Program, string Arguments, string? Reason) SplitCommand(string s, TargetContext ctx)
    {
        s = s.Trim();
        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            if (end < 0) return (s.Trim('"'), "", null);
            return (s.Substring(1, end - 1).Trim(), s[(end + 1)..].Trim(), null);
        }

        var cuts = new List<int>();
        for (var i = 0; i < s.Length; i++)
            if (s[i] == ' ') cuts.Add(i);
        cuts.Add(s.Length);
        if (cuts.Count == 1) return (StripIconIndex(s), "", null);

        // An unquoted command is only probed where it could be a full path; a bare "notepad.exe %1" is never ambiguous.
        var rooted = s.Length >= 3 && s[1] == ':' && s[2] == '\\';
        if (rooted)
        {
            foreach (var cut in cuts)
            {
                var candidate = s[..cut].TrimEnd();
                if (candidate.Length < 3) continue;
                var drive = ctx.Drive(char.ToUpperInvariant(candidate[0]));
                if (drive != DriveProbe.Fixed) break; // the drive guard in CheckPath has the last word
                // Only a file with a program's extension ends the name; "C:\Program" can be a folder.
                if (ExeExtension.IsMatch(candidate) && ctx.Probe(candidate) == PathProbe.Exists)
                    return (candidate, s[cut..].Trim(), null);
                if (!System.IO.Path.HasExtension(candidate) && ctx.Probe(candidate + ".exe") == PathProbe.Exists)
                    return (candidate + ".exe", s[cut..].Trim(), null);
            }
        }
        foreach (var cut in cuts)
        {
            var candidate = StripIconIndex(s[..cut].TrimEnd().TrimEnd(','));
            if (ExeExtension.IsMatch(candidate)) return (candidate, s[cut..].Trim(), null);
        }
        return (s, "", WhyAmbiguous);
    }

    /// <summary>
    /// For a host program (rundll32, regsvr32, wscript…) the file worth checking is its argument, not the host.
    /// Returns the argument's path, or a reason to leave the entry alone.
    /// </summary>
    public static (string? Target, string? Reason) HostedTarget(string program, string arguments)
    {
        var name = System.IO.Path.GetFileName(program.Trim().TrimEnd('\\')).ToLowerInvariant();
        if (name.EndsWith(".exe", StringComparison.Ordinal)) name = name[..^4];
        switch (name)
        {
            case "rundll32":
            {
                // rundll32.exe "C:\x\y.dll",Entry args  /  rundll32 C:\x\y.dll,Entry
                var a = arguments.Trim();
                if (a.Length == 0) return (null, WhyHost);
                string dll;
                if (a.StartsWith('"'))
                {
                    var end = a.IndexOf('"', 1);
                    dll = end > 0 ? a.Substring(1, end - 1) : a.Trim('"');
                }
                else
                {
                    // Unquoted: "C:\Program Files\x\y.dll,Entry" is cut at the comma, not at the space; a space only
                    // ends the DLL name when what comes before it already is one.
                    var comma = a.IndexOf(',');
                    var space = a.IndexOf(' ');
                    dll = comma >= 0 ? a[..comma] : a;
                    if (space >= 0 && space < dll.Length && ExeExtension.IsMatch(a[..space])) dll = a[..space];
                }
                dll = dll.Trim().TrimEnd(',');
                return (dll, null);
            }
            case "regsvr32":
            {
                var token = Tokens(arguments).FirstOrDefault(t => !t.StartsWith('/') && !t.StartsWith('-'));
                return token is null ? (null, WhyHost) : (token, null);
            }
            case "wscript":
            case "cscript":
            {
                var token = Tokens(arguments).FirstOrDefault(t => !t.StartsWith("//", StringComparison.Ordinal) && !t.StartsWith('/'));
                return token is null ? (null, WhyHost) : (token, null);
            }
            case "powershell":
            case "pwsh":
            {
                var tokens = Tokens(arguments).ToList();
                var i = tokens.FindIndex(t => t.Equals("-file", StringComparison.OrdinalIgnoreCase) || t.Equals("-f", StringComparison.OrdinalIgnoreCase));
                return i >= 0 && i + 1 < tokens.Count ? (tokens[i + 1], null) : (null, WhyHost);
            }
            case "msiexec":
                return (null, WhyInstaller);
            case "cmd":
            case "mshta":
            case "explorer":
            case "dllhost":
            case "svchost":
            case "conhost":
            case "control":
            case "sc":
            case "start":
                return (null, WhyHost);
            default:
                return (null, null);
        }
    }

    /// <summary>Splits arguments on spaces, keeping quoted runs together and dropping the quotes.</summary>
    private static IEnumerable<string> Tokens(string arguments)
    {
        var i = 0;
        var s = arguments ?? "";
        while (i < s.Length)
        {
            while (i < s.Length && s[i] == ' ') i++;
            if (i >= s.Length) yield break;
            if (s[i] == '"')
            {
                var end = s.IndexOf('"', i + 1);
                if (end < 0) end = s.Length;
                yield return s.Substring(i + 1, end - i - 1);
                i = end + 1;
            }
            else
            {
                var end = s.IndexOf(' ', i);
                if (end < 0) end = s.Length;
                yield return s[i..end];
                i = end;
            }
        }
    }

    /// <summary>
    /// Every place a path could really mean: System32 seen by a 32-bit reader is SysWOW64, Sysnative is System32 to a
    /// 64-bit one, and %ProgramFiles% expanded by a 32-bit installer is Program Files (x86).
    /// </summary>
    public static IEnumerable<string> Variants(string path, TargetContext ctx, bool hadProgramFilesVariable)
    {
        var win = ctx.WindowsFolder.TrimEnd('\\');
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string> { path };
        string? Swap(string from, string to) =>
            path.StartsWith(win + "\\" + from + "\\", StringComparison.OrdinalIgnoreCase) || path.Equals(win + "\\" + from, StringComparison.OrdinalIgnoreCase)
                ? win + "\\" + to + path[(win.Length + 1 + from.Length)..]
                : null;
        if (Swap("Sysnative", "System32") is { } native) list.Insert(0, native);
        if (Swap("System32", "SysWOW64") is { } wow) list.Add(wow);
        if (Swap("SysWOW64", "System32") is { } sys) list.Add(sys);

        if (hadProgramFilesVariable || ctx.Wow64)
        {
            var pf = Env(ctx, "ProgramW6432") ?? Env(ctx, "ProgramFiles") ?? @"C:\Program Files";
            var pf86 = Env(ctx, "ProgramFiles(x86)") ?? @"C:\Program Files (x86)";
            if (path.StartsWith(pf + "\\", StringComparison.OrdinalIgnoreCase)) list.Add(pf86 + path[pf.Length..]);
            else if (path.StartsWith(pf86 + "\\", StringComparison.OrdinalIgnoreCase)) list.Add(pf + path[pf86.Length..]);
        }
        foreach (var p in list)
            if (seen.Add(p)) yield return p;
    }

    public static bool IsPackaged(string path) => PackagedMarkers.Any(m => path.Contains(m, StringComparison.OrdinalIgnoreCase));

    public static bool IsUnder(string path, string folder)
    {
        if (folder.Length == 0) return false;
        var f = folder.TrimEnd('\\') + "\\";
        return path.StartsWith(f, StringComparison.OrdinalIgnoreCase) || path.Equals(folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ the real file system and drive table
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    private const uint InvalidFileAttributes = 0xFFFFFFFF;

    /// <summary>
    /// Asks the file system directly. "Not found" and "path not found" are the only answers that count as missing:
    /// access denied, a sharing violation, a drive that is not ready or a bad name all mean "do not know".
    /// </summary>
    public static PathProbe ProbeFileSystem(string path)
    {
        try
        {
            var full = path.Length >= 248 && !path.StartsWith(@"\\?\", StringComparison.Ordinal) ? @"\\?\" + path : path;
            var attributes = GetFileAttributesW(full);
            if (attributes != InvalidFileAttributes) return PathProbe.Exists;
            var error = Marshal.GetLastWin32Error();
            return error is 2 or 3 ? PathProbe.Missing : PathProbe.Unsure;
        }
        catch
        {
            return PathProbe.Unsure;
        }
    }

    private static readonly Dictionary<char, (DriveProbe Probe, DateTime At)> DriveCache = new();

    /// <summary>What a drive letter is right now. Cached for a minute so a scan does not ask the same drive 10,000 times.</summary>
    public static DriveProbe ProbeDrive(char letter)
    {
        lock (DriveCache)
        {
            if (DriveCache.TryGetValue(letter, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(1)) return hit.Probe;
        }
        DriveProbe result;
        try
        {
            var root = letter + @":\";
            if (!Directory.GetLogicalDrives().Any(d => string.Equals(d, root, StringComparison.OrdinalIgnoreCase)))
                result = DriveProbe.NotPresent;
            else
            {
                var info = new DriveInfo(root);
                result = info.DriveType switch
                {
                    DriveType.Network => DriveProbe.Network,
                    DriveType.Removable or DriveType.CDRom => DriveProbe.Removable,
                    DriveType.NoRootDirectory => DriveProbe.NotPresent,
                    DriveType.Unknown => DriveProbe.NotReady,
                    _ => info.IsReady ? DriveProbe.Fixed : DriveProbe.NotReady
                };
            }
        }
        catch
        {
            result = DriveProbe.NotReady;
        }
        lock (DriveCache) DriveCache[letter] = (result, DateTime.UtcNow);
        return result;
    }
}
