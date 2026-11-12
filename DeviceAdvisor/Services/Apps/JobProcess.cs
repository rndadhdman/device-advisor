using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// Starts a process inside a Windows job object and waits until the whole process tree has finished, not just the
/// process it started. Many uninstallers copy themselves to %TEMP%, start the copy and exit at once (NSIS, Inno Setup,
/// Squirrel), so waiting on the first process alone reports "done" while the real work has not begun. The process is
/// created suspended, put in the job, then resumed, so not even its first child can start outside the job.
/// </summary>
/// <remarks>
/// The job is never given KILL_ON_JOB_CLOSE: when Device Advisor stops waiting (the time limit, or the app closing),
/// the uninstaller carries on by itself. Killing an uninstaller halfway is how applications end up half-removed.
/// The process is started with CreateProcess, never ShellExecute, so a program that demands administrator rights fails
/// with ERROR_ELEVATION_REQUIRED instead of raising a UAC prompt the user did not ask for.
/// </remarks>
public static class JobProcess
{
    public sealed class Outcome
    {
        public bool Started { get; init; }
        public int? ExitCode { get; set; }
        public bool TimedOut { get; set; }

        /// <summary>How many processes ran in the job altogether, the first one included.</summary>
        public int ProcessesSeen { get; set; }

        /// <summary>True when the first process had exited while others it started were still running.</summary>
        public bool OutlivedByChildren { get; set; }

        public string? Error { get; init; }
        public int Win32Error { get; init; }
        public TimeSpan Elapsed { get; set; }
    }

    /// <summary>
    /// Runs <paramref name="commandLine"/> (with <paramref name="application"/> as the program when given) and waits for
    /// the job to empty, up to <paramref name="timeout"/>. <paramref name="hidden"/> starts console programs without a
    /// window (a .cmd in quiet mode); GUI uninstallers show their own window either way.
    /// </summary>
    public static Outcome Run(string? application, string commandLine, bool hidden, TimeSpan timeout, IProgress<string>? progress = null,
        string? workingDirectory = null)
    {
        var started = DateTime.UtcNow;
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
            return new Outcome { Error = "A job object could not be created: " + new Win32Exception().Message, Win32Error = Marshal.GetLastWin32Error() };

        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        var flags = CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT | (hidden ? CREATE_NO_WINDOW : 0);
        var line = new StringBuilder(commandLine, Math.Max(commandLine.Length + 1, 1024));
        try
        {
            if (!CreateProcessW(application, line, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero,
                    workingDirectory is { Length: > 0 } wd && System.IO.Directory.Exists(wd) ? wd : null, ref si, out var pi))
            {
                var code = Marshal.GetLastWin32Error();
                return new Outcome
                {
                    Win32Error = code,
                    Error = code switch
                    {
                        740 => "This uninstaller asks for administrator rights. Use “Restart as administrator”, then run it again.",
                        2 or 3 => "The uninstaller is not there any more: " + (application ?? commandLine),
                        5 => "Windows refused to start the uninstaller (access denied).",
                        _ => "The uninstaller could not be started: " + new Win32Exception(code).Message
                    }
                };
            }

            try
            {
                if (!AssignProcessToJobObject(job, pi.hProcess))
                {
                    // Still run it: without the job only the first process can be waited for, and the caller's own
                    // check (is the uninstall entry gone?) decides. Better than leaving it suspended for ever.
                    progress?.Report("Could not watch the uninstaller's child processes; waiting for the uninstaller itself.");
                }
                ResumeThread(pi.hThread);

                var deadline = started + timeout;
                var mainExited = false;
                var outcome = new Outcome { Started = true, ProcessesSeen = 1 };
                var lastNote = DateTime.MinValue;
                while (true)
                {
                    if (!mainExited && WaitForSingleObject(pi.hProcess, 0) == WAIT_OBJECT_0)
                    {
                        mainExited = true;
                        if (GetExitCodeProcess(pi.hProcess, out var ec)) outcome.ExitCode = unchecked((int)ec);
                    }

                    var (active, total) = JobCounts(job);
                    if (total > outcome.ProcessesSeen) outcome.ProcessesSeen = total;
                    if (mainExited && active > 0) outcome.OutlivedByChildren = true;
                    // A job that never received the process reports 0 active; then the first process is all there is.
                    var done = total == 0 ? mainExited : active == 0;
                    if (done) break;

                    if (DateTime.UtcNow >= deadline)
                    {
                        outcome.TimedOut = true;
                        break;
                    }
                    if (mainExited && DateTime.UtcNow - lastNote > TimeSpan.FromSeconds(10))
                    {
                        progress?.Report($"The uninstaller handed over to {active} other process(es); waiting for them to finish…");
                        lastNote = DateTime.UtcNow;
                    }
                    Thread.Sleep(250);
                }
                outcome.Elapsed = DateTime.UtcNow - started;
                return outcome;
            }
            finally
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
            }
        }
        finally
        {
            CloseHandle(job);
        }
    }

    private static (int active, int total) JobCounts(IntPtr job)
    {
        if (!QueryInformationJobObject(job, JobObjectBasicAccountingInformation, out var info, Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), out _))
            return (0, 0);
        return ((int)info.ActiveProcesses, (int)info.TotalProcesses);
    }

    // ------------------------------------------------------------------ native
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint WAIT_OBJECT_0 = 0;
    private const int JobObjectBasicAccountingInformation = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
        bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr hJob, int infoClass, out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info, int length, out int returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
