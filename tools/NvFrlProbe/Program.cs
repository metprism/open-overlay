using System.Runtime.InteropServices;
using System.Text;

// Probe for the NVIDIA driver frame-rate limiter (DRS setting "Frame Rate Limiter",
// 0x10835002 = the "Max Frame Rate" slider in the Control Panel).
//
// Reads it back from the global 3D profile, prints the raw NVDRS_SETTING_V1 fields so the
// struct layout / value union used by StrataHud\NvFrameLimiter can be verified against the
// driver, and (optionally) round-trips a value to prove SetSetting + SaveSettings work.
//
//   dotnet run -- set 144     -> write 144, read back, then restore whatever was there before

const uint SettingFrameRateLimiter = 0x10835002; // NvApiDriverSettings.h: FRL_FPS_ID
const uint SettingNameId = 0x10835002;

const uint HashInitialize = 0x0150E828;
const uint HashUnload = 0xD22BDD7E;
const uint HashGetErrorMessage = 0x6C2D048C;
const uint HashDrsCreateSession = 0x0694D52E;
const uint HashDrsDestroySession = 0xDAD9CFF8;
const uint HashDrsLoadSettings = 0x375DBD6B;
const uint HashDrsSaveSettings = 0xFCBC7E14;
const uint HashDrsGetSetting = 0x73BF8338;
const uint HashDrsSetSetting = 0x577DD202;
const uint HashDrsGetCurrentGlobalProfile = 0x617BFF9F;
const uint HashDrsGetBaseProfile = 0xDA8466A0;
const uint HashDrsEnumAvailableSettingIds = 0xF020614A;
const uint HashDrsGetSettingNameFromId = 0xD61CBE6E;

if (!Native.TryGet(HashInitialize, out Native.Initialize initialize) || initialize() != 0)
{
    Console.WriteLine("NVAPI init failed (nvapi64.dll missing or no NVIDIA driver).");
    return;
}
Console.WriteLine($"NVAPI initialized. Marshal.SizeOf(NVDRS_SETTING_V1) = {Marshal.SizeOf<Native.Setting>()}");

Native.TryGet(HashGetErrorMessage, out Native.GetErrorMessage ge);
Native.GetErrorMessage? getError = ge;
string Err(int code)
{
    if (getError == null) return code.ToString("X8");
    var buf = new char[256];
    getError(code, buf);
    return new string(buf).TrimEnd('\0');
}

if (!Native.TryGet(HashDrsCreateSession, out Native.CreateSession createSession))
{
    Console.WriteLine("NvAPI_DRS_CreateSession not available.");
    return;
}
if (createSession(out IntPtr session) != 0 || session == IntPtr.Zero)
{
    Console.WriteLine("NvAPI_DRS_CreateSession failed.");
    return;
}

Native.TryGet(HashDrsLoadSettings, out Native.LoadSettings loadSettings);
int loaded = loadSettings?.Invoke(session) ?? -1;
Console.WriteLine($"DRS session {session}, LoadSettings -> {loaded} ({Err(loaded)})");

Native.TryGet(HashDrsGetSetting, out Native.GetSetting getSetting);
if (getSetting == null)
{
    Console.WriteLine("NvAPI_DRS_GetSetting not available.");
    return;
}

// Profiles: resolve the handles NVAPI itself hands out (the global 3D profile is what the
// Control Panel's "Max Frame Rate" edits).
Console.WriteLine("resolving profile handles...");
var profiles = new List<(IntPtr handle, string label)>();

if (Native.TryGet(HashDrsGetCurrentGlobalProfile, out Native.GetCurrentGlobalProfile getGlobalProfile))
{
    int st = getGlobalProfile(session, out IntPtr global);
    Console.WriteLine($"  GetCurrentGlobalProfile -> {st} ({Err(st)}) handle={global}");
    if (st == 0 && global != IntPtr.Zero) profiles.Add((global, "global"));
}
if (Native.TryGet(HashDrsGetBaseProfile, out Native.GetBaseProfile getBaseProfile))
{
    int st = getBaseProfile(session, out IntPtr baseProfile);
    Console.WriteLine($"  GetBaseProfile -> {st} ({Err(st)}) handle={baseProfile}");
    if (st == 0 && baseProfile != IntPtr.Zero) profiles.Add((baseProfile, "base"));
}

bool wantSet = args.Length >= 2 && args[0] == "set";
uint newValue = wantSet && uint.TryParse(args[1], out uint parsed) ? parsed : 0;

// Find every driver setting whose name mentions frame/rate/vsync, so the real setting ids on
// this driver branch are known instead of guessed.
if (args.Length >= 1 && args[0] == "names")
{
    if (Native.TryGet(HashDrsEnumAvailableSettingIds, out Native.EnumAvailableSettingIds enumIds) &&
        Native.TryGet(HashDrsGetSettingNameFromId, out Native.GetSettingName getSettingName))
    {
        var ids = new uint[4096];
        uint count = (uint)ids.Length;
        int st = enumIds(ids, ref count);
        Console.WriteLine($"EnumAvailableSettingIds -> {st} ({Err(st)}), count={count}");
        if (st == 0)
        {
            for (int i = 0; i < count; i++)
            {
                var nm = new ushort[2048];
                if (getSettingName(ids[i], nm) != 0) continue;
                string name = ReadUnicode(nm);
                if (name.Contains("Frame", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Rate", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("VSync", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Vertical", StringComparison.OrdinalIgnoreCase))
                    Console.WriteLine($"  0x{ids[i]:X8}  {name}");
            }
        }
    }
}

Native.TryGet(HashDrsSetSetting, out Native.SetSetting setSetting);
Native.TryGet(HashDrsSaveSettings, out Native.SaveSettings saveSettings);

uint targetId = SettingFrameRateLimiter;
int idArg = Array.IndexOf(args, "--id");
if (idArg >= 0 && idArg + 1 < args.Length)
    targetId = Convert.ToUInt32(args[idArg + 1].Replace("0x", ""), 16);
Console.WriteLine($"target setting id = 0x{targetId:X8}");

int hits = 0;
foreach (var (handle, label) in profiles)
{
    var s = new Native.Setting { Version = (uint)(Marshal.SizeOf<Native.Setting>() | (1 << 16)) };
    int st = getSetting(session, handle, targetId, ref s);
    bool found = st == 0;
    if (!found)
    {
        Console.WriteLine($"profile {label} ({handle}): GetSetting(0x{targetId:X8}) -> {st} ({Err(st)})");
        if (!wantSet) continue;

        // Not present in the profile yet: build the setting from the driver's own metadata so
        // SetSetting can add it (this is the "user never touched Max Frame Rate" case).
        var nm = new ushort[2048];
        Native.TryGet(HashDrsGetSettingNameFromId, out Native.GetSettingName getSettingName);
        if (getSettingName is not null && getSettingName(targetId, nm) == 0) s.SettingName = nm;
        s.SettingId = targetId;
        s.SettingType = 0;          // NVDRS_DWORD_TYPE
        s.SettingLocation = 0;      // NVDRS_CURRENT_PROFILE_LOCATION
        s.IsCurrentPredefined = 0;
        s.IsPredefinedValid = 0;
    }
    hits++;

    Console.WriteLine($"\nprofile {label} ({handle}):");
    Console.WriteLine($"  name            = {ReadUnicode(s.SettingName)}");
    Console.WriteLine($"  settingId       = 0x{s.SettingId:X8} (asked 0x{SettingNameId:X8})");
    Console.WriteLine($"  settingType     = {s.SettingType} (0=DWORD,1=BINARY,2=STRING,3=WSTRING,4=QWORD,5=FLOAT)");
    Console.WriteLine($"  settingLocation = {s.SettingLocation} (0=current,1=global,2=base,3=default)");
    Console.WriteLine($"  predefinedValid = {s.IsPredefinedValid}, currentPredefined = {s.IsCurrentPredefined}");
    Console.WriteLine($"  predefined u32  = {ReadU32(s.Predefined)}");
    Console.WriteLine($"  current    u32  = {ReadU32(s.Current)}");

    if (!wantSet) continue;

    // Write the requested cap into the same profile, then read it back to confirm.
    var w = new Native.Setting
    {
        Version = (uint)(Marshal.SizeOf<Native.Setting>() | (1 << 16)),
        SettingName = s.SettingName,
        SettingId = s.SettingId,
        SettingType = s.SettingType,
        SettingLocation = 0, // NVDRS_CURRENT_PROFILE_LOCATION
        IsCurrentPredefined = 0,
        IsPredefinedValid = 0,
        Predefined = s.Predefined,
        Current = WriteU32(s.Current, newValue),
    };
    int set = setSetting is null ? -1 : setSetting(session, handle, ref w);
    Console.WriteLine($"  SetSetting({newValue}) -> {set} ({Err(set)})");
    if (set == 0)
    {
        int saved = saveSettings is null ? -1 : saveSettings(session);
        Console.WriteLine($"  SaveSettings -> {saved} ({Err(saved)})");

        var check = new Native.Setting { Version = (uint)(Marshal.SizeOf<Native.Setting>() | (1 << 16)) };
        int readBack = getSetting(session, handle, targetId, ref check);
        Console.WriteLine($"  read back -> {readBack} ({Err(readBack)}): current = {ReadU32(check.Current)}, location = {check.SettingLocation}, currentPredefined = {check.IsCurrentPredefined}");

        // Restore whatever the user had (or the driver default when nothing was set before),
        // so probing never leaves the driver changed.
        uint revert = found ? ReadU32(s.Current) : ReadU32(check.Predefined);
        var restore = w;
        restore.Current = WriteU32(w.Current, revert);
        int back = setSetting(session, handle, ref restore);
        int savedBack = saveSettings is null ? -1 : saveSettings(session);
        Console.WriteLine($"  restore {revert} -> set={back} ({Err(back)}), save={savedBack} ({Err(savedBack)})");
    }
}

if (hits == 0) Console.WriteLine("\nDriver does not expose setting 0x10835002 in any profile.");

if (Native.TryGet(HashDrsDestroySession, out Native.DestroySession destroySession)) destroySession(session);
if (Native.TryGet(HashUnload, out Native.Unload unload)) unload();

static string ReadUnicode(ushort[] v)
{
    if (v is null) return "";
    var chars = new char[v.Length];
    for (int i = 0; i < v.Length; i++) chars[i] = (char)v[i];
    return new string(chars).TrimEnd('\0');
}
static uint ReadU32(byte[] union) => BitConverter.ToUInt32(union, 0);
static byte[] WriteU32(byte[] union, uint value)
{
    var copy = (byte[])union.Clone();
    BitConverter.TryWriteBytes(copy.AsSpan(0, 4), value);
    return copy;
}

static class Native
{
    private const string Dll = "nvapi64.dll";
    private const int UnicodeMax = 2048;      // NVAPI_UNICODE_STRING_MAX
    private const int UnionBytes = 4 + 4096;  // NVDRS_BINARY_SETTING is the widest union member

    [DllImport(Dll, EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl, PreserveSig = true)]
    private static extern IntPtr Query(uint interfaceId);

    public static bool TryGet<T>(uint hash, out T func) where T : Delegate
    {
        IntPtr ptr = Query(hash);
        if (ptr == IntPtr.Zero) { func = null!; return false; }
        func = Marshal.GetDelegateForFunctionPointer<T>(ptr);
        return true;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct Setting
    {
        public uint Version;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = UnicodeMax)] public ushort[] SettingName;
        public uint SettingId;
        public uint SettingType;
        public uint SettingLocation;
        public uint IsCurrentPredefined;
        public uint IsPredefinedValid;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = UnionBytes)] public byte[] Predefined;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = UnionBytes)] public byte[] Current;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int Initialize();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int Unload();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int GetErrorMessage(int code, [Out] char[] buffer);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int CreateSession(out IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int DestroySession(IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int LoadSettings(IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int SaveSettings(IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int GetSetting(IntPtr session, IntPtr profile, uint settingId, ref Setting setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int SetSetting(IntPtr session, IntPtr profile, ref Setting setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int GetCurrentGlobalProfile(IntPtr session, out IntPtr profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int GetBaseProfile(IntPtr session, out IntPtr profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int EnumAvailableSettingIds(uint[] settingIds, ref uint maxCount);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int GetSettingName(uint settingId, ushort[] settingName);
}
