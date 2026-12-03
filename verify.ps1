param([string]$CandidatePath, [string]$ScratchRoot = [IO.Path]::GetTempPath(), [switch]$DataOnly)

$ErrorActionPreference = 'Stop'
$testParent = [IO.Path]::GetFullPath($ScratchRoot)
$testPrefix = 'DailyWorkDesk ' + [char]0x6D4B + [char]0x8BD5 + ' '
$runPath = Join-Path $testParent ($testPrefix + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($runPath)
try {
    $candidate = Join-Path $runPath 'DailyWorkDesk.exe'
    $regression = Join-Path $runPath 'Regression.exe'
    & (Join-Path $PSScriptRoot 'build.ps1') -Offline -OutputPath $candidate
    & (Join-Path $PSScriptRoot 'build.ps1') -Offline -OutputPath $regression -Regression
    $stdout = Join-Path $runPath 'regression.stdout'
    $stderr = Join-Path $runPath 'regression.stderr'
    $arguments = @{ FilePath = $regression; WorkingDirectory = $runPath; NoNewWindow = $true;
        Wait = $true; PassThru = $true; RedirectStandardOutput = $stdout; RedirectStandardError = $stderr }
    if ($DataOnly) { $arguments.ArgumentList = '--data-only' }
    $run = Start-Process @arguments
    $testResult = Get-Content -LiteralPath $stdout -Encoding UTF8
    if ($run.ExitCode -ne 0) { throw ("Regression failed (exit {0}): {1}" -f $run.ExitCode, (Get-Content -LiteralPath $stderr -Raw -Encoding UTF8)) }
    if ($CandidatePath) { Copy-Item -LiteralPath $candidate -Destination $CandidatePath }
    [pscustomobject]@{
        result = ($testResult -join [Environment]::NewLine)
        mode = $(if ($DataOnly) { 'data' } else { 'desktop' })
        sha256 = (Get-FileHash -LiteralPath $candidate).Hash
        bytes = (Get-Item -LiteralPath $candidate).Length
    }
}
finally {
    $resolved = [IO.Path]::GetFullPath($runPath)
    if ([IO.Path]::GetDirectoryName($resolved) -eq $testParent.TrimEnd('\') -and
        [IO.Path]::GetFileName($resolved) -match ('^' + [regex]::Escape($testPrefix) + '[0-9a-f]{32}$')) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
