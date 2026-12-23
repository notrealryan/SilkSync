// The Linux app: one instance, a tray icon with the Windows menu, the window, and the sync server.
using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Simple;
using Avalonia.Threading;

static class LinuxApp {
    public static int Start(string[] args) {
        // One instance per user. A named Mutex on Linux only spans one login session (a terminal, the app menu and
        // autostart can each be a different one), so an exclusive lock on a file is used instead.
        FileStream instance;
        try { instance = new FileStream(ShowSignal.RunFile("lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { ShowSignal.Send(); return 0; }   // already running: bring its window up
        using (instance) {
            App.Args = args;
            return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
    }
}

// Named events do not work across processes on Linux, so a second start knocks on a socket instead.
static class ShowSignal {
    public static string RunFile(string ext) {
        var dir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return Path.Combine(string.IsNullOrEmpty(dir) ? Path.GetTempPath() : dir, "silksync-" + Environment.UserName + "." + ext);
    }
    static string SocketPath { get { return RunFile("sock"); } }
    public static void Send() {
        try { using (var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)) s.Connect(new UnixDomainSocketEndPoint(SocketPath)); } catch { }
    }
    public static void Listen(Action show) {
        try {
            File.Delete(SocketPath);   // left over from a run that crashed; this process holds the mutex
            var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Bind(new UnixDomainSocketEndPoint(SocketPath)); s.Listen(4);
            new Thread(() => { while (true) { try { using (s.Accept()) { } show(); } catch { Thread.Sleep(1000); } } }) { IsBackground = true }.Start();
        } catch (Exception e) { Program.Log("could not listen for a second start: " + e.Message); }
    }
}

class App : Application {
    public static string[] Args = new string[0];
    public override void Initialize() { Name = "SilkSync"; RequestedThemeVariant = ThemeVariant.Dark; Styles.Add(new SimpleTheme()); }
    public override void OnFrameworkInitializationCompleted() {
        base.OnFrameworkInitializationCompleted();
        var desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime;
        var form = new MainWindow();
        var icon = new TrayIcon { Icon = Skin.Icon, ToolTipText = "SilkSync", IsVisible = true };
        Action show = () => { form.Show(); if (form.WindowState == WindowState.Minimized) form.WindowState = WindowState.Normal; form.Activate(); };
        var menu = new NativeMenu();
        Action<string, Action> item = (text, a) => { var i = new NativeMenuItem(text); i.Click += (o, e) => a(); menu.Add(i); };
        item("Open SilkSync", show);
        item("Open backups folder", () => { Directory.CreateDirectory(Sync.BackupRoot); Platform.Open(Sync.BackupRoot); });
        item("Exit", () => { icon.IsVisible = false; form.AllowClose = true; desktop.Shutdown(); });
        icon.Menu = menu; icon.Clicked += (o, e) => show();
        TrayIcon.SetIcons(this, new TrayIcons { icon });
        Action<Action> ui = a => Dispatcher.UIThread.Post(a);
        Program.OnLog = m => ui(() => form.AddActivity(m));
        Action<string, bool> notify = (m, err) => Platform.Notify(m.Length > 250 ? m.Substring(0, 250) + "..." : m, err);
        Action<string> state = s => ui(() => form.SetStatus(s));
        ShowSignal.Listen(() => ui(show));
        try { new Server(notify, Program.Log, state).Start(); }
        catch (Exception e) {
            icon.IsVisible = false;
            Dialog.Show(null, "SilkSync could not start: " + e.Message, "SilkSync").ContinueWith(t => ui(() => desktop.Shutdown(1)));
            return;
        }
        Program.Log("SilkSync started on " + Program.LanIps() + "; PC save folder: " + (Sync.FindPcSaveDir() ?? "(none)"));
        if (!Args.Contains("--minimized")) form.Show();
    }
}
