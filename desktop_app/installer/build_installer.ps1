[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [string]$GithubRepo = "mrmahmutgok/fsmvu-mevzuat-asistani",
    [string]$ReleaseNotes = "İlk kararlı sürüm (v1.0.0): 50 resmî FSMVÜ mevzuat belgesi, 20+ otomatik canlı duyuru, 2026-2027 Akademik Takvim, @fsm.edu.tr E-Posta Merkezi, ekran görüntüsü KVKK sansürlü sohbet, çift yönlü KVKK maskeleme, çift hesaplı NotebookLM ve GitHub otomatik güncelleme.",
    [switch]$SkipSourcePreindex
)

$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$DesktopDir = Split-Path -Parent $ScriptDir
$RootDir = Split-Path -Parent $DesktopDir
$Csproj = Join-Path $DesktopDir 'FsmvuMevzuatAsistani.csproj'
$IssFile = Join-Path $ScriptDir 'FsmvuSetup.iss'
$PublishDir = Join-Path $DesktopDir 'bin\Release\net10.0-windows\win-x64\publish'
$OutDir = Join-Path $RootDir 'Kurulum_Paketi'

# Sync version in .csproj automatically
$csprojText = Get-Content $Csproj -Raw -Encoding UTF8
$csprojText = [regex]::Replace($csprojText, '<Version>[^<]+</Version>', "<Version>$Version</Version>")
$csprojText = [regex]::Replace($csprojText, '<AssemblyVersion>[^<]+</AssemblyVersion>', "<AssemblyVersion>$Version.0</AssemblyVersion>")
$csprojText = [regex]::Replace($csprojText, '<FileVersion>[^<]+</FileVersion>', "<FileVersion>$Version.0</FileVersion>")
[System.IO.File]::WriteAllText($Csproj, $csprojText, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "=== 1/5: Ikon, Corpus ve Canli Duyurular Hazirlaniyor (v$Version) ===" -ForegroundColor Cyan
if (-not $SkipSourcePreindex) {
    Push-Location $RootDir
    try {
        uv run --with pillow --with pypdf python scripts/prepare_desktop_assets.py
        if ($LASTEXITCODE -ne 0) { throw 'prepare_desktop_assets.py basarisiz oldu.' }
    } finally {
        Pop-Location
    }
}

Write-Host "=== 2/5: .NET 10 Self-Contained Release Derleniyor (v$Version) ===" -ForegroundColor Cyan
if (Test-Path $PublishDir) { Remove-Item -Recurse -Force $PublishDir }
dotnet publish $Csproj -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -o $PublishDir
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish basarisiz oldu.' }

Write-Host "=== 3/5: Derlenen EXE Otomatik Self-Test Calistiriliyor ===" -ForegroundColor Cyan
$ExePath = Join-Path $PublishDir 'FSMVU_Mevzuat_Asistani.exe'
$proc = Start-Process -FilePath $ExePath -ArgumentList '--self-test' -Wait -PassThru -NoNewWindow
$report = Join-Path $env:TEMP 'fsmvu_selftest_report.txt'
if (Test-Path $report) { Get-Content $report -Encoding UTF8 | Write-Host }
if ($proc.ExitCode -ne 0) { throw "Self-test basarisiz oldu (ExitCode=$($proc.ExitCode))." }

Write-Host "=== 4/5: Tek Parca Windows 10/11 Setup EXE Olusturuluyor ===" -ForegroundColor Cyan
$Iscc = @(
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $Iscc) { throw 'Inno Setup 6 (ISCC.exe) bulunamadi.' }

& $Iscc "/DMyAppVersion=$Version" $IssFile
if ($LASTEXITCODE -ne 0) { throw 'ISCC derlemesi basarisiz oldu.' }

$SetupName = "FSMVU_Mevzuat_Asistani_Kurulum_v$Version.exe"
$OutSetup = Join-Path $OutDir $SetupName
if (-not (Test-Path $OutSetup)) { throw "Beklenen kurulum dosyasi olusturulamadi: $OutSetup" }

Write-Host "=== 5/5: SHA-256 Hesaplaniyor ve GitHub update.json Uretiliyor ===" -ForegroundColor Cyan
$fi = Get-Item $OutSetup
$sha256 = (Get-FileHash -Path $OutSetup -Algorithm SHA256).Hash.ToLowerInvariant()
$manifest = [ordered]@{
    version        = $Version
    releaseDate    = (Get-Date).ToString('yyyy-MM-dd')
    downloadUrl    = "https://github.com/$GithubRepo/releases/download/v$Version/$SetupName"
    sha256         = $sha256
    sizeBytes      = $fi.Length
    releaseNotes   = $ReleaseNotes
    releasePageUrl = "https://github.com/$GithubRepo/releases/tag/v$Version"
}
$manifestPath = Join-Path $OutDir 'update.json'
$manifestJson = $manifest | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($manifestPath, $manifestJson, (New-Object System.Text.UTF8Encoding($false)))

$mb = [math]::Round($fi.Length / 1MB, 2)
Write-Host "`n[BASARILI] Setup EXE: $($fi.FullName) ($mb MB)" -ForegroundColor Green
Write-Host "[BASARILI] Manifest : $manifestPath (SHA256: $sha256)" -ForegroundColor Green
