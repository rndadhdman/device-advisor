using System.IO;
using System.Text;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Collectors;
using DeviceAdvisor.Services.Crashes;
using DeviceAdvisor.ViewModels.Apps;

namespace DeviceAdvisor.ViewModels;

/// <summary>The blade of one crash: what the code means, the parameters, the probable driver, and the way to a newer one.</summary>
public static partial class BladeFactory
{
    private static BladeViewModel Crash(MainViewModel owner, CrashItem c)
    {
        var b = new BladeViewModel(owner, "events", BugCheckTable.Find(c.Code)?.Name ?? "Bugcheck " + c.CodeText)
        {
            Subtitle = Fmt.DateTime(c.Time) + " · " + c.CodeText + " · " + c.SourcesText
        };
        b.Status = c.Status;
        b.StatusText = c.Status switch { RowStatus.Critical => "Repeating crash", RowStatus.Warning => "Recent crash", _ => "Crash" };
        b.TypeKey = "crash";

        var gWhat = b.Group("What happened", "");
        gWhat.Summary = BugCheckTable.Title(c.Code);
        gWhat.PreferExpanded(true);
        b.AddSection()
            .AddAlways("Bugcheck", BugCheckTable.Title(c.Code))
            .AddAlways(c.TimeIsCrashTime ? "Crashed at" : "Logged at", c.Time.ToString("yyyy-MM-dd HH:mm:ss") + (c.TimeIsCrashTime ? "" : " (after the restart; the crash was a little earlier)"))
            .AddAlways("Recorded in", c.SourcesText)
            .Add("Severity", c.StatusReason, c.Status is RowStatus.Critical or RowStatus.Warning ? c.Status : RowStatus.None);
        b.AddSection().Text = BugCheckTable.Meaning(c.Code);

        var gCause = b.Group("Probable cause", "");
        gCause.Summary = Fmt.Join(CrashCards.CauseText(c), "·", CrashItem.ConfidenceText(c.Confidence));
        gCause.PreferExpanded(true);
        var cause = b.AddSection()
            .AddAlways(c.CauseModule.Length > 0 ? "Probably caused by" : "Cause", CrashCards.CauseText(c), c.CauseModule.Length > 0 ? RowStatus.Warning : RowStatus.None)
            .AddAlways("How sure", CrashItem.ConfidenceText(c.Confidence))
            .Add("Why", c.CauseReason);
        if (c.Driver is { } d)
        {
            cause.Add("Driver file", d.FileFound ? d.Path : d.FileName + " (not found on this PC now)")
                .Add("File version", d.Version).Add("Company", d.Company).Add("Description", d.Description).Add("Product", d.Product)
                .Add("Service", d.ServiceName)
                .Add("Device", d.DeviceName.Length > 0 ? d.DeviceName + (d.DeviceCount > 1 ? $" (and {d.DeviceCount - 1} more)" : "") : d.ServiceName.Length > 0 ? "No device uses this driver (a filter or software driver)" : "")
                .Add("Device driver", Fmt.Join(d.DeviceDriverProvider, d.DeviceDriverVersion, d.DeviceDriverDate is null ? "" : "(" + Fmt.Date(d.DeviceDriverDate) + ")"));
            if (d.DumpTimeStamp != 0 && d.FileTimeStamp != 0)
                cause.AddAlways("Since the crash", d.ChangedSinceCrash ? "The driver file has been replaced (a different build is installed now)" : "Still the same driver file",
                    d.ChangedSinceCrash ? RowStatus.Good : RowStatus.None);
        }

        var gParams = b.Group("Parameters", "");
        gParams.Summary = c.HasParameters ? string.Join(", ", c.Parameters.Select(p => "0x" + p.ToString("X"))) : "Not recorded";
        var ps = b.AddSection().AddAlways("Code", c.CodeText);
        for (var i = 0; i < 4; i++) ps.AddAlways("Parameter " + (i + 1), c.HasParameters ? "0x" + c.Parameters[i].ToString("X16") : "Not recorded");
        if (c.Dump is { } dump)
        {
            var ds = b.AddSection("The dump");
            ds.Add("File", c.DumpPath).Add("Size", Fmt.Bytes(dump.FileSize)).Add("Type", dump.DumpTypeText).Add("Processor", dump.MachineText)
                .Add("Windows build", dump.MinorVersion > 0 ? dump.MinorVersion.ToString() : "")
                .Add("Exception address", dump.ExceptionAddress != 0 ? "0x" + dump.ExceptionAddress.ToString("X") : "")
                .Add("Instruction pointer", dump.ContextIp != 0 ? "0x" + dump.ContextIp.ToString("X") : "")
                .Add("Drivers listed", dump.Modules.Count > 0 ? dump.Modules.Count.ToString() : "")
                .Add("Triage data", dump.TriageError);
        }
        else
        {
            b.AddSection("The dump").Add("File", c.DumpPath).AddAlways("State", c.DumpNote.Length > 0 ? c.DumpNote : "No dump is linked to this crash.");
        }
        if (c.ReportFolder.Length > 0 || c.ReportId.Length > 0 || c.EventRecordId.Length > 0)
            b.AddSection("Other records").Add("WER report", c.ReportFolder).Add("Report ID", c.ReportId).Add("Event record", c.EventRecordId);

        var gActions = b.Group("Actions", "");
        gActions.Summary = "Find a newer driver, open the dump folder, copy the details";
        b.Add(new BladeAction("Find a newer driver", "", () => OpenDriverFinderFor(owner, b, c), isPrimary: true, disabledReason: FindDriverRefusal(c)));
        var folder = DumpFolderTarget(c);
        b.Add(new BladeAction("Open dump folder", "", () =>
        {
            var r = folder.Select ? ManagementService.Open("explorer.exe", "/select,\"" + folder.Path + "\"") : ManagementService.OpenFolder(folder.Path);
            if (!r.Ok) b.SetMessage(r);
            return Task.CompletedTask;
        }, disabledReason: DumpFolderRefusal(owner, folder.Path)));
        if (c.Driver is { FileFound: true } df)
            b.Add(new BladeAction("Open driver location", "", () => { ManagementService.OpenFolder(df.Path); return Task.CompletedTask; }));
        b.Add(Copy(b, "Copy details", () => CrashDetails(c)));
        b.Add(new BladeAction("Reliability Monitor", "", () => { ManagementService.Open("perfmon.exe", "/rel"); return Task.CompletedTask; }));
        return b;
    }

    /// <summary>Why "Find a newer driver" cannot help with this crash, or null when it can.</summary>
    internal static string? FindDriverRefusal(CrashItem c)
    {
        if (c.Confidence == CauseConfidence.Hardware || c.Confidence == CauseConfidence.Manual) return null; // BIOS and firmware still apply
        if (c.CauseModule.Length == 0) return "The crash records do not name a driver.";
        if (CrashAnalysis.IsCore(c.CauseModule)) return c.CauseModule + " is Windows' own kernel; Windows Update keeps it current.";
        return null;
    }

    /// <summary>The folder (or report folder, selected in its parent) that holds this crash's records.</summary>
    private static (string Path, bool Select) DumpFolderTarget(CrashItem c)
    {
        if (c.DumpPath.Length > 0)
        {
            var dir = Path.GetDirectoryName(c.DumpPath) ?? CrashService.MinidumpFolder;
            return c.DumpPath.Equals(CrashService.MemoryDumpPath, StringComparison.OrdinalIgnoreCase) ? (c.DumpPath, true) : (dir, false);
        }
        if (c.ReportFolder.Length > 0) return (c.ReportFolder, true);
        return (CrashService.MinidumpFolder, false);
    }

    private static string? DumpFolderRefusal(MainViewModel owner, string path)
    {
        if (!owner.IsElevated && CrashService.IsUnderWindows(path))
            return "The dump folder can only be opened as administrator; as a standard user Explorer would offer to change its permissions. Use Restart as administrator.";
        var exists = File.Exists(path) || Directory.Exists(path);
        return exists ? null : "The folder is not there any more: " + path;
    }

    /// <summary>
    /// The way into Driver Finder for a crash: opens the app on All devices filtered to the device that uses the driver,
    /// and opens that device's blade when the last scan has it. Without a scan it says to press Scan.
    /// </summary>
    internal static Task OpenDriverFinderFor(MainViewModel owner, BladeViewModel from, CrashItem c)
    {
        var d = c.Driver;
        var target = d is { DeviceName.Length: > 0 } ? d.DeviceName : "";
        owner.OpenApp(DriverFinderPageViewModel.AppKeyName);
        if (owner.AppPage(DriverFinderPageViewModel.AppKeyName) is not DriverFinderPageViewModel page) return Task.CompletedTask;
        var hardware = c.Confidence == CauseConfidence.Hardware;
        if (!hardware) page.Chips.FirstOrDefault(ch => ch.Key == "all")?.Command.Execute(null);
        owner.SearchText = target;
        var finding = d is { DeviceInstanceId.Length: > 0 }
            ? page.Scan?.Findings.FirstOrDefault(f => string.Equals(f.Device?.InstanceId, d.DeviceInstanceId, StringComparison.OrdinalIgnoreCase))
            : null;
        if (finding is not null)
        {
            owner.ShowBlade(DriverFindingBlade(owner, page, finding));
            return Task.CompletedTask;
        }
        var name = target.Length > 0 ? target : c.CauseModule;
        owner.ShowStatus(hardware
            ? "A hardware error is not fixed by a driver, but a BIOS or firmware update can be: press Scan and look under BIOS and firmware on the Updates tab."
            : target.Length == 0
                ? $"{c.CauseModule} is not tied to a device Driver Finder lists" + (d is { Company.Length: > 0 } ? $"; updates for it come from {d.Company}." : ".")
                : page.Scan is null
                    ? $"Press Scan to look for a newer driver for {name}."
                    : $"{name} was not in the last scan; press Scan to look again.");
        return Task.CompletedTask;
    }

    /// <summary>Plain text for "Copy details": everything on the blade, with no personal data.</summary>
    internal static string CrashDetails(CrashItem c)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{BugCheckTable.Title(c.Code)}");
        sb.AppendLine($"{(c.TimeIsCrashTime ? "Crashed at" : "Logged at")}: {c.Time:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("Parameters: " + (c.HasParameters ? string.Join(", ", c.Parameters.Select(p => "0x" + p.ToString("X16"))) : "not recorded"));
        sb.AppendLine("Probably caused by: " + CrashCards.CauseText(c) + " (" + CrashItem.ConfidenceText(c.Confidence) + ")");
        if (c.CauseReason.Length > 0) sb.AppendLine("Why: " + c.CauseReason);
        if (c.Driver is { } d)
            sb.AppendLine("Driver: " + Fmt.Join(d.FileFound ? d.Path : d.FileName, d.Version, d.Company.Length > 0 ? "· " + d.Company : "", d.DeviceName.Length > 0 ? "· " + d.DeviceName : ""));
        sb.AppendLine("Recorded in: " + c.SourcesText);
        if (c.DumpPath.Length > 0) sb.AppendLine("Dump: " + c.DumpPath);
        if (c.ReportFolder.Length > 0) sb.AppendLine("WER report: " + c.ReportFolder);
        sb.AppendLine();
        sb.AppendLine(BugCheckTable.Meaning(c.Code));
        return sb.ToString();
    }
}
