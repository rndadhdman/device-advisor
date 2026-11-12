using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// The Force Delete pipeline: an escalating ladder that stops the moment the file is gone and reports which rung
/// removed it. Plain delete → close the holding handles → (optionally) end the holding process → clear attributes
/// and take ownership / reset the DACL → schedule deletion for the next restart. Every rung is guarded by a hard
/// block list of system paths, and every removal is written to the <see cref="ActionLog"/>. Folders recurse
/// bottom-up with the same treatment per node.
/// </summary>
public static class ForceDeleteService
{
    public const string AppKey = "app-unlock";

    // ================================================================== options and results
    public sealed class UnlockOptions
    {
        /// <summary>End a locking process when closing its handle did not free the file. Off by default.</summary>
        public bool AllowTerminate { get; set; }

        /// <summary>Fall back to "delete at next restart" when nothing else worked.</summary>
        public bool AllowReboot { get; set; } = true;

        /// <summary>Allow queuing and acting on network / UNC paths. Off by default.</summary>
        public bool AllowUnc { get; set; }

        /// <summary>Prefer the Recycle Bin / a backup for an ordinary, unlocked file in the user's profile.</summary>
        public bool Recoverable { get; set; } = true;

        /// <summary>Take ownership / reset permissions only — never delete. The "owner changer" action.</summary>
        public bool TakeOwnershipOnly { get; set; }

        /// <summary>
        /// Choose the steps and build every command without deleting, killing, taking ownership or writing the
        /// reboot registry value. Used by the self-test to assert the ladder without touching anything.
        /// </summary>
        public bool DryRun { get; set; }
    }

    public sealed class UnlockResult
    {
        public ForceDeleteStatus Status { get; set; } = ForceDeleteStatus.Failed;
        public string Step { get; set; } = "";
        public string Message { get; set; } = "";
        public List<FileLock> Locks { get; set; } = new();
        public long BytesRemoved { get; set; }
        public bool ModuleInUse { get; set; }
        public bool Ok => Status is ForceDeleteStatus.Deleted or ForceDeleteStatus.UnlockedAndDeleted
            or ForceDeleteStatus.OwnerChanged or ForceDeleteStatus.ScheduledForRestart;
    }

    // ================================================================== the hard block list
    private static string WindowsDir => Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
    private static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\');
    private static string ProgramFilesX86 => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\');

    private static readonly string[] AnyDriveBlocked = { "$Recycle.Bin", "$RECYCLE.BIN", "RECYCLER", "System Volume Information" };

    /// <summary>Folder names that are protected as the first segment under any drive root, whatever the running OS drive is.</summary>
    private static readonly string[] AnyDriveSystemHead = { "Windows", "Program Files", "Program Files (x86)", "WinSxS" };

    /// <summary>
    /// The reason a path is refused, or null when it may be acted on. Everything is normalised first — long name,
    /// no <c>\\?\</c> prefix, no trailing dots or spaces — so the 8.3, <c>..</c>, trailing-dot and prefix tricks
    /// cannot slip a system path past the guard. A junction or symbolic link is followed to its reparse target and
    /// the block list is checked against that too, so a link into a system folder cannot smuggle a delete through.
    /// </summary>
    public static string? Blocked(string rawPath, bool allowUnc = false)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return "There is no path here.";

        var isUnc = rawPath.TrimStart().StartsWith(@"\\", StringComparison.Ordinal) &&
                    !rawPath.TrimStart().StartsWith(@"\\?\", StringComparison.Ordinal) &&
                    !rawPath.TrimStart().StartsWith(@"\\.\", StringComparison.Ordinal);

        var full = Lockers.Normalize(rawPath);
        if (full.Length == 0) return "The path could not be resolved.";

        // UNC after normalisation (covers \\?\UNC\ too).
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || isUnc)
        {
            if (!allowUnc) return "Network and UNC paths are blocked. Turn on \u201cAllow network paths\u201d in Settings to act on them.";
        }
        else
        {
            // A drive root ("C:\", "C:").
            var root = Path.GetPathRoot(full)?.TrimEnd('\\') ?? "";
            if (full.Length <= 3 || full.Equals(root, StringComparison.OrdinalIgnoreCase))
                return "A drive root is never deleted.";
        }

        // Check the block list against the literal path AND, if the path is (or contains) a junction / symbolic
        // link, the reparse target it resolves to. A link named "logs" that points at C:\Windows\System32 must be
        // refused on the strength of what it really points at, not its innocent name.
        var candidates = new List<string> { full };
        var resolved = ResolveReparseTarget(rawPath);
        if (resolved.Length > 0 && !resolved.Equals(full, StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(resolved);
            if (resolved.StartsWith(@"\\", StringComparison.Ordinal) && !allowUnc)
                return "This is a link to a network / UNC path, which is blocked. Turn on \u201cAllow network paths\u201d in Settings to act on it.";
        }

        foreach (var candidate in candidates)
            if (SystemPathReason(candidate) is { } reason)
                return candidate.Equals(full, StringComparison.OrdinalIgnoreCase)
                    ? reason
                    : reason + " (reached through a junction or symbolic link)";

        // Device Advisor's own running image.
        var self = Lockers.Normalize(Environment.ProcessPath ?? "");
        if (self.Length > 0 && candidates.Any(c => c.Equals(self, StringComparison.OrdinalIgnoreCase)))
            return "This is Device Advisor's own program file, which is running now.";

        return null;
    }

    /// <summary>The reason one already-normalised path is a protected system path, or null.</summary>
    private static string? SystemPathReason(string full)
    {
        // The running OS's own Windows directory (System32, SysWOW64, WinSxS, servicing, OS binaries).
        var win = WindowsDir;
        if (win.Length > 0 && (full.Equals(win, StringComparison.OrdinalIgnoreCase) || full.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase)))
        {
            var sub = full.Substring(Math.Min(full.Length, win.Length)).TrimStart('\\');
            var head = sub.Split('\\').FirstOrDefault() ?? "";
            var which = head.Equals("System32", StringComparison.OrdinalIgnoreCase) || head.Equals("SysWOW64", StringComparison.OrdinalIgnoreCase) ? head
                : head.Equals("WinSxS", StringComparison.OrdinalIgnoreCase) ? "WinSxS"
                : "the Windows folder";
            return "Windows itself is protected. Device Advisor never deletes anything under " + which + ".";
        }

        // The running OS's Program Files.
        foreach (var pf in new[] { ProgramFiles, ProgramFilesX86 })
            if (pf.Length > 0 && (full.Equals(pf, StringComparison.OrdinalIgnoreCase) || full.StartsWith(pf + "\\", StringComparison.OrdinalIgnoreCase)))
                return "Program Files is protected. Uninstall the application instead of deleting its files.";

        // A Windows / Program Files / WinSxS folder on ANY drive — a second OS, a mounted VHD, a dual-boot volume.
        var root = Path.GetPathRoot(full)?.TrimEnd('\\') ?? "";
        if (root.Length > 0 && !full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var rest = full.Length > root.Length ? full.Substring(root.Length).TrimStart('\\') : "";
            var head = rest.Split('\\').FirstOrDefault() ?? "";
            if (AnyDriveSystemHead.Any(h => head.Equals(h, StringComparison.OrdinalIgnoreCase)))
                return "A " + head + " folder on any drive is protected (a second Windows, a mounted image or a dual-boot volume).";
        }

        // A Recycle Bin or System Volume Information on any drive — where undo itself lives.
        foreach (var folder in AnyDriveBlocked)
            if (full.Contains("\\" + folder + "\\", StringComparison.OrdinalIgnoreCase) || full.EndsWith("\\" + folder, StringComparison.OrdinalIgnoreCase))
                return "A drive's " + folder + " folder is protected.";

        return null;
    }

    /// <summary>
    /// Resolves a path to its final reparse target (following a junction or symbolic link) as a normalised path.
    /// Returns "" when the path does not exist or has no reparse point in it. Uses a read-only, share-all handle
    /// with FILE_FLAG_BACKUP_SEMANTICS so a directory can be opened, and follows links (no OPEN_REPARSE_POINT).
    /// </summary>
    private static string ResolveReparseTarget(string rawPath)
    {
        var path = rawPath.Trim().Trim('"');
        if (path.Length == 0) return "";
        IntPtr h;
        try
        {
            h = CreateFileW(path, 0, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
        }
        catch
        {
            return "";
        }
        if (h == InvalidHandle) return "";
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            var n = GetFinalPathNameByHandleW(h, sb, sb.Capacity, 0);
            if (n <= 0 || n >= sb.Capacity) return "";
            return Lockers.Normalize(sb.ToString());
        }
        catch
        {
            return "";
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private const uint FileShareAll = 0x00000007; // READ | WRITE | DELETE
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private static readonly IntPtr InvalidHandle = new(-1);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetFinalPathNameByHandleW(IntPtr hFile, System.Text.StringBuilder lpszFilePath, int cchFilePath, int dwFlags);

    // ================================================================== per-item delete mode
    /// <summary>
    /// How an item is removed by default: the Recycle Bin for an ordinary file inside the user's profile (so it is
    /// recoverable), and a permanent delete for out-of-profile / system-owned files, which the Recycle Bin cannot
    /// hold anyway. The choice is shown per item and can be overridden.
    /// </summary>
    public static DeleteMode EffectiveMode(string path) =>
        FileOps.IsInUserProfile(path) ? DeleteMode.RecycleBin : DeleteMode.Permanent;

    // ================================================================== analyze (no deletion)
    /// <summary>
    /// Works out what is holding an item and what state it is in, without deleting anything: the block reason, the
    /// lock list from <see cref="Lockers"/>, and whether it is a sharing violation, access-denied or ready to go.
    /// </summary>
    public static (ForceDeleteStatus status, List<FileLock> locks, string note) Analyze(string path, bool allowUnc, TimeSpan? budget = null)
    {
        if (Blocked(path, allowUnc) is { } why) return (ForceDeleteStatus.Blocked, new List<FileLock>(), why);
        if (!SafeFileExists(path) && !SafeDirExists(path)) return (ForceDeleteStatus.DoesNotExist, new List<FileLock>(), "The path is not there.");

        var locks = Lockers.Find(new[] { path }, budget);
        if (locks.Count > 0)
        {
            var by = string.Join(", ", locks.Select(l => l.Describe()).Distinct());
            return (ForceDeleteStatus.LockedBy, locks, "Held by: " + by);
        }

        if (SafeFileExists(path) && ProbeFailure(path) == FailKind.Denied)
            return (ForceDeleteStatus.AccessDenied, locks, "Access denied — the attributes or permissions must be changed first.");

        return (ForceDeleteStatus.Analyzed, locks, "Ready — nothing is holding it and it can be deleted.");
    }

    // ================================================================== the ladder
    public static UnlockResult Delete(string path, UnlockOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        var blocked = Blocked(path, options.AllowUnc);
        if (blocked is not null)
            return new UnlockResult { Status = ForceDeleteStatus.Blocked, Step = "block", Message = blocked };

        var isDir = SafeDirExists(path);
        var isFile = SafeFileExists(path);
        if (!isDir && !isFile)
            return new UnlockResult { Status = ForceDeleteStatus.DoesNotExist, Step = "check", Message = "The path is not there." };

        if (options.TakeOwnershipOnly)
            return TakeOwnership(path, options, progress, ct);

        return isDir ? DeleteTree(path, options, progress, ct) : DeleteFileEscalating(path, options, progress, ct);
    }

    /// <summary>The escalation ladder for one file.</summary>
    private static UnlockResult DeleteFileEscalating(string path, UnlockOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        var r = new UnlockResult();
        long size = SafeSize(path);

        // ---- Step 1: plain delete (fast path) ---------------------------------
        // An ordinary, unlocked file in the profile goes to the Recycle Bin so it can be put back.
        if (!options.DryRun && options.Recoverable && EffectiveMode(path) == DeleteMode.RecycleBin && !IsLocked(path))
        {
            var run = FileOps.BeginRun(AppKey, DeleteMode.RecycleBin, "force delete");
            run.DeleteFile(path);
            run.Complete();
            if (!SafeFileExists(path))
                return Done(r, ForceDeleteStatus.Deleted, "recycle", "Sent to the Recycle Bin (recoverable from Explorer).", size);
        }

        progress?.Report("Trying a plain delete\u2026");
        var kind = options.DryRun ? ProbeFailure(path) : DirectDelete(path);
        if (kind == FailKind.Gone) return Done(r, ForceDeleteStatus.Deleted, "delete", "Deleted.", size);

        // ---- Step 2: close the holding handles --------------------------------
        r.Locks = Lockers.Find(new[] { path });
        var closeable = r.Locks.Where(l => l is { CanCloseHandle: true, IsProtected: false }).ToList();
        if (kind == FailKind.Sharing || closeable.Count > 0)
        {
            progress?.Report("Closing the handle(s) holding it\u2026");
            var closed = 0;
            foreach (var l in closeable)
            {
                if (options.DryRun) { closed++; continue; }
                if (Lockers.CloseHandle(l).Ok) closed++;
            }
            if (!options.DryRun && closed > 0)
            {
                if (DirectDelete(path) == FailKind.Gone)
                    return Done(r, ForceDeleteStatus.UnlockedAndDeleted, "close-handle", $"Closed {closed} handle(s) and deleted it.", size);
            }

            // A DLL/EXE mapped as an image section is not held by a closeable handle; say so honestly.
            if (IsModuleFile(path) && closeable.Count == 0 && r.Locks.Count > 0)
            {
                r.ModuleInUse = true;
                progress?.Report("The file is a loaded module\u2026");
            }

            // ---- Step 3: end the holding process ------------------------------
            var killable = r.Locks.Where(l => !l.IsProtected).Select(l => l.Pid).Distinct().ToList();
            if (options.AllowTerminate && killable.Count > 0)
            {
                progress?.Report("Ending the locking process\u2026");
                var ended = 0;
                foreach (var pid in killable)
                {
                    if (options.DryRun) { ended++; continue; }
                    if (TerminateProcess(pid)) ended++;
                }
                if (!options.DryRun && ended > 0)
                {
                    Thread.Sleep(300);
                    if (DirectDelete(path) == FailKind.Gone)
                        return Done(r, ForceDeleteStatus.UnlockedAndDeleted, "terminate", $"Ended {ended} process(es) and deleted it.", size);
                }
                else if (options.DryRun)
                {
                    r.Step = "terminate";
                }
            }
        }

        // ---- Step 4: attributes + ownership / DACL ----------------------------
        if (kind == FailKind.Denied || (!options.DryRun && SafeFileExists(path)))
        {
            progress?.Report("Clearing attributes\u2026");
            ClearAttributes(path);
            if (!options.DryRun && DirectDelete(path) == FailKind.Gone)
                return Done(r, ForceDeleteStatus.Deleted, "attributes", "Cleared read-only / system / hidden and deleted it.", size);

            progress?.Report("Taking ownership and resetting permissions\u2026");
            var owned = ApplyOwnership(path, options.DryRun, out var ownDetail);
            r.Step = "ownership";
            if (!options.DryRun && owned && DirectDelete(path) == FailKind.Gone)
                return Done(r, ForceDeleteStatus.Deleted, "ownership", "Took ownership, reset the permissions and deleted it. " + ownDetail, size);
            if (options.DryRun) r.Message = ownDetail;
        }

        // ---- Step 5: schedule for the next restart ----------------------------
        if (options.AllowReboot)
        {
            progress?.Report("Scheduling deletion for the next restart\u2026");
            var (scheduled, detail) = ScheduleDeleteOnReboot(path, options.DryRun);
            if (scheduled)
                return Done(r, ForceDeleteStatus.ScheduledForRestart, "reboot",
                    "Could not be removed now; it will be deleted at the next restart. " + detail, 0);
            r.Message = detail;
        }

        if (r.Status != ForceDeleteStatus.Failed) return r;
        r.Status = options.DryRun ? ForceDeleteStatus.LockedBy : ForceDeleteStatus.Failed;
        if (r.Message.Length == 0)
            r.Message = r.ModuleInUse
                ? "The file is a module loaded by a running program; stop that program first."
                : "The file could not be removed. " + (r.Locks.Count > 0 ? "Held by: " + string.Join(", ", r.Locks.Select(l => l.Describe()).Distinct()) : "");
        ActionLog.Write(AppKey, options.DryRun ? "dry-run" : "force-delete", path, size, "failed: " + r.Message);
        return r;
    }

    /// <summary>Bottom-up folder recursion, applying the same ladder to each file, then removing the directories.</summary>
    private static UnlockResult DeleteTree(string root, UnlockOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        var r = new UnlockResult();
        long total = 0;
        int files = 0, failed = 0, scheduled = 0;
        var problems = new List<string>();
        var allLocks = new List<FileLock>();

        foreach (var file in EnumerateFilesBottomUp(root))
        {
            ct.ThrowIfCancellationRequested();
            if (Blocked(file, options.AllowUnc) is not null) continue; // never step into a protected sub-path
            var one = DeleteFileEscalating(file, options, progress, ct);
            allLocks.AddRange(one.Locks);
            switch (one.Status)
            {
                case ForceDeleteStatus.Deleted or ForceDeleteStatus.UnlockedAndDeleted:
                    files++; total += one.BytesRemoved; break;
                case ForceDeleteStatus.ScheduledForRestart:
                    scheduled++; break;
                default:
                    failed++; if (problems.Count < 6) problems.Add(Path.GetFileName(file) + ": " + one.Message); break;
            }
        }

        // Remove the (now-empty) directories, deepest first.
        if (!options.DryRun)
        {
            foreach (var dir in EnumerateDirsBottomUp(root))
            {
                // A reparse point is removed as a link (recursive: false never follows it); an ordinary now-empty
                // directory is removed too. Either way nothing inside a junction's target is touched.
                try { if (Directory.Exists(dir)) Directory.Delete(dir, false); }
                catch { }
            }
            try { if (Directory.Exists(root)) Directory.Delete(root, FileOps.IsReparsePoint(root) ? false : true); } catch { }
        }

        r.Locks = allLocks.GroupBy(l => l.Pid + "|" + l.Path).Select(g => g.First()).ToList();
        r.BytesRemoved = total;
        var gone = !options.DryRun && !Directory.Exists(root);
        if (options.DryRun)
        {
            r.Status = ForceDeleteStatus.Analyzed;
            r.Message = $"Would process {files + failed + scheduled} file(s) in the folder.";
        }
        else if (failed == 0 && gone)
        {
            r.Status = scheduled > 0 ? ForceDeleteStatus.ScheduledForRestart : ForceDeleteStatus.Deleted;
            r.Message = $"Removed {files} file(s), {Fmt.Bytes(total)}" + (scheduled > 0 ? $"; {scheduled} scheduled for the next restart." : ".");
            ActionLog.Write(AppKey, "force-delete-folder", root, total, r.Message);
        }
        else
        {
            r.Status = ForceDeleteStatus.Failed;
            r.Message = $"Removed {files} file(s); {failed} could not be removed" + (scheduled > 0 ? $", {scheduled} scheduled for restart" : "") + "."
                + (problems.Count > 0 ? "\n" + string.Join("\n", problems) : "");
            ActionLog.Write(AppKey, "force-delete-folder", root, total, "partial: " + failed + " failed");
        }
        return r;
    }

    // ================================================================== take ownership only (owner changer)
    public static UnlockResult TakeOwnership(string path, UnlockOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        var r = new UnlockResult();
        if (Blocked(path, options.AllowUnc) is { } why)
            return new UnlockResult { Status = ForceDeleteStatus.Blocked, Step = "block", Message = why };
        if (!SafeFileExists(path) && !SafeDirExists(path))
            return new UnlockResult { Status = ForceDeleteStatus.DoesNotExist, Message = "The path is not there." };

        progress?.Report("Clearing attributes and taking ownership\u2026");
        ClearAttributes(path);
        var ok = ApplyOwnership(path, options.DryRun, out var detail);
        r.Step = "ownership";
        r.Message = detail;
        if (options.DryRun)
        {
            r.Status = ForceDeleteStatus.Analyzed;
            return r;
        }
        if (ok)
        {
            r.Status = ForceDeleteStatus.OwnerChanged;
            ActionLog.Write(AppKey, "take-ownership", path, 0, "ok: " + detail);
        }
        else
        {
            r.Status = ForceDeleteStatus.Failed;
            ActionLog.Write(AppKey, "take-ownership", path, 0, "failed: " + detail);
        }
        return r;
    }

    // ================================================================== native delete helpers
    private enum FailKind { Gone, Sharing, Denied, Other }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteFileW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetFileAttributesW(string lpFileName, uint dwFileAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileExW(string lpExistingFileName, string? lpNewFileName, uint dwFlags);

    private const uint FileAttributeNormal = 0x80;
    private const uint MoveFileDelayUntilReboot = 0x4;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorAccessDenied = 5;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    private static FailKind DirectDelete(string path)
    {
        if (DeleteFileW(path)) return FailKind.Gone;
        var err = Marshal.GetLastWin32Error();
        if (!SafeFileExists(path)) return FailKind.Gone;
        return err switch
        {
            ErrorSharingViolation or ErrorLockViolation => FailKind.Sharing,
            ErrorAccessDenied => FailKind.Denied,
            ErrorFileNotFound or ErrorPathNotFound => FailKind.Gone,
            _ => FailKind.Other
        };
    }

    /// <summary>Works out why a file cannot be deleted without deleting it (for the dry run and Analyze).</summary>
    private static FailKind ProbeFailure(string path)
    {
        if (!SafeFileExists(path)) return FailKind.Gone;
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return FailKind.Sharing;
        }
        catch (UnauthorizedAccessException)
        {
            return FailKind.Denied;
        }
        catch
        {
            return FailKind.Other;
        }
        // Opened exclusively, so nothing holds it; a plain delete would work.
        return IsReadOnlyOrSystem(path) ? FailKind.Denied : FailKind.Gone;
    }

    private static void ClearAttributes(string path)
    {
        try { SetFileAttributesW(path, FileAttributeNormal); } catch { }
    }

    private static bool IsReadOnlyOrSystem(string path)
    {
        try
        {
            var a = (FileAttributes)GetFileAttributesW(path);
            return a.HasFlag(FileAttributes.ReadOnly) || a.HasFlag(FileAttributes.System) || a.HasFlag(FileAttributes.Hidden);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsModuleFile(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".dll" or ".exe" or ".sys" or ".ocx" or ".cpl" or ".drv" or ".node";
    }

    // ================================================================== terminate a process (guarded)
    private const uint ProcessTerminate = 0x0001;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr handle, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static bool TerminateProcess(int pid)
    {
        // The final guard: never a protected or critical process, whatever the caller passed.
        if (pid <= 4 || pid == Environment.ProcessId) return false;
        string name;
        try { using var p = Process.GetProcessById(pid); name = p.ProcessName; } catch { return false; }
        if (Lockers.IsCriticalProcess(pid, name)) return false;
        var h = OpenProcess(ProcessTerminate, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            return TerminateProcess(h, 1);
        }
        finally
        {
            CloseHandle(h);
        }
    }

    // ================================================================== ownership / DACL (take ownership)
    private const int SeFileObject = 1;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint UnprotectedDaclSecurityInformation = 0x20000000;
    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const uint FileAllAccess = 0x001F01FF;
    private const int GrantAccess = 1;
    private const uint NoInheritance = 0;
    private const int TrusteeIsSid = 0;
    private const int TrusteeIsGroup = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID_AND_ATTRIBUTES { public LUID Luid; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID_AND_ATTRIBUTES Privilege; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRUSTEE
    {
        public IntPtr pMultipleTrustee;
        public int MultipleTrusteeOperation;
        public int TrusteeForm;
        public int TrusteeType;
        public IntPtr ptstrName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EXPLICIT_ACCESS
    {
        public uint grfAccessPermissions;
        public int grfAccessMode;
        public uint grfInheritance;
        public TRUSTEE Trustee;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint SetEntriesInAcl(uint countExplicitEntries, EXPLICIT_ACCESS[] listOfExplicitEntries, IntPtr oldAcl, out IntPtr newAcl);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint SetNamedSecurityInfo(string objectName, int objectType, uint securityInfo,
        byte[]? owner, byte[]? group, IntPtr dacl, IntPtr sacl);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    /// <summary>
    /// Enables or disables one privilege on this process's token. Returns false when enabling and the token does not
    /// hold the privilege (a standard user). Privileges enabled to take ownership are dropped again straight after.
    /// </summary>
    private static bool SetPrivilege(string name, bool enable)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token)) return false;
        try
        {
            if (!LookupPrivilegeValue(null, name, out var luid)) return false;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Privilege = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = enable ? SePrivilegeEnabled : 0 } };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero)) return false;
            return Marshal.GetLastWin32Error() == 0; // ERROR_NOT_ALL_ASSIGNED (1300) => not held
        }
        finally
        {
            CloseHandle(token);
        }
    }

    /// <summary>
    /// The owner changer, built exactly as the plan calls for: clear the file attributes, enable
    /// <c>SeTakeOwnershipPrivilege</c> and <c>SeRestorePrivilege</c>, make the local Administrators group the owner
    /// with <c>SetNamedSecurityInfo(OWNER_SECURITY_INFORMATION)</c>, then grant Administrators full control by
    /// building a DACL with <c>SetEntriesInAcl</c> and applying it with
    /// <c>DACL_SECURITY_INFORMATION | UNPROTECTED_DACL_SECURITY_INFORMATION</c>. In a dry run the SID is resolved and
    /// the plan is described, but nothing is written.
    /// </summary>
    private static bool ApplyOwnership(string path, bool dryRun, out string detail)
    {
        detail = "";
        SecurityIdentifier admins;
        SecurityIdentifier? me = null;
        try
        {
            admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            using var id = WindowsIdentity.GetCurrent();
            me = id.User;
        }
        catch (Exception ex)
        {
            detail = "The Administrators SID could not be resolved: " + ex.Message;
            return false;
        }

        var adminBytes = new byte[admins.BinaryLength];
        admins.GetBinaryForm(adminBytes, 0);

        var elevated = Elevation.IsElevated();
        var privTake = SetPrivilege("SeTakeOwnershipPrivilege", true);
        var privRestore = SetPrivilege("SeRestorePrivilege", true);
        try
        {
            if (dryRun)
            {
                detail = $"Would clear attributes, enable SeTakeOwnershipPrivilege ({(privTake ? "held" : "not held")}) and SeRestorePrivilege ({(privRestore ? "held" : "not held")}), " +
                         $"set owner to {AccountName(admins)}, and grant it full control (SetEntriesInAcl + SetNamedSecurityInfo DACL|UNPROTECTED).";
                return elevated && privTake;
            }

            var problems = new List<string>();

            // 1) owner -> Administrators (needs the privilege; falls back to the current user when not held).
            var ownerName = AccountName(admins);
            var ownerRc = SetNamedSecurityInfo(path, SeFileObject, OwnerSecurityInformation, adminBytes, null, IntPtr.Zero, IntPtr.Zero);
            if (ownerRc != 0 && me is not null)
            {
                var meBytes = new byte[me.BinaryLength];
                me.GetBinaryForm(meBytes, 0);
                var rc2 = SetNamedSecurityInfo(path, SeFileObject, OwnerSecurityInformation, meBytes, null, IntPtr.Zero, IntPtr.Zero);
                if (rc2 == 0) { ownerName = AccountName(me); ownerRc = 0; }
                else problems.Add($"owner not changed (0x{ownerRc:X8}); administrator rights are needed to make {AccountName(admins)} the owner");
            }

            // 2) DACL -> Administrators full control, inheritance re-enabled.
            var pins = new List<GCHandle>();
            try
            {
                var adminPin = GCHandle.Alloc(adminBytes, GCHandleType.Pinned);
                pins.Add(adminPin);
                var entries = new[]
                {
                    new EXPLICIT_ACCESS
                    {
                        grfAccessPermissions = FileAllAccess,
                        grfAccessMode = GrantAccess,
                        grfInheritance = NoInheritance,
                        Trustee = new TRUSTEE { TrusteeForm = TrusteeIsSid, TrusteeType = TrusteeIsGroup, ptstrName = adminPin.AddrOfPinnedObject() }
                    }
                };
                var setRc = SetEntriesInAcl((uint)entries.Length, entries, IntPtr.Zero, out var newAcl);
                if (setRc == 0 && newAcl != IntPtr.Zero)
                {
                    try
                    {
                        var daclRc = SetNamedSecurityInfo(path, SeFileObject, DaclSecurityInformation | UnprotectedDaclSecurityInformation, null, null, newAcl, IntPtr.Zero);
                        if (daclRc != 0) problems.Add($"permissions not reset (0x{daclRc:X8})");
                    }
                    finally
                    {
                        LocalFree(newAcl);
                    }
                }
                else
                {
                    problems.Add($"the new permission list could not be built (0x{setRc:X8})");
                }
            }
            finally
            {
                foreach (var h in pins) if (h.IsAllocated) h.Free();
            }

            if (problems.Count == 0)
            {
                detail = $"Owner set to {ownerName}; Administrators granted full control.";
                return true;
            }
            detail = string.Join("; ", problems);
            return false;
        }
        finally
        {
            // Drop the privileges again as soon as we are done, so they are not left enabled for the process life.
            if (privTake) SetPrivilege("SeTakeOwnershipPrivilege", false);
            if (privRestore) SetPrivilege("SeRestorePrivilege", false);
        }
    }

    private static string AccountName(SecurityIdentifier sid)
    {
        try { return sid.Translate(typeof(NTAccount)).Value; } catch { return sid.Value; }
    }

    // ================================================================== schedule delete on reboot
    private const string SessionManagerKey = @"SYSTEM\CurrentControlSet\Control\Session Manager";
    private const string PendingValue = "PendingFileRenameOperations";

    /// <summary>
    /// Schedules a file for deletion at the next restart with <c>MoveFileEx(MOVEFILE_DELAY_UNTIL_REBOOT)</c>, which
    /// appends the entry to <c>PendingFileRenameOperations</c>. Requires administrator rights, so when the process is
    /// not elevated nothing is called and nothing is written — the returned detail says so. In a dry run the value
    /// that would be appended is described and, again, nothing is written.
    /// </summary>
    public static (bool scheduled, string detail) ScheduleDeleteOnReboot(string path, bool dryRun)
    {
        var value = @"\??\" + Lockers.Normalize(path);
        if (dryRun)
            return (false, $"Would append \"{value}\" (source) + \"\" (target) to HKLM\\{SessionManagerKey}\\{PendingValue} via MoveFileEx.");
        if (!Elevation.IsElevated())
            return (false, "Scheduling a delete for the next restart needs administrator rights; nothing was written.");
        try
        {
            if (MoveFileExW(path, null, MoveFileDelayUntilReboot))
            {
                ActionLog.Write(AppKey, "delete-on-reboot", path, 0, "queued in PendingFileRenameOperations");
                return (true, "Queued in PendingFileRenameOperations. It will be gone after the next restart.");
            }
            return (false, "MoveFileEx refused the request (error " + Marshal.GetLastWin32Error() + ").");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>The files currently queued for deletion at the next restart, read from the registry (no elevation needed).</summary>
    public static List<string> PendingDeletes()
    {
        var list = new List<string>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(SessionManagerKey);
            if (key?.GetValue(PendingValue) is string[] entries)
            {
                // The value is pairs of [source, target]; a delete has an empty target.
                for (var i = 0; i + 1 < entries.Length; i += 2)
                {
                    var source = entries[i];
                    var target = entries[i + 1];
                    if (target.Length == 0 && source.Length > 0)
                    {
                        var p = source.StartsWith(@"\??\", StringComparison.Ordinal) ? source.Substring(4) : source;
                        list.Add(p);
                    }
                }
            }
        }
        catch
        {
        }
        return list;
    }

    /// <summary>Removes one path from <c>PendingFileRenameOperations</c> (cancels a scheduled delete). Needs administrator rights.</summary>
    public static ActionResult CancelPending(string path)
    {
        if (!Elevation.IsElevated())
            return ActionResult.Failure("Cancelling a scheduled delete needs administrator rights.");
        var norm = Lockers.Normalize(path);
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(SessionManagerKey, true);
            if (key?.GetValue(PendingValue) is not string[] entries) return ActionResult.Failure("There is nothing scheduled.");
            var kept = new List<string>();
            var removed = 0;
            for (var i = 0; i + 1 < entries.Length; i += 2)
            {
                var source = entries[i];
                var target = entries[i + 1];
                var p = source.StartsWith(@"\??\", StringComparison.Ordinal) ? source.Substring(4) : source;
                if (target.Length == 0 && string.Equals(Lockers.Normalize(p), norm, StringComparison.OrdinalIgnoreCase))
                {
                    removed++;
                    continue;
                }
                kept.Add(source);
                kept.Add(target);
            }
            if (removed == 0) return ActionResult.Failure(Path.GetFileName(path) + " is not in the pending list.");
            if (kept.Count == 0) key.DeleteValue(PendingValue, false);
            else key.SetValue(PendingValue, kept.ToArray(), RegistryValueKind.MultiString);
            ActionLog.Write(AppKey, "cancel-reboot-delete", path, 0, "removed from PendingFileRenameOperations");
            return ActionResult.Success("Removed " + Path.GetFileName(path) + " from the next-restart delete list.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    // ================================================================== small helpers
    public static bool IsLocked(string path)
    {
        if (!SafeFileExists(path)) return false;
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool SafeFileExists(string p) { try { return File.Exists(p); } catch { return false; } }
    private static bool SafeDirExists(string p) { try { return Directory.Exists(p); } catch { return false; } }
    private static long SafeSize(string p) { try { return new FileInfo(p).Length; } catch { return 0; } }

    private static UnlockResult Done(UnlockResult r, ForceDeleteStatus status, string step, string message, long bytes)
    {
        r.Status = status;
        r.Step = step;
        r.Message = message;
        r.BytesRemoved = bytes;
        ActionLog.Write(AppKey, "force-delete:" + step, r.Locks.FirstOrDefault()?.Path ?? "", bytes, status + " — " + message);
        return r;
    }

    private static IEnumerable<string> EnumerateFilesBottomUp(string root)
    {
        // Deepest files first, so a directory is empty by the time we try to remove it.
        var dirs = EnumerateDirsBottomUp(root).ToList();
        dirs.Add(root);
        foreach (var dir in dirs)
        {
            // Never read the files inside a junction or symbolic link — that would delete the link target's
            // contents through the link. The link node itself is removed later as a link, not recursed into.
            if (FileOps.IsReparsePoint(dir)) continue;
            string[] files;
            try { files = Directory.GetFiles(dir); } catch { continue; }
            foreach (var f in files) yield return f;
        }
    }

    private static IEnumerable<string> EnumerateDirsBottomUp(string root)
    {
        var all = new List<string>();
        void Walk(string dir)
        {
            // A reparse point is added (so the link itself can be removed) but never descended into.
            if (FileOps.IsReparsePoint(dir)) return;
            string[] subs;
            try { subs = Directory.GetDirectories(dir); } catch { return; }
            foreach (var s in subs) { Walk(s); all.Add(s); }
        }
        try { Walk(root); } catch { }
        return all; // children already precede their parents
    }

    // ================================================================== CLI: --force-delete
    /// <summary>
    /// Runs the same pipeline headlessly. Writes one action-log line per item and returns a meaningful exit code:
    /// 0 = every item was removed or scheduled, 2 = a path was blocked, 3 = a delete failed, 4 = a dry run (no
    /// <c>--yes</c>), 5 = a path did not exist. The worst code across the items is returned. A blocked path is never
    /// deleted, even with <c>--yes</c>.
    /// </summary>
    public static int RunHeadless(IReadOnlyList<string> paths, bool takeOwnership, bool yes, bool allowUnc = false)
    {
        var worst = 0;
        void Worse(int code) { if (code > worst) worst = code; }

        foreach (var path in paths)
        {
            var options = new UnlockOptions { TakeOwnershipOnly = takeOwnership, AllowUnc = allowUnc, DryRun = !yes };
            var blocked = Blocked(path, allowUnc);
            if (blocked is not null)
            {
                ActionLog.Write(AppKey, "cli", path, 0, "blocked: " + blocked);
                Console.Error.WriteLine("BLOCKED  " + path + " — " + blocked);
                Worse(2);
                continue;
            }
            var r = Delete(path, options, null, CancellationToken.None);
            var tag = yes ? r.Status.ToString() : "would " + (takeOwnership ? "take ownership of" : "delete");
            ActionLog.Write(AppKey, "cli", path, r.BytesRemoved, tag + ": " + r.Message);
            Console.Out.WriteLine($"{r.Status,-20} {path} — {r.Message}");
            if (!yes) Worse(4);
            else Worse(r.Status switch
            {
                ForceDeleteStatus.DoesNotExist => 5,
                ForceDeleteStatus.Blocked => 2,
                _ when r.Ok => 0,
                _ => 3
            });
        }
        return worst;
    }
}
