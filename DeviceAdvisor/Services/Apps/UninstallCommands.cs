using System.IO;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// Turns an uninstall entry into the exact process to start. Pure string work plus an optional file-exists probe, so
/// every rule can be checked on synthetic strings. Nothing here runs anything.
/// </summary>
/// <remarks>
/// The order follows what the entry promises: a Store package is removed through the package API; the publisher's
/// QuietUninstallString wins when quiet mode is chosen and there is one; a Windows Installer product is removed with
/// <c>msiexec /x {ProductCode}</c> (an <c>/I</c> in the registered command is turned into <c>/X</c>, because some
/// packages register their maintenance dialog rather than a removal); anything else runs its UninstallString.
/// Commands are never handed to a shell as one string: the program is split from its arguments, and only .cmd and
/// .bat files go through cmd.exe, because nothing else can run them.
/// </remarks>
public static class UninstallCommands
{
    private static readonly Regex ProductCodeRx = new(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}", RegexOptions.Compiled);

    /// <summary>The msiexec switch that names the product: /I, /X, /uninstall or /package, with or without a space.</summary>
    private static readonly Regex MsiSwitchRx = new(@"(?:^|\s)[/-](?:i|x|uninstall|package)\s*""?(\{[0-9A-Fa-f-]{36}\})""?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Extensions a command's program can have; the first one followed by a space or the end ends the path.</summary>
    private static readonly Regex ProgramEndRx = new(@"\.(exe|cmd|bat|com)(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>A package full name: letters, digits, dots, dashes, underscores and the tilde. Anything else is refused.</summary>
    private static readonly Regex PackageNameRx = new(@"^[A-Za-z0-9][A-Za-z0-9._~-]{2,250}$", RegexOptions.Compiled);

    /// <summary>
    /// Splits a registered command line into its program and its arguments. Handles a quoted program path, an
    /// unquoted path with spaces in it ("C:\Program Files\Foo\uninst.exe /S"), environment variables, and a bare
    /// program name that Windows will search for ("MsiExec.exe /X{…}", "rundll32.exe …"). Returns null for an empty
    /// or unterminated command. <paramref name="exists"/> lets a real path win over an earlier ".exe " lookalike.
    /// </summary>
    public static (string program, string args)? Split(string? command, Func<string, bool>? exists = null)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var c = Environment.ExpandEnvironmentVariables(command.Trim());

        if (c.StartsWith('"'))
        {
            var close = c.IndexOf('"', 1);
            if (close <= 1) return null; // unterminated or empty quotes: refuse rather than guess
            var program = c[1..close].Trim();
            if (program.Length == 0) return null;
            return (program, c[(close + 1)..].Trim());
        }

        // Unquoted: the program ends at the first ".exe" (".cmd", ".bat", ".com") followed by a space or the end.
        // When several qualify ("C:\Tools\a.exe dir\b.exe /x"), the first one that exists on disk wins.
        var matches = ProgramEndRx.Matches(c);
        if (matches.Count > 0)
        {
            var chosen = matches[0];
            if (exists is not null)
                foreach (Match m in matches)
                {
                    var candidate = c[..(m.Index + m.Length)];
                    if (Safe(exists, candidate))
                    {
                        chosen = m;
                        break;
                    }
                }
            var end = chosen.Index + chosen.Length;
            return (c[..end].Trim(), c[end..].Trim());
        }

        // No extension at all: the whole thing, if it is a file; otherwise up to the first space.
        if (exists is not null && Safe(exists, c)) return (c, "");
        var space = c.IndexOf(' ');
        return space > 0 ? (c[..space], c[(space + 1)..].Trim()) : (c, "");
    }

    private static bool Safe(Func<string, bool> exists, string path)
    {
        try
        {
            return exists(path);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when the program is msiexec, by name or by full path.</summary>
    public static bool IsMsiexec(string program)
    {
        var name = Path.GetFileName(program.Trim().Trim('"'));
        return name.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("msiexec", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The product code an msiexec command names (after /I, /X, /uninstall or /package), or null.</summary>
    public static string? MsiProductCode(string? command)
    {
        var split = Split(command);
        if (split is null || !IsMsiexec(split.Value.program)) return null;
        var m = MsiSwitchRx.Match(" " + split.Value.args);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    /// <summary><c>msiexec.exe /x {code}</c>, plus <c>/qb /norestart</c> in quiet mode: a progress bar, no questions, no restart mid-batch.</summary>
    public static UninstallCommand Msi(string productCode, bool quiet, string source)
    {
        var code = productCode.Trim().ToUpperInvariant();
        var args = "/x " + code + (quiet ? " /qb /norestart" : "");
        var msiexec = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");
        return new UninstallCommand
        {
            Kind = UninstallKind.Msi,
            Application = msiexec,
            Program = msiexec,
            Arguments = args,
            CommandLine = Quote(msiexec) + " " + args,
            Source = source,
            Silent = quiet
        };
    }

    /// <summary>
    /// Removes a Store package for this account. The package name is checked against the characters a package full
    /// name may hold before it goes anywhere near a command line; afterwards the script asks Windows whether the package
    /// is still there and exits 3 if it is, so "removed" is Windows' answer and not an assumption.
    /// </summary>
    public static UninstallCommand Store(string packageFullName)
    {
        if (!PackageNameRx.IsMatch(packageFullName))
            return None("The package name contains characters a Store package name cannot have, so it was not passed to PowerShell.");
        var script = $"$ErrorActionPreference='Stop'; Remove-AppxPackage -Package '{packageFullName}'; " +
                     $"if (Get-AppxPackage | Where-Object {{ $_.PackageFullName -eq '{packageFullName}' }}) {{ exit 3 }}";
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        var args = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + script + "\"";
        return new UninstallCommand
        {
            Kind = UninstallKind.Store,
            Application = powershell,
            Program = powershell,
            Arguments = args,
            CommandLine = Quote(powershell) + " " + args,
            Source = "Store package",
            Silent = true
        };
    }

    public static UninstallCommand None(string reason) => new() { Kind = UninstallKind.None, Reason = reason };

    /// <summary>
    /// The command for one application. <paramref name="quiet"/>: use the publisher's silent command, and /qb for
    /// Windows Installer. <paramref name="exists"/> is the file probe used to split unquoted paths (null in unit tests).
    /// </summary>
    public static UninstallCommand Build(SoftwareItem s, bool quiet, Func<string, bool>? exists = null)
    {
        if (s.IsStoreApp) return Store(s.PackageFullName);
        if (s.NoRemove) return None("The publisher marked this application as not removable.");

        if (quiet && s.QuietUninstallString.Length > 0)
            return FromString(s.QuietUninstallString, quiet: true, "QuietUninstallString", exists);

        if (s.IsMsi && s.ProductCode.Length > 0 && ProductCodeRx.IsMatch(s.ProductCode))
            return Msi(s.ProductCode, quiet, "ProductCode (Windows Installer)");

        if (s.UninstallString.Length > 0)
            return FromString(s.UninstallString, quiet, "UninstallString", exists);

        return None(s.QuietUninstallString.Length > 0
            ? "Only a quiet uninstall command is registered. Turn on quiet mode in Settings to use it."
            : "This application does not register an uninstall command.");
    }

    /// <summary>One registered command line made into a process: msiexec rewritten to /x, scripts through cmd.exe, the rest as is.</summary>
    public static UninstallCommand FromString(string command, bool quiet, string source, Func<string, bool>? exists = null)
    {
        var split = Split(command, exists);
        if (split is null) return None("The registered command could not be read safely (" + Fmt.Truncate(command, 120) + ").");
        var (program, args) = split.Value;

        if (IsMsiexec(program))
        {
            var code = MsiProductCode(command);
            if (code is not null) return Msi(code, quiet, source + " (Windows Installer)");
            return None("The registered msiexec command names no product code, so it was not run: " + Fmt.Truncate(command, 120));
        }

        var ext = Path.GetExtension(program);
        if (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var cmd = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } spec ? spec : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            // cmd /c strips one pair of outer quotes, so the whole line is wrapped once more: ""C:\a b\x.cmd" /y".
            var inner = Quote(program) + (args.Length > 0 ? " " + args : "");
            return new UninstallCommand
            {
                Kind = UninstallKind.Script,
                Application = cmd,
                Program = program,
                Arguments = args,
                CommandLine = Quote(cmd) + " /d /c \"" + inner + "\"",
                Source = source,
                Silent = quiet && source == "QuietUninstallString"
            };
        }

        // A full path is passed as the application name; a bare name ("rundll32.exe") is left for Windows to search.
        var full = Path.IsPathRooted(program);
        return new UninstallCommand
        {
            Kind = UninstallKind.Program,
            Application = full ? program : null,
            Program = program,
            Arguments = args,
            CommandLine = Quote(program) + (args.Length > 0 ? " " + args : ""),
            Source = source,
            Silent = quiet && source == "QuietUninstallString"
        };
    }

    private static string Quote(string s) => "\"" + s.Trim('"') + "\"";
}
