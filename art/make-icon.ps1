<#
.SYNOPSIS
    Renders AppIcon.svg / AppIcon-small.svg into src\Pbs.App\Assets\AppIcon.png and AppIcon.ico.

.DESCRIPTION
    Each size is drawn from the vector by Microsoft Edge (headless), so small sizes stay sharp:
    16-32 px use the simplified AppIcon-small.svg, larger sizes AppIcon.svg. The .ico holds PNG frames.
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$art = $PSScriptRoot
$assets = Join-Path $art '..\src\Pbs.App\Assets' | Resolve-Path
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { throw 'Microsoft Edge was not found.' }

$work = Join-Path ([IO.Path]::GetTempPath()) "pbs-icon-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
New-Item -ItemType Directory $work | Out-Null

function Render([int]$size) {
    $svg = if ($size -le 32) { 'AppIcon-small.svg' } else { 'AppIcon.svg' }
    $svgUri = ([Uri](Join-Path $art $svg)).AbsoluteUri
    $html = Join-Path $work "icon-$size.html"
    Set-Content -Path $html -Encoding UTF8 -Value "<!doctype html><html><body style='margin:0;background:transparent'><img src='$svgUri' width='$size' height='$size' style='display:block'></body></html>"
    $shot = Join-Path $work "shot-$size.png"
    # Window larger than the icon: Edge does not make tiny windows. The icon is cropped out afterwards.
    $edgeArgs = @('--headless', '--disable-gpu', '--hide-scrollbars', '--force-device-scale-factor=1',
                  '--default-background-color=00000000', "--user-data-dir=$work\profile",
                  '--window-size=400,400', "--screenshot=$shot", ([Uri]$html).AbsoluteUri)
    Start-Process -FilePath $edge -ArgumentList $edgeArgs -Wait -WindowStyle Hidden
    if (-not (Test-Path $shot)) { throw "Edge did not render $size px." }

    $full = [Drawing.Bitmap]::FromFile($shot)
    try {
        $crop = $full.Clone([Drawing.Rectangle]::new(0, 0, $size, $size), [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $out = Join-Path $work "$size.png"
        $crop.Save($out, [Drawing.Imaging.ImageFormat]::Png)
        $crop.Dispose()
        $out
    }
    finally { $full.Dispose() }
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
$frames = foreach ($s in $sizes) { [pscustomobject]@{ Size = $s; Bytes = [IO.File]::ReadAllBytes((Render $s)) } }

# ICO: header, one 16-byte directory entry per frame, then the PNG data.
$ms = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $ms
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($f in $frames) {
    $dim = if ($f.Size -ge 256) { 0 } else { $f.Size }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$f.Bytes.Length); $w.Write([uint32]$offset)
    $offset += $f.Bytes.Length
}
foreach ($f in $frames) { $w.Write($f.Bytes) }
$w.Flush()
[IO.File]::WriteAllBytes((Join-Path $assets 'AppIcon.ico'), $ms.ToArray())
[IO.File]::WriteAllBytes((Join-Path $assets 'AppIcon.png'), ($frames | Where-Object Size -eq 256).Bytes)

Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "Wrote AppIcon.ico ($($sizes -join ', ') px) and AppIcon.png to $assets"
