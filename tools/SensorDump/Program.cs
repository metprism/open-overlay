using System.Text;
using LibreHardwareMonitor.Hardware;

// Dumps every sensor LibreHardwareMonitor can see (CPU-focused) to a text file.
// Must run ELEVATED for MSR/SMU sensors to return values on Ryzen.
var outPath = Path.Combine(Path.GetTempPath(), "OpenOverlay_sensor_dump.txt");
var sb = new StringBuilder();
sb.AppendLine("Sensor dump " + DateTime.Now);
sb.AppendLine("Elevated: " + (new System.Security.Principal.WindowsPrincipal(
    System.Security.Principal.WindowsIdentity.GetCurrent())
    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)));

try
{
    var computer = new Computer { IsCpuEnabled = true, IsGpuEnabled = true };
    computer.Open();

    foreach (var hw in computer.Hardware)
    {
        hw.Update();
        sb.AppendLine();
        sb.AppendLine($"== {hw.HardwareType} : {hw.Name}");
        foreach (var s in hw.Sensors)
            sb.AppendLine($"  [{s.SensorType}] {s.Name} = {s.Value?.ToString("F2") ?? "null"}");
    }
    computer.Close();
}
catch (Exception ex)
{
    sb.AppendLine("ERROR: " + ex);
}

// Ryzen SMU PM-table diagnostic (class is internal to the lib — use reflection).
// Tells us whether the PMT read works and which PM table version was found.
try
{
    var asm = typeof(Computer).Assembly;
    var t = asm.GetType("LibreHardwareMonitor.Hardware.RyzenSMU");
    sb.AppendLine();
    sb.AppendLine("== RyzenSMU diagnostic ==");
    if (t == null)
    {
        sb.AppendLine("RyzenSMU type not found in assembly.");
    }
    else
    {
        var smu = System.Activator.CreateInstance(t, nonPublic: true);
        var report = t.GetMethod("GetReport")?.Invoke(smu, null) as string;
        sb.AppendLine(report ?? "(no report returned)");
    }
}
catch (Exception ex)
{
    sb.AppendLine("RyzenSMU diagnostic failed: " + ex);
}

File.WriteAllText(outPath, sb.ToString());
Console.WriteLine("Wrote " + outPath);
