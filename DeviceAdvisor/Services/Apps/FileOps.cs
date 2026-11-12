using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// What a .reg export in a backup run stands for, which decides how the Restore Center puts it back. A caller passes it
/// to <c>DiskCleanerService.ExportRegistryKeyAsync</c> before it deletes anything.
/// </summary>
public enum RegistryExportKind
{
    /// <summary>
    /// The key stays; values or sub-keys inside it are deleted (the Disk Cleaner's rules, a single value). Always merged
    /// back on restore. Exports made before this distinction existed count as this kind.
    /// </summary>
    Contents,

    /// <summary>The key itself is deleted (the Uninstaller's leftovers). Without "replace", left alone if the key exists again.</summary>
    WholeKey,

    /// <summary>
    /// Only named values change (Registry Health removing one value, or setting a sound to (None)). Not a .reg export:
    /// <see cref="RegistryValueBackup"/> keeps each value's exact type and bytes, and what the fix left, in
    /// <c>registry\values\*.values.json</c>. A restore puts a value back only while it is still what the fix left;
    /// without "replace", one that changed since is left alone.
    /// </summary>
    Values
}

/// <summary>
/// The one route every app takes to delete something. Four modes:
/// <list type="bullet">
/// <item>Recycle Bin — the shell's own <c>IFileOperation</c> with FOFX_RECYCLEONDELETE, so Explorer can put it back.</item>
/// <item>Backup — copy to <c>%LocalAppData%\DeviceAdvisor\Backups\&lt;app&gt;\&lt;runId&gt;</c> with the relative path preserved
/// and a JSON manifest, then delete; the Restore Center puts the whole run back.</item>
/// <item>Permanent — delete outright.</item>
/// <item>Secure — overwrite the bytes once with zeros, then delete.</item>
/// </list>
/// Every file that goes through here is written to the action log.
/// </summary>
public static class FileOps
{
    // ------------------------------------------------------------------ shell delete (Recycle Bin)
    private const uint FOF_SILENT = 0x0004;
    private const uint FOF_NOCONFIRMATION = 0x0010;
    private const uint FOF_NOERRORUI = 0x0400;
    private const uint FOFX_EARLYFAILURE = 0x00100000;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;

    /// <summary>The flag set the plan calls for: recycle, no prompts, no UI, and fail early rather than half-way.</summary>
    public const uint RecycleFlags = FOFX_RECYCLEONDELETE | FOF_NOCONFIRMATION | FOF_SILENT | FOFX_EARLYFAILURE | FOF_NOERRORUI;

    [ComImport, Guid("3ad05575-8857-4850-9277-11b85bdb8e09")]
    private class FileOperationClass
    {
    }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IntPtr pfops, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        [PreserveSig] int SetProgressDialog(IntPtr popd);
        [PreserveSig] int SetProperties(IntPtr pproparray);
        [PreserveSig] int SetOwnerWindow(IntPtr hwndOwner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
        [PreserveSig] int ApplyPropertiesToItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        [PreserveSig] int RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
        [PreserveSig] int RenameItems([MarshalAs(UnmanagedType.IUnknown)] object pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, IntPtr pfopsItem);
        [PreserveSig] int MoveItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszCopyName, IntPtr pfopsItem);
        [PreserveSig] int CopyItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int DeleteItem(IShellItem psiItem, IntPtr pfopsItem);
        [PreserveSig] int DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        [PreserveSig] int NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, IntPtr pfopsItem);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName([MarshalAs(UnmanagedType.LPWStr)] string pszPath, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

    private static readonly Guid IidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    /// <summary>
    /// Sends paths to the Recycle Bin through the shell. Runs on a dedicated STA thread because
    /// <c>IFileOperation</c> is a shell object and misbehaves on a pooled MTA thread.
    /// </summary>
    public static (int moved, string? error) RecycleMany(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return (0, null);
        return RunSta(() =>
        {
            IFileOperation? op = null;
            try
            {
                op = (IFileOperation)new FileOperationClass();
                var hr = op.SetOperationFlags(RecycleFlags);
                if (hr < 0) return (0, "SetOperationFlags failed (0x" + hr.ToString("X8") + ")");
                var queued = 0;
                var iid = IidShellItem;
                foreach (var p in paths)
                {
                    try
                    {
                        SHCreateItemFromParsingName(p, IntPtr.Zero, ref iid, out var item);
                        if (op.DeleteItem(item, IntPtr.Zero) >= 0) queued++;
                        Marshal.ReleaseComObject(item);
                    }
                    catch
                    {
                        // A path that no longer exists is not an error; the caller counts what is left.
                    }
                }
                if (queued == 0) return (0, null);
                hr = op.PerformOperations();
                op.GetAnyOperationsAborted(out var aborted);
                if (hr < 0) return (0, "The shell refused the delete (0x" + hr.ToString("X8") + ")");
                if (aborted) return (queued, "The operation was stopped before everything was recycled.");
                return (queued, (string?)null);
            }
            catch (Exception ex)
            {
                return (0, ex.Message);
            }
            finally
            {
                if (op is not null) Marshal.ReleaseComObject(op);
            }
        });
    }

    /// <summary>Runs a delegate on a fresh single-threaded-apartment thread (shell COM).</summary>
    internal static T RunSta<T>(Func<T> work)
    {
        T result = default!;
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        t.IsBackground = true;
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error is not null) throw error;
        return result;
    }

    // ------------------------------------------------------------------ runs and manifests
    public sealed class ManifestEntry
    {
        [JsonPropertyName("original")] public string Original { get; set; } = "";
        [JsonPropertyName("relative")] public string Relative { get; set; } = "";
        [JsonPropertyName("size")] public long Size { get; set; }

        /// <summary>Last write time in UTC. Restoring compares it with what is on disk before overwriting anything.</summary>
        [JsonPropertyName("modifiedUtc")] public DateTime ModifiedUtc { get; set; }

        [JsonPropertyName("createdUtc")] public DateTime CreatedUtc { get; set; }
        [JsonPropertyName("accessedUtc")] public DateTime AccessedUtc { get; set; }

        /// <summary>The file's attributes, so a read-only or hidden file comes back the way it went in.</summary>
        [JsonPropertyName("attributes")] public int Attributes { get; set; }
    }

    public sealed class Manifest
    {
        [JsonPropertyName("app")] public string App { get; set; } = "";
        [JsonPropertyName("runId")] public string RunId { get; set; } = "";
        [JsonPropertyName("created")] public DateTime Created { get; set; } = DateTime.Now;
        [JsonPropertyName("mode")] public string Mode { get; set; } = "";
        [JsonPropertyName("note")] public string Note { get; set; } = "";
        [JsonPropertyName("files")] public List<ManifestEntry> Files { get; set; } = new();
    }

    /// <summary>One destructive operation: the mode it uses, what it removed, and the backup it wrote.</summary>
    public sealed class Run
    {
        private readonly List<ManifestEntry> _entries = new();

        internal Run(string app, DeleteMode mode, string note, DeleteMode outsideProfile)
        {
            App = app;
            Mode = mode;
            Note = note;
            // The shell's bin does not apply outside the profile, so the fallback is never the Recycle Bin itself.
            OutsideProfile = outsideProfile == DeleteMode.RecycleBin ? DeleteMode.Backup : outsideProfile;
            RunId = AppPaths.NewRunId();
        }

        public string App { get; }
        public string RunId { get; }
        public DeleteMode Mode { get; }
        public string Note { get; }

        /// <summary>
        /// What the default <see cref="DeleteMode.RecycleBin"/> policy does with a file outside the signed-in user's
        /// profile: <see cref="DeleteMode.Backup"/> unless the run was begun with something else. See <see cref="ModeFor"/>.
        /// </summary>
        public DeleteMode OutsideProfile { get; }
        public string Folder => AppPaths.BackupRun(App, RunId);

        public int Deleted { get; private set; }
        public int Skipped { get; private set; }

        /// <summary>Everything removed from its original place, whether it was recycled, backed up or destroyed.</summary>
        public long Bytes { get; private set; }

        /// <summary>The part of <see cref="Bytes"/> that only moved into the Recycle Bin and still occupies the disk.</summary>
        public long RecycledBytes { get; private set; }

        public int Recycled { get; private set; }

        public int BackedUp => _entries.Count;

        /// <summary>True when this run keeps anything in its backup folder: file copies, database copies or registry exports.</summary>
        public bool HasBackupFolder => Directory.Exists(Folder);
        public List<string> Errors { get; } = new();

        /// <summary>Paths queued for the shell's recycle operation, sent in one batch at the end.</summary>
        private readonly List<string> _recycle = new();
        private readonly Dictionary<string, long> _recycleSizes = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>For a queued path deleted only-if-unchanged: the check to repeat just before the shell acts.</summary>
        private readonly Dictionary<string, Func<FileInfo, string?>> _recycleGuards = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Files left alone because they were no longer what the scan saw (also counted in <see cref="Skipped"/>).</summary>
        public int Changed { get; private set; }

        /// <summary>
        /// Removes one file. The mode is decided per file, not per run: inside the signed-in user's profile the
        /// Recycle Bin is the natural home, and everything outside it is copied to the backup folder first, so the
        /// Restore Center can put it back — unless the run was begun with a different <see cref="OutsideProfile"/>
        /// fallback. Permanent and secure modes are explicit choices and apply everywhere.
        /// Recycle-Bin deletes are batched and performed by <see cref="Complete"/>; every other mode acts at once.
        /// </summary>
        public bool DeleteFile(string path) => DeleteFile(path, null);

        /// <summary>
        /// Deletes a file only if it is still what the scan saw: the same length and, when the scan knew it, the same
        /// last-write time, read from the disk immediately before the delete (and again just before a batched Recycle
        /// Bin delete is performed). The sizes in a scan's list come from an index or a directory listing that can lag
        /// behind the disk — a journal not yet caught up, a raw $MFT read, a removable NTFS drive written by another
        /// system — and a "0-byte" or "duplicate" file that in fact holds other data must never be deleted as one.
        /// A mismatch leaves the file alone and reports it; it is counted in <see cref="Skipped"/> and <see cref="Changed"/>.
        /// </summary>
        public bool DeleteFileIfUnchanged(string path, long expectedLength, DateTime expectedModified) =>
            DeleteFile(path, info => Mismatch(info, expectedLength, expectedModified));

        /// <summary>
        /// Why <paramref name="info"/> is not the file a scan saw, or null when it is. Times are compared as the local
        /// times both sides were converted to from the same UTC value, so an unchanged file always compares equal.
        /// </summary>
        public static string? Mismatch(FileInfo info, long expectedLength, DateTime expectedModified)
        {
            var length = info.Length;
            if (length != expectedLength) return $"it is {length:N0} bytes on disk, not the {expectedLength:N0} the scan saw";
            if (expectedModified > DateTime.MinValue && info.LastWriteTime != expectedModified) return "it has been modified since the scan";
            return null;
        }

        private bool DeleteFile(string path, Func<FileInfo, string?>? guard)
        {
            // Nothing on a drive that has stopped answering is touched, not even to read its size.
            if (VolumeHealth.IsDead(path, out var dead))
            {
                Skipped++;
                Errors.Add(path + ": left alone, because " + VolumeHealth.Describe(path, dead));
                return false;
            }
            FileInfo info;
            long size;
            DateTime writtenBefore;
            try
            {
                info = new FileInfo(path);
                if (!info.Exists) return false;
                size = info.Length;
                writtenBefore = info.LastWriteTimeUtc;
                if (guard?.Invoke(info) is { } why)
                {
                    NoteChanged(path, why, size);
                    return false;
                }
            }
            catch (Exception ex)
            {
                Skipped++;
                Errors.Add(path + ": " + ex.Message);
                return false;
            }

            var mode = ModeFor(path, Mode, OutsideProfile);
            try
            {
                switch (mode)
                {
                    case DeleteMode.RecycleBin:
                        _recycle.Add(path);
                        _recycleSizes[path] = size;
                        if (guard is not null) _recycleGuards[path] = guard;
                        return true;

                    case DeleteMode.Backup:
                    {
                        var (copy, entry) = Backup(path, size, info);
                        // The copy takes time. A file that changed while it was being copied has a torn backup, so the
                        // copy is thrown away and the file is kept: nothing may be deleted on the strength of a
                        // half-finished backup. The scan's own check is repeated too, for the same reason.
                        info.Refresh();
                        var changed = !info.Exists ? "it disappeared while it was being backed up"
                            : info.Length != size || info.LastWriteTimeUtc != writtenBefore ? "it changed while it was being backed up"
                            : guard?.Invoke(info);
                        if (changed is not null)
                        {
                            _entries.Remove(entry);
                            TryDelete(copy);
                            NoteChanged(path, changed, size);
                            return false;
                        }
                        Remove(path);
                        break;
                    }

                    case DeleteMode.Secure:
                        Overwrite(path, size, strict: guard is not null);
                        Remove(path);
                        break;

                    default:
                        Remove(path);
                        break;
                }
                Deleted++;
                Bytes += size;
                ActionLog.Write(App, "delete:" + mode.ToString().ToLowerInvariant(), path, size, "ok");
                return true;
            }
            catch (Exception ex)
            {
                Skipped++;
                Errors.Add(path + ": " + ex.Message);
                ActionLog.Write(App, "delete:" + mode.ToString().ToLowerInvariant(), path, size, "failed: " + ex.Message);
                return false;
            }
        }

        private void NoteChanged(string path, string why, long size)
        {
            Skipped++;
            Changed++;
            Errors.Add(path + ": left alone, because " + why + ". Scan again to include it.");
            ActionLog.Write(App, "delete:skipped", path, size, "changed since the scan: " + why);
        }

        /// <summary>
        /// Deletes the file, clearing read-only / hidden / system only when the first attempt was refused —
        /// a file that deletes cleanly keeps its attributes, so a failure leaves nothing changed behind it.
        /// </summary>
        private static void Remove(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (UnauthorizedAccessException)
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }

        /// <summary>
        /// Copies a file into the run's backup folder and records it in the manifest without deleting it.
        /// Used where the content is edited rather than removed, such as a browser database.
        /// </summary>
        public bool BackupOnly(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return false;
                Backup(path, info.Length, info);
                return true;
            }
            catch (Exception ex)
            {
                Errors.Add(path + ": the backup copy failed, " + ex.Message);
                return false;
            }
        }

        /// <summary>Removes a directory and its contents. Junctions and symbolic links are never followed.</summary>
        public bool DeleteDirectory(string path)
        {
            if (VolumeHealth.IsDead(path, out var dead))
            {
                Skipped++;
                Errors.Add(path + ": left alone, because " + VolumeHealth.Describe(path, dead));
                return false;
            }
            try
            {
                if (!Directory.Exists(path)) return false;
                if (IsReparsePoint(path))
                {
                    Errors.Add(path + ": this is a junction or symbolic link and was left alone.");
                    return false;
                }
                if (ModeFor(path, Mode, OutsideProfile) == DeleteMode.RecycleBin)
                {
                    _recycle.Add(path);
                    _recycleSizes[path] = 0;
                    return true;
                }
                var skippedBefore = Skipped;
                foreach (var f in EnumerateFiles(path, "*", true)) DeleteFile(f);
                // Never a recursive delete: it would take the files left alone above (a failed backup, a change during
                // the copy, a drive that stopped answering), files still waiting for the Recycle Bin batch (a folder
                // that contains the profile) and anything created since the listing. Only folders that are empty now
                // are removed, deepest first and this one last.
                RemoveEmptyDirectories(path);
                if (!Directory.Exists(path))
                {
                    ActionLog.Write(App, "rmdir", path, 0, "ok");
                    return true;
                }
                var remaining = CountRemaining(path);
                var kept = Skipped - skippedBefore;
                Errors.Add(path + $": the folder was left in place with {remaining} item(s) still in it" +
                           (kept > 0
                               ? $", including {kept} file(s) that could not be removed safely."
                               : " (files waiting for the Recycle Bin, or created after the folder was listed)."));
                ActionLog.Write(App, "rmdir", path, 0, $"left in place: {remaining} item(s) remain");
                return false;
            }
            catch (Exception ex)
            {
                Skipped++;
                Errors.Add(path + ": " + ex.Message);
                ActionLog.Write(App, "rmdir", path, 0, "failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>Copies a file into the run's backup folder and records it; returns the copy and its manifest entry.</summary>
        private (string copy, ManifestEntry entry) Backup(string path, long size, FileInfo info)
        {
            var relative = RelativeForm(path);
            var target = Path.Combine(Folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(path, target, true);
            var entry = new ManifestEntry
            {
                Original = path,
                Relative = relative,
                Size = size,
                ModifiedUtc = Safe(() => info.LastWriteTimeUtc),
                CreatedUtc = Safe(() => info.CreationTimeUtc),
                AccessedUtc = Safe(() => info.LastAccessTimeUtc),
                Attributes = SafeAttributes(info)
            };
            _entries.Add(entry);
            return (target, entry);
        }

        private static void TryDelete(string file)
        {
            try
            {
                File.Delete(file);
            }
            catch
            {
                // A stray copy in the backup folder is harmless; the manifest no longer lists it.
            }
        }

        private static DateTime Safe(Func<DateTime> read)
        {
            try
            {
                return read();
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private static int SafeAttributes(FileInfo info)
        {
            try
            {
                return (int)info.Attributes;
            }
            catch
            {
                return (int)FileAttributes.Normal;
            }
        }

        private static void Overwrite(string path, long size, bool strict = false)
        {
            if (size <= 0) return;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            // With the file now held exclusively, one last look: a file that changed in between is not overwritten.
            if (strict && fs.Length != size) throw new IOException("it changed while it was being removed, so it was left alone");
            var buffer = new byte[Math.Min(1 << 20, Math.Max(4096, size))];
            long written = 0;
            while (written < size)
            {
                var chunk = (int)Math.Min(buffer.Length, size - written);
                fs.Write(buffer, 0, chunk);
                written += chunk;
            }
            fs.Flush(true);
        }

        /// <summary>Performs any batched Recycle Bin deletes and writes the manifest. Safe to call once.</summary>
        /// <param name="recycleQueued">
        /// False when the operation was cancelled: what is still waiting for the Recycle Bin batch is left where it is
        /// and reported, rather than sent after the user said stop. The manifest of what was already backed up is
        /// written either way, so no copy in the Backups folder is left without one.
        /// </param>
        public void Complete(bool recycleQueued = true)
        {
            if (!recycleQueued && _recycle.Count > 0)
            {
                Skipped += _recycle.Count;
                Errors.Add($"{_recycle.Count:N0} item(s) waiting for the Recycle Bin were left in place, because the operation was cancelled.");
                ActionLog.Write(App, "delete:recyclebin", _recycle.Count + " item(s)", _recycle.Sum(p => _recycleSizes.GetValueOrDefault(p)),
                    "left in place: cancelled");
                _recycle.Clear();
                _recycleGuards.Clear();
            }

            // A drive that stopped answering since its files were queued gets nothing sent to the shell for it.
            foreach (var p in _recycle.Where(p => VolumeHealth.IsDead(p)).ToList())
            {
                _recycle.Remove(p);
                Skipped++;
                Errors.Add(p + ": left alone, because its drive stopped responding before the Recycle Bin batch ran.");
            }

            // The shell acts on the whole batch at the end: repeat each only-if-unchanged check right before it does.
            foreach (var p in _recycle.Where(p => _recycleGuards.ContainsKey(p)).ToList())
            {
                string? why;
                try
                {
                    var info = VolumeHealth.IsDead(p) ? null : new FileInfo(p);
                    why = info is null ? "its drive stopped responding before the Recycle Bin batch ran" : info.Exists ? _recycleGuards[p](info) : null;
                }
                catch (Exception ex)
                {
                    why = ex.Message;
                }
                if (why is null) continue;
                _recycle.Remove(p);
                NoteChanged(p, why, _recycleSizes.GetValueOrDefault(p));
            }
            _recycleGuards.Clear();

            if (_recycle.Count > 0)
            {
                var (moved, error) = RecycleMany(_recycle);
                if (error is not null)
                {
                    Errors.Add(error);
                    foreach (var p in _recycle) ActionLog.Write(App, "delete:recyclebin", p, _recycleSizes.GetValueOrDefault(p), "failed: " + error);
                    Skipped += _recycle.Count;
                }
                else
                {
                    // The shell reports the batch, not each item; count what actually went away.
                    foreach (var p in _recycle)
                    {
                        var gone = !File.Exists(p) && !Directory.Exists(p);
                        var size = _recycleSizes.GetValueOrDefault(p);
                        if (gone)
                        {
                            Deleted++;
                            Recycled++;
                            Bytes += size;
                            RecycledBytes += size;
                        }
                        else Skipped++;
                        ActionLog.Write(App, "delete:recyclebin", p, size, gone ? "ok" : "still present");
                    }
                    if (moved == 0 && _recycle.Count > 0) Errors.Add("Nothing could be sent to the Recycle Bin.");
                }
                _recycle.Clear();
            }

            // A run folder can hold registry exports or database copies without a single deleted-file entry; it still
            // gets a manifest, so the Restore Center lists it as a proper run rather than one that did not finish.
            if (_entries.Count == 0 && !Directory.Exists(Folder)) return;
            try
            {
                Directory.CreateDirectory(Folder);
                var manifest = new Manifest
                {
                    App = App,
                    RunId = RunId,
                    Created = DateTime.Now,
                    Mode = Mode.ToString(),
                    Note = Note,
                    Files = _entries
                };
                File.WriteAllText(AppPaths.ManifestIn(Folder), JsonSerializer.Serialize(manifest, JsonOptions));
                ActionLog.Write(App, "backup", Folder, _entries.Sum(e => e.Size), _entries.Count + " file(s)");
            }
            catch (Exception ex)
            {
                Errors.Add("The backup manifest could not be written: " + ex.Message);
            }
        }

        /// <summary>Drive-qualified path turned into a folder-safe relative path: C:\Users\x → C\Users\x.</summary>
        private static string RelativeForm(string path)
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
                return "UNC" + full.Substring(1).Replace(':', '_');
            var root = Path.GetPathRoot(full) ?? "";
            var letter = root.TrimEnd('\\', ':');
            var rest = full.Substring(root.Length);
            return Path.Combine(letter.Length > 0 ? letter : "_", rest);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Starts one destructive operation.</summary>
    /// <param name="outsideProfile">
    /// What the default <see cref="DeleteMode.RecycleBin"/> policy does with a file outside the signed-in user's
    /// profile. <see cref="DeleteMode.Backup"/>, the default, is the safety net for user files (Duplicate Finder,
    /// Quick Search, and the Disk Cleaner's advanced sweep and Slimming rules). The Disk Cleaner's rule-based cleaning
    /// passes <see cref="DeleteMode.Permanent"/>: it deletes system caches outright and sends files in your profile to
    /// the Recycle Bin, because copying those caches into the backup folder first cost gigabytes per clean. Ignored
    /// by every explicit mode.
    /// </param>
    public static Run BeginRun(string app, DeleteMode mode, string note, DeleteMode outsideProfile = DeleteMode.Backup) =>
        new(app, mode, note, outsideProfile);

    /// <summary>True only when the file exists and its length, asked of the file system now, is zero.</summary>
    public static bool IsEmptyOnDisk(string path)
    {
        try
        {
            return new FileInfo(path) is { Exists: true, Length: 0 };
        }
        catch
        {
            return false;
        }
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Files under a folder, walked with an explicit stack that never steps through a junction or a symbolic
    /// link. <c>Directory.EnumerateFiles(..., AllDirectories)</c> does follow them, which would delete a
    /// junction's real target — a cache folder redirected onto a data drive, say.
    /// </summary>
    public static IEnumerable<string> EnumerateFiles(string root, string pattern, bool recursive)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] files;
            try
            {
                files = Directory.GetFiles(dir, pattern);
            }
            catch
            {
                continue;
            }
            foreach (var f in files)
            {
                if (IsReparsePoint(f)) continue;
                yield return f;
            }
            if (!recursive) continue;
            string[] subs;
            try
            {
                subs = Directory.GetDirectories(dir);
            }
            catch
            {
                continue;
            }
            foreach (var d in subs)
            {
                if (IsReparsePoint(d)) continue;
                stack.Push(d);
            }
        }
    }

    /// <summary>True when the path sits inside the signed-in user's profile, where the Recycle Bin is the natural home.</summary>
    public static bool IsInUserProfile(string path)
    {
        try
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (profile.Length == 0) return false;
            profile = LongPath(profile).TrimEnd(Path.DirectorySeparatorChar);
            var full = LongPath(path);
            return full.Equals(profile, StringComparison.OrdinalIgnoreCase) ||
                   full.StartsWith(profile + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathName(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);

    /// <summary>
    /// The full path with any 8.3 short names expanded (JOHNSM~1 back to John Smith). Path.GetTempPath() can return
    /// the short form, which a plain string comparison with the profile folder would miss. When the path itself no
    /// longer exists, the deepest part that does is expanded and the rest kept as given; on any failure the full
    /// path comes back unchanged.
    /// </summary>
    public static string LongPath(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
        // Every short name Windows generates carries a tilde: without one there is nothing to expand.
        if (full.IndexOf('~') < 0) return full;
        try
        {
            var head = full;
            var tail = "";
            while (true)
            {
                var buffer = new StringBuilder(1024);
                var n = GetLongPathName(head, buffer, (uint)buffer.Capacity);
                if (n >= buffer.Capacity)
                {
                    buffer = new StringBuilder((int)n + 1);
                    n = GetLongPathName(head, buffer, (uint)buffer.Capacity);
                }
                if (n > 0 && n < buffer.Capacity)
                    return tail.Length == 0 ? buffer.ToString() : Path.Combine(buffer.ToString(), tail);
                var parent = Path.GetDirectoryName(head);
                if (string.IsNullOrEmpty(parent)) return full;
                var name = Path.GetFileName(head);
                tail = tail.Length == 0 ? name : Path.Combine(name, tail);
                head = parent;
            }
        }
        catch
        {
            return full;
        }
    }

    /// <summary>
    /// The mode one path is actually removed with. <see cref="DeleteMode.RecycleBin"/> is the app's default
    /// policy rather than a literal instruction: inside the signed-in user's profile the Recycle Bin is the
    /// natural undo, and anything outside it — where the shell's bin does not apply and the files are not the
    /// user's own — gets <paramref name="outsideProfile"/>: copied to the backup folder first unless the caller
    /// says otherwise (the Disk Cleaner's rule-based cleaning deletes system caches outright). The other three modes
    /// are explicit choices and mean exactly what they say, wherever the file lives.
    /// </summary>
    public static DeleteMode ModeFor(string path, DeleteMode configured, DeleteMode outsideProfile = DeleteMode.Backup) =>
        configured switch
        {
            DeleteMode.Permanent or DeleteMode.Secure or DeleteMode.Backup => configured,
            _ => IsInUserProfile(path) ? DeleteMode.RecycleBin
                : outsideProfile == DeleteMode.RecycleBin ? DeleteMode.Backup : outsideProfile
        };

    // ------------------------------------------------------------------ Restore Center
    public static List<BackupRunItem> ListRuns(string? app = null)
    {
        var runs = new List<BackupRunItem>();
        try
        {
            if (!Directory.Exists(AppPaths.BackupRoot)) return runs;
            foreach (var appDir in Directory.EnumerateDirectories(AppPaths.BackupRoot))
            {
                var appKey = Path.GetFileName(appDir);
                if (app is not null && !string.Equals(app, appKey, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var runDir in Directory.EnumerateDirectories(appDir))
                {
                    var manifest = ReadManifest(runDir);
                    var item = new BackupRunItem
                    {
                        RunId = Path.GetFileName(runDir),
                        App = appKey,
                        Folder = runDir,
                        Created = manifest?.Created ?? Directory.GetCreationTime(runDir),
                        Files = manifest?.Files.Count ?? 0,
                        SizeBytes = manifest?.Files.Sum(f => f.Size) ?? 0,
                        Note = manifest?.Note ?? "(no manifest — the run did not finish)"
                    };
                    if (manifest is null) item.Note = "No manifest: this run cannot be restored automatically.";
                    runs.Add(item);
                }
            }
        }
        catch
        {
        }
        return runs.OrderByDescending(r => r.Created).ToList();
    }

    public static Manifest? ReadManifest(string runFolder)
    {
        try
        {
            var file = AppPaths.ManifestIn(runFolder);
            if (!File.Exists(file)) return null;
            return JsonSerializer.Deserialize<Manifest>(File.ReadAllText(file));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Copies every file of a backup run back where it came from.</summary>
    public static ActionResult RestoreRun(BackupRunItem run, bool overwrite, IProgress<string>? progress, CancellationToken ct)
    {
        var manifest = ReadManifest(run.Folder);
        if (manifest is null) return ActionResult.Failure("This run has no manifest, so there is nothing to restore from.");
        int restored = 0, skipped = 0, newer = 0, failed = 0;
        long bytes = 0;
        var errors = new List<string>();
        foreach (var entry in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            var source = Path.Combine(run.Folder, entry.Relative);
            try
            {
                if (!File.Exists(source))
                {
                    failed++;
                    errors.Add(entry.Original + ": the backup copy is missing");
                    continue;
                }
                if (File.Exists(entry.Original))
                {
                    if (!overwrite)
                    {
                        skipped++;
                        continue;
                    }
                    // Even "replace what is there" never buries newer work: something has written this file
                    // since the backup was taken, and that is more likely to be wanted than the old copy.
                    if (entry.ModifiedUtc > DateTime.MinValue && File.GetLastWriteTimeUtc(entry.Original) > entry.ModifiedUtc)
                    {
                        newer++;
                        errors.Add(entry.Original + ": left alone, the file on disk is newer than the backup");
                        continue;
                    }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(entry.Original)!);
                File.Copy(source, entry.Original, true);
                RestoreMetadata(entry);
                restored++;
                bytes += entry.Size;
                if (restored % 100 == 0) progress?.Report($"Restored {restored} of {manifest.Files.Count} files…");
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add(entry.Original + ": " + ex.Message);
            }
        }
        ActionLog.Write(run.App, "restore", run.Folder, bytes, $"{restored} restored, {skipped} skipped, {newer} newer on disk, {failed} failed");
        var message = $"{restored} file(s) restored ({Fmt.Bytes(bytes)})"
                      + (skipped > 0 ? $", {skipped} left alone because a file is already there" : "")
                      + (newer > 0 ? $", {newer} left alone because what is on disk is newer than the backup" : "")
                      + (failed > 0 ? $", {failed} failed" : "") + ".";
        var (merged, regKept, regFailed, valuesBack, valuesKept) = RestoreRegistry(run, overwrite, errors);
        if (merged + regKept + regFailed > 0)
            message += $" {merged} registry key(s) merged back" + (regKept > 0 ? $", {regKept} left alone because the key is there again" : "")
                       + (regFailed > 0 ? $", {regFailed} could not be merged" : "") + ".";
        if (valuesBack + valuesKept > 0)
            message += $" {valuesBack} registry value(s) put back" +
                       (valuesKept > 0 ? $", {valuesKept} left alone because they changed after the fix (“Restore, replacing what is there” puts them back)" : "") + ".";
        if (errors.Count > 0) message += "\n" + string.Join("\n", errors.Take(5));
        return new ActionResult(failed == 0 && regFailed == 0, message);
    }

    /// <summary>
    /// Where a run keeps an export of each kind: <c>registry</c> for a key whose contents were cleared (and for every
    /// export made before the kinds existed, all of which were the Disk Cleaner's), <c>registry\deleted-keys</c> for a
    /// key that was deleted whole.
    /// </summary>
    public static string RegistryExportFolder(string runFolder, RegistryExportKind kind) => kind switch
    {
        RegistryExportKind.WholeKey => Path.Combine(runFolder, "registry", "deleted-keys"),
        RegistryExportKind.Values => Path.Combine(runFolder, "registry", "values"),
        _ => Path.Combine(runFolder, "registry")
    };

    /// <summary>What an export file stands for, from the folder it is in.</summary>
    public static RegistryExportKind RegistryExportKindOf(string regFile) =>
        Path.GetFileName(Path.GetDirectoryName(regFile))?.ToLowerInvariant() switch
        {
            "deleted-keys" => RegistryExportKind.WholeKey,
            "values" => RegistryExportKind.Values,
            _ => RegistryExportKind.Contents
        };

    /// <summary>
    /// The registry backups a run keeps, of every kind: .reg exports of key contents and of deleted keys, and the
    /// value backups (<c>*.values.json</c>; the readable .reg beside each is not listed, it is never imported).
    /// </summary>
    public static List<string> RegistryExports(string runFolder)
    {
        var list = new List<string>();
        foreach (var kind in new[] { RegistryExportKind.Contents, RegistryExportKind.WholeKey, RegistryExportKind.Values })
        {
            try
            {
                var folder = RegistryExportFolder(runFolder, kind);
                var pattern = kind == RegistryExportKind.Values ? "*" + RegistryValueBackup.Extension : "*.reg";
                if (Directory.Exists(folder)) list.AddRange(Directory.GetFiles(folder, pattern).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
            }
            catch
            {
            }
        }
        return list;
    }

    /// <summary>The first key a .reg export names ("HKEY_CURRENT_USER\Software\Foo"), or null.</summary>
    public static string? RegistryExportKey(string regFile)
    {
        if (RegistryValueBackup.IsValueBackup(regFile)) return RegistryValueBackup.KeyOf(regFile);
        try
        {
            // reg.exe writes UTF-16 with a byte-order mark; the reader detects it.
            foreach (var line in File.ReadLines(regFile).Take(20))
            {
                var t = line.Trim();
                if (t.StartsWith('[') && t.EndsWith(']')) return t[1..^1];
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>
    /// Merges a run's registry exports back with <c>reg import</c>. A contents export (the key stayed, values or sub-keys
    /// inside it went) is always merged: it only adds back what was taken. A whole-key export is left alone, without
    /// <paramref name="overwrite"/>, when the key exists again (the application was reinstalled since), as a file would be.
    /// A value backup puts each value back with its exact type and bytes, only while it is still what the fix left.
    /// </summary>
    private static (int merged, int kept, int failed, int valuesBack, int valuesKept) RestoreRegistry(BackupRunItem run, bool overwrite, List<string> errors)
    {
        int merged = 0, kept = 0, failed = 0, valuesBack = 0, valuesKept = 0;
        foreach (var file in RegistryExports(run.Folder))
        {
            var key = RegistryExportKey(file);
            try
            {
                if (RegistryValueBackup.IsValueBackup(file))
                {
                    var v = RegistryValueBackup.Restore(file, overwrite, run.App, errors);
                    valuesBack += v.Restored;
                    valuesKept += v.Changed;
                    failed += v.Failed;
                    continue;
                }
                if (key is not null && !overwrite && RegistryExportKindOf(file) == RegistryExportKind.WholeKey && RegistryKeyExists(key))
                {
                    kept++;
                    continue;
                }
                var r = ManagementService.RunAsync("reg.exe", "import \"" + file + "\"", 60).GetAwaiter().GetResult();
                ActionLog.Write(run.App, "registry-import", key ?? file, 0, r.Ok ? "ok" : r.Message);
                if (r.Ok) merged++;
                else
                {
                    failed++;
                    errors.Add((key ?? Path.GetFileName(file)) + ": " + (key?.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase) == true && !Elevation.IsElevated()
                        ? "merging a machine-wide key back needs administrator rights"
                        : r.Message));
                }
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add((key ?? Path.GetFileName(file)) + ": " + ex.Message);
            }
        }
        return (merged, kept, failed, valuesBack, valuesKept);
    }

    private static bool RegistryKeyExists(string fullKey)
    {
        var slash = fullKey.IndexOf('\\');
        if (slash < 0) return false;
        var root = fullKey[..slash].ToUpperInvariant() switch
        {
            "HKEY_CURRENT_USER" => Microsoft.Win32.RegistryHive.CurrentUser,
            "HKEY_LOCAL_MACHINE" => Microsoft.Win32.RegistryHive.LocalMachine,
            _ => (Microsoft.Win32.RegistryHive?)null
        };
        if (root is null) return false;
        using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(root.Value, Microsoft.Win32.RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(fullKey[(slash + 1)..]);
        return key is not null;
    }

    /// <summary>Puts the timestamps and attributes back, so a restored file is the file that was taken.</summary>
    private static void RestoreMetadata(ManifestEntry entry)
    {
        try
        {
            if (entry.CreatedUtc > DateTime.MinValue) File.SetCreationTimeUtc(entry.Original, entry.CreatedUtc);
            if (entry.ModifiedUtc > DateTime.MinValue) File.SetLastWriteTimeUtc(entry.Original, entry.ModifiedUtc);
            if (entry.AccessedUtc > DateTime.MinValue) File.SetLastAccessTimeUtc(entry.Original, entry.AccessedUtc);
            if (entry.Attributes != 0) File.SetAttributes(entry.Original, (FileAttributes)entry.Attributes);
        }
        catch
        {
            // Content first: a file that came back with default timestamps is still the file.
        }
    }

    public static ActionResult DeleteRun(BackupRunItem run)
    {
        try
        {
            Directory.Delete(run.Folder, true);
            ActionLog.Write(run.App, "backup-delete", run.Folder, run.SizeBytes, "ok");
            // The last run of an app leaves no empty app folder behind, and the last app no empty Backups folder.
            var appFolder = Path.GetDirectoryName(Path.GetFullPath(run.Folder).TrimEnd('\\'));
            if (appFolder is not null && string.Equals(Path.GetDirectoryName(appFolder), Path.GetFullPath(AppPaths.BackupRoot).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase))
            {
                RemoveIfEmpty(appFolder);
                RemoveIfEmpty(AppPaths.BackupRoot);
            }
            return ActionResult.Success("The backup run was deleted. What it held can no longer be restored.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>Deletes a folder only when nothing is in it; a non-recursive delete cannot take anything with it.</summary>
    private static void RemoveIfEmpty(string folder)
    {
        try
        {
            // A junction is left alone even when empty: someone may have redirected Backups onto another drive.
            if (Directory.Exists(folder) && !IsReparsePoint(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder, false);
        }
        catch
        {
            // Something landed in it meanwhile, or it is in use: an empty folder left behind is harmless.
        }
    }

    /// <summary>
    /// Removes the folders under a folder (and the folder itself) that are empty, deepest first, without following a
    /// junction. Each delete is non-recursive, so a folder that still holds anything stays, and so does what it holds.
    /// </summary>
    private static void RemoveEmptyDirectories(string root)
    {
        var order = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            order.Add(dir);
            string[] subs;
            try
            {
                subs = Directory.GetDirectories(dir);
            }
            catch
            {
                continue;
            }
            foreach (var d in subs)
                if (!IsReparsePoint(d)) stack.Push(d);
        }
        // Every folder is listed before anything below it, so walking the list backwards empties the deepest first.
        for (var i = order.Count - 1; i >= 0; i--)
        {
            try
            {
                Directory.Delete(order[i], false);
            }
            catch
            {
                // Not empty, or in use: it stays.
            }
        }
    }

    /// <summary>How many files and links are still below a folder, counted without following a junction.</summary>
    private static int CountRemaining(string root)
    {
        var count = 0;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    if (Directory.Exists(entry) && !IsReparsePoint(entry)) stack.Push(entry);
                    else count++;
                }
            }
            catch
            {
                count++; // a folder that cannot be read still holds something
            }
        }
        return count;
    }

    /// <summary>Total size of every backup kept on this device.</summary>
    public static long BackupSize()
    {
        try
        {
            if (!Directory.Exists(AppPaths.BackupRoot)) return 0;
            return Directory.EnumerateFiles(AppPaths.BackupRoot, "*", SearchOption.AllDirectories).Sum(f =>
            {
                try { return new FileInfo(f).Length; } catch { return 0L; }
            });
        }
        catch
        {
            return 0;
        }
    }
}
