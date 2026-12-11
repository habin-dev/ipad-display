# Builds a self-contained IpadDisplay.exe into .\dist (no .NET install needed on the PC that runs it).
# Usage (PowerShell, repo root):  .\scripts\publish.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'dist'
dotnet publish (Join-Path $root 'src\IpadDisplay.Host\IpadDisplay.Host.csproj') -c Release -r win-x64 -o $out
if ($LASTEXITCODE -ne 0) { throw "publish failed" }
Write-Host ""
Write-Host "Done: $out\IpadDisplay.exe"
Write-Host "Put ffmpeg.exe next to it (or set FfmpegPath in %LOCALAPPDATA%\IpadDisplay\config.json),"
Write-Host "or build the full installer with .\scripts\build-installer.ps1."
