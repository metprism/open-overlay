using System.Runtime.InteropServices;

// Confirms nvml.dll exports the plain entry points used by StrataHud/Services/NvmlSource.cs
// and that the SM clock (the CROSSBAR CLOCK source) is readable where NVAPI hides it.

if (Nvml.Init() != 0) { Console.WriteLine("nvmlInit_v2 failed"); return; }
uint count = 0;
Nvml.DeviceGetCount_v2(ref count);
Console.WriteLine($"NVML devices: {count}");

for (uint i = 0; i < count; i++)
{
    if (Nvml.DeviceGetHandleByIndex_v2(i, out IntPtr dev) != 0) continue;

    var name = new byte[96];
    Nvml.DeviceGetName(dev, name, 96);
    Console.WriteLine($"GPU {i}: {System.Text.Encoding.ASCII.GetString(name).TrimEnd('\0')}");

    foreach (var (label, type) in new[] { ("GRAPHICS", 0), ("SM", 1), ("MEM", 2), ("VIDEO", 3) })
    {
        int st = Nvml.DeviceGetClockInfo(dev, type, out uint mhz);
        Console.WriteLine($"   {label,-9} status={st} value={mhz} MHz");
    }
}

Nvml.Shutdown();

static class Nvml
{
    const string Dll = "nvml.dll";

    [DllImport(Dll, EntryPoint = "nvmlInit_v2")] public static extern int Init();
    [DllImport(Dll, EntryPoint = "nvmlShutdown")] public static extern int Shutdown();
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetCount_v2")] public static extern int DeviceGetCount_v2(ref uint deviceCount);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] public static extern int DeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetName")] public static extern int DeviceGetName(IntPtr device, byte[] name, int length);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetClockInfo")] public static extern int DeviceGetClockInfo(IntPtr device, int clockType, out uint clock);
}
