[CmdletBinding()]
param(
    [string]$Version = "",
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

# Locate gh CLI
$GhExe = @(
    (Get-Command gh -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
    'C:\Program Files\GitHub CLI\gh.exe',
    "$env:LOCALAPPDATA\Programs\GitHub CLI\gh.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

if (-not $GhExe) {
    throw "GitHub CLI (gh) bulunamadi. Kurulum: winget install --id GitHub.cli -e"
}

# Check GitHub authentication
if ((Invoke-NativeQuiet -File $GhExe -ArgList @('auth', 'status')) -ne 0) {
    Write-Host "`nGitHub hesabiniz henuz bagli degil. Tarayici uzerinden giris baslatiliyor..." -ForegroundColor Yellow
    & $GhExe auth login --hostname github.com --git-protocol https --web
    if ($LASTEXITCODE -ne 0) { throw "GitHub oturum acma iptal edildi veya basarisiz oldu." }
}

$GhUser = (& $GhExe api user --jq '.login').Trim()
if (-not $GhUser) { throw "GitHub kullanici adi okunamadi." }
$FullRepo = "$GhUser/$RepoName"
Write-Host "Bagli GitHub Hesabi: $GhUser | Hedef Depo: $FullRepo" -ForegroundColor Green

if (-not $Version) {
    $Version = Read-Host "Yayinlanacak surum numarasini girin (orn: 2.1.0)"
}
$Version = $Version.Trim().TrimStart('v', 'V')
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Gecersiz surum formati: '$Version' (orn: 2.1.0 olmali)."
}

if (-not $ReleaseNotes) {
    $ReleaseNotes = Read-Host "Bu surumdeki yenilikleri kisaca yazin (Enter ile varsayilan)"
    if (-not $ReleaseNotes) {
        $ReleaseNotes = "FSMVU Mevzuat Asistani v$Version guncellemesi (guncel mevzuat, duyuru ve iyilestirmeler)."
    }
}

if (-not $SkipBuild) {
    & (Join-Path $ScriptDir 'build_installer.ps1') -Version $Version -GithubRepo $FullRepo -ReleaseNotes $ReleaseNotes
    if ($LASTEXITCODE -ne 0) { throw "Build basarisiz oldu." }
}

$SetupPath = Join-Path $RootDir "Kurulum_Paketi\FSMVU_Mevzuat_Asistani_Kurulum_v$Version.exe"
$ManifestPath = Join-Path $RootDir "Kurulum_Paketi\update.json"
if (-not (Test-Path $SetupPath) -or -not (Test-Path $ManifestPath)) {
    throw "Setup EXE veya update.json bulunamadi."
}

Push-Location $RootDir
try {
    if (-not (Test-Path '.git')) {
        git init -b main
    }

    # Ensure git user identity is set locally
    if (-not (git config user.name)) { git config user.name $GhUser }
    if (-not (git config user.email)) { git config user.email "$GhUser@users.noreply.github.com" }

    git add -A
    $status = git status --porcelain
    if ($status) {
        git commit -m "Release v$Version`: $ReleaseNotes"
    }

    # Create public repo if it does not exist yet
    if ((Invoke-NativeQuiet -File $GhExe -ArgList @('repo', 'view', $FullRepo)) -ne 0) {
        Write-Host "GitHub deposu olusturuluyor (Public): $FullRepo ..." -ForegroundColor Cyan
        $prevEap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        & $GhExe repo create $RepoName --public --source=. --remote=origin --description "FSMVU Ogrenci Isleri Mevzuat, Prosedur, Canli Duyuru ve E-Posta Masustu Asistani (0 TL)" --push
        $rc = $LASTEXITCODE; $ErrorActionPreference = $prevEap
        if ($rc -ne 0) { throw "GitHub deposu olusturulamadi." }
    } else {
        $hasOrigin = (git remote) -contains 'origin'
        if (-not $hasOrigin) {
            git remote add origin "https://github.com/$FullRepo.git"
        }
        $prevEap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        git push -u origin main
        $rc = $LASTEXITCODE; $ErrorActionPreference = $prevEap
        if ($rc -ne 0) { throw "git push basarisiz oldu." }
    }

    # Upload to existing release or create new release
    if ((Invoke-NativeQuiet -File $GhExe -ArgList @('release', 'view', "v$Version", '--repo', $FullRepo)) -eq 0) {
        Write-Host "Mevcut v$Version surumu guncelleniyor..." -ForegroundColor Yellow
        $prevEap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        & $GhExe release upload "v$Version" $SetupPath $ManifestPath --repo $FullRepo --clobber
        $rc = $LASTEXITCODE; $ErrorActionPreference = $prevEap
        if ($rc -ne 0) { throw "GitHub Release yuklemesi basarisiz oldu." }
    } else {
        Write-Host "GitHub Release v$Version olusturuluyor ve Setup EXE yukleniyor (103 MB)..." -ForegroundColor Cyan
        $prevEap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        & $GhExe release create "v$Version" $SetupPath $ManifestPath `
            --repo $FullRepo `
            --title "FSMVÜ Mevzuat Asistanı v$Version" `
            --notes $ReleaseNotes `
            --latest
        $rc = $LASTEXITCODE; $ErrorActionPreference = $prevEap
        if ($rc -ne 0) { throw "GitHub Release yayinlanamadi." }
    }

    Write-Host "`n==================================================================" -ForegroundColor Green
    Write-Host " [TAMAMLANDI] v$Version GitHub'da yayinlandi!" -ForegroundColor Green
    Write-Host " Indirme Sayfasi: https://github.com/$FullRepo/releases/latest" -ForegroundColor Green
    Write-Host " Personel bilgisayarlari bir sonraki acilista otomatik gorecektir!" -ForegroundColor Green
    Write-Host "==================================================================" -ForegroundColor Green
} finally {
    Pop-Location
}
