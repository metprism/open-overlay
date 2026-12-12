using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace StrataHud.Services;

/// <summary>
/// Reads the GPU "Hot Spot Temperature" out of HWiNFO's shared-memory interface.
///
/// HWiNFO (free or Pro) publishes every live sensor into a named mapping when
/// Settings -> Integration -> "Shared Memory Support" is enabled. On the free build that
/// option switches itself off 12 hours after it is enabled, so this is a fallback, not a
/// primary source. The NVIDIA RTX 50 (Blackwell) junction/hot-spot reading is not exposed
/// through the public NVAPI, which is why HWiNFO is useful here at all.
///
/// Layout (reverse-engineered and cross-checked by several independent readers; element
/// sizes are READ FROM THE HEADER, never assumed, because they grew in HWiNFO 8.50):
///   header 44 bytes: sig "HWiS", version, revision, poll_time(int64),
///     0x14 sensorOffset, 0x18 sensorElementSize, 0x1C sensorCount,
///     0x20 readingOffset, 0x24 readingElementSize, 0x28 readingCount
///   sensor:  u32 id, u32 instance, char[128] nameOrig, char[128] nameUser
///   reading: u32 type, u32 sensorIndex, u32 readingId, char[128] labelOrig,
///            char[128] labelUser, char[16] unit, f64 value, ...
///   reading types: 0 NONE, 1 TEMP, 2 VOLT, 3 FAN, 4 CURRENT, 5 POWER, 6 CLOCK, 7 USAGE, 8 OTHER
/// </summary>
public sealed class HwiNfoSensorSource : IDisposable
{
    private const string MapName = "Global\\HWiNFO_SENS_SM2";
    private const string MutexName = "Global\\HWiNFO_SM2_MUTEX";

    private const int OffSignature = 0x00;
    private const int OffPollTime = 0x0C;
    private const int OffSensorOffset = 0x14;
    private const int OffSensorSize = 0x18;
    private const int OffSensorCount = 0x1C;
    private const int OffReadingOffset = 0x20;
    private const int OffReadingSize = 0x24;
    private const int OffReadingCount = 0x28;

    private const int SensorNameOrig = 0x08;
    private const int SensorNameUser = 0x88;

    private const int ReadingType = 0x00;
    private const int ReadingSensorIndex = 0x04;
    private const int ReadingLabelOrig = 0x0C;
    private const int ReadingLabelUser = 0x8C;
    private const int ReadingValue = 0x11C;

    private const byte TypeTemp = 1;
    private const byte TypeClock = 6;

    /// <summary>Ignore a buffer whose poll_time is older than this (HWiNFO frozen/exited).</summary>
    private const int MaxStaleSeconds = 30;

    private readonly object _gate = new();
    private MemoryMappedFile? _map;

    private DateTime _lastStartAttempt = DateTime.MinValue;
    private const int StartCooldownSeconds = 120;

    /// <summary>True when HWiNFO is currently publishing usable data.</summary>
    public bool IsAvailable
    {
        get { lock (_gate) return _map != null; }
    }

    /// <summary>Oldest HWiNFO build verified to publish everything the overlay reads from it:
    /// the GPU hot spot and the NVIDIA "GPU Crossbar Clock" reading. HWiNFO 8.16 (build 5600)
    /// is that baseline; older builds predate the crossbar reading.</summary>
    public static readonly Version MinRequiredVersion = new(8, 16, 5600);

    /// <summary>Version of the HWiNFO64 install found on this machine, or null if not installed.</summary>
    public static Version? InstalledVersion()
    {
        var exe = InstalledExecutable();
        if (exe == null) return null;
        try
        {
            string? v = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).FileVersion;
            if (string.IsNullOrWhiteSpace(v)) return null;
            // HWiNFO reports "8.16-5600"; Version wants "8.16.5600".
            return Version.TryParse(v.Replace('-', '.'), out var parsed) ? parsed : null;
        }
        catch { return null; }
    }

    /// <summary>Path to HWiNFO64.EXE if it is installed, else null. HWiNFO is freeware and is
    /// never shipped with the overlay, so this only locates an existing install.</summary>
    public static string? InstalledExecutable()
    {
        foreach (var folder in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "HWiNFO64"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "HWiNFO64"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "HWiNFO"),
        })
        {
            var exe = Path.Combine(folder, "HWiNFO64.EXE");
            if (File.Exists(exe)) return exe;
        }
        var onPath = System.Diagnostics.Process.GetProcessesByName("HWiNFO64")
            .Select(p => { try { return p.MainModule?.FileName; } catch { return null; } })
            .FirstOrDefault(f => f != null && File.Exists(f!));
        return onPath;
    }

    /// <summary>One-line status about the HWiNFO install, for the settings UI and logs.</summary>
    public static string VersionStatus()
    {
        var found = InstalledVersion();
        if (found == null)
            return "HWiNFO not found — install HWiNFO 64 (free) and enable Settings -> Integration -> Shared Memory Support";
        if (found < MinRequiredVersion)
            return $"HWiNFO {found} found, but {MinRequiredVersion} or newer is required for the hot spot and CROSSBAR CLOCK readings";
        return $"HWiNFO {found} found";
    }

    /// <summary>
    /// Returns the GPU hot-spot temperature in degC, or null when HWiNFO isn't publishing,
    /// the buffer is stale, or no hot-spot reading exists (older HWiNFO build, non-Blackwell path).
    /// </summary>
    public double? ReadGpuHotSpot()
    {
        var readings = ReadGpuReadings();
        if (readings == null) return null;

        double? best = null;
        foreach (var r in readings)
        {
            if (r.Type != TypeTemp || !IsHotSpotLabel(r.Label)) continue;
            if (r.Value <= 0 || double.IsNaN(r.Value) || r.Value > 200) continue;
            best = Math.Max(best ?? 0, r.Value); // multiple dies: report the hottest
        }
        return best;
    }

    /// <summary>
    /// HWiNFO's name for a GPU interconnect clock, if it publishes one. HWiNFO labels AMD's
    /// fabric/UCLK clocks explicitly, but for NVIDIA it is only verified to publish GPU Clock,
    /// GPU Memory Clock and GPU Video Clock, so this usually returns null and the caller falls
    /// back to NVML. Kept as the first source so a HWiNFO build that does label a crossbar
    /// clock is used automatically.
    /// </summary>
    public double? ReadGpuCrossbarClock()
    {
        var readings = ReadGpuReadings();
        if (readings == null) return null;

        double? best = null;
        foreach (var r in readings)
        {
            if (r.Type != TypeClock || !IsCrossbarLabel(r.Label)) continue;
            if (r.Value <= 0 || double.IsNaN(r.Value)) continue;
            best = Math.Max(best ?? 0, r.Value);
        }
        return best;
    }

    /// <summary>
    /// HWiNFO is the only source that names the GPU crossbar clock, so when it is installed but
    /// not publishing (it was closed, or its free-build shared-memory support timed out) start it
    /// in sensors-only mode. Returns true when data is already live. It never relaunches a running
    /// HWiNFO that has shared memory switched off — that would be a loop — and it waits out a
    /// cooldown between attempts so a failing install is not hammered every poll.
    /// </summary>
    public bool EnsurePublishing()
    {
        lock (_gate)
        {
            _map ??= OpenMap();
            if (_map != null) return true;
        }

        string exe = InstalledExecutable()!;
        if (System.Diagnostics.Process.GetProcessesByName("HWiNFO64").Length > 0) return false;

        if ((DateTime.UtcNow - _lastStartAttempt).TotalSeconds < StartCooldownSeconds) return false;
        _lastStartAttempt = DateTime.UtcNow;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "-s")
            {
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = true
            });
        }
        catch { return false; }
        return false;
    }

    /// <summary>Every GPU-group reading HWiNFO is publishing (type, group, label, value). For diagnostics.</summary>
    public List<GpuReading>? ReadAllGpuReadings() => ReadGpuReadings();

    /// <summary>Every reading in the buffer, including non-GPU groups. For diagnostics only.</summary>
    public List<GpuReading>? ReadAllReadings() => ReadGpuReadings(gpuOnly: false);

    public readonly record struct GpuReading(int Type, string Group, string Label, double Value);

    private static bool IsCrossbarLabel(string label) =>
        label.Contains("Crossbar", StringComparison.OrdinalIgnoreCase) ||
        label.Contains("Xbar", StringComparison.OrdinalIgnoreCase) ||
        label.Contains("Fabric Clock", StringComparison.OrdinalIgnoreCase) ||
        label.Contains("Infinity Fabric", StringComparison.OrdinalIgnoreCase) ||
        label.Contains("Interconnect Clock", StringComparison.OrdinalIgnoreCase) ||
        label.Contains("SoC Clock", StringComparison.OrdinalIgnoreCase) ||
        label.Contains("L2 Clock", StringComparison.OrdinalIgnoreCase);

    private List<GpuReading>? ReadGpuReadings(bool gpuOnly = true)
    {
        lock (_gate)
        {
            try
            {
                _map ??= OpenMap();
                if (_map == null) return null;

                using var view = _map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                if (view.Capacity < 44) return null;
                if (!SignatureOk(view)) return null;

                long pollTime = view.ReadInt64(OffPollTime);
                if (pollTime > 0 &&
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds() - pollTime > MaxStaleSeconds)
                    return null;

                uint sensorOffset = view.ReadUInt32(OffSensorOffset);
                uint sensorSize = view.ReadUInt32(OffSensorSize);
                uint sensorCount = view.ReadUInt32(OffSensorCount);
                uint readingOffset = view.ReadUInt32(OffReadingOffset);
                uint readingSize = view.ReadUInt32(OffReadingSize);
                uint readingCount = view.ReadUInt32(OffReadingCount);

                // Sanity: element sizes must be large enough for the documented fields,
                // and the sections must fit inside the mapping.
                if (sensorSize < 0x108 || readingSize < 0x124) return null;
                long sensorEnd = (long)sensorOffset + (long)sensorCount * (long)sensorSize;
                long readingEnd = (long)readingOffset + (long)readingCount * (long)readingSize;
                if (sensorEnd > view.Capacity || readingEnd > view.Capacity) return null;

                // Which sensor slots are GPU groups, by name. HWiNFO names them either as a
                // role ("GPU #1") or as the board ("NVIDIA GeForce RTX 4080"), and an extra
                // clock domain can appear under a third-party group name, so match broadly.
                var gpuSensors = new Dictionary<int, string>();
                for (int i = 0; i < sensorCount; i++)
                {
                    long p = (long)sensorOffset + (long)i * (long)sensorSize;
                    string name = FixedString(view, p + SensorNameUser, 128);
                    if (name.Length == 0) name = FixedString(view, p + SensorNameOrig, 128);
                    if (!gpuOnly || IsGpuGroup(name))
                        gpuSensors[i] = name;
                }
                if (gpuSensors.Count == 0) return null;

                var results = new List<GpuReading>();
                for (int i = 0; i < readingCount; i++)
                {
                    long p = (long)readingOffset + (long)i * (long)readingSize;
                    int sensorIndex = (int)view.ReadUInt32(p + ReadingSensorIndex);
                    if (!gpuSensors.TryGetValue(sensorIndex, out var group)) continue;

                    string label = FixedString(view, p + ReadingLabelUser, 128);
                    if (label.Length == 0) label = FixedString(view, p + ReadingLabelOrig, 128);

                    results.Add(new GpuReading(
                        (int)view.ReadUInt32(p + ReadingType), group, label,
                        view.ReadDouble(p + ReadingValue)));
                }

                return results;
            }
            catch
            {
                // Mapping vanished (HWiNFO closed, or the free 12-hour limit tripped):
                // drop it and let the next poll reopen it.
                CloseMap();
                return null;
            }
        }
    }

    private static bool IsGpuGroup(string name) =>
        name.StartsWith("GPU", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Graphics", StringComparison.OrdinalIgnoreCase);

    private static bool IsHotSpotLabel(string label) =>
        label.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase) ||
        label.Contains("Hotspot", StringComparison.OrdinalIgnoreCase) ||
        label.Contains("Hot Spot Temperature", StringComparison.OrdinalIgnoreCase) ||
        label.Contains("Junction", StringComparison.OrdinalIgnoreCase);

    private MemoryMappedFile? OpenMap()
    {
        // Mutex is advisory; an elevated HWiNFO often denies it to us, which is fine.
        try
        {
            if (Mutex.TryOpenExisting(MutexName, out var mutex))
            {
                try { mutex.WaitOne(250); } catch { }
                finally { try { mutex.ReleaseMutex(); } catch { } mutex.Dispose(); }
            }
        }
        catch { }

        try { return MemoryMappedFile.OpenExisting(MapName); }
        catch { return null; }
    }

    private void CloseMap()
    {
        try { _map?.Dispose(); } catch { }
        _map = null;
    }

    private static bool SignatureOk(MemoryMappedViewAccessor view) =>
        view.ReadByte(OffSignature) == (byte)'H' &&
        view.ReadByte(OffSignature + 1) == (byte)'W' &&
        view.ReadByte(OffSignature + 2) == (byte)'i' &&
        view.ReadByte(OffSignature + 3) == (byte)'S';

    /// <summary>Read a fixed-length, null-terminated single-byte string field.</summary>
    private static string FixedString(MemoryMappedViewAccessor view, long position, int length)
    {
        var sb = new StringBuilder(length);
        for (int i = 0; i < length; i++)
        {
            byte b = view.ReadByte(position + i);
            if (b == 0) break;
            sb.Append((char)b); // names we match on are ASCII
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        lock (_gate) CloseMap();
    }
}
