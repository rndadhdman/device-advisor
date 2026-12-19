<#
.SYNOPSIS
  Builds a Device Advisor release: the MSI installer, the portable package and their SHA-256 checksums.

.DESCRIPTION
  1. dotnet publish -c Release into a temporary folder (the same self-contained single-file exe that goes to Live).
  2. Checks that the exe's file version is the release version (from <Version> in DeviceAdvisor.csproj).
  3. Draws the installer's banner and side bitmaps from Assets\app.ico in the app's colours.
  4. Builds DeviceAdvisor-<version>-win-x64.msi with WiX Toolset v5 and runs Windows Installer's ICE validation.
  5. Builds DeviceAdvisor-<version>-setup-win-x64.exe, a WiX Burn bundle (Bundle.wxs) that carries the MSI and shows
     its own setup window (BundleTheme.xml / .wxl): install folder under Options, a desktop-shortcut checkbox, Launch.
  6. Zips DeviceAdvisor-<version>-portable-win-x64.zip: a "Device Advisor <version> Portable" folder holding the exe
     and portable.txt, which keeps the app's data in a Data folder beside it.
  7. Writes SHA256SUMS.txt.

  WiX 5.0.2 is run from the NuGet cache (%USERPROFILE%\.nuget\packages\wix\5.0.2) on whatever .NET runtime is installed
  (DOTNET_ROLL_FORWARD=Major, since the tool targets .NET 6). If the cache is missing, install the tool with:
  dotnet tool install wix --version 5.0.2 --tool-path <folder>, and pass -Wix <folder>\wix.exe.
  Its UI, Util and BootstrapperApplications extensions are taken from Installer\extensions when the DLLs are there (a
  local copy, not in the repository); otherwise the script runs `wix extension add -g` once, which downloads them from
  NuGet into %USERPROFILE%\.wix\extensions.

  The app exe, the MSI and the setup exe are not code-signed: Windows SmartScreen shows "Unknown publisher" until they
  are. (A signed setup exe would need its embedded engine signed too: wix burn detach / sign / reattach / sign.)

.EXAMPLE
  .\build-release.ps1
  # -> <repository parent>\Release\1.0.0\DeviceAdvisor-1.0.0-win-x64.msi, ...-portable-win-x64.zip, SHA256SUMS.txt
  .\build-release.ps1 -Output ..\out
  # -> ..\out\DeviceAdvisor-1.0.0-win-x64.msi, ...
#>
[CmdletBinding()]
param(
    # Where the release files go; defaults to <project root>\Release\<version>.
    [string]$Output,
    # wix.exe to use; defaults to the NuGet cache copy of WiX 5.0.2.
    [string]$Wix = (Join-Path $env:USERPROFILE ".nuget\packages\wix\5.0.2\tools\net6.0\any\wix.exe"),
    # Skip Windows Installer's ICE validation (it needs the Windows Installer service).
    [switch]$NoValidate,
    # Replace files already in the output folder.
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
$source = Split-Path -Parent $here
$root = Split-Path -Parent $source
$project = Join-Path $source "DeviceAdvisor\DeviceAdvisor.csproj"
$icon = Join-Path $source "DeviceAdvisor\Assets\app.ico"

function Invoke-Native([string]$what, [scriptblock]$command) {
    & $command
    if ($LASTEXITCODE -ne 0) { throw "$what failed (exit $LASTEXITCODE)" }
}

$version = ([xml](Get-Content $project)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "<Version> in DeviceAdvisor.csproj must look like 1.2.3 (found '$version')" }
$numeric = "$version.0"
$parts = $version.Split('.') | ForEach-Object { [int]$_ }
if ($parts[0] -gt 255 -or $parts[1] -gt 255 -or $parts[2] -gt 65535) { throw "MSI versions are limited to 255.255.65535 ($version)" }
if (-not (Test-Path $Wix)) { throw "WiX not found at $Wix. See the help at the top of this script." }

if (-not $Output) { $Output = Join-Path $root "Release\$version" }
New-Item -ItemType Directory -Force $Output | Out-Null
$out = (Resolve-Path $Output).Path
$msi = Join-Path $out "DeviceAdvisor-$version-win-x64.msi"
$setup = Join-Path $out "DeviceAdvisor-$version-setup-win-x64.exe"
$zip = Join-Path $out "DeviceAdvisor-$version-portable-win-x64.zip"
foreach ($f in $msi, $setup, $zip) { if ((Test-Path $f) -and -not $Force) { throw "$f already exists (pass -Force to replace it)" } }

$work = Join-Path ([IO.Path]::GetTempPath()) ("deviceadvisor-release-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force $work | Out-Null
try {
    # 1. Publish.
    Write-Host "Publishing Device Advisor $version (Release, self-contained, single file)" -ForegroundColor Cyan
    $publish = Join-Path $work "publish"
    Invoke-Native "dotnet publish" { dotnet publish $project -c Release -o $publish --nologo -v quiet }
    $exe = Join-Path $publish "DeviceAdvisor.exe"
    $extra = Get-ChildItem $publish -File | Where-Object Name -ne "DeviceAdvisor.exe"
    if ($extra) { throw "The publish folder should hold only DeviceAdvisor.exe, but also has: $($extra.Name -join ', ')" }

    # 2. Version check.
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    $fileVersion = "$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart)"
    if ($fileVersion -ne $version) { throw "DeviceAdvisor.exe has file version $fileVersion, expected $version" }

    # 3. Installer bitmaps: the side panel of the Welcome and Finish pages (493 x 312) and the banner (493 x 58).
    Add-Type -AssemblyName System.Drawing
    $ink = [Drawing.Color]::FromArgb(0x1B, 0x1A, 0x19)
    $accent = [Drawing.Color]::FromArgb(0x00, 0x78, 0xD4)
    # The icon's frames are PNG-compressed, which System.Drawing.Icon.ToBitmap cannot read on .NET Framework, so the
    # largest frame's PNG is taken straight out of the .ico.
    $ico = [IO.File]::ReadAllBytes($icon)
    $best = $null
    for ($i = 0; $i -lt [BitConverter]::ToUInt16($ico, 4); $i++) {
        $entry = 6 + 16 * $i
        $w = if ($ico[$entry] -eq 0) { 256 } else { $ico[$entry] }
        if (-not $best -or $w -gt $best.Width) { $best = @{ Width = $w; Size = [BitConverter]::ToUInt32($ico, $entry + 8); Offset = [BitConverter]::ToUInt32($ico, $entry + 12) } }
    }
    $big = New-Object Drawing.Bitmap((New-Object IO.MemoryStream(, $ico[$best.Offset..($best.Offset + $best.Size - 1)])))

    $dialog = New-Object Drawing.Bitmap 493, 312
    $g = [Drawing.Graphics]::FromImage($dialog)
    $g.SmoothingMode = "AntiAlias"; $g.InterpolationMode = "HighQualityBicubic"; $g.TextRenderingHint = "AntiAliasGridFit"
    $g.Clear([Drawing.Color]::White)
    $g.FillRectangle((New-Object Drawing.SolidBrush $ink), 0, 0, 164, 312)
    $g.FillRectangle((New-Object Drawing.SolidBrush $accent), 0, 308, 164, 4)
    $g.DrawImage($big, 34, 70, 96, 96)
    $font = New-Object Drawing.Font("Segoe UI Semibold", 13)
    $small = New-Object Drawing.Font("Segoe UI", 9)
    $center = New-Object Drawing.StringFormat; $center.Alignment = "Center"
    $g.DrawString("Device Advisor", $font, [Drawing.Brushes]::White, (New-Object Drawing.RectangleF(0, 184, 164, 30)), $center)
    $g.DrawString("Version $version", $small, (New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(0xC8, 0xC6, 0xC4))), (New-Object Drawing.RectangleF(0, 212, 164, 20)), $center)
    $g.Dispose()
    $dialogBmp = Join-Path $work "dialog.bmp"
    $dialog.Save($dialogBmp, [Drawing.Imaging.ImageFormat]::Bmp)

    $banner = New-Object Drawing.Bitmap 493, 58
    $g = [Drawing.Graphics]::FromImage($banner)
    $g.SmoothingMode = "AntiAlias"; $g.InterpolationMode = "HighQualityBicubic"
    $g.Clear([Drawing.Color]::White)
    $g.DrawImage($big, 437, 9, 40, 40)
    $g.Dispose()
    $bannerBmp = Join-Path $work "banner.bmp"
    $banner.Save($bannerBmp, [Drawing.Imaging.ImageFormat]::Bmp)

    # The setup exe's pictures: the side panel of its first, last and modify pages (165 x 400) and the 64 x 64 logo on
    # the others, drawn like the MSI's side panel.
    $side = New-Object Drawing.Bitmap 165, 400
    $g = [Drawing.Graphics]::FromImage($side)
    $g.SmoothingMode = "AntiAlias"; $g.InterpolationMode = "HighQualityBicubic"; $g.TextRenderingHint = "AntiAliasGridFit"
    $g.Clear($ink)
    $g.FillRectangle((New-Object Drawing.SolidBrush $accent), 0, 396, 165, 4)
    $g.DrawImage($big, 34, 90, 96, 96)
    $g.DrawString("Device Advisor", $font, [Drawing.Brushes]::White, (New-Object Drawing.RectangleF(0, 204, 165, 30)), $center)
    $g.DrawString("Version $version", $small, (New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(0xC8, 0xC6, 0xC4))), (New-Object Drawing.RectangleF(0, 232, 165, 20)), $center)
    $g.Dispose()
    $logoSidePng = Join-Path $work "logoside.png"
    $side.Save($logoSidePng, [Drawing.Imaging.ImageFormat]::Png)

    $logo = New-Object Drawing.Bitmap 64, 64
    $g = [Drawing.Graphics]::FromImage($logo)
    $g.SmoothingMode = "AntiAlias"; $g.InterpolationMode = "HighQualityBicubic"
    $g.Clear([Drawing.Color]::White)
    $g.DrawImage($big, 0, 0, 64, 64)
    $g.Dispose()
    $logoPng = Join-Path $work "logo.png"
    $logo.Save($logoPng, [Drawing.Imaging.ImageFormat]::Png)

    # 4. MSI.
    Write-Host "Building $msi (MSI version $numeric)" -ForegroundColor Cyan
    $env:DOTNET_ROLL_FORWARD = "Major"
    function Get-WixExtension([string]$name) {
        $local = Join-Path $here "extensions\$name.dll"
        if (Test-Path $local) { return "-ext", $local }
        $cached = Join-Path $env:USERPROFILE ".wix\extensions\$name\5.0.2"
        if (-not (Test-Path $cached)) { Invoke-Native "wix extension add $name" { & $Wix extension add -g "$name/5.0.2" | Out-Host } }
        return "-ext", "$name/5.0.2"
    }
    $extensions = (Get-WixExtension "WixToolset.UI.wixext") + (Get-WixExtension "WixToolset.Util.wixext")
    $wixArgs = @(
        "build", (Join-Path $here "DeviceAdvisor.wxs"), (Join-Path $here "UI.wxs"),
        "-arch", "x64") + $extensions + @(
        "-culture", "en-US", "-loc", (Join-Path $here "Package.en-us.wxl"),
        "-d", "ExeFile=$exe",
        "-d", "IconFile=$icon",
        "-d", "Version=$numeric",
        "-d", "BannerBmp=$bannerBmp",
        "-d", "DialogBmp=$dialogBmp",
        "-intermediatefolder", (Join-Path $work "obj"),
        "-pdbtype", "none",
        "-wx",
        "-o", $msi
    )
    Invoke-Native "wix build" { & $Wix @wixArgs }
    if (-not $NoValidate) { Invoke-Native "wix msi validate" { & $Wix msi validate -wx $msi } }

    # 5. Setup exe (Burn bundle around the MSI).
    Write-Host "Building $setup (bundle version $numeric)" -ForegroundColor Cyan
    $bundleArgs = @(
        "build", (Join-Path $here "Bundle.wxs"),
        "-arch", "x64") + (Get-WixExtension "WixToolset.BootstrapperApplications.wixext") + @(
        "-d", "MsiFile=$msi",
        "-d", "IconFile=$icon",
        "-d", "Version=$numeric",
        "-d", "LogoFile=$logoPng",
        "-d", "LogoSideFile=$logoSidePng",
        "-bindpath", $here,
        "-intermediatefolder", (Join-Path $work "obj-bundle"),
        "-pdbtype", "none",
        "-wx",
        "-o", $setup
    )
    Invoke-Native "wix build (bundle)" { & $Wix @bundleArgs }

    # 6. Portable package.
    Write-Host "Building $zip" -ForegroundColor Cyan
    $folderName = "Device Advisor $version Portable"
    $stage = Join-Path $work "portable\$folderName"
    New-Item -ItemType Directory -Force $stage | Out-Null
    Copy-Item $exe $stage
    Copy-Item (Join-Path $here "portable.txt") $stage
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $work "portable\$folderName") -DestinationPath $zip -CompressionLevel Optimal

    # 7. Checksums.
    $sums = Get-ChildItem $out -File | Where-Object { $_.Extension -in ".msi", ".exe", ".zip" } | Sort-Object Name | ForEach-Object {
        "{0} *{1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
    }
    [IO.File]::WriteAllLines((Join-Path $out "SHA256SUMS.txt"), [string[]]$sums)
} finally {
    Remove-Item Env:\DOTNET_ROLL_FORWARD -ErrorAction SilentlyContinue
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

Get-ChildItem $out -File | ForEach-Object { Write-Host ("{0,-46} {1,8:n1} MB" -f $_.Name, ($_.Length / 1MB)) -ForegroundColor Green }
$global:LASTEXITCODE = 0
exit 0
