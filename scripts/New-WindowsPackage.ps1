param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../dist'),
    [string]$ScratchRoot = [IO.Path]::GetTempPath(),
    [switch]$CommandLineOnly
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$parent = (Resolve-Path -LiteralPath $ScratchRoot).Path.TrimEnd('\')
$folder = Join-Path $parent ('DailyWorkDesk-package-' + [Guid]::NewGuid().ToString('N'))
$output = [IO.Path]::GetFullPath($OutputDirectory)
$archive = Join-Path $output 'DailyWorkDeskDesktop-v0.4.0-win-x64.zip'
$checksums = "$archive.sha256"
if ((Test-Path -LiteralPath $archive) -or (Test-Path -LiteralPath $checksums)) { throw 'A package already exists in the output directory.' }

& (Join-Path $PSScriptRoot 'Test-PublicSources.ps1') | Out-Host
[void][IO.Directory]::CreateDirectory($folder)
$createdArchive = $false
$createdChecksum = $false
try {
    $exe = Join-Path $folder 'DailyWorkDesk.exe'
    & (Join-Path $root 'build.ps1') -OutputPath $exe
    $startup = & (Join-Path $PSScriptRoot 'Test-OfflineStartup.ps1') -Executable $exe -ScratchRoot $parent -CommandLineOnly:$CommandLineOnly
    # Package only the named files, even when a local samples folder contains ignored data.
    foreach ($name in @('README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md')) {
        Copy-Item -LiteralPath (Join-Path $root $name) -Destination $folder
    }
    $samples = [IO.Directory]::CreateDirectory((Join-Path $folder 'samples'))
    Copy-Item -LiteralPath (Join-Path $root 'samples/New-DemoData.ps1') -Destination $samples.FullName
    $pendingArchive = Join-Path $folder 'package.zip'
    $entries = @('DailyWorkDesk.exe', 'README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'samples') | ForEach-Object { Join-Path $folder $_ }
    Compress-Archive -LiteralPath $entries -DestinationPath $pendingArchive
    $digest = (Get-FileHash -LiteralPath $pendingArchive -Algorithm SHA256).Hash.ToLowerInvariant()
    $pendingChecksum = Join-Path $folder 'package.sha256'
    [IO.File]::WriteAllText($pendingChecksum, "$digest  $([IO.Path]::GetFileName($archive))`n", [Text.UTF8Encoding]::new($false))
    [void][IO.Directory]::CreateDirectory($output)
    [IO.File]::Copy($pendingArchive, $archive)
    $createdArchive = $true
    [IO.File]::Copy($pendingChecksum, $checksums)
    $createdChecksum = $true
    [pscustomobject]@{ archive = $archive; sha256 = $digest; startup = $startup }
}
catch {
    if ($createdChecksum) { Remove-Item -LiteralPath $checksums }
    if ($createdArchive) { Remove-Item -LiteralPath $archive }
    throw
}
finally {
    $absolute = [IO.Path]::GetFullPath($folder)
    if ([IO.Path]::GetDirectoryName($absolute) -eq $parent -and
        [IO.Path]::GetFileName($absolute) -match '^DailyWorkDesk-package-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $absolute -Recurse -Force
    }
}
