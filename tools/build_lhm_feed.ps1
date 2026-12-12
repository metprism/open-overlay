# Rebuild the local NuGet feed package from the vendored LibreHardwareMonitor source.
# The overlay references LibreHardwareMonitorLib 0.9.7-local3 from third_party\local-feed
# (see nuget.config), so run this after changing anything under third_party\LHM.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$lhm  = Join-Path $root 'third_party\LHM\LibreHardwareMonitorLib\LibreHardwareMonitorLib.csproj'
$feed = Join-Path $root 'third_party\local-feed'

New-Item -ItemType Directory -Force -Path $feed | Out-Null
dotnet pack $lhm -c Release -o $feed --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed ($LASTEXITCODE)" }

Write-Host 'Feed contents:'
Get-ChildItem $feed -Filter '*.nupkg' | ForEach-Object { Write-Host "  $($_.Name)" }
