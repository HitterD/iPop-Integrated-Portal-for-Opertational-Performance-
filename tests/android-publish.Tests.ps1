#Requires -Version 7.0
# Android publish tooling regression tests (PowerShell 7). Fake apksigner/aapt2, a throwaway key made by
# keygen-manifest-key.ps1 in TEMP (deleted at the end), and an independent verifier (Java SHA256withECDSA DER,
# plus openssl when present) that must accept what publish-android.ps1 signed. No real key, APK, NAS or cluster.
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$publisher = Join-Path $repo 'android/native/publish-android.ps1'
$keygen = Join-Path $repo 'android/native/keygen-manifest-key.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('android-publish-tests-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $root | Out-Null
$passed = 0
$cert = ('d13ea89e2c4a4bfc27f0ec47dc894ca39ab06e03e3d85b33be2b8f90c6d5d111')
$pass = ConvertTo-SecureString 'test-only-passphrase-123' -AsPlainText -Force
function Assert($condition, [string]$message) { if (-not $condition) { throw $message }; $script:passed++ }
function Reject([scriptblock]$action, [string]$pattern) {
  $failed = $false
  try { & $action *>&1 | Out-Null } catch { $failed = $true; if ($_.Exception.Message -notmatch $pattern) { throw "Wrong rejection: $($_.Exception.Message) (wanted /$pattern/)" } }
  if (-not $failed) { throw "Expected rejection /$pattern/, but it succeeded" }
  $script:passed++
}
function Sha([string]$p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLowerInvariant() }
function Snapshot([string]$dir) { (Get-ChildItem -LiteralPath $dir -Recurse -File | Where-Object Name -ne '.publish.lock' | Sort-Object FullName | ForEach-Object { "$($_.FullName)=$(Sha $_.FullName)" }) -join "`n" }
function MakeApk([string]$name, [int]$code, [string]$ver, [string]$certHex = $cert, [string]$pkg = 'id.co.santos.ipop') {
  $path = Join-Path $root $name
  Set-Content -LiteralPath $path -Value "$code|$ver|$pkg|$certHex`n$([guid]::NewGuid())"
  return $path
}

try {
  # ---- fakes ----
  $aapt2 = Join-Path $root 'fake-aapt2.ps1'
  @'
$f = (Get-Content -LiteralPath $args[-1] -TotalCount 1) -split '\|'
"package: name='$($f[2])' versionCode='$($f[0])' versionName='$($f[1])' platformBuildVersionName='15'"
$global:LASTEXITCODE = 0
'@ | Set-Content $aapt2
  $apksigner = Join-Path $root 'fake-apksigner.ps1'
  @'
$f = (Get-Content -LiteralPath $args[-1] -TotalCount 1) -split '\|'
if ($f[3] -eq 'unsigned') { 'DOES NOT VERIFY'; $global:LASTEXITCODE = 1; return }
'Signer #1 certificate DN: CN=test'
"Signer #1 certificate SHA-256 digest: $($f[3])"
$global:LASTEXITCODE = 0
'@ | Set-Content $apksigner

  # ---- independent verifier ----
  $java = Get-Command java -ErrorAction SilentlyContinue
  $openssl = Get-Command openssl -ErrorAction SilentlyContinue
  if (-not $openssl -and $IsWindows) {
    $candidate = @('C:\Program Files\Git\usr\bin\openssl.exe', 'C:\Program Files\Git\mingw64\bin\openssl.exe') | Where-Object { Test-Path $_ } | Select-Object -First 1
    if ($candidate) { $openssl = Get-Command $candidate }
  }
  if (-not $java -and -not $openssl) { throw 'Need java (JDK 11+) or openssl to verify signatures independently.' }
  $verifyJava = Join-Path $root 'Verify.java'
  @'
import java.nio.file.*; import java.security.*; import java.security.spec.*; import java.util.*;
public class Verify { public static void main(String[] a) throws Exception {
  PublicKey k = KeyFactory.getInstance("EC").generatePublic(new X509EncodedKeySpec(Files.readAllBytes(Path.of(a[0]))));
  Signature s = Signature.getInstance("SHA256withECDSA"); s.initVerify(k); s.update(Files.readAllBytes(Path.of(a[1])));
  System.exit(s.verify(Base64.getDecoder().decode(Files.readString(Path.of(a[2])).trim())) ? 0 : 1);
} }
'@ | Set-Content $verifyJava
  function Verifies($entry, [string]$pubDer) {
    $p = Join-Path $root 'v.payload'; $s = Join-Path $root 'v.sig'
    [IO.File]::WriteAllBytes($p, [Text.UTF8Encoding]::new($false).GetBytes($entry.payload))
    [IO.File]::WriteAllText($s, $entry.sig)
    $ok = $true
    if ($java) { & $java.Source $verifyJava $pubDer $p $s 2>&1 | Out-Null; $ok = $ok -and ($LASTEXITCODE -eq 0) }
    if ($openssl) {
      $pem = Join-Path $root 'v.pub.pem'; $bin = Join-Path $root 'v.sig.bin'
      & $openssl.Source pkey -pubin -inform DER -in $pubDer -out $pem 2>&1 | Out-Null
      [IO.File]::WriteAllBytes($bin, [Convert]::FromBase64String($entry.sig))
      & $openssl.Source dgst -sha256 -verify $pem -signature $bin $p 2>&1 | Out-Null
      $ok = $ok -and ($LASTEXITCODE -eq 0)
    }
    return $ok
  }

  # ---- keygen ----
  $keyDir = Join-Path $root 'keys'
  $out = & $keygen -OutDir $keyDir -Passphrase $pass *>&1 | Out-String
  $keyFile = Join-Path $keyDir 'manifest-signing.key.pem'
  $pubDer = Join-Path $keyDir 'update_pub.der'
  Assert ((Test-Path $keyFile) -and (Test-Path $pubDer)) 'keygen did not write the key and public key'
  $pem = Get-Content $keyFile -Raw
  Assert ($pem -match 'BEGIN ENCRYPTED PRIVATE KEY') 'private key must be encrypted PKCS#8'
  $body = ($pem -split "`n" | Where-Object { $_ -notmatch '-----' }) -join ''
  Assert ($out -cnotmatch 'PRIVATE KEY' -and -not $out.Contains($body.Substring(10, 40))) 'keygen printed private key material'
  Assert ($out.Contains([Convert]::ToBase64String([IO.File]::ReadAllBytes($pubDer)))) 'keygen must print the public key base64'
  if ($IsWindows) {
    $acl = Get-Acl $keyFile
    Assert ($acl.AreAccessRulesProtected -and @($acl.Access).Count -eq 1) 'key file ACL must be current user only'
  } else { Assert (([int][IO.File]::GetUnixFileMode($keyFile)) -eq 384) 'key file must be chmod 600' }
  Reject { & $keygen -OutDir $keyDir -Passphrase $pass } 'overwrite'
  Reject { & $keygen -OutDir (Join-Path $repo 'android/native/_key') -Passphrase $pass } 'git checkout'
  Assert (-not (Test-Path (Join-Path $repo 'android/native/_key'))) 'keygen created a folder inside the repo'

  # ---- publish ----
  $stage = Join-Path $root 'stage'
  $common = @{ KeyPath = $keyFile; KeyPassphrase = $pass; OutDir = $stage; ExpectedCertSha256 = $cert; Apksigner = $apksigner; Aapt2 = $aapt2 }
  $apk4 = MakeApk 'a4.apk' 4 '2.1.0'
  $dry = & $publisher -ApkPath $apk4 -Channel stable -WhatIf @common *>&1 | Out-String
  Assert ($dry -match 'DRY RUN' -and -not (Test-Path $stage)) 'dry run must not create or write anything'
  Reject { & $publisher -ApkPath $apk4 -WhatIf @common } 'No stable release yet'
  Assert (-not (Test-Path $stage)) 'a rejected dry run created the folder'
  $null = & $publisher -ApkPath $apk4 -Channel stable -Notes 'First' @common
  foreach ($f in 'ipop-4.apk', 'ipop.apk', 'latest.json', 'release.json') { Assert (Test-Path (Join-Path $stage $f)) "missing $f" }
  Assert (-not (Get-ChildItem $stage -Filter '*.tmp')) 'tmp files left behind'
  $rel = Get-Content (Join-Path $stage 'release.json') -Raw | ConvertFrom-Json
  Assert ($null -eq $rel.pilot) 'pilot must be null after a stable-only publish'
  Assert (Verifies $rel.stable $pubDer) 'stable signature rejected by java/openssl'
  $want = '{"package":"id.co.santos.ipop","channel":"stable","versionCode":4,"versionName":"2.1.0","sha256":"' + (Sha $apk4) + '","sizeBytes":' + (Get-Item $apk4).Length +
    ',"url":"/download/android/ipop-4.apk","mandatory":false,"minSupported":0,"notes":["First"],"signedAt":"'
  Assert ($rel.stable.payload.StartsWith($want)) 'payload is not canonical (field order/format)'
  Assert ($rel.stable.payload -match '"signedAt":"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ","expiresAt":"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ"\}$') 'payload timestamps are not ISO UTC'
  $legacy = Get-Content (Join-Path $stage 'latest.json') -Raw | ConvertFrom-Json
  Assert ($legacy.versionCode -eq 4 -and $legacy.url -eq '/download/ipop.apk' -and $legacy.notes[0] -eq 'First') 'legacy latest.json wrong'
  $tampered = @{ payload = $rel.stable.payload.Replace('"versionCode":4', '"versionCode":9'); sig = $rel.stable.sig }
  Assert (-not (Verifies $tampered $pubDer)) 'verifier accepted a tampered payload'

  # pilot: only the pilot entry and no legacy file changes
  $apk5 = MakeApk 'a5.apk' 5 '2.2.0'
  $before = @{ latest = Sha (Join-Path $stage 'latest.json'); ipop = Sha (Join-Path $stage 'ipop.apk'); stable = ($rel.stable | ConvertTo-Json -Compress) }
  $null = & $publisher -ApkPath $apk5 -Mandatory -MinSupported 4 -Notes 'Fix A', 'Café ü' @common
  $rel = Get-Content (Join-Path $stage 'release.json') -Raw | ConvertFrom-Json
  Assert (($rel.stable | ConvertTo-Json -Compress) -eq $before.stable) 'pilot publish changed the stable entry'
  Assert ((Sha (Join-Path $stage 'latest.json')) -eq $before.latest -and (Sha (Join-Path $stage 'ipop.apk')) -eq $before.ipop) 'pilot publish touched latest.json/ipop.apk'
  Assert (Verifies $rel.pilot $pubDer) 'pilot signature rejected by java/openssl'
  $pp = $rel.pilot.payload | ConvertFrom-Json
  Assert ($pp.channel -eq 'pilot' -and $pp.mandatory -eq $true -and $pp.minSupported -eq 4 -and $pp.notes[1] -eq 'Café ü') 'pilot payload fields wrong'
  Assert ($rel.pilot.payload -notmatch '[^\x20-\x7e]') 'payload must be ASCII-only (escaped)'

  # rejections leave the folder byte-identical
  $snap = Snapshot $stage
  Reject { & $publisher -ApkPath $apk5 @common } 'not newer'
  Reject { & $publisher -ApkPath (MakeApk 'a3.apk' 3 '2.0.0') @common } 'not newer'
  Reject { & $publisher -ApkPath (MakeApk 'bad.apk' 6 '2.3.0' ('0' * 64)) @common } 'certificate does not match'
  Reject { & $publisher -ApkPath (MakeApk 'uns.apk' 6 '2.3.0' 'unsigned') @common } 'apksigner verify failed'
  Reject { & $publisher -ApkPath (MakeApk 'pkg.apk' 6 '2.3.0' $cert 'com.evil') @common } 'package is'
  Reject { & $publisher -ApkPath (MakeApk 'ok6.apk' 6 '2.3.0') -KeyPassphrase (ConvertTo-SecureString 'wrong-passphrase-999' -AsPlainText -Force) -KeyPath $keyFile -OutDir $stage -ExpectedCertSha256 $cert -Apksigner $apksigner -Aapt2 $aapt2 } 'passphrase'
  Reject { & $publisher -ApkPath (MakeApk 'ok6b.apk' 6 '2.3.0') -ExpectedCertSha256 '' -KeyPath $keyFile -KeyPassphrase $pass -OutDir $stage -Apksigner $apksigner -Aapt2 $aapt2 } 'expected APK certificate'
  Reject { & $publisher -ApkPath $apk5 -Release @common } 'Release promotes'
  $inRepo = $common.Clone(); $inRepo.KeyPath = Join-Path $repo 'android/native/README.md'
  Reject { & $publisher -ApkPath (MakeApk 'k.apk' 6 '2.3.0') @inRepo } 'inside a git checkout'
  # immutable APK: someone else's bytes already sit at ipop-6.apk
  [IO.File]::WriteAllText((Join-Path $stage 'ipop-6.apk'), 'other bytes')
  Reject { & $publisher -ApkPath (MakeApk 'ok6c.apk' 6 '2.3.0') @common } 'immutable'
  Remove-Item (Join-Path $stage 'ipop-6.apk')
  Assert ((Snapshot $stage) -eq $snap) 'a rejected publish changed the folder'
  # a second publisher holds the lock
  $held = [IO.File]::Open((Join-Path $stage '.publish.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
  try { Reject { & $publisher -ApkPath (MakeApk 'ok6d.apk' 6 '2.3.0') @common } 'lock' } finally { $held.Dispose() }
  Assert ((Snapshot $stage) -eq $snap) 'a locked publish changed the folder'
  # a tampered pilot is never promoted
  $good = Get-Content (Join-Path $stage 'release.json') -Raw
  $forged = $good.Replace('\"mandatory\":true', '\"mandatory\":false')
  Assert ($forged -ne $good) 'test bug: nothing was forged'
  [IO.File]::WriteAllText((Join-Path $stage 'release.json'), $forged)
  Reject { & $publisher -Release @common } 'signature'
  [IO.File]::WriteAllText((Join-Path $stage 'release.json'), $good)

  # promote
  $dry = & $publisher -Release -WhatIf @common *>&1 | Out-String
  Assert ($dry -match 'DRY RUN' -and (Snapshot $stage) -eq $snap) 'promote dry run wrote something'
  $null = & $publisher -Release @common
  $rel = Get-Content (Join-Path $stage 'release.json') -Raw | ConvertFrom-Json
  Assert ($null -eq $rel.pilot) 'pilot must be cleared after promote'
  Assert (Verifies $rel.stable $pubDer) 'promoted signature rejected by java/openssl'
  $sp = $rel.stable.payload | ConvertFrom-Json
  Assert ($sp.channel -eq 'stable' -and $sp.versionCode -eq 5 -and $sp.versionName -eq '2.2.0' -and $sp.mandatory -eq $true -and $sp.minSupported -eq 4 -and $sp.sha256 -eq (Sha $apk5)) 'promoted payload wrong'
  Assert ((Sha (Join-Path $stage 'ipop.apk')) -eq (Sha $apk5) -and (Sha (Join-Path $stage 'ipop-5.apk')) -eq (Sha $apk5)) 'legacy ipop.apk not updated'
  Assert ((Get-Content (Join-Path $stage 'latest.json') -Raw | ConvertFrom-Json).versionCode -eq 5) 'legacy latest.json not updated'
  Assert ((Sha (Join-Path $stage 'ipop-4.apk')) -eq (Sha $apk4)) 'old APK must stay'
  Assert (-not (Get-ChildItem $stage -Filter '*.tmp')) 'tmp files left behind'
  Reject { & $publisher -Release @common } 'No pilot'
  # timestamps are invariant ISO-8601 whatever the operator's culture (id-ID prints '09.16.00', th-TH the year 2569)
  $oldCulture = [Globalization.CultureInfo]::CurrentCulture
  try {
    foreach ($name in 'id-ID', 'th-TH', 'ar-SA') {
      [Globalization.CultureInfo]::CurrentCulture = [Globalization.CultureInfo]::GetCultureInfo($name)
      $dir = Join-Path $root "culture-$name"
      $c2 = $common.Clone(); $c2.OutDir = $dir
      $null = & $publisher -ApkPath (MakeApk "c-$name.apk" 7 '3.0.0') -Channel stable @c2
      $payload = (Get-Content (Join-Path $dir 'release.json') -Raw | ConvertFrom-Json).stable.payload
      Assert ($payload -match '"signedAt":"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ)","expiresAt":"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ)"\}$') "[$name] timestamps are not ISO-8601"
      $signedAt = [DateTime]::ParseExact($Matches[1], "yyyy-MM-dd'T'HH:mm:ss'Z'", [Globalization.CultureInfo]::InvariantCulture, 'AssumeUniversal,AdjustToUniversal')
      $expiresAt = [DateTime]::ParseExact($Matches[2], "yyyy-MM-dd'T'HH:mm:ss'Z'", [Globalization.CultureInfo]::InvariantCulture, 'AssumeUniversal,AdjustToUniversal')
      Assert ([Math]::Abs(([DateTime]::UtcNow - $signedAt).TotalMinutes) -lt 5) "[$name] signedAt is not now (calendar/year)"
      Assert (($expiresAt - $signedAt).TotalDays -eq 365) "[$name] expiresAt is not +365 days"
    }
  } finally { [Globalization.CultureInfo]::CurrentCulture = $oldCulture }
  # cmd.exe metacharacters never reach apksigner.bat
  foreach ($bad in 'a&b.apk', 'a|b.apk', 'a^b.apk', 'a%b.apk', 'a<b.apk', 'a>b.apk', 'a"b.apk') {
    Reject { & $publisher -ApkPath (Join-Path $root $bad) @common } 'cmd\.exe'
  }
  # -OutDir goes through the same cmd.exe-metacharacter guard as -ApkPath
  $badOut = $common.Clone(); $badOut.OutDir = Join-Path $root 'a&b'
  Reject { & $publisher -ApkPath (MakeApk 'o.apk' 8 '3.1.0') -Channel stable @badOut } 'cmd\.exe'
  Assert (-not (Test-Path $badOut.OutDir)) 'a rejected -OutDir was created'
  # Windows only: with no -KeyPassphrase the passphrase comes from Credential Manager (a throwaway target, never the real one)
  if ($IsWindows) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class IpopCredTest {
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  struct CREDENTIAL { public uint Flags; public uint Type; public string TargetName; public string Comment; public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
    public uint CredentialBlobSize; public IntPtr CredentialBlob; public uint Persist; public uint AttributeCount; public IntPtr Attributes; public string TargetAlias; public string UserName; }
  [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CredWrite(ref CREDENTIAL c, uint flags);
  [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CredDelete(string target, uint type, uint flags);
  public static void Write(string target, string secret) {
    IntPtr blob = Marshal.StringToCoTaskMemUni(secret);
    try { CREDENTIAL c = new CREDENTIAL(); c.Type = 1; c.TargetName = target; c.UserName = "test"; c.Persist = 2; c.CredentialBlobSize = (uint)(secret.Length * 2); c.CredentialBlob = blob;
      if (!CredWrite(ref c, 0)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()); } finally { Marshal.FreeCoTaskMem(blob); }
  }
  public static void Delete(string target) { CredDelete(target, 1, 0); }
}
'@
    $target = 'ipop-test-android-manifest-' + [guid]::NewGuid().ToString('N')
    [IpopCredTest]::Write($target, 'test-only-passphrase-123')
    try {
      $dir = Join-Path $root 'cred-stage'
      $viaStore = @{ KeyPath = $keyFile; OutDir = $dir; ExpectedCertSha256 = $cert; Apksigner = $apksigner; Aapt2 = $aapt2; CredentialTarget = $target }
      $null = & $publisher -ApkPath (MakeApk 'cred.apk' 9 '3.2.0') -Channel stable @viaStore
      Assert (Test-Path (Join-Path $dir 'release.json')) 'publish with the stored passphrase wrote nothing'
      $stored = (Get-Content (Join-Path $dir 'release.json') -Raw | ConvertFrom-Json).stable
      Assert (Verifies $stored $pubDer) 'signature made with the stored passphrase rejected by java/openssl'
      [IpopCredTest]::Write($target, 'a-different-wrong-passphrase')
      Reject { & $publisher -ApkPath (MakeApk 'cred2.apk' 10 '3.3.0') -Channel stable @viaStore } 'stored under'
    } finally { [IpopCredTest]::Delete($target) }
    # no such credential -> falls back to the interactive prompt (a -NonInteractive child proves the prompt was reached)
    $child = & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -File $publisher -ApkPath (MakeApk 'nocred.apk' 11 '3.4.0') -Channel stable -KeyPath $keyFile -OutDir (Join-Path $root 'nocred-stage') -ExpectedCertSha256 $cert -Apksigner $apksigner -Aapt2 $aapt2 -CredentialTarget ('ipop-test-missing-' + [guid]::NewGuid().ToString('N')) 2>&1 | Out-String
    Assert ($child -match 'NonInteractive|non-interactive') 'missing credential did not fall back to the prompt'
    Assert (-not (Test-Path (Join-Path $root 'nocred-stage/release.json'))) 'nothing may be published without a passphrase'
  }
  Write-Host "android-publish tests: $passed checks passed"
} finally {
  Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
