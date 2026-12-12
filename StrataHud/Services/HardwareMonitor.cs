using LibreHardwareMonitor.Hardware;

namespace StrataHud.Services;

/// <summary>Snapshot of all hardware values, refreshed on a background timer.</summary>
public class HardwareSnapshot
{
    public double? CpuLoad, CpuTemp, CpuClock, CpuPower, CpuBoost;        // %, degC, MHz, W, MHz
    public double? CpuFabricClock;                                        // MHz (Infinity Fabric / "crossbar" clock, FCLK)
    public double? GpuCrossbarClock;                                      // MHz (NVIDIA SM/processor domain: the nearest readable stand-in for a crossbar clock)
    public double? GpuBusLoad, GpuMemCtrlLoad;                           // % (NVAPI BusInterface / FrameBuffer utilization domains)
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

    /// <summary>"Auto" (built-in first, HWiNFO fallback), "HWiNFO" (HWiNFO only), "BuiltIn". Set from config.</summary>
    public static string HotSpotMode { get; set; } = "Auto";

    /// <summary>True when HWiNFO's shared memory is currently readable (Shared Memory Support on).</summary>
    public static bool HWiNFOConnected { get; private set; }

    public HardwareMonitor()
    {
        _computer.IsCpuEnabled = true;
        _computer.IsGpuEnabled = true;
        try { _computer.Open(); } catch { /* access may be restricted; HUD just shows what it can */ }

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

    private static HardwareSnapshot Clone(HardwareSnapshot s) => new()
    {
        CpuLoad = s.CpuLoad, CpuTemp = s.CpuTemp, CpuClock = s.CpuClock, CpuPower = s.CpuPower, CpuBoost = s.CpuBoost,
        CpuFabricClock = s.CpuFabricClock,
        GpuCrossbarClock = s.GpuCrossbarClock, GpuBusLoad = s.GpuBusLoad, GpuMemCtrlLoad = s.GpuMemCtrlLoad,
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
        double? fabric = null;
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
                    if (s.Name.Equals("Fabric", StringComparison.OrdinalIgnoreCase))
                    {
                        // Infinity Fabric clock (FCLK) — the chip's interconnect/"crossbar" clock,
                        // exposed by the AMD SMU performance-monitor table on supported Ryzen parts.
                        if (v > 0) fabric = Math.Max(fabric ?? 0, v);
                    }
                    else if (s.Name.Contains("Average Effective", StringComparison.OrdinalIgnoreCase))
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
        snap.CpuFabricClock = fabric;
    }

    private void PollGpu(IHardware gpu, HardwareSnapshot snap)
    {
        double? load = null, temp = null, fan = null, power = null, vramUsed = null, vramTotal = null;
        double? voltage = null, hotSpot = null, memTemp = null, vramClock = null, crossbarClock = null;
        double busSum = 0, memCtrlSum = 0;
        int busCount = 0, memCtrlCount = 0;
        double clockSum = 0;
        int clockCount = 0;

        foreach (var s in gpu.Sensors)
        {
            {
                if (s.Value is not { } v) continue;

                switch (s.SensorType)
                {
                    // NVAPI utilization domains (NvidiaGpu.cs GetUtilizationDomainName):
                    // "GPU Bus" = BusInterface, "GPU Memory Controller" = FrameBuffer. These are
                    // the only fabric-flavoured NVIDIA metrics that exist (percent, never a clock),
                    // so they get their own rows instead of feeding the core-load max.
                    case SensorType.Load when s.Name.Contains("Bus", StringComparison.OrdinalIgnoreCase):
                        busSum += v; busCount++;
                        break;
                    case SensorType.Load when s.Name.Contains("Memory Controller", StringComparison.OrdinalIgnoreCase):
                        memCtrlSum += v; memCtrlCount++;
                        break;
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
            if (fromHwinfo is { } hx && hx > 0) crossbarClock = hx;
            else crossbarClock ??= _nvml.SmClock(snap.GpuName);
        }

        snap.GpuCrossbarClock = crossbarClock;
        snap.GpuBusLoad = busCount > 0 ? busSum / busCount : null;
        snap.GpuMemCtrlLoad = memCtrlCount > 0 ? memCtrlSum / memCtrlCount : null;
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

