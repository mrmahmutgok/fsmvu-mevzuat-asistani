<#
.SYNOPSIS
    Pre-commit / CI secret & PII scanner for public repo mrmahmutgok/fsmvu-mevzuat-asistani.
    Exits 0 ONLY when zero secrets, forbidden files, or real student PII are tracked or staged.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Push-Location $RepoRoot

try {
    $violations = New-Object System.Collections.Generic.List[string]

    # Collect tracked + untracked non-ignored files from git with UTF-8 paths
    $gitFiles = @(& git -c core.quotepath=false ls-files --cached --others --exclude-standard 2>$null)
    if ($LASTEXITCODE -ne 0) {
        throw "git ls-files failed."
    }

    # 1. Forbidden file patterns that must NEVER be tracked or non-ignored
    $forbiddenFilePatterns = @(
        '^\.env($|\.(?!example$))',
        '(^|/)BuildSecrets\.g\.cs$',
        '(^|/)\.secrets/',
        '(^|/)token.*\.json$',
        'client_secret.*\.json$',
        '(^|/)team-config\.json$',
        '(^|/)B[İI]LG[İI]LER\.txt$',
        '\.(key|pem|pfx)$'
    )

    foreach ($rel in $gitFiles) {
        $norm = $rel.Replace('\', '/')
        foreach ($fp in $forbiddenFilePatterns) {
            if ($norm -match $fp) {
                $violations.Add("FORBIDDEN_FILE: $norm (matched $fp)")
            }
        }
    }

    # 2. Secret & PII content regex patterns (build tokens dynamically so scanner doesn't trigger itself)
    $pAiza = 'AIza' + '[0-9A-Za-z_\-]{20,}'
    $pAq = '\bAQ\.' + '[0-9A-Za-z_.\-]{20,}'
    $pGocspx = 'GOCSPX-' + '[0-9A-Za-z_\-]{10,}'
    $pGhPat = '(?:ghp_|github_pat_)' + '[0-9A-Za-z_]{20,}'
    $pGroqKey = '\bgsk_' + '[0-9A-Za-z]{20,}'
    $pOpenRouterKey = '\bsk-or-v1-' + '[0-9A-Za-z]{20,}'
    $pGoogleTok = '(?:ya29\.|1//)' + '[0-9A-Za-z_\-]{25,}'
    $pPrivKey = '-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----'
    $pStuMail = '[A-Za-z0-9._%+\-]+@stu\.fsm\.edu\.tr'

    $contentRules = @(
        @{ Name = "GOOGLE_API_KEY_AIZA"; Pattern = $pAiza },
        @{ Name = "GOOGLE_AI_STUDIO_KEY_AQ"; Pattern = $pAq },
        @{ Name = "GOOGLE_OAUTH_CLIENT_SECRET"; Pattern = $pGocspx },
        @{ Name = "GITHUB_PERSONAL_TOKEN"; Pattern = $pGhPat },
        @{ Name = "GROQ_API_KEY"; Pattern = $pGroqKey },
        @{ Name = "OPENROUTER_API_KEY"; Pattern = $pOpenRouterKey },
        @{ Name = "GOOGLE_OAUTH_TOKEN"; Pattern = $pGoogleTok },
        @{ Name = "PRIVATE_KEY_BLOCK"; Pattern = $pPrivKey },
        @{ Name = "REAL_STUDENT_EMAIL"; Pattern = $pStuMail },
        @{ Name = "LEAKED_SCREENSHOT_STUDENT_NO"; Pattern = '\b(?:2340022025|2428011011)\b' }
    )

    $textExts = @('.cs', '.js', '.ts', '.html', '.css', '.json', '.md', '.txt', '.py', '.ps1', '.yml', '.yaml', '.gs', '.iss', '.csproj', '.xml', '.bat', '.example')
    $allowSyntheticStuIn = @('desktop_app/Program.cs', 'desktop_app/Services/KvkkMaskingService.cs', 'desktop_app/Services/GoogleWorkspaceService.cs', 'desktop_app/wwwroot/index.html', 'desktop_app/wwwroot/app.js')

    foreach ($rel in $gitFiles) {
        $norm = $rel.Replace('\', '/')
        if ($norm -eq 'scripts/secret-scan.ps1') { continue }
        $full = Join-Path $RepoRoot $rel
        if (-not (Test-Path $full -PathType Leaf)) { continue }
        $ext = [System.IO.Path]::GetExtension($full).ToLowerInvariant()
        if ($textExts -notcontains $ext) { continue }
        if ((Get-Item $full).Length -gt 8MB) { continue }

        $content = [System.IO.File]::ReadAllText($full, [System.Text.Encoding]::UTF8)
        foreach ($rule in $contentRules) {
            $matches = [System.Text.RegularExpressions.Regex]::Matches($content, $rule.Pattern)
            foreach ($m in $matches) {
                $val = $m.Value
                if ($rule.Name -eq "REAL_STUDENT_EMAIL") {
                    # Allow only clearly synthetic placeholder emails in whitelisted demo/test files
                    if (($allowSyntheticStuIn -contains $norm) -and ($val -match '^(ornek|test|demo|ogrenci|ad\.soyad|ahmet\.yilmaz|ahmet\.demir|ayse\.yilmaz|test\.ogrenci|ornek\.ogrenci|dummy)@stu\.fsm\.edu\.tr$')) { continue }
                }
                if ($rule.Name -eq "GOOGLE_OAUTH_CLIENT_SECRET" -and $val -match 'YOUR_INTERNAL') { continue }
                $snippet = if ($val.Length -gt 14) { $val.Substring(0, 10) + "..." } else { $val }
                $violations.Add("$($rule.Name) in $norm ($snippet)")
            }
        }
    }

    if ($violations.Count -gt 0) {
        Write-Host "SECRET-SCAN FAILED ($($violations.Count) violation(s)):" -ForegroundColor Red
        foreach ($v in $violations) {
            Write-Host "  [!] $v" -ForegroundColor Red
        }
        exit 1
    }

    Write-Host "SECRET-SCAN CLEAN: $($gitFiles.Count) files verified (0 secrets, 0 forbidden files, 0 student PII)." -ForegroundColor Green
    exit 0
}
finally {
    Pop-Location
}
