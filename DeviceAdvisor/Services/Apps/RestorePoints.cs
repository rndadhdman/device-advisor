using System.Runtime.InteropServices;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// System Restore checkpoints around a destructive run. Uses <c>SRSetRestorePointW</c> from srclient.dll with a
/// BEGIN_SYSTEM_CHANGE / END_SYSTEM_CHANGE pair, falls back to <c>Checkpoint-Computer</c>, and reports the
/// 24-hour creation-frequency throttle honestly instead of pretending a point was made.
/// </summary>
public static class RestorePoints
{
    private const int BEGIN_SYSTEM_CHANGE = 100;
    private const int END_SYSTEM_CHANGE = 101;
    private const int MODIFY_SETTINGS = 12;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RESTOREPOINTINFO
    {
        public int dwEventType;
        public int dwRestorePtType;
        public long llSequenceNumber;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szDescription;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STATEMGRSTATUS
    {
        public uint nStatus;
        public long llSequenceNumber;
    }

    [DllImport("srclient.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SRSetRestorePointW(ref RESTOREPOINTINFO pRestorePtSpec, out STATEMGRSTATUS pSMgrStatus);

    public sealed record Result(bool Created, string Message, long Sequence = 0);

    /// <summary>The newest restore point Windows knows about, or null when there is none / it cannot be read.</summary>
    public static DateTime? Newest()
    {
        try
        {
            foreach (var o in Wmi.Query("SELECT CreationTime FROM SystemRestore", @"root\default")
                         .Select(o => Wmi.Str(o, "CreationTime"))
                         .Where(s => s.Length >= 14)
                         .OrderByDescending(s => s))
            {
                if (DateTime.TryParseExact(o.Substring(0, 14), "yyyyMMddHHmmss", null, System.Globalization.DateTimeStyles.None, out var d))
                    return d;
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>
    /// Windows refuses a second restore point within <c>SystemRestorePointCreationFrequency</c> minutes
    /// (1440 by default). Returns the reason when a new point would be silently skipped.
    /// </summary>
    public static string? ThrottleReason()
    {
        var frequency = Microsoft.Win32.Registry.GetValue(
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "SystemRestorePointCreationFrequency", null);
        var minutes = frequency is int i ? i : 1440;
        if (minutes <= 0) return null;
        var newest = Newest();
        if (newest is null) return null;
        var age = DateTime.Now - newest.Value;
        if (age.TotalMinutes >= minutes) return null;
        return $"Windows keeps one restore point per {minutes} minutes and the last one was made {Fmt.DateTime(newest)} " +
               $"({(int)age.TotalMinutes} minutes ago), so no new point was created.";
    }

    /// <summary>Creates a restore point, or explains why it did not. Needs administrator rights.</summary>
    public static Result Create(string description)
    {
        if (!Elevation.IsElevated())
            return new Result(false, "A restore point needs administrator rights. Restart Device Advisor as administrator to create one.");

        var throttled = ThrottleReason();
        if (throttled is not null)
        {
            ActionLog.Write("system", "restore-point", description, 0, "throttled");
            return new Result(false, throttled);
        }

        try
        {
            var info = new RESTOREPOINTINFO
            {
                dwEventType = BEGIN_SYSTEM_CHANGE,
                dwRestorePtType = MODIFY_SETTINGS,
                llSequenceNumber = 0,
                szDescription = Trim(description)
            };
            if (SRSetRestorePointW(ref info, out var status) && status.nStatus == 0)
            {
                var sequence = status.llSequenceNumber;
                var end = new RESTOREPOINTINFO
                {
                    dwEventType = END_SYSTEM_CHANGE,
                    dwRestorePtType = MODIFY_SETTINGS,
                    llSequenceNumber = sequence,
                    szDescription = Trim(description)
                };
                SRSetRestorePointW(ref end, out _);
                ActionLog.Write("system", "restore-point", description, 0, "created #" + sequence);
                return new Result(true, $"Restore point \"{description}\" created (sequence {sequence}).", sequence);
            }
            var code = status.nStatus;
            var reason = code switch
            {
                1058 => "System Protection is turned off for this device.",
                0 => "Windows accepted the request but reported no restore point.",
                _ => "Windows reported status " + code + "."
            };
            var fallback = Fallback(description);
            return fallback.Created ? fallback : new Result(false, "SRSetRestorePoint: " + reason + " " + fallback.Message);
        }
        catch (Exception ex)
        {
            var fallback = Fallback(description);
            return fallback.Created ? fallback : new Result(false, "SRSetRestorePoint failed (" + ex.Message + "). " + fallback.Message);
        }
    }

    private static Result Fallback(string description)
    {
        try
        {
            // Deadlock-safe on any thread, because RunAsync never resumes on the caller's context (every await in it uses
            // ConfigureAwait(false); the self-test checks it). It still blocks the calling thread for up to 180 s, which is
            // why the Disk Cleaner page now reaches it from a pool thread: it runs CleanAsync under Task.Run.
            var r = ManagementService.RunAsync("powershell.exe",
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Checkpoint-Computer -Description '" +
                description.Replace("'", "''") + "' -RestorePointType MODIFY_SETTINGS\"", 180).GetAwaiter().GetResult();
            if (r.Ok)
            {
                ActionLog.Write("system", "restore-point", description, 0, "created (Checkpoint-Computer)");
                return new Result(true, "Restore point \"" + description + "\" created with Checkpoint-Computer.");
            }
            return new Result(false, "Checkpoint-Computer also failed: " + r.Message);
        }
        catch (Exception ex)
        {
            return new Result(false, "Checkpoint-Computer also failed: " + ex.Message);
        }
    }

    private static string Trim(string s) => s.Length <= 255 ? s : s.Substring(0, 255);

    /// <summary>One line for the settings drawer and the blade: whether a point can be made right now.</summary>
    public static string StatusLine()
    {
        if (!Elevation.IsElevated()) return "Needs administrator rights.";
        var throttle = ThrottleReason();
        if (throttle is not null) return throttle;
        var newest = Newest();
        return newest is null ? "No restore point found; one will be created." : "Last restore point " + Fmt.DateTime(newest) + "; a new one can be created.";
    }
}
