using System.IO;
using System.Reflection;
using StrataHud.Services;

// Feeds a saved PresentMon CSV (from --track_frame_type) through the overlay's real parser and
// prints what the HUD would show: fps, 1% low, frametime, latency, frame-gen fps + latency.
// Usage: PmLatencyCheck [csvPath]

string csv = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "pmhdr2.txt");
if (!File.Exists(csv))
{
    Console.WriteLine("csv not found: " + csv);
    return 1;
}

var svc = new PresentMonService();
var processLine = typeof(PresentMonService).GetMethod("ProcessLine", BindingFlags.Instance | BindingFlags.NonPublic);
if (processLine == null) { Console.WriteLine("ProcessLine not found"); return 1; }

int lines = 0;
foreach (var line in File.ReadLines(csv))
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    processLine.Invoke(svc, new object[] { line });
    lines++;
}

var s = svc.GetStats();
Console.WriteLine($"lines fed : {lines}");
Console.WriteLine($"diagnostics: {svc.Diagnostics}");
Console.WriteLine($"target app : {svc.TargetApp}");
Console.WriteLine($"fps        : {(s.Fps is { } f ? f.ToString("F1") : "NA")}");
Console.WriteLine($"1% low     : {(s.Low1 is { } l ? l.ToString("F1") : "NA")}");
Console.WriteLine($"frametime  : {(s.FrameTimeMs is { } t ? t.ToString("F2") + " ms" : "NA")}");
Console.WriteLine($"latency    : {(s.LatencyMs is { } lm ? lm.ToString("F2") + " ms" : "NA")}  source={s.LatencySource}");
Console.WriteLine($"framegen fps: {(s.FrameGenFps is { } gf ? gf.ToString("F1") : "NA")}");
Console.WriteLine($"framegen lat: {(s.FrameGenLatencyMs is { } gl ? gl.ToString("F2") + " ms" : "NA")}");
Console.WriteLine($"frame types : {(s.FrameTypes.Length == 0 ? "none" : s.FrameTypes)}");
Console.WriteLine($"has data   : {s.HasFrameData}");
return 0;
