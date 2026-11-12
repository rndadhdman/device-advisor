using System.IO;
using System.Runtime.InteropServices;

namespace DeviceAdvisor.Services.Apps;

/// <summary>A file the sweep found, with what the directory entry already knew (no extra stat call).</summary>
public readonly record struct FoundFile(string Path, long Size, DateTime Accessed, DateTime Modified, FileAttributes Attributes);

/// <summary>
/// The seam every whole-volume sweep goes through. Today one implementation walks the directory tree with
/// <c>FindFirstFileEx</c>; the MFT index drops in behind the same interface without touching its callers.
/// </summary>
public interface IFileEnumerator
{
    /// <summary>What this enumerator is, for the status chip ("directory crawl", "MFT index").</summary>
    string Name { get; }

    /// <summary>True when it can handle the given volume root (file system, elevation…).</summary>
    bool CanEnumerate(string root, out string? reason);

    /// <summary>Every file under the root. Reparse points are not followed.</summary>
    IEnumerable<FoundFile> Enumerate(string root, IEnumerable<string> excludedFolders, IProgress<string>? progress, CancellationToken ct);
}

/// <summary>
/// Recursive crawl with <c>FindFirstFileExW(FindExInfoBasic, FIND_FIRST_EX_LARGE_FETCH)</c>: the short-name lookup
/// and the small per-call buffer are the two things that make the managed enumerator slow on a whole volume.
/// </summary>
public sealed class CrawlFileEnumerator : IFileEnumerator
{
    private const int FindExInfoBasic = 1;
    private const int FindExSearchNameMatch = 0;
    private const int FIND_FIRST_EX_LARGE_FETCH = 2;
    private const int FILE_ATTRIBUTE_DIRECTORY = 0x10;
    private const int FILE_ATTRIBUTE_REPARSE_POINT = 0x400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string cFileName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string cAlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileExW(string lpFileName, int fInfoLevelId, out WIN32_FIND_DATAW lpFindFileData,
        int fSearchOp, IntPtr lpSearchFilter, int dwAdditionalFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATAW lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr hFindFile);

    private static readonly IntPtr InvalidHandle = new(-1);

    public string Name => "directory crawl (FindFirstFileEx)";

    public bool CanEnumerate(string root, out string? reason)
    {
        reason = null;
        try
        {
            var d = new DriveInfo(root);
            if (!d.IsReady)
            {
                reason = root + " is not ready.";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    public IEnumerable<FoundFile> Enumerate(string root, IEnumerable<string> excludedFolders, IProgress<string>? progress, CancellationToken ct)
    {
        var excluded = new HashSet<string>(excludedFolders.Select(Normalize), StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(root.TrimEnd('\\'));
        var folders = 0;

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            if (excluded.Contains(Normalize(dir))) continue;
            folders++;
            if (folders % 500 == 0) progress?.Report($"Scanned {folders:N0} folders · {dir}");

            var handle = FindFirstFileExW(dir + @"\*", FindExInfoBasic, out var data, FindExSearchNameMatch, IntPtr.Zero, FIND_FIRST_EX_LARGE_FETCH);
            if (handle == InvalidHandle) continue;
            try
            {
                do
                {
                    var name = data.cFileName;
                    if (name is "." or "..") continue;
                    var path = dir + "\\" + name;
                    var isDir = (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                    var isLink = (data.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
                    if (isLink) continue; // never follow junctions or symlinks: one loop is one wrong delete
                    if (isDir)
                    {
                        stack.Push(path);
                        continue;
                    }
                    var size = ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                    yield return new FoundFile(path, size, ToDate(data.ftLastAccessTime), ToDate(data.ftLastWriteTime), (FileAttributes)data.dwFileAttributes);
                } while (FindNextFileW(handle, out data));
            }
            finally
            {
                FindClose(handle);
            }
        }
        progress?.Report($"Scanned {folders:N0} folders.");
    }

    private static string Normalize(string path) => path.TrimEnd('\\').ToLowerInvariant();

    private static DateTime ToDate(System.Runtime.InteropServices.ComTypes.FILETIME ft)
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
}
