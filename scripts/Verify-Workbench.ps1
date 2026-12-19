param(
    [string]$Python = 'python',
    [string]$ScratchRoot = [IO.Path]::GetTempPath(),
    [switch]$DesktopSmoke
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$parent = (Resolve-Path -LiteralPath $ScratchRoot).Path.TrimEnd('\')
$folder = Join-Path $parent ('DWD-verify-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($folder)
try {
    $candidate = Join-Path $folder 'DailyWorkDesk.exe'
    & (Join-Path $root 'build.ps1') -OutputPath $candidate
    $stderr = Join-Path $folder 'worker.stderr'
    $stdout = Join-Path $folder 'worker.stdout'
    $worker = Start-Process -FilePath $candidate -ArgumentList @('--conversation-worker','--once') -WorkingDirectory $folder `
        -NoNewWindow -Wait -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    if ($worker.ExitCode -ne 1 -or (Get-Item -LiteralPath $stderr).Length -eq 0) {
        throw 'An unconfigured workspace did not reject an unsolicited worker start.'
    }
    Push-Location (Join-Path $root 'src/Workbench')
    try {
        & $Python -B -m unittest discover -s tests -v
        if ($LASTEXITCODE -ne 0) { throw 'Gemini binding recovery regressions failed.' }
    }
    finally { Pop-Location }
    $regression = Join-Path $folder 'Regression.exe'
    & (Join-Path $root 'build.ps1') -Regression -OutputPath $regression
    Push-Location $folder
    try {
        foreach ($case in @('--task-group-picker-refresh-regression', '--task-group-regression', '--dot-notice-regression', '--dot-multiple-attachment-regression',
                '--workbuddy-readiness-regression', '--workbuddy-interleaved-regression', '--web-backend-identity-regression')) {
            & $regression $case
            if ($LASTEXITCODE -ne 0) { throw "Regression failed: $case" }
        }
    } finally { Pop-Location }
    if ($DesktopSmoke -or $env:GITHUB_ACTIONS -eq 'true') {
        & (Join-Path $PSScriptRoot 'Test-OfflineStartup.ps1') -Executable $candidate -ScratchRoot $parent
    }
}
finally {
    $absolute = [IO.Path]::GetFullPath($folder)
    if ([IO.Path]::GetDirectoryName($absolute) -eq $parent -and
        [IO.Path]::GetFileName($absolute) -match '^DWD-verify-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $absolute -Recurse -Force
    }
}
