using System.Runtime.InteropServices;

namespace StrataHud.Services;

/// <summary>
/// Minimal NVML (nvml.dll) reader for the NVIDIA SM clock.
///
/// Why this exists: NVAPI's NvAPI_GPU_GetAllClockFrequencies only hands out the domains it
/// chooses to publish, and on Ada (verified on an RTX 4080) the Processor/SM domain id 7 is
/// NOT among them — the probe finds Graphics 0, Memory 4 and Video 8 only. NVML's
/// nvmlDeviceGetClockInfo(NVML_CLOCK_SM) does report the SM clock on the same card
/// (3015 MHz idle, max.sm 3165 MHz), so NVML is the fallback source for the CROSSBAR CLOCK row.
///
/// NVAPI and NVML are both driver-supplied; nvml.dll exports plain symbol names (unlike
/// nvapi64.dll, which only exports nvapi_QueryInterface).
/// </summary>
public sealed class NvmlSource : IDisposable
{
    private const string Dll = "nvml.dll";

    private const int ClockGraphics = 0;
    private const int ClockSm = 1;
    private const int ClockMemory = 2;
    private const int ClockVideo = 3;

    private const int MaxGpus = 16;
    private const int DeviceNameLength = 96;

    private readonly IntPtr[] _handles = new IntPtr[MaxGpus];
    private readonly string[] _names = new string[MaxGpus];
    private int _count;
    private bool _ready;

    public NvmlSource()
    {
        try
        {
            if (Init_v2() != 0) return;

            uint count = 0;
            if (DeviceGetCount_v2(ref count) != 0 || count == 0) return;

            _count = (int)Math.Min(count, MaxGpus);
            for (int i = 0; i < _count; i++)
            {
                if (DeviceGetHandleByIndex_v2((uint)i, out _handles[i]) != 0) continue;

                var name = new byte[DeviceNameLength];
                if (DeviceGetName(_handles[i], name, DeviceNameLength) == 0)
                    _names[i] = System.Text.Encoding.ASCII.GetString(name).TrimEnd('\0');
            }

            _ready = true;
        }
        catch
        {
            // nvml.dll missing (no NVIDIA driver) or entry points unavailable: row stays hidden.
            _ready = false;
        }
    }

    /// <summary>SM-domain clock in MHz, or null when NVML has no reading for this GPU.</summary>
    public double? SmClock(string gpuName) => ReadClock(gpuName, ClockSm);

    /// <summary>Video-engine clock in MHz, or null when NVML has no reading for this GPU.</summary>
    public double? VideoClock(string gpuName) => ReadClock(gpuName, ClockVideo);

    private double? ReadClock(string gpuName, int clockType)
    {
        if (!_ready) return null;

        int index = IndexOf(gpuName);
        if (index < 0) return null;

        try
        {
            if (DeviceGetClockInfo(_handles[index], clockType, out uint mhz) != 0) return null;
            return mhz > 0 ? mhz : null; // NVML returns 0 when the domain is not readable.
        }
        catch
        {
            return null;
        }
    }

    private int IndexOf(string gpuName)
    {
        if (!string.IsNullOrEmpty(gpuName))
        {
            for (int i = 0; i < _count; i++)
                if (_handles[i] != IntPtr.Zero && _names[i] == gpuName) return i;
        }

        // No name match (LHM may decorate the model name): take the first GPU that has a handle.
        for (int i = 0; i < _count; i++)
            if (_handles[i] != IntPtr.Zero) return i;

        return -1;
    }

    public void Dispose()
    {
        if (!_ready) return;
        try { Shutdown(); } catch { /* best effort */ }
        _ready = false;
    }

    [DllImport(Dll, EntryPoint = "nvmlInit_v2")]
    private static extern int Init_v2();

    [DllImport(Dll, EntryPoint = "nvmlShutdown")]
    private static extern int Shutdown();

    [DllImport(Dll, EntryPoint = "nvmlDeviceGetCount_v2")]
    private static extern int DeviceGetCount_v2(ref uint deviceCount);

    [DllImport(Dll, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    private static extern int DeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport(Dll, EntryPoint = "nvmlDeviceGetName")]
    private static extern int DeviceGetName(IntPtr device, byte[] name, int length);

    [DllImport(Dll, EntryPoint = "nvmlDeviceGetClockInfo")]
    private static extern int DeviceGetClockInfo(IntPtr device, int clockType, out uint clock);
}
