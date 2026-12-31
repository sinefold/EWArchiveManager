#Requires -Version 7

param(
    # Self-contained = recipients don't need the .NET runtime installed (bigger exe).
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'
$proj = Join-Path $PSScriptRoot 'EWArchiveGui'

dotnet build -c Release $proj
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

$pubArgs = @('publish', '-c', 'Release', '-r', 'win-x64',
    '-p:PublishSingleFile=true',
    '-o', (Join-Path $proj 'bin/publish'),
    $proj)
if ($SelfContained) { $pubArgs += @('--self-contained', 'true') }
dotnet @pubArgs
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }

$exe = Get-Item (Join-Path $proj 'bin/publish/EWArchiveManager.exe')
try
{
    Copy-Item (Join-Path $proj 'bin/publish/EWArchiveManager.exe') (Join-Path $PSScriptRoot 'EWArchiveManager.exe') -Force
    "OK: {0:N1} MB in bin/publish and repo-root EWArchiveManager.exe" -f ($exe.Length / 1MB)
}
catch
{
    "OK: {0:N1} MB in bin/publish" -f ($exe.Length / 1MB)
    "NOTE: repo-root copy skipped - EWArchiveManager.exe is running; close it and copy manually."
}

$dist = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
$ver = $exe.VersionInfo.ProductVersion
Compress-Archive -Path $exe.FullName,
    (Join-Path $PSScriptRoot 'README.md'),
    (Join-Path $PSScriptRoot 'LICENSE'),
    (Join-Path $PSScriptRoot 'THIRD_PARTY_NOTICES.md'),
    (Join-Path $PSScriptRoot 'docs') `
    -DestinationPath (Join-Path $dist "EWArchiveManager-v$ver.zip") -Force
"ZIP: dist\EWArchiveManager-v$ver.zip"
