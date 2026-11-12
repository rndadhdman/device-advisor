using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class PersistenceCollector
{
    public const string WmiCardTitle = "WMI event subscriptions";
    public const string TasksCardTitle = "Scheduled tasks that look planted";
    public const string HooksCardTitle = "Registry autorun hooks";

    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("persistence", "Persistence", "", "Places malware hides to survive a reboot that the Startup page does not cover: WMI subscriptions, suspicious scheduled tasks, registry hooks and Defender exclusions");

        var (subs, wmiError) = PersistenceService.WmiSubscriptions();
        var tasks = TaskSchedulerService.List();
        var flaggedTasks = tasks.Select(t => (task: t, flags: PersistenceService.TaskFlags(t))).Where(x => x.flags.Count > 0).ToList();
        var hooks = PersistenceService.RegistryHooks();
        var oddHooks = hooks.Where(h => !h.IsDefault).ToList();
        var oddSubs = subs.Where(x => !x.IsKnownGood).ToList();

        var summary = s.AddCard("Summary");
        summary.Add("WMI subscriptions", wmiError is not null ? "Could not read: " + wmiError : subs.Count == 0 ? "None" : $"{subs.Count} ({oddSubs.Count} beyond the Windows default)", wmiError is not null ? RowStatus.Info : oddSubs.Count == 0 ? RowStatus.Good : RowStatus.Warning)
            .Add("Suspicious scheduled tasks", flaggedTasks.Count == 0 ? "None" : flaggedTasks.Count.ToString(), flaggedTasks.Count == 0 ? RowStatus.Good : RowStatus.Warning)
            .Add("Registry hooks changed from default", oddHooks.Count == 0 ? "None" : string.Join(", ", oddHooks.Select(h => h.Location + " " + h.Name)), oddHooks.Count == 0 ? RowStatus.Good : RowStatus.Critical);
        summary.Note = "Persistence is how something keeps running after a reboot. Everything listed here is legitimate on many machines (backup agents, RMM tools, corporate software), so review rather than delete blindly.";

        var wt = new InfoTable("Filter", "Consumer", "Type", "Runs", "Trigger query") { ColumnWeights = new[] { 1.6, 1.6, 1.4, 2.6, 2.8 } };
        foreach (var x in subs.OrderBy(x => x.IsKnownGood).ThenBy(x => x.FilterName))
            wt.Add(x, x.IsKnownGood ? RowStatus.None : x.ConsumerType is "CommandLineEventConsumer" or "ActiveScriptEventConsumer" ? RowStatus.Warning : RowStatus.Info,
                x.FilterName, x.ConsumerName, x.ConsumerType.Replace("EventConsumer", ""), x.ConsumerPayload, x.FilterQuery);
        var wmiCard = s.AddCard(WmiCardTitle, wmiError is not null ? "Could not be read" : subs.Count == 0 ? "None registered" : $"{subs.Count} binding(s)");
        if (wmiError is not null) wmiCard.Add("Error", wmiError, RowStatus.Info);
        else if (subs.Count == 0) wmiCard.Add("Status", "No permanent WMI event subscriptions are registered.", RowStatus.Good);
        else wmiCard.Table = wt;
        wmiCard.Note = "A permanent subscription runs its consumer whenever the filter's WMI query fires (e.g. every time the system boots or a process starts). Windows registers 'SCM Event Log' by default; command-line and script consumers are the classic fileless persistence technique.";

        var tt = new InfoTable("Task", "Folder", "Why it stands out", "Run as", "Action") { ColumnWeights = new[] { 1.6, 1.2, 2.6, 1.0, 3.0 } };
        foreach (var (task, flags) in flaggedTasks.OrderByDescending(x => x.flags.Count).ThenBy(x => x.task.Name))
            tt.Add(task, flags.Count >= 3 ? RowStatus.Warning : RowStatus.Info, task.Name, task.Folder, string.Join("; ", flags), task.RunAs, (task.Action + " " + task.Arguments).Trim());
        var taskCard = s.AddCard(TasksCardTitle, flaggedTasks.Count == 0 ? "Nothing stood out" : $"{flaggedTasks.Count} of {tasks.Count(t => !t.IsMicrosoft)} non-Microsoft task(s)");
        if (flaggedTasks.Count == 0) taskCard.Add("Status", "No scheduled task outside the Microsoft folder runs a script host, lives in a user-writable folder or uses hidden / encoded arguments.", RowStatus.Good);
        else taskCard.Table = tt;
        taskCard.Note = "Heuristics: runs PowerShell / cmd / wscript / mshta / rundll32 and friends, runs from AppData, Temp or ProgramData, uses hidden or encoded arguments, and triggers at logon or startup. Double-click a task to disable or delete it.";

        var ht = new InfoTable("Location", "Value", "Current", "Expected") { ColumnWeights = new[] { 1.3, 1.5, 3.4, 1.6 } };
        foreach (var h in hooks.OrderBy(h => h.IsDefault))
            ht.Add(h, h.IsDefault ? RowStatus.None : RowStatus.Critical, h.Location, h.Name, h.Value.Length == 0 ? "(empty)" : h.Value, h.Expected);
        var hookCard = s.AddCard(HooksCardTitle, oddHooks.Count == 0 ? "All at Windows defaults" : $"{oddHooks.Count} changed");
        hookCard.Table = ht;
        hookCard.Note = "Winlogon Shell / Userinit, AppInit_DLLs, Image File Execution Options debuggers and LSA packages run code at sign-in or inside every process. Anything other than the Windows default deserves an explanation. Double-click a row for the reasoning and the registry location.";

        var defenderIssues = DefenderExclusionCards.AddTo(s, DefenderExclusionService.Read());
        var issues = oddSubs.Count + flaggedTasks.Count(x => x.flags.Count >= 3) + oddHooks.Count + defenderIssues;
        s.Summary = issues == 0 ? "No persistence concerns" : $"{issues} item(s) to review";
        return s;
    }
}
