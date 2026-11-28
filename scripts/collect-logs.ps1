# Collects iPad Display logs into a zip on the Desktop even if the tray app does not start.
# (When the tray app runs, prefer its menu item "진단 정보 저장".)
# Usage: powershell -ExecutionPolicy Bypass -File .\scripts\collect-logs.ps1 [-FfmpegPath C:\ffmpeg\bin\ffmpeg.exe]
param([string]$FfmpegPath = '')
$ErrorActionPreference = 'Continue'
$data = Join-Path $env:LOCALAPPDATA 'IpadDisplay'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$tmp = Join-Path $env:TEMP "ipad-display-diag-$stamp"
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

if (Test-Path "$data\logs") { Copy-Item "$data\logs" "$tmp\logs" -Recurse }
if (Test-Path "$data\config.json") { Copy-Item "$data\config.json" $tmp }

$info = @()
$info += "date: $(Get-Date -Format o)"
$info += "os: $((Get-CimInstance Win32_OperatingSystem).Caption) $([Environment]::OSVersion.VersionString)"
$info += "gpus:"; Get-CimInstance Win32_VideoController | ForEach-Object { $info += "  $($_.Name)  driver $($_.DriverVersion)  $($_.CurrentHorizontalResolution)x$($_.CurrentVerticalResolution)@$($_.CurrentRefreshRate)Hz" }
$info += "monitors:"; Add-Type -AssemblyName System.Windows.Forms; [System.Windows.Forms.Screen]::AllScreens | ForEach-Object { $info += "  $($_.DeviceName) $($_.Bounds) primary=$($_.Primary)" }
$info += "network:"; Get-NetIPAddress -AddressFamily IPv4 | ForEach-Object { $info += "  $($_.IPAddress)  $($_.InterfaceAlias)" }
$info += "profiles:"; Get-NetConnectionProfile | ForEach-Object { $info += "  $($_.InterfaceAlias): $($_.NetworkCategory)" }
$info += "firewall rules:"; Get-NetFirewallRule -DisplayName 'iPad Display*' -ErrorAction SilentlyContinue | ForEach-Object { $info += "  $($_.DisplayName) enabled=$($_.Enabled) profile=$($_.Profile)" }
$info += "listening:"; Get-NetTCPConnection -State Listen -LocalPort 8080,8443 -ErrorAction SilentlyContinue | ForEach-Object { $info += "  $($_.LocalAddress):$($_.LocalPort) pid $($_.OwningProcess)" }
$info | Out-File -Encoding utf8 "$tmp\system.txt"

if (-not $FfmpegPath) { $cmd = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue; if ($cmd) { $FfmpegPath = $cmd.Source } }
if ($FfmpegPath -and (Test-Path $FfmpegPath)) {
  & $FfmpegPath -hide_banner -version 2>&1 | Out-File -Encoding utf8 "$tmp\ffmpeg-version.txt"
  # 2-second ddagrab capture test with each hardware encoder, so encoder problems show up without the host.
  foreach ($enc in 'h264_nvenc','hevc_nvenc','h264_amf','hevc_amf','h264_qsv','hevc_qsv') {
    "==== $enc" | Out-File -Append -Encoding utf8 "$tmp\ffmpeg-encoder-test.txt"
    & $FfmpegPath -hide_banner -loglevel warning -f lavfi -i "ddagrab=output_idx=0:framerate=30" -t 2 -c:v $enc -f null - 2>&1 |
      Out-File -Append -Encoding utf8 "$tmp\ffmpeg-encoder-test.txt"
    "exit code: $LASTEXITCODE" | Out-File -Append -Encoding utf8 "$tmp\ffmpeg-encoder-test.txt"
  }
}

$zip = Join-Path ([Environment]::GetFolderPath('Desktop')) "ipad-display-diag-$stamp.zip"
Compress-Archive -Path "$tmp\*" -DestinationPath $zip -Force
Remove-Item $tmp -Recurse -Force
Write-Host "Saved: $zip"
