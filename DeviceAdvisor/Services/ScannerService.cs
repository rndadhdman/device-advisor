using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>
/// Microsoft Defender operations plus a catalogue of one-time scanners that are downloaded from the
/// vendor on demand into %LocalAppData%\DeviceAdvisor\Scanners and run with their documented silent switches.
/// </summary>
public static class ScannerService
{
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(30) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DeviceAdvisor", "1.0"));
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return c;
    }

    /// <summary>Downloaded scanners: under the data folder, so a portable copy carries them on the stick.</summary>
    public static string RootFolder => Path.Combine(Apps.AppPaths.Root, "Scanners");

    public static string DefenderCmd
    {
        get
        {
            var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
            if (File.Exists(pf)) return pf;
            // Newer platform builds live under ProgramData; pick the highest version.
            try
            {
                var platform = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows Defender", "Platform");
                if (Directory.Exists(platform))
                {
                    var latest = Directory.GetDirectories(platform).OrderByDescending(d => d).Select(d => Path.Combine(d, "MpCmdRun.exe")).FirstOrDefault(File.Exists);
                    if (latest is not null) return latest;
                }
            }
            catch
            {
            }
            return pf;
        }
    }

    // ------------------------------------------------------------------ catalogue
    /// <summary>
    /// The Malicious Software Removal Tool return values, as published in KB891716. The Safety Scanner shares the
    /// executable family but Microsoft does not document its codes, so msert results are read from its log instead.
    /// </summary>
    private static string MrtExit(int code) => code switch
    {
        0 => "No infection was found.",
        1 => "The tool could not run in this environment.",
        2 => "Administrator rights are required.",
        3 => "This version of Windows is not supported.",
        4 => "The scanner could not be initialised.",
        6 => "At least one infection was detected and removed, with no errors.",
        7 => "At least one infection was detected, and errors were encountered while handling it.",
        8 => "An infection was removed; manual steps are needed to finish.",
        9 => "An infection was removed; manual steps are needed and errors occurred.",
        10 => "An infection was removed; a restart is needed to finish.",
        11 => "An infection was removed; a restart is needed and errors occurred.",
        12 => "An infection was removed; manual steps and a restart are needed.",
        13 => "An infection was removed; a restart is needed, with no errors.",
        _ => "Finished with exit code " + code + "."
    };

    public static List<ScannerItem> Catalog()
    {
        var list = new List<ScannerItem>();
        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        // ---------------------------------------------------------------- Malicious Software Removal Tool (built in)
        // Switches and return values: KB890830 and KB891716.
        var mrt = new ScannerItem
        {
            Key = "mrt", Name = "Malicious Software Removal Tool", Vendor = "Microsoft", Type = "Built-in malware removal", Kind = ScannerKind.BuiltIn,
            Description = "The MSRT ships with Windows and is refreshed every Patch Tuesday through Windows Update. It targets prevalent malware families rather than everything Defender knows, and removes what it finds.",
            License = "Included with Windows", HomePage = "https://support.microsoft.com/topic/kb890830",
            FileName = "MRT.exe", ExecutablePath = Path.Combine(windir, "System32", "MRT.exe"),
            LogPath = Path.Combine(windir, "debug", "mrt.log"),
            Interactive = true, RequiresAdmin = true,
            Notes = "Runs without a window; every run is appended to %windir%\\debug\\mrt.log. Definitions arrive through Windows Update, so there is nothing to download here. Microsoft notes that a quiet run may not finish cleaning rootkit families that need a restart."
        };
        mrt.Modes.Add(new ScanMode("Quick scan", "/Q", "Quiet scan of the places malware most commonly hides, removing what it finds (a few minutes).", true) { Removes = true });
        mrt.Modes.Add(new ScanMode("Full scan, detect only", "/Q /F /N", "Quiet extended scan of every drive that records findings in the log without removing anything."));
        mrt.Modes.Add(new ScanMode("Full scan and remove", "/Q /F:Y", "Quiet extended scan of every drive that automatically cleans everything it detects (can take hours).") { Removes = true });
        mrt.ExitCodeText = MrtExit;
        mrt.IsSuccessExit = code => code == 0 || code is >= 6 and <= 13;
        list.Add(mrt);

        // ---------------------------------------------------------------- Microsoft Safety Scanner
        // /Q /F /N are the switches Microsoft's own Invoke-MSERTScan.ps1 (CSS-Exchange) builds; the exit codes are
        // undocumented, and that same script decides the outcome by looking for "Threat Detected" in the log.
        var msert = new ScannerItem
        {
            Key = "msert", Name = "Microsoft Safety Scanner", Vendor = "Microsoft", Type = "On-demand antimalware",
            Description = "A stand-alone scanner built on the Defender engine with the full, current definition set. It runs alongside any installed antivirus and removes what it finds.",
            License = "Free; each download is valid for 10 days", HomePage = "https://learn.microsoft.com/defender-endpoint/safety-scanner-download",
            DownloadUrl = "https://go.microsoft.com/fwlink/?LinkId=212732", FileName = "msert.exe",
            LogPath = Path.Combine(windir, "debug", "msert.log"), ThreatMarker = "Threat Detected",
            Interactive = true, RequiresAdmin = true, DefinitionsMaxAgeDays = 10,
            Notes = "Definitions are baked into the download and expire after 10 days; Device Advisor fetches a fresh copy automatically before a scan when the local copy is older than that. Microsoft documents no exit codes for this tool, so the result is read from %windir%\\debug\\msert.log."
        };
        msert.Modes.Add(new ScanMode("Quick scan", "/Q", "Quiet quick scan that removes what it finds.", true) { Removes = true });
        msert.Modes.Add(new ScanMode("Full scan, detect only", "/Q /F /N", "Quiet full scan of all drives that only reports; nothing is removed."));
        msert.Modes.Add(new ScanMode("Full scan and remove", "/Q /F:Y", "Quiet full scan of all drives that automatically cleans everything it detects (can take hours).") { Removes = true });
        msert.ExitCodeText = code => code == 0 ? "The scan finished." : "The scan finished with exit code " + code + " (Microsoft does not document these codes).";
        msert.IsSuccessExit = _ => true;
        list.Add(msert);

        // ---------------------------------------------------------------- Kaspersky Virus Removal Tool
        // Switches: support.kaspersky.com/15679. -silent requires -accepteula; -processlevel takes 1, 2 or 3.
        var kvrt = new ScannerItem
        {
            Key = "kvrt", Name = "Kaspersky Virus Removal Tool", Vendor = "Kaspersky", Type = "On-demand antimalware",
            Description = "A portable scanner with Kaspersky's engine and current databases baked into each build. Detects and neutralises malware, adware and riskware; it does not provide real-time protection.",
            License = "Free for home use; EULA and KSN statement accepted with -accepteula", HomePage = "https://www.kaspersky.com/downloads/free-virus-removal-tool",
            DownloadUrl = "", FileName = "KVRT.exe", LogPath = "{reports}", LogPattern = "*.*",
            Interactive = true, RequiresAdmin = true,
            Notes = "Kaspersky serves this file only to a browser, and its US site currently answers \"Downloads are unavailable for US customers\". Use Get from vendor page, save KVRT.exe into the scanner folder, then Re-check and the silent scans below become available. -accepteula accepts the licence, privacy policy and KSN statement; -d puts the reports and quarantine in the scanner folder."
        };
        kvrt.Modes.Add(new ScanMode("Silent scan, high and medium severity", "-accepteula -silent -adinsilent -processlevel 2 -dontencrypt -details -d \"{reports}\"",
            "Scans memory, startup objects and the system drive and neutralises high and medium severity detections automatically.", true) { Removes = true });
        kvrt.Modes.Add(new ScanMode("Silent scan, high severity only", "-accepteula -silent -adinsilent -processlevel 1 -dontencrypt -details -d \"{reports}\"",
            "The same scan, acting only on objects Kaspersky rates high severity.") { Removes = true });
        kvrt.Modes.Add(new ScanMode("Silent scan, everything including riskware", "-accepteula -silent -adinsilent -processlevel 3 -dontencrypt -details -d \"{reports}\"",
            "The widest setting: acts on low severity findings and riskware as well. Expect more false positives.") { Removes = true });
        kvrt.Modes.Add(new ScanMode("Scan a folder\u2026", "-accepteula -silent -adinsilent -processlevel 2 -dontencrypt -details -customonly -custom \"{path}\" -d \"{reports}\"",
            "Scans only the folder you choose. -custom adds it to the scan scope and -customonly narrows the scan to that scope, so the default areas are left out.") { Removes = true });
        kvrt.ExitCodeText = code => code == 0
            ? "The scan finished; the report in the scanner folder lists what was found."
            : "Finished with exit code " + code + " (Kaspersky does not document these codes). See the report in the scanner folder.";
        kvrt.IsSuccessExit = _ => true;
        list.Add(kvrt);

        // ---------------------------------------------------------------- Trellix Stinger
        // Trellix deliberately does not publish the switch list (the FAQ points at Stinger's own help menu);
        // --REPORTPATH= is vendor-confirmed, the rest is the long-established set used by deployment scripts.
        var stinger = new ScannerItem
        {
            Key = "stinger", Name = "Trellix Stinger", Vendor = "Trellix (McAfee)", Type = "Targeted malware removal",
            Description = "Stinger detects and removes a curated list of prevalent threats and includes a rootkit scanner. It is not a substitute for full antivirus but is quick to run and needs no installation.",
            License = "Free; vendor licence terms apply", HomePage = "https://www.trellix.com/downloads/free-tools/stinger/",
            DownloadUrl = "https://downloadcenter.trellix.com/products/mcafee-avert/stinger/stinger64.exe", FileName = "stinger64.exe",
            LogPath = "{reports}", LogPattern = "*.html",
            Interactive = true, RequiresAdmin = true,
            Notes = "Each build carries its own signatures, so re-download for fresh detection. Stinger writes an HTML report into the folder given by --REPORTPATH and moves what it repairs to C:\\Quarantine\\Stinger. Trellix does not publish the switch list \u2014 open Stinger's own Help menu to see it \u2014 so Device Advisor uses the long-established set (--GO --SILENT --ADL --REPORTPATH=)."
        };
        stinger.Modes.Add(new ScanMode("Silent scan, all local drives", "--GO --SILENT --ADL --REPORTPATH=\"{reports}\"",
            "Scans every local drive without a window and repairs what it detects, writing an HTML report into the scanner's reports folder.", true) { Removes = true, LogExtension = "html" });
        stinger.Modes.Add(new ScanMode("Silent scan, default locations", "--GO --SILENT --REPORTPATH=\"{reports}\"",
            "Scans only the locations Stinger checks by default (running processes, the registry and the Windows folder) and repairs detections.") { Removes = true, LogExtension = "html" });
        stinger.ExitCodeText = code => code == 0
            ? "The scan finished."
            : "Finished with exit code " + code + " (Trellix does not document these codes). Open the HTML report for the detail.";
        stinger.IsSuccessExit = _ => true;
        list.Add(stinger);

        // ---------------------------------------------------------------- Malwarebytes AdwCleaner
        // Switches: help.malwarebytes.com command-line options for AdwCleaner. /path moves the working directory
        // (quarantine, logs and settings) out of C:\AdwCleaner and into the scanner's own folder.
        var adw = new ScannerItem
        {
            Key = "adwcleaner", Name = "Malwarebytes AdwCleaner", Vendor = "Malwarebytes", Type = "Adware and PUP removal",
            Description = "Specialised in adware, browser hijackers, toolbars and potentially unwanted programs that traditional antivirus often leaves alone. Portable; nothing is installed.",
            License = "Free; vendor EULA accepted with /eula", HomePage = "https://www.malwarebytes.com/adwcleaner",
            DownloadUrl = "https://downloads.malwarebytes.com/file/adwcleaner", FileName = "adwcleaner.exe",
            LogPath = "{reports}", LogPattern = "*.txt",
            Interactive = true, RequiresAdmin = true,
            Notes = "AdwCleaner refreshes its own definitions from Malwarebytes at the start of every run. /eula accepts the vendor licence and /noreboot stops it restarting the computer by itself. Device Advisor passes /path so the logs and quarantine land in the scanner's reports folder, but AdwCleaner still creates its own C:\\AdwCleaner directory; the last action below runs the vendor's /uninstall to clear it."
        };
        adw.Modes.Add(new ScanMode("Scan only", "/eula /scan /noreboot /path \"{reports}\"",
            "Updates its definitions, detects adware and PUPs and writes a report. Nothing is removed.", true));
        adw.Modes.Add(new ScanMode("Scan, including preinstalled software", "/eula /scan /noreboot /preinstalled /path \"{reports}\"",
            "As above, but manufacturer software that came with the computer is included in the results."));
        adw.Modes.Add(new ScanMode("Scan and clean", "/eula /clean /noreboot /path \"{reports}\"",
            "Quarantines everything detected. Browsers are closed if they hold on to a detected item; the computer is not restarted.") { Removes = true });
        adw.Modes.Add(new ScanMode("Clear AdwCleaner's own data (/uninstall)", "/eula /uninstall",
            "Runs the vendor's own uninstall command, which deletes the C:\\AdwCleaner directory AdwCleaner creates \u2014 including everything it has quarantined. Nothing on this computer is scanned.") { Removes = true });
        adw.ExitCodeText = code => code switch
        {
            0 => "The run finished.",
            87 => "AdwCleaner rejected one of the switches (ERROR_INVALID_PARAMETER).",
            -2029758717 => "AdwCleaner refused to start (0x87045703), which is what it returns when it is not running with administrator rights.",
            _ => "Finished with exit code 0x" + code.ToString("X8") + " (Malwarebytes does not document these codes). The log has the detail."
        };
        adw.IsSuccessExit = _ => true;
        list.Add(adw);

        // ---------------------------------------------------------------- HitmanPro
        // Switch list mirrors HitmanPro's own /? output; /quiet auto-accepts the EULA, /scanonly guarantees no changes.
        var hmp = new ScannerItem
        {
            Key = "hitmanpro", Name = "HitmanPro", Vendor = "Sophos", Type = "Second-opinion cloud scanner",
            Description = "A behaviour-based second-opinion scanner that checks suspicious files against several cloud engines. Scanning is free; removing what it finds needs the 30-day trial licence.",
            License = "Free scan; removal needs the free 30-day trial", HomePage = "https://www.sophos.com/en-us/products/hitmanpro/downloads",
            DownloadUrl = "https://download.sophos.com/endpoint/clients/HitmanPro_x64.exe", FileName = "HitmanPro_x64.exe",
            LogPath = "{reports}", LogPattern = "hitmanpro-*.*",
            Interactive = true, RequiresAdmin = false,
            Notes = "/noinstall keeps it portable, /quiet runs it without a window and accepts the licence agreement, and /scanonly guarantees nothing is touched. A report-only scan works as a standard user (the log then records the licence as Free); run Device Advisor as administrator to let it read every account and driver. The report lands in the scanner's reports folder as UTF-16 text."
        };
        hmp.Modes.Add(new ScanMode("Quick scan, report only", "/quiet /noinstall /scanonly /quick /log=\"{log}\" /logtype=txt",
            "Cloud-assisted scan of memory and the program load points. Nothing is installed and nothing is removed.", true) { LogExtension = "txt" });
        hmp.Modes.Add(new ScanMode("Full scan, report only", "/quiet /noinstall /scanonly /log=\"{log}\" /logtype=txt",
            "Full cloud-assisted scan. Nothing is installed and nothing is removed.") { LogExtension = "txt" });
        hmp.Modes.Add(new ScanMode("Full scan, report only, no file upload", "/quiet /noinstall /scanonly /noupload /log=\"{log}\" /logtype=txt",
            "The full scan with /noupload, so suspicious files are never sent to Sophos for analysis. Classification is then based on the local engines only.") { LogExtension = "txt" });
        hmp.Modes.Add(new ScanMode("Remove detections", "", "Quarantines everything HitmanPro found.")
        {
            UnavailableReason = "HitmanPro only removes detections under a licence, and the free 30-day trial has to be activated in HitmanPro's own window. Run a report-only scan here, then use Open scanner to start the trial and remove what it found."
        });
        hmp.ExitCodeText = code => code == 0
            ? "The scan finished."
            : "Finished with exit code " + code + " (Sophos does not publish these codes). Open the report for the detail.";
        hmp.IsSuccessExit = _ => true;
        list.Add(hmp);

        // ---------------------------------------------------------------- ESET Online Scanner
        var eset = new ScannerItem
        {
            Key = "eset", Name = "ESET Online Scanner", Vendor = "ESET", Type = "On-demand antimalware",
            Description = "ESET's engine with signatures downloaded at run time. Fully interactive: full, quick or custom scan is chosen in its own window.",
            License = "Free for home use", HomePage = "https://www.eset.com/int/home/online-scanner/",
            DownloadUrl = "https://download.eset.com/com/eset/tools/online_scanner/latest/esetonlinescanner.exe", FileName = "esetonlinescanner.exe",
            LogPath = "", Interactive = true, RequiresAdmin = true,
            AutomationBlockedReason = "ESET publishes no command-line switches for the consumer Online Scanner; it fetches its engine at run time and its terms of use have to be accepted in its own window.",
            Notes = "Device Advisor downloads it for you and opens it; the scan itself is driven in ESET's window, which also shows the results. ESET's scriptable command-line scanner (ecls.exe) ships only with the installed Endpoint and Server products, not with the Online Scanner."
        };
        eset.Modes.Add(new ScanMode("Silent scan", "", "Unattended scan without a window.")
        {
            UnavailableReason = "ESET documents no silent or unattended switches for the consumer Online Scanner: its whole flow is a window in which the terms of use are accepted and the scan type chosen. Use Download, then Open scanner. (ESET's scriptable ecls.exe comes only with the installed Endpoint products.)"
        });
        list.Add(eset);

        // ---------------------------------------------------------------- Norton Power Eraser (withdrawn)
        var npe = new ScannerItem
        {
            Key = "npe", Name = "Norton Power Eraser", Vendor = "Gen Digital (Norton)", Type = "Discontinued \u2014 no longer available",
            Description = "An aggressive scanner for deeply embedded threats that regular antivirus missed. Norton withdrew it on 30 April 2026: the tool is no longer supported or functional and Norton offers no replacement.",
            License = "Discontinued on 30 April 2026", HomePage = "https://support.norton.com/sp/static/external/tools/npe.html",
            DownloadUrl = "", FileName = "NPE.exe", LogPath = "", Interactive = false, RequiresAdmin = true,
            RetiredReason = "Norton discontinued Power Eraser on 30 April 2026. The download links have been withdrawn and Norton states the tool no longer functions, so Device Advisor cannot offer it. Microsoft Safety Scanner or Trellix Stinger are the closest replacements in this list.",
            AutomationBlockedReason = "Norton discontinued Power Eraser on 30 April 2026; there is nothing left to download or run.",
            Notes = "Kept in the catalogue so the entry explains what happened to it rather than disappearing without a word."
        };
        npe.Modes.Add(new ScanMode("Silent scan", "", "Unattended scan without a window.")
        {
            UnavailableReason = "Norton discontinued Power Eraser on 30 April 2026: the download has been withdrawn and Norton states the tool is no longer functional. Use Microsoft Safety Scanner or Trellix Stinger instead."
        });
        list.Add(npe);

        // ---------------------------------------------------------------- Emsisoft Emergency Kit
        // a2cmd switches: emsisoft.com/en/commandline-scanner. Exit codes 0 = clean, 1 = infections found.
        var eek = new ScannerItem
        {
            Key = "eek", Name = "Emsisoft Emergency Kit", Vendor = "Emsisoft", Type = "Portable dual-engine scanner",
            Description = "A portable kit with Emsisoft's dual-engine scanner and a command-line scanner (a2cmd). The download is a self-extracting package of about 320 MB that is unpacked once before the command-line scans can run.",
            License = "Free for private use", HomePage = "https://www.emsisoft.com/en/home/emergencykit/",
            DownloadUrl = "https://dl.emsisoft.com/EmsisoftEmergencyKit.exe", FileName = "EmsisoftEmergencyKit.exe",
            LogPath = "{reports}", LogPattern = "eek-*.txt",
            Interactive = true, RequiresAdmin = true,
            ExtractedMarker = "a2cmd.exe", ExtractArguments = "",
            Notes = "Emsisoft documents no switch for unattended extraction, so Extract the kit opens the archive and the folder it should be unpacked into. Once bin64\\a2cmd.exe is there, the command-line scans below run without a window. Run Update databases first."
        };
        eek.Modes.Add(new ScanMode("Update databases (a2cmd)", "@a2cmd.exe /update /l=\"{log}\"",
            "Downloads the current Emsisoft signature databases. Run this before the first scan and whenever you want fresh signatures.", true) { IsUpdate = true, LogExtension = "txt" });
        eek.Modes.Add(new ScanMode("Quick scan (a2cmd)", "@a2cmd.exe /quick /pup /l=\"{log}\"",
            "Scans active programs, traces and the usual hiding places, including potentially unwanted programs. Detections are listed in the log; nothing is removed.") { LogExtension = "txt" });
        eek.Modes.Add(new ScanMode("Malware scan (a2cmd)", "@a2cmd.exe /malware /pup /l=\"{log}\"",
            "Scans every location malware is known to use. Detections are listed in the log; nothing is removed.") { LogExtension = "txt" });
        eek.Modes.Add(new ScanMode("Malware scan and quarantine (a2cmd)", "@a2cmd.exe /malware /pup /q=\"{home}\\quarantine\" /l=\"{log}\"",
            "As the malware scan, but everything detected is moved into a quarantine folder inside the scanner folder.") { Removes = true, LogExtension = "txt" });
        eek.Modes.Add(new ScanMode("Deep scan of the system drive (a2cmd)", "@a2cmd.exe /f={systemdrive}\\ /a /pup /l=\"{log}\"",
            "Scans every file on the system drive, archives included. Slow. Detections are listed in the log; nothing is removed.") { LogExtension = "txt" });
        eek.Modes.Add(new ScanMode("Scan a folder\u2026 (a2cmd)", "@a2cmd.exe /f=\"{path}\" /a /pup /l=\"{log}\"",
            "Scans a folder you choose, archives included. Detections are listed in the log; nothing is removed.") { LogExtension = "txt" });
        eek.ExitCodeText = code => code switch
        {
            0 => "No infections were detected.",
            1 => "Infections were found. See the log.",
            _ => "Finished with exit code " + code + ". See the log."
        };
        eek.IsSuccessExit = code => code is 0 or 1;
        list.Add(eek);

        // ---------------------------------------------------------------- ClamAV
        // --config-file and --datadir belong to freshclam; clamscan takes --database. Exit codes are documented for both.
        var clam = new ScannerItem
        {
            Key = "clamav", Name = "ClamAV", Vendor = "Cisco Talos (open source)", Type = "Open-source command-line antivirus",
            Description = "The open-source ClamAV engine. Device Advisor fetches the latest Windows build from GitHub, downloads the signature databases with freshclam, and scans with clamscan. Reports only; nothing is removed.",
            License = "GPLv2 open source", HomePage = "https://www.clamav.net/", GitHubRepo = "Cisco-Talos/clamav", GitHubAssetSuffix = ".win.x64.zip",
            Kind = ScannerKind.GitHubZip, FileName = "clamscan.exe", LogPath = "{reports}", LogPattern = "clamav-*.log",
            Interactive = false, RequiresAdmin = false,
            Notes = "Run Update definitions (freshclam) once after downloading \u2014 about 300 MB of databases \u2014 and again whenever you want current signatures. Scans run happily as a standard user; files the account cannot read are skipped and listed in the log."
        };
        clam.Modes.Add(new ScanMode("Update definitions (freshclam)", "@freshclam.exe --config-file=\"{home}\\freshclam.conf\" --datadir=\"{db}\" --log=\"{log}\" --stdout",
            "Downloads or refreshes the ClamAV signature databases into the scanner folder.", true)
        {
            IsUpdate = true,
            ExitCodeText = code => code switch
            {
                0 => "The databases are up to date.",
                52 => "A network problem stopped the update.",
                58 => "The database could not be read from the mirror.",
                59 => "The mirrors are not fully synchronised; try again shortly.",
                56 => "The freshclam configuration file was rejected.",
                _ => "freshclam finished with exit code " + code + ". See the log."
            },
            IsSuccessExit = code => code == 0
        });
        clam.Modes.Add(new ScanMode("Scan system drive", "-r --infected --database=\"{db}\" --log=\"{log}\" --stdout {systemdrive}\\",
            "Recursive scan of the whole system drive, listing infected files only. Nothing is removed."));
        clam.Modes.Add(new ScanMode("Scan a folder\u2026", "-r --infected --database=\"{db}\" --log=\"{log}\" --stdout \"{path}\"",
            "Recursive scan of a folder you choose, listing infected files only. Nothing is removed."));
        clam.ExitCodeText = code => code switch
        {
            0 => "No infected files were found.",
            1 => "Infected files were found. See the log.",
            2 => "The scan hit an error (missing databases? run Update definitions).",
            _ => "Finished with exit code " + code + "."
        };
        clam.IsSuccessExit = code => code is 0 or 1;
        list.Add(clam);

        foreach (var item in list) RefreshLocalState(item);
        return list;
    }

    public static void RefreshLocalState(ScannerItem item)
    {
        item.LocalFolder = Path.Combine(RootFolder, item.Key);
        if (item.Kind == ScannerKind.BuiltIn)
        {
            item.IsAvailable = File.Exists(item.ExecutablePath);
            if (item.IsAvailable) item.Version = SafeVersion(item.ExecutablePath);
            return;
        }
        try
        {
            item.ExecutablePath = item.Kind == ScannerKind.GitHubZip
                ? (Directory.Exists(item.LocalFolder) ? Directory.EnumerateFiles(item.LocalFolder, item.FileName, SearchOption.AllDirectories).FirstOrDefault() ?? "" : "")
                : Path.Combine(item.LocalFolder, item.FileName);
            item.IsAvailable = item.ExecutablePath.Length > 0 && File.Exists(item.ExecutablePath);
            if (item.IsAvailable)
            {
                var fi = new FileInfo(item.ExecutablePath);
                item.DownloadedAt = fi.LastWriteTime;
                item.SizeBytes = fi.Length;
                item.Version = SafeVersion(item.ExecutablePath);
            }
        }
        catch
        {
            item.IsAvailable = false;
        }
    }

    private static string SafeVersion(string path)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            return v.FileVersion ?? v.ProductVersion ?? "";
        }
        catch
        {
            return "";
        }
    }

    public static string FolderOf(ScannerItem item) =>
        item.LocalFolder.Length > 0 ? item.LocalFolder : Path.Combine(RootFolder, item.Key);

    public static string ReportsFolder(ScannerItem item)
    {
        var f = Path.Combine(FolderOf(item), "reports");
        Directory.CreateDirectory(f);
        return f;
    }

    /// <summary>Returns the newest log or report file for the scanner, optionally only one written after <paramref name="since"/>.</summary>
    public static string? LatestLog(ScannerItem item, DateTime? since = null)
    {
        try
        {
            var path = item.LogPath.Replace("{reports}", Path.Combine(FolderOf(item), "reports"))
                                   .Replace("{windir}", Environment.GetFolderPath(Environment.SpecialFolder.Windows))
                                   .Replace("{systemdrive}", SystemDrive);
            if (path.Length == 0) return null;
            if (File.Exists(path))
                return since is null || File.GetLastWriteTime(path) >= since ? path : null;
            if (Directory.Exists(path))
                return Directory.EnumerateFiles(path, item.LogPattern.Length > 0 ? item.LogPattern : "*.*", SearchOption.AllDirectories)
                    .Where(f => since is null || File.GetLastWriteTime(f) >= since)
                    .OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
        }
        catch
        {
        }
        return null;
    }

    private static string SystemDrive => Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";

    /// <summary>
    /// A path that is about to be substituted inside "quotes". A single trailing backslash would escape the
    /// closing quote when Windows parses the command line ("C:\" arrives as C:"), so it is doubled.
    /// </summary>
    private static string ArgPath(string path)
    {
        if (path.Length == 0) return path;
        var trailing = 0;
        for (var i = path.Length - 1; i >= 0 && path[i] == '\\'; i--) trailing++;
        return trailing % 2 == 1 ? path + "\\" : path;
    }

    /// <summary>The folder or file the tool writes its report to, with the tokens expanded.</summary>
    public static string ReportLocation(ScannerItem item) =>
        item.LogPath.Replace("{reports}", Path.Combine(FolderOf(item), "reports"))
                    .Replace("{windir}", Environment.GetFolderPath(Environment.SpecialFolder.Windows))
                    .Replace("{systemdrive}", SystemDrive);

    /// <summary>True when a helper executable (a2cmd.exe, freshclam.exe…) is present inside the scanner folder.</summary>
    public static bool HelperExists(ScannerItem item, string fileName)
    {
        try
        {
            var folder = FolderOf(item);
            return Directory.Exists(folder) && Directory.EnumerateFiles(folder, fileName, SearchOption.AllDirectories).Any();
        }
        catch
        {
            return false;
        }
    }

    // Sentinels returned instead of a process exit code when the process never ran to completion. They sit at the
    // bottom of the int range so they can never collide with a real exit code, and they always mean "failed" —
    // a scanner whose vendor documents no exit codes uses IsSuccessExit = _ => true, which must not swallow these.
    public const int ExitCancelled = int.MinValue;
    public const int ExitElevationRequired = int.MinValue + 1;
    public const int ExitLaunchFailed = int.MinValue + 2;

    public static bool IsSentinelExit(int code) => code <= int.MinValue + 8;

    /// <summary>The one place that decides whether a finished run counts as successful.</summary>
    public static bool RunSucceeded(ScannerItem item, ScanMode mode, int exit) =>
        !IsSentinelExit(exit) && ((mode.IsSuccessExit ?? item.IsSuccessExit)?.Invoke(exit) ?? exit == 0);

    public static string SentinelText(ScannerItem item, ScanMode mode, int exit, TimeSpan elapsed, string output) => exit switch
    {
        ExitCancelled => (mode.IsUpdate ? "Update" : "Scan") + " cancelled after " + Fmt.Duration(elapsed) + ".",
        ExitElevationRequired => item.Name + " needs administrator rights to run. Use Restart as administrator in the top bar, then try again.",
        _ => item.Name + " could not be started. " + Tail(output, 3)
    };

    /// <summary>A fully expanded scanner invocation. Built without running anything, so the self-test can inspect it.</summary>
    public sealed record ScanCommand(string Exe, string Arguments, string WorkingDirectory, string LogFile)
    {
        public string CommandLine => "\"" + Exe + "\" " + Arguments;
    }

    /// <summary>
    /// Expands a mode's argument template into a real command line. Works whether or not the scanner has been
    /// downloaded (an undownloaded scanner resolves to its expected path), so this doubles as the dry-run used by --selftest.
    /// Returns null and a reason when the mode cannot be built.
    /// </summary>
    public static ScanCommand? BuildCommand(ScannerItem item, ScanMode mode, string? chosenPath, DateTime stamp, out string problem)
    {
        problem = "";
        if (mode.UnavailableReason is { } blocked)
        {
            problem = blocked;
            return null;
        }
        if (mode.Arguments.Length == 0)
        {
            problem = "No command line is defined for this mode.";
            return null;
        }

        var folder = FolderOf(item);
        var reports = Path.Combine(folder, "reports");
        var db = Path.Combine(folder, "db");
        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var log = Path.Combine(reports, $"{item.Key}-{stamp:yyyyMMdd-HHmmss}.{mode.LogExtension}");

        var exe = item.ExecutablePath.Length > 0 ? item.ExecutablePath : Path.Combine(folder, item.FileName);
        var args = mode.Arguments;

        // "@helper.exe rest of the switches" runs a helper shipped inside the scanner folder (a2cmd, freshclam…).
        if (args.StartsWith('@'))
        {
            var space = args.IndexOf(' ');
            var helperName = space > 0 ? args.Substring(1, space - 1) : args.Substring(1);
            args = space > 0 ? args.Substring(space + 1) : "";
            string? helper = null;
            try
            {
                if (Directory.Exists(folder))
                    helper = Directory.EnumerateFiles(folder, helperName, SearchOption.AllDirectories).FirstOrDefault();
            }
            catch
            {
            }
            if (helper is null && item.IsAvailable)
            {
                problem = $"{helperName} was not found under {folder}. " +
                          (item.Key == "eek" ? "Run 'Extract the kit' once and extract it into that folder." : "Re-download the scanner.");
                return null;
            }
            exe = helper ?? Path.Combine(folder, helperName);
        }

        if (mode.NeedsFolder && string.IsNullOrWhiteSpace(chosenPath))
        {
            problem = "Choose a folder to scan first.";
            return null;
        }

        args = args.Replace("{reports}", ArgPath(reports))
                   .Replace("{log}", ArgPath(log))
                   .Replace("{db}", ArgPath(db))
                   .Replace("{home}", ArgPath(folder))
                   .Replace("{windir}", ArgPath(windir))
                   .Replace("{systemdrive}", SystemDrive)
                   .Replace("{path}", ArgPath(chosenPath ?? ""));

        var workDir = Path.GetDirectoryName(exe);
        if (string.IsNullOrEmpty(workDir)) workDir = folder;
        return new ScanCommand(exe, args, workDir, log);
    }

    // ------------------------------------------------------------------ download
    public static async Task<ActionResult> DownloadAsync(ScannerItem item, IProgress<string> progress, CancellationToken ct)
    {
        try
        {
            if (item.RetiredReason is { } retired) return ActionResult.Failure(retired);
            Directory.CreateDirectory(item.LocalFolder);
            var url = item.DownloadUrl;
            var targetName = item.FileName;
            if (item.Kind == ScannerKind.Download && url.Length == 0)
                return ActionResult.Failure($"{item.Vendor} does not offer a direct download link. Use 'Get from vendor page' and save {item.FileName} into {item.LocalFolder}.");

            if (item.Kind == ScannerKind.GitHubZip)
            {
                progress.Report("Looking up the latest release on GitHub…");
                using var api = await Http.GetAsync($"https://api.github.com/repos/{item.GitHubRepo}/releases/latest", ct);
                api.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await api.Content.ReadAsStringAsync(ct));
                var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
                var asset = doc.RootElement.GetProperty("assets").EnumerateArray()
                    .FirstOrDefault(a => (a.GetProperty("name").GetString() ?? "").EndsWith(item.GitHubAssetSuffix, StringComparison.OrdinalIgnoreCase));
                if (asset.ValueKind != JsonValueKind.Object) return ActionResult.Failure("No Windows x64 asset was found in the latest release.");
                url = asset.GetProperty("browser_download_url").GetString() ?? "";
                targetName = asset.GetProperty("name").GetString() ?? "download.zip";
                progress.Report($"Found {tag}. Downloading {targetName}…");
            }

            var tempPath = Path.Combine(item.LocalFolder, targetName + ".partial");
            var finalPath = Path.Combine(item.LocalFolder, targetName);

            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!response.IsSuccessStatusCode)
                    return ActionResult.Failure($"The vendor server answered {(int)response.StatusCode} {response.ReasonPhrase}. The download location may have moved; use the vendor page link.");
                var total = response.Content.Headers.ContentLength;
                var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
                if (mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                    return ActionResult.Failure("The vendor returned a web page instead of the file (the direct link has probably changed). Use the vendor page link to download manually into " + item.LocalFolder + ".");

                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var target = File.Create(tempPath);
                var buffer = new byte[1 << 16];
                long read = 0;
                var sw = Stopwatch.StartNew();
                var lastReport = 0L;
                int n;
                while ((n = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, n), ct);
                    read += n;
                    if (sw.ElapsedMilliseconds - lastReport > 400)
                    {
                        lastReport = sw.ElapsedMilliseconds;
                        var speed = read / Math.Max(1, sw.Elapsed.TotalSeconds);
                        progress.Report(total is > 0
                            ? $"Downloading… {Fmt.Bytes((ulong)read)} of {Fmt.Bytes((ulong)total.Value)} ({100 * read / total.Value}%) · {Fmt.Bytes((ulong)speed)}/s"
                            : $"Downloading… {Fmt.Bytes((ulong)read)} · {Fmt.Bytes((ulong)speed)}/s");
                    }
                }
            }

            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(tempPath, finalPath);

            if (item.Kind == ScannerKind.GitHubZip)
            {
                progress.Report("Extracting…");
                // Remove previous extraction (keep the database folder).
                foreach (var dir in Directory.GetDirectories(item.LocalFolder).Where(d => !d.EndsWith("db", StringComparison.OrdinalIgnoreCase) && !d.EndsWith("reports", StringComparison.OrdinalIgnoreCase)))
                {
                    try { Directory.Delete(dir, true); } catch { }
                }
                ZipFile.ExtractToDirectory(finalPath, item.LocalFolder, true);
                File.Delete(finalPath);
                PrepareClamAv(item);
            }

            RefreshLocalState(item);
            var size = item.SizeBytes > 0 ? " (" + Fmt.Bytes((ulong)item.SizeBytes) + ")" : "";
            return item.IsAvailable
                ? ActionResult.Success($"{item.Name} downloaded{size}" + (item.Version.Length > 0 ? ", version " + item.Version : "") + ".")
                : ActionResult.Failure("The download completed but " + item.FileName + " was not found in " + item.LocalFolder + ".");
        }
        catch (OperationCanceledException)
        {
            return ActionResult.Failure("Download cancelled.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>
    /// Unpacks a scanner that ships as a self-extracting archive. When the vendor documents silent extraction
    /// switches they are used; otherwise the archive is opened so the user can point it at the scanner folder.
    /// </summary>
    public static async Task<ActionResult> ExtractAsync(ScannerItem item, IProgress<string> progress, CancellationToken ct)
    {
        if (!item.NeedsExtraction) return ActionResult.Failure(item.Name + " does not need extracting.");
        if (!item.IsAvailable) return ActionResult.Failure("Download " + item.Name + " first.");
        var folder = FolderOf(item);
        if (HelperExists(item, item.ExtractedMarker))
            return ActionResult.Success(item.Name + " is already extracted; the command-line scans are available.");

        if (item.ExtractArguments.Length > 0)
        {
            progress.Report("Extracting " + item.Name + " into " + folder + "…");
            var args = item.ExtractArguments.Replace("{home}", folder);
            var (exit, output, elapsed) = await RunWithHeartbeatAsync(item.ExecutablePath, args, folder, "Extract " + item.Name, progress, ct);
            if (exit == ExitCancelled) return ActionResult.Failure("Extraction cancelled.");
            if (IsSentinelExit(exit)) return ActionResult.Failure("The archive could not be started. " + Tail(output, 3));
            RefreshLocalState(item);
            if (HelperExists(item, item.ExtractedMarker))
                return ActionResult.Success($"{item.Name} extracted into {folder} in {Fmt.Duration(elapsed)}. The command-line scans are now available.");
            return ActionResult.Failure($"The archive exited with code {exit} but {item.ExtractedMarker} was not found in {folder}. {Tail(output, 3)}".Trim());
        }

        try
        {
            Process.Start(new ProcessStartInfo(item.ExecutablePath) { UseShellExecute = true, WorkingDirectory = folder });
            ManagementService.OpenFolder(folder);
            return ActionResult.Success($"{item.Name} was opened. Extract it into {folder}, then use Re-check — the command-line scans appear once {item.ExtractedMarker} is there.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    private static void PrepareClamAv(ScannerItem item)
    {
        var db = Path.Combine(item.LocalFolder, "db");
        Directory.CreateDirectory(db);
        File.WriteAllText(Path.Combine(item.LocalFolder, "freshclam.conf"),
            "# Generated by Device Advisor\nDatabaseMirror database.clamav.net\nDatabaseDirectory " + db + "\nLogTime yes\n", Encoding.ASCII);
    }

    public static ActionResult DeleteDownload(ScannerItem item)
    {
        try
        {
            if (item.Kind == ScannerKind.BuiltIn) return ActionResult.Failure("Built-in tools cannot be removed.");
            if (Directory.Exists(item.LocalFolder)) Directory.Delete(item.LocalFolder, true);
            var extra = RemoveScannerCache(item);
            RefreshLocalState(item);
            return ActionResult.Success(item.Name + " and its reports were removed from this computer." + extra);
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>
    /// Portable runs still leave a scan cache outside the scanner folder: HitmanPro writes %ProgramData%\HitmanPro\
    /// Remnants.bin even with /noinstall. Removed with the download, but only when HitmanPro is not actually installed.
    /// </summary>
    private static string RemoveScannerCache(ScannerItem item)
    {
        if (item.Key != "hitmanpro") return "";
        try
        {
            var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "HitmanPro");
            if (Directory.Exists(installed)) return "";
            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HitmanPro");
            if (!Directory.Exists(cache)) return "";
            if (Directory.EnumerateFileSystemEntries(cache).Any(e => !Path.GetFileName(e).Equals("Remnants.bin", StringComparison.OrdinalIgnoreCase)))
                return " Its scan cache in " + cache + " was left alone because it holds more than the remnants database.";
            Directory.Delete(cache, true);
            return " Its scan cache in " + cache + " was removed as well.";
        }
        catch
        {
            return "";
        }
    }

    // ------------------------------------------------------------------ run
    public static ActionResult Launch(ScannerItem item)
    {
        if (!item.IsAvailable) return ActionResult.Failure("Download the scanner first.");
        try
        {
            Process.Start(new ProcessStartInfo(item.ExecutablePath, item.InteractiveArguments) { UseShellExecute = true, WorkingDirectory = item.LocalFolder.Length > 0 && Directory.Exists(item.LocalFolder) ? item.LocalFolder : null });
            return ActionResult.Success(item.Name + " was opened in its own window.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    public static async Task<ActionResult> RunScanAsync(ScannerItem item, ScanMode mode, string? chosenPath, IProgress<string> progress, CancellationToken ct)
    {
        try
        {
            if (item.RetiredReason is { } retired) return ActionResult.Failure(retired);
            if (mode.UnavailableReason is { } blocked) return ActionResult.Failure(blocked);
            if (!item.IsAvailable) return ActionResult.Failure("Download the scanner first.");

            // Definitions baked into the download expire (Microsoft Safety Scanner): fetch a fresh copy first.
            if (item.DefinitionsStale && item.DownloadUrl.Length > 0)
            {
                progress.Report($"{item.Name} definitions are more than {item.DefinitionsMaxAgeDays} days old; downloading a fresh copy…");
                var refresh = await DownloadAsync(item, progress, ct);
                if (!refresh.Ok) return ActionResult.Failure("The expired copy could not be refreshed: " + refresh.Message);
            }

            var started = DateTime.Now;
            Directory.CreateDirectory(ReportsFolder(item));
            var cmd = BuildCommand(item, mode, chosenPath, started, out var problem);
            if (cmd is null) return ActionResult.Failure(problem);

            if (item.Key == "clamav")
            {
                var db = Path.Combine(FolderOf(item), "db");
                Directory.CreateDirectory(db); // freshclam --datadir must point at an existing folder
                if (!mode.IsUpdate && !Directory.EnumerateFiles(db, "*.c?d").Any())
                    return ActionResult.Failure("No ClamAV databases yet. Run 'Update definitions (freshclam)' first.");
            }

            // Cumulative logs (%windir%\debug\msert.log) are appended to, so remember where this run's output starts.
            var verdictFile = ReportLocation(item);
            long verdictOffset = 0;
            if (item.ThreatMarker.Length > 0 && File.Exists(verdictFile))
            {
                try { verdictOffset = new FileInfo(verdictFile).Length; } catch { }
            }

            var label = $"{item.Name} · {mode.Label}";
            progress.Report(label + " · " + cmd.Exe + " " + cmd.Arguments);
            var (exit, output, elapsed) = await RunWithHeartbeatAsync(cmd.Exe, cmd.Arguments, cmd.WorkingDirectory, label, progress, ct, cmd.LogFile);
            if (IsSentinelExit(exit)) return ActionResult.Failure(SentinelText(item, mode, exit, elapsed, output));

            var exitText = mode.ExitCodeText ?? item.ExitCodeText;
            var meaning = exitText?.Invoke(exit) ?? (exit == 0 ? "Finished." : "Finished with exit code " + exit + ".");
            var cutoff = started.AddSeconds(-5);
            var latest = LatestLog(item, cutoff)
                         ?? (File.Exists(cmd.LogFile) && File.GetLastWriteTime(cmd.LogFile) >= cutoff ? cmd.LogFile : null);
            var tail = Tail(output, 6);
            var ok = RunSucceeded(item, mode, exit);
            var fromLog = latest is not null
                ? ReadLogVerdict(item, latest, string.Equals(latest, verdictFile, StringComparison.OrdinalIgnoreCase) ? verdictOffset : 0)
                : "";
            var msg = $"{meaning}{fromLog} Ran for {Fmt.Duration(elapsed)}."
                      + (latest is not null ? $" Report: {latest}" : " No report was written.")
                      + (tail.Length > 0 ? "\n" + tail : "");
            return new ActionResult(ok, msg);
        }
        catch (OperationCanceledException)
        {
            return ActionResult.Failure("Cancelled.");
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    /// <summary>
    /// Some vendors document no exit codes (Microsoft's own Safety Scanner script reads the log instead), so where a
    /// detection marker is known the log is checked for it and the answer is folded into the result message.
    /// </summary>
    internal static string ReadLogVerdict(ScannerItem item, string logPath, long fromOffset)
    {
        if (item.ThreatMarker.Length == 0) return "";
        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            // Work out the encoding from the head of the file, then read only what this run appended.
            var head = new byte[2];
            var headRead = fs.Read(head, 0, 2);
            var utf16 = headRead == 2 && head[0] == 0xFF && head[1] == 0xFE;
            var encoding = utf16 ? Encoding.Unicode : new UTF8Encoding(false);

            var start = Math.Clamp(fromOffset, 0, fs.Length);
            if (utf16 && start % 2 == 1) start--;                    // never split a UTF-16 code unit
            if (start == 0 && utf16) start = 2;                      // skip the byte-order mark
            const long cap = 8L * 1024 * 1024;
            if (fs.Length - start > cap)
            {
                start = fs.Length - cap;
                if (utf16 && start % 2 == 1) start++;
            }
            fs.Seek(start, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, encoding, false);
            var text = sr.ReadToEnd();

            var hits = 0;
            var at = 0;
            while ((at = text.IndexOf(item.ThreatMarker, at, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                hits++;
                at += item.ThreatMarker.Length;
            }
            return hits == 0 ? " The log records no detections for this run." : $" The log records {hits} detection(s) in this run.";
        }
        catch
        {
            return "";
        }
    }

    private static string Tail(string output, int lines)
    {
        var all = output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();
        return string.Join("\n", all.Skip(Math.Max(0, all.Count - lines)));
    }

    /// <summary>
    /// Runs a process, reports elapsed time every few seconds and kills it if the token is cancelled.
    /// <paramref name="standardInput"/> is written to the child's stdin and the pipe is then closed, which is how the
    /// tools that ask a yes/no question at the console (winfr) are driven without a person in front of them.
    /// </summary>
    internal static async Task<(int exit, string output, TimeSpan elapsed)> RunWithHeartbeatAsync(string file, string args, string? workDir, string label, IProgress<string> progress, CancellationToken ct, string? watchLog = null, string? standardInput = null)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            WorkingDirectory = workDir ?? ""
        };
        var sb = new StringBuilder();
        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (sb) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (sb) sb.AppendLine(e.Data); };
        var sw = Stopwatch.StartNew();
        try
        {
            p.Start();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 740)
        {
            return (ExitElevationRequired, "Administrator rights are required to run this scanner. Use Restart as administrator.", sw.Elapsed);
        }
        catch (Exception ex)
        {
            return (ExitLaunchFailed, ex.Message, sw.Elapsed);
        }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (standardInput is not null)
        {
            try
            {
                p.StandardInput.Write(standardInput);
                p.StandardInput.Flush();
                p.StandardInput.Close();
            }
            catch
            {
            }
        }

        progress.Report(label + " · starting…");
        while (!p.HasExited)
        {
            if (ct.IsCancellationRequested)
            {
                try { p.Kill(true); } catch { }
                return (ExitCancelled, sb.ToString(), sw.Elapsed);
            }
            await Task.Delay(1000, CancellationToken.None);
            if ((int)sw.Elapsed.TotalSeconds % 5 == 0)
            {
                string last;
                lock (sb)
                {
                    var text = sb.ToString();
                    last = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
                }
                // Silent vendor scanners print nothing: fall back to the size of the report they are writing.
                if (last.Length == 0 && watchLog is not null)
                {
                    try
                    {
                        if (File.Exists(watchLog)) last = "report " + Fmt.Bytes((ulong)new FileInfo(watchLog).Length);
                    }
                    catch
                    {
                    }
                }
                progress.Report($"{label} · {Fmt.Duration(sw.Elapsed)} elapsed" + (last.Length > 0 ? " · " + Fmt.Truncate(last, 90) : ""));
            }
        }
        await p.WaitForExitAsync(CancellationToken.None);
        return (p.ExitCode, sb.ToString(), sw.Elapsed);
    }

    // ------------------------------------------------------------------ Microsoft Defender
    public static async Task<ActionResult> DefenderScanAsync(int scanType, string? path, IProgress<string> progress, CancellationToken ct)
    {
        var exe = DefenderCmd;
        if (!File.Exists(exe)) return ActionResult.Failure("MpCmdRun.exe was not found; Microsoft Defender may be disabled or replaced by another product.");
        var label = scanType switch { 1 => "Defender quick scan", 2 => "Defender full scan", _ => "Defender custom scan" };
        // ArgPath: a folder chosen from the picker can be a drive root ("C:\"), whose trailing backslash would
        // otherwise escape the closing quote and hand Defender the argument C:" instead.
        var args = scanType == 3 ? $"-Scan -ScanType 3 -File \"{ArgPath(path ?? "")}\"" : $"-Scan -ScanType {scanType}";
        var started = DateTime.Now;
        var (exit, output, elapsed) = await RunWithHeartbeatAsync(exe, args, null, label, progress, ct);
        if (exit == ExitCancelled) return ActionResult.Failure("Scan cancelled after " + Fmt.Duration(elapsed) + ".");
        if (exit == ExitElevationRequired) return ActionResult.Failure("Microsoft Defender refused the scan without administrator rights. Use Restart as administrator in the top bar.");
        if (IsSentinelExit(exit)) return ActionResult.Failure("MpCmdRun.exe could not be started. " + Tail(output, 3));

        var found = ThreatHistory().Where(t => t.Detected >= started.AddMinutes(-1)).ToList();
        var summary = exit switch
        {
            0 => "No threats were found.",
            2 => "Threats were found" + (found.Count > 0 ? ": " + string.Join(", ", found.Select(f => f.Name).Distinct().Take(5)) : "") + ". See Threat history and Windows Security.",
            _ => "Defender returned exit code " + exit + ". " + Tail(output, 3)
        };
        return new ActionResult(exit is 0 or 2, $"{summary} Scan took {Fmt.Duration(elapsed)}.");
    }

    public static async Task<ActionResult> DefenderUpdateAsync(IProgress<string> progress, CancellationToken ct)
    {
        var exe = DefenderCmd;
        if (!File.Exists(exe)) return ActionResult.Failure("MpCmdRun.exe was not found.");
        var (exit, output, elapsed) = await RunWithHeartbeatAsync(exe, "-SignatureUpdate", null, "Defender definition update", progress, ct);
        if (exit == ExitCancelled) return ActionResult.Failure("Update cancelled.");
        if (exit == ExitElevationRequired) return ActionResult.Failure("Updating the definitions needs administrator rights. Use Restart as administrator in the top bar.");
        if (IsSentinelExit(exit)) return ActionResult.Failure("MpCmdRun.exe could not be started. " + Tail(output, 3));
        var status = Wmi.First("SELECT AntivirusSignatureVersion, AntivirusSignatureLastUpdated FROM MSFT_MpComputerStatus", @"root\Microsoft\Windows\Defender");
        var version = Wmi.Str(status, "AntivirusSignatureVersion");
        return exit == 0
            ? ActionResult.Success("Definitions are up to date" + (version.Length > 0 ? " (version " + version + ")" : "") + ". Took " + Fmt.Duration(elapsed) + ".")
            : ActionResult.Failure("Definition update failed with exit code " + exit + ". " + Tail(output, 3));
    }

    public static Task<ActionResult> DefenderOfflineScanAsync() =>
        ManagementService.RunPowerShellAsync("Start-MpWDOScan; 'Offline scan scheduled; Windows will restart.'", 120);

    public static Task<ActionResult> DefenderRemoveThreatsAsync() =>
        ManagementService.RunPowerShellAsync("Remove-MpThreat; 'Active threats were remediated.'", 600);

    public static List<ThreatItem> ThreatHistory()
    {
        var list = new List<ThreatItem>();
        var threats = Wmi.Query("SELECT ThreatID, ThreatName, SeverityID, CategoryID FROM MSFT_MpThreat", @"root\Microsoft\Windows\Defender")
            .ToDictionary(t => Wmi.Str(t, "ThreatID"), t => t);
        foreach (var d in Wmi.Query("SELECT * FROM MSFT_MpThreatDetection", @"root\Microsoft\Windows\Defender"))
        {
            var id = Wmi.Str(d, "ThreatID");
            threats.TryGetValue(id, out var t);
            var item = new ThreatItem
            {
                ThreatId = id,
                Name = Wmi.Str(t, "ThreatName").Length > 0 ? Wmi.Str(t, "ThreatName") : "Threat " + id,
                Severity = Wmi.Int(t, "SeverityID") switch { 1 => "Low", 2 => "Moderate", 4 => "High", 5 => "Severe", _ => "Unknown" },
                Category = Category(Wmi.Int(t, "CategoryID")),
                Detected = Wmi.Date(d, "InitialDetectionTime"),
                Resources = Wmi.Str(d, "Resources").Replace("file:_", "").Replace("containerfile:_", ""),
                Process = Wmi.Str(d, "ProcessName"),
                ActionSuccess = Wmi.Bool(d, "ActionSuccess") ?? false,
                User = Wmi.Str(d, "DomainUser"),
                Status = Wmi.Int(d, "ThreatStatusID") switch
                {
                    1 => "Detected", 2 => "Cleaned", 3 => "Quarantined", 4 => "Removed", 5 => "Allowed", 6 => "Blocked",
                    102 => "Quarantine failed", 103 => "Remove failed", 104 => "Clean failed", 105 => "Allow failed", 107 => "Abandoned", 108 => "Block failed",
                    _ => "Unknown"
                }
            };
            list.Add(item);
        }
        return list.OrderByDescending(x => x.Detected).ToList();
    }

    private static string Category(int id) => id switch
    {
        0 => "Invalid", 1 => "Adware", 2 => "Spyware", 3 => "Password stealer", 4 => "Trojan downloader", 5 => "Worm", 6 => "Backdoor", 7 => "Remote access trojan",
        8 => "Trojan", 9 => "Email flooder", 10 => "Keylogger", 11 => "Dialer", 12 => "Monitoring software", 13 => "Browser modifier", 14 => "Cookie", 15 => "Browser plug-in",
        16 => "AOL exploit", 17 => "Nuker", 18 => "Security disabler", 19 => "Joke program", 20 => "Hostile ActiveX", 21 => "Software bundler", 22 => "Stealth notifier",
        23 => "Settings modifier", 24 => "Toolbar", 25 => "Remote control", 26 => "Trojan FTP", 27 => "Potential unwanted software", 28 => "ICQ exploit", 29 => "Trojan telnet",
        30 => "Exploit", 31 => "File sharing program", 32 => "Malware creation tool", 33 => "Remote control software", 34 => "Tool", 36 => "Trojan denial of service",
        37 => "Trojan dropper", 38 => "Trojan mass mailer", 39 => "Trojan monitoring software", 40 => "Trojan proxy server", 42 => "Virus", 43 => "Known", 44 => "Unknown",
        45 => "SPP", 46 => "Behavior", 47 => "Vulnerability", 48 => "Policy", 49 => "Enterprise unwanted software", 50 => "Ransomware", 51 => "ASR rule", _ => "Category " + id
    };
}
