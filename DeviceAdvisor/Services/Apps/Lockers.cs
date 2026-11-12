using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// Finds what is holding a file open, in two independent ways tried in order:
/// <list type="number">
/// <item><b>Restart Manager</b> — the documented, polite route (<c>RmStartSession</c> /
/// <c>RmRegisterResources</c> / <c>RmGetList</c>). It gives friendly application names, the process id, the
/// application type (a normal window, a service, Explorer, the console) and whether the app can be restarted.</item>
/// <item><b>Handle enumeration</b> — for what Restart Manager misses (a raw handle, a service, a process it cannot
/// restart). <c>NtQuerySystemInformation(SystemExtendedHandleInformation)</c> enumerates every open handle; the ones
/// whose object type is <c>File</c> are duplicated into this process and their path resolved with
/// <c>GetFinalPathNameByHandle</c> (falling back to <c>NtQueryObject</c> on a worker thread with a timeout, because
/// that call blocks forever on some pipe and socket handles).</item>
/// </list>
/// Shared by Force Delete, and later by Data Recovery and the Software uninstall left-overs.
/// </summary>
public static class Lockers
{
    // ================================================================== Restart Manager
    private const int CchRmMaxAppName = 255;
    private const int CchRmMaxSvcName = 63;
    private const int CchRmSessionKey = 32;

    private enum RmAppType
    {
        RmUnknownApp = 0,
        RmMainWindow = 1,
        RmOtherWindow = 2,
        RmService = 3,
        RmExplorer = 4,
        RmConsole = 5,
        RmCritical = 1000
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxAppName + 1)]
        public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxSvcName + 1)]
        public string strServiceShortName;
        public RmAppType ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[]? rgsFilenames,
        uint nApplications, IntPtr rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, out uint lpdwRebootReasons);

    /// <summary>Everything the Restart Manager reports for a set of files, one entry per (file, process).</summary>
    public static List<FileLock> FindViaRestartManager(IReadOnlyList<string> paths)
    {
        var locks = new List<FileLock>();
        var existing = paths.Where(p => { try { return File.Exists(p) || Directory.Exists(p); } catch { return false; } }).ToArray();
        if (existing.Length == 0) return locks;

        var key = Guid.NewGuid().ToString("N")[..CchRmSessionKey];
        if (RmStartSession(out var session, 0, key) != 0) return locks;
        try
        {
            // Register every file at once; RmGetList then reports the union of processes touching any of them.
            if (RmRegisterResources(session, (uint)existing.Length, existing, 0, IntPtr.Zero, 0, null) != 0) return locks;

            uint needed = 0, count = 0;
            var rc = RmGetList(session, out needed, ref count, null, out _);
            if (needed == 0) return locks; // nothing holds any of the files
            var array = new RM_PROCESS_INFO[needed];
            count = needed;
            rc = RmGetList(session, out needed, ref count, array, out _);
            if (rc != 0) return locks;

            for (var i = 0; i < count; i++)
            {
                var pi = array[i];
                var pid = pi.Process.dwProcessId;
                var name = ProcessName(pid);
                var isCritical = pi.ApplicationType == RmAppType.RmCritical || IsCriticalProcess(pid, name);
                // Restart Manager reports the process against the whole registered set, so associate it with each
                // registered file it could plausibly hold. We attribute it to every registered target: the caller
                // narrows per file with the handle pass where it needs certainty.
                foreach (var path in existing)
                {
                    locks.Add(new FileLock
                    {
                        Path = path,
                        Pid = pid,
                        ProcessName = name,
                        FriendlyName = pi.strAppName.Length > 0 ? pi.strAppName : name,
                        ServiceName = pi.strServiceShortName.Length > 0 ? pi.strServiceShortName : null,
                        AppType = TypeText(pi.ApplicationType),
                        LockType = LockKind.RestartManager,
                        CanRestart = pi.bRestartable,
                        CanCloseHandle = false,
                        IsSelf = pid == Environment.ProcessId,
                        IsProtected = pid <= 4 || pid == Environment.ProcessId || isCritical
                    });
                }
            }
        }
        catch
        {
        }
        finally
        {
            RmEndSession(session);
        }
        return locks;
    }

    private static string TypeText(RmAppType t) => t switch
    {
        RmAppType.RmMainWindow => "Application",
        RmAppType.RmOtherWindow => "Background window",
        RmAppType.RmService => "Windows service",
        RmAppType.RmExplorer => "Windows Explorer",
        RmAppType.RmConsole => "Console program",
        RmAppType.RmCritical => "Critical system process",
        _ => "Program"
    };

    // ================================================================== handle enumeration
    private const int SystemExtendedHandleInformation = 0x40;
    private const uint StatusInfoLengthMismatch = 0xC0000004;
    private const uint ProcessDupHandle = 0x0040;
    private const uint DuplicateCloseSource = 0x00000001;
    private const uint DuplicateSameAccess = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_HANDLE_ENTRY
    {
        public IntPtr Object;
        public IntPtr UniqueProcessId;
        public IntPtr HandleValue;
        public uint GrantedAccess;
        public ushort CreatorBackTraceIndex;
        public ushort ObjectTypeIndex;
        public uint HandleAttributes;
        public uint Reserved;
    }

    [DllImport("ntdll.dll")]
    private static extern uint NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr sourceHandle, IntPtr targetProcess,
        out IntPtr targetHandle, uint desiredAccess, bool inheritHandle, uint options);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetFinalPathNameByHandle(IntPtr hFile, StringBuilder lpszFilePath, int cchFilePath, int dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(IntPtr hFile);

    private const uint FileTypeChar = 0x0002;
    private const uint FileTypePipe = 0x0003;

    /// <summary>
    /// True when the handle is a pipe or character device, which is where <c>GetFinalPathNameByHandle</c> can block
    /// forever. <c>GetFileType</c> is a fast, non-blocking call. We skip only these — not "everything that is not a
    /// disk file" — because a duplicated disk handle can report FILE_TYPE_UNKNOWN under rapid enumeration, and we
    /// would rather resolve it (which returns quickly for non-files) than drop a real locker.
    /// </summary>
    private static bool IsPipeOrChar(IntPtr handle)
    {
        var t = GetFileType(handle);
        return t == FileTypePipe || t == FileTypeChar;
    }

    /// <summary>
    /// Every process holding a File handle to one of <paramref name="paths"/>, found by enumerating all handles,
    /// duplicating each File handle in and resolving its path. Budgeted so a busy machine cannot hang the search.
    /// </summary>
    public static List<FileLock> FindViaHandles(IReadOnlyList<string> paths, TimeSpan? budget = null)
    {
        var result = new List<FileLock>();
        var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // normalised -> original
        foreach (var p in paths)
        {
            var n = Normalize(p);
            if (n.Length > 0) targets[n] = p;
        }
        if (targets.Count == 0) return result;

        var deadline = DateTime.UtcNow + (budget ?? TimeSpan.FromSeconds(10));
        var fileTypeIndex = ResolveFileTypeIndex(out var table, out var count);
        if (table == IntPtr.Zero) return result;
        try
        {
            var self = GetCurrentProcess();
            var entrySize = Marshal.SizeOf<SYSTEM_HANDLE_ENTRY>();
            var baseOffset = IntPtr.Size * 2; // NumberOfHandles + Reserved
            var procCache = new Dictionary<int, IntPtr>();
            var myPid = Environment.ProcessId;

            try
            {
                for (long i = 0; i < count; i++)
                {
                    if (DateTime.UtcNow > deadline) break;
                    var entry = Marshal.PtrToStructure<SYSTEM_HANDLE_ENTRY>(table + baseOffset + (int)(i * entrySize));
                    if (fileTypeIndex >= 0 && entry.ObjectTypeIndex != fileTypeIndex) continue;
                    var pid = entry.UniqueProcessId.ToInt32();
                    if (pid <= 0) continue;

                    if (!procCache.TryGetValue(pid, out var proc))
                    {
                        proc = OpenProcess(ProcessDupHandle, false, pid);
                        procCache[pid] = proc;
                    }
                    if (proc == IntPtr.Zero) continue;

                    if (!DuplicateHandle(proc, entry.HandleValue, self, out var dup, 0, false, DuplicateSameAccess)) continue;
                    try
                    {
                        if (IsPipeOrChar(dup)) continue; // only pipes/char block path resolution; a disk dup can misreport as unknown
                        var path = ResolveHandlePath(dup);
                        if (path.Length == 0) continue;
                        if (!targets.TryGetValue(path, out var original)) continue;
                        var name = ProcessName(pid);
                        result.Add(new FileLock
                        {
                            Path = original,
                            Pid = pid,
                            ProcessName = name,
                            FriendlyName = FriendlyProcess(pid, name),
                            AppType = "Open file handle",
                            LockType = LockKind.Handle,
                            CanCloseHandle = pid != myPid, // closing our own handle mid-flight would be pointless
                            CanRestart = false,
                            IsSelf = pid == myPid,
                            IsProtected = pid <= 4 || pid == myPid || IsCriticalProcess(pid, name),
                            RawHandle = entry.HandleValue
                        });
                    }
                    finally
                    {
                        CloseHandle(dup);
                    }
                }
            }
            finally
            {
                foreach (var h in procCache.Values) if (h != IntPtr.Zero) CloseHandle(h);
            }
        }
        catch
        {
        }
        finally
        {
            Marshal.FreeHGlobal(table);
        }
        return result;
    }

    /// <summary>Every on-disk file one process currently holds open, resolved from its File handles.</summary>
    public static List<string> OpenFilesOf(int pid, TimeSpan? budget = null)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deadline = DateTime.UtcNow + (budget ?? TimeSpan.FromSeconds(8));
        var fileTypeIndex = ResolveFileTypeIndex(out var table, out var count);
        if (table == IntPtr.Zero) return paths;
        try
        {
            var self = GetCurrentProcess();
            var proc = OpenProcess(ProcessDupHandle, false, pid);
            if (proc == IntPtr.Zero) return paths;
            try
            {
                var entrySize = Marshal.SizeOf<SYSTEM_HANDLE_ENTRY>();
                var baseOffset = IntPtr.Size * 2;
                for (long i = 0; i < count; i++)
                {
                    if (DateTime.UtcNow > deadline) break;
                    var entry = Marshal.PtrToStructure<SYSTEM_HANDLE_ENTRY>(table + baseOffset + (int)(i * entrySize));
                    if (entry.UniqueProcessId.ToInt32() != pid) continue;
                    if (fileTypeIndex >= 0 && entry.ObjectTypeIndex != fileTypeIndex) continue;
                    if (!DuplicateHandle(proc, entry.HandleValue, self, out var dup, 0, false, DuplicateSameAccess)) continue;
                    try
                    {
                        if (IsPipeOrChar(dup)) continue; // only pipes/char block path resolution; a disk dup can misreport as unknown
                        var path = ResolveHandlePath(dup);
                        if (path.Length > 2 && path[1] == ':' && seen.Add(path))
                        {
                            try { if (File.Exists(path)) paths.Add(path); } catch { }
                        }
                    }
                    finally
                    {
                        CloseHandle(dup);
                    }
                }
            }
            finally
            {
                CloseHandle(proc);
            }
        }
        catch
        {
        }
        finally
        {
            Marshal.FreeHGlobal(table);
        }
        return paths;
    }

    /// <summary>Enumerates the handle table and works out which object-type index means "File" from a known handle.</summary>
    private static int ResolveFileTypeIndex(out IntPtr table, out long count)
    {
        table = IntPtr.Zero;
        count = 0;

        // A file we open ourselves, so we can read back its object-type index from the table.
        var probePath = Path.Combine(Path.GetTempPath(), "DeviceAdvisor-lockprobe-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            using var probe = new FileStream(probePath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.DeleteOnClose);
            var probeHandle = probe.SafeFileHandle.DangerousGetHandle();

            var len = 1 << 20;
            IntPtr buffer = IntPtr.Zero;
            uint status;
            for (var attempt = 0; attempt < 12; attempt++)
            {
                buffer = Marshal.AllocHGlobal(len);
                status = NtQuerySystemInformation(SystemExtendedHandleInformation, buffer, len, out _);
                if (status == 0) break;
                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
                if (status != StatusInfoLengthMismatch) return -1;
                len *= 2;
            }
            if (buffer == IntPtr.Zero) return -1;

            table = buffer;
            count = Marshal.ReadIntPtr(buffer, 0).ToInt64();
            var entrySize = Marshal.SizeOf<SYSTEM_HANDLE_ENTRY>();
            var baseOffset = IntPtr.Size * 2;
            var myPid = Environment.ProcessId;
            for (long i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<SYSTEM_HANDLE_ENTRY>(buffer + baseOffset + (int)(i * entrySize));
                if (entry.UniqueProcessId.ToInt32() == myPid && entry.HandleValue == probeHandle)
                    return entry.ObjectTypeIndex;
            }
            return -1; // could not identify it; the caller then resolves every handle (slower but correct)
        }
        catch
        {
            if (table != IntPtr.Zero) { Marshal.FreeHGlobal(table); table = IntPtr.Zero; }
            count = 0;
            return -1;
        }
    }

    /// <summary>
    /// Resolves a duplicated handle to a DOS path. <c>GetFinalPathNameByHandle</c> is the primary route: it is a
    /// documented Win32 call that returns fast for real files and fails cleanly for other objects. The
    /// <c>NtQueryObject</c> fallback (which can block forever on pipes) is run on a worker thread with a timeout.
    /// </summary>
    private static string ResolveHandlePath(IntPtr handle)
    {
        try
        {
            var sb = new StringBuilder(1024);
            var n = GetFinalPathNameByHandle(handle, sb, sb.Capacity, 0);
            if (n > 0 && n < sb.Capacity)
            {
                var s = sb.ToString();
                return Normalize(s);
            }
        }
        catch
        {
        }
        // Fall back to NtQueryObject on a guarded worker thread (never blocks the caller).
        var name = NtQueryNameWithTimeout(handle, 250);
        return name.Length == 0 ? "" : Normalize(DeviceToDos(name));
    }

    [DllImport("ntdll.dll")]
    private static extern uint NtQueryObject(IntPtr handle, int objectInformationClass, IntPtr objectInformation, int objectInformationLength, out int returnLength);

    private const int ObjectNameInformation = 1;

    private static string NtQueryNameWithTimeout(IntPtr handle, int timeoutMs)
    {
        string result = "";
        var done = new ManualResetEventSlim(false);
        var t = new Thread(() =>
        {
            try
            {
                var len = 0;
                NtQueryObject(handle, ObjectNameInformation, IntPtr.Zero, 0, out len);
                if (len <= 0) len = 2048;
                var buf = Marshal.AllocHGlobal(len);
                try
                {
                    if (NtQueryObject(handle, ObjectNameInformation, buf, len, out _) == 0)
                    {
                        // UNICODE_STRING { ushort Length; ushort MaxLength; IntPtr Buffer; }
                        var strLen = (ushort)Marshal.ReadInt16(buf);
                        var strBuf = Marshal.ReadIntPtr(buf, IntPtr.Size);
                        if (strLen > 0 && strBuf != IntPtr.Zero)
                            result = Marshal.PtrToStringUni(strBuf, strLen / 2) ?? "";
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            catch
            {
            }
            finally
            {
                done.Set();
            }
        }) { IsBackground = true };
        t.Start();
        // If the call hangs (a synchronous pipe), we abandon the thread; it is background and harms nothing.
        return done.Wait(timeoutMs) ? result : "";
    }

    // ================================================================== \Device\HarddiskVolumeN <-> drive letter
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int QueryDosDevice(string lpDeviceName, StringBuilder lpTargetPath, int ucchMax);

    private static Dictionary<string, string>? _deviceMap;

    private static string DeviceToDos(string devicePath)
    {
        if (devicePath.Length == 0 || !devicePath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return devicePath;
        var map = _deviceMap ??= BuildDeviceMap();
        foreach (var (device, drive) in map)
        {
            if (devicePath.StartsWith(device + "\\", StringComparison.OrdinalIgnoreCase) ||
                devicePath.Equals(device, StringComparison.OrdinalIgnoreCase))
                return drive + devicePath.Substring(device.Length);
        }
        return devicePath;
    }

    private static Dictionary<string, string> BuildDeviceMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (var c = 'A'; c <= 'Z'; c++)
            {
                var drive = c + ":";
                var sb = new StringBuilder(1024);
                if (QueryDosDevice(drive, sb, sb.Capacity) != 0)
                    map[sb.ToString()] = drive;
            }
        }
        catch
        {
        }
        return map;
    }

    // ================================================================== combined find
    /// <summary>
    /// Both methods, tried in order and merged: Restart Manager first (for friendly names and restartability), then
    /// the handle enumeration for anything it missed. One entry per (path, pid).
    /// </summary>
    public static List<FileLock> Find(IReadOnlyList<string> paths, TimeSpan? budget = null)
    {
        var merged = new List<FileLock>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var l in FindViaRestartManager(paths))
            if (seen.Add(l.Path + "|" + l.Pid)) merged.Add(l);

        foreach (var l in FindViaHandles(paths, budget))
        {
            var k = l.Path + "|" + l.Pid;
            if (seen.Add(k))
            {
                merged.Add(l);
            }
            else
            {
                // Restart Manager already named this process; enrich it with the closeable raw handle.
                var existing = merged.First(m => string.Equals(m.Path, l.Path, StringComparison.OrdinalIgnoreCase) && m.Pid == l.Pid);
                if (l.RawHandle != IntPtr.Zero)
                {
                    existing.RawHandle = l.RawHandle;
                    existing.CanCloseHandle = l.CanCloseHandle;
                }
            }
        }
        return merged;
    }

    /// <summary>
    /// Closes the remote handle a process holds on a file, by duplicating it into this process with
    /// <c>DUPLICATE_CLOSE_SOURCE</c> and dropping the copy. Preferred to killing the process. Needs
    /// <c>PROCESS_DUP_HANDLE</c> on the owner, which a standard user has for its own same-integrity processes.
    /// </summary>
    public static ActionResult CloseHandle(FileLock l)
    {
        if (l.RawHandle == IntPtr.Zero || !l.CanCloseHandle)
            return ActionResult.Failure("This lock was reported by the Restart Manager, which does not expose a handle to close. Close or end the program instead.");
        if (l.IsProtected) return ActionResult.Failure("This process is protected and its handles are not closed.");
        var proc = OpenProcess(ProcessDupHandle, false, l.Pid);
        if (proc == IntPtr.Zero) return ActionResult.Failure("Could not open " + l.ProcessName + " (PID " + l.Pid + ") to close its handle" + (Elevation.IsElevated() ? "." : " — this may need administrator rights."));
        try
        {
            if (!DuplicateHandle(proc, l.RawHandle, GetCurrentProcess(), out var dup, 0, false, DuplicateCloseSource))
                return ActionResult.Failure("The handle could not be closed (the process may have released it already).");
            CloseHandle(dup);
            return ActionResult.Success("Closed the handle " + l.ProcessName + " held on " + Path.GetFileName(l.Path) + ".");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
        finally
        {
            CloseHandle(proc);
        }
    }

    // ================================================================== helpers
    /// <summary>Process names that must never be terminated even when they hold a lock.</summary>
    private static readonly HashSet<string> Critical = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass",
        "lsaiso", "MemCompression", "Secure System", "fontdrvhost", "dwm", "svchost"
    };

    public static bool IsCriticalProcess(int pid, string name)
    {
        if (pid <= 4) return true;
        var bare = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        return Critical.Contains(bare);
    }

    private static string ProcessName(int pid)
    {
        try
        {
            if (pid == 0) return "System Idle Process";
            if (pid == 4) return "System";
            using var p = Process.GetProcessById(pid);
            return p.ProcessName + ".exe";
        }
        catch
        {
            return "PID " + pid;
        }
    }

    private static string FriendlyProcess(int pid, string fallback)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            var title = p.MainWindowTitle;
            if (!string.IsNullOrWhiteSpace(title)) return title;
            var path = p.MainModule?.FileName;
            if (!string.IsNullOrEmpty(path))
            {
                var v = FileVersionInfo.GetVersionInfo(path);
                if (!string.IsNullOrWhiteSpace(v.FileDescription)) return v.FileDescription!;
            }
        }
        catch
        {
        }
        return fallback;
    }

    /// <summary>
    /// The canonical comparison form of a path: the long name, no <c>\\?\</c> prefix, no trailing dots or spaces.
    /// Used on both the target and the resolved handle path so the 8.3, trailing-dot and prefix tricks cannot slip a
    /// match past the guard.
    /// </summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var p = path.Trim();
        if (p.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) p = @"\\" + p.Substring(8);
        else if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p.Substring(4);
        else if (p.StartsWith(@"\??\", StringComparison.Ordinal)) p = p.Substring(4);
        try { p = Path.GetFullPath(p); } catch { }
        try
        {
            var sb = new StringBuilder(1024);
            var n = GetLongPathName(p, sb, sb.Capacity);
            if (n > 0 && n < sb.Capacity) p = sb.ToString();
        }
        catch
        {
        }
        // Trailing dots and spaces are ignored by the file system; strip them so "System32." cannot dodge a block.
        p = p.TrimEnd();
        while (p.Length > 0 && (p[^1] == '.' || p[^1] == ' ')) p = p[..^1].TrimEnd();
        return p;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetLongPathName(string lpszShortPath, StringBuilder lpszLongPath, int cchBuffer);
}
