using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>Live process snapshot with a short CPU sample, owner, publisher and Authenticode signature state.</summary>
public static class ProcessService
{
    private static readonly Dictionary<string, (string text, bool signed)> SignatureCache = new(StringComparer.OrdinalIgnoreCase);

    public static List<ProcessItem> Snapshot(int sampleMilliseconds = 700)
    {
        var cores = Environment.ProcessorCount;
        var first = new Dictionary<int, (Process p, TimeSpan cpu)>();
        foreach (var p in Process.GetProcesses())
        {
            try { first[p.Id] = (p, p.TotalProcessorTime); }
            catch { first[p.Id] = (p, TimeSpan.Zero); }
        }
        var sw = Stopwatch.StartNew();
        Thread.Sleep(sampleMilliseconds);
        var elapsed = sw.Elapsed;

        var wmi = Wmi.Query("SELECT ProcessId, ParentProcessId, CommandLine, ExecutablePath FROM Win32_Process")
            .ToDictionary(o => Wmi.Int(o, "ProcessId"), o => o);

        var list = new List<ProcessItem>();
        foreach (var (pid, (p, cpu0)) in first)
        {
            var item = new ProcessItem { Pid = pid, Name = p.ProcessName + ".exe" };
            try
            {
                var cpu1 = p.TotalProcessorTime;
                item.CpuPercent = Math.Max(0, Math.Min(100, 100.0 * (cpu1 - cpu0).TotalMilliseconds / (elapsed.TotalMilliseconds * cores)));
            }
            catch { }
            try { item.WorkingSet = p.WorkingSet64; item.PrivateBytes = p.PrivateMemorySize64; } catch { }
            try { item.Threads = p.Threads.Count; } catch { }
            try { item.Handles = p.HandleCount; } catch { }
            try { item.Started = p.StartTime; } catch { }
            try { item.WindowTitle = p.MainWindowTitle; } catch { }
            try { item.Priority = p.PriorityClass.ToString(); } catch { }
            try { item.Path = p.MainModule?.FileName ?? ""; } catch { }
            if (wmi.TryGetValue(pid, out var w))
            {
                item.ParentPid = Wmi.Int(w, "ParentProcessId");
                item.CommandLine = Wmi.Str(w, "CommandLine");
                if (item.Path.Length == 0) item.Path = Wmi.Str(w, "ExecutablePath");
            }
            if (pid == 0) item.Name = "System Idle Process";
            else if (pid == 4) item.Name = "System";
            item.User = Owner(pid);
            if (item.Path.Length > 0)
            {
                try
                {
                    var v = FileVersionInfo.GetVersionInfo(item.Path);
                    item.Description = v.FileDescription ?? "";
                    item.Company = v.CompanyName ?? "";
                }
                catch { }
                var (text, signed) = Signature(item.Path);
                item.Signature = text;
                item.IsSigned = signed;
            }
            else if (pid is 0 or 4)
            {
                item.Signature = "Windows kernel";
                item.IsSigned = true;
                item.IsProtected = true;
            }
            else
            {
                item.Signature = "Not accessible";
                item.IsProtected = true;
            }
            list.Add(item);
            try { p.Dispose(); } catch { }
        }
        return list.OrderByDescending(i => i.CpuPercent).ThenByDescending(i => i.WorkingSet).ToList();
    }

    // ------------------------------------------------------------------ owner
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static string Owner(int pid)
    {
        if (pid <= 4) return "SYSTEM";
        var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process == IntPtr.Zero) return "";
        try
        {
            if (!OpenProcessToken(process, 0x0008, out var token)) return ""; // TOKEN_QUERY
            try
            {
                using var identity = new WindowsIdentity(token);
                var name = identity.Name;
                var slash = name.IndexOf('\\');
                if (slash > 0 && name.StartsWith(Environment.MachineName + "\\", StringComparison.OrdinalIgnoreCase)) return name.Substring(slash + 1);
                return name;
            }
            finally
            {
                CloseHandle(token);
            }
        }
        catch
        {
            return "";
        }
        finally
        {
            CloseHandle(process);
        }
    }

    // ------------------------------------------------------------------ signature (WinVerifyTrust)
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref WINTRUST_DATA data);

    private static readonly Guid ActionGenericVerify = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    public static (string text, bool signed) Signature(string path)
    {
        lock (SignatureCache)
            if (SignatureCache.TryGetValue(path, out var cached)) return cached;

        (string, bool) result;
        try
        {
            if (!File.Exists(path)) result = ("File not found", false);
            else
            {
                var status = Verify(path);
                string subject = "";
                try
                {
                    using var signed = X509Certificate.CreateFromSignedFile(path);
                    using var cert = new X509Certificate2(signed);
                    subject = cert.GetNameInfo(X509NameType.SimpleName, false);
                }
                catch { }
                result = status switch
                {
                    0 => ("Signed" + (subject.Length > 0 ? ": " + subject : ""), true),
                    unchecked((int)0x800B0100) => ("Unsigned", false), // TRUST_E_NOSIGNATURE
                    unchecked((int)0x800B0109) => ("Signed, untrusted root" + (subject.Length > 0 ? ": " + subject : ""), false),
                    unchecked((int)0x80096010) => ("Signature invalid (file modified)", false), // TRUST_E_BAD_DIGEST
                    unchecked((int)0x800B0101) => ("Signed, certificate expired" + (subject.Length > 0 ? ": " + subject : ""), false),
                    _ => ((subject.Length > 0 ? "Signed by " + subject + ", " : "") + "trust error 0x" + ((uint)status).ToString("X8"), false)
                };
            }
        }
        catch (Exception ex)
        {
            result = ("Could not verify: " + ex.Message, false);
        }
        lock (SignatureCache) SignatureCache[path] = result;
        return result;
    }

    private static int Verify(string path)
    {
        var fileInfo = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = path };
        var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, pFile, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2, // WTD_UI_NONE
                fdwRevocationChecks = 0,
                dwUnionChoice = 1, // WTD_CHOICE_FILE
                pFile = pFile,
                dwStateAction = 1, // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x00000010 | 0x00000080 // WTD_REVOCATION_CHECK_NONE-ish (cache only) | WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            var rc = WinVerifyTrust(IntPtr.Zero, ActionGenericVerify, ref data);
            data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ActionGenericVerify, ref data);
            return rc;
        }
        finally
        {
            Marshal.FreeHGlobal(pFile);
        }
    }

    // ------------------------------------------------------------------ actions
    public static ActionResult Kill(int pid, bool tree)
    {
        // Guard here, in the shared kill path, so no caller (a blade, a future feature) can end a process whose
        // loss bugchecks Windows. pid <= 4 is the kernel; the named critical set is csrss/lsass/services/winlogon…
        if (pid <= 4) return ActionResult.Failure("System processes (PID " + pid + ") cannot be ended.");
        if (pid == Environment.ProcessId) return ActionResult.Failure("Device Advisor cannot end itself.");
        try
        {
            using var probe = Process.GetProcessById(pid);
            if (Apps.Lockers.IsCriticalProcess(pid, probe.ProcessName))
                return ActionResult.Failure(probe.ProcessName + " is a critical Windows process and cannot be ended — doing so would crash the system.");
        }
        catch (ArgumentException)
        {
            return ActionResult.Failure("The process has already exited.");
        }
        catch
        {
        }
        try
        {
            using var p = Process.GetProcessById(pid);
            var name = p.ProcessName;
            p.Kill(tree);
            p.WaitForExit(5000);
            return ActionResult.Success($"{name} (PID {pid}) was ended" + (tree ? " together with its child processes." : "."));
        }
        catch (ArgumentException)
        {
            return ActionResult.Failure("The process has already exited.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult SetPriority(int pid, string priority)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            p.PriorityClass = priority switch
            {
                "Realtime" => ProcessPriorityClass.RealTime,
                "High" => ProcessPriorityClass.High,
                "Above normal" => ProcessPriorityClass.AboveNormal,
                "Below normal" => ProcessPriorityClass.BelowNormal,
                "Low" => ProcessPriorityClass.Idle,
                _ => ProcessPriorityClass.Normal
            };
            return ActionResult.Success($"Priority of {p.ProcessName} set to {priority}.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static string? Sha256(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }
}
