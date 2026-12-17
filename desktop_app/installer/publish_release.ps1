[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [string]$ReleaseNotes = "",
    [string]$RepoName = "fsmvu-mevzuat-asistani",
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'

function Invoke-NativeQuiet {
    param([string]$File, [string[]]$ArgList)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $File @ArgList 2>&1 | Out-Null
        return $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prev
    }
}

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RootDir = Split-Path -Parent (Split-Path -Parent $ScriptDir)

# Mandatory Secret & PII Scan first
& (Join-Path $RootDir 'scripts\secret-scan.ps1')
if ($LASTEXITCODE -ne 0) { throw "secret-scan.ps1 ihlal tespit etti! Yayinlama iptal edildi." }

# Locate gh CLI
$GhExe = @(
    (Get-Command gh -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
    'C:\Program Files\GitHub CLI\gh.exe',
    "$env:LOCALAPPDATA\Programs\GitHub CLI\gh.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

if (-not $GhExe) {
    throw "GitHub CLI (gh) bulunamadi. Kurulum: winget install --id GitHub.cli -e"
}

if ((Invoke-NativeQuiet -File $GhExe -ArgList @('auth', 'status')) -ne 0) {
    Write-Host "`nGitHub hesabiniz henuz bagli degil. Tarayici uzerinden giris baslatiliyor..." -ForegroundColor Yellow
    & $GhExe auth login --hostname github.com --git-protocol https --web
    if ($LASTEXITCODE -ne 0) { throw "GitHub oturum acma iptal edildi veya basarisiz oldu." }
}

$GhUser = (& $GhExe api user --jq '.login').Trim()
if (-not $GhUser) { throw "GitHub kullanici adi okunamadi." }
$FullRepo = "$GhUser/$RepoName"
Write-Host "Bagli GitHub Hesabi: $GhUser | Hedef Depo: $FullRepo" -ForegroundColor Green

$Version = $Version.Trim().TrimStart('v', 'V')
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Gecersiz surum formati: '$Version' (orn: 1.0.0 olmali)."
}

if (-not $ReleaseNotes) {
    $ReleaseNotes = "FSMVÜ Mevzuat Asistanı v$Version kurumsal güncellemesi."
}

if (-not $SkipBuild) {
    & (Join-Path $ScriptDir 'build_installer.ps1') -Version $Version -GithubRepo $FullRepo -ReleaseNotes $ReleaseNotes
    if ($LASTEXITCODE -ne 0) { throw "Build basarisiz oldu." }
}

$SetupPath = Join-Path $RootDir "Kurulum_Paketi\FSMVU_Mevzuat_Asistani_Kurulum_v$Version.exe"
$LatestPath = Join-Path $RootDir "Kurulum_Paketi\latest.json"
$UpdatePath = Join-Path $RootDir "Kurulum_Paketi\update.json"
if (-not (Test-Path $SetupPath) -or -not (Test-Path $LatestPath) -or -not (Test-Path $UpdatePath)) {
    throw "Setup EXE, latest.json veya update.json bulunamadi."
}

Push-Location $RootDir
try {
    if ((Invoke-NativeQuiet -File $GhExe -ArgList @('release', 'view', "v$Version", '--repo', $FullRepo)) -eq 0) {
        Write-Host "Mevcut v$Version surumu guncelleniyor (--clobber)..." -ForegroundColor Yellow
        $prevEap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        & $GhExe release upload "v$Version" $SetupPath $LatestPath $UpdatePath --repo $FullRepo --clobber
        $rc = $LASTEXITCODE
        if ($rc -eq 0) {
            & $GhExe release edit "v$Version" --repo $FullRepo --title "FSMVÜ Mevzuat Asistanı v$Version" --notes $ReleaseNotes
        }
        $ErrorActionPreference = $prevEap
        if ($rc -ne 0) { throw "GitHub Release yuklemesi basarisiz oldu." }
    } else {
        Write-Host "GitHub Release v$Version olusturuluyor ve imzali Setup EXE yukleniyor..." -ForegroundColor Cyan
        $prevEap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        & $GhExe release create "v$Version" $SetupPath $LatestPath $UpdatePath `
            --repo $FullRepo `
            --title "FSMVÜ Mevzuat Asistanı v$Version" `
            --notes $ReleaseNotes `
            --latest
        $rc = $LASTEXITCODE; $ErrorActionPreference = $prevEap
        if ($rc -ne 0) { throw "GitHub Release yayinlanamadi." }
    }

    Write-Host "`n==================================================================" -ForegroundColor Green
    Write-Host " [TAMAMLANDI] v$Version GitHub Release'e yuklendi!" -ForegroundColor Green
    Write-Host " Indirme Sayfasi: https://github.com/$FullRepo/releases/latest" -ForegroundColor Green
    Write-Host "==================================================================" -ForegroundColor Green
} finally {
    Pop-Location
}
