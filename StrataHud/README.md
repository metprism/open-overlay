# StrataHud

A lightweight Windows performance overlay in the spirit of MangoHud — a native alternative
to RivaTuner Statistics Server, with MangoHud-style per-metric customization.

## Features
- Transparent, topmost, click-through overlay (games keep mouse/keyboard focus)
- **F10** toggles the HUD; tray icon for Settings / Show-Hide / Reload / Exit
- Metrics: FPS, 1% low, frametime, CPU load/temp/clock/power, GPU load/temp/clock/fan/power,
  RAM, VRAM — each toggleable, renameable, individually colorable
- Hardware stats via LibreHardwareMonitor (NVIDIA/AMD/Intel GPUs, Intel/AMD CPUs)
- Real frame pacing via Intel PresentMon (ETW), same source class RTSS uses
- MangoHud-like plain config file (`%APPDATA%\StrataHud\config.json`) **plus** a GUI settings
  editor (Display / Metrics / FPS tabs) with Apply + Save

## Build & run
```
dotnet build StrataHud
dotnet run --project StrataHud
```
Or run the built exe: `StrataHud\bin\Debug\net9.0-windows\StrataHud.exe`

## FPS capture setup
1. Download PresentMon from https://intel.github.io/PresentMon/ and unzip it.
2. In StrataHud: tray icon → Settings → **FPS** tab → set the presentmon.exe path
   (optionally filter to your game's process name to cut overhead).
3. Run StrataHud **as administrator** — ETW capture of other processes needs elevation.
   Without it, hardware stats still work; FPS rows just stay empty.

## Customization
- Edit `config.json` directly, or use the Settings GUI. "Reload config from disk" in the
  tray menu picks up external edits live.
- Uncheck "Click-through" to drag the HUD with the mouse; its position is saved on release.
- Colors accept `#RGB`, `#AARRGGBB`, or named colors.

## Notes
- Some sensors (power, VRAM, fans) depend on what your GPU/CPU drivers expose.
- 1% low is computed over the trailing frame window (default 250 frames, configurable).