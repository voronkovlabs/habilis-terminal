<#
.SYNOPSIS
  Packs a published habi (dotnet publish output, plugins included) into an MSIX for the Microsoft Store (issue #442).
.DESCRIPTION
  Copies the publish folder into a layout, adds the Store assets (drawn from Assets/habi.ico), fills
  packaging/msix/AppxManifest.xml, builds resources.pri and runs makeappx. The package is unsigned: the Store signs it.
  For a local or CI install test, sign it with -CertificatePath (a test certificate whose subject equals -Publisher).
.EXAMPLE
  ./tools/msix/New-Msix.ps1 -Publish publish/win-x64 -Architecture x64 -Version 0.1.118 -Out artifacts/msix
#>
param(
    [Parameter(Mandatory)][string]$Publish,
    [Parameter(Mandatory)][ValidateSet('x64', 'arm64')][string]$Architecture,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Out,
    # Partner Center > Product identity. The defaults are placeholders for test packages.
    [string]$IdentityName = 'VoronkovLabs.HabilisTerminal',
    [string]$Publisher = 'CN=VoronkovLabs',
    [string]$PublisherDisplayName = 'Voronkov Labs',
    [string]$CertificatePath,
    [string]$CertificatePassword
)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot/../.."

function Find-SdkTool([string]$name) {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $tool = Get-ChildItem $kits -Directory -Filter '10.*' | Sort-Object { [version]$_.Name } -Descending |
        ForEach-Object { Join-Path $_.FullName "x64\$name" } | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $tool) { throw "$name was not found in the Windows SDK ($kits)." }
    $tool
}

# The Store wants Major.Minor.Build.0.
$parts = $Version.Split('-')[0].Split('.')
while ($parts.Count -lt 3) { $parts += '0' }
$packageVersion = "$($parts[0]).$($parts[1]).$($parts[2]).0"

$layout = Join-Path ([IO.Path]::GetTempPath()) "habi-msix-$Architecture-$PID"
if (Test-Path $layout) { Remove-Item $layout -Recurse -Force }
Copy-Item (Resolve-Path $Publish) $layout -Recurse
# A packaged copy is never portable: its folder is read-only.
Remove-Item (Join-Path $layout 'portable'), (Join-Path $layout 'settings.json') -ErrorAction SilentlyContinue

# Assets from the frames of habi.ico (PNGs): each drawn from the smallest frame at least its size, so the small target
# sizes use the icon's own hand-sized frames.
Add-Type -AssemblyName System.Drawing
$assets = New-Item -ItemType Directory -Force (Join-Path $layout 'Assets')
$ico = [IO.File]::ReadAllBytes((Join-Path $root 'src/HabilisTerminal.App/Assets/habi.ico'))
$frames = foreach ($i in 0..([BitConverter]::ToUInt16($ico, 4) - 1)) {
    $entry = 6 + 16 * $i
    $offset = [BitConverter]::ToInt32($ico, $entry + 12)
    $bytes = [byte[]]$ico[$offset..($offset + [BitConverter]::ToInt32($ico, $entry + 8) - 1)]
    $bitmap = [Drawing.Bitmap]::new([IO.MemoryStream]::new($bytes))
    [pscustomobject]@{ Size = $bitmap.Width; Bitmap = $bitmap }
}
$frames = $frames | Sort-Object Size

function Save-Asset([string]$name, [int]$width, [int]$height, [double]$iconShare) {
    $bitmap = [Drawing.Bitmap]::new($width, $height, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $graphics.Clear([Drawing.Color]::Transparent)
    $side = [int][Math]::Round([Math]::Min($width, $height) * $iconShare)
    $pick = $frames | Where-Object Size -ge $side | Select-Object -First 1
    $source = $(if ($pick) { $pick } else { $frames[-1] }).Bitmap
    $graphics.DrawImage($source, [int](($width - $side) / 2), [int](($height - $side) / 2), $side, $side)
    $graphics.Dispose()
    $bitmap.Save((Join-Path $assets $name), [Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()
}

foreach ($scale in 100, 200) {
    $f = $scale / 100
    Save-Asset "Square44x44Logo.scale-$scale.png" (44 * $f) (44 * $f) 1.0
    Save-Asset "Square150x150Logo.scale-$scale.png" (150 * $f) (150 * $f) 0.6
    Save-Asset "Wide310x150Logo.scale-$scale.png" (310 * $f) (150 * $f) 0.6
    Save-Asset "StoreLogo.scale-$scale.png" (50 * $f) (50 * $f) 1.0
}
foreach ($size in 16, 24, 32, 48, 256) {
    Save-Asset "Square44x44Logo.targetsize-$size.png" $size $size 1.0
    Save-Asset "Square44x44Logo.targetsize-${size}_altform-unplated.png" $size $size 1.0
}
$frames | ForEach-Object { $_.Bitmap.Dispose() }

$manifest = (Get-Content (Join-Path $root 'packaging/msix/AppxManifest.xml') -Raw).
    Replace('$(IdentityName)', $IdentityName).Replace('$(Publisher)', [Security.SecurityElement]::Escape($Publisher)).
    Replace('$(Version)', $packageVersion).Replace('$(Architecture)', $Architecture).
    Replace('$(PublisherDisplayName)', [Security.SecurityElement]::Escape($PublisherDisplayName))
Set-Content (Join-Path $layout 'AppxManifest.xml') $manifest -Encoding utf8NoBOM

# resources.pri, so the shell finds the scale and target-size variants by the plain names in the manifest.
$makepri = Find-SdkTool 'makepri.exe'
$config = Join-Path ([IO.Path]::GetTempPath()) "habi-priconfig-$PID.xml"
& $makepri createconfig /cf $config /dq en-US /pv 10.0.0 /o | Out-Null
if ($LASTEXITCODE) { throw "makepri createconfig failed ($LASTEXITCODE)." }
& $makepri new /pr $layout /cf $config /mn (Join-Path $layout 'AppxManifest.xml') /of (Join-Path $layout 'resources.pri') /o | Out-Null
if ($LASTEXITCODE) { throw "makepri new failed ($LASTEXITCODE)." }
Remove-Item $config

New-Item -ItemType Directory -Force $Out | Out-Null
$package = Join-Path (Resolve-Path $Out) "HabilisTerminal-$Version-$Architecture.msix"
& (Find-SdkTool 'makeappx.exe') pack /d $layout /p $package /o | Out-Null
if ($LASTEXITCODE) { throw "makeappx pack failed ($LASTEXITCODE)." }
Remove-Item $layout -Recurse -Force

if ($CertificatePath) {
    $arguments = @('sign', '/fd', 'SHA256', '/f', $CertificatePath)
    if ($CertificatePassword) { $arguments += @('/p', $CertificatePassword) }
    & (Find-SdkTool 'signtool.exe') @arguments $package | Out-Null
    if ($LASTEXITCODE) { throw "signtool failed ($LASTEXITCODE)." }
}

$package
