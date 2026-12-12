using System.Runtime.InteropServices;

namespace StrataHud.Services;

/// <summary>
/// Reads and writes the NVIDIA driver's frame limiter through NVAPI Display Driver Configuration
/// (DRS) — the same setting the NVIDIA Control Panel calls "Max Frame Rate".
///
/// Two knobs are exposed to the UI:
///  * a hard FPS cap the user types (30..1023), and
///  * the unlock switch, which sets the driver's "Vertical Sync" to Force Off so a windowed or
///    borderless game can push frames past the monitor's refresh rate instead of waiting for a swap.
///
/// Both are driver-wide changes, so everything is written to the current global 3D profile and
/// read back afterwards to confirm it stuck. Saving requires administrator rights, which Open
/// Overlay already runs with (see app.manifest). AMD cards have no NVAPI, so the caller shows a
/// clear "not available" message instead of silently doing nothing.
/// </summary>
public static class NvFrameLimiter
{
    /// <summary>Highest cap the driver accepts (FRL_FPS_MAX in NvApiDriverSettings.h).</summary>
    public const int MaxFps = 0x3FF;
    public const int MinFps = 1;

    private const uint SettingFrameRateLimiter = 0x10835002; // "Frame Rate Limiter" (FRL_FPS_ID)
    private const uint SettingVSyncMode = 0x00A879CF;        // "Vertical Sync" (VSYNCMODE_ID)
    private const uint VSyncPassive = 0x60925292;            // driver default: follow the game
    private const uint VSyncForceOff = 0x08416747;           // never wait for the monitor
    private const uint VSyncForceOn = 0x47814940;

    private static readonly Lazy<bool> HasNvApi = new(() => NvApi.Initialize() == 0);

    /// <summary>True when an NVIDIA driver with NVAPI is present on this machine.</summary>
    public static bool Available => HasNvApi.Value;

    /// <summary>
    /// The cap and unlock state the driver currently holds, or null when NVAPI is unavailable
    /// or the setting cannot be read. Used to avoid rewriting settings that are already applied.
    /// </summary>
    public static (int Fps, bool UnlockAboveRefresh)? CurrentState()
    {
        if (!Available) return null;
        var (ok, _, fps, vsync) = NvApi.Read(SettingFrameRateLimiter);
        return ok ? ((int)fps, vsync == VSyncForceOff) : null;
    }

    /// <summary>What the driver is doing right now, for the settings status line.</summary>
    public static string DescribeCurrent()
    {
        if (!Available) return "No NVIDIA driver (NVAPI) found — frame limiting is only available on NVIDIA GPUs.";

        var (ok, _, fps, vsync) = NvApi.Read(SettingFrameRateLimiter);
        if (!ok) return "NVIDIA driver is present but the frame limiter setting could not be read.";
        string cap = fps == 0 ? "no cap (frames run free)" : $"capped at {fps} FPS";
        string sync = vsync switch
        {
            VSyncForceOff => "driver VSync forced off (can exceed refresh, may tear)",
            VSyncForceOn => "driver VSync forced on (pinned to refresh)",
            _ => "driver VSync follows the game",
        };
        return $"NVIDIA driver: {cap}; {sync}.";
    }

    /// <summary>
    /// Write the cap and the VSync unlock to the driver's current global profile.
    /// fps == 0 clears the cap. vsyncRestoreValue is the driver's own VSync value saved the first
    /// time the unlock was turned on (0 when we never changed it), so turning the unlock off puts
    /// back what the user had in the Control Panel rather than forcing a default.
    /// Returns the value the caller should persist for the next toggle.
    /// </summary>
    public static (bool Ok, string Message, uint VsyncRestoreValue) Apply(int fps, bool unlockAboveRefresh, uint vsyncRestoreValue)
    {
        if (!Available)
            return (false, "Frame limiting needs an NVIDIA GPU (NVAPI). AMD GPUs: use your driver's own frame limiter, or cap FPS in the game.", vsyncRestoreValue);

        fps = fps <= 0 ? 0 : Math.Clamp(fps, MinFps, MaxFps);
        var (ok, message, restore) = NvApi.Write((uint)fps, unlockAboveRefresh, vsyncRestoreValue);
        if (!ok)
            return (false, message, restore);
        return (true, DescribeCurrent(), restore);
    }

    /// <summary>Minimal NVAPI DRS surface: QueryInterface hashes + the two settings we touch.</summary>
    private static class NvApi
    {
        private const uint HashInitialize = 0x0150E828;
        private const uint HashGetErrorMessage = 0x6C2D048C;
        private const uint HashDrsCreateSession = 0x0694D52E;
        private const uint HashDrsDestroySession = 0xDAD9CFF8;
        private const uint HashDrsLoadSettings = 0x375DBD6B;
        private const uint HashDrsSaveSettings = 0xFCBC7E14;
        private const uint HashDrsGetSetting = 0x73BF8338;
        private const uint HashDrsSetSetting = 0x577DD202;
        private const uint HashDrsGetCurrentGlobalProfile = 0x617BFF9F;

        private const int UnicodeMax = 2048;   // NVAPI_UNICODE_STRING_MAX (NvU16[2048])
        private const int BinaryMax = 4100;    // NVAPI_BINARY_DATA_MAX + trailing size field

        private static IntPtr Query(uint id) => Native.QueryInterface(id);

        public static int Initialize()
        {
            var init = Get<InitializeDel>(HashInitialize);
            return init is null ? -1 : init();
        }

        public static (bool Ok, string Message, uint Fps, uint VSync) Read(uint settingId)
        {
            var create = Get<CreateSession>(HashDrsCreateSession);
            var load = Get<LoadSettings>(HashDrsLoadSettings);
            var destroy = Get<DestroySession>(HashDrsDestroySession);
            var getProfile = Get<GetCurrentGlobalProfile>(HashDrsGetCurrentGlobalProfile);
            var getSetting = Get<GetSetting>(HashDrsGetSetting);
            if (create == null || load == null || destroy == null || getProfile == null || getSetting == null)
                return (false, "NVAPI DRS entry points are missing from this driver.", 0, 0);

            if (create(out IntPtr session) != 0) return (false, "Could not open the driver settings session.", 0, 0);
            try
            {
                if (load(session) != 0) return (false, "Could not load the driver settings.", 0, 0);
                if (getProfile(session, out IntPtr profile) != 0 || profile == IntPtr.Zero)
                    return (false, "Could not find the current 3D settings profile.", 0, 0);

                uint fps = 0, vsync = VSyncPassive;

                var limit = NewSetting();
                int st = getSetting(session, profile, SettingFrameRateLimiter, ref limit);
                // NOT_FOUND simply means the user never touched it: the driver imposes no cap.
                if (st == 0) fps = Value(limit);
                else if (st != ErrorSettingNotFound) return (false, Err(st), 0, vsync);

                var sync = NewSetting();
                st = getSetting(session, profile, SettingVSyncMode, ref sync);
                if (st == 0) vsync = Value(sync);

                return (true, "", fps, vsync);
            }
            finally
            {
                destroy?.Invoke(session);
            }
        }

        public static (bool Ok, string Message, uint VsyncRestoreValue) Write(uint fps, bool unlockAboveRefresh, uint vsyncRestoreValue)
        {
            var create = Get<CreateSession>(HashDrsCreateSession);
            var load = Get<LoadSettings>(HashDrsLoadSettings);
            var destroy = Get<DestroySession>(HashDrsDestroySession);
            var getProfile = Get<GetCurrentGlobalProfile>(HashDrsGetCurrentGlobalProfile);
            var getSetting = Get<GetSetting>(HashDrsGetSetting);
            var setSetting = Get<SetSetting>(HashDrsSetSetting);
            var save = Get<SaveSettings>(HashDrsSaveSettings);
            if (create == null || load == null || destroy == null || getProfile == null ||
                getSetting == null || setSetting == null || save == null)
                return (false, "NVAPI DRS entry points are missing from this driver.", vsyncRestoreValue);

            if (Initialize() != 0) return (false, "NVAPI could not initialize.", vsyncRestoreValue);
            if (create(out IntPtr session) != 0) return (false, "Could not open the driver settings session.", vsyncRestoreValue);

            try
            {
                if (load(session) != 0) return (false, "Could not load the driver settings.", vsyncRestoreValue);
                if (getProfile(session, out IntPtr profile) != 0 || profile == IntPtr.Zero)
                    return (false, "Could not find the current 3D settings profile.", vsyncRestoreValue);

                uint currentVSync = 0;   // 0 = the profile has no Vertical Sync entry at all
                var sync = NewSetting();
                if (getSetting(session, profile, SettingVSyncMode, ref sync) == 0) currentVSync = Value(sync);

                // Unlocking means forcing VSync off; un-doing it restores the value the driver had
                // before we touched it, which the caller keeps in the config.
                uint? vsyncWrite = null;
                if (unlockAboveRefresh)
                {
                    if (currentVSync != VSyncForceOff)
                    {
                        if (vsyncRestoreValue == 0)
                            vsyncRestoreValue = currentVSync == 0 ? VSyncPassive : currentVSync;
                        vsyncWrite = VSyncForceOff;
                    }
                }
                else if (vsyncRestoreValue != 0 && currentVSync == VSyncForceOff)
                {
                    vsyncWrite = vsyncRestoreValue;
                }

                var writes = new List<(uint Id, uint Value)> { (SettingFrameRateLimiter, fps) };
                if (vsyncWrite.HasValue) writes.Add((SettingVSyncMode, vsyncWrite.Value));

                foreach (var (id, value) in writes)
                {
                    var s = NewSetting();
                    // A setting the user never touched is absent from the profile; fill the fields
                    // the driver needs and let SetSetting add it.
                    s.SettingId = id;
                    s.SettingType = 0;      // NVDRS_DWORD_TYPE
                    s.SettingLocation = 0;  // NVDRS_CURRENT_PROFILE_LOCATION
                    s.IsCurrentPredefined = 0;
                    s.IsPredefinedValid = 0;
                    s.Current = WriteValue(s.Current, value);

                    int st = setSetting(session, profile, ref s);
                    if (st != 0) return (false, $"The driver refused the change ({Err(st)}).", vsyncRestoreValue);
                }

                int saved = save(session);
                if (saved == ErrorAccessDenied)
                    return (false, "The driver refused to save the frame limiter — Open Overlay must run as administrator.", vsyncRestoreValue);
                if (saved != 0) return (false, $"The driver settings could not be saved ({Err(saved)}).", vsyncRestoreValue);

                return (true, "", vsyncRestoreValue);
            }
            finally
            {
                destroy?.Invoke(session);
            }
        }

        // ---- marshalling ---------------------------------------------------------------

        private const int ErrorSettingNotFound = -160;
        private const int ErrorAccessDenied = -175;

        private static Setting NewSetting() => new()
        {
            Version = (uint)(Marshal.SizeOf<Setting>() | (1 << 16)),
            SettingName = new ushort[UnicodeMax],
            Predefined = new byte[BinaryMax],
            Current = new byte[BinaryMax],
        };

        private static uint Value(Setting s) => BitConverter.ToUInt32(s.Current, 0);

        private static byte[] WriteValue(byte[] field, uint value)
        {
            var copy = (byte[])field.Clone();
            BitConverter.TryWriteBytes(copy.AsSpan(0, 4), value);
            return copy;
        }

        private static T? Get<T>(uint hash) where T : Delegate
        {
            IntPtr ptr = Query(hash);
            return ptr == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(ptr);
        }

        private static string Err(int code)
        {
            var text = Get<ErrorMessage>(HashGetErrorMessage);
            if (text == null) return code.ToString("X8");
            var buffer = new char[256];
            text(code, buffer);
            return new string(buffer).TrimEnd('\0');
        }

        // NVDRS_SETTING_V1, packed to 4 bytes: version, name, ids, then two value unions.
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct Setting
        {
            public uint Version;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = UnicodeMax)] public ushort[] SettingName;
            public uint SettingId;
            public uint SettingType;
            public uint SettingLocation;
            public uint IsCurrentPredefined;
            public uint IsPredefinedValid;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = BinaryMax)] public byte[] Predefined;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = BinaryMax)] public byte[] Current;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InitializeDel();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ErrorMessage(int code, char[] message);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CreateSession(out IntPtr session);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DestroySession(IntPtr session);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int LoadSettings(IntPtr session);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SaveSettings(IntPtr session);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetCurrentGlobalProfile(IntPtr session, out IntPtr profile);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetSetting(IntPtr session, IntPtr profile, uint settingId, ref Setting setting);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetSetting(IntPtr session, IntPtr profile, ref Setting setting);

        private static class Native
        {
            [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl, PreserveSig = true)]
            public static extern IntPtr QueryInterface(uint id);
        }
    }
}
