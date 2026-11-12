using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>Task Scheduler access through the Schedule.Service COM automation API.</summary>
public static class TaskSchedulerService
{
    private static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("The Task Scheduler service is not available.");
        dynamic svc = Activator.CreateInstance(type)!;
        svc.Connect();
        return svc;
    }

    public static List<ScheduledTaskItem> List()
    {
        var list = new List<ScheduledTaskItem>();
        try
        {
            dynamic svc = Connect();
            Walk(svc.GetFolder("\\"), list);
        }
        catch
        {
        }
        return list.OrderBy(t => t.IsMicrosoft).ThenBy(t => t.Folder).ThenBy(t => t.Name).ToList();
    }

    private static void Walk(dynamic folder, List<ScheduledTaskItem> list)
    {
        try
        {
            foreach (dynamic task in folder.GetTasks(1)) // TASK_ENUM_HIDDEN
            {
                try { list.Add(Map(task, (string)folder.Path)); } catch { }
            }
            foreach (dynamic sub in folder.GetFolders(0)) Walk(sub, list);
        }
        catch
        {
        }
    }

    private static ScheduledTaskItem Map(dynamic task, string folder)
    {
        var item = new ScheduledTaskItem
        {
            Name = (string)task.Name,
            Folder = folder,
            Path = (string)task.Path,
            Enabled = (bool)task.Enabled,
            State = (int)task.State switch { 1 => "Unknown", 2 => "Disabled", 3 => "Queued", 4 => "Ready", 5 => "Running", _ => "" },
            LastResult = (int)task.LastTaskResult
        };
        try
        {
            DateTime last = task.LastRunTime;
            if (last.Year > 1990) item.LastRun = last;
        }
        catch { }
        try
        {
            DateTime next = task.NextRunTime;
            if (next.Year > 1990) item.NextRun = next;
        }
        catch { }
        try
        {
            dynamic def = task.Definition;
            try { item.Author = (string)(def.RegistrationInfo.Author ?? ""); } catch { }
            try { item.Description = (string)(def.RegistrationInfo.Description ?? ""); } catch { }
            try { item.RunAs = (string)(def.Principal.UserId ?? ""); } catch { }
            try
            {
                var actions = new List<string>();
                foreach (dynamic a in def.Actions)
                {
                    int type = a.Type;
                    if (type == 0)
                    {
                        item.Action = (string)(a.Path ?? "");
                        item.Arguments = (string)(a.Arguments ?? "");
                        actions.Add(item.Action + (item.Arguments.Length > 0 ? " " + item.Arguments : ""));
                    }
                    else actions.Add(type switch { 5 => "COM handler", 6 => "Send e-mail", 7 => "Show message", _ => "Action type " + type });
                }
                if (item.Action.Length == 0 && actions.Count > 0) item.Action = actions[0];
            }
            catch { }
            try
            {
                var triggers = new List<string>();
                foreach (dynamic t in def.Triggers)
                {
                    int type = t.Type;
                    triggers.Add(type switch
                    {
                        0 => "Event", 1 => "Time", 2 => "Daily", 3 => "Weekly", 4 => "Monthly", 5 => "Monthly (day of week)", 6 => "Idle",
                        7 => "Registration", 8 => "Boot", 9 => "Logon", 11 => "Session state", 12 => "Custom", _ => "Trigger " + type
                    } + ((bool)t.Enabled ? "" : " (disabled)"));
                }
                item.Triggers = string.Join(", ", triggers);
            }
            catch { }
        }
        catch { }
        return item;
    }

    private static dynamic GetTask(string path)
    {
        dynamic svc = Connect();
        var idx = path.LastIndexOf('\\');
        var folder = idx <= 0 ? "\\" : path.Substring(0, idx);
        var name = path.Substring(idx + 1);
        return svc.GetFolder(folder).GetTask(name);
    }

    public static ActionResult Run(string path)
    {
        try
        {
            dynamic task = GetTask(path);
            task.Run(null);
            return ActionResult.Success("The task was started.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult Stop(string path)
    {
        try
        {
            dynamic task = GetTask(path);
            task.Stop(0);
            return ActionResult.Success("The task was stopped.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult SetEnabled(string path, bool enabled)
    {
        try
        {
            dynamic task = GetTask(path);
            task.Enabled = enabled;
            return ActionResult.Success(enabled ? "The task is enabled." : "The task is disabled and will not run until enabled again.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static ActionResult Delete(string path)
    {
        try
        {
            dynamic svc = Connect();
            var idx = path.LastIndexOf('\\');
            var folder = idx <= 0 ? "\\" : path.Substring(0, idx);
            var name = path.Substring(idx + 1);
            svc.GetFolder(folder).DeleteTask(name, 0);
            return ActionResult.Success("The task was deleted.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    // ------------------------------------------------------------------ creating tasks (apps)
    /// <summary>The triggers the apps offer for their scheduled runs.</summary>
    public static readonly string[] ScheduleTriggers = { "At sign-in", "When the computer is idle", "Daily at 03:00", "Weekly on Sunday at 03:00" };

    /// <summary>
    /// Registers (or replaces) a task that runs this executable with the given arguments. Interactive-token logon,
    /// so a standard user can create and run it; highest privileges only when Device Advisor is already elevated.
    /// </summary>
    public static ActionResult CreateAppTask(string name, string description, string trigger, string exePath, string arguments)
    {
        try
        {
            dynamic svc = Connect();
            dynamic root = svc.GetFolder("\\");
            dynamic folder;
            try
            {
                folder = root.GetFolder("Device Advisor");
            }
            catch
            {
                try
                {
                    folder = root.CreateFolder("Device Advisor", null);
                }
                catch
                {
                    folder = root;
                }
            }

            dynamic def = svc.NewTask(0);
            def.RegistrationInfo.Author = "Device Advisor";
            def.RegistrationInfo.Description = description;
            def.Principal.LogonType = 3;                       // TASK_LOGON_INTERACTIVE_TOKEN
            def.Principal.RunLevel = Elevation.IsElevated() ? 1 : 0;
            def.Settings.Enabled = true;
            def.Settings.StartWhenAvailable = true;
            def.Settings.DisallowStartIfOnBatteries = false;
            def.Settings.StopIfGoingOnBatteries = false;
            def.Settings.ExecutionTimeLimit = "PT2H";

            var start = DateTime.Today.AddHours(3).ToString("yyyy-MM-ddTHH:mm:ss");
            switch (trigger)
            {
                case "When the computer is idle":
                    dynamic idle = def.Triggers.Create(6);      // TASK_TRIGGER_IDLE
                    idle.Enabled = true;
                    def.Settings.RunOnlyIfIdle = true;
                    def.Settings.IdleSettings.IdleDuration = "PT10M";
                    def.Settings.IdleSettings.WaitTimeout = "PT1H";
                    break;
                case "Daily at 03:00":
                    dynamic daily = def.Triggers.Create(2);     // TASK_TRIGGER_DAILY
                    daily.StartBoundary = start;
                    daily.DaysInterval = 1;
                    daily.Enabled = true;
                    break;
                case "Weekly on Sunday at 03:00":
                    dynamic weekly = def.Triggers.Create(3);    // TASK_TRIGGER_WEEKLY
                    weekly.StartBoundary = start;
                    weekly.DaysOfWeek = 1;                      // Sunday
                    weekly.WeeksInterval = 1;
                    weekly.Enabled = true;
                    break;
                default:
                    dynamic logon = def.Triggers.Create(9);     // TASK_TRIGGER_LOGON
                    logon.Enabled = true;
                    logon.Delay = "PT2M";
                    break;
            }

            dynamic action = def.Actions.Create(0);             // TASK_ACTION_EXEC
            action.Path = exePath;
            action.Arguments = arguments;
            action.WorkingDirectory = System.IO.Path.GetDirectoryName(exePath) ?? "";

            folder.RegisterTaskDefinition(name, def, 6 /* TASK_CREATE_OR_UPDATE */, null, null, 3, null);
            return ActionResult.Success($"Scheduled: \"{name}\" runs {trigger.ToLowerInvariant()}.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>The app task with this name, or null when it is not registered.</summary>
    public static ScheduledTaskItem? FindAppTask(string name)
    {
        try
        {
            dynamic svc = Connect();
            dynamic folder;
            try
            {
                folder = svc.GetFolder("Device Advisor");
            }
            catch
            {
                folder = svc.GetFolder("\\");
            }
            foreach (dynamic task in folder.GetTasks(1))
            {
                if (string.Equals((string)task.Name, name, StringComparison.OrdinalIgnoreCase)) return Map(task, (string)folder.Path);
            }
        }
        catch
        {
        }
        return null;
    }

    public static ActionResult DeleteAppTask(string name)
    {
        var existing = FindAppTask(name);
        if (existing is null) return ActionResult.Failure("There is no scheduled run to remove.");
        return Delete(existing.Path);
    }

    public static string ResultText(int code) => code switch
    {
        0 => "Success",
        1 => "Incorrect function (1)",
        2 => "File not found (2)",
        0x41300 => "Ready (has not run)",
        0x41301 => "Currently running",
        0x41302 => "Disabled",
        0x41303 => "Never run",
        0x41304 => "No more runs scheduled",
        0x41306 => "Terminated by user",
        unchecked((int)0x8004131F) => "Instance already running",
        unchecked((int)0x800710E0) => "Skipped (operator or administrator refused)",
        _ => code < 0 || code > 0x10000 ? "0x" + ((uint)code).ToString("X8") : code.ToString()
    };
}
