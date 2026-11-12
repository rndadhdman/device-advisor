using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>
/// Reads and restores the Recycle Bin from the on-disk metadata rather than through the shell, so every item can be
/// listed per volume with its original path, size and deletion time, and restored back to where it came from.
///
/// Each deleted item is a pair of files in &lt;drive&gt;\$Recycle.Bin\&lt;user SID&gt;: $I&lt;id&gt;&lt;ext&gt; holds the metadata and
/// $R&lt;id&gt;&lt;ext&gt; holds the content (a folder when a folder was deleted). The $I layout is documented by the format
/// itself: an int64 version (1 on Vista..Windows 8, 2 on Windows 10/11), an int64 original size, an int64 deletion
/// FILETIME, then the original path — 260 fixed UTF-16 characters in version 1, a length-prefixed string in version 2.
/// </summary>
public static class RecycleBinService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref SHQUERYRBINFO info);

    /// <summary>Total size and item count as the shell reports it. <paramref name="driveRoot"/> null = every drive.</summary>
    public sealed record BinSummary(long Bytes, long Items, bool Ok);

    public static BinSummary Summary(string? driveRoot = null)
    {
        try
        {
            var rb = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            var rc = SHQueryRecycleBin(driveRoot, ref rb);
            return new BinSummary(rb.i64Size, rb.i64NumItems, rc == 0);
        }
        catch
        {
            return new BinSummary(0, 0, false);
        }
    }

    private static string CurrentSid
    {
        get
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
    }

    /// <summary>Drives that can hold a Recycle Bin (fixed and removable local volumes that are ready).</summary>
    public static List<string> Volumes()
    {
        var list = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    if (d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                    list.Add(d.Name.TrimEnd('\\'));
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
    /// Lists everything in the Recycle Bin, or only the given volume ("C:"). Folders belonging to other accounts are
    /// unreadable without administrator rights; those are reported through <paramref name="denied"/> rather than thrown.
    /// </summary>
    public static List<RecycleBinItem> Items(string? volume, out List<string> denied)
    {
        denied = new List<string>();
        var result = new List<RecycleBinItem>();
        var mySid = CurrentSid;
        var drives = volume is { Length: > 0 } ? new List<string> { volume.TrimEnd('\\') } : Volumes();

        foreach (var drive in drives)
        {
            var bin = Path.Combine(drive + "\\", "$Recycle.Bin");
            if (!Directory.Exists(bin)) continue;
            List<string> userFolders;
            try
            {
                userFolders = Directory.EnumerateDirectories(bin).ToList();
            }
            catch (Exception ex)
            {
                denied.Add(bin + ": " + ex.Message);
                continue;
            }

            foreach (var folder in userFolders)
            {
                var sid = Path.GetFileName(folder);
                if (!sid.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) continue;
                var mine = string.Equals(sid, mySid, StringComparison.OrdinalIgnoreCase);
                string[] infoFiles;
                try
                {
                    infoFiles = Directory.GetFiles(folder, "$I*");
                }
                catch (Exception ex)
                {
                    denied.Add(AccountFor(sid) + " on " + drive + ": " + (ex is UnauthorizedAccessException ? "access denied (administrator rights required)" : ex.Message));
                    continue;
                }

                foreach (var info in infoFiles)
                {
                    var item = Parse(info, drive, sid, mine);
                    if (item is not null) result.Add(item);
                }
            }
        }
        return result.OrderByDescending(i => i.Deleted ?? DateTime.MinValue).ToList();
    }

    private static readonly Dictionary<string, string> AccountCache = new(StringComparer.OrdinalIgnoreCase);

    internal static string AccountFor(string sid)
    {
        if (sid.Length == 0) return "";
        lock (AccountCache)
        {
            if (AccountCache.TryGetValue(sid, out var cached)) return cached;
        }
        var name = sid;
        try
        {
            name = new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
        }
        catch
        {
        }
        lock (AccountCache)
        {
            AccountCache[sid] = name;
        }
        return name;
    }

    /// <summary>Reads one $I file. Returns null when the file is not a recognisable metadata record.</summary>
    internal static RecycleBinItem? Parse(string infoFile, string drive, string sid, bool isCurrentUser)
    {
        try
        {
            var bytes = File.ReadAllBytes(infoFile);
            if (bytes.Length < 24) return null;
            var version = BitConverter.ToInt64(bytes, 0);
            var size = BitConverter.ToInt64(bytes, 8);
            var ticks = BitConverter.ToInt64(bytes, 16);
            DateTime? deleted = null;
            try
            {
                if (ticks > 0) deleted = DateTime.FromFileTime(ticks);
            }
            catch
            {
            }

            string path;
            if (version == 2)
            {
                if (bytes.Length < 28) return null;
                var chars = BitConverter.ToInt32(bytes, 24);
                if (chars <= 0 || 28 + chars * 2 > bytes.Length) return null;
                path = Encoding.Unicode.GetString(bytes, 28, chars * 2).TrimEnd('\0');
            }
            else if (version == 1)
            {
                if (bytes.Length < 24 + 520) return null;
                path = Encoding.Unicode.GetString(bytes, 24, 520);
                var nul = path.IndexOf('\0');
                if (nul >= 0) path = path.Substring(0, nul);
            }
            else
            {
                return null;
            }
            if (path.Length == 0) return null;

            var name = Path.GetFileName(infoFile);
            var id = name.Length > 2 ? name.Substring(2) : name;
            var data = Path.Combine(Path.GetDirectoryName(infoFile)!, "$R" + id);
            var isFolder = Directory.Exists(data);
            var exists = isFolder || File.Exists(data);

            return new RecycleBinItem
            {
                Id = Path.GetFileNameWithoutExtension(id),
                Volume = drive,
                Name = Path.GetFileName(path),
                OriginalPath = path,
                OriginalFolder = Path.GetDirectoryName(path) ?? "",
                SizeBytes = size,
                Deleted = deleted,
                InfoFile = infoFile,
                DataFile = data,
                IsFolder = isFolder,
                Sid = sid,
                Account = AccountFor(sid),
                IsCurrentUser = isCurrentUser,
                DataMissing = !exists,
                TargetExists = File.Exists(path) || Directory.Exists(path)
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Why this item cannot be restored right now, or null when it can.</summary>
    public static string? RestoreBlockedReason(RecycleBinItem item, bool elevated)
    {
        if (item.DataMissing) return "The deleted content ($R" + item.Id + ") is no longer on disk; only the metadata record is left.";
        if (!item.IsCurrentUser && !elevated) return "This item was deleted by " + item.Account + ". Restoring another account's item requires administrator rights.";
        if (item.OriginalFolder.Length == 0) return "The metadata record does not name a folder to restore into.";
        return null;
    }

    /// <summary>Moves the $R content back to the original path and drops the $I record.</summary>
    public static ActionResult Restore(RecycleBinItem item, bool overwrite = false)
    {
        try
        {
            var blocked = RestoreBlockedReason(item, Elevation.IsElevated());
            if (blocked is not null) return ActionResult.Failure(blocked);

            var target = item.OriginalPath;
            var folder = Path.GetDirectoryName(target);
            if (folder is null) return ActionResult.Failure("The original path has no parent folder: " + target);

            // When something is already there, move it aside rather than deleting it: if the restore then fails the
            // user still has their file. It is only deleted once the deleted copy is safely in place.
            string? asideFrom = null, asideTo = null;
            if (File.Exists(target) || Directory.Exists(target))
            {
                if (!overwrite)
                    return ActionResult.Failure($"Something already exists at {target}. Rename or move it first, or use 'Restore, replacing what is there'.");
                if (Directory.Exists(target) && !item.IsFolder) return ActionResult.Failure($"A folder already occupies {target}; the deleted item is a file.");
                if (File.Exists(target) && item.IsFolder) return ActionResult.Failure($"A file already occupies {target}; the deleted item is a folder.");
                asideFrom = target;
                asideTo = target + ".DeviceAdvisor-replaced-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                try
                {
                    if (item.IsFolder) Directory.Move(asideFrom, asideTo);
                    else File.Move(asideFrom, asideTo);
                }
                catch (Exception ex)
                {
                    return ActionResult.Failure("The existing item at " + target + " could not be moved out of the way, so nothing was changed: " + ex.Message);
                }
            }

            if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);

            try
            {
                if (item.IsFolder) Directory.Move(item.DataFile, target);
                else File.Move(item.DataFile, target);
            }
            catch (Exception ex)
            {
                // Put the user's file back exactly where it was; the deleted copy stays in the Recycle Bin.
                if (asideTo is not null)
                {
                    try
                    {
                        if (item.IsFolder) Directory.Move(asideTo, asideFrom!);
                        else File.Move(asideTo, asideFrom!);
                        return ActionResult.Failure($"The deleted copy could not be restored to {target} ({ex.Message}). The item that was already there has been put back and the Recycle Bin is unchanged.");
                    }
                    catch (Exception restoreEx)
                    {
                        return ActionResult.Failure($"The deleted copy could not be restored to {target} ({ex.Message}), and the item that was already there could not be put back either ({restoreEx.Message}). It is at {asideTo}.");
                    }
                }
                return ActionResult.FromException(ex);
            }

            var replaced = "";
            if (asideTo is not null)
            {
                try
                {
                    if (item.IsFolder) Directory.Delete(asideTo, true);
                    else File.Delete(asideTo);
                    replaced = " The item that was there was replaced.";
                }
                catch
                {
                    replaced = " The item that was there was moved aside to " + asideTo + " and could not be deleted; remove it by hand.";
                }
            }
            try
            {
                File.Delete(item.InfoFile);
            }
            catch
            {
            }
            return ActionResult.Success($"Restored {(item.IsFolder ? "folder" : "file")} to {target}" + (item.SizeBytes > 0 ? " (" + Fmt.Bytes(item.SizeBytes) + ")" : "") + "." + replaced);
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>Restores every item given, reporting progress and stopping when cancelled. Never overwrites.</summary>
    public static Task<ActionResult> RestoreAllAsync(IReadOnlyList<RecycleBinItem> items, IProgress<string> progress, CancellationToken ct) => Task.Run(() =>
    {
        if (items.Count == 0) return ActionResult.Failure("There is nothing in the Recycle Bin to restore.");
        var elevated = Elevation.IsElevated();
        int done = 0, skipped = 0, failed = 0, n = 0;
        long bytes = 0;
        var reasons = new List<string>();
        foreach (var item in items)
        {
            if (ct.IsCancellationRequested)
                return ActionResult.Failure($"Cancelled after restoring {done} of {items.Count} item(s).");
            n++;
            progress.Report($"Restoring {n} of {items.Count}: {item.Name}");
            var blocked = RestoreBlockedReason(item, elevated);
            if (blocked is not null || item.TargetExists || File.Exists(item.OriginalPath) || Directory.Exists(item.OriginalPath))
            {
                skipped++;
                if (reasons.Count < 5) reasons.Add(item.Name + " — " + (blocked ?? "something already exists at " + item.OriginalPath));
                continue;
            }
            var r = Restore(item);
            if (r.Ok)
            {
                done++;
                bytes += Math.Max(0, item.SizeBytes);
            }
            else
            {
                failed++;
                if (reasons.Count < 5) reasons.Add(item.Name + " — " + r.Message);
            }
        }
        var msg = $"Restored {done} item(s)" + (bytes > 0 ? " (" + Fmt.Bytes(bytes) + ")" : "")
                  + (skipped > 0 ? $", skipped {skipped}" : "") + (failed > 0 ? $", failed {failed}" : "") + "."
                  + (reasons.Count > 0 ? "\n" + string.Join("\n", reasons.Select(r => "• " + r)) : "");
        return new ActionResult(done > 0 || (skipped == 0 && failed == 0), msg);
    }, CancellationToken.None);

    /// <summary>Opens the Recycle Bin folder in Explorer, filtered to one drive where possible.</summary>
    public static ActionResult OpenBin() => ManagementService.Open("shell:RecycleBinFolder");
}
