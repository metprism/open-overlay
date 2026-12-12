using StrataHud.Services;

// Runs the overlay's own PresentMon code path for a few seconds and prints what the HUD would get:
// capture status, parser diagnostics, chosen target process and the row values.
// Usage: PmLiveCheck [presentmonPath] [processFilter] [seconds]

string path = args.Length > 0 ? args[0] : "";
string filter = args.Length > 1 ? args[1] : "";
int seconds = args.Length > 2 && int.TryParse(args[2], out var s) ? s : 8;

using var svc = new PresentMonService();
bool ok = svc.Start(path, filter);
Console.WriteLine($"start={ok}");
for (int i = 0; i < seconds; i++)
{
    Thread.Sleep(1000);
    var st = svc.GetStats();
    Console.WriteLine($"[{i + 1}s] running={svc.IsRunning} target='{svc.TargetApp}' fps={(st.Fps is { } f ? f.ToString("F1") : "NA")} ft={(st.FrameTimeMs is { } t ? t.ToString("F2") : "NA")} lat={(st.LatencyMs is { } l ? l.ToString("F2") : "NA")} types={(st.FrameTypes.Length == 0 ? "none" : st.FrameTypes)} times={svc.GetFrameTimes(480).Length}");
}
Console.WriteLine("status : " + svc.Status);
Console.WriteLine("diagnostics: " + svc.Diagnostics);
return 0;
