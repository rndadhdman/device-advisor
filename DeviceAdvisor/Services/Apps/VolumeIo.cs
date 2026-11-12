using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeviceAdvisor.Services.Apps;

/// <summary>A volume request that did not finish inside its watchdog and has been cancelled with CancelIoEx.</summary>
public class VolumeIoTimeoutException : IOException
{
    public VolumeIoTimeoutException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// A volume request that did not come back even after CancelIoEx. The driver still owns the caller's buffers, so the
/// caller must not free them: they are deliberately leaked, because freeing memory a driver will later write into
/// corrupts the heap. The volume is treated as dead from then on (see <see cref="VolumeHealth"/>), so this happens at
/// most once or twice per volume, not once per poll.
/// </summary>
public sealed class VolumeIoAbandonedException : VolumeIoTimeoutException
{
    public VolumeIoAbandonedException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// Every raw-volume request the index makes goes through here: overlapped I/O on a handle opened with
/// <c>FILE_FLAG_OVERLAPPED</c>, a wait that polls the caller's <see cref="CancellationToken"/>, and a watchdog.
///
/// Why: a synchronous <c>DeviceIoControl</c> or <c>ReadFile</c> on <c>\\.\X:</c> parks the calling thread inside the
/// driver. If the device stalls (a USB disk spinning up or pulled out, a failing sector the storage stack retries
/// for minutes, a volume being locked or dismounted) nothing in user mode can get that thread back, Cancel does
/// nothing, and the process cannot be ended from Task Manager until the request returns. With overlapped I/O the
/// thread waits on an event instead, so cancel and the watchdog both work, and CancelIoEx asks the driver to give
/// the request back.
///
/// The one rule that matters: while a request is pending, the OVERLAPPED block, its event and the caller's buffers
/// belong to the driver. Nothing is freed until completion is confirmed — on every path, including an exception
/// thrown by the wait itself. A request that never comes back is abandoned: its memory is kept, and its handle is
/// closed on a background thread once (if ever) the driver lets go, never on the indexing thread.
/// </summary>
internal static class VolumeIo
{
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan BulkTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How long to wait for a request to come back after CancelIoEx before abandoning it.</summary>
    internal static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(10);

    /// <summary>How often a pending request's wait looks at the cancellation token and the clock.</summary>
    private const int PollMilliseconds = 100;

    private const int ERROR_IO_PENDING = 997;

    private static int _abandoned;

    /// <summary>Requests the driver never gave back in this process (for the self-test and the log).</summary>
    public static int AbandonedCount => Volatile.Read(ref _abandoned);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlOverlapped(SafeFileHandle hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, int nInBufferSize, IntPtr lpOutBuffer, int nOutBufferSize,
        IntPtr lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "ReadFile", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFileOverlapped(SafeFileHandle hFile, IntPtr lpBuffer, int nNumberOfBytesToRead,
        IntPtr lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOverlappedResult(SafeFileHandle hFile, IntPtr lpOverlapped, out int lpNumberOfBytesTransferred,
        [MarshalAs(UnmanagedType.Bool)] bool bWait);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped);

    /// <summary>
    /// One <c>DeviceIoControl</c>. Returns true with the byte count, or false with the Win32 error. Throws
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> fires, <see cref="VolumeIoTimeoutException"/>
    /// when the watchdog does, and <see cref="VolumeIoAbandonedException"/> when the request would not come back — in
    /// which case, and only then, the caller must leave its buffers allocated.
    /// </summary>
    public static bool Control(SafeFileHandle handle, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize,
        out int returned, out int error, TimeSpan timeout, CancellationToken ct, string what)
    {
        return Run(handle, 0, ov => DeviceIoControlOverlapped(handle, code, input, inputSize, output, outputSize, IntPtr.Zero, ov),
            out returned, out error, timeout, ct, what);
    }

    /// <summary>One positioned <c>ReadFile</c>. Same contract as <see cref="Control"/>.</summary>
    public static bool Read(SafeFileHandle handle, long offset, IntPtr buffer, int count, out int read, out int error,
        TimeSpan timeout, CancellationToken ct, string what)
    {
        return Run(handle, offset, ov => ReadFileOverlapped(handle, buffer, count, IntPtr.Zero, ov),
            out read, out error, timeout, ct, what);
    }

    private enum Outcome
    {
        Completed,
        Cancelled,
        TimedOut
    }

    private static bool Run(SafeFileHandle handle, long offset, Func<IntPtr, bool> start, out int transferred, out int error,
        TimeSpan timeout, CancellationToken ct, string what)
    {
        transferred = 0;
        error = 0;
        ct.ThrowIfCancellationRequested();
        var ov = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
        ManualResetEvent done;
        try
        {
            done = new ManualResetEvent(false);
        }
        catch
        {
            Marshal.FreeHGlobal(ov);
            throw;
        }

        var pending = false;   // true while the driver may still own the OVERLAPPED block, the event and the caller's buffers
        var abandoned = false; // true once the request has been given up on: nothing may be freed here after that
        try
        {
            Marshal.StructureToPtr(new NativeOverlapped
            {
                OffsetLow = unchecked((int)(offset & 0xFFFFFFFF)),
                OffsetHigh = unchecked((int)(offset >> 32)),
                EventHandle = done.SafeWaitHandle.DangerousGetHandle()
            }, ov, false);

            if (!start(ov))
            {
                error = Marshal.GetLastWin32Error();
                if (error != ERROR_IO_PENDING) return false;
                pending = true;

                var outcome = Wait(done, timeout, ct);
                if (outcome != Outcome.Completed)
                {
                    IndexLog.Write(what + ": " + (outcome == Outcome.Cancelled ? "cancelled" : "no answer after " + timeout.TotalSeconds.ToString("N0") + " s") + ", CancelIoEx");
                    if (!CancelAndConfirm(handle, ov, done))
                    {
                        abandoned = true;
                        Abandon(handle, ov, done, what);
                        throw new VolumeIoAbandonedException(what + " did not return, even after being cancelled. The device is not responding.");
                    }
                    pending = false; // confirmed back: from here on the memory is ours again
                    if (outcome == Outcome.Cancelled) throw new OperationCanceledException(ct);
                    throw new VolumeIoTimeoutException(what + " did not answer within " + timeout.TotalSeconds.ToString("N0") + " seconds. The device is not responding.");
                }
                pending = false;
            }

            if (!GetOverlappedResult(handle, ov, out transferred, false))
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }
            error = 0;
            return true;
        }
        catch (Exception ex) when (pending && !abandoned)
        {
            // Something threw while the request was still the driver's (the wait itself, a logging failure, anything).
            // Get the request back before a single byte is freed; if it will not come back, keep everything.
            if (!CancelAndConfirm(handle, ov, done))
            {
                abandoned = true;
                Abandon(handle, ov, done, what);
                throw new VolumeIoAbandonedException(what + " was interrupted and did not return after being cancelled. The device is not responding.", ex);
            }
            throw;
        }
        finally
        {
            if (!abandoned)
            {
                Marshal.FreeHGlobal(ov);
                done.Dispose();
            }
        }
    }

    /// <summary>
    /// Waits for the request on its own event, polling the token and the clock. The token's WaitHandle is never
    /// touched: it throws ObjectDisposedException once the token's source has been disposed, and an exception here
    /// while the request is pending is exactly what must not happen.
    /// </summary>
    private static Outcome Wait(WaitHandle done, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)Math.Min(timeout.TotalMilliseconds, long.MaxValue / 4);
        while (true)
        {
            if (done.WaitOne(PollMilliseconds)) return Outcome.Completed;
            if (ct.IsCancellationRequested) return Outcome.Cancelled;
            if (Environment.TickCount64 >= deadline) return Outcome.TimedOut;
        }
    }

    /// <summary>CancelIoEx, then a bounded wait for the completion that proves the driver has let go.</summary>
    private static bool CancelAndConfirm(SafeFileHandle handle, IntPtr ov, WaitHandle done)
    {
        try
        {
            CancelIoEx(handle, ov);
        }
        catch
        {
            // A handle closed under us: closing it cancels its requests too. Either way, only completion counts.
        }
        try
        {
            return done.WaitOne(CancelGrace);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Gives up on a request the driver will not return. The OVERLAPPED block and its event stay allocated, and an
    /// extra reference keeps the caller's <c>using</c> from closing the handle on the indexing thread (a close sends a
    /// cleanup request into the same stuck driver). A background thread waits for the completion, however long it
    /// takes, and only then frees the block and drops the reference, which closes the handle there.
    /// </summary>
    private static void Abandon(SafeFileHandle handle, IntPtr ov, ManualResetEvent done, string what)
    {
        Interlocked.Increment(ref _abandoned);
        IndexLog.Write(what + ": the driver ignored CancelIoEx; the request is abandoned and its handle will be closed in the background");
        var addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
        }
        catch
        {
            addedRef = false;
        }
        try
        {
            var closer = new Thread(() =>
            {
                try
                {
                    done.WaitOne();
                    Marshal.FreeHGlobal(ov);
                    done.Dispose();
                    IndexLog.Write(what + ": the abandoned request finally came back; its handle is closed");
                }
                catch
                {
                }
                finally
                {
                    if (addedRef)
                    {
                        try
                        {
                            handle.DangerousRelease();
                        }
                        catch
                        {
                        }
                    }
                }
            })
            {
                IsBackground = true,
                Name = "DeviceAdvisor abandoned volume request"
            };
            closer.Start();
        }
        catch
        {
            // No thread: the block, the event and the handle simply stay with the process.
        }
    }
}

/// <summary>
/// Volumes that stopped answering. Once a volume request has timed out or been abandoned, or a build has gone silent
/// on it, nothing issues volume I/O to that drive again until the user explicitly rebuilds it: no journal polling,
/// no reopening, no directory walks. Otherwise every poll would stall and leak again.
/// </summary>
public static class VolumeHealth
{
    private static readonly Dictionary<string, string> Dead = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The drive a root lives on, <c>E:</c> for <c>E:\</c> or <c>E:\Photos</c>, the share for a UNC path.</summary>
    public static string KeyFor(string root)
    {
        try
        {
            var drive = Path.GetPathRoot(root);
            if (!string.IsNullOrEmpty(drive)) return drive.TrimEnd('\\', '/').ToUpperInvariant();
        }
        catch
        {
        }
        return root.TrimEnd('\\', '/').ToUpperInvariant();
    }

    public static void MarkDead(string root, string reason)
    {
        var key = KeyFor(root);
        lock (Dead)
        {
            if (Dead.ContainsKey(key)) return;
            Dead[key] = reason;
        }
        IndexLog.Write(key + ": marked as not responding (" + reason + "); no more I/O until it is rebuilt");
    }

    public static bool IsDead(string root, out string reason)
    {
        lock (Dead)
        {
            if (Dead.TryGetValue(KeyFor(root), out var r))
            {
                reason = r;
                return true;
            }
        }
        reason = "";
        return false;
    }

    public static bool IsDead(string root) => IsDead(root, out _);

    /// <summary>An explicit rebuild: the user has reconnected the drive and wants it tried again.</summary>
    public static void Revive(string root)
    {
        var key = KeyFor(root);
        bool removed;
        lock (Dead) removed = Dead.Remove(key);
        if (removed) IndexLog.Write(key + ": revived for a rebuild");
    }

    public static IReadOnlyList<(string drive, string reason)> All
    {
        get
        {
            lock (Dead) return Dead.Select(kv => (kv.Key, kv.Value)).ToList();
        }
    }

    /// <summary>
    /// What the user is told about a dead drive, in terms that fit it: a removable or external drive can be
    /// reconnected; an internal disk that stops answering is more likely failing. The drive type is a local lookup.
    /// </summary>
    public static string Describe(string root, string reason)
    {
        var key = KeyFor(root);
        var type = DriveType.Unknown;
        try
        {
            if (key.Length == 2 && key[1] == ':') type = new DriveInfo(key + "\\").DriveType;
        }
        catch
        {
        }
        return type == DriveType.Fixed
            ? key + " is not responding (" + reason + "). The disk may be failing: check its health on the Storage page, then choose Rebuild index to try again."
            : key + " stopped responding (" + reason + "). Reconnect it, then choose Rebuild index to try again.";
    }
}

/// <summary>
/// What the file index is doing (which volume, which phase, how long it took). It used to keep its own
/// <c>index.log</c> with a rotation of its own; it now forwards to the diagnostic log beside the exe (category
/// <c>index</c>), so a freeze reads in context with everything else. It never throws.
/// </summary>
public static class IndexLog
{
    public static void Write(string message) => Log.Info("index", message ?? "");
}
