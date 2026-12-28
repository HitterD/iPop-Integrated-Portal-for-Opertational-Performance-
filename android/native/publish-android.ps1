#Requires -Version 7.0
<#
Publishes a signed Android release to the folder the API reads (release.json) and the Web host serves (ipop-<code>.apk).
Contract: see "Publish & channels" in README.md. Nothing here touches the NAS, the cluster or prod: -OutDir is a stage
folder; copying it to /data/android (PVC) is a separate operator step.

  .\publish-android.ps1 -ApkPath app-release.apk -KeyPath D:\secure\manifest-signing.key.pem -Notes 'Fix X'   # pilot
  .\publish-android.ps1 -Release -KeyPath ...                                                                   # pilot -> stable
  Add -WhatIf to validate and sign without writing anything.

Pilot publish changes ONLY the pilot entry. -Release (or -Channel stable) also rewrites latest.json + ipop.apk, the
legacy files that apps <= 2.1.0 read. release.json is always the last file written (tmp file + atomic rename).
#>
[CmdletBinding(SupportsShouldProcess)]
param(
  [string]$ApkPath,
  [ValidateSet('pilot', 'stable')][string]$Channel = 'pilot',
  [switch]$Release,
  [switch]$Mandatory,
  [ValidateRange(0, 999999999)][int]$MinSupported = 0,
  [string[]]$Notes = @(),
  [Parameter(Mandatory)][string]$KeyPath,
  # Test hook only. Normal use: the passphrase is read from Windows Credential Manager (-CredentialTarget), else prompted.
  [securestring]$KeyPassphrase,
  [string]$CredentialTarget = 'orca-bigis-android-manifest-key',
  [string]$OutDir = 'C:/ipop-ops/android',
  # SHA-256 of the APK signing certificate (published in README / assetlinks.json); or env IPOP_ANDROID_CERT_SHA256.
  [string]$ExpectedCertSha256 = $env:IPOP_ANDROID_CERT_SHA256,
  # Build-tools; default: newest under ANDROID_HOME / ANDROID_SDK_ROOT / sdk.dir of android/native/local.properties.
  [string]$Apksigner,
  [string]$Aapt2,
  [ValidateRange(1, 3650)][int]$ExpiresInDays = 365
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PackageName = 'id.co.santos.ipop'
$utf8 = [Text.UTF8Encoding]::new($false)

function Assert-OutsideRepo([string]$Path) {
  $dir = [IO.Path]::GetFullPath($Path)
  while ($dir) {
    if (Test-Path -LiteralPath (Join-Path $dir '.git')) { throw "Refusing: '$Path' is inside a git checkout ($dir). The signing key must live outside any repo." }
    $parent = [IO.Path]::GetDirectoryName($dir)
    if ($parent -eq $dir) { break }
    $dir = $parent
  }
}
function Find-BuildTool([string]$Explicit, [string]$Name) {
  if ($Explicit) { return $Explicit }
  $roots = @($env:ANDROID_HOME, $env:ANDROID_SDK_ROOT)
  $props = Join-Path $PSScriptRoot 'local.properties'
  if (Test-Path -LiteralPath $props) {
    $line = Get-Content -LiteralPath $props | Where-Object { $_ -match '^sdk\.dir=' } | Select-Object -First 1
    if ($line) { $roots += ($line -replace '^sdk\.dir=', '' -replace '\\:', ':' -replace '\\\\', '\') }
  }
  $file = if ($IsWindows) { @{ apksigner = 'apksigner.bat'; aapt2 = 'aapt2.exe' }[$Name] } else { $Name }
  foreach ($root in $roots | Where-Object { $_ }) {
    $dir = Join-Path $root 'build-tools'
    if (-not (Test-Path -LiteralPath $dir)) { continue }
    foreach ($v in Get-ChildItem -LiteralPath $dir -Directory | Sort-Object { try { [version]($_.Name -replace '-.*$', '') } catch { [version]'0.0' } } -Descending) {
      $candidate = Join-Path $v.FullName $file
      if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
  }
  throw "Cannot find $Name. Pass -$((Get-Culture).TextInfo.ToTitleCase($Name)) or set ANDROID_HOME."
}
function Json-Str([string]$s) {
  # ASCII-only JSON string: the signed bytes never depend on a console/encoding setting.
  $sb = [Text.StringBuilder]::new('"')
  foreach ($c in $s.ToCharArray()) {
    switch ($c) {
      '"' { $null = $sb.Append('\"') } '\' { $null = $sb.Append('\\') }
      default { if ([int]$c -lt 0x20 -or [int]$c -gt 0x7e) { $null = $sb.Append('\u').Append(([int]$c).ToString('x4', [Globalization.CultureInfo]::InvariantCulture)) } else { $null = $sb.Append($c) } }
    }
  }
  return $sb.Append('"').ToString()
}
function New-Payload($m) {
  # Canonical: fixed field order, no whitespace. The signature covers exactly these bytes; the app never re-serializes.
  $notes = ($m.notes | ForEach-Object { Json-Str $_ }) -join ','
  '{"package":' + (Json-Str $PackageName) + ',"channel":' + (Json-Str $m.channel) + ',"versionCode":' + $m.versionCode +
  ',"versionName":' + (Json-Str $m.versionName) + ',"sha256":' + (Json-Str $m.sha256) + ',"sizeBytes":' + $m.sizeBytes +
  ',"url":' + (Json-Str "/download/android/ipop-$($m.versionCode).apk") + ',"mandatory":' + $(if ($m.mandatory) { 'true' } else { 'false' }) +
  ',"minSupported":' + $m.minSupported + ',"notes":[' + $notes + '],"signedAt":' + (Json-Str $m.signedAt) + ',"expiresAt":' + (Json-Str $m.expiresAt) + '}'
}
function Sign-Payload([string]$Payload) {
  $bytes = $utf8.GetBytes($Payload)
  $der = [Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence
  $sig = $script:ec.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256, $der)
  if (-not $script:ec.VerifyData($bytes, $sig, [Security.Cryptography.HashAlgorithmName]::SHA256, $der)) { throw 'Self-check of the new signature failed.' }
  return @{ payload = $Payload; sig = [Convert]::ToBase64String($sig) }
}
function Test-Signed($entry) {
  $der = [Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence
  try { return $script:ec.VerifyData($utf8.GetBytes($entry.payload), [Convert]::FromBase64String($entry.sig), [Security.Cryptography.HashAlgorithmName]::SHA256, $der) } catch { return $false }
}
function Assert-ApkCert([string]$Apk) {
  $global:LASTEXITCODE = 0
  $out = & $Apksigner verify --print-certs $Apk 2>&1 | ForEach-Object { "$_" }
  if ($LASTEXITCODE -ne 0) { throw "apksigner verify failed for $Apk" }
  $digests = @($out | ForEach-Object { if ($_ -match 'certificate SHA-256 digest:\s*([0-9A-Fa-f]{64})') { $Matches[1].ToLowerInvariant() } })
  if ($digests.Count -eq 0) { throw 'apksigner printed no certificate digest.' }
  foreach ($d in $digests) { if ($d -ne $expectedCert) { throw "APK signing certificate does not match the expected one (got $d)." } }
}
function Get-ApkInfo([string]$Apk) {
  $global:LASTEXITCODE = 0
  $out = (& $Aapt2 dump badging $Apk 2>&1 | ForEach-Object { "$_" }) -join "`n"
  if ($LASTEXITCODE -ne 0 -or $out -notmatch "(?m)^package: name='([^']+)' versionCode='(\d+)' versionName='([^']*)'") { throw "aapt2 could not read package info from $Apk" }
  $pkg, $code, $name = $Matches[1], $Matches[2], $Matches[3]   # later -match calls overwrite $Matches
  if ($pkg -cne $PackageName) { throw "APK package is '$pkg', expected '$PackageName'." }
  if ($code.Length -gt 9 -or [int]$code -lt 1) { throw "versionCode $code is outside 1..999999999." }
  if ($name -notmatch '^\d+\.\d+\.\d+$') { throw "versionName '$name' must look like x.y.z." }
  return @{ versionCode = [int]$code; versionName = $name }
}
function Put-File([string]$Source, [string]$Dest, [string]$Sha) {
  # Same-folder tmp file, hashed BEFORE the rename (the bytes that go live are the bytes that were signed),
  # then rename over the target: readers see the old or the new complete file, never a mix.
  $tmp = "$Dest.tmp"
  [IO.File]::Copy($Source, $tmp, $true)
  if ((File-Sha $tmp) -ne $Sha) { [IO.File]::Delete($tmp); throw "The copy of $Source changed while publishing; nothing was released." }
  [IO.File]::Move($tmp, $Dest, $true)
}
function Assert-SafeArg([string]$Path, [string]$What) {
  # apksigner is a .bat on Windows, so the path passes through cmd.exe.
  if ($Path -match '[&|^%<>"]') { throw "$What contains a character that cmd.exe would interpret (& | ^ % < > `"): rename it." }
}
$IsoUtc = 'yyyy-MM-dd\THH\:mm\:ss\Z'   # always formatted with the invariant culture (id-ID uses '.', th-TH the year 2569)
function Put-Text([string]$Text, [string]$Dest) {
  $tmp = "$Dest.tmp"
  [IO.File]::WriteAllText($tmp, $Text, $utf8)
  [IO.File]::Move($tmp, $Dest, $true)
}
function File-Sha([string]$Path) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($Path))).ToLowerInvariant() }
function Entry-Code($e) { if ($e) { [int](($e.payload | ConvertFrom-Json).versionCode) } else { 0 } }

# ---- arguments ----
if ($Release -and ($ApkPath -or $Mandatory -or $Notes.Count -or $MinSupported -or $PSBoundParameters.ContainsKey('Channel'))) {
  throw '-Release promotes the existing pilot unchanged; do not combine it with -ApkPath, -Channel, -Mandatory, -MinSupported or -Notes.'
}
if (-not $Release -and -not $ApkPath) { throw '-ApkPath is required (or use -Release to promote the pilot).' }
if (-not $Release) { Assert-SafeArg $ApkPath '-ApkPath' }
if (-not $Release -and -not (Test-Path -LiteralPath $ApkPath -PathType Leaf)) { throw "APK not found: $ApkPath" }
if ($Notes.Count -gt 20 -or @($Notes | Where-Object { $_.Length -gt 300 -or -not $_.Trim() }).Count) { throw 'At most 20 notes, each 1..300 characters.' }
$expectedCert = ("$ExpectedCertSha256" -replace '[:\s]', '').ToLowerInvariant()
if ($expectedCert -notmatch '^[0-9a-f]{64}$') { throw 'Give the expected APK certificate SHA-256 with -ExpectedCertSha256 or IPOP_ANDROID_CERT_SHA256.' }
Assert-OutsideRepo $KeyPath
if (-not (Test-Path -LiteralPath $KeyPath -PathType Leaf)) { throw "Key file not found: $KeyPath" }
$OutDir = [IO.Path]::GetFullPath($OutDir)
Assert-SafeArg $OutDir '-OutDir'
$Apksigner = Find-BuildTool $Apksigner 'apksigner'
$Aapt2 = Find-BuildTool $Aapt2 'aapt2'
$releasePath = Join-Path $OutDir 'release.json'
$apply = $PSCmdlet.ShouldProcess($OutDir, $(if ($Release) { 'promote pilot to stable' } else { "publish $Channel" }))

# ---- key (passphrase: Credential Manager on Windows, else prompted; never printed) ----
$fromStore = $false
if (-not $KeyPassphrase -and $IsWindows) {
  # CredRead only (generic credential written by the owner's key setup); no extra module. Absent = fall back to the prompt.
  if (-not ('IpopCredRead' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Security;
public static class IpopCredRead {
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  struct CREDENTIAL {
    public uint Flags; public uint Type; public string TargetName; public string Comment;
    public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
    public uint CredentialBlobSize; public IntPtr CredentialBlob; public uint Persist;
    public uint AttributeCount; public IntPtr Attributes; public string TargetAlias; public string UserName;
  }
  [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CredRead(string target, uint type, uint flags, out IntPtr cred);
  [DllImport("advapi32.dll")] static extern void CredFree(IntPtr p);
  public static SecureString Read(string target) {
    IntPtr p;
    if (!CredRead(target, 1, 0, out p)) return null;   // 1 = CRED_TYPE_GENERIC
    try {
      CREDENTIAL c = (CREDENTIAL)Marshal.PtrToStructure(p, typeof(CREDENTIAL));
      SecureString s = new SecureString();
      for (int i = 0; i < (int)c.CredentialBlobSize / 2; i++) s.AppendChar((char)Marshal.ReadInt16(c.CredentialBlob, i * 2));
      s.MakeReadOnly();
      return s;
    } finally { CredFree(p); }
  }
}
'@
  }
  $KeyPassphrase = [IpopCredRead]::Read($CredentialTarget)
  $fromStore = [bool]$KeyPassphrase
}
if (-not $KeyPassphrase) { $KeyPassphrase = Read-Host -AsSecureString 'Passphrase of the manifest signing key' }
$ec = [Security.Cryptography.ECDsa]::Create()
$lock = $null
$snapshot = $null
try {
  try { $ec.ImportFromEncryptedPem([IO.File]::ReadAllText($KeyPath), [Net.NetworkCredential]::new('', $KeyPassphrase).Password) }
  catch { throw "Cannot open the signing key (wrong passphrase$(if ($fromStore) { " - the one stored under '$CredentialTarget'" }) or not an encrypted PKCS#8 PEM)." }
  if ($ec.KeySize -ne 256) { throw 'The signing key must be ECDSA P-256.' }

  # ---- serialise publishers, then read the state under the lock ----
  if ($apply) {
    New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
    try { $lock = [IO.File]::Open((Join-Path $OutDir '.publish.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
    catch { throw "Another publisher holds the release lock (or the folder is not writable): $OutDir" }
  }
  $state = @{ stable = $null; pilot = $null }
  if (Test-Path -LiteralPath $releasePath) {
    $raw = Get-Content -LiteralPath $releasePath -Raw | ConvertFrom-Json
    foreach ($k in 'stable', 'pilot') { $v = $raw.PSObject.Properties[$k]; if ($v -and $v.Value) { $state[$k] = @{ payload = [string]$v.Value.payload; sig = [string]$v.Value.sig } } }
  }
  $stableCode = Entry-Code $state.stable
  $pilotCode = Entry-Code $state.pilot
  $now = [DateTime]::UtcNow
  $m = @{ signedAt = $now.ToString($IsoUtc, [Globalization.CultureInfo]::InvariantCulture); expiresAt = $now.AddDays($ExpiresInDays).ToString($IsoUtc, [Globalization.CultureInfo]::InvariantCulture) }

  if ($Release) {
    if (-not $state.pilot) { throw 'No pilot release to promote.' }
    if (-not (Test-Signed $state.pilot)) { throw 'The pilot signature is not valid for this key; refusing to promote.' }
    $p = $state.pilot.payload | ConvertFrom-Json
    if ($p.channel -ne 'pilot' -or $p.package -ne $PackageName) { throw 'Pilot payload has the wrong channel/package.' }
    if ($pilotCode -le $stableCode) { throw "Pilot ($pilotCode) is not newer than stable ($stableCode)." }
    $apkOut = Join-Path $OutDir "ipop-$pilotCode.apk"
    if (-not (Test-Path -LiteralPath $apkOut)) { throw "Missing $apkOut" }
    if ((File-Sha $apkOut) -ne $p.sha256 -or (Get-Item -LiteralPath $apkOut).Length -ne $p.sizeBytes) { throw "$apkOut no longer matches the signed pilot manifest." }
    Assert-ApkCert $apkOut
    $m += @{ channel = 'stable'; versionCode = $pilotCode; versionName = $p.versionName; sha256 = $p.sha256; sizeBytes = [long]$p.sizeBytes
             mandatory = [bool]$p.mandatory; minSupported = [int]$p.minSupported; notes = @($p.notes) }
    $src = $apkOut
  } else {
    # Work on a private copy: the certificate, versionCode, hash and size are all read from the same bytes
    # that are later published, even if the build output is replaced meanwhile.
    $snapshot = Join-Path ([IO.Path]::GetTempPath()) "ipop-publish-$([guid]::NewGuid().ToString('N')).apk"
    Assert-SafeArg $snapshot 'the temp folder path'
    [IO.File]::Copy($ApkPath, $snapshot)   # not Copy-Item: -WhatIf would skip it
    Assert-ApkCert $snapshot
    $info = Get-ApkInfo $snapshot
    $newest = [Math]::Max($stableCode, $pilotCode)
    if ($info.versionCode -le $newest) { throw "versionCode $($info.versionCode) is not newer than the published $newest. Bump it; versions never repeat." }
    if ($Channel -eq 'pilot' -and -not $state.stable) { throw 'No stable release yet (the server needs one): bootstrap with -Channel stable first.' }
    if ($MinSupported -gt $info.versionCode) { throw "-MinSupported $MinSupported is above this build ($($info.versionCode))." }
    $apkOut = Join-Path $OutDir "ipop-$($info.versionCode).apk"
    $sha = File-Sha $snapshot
    if ((Test-Path -LiteralPath $apkOut) -and (File-Sha $apkOut) -ne $sha) { throw "Refusing to overwrite $apkOut with different bytes (published APKs are immutable)." }
    $m += @{ channel = $Channel; versionCode = $info.versionCode; versionName = $info.versionName; sha256 = $sha; sizeBytes = (Get-Item -LiteralPath $snapshot).Length
             mandatory = [bool]$Mandatory; minSupported = $MinSupported; notes = @($Notes) }
    $src = $snapshot
  }
  $signed = Sign-Payload (New-Payload $m)
  $toStable = $Release -or $Channel -eq 'stable'
  if ($toStable) { $state.stable = $signed; if ($pilotCode -le $m.versionCode) { $state.pilot = $null } } else { $state.pilot = $signed }
  $json = [ordered]@{ stable = $state.stable; pilot = $state.pilot } | ConvertTo-Json -Depth 4

  "$(if ($apply) { '' } else { 'DRY RUN, nothing written. ' })$($m.channel) $($m.versionName) (code $($m.versionCode)), sha256 $($m.sha256), $($m.sizeBytes) bytes, expires $($m.expiresAt)"
  if (-not $apply) { $signed.payload; return }

  # ---- write: APK first, legacy files for stable, release.json LAST ----
  if (-not (Test-Path -LiteralPath $apkOut)) { Put-File $src $apkOut $m.sha256 }
  if ($toStable) {
    Put-File $apkOut (Join-Path $OutDir 'ipop.apk') $m.sha256
    $legacyNotes = ($m.notes | ForEach-Object { Json-Str $_ }) -join ','
    Put-Text ('{"versionCode":' + $m.versionCode + ',"versionName":' + (Json-Str $m.versionName) + ',"sizeBytes":' + $m.sizeBytes +
      ',"url":"/download/ipop.apk","notes":[' + $legacyNotes + '],"minSupported":' + $m.minSupported + '}') (Join-Path $OutDir 'latest.json')
  }
  Put-Text $json $releasePath
  "Wrote $releasePath. Copy the folder contents to the PVC (/data/android) to go live."
} finally {
  if ($lock) { $lock.Dispose() }
  if ($snapshot) { [IO.File]::Delete($snapshot) }
  $ec.Dispose()
}
