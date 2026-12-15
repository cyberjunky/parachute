<#
.SYNOPSIS
    Runs the tests and builds the app into artifacts\publish\<rid>, with .NET and the Windows App SDK included.

.DESCRIPTION
    This file is the same in Conduit, Jettison and Parachute: change it in all of them. It builds every program
    in src, except Setup, which msix.ps1 builds. The name and version come from Directory.Build.props.

.EXAMPLE
    .\publish.ps1
    .\publish.ps1 -Runtime all -SkipTests
#>
[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64', 'all')]
    [string] $Runtime = 'win-x64',
    [ValidateSet('Release', 'Debug')]
    [string] $Configuration = 'Release',
    [switch] $SkipTests
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-Dotnet {
    # A simple function (no [Parameter]): arguments such as -p:Platform=x64 must reach dotnet unparsed.
    Write-Host "> dotnet $args" -ForegroundColor DarkGray
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE." }
}

Push-Location $PSScriptRoot   # so that global.json is used
try {
    $properties = ([xml](Get-Content Directory.Build.props)).Project.PropertyGroup
    $name = $properties.Product
    # The app comes last: its Windows App SDK files are added to what the other programs share with it.
    $programs = Get-ChildItem src\*\*.csproj -Exclude *.Setup.csproj |
        Where-Object { Select-String -Path $_ -Pattern '<OutputType>(Win)?Exe<' -Quiet } | Sort-Object { $_.Name -like '*.App.csproj' }

    if (-not $SkipTests) {
        foreach ($tests in Get-ChildItem tests\*\*.csproj) { Invoke-Dotnet test --project $tests.FullName -c $Configuration -p:Platform=x64 }
    }

    foreach ($rid in $(if ($Runtime -eq 'all') { 'win-x64', 'win-arm64' } else { $Runtime })) {
        $platform = if ($rid -eq 'win-arm64') { 'ARM64' } else { 'x64' }
        $out = Join-Path $PSScriptRoot "artifacts\publish\$rid"
        if (Test-Path $out) {
            # Check first, so that a running program does not lose half of its files.
            foreach ($exe in Get-ChildItem $out -Filter *.exe) {
                try { [IO.File]::Open($exe.FullName, 'Open', 'ReadWrite', 'None').Dispose() }
                catch { throw "$($exe.FullName) is in use. Close it and try again." }
            }
            Get-ChildItem $out -Force | Remove-Item -Recurse -Force   # not the folder itself: File Explorer may show it
        }
        foreach ($program in $programs) {
            Invoke-Dotnet publish $program.FullName -c $Configuration -r $rid "-p:Platform=$platform" "-p:RuntimeIdentifiers=$rid" `
                --self-contained -p:PublishReadyToRun=true -p:DebugType=none -p:GenerateDocumentationFile=false -o $out
        }
        if (-not (Test-Path "$out\$name.exe")) { throw "$name.exe is missing from $out." }
        Write-Host "$name $($properties.Version) is in $out" -ForegroundColor Green
    }
}
finally { Pop-Location }
