// Generates every SilkSync image from code so the Switch and PC share one logo.
//   out: switch/icon.jpg (256 nro icon), switch/romfs/*.bin (logo, background, fonts),
//        pc/SilkSync.ico, pc/logo.png, art/preview_*.png
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

static class Art {
    // Free (SIL Open Font License) fonts from assets/fonts: Cinzel, EB Garamond, Noto Sans.
    static PrivateFontCollection fonts;
    public static void LoadFonts(string dir) {
        fonts = new PrivateFontCollection();
        foreach (var f in Directory.GetFiles(dir, "*.ttf")) fonts.AddFontFile(f);
    }
    public static FontFamily Fam(string name) { var style = FontStyle.Regular; return Fam(name, ref style); }
    // libgdiplus (Linux) cannot draw or measure fonts from a PrivateFontCollection, so there the family is looked up
    // by name through fontconfig, which build.sh points at assets/fonts only. fontconfig files "Noto Sans SemiBold"
    // under "Noto Sans", so that one is asked for as bold (the nearest weight it has is SemiBold).
    public static FontFamily Fam(string name, ref FontStyle style) {
        var f = fonts.Families.FirstOrDefault(x => x.Name == name);
        if (f != null) try { f.GetCellAscent(style); return f; } catch (ArgumentException) { }
        if (name.EndsWith(" SemiBold")) { name = name.Substring(0, name.Length - " SemiBold".Length); style |= FontStyle.Bold; }
        try { var sys = new FontFamily(name); if (sys.Name == name) return sys; } catch (ArgumentException) { }
        throw new Exception("font not found in assets/fonts: " + name);
    }
    public static readonly Color Bone = Color.FromArgb(237, 227, 209), Crimson = Color.FromArgb(196, 40, 58),
        Deep = Color.FromArgb(14, 7, 9), Wine = Color.FromArgb(74, 15, 26);

    // The logo, drawn in a 256x256 design space. bg: 0 = none, 1 = round disk, 2 = full square.
    public static void Logo(Graphics g, float x, float y, float size, int bg) {
        var st = g.Save();
        g.TranslateTransform(x, y); g.ScaleTransform(size / 256f, size / 256f);
        g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        if (bg != 0) {
            using (var path = new GraphicsPath()) {
                if (bg == 1) path.AddEllipse(4, 4, 248, 248); else path.AddRectangle(new RectangleF(0, 0, 256, 256));
                using (var br = new PathGradientBrush(Ellipse(128, 112, 190))) {
                    br.CenterColor = Color.FromArgb(92, 18, 32); br.SurroundColors = new[] { Deep };
                    g.FillPath(new SolidBrush(Deep), path); g.FillPath(br, path);
                }
                if (bg == 1) g.DrawEllipse(new Pen(Color.FromArgb(120, Bone), 3), 5.5f, 5.5f, 245, 245);
            }
        }
        // the silk thread: a loose spiral around the middle, tied to the needle's pommel
        const float cx = 128, cy = 130, rx = 96, ry = 54, tilt = -18f * (float)Math.PI / 180, t0 = 150, t1 = 600;
        Func<float, PointF> spiral = deg => {
            float k = (deg - t0) / (t1 - t0), sc = 0.92f + 0.30f * k, th = deg * (float)Math.PI / 180;
            float ex = rx * sc * (float)Math.Cos(th), ey = ry * sc * (float)Math.Sin(th);
            return new PointF(cx + ex * (float)Math.Cos(tilt) - ey * (float)Math.Sin(tilt), cy + ex * (float)Math.Sin(tilt) + ey * (float)Math.Cos(tilt));
        };
        Action<bool> thread = front => {   // back half (upper arc) is drawn before the needle, front half after
            for (float d = t0; d < t1; d += 2) {
                float th = (d + 1) * (float)Math.PI / 180; if ((Math.Sin(th) > 0) != front) continue;
                float k = (d - t0) / (t1 - t0), w = (1.2f + 4.4f * (float)Math.Abs(Math.Sin((d - t0 + 40) * Math.PI / 190))) * (1f - 0.75f * k * k);
                var p0 = spiral(d); var p1 = spiral(Math.Min(d + 2.6f, t1));
                using (var glow = new Pen(Color.FromArgb(16, 255, 240, 230), w + 4) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(glow, p0, p1);
                using (var pen = new Pen(Color.FromArgb(250, 247, 240), w) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(pen, p0, p1);
            }
        };
        thread(false);
        // the needle: long two-tone blade, collar, wrapped grip and round pommel (pommel sits on the thread's start)
        var baseP = spiral(t0); var tipP = new PointF(226, 50);
        float len = (float)Math.Sqrt((tipP.X - baseP.X) * (tipP.X - baseP.X) + (tipP.Y - baseP.Y) * (tipP.Y - baseP.Y));
        float ang = (float)(Math.Atan2(tipP.Y - baseP.Y, tipP.X - baseP.X) * 180 / Math.PI);
        var gs = g.Save(); g.TranslateTransform(baseP.X, baseP.Y); g.RotateTransform(ang);
        var outline = new Pen(Color.FromArgb(200, 22, 8, 12), 1.5f) { LineJoin = LineJoin.Round };
        var bladeAll = new[] { new PointF(28, -4.6f), new PointF(len, 0), new PointF(28, 4.6f) };
        g.FillPolygon(new SolidBrush(Color.FromArgb(244, 238, 228)), new[] { new PointF(28, -4.6f), new PointF(len, 0), new PointF(28, 0) });   // lit edge
        g.FillPolygon(new SolidBrush(Color.FromArgb(166, 158, 150)), new[] { new PointF(28, 0), new PointF(len, 0), new PointF(28, 4.6f) });    // shaded edge
        g.DrawPolygon(outline, bladeAll);
        using (var grip = new GraphicsPath()) { grip.AddRectangle(new RectangleF(3, -3.2f, 22, 6.4f)); g.FillPath(new SolidBrush(Color.FromArgb(118, 98, 88)), grip); g.DrawPath(outline, grip); }
        using (var wrap = new Pen(Color.FromArgb(150, 40, 22, 22), 1.1f)) for (float wx = 7; wx < 24; wx += 4.2f) g.DrawLine(wrap, wx, -3.2f, wx + 2.4f, 3.2f);
        using (var col = Art.RoundRect(new RectangleF(23, -5.6f, 7, 11.2f), 2.2f)) { g.FillPath(new SolidBrush(Color.FromArgb(214, 204, 188)), col); g.DrawPath(outline, col); }
        g.FillEllipse(new SolidBrush(Color.FromArgb(214, 204, 188)), -5.5f, -5.5f, 11, 11); g.DrawEllipse(outline, -5.5f, -5.5f, 11, 11);
        g.Restore(gs);
        thread(true);
        // the name across the middle, over the needle
        if (size >= 96) {
            var fam = Fam("Cinzel"); using (var tp = new GraphicsPath()) {
                var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                tp.AddString("SilkSync", fam, (int)FontStyle.Regular, 33, new PointF(0, 0), fmt);
                var bb = tp.GetBounds(); var m = new Matrix(); m.Translate(cx - (bb.X + bb.Width / 2), 124 - (bb.Y + bb.Height / 2)); tp.Transform(m);
                g.DrawPath(new Pen(Color.FromArgb(235, 18, 6, 10), 7) { LineJoin = LineJoin.Round }, tp);
                g.FillPath(new SolidBrush(Bone), tp);
            }
        }
        Sparkle(g, 214, 32, 10, Bone);
        g.Restore(st);
    }
    public static GraphicsPath RoundRect(RectangleF r, float rad) {
        var p = new GraphicsPath(); float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p;
    }
    static GraphicsPath Ellipse(float cx, float cy, float r) { var p = new GraphicsPath(); p.AddEllipse(cx - r, cy - r, 2 * r, 2 * r); return p; }
    static void Arrow(Graphics g, float cx, float cy, float r, float angDeg, Color c) {
        double a = angDeg * Math.PI / 180; float px = cx + r * (float)Math.Cos(a), py = cy + r * (float)Math.Sin(a);
        float tx = -(float)Math.Sin(a), ty = (float)Math.Cos(a);  // clockwise tangent
        float nx = (float)Math.Cos(a), ny = (float)Math.Sin(a);
        var pts = new[] { new PointF(px + tx * 17, py + ty * 17), new PointF(px + nx * 13 - tx * 4, py + ny * 13 - ty * 4), new PointF(px - nx * 13 - tx * 4, py - ny * 13 - ty * 4) };
        g.FillPolygon(new SolidBrush(c), pts);
    }
    public static void Sparkle(Graphics g, float x, float y, float r, Color c) {
        var pts = new PointF[8];
        for (int i = 0; i < 8; i++) { double a = i * Math.PI / 4 - Math.PI / 2; float rr = i % 2 == 0 ? r : r * 0.22f; pts[i] = new PointF(x + rr * (float)Math.Cos(a), y + rr * (float)Math.Sin(a)); }
        g.FillPolygon(new SolidBrush(c), pts);
    }

    // 1280x720 background: deep wine vignette with faint drifting silk threads and motes.
    public static Bitmap Background(int w, int h) {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(Deep);
            using (var p = Ellipse(w * 0.5f, h * 0.36f, w * 0.75f)) using (var br = new PathGradientBrush(p)) {
                br.CenterColor = Color.FromArgb(58, 13, 22); br.SurroundColors = new[] { Deep }; g.FillRectangle(br, 0, 0, w, h);
            }
            var rnd = new Random(7);
            for (int i = 0; i < 8; i++) {  // long silk threads
                float y0 = (float)rnd.NextDouble() * h, y1 = (float)rnd.NextDouble() * h;
                var pen = new Pen(Color.FromArgb(8 + rnd.Next(10), Bone), 1f + (float)rnd.NextDouble() * 1.2f);
                g.DrawBezier(pen, -20, y0, w * 0.3f, y0 + (float)(rnd.NextDouble() - .5) * 400, w * 0.7f, y1 + (float)(rnd.NextDouble() - .5) * 400, w + 20, y1);
            }
            for (int i = 0; i < 2; i++) {   // a few crimson threads
                float y0 = (float)rnd.NextDouble() * h;
                g.DrawBezier(new Pen(Color.FromArgb(34, Crimson), 2f), -20, y0, w * 0.35f, y0 - 220, w * 0.65f, y0 + 260, w + 20, y0 - 40);
            }
            for (int i = 0; i < 90; i++) {  // motes
                float x = (float)rnd.NextDouble() * w, y = (float)rnd.NextDouble() * h, r = 0.6f + (float)rnd.NextDouble() * 1.6f;
                g.FillEllipse(new SolidBrush(Color.FromArgb(20 + rnd.Next(60), Bone)), x - r, y - r, 2 * r, 2 * r);
            }
            // large faint ring watermark at the right
            var st = g.Save(); var cm = new ColorMatrix { Matrix33 = 0.05f };
            using (var big = new Bitmap(560, 560)) {
                using (var gb = Graphics.FromImage(big)) Logo(gb, 0, 0, 560, 0);
                var ia = new ImageAttributes(); ia.SetColorMatrix(cm);
                g.DrawImage(big, new Rectangle(w - 470, h - 470, 560, 560), 0, 0, 560, 560, GraphicsUnit.Pixel, ia);
            }
            g.Restore(st);
        }
        return bmp;
    }

    // Font sheet: "SKFT", u16 lineHeight, u16 ascent, u16 count, u16 atlasW, u16 atlasH,
    // count x { u32 codepoint, u16 x, y, w, h, s16 offX, offY (from line top), advance }, atlas (8-bit alpha).
    public static byte[] FontSheet(string family, float px, FontStyle style, IEnumerable<int> cps) {
        var fam = Fam(family, ref style); var font = new Font(fam, px, style, GraphicsUnit.Pixel);
        int ascent = (int)Math.Round(px * fam.GetCellAscent(style) / fam.GetEmHeight(style));
        int line = (int)Math.Ceiling(px * fam.GetLineSpacing(style) / fam.GetEmHeight(style));
        var glyphs = new List<Tuple<int, Bitmap, int, int, int>>();  // cp, crop, offX, offY, adv
        var fmt = (StringFormat)StringFormat.GenericTypographic.Clone(); fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        int pad = (int)px;
        foreach (int cp in cps) {
            string s = char.ConvertFromUtf32(cp);
            using (var tmp = new Bitmap((int)(px * 3), (int)(px * 3), PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(tmp)) {
                g.Clear(Color.Black); g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.DrawString(s, font, Brushes.White, pad, pad, fmt);
                int adv = (int)Math.Round(g.MeasureString(s, font, new PointF(0, 0), fmt).Width);
                int x0 = tmp.Width, y0 = tmp.Height, x1 = -1, y1 = -1;
                for (int yy = 0; yy < tmp.Height; yy++) for (int xx = 0; xx < tmp.Width; xx++)
                    if (tmp.GetPixel(xx, yy).R > 8) { x0 = Math.Min(x0, xx); y0 = Math.Min(y0, yy); x1 = Math.Max(x1, xx); y1 = Math.Max(y1, yy); }
                if (x1 < 0) { glyphs.Add(Tuple.Create(cp, (Bitmap)null, 0, 0, adv)); continue; }
                var crop = tmp.Clone(new Rectangle(x0, y0, x1 - x0 + 1, y1 - y0 + 1), PixelFormat.Format32bppArgb);
                glyphs.Add(Tuple.Create(cp, crop, x0 - pad, y0 - pad, adv));
            }
        }
        int aw = 1024, cx = 0, cy = 0, rowH = 0; var pos = new Dictionary<int, Point>();
        foreach (var gl in glyphs.Where(t => t.Item2 != null)) {
            if (cx + gl.Item2.Width + 1 > aw) { cx = 0; cy += rowH + 1; rowH = 0; }
            pos[gl.Item1] = new Point(cx, cy); cx += gl.Item2.Width + 1; rowH = Math.Max(rowH, gl.Item2.Height);
        }
        int ah = cy + rowH + 1; var atlas = new byte[aw * ah];
        foreach (var gl in glyphs.Where(t => t.Item2 != null)) {
            var p = pos[gl.Item1];
            for (int yy = 0; yy < gl.Item2.Height; yy++) for (int xx = 0; xx < gl.Item2.Width; xx++) atlas[(p.Y + yy) * aw + p.X + xx] = gl.Item2.GetPixel(xx, yy).R;
        }
        var ms = new MemoryStream(); var w = new BinaryWriter(ms);
        w.Write(new[] { (byte)'S', (byte)'K', (byte)'F', (byte)'T' }); w.Write((ushort)line); w.Write((ushort)ascent);
        w.Write((ushort)glyphs.Count); w.Write((ushort)aw); w.Write((ushort)ah);
        foreach (var gl in glyphs) {
            var p = gl.Item2 != null ? pos[gl.Item1] : Point.Empty;
            w.Write((uint)gl.Item1); w.Write((ushort)p.X); w.Write((ushort)p.Y);
            w.Write((ushort)(gl.Item2 == null ? 0 : gl.Item2.Width)); w.Write((ushort)(gl.Item2 == null ? 0 : gl.Item2.Height));
            w.Write((short)gl.Item3); w.Write((short)gl.Item4); w.Write((short)gl.Item5);
        }
        w.Write(atlas); return ms.ToArray();
    }

    static byte[] Rgba(Bitmap b) {  // straight RGBA8 rows
        var d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var raw = new byte[b.Width * b.Height * 4]; Marshal.Copy(d.Scan0, raw, 0, raw.Length); b.UnlockBits(d);
        for (int i = 0; i < raw.Length; i += 4) { byte t = raw[i]; raw[i] = raw[i + 2]; raw[i + 2] = t; }  // BGRA -> RGBA
        return raw;
    }
    // Small stat icons (original drawings): "mask", "rosary", "shard". Drawn at 4x and scaled down for clean edges.
    static Bitmap StatIcon(string kind, int size) {
        int S = size * 4; var big = new Bitmap(S, S, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(big)) {
            g.Clear(Color.Transparent); g.SmoothingMode = SmoothingMode.AntiAlias; g.ScaleTransform(S / 100f, S / 100f);
            var bone = Color.FromArgb(240, 232, 214); var outline = new Pen(Color.FromArgb(200, 20, 8, 12), 5) { LineJoin = LineJoin.Round };
            var ink = Color.FromArgb(255, 22, 12, 16);
            if (kind == "mask") {   // pointed, ornamented white mask with slanted eyes
                var gp = new GraphicsPath();
                gp.AddBezier(50, 3, 64, 16, 83, 30, 82, 54); gp.AddBezier(82, 54, 81, 76, 63, 89, 50, 97);
                gp.AddBezier(50, 97, 37, 89, 19, 76, 18, 54); gp.AddBezier(18, 54, 17, 30, 36, 16, 50, 3); gp.CloseFigure();
                using (var lg = new LinearGradientBrush(new PointF(20, 0), new PointF(80, 100), Color.FromArgb(255, 255, 255), Color.FromArgb(196, 196, 200))) g.FillPath(lg, gp);
                var orn = new Pen(Color.FromArgb(110, 120, 120, 128), 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(orn, 50, 10, 50, 58);                                   // centre ridge
                for (int i = 0; i < 2; i++) {                                         // chevron ornaments down the brow
                    float y0 = 22 + i * 14;
                    g.DrawLines(orn, new[] { new PointF(36 - i * 3, y0 + 10), new PointF(50, y0), new PointF(64 + i * 3, y0 + 10) });
                }
                g.DrawBezier(orn, 26, 50, 32, 44, 40, 46, 46, 56); g.DrawBezier(orn, 74, 50, 68, 44, 60, 46, 54, 56);
                var eye = new SolidBrush(Color.FromArgb(255, 30, 28, 34)); var rim = new Pen(Color.FromArgb(255, 150, 150, 156), 2.5f);
                foreach (var side in new[] { -1, 1 }) {
                    var st = g.Save(); g.TranslateTransform(50 + side * 13, 66); g.RotateTransform(side * 22);
                    g.FillEllipse(eye, -10, -8.5f, 20, 17); g.DrawEllipse(rim, -10, -8.5f, 20, 17); g.Restore(st);
                }
                g.DrawPath(new Pen(ink, 5) { LineJoin = LineJoin.Round }, gp);
            } else if (kind == "rosary") {   // copper disc with a band of dark beads
                var disc = new GraphicsPath(); disc.AddEllipse(6, 6, 88, 88);
                using (var rg = new PathGradientBrush(disc) { CenterPoint = new PointF(36, 30), CenterColor = Color.FromArgb(232, 170, 150), SurroundColors = new[] { Color.FromArgb(120, 66, 62) } }) g.FillPath(rg, disc);
                var st = g.Save(); g.SetClip(disc);
                var band = new SolidBrush(Color.FromArgb(255, 44, 26, 44));
                g.FillRectangle(band, 0, 42, 100, 18);
                for (int i = 0; i < 4; i++) {
                    float cx = 22 + i * 19;
                    g.FillEllipse(band, cx - 10, 37, 20, 28);                                         // bead
                    g.FillEllipse(new SolidBrush(Color.FromArgb(255, 96, 70, 96)), cx - 5, 43, 10, 10); // its sheen
                    g.FillEllipse(band, cx - 3, 46, 6, 6);
                    g.FillPolygon(band, new[] { new PointF(cx - 6, 62), new PointF(cx, 72), new PointF(cx + 6, 62) }); // the point below each bead
                }
                g.Restore(st);
                g.FillEllipse(new SolidBrush(Color.FromArgb(70, 255, 235, 220)), 22, 14, 30, 16);       // highlight
                g.DrawPath(new Pen(ink, 7), disc);
            } else {   // two jagged shell shards
                var light = Color.FromArgb(246, 246, 246); var dark = Color.FromArgb(150, 150, 156);
                var shards = new[] {
                    new[] { new PointF(4, 62), new PointF(24, 34), new PointF(52, 22), new PointF(64, 36), new PointF(48, 66), new PointF(18, 90) },
                    new[] { new PointF(48, 76), new PointF(62, 46), new PointF(90, 14), new PointF(96, 38), new PointF(80, 68), new PointF(60, 92) },
                };
                foreach (var pts in shards) {
                    var gp = new GraphicsPath(); gp.AddPolygon(pts);
                    using (var lg = new LinearGradientBrush(new PointF(0, 20), new PointF(100, 90), light, dark)) g.FillPath(lg, gp);
                    var facet = new Pen(Color.FromArgb(170, 90, 90, 96), 2.5f);
                    g.DrawLine(facet, pts[1], pts[4]); g.DrawLine(facet, pts[2], new PointF((pts[4].X + pts[5].X) / 2, (pts[4].Y + pts[5].Y) / 2));
                    g.DrawLine(new Pen(Color.FromArgb(200, 255, 255, 255), 2.5f), pts[1], pts[2]);   // a bright top edge
                    g.DrawPath(new Pen(ink, 5) { LineJoin = LineJoin.Round }, gp);
                }
            }
        }
        var b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(b)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.DrawImage(big, 0, 0, size, size); }
        big.Dispose(); return b;
    }
    static Bitmap LogoBitmap(int size, int bg) {
        var b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(b)) { g.Clear(Color.Transparent); Logo(g, 0, 0, size, bg); }
        return b;
    }
    static byte[] Ico(int[] sizes) {  // PNG-compressed icon entries
        var pngs = sizes.Select(s => { var ms = new MemoryStream(); LogoBitmap(s, 1).Save(ms, ImageFormat.Png); return ms.ToArray(); }).ToList();
        var o = new MemoryStream(); var w = new BinaryWriter(o);
        w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)sizes.Length);
        int off = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++) {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)0); w.Write((byte)0); w.Write((ushort)1); w.Write((ushort)32); w.Write(pngs[i].Length); w.Write(off); off += pngs[i].Length;
        }
        foreach (var p in pngs) w.Write(p);
        return o.ToArray();
    }

    static int Main(string[] args) {
        // the repository folder: given, or the parent of the folder this tool is in (art/)
        string root = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".."));
        LoadFonts(Path.Combine(root, "assets", "fonts"));
        string romfs = Path.Combine(root, "switch", "romfs"); Directory.CreateDirectory(romfs);
        // Switch nro icon (256 JPEG, full square)
        using (var b = LogoBitmap(256, 2)) {
            var enc = ImageCodecInfo.GetImageEncoders().First(e => e.MimeType == "image/jpeg");
            var ep = new EncoderParameters(1); ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 95L);
            b.Save(Path.Combine(root, "switch", "icon.jpg"), enc, ep);
        }
        using (var b = LogoBitmap(112, 1)) File.WriteAllBytes(Path.Combine(romfs, "logo112.rgba"), Rgba(b));
        using (var b = Background(1280, 720)) { File.WriteAllBytes(Path.Combine(romfs, "bg.rgba"), Rgba(b)); b.Save(Path.Combine(root, "art", "preview_bg.png"), ImageFormat.Png); }
        // PC icon + logo
        File.WriteAllBytes(Path.Combine(root, "pc", "SilkSync.ico"), Ico(new[] { 16, 24, 32, 48, 64, 128, 256 }));
        using (var b = LogoBitmap(256, 1)) b.Save(Path.Combine(root, "pc", "logo.png"), ImageFormat.Png);
        using (var b = Background(620, 700)) b.Save(Path.Combine(root, "pc", "bg.png"), ImageFormat.Png);
        using (var b = LogoBitmap(256, 2)) b.Save(Path.Combine(root, "art", "preview_icon.png"), ImageFormat.Png);
        // stat icons: Switch (24 px raw RGBA), PC (32 px PNG, drawn at 16-18 px), and a large preview
        var kinds = new[] { "mask", "rosary", "shard" };
        using (var prev = new Bitmap(3 * 140, 240, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(prev)) {
                g.Clear(Color.FromArgb(28, 10, 14));
                for (int i = 0; i < kinds.Length; i++) {
                    using (var b = StatIcon(kinds[i], 24)) File.WriteAllBytes(Path.Combine(romfs, "ico_" + kinds[i] + ".rgba"), Rgba(b));
                    using (var b = StatIcon(kinds[i], 32)) b.Save(Path.Combine(root, "pc", "ico_" + kinds[i] + ".png"), ImageFormat.Png);
                    using (var b = StatIcon(kinds[i], 120)) g.DrawImage(b, 10 + i * 140, 10);
                    g.InterpolationMode = InterpolationMode.NearestNeighbor; g.PixelOffsetMode = PixelOffsetMode.Half;
                    using (var b = StatIcon(kinds[i], 24)) g.DrawImage(b, 46 + i * 140, 140, 96, 96);   // the Switch size, 4x
                }
            }
            prev.Save(Path.Combine(root, "art", "preview_icons.png"), ImageFormat.Png);
        }
        // fonts for the Switch UI
        var ascii = Enumerable.Range(32, 95).ToList();
        var extra = new List<int>(ascii) { 0x2192, 0x00B7, 0x2026, 0x2014, 0x2194, 0x2212 };
        File.WriteAllBytes(Path.Combine(romfs, "f_title.bin"), FontSheet("Cinzel", 50, FontStyle.Regular, ascii));
        File.WriteAllBytes(Path.Combine(romfs, "f_head.bin"), FontSheet("Cinzel", 25, FontStyle.Regular, ascii));
        File.WriteAllBytes(Path.Combine(romfs, "f_big.bin"), FontSheet("EB Garamond", 40, FontStyle.Regular, ascii));
        File.WriteAllBytes(Path.Combine(romfs, "f_body.bin"), FontSheet("Noto Sans", 22, FontStyle.Regular, extra));
        File.WriteAllBytes(Path.Combine(romfs, "f_bold.bin"), FontSheet("Noto Sans SemiBold", 22, FontStyle.Regular, extra));
        File.WriteAllBytes(Path.Combine(romfs, "f_small.bin"), FontSheet("Noto Sans", 18, FontStyle.Regular, extra));
        Console.WriteLine("art written");
        return 0;
    }
}
