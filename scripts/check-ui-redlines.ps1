<#
.SYNOPSIS
    Automated UI & frontend redline verification for AutoFan Tuner.
    Runs locally and inside GitHub Actions CI (.github/workflows/ci.yml).
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

$failures = [System.Collections.Generic.List[string]]::new()

function Add-Failure([string]$message) {
    $failures.Add($message)
    Write-Host "[FAIL] $message" -ForegroundColor Red
}

try {
    Write-Host "=== 1. JavaScript Syntax Checks (node --check) ==="
    $jsFiles = @(
        "src/AutoFanTuner.App/wwwroot/app.js",
        "src/AutoFanTuner.App/wwwroot/charts.js",
        "mobile-web/mic.js",
        "mobile-web/functions/api/signal.js",
        "relay-docker/server.mjs"
    )

    foreach ($rel in $jsFiles) {
        if (-not (Test-Path $rel)) {
            Add-Failure "Missing expected JS file: $rel"
            continue
        }
        $out = & node --check $rel 2>&1
        if ($LASTEXITCODE -ne 0) {
            Add-Failure "JS syntax check failed for ${rel}: $out"
        } else {
            Write-Host "[OK]   node --check $rel"
        }
    }

    # Check inline <script> block inside mobile.html
    $mobileHtmlPath = "src/AutoFanTuner.App/wwwroot/mobile.html"
    if (Test-Path $mobileHtmlPath) {
        $html = Get-Content -Raw -Encoding UTF8 $mobileHtmlPath
        $m = [regex]::Match($html, '<script>([\s\S]*?)</script>')
        if (-not $m.Success) {
            Add-Failure "No inline <script> block found in $mobileHtmlPath"
        } else {
            $tmpJs = Join-Path ([System.IO.Path]::GetTempPath()) "autofan_mobile_inline_check.js"
            try {
                [System.IO.File]::WriteAllText($tmpJs, $m.Groups[1].Value, [System.Text.UTF8Encoding]::new($false))
                $out = & node --check $tmpJs 2>&1
                if ($LASTEXITCODE -ne 0) {
                    Add-Failure "Inline <script> syntax check failed for ${mobileHtmlPath}: $out"
                } else {
                    Write-Host "[OK]   node --check inline <script> in $mobileHtmlPath"
                }
            } finally {
                if (Test-Path $tmpJs) { Remove-Item $tmpJs -Force -ErrorAction SilentlyContinue }
            }
        }
    }

    Write-Host ""
    Write-Host "=== 2. Zero-Emoji Guardrail ==="
    # Detect surrogate-pair emoji blocks (U+1F000..U+1FAFF), Dingbats/Misc Symbols (U+2600..U+27BF), and Variation Selector-16 (U+FE0F)
    $emojiRegex = [regex]'([\uD83C-\uD83E][\uDC00-\uDFFF]|[\u2600-\u27BF]|\uFE0F)'
    $emojiCheckFiles = @(
        "src/AutoFanTuner.App/wwwroot/index.html",
        "src/AutoFanTuner.App/wwwroot/styles.css",
        "src/AutoFanTuner.App/wwwroot/app.js",
        "src/AutoFanTuner.App/wwwroot/charts.js",
        "src/AutoFanTuner.App/wwwroot/mobile.html",
        "README.md",
        "CONTRIBUTING.md",
        "AGENTS.md"
    )

    foreach ($rel in $emojiCheckFiles) {
        if (-not (Test-Path $rel)) { continue }
        $lines = Get-Content -Encoding UTF8 $rel
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($emojiRegex.IsMatch($lines[$i])) {
                Add-Failure "Forbidden emoji/symbol detected in ${rel}:$($i + 1) -> $($lines[$i].Trim())"
            }
        }
    }
    Write-Host "[OK]   Zero-emoji scan finished"

    Write-Host ""
    Write-Host "=== 3. Forbidden UI Copy Guardrail ==="
    $uiCopyFiles = @(
        "src/AutoFanTuner.App/wwwroot/index.html",
        "src/AutoFanTuner.App/wwwroot/app.js",
        "src/AutoFanTuner.App/wwwroot/charts.js",
        "src/AutoFanTuner.App/wwwroot/mobile.html"
    )
    $forbiddenTerms = @(
        @{ Term = (-join [char[]]@(0x5360, 0x7A7A, 0x6BD4)); Reason = "Use '转速' / '%' instead of forbidden term" },
        @{ Term = (-join [char[]]@(0x8BD5, 0x8F6C)); Reason = "Use '吹一下' instead of forbidden term" }
    )

    foreach ($rel in $uiCopyFiles) {
        if (-not (Test-Path $rel)) { continue }
        $lines = Get-Content -Encoding UTF8 $rel
        for ($i = 0; $i -lt $lines.Count; $i++) {
            $line = $lines[$i]
            # Skip pure single-line JS/HTML comments so code explanations never false-trigger
            if ($line.TrimStart().StartsWith("//") -or $line.TrimStart().StartsWith("<!--")) { continue }
            foreach ($rule in $forbiddenTerms) {
                if ($line.Contains($rule.Term)) {
                    Add-Failure "Forbidden UI copy '$($rule.Term)' in ${rel}:$($i + 1) ($($rule.Reason))"
                }
            }
        }
    }
    Write-Host "[OK]   Forbidden UI copy scan finished"

    Write-Host ""
    Write-Host "=== 4. Material 3 Light Palette Guardrail (White / Black / Grey / Blue ONLY) ==="
    $paletteFiles = @(
        "src/AutoFanTuner.App/wwwroot/styles.css",
        "src/AutoFanTuner.App/wwwroot/charts.js",
        "src/AutoFanTuner.App/wwwroot/mobile.html"
    )
    $hexRegex = [regex]'#([0-9a-fA-F]{6}|[0-9a-fA-F]{3})\b'

    foreach ($rel in $paletteFiles) {
        if (-not (Test-Path $rel)) { continue }
        $text = Get-Content -Raw -Encoding UTF8 $rel
        $matches = $hexRegex.Matches($text)
        foreach ($m in $matches) {
            $hex = $m.Groups[1].Value
            if ($hex.Length -eq 3) {
                $r = [Convert]::ToInt32("$($hex[0])$($hex[0])", 16)
                $g = [Convert]::ToInt32("$($hex[1])$($hex[1])", 16)
                $b = [Convert]::ToInt32("$($hex[2])$($hex[2])", 16)
            } else {
                $r = [Convert]::ToInt32($hex.Substring(0, 2), 16)
                $g = [Convert]::ToInt32($hex.Substring(2, 2), 16)
                $b = [Convert]::ToInt32($hex.Substring(4, 2), 16)
            }

            $maxC = [Math]::Max($r, [Math]::Max($g, $b))
            $minC = [Math]::Min($r, [Math]::Min($g, $b))
            $isNeutral = ($maxC - $minC) -le 12
            $isGoogleBlueFamily = ($b -gt $r) -and ($b -ge $g) -and ($g -ge $r)

            if (-not ($isNeutral -or $isGoogleBlueFamily)) {
                Add-Failure "Non-palette color #$hex (R=$r,G=$g,B=$b) found in $rel. Only White/Black/Grey/Blue are allowed."
            }
        }
    }
    Write-Host "[OK]   Material 3 Light palette scan finished"

    if ($failures.Count -gt 0) {
        Write-Host ""
        Write-Host "UI redline check FAILED with $($failures.Count) violation(s)." -ForegroundColor Red
        exit 1
    }

    Write-Host ""
    Write-Host "All JS syntax and UI redline checks PASSED." -ForegroundColor Green
    exit 0
}
finally {
    Pop-Location
}
