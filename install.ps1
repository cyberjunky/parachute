<#
.SYNOPSIS
    Installs or updates Parachute from the latest GitHub release.

.DESCRIPTION
    Run this in PowerShell; it asks for administrator rights itself:

        irm https://raw.githubusercontent.com/cyberjunky/parachute/main/install.ps1 | iex

    It downloads the package for this computer (x64 or ARM64), checks that it is signed with Parachute's
    release certificate, trusts that certificate (Local Computer > Trusted People) and installs the package.

    Opening the .msix by double-clicking does not work reliably: the package holds a Windows service, which
    can only be installed with administrator rights.

.PARAMETER DownloadOnly
    Download and check the package, but change nothing on this computer.
#>
param([switch]$DownloadOnly)

& {
    param([bool]$DownloadOnly)
    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'   # the progress bar makes downloads many times slower
    $repository = 'cyberjunky/parachute'
    $source = "https://raw.githubusercontent.com/$repository/main/install.ps1"
    $thumbprint = 'E8AE99263A32CCA1EB9C2F3AC9E9C4E895F037FD'   # release signing certificate

    $identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    $isAdmin = $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $DownloadOnly -and (-not $isAdmin -or $PSVersionTable.PSVersion.Major -gt 5)) {
        Write-Host 'Parachute needs administrator rights to install; confirm the Windows prompt.'
        $command = "[Net.ServicePointManager]::SecurityProtocol = 'Tls12'; irm $source | iex; Read-Host 'Press Enter to close'"
        Start-Process powershell.exe -Verb RunAs -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', $command
        return
    }

    $folder = Join-Path ([IO.Path]::GetTempPath()) ('parachute-' + [Guid]::NewGuid().ToString('N'))
    try {
        if ([Environment]::OSVersion.Version.Build -lt 19041) { throw 'Parachute needs Windows 10 version 2004 or newer.' }
        [Net.ServicePointManager]::SecurityProtocol = 'Tls12'
        $arch = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'arm64' } else { 'x64' }

        $release = Invoke-RestMethod "https://api.github.com/repos/$repository/releases/latest"
        $version = [version]$release.tag_name.TrimStart('v')
        $package = $release.assets | Where-Object name -like "*-win-$arch.msix" | Select-Object -First 1
        $certificate = $release.assets | Where-Object name -eq 'Parachute.cer' | Select-Object -First 1
        if (-not $package -or -not $certificate) { throw "Release $version has no $arch package." }

        $installed = Get-AppxPackage -Name 'Parachute' | Select-Object -First 1
        if ($installed -and -not $DownloadOnly -and [version]([version]$installed.Version).ToString(3) -ge $version) {
            Write-Host "Parachute $($installed.Version) is already installed; the latest release is $version." -ForegroundColor Green
            return
        }

        Write-Host "Downloading Parachute $version for $arch..."
        New-Item -ItemType Directory $folder | Out-Null
        $msix = Join-Path $folder $package.name
        $cer = Join-Path $folder $certificate.name
        Invoke-WebRequest $package.browser_download_url -OutFile $msix -UseBasicParsing
        Invoke-WebRequest $certificate.browser_download_url -OutFile $cer -UseBasicParsing

        # Both must be Parachute's own certificate before anything is trusted.
        $found = (New-Object Security.Cryptography.X509Certificates.X509Certificate2 $cer).Thumbprint
        $signer = (Get-AuthenticodeSignature $msix).SignerCertificate
        if ($found -ne $thumbprint -or -not $signer -or $signer.Thumbprint -ne $thumbprint) {
            throw 'The download is not signed with the certificate of Parachute; nothing was installed.'
        }
        Write-Host 'The signing certificate is the expected one.'
        if ($DownloadOnly) { return }

        Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
        Write-Host 'Installing...'
        Add-AppxPackage -Path $msix -ForceApplicationShutdown

        $service = Get-Service -Name 'Parachute' -ErrorAction SilentlyContinue
        if (-not $service) { throw 'The package was installed, but Windows did not register the backup service.' }
        if ($service.Status -ne 'Running') { Start-Service -Name 'Parachute' }
        Write-Host "Parachute $version is installed and the backup service is running. Start 'Parachute' from the Start menu." -ForegroundColor Green
    }
    catch {
        Write-Host "Parachute could not be installed: $($_.Exception.Message)" -ForegroundColor Red
    }
    finally {
        if (Test-Path $folder) { Remove-Item $folder -Recurse -Force }
    }
} $DownloadOnly.IsPresent
