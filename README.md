# Device Advisor

A Belarc Advisor style audit tool for Windows, built as a single self-contained `.exe`.
It inventories the local machine (hardware, operating system, software, updates, users,
security posture) into an Intune-inspired WPF interface and exports a polished PDF report, a self-contained HTML
page or JSON for scripts.

- **Stack:** C# / .NET 8, WPF, [QuestPDF](https://www.questpdf.com/) (Community MIT License), `System.Management` (WMI)
- **Output:** one `DeviceAdvisor.exe` (self-contained, no .NET install required, x64)
- **Requires:** Windows 10 / 11. Runs as a standard user; run as administrator for BitLocker, TPM and full licensing detail.
- **License:** MIT (see [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)).

## Download

Get the latest release from the [Releases page](https://github.com/rndadhdman/device-advisor/releases/latest):

- `DeviceAdvisor-<version>-setup-win-x64.exe`: the usual choice; a setup program that installs to Program Files with a Start menu shortcut.
- `DeviceAdvisor-<version>-win-x64.msi`: the same install as a Windows Installer package, for deployment tools and `msiexec`.
- `DeviceAdvisor-<version>-portable-win-x64.zip`: unzip and run, from anywhere, including a USB stick.
- `SHA256SUMS.txt`: checksums for all three.

The files are not code-signed yet, so Windows SmartScreen shows "Unknown publisher" the first time you run them. See
[Release packages](#release-packages) for the differences between them and where each keeps its data.

## Repository layout

| Folder | What is in it |
| --- | --- |
| `DeviceAdvisor/` | The application (`DeviceAdvisor.csproj`). |
| `Installer/` | The MSI and setup-exe definitions (WiX Toolset v5), the portable marker file and `build-release.ps1`, which builds all three packages. |
| `Docs/theme.md` | The colour and type system the WPF styles follow. |

## Build

Needs the .NET 8 SDK (or later) on Windows.

```bash
cd DeviceAdvisor
dotnet publish -c Release -o ../publish
```

The csproj already sets `PublishSingleFile`, `SelfContained`, `IncludeNativeLibrariesForSelfExtract`
and compression, so the command above produces `publish\DeviceAdvisor.exe` with nothing beside it.
For a quick debug build use `dotnet build` and run `bin\Debug\net8.0-windows\win-x64\DeviceAdvisor.exe`;
`DeviceAdvisor.exe --selftest report.md` runs the self-test (see [Notes](#notes)).

## Release packages

The version lives in one place, `<Version>` in `DeviceAdvisor.csproj` (now `1.1.0`). The title bar shows it in short
form ("Device Advisor 1.0", plus "· Portable" or "· Installed"), with the full version, the exe and the data folder in
its tooltip; **Diagnostics** shows the same under **This copy**. To build a release:

```bash
powershell -ExecutionPolicy Bypass -File "Installer/build-release.ps1" -Output out
```

It publishes the Release exe into a temporary folder, checks that the exe's file version is the project version, and
writes four files to the output folder (by default `Release\<version>\` beside the repository folder):

| File | What it is |
| --- | --- |
| `DeviceAdvisor-<version>-win-x64.msi` | Per-machine installer (x64, Windows 10 or later). Welcome, install folder (default `C:\Program Files\Device Advisor`) with an "Add a shortcut to the desktop" box, Ready, Finish with "Launch Device Advisor". Installs the one exe and an all-users Start menu shortcut; Settings > Apps shows the icon and offers Uninstall and Repair. A newer MSI upgrades in place (the UpgradeCode in `DeviceAdvisor.wxs` must never change); an older one refuses to downgrade. |
| `DeviceAdvisor-<version>-setup-win-x64.exe` | The MSI inside a setup program (a WiX Burn bundle, `Bundle.wxs`, with the window in `BundleTheme.xml`). One page with an "Add a shortcut to the desktop" box and Options for the install folder, then progress and Finish with Launch. It installs the MSI and lists itself as "Device Advisor" in Settings > Apps in place of the MSI's entry, with Repair and Uninstall. A newer setup exe replaces an older one, and upgrades an install made from the MSI (its own UpgradeCode in `Bundle.wxs` must never change either). |
| `DeviceAdvisor-<version>-portable-win-x64.zip` | A `Device Advisor <version> Portable` folder with the exe and `portable.txt`. Unzip it anywhere (a USB stick, a share) and run it: nothing is installed. |
| `SHA256SUMS.txt` | SHA-256 of the other three, in `sha256sum` format. |

**Where the data lives.** One rule, in `AppPaths`:

| Copy | Settings, backups and Restore Center, scan history, index, downloads | Diagnostic log |
| --- | --- | --- |
| Installed (an exe under Program Files) | `%LocalAppData%\DeviceAdvisor` (per user; uninstall leaves it) | `%LocalAppData%\DeviceAdvisor\logs`, never Program Files, so an uninstall leaves nothing behind there |
| Portable (`portable.txt` beside the exe) | `Data\` beside the exe | `logs\` beside the exe |
| Any other exe (a plain `dotnet publish`, a debug build) | `%LocalAppData%\DeviceAdvisor` | `logs\` beside the exe |

A portable copy whose folder cannot be written (a read-only stick or share) falls back to `%LocalAppData%` and says
why in Diagnostics. Shadow-copy mount points always stay in `%LocalAppData%\DeviceAdvisor\Recovery`, because they are
directory symbolic links, which a FAT32 or exFAT stick cannot hold. Restore points, the Recycle Bin and exports saved
to Documents are on the PC by nature.

**Unattended install.**

```bash
DeviceAdvisor-1.1.0-setup-win-x64.exe /quiet DesktopShortcut=1
msiexec /i DeviceAdvisor-1.1.0-win-x64.msi /qn INSTALLDESKTOPSHORTCUT=1 /l*v install.log
```

`InstallFolder="D:\Tools\Device Advisor"` (setup exe) or `INSTALLFOLDER="D:\Tools\Device Advisor"` (MSI) picks another folder; the setup exe writes its log to `%TEMP%\Device_Advisor_*.log`, or where `/log <file>` says. Remove it with `DeviceAdvisor-1.1.0-setup-win-x64.exe /uninstall /quiet`, `msiexec /x DeviceAdvisor-1.1.0-win-x64.msi /qn`
or from Settings > Apps.

**Tooling.** WiX Toolset 5.0.2 runs from the NuGet cache (`%USERPROFILE%\.nuget\packages\wix\5.0.2`, on any installed
.NET runtime through `DOTNET_ROLL_FORWARD=Major`); without it, `dotnet tool install wix --version 5.0.2 --tool-path
<folder>` and `-Wix <folder>\wix.exe`. The script takes WiX's UI, Util and BootstrapperApplications extensions from `Installer\extensions` when
the DLLs are there (a local copy, so a release builds offline; they are not in the repository), and otherwise
runs `wix extension add -g` once to fetch them from NuGet. The script draws the installer's side
and banner pictures from `Assets\app.ico`, and runs Windows Installer's ICE validation with warnings as errors.

**Not signed.** None of the app exe, the MSI and the setup exe carries a code signature, so Windows SmartScreen shows "Unknown publisher"
the first time, and an antivirus may be warier of it. Signing needs a code-signing certificate; `signtool sign` on the
exe before the MSI is built, then on the MSI; the setup exe also needs its embedded engine signed (`wix burn detach`, sign, `wix burn reattach`, sign).

## Use

Double-click `DeviceAdvisor.exe`. Windows will ask to elevate (the manifest requests
`highestAvailable`); accepting gives the most complete report, declining still works.

| Action | How |
| --- | --- |
| Re-scan | `Refresh` in the command bar, or `F5` |
| See what changed | **Changes since last scan**, under Overview; **Scan history** on its summary card compares with an older scan, turns history off or deletes it. See [Scan history and drift](#scan-history-and-drift) |
| Export a report | `Export`, or `Ctrl+E`; choose PDF, HTML or JSON and the sections, then a file name. See [Headless export](#headless-export) |
| Filter tables | Search box top right on any page with tables, or `Ctrl+F` |
| Sort and filter a column | Click a column header to sort (sizes, counts and dates compare by value), or open the chevron on any header (`Alt+Down` from the keyboard) for the Excel-style menu: sort A to Z / Z to A, clear sort, and a filter by value with a search box and (Select all). Grouped lists keep each group header above its rows. Ticked rows a filter hides are named in every confirmation |
| Collapse navigation | Hamburger button in the top bar |
| Dark mode | Moon button in the top bar (a sun while dark switches back). The whole window, title bar included, recolours in place and the choice is remembered in `apps.json`. `--theme light` or `--theme dark` on the command line overrides it for one run |
| Open an app | The **Apps** group in the navigation: Disk Cleaner, Quick Search, Duplicate Finder, Force Delete, Driver Finder, Installer, Uninstaller, Registry Health |
| Copy a value | Values in cards are selectable text; tables support `Ctrl+C` |
| Open the management blade | Double-click any table row (or card row); `Enter` on a selected row; `Esc` closes |
| Get administrator rights | `Restart as administrator` pill in the top bar when running as a standard user |
| Logging | Everything is logged to `logs\DeviceAdvisor-YYYY-MM-DD.log` beside the exe. **Open log** in the Activity panel shows it in Explorer; **Diagnostics** next to it has the session details and the verbose switch. See [Diagnostics log](#diagnostics-log) |

## Management blade

Double-clicking an item slides in a blade on the right with its full details and the actions
that apply to it. Longer blades — disks, volumes, software, users, services, scanners, recovery
tools, extensions and the rest — are organised into collapsible topic groups (Details, Health,
Data recovery, System tools…), each holding both its detail rows and its buttons, with a one-line
summary in the header so a collapsed group still says what is inside; the topic chips under the
title jump to a group, a group that carries a warning opens by itself, and the blade remembers
which groups you opened for the rest of the session. Destructive actions ask for confirmation,
results are shown in the blade, and the section is re-collected afterwards so the table and the
blade reflect the new state.

| Item | Actions |
| --- | --- |
| Windows Update | `Check for updates` searches Windows Update live; `Install all` or open one update and `Install this update`. Update blades show the description, KB, size, severity, restart behaviour and links to the support article and the Update Catalog. History entries and hotfixes can be uninstalled (`wusa`). |
| Software | Repair (MSI `/f`, publisher modify command, or Store `Reset-AppxPackage`), Uninstall, Quiet uninstall, open install folder, publisher website, remove left-overs (queues the install folder into **Force Delete**). A **Usage** group shows when it was last used, which program ran, the shortcut it was started from, which record says so, and every program of it seen running, with an "Open program location" action. See [Software usage](#software-usage) |
| Software licenses | Every field the source gives (edition, channel, KMS server, grace days, devices allowed, how long a Microsoft 365 license is cached), where it was found, copy the product key or serial, copy all details, open the license file's location |
| Users | Enable / disable, unlock, set password (with "must change at next sign-in"), add to / remove from Administrators, password never expires, delete account |
| Startup | Enable / disable (same mechanism as Task Manager), open file location, remove from startup |
| Services | Start, stop, restart, pause / resume, change startup type (Automatic, Automatic delayed, Manual, Disabled) |
| Printers | Set as default, print test page, open queue, printer properties |
| Peripherals | Enable / disable a device (`pnputil`), Device Manager |
| Volumes | Open in Explorer, Disk Cleanup, BitLocker settings, Disk Management, plus the full recovery set: restore this drive's Recycle Bin, browse or restore from a previous version, create a shadow copy or a restore point, enable System Protection, run Windows File Recovery in any of its four modes, carve the volume with PhotoRec, and `chkdsk /scan` |
| Disks | Disk Management, Device Manager, the SMART health verdict with its attribute list, "Create an image of this disk first" (Disk2vhd), a Windows system image (`wbadmin`), a whole-disk PhotoRec carve, and TestDisk for partition-table repair |
| Recycle Bin items | Restore to the original location (or replace what is now there), open the folder it came from, restore everything on the drive, copy the original path |
| Shadow copies | Browse the copy (mounted with a directory symbolic link), restore a folder or file out of it, unmount, create a newer copy, System Protection settings |
| Recovery tools | Per tool: install (winfr, from the Store), download (PhotoRec / TestDisk / Disk2vhd), run each mode, open the tool, open the recovered files, delete the download |
| Storage cleanup | Sized cleanup candidates (temp folders, update cache, Recycle Bin, crash dumps, thumbnails, Windows.old…) for the report, each with a jump into the **Disk Cleaner** app, which does the actual cleaning; on-demand "largest folders" analysis of the system drive |
| Network adapters | Renew DHCP lease, flush DNS, Network Connections |
| Network tools | Ping, traceroute and DNS lookup as background tasks (pre-filled with the gateway from an adapter blade); Wi-Fi profiles with show password, export and forget |
| Software (updates) | "Open Installer updates" goes to the **Installer** app's Updates tab, the one place for application updates (see [Installer](#installer)) |
| Software (NVD) | "Check vulnerabilities" matches recognised applications against the National Vulnerability Database; each result opens a blade listing the CVEs with CVSS scores, links to NVD and "Check for an update (Installer)" |
| Event log | Each event opens with its decoded fields; jump to the account, service or Defender page it concerns, ping the source address, open Reliability Monitor, copy the details |
| Crashes | The bugcheck's meaning, its four parameters, the probable driver with its version, company and device, Find a newer driver (opens Driver Finder on that device), Open dump folder, Copy details. See [Crash analysis](#crash-analysis) |
| Certificates | Export (.cer), remove from the store, look up on crt.sh, copy the thumbprint, open Certificate Manager |
| Persistence | Remove a WMI subscription (binding, filter and consumer), disable or delete a planted scheduled task, reset a registry hook (Winlogon Shell / Userinit, AppInit_DLLs, IFEO debugger) to the Windows default, open the key in Registry Editor. Defender exclusions and ASR rules are read-only: details, Open Windows Security, Open folder, Copy details (see [Defender exclusions](#defender-exclusions)) |
| Open ports | Add or remove an inbound firewall block rule for the port and program, jump to the owning process, end it, open its folder, VirusTotal lookup, Windows Firewall console |
| Changes since last scan | Each change: before and after, what it was matched by, why it matters, and "Open in …" to manage the item on its own page. **Scan history**: compare with any saved scan, turn history off or on, delete all saved scans, open the folder |
| Browser extensions | Remove the extension from the profile (files and preferences), close the browser first if it is running, block or unblock it by policy (`ExtensionInstallBlocklist` / Firefox `ExtensionSettings`), open it in the browser's extension manager, store page, folder |
| Anything else | Full details plus shortcuts to the matching Windows settings or console |

Most changes need administrator rights. When the app runs as a standard user the affected
buttons are disabled with a tooltip, and the top bar offers a one-click elevated restart.

## Apps

Between the inventory pages sits an **Apps** group in the navigation: workspaces rather than reports, built
on the same theme, blades, background tasks and Activity panel as everything else. An app page has a header
with a status chip, a target bar (drives, folders — whatever that app acts on), one primary **Scan / Run**
button that starts a cancellable background task, tabbed results in a selectable table with checkboxes and
group headers, a summary strip that totals the selection, an action bar, and a settings drawer kept in
`%LocalAppData%\DeviceAdvisor\apps.json`.

Every destructive action in every app goes through one safety rail:

| Piece | What it does |
| --- | --- |
| `FileOps` | The only route to a delete. Four modes: **Recycle Bin** through the shell's `IFileOperation` (`FOFX_RECYCLEONDELETE`, no prompts, fail-early), **backup then delete** into `%LocalAppData%\DeviceAdvisor\Backups\<app>\<run>` with the relative path preserved and a JSON manifest, **permanent delete**, and **secure delete** (one zero-overwrite pass). The default is a policy applied per file, not per run: inside your profile the Recycle Bin, outside it a backup. The Disk Cleaner's rule-based cleaning is the exception: it deletes system caches outright and sends files in your profile to the Recycle Bin, because what its rules reach outside the profile (the Delivery Optimization cache, Windows Temp, Prefetch, CBS and DISM logs) is disposable and would otherwise be copied into the backup folder gigabytes at a time. The advanced sweep and Slimming rules still copy out-of-profile files to the Restore Center first, and a clean's registry exports and the browser databases it edits are kept in its run. Space that only moved into the Recycle Bin is reported as moved, never as freed. |
| Restore Center | Lists every backup run with its date, file count and size; restores a whole run where it came from or deletes it. Timestamps and attributes come back with the content, and even "replace what is there" leaves a file alone when what is on disk is newer than the backup. A run's `.reg` exports are merged back too (`reg import`). An export of a key's contents (the Disk Cleaner clearing values or sub-keys inside a key that stays, in `registry\`) is always merged back; an export of a key deleted whole (the Uninstaller's leftovers, in `registry\deleted-keys\`) is left alone without "replace" when the key exists again. |
| Junctions | Nothing follows a junction or a symbolic link: a cache folder redirected onto another drive is stepped over, never deleted at its real target. |
| `RestorePoints` | `SRSetRestorePoint` with a BEGIN/END pair, falling back to `Checkpoint-Computer`. Windows' 24-hour frequency limit is checked first and reported in words instead of silently producing no restore point. |
| Action log | `%LocalAppData%\DeviceAdvisor\actions.log`, append-only, one line per destructive action: when, who, which app, the verb, the path, the bytes and the result. |
| Guard rail | Nothing under `WinSxS`, `System32`, `SysWOW64`, the servicing store or `Program Files` is ever hand-deleted, whatever a rule says — those are Windows' own cleanup handlers' job — and neither is any drive's `$Recycle.Bin` or `System Volume Information`, which are where undo itself lives. |

Three apps also share one engine: the **file index**. Quick Search is built on it, the Duplicate Finder takes
its candidate list from it, and the Disk Cleaner's advanced sweep goes through the same `IFileEnumerator` seam,
using the index when it is there and a directory crawl when it is not. See **Quick Search** below for what it is
and what it costs.

### Disk Cleaner

| Tab | What it covers |
| --- | --- |
| **Common cleaner** | 83 rules in four groups — **Windows** (temp, Delivery Optimization, error reports, crash dumps, thumbnail / icon / shader / font caches, setup logs, prefetch, Defender history, the Recycle Bin, and Windows' own `VolumeCaches` handlers for the servicing store, previous installations, setup logs and system dumps, plus DISM component cleanup), **Traces** (recent items, both kinds of jump list, RecentDocs, Run MRU, typed paths, Explorer search, Open/Save MRUs, mapped-drive and Remote Desktop history, UserAssist, the WinINet cache and cookies), **Browsers** (Edge, Chrome, Brave, Vivaldi, Opera and Firefox: cache, history, cookies, form data and sessions, per profile) and **Applications** (Teams old and new, Discord, Slack, Spotify, Steam, Adobe media cache, Office, VS Code, Zoom, OneDrive logs, NVIDIA / AMD / Intel shader caches, WebView2, the Store cache, winget, pip, npm and Yarn). Sizes are measured per rule during the scan; **Recommended / Select all / Select none**; only Recommended rules are ticked to begin with, and saved passwords, bookmarks and cookies never are. |
| **Advanced cleaner** | A file-type sweep of whole drives: 0-byte files, `*.tmp`, `*.temp`, `*.log`, `*.bak`, `*.old`, `*.dmp`, `*.chk`, `*.gid`, `~$*`, `*.wbk`, installer logs, plus any mask you add. Results are a flat Name / Size / Path / Accessed / Rule grid. The sweep goes through one `IFileEnumerator` seam: the MFT index when one is available for the drive, a `FindFirstFileEx(FindExInfoBasic, LARGE_FETCH)` crawl when it is not. Either source produces the same list. |
| **Slimming** | Windows sample media, the wallpaper library, offline help, extra IME packs, the Windows Update download cache and the Windows Installer patch cache. All optional, all unticked, with a restore point first. |

Browser databases are edited, not deleted: the file is copied into the backup run first, the rows are removed
with `Microsoft.Data.Sqlite`, and the database is `VACUUM`ed and its write-ahead log checkpointed. Firefox
keeps bookmarks and history in one table, so its history rule removes only the pages nothing else refers to.
The whole rule is refused while the browser — or, for an Edge profile, the WebView2 runtime — is running,
rather than risking a half-written profile. Windows' own cleanup handlers are driven through
`IEmptyVolumeCache2` (`InitializeEx` → `GetSpaceUsed` → `Purge`) in a short-lived child process, because
several in-box handlers fault when anything but `cleanmgr.exe` calls them and must not be able to take the
app down; a handler that faults is reported as such and nothing is changed.

Double-click a rule for its blade: what it is, every location it looks at and what resolved on this device,
what was found and how big, and the actions — clean just this rule, open the folder, or add it to the
never-touch list. Rows in the advanced cleaner open the same way. A **Schedule** blade registers a Task
Scheduler entry (at sign-in, on idle, daily or weekly) that runs the saved selection.

```bash
DeviceAdvisor.exe --clean [--advanced] [--quiet]
```

Runs the selection saved on the Disk Cleaner page with no window, writes one line to the action log and
exits 0 (or 1 if nothing could be cleaned). On a device that has never opened the app it falls back to the
Recommended rules. `--advanced` sweeps the saved drives for the saved file types and does nothing at all
when neither has been chosen in the app — a whole-drive sweep is never assumed on the user's behalf.

### Quick Search

Type and the answer is already there. Quick Search does not search the disk; it reads the whole disk once
into memory and then searches that.

| Piece | How it works |
| --- | --- |
| **The index** | Each NTFS volume is opened read-only as `\\.\X:` and bulk-enumerated with `DeviceIoControl(FSCTL_ENUM_USN_DATA)` using `MFT_ENUM_DATA_V1` in 1 MB buffers, walking `USN_RECORD_V2`/`V3`: file reference number, parent reference number, attributes and name for every file on the volume, with no directory walk and no per-file open. Both record layouts carry the same 48-bit MFT record number under a 16-bit sequence number, and both are masked down to it, so a V3 record's parent still resolves to the volume root. Needs administrator rights. ReFS has a change journal too, but the rest of this engine is NTFS-shaped, so ReFS is crawled and says so rather than half-working. |
| **Memory** | A struct-of-arrays table — record number, parent record number, an offset and length into one shared UTF-16 name pool, and 16 bits of attributes: 24 bytes an entry plus about 32 bytes of name, and 4 bytes an entry in the record → slot map. Sizes and dates are an optional extra 16 bytes. Roughly 60 MB at a million files, or 77 MB with sizes and dates. |
| **Paths** | Never stored. A full path is walked from a file's parent chain to the volume root (record 5) into a caller-supplied buffer, only when something actually needs one. |
| **Staying current** | `FSCTL_QUERY_USN_JOURNAL` for the journal id and next USN, then a background reader polling `FSCTL_READ_USN_JOURNAL` and applying creates, deletes, renames and attribute changes. A journal that has rolled over or been recreated is detected and the volume is enumerated again. |
| **Persistence** | One binary file per volume under `%LocalAppData%\DeviceAdvisor\Index\<serial>.idx` with the format version, volume serial, journal id and last USN in its header, so the next open is a load plus a catch-up rather than a rebuild. |
| **Sizes and dates** | `FSCTL_ENUM_USN_DATA` carries neither. An optional pass (default on) reads them straight out of `$MFT` — the boot sector for the cluster geometry, record 0's `$DATA` run list for the MFT's extents, then each record's `$STANDARD_INFORMATION` and unnamed `$DATA`. Where that is not possible, the rows on screen are filled one `FindFirstFileEx` at a time. |
| **Fallback** | Non-NTFS volumes, network drives, folders you add by hand and — the common case — running as a standard user are walked with `FindFirstFileEx(FindExInfoBasic, LARGE_FETCH)` and watched with a `FileSystemWatcher`. The status chip and every drive tile say so: *"Crawled — run as administrator for the instant NTFS index"*. |
| **Searching** | A span-based scan of the name pool with no allocation per candidate, debounced 80 ms, with the previous search cancelled the moment the next keystroke arrives. About 55 ms over 1.3 million names on a mid-range desktop. |
| **Privacy** | Without administrator rights the index still sees every name on the volume, so results from other users' profile folders that you cannot open are filtered out. |

Query syntax (ours, also in the **Query syntax** blade):

| Query | Means |
| --- | --- |
| `pictures` | every name containing "pictures" |
| `holiday photos` | both words, in any order — a space is *and* |
| `"annual report"` | the quoted phrase, exactly |
| `*.mp3` | a wildcard over the whole name (`*` and `?`) |
| `ext:mp3;flac;wav` | one of these extensions |
| `!draft` | names that do **not** contain "draft" |
| `invoice\|receipt` | either word |
| `path:\Projects\` | the full path contains this — any term with a backslash in it is a path term |
| `folder:` / `file:` | folders only / files only; `folder:src` adds a name filter. The kind test belongs to the branch that asked for it, so `!folder:` and `photo|file:` behave |
| `size:>10mb` | also `<`, `>=`, `<=`, `=`, and `size:1mb..5mb`; units b/kb/mb/gb/tb |
| `dm:today` | also `yesterday`, `thisweek`, `lastweek`, `thismonth`, `lastmonth`, `thisyear`, `lastyear`, `dm:2026-09-01`, `dm:2026-09-01..2026-09-14`, `dm:>2026-09-01` |
| `regex:^IMG_\d+` | a .NET regular expression over the name. Capped at 20 ms a name and 750 ms a search; an expression that blows past that is abandoned and the result line says so, rather than hanging the search |

Results are Name / Path / Size / Type / Modified with type-bucket filter chips (Documents, Pictures, Video,
Audio, Archives, Mail, Apps, Folders, Other) carrying their own counts, sortable columns and a row cap that
says what it is hiding. Row actions: open, open folder, copy path, copy name, move to…, delete (Recycle Bin
through `FileOps`, so the Restore Center still applies), Explorer's own properties sheet (`SHObjectProperties`)
and CSV/TXT export of the current list. A **Win+Shift+F** global hotkey that brings the window to Quick Search
is available in the settings drawer, off by default.

### Duplicate Finder

Three ways to decide two files are the same, cheapest first:

| Mode | What it compares |
| --- | --- |
| **Name + size** | Fast, and the only mode that can be wrong: two different files can share a name and a length. |
| **Partial content** (default) | Same size, then the same `XxHash128` of the first and last 64 KB. Wrong only if two files differ solely in the middle. |
| **Full content** | Same size, same sample, then every byte — `XxHash128`, or SHA-256 if you would rather have a cryptographic digest. |

The candidate list comes from the MFT index when one is available for the drive, and from a directory crawl
otherwise. Hard links and reflinks are recognised by their 128-bit `FILE_ID_INFO` identity: three paths that are
two files on disk are reported as two copies, the link is marked as such, it never counts towards reclaimable
space and it is refused if you try to delete it. Reparse points are stepped over, so a junction pointing back at
its own parent cannot loop the scan. Reading is single-threaded on a device that reports a seek penalty and
parallel on solid state.

Results are coloured blocks — one per group, with the copy count, the size of each copy and what removing the
surplus would free in the header row. **Keep one** ticks every copy but one by newest or oldest modified, newest
or oldest created, shortest path, or a folder you prefer; there is Invert and Select none; and a selection that
would remove every copy of a group is called out in amber on the page *and* in the confirmation before anything
happens. Double-click a row for its blade: a thumbnail for pictures, the first lines for text, the other copies
in the group, the file identity, and per-row actions. Removal goes through `FileOps` (Recycle Bin inside your
profile, a restorable backup outside it, or a permanent delete if you choose it) and every run appears in the
Restore Center. Optional extras: 0-byte files as their own group, and a tab of empty folders.

Defaults worth knowing: minimum size 1 KB, `AppData` skipped unless the folder you chose is itself inside it,
and Windows, Program Files and WinSxS always excluded, along with the folder names `.git`, `node_modules`,
`$RECYCLE.BIN` and `System Volume Information` wherever they appear.

### Force Delete

Drag files or folders onto the page (or use **Add files… / Add folder…**) and they queue up with a status,
what is holding them, and their size. **Analyze** fills in the "Locked by" column without deleting anything;
**Unlock & delete** works down an escalating ladder and stops the moment each item is gone, reporting which
rung removed it:

| Step | What it does |
| --- | --- |
| 1. Plain delete | Maybe it was not really locked. An ordinary file inside your profile goes to the Recycle Bin. |
| 2. Close the handles | The processes holding the file are found — **Restart Manager** first, for friendly names and whether the app can be restarted, then a full handle enumeration for a raw handle it missed — and their handle is closed in place with `DuplicateHandle(DUPLICATE_CLOSE_SOURCE)`. Preferred to killing anything. A DLL mapped as a running module has no closeable handle; that case is named honestly rather than pretended away. |
| 3. End the locking program | Only if you turn it on in Settings, and never a protected or critical system process. Unsaved work in that program is lost, so the confirmation says so and lists what will be ended. |
| 4. Take ownership / reset permissions | For an access-denied file: clear `READONLY / SYSTEM / HIDDEN`, enable `SeTakeOwnershipPrivilege` and `SeRestorePrivilege`, make the local Administrators group the owner (`SetNamedSecurityInfo`), and grant it full control (a DACL built with `SetEntriesInAcl`). Exposed as its own **Take ownership** action too, because people want it without deleting. |
| 5. Delete at the next restart | The last resort: `MoveFileEx(MOVEFILE_DELAY_UNTIL_REBOOT)` appends the file to `PendingFileRenameOperations`. Reported honestly as "will be deleted at next restart", never as done now; a **Pending restart…** blade shows the queue and cancels any entry. |

Folders recurse bottom-up with the same treatment per file. Every removal goes through the same `FileOps`
rail (Recycle Bin for ordinary user files, permanent for locked or system-owned files, the choice shown per
item) and lands in the action log. Double-click a queued item for its blade: the full lock list with a **Close
handle** / **End process** choice per locker and their friendly names, the ladder that will be applied, and the
ownership / attribute state.

**Hard blocks** — refused, or queued as *Blocked* with the reason, whatever you choose: `%SystemRoot%` and
everything under it (`System32`, `SysWOW64`, `WinSxS`, the servicing store, any running OS binary), core
`Program Files`, a `Windows` / `Program Files` / `WinSxS` folder on *any* drive (a second OS, a mounted image, a
dual-boot volume), drive roots, any drive's `$Recycle.Bin` and `System Volume Information`, Device Advisor's own
running program, and network / UNC paths (a setting allows those). The path is normalised first, so `..`, 8.3
short names, trailing dots or spaces and `\\?\` prefixes cannot slip a system path past the guard, and a junction
or symbolic link is followed to its target so a link *into* a system folder is refused on the strength of what it
really points at. Folder deletes never read files inside a junction or symbolic link — the link node is removed,
its target is left alone. Every
destructive run is confirmed, with a stronger confirmation when a process will be ended or a system-owned file
taken over. Running as a standard user, taking ownership, ending a process and delete-at-restart are shown
disabled with their reason and the **Restart as administrator** pill.

Force Delete is also reachable from the rest of the app: the **Process** blade gains *Files locked by this
process* (this PID's open file handles, opened straight into the queue), and the **Software** blade gains
*Remove left-overs…* (the install folder, queued after an uninstall).

```bash
DeviceAdvisor.exe --force-delete "<path>" ["<path>" ...] [--take-ownership] [--yes] [--allow-unc]
```

Runs the same ladder headlessly, one action-log line per item, and exits with a meaningful code: `0` every item
removed or scheduled, `2` a path was blocked, `3` a delete failed, `4` a dry run (no `--yes`), `5` a path did
not exist (the worst across the items). Without `--yes` it only analyses and reports what it would do; a blocked
path is never deleted, even with `--yes`.

### Driver Finder

**Scan** reads every device Windows knows about — the present ones from `Win32_PnPEntity` joined with
`Win32_PnPSignedDriver` for the bound driver, plus devices connected before and not now (`pnputil /enum-devices
/disconnected`) — and works out who the PC is from SMBIOS (maker, model, SKU, board, BIOS; a white-box PC is
recognised by its placeholder strings and looked up by its board). It then asks every source that applies, side
by side and each with its own time limit: the PC maker's official catalog, NVIDIA / AMD / Intel, and Windows
Update. Sources are discovered by reflection, so adding a vendor is one class; each can be turned off in Settings.

Offers are paired with devices by hardware id (a match on the device's own hardware id beats one on a compatible
id, as Windows ranks them), then by the exact device a source searched for, then by vendor id and device class.
A BIOS offer is compared with the BIOS the PC runs; anything tied to the model rather than a device (firmware
bundles, utilities) is listed as a model-level package. Within the best match the newest version wins, compared
the way each vendor writes versions (`31.0.101.5590`, Dell `A23`, Lenovo `N2XET41W`, HP `F.52`, NVIDIA `566.36`
against `32.0.15.6636`), falling back to the release date only when two versions cannot honestly be compared.

| Tab | What it shows |
| --- | --- |
| **Updates** | Newer drivers, drivers for devices that have none, and model-level packages, grouped by device class. **Select recommended** ticks the safe ones; BIOS, firmware and optional packages never start ticked. |
| **All devices** | Every device, grouped by class, with its status: update available, up to date, installed is newer, not listed by any source, no driver. Chips narrow it (All / Updates / No driver / Up to date / Not found). Windows' own plumbing (software devices, volumes, processors, ACPI) is listed too, folded away. |
| **Sources** | One row per source: whether it applies to this PC, whether it answered, what it said, how many offers, how long it took and what it asked. A failure is shown, never hidden. |
| **Backups** | Driver backups (before every install, and on request) and the third-party packages in the driver store, with the ones in use and the superseded older copies marked. |

**Download & install** (administrator) and **Download only** (anyone) go through one pipeline: the download must
be HTTPS on that source's own hosts, the catalog's hash is checked when it gives one, and every `.exe`, `.msi` and
`.cab` must carry a valid Authenticode signature — an unsigned installer is never run, and the signer is recorded.
Before the first install a restore point is made (Windows' once-a-day limit is reported, not hidden) and the
device's current third-party package is exported with `pnputil /export-driver`. INF packages, cabs and zips go in
with `pnputil /add-driver … /subdirs /install`, vendor installers run with their silent switch (or in their own
window when the maker publishes none, which the confirmation says), MSIs with `msiexec /qn /norestart`, and
Windows Update drivers through the Windows Update Agent itself. A package that matched several devices is
installed once. BIOS and firmware installs are off by default; turned on, they go one at a time, never in a
batch, after a warning about mains power and BitLocker, with an offer to suspend BitLocker for one restart.
Nothing installs on its own, and every step lands in the action log.

**Back up all drivers…** asks where to save — a flash drive, a share, or the app's own folder
(`%LocalAppData%\DeviceAdvisor\Backups\app-drivers`, where the pre-install backups go) — and whether to take only
the drivers a device uses (connected now or before; the default, about half the size) or every package, old
versions included. Each package is exported into its own folder inside a new `Driver backup - <PC> - <date>`
folder, with a manifest of which device used it, a `README.txt` and a `Restore drivers.cmd` that runs the same
`pnputil /add-driver "*.inf" /subdirs /install` as administrator, so the backup restores on another PC even without
Device Advisor. The backup stops cleanly, keeping what it copied, when the drive runs low. **Load backup from
folder…** picks a backup's folder, or a drive or folder that holds backups, or any folder of `.inf` files, and lists
it; restoring a backup made on another PC installs what fits this PC's hardware and adds the rest to the driver
store for later. A backup is restored whole or one package at a time, opened in Explorer, or deleted: the app's own
backups go to the Recycle Bin, and backups elsewhere are only taken off the list. Superseded store packages — an older copy whose newer version is in use, used by nothing — can be
removed with `pnputil /delete-driver` (never `/force`). The serial number is only ever sent to the PC maker's own
site, only when that maker's lookup needs it, and only with the setting turned on; the last scan is saved
without it and shown when the page opens.

### Registry Health

A health report of registry entries that point at files which are gone, with safe, backed-up fixes. It is for
tidiness and troubleshooting (a dead "Open with" verb, an installed program that is not there): no registry clean
makes Windows faster, and the page says so. There is no registry defrag and no "tune-up" pack.

**Scan** only reads. Results are grouped by category; the safe set starts ticked, everything else does not.

| Category | Set | What a fix does |
| --- | --- | --- |
| File-type handlers whose command runs a missing program | Safe | Removes that verb (`shell\<verb>`) |
| Shared DLLs (`SharedDLLs`) for files that are gone | Safe | Removes the value |
| App Paths for programs that are gone | Safe | Removes the key |
| Uninstall entries whose uninstaller **and** install folder are both gone | Safe | Removes the key; nothing is run |
| Run / RunOnce entries for missing programs | Safe | Removes the value |
| MUI cache names for missing programs | Safe | Removes the value |
| Font registrations for missing files | Safe | Removes the value |
| Sound events (AppEvents) set to a missing `.wav` | Safe | Sets the event to (None) |
| Empty keys, only directly under App Paths and Uninstall | Safe | Removes the key |
| IFEO `Debugger` values | Security | Never fixed here; links to the Persistence page |
| COM / ActiveX `InprocServer32` / `LocalServer32` files missing | Expert | Removes the CLSID key |
| Services whose `ImagePath` is missing | Expert | Removes the service key (takes effect at restart) |

The expert tab explains its false-positive risk: lazy registration, WOW64 redirection and MSIX virtualisation. The
32-bit view is read through its `WOW6432Node` keys, in HKCU and HKLM. Other users' `NTUSER.DAT` is not loaded in this
version.

**False-positive guards.** A value is judged missing only when the parser is sure where it points and the file system
answers "not found". Environment variables are expanded, and a per-user variable in a machine-wide entry is left alone.
Quoted and unquoted command lines are split the way `CreateProcess` does. For `rundll32`, `regsvr32`, `wscript`
and `powershell -File` the argument is checked, not the host, and `cmd`, `msiexec` and `explorer` command lines are
not judged. `Sysnative`, `System32` / `SysWOW64` and `Program Files (x86)` are each tried. `WindowsApps`, `Packages`
and other MSIX paths are skipped, and so are bare names that go through the search path. Access denied counts as
unknown. Paths on a drive that is not connected, or on a removable or network drive, are listed as "drive not
available" and never ticked. Anything missing inside the Windows folder is Windows' own business and is not listed.
Keys owned by TrustedInstaller or SYSTEM (how Windows setup creates its keys) and Windows' own placeholder keys are
never flagged. Every scan reports, per category, how many entries each guard held back.

**Fixing.** **Fix selected** (or **Fix this entry** in a blade) first exports every key it touches to a `.reg` file in
a new Restore Center run (`%LocalAppData%\DeviceAdvisor\Backups\app-registry\<run>`), through the same shared export
the Disk Cleaner and the Uninstaller use. Deleted keys are whole-key `.reg` exports (`registry\deleted-keys\`). Value
removals and sounds set to (None) back up only the touched values (`registry\values\*.values.json`, with a readable
`.reg` beside each). Each value keeps its exact type and raw bytes, plus what the fix left. A restore therefore puts a
value back only while it is still what the fix left. It never brings back another value that left the key later (a
startup entry removed on the Startup page, say). A value changed since the fix is left alone, and the message says so,
unless you choose "Restore, replacing what is there". A key whose backup fails is left alone. A run that changed
nothing is not kept.
Each entry is read again just before it changes and left alone if it changed since the scan. A restore point is
offered before the first fix of a session (administrator only). Every change goes to the action log. **Restore this
run** in the Restore Center merges the exports back with `reg import`.
Machine-wide (HKLM) entries cannot be ticked without administrator rights, and the reason is given on the row and in
the blade. The settings drawer holds the exclusions list (keys or folders never flagged), the restore-point switch
and whether to scan the expert categories. A finding's blade shows the key, value, data, what it pointed at and why it
is listed, with Open in Registry Editor, Copy and Never flag this entry.

```bash
DeviceAdvisor.exe --registry-clean --safe [--yes]
```

Scans the safe categories only (never the expert or security ones), honours the exclusions list, and without `--yes`
only lists what it would fix. Exit codes: `0` fixed (or nothing to fix), `1` usage (no `--safe`) or an unexpected
error, `2` some entries need administrator rights and were left alone, `3` a fix or its backup failed, `4` dry run.

### Installer

The WinGet catalog as a workspace: install applications, several in one go, update and repair what is installed, and
keep it updated every week. The catalog is embedded (16,653 packages in 20 categories, built from the `winget-pkgs`
manifests on 2026-12-03) and is read only when the page is first opened. **Featured** lists 157 well-known applications
by group (the twelve that are not in WinGet, such as WhatsApp or Avast, are shown greyed); **Category…** picks one of
the 20 categories and lists its 50 most popular, with **Show all** for the rest; **All** lists every package. Language
editions of one product (Firefox's 88, for example) share a row; the preferred language picks the edition, and the
blade's **Language edition** list installs any other. The
search box finds any entry by name or ID (an exact name first, then a package whose ID ends in the word typed, so
"firefox" lists Mozilla Firefox first), and **Search WinGet online** asks the live source for what is newer than the
embedded list. Each row shows the publisher, whether it installs for the machine or per user, the latest version and
what is installed here; the category is shown in All and search results. The installer type and whether every
installer is marked silent are in the application's blade.

**Install selected** installs the ticked applications one after the other as one background task, silently, from the
`winget` source; Cancel stops the batch before the next one. The **Installed** tab lists what WinGet sees on this PC,
with **Update**, **Repair** and **Uninstall**; **Updates** lists what has a newer version, with **Update all**. Every
install, update and repair asks first, naming each application and its version, creates a restore point before the
batch (a setting, on by default; administrator only), and writes one line per application to the action log. Each
application gets its own result: installed, already installed, no update, a restart is needed, or failed with the
installer's error code. Settings choose the scope (machine-wide when Device Advisor is elevated, or per user) and a
preferred installer language. As a standard user an application that only has a machine-wide installer cannot be
ticked, and updates to applications installed for all users are disabled, each with its reason.

**Uninstall** hands over to the **Uninstaller** with the application ticked, so its leftover scan still runs. The
application is matched to its Uninstaller row by the Apps & features key or Store package WinGet reports, then by the
product codes and package family in its manifest, then by display name and publisher. An application with no row
there can be removed with WinGet instead, after a warning that no leftover scan follows.

WinGet is reached through the `Microsoft.WinGet.Client` PowerShell module (1.29.380), embedded in the exe and checked
against its SHA-512 before every use. Each run extracts it to a temp folder only the current account can open,
runs it in Windows PowerShell 5.1 and deletes the folder afterwards. Package IDs and languages are checked against a strict
pattern before anything starts. The module returns structured results, and it works as `SYSTEM`, which the
weekly run needs and `winget.exe` cannot do.

**Auto-update.** The Auto-update tab turns weekly updating on for every application WinGet can update (excluding the
ones to leave alone) or only for the ones ticked; Settings set the day and time (Sunday 12:00 by default). The task is
registered through the Task Scheduler with a weekly trigger that starts at the next occurrence of that day and time; a PC that is off or asleep at that time runs it as soon as
it can afterwards, on battery too, and a run is stopped after four hours.

Elevated, it registers `DeviceAdvisor-AutoUpdate-Machine`, which runs as `SYSTEM` and updates applications installed
for all users. Everything it uses is in one folder, `%ProgramFiles%\Device Advisor AutoUpdate`, which Device Advisor
creates with Administrators as owner and Administrators and SYSTEM full control, Users read only (inheritance off).
If that folder is already there, it must pass a check before anything is written to it or run from it: not a link or
junction, owned by Administrators or SYSTEM, and no other account allowed to change it. A folder that fails is never
taken over, re-permissioned or emptied: auto-update refuses with a message saying why, and the weekly run does nothing.
As a standard user it registers `DeviceAdvisor-AutoUpdate-User-<account SID>`, which runs as you, with its files in
`%LocalAppData%\DeviceAdvisor\AutoUpdate`; the machine-wide state is shown read-only. An administrator account running
Device Advisor without elevation cannot use the per-user task (Windows will not start Device Advisor from a task
without elevation on such an account), so there the page asks for a restart as administrator. While auto-update is off,
the day, time and application choices are kept with Device Advisor's other settings, and no AutoUpdate folder is made.

The installed copy runs from Program Files, provided no other account can change the exe or its folders (otherwise it is treated like a portable copy). A portable copy is copied into the AutoUpdate folder for the task to run:
the copy is read from the running program itself (Device Advisor checks the file it opened is the image it is running
from, and refuses otherwise), and an elevated start replaces it when the exe is newer, or leaves it for the next start
if the weekly run is using it. Switching to an installed copy removes the staged one. Unlike the rest of a portable
copy, it stays on the PC until auto-update is turned off. **Run now** runs one cycle in the window. Uninstalling the
MSI turns everything off.

```bash
DeviceAdvisor.exe --winget-autoupdate
DeviceAdvisor.exe --winget-autoupdate-off
```

`--winget-autoupdate` is what the task runs: it reads the inventory, updates the covered applications that have an
update (one failing does not stop the rest) and records the result in `autoupdate.json`, with no window. Exit codes:
`0` done (or nothing to update, or auto-update is off), `3` failed (or the machine folder failed its check, in which
case nothing runs), `3010` done and a restart is needed. `--winget-autoupdate-off` removes the tasks (the machine one
when elevated or `SYSTEM`; as `SYSTEM` every account's per-user task, otherwise only this account's), then Device Advisor's own files in the AutoUpdate folders by name
(the staged exe, `autoupdate.json`, the logs and `actions.log`) and each folder once it is empty; anything else in them
is left, and a machine folder that fails the check is not touched. The MSI runs it on a full uninstall. Run as `SYSTEM`,
neither writes into a user profile: the weekly run logs to the machine folder's `logs` and its action-log lines to
`actions.log` there, and `--winget-autoupdate-off` logs to the system temp folder (`DeviceAdvisor\logs`). A per-user
staged copy in another account's profile is left for that account to remove.

### Uninstaller

The Software page's applications as a workspace: desktop applications and Store apps with their size, publisher,
install date, when they were last used and whether they are installed for this account or for all users. Quick filters
narrow the list (**Not used in 6 months**, **Large (500 MB+)**, **Desktop**, **Store**, combinable), and the search box at
the top right finds one by name or publisher. Ticks belong to the application, not the row, so a filter that hides a
ticked application keeps it ticked and the summary says so.

**Uninstall selected** runs the ticked applications one after the other as one background task, never two at once
(Windows Installer refuses a second package anyway, error 1618). Cancel stops the batch before the next application;
the one running is always allowed to finish. A restore point is offered first (administrator only; Windows' once-a-day
limit is reported). Each application gets its own result: **Removed**, **Still installed**, **Cancelled** or **Failed**,
with the exit code and one sentence on what happened.

| Entry | Command |
| --- | --- |
| Store app | `Remove-AppxPackage -Package '<full name>'`, then `Get-AppxPackage` to confirm (the name is checked against the characters a package name can have before it reaches PowerShell) |
| Quiet mode, with a `QuietUninstallString` | that string |
| Windows Installer | `msiexec /x {ProductCode}`, plus `/qb /norestart` in quiet mode; an `MsiExec.exe /I{…}` in the entry becomes `/X{…}` |
| Anything else | its `UninstallString`, split into program and arguments (quoted paths, unquoted paths with spaces, environment variables, bare names such as `rundll32.exe`); only `.cmd` and `.bat` go through `cmd.exe /d /c` |

The uninstaller is created suspended inside a **job object**, then resumed, and Device Advisor waits until every process
in the job has exited, so an uninstaller that copies itself to `%TEMP%`, starts the copy and exits (NSIS, Inno Setup,
Squirrel) is waited for properly. The job never kills anything: after the time limit (15, 30 or 60 minutes) the
uninstaller is left running and the item is reported as failed. Then the uninstall entry is checked: gone means removed,
whatever the exit code said. Processes are started with `CreateProcess`, never `ShellExecute`, so nothing raises a UAC
prompt; as a standard user an entry under HKLM cannot be ticked and its row says why.

**Leftovers.** After each successful uninstall (a setting, on by default), or on demand for any application, the scan
lists what was left behind, grouped by application, each with the rule that found it:

| Kind | Rule | Confidence |
| --- | --- | --- |
| Folder | the install location or uninstaller folder the entry named, still there (a folder only its icon points into: check first) | Certain |
| Folder / key | named with the full display name when it carries a version (`Python 3.12.1 (64-bit)`), or `<Publisher>\<Product>` for a specific publisher, under AppData, LocalAppData, LocalLow, ProgramData, Program Files and `HKCU` / `HKLM` / `WOW6432Node` `Software` | Likely |
| Folder / key | the product name alone or without its version (`Python`), and `<Publisher>` alone (only offered when no other installed application is from that publisher) | Check first |
| Registry key | the uninstall entry itself when it is still there (likely when its uninstaller is gone) | Likely / Check first |
| Shortcut | Start menu and desktop shortcuts (this account and all users) into the install folder; broken ones named with the full versioned name (likely) or the bare name (check first) | Certain / Likely / Check first |
| Service, scheduled task | runs a program from the install folder (likely when that program is gone, check first when it is still there) | Likely / Check first |

Only a match anchored to this application starts ticked. An anchored match still drops to "Check first" when it holds
what looks like another version's or product's data (`Python311` beside or inside it, `PythonCore\3.11`), when its name
is the start of another installed application's name ("Python" and "Python Launcher"), or when it is a Microsoft
product's folder; each reason names the rule it hit, and "Check first" matches are never ticked. Folders that stand for many applications, Windows, drive roots, junctions and
Device Advisor's own folders are never offered. **Remove leftovers** sends files through `FileOps` (Recycle Bin in your
profile, backup outside it, or backup / permanent by setting), exports every registry key (and a service's key) to a
`.reg` file in the same run with the Disk Cleaner's export before deleting it (a failed export leaves the key alone),
and saves a scheduled task's XML in the run before deleting the task. Everything lands in the Restore Center and the
action log. What went to the Recycle Bin is listed in the run (`recycled.json`) and shown in its Restore Center entry;
restoring the run takes those items back out of the Recycle Bin too, while they are still in it. A file or folder still there afterwards is in use or locked: **Send what could not be removed to Force
Delete** queues it there. HKLM keys, all-users shortcuts, services and folders outside your profile need administrator
rights and say so.

## Activity panel

Every long-running action (installing or checking for updates, uninstalling or repairing
software, starting or stopping a service, exporting a PDF…) runs as a background task. While
its blade is open the blade shows the progress; close the blade or move to another page and
the task carries on in the **Activity** panel docked on the right, with a progress bar, the
current step, and the result when it finishes. Several tasks can run at once, the `Activity`
button in the top bar shows how many are running, and each entry has `Open` (jumps back to
the item or the exported file) and `Dismiss`. Re-opening an item's blade while its task is
still running re-attaches the progress to the blade.

### Headless export

```bash
DeviceAdvisor.exe --export "C:\Reports\DPB-01.pdf"
```

```bash
DeviceAdvisor.exe --export "C:\Reports\DPB-01.pdf" --export "C:\Reports\DPB-01.html" --export "C:\Reports\DPB-01.json"
```

Scans silently, writes the full report (all sections) and exits with code 0. The format follows the extension: `.html`
or `.htm` for a web page, `.json` for data, PDF for anything else (so a path with no extension still gets a PDF, as
before). `--export` can be given several times, and one scan feeds every file. A file that cannot be written gets a
`<file>.error.txt` beside it and the exit code is 1; the others are still written. Useful for scripts, RMM tools and
scheduled tasks. Like a scan in the window, each run is saved to the scan history and the report starts with
"Changes since last scan", so a scheduled `--export` builds a history on its own.

| Format | What it is |
| --- | --- |
| PDF | The paged report: cover, contents, essentials and findings, then each section. |
| HTML | The same report as one self-contained web page, the way Belarc Advisor delivers its own: cover facts, a summary of findings linked to each section, a contents list, then every card and table. Styles are inline, there is no script and nothing is loaded from anywhere, so it can be mailed or archived and opened offline. It follows the reader's light or dark setting, fits a phone (wide tables scroll on their own) and prints one section per page. Every value is HTML-encoded. |
| JSON | Every value, for scripts. Schema `deviceadvisor.report/1`, described below. |

The JSON has the device facts and findings at the top, then the sections as the app shows them:

```
{ schema, generator {name, version}, generatedAt, durationSeconds, elevated,
  device {computerName, userName, os {name, version, build}, manufacturer, model, serialNumber, biosVersion,
          processor, memory, storage, primaryIp, domain, lastBoot, uptime},
  summary {softwareCount, updateCount, lastUpdateInstalled, securityScore, securityChecksPassed,
           securityChecksTotal, critical, warnings, sections},
  findings [{section, sectionTitle, status, title, detail}],
  sections [{key, title, description, summary, error, elapsedSeconds, critical, warnings,
             cards [{title, subtitle, status, note,
                     fields [{label, value, status}],
                     table {columns [...], rows [{status, cells {"<column>": value}}]}}]}] }
```

`status` is `good`, `info`, `warning` or `critical`, and is left out when a row has none. An empty value is `null`.
Dates are ISO 8601 with the local offset. Section keys (`os`, `software`, `security`…) are stable; card titles and
column names are the ones on screen. A blank column name becomes `Column 3` and a repeated one `Name (2)`. For example,
the applications with no record of running, in PowerShell:

```powershell
$r = Get-Content C:\Reports\DPB-01.json -Raw | ConvertFrom-Json
(($r.sections | ? key -eq software).cards | ? title -eq 'Installed applications').table.rows |
    ? { $_.cells.'Last used' -eq 'Not seen' } | % { $_.cells.Application }
```

In the app, **Export** (`Ctrl+E`) asks for the format and the sections, and remembers the format for the session.

## Diagnostics log

Everything the app does is written to one log beside the exe, so lockups and failures can be traced afterwards:
`logs\DeviceAdvisor-YYYY-MM-DD.log` in the folder `DeviceAdvisor.exe` runs from, one file per day (local date), kept
for 30 days. If that folder cannot be written (read-only media) the log goes to
`%LocalAppData%\DeviceAdvisor\logs` instead and the session header says so (`FALLBACK`). The installed copy (an exe
under Program Files) always logs to `%LocalAppData%\DeviceAdvisor\logs`, as designed rather than as a fallback, so an
elevated run never leaves files in Program Files that an uninstall would miss. A day's file stops at 64 MB
with one final WARN line and logging resumes with the next day's file. **Open log** in the Activity panel shows
today's file in Explorer; **Diagnostics** next to it opens a blade with the path, size, the lines this session has
written, this session's details, open / copy actions and the verbose switch.

```
2026-10-02 12:34:56.789 | INFO  | t12 | task | Task started: Disk Cleaner: Cleaning… [app|app-clean]
```

Each line is the time, the level (`DEBUG`, `INFO`, `WARN`, `ERROR`, `FATAL`), the managed thread, a short category and
the message; an exception follows on lines indented by four spaces, with its stack and inner exceptions. Every run
opens with `==== Device Advisor <version> · started … · pid N ====` and a header (exe path, arguments, elevation,
Windows build, .NET, culture, log path, and the last line the previous session wrote) and closes with
`==== exited (code N) after 1m 23s … ====`. A run with no closing line did not exit cleanly. The headless modes
(`--export`, `--clean`, `--force-delete`, `--registry-clean`, `--winget-autoupdate`, `--winget-autoupdate-off`, `--selftest`, `--screenshots`) log their start, result and exit code to the
same file. The file is opened for each batch with an append-only handle (`FILE_APPEND_DATA`), so Windows puts every
write at the end of the file in one piece: a second instance, the elevated copy started by "Restart as administrator"
and a scheduled `--clean` run can all write at the same moment without overwriting each other, and Notepad can keep
the file open meanwhile. If data that is not log text appears at the end of the file between two writes (seen on a
cloud-sync virtual drive right after a build: megabytes of NULs), a WARN line says how many bytes and at which offset;
nothing is ever removed from the file.

It records the pages and blades you open (`nav`, `blade`), every background task with its start, its latest step at
most every 5 s, its result and how long it took (`task`), every blade button and every Yes / No to a confirmation
(`action`, and `app-clean` / `app-dupes` / `app-unlock` / `app-search` for the apps), how long each inventory section
took (`collect`), the file index phases (`index`, which used to be `index.log`), and every line of the action log.
**Paths of the files the apps deleted, backed up or restored appear in it**, so treat it like the action log when you
share it. Results that can hold a secret are kept out of it: "Show password" on a Wi-Fi profile and "Set password…"
on an account are logged as run, with their timing and whether they worked, but the result reads
`result withheld (sensitive)`.

Debug lines (quick collectors, tab switches, settings saves, cleanup-handler sizing) are off by default. Turn them on
with **Verbose logging** in the Diagnostics blade (saved in `%LocalAppData%\DeviceAdvisor\apps.json`, so later runs
keep it; the blade says so if it could not be saved), with `--verbose` on the command line, or with
`DEVICEADVISOR_LOG=debug`.

A watchdog thread checks once a second that the window still answers:

| Line | Means |
| --- | --- |
| `UI thread was busy for 1.8 s` | The window did not answer for 1 to 3 s (noted at most once every 30 s). |
| `UI thread unresponsive for 3.0 s. Last activity: …` | A lockup. `Last activity` is the last thing logged before it, and the `Snapshot:` line after it lists the running tasks with their current step, the thread pool and its queue, memory and handles. Repeated every 10 s, with the running total, while it lasts. |
| `UI thread responsive again after 12.4 s` | The lockup is over, and how long it lasted. |

## What it collects

| Section | Highlights |
| --- | --- |
| Changes since last scan | What changed since the previous saved scan: software, local administrators, listening ports, startup programs, persistence, Defender exclusions and ASR rules, trusted root certificates and services. See [Scan history and drift](#scan-history-and-drift) |
| Operating system | Edition, version, build, install date, uptime, domain / Entra join, activation status, product keys |
| Device | Manufacturer, model, serial, UUID, chassis, BIOS / UEFI, Secure Boot, motherboard, TPM, battery health |
| Processor | Model, cores / threads, clocks, cache, virtualization support |
| Memory | Installed / usable / free, slots, per-module capacity, type, speed, part and serial numbers, page file |
| Storage | Physical disks (SSD / HDD, bus, health), volumes with free space warnings, BitLocker, optical drives |
| Data recovery | What can still be recovered and with what: every item in every volume's Recycle Bin read straight from the `$I` metadata (original path, size, deletion time, account) so it can be restored where Explorer would not show it; the Volume Shadow Copies of each volume with their age and state; System Protection and how much space it has reserved; whether Windows File Recovery, PhotoRec, TestDisk and Disk2vhd are available; and the SMART / file-system signals that decide whether to scan the disk or image it first. See [Data recovery](#data-recovery). |
| Display | GPUs with driver and VRAM, monitors with manufacturer, serial, size and connection |
| Network | Active adapters with IP / gateway / DNS / DHCP lease, adapter table, mapped drives, shares |
| Network scan | An Advanced IP Scanner style LAN sweep: pings every address on the local subnet, resolves host names, reads MAC addresses via ARP, looks up the vendor from the OUI prefix and probes common TCP ports. Per-host blade opens it in a browser, connects with Remote Desktop or file shares, sends a wake-on-LAN packet, re-scans ports or copies its details. |
| Security | 14 baseline checks with a score: antivirus, firewall, BitLocker, Secure Boot, TPM, HVCI, UAC, RDP, auto-logon, guest / admin accounts, password policy, SMBv1, PowerShell 2.0, OS support, update recency |
| Compliance | 55 controls compared with the CIS Windows 11 Benchmark (Level 1), NIST SP 800-53 Rev. 5, NIST CSF 2.0 and the Microsoft Security Baseline: per-framework scores, pass / fail with current vs expected values, severity, manual checks, and a one-click fix for most gaps |
| Event log | Triage of the last 7 days: failed sign-ins (with logon type, source and decoded failure reason), account lockouts, new / deleted local accounts and Administrators membership changes, service installs (flagged when from user-writable folders or script hosts), Defender detections and protection changes, unexpected shutdowns and bugchecks, audit log clearing. Security log needs administrator rights. A **Crashes** card lists every blue screen with the driver that probably caused it (see [Crash analysis](#crash-analysis)). |
| Open ports | Every TCP listener and UDP socket via `GetExtendedTcpTable` / `GetExtendedUdpTable`, mapped to the owning process, its Authenticode signature and hosted Windows services, cross-referenced with the enabled inbound firewall rules on the active profile to give a "reachable / blocked / local only" verdict; risky services (RDP, SMB, WinRM, databases, VNC…) and unsigned programs that are reachable are flagged |
| Certificates | Machine and user stores (Personal, Root, AuthRoot, CA, Trusted Publishers): expired and expiring personal certificates, self-signed certificates, weak keys, and root CAs that are not in the Microsoft Trusted Root Program (the AuthRoot CTL is parsed from the registry cache) or that carry a private key on this device; known-bad roots (Superfish, eDellRoot…) |
| Persistence | Permanent WMI event subscriptions (filter, consumer and what it runs), scheduled tasks that look planted (script hosts, user-writable folders, hidden / encoded arguments, logon triggers), and the registry autorun hooks: Winlogon Shell / Userinit, AppInit_DLLs, Image File Execution Options debuggers, LSA security and notification packages; Microsoft Defender's exclusions (rated by risk), attack surface reduction rules and controlled folder access, from local settings and policy (see [Defender exclusions](#defender-exclusions)) |
| Browser extensions | Every extension in Edge, Chrome, Brave, Vivaldi, Opera and Firefox profiles (all readable users), with version, enabled state, store / sideloaded / policy origin, install date and the permissions it holds; broad permissions ("all websites", cookies, webRequest, nativeMessaging…) are explained in the blade |
| Windows Update | Update history (categorised), installed hotfixes, service and policy state |
| Scanners | Microsoft Defender status, quick / full / custom / offline scans, definition updates and threat history; the built-in Malicious Software Removal Tool; and a catalogue of vendor one-time scanners downloaded on demand into `%LocalAppData%\DeviceAdvisor\Scanners` and run with their documented switches. Scans run as cancellable background tasks in the Activity panel. See [Scanner catalogue](#scanner-catalogue). |
| Software | Desktop apps (64-bit, 32-bit, per-user) and Microsoft Store apps (names loaded from each package's resources through `SHLoadIndirectString`, one entry per package at its installed version), recent installs, publisher summary; when each was last used, and a "Not used recently" list of what has not run in 6 months, largest first (see [Software usage](#software-usage)); licenses and product keys for Office, Microsoft 365, SQL Server, VMware Workstation and WinRAR (see [Software licenses](#software-licenses)); on-demand vulnerability check of recognised applications against NVD (curated name → CPE catalogue of ~90 common apps, so no fuzzy matches; the public API allows one query every 6 s, set `NVD_API_KEY` for faster checks) |
| Users | Local accounts, group membership, last logon, profiles |
| Startup | Startup programs with Task Manager enabled / disabled state |
| Services | All services with state, startup type and account; automatic services not running |
| Peripherals | Devices with problems, audio, input, USB, Bluetooth, cameras, controllers, and the signed-driver inventory (export or uninstall third-party packages, look for driver updates) |
| Processes | Live snapshot with CPU sample, memory, owner, publisher and Authenticode signature; end task / process tree, change priority, open location, VirusTotal hash lookup, and "files locked by this process" (its open file handles, opened straight into **Force Delete**) |
| Scheduled tasks | Every Task Scheduler entry with state, last result, next run, account and action; run, stop, enable, disable, delete |
| Printers | Printers with driver, port, default and status |

Warnings and critical items from every section roll up into the Overview page and the
"Summary of findings" page of the PDF.

## Software usage

The Software page's **Last used** column comes from the three records Windows itself keeps of programs running. Nothing
is installed and nothing is changed; it is read once per scan.

| Record | What it holds | Needs |
| --- | --- | --- |
| Prefetch | `C:\Windows\Prefetch\*.pf`: one file per program with its full path, its last eight run times and a run count. Windows 10 and 11 compress them (a `MAM` header over Xpress Huffman), undone with `RtlDecompressBufferEx`; versions 17, 23, 26 and both layouts of 30 are parsed. Paths come as `\VOLUME{…-serial}\…` and are mapped to a drive letter by volume serial number. About 1,024 programs, least recently run dropped first, so the oldest entry is how far back "not seen" can honestly reach. | Administrator |
| Background Activity Moderator | `HKLM\SYSTEM\CurrentControlSet\Services\bam\State\UserSettings\<SID>`: per account, each program's `\Device\HarddiskVolumeN\…` path and the last time it ran. | Administrator |
| UserAssist | `HKCU\…\Explorer\UserAssist\{GUID}\Count`: ROT13-named counters of what was started from Start, the taskbar, the desktop or Explorer, with a run count and the last time. Names can be a path under a known-folder GUID, a shortcut (read through the shell's ShellLink object for its target), a Store app id, or a desktop app id such as `MSEdge` or `Microsoft.Office.OUTLOOK.EXE.15`, matched to the Start menu, desktop or pinned-taskbar shortcut that carries it. Other signed-in accounts are read too when elevated. | Anyone |

A record belongs to an application when its program is inside a folder that application's uninstall entry names (install
location, the display icon's folder, the uninstaller's folder or its parent when that is an `uninstall` subfolder), or, for a
Store app, inside any installed version of its package or under its app id. Folders that stand for many applications
(Program Files, Windows, ProgramData, any profile, its AppData and `AppData\Local\Programs`) and installer caches (the MSI
cache, the Package Cache, InstallShield's uninstall data) never count, and an uninstaller, setup program, updater or crash
handler running is not "use", unless it was started from the application's own shortcut (Squirrel apps launch through
their `Update.exe`).

| Last used | Means |
| --- | --- |
| a date | The newest record of any of its programs. |
| Not seen | It has programs, and none has a record. With Prefetch readable that means "not since at least" the oldest Prefetch entry, shown in the blade. Without it (a standard user) only shell launches are visible, so a tray or background program can look unused; such an application is never put on the "Not used recently" list. |
| — | Its folder holds nothing to start: a runtime, driver, library, codec or add-in. |
| blank | Not known: no folder is recorded, the folder is gone (a left-over uninstall entry), or no record could be read. |

The Disk Cleaner's optional **Prefetch data** rule deletes the first of these records, and its caution says so.

## Software licenses

The Software page's **Licenses and product keys** card lists licenses other than Windows' own, which stays on the
Operating system page.

| Source | What it gives |
| --- | --- |
| Windows licensing (`SoftwareLicensingProduct`, Office's application id `0ff1ce15-a989-479d-af46-f275c6370663`; `OfficeSoftwareProtectionProduct` for Office 2010 on Windows 7) | Every installed Office key, as its last five characters (all Windows keeps once a key is installed), with edition, channel (Retail, Volume KMS or MAK, OEM, Subscription), activation state, grace days and KMS server. This is what `ospp.vbs /dstatus` reads, without running a script. |
| Office registry (`HKLM\SOFTWARE\Microsoft\Office\<version>\Registration\{GUID}\DigitalProductId`, both views) | The full key of an MSI install: offset 52 up to Office 2010, 0x328 from Office 2013. When Windows licensing holds the same key's last five characters, the two become one row with the activation state. |
| Microsoft 365 license files (`%LocalAppData%\Microsoft\Office\Licenses`) | The signed license Office caches for the signed-in account (UTF-16 JSON, with the license in base64 JSON inside): product, type (subscription, trial), state, devices allowed, and how long the cached copy is good for. There is no key: the account is the license. Products the account licensing knows of with no cached file are listed as such. |
| SQL Server (`…\Microsoft SQL Server\<version>\Tools\Setup` and `MSSQLnn.<instance>\Setup`, `DigitalProductID`) | The full key: offset 0 from SQL Server 2012, 52 before. Express and Developer carry generic keys. |
| VMware Workstation (`…\VMware, Inc.\VMware Workstation\License.ws.*\Serial`) | The serial number, stored as text. |
| WinRAR (`rarreg.key` in the install folder or `%AppData%\WinRAR`) | Who it is registered to and the license type. The key block itself is not shown. |

Office's Click-to-Run installer adds a **grace** key (an edition ending `_Grace`) so the apps open before the real license
arrives. Windows licensing often reports it in "notification" state; it is shown as a placeholder, sorted last, and never
raised as a finding. A real Office key that is not activated is.

Every `DigitalProductId` goes through one decoder: 15 bytes holding a base-24 number over `BCDFGHJKMPQRTVWXY2346789`, with
bit 3 of the top byte marking the Windows 8 format, whose one N is placed by the first decoded digit. The Operating system
page's registry key uses it too. Before November 2026 that page decoded with a 25-letter alphabet (an extra N) and showed a
wrong key whenever the key had a letter after M or a digit in it.

Keys and serials are shown in full where the product stores them, as Belarc does, so treat reports as confidential. They
are never written to the diagnostics log (the self-test checks), and a blade's entity key in the log carries no part of one.
The scan history stores only their last five characters.
Products that encrypt their keys (Adobe, Visual Studio and most others) are not read.

## Defender exclusions

Malware often adds its own folder, or a script host, to Microsoft Defender's exclusion list so it is never scanned.
The Persistence page reads that list, the attack surface reduction (ASR) rules and controlled folder access, and
changes none of them: nothing in Device Advisor calls `Set-`, `Add-` or `Remove-MpPreference` or writes these keys.
To remove an exclusion, use Windows Security or the policy that set it.

| Source | What is read | Shown as |
| --- | --- | --- |
| `root\Microsoft\Windows\Defender` `MSFT_MpPreference` | Exclusion paths, extensions, processes and IP addresses, ASR rule ids and modes, ASR-only exclusions, controlled folder access state, allowed apps and protected folders | Local |
| `HKLM\SOFTWARE\Microsoft\Windows Defender\Exclusions\{Paths,Extensions,Processes,IpAddresses,TemporaryPaths}` and the local `Windows Defender Exploit Guard` keys | The same lists from the registry; `TemporaryPaths` are Defender's own short-lived exclusions | Local, Temporary |
| `HKLM\SOFTWARE\Policies\Microsoft\Windows Defender\Exclusions\…`, `…\Windows Defender Exploit Guard\ASR\Rules`, `…\ASR\ASROnlyExclusions`, `…\Controlled Folder Access` | Exclusions, ASR rules and controlled folder access set by Group Policy | Group Policy |
| `HKLM\SOFTWARE\Microsoft\PolicyManager\current\device\Defender` (and Defender's copy under `Policies\…\Policy Manager`) | The same settings from Intune or another MDM (`ExcludedPaths`, `AttackSurfaceReductionRules` as `guid=mode\|…`) | Intune / MDM |

An entry found in several places is one row with every source. Without administrator rights Windows hides the local
list (WMI answers `N/A: Must be an administrator to view exclusions` and the registry key is ACL-protected); the card
then says it is hidden, as Info, and never "no exclusions". Policy entries that are still readable are listed. If
Defender is in passive mode or another antivirus is active, the cards say so: exclusions then only affect Defender's
own periodic and EDR scans, and ASR rules and controlled folder access do not run.

Each exclusion is rated by one table of rules in `DefenderExclusionService.Rules`; the first rule of the highest risk
gives the reason shown in the table and the blade. Environment variables, quotes, forward slashes, `\\?\` and trailing
backslashes are normalized first, so `%TEMP%`, `"C:\Users\bob\AppData\Local\Temp\"` and `C:\Users\*\AppData` are rated
the same way.

| Risk | When |
| --- | --- |
| Critical | A whole drive (`C:\`, `C:\*`), every profile or a whole one, a whole Windows or Program Files folder; Temp, Downloads, AppData, the Public profile, the root of ProgramData or the Recycle Bin; a script host or LOLBin as a process (PowerShell, pwsh, cmd, wscript, cscript, mshta, rundll32, regsvr32, msbuild, installutil, certutil and more); an extension that runs code (`.exe`, `.dll`, `.ps1`, `.js`, `.vbs`, `.bat`, `.cmd`, `.scr`, `.hta`…) |
| Warning | A wildcard; a path that does not exist; a process added locally (not by policy) that is unsigned, in a user-writable folder, or only a bare file name; anything else inside a user profile; archives, disk images, macro documents and shortcuts as extensions; an allowed app for controlled folder access in a user-writable folder |
| Info | Everything else, including IP addresses and the same programs when set by policy |

An ASR-only exclusion is never worse than Warning, because the antivirus still scans it. ASR rules are listed by their
documented names (all 19 rules in Microsoft's ASR rules reference) with the mode in force (Not configured, Off, Block,
Audit, Warn), where it comes from, and a summary such as "8 of 19 rules in Block mode". Group Policy wins over Intune,
which wins over the local setting. A rule is a Warning only when policy turns it on and the local setting turns it off.

## Scan history and drift

Every completed scan, in the window or with `--export`, is saved to `%LocalAppData%\DeviceAdvisor\history` and compared
with the previous saved scan of the same PC. The result is the first section of the report, **Changes since last scan**:
a summary line ("Compared with the scan of 2026-11-10 14:32: 3 new, 1 removed, 2 changed"), then one card per category
that changed, each listing what is new, removed or changed with its before and after. A first scan, history turned off
and "nothing changed" are each said in words.

| Category | Matched by | Changed when |
| --- | --- | --- |
| Local administrators | Member name in the Administrators group | A local administrator account is enabled or disabled |
| Trusted root certificates | Thumbprint (one item across the Root and AuthRoot stores) | |
| Persistence | WMI subscription: namespace, filter and consumer · planted scheduled task: task path · registry hook: location and value name | What it runs, or the hook's value |
| Defender exclusions | Type, value (normalized the way the Persistence page does: variables, quotes, trailing slashes, case) and source, local or policy. Local exclusions are compared only when both scans could read them, which needs administrator rights; policy ones on their own otherwise | |
| Attack surface reduction | Rule GUID | The rule's mode |
| Listening ports | Protocol, port and program. Ports 49152 and up are one item per program, because Windows hands them out afresh at every start | It becomes reachable from the network, stops being, or moves on or off loopback |
| Startup programs | Location and entry name | The command, or enabled / disabled |
| Software | Name and publisher | The version |
| Services | Service name, without a per-user service's `_1a2b3c` suffix | The program it runs |

Nothing is matched by a PID, a time or a row's position. A category is compared only when both scans could read it, so a
section that failed once, or WMI subscriptions a standard user cannot read, never show as everything removed; the
summary says what was left out, and says so too when one scan ran as administrator and the other did not.

New administrators, persistence entries and startup programs are **Warning**, so they reach Findings, as are an
administrator account enabled again, a port that became reachable and a hook moved away from its Windows default. A new
root certificate is a Warning only when the Certificates page flags it (outside the Microsoft Trusted Root Program, a
private key on this PC, a known-bad root, or the program list could not be read); a program member, which is what
Windows' automatic root update adds, is Info. A new listening port is a Warning when it is bound to any address or a
network address, and Info when it is bound only to loopback (127.0.0.0/8, ::1). A new Defender exclusion is at least a
Warning and **Critical** when the Persistence page rates its risk Critical: an exclusion nobody added is the classic sign
of malware, and its blade opens the exclusion's own blade. An ASR rule moved from Block or Warn to Audit, Off or Not
configured is a Warning; other mode changes are Info. New software, other changes and every
removal are **Info**; a change's blade says why it got its level. Double-click a change for its
details and **Open in …**, which opens the live item's own blade to deal with it. After a management action re-collects
a section, the comparison follows: remove the new startup program and it drops off the list.

Each scan is two gzip files: `scan-<time>-<id>.report.json.gz`, the report in the JSON export format
(`deviceadvisor.report/1`, without the changes section), and `scan-<time>-<id>.snapshot.json.gz`
(`deviceadvisor.snapshot/1`), the identities and values that are compared. Comparing two saved snapshots works exactly
like comparing the live scan. **Product keys are never stored in full**: every key on the licenses card and the Operating
system page, and anything else shaped like a 25-character key, is cut to its last five characters
(`XXXXX-XXXXX-XXXXX-XXXXX-ABCDE`; other serials `…ABCDE`). The 30 newest scans are kept, within 100 MB; the newest is
always kept. **Scan history** on the summary card lists the saved scans, compares the page with any of them, turns
history off (`apps.json`, `history` → `enabled`; saved scans stay until deleted) and deletes them all, with a
confirmation. A `--screenshots` run compares but never saves.

## Crash analysis

The Event log page's **Crashes** card lists each blue screen (bugcheck) of the last year: its name and code, when it
happened, the driver that probably caused it, how sure that is, and where the record came from. Nothing is changed and
nothing is sent anywhere.

One crash is one finding, and the Crashes row is it. A crash in the last 30 days is Warning; it is Critical when crashes
repeat: 3 or more in 30 days, or the same probable driver twice in 30 days (the same bugcheck code twice when no driver
is named). Older crashes are Info. The bugcheck events the Crashes card covers (1001, and a Kernel-Power 41 carrying a
bugcheck code) stay in the Unexpected shutdowns table for context, as Info with "See Crashes for the cause". A 41 with
BugcheckCode 0 (power loss, a forced reset) and a 6008 dirty shutdown keep their own severity there and never become a
crash.

| Source | What it gives | Needs |
| --- | --- | --- |
| `C:\Windows\Minidump\*.dmp` (newest 50) | The full picture. A kernel small dump is not the user-mode MDMP format: it opens with a `PAGEDU64` (`PAGEDUMP` on 32-bit) DUMP_HEADER holding the code, the four parameters and the crash time, followed by a TRIAGE_DUMP header pointing at the loaded-driver list (name, base, size, link time), the string pool of driver names, the faulting thread's context and exception, and its stack. Only those pieces are read, each bounds-checked; a damaged file is reported, never trusted. | Administrator |
| `C:\Windows\MEMORY.DMP` | The header only (code, parameters, time). A full or kernel dump has no triage driver list. | Administrator |
| Event 1001 (WER-SystemErrorReporting, "BugCheck") | The code, the parameters, the dump's path and the report id, logged after the restart. | Anyone |
| Kernel-Power 41 | The code, when the restart followed a bugcheck (BugcheckCode 0 is a power loss or hard reset, not counted). | Anyone |
| WER `ReportArchive` / `ReportQueue` | Kernel reports by folder name (`Kernel_<code>_…`, `BlueScreen_…`) and, when readable, `Report.wer`. Live kernel reports (Windows recovered without restarting, such as `0x141` or `0x1CC`) are counted apart, not as crashes. | Anyone for the names |

One crash recorded in several places is one row that lists every source ("Minidump + Event 1001 + Kernel-Power 41"):
an event is matched to the dump it names, or to a crash with the same code and parameters shortly before it.

The probable cause is worked out without debugging symbols, and worded as "probably":

| How sure | Means |
| --- | --- |
| Named in the dump | The triage header's broken-driver field points at a driver. |
| Address match | A code address the bugcheck reports (the parameter Microsoft documents as the faulting instruction, for example parameter 4 of `0xD1` or parameter 2 of `0x1E`, `0x7E`, `0x3B`, `0x116`; then the exception address and the instruction pointer) lies inside a loaded driver. An address in the kernel itself is reported as the kernel, with a warning that the real culprit cannot be told from the dump. |
| On the stack (a lead) | The first driver other than the kernel (third-party before Microsoft) found on the crashing thread's stack. |
| Named in the WER report | No dump, but the report names a driver. |
| Hardware reported it | `0x124` WHEA and machine-check codes: not a driver. |
| Unknown | No dump readable, or no address falls in a driver. The card says why. |

The driver file is then found through its service's `ImagePath` (or `System32\drivers`) for its version, company and
link time ("the driver file has been replaced since the crash" when the dump's link time differs), and the device that
uses it through `Win32_PnPEntity.Service` and `Win32_PnPSignedDriver`. The bugcheck table holds 289 codes from
Microsoft's Bug Check Code Reference, with plain-English meanings for the common ones; any other code shows its hex.

**Find a newer driver** opens Driver Finder on All devices, filtered to that device, and opens its blade when the last
scan has it (otherwise it says to press Scan); for a hardware error it points at BIOS and firmware updates. **Open dump
folder** is disabled for a standard user with the reason, because Explorer would offer to change the folder's
permissions.

## Scanner catalogue

Each entry is downloaded from the vendor on demand into `%LocalAppData%\DeviceAdvisor\Scanners\<key>` and run
with the switches below; reports land in that scanner's `reports` folder (or the tool's own fixed log) and
`Open latest report` opens whichever file the run actually produced. Every scan is a cancellable background
task — cancelling kills the child process. Where a vendor offers no way to script something, the button is
still there but disabled, and its tooltip says exactly why rather than doing nothing. A run that was cancelled,
refused for want of administrator rights, or never started at all is always reported as a failure, even for the
scanners whose vendors document no exit codes.

| Scanner | Modes | Switches | Report |
| --- | --- | --- | --- |
| Malicious Software Removal Tool (built in) | Quick · Full detect-only · Full and remove | `/Q`, `/Q /F /N`, `/Q /F:Y` | `%windir%\debug\mrt.log`; return values decoded per KB891716 |
| Microsoft Safety Scanner | Quick · Full detect-only · Full and remove | `/Q`, `/Q /F /N`, `/Q /F:Y` | `%windir%\debug\msert.log`. Definitions expire after 10 days, so a fresh copy is downloaded automatically before a scan. Microsoft documents no exit codes, so the log is searched for `Threat Detected` — from the byte offset the log had before the run, since it is cumulative |
| Kaspersky Virus Removal Tool | Silent scan at severity 1 / 2 / 3 · Scan a folder | `-accepteula -silent -adinsilent -processlevel N -dontencrypt -details -d <reports>`, plus `-customonly -custom <dir>` for the folder scan | Reports and quarantine in `-d`. Kaspersky serves the file only to a browser, so the blade opens the vendor page and the folder to drop `KVRT.exe` into |
| Trellix Stinger | All local drives · Default locations | `--GO --SILENT [--ADL] --REPORTPATH=<reports>` | HTML report in `--REPORTPATH`, quarantine in `C:\Quarantine\Stinger`. Trellix does not publish the switch list (it is in Stinger's own Help menu), so the long-established set is used |
| Malwarebytes AdwCleaner | Scan · Scan incl. preinstalled · Scan and clean · Clear its data | `/eula /scan|/clean /noreboot [/preinstalled] /path <reports>`, `/eula /uninstall` | Logs and quarantine under `/path`. Unknown switches come back as exit 87, so the set above is verified |
| HitmanPro | Quick report-only · Full report-only · Full report-only without upload | `/quiet /noinstall /scanonly [/quick] [/noupload] /log=<file> /logtype=txt` | UTF-16 text report. `/quiet` accepts the licence agreement. Runs as a standard user; removal needs the trial licence activated in HitmanPro's own window, so that action is shown disabled with that reason |
| ESET Online Scanner | — | none | ESET publishes no command-line switches for the consumer scanner; the entry downloads and opens it, and the silent action is disabled with that explanation |
| Norton Power Eraser | — | none | Discontinued by Norton on 30 April 2026; the entry stays in the list to explain that, and everything is disabled |
| Emsisoft Emergency Kit | Update databases · Quick · Malware · Malware + quarantine · Deep system drive · Scan a folder | `a2cmd.exe /update`, `/quick`, `/malware`, `/f=<path>`, with `/pup /a /q=<dir> /l=<log>` | The ~320 MB download is a self-extracting archive and Emsisoft documents no silent extraction switch, so `Extract the kit` opens it beside the folder it belongs in; the modes light up once `a2cmd.exe` is there. Exit 0 = clean, 1 = infections |
| ClamAV | Update definitions · Scan system drive · Scan a folder | `freshclam --config-file= --datadir= --log=`, `clamscan -r --infected --database= --log=` | Latest Windows x64 release from GitHub. The only entry that does not need administrator rights. Exit codes decoded for both binaries |

Microsoft Defender itself is driven through `MpCmdRun.exe -Scan -ScanType 1|2|3` and `-SignatureUpdate`, with
`Start-MpWDOScan` for the offline scan and `Remove-MpThreat` for remediation.

## Data recovery

The Storage page carries a **Data recovery** card, and every action on it runs as a cancellable background task in
the Activity panel whose result opens the recovered files. The one rule the whole feature is built around: recovered
data is never written back to the volume it came from, because each written cluster can land on top of what is being
recovered. Device Advisor enforces that before a tool is started rather than letting the tool fail, and every action
that cannot run is shown disabled with the exact reason — not administrator, tool not installed, no second volume,
System Protection off, wrong file system.

| Route | What it gets back | How it is driven |
| --- | --- | --- |
| Recycle Bin | Anything deleted with `Delete` rather than `Shift+Delete` | Read straight from `<drive>\$Recycle.Bin\<SID>`: the `$I` record gives the original path, size and deletion time (both the Vista/8 fixed-path layout and the Windows 10/11 length-prefixed one), the `$R` file holds the content. Restoring moves `$R` back and drops `$I`, so it is instant however large the item is. Per-volume, and other accounts' items with administrator rights. |
| Previous versions | An earlier copy of a file or folder you still have | `Win32_ShadowCopy` lists them; browsing points a directory symbolic link at the copy's `\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\` device object (`mklink /d`), so Explorer and everything else can read it. Restoring copies a chosen path out with robocopy. `Win32_ShadowCopy.Create` takes a copy now, `Checkpoint-Computer` a restore point, `Enable-ComputerRestore` turns System Protection on and reserves 10%. Nothing here ever deletes a shadow copy. |
| Windows File Recovery | Files that are no longer in the Recycle Bin | Microsoft's `winfr`, installed free from the Store (`winget install --id 9N26S50LN705 --source msstore`). Regular mode walks the NTFS master file table; Extensive mode matches signatures and is the only mode that works on FAT, exFAT and ReFS or after a format — Regular mode is refused on those with that explanation. Filters go through `/n <path or pattern>`, signature groups through `/y:`. `/a` answers its console prompt. Output lands in the `Recovery_<date>_<time>` folder winfr creates on the destination. |
| PhotoRec | Content when the file system itself is gone | Downloaded on demand from `https://www.cgsecurity.org/testdisk-7.2.win64.zip` (verified to be a zip, extracted to `%LocalAppData%\DeviceAdvisor\Recovery\testdisk`) and driven with its `/cmd` scripting syntax: `photorec_win.exe /log /logname <log> /d <dest>\recup /cmd <device> partition_none,options,paranoid,fileopt,everything,enable,wholespace,search`, with `freespace` for unallocated space only and a `fileopt` list for documents and pictures. PhotoRec exits 0 even when it rejected the command line, so the verdict comes from its log. Results have no names or folders; they go into `recup.1`, `recup.2`… |
| TestDisk | A lost partition table or boot sector | Same download. CGSecurity publishes no scripting syntax for the write operations — each one is a decision taken after looking at what TestDisk found — so the action downloads it and opens its window with that warning, and makes no change itself. |
| Disk2vhd | An image to recover *from* instead of the disk | Sysinternals' `Disk2vhd.zip`, run as `disk2vhd64.exe -accepteula <drives> <file>.vhdx`. It is the one free imager with a documented unattended command line. It is a VSS image of allocated data, not a raw sector clone, so it preserves the live files but not the unallocated space deleted files live in — the blade says so. Writing the image onto the disk being imaged is refused, as is a destination without room for it. |
| System image | A bootable image of the critical volumes | `wbadmin start backup -backupTarget:<drive> -include:<system drive> -allCritical -vssCopy -quiet`, refused when the target is the system drive. |
| Health | Whether to scan the disk at all | SMART attributes decoded from `MSStorageDriver_FailurePredictData` (reallocated, pending and offline-uncorrectable sectors, reported uncorrectable errors, command timeouts, hours, temperature), `MSFT_StorageReliabilityCounter` for NVMe wear, `MSFT_PhysicalDisk` health, `fsutil dirty query` and the read-only `chkdsk /scan`. These roll up into one of three plain-English verdicts — **stop writing to this disk**, **image it first**, or **safe to scan** — shown on the recovery card and on the disk and volume blades. |

## Project layout

```
Installer/
  DeviceAdvisor.wxs          The MSI: package, upgrade rule, Settings > Apps entries, the exe, the shortcuts
  UI.wxs                     The dialog sequence (no licence page; desktop-shortcut box on the folder page)
  Package.en-us.wxl          The installer's own strings
  portable.txt               The marker (and read-me) shipped in the portable package
  build-release.ps1          Publish, MSI, portable zip, checksums into Release\<version>
  LICENSE-MS-RL.txt          The license UI.wxs stays under (it is adapted from WiX)
  extensions/                Optional local copy of WiX's UI and Util extension DLLs (not in the repository)
DeviceAdvisor/
  App.xaml(.cs)              Startup, CLI modes
  MainWindow.xaml(.cs)       Shell: top bar, navigation, page header, command bar, busy overlay
  Styles/Light.xaml, Dark.xaml  The two palettes (Dark.xaml also styles the stock controls); see theme.md
  Styles/Theme.xaml          Fluent / Intune control styles, all brushes as DynamicResource
  Controls/                  TableView (DataGrid wrapper with filter + value-aware sort), SelectableTable, ColumnMenu (the header sort/filter menu)
                             (checkboxes, tri-state header, collapsible groups, totals), converters
  Views/ExportDialog.xaml    Format and section picker for export
  ViewModels/                MainViewModel, page view models, MVVM helpers
  ViewModels/Apps/           App catalogue, the shared app page shell, one view model per app
  Services/Apps/             FileOps, RestorePoints, ActionLog, AppSettingsStore, VolumeCaches,
                             IFileEnumerator, the rule set loader and DiskCleanerService;
                             the file index (IndexNative, IndexTable, MftIndex, IndexStore,
                             NtfsMetadata, SearchQuery, FileIndexService, IndexFileEnumerator)
                             and DuplicateFinderService with its Hasher;
                             RegistryHealthService, RegistryTargets (the path parser and its guards)
                             and RegistryBackup (its seam onto the shared .reg export and restore);
                             UninstallerService, UninstallCommands and JobProcess (the Uninstaller)
  Services/Installer/        The Installer: CatalogStore (the embedded catalog, search, the Uninstaller matcher),
                             PackageInfo (manifest details), WingetClient (the module, the worker, the read-only guard)
                             and AutoUpdateManager (settings, the weekly task, the machine folder's permissions)
  Installer/Data/            Embedded catalog data: Browse.tsv, Details.zip, Catalog.txt (Featured) and client.zip
                             (Microsoft.WinGet.Client, net48 half only; its SHA-512 is checked at build time)
  Installer/Worker.ps1       The PowerShell worker the exe runs in Windows PowerShell 5.1
  Installer/tools/           BuildCatalog.py (rebuilds the catalog data from winget-pkgs) and Repack-WinGetClient.ps1
                             (not shipped)
  Rules/diskcleaner.json     Embedded Disk Cleaner rule data
  Models/ReportModels.cs     SystemProfile, ReportSection, InfoCard, InfoRow, InfoTable
  Services/ProfileCollector  Runs collectors in parallel, builds findings
  Services/PdfReportService  QuestPDF layout: cover, contents, essentials, findings, sections
  Services/HtmlReportService The same report as one self-contained web page
  Services/JsonReportService The report as JSON (schema deviceadvisor.report/1); ReportExport picks by extension
  Services/ScanHistory       Saves each scan (keys masked), lists, prunes and deletes them; builds the live comparison
  Services/DriftService      Snapshot identities per category, the diff, the "Changes since last scan" section
  ViewModels/ScanHistoryBlades  The change blade and the Scan history blade (with ChangesPageViewModel)
  Services/Collectors/       One collector per section (WMI, registry, COM, Win32)
  Services/DefenderExclusionService  Read-only Defender exclusions, ASR rules and controlled folder access, and the risk rules
  Services/Crashes/          Crash analysis: CrashDumpParser (kernel dump header and triage data), BugCheckTable,
                             CrashAnalysis (probable cause), CrashFallback (event 1001, Kernel-Power 41, WER), CrashService
```

Every collector produces the same generic model (cards of label / value rows plus tables),
so the WPF pages and the PDF renderer are both data-driven. Adding a section means adding
one collector and registering it in `ProfileCollector.Steps`.

## Notes

- Product keys and hardware identifiers are shown, as Belarc does; treat reports as confidential.
- The registry product key on Windows 8+ is often a generic placeholder; the OEM key from firmware is the real one.
- `--screenshots <dir>` is a development helper that renders every page to PNG and exits; add `--theme dark` for the dark set.
- `--selftest <report.md>` builds every blade the app can produce, checks that each entity type offers its
  expected management actions, dry-runs every uninstall/repair command, verifies the console targets and
  scanner download links, and executes the reversible actions (startup toggle round-trip on a throw-away
  HKCU entry, default-printer round-trip, a Defender scan of an empty folder, DNS flush, task cancellation,
  a certificate add / export / remove round trip in the user store, a browser-extension policy block round
  trip, a loopback listener check, an NVD query for a known-vulnerable 7-Zip version, PDF export). For data
  recovery it deletes a throw-away file of its own to the Recycle Bin, finds it again through the `$I` metadata,
  checks the original path, size, deletion time and account it reported, restores it and confirms the content is
  byte-identical and the record is gone; parses hand-built `$I` records of both on-disk versions; enumerates
  `Win32_ShadowCopy` and the volume GUIDs and prints the `mklink` command each copy would be mounted with; builds
  and inspects the winfr command line for all four modes and asserts that a destination on the source volume and
  Regular mode on a non-NTFS volume are both refused; builds every PhotoRec `/cmd` line and checks the token order;
  HEAD-checks the CGSecurity and Sysinternals downloads; decodes a synthetic SMART attribute table and checks the
  verdict it produces; and, with `DEVICEADVISOR_TEST_RECOVERY=1`, downloads PhotoRec, verifies the zip layout and
  carves a small disk image it creates in temp and deletes afterwards — never a real disk. For the apps it checks the
  whole rule set loads and that nothing that would lose a cookie, a password or a bookmark is Recommended; dry-runs
  every rule to a concrete path list and fails any location that neither resolves nor says why it does not apply;
  enumerates the `VolumeCaches` handlers and calls `GetSpaceUsed` on them (never `Purge`); seeds a temp tree with a
  sample for every method — files for each advanced mask, a real SQLite database shaped like a Chromium `History`, a
  fake `cache2`, jump lists, a zero-byte file — then scans it, cleans it to a backup, asserts the files are gone and
  the database rows deleted, restores the run from its manifest and asserts every file came back byte-identical;
  deletes a file of its own to the Recycle Bin through `FileOps` and finds, restores and verifies it; holds a database
  open from a child process and asserts the clean is refused rather than corrupting it; round-trips a scheduled task;
  dry-runs the `--clean` CLI; and asserts that every administrator-only rule states its reason when not elevated.
  It checks the diagnostic log too: today's file is beside the exe (or the header names the fallback), the session
  header is there, a WARN is on disk after a flush, verbose logging switches at run time, and blocking the UI thread
  for 4 s produces the watchdog's WARN followed by its "responsive again" line. It also saves a list and a flag to
  `apps.json`, drops the cache, reads them back from disk and removes them again.
  For software usage it checks ROT13 and the UserAssist counter layout, known-folder, shortcut and app-id resolution
  (stubbed, and the real ShellLink object on this PC's Start menu shortcuts), both version-30 Prefetch layouts and an
  Xpress Huffman round trip through `RtlCompressBuffer` and `RtlDecompressBufferEx` (a damaged file must be rejected),
  volume-path mapping, and the matching rules on synthetic applications (uninstallers and updaters ignored, shared
  folders refused, Store packages across versions, "not seen" with and without Prefetch); live, it reads every record it
  can and gives every installed application a verdict. Real Prefetch and BAM files are only covered when run elevated.
  For licenses it round-trips the product key decoder at offsets 52, 0x328 and 0 with Microsoft's published KMS client
  keys and a synthetic key whose N comes late, checks this PC's registry Windows key against the last five characters
  Windows licensing reports, maps Office edition and channel names, parses synthetic Microsoft 365 license files (active,
  lapsed trial, damaged) and a WinRAR registration file, merges a full key with its partial copy, reads the live licenses
  (naming full keys by length only) and searches the diagnostics log to make sure no full key reached it.
  For Defender exclusions it rates 58 synthetic entries (every rule in the table hit, plus `%TEMP%`, quoted, forward-slash,
  `C:\Users\*\AppData` and trailing-backslash variants, and the same program set locally and by policy), checks the 19 ASR
  GUIDs are unique and well-formed with names, resolves policy-versus-local ASR modes, checks that WMI's "must be an
  administrator" marker and an access-denied key are reported as hidden and never as "no exclusions", builds every
  blade and confirms none offers a change, and reads the live settings (hidden, as Info, when not elevated).
  For the Uninstaller it splits synthetic UninstallStrings (quoted, unquoted with spaces, bare names, scripts, an
  unterminated quote) and builds the MSI, quiet-mode, script and Store commands from them; checks the quick filters, the
  HKLM-needs-administrator rows and the blades on synthetic applications; then seeds a fake entry under
  `HKCU\…\Uninstall\DeviceAdvisor-SelfTest-<random>` with a fake install folder in temp and a fake
  `HKCU\Software\DeviceAdvisor-SelfTest\<random>` key, whose uninstaller is a `.cmd` the test writes (it deletes the main
  file and hands the entry's removal to a child process). It runs the real pipeline on that entry only — uninstall
  (asserting the job object waited for the child), leftover scan (certain, likely and "check first" matches, nothing
  outside the seed), removal through the backup rail, restore from the Restore Center byte for byte with the key merged
  back — plus "still installed", "cancelled", "failed" and a cancelled batch, and removes everything afterwards. No real
  program's uninstaller is ever started.
  For the Installer it runs in a test mode switched on inside the process for the whole run (never through
  environment variables, which an elevated process inherits from the user): WinGet read-only, the Task Scheduler
  skipped and auto-update in a temp folder; `--screenshots` uses the same mode. It checks the catalog was not read at start-up, its counts (20 categories, 16,653 rows, Featured 157 with
  145 resolving), that every ID passes the ID pattern and every manifest parses, the Top 50 and Show all lists, search,
  the module's checksum, extraction and clean-up, and that an install, update, repair or uninstall through the real
  module is refused before PowerShell starts. AppDeploy's eleven exit-code cases, the batch run and the language and
  scope pass-through run against a stand-in module the test writes. Live, it reads the inventory and searches online
  (read-only) and reports how many installed packages match an Uninstaller row. It round-trips `autoupdate.json`,
  picks candidates from a fake inventory, turns auto-update on and off with a stand-in exe, checks the task arguments,
  the machine folder's ACL on a temp folder (a junction is refused), the headless verbs, and builds the page and every
  blade in light and dark. Nothing is installed, removed or registered.
  For HTML and JSON export it checks the extension routing, parses the live JSON back and accounts for every section,
  card, field, table row and finding, honours a section subset, round-trips a hostile synthetic report (markup, quotes,
  emoji, control characters, duplicate and blank column names) exactly through JSON, confirms HTML encodes all of it,
  and confirms the page has balanced tags, one table per non-empty table and nothing it would load or run.
  For scan history it diffs two synthetic scans covering every category (new, removed, changed and unchanged rows,
  reversed tables, new PIDs, per-user service suffixes, dynamic ports, a program-member and a non-member root, a
  loopback and a 0.0.0.0 port, a Critical and an Info-risk new exclusion, hidden local exclusions on one side, an ASR
  rule from Block to Off) and checks each change and its severity; checks
  the live profile against itself, against its own saved copy and against a second collection; saves, lists, reloads,
  prunes (30 scans, the size cap, half-written files) and deletes scans in temp folders, confirming no full product key
  reaches the stored files; runs the first-scan, compared, history-off and management-action paths; exports the section
  to JSON, HTML and PDF; and points the live page at a seeded older scan for the blade checks. A `--selftest` process
  keeps its history in `%TEMP%\DeviceAdvisor-selftest-history-<pid>` (removed afterwards) and checks that nothing in the
  real history folder was written.
  For crash analysis it builds synthetic kernel dumps (64- and 32-bit: header, triage section, driver list, string pool,
  stack) and parses them back to the right code, parameters, time and drivers, reads them from a temp folder end to end,
  rejects truncated, corrupt, user-mode and random files (and 400 randomly damaged copies) without an exception, checks
  the address-range match and every cause rule, the bugcheck table, event 1001, Kernel-Power 41, WER folder names and
  Report.wer, how they merge into one crash, that a Kernel-Power 41 with code 0 makes no crash, the Warning / Critical
  rules (3 in 30 days, the same driver or code twice), that the real Event log page builder turns a covered bugcheck
  into one finding rather than two, the card, the blade and the Driver Finder link; the live scan reads real
  dumps only when elevated and skips with the reason otherwise.
  For Registry Health it runs the path parser over synthetic strings, one per guard. It seeds dead entries (a file-type
  handler, an App Path, an uninstall entry, a SharedDLL and one of every other category) and live or guarded decoys
  under `HKCU\Software\DeviceAdvisor-SelfTest\<random>`, then points the scanners at that key. They must find every dead
  entry and no decoy. It then fixes the safe set behind its `.reg` backups, with one entry changed after the scan and
  one outside the test key (both left alone), restores the run, and compares every value by type and raw bytes. It
  runs the `--registry-clean` dry run and `--yes` on a second seeded key. It scans the real registry read-only and
  asserts that no safe finding is inside Windows' own keys. It also checks that a machine-wide fix is refused, with
  its reason, for a standard user.
  For releases it checks that the assembly, the exe's file version and the reports carry one version, the title bar's
  short form, where the data goes for a portable copy (also on a read-only stick), the installed copy and a bare exe,
  and that downloaded scanners and scan history follow the data folder while shadow-copy mount points stay local.
  Admin-only actions are exercised only for their access-denied messaging, and a PDF layout failure is bisected down
  to the offending card. The report describes the PC it ran on (names, paths, installed software), so keep it private.

## License

Device Advisor is released under the [MIT License](LICENSE). `Installer/UI.wxs` is adapted from the WiX Toolset and
stays under the [Microsoft Reciprocal License](Installer/LICENSE-MS-RL.txt). The components bundled into the exe, and
their licenses, are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Belarc Advisor is a trademark of
Belarc, Inc.; Device Advisor is an independent project, not affiliated with or endorsed by Belarc.
