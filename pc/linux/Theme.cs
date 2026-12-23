// Avalonia twin of Theme and FlatBtn in SilkSync.cs. Theme is called Skin here, because every Avalonia control
// already has a Theme property that would hide the class. Same colours, fonts, sizes and drawing helpers,
// plus a check box and a message box in the same style. WinForms points are converted to pixels (pt * 96 / 72).
using System;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;

sealed class ThemeFont {
    public readonly Typeface Face; public readonly double Size;
    public ThemeFont(string family, double pt, FontWeight weight = FontWeight.Normal) {
        Face = new Typeface(new FontFamily(Skin.Fonts + "#" + family), FontStyle.Normal, weight); Size = pt * 96 / 72;
    }
}

static class Skin {
    public static readonly Color Bone = Color.FromRgb(237, 227, 209), Dim = Color.FromRgb(170, 160, 146), Crimson = Color.FromRgb(196, 40, 58),
        Panel = Color.FromArgb(205, 18, 7, 10), Deep = Color.FromRgb(14, 7, 9), Button = Color.FromRgb(44, 16, 22);
    public static Color A(int alpha, Color c) { return Color.FromArgb((byte)alpha, c.R, c.G, c.B); }
    public static IBrush B(Color c) { return new ImmutableSolidColorBrush(c); }
    public static IBrush B(int r, int g, int b) { return B(Color.FromRgb((byte)r, (byte)g, (byte)b)); }
    // Cinzel and EB Garamond as on Windows. Noto Sans stands in for Segoe UI, which Linux does not have.
    public const string Fonts = "avares://SilkSync/Assets/Fonts";
    public static readonly ThemeFont Title = new ThemeFont("Cinzel", 26), Head = new ThemeFont("Cinzel", 11.5), Big = new ThemeFont("EB Garamond", 25),
        Body = new ThemeFont("Noto Sans", 10.5), Small = new ThemeFont("Noto Sans", 9), Bold = new ThemeFont("Noto Sans", 10.5, FontWeight.SemiBold);

    // Text placed the way GDI+ DrawString places it: 1/6 em of padding left and right of the text.
    public static TextLayout Layout(string s, ThemeFont f, IBrush b, double maxW = double.PositiveInfinity, double maxH = double.PositiveInfinity,
                                    TextAlignment align = TextAlignment.Left, bool ellipsis = false) {
        return new TextLayout(s, f.Face, f.Size, b, align, ellipsis || double.IsInfinity(maxW) ? TextWrapping.NoWrap : TextWrapping.Wrap,
                              ellipsis ? TextTrimming.CharacterEllipsis : null, null, FlowDirection.LeftToRight, maxW, maxH);
    }
    public static void Text(DrawingContext g, string s, ThemeFont f, IBrush b, double x, double y) { Layout(s, f, b).Draw(g, new Point(x + f.Size / 6, y)); }
    public static void Text(DrawingContext g, string s, ThemeFont f, IBrush b, Rect r, TextAlignment align = TextAlignment.Left, bool ellipsis = false) {
        double pad = f.Size / 6;
        using (g.PushClip(r)) Layout(s, f, b, Math.Max(1, r.Width - 2 * pad), r.Height, align, ellipsis).Draw(g, new Point(r.X + pad, r.Y));
    }
    public static Size Measure(string s, ThemeFont f) { var l = Layout(s, f, null); return new Size(l.WidthIncludingTrailingWhitespace + f.Size / 3, l.Height); }

    static readonly IImage icoMask = Res("ico_mask.png"), icoRosary = Res("ico_rosary.png"), icoShard = Res("ico_shard.png");
    // "[mask] 6   [rosary] 40   [shard] 17"; returns the x where it ends.
    public static double DrawStats(DrawingContext g, Convert2.Info inf, double x, double y) {
        foreach (var st in new[] { Tuple.Create(icoMask, inf.Masks), Tuple.Create(icoRosary, inf.Rosaries), Tuple.Create(icoShard, inf.Shards) }) {
            if (st.Item1 != null) g.DrawImage(st.Item1, new Rect(x, y + 1, 17, 17));
            string v = st.Item2.ToString("N0", Convert2.Inv); Text(g, v, Small, B(Bone), x + 20, y);
            x += 20 + Measure(v, Small).Width + 16;
        }
        return x - 16;
    }
    public static Bitmap Res(string name) { var s = typeof(Skin).Assembly.GetManifestResourceStream(name); return s == null ? null : new Bitmap(s); }
    static WindowIcon icon;
    public static WindowIcon Icon { get { if (icon == null) { var s = typeof(Skin).Assembly.GetManifestResourceStream("logo.png"); if (s != null) icon = new WindowIcon(s); } return icon; } }
}

// A control that draws itself with a callback, like overriding OnPaint.
class Painter : Control {
    readonly Action<DrawingContext> paint;
    public Painter(Action<DrawingContext> paint, double w, double h) { this.paint = paint; Width = w; Height = h; }
    public override void Render(DrawingContext g) { paint(g); }
}

// A flat themed button, as FlatBtn on Windows.
class FlatBtn : Control {
    public readonly string Text; public Color BorderColor = Skin.Crimson; public event Action Click;
    bool hover, down;
    public FlatBtn(string text, int w, int h) { Text = text; Width = w; Height = h; Cursor = new Cursor(StandardCursorType.Hand); }
    protected override void OnPointerEntered(PointerEventArgs e) { base.OnPointerEntered(e); hover = true; InvalidateVisual(); }
    protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); hover = false; InvalidateVisual(); }
    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        base.OnPointerPressed(e); if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        down = true; e.Pointer.Capture(this); InvalidateVisual();
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) {
        base.OnPointerReleased(e); if (!down) return;
        down = false; e.Pointer.Capture(null); InvalidateVisual();
        var p = e.GetPosition(this); if (p.X >= 0 && p.Y >= 0 && p.X < Bounds.Width && p.Y < Bounds.Height && Click != null) Click();
    }
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change); if (change.Property == IsEnabledProperty) { hover = down = false; InvalidateVisual(); }
    }
    public override void Render(DrawingContext g) {
        bool on = IsEffectivelyEnabled; var r = new Rect(Bounds.Size);
        g.FillRectangle(Skin.B(!on ? Skin.Button : down ? Color.FromRgb(100, 26, 38) : hover ? Color.FromRgb(78, 20, 30) : Skin.Button), r);
        g.DrawRectangle(new Pen(Skin.B(BorderColor), 1), r.Deflate(0.5));
        var l = Skin.Layout(Text, Skin.Bold, on ? Skin.B(Skin.Bone) : Skin.B(110, 48, 58));
        l.Draw(g, new Point((r.Width - l.WidthIncludingTrailingWhitespace) / 2, (r.Height - l.Height) / 2));
    }
}

// A check box drawn like the Windows one: white box, dark tick, label in Bone.
class CheckBoxBone : Control {
    readonly string text; bool hover; public event Action CheckedChanged;
    bool isChecked; public bool IsChecked { get { return isChecked; } set { if (value == isChecked) return; isChecked = value; InvalidateVisual(); if (CheckedChanged != null) CheckedChanged(); } }
    public CheckBoxBone(string text) {
        this.text = text; Cursor = new Cursor(StandardCursorType.Hand);
        Width = 13 + 6 + Skin.Layout(text, Skin.Body, null).WidthIncludingTrailingWhitespace + 3; Height = 24;
    }
    protected override void OnPointerEntered(PointerEventArgs e) { base.OnPointerEntered(e); hover = true; InvalidateVisual(); }
    protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); hover = false; InvalidateVisual(); }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); if (e.InitialPressMouseButton == MouseButton.Left) IsChecked = !IsChecked; }
    public override void Render(DrawingContext g) {
        g.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));   // the whole area takes clicks
        var box = new Rect(0.5, Math.Round((Height - 13) / 2) + 0.5, 12, 12);
        g.DrawRectangle(Brushes.White, new Pen(Skin.B(hover ? Color.FromRgb(0, 120, 215) : Color.FromRgb(51, 51, 51)), 1), box);
        if (isChecked) {
            var tick = new StreamGeometry();
            using (var c = tick.Open()) { c.BeginFigure(new Point(box.X + 2.5, box.Y + 6), false); c.LineTo(new Point(box.X + 5, box.Y + 8.5)); c.LineTo(new Point(box.X + 9.5, box.Y + 3)); c.EndFigure(false); }
            g.DrawGeometry(null, new Pen(Skin.B(51, 51, 51), 1.6), tick);
        }
        var l = Skin.Layout(text, Skin.Body, Skin.B(Skin.Bone)); l.Draw(g, new Point(19, (Height - l.Height) / 2));
    }
}

// MessageBox in the window's style. Yes/No dialogs default to No, as on Windows. Returns true for Yes or OK.
static class Dialog {
    public static Task<bool> Show(Window owner, string text, string title, bool yesNo = false) {
        var w = new Window { Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, Background = Skin.B(Skin.Deep), Icon = Skin.Icon,
                             ShowInTaskbar = owner == null, WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen };
        bool result = false; var done = new TaskCompletionSource<bool>();
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10, Margin = new Thickness(24, 0, 24, 20) };
        Action<string, bool> add = (t, r) => { var b = new FlatBtn(t, 96, 32); b.Click += () => { result = r; w.Close(); }; row.Children.Add(b); };
        if (yesNo) { add("Yes", true); add("No", false); } else add("OK", true);
        w.KeyDown += (o, e) => { if (e.Key == Key.Escape || e.Key == Key.Enter) { result = !yesNo; w.Close(); } };
        w.Content = new StackPanel { Children = {
            new TextBlock { Text = text, Foreground = Skin.B(Skin.Bone), FontFamily = Skin.Body.Face.FontFamily, FontSize = Skin.Body.Size,
                            TextWrapping = TextWrapping.Wrap, MinWidth = 320, MaxWidth = 480, Margin = new Thickness(24, 20, 24, 18) },
            row } };
        w.Closed += (o, e) => done.TrySetResult(result);
        if (owner != null && owner.IsVisible) w.ShowDialog(owner); else w.Show();
        return done.Task;
    }
}
