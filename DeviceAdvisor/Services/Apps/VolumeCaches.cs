using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// Windows' own disk-cleanup handlers, the ones cleanmgr.exe drives. Each sub-key of
/// <c>HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches</c> names a COM object that knows how to
/// size and purge one cache. Using them is how the component store and the update cache get cleaned safely —
/// nothing here ever hand-deletes under WinSxS.
/// </summary>
public static class VolumeCaches
{
    public const string RegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches";

    // The out strings are LPWSTRs the handler allocates. They are read with PtrToStringUni and deliberately not
    // freed: a handler that hands back memory the shell did not allocate with CoTaskMemAlloc would take the
    // process down with it, and a few bytes per handler per scan is the cheaper trade.
    [ComImport, Guid("8FCE5227-04DA-11d1-A004-00805F8ABE06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEmptyVolumeCache
    {
        [PreserveSig] int Initialize(IntPtr hkRegKey, [MarshalAs(UnmanagedType.LPWStr)] string pcwszVolume,
            out IntPtr ppwszDisplayName, out IntPtr ppwszDescription, out uint pdwFlags);

        [PreserveSig] int GetSpaceUsed(out long pdwlSpaceUsed, [MarshalAs(UnmanagedType.Interface)] IEmptyVolumeCacheCallBack picb);
        [PreserveSig] int Purge(long dwlSpaceToFree, [MarshalAs(UnmanagedType.Interface)] IEmptyVolumeCacheCallBack picb);
        [PreserveSig] int ShowProperties(IntPtr hwnd);
        [PreserveSig] int Deactivate(out uint pdwFlags);
    }

    /// <summary>
    /// The progress sink the cleanup manager normally supplies. It is not optional in practice: several in-box
    /// handlers call it without checking for null, so passing nothing takes the process down. Returning E_ABORT is
    /// also the documented way to stop a handler that is taking too long.
    /// </summary>
    [ComImport, Guid("6E793361-73C6-11D0-8469-00AA00442901"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEmptyVolumeCacheCallBack
    {
        [PreserveSig] int ScanProgress(long dwlSpaceUsed, uint dwFlags, [MarshalAs(UnmanagedType.LPWStr)] string pcwszStatus);
        [PreserveSig] int PurgeProgress(long dwlSpaceFreed, long dwlSpaceToFree, uint dwFlags, [MarshalAs(UnmanagedType.LPWStr)] string pcwszStatus);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class ProgressSink : IEmptyVolumeCacheCallBack
    {
        private const int E_ABORT = unchecked((int)0x80004004);
        private readonly DateTime _deadline;

        public ProgressSink(TimeSpan budget)
        {
            _deadline = DateTime.UtcNow + budget;
        }

        public int ScanProgress(long dwlSpaceUsed, uint dwFlags, string pcwszStatus) => DateTime.UtcNow > _deadline ? E_ABORT : 0;

        public int PurgeProgress(long dwlSpaceFreed, long dwlSpaceToFree, uint dwFlags, string pcwszStatus) => DateTime.UtcNow > _deadline ? E_ABORT : 0;
    }

    [ComImport, Guid("626F8B24-364F-4aa0-AAE3-351557FE9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEmptyVolumeCache2
    {
        // IEmptyVolumeCache, re-declared so the vtable order is right.
        [PreserveSig] int Initialize(IntPtr hkRegKey, [MarshalAs(UnmanagedType.LPWStr)] string pcwszVolume,
            out IntPtr ppwszDisplayName, out IntPtr ppwszDescription, out uint pdwFlags);

        [PreserveSig] int GetSpaceUsed(out long pdwlSpaceUsed, [MarshalAs(UnmanagedType.Interface)] IEmptyVolumeCacheCallBack picb);
        [PreserveSig] int Purge(long dwlSpaceToFree, [MarshalAs(UnmanagedType.Interface)] IEmptyVolumeCacheCallBack picb);
        [PreserveSig] int ShowProperties(IntPtr hwnd);
        [PreserveSig] int Deactivate(out uint pdwFlags);

        [PreserveSig] int InitializeEx(IntPtr hkRegKey, [MarshalAs(UnmanagedType.LPWStr)] string pcwszVolume,
            [MarshalAs(UnmanagedType.LPWStr)] string pcwszKeyName, out IntPtr ppwszDisplayName,
            out IntPtr ppwszDescription, out IntPtr ppwszBtnText, out uint pdwFlags);
    }


    /// <summary>One registered handler, as read from the registry (no COM yet).</summary>
    public sealed class Handler
    {
        public string Key { get; init; } = "";
        public string Clsid { get; init; } = "";
        public string DisplayName { get; set; } = "";
        public string Description { get; set; } = "";
        public long SpaceUsed { get; set; } = -1;
        public string? Problem { get; set; }
        public bool Sized => SpaceUsed >= 0;
    }

    /// <summary>Every handler registered on this device.</summary>
    public static List<Handler> Enumerate()
    {
        var list = new List<Handler>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(RegistryPath, false);
            if (root is null) return list;
            foreach (var name in root.GetSubKeyNames())
            {
                try
                {
                    using var sub = root.OpenSubKey(name, false);
                    var clsid = sub?.GetValue(null) as string ?? sub?.GetValue("CLSID") as string ?? "";
                    list.Add(new Handler
                    {
                        Key = name,
                        Clsid = clsid,
                        DisplayName = ResolveResource(sub?.GetValue("DisplayName") as string) ?? name,
                        Description = ResolveResource(sub?.GetValue("Description") as string) ?? ""
                    });
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return list.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Display strings are @dll,-id resource references; show the raw value rather than a wrong guess.</summary>
    private static string? ResolveResource(string? value) =>
        value is null ? null : value.StartsWith('@') ? null : value;

    /// <summary>
    /// Asks one handler how much it is holding. The call is made in a short-lived child copy of Device Advisor:
    /// these are in-box COM servers of wildly different vintages, several of them fault outright when they are
    /// driven by anything other than cleanmgr.exe, and a faulting handler must not take the app down with it.
    /// </summary>
    public static Handler Size(Handler handler, string volume, TimeSpan budget)
    {
        if (handler.Clsid.Length == 0)
        {
            handler.Problem = "No CLSID registered.";
            return handler;
        }
        var (size, error) = RunChild("size", handler.Key, volume, budget);
        handler.SpaceUsed = size;
        handler.Problem = error;
        return handler;
    }

    /// <summary>Runs a handler's Purge, in the same isolated child. Administrator rights are required for most of them.</summary>
    public static ActionResult Purge(Handler handler, string volume, TimeSpan budget)
    {
        if (handler.Clsid.Length == 0) return ActionResult.Failure("No CLSID registered for " + handler.Key + ".");
        var before = handler.SpaceUsed;
        var (size, error) = RunChild("purge", handler.Key, volume, budget);
        var freed = before > 0 ? before : Math.Max(0, size);
        ActionLog.Write("app-clean", "volumecache-purge", handler.Key, freed, error ?? "ok");
        return error is null
            ? ActionResult.Success(handler.DisplayName + ": " + (freed > 0 ? Fmt.Bytes(freed) + " reclaimed." : "nothing left to clean."))
            : ActionResult.Failure(handler.DisplayName + ": " + error);
    }

    /// <summary>
    /// Runs the helper and writes its result to the diagnostic log (the helper itself logs nothing): every purge and
    /// every failure at Info, a plain sizing at Debug.
    /// </summary>
    private static (long size, string? error) RunChild(string verb, string key, string volume, TimeSpan budget)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = RunChildCore(verb, key, volume, budget);
        var text = $"--volumecache {verb} {key} on {volume}: " +
                   (result.error ?? (result.size >= 0 ? Fmt.Bytes(result.size) : "no size reported")) +
                   " (" + sw.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s)";
        if (verb == "purge" || result.error is not null) Log.Info("volumecache", text);
        else Log.Debug("volumecache", text);
        return result;
    }

    /// <summary>Runs "DeviceAdvisor.exe --volumecache &lt;verb&gt; &lt;key&gt; &lt;volume&gt;" and reads its one line of output.</summary>
    private static (long size, string? error) RunChildCore(string verb, string key, string volume, TimeSpan budget)
    {
        var exe = Environment.ProcessPath;
        if (exe is null || !System.IO.File.Exists(exe)) return (-1, "The Device Advisor executable could not be located, so the handler cannot be driven safely.");
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            // A GUI-subsystem child has no console of its own, so the answer comes back in a one-line file.
            var answerFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "da-vc-" + Guid.NewGuid().ToString("N")[..10] + ".txt");
            psi.ArgumentList.Add("--volumecache");
            psi.ArgumentList.Add(verb);
            psi.ArgumentList.Add(key);
            psi.ArgumentList.Add(volume);
            psi.ArgumentList.Add(answerFile);

            try
            {
                using var p = System.Diagnostics.Process.Start(psi);
                if (p is null) return (-1, "The isolated handler process could not be started.");
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit((int)Math.Max(1000, budget.TotalMilliseconds)))
                {
                    try { p.Kill(true); } catch { }
                    return (-1, $"{key} was still working after {budget.TotalSeconds:0} s and was stopped so the scan stays responsive.");
                }
                var text = System.IO.File.Exists(answerFile) ? System.IO.File.ReadAllText(answerFile).Trim() : "";
                if (text.Length == 0) text = (stdout.GetAwaiter().GetResult() + "\n" + stderr.GetAwaiter().GetResult()).Trim();
                var line = text.Split('\n').Select(l => l.Trim())
                    .FirstOrDefault(l => l.StartsWith("SIZE=", StringComparison.Ordinal) || l.StartsWith("ERROR=", StringComparison.Ordinal));
                if (line is not null && line.StartsWith("SIZE=", StringComparison.Ordinal) && long.TryParse(line[5..], out var bytes)) return (bytes, null);
                if (line is not null && line.StartsWith("ERROR=", StringComparison.Ordinal)) return (-1, line[6..]);
                if (p.ExitCode != 0)
                    return (-1, $"The \"{key}\" handler faulted when it was driven (exit 0x{(uint)p.ExitCode:X8}); it expects Windows' own Disk Cleanup as its caller. Nothing was changed.");
                return (-1, "The handler returned nothing that could be read.");
            }
            finally
            {
                try
                {
                    if (System.IO.File.Exists(answerFile)) System.IO.File.Delete(answerFile);
                }
                catch
                {
                }
            }
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    /// <summary>
    /// The child half of <see cref="RunChild"/>: drives one handler in this process and prints one line. Never
    /// called from the UI — <c>--volumecache</c> is an internal switch.
    /// </summary>
    public static int RunIsolated(string verb, string key, string volume, string answerFile)
    {
        void Answer(string line)
        {
            try
            {
                Console.Out.WriteLine(line);
            }
            catch
            {
            }
            try
            {
                if (answerFile.Length > 0) System.IO.File.WriteAllText(answerFile, line);
            }
            catch
            {
            }
        }

        var handler = Enumerate().FirstOrDefault(h => string.Equals(h.Key, key, StringComparison.OrdinalIgnoreCase));
        if (handler is null)
        {
            Answer("ERROR=Windows does not register a \"" + key + "\" cleanup handler on this device.");
            return 1;
        }
        var budget = TimeSpan.FromMinutes(verb == "purge" ? 30 : 2);
        var done = new ManualResetEventSlim(false);
        var worker = new Thread(() =>
        {
            try
            {
                Drive(handler, volume.Length > 0 ? volume : (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\", verb == "purge", budget);
            }
            catch (Exception ex)
            {
                handler.Problem = ex.Message;
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = true
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        if (!done.Wait(budget))
        {
            // A handler that never came back has not reported a size of zero — it has reported nothing.
            Answer($"ERROR=The \"{key}\" handler was still working after {budget.TotalMinutes:0} minutes and was abandoned. Nothing was changed.");
            return 1;
        }

        if (handler.Problem is not null && !handler.Sized)
        {
            Answer("ERROR=" + handler.Problem.Replace('\r', ' ').Replace('\n', ' '));
            return 1;
        }
        Answer("SIZE=" + Math.Max(0, handler.SpaceUsed));
        return 0;
    }

    /// <summary>
    /// EVCF_REMOVEFROMLIST: the handler has decided it has nothing to offer on this volume and asks to be taken
    /// off the list. Sizing or purging it anyway is exactly what Disk Cleanup does not do.
    /// </summary>
    private const uint EVCF_REMOVEFROMLIST = 0x0004;

    private static bool Removed(Handler handler, uint flags)
    {
        if ((flags & EVCF_REMOVEFROMLIST) == 0) return false;
        handler.Problem = "This handler asked to be removed from the list on this volume, so it was not used.";
        return true;
    }

    private static void Drive(Handler handler, string volume, bool purge, TimeSpan budget)
    {
        object? instance = null;
        var sink = new ProgressSink(budget);
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid(handler.Clsid), false);
            if (type is null)
            {
                handler.Problem = "The handler's COM class is not registered.";
                return;
            }
            instance = Activator.CreateInstance(type);
            if (instance is null)
            {
                handler.Problem = "The handler could not be created.";
                return;
            }

            using var key = Registry.LocalMachine.OpenSubKey(RegistryPath + "\\" + handler.Key, false);
            var hkey = key?.Handle.DangerousGetHandle() ?? IntPtr.Zero;
            uint flags;
            int hr;

            if (instance is IEmptyVolumeCache2 two)
            {
                hr = two.InitializeEx(hkey, volume, handler.Key, out _, out _, out _, out flags);
                if (hr < 0)
                {
                    handler.Problem = "InitializeEx returned 0x" + hr.ToString("X8");
                    return;
                }
                if (Removed(handler, flags)) return;
                hr = two.GetSpaceUsed(out var used, sink);
                handler.SpaceUsed = hr >= 0 ? used : -1;
                if (hr < 0) handler.Problem = "GetSpaceUsed returned 0x" + hr.ToString("X8");
                if (purge && hr >= 0)
                {
                    var ph = two.Purge(used > 0 ? used : -1, sink);
                    if (ph < 0) handler.Problem = "Purge returned 0x" + ph.ToString("X8");
                    two.Deactivate(out _);
                }
                return;
            }

            if (instance is IEmptyVolumeCache one)
            {
                hr = one.Initialize(hkey, volume, out _, out _, out flags);
                if (hr < 0)
                {
                    handler.Problem = "Initialize returned 0x" + hr.ToString("X8");
                    return;
                }
                if (Removed(handler, flags)) return;
                hr = one.GetSpaceUsed(out var used, sink);
                handler.SpaceUsed = hr >= 0 ? used : -1;
                if (hr < 0) handler.Problem = "GetSpaceUsed returned 0x" + hr.ToString("X8");
                if (purge && hr >= 0)
                {
                    var ph = one.Purge(used > 0 ? used : -1, sink);
                    if (ph < 0) handler.Problem = "Purge returned 0x" + ph.ToString("X8");
                    one.Deactivate(out _);
                }
                return;
            }

            handler.Problem = "The handler does not implement IEmptyVolumeCache.";
        }
        catch (Exception ex)
        {
            handler.Problem = ex.Message;
        }
        finally
        {
            if (instance is not null)
            {
                try { Marshal.ReleaseComObject(instance); } catch { }
            }
        }
    }

}
