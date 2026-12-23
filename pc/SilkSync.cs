// SilkSync PC companion: syncs the Hollow Knight: Silksong save with the SilkSync Switch homebrew
// over Wi-Fi. Converts between the Switch (plain JSON) and PC (AES-wrapped) formats, backs up
// whatever it is about to replace, and syncs achievements both ways.
//
//   SilkSync.exe [--minimized]        run the app (window + tray; listens on TCP/UDP 47810)
//   SilkSync.exe --steam list         print Steam's unlocked Silksong achievements (child process)
//   SilkSync.exe --steam unlock A B   unlock achievements A B on Steam (child process)
//   SilkSync.exe --test-push <dir> <pcDir>            apply an extracted Switch save to a PC folder (no Steam)
//   SilkSync.exe --test-pull <dir> <pcDir> <outDir>   build what the Switch would receive (no Steam)
//
// The Linux build (SilkSync.Linux.csproj) defines LINUX and adds pc/linux/*.cs: an Avalonia window and tray
// instead of WinForms, and the game's own libsteam_api.so instead of SAM.API.dll.
using System;
using System.Collections.Generic;
using System.Diagnostics;
#if !LINUX
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
#endif
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
#if !LINUX
using System.Windows.Forms;
using Microsoft.Win32;
#endif

[assembly: System.Reflection.AssemblyTitle("SilkSync")]
[assembly: System.Reflection.AssemblyProduct("SilkSync")]
[assembly: System.Reflection.AssemblyDescription("Hollow Knight: Silksong save sync between Switch and PC")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

static class Crypt {
    static readonly byte[] Key = Encoding.UTF8.GetBytes("UKu52ePUBwetZ9wNX88o54dnfKRu0T1l");
    static readonly byte[] Header = { 0, 1, 0, 0, 0, 255, 255, 255, 255, 1, 0, 0, 0, 0, 0, 0, 0, 6, 1, 0, 0, 0 };
    static Aes A() { var a = Aes.Create(); a.Key = Key; a.Mode = CipherMode.ECB; a.Padding = PaddingMode.PKCS7; return a; }
    public static bool IsPc(byte[] f) { if (f.Length < Header.Length + 2) return false; for (int i = 0; i < Header.Length; i++) if (f[i] != Header[i]) return false; return true; }
    public static byte[] Decrypt(byte[] f) {
        if (!IsPc(f)) throw new InvalidDataException("not a PC save file");
        int p = Header.Length, len = 0, shift = 0; byte b;
        do { if (p >= f.Length || shift > 28) throw new InvalidDataException("bad length"); b = f[p++]; len |= (b & 0x7F) << shift; shift += 7; } while ((b & 0x80) != 0);
        if (len < 0 || p + len >= f.Length || f[p + len] != 0x0B) throw new InvalidDataException("missing end record");
        byte[] enc = Convert.FromBase64String(Encoding.ASCII.GetString(f, p, len));
        using (var a = A()) return a.CreateDecryptor().TransformFinalBlock(enc, 0, enc.Length);
    }
    public static byte[] Encrypt(byte[] plain) {
        byte[] enc; using (var a = A()) enc = a.CreateEncryptor().TransformFinalBlock(plain, 0, plain.Length);
        byte[] s = Encoding.ASCII.GetBytes(Convert.ToBase64String(enc));
        var ms = new MemoryStream(); ms.Write(Header, 0, Header.Length);
        int len = s.Length; while (len >= 0x80) { ms.WriteByte((byte)(len | 0x80)); len >>= 7; } ms.WriteByte((byte)len);
        ms.Write(s, 0, s.Length); ms.WriteByte(0x0B); return ms.ToArray();
    }
}

// Save-file conversions. Switch: user*.dat = plain JSON; restore points = {"data":"base64(plain json)",...}.
// PC: user*.dat = Encrypt(json); restore points = Encrypt({"data":"base64(Encrypt(json))",...}).
static class Convert2 {
    static readonly Regex Data = new Regex("^\\{\"data\":\"([A-Za-z0-9+/=]*)\"");
    public static byte[] SwitchSaveToPc(byte[] plain) { CheckJson(plain); return Crypt.Encrypt(plain); }
    public static byte[] PcSaveToSwitch(byte[] pc) { var p = Crypt.Decrypt(pc); CheckJson(p); return p; }
    public static byte[] SwitchRestoreToPc(byte[] sw) {
        string outer = Utf8(sw); var m = Data.Match(outer); if (!m.Success) throw new InvalidDataException("restore point layout");
        byte[] inner = Convert.FromBase64String(m.Groups[1].Value); CheckJson(inner);
        string newOuter = outer.Substring(0, m.Groups[1].Index) + Convert.ToBase64String(Crypt.Encrypt(inner)) + outer.Substring(m.Groups[1].Index + m.Groups[1].Length);
        return Crypt.Encrypt(new UTF8Encoding(false).GetBytes(newOuter));
    }
    public static byte[] PcRestoreToSwitch(byte[] pc) {
        string outer = Utf8(Crypt.Decrypt(pc)); var m = Data.Match(outer); if (!m.Success) throw new InvalidDataException("restore point layout");
        byte[] inner = Crypt.Decrypt(Convert.FromBase64String(m.Groups[1].Value)); CheckJson(inner);
        string newOuter = outer.Substring(0, m.Groups[1].Index) + Convert.ToBase64String(inner) + outer.Substring(m.Groups[1].Index + m.Groups[1].Length);
        return new UTF8Encoding(false).GetBytes(newOuter);
    }
    public static string Utf8(byte[] b) { int o = (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) ? 3 : 0; return Encoding.UTF8.GetString(b, o, b.Length - o); }
    static void CheckJson(byte[] b) {
        string s = Utf8(b).TrimEnd();
        if (!(s.StartsWith("{") && s.EndsWith("}")) || (s.IndexOf("\"playerData\"", StringComparison.Ordinal) < 0 && s.IndexOf("\"saveGameData\"", StringComparison.Ordinal) < 0))
            throw new InvalidDataException("not a Silksong save");
    }
    // Hash = FNV-1a 64 of the save's plain JSON (the Switch app computes the same), so "same save" means identical data.
    public class Info { public double Pct, Hours; public string Version = "?", Area = ""; public ulong Hash; public int Masks, Rosaries, Shards; }
    public static ulong Fnv(byte[] b) { ulong h = 14695981039346656037UL; foreach (var x in b) { h ^= x; h *= 1099511628211UL; } return h; }
    // Exact play time: "28h 24m 13s".
    public static long Secs(double hours) { return (long)Math.Round(hours * 3600); }
    public static string Hm(double hours) { long t = Secs(hours); return string.Format(Inv, "{0}h {1:00}m {2:00}s", t / 3600, t / 60 % 60, t % 60); }
    // "45s older" / "3m 12s older" / "1h 05m 00s newer" / "same play time" for a difference in hours.
    public static string Delta(double d, out bool newer) {
        newer = false; long t = Math.Abs(Secs(d));
        if (t == 0) return "same play time";
        newer = d > 0;
        string amount = t < 60 ? t + "s" : t < 3600 ? string.Format(Inv, "{0}m {1:00}s", t / 60, t % 60) : string.Format(Inv, "{0}h {1:00}m {2:00}s", t / 3600, t / 60 % 60, t % 60);
        return amount + (d < 0 ? " older" : " newer");
    }
    public static Info Read(byte[] plain) {
        string s = Utf8(plain); var v = Str(s, "\"version\":\""); if (string.IsNullOrEmpty(v)) v = "?";
        var scene = Str(s, "\"respawnScene\":\"") ?? ""; var code = Str(s, "\"currentArea\":\"") ?? "";
        return new Info { Pct = Num(s, "\"completionPercentage\":"), Hours = Num(s, "\"playTime\":") / 3600, Version = v, Hash = Fnv(plain),
                          Masks = (int)Num(s, "\"maxHealth\":"), Rosaries = (int)Num(s, "\"geo\":"), Shards = (int)Num(s, "\"ShellShards\":"),
                          Area = Areas.Name(scene, code) };
    }
    public static string Summary(byte[] plain) { var i = Read(plain); return string.Format(Inv, "{0:0}%, {1} (v{2})", i.Pct, Hm(i.Hours), i.Version); }
    public static readonly IFormatProvider Inv = System.Globalization.CultureInfo.InvariantCulture;
    // Where a key's value starts. Looks at the player's own data first (depth 2, i.e. {"playerData":{ here }}), because
    // the same names also appear in nested records (e.g. a second "ShellShards" with another number).
    static int Find(string s, string key) {
        int depth = 0; bool str = false;
        for (int i = 0; i < s.Length; i++) {
            char c = s[i];
            if (str) { if (c == '\\') i++; else if (c == '"') str = false; continue; }
            if (c == '"') { if (depth == 2 && string.CompareOrdinal(s, i, key, 0, key.Length) == 0) return i + key.Length; str = true; }
            else if (c == '{' || c == '[') depth++; else if (c == '}' || c == ']') depth--;
        }
        int j = s.IndexOf(key, StringComparison.Ordinal); return j < 0 ? -1 : j + key.Length;
    }
    static string Str(string s, string key) {   // key like "\"version\":\""
        int i = Find(s, key); if (i < 0) return null; int e = s.IndexOf('"', i); return e < 0 ? null : s.Substring(i, e - i);
    }
    static double Num(string s, string key) {
        int i = Find(s, key); if (i < 0) return 0;
        var m = Regex.Match(s.Substring(i, Math.Min(40, s.Length - i)), "^-?[0-9.Ee+-]+");
        double d; return m.Success && double.TryParse(m.Value, System.Globalization.NumberStyles.Float, Inv, out d) ? d : 0;
    }
    // Compares "1.0.30000"-style versions; returns >0 if a is newer.
    public static int CompareVersion(string a, string b) {
        var x = (a ?? "").Split('.'); var y = (b ?? "").Split('.');
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++) {
            int p, q; int.TryParse(i < x.Length ? x[i] : "0", out p); int.TryParse(i < y.Length ? y[i] : "0", out q);
            if (p != q) return p.CompareTo(q);
        }
        return 0;
    }
}

// The game version a save says it was written by. The game refuses a save whose RevisionBreak is from a newer version
// ("update required"), so a save going to a Switch with an older game gets the stamp of the Switch's own saves.
// Only "version" and "RevisionBreak" values change; everything else stays byte for byte (Latin-1 maps bytes 1:1).
class Stamp {
    static readonly Encoding Bytes = Encoding.GetEncoding(28591);
    static readonly Regex Ver = new Regex("(?<=\"version\":\")[0-9.]+(?=\")"), Break = new Regex("(?<=\"RevisionBreak\":)[0-9]+"),
        Data = new Regex("(?<=^\\{\"data\":\")[A-Za-z0-9+/=]*(?=\")");
    public string Version; public int RevisionBreak;
    public static Stamp Of(byte[] userDat) {
        string s = Bytes.GetString(userDat); var v = Ver.Match(s); var b = Break.Match(s); int n;
        return v.Success && b.Success && int.TryParse(b.Value, out n) ? new Stamp { Version = v.Value, RevisionBreak = n } : null;
    }
    // The stamp to send with, or null when the Switch can load the save as it is. Takes the newest of the Switch's slots that
    // is older than the incoming save, because a slot synced earlier may already carry the PC's newer stamp.
    public static Stamp ForSwitch(IEnumerable<byte[]> incoming, IEnumerable<byte[]> onSwitch) {
        int newest = incoming.Select(Of).Where(x => x != null).Select(x => x.RevisionBreak).DefaultIfEmpty(0).Max();
        Stamp best = null;
        foreach (var x in onSwitch.Select(Of).Where(x => x != null && x.RevisionBreak < newest))
            if (best == null || Convert2.CompareVersion(x.Version, best.Version) > 0) best = x;
        return best;
    }
    string Lower(string s) {
        s = Ver.Replace(s, m => Convert2.CompareVersion(m.Value, Version) > 0 ? Version : m.Value);
        return Break.Replace(s, m => { int n; return int.TryParse(m.Value, out n) && n > RevisionBreak ? RevisionBreak.ToString(Convert2.Inv) : m.Value; });
    }
    // A Switch-format user*.dat or restore point (which holds a second copy of the save as base64).
    public byte[] Apply(byte[] file) {
        return Bytes.GetBytes(Data.Replace(Lower(Bytes.GetString(file)), m => Convert.ToBase64String(Bytes.GetBytes(Lower(Bytes.GetString(Convert.FromBase64String(m.Value)))))));
    }
}

// Where a save is: the region of its respawn scene (areas.txt, shared with the Switch app), else the
// save's currentArea code made readable ("BONE_FOREST" -> "Bone Forest").
static class Areas {
    static Dictionary<string, string> exact; static List<KeyValuePair<string, string>> prefixes;
    static void Load() {
        exact = new Dictionary<string, string>(StringComparer.Ordinal); prefixes = new List<KeyValuePair<string, string>>();
        var st = typeof(Areas).Assembly.GetManifestResourceStream("areas.txt"); if (st == null) return;
        using (var r = new StreamReader(st, Encoding.UTF8))
            for (string line; (line = r.ReadLine()) != null; ) {
                if (line.StartsWith("#") || !line.Contains("\t")) continue;
                var kv = line.Split('\t');
                if (kv[0].EndsWith("*")) prefixes.Add(new KeyValuePair<string, string>(kv[0].TrimEnd('*'), kv[1])); else exact[kv[0]] = kv[1];
            }
        prefixes = prefixes.OrderByDescending(p => p.Key.Length).ToList();
    }
    public static string Name(string scene, string code) {
        if (exact == null) Load();
        string r;
        if (scene != "" && exact.TryGetValue(scene, out r)) return r;
        foreach (var p in prefixes) if (scene.StartsWith(p.Key, StringComparison.Ordinal)) return p.Value;
        return string.Join(" ", code.Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries).Select(w => w.Substring(0, 1) + w.Substring(1).ToLowerInvariant()));
    }
}

// Achievement lists inside shared.dat. Switch: plain JSON pairs "HollowKnight.Achievement.X.IsAchieved"="1".
// PC: encrypted JSON pairs "X"="1" (the game's local record).
static class Achievements {
    const string Pre = "HollowKnight.Achievement.", Post = ".IsAchieved";
    static readonly Regex Pair = new Regex("\\{\"Key\":\"((?:[^\"\\\\]|\\\\.)*)\",\"Value\":\"((?:[^\"\\\\]|\\\\.)*)\"\\}");
    public static HashSet<string> FromSwitchShared(byte[] plain) {
        var r = new HashSet<string>();
        foreach (Match m in Pair.Matches(Convert2.Utf8(plain)))
            if (m.Groups[1].Value.StartsWith(Pre) && m.Groups[1].Value.EndsWith(Post) && m.Groups[2].Value == "1")
                r.Add(m.Groups[1].Value.Substring(Pre.Length, m.Groups[1].Value.Length - Pre.Length - Post.Length));
        return r;
    }
    public static HashSet<string> FromPcShared(byte[] enc, ICollection<string> known) {
        var r = new HashSet<string>();
        foreach (Match m in Pair.Matches(Convert2.Utf8(Crypt.Decrypt(enc))))
            if (m.Groups[2].Value == "1" && known.Contains(m.Groups[1].Value)) r.Add(m.Groups[1].Value);
        return r;
    }
    // Adds achievements to a Switch shared.dat, keeping every other byte as it was.
    public static byte[] AddToSwitchShared(byte[] plain, IEnumerable<string> add, out List<string> added) {
        string s = Convert2.Utf8(plain); var have = FromSwitchShared(plain); added = new List<string>();
        var sb = new StringBuilder();
        foreach (var a in add.Where(x => Regex.IsMatch(x, "^[A-Z0-9_]+$")).OrderBy(x => x)) {
            if (have.Contains(a) || s.Contains("\"" + Pre + a + Post + "\"")) continue;
            sb.Append(",{\"Key\":\"" + Pre + a + Post + "\",\"Value\":\"1\"}"); added.Add(a);
        }
        if (sb.Length == 0) return plain;
        int end = s.LastIndexOf(']'); if (end < 0) throw new InvalidDataException("shared.dat layout");
        string ins = sb.ToString(); if (s.Substring(0, end).TrimEnd().EndsWith("[")) ins = ins.Substring(1);
        return new UTF8Encoding(false).GetBytes(s.Substring(0, end) + ins + s.Substring(end));
    }
}

// Talks to Steam through Steam Achievement Manager's SAM.API.dll (Linux: the game's libsteam_api.so), in a
// child process so that Steam stops showing "playing Silksong" as soon as it exits.
static class SteamAch {
    public const long AppId = 1030300;
    public static List<string> SchemaNames() {
        var path = Path.Combine(Platform.SteamPath() ?? "", "appcache", "stats", "UserGameStatsSchema_" + AppId + ".bin");
        var names = new List<string>();
        int i = 0; Kv.Walk(File.ReadAllBytes(path), ref i, "", (k, v) => { if (k.EndsWith("/name") && k.Contains("/bits/") && v is string) names.Add((string)v); });
        return names;
    }
    public static int Run(string[] args) {  // child process
        try {
            var names = SchemaNames();
#if LINUX
            var client = SteamLinux.Open(AppId); int result;
            if (!client.RequestStats(names, out result)) { Console.WriteLine("ERROR Steam did not return your achievements (result " + result + ")"); return 2; }
#else
            var client = new SAM.API.Client();
            client.Initialize(AppId);
            var cb = client.CreateAndRegisterCallback<SAM.API.Callbacks.UserStatsReceived>();
            bool got = false; int result = 0;
            cb.OnRun += p => { got = true; result = p.Result; };
            client.SteamUserStats.RequestUserStats(client.SteamUser.GetSteamId());
            for (int t = 0; t < 150 && !got; t++) { client.RunCallbacks(false); Thread.Sleep(100); }
            if (!got || result != 1) { Console.WriteLine("ERROR Steam did not return your achievements (result " + result + ")"); return 2; }
#endif
            var unlocked = new HashSet<string>();
            foreach (var n in names) { bool a; if (client.SteamUserStats.GetAchievement(n, out a) && a) unlocked.Add(n); }
            if (args.Length > 1 && args[1] == "unlock") {
                var todo = args.Skip(2).Where(n => names.Contains(n) && !unlocked.Contains(n)).ToList();
                foreach (var n in todo) if (client.SteamUserStats.SetAchievement(n, true)) Console.WriteLine("NEW " + n);
                if (todo.Count > 0 && !client.SteamUserStats.StoreStats()) { Console.WriteLine("ERROR StoreStats failed"); return 3; }
                for (int t = 0; t < 10; t++) { client.RunCallbacks(false); Thread.Sleep(100); }
                foreach (var n in todo) unlocked.Add(n);
            }
            foreach (var n in unlocked.OrderBy(x => x)) Console.WriteLine("HAVE " + n);
            return 0;
        } catch (Exception e) { Console.WriteLine("ERROR " + e.Message.Replace('\n', ' ')); return 1; }
    }
    public static bool Call(IEnumerable<string> args, out HashSet<string> have, out List<string> fresh, out string error) {
        have = new HashSet<string>(); fresh = new List<string>(); error = null;
        if (!Platform.SteamRunning()) { error = "Steam is not running"; return false; }
        var psi = new ProcessStartInfo(Platform.ExePath, "--steam " + string.Join(" ", args)) {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, WorkingDirectory = Sync.AppDir };
        using (var p = Process.Start(psi)) {
            var read = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(60000)) { try { p.Kill(); } catch { } error = "Steam took too long to answer"; return false; }
            foreach (var line in read.Result.Split('\n').Select(l => l.Trim())) {
                if (line.StartsWith("HAVE ")) have.Add(line.Substring(5));
                else if (line.StartsWith("NEW ")) fresh.Add(line.Substring(4));
                else if (line.StartsWith("ERROR ")) error = line.Substring(6);
            }
            if (error == null && p.ExitCode != 0) error = "Steam helper exited with code " + p.ExitCode;
            return error == null;
        }
    }
}

static class Kv {  // Valve binary KeyValues reader
    public static void Walk(byte[] b, ref int i, string path, Action<string, object> f) {
        while (i < b.Length) {
            byte t = b[i++]; if (t == 8 || t == 11) return;
            int j = Array.IndexOf(b, (byte)0, i); string k = Encoding.UTF8.GetString(b, i, j - i); i = j + 1;
            string p = path + "/" + k;
            switch (t) {
                case 0: Walk(b, ref i, p, f); break;
                case 1: j = Array.IndexOf(b, (byte)0, i); f(p, Encoding.UTF8.GetString(b, i, j - i)); i = j + 1; break;
                case 2: case 4: case 6: f(p, BitConverter.ToInt32(b, i)); i += 4; break;
                case 3: f(p, BitConverter.ToSingle(b, i)); i += 4; break;
                case 7: case 10: f(p, BitConverter.ToUInt64(b, i)); i += 8; break;
                default: throw new InvalidDataException("kv type " + t);
            }
        }
    }
}

static class Archive {  // u32 count, then (u16 nameLen, name, u32 size, data)*
    public static Dictionary<string, byte[]> Read(byte[] b) {
        var d = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (b.Length < 4) throw new InvalidDataException("empty archive");
        int o = 4; uint n = BitConverter.ToUInt32(b, 0); if (n > 4096) throw new InvalidDataException("too many files");
        for (uint k = 0; k < n; k++) {
            int nl = BitConverter.ToUInt16(b, o); o += 2; string name = Encoding.UTF8.GetString(b, o, nl); o += nl;
            long sz = BitConverter.ToUInt32(b, o); o += 4; if (sz > b.Length - o) throw new InvalidDataException("truncated archive");
            var data = new byte[sz]; Buffer.BlockCopy(b, o, data, 0, (int)sz); o += (int)sz;
            if (name.Length == 0 || name.Contains("..") || name.StartsWith("/") || name.Contains("\\") || name.Contains(":")) throw new InvalidDataException("bad name " + name);
            d[name] = data;
        }
        return d;
    }
    public static byte[] Write(IEnumerable<KeyValuePair<string, byte[]>> files) {
        var ms = new MemoryStream(); var list = files.ToList(); var w = new BinaryWriter(ms);
        w.Write((uint)list.Count);
        foreach (var f in list) { var n = Encoding.UTF8.GetBytes(f.Key); w.Write((ushort)n.Length); w.Write(n); w.Write((uint)f.Value.Length); w.Write(f.Value); }
        return ms.ToArray();
    }
    public static Dictionary<string, byte[]> ReadDir(string dir) {
        var d = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            d[f.Substring(dir.Length).TrimStart('\\', '/').Replace('\\', '/')] = File.ReadAllBytes(f);
        return d;
    }
}

class SlotInfo { public int Slot; public Convert2.Info Info; public DateTime Saved; }

static class Sync {
    public static readonly Regex UserFile = new Regex("^user([1-4])\\.dat$"), RestoreFile = new Regex("^Restore_Points([1-4])/[^/]+\\.dat$");
    public static readonly string AppDir = Path.GetDirectoryName(Platform.ExePath);
    // Where backups and the log go: next to SilkSync.exe when that folder is writable, else %LOCALAPPDATA%\SilkSync
    // (Linux: ~/.local/share/SilkSync).
    public static string Root = PickDataDir();
    static string PickDataDir() {
        try { var t = Path.Combine(AppDir, ".silksync-write-test"); File.WriteAllText(t, ""); File.Delete(t); return AppDir; }
        catch { var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SilkSync"); Directory.CreateDirectory(d); return d; }
    }
    public static string BackupRoot { get { return Path.Combine(Root, "backups"); } }
    const int KeepBackups = 30;
    public static string BackupDir(string tag) {
        string d; var t = DateTime.Now;
        while (Directory.Exists(d = Path.Combine(BackupRoot, t.ToString("yyyy-MM-dd_HH-mm-ss", Convert2.Inv) + " " + tag))) t = t.AddSeconds(1);   // never into an existing one
        Directory.CreateDirectory(d); return d;
    }
    public static void PruneBackups() {
        try {
            var dirs = Backups.Folders().OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal).ToList();
            foreach (var d in dirs.Take(Math.Max(0, dirs.Count - KeepBackups))) Directory.Delete(d, true);
        } catch { }
    }
    // The save folder (<base>\<steam id>) whose user*.dat was written last, across every place the game may keep it.
    public static string FindPcSaveDir() {
        return Platform.SaveOverride() ?? Platform.SaveBases().Where(b => Directory.Exists(b)).SelectMany(b => Directory.GetDirectories(b)).Where(d => Regex.IsMatch(Path.GetFileName(d), "^[0-9]+$"))
            .OrderByDescending(d => Directory.GetFiles(d, "user*.dat").Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(DateTime.MinValue).Max()).FirstOrDefault();
    }
    public static bool GameRunning() { return Platform.GameRunning(); }
    public static bool SteamRunning() { return Platform.SteamRunning(); }
    static void CopyTree(string from, string to) {
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) {
            var t = Path.Combine(to, f.Substring(from.Length).TrimStart('\\', '/')); Directory.CreateDirectory(Path.GetDirectoryName(t)); File.Copy(f, t, true);
        }
    }
    static void Save(Dictionary<string, byte[]> files, string dir) {
        foreach (var f in files) { var p = Path.Combine(dir, f.Key.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(p)); File.WriteAllBytes(p, f.Value); }
    }
    static void WriteAtomic(string path, byte[] data) {  // never leaves a half-written save behind
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var tmp = path + ".silksync-tmp";
        try { File.WriteAllBytes(tmp, data); if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path); }
        catch { try { File.Delete(tmp); } catch { } throw; }
    }
    // Makes a new backup folder and fills it. One that could not be completed (a full disk) is removed again.
    static string Backup(string tag, Action<string> fill) {
        var bak = BackupDir(tag);
        try { fill(bak); } catch { try { Directory.Delete(bak, true); } catch { } throw; }
        PruneBackups(); return bak;
    }
    static string Join(IList<string> x) { return x.Count < 2 ? string.Concat(x) : string.Join(", ", x.Take(x.Count - 1)) + " and " + x[x.Count - 1]; }
    // "PC slot 1 is now 47%, 28h 24m 13s (v1.1.33182)." or, short enough for the Switch's screen, "PC slots 1, 3 and 4 were replaced."
    static string SlotsNow(string where, List<string> slots, Func<string, byte[]> plain) {
        return slots.Count == 1 ? string.Format("{0} slot {1} is now {2}.\n", where, slots[0], Convert2.Summary(plain(slots[0]))) : where + " slots " + Join(slots) + " were replaced.\n";
    }
    static string Names(List<string> n) { return n.Count == 0 ? "" : " (" + string.Join(", ", n.Take(4)) + (n.Count > 4 ? " and " + (n.Count - 4) + " more" : "") + ")"; }

    public static List<SlotInfo> PcSlots(string dir) {
        var r = new List<SlotInfo>(); if (dir == null) return r;
        for (int s = 1; s <= 4; s++) {
            var f = Path.Combine(dir, "user" + s + ".dat"); if (!File.Exists(f)) continue;
            try { r.Add(new SlotInfo { Slot = s, Info = Convert2.Read(Crypt.Decrypt(File.ReadAllBytes(f))), Saved = File.GetLastWriteTime(f) }); } catch { }
        }
        return r;
    }
    public static string Hello() {
        var sb = new StringBuilder();
        sb.Append("name=" + Environment.MachineName + "\n");
        foreach (var s in PcSlots(FindPcSaveDir()))
            sb.AppendFormat(Convert2.Inv, "slot={0}|{1:0}|{2:0.00000}|{3}|{4:yyyy-MM-dd HH:mm}|{5}|{6:x16}|{7}|{8}|{9}\n", s.Slot, s.Info.Pct, s.Info.Hours, s.Info.Version, s.Saved, Clean(s.Info.Area), s.Info.Hash, s.Info.Masks, s.Info.Rosaries, s.Info.Shards);
        if (GameRunning()) sb.Append("warn=Silksong is running on the PC. Close it before syncing.\n");
        else if (!SteamRunning()) sb.Append("warn=Steam is not running on the PC, so achievements will not sync.\n");
        return sb.ToString();
    }
    public static string Clean(string t) { return (t ?? "").Replace("|", "/").Replace("\t", " ").Replace("\n", " ").Replace(";", ","); }
    // Only when the game may refuse the save: its RevisionBreak is newer (saves without one: a newer version number).
    static string VersionNote(string what, byte[] incoming, byte[] existing) {
        var a = Stamp.Of(incoming); var b = Stamp.Of(existing); string va = Convert2.Read(incoming).Version, vb = Convert2.Read(existing).Version;
        return (a != null && b != null ? a.RevisionBreak > b.RevisionBreak : Convert2.CompareVersion(va, vb) > 0)
            ? string.Format("Note: the {0} save is from a newer game version (v{1}) than before (v{2}). Update the game if it won't load.\n", what, va, vb) : "";
    }

    // Switch -> PC. Returns a message for the Switch screen. (Push and PullFrom run one at a time: the window can restore a
    // backup while the Switch is syncing.)
    [MethodImpl(MethodImplOptions.Synchronized)]
    public static string Push(Dictionary<string, byte[]> sw, string pcDir, bool steam, Action<string> log,
                              string tag = "PC save before Switch import", bool keepIncoming = true) {
        if (pcDir == null) throw new Exception("No Silksong save folder on this PC. Start the game on Steam once.");
        if (GameRunning()) throw new Exception("Silksong is running on the PC. Close it and try again.");
        var slots = sw.Keys.Select(k => UserFile.Match(k)).Where(m => m.Success).Select(m => m.Groups[1].Value).OrderBy(x => x).ToList();
        if (slots.Count == 0) throw new Exception("The Switch save has no user1-4.dat.");
        var outFiles = new Dictionary<string, byte[]>();  // convert everything first; nothing is written if any file fails
        foreach (var kv in sw) {
            if (UserFile.IsMatch(kv.Key)) outFiles[kv.Key] = Convert2.SwitchSaveToPc(kv.Value);
            else if (RestoreFile.IsMatch(kv.Key)) outFiles[kv.Key] = Convert2.SwitchRestoreToPc(kv.Value);
        }
        foreach (var kv in outFiles)
            if (!(UserFile.IsMatch(kv.Key) ? Convert2.PcSaveToSwitch(kv.Value) : Convert2.PcRestoreToSwitch(kv.Value)).SequenceEqual(sw[kv.Key]))
                throw new Exception("Conversion check failed for " + kv.Key + "; nothing was changed.");
        var msg = new StringBuilder(SlotsNow("PC", slots, s => sw["user" + s + ".dat"])); string note = "";
        foreach (var s in slots) {
            var old = Path.Combine(pcDir, "user" + s + ".dat");
            if (note == "" && File.Exists(old)) try { note = VersionNote("Switch", sw["user" + s + ".dat"], Crypt.Decrypt(File.ReadAllBytes(old))); } catch { }
        }
        msg.Append(note);
        var bak = Backup(tag, d => { CopyTree(pcDir, Path.Combine(d, "pc")); if (keepIncoming) Save(sw, Path.Combine(d, "from switch")); });
        log("PC save backed up to " + bak);
        var touched = new List<string>();
        try { Apply(outFiles, slots, pcDir, touched); }
        catch (Exception e) {
            int bad = PutBack(touched, Path.Combine(bak, "pc"), pcDir);
            throw new Exception("Could not write the PC save (" + e.Message.Trim() + ") " + (bad == 0 ? "The original save was put back." : bad + " file(s) could not be put back; the original save is in " + bak));
        }
        if (steam && sw.ContainsKey("shared.dat")) {
            var want = Achievements.FromSwitchShared(sw["shared.dat"]);
            HashSet<string> have; List<string> fresh; string err;
            if (SteamAch.Call(new[] { "unlock" }.Concat(want), out have, out fresh, out err))
                msg.AppendFormat("Steam achievements: {0} new{1}, {2} total.\n", fresh.Count, Names(fresh), have.Count);
            else msg.Append("Steam achievements skipped: " + err + ".\n");
        }
        msg.Append("If Steam asks about a cloud conflict, choose the LOCAL save.");
        return msg.ToString();
    }

    static string Local(string dir, string name) { return Path.Combine(dir, name.Replace('/', Path.DirectorySeparatorChar)); }
    // Writes the converted save and checks every file; touched = what was changed so far.
    static void Apply(Dictionary<string, byte[]> files, List<string> slots, string pcDir, List<string> touched) {
        foreach (var kv in files) { WriteAtomic(Local(pcDir, kv.Key), kv.Value); touched.Add(kv.Key); }
        foreach (var kv in files) if (!File.ReadAllBytes(Local(pcDir, kv.Key)).SequenceEqual(kv.Value)) throw new Exception("Write check failed for " + kv.Key + ".");
        foreach (var s in slots) {  // restore points of synced slots are replaced as a set
            var rp = Path.Combine(pcDir, "Restore_Points" + s); if (!Directory.Exists(rp)) continue;
            foreach (var f in Directory.GetFiles(rp, "*.dat")) {
                var name = "Restore_Points" + s + "/" + Path.GetFileName(f); if (files.ContainsKey(name)) continue;
                File.Delete(f); touched.Add(name);
            }
        }
    }
    static int PutBack(List<string> touched, string from, string pcDir) {
        int bad = 0;
        foreach (var name in touched)
            try { if (File.Exists(Local(from, name))) File.Copy(Local(from, name), Local(pcDir, name), true); else File.Delete(Local(pcDir, name)); } catch { bad++; }
        return bad;
    }

    // The PC save in Switch format; every file is checked to re-encrypt to the PC original.
    public static Dictionary<string, byte[]> PcAsSwitch(string pcDir) {
        var src = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (int s = 1; s <= 4; s++) {
            var f = Path.Combine(pcDir, "user" + s + ".dat"); if (!File.Exists(f)) continue;
            src["user" + s + ".dat"] = Convert2.PcSaveToSwitch(File.ReadAllBytes(f));
            var rp = Path.Combine(pcDir, "Restore_Points" + s);
            if (Directory.Exists(rp)) foreach (var r in Directory.GetFiles(rp, "*.dat"))
                src["Restore_Points" + s + "/" + Path.GetFileName(r)] = Convert2.PcRestoreToSwitch(File.ReadAllBytes(r));
        }
        foreach (var kv in src)
            if (!(UserFile.IsMatch(kv.Key) ? Convert2.SwitchSaveToPc(kv.Value) : Convert2.SwitchRestoreToPc(kv.Value))
                    .SequenceEqual(File.ReadAllBytes(Path.Combine(pcDir, kv.Key.Replace('/', Path.DirectorySeparatorChar)))))
                throw new Exception("Conversion check failed for " + kv.Key);
        return src;
    }
    // PC -> Switch. sw = the Switch's current save. Returns the archive the Switch should apply.
    public static Dictionary<string, byte[]> Pull(Dictionary<string, byte[]> sw, string pcDir, bool steam, Action<string> log) {
        if (pcDir == null) throw new Exception("No Silksong save on this PC.");
        if (steam && GameRunning()) throw new Exception("Silksong is running on the PC. Close it first so the save is complete.");
        return PullFrom(sw, PcAsSwitch(pcDir), pcDir, steam, log, "");
    }
    // Builds what the Switch applies from src (Switch-format user*.dat + restore points): the slots in src
    // replace the Switch's, their restore points are replaced as a set, and achievements are only ever added.
    [MethodImpl(MethodImplOptions.Synchronized)]
    public static Dictionary<string, byte[]> PullFrom(Dictionary<string, byte[]> sw, Dictionary<string, byte[]> src, string pcDir, bool steam, Action<string> log, string note) {
        var outFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal); var del = new List<string>(); var msg = new StringBuilder(note);
        var slots = src.Keys.Select(k => UserFile.Match(k)).Where(m => m.Success).Select(m => m.Groups[1].Value).OrderBy(x => x).ToList();
        if (slots.Count == 0) throw new Exception("No save slots to send.");
        foreach (var kv in src) {
            var m = RestoreFile.Match(kv.Key);
            if (UserFile.IsMatch(kv.Key) || (m.Success && slots.Contains(m.Groups[1].Value))) outFiles[kv.Key] = kv.Value;
        }
        var stamp = Stamp.ForSwitch(outFiles.Where(f => UserFile.IsMatch(f.Key)).Select(f => f.Value), sw.Where(f => UserFile.IsMatch(f.Key)).Select(f => f.Value));
        if (stamp != null) {
            foreach (var k in outFiles.Keys.ToList()) outFiles[k] = stamp.Apply(outFiles[k]);
            msg.AppendFormat("The PC's game is newer, so the save was marked as v{0} for the Switch.\n", stamp.Version);
        }
        msg.Append(SlotsNow("Switch", slots, s => outFiles["user" + s + ".dat"])); string newer = "";
        foreach (var s in slots) {
            foreach (var k in sw.Keys.Where(k => k.StartsWith("Restore_Points" + s + "/") && !outFiles.ContainsKey(k))) del.Add(k);
            byte[] old; if (newer == "" && sw.TryGetValue("user" + s + ".dat", out old)) try { newer = VersionNote("PC", outFiles["user" + s + ".dat"], old); } catch { }
        }
        msg.Append(newer);
        if (sw.ContainsKey("shared.dat")) {  // achievements: Steam + PC local record -> Switch list
            var known = SafeSchema(); var want = new HashSet<string>();
            var pcShared = pcDir == null ? null : Path.Combine(pcDir, "shared.dat");
            if (pcShared != null && File.Exists(pcShared) && known.Count > 0) try { want.UnionWith(Achievements.FromPcShared(File.ReadAllBytes(pcShared), known)); } catch { }
            if (steam) {
                HashSet<string> have; List<string> fresh; string err;
                if (SteamAch.Call(new[] { "list" }, out have, out fresh, out err)) want.UnionWith(have);
                else msg.Append("(Steam not checked: " + err + ")\n");
            }
            List<string> added; var ns = Achievements.AddToSwitchShared(sw["shared.dat"], want, out added);
            if (added.Count > 0) outFiles["shared.dat"] = ns;
            msg.AppendFormat("Switch achievements: {0} added{1}.\n", added.Count, Names(added));
        }
        var bak = Backup("Switch save before PC import", d => { Save(sw, Path.Combine(d, "switch (before)")); Save(outFiles, Path.Combine(d, "sent to switch")); });
        log("Switch save backed up to " + bak);
        var result = outFiles.ToList();
        if (del.Count > 0) result.Add(new KeyValuePair<string, byte[]>("__delete__", Encoding.UTF8.GetBytes(string.Join("\n", del))));
        result.Add(new KeyValuePair<string, byte[]>("__message__", Encoding.UTF8.GetBytes(msg.ToString().TrimEnd())));
        return result.ToDictionary(k => k.Key, k => k.Value);
    }
    static HashSet<string> SafeSchema() { try { return new HashSet<string>(SteamAch.SchemaNames()); } catch { return new HashSet<string>(); } }
}

// Saved copies in the backups folder. A "snapshot" is one save inside a backup folder:
//   <folder>/pc              the PC save (PC format) as it was before something replaced it
//   <folder>/from switch     the Switch save the PC received
//   <folder>/switch (before) the Switch save as it was before the PC replaced it
class Snap {
    public string Id, When, Kind, Label; public List<Tuple<int, Convert2.Info>> Slots = new List<Tuple<int, Convert2.Info>>();
    // The slot a row shows: the first one that differs from the PC save now, so that "Same as ..." is only said when
    // every slot is the same. Otherwise the first slot.
    public Tuple<int, Convert2.Info> Shown(List<SlotInfo> now) {
        return Slots.FirstOrDefault(t => !now.Any(x => x.Slot == t.Item1 && x.Info.Hash == t.Item2.Hash)) ?? Slots[0];
    }
    public string Summary(Tuple<int, Convert2.Info> t) {
        var rest = Slots.Where(x => x.Item1 != t.Item1).Select(x => x.Item1.ToString()).ToList();
        return string.Format(Convert2.Inv, "Slot {0}:  {1:0}%  \u00B7  {2}", t.Item1, t.Item2.Pct, Convert2.Hm(t.Item2.Hours)) + (rest.Count == 0 ? "" : "  (+ slot" + (rest.Count > 1 ? "s " : " ") + string.Join(", ", rest) + ")");
    }
    public static string Compare(Tuple<int, Convert2.Info> t, List<SlotInfo> now, out bool newer) {
        newer = false; var cur = now.FirstOrDefault(x => x.Slot == t.Item1);
        if (cur == null) return "This PC has no slot " + t.Item1 + " now";
        if (t.Item2.Hash == cur.Info.Hash) return "Same as your PC save now";
        string delta = Convert2.Delta(t.Item2.Hours - cur.Info.Hours, out newer);
        return delta == "same play time" ? "Different from your PC save now (same play time)" : delta + " than your PC save now";
    }
}
static class Backups {
    static readonly string[][] Subs = { new[] { "pc", "pc", "" }, new[] { "from switch", "switch", "The Switch save that was sent to this PC" },
                                        new[] { "switch (before)", "switch", "Taken just before the PC's save replaced it" } };
    public static List<Snap> List() {
        var r = new List<Snap>();
        if (!Directory.Exists(Sync.BackupRoot)) return r;
        foreach (var dir in Folders().OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)) {
            string name = Path.GetFileName(dir); DateTime t;
            if (name.Length < 20 || !DateTime.TryParseExact(name.Substring(0, 19), "yyyy-MM-dd_HH-mm-ss", Convert2.Inv, System.Globalization.DateTimeStyles.None, out t)) continue;
            string tag = name.Substring(20);
            foreach (var sub in Subs) {
                var path = Path.Combine(dir, sub[0]); if (!Directory.Exists(path)) continue;
                var snap = new Snap { Id = name + "/" + sub[0], When = t.ToString("yyyy-MM-dd HH:mm"), Kind = sub[1],
                    Label = sub[0] != "pc" ? sub[2] : tag.EndsWith("restoring a backup") ? "Taken just before a backup was restored" : "Taken just before the Switch's save replaced it" };
                for (int s = 1; s <= 4; s++) {
                    var f = Path.Combine(path, "user" + s + ".dat"); if (!File.Exists(f)) continue;
                    try { var b = File.ReadAllBytes(f); snap.Slots.Add(Tuple.Create(s, Convert2.Read(sub[1] == "pc" ? Crypt.Decrypt(b) : b))); } catch { }
                }
                if (snap.Slots.Count > 0) r.Add(snap);
            }
        }
        return r;
    }
    // A snapshot in Switch format (user*.dat, restore points, and shared.dat for Switch saves).
    public static Dictionary<string, byte[]> Load(string id) {
        var parts = (id ?? "").Split('/');
        if (parts.Length != 2 || parts[0].Length < 20 || parts[0].IndexOfAny(new[] { '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0 || parts[0].Contains("..")
            || !Subs.Any(x => x[0] == parts[1])) throw new Exception("Unknown backup.");
        var path = Path.Combine(Sync.BackupRoot, parts[0], parts[1]);
        if (!Directory.Exists(path)) throw new Exception("That backup no longer exists.");
        var files = Archive.ReadDir(path); var d = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var kv in files) {
            bool user = Sync.UserFile.IsMatch(kv.Key), rp = Sync.RestoreFile.IsMatch(kv.Key);
            if (parts[1] == "pc") { if (user) d[kv.Key] = Convert2.PcSaveToSwitch(kv.Value); else if (rp) d[kv.Key] = Convert2.PcRestoreToSwitch(kv.Value); }
            else if (user || rp || kv.Key == "shared.dat") d[kv.Key] = kv.Value;
        }
        if (!d.Keys.Any(k => Sync.UserFile.IsMatch(k))) throw new Exception("That backup has no save slots.");
        return d;
    }
    public static string RestoreToPc(string id, Action<string> log, string pcDir = null) {
        var src = Load(id);
        var m = Sync.Push(src, pcDir ?? Sync.FindPcSaveDir(), false, log, "PC save before restoring a backup", false);
        log("Restored backup " + id + " to the PC. " + m);
        return "Backup restored on the PC.\n" + m;
    }
    public static string WhenOf(string id) {
        DateTime t; return id != null && id.Length >= 19 && DateTime.TryParseExact(id.Substring(0, 19), "yyyy-MM-dd_HH-mm-ss", Convert2.Inv, System.Globalization.DateTimeStyles.None, out t) ? t.ToString("yyyy-MM-dd HH:mm") : id;
    }
    // Our own backup folders start with "yyyy-MM-dd_HH-mm-ss "; anything else in there belongs to the user and is left alone.
    public static string[] Folders() {
        return Directory.Exists(Sync.BackupRoot) ? Directory.GetDirectories(Sync.BackupRoot).Where(d => Regex.IsMatch(Path.GetFileName(d), "^[0-9]{4}-[0-9]{2}-[0-9]{2}_[0-9]{2}-[0-9]{2}-[0-9]{2} .")).ToArray() : new string[0];
    }
    public static int ClearToRecycleBin() {
        int n = 0;
        foreach (var d in Folders()) {
#if LINUX
            Platform.Trash(d);
#else
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(d, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
#endif
            n++;
        }
        return n;
    }
}

class Server {
    public const int Port = 47810; const uint Magic = 0x59534B53;
    readonly Action<string, bool> notify; readonly Action<string> log; readonly Action<string> state;
    public Server(Action<string, bool> notify, Action<string> log, Action<string> state) { this.notify = notify; this.log = log; this.state = state; }
    // Only answer devices on the local network (home LAN ranges).
    static bool IsLocal(IPAddress a) {
        if (IPAddress.IsLoopback(a)) return true;
        var b = a.GetAddressBytes(); if (b.Length != 4) return false;
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }
    public void Start() {
        var tcp = new TcpListener(IPAddress.Any, Port); tcp.Start();
        new Thread(() => {
            while (true) {
                try { using (var c = tcp.AcceptTcpClient()) { if (IsLocal(((IPEndPoint)c.Client.RemoteEndPoint).Address)) Handle(c); } }
                catch (Exception e) { log("connection error: " + e.Message); state(null); }
            }
        }) { IsBackground = true }.Start();
        var udp = new UdpClient(Port);
        new Thread(() => {
            while (true) {
                try {
                    var from = new IPEndPoint(IPAddress.Any, 0); var d = udp.Receive(ref from);
                    if (IsLocal(from.Address) && Encoding.ASCII.GetString(d) == "SKSY?") { var r = Encoding.UTF8.GetBytes("SKSY!" + Environment.MachineName); udp.Send(r, r.Length, from); }
                } catch { }
            }
        }) { IsBackground = true }.Start();
    }
    static byte[] ReadN(Stream s, int n) { var b = new byte[n]; int o = 0; while (o < n) { int r = s.Read(b, o, n - o); if (r <= 0) throw new EndOfStreamException(); o += r; } return b; }
    static void Reply(Stream s, uint status, byte[] p) {
        var h = new byte[12]; BitConverter.GetBytes(Magic).CopyTo(h, 0); BitConverter.GetBytes(status).CopyTo(h, 4); BitConverter.GetBytes((uint)p.Length).CopyTo(h, 8);
        s.Write(h, 0, 12); s.Write(p, 0, p.Length); s.Flush();
    }
    // The save on the PC has already been changed when this is sent, so a Switch that went away is not a failed sync.
    void Answer(Stream s, string m) {
        try { Reply(s, 0, Encoding.UTF8.GetBytes(m)); } catch (Exception e) { log("The Switch stopped listening before it got the result (" + e.Message.Trim() + "). The save on the PC is fine."); }
    }
    void Handle(TcpClient c) {
        // One connection is served at a time, so one that sends nothing must not hold up the others for long.
        c.ReceiveTimeout = 5000; c.SendTimeout = 120000; var s = c.GetStream();
        byte[] h; try { h = ReadN(s, 12); } catch (IOException) { return; }   // only a check whether the port is open
        c.ReceiveTimeout = 30000; if (BitConverter.ToUInt32(h, 0) != Magic) return;
        uint cmd = BitConverter.ToUInt32(h, 4); long len = BitConverter.ToUInt32(h, 8);
        if (len > 64 * 1024 * 1024) return;
        var payload = ReadN(s, (int)len); string who = ((IPEndPoint)c.Client.RemoteEndPoint).Address.ToString();
        try {
            if (cmd == 1) { state("Switch " + who + " connected"); Reply(s, 0, Encoding.UTF8.GetBytes(Sync.Hello())); return; }
            if (cmd == 4) {  // list PC backups: id \t when \t kind \t label \t slot|pct|hours|version|area|hash|masks|rosaries|shards;...
                var sb = new StringBuilder();
                foreach (var b in Backups.List())
                    sb.Append(b.Id + "\t" + b.When + "\t" + b.Kind + "\t" + b.Label + "\t" + string.Join(";", b.Slots.Select(t =>
                        string.Format(Convert2.Inv, "{0}|{1:0}|{2:0.00000}|{3}|{4}|{5:x16}|{6}|{7}|{8}", t.Item1, t.Item2.Pct, t.Item2.Hours, t.Item2.Version, Sync.Clean(t.Item2.Area), t.Item2.Hash, t.Item2.Masks, t.Item2.Rosaries, t.Item2.Shards))) + "\n");
                Reply(s, 0, Encoding.UTF8.GetBytes(sb.ToString())); return;
            }
            if (cmd == 6) {  // restore a PC backup onto the PC
                string id = Encoding.UTF8.GetString(payload);
                state("Restoring a backup on the PC..."); var m = Backups.RestoreToPc(id, log);
                notify(m, false); Answer(s, m); state("Last: backup restored on the PC at " + DateTime.Now.ToString("HH:mm")); return;
            }
            string snapId = null;
            if (cmd == 5) {  // payload: u16 idLen, id, then the Switch's current save
                int il = BitConverter.ToUInt16(payload, 0); snapId = Encoding.UTF8.GetString(payload, 2, il);
                payload = payload.Skip(2 + il).ToArray();
            }
            var sw = Archive.Read(payload);
            if (cmd == 2) {
                state("Receiving the Switch save..."); log("Switch " + who + " sent its save (" + sw.Count + " files)");
                var m = Sync.Push(sw, Sync.FindPcSaveDir(), true, log);
                log("Switch \u2192 PC done. " + m); notify("Switch save applied on the PC.\n" + m, false); Answer(s, m);
                state("Last sync: Switch \u2192 PC at " + DateTime.Now.ToString("HH:mm"));
            } else if (cmd == 3 || cmd == 5) {
                state("Sending the PC save..."); log("Switch " + who + (cmd == 3 ? " asked for the PC save" : " asked for backup " + snapId));
                var o = cmd == 3 ? Sync.Pull(sw, Sync.FindPcSaveDir(), true, log)
                                 : Sync.PullFrom(sw, Backups.Load(snapId), Sync.FindPcSaveDir(), true, log, "Restored the PC backup from " + Backups.WhenOf(snapId) + ".\n");
                var m = Encoding.UTF8.GetString(o["__message__"]);
                Reply(s, 0, Archive.Write(o)); log("PC \u2192 Switch done. " + m); notify("PC save sent to the Switch.\n" + m, false);
                state("Last sync: PC \u2192 Switch at " + DateTime.Now.ToString("HH:mm"));
            } else Reply(s, 1, Encoding.UTF8.GetBytes("unknown command"));
        } catch (Exception e) {
            log("FAILED: " + e.Message); notify("Sync failed: " + e.Message, true); state("Last sync failed: " + e.Message);
            try { Reply(s, 1, Encoding.UTF8.GetBytes(e.Message)); } catch { }
        }
    }
}

// ================================================================ window (Linux: pc/linux/*.cs)
#if !LINUX
static class Theme {
    public static readonly Color Bone = Color.FromArgb(237, 227, 209), Dim = Color.FromArgb(170, 160, 146), Crimson = Color.FromArgb(196, 40, 58),
        Panel = Color.FromArgb(205, 18, 7, 10), Deep = Color.FromArgb(14, 7, 9), Button = Color.FromArgb(44, 16, 22);
    // Cinzel and EB Garamond (SIL Open Font License) are embedded so the window looks the same on every PC.
    static readonly PrivateFontCollection embedded = LoadEmbedded();
    static PrivateFontCollection LoadEmbedded() {
        var c = new PrivateFontCollection();
        foreach (var n in new[] { "Cinzel.ttf", "EBGaramond.ttf" }) {
            var st = typeof(Theme).Assembly.GetManifestResourceStream(n); if (st == null) continue;
            var b = new byte[st.Length]; st.Read(b, 0, b.Length);
            var mem = Marshal.AllocCoTaskMem(b.Length); Marshal.Copy(b, 0, mem, b.Length); c.AddMemoryFont(mem, b.Length);   // kept for the app's lifetime
        }
        return c;
    }
    public static Font F(string fam, float pt, FontStyle st = FontStyle.Regular, string fb = "Georgia") {
        var f = embedded.Families.FirstOrDefault(x => x.Name == fam);
        return f != null ? new Font(f, pt, st) : new Font(FontFamily.Families.Any(x => x.Name == fam) ? fam : fb, pt, st);
    }
    public static readonly Font Title = F("Cinzel", 26), Head = F("Cinzel", 11.5f), Big = F("EB Garamond", 25),
        Body = F("Segoe UI", 10.5f), Small = F("Segoe UI", 9), Bold = F("Segoe UI Semibold", 10.5f, FontStyle.Regular, "Segoe UI");
    public static GraphicsPath Round(RectangleF r, float rad) {
        var p = new GraphicsPath(); float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p;
    }
    static readonly Image icoMask = Res("ico_mask.png"), icoRosary = Res("ico_rosary.png"), icoShard = Res("ico_shard.png");
    // "[mask] 6   [rosary] 40   [shard] 17"; returns the x where it ends.
    public static float DrawStats(Graphics g, Convert2.Info inf, float x, float y) {
        foreach (var st in new[] { Tuple.Create(icoMask, inf.Masks), Tuple.Create(icoRosary, inf.Rosaries), Tuple.Create(icoShard, inf.Shards) }) {
            if (st.Item1 != null) g.DrawImage(st.Item1, x, y + 1, 17, 17);
            string v = st.Item2.ToString("N0", Convert2.Inv); g.DrawString(v, Small, new SolidBrush(Bone), x + 20, y);
            x += 20 + g.MeasureString(v, Small).Width + 16;
        }
        return x - 16;
    }
    public static Image Res(string name) { var s = typeof(Theme).Assembly.GetManifestResourceStream(name); return s == null ? null : Image.FromStream(s); }
}

// A flat themed button that never draws the thicker "focused/default" border.
class FlatBtn : Button {
    public FlatBtn(string text, int w, int h) {
        Text = text; Width = w; Height = h; FlatStyle = FlatStyle.Flat; BackColor = Theme.Button; ForeColor = Theme.Bone; Font = Theme.Bold; Cursor = Cursors.Hand;
        FlatAppearance.BorderColor = Theme.Crimson; FlatAppearance.BorderSize = 1; FlatAppearance.MouseOverBackColor = Color.FromArgb(78, 20, 30);
        FlatAppearance.MouseDownBackColor = Color.FromArgb(100, 26, 38);
    }
    protected override bool ShowFocusCues { get { return false; } }
    public override void NotifyDefault(bool value) { base.NotifyDefault(false); }
}

class MainForm : Form {
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    readonly Image bg = Theme.Res("bg.png"), logo = Theme.Res("logo.png");
    public string Status = "Waiting for the Switch";
    public readonly List<string> Activity = new List<string>();
    List<SlotInfo> slots = new List<SlotInfo>();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 3000 };
    readonly CheckBox startup;
    public bool AllowClose;

    public MainForm() {
        Text = "SilkSync"; ClientSize = new Size(620, 700); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen; DoubleBuffered = true; BackColor = Theme.Deep; Font = Theme.Body;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        // bottom row: three equal buttons from the left edge of the cards, the checkbox ending at their right edge
        int x = 28; const int rowTop = 642, rowH = 36;
        foreach (var b in new[] { Tuple.Create("Backups", (Action)ShowBackups), Tuple.Create("Open log", (Action)OpenLog), Tuple.Create("Hide to tray", (Action)Hide) }) {
            var btn = new FlatBtn(b.Item1, 124, rowH) { Left = x, Top = rowTop, TabStop = false };
            var act = b.Item2; btn.Click += (o, e) => act(); Controls.Add(btn); x += 124 + 10;
        }
        startup = new CheckBox { Text = "Start with Windows", AutoSize = true, ForeColor = Theme.Bone, BackColor = Color.Transparent, Font = Theme.Body, Checked = Startup.Enabled, TabStop = false };
        var ps = startup.PreferredSize; startup.Left = 592 - ps.Width; startup.Top = rowTop + (rowH - ps.Height) / 2;
        startup.CheckedChanged += (o, e) => { try { Startup.Enabled = startup.Checked; } catch (Exception ex) { MessageBox.Show(ex.Message); } };
        Controls.Add(startup);
        timer.Tick += (o, e) => RefreshSlots(); timer.Start(); RefreshSlots();
    }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); int on = 1; try { DwmSetWindowAttribute(Handle, 20, ref on, 4); } catch { } }
    protected override void OnFormClosing(FormClosingEventArgs e) { if (!AllowClose && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } base.OnFormClosing(e); }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (Visible) RefreshSlots(); }
    bool gameRunning, steamRunning = true;
    void RefreshSlots() {
        if (!Visible) return;
        try { slots = Sync.PcSlots(Sync.FindPcSaveDir()); } catch { }
        gameRunning = Sync.GameRunning(); steamRunning = Sync.SteamRunning(); Invalidate();
    }
    public void SetStatus(string s) { if (s != null) Status = s; RefreshSlots(); }
    public void AddActivity(string line) { Activity.Insert(0, DateTime.Now.ToString("HH:mm  ") + line); if (Activity.Count > 40) Activity.RemoveAt(40); Invalidate(); }
    void ShowBackups() { using (var f = new BackupsForm(Icon)) f.ShowDialog(this); RefreshSlots(); }
    static void OpenLog() { if (File.Exists(Program.LogPath)) Process.Start("notepad.exe", Program.LogPath); }

    void Card(Graphics g, RectangleF r, string title) {
        using (var p = Theme.Round(r, 14)) { g.FillPath(new SolidBrush(Theme.Panel), p); g.DrawPath(new Pen(Color.FromArgb(60, Theme.Bone)), p); }
        g.DrawString(title, Theme.Head, new SolidBrush(Theme.Bone), r.X + 20, r.Y + 14);
        g.FillRectangle(new SolidBrush(Color.FromArgb(150, Theme.Crimson)), r.X + 20, r.Y + 44, r.Width - 40, 1);
    }
    protected override void OnPaint(PaintEventArgs e) {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        if (bg != null) g.DrawImage(bg, 0, 0, ClientSize.Width, ClientSize.Height); else g.Clear(Theme.Deep);
        if (logo != null) g.DrawImage(logo, 24, 20, 78, 78);
        var bone = new SolidBrush(Theme.Bone); var dim = new SolidBrush(Theme.Dim);
        g.DrawString("SILKSYNC", Theme.Title, bone, 108, 26);
        g.DrawString("Hollow Knight: Silksong  \u00B7  Switch \u2194 PC save sync", Theme.Body, dim, 112, 70);
        g.FillRectangle(new SolidBrush(Color.FromArgb(160, Theme.Crimson)), 28, 116, 564, 1); g.FillEllipse(new SolidBrush(Theme.Crimson), 306, 112.5f, 8, 8);

        // status
        Card(g, new RectangleF(28, 136, 564, 116), "STATUS");
        bool busy = Status.EndsWith("..."), failed = Status.StartsWith("Last sync failed");
        g.FillEllipse(new SolidBrush(failed ? Theme.Crimson : busy ? Color.FromArgb(240, 190, 90) : Color.FromArgb(120, 200, 140)), 48, 193, 10, 10);
        g.DrawString(Status, Theme.Bold, bone, new RectangleF(66, 186, 510, 22));
        g.DrawString("This PC: " + Program.LanIps() + "   \u00B7   port " + Server.Port, Theme.Small, dim, 66, 210);
        string warn = gameRunning ? "Silksong is running \u2014 close it before syncing." : !steamRunning ? "Steam is not running \u2014 achievements won't sync." : "";
        if (warn != "") g.DrawString(warn, Theme.Small, new SolidBrush(Color.FromArgb(255, 170, 170)), 66, 228);

        // PC save. Several slots get smaller rows, and a fourth one takes some room from the activity list.
        bool small = slots.Count > 1; int saveH = small ? Math.Max(168, 62 + 38 * slots.Count) : 168;
        Card(g, new RectangleF(28, 268, 564, saveH), "PC SAVE");
        float y = small ? 319 : 322;
        if (slots.Count == 0) g.DrawString("No Silksong save on this PC yet.", Theme.Body, dim, 48, y);
        foreach (var s in slots) {
            string pct = string.Format(Convert2.Inv, "{0:0}%", s.Info.Pct), area = s.Info.Area != "" ? "   \u00B7   " + s.Info.Area : ""; float y2 = y + (small ? 19 : 40);
            if (small && s != slots[0]) g.FillRectangle(new SolidBrush(Color.FromArgb(28, Theme.Bone)), 48, y - 2, 524, 1);
            g.DrawString("SLOT " + s.Slot, Theme.Small, dim, 48, y + (small ? 2 : 0));
            if (small) { g.DrawString(pct, Theme.Bold, bone, 48, y + 17); g.DrawString(Convert2.Hm(s.Info.Hours) + area, Theme.Bold, bone, 150, y); }
            else { g.DrawString(pct, Theme.Big, bone, 44, y + 16); g.DrawString(Convert2.Hm(s.Info.Hours) + " played" + area, Theme.Bold, bone, 150, y + 18); }
            float ex = Theme.DrawStats(g, s.Info, 150, y2);
            string meta = "   \u00B7   saved " + s.Saved.ToString("yyyy-MM-dd HH:mm") + "   \u00B7   v" + s.Info.Version;
            if (ex + g.MeasureString(meta, Theme.Small).Width > 576) meta = "   \u00B7   saved " + s.Saved.ToString("yyyy-MM-dd HH:mm");
            g.DrawString(meta, Theme.Small, dim, ex, y2);
            y += small ? 38 : 54;
        }

        // activity
        int top = 268 + saveH + 16;
        Card(g, new RectangleF(28, top, 564, 624 - top), "ACTIVITY");
        y = top + 54;
        if (Activity.Count == 0) g.DrawString("Open SilkSync on the Switch to sync.", Theme.Body, dim, 48, y);
        foreach (var a in Activity.Take((624 - top - 54) / 22)) {
            g.DrawString(a, Theme.Small, a.Contains("FAILED") ? new SolidBrush(Color.FromArgb(255, 170, 170)) : dim, new RectangleF(48, y, 524, 20), new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
            y += 22;
        }
    }
}

class BackupsForm : Form {
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr h, string app, string id);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    readonly ListBox list; readonly Button restore, clear; readonly Label empty;
    public BackupsForm(Icon icon) {
        Text = "SilkSync backups"; ClientSize = new Size(720, 560); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent; BackColor = Theme.Deep; ForeColor = Theme.Bone; Font = Theme.Body; Icon = icon; ShowInTaskbar = false;
        Controls.Add(new Label { Text = "Pick a backup to put it back on this PC. The current save is backed up first.\nTo put one on the Switch, press L (Backups) in SilkSync on the Switch.",
            Left = 20, Top = 12, Width = 680, Height = 44, ForeColor = Theme.Dim, BackColor = Color.Transparent });
        list = new ListBox { Left = 20, Top = 62, Width = 680, Height = 420, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 64, BackColor = Color.FromArgb(24, 10, 14),
            ForeColor = Theme.Bone, BorderStyle = BorderStyle.None, IntegralHeight = false };
        list.DrawItem += DrawSnap; list.SelectedIndexChanged += (o, e) => restore.Enabled = list.SelectedItem != null;
        list.DoubleClick += (o, e) => Restore();
        Controls.Add(list);
        empty = new Label { Text = "No backups yet. One is made automatically before every sync.", Left = 40, Top = 90, Width = 640, ForeColor = Theme.Dim, BackColor = list.BackColor, Visible = false };
        Controls.Add(empty); empty.BringToFront();
        restore = Btn("Put on this PC", 20, 160, Restore); restore.Enabled = false;
        Btn("Open folder", 190, 140, () => { Directory.CreateDirectory(Sync.BackupRoot); Process.Start("explorer.exe", Sync.BackupRoot); });
        clear = Btn("Delete all backups\u2026", 530, 170, Clear); clear.FlatAppearance.BorderColor = Color.FromArgb(255, 110, 120);
        LoadList();
    }
    Button Btn(string text, int x, int w, Action a) {
        var b = new FlatBtn(text, w, 36) { Left = x, Top = 500, TabStop = false };
        b.Click += (o, e) => a(); Controls.Add(b); return b;
    }
    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e); int on = 1;
        try { DwmSetWindowAttribute(Handle, 20, ref on, 4); SetWindowTheme(list.Handle, "DarkMode_Explorer", null); } catch { }
    }
    List<SlotInfo> now = new List<SlotInfo>();
    void LoadList() {
        try { now = Sync.PcSlots(Sync.FindPcSaveDir()); } catch { now = new List<SlotInfo>(); }
        list.Items.Clear();
        try { foreach (var b in Backups.List()) list.Items.Add(b); } catch (Exception ex) { MessageBox.Show(this, "Could not read the backups: " + ex.Message, "SilkSync"); }
        empty.Visible = list.Items.Count == 0; clear.Enabled = Backups.Folders().Length > 0; restore.Enabled = list.SelectedItem != null;
    }
    void DrawSnap(object o, DrawItemEventArgs e) {
        if (e.Index < 0) return;
        var b = (Snap)list.Items[e.Index]; var g = e.Graphics; var r = e.Bounds;
        g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        bool sel = (e.State & DrawItemState.Selected) != 0;
        g.FillRectangle(new SolidBrush(sel ? Color.FromArgb(70, 18, 28) : list.BackColor), r);
        if (sel) g.FillRectangle(new SolidBrush(Theme.Crimson), r.X, r.Y + 6, 4, r.Height - 12);
        g.FillRectangle(new SolidBrush(Color.FromArgb(40, Theme.Bone)), r.X + 12, r.Bottom - 1, r.Width - 24, 1);
        // left: where it came from, when + where in the game, and what the save holds
        string chip = b.Kind == "pc" ? "PC SAVE" : "SWITCH SAVE";
        var cs = g.MeasureString(chip, Theme.Small);
        using (var p = Theme.Round(new RectangleF(r.X + 16, r.Y + 21, cs.Width + 12, 22), 11)) g.FillPath(new SolidBrush(b.Kind == "pc" ? Theme.Crimson : Color.FromArgb(90, 80, 70)), p);
        g.DrawString(chip, Theme.Small, new SolidBrush(Theme.Bone), r.X + 22, r.Y + 23);
        var t = b.Shown(now); string area = t.Item2.Area;
        g.DrawString(b.When + (area != "" ? "   \u00B7   " + area : ""), Theme.Bold, new SolidBrush(Theme.Bone), r.X + 132, r.Y + 9);
        Theme.DrawStats(g, t.Item2, r.X + 132, r.Y + 35);
        // right: progress, and how it compares with the PC save now
        var right = new StringFormat { Alignment = StringAlignment.Far };
        g.DrawString(b.Summary(t), Theme.Body, new SolidBrush(Theme.Bone), new RectangleF(r.X, r.Y + 8, r.Width - 16, 24), right);
        bool newer; string cmp = Snap.Compare(t, now, out newer);
        g.DrawString(cmp, Theme.Small, new SolidBrush(newer ? Color.FromArgb(150, 225, 160) : Theme.Dim), new RectangleF(r.X, r.Y + 35, r.Width - 16, 22), right);
    }
    void Restore() {
        var b = list.SelectedItem as Snap; if (b == null) return;
        if (Sync.GameRunning()) { MessageBox.Show(this, "Close Silksong first, then try again.", "SilkSync", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        var now = Sync.PcSlots(Sync.FindPcSaveDir());
        var lines = new StringBuilder();
        foreach (var t in b.Slots) {
            var cur = now.FirstOrDefault(x => x.Slot == t.Item1);
            lines.AppendFormat(Convert2.Inv, "Slot {0}:\n   now:      {1}\n   backup:  {2:0}%, {3}, {4}\n", t.Item1,
                cur == null ? "empty" : string.Format(Convert2.Inv, "{0:0}%, {1}, {2}", cur.Info.Pct, Convert2.Hm(cur.Info.Hours), cur.Info.Area), t.Item2.Pct, Convert2.Hm(t.Item2.Hours), t.Item2.Area);
            if (cur != null && cur.Info.Hash == t.Item2.Hash) lines.Append("   (this backup is identical to the current save)\n");
            else if (cur != null && Convert2.Secs(cur.Info.Hours) > Convert2.Secs(t.Item2.Hours)) lines.Append("   (the current save has MORE play time)\n");
        }
        if (MessageBox.Show(this, "Put this backup on the PC?\n\n" + (b.Kind == "pc" ? "PC save" : "Switch save") + " from " + b.When + " \u2014 " + b.Label.ToLowerInvariant() + ".\n\n" + lines + "\nThe current PC save is backed up first, so you can undo this.",
                "Restore backup", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        UseWaitCursor = true; Enabled = false; string id = b.Id;
        new Thread(() => {
            string result; bool ok = true;
            try { result = Backups.RestoreToPc(id, Program.Log); } catch (Exception ex) { result = "Restore failed: " + ex.Message; ok = false; Program.Log("FAILED: " + ex.Message); }
            BeginInvoke((Action)(() => {
                UseWaitCursor = false; Enabled = true; LoadList();
                MessageBox.Show(this, result, "SilkSync", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Error);
            }));
        }) { IsBackground = true }.Start();
    }
    void Clear() {
        int n = Backups.Folders().Length; if (n == 0) return;
        if (MessageBox.Show(this, "Delete all " + n + " backup folder(s)?\n\n" + Sync.BackupRoot + "\n\nThis includes the copies made automatically before each sync, so you won't be able to undo past syncs. "
                + "They are moved to the Recycle Bin.\n\nThe backups on the Switch's SD card are not touched.", "Delete all backups?",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try { int d = Backups.ClearToRecycleBin(); Program.Log("Deleted " + d + " backup folder(s) (moved to the Recycle Bin)"); }
        catch (Exception ex) { MessageBox.Show(this, "Some backups could not be deleted: " + ex.Message, "SilkSync"); }
        LoadList();
    }
}

static class Startup {  // HKCU Run entry, toggled only by the checkbox in the window
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "SilkSync";
    public static bool Enabled {
        get { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k != null && k.GetValue(Name) != null; }
        set { using (var k = Registry.CurrentUser.CreateSubKey(Key)) { if (value) k.SetValue(Name, "\"" + Application.ExecutablePath + "\" --minimized"); else k.DeleteValue(Name, false); } }
    }
}

static class Platform {  // Linux: pc/linux/Platform.cs
    public static string ExePath { get { return Application.ExecutablePath; } }
    public static string SteamPath() {
        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")) return k == null ? null : ((string)k.GetValue("SteamPath") ?? "").Replace('/', '\\');
    }
    public static string SaveOverride() { return null; }
    public static IEnumerable<string> SaveBases() {
        return new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"AppData\LocalLow\Team Cherry\Hollow Knight Silksong") };
    }
    public static bool GameRunning() { return Process.GetProcessesByName("Hollow Knight Silksong").Length > 0; }
    public static bool SteamRunning() { return Process.GetProcessesByName("steam").Length > 0; }
}
#endif

static class Program {
    public static string LogPath { get { return Path.Combine(Sync.Root, "silksync.log"); } }
    static readonly object logLock = new object();
    public static volatile Action<string> OnLog;
    public static void Log(string m) {
        lock (logLock) {
            try {
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 1024 * 1024) { File.Copy(LogPath, LogPath + ".old", true); File.Delete(LogPath); }
                File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + m.Replace("\n", "\n    ") + Environment.NewLine);
            } catch { }
        }
        var h = OnLog; if (h != null) h(m.Split('\n')[0]);
    }
    public static string LanIps() {
        try {
            var ips = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up && n.GetIPProperties().GatewayAddresses.Count > 0)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString()).ToList();
            return ips.Count > 0 ? string.Join(", ", ips) : "(no network)";
        } catch { return "?"; }
    }

    [STAThread]
    static int Main(string[] args) {
#if !LINUX
        AppDomain.CurrentDomain.AssemblyResolve += (o, e) => {
            if (!e.Name.StartsWith("SAM.API")) return null;
            var p = Path.Combine(Sync.AppDir, "SAM.API.dll");   // ships next to SilkSync.exe
            return File.Exists(p) ? System.Reflection.Assembly.LoadFrom(p) : null;
        };
#endif
        if (args.Length > 0 && args[0] == "--steam") return SteamAch.Run(args);
        if (args.Length == 3 && args[0] == "--test-push") { Console.WriteLine(Sync.Push(Archive.ReadDir(args[1]), args[2], false, Console.WriteLine)); return 0; }
        if (args.Length == 1 && args[0] == "--test-backups") { foreach (var b in Backups.List()) Console.WriteLine(b.Id + " | " + b.When + " | " + b.Label + " | " + b.Summary(b.Slots[0])); return 0; }
        if (args.Length == 3 && args[0] == "--test-restore-pc") { Console.WriteLine(Backups.RestoreToPc(args[1], Console.WriteLine, args[2])); return 0; }
        if (args.Length == 4 && args[0] == "--test-pull-backup") {
            foreach (var f in Sync.PullFrom(Archive.ReadDir(args[2]), Backups.Load(args[1]), null, false, Console.WriteLine, "Restored the PC backup from " + Backups.WhenOf(args[1]) + ".\n")) {
                var p = Path.Combine(args[3], f.Key.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(p)); File.WriteAllBytes(p, f.Value);
            }
            return 0;
        }
        if (args.Length == 4 && args[0] == "--test-pull") {
            foreach (var f in Sync.Pull(Archive.ReadDir(args[1]), args[2], false, Console.WriteLine)) {
                var p = Path.Combine(args[3], f.Key.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(p)); File.WriteAllBytes(p, f.Value);
            }
            return 0;
        }
#if LINUX
        return LinuxApp.Start(args);
#else
        bool created;
        var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "SilkSyncShowWindow");
        using (var mutex = new Mutex(true, "SilkSyncTray", out created)) {
            if (!created) { showSignal.Set(); return 0; }   // already running: bring its window up
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            var form = new MainForm();
            var icon = new NotifyIcon { Icon = form.Icon ?? SystemIcons.Application, Text = "SilkSync", Visible = true };
            Action show = () => { form.Show(); if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal; form.Activate(); };
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open SilkSync", null, (o, e) => show());
            menu.Items.Add("Open backups folder", null, (o, e) => { Directory.CreateDirectory(Sync.BackupRoot); Process.Start("explorer.exe", Sync.BackupRoot); });
            menu.Items.Add("Exit", null, (o, e) => { icon.Visible = false; form.AllowClose = true; Application.Exit(); });
            icon.ContextMenuStrip = menu; icon.DoubleClick += (o, e) => show();
            form.CreateControl(); var h = form.Handle;   // make Invoke usable while hidden
            Action<Action> ui = a => { try { form.BeginInvoke(a); } catch { } };
            OnLog = m => ui(() => form.AddActivity(m));
            Action<string, bool> notify = (m, err) => ui(() => icon.ShowBalloonTip(8000, "SilkSync", m.Length > 250 ? m.Substring(0, 250) + "..." : m, err ? ToolTipIcon.Error : ToolTipIcon.Info));
            Action<string> state = s => ui(() => form.SetStatus(s));
            new Thread(() => { while (showSignal.WaitOne()) ui(show); }) { IsBackground = true }.Start();
            try { new Server(notify, Log, state).Start(); }
            catch (Exception e) { MessageBox.Show("SilkSync could not start: " + e.Message, "SilkSync"); return 1; }
            Log("SilkSync started on " + LanIps() + "; PC save folder: " + (Sync.FindPcSaveDir() ?? "(none)"));
            if (!args.Contains("--minimized")) form.Show();
            Application.Run();
        }
        return 0;
#endif
    }
}
