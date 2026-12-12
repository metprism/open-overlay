# Elevated deploy for the VRAM (MiB) fix: stop the running overlay, republish, relaunch.
$ErrorActionPreference = 'Continue'
$src = 'C:\Users\metprism\Documents\Strata\Workspace\StrataHud\StrataHud.csproj'
$pub = 'C:\Users\metprism\Documents\Strata\Workspace\StrataHud\bin\Release\net9.0-windows\win-x64\publish'

Write-Host 'Stopping running OpenOverlay / StrataHud instances...'
Stop-Process -Name OpenOverlay -Force -ErrorAction SilentlyContinue
Stop-Process -Name StrataHud  -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 3

Write-Host 'Publishing...'
dotnet publish $src -c Release -r win-x64 --self-contained false -v q --nologo | Select-Object -Last 6
if ($LASTEXITCODE -ne 0) { Write-Host "PUBLISH FAILED ($LASTEXITCODE)"; pause; exit 1 }

Write-Host 'Launching new build...'
Start-Process -FilePath (Join-Path $pub 'OpenOverlay.exe') -WorkingDirectory $pub
Write-Host 'Done. VRAM row now shows used / total in MiB (labelled MB).'
Start-Sleep -Seconds 8
