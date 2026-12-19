param(
    [Parameter(Mandatory)][string]$Executable,
    [string]$ScratchRoot = [IO.Path]::GetTempPath(),
    [switch]$CommandLineOnly
)

$ErrorActionPreference = 'Stop'
$binary = (Resolve-Path -LiteralPath $Executable).Path
$parent = (Resolve-Path -LiteralPath $ScratchRoot).Path.TrimEnd('\')
$prefix = 'DailyWorkDesk startup ' + [char]0x6D4B + [char]0x8BD5 + ' '
$folder = Join-Path $parent ($prefix + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($folder)
$candidate = Join-Path $folder 'DailyWorkDesk.exe'
$appProcess = $null

function Get-StartupSnapshot {
    $runEntries = foreach ($key in @('HKCU:\Software\Microsoft\Windows\CurrentVersion\Run',
            'HKCU:\Software\Microsoft\Windows\CurrentVersion\RunOnce')) {
        if (Test-Path -LiteralPath $key) {
            $item = Get-Item -LiteralPath $key
            foreach ($name in $item.GetValueNames()) {
                "$key/$name=$($item.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames))"
            }
        }
    }
    $shortcutFolder = [Environment]::GetFolderPath([Environment+SpecialFolder]::Startup)
    $shortcuts = foreach ($item in Get-ChildItem -LiteralPath $shortcutFolder -File -Force) {
        "$($item.Name)=$((Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash)"
    }
    return (@($runEntries) + @($shortcuts) | Sort-Object) -join "`n"
}

try {
    Copy-Item -LiteralPath $binary -Destination $candidate
    $startup = Get-StartupSnapshot
    if ($CommandLineOnly) {
        # The desktop session may already contain a live workbench. Never activate it.
        $stdout = Join-Path $folder 'summary.json'
        $stderr = Join-Path $folder 'summary.stderr'
        $appProcess = Start-Process -FilePath $candidate -ArgumentList '--summary' -WorkingDirectory $folder -WindowStyle Hidden -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
        if (!$appProcess.WaitForExit(20000) -or $appProcess.ExitCode -ne 0) { throw 'Fresh workspace summary failed.' }
        $appProcess.WaitForExit()
        $summary = Get-Content -LiteralPath $stdout -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($null -eq $summary.work -or $summary.work.Count -ne 0 -or $summary.changes.Count -ne 0) {
            throw 'The portable app did not read an empty workspace.'
        }
        if ((Get-StartupSnapshot) -cne $startup) { throw 'Startup configuration changed.' }
        return [pscustomobject]@{ result = 'PASS'; mode = 'command-line'; workItems = 0; startupConfigurationChanges = 0 }
    }
    $appProcess = Start-Process -FilePath $candidate -WorkingDirectory $folder -WindowStyle Hidden -PassThru
    if (!$appProcess.WaitForInputIdle(12000) -or $appProcess.HasExited) { throw 'The desktop app did not reach its message loop.' }

    for ($sample = 1; $sample -le 5; $sample++) {
        $appProcess.Refresh()
        if ($appProcess.HasExited) { throw 'The desktop app exited during the startup check.' }
        $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($appProcess.Id)")
        if ($children.Count) { throw 'Unexpected child process during zero-configuration startup.' }
        $connections = @(Get-NetTCPConnection | Where-Object {
            $_.OwningProcess -eq $appProcess.Id -and $_.RemoteAddress -notin @('0.0.0.0', '::', '::1', '127.0.0.1')
        })
        if ($connections.Count) { throw 'Unexpected external TCP connection during startup.' }
        Start-Sleep -Milliseconds 250
    }
    if ((Get-StartupSnapshot) -cne $startup) { throw 'Startup configuration changed.' }

    $appProcess.Refresh()
    if ($appProcess.MainWindowHandle -eq [IntPtr]::Zero) { $appProcess.WaitForInputIdle(2000) | Out-Null; $appProcess.Refresh() }
    if (!$appProcess.CloseMainWindow() -or !$appProcess.WaitForExit(5000)) { throw 'The test instance did not close cleanly.' }
    $remaining = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($appProcess.Id)")
    if ($remaining.Count) { throw 'A child process remained after the app exited.' }
    if ((Get-StartupSnapshot) -cne $startup) { throw 'Startup configuration changed on exit.' }
    [pscustomobject]@{ result = 'PASS'; processSamples = 5; childProcesses = 0; externalTcpConnections = 0;
        startupConfigurationChanges = 0; workingDirectoryContainsSpaces = $true }
}
finally {
    if ($appProcess -and !$appProcess.HasExited) { $appProcess.Kill(); $appProcess.WaitForExit() }
    $absolute = [IO.Path]::GetFullPath($folder)
    if ([IO.Path]::GetDirectoryName($absolute) -eq $parent -and
        [IO.Path]::GetFileName($absolute) -match ('^' + [regex]::Escape($prefix) + '[0-9a-f]{32}$')) {
        Remove-Item -LiteralPath $absolute -Recurse -Force
    }
}
