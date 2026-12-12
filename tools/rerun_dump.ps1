# One-shot elevated cleanup + sensor dump for Open Overlay development.
# Frees the HAWK kernel driver (held by a running StrataHud instance) and re-runs SensorDump.
$ErrorActionPreference = 'SilentlyContinue'

Write-Host "Stopping StrataHud (if running)..."
Stop-Process -Name StrataHud -Force
Start-Sleep -Seconds 3

Write-Host "Removing stale HAWK service..."
& sc.exe stop HAWK | Out-Host
& sc.exe delete HAWK | Out-Host
Start-Sleep -Seconds 2

$hawk = 'C:\Users\metprism\Documents\Strata\Workspace\HAWK.sys'
if (Test-Path $hawk) {
    Write-Host "Removing extracted $($hawk)"
    Remove-Item $hawk -Force
}

Write-Host "Running SensorDump (inherited elevation)..."
& 'C:\Users\metprism\Documents\Strata\Workspace\tools\SensorDump\bin\Release\net9.0-windows\SensorDump.exe'

Write-Host "Cleanup+dump complete."