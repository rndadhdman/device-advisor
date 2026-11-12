using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Apps;

namespace DeviceAdvisor.Services.Drivers;

/// <summary>
/// Driver backups for Driver Finder: the third-party packages in the Windows driver store (pnputil /enum-drivers),
/// exported one package per folder with a manifest that maps each INF to the devices that used it, listed, restored
/// (pnputil /add-driver … /install), deleted to the Recycle Bin, and — guarded — superseded store packages removed.
/// </summary>
public static partial class DriverBackupService
{
    public const string AppKey = DriverFinderService.AppKey;

    public static string Root => AppPaths.BackupsFor(AppKey);

    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerOptions.Default)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    // ================================================================== the driver store
    /// <summary>
    /// Third-party packages in the driver store. Uses pnputil's XML output where this build has it (Windows 11 and
    /// late Windows 10), the localised text output otherwise, and Win32_PnPSignedDriver as the last resort (that one
    /// only knows packages bound to a device). <paramref name="note"/> says which was used.
    /// </summary>
    public static List<DriverStorePackage> EnumerateStore(IEnumerable<DeviceRecord>? devices, out string note)
    {
        List<DriverStorePackage> list;
        var (xml, xmlError) = DeviceInventory.RunPnputil("/enum-drivers /format xml", 60);
        if (xml is not null && xml.Contains("<PnpUtil", StringComparison.Ordinal))
        {
            list = ParseEnumXml(xml);
            note = $"{list.Count} third-party package(s) from pnputil";
        }
        else
        {
            var (text, textError) = DeviceInventory.RunPnputil("/enum-drivers", 60);
            list = text is null ? new List<DriverStorePackage>() : ParseEnumText(text);
            if (list.Count > 0) note = $"{list.Count} third-party package(s) from pnputil (text output; this build has no /format xml)";
            else
            {
                list = FromWmi();
                note = $"{list.Count} package(s) bound to a device, from Win32_PnPSignedDriver (pnputil gave nothing: {textError ?? xmlError ?? "no output"})";
            }
        }
        if (devices is not null) MarkUsage(list, devices);
        return list.OrderBy(p => p.ClassName, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.OriginalName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static List<DriverStorePackage> ParseEnumXml(string xml)
    {
        var list = new List<DriverStorePackage>();
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch
        {
            return list;
        }
        foreach (var e in doc.Descendants("Driver"))
        {
            var published = (string?)e.Attribute("DriverName") ?? "";
            if (published.Length == 0) continue;
            var (version, date) = SplitDriverVersion(e.Element("DriverVersion")?.Value ?? "");
            list.Add(new DriverStorePackage
            {
                PublishedName = published,
                OriginalName = e.Element("OriginalName")?.Value.Trim() ?? "",
                Provider = e.Element("ProviderName")?.Value.Trim() ?? "",
                ClassName = e.Element("ClassName")?.Value.Trim() ?? "",
                Version = version,
                Date = date,
                Signer = e.Element("SignerName")?.Value.Trim() ?? ""
            });
        }
        return list;
    }

    /// <summary>
    /// The text output is localised, so the labels are not trusted: each block of "label: value" lines is read by
    /// position, and the published name is the value that looks like oemNN.inf.
    /// </summary>
    internal static List<DriverStorePackage> ParseEnumText(string text)
    {
        var list = new List<DriverStorePackage>();
        var blocks = Regex.Split(text.Replace("\r", ""), @"\n\s*\n");
        foreach (var block in blocks)
        {
            var values = block.Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.Contains(':'))
                .Select(l => l[(l.IndexOf(':') + 1)..].Trim())
                .ToList();
            var publishedIndex = values.FindIndex(v => OemInf().IsMatch(v));
            if (publishedIndex < 0) continue;
            string At(int offset) => publishedIndex + offset < values.Count ? values[publishedIndex + offset] : "";
            // Published, Original, Provider, Class, Class GUID, Driver Version, Signer: the order pnputil has used since Windows 10.
            var versionText = values.Skip(publishedIndex).FirstOrDefault(v => DriverVersionText().IsMatch(v)) ?? "";
            var (version, date) = SplitDriverVersion(versionText);
            var classGuidIndex = values.FindIndex(publishedIndex, v => v.StartsWith('{'));
            list.Add(new DriverStorePackage
            {
                PublishedName = values[publishedIndex],
                OriginalName = At(1),
                Provider = At(2),
                ClassName = At(3),
                Version = version,
                Date = date,
                Signer = classGuidIndex >= 0 && classGuidIndex + 2 < values.Count ? values[classGuidIndex + 2] : ""
            });
        }
        return list;
    }

    /// <summary>"09/26/2025 1.0.0.12" (pnputil, always US date order) → ("1.0.0.12", 2025-09-26).</summary>
    internal static (string Version, DateTime? Date) SplitDriverVersion(string s)
    {
        s = (s ?? "").Trim();
        var m = DriverVersionText().Match(s);
        if (!m.Success) return (s, null);
        DateTime? date = DateTime.TryParseExact(m.Groups[1].Value, new[] { "MM/dd/yyyy", "M/d/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : null;
        return (m.Groups[2].Value, date);
    }

    private static List<DriverStorePackage> FromWmi()
    {
        var list = new Dictionary<string, DriverStorePackage>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in Wmi.Query("SELECT InfName, DriverProviderName, DeviceClass, DriverVersion, DriverDate, Signer FROM Win32_PnPSignedDriver"))
        {
            var inf = Wmi.Str(s, "InfName");
            if (!OemInf().IsMatch(inf) || list.ContainsKey(inf)) continue;
            list[inf] = new DriverStorePackage
            {
                PublishedName = inf,
                Provider = Wmi.Str(s, "DriverProviderName"),
                ClassName = Wmi.Str(s, "DeviceClass"),
                Version = Wmi.Str(s, "DriverVersion"),
                Date = Wmi.Date(s, "DriverDate"),
                Signer = Wmi.Str(s, "Signer")
            };
        }
        return list.Values.ToList();
    }

    /// <summary>
    /// Marks which packages a device (connected now or before) uses, and which are superseded: an older version of a
    /// package (same original INF and provider) whose newer version is in the store, while the old one is used by nothing.
    /// </summary>
    public static void MarkUsage(List<DriverStorePackage> packages, IEnumerable<DeviceRecord> devices)
    {
        var users = devices.Where(d => d.InfName.Length > 0)
            .GroupBy(d => d.InfName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(d => d.Name + (d.IsPresent ? "" : " (not connected)")).Distinct().ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var p in packages)
        {
            p.Devices = users.TryGetValue(p.PublishedName, out var names) ? names : new List<string>();
            p.InUse = p.Devices.Count > 0;
            p.IsSuperseded = false;
        }
        foreach (var group in packages.Where(p => p.OriginalName.Length > 0)
                     .GroupBy(p => (p.OriginalName.ToUpperInvariant(), p.Provider.ToUpperInvariant())))
        {
            var members = group.ToList();
            if (members.Count < 2) continue;
            foreach (var m in members)
                if (!m.InUse && members.Any(n => !ReferenceEquals(n, m) && n.InUse && DriverVersion.IsNewer(n.Version, n.Date, m.Version, m.Date)))
                    m.IsSuperseded = true;
        }
    }

    // ================================================================== backing up
    /// <summary>
    /// Exports every third-party package in the store into a new backup folder with a manifest. With
    /// <paramref name="destinationParent"/> (a flash drive, a share) the backup is a new folder named after this PC and
    /// the time inside it; without it, the app's own backup folder is used.
    /// </summary>
    public static Task<(ActionResult Result, DriverBackupInfo? Backup)> BackupAllAsync(string reason, IReadOnlyList<DeviceRecord> devices, SystemIdentity? identity,
        IProgress<string>? progress, CancellationToken ct, string? destinationParent = null, bool inUseOnly = false) =>
        Task.Run(() =>
        {
            progress?.Report("Listing the driver store…");
            var store = EnumerateStore(devices, out _);
            // "In use" counts devices connected now and devices connected before (a docking station, a printer).
            if (inUseOnly) store = store.Where(p => p.InUse).ToList();
            return Export(store, reason, identity, progress, ct, destinationParent);
        }, ct);

    /// <summary>Free bytes on the drive that holds <paramref name="folder"/>, or null when it cannot be read (a share without quota info).</summary>
    internal static long? FreeSpace(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            return string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>"12.4 GB free on E:\" for the backup dialog; empty when unknown.</summary>
    public static string FreeSpaceText(string folder) =>
        FreeSpace(folder) is { } free ? Fmt.Bytes(free) + " free on " + Path.GetPathRoot(Path.GetFullPath(folder)) : "";

    /// <summary>Below this much free space the backup stops before the next package rather than failing half-way through one.</summary>
    private const long MinFreeBytes = 256L * 1024 * 1024;

    /// <summary>The folder name a backup gets inside a folder the user chose: "Driver backup - PCNAME - 2026-11-11 0930".</summary>
    public static string ExternalFolderName(DateTime when) =>
        DriverHttp.SafeName($"Driver backup - {Environment.MachineName} - {when:yyyy-MM-dd HHmm}");

    /// <summary>True when <paramref name="folder"/> is inside the app's own backup folder.</summary>
    public static bool IsUnderRoot(string folder)
    {
        try
        {
            return Path.GetFullPath(folder).TrimEnd('\\').StartsWith(Path.GetFullPath(Root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Exports the named packages (oemNN.inf) into a new backup run — the pre-install backup.</summary>
    public static Task<(ActionResult Result, DriverBackupInfo? Backup)> BackupPackagesAsync(IEnumerable<string> publishedNames, string reason,
        IReadOnlyList<DeviceRecord> devices, SystemIdentity? identity, IProgress<string>? progress, CancellationToken ct)
    {
        var wanted = publishedNames.Where(n => OemInf().IsMatch(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Task.Run(() =>
        {
            if (wanted.Count == 0) return (ActionResult.Success("No third-party driver package to back up."), (DriverBackupInfo?)null);
            var store = EnumerateStore(devices, out _).Where(p => wanted.Contains(p.PublishedName)).ToList();
            // A package the store listing missed is still exported by name.
            foreach (var name in wanted.Where(n => store.All(p => !string.Equals(p.PublishedName, n, StringComparison.OrdinalIgnoreCase))))
                store.Add(new DriverStorePackage { PublishedName = name });
            return Export(store, reason, identity, progress, ct);
        }, ct);
    }

    private static (ActionResult, DriverBackupInfo?) Export(List<DriverStorePackage> packages, string reason, SystemIdentity? identity,
        IProgress<string>? progress, CancellationToken ct, string? destinationParent = null)
    {
        if (packages.Count == 0) return (ActionResult.Failure("There are no third-party driver packages in the driver store to back up."), null);
        var runId = AppPaths.NewRunId();
        string folder;
        if (destinationParent is null)
        {
            folder = AppPaths.BackupRun(AppKey, runId);
        }
        else
        {
            if (!Directory.Exists(destinationParent))
                return (ActionResult.Failure("The folder you chose is not there any more (was the drive removed?): " + destinationParent), null);
            var name = ExternalFolderName(DateTime.Now);
            folder = Path.Combine(destinationParent, name);
            for (var n = 2; Directory.Exists(folder); n++) folder = Path.Combine(destinationParent, name + " (" + n + ")");
        }
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            return (ActionResult.Failure("The backup folder could not be created in " + (destinationParent ?? Root) + ": " + ex.Message), null);
        }
        var info = new DriverBackupInfo
        {
            Folder = folder,
            RunId = runId,
            Created = DateTime.Now,
            MachineName = Environment.MachineName,
            SystemModel = identity?.DisplayName ?? "",
            Reason = reason
        };
        var failed = new List<string>();
        var done = 0;
        var outOfSpace = false;
        foreach (var p in packages)
        {
            ct.ThrowIfCancellationRequested();
            if (FreeSpace(folder) is { } free && free < MinFreeBytes)
            {
                outOfSpace = true;
                failed.Add($"The drive is full ({Fmt.Bytes(free)} free): the backup stopped after {info.Entries.Count} of {packages.Count} package(s). " +
                           "What was copied is kept and can be restored; use a bigger drive, or back up only the drivers your devices use.");
                break;
            }
            done++;
            progress?.Report($"Backing up {p.PublishedName} ({done} of {packages.Count})…");
            var sub = DriverHttp.SafeName(Path.GetFileNameWithoutExtension(p.PublishedName) + "_" +
                                          (p.OriginalName.Length > 0 ? Path.GetFileNameWithoutExtension(p.OriginalName) : "package"));
            var target = Path.Combine(folder, sub);
            Directory.CreateDirectory(target);
            var (output, error) = DeviceInventory.RunPnputil($"/export-driver {p.PublishedName} \"{target}\"", 300);
            var infs = SafeFiles(target, "*.inf");
            if (infs.Count == 0)
            {
                failed.Add(p.PublishedName + ": " + (error ?? Fmt.Truncate((output ?? "").Trim(), 160)));
                TryDelete(target);
                continue;
            }
            if (FreeSpace(folder) is { } after && after < 16L * 1024 * 1024)
            {
                // The export probably ran out of room part-way: a package missing files must not be restored later.
                failed.Add(p.PublishedName + ": the drive filled up while copying it, so it was left out.");
                TryDelete(target);
                outOfSpace = true;
                break;
            }
            info.Entries.Add(new DriverBackupEntry
            {
                PublishedName = p.PublishedName,
                OriginalName = p.OriginalName.Length > 0 ? p.OriginalName : Path.GetFileName(infs[0]),
                Provider = p.Provider,
                ClassName = p.ClassName,
                Version = p.Version,
                Date = p.Date,
                SubFolder = sub,
                Devices = p.Devices.ToList()
            });
        }
        info.PackageCount = info.Entries.Count;
        if (outOfSpace) info.Reason += " (incomplete: the drive was full)";
        try
        {
            WriteManifest(info);
        }
        catch (Exception ex)
        {
            failed.Add("The manifest could not be written (" + ex.Message + "); the packages can still be restored as a folder of driver files.");
        }
        WriteRestoreKit(info);
        info.SizeBytes = FolderSize(folder);
        info.IsExternal = destinationParent is not null && !IsUnderRoot(folder);
        var ok = info.Entries.Count > 0;
        ActionLog.Write(AppKey, "backup", folder, info.SizeBytes, $"{info.Entries.Count} package(s) exported, {failed.Count} failed ({reason})");
        if (!ok) TryDelete(folder);
        var message = (outOfSpace ? "Stopped early, the drive is full. " : "")
                      + $"{info.Entries.Count} driver package(s) backed up to {folder} ({Fmt.Bytes(info.SizeBytes)})"
                      + (failed.Count > 0 ? $"; {(outOfSpace ? "notes" : failed.Count + " could not be exported")}:\n" + string.Join("\n", failed.Take(5)) : ".");
        return (new ActionResult(ok && failed.Count == 0, ok ? message : "Nothing could be exported. " + string.Join("\n", failed.Take(5))), ok ? info : null);
    }

    private static void WriteManifest(DriverBackupInfo info)
    {
        // camelCase with "app", "runId", "created" and "note" so the Restore Center lists the run with a note that says where to restore it.
        var node = JsonSerializer.SerializeToNode(info, ManifestJson) as JsonObject ?? new JsonObject();
        node["app"] = AppKey;
        node["note"] = $"Driver backup: {info.PackageCount} package(s) — {info.Reason}. Restore it from Driver Finder › Backups.";
        File.WriteAllText(AppPaths.ManifestIn(info.Folder), node.ToJsonString(ManifestJson), Encoding.UTF8);
    }

    /// <summary>
    /// A backup on a flash drive must also be usable on a PC without Device Advisor: a README and a restore script that
    /// runs the same pnputil command Restore uses. Failure to write them never fails the backup.
    /// </summary>
    private static void WriteRestoreKit(DriverBackupInfo info)
    {
        try
        {
            File.WriteAllText(Path.Combine(info.Folder, "README.txt"),
                $"Driver backup made by Device Advisor (Driver Finder)\r\n" +
                $"PC: {info.MachineName}{(info.SystemModel.Length > 0 ? " - " + info.SystemModel : "")}\r\n" +
                $"Made: {info.Created:yyyy-MM-dd HH:mm}\r\n" +
                $"Packages: {info.PackageCount} (one folder each)\r\n\r\n" +
                "To restore on this or another PC:\r\n" +
                "  - In Device Advisor: Apps > Driver Finder > Backups > Load backup from folder..., pick this folder, then Restore.\r\n" +
                "  - Without Device Advisor: right-click \"Restore drivers.cmd\" and choose \"Run as administrator\".\r\n\r\n" +
                "Restoring adds every package to the Windows driver store (pnputil /add-driver ... /subdirs /install).\r\n" +
                "Windows then uses each one for any matching device, now or when that device is connected later.\r\n" +
                "Packages for hardware the PC does not have are stored and do nothing until such hardware appears.\r\n",
                Encoding.UTF8);
            File.WriteAllText(Path.Combine(info.Folder, "Restore drivers.cmd"),
                "@echo off\r\n" +
                "rem Restores the drivers in this folder. Made by Device Advisor (Driver Finder).\r\n" +
                "net session >nul 2>&1\r\n" +
                "if errorlevel 1 (\r\n" +
                "  echo Right-click \"Restore drivers.cmd\" and choose \"Run as administrator\".\r\n" +
                "  pause\r\n" +
                "  exit /b 1\r\n" +
                ")\r\n" +
                "pnputil /add-driver \"%~dp0*.inf\" /subdirs /install\r\n" +
                "echo.\r\n" +
                "echo Done. Some drivers need a restart to finish.\r\n" +
                "pause\r\n",
                Encoding.ASCII);
        }
        catch (Exception ex)
        {
            Log.Warn(AppKey, "The README / restore script could not be written into " + info.Folder + ": " + ex.Message);
        }
    }

    // ================================================================== loading a backup from any folder
    /// <summary>
    /// Finds driver backups in a folder the user picked: the folder itself when it holds a manifest, else backups one or
    /// two levels down (a flash drive's root, a "Driver backups" folder), else — when the folder holds .inf files — the
    /// folder as a loose driver backup without a manifest. Empty when there is nothing restorable.
    /// </summary>
    public static List<DriverBackupInfo> LoadFromFolder(string folder)
    {
        var found = new List<DriverBackupInfo>();
        if (!Directory.Exists(folder)) return found;

        if (ReadBackupAt(folder) is { } here)
        {
            found.Add(here);
            return found;
        }
        foreach (var child in SafeDirs(folder))
        {
            if (ReadBackupAt(child) is { } b) found.Add(b);
            else
                foreach (var grandChild in SafeDirs(child))
                    if (ReadBackupAt(grandChild) is { } g) found.Add(g);
            if (found.Count >= 50) break;
        }
        if (found.Count > 0) return found.OrderByDescending(b => b.Created).ToList();

        var loose = Loose(folder);
        if (loose is not null) found.Add(loose);
        return found;
    }

    /// <summary>A backup with a manifest at exactly this folder, or null.</summary>
    public static DriverBackupInfo? ReadBackupAt(string folder)
    {
        var info = ReadManifest(folder);
        if (info is null) return null;
        info.Folder = folder;
        info.IsExternal = !IsUnderRoot(folder);
        if (info.PackageCount == 0) info.PackageCount = info.Entries.Count;
        info.SizeBytes = FolderSize(folder);
        return info;
    }

    /// <summary>A folder of .inf files with no manifest, as a backup that can be restored as a whole (or by package).</summary>
    public static DriverBackupInfo? Loose(string folder)
    {
        // Bounded and tolerant of protected folders, so picking a whole drive cannot hang or fail outright.
        List<string> infs;
        try
        {
            infs = Directory.EnumerateFiles(folder, "*.inf", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 6,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            }).Take(501).ToList();
        }
        catch
        {
            return null;
        }
        if (infs.Count == 0) return null;
        var root = Path.GetFullPath(folder).TrimEnd('\\');
        var info = new DriverBackupInfo
        {
            Folder = folder,
            RunId = Path.GetFileName(root),
            Created = Directory.GetLastWriteTime(folder),
            Reason = "Folder of driver files (no Device Advisor manifest)",
            IsExternal = !IsUnderRoot(folder),
            IsLooseFolder = true,
            SizeBytes = FolderSize(folder)
        };
        foreach (var inf in infs.Take(500))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(inf))!;
            var (provider, cls, version, date) = ReadInfHeader(inf);
            info.Entries.Add(new DriverBackupEntry
            {
                OriginalName = Path.GetFileName(inf),
                Provider = provider,
                ClassName = cls,
                Version = version,
                Date = date,
                SubFolder = dir.Length > root.Length ? dir[(root.Length + 1)..] : ""
            });
        }
        info.PackageCount = info.Entries.Count;
        return info;
    }

    /// <summary>Provider, Class and DriverVer from an INF's [Version] section (literal values only; %strings% are left as written).</summary>
    internal static (string Provider, string Class, string Version, DateTime? Date) ReadInfHeader(string inf)
    {
        string provider = "", cls = "", version = "";
        DateTime? date = null;
        try
        {
            var inVersion = false;
            foreach (var raw in File.ReadLines(inf).Take(200))
            {
                var line = raw.Trim();
                if (line.StartsWith('['))
                {
                    if (inVersion) break;
                    inVersion = line.Equals("[Version]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (!inVersion || !line.Contains('=')) continue;
                var key = line[..line.IndexOf('=')].Trim();
                var value = line[(line.IndexOf('=') + 1)..].Split(';')[0].Trim().Trim('"');
                if (key.Equals("Provider", StringComparison.OrdinalIgnoreCase)) provider = value;
                else if (key.Equals("Class", StringComparison.OrdinalIgnoreCase)) cls = value;
                else if (key.Equals("DriverVer", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = value.Split(',', 2, StringSplitOptions.TrimEntries);
                    if (parts.Length == 2) version = parts[1];
                    if (DateTime.TryParseExact(parts[0], new[] { "MM/dd/yyyy", "M/d/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) date = d;
                }
            }
        }
        catch
        {
        }
        return (provider, cls, version, date);
    }

    private static List<string> SafeDirs(string folder)
    {
        try
        {
            return Directory.GetDirectories(folder).ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    // ================================================================== listing, restoring, deleting
    /// <summary>
    /// The backups in the app's own folder, plus the backups the user saved to or loaded from other folders
    /// (<paramref name="externalFolders"/>). An external folder that is not there (the flash drive is unplugged) is
    /// listed as unavailable rather than dropped, so it can be removed from the list on purpose.
    /// </summary>
    public static List<DriverBackupInfo> ListBackups(IEnumerable<string>? externalFolders)
    {
        var list = ListBackups();
        foreach (var folder in (externalFolders ?? Array.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (list.Any(b => string.Equals(Path.GetFullPath(b.Folder).TrimEnd('\\'), Path.GetFullPath(folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) continue;
            DriverBackupInfo? info = null;
            try
            {
                if (Directory.Exists(folder)) info = ReadBackupAt(folder) ?? Loose(folder);
            }
            catch
            {
            }
            list.Add(info ?? new DriverBackupInfo
            {
                Folder = folder,
                RunId = Path.GetFileName(folder.TrimEnd('\\')),
                IsExternal = true,
                Reason = "Not available — the folder is not there (is the drive plugged in?)"
            });
        }
        return list.OrderByDescending(b => b.Created).ToList();
    }

    public static List<DriverBackupInfo> ListBackups()
    {
        var list = new List<DriverBackupInfo>();
        try
        {
            if (!Directory.Exists(Root)) return list;
            foreach (var dir in Directory.EnumerateDirectories(Root))
            {
                var info = ReadManifest(dir);
                if (info is null)
                {
                    info = new DriverBackupInfo
                    {
                        Folder = dir,
                        RunId = Path.GetFileName(dir),
                        Created = Directory.GetCreationTime(dir),
                        Reason = "No manifest: the backup did not finish",
                        SizeBytes = FolderSize(dir)
                    };
                }
                info.Folder = dir;
                list.Add(info);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(AppKey, "Driver backups could not be listed: " + ex.Message);
        }
        return list.OrderByDescending(b => b.Created).ToList();
    }

    public static DriverBackupInfo? ReadManifest(string folder)
    {
        try
        {
            var file = AppPaths.ManifestIn(folder);
            return File.Exists(file) ? JsonSerializer.Deserialize<DriverBackupInfo>(File.ReadAllText(file), ManifestJson) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Adds every package in a backup back to the driver store and installs it on matching devices. Needs administrator rights.</summary>
    public static async Task<ActionResult> RestoreAsync(DriverBackupInfo backup, IProgress<string>? progress, CancellationToken ct)
    {
        if (!Elevation.IsElevated()) return ActionResult.Failure("Restoring drivers needs administrator rights. Use “Restart as administrator”.");
        if (!Directory.Exists(backup.Folder)) return ActionResult.Failure("The backup folder is not there (is the drive plugged in?): " + backup.Folder);
        progress?.Report($"Adding {backup.PackageCount} package(s) back to the driver store…");
        var r = await PnputilAsync($"/add-driver \"{Path.Combine(backup.Folder, "*.inf")}\" /subdirs /install", ct).ConfigureAwait(false);
        ActionLog.Write(AppKey, "restore", backup.Folder, backup.SizeBytes, r.Result.Message);
        return r.Result;
    }

    /// <summary>Restores one package from a backup.</summary>
    public static async Task<ActionResult> RestoreEntryAsync(DriverBackupInfo backup, DriverBackupEntry entry, IProgress<string>? progress, CancellationToken ct)
    {
        if (!Elevation.IsElevated()) return ActionResult.Failure("Restoring a driver needs administrator rights. Use “Restart as administrator”.");
        var folder = Path.Combine(backup.Folder, entry.SubFolder);
        var inf = SafeFiles(folder, "*.inf").FirstOrDefault(f => string.Equals(Path.GetFileName(f), entry.OriginalName, StringComparison.OrdinalIgnoreCase))
                  ?? SafeFiles(folder, "*.inf").FirstOrDefault();
        if (inf is null) return ActionResult.Failure("The package's INF is not in the backup folder: " + folder);
        progress?.Report("Adding " + entry.OriginalName + " back to the driver store…");
        var r = await PnputilAsync($"/add-driver \"{inf}\" /install", ct).ConfigureAwait(false);
        ActionLog.Write(AppKey, "restore", inf, 0, r.Result.Message);
        return r.Result;
    }

    /// <summary>Sends a backup folder to the Recycle Bin (deletes it when the Recycle Bin refuses).</summary>
    public static ActionResult Delete(DriverBackupInfo backup)
    {
        var full = Path.GetFullPath(backup.Folder).TrimEnd('\\');
        var root = Path.GetFullPath(Root).TrimEnd('\\');
        if (!full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            return ActionResult.Failure("Only folders under " + root + " can be deleted here.");
        if (!Directory.Exists(full)) return ActionResult.Failure("The backup folder is already gone.");
        var (moved, error) = FileOps.RecycleMany(new[] { full });
        if (moved > 0 && !Directory.Exists(full))
        {
            ActionLog.Write(AppKey, "backup-delete", full, backup.SizeBytes, "recycled");
            return ActionResult.Success("The backup was moved to the Recycle Bin.");
        }
        try
        {
            Directory.Delete(full, true);
            ActionLog.Write(AppKey, "backup-delete", full, backup.SizeBytes, "deleted (Recycle Bin refused: " + (error ?? "unknown") + ")");
            return ActionResult.Success("The backup was deleted (the Recycle Bin refused it" + (error is null ? "" : ": " + error) + ").");
        }
        catch (Exception ex)
        {
            ActionLog.Write(AppKey, "backup-delete", full, backup.SizeBytes, "failed: " + ex.Message);
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>
    /// Removes superseded packages from the driver store with pnputil /delete-driver (never /force, so Windows refuses
    /// any package a device still uses). Only packages that are superseded and unused are passed on.
    /// </summary>
    public static async Task<ActionResult> RemoveSupersededAsync(IReadOnlyList<DriverStorePackage> packages, IProgress<string>? progress, CancellationToken ct)
    {
        if (!Elevation.IsElevated()) return ActionResult.Failure("Removing packages from the driver store needs administrator rights.");
        var targets = packages.Where(p => p.IsSuperseded && !p.InUse && OemInf().IsMatch(p.PublishedName)).ToList();
        if (targets.Count == 0) return ActionResult.Success("No superseded, unused package to remove.");
        int removed = 0;
        var failed = new List<string>();
        foreach (var p in targets)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report("Removing " + p.PublishedName + " (" + p.OriginalName + " " + p.Version + ")…");
            var r = await PnputilAsync("/delete-driver " + p.PublishedName, ct).ConfigureAwait(false);
            ActionLog.Write(AppKey, "store-remove", p.PublishedName + " " + p.OriginalName + " " + p.Version, 0, r.Result.Ok ? "removed" : r.Result.Message);
            if (r.Result.Ok) removed++;
            else failed.Add(p.PublishedName + ": " + r.Result.Message);
        }
        return new ActionResult(failed.Count == 0, $"{removed} superseded package(s) removed from the driver store" +
                                                   (failed.Count > 0 ? $"; {failed.Count} refused:\n" + string.Join("\n", failed.Take(5)) : "."));
    }

    // ================================================================== helpers
    /// <summary>Runs pnputil and maps its exit codes: 0 done, 3010 done with a restart, 259 added but no device took it.</summary>
    internal static async Task<(ActionResult Result, int ExitCode, bool Reboot)> PnputilAsync(string args, CancellationToken ct)
    {
        var (code, output) = await RunAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe"), args, TimeSpan.FromMinutes(15), ct)
            .ConfigureAwait(false);
        var tail = Fmt.Truncate(string.Join(" ", output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(4)), 400);
        return code switch
        {
            0 => (ActionResult.Success("Done. " + tail), code, false),
            3010 => (ActionResult.Success("Done; restart Windows to finish. " + tail), code, true),
            259 => (ActionResult.Success("Added to the driver store, but Windows kept the current driver as the better match for the device. " + tail), code, false),
            5 => (ActionResult.Failure("Access denied. Run Device Advisor as an administrator."), code, false),
            _ => (ActionResult.Failure($"pnputil exit code {code}. {tail}".Trim()), code, false)
        };
    }

    /// <summary>Runs a console process hidden, collecting its output, with a timeout and cancellation.</summary>
    internal static async Task<(int ExitCode, string Output)> RunAsync(string file, string args, TimeSpan timeout, CancellationToken ct, string? workingDirectory = null)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (workingDirectory is not null) psi.WorkingDirectory = workingDirectory;
        using var p = Process.Start(psi) ?? throw new InvalidOperationException(Path.GetFileName(file) + " could not be started.");
        var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            await p.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (-1, $"{Path.GetFileName(file)} did not finish within {timeout.TotalMinutes:0} minutes; it may still be running.");
        }
        return (p.ExitCode, ((await stdout.ConfigureAwait(false)) + "\n" + (await stderr.ConfigureAwait(false))).Trim());
    }

    internal static List<string> SafeFiles(string folder, string pattern)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.GetFiles(folder, pattern, SearchOption.AllDirectories).ToList() : new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    internal static long FolderSize(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f =>
            {
                try { return new FileInfo(f).Length; } catch { return 0L; }
            });
        }
        catch
        {
            return 0;
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
        catch
        {
        }
    }

    [GeneratedRegex(@"^oem\d+\.inf$", RegexOptions.IgnoreCase)]
    internal static partial Regex OemInf();

    [GeneratedRegex(@"(\d{1,2}/\d{1,2}/\d{4})\s+(\d+(?:\.\d+){1,3})")]
    private static partial Regex DriverVersionText();
}
