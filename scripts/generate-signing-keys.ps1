<#
.SYNOPSIS
    Generates an Ed25519 signing keypair using BouncyCastle.Cryptography for FSMVU signed auto-updates.
    Stores the 32-byte private key Base64 in untracked .secrets/release_ed25519.key and outputs the public key Base64.
#>
[CmdletBinding()]
param(
    [string]$KeyPath = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($KeyPath)) {
    $KeyPath = Join-Path $RepoRoot ".secrets\release_ed25519.key"
}

$SecretsDir = Split-Path -Parent $KeyPath
if (-not (Test-Path $SecretsDir)) {
    New-Item -ItemType Directory -Path $SecretsDir -Force | Out-Null
}

# Locate BouncyCastle.Cryptography.dll from NuGet global cache
$NugetRoot = Join-Path $env:USERPROFILE ".nuget\packages\bouncycastle.cryptography"
$targetTfm = if ($PSVersionTable.PSEdition -eq "Core") { "net6\.0|net8\.0" } else { "net461" }
$BcDll = Get-ChildItem -Path $NugetRoot -Filter "BouncyCastle.Cryptography.dll" -Recurse -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match $targetTfm } |
    Sort-Object FullName -Descending |
    Select-Object -First 1

if (-not $BcDll) {
    throw "BouncyCastle.Cryptography.dll not found in NuGet cache. Run 'dotnet restore desktop_app/FsmvuMevzuatAsistani.csproj' first."
}

Add-Type -Path $BcDll.FullName

if (Test-Path $KeyPath) {
    $privB64 = (Get-Content -Path $KeyPath -Raw).Trim()
    $privBytes = [Convert]::FromBase64String($privB64)
    $privParam = New-Object Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters($privBytes, 0)
    $pubParam = $privParam.GeneratePublicKey()
    $pubB64 = [Convert]::ToBase64String($pubParam.GetEncoded())
    Write-Output "STATUS=EXISTING"
    Write-Output "KEY_PATH=$KeyPath"
    Write-Output "PUBLIC_KEY_BASE64=$pubB64"
    exit 0
}

$rng = New-Object Org.BouncyCastle.Security.SecureRandom
$privParam = New-Object Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters($rng)
$pubParam = $privParam.GeneratePublicKey()

$privB64 = [Convert]::ToBase64String($privParam.GetEncoded())
$pubB64 = [Convert]::ToBase64String($pubParam.GetEncoded())

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($KeyPath, $privB64, $utf8NoBom)

Write-Output "STATUS=GENERATED"
Write-Output "KEY_PATH=$KeyPath"
Write-Output "PUBLIC_KEY_BASE64=$pubB64"
