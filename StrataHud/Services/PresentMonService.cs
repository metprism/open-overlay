using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace StrataHud.Services;

/// <summary>
/// Captures real frame pacing by running Intel's PresentMon console application in ETW mode
/// and parsing its CSV stdout (flags per GameTechDev/PresentMon README-ConsoleApplication).
/// ETW capture of other processes normally requires elevation; if it fails the HUD simply
/// hides FPS until a working setup is configured.
/// </summary>
public class PresentMonService : IDisposable
{
    private sealed class ProcFrames
    {
        public string Name = "";
        public readonly List<double> Times = new(); // ms, newest last
        public long LastSeen = Environment.TickCount64;
    }

    private Process? _process;
    private readonly object _lock = new();
    private readonly Dictionary<int, ProcFrames> _procs = new(); // keyed by PID
    private int _window = 250;
    private string _filter = "";
    private System.Threading.Timer? _drainTimer;
    private readonly Queue<string> _pendingLines = new();
    private long _droppedLines;
    private string? _pendingErr;
    private volatile bool _running;
    private long _framesSeen;

    public string Status { get; private set; } = "FPS capture not started";
    public bool IsRunning => _running;
    /// <summary>Name of the process the reported stats currently describe.</summary>
    public string TargetApp { get; private set; } = "";
    /// <summary>Path + filter of the currently running capture, for change detection.</summary>
    public string CurrentSource { get; private set; } = "";

    /// <summary>PresentMon console build shipped in third_party/PresentMon and copied next to
    /// OpenOverlay.exe. Keep this in step with the Content item in StrataHud.csproj.</summary>
    public const string BundledVersion = "2.6.1";
    public const string BundledFileName = "PresentMon-2.6.1-x64.exe";

    /// <summary>The copy that ships with the overlay, under &lt;app folder&gt;\presentmon\.</summary>
    public static string BundledExe =>
        Path.Combine(AppContext.BaseDirectory, "presentmon", BundledFileName);

    public static bool BundledExeExists => File.Exists(BundledExe);

    /// <summary>Human-readable snapshot of internal state, for diagnostics.</summary>
    public string Diagnostics
    {
        get
        {
            lock (_lock)
            {
                var top = _procs.OrderByDescending(kv => kv.Value.Times.Count).Take(6)
                    .Select(kv => $"{kv.Value.Name}(pid {kv.Key}): {kv.Value.Times.Count} samples, {(Environment.TickCount64 - kv.Value.LastSeen)}ms ago");
                return $"running={_running} frames={_framesSeen} procs={_procs.Count} header={_headerParsed} ftCol={_frametimeColumn} appCol={_appColumn} pidCol={_pidColumn} queued={_pendingLines.Count} dropped={_droppedLines} err={_pendingErr ?? ""}\n" +
                       $"first='{Truncate(_firstRaw ?? "(none)")}'\n" +
                       string.Join("\n", top);
            }
        }
    }

    private static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// Average FPS over the trailing window for the tracked process, 1% low, average frametime.
    /// Target selection: the configured process filter if set, else the foreground window's process,
    /// else the most actively presenting process. Nulls when no data.
    /// </summary>
    public (double? Fps, double? Low1, double? FrameTimeMs) GetStats()
    {
        lock (_lock)
        {
            var target = SelectTarget();
            if (target == null || target.Times.Count < 2)
            {
                TargetApp = "";
                return (null, null, null);
            }

            TargetApp = target.Name;
            var times = target.Times;

            double sum = 0;
            foreach (var ft in times) sum += ft;
            var avg = sum / times.Count;

            var sorted = times.ToArray();
            Array.Sort(sorted);
            var p99 = sorted[(int)Math.Floor(sorted.Length * 0.99)];
            if (p99 <= 0) p99 = sorted[^1];

            return (1000.0 / avg, p99 > 0 ? 1000.0 / p99 : null, avg);
        }
    }

    /// <summary>Recent frametimes (ms, oldest first) of the current target process, for graphing.</summary>
    public double[] GetFrameTimes(int maxCount)
    {
        lock (_lock)
        {
            var target = SelectTarget();
            if (target == null || target.Times.Count < 2) return Array.Empty<double>();
            var times = target.Times;
            int start = Math.Max(0, times.Count - Math.Max(2, maxCount));
            var arr = new double[times.Count - start];
            for (int i = start; i < times.Count; i++) arr[i - start] = times[i];
            return arr;
        }
    }

    /// <summary>Pick which process's frames to report. Must be called under _lock.</summary>
    private ProcFrames? SelectTarget()
    {
        ProcFrames? best = null;

        if (!string.IsNullOrWhiteSpace(_filter))
        {
            var f = _filter.Trim();
            if (!f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) f += ".exe";
            foreach (var p in _procs.Values)
                if (p.Name.Equals(f, StringComparison.OrdinalIgnoreCase) ||
                    p.Name.EndsWith(f, StringComparison.OrdinalIgnoreCase))
                {
                    if (best == null || p.Times.Count > best.Times.Count) best = p;
                }
            if (best != null) return best;
            // Filtered process not seen yet — fall through to busiest so the HUD isn't blank.
        }

        // Prefer the foreground window's process (what the user is looking at / gaming in).
        var fgPid = GetForegroundPid();
        if (fgPid > 0 && _procs.TryGetValue(fgPid, out var fg) && fg.Times.Count >= 2)
            return fg;

        // Otherwise the most recently active process with enough samples.
        long now = Environment.TickCount64;
        foreach (var p in _procs.Values)
        {
            if (p.Times.Count < 2 || now - p.LastSeen > 5000) continue;
            if (best == null || p.LastSeen > best.LastSeen) best = p;
        }
        return best;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    private static int GetForegroundPid()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return -1;
            GetWindowThreadProcessId(hwnd, out var pid);
            return (int)pid;
        }
        catch { return -1; }
    }

    public void SetWindow(int frames)
    {
        lock (_lock)
        {
            _window = Math.Max(10, frames);
            foreach (var p in _procs.Values)
                if (p.Times.Count > _window)
                    p.Times.RemoveRange(0, p.Times.Count - _window);
        }
    }

    /// <summary>
    /// Resolve the user-supplied path to an actual presentmon executable.
    /// Accepts the exe itself, or a folder containing it (picks presentmon*.exe).
    /// An empty path means "use the copy shipped next to OpenOverlay.exe".
    /// </summary>
    private static string? ResolveExe(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return BundledExeExists ? BundledExe : null;
        path = path.Trim().Trim('"');

        if (Directory.Exists(path))
        {
            var candidates = Directory.GetFiles(path, "*.exe")
                .Where(f => Path.GetFileName(f).Contains("presentmon", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => Path.GetFileName(f))
                .ToList();
            return candidates.FirstOrDefault()
                   ?? Directory.GetFiles(path, "*.exe").FirstOrDefault();
        }

        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// Scan common install locations for the PresentMon CONSOLE application (the one that accepts
    /// --output_stdout). Returns the best match, or null. The UI/capture app (PresentMonUI.exe or a
    /// bare PresentMon.exe under a "PresentMonApplication" folder) is skipped because it won't emit
    /// parseable CSV to stdout.
    /// </summary>
    public static string? AutoDetect()
    {
        // The bundled copy is the pinned, known-good build (it accepts --output_stdout and is the
        // one the release was tested with), so it wins over anything found on the system.
        if (BundledExeExists) return BundledExe;

        var roots = new List<string>();
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        roots.Add(Path.Combine(pf, "Intel", "PresentMon"));
        roots.Add(Path.Combine(pf86, "CapFrameX", "PresentMon"));
        roots.Add(Path.Combine(pf86, "RivaTuner Statistics Server"));
        roots.Add(Path.Combine(pf, "NVIDIA Corporation", "FrameView", "bin"));
        roots.Add(pf);
        roots.Add(pf86);

        string? best = null;
        int bestScore = -1;
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;

            foreach (var f in SafeFiles(root, "PresentMon*.exe", maxDepth: 4))
            {
                string name, dir;
                try
                {
                    name = Path.GetFileName(f);
                    dir = Path.GetFileName(Path.GetDirectoryName(f) ?? "");
                }
                catch { continue; }

                // Skip the GUI capture application and its UI helper.
                if (name.Equals("PresentMonUI.exe", StringComparison.OrdinalIgnoreCase)) continue;
                if (dir.Equals("PresentMonApplication", StringComparison.OrdinalIgnoreCase) &&
                    name.Equals("PresentMon.exe", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Contains("DataProvider", StringComparison.OrdinalIgnoreCase)) continue;

                // Score: versioned console builds (PresentMon-x.y.z-*.exe) are the intended target.
                int score = 0;
                if (System.Text.RegularExpressions.Regex.IsMatch(name, @"^PresentMon-\d+\.\d+.*\.exe$")) score += 100;
                if (dir.Equals("PresentMonConsoleApplication", StringComparison.OrdinalIgnoreCase)) score += 50;
                if (name.Equals("presentmon.exe", StringComparison.OrdinalIgnoreCase)) score += 10;
                if (score <= 0) continue; // a bare PresentMon.exe we can't vouch for

                if (score > bestScore) { bestScore = score; best = f; }
            }
        }
        return best;
    }

    /// <summary>Recursively collect files matching a search pattern, swallowing per-directory
    /// access/IO errors so one locked folder doesn't abort the whole scan. Bounded by depth.</summary>
    private static IEnumerable<string> SafeFiles(string root, string pattern, int maxDepth)
    {
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((root, 0));
        var results = new List<string>();
        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, pattern))
                    results.Add(f);
            }
            catch { /* access denied / gone */ }

            if (depth >= maxDepth) continue;
            try
            {
                foreach (var d in Directory.EnumerateDirectories(dir))
                    stack.Push((d, depth + 1));
            }
            catch { /* access denied / gone */ }
        }
        return results;
    }

    /// <summary>Start (or restart) capture using the given presentmon path. Returns false on failure.</summary>
    public bool Start(string exePath, string processFilter = "")
    {
        Stop();

        var exe = ResolveExe(exePath);
        if (exe == null)
        {
            Status = string.IsNullOrWhiteSpace(exePath)
                ? $"No bundled PresentMon at \"{BundledExe}\" and none configured — browse to presentmon.exe in Settings → FPS"
                : $"No PresentMon executable found at \"{exePath}\" — browse to presentmon.exe (or its folder) in Settings → FPS";
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = BuildArguments(processFilter),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };

            _process = Process.Start(psi);
            if (_process == null) { Status = "Failed to launch PresentMon"; return false; }

            _running = true;
            var filter = processFilter ?? "";
            _filter = filter;
            CurrentSource = exe + "|" + filter.Trim();
            _process.OutputDataReceived += OnOutput;
            _process.ErrorDataReceived += OnError;
            _process.Exited += (_, _) =>
            {
                _running = false;
                Status = DescribeExit();
            };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();

            // Give it a moment to fail fast on a bad path or missing privileges.
            Task.Delay(1500).ContinueWith(_ =>
            {
                var p = _process;
                if (p == null || p.HasExited == false)
                {
                    var warn = IsElevated ? "" : " — note: Open Overlay is NOT running as administrator, ETW capture will likely fail";
                    Status = "Capturing frames via PresentMon" + warn;
                }
                else
                {
                    _running = false;
                    Status = DescribeExit();
                }
            });

            _drainTimer = new System.Threading.Timer(_ => Drain(), null, 100, 100);
            return true;
        }
        catch (Exception ex)
        {
            Status = $"PresentMon failed to start: {ex.Message}";
            return false;
        }
    }

    private string DescribeExit()
    {
        string err;
        lock (_lock) err = (_pendingErr ?? "").Trim();
        if (err.Length > 220) err = err[..220] + "…";

        int? code = null;
        try { code = _process?.HasExited == true ? _process.ExitCode : null; } catch { }

        var msg = code is { } c ? $"PresentMon exited with code {c}" : "PresentMon exited";
        if (!IsElevated) msg += " — run Open Overlay as administrator (ETW needs elevation)";
        if (err.Length > 0) msg += $": {err}";
        return msg;
    }

    /// <summary>Flags per PresentMon console README: CSV to stdout (no file), no console stats,
    /// and take over any existing "PresentMon" session instead of failing. NB: --no_csv must NOT be
    /// combined with --output_stdout (PresentMon warns and ignores one).</summary>
    private static string BuildArguments(string processFilter)
    {
        var args = "--output_stdout --no_console_stats --stop_existing_session";
        if (!string.IsNullOrWhiteSpace(processFilter))
            args += $" --process_name \"{processFilter.Trim()}\"";
        return args;
    }

    private void OnOutput(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Data)) return;
        lock (_lock)
        {
            // Never lose lines (the CSV header especially): drop the oldest instead of
            // overwriting when the consumer falls behind.
            if (_pendingLines.Count >= 8192) { _pendingLines.Dequeue(); _droppedLines++; }
            _pendingLines.Enqueue(e.Data);
        }
    }

    private void OnError(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Data)) return;
        lock (_lock) _pendingErr ??= e.Data;
    }

    private void Drain()
    {
        List<string> batch;
        lock (_lock)
        {
            if (_pendingLines.Count == 0) return;
            batch = _pendingLines.ToList();
            _pendingLines.Clear();
        }
        foreach (var line in batch) ProcessLine(line);
    }

    private void ProcessLine(string line)
    {
        lock (_lock)
        {
            _firstRaw ??= line;

            if (!_headerParsed)
            {
                var cols = SplitCsv(line);
                // PresentMon 2.x names the frame-time column "MsBetweenPresents";
                // 1.x used "Frametime"; accept both (plus display-change as last resort).
                foreach (var name in new[] { "MsBetweenPresents", "Frametime", "MsBetweenDisplayChange" })
                {
                    for (int i = 0; i < cols.Length; i++)
                    {
                        if (cols[i].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                        {
                            _frametimeColumn = i;
                            break;
                        }
                    }
                    if (_frametimeColumn >= 0) break;
                }
                _appColumn = IndexOfCol(cols, "Application");
                _pidColumn = IndexOfCol(cols, "ProcessID");
                _headerParsed = true;
                if (_frametimeColumn < 0)
                {
                    Status = $"Unexpected PresentMon output (no frame-time column): {Truncate(line)}";
                    return;
                }
                return;
            }

            if (_frametimeColumn < 0) return;
            var fields = SplitCsv(line);
            if (_frametimeColumn >= fields.Length) return;
            if (double.TryParse(fields[_frametimeColumn].Trim(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var ft) && ft > 0 && ft < 10000)
            {
                int pid = _pidColumn >= 0 && _pidColumn < fields.Length &&
                          int.TryParse(fields[_pidColumn].Trim(), out var parsedPid) ? parsedPid : 0;
                string app = _appColumn >= 0 && _appColumn < fields.Length ? fields[_appColumn].Trim() : "?";

                if (!_procs.TryGetValue(pid, out var entry))
                {
                    entry = new ProcFrames { Name = app };
                    _procs[pid] = entry;
                }
                entry.Times.Add(ft);
                entry.LastSeen = Environment.TickCount64;
                if (entry.Times.Count > _window)
                    entry.Times.RemoveRange(0, entry.Times.Count - _window);

                // Keep the dictionary small: drop processes idle for over a minute.
                if (_procs.Count > 32)
                {
                    long cutoff = Environment.TickCount64 - 60_000;
                    var stale = _procs.Where(kv => kv.Value.LastSeen < cutoff).Select(kv => kv.Key).ToList();
                    foreach (var k in stale) _procs.Remove(k);
                }

                _framesSeen++;
                if (_framesSeen % 200 == 0 && !IsElevated)
                    Status = "Capturing (WARNING: not elevated — most games won't appear)";
            }
        }
    }

    private static int IndexOfCol(string[] cols, string name)
    {
        for (int i = 0; i < cols.Length; i++)
            if (cols[i].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private static string Truncate(string s) => s.Length <= 120 ? s : s[..120] + "…";

    private bool _headerParsed;
    private int _frametimeColumn = -1;
    private int _appColumn = -1;
    private int _pidColumn = -1;
    private string? _firstRaw;

    /// <summary>Minimal quote-aware CSV splitter (PresentMon quotes app names).</summary>
    private static string[] SplitCsv(string line)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;
        foreach (var c in line)
        {
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (c == ',' && !inQuotes) { fields.Add(sb.ToString()); sb.Clear(); continue; }
            sb.Append(c);
        }
        fields.Add(sb.ToString());
        return fields.ToArray();
    }

    public void Stop()
    {
        _drainTimer?.Dispose();
        _drainTimer = null;
        try
        {
            if (_process != null)
            {
                _process.OutputDataReceived -= OnOutput;
                _process.ErrorDataReceived -= OnError;
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
                _process.Dispose();
            }
        }
        catch { }
        _process = null;
        _running = false;
        CurrentSource = "";
        TargetApp = "";
        lock (_lock)
        {
            _procs.Clear();
            _filter = "";
            _headerParsed = false;
            _frametimeColumn = -1;
            _appColumn = -1;
            _pidColumn = -1;
            _firstRaw = null;
            _pendingLines.Clear();
            _droppedLines = 0;
            _pendingErr = null;
            _framesSeen = 0;
        }
    }

    public void Dispose() => Stop();
}