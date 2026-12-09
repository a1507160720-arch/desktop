$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$files = @(& git -C $root -c core.quotepath=false ls-files --cached --others --exclude-standard | Sort-Object -Unique)
if ($LASTEXITCODE -ne 0 -or $files.Count -eq 0) { throw 'Could not enumerate public repository files.' }
$approved = '^(?:\.gitignore|(?:README|THIRD_PARTY_NOTICES)\.md|LICENSE|(?:build|verify)\.ps1|\.github/workflows/[a-z-]+\.yml|src/(?:Core|Desktop)/[A-Za-z.]+\.cs|src/Workbench/(?:[A-Za-z.]+\.(?:cs|py|cjs|xaml|ps1)|assets/DailyWorkDesk(?:-Design)?\.ico|tests/test_[a-z_]+\.py)|tests/[A-Za-z]+\.cs|(?:samples|scripts)/[A-Za-z-]+\.ps1)$'
$secrets = @(
    '(?i)\b(?:sk-(?:proj-)?[a-z0-9_-]{20,}|gh[pousr]_[a-z0-9]{30,}|github_pat_[a-z0-9_]{35,}|AIza[a-z0-9_-]{35})\b',
    '(?i)[a-z]:[\\/](?:Users[\\/]|temp[\\/]DailyWorkDesk|AI-Tools[\\/])',
    '(?i)(?:gemini\.google\.com/app/[a-f0-9]{8,}|codex://thread[s]/[a-f0-9-]{32,}|work-[a-f0-9]{32}\b)',
    '(?i)[a-z0-9._%+-]+@(?:gmail\.com|qq\.com|outlook\.com|163\.com)\b',
    '(?i)(?:hooks\.slack\.com/services/T[A-Z0-9]+/B[A-Z0-9]+/[a-z0-9]+|<@[UW][A-Z0-9]{8,}>|-----BEGIN [A-Z ]*PRIVATE KEY-----|\bkey_[a-z0-9_-]{16,}\b)'
)
foreach ($relative in $files) {
    if ($relative -cnotmatch $approved) { throw "Outside the public source list: $relative" }
    $file = Join-Path $root $relative
    if ((Get-Item -LiteralPath $file).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Linked file in public sources: $relative"
    }
    if ([IO.Path]::GetExtension($file) -eq '.ico') { continue }
    $sourceBody = Get-Content -LiteralPath $file -Raw -Encoding UTF8
    if ($relative -eq 'src/Workbench/tests/test_daily_stall_recovery.py') {
        $sourceBody = $sourceBody.Replace(('https://' + 'gemini.google.com/app/' + 'abcd1234'), 'gemini-fixture')
    }
    if ($relative -eq 'src/Workbench/Regression.cs') {
        $sourceBody = $sourceBody.Replace(('https://' + 'gemini.google.com/app/' + '0123456789abcdef'), 'gemini-fixture')
        $sourceBody = $sourceBody.Replace(('codex://threads/' + '00000000-0000-4000-8000-000000000011'), 'codex-fixture')
        $sourceBody = $sourceBody.Replace(('codex://threads/' + '00000000-0000-4000-8000-000000000012'), 'codex-fixture')
    }
    foreach ($pattern in $secrets) {
        if ($sourceBody -match $pattern) { throw "Private path, identifier, or credential pattern in $relative" }
    }
}
$rootPrefix = $root.TrimEnd('\') + '\'
foreach ($source in Get-ChildItem -LiteralPath (Join-Path $root 'src') -Recurse -File -Filter '*.cs') {
    $relative = $source.FullName.Substring($rootPrefix.Length).Replace('\', '/')
    if ($relative -cnotin $files) { throw "Build input not covered by public sources: $relative" }
}
Write-Output "Public source audit passed for $($files.Count) files."
