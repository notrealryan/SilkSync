// Avalonia twin of MainForm in SilkSync.cs: same size, layout, drawing and texts.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

class MainWindow : Window {
    readonly Bitmap bg = Skin.Res("bg.png"), logo = Skin.Res("logo.png");
    public string Status = "Waiting for the Switch";
    public readonly List<string> Activity = new List<string>();
    List<SlotInfo> slots = new List<SlotInfo>();
    readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3000) };
    readonly CheckBoxBone startup; readonly Painter surface;
    public bool AllowClose;

    public MainWindow() {
        Title = "SilkSync"; Width = 620; Height = 700; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; Background = Skin.B(Skin.Deep); Icon = Skin.Icon;
        var canvas = new Canvas { Width = 620, Height = 700 };
        surface = new Painter(Paint, 620, 700); RenderOptions.SetBitmapInterpolationMode(surface, BitmapInterpolationMode.HighQuality);
        canvas.Children.Add(surface);
        // bottom row: three equal buttons from the left edge of the cards, the checkbox ending at their right edge
        int x = 28; const int rowTop = 642, rowH = 36;
        foreach (var b in new[] { Tuple.Create("Backups", (Action)ShowBackups), Tuple.Create("Open log", (Action)OpenLog), Tuple.Create("Hide to tray", (Action)Hide) }) {
            var btn = new FlatBtn(b.Item1, 124, rowH); Canvas.SetLeft(btn, x); Canvas.SetTop(btn, rowTop);
            var act = b.Item2; btn.Click += () => act(); canvas.Children.Add(btn); x += 124 + 10;
        }
        startup = new CheckBoxBone("Start on login") { IsChecked = Startup.Enabled };
        Canvas.SetLeft(startup, 592 - startup.Width); Canvas.SetTop(startup, rowTop + (rowH - startup.Height) / 2);
        startup.CheckedChanged += () => { try { Startup.Enabled = startup.IsChecked; } catch (Exception ex) { Dialog.Show(this, ex.Message, "SilkSync"); } };
        canvas.Children.Add(startup);
        Content = canvas;
        timer.Tick += (o, e) => RefreshSlots(); timer.Start(); RefreshSlots();
    }
    protected override void OnClosing(WindowClosingEventArgs e) {
        if (!AllowClose && !e.IsProgrammatic && e.CloseReason == WindowCloseReason.WindowClosing) { e.Cancel = true; Hide(); }
        base.OnClosing(e);
    }
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) { base.OnPropertyChanged(change); if (change.Property == IsVisibleProperty && IsVisible) RefreshSlots(); }
    bool gameRunning, steamRunning = true;
    void RefreshSlots() {
        if (!IsVisible) return;
        try { slots = Sync.PcSlots(Sync.FindPcSaveDir()); } catch { }
        gameRunning = Sync.GameRunning(); steamRunning = Sync.SteamRunning(); surface.InvalidateVisual();
    }
    public void SetStatus(string s) { if (s != null) Status = s; RefreshSlots(); }
    public void AddActivity(string line) { Activity.Insert(0, DateTime.Now.ToString("HH:mm  ") + line); if (Activity.Count > 40) Activity.RemoveAt(40); surface.InvalidateVisual(); }
    async void ShowBackups() { await new BackupsWindow().ShowDialog(this); RefreshSlots(); }
    static void OpenLog() { if (File.Exists(Program.LogPath)) Platform.Open(Program.LogPath); }

    static void Card(DrawingContext g, Rect r, string title) {
        g.DrawRectangle(Skin.B(Skin.Panel), new Pen(Skin.B(Skin.A(60, Skin.Bone)), 1), r, 14, 14);
        Skin.Text(g, title, Skin.Head, Skin.B(Skin.Bone), r.X + 20, r.Y + 14);
        g.FillRectangle(Skin.B(Skin.A(150, Skin.Crimson)), new Rect(r.X + 20, r.Y + 44, r.Width - 40, 1));
    }
    void Paint(DrawingContext g) {
        if (bg != null) g.DrawImage(bg, new Rect(0, 0, 620, 700)); else g.FillRectangle(Skin.B(Skin.Deep), new Rect(0, 0, 620, 700));
        if (logo != null) g.DrawImage(logo, new Rect(24, 20, 78, 78));
        var bone = Skin.B(Skin.Bone); var dim = Skin.B(Skin.Dim); var red = Skin.B(255, 170, 170);
        Skin.Text(g, "SILKSYNC", Skin.Title, bone, 108, 26);
        Skin.Text(g, "Hollow Knight: Silksong  ·  Switch ↔ PC save sync", Skin.Body, dim, 112, 70);
        g.FillRectangle(Skin.B(Skin.A(160, Skin.Crimson)), new Rect(28, 116, 564, 1)); g.DrawEllipse(Skin.B(Skin.Crimson), null, new Rect(306, 112.5, 8, 8));

        // status
        Card(g, new Rect(28, 136, 564, 116), "STATUS");
        bool busy = Status.EndsWith("..."), failed = Status.StartsWith("Last sync failed");
        g.DrawEllipse(Skin.B(failed ? Skin.Crimson : busy ? Color.FromRgb(240, 190, 90) : Color.FromRgb(120, 200, 140)), null, new Rect(48, 193, 10, 10));
        Skin.Text(g, Status, Skin.Bold, bone, new Rect(66, 186, 510, 22));
        Skin.Text(g, "This PC: " + Program.LanIps() + "   ·   port " + Server.Port, Skin.Small, dim, 66, 210);
        string warn = gameRunning ? "Silksong is running — close it before syncing." : !steamRunning ? "Steam is not running — achievements won't sync." : "";
        if (warn != "") Skin.Text(g, warn, Skin.Small, red, 66, 228);

        // PC save
        Card(g, new Rect(28, 268, 564, 168), "PC SAVE");
        double y = 322;
        if (slots.Count == 0) Skin.Text(g, "No Silksong save on this PC yet.", Skin.Body, dim, 48, y);
        foreach (var s in slots.Take(2)) {
            Skin.Text(g, "SLOT " + s.Slot, Skin.Small, dim, 48, y);
            Skin.Text(g, string.Format(Convert2.Inv, "{0:0}%", s.Info.Pct), Skin.Big, bone, 44, y + 16);
            Skin.Text(g, Convert2.Hm(s.Info.Hours) + " played" + (s.Info.Area != "" ? "   ·   " + s.Info.Area : ""), Skin.Bold, bone, 150, y + 18);
            double ex = Skin.DrawStats(g, s.Info, 150, y + 40);
            string meta = "   ·   saved " + s.Saved.ToString("yyyy-MM-dd HH:mm") + "   ·   v" + s.Info.Version;
            if (ex + Skin.Measure(meta, Skin.Small).Width > 576) meta = "   ·   saved " + s.Saved.ToString("yyyy-MM-dd HH:mm");
            Skin.Text(g, meta, Skin.Small, dim, ex, y + 40);
            y += 54;
        }
        if (slots.Count > 2) Skin.Text(g, "+" + (slots.Count - 2) + " more slot(s)", Skin.Small, dim, 48, y);

        // activity
        Card(g, new Rect(28, 452, 564, 172), "ACTIVITY");
        y = 506;
        if (Activity.Count == 0) Skin.Text(g, "Open SilkSync on the Switch to sync.", Skin.Body, dim, 48, y);
        foreach (var a in Activity.Take(5)) {
            Skin.Text(g, a, Skin.Small, a.Contains("FAILED") ? red : dim, new Rect(48, y, 524, 20), TextAlignment.Left, true);
            y += 22;
        }
    }
}
