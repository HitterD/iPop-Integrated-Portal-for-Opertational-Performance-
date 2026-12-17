#Requires -Version 7.0
<#
Creates the ECDSA P-256 key pair that signs the Android update manifest (release.json).
Run it ONCE by the owner, on a machine/account separate from the APK keystore and from any build machine.

  .\keygen-manifest-key.ps1 -OutDir D:\secure\ipop-manifest-key            # prompts for a passphrase twice

Writes into -OutDir (which must be OUTSIDE any git checkout, and must not already hold a key):
  manifest-signing.key.pem   private key, PKCS#8 encrypted with your passphrase (PBES2 AES-256, PBKDF2-SHA256),
                             readable by the current user only (NTFS ACL / chmod 600). NEVER printed.
  update_pub.der             public key, X.509 SubjectPublicKeyInfo DER: this file goes into the app (res/raw/)
  update_pub.der.base64      same bytes, base64 (what is printed)
Only the public key and its SHA-256 fingerprint are printed. Back the private key up offline; losing it means a
rotation (ship an app with the new public key as update_pub_next.der first).
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$OutDir,
  # Test hook only (also used by the owner-approved key setup that keeps the passphrase in Credential Manager).
  # Normal use prompts, so the passphrase never lands in shell history.
  [securestring]$Passphrase
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-OutsideRepo([string]$Path) {
  # Walk up from the target: any ancestor holding a .git entry (dir or worktree file) is a checkout.
  $dir = [IO.Path]::GetFullPath($Path)
  while ($dir) {
    if (Test-Path -LiteralPath (Join-Path $dir '.git')) { throw "Refusing: '$Path' is inside a git checkout ($dir). Use a folder outside any repo." }
    $parent = [IO.Path]::GetDirectoryName($dir)
    if ($parent -eq $dir) { break }
    $dir = $parent
  }
}
function Restrict-ToCurrentUser([string]$Path) {
  if ($IsWindows) {
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetAccessRuleProtection($true, $false)   # no inheritance, drop inherited entries
    foreach ($rule in @($acl.Access)) { $null = $acl.RemoveAccessRule($rule) }
    $me = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($me, 'FullControl', 'Allow'))
    Set-Acl -LiteralPath $Path -AclObject $acl
  } else {
    [IO.File]::SetUnixFileMode($Path, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite)
  }
}
function Read-NewPassphrase {
  Write-Host 'Type the passphrase yourself. It is stored nowhere (not in a file, argument or environment variable) and cannot be recovered:'
  Write-Host 'write it down / put it in your password vault NOW, separately from the key file. Without it the key is useless.'
  $a = Read-Host -AsSecureString 'Passphrase for the private key (min 12 chars)'
  $b = Read-Host -AsSecureString 'Repeat passphrase'
  if ([Net.NetworkCredential]::new('', $a).Password -cne [Net.NetworkCredential]::new('', $b).Password) { throw 'Passphrases differ.' }
  return $a
}

$OutDir = [IO.Path]::GetFullPath($OutDir)
Assert-OutsideRepo $OutDir
$keyFile = Join-Path $OutDir 'manifest-signing.key.pem'
$pubDer = Join-Path $OutDir 'update_pub.der'
$pubB64 = Join-Path $OutDir 'update_pub.der.base64'
foreach ($f in @($keyFile, $pubDer, $pubB64)) { if (Test-Path -LiteralPath $f) { throw "Refusing to overwrite an existing file: $f" } }
if (-not $Passphrase) { $Passphrase = Read-NewPassphrase }
$plain = [Net.NetworkCredential]::new('', $Passphrase).Password
if ($plain.Length -lt 12) { throw 'Passphrase must be at least 12 characters.' }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

$ec = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve]::CreateFromFriendlyName('nistP256'))
try {
  $pbe = [Security.Cryptography.PbeParameters]::new('Aes256Cbc', 'SHA256', 600000)
  $pem = $ec.ExportEncryptedPkcs8PrivateKeyPem($plain, $pbe)
  $spki = $ec.ExportSubjectPublicKeyInfo()
  # Create empty, lock the file down, THEN put the key in it: no window where it is world-readable.
  New-Item -ItemType File -Path $keyFile | Out-Null
  Restrict-ToCurrentUser $keyFile
  [IO.File]::WriteAllText($keyFile, $pem + "`n", [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllBytes($pubDer, $spki)
  [IO.File]::WriteAllText($pubB64, [Convert]::ToBase64String($spki) + "`n", [Text.UTF8Encoding]::new($false))
} finally { $ec.Dispose(); $plain = $null }

# Prove the file works with the passphrase before the operator relies on it (public data only is shown).
$check = [Security.Cryptography.ECDsa]::Create()
try {
  $check.ImportFromEncryptedPem([IO.File]::ReadAllText($keyFile), [Net.NetworkCredential]::new('', $Passphrase).Password)
  if ([Convert]::ToBase64String($check.ExportSubjectPublicKeyInfo()) -ne [Convert]::ToBase64String($spki)) { throw 'Written key does not match the public key.' }
} finally { $check.Dispose() }

$fingerprint = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($spki)).ToLowerInvariant()
"Private key written (encrypted, current user only, not shown): $keyFile"
"Public key file for the app (res/raw/update_pub.der): $pubDer"
"Public key SPKI DER base64:"
[Convert]::ToBase64String($spki)
"Public key SHA-256 fingerprint: $fingerprint"
"Back up now, offline and separately: the key file AND its passphrase (neither can be regenerated)."
