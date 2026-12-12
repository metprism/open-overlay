# Elevated redeploy: stop the running overlay, republish, relaunch.
$ErrorActionPreference = 'Continue'
$src = 'C:\Users\metprism\Documents\Strata\Workspace\StrataHud\StrataHud.csproj'
$pub = 'C:\Users\metprism\Documents\Strata\Workspace\StrataHud\bin\Release\net9.0-windows\win-x64\publish'

Write-Host 'Stopping Open Overlay...'
Stop-Process -Name OpenOverlay, StrataHud -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 3

Write-Host 'Publishing...'
dotnet publish $src -c Release -r win-x64 --self-contained false --nologo | Select-Object -Last 5
if ($LASTEXITCODE -ne 0) { Write-Host "PUBLISH FAILED ($LASTEXITCODE)"; Start-Sleep -Seconds 10; exit 1 }

Write-Host 'Relaunching...'
Start-Process -FilePath (Join-Path $pub 'OpenOverlay.exe') -WorkingDirectory $pub
Write-Host 'Done.'
Start-Sleep -Seconds 8
