using System.Text;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.KernelDriver;

// Compares the two built-in ring0 backends (HAWK vs PawnIO) for CPU sensors.
var outPath = Path.Combine(Path.GetTempPath(), "OpenOverlay_cpuprobe.txt");
var sb = new StringBuilder();
sb.AppendLine("CPU sensor probe " + DateTime.Now);
sb.AppendLine("Elevated: " + (new System.Security.Principal.WindowsPrincipal(
    System.Security.Principal.WindowsIdentity.GetCurrent())
    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)));

void Pass(HardwareDriverKind kind)
{
    sb.AppendLine();
    sb.AppendLine($"########## driver kind = {kind} ##########");
    try
    {
        HardwareDriver.Kind = kind;
        var avail = typeof(HardwareDriver).GetMethod("IsCurrentDriverAvailable",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        sb.AppendLine($"IsCurrentDriverAvailable(before open) = {avail?.Invoke(null, null) ?? "(n/a)"}");
        sb.AppendLine($"actual Kind = {HardwareDriver.Kind}");
    }
    catch (Exception ex)
    {
        sb.AppendLine("driver kind set/availability failed: " + ex.Message);
    }

    try
    {
        var computer = new Computer { IsCpuEnabled = true, IsGpuEnabled = false };
        computer.Open();
        foreach (var hw in computer.Hardware)
        {
            hw.Update();
            sb.AppendLine();
            sb.AppendLine($"== {hw.HardwareType} : {hw.Name}");
            foreach (var s in hw.Sensors)
                sb.AppendLine($"  [{s.SensorType}] {s.Name} = {s.Value?.ToString("F2") ?? "null"}");
            sb.AppendLine(hw.GetReport());
        }
        computer.Close();
    }
    catch (Exception ex)
    {
        sb.AppendLine("ERROR: " + ex);
    }

    try
    {
        var asm = typeof(Computer).Assembly;
        var t = asm.GetType("LibreHardwareMonitor.Hardware.RyzenSMU");
        sb.AppendLine();
        sb.AppendLine("== RyzenSMU diagnostic ==");
        if (t == null) { sb.AppendLine("type not found"); return; }
        var smu = System.Activator.CreateInstance(t, nonPublic: true);
        sb.AppendLine((t.GetMethod("GetReport")?.Invoke(smu, null) as string) ?? "(no report)");
    }
    catch (Exception ex)
    {
        sb.AppendLine("RyzenSMU diagnostic failed: " + ex);
    }
}

Pass(HardwareDriverKind.Hawk);
try { HardwareDriver.Close(); } catch (Exception ex) { sb.AppendLine("Close failed: " + ex.Message); }
Pass(HardwareDriverKind.PawnIo);

// Third pass: exactly what the overlay does — open with the default backend, notice there is
// no CPU temperature sensor, then switch the already-open session to PawnIO.
sb.AppendLine();
sb.AppendLine("########## pass 3: open Hawk, then SwitchHardwareDriver(PawnIo) ##########");
try
{
    HardwareDriver.Close();
    HardwareDriver.Kind = HardwareDriverKind.Hawk;
    var c = new Computer { IsCpuEnabled = true, IsGpuEnabled = false };
    c.Open();
    void Dump(string tag)
    {
        sb.AppendLine($"--- {tag} (Kind={HardwareDriver.Kind}) ---");
        foreach (var hw in c.Hardware)
        {
            hw.Update();
            foreach (var s in hw.Sensors)
                if (s.SensorType is SensorType.Temperature or SensorType.Clock)
                    sb.AppendLine($"  [{s.SensorType}] {s.Name} = {s.Value?.ToString("F2") ?? "null"}");
        }
    }
    Dump("after Open");
    try
    {
        c.SwitchHardwareDriver(HardwareDriverKind.PawnIo);
        Dump("after SwitchHardwareDriver(PawnIo)");
    }
    catch (Exception ex)
    {
        sb.AppendLine("SwitchHardwareDriver threw: " + ex.GetType().Name + ": " + ex.Message);
        Dump("after failed switch");
    }
    // And back again, to see whether the reverse switch is safe.
    try { c.SwitchHardwareDriver(HardwareDriverKind.Hawk); Dump("after switch back to Hawk"); }
    catch (Exception ex) { sb.AppendLine("Switch back threw: " + ex.GetType().Name + ": " + ex.Message); }
    c.Close();
}
catch (Exception ex)
{
    sb.AppendLine("pass 3 ERROR: " + ex);
}

File.WriteAllText(outPath, sb.ToString());
Console.WriteLine("Wrote " + outPath);
