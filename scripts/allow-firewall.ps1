# Allows the iPad to reach the host on TCP 8080/8443 on ALL network profiles.
# Needed for a direct USB-C Ethernet cable: Windows files that link (169.254.x.x, "Unidentified network")
# under the Public profile, which the first-run firewall prompt does not open.
# Run once in an elevated PowerShell:  powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1
param([int[]]$Ports = @(8080, 8443))
$ErrorActionPreference = 'Stop'
$name = 'DualPad (TCP ' + ($Ports -join ',') + ')'
Get-NetFirewallRule -DisplayName 'DualPad*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName $name -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Ports -Profile Any | Out-Null
Write-Host "Firewall rule added: $name (all profiles)"
