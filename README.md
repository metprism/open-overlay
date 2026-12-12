# Open Overlay

A lightweight Windows performance overlay in the spirit of MangoHud — a native alternative to
RivaTuner Statistics Server, with per-metric customization, MangoHud-style themes, and frame
pacing measured from PresentMon.

The app was developed under the working name **StrataHud**; the executable is `OpenOverlay.exe`
and the project still lives in `StrataHud/`.

## What is here

| Path | Contents |
| --- | --- |
| `StrataHud/` | The overlay app (WPF, .NET 9): HUD window, settings window, themes, hardware sampling |
| `third_party/LHM/` | Vendored LibreHardwareMonitor source with local sensor fixes, packed to `third_party/local-feed` |
| `tools/` | Diagnostic helpers (sensor dump, HWiNFO shared-memory probe, build/redeploy scripts) |
| `global.json`, `nuget.config` | Pinned SDK and the local NuGet feed used for the patched LHM package |

## Requirements

- Windows 10/11 x64, .NET 9 SDK
- Administrator rights at runtime: hardware sensors need the kernel driver and ETW frame capture
  needs elevation. Without it the hardware and FPS rows stay empty.
- PresentMon for FPS/frametime: download from <https://github.com/intel/presentmon>, then set the
  `presentmon.exe` path in tray → Settings → **FPS**.

## Build

```powershell
tools\build_lhm_feed.ps1        # packs third_party/LHM into third_party/local-feed
dotnet build StrataHud -c Release
dotnet run --project StrataHud
```

Publish a runnable folder:

```powershell
dotnet publish StrataHud -c Release -r win-x64 --self-contained false
# output: StrataHud\bin\Release\net9.0-windows\win-x64\publish\OpenOverlay.exe
```

## Sensor sources

- **CPU / GPU / RAM / VRAM** — LibreHardwareMonitor. VRAM is reported in MiB, converted from the
  raw byte counters the NVIDIA driver exposes.
- **GPU hot spot** — LibreHardwareMonitor when the driver exposes it, otherwise HWiNFO's shared
  memory (`Global\HWiNFO_SENS_SM2`). Choose the behaviour with tray → Settings → Metrics →
  **HOT SPOT SOURCE** (Automatic / HWiNFO only / Built-in only). For the HWiNFO path: run a current
  HWiNFO build as administrator with Settings → Integration → **Shared Memory Support** enabled.
  NVIDIA removed Blackwell junction temperature from public NVAPI, so on RTX 50-series cards the
  HWiNFO path is the one that reports it.

## Config

`%APPDATA%\StrataHud\config.json` — plain JSON, editable by hand or through the settings window.

## Vendored code

`third_party/LHM/` is a copy of [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)
with local changes (AMD SMU/fabric clock readings, NVIDIA sensor handling). Its upstream license
and notices are kept in `third_party/LHM/LICENSE` and `third_party/LHM/THIRD-PARTY-NOTICES.txt`.
