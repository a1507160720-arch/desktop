param(
    [string]$OutputPath,
    [switch]$Regression,
    [switch]$Design,
    [switch]$Offline
)

$ErrorActionPreference = 'Stop'
if (!$OutputPath) { $OutputPath = Join-Path $PSScriptRoot $(if ($Regression) { 'Regression.exe' } else { 'DailyWorkDesk.exe' }) }
if (!$Offline) {
    & (Join-Path $PSScriptRoot 'src/Workbench/build.ps1') -OutputPath $OutputPath -Regression:$Regression -Design:$Design
    return
}
if ($Design) { throw 'The design build is only available for the workbench profile.' }
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$references = @('System.Xaml.dll', 'System.Web.Extensions.dll', 'WPF/WindowsBase.dll', 'WPF/PresentationCore.dll', 'WPF/PresentationFramework.dll', 'WPF/UIAutomationTypes.dll')
foreach ($file in @('csc.exe') + $references) {
    if (-not (Test-Path -LiteralPath (Join-Path $framework $file))) {
        throw "Missing Windows .NET Framework tool or assembly: $file"
    }
}
$output = [IO.Path]::GetFullPath($OutputPath)
$arguments = @('/nologo', '/target:winexe', '/platform:x64', '/langversion:5', '/codepage:65001', '/optimize+', '/warn:4', "/out:$output")
$arguments += $references | ForEach-Object { '/r:' + (Join-Path $framework $_) }
$arguments += Get-ChildItem -LiteralPath @((Join-Path $PSScriptRoot 'src/Core'), (Join-Path $PSScriptRoot 'src/Desktop')) `
    -Filter '*.cs' -File | Sort-Object FullName | Select-Object -ExpandProperty FullName
if ($Regression) {
    $arguments[1] = '/target:exe'
    $arguments += '/main:DailyWorkDesk.Regression'
    $arguments += Join-Path $PSScriptRoot 'tests/Regression.cs'
}
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw "C# build failed (exit $LASTEXITCODE)" }
