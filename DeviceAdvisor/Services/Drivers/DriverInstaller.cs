using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Apps;

namespace DeviceAdvisor.Services.Drivers;

public sealed class DriverInstallOptions
{
    /// <summary>Download and verify only; nothing is run.</summary>
    public bool DownloadOnly { get; init; }

    public bool CreateRestorePoint { get; init; } = true;

    /// <summary>Export the device's current third-party package before replacing it.</summary>
    public bool BackupCurrent { get; init; } = true;

    /// <summary>BIOS and firmware may be installed (one at a time).</summary>
    public bool AllowFirmware { get; init; }

    /// <summary>The user said yes to suspending BitLocker on the system drive for one restart (firmware only).</summary>
    public bool SuspendBitLocker { get; init; }

    public IReadOnlyList<DeviceRecord> Devices { get; init; } = Array.Empty<DeviceRecord>();
    public SystemIdentity? Identity { get; init; }
}

public sealed class DriverInstallStep
{
    public string Name { get; init; } = "";
    public bool Ok { get; init; }
    public string Detail { get; init; } = "";
    public override string ToString() => (Ok ? "✓ " : "✗ ") + Name + (Detail.Length > 0 ? ": " + Detail : "");
}

/// <summary>What happened to one package: each step (download, hash, signature, backup, install) and the outcome.</summary>
public sealed class DriverInstallItem
{
    public required DriverOffer Offer { get; init; }
    public List<DriverFinding> Findings { get; } = new();
    public List<DriverInstallStep> Steps { get; } = new();
    public bool Ok { get; set; }

    /// <summary>It worked, but not as asked (pnputil added the package and Windows kept the current driver).</summary>
    public bool Warning { get; set; }

    public bool RebootRequired { get; set; }
    public string FilePath { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Signer { get; set; } = "";
    public string Message { get; set; } = "";
    public string Title => Offer.Title.Length > 0 ? Offer.Title : Findings.FirstOrDefault()?.Title ?? "Package";

    internal void Step(string name, bool ok, string detail = "")
    {
        Steps.Add(new DriverInstallStep { Name = name, Ok = ok, Detail = detail });
        if (!ok) Message = name + ": " + detail;
    }
}

public sealed class DriverInstallRun
{
    public string RunId { get; init; } = "";
    public string Folder { get; init; } = "";
    public List<DriverInstallItem> Items { get; } = new();
    public string RestorePoint { get; set; } = "";
    public string BackupNote { get; set; } = "";
    public string BackupFolder { get; set; } = "";
    public bool RebootRequired => Items.Any(i => i.RebootRequired);
    public bool Ok => Items.Count > 0 && Items.All(i => i.Ok);
}

/// <summary>
/// Download → verify → install for Driver Finder. Downloads only from HTTPS on the source's allowed hosts, checks the
/// catalog's hash, checks the Authenticode signature of every .exe/.msi/.cab (unsigned executables are refused, the
/// signer is recorded), then installs by kind: pnputil for INF packages, the vendor installer with its silent switch
/// (or interactively), msiexec, or the Windows Update Agent. A restore point and a backup of the current third-party
/// package come first. Every step goes to the action log.
/// </summary>
public static class DriverInstaller
{
    private const string AppKey = DriverFinderService.AppKey;

    public static bool IsFirmware(DriverOffer o) => o.Category is DriverCategory.Bios or DriverCategory.Firmware;

    /// <summary>Why this finding cannot be installed with these options, or null when it can.</summary>
    public static string? InstallRefusal(DriverFinding f, bool allowFirmware, bool fromDisk)
    {
        if (f.Best is not { } o) return "No source offers a package for it.";
        if (o.InstallKind == DriverInstallKind.Manual) return "The maker only offers it on a web page: use Open vendor page.";
        if (o.InstallKind == DriverInstallKind.WindowsUpdate && o.Payload is null)
            return fromDisk ? "This is the saved report; scan again so Windows Update can install it." : "Windows Update no longer holds this update; scan again.";
        if (IsFirmware(o) && !allowFirmware)
            return "BIOS and firmware installs are off in Settings. You can download it and open its page.";
        return null;
    }

    /// <summary>Why this finding cannot be downloaded, or null when it can.</summary>
    public static string? DownloadRefusal(DriverFinding f)
    {
        if (f.Best is not { } o) return "No source offers a package for it.";
        if (o.InstallKind == DriverInstallKind.WindowsUpdate) return "Windows Update downloads its own updates while it installs them.";
        if (o.DownloadUrl.Length == 0) return "The maker gives no direct download: use Open vendor page.";
        return CheckUrl(o);
    }

    /// <summary>Null when the offer's download URL is HTTPS and on its source's allowed hosts; the reason otherwise.</summary>
    public static string? CheckUrl(DriverOffer o)
    {
        if (!o.DownloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "The download link is not HTTPS, so it is refused.";
        var source = DriverFinderService.Find(o.SourceKey);
        if (source is null) return $"The source \"{o.SourceKey}\" is not known, so its download hosts cannot be checked.";
        return DriverHttp.IsAllowedHost(o.DownloadUrl, source.AllowedDownloadHosts)
            ? null
            : $"The download link is not on {source.Name}'s own site ({string.Join(", ", source.AllowedDownloadHosts)}), so it is refused.";
    }

    // ================================================================== the pipeline
    public static async Task<DriverInstallRun> RunAsync(IReadOnlyList<DriverFinding> findings, DriverInstallOptions options, IProgress<string>? progress,
        CancellationToken ct)
    {
        var runId = AppPaths.NewRunId();
        var run = new DriverInstallRun { RunId = runId, Folder = Path.Combine(DriverHttp.DownloadDir, runId) };

        // One item per distinct package: a chipset INF that matched twenty devices is installed once.
        foreach (var f in findings)
        {
            if (f.Best is not { } offer) continue;
            var item = run.Items.FirstOrDefault(i => ReferenceEquals(i.Offer, offer)
                                                     || (i.Offer.SourceKey == offer.SourceKey && i.Offer.Title == offer.Title && i.Offer.Version == offer.Version
                                                         && i.Offer.DownloadUrl == offer.DownloadUrl));
            if (item is null) run.Items.Add(item = new DriverInstallItem { Offer = offer });
            item.Findings.Add(f);
        }

        var firmwareCount = run.Items.Count(i => IsFirmware(i.Offer));
        var preparedInstall = false;
        foreach (var item in run.Items)
        {
            ct.ThrowIfCancellationRequested();
            var o = item.Offer;
            progress?.Report(item.Title + "…");

            // ---- refusals that need no download --------------------------------------------------------------------
            if (!options.DownloadOnly)
            {
                if (IsFirmware(o) && !options.AllowFirmware) { Refuse(item, "Firmware", "BIOS and firmware installs are off in Settings."); continue; }
                if (IsFirmware(o) && run.Items.Count > 1)
                {
                    Refuse(item, "Firmware", firmwareCount > 1 ? "Install BIOS and firmware one at a time." : "BIOS and firmware are never installed in a batch; install it on its own.");
                    continue;
                }
                if (o.InstallKind != DriverInstallKind.Manual && !Elevation.IsElevated())
                {
                    Refuse(item, "Administrator", "Installing drivers needs administrator rights. Use “Restart as administrator”, or Download only.");
                    continue;
                }
            }

            switch (o.InstallKind)
            {
                case DriverInstallKind.Manual:
                    OpenPage(item);
                    continue;
                case DriverInstallKind.WindowsUpdate when options.DownloadOnly:
                    Refuse(item, "Download", "Windows Update downloads its own updates while it installs them; use Download & install.");
                    continue;
                case DriverInstallKind.WindowsUpdate:
                    if (!preparedInstall) { await PrepareAsync(run, options, progress, ct).ConfigureAwait(false); preparedInstall = true; }
                    await InstallWindowsUpdateAsync(item, progress, ct).ConfigureAwait(false);
                    continue;
            }

            // ---- download and verify ---------------------------------------------------------------------------------
            if (!await DownloadAsync(run, item, progress, ct).ConfigureAwait(false)) continue;
            if (options.DownloadOnly)
            {
                item.Ok = true;
                item.Message = "Downloaded and verified: " + item.FilePath;
                continue;
            }

            // ---- install -----------------------------------------------------------------------------------------------
            if (!preparedInstall) { await PrepareAsync(run, options, progress, ct).ConfigureAwait(false); preparedInstall = true; }
            if (IsFirmware(o) && options.SuspendBitLocker)
            {
                var bl = await SuspendBitLockerAsync(ct).ConfigureAwait(false);
                item.Step("Suspend BitLocker", bl.Ok, bl.Message);
                if (!bl.Ok) { item.Ok = false; continue; }
            }
            await InstallFileAsync(item, progress, ct).ConfigureAwait(false);
        }

        Log.Info(AppKey, $"Install run {runId}: {run.Items.Count(i => i.Ok)} of {run.Items.Count} ok" + (run.RebootRequired ? ", restart required" : "") +
                         (options.DownloadOnly ? " (download only)" : ""));
        return run;
    }

    private static void Refuse(DriverInstallItem item, string step, string why)
    {
        item.Step(step, false, why);
        item.Ok = false;
        ActionLog.Write(AppKey, "install", item.Title, 0, "refused: " + why);
    }

    private static void OpenPage(DriverInstallItem item)
    {
        var url = item.Offer.InfoUrl.Length > 0 ? item.Offer.InfoUrl : item.Offer.DownloadUrl;
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            item.Step("Open vendor page", false, "The maker gives no HTTPS page for it.");
            return;
        }
        var r = ManagementService.Open(url);
        item.Step("Open vendor page", r.Ok, r.Ok ? url : r.Message);
        item.Ok = r.Ok;
        item.Warning = true;
        item.Message = "No automatic install for this one; its page was opened in the browser.";
        ActionLog.Write(AppKey, "open-page", item.Title, 0, r.Ok ? url : r.Message);
    }

    /// <summary>Restore point and the pre-install backup, once per run, before the first install.</summary>
    private static async Task PrepareAsync(DriverInstallRun run, DriverInstallOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        if (options.CreateRestorePoint)
        {
            progress?.Report("Creating a restore point…");
            var throttle = RestorePoints.ThrottleReason();
            if (throttle is not null)
            {
                run.RestorePoint = "No new restore point: " + throttle;
            }
            else
            {
                var rp = await Task.Run(() => RestorePoints.Create("Device Advisor: before installing drivers"), ct).ConfigureAwait(false);
                run.RestorePoint = rp.Message;
            }
        }
        else run.RestorePoint = "No restore point (turned off in Settings).";

        if (!options.BackupCurrent)
        {
            run.BackupNote = "No backup of the current drivers (turned off in Settings).";
            return;
        }
        var infs = run.Items.SelectMany(i => i.Findings).Select(f => f.Device).Where(d => d is { IsThirdPartyPackage: true })
            .Select(d => d!.InfName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (infs.Count == 0)
        {
            run.BackupNote = "Nothing to back up: the devices use Windows' own drivers or none.";
            return;
        }
        progress?.Report($"Backing up the current driver package(s): {string.Join(", ", infs)}…");
        var titles = string.Join(", ", run.Items.Select(i => i.Title).Take(3)) + (run.Items.Count > 3 ? $" and {run.Items.Count - 3} more" : "");
        var (result, backup) = await DriverBackupService.BackupPackagesAsync(infs, "Before installing " + titles, options.Devices, options.Identity, progress, ct)
            .ConfigureAwait(false);
        run.BackupNote = result.Message;
        run.BackupFolder = backup?.Folder ?? "";
    }

    // ================================================================== download + verify
    private static async Task<bool> DownloadAsync(DriverInstallRun run, DriverInstallItem item, IProgress<string>? progress, CancellationToken ct)
    {
        var o = item.Offer;
        var refusal = o.DownloadUrl.Length == 0 ? "There is no download link." : CheckUrl(o);
        if (refusal is not null)
        {
            Refuse(item, "Download", refusal);
            return false;
        }
        var folder = Path.Combine(run.Folder, DriverHttp.SafeName(Fmt.Truncate((o.SourceKey + "-" + o.Title + "-" + o.Version).Replace(' ', '_'), 80).TrimEnd('…')));
        var file = Path.Combine(folder, FileNameFor(o));
        item.Folder = folder;
        item.FilePath = file;
        try
        {
            await DriverHttp.DownloadAsync(o.DownloadUrl, file, ct, progress, DownloadHeadersOf(o)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            item.Step("Download", false, ex.Message);
            ActionLog.Write(AppKey, "download", o.DownloadUrl, 0, "failed: " + ex.Message);
            return false;
        }
        var size = new FileInfo(file).Length;
        item.Step("Download", true, $"{Fmt.Bytes(size)} from {new Uri(o.DownloadUrl).Host}");
        ActionLog.Write(AppKey, "download", o.DownloadUrl, size, "ok → " + file);

        // ---- hash -----------------------------------------------------------------------------------------------------
        var hash = await Task.Run(() => VerifyHash(file, o), ct).ConfigureAwait(false);
        if (hash.Checked)
        {
            item.Step("Hash", hash.Ok, hash.Detail);
            ActionLog.Write(AppKey, "verify", file, size, (hash.Ok ? "hash ok: " : "hash MISMATCH: ") + hash.Detail);
            if (!hash.Ok)
            {
                TryDeleteFile(file);
                return false;
            }
        }
        else item.Step("Hash", true, "The catalog gives no hash for this package; the signature check below still applies.");

        // ---- signature ------------------------------------------------------------------------------------------------
        var ext = HandlingFor(file, o.InstallKind);
        if (ext is ".exe" or ".msi" or ".cab")
        {
            var sig = VerifySignature(file);
            item.Signer = sig.Signer;
            if (sig.Trusted)
            {
                item.Step("Signature", true, "Signed by " + (sig.Signer.Length > 0 ? sig.Signer : "a trusted publisher"));
            }
            else if (ext == ".cab")
            {
                // pnputil still requires a signed catalog inside the package before Windows will install it.
                item.Step("Signature", true, sig.Text + " — the .cab itself is not signed; Windows checks the driver package's own catalog signature when it installs it.");
            }
            else
            {
                item.Step("Signature", false, sig.Text + ". Unsigned or untrusted installers are never run.");
                ActionLog.Write(AppKey, "verify", file, size, "signature refused: " + sig.Text);
                return false;
            }
            ActionLog.Write(AppKey, "verify", file, size, "signature: " + sig.Text);
        }
        return true;
    }

    /// <summary>
    /// Request headers a source needs on the download itself (AMD's CDN wants a Referer, or it redirects to a
    /// "download incomplete" page). Carried in the offer's Payload as <see cref="Sources.DownloadHeaders"/>.
    /// </summary>
    internal static IDictionary<string, string>? DownloadHeadersOf(DriverOffer o) =>
        o.Payload is Sources.DownloadHeaders h
            ? h.Headers.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase)
            : null;

    /// <summary>How a downloaded file is handled: by its extension, or by the offer's kind when the extension says nothing.</summary>
    internal static string HandlingFor(string file, DriverInstallKind kind)
    {
        var ext = Path.GetExtension(file).ToLowerInvariant();
        return ext is ".msi" or ".exe" or ".cab" or ".zip" or ".inf"
            ? ext
            : kind switch
            {
                DriverInstallKind.Exe => ".exe",
                DriverInstallKind.Msi => ".msi",
                DriverInstallKind.Cab => ".cab",
                _ => ".zip"
            };
    }

    private static string FileNameFor(DriverOffer o)
    {
        var name = "";
        try
        {
            name = Path.GetFileName(Uri.UnescapeDataString(new Uri(o.DownloadUrl).AbsolutePath));
        }
        catch
        {
        }
        name = DriverHttp.SafeName(name.Trim());
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (name.Length == 0 || ext.Length == 0 || ext.Length > 5)
            name = (name.Length > 0 ? name : "package") + o.InstallKind switch
            {
                DriverInstallKind.Exe => ".exe",
                DriverInstallKind.Msi => ".msi",
                DriverInstallKind.Cab => ".cab",
                DriverInstallKind.Zip or DriverInstallKind.Inf => ".zip",
                _ => ".bin"
            };
        return name;
    }

    /// <summary>Checks the strongest hash the catalog gave (SHA-256, then SHA-1, then MD5).</summary>
    internal static (bool Checked, bool Ok, string Detail) VerifyHash(string file, DriverOffer o)
    {
        string name, expected;
        HashAlgorithm algo;
        if (o.Sha256.Length > 0) { name = "SHA-256"; expected = o.Sha256; algo = SHA256.Create(); }
        else if (o.Sha1.Length > 0) { name = "SHA-1"; expected = o.Sha1; algo = SHA1.Create(); }
        else if (o.Md5.Length > 0) { name = "MD5"; expected = o.Md5; algo = MD5.Create(); }
        else return (false, true, "");
        using (algo)
        {
            using var stream = File.OpenRead(file);
            var actual = Convert.ToHexString(algo.ComputeHash(stream));
            var ok = string.Equals(actual, expected.Trim().Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
            return (true, ok, ok ? $"{name} matches the catalog" : $"{name} is {actual}, the catalog says {expected.ToUpperInvariant()}; the file was deleted");
        }
    }

    // ================================================================== install by kind
    private static async Task InstallFileAsync(DriverInstallItem item, IProgress<string>? progress, CancellationToken ct)
    {
        var o = item.Offer;
        var file = item.FilePath;
        var ext = HandlingFor(file, o.InstallKind);
        try
        {
            // Source-specific recipes carried in the Payload.
            if (o.Payload is Sources.LenovoInstall lenovo)
            {
                await RunLenovoAsync(item, lenovo, progress, ct).ConfigureAwait(false);
                return;
            }
            if (o.Payload is Sources.HpSoftPaqInstall hp && ext is ".exe" or ".zip")
            {
                await RunHpSoftPaqAsync(item, hp, ext, progress, ct).ConfigureAwait(false);
                return;
            }

            if (ext == ".msi")
            {
                progress?.Report("Installing " + item.Title + " with msiexec…");
                var (code, output) = await DriverBackupService.RunAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe"),
                    $"/i \"{file}\" /qn /norestart", TimeSpan.FromMinutes(45), ct).ConfigureAwait(false);
                MapInstallerExit(item, "msiexec", code, output);
                return;
            }
            if (ext == ".exe")
            {
                // An HP SoftPaq without a recipe still has HP's own silent switch.
                var args = o.SilentArgs.Trim().Length == 0 && o.SourceKey == "hp" ? "-s" : o.SilentArgs;
                args = args.Replace("%PACKAGEPATH%", item.Folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                await RunInstallerAsync(item, file, args, progress, ct).ConfigureAwait(false);
                return;
            }

            // Everything else becomes a folder of INF files (or a setup program inside an archive).
            string dir;
            if (ext == ".cab")
            {
                progress?.Report("Expanding " + Path.GetFileName(file) + "…");
                dir = await DriverHttp.ExtractCabAsync(file, Path.Combine(item.Folder, "extracted"), ct).ConfigureAwait(false);
                item.Step("Expand", true, DriverBackupService.SafeFiles(dir, "*").Count + " file(s)");
            }
            else if (ext == ".zip")
            {
                progress?.Report("Extracting " + Path.GetFileName(file) + "…");
                dir = Path.Combine(item.Folder, "extracted");
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                // ExtractToDirectory refuses entries that would land outside the folder.
                await Task.Run(() => ZipFile.ExtractToDirectory(file, dir), ct).ConfigureAwait(false);
                item.Step("Extract", true, DriverBackupService.SafeFiles(dir, "*").Count + " file(s)");
            }
            else if (ext == ".inf")
            {
                dir = Path.GetDirectoryName(file)!;
            }
            else
            {
                item.Step("Install", false, $"Device Advisor does not know how to install a {ext} file. It is in {item.Folder}.");
                return;
            }

            var infs = DriverBackupService.SafeFiles(dir, "*.inf");
            if (infs.Count > 0)
            {
                progress?.Report($"Adding {infs.Count} INF file(s) to the driver store and installing them…");
                var r = await DriverBackupService.PnputilAsync($"/add-driver \"{Path.Combine(dir, "*.inf")}\" /subdirs /install", ct).ConfigureAwait(false);
                item.Step("pnputil /add-driver", r.Result.Ok, r.Result.Message);
                item.Ok = r.Result.Ok;
                item.Warning = r.ExitCode == 259;
                item.RebootRequired = r.Reboot;
                item.Message = r.Result.Message;
                ActionLog.Write(AppKey, "install", item.Title + " " + o.Version, new FileInfo(file).Length, (r.Result.Ok ? "ok: " : "failed: ") + r.Result.Message);
                return;
            }

            // No INF: a setup program inside the archive.
            var setup = DriverBackupService.SafeFiles(dir, "*.exe")
                .OrderBy(f => Path.GetFileName(f).StartsWith("setup", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(f => f.Count(ch => ch == '\\'))
                .FirstOrDefault();
            if (setup is null)
            {
                item.Step("Install", false, "The package holds neither INF files nor an installer. It is in " + dir + ".");
                return;
            }
            var sig = VerifySignature(setup);
            item.Signer = sig.Signer;
            item.Step("Signature (" + Path.GetFileName(setup) + ")", sig.Trusted, sig.Text);
            if (!sig.Trusted) return;
            await RunInstallerAsync(item, setup, o.SilentArgs, progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            item.Step("Install", false, ex.Message);
            item.Ok = false;
            ActionLog.Write(AppKey, "install", item.Title, 0, "failed: " + ex.Message);
        }
    }

    private static async Task RunInstallerAsync(DriverInstallItem item, string exe, string silentArgs, IProgress<string>? progress, CancellationToken ct)
    {
        var interactive = silentArgs.Trim().Length == 0;
        progress?.Report(interactive
            ? $"Running {Path.GetFileName(exe)}: the maker gives no silent switch, so finish it in its own window…"
            : $"Running {Path.GetFileName(exe)} {silentArgs}…");
        int code;
        string output;
        if (interactive)
        {
            using var p = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! })
                          ?? throw new InvalidOperationException("The installer could not be started.");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromMinutes(90));
            try
            {
                await p.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                item.Step("Installer", false, "Still running after 90 minutes; Device Advisor stopped waiting for it.");
                return;
            }
            code = p.ExitCode;
            output = "";
            item.Step("Installer", true, "Ran interactively (the maker publishes no silent switch).");
        }
        else
        {
            (code, output) = await DriverBackupService.RunAsync(exe, silentArgs, TimeSpan.FromMinutes(60), ct).ConfigureAwait(false);
        }
        MapInstallerExit(item, Path.GetFileName(exe), code, output);
    }

    // ================================================================== source recipes
    /// <summary>
    /// Lenovo: %PACKAGEPATH% is the folder holding the download. The optional ExtractCommand runs first, then Command;
    /// success is an exit code in SuccessCodes. Every program started from inside the package must be validly signed.
    /// </summary>
    private static async Task RunLenovoAsync(DriverInstallItem item, Sources.LenovoInstall recipe, IProgress<string>? progress, CancellationToken ct)
    {
        var packagePath = item.Folder.TrimEnd('\\');
        if (recipe.ExtractCommand.Trim().Length > 0)
        {
            var (xProgram, xArgs) = Sources.LenovoSource.SplitCommand(recipe.ExtractCommand, packagePath);
            if (!CheckProgram(item, ref xProgram, packagePath)) return;
            progress?.Report("Extracting " + Path.GetFileName(xProgram) + "…");
            var (xCode, xOutput) = await DriverBackupService.RunAsync(xProgram, xArgs, TimeSpan.FromMinutes(20), ct, packagePath).ConfigureAwait(false);
            item.Step("Extract", xCode == 0, xCode == 0 ? Path.GetFileName(xProgram) + " " + xArgs : $"exit code {xCode}. {Fmt.Truncate(xOutput, 200)}");
            if (xCode != 0)
            {
                ActionLog.Write(AppKey, "install", item.Title, 0, "failed: Lenovo extract exit " + xCode);
                return;
            }
        }
        if (recipe.Command.Trim().Length == 0)
        {
            item.Step("Install", false, "Lenovo gives no install command for this package. It is in " + packagePath + ".");
            return;
        }
        var (program, args) = Sources.LenovoSource.SplitCommand(recipe.Command, packagePath);
        if (!CheckProgram(item, ref program, packagePath)) return;
        progress?.Report($"Running {Path.GetFileName(program)} {args}…");
        var (code, output) = await DriverBackupService.RunAsync(program, args, TimeSpan.FromMinutes(60), ct, packagePath).ConfigureAwait(false);
        var success = recipe.SuccessCodes.Length > 0 ? recipe.SuccessCodes : new[] { 0 };
        var ok = success.Contains(code);
        var reboot = ok && (code is 3010 or 1641 || item.Offer.RebootRequired);
        Finish(item, ok, reboot, ok
            ? "Installed (exit code " + code + ")." + (reboot ? " Restart the PC to finish." : "")
            : $"{Path.GetFileName(program)} ended with exit code {code}, which Lenovo does not list as success ({string.Join(", ", success)}). {Fmt.Truncate(output.Trim(), 200)}".Trim());
    }

    /// <summary>
    /// HP SoftPaq: an .exe is extracted silently into an empty folder ({dir} in ExtractArgs), a .zip is unzipped; then
    /// HP's SilentInstallCommand runs through cmd.exe /c in that folder. Exit codes as HP documents them.
    /// </summary>
    private static async Task RunHpSoftPaqAsync(DriverInstallItem item, Sources.HpSoftPaqInstall recipe, string ext, IProgress<string>? progress, CancellationToken ct)
    {
        var dir = Path.Combine(item.Folder, "extracted");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        if (ext == ".zip" || recipe.ExtractArgs.Trim().Length == 0)
        {
            progress?.Report("Extracting " + Path.GetFileName(item.FilePath) + "…");
            Directory.Delete(dir);
            await Task.Run(() => ZipFile.ExtractToDirectory(item.FilePath, dir), ct).ConfigureAwait(false);
            item.Step("Extract", true, DriverBackupService.SafeFiles(dir, "*").Count + " file(s)");
        }
        else
        {
            var xArgs = recipe.ExtractArgs.Replace("{dir}", dir.TrimEnd('\\'), StringComparison.Ordinal);
            progress?.Report("Extracting the SoftPaq " + Path.GetFileName(item.FilePath) + "…");
            var (xCode, xOutput) = await DriverBackupService.RunAsync(item.FilePath, xArgs, TimeSpan.FromMinutes(20), ct, item.Folder).ConfigureAwait(false);
            var files = DriverBackupService.SafeFiles(dir, "*").Count;
            item.Step("Extract", xCode == 0 && files > 0, xCode == 0 && files > 0 ? files + " file(s)" : $"exit code {xCode}, {files} file(s). {Fmt.Truncate(xOutput, 200)}");
            if (xCode != 0 || files == 0)
            {
                ActionLog.Write(AppKey, "install", item.Title, 0, "failed: SoftPaq extract exit " + xCode);
                return;
            }
        }
        var command = recipe.SilentInstallCommand.Trim();
        if (command.Length == 0)
        {
            item.Step("Install", false, "HP gives no silent install command for this SoftPaq. It is extracted in " + dir + ".");
            return;
        }
        var first = command.StartsWith('"') ? command[1..Math.Max(1, command.IndexOf('"', 1))] : command.Split(' ', 2)[0];
        var firstPath = Path.Combine(dir, first);
        if (!CheckProgram(item, ref firstPath, dir)) return;
        progress?.Report("Running " + command + "…");
        var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var (code, output) = await DriverBackupService.RunAsync(cmd, "/c " + command, TimeSpan.FromMinutes(60), ct, dir).ConfigureAwait(false);
        var (ok, reboot, text) = Sources.HpSource.ExitCodeMeaning(code);
        Finish(item, ok, reboot || (ok && item.Offer.RebootRequired && DriverInstaller.IsFirmware(item.Offer)),
            ok ? text : text + (output.Trim().Length > 0 ? " " + Fmt.Truncate(output.Trim(), 200) : ""));
    }

    /// <summary>
    /// A program a recipe starts from inside the package must be validly signed. Programs outside it (cmd.exe,
    /// Windows tools under %WINDOWS%) are Windows' own and catalog-signed, which a file check cannot see.
    /// </summary>
    private static bool CheckProgram(DriverInstallItem item, ref string program, string packageFolder)
    {
        var full = Path.GetFullPath(program);
        if (!full.StartsWith(Path.GetFullPath(packageFolder).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (!File.Exists(full))
        {
            // A bare Windows tool name the command line uses ("msiexec", "cmd.exe"), resolved by the split into the package folder.
            var name = Path.GetFileName(full);
            var system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), Path.HasExtension(name) ? name : name + ".exe");
            if (File.Exists(system))
            {
                program = system;
                return true;
            }
            item.Step("Signature", false, "The program the install command starts is not in the package: " + name);
            return false;
        }
        if (!Path.GetExtension(full).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(full, Path.GetFullPath(item.FilePath), StringComparison.OrdinalIgnoreCase) && item.Signer.Length > 0) return true;
        var sig = VerifySignature(full);
        if (sig.Signer.Length > 0 && item.Signer.Length == 0) item.Signer = sig.Signer;
        item.Step("Signature (" + Path.GetFileName(full) + ")", sig.Trusted, sig.Text + (sig.Trusted ? "" : ". Unsigned or untrusted installers are never run."));
        if (!sig.Trusted) ActionLog.Write(AppKey, "verify", full, 0, "signature refused: " + sig.Text);
        return sig.Trusted;
    }

    private static void Finish(DriverInstallItem item, bool ok, bool reboot, string text)
    {
        item.Step("Install", ok, text.Trim());
        item.Ok = ok;
        item.RebootRequired = reboot;
        item.Message = text.Trim();
        ActionLog.Write(AppKey, "install", item.Title + " " + item.Offer.Version, item.FilePath.Length > 0 && File.Exists(item.FilePath) ? new FileInfo(item.FilePath).Length : 0,
            (ok ? "ok: " : "failed: ") + text.Trim() + (item.Signer.Length > 0 ? " · signer " + item.Signer : ""));
    }

    /// <summary>
    /// Installer exit codes: the source's own table where it has one (Dell Update Packages, HP SoftPaqs), otherwise
    /// 0 done, 3010/1641 done with a restart, 1602/1223 cancelled.
    /// </summary>
    private static void MapInstallerExit(DriverInstallItem item, string what, int code, string output)
    {
        if (code != -1 && item.Offer.SourceKey is "dell" or "hp")
        {
            var (sOk, sReboot, sText) = item.Offer.SourceKey == "dell" ? Sources.DellSource.ExitCodeMeaning(code) : Sources.HpSource.ExitCodeMeaning(code);
            Finish(item, sOk, sReboot, sOk ? sText : sText + (output.Trim().Length > 0 ? " " + Fmt.Truncate(output.Trim(), 200) : ""));
            return;
        }
        bool ok;
        string text;
        switch (code)
        {
            case 0: ok = true; text = "Installed."; break;
            case 3010: ok = true; item.RebootRequired = true; text = "Installed; restart Windows to finish."; break;
            case 1641: ok = true; item.RebootRequired = true; text = "Installed; the installer started a restart."; break;
            case 1602 or 1223: ok = false; text = "Cancelled."; break;
            case -1: ok = false; text = output; break;
            default: ok = false; text = $"{what} ended with exit code {code}. " + Fmt.Truncate(output.Trim(), 300); break;
        }
        item.Step("Install", ok, text.Trim());
        item.Ok = ok;
        item.Message = text.Trim();
        ActionLog.Write(AppKey, "install", item.Title + " " + item.Offer.Version, item.FilePath.Length > 0 && File.Exists(item.FilePath) ? new FileInfo(item.FilePath).Length : 0,
            (ok ? "ok: " : "failed: ") + text.Trim() + (item.Signer.Length > 0 ? " · signer " + item.Signer : ""));
    }

    private static async Task InstallWindowsUpdateAsync(DriverInstallItem item, IProgress<string>? progress, CancellationToken ct)
    {
        if (item.Offer.Payload is null)
        {
            Refuse(item, "Windows Update", "This is the saved report; scan again so Windows Update can install it.");
            return;
        }
        var update = new UpdateItem { Title = item.Offer.Title, Type = "Driver", Com = item.Offer.Payload, IsDownloaded = false, SizeBytes = item.Offer.SizeBytes };
        try
        {
            var outcome = await WindowsUpdateService.InstallAsync(new[] { update }, progress, ct).ConfigureAwait(false);
            var detail = outcome.Summary + (outcome.Results.Count > 0 ? " " + string.Join("; ", outcome.Results.Select(r => r.Result)) : "");
            item.Step("Windows Update", outcome.Succeeded, detail);
            item.Ok = outcome.Succeeded;
            item.RebootRequired = outcome.RebootRequired;
            item.Message = outcome.Summary;
            ActionLog.Write(AppKey, "install", item.Title + " (Windows Update)", item.Offer.SizeBytes, (outcome.Succeeded ? "ok: " : "failed: ") + detail);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            item.Step("Windows Update", false, ex is COMException ce ? WindowsUpdateService.Hresult(ce.HResult) : ex.Message);
            ActionLog.Write(AppKey, "install", item.Title + " (Windows Update)", 0, "failed: " + ex.Message);
        }
    }

    // ================================================================== BitLocker
    /// <summary>True when BitLocker protection is on for the system drive, false when off, null when it cannot be read (needs admin).</summary>
    public static bool? SystemDriveProtected()
    {
        var drive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
        if (!Wmi.TryQuery($"SELECT ProtectionStatus FROM Win32_EncryptableVolume WHERE DriveLetter='{drive}'",
                @"root\CIMV2\Security\MicrosoftVolumeEncryption", out var rows, out _)) return null;
        var row = rows.FirstOrDefault();
        return row is null ? false : Wmi.Int(row, "ProtectionStatus") == 1;
    }

    /// <summary>Suspends BitLocker on the system drive until the next restart (manage-bde -protectors -disable … -RebootCount 1).</summary>
    public static async Task<ActionResult> SuspendBitLockerAsync(CancellationToken ct)
    {
        var drive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
        var (code, output) = await DriverBackupService.RunAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "manage-bde.exe"),
            $"-protectors -disable {drive} -RebootCount 1", TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        var ok = code == 0;
        ActionLog.Write(AppKey, "bitlocker-suspend", drive, 0, ok ? "suspended for 1 restart" : "failed: exit " + code);
        return ok
            ? ActionResult.Success($"BitLocker is suspended on {drive} until the next restart.")
            : ActionResult.Failure($"manage-bde could not suspend BitLocker (exit code {code}). {Fmt.Truncate(output, 200)}");
    }

    // ================================================================== Authenticode (WinVerifyTrust)
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref WINTRUST_DATA data);

    private static readonly Guid ActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    /// <summary>Authenticode check of one file: trusted or not, the signer's name, and a sentence for the user.</summary>
    public static (bool Trusted, string Signer, string Text) VerifySignature(string path)
    {
        try
        {
            if (!File.Exists(path)) return (false, "", "File not found");
            var status = Verify(path);
            var signer = "";
            try
            {
                using var signed = X509Certificate.CreateFromSignedFile(path);
                using var cert = new X509Certificate2(signed);
                signer = cert.GetNameInfo(X509NameType.SimpleName, false);
            }
            catch
            {
            }
            return status switch
            {
                0 => (true, signer, "Signed by " + (signer.Length > 0 ? signer : "a trusted publisher")),
                unchecked((int)0x800B0100) => (false, "", "Not signed"),
                unchecked((int)0x800B0109) => (false, signer, "Signed with an untrusted root" + (signer.Length > 0 ? " (" + signer + ")" : "")),
                unchecked((int)0x80096010) => (false, signer, "The signature is invalid: the file was modified after signing"),
                unchecked((int)0x800B0101) => (false, signer, "The signing certificate has expired" + (signer.Length > 0 ? " (" + signer + ")" : "")),
                unchecked((int)0x800B0111) => (false, signer, "The publisher is explicitly distrusted on this PC"),
                _ => (false, signer, "Signature check failed (0x" + ((uint)status).ToString("X8") + ")")
            };
        }
        catch (Exception ex)
        {
            return (false, "", "Could not verify the signature: " + ex.Message);
        }
    }

    private static int Verify(string path)
    {
        var fileInfo = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = path };
        var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, pFile, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2, // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE
                dwUnionChoice = 1, // WTD_CHOICE_FILE
                pFile = pFile,
                dwStateAction = 1, // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x00000080 // WTD_CACHE_ONLY_URL_RETRIEVAL: no network fetches from inside the check
            };
            var rc = WinVerifyTrust(IntPtr.Zero, ActionGenericVerifyV2, ref data);
            data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ActionGenericVerifyV2, ref data);
            return rc;
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile);
            Marshal.FreeHGlobal(pFile);
        }
    }

    private static void TryDeleteFile(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch
        {
        }
    }
}
