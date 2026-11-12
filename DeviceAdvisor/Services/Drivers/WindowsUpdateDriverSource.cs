using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers;

/// <summary>
/// Windows Update as a driver source: the Windows Update Agent's own search for driver updates that are not
/// installed (what Settings › Windows Update › Advanced options › Optional updates lists). The offers carry the
/// live IUpdate in <see cref="DriverOffer.Payload"/> so the installer can hand them back to the agent.
/// </summary>
public sealed partial class WindowsUpdateDriverSource : IDriverSource
{
    /// <summary>One search at a time through this source (the agent queues them anyway; this keeps COM calls in order).</summary>
    private static readonly object Gate = new();

    public string Key => "wu";
    public string Name => "Windows Update";

    public string Description =>
        "Driver updates Microsoft publishes for this PC's devices through Windows Update — the list Settings shows under Optional updates. Installs go through Windows Update itself.";

    public int Priority => 10;

    // The agent downloads these itself; nothing from this source goes through Driver Finder's own downloader.
    public IReadOnlyList<string> AllowedDownloadHosts { get; } = new[] { ".windowsupdate.com", ".update.microsoft.com", ".delivery.mp.microsoft.com" };

    public string? NotApplicableReason(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices) =>
        Type.GetTypeFromProgID("Microsoft.Update.Session") is null ? "The Windows Update Agent is not available on this system." : null;

    public async Task<DriverSourceResult> QueryAsync(DriverQueryContext context, CancellationToken ct)
    {
        try
        {
            // The agent's Search is a blocking COM call that cannot be cancelled; WaitAsync lets the scan move on.
            var work = Task.Run(() => Search(context, ct), CancellationToken.None);
            return await work.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (COMException ex)
        {
            return DriverSourceResult.Failed(this, WindowsUpdateService.Hresult(ex.HResult), "Windows Update Agent");
        }
        catch (Exception ex)
        {
            return DriverSourceResult.Failed(this, ex.Message, "Windows Update Agent");
        }
    }

    private DriverSourceResult Search(DriverQueryContext context, CancellationToken ct)
    {
        lock (Gate)
        {
            context.Progress?.Report("Asking Windows Update for driver updates (this can take a minute)…");
            var type = Type.GetTypeFromProgID("Microsoft.Update.Session") ?? throw new InvalidOperationException("The Windows Update Agent is not available.");
            dynamic session = Activator.CreateInstance(type)!;
            try
            {
                session.ClientApplicationID = "Device Advisor";
            }
            catch
            {
            }
            const string criteria = "IsInstalled=0 and Type='Driver' and IsHidden=0";
            dynamic result;
            var endpoint = "Windows Update (ServerSelection 2)";
            try
            {
                dynamic searcher = session.CreateUpdateSearcher();
                searcher.Online = true;
                searcher.ServerSelection = 2; // Windows Update itself, not a WSUS server the PC may be pointed at
                ct.ThrowIfCancellationRequested();
                result = searcher.Search(criteria);
            }
            catch (COMException first)
            {
                Log.Warn("app-drivers", "Windows Update driver search with ServerSelection 2 failed (" + WindowsUpdateService.Hresult(first.HResult) + "); retrying with the default service");
                endpoint = "Windows Update (default service)";
                dynamic searcher = session.CreateUpdateSearcher();
                searcher.Online = true;
                ct.ThrowIfCancellationRequested();
                result = searcher.Search(criteria);
            }

            var offers = new List<DriverOffer>();
            int count = result.Updates.Count;
            var skippedOptional = 0;
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    dynamic u = result.Updates.Item(i);
                    var offer = Map(
                        Safe(() => (string)u.Title) ?? "",
                        Safe(() => (string)u.Description) ?? "",
                        Safe(() => (string)u.DriverClass) ?? "",
                        Safe(() => (string)u.DriverHardwareID) ?? "",
                        Safe(() => (string)u.DriverManufacturer) ?? "",
                        Safe(() => (string)u.DriverModel) ?? "",
                        Safe(() => (string)u.DriverProvider) ?? "",
                        Safe<DateTime?>(() => (DateTime)u.DriverVerDate),
                        Safe(() => (long)Convert.ToDecimal(u.MaxDownloadSize)),
                        Safe(() => (bool)u.BrowseOnly),
                        Safe(() => (bool)u.AutoSelectOnWebSites),
                        Safe(() => (string)u.SupportUrl) ?? "",
                        Safe(() => (int)u.InstallationBehavior.RebootBehavior) != 0);
                    if (offer.Importance == DriverImportance.Optional && !context.IncludeOptional)
                    {
                        skippedOptional++;
                        continue;
                    }
                    offer.Payload = u;
                    offers.Add(offer);
                }
                catch
                {
                    // One update the agent cannot describe does not lose the rest.
                }
            }
            var message = offers.Count == 0
                ? "Windows Update has no driver updates for this PC" + (skippedOptional > 0 ? $" ({skippedOptional} optional one(s) hidden by the setting)" : "")
                : $"{offers.Count} driver update(s)" + (skippedOptional > 0 ? $"; {skippedOptional} optional one(s) hidden by the setting" : "");
            Log.Info("app-drivers", "Windows Update: " + message);
            return new DriverSourceResult
            {
                SourceKey = Key,
                SourceName = Name,
                Ok = true,
                Message = message,
                Offers = offers,
                Endpoint = endpoint
            };
        }
    }

    /// <summary>Maps the fields of one IWindowsDriverUpdate to an offer. Pure, so the self-test can run it on plain values.</summary>
    internal static DriverOffer Map(string title, string description, string driverClass, string hardwareId, string manufacturer, string model,
        string provider, DateTime? verDate, long size, bool browseOnly, bool autoSelect, string supportUrl, bool reboot)
    {
        var version = VersionFromTitle(title);
        var category = driverClass.Equals("Firmware", StringComparison.OrdinalIgnoreCase) ? DriverCategory.Firmware : DriverCategory.Driver;
        var offer = new DriverOffer
        {
            SourceKey = "wu",
            SourceName = "Windows Update",
            Title = title.Trim(),
            Description = description.Trim(),
            Category = category,
            Version = version,
            WindowsDriverVersion = version,
            ReleaseDate = verDate?.Date,
            SizeBytes = Math.Max(0, size),
            InstallKind = DriverInstallKind.WindowsUpdate,
            RebootRequired = reboot,
            Importance = browseOnly ? DriverImportance.Optional : DriverImportance.Recommended,
            ClassHint = driverClass.Trim(),
            InfoUrl = supportUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? supportUrl : "",
            OsApplies = "This PC",
            Notes = Fmt.Join(manufacturer.Length > 0 ? "Manufacturer: " + manufacturer + "." : "",
                model.Length > 0 ? "Model: " + model + "." : "",
                provider.Length > 0 ? "Provider: " + provider + "." : "",
                autoSelect ? "Windows Update selects it automatically." : browseOnly ? "Listed under Optional updates." : "")
        };
        if (hardwareId.Trim().Length > 0) offer.HardwareIds.Add(hardwareId.Trim().ToUpperInvariant());
        return offer;
    }

    /// <summary>
    /// Windows Update driver titles end in the driver version ("Intel Corporation - Display - 31.0.101.5590"); the
    /// API has no version field. Firmware titles sometimes end in a plain number ("Dell Inc. - Firmware - 65793").
    /// </summary>
    internal static string VersionFromTitle(string title)
    {
        var m = TitleVersion().Match(title ?? "");
        if (m.Success) return m.Groups[1].Value;
        var n = TitleNumber().Match(title ?? "");
        return n.Success ? n.Groups[1].Value : "";
    }

    [GeneratedRegex(@"(\d+(?:\.\d+){1,3})\s*$")]
    private static partial Regex TitleVersion();

    [GeneratedRegex(@"-\s*(\d{2,})\s*$")]
    private static partial Regex TitleNumber();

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

    /// <summary>Offline checks for the self-test: titles to versions, and the field mapping.</summary>
    public static IEnumerable<(string Check, bool Ok, string Detail)> SelfCheck()
    {
        var titles = new (string Title, string Expected)[]
        {
            ("Intel Corporation - Display - 31.0.101.5590", "31.0.101.5590"),
            ("Realtek Semiconductor Corp. - Extension - 6.0.9600.1", "6.0.9600.1"),
            ("Advanced Micro Devices, Inc. - Display - 31.0.21921.1000", "31.0.21921.1000"),
            ("NVIDIA - Display - 32.0.15.6636", "32.0.15.6636"),
            ("Dell Inc. - Firmware - 65793", "65793"),
            ("Intel - net - 23.60.0.10 ", "23.60.0.10"),
            ("Microsoft - Printer - Generic", "")
        };
        foreach (var (title, expected) in titles)
        {
            var got = VersionFromTitle(title);
            yield return ("title version", got == expected, $"\"{title}\" → \"{got}\" (expected \"{expected}\")");
        }

        var optional = Map("Intel Corporation - Display - 31.0.101.5590", "Intel display driver", "Display", "pci\\ven_8086&dev_a7a0",
            "Intel Corporation", "Intel(R) Iris(R) Xe Graphics", "Intel Corporation", new DateTime(2024, 7, 10), 512L << 20, true, false,
            "https://support.microsoft.com/help/123", false);
        yield return ("map optional", optional.Importance == DriverImportance.Optional && optional.InstallKind == DriverInstallKind.WindowsUpdate
                                      && optional.HardwareIds.SequenceEqual(new[] { "PCI\\VEN_8086&DEV_A7A0" }) && optional.ClassHint == "Display"
                                      && optional.WindowsDriverVersion == "31.0.101.5590" && optional.ReleaseDate == new DateTime(2024, 7, 10),
            $"{optional.Title}: {optional.Importance}, {optional.InstallKind}, ids [{string.Join(", ", optional.HardwareIds)}], class {optional.ClassHint}, " +
            $"version {optional.WindowsDriverVersion}, date {Fmt.Date(optional.ReleaseDate)}");

        var firmware = Map("Dell Inc. - Firmware - 65793", "", "Firmware", "UEFI\\RES_{1A2B}", "Dell Inc.", "System Firmware", "Dell Inc.", null, 0, false, true, "http://x", true);
        yield return ("map firmware", firmware.Category == DriverCategory.Firmware && firmware.Importance == DriverImportance.Recommended
                                      && firmware.InfoUrl.Length == 0 && firmware.RebootRequired,
            $"{firmware.Title}: category {firmware.Category}, importance {firmware.Importance}, info url \"{firmware.InfoUrl}\" (plain http dropped), reboot {firmware.RebootRequired}");
    }
}
