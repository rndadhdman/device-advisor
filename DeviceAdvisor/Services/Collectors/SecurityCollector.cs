using System.Globalization;
using DeviceAdvisor.Models;
using Microsoft.Win32;

namespace DeviceAdvisor.Services.Collectors;

internal static class SecurityCollector
{
    private sealed class Checks
    {
        public int Passed;
        public int Total;
        public readonly InfoCard Posture = new("Security posture", "Baseline checks evaluated on this device");

        public void Add(string label, bool? pass, string passText, string failText, string? unknownText = null, RowStatus failStatus = RowStatus.Warning)
        {
            if (pass is null)
            {
                Posture.Add(label, unknownText ?? "Could not be determined", RowStatus.Info);
                return;
            }
            Total++;
            if (pass.Value) Passed++;
            Posture.Add(label, pass.Value ? passText : failText, pass.Value ? RowStatus.Good : failStatus);
        }

        public void Info(string label, string text, RowStatus status = RowStatus.Info) => Posture.Add(label, text, status);
    }

    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("security", "Security", "", "Antivirus, firewall, encryption, platform security and account hardening");
        var c = new Checks();
        s.Cards.Add(c.Posture);

        // ---------------- Antivirus ----------------
        var av = s.AddCard("Antivirus and antimalware");
        var products = Wmi.Query("SELECT displayName, productState, pathToSignedProductExe, timestamp FROM AntiVirusProduct", @"root\SecurityCenter2");
        var defender = Wmi.First("SELECT * FROM MSFT_MpComputerStatus", @"root\Microsoft\Windows\Defender");

        bool? avEnabled = null;
        bool? avUpToDate = null;
        var avNames = new List<string>();
        if (products.Count > 0)
        {
            var t = new InfoTable("Product", "Real-time protection", "Definitions", "Last reported") { ColumnWeights = new[] { 2.0, 1.2, 1.2, 1.4 } };
            foreach (var pr in products)
            {
                var state = Wmi.Int(pr, "productState");
                var enabled = (state & 0x1000) != 0;
                var current = (state & 0x10) == 0;
                avNames.Add(Wmi.Str(pr, "displayName"));
                if (enabled)
                {
                    avEnabled = true;
                    avUpToDate = (avUpToDate ?? true) && current;
                }
                else avEnabled ??= false;
                t.Add(enabled ? (current ? RowStatus.Good : RowStatus.Warning) : RowStatus.Info,
                    Wmi.Str(pr, "displayName"),
                    enabled ? "Enabled" : "Disabled / passive",
                    current ? "Up to date" : "Out of date",
                    Wmi.Str(pr, "timestamp"));
            }
            av.Table = t;
        }

        if (defender is not null)
        {
            var rtp = Wmi.Bool(defender, "RealTimeProtectionEnabled");
            var sigDate = Wmi.Date(defender, "AntivirusSignatureLastUpdated");
            var sigAge = Wmi.Int(defender, "AntivirusSignatureAge");
            var quick = Wmi.Date(defender, "QuickScanEndTime");
            var full = Wmi.Date(defender, "FullScanEndTime");
            var tamper = Wmi.Bool(defender, "IsTamperProtected");
            av.Add("Microsoft Defender antivirus", Fmt.EnabledDisabled(Wmi.Bool(defender, "AntivirusEnabled")))
                .Add("Real-time protection", Fmt.EnabledDisabled(rtp), rtp == true ? RowStatus.Good : rtp == false ? RowStatus.Warning : RowStatus.None)
                .Add("Cloud / network protection", Fmt.EnabledDisabled(Wmi.Bool(defender, "NISEnabled")))
                .Add("Behavior monitoring", Fmt.EnabledDisabled(Wmi.Bool(defender, "BehaviorMonitorEnabled")))
                .Add("Tamper protection", Fmt.EnabledDisabled(tamper), tamper == true ? RowStatus.Good : RowStatus.None)
                .Add("Signature version", Wmi.Str(defender, "AntivirusSignatureVersion"))
                .Add("Signatures updated", sigDate is null ? "" : $"{Fmt.DateTime(sigDate)} ({sigAge} day(s) old)", sigAge > 7 ? RowStatus.Warning : RowStatus.None)
                .Add("Engine version", Wmi.Str(defender, "AMEngineVersion"))
                .Add("Platform version", Wmi.Str(defender, "AMProductVersion"))
                .Add("Last quick scan", quick is null ? "" : $"{Fmt.DateTime(quick)} ({Fmt.DaysAgo(quick)})")
                .Add("Last full scan", full is null ? "Never" : $"{Fmt.DateTime(full)} ({Fmt.DaysAgo(full)})");
            if (rtp == true)
            {
                avEnabled = true;
                avUpToDate = sigAge <= 7;
            }
            else if (avEnabled is null && rtp == false && (Wmi.Bool(defender, "AMRunningMode") is null))
            {
                avEnabled = products.Count == 0 ? false : avEnabled;
            }
        }
        if (products.Count == 0 && defender is null) av.Add("Status", "No antivirus product reported to Security Center", RowStatus.Critical);

        c.Add("Antivirus protection", avEnabled, "Enabled" + (avNames.Count > 0 ? " (" + string.Join(", ", avNames.Distinct()) + ")" : ""), "No real-time antivirus protection is active", failStatus: RowStatus.Critical);
        c.Add("Antivirus definitions", avEnabled == true ? avUpToDate : null, "Up to date", "Definitions are out of date", "Not applicable");

        // ---------------- Firewall ----------------
        var fw = s.AddCard("Windows Firewall");
        var profiles = new (string name, string key)[] { ("Domain profile", "DomainProfile"), ("Private profile", "StandardProfile"), ("Public profile", "PublicProfile") };
        bool? allOn = true;
        foreach (var (name, key) in profiles)
        {
            var fwPolicy = Reg.GetInt(RegistryHive.LocalMachine, $@"SOFTWARE\Policies\Microsoft\WindowsFirewall\{key}", "EnableFirewall");
            var local = Reg.GetInt(RegistryHive.LocalMachine, $@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\{key}", "EnableFirewall");
            var enabled = (fwPolicy ?? local) switch { 1 => true, 0 => false, _ => (bool?)null };
            if (enabled is null) allOn = null;
            else if (!enabled.Value) allOn = allOn == null ? null : false;
            var inbound = Reg.GetInt(RegistryHive.LocalMachine, $@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\{key}", "DefaultInboundAction");
            fw.Add(name, enabled is null ? "Unknown" : (enabled.Value ? "On" : "Off") + (inbound == 1 ? ", inbound blocked by default" : inbound == 0 ? ", inbound allowed by default" : "") + (fwPolicy is not null ? " (policy)" : ""),
                enabled == true ? RowStatus.Good : enabled == false ? RowStatus.Critical : RowStatus.Info);
        }
        var fwProducts = Wmi.Query("SELECT displayName, productState FROM FirewallProduct", @"root\SecurityCenter2");
        foreach (var f in fwProducts)
        {
            var state = Wmi.Int(f, "productState");
            fw.Add("Third-party firewall", Wmi.Str(f, "displayName") + ((state & 0x1000) != 0 ? " (enabled)" : " (disabled)"));
            if ((state & 0x1000) != 0) allOn = true;
        }
        var mpssvc = Wmi.First("SELECT State FROM Win32_Service WHERE Name = 'mpssvc'");
        fw.Add("Firewall service", Wmi.Str(mpssvc, "State"));
        c.Add("Firewall", allOn, "Enabled on all network profiles", "Disabled on one or more network profiles", failStatus: RowStatus.Critical);

        // ---------------- Encryption ----------------
        var enc = s.AddCard("Drive encryption (BitLocker)");
        var bitlocker = StorageCollector.BitLockerStatus();
        var systemDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
        bool? osEncrypted = null;
        if (bitlocker.Count > 0)
        {
            var t = new InfoTable("Volume", "Protection status") { ColumnWeights = new[] { 1.0, 3.0 } };
            foreach (var kv in bitlocker.OrderBy(k => k.Key))
            {
                var on = kv.Value.StartsWith("On", StringComparison.OrdinalIgnoreCase);
                t.Add(on ? RowStatus.Good : kv.Key.Equals(systemDrive, StringComparison.OrdinalIgnoreCase) ? RowStatus.Warning : RowStatus.None, kv.Key, kv.Value);
            }
            enc.Table = t;
            if (bitlocker.TryGetValue(systemDrive, out var osStatus)) osEncrypted = osStatus.StartsWith("On", StringComparison.OrdinalIgnoreCase);
            else osEncrypted = false;
        }
        else
        {
            enc.Add("BitLocker", p.IsElevated ? "BitLocker is not available or no encryptable volumes were found" : "Status requires administrator rights", RowStatus.Info);
        }
        var deviceEncryption = Reg.GetInt(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\BitLocker", "PreventDeviceEncryption");
        enc.AddIf(deviceEncryption is not null, "Device encryption policy", deviceEncryption == 1 ? "Prevented" : "Allowed");
        c.Add("System drive encryption", osEncrypted, $"BitLocker is on for {systemDrive}", $"BitLocker is not protecting {systemDrive}", "Requires administrator rights");

        // ---------------- Platform security ----------------
        var plat = s.AddCard("Platform security");
        var secureBoot = Reg.GetInt(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled");
        var firmware = Reg.GetInt(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control", "PEFirmwareType");
        plat.Add("Firmware mode", firmware == 2 ? "UEFI" : firmware == 1 ? "Legacy BIOS" : "Unknown", firmware == 1 ? RowStatus.Warning : RowStatus.None)
            .Add("Secure Boot", secureBoot == 1 ? "Enabled" : secureBoot == 0 ? "Disabled" : "Unsupported / unknown", secureBoot == 1 ? RowStatus.Good : secureBoot == 0 ? RowStatus.Warning : RowStatus.Info);
        c.Add("Secure Boot", secureBoot switch { 1 => true, 0 => false, _ => (bool?)null }, "Enabled", "Disabled", "Not supported by this firmware");

        bool? tpm2 = null;
        if (Wmi.TryQuery("SELECT SpecVersion, IsEnabled_InitialValue FROM Win32_Tpm", @"root\cimv2\Security\MicrosoftTpm", out var tpms, out _))
        {
            var t = tpms.FirstOrDefault();
            if (t is null)
            {
                tpm2 = false;
                plat.Add("TPM", "Not present", RowStatus.Warning);
            }
            else
            {
                var spec = Wmi.Str(t, "SpecVersion").Split(',').FirstOrDefault()?.Trim() ?? "";
                tpm2 = spec.StartsWith("2") && Wmi.Bool(t, "IsEnabled_InitialValue") != false;
                plat.Add("TPM", $"Present, specification {spec}" + (Wmi.Bool(t, "IsEnabled_InitialValue") == false ? " (disabled)" : ""), tpm2 == true ? RowStatus.Good : RowStatus.Warning);
            }
        }
        else plat.Add("TPM", "Requires administrator rights", RowStatus.Info);
        c.Add("TPM 2.0", tpm2, "Present and enabled", "TPM 2.0 is not present or not enabled", "Requires administrator rights");

        var dg = Wmi.First("SELECT * FROM Win32_DeviceGuard", @"root\Microsoft\Windows\DeviceGuard");
        if (dg is not null)
        {
            var vbs = Wmi.Int(dg, "VirtualizationBasedSecurityStatus");
            var running = Wmi.Str(dg, "SecurityServicesRunning").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
            var hvci = running.Contains("2");
            var credGuard = running.Contains("1");
            plat.Add("Virtualization-based security", vbs switch { 2 => "Running", 1 => "Enabled but not running", _ => "Not enabled" }, vbs == 2 ? RowStatus.Good : RowStatus.None)
                .Add("Memory integrity (HVCI)", hvci ? "Running" : "Off", hvci ? RowStatus.Good : RowStatus.None)
                .Add("Credential Guard", credGuard ? "Running" : "Off", credGuard ? RowStatus.Good : RowStatus.None)
                .Add("System Guard Secure Launch", running.Contains("3") ? "Running" : "Off");
            c.Add("Memory integrity", hvci, "Running", "Memory integrity (HVCI) is off");
        }
        var lsa = Reg.GetInt(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Lsa", "RunAsPPL");
        plat.Add("LSA protection", lsa is 1 or 2 ? "Enabled" : "Not configured", lsa is 1 or 2 ? RowStatus.Good : RowStatus.None);
        var dep = Wmi.Int(Wmi.First("SELECT DataExecutionPrevention_SupportPolicy FROM Win32_OperatingSystem"), "DataExecutionPrevention_SupportPolicy");
        plat.Add("Data Execution Prevention", dep switch { 0 => "Always off", 1 => "Always on", 2 => "Opt-in (Windows programs only)", 3 => "Opt-out", _ => "" }, dep == 0 ? RowStatus.Warning : RowStatus.None);
        var kernelDma = Reg.GetInt(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Kernel DMA Protection", "DeviceEnumerationPolicy");
        plat.AddIf(kernelDma is not null, "Kernel DMA device enumeration policy", kernelDma switch { 0 => "Block all", 1 => "Allow only compatible", 2 => "Allow all", _ => "" });

        // ---------------- Accounts and access ----------------
        var acc = s.AddCard("Accounts and access control");
        var lua = Reg.GetInt(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA");
        var consent = Reg.GetInt(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin");
        var secureDesktop = Reg.GetInt(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "PromptOnSecureDesktop");
        var uacOn = lua == 1;
        acc.Add("User Account Control", uacOn ? "Enabled" : "Disabled", uacOn ? RowStatus.Good : RowStatus.Critical)
            .Add("UAC prompt level", consent switch
            {
                0 => "Never notify (elevate silently)",
                1 => "Prompt for credentials on secure desktop",
                2 => "Prompt for consent on secure desktop",
                3 => "Prompt for credentials",
                4 => "Prompt for consent",
                5 => "Prompt for consent for non-Windows binaries (default)",
                _ => ""
            }, consent == 0 ? RowStatus.Warning : RowStatus.None)
            .Add("Secure desktop for prompts", Fmt.YesNo(secureDesktop == 1));
        c.Add("User Account Control", uacOn, "Enabled", "UAC is disabled", failStatus: RowStatus.Critical);

        var rdpDenied = Reg.GetInt(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections");
        var nla = Reg.GetInt(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp", "UserAuthentication");
        var rdpOn = rdpDenied == 0;
        acc.Add("Remote Desktop", rdpOn ? "Enabled" + (nla == 1 ? " (network level authentication required)" : " (NLA not required)") : "Disabled", rdpOn && nla != 1 ? RowStatus.Warning : rdpOn ? RowStatus.Info : RowStatus.None);
        c.Info("Remote Desktop", rdpOn ? "Enabled" : "Disabled", rdpOn ? RowStatus.Info : RowStatus.Good);

        var autoLogon = Reg.GetString(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "AutoAdminLogon") == "1";
        acc.Add("Automatic logon", autoLogon ? "Enabled for " + Reg.GetString(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "DefaultUserName") : "Disabled", autoLogon ? RowStatus.Warning : RowStatus.Good);
        c.Add("Automatic logon", !autoLogon, "Disabled", "A user is logged on automatically without a password prompt");

        var accounts = Wmi.Query("SELECT Name, Disabled, SID, PasswordRequired FROM Win32_UserAccount WHERE LocalAccount = TRUE");
        var guest = accounts.FirstOrDefault(a => Wmi.Str(a, "SID").EndsWith("-501"));
        var builtinAdmin = accounts.FirstOrDefault(a => Wmi.Str(a, "SID").EndsWith("-500"));
        var guestDisabled = guest is null ? (bool?)null : Wmi.Bool(guest, "Disabled") == true;
        var adminDisabled = builtinAdmin is null ? (bool?)null : Wmi.Bool(builtinAdmin, "Disabled") == true;
        acc.Add("Guest account", guest is null ? "Not present" : guestDisabled == true ? "Disabled" : "Enabled", guestDisabled == false ? RowStatus.Warning : RowStatus.None)
            .Add("Built-in Administrator", builtinAdmin is null ? "Not present" : (adminDisabled == true ? "Disabled" : "Enabled") + " (" + Wmi.Str(builtinAdmin, "Name") + ")", adminDisabled == false ? RowStatus.Warning : RowStatus.None);
        c.Add("Guest account", guestDisabled, "Disabled", "The Guest account is enabled");
        c.Add("Built-in Administrator", adminDisabled, "Disabled", "The built-in Administrator account is enabled");

        var admins = LocalGroups.Members("Administrators");
        acc.Add("Local administrators", admins.Count == 0 ? "" : string.Join(", ", admins), admins.Count > 3 ? RowStatus.Warning : RowStatus.None);
        c.Info("Local administrator accounts", admins.Count + " member(s)", admins.Count > 3 ? RowStatus.Warning : RowStatus.Info);

        var noPassword = accounts.Where(a => Wmi.Bool(a, "Disabled") != true && Wmi.Bool(a, "PasswordRequired") == false).Select(a => Wmi.Str(a, "Name")).ToList();
        acc.AddIf(noPassword.Count > 0, "Enabled accounts without password requirement", string.Join(", ", noPassword), RowStatus.Warning);

        var policy = NetApi.GetPasswordPolicy();
        if (policy is not null)
        {
            acc.Add("Minimum password length", policy.MinLength + " characters", policy.MinLength >= 8 ? RowStatus.Good : RowStatus.None)
                .Add("Maximum password age", NetApi.AgeText(policy.MaxAgeSeconds))
                .Add("Password history", policy.HistoryLength + " remembered")
                .Add("Account lockout threshold", policy.LockoutThreshold == 0 ? "Never locks out" : policy.LockoutThreshold + " invalid attempts", policy.LockoutThreshold == 0 ? RowStatus.Info : RowStatus.Good)
                .AddIf(policy.LockoutThreshold > 0, "Lockout duration", (policy.LockoutDurationSeconds / 60) + " minutes");
            c.Add("Password length policy", policy.MinLength >= 8, $"Minimum {policy.MinLength} characters", $"Minimum password length is {policy.MinLength} characters (8+ recommended)");
        }

        var inactivity = Reg.GetInt(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "InactivityTimeoutSecs");
        var ssActive = Reg.GetString(RegistryHive.CurrentUser, @"Control Panel\Desktop", "ScreenSaveActive") == "1";
        var ssSecure = Reg.GetString(RegistryHive.CurrentUser, @"Control Panel\Desktop", "ScreenSaverIsSecure") == "1";
        var ssTimeout = Reg.GetString(RegistryHive.CurrentUser, @"Control Panel\Desktop", "ScreenSaveTimeOut");
        acc.Add("Machine inactivity lock", inactivity is > 0 ? (inactivity.Value / 60) + " minutes (policy)" : "Not configured by policy")
            .Add("Screen saver lock (current user)", ssActive ? (ssSecure ? "Locks after " + ssTimeout + " s" : "Active but does not lock") : "Off");

        // ---------------- Legacy protocols ----------------
        var legacy = s.AddCard("Legacy features");
        var features = Wmi.Query("SELECT Name, InstallState FROM Win32_OptionalFeature WHERE Name = 'SMB1Protocol' OR Name = 'SMB1Protocol-Client' OR Name = 'SMB1Protocol-Server' OR Name = 'MicrosoftWindowsPowerShellV2' OR Name = 'MicrosoftWindowsPowerShellV2Root' OR Name = 'TelnetClient' OR Name = 'TFTP'");
        string FeatureState(string name)
        {
            var feature = features.FirstOrDefault(f => Wmi.Str(f, "Name") == name);
            // When the feature list came back but the feature is not in it, it has been removed from this Windows build.
            if (feature is null) return features.Count > 0 ? "Absent" : "Unknown";
            return Wmi.Int(feature, "InstallState") switch { 1 => "Enabled", 2 => "Disabled", 3 => "Absent", _ => "Unknown" };
        }
        var smb1 = FeatureState("SMB1Protocol");
        var smb1Server = Reg.GetInt(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "SMB1");
        var smb1Off = smb1 == "Disabled" || smb1 == "Absent" || smb1Server == 0;
        legacy.Add("SMBv1 protocol", smb1 == "Unknown" ? (smb1Server == 0 ? "Disabled (server)" : "Unknown") : smb1, smb1Off ? RowStatus.Good : smb1 == "Enabled" ? RowStatus.Critical : RowStatus.Info);
        c.Add("SMBv1 disabled", smb1 == "Unknown" && smb1Server is null ? null : smb1Off, "Disabled", "SMBv1 is enabled (vulnerable legacy protocol)", failStatus: RowStatus.Critical);
        var psv2 = FeatureState("MicrosoftWindowsPowerShellV2");
        legacy.Add("PowerShell 2.0 engine", psv2, psv2 == "Enabled" ? RowStatus.Warning : psv2 == "Unknown" ? RowStatus.Info : RowStatus.Good);
        c.Add("PowerShell 2.0 removed", psv2 == "Unknown" ? null : psv2 != "Enabled", "Disabled", "The PowerShell 2.0 engine is enabled (bypasses modern logging)");
        legacy.Add("Telnet client", FeatureState("TelnetClient"), FeatureState("TelnetClient") == "Enabled" ? RowStatus.Warning : RowStatus.None)
            .Add("TFTP client", FeatureState("TFTP"), FeatureState("TFTP") == "Enabled" ? RowStatus.Warning : RowStatus.None);
        var llmnr = Reg.GetInt(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient", "EnableMulticast");
        legacy.Add("LLMNR", llmnr == 0 ? "Disabled by policy" : "Enabled (default)", llmnr == 0 ? RowStatus.Good : RowStatus.None);

        // ---------------- OS support and updates (cross-references) ----------------
        var build = int.TryParse(Reg.GetString(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuild"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? b : 0;
        c.Add("Supported Windows version", build == 0 ? null : build >= 22000, "Windows 11", "Windows 10 reached end of support on 14 Oct 2025", failStatus: RowStatus.Critical);

        // Shares the cached Windows Update history with the Windows Update section (definition and Store updates excluded).
        var lastOsUpdate = UpdatesCollector.LastOsUpdate.Value;
        var days = lastOsUpdate is null ? (int?)null : (int)(DateTime.Now - lastOsUpdate.Value).TotalDays;
        c.Add("Windows Update recency", days is null ? null : days <= 45, $"Last Windows update installed {Fmt.DaysAgo(lastOsUpdate)}", $"No Windows updates installed for {days} days", "No update history available", failStatus: days > 90 ? RowStatus.Critical : RowStatus.Warning);

        p.SecurityChecksPassed = c.Passed;
        p.SecurityChecksTotal = c.Total;
        c.Posture.Subtitle = $"{c.Passed} of {c.Total} baseline checks passed ({p.SecurityScore}%)";
        c.Posture.Status = p.SecurityScore >= 85 ? RowStatus.Good : p.SecurityScore >= 60 ? RowStatus.Warning : RowStatus.Critical;
        c.Posture.StatusText = p.SecurityScore + "% score";

        s.Summary = $"{p.SecurityScore}% · {c.Passed}/{c.Total} checks passed";
        return s;
    }
}
