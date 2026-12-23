// Avalonia twin of BackupsForm in SilkSync.cs: same size, layout, row drawing, texts and restore rules.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

class BackupsWindow : Window {
    static readonly Color ListBack = Color.FromRgb(24, 10, 14);
    readonly StackPanel list = new StackPanel(); readonly ScrollViewer scroll; readonly FlatBtn restore, clear; readonly Painter empty;
    readonly Canvas canvas = new Canvas { Width = 720, Height = 560 };
    int selected = -1;
    public BackupsWindow() {
        Title = "SilkSync backups"; Width = 720; Height = 560; CanResize = false; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; Background = Skin.B(Skin.Deep); Icon = Skin.Icon;
        Add(new Painter(g => Skin.Text(g, "Pick a backup to put it back on this PC. The current save is backed up first.\nTo put one on the Switch, press L (Backups) in SilkSync on the Switch.",
            Skin.Body, Skin.B(Skin.Dim), new Rect(0, 0, 680, 44)), 680, 44), 20, 12);
        scroll = new ScrollViewer { Content = list, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Width = 680, Height = 420 };
        Add(new Border { Background = Skin.B(ListBack), Width = 680, Height = 420, Child = scroll }, 20, 62);
        empty = new Painter(g => Skin.Text(g, "No backups yet. One is made automatically before every sync.", Skin.Body, Skin.B(Skin.Dim), 0, 0), 640, 24) { IsVisible = false };
        Add(empty, 40, 90);
        restore = Btn("Put on this PC", 20, 160, Restore); restore.IsEnabled = false;
        Btn("Open folder", 190, 140, () => { Directory.CreateDirectory(Sync.BackupRoot); Platform.Open(Sync.BackupRoot); });
        clear = Btn("Delete all backups…", 530, 170, Clear); clear.BorderColor = Color.FromRgb(255, 110, 120);
        Content = canvas;
        KeyDown += (o, e) => {   // arrow keys move the selection, as in a list box
            int n = list.Children.Count; if (n == 0) return;
            int to = e.Key == Key.Down ? selected + 1 : e.Key == Key.Up ? selected - 1 : e.Key == Key.Home ? 0 : e.Key == Key.End ? n - 1 : -2;
            if (to == -2) return;
            Select(Math.Max(0, Math.Min(n - 1, to))); list.Children[selected].BringIntoView(); e.Handled = true;
        };
        LoadList();
    }
    void Add(Control c, double x, double y) { Canvas.SetLeft(c, x); Canvas.SetTop(c, y); canvas.Children.Add(c); }
    FlatBtn Btn(string text, int x, int w, Action a) { var b = new FlatBtn(text, w, 36); b.Click += a; Add(b, x, 500); return b; }

    Snap Selected { get { return selected >= 0 && selected < list.Children.Count ? ((Row)list.Children[selected]).Snap : null; } }
    void Select(int i) { selected = i; foreach (Row r in list.Children) r.InvalidateVisual(); restore.IsEnabled = Selected != null; }

    List<SlotInfo> now = new List<SlotInfo>();
    void LoadList() {
        try { now = Sync.PcSlots(Sync.FindPcSaveDir()); } catch { now = new List<SlotInfo>(); }
        list.Children.Clear(); selected = -1;
        try { foreach (var b in Backups.List()) list.Children.Add(new Row(this, b, list.Children.Count)); }
        catch (Exception ex) { Dialog.Show(this, "Could not read the backups: " + ex.Message, "SilkSync"); }
        empty.IsVisible = list.Children.Count == 0; clear.IsEnabled = Backups.Folders().Length > 0; restore.IsEnabled = Selected != null;
    }

    // One backup in the list, drawn like DrawSnap on Windows.
    sealed class Row : Control {
        readonly BackupsWindow w; public readonly Snap Snap; readonly int index;
        public Row(BackupsWindow w, Snap snap, int index) { this.w = w; Snap = snap; this.index = index; Height = 64; RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality); }
        protected override void OnPointerPressed(PointerPressedEventArgs e) {
            base.OnPointerPressed(e); w.Select(index);
            if (e.ClickCount == 2) w.Restore();
        }
        public override void Render(DrawingContext g) {
            var b = Snap; var r = new Rect(Bounds.Size); bool sel = w.selected == index;
            var bone = Skin.B(Skin.Bone);
            g.FillRectangle(Skin.B(sel ? Color.FromRgb(70, 18, 28) : ListBack), r);
            if (sel) g.FillRectangle(Skin.B(Skin.Crimson), new Rect(r.X, r.Y + 6, 4, r.Height - 12));
            g.FillRectangle(Skin.B(Skin.A(40, Skin.Bone)), new Rect(r.X + 12, r.Bottom - 1, r.Width - 24, 1));
            // left: where it came from, when + where in the game, and what the save holds
            string chip = b.Kind == "pc" ? "PC SAVE" : "SWITCH SAVE";
            var cs = Skin.Measure(chip, Skin.Small);
            g.DrawRectangle(Skin.B(b.Kind == "pc" ? Skin.Crimson : Color.FromRgb(90, 80, 70)), null, new Rect(r.X + 16, r.Y + 21, cs.Width + 12, 22), 11, 11);
            Skin.Text(g, chip, Skin.Small, bone, r.X + 22, r.Y + 23);
            Skin.Text(g, b.When + (b.Area != "" ? "   ·   " + b.Area : ""), Skin.Bold, bone, r.X + 132, r.Y + 9);
            Skin.DrawStats(g, b.Slots[0].Item2, r.X + 132, r.Y + 35);
            // right: progress, and how it compares with the PC save now
            Skin.Text(g, b.Summary, Skin.Body, bone, new Rect(r.X, r.Y + 8, r.Width - 16, 24), TextAlignment.Right);
            bool newer; string cmp = w.Compare(b, out newer);
            Skin.Text(g, cmp, Skin.Small, newer ? Skin.B(150, 225, 160) : Skin.B(Skin.Dim), new Rect(r.X, r.Y + 35, r.Width - 16, 22), TextAlignment.Right);
        }
    }
    string Compare(Snap b, out bool newer) {
        newer = false; var t = b.Slots[0]; var cur = now.FirstOrDefault(x => x.Slot == t.Item1);
        if (cur == null) return "This PC has no slot " + t.Item1 + " now";
        if (t.Item2.Hash == cur.Info.Hash) return "Same as your PC save now";
        string delta = Convert2.Delta(t.Item2.Hours - cur.Info.Hours, out newer);
        return delta == "same play time" ? "Different from your PC save now (same play time)" : delta + " than your PC save now";
    }
    async void Restore() {
        var b = Selected; if (b == null) return;
        if (Sync.GameRunning()) { await Dialog.Show(this, "Close Silksong first, then try again.", "SilkSync"); return; }
        var now = Sync.PcSlots(Sync.FindPcSaveDir());
        var lines = new StringBuilder();
        foreach (var t in b.Slots) {
            var cur = now.FirstOrDefault(x => x.Slot == t.Item1);
            lines.AppendFormat(Convert2.Inv, "Slot {0}:\n   now:      {1}\n   backup:  {2:0}%, {3}, {4}\n", t.Item1,
                cur == null ? "empty" : string.Format(Convert2.Inv, "{0:0}%, {1}, {2}", cur.Info.Pct, Convert2.Hm(cur.Info.Hours), cur.Info.Area), t.Item2.Pct, Convert2.Hm(t.Item2.Hours), t.Item2.Area);
            if (cur != null && cur.Info.Hash == t.Item2.Hash) lines.Append("   (this backup is identical to the current save)\n");
            else if (cur != null && Convert2.Secs(cur.Info.Hours) > Convert2.Secs(t.Item2.Hours)) lines.Append("   (the current save has MORE play time)\n");
        }
        if (!await Dialog.Show(this, "Put this backup on the PC?\n\n" + (b.Kind == "pc" ? "PC save" : "Switch save") + " from " + b.When + " — " + b.Label.ToLowerInvariant() + ".\n\n" + lines + "\nThe current PC save is backed up first, so you can undo this.",
                "Restore backup", true)) return;
        Cursor = new Cursor(StandardCursorType.Wait); IsEnabled = false; string id = b.Id;
        new Thread(() => {
            string result;
            try { result = Backups.RestoreToPc(id, Program.Log); } catch (Exception ex) { result = "Restore failed: " + ex.Message; Program.Log("FAILED: " + ex.Message); }
            Dispatcher.UIThread.Post(() => {
                Cursor = Cursor.Default; IsEnabled = true; LoadList();
                Dialog.Show(this, result, "SilkSync");
            });
        }) { IsBackground = true }.Start();
    }
    async void Clear() {
        int n = Backups.Folders().Length; if (n == 0) return;
        if (!await Dialog.Show(this, "Delete all " + n + " backup folder(s)?\n\n" + Sync.BackupRoot + "\n\nThis includes the copies made automatically before each sync, so you won't be able to undo past syncs. "
                + "They are moved to the Trash.\n\nThe backups on the Switch's SD card are not touched.", "Delete all backups?", true)) return;
        try { int d = Backups.ClearToRecycleBin(); Program.Log("Deleted " + d + " backup folder(s) (moved to the Trash)"); }
        catch (Exception ex) { await Dialog.Show(this, "Some backups could not be deleted: " + ex.Message, "SilkSync"); }
        LoadList();
    }
}
