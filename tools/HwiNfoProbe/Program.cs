using System.IO.MemoryMappedFiles;
using System.Text;
using StrataHud.Services;

// Diagnostic: what does HWiNFO's shared memory actually contain for the GPU,
// and does HwiNfoSensorSource pick the hot-spot reading out of it?

using var src = new HwiNfoSensorSource();
double? hot = src.ReadGpuHotSpot();
Console.WriteLine($"HwiNfoSensorSource.ReadGpuHotSpot() = {(hot.HasValue ? hot.Value.ToString("F1") + " C" : "null")}  (IsAvailable={src.IsAvailable})");
double? xbar = src.ReadGpuCrossbarClock();
Console.WriteLine($"HwiNfoSensorSource.ReadGpuCrossbarClock() = {(xbar.HasValue ? xbar.Value.ToString("F0") + " MHz" : "null")}");

MemoryMappedFile? map = null;
string[] candidates = { "Global\\HWiNFO_SENS_SM2", "HWiNFO_SENS_SM2", "Global\\HWiNFO64_SENS_SM2", "HWiNFO64_SENS_SM2", "Global\\HWiNFO32_SENS_SM2" };
foreach (var name in candidates)
{
    try { map = MemoryMappedFile.OpenExisting(name); Console.WriteLine($"opened mapping: {name}"); break; }
    catch (Exception ex) { Console.WriteLine($"  {name}: {ex.GetType().Name}"); }
}
if (map == null)
{
    Console.WriteLine("=> HWiNFO is not running, or Settings -> Integration -> Shared Memory Support is off/expired.");
    return;
}

using var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
Console.WriteLine($"signature bytes: {view.ReadByte(0):C} {view.ReadByte(1):C} {view.ReadByte(2):C} {view.ReadByte(3):C}");
Console.WriteLine($"version={view.ReadUInt32(4)} revision={view.ReadUInt32(8)} poll_time={view.ReadInt64(12)} (age {DateTimeOffset.UtcNow.ToUnixTimeSeconds() - view.ReadInt64(12)} s)");
uint so = view.ReadUInt32(0x14), ss = view.ReadUInt32(0x18), sc = view.ReadUInt32(0x1C);
uint ro = view.ReadUInt32(0x20), rs = view.ReadUInt32(0x24), rc = view.ReadUInt32(0x28);
Console.WriteLine($"sensors: offset=0x{so:X} size=0x{ss:X} count={sc}");
Console.WriteLine($"readings: offset=0x{ro:X} size=0x{rs:X} count={rc}  capacity={view.Capacity}");

string Str(long p, int len)
{
    var sb = new StringBuilder(len);
    for (int i = 0; i < len; i++) { byte b = view.ReadByte(p + i); if (b == 0) break; sb.Append((char)b); }
    return sb.ToString();
}

var names = new Dictionary<int, string>();
for (int i = 0; i < sc; i++)
{
    long p = (long)so + (long)i * ss;
    string n = Str(p + 0x88, 128); if (n.Length == 0) n = Str(p + 0x08, 128);
    names[i] = n;
}

string[] types = { "NONE", "TEMP", "VOLT", "FAN", "CURRENT", "POWER", "CLOCK", "USAGE", "OTHER" };
int shown = 0;
int clockShown = 0;
for (int i = 0; i < rc; i++)
{
    long p = (long)ro + (long)i * rs;
    int idx = (int)view.ReadUInt32(p + 4);
    names.TryGetValue(idx, out var sensorName);
    sensorName ??= "?";
    uint t = view.ReadUInt32(p);
    string label = Str(p + 0x8C, 128); if (label.Length == 0) label = Str(p + 0x0C, 128);
    string unit = Str(p + 0x10C, 16);
    double val = view.ReadDouble(p + 0x11C);

    // Print every GPU-group reading, plus every CLOCK reading from any group, so an
    // interconnect/"crossbar"/xbar clock cannot hide under a group name we didn't expect.
    bool gpuGroup = sensorName.StartsWith("GPU", StringComparison.OrdinalIgnoreCase)
        || sensorName.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
        || sensorName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
        || sensorName.Contains("Radeon", StringComparison.OrdinalIgnoreCase);
    bool isClock = t == 6;
    if (!gpuGroup && !isClock) continue;

    string flag = (label.Contains("Crossbar", StringComparison.OrdinalIgnoreCase)
        || label.Contains("Xbar", StringComparison.OrdinalIgnoreCase)
        || label.Contains("Fabric", StringComparison.OrdinalIgnoreCase)
        || label.Contains("Interconnect", StringComparison.OrdinalIgnoreCase)) ? "   <== CROSSBAR-LIKE" : "";
    Console.WriteLine($"  [{(t < types.Length ? types[t] : t)}] {sensorName} :: {label} = {val} {unit}{flag}");
    shown++;
    if (isClock) clockShown++;
}
Console.WriteLine($"{shown} readings shown ({clockShown} CLOCK-type). " + (shown == 0 ? "Nothing published." : ""));
