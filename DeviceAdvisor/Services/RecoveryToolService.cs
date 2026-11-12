using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>
/// The recovery tools Device Advisor can drive: Windows File Recovery (winfr, from the Microsoft Store), PhotoRec and
/// TestDisk (downloaded on demand from CGSecurity), Disk2vhd (Sysinternals) for imaging a disk before touching it, and
/// the Windows Server Backup engine (wbadmin) for a system image. Every command line is built without running anything
/// so --selftest can inspect it, and every recovery refuses to write back to the volume it is reading from.
/// </summary>
public static class RecoveryToolService
{
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(30) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DeviceAdvisor", "1.0"));
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return c;
    }

    public const string WinfrKey = "winfr";
    public const string PhotoRecKey = "photorec";
    public const string TestDiskKey = "testdisk";
    public const string ImagerKey = "disk2vhd";
    public const string SystemImageKey = "wbadmin";
    public const string RecycleBinKey = "recyclebin";
    public const string ShadowKey = "shadowcopies";

    /// <summary>%LocalAppData%\DeviceAdvisor\Recovery — downloaded tools, shadow-copy mount points and logs.</summary>
    public static string RootFolder => ShadowCopyService.RootFolder;

    /// <summary>Where recovered files are offered to go by default.</summary>
    public static string RecoveredRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DeviceAdvisor", "Recovered");

    // ------------------------------------------------------------------ catalogue
    public static List<RecoveryToolItem> Catalog()
    {
        var list = new List<RecoveryToolItem>();

        // ---------------------------------------------------------------- Recycle Bin (Windows)
        var bin = new RecoveryToolItem
        {
            Key = RecycleBinKey, Name = "Recycle Bin", Vendor = "Microsoft", Purpose = "Undelete files deleted normally",
            Kind = RecoveryToolKind.Builtin, RequiresAdmin = false,
            Description = "Everything deleted with Delete (rather than Shift+Delete) is still on the volume it came from, in <drive>\\$Recycle.Bin\\<your SID>, as a $I metadata record and a $R copy of the content. Device Advisor reads those records directly, so it can list the original path, size and deletion time per volume and put an item back exactly where it came from.",
            License = "Part of Windows", HomePage = "https://support.microsoft.com/windows/recycle-bin",
            Notes = "Items deleted by another account can only be listed and restored with administrator rights. An item whose $R content is gone (the bin was partly emptied) shows as metadata only and cannot be restored."
        };
        bin.Modes.Add(new RecoveryMode("restore", "Restore this item", "Moves the deleted item back to the folder it was deleted from.", true) { NeedsDestination = false });
        bin.Modes.Add(new RecoveryMode("restoreall", "Restore everything on this drive", "Puts every item this account can restore back where it came from. Items whose original location is now occupied are skipped rather than overwritten.") { NeedsDestination = false });
        list.Add(bin);

        // ---------------------------------------------------------------- Volume Shadow Copies
        var vss = new RecoveryToolItem
        {
            Key = ShadowKey, Name = "Previous versions (Volume Shadow Copies)", Vendor = "Microsoft", Purpose = "Recover an earlier copy of a file or folder",
            Kind = RecoveryToolKind.Builtin, RequiresAdmin = true,
            Description = "System Protection takes point-in-time snapshots of a volume. Each one can be opened like an ordinary folder by pointing a directory symbolic link at its \\\\?\\GLOBALROOT device object, which is how Device Advisor browses and restores from it. This is the only recovery route that gets back an earlier version of a file you still have.",
            License = "Part of Windows", HomePage = "https://learn.microsoft.com/windows/win32/vss/volume-shadow-copy-service-overview",
            Notes = "Creating a shadow copy, mounting one and reading the storage limits all need administrator rights. Nothing here ever deletes a shadow copy."
        };
        vss.Modes.Add(new RecoveryMode("browse", "Browse a shadow copy", "Mounts the copy and opens it in Explorer so anything in it can be copied out by hand.", true) { NeedsDestination = false });
        vss.Modes.Add(new RecoveryMode("restore", "Restore a folder or file", "Copies one path out of the chosen copy into a destination folder with robocopy.") );
        vss.Modes.Add(new RecoveryMode("create", "Create a shadow copy now", "Win32_ShadowCopy.Create with the ClientAccessible context, so today's state can be recovered later.") { NeedsDestination = false });
        vss.Modes.Add(new RecoveryMode("checkpoint", "Create a restore point", "Checkpoint-Computer. Windows only takes one restore point per 24 hours by default.") { NeedsDestination = false });
        list.Add(vss);

        // ---------------------------------------------------------------- Windows File Recovery (winfr)
        var winfr = new RecoveryToolItem
        {
            Key = WinfrKey, Name = "Windows File Recovery (winfr)", Vendor = "Microsoft", Purpose = "Undelete files that are no longer in the Recycle Bin",
            Kind = RecoveryToolKind.Store, RequiresAdmin = true, FileName = "winfr.exe",
            Description = "Microsoft's own command-line recovery tool. Regular mode walks the NTFS master file table for records whose file is deleted but whose clusters are still intact. Extensive mode ignores the file system and looks for file signatures instead, so it also works on FAT, exFAT and ReFS and on volumes that were formatted or corrupted.",
            License = "Free from the Microsoft Store", HomePage = "https://apps.microsoft.com/detail/9N26S50LN705",
            WingetId = "9N26S50LN705", StoreUri = "ms-windows-store://pdp/?productid=9N26S50LN705",
            Notes = "winfr always writes into a Recovery_<date>_<time> folder it creates on the destination, and refuses a destination on the source volume — Device Advisor enforces that before winfr is even started. It asks \"Continue? (y/n)\" at the console, which is answered automatically. Administrator rights are required."
        };
        winfr.Modes.Add(new RecoveryMode("regular", "Regular mode (NTFS, recently deleted)",
            "Reads the NTFS master file table for deleted entries. Fast, gets original file names back, and only works on a healthy NTFS volume.", true) { NtfsOnly = true });
        winfr.Modes.Add(new RecoveryMode("extensive", "Extensive mode (signature scan, any file system)",
            "Scans the whole volume for file signatures. Slow, loses original names, but works on FAT, exFAT and ReFS and on formatted or corrupted volumes."));
        winfr.Modes.Add(new RecoveryMode("regular-filter", "Regular mode with a filter…",
            "Regular mode restricted to a path or name pattern, e.g. \\Users\\me\\Documents\\ or *.docx.") { NtfsOnly = true });
        winfr.Modes.Add(new RecoveryMode("extensive-filter", "Extensive mode for chosen file types…",
            "Extensive mode restricted to particular extensions or signature groups (winfr /# lists them)."));
        list.Add(winfr);

        // ---------------------------------------------------------------- PhotoRec
        var photorec = new RecoveryToolItem
        {
            Key = PhotoRecKey, Name = "PhotoRec", Vendor = "CGSecurity (Christophe Grenier)", Purpose = "Raw carving of a disk, volume or image",
            Kind = RecoveryToolKind.Download, RequiresAdmin = true, FileName = "photorec_win.exe",
            Description = "PhotoRec ignores the file system entirely and reads the device block by block, recognising over 480 file families by their signature and writing out everything it finds. It is the last resort when the file system is gone: it recovers content, not names or folders.",
            License = "GPL v2, free", HomePage = "https://www.cgsecurity.org/wiki/PhotoRec",
            DownloadUrl = TestDiskUrl,
            Notes = "Driven with its documented /cmd scripting syntax, so no window and no keystrokes. It always writes into <destination>\\recup.1, .2… and never writes to the device it is reading. Reading a raw device needs administrator rights."
        };
        photorec.Modes.Add(new RecoveryMode("everything", "Carve every file type",
            "partition_none,options,paranoid,fileopt,everything,enable,search — reads the whole device and writes out every signature it recognises. Expect thousands of files, many of them fragments.", true));
        photorec.Modes.Add(new RecoveryMode("freespace", "Carve unallocated space only",
            "…,freespace,search — only the space the file system says is free, so live files are not duplicated. Much faster, and it is where deleted data lives."));
        photorec.Modes.Add(new RecoveryMode("documents", "Carve documents and pictures only",
            "fileopt,everything,disable then the office, PDF, text and image families enabled — a manageable result set when you know what you lost."));
        list.Add(photorec);

        // ---------------------------------------------------------------- TestDisk
        var testdisk = new RecoveryToolItem
        {
            Key = TestDiskKey, Name = "TestDisk", Vendor = "CGSecurity (Christophe Grenier)", Purpose = "Repair a partition table or boot sector",
            Kind = RecoveryToolKind.Download, RequiresAdmin = true, FileName = "testdisk_win.exe",
            Description = "TestDisk finds lost partitions and rewrites partition tables and boot sectors. It is the tool for a disk that has stopped showing its volumes, and it ships in the same download as PhotoRec.",
            License = "GPL v2, free", HomePage = "https://www.cgsecurity.org/wiki/TestDisk",
            DownloadUrl = TestDiskUrl,
            AutomationBlockedReason = "TestDisk writes partition tables, and CGSecurity offers no scripting syntax for the write operations — every one of them is a decision taken in TestDisk's own window after looking at what it found. Device Advisor downloads it and opens it; the decisions stay with you.",
            Notes = "Rewriting a partition table can make a disk unbootable or hide data that is currently reachable. Take an image first."
        };
        testdisk.Modes.Add(new RecoveryMode("open", "Open TestDisk", "Starts TestDisk in its own window against this disk.", true)
        {
            NeedsDestination = false
        });
        list.Add(testdisk);

        // ---------------------------------------------------------------- Disk2vhd
        var imager = new RecoveryToolItem
        {
            Key = ImagerKey, Name = "Disk2vhd", Vendor = "Microsoft Sysinternals", Purpose = "Image a disk before recovering from it",
            Kind = RecoveryToolKind.Download, RequiresAdmin = true, FileName = "disk2vhd64.exe",
            Description = "Disk2vhd takes a Volume Shadow Copy of the volumes on a disk and writes them into a single .vhdx file that Windows can mount read-only. It is the one free imager with a documented, fully unattended command line, so it is what Device Advisor drives.",
            License = "Free; Sysinternals licence accepted with -accepteula", HomePage = "https://learn.microsoft.com/sysinternals/downloads/disk2vhd",
            DownloadUrl = "https://download.sysinternals.com/files/Disk2vhd.zip",
            Notes = "Disk2vhd copies allocated data through VSS: it preserves the live files, and it is the right first step before repairing a file system. It is not a sector-by-sector clone, so it does not capture the unallocated space that deleted files live in — for that, carve the original device with PhotoRec, or take a raw image with a hardware imager. Device Advisor refuses to write the image onto the disk being imaged."
        };
        imager.Modes.Add(new RecoveryMode("image", "Create a .vhdx image of this disk", "Images every volume on the disk into one .vhdx on a volume of your choosing.", true));
        list.Add(imager);

        // ---------------------------------------------------------------- wbadmin
        var wbadmin = new RecoveryToolItem
        {
            Key = SystemImageKey, Name = "Windows system image (wbadmin)", Vendor = "Microsoft", Purpose = "Full system image of the critical volumes",
            Kind = RecoveryToolKind.Builtin, RequiresAdmin = true, FileName = "wbadmin.exe",
            Description = "The backup engine behind \"Backup and Restore (Windows 7)\". It writes a bootable system image of every volume Windows needs to start into a WindowsImageBackup folder on another disk, and Windows can restore the machine from it.",
            License = "Part of Windows", HomePage = "https://learn.microsoft.com/windows-server/administration/windows-commands/wbadmin-start-backup",
            Notes = "wbadmin start backup -allCritical needs administrator rights and a destination on a different disk with room for the whole system volume. It images live data, not deleted data — take it before repairing anything, not to recover deleted files."
        };
        wbadmin.Modes.Add(new RecoveryMode("systemimage", "Create a system image", "wbadmin start backup -allCritical -quiet to a destination volume you choose.", true));
        list.Add(wbadmin);

        foreach (var t in list) RefreshLocalState(t);
        return list;
    }

    /// <summary>The CGSecurity Windows build. TestDisk and PhotoRec ship in one zip that extracts to testdisk-&lt;version&gt;\.</summary>
    public const string TestDiskUrl = "https://www.cgsecurity.org/testdisk-7.2.win64.zip";

    public static string FolderOf(RecoveryToolItem item) => item.Key is PhotoRecKey or TestDiskKey
        ? Path.Combine(RootFolder, "testdisk")
        : Path.Combine(RootFolder, item.Key);

    /// <summary>
    /// The other tool that lives in the same folder, if any. PhotoRec and TestDisk come in one CGSecurity archive,
    /// so removing the download of either removes both, and the confirmation has to say so.
    /// </summary>
    public static string SharesFolderWith(RecoveryToolItem item) => item.Key switch
    {
        PhotoRecKey => "TestDisk",
        TestDiskKey => "PhotoRec",
        _ => ""
    };

    public static void RefreshLocalState(RecoveryToolItem item)
    {
        item.LocalFolder = FolderOf(item);
        try
        {
            item.ExecutablePath = item.Kind switch
            {
                RecoveryToolKind.Builtin => BuiltinPath(item),
                RecoveryToolKind.Store => WinfrPath() ?? "",
                _ => Directory.Exists(item.LocalFolder)
                    ? Directory.EnumerateFiles(item.LocalFolder, item.FileName, SearchOption.AllDirectories).FirstOrDefault() ?? ""
                    : ""
            };
            item.IsAvailable = item.ExecutablePath.Length > 0 && File.Exists(item.ExecutablePath);
            if (item.IsAvailable)
            {
                var fi = new FileInfo(item.ExecutablePath);
                item.SizeBytes = fi.Length;
                item.DownloadedAt = fi.LastWriteTime;
                item.Version = SafeVersion(item.ExecutablePath);
            }
        }
        catch
        {
            item.IsAvailable = false;
        }
        // The two built-in features are always "available"; their state is about the data, not a file on disk.
        if (item.Key is RecycleBinKey or ShadowKey) item.IsAvailable = true;
    }

    private static string BuiltinPath(RecoveryToolItem item) => item.FileName.Length == 0
        ? ""
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), item.FileName);

    private static string SafeVersion(string path)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            return v.FileVersion ?? v.ProductVersion ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Finds winfr: the Store app publishes an execution alias in %LocalAppData%\Microsoft\WindowsApps, which is on
    /// PATH; the real binary lives under %ProgramFiles%\WindowsApps and is only readable as administrator.
    /// </summary>
    public static string? WinfrPath()
    {
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winfr.exe");
        if (File.Exists(alias)) return alias;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            if (dir.Length == 0) continue;
            try
            {
                var candidate = Path.Combine(dir, "winfr.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
            }
        }
        try
        {
            var apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            if (Directory.Exists(apps))
            {
                var match = Directory.EnumerateDirectories(apps, "Microsoft.WindowsFileRecovery_*")
                    .OrderByDescending(d => d).Select(d => Path.Combine(d, "winfr.exe")).FirstOrDefault(File.Exists);
                if (match is not null) return match;
            }
        }
        catch
        {
        }
        return null;
    }

    // ------------------------------------------------------------------ destinations
    /// <summary>Volumes a recovery could write to, excluding the one being read.</summary>
    public static List<DriveInfo> DestinationVolumes(string sourceVolume)
    {
        var source = sourceVolume.TrimEnd('\\', ':').ToUpperInvariant();
        var list = new List<DriveInfo>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || d.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Network)) continue;
                    if (d.Name.TrimEnd('\\', ':').ToUpperInvariant() == source) continue;
                    list.Add(d);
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

    /// <summary>
    /// The one rule every recovery tool shares: never write recovered data onto the volume you are recovering from,
    /// because each written cluster can land on top of what you are trying to get back.
    /// </summary>
    public static string? DestinationProblem(string sourceVolume, string destination, long neededBytes = 0)
    {
        if (string.IsNullOrWhiteSpace(destination)) return "Choose a destination folder first.";
        string destRoot;
        try
        {
            destRoot = Path.GetPathRoot(Path.GetFullPath(destination)) ?? "";
        }
        catch (Exception ex)
        {
            return "The destination path is not valid: " + ex.Message;
        }
        if (destRoot.Length == 0) return "The destination has no drive letter; recovery needs a real volume.";
        var source = sourceVolume.TrimEnd('\\', ':').ToUpperInvariant();
        if (source.Length > 0 && destRoot.TrimEnd('\\', ':').ToUpperInvariant() == source)
            return $"The destination is on {destRoot.TrimEnd('\\')}, the same volume the data is being recovered from. Every file written there can overwrite the very clusters holding what you are trying to recover. Choose a folder on a different drive.";
        try
        {
            var di = new DriveInfo(destRoot);
            if (!di.IsReady) return $"{destRoot} is not ready.";
            if (neededBytes > 0 && di.AvailableFreeSpace < neededBytes)
                return $"{destRoot} has {Fmt.Bytes(di.AvailableFreeSpace)} free but about {Fmt.Bytes(neededBytes)} is needed.";
        }
        catch (Exception ex)
        {
            return "The destination volume could not be checked: " + ex.Message;
        }
        return null;
    }

    /// <summary>
    /// The same rule for a whole physical disk: every volume that lives on it is off limits as a destination, not
    /// just the one being read. Carving \\.\PhysicalDrive0 into a folder on any of disk 0's volumes writes the
    /// recovered files straight back over the unallocated space they are being carved out of.
    /// </summary>
    public static string? DestinationProblemForDisk(int diskIndex, string destination, long neededBytes = 0)
    {
        if (string.IsNullOrWhiteSpace(destination)) return "Choose a destination folder first.";
        string destRoot;
        try
        {
            destRoot = (Path.GetPathRoot(Path.GetFullPath(destination)) ?? "").TrimEnd('\\');
        }
        catch (Exception ex)
        {
            return "The destination path is not valid: " + ex.Message;
        }
        if (destRoot.Length == 0) return "The destination has no drive letter; recovery needs a real volume.";
        var onDisk = VolumesOnDisk(diskIndex);
        if (onDisk.Any(v => string.Equals(v, destRoot, StringComparison.OrdinalIgnoreCase)))
            return $"The destination is on {destRoot}, which is a volume of disk {diskIndex} \u2014 the disk being read. " +
                   $"Every file written there lands on the same disk the data is being carved out of and can overwrite it. " +
                   $"Choose a folder on a different disk (disk {diskIndex} holds {string.Join(", ", onDisk)}).";
        return DestinationProblem("", destination, neededBytes);
    }

    /// <summary>Which volumes a destination must avoid for the given PhotoRec target, and how to describe the target.</summary>
    internal static int? PhysicalDriveIndex(string target) =>
        target.StartsWith(@"\\.\PhysicalDrive", StringComparison.OrdinalIgnoreCase)
        && int.TryParse(target.Substring(@"\\.\PhysicalDrive".Length), out var n)
            ? n
            : null;

    internal static string VolumeOfTarget(string target) =>
        target.StartsWith(@"\\.\", StringComparison.Ordinal) && target.Length == 6 && target[5] == ':' ? target.Substring(4) : "";

    /// <summary>A destination folder under Documents\DeviceAdvisor\Recovered on a volume that is not the source.</summary>
    public static string SuggestDestination(string sourceVolume, string label)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var docs = RecoveredRoot;
        if (DestinationProblem(sourceVolume, docs) is null) return Path.Combine(docs, label + "-" + stamp);
        var other = DestinationVolumes(sourceVolume).OrderByDescending(d => d.AvailableFreeSpace).FirstOrDefault();
        return other is null ? "" : Path.Combine(other.Name, "DeviceAdvisor-Recovered", label + "-" + stamp);
    }

    /// <summary>
    /// The same suggestion for a whole disk: Documents only when Documents is not on that disk, otherwise the
    /// emptiest volume that is on another disk. Empty when every volume on this device belongs to the disk being read.
    /// </summary>
    public static string SuggestDestinationForDisk(int diskIndex, string label)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        if (DestinationProblemForDisk(diskIndex, RecoveredRoot) is null) return Path.Combine(RecoveredRoot, label + "-" + stamp);
        var onDisk = VolumesOnDisk(diskIndex);
        var other = DestinationVolumes("")
            .Where(d => !onDisk.Any(v => string.Equals(v, d.Name.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(d => d.AvailableFreeSpace).FirstOrDefault();
        return other is null ? "" : Path.Combine(other.Name, "DeviceAdvisor-Recovered", label + "-" + stamp);
    }

    /// <summary>
    /// Wraps a path in quotes for a command line. A single trailing backslash would escape the closing quote, so
    /// Windows would hand the program C:\Users\Bob Smith\Documents" instead of the folder; doubling it fixes that.
    /// </summary>
    internal static string Quote(string path)
    {
        var trailing = 0;
        for (var i = path.Length - 1; i >= 0 && path[i] == '\\'; i--) trailing++;
        return "\"" + (trailing % 2 == 1 ? path + "\\" : path) + "\"";
    }

    // ------------------------------------------------------------------ command building
    /// <summary>A fully expanded tool invocation. Built without running anything, so --selftest can inspect it.</summary>
    public sealed record ToolCommand(string Exe, string Arguments, string Destination, string WorkingDirectory)
    {
        public string CommandLine => "\"" + Exe + "\" " + Arguments;
    }

    /// <summary>
    /// Builds the winfr command line. Returns null with a reason when the mode cannot run: no winfr, a Regular-mode
    /// request against a non-NTFS volume, or a destination on the source volume.
    /// </summary>
    public static ToolCommand? BuildWinfr(RecoveryToolItem tool, RecoveryMode mode, string sourceVolume, string destination, string? filter, string fileSystem, out string problem)
    {
        problem = "";
        var source = sourceVolume.TrimEnd('\\');
        if (!source.EndsWith(':')) source += ":";
        if (source.Length != 2)
        {
            problem = "winfr recovers from a drive letter; '" + sourceVolume + "' is not one.";
            return null;
        }
        if (mode.NtfsOnly && fileSystem.Length > 0 && !fileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
        {
            problem = $"{mode.Label} only works on NTFS, and {source} is {fileSystem}. Use Extensive mode, which finds files by signature and works on FAT, exFAT and ReFS.";
            return null;
        }
        var destProblem = DestinationProblem(source, destination);
        if (destProblem is not null)
        {
            problem = destProblem;
            return null;
        }

        var dest = Path.GetFullPath(destination);
        var switches = mode.Key.StartsWith("regular") ? "/regular" : "/extensive";
        // /a answers winfr's console prompts, which is exactly what Microsoft documents it for ("useful in a script file").
        // Both the destination and every /n filter are quoted: a user name with a space in it, or the trailing
        // backslash a folder filter needs, would otherwise split the argument or escape the closing quote.
        var args = $"{source} {Quote(dest)} {switches} /a";

        if (filter is { Length: > 0 })
        {
            var parts = filter.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            if (parts.Count == 0)
            {
                problem = "The filter was empty.";
                return null;
            }
            // Signature mode groups go in one /y: list; anything else is a path or name filter, one /n each.
            if (mode.Key == "extensive-filter" && parts.All(p => SignatureGroups.Contains(p, StringComparer.OrdinalIgnoreCase)))
                args += " /y:" + string.Join(",", parts.Select(p => p.ToUpperInvariant()));
            else
                args += " " + string.Join(" ", parts.Select(p => "/n " + Quote(p)));
        }
        else if (mode.Key.EndsWith("-filter"))
        {
            problem = "This mode needs a filter (a folder, a file name or a list of extensions).";
            return null;
        }

        var exe = tool.ExecutablePath.Length > 0 ? tool.ExecutablePath : "winfr.exe";
        return new ToolCommand(exe, args, dest, dest);
    }

    /// <summary>The signature-mode extension groups winfr documents; "winfr /#" prints the current list on any device.</summary>
    public static readonly string[] SignatureGroups = { "ASF", "JPEG", "MP3", "MPEG", "PDF", "PNG", "ZIP" };

    /// <summary>Runs winfr, answering its console confirmation automatically, and reports the file count it prints.</summary>
    public static async Task<ActionResult> RunWinfrAsync(RecoveryToolItem tool, RecoveryMode mode, string sourceVolume, string destination, string? filter, string fileSystem, IProgress<string> progress, CancellationToken ct)
    {
        try
        {
            if (!tool.IsAvailable) return ActionResult.Failure("Windows File Recovery is not installed. Use Install from the Microsoft Store first.");
            if (!Elevation.IsElevated()) return ActionResult.Failure("winfr requires administrator rights. Use Restart as administrator in the top bar.");
            var cmd = BuildWinfr(tool, mode, sourceVolume, destination, filter, fileSystem, out var problem);
            if (cmd is null) return ActionResult.Failure(problem);

            Directory.CreateDirectory(cmd.Destination);
            var before = RecoveryFolders(cmd.Destination);
            progress.Report("winfr " + cmd.Arguments);
            // winfr asks "Continue? (y/n)" before starting and again before opening the result folder.
            var (exit, output, elapsed) = await ScannerService.RunWithHeartbeatAsync(cmd.Exe, cmd.Arguments, cmd.WorkingDirectory,
                "Windows File Recovery · " + mode.Label, progress, ct, null, "y\ny\ny\n");
            if (exit == ScannerService.ExitCancelled) return ActionResult.Failure("Cancelled after " + Fmt.Duration(elapsed) + ". Anything already written is in " + cmd.Destination + ".");
            if (ScannerService.IsSentinelExit(exit)) return ActionResult.Failure("winfr could not be started. " + Tail(output, 3));

            var folder = RecoveryFolders(cmd.Destination).Except(before).OrderByDescending(f => f).FirstOrDefault()
                         ?? RecoveryFolders(cmd.Destination).OrderByDescending(f => f).FirstOrDefault()
                         ?? cmd.Destination;
            var count = CountFiles(folder);
            var reported = Regex.Match(output, @"(?<n>\d+)\s+files?\s+recovered", RegexOptions.IgnoreCase);
            var tail = Tail(output, 4);
            var ok = count > 0 || reported.Success || output.Contains("Recovery successful", StringComparison.OrdinalIgnoreCase);
            var msg = (ok
                          ? $"winfr recovered {(reported.Success ? reported.Groups["n"].Value : count.ToString())} file(s) into {folder}."
                          : $"winfr finished with exit code {exit} and recovered nothing into {folder}.")
                      + $" Ran for {Fmt.Duration(elapsed)}."
                      + (tail.Length > 0 ? "\n" + tail : "");
            return new ActionResult(ok, msg);
        }
        catch (OperationCanceledException)
        {
            return ActionResult.Failure("Cancelled.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    private static List<string> RecoveryFolders(string destination)
    {
        try
        {
            return Directory.Exists(destination)
                ? Directory.EnumerateDirectories(destination, "Recovery_*").ToList()
                : new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    internal static int CountFiles(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count() : 0;
        }
        catch
        {
            return 0;
        }
    }

    public static async Task<ActionResult> InstallWinfrAsync(RecoveryToolItem tool, IProgress<string> progress, CancellationToken ct)
    {
        if (!WingetService.IsAvailable)
        {
            ManagementService.Open(tool.StoreUri);
            return ActionResult.Failure("winget (App Installer) is not available on this device, so the Microsoft Store was opened instead. Install Windows File Recovery there, then use Re-check.");
        }
        progress.Report("winget install " + tool.WingetId + " from the Microsoft Store…");
        var args = $"install --id {tool.WingetId} --source msstore --accept-package-agreements --accept-source-agreements --disable-interactivity";
        var (exit, output, elapsed) = await ScannerService.RunWithHeartbeatAsync(WingetService.Executable!, args, null, "Install Windows File Recovery", progress, ct);
        if (exit == ScannerService.ExitCancelled) return ActionResult.Failure("Cancelled.");
        if (ScannerService.IsSentinelExit(exit)) return ActionResult.Failure("winget could not be started. " + Tail(output, 3));
        RefreshLocalState(tool);
        if (tool.IsAvailable) return ActionResult.Success($"Windows File Recovery is installed ({tool.ExecutablePath}). Took {Fmt.Duration(elapsed)}.");
        ManagementService.Open(tool.StoreUri);
        return ActionResult.Failure($"winget finished with exit code {exit} but winfr is still not on this device. Store installs need a signed-in Microsoft account, so the Store page was opened instead. {Tail(output, 3)}");
    }

    // ------------------------------------------------------------------ PhotoRec
    /// <summary>
    /// The file families the "documents and pictures" mode enables. These are PhotoRec's own family names, not file
    /// extensions, and an unknown one aborts the whole run with "Syntax error in command line" — every name here was
    /// checked against PhotoRec 7.2. "doc" covers the legacy Office OLE2 formats, "zip" covers docx/xlsx/pptx/ODF,
    /// "txt" covers plain text, HTML and CSV, "raw" the camera formats and "mov" the whole ISO base-media family (MP4).
    /// </summary>
    internal static readonly string[] DocumentFamilies = { "doc", "pdf", "txt", "jpg", "png", "gif", "tif", "bmp", "zip", "one", "psd", "raw", "mov" };

    /// <summary>
    /// Builds the PhotoRec invocation. The documented scripting form is
    /// photorec_win.exe [flags] /cmd &lt;device&gt; &lt;comma-separated commands&gt;, where the commands must come in the order
    /// partition type → options → fileopt → wholespace/freespace → search, and an unrecognised token makes PhotoRec
    /// print "Syntax error in command line" and skip the search (while still exiting 0). PhotoRec appends .1, .2… to
    /// the /d path, so the recovered files land in &lt;destination&gt;\recup.1; the parent has to exist already.
    /// /logname keeps photorec.log with the results instead of in the working directory.
    /// </summary>
    public static ToolCommand? BuildPhotoRec(RecoveryToolItem tool, RecoveryMode mode, string target, string destination, out string problem)
    {
        problem = "";
        if (target.Length == 0)
        {
            problem = "No device or image file to read.";
            return null;
        }
        // A whole physical disk has no drive letter of its own, so the destination has to be checked against every
        // volume that lives on it — otherwise the carve of \\.\PhysicalDrive0 happily writes back onto disk 0.
        var disk = PhysicalDriveIndex(target);
        var destProblem = disk is { } index
            ? DestinationProblemForDisk(index, destination)
            : DestinationProblem(VolumeOfTarget(target), destination);
        if (destProblem is not null)
        {
            problem = destProblem;
            return null;
        }

        // "freespace" asks PhotoRec for the space the file system says is unused, so it needs a file system to read.
        // Against \\.\PhysicalDriveN with partition_none there is no file system at offset 0 — only a partition
        // table — so PhotoRec silently falls back to the whole device. Refuse rather than quietly do something else.
        if (mode.Key == "freespace" && disk is not null)
        {
            problem = WholeDiskFreespaceReason(target);
            return null;
        }

        var dest = Path.GetFullPath(destination);
        var script = mode.Key switch
        {
            "freespace" => "partition_none,options,paranoid,fileopt,everything,enable,freespace,search",
            "documents" => "partition_none,options,paranoid,fileopt,everything,disable," + string.Join(",", DocumentFamilies.Select(f => f + ",enable")) + ",wholespace,search",
            _ => "partition_none,options,paranoid,fileopt,everything,enable,wholespace,search"
        };
        var exe = tool.ExecutablePath.Length > 0 ? tool.ExecutablePath : Path.Combine(FolderOf(tool), "testdisk-7.2", tool.FileName);
        var args = $"/log /logname \"{PhotoRecLog(dest)}\" /d \"{Path.Combine(dest, "recup")}\" /cmd \"{target}\" {script}";
        return new ToolCommand(exe, args, dest, dest);
    }

    public static string PhotoRecLog(string destination) => Path.Combine(destination, "photorec.log");

    /// <summary>Why "carve unallocated space only" cannot be offered against a whole physical disk.</summary>
    public static string WholeDiskFreespaceReason(string target) =>
        "Carving unallocated space only needs a file system to tell PhotoRec which space is free, and " + target +
        " is a whole disk: at offset 0 there is a partition table, not a file system, so PhotoRec would silently read " +
        "the whole device instead. Open one of the disk's volumes to carve its free space, or use 'Carve every file type' here.";

    /// <summary>Runs PhotoRec against a device or image and reports what it carved. Cancelling kills it.</summary>
    public static async Task<ActionResult> RunPhotoRecAsync(RecoveryToolItem tool, RecoveryMode mode, string target, string destination, IProgress<string> progress, CancellationToken ct)
    {
        try
        {
            if (!tool.IsAvailable) return ActionResult.Failure("PhotoRec has not been downloaded yet.");
            var isImage = File.Exists(target);
            if (!isImage && !Elevation.IsElevated())
                return ActionResult.Failure("Reading a raw device requires administrator rights. Use Restart as administrator in the top bar.");
            var cmd = BuildPhotoRec(tool, mode, target, destination, out var problem);
            if (cmd is null) return ActionResult.Failure(problem);

            Directory.CreateDirectory(cmd.Destination);
            var log = PhotoRecLog(cmd.Destination);
            try
            {
                if (File.Exists(log)) File.Delete(log);
            }
            catch
            {
            }
            progress.Report("PhotoRec · " + mode.Label + " · " + cmd.CommandLine);
            var (exit, output, elapsed) = await ScannerService.RunWithHeartbeatAsync(cmd.Exe, cmd.Arguments, cmd.WorkingDirectory,
                "PhotoRec · " + mode.Label, progress, ct, log);
            if (exit == ScannerService.ExitCancelled)
                return ActionResult.Failure($"Cancelled after {Fmt.Duration(elapsed)}. {CountFiles(cmd.Destination)} file(s) had already been written to {cmd.Destination}.");
            if (ScannerService.IsSentinelExit(exit)) return ActionResult.Failure("PhotoRec could not be started. " + Tail(output, 3));

            var (verdict, ok) = ReadPhotoRecLog(log);
            var carved = CountFiles(cmd.Destination);
            if (!ok)
                return ActionResult.Failure($"PhotoRec did not run the search. {verdict} Command line: {cmd.CommandLine}");
            return new ActionResult(true,
                $"PhotoRec carved {carved} file(s) into {cmd.Destination} in {Fmt.Duration(elapsed)}. {verdict} " +
                "Carved files have no original names or folders — PhotoRec sorts them by type into recup.1, recup.2 and so on.");
        }
        catch (OperationCanceledException)
        {
            return ActionResult.Failure("Cancelled.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>
    /// PhotoRec always exits 0, even when it rejected the command line, so the verdict comes from photorec.log:
    /// a completed run ends with "Total: N files found" and "PhotoRec exited normally".
    /// </summary>
    internal static (string verdict, bool ok) ReadPhotoRecLog(string logPath)
    {
        try
        {
            if (!File.Exists(logPath)) return ("No photorec.log was written.", false);
            var text = File.ReadAllText(logPath);
            var syntax = Regex.Match(text, @"Syntax error in command line:.*");
            if (syntax.Success) return (syntax.Value.Trim(), false);
            var total = Regex.Match(text, @"Total:\s*(?<n>\d+)\s*files? found");
            var rejected = Regex.Match(text, @"(?<n>\d+) invalid files found and rejected");
            var normal = text.Contains("PhotoRec exited normally", StringComparison.OrdinalIgnoreCase);
            if (!total.Success) return (normal ? "PhotoRec exited before finding anything." : "The log does not show a completed search.", normal);
            return ($"The log records {total.Groups["n"].Value} file(s) found"
                    + (rejected.Success ? $" and {rejected.Groups["n"].Value} rejected as invalid" : "") + ".", true);
        }
        catch (Exception ex)
        {
            return ("The log could not be read: " + ex.Message, false);
        }
    }

    // ------------------------------------------------------------------ imaging
    /// <summary>
    /// Drive letters of every volume that sits on the given physical disk. Built from Win32_DiskPartition.DiskIndex
    /// and the Win32_LogicalDiskToPartition association rather than an ASSOCIATORS query, because the DeviceID of a
    /// disk drive (\\.\PHYSICALDRIVE0) has to be escaped inside WQL and different providers disagree about how.
    /// </summary>
    private static readonly Dictionary<int, List<string>> VolumeCache = new();
    private static DateTime _volumeCacheAt = DateTime.MinValue;

    public static List<string> VolumesOnDisk(int diskIndex)
    {
        // The mapping costs two WMI queries and is asked for once per disk per blade, so it is cached briefly.
        lock (VolumeCache)
        {
            if ((DateTime.Now - _volumeCacheAt).TotalSeconds > 30) VolumeCache.Clear();
            if (VolumeCache.TryGetValue(diskIndex, out var cached)) return cached;
        }
        var result = ReadVolumesOnDisk(diskIndex);
        lock (VolumeCache)
        {
            if (VolumeCache.Count == 0) _volumeCacheAt = DateTime.Now;
            VolumeCache[diskIndex] = result;
        }
        return result;
    }

    private static List<string> ReadVolumesOnDisk(int diskIndex)
    {
        var letters = new List<string>();
        try
        {
            // Partitions on this disk, by their "Disk #0, Partition #1" identity.
            var partitions = new HashSet<string>(
                Wmi.Query("SELECT DeviceID, DiskIndex FROM Win32_DiskPartition")
                    .Where(p => Wmi.Int(p, "DiskIndex") == diskIndex)
                    .Select(p => Wmi.Str(p, "DeviceID"))
                    .Where(id => id.Length > 0),
                StringComparer.OrdinalIgnoreCase);
            if (partitions.Count == 0) return letters;

            foreach (var link in Wmi.Query("SELECT Antecedent, Dependent FROM Win32_LogicalDiskToPartition"))
            {
                var partition = RefValue(Wmi.Str(link, "Antecedent"));
                if (partition.Length == 0 || !partitions.Contains(partition)) continue;
                var letter = RefValue(Wmi.Str(link, "Dependent"));
                if (letter.Length > 0 && !letters.Contains(letter, StringComparer.OrdinalIgnoreCase)) letters.Add(letter);
            }
        }
        catch
        {
        }
        letters.Sort(StringComparer.OrdinalIgnoreCase);
        return letters;
    }

    /// <summary>Pulls the DeviceID out of a WMI reference such as \\HOST\root\cimv2:Win32_LogicalDisk.DeviceID="C:".</summary>
    internal static string RefValue(string reference)
    {
        if (reference.Length == 0) return "";
        var open = reference.IndexOf('"');
        if (open < 0) return "";
        var close = reference.LastIndexOf('"');
        return close > open ? reference.Substring(open + 1, close - open - 1) : "";
    }

    /// <summary>Used space across the volumes of a disk — roughly what a VSS image of it will occupy.</summary>
    public static long UsedBytesOnDisk(int diskIndex)
    {
        long used = 0;
        foreach (var letter in VolumesOnDisk(diskIndex))
        {
            try
            {
                var d = new DriveInfo(letter + "\\");
                if (d.IsReady) used += d.TotalSize - d.AvailableFreeSpace;
            }
            catch
            {
            }
        }
        return used;
    }

    /// <summary>Builds the Disk2vhd command line for a whole disk, refusing a destination on the disk being imaged.</summary>
    public static ToolCommand? BuildImage(RecoveryToolItem tool, DiskItem disk, string destinationFile, out string problem)
    {
        problem = "";
        var volumes = VolumesOnDisk(disk.Index);
        if (volumes.Count == 0)
        {
            problem = $"Disk {disk.Index} has no volume with a drive letter, and Disk2vhd images volumes by letter. Use TestDisk to look at the partition table, or image the disk with a hardware imager.";
            return null;
        }
        string destRoot;
        try
        {
            destRoot = (Path.GetPathRoot(Path.GetFullPath(destinationFile)) ?? "").TrimEnd('\\');
        }
        catch (Exception ex)
        {
            problem = "The destination path is not valid: " + ex.Message;
            return null;
        }
        if (destRoot.Length == 0)
        {
            problem = "The destination needs to be a path on a volume.";
            return null;
        }
        if (volumes.Any(v => string.Equals(v, destRoot, StringComparison.OrdinalIgnoreCase)))
        {
            problem = $"{destRoot} is on disk {disk.Index}, the disk being imaged. An image has to be written to a different disk — writing it to the source both risks the data and cannot finish (the image would contain itself).";
            return null;
        }
        var needed = UsedBytesOnDisk(disk.Index);
        var free = 0L;
        try
        {
            free = new DriveInfo(destRoot + "\\").AvailableFreeSpace;
        }
        catch
        {
        }
        if (needed > 0 && free > 0 && free < needed)
        {
            problem = $"{destRoot} has {Fmt.Bytes(free)} free; the volumes on disk {disk.Index} hold about {Fmt.Bytes(needed)} of data. Free up space or choose another disk.";
            return null;
        }

        var file = Path.GetFullPath(destinationFile);
        if (!file.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase)) file += ".vhdx";
        var exe = tool.ExecutablePath.Length > 0 ? tool.ExecutablePath : Path.Combine(FolderOf(tool), tool.FileName);
        var args = $"-accepteula {string.Join(" ", volumes)} \"{file}\"";
        return new ToolCommand(exe, args, file, Path.GetDirectoryName(file) ?? "");
    }

    /// <summary>
    /// Runs Disk2vhd. It is a windowed program, so there is no console output to follow: progress is the size of the
    /// .vhdx as it grows, and the verdict is whether the file exists and stopped growing when the process exited.
    /// </summary>
    public static async Task<ActionResult> CreateImageAsync(RecoveryToolItem tool, DiskItem disk, string destinationFile, IProgress<string> progress, CancellationToken ct)
    {
        try
        {
            if (!tool.IsAvailable) return ActionResult.Failure("Disk2vhd has not been downloaded yet.");
            if (!Elevation.IsElevated()) return ActionResult.Failure("Imaging a disk requires administrator rights. Use Restart as administrator in the top bar.");
            var cmd = BuildImage(tool, disk, destinationFile, out var problem);
            if (cmd is null) return ActionResult.Failure(problem);
            Directory.CreateDirectory(Path.GetDirectoryName(cmd.Destination)!);
            if (File.Exists(cmd.Destination)) return ActionResult.Failure(cmd.Destination + " already exists. Choose another name so an existing image is never overwritten.");

            progress.Report("Disk2vhd " + cmd.Arguments);
            var (exit, output, elapsed) = await ScannerService.RunWithHeartbeatAsync(cmd.Exe, cmd.Arguments, cmd.WorkingDirectory,
                "Imaging disk " + disk.Index, progress, ct, cmd.Destination);
            if (exit == ScannerService.ExitCancelled)
            {
                try
                {
                    if (File.Exists(cmd.Destination)) File.Delete(cmd.Destination);
                }
                catch
                {
                }
                return ActionResult.Failure("Cancelled after " + Fmt.Duration(elapsed) + "; the partial image was removed.");
            }
            if (ScannerService.IsSentinelExit(exit)) return ActionResult.Failure("Disk2vhd could not be started. " + Tail(output, 3));
            if (!File.Exists(cmd.Destination))
                return ActionResult.Failure($"Disk2vhd exited with code {exit} but wrote no image to {cmd.Destination}. {Tail(output, 3)}");
            var size = new FileInfo(cmd.Destination).Length;
            return ActionResult.Success($"Imaged disk {disk.Index} to {cmd.Destination} ({Fmt.Bytes(size)}) in {Fmt.Duration(elapsed)}. " +
                                        "Mount it read-only from Disk Management (Action ▸ Attach VHD) and recover from the copy rather than the disk.");
        }
        catch (OperationCanceledException)
        {
            return ActionResult.Failure("Cancelled.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>wbadmin start backup -allCritical: a bootable system image on another disk.</summary>
    public static async Task<ActionResult> SystemImageAsync(string targetVolume, IProgress<string> progress, CancellationToken ct)
    {
        if (!Elevation.IsElevated()) return ActionResult.Failure("wbadmin requires administrator rights. Use Restart as administrator in the top bar.");
        var target = targetVolume.TrimEnd('\\');
        var systemDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
        if (string.Equals(target, systemDrive, StringComparison.OrdinalIgnoreCase))
            return ActionResult.Failure($"A system image cannot be written to {systemDrive}, the volume it is imaging. Choose another disk.");
        var args = $"start backup -backupTarget:{target} -include:{systemDrive} -allCritical -vssCopy -quiet";
        progress.Report("wbadmin " + args);
        var (exit, output, elapsed) = await ScannerService.RunWithHeartbeatAsync("wbadmin.exe", args, null, "System image to " + target, progress, ct);
        if (exit == ScannerService.ExitCancelled) return ActionResult.Failure("Cancelled after " + Fmt.Duration(elapsed) + ".");
        if (ScannerService.IsSentinelExit(exit)) return ActionResult.Failure("wbadmin could not be started. " + Tail(output, 3));
        var folder = Path.Combine(target + "\\", "WindowsImageBackup");
        return exit == 0
            ? ActionResult.Success($"A system image was written to {folder} in {Fmt.Duration(elapsed)}.")
            : ActionResult.Failure($"wbadmin finished with exit code {exit}. {Tail(output, 5)}");
    }

    // ------------------------------------------------------------------ download
    /// <summary>Fetches a tool's zip from its vendor, verifies it really is a zip, and extracts it into the tool folder.</summary>
    public static async Task<ActionResult> DownloadAsync(RecoveryToolItem item, IProgress<string> progress, CancellationToken ct)
    {
        try
        {
            if (item.Kind != RecoveryToolKind.Download) return ActionResult.Failure(item.Name + " is not downloaded; it is part of Windows.");
            if (item.DownloadUrl.Length == 0) return ActionResult.Failure("No download location is configured for " + item.Name + ".");
            var folder = FolderOf(item);
            Directory.CreateDirectory(folder);
            var name = Path.GetFileName(new Uri(item.DownloadUrl).AbsolutePath);
            if (name.Length == 0) name = item.Key + ".zip";
            var temp = Path.Combine(folder, name + ".partial");
            var zip = Path.Combine(folder, name);

            using (var response = await Http.GetAsync(item.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!response.IsSuccessStatusCode)
                    return ActionResult.Failure($"{item.Vendor} answered {(int)response.StatusCode} {response.ReasonPhrase}. The download location may have moved; use the vendor page link.");
                var type = response.Content.Headers.ContentType?.MediaType ?? "";
                if (type.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                    return ActionResult.Failure("The vendor returned a web page instead of the archive. Download it by hand from " + item.HomePage + " into " + folder + ".");
                var total = response.Content.Headers.ContentLength;
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var target = File.Create(temp);
                var buffer = new byte[1 << 16];
                long read = 0;
                var sw = Stopwatch.StartNew();
                var last = 0L;
                int n;
                while ((n = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, n), ct);
                    read += n;
                    if (sw.ElapsedMilliseconds - last > 400)
                    {
                        last = sw.ElapsedMilliseconds;
                        var speed = read / Math.Max(1, sw.Elapsed.TotalSeconds);
                        progress.Report(total is > 0
                            ? $"Downloading {item.Name}… {Fmt.Bytes((ulong)read)} of {Fmt.Bytes((ulong)total.Value)} ({100 * read / total.Value}%) · {Fmt.Bytes((ulong)speed)}/s"
                            : $"Downloading {item.Name}… {Fmt.Bytes((ulong)read)} · {Fmt.Bytes((ulong)speed)}/s");
                    }
                }
            }

            if (!LooksLikeZip(temp))
            {
                try { File.Delete(temp); } catch { }
                return ActionResult.Failure($"What {item.Vendor} sent is not a zip archive (it does not start with PK\\x03\\x04). Download it by hand from {item.HomePage}.");
            }
            if (File.Exists(zip)) File.Delete(zip);
            File.Move(temp, zip);

            progress.Report("Extracting into " + folder + "…");
            ZipFile.ExtractToDirectory(zip, folder, true);
            File.Delete(zip);

            RefreshLocalState(item);
            if (!item.IsAvailable)
                return ActionResult.Failure($"The archive was extracted into {folder} but {item.FileName} was not found inside it.");
            return ActionResult.Success($"{item.Name} {item.Version} was downloaded and extracted to {Path.GetDirectoryName(item.ExecutablePath)}.");
        }
        catch (OperationCanceledException)
        {
            return ActionResult.Failure("Download cancelled.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>Every zip starts with the local file header signature PK\x03\x04 (or PK\x05\x06 when it is empty).</summary>
    internal static bool LooksLikeZip(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var head = new byte[4];
            if (fs.Read(head, 0, 4) != 4) return false;
            return head[0] == 0x50 && head[1] == 0x4B && (head[2] == 0x03 || head[2] == 0x05 || head[2] == 0x07);
        }
        catch
        {
            return false;
        }
    }

    public static ActionResult DeleteDownload(RecoveryToolItem item)
    {
        try
        {
            if (item.Kind != RecoveryToolKind.Download) return ActionResult.Failure("Built-in tools cannot be removed.");
            var folder = FolderOf(item);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            RefreshLocalState(item);
            var shares = SharesFolderWith(item);
            return ActionResult.Success((shares.Length > 0 ? item.Name + " and " + shares + " were" : item.Name + " was") + " removed from " + folder + ".");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>Opens an interactive tool (TestDisk) in its own window, optionally pointed at a device.</summary>
    public static ActionResult Launch(RecoveryToolItem item, string? argument = null)
    {
        if (!item.IsAvailable) return ActionResult.Failure("Download " + item.Name + " first.");
        try
        {
            Process.Start(new ProcessStartInfo(item.ExecutablePath, argument is { Length: > 0 } ? "\"" + argument + "\"" : "")
            {
                UseShellExecute = true,
                Verb = item.RequiresAdmin && !Elevation.IsElevated() ? "runas" : "",
                WorkingDirectory = Path.GetDirectoryName(item.ExecutablePath) ?? ""
            });
            return ActionResult.Success(item.Name + " was opened in its own window.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>The raw device path PhotoRec and TestDisk read: \\.\PhysicalDriveN for a disk, \\.\X: for a volume.</summary>
    public static string DevicePath(int diskIndex) => @"\\.\PhysicalDrive" + diskIndex;

    public static string DevicePath(string volume) => @"\\.\" + volume.TrimEnd('\\');

    private static string Tail(string output, int lines)
    {
        var all = output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();
        return string.Join("\n", all.Skip(Math.Max(0, all.Count - lines)));
    }
}
