using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>Live Windows Update search and install through the Windows Update Agent COM API (WUApi).</summary>
public static class WindowsUpdateService
{
    public sealed record InstallOutcome(bool Succeeded, bool RebootRequired, string Summary, List<(string Title, string Result)> Results);

    private static readonly object Gate = new();

    public static Task<List<UpdateItem>> SearchAsync(IProgress<string>? progress, CancellationToken ct) =>
        Task.Run(() => Search(progress, ct), ct);

    public static Task<InstallOutcome> InstallAsync(IReadOnlyList<UpdateItem> items, IProgress<string>? progress, CancellationToken ct) =>
        Task.Run(() => Install(items, progress, ct), ct);

    private static List<UpdateItem> Search(IProgress<string>? progress, CancellationToken ct)
    {
        lock (Gate)
        {
            var list = new List<UpdateItem>();
            progress?.Report("Connecting to Windows Update…");
            dynamic session = CreateSession();
            dynamic searcher = session.CreateUpdateSearcher();
            searcher.Online = true;
            try
            {
                // 2 = Windows Update / Microsoft Update service; falls back to the default when not available.
                searcher.ServerSelection = 2;
            }
            catch
            {
            }

            progress?.Report("Searching for available updates (this can take a minute)…");
            ct.ThrowIfCancellationRequested();
            dynamic result = searcher.Search("IsInstalled=0 and IsHidden=0");
            int count = result.Updates.Count;
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    list.Add(Map(result.Updates.Item(i)));
                }
                catch
                {
                }
            }
            return list.OrderByDescending(u => u.IsMandatory).ThenBy(u => SeverityRank(u.Severity)).ThenBy(u => u.Title).ToList();
        }
    }

    private static UpdateItem Map(dynamic u)
    {
        var item = new UpdateItem
        {
            Title = Safe(() => (string)u.Title) ?? "",
            Description = Safe(() => (string)u.Description) ?? "",
            Severity = Safe(() => (string)u.MsrcSeverity) ?? "",
            IsDownloaded = Safe(() => (bool)u.IsDownloaded),
            IsMandatory = Safe(() => (bool)u.IsMandatory),
            EulaAccepted = Safe(() => (bool)u.EulaAccepted, true),
            AutoSelected = Safe(() => (bool)u.AutoSelectOnWebSites),
            SupportUrl = Safe(() => (string)u.SupportUrl) ?? "",
            Id = Safe(() => (string)u.Identity.UpdateID) ?? Guid.NewGuid().ToString(),
            Com = u
        };

        try
        {
            item.SizeBytes = (long)Convert.ToDecimal(u.MaxDownloadSize);
        }
        catch
        {
        }

        try
        {
            var kbs = new List<string>();
            foreach (var kb in u.KBArticleIDs) kbs.Add("KB" + kb);
            item.Kb = string.Join(", ", kbs);
        }
        catch
        {
        }
        if (item.Kb.Length == 0) item.Kb = Regex.Match(item.Title, @"KB\d{6,}", RegexOptions.IgnoreCase).Value.ToUpperInvariant();

        try
        {
            var cats = new List<string>();
            int n = u.Categories.Count;
            for (var i = 0; i < n; i++) cats.Add((string)u.Categories.Item(i).Name);
            item.Categories = string.Join(", ", cats.Distinct());
        }
        catch
        {
        }

        try
        {
            var urls = new List<string>();
            foreach (var url in u.MoreInfoUrls) urls.Add((string)url);
            item.MoreInfoUrl = urls.FirstOrDefault() ?? "";
        }
        catch
        {
        }

        try
        {
            item.Published = ((DateTime)u.LastDeploymentChangeTime).ToLocalTime();
        }
        catch
        {
        }

        try
        {
            int type = u.Type;
            item.Type = type == 2 ? "Driver" : "Software";
        }
        catch
        {
            item.Type = "Software";
        }

        try
        {
            int reboot = u.InstallationBehavior.RebootBehavior;
            item.RebootBehavior = reboot switch { 0 => "Never reboots", 1 => "Always requires restart", 2 => "May request restart", _ => "" };
        }
        catch
        {
        }

        try
        {
            var deadline = u.Deadline;
            if (deadline is DateTime d) item.Deadline = d.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
        catch
        {
        }

        if (item.Type == "Driver")
        {
            item.DriverInfo = string.Join(" · ", new[]
            {
                Safe(() => (string)u.DriverManufacturer),
                Safe(() => (string)u.DriverModel),
                Safe(() => (string)u.DriverProvider),
                Safe(() => "Driver date " + ((DateTime)u.DriverVerDate).ToString("yyyy-MM-dd"))
            }.Where(x => !string.IsNullOrWhiteSpace(x))!);
        }

        item.InstallState = item.IsDownloaded ? "Downloaded, ready to install" : "Not downloaded";
        return item;
    }

    private static InstallOutcome Install(IReadOnlyList<UpdateItem> items, IProgress<string>? progress, CancellationToken ct)
    {
        lock (Gate)
        {
            var results = new List<(string, string)>();
            if (items.Count == 0) return new InstallOutcome(false, false, "No updates selected.", results);

            dynamic session = CreateSession();
            dynamic collection = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl")!)!;
            foreach (var item in items)
            {
                if (item.Com is null) continue;
                dynamic u = item.Com;
                try
                {
                    if (!(bool)u.EulaAccepted) u.AcceptEula();
                }
                catch
                {
                }
                collection.Add(u);
            }

            int count = collection.Count;
            if (count == 0) return new InstallOutcome(false, false, "The selected updates are no longer available.", results);

            try
            {
                if (items.Any(i => !i.IsDownloaded))
                {
                    progress?.Report(count == 1 ? "Downloading update…" : $"Downloading {count} updates…");
                    ct.ThrowIfCancellationRequested();
                    dynamic downloader = session.CreateUpdateDownloader();
                    downloader.Updates = collection;
                    dynamic downloadResult = downloader.Download();
                    int dl = downloadResult.ResultCode;
                    if (dl is not (2 or 3))
                        return new InstallOutcome(false, false, "Download failed: " + ResultText(dl) + " " + Hresult(Safe(() => (int)downloadResult.HResult)), results);
                }

                progress?.Report(count == 1 ? "Installing update…" : $"Installing {count} updates…");
                ct.ThrowIfCancellationRequested();
                dynamic installer = session.CreateUpdateInstaller();
                installer.Updates = collection;
                try
                {
                    installer.AllowSourcePrompts = false;
                    installer.ForceQuiet = true;
                }
                catch
                {
                }
                dynamic installResult = installer.Install();
                int code = installResult.ResultCode;
                bool reboot = installResult.RebootRequired;
                for (var i = 0; i < count; i++)
                {
                    string title = collection.Item(i).Title;
                    int rc = installResult.GetUpdateResult(i).ResultCode;
                    int hr = Safe(() => (int)installResult.GetUpdateResult(i).HResult);
                    results.Add((title, ResultText(rc) + (rc is 4 or 5 ? " " + Hresult(hr) : "")));
                }
                var ok = code is 2 or 3;
                var summary = code switch
                {
                    2 => count == 1 ? "The update was installed." : $"All {count} updates were installed.",
                    3 => "Installation finished with errors. See the per-update results.",
                    4 => "Installation failed. " + Hresult(Safe(() => (int)installResult.HResult)),
                    5 => "Installation was aborted.",
                    _ => "Installation ended with result " + ResultText(code)
                };
                if (reboot) summary += " A restart is required to finish.";
                return new InstallOutcome(ok, reboot, summary, results);
            }
            catch (COMException ex)
            {
                return new InstallOutcome(false, false, Hresult(ex.HResult), results);
            }
        }
    }

    private static dynamic CreateSession()
    {
        var type = Type.GetTypeFromProgID("Microsoft.Update.Session") ?? throw new InvalidOperationException("The Windows Update Agent is not available on this system.");
        dynamic session = Activator.CreateInstance(type)!;
        try
        {
            session.ClientApplicationID = "Device Advisor";
        }
        catch
        {
        }
        return session;
    }

    private static T Safe<T>(Func<T> f, T fallback = default!)
    {
        try
        {
            return f();
        }
        catch
        {
            return fallback;
        }
    }

    private static int SeverityRank(string s) => s switch
    {
        "Critical" => 0,
        "Important" => 1,
        "Moderate" => 2,
        "Low" => 3,
        _ => 4
    };

    public static string ResultText(int code) => code switch
    {
        0 => "Not started",
        1 => "In progress",
        2 => "Succeeded",
        3 => "Succeeded with errors",
        4 => "Failed",
        5 => "Aborted",
        _ => "Unknown (" + code + ")"
    };

    public static string Hresult(int hr)
    {
        if (hr == 0) return "";
        var text = unchecked((uint)hr) switch
        {
            0x80070005 => "Access denied. Run Device Advisor as an administrator.",
            0x80240044 => "Access denied for per-machine updates. Run Device Advisor as an administrator.",
            0x8024402C => "Windows Update could not reach the update servers (name resolution failed).",
            0x80244022 => "The Windows Update service is unavailable (HTTP 503).",
            0x80240022 => "Windows Update failed for all updates.",
            0x80240020 => "An interactive user must be signed in to install this update.",
            0x8024000B => "Windows Update cancelled the operation.",
            0x80240017 => "The update is not applicable to this computer.",
            0x80240016 => "Another installation is in progress. Try again when it completes.",
            0x8024A000 => "Automatic updates could not service the request.",
            0x80070422 => "The Windows Update service is disabled.",
            0x80240438 => "Windows Update could not connect (proxy or network issue).",
            _ => "Windows Update error"
        };
        return $"{text} (0x{unchecked((uint)hr):X8})";
    }
}
