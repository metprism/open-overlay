using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.KernelDriver;

namespace StrataHud.Services;

/// <summary>Snapshot of all hardware values, refreshed on a background timer.</summary>
public class HardwareSnapshot
{
    public double? CpuLoad, CpuTemp, CpuClock, CpuPower, CpuBoost;        // %, degC, MHz, W, MHz
    public double? GpuCrossbarClock;                                      // MHz (HWiNFO "GPU Crossbar Clock"; NVML SM clock only as fallback)
    public double? GpuLoad, GpuTemp, GpuClock, GpuFan, GpuPower; // %, degC, MHz, RPM, W
    public double? GpuVoltage, GpuHotSpot, GpuMemTemp;           // V, degC, degC
    public double? GpuVramClock;                                  // MHz
    public double? RamUsed, RamTotal;                            // GiB
    public double? VramUsed, VramTotal;                          // MiB
    public string CpuName = "", GpuName = "";
    /// <summary>Which source fed HOT SPOT this poll: "" (none), "LHM", or "HWiNFO".</summary>
    public string HotSpotSource = "";
    public bool Available;
}

public class HardwareMonitor : IDisposable
{
    private readonly Computer _computer = new();
    private readonly System.Threading.Timer _timer;
    private readonly Microsoft.VisualBasic.Devices.ComputerInfo _info = new();
    private readonly HwiNfoSensorSource _hwinfo = new();
    /// <summary>NVML reader used for the NVIDIA SM clock (the CROSSBAR CLOCK source).</summary>
    private readonly NvmlSource _nvml = new();
    private readonly object _lock = new();
    private HardwareSnapshot _snapshot = new();
    private bool _computerOpened;
    private bool _ring0Retried;
    private int _polls;

    /// <summary>"Auto" (built-in first, HWiNFO fallback), "HWiNFO" (HWiNFO only), "BuiltIn". Set from config.</summary>
    public static string HotSpotMode { get; set; } = "Auto";

    /// <summary>True when HWiNFO's shared memory is currently readable (Shared Memory Support on).</summary>
    public static bool HWiNFOConnected { get; private set; }

    public HardwareMonitor()
    {
        _computer.IsCpuEnabled = true;
        _computer.IsGpuEnabled = true;
        try { _computer.Open(); _computerOpened = true; } catch { /* access may be restricted; HUD just shows what it can */ }

        SelectRing0Driver();

        foreach (var hw in _computer.Hardware)
        {
            if (hw.HardwareType == HardwareType.Cpu) _snapshot.CpuName = hw.Name;
            else if (hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                _snapshot.GpuName = hw.Name;
        }

        _timer = new System.Threading.Timer(_ => Poll(), null, dueTime: 0, period: 1000);
    }

    public HardwareSnapshot Snapshot
    {
        get { lock (_lock) return Clone(_snapshot); }
    }

    /// <summary>
    /// Ryzen CPU temperature and clock sensors come out of the SMU performance-monitor table,
    /// which needs a ring0 driver. LibreHardwareMonitor can use its own HAWK driver or the
    /// separately installed PawnIO service, and it defaults to HAWK. Where HAWK is not usable
    /// the CPU group comes back with no temperature sensor at all and every clock reading null
    /// or 0, so if that happens the open session is switched to PawnIO. Switching is only done
    /// when the default backend produced no usable CPU temperature, so machines where HAWK works
    /// keep using it.
    /// </summary>
    private void SelectRing0Driver()
    {
        if (!_computerOpened || HasCpuTemperature()) return;

        try
        {
            _computer.SwitchHardwareDriver(HardwareDriverKind.PawnIo);
        }
        catch
        {
            // PawnIO is not installed or could not be opened. SwitchHardwareDriver restores
            // the previous driver and reopens the session on failure, so just keep polling.
        }
    }

    /// <summary>True when the CPU group publishes at least one plausible temperature reading.</summary>
    private bool HasCpuTemperature()
    {
        foreach (var hw in _computer.Hardware)
        {
            if (hw.HardwareType != HardwareType.Cpu) continue;
            try { hw.Update(); } catch { }
            foreach (var s in hw.Sensors)
                if (s.SensorType == SensorType.Temperature && s.Value is > 0) return true;
        }
        return false;
    }

    private static HardwareSnapshot Clone(HardwareSnapshot s) => new()
    {
        CpuLoad = s.CpuLoad, CpuTemp = s.CpuTemp, CpuClock = s.CpuClock, CpuPower = s.CpuPower, CpuBoost = s.CpuBoost,
        GpuCrossbarClock = s.GpuCrossbarClock,
        GpuLoad = s.GpuLoad, GpuTemp = s.GpuTemp, GpuClock = s.GpuClock, GpuFan = s.GpuFan, GpuPower = s.GpuPower,
        GpuVoltage = s.GpuVoltage, GpuHotSpot = s.GpuHotSpot, GpuMemTemp = s.GpuMemTemp,
        GpuVramClock = s.GpuVramClock,
        RamUsed = s.RamUsed, RamTotal = s.RamTotal, VramUsed = s.VramUsed, VramTotal = s.VramTotal,
        CpuName = s.CpuName, GpuName = s.GpuName, HotSpotSource = s.HotSpotSource, Available = s.Available,
    };

    private void Poll()
    {
        try
        {
            var snap = new HardwareSnapshot { CpuName = _snapshot.CpuName, GpuName = _snapshot.GpuName };

            foreach (var hw in _computer.Hardware)
            {
                hw.Update();
                if (hw.HardwareType == HardwareType.Cpu) PollCpu(hw, snap);
                else if (hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                    PollGpu(hw, snap);
            }

            ResolveHotSpot(snap);

            // System RAM via the OS.
            snap.RamTotal = _info.TotalPhysicalMemory / 1024.0 / 1024 / 1024;
            snap.RamUsed = (_info.TotalPhysicalMemory - _info.AvailablePhysicalMemory) / 1024.0 / 1024 / 1024;

            snap.Available = snap.CpuLoad.HasValue || snap.GpuLoad.HasValue || snap.RamUsed.HasValue;

            lock (_lock) _snapshot = snap;

            // Give the ring0 driver selection one more chance if the first pass produced no
            // CPU temperature at all (a driver that was busy while the app started).
            if (!snap.CpuTemp.HasValue && !_ring0Retried && ++_polls >= 5)
            {
                _ring0Retried = true;
                SelectRing0Driver();
            }
        }
        catch
        {
            // A failed poll must never crash the app; keep the last good snapshot.
        }
    }

    /// <summary>
    /// HOT SPOT sourcing. Blackwell (RTX 50) has no public NVAPI junction reading, so the
    /// built-in path often reports nothing or 0; HWiNFO's shared memory does have it.
    ///   Auto     - built-in value if it is plausible, otherwise HWiNFO
    ///   HWiNFO   - HWiNFO only (built-in ignored)
    ///   BuiltIn  - never touch HWiNFO
    /// </summary>
    private void ResolveHotSpot(HardwareSnapshot snap)
    {
        string mode = HotSpotMode;
        double? native = snap.GpuHotSpot;
        bool nativeOk = native is > 0;

        if (mode.Equals("BuiltIn", StringComparison.OrdinalIgnoreCase))
        {
            HWiNFOConnected = false;
            snap.HotSpotSource = nativeOk ? "LHM" : "";
            return;
        }

        double? ext = mode.Equals("HWiNFO", StringComparison.OrdinalIgnoreCase) || !nativeOk
            ? _hwinfo.ReadGpuHotSpot()
            : null;

        // In HWiNFO-only mode we still probe once per poll so the settings page can report
        // whether the shared-memory interface is alive.
        if (mode.Equals("HWiNFO", StringComparison.OrdinalIgnoreCase) && ext == null && nativeOk)
            HWiNFOConnected = _hwinfo.IsAvailable;
        else
            HWiNFOConnected = _hwinfo.IsAvailable && ext != null;

        if (mode.Equals("HWiNFO", StringComparison.OrdinalIgnoreCase))
        {
            if (ext is > 0) { snap.GpuHotSpot = ext; snap.HotSpotSource = "HWiNFO"; }
            else { snap.GpuHotSpot = nativeOk ? native : null; snap.HotSpotSource = nativeOk ? "LHM" : ""; }
            return;
        }

        if (!nativeOk && ext is > 0)
        {
            snap.GpuHotSpot = ext;
            snap.HotSpotSource = "HWiNFO";
        }
        else
        {
            snap.HotSpotSource = nativeOk ? "LHM" : "";
        }
    }

    private static void PollCpu(IHardware cpu, HardwareSnapshot snap)
    {
        double? load = null, temp = null, power = null;
        double? clock = null;
        double avgEffective = 0; bool hasAvgEffective = false; // "Cores (Average Effective)"
        double avgClock = 0; bool hasAvg = false;              // "Cores (Average)"
        double coreSum = 0; int coreCount = 0; double coreMax = 0;                 // per-core clocks (effective or raw)

        foreach (var s in cpu.Sensors)
        {
            if (s.Value is not { } v) continue;

            switch (s.SensorType)
            {
                case SensorType.Load when s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase):
                    load = Math.Max(load ?? 0, v);
                    break;
                case SensorType.Temperature when s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase)
                    || s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase)
                    || s.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase)
                    || s.Name.Contains("Tdie", StringComparison.OrdinalIgnoreCase):
                    // 0 degC means unreadable (MSR/SMU sensors need elevation on Ryzen); never show a fake 0.
                    if (v > 0) temp = Math.Max(temp ?? 0, v);
                    break;
                case SensorType.Clock:
                    if (s.Name.Contains("Average Effective", StringComparison.OrdinalIgnoreCase))
                    { avgEffective = v; hasAvgEffective = true; }
                    else if (s.Name.Contains("Average", StringComparison.OrdinalIgnoreCase))
                    { avgClock = v; hasAvg = true; }
                    else if (s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) && v > 0)
                    {
                        coreSum += v; coreCount++;
                        // Ryzen's per-core "(Effective)" sensors report the sustained
                        // aperf/mperf frequency; the raw "Core #N" ones are the current
                        // FID clock, and their maximum is the boost frequency.
                        if (!s.Name.Contains("Effective", StringComparison.OrdinalIgnoreCase))
                            coreMax = Math.Max(coreMax, v);
                    }
                    break;
                case SensorType.Power when s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase):
                    // Same story as temp: exactly 0 W from the SMU sensor means unreadable.
                    if (v > 0) power = Math.Max(power ?? 0, v);
                    break;
            }
        }

        // Preference: average effective clock (actual operating freq) > per-core average >
        // nominal average clock. Anything reading 0 is treated as "no data" (row hides).
        if (hasAvgEffective && avgEffective > 0) clock = avgEffective;
        else if (coreCount > 0) clock = coreSum / coreCount;
        else if (hasAvg && avgClock > 0) clock = avgClock;

        snap.CpuLoad = load;
        snap.CpuTemp = temp;
        snap.CpuClock = clock;
        snap.CpuBoost = coreMax > 0 ? coreMax : null;
        snap.CpuPower = power;
    }

    private void PollGpu(IHardware gpu, HardwareSnapshot snap)
    {
        double? load = null, temp = null, fan = null, power = null, vramUsed = null, vramTotal = null;
        double? voltage = null, hotSpot = null, memTemp = null, vramClock = null, crossbarClock = null;
        double clockSum = 0;
        int clockCount = 0;

        foreach (var s in gpu.Sensors)
        {
            {
                if (s.Value is not { } v) continue;

                switch (s.SensorType)
                {
                    case SensorType.Load when s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase)
                        || s.Name.Contains("3D", StringComparison.OrdinalIgnoreCase):
                        // Only the compute-engine load. A plain "GPU" match would also swallow
                        // "GPU Memory" (VRAM occupancy, 95%+ while gaming), "GPU Power" and
                        // "GPU Board Power", which LHM reports as Load sensors and which inflated
                        // the GPU row to the VRAM number.
                        load = Math.Max(load ?? 0, v);
                        break;
                    case SensorType.Temperature when s.Name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase):
                        hotSpot = Math.Max(hotSpot ?? 0, v);
                        break;
                    case SensorType.Temperature when s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase):
                        memTemp = Math.Max(memTemp ?? 0, v);
                        break;
                    case SensorType.Temperature when s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase):
                        temp = Math.Max(temp ?? 0, v);
                        break;
                    case SensorType.Voltage when voltage == null:
                        voltage = v; // e.g. "GPU Core" voltage on NVIDIA/AMD
                        break;
                    case SensorType.Clock when s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase)
                        || s.Name.Contains("VRAM", StringComparison.OrdinalIgnoreCase):
                        vramClock = Math.Max(vramClock ?? 0, v); // e.g. NVIDIA "GPU Memory"
                        break;
                    case SensorType.Clock when s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase)
                        || s.Name.Contains("Graphics", StringComparison.OrdinalIgnoreCase):
                        clockSum += v; clockCount++;
                        break;
                    case SensorType.Clock when s.Name.Contains("Shader", StringComparison.OrdinalIgnoreCase)
                        || s.Name.Contains("Processor", StringComparison.OrdinalIgnoreCase):
                        // NVAPI public clock id 7 (Processor / SM), surfaced by LHM as "GPU Shader".
                        // NVIDIA exposes no fabric clock at all (only Graphics 0, Memory 4,
                        // Processor 7, Video 8), so this SM-domain clock is what the CROSSBAR row shows.
                        crossbarClock = Math.Max(crossbarClock ?? 0, v);
                        break;
                    case SensorType.Fan:
                        fan = Math.Max(fan ?? 0, v);
                        break;
                    case SensorType.Power:
                        power = Math.Max(power ?? 0, v);
                        break;
                    case SensorType.Data: // was SmallData in 0.9.6; renamed in current LHM
                        // "GPU Memory Used" / "GPU Memory Total" report raw BYTES from NVAPI
                        // (NvidiaGpu.cs -> NvMemoryInfoEx). Only match "GPU Memory *" names so
                        // the D3D counters, which are already MiB, can't leak into the max.
                        if (s.Name.StartsWith("GPU Memory", StringComparison.OrdinalIgnoreCase)
                            && !s.Name.Contains("D3D", StringComparison.OrdinalIgnoreCase))
                        {
                            if (s.Name.Contains("Used", StringComparison.OrdinalIgnoreCase))
                                vramUsed = Math.Max(vramUsed ?? 0, ToMiB(v));
                            if (s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase))
                                vramTotal = Math.Max(vramTotal ?? 0, ToMiB(v));
                        }
                        break;
                }
            }
        }

        snap.GpuLoad = load;
        snap.GpuTemp = temp;
        snap.GpuClock = clockCount > 0 ? clockSum / clockCount : null;
        snap.GpuFan = fan;
        snap.GpuPower = power;
        snap.GpuVoltage = voltage;
        snap.GpuHotSpot = hotSpot;
        snap.GpuMemTemp = memTemp;
        snap.GpuVramClock = vramClock;

        // CROSSBAR CLOCK source order: HWiNFO (only build that may label an NVIDIA interconnect
        // clock explicitly) -> LibreHardwareMonitor's NVAPI "GPU Shader" sensor (public clock id 7,
        // absent on Ada) -> NVML NVML_CLOCK_SM, which does report the SM clock on the same cards.
        if (gpu.HardwareType == HardwareType.GpuNvidia)
        {
            double? fromHwinfo = null;
            try { fromHwinfo = _hwinfo.ReadGpuCrossbarClock(); } catch { }

            // CROSSBAR CLOCK is a HWiNFO reading. When HWiNFO is installed but not publishing
            // (closed, or its shared memory expired) start it instead of quietly showing the SM
            // clock as a crossbar. HotSpotSource=BuiltIn is the existing "never touch HWiNFO" switch.
            if (fromHwinfo == null &&
                !HotSpotMode.Equals("BuiltIn", StringComparison.OrdinalIgnoreCase))
                _hwinfo.EnsurePublishing();

            if (fromHwinfo is { } hx && hx > 0) crossbarClock = hx;
            else crossbarClock ??= _nvml.SmClock(snap.GpuName);
        }

        snap.GpuCrossbarClock = crossbarClock;
        snap.VramUsed = vramUsed;
        snap.VramTotal = vramTotal;
    }

    /// <summary>
    /// GPU memory sensors report raw bytes on NVIDIA (NVAPI) and AMD, but some
    /// vendor paths already hand back MiB. Bytes for even 1 MiB is 1048576, so
    /// anything at or under 1000000 is already a MiB figure; normalize to MiB.
    /// </summary>
    private static double ToMiB(double v) =>
        v >= 1_000_000 ? v / (1024.0 * 1024.0) : v;

    public void Dispose()
    {
        _timer.Dispose();
        try { _hwinfo.Dispose(); } catch { }
        try { _nvml.Dispose(); } catch { }
        try { _computer.Close(); } catch { }
    }
}

