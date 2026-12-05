<#
.SYNOPSIS
    Builds the app (Parachute.exe) and the service (ParachuteService.exe) into one folder,
    artifacts\publish\<rid>, which msix.ps1 turns into the installable package.

.DESCRIPTION
    Both programs are published self-contained (.NET runtime and Windows App SDK included),
    so the target computer needs nothing installed. Runs the unit tests first.

.EXAMPLE
    .\publish.ps1
    .\publish.ps1 -Runtime all
    .\publish.ps1 -Runtime win-arm64 -SkipTests
#>
[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64', 'all')]
    [string] $Runtime = 'win-x64',

    [ValidateSet('Release', 'Debug')]
    [string] $Configuration = 'Release',

    # Skip the unit tests that run before publishing.
    [switch] $SkipTests
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'

# Use the SDK that global.json selects; fall back to the default install location if dotnet is not on PATH.
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' }
if (-not (Test-Path $dotnet)) { throw 'The .NET SDK was not found. Install it from https://dot.net and try again.' }

function Invoke-Dotnet {
    # A simple function (no [Parameter]): arguments such as -p:Platform=x64 must reach dotnet unparsed.
    $Arguments = $args
    Write-Host "> dotnet $($Arguments -join ' ')" -ForegroundColor DarkGray
    & $dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed with exit code $LASTEXITCODE." }
}

$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
$runtimes = if ($Runtime -eq 'all') { @('win-x64', 'win-arm64') } else { @($Runtime) }

if (-not $SkipTests) {
    Write-Host 'Running unit tests...' -ForegroundColor Cyan
    # The server tests skip themselves unless PBS_TEST_HOST is set.
    Invoke-Dotnet test --project (Join-Path $root 'tests\Pbs.Core.Tests') -c $Configuration -p:Platform=x64
}

foreach ($rid in $runtimes) {
    $platform = if ($rid -eq 'win-arm64') { 'ARM64' } else { 'x64' }
    $final = Join-Path $artifacts "publish\$rid"
    # Build into a staging folder; the previous output stays usable until the new one is complete.
    $out = Join-Path $artifacts "publish\.staging-$rid"
    Write-Host "Publishing $version for $rid to $final" -ForegroundColor Cyan

    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    New-Item -ItemType Directory -Force $out | Out-Null

    $common = @(
        '-c', $Configuration,
        '-r', $rid,
        "-p:Platform=$platform",
        '--self-contained',
        '-p:PublishReadyToRun=true',     # precompiled code: faster start of the app and the service
        '-p:DebugType=none',             # no .pdb files in the package
        '-p:GenerateDocumentationFile=false',
        '-o', $out
    )
    # Service first, then the app: both bring the same .NET runtime files, and the app's
    # Windows App SDK files are added on top.
    Invoke-Dotnet publish (Join-Path $root 'src\Pbs.Service\Pbs.Service.csproj') @common
    Invoke-Dotnet publish (Join-Path $root 'src\Pbs.App\Pbs.App.csproj') @common

    foreach ($exe in 'Parachute.exe', 'ParachuteService.exe', 'Assets\AppIcon.ico') {
        if (-not (Test-Path (Join-Path $out $exe))) { throw "$exe is missing from $out." }
    }
    if (Test-Path $final) {
        # Rename first: it either succeeds completely or changes nothing. Deleting directly could remove
        # part of a folder that a running copy of the app or service still uses.
        $old = "$final.old-$(Get-Date -Format yyyyMMddHHmmss)"
        $renamed = $true
        try { Rename-Item $final (Split-Path $old -Leaf) -ErrorAction Stop } catch { $renamed = $false }

        if ($renamed) {
            Move-Item $out $final
            Remove-Item $old -Recurse -Force -ErrorAction SilentlyContinue
        }
        else {
            # The folder itself is held open (often an Explorer window showing it). That is fine as long
            # as none of the program files are in use: then update the contents in place.
            $inUse = foreach ($f in 'Parachute.exe', 'ParachuteService.exe', 'Pbs.Core.dll', 'coreclr.dll') {
                $path = Join-Path $final $f
                if (Test-Path $path) {
                    try { [IO.File]::Open($path, 'Open', 'ReadWrite', 'None').Dispose() } catch { $f }
                }
            }
            if ($inUse) {
                throw "Cannot replace $final because the app or service is running from it ($($inUse -join ', ') in use). Exit Parachute (tray icon > Exit), and uninstall or stop the service if it was installed from there. Then run the script again. The new build is ready in $out."
            }
            & robocopy $out $final /MIR /NJH /NJS /NFL /NDL /NP /R:2 /W:1 | Out-Null
            if ($LASTEXITCODE -ge 8) { throw "Updating $final failed (robocopy exit code $LASTEXITCODE). The new build is in $out." }
            Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    else {
        Move-Item $out $final
    }
    $out = $final

    $size = (Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum
    Write-Host ("  {0} files, {1:N0} MB" -f (Get-ChildItem $out -Recurse -File).Count, ($size / 1MB)) -ForegroundColor Green
}

Write-Host 'Done.' -ForegroundColor Cyan
