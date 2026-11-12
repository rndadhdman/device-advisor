using System.Globalization;
using System.IO;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Drivers;
using DeviceAdvisor.ViewModels.Apps;

namespace DeviceAdvisor.ViewModels;

/// <summary>The blades Driver Finder opens: a device or package finding, a source, a driver backup, a driver store package.</summary>
public static partial class BladeFactory
{
    /// <summary>Called from <see cref="FromAppRow"/> for the Driver Finder row types.</summary>
    internal static BladeViewModel? DriverFinderRow(MainViewModel owner, DriverFinderPageViewModel page, object? tag) => tag switch
    {
        DriverFinding f => DriverFindingBlade(owner, page, f),
        DriverSourceResult s => DriverSourceBlade(owner, page, s),
        DriverBackupInfo b => DriverBackupBlade(owner, page, b),
        DriverStorePackage p => DriverStorePackageBlade(owner, page, p),
        _ => null
    };

    // ================================================================== a finding (a device, the BIOS, a model-level package)
    public static BladeViewModel DriverFindingBlade(MainViewModel owner, DriverFinderPageViewModel page, DriverFinding f)
    {
        var d = f.Device;
        var best = f.Best;
        var b = new BladeViewModel(owner, "", f.Title.Length > 0 ? f.Title : "Package")
        {
            TypeKey = "driverfinding",
            Glyph = page.Glyph,
            Breadcrumb = "Apps  ›  " + page.Title,
            Subtitle = d is not null
                ? Fmt.Join(DriverFinderPageViewModel.ClassLabel(d.Class), "·", d.DriverProvider, d.DriverVersion)
                : best is not null ? DriverFinderPageViewModel.CategoryText(best.Category) + " · " + best.SourceName : "",
            Status = DriverFinderPageViewModel.RowStatusFor(f),
            StatusText = DriverFinderPageViewModel.StatusText(f)
        };

        b.Group("What was found", "", expanded: true);
        var summary = b.AddSection();
        summary.Text = f.Summary + (page.LastResult(f) is { } last ? "\n\nLast action: " + last : "");
        b.AddSection("Comparison")
            .AddAlways("Status", DriverFinderPageViewModel.StatusText(f), DriverFinderPageViewModel.RowStatusFor(f))
            .Add("Installed", Fmt.Join(f.InstalledVersion, f.InstalledDate is null ? "" : "(" + Fmt.Date(f.InstalledDate) + ")"))
            .Add("Latest listed", Fmt.Join(f.LatestVersion, f.LatestDate is null ? "" : "(" + Fmt.Date(f.LatestDate) + ")"))
            .Add("Matched by", f.MatchedBy);

        if (d is not null)
        {
            var g = b.Group("Device", "");
            g.Summary = d.Status;
            b.AddSection()
                .AddAlways("Name", d.Name)
                .Add("Class", Fmt.Join(DriverFinderPageViewModel.ClassLabel(d.Class), d.Class.Length > 0 && !string.Equals(d.Class, DriverFinderPageViewModel.ClassLabel(d.Class), StringComparison.OrdinalIgnoreCase) ? "(" + d.Class + ")" : ""))
                .Add("Manufacturer", d.Manufacturer)
                .AddAlways("State", d.Status, d.ProblemCode != 0 ? RowStatus.Warning : d.IsPresent ? RowStatus.Good : RowStatus.Info)
                .Add("Problem", d.ProblemCode != 0 ? DeviceInventory.ProblemText(d.ProblemCode) : null, RowStatus.Warning)
                .AddAlways("Instance id", d.InstanceId)
                .Add("Bus", d.Bus.ToString())
                .Add("Vendor / product id", d.VendorId.Length > 0 ? d.VendorId + (d.ProductId.Length > 0 ? " / " + d.ProductId : "") : null)
                .Add("Subsystem", d.SubsystemId)
                .Add("Revision", d.Revision);
            b.AddSection("Hardware ids").Text = d.HardwareIds.Count > 0 ? string.Join("\n", d.HardwareIds) : "None reported.";
            if (d.CompatibleIds.Count > 0) b.AddSection("Compatible ids").Text = string.Join("\n", d.CompatibleIds.Take(12)) + (d.CompatibleIds.Count > 12 ? $"\n… and {d.CompatibleIds.Count - 12} more" : "");

            var dg = b.Group("Installed driver", "");
            dg.Summary = d.DriverVersion.Length > 0 ? d.DriverProvider + " " + d.DriverVersion : d.HasNoDriver ? "None" : "Not reported";
            b.AddSection()
                .AddAlways("Version", d.DriverVersion.Length > 0 ? d.DriverVersion : d.HasNoDriver ? "No driver installed" : "Not reported", d.HasNoDriver ? RowStatus.Critical : RowStatus.None)
                .Add("Date", Fmt.Date(d.DriverDate))
                .Add("Provider", d.DriverProvider)
                .Add("INF", d.InfName.Length > 0 ? d.InfName + (d.IsThirdPartyPackage ? " (third-party package in the driver store)" : d.IsInboxDriver ? " (comes with Windows)" : "") : null)
                .Add("Signed", d.InfName.Length > 0 ? (d.IsSigned ? "Yes" : "No") : null, d.InfName.Length > 0 && !d.IsSigned ? RowStatus.Warning : RowStatus.None)
                .Add("Signer", d.Signer);
        }

        // ---- every offer from every source ----------------------------------------------------------------------------
        var og = b.Group("Offers", "", expanded: f.Offers.Count > 0);
        og.Summary = f.Offers.Count == 0 ? "No source lists anything" : f.Offers.Count + " offer(s) from " + f.Offers.Select(o => o.SourceName).Distinct().Count() + " source(s)";
        if (f.Offers.Count == 0)
            b.AddSection().Text = "No source this scan asked lists a driver for it. The Sources tab shows which sources applied and what each answered.";
        var i = 0;
        foreach (var o in f.Offers)
        {
            var title = (i++ == 0 ? "Best: " : "") + o.SourceName + " · " + (o.Title.Length > 0 ? o.Title : DriverMatcher.DisplayVersion(o));
            b.AddSection(title)
                .Add("Version", DriverMatcher.DisplayVersion(o))
                .Add("Released", Fmt.Date(o.ReleaseDate))
                .Add("Category", DriverFinderPageViewModel.CategoryText(o.Category))
                .Add("Importance", o.Importance.ToString())
                .Add("Size", o.SizeBytes > 0 ? Fmt.Bytes(o.SizeBytes) : null)
                .AddAlways("How it installs", DriverFinderPageViewModel.KindText(o))
                .Add("Restart", o.RebootRequired ? "Needed" : null)
                .Add("For", o.OsApplies)
                .Add("Download", o.DownloadUrl)
                .Add("Page", o.InfoUrl)
                .Add("Hash", o.Sha256.Length > 0 ? "SHA-256 " + o.Sha256 : o.Sha1.Length > 0 ? "SHA-1 " + o.Sha1 : o.Md5.Length > 0 ? "MD5 " + o.Md5 : null)
                .Add("Hardware ids", o.HardwareIds.Count > 0 ? string.Join(", ", o.HardwareIds.Take(4)) + (o.HardwareIds.Count > 4 ? $" (+{o.HardwareIds.Count - 4})" : "") : null)
                .Add("Description", Fmt.Truncate(o.Description, 400))
                .Add("Notes", o.Notes);
        }

        // ---- actions ---------------------------------------------------------------------------------------------------
        b.Group("Actions", "", expanded: true);
        var installRefusal = !owner.IsElevated
            ? "Installing drivers needs administrator rights. Use “Restart as administrator”, or Download only."
            : f.Status is FindingStatus.UpToDate or FindingStatus.InstalledIsNewer
                ? "The installed version is already the newest listed; there is nothing newer to install."
                : DriverInstaller.InstallRefusal(f, page.AllowFirmware, page.FromDisk);
        b.Add(new BladeAction("Install this", "", () => page.InstallAsync(new[] { f }, b), isPrimary: true,
            disabledReason: best is null ? "No source offers a package for it." : installRefusal));
        b.Add(new BladeAction("Download only", "", () => page.DownloadOnlyAsync(new[] { f }, b),
            disabledReason: DriverInstaller.DownloadRefusal(f)));
        b.Add(new BladeAction("Open vendor page", "", () =>
        {
            var r = page.OpenVendorPage(f);
            if (!r.Ok) b.SetMessage(r);
            return Task.CompletedTask;
        }, disabledReason: f.Offers.Any(o => o.InfoUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ? null : "No source gives a web page for it."));
        if (d is not null)
        {
            b.Add(new BladeAction("Back up this driver", "", () => page.BackupDeviceAsync(f, b),
                disabledReason: d.IsThirdPartyPackage ? null : "Only third-party driver packages (oemNN.inf) can be backed up; this device uses Windows' own driver or none."));
            b.Add(new BladeAction("Open Device Manager", "", () =>
            {
                ManagementService.Open("devmgmt.msc");
                return Task.CompletedTask;
            }));
            b.Add(Copy(b, "Copy hardware id", () => d.HardwareIds.FirstOrDefault() ?? d.InstanceId));
        }
        if (f.Offers.Any(o => o.InstallKind == DriverInstallKind.WindowsUpdate) || f.Status is FindingStatus.MissingNoOffer)
            b.Add(new BladeAction("Windows Update settings", "", () =>
            {
                ManagementService.Open("ms-settings:windowsupdate-optionalupdates");
                return Task.CompletedTask;
            }));
        b.EndGroup();
        return b;
    }

    // ================================================================== a source
    public static BladeViewModel DriverSourceBlade(MainViewModel owner, DriverFinderPageViewModel page, DriverSourceResult r)
    {
        var source = DriverFinderService.Find(r.SourceKey);
        var b = new BladeViewModel(owner, "", r.SourceName.Length > 0 ? r.SourceName : r.SourceKey)
        {
            TypeKey = "driversource",
            Glyph = page.Glyph,
            Breadcrumb = "Apps  ›  " + page.Title + "  ›  Sources",
            Subtitle = !r.Applies ? "Does not apply" : r.Ok ? r.Offers.Count + " offer(s)" : "Failed",
            Status = !r.Applies ? RowStatus.Info : r.Ok ? RowStatus.Good : RowStatus.Critical,
            StatusText = !r.Applies ? "Not applicable" : r.Ok ? "OK" : "Failed"
        };
        b.Group("Answer", "", expanded: true);
        b.AddSection().Text = r.Message.Length > 0 ? r.Message : "No message.";
        b.AddSection("Details")
            .AddAlways("Key", r.SourceKey)
            .Add("What it is", source?.Description)
            .AddAlways("Applies to this PC", r.Applies ? "Yes" : "No")
            .AddAlways("Result", !r.Applies ? "Not asked" : r.Ok ? "Answered" : "Failed", r.Ok ? RowStatus.None : RowStatus.Critical)
            .Add("Time", r.Duration > TimeSpan.Zero ? r.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s" : null)
            .Add("Endpoint", r.Endpoint)
            .Add("Priority", source?.Priority.ToString(CultureInfo.InvariantCulture))
            .Add("Downloads allowed from", source is null ? null : string.Join(", ", source.AllowedDownloadHosts));

        if (r.Offers.Count > 0)
        {
            var g = b.Group("Offers", "");
            g.Summary = r.Offers.Count + " offer(s)";
            var s = b.AddSection();
            foreach (var o in r.Offers.OrderBy(o => o.Category).ThenBy(o => o.Title, StringComparer.OrdinalIgnoreCase).Take(60))
                s.AddAlways(o.Title.Length > 0 ? o.Title : "(untitled)",
                    Fmt.Join(DriverMatcher.DisplayVersion(o), Fmt.Date(o.ReleaseDate), "·", DriverFinderPageViewModel.CategoryText(o.Category), "·", DriverFinderPageViewModel.KindText(o)));
            if (r.Offers.Count > 60) s.AddAlways("…", $"and {r.Offers.Count - 60} more");
        }

        b.Group("Actions", "", expanded: true);
        b.Add(new BladeAction("Scan again", "", () => page.ScanAsync(), isPrimary: true));
        if (r.Endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            b.Add(Copy(b, "Copy endpoint", () => r.Endpoint));
        b.EndGroup();
        return b;
    }

    // ================================================================== a driver backup
    public static BladeViewModel DriverBackupBlade(MainViewModel owner, DriverFinderPageViewModel page, DriverBackupInfo backup)
    {
        var b = new BladeViewModel(owner, "", "Driver backup · " + Fmt.DateTime(backup.Created))
        {
            TypeKey = "driverbackup",
            Glyph = page.Glyph,
            Breadcrumb = "Apps  ›  " + page.Title + "  ›  Backups",
            Subtitle = backup.PackageCount + " package(s) · " + Fmt.Bytes(backup.SizeBytes),
            Status = backup.PackageCount > 0 ? RowStatus.Good : RowStatus.Warning,
            StatusText = backup.PackageCount > 0 ? "Can be restored" : "Empty"
        };
        b.Group("Backup", "", expanded: true);
        b.AddSection()
            .AddAlways("Created", Fmt.DateTime(backup.Created))
            .AddAlways("Reason", backup.Reason.Length > 0 ? backup.Reason : "Not recorded")
            .Add("PC", Fmt.Join(backup.MachineName, backup.SystemModel.Length > 0 ? "· " + backup.SystemModel : ""))
            .AddAlways("Packages", backup.PackageCount.ToString(CultureInfo.InvariantCulture))
            .AddAlways("Size", Fmt.Bytes(backup.SizeBytes))
            .AddAlways("Folder", backup.Folder + (backup.IsExternal ? (Directory.Exists(backup.Folder) ? "  (outside the app's folder)" : "  (not available now)") : ""));
        b.AddSection("How restoring works").Text =
            "Restore adds every package in the backup back to the Windows driver store with pnputil /add-driver … /subdirs /install, " +
            "and Windows installs each on the devices it fits when it ranks it best. Restoring one package does the same for that package only. " +
            "Both need administrator rights.";

        var g = b.Group("Packages", "", expanded: backup.Entries.Count <= 12);
        g.Summary = backup.Entries.Count + " package(s)";
        var restoreReason = owner.IsElevated ? null : "Restoring drivers needs administrator rights. Use “Restart as administrator”.";
        foreach (var e in backup.Entries.OrderBy(e => e.ClassName, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.OriginalName, StringComparer.OrdinalIgnoreCase))
        {
            var captured = e;
            b.AddSection(e.OriginalName + " (" + e.PublishedName + ")")
                .Add("Version", Fmt.Join(e.Version, e.Date is null ? "" : "(" + Fmt.Date(e.Date) + ")"))
                .Add("Provider", e.Provider)
                .Add("Class", e.ClassName)
                .Add("Used by", e.Devices.Count > 0 ? string.Join(", ", e.Devices.Take(4)) + (e.Devices.Count > 4 ? $" (+{e.Devices.Count - 4})" : "") : "No device at backup time")
                .Add("Folder", e.SubFolder);
            if (backup.Entries.Count <= 40)
                b.Add(new BladeAction("Restore " + e.OriginalName, "", () => page.RestoreEntryAsync(backup, captured, b),
                    confirm: $"Add {e.OriginalName} {e.Version} back to the driver store and install it on the devices it fits?", disabledReason: restoreReason));
        }

        b.Group("Actions", "", expanded: true);
        var present = Directory.Exists(backup.Folder);
        var otherPc = backup.IsFromOtherPc
            ? $"\n\nThis backup was made on {backup.MachineName}" + (backup.SystemModel.Length > 0 ? $" ({backup.SystemModel})" : "") +
              ". Packages for hardware this PC has are installed on it; the rest are only added to the driver store and are used if that hardware is connected later."
            : backup.IsLooseFolder
                ? "\n\nThis is a folder of driver files without a Device Advisor manifest. Only install drivers you trust: every .inf in it and its subfolders is added."
                : "";
        b.Add(new BladeAction("Restore this backup", "", () => page.RestoreBackupAsync(backup, b), isPrimary: true,
            confirm: $"Restore {backup.PackageCount} driver package(s) from {backup.Folder}?\n\nEach is added to the driver store and installed on the devices it fits. Windows keeps a newer driver where it ranks it better. A restart may be needed." + otherPc,
            disabledReason: !present ? "The folder is not there (is the drive plugged in?)." : backup.PackageCount == 0 ? "This backup holds no packages." : restoreReason));
        b.Add(OpenFolder("Open folder", "", backup.Folder, disabledReason: present ? null : "The folder is not there (is the drive plugged in?)."));
        if (backup.IsExternal)
            b.Add(new BladeAction("Remove from list", "", () => page.DeleteOrForgetAsync(new[] { backup }, b)));
        else
            b.Add(new BladeAction("Delete this backup", "", () => page.DeleteOrForgetAsync(new[] { backup }, b), isDestructive: true));
        b.EndGroup();
        return b;
    }

    // ================================================================== a driver store package
    public static BladeViewModel DriverStorePackageBlade(MainViewModel owner, DriverFinderPageViewModel page, DriverStorePackage p)
    {
        var b = new BladeViewModel(owner, "", p.OriginalName.Length > 0 ? p.OriginalName : p.PublishedName)
        {
            TypeKey = "driverstorepackage",
            Glyph = page.Glyph,
            Breadcrumb = "Apps  ›  " + page.Title + "  ›  Driver store",
            Subtitle = Fmt.Join(p.Provider, p.Version),
            Status = p.IsSuperseded ? RowStatus.Warning : p.InUse ? RowStatus.Good : RowStatus.Info,
            StatusText = p.IsSuperseded ? "Superseded" : p.InUse ? "In use" : "Not in use"
        };
        b.Group("Package", "", expanded: true);
        b.AddSection()
            .AddAlways("Published name", p.PublishedName)
            .Add("Original INF", p.OriginalName)
            .Add("Provider", p.Provider)
            .Add("Class", p.ClassName)
            .Add("Version", p.Version)
            .Add("Date", Fmt.Date(p.Date))
            .Add("Signer", p.Signer)
            .AddAlways("In use", p.InUse ? "Yes" : "No")
            .Add("Superseded", p.IsSuperseded ? "Yes: an older version of a package whose newer version is in use; no device uses this one" : null, RowStatus.Warning);
        b.AddSection("Used by").Text = p.Devices.Count > 0 ? string.Join("\n", p.Devices) : "No device (connected now or before) uses it.";

        b.Group("Actions", "", expanded: true);
        b.Add(new BladeAction("Back up all drivers", "", () => page.BackupAllAsync(b), isPrimary: true));
        b.Add(new BladeAction("Remove from the driver store", "", () => page.RemoveSupersededAsync(new[] { p }, b), isDestructive: true,
            disabledReason: !owner.IsElevated ? "Removing packages from the driver store needs administrator rights."
                : !p.IsSuperseded ? "Only superseded packages that no device uses can be removed here."
                : null));
        b.EndGroup();
        return b;
    }
}
