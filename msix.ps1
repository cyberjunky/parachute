<#
.SYNOPSIS
    Builds a signed MSIX package of Proxmox Backup Client, with the backup service inside it.

.DESCRIPTION
    Packages the published folder (artifacts\publish\<runtime>, made by publish.ps1) as
    artifacts\ProxmoxBackupClient-<version>-<runtime>.msix and signs it with a self-signed certificate.

    The certificate is created once in your certificate store (Current User > Personal) and reused,
    so later packages can update an installed one. Its public part is saved as
    artifacts\ProxmoxBackupClient.cer: a computer must trust it before it installs the package.

    In the package, Windows installs the backup service together with the app (it runs as LocalSystem
    and starts with Windows) and removes it when the app is uninstalled. Jobs, servers and history stay
    in %ProgramData%\ProxmoxBackupClient, so they are shared with a folder install.

    -Install installs the package on this computer, asking for administrator rights:
      - trusts the certificate (Local Computer > Trusted People);
      - removes the service of an older folder install, because both use the
        same service name; the folder itself is left alone;
      - installs or updates the package and checks that the service runs.

.PARAMETER Runtime
    win-x64 (default) or win-arm64.

.PARAMETER Publish
    Run publish.ps1 first (without the unit tests).

.PARAMETER Install
    Install the package on this computer when it is built.

.PARAMETER NoBuild
    With -Install: install the package that was built before.

.PARAMETER Publisher
    Subject of the signing certificate, also the package's publisher.

.EXAMPLE
    .\msix.ps1 -Publish
    .\msix.ps1 -Install
#>
[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    [switch]$Publish,
    [switch]$Install,
    [switch]$NoBuild,
    [string]$Publisher = 'CN=Proxmox Backup Client self-signed'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$ServiceName = 'ProxmoxBackupClient'
$PackageName = 'ProxmoxBackupClient'
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
$packageVersion = (@($version.Split('.')) + @('0', '0', '0', '0'))[0..3] -join '.'   # MSIX needs four parts
$arch = if ($Runtime -eq 'win-arm64') { 'arm64' } else { 'x64' }
$msix = Join-Path $artifacts "ProxmoxBackupClient-$version-$Runtime.msix"
$cerFile = Join-Path $artifacts 'ProxmoxBackupClient.cer'
# Fixed: identifies the app's notification activator to Windows.
$toastActivatorClsid = '6B2C8F4E-3D1A-4C7B-9E25-8A4F1D0C7B93'

function Test-Administrator {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-SdkTool([string]$name) {
    # Microsoft.Windows.SDK.BuildTools comes with the app's NuGet packages; no Windows SDK install is needed.
    $nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
    $tool = Get-ChildItem (Join-Path $nuget 'microsoft.windows.sdk.buildtools') -Recurse -Filter $name -ErrorAction SilentlyContinue |
        Where-Object { $_.Directory.Name -eq 'x64' } |
        Sort-Object { [version]$_.Directory.Parent.Name } -Descending |
        Select-Object -First 1
    if (-not $tool) { throw "$name was not found. Build the solution once (dotnet build) so NuGet downloads Microsoft.Windows.SDK.BuildTools." }
    $tool.FullName
}

function Invoke-Tool([string]$exe, [string[]]$arguments) {
    Write-Host "> $(Split-Path $exe -Leaf) $($arguments -join ' ')" -ForegroundColor DarkGray
    $output = & $exe @arguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        $output | ForEach-Object { Write-Host "  $_" }
        throw "$(Split-Path $exe -Leaf) failed with exit code $LASTEXITCODE."
    }
}

function New-Logo([string]$source, [string]$target, [int]$size) {
    Add-Type -AssemblyName System.Drawing
    $image = [Drawing.Image]::FromFile($source)
    try {
        $bitmap = New-Object Drawing.Bitmap $size, $size
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $graphics.DrawImage($image, 0, 0, $size, $size)
        $graphics.Dispose()
        $bitmap.Save($target, [Drawing.Imaging.ImageFormat]::Png)
        $bitmap.Dispose()
    }
    finally { $image.Dispose() }
}

# The Windows App SDK is included in the app (self-contained). A packaged app finds its WinRT classes
# through the package manifest, so copy the registrations the SDK ships for packaged builds.
function Add-WindowsAppSdkClasses([xml]$manifest, [string]$layout) {
    $nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
    $project = [xml](Get-Content (Join-Path $root 'src\Pbs.App\Pbs.App.csproj'))
    $sdkVersion = $project.SelectSingleNode("//PackageReference[@Include='Microsoft.WindowsAppSDK.WinUI']").Version
    $sources = @(Get-ChildItem (Join-Path $nuget "microsoft.windowsappsdk.*\$sdkVersion\runtimes-framework\package.appxfragment") -ErrorAction SilentlyContinue) +
               @(Get-ChildItem (Join-Path $nuget "microsoft.windowsappsdk.winui\$sdkVersion\build\native\LiftedWinRTClassRegistrations.xml") -ErrorAction SilentlyContinue)
    if (-not $sources) { throw "The Windows App SDK $sdkVersion NuGet packages were not found in $nuget. Build the solution once." }

    $ns = New-Object Xml.XmlNamespaceManager $manifest.NameTable
    $ns.AddNamespace('m', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
    $extensions = $manifest.SelectSingleNode('/m:Package/m:Extensions', $ns)
    $seen = @{}
    foreach ($file in $sources) {
        $fragment = [xml](Get-Content $file.FullName -Raw)
        $fns = New-Object Xml.XmlNamespaceManager $fragment.NameTable
        $fns.AddNamespace('m', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
        foreach ($extension in $fragment.SelectNodes("//m:Extension[@Category='windows.activatableClass.inProcessServer']", $fns)) {
            $dll = $extension.SelectSingleNode('m:InProcessServer/m:Path', $fns).InnerText
            if ($seen.ContainsKey($dll) -or -not (Test-Path (Join-Path $layout $dll))) { continue }   # component not used by the app
            $seen[$dll] = $true
            [void]$extensions.AppendChild($manifest.ImportNode($extension, $true))
        }
    }
    Write-Host "  WinRT classes from $($seen.Count) Windows App SDK libraries"
}

function Get-SigningCertificate {
    $cert = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object { $_.Subject -eq $Publisher -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(30) } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $cert) {
        Write-Host "Creating a self-signed code signing certificate '$Publisher' (Current User > Personal)..."
        $cert = New-SelfSignedCertificate -Type Custom -Subject $Publisher -KeyUsage DigitalSignature `
            -FriendlyName 'Proxmox Backup Client package signing' -CertStoreLocation Cert:\CurrentUser\My `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}') -NotAfter (Get-Date).AddYears(5)
    }
    $cert
}

function Build-Package {
    if ($Publish) {
        & (Join-Path $root 'publish.ps1') -Runtime $Runtime -SkipTests
    }
    $source = Join-Path $artifacts "publish\$Runtime"
    foreach ($file in 'ProxmoxBackup.exe', 'ProxmoxBackupService.exe', 'Assets\AppIcon.png') {
        if (-not (Test-Path (Join-Path $source $file))) { throw "$file is missing from $source. Run .\publish.ps1 first, or use -Publish." }
    }
    $makeappx = Get-SdkTool 'makeappx.exe'
    $signtool = Get-SdkTool 'signtool.exe'
    Write-Host "Packaging $version for $Runtime" -ForegroundColor Cyan

    # Layout: the published files, the tile images and the manifest.
    $layout = Join-Path $artifacts "msix\$Runtime"
    if (Test-Path $layout) { Remove-Item $layout -Recurse -Force }
    New-Item -ItemType Directory -Force $layout | Out-Null
    Copy-Item -Path (Join-Path $source '*') -Destination $layout -Recurse
    $logos = Join-Path $layout 'Assets\Package'
    New-Item -ItemType Directory -Force $logos | Out-Null
    $icon = Join-Path $source 'Assets\AppIcon.png'
    New-Logo $icon (Join-Path $logos 'Square150x150Logo.png') 150
    New-Logo $icon (Join-Path $logos 'Square44x44Logo.png') 44
    New-Logo $icon (Join-Path $logos 'Square44x44Logo.targetsize-256_altform-unplated.png') 256
    New-Logo $icon (Join-Path $logos 'StoreLogo.png') 50

    $cert = Get-SigningCertificate
    [xml]$manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<Package
  xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
  xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
  xmlns:uap3="http://schemas.microsoft.com/appx/manifest/uap/windows10/3"
  xmlns:desktop="http://schemas.microsoft.com/appx/manifest/desktop/windows10"
  xmlns:desktop6="http://schemas.microsoft.com/appx/manifest/desktop/windows10/6"
  xmlns:com="http://schemas.microsoft.com/appx/manifest/com/windows10"
  xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
  IgnorableNamespaces="uap uap3 desktop desktop6 com rescap">
  <Identity Name="$PackageName" Publisher="$([Security.SecurityElement]::Escape($cert.Subject))" Version="$packageVersion" ProcessorArchitecture="$arch" />
  <Properties>
    <DisplayName>Parachute</DisplayName>
    <PublisherDisplayName>Proxmox Backup Client for Windows</PublisherDisplayName>
    <Logo>Assets\Package\StoreLogo.png</Logo>
  </Properties>
  <Dependencies>
    <TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.19041.0" MaxVersionTested="10.0.26100.0" />
  </Dependencies>
  <Resources>
    <Resource Language="en-us" />
  </Resources>
  <Applications>
    <Application Id="App" Executable="ProxmoxBackup.exe" EntryPoint="Windows.FullTrustApplication">
      <uap:VisualElements DisplayName="Parachute" Description="Proxmox Backup Client"
        BackgroundColor="transparent" Square150x150Logo="Assets\Package\Square150x150Logo.png" Square44x44Logo="Assets\Package\Square44x44Logo.png" />
      <Extensions>
        <!-- Starts the app with its package identity: used to restart it elevated and by the sign-in task. -->
        <uap3:Extension Category="windows.appExecutionAlias" Executable="ProxmoxBackup.exe" EntryPoint="Windows.FullTrustApplication">
          <uap3:AppExecutionAlias>
            <desktop:ExecutionAlias Alias="ProxmoxBackup.exe" />
          </uap3:AppExecutionAlias>
        </uap3:Extension>
        <desktop:Extension Category="windows.toastNotificationActivation">
          <desktop:ToastNotificationActivation ToastActivatorCLSID="$toastActivatorClsid" />
        </desktop:Extension>
        <com:Extension Category="windows.comServer">
          <com:ComServer>
            <com:ExeServer Executable="ProxmoxBackup.exe" Arguments="----AppNotificationActivated:" DisplayName="Parachute notifications">
              <com:Class Id="$toastActivatorClsid" />
            </com:ExeServer>
          </com:ComServer>
        </com:Extension>
        <!-- The backup service: installed, started and removed with the package. -->
        <desktop6:Extension Category="windows.service" Executable="ProxmoxBackupService.exe" EntryPoint="Windows.FullTrustApplication">
          <desktop6:Service Name="$ServiceName" StartupType="auto" StartAccount="localSystem" />
        </desktop6:Extension>
      </Extensions>
    </Application>
  </Applications>
  <Capabilities>
    <rescap:Capability Name="runFullTrust" />
    <rescap:Capability Name="allowElevation" />
    <rescap:Capability Name="packagedServices" />
    <rescap:Capability Name="localSystemServices" />
  </Capabilities>
  <Extensions />
</Package>
"@
    Add-WindowsAppSdkClasses $manifest $layout
    $manifest.Save((Join-Path $layout 'AppxManifest.xml'))

    if (Test-Path $msix) { Remove-Item $msix -Force }
    Invoke-Tool $makeappx @('pack', '/d', $layout, '/p', $msix, '/o')
    Invoke-Tool $signtool @('sign', '/fd', 'SHA256', '/sha1', $cert.Thumbprint, '/s', 'My', $msix)
    Export-Certificate -Cert $cert -FilePath $cerFile -Force | Out-Null
    Remove-Item $layout -Recurse -Force -ErrorAction SilentlyContinue   # only needed for makeappx

    Write-Host ("  {0} ({1:N0} MB)" -f $msix, ((Get-Item $msix).Length / 1MB)) -ForegroundColor Green
    Write-Host "  $cerFile (certificate to trust)" -ForegroundColor Green
}

function Install-Package {
    if (-not (Test-Path $msix)) { throw "$msix was not found. Build it first (without -NoBuild)." }

    Write-Host 'Trusting the signing certificate (Local Computer > Trusted People)...'
    Import-Certificate -FilePath $cerFile -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null

    # A folder install registers a service with the same name; the package brings its own.
    $existing = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
    if ($existing -and $existing.PathName -notmatch '\\WindowsApps\\') {
        Write-Host "Removing the service of the folder install ($($existing.PathName))..."
        if ($existing.State -ne 'Stopped') {
            Stop-Service -Name $ServiceName -Force
            (Get-Service -Name $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
        }
        & sc.exe delete $ServiceName | Out-Null
        for ($i = 0; $i -lt 20 -and (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 500 }
        Get-Process -Name 'ProxmoxBackup' -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -and $_.Path -notmatch '\\WindowsApps\\' } | Stop-Process -Force
        Write-Host "  The folder $(Split-Path ($existing.PathName.Trim('"')) -Parent) is no longer used; you can delete it."
    }

    Write-Host "Installing $msix..."
    Add-AppxPackage -Path $msix -ForceUpdateFromAnyVersion -ForceApplicationShutdown

    $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if (-not $service) { throw 'The package was installed, but Windows did not register the backup service.' }
    if ($service.Status -ne 'Running') { Start-Service -Name $ServiceName }
    (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
    Write-Host 'Installed; the backup service is running. Start "Parachute" from the Start menu.' -ForegroundColor Green

    $task = & schtasks.exe /Query /TN 'Proxmox Backup Client\Notification area' /XML 2>$null
    if ($LASTEXITCODE -eq 0 -and ($task -join '') -notmatch 'WindowsApps') {
        Write-Host 'The sign-in task still starts the folder install: in the app, turn "Start in the notification area" off and on again.' -ForegroundColor Yellow
    }
}

if (-not $NoBuild) { Build-Package }

if ($Install) {
    if (Test-Administrator) { Install-Package }
    else {
        Write-Host 'Administrator rights are needed to install; confirm the Windows prompt.'
        Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-NoExit', '-File', "`"$PSCommandPath`"",
            '-Runtime', $Runtime, '-Install', '-NoBuild', '-Publisher', "`"$Publisher`"")
    }
}
Write-Host 'Done.' -ForegroundColor Cyan
