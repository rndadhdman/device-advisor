using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>
/// Volume Shadow Copies — the "Previous versions" Windows offers on a file's property sheet. Copies are enumerated
/// from Win32_ShadowCopy, browsed by pointing a directory symbolic link at the copy's GLOBALROOT device object
/// (the documented way of opening one from Explorer), and created with Win32_ShadowCopy.Create or Checkpoint-Computer.
/// Nothing here ever deletes a shadow copy.
/// </summary>
public static class ShadowCopyService
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder volumeName, int bufferLength);

    /// <summary>
    /// %LocalAppData%\DeviceAdvisor\Recovery: downloads, mount points and logs all live under here. It stays on this PC
    /// even for a portable copy, because a shadow copy is opened through a directory symbolic link, which a FAT32 or
    /// exFAT stick cannot hold.
    /// </summary>
    public static string RootFolder => Path.Combine(Apps.AppPaths.LocalRoot, "Recovery");

    public static string MountRoot => Path.Combine(RootFolder, "shadow");

    /// <summary>Drive letter → \\?\Volume{guid}\ for every ready local volume.</summary>
    public static Dictionary<string, string> VolumeGuids()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in SafeDrives())
        {
            try
            {
                var sb = new StringBuilder(64);
                if (GetVolumeNameForVolumeMountPoint(d.Name, sb, sb.Capacity))
                    map[d.Name.TrimEnd('\\')] = sb.ToString();
            }
            catch
            {
            }
        }
        return map;
    }

    private static List<DriveInfo> SafeDrives()
    {
        var list = new List<DriveInfo>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable) list.Add(d);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return list;
    }

    /// <summary>Every shadow copy on this machine, newest first. Readable without administrator rights.</summary>
    public static List<ShadowCopyItem> List(string? volume = null)
    {
        var byGuid = VolumeGuids().ToDictionary(kv => kv.Value.TrimEnd('\\'), kv => kv.Key, StringComparer.OrdinalIgnoreCase);
        var mounted = MountedCopies();
        var list = new List<ShadowCopyItem>();
        foreach (var s in Wmi.Query("SELECT * FROM Win32_ShadowCopy"))
        {
            var volumeName = Wmi.Str(s, "VolumeName");
            byGuid.TryGetValue(volumeName.TrimEnd('\\'), out var drive);
            var id = Wmi.Str(s, "ID");
            var item = new ShadowCopyItem
            {
                Id = id,
                DeviceObject = Wmi.Str(s, "DeviceObject"),
                VolumeName = volumeName,
                Drive = drive ?? "",
                Created = Wmi.Date(s, "InstallDate"),
                Provider = Wmi.Str(s, "ProviderID"),
                State = StateText(Wmi.Int(s, "State")),
                ClientAccessible = Wmi.Bool(s, "ClientAccessible") ?? false,
                Persistent = Wmi.Bool(s, "Persistent") ?? false,
                OriginatingMachine = Wmi.Str(s, "OriginatingMachine"),
                Count = Wmi.Int(s, "Count")
            };
            if (mounted.TryGetValue(item.ShortId, out var mount)) item.MountPoint = mount;
            if (volume is { Length: > 0 } && !string.Equals(item.Drive, volume.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(item);
        }
        return list.OrderByDescending(s => s.Created ?? DateTime.MinValue).ToList();
    }

    private static string StateText(int state) => state switch
    {
        1 => "Preparing", 2 => "Prepare in progress", 3 => "Prepared", 4 => "Precommit in progress", 5 => "Precommitted",
        6 => "Commit in progress", 7 => "Committed", 8 => "Postcommit in progress", 9 => "Created", 10 => "Aborted",
        11 => "Deleted", 12 => "Count", _ => state == 0 ? "Unknown" : "State " + state
    };

    /// <summary>Mount folders Device Advisor has created, keyed by the shadow copy's short id.</summary>
    private static Dictionary<string, string> MountedCopies()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(MountRoot)) return map;
            foreach (var d in Directory.EnumerateDirectories(MountRoot))
                map[Path.GetFileName(d)] = d;
        }
        catch
        {
        }
        return map;
    }

    // ------------------------------------------------------------------ browse
    public static string MountFolderFor(ShadowCopyItem sc) => Path.Combine(MountRoot, sc.ShortId);

    /// <summary>
    /// Points a directory symbolic link at the shadow copy so Explorer and every ordinary file API can read it.
    /// The trailing backslash on the device object is what makes the link browsable, and creating a symbolic link
    /// needs administrator rights (or Developer Mode).
    /// </summary>
    public static async Task<ActionResult> MountAsync(ShadowCopyItem sc, IProgress<string> progress, CancellationToken ct)
    {
        try
        {
            if (sc.DeviceObject.Length == 0) return ActionResult.Failure("This shadow copy does not expose a device object, so it cannot be browsed.");
            var folder = MountFolderFor(sc);
            if (Directory.Exists(folder))
            {
                switch (LinkState(folder, sc.DeviceObject))
                {
                    case MountState.Correct:
                        sc.MountPoint = folder;
                        return ActionResult.Success("Already mounted at " + folder + ".");
                    case MountState.WrongTarget:
                        // A link left over from an earlier copy with the same short id: remove the link and re-make it.
                        progress.Report("Replacing a stale link at " + folder + "…");
                        try
                        {
                            Directory.Delete(folder);
                        }
                        catch (Exception ex)
                        {
                            return ActionResult.Failure("A link at " + folder + " points at a different shadow copy and could not be removed: " + ex.Message);
                        }
                        break;
                    default:
                        return ActionResult.Failure(folder + " is a real folder, not a mount point. Move or remove it by hand; Device Advisor will not delete a folder it did not create.");
                }
            }
            Directory.CreateDirectory(MountRoot);
            var target = sc.DeviceObject.TrimEnd('\\') + "\\";
            progress.Report("Linking " + folder + " → " + target);
            var r = await ManagementService.RunAsync("cmd.exe", $"/d /c mklink /d \"{folder}\" \"{target}\"", 60);
            if (!Directory.Exists(folder))
                return ActionResult.Failure("The shadow copy could not be mounted. " + (Elevation.IsElevated() ? r.Message : "Creating a symbolic link requires administrator rights; use Restart as administrator in the top bar.") );
            sc.MountPoint = folder;
            return ActionResult.Success("Mounted at " + folder + ". Browse it like an ordinary folder; use Unmount when you are finished.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    private enum MountState
    {
        /// <summary>A symbolic link already pointing at this shadow copy.</summary>
        Correct,

        /// <summary>A symbolic link pointing somewhere else — safe to remove and re-make.</summary>
        WrongTarget,

        /// <summary>A real directory. Never deleted: it is not ours.</summary>
        RealFolder
    }

    /// <summary>
    /// Whether the folder at a mount path is our link to this exact copy. Reusing whatever happens to be there would
    /// silently browse a different (or stale) shadow copy, so the link target is compared with the device object.
    /// </summary>
    private static MountState LinkState(string folder, string deviceObject)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            if ((info.Attributes & FileAttributes.ReparsePoint) == 0) return MountState.RealFolder;
            var linkTarget = info.LinkTarget;
            if (linkTarget is null) return MountState.RealFolder;
            return string.Equals(linkTarget.TrimEnd('\\'), deviceObject.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                ? MountState.Correct
                : MountState.WrongTarget;
        }
        catch
        {
            return MountState.RealFolder;
        }
    }

    /// <summary>Removes the symbolic link. The shadow copy itself is untouched.</summary>
    public static ActionResult Unmount(ShadowCopyItem sc)
    {
        try
        {
            var folder = sc.MountPoint.Length > 0 ? sc.MountPoint : MountFolderFor(sc);
            if (!Directory.Exists(folder)) return ActionResult.Success("Nothing is mounted for this shadow copy.");
            // A directory symbolic link is removed by deleting the link itself; the copy behind it is not touched.
            Directory.Delete(folder);
            sc.MountPoint = "";
            return ActionResult.Success("Unmounted " + folder + ". The shadow copy itself was not changed.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult UnmountAll()
    {
        var n = 0;
        try
        {
            if (!Directory.Exists(MountRoot)) return ActionResult.Success("Nothing is mounted.");
            foreach (var d in Directory.EnumerateDirectories(MountRoot).ToList())
            {
                try { Directory.Delete(d); n++; } catch { }
            }
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
        return ActionResult.Success(n == 0 ? "Nothing is mounted." : $"Unmounted {n} shadow copy mount point(s).");
    }

    // ------------------------------------------------------------------ restore from a copy
    /// <summary>
    /// Copies one folder (or file) out of a shadow copy into a destination folder with robocopy, which reports what it
    /// moved and never touches the source. <paramref name="relative"/> is the path inside the volume, e.g. Users\me\Documents.
    /// </summary>
    public static async Task<ActionResult> RestoreAsync(ShadowCopyItem sc, string relative, string destination, IProgress<string> progress, CancellationToken ct)
    {
        // A restore that has to mount the copy itself tidies up after itself, whatever happens — including on the
        // cancel path — so a cancelled or failed restore never leaves a link behind under the mount root.
        var mountedHere = false;
        try
        {
            var mount = sc.MountPoint.Length > 0 && Directory.Exists(sc.MountPoint) ? sc.MountPoint : MountFolderFor(sc);
            if (!Directory.Exists(mount))
            {
                progress.Report("Mounting the shadow copy…");
                var m = await MountAsync(sc, progress, ct);
                if (!m.Ok) return m;
                mountedHere = true;
                mount = MountFolderFor(sc);
            }

            relative = relative.Trim().TrimStart('\\', '/');
            if (relative.Length > 1 && relative[1] == ':') relative = relative.Substring(2).TrimStart('\\', '/');
            var source = relative.Length == 0 ? mount : Path.Combine(mount, relative);
            var isFile = File.Exists(source);
            if (!isFile && !Directory.Exists(source))
                return ActionResult.Failure($"'{relative}' is not in this shadow copy (looked for {source}). The copy only holds what existed on {Fmt.DateTime(sc.Created)}.");

            Directory.CreateDirectory(destination);
            if (isFile)
            {
                var target = Path.Combine(destination, Path.GetFileName(source));
                progress.Report("Copying " + Path.GetFileName(source) + "…");
                await Task.Run(() => File.Copy(source, target, true), ct);
                return ActionResult.Success($"Restored {Path.GetFileName(source)} from the {Fmt.DateTime(sc.Created)} copy to {target}.");
            }

            var leaf = new DirectoryInfo(source).Name;
            var dest = relative.Length == 0 ? destination : Path.Combine(destination, leaf);
            progress.Report("Copying " + source + " → " + dest);
            // /E all subdirectories including empty, /R:1 /W:1 do not stall on locked files, /NFL /NDL keep the output small.
            var (exit, output, elapsed) = await ScannerService.RunWithHeartbeatAsync("robocopy.exe",
                $"\"{source.TrimEnd('\\')}\" \"{dest.TrimEnd('\\')}\" /E /R:1 /W:1 /NFL /NDL /NP /NJH",
                null, "Restore from shadow copy", progress, ct);
            if (exit == ScannerService.ExitCancelled) return ActionResult.Failure("Cancelled after " + Fmt.Duration(elapsed) + ".");
            if (ScannerService.IsSentinelExit(exit)) return ActionResult.Failure("robocopy could not be started. " + output);
            // robocopy: 0-7 are success codes (bit 3 and above are failures).
            var summary = string.Join(" ", output.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("Files :") || l.StartsWith("Bytes :")));
            return exit < 8
                ? ActionResult.Success($"Restored {relative} from the {Fmt.DateTime(sc.Created)} copy to {dest} in {Fmt.Duration(elapsed)}. {summary}".Trim())
                : ActionResult.Failure($"robocopy finished with exit code {exit}. {summary}".Trim());
        }
        catch (OperationCanceledException)
        {
            return ActionResult.Failure("Cancelled.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
        finally
        {
            if (mountedHere) Unmount(sc);
        }
    }

    // ------------------------------------------------------------------ create
    /// <summary>Win32_ShadowCopy.Create return values, as published on the class reference.</summary>
    internal static string CreateResult(uint rc) => rc switch
    {
        0 => "Success.",
        1 => "Access denied. Creating a shadow copy requires administrator rights.",
        2 => "Invalid argument: the volume path was rejected.",
        3 => "The specified volume was not found.",
        4 => "The volume does not support shadow copies (it must be NTFS and at least 300 MB).",
        5 => "The 'ClientAccessible' context is not supported on this volume.",
        6 => "There is not enough shadow-copy storage space on the volume. Increase it in System Protection.",
        7 => "The volume is in use by another shadow-copy operation; try again shortly.",
        8 => "The maximum number of shadow copies for this volume has been reached.",
        9 => "Another writer or provider vetoed the operation.",
        10 => "The shadow-copy provider is not registered.",
        11 => "The shadow-copy provider failed.",
        _ => "Unknown error " + rc + "."
    };

    /// <summary>Creates a client-accessible shadow copy of the volume so today's state can be recovered later.</summary>
    public static Task<ActionResult> CreateAsync(string volume, IProgress<string> progress, CancellationToken ct) => Task.Run(() =>
    {
        try
        {
            if (!Elevation.IsElevated()) return ActionResult.Failure("Creating a shadow copy requires administrator rights. Use Restart as administrator in the top bar.");
            var root = volume.TrimEnd('\\') + "\\";
            progress.Report("Asking the Volume Shadow Copy Service for a copy of " + root + "…");
            using var cls = new ManagementClass("Win32_ShadowCopy");
            using var inParams = cls.GetMethodParameters("Create");
            inParams["Volume"] = root;
            inParams["Context"] = "ClientAccessible";
            using var outParams = cls.InvokeMethod("Create", inParams, null);
            var rc = Convert.ToUInt32(outParams?["ReturnValue"] ?? 12u);
            var id = outParams?["ShadowID"] as string ?? "";
            return rc == 0
                ? ActionResult.Success($"A shadow copy of {root} was created{(id.Length > 0 ? " (" + id + ")" : "")}. Files as they are now can be recovered from it later.")
                : ActionResult.Failure(CreateResult(rc));
        }
        catch (ManagementException ex)
        {
            return ActionResult.Failure("The Volume Shadow Copy Service refused the request: " + ex.Message);
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }, CancellationToken.None);

    /// <summary>
    /// Creates a System Restore point. Windows limits this to one per 24 hours by default, so a second attempt on the
    /// same day succeeds silently without producing anything — the message says so.
    /// </summary>
    public static async Task<ActionResult> CheckpointAsync(IProgress<string> progress, CancellationToken ct)
    {
        if (!Elevation.IsElevated()) return ActionResult.Failure("Creating a restore point requires administrator rights. Use Restart as administrator in the top bar.");
        progress.Report("Creating a system restore point…");
        var before = RestorePointCount();
        var r = await ManagementService.RunPowerShellAsync(
            "Checkpoint-Computer -Description 'Device Advisor' -RestorePointType MODIFY_SETTINGS; 'ok'", 600);
        if (!r.Ok) return r;
        var after = RestorePointCount();
        return after > before
            ? ActionResult.Success($"A restore point named 'Device Advisor' was created ({after} restore point(s) now exist).")
            : ActionResult.Failure("Windows accepted the request but created no restore point. Windows only takes one restore point every 24 hours by default, and System Protection has to be on for the system drive.");
    }

    /// <summary>Restore points known to the system (root\default SystemRestore). Requires administrator rights on client Windows.</summary>
    public static int RestorePointCount()
    {
        try
        {
            return Wmi.Query("SELECT SequenceNumber FROM SystemRestore", @"root\default").Count;
        }
        catch
        {
            return -1;
        }
    }

    // ------------------------------------------------------------------ System Protection state
    public sealed record ProtectionState(bool GloballyDisabled, int RestorePoints, List<ShadowStorageItem> Storage, string? Error);

    /// <summary>
    /// The last state read by the collector. Blades are built on the UI thread, so they read this rather than
    /// shelling out to vssadmin again; it is refreshed every time the Storage section is collected.
    /// </summary>
    public static ProtectionState? Cached { get; private set; }

    /// <summary>
    /// What System Protection looks like on this machine. The shadow-copy storage association is only readable with
    /// administrator rights (vssadmin), so the state falls back to "unknown" with the reason rather than guessing.
    /// </summary>
    public static async Task<ProtectionState> ProtectionAsync()
    {
        var disabled = Reg.GetInt(Microsoft.Win32.RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "DisableSR") == 1;
        var points = RestorePointCount();
        ProtectionState state;
        if (!Elevation.IsElevated())
        {
            state = new ProtectionState(disabled, points, new List<ShadowStorageItem>(),
                "Shadow-copy storage limits can only be read with administrator rights (vssadmin list shadowstorage).");
        }
        else
        {
            var r = await ManagementService.RunAsync("vssadmin.exe", "list shadowstorage", 60).ConfigureAwait(false);
            state = new ProtectionState(disabled, points, ParseShadowStorage(r.Message), r.Ok ? null : r.Message);
        }
        Cached = state;
        return state;
    }

    /// <summary>The cached state, or a cheap registry-only one when the collector has not run yet.</summary>
    public static ProtectionState CachedOrCheap() => Cached ?? new ProtectionState(
        Reg.GetInt(Microsoft.Win32.RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "DisableSR") == 1,
        -1, new List<ShadowStorageItem>(), "Not read yet.");

    /// <summary>Parses "vssadmin list shadowstorage" output into one entry per volume.</summary>
    internal static List<ShadowStorageItem> ParseShadowStorage(string output)
    {
        var list = new List<ShadowStorageItem>();
        ShadowStorageItem? current = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            var m = Regex.Match(line, @"^For volume:\s*\((?<d>[A-Za-z]:)\)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                current = new ShadowStorageItem { Drive = m.Groups["d"].Value };
                list.Add(current);
                continue;
            }
            if (current is null) continue;
            var on = Regex.Match(line, @"^Shadow Copy Storage volume:\s*\((?<d>[A-Za-z]:)\)", RegexOptions.IgnoreCase);
            if (on.Success) { current.OnDrive = on.Groups["d"].Value; continue; }
            var used = Regex.Match(line, @"^Used Shadow Copy Storage space:\s*(?<v>.+)$", RegexOptions.IgnoreCase);
            if (used.Success) { current.Used = used.Groups["v"].Value.Trim(); continue; }
            var alloc = Regex.Match(line, @"^Allocated Shadow Copy Storage space:\s*(?<v>.+)$", RegexOptions.IgnoreCase);
            if (alloc.Success) { current.Allocated = alloc.Groups["v"].Value.Trim(); continue; }
            var max = Regex.Match(line, @"^Maximum Shadow Copy Storage space:\s*(?<v>.+)$", RegexOptions.IgnoreCase);
            if (max.Success)
            {
                current.Maximum = max.Groups["v"].Value.Trim();
                current.Unbounded = current.Maximum.Contains("UNBOUNDED", StringComparison.OrdinalIgnoreCase);
            }
        }
        return list;
    }

    /// <summary>Turns System Protection on for a volume so Windows starts keeping restore points and previous versions.</summary>
    public static async Task<ActionResult> EnableProtectionAsync(string volume, IProgress<string> progress, CancellationToken ct)
    {
        if (!Elevation.IsElevated()) return ActionResult.Failure("Turning System Protection on requires administrator rights. Use Restart as administrator in the top bar.");
        var root = volume.TrimEnd('\\') + "\\";
        progress.Report("Enabling System Protection for " + root + "…");
        var r = await ManagementService.RunPowerShellAsync($"Enable-ComputerRestore -Drive '{root}'; 'ok'", 300);
        if (!r.Ok) return r;
        progress.Report("Reserving shadow-copy storage…");
        // Without a storage limit Windows keeps the default; setting 10% makes it explicit and is what the Control Panel offers.
        var resize = await ManagementService.RunAsync("vssadmin.exe", $"resize shadowstorage /for={volume.TrimEnd('\\')} /on={volume.TrimEnd('\\')} /maxsize=10%", 120);
        return ActionResult.Success($"System Protection is on for {root}." +
                                    (resize.Ok ? " Up to 10% of the volume is reserved for previous versions." : " The storage reservation was left at the Windows default (" + resize.Message.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() + ")."));
    }
}
