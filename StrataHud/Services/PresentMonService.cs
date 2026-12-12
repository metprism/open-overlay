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
    /// <summary>One presented frame: its interval, its latency (NaN when PresentMon had none)
    /// and whether the driver/SDK generated it rather than the game rendering it.</summary>
    public readonly struct Frame
    {
        public readonly double Ms;
        public readonly double LatencyMs;
        public readonly bool Generated;

        public Frame(double ms, double latencyMs, bool generated)
        {
            Ms = ms;
            LatencyMs = latencyMs;
            Generated = generated;
        }
    }

    /// <summary>Aggregated frame stats for the tracked process, newest window only.
    /// FPS / 1% LOW / FRAME TIME describe the frames the GAME rendered (before frame generation);
    /// FRAME GEN FPS / FRAME GEN LATENCY describe what actually ends up on screen.</summary>
    public sealed class FrameStats
    {
        /// <summary>Rate of game-rendered frames. With frame generation on this is the rate
        /// BEFORE it multiplies them; without it, it is simply the frame rate.</summary>
        public double? Fps;
        public double? Low1;
        public double? FrameTimeMs;
        /// <summary>Median input→display latency (falls back to present→display). Null when no frame had one.</summary>
        public double? LatencyMs;
        /// <summary>Rate of everything presented, i.e. the frame rate the display actually shows
        /// after frame generation. Null (shown as NA) until generated frames are detected.</summary>
        public double? FrameGenFps;
        /// <summary>Total system latency while frame generation is running (same measurement as
        /// LatencyMs). Null (NA) when frame generation is off.</summary>
        public double? FrameGenLatencyMs;
        /// <summary>True while PresentMon is delivering frames, so the HUD can tell "no data yet" from "not measured".</summary>
        public bool HasFrameData;
        /// <summary>Which PresentMon column the latency numbers came from, for diagnostics.</summary>
        public string LatencySource = "";
        /// <summary>Frame type labels seen (e.g. "Application", "Synthetic") — empty when the game reports none.</summary>
        public string FrameTypes = "";
    }

    private sealed class ProcFrames
    {
        public string Name = "";
        public readonly List<Frame> Frames = new(); // newest last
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
                var top = _procs.OrderByDescending(kv => kv.Value.Frames.Count).Take(6)
                    .Select(kv => $"{kv.Value.Name}(pid {kv.Key}): {kv.Value.Frames.Count} samples, {(Environment.TickCount64 - kv.Value.LastSeen)}ms ago");
                return $"running={_running} frames={_framesSeen} procs={_procs.Count} header={_headerParsed} ftCol={_frametimeColumn} appCol={_appColumn} pidCol={_pidColumn} latCols=[{string.Join(",", _inputLatencyColumns)}|{string.Join(",", _presentLatencyColumns)}] ({LatencySourceLabel()}) frameTypeCol={_frameTypeColumn} types=[{string.Join(",", _frameTypes)}] queued={_pendingLines.Count} dropped={_droppedLines} err={_pendingErr ?? ""}\n" +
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
    /// Average FPS over the trailing window for the tracked process, 1% low, average frametime,
    /// display latency, and the frame-generation split (DLSS/FSR generated frames vs rendered ones).
    /// Target selection: the configured process filter if set, else the foreground window's process,
    /// else the most actively presenting process. Nulls when no data.
    /// </summary>
    public FrameStats GetStats()
    {
        lock (_lock)
        {
            var stats = new FrameStats { LatencySource = LatencySourceLabel(), FrameTypes = FrameTypeLabels() };
            var target = SelectTarget();
            if (target == null) return stats;
            stats.HasFrameData = target.Frames.Count >= 2;
            if (target.Frames.Count < 2)
            {
                TargetApp = "";
                return stats;
            }

            TargetApp = target.Name;
            var frames = target.Frames;

            int generated = 0;
            double outputSum = 0;
            foreach (var f in frames)
            {
                outputSum += f.Ms;
                if (f.Generated) generated++;
            }

            // Everything presented (rendered + generated) is what the display actually shows.
            var outputAvg = outputSum / frames.Count;
            var outputSorted = Sorted(frames, f => f.Ms);

            // The game's own frames. MsBetweenPresents is the gap to the PREVIOUS present, which
            // with frame generation is usually a generated frame, so the rate the game rendered at
            // has to be rebuilt by summing the presents between two game frames.
            var rendered = RenderedIntervals(frames);
            List<double> source = rendered.Count >= 2 ? rendered : outputSorted;
            double avg = Average(source);
            double fps = 1000.0 / avg;

            var sortedSource = new List<double>(source);
            sortedSource.Sort();

            stats.Fps = fps;
            stats.Low1 = Percentile(sortedSource, 0.99) is { } p99 && p99 > 0 ? 1000.0 / p99 : null;
            stats.FrameTimeMs = avg;

            stats.LatencyMs = MedianLatency(frames, generatedOnly: false);

            if (_frameTypeColumn >= 0 && generated > 0)
            {
                // Frame generation is running: report the frame rate it puts on screen and the
                // total system latency of that output (the same input→display measurement the
                // LATENCY row uses — a generated frame is not a separate, shorter pipeline).
                stats.FrameGenFps = 1000.0 / outputAvg;
                stats.FrameGenLatencyMs = stats.LatencyMs;
            }

            return stats;
        }
    }

    /// <summary>Elapsed time between two game-rendered frames, rebuilt from the present intervals
    /// in between them. Empty when no frame type information is available.</summary>
    private static List<double> RenderedIntervals(List<Frame> frames)
    {
        var list = new List<double>(frames.Count);
        double elapsed = 0;
        bool havePrevious = false;
        foreach (var f in frames)
        {
            double ms = double.IsFinite(f.Ms) && f.Ms > 0 ? f.Ms : 0;
            elapsed += ms;
            if (f.Generated) continue;
            if (havePrevious && elapsed > 0) list.Add(elapsed);
            elapsed = 0;
            havePrevious = true;
        }
        return list;
    }

    private static List<double> Sorted(List<Frame> frames, Func<Frame, double> selector)
    {
        var vals = new List<double>(frames.Count);
        foreach (var f in frames)
        {
            double v = selector(f);
            if (double.IsFinite(v) && v > 0) vals.Add(v);
        }
        vals.Sort();
        return vals;
    }

    private static double Average(List<double> vals) =>
        vals.Count == 0 ? 0 : vals.Average();

    /// <summary>The frame-time value that N% of frames are faster than (the 1% low's slowest tail).</summary>
    private static double? Percentile(List<double> sorted, double fraction)
    {
        if (sorted.Count == 0) return null;
        int idx = (int)Math.Floor(sorted.Count * fraction);
        if (idx >= sorted.Count) idx = sorted.Count - 1;
        return sorted[idx];
    }

    /// <summary>Median latency (ms) over the frames that have one; null if none do. Median rather than
    /// mean because a single dropped or uncaptured frame skews a 250-sample window badly.</summary>
    private static double? MedianLatency(List<Frame> frames, bool generatedOnly)
    {
        var vals = new List<double>(frames.Count);
        foreach (var f in frames)
            if (!double.IsNaN(f.LatencyMs) && (!generatedOnly || f.Generated)) vals.Add(f.LatencyMs);
        if (vals.Count == 0) return null;
        vals.Sort();
        return vals[vals.Count / 2];
    }

    /// <summary>Frame type labels seen across the capture, e.g. "Application+Synthetic".</summary>
    private string FrameTypeLabels() =>
        _frameTypes.Count == 0 ? "" : string.Join("+", _frameTypes.OrderBy(x => x));

    /// <summary>Which latency source actually produced the numbers (input→display preferred,
    /// present→display as the fallback), for the Settings diagnostics line.</summary>
    private string LatencySourceLabel()
    {
        var parts = new List<string>();
        if (_latencySamples > 0) parts.Add($"input x{_latencySamples}");
        if (_latencyFallbackSamples > 0) parts.Add($"present x{_latencyFallbackSamples}");
        if (parts.Count > 0) return string.Join(", ", parts);
        return _inputLatencyColumns.Count > 0 || _presentLatencyColumns.Count > 0
            ? "no latency samples yet"
            : "no latency columns in this PresentMon output";
    }

    /// <summary>Recent game-rendered frametimes (ms, oldest first) of the current target process,
    /// for graphing — the same frames the FPS / FRAME TIME rows describe.</summary>
    public double[] GetFrameTimes(int maxCount)
    {
        lock (_lock)
        {
            var target = SelectTarget();
            if (target == null || target.Frames.Count < 2) return Array.Empty<double>();
            var frames = target.Frames;

            var rendered = RenderedIntervals(frames);
            List<double> series = rendered.Count >= 2 ? rendered : frames.Select(f => f.Ms).ToList();

            int start = Math.Max(0, series.Count - Math.Max(2, maxCount));
            var arr = new double[series.Count - start];
            for (int i = start; i < series.Count; i++) arr[i - start] = series[i];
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
                    if (best == null || p.Frames.Count > best.Frames.Count) best = p;
                }
            if (best != null) return best;
            // Filtered process not seen yet — fall through to busiest so the HUD isn't blank.
        }

        // Prefer the foreground window's process (what the user is looking at / gaming in).
        var fgPid = GetForegroundPid();
        if (fgPid > 0 && _procs.TryGetValue(fgPid, out var fg) && fg.Frames.Count >= 2)
            return fg;

        // Otherwise the most recently active process with enough samples.
        long now = Environment.TickCount64;
        foreach (var p in _procs.Values)
        {
            if (p.Frames.Count < 2 || now - p.LastSeen > 5000) continue;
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
                if (p.Frames.Count > _window)
                    p.Frames.RemoveRange(0, p.Frames.Count - _window);
        }
    }

    /// <summary>
    /// Resolve the user-supplied path to an actual presentmon executable.
    /// Accepts the exe itself, or a folder containing it (picks presentmon*.exe).
    /// An empty path means "auto": the copy shipped next to OpenOverlay.exe, or the best PresentMon
    /// found on the system, so FPS works without the user browsing for anything.
    /// </summary>
    private static string? ResolveExe(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return AutoDetect();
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

    /// <summary>
    /// The path a start would actually use: the configured one if it is usable, otherwise the
    /// automatic choice (bundled copy first, then a PresentMon found on the system). Exposed so the
    /// settings window can show what auto-detection picked without launching anything.
    /// </summary>
    public static string? ResolveConfigured(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? AutoDetect() : ResolveExe(configured!);

    /// <summary>Start (or restart) capture using the given presentmon path. Returns false on failure.</summary>
    public bool Start(string exePath, string processFilter = "")
    {
        Stop();

        var exe = ResolveExe(exePath);
        if (exe == null)
        {
            Status = string.IsNullOrWhiteSpace(exePath)
                ? "No PresentMon found automatically (no bundled copy and nothing detected on this PC) — browse to presentmon.exe in Settings → FPS"
                : $"No PresentMon executable found at \"{exePath}\" — browse to presentmon.exe (or its folder) in Settings → FPS";
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = BuildArguments(processFilter, _trackFrameTypes),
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
            _lastExe = exe;
            _lastFilter = filter;
            _startedAt = Environment.TickCount64;
            _process.OutputDataReceived += OnOutput;
            _process.ErrorDataReceived += OnError;
            _process.Exited += (_, _) =>
            {
                _running = false;
                if (RetryWithoutFrameTypeTracking()) return;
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

    /// <summary>
    /// A PresentMon build older than 2.x rejects --track_frame_type and exits immediately. Fall back
    /// to the flags that work there (FPS/frametime stay available; the frame-gen rows stay NA).
    /// Returns true when the retry was started.
    /// </summary>
    private bool RetryWithoutFrameTypeTracking()
    {
        if (!_trackFrameTypes || _headerParsed || _lastExe == null) return false;
        if (Environment.TickCount64 - _startedAt > 8000) return false;

        string err;
        lock (_lock) err = _pendingErr ?? "";
        if (!err.Contains("track_frame_type", StringComparison.OrdinalIgnoreCase) &&
            !err.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)) return false;

        _trackFrameTypes = false;
        Start(_lastExe, _lastFilter);
        return true;
    }

    private string? _lastExe;
    private string _lastFilter = "";
    private long _startedAt;
    private bool _trackFrameTypes = true;

    /// <summary>Flags per PresentMon console README: CSV to stdout (no file), no console stats,
    /// and take over any existing "PresentMon" session instead of failing. NB: --no_csv must NOT be
    /// combined with --output_stdout (PresentMon warns and ignores one).</summary>
    private static string BuildArguments(string processFilter, bool trackFrameTypes)
    {
        // --track_frame_type adds the FrameType column (Application vs driver/SDK generated), which
        // is what the frame-generation rows read. Older PresentMon builds reject it; Start() retries
        // without it in that case.
        //
        // --session_name keeps our ETW trace session separate. PresentMon's default session is named
        // "PresentMon", and a session left behind by a killed capture (or another tool) makes a new
        // default-named capture stop it and then emit nothing at all — the HUD shows no FPS. Our own
        // name means only our own previous session is ever in the way, which --stop_existing_session
        // clears on restart.
        var args = "--output_stdout --no_console_stats --stop_existing_session --session_name " + SessionName;
        if (trackFrameTypes) args += " --track_frame_type";
        if (!string.IsNullOrWhiteSpace(processFilter))
            args += $" --process_name \"{processFilter.Trim()}\"";
        return args;
    }

    /// <summary>Our ETW trace session name, distinct from PresentMon's default "PresentMon".</summary>
    public const string SessionName = "OpenOverlay";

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
            // PresentMon can start fine and then stay silent when its ETW session is blocked by a
            // leftover trace session. Say so instead of reporting a capture that shows no numbers.
            if (_running && _framesSeen == 0 && !_headerParsed && Environment.TickCount64 - _startedAt > 8000)
                Status = "PresentMon is running but has not sent any frames — another trace session may be blocking it (stop the other capture, or restart this overlay)";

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
                // Latency columns: input→display first, present→display as the fallback.
                _inputLatencyColumns.Clear();
                _presentLatencyColumns.Clear();
                foreach (var name in new[] { "MsClickToPhotonLatency", "MsAllInputToPhotonLatency" })
                {
                    int col = IndexOfCol(cols, name);
                    if (col >= 0) _inputLatencyColumns.Add(col);
                }
                foreach (var name in new[] { "MsUntilDisplayed", "DisplayLatency" })
                {
                    int col = IndexOfCol(cols, name);
                    if (col >= 0) _presentLatencyColumns.Add(col);
                }
                _latencyColumn = _inputLatencyColumns.Count > 0 ? _inputLatencyColumns[0]
                    : (_presentLatencyColumns.Count > 0 ? _presentLatencyColumns[0] : -1);
                _frameTypeColumn = IndexOfCol(cols, "FrameType");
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
                entry.Frames.Add(new Frame(ft, ParseLatency(fields), IsGeneratedFrame(fields)));
                if (_frameTypeColumn >= 0 && _frameTypeColumn < fields.Length)
                {
                    var label = fields[_frameTypeColumn].Trim();
                    if (label.Length > 0 && label != "NA") _frameTypes.Add(label);
                }
                entry.LastSeen = Environment.TickCount64;
                if (entry.Frames.Count > _window)
                    entry.Frames.RemoveRange(0, entry.Frames.Count - _window);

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

    /// <summary>Latency for this frame: the earliest input→display sample PresentMon recorded
    /// (click-to-photon, then all-input-to-photon), falling back to present→display when the game
    /// gave no input sample for that frame. NaN when PresentMon wrote NA everywhere.</summary>
    private double ParseLatency(string[] fields)
    {
        foreach (var col in _inputLatencyColumns)
            if (TryNumber(fields, col, out var v)) { _latencySamples++; return v; }
        foreach (var col in _presentLatencyColumns)
            if (TryNumber(fields, col, out var v)) { _latencyFallbackSamples++; return v; }
        return double.NaN;
    }

    private static bool TryNumber(string[] fields, int col, out double value)
    {
        value = 0;
        if (col < 0 || col >= fields.Length) return false;
        return double.TryParse(fields[col].Trim(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 && v < 1000
            && (value = v) >= 0;
    }

    /// <summary>FrameType says whether the game rendered the frame or the driver/SDK generated it
    /// (DLSS/FSR frame generation). Anything that is not the game's own frame counts as generated;
    /// PresentMon reports "NotSet" until a frame type event arrives, which is not a generated frame.</summary>
    private bool IsGeneratedFrame(string[] fields)
    {
        if (_frameTypeColumn < 0 || _frameTypeColumn >= fields.Length) return false;
        var label = fields[_frameTypeColumn].Trim();
        return label.Length > 0 &&
               !label.Equals("Application", StringComparison.OrdinalIgnoreCase) &&
               !label.Equals("NotSet", StringComparison.OrdinalIgnoreCase) &&
               label != "NA";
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
    private int _latencyColumn = -1;
    private readonly List<int> _inputLatencyColumns = new();
    private readonly List<int> _presentLatencyColumns = new();
    private int _latencySamples;
    private int _latencyFallbackSamples;
    private int _frameTypeColumn = -1;
    private readonly HashSet<string> _frameTypes = new(StringComparer.OrdinalIgnoreCase);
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
            _latencyColumn = -1;
            _inputLatencyColumns.Clear();
            _presentLatencyColumns.Clear();
            _latencySamples = 0;
            _latencyFallbackSamples = 0;
            _frameTypeColumn = -1;
            _frameTypes.Clear();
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