# Elevated helper: close HWiNFO, write a clean single-[Settings] INI with Shared Memory on, relaunch.
$ErrorActionPreference = 'Continue'
$ini = 'C:\Program Files\HWiNFO64\HWiNFO64.INI'

Write-Host 'Closing HWiNFO so it does not rewrite the INI on exit...'
Stop-Process -Name HWiNFO64, HWiNFO32 -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 4

$content = @"
[Settings]
SensorsOnly=1
SensorsSM=1
MinimalizeMainWnd=0
Theme=2
"@
Set-Content -Path $ini -Value $content -Encoding UTF8
Write-Host 'INI written:'
Get-Content $ini | ForEach-Object { Write-Host "  $_" }

Start-Process -FilePath 'C:\Program Files\HWiNFO64\HWiNFO64.EXE'
Write-Host 'HWiNFO started; waiting 15 s for sensor polling...'
Start-Sleep -Seconds 15
Write-Host 'Done.'
