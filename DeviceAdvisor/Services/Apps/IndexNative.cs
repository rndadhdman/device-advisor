using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// The Win32 surface the file index needs: a read-only volume handle, the four USN journal control codes, and the
/// handful of per-file queries used to fill sizes, dates and file identity. Nothing here ever writes to a volume —
/// the handle is opened with <c>GENERIC_READ</c> and every <c>DeviceIoControl</c> is a query.
/// </summary>
internal static class IndexNative
{
    // ---- CreateFile ---------------------------------------------------------
    public const uint GENERIC_READ = 0x80000000;
    public const uint FILE_SHARE_READ = 0x00000001;
    public const uint FILE_SHARE_WRITE = 0x00000002;
    public const uint FILE_SHARE_DELETE = 0x00000004;
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    /// <summary>
    /// Every raw volume handle is opened overlapped so that each request on it can be waited for with a timeout and
    /// cancelled with CancelIoEx (see <see cref="VolumeIo"/>). A synchronous handle would pin the calling thread in
    /// the driver for as long as the device takes, beyond the reach of Cancel or Task Manager.
    /// </summary>
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    // ---- attributes that must never be touched (cloud placeholders, offline files) ----
    public const uint FILE_ATTRIBUTE_OFFLINE = 0x00001000;
    public const uint FILE_ATTRIBUTE_RECALL_ON_OPEN = 0x00040000;
    public const uint FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x00400000;
    public const uint DoNotHydrate = FILE_ATTRIBUTE_OFFLINE | FILE_ATTRIBUTE_RECALL_ON_OPEN | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS;

    // ---- FSCTL codes (winioctl.h) -------------------------------------------
    public const uint FSCTL_ENUM_USN_DATA = 0x000900B3;
    public const uint FSCTL_READ_USN_JOURNAL = 0x000900BB;
    public const uint FSCTL_CREATE_USN_JOURNAL = 0x000900E7;
    public const uint FSCTL_QUERY_USN_JOURNAL = 0x000900F4;

    // ---- error codes --------------------------------------------------------
    public const int ERROR_FILE_NOT_FOUND = 2;
    public const int ERROR_PATH_NOT_FOUND = 3;
    public const int ERROR_ACCESS_DENIED = 5;
    public const int ERROR_INVALID_DRIVE = 15;
    public const int ERROR_NOT_READY = 21;
    public const int ERROR_NO_SUCH_DEVICE = 433;
    public const int ERROR_DEVICE_NOT_CONNECTED = 1167;
    public const int ERROR_HANDLE_EOF = 38;
    public const int ERROR_NOT_SUPPORTED = 50;
    public const int ERROR_INVALID_PARAMETER = 87;
    public const int ERROR_JOURNAL_ENTRY_DELETED = 1181;
    public const int ERROR_INVALID_USER_BUFFER = 1784;

    // ---- USN reasons --------------------------------------------------------
    public const uint USN_REASON_DATA_OVERWRITE = 0x00000001;
    public const uint USN_REASON_DATA_EXTEND = 0x00000002;
    public const uint USN_REASON_DATA_TRUNCATION = 0x00000004;
    public const uint USN_REASON_FILE_CREATE = 0x00000100;
    public const uint USN_REASON_FILE_DELETE = 0x00000200;
    public const uint USN_REASON_RENAME_OLD_NAME = 0x00001000;
    public const uint USN_REASON_RENAME_NEW_NAME = 0x00002000;
    public const uint USN_REASON_BASIC_INFO_CHANGE = 0x00008000;
    public const uint USN_REASON_CLOSE = 0x80000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    // There are deliberately no synchronous DeviceIoControl / ReadFile / SetFilePointerEx imports here: every volume
    // handle is overlapped, and every request on one goes through VolumeIo, which can time out and cancel it.

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetVolumeInformationW(string lpRootPathName, IntPtr lpVolumeNameBuffer,
        int nVolumeNameSize, out uint lpVolumeSerialNumber, out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags, IntPtr lpFileSystemNameBuffer, int nFileSystemNameSize);

    // ---- per-file identity and metadata -------------------------------------
    public enum FILE_INFO_BY_HANDLE_CLASS
    {
        FileIdInfo = 18
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FILE_ID_INFO
    {
        public ulong VolumeSerialNumber;
        public Guid FileId; // FILE_ID_128: 16 bytes, read as a Guid purely as a 16-byte blob
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetFileInformationByHandleEx(SafeFileHandle hFile, FILE_INFO_BY_HANDLE_CLASS infoClass,
        IntPtr lpFileInformation, int dwBufferSize);

    /// <summary>
    /// Opens <c>\\.\X:</c> read-only and <b>overlapped</b>: every request on the handle must go through
    /// <see cref="VolumeIo"/>. Requires administrator rights; the caller reports the reason if not.
    /// </summary>
    public static SafeFileHandle OpenVolume(string root, out string? reason) => OpenVolume(root, out reason, out _);

    /// <summary>As <see cref="OpenVolume(string, out string?)"/>, also giving the Win32 error when the open fails.</summary>
    public static SafeFileHandle OpenVolume(string root, out string? reason, out int error)
    {
        reason = null;
        error = 0;
        if (VolumeHealth.IsDead(root, out var dead))
        {
            // Not even opened: a volume that has stopped answering gets no more requests until it is rebuilt.
            reason = VolumeHealth.Describe(root, dead);
            return new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
        }
        var letter = root.TrimEnd('\\', '/');
        var handle = CreateFileW(@"\\.\" + letter, GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            handle.Dispose();
            reason = error == ERROR_ACCESS_DENIED
                ? "Reading the volume directly needs administrator rights."
                : "The volume could not be opened (Win32 error " + error + ").";
            return handle;
        }
        return handle;
    }

    /// <summary>File system name and serial number of a mounted volume, or nulls when it cannot be read.</summary>
    public static (string fileSystem, uint serial) VolumeInfo(string root)
    {
        if (VolumeHealth.IsDead(root)) return ("", 0);
        var name = Marshal.AllocHGlobal(64 * 2);
        var fs = Marshal.AllocHGlobal(32 * 2);
        try
        {
            if (!GetVolumeInformationW(root.EndsWith('\\') ? root : root + "\\", name, 64, out var serial, out _, out _, fs, 32))
                return ("", 0);
            return (Marshal.PtrToStringUni(fs) ?? "", serial);
        }
        catch
        {
            return ("", 0);
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(fs);
        }
    }

    /// <summary>The 128-bit file identity, so hard links and reflinks to one file are recognised as one file.</summary>
    public static string? FileIdentity(string path)
    {
        var handle = CreateFileW(path, 0 /* no access: metadata only */,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        try
        {
            var size = Marshal.SizeOf<FILE_ID_INFO>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetFileInformationByHandleEx(handle, FILE_INFO_BY_HANDLE_CLASS.FileIdInfo, buffer, size)) return null;
                var info = Marshal.PtrToStructure<FILE_ID_INFO>(buffer);
                return info.VolumeSerialNumber.ToString("X") + ":" + info.FileId.ToString("N");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            handle.Dispose();
        }
    }

    // ---- seek penalty (HDD vs SSD) ------------------------------------------
    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_PROPERTY_QUERY
    {
        public int PropertyId;
        public int QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_SEEK_PENALTY_DESCRIPTOR
    {
        public uint Version;
        public uint Size;
        [MarshalAs(UnmanagedType.U1)] public bool IncursSeekPenalty;
    }

    /// <summary>
    /// True when the volume sits on a device that reports a seek penalty (a spinning disk), so the duplicate
    /// finder reads it with one thread instead of many. Unknown devices are treated as solid state.
    /// </summary>
    public static bool HasSeekPenalty(string root)
    {
        if (VolumeHealth.IsDead(root)) return false;
        var handle = CreateFileW(@"\\.\" + root.TrimEnd('\\'), 0, FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return false;
        }
        var inSize = Marshal.SizeOf<STORAGE_PROPERTY_QUERY>();
        var outSize = Marshal.SizeOf<DEVICE_SEEK_PENALTY_DESCRIPTOR>();
        var input = Marshal.AllocHGlobal(inSize);
        var output = Marshal.AllocHGlobal(outSize);
        try
        {
            Marshal.StructureToPtr(new STORAGE_PROPERTY_QUERY { PropertyId = 7 /* StorageDeviceSeekPenaltyProperty */, QueryType = 0 }, input, false);
            if (!VolumeIo.Control(handle, IOCTL_STORAGE_QUERY_PROPERTY, input, inSize, output, outSize, out _, out _,
                    VolumeIo.QueryTimeout, CancellationToken.None, "IOCTL_STORAGE_QUERY_PROPERTY on " + root))
                return false;
            return Marshal.PtrToStructure<DEVICE_SEEK_PENALTY_DESCRIPTOR>(output).IncursSeekPenalty;
        }
        catch (VolumeIoAbandonedException ex)
        {
            // The driver still holds both buffers: leak them rather than free memory it may write into.
            input = output = IntPtr.Zero;
            VolumeHealth.MarkDead(root, ex.Message);
            return false;
        }
        catch (VolumeIoTimeoutException ex)
        {
            // A drive that cannot answer a property query in 15 seconds gets no more I/O until it is rebuilt.
            VolumeHealth.MarkDead(root, ex.Message);
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (input != IntPtr.Zero) Marshal.FreeHGlobal(input);
            if (output != IntPtr.Zero) Marshal.FreeHGlobal(output);
            handle.Dispose();
        }
    }

    /// <summary>Size, last-write and last-access time of one file from the directory entry, without opening it.</summary>
    public static bool StatFile(string path, out long size, out DateTime modified, out DateTime accessed, out FileAttributes attributes)
    {
        size = 0;
        modified = DateTime.MinValue;
        accessed = DateTime.MinValue;
        attributes = 0;
        var handle = FindFirstFileExW(path, 1 /* FindExInfoBasic */, out var data, 0, IntPtr.Zero, 0);
        if (handle == new IntPtr(-1)) return false;
        try
        {
            size = ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
            attributes = (FileAttributes)data.dwFileAttributes;
            modified = ToLocal(data.ftLastWriteTime);
            accessed = ToLocal(data.ftLastAccessTime);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            FindClose(handle);
        }
    }

    /// <summary>
    /// Size and last-write time as UTC ticks (0 when unknown), straight from the directory entry's FILETIME, for
    /// storing in the index without a round trip through local time.
    /// </summary>
    public static bool StatFileTicks(string path, out long size, out long modifiedUtcTicks)
    {
        size = 0;
        modifiedUtcTicks = 0;
        var handle = FindFirstFileExW(path, 1 /* FindExInfoBasic */, out var data, 0, IntPtr.Zero, 0);
        if (handle == new IntPtr(-1)) return false;
        try
        {
            size = ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
            modifiedUtcTicks = UtcTicks(((long)data.ftLastWriteTime.dwHighDateTime << 32) | (uint)data.ftLastWriteTime.dwLowDateTime);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            FindClose(handle);
        }
    }

    /// <summary>A FILETIME as UTC ticks, or 0 when it is unset or outside what a DateTime can hold.</summary>
    public static long UtcTicks(long fileTime)
    {
        if (fileTime <= 0) return 0;
        try
        {
            return DateTime.FromFileTimeUtc(fileTime).Ticks;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Overload for callers that do not need the access time.</summary>
    public static bool StatFile(string path, out long size, out DateTime modified, out FileAttributes attributes) =>
        StatFile(path, out size, out modified, out _, out attributes);

    private static DateTime ToLocal(System.Runtime.InteropServices.ComTypes.FILETIME ft)
    {
        try
        {
            var value = ((long)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;
            return value <= 0 ? DateTime.MinValue : DateTime.FromFileTime(value);
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindFirstFileExW(string lpFileName, int fInfoLevelId, out WIN32_FIND_DATAW lpFindFileData,
        int fSearchOp, IntPtr lpSearchFilter, int dwAdditionalFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATAW lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindClose(IntPtr hFindFile);
}
