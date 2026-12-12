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
| `third_party/PresentMon/` | Pinned PresentMon console build (`PresentMon-2.6.1-x64.exe`, MIT) shipped next to `OpenOverlay.exe` under `presentmon\` |
| `tools/` | Diagnostic helpers (sensor dump, HWiNFO shared-memory probe, build/redeploy scripts) |
| `global.json`, `nuget.config` | Pinned SDK and the local NuGet feed used for the patched LHM package |

## Requirements

- Windows 10/11 x64, .NET 9 SDK
- Administrator rights at runtime: hardware sensors need the kernel driver and ETW frame capture
  needs elevation. Without it the hardware and FPS rows stay empty.
- **PresentMon is included**: the pinned 2.6.1 console build ships in `presentmon\` beside
  `OpenOverlay.exe` and is used automatically (leave the path blank in tray → Settings → **FPS**).
  Auto-detect still falls back to an installed Intel PresentMon / CapFrameX / RTSS copy if the
  bundled one is missing. The console build is required — `PresentMonUI.exe` cannot emit CSV.
- **HWiNFO is not included** (freeware, redistribution is not permitted). Install HWiNFO 64
  **8.16.5600 or newer** and enable Settings → Integration → **Shared Memory Support** for the GPU
  hot spot and CROSSBAR CLOCK readings; the settings window reports the installed version and
  warns when it is older than the verified baseline.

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
- **CPU temperature and clocks** — come from the AMD SMU performance-monitor table, so they need a
  ring0 driver. LibreHardwareMonitor defaults to its own HAWK driver; when that one cannot be opened
  the CPU group reports no temperature at all and every clock as null/0, so the overlay switches the
  open session to the **PawnIO** driver (a separately installed, signed service) and reads the SMU
  table through it. Verified on a Ryzen 7 9800X3D: CPU TEMP 48 °C (Tctl/Tdie), CPU CLOCK from the
  per-core clocks, CPU BOOST 5425 MHz. If neither driver is available those rows simply stay hidden.
- **GPU hot spot** — LibreHardwareMonitor when the driver exposes it, otherwise HWiNFO's shared
  memory (`Global\HWiNFO_SENS_SM2`). Choose the behaviour with tray → Settings → Metrics →
  **HOT SPOT SOURCE** (Automatic / HWiNFO only / Built-in only). For the HWiNFO path: run HWiNFO 64
  8.16.5600 or newer as administrator with Settings → Integration → **Shared Memory Support** enabled.
  NVIDIA removed Blackwell junction temperature from public NVAPI, so on RTX 50-series cards the
  HWiNFO path is the one that reports it.
- **GPU crossbar clock** — HWiNFO's `GPU Crossbar Clock` reading (its own clock domain, not the SM
  / shader clock; e.g. 2625 MHz alongside a 3015 MHz GPU clock on an RTX 4080). NVAPI and NVML have
  no crossbar domain, so the NVML SM clock is used only when HWiNFO is not publishing.

## Frame rate limit and unlock (NVIDIA)

Tray → Settings → **FPS** has a *NVIDIA FRAME LIMITER (DRIVER-LEVEL)* block:

- **Cap the game at N FPS** writes the driver's own *Max Frame Rate* setting (NVAPI DRS setting
  `Frame Rate Limiter`, id `0x10835002`, 1–1023), so it limits the frames the game really renders —
  not just how often the overlay repaints. Turning it off writes `0`, which is the driver's "Off".
- **Allow frames above the monitor refresh rate** sets the driver's *Vertical Sync* to Force Off
  (`0x00A879CF` / `VSYNCMODE_FORCEOFF`). This is what lets windowed and borderless games run past
  the panel's refresh rate instead of waiting for a swap; it can tear, and a game with its own VSync
  enabled still follows itself. Switching it back off restores the value the driver held before the
  overlay changed it (kept in `FpsVsyncRestoreValue`), so a limit set by hand in the NVIDIA Control
  Panel is put back rather than reset to a default.
- Both are written to the driver's current 3D settings profile and need administrator rights, which
  `OpenOverlay.exe` already requests. Nothing is written when the requested state already matches
  the driver, and the status line always reports what the driver is actually doing.
- AMD GPUs have no NVAPI; the settings window says so instead of changing anything.

The overlay's own redraw rate is the separate **Update ms** field (Settings → Appearance), 100–5000 ms.

`tools/NvFrlProbe` reads and writes these driver settings from the command line (`names` lists every
setting id the installed driver exposes, `set <fps> --id <hex>` writes one and puts the old value
back), and `tools/NvFrlCheck` runs the same code path the settings window uses. Both were verified
on an RTX 4080 with driver-side save, read-back and restore.

## Latency and frame generation

The FPS group has three extra rows (Settings → Metrics, listed under the FPS group at the bottom):

- **LATENCY** — a number on its own, not read off the frametime graph. PresentMon is asked for an
  input→display measurement first (`MsClickToPhotonLatency`, then `MsAllInputToPhotonLatency`: the
  earliest click or key press that made it into that frame, up to the moment it was displayed) and
  falls back per frame to present→display (`MsUntilDisplayed`) when the game recorded no input for
  that frame. The row shows the median of the frames in the window, so one bad frame does not move
  it. It reads `NA` while capturing if PresentMon produced no latency for that game, and stays hidden
  entirely when no capture is running.
- **FRAME GEN FPS** and **FRAME GEN LATENCY** — what frame generation (DLSS Frame Generation, FSR 3)
  does to the numbers above. **FRAME GEN FPS is the frame rate actually put on screen**, i.e. the rate
  of everything presented, rendered and generated together, while **FPS / 1% LOW / FRAME TIME above
  describe only the frames the game rendered** — with 2x generation on a 60 fps game, FPS reads ~60 and
  FRAME GEN FPS reads ~120. FRAME GEN LATENCY is the same total system latency as **LATENCY** (a
  generated frame is not a shorter pipeline, it is the same click-to-display path), shown only while
  generation is running. Capture runs with PresentMon's `--track_frame_type` so the `FrameType`
  column is available; anything other than `Application` counts as generated. Both rows show `NA`
  until frame generation is detected, so they are visible in the HUD before you turn it on.
  An older PresentMon build that rejects `--track_frame_type` is retried without the flag; FPS,
  1% low and frametime keep working and the two frame-gen rows stay `NA`.
  `tools/FrameMathCheck` replays a synthetic 2x/3x generation stream through the shipped maths and
  prints the rendered and displayed rates it derives.

Settings → FPS shows which latency source is supplying the numbers and which frame type labels the
capture reported, so a missing row can be told apart from a broken capture. `tools/PmLatencyCheck`
replays a saved PresentMon CSV (`PmLatencyCheck <csv>`, default `%TEMP%\pmhdr2.txt`) through the same
parser and prints the row values.

## Running it

FPS capture is automatic: `fpsEnabled` defaults to true and an **empty** `presentMonPath` means
"find it yourself", so a fresh install starts capturing as soon as `OpenOverlay.exe` starts — no
browsing, no toggles. The bundled `presentmon\PresentMon-2.6.1-x64.exe` wins; if it is missing, the
best PresentMon already installed on the PC is used. The FPS page in Settings shows what was picked
and only needs a path if you want a specific `presentmon.exe`.

One copy runs at a time. Starting a second `OpenOverlay.exe` shows "Open Overlay is already running"
and exits, because the HUD, the tray icon and the PresentMon trace session all belong to the first
copy — use the tray icon for Settings, Show / hide HUD, or Exit.

## Config

`%APPDATA%\StrataHud\config.json` — plain JSON, editable by hand or through the settings window.

## Vendored code

`third_party/LHM/` is a copy of [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)
with local changes (AMD SMU/fabric clock readings, NVIDIA sensor handling). Its upstream license
and notices are kept in `third_party/LHM/LICENSE` and `third_party/LHM/THIRD-PARTY-NOTICES.txt`.

`third_party/PresentMon/` holds the pinned [PresentMon](https://github.com/GameTechDev/PresentMon)
console binary used for frame pacing; it is MIT-licensed by Intel Corporation and its license text
is kept beside the binary in `third_party/PresentMon/LICENSE.txt`.
