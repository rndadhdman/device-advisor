# Device Advisor Installer worker (ported from AppDeploy). Runs in Windows PowerShell 5.1 with the
# Microsoft.WinGet.Client module the exe extracted beside it, in a temp folder only the current identity can open.
# Inputs come in environment variables:
#   DEVICEADVISOR_WINGET_MODULE  folder holding Microsoft.WinGet.Client.psd1
#   DEVICEADVISOR_WINGET_ACTION  inventory | search | detect | install | update | repair | uninstall | update-batch
#   DEVICEADVISOR_WINGET_VALUE   package ID (search: the query; update-batch: IDs separated by ;)
#   DEVICEADVISOR_WINGET_LOCALE  optional, install and update only
#   DEVICEADVISOR_WINGET_SCOPE   optional User or System, install and update only (SYSTEM always uses System)
# Exit codes: 0 done, 1 detect found nothing, 3 failure, 3010 done and a restart is needed. (2, bad arguments, is
# returned by the exe before this script runs.) The last stdout line "##DA-RESULT|kind|detail" says which kind of done.
$ErrorActionPreference = 'Stop'
try {
    # Everything that can fail is inside the try, so any early error still exits 3.
    $ProgressPreference = 'SilentlyContinue'
    [Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
    function Write-Result([string]$kind, [string]$detail) { [Console]::WriteLine('##DA-RESULT|' + $kind + '|' + ($detail -replace '[\r\n|]', ' ')) }
    $moduleBase = $env:DEVICEADVISOR_WINGET_MODULE
    Import-Module (Join-Path $moduleBase 'Microsoft.WinGet.Client.psd1') -ErrorAction Stop
    # Every WinGet command must come from the module that was just imported, never from one installed on the PC.
    foreach ($name in 'Get-WinGetPackage', 'Find-WinGetPackage', 'Install-WinGetPackage', 'Update-WinGetPackage', 'Repair-WinGetPackage', 'Uninstall-WinGetPackage') {
        $cmd = Get-Command $name -ErrorAction SilentlyContinue
        if ($cmd -and $cmd.Module -and ($cmd.Module.ModuleBase.TrimEnd('\') -ne $moduleBase.TrimEnd('\'))) { throw "$name resolves to $($cmd.Module.ModuleBase), not the embedded module." }
    }
    $action = $env:DEVICEADVISOR_WINGET_ACTION
    $value = $env:DEVICEADVISOR_WINGET_VALUE
    $isSystem = [Security.Principal.WindowsIdentity]::GetCurrent().IsSystem
    if ($action -eq 'inventory') {
        Get-WinGetPackage -Source winget | ForEach-Object {
            $available = ''
            if ($_.IsUpdateAvailable -and $_.AvailableVersions) { $available = @($_.AvailableVersions)[0] }
            [Console]::WriteLine(("{0}`t{1}`t{2}`t{3}`t{4}`t{5}" -f $_.Id, ($_.Name -replace '[\t\r\n]', ' '), $_.InstalledVersion, $available, [int][bool]$_.IsUpdateAvailable, $_.Source))
        }
        Write-Result 'ok' ''
        exit 0
    }
    if ($action -eq 'update-batch') {
        $reboot = $false
        $failures = @()
        $opts = @{Mode = 'Silent'; Confirm = $false}
        if ($isSystem) { $opts.Scope = 'System' }
        # One package failing (or throwing) never stops the others; the failures are reported together at the end.
        foreach ($pkgId in ($value -split ';' | Where-Object { $_ })) {
            try {
                $res = Update-WinGetPackage -Id $pkgId -Source winget -MatchOption Equals @opts
                if ($res -and $res.Status -eq 'Ok') {
                    [Console]::WriteLine("update $pkgId succeeded.")
                    if ($res.RebootRequired) { $reboot = $true }
                } else {
                    $failures += "$pkgId ($($res.Status) $($res.ExtendedErrorCode) installer=$($res.InstallerErrorCode))"
                }
            } catch {
                $failures += "$pkgId ($($_.Exception.Message))"
            }
        }
        if ($failures.Count) { throw ("Failed updating: " + ($failures -join ', ')) }
        if ($reboot) { Write-Result 'reboot' ''; exit 3010 }
        Write-Result 'ok' ''
        exit 0
    }
    if ($action -eq 'search') {
        Find-WinGetPackage -Query $value -Source winget -Count 200 | ForEach-Object {
            [Console]::WriteLine(("{0}`t{1}`t{2}" -f $_.Id, ($_.Name -replace '[\t\r\n]', ' '), $_.Version))
        }
        Write-Result 'ok' ''
        exit 0
    }
    $exact = @{Id = $value; Source = 'winget'; MatchOption = 'Equals'}
    $installed = @(Get-WinGetPackage @exact)
    if ($installed.Count -gt 1) { throw "Multiple installed packages match $value." }
    if ($action -eq 'detect') {
        if (!$installed.Count) { exit 1 }
        [Console]::WriteLine("$value installed ($($installed[0].InstalledVersion))")
        Write-Result 'ok' $installed[0].InstalledVersion
        exit 0
    }
    if ($action -eq 'install' -and $installed.Count) { [Console]::WriteLine("$value already installed."); Write-Result 'already-installed' $installed[0].InstalledVersion; exit 0 }
    if ($action -eq 'uninstall' -and !$installed.Count) { [Console]::WriteLine("$value already absent."); Write-Result 'already-absent' ''; exit 0 }
    if ($action -eq 'update') {
        if (!$installed.Count) { throw "$value is not installed." }
        if (!$installed[0].IsUpdateAvailable) { [Console]::WriteLine("No available update for $value."); Write-Result 'no-update' $installed[0].InstalledVersion; exit 0 }
    }
    if ($action -eq 'repair' -and !$installed.Count) { throw "$value is not installed." }
    $options = @{Mode = 'Silent'; Confirm = $false}
    if ($env:DEVICEADVISOR_WINGET_LOCALE -and $action -in 'install', 'update') { $options.Locale = $env:DEVICEADVISOR_WINGET_LOCALE }
    if ($action -in 'install', 'update') {
        if ($isSystem) { $options.Scope = 'System' }
        elseif ($env:DEVICEADVISOR_WINGET_SCOPE -in 'User', 'System') { $options.Scope = $env:DEVICEADVISOR_WINGET_SCOPE }
    }
    switch ($action) {
        install { $result = Install-WinGetPackage @exact @options }
        update { $result = Update-WinGetPackage @exact @options }
        repair { $result = Repair-WinGetPackage @exact @options }
        uninstall { $result = Uninstall-WinGetPackage @exact @options }
        default { throw "Unknown action." }
    }
    if (!$result -or $result.Status -ne 'Ok') {
        throw "$action $value failed: $($result.Status) $($result.ExtendedErrorCode) installer=$($result.InstallerErrorCode) uninstaller=$($result.UninstallerErrorCode)"
    }
    [Console]::WriteLine("$action $value succeeded.")
    if ($result.RebootRequired) { Write-Result 'reboot' ''; exit 3010 }
    Write-Result 'ok' ''
    exit 0
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 3
}
