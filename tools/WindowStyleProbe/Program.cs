using System.Runtime.InteropServices;
using System.Text;

// Diagnostic: what extended window style does the running overlay actually have?
// WS_EX_TRANSPARENT (0x20) = clicks pass through to whatever is underneath.
// WS_EX_LAYERED  (0x80000) = required for per-pixel alpha, and for TRANSPARENT to apply.

const int GWL_EXSTYLE = -20;
var pids = new HashSet<uint>();
foreach (var p in System.Diagnostics.Process.GetProcessesByName("OpenOverlay")) pids.Add((uint)p.Id);
if (pids.Count == 0) { Console.WriteLine("OpenOverlay is not running."); return; }

int found = 0;
Native.EnumWindows((h, _) =>
{
    Native.GetWindowThreadProcessId(h, out uint pid);
    if (!pids.Contains(pid)) return true;

    var sb = new StringBuilder(Native.GetWindowTextLengthW(h) + 1);
    Native.GetWindowTextW(h, sb, sb.Capacity);
    int ex = Native.GetWindowLongW(h, GWL_EXSTYLE);
    bool visible = Native.IsWindowVisible(h);
    bool layered = (ex & 0x80000) != 0, transparent = (ex & 0x20) != 0;
    bool tool = (ex & 0x80) != 0, topmost = (ex & 0x8) != 0;

    Console.WriteLine($"hwnd={h} title=\"{sb}\" visible={visible} exstyle=0x{ex:X8} " +
        $"LAYERED={layered} TRANSPARENT={transparent} TOOLWINDOW={tool} TOPMOST={topmost} " +
        $"=> clicks {(transparent && layered ? "PASS THROUGH" : "are BLOCKED by the overlay")}");
    found++;
    return true;
}, IntPtr.Zero);

Console.WriteLine(found == 0 ? "No overlay windows found." : $"{found} window(s).");

static class Native
{
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lp);
    [DllImport("user32.dll")] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern int GetWindowTextLengthW(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern int GetWindowLongW(IntPtr h, int idx);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);

    public delegate bool EnumWindowsProc(IntPtr h, IntPtr lp);
}
