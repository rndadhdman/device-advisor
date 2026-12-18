using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services.Apps;
using Microsoft.Win32.SafeHandles;

namespace DeviceAdvisor.Services.Installer;

/// <summary>
/// Weekly background updating through Task Scheduler, ported from AppDeploy's LocalAutoUpdateManager with these
/// changes: weekly only (a day and a time); the task runs <c>DeviceAdvisor.exe --winget-autoupdate</c> directly; tasks
/// are registered through the Task Scheduler COM API. Two scopes:
/// <list type="bullet">
/// <item>Machine (elevated): task <see cref="MachineTaskName"/> runs as SYSTEM. Everything it uses (settings, last
/// result, logs, the staged exe) is in one folder under the 64-bit Program Files, where a standard user cannot create
/// anything. Device Advisor creates that folder itself, with Administrators as owner and a protected ACL. A folder that
/// is already there is used only when it passes <see cref="CheckFolder"/>; it is never taken over, re-secured or
/// cleaned, and nothing in it is deleted except Device Advisor's own files, by name.</item>
/// <item>User (standard user): task <see cref="UserTaskName"/> runs as that account, with its files in
/// %LocalAppData%\DeviceAdvisor\AutoUpdate.</item>
/// </list>
/// While auto-update is off, the choices (day, time, chosen and excluded apps) stay in apps.json; the machine folder is
/// only created when it is turned on.
/// Test seams, all in-process (never read from the environment, which an elevated process inherits from the user's
/// writable HKCU\Environment): <see cref="InstallerTestMode"/>, set only by --selftest and --screenshots, moves both
/// folders (and the drafts) under one test folder and skips Task Scheduler entirely, <see cref="SourceExeOverride"/> names a stand-in exe to stage, and <see cref="TestTrustee"/>
/// lets the self-test's own account stand in for Administrators in the folder checks.
/// </summary>
public static class AutoUpdateManager
{
    public const string MachineTaskName = "DeviceAdvisor-AutoUpdate-Machine";
    public const string UserTaskPrefix = "DeviceAdvisor-AutoUpdate-User";
    public const string RunVerb = "--winget-autoupdate";
    public const string OffVerb = "--winget-autoupdate-off";
    public const string MachineFolderName = "Device Advisor AutoUpdate";
    public const string StagedExeName = "DeviceAdvisor.exe";
    public const string SettingsName = "autoupdate.json";
    public const string ActionsLogName = "actions.log";
    public const string LogsFolderName = "logs";
    public const string UpToDateMessage = "Auto-update check complete: all tracked applications are up to date.";

    public static readonly string[] Days = { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" };

    private static readonly Regex TimePattern = new(@"\A([01]\d|2[0-3]):[0-5]\d\z", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private static readonly object Gate = new();

    /// <summary>The exe to stage instead of the running one (the self-test's stand-in; the running-image check is skipped for it).</summary>
    internal static string? SourceExeOverride { get; set; }

    /// <summary>The self-test's own account, treated like Administrators by the folder checks so a test folder can pass them.</summary>
    internal static SecurityIdentifier? TestTrustee { get; set; }

    /// <summary>Task Scheduler is never touched: only in the self-test and --screenshots (<see cref="InstallerTestMode"/>).</summary>
    public static bool SkipSchtasks => InstallerTestMode.Active;

    public static bool IsSystem
    {
        get
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return id.IsSystem;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>The self-test's way to exercise the per-user task on an administrator account that is not elevated.</summary>
    internal static bool? LimitedAdminOverride { get; set; }

    /// <summary>
    /// An administrator account running without elevation (Administrators is deny-only in the token). Device Advisor's
    /// manifest asks for the highest rights available, so Windows will not start it unelevated as this account (error
    /// 740). A standard account starts it normally.
    /// </summary>
    public static bool IsLimitedAdmin
    {
        get
        {
            if (LimitedAdminOverride is { } forced) return forced;
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return !new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator) &&
                       id.Claims.Any(c => c.Type == System.Security.Claims.ClaimTypes.DenyOnlySid && c.Value == "S-1-5-32-544");
            }
            catch
            {
                return false;
            }
        }
    }

    public const string LimitedAdminMessage =
        "Your account is an administrator, but Device Advisor is not running as administrator, and Windows will not start it " +
        "from a scheduled task that way (it asks for elevation). Restart Device Advisor as administrator to turn on auto-update for the whole PC.";

    /// <summary>Elevated or SYSTEM: the machine-wide configuration is this process's to change.</summary>
    public static bool CanManageMachine => IsSystem || Elevation.IsElevated();

    public static AutoUpdateScope ActiveScope => CanManageMachine ? AutoUpdateScope.Machine : AutoUpdateScope.User;

    // ------------------------------------------------------------------ where things live
    private static string? TestRoot => InstallerTestMode.Folder;

    /// <summary>%ProgramFiles%\Device Advisor AutoUpdate (64-bit Program Files): settings, last result, logs and the staged exe.</summary>
    public static string MachineFolder => TestRoot is { } t
        ? Path.Combine(t, "ProgramFiles", MachineFolderName)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), MachineFolderName);

    public static string Folder(AutoUpdateScope scope) => scope == AutoUpdateScope.Machine
        ? MachineFolder
        : TestRoot is { } t
            ? Path.Combine(t, "LocalAppData", "DeviceAdvisor", "AutoUpdate")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceAdvisor", "AutoUpdate");

    public static string SettingsFile(AutoUpdateScope scope) => Path.Combine(Folder(scope), SettingsName);
    public static string StagedExe(AutoUpdateScope scope) => Path.Combine(Folder(scope), StagedExeName);
    public static string LogsFolder(AutoUpdateScope scope) => Path.Combine(Folder(scope), LogsFolderName);
    public static string ActionsLog(AutoUpdateScope scope) => Path.Combine(Folder(scope), ActionsLogName);

    /// <summary>
    /// "DeviceAdvisor-AutoUpdate-User-&lt;account SID&gt;": one per account. The SID, not the user name, so a renamed
    /// account still finds its task. It does not stop another account registering the name first (a SID can be looked
    /// up); that only blocks this account's registration, and <see cref="RegistrationFailure"/> says so.
    /// </summary>
    public static string UserTaskName
    {
        get
        {
            string? sid = null;
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                sid = id.User?.Value;
            }
            catch
            {
            }
            return UserTaskPrefix + "-" + (sid ?? "unknown");
        }
    }

    public static string TaskName(AutoUpdateScope scope) => scope == AutoUpdateScope.Machine ? MachineTaskName : UserTaskName;
    public static string ScopeText(AutoUpdateScope scope) => scope == AutoUpdateScope.Machine ? "the whole PC (runs as SYSTEM)" : "your account only";

    // ------------------------------------------------------------------ settings
    /// <summary>The scope's settings: autoupdate.json while auto-update is on, otherwise the choices kept in apps.json.</summary>
    public static AutoUpdateSettings Load(AutoUpdateScope scope) => LoadFile(scope) ?? LoadDraft(scope);

    /// <summary>autoupdate.json, or null when there is none (auto-update is off) or it cannot be read.</summary>
    internal static AutoUpdateSettings? LoadFile(AutoUpdateScope scope)
    {
        try
        {
            var path = SettingsFile(scope);
            if (!File.Exists(path)) return null;
            return Normalise(JsonSerializer.Deserialize<AutoUpdateSettings>(File.ReadAllText(path, Encoding.UTF8), Json));
        }
        catch (Exception ex)
        {
            Log.Warn("app-install", "autoupdate.json could not be read: " + ex.Message);
            return null;
        }
    }

    private static AutoUpdateSettings Normalise(AutoUpdateSettings? s)
    {
        s ??= new AutoUpdateSettings();
        s.Included ??= new List<string>();
        s.Excluded ??= new List<string>();
        if (!Days.Contains(s.Day)) s.Day = "Sunday";
        if (!TimePattern.IsMatch(s.Time ?? "")) s.Time = "12:00";
        s.TaskExe ??= "";
        s.LastRun ??= "";
        s.LastResult ??= "";
        return s;
    }

    private static string DraftKey(AutoUpdateScope scope) => scope == AutoUpdateScope.Machine ? "autoDraftMachine" : "autoDraftUser";

    private static string? DraftFile(AutoUpdateScope scope) => TestRoot is { } t ? Path.Combine(t, "drafts", DraftKey(scope) + ".json") : null;

    /// <summary>The choices kept while auto-update is off (apps.json; a file under the test folder in test mode). Never enabled.</summary>
    internal static AutoUpdateSettings LoadDraft(AutoUpdateScope scope)
    {
        try
        {
            var text = DraftFile(scope) is { } file ? (File.Exists(file) ? File.ReadAllText(file, Encoding.UTF8) : "") : AppSettingsStore.GetString("app-install", DraftKey(scope), "");
            var s = Normalise(text.Length > 0 ? JsonSerializer.Deserialize<AutoUpdateSettings>(text, Json) : null);
            s.Enabled = false;
            s.TaskExe = "";
            return s;
        }
        catch (Exception ex)
        {
            Log.Warn("app-install", "The auto-update choices could not be read: " + ex.Message);
            return Normalise(null);
        }
    }

    internal static void SaveDraft(AutoUpdateScope scope, AutoUpdateSettings s)
    {
        var copy = JsonSerializer.Deserialize<AutoUpdateSettings>(JsonSerializer.Serialize(s, Json), Json)!;
        copy.Enabled = false;
        copy.TaskExe = "";
        var text = JsonSerializer.Serialize(copy, Json);
        if (DraftFile(scope) is { } file)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text, new UTF8Encoding(false));
            return;
        }
        AppSettingsStore.Set("app-install", DraftKey(scope), text);
        AppSettingsStore.Save();
    }

    /// <summary>Writes autoupdate.json. The machine folder must already exist and pass <see cref="CheckFolder"/>.</summary>
    public static void Save(AutoUpdateScope scope, AutoUpdateSettings settings)
    {
        lock (Gate)
        {
            if (scope == AutoUpdateScope.Machine) RequireTrustedFolder(MachineFolder);
            else Directory.CreateDirectory(Folder(scope));
            var path = SettingsFile(scope);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json), new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }
    }

    /// <summary>Saves to autoupdate.json when auto-update is on, to the draft when it is off.</summary>
    private static void Persist(AutoUpdateScope scope, AutoUpdateSettings s)
    {
        if (s.Enabled && File.Exists(SettingsFile(scope))) Save(scope, s);
        else SaveDraft(scope, s);
    }

    public static bool IsActiveFor(AutoUpdateSettings s, string id) =>
        s.Enabled && id.Length > 0 && !Contains(s.Excluded, id) && (s.AllApps || Contains(s.Included, id));

    /// <summary>"On", "On (chosen)", "Excluded" or "Off", for one app's row.</summary>
    public static string Describe(AutoUpdateSettings s, string id)
    {
        if (!s.Enabled) return "Off";
        if (Contains(s.Excluded, id)) return "Excluded";
        if (Contains(s.Included, id)) return "On (chosen)";
        return s.AllApps ? "On" : "Off";
    }

    public static string ScheduleText(AutoUpdateSettings s) => $"weekly on {s.Day} at {s.Time}";

    public static string StatusText(AutoUpdateScope scope, AutoUpdateSettings s) =>
        !s.Enabled ? "Off"
        : (s.AllApps ? "On for every app WinGet can update" + (s.Excluded.Count > 0 ? $", {s.Excluded.Count} excluded" : "")
            : $"On for {s.Included.Count} chosen app(s)") + $", {ScheduleText(s)}, {ScopeText(scope)}";

    /// <summary>The apps a cycle would update: covered, from the winget source, with an update available.</summary>
    public static List<string> PickCandidates(AutoUpdateSettings s, IEnumerable<InstalledPackage> inventory)
    {
        var list = new List<string>();
        if (!s.Enabled) return list;
        foreach (var p in inventory)
        {
            if (!p.UpdateAvailable || !p.FromWinget || !WingetClient.IsValidId(p.Id)) continue;
            if (IsActiveFor(s, p.Id) && !Contains(list, p.Id)) list.Add(p.Id);
        }
        return list;
    }

    // ------------------------------------------------------------------ changes (UI); none of these throws
    /// <summary>Turns auto-update on for every app (<paramref name="ids"/> null) or adds the given apps to the chosen list.</summary>
    public static ActionResult TurnOn(AutoUpdateScope scope, IEnumerable<string>? ids)
    {
        var s = Load(scope);
        if (ids is null)
        {
            s.AllApps = true;
        }
        else
        {
            // Turning it on for chosen apps from off starts a fresh chosen list; while on, the apps are added to it.
            if (!s.Enabled)
            {
                s.AllApps = false;
                s.Included.Clear();
            }
            foreach (var id in ids)
            {
                Remove(s.Excluded, id);
                if (!s.AllApps && !Contains(s.Included, id)) s.Included.Add(id);
            }
        }
        s.Enabled = true;
        return Register(scope, s);
    }

    /// <summary>Takes apps out: excluded when every app is covered, dropped from the chosen list otherwise.</summary>
    public static ActionResult Exclude(AutoUpdateScope scope, IEnumerable<string> ids)
    {
        try
        {
            var s = Load(scope);
            var list = ids.ToList();
            foreach (var id in list)
            {
                Remove(s.Included, id);
                if (s.AllApps && !Contains(s.Excluded, id)) s.Excluded.Add(id);
            }
            if (s.Enabled && !s.AllApps && s.Included.Count == 0)
            {
                var off = TurnOff(scope);
                SaveDraft(scope, s);
                return new ActionResult(off.Ok, "No app is covered any more, so auto-update was turned off. " + off.Message);
            }
            Persist(scope, s);
            return ActionResult.Success($"{list.Count} app(s) taken out of auto-update.");
        }
        catch (Exception ex)
        {
            return Failed("Taking apps out of auto-update", ex);
        }
    }

    /// <summary>Puts excluded apps back under "every app".</summary>
    public static ActionResult Include(AutoUpdateScope scope, IEnumerable<string> ids)
    {
        try
        {
            var s = Load(scope);
            var list = ids.ToList();
            foreach (var id in list) Remove(s.Excluded, id);
            Persist(scope, s);
            return ActionResult.Success($"{list.Count} app(s) no longer excluded.");
        }
        catch (Exception ex)
        {
            return Failed("Including apps again", ex);
        }
    }

    /// <summary>Changes the weekly slot; re-registers the task when auto-update is on.</summary>
    public static ActionResult SetSchedule(AutoUpdateScope scope, string day, string time)
    {
        if (!Days.Contains(day) || !TimePattern.IsMatch(time)) return ActionResult.Failure($"Not a valid day and time: {day} {time}.");
        try
        {
            var s = Load(scope);
            if (s.Day == day && s.Time == time) return ActionResult.Success("The schedule is unchanged.");
            s.Day = day;
            s.Time = time;
            if (!s.Enabled)
            {
                SaveDraft(scope, s);
                return ActionResult.Success($"Schedule saved: {ScheduleText(s)}. Auto-update is off.");
            }
            return Register(scope, s);
        }
        catch (Exception ex)
        {
            return Failed("Changing the schedule", ex);
        }
    }

    /// <summary>
    /// Deletes this scope's task, staged copy and autoupdate.json, and keeps the choices (lists, schedule, last run) in
    /// apps.json. The folder's logs stay.
    /// </summary>
    public static ActionResult TurnOff(AutoUpdateScope scope)
    {
        var notes = new List<string>();
        try
        {
            if (scope == AutoUpdateScope.Machine && !CanManageMachine)
                return ActionResult.Failure("The machine-wide auto-update can only be changed by an elevated Device Advisor.");
            if (DeleteTask(TaskName(scope)) is { } taskError) notes.Add(taskError);
            var s = Load(scope);
            s.Enabled = false;
            s.TaskExe = "";
            SaveDraft(scope, s);
            var dir = Folder(scope);
            if (Directory.Exists(dir))
            {
                if (scope == AutoUpdateScope.Machine && CheckFolder(dir) is { Count: > 0 } problems)
                    notes.Add($"{dir} was left alone: {string.Join("; ", problems)}");
                else
                    foreach (var name in new[] { StagedExeName, SettingsName, SettingsName + ".tmp" })
                        TryDeleteFile(Path.Combine(dir, name), notes);
            }
        }
        catch (Exception ex)
        {
            notes.Add(ex.Message);
        }
        ActionLog.Write("app-install", "Auto-update off", TaskName(scope), -1, notes.Count == 0 ? "ok" : string.Join("; ", notes));
        return new ActionResult(notes.Count == 0, "Auto-update is off for " + ScopeText(scope) + ": the scheduled task and the staged copy were removed." + (notes.Count > 0 ? " " + string.Join(" ", notes) : ""));
    }

    private static ActionResult Failed(string what, Exception ex)
    {
        Log.Warn("app-install", what + " failed: " + ex.Message);
        return ActionResult.Failure(ex.Message);
    }

    // ------------------------------------------------------------------ registration
    /// <summary>
    /// Creates the machine folder (or checks the one that is there), puts the exe in place (an installed copy runs
    /// where it is; any other copy is staged from the running image), registers the weekly task and saves the settings.
    /// </summary>
    internal static ActionResult Register(AutoUpdateScope scope, AutoUpdateSettings s)
    {
        try
        {
            if (scope == AutoUpdateScope.Machine && !CanManageMachine)
                return ActionResult.Failure("The machine-wide auto-update can only be changed by an elevated Device Advisor.");
            if (scope == AutoUpdateScope.User && IsLimitedAdmin)
                return ActionResult.Failure(LimitedAdminMessage);
            string? note;
            lock (Gate)
            {
                if (scope == AutoUpdateScope.Machine) EnsureMachineFolder();
                else Directory.CreateDirectory(Folder(scope));
                (s.TaskExe, note) = PlaceExe(scope);
                if (CreateTask(PlanTask(scope, s, s.TaskExe)) is { } taskError)
                    return ActionResult.Failure("Task Scheduler did not register the task: " + taskError);
                Save(scope, s);
            }
            ActionLog.Write("app-install", "Auto-update on", TaskName(scope), -1, StatusText(scope, s) + "; runs " + s.TaskExe);
            return ActionResult.Success($"Auto-update is on: {StatusText(scope, s)}. Task \"{TaskName(scope)}\" runs {s.TaskExe}" +
                                        (SkipSchtasks ? " (Task Scheduler skipped: test mode)." : ".") + (note is not null ? " " + note : ""));
        }
        catch (Exception ex)
        {
            Log.Error("app-install", "Turning auto-update on failed", ex);
            return ActionResult.Failure(ex.Message);
        }
    }

    /// <summary>
    /// The exe the task should run, and whether it is an installed copy (which runs in place): under Program Files, not
    /// marked portable, and protected from other accounts (<see cref="CheckInstalledExe"/>).
    /// </summary>
    public static (string Source, bool Installed) SourceExe()
    {
        var exe = SourceExeOverride ?? Environment.ProcessPath ?? "";
        var dir = Path.GetDirectoryName(exe) ?? "";
        var installed = AppPaths.IsUnderProgramFiles(dir.TrimEnd('\\')) && !File.Exists(Path.Combine(dir, AppPaths.PortableMarker)) &&
                        !string.Equals(dir.TrimEnd('\\'), MachineFolder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        // Under Program Files is not enough: the exe, and each folder up to Program Files, must be safe from other
        // accounts, or a copy is staged instead.
        if (installed && CheckInstalledExe(exe) is { Count: > 0 } problems)
        {
            Log.Info("app-install", $"Auto-update: {exe} is under Program Files but not protected ({string.Join("; ", problems.Take(3))}); a copy is staged instead");
            installed = false;
        }
        return (exe, installed);
    }

    /// <summary>True for a build that cannot run on its own (a debug build's apphost needs DeviceAdvisor.dll beside it).</summary>
    public static bool IsDevelopmentBuild(string exe) => File.Exists(Path.ChangeExtension(exe, ".dll"));

    /// <summary>
    /// The path the task runs. An installed copy runs in place (a staged copy left from before is removed). Any other
    /// copy is staged from the running image: the exe is opened with read sharing only, the handle is confirmed to be
    /// the file this process was loaded from, and the copy is made from that handle. A staged copy that is in use (the
    /// weekly run is running it) is left for the next refresh.
    /// </summary>
    private static (string Path, string? Note) PlaceExe(AutoUpdateScope scope)
    {
        var (source, installed) = SourceExe();
        var target = StagedExe(scope);
        if (source.Length == 0 || !File.Exists(source)) throw new InvalidOperationException("The running exe could not be found, so there is nothing for the task to run.");
        if (installed)
        {
            if (File.Exists(target))
            {
                var notes = new List<string>();
                TryDeleteFile(target, notes);
                return (source, notes.Count == 0 ? "The staged copy from before was removed." : "The staged copy from before is in use and stays until the next change: " + notes[0]);
            }
            return (source, null);
        }
        if (IsDevelopmentBuild(source))
            throw new InvalidOperationException("This is a development build (it needs DeviceAdvisor.dll beside it), so it cannot be staged for the task. Use the published single-file DeviceAdvisor.exe.");
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return (target, null);

        using var image = OpenSourceImage(source);
        var sourceHash = SHA256.HashData(image);
        if (File.Exists(target) && HashFile(target) is { } existing && existing.AsSpan().SequenceEqual(sourceHash)) return (target, null);
        if (File.Exists(target))
        {
            try
            {
                File.Delete(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Info("app-install", "Auto-update: the staged copy is in use (" + ex.Message + "); it is replaced at the next refresh");
                return (target, "The staged copy is in use by the weekly run right now; it is replaced next time.");
            }
        }
        image.Position = 0;
        // A new file, created by this process: it takes the folder's ACL.
        using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            image.CopyTo(output);
        if (HashFile(target) is not { } written || !written.AsSpan().SequenceEqual(sourceHash))
            throw new IOException("The staged copy of DeviceAdvisor.exe does not match the running program.");
        return (target, null);
    }

    private static byte[]? HashFile(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return SHA256.HashData(f);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Opens the exe to stage with read sharing only, and (unless it is the self-test's stand-in) refuses anything but the running image.</summary>
    internal static FileStream OpenSourceImage(string path)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (SourceExeOverride is not null && string.Equals(path, SourceExeOverride, StringComparison.OrdinalIgnoreCase)) return fs;
        var (match, handlePath, imagePath) = IsRunningImage(fs.SafeFileHandle);
        if (match) return fs;
        fs.Dispose();
        throw new InvalidOperationException($"The file to stage ({handlePath}) is not the program that is running ({imagePath}), so nothing was staged.");
    }

    /// <summary>Compares the file behind <paramref name="handle"/> with the file this process's main module was mapped from (both as NT paths).</summary>
    internal static (bool Match, string HandlePath, string ImagePath) IsRunningImage(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(32768);
        var n = GetFinalPathNameByHandleW(handle, buffer, buffer.Capacity, VolumeNameNt);
        var handlePath = n > 0 && n < buffer.Capacity ? buffer.ToString() : "";
        var image = new StringBuilder(32768);
        var m = K32GetMappedFileNameW(Process.GetCurrentProcess().Handle, GetModuleHandleW(IntPtr.Zero), image, image.Capacity);
        var imagePath = m > 0 ? image.ToString() : "";
        return (handlePath.Length > 0 && string.Equals(handlePath, imagePath, StringComparison.OrdinalIgnoreCase), handlePath, imagePath);
    }

    private const uint VolumeNameNt = 0x2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, StringBuilder lpszFilePath, int cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint K32GetMappedFileNameW(IntPtr hProcess, IntPtr lpv, StringBuilder lpFilename, int nSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(IntPtr lpModuleName);

    /// <summary>
    /// Run by an elevated Device Advisor at start-up when machine auto-update is on: a staged copy older than this exe is
    /// replaced, and when this copy is installed the task is pointed at it (and the staged copy removed). A folder that
    /// fails the check is left alone; a staged copy in use is left for next time.
    /// </summary>
    public static void RefreshStagedCopyAtStartup()
    {
        try
        {
            if (!CanManageMachine || IsSystem) return;
            var s = LoadFile(AutoUpdateScope.Machine);
            var staged = StagedExe(AutoUpdateScope.Machine);
            if (s is not { Enabled: true } || !string.Equals(s.TaskExe, staged, StringComparison.OrdinalIgnoreCase)) return;
            if (CheckFolder(MachineFolder) is { Count: > 0 } problems)
            {
                Log.Warn("app-install", "Auto-update: the machine folder is not as Device Advisor made it, so the staged copy was not refreshed: " + string.Join("; ", problems));
                return;
            }
            var (source, installed) = SourceExe();
            if (installed)
            {
                var result = Register(AutoUpdateScope.Machine, s);
                Log.Info("app-install", "Auto-update: the task now runs the installed copy: " + result.Message);
                return;
            }
            if (IsDevelopmentBuild(source) || !File.Exists(staged)) return;
            var mine = FileVersion(source);
            var theirs = FileVersion(staged);
            if (mine is null || theirs is not null && mine <= theirs) return;
            string? note;
            lock (Gate) (_, note) = PlaceExe(AutoUpdateScope.Machine);
            Log.Info("app-install", $"Auto-update: staged copy {theirs} -> {mine}" + (note is not null ? ": " + note : " refreshed"));
            if (note is null) ActionLog.Write("app-install", "Auto-update staged copy refreshed", staged, -1, $"{theirs} -> {mine}");
        }
        catch (Exception ex)
        {
            Log.Warn("app-install", "Auto-update: refreshing the staged copy failed: " + ex.Message);
        }
    }

    private static Version? FileVersion(string path)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            return new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart, v.FilePrivatePart);
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ the machine folder
    private static SecurityIdentifier Admins => new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static SecurityIdentifier SystemSid => new(WellKnownSidType.LocalSystemSid, null);
    private static SecurityIdentifier UsersSid => new(WellKnownSidType.BuiltinUsersSid, null);
    private static SecurityIdentifier TrustedInstaller => new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    /// <summary>Principals that may own the folder and hold write, delete or permission rights on it.</summary>
    private static bool IsTrusted(SecurityIdentifier? sid) =>
        sid is not null && (sid.Equals(Admins) || sid.Equals(SystemSid) || sid.Equals(TrustedInstaller) || TestTrustee is not null && sid.Equals(TestTrustee));

    /// <summary>
    /// Owner Administrators (set in the security descriptor, so the "owner is the creator" policy does not matter);
    /// inheritance off; Administrators and SYSTEM full control, Users read and execute. In test mode the self-test's own
    /// account takes the Administrators part.
    /// </summary>
    internal static DirectorySecurity MachineAcl()
    {
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var owner = TestTrustee ?? Admins;
        acl.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(SystemSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(UsersSid, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        acl.SetOwner(owner);
        return acl;
    }

    /// <summary>
    /// Creates the machine folder with <see cref="MachineAcl"/>, or checks the one that is there. Never takes over,
    /// re-secures or cleans an existing folder: one that fails the check is refused and left exactly as it is.
    /// </summary>
    internal static void EnsureMachineFolder()
    {
        var info = new DirectoryInfo(MachineFolder);
        if ((int)info.Attributes == -1) // nothing there at all (not even a dangling link)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MachineFolder)!);
            info.Create(MachineAcl());
        }
        RequireTrustedFolder(MachineFolder);
    }

    private static void RequireTrustedFolder(string dir)
    {
        if (CheckFolder(dir) is { Count: > 0 } problems)
            throw new UnauthorizedAccessException($"{dir} is not a folder Device Advisor can trust ({string.Join("; ", problems)}), so nothing was changed. " +
                                                  "An administrator should delete or rename it; Device Advisor then creates it afresh.");
    }

    private const FileSystemRights WriteLike =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    private const int GenericAll = 0x10000000;
    private const int GenericWrite = 0x40000000;

    /// <summary>
    /// Why a machine folder cannot be trusted; empty when it can: it exists, is not a link, is owned by Administrators
    /// or SYSTEM, and no other principal can write to it, delete in it, or change its permissions or owner.
    /// </summary>
    public static List<string> CheckFolder(string dir) => CheckSecurity(dir, directory: true);

    /// <summary>The same check for one file (the installed exe the task would run).</summary>
    public static List<string> CheckFile(string path) => CheckSecurity(path, directory: false);

    private static readonly SecurityIdentifier CreatorOwner = new(WellKnownSidType.CreatorOwnerSid, null);

    private static List<string> CheckSecurity(string path, bool directory)
    {
        var problems = new List<string>();
        try
        {
            FileSystemInfo info = directory ? new DirectoryInfo(path) : new FileInfo(path);
            if ((int)info.Attributes != -1 && info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return new List<string> { "it is a link (reparse point)" };
            if (!info.Exists) return new List<string> { "it does not exist" };
            FileSystemSecurity acl = directory
                ? ((DirectoryInfo)info).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
                : ((FileInfo)info).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            var owner = acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (!IsTrusted(owner)) problems.Add("owned by " + Account(owner) + ", not Administrators or SYSTEM");
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                var sid = rule.IdentityReference as SecurityIdentifier;
                if (IsTrusted(sid)) continue;
                // CREATOR OWNER on new children only (as Program Files has it): a child's creator needs write here first.
                if (sid is not null && sid.Equals(CreatorOwner) && rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)) continue;
                var rights = (int)rule.FileSystemRights;
                if ((rights & (int)WriteLike) != 0 || (rights & (GenericAll | GenericWrite)) != 0)
                    problems.Add(Account(sid) + " can change it (" + rule.FileSystemRights + ")");
            }
        }
        catch (Exception ex)
        {
            problems.Add("its security could not be read: " + ex.Message);
        }
        return problems.Distinct().ToList();
    }

    /// <summary>
    /// Why an exe under Program Files cannot be run in place by the task; empty when it can: the exe and every folder
    /// from its own up to Program Files pass the check, so no other account can replace the exe or move its folder.
    /// </summary>
    public static List<string> CheckInstalledExe(string exe)
    {
        var problems = CheckFile(exe).Select(p => Path.GetFileName(exe) + ": " + p).ToList();
        var roots = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(f => Environment.GetFolderPath(f).TrimEnd('\\')).Where(r => r.Length > 0).ToList();
        for (var dir = Path.GetDirectoryName(exe); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (roots.Any(r => string.Equals(dir.TrimEnd('\\'), r, StringComparison.OrdinalIgnoreCase))) break;
            problems.AddRange(CheckFolder(dir).Select(p => dir + ": " + p));
        }
        return problems;
    }
    private static string Account(SecurityIdentifier? sid)
    {
        if (sid is null) return "nobody";
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch
        {
            return sid.Value;
        }
    }

    // ------------------------------------------------------------------ Task Scheduler (COM)
    /// <summary>What a scope's task is registered with; <see cref="CreateTask"/> turns it into a task definition.</summary>
    public sealed record TaskPlan(
        string Name, string Exe, string Arguments, string WorkingDirectory, string Description,
        int DaysOfWeek, string StartBoundary, string? UserId, int LogonType, int RunLevel,
        bool StartWhenAvailable, bool DisallowStartIfOnBatteries, bool StopIfGoingOnBatteries, string ExecutionTimeLimit, int MultipleInstances);

    /// <summary>Sunday 1, Monday 2 … Saturday 64 (TASK_TRIGGER_WEEKLY's DaysOfWeek).</summary>
    public static int DayMask(string day) => 1 << Math.Max(0, Array.IndexOf(Days, day));

    /// <summary>
    /// Weekly on the chosen day and time; started as soon as possible after a missed start (a PC that was off);
    /// runs on battery; at most four hours; one run at a time. Machine: SYSTEM (service account). User: this account,
    /// interactive token, no elevation.
    /// </summary>
    public static TaskPlan PlanTask(AutoUpdateScope scope, AutoUpdateSettings s, string exe, DateTime? now = null)
    {
        var machine = scope == AutoUpdateScope.Machine;
        var start = NextOccurrence(s.Day, s.Time, now ?? DateTime.Now);
        return new TaskPlan(
            TaskName(scope), exe, RunVerb, Path.GetDirectoryName(exe) ?? "",
            "Device Advisor: updates applications through WinGet every week (" + ScopeText(scope) + "). Turn it off on Apps › Installer › Auto-update.",
            DayMask(s.Day), start.ToString("yyyy-MM-dd'T'HH':'mm':'ss", CultureInfo.InvariantCulture),
            machine ? "SYSTEM" : null, machine ? 5 /* TASK_LOGON_SERVICE_ACCOUNT */ : 3 /* TASK_LOGON_INTERACTIVE_TOKEN */, 0 /* TASK_RUNLEVEL_LUA */,
            StartWhenAvailable: true, DisallowStartIfOnBatteries: false, StopIfGoingOnBatteries: false, ExecutionTimeLimit: "PT4H",
            MultipleInstances: 2 /* TASK_INSTANCES_IGNORE_NEW */);
    }

    /// <summary>
    /// The next time strictly after <paramref name="now"/> that falls on <paramref name="day"/> at <paramref name="time"/>.
    /// The trigger starts there, never in the past: with "start when available", a start boundary earlier today would
    /// count as a missed run and start an update the moment the task is registered.
    /// </summary>
    public static DateTime NextOccurrence(string day, string time, DateTime now)
    {
        var dow = (DayOfWeek)Math.Max(0, Array.IndexOf(Days, day));
        var parts = (TimePattern.IsMatch(time) ? time : "12:00").Split(':');
        var at = now.Date.AddHours(int.Parse(parts[0], CultureInfo.InvariantCulture)).AddMinutes(int.Parse(parts[1], CultureInfo.InvariantCulture));
        at = at.AddDays(((int)dow - (int)now.DayOfWeek + 7) % 7);
        return at > now ? at : at.AddDays(7);
    }

    private static dynamic ConnectScheduler()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("The Task Scheduler service is not available.");
        dynamic svc = Activator.CreateInstance(type)!;
        svc.Connect();
        return svc;
    }

    private const int FileNotFound = unchecked((int)0x80070002);

    private const int AccessDenied = unchecked((int)0x80070005);

    internal static bool IsAccessDenied(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e.HResult == AccessDenied || e is UnauthorizedAccessException) return true;
        return false;
    }

    private static bool IsNotFound(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e.HResult == FileNotFound) return true;
        return false;
    }

    /// <summary>Registers (or replaces) the task; null when it worked, otherwise why not.</summary>
    internal static string? CreateTask(TaskPlan plan)
    {
        if (SkipSchtasks)
        {
            Log.Info("app-install", $"Task Scheduler skipped (test mode): {plan.Name} runs \"{plan.Exe}\" {plan.Arguments}, days {plan.DaysOfWeek} at {plan.StartBoundary}");
            return null;
        }
        try
        {
            dynamic svc = ConnectScheduler();
            dynamic root = svc.GetFolder("\\");
            dynamic def = BuildDefinition(svc, plan);
            root.RegisterTaskDefinition(plan.Name, def, 6 /* TASK_CREATE_OR_UPDATE */, plan.UserId, null, plan.LogonType, null);
            Log.Info("app-install", $"Task Scheduler: registered {plan.Name}");
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn("app-install", $"Task Scheduler: {plan.Name} could not be registered: {ex.Message}");
            return RegistrationFailure(plan, ex);
        }
    }

    /// <summary>What the user is told when registering fails; access denied on a per-user task means the name is taken.</summary>
    internal static string RegistrationFailure(TaskPlan plan, Exception ex)
    {
        if (!IsAccessDenied(ex)) return ex.Message;
        return plan.UserId is null
            ? $"A task named \"{plan.Name}\" already exists and this account is not allowed to replace it, or this PC's policy does not let this account create scheduled tasks. " +
              "An administrator can check it in Task Scheduler; then turn auto-update on again."
            : $"Access denied: \"{plan.Name}\" can only be registered by an elevated Device Advisor.";
    }

    /// <summary>
    /// The task definition's XML as Task Scheduler builds it from <paramref name="plan"/>, without registering anything
    /// (the self-test checks it).
    /// </summary>
    internal static string DefinitionXml(TaskPlan plan)
    {
        dynamic svc = ConnectScheduler();
        dynamic def = BuildDefinition(svc, plan);
        return (string)def.XmlText;
    }

    /// <summary>True when Task Scheduler reports a task of this name as not found (read-only; the self-test checks the mapping).</summary>
    internal static bool ReportsNotFound(string name)
    {
        try
        {
            dynamic svc = ConnectScheduler();
            svc.GetFolder("\\").GetTask(name);
            return false;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return true;
        }
    }

    private static dynamic BuildDefinition(dynamic svc, TaskPlan plan)
    {
        dynamic def = svc.NewTask(0);
        def.RegistrationInfo.Author = "Device Advisor";
        def.RegistrationInfo.Description = plan.Description;
        def.Principal.LogonType = plan.LogonType;
        def.Principal.RunLevel = plan.RunLevel;
        if (plan.UserId is not null) def.Principal.UserId = plan.UserId;
        def.Settings.Enabled = true;
        def.Settings.StartWhenAvailable = plan.StartWhenAvailable;
        def.Settings.DisallowStartIfOnBatteries = plan.DisallowStartIfOnBatteries;
        def.Settings.StopIfGoingOnBatteries = plan.StopIfGoingOnBatteries;
        def.Settings.ExecutionTimeLimit = plan.ExecutionTimeLimit;
        def.Settings.MultipleInstances = plan.MultipleInstances;
        dynamic weekly = def.Triggers.Create(3); // TASK_TRIGGER_WEEKLY
        weekly.StartBoundary = plan.StartBoundary;
        weekly.DaysOfWeek = (short)plan.DaysOfWeek;
        weekly.WeeksInterval = (short)1;
        weekly.Enabled = true;
        dynamic action = def.Actions.Create(0); // TASK_ACTION_EXEC
        action.Path = plan.Exe;
        action.Arguments = plan.Arguments;
        action.WorkingDirectory = plan.WorkingDirectory;
        return def;
    }

    /// <summary>Deletes a task; null when it is gone (or was never there), otherwise why not.</summary>
    internal static string? DeleteTask(string name)
    {
        if (SkipSchtasks)
        {
            Log.Info("app-install", $"Task Scheduler skipped (test mode): delete {name}");
            return null;
        }
        try
        {
            dynamic svc = ConnectScheduler();
            svc.GetFolder("\\").DeleteTask(name, 0);
            Log.Info("app-install", "Task Scheduler: deleted " + name);
            return null;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return null;
        }
        catch (Exception ex)
        {
            return name + ": " + ex.Message;
        }
    }

    /// <summary>True when the scope's task is registered (with Task Scheduler skipped: when its settings say it is on).</summary>
    public static bool TaskExists(AutoUpdateScope scope)
    {
        if (SkipSchtasks) return LoadFile(scope)?.Enabled == true;
        try
        {
            dynamic svc = ConnectScheduler();
            svc.GetFolder("\\").GetTask(TaskName(scope));
            return true;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return false;
        }
    }

    /// <summary>Every per-user auto-update task on the PC (SYSTEM removes them all when Device Advisor is uninstalled).</summary>
    private static List<string> UserTaskNames()
    {
        var names = new List<string>();
        if (SkipSchtasks) return names;
        dynamic svc = ConnectScheduler();
        foreach (dynamic task in svc.GetFolder("\\").GetTasks(1 /* TASK_ENUM_HIDDEN */))
        {
            string name = task.Name;
            if (name.StartsWith(UserTaskPrefix, StringComparison.OrdinalIgnoreCase)) names.Add(name);
        }
        return names;
    }

    // ------------------------------------------------------------------ the headless verbs
    /// <summary>
    /// <c>--winget-autoupdate</c>: one cycle for this identity's scope. Reads the inventory, updates the covered apps
    /// that have an update, records the result (failures included). 0 done, 3 failed, 3010 done and a restart is needed.
    /// </summary>
    public static async Task<int> RunCycleAsync(CancellationToken ct = default)
    {
        var scope = ActiveScope;
        AutoUpdateSettings? s;
        try
        {
            if (scope == AutoUpdateScope.Machine && Directory.Exists(MachineFolder) && CheckFolder(MachineFolder) is { Count: > 0 } problems)
            {
                Log.Error("app-install", "Auto-update: the machine folder is not one Device Advisor can trust, so nothing was run: " + string.Join("; ", problems));
                return WingetRun.FailureCode;
            }
            s = LoadFile(scope);
        }
        catch (Exception ex)
        {
            Log.Error("app-install", "Auto-update: the settings could not be read", ex);
            return WingetRun.FailureCode;
        }
        if (s is not { Enabled: true })
        {
            Log.Info("app-install", "Auto-update is off for " + ScopeText(scope) + "; nothing to do");
            return WingetRun.Ok;
        }

        try
        {
            using var session = WingetClient.Session.Open();
            var inventory = await session.RunAsync("inventory", "", ct: ct, timeout: TimeSpan.FromMinutes(15));
            if (inventory.Code != 0)
            {
                Record(scope, s, "Inventory check failed: " + inventory.ErrorText, WingetRun.FailureCode);
                return WingetRun.FailureCode;
            }
            var candidates = PickCandidates(s, WingetClient.ParseInventory(inventory));
            if (candidates.Count == 0)
            {
                Record(scope, s, UpToDateMessage, WingetRun.Ok);
                return WingetRun.Ok;
            }
            Log.Info("app-install", $"Auto-update: updating {candidates.Count} app(s): {string.Join(", ", candidates)}");
            var batch = await session.RunAsync("update-batch", string.Join(";", candidates), ct: ct);
            var ok = batch.Code is WingetRun.Ok or WingetRun.Reboot;
            var summary = ok
                ? $"Updated {candidates.Count} app(s): {string.Join(", ", candidates)}" + (batch.Code == WingetRun.Reboot ? " (a restart is needed)" : "")
                : $"Update failed or partial ({string.Join(", ", candidates)}): {batch.ErrorText}";
            Record(scope, s, summary, ok ? batch.Code : WingetRun.FailureCode);
            ActionLog.Write("app-install", "Auto-update", string.Join("; ", candidates), -1, summary);
            return ok ? batch.Code : WingetRun.FailureCode;
        }
        catch (Exception ex)
        {
            Log.Error("app-install", "Auto-update: the cycle failed", ex);
            Record(scope, s, "Auto-update failed: " + ex.Message, WingetRun.FailureCode);
            return WingetRun.FailureCode;
        }
    }

    /// <summary>Records a run made from the Installer page ("Run now") as the scope's last run.</summary>
    public static void RecordRun(AutoUpdateScope scope, string summary, int code)
    {
        try
        {
            var s = Load(scope);
            s.LastRun = DateTime.Now.ToString("yyyy-MM-dd HH':'mm':'ss", CultureInfo.InvariantCulture);
            s.LastResult = summary;
            s.LastCode = code;
            Persist(scope, s);
        }
        catch (Exception ex)
        {
            Log.Warn("app-install", "Auto-update: the run could not be recorded: " + ex.Message);
        }
    }

    private static void Record(AutoUpdateScope scope, AutoUpdateSettings s, string summary, int code)
    {
        s.LastRun = DateTime.Now.ToString("yyyy-MM-dd HH':'mm':'ss", CultureInfo.InvariantCulture);
        s.LastResult = summary;
        s.LastCode = code;
        Log.Info("app-install", $"Auto-update result (exit {code}): {summary}");
        try
        {
            Save(scope, s);
        }
        catch (Exception ex)
        {
            Log.Warn("app-install", "Auto-update: the result could not be saved: " + ex.Message);
        }
    }

    /// <summary>
    /// <c>--winget-autoupdate-off</c> (the MSI runs it as SYSTEM on removal): deletes the machine task and, as SYSTEM,
    /// every per-user task (otherwise this account's), then Device Advisor's own files by name: the staged exe, the
    /// settings, actions.log and logs\*.log, and the folders once empty. The machine folder is only touched when it
    /// passes <see cref="CheckFolder"/>. Nothing is deleted recursively. Never throws; 0 when everything went, 3 otherwise.
    /// </summary>
    public static int RemoveEverything()
    {
        var notes = new List<string>();
        try
        {
            var names = new List<string>();
            if (CanManageMachine) names.Add(MachineTaskName);
            if (IsSystem) names.AddRange(UserTaskNames());
            else names.Add(UserTaskName);
            foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
                if (DeleteTask(name) is { } error) notes.Add(error);
        }
        catch (Exception ex)
        {
            notes.Add("tasks: " + ex.Message);
        }
        if (CanManageMachine) RemoveOwnFiles(MachineFolder, requireTrusted: true, notes);
        if (!IsSystem)
        {
            RemoveOwnFiles(Folder(AutoUpdateScope.User), requireTrusted: false, notes);
        }
        Log.Info("app-install", OffVerb + ": " + (notes.Count == 0 ? "tasks, staged copies and settings removed" : string.Join("; ", notes)));
        return notes.Count == 0 ? WingetRun.Ok : WingetRun.FailureCode;
    }

    /// <summary>Deletes Device Advisor's own files in an AutoUpdate folder by name, then the empty folders; never recursive.</summary>
    internal static void RemoveOwnFiles(string dir, bool requireTrusted, List<string> notes)
    {
        try
        {
            var info = new DirectoryInfo(dir);
            if ((int)info.Attributes == -1) return;
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                notes.Add(dir + " is a link and was left alone");
                return;
            }
            if (requireTrusted && CheckFolder(dir) is { Count: > 0 } problems)
            {
                Log.Warn("app-install", $"{OffVerb}: {dir} was left alone: {string.Join("; ", problems)}");
                notes.Add($"{dir} was left alone ({string.Join("; ", problems)})");
                return;
            }
            foreach (var name in new[] { StagedExeName, SettingsName, SettingsName + ".tmp", ActionsLogName })
                TryDeleteFile(Path.Combine(dir, name), notes);
            var logs = new DirectoryInfo(Path.Combine(dir, LogsFolderName));
            if ((int)logs.Attributes != -1)
            {
                if (!logs.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    foreach (var log in logs.EnumerateFiles("*.log", SearchOption.TopDirectoryOnly))
                        TryDeleteFile(log.FullName, notes);
                // A link is removed itself, never followed; a folder with anything else in it stays.
                TryDeleteEmptyFolder(logs.FullName, notes);
            }
            TryDeleteEmptyFolder(dir, notes);
        }
        catch (Exception ex)
        {
            notes.Add(dir + ": " + ex.Message);
        }
    }

    private static void TryDeleteEmptyFolder(string dir, List<string> notes)
    {
        try
        {
            Directory.Delete(dir, false);
        }
        catch (IOException) when (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any())
        {
            notes.Add(dir + " still holds files Device Advisor did not make, so it stays");
        }
        catch (Exception ex)
        {
            notes.Add(dir + ": " + ex.Message);
        }
    }

    private static void TryDeleteFile(string path, List<string> notes)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            notes.Add(path + ": " + ex.Message);
        }
    }

    private static bool Contains(IEnumerable<string> list, string id) => list.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));

    private static void Remove(List<string> list, string id) => list.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
}
