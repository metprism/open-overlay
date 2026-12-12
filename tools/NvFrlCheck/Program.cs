using StrataHud.Services;

// Drives StrataHud.Services.NvFrameLimiter the way the settings window does, so the driver
// write path can be checked outside the overlay. Always finishes by restoring what it found.
string mode = args.Length > 0 ? args[0] : "read";

Console.WriteLine($"Available  = {NvFrameLimiter.Available}");
Console.WriteLine($"Before     : {NvFrameLimiter.DescribeCurrent()}");
var before = NvFrameLimiter.CurrentState();
Console.WriteLine($"State      : {(before is null ? "unreadable" : $"fps={before.Value.Fps}, unlock={before.Value.UnlockAboveRefresh}")}");

if (mode == "read") return;

int fps = mode == "set" && args.Length > 1 && int.TryParse(args[1], out int parsed) ? parsed : 144;
bool unlock = mode == "unlock";

var (ok, message, restore) = NvFrameLimiter.Apply(fps, unlock, 0);
Console.WriteLine($"Apply({fps}, unlock={unlock}) -> ok={ok}");
Console.WriteLine($"Message    : {message}");
Console.WriteLine($"RestoreVal : 0x{restore:X8}");

var after = NvFrameLimiter.CurrentState();
Console.WriteLine($"After      : fps={after?.Fps}, unlock={after?.UnlockAboveRefresh}");

// Put the driver back the way it was.
var back = NvFrameLimiter.Apply(before!.Value.Fps, before.Value.UnlockAboveRefresh,
                                before.Value.UnlockAboveRefresh ? 0x60925292u : 0u);
Console.WriteLine($"Revert     -> ok={back.Ok}");
Console.WriteLine($"Final      : {NvFrameLimiter.DescribeCurrent()}");
