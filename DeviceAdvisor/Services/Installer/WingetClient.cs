using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Installer;

/// <summary>
/// WinGet through the embedded Microsoft.WinGet.Client module (its Windows PowerShell half), ported from AppDeploy's
/// <c>Program.Run</c>. A <see cref="Session"/> extracts the module once into a per-run temp folder that only the
/// current identity can open, runs <c>Worker.ps1</c> in Windows PowerShell 5.1 for each action, and deletes the folder
/// when it is disposed. The module returns structured results (status, reboot required, installer error codes) and
/// works under SYSTEM, which winget.exe does not.
/// </summary>
public static class WingetClient
{
    /// <summary>SHA-512 of the embedded client.zip; the same value the build checks (WinGetClientSha512 in the csproj).</summary>
    public const string ModuleSha512 = "F5kypQ0w4fxkbWvKMYl9V1Smvaknd7fnsSs8cm4VwRJTu1ZcVSg/IPHDtdiAKMQnwtgf2ogCgTvtMMYZko4tBw==";

    public const string ModuleVersion = "1.29.380";


    private const string Prefix = "DEVICEADVISOR_WINGET_";

    /// <summary>A WinGet package ID, as AppDeploy accepted them.</summary>
    private static readonly Regex IdPattern = new(@"\A[\p{L}\p{N}][\p{L}\p{N}._+&!@,()-]*\z", RegexOptions.Compiled);

    /// <summary>A BCP 47 language tag ("en-US", "de", "zh-Hans-CN").</summary>
    private static readonly Regex LocalePattern = new(@"\A[a-zA-Z]{2,3}(?:-[A-Za-z0-9]{2,8})*\z", RegexOptions.Compiled);

    private static readonly string[] ReadOnlyActions = { "inventory", "search", "detect" };
    private static readonly string[] Actions = { "inventory", "search", "detect", "install", "update", "repair", "uninstall", "update-batch" };

    public static bool IsValidId(string? id) => !string.IsNullOrEmpty(id) && id.Length <= 128 && IdPattern.IsMatch(id);

    public static bool IsValidLocale(string? locale) => !string.IsNullOrEmpty(locale) && LocalePattern.IsMatch(locale);

    public static bool IsReadOnlyAction(string action) => ReadOnlyActions.Contains(action);

    /// <summary>The self-test and --screenshots (<see cref="InstallerTestMode"/>): every action that changes something with the real module is refused.</summary>
    public static bool ReadOnlyMode => InstallerTestMode.Active;

    public static string PowerShellPath => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    public static bool IsAvailable => File.Exists(PowerShellPath);

    public static string ActionFor(WingetVerb verb) => verb switch
    {
        WingetVerb.Install => "install",
        WingetVerb.Update => "update",
        WingetVerb.Repair => "repair",
        _ => "uninstall"
    };

    /// <summary>Checks the arguments the way AppDeploy's command line did; null when they are fine.</summary>
    public static string? Validate(string action, string value, string locale, string scope)
    {
        if (!Actions.Contains(action)) return "Unknown action: " + action;
        switch (action)
        {
            case "inventory":
                break;
            case "search":
                if (string.IsNullOrWhiteSpace(value) || value.Length > 100 || value.Any(char.IsControl)) return "The search text is empty, too long or has control characters.";
                break;
            case "update-batch":
                var ids = value.Split(';', StringSplitOptions.RemoveEmptyEntries);
                if (ids.Length == 0 || ids.Any(i => !IsValidId(i))) return "Not a valid list of package IDs: " + value;
                break;
            default:
                if (!IsValidId(value)) return "Not a valid package ID: " + value;
                break;
        }
        if (locale.Length > 0 && !IsValidLocale(locale)) return "Not a valid locale: " + locale;
        if (scope.Length > 0 && scope is not ("User" or "System")) return "Not a valid scope: " + scope;
        return null;
    }

    /// <summary>One action in a session of its own (the module is extracted and removed around it).</summary>
    public static async Task<WingetRun> RunAsync(string action, string value, string locale = "", string scope = "", CancellationToken ct = default, TimeSpan? timeout = null)
    {
        try
        {
            using var session = Session.Open();
            return await session.RunAsync(action, value, locale, scope, ct, timeout);
        }
        catch (Exception ex)
        {
            return new WingetRun(WingetRun.FailureCode, "", ex.Message);
        }
    }

    // ------------------------------------------------------------------ the session
    public sealed class Session : IDisposable
    {
        private readonly string _moduleFolder;
        private readonly string _script;
        private int _disposed;

        private Session(string folder, string moduleFolder, bool isMock)
        {
            Folder = folder;
            _moduleFolder = moduleFolder;
            IsMock = isMock;
            _script = WorkerScript();
        }

        /// <summary>The per-run folder (deleted on Dispose).</summary>
        public string Folder { get; }

        /// <summary>True for a session over a stand-in module (the self-test's exit-code scenarios).</summary>
        public bool IsMock { get; }

        public string ModuleFolder => _moduleFolder;

        /// <summary>Extracts the embedded module, after checking its SHA-512, into a new folder only this identity can open.</summary>
        public static Session Open()
        {
            var folder = CreatePrivateFolder();
            try
            {
                var module = Path.Combine(folder, "module");
                ExtractModule(module);
                return new Session(folder, module, false);
            }
            catch
            {
                TryDelete(folder);
                throw;
            }
        }

        /// <summary>A session whose worker imports the module in <paramref name="moduleFolder"/> instead (the self-test's mock).</summary>
        internal static Session OpenWithModule(string moduleFolder) => new(CreatePrivateFolder(), moduleFolder, true);

        /// <summary>
        /// Runs one action. Read-only actions (inventory, search, detect) are ended on cancel or after
        /// <paramref name="timeout"/>; an install, update, repair or uninstall is never ended halfway, so cancel only
        /// takes effect between actions, which the caller handles.
        /// </summary>
        public async Task<WingetRun> RunAsync(string action, string value, string locale = "", string scope = "", CancellationToken ct = default, TimeSpan? timeout = null)
        {
            if (Validate(action, value, locale, scope) is { } bad) return new WingetRun(WingetRun.BadArguments, "", bad);
            var readOnly = IsReadOnlyAction(action);
            if (!readOnly && !IsMock && ReadOnlyMode)
                return new WingetRun(WingetRun.BadArguments, "", $"Refused: {action} is not allowed in the self-test or --screenshots (read-only test mode).");
            if (!IsAvailable) return new WingetRun(WingetRun.FailureCode, "", "Windows PowerShell 5.1 was not found at " + PowerShellPath + ".");

            var info = new ProcessStartInfo(PowerShellPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Folder
            };
            foreach (var a in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(_script)) })
                info.ArgumentList.Add(a);
            // A PowerShell 7 parent passes its own module path on; Windows PowerShell rebuilds its default without it.
            info.Environment.Remove("PSModulePath");
            info.Environment[Prefix + "ACTION"] = action;
            info.Environment[Prefix + "VALUE"] = value;
            info.Environment[Prefix + "LOCALE"] = locale;
            info.Environment[Prefix + "SCOPE"] = scope;
            info.Environment[Prefix + "MODULE"] = _moduleFolder;

            var sw = Stopwatch.StartNew();
            Log.Debug("app-install", $"Worker: {action} {value}" + (locale.Length > 0 ? " locale " + locale : "") + (scope.Length > 0 ? " scope " + scope : "") + (IsMock ? " (mock module)" : ""));
            using var child = Process.Start(info) ?? throw new InvalidOperationException("Windows PowerShell did not start.");
            var output = child.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = child.StandardError.ReadToEndAsync(CancellationToken.None);
            if (readOnly)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(timeout ?? TimeSpan.FromMinutes(10));
                try
                {
                    await child.WaitForExitAsync(limit.Token);
                }
                catch (OperationCanceledException)
                {
                    try
                    {
                        child.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                    }
                    var why = ct.IsCancellationRequested ? "Cancelled." : $"Timed out after {(timeout ?? TimeSpan.FromMinutes(10)).TotalMinutes:N0} minute(s).";
                    return new WingetRun(WingetRun.FailureCode, "", why);
                }
            }
            else
            {
                await child.WaitForExitAsync(CancellationToken.None);
            }
            var run = new WingetRun(child.ExitCode, await output, await error) { Action = action };
            Log.Debug("app-install", $"Worker: {action} {value} exit {run.Code} after {sw.Elapsed.TotalSeconds:N1} s" + (run.ErrorText.Length > 0 ? ": " + run.ErrorText : ""));
            return run;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            TryDelete(Folder);
        }
    }

    // ------------------------------------------------------------------ extraction
    /// <summary>A new folder under %TEMP% with a protected ACL: full control for the current identity, nothing else.</summary>
    internal static string CreatePrivateFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-winget-" + Guid.NewGuid().ToString("N"));
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        using var me = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new FileSystemAccessRule(me.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(folder).Create(acl);
        return folder;
    }

    /// <summary>The SHA-512 (base64) of the embedded module zip.</summary>
    public static string EmbeddedModuleHash()
    {
        using var stream = CatalogStore.OpenResource("Installer.client.zip");
        return Convert.ToBase64String(SHA512.HashData(stream));
    }

    /// <summary>Writes the net48 module, its manifest and its formats into <paramref name="target"/>, refusing a zip that is not the reviewed one.</summary>
    internal static void ExtractModule(string target)
    {
        using var stream = CatalogStore.OpenResource("Installer.client.zip");
        var hash = Convert.ToBase64String(SHA512.HashData(stream));
        if (!string.Equals(hash, ModuleSha512, StringComparison.Ordinal))
            throw new InvalidDataException("The embedded WinGet module does not match its recorded SHA-512; nothing was run.");
        stream.Position = 0;
        Directory.CreateDirectory(target);
        var root = Path.GetFullPath(target).TrimEnd('\\') + "\\";
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (!(name.StartsWith("net48/", StringComparison.Ordinal) || name is "Microsoft.WinGet.Client.psd1" or "Format.ps1xml")) continue;
            if (name.EndsWith('/')) continue;
            var file = Path.GetFullPath(Path.Combine(target, name));
            if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Unsafe path in the module zip: " + name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var source = entry.Open();
            using var output = File.Create(file);
            source.CopyTo(output);
        }
    }

    /// <summary>The worker, without its comment lines (it travels as -EncodedCommand, which has a length limit).</summary>
    internal static string WorkerScript()
    {
        using var reader = new StreamReader(CatalogStore.OpenResource("Installer.Worker.ps1"), Encoding.UTF8);
        var lines = reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#'));
        return string.Join("\n", lines);
    }

    private static void TryDelete(string folder)
    {
        for (var i = 0; i < 3; i++)
        {
            try
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(200);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
        Log.Warn("app-install", "Could not remove the WinGet module folder " + folder);
    }

    // ------------------------------------------------------------------ reading results
    /// <summary>Inventory lines: Id, Name, InstalledVersion, AvailableVersion, UpdateAvailable (0/1), Source.</summary>
    public static List<InstalledPackage> ParseInventory(WingetRun run)
    {
        var list = new List<InstalledPackage>();
        foreach (var line in run.DataLines)
        {
            var p = line.Split('\t');
            if (p.Length < 5 || p[0].Length == 0) continue;
            list.Add(new InstalledPackage
            {
                Id = p[0],
                Name = p[1].Trim(),
                InstalledVersion = p[2].Trim(),
                AvailableVersion = p[3].Trim(),
                UpdateAvailable = p[4].Trim() == "1",
                Source = p.Length > 5 ? p[5].Trim() : ""
            });
        }
        return list;
    }

    /// <summary>Search lines: Id, Name, Version.</summary>
    public static List<OnlinePackage> ParseSearch(WingetRun run) =>
        run.DataLines.Select(l => l.Split('\t')).Where(p => p.Length >= 3 && p[0].Length > 0)
            .Select(p => new OnlinePackage(p[0], p[1].Trim(), p[2].Trim())).ToList();

    /// <summary>What one action's run means for the app, as its row and the batch summary say it.</summary>
    public static string Describe(WingetRun run, WingetVerb verb)
    {
        var done = verb switch
        {
            WingetVerb.Install => "Installed",
            WingetVerb.Update => "Updated",
            WingetVerb.Repair => "Repaired",
            _ => "Uninstalled"
        };
        return run.Outcome switch
        {
            WingetOutcome.Succeeded => done,
            WingetOutcome.AlreadyInstalled => "Already installed" + (run.ResultLine.Detail.Length > 0 ? " (" + run.ResultLine.Detail + ")" : ""),
            WingetOutcome.AlreadyAbsent => "Already absent",
            WingetOutcome.NoUpdate => "No update available",
            WingetOutcome.RebootRequired => done + ", restart needed",
            WingetOutcome.Refused => "Not run: " + run.ErrorText,
            _ => "Failed: " + (run.ErrorText.Length > 0 ? run.ErrorText : "exit code " + run.Code)
        };
    }

    public static ActionResult ToActionResult(WingetRun run, WingetVerb verb, string name) =>
        new(run.IsSuccess, name + ": " + Describe(run, verb));
}
