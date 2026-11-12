using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Drivers;

/// <summary>
/// Pairs what the sources offer with the devices in this PC and decides, per device, whether there is a newer
/// driver. A pure function of (identity, devices, offers): no I/O, so the self-test can feed it synthetic data.
///
/// Pairing, strongest first: an offer hardware id equal to one of the device's hardware ids; an exact instance id
/// (Windows Update); an offer hardware id equal to one of the device's compatible ids; a vendor id + device class
/// hint. A BIOS offer without ids is compared with the BIOS version of the machine. Everything else is a
/// model-level package. Within the strongest tier that matched, the newest offer wins; equal versions go to the
/// source with the lower Priority.
/// </summary>
public static class DriverMatcher
{
    private enum Tier
    {
        HardwareId = 0,
        CompatibleId = 1,
        Hint = 2
    }

    private sealed class Candidate
    {
        public required DriverOffer Offer { get; init; }
        public Tier Tier { get; set; }
        public int Rank { get; set; }      // position of the matched id in the device's list: lower is more specific
        public string How { get; set; } = "";
    }

    public static List<DriverFinding> Match(SystemIdentity identity, IReadOnlyList<DeviceRecord> devices, IReadOnlyList<DriverOffer> offers,
        IReadOnlyDictionary<string, int>? sourcePriority = null)
    {
        int Priority(DriverOffer o) => sourcePriority is not null && sourcePriority.TryGetValue(o.SourceKey, out var p) ? p : 100;

        // ---- index the present devices by every id they answer to ---------------------------------------------------
        var present = devices.Where(d => d.IsPresent).ToList();
        var byHardwareId = new Dictionary<string, List<(DeviceRecord Device, int Rank)>>(StringComparer.OrdinalIgnoreCase);
        var byCompatibleId = new Dictionary<string, List<(DeviceRecord Device, int Rank)>>(StringComparer.OrdinalIgnoreCase);
        var byInstance = new Dictionary<string, DeviceRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in present)
        {
            byInstance[d.InstanceId] = d;
            for (var i = 0; i < d.HardwareIds.Count; i++) Add(byHardwareId, d.HardwareIds[i], d, i);
            for (var i = 0; i < d.CompatibleIds.Count; i++) Add(byCompatibleId, d.CompatibleIds[i], d, i);
        }

        var candidates = new Dictionary<DeviceRecord, List<Candidate>>();
        var bios = new List<DriverOffer>();
        var system = new List<DriverOffer>();

        foreach (var offer in offers)
        {
            var hwids = offer.HardwareIds.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()).ToList();
            var matched = false;

            // (4) BIOS: no ids, compared against the machine's own BIOS.
            if (offer.Category == DriverCategory.Bios && hwids.Count == 0 && offer.ForInstanceIds.Count == 0)
            {
                bios.Add(offer);
                continue;
            }

            // (1) hardware ids: a device hardware id beats a device compatible id.
            var hardwareHits = new Dictionary<DeviceRecord, (int Rank, string Id)>();
            var compatibleHits = new Dictionary<DeviceRecord, (int Rank, string Id)>();
            foreach (var h in hwids)
            {
                if (byHardwareId.TryGetValue(h, out var hits))
                    foreach (var (dev, rank) in hits)
                        if (!hardwareHits.TryGetValue(dev, out var best) || rank < best.Rank) hardwareHits[dev] = (rank, h);
                if (byCompatibleId.TryGetValue(h, out var chits))
                    foreach (var (dev, rank) in chits)
                        if (!compatibleHits.TryGetValue(dev, out var best) || rank < best.Rank) compatibleHits[dev] = (rank, h);
            }
            foreach (var (dev, hit) in hardwareHits)
            {
                Attach(dev, new Candidate { Offer = offer, Tier = Tier.HardwareId, Rank = hit.Rank, How = "hardware id " + hit.Id });
                matched = true;
            }
            foreach (var (dev, hit) in compatibleHits)
            {
                if (hardwareHits.ContainsKey(dev)) continue;
                Attach(dev, new Candidate { Offer = offer, Tier = Tier.CompatibleId, Rank = hit.Rank, How = "compatible id " + hit.Id });
                matched = true;
            }

            // (2) exact instance ids (the source searched per device).
            foreach (var instance in offer.ForInstanceIds)
            {
                if (!byInstance.TryGetValue(instance, out var dev)) continue;
                if (hardwareHits.ContainsKey(dev)) continue;
                Attach(dev, new Candidate { Offer = offer, Tier = Tier.HardwareId, Rank = 0, How = "device " + instance });
                matched = true;
            }
            if (matched) continue;

            // An offer that names hardware ids, none of which is in this PC, is for hardware this PC does not have.
            if (hwids.Count > 0 || offer.ForInstanceIds.Count > 0) continue;

            // (3) vendor id + device class.
            if (offer.VendorIdHint.Length > 0)
            {
                var vendor = offer.VendorIdHint.Trim().ToUpperInvariant();
                var pool = present.Where(d => !d.IsSystemPlumbing && string.Equals(d.VendorId, vendor, StringComparison.OrdinalIgnoreCase)).ToList();
                if (offer.ClassHint.Length > 0) pool = pool.Where(d => ClassMatches(d.Class, offer.ClassHint)).ToList();
                else if (pool.Count != 1) pool.Clear(); // a vendor id alone is only trusted when it names exactly one device
                foreach (var dev in pool)
                    Attach(dev, new Candidate
                    {
                        Offer = offer, Tier = Tier.Hint, Rank = 0,
                        How = "vendor " + vendor + (offer.ClassHint.Length > 0 ? " + class " + offer.ClassHint : "")
                    });
                // Matched or not, it is done: a vendor hint that matches nothing here is for hardware this PC does not have.
                continue;
            }

            // (5) the rest: a model-level package.
            system.Add(offer);
        }

        // ---- one finding per device ---------------------------------------------------------------------------------
        var findings = new List<DriverFinding>();
        foreach (var d in devices)
        {
            if (candidates.TryGetValue(d, out var list) && list.Count > 0)
            {
                findings.Add(DeviceFinding(d, list, Priority));
                continue;
            }
            if (d.IsSystemPlumbing) continue;
            findings.Add(NoOfferFinding(d));
        }

        // ---- BIOS ---------------------------------------------------------------------------------------------------
        if (bios.Count > 0) findings.Add(BiosFinding(identity, bios, Priority));

        // ---- model-level packages (one row per distinct package) ----------------------------------------------------
        foreach (var o in system
                     .GroupBy(o => (o.SourceKey, Title: o.Title.Trim().ToUpperInvariant(), Version: o.Version.Trim().ToUpperInvariant()))
                     .Select(g => g.First()))
            findings.Add(SystemFinding(o));

        return findings;

        void Attach(DeviceRecord dev, Candidate c)
        {
            if (!candidates.TryGetValue(dev, out var l)) candidates[dev] = l = new List<Candidate>();
            if (l.Any(x => ReferenceEquals(x.Offer, c.Offer))) return;
            l.Add(c);
        }
    }

    private static void Add(Dictionary<string, List<(DeviceRecord, int)>> index, string id, DeviceRecord d, int rank)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        if (!index.TryGetValue(id, out var l)) index[id] = l = new List<(DeviceRecord, int)>();
        l.Add((d, rank));
    }

    /// <summary>Device classes as sources write them ("MEDIA", "Media", "Sound") against PNPClass.</summary>
    public static bool ClassMatches(string deviceClass, string hint)
    {
        if (string.Equals(deviceClass, hint, StringComparison.OrdinalIgnoreCase)) return true;
        static string Canon(string c) => c.Trim().ToLowerInvariant() switch
        {
            "sound" or "audio" or "media" => "media",
            "network" or "net" or "ethernet" or "wlan" or "wifi" or "wi-fi" => "net",
            "video" or "graphics" or "display" => "display",
            "bluetooth" => "bluetooth",
            "camera" or "image" or "webcam" => "camera",
            "chipset" or "system" => "system",
            "storage" or "scsiadapter" or "hdc" => "storage",
            "hid" or "hidclass" or "input" => "hidclass",
            "mouse" or "touchpad" => "mouse",
            var other => other
        };
        return Canon(deviceClass) == Canon(hint);
    }

    /// <summary>The version an offer is compared with: its Windows driver form when the source gave one.</summary>
    public static string ComparableVersion(DriverOffer o) => o.WindowsDriverVersion.Length > 0 ? o.WindowsDriverVersion : o.Version;

    /// <summary>True when <paramref name="a"/> should be preferred over <paramref name="b"/>: newer, or equal and from a higher-priority source.</summary>
    private static bool Better(DriverOffer a, DriverOffer b, Func<DriverOffer, int> priority)
    {
        var c = DriverVersion.Compare(ComparableVersion(a), ComparableVersion(b));
        if (c is null && a.ReleaseDate is { } da && b.ReleaseDate is { } db && da.Date != db.Date) c = da.CompareTo(db);
        if (c is > 0) return true;
        if (c is < 0) return false;
        // Same version (or nothing to tell them apart): a real download beats a page link, then the source priority.
        var ka = a.InstallKind == DriverInstallKind.Manual ? 1 : 0;
        var kb = b.InstallKind == DriverInstallKind.Manual ? 1 : 0;
        if (ka != kb) return ka < kb;
        return priority(a) < priority(b);
    }

    private static List<DriverOffer> Order(IEnumerable<DriverOffer> offers, Func<DriverOffer, int> priority)
    {
        // Pick the best by pairwise comparison (version shapes need not sort transitively), the rest newest-dated first.
        var pool = offers.ToList();
        var ordered = new List<DriverOffer>(pool.Count);
        while (pool.Count > 0)
        {
            var best = pool[0];
            foreach (var o in pool.Skip(1))
                if (Better(o, best, priority)) best = o;
            ordered.Add(best);
            pool.Remove(best);
        }
        return ordered;
    }

    // ------------------------------------------------------------------ device findings
    private static DriverFinding DeviceFinding(DeviceRecord d, List<Candidate> list, Func<DriverOffer, int> priority)
    {
        var tier = list.Min(c => c.Tier);
        var top = list.Where(c => c.Tier == tier).ToList();
        var rest = list.Where(c => c.Tier != tier).OrderBy(c => c.Tier).Select(c => c.Offer);
        var orderedTop = Order(top.Select(c => c.Offer), priority);
        var best = orderedTop[0];
        var how = top.First(c => ReferenceEquals(c.Offer, best)).How;

        var f = new DriverFinding
        {
            Device = d,
            Offers = orderedTop.Concat(Order(rest, priority)).ToList(),
            InstalledVersion = d.DriverVersion,
            InstalledDate = d.DriverDate,
            LatestVersion = DisplayVersion(best),
            LatestDate = best.ReleaseDate,
            MatchedBy = how
        };

        var offered = ComparableVersion(best);
        var manualOnly = f.Offers.All(o => o.InstallKind == DriverInstallKind.Manual && o.DownloadUrl.Length == 0);
        if (d.HasNoDriver)
        {
            f.Status = FindingStatus.NoDriverInstalled;
            f.Summary = $"No driver is installed ({DeviceInventory.ProblemText(d.ProblemCode == 0 ? 28 : d.ProblemCode).ToLowerInvariant()}). " +
                        $"{best.SourceName} has {Describe(best)}" + (manualOnly ? " on its support page." : ".");
            return f;
        }

        var c = DriverVersion.Compare(offered, d.DriverVersion);
        if (c is null && offered.Length > 0 && d.DriverVersion.Length > 0)
        {
            // Versions the comparer will not line up: dates decide, with a two-day margin for timezone noise.
            if (best.ReleaseDate is { } od && d.DriverDate is { } id)
            {
                var days = (od.Date - id.Date).TotalDays;
                c = days >= 2 ? 1 : days <= -2 ? -1 : 0;
            }
        }
        if (c is null && best.InstallKind == DriverInstallKind.WindowsUpdate)
            c = 1; // Windows Update only offers a driver it ranks above the installed one.

        if (c is null)
        {
            f.Status = FindingStatus.CheckManually;
            f.Summary = manualOnly
                ? $"{best.SourceName} lists a support page for this device; compare the installed {Ver(d.DriverVersion)} with it yourself."
                : $"{best.SourceName} lists {Describe(best)}, but its version cannot be compared with the installed {Ver(d.DriverVersion)}. Check the release notes.";
            return f;
        }
        if (c > 0)
        {
            f.Status = FindingStatus.UpdateAvailable;
            f.Summary = $"Newer driver from {best.SourceName}: {DisplayVersion(best)}{DateText(best.ReleaseDate)}; " +
                        $"installed {Ver(d.DriverVersion)}{DateText(d.DriverDate)}." + (manualOnly ? " Download it from the maker's page." : "");
        }
        else if (c == 0)
        {
            f.Status = FindingStatus.UpToDate;
            f.Summary = $"Up to date: {Ver(d.DriverVersion)} is the newest {best.SourceName} lists.";
        }
        else
        {
            f.Status = FindingStatus.InstalledIsNewer;
            f.Summary = $"The installed {Ver(d.DriverVersion)} is newer than anything listed (best: {DisplayVersion(best)} from {best.SourceName}).";
        }
        return f;
    }

    private static DriverFinding NoOfferFinding(DeviceRecord d)
    {
        var f = new DriverFinding
        {
            Device = d,
            InstalledVersion = d.DriverVersion,
            InstalledDate = d.DriverDate
        };
        if (!d.IsPresent)
        {
            f.Status = FindingStatus.NotFound;
            f.Summary = "Not connected right now" + (d.InfName.Length > 0 ? $"; it last used {d.InfName}." : ".") + " Connect it and scan again to check it.";
        }
        else if (d.HasNoDriver)
        {
            f.Status = FindingStatus.MissingNoOffer;
            f.Summary = $"{DeviceInventory.ProblemText(d.ProblemCode == 0 ? 28 : d.ProblemCode)}, and no source lists a driver for it. " +
                        "Try Windows Update's optional updates or the maker's support page" +
                        (d.HardwareIds.Count > 0 ? $" with the hardware id {d.HardwareIds[0]}." : ".");
        }
        else
        {
            f.Status = FindingStatus.NotFound;
            f.Summary = d.IsInboxDriver
                ? $"Uses the driver that comes with Windows ({Ver(d.DriverVersion)}); no source lists a maker's driver for it."
                : $"No source lists a driver for this device; the installed {Fmt.Join(d.DriverProvider, Ver(d.DriverVersion))} stays as it is.";
        }
        return f;
    }

    // ------------------------------------------------------------------ BIOS and model-level packages
    private static DriverFinding BiosFinding(SystemIdentity identity, List<DriverOffer> offers, Func<DriverOffer, int> priority)
    {
        var ordered = Order(offers, priority);
        var best = ordered[0];
        var f = new DriverFinding
        {
            Offers = ordered,
            InstalledVersion = identity.BiosVersion,
            InstalledDate = identity.BiosDate,
            LatestVersion = DisplayVersion(best),
            LatestDate = best.ReleaseDate,
            MatchedBy = "model (BIOS version " + (identity.BiosVersion.Length > 0 ? identity.BiosVersion : "unknown") + ")"
        };
        var c = DriverVersion.Compare(ComparableVersion(best), identity.BiosVersion);
        if (c is null && best.ReleaseDate is { } od && identity.BiosDate is { } id)
        {
            var days = (od.Date - id.Date).TotalDays;
            c = days >= 2 ? 1 : days <= -2 ? -1 : 0;
        }
        if (c is > 0)
        {
            f.Status = FindingStatus.UpdateAvailable;
            f.Summary = $"Newer BIOS from {best.SourceName}: {DisplayVersion(best)}{DateText(best.ReleaseDate)}; this PC runs {Ver(identity.BiosVersion)}{DateText(identity.BiosDate)}.";
        }
        else if (c == 0)
        {
            f.Status = FindingStatus.UpToDate;
            f.Summary = $"The BIOS is up to date: {Ver(identity.BiosVersion)} is the newest {best.SourceName} lists.";
        }
        else if (c is < 0)
        {
            f.Status = FindingStatus.InstalledIsNewer;
            f.Summary = $"The BIOS {Ver(identity.BiosVersion)} is newer than the {DisplayVersion(best)} {best.SourceName} lists.";
        }
        else
        {
            f.Status = FindingStatus.SystemPackage;
            f.Summary = $"{best.SourceName} lists BIOS {DisplayVersion(best)}{DateText(best.ReleaseDate)}; this PC runs {Ver(identity.BiosVersion)}. " +
                        "The two versions cannot be compared automatically, so check the release notes.";
        }
        return f;
    }

    private static DriverFinding SystemFinding(DriverOffer o)
    {
        var f = new DriverFinding
        {
            Offers = new List<DriverOffer> { o },
            LatestVersion = DisplayVersion(o),
            LatestDate = o.ReleaseDate,
            MatchedBy = "model"
        };
        var what = o.Category switch
        {
            DriverCategory.Bios => "BIOS",
            DriverCategory.Firmware => "Firmware",
            DriverCategory.Application => "Utility",
            DriverCategory.Driver => "Driver package",
            _ => "Package"
        };
        if (o.InstallKind == DriverInstallKind.Manual && o.DownloadUrl.Length == 0 && o.Version.Length == 0)
        {
            f.Status = FindingStatus.CheckManually;
            f.Summary = $"{o.SourceName} lists {o.Title} on its support page only.";
        }
        else
        {
            f.Status = FindingStatus.SystemPackage;
            f.Summary = $"{what} for this model from {o.SourceName}: {Describe(o)}{DateText(o.ReleaseDate)}" +
                        (o.ClassHint.Length > 0 ? $" ({o.ClassHint})" : "") +
                        ". It is not tied to one device, so Device Advisor cannot tell whether it is already installed.";
        }
        return f;
    }

    // ------------------------------------------------------------------ text
    public static string DisplayVersion(DriverOffer o) =>
        o.Version.Length > 0
            ? o.Version + (o.WindowsDriverVersion.Length > 0 && !string.Equals(o.WindowsDriverVersion, o.Version, StringComparison.OrdinalIgnoreCase) ? " (" + o.WindowsDriverVersion + ")" : "")
            : o.WindowsDriverVersion;

    private static string Describe(DriverOffer o)
    {
        var v = DisplayVersion(o);
        return v.Length > 0 && !o.Title.Contains(v, StringComparison.OrdinalIgnoreCase) ? o.Title + " " + v : o.Title;
    }

    private static string Ver(string v) => v.Length > 0 ? v : "(unknown version)";

    private static string DateText(DateTime? d) => d is null ? "" : " (" + Fmt.Date(d) + ")";
}
