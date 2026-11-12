using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class ScheduledTasksCollector
{
    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("tasks", "Scheduled tasks", "", "Task Scheduler entries: what runs, when, as whom, and how it last ended");

        var tasks = TaskSchedulerService.List();
        var thirdParty = tasks.Where(t => !t.IsMicrosoft).ToList();
        var failed = tasks.Where(t => t.LastRun is not null && t.LastResult != 0 && t.LastResult != 0x41301 && t.LastResult != 0x41303 && t.LastResult != 0x41300).ToList();

        var summary = s.AddCard("Summary");
        summary.Add("Scheduled tasks", tasks.Count.ToString())
            .Add("Outside the Microsoft folder", thirdParty.Count.ToString())
            .Add("Running now", tasks.Count(t => t.IsRunning).ToString())
            .Add("Disabled", tasks.Count(t => !t.Enabled).ToString())
            .Add("Last run failed", failed.Count.ToString(), failed.Count > 0 ? RowStatus.Info : RowStatus.Good)
            .Add("Run as SYSTEM (non-Microsoft)", thirdParty.Count(t => t.RunAs.Contains("SYSTEM", StringComparison.OrdinalIgnoreCase)).ToString());
        summary.Note = "Double-click a task to run, stop, enable, disable or delete it. Tasks outside the Microsoft folder are the ones software and people add; review anything you do not recognise.";

        if (thirdParty.Count > 0)
        {
            var t = NewTable();
            foreach (var task in thirdParty) AddRow(t, task);
            s.AddCard("Tasks added by software or users", $"{thirdParty.Count} task(s) outside \\Microsoft").Table = t;
        }

        var all = NewTable();
        foreach (var task in tasks) AddRow(all, task);
        s.AddCard("All scheduled tasks", $"{tasks.Count} task(s)").Table = all;

        s.Summary = $"{tasks.Count} tasks · {thirdParty.Count} third-party · {failed.Count} failed";
        return s;
    }

    private static InfoTable NewTable() =>
        new("Task", "Folder", "State", "Last run", "Result", "Next run", "Run as", "Action") { ColumnWeights = new[] { 1.6, 1.4, 0.6, 1.0, 1.0, 1.0, 1.0, 2.6 } };

    private static void AddRow(InfoTable t, ScheduledTaskItem task)
    {
        var failed = task.LastRun is not null && task.LastResult != 0 && task.LastResult != 0x41301 && task.LastResult != 0x41303 && task.LastResult != 0x41300;
        t.Add(task, failed ? RowStatus.Info : task.IsRunning ? RowStatus.Good : RowStatus.None,
            task.Name, task.Folder, task.State, Fmt.DateTime(task.LastRun), TaskSchedulerService.ResultText(task.LastResult), Fmt.DateTime(task.NextRun), task.RunAs,
            task.Action + (task.Arguments.Length > 0 ? " " + task.Arguments : ""));
    }
}
