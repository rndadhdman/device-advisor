<#
  Tooling, not shipped. Repacks the Microsoft.WinGet.Client 1.29.380 NuGet package (AppDeploy's vendor\client.zip)
  down to the Windows PowerShell half the Installer uses: net48/**, Microsoft.WinGet.Client.psd1, Format.ps1xml and
  NOTICE.txt. The original's SHA-512 is checked first, every kept entry is compared byte for byte afterwards, and the
  repack's own SHA-512 is printed: put it in WinGetClientSha512 in DeviceAdvisor.csproj and in WingetClient.cs.
  Usage: pwsh -File Repack-WinGetClient.ps1 -Source <client.zip> -Target ..\Data\client.zip
#>
param($Source, $Target)
Add-Type -AssemblyName System.IO.Compression
$expected = 'izTpPq4Il9f7HlB4cmpwkkcu2+2q+2ZLcSnPYR2Joxqap1mwgTXHZE3xcQyMfxM3Pz5B8ftpl4qaTH5iG58PIA=='
$sha = [Security.Cryptography.SHA512]::Create()
$actual = [Convert]::ToBase64String($sha.ComputeHash([IO.File]::ReadAllBytes($Source)))
if ($actual -cne $expected) { throw "original checksum mismatch: $actual" }
$in = [IO.Compression.ZipFile]::OpenRead($Source)
$keep = $in.Entries | Where-Object { $n = $_.FullName.Replace('\','/'); ($n.StartsWith('net48/') -and -not $n.EndsWith('/')) -or $n -in 'Microsoft.WinGet.Client.psd1','Format.ps1xml','NOTICE.txt' } | Sort-Object { $_.FullName.Replace('\','/') } -Culture ([Globalization.CultureInfo]::InvariantCulture)
if (Test-Path $Target) { Remove-Item $Target }
$fs = [IO.File]::Open($Target, 'CreateNew')
$out = New-Object IO.Compression.ZipArchive($fs, [IO.Compression.ZipArchiveMode]::Create)
$stamp = [DateTimeOffset]::new(2026,12,3,0,0,0,[TimeSpan]::Zero)
foreach ($e in $keep) {
  $ne = $out.CreateEntry($e.FullName.Replace('\','/'), [IO.Compression.CompressionLevel]::Optimal)
  $ne.LastWriteTime = $stamp
  $r = $e.Open(); $w = $ne.Open(); $r.CopyTo($w); $w.Dispose(); $r.Dispose()
}
$out.Dispose(); $fs.Dispose()
# verify byte for byte
$chk = [IO.Compression.ZipFile]::OpenRead($Target)
$i = 0
foreach ($e in $keep) {
  $c = $chk.GetEntry($e.FullName.Replace('\','/'))
  $a = New-Object IO.MemoryStream; $b = New-Object IO.MemoryStream
  $s1=$e.Open(); $s1.CopyTo($a); $s1.Dispose(); $s2=$c.Open(); $s2.CopyTo($b); $s2.Dispose()
  if (-not [Linq.Enumerable]::SequenceEqual([byte[]]$a.ToArray(), [byte[]]$b.ToArray())) { throw "mismatch $($e.FullName)" }
  $i++
}
"entries kept: $i of $($in.Entries.Count); in repack: $($chk.Entries.Count)"
$chk.Dispose(); $in.Dispose()
"size: " + (Get-Item $Target).Length
"sha512: " + [Convert]::ToBase64String($sha.ComputeHash([IO.File]::ReadAllBytes($Target)))
