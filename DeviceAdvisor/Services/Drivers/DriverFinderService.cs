using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers;

/// <summary>One complete Driver Finder scan: who the PC is, every device, what each source said, and the findings.</summary>
public sealed class DriverScanResult
{
    public SystemIdentity Identity { get; set; } = new();
    public List<DeviceRecord> Devices { get; set; } = new();
    public List<DriverFinding> Findings { get; set; } = new();
    public List<DriverSourceResult> Sources { get; set; } = new();
    public DateTime Started { get; set; }
    public DateTime Finished { get; set; }
    public string InventoryNote { get; set; } = "";

    /// <summary>True for a scan read back from disk: Windows Update offers then carry no live update to install.</summary>
    [JsonIgnore]
    public bool FromDisk { get; set; }

    [JsonIgnore]
    public int UpdateCount => Findings.Count(f => f.Status is FindingStatus.UpdateAvailable or FindingStatus.NoDriverInstalled);
}

/// <summary>
/// Runs a Driver Finder scan: reads the identity and the device inventory, runs every applicable, enabled source
/// concurrently (each bounded by its own timeout, a failure becoming a Failed row rather than an exception), drops
/// any download link that is not HTTPS on the source's allowed hosts, matches, and saves the result.
/// </summary>
public static class DriverFinderService
{
    public const string AppKey = "app-drivers";
    private const int MaxConcurrent = 4;

    public sealed class Options
    {
        public bool AllowSerial { get; init; }
        public bool IncludeOptional { get; init; } = true;
        public TimeSpan CatalogTtl { get; init; } = TimeSpan.FromHours(24);

        /// <summary>Whether a source (by key) is turned on in Settings; null means every source.</summary>
        public Func<string, bool>? IsEnabled { get; init; }
    }

    // ------------------------------------------------------------------ sources
    private static IReadOnlyList<IDriverSource>? _sources;
    private static readonly List<string> DiscoveryProblems = new();

    /// <summary>Every source class in the assembly (non-abstract IDriverSource with a public parameterless constructor), by Priority.</summary>
    public static IReadOnlyList<IDriverSource> Sources
    {
        get
        {
            if (_sources is not null) return _sources;
            var list = new List<IDriverSource>();
            foreach (var t in SourceTypes())
            {
                try
                {
                    if (Activator.CreateInstance(t) is IDriverSource s) list.Add(s);
                }
                catch (Exception ex)
                {
                    lock (DiscoveryProblems) DiscoveryProblems.Add(t.Name + ": " + (ex.InnerException ?? ex).Message);
                    Log.Warn("app-drivers", "Driver source " + t.Name + " could not be created: " + (ex.InnerException ?? ex).Message);
                }
            }
            _sources = list.OrderBy(s => s.Priority).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
            return _sources;
        }
    }

    /// <summary>Sources that could not be created (the self-test reports them).</summary>
    public static IReadOnlyList<string> SourceProblems
    {
        get
        {
            _ = Sources;
            lock (DiscoveryProblems) return DiscoveryProblems.ToList();
        }
    }

    public static IEnumerable<Type> SourceTypes()
    {
        Type[] types;
        try
        {
            types = typeof(DriverFinderService).Assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t is not null).ToArray()!;
        }
        return types.Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IDriverSource).IsAssignableFrom(t)
                                && t.GetConstructor(Type.EmptyTypes) is { IsPublic: true })
            .OrderBy(t => t.FullName, StringComparer.Ordinal);
    }

    public static IDriverSource? Find(string key) => Sources.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));

    private static TimeSpan TimeoutFor(IDriverSource s) =>
        // A cold Windows Update search routinely takes longer than a vendor catalog download.
        s.Key == "wu" ? TimeSpan.FromSeconds(240) : TimeSpan.FromSeconds(90);

    // ------------------------------------------------------------------ scan
    public static async Task<DriverScanResult> ScanAsync(Options options, IProgress<string>? progress, CancellationToken ct)
    {
        var result = new DriverScanResult { Started = DateTime.Now };
        progress?.Report("Reading this PC's identity and devices…");
        var (identity, devices) = await Task.Run(() => (SystemIdentityReader.Read(), DeviceInventory.Read()), ct).ConfigureAwait(false);
        result.Identity = identity;
        result.Devices = devices;
        result.InventoryNote = DeviceInventory.LastNote;
        ct.ThrowIfCancellationRequested();

        var context = new DriverQueryContext
        {
            Identity = identity,
            Devices = devices,
            Progress = progress,
            AllowSerial = options.AllowSerial,
            IncludeOptional = options.IncludeOptional,
            CatalogTtl = options.CatalogTtl
        };

        var gate = new SemaphoreSlim(MaxConcurrent);
        var tasks = Sources.Select(s => RunOneAsync(s, context, options, gate, progress, ct)).ToList();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        result.Sources = results.ToList();

        progress?.Report("Comparing what the sources offer with what is installed…");
        var priorities = Sources.ToDictionary(s => s.Key, s => s.Priority, StringComparer.OrdinalIgnoreCase);
        var offers = result.Sources.Where(r => r.Ok && r.Applies).SelectMany(r => r.Offers).ToList();
        result.Findings = DriverMatcher.Match(identity, devices, offers, priorities);
        result.Finished = DateTime.Now;
        Log.Info(AppKey, $"Scan finished in {(result.Finished - result.Started).TotalSeconds:0.0} s: {devices.Count} device(s), {offers.Count} offer(s) from " +
                         $"{result.Sources.Count(r => r.Ok && r.Applies)} source(s), {result.UpdateCount} update(s), " +
                         $"{result.Sources.Count(r => !r.Ok)} source(s) failed");
        Save(result);
        return result;
    }

    private static async Task<DriverSourceResult> RunOneAsync(IDriverSource s, DriverQueryContext context, Options options, SemaphoreSlim gate,
        IProgress<string>? progress, CancellationToken ct)
    {
        string? reason;
        try
        {
            reason = options.IsEnabled is not null && !options.IsEnabled(s.Key)
                ? "Turned off in Settings"
                : s.NotApplicableReason(context.Identity, context.Devices);
        }
        catch (Exception ex)
        {
            return DriverSourceResult.Failed(s, "Could not decide whether it applies: " + ex.Message);
        }
        if (reason is not null) return DriverSourceResult.NotApplicable(s, reason);

        await gate.WaitAsync(ct).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        var timeout = TimeoutFor(s);
        DriverSourceResult r;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            progress?.Report("Asking " + s.Name + "…");
            var own = new DriverQueryContext
            {
                Identity = context.Identity,
                Devices = context.Devices,
                AllowSerial = context.AllowSerial,
                IncludeOptional = context.IncludeOptional,
                CatalogTtl = context.CatalogTtl,
                Progress = progress is null ? null : new Progress<string>(m => progress.Report(s.Name + ": " + m))
            };
            r = await s.QueryAsync(own, linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            r = DriverSourceResult.Failed(s, $"No answer within {timeout.TotalSeconds:0} s");
        }
        catch (OperationCanceledException)
        {
            gate.Release();
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn(AppKey, s.Name + " failed: " + ex.Message, ex);
            r = DriverSourceResult.Failed(s, ex.GetType().Name + ": " + ex.Message);
        }
        gate.Release();
        r.Duration = sw.Elapsed;
        r.SourceKey = s.Key;
        if (r.SourceName.Length == 0) r.SourceName = s.Name;
        Sanitise(s, r);
        Log.Info(AppKey, $"{s.Name}: {(r.Ok ? "ok" : "failed")} in {sw.Elapsed.TotalSeconds:0.0} s, {r.Offers.Count} offer(s): {r.Message}");
        return r;
    }

    /// <summary>
    /// The core's own check on what a source returned: every offer is stamped with its source, and a download link
    /// that is not HTTPS on one of the source's allowed hosts is removed (the offer becomes a page link).
    /// </summary>
    internal static void Sanitise(IDriverSource s, DriverSourceResult r)
    {
        foreach (var o in r.Offers)
        {
            o.SourceKey = s.Key;
            if (o.SourceName.Length == 0) o.SourceName = s.Name;
            o.HardwareIds = o.HardwareIds.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim().ToUpperInvariant()).Distinct().ToList();
            if (o.DownloadUrl.Length > 0 && !DriverHttp.IsAllowedHost(o.DownloadUrl, s.AllowedDownloadHosts))
            {
                Log.Warn(AppKey, $"{s.Name}: dropped a download link that is not HTTPS on an allowed host ({SafeHost(o.DownloadUrl)}) for {o.Title}");
                o.Notes = Fmt.Join(o.Notes, "Its download link was not on the maker's own HTTPS site, so Device Advisor dropped it.");
                o.DownloadUrl = "";
                if (o.InstallKind != DriverInstallKind.WindowsUpdate) o.InstallKind = DriverInstallKind.Manual;
            }
            if (o.InfoUrl.Length > 0 && !o.InfoUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) o.InfoUrl = "";
            if (o.InstallKind is not (DriverInstallKind.Manual or DriverInstallKind.WindowsUpdate) && o.DownloadUrl.Length == 0)
                o.InstallKind = DriverInstallKind.Manual;
        }
    }

    private static string SafeHost(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Scheme + "://" + u.Host : "(not a URL)";

    // ------------------------------------------------------------------ the saved report
    public static string LastScanFile => Path.Combine(DriverHttp.Root, "last-scan.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                info =>
                {
                    // Never on disk: the serial number, the live COM object, and the derived "Best" (it repeats Offers[0]).
                    string[] drop = info.Type == typeof(SystemIdentity) ? new[] { nameof(SystemIdentity.SerialNumber) }
                        : info.Type == typeof(DriverOffer) ? new[] { nameof(DriverOffer.Payload) }
                        : info.Type == typeof(DriverFinding) ? new[] { nameof(DriverFinding.Best), nameof(DriverFinding.Title), nameof(DriverFinding.CanInstall) }
                        : Array.Empty<string>();
                    for (var i = info.Properties.Count - 1; i >= 0; i--)
                        if (drop.Contains(info.Properties[i].Name)) info.Properties.RemoveAt(i);
                }
            }
        }
    };

    internal static string Serialize(DriverScanResult r) => JsonSerializer.Serialize(r, JsonOptions);

    internal static DriverScanResult? Deserialize(string json)
    {
        var r = JsonSerializer.Deserialize<DriverScanResult>(json, JsonOptions);
        if (r is null) return null;
        // Findings point at the same device objects as the device list again.
        var byId = r.Devices.GroupBy(d => d.InstanceId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var f in r.Findings)
            if (f.Device is { } d && byId.TryGetValue(d.InstanceId, out var same)) f.Device = same;
        r.FromDisk = true;
        return r;
    }

    public static void Save(DriverScanResult r)
    {
        try
        {
            Directory.CreateDirectory(DriverHttp.Root);
            var tmp = LastScanFile + ".tmp";
            File.WriteAllText(tmp, Serialize(r));
            File.Move(tmp, LastScanFile, true);
        }
        catch (Exception ex)
        {
            Log.Warn(AppKey, "The scan could not be saved: " + ex.Message);
        }
    }

    /// <summary>The last saved scan, or null when there is none or it cannot be read.</summary>
    public static DriverScanResult? LoadLast()
    {
        try
        {
            return File.Exists(LastScanFile) ? Deserialize(File.ReadAllText(LastScanFile)) : null;
        }
        catch (Exception ex)
        {
            Log.Warn(AppKey, "The saved scan could not be read: " + ex.Message);
            return null;
        }
    }
}
