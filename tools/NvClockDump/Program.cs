using System.Runtime.InteropServices;

// Dumps every clock domain NVAPI reports for each physical GPU, via nvapi_QueryInterface
// (nvapi64.dll only exports the QueryInterface thunk; the real functions are fetched by hash).
// Purpose: find out which public clock IDs a consumer GeForce card actually exposes,
// i.e. whether anything resembling an interconnect/"crossbar" clock is available.

const int MaxClocks = 32;

// NVAPI interface hashes (same values LibreHardwareMonitorLib uses).
const uint HashInitialize = 0x0150E828;
const uint HashEnumPhysicalGPUs = 0xE5AC921F;
const uint HashGetAllClockFrequencies = 0xDCB616C3;

if (!Native.TryGetFunction(HashInitialize, out InitializeDelegate initialize))
{
    Console.WriteLine("nvapi_QueryInterface(NvAPI_Initialize) failed — nvapi64.dll missing or no NVIDIA driver.");
    return;
}

int init = initialize();
if (init != 0)
{
    Console.WriteLine($"NvAPI_Initialize returned {init}.");
    return;
}
Console.WriteLine("NVAPI initialized.");

if (!Native.TryGetFunction(HashEnumPhysicalGPUs, out EnumPhysicalGPUsDelegate enumGpus))
{
    Console.WriteLine("nvapi_QueryInterface(NvAPI_EnumPhysicalGPUs) failed.");
    return;
}

var handles = new IntPtr[32];
int status = enumGpus(handles, out uint count);
if (status != 0 || count == 0)
{
    Console.WriteLine($"NvAPI_EnumPhysicalGPUs returned {status}, count={count}.");
    return;
}

if (!Native.TryGetFunction(HashGetAllClockFrequencies, out GetClocksDelegate getAllClocks))
{
    Console.WriteLine("nvapi_QueryInterface(NvAPI_GPU_GetAllClockFrequencies) failed.");
    return;
}

// NVAPI names for the public clock ids that are documented; others are printed as raw ids.

for (int g = 0; g < count; g++)
{
    Console.WriteLine($"\n=== GPU #{g} (handle {handles[g]}) ===");

    foreach (int version in new[] { 1, 2, 3 })
    {
        var clockHandles = new Native.ClockDomain[MaxClocks];
        for (int i = 0; i < MaxClocks; i++) clockHandles[i] = new Native.ClockDomain();

        var clocks = new Native.ClockFrequencies
        {
            Version = (uint)(Marshal.SizeOf<Native.ClockFrequencies>() | (version << 16)),
            Reserved = 0,
            Clocks = clockHandles,
        };

        int st = getAllClocks(handles[g], ref clocks);
        Console.WriteLine($"  GetAllClockFrequencies v{version}: status={st}");
        if (st != 0) continue;

        int present = 0;
        for (int i = 0; i < MaxClocks; i++)
        {
            if ((clocks.Clocks[i].IsPresent & 1) == 0) continue;
            present++;
            Console.WriteLine($"    clock[{i,2}] {clocks.Clocks[i].Frequency / 1000.0,10:N1} MHz");
        }
        Console.WriteLine($"    present domains: {present}");
    }
}

static class Native
{
    private const string Dll = "nvapi64.dll";

    [DllImport(Dll, EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl, PreserveSig = true)]
    private static extern IntPtr QueryInterface(uint interfaceId);

    public static bool TryGetFunction<T>(uint hash, out T func) where T : Delegate
    {
        IntPtr ptr = QueryInterface(hash);
        if (ptr == IntPtr.Zero)
        {
            func = null!;
            return false;
        }
        func = Marshal.GetDelegateForFunctionPointer<T>(ptr);
        return true;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct ClockDomain
    {
        public uint IsPresent;
        public uint Frequency;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct ClockFrequencies
    {
        public uint Version;
        public uint Reserved;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public ClockDomain[] Clocks;
    }
}

internal delegate int InitializeDelegate();

internal delegate int EnumPhysicalGPUsDelegate(
    [MarshalAs(UnmanagedType.LPArray, SizeConst = 32)] IntPtr[] gpuHandles, out uint count);

internal delegate int GetClocksDelegate(IntPtr gpuHandle, ref Native.ClockFrequencies clocks);
