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

    /// <summary>Ignore a buffer whose poll_time is older than this (HWiNFO frozen/exited).</summary>
    private const int MaxStaleSeconds = 30;

    private readonly object _gate = new();
    private MemoryMappedFile? _map;

    /// <summary>True when HWiNFO is currently publishing usable data.</summary>
    public bool IsAvailable
    {
        get { lock (_gate) return _map != null; }
    }

    /// <summary>
    /// Returns the GPU hot-spot temperature in degC, or null when HWiNFO isn't publishing,
    /// the buffer is stale, or no hot-spot reading exists (older HWiNFO build, non-Blackwell path).
    /// </summary>
    public double? ReadGpuHotSpot()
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

                // Which sensor slots are GPU groups, by name.
                var gpuSensors = new HashSet<int>();
                for (int i = 0; i < sensorCount; i++)
                {
                    long p = (long)sensorOffset + (long)i * (long)sensorSize;
                    string name = FixedString(view, p + SensorNameUser, 128);
                    if (name.Length == 0) name = FixedString(view, p + SensorNameOrig, 128);
                    if (name.StartsWith("GPU", StringComparison.OrdinalIgnoreCase))
                        gpuSensors.Add(i);
                }
                if (gpuSensors.Count == 0) return null;

                double? best = null;
                for (int i = 0; i < readingCount; i++)
                {
                    long p = (long)readingOffset + (long)i * (long)readingSize;
                    if (view.ReadUInt32(p + ReadingType) != TypeTemp) continue;
                    if (!gpuSensors.Contains((int)view.ReadUInt32(p + ReadingSensorIndex))) continue;

                    string label = FixedString(view, p + ReadingLabelUser, 128);
                    if (label.Length == 0) label = FixedString(view, p + ReadingLabelOrig, 128);
                    if (!IsHotSpotLabel(label)) continue;

                    double value = view.ReadDouble(p + ReadingValue);
                    if (value <= 0 || double.IsNaN(value) || value > 200) continue;
                    best = Math.Max(best ?? 0, value); // multiple dies: report the hottest
                }

                return best;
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
