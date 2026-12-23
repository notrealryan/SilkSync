// Linux side of the Platform calls in SilkSync.cs: where Steam and the save are, which processes run,
// the trash, desktop notifications, and "Start on login".
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

static class Platform {
    const string Game = "Hollow Knight Silksong";
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string Xdg(string name, string fallback) { var v = Environment.GetEnvironmentVariable(name); return string.IsNullOrEmpty(v) ? Path.Combine(Home, fallback) : v; }
    public static string ConfigHome { get { return Xdg("XDG_CONFIG_HOME", ".config"); } }
    public static string ExePath { get { return Environment.ProcessPath; } }

    // Native Steam, the old ~/.steam link, then the Flatpak build.
    public static string SteamPath() {
        return new[] { Path.Combine(Xdg("XDG_DATA_HOME", ".local/share"), "Steam"), Path.Combine(Home, ".steam", "steam"),
                       Path.Combine(Home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"),
                       Path.Combine(Home, ".var", "app", "com.valvesoftware.Steam", "data", "Steam") }
            .FirstOrDefault(d => Directory.Exists(Path.Combine(d, "steamapps")));
    }
    // Every Steam library folder ("path" entries in steamapps/libraryfolders.vdf), the Steam folder first.
    public static List<string> Libraries() {
        var r = new List<string>(); var steam = SteamPath(); if (steam == null) return r;
        r.Add(steam);
        try {
            foreach (Match m in Regex.Matches(File.ReadAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf")), "\"path\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\""))
                r.Add(m.Groups[1].Value.Replace("\\\\", "\\"));
        } catch { }
        return r.Where(Directory.Exists).Distinct().ToList();
    }
    // The game's install folder, from appmanifest_1030300.acf in whichever library has it.
    public static string GameDir() {
        foreach (var lib in Libraries()) {
            var acf = Path.Combine(lib, "steamapps", "appmanifest_" + SteamAch.AppId + ".acf"); if (!File.Exists(acf)) continue;
            var m = Regex.Match(File.ReadAllText(acf), "\"installdir\"\\s+\"([^\"]*)\"");
            var d = Path.Combine(lib, "steamapps", "common", m.Success ? m.Groups[1].Value : Game);
            if (Directory.Exists(d)) return d;
        }
        return null;
    }

    // SILKSYNC_PC_SAVE_DIR points SilkSync at another save folder (a test copy) instead of the game's.
    public static string SaveOverride() { var d = Environment.GetEnvironmentVariable("SILKSYNC_PC_SAVE_DIR"); return string.IsNullOrEmpty(d) ? null : d; }
    // The native game (~/.config/unity3d), the native game under Flatpak Steam, and the Windows game under Proton.
    public static IEnumerable<string> SaveBases() {
        var r = new List<string> { Path.Combine(ConfigHome, "unity3d", "Team Cherry", Game),
                                   Path.Combine(Home, ".var", "app", "com.valvesoftware.Steam", "config", "unity3d", "Team Cherry", Game) };
        foreach (var lib in Libraries())
            r.Add(Path.Combine(lib, "steamapps", "compatdata", SteamAch.AppId.ToString(), "pfx", "drive_c", "users", "steamuser", "AppData", "LocalLow", "Team Cherry", Game));
        return r;
    }

    // Linux cuts process names to 15 characters ("Hollow Knight S"), so look at each process's binary and
    // command line instead: "Hollow Knight Silksong" (native) or "Hollow Knight Silksong.exe" (Proton).
    public static bool GameRunning() {
        int self = Environment.ProcessId;
        foreach (var dir in Directory.EnumerateDirectories("/proc")) {
            int pid; if (!int.TryParse(Path.GetFileName(dir), out pid) || pid == self) continue;
            try {
                var exe = new FileInfo(Path.Combine(dir, "exe")).LinkTarget;
                if (exe != null && IsGame(exe)) return true;
                if (File.ReadAllText(Path.Combine(dir, "cmdline")).Split('\0').Any(IsGame)) return true;
            } catch { }   // the process ended, or it belongs to another user
        }
        return false;
    }
    static bool IsGame(string path) { var n = path.Substring(path.LastIndexOfAny(new[] { '/', '\\' }) + 1); return n == Game || n == Game + ".exe"; }
    public static bool SteamRunning() { return Process.GetProcessesByName("steam").Length > 0; }

    // Moves a folder to the desktop's trash (gio is part of GLib, which every desktop ships).
    public static void Trash(string dir) {
        string err; if (Run("gio", out err, "trash", "--", dir) != 0) throw new Exception(err != "" ? err : "gio trash failed for " + dir);
    }
    public static void Open(string pathOrUrl) { try { Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { pathOrUrl }, UseShellExecute = false }); } catch { } }
    // A desktop notification; errors stay on screen longer.
    public static void Notify(string text, bool error) {
        try {
            var psi = new ProcessStartInfo("notify-send") { UseShellExecute = false };
            foreach (var a in new[] { "-a", "SilkSync", "-i", error ? "dialog-error" : IconFile() ?? "dialog-information", "-t", error ? "15000" : "8000", "SilkSync", text }) psi.ArgumentList.Add(a);
            Process.Start(psi);
        } catch { }   // no notification daemon: the window and the log still have it
    }
    // The logo as a file, for notifications and the autostart entry.
    public static string IconFile() {
        try {
            var p = Path.Combine(Xdg("XDG_CACHE_HOME", ".cache"), "SilkSync", "silksync.png");
            if (!File.Exists(p)) {
                using (var s = typeof(Platform).Assembly.GetManifestResourceStream("logo.png")) {
                    if (s == null) return null;
                    Directory.CreateDirectory(Path.GetDirectoryName(p)); using (var f = File.Create(p)) s.CopyTo(f);
                }
            }
            return p;
        } catch { return null; }
    }
    static int Run(string file, out string stderr, params string[] args) {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using (var p = Process.Start(psi)) { stderr = p.StandardError.ReadToEnd().Trim(); p.WaitForExit(); return p.ExitCode; }
    }
}

static class Startup {  // XDG autostart entry, toggled only by the checkbox in the window
    static string File { get { return Path.Combine(Platform.ConfigHome, "autostart", "silksync.desktop"); } }
    public static bool Enabled {
        get { return System.IO.File.Exists(File); }
        set {
            if (!value) { System.IO.File.Delete(File); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(File));
            // Exec quoting rules from the Desktop Entry spec: quote the path, escape " ` $ \ inside it
            var exe = "\"" + Regex.Replace(Platform.ExePath, "([\"`$\\\\])", "\\$1") + "\"";
            System.IO.File.WriteAllText(File, "[Desktop Entry]\nType=Application\nName=SilkSync\nComment=Hollow Knight: Silksong save sync between Switch and PC\n"
                + "Exec=" + exe.Replace("\\", "\\\\") + " --minimized\nIcon=" + (Platform.IconFile() ?? "") + "\nTerminal=false\nX-GNOME-Autostart-enabled=true\n");
        }
    }
}
