// Steam achievements on Linux, through the Steamworks flat API in the game's own libsteam_api.so
// (SilkSync never ships that library). Runs in the "--steam" child process, like SAM.API.dll on Windows,
// and offers the calls SteamAch.Run makes on SAM's client: client.SteamUserStats.GetAchievement etc.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

sealed class SteamLinux {
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] delegate bool BoolFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int InitFlatFn(byte[] errMsg);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void VoidFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr PtrFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] delegate bool StatsFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)]
    delegate bool GetAchFn(IntPtr self, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, out byte achieved);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)]
    delegate bool SetAchFn(IntPtr self, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport("libc", CharSet = CharSet.Ansi)] static extern int setenv(string name, string value, int overwrite);

    readonly IntPtr lib, stats; readonly VoidFn runCallbacks; readonly StatsFn requestCurrentStats, storeStats;
    readonly GetAchFn getAchievement; readonly SetAchFn setAchievement;
    public SteamLinux SteamUserStats { get { return this; } }

    SteamLinux(IntPtr lib, IntPtr stats) {
        this.lib = lib; this.stats = stats;
        runCallbacks = Fn<VoidFn>("SteamAPI_RunCallbacks");
        requestCurrentStats = Fn<StatsFn>("SteamAPI_ISteamUserStats_RequestCurrentStats", false);   // gone in newer SDKs: stats load by themselves
        storeStats = Fn<StatsFn>("SteamAPI_ISteamUserStats_StoreStats");
        getAchievement = Fn<GetAchFn>("SteamAPI_ISteamUserStats_GetAchievement");
        setAchievement = Fn<SetAchFn>("SteamAPI_ISteamUserStats_SetAchievement");
    }
    T Fn<T>(string name, bool required = true) where T : class { return Fn<T>(lib, name, required); }
    static T Fn<T>(IntPtr lib, string name, bool required = true) where T : class {
        IntPtr p; if (NativeLibrary.TryGetExport(lib, name, out p)) return Marshal.GetDelegateForFunctionPointer<T>(p);
        if (required) throw new Exception("libsteam_api.so has no " + name);
        return null;
    }

    // Loads libsteam_api.so from the Silksong install and signs in to the running Steam client as the game.
    public static SteamLinux Open(long appId) {
        var gameDir = Platform.GameDir();
        if (gameDir == null) throw new Exception("Silksong is not installed in a Steam library on this PC");
        var so = Directory.EnumerateFiles(gameDir, "libsteam_api.so", SearchOption.AllDirectories)
            .OrderByDescending(p => p.Contains("x86_64") || p.Contains("64")).FirstOrDefault();
        if (so == null) throw new Exception("libsteam_api.so not found in " + gameDir + " (achievements need the native Linux version of the game, not Proton)");
        setenv("SteamAppId", appId.ToString(), 1); setenv("SteamGameId", appId.ToString(), 1);   // read by SteamAPI_Init
        var lib = NativeLibrary.Load(so);
        bool ok; var initSafe = Fn<BoolFn>(lib, "SteamAPI_InitSafe", false); var initFlat = Fn<InitFlatFn>(lib, "SteamAPI_InitFlat", false);
        if (initSafe != null) ok = initSafe();
        else if (initFlat != null) ok = initFlat(new byte[1024]) == 0;
        else ok = Fn<BoolFn>(lib, "SteamAPI_Init")();
        if (!ok) throw new Exception("could not connect to Steam (is it running and signed in to the account that owns the game?)");
        IntPtr stats = IntPtr.Zero;
        foreach (var v in new[] { "SteamAPI_SteamUserStats_v013", "SteamAPI_SteamUserStats_v012", "SteamAPI_SteamUserStats_v011" }) {
            var f = Fn<PtrFn>(lib, v, false); if (f != null && (stats = f()) != IntPtr.Zero) break;
        }
        if (stats == IntPtr.Zero) throw new Exception("libsteam_api.so has no ISteamUserStats");
        return new SteamLinux(lib, stats);
    }
    // Waits up to 15 s for Steam to send this account's achievements. GetAchievement only answers once they are here.
    public bool RequestStats(List<string> names, out int result) {
        result = 0;
        if (requestCurrentStats != null && !requestCurrentStats(stats)) return false;
        for (int t = 0; t < 150; t++) {
            RunCallbacks(false); bool a;
            if (names.Count == 0 || GetAchievement(names[0], out a)) { result = 1; return true; }
            Thread.Sleep(100);
        }
        return false;
    }
    public bool GetAchievement(string name, out bool achieved) { byte b; bool ok = getAchievement(stats, name, out b); achieved = b != 0; return ok; }
    public bool SetAchievement(string name, bool state) {   // only ever called with true: SilkSync never clears achievements
        if (!state) throw new ArgumentException("SilkSync never clears achievements");
        return setAchievement(stats, name);
    }
    public bool StoreStats() { return storeStats(stats); }
    public void RunCallbacks(bool server) { runCallbacks(); }
}
