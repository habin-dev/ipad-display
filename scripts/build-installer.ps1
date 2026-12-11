# Builds dist\IpadDisplaySetup.exe: the app + LGPL ffmpeg + the Virtual Display Driver + license files.
# Usage (PowerShell, repo root; needs the .NET 8 SDK and Inno Setup 6):
#   .\scripts\build-installer.ps1 [-Version 0.1.0] [-SkipPublish]
# Without -SkipPublish the app is published with the same version (shown in the tray and the logs).
param(
    [string]$Version = '0.0.0',
    [switch]$SkipPublish
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
$stage = Join-Path $dist 'installer'
$cache = Join-Path $dist 'downloads'

# Third-party downloads. ffmpeg: BtbN's release-branch LGPL build (n9.1 only gets bug fixes), verified
# against the checksum file of the same release. Driver: one fixed release, verified against a pinned hash.
$ffmpegZip = 'ffmpeg-n9.1-latest-win64-lgpl-9.1.zip'
$ffmpegUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/$ffmpegZip"
$ffmpegSums = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/checksums.sha256'
$vddVersion = '26.12.3'
$vddUrl = "https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/download/$vddVersion/VirtualDisplayDriver-x64.Driver.Only.zip"
$vddSha256 = '9238068c6288e05445381e7bfb111d71e1a554d44f5f9293d5156d181c83c066'

function Get-Download([string]$url, [string]$file) {
    if (-not (Test-Path $file)) {
        Write-Host "Downloading $url"
        for ($i = 1; $i -le 4; $i++) {
            try { Invoke-WebRequest -Uri $url -OutFile "$file.part" -UseBasicParsing; Move-Item "$file.part" $file -Force; return }
            catch { if ($i -eq 4) { throw }; Start-Sleep -Seconds (5 * $i) }
        }
    }
}

function Assert-Hash([string]$file, [string]$expected) {
    $actual = (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected.ToLowerInvariant()) {
        Remove-Item $file -Force
        throw "SHA-256 mismatch for $file`n  expected $expected`n  actual   $actual"
    }
}

New-Item -ItemType Directory -Force -Path $dist, $cache | Out-Null
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage, "$stage\driver", "$stage\licenses" | Out-Null

# 1. The app.
if (-not $SkipPublish) {
    dotnet publish (Join-Path $root 'src\IpadDisplay.Host\IpadDisplay.Host.csproj') -c Release -r win-x64 -o $dist "-p:Version=$Version"
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
}
Copy-Item (Join-Path $dist 'IpadDisplay.exe') $stage

# 2. ffmpeg (LGPL).
$ffFile = Join-Path $cache $ffmpegZip
$sumsFile = Join-Path $cache 'ffmpeg-checksums.sha256'
Remove-Item $sumsFile -ErrorAction SilentlyContinue
Get-Download $ffmpegSums $sumsFile
$line = Get-Content $sumsFile | Where-Object { $_ -match [regex]::Escape($ffmpegZip) + '$' } | Select-Object -First 1
if (-not $line) { throw "$ffmpegZip is not listed in checksums.sha256" }
$ffHash = ($line -split '\s+')[0]
if ((Test-Path $ffFile) -and ((Get-FileHash $ffFile -Algorithm SHA256).Hash.ToLowerInvariant() -ne $ffHash)) { Remove-Item $ffFile }
Get-Download $ffmpegUrl $ffFile
Assert-Hash $ffFile $ffHash
$ffDir = Join-Path $cache 'ffmpeg'
if (Test-Path $ffDir) { Remove-Item $ffDir -Recurse -Force }
Expand-Archive $ffFile $ffDir
$ffExe = Get-ChildItem $ffDir -Recurse -Filter ffmpeg.exe | Select-Object -First 1
Copy-Item $ffExe.FullName $stage
$ffLicense = Get-ChildItem $ffDir -Recurse -Filter LICENSE.txt | Select-Object -First 1
if ($ffLicense) { Copy-Item $ffLicense.FullName "$stage\licenses\FFmpeg-LICENSE.txt" }
else { throw 'LICENSE.txt missing from the ffmpeg archive' }
$ffVersion = (& "$stage\ffmpeg.exe" -hide_banner -version | Select-Object -First 1)
Write-Host "ffmpeg: $ffVersion"
$filters = & "$stage\ffmpeg.exe" -hide_banner -filters 2>$null
if (-not ($filters -match '\bddagrab\b')) { throw 'the bundled ffmpeg has no ddagrab filter' }
$encoders = & "$stage\ffmpeg.exe" -hide_banner -encoders 2>$null
foreach ($e in 'h264_nvenc', 'hevc_nvenc', 'h264_amf', 'hevc_amf', 'h264_qsv', 'hevc_qsv', 'libopenh264') {
    if (-not ($encoders -match "\b$e\b")) { throw "the bundled ffmpeg has no $e encoder" }
}

# 3. Virtual Display Driver.
$vddFile = Join-Path $cache "vdd-$vddVersion.zip"
Get-Download $vddUrl $vddFile
Assert-Hash $vddFile $vddSha256
Expand-Archive $vddFile "$stage\driver" -Force
foreach ($f in 'MttVDD.inf', 'MttVDD.cat', 'MttVDD.dll', 'vdd_settings.xml') {
    if (-not (Test-Path "$stage\driver\$f")) { throw "driver package is missing $f" }
}

# 4. Licenses and notices.
Copy-Item (Join-Path $root 'installer\licenses\*') "$stage\licenses"
Copy-Item (Join-Path $root 'LICENSE') "$stage\licenses\IpadDisplay-LICENSE.txt"
$notices = Get-Content (Join-Path $root 'installer\THIRD-PARTY-NOTICES.txt') -Raw
$notices += "`r`nBundled versions: $ffVersion; Virtual Display Driver $vddVersion`r`n"
Set-Content "$stage\licenses\THIRD-PARTY-NOTICES.txt" $notices -Encoding utf8

# 5. Inno Setup.
# Prefer the real install folder: a Chocolatey shim on PATH has no Languages folder next to it.
$iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { $iscc = (Get-Command iscc.exe -ErrorAction SilentlyContinue).Source }
if (-not $iscc) { throw 'Inno Setup 6 (ISCC.exe) not found: install it from https://jrsoftware.org/isdl.php or "choco install innosetup"' }
$korean = Join-Path (Split-Path $iscc) 'Languages\Korean.isl'
if (-not (Test-Path $korean)) { throw "Inno Setup 6.3 or newer is needed (it includes Korean): $iscc" }
$numeric = ($Version -split '[-+]')[0]
& $iscc "/DAppVersion=$Version" "/DNumericVersion=$numeric" "/DStage=$stage" "/DOutputDir=$dist" (Join-Path $root 'installer\IpadDisplay.iss')
if ($LASTEXITCODE -ne 0) { throw 'ISCC failed' }
Write-Host ""
Write-Host "Done: $dist\IpadDisplaySetup.exe"
