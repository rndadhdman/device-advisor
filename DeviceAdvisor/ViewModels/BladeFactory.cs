using System.IO;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Collectors;
using DeviceAdvisor.Views;

namespace DeviceAdvisor.ViewModels;

/// <summary>Builds the management blade for whatever entity sits behind a table row or card.</summary>
public static partial class BladeFactory
{
    public static string EntityKey(object? tag) => tag switch
    {
        SoftwareItem s => "software|" + s.Name + "|" + s.Version,
        // No part of the key: entity keys can appear in the diagnostics log.
        LicenseItem li => "license|" + li.Product + "|" + li.License + "|" + li.FoundIn + "|" + li.Location,
        UserItem u => "user|" + u.Name,
        StartupItem st => "startup|" + st.Location + "|" + st.Name,
        ServiceItem sv => "service|" + sv.Name,
        UpdateItem up => "update|" + up.Id,
        UpdateHistoryItem h => "history|" + h.Date.Ticks + "|" + h.Title,
        HotfixItem hf => "hotfix|" + hf.Id,
        PrinterItem pr => "printer|" + pr.Name,
        VolumeItem v => "volume|" + v.Drive,
        DiskItem d => "disk|" + d.Index,
        DeviceItem dev => "device|" + dev.DeviceId,
        AdapterItem a => "adapter|" + a.Id,
        ProfileItem p => "profile|" + p.Sid,
        ComplianceControl cc => "control|" + cc.Id,
        ScannerItem sc => "scanner|" + sc.Key,
        ProcessItem pr => "process|" + pr.Pid + "|" + pr.Name,
        ScheduledTaskItem st => "task|" + st.Path,
        WifiProfileItem wf => "wifi|" + wf.Name,
        CleanupItem cl => "cleanup|" + cl.Key,
        FolderSizeItem fs => "folder|" + fs.Path,
        DriverItem dr => "driver|" + dr.DeviceId + "|" + dr.InfName,
        WingetItem wg => "winget|" + wg.Id,
        HostItem ho => "host|" + ho.Ip,
        ThreatItem th => "threat|" + th.ThreatId + "|" + th.Detected?.Ticks + "|" + th.Resources,
        EventItem ev => "event|" + ev.Log + "|" + ev.RecordId,
        CertificateItem ce => "cert|" + ce.StoreLocation + "|" + ce.Store + "|" + ce.Thumbprint,
        WmiSubscriptionItem ws => "wmisub|" + ws.BindingPath,
        PersistenceService.AutorunHook ah => "hook|" + ah.Location + "|" + ah.Name,
        ListenerItem li => "listener|" + li.Protocol + "|" + li.LocalAddress + "|" + li.Port + "|" + li.Pid,
        VulnerabilityItem vu => "vuln|" + vu.Cpe,
        BrowserExtensionItem be => "extension|" + be.Browser + "|" + be.Profile + "|" + be.Id,
        RecycleBinItem rb => "recycled|" + rb.Volume + "|" + rb.Sid + "|" + rb.Id,
        ShadowCopyItem sh => "shadow|" + sh.Id,
        RecoveryToolItem rt => "recovery|" + rt.Key,
        CleanRule cr => "cleanrule|" + cr.Id,
        CleanFile cf => "cleanfile|" + cf.Path,
        BackupRunItem br => "backuprun|" + br.App + "|" + br.RunId,
        SweepRule sr => "sweeprule|" + sr.Id,
        RegistryFinding rf => "regfinding|" + rf.Id,
        DefenderExclusionItem or AsrRuleItem => DefenderEntityKey(tag!),
        UninstallTarget ut => "uninstall|" + ut.Item.Name + "|" + ut.Item.Version,
        LeftoverItem lo => "leftover|" + lo.Kind + "|" + lo.Path,
        CatalogApp ca => "catalogapp|" + (ca.Id.Length > 0 ? ca.Id : ca.Name),
        InstalledPackage ip => "wingetpkg|" + ip.Id,
        DriftChange dc => "drift|" + dc.Category + "|" + dc.Id,
        CrashItem cr => "crash|" + cr.Time.Ticks + "|" + cr.Code,
        _ => ""
    };

    public static BladeViewModel FromRow(MainViewModel owner, ReportSection section, InfoCard? card, TableRow row)
    {
        var blade = row.Tag switch
        {
            SoftwareItem s => Software(owner, s),
            LicenseItem li => License(owner, li),
            UserItem u => User(owner, u),
            StartupItem st => Startup(owner, st),
            ServiceItem sv => Service(owner, sv),
            UpdateItem up => Update(owner, up),
            UpdateHistoryItem h => History(owner, h),
            HotfixItem hf => Hotfix(owner, hf),
            PrinterItem pr => Printer(owner, pr),
            VolumeItem v => Volume(owner, v),
            DiskItem d => Disk(owner, d),
            DeviceItem dev => Device(owner, dev),
            AdapterItem a => Adapter(owner, a),
            ProfileItem p => Profile(owner, p),
            ComplianceControl cc => Control(owner, cc),
            ScannerItem sc => Scanner(owner, sc),
            ProcessItem pr => ProcessBlade(owner, pr),
            ScheduledTaskItem st => TaskBlade(owner, st),
            WifiProfileItem wf => Wifi(owner, wf),
            CleanupItem cl => Cleanup(owner, cl),
            FolderSizeItem fs => Folder(owner, fs),
            DriverItem dr => Driver(owner, dr),
            WingetItem wg => Winget(owner, wg),
            HostItem ho => Host(owner, ho),
            ThreatItem th => Threat(owner, th),
            EventItem ev => Event(owner, ev),
            CertificateItem ce => Certificate(owner, ce),
            WmiSubscriptionItem ws => WmiSubscription(owner, ws),
            PersistenceService.AutorunHook ah => Hook(owner, ah),
            ListenerItem li => Listener(owner, li),
            VulnerabilityItem vu => Vulnerability(owner, vu),
            BrowserExtensionItem be => Extension(owner, be),
            RecycleBinItem rb => Recycled(owner, rb),
            ShadowCopyItem sh => Shadow(owner, sh),
            RecoveryToolItem rt => RecoveryTool(owner, rt),
            DefenderExclusionItem or AsrRuleItem => DefenderBlade(owner, row.Tag!),
            DriftChange dc => DriftChangeBlade(owner, dc),
            CrashItem cr => Crash(owner, cr),
            _ => Generic(owner, section, card, row)
        };
        blade.Glyph = section.Glyph;
        blade.Breadcrumb = section.Title + (card is null ? "" : "  ›  " + card.Title);
        blade.EntityKey = EntityKey(row.Tag);
        blade.Entity = row.Tag;
        if (row.Status != RowStatus.None && !blade.HasStatus)
        {
            blade.Status = row.Status;
            blade.StatusText = row.Status switch { RowStatus.Critical => "Critical", RowStatus.Warning => "Warning", RowStatus.Good => "OK", _ => "Info" };
        }

        return blade;
    }

    public static BladeViewModel FromCardRow(MainViewModel owner, ReportSection section, InfoCard card, InfoRow row)
    {
        var blade = new BladeViewModel(owner, section.Key, row.Label)
        {
            Subtitle = card.Title,
            Glyph = section.Glyph,
            Breadcrumb = section.Title + "  ›  " + card.Title,
            Status = row.Status,
            StatusText = row.Status switch { RowStatus.Critical => "Critical", RowStatus.Warning => "Warning", RowStatus.Good => "OK", RowStatus.Info => "Info", _ => null }
        };
        blade.AddSection().AddAlways(row.Label, row.Value, row.Status);
        var all = blade.AddSection("Everything in " + card.Title);
        foreach (var r in card.Rows) all.AddAlways(r.Label, r.Value, r.Status);
        if (card.HasNote) blade.AddSection("Note").Text = card.Note;
        AddSectionShortcuts(owner, blade, section.Key);
        return blade;
    }

    private static BladeViewModel Generic(MainViewModel owner, ReportSection section, InfoCard? card, TableRow row)
    {
        var blade = new BladeViewModel(owner, section.Key, row.Cells.FirstOrDefault(c => c.Length > 0) ?? section.Title)
        {
            Subtitle = card?.Title ?? section.Title
        };
        var details = blade.AddSection("Details");
        if (card?.Table is not null)
            for (var i = 0; i < card.Table.Columns.Count && i < row.Cells.Length; i++) details.Add(card.Table.Columns[i], row.Cells[i]);
        AddSectionShortcuts(owner, blade, section.Key);
        return blade;
    }

    private static void AddSectionShortcuts(MainViewModel owner, BladeViewModel blade, string key)
    {
        switch (key)
        {
            case "os": blade.Add(Open("About this PC", "\uE946", "ms-settings:about")); blade.Add(Open("Activation settings", "\uE713", "ms-settings:activation")); break;
            case "device": blade.Add(Open("System Information", "\uE946", "msinfo32.exe")); blade.Add(Open("Device Manager", "\uE772", "devmgmt.msc")); break;
            case "cpu": blade.Add(Open("Task Manager", "\uE9D9", "taskmgr.exe")); blade.Add(Open("System Information", "\uE946", "msinfo32.exe")); break;
            case "memory": blade.Add(Open("Task Manager", "\uE9D9", "taskmgr.exe")); blade.Add(Open("Memory Diagnostic", "\uE9D9", "mdsched.exe")); break;
            case "storage": blade.Add(Open("Disk Management", "\uEDA2", "diskmgmt.msc")); blade.Add(Open("Storage settings", "\uE713", "ms-settings:storagesense")); break;
            case "display": blade.Add(Open("Display settings", "\uE713", "ms-settings:display")); blade.Add(Open("Advanced display", "\uE7F4", "ms-settings:display-advanced")); break;
            case "network": blade.Add(Open("Network Connections", "\uE839", "ncpa.cpl")); blade.Add(Open("Network settings", "\uE713", "ms-settings:network")); break;
            case "security": blade.Add(Open("Windows Security", "\uE72E", "windowsdefender:")); blade.Add(Open("Local Security Policy", "\uE8D7", "secpol.msc")); break;
            case "updates": blade.Add(Open("Windows Update settings", "\uE713", "ms-settings:windowsupdate")); break;
            case "users": blade.Add(Open("User Accounts", "\uE77B", "netplwiz.exe")); blade.Add(Open("Local Users and Groups", "\uE716", "lusrmgr.msc")); break;
            case "devices": blade.Add(Open("Device Manager", "\uE772", "devmgmt.msc")); break;
            case "printers": blade.Add(Open("Printers & scanners", "\uE713", "ms-settings:printers")); break;
            case "services": blade.Add(Open("Services console", "\uE90F", "services.msc")); break;
            case "startup": blade.Add(Open("Startup apps", "\uE713", "ms-settings:startupapps")); break;
            case "events": blade.Add(Open("Event Viewer", "\uE7BA", "eventvwr.msc")); break;
            case "listeners": blade.Add(Open("Windows Firewall", "\uE72E", "wf.msc")); blade.Add(Open("Resource Monitor", "\uE9D9", "resmon.exe")); break;
            case "certs": blade.Add(Open("Certificate Manager (machine)", "\uEB95", "certlm.msc")); blade.Add(Open("Certificate Manager (user)", "\uEB95", "certmgr.msc")); break;
            case "persistence": blade.Add(Open("Task Scheduler", "\uE823", "taskschd.msc")); blade.Add(Open("Registry Editor", "\uE8F1", "regedit.exe")); break;
            case "extensions": blade.Add(Open("Windows Security", "\uE72E", "windowsdefender:")); break;
        }
    }

    private static BladeAction Open(string label, string glyph, string target, string? args = null) =>
        new(label, glyph, () =>
        {
            ManagementService.Open(target, args);
            return Task.CompletedTask;
        });

    /// <summary>The companion to <see cref="Open"/> for the "show me where this lives" action.</summary>
    internal static BladeAction OpenFolder(string label, string glyph, string path, bool isPrimary = false, string? disabledReason = null) =>
        new(label, glyph, () =>
        {
            ManagementService.OpenFolder(path);
            return Task.CompletedTask;
        }, isPrimary: isPrimary, disabledReason: disabledReason);

    // ------------------------------------------------------------------ software
    private static BladeViewModel Software(MainViewModel owner, SoftwareItem s)
    {
        var b = new BladeViewModel(owner, "software", s.Name) { Subtitle = Fmt.Join(s.Publisher, s.Version.Length > 0 ? "· " + s.Version : "") };
        b.TypeKey = "software";
        var details = b.Group("Details", "\uE946");
        details.Summary = Fmt.Join(s.Version.Length > 0 ? "Version " + s.Version : "", s.Publisher.Length > 0 ? "· " + s.Publisher : "",
            s.SizeBytes > 0 ? "· " + Fmt.Bytes(s.SizeBytes) : "");
        b.AddSection()
            .Add("Name", s.Name).Add("Version", s.Version).Add("Publisher", s.Publisher).Add("Installed", s.Installed)
            .Add("Size", s.SizeBytes > 0 ? Fmt.Bytes(s.SizeBytes) : null).Add("Source", s.IsStoreApp ? "Microsoft Store" : s.Source + " registry entry")
            .Add("Install location", s.InstallLocation).Add("Install source", s.InstallSource)
            .Add("Package", s.PackageFullName).Add("Product code", s.ProductCode)
            .Add("Windows Installer", s.IsMsi ? "Yes" : null).Add("Registry key", s.RegistryKey);
        b.AddSection("Commands")
            .Add("Uninstall", s.UninstallString).Add("Quiet uninstall", s.QuietUninstallString).Add("Modify / repair", s.ModifyPath)
            .Add("Help link", s.HelpLink).Add("About", s.AboutUrl)
            .Add("Restrictions", string.Join(", ", new[] { s.NoRemove ? "no remove" : "", s.NoModify ? "no modify" : "", s.NoRepair ? "no repair" : "" }.Where(x => x.Length > 0)));
        if (s.Usage is { } usage) SoftwareUsageGroup(b, usage);

        var manage = b.Group("Repair & uninstall", "\uE90F");
        manage.Summary = string.Join(" · ", new[] { s.CanRepair ? "Repair" : "", s.CanUninstall ? "Uninstall" : "" }.Where(x => x.Length > 0).DefaultIfEmpty("No installer commands published"));
        manage.PreferExpanded(false);
        if (s.CanRepair)
            b.Add(new BladeAction("Repair", "\uE90F", () => b.RunAsync("Repairing " + s.Name + "…", () => ManagementService.RepairSoftwareAsync(s)),
                confirm: $"Repair {s.Name}?\n\nThe application's own installer will run; follow any prompts it shows."));
        if (s.CanUninstall)
            b.Add(new BladeAction("Uninstall", "\uE74D", () => b.RunAsync("Uninstalling " + s.Name + "…", () => ManagementService.UninstallSoftwareAsync(s, false)),
                isDestructive: true, confirm: $"Uninstall {s.Name}?\n\nThe application's uninstaller will run. This cannot be undone from Device Advisor.",
                disabledReason: s.NoRemove ? "The publisher marked this application as not removable." : null));
        if (!s.IsStoreApp && (s.QuietUninstallString.Length > 0 || (s.IsMsi && s.ProductCode.Length > 0)))
            b.Add(new BladeAction("Quiet uninstall", "\uE74D", () => b.RunAsync("Uninstalling " + s.Name + " silently…", () => ManagementService.UninstallSoftwareAsync(s, true)),
                isDestructive: true, confirm: $"Uninstall {s.Name} without prompts?\n\nThe application will be removed silently."));
        var links = b.Group("Links", "\uE71B");
        links.Summary = "Install folder, publisher website, Apps & features";
        if (s.InstallLocation.Length > 0 && Directory.Exists(s.InstallLocation))
            b.Add(new BladeAction("Open install folder", "\uE8B7", () => { ManagementService.OpenFolder(s.InstallLocation); return Task.CompletedTask; }));
        if (s.InstallLocation.Length > 0 && Directory.Exists(s.InstallLocation))
            b.Add(new BladeAction("Remove left-overs\u2026", "\uE74D", () =>
            {
                owner.OpenApp("app-unlock", page => (page as Apps.ForceDeletePageViewModel)?.AddPaths(new[] { s.InstallLocation }));
                return Task.CompletedTask;
            }));
        var site = s.AboutUrl.Length > 0 ? s.AboutUrl : s.HelpLink;
        if (site.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            b.Add(Open("Publisher website", "\uE774", site));
        b.Add(Open("Apps & features", "\uE71D", "ms-settings:appsfeatures"));
        b.EndGroup();
        return b;
    }

    private static void SoftwareUsageGroup(BladeViewModel b, SoftwareUsage u)
    {
        var group = b.Group("Usage", "");
        var idle = u.IdleDays is int d && d >= SoftwareUsageService.IdleThresholdDays;
        group.Summary = u.State switch
        {
            UsageState.Used => "Last used " + Fmt.Date(u.LastUsed) + (u.IdleDays is int days ? " · " + Fmt.DaysAgo(u.LastUsed) : ""),
            UsageState.NotSeen => u.IdleDays is int since ? $"No program from it has run in at least {since} days" : "No record of its programs being started",
            UsageState.NoPrograms => "Nothing to run: a runtime, driver, library or add-in",
            _ => "Not known"
        };
        group.Status = idle ? RowStatus.Info : RowStatus.None;
        group.PreferExpanded(idle);

        var lastUsed = u.State switch
        {
            UsageState.Used => Fmt.DateTime(u.LastUsed),
            UsageState.NotSeen => "Not seen",
            UsageState.NoPrograms => "Not applicable",
            _ => "Not known"
        };
        var latest = u.Latest;
        b.AddSection()
            .AddAlways("Last used", lastUsed, idle ? RowStatus.Info : RowStatus.None)
            .Add("Program", latest?.Target)
            .Add("Started from", latest?.Via)
            .Add("Recorded by", latest is null ? null : SoftwareUsageService.SourceName(latest.Source))
            .Add(latest?.Source == UsageSource.UserAssist ? "Times started" : "Times run", latest?.RunCount?.ToString("N0"))
            .Add("Account", latest?.User)
            .Add("Recognised by", u.Folders.Count > 0 ? string.Join("; ", u.Folders) : null);
        if (u.Note.Length > 0) b.AddSection("Why").Text = u.Note;
        if (u.Records.Count > 1)
        {
            var seen = b.AddSection("Programs seen running");
            foreach (var r in u.Records.Take(12))
                seen.Add(r.FileName, Fmt.Join(Fmt.DateTime(r.LastRun), "· " + SoftwareUsageService.SourceName(r.Source),
                    r.RunCount is int c ? $"· {c:N0} time(s)" : "", r.Via is not null ? "· via " + Path.GetFileName(r.Via) : "",
                    r.User.Length > 0 ? "· " + r.User : ""));
        }
        if (latest is { IsPath: true } && File.Exists(latest.Target))
            b.Add(OpenFolder("Open program location", "", latest.Target));
    }

    // ------------------------------------------------------------------ licenses
    private static BladeViewModel License(MainViewModel owner, LicenseItem li)
    {
        var b = new BladeViewModel(owner, "software", li.Product) { Subtitle = Fmt.Join(li.Publisher, li.License.Length > 0 ? "· " + li.License : "") };
        b.TypeKey = "license";
        if (li.Severity != RowStatus.None)
        {
            b.Status = li.Severity;
            b.StatusText = li.Status;
        }
        var details = b.Group("License", "");
        details.Summary = Fmt.Join(li.KeyCell, li.Status.Length > 0 ? "· " + li.Status : "");
        details.PreferExpanded(true);
        var section = b.AddSection()
            .Add("Product", li.Product)
            .Add("Publisher", li.Publisher)
            .AddAlways(li.Kind switch
            {
                LicenseKind.PartialKey => "Product key (last 5)",
                LicenseKind.Serial => "Serial number",
                LicenseKind.Registration => "Registration",
                _ => "Product key"
            }, li.KeyCell)
            .Add("License", li.License)
            .Add("Status", li.Status, li.Severity)
            .Add("Found in", li.FoundIn)
            .Add("Location", li.Location);
        foreach (var (label, value) in li.Details) section.Add(label, value);
        if (li.Note.Length > 0) b.AddSection("About this license").Text = li.Note;

        if (li.HasFullKey) b.Add(Copy(b, li.Kind == LicenseKind.Serial ? "Copy serial number" : "Copy product key", () => li.Key));
        b.Add(Copy(b, "Copy details", () => string.Join("\r\n",
            new[] { ("Product", li.Product), ("Key", li.KeyCell), ("License", li.License), ("Status", li.Status), ("Found in", li.FoundIn), ("Location", li.Location) }
                .Concat(li.Details).Where(d => d.Item2.Length > 0).Select(d => d.Item1 + ": " + d.Item2))));
        if (li.Location.Length > 2 && li.Location[1] == ':' && File.Exists(li.Location))
            b.Add(OpenFolder("Open file location", "", li.Location));
        b.EndGroup();
        return b;
    }

    // ------------------------------------------------------------------ users
    private static BladeViewModel User(MainViewModel owner, UserItem u)
    {
        var b = new BladeViewModel(owner, "users", u.Name) { Subtitle = Fmt.Join(u.FullName, u.Disabled ? "· Disabled" : u.Lockout ? "· Locked out" : "· Enabled") };
        b.Status = u.Disabled ? RowStatus.None : u.Lockout ? RowStatus.Warning : RowStatus.Good;
        b.StatusText = u.Disabled ? null : u.Lockout ? "Locked out" : "Enabled";
        b.TypeKey = "user";
        var details = b.Group("Details", "\uE77B");
        details.Summary = Fmt.Join(u.Disabled ? "Disabled" : u.Lockout ? "Locked out" : "Enabled",
            u.IsAdministrator ? "· Administrator" : "· Standard user", u.IsBuiltIn ? "· Built in" : "");
        b.AddSection()
            .Add("Account", u.Name).Add("Full name", u.FullName).Add("Description", u.Description)
            .AddAlways("Status", u.Disabled ? "Disabled" : "Enabled", u.Disabled ? RowStatus.None : RowStatus.Good)
            .AddAlways("Locked out", Fmt.YesNo(u.Lockout), u.Lockout ? RowStatus.Warning : RowStatus.None)
            .AddAlways("Administrator", Fmt.YesNo(u.IsAdministrator), u.IsAdministrator ? RowStatus.Info : RowStatus.None)
            .AddAlways("Password required", Fmt.YesNo(u.PasswordRequired), u.PasswordRequired ? RowStatus.None : RowStatus.Warning)
            .AddAlways("Password expires", Fmt.YesNo(u.PasswordExpires))
            .AddAlways("User can change password", Fmt.YesNo(u.PasswordChangeable))
            .Add("Last logon", u.LastLogon).Add("Logon count", u.Logons)
            .Add("Groups", string.Join(", ", u.Groups)).Add("SID", u.Sid)
            .Add("Built-in account", u.IsBuiltIn ? "Yes" : null).Add("Current session", u.IsCurrentUser ? "This is the signed-in user" : null);

        var self = u.IsCurrentUser ? "You cannot do this to the account you are signed in with." : null;
        b.Add(Open("User Accounts", "\uE77B", "netplwiz.exe"));

        var state = b.Group("Account state", "\uE8D8");
        state.Summary = (u.Disabled ? "Disabled" : "Enabled") + (u.Lockout ? " · locked out" : "");
        state.Status = u.Lockout ? RowStatus.Warning : RowStatus.None;
        state.PreferExpanded(u.Lockout);
        if (u.Disabled)
            b.Add(new BladeAction("Enable account", "\uE73E", () => b.RunAsync("Enabling " + u.Name + "…", () => ManagementService.SetUserEnabled(u.Name, true)), isPrimary: true));
        else
            b.Add(new BladeAction("Disable account", "\uE711", () => b.RunAsync("Disabling " + u.Name + "…", () => ManagementService.SetUserEnabled(u.Name, false)),
                confirm: $"Disable {u.Name}?\n\nThe account will no longer be able to sign in until it is enabled again.", disabledReason: self));
        if (u.Lockout)
            b.Add(new BladeAction("Unlock", "\uE785", () => b.RunAsync("Unlocking " + u.Name + "…", () => ManagementService.UnlockUser(u.Name)), isPrimary: true));
        var password = b.Group("Password", "\uE8D7");
        password.Summary = (u.PasswordRequired ? "Password required" : "No password required") + " \u00b7 " + (u.PasswordExpires ? "expires per policy" : "never expires");
        password.Status = u.PasswordRequired ? RowStatus.None : RowStatus.Warning;
        b.Add(new BladeAction("Set password…", "\uE8D7", async () =>
        {
            var dialog = new PasswordDialog(u.Name) { Owner = System.Windows.Application.Current.MainWindow };
            if (dialog.ShowDialog() != true) return;
            // Sensitive: the message cannot hold the password, but a credential change is kept to "ran / worked / failed".
            await b.RunAsync("Changing password…", () => ManagementService.SetUserPassword(u.Name, dialog.Password, dialog.MustChange), sensitive: true);
        }));
        var groups = b.Group("Group membership", "\uE902");
        groups.Summary = u.Groups.Count > 0 ? string.Join(", ", u.Groups) : "No local groups";
        groups.Status = u.IsAdministrator ? RowStatus.Info : RowStatus.None;
        if (u.IsAdministrator)
            b.Add(new BladeAction("Remove from Administrators", "\uE8FA", () => b.RunAsync("Updating group membership…", () => ManagementService.SetUserAdministrator(u.Name, false)),
                confirm: $"Remove {u.Name} from the Administrators group?", disabledReason: self));
        else
            b.Add(new BladeAction("Add to Administrators", "\uE8FA", () => b.RunAsync("Updating group membership…", () => ManagementService.SetUserAdministrator(u.Name, true)),
                confirm: $"Make {u.Name} a local administrator?\n\nAdministrators have full control of this computer."));
        b.Use(password);
        b.Add(new BladeAction(u.PasswordExpires ? "Password never expires" : "Password expires per policy", "\uE823",
            () => b.RunAsync("Updating password options…", () => ManagementService.SetUserPasswordNeverExpires(u.Name, u.PasswordExpires))));
        var danger = b.Group("Danger zone", "\uE7BA");
        danger.Summary = u.IsBuiltIn ? "Built-in account: cannot be deleted" : "Delete this account permanently";
        b.Add(new BladeAction("Delete account", "\uE74D", () => b.RunAsync("Deleting " + u.Name + "…", () => ManagementService.DeleteUser(u.Name)),
            isDestructive: true, confirm: $"Delete the account {u.Name}?\n\nThe account is removed permanently. The profile folder is kept on disk.",
            disabledReason: self ?? (u.IsBuiltIn ? "Built-in accounts cannot be deleted." : null)));
        b.EndGroup();
        return b;
    }

    // ------------------------------------------------------------------ startup
    private static BladeViewModel Startup(MainViewModel owner, StartupItem st)
    {
        var b = new BladeViewModel(owner, "startup", st.Name) { Subtitle = StartupCollector.FriendlyLocation(st.Location) };
        b.Status = st.Enabled ? RowStatus.Good : RowStatus.None;
        b.StatusText = st.Enabled ? "Enabled" : null;
        var exe = ManagementService.ExecutableFromCommand(st.Command);
        var exists = exe is not null && File.Exists(exe);
        b.AddSection("Details")
            .Add("Program", st.Name).Add("Command", st.Command).Add("Executable", exe)
            .AddAlways("Executable found", exists ? "Yes" : "No", exists ? RowStatus.None : RowStatus.Warning)
            .Add("Location", StartupCollector.FriendlyLocation(st.Location)).Add("Registry / folder", st.Location).Add("User", st.User)
            .AddAlways("Runs at sign-in", st.Enabled ? "Yes" : "No (disabled)", st.Enabled ? RowStatus.Good : RowStatus.None)
            .Add("Scope", st.IsMachineWide ? "All users (administrator rights needed to change)" : "Current user");

        if (st.Enabled)
            b.Add(new BladeAction("Disable", "\uE711", () => b.RunAsync("Disabling " + st.Name + "…", () => ManagementService.SetStartupEnabled(st, false)), isPrimary: true));
        else
            b.Add(new BladeAction("Enable", "\uE73E", () => b.RunAsync("Enabling " + st.Name + "…", () => ManagementService.SetStartupEnabled(st, true)), isPrimary: true));
        if (exists)
            b.Add(new BladeAction("Open file location", "\uE8B7", () => { ManagementService.OpenFolder(exe!); return Task.CompletedTask; }));
        b.Add(new BladeAction("Remove from startup", "\uE74D", () => b.RunAsync("Removing " + st.Name + "…", () => ManagementService.RemoveStartup(st)),
            isDestructive: true, confirm: $"Remove {st.Name} from startup?\n\n" + (st.IsFolderItem ? "The shortcut is sent to the Recycle Bin." : "The registry entry is deleted. Disable it instead if you may want it back.")));
        b.Add(Open("Task Manager", "\uE9D9", "taskmgr.exe", "/0 /startup"));
        return b;
    }

    // ------------------------------------------------------------------ services
    private static BladeViewModel Service(MainViewModel owner, ServiceItem sv)
    {
        var b = new BladeViewModel(owner, "services", sv.DisplayName.Length > 0 ? sv.DisplayName : sv.Name) { Subtitle = sv.Name + " · " + sv.State };
        b.Status = sv.IsRunning ? RowStatus.Good : RowStatus.None;
        b.StatusText = sv.IsRunning ? "Running" : sv.State;
        b.TypeKey = "service";
        var details = b.Group("Details", "\uE90F");
        details.Summary = sv.Name + " \u00b7 " + sv.State + " \u00b7 " + ServicesCollector.StartModeText(sv);
        b.AddSection()
            .Add("Service name", sv.Name).Add("Display name", sv.DisplayName)
            .AddAlways("State", sv.State, sv.IsRunning ? RowStatus.Good : RowStatus.None)
            .Add("Startup type", ServicesCollector.StartModeText(sv)).Add("Log on as", sv.StartName).Add("Path", sv.PathName)
            .Add("Process ID", sv.ProcessId > 0 ? sv.ProcessId.ToString() : null).Add("Service type", sv.ServiceType)
            .Add("Accepts stop", sv.AcceptStop ? "Yes" : "No").Add("Accepts pause", sv.AcceptPause ? "Yes" : "No");
        if (sv.Description.Length > 0) b.AddSection("Description").Text = sv.Description;

        var run = b.Group("State & startup", "\uE768");
        run.Summary = sv.State + " \u00b7 starts " + ServicesCollector.StartModeText(sv).ToLowerInvariant();
        run.Status = sv.IsRunning ? RowStatus.Good : RowStatus.None;
        b.Add(new BladeChoice("Startup type", new[] { "Automatic", "Automatic (delayed)", "Manual", "Disabled" }, ServicesCollector.StartModeText(sv),
            mode => b.RunAsync("Setting startup type…", () => ManagementService.SetServiceStartModeAsync(sv.Name, mode))));

        if (!sv.IsRunning)
            b.Add(new BladeAction("Start", "\uE768", () => b.RunAsync("Starting " + sv.DisplayName + "…", () => ManagementService.ControlServiceAsync(sv.Name, "start")), isPrimary: true,
                disabledReason: sv.StartMode == "Disabled" ? "The service is disabled. Change the startup type first." : null));
        if (sv.IsRunning)
        {
            b.Add(new BladeAction("Stop", "\uE71A", () => b.RunAsync("Stopping " + sv.DisplayName + "…", () => ManagementService.ControlServiceAsync(sv.Name, "stop")),
                confirm: $"Stop {sv.DisplayName}?", disabledReason: sv.AcceptStop ? null : "This service does not accept stop requests."));
            b.Add(new BladeAction("Restart", "\uE72C", () => b.RunAsync("Restarting " + sv.DisplayName + "…", () => ManagementService.ControlServiceAsync(sv.Name, "restart")),
                isPrimary: true, confirm: $"Restart {sv.DisplayName}?", disabledReason: sv.AcceptStop ? null : "This service does not accept stop requests."));
            if (sv.AcceptPause) b.Add(new BladeAction("Pause", "\uE769", () => b.RunAsync("Pausing…", () => ManagementService.ControlServiceAsync(sv.Name, "pause"))));
        }
        if (sv.State == "Paused")
            b.Add(new BladeAction("Resume", "\uE768", () => b.RunAsync("Resuming…", () => ManagementService.ControlServiceAsync(sv.Name, "resume")), isPrimary: true));
        var tools = b.Group("Tools", "\uE713");
        tools.Summary = "File location and the Services console";
        var exe = ManagementService.ExecutableFromCommand(sv.PathName);
        if (exe is not null && File.Exists(exe))
            b.Add(new BladeAction("Open file location", "\uE8B7", () => { ManagementService.OpenFolder(exe); return Task.CompletedTask; }));
        b.Add(Open("Services console", "\uE90F", "services.msc"));
        b.EndGroup();
        return b;
    }

    // ------------------------------------------------------------------ updates
    private static BladeViewModel Update(MainViewModel owner, UpdateItem u)
    {
        var b = new BladeViewModel(owner, "updates", u.Title) { Subtitle = Fmt.Join(u.Kb, u.SizeBytes > 0 ? "· " + Fmt.Bytes((ulong)u.SizeBytes) : "") };
        b.Status = u.Severity is "Critical" or "Important" ? RowStatus.Critical : RowStatus.Info;
        b.StatusText = u.Severity.Length > 0 ? u.Severity : (u.IsMandatory ? "Mandatory" : "Available");
        b.AddSection("About this update")
            .Add("KB article", u.Kb).Add("Type", u.Type).Add("Categories", u.Categories).Add("Severity", u.Severity)
            .Add("Download size", u.SizeBytes > 0 ? Fmt.Bytes((ulong)u.SizeBytes) : null).Add("Published", Fmt.Date(u.Published))
            .AddAlways("Status", u.InstallState, u.IsDownloaded ? RowStatus.Good : RowStatus.None)
            .Add("Mandatory", u.IsMandatory ? "Yes" : null).Add("Restart", u.RebootBehavior).Add("Deadline", u.Deadline)
            .Add("Licence terms", u.EulaAccepted ? "Accepted" : "Will be accepted on install").Add("Driver", u.DriverInfo).Add("Update ID", u.Id);
        if (u.Description.Length > 0) b.AddSection("What it does").Text = u.Description;

        b.Add(new BladeAction("Install this update", "\uE896", () => owner.InstallUpdatesAsync(new[] { u }, b), isPrimary: true,
            confirm: $"Download and install this update now?\n\n{u.Title}\n\nWindows may ask for a restart afterwards.",
            disabledReason: owner.IsElevated ? null : "Installing updates requires administrator rights. Use Restart as administrator in the top bar."));
        if (u.MoreInfoUrl.Length > 0) b.Add(Open("More information", "\uE946", u.MoreInfoUrl));
        if (u.SupportUrl.Length > 0 && u.SupportUrl != u.MoreInfoUrl) b.Add(Open("Support", "\uE774", u.SupportUrl));
        if (u.Kb.Length > 0) b.Add(Open("Update Catalog", "\uE71B", "https://www.catalog.update.microsoft.com/Search.aspx?q=" + u.Kb.Split(',')[0].Trim()));
        return b;
    }

    private static BladeViewModel History(MainViewModel owner, UpdateHistoryItem h)
    {
        var b = new BladeViewModel(owner, "updates", h.Title) { Subtitle = Fmt.Join(Fmt.Date(h.Date), "· " + h.Result) };
        b.Status = h.Result == "Failed" ? RowStatus.Warning : h.Result.StartsWith("Succeeded") ? RowStatus.Good : RowStatus.Info;
        b.StatusText = h.Result;
        b.AddSection("Details")
            .Add("Installed on", Fmt.DateTime(h.Date)).Add("KB article", h.Kb).Add("Type", h.Category)
            .AddAlways("Result", h.Result, b.Status).Add("Operation", h.Operation)
            .Add("Error code", h.HResult != 0 ? WindowsUpdateService.Hresult(h.HResult) : null)
            .Add("Installed by", h.ClientApplication).Add("Update ID", h.UpdateId);
        if (h.Description.Length > 0) b.AddSection("What it does").Text = h.Description;

        if (h.SupportUrl.Length > 0) b.Add(Open("Support article", "\uE774", h.SupportUrl));
        if (h.Kb.Length > 0)
        {
            b.Add(Open("Update Catalog", "\uE71B", "https://www.catalog.update.microsoft.com/Search.aspx?q=" + h.Kb));
            if (h.Operation == "Install" && h.Result.StartsWith("Succeeded") && h.Category is not ("Store app" or "Definitions" or "MSRT"))
                b.Add(new BladeAction("Uninstall update", "\uE74D", () => b.RunAsync("Uninstalling " + h.Kb + "…", () => ManagementService.UninstallHotfixAsync(h.Kb)),
                    isDestructive: true, confirm: $"Uninstall {h.Kb}?\n\nWindows Update Standalone Installer will remove the update; a restart is usually required.",
                    disabledReason: owner.IsElevated ? null : "Requires administrator rights."));
        }
        return b;
    }

    private static BladeViewModel Hotfix(MainViewModel owner, HotfixItem hf)
    {
        var b = new BladeViewModel(owner, "updates", hf.Id) { Subtitle = Fmt.Join(hf.Description, hf.InstalledOn.Length > 0 ? "· installed " + hf.InstalledOn : "") };
        b.AddSection("Details").Add("Hotfix", hf.Id).Add("Description", hf.Description).Add("Installed on", hf.InstalledOn).Add("Installed by", hf.InstalledBy).Add("Caption", hf.Caption);
        var digits = new string(hf.Id.Where(char.IsDigit).ToArray());
        if (digits.Length > 0)
        {
            b.Add(Open("Microsoft support article", "\uE774", "https://support.microsoft.com/help/" + digits));
            b.Add(Open("Update Catalog", "\uE71B", "https://www.catalog.update.microsoft.com/Search.aspx?q=" + hf.Id));
            b.Add(new BladeAction("Uninstall update", "\uE74D", () => b.RunAsync("Uninstalling " + hf.Id + "…", () => ManagementService.UninstallHotfixAsync(hf.Id)),
                isDestructive: true, confirm: $"Uninstall {hf.Id}?\n\nWindows Update Standalone Installer will remove the update; a restart is usually required.",
                disabledReason: owner.IsElevated ? null : "Requires administrator rights."));
        }
        return b;
    }

    // ------------------------------------------------------------------ hardware
    private static BladeViewModel Printer(MainViewModel owner, PrinterItem pr)
    {
        var b = new BladeViewModel(owner, "printers", pr.Name) { Subtitle = Fmt.Join(pr.Driver, pr.IsDefault ? "· Default printer" : "") };
        b.Status = pr.Status == "Offline" ? RowStatus.Warning : RowStatus.None;
        b.StatusText = pr.Status == "Offline" ? "Offline" : null;
        b.AddSection("Details").Add("Printer", pr.Name).Add("Driver", pr.Driver).Add("Port", pr.Port).Add("Status", pr.Status)
            .AddAlways("Default", Fmt.YesNo(pr.IsDefault)).AddAlways("Shared", Fmt.YesNo(pr.IsShared)).AddAlways("Network printer", Fmt.YesNo(pr.IsNetwork))
            .Add("Location", pr.Location).Add("Comment", pr.Comment);
        if (!pr.IsDefault)
            b.Add(new BladeAction("Set as default", "\uE73E", () => b.RunAsync("Setting default printer…", () => ManagementService.SetDefaultPrinter(pr.Name)), isPrimary: true));
        b.Add(new BladeAction("Print test page", "\uE749", () => b.RunAsync("Printing test page…", () => ManagementService.PrintTestPage(pr.Name), refreshSection: false)));
        b.Add(Open("Open print queue", "\uE8A5", "rundll32.exe", "printui.dll,PrintUIEntry /o /n \"" + pr.Name + "\""));
        b.Add(Open("Printer properties", "\uE713", "rundll32.exe", "printui.dll,PrintUIEntry /p /n \"" + pr.Name + "\""));
        b.Add(Open("Printers & scanners", "\uE713", "ms-settings:printers"));
        return b;
    }

    private static BladeViewModel Volume(MainViewModel owner, VolumeItem v)
    {
        var b = new BladeViewModel(owner, "storage", v.Drive + (v.Label.Length > 0 ? "  " + v.Label : "")) { Subtitle = Fmt.Join(v.FileSystem, v.Size > 0 ? "· " + Fmt.Bytes(v.Size) : "") };
        b.TypeKey = "volume";
        var usedPct = v.Size > 0 ? 100.0 * (v.Size - v.Free) / v.Size : 0;
        var details = b.Group("Details", "\uE946");
        details.Summary = Fmt.Join(v.Label.Length > 0 ? v.Label : v.Drive, v.FileSystem.Length > 0 ? "· " + v.FileSystem : "", v.Size > 0 ? "· " + Fmt.Bytes(v.Size) : "");
        b.AddSection().Add("Drive", v.Drive).Add("Label", v.Label).Add("File system", v.FileSystem)
            .Add("Capacity", v.Size > 0 ? Fmt.Bytes(v.Size) : null).Add("Volume serial", v.VolumeSerial);

        var space = b.Group("Health & space", "\uEBE8");
        space.Status = usedPct > 95 ? RowStatus.Critical : usedPct > 90 ? RowStatus.Warning : RowStatus.None;
        space.Summary = (v.Size > 0 ? Fmt.Percent(usedPct) + " used · " + Fmt.Bytes(v.Free) + " free" : "Size unknown")
                        + (v.BitLocker.Length > 0 ? " · BitLocker " + v.BitLocker.ToLowerInvariant() : "");
        b.AddSection()
            .Add("Capacity", v.Size > 0 ? Fmt.Bytes(v.Size) : null).Add("Free", v.Size > 0 ? Fmt.Bytes(v.Free) : null)
            .Add("Used", v.Size > 0 ? Fmt.Percent(usedPct) : null, space.Status)
            .Add("BitLocker", v.BitLocker);
        if (v.IsLocalDisk) b.Add(Open("Disk Cleanup", "\uEA99", "cleanmgr.exe", "/d " + v.Drive.TrimEnd('\\')));

        if (v.IsLocalDisk || v.DriveType == 2) AddVolumeRecovery(owner, b, v, space);

        var tools = b.Group("System tools", "\uE713");
        tools.Summary = "Explorer, BitLocker and Disk Management";
        var root = v.Drive.EndsWith("\\") ? v.Drive : v.Drive + "\\";
        if (Directory.Exists(root)) b.Add(new BladeAction("Open in Explorer", "\uE8B7", () => { ManagementService.Open(root); return Task.CompletedTask; }, isPrimary: true));
        if (v.IsLocalDisk) b.Add(Open("BitLocker settings", "\uE72E", "control.exe", "/name Microsoft.BitLockerDriveEncryption"));
        b.Add(Open("Disk Management", "\uEDA2", "diskmgmt.msc"));
        space.PreferExpanded(space.Status != RowStatus.None);
        b.EndGroup();
        return b;
    }

    private static BladeViewModel Disk(MainViewModel owner, DiskItem d)
    {
        var b = new BladeViewModel(owner, "storage", d.Model.Length > 0 ? d.Model : "Disk " + d.Index) { Subtitle = Fmt.Join("Disk " + d.Index, d.MediaType.Length > 0 ? "· " + d.MediaType : "", d.Bus.Length > 0 ? "· " + d.Bus : "") };
        b.Status = d.Health switch { "Healthy" => RowStatus.Good, "Warning" => RowStatus.Warning, "Unhealthy" => RowStatus.Critical, _ => RowStatus.None };
        b.StatusText = d.Health.Length > 0 ? d.Health : null;
        b.TypeKey = "disk";

        var details = b.Group("Details", "\uE946");
        details.Summary = Fmt.Join(d.MediaType.Length > 0 ? d.MediaType : "Disk", "\u00B7 " + Fmt.Bytes(d.Size),
            d.Bus.Length > 0 ? "\u00B7 " + d.Bus : "", d.Partitions > 0 ? "\u00B7 " + d.Partitions + " partition(s)" : "");
        b.AddSection().Add("Model", d.Model).Add("Type", d.MediaType).Add("Bus", d.Bus).Add("Capacity", Fmt.Bytes(d.Size))
            .Add("Partitions", d.Partitions.ToString()).Add("Volumes", string.Join(", ", RecoveryToolService.VolumesOnDisk(d.Index)))
            .Add("Serial number", d.Serial).Add("Firmware", d.Firmware).Add("Health", d.Health).Add("Status", d.Status)
            .Add("Raw device", RecoveryToolService.DevicePath(d.Index)).Add("Device ID", d.DeviceId);

        AddDiskRecovery(owner, b, d);

        var tools = b.Group("System tools", "\uE713");
        tools.Summary = "Disk Management and Device Manager";
        b.Add(Open("Disk Management", "\uEDA2", "diskmgmt.msc"));
        b.Add(Open("Device Manager", "\uE772", "devmgmt.msc"));
        b.EndGroup();
        return b;
    }

    // ------------------------------------------------------------------ data recovery on a volume
    /// <summary>Everything the volume blade offers for getting data back off this drive.</summary>
    private static void AddVolumeRecovery(MainViewModel owner, BladeViewModel b, VolumeItem v, BladeGroup space)
    {
        var drive = v.Drive.TrimEnd('\\');
        var admin = owner.IsElevated ? null : "Requires administrator rights. Use Restart as administrator in the top bar.";
        var noDestination = RecoveryToolService.DestinationVolumes(drive).Count == 0
            ? "There is no other volume on this device to recover to, and recovered files must never be written back to the drive they came from. Attach a USB drive first."
            : null;

        // ---- Recycle Bin on this drive
        var bin = SafeBin(drive);
        var binGroup = b.Group("Recycle Bin", "\uE74D");
        binGroup.Summary = bin.Count == 0
            ? "Nothing this account can restore"
            : $"{bin.Count:N0} deleted item(s) · {Fmt.Bytes(bin.Sum(i => Math.Max(0, i.SizeBytes)))}";
        binGroup.Status = bin.Count > 0 ? RowStatus.Info : RowStatus.None;
        var binSection = b.AddSection("Recycle Bin on " + drive);
        if (bin.Count == 0)
        {
            binSection.AddAlways("Deleted items", "None that this account can read" + (owner.IsElevated ? "" : " (other accounts' items need administrator rights)"));
        }
        else
        {
            binSection.AddAlways("Deleted items", $"{bin.Count:N0}, {Fmt.Bytes(bin.Sum(i => Math.Max(0, i.SizeBytes)))} in total", RowStatus.Info);
            foreach (var i in bin.Take(6))
                binSection.AddAlways(i.Name, Fmt.Join(i.OriginalFolder, "·", Fmt.DateTime(i.Deleted), i.SizeBytes > 0 ? "· " + Fmt.Bytes(i.SizeBytes) : ""));
            if (bin.Count > 6) binSection.AddAlways("…", $"{bin.Count - 6} more; the Recycle Bin card on this page lists them all.");
        }
        b.Add(new BladeAction("Restore everything on " + drive, "\uE7A7", () => owner.RestoreRecycleBinAsync(drive, b),
            confirm: $"Put every item this account can restore from {drive}'s Recycle Bin back where it came from?\n\n{bin.Count} item(s). Anything whose original location is now occupied is skipped rather than overwritten.",
            disabledReason: bin.Count == 0 ? "There is nothing in " + drive + "'s Recycle Bin that this account can restore." : null));
        b.Add(new BladeAction("Open Recycle Bin", "\uE74D", () => { RecycleBinService.OpenBin(); return Task.CompletedTask; }));

        // ---- Previous versions
        var shadows = SafeShadows(drive);
        var vssGroup = b.Group("Previous versions", "\uE81C");
        var vss = b.AddSection("Previous versions (shadow copies)");
        vss.AddAlways("Shadow copies of " + drive, shadows.Count == 0
                ? "None. Nothing on this drive can be recovered from an earlier point in time."
                : $"{shadows.Count}, newest {Fmt.DateTime(shadows[0].Created)} ({shadows[0].Age})",
            shadows.Count == 0 ? RowStatus.Warning : RowStatus.Good);
        foreach (var s in shadows.Take(4))
            vss.AddAlways(Fmt.DateTime(s.Created), s.Age + " · " + s.State + (s.IsMounted ? " · mounted at " + s.MountPoint : ""));
        var protection = owner.ProtectionFor(drive);
        vss.AddAlways("System Protection", protection.text, protection.status);
        vssGroup.Summary = (shadows.Count == 0 ? "No shadow copies" : $"{shadows.Count} shadow cop{(shadows.Count == 1 ? "y" : "ies")}, newest {shadows[0].Age}")
                           + " · System Protection " + (protection.enabled ? "on" : "off");
        vssGroup.Status = shadows.Count == 0 ? RowStatus.Warning : RowStatus.Good;

        b.Add(new BladeAction("Browse the newest previous version", "\uE838", () => owner.MountShadowAsync(shadows.FirstOrDefault(), b, true),
            disabledReason: shadows.Count == 0 ? "There is no shadow copy of " + drive + " to browse. Create one, or turn System Protection on so Windows keeps them." : admin));
        b.Add(new BladeAction("Restore a folder from a previous version…", "\uE8DE", () => owner.RestoreFromShadowAsync(shadows.FirstOrDefault(), b),
            disabledReason: shadows.Count == 0 ? "There is no shadow copy of " + drive + " to restore from." : admin ?? noDestination));
        b.Add(new BladeAction("Create a shadow copy now", "\uE896", () => owner.CreateShadowCopyAsync(drive, b),
            confirm: $"Ask the Volume Shadow Copy Service for a copy of {drive} now?\n\nNothing on the drive changes; a point-in-time snapshot is added so today's files can be recovered later. It uses the space System Protection has reserved.",
            disabledReason: admin ?? (v.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) ? null : $"Shadow copies need an NTFS volume; {drive} is {(v.FileSystem.Length > 0 ? v.FileSystem : "an unknown file system")}.")));
        b.Add(new BladeAction("Create a restore point", "\uE81C", () => owner.CreateRestorePointAsync(b),
            confirm: "Create a system restore point named 'Device Advisor'?\n\nWindows only takes one restore point every 24 hours by default, so this may report that nothing was created.",
            disabledReason: admin ?? (protection.enabled ? null : "System Protection is off, so Windows cannot take a restore point. Turn it on first.")));
        b.Add(new BladeAction("Enable System Protection", "\uE72E", () => owner.EnableProtectionAsync(drive, b),
            confirm: $"Turn System Protection on for {drive} and reserve up to 10% of it for previous versions?\n\nWindows will start keeping restore points and shadow copies of this drive, which is what makes 'Previous versions' work.",
            disabledReason: admin ?? (protection.enabled ? "System Protection is already on for " + drive + "." : null)));
        b.Add(Open("System Protection settings", "\uE713", "SystemPropertiesProtection.exe"));

        // ---- Windows File Recovery
        var winfr = owner.RecoveryTool(RecoveryToolService.WinfrKey);
        var ntfs = v.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
        var notInstalled = winfr.IsAvailable ? null : "Windows File Recovery is not installed. Open it from the Data recovery card and install it free from the Microsoft Store.";
        var recover = b.Group("Recover deleted files", "\uE7B8");
        recover.Summary = "Windows File Recovery " + (winfr.IsAvailable ? "installed" : "not installed") + " · PhotoRec carve";
        b.AddSection().Text =
            "Windows File Recovery reads what the file system still remembers about deleted files. Regular mode walks the NTFS master file table and gets original names back; Extensive mode ignores the file system and matches file signatures, which is the only thing that works on FAT, exFAT and ReFS or after a format. "
            + (ntfs ? drive + " is NTFS, so both modes apply." : $"{drive} is {(v.FileSystem.Length > 0 ? v.FileSystem : "not NTFS")}, so only Extensive mode applies.")
            + " Recovered files are written to a folder you choose on a different drive; writing them back to " + drive + " would overwrite the very data being recovered, so Device Advisor refuses it.";
        foreach (var mode in winfr.Modes)
        {
            var captured = mode;
            b.Add(new BladeAction("winfr · " + mode.Label, "\uE7A7", () => owner.RunWinfrAsync(winfr, captured, drive, v.FileSystem, b),
                disabledReason: notInstalled
                                ?? (mode.NtfsOnly && !ntfs ? $"{mode.Label} only works on NTFS and {drive} is {(v.FileSystem.Length > 0 ? v.FileSystem : "not NTFS")}. Use Extensive mode instead." : null)
                                ?? admin ?? (mode.NeedsDestination ? noDestination : null)));
        }

        // ---- PhotoRec
        var photorec = owner.RecoveryTool(RecoveryToolService.PhotoRecKey);
        foreach (var mode in photorec.Modes)
        {
            var captured = mode;
            b.Add(new BladeAction("PhotoRec · " + mode.Label, "\uE773",
                () => owner.RunPhotoRecAsync(photorec, captured, RecoveryToolService.DevicePath(drive), drive.TrimEnd(':'), drive, b),
                confirm: photorec.NeedsDownload
                    ? $"Download PhotoRec from cgsecurity.org and carve {drive}?\n\n{mode.Description}\n\nPhotoRec only reads the drive. It writes what it finds to a folder you choose on another volume."
                    : $"Carve {drive} with PhotoRec — {mode.Label}?\n\n{mode.Description}\n\nThis reads every block of the drive and can take hours. Nothing on {drive} is changed.",
                disabledReason: admin ?? (mode.NeedsDestination ? noDestination : null)));
        }

        // ---- health and file-system state; belongs with the space rows the volume blade already gathered
        var health = owner.HealthForVolume(drive);
        b.Use(space);
        var hint = b.AddSection("Before you scan");
        if (health is not null)
        {
            var advice = health.Advice();
            hint.AddAlways("Disk verdict", advice.Level + " — " + advice.Headline, advice.Status);
            hint.Text = advice.Advice;
            if (advice.Status is RowStatus.Warning or RowStatus.Critical)
            {
                space.Status = advice.Status;
                space.Summary += " · " + advice.Level;
            }
        }
        var (dirtyText, dirtyStatus) = DiskHealthService.DirtyText(drive);
        hint.AddAlways("Dirty bit (fsutil)", dirtyText, dirtyStatus);
        hint.AddAlways("File system", v.FileSystem.Length > 0 ? v.FileSystem : "unknown",
            ntfs ? RowStatus.None : RowStatus.Info);
        b.Add(new BladeAction("Check this volume (chkdsk /scan)", "\uE9D5", () => owner.CheckVolumeAsync(drive, b),
            confirm: $"Run chkdsk {drive} /scan?\n\nThis is the online, read-only scan: it reports problems and never repairs, dismounts or writes to the volume. It can take several minutes.",
            disabledReason: admin ?? (ntfs ? null : "chkdsk /scan is an NTFS online scan; " + drive + " is " + (v.FileSystem.Length > 0 ? v.FileSystem : "not NTFS") + ".")));
    }

    private static List<RecycleBinItem> SafeBin(string drive)
    {
        try
        {
            return RecycleBinService.Items(drive.Length == 0 ? null : drive, out _);
        }
        catch
        {
            return new List<RecycleBinItem>();
        }
    }

    private static List<ShadowCopyItem> SafeShadows(string drive)
    {
        try
        {
            return ShadowCopyService.List(drive.Length == 0 ? null : drive);
        }
        catch
        {
            return new List<ShadowCopyItem>();
        }
    }

    // ------------------------------------------------------------------ data recovery on a disk
    private static void AddDiskRecovery(MainViewModel owner, BladeViewModel b, DiskItem d)
    {
        var admin = owner.IsElevated ? null : "Requires administrator rights. Use Restart as administrator in the top bar.";
        var volumes = RecoveryToolService.VolumesOnDisk(d.Index);
        var health = owner.HealthForDisk(d.Index);
        var level = health?.Advice().Level ?? "";

        var healthGroup = b.Group("Health", "\uEA80");
        healthGroup.Summary = health is null
            ? "No SMART or reliability data for this disk"
            : health.Advice().Level + " · " + health.Advice().Headline;
        if (health is not null)
        {
            var advice = health.Advice();
            healthGroup.Status = advice.Status;
            healthGroup.PreferExpanded(advice.Status is RowStatus.Warning or RowStatus.Critical);
            var hs = b.AddSection("Health for recovery");
            hs.AddAlways("Verdict", advice.Level + " — " + advice.Headline, advice.Status);
            hs.Add("Windows health", health.StorageHealth.Length > 0 ? health.StorageHealth : health.WmiStatus);
            hs.Add("SMART failure prediction", health.PredictFailure is null ? null : Fmt.YesNo(health.PredictFailure), health.PredictFailure == true ? RowStatus.Critical : RowStatus.None);
            hs.Add("Reallocated sectors", health.Reallocated >= 0 ? health.Reallocated.ToString("N0") : null, health.Reallocated > 0 ? RowStatus.Critical : RowStatus.None);
            hs.Add("Sectors pending reallocation", health.Pending >= 0 ? health.Pending.ToString("N0") : null, health.Pending > 0 ? RowStatus.Critical : RowStatus.None);
            hs.Add("Offline uncorrectable", health.Uncorrectable >= 0 ? health.Uncorrectable.ToString("N0") : null, health.Uncorrectable > 0 ? RowStatus.Warning : RowStatus.None);
            hs.Add("Reported uncorrectable errors", health.ReportedUncorrectable >= 0 ? health.ReportedUncorrectable.ToString("N0") : null, health.ReportedUncorrectable > 0 ? RowStatus.Warning : RowStatus.None);
            hs.Add("Command timeouts", health.CommandTimeouts >= 0 ? health.CommandTimeouts.ToString("N0") : null);
            hs.Add("Power-on hours", health.PowerOnHours >= 0 ? health.PowerOnHours.ToString("N0") : null);
            hs.Add("Temperature", health.Temperature >= 0 ? health.Temperature + " °C" : null);
            hs.Add("Endurance used", health.Wear >= 0 ? health.Wear + "%" : null, health.Wear >= 90 ? RowStatus.Warning : RowStatus.None);
            hs.Add("Source", health.Source);
            hs.Add("Note", health.Error);
            b.AddSection("What to do").Text = advice.Advice;
            if (health.Attributes.Count > 0)
            {
                var attrs = b.AddSection($"SMART attributes ({health.Attributes.Count})");
                foreach (var a in health.Attributes.OrderByDescending(a => a.IsCritical && a.Raw > 0).ThenBy(a => a.Id))
                    attrs.AddAlways($"{a.Id} {a.Name}", $"raw {a.Raw:N0} · value {a.Value} · worst {a.Worst}", a.IsCritical && a.Raw > 0 ? RowStatus.Critical : RowStatus.None);
            }
        }

        var recover = b.Group("Data recovery", "\uE7B8");
        recover.Summary = "Image the disk first, then carve it or repair its partition table";
        var imager = owner.RecoveryTool(RecoveryToolService.ImagerKey);
        // Probe the imaging rules now so the button can carry the exact reason instead of failing later.
        RecoveryToolService.BuildImage(imager, d, System.IO.Path.Combine(RecoveryToolService.RecoveredRoot, "probe.vhdx"), out var imageProblem);
        b.Add(new BladeAction("Create an image of this disk first", "\uE8C8", () => owner.CreateDiskImageAsync(d, b), isPrimary: level != "Safe to scan",
            confirm: $"Image disk {d.Index} ({d.Model}) into a .vhdx on another disk?\n\nDisk2vhd takes a Volume Shadow Copy of every volume on the disk and writes it to one file. It reads the disk only. Imaging first is the safe order: recover from the copy, not from a disk that may be failing.",
            disabledReason: admin
                            ?? (volumes.Count == 0 ? "Disk " + d.Index + " has no volume with a drive letter, and Disk2vhd images by drive letter. Use TestDisk to look at the partition table first." : null)
                            ?? (imageProblem.Length > 0 && imageProblem.Contains("free") ? imageProblem : null)));
        b.Add(new BladeAction("Create a Windows system image (wbadmin)", "\uE8C8", () => owner.SystemImageAsync(b),
            confirm: "Write a bootable Windows system image of every critical volume to a destination you choose?\n\nwbadmin start backup -allCritical images the live system, not deleted data. It needs a destination on a different disk with room for the whole system volume.",
            disabledReason: admin));

        var photorec = owner.RecoveryTool(RecoveryToolService.PhotoRecKey);
        var device = RecoveryToolService.DevicePath(d.Index);
        // Carved files must land on a different disk, so if every volume on this device belongs to this disk there is
        // nowhere legitimate for them to go and the buttons say so instead of offering a destination that is unsafe.
        var offDisk = RecoveryToolService.SuggestDestinationForDisk(d.Index, "probe").Length == 0
            ? $"Every volume on this device is on disk {d.Index} ({string.Join(", ", volumes)}), and carved files must never be written back to the disk they are being read from. Attach another disk or a USB drive first."
            : null;
        foreach (var mode in photorec.Modes)
        {
            var captured = mode;
            b.Add(new BladeAction("PhotoRec · " + mode.Label + " (whole disk)", "\uE773",
                () => owner.RunPhotoRecAsync(photorec, captured, device, "disk" + d.Index, "", b),
                confirm: $"Carve the whole of disk {d.Index} with PhotoRec — {mode.Label}?\n\n{mode.Description}\n\nPhotoRec reads {device} block by block, ignoring partitions entirely. On a {Fmt.Bytes(d.Size)} disk this can take many hours. Nothing on the disk is changed; the results go to a folder you choose on another disk.",
                // The free-space reason comes first: unlike the others it never goes away by elevating.
                disabledReason: (mode.Key == "freespace" ? RecoveryToolService.WholeDiskFreespaceReason(device) : null)
                                ?? admin ?? offDisk));
        }

        var testdisk = owner.RecoveryTool(RecoveryToolService.TestDiskKey);
        b.Add(new BladeAction("Open TestDisk (repair the partition table)", "\uE90F", () => owner.OpenTestDiskAsync(testdisk, b),
            isDestructive: true,
            confirm: "Open TestDisk?\n\nTestDisk rewrites partition tables and boot sectors. Used correctly it brings back a disk whose volumes have vanished; used carelessly it can make a working disk unreadable or unbootable.\n\nCGSecurity publishes no scripting syntax for the write operations, so every decision is taken in TestDisk's own window — Device Advisor only downloads it and opens it. Image the disk first.",
            disabledReason: admin));
    }

    // ------------------------------------------------------------------ recycle bin item
    private static BladeViewModel Recycled(MainViewModel owner, RecycleBinItem rb)
    {
        var b = new BladeViewModel(owner, "storage", rb.Name.Length > 0 ? rb.Name : "Deleted item")
        {
            Subtitle = Fmt.Join(rb.Kind, "deleted " + Fmt.DateTime(rb.Deleted), rb.SizeBytes > 0 ? "· " + Fmt.Bytes(rb.SizeBytes) : "")
        };
        var blocked = RecycleBinService.RestoreBlockedReason(rb, owner.IsElevated);
        b.Status = rb.DataMissing ? RowStatus.Warning : RowStatus.Good;
        b.StatusText = rb.DataMissing ? "Content gone" : "Recoverable";
        b.TypeKey = "recycled";
        var details = b.Group("Details", "\uE946");
        details.Summary = Fmt.Join(rb.Kind, rb.SizeBytes > 0 ? "· " + Fmt.Bytes(rb.SizeBytes) : "", rb.Deleted is null ? "" : "· deleted " + Fmt.DaysAgo(rb.Deleted));
        b.AddSection()
            .Add("Name", rb.Name).Add("Original location", rb.OriginalFolder).Add("Full original path", rb.OriginalPath)
            .Add("Drive", rb.Volume).AddAlways("Type", rb.Kind)
            .Add("Size", rb.SizeBytes > 0 ? Fmt.Bytes(rb.SizeBytes) : null)
            .Add("Deleted", rb.Deleted is null ? null : Fmt.DateTime(rb.Deleted) + " (" + Fmt.DaysAgo(rb.Deleted) + ")")
            .Add("Deleted by", rb.IsCurrentUser ? "You (" + rb.Account + ")" : rb.Account)
            .AddAlways("Content still present", rb.DataMissing ? "No — only the metadata record is left" : "Yes", rb.DataMissing ? RowStatus.Warning : RowStatus.Good)
            .AddAlways("Original location occupied", rb.TargetExists ? "Yes — restoring would replace what is there now" : "No", rb.TargetExists ? RowStatus.Warning : RowStatus.None)
            .Add("Metadata record", rb.InfoFile).Add("Content", rb.DataFile).Add("Account SID", rb.Sid);
        b.AddSection("How this works").Text =
            "Deleting a file moves it into <drive>\\$Recycle.Bin\\<your SID> as two files: a $I record holding the original path, size and deletion time, and a $R copy of the content itself. Restoring moves the $R item back to the original path and drops the $I record — the same thing Explorer's Restore does, with no copying, so it is instant however large the item is.";

        var restore = b.Group("Restore", "\uE777");
        restore.Summary = blocked ?? (rb.TargetExists ? "The original location is occupied" : "Put it back in " + rb.OriginalFolder);
        restore.Status = rb.DataMissing ? RowStatus.Warning : RowStatus.Good;
        restore.PreferExpanded(true);
        details.PreferExpanded(false);
        b.Add(new BladeAction("Restore", "\uE7A7", () => owner.RestoreRecycleItemAsync(rb, false, b), isPrimary: true,
            confirm: $"Put '{rb.Name}' back in {rb.OriginalFolder}?",
            disabledReason: blocked ?? (rb.TargetExists ? $"Something already exists at {rb.OriginalPath}. Use 'Restore, replacing what is there' if you want to overwrite it." : null)));
        if (rb.TargetExists)
            b.Add(new BladeAction("Restore, replacing what is there", "\uE7A7", () => owner.RestoreRecycleItemAsync(rb, true, b),
                isDestructive: true,
                confirm: $"Replace {rb.OriginalPath} with the deleted copy?\n\nThe {(rb.IsFolder ? "folder" : "file")} currently at that path is deleted permanently — it does not go to the Recycle Bin.",
                disabledReason: blocked));
        if (rb.OriginalFolder.Length > 0 && Directory.Exists(rb.OriginalFolder))
            b.Add(new BladeAction("Open the folder it came from", "\uE8B7", () => { ManagementService.OpenFolder(rb.OriginalFolder); return Task.CompletedTask; }));
        b.Add(new BladeAction("Restore everything on " + rb.Volume, "\uE7A7", () => owner.RestoreRecycleBinAsync(rb.Volume, b),
            confirm: $"Restore every item this account can from {rb.Volume}'s Recycle Bin?\n\nItems whose original location is now occupied are skipped rather than overwritten."));
        var bin = b.Group("Recycle Bin", "\uE74D");
        bin.Summary = "Open the bin, or copy the original path";
        b.Add(new BladeAction("Open Recycle Bin", "\uE74D", () => { RecycleBinService.OpenBin(); return Task.CompletedTask; }));
        b.Add(Copy(b, "Copy original path", () => rb.OriginalPath));
        return b;
    }

    // ------------------------------------------------------------------ shadow copy
    private static BladeViewModel Shadow(MainViewModel owner, ShadowCopyItem sh)
    {
        var b = new BladeViewModel(owner, "storage", "Previous version of " + (sh.Drive.Length > 0 ? sh.Drive : sh.VolumeName))
        {
            Subtitle = Fmt.Join(Fmt.DateTime(sh.Created), sh.Age.Length > 0 ? "· " + sh.Age : "")
        };
        b.Status = sh.ClientAccessible ? RowStatus.Good : RowStatus.Info;
        b.StatusText = sh.IsMounted ? "Mounted" : sh.ClientAccessible ? "Browsable" : sh.State;
        b.TypeKey = "shadow";
        var details = b.Group("Details", "\uE946");
        details.Summary = Fmt.Join(Fmt.DateTime(sh.Created), sh.Age.Length > 0 ? "· " + sh.Age : "", "· " + sh.State);
        b.AddSection()
            .Add("Taken", Fmt.DateTime(sh.Created)).Add("Age", sh.Age).Add("Volume", sh.Drive.Length > 0 ? sh.Drive : "(no drive letter)")
            .Add("Volume ID", sh.VolumeName).AddAlways("State", sh.State)
            .AddAlways("Client accessible", Fmt.YesNo(sh.ClientAccessible), sh.ClientAccessible ? RowStatus.Good : RowStatus.Info)
            .AddAlways("Persistent", Fmt.YesNo(sh.Persistent))
            .Add("Originating machine", sh.OriginatingMachine).Add("Device object", sh.DeviceObject)
            .Add("Mounted at", sh.MountPoint).Add("Shadow copy ID", sh.Id);
        b.AddSection("How this works").Text =
            "A shadow copy is a read-only, point-in-time view of the whole volume. It has no drive letter, only a device object under \\\\?\\GLOBALROOT, so Device Advisor points a directory symbolic link at it — the documented way of opening one — and from then on Explorer and every ordinary program can read it like a folder. Unmounting removes only the link; the copy itself is never touched, and Device Advisor never deletes one.";

        var browse = b.Group("Browse & restore", "\uE8B7");
        browse.Summary = sh.IsMounted ? "Mounted at " + sh.MountPoint : sh.ClientAccessible ? "Browsable read-only copy" : sh.State;
        browse.Status = sh.ClientAccessible ? RowStatus.Good : RowStatus.Info;
        browse.PreferExpanded(true);
        details.PreferExpanded(false);
        var admin = owner.IsElevated ? null : "Mounting a shadow copy creates a symbolic link, which requires administrator rights. Use Restart as administrator in the top bar.";
        b.Add(new BladeAction(sh.IsMounted ? "Open in Explorer" : "Browse this copy", "\uE838", () => owner.MountShadowAsync(sh, b, true), isPrimary: true, disabledReason: admin));
        b.Add(new BladeAction("Restore a folder or file from it…", "\uE8DE", () => owner.RestoreFromShadowAsync(sh, b),
            disabledReason: admin ?? (RecoveryToolService.DestinationVolumes(sh.Drive).Count == 0 ? "There is no other volume to restore to." : null)));
        if (sh.IsMounted)
            b.Add(new BladeAction("Unmount", "\uE711", () => owner.UnmountShadowAsync(sh, b),
                confirm: "Remove the link at " + sh.MountPoint + "?\n\nOnly the link is removed; the shadow copy itself is untouched."));
        var manage = b.Group("Manage", "\uE713");
        manage.Summary = "Create a newer copy, System Protection settings";
        if (sh.Drive.Length > 0)
            b.Add(new BladeAction("Create a newer copy of " + sh.Drive, "\uE896", () => owner.CreateShadowCopyAsync(sh.Drive, b),
                confirm: $"Ask the Volume Shadow Copy Service for a fresh copy of {sh.Drive}?",
                disabledReason: owner.IsElevated ? null : "Requires administrator rights."));
        b.Add(Open("System Protection settings", "\uE713", "SystemPropertiesProtection.exe"));
        b.Add(Copy(b, "Copy device object", () => sh.DeviceObject));
        return b;
    }

    // ------------------------------------------------------------------ recovery tool
    /// <summary>Used by --selftest to inspect a recovery tool blade without a table row behind it.</summary>
    internal static BladeViewModel RecoveryToolBlade(MainViewModel owner, RecoveryToolItem rt) => RecoveryTool(owner, rt);

    private static BladeViewModel RecoveryTool(MainViewModel owner, RecoveryToolItem rt)
    {
        var b = new BladeViewModel(owner, "storage", rt.Name) { Subtitle = rt.Vendor + " · " + rt.Purpose };
        b.Status = rt.IsAvailable ? RowStatus.Good : RowStatus.None;
        b.StatusText = rt.StatusText;
        b.TypeKey = "recoverytool";
        var gDetails = b.Group("Details", "\uE946");
        gDetails.Summary = rt.Vendor + " · " + rt.StatusText;
        b.AddSection()
            .Add("Vendor", rt.Vendor).Add("Recovers", rt.Purpose).Add("Licence", rt.License)
            .AddAlways("Status", rt.StatusText, rt.IsAvailable ? RowStatus.Good : RowStatus.None)
            .Add("Version", rt.Version).Add("Executable", rt.IsAvailable ? rt.ExecutablePath : null)
            .Add("Folder", rt.Kind == RecoveryToolKind.Download ? rt.LocalFolder : null)
            .Add("Download source", rt.DownloadUrl).Add("Store package", rt.WingetId)
            .AddAlways("Needs administrator", rt.RequiresAdmin ? "Yes" : "No")
            .Add("Modes", string.Join(", ", rt.Modes.Select(m => m.Label)))
            .Add("Recovered files go to", RecoveryToolService.RecoveredRoot);
        b.AddSection("About").Text = rt.Description + (rt.Notes.Length > 0 ? " " + rt.Notes : "");
        if (rt.AutomationBlockedReason is { } blockedWhy) b.AddSection("Why it is not automated").Text = blockedWhy;

        var admin = owner.IsElevated || !rt.RequiresAdmin ? null : "Requires administrator rights. Use Restart as administrator in the top bar.";
        var notHere = rt.NeedsDownload ? "Download " + rt.Name + " first."
            : rt.NeedsInstall ? "Install " + rt.Name + " from the Microsoft Store first."
            : rt.Kind == RecoveryToolKind.Builtin && !rt.IsAvailable ? rt.Name + " is not present on this edition of Windows."
            : null;

        var gRun = b.Group("Run", "\uE768");
        gRun.Summary = rt.Modes.Count > 0 ? string.Join(", ", rt.Modes.Select(m => m.Label)) : rt.Purpose;
        gRun.Status = rt.IsAvailable ? RowStatus.Good : RowStatus.None;
        gRun.PreferExpanded(true);
        gDetails.PreferExpanded(false);
        switch (rt.Key)
        {
            case RecoveryToolService.RecycleBinKey:
            {
                var bin = SafeBin("");
                b.AddSection("On this device").AddAlways("Deleted items", bin.Count == 0
                        ? "None that this account can read"
                        : $"{bin.Count:N0} across {bin.Select(i => i.Volume).Distinct().Count()} volume(s), {Fmt.Bytes(bin.Sum(i => Math.Max(0, i.SizeBytes)))}",
                    bin.Count > 0 ? RowStatus.Info : RowStatus.None);
                b.Add(new BladeAction("Restore everything on this device", "\uE7A7", () => owner.RestoreRecycleBinAsync(null, b), isPrimary: true,
                    confirm: $"Restore every item this account can from the Recycle Bin on every volume?\n\n{bin.Count} item(s). Items whose original location is now occupied are skipped rather than overwritten.",
                    disabledReason: bin.Count == 0 ? "There is nothing this account can restore." : null));
                b.Add(new BladeAction("Open Recycle Bin", "\uE74D", () => { RecycleBinService.OpenBin(); return Task.CompletedTask; }));
                break;
            }
            case RecoveryToolService.ShadowKey:
            {
                var all = SafeShadows("");
                var sys = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
                var prot = owner.ProtectionFor(sys);
                var st = b.AddSection("On this device");
                st.AddAlways("Shadow copies", all.Count == 0 ? "None" : $"{all.Count}, newest {Fmt.DateTime(all[0].Created)}", all.Count == 0 ? RowStatus.Warning : RowStatus.Good);
                st.AddAlways("System Protection (" + sys + ")", prot.text, prot.status);
                b.Add(new BladeAction("Create a shadow copy of " + sys + " now", "\uE896", () => owner.CreateShadowCopyAsync(sys, b), isPrimary: true,
                    confirm: $"Ask the Volume Shadow Copy Service for a copy of {sys} now?", disabledReason: admin));
                b.Add(new BladeAction("Create a restore point", "\uE81C", () => owner.CreateRestorePointAsync(b),
                    confirm: "Create a system restore point named 'Device Advisor'?",
                    disabledReason: admin ?? (prot.enabled ? null : "System Protection is off for " + sys + ", so Windows cannot take a restore point.")));
                b.Add(new BladeAction("Enable System Protection for " + sys, "\uE72E", () => owner.EnableProtectionAsync(sys, b),
                    confirm: $"Turn System Protection on for {sys} and reserve up to 10% of it for previous versions?",
                    disabledReason: admin ?? (prot.enabled ? "System Protection is already on for " + sys + "." : null)));
                b.Add(new BladeAction("Unmount every mounted copy", "\uE711", () => b.RunAsync("Unmounting…", ShadowCopyService.UnmountAll)));
                b.Add(Open("System Protection settings", "\uE713", "SystemPropertiesProtection.exe"));
                break;
            }
            case RecoveryToolService.WinfrKey:
            {
                foreach (var mode in rt.Modes)
                {
                    var captured = mode;
                    b.Add(new BladeAction(mode.Label, "\uE7A7", () => owner.RunWinfrFromToolAsync(rt, captured, b), isPrimary: mode.IsPrimary && rt.IsAvailable,
                        disabledReason: notHere ?? admin));
                }
                if (!rt.IsAvailable)
                {
                    b.Add(new BladeAction("Install from the Microsoft Store", "\uE896", () => owner.InstallWinfrAsync(rt, b), isPrimary: true,
                        confirm: "Install Windows File Recovery (" + rt.WingetId + ") from the Microsoft Store with winget?\n\nIt is free and published by Microsoft. Store installs need a signed-in Microsoft account; if winget cannot complete it the Store page is opened instead."));
                    b.Add(Open("Open the Store page", "\uE71B", rt.StoreUri));
                }
                b.Add(new BladeAction("Re-check", "\uE72C", () => owner.RefreshSectionAsync("storage", keepBlade: true)));
                break;
            }
            case RecoveryToolService.PhotoRecKey:
            {
                foreach (var mode in rt.Modes)
                {
                    var captured = mode;
                    b.Add(new BladeAction(mode.Label + "…", "\uE773", () => owner.RunPhotoRecFromToolAsync(rt, captured, b), isPrimary: mode.IsPrimary,
                        disabledReason: admin));
                }
                break;
            }
            case RecoveryToolService.TestDiskKey:
                b.Add(new BladeAction("Open TestDisk", "\uE90F", () => owner.OpenTestDiskAsync(rt, b), isPrimary: true, isDestructive: true,
                    confirm: "Open TestDisk?\n\nTestDisk rewrites partition tables and boot sectors; a wrong choice can make a working disk unreadable. Every decision is taken in its own window. Image the disk first.",
                    disabledReason: admin));
                break;
            case RecoveryToolService.ImagerKey:
                b.Add(new BladeAction("Image a disk…", "\uE8C8", () => owner.CreateDiskImageFromToolAsync(rt, b), isPrimary: true, disabledReason: admin));
                break;
            case RecoveryToolService.SystemImageKey:
                b.Add(new BladeAction("Create a system image…", "\uE8C8", () => owner.SystemImageAsync(b), isPrimary: true,
                    confirm: "Write a bootable Windows system image of every critical volume to a destination you choose?",
                    disabledReason: notHere ?? admin));
                b.Add(Open("Backup and Restore (Windows 7)", "\uE713", "control.exe", "/name Microsoft.BackupAndRestoreCenter"));
                break;
        }

        var gManage = b.Group("Manage download", "\uE896");
        gManage.Summary = rt.Kind == RecoveryToolKind.Download
            ? (rt.IsAvailable ? "Downloaded into " + rt.LocalFolder : "Not downloaded yet")
            : "Recovered files and the vendor page";
        if (rt.Kind == RecoveryToolKind.Download)
        {
            b.Add(new BladeAction(rt.IsAvailable ? "Re-download" : "Download", "\uE896", () => owner.DownloadRecoveryToolAsync(rt, b), isPrimary: !rt.IsAvailable,
                confirm: $"Download {rt.Name} from {rt.Vendor} into\n{rt.LocalFolder}?\n\nThe archive comes from the vendor's official download location ({rt.DownloadUrl}) and is verified to be a zip before it is extracted. {rt.License}."));
            if (rt.IsAvailable && Directory.Exists(rt.LocalFolder))
            {
                b.Add(OpenFolder("Open folder", "\uE8B7", rt.LocalFolder));
                // PhotoRec and TestDisk ship in one archive and share one folder, so deleting either removes both.
                var shares = RecoveryToolService.SharesFolderWith(rt);
                var what = shares.Length > 0 ? rt.Name + " and " + shares : rt.Name;
                b.Add(new BladeAction("Delete download", "\uE74D", () => b.RunAsync("Removing " + what + "…", () => RecoveryToolService.DeleteDownload(rt)),
                    isDestructive: true,
                    confirm: "Delete " + what + " from " + rt.LocalFolder + "?"
                             + (shares.Length > 0 ? "\n\n" + rt.Name + " and " + shares + " come in one download from CGSecurity and share that folder, so both are removed." : "")
                             + "\n\nAlready recovered files elsewhere are not touched."));
            }
        }
        if (Directory.Exists(RecoveryToolService.RecoveredRoot))
            b.Add(new BladeAction("Open recovered files", "\uE8B7", () => { ManagementService.OpenFolder(RecoveryToolService.RecoveredRoot); return Task.CompletedTask; }));
        if (rt.HomePage.Length > 0) b.Add(Open("Vendor page", "\uE71B", rt.HomePage));
        return b;
    }

    private static BladeViewModel Device(MainViewModel owner, DeviceItem dev)
    {
        var b = new BladeViewModel(owner, "devices", dev.Name) { Subtitle = Fmt.Join(dev.Class, dev.Manufacturer.Length > 0 ? "· " + dev.Manufacturer : "") };
        b.Status = dev.ProblemCode == 0 ? RowStatus.None : dev.IsDisabled ? RowStatus.Info : RowStatus.Warning;
        b.StatusText = dev.ProblemCode == 0 ? null : dev.IsDisabled ? "Disabled" : "Problem";
        b.AddSection("Details").Add("Device", dev.Name).Add("Class", dev.Class).Add("Manufacturer", dev.Manufacturer).Add("Status", dev.Status)
            .Add("Problem", dev.Problem, dev.IsDisabled ? RowStatus.Info : RowStatus.Warning).Add("Instance ID", dev.DeviceId);
        var admin = owner.IsElevated ? null : "Requires administrator rights.";
        if (dev.IsDisabled)
            b.Add(new BladeAction("Enable device", "\uE73E", () => b.RunAsync("Enabling device…", () => ManagementService.SetDeviceEnabledAsync(dev.DeviceId, true)), isPrimary: true, disabledReason: admin));
        else if (dev.DeviceId.Length > 0)
            b.Add(new BladeAction("Disable device", "\uE711", () => b.RunAsync("Disabling device…", () => ManagementService.SetDeviceEnabledAsync(dev.DeviceId, false)),
                isDestructive: true, confirm: $"Disable {dev.Name}?\n\nThe device stops working until it is enabled again.", disabledReason: admin));
        b.Add(Open("Device Manager", "\uE772", "devmgmt.msc"));
        return b;
    }

    private static BladeViewModel Adapter(MainViewModel owner, AdapterItem a)
    {
        var b = new BladeViewModel(owner, "network", a.Name) { Subtitle = a.Description };
        b.Status = a.Status == "Up" ? RowStatus.Good : RowStatus.None;
        b.StatusText = a.Status == "Up" ? "Connected" : null;
        b.AddSection("Details").Add("Adapter", a.Name).Add("Description", a.Description).Add("Type", a.Type).AddAlways("Status", a.Status, b.Status)
            .Add("Link speed", a.Speed).Add("MAC address", a.Mac).Add("IPv4", a.Ipv4).Add("IPv6", a.Ipv6).Add("Gateway", a.Gateway).Add("DNS servers", a.Dns)
            .Add("DNS suffix", a.DnsSuffix).Add("DHCP", a.Dhcp).Add("Manufacturer", a.Manufacturer).Add("Interface GUID", a.Id);
        if (a.Dhcp == "Yes" && a.Status == "Up")
            b.Add(new BladeAction("Renew DHCP lease", "\uE72C", () => b.RunAsync("Renewing lease…", () => ManagementService.RunAsync("ipconfig.exe", "/renew \"" + a.Name + "\"", 60)), isPrimary: true));
        b.Add(new BladeAction("Flush DNS cache", "\uE74D", () => b.RunAsync("Flushing DNS…", () => ManagementService.RunAsync("ipconfig.exe", "/flushdns", 30), refreshSection: false)));
        b.Add(Open("Network Connections", "\uE839", "ncpa.cpl"));
        b.Add(Open("Network settings", "\uE713", "ms-settings:network"));
        return b;
    }

    private static BladeViewModel Profile(MainViewModel owner, ProfileItem p)
    {
        var b = new BladeViewModel(owner, "users", p.Account) { Subtitle = p.Path };
        b.AddSection("Details").Add("Account", p.Account).Add("Profile path", p.Path).Add("Last used", p.LastUsed).AddAlways("Loaded", Fmt.YesNo(p.Loaded)).Add("SID", p.Sid);
        if (Directory.Exists(p.Path)) b.Add(new BladeAction("Open profile folder", "\uE8B7", () => { ManagementService.OpenFolder(p.Path); return Task.CompletedTask; }, isPrimary: true));
        b.Add(Open("User Profiles", "\uE716", "SystemPropertiesAdvanced.exe"));
        return b;
    }

    // ------------------------------------------------------------------ compliance
    private static BladeViewModel Control(MainViewModel owner, ComplianceControl c)
    {
        var b = new BladeViewModel(owner, "compliance", c.Title) { Subtitle = c.Id + " · " + c.Category + " · " + c.Severity + " severity" };
        b.Status = c.Status switch
        {
            ComplianceStatus.Pass => RowStatus.Good,
            ComplianceStatus.Fail => c.Severity == ComplianceSeverity.High ? RowStatus.Critical : RowStatus.Warning,
            ComplianceStatus.Manual => RowStatus.Info,
            ComplianceStatus.Unknown => RowStatus.Info,
            _ => RowStatus.None
        };
        b.StatusText = c.StatusText;

        b.AddSection("Result")
            .AddAlways("Status", c.StatusText, b.Status)
            .AddAlways("Current setting", c.Actual, c.Status == ComplianceStatus.Fail ? b.Status : RowStatus.None)
            .AddAlways("Expected", c.Expected)
            .AddAlways("Severity", c.Severity.ToString(), c.Severity == ComplianceSeverity.High ? RowStatus.Critical : c.Severity == ComplianceSeverity.Medium ? RowStatus.Warning : RowStatus.None);
        b.AddSection("Why it matters").Text = c.Description;
        var map = b.AddSection("Framework mapping");
        foreach (var m in c.Mappings) map.AddAlways(m.Framework, m.Reference);
        b.AddSection(c.Status == ComplianceStatus.Pass ? "How it is satisfied" : "How to fix").Text = c.Remediation + (c.FixNeedsRestart ? " A restart is required after the change." : "");

        if (c.HasFix && c.Status != ComplianceStatus.Pass)
        {
            var admin = owner.IsElevated ? null : "Requires administrator rights. Use Restart as administrator in the top bar.";
            b.Add(new BladeAction(c.FixLabel ?? "Fix", "\uE90F",
                () => b.RunAsync("Applying " + c.Id + "…", async () =>
                {
                    var r = await c.Fix!();
                    return r.Ok && c.FixNeedsRestart ? ActionResult.Success(r.Message + " Restart the computer to complete the change.") : r;
                }),
                isPrimary: true, confirm: (c.FixConfirm ?? "Apply this setting?") + "\n\nControl " + c.Id + ": " + c.Title, disabledReason: admin));
        }
        b.Add(new BladeAction("Re-check", "\uE72C", () => owner.RefreshSectionAsync("compliance", keepBlade: true)));
        if (!string.IsNullOrEmpty(c.LearnMoreUrl))
        {
            var parts = c.LearnMoreUrl.Split('|');
            b.Add(Open(c.LearnMoreUrl.StartsWith("http") ? "Learn more" : "Open settings", "\uE71B", parts[0], parts.Length > 1 ? parts[1] : null));
        }
        b.Add(Open("Local Security Policy", "\uE8D7", "secpol.msc"));
        b.Add(Open("Group Policy Editor", "\uE8D7", "gpedit.msc"));
        return b;
    }

    // ------------------------------------------------------------------ scanners
    /// <summary>Used by --selftest to inspect a scanner blade without a table row behind it.</summary>
    internal static BladeViewModel ScannerBlade(MainViewModel owner, ScannerItem sc) => Scanner(owner, sc);

    private static BladeViewModel Scanner(MainViewModel owner, ScannerItem sc)
    {
        var b = new BladeViewModel(owner, "scanners", sc.Name) { Subtitle = sc.Vendor + " · " + sc.Type };
        b.Status = sc.IsRetired ? RowStatus.Warning : sc.IsAvailable ? RowStatus.Good : RowStatus.None;
        b.StatusText = sc.IsRetired ? "Discontinued" : sc.IsAvailable ? (sc.Kind == ScannerKind.BuiltIn ? "Built in" : "Downloaded") : null;
        var log = ScannerService.LatestLog(sc);
        b.TypeKey = "scanner";
        var gDetails = b.Group("Details", "\uE946");
        gDetails.Summary = sc.Vendor + " · " + sc.StatusText;
        var details = b.AddSection()
            .Add("Vendor", sc.Vendor).Add("Purpose", sc.Type).Add("Licence", sc.License)
            .AddAlways("Status", sc.StatusText, sc.DefinitionsStale ? RowStatus.Warning : sc.IsAvailable ? RowStatus.Good : RowStatus.None)
            .Add("Version", sc.Version).Add("Size", sc.SizeBytes > 0 ? Fmt.Bytes((ulong)sc.SizeBytes) : null)
            .Add("Silent scan", sc.SupportsSilent
                ? string.Join(", ", sc.Modes.Where(m => m.IsAutomatable).Select(m => m.Label))
                : "Not supported \u2014 " + (sc.AutomationBlockedReason ?? "interactive only"))
            .Add("Needs administrator", sc.RequiresAdmin ? "Yes" : "No")
            .Add("Executable", sc.IsAvailable ? sc.ExecutablePath : null)
            .Add("Folder", sc.Kind == ScannerKind.BuiltIn ? null : sc.LocalFolder)
            .Add("Download source", sc.Kind == ScannerKind.GitHubZip ? "github.com/" + sc.GitHubRepo + " (latest release)" : sc.DownloadUrl)
            .Add("Report location", ScannerService.ReportLocation(sc))
            .Add("Latest report", log);
        if (sc.DefinitionsMaxAgeDays > 0)
            details.Add("Definitions", sc.DefinitionsStale
                ? $"Expired (each download is valid for {sc.DefinitionsMaxAgeDays} days). A fresh copy is downloaded automatically before the next scan."
                : $"Baked into the download; valid for {sc.DefinitionsMaxAgeDays} days.", sc.DefinitionsStale ? RowStatus.Warning : RowStatus.None);

        b.AddSection("About").Text = sc.Description + (sc.Notes.Length > 0 ? " " + sc.Notes : "");
        if (sc.RetiredReason is { } gone)
        {
            b.AddSection("Why this is unavailable").Text = gone;
            b.SetMessage(gone, RowStatus.Warning);
        }
        var admin = owner.IsElevated || !sc.RequiresAdmin ? null : "Scanners need administrator rights. Use Restart as administrator in the top bar.";

        // Every mode the catalogue offers gets a button. Modes the vendor does not let us drive are shown
        // disabled with the exact reason instead of silently doing nothing.
        // A self-extracting kit has no scanner binary until it is unpacked, so those modes stay disabled until it is.
        var notExtracted = sc.NeedsExtraction && !ScannerService.HelperExists(sc, sc.ExtractedMarker)
            ? "Extract the kit first — " + sc.ExtractedMarker + " is not in " + sc.LocalFolder + " yet."
            : null;

        var modes = b.Group("Scan modes", "\uE721");
        modes.Summary = sc.SupportsSilent
            ? string.Join(", ", sc.Modes.Where(m => m.IsAutomatable).Select(m => m.Label))
            : "No scriptable scan — " + (sc.AutomationBlockedReason ?? "interactive only");
        modes.Status = sc.DefinitionsStale ? RowStatus.Warning : sc.IsAvailable ? RowStatus.Good : RowStatus.None;
        modes.PreferExpanded(true);
        gDetails.PreferExpanded(false);
        foreach (var mode in sc.Modes)
        {
            var captured = mode;
            string? disabled = mode.UnavailableReason
                ?? (sc.ManualDownload && !sc.IsAvailable ? "Get " + sc.FileName + " from the vendor page first." : null)
                ?? notExtracted
                ?? admin;
            var what = mode.IsUpdate ? "Update" : "Scan";
            b.Add(new BladeAction(mode.Label, mode.IsUpdate ? "\uE895" : "\uE721", () => owner.RunScannerAsync(sc, captured), isPrimary: mode.IsPrimary,
                isDestructive: mode.Removes,
                disabledReason: disabled,
                confirm: sc.NeedsDownload
                    ? "Download " + sc.Name + " from " + sc.Vendor + " and run '" + mode.Label + "'?" + "\n\n" + mode.Description + "\n\n" + "By continuing you accept the vendor's licence terms."
                    : what + " with " + sc.Name + " \u2014 '" + mode.Label + "'?" + "\n\n" + mode.Description
                      + (mode.Removes ? "\n\nThis mode removes what it detects." : mode.IsUpdate ? "" : "\n\nThis mode only reports; nothing is removed.")));
        }
        if (sc.NeedsExtraction && sc.IsAvailable)
        {
            var extracted = notExtracted is null;
            b.Add(new BladeAction("Extract the kit", "\uE8B7", () => owner.ExtractScannerAsync(sc), isPrimary: !extracted,
                confirm: "Extract " + sc.Name + " into" + "\n" + sc.LocalFolder + "?" + "\n\n"
                       + "The command-line scanner (" + sc.ExtractedMarker + ") becomes available once the kit is extracted."));
            if (!extracted)
                b.Add(new BladeAction("Re-check", "\uE72C", () => owner.RefreshSectionAsync("scanners", keepBlade: true)));
        }

        var manage = b.Group("Manage download", "\uE896");
        manage.Summary = sc.Kind == ScannerKind.BuiltIn ? "Built in to Windows"
            : sc.IsAvailable ? "Downloaded into " + sc.LocalFolder : "Not downloaded yet";
        if (sc.ManualDownload)
        {
            b.Add(new BladeAction("Get from vendor page", "\uE71B", () =>
            {
                System.IO.Directory.CreateDirectory(sc.LocalFolder);
                ManagementService.Open(sc.HomePage);
                ManagementService.OpenFolder(sc.LocalFolder);
                b.SetMessage($"Save {sc.FileName} into {sc.LocalFolder}, then Re-check.", RowStatus.Info);
                return Task.CompletedTask;
            }, isPrimary: !sc.IsAvailable));
            b.Add(new BladeAction("Re-check", "\uE72C", () => owner.RefreshSectionAsync("scanners", keepBlade: true)));
        }
        else if (sc.Kind != ScannerKind.BuiltIn && !sc.IsRetired)
        {
            b.Add(new BladeAction(sc.IsAvailable ? "Re-download" : "Download", "\uE896", () => owner.DownloadScannerAsync(sc),
                isPrimary: !sc.SupportsSilent && !sc.IsAvailable,
                confirm: "Download " + sc.Name + " (" + sc.Vendor + ") into" + "\n" + sc.LocalFolder + "?" + "\n\n" + "The file comes from the vendor's official download location and is subject to the vendor's licence."));
        }
        else if (sc.IsRetired)
        {
            b.Add(new BladeAction("Download", "\uE896", () => Task.CompletedTask, disabledReason: sc.RetiredReason));
        }
        b.Use(modes);
        if (sc.Interactive && sc.IsAvailable)
            b.Add(new BladeAction("Open scanner", "\uE8A7", () => { ScannerService.Launch(sc); return Task.CompletedTask; }, isPrimary: !sc.SupportsSilent));
        if (log is not null)
            b.Add(new BladeAction("Open latest report", "\uE8A5", () => { ManagementService.Open(log); return Task.CompletedTask; }));
        b.Use(manage);
        if (sc.Kind != ScannerKind.BuiltIn && System.IO.Directory.Exists(sc.LocalFolder))
            b.Add(OpenFolder("Open folder", "\uE8B7", sc.LocalFolder));
        if (sc.HomePage.Length > 0) b.Add(Open("Vendor page", "\uE71B", sc.HomePage));
        if (sc.Kind != ScannerKind.BuiltIn && System.IO.Directory.Exists(sc.LocalFolder))
            b.Add(new BladeAction("Delete download", "\uE74D", () => b.RunAsync("Removing " + sc.Name + "…", () => ScannerService.DeleteDownload(sc)),
                isDestructive: true, confirm: "Delete " + sc.Name + " and its reports from this computer?"));
        return b;
    }

    private static BladeViewModel Threat(MainViewModel owner, ThreatItem th)
    {
        var b = new BladeViewModel(owner, "scanners", th.Name) { Subtitle = th.Severity + " · " + th.Category };
        b.Status = th.IsActive ? RowStatus.Critical : RowStatus.Good;
        b.StatusText = th.Status;
        b.AddSection("Detection")
            .Add("Threat", th.Name).Add("Severity", th.Severity, th.Severity is "High" or "Severe" ? RowStatus.Critical : RowStatus.None)
            .Add("Category", th.Category).Add("Detected", Fmt.DateTime(th.Detected))
            .AddAlways("Status", th.Status, b.Status).AddAlways("Action succeeded", Fmt.YesNo(th.ActionSuccess))
            .Add("Path", th.Resources).Add("Process", th.Process).Add("User", th.User).Add("Threat ID", th.ThreatId);
        if (th.IsActive)
            b.Add(new BladeAction("Remove active threats", "\uE74D", () => owner.RemoveThreatsAsync(), isPrimary: true,
                confirm: "Ask Microsoft Defender to remediate all active threats now?", disabledReason: owner.IsElevated ? null : "Requires administrator rights."));
        b.Add(Open("Protection history", "\uE71B", "windowsdefender://history"));
        b.Add(Open("Threat encyclopedia", "\uE71B", "https://www.microsoft.com/en-us/wdsi/threats/malware-encyclopedia-search?query=" + Uri.EscapeDataString(th.Name)));
        return b;
    }

    // ------------------------------------------------------------------ processes
    private static BladeViewModel ProcessBlade(MainViewModel owner, ProcessItem pr)
    {
        var b = new BladeViewModel(owner, "processes", pr.Name) { Subtitle = Fmt.Join("PID " + pr.Pid, pr.Description.Length > 0 ? "· " + pr.Description : "") };
        b.Status = pr.IsSigned ? RowStatus.Good : pr.IsProtected ? RowStatus.None : RowStatus.Warning;
        b.StatusText = pr.IsSigned ? "Signed" : pr.IsProtected ? null : "Unsigned";
        b.TypeKey = "process";
        var gDetails = b.Group("Details", "\uE946");
        gDetails.Summary = "PID " + pr.Pid + " · " + pr.CpuPercent.ToString("0.#") + "% CPU · " + (pr.WorkingSet > 0 ? Fmt.Bytes((ulong)pr.WorkingSet) : "");
        b.AddSection()
            .Add("Process", pr.Name).Add("PID", pr.Pid.ToString()).Add("Parent PID", pr.ParentPid > 0 ? pr.ParentPid.ToString() : null)
            .Add("User", pr.User).Add("CPU (sample)", pr.CpuPercent.ToString("0.#") + "%").Add("Working set", pr.WorkingSet > 0 ? Fmt.Bytes((ulong)pr.WorkingSet) : null)
            .Add("Private bytes", pr.PrivateBytes > 0 ? Fmt.Bytes((ulong)pr.PrivateBytes) : null).Add("Threads", pr.Threads > 0 ? pr.Threads.ToString() : null).Add("Handles", pr.Handles > 0 ? pr.Handles.ToString() : null)
            .Add("Started", Fmt.DateTime(pr.Started)).Add("Priority", pr.Priority).Add("Window", pr.WindowTitle)
            .Add("Company", pr.Company).Add("Description", pr.Description)
            .AddAlways("Signature", pr.Signature, pr.IsSigned ? RowStatus.Good : pr.IsProtected ? RowStatus.None : RowStatus.Warning)
            .Add("Path", pr.Path).Add("Command line", pr.CommandLine);

        var gManage = b.Group("Manage", "\uE7E8");
        gManage.Summary = "Priority, end task, end the process tree";
        var protectedReason = pr.IsCurrentProcess ? "This is Device Advisor itself."
            : pr.Pid <= 4 ? "System processes cannot be ended."
            : pr.IsProtected ? "This is a protected or critical system process; ending it would crash the system."
            : null;
        b.Add(new BladeChoice("Priority", new[] { "Realtime", "High", "Above normal", "Normal", "Below normal", "Low" }, MapPriority(pr.Priority),
            p => b.RunAsync("Changing priority…", () => ProcessService.SetPriority(pr.Pid, p))));
        b.Add(new BladeAction("End task", "\uE711", () => b.RunAsync("Ending " + pr.Name + "…", () => ProcessService.Kill(pr.Pid, false)),
            isDestructive: true, confirm: $"End {pr.Name} (PID {pr.Pid})?\n\nUnsaved data in that program will be lost.", disabledReason: protectedReason));
        b.Add(new BladeAction("End process tree", "\uE74D", () => b.RunAsync("Ending " + pr.Name + " and children…", () => ProcessService.Kill(pr.Pid, true)),
            isDestructive: true, confirm: $"End {pr.Name} and every process it started?", disabledReason: protectedReason));
        var gTools = b.Group("Tools", "\uE713");
        gTools.Summary = pr.Signature.Length > 0 ? pr.Signature : "File location and Task Manager";
        if (pr.Path.Length > 0 && System.IO.File.Exists(pr.Path))
        {
            b.Add(new BladeAction("Open file location", "\uE8B7", () => { ManagementService.OpenFolder(pr.Path); return Task.CompletedTask; }));
            b.Add(new BladeAction("Check on VirusTotal", "\uE774", () =>
            {
                var hash = ProcessService.Sha256(pr.Path);
                if (hash is null) b.SetMessage("The file could not be read to compute its hash.", RowStatus.Critical);
                else ManagementService.Open("https://www.virustotal.com/gui/file/" + hash);
                return Task.CompletedTask;
            }));
        }
        var lockedReason = pr.IsProtected ? "This process is protected; its open file handles cannot be read."
            : pr.Pid <= 4 ? "System process handles cannot be read." : null;
        b.Add(new BladeAction("Files locked by this process", "\uE8A5", async () =>
        {
            var files = await Task.Run(() => Services.Apps.Lockers.OpenFilesOf(pr.Pid));
            if (files.Count == 0)
            {
                b.SetMessage("No open handles to real files were found for " + pr.Name + " (PID " + pr.Pid + ").", RowStatus.Info);
                return;
            }
            owner.OpenApp("app-unlock", page => (page as Apps.ForceDeletePageViewModel)?.AddPaths(files));
        }, disabledReason: lockedReason));
        b.Add(Open("Task Manager", "\uE9D9", "taskmgr.exe"));
        return b;
    }

    private static string MapPriority(string p) => p switch
    {
        "RealTime" => "Realtime",
        "High" => "High",
        "AboveNormal" => "Above normal",
        "BelowNormal" => "Below normal",
        "Idle" => "Low",
        _ => "Normal"
    };

    // ------------------------------------------------------------------ scheduled tasks
    private static BladeViewModel TaskBlade(MainViewModel owner, ScheduledTaskItem st)
    {
        var b = new BladeViewModel(owner, "tasks", st.Name) { Subtitle = st.Folder + " · " + st.State };
        b.Status = st.IsRunning ? RowStatus.Good : !st.Enabled ? RowStatus.None : RowStatus.Info;
        b.StatusText = st.IsRunning ? "Running" : !st.Enabled ? "Disabled" : st.State;
        b.TypeKey = "scheduledtask";
        var gDetails = b.Group("Details", "\uE946");
        gDetails.Summary = (st.Folder is "\\" or "" ? "Root folder" : st.Folder) + " \u00b7 runs as " + st.RunAs;
        b.AddSection()
            .Add("Task", st.Name).Add("Folder", st.Folder).AddAlways("State", st.State, b.Status).AddAlways("Enabled", Fmt.YesNo(st.Enabled))
            .Add("Last run", Fmt.DateTime(st.LastRun)).Add("Last result", TaskSchedulerService.ResultText(st.LastResult), st.LastRun is not null && st.LastResult != 0 && st.LastResult < 0x41300 ? RowStatus.Warning : RowStatus.None)
            .Add("Next run", Fmt.DateTime(st.NextRun)).Add("Run as", st.RunAs).Add("Triggers", st.Triggers)
            .Add("Action", st.Action).Add("Arguments", st.Arguments).Add("Author", st.Author);
        if (st.Description.Length > 0) b.AddSection("Description").Text = st.Description;

        var gRun = b.Group("Run & state", "\uE768");
        gRun.Summary = st.State + (st.NextRun is null ? "" : " · next " + Fmt.DateTime(st.NextRun));
        gRun.Status = st.IsRunning ? RowStatus.Good : st.Enabled ? RowStatus.None : RowStatus.Info;
        gRun.PreferExpanded(true);
        gDetails.PreferExpanded(false);
        var admin = owner.IsElevated || !st.IsMicrosoft && !st.RunAs.Contains("SYSTEM", StringComparison.OrdinalIgnoreCase) ? null : "Tasks that run as SYSTEM or live under \\Microsoft need administrator rights to change.";
        if (st.IsRunning)
            b.Add(new BladeAction("Stop", "\uE71A", () => b.RunAsync("Stopping task…", () => TaskSchedulerService.Stop(st.Path)), disabledReason: admin));
        else
            b.Add(new BladeAction("Run now", "\uE768", () => b.RunAsync("Starting task…", () => TaskSchedulerService.Run(st.Path)), isPrimary: true, disabledReason: st.Enabled ? admin : "Enable the task first."));
        if (st.Enabled)
            b.Add(new BladeAction("Disable", "\uE711", () => b.RunAsync("Disabling task…", () => TaskSchedulerService.SetEnabled(st.Path, false)), confirm: $"Disable '{st.Name}'? It will not run until enabled again.", disabledReason: admin));
        else
            b.Add(new BladeAction("Enable", "\uE73E", () => b.RunAsync("Enabling task…", () => TaskSchedulerService.SetEnabled(st.Path, true)), isPrimary: true, disabledReason: admin));
        var gManage = b.Group("Manage", "\uE713");
        gManage.Summary = "File location, delete the task, Task Scheduler";
        var exe = ManagementService.ExecutableFromCommand(st.Action);
        if (exe is not null && System.IO.File.Exists(exe))
            b.Add(new BladeAction("Open file location", "\uE8B7", () => { ManagementService.OpenFolder(exe); return Task.CompletedTask; }));
        b.Add(new BladeAction("Delete task", "\uE74D", () => b.RunAsync("Deleting task…", () => TaskSchedulerService.Delete(st.Path)),
            isDestructive: true, confirm: $"Delete the scheduled task '{st.Name}'?\n\nThis cannot be undone from Device Advisor. Disable it instead if you may want it back.", disabledReason: admin));
        b.Add(Open("Task Scheduler", "\uE823", "taskschd.msc"));
        return b;
    }

    // ------------------------------------------------------------------ Wi-Fi
    private static BladeViewModel Wifi(MainViewModel owner, WifiProfileItem wf)
    {
        var b = new BladeViewModel(owner, "network", wf.Name) { Subtitle = Fmt.Join(wf.Authentication, wf.Cipher.Length > 0 ? "· " + wf.Cipher : "") };
        var weak = wf.Authentication.Contains("Open", StringComparison.OrdinalIgnoreCase) || wf.Authentication.Contains("WEP", StringComparison.OrdinalIgnoreCase);
        b.Status = weak ? RowStatus.Warning : RowStatus.None;
        b.StatusText = weak ? "Weak security" : null;
        b.AddSection("Details").Add("Network", wf.Name).Add("Security", wf.Authentication, weak ? RowStatus.Warning : RowStatus.None).Add("Cipher", wf.Cipher)
            .Add("Connect", wf.ConnectionMode).Add("Scope", wf.AllUsers ? "All users" : "Current user only").Add("Interface", wf.Interface);
        // The result is the key in clear text: shown in the blade, withheld from the diagnostic log.
        b.Add(new BladeAction("Show password", "\uE8D7", () => b.RunAsync("Reading profile…", () => NetworkTools.WifiPassword(wf.Name), refreshSection: false, sensitive: true), isPrimary: true,
            disabledReason: wf.AllUsers && !owner.IsElevated ? "All-user profiles need administrator rights to reveal the key." : null));
        b.Add(new BladeAction("Export profile", "\uE896", () => b.RunAsync("Exporting…", () => NetworkTools.WifiExport(wf.Name, System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DeviceAdvisor", "WiFi")), refreshSection: false)));
        b.Add(new BladeAction("Forget network", "\uE74D", () => b.RunAsync("Removing profile…", () => NetworkTools.WifiForget(wf.Name)),
            isDestructive: true, confirm: $"Forget '{wf.Name}'?\n\nThe saved password is deleted; you will need to enter it again to reconnect."));
        b.Add(Open("Wi-Fi settings", "\uE713", "ms-settings:network-wifi"));
        return b;
    }

    // ------------------------------------------------------------------ storage
    private static BladeViewModel Cleanup(MainViewModel owner, CleanupItem cl)
    {
        var b = new BladeViewModel(owner, "storage", cl.Name) { Subtitle = Fmt.Bytes((ulong)cl.SizeBytes) + (cl.Complete ? "" : " or more") + (cl.Files > 0 ? " · " + cl.Files.ToString("N0") + " files" : "") };
        b.Status = cl.CanClean && cl.SizeBytes > 1L << 30 ? RowStatus.Warning : RowStatus.None;
        b.StatusText = b.Status == RowStatus.None ? null : "Worth cleaning";
        b.AddSection("Details").Add("Location", cl.Name).Add("Path", cl.Path).AddAlways("Size", Fmt.Bytes((ulong)cl.SizeBytes) + (cl.Complete ? "" : " (still counting when the time budget ran out)"))
            .Add("Files", cl.Files > 0 ? cl.Files.ToString("N0") : null).AddAlways("Automatic clean", cl.CanClean ? (cl.NeedsAdmin ? "Yes, administrator rights required" : "Yes") : "No: " + cl.CleanHint)
            .Add("Note", cl.CanClean ? cl.CleanHint : null);
        b.AddSection("What it is").Text = cl.Description;
        b.AddSection("Where cleaning happens now").Text =
            "Cleaning moved into the Disk Cleaner app, which measures every rule; its rule-based cleaning deletes system caches outright and sends files " +
            "in your profile to the Recycle Bin, while its advanced sweep and Slimming rules still copy out-of-profile files to the Restore Center first. It " +
            "also keeps an action log. This card stays because the size belongs in the report.";
        var ruleId = Apps.DiskCleanerPageViewModel.RuleForCleanupKey(cl.Key);
        b.Add(new BladeAction("Clean in Disk Cleaner", "\uE74D", () =>
        {
            owner.OpenApp("app-clean", page =>
            {
                if (ruleId is not null && page is Apps.DiskCleanerPageViewModel cleaner) cleaner.PreselectRule(ruleId);
            });
            owner.CloseBlade();
            return Task.CompletedTask;
        }, isPrimary: true, disabledReason: ruleId is null ? "The Disk Cleaner has no rule for this location; open the app to see what it does cover." : null));
        b.Add(new BladeAction("Open Disk Cleaner", "\uE74D", () =>
        {
            owner.OpenApp("app-clean");
            owner.CloseBlade();
            return Task.CompletedTask;
        }));
        if (System.IO.Directory.Exists(cl.Path))
            b.Add(OpenFolder("Open folder", "\uE8B7", cl.Path));
        b.Add(Open("Disk Cleanup", "\uEA99", "cleanmgr.exe"));
        b.Add(Open("Storage settings", "\uE713", "ms-settings:storagesense"));
        return b;
    }

    private static BladeViewModel Folder(MainViewModel owner, FolderSizeItem fs)
    {
        var b = new BladeViewModel(owner, "storage", fs.Path) { Subtitle = Fmt.Bytes((ulong)fs.SizeBytes) + (fs.Complete ? "" : " or more") + " · " + fs.Files.ToString("N0") + " files" };
        b.AddSection("Details").Add("Folder", fs.Path).AddAlways("Size", Fmt.Bytes((ulong)fs.SizeBytes) + (fs.Complete ? "" : " (partial)")).Add("Files", fs.Files.ToString("N0"));
        if (System.IO.Directory.Exists(fs.Path))
            b.Add(OpenFolder("Open folder", "\uE8B7", fs.Path, isPrimary: true));
        b.Add(Open("Storage settings", "\uE713", "ms-settings:storagesense"));
        return b;
    }

    // ------------------------------------------------------------------ drivers
    private static BladeViewModel Driver(MainViewModel owner, DriverItem dr)
    {
        var b = new BladeViewModel(owner, "devices", dr.DeviceName) { Subtitle = Fmt.Join(dr.Provider, dr.Version.Length > 0 ? "· " + dr.Version : "") };
        b.Status = dr.IsSigned ? RowStatus.None : RowStatus.Warning;
        b.StatusText = dr.IsSigned ? null : "Unsigned";
        b.AddSection("Details").Add("Device", dr.DeviceName).Add("Class", dr.DeviceClass).Add("Provider", dr.Provider).Add("Manufacturer", dr.Manufacturer)
            .Add("Version", dr.Version).Add("Date", Fmt.Date(dr.Date)).AddAlways("Signed", dr.IsSigned ? "Yes" + (dr.Signer.Length > 0 ? " (" + dr.Signer + ")" : "") : "No", dr.IsSigned ? RowStatus.None : RowStatus.Warning)
            .Add("INF", dr.InfName + (dr.IsThirdParty ? " (third-party package)" : " (inbox Windows driver)")).Add("Hardware ID", dr.HardwareId).Add("Device ID", dr.DeviceId);
        var admin = owner.IsElevated ? null : "Requires administrator rights.";
        b.Add(new BladeAction("Look for driver updates", "\uE895", async () => { owner.NavigateTo("updates"); await owner.CheckForUpdatesAsync(); }, isPrimary: true));
        if (dr.IsThirdParty)
        {
            b.Add(new BladeAction("Export driver package", "\uE896", () => b.RunAsync("Exporting " + dr.InfName + "…", () => DriverService.ExportAsync(dr, System.IO.Path.Combine(DriverService.ExportFolder, dr.InfName.Replace(".inf", ""))), refreshSection: false), disabledReason: admin));
            b.Add(new BladeAction("Uninstall driver package", "\uE74D", () => b.RunAsync("Removing " + dr.InfName + "…", () => DriverService.UninstallPackageAsync(dr)),
                isDestructive: true, confirm: $"Remove driver package {dr.InfName} ({dr.DeviceName})?\n\nThe device may stop working until Windows finds another driver. A restart may be required.", disabledReason: admin));
        }
        b.Add(Open("Device Manager", "\uE772", "devmgmt.msc"));
        return b;
    }

    // ------------------------------------------------------------------ winget
    private static BladeViewModel Winget(MainViewModel owner, WingetItem wg)
    {
        var b = new BladeViewModel(owner, "software", wg.Name) { Subtitle = wg.Installed + "  →  " + wg.Available };
        b.Status = RowStatus.Warning;
        b.StatusText = "Upgrade available";
        b.AddSection("Details").Add("Application", wg.Name).Add("Package ID", wg.Id).Add("Installed version", wg.Installed).Add("Available version", wg.Available, RowStatus.Warning).Add("Source", wg.Source);
        b.AddSection("How it works").Text = "winget downloads the vendor's installer and runs it silently where the package supports it. Some installers still open their own window or ask for administrator approval.";
        b.Add(new BladeAction("Upgrade", "\uE896", () => owner.UpgradeWingetAsync(wg, b), isPrimary: true, confirm: $"Upgrade {wg.Name} from {wg.Installed} to {wg.Available} with winget?"));
        var parts = wg.Id.Split('.', 2);
        if (parts.Length == 2 && wg.Source.Contains("winget", StringComparison.OrdinalIgnoreCase))
            b.Add(Open("Package manifest", "\uE71B", $"https://github.com/microsoft/winget-pkgs/tree/master/manifests/{char.ToLowerInvariant(parts[0][0])}/{parts[0]}/{parts[1].Replace('.', '/')}"));
        b.Add(Open("Apps & features", "\uE71D", "ms-settings:appsfeatures"));
        return b;
    }

    // ------------------------------------------------------------------ network scan host
    private static BladeViewModel Host(MainViewModel owner, HostItem ho)
    {
        var b = new BladeViewModel(owner, "netscan", ho.HostName.Length > 0 ? ho.HostName : ho.Ip) { Subtitle = Fmt.Join(ho.Ip, ho.Vendor.Length > 0 ? "· " + ho.Vendor : "", ho.Role.Length > 0 ? "· " + ho.Role : "") };
        b.Status = ho.IsThisDevice ? RowStatus.Good : ho.IsGateway ? RowStatus.Info : RowStatus.None;
        b.StatusText = ho.Role.Length > 0 ? ho.Role : null;
        b.TypeKey = "host";
        var gDetails = b.Group("Details", "\uE946");
        gDetails.Summary = Fmt.Join(ho.Ip, ho.Vendor.Length > 0 ? "· " + ho.Vendor : "", ho.OpenPorts.Count > 0 ? "· " + ho.OpenPorts.Count + " open port(s)" : "");
        b.AddSection()
            .Add("IP address", ho.Ip).Add("Host name", ho.HostName).Add("MAC address", ho.Mac).Add("Manufacturer", ho.Vendor)
            .AddAlways("Ping", ho.PingMs < 0 ? "No reply (found via ARP or port)" : ho.PingMs == 0 ? "This device / local" : ho.PingMs + " ms")
            .Add("Open ports", NetworkScanCollector.PortsText(ho)).Add("Role", ho.Role);

        var gConnect = b.Group("Connect", "\uE8CE");
        gConnect.Summary = ho.OpenPorts.Count > 0 ? NetworkScanCollector.PortsText(ho) : "No open ports found";
        gConnect.PreferExpanded(true);
        var http = ho.OpenPorts.Contains(80) || ho.OpenPorts.Contains(8080) || ho.OpenPorts.Contains(8000);
        var https = ho.OpenPorts.Contains(443) || ho.OpenPorts.Contains(8443);
        if (https) b.Add(new BladeAction("Open in browser (HTTPS)", "", () => { ManagementService.Open("https://" + ho.Ip); return Task.CompletedTask; }, isPrimary: true));
        if (http) b.Add(new BladeAction("Open in browser (HTTP)", "", () => { ManagementService.Open("http://" + ho.Ip); return Task.CompletedTask; }, isPrimary: !https));
        if (ho.OpenPorts.Contains(3389))
            b.Add(new BladeAction("Remote Desktop", "", () => { ManagementService.Open("mstsc.exe", "/v:" + ho.Ip); return Task.CompletedTask; }));
        if (ho.OpenPorts.Contains(445) || ho.OpenPorts.Contains(139))
            b.Add(new BladeAction("Open file shares", "", () => { ManagementService.Open("explorer.exe", "\\\\" + ho.Ip); return Task.CompletedTask; }));
        if (ho.OpenPorts.Contains(22))
            b.Add(new BladeAction("SSH (command prompt)", "", () => { ManagementService.Open("cmd.exe", "/k ssh " + ho.Ip); return Task.CompletedTask; }));
        var gTools = b.Group("Tools", "\uE9D9");
        gTools.Summary = "Ping, re-scan ports, wake on LAN, copy details";
        b.Add(new BladeAction("Ping", "", () => owner.NetworkToolAsync("ping", ho.Ip, b), disabledReason: ho.IsThisDevice ? "This is the local device." : null));
        b.Add(new BladeAction("Re-scan ports", "", () => owner.RescanHostAsync(ho, b)));
        if (ho.Mac.Length > 0 && !ho.IsThisDevice)
            b.Add(new BladeAction("Wake on LAN", "", () => b.RunAsync("Sending magic packet…", () => NetworkScanService.WakeOnLan(ho.Mac), refreshSection: false)));
        b.Add(Copy(b, "Copy details", () => $"{ho.Ip}\t{ho.HostName}\t{ho.Mac}\t{ho.Vendor}\t{NetworkScanCollector.PortsText(ho)}"));
        return b;
    }

    private static BladeAction Copy(BladeViewModel b, string label, Func<string> text) => new(label, "\uE8C8", () =>
    {
        try
        {
            System.Windows.Clipboard.SetText(text());
            b.SetMessage("Copied to the clipboard.", RowStatus.Good);
        }
        catch (Exception ex) { b.SetMessage("Could not copy: " + ex.Message, RowStatus.Critical); }
        return Task.CompletedTask;
    });

    private static RowStatus SeverityStatus(string severity) => severity switch { "Critical" => RowStatus.Critical, "Warning" => RowStatus.Warning, "Info" => RowStatus.Info, _ => RowStatus.None };

    // ------------------------------------------------------------------ event log
    private static BladeViewModel Event(MainViewModel owner, EventItem ev)
    {
        var b = new BladeViewModel(owner, "events", ev.Title) { Subtitle = Fmt.DateTime(ev.Time) + " · " + ev.Category };
        b.Status = SeverityStatus(ev.Severity);
        b.StatusText = ev.Severity == "Info" ? null : ev.Severity;
        b.TypeKey = "event";
        var gDetails = b.Group("Details", "\uE946");
        gDetails.Summary = ev.Provider + " · event " + ev.EventId + " · " + ev.Level;
        b.AddSection()
            .Add("Time", ev.Time.ToString("yyyy-MM-dd HH:mm:ss")).Add("Log", ev.Log).Add("Source", ev.Provider).Add("Event ID", ev.EventId.ToString()).Add("Level", ev.Level)
            .Add("Computer", ev.Computer).Add("Logged by", ev.User).Add("Record", ev.RecordId);
        var gFields = b.Group("Event data", "\uE8A1");
        gFields.Summary = ev.Summary.Length > 0 ? ev.Summary : ev.Fields.Count + " decoded field(s)";
        gFields.PreferExpanded(true);
        var fields = b.AddSection();
        foreach (var (k, v) in ev.Fields)
        {
            if (v.Length == 0 || v == "-") continue;
            var label = k switch { "TargetUserName" => "Account", "TargetDomainName" => "Domain", "SubjectUserName" => "Performed by", "IpAddress" => "Source address", "WorkstationName" => "Source workstation", "LogonType" => "Logon type", "ImagePath" => "Service binary", "ServiceName" => "Service", _ => k };
            var value = k == "LogonType" ? EventLogService.LogonType(v) : k is "SubStatus" or "Status" ? v + " (" + EventLogService.LogonFailureReason(v, "") + ")" : v;
            fields.Add(label, value);
        }
        if (ev.Message.Length > 0) b.Group("Message", "\uE8BD").Summary = "The full text Windows logged";
        if (ev.Message.Length > 0) b.AddSection().Text = ev.Message.Length > 2500 ? ev.Message[..2500] + "…" : ev.Message;

        var gActions = b.Group("Actions", "\uE712");
        gActions.Summary = "Jump to the account, service or tool this event is about";
        // Contextual jumps
        var account = ev.Fields.GetValueOrDefault("TargetUserName", "");
        if (ev.EventId is 4625 or 4740 or 4720 or 4722 or 4724 or 4726 or 4738 && account.Length > 0 && !account.EndsWith('$'))
            b.Add(new BladeAction("Manage account", "\uE77B", () =>
            {
                owner.NavigateTo("users");
                owner.OpenEntity("users", "user|" + account);
                if (owner.Blade is null || owner.Blade.SectionKey != "users") owner.ShowBlade(b);
                if (owner.Blade == b) b.SetMessage(account + " is not a local account on this device (domain or Microsoft account).", RowStatus.Info);
                return Task.CompletedTask;
            }, isPrimary: true));
        if (ev.EventId is 4732 or 4728 or 4756 or 4733)
        {
            var member = ev.Fields.GetValueOrDefault("MemberName", "");
            var name = member.Contains('\\') ? member.Split('\\').Last() : member.StartsWith("CN=") ? member.Split(',')[0][3..] : member;
            if (name.Length > 0 && name != "-")
                b.Add(new BladeAction("Manage account", "\uE77B", () => { owner.NavigateTo("users"); owner.OpenEntity("users", "user|" + name); return Task.CompletedTask; }, isPrimary: true));
        }
        if (ev.EventId == 7045)
        {
            var svc = ev.Fields.GetValueOrDefault("ServiceName", "");
            b.Add(new BladeAction("Open service", "\uE90F", () =>
            {
                owner.NavigateTo("services");
                var section = owner.Profile?["services"];
                var row = section?.Cards.Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows).FirstOrDefault(r => r.Tag is ServiceItem s && (s.Name.Equals(svc, StringComparison.OrdinalIgnoreCase) || s.DisplayName.Equals(svc, StringComparison.OrdinalIgnoreCase)));
                if (row?.Tag is ServiceItem si) owner.OpenEntity("services", EntityKey(si));
                else { owner.ShowBlade(b); b.SetMessage("The service '" + svc + "' is no longer installed.", RowStatus.Info); }
                return Task.CompletedTask;
            }, isPrimary: true));
            var exe = ManagementService.ExecutableFromCommand(ev.Fields.GetValueOrDefault("ImagePath", ""));
            if (exe is not null && System.IO.File.Exists(exe))
            {
                b.Add(new BladeAction("Open file location", "\uE8B7", () => { ManagementService.OpenFolder(exe); return Task.CompletedTask; }));
                b.Add(new BladeAction("Check on VirusTotal", "\uE72E", () =>
                {
                    var hash = ProcessService.Sha256(exe);
                    if (hash is null) b.SetMessage("The file could not be read to compute its hash.", RowStatus.Critical);
                    else ManagementService.Open("https://www.virustotal.com/gui/file/" + hash);
                    return Task.CompletedTask;
                }));
            }
        }
        if (ev.Log.Contains("Defender"))
        {
            b.Add(new BladeAction("Open Scanners page", "\uE9D9", () => { owner.NavigateTo("scanners"); return Task.CompletedTask; }, isPrimary: true));
            b.Add(Open("Protection history", "\uE71B", "windowsdefender://history"));
        }
        if (ev.EventId is 6008 or 41 or 1001 or 7034)
            b.Add(new BladeAction("Reliability Monitor", "\uE9D9", () => { ManagementService.Open("perfmon.exe", "/rel"); return Task.CompletedTask; }, isPrimary: true));
        if (ev.EventId is 4625 or 4740)
            b.Add(new BladeAction("Lockout policy (Compliance)", "\uE9D5", () => { owner.NavigateTo("compliance"); return Task.CompletedTask; }));
        var ip = ev.Fields.GetValueOrDefault("IpAddress", "");
        if (ip.Length > 0 && ip != "-" && ip != "::1" && !ip.StartsWith("127."))
            b.Add(new BladeAction("Ping source", "\uE968", () => owner.NetworkToolAsync("ping", ip, b)));
        b.Use(gActions);
        b.Add(Copy(b, "Copy details", () => $"{ev.Time:yyyy-MM-dd HH:mm:ss}\t{ev.Log}\t{ev.Provider}\t{ev.EventId}\t{ev.Title}\r\n{ev.Summary}\r\n\r\n{ev.Message}"));
        b.Add(Open("Event Viewer", "\uE7BA", "eventvwr.msc"));
        return b;
    }

    // ------------------------------------------------------------------ certificates
    private static BladeViewModel Certificate(MainViewModel owner, CertificateItem ce)
    {
        var b = new BladeViewModel(owner, "certs", ce.Subject) { Subtitle = ce.StoreLocation + " › " + CertificateService.StoreLabel(ce.Store) };
        b.Status = CertificatesCollector.Status(ce);
        b.StatusText = ce.Flag.Length > 0 ? ce.Flag : null;
        var expiry = ce.IsExpired ? RowStatus.Warning : ce.DaysToExpiry <= CertificateService.ExpiringDays ? RowStatus.Info : RowStatus.None;
        b.TypeKey = "certificate";
        var gDetails = b.Group("Details", "\uE946");
        gDetails.Summary = (ce.IsSelfSigned ? "Self-signed" : "Issued by " + ce.Issuer) + " · " + (ce.IsExpired ? "expired" : ce.DaysToExpiry + " days left");
        b.AddSection()
            .Add("Subject", ce.Subject).Add("Friendly name", ce.FriendlyName).Add("Issuer", ce.IsSelfSigned ? ce.Issuer + " (self-signed)" : ce.Issuer)
            .Add("Valid from", Fmt.Date(ce.NotBefore)).AddAlways("Expires", Fmt.Date(ce.NotAfter) + (ce.IsExpired ? " (expired " + Math.Abs(ce.DaysToExpiry) + " days ago)" : " (" + ce.DaysToExpiry + " days)"), expiry)
            .Add("Store", ce.StoreLocation + " › " + CertificateService.StoreLabel(ce.Store) + " (" + ce.Store + ")")
            .AddAlways("Private key", ce.HasPrivateKey ? "Present on this device" : "No", ce.IsRoot && ce.HasPrivateKey ? RowStatus.Critical : RowStatus.None)
            .Add("Signature algorithm", ce.Algorithm).Add("Key size", ce.KeySize > 0 ? ce.KeySize + "-bit" : null)
            .Add("Enhanced key usage", ce.EnhancedKeyUsage).Add("Subject alternative names", ce.SubjectAlternativeNames)
            .Add("Thumbprint (SHA-1)", ce.Thumbprint).Add("Serial number", ce.SerialNumber);
        if (ce.Flag.Length > 0)
        {
            var gFlag = b.Group("Why it is flagged", "\uE7BA", true);
            gFlag.Summary = ce.Flag;
            gFlag.Status = b.Status;
        }
        if (ce.Flag.Length > 0)
            b.AddSection().Text = ce.Flag switch
            {
                var f when f.StartsWith("Root CA with") => "A trusted root whose private key is on this machine can sign certificates for any website or program that this device will then trust. That is how interception proxies and some malware decrypt HTTPS traffic. Unless you installed it yourself for development, remove it.",
                var f when f.StartsWith("Known") => "This root was shipped with software that was later found to expose the private key to everyone (Superfish, eDellRoot and similar). Remove it.",
                var f when f.StartsWith("Not in") => "This root is trusted by this device but is not part of Microsoft's Trusted Root Program, so it was added locally: by an antivirus or firewall that inspects HTTPS, a corporate proxy or Group Policy, a development tool (mkcert, Fiddler, IIS Express), or by software you would rather not trust. Keep it if you can attribute it; remove it if you cannot.",
                "Expired" => "Expired certificates in the Personal store stop services and clients that use them (RDP, IIS, VPN, 802.1X). If nothing uses it, remove it to reduce noise.",
                var f when f.StartsWith("Expires") => "Renew the certificate before it expires to avoid an outage for whatever uses it.",
                "Self-signed" => "Self-signed certificates in the Personal store are usually created by Windows itself (Remote Desktop, IIS, WinRM) or by development tools. They are fine for local use but browsers and other machines will not trust them.",
                _ => "The signature algorithm or key size is below current recommendations (SHA-256 and 2048-bit RSA). Reissue if the certificate is still in use."
            };
        var gManage = b.Group("Manage", "\uE713");
        gManage.Summary = "Export, remove, look up or copy the thumbprint";
        var machine = ce.StoreLocation.StartsWith("Local");
        var admin = machine && !owner.IsElevated ? "Changing the local machine store requires administrator rights." : null;
        b.Add(new BladeAction("Export (.cer)", "\uE8DA", () => b.RunAsync("Exporting…", () => CertificateService.Export(ce, System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DeviceAdvisor", "Certificates")), refreshSection: false)));
        b.Add(new BladeAction("Remove from store", "\uE74D", () => b.RunAsync("Removing certificate…", () => CertificateService.Remove(ce)),
            isDestructive: true, confirm: $"Remove '{ce.Subject}' from {ce.StoreLocation} › {CertificateService.StoreLabel(ce.Store)}?\n\n" + (ce.IsRoot ? "Anything signed by this root will stop being trusted. Windows can re-add roots from the Microsoft program automatically; roots that came from software or policy may be re-installed by them." : "Programs that use this certificate (and its private key, if present) will stop working."),
            disabledReason: admin));
        b.Add(Open("Look up on crt.sh", "\uE71B", "https://crt.sh/?q=" + ce.Thumbprint));
        b.Add(Copy(b, "Copy thumbprint", () => ce.Thumbprint));
        b.Add(Open("Certificate Manager", "\uEB95", machine ? "certlm.msc" : "certmgr.msc"));
        return b;
    }

    // ------------------------------------------------------------------ persistence
    private static BladeViewModel WmiSubscription(MainViewModel owner, WmiSubscriptionItem ws)
    {
        var b = new BladeViewModel(owner, "persistence", ws.FilterName + " → " + ws.ConsumerName) { Subtitle = ws.ConsumerType };
        b.Status = ws.IsKnownGood ? RowStatus.Good : ws.ConsumerType is "CommandLineEventConsumer" or "ActiveScriptEventConsumer" ? RowStatus.Warning : RowStatus.Info;
        b.StatusText = ws.IsKnownGood ? "Windows default" : b.Status == RowStatus.Warning ? "Runs code" : "Review";
        b.AddSection("Details")
            .Add("Filter", ws.FilterName).Add("Namespace", ws.Namespace).Add("Trigger query", ws.FilterQuery)
            .Add("Consumer", ws.ConsumerName).Add("Consumer type", ws.ConsumerType).Add("Runs", ws.ConsumerPayload).Add("Binding", ws.BindingPath);
        b.AddSection("What it means").Text = ws.IsKnownGood
            ? "Windows registers this subscription itself to log Service Control Manager events. It is safe."
            : ws.ConsumerType switch
            {
                "CommandLineEventConsumer" => "Whenever the trigger query fires, WMI runs the command shown under 'Runs', as SYSTEM, with no visible window and no file on disk pointing at it. This is the textbook fileless persistence technique; it is also used by a few legitimate management agents. Remove it unless you can attribute it.",
                "ActiveScriptEventConsumer" => "Whenever the trigger query fires, WMI runs the embedded VBScript or JScript as SYSTEM. Legitimate uses are rare; remove it unless you can attribute it.",
                _ => "This consumer writes to a log or sends mail when the trigger fires. It cannot run code by itself, but check that the trigger and destination make sense."
            };
        b.Add(new BladeAction("Remove subscription", "\uE74D", () => b.RunAsync("Removing WMI subscription…", () => PersistenceService.DeleteSubscription(ws)),
            isDestructive: true, confirm: $"Remove the WMI subscription '{ws.FilterName}' → '{ws.ConsumerName}'?\n\nThe binding, and the filter and consumer if nothing else uses them, are deleted.",
            disabledReason: ws.IsKnownGood ? "This is a Windows default; leave it in place." : owner.IsElevated ? null : "Requires administrator rights."));
        b.Add(Copy(b, "Copy details", () => $"{ws.FilterName}\t{ws.FilterQuery}\t{ws.ConsumerName}\t{ws.ConsumerType}\t{ws.ConsumerPayload}"));
        b.Add(Open("WMI Control", "\uE8F1", "wmimgmt.msc"));
        return b;
    }

    private static BladeViewModel Hook(MainViewModel owner, PersistenceService.AutorunHook ah)
    {
        var b = new BladeViewModel(owner, "persistence", ah.Location + " › " + ah.ValueName) { Subtitle = ah.IsDefault ? "At Windows default" : "Changed from default" };
        b.Status = ah.IsDefault ? RowStatus.Good : RowStatus.Critical;
        b.StatusText = ah.IsDefault ? "Default" : "Changed";
        b.AddSection("Details")
            .Add("Location", ah.Location).Add("Value name", ah.ValueName).AddAlways("Current value", ah.Value.Length == 0 ? "(empty)" : ah.Value, ah.IsDefault ? RowStatus.None : RowStatus.Critical)
            .Add("Expected", ah.Expected).Add("Registry key", (ah.Hive == Microsoft.Win32.RegistryHive.LocalMachine ? @"HKLM\" : @"HKCU\") + ah.KeyPath);
        b.AddSection("Why it matters").Text = ah.Why;
        if (!ah.IsDefault)
            b.Add(new BladeAction("Reset to default", "\uE72C", () => b.RunAsync("Resetting…", () => PersistenceService.ResetHook(ah)), isPrimary: true, isDestructive: true,
                confirm: $"Reset {ah.Location} {ah.ValueName} to the Windows default?\n\nCurrent: {(ah.Value.Length == 0 ? "(empty)" : ah.Value)}\nDefault: {ah.DefaultValue ?? "(value removed)"}\n\nIf a security product or management agent set this deliberately it may stop working.",
                disabledReason: !ah.CanFix ? "Edit this value by hand: remove only the entries you do not recognise." : ah.Hive == Microsoft.Win32.RegistryHive.LocalMachine && !owner.IsElevated ? "Requires administrator rights." : null));
        var exe = ManagementService.ExecutableFromCommand(ah.Value);
        if (!ah.IsDefault && exe is not null && System.IO.File.Exists(exe))
            b.Add(new BladeAction("Open file location", "\uE8B7", () => { ManagementService.OpenFolder(exe); return Task.CompletedTask; }));
        b.Add(new BladeAction("Open in Registry Editor", "\uE8F1", () => { PersistenceService.OpenInRegedit(ah); return Task.CompletedTask; }));
        b.Add(Copy(b, "Copy value", () => ah.Value));
        return b;
    }

    // ------------------------------------------------------------------ listeners
    private static BladeViewModel Listener(MainViewModel owner, ListenerItem li)
    {
        var title = $"{li.Protocol} {li.Port}" + (li.WellKnown.Length > 0 ? " · " + li.WellKnown : "");
        var b = new BladeViewModel(owner, "listeners", title) { Subtitle = Fmt.Join(li.ProcessName, "(PID " + li.Pid + ")", li.ServiceNames.Length > 0 ? "· " + li.ServiceNames : "") };
        var risky = li.ExposedToNetwork && (ListenerService.IsRisky(li.Port, li.Protocol) || (li.ProcessPath.Length > 0 && !li.Signature.StartsWith("Signed")));
        b.Status = !li.ExposedToNetwork ? RowStatus.Good : risky ? RowStatus.Warning : RowStatus.Info;
        b.StatusText = !li.ExposedToNetwork ? "Not reachable" : risky ? "Reachable · review" : "Reachable";
        b.TypeKey = "listener";
        var gDetails = b.Group("Details", "\uE946");
        gDetails.Summary = li.Protocol + " " + li.Port + " · " + li.ProcessName + " · " + li.FirewallVerdict;
        b.AddSection()
            .Add("Protocol", li.Protocol).Add("Port", li.Port.ToString()).Add("Service", li.WellKnown).Add("Bound to", ListenerService.AddressText(li.LocalAddress) + " (" + li.LocalAddress + ")")
            .Add("Process", li.ProcessName + " (PID " + li.Pid + ")").Add("Path", li.ProcessPath).Add("Windows service", li.ServiceNames)
            .AddAlways("Signature", li.Signature.Length > 0 ? li.Signature : "n/a", li.ProcessPath.Length > 0 && !li.Signature.StartsWith("Signed") ? RowStatus.Warning : RowStatus.None)
            .AddAlways("Firewall", li.FirewallVerdict, li.ExposedToNetwork ? (risky ? RowStatus.Warning : RowStatus.Info) : RowStatus.Good)
            .Add("Matching rules", li.FirewallRules);
        b.AddSection("What it means").Text = !li.ExposedToNetwork
            ? "Nothing outside this device can connect to this port: it is bound to loopback, blocked by a rule, or blocked by the firewall's default inbound policy."
            : (ListenerService.IsRisky(li.Port, li.Protocol) ? "This service is a common target (remote access, file sharing, databases or legacy protocols). Make sure it is meant to be reachable and that it requires strong authentication, or block it. " : "")
              + "Other devices on the network can reach this port. That is expected for services you rely on (file sharing at home, a web server you run); anything you do not recognise deserves a block rule.";

        var self = li.Pid == Environment.ProcessId;
        var protectedReason = self ? "This is Device Advisor itself." : li.Pid <= 4 ? "System processes cannot be ended." : null;
        var admin = owner.IsElevated ? null : "Changing firewall rules requires administrator rights.";
        var blocked = li.FirewallRules.Contains(ListenerService.BlockRuleName(li), StringComparison.OrdinalIgnoreCase);
        var gFirewall = b.Group("Firewall", "\uE72E");
        gFirewall.Summary = li.FirewallVerdict + (blocked ? " · blocked by a Device Advisor rule" : "");
        gFirewall.Status = !li.ExposedToNetwork ? RowStatus.Good : risky ? RowStatus.Warning : RowStatus.Info;
        gFirewall.PreferExpanded(risky);
        if (!blocked && !IsLoopback(li.LocalAddress))
            b.Add(new BladeAction("Block from network", "\uE72E", () => b.RunAsync("Adding block rule…", () => ListenerService.BlockAsync(li)), isPrimary: li.ExposedToNetwork,
                confirm: $"Add an inbound block rule for {li.Protocol} {li.Port}" + (li.ProcessPath.Length > 0 ? " on " + li.ProcessName : "") + "?\n\nOther devices will no longer be able to connect. The rule is named '" + ListenerService.BlockRuleName(li) + "' and can be removed here or in Windows Firewall.", disabledReason: admin));
        if (blocked)
            b.Add(new BladeAction("Remove block rule", "\uE72C", () => b.RunAsync("Removing block rule…", () => ListenerService.UnblockAsync(li)), isPrimary: true, disabledReason: admin));
        var gProcess = b.Group("Process", "\uE9D9");
        gProcess.Summary = li.ProcessName + " (PID " + li.Pid + ")" + (li.ServiceNames.Length > 0 ? " · " + li.ServiceNames : "");
        b.Add(new BladeAction("Open process", "\uE9D9", () =>
        {
            owner.NavigateTo("processes");
            var section = owner.Profile?["processes"];
            var row = section?.Cards.Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows).FirstOrDefault(r => r.Tag is ProcessItem pi && pi.Pid == li.Pid);
            if (row?.Tag is ProcessItem pr) owner.OpenEntity("processes", EntityKey(pr));
            else { owner.ShowBlade(b); b.SetMessage("The process is not in the current snapshot; refresh the Processes page.", RowStatus.Info); }
            return Task.CompletedTask;
        }));
        b.Add(new BladeAction("End process", "\uE74D", () => b.RunAsync("Ending " + li.ProcessName + "…", () => ProcessService.Kill(li.Pid, false)),
            isDestructive: true, confirm: $"End {li.ProcessName} (PID {li.Pid})?\n\nEvery port it listens on closes; a Windows service may be restarted automatically.", disabledReason: protectedReason));
        if (li.ProcessPath.Length > 0 && System.IO.File.Exists(li.ProcessPath))
        {
            b.Add(new BladeAction("Open file location", "\uE8B7", () => { ManagementService.OpenFolder(li.ProcessPath); return Task.CompletedTask; }));
            b.Add(new BladeAction("Check on VirusTotal", "\uE72E", () =>
            {
                var hash = ProcessService.Sha256(li.ProcessPath);
                if (hash is null) b.SetMessage("The file could not be read to compute its hash.", RowStatus.Critical);
                else ManagementService.Open("https://www.virustotal.com/gui/file/" + hash);
                return Task.CompletedTask;
            }));
        }
        b.Add(Copy(b, "Copy details", () => $"{li.Protocol}\t{li.LocalAddress}:{li.Port}\t{li.ProcessName}\t{li.Pid}\t{li.ProcessPath}\t{li.ServiceNames}\t{li.FirewallVerdict}"));
        b.Use(gFirewall);
        b.Add(Open("Windows Firewall", "\uE72E", "wf.msc"));
        return b;
    }

    private static bool IsLoopback(string address) => address is "127.0.0.1" or "::1" || address.StartsWith("127.");

    // ------------------------------------------------------------------ vulnerabilities
    private static BladeViewModel Vulnerability(MainViewModel owner, VulnerabilityItem vu)
    {
        var b = new BladeViewModel(owner, "software", vu.App) { Subtitle = vu.Version + " · " + vu.Status };
        var max = vu.MaxScore;
        b.Status = vu.Cves.Count == 0 ? (vu.Status.StartsWith("Lookup failed") ? RowStatus.Info : RowStatus.Good) : max >= 9 ? RowStatus.Critical : max >= 7 ? RowStatus.Warning : RowStatus.Info;
        b.StatusText = vu.Cves.Count == 0 ? (vu.Status.StartsWith("Lookup failed") ? "Unknown" : "No known CVEs") : $"{vu.Cves.Count} CVE(s) · max CVSS {max:0.0}";
        b.AddSection("Details").Add("Application", vu.App).Add("Installed version", vu.Version).Add("Publisher", vu.Publisher).Add("CPE queried", vu.Cpe).Add("Match", vu.Confidence).AddAlways("Result", vu.Status, b.Status);
        if (vu.Cves.Count > 0)
        {
            var sec = b.AddSection("CVEs (highest score first)");
            foreach (var c in vu.Cves.Take(25))
            {
                var status = c.Score >= 9 ? RowStatus.Critical : c.Score >= 7 ? RowStatus.Warning : c.Score >= 4 ? RowStatus.Info : RowStatus.None;
                var summary = c.Summary.Length > 220 ? c.Summary[..220] + "…" : c.Summary;
                sec.Add(c.Id, $"{(c.Score > 0 ? c.Score.ToString("0.0") + " " + VulnerabilityService.SeverityLabel(c.Severity) : "unscored")}" + (c.Published is not null ? " · " + Fmt.Date(c.Published) : "") + " · " + summary, status);
            }
            if (vu.Cves.Count > 25) sec.Add("…", $"{vu.Cves.Count - 25} more on NVD");
        }
        b.AddSection("About the match").Text = "The application name was matched to an NVD product identifier (CPE) from a curated list and the installed version was compared with the vulnerable version ranges NVD publishes. Vendors sometimes back-port fixes without changing the version, and the installed version may already include the fix, so treat this as a prompt to update rather than proof of exposure.";
        b.Add(new BladeAction("Check for an update (Installer)", "\uE895", () =>
        {
            owner.OpenInstallerUpdates();
            return Task.CompletedTask;
        }, isPrimary: vu.Cves.Count > 0));
        var top = vu.Cves.FirstOrDefault();
        if (top is not null) b.Add(Open("Open " + top.Id + " on NVD", "\uE71B", "https://nvd.nist.gov/vuln/detail/" + top.Id));
        b.Add(Open("All NVD results for this version", "\uE71B", "https://nvd.nist.gov/vuln/search/results?form_type=Advanced&cpe_version=" + Uri.EscapeDataString(vu.Cpe) + "&isCpeNameSearch=true"));
        b.Add(new BladeAction("Open application", "\uE71D", () =>
        {
            var section = owner.Profile?["software"];
            var row = section?.Cards.Where(c => c.Table is not null).SelectMany(c => c.Table!.Rows).FirstOrDefault(r => r.Tag is SoftwareItem s && s.Name == vu.App && s.Version == vu.Version);
            if (row?.Tag is SoftwareItem si) owner.OpenEntity("software", EntityKey(si));
            return Task.CompletedTask;
        }));
        b.Add(Open("Apps & features", "\uE713", "ms-settings:appsfeatures"));
        return b;
    }

    // ------------------------------------------------------------------ browser extensions
    private static BladeViewModel Extension(MainViewModel owner, BrowserExtensionItem be)
    {
        var b = new BladeViewModel(owner, "extensions", be.Name) { Subtitle = be.Browser + " · " + be.Profile + " · " + be.Version };
        var sideloaded = !be.FromStore && !be.ForcedByPolicy;
        b.Status = !be.Enabled ? RowStatus.None : sideloaded ? RowStatus.Warning : be.RiskyPermissions.Count > 0 ? RowStatus.Info : RowStatus.Good;
        b.StatusText = !be.Enabled ? "Disabled" : sideloaded ? "Sideloaded" : be.RiskyPermissions.Count > 0 ? "Broad permissions" : "Store extension";
        var running = BrowserExtensionService.IsBrowserRunning(be);
        var blocked = BrowserExtensionService.IsBlocked(be);
        b.TypeKey = "extension";
        var gDetails = b.Group("Details", "\uE946");
        gDetails.Summary = be.Browser + " · " + be.Profile + " · " + (be.Enabled ? "enabled" : "disabled");
        b.AddSection()
            .Add("Extension", be.Name).Add("Browser", be.Browser).Add("Profile", be.Profile).Add("Version", be.Version).Add("ID", be.Id)
            .AddAlways("Enabled", Fmt.YesNo(be.Enabled)).AddAlways("Source", be.ForcedByPolicy ? "Installed by policy (administrator)" : be.FromStore ? "Official store" : "Not from a store (sideloaded, unpacked or developer mode)", sideloaded && be.Enabled ? RowStatus.Warning : RowStatus.None)
            .Add("Installed", be.InstalledAt).Add("Policy", blocked ? "Blocked by policy" : null).Add("Homepage", be.Homepage).Add("Location", be.Path);
        var gPerms = b.Group("Permissions", "\uE72E");
        gPerms.Summary = be.RiskyPermissions.Count > 0
            ? be.RiskyPermissions.Count + " broad permission(s) of " + be.Permissions.Count
            : be.Permissions.Count + " declared permission(s)";
        gPerms.Status = be.RiskyPermissions.Count > 0 ? RowStatus.Warning : RowStatus.None;
        gPerms.PreferExpanded(be.RiskyPermissions.Count > 0);
        if (be.RiskyPermissions.Count > 0) gDetails.PreferExpanded(false);
        var perms = b.AddSection();
        if (be.Permissions.Count == 0) perms.AddAlways("Declared", "None");
        foreach (var p in be.RiskyPermissions) perms.Add(p, PermissionText(p), RowStatus.Warning);
        var rest = be.Permissions.Where(p => !be.RiskyPermissions.Contains(p)).Distinct().ToList();
        if (rest.Count > 0) perms.Add("Other", string.Join(", ", rest));
        b.Use(gDetails);
        if (be.Description.Length > 0) b.AddSection("Description").Text = be.Description;

        var gManage = b.Group("Manage", "\uE713");
        gManage.Summary = blocked ? "Blocked by policy" : be.ForcedByPolicy ? "Installed by policy" : "Remove, block or open it";
        var otherUser = !be.Profile.StartsWith(Environment.UserName + " ", StringComparison.OrdinalIgnoreCase);
        var removeReason = running ? "Close " + be.Browser + " first (use Close browser)." : otherUser && !owner.IsElevated ? "Another user's profile: requires administrator rights." : be.ForcedByPolicy ? "Installed by policy: the browser reinstalls it. Remove the ExtensionInstallForcelist entry instead." : null;
        b.Add(new BladeAction("Remove extension", "\uE74D", () => b.RunAsync("Removing " + be.Name + "…", () => BrowserExtensionService.Remove(be)),
            isPrimary: true, isDestructive: true, confirm: $"Remove '{be.Name}' from {be.Browser} ({be.Profile})?\n\nThe extension files and its entry in the profile are deleted. Its saved settings are removed too.", disabledReason: removeReason));
        if (running)
            b.Add(new BladeAction("Close " + be.Browser, "\uE8BB", () => b.RunAsync("Closing " + be.Browser + "…", () => BrowserExtensionService.CloseBrowserAsync(be)),
                confirm: $"Close every {be.Browser} window now?\n\nUnsaved form data in open tabs is lost; most browsers restore the tabs on the next start."));
        var policyAdmin = owner.IsElevated ? null : "Browser policies can only be written as administrator.";
        if (!blocked)
            b.Add(new BladeAction("Block by policy", "\uE72E", () => b.RunAsync("Writing policy…", () => BrowserExtensionService.Block(be, true)),
                confirm: $"Block '{be.Name}' in {be.Browser} by policy (all users)?\n\nThe browser disables and removes it at its next start and shows it as blocked by your administrator; it cannot be reinstalled until unblocked here.",
                disabledReason: be.ForcedByPolicy ? "Installed by policy; edit the force list instead." : policyAdmin));
        else
            b.Add(new BladeAction("Unblock", "\uE72C", () => b.RunAsync("Removing policy block…", () => BrowserExtensionService.Block(be, false)), disabledReason: policyAdmin));
        if (be.BrowserExe.Length > 0)
            b.Add(new BladeAction("Open in " + be.Browser, "\uE8A7", () => { var r = BrowserExtensionService.OpenInBrowser(be); if (!r.Ok) b.SetMessage(r); return Task.CompletedTask; }));
        b.Add(Open("Store page", "\uE71B", be.StoreUrl));
        if (be.Path.Length > 0 && (System.IO.Directory.Exists(be.Path) || System.IO.File.Exists(be.Path)))
            b.Add(OpenFolder("Open folder", "\uE8B7", System.IO.Directory.Exists(be.Path) ? be.Path : System.IO.Path.GetDirectoryName(be.Path)!));
        b.Add(Copy(b, "Copy ID", () => be.Id));
        return b;
    }

    private static string PermissionText(string p) => p switch
    {
        "<all_urls>" or "*://*/*" or "http://*/*" or "https://*/*" => "Read and change all your data on every website",
        "file:///*" => "Read local files opened in the browser",
        "webRequest" or "webRequestBlocking" => "Observe and modify network requests",
        "declarativeNetRequest" or "declarativeNetRequestWithHostAccess" => "Block or redirect network requests",
        "cookies" => "Read and change cookies (session tokens)",
        "history" => "Read browsing history",
        "tabs" => "See the URLs and titles of open tabs",
        "clipboardRead" => "Read the clipboard",
        "nativeMessaging" => "Talk to programs installed on this PC",
        "debugger" => "Attach the debugger to pages (full control)",
        "proxy" => "Change proxy settings (route traffic elsewhere)",
        "management" => "Manage other extensions",
        "scripting" => "Inject scripts into pages",
        "downloads" => "Manage downloads",
        "privacy" => "Change privacy settings",
        "contentSettings" => "Change site permissions",
        "webNavigation" => "Track page navigation",
        "browsingData" => "Clear browsing data",
        "identity" => "Access your account identity",
        "pageCapture" or "desktopCapture" or "tabCapture" => "Capture page or screen content",
        "geolocation" => "Access your location",
        _ => p.EndsWith("://*/*") ? "Read and change data on " + p : "Elevated permission"
    };
}
