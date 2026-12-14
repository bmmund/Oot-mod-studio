using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OotModStudio.Gui.Schedule;

namespace OotModStudio.Dialogue.TextBox;

public enum TextBoxPhase
{
    /// Nothing on screen.
    Hidden,
    /// The window appears (the layout's "In" animation).
    In,
    /// The window is up; text is typing or waiting.
    Shown,
    /// The page's text leaves (the layout's "TextOut" animation) before the next page.
    PageOut,
    /// The window leaves (the layout's "Out" animation).
    Out,
}

/// What the text box shows at one moment. Times are in seconds.
public sealed class TextBoxState
{
    /// The Mask of Truth window instead of the ordinary talk window.
    public bool Truth;
    /// Name on the name plate; null or empty for no plate.
    public string? Speaker;
    public TextPage? Page;
    /// Characters of the page that are out (int.MaxValue: all).
    public int Revealed = int.MaxValue;
    public TextBoxPhase Phase = TextBoxPhase.Shown;
    /// Since the phase began.
    public float PhaseSeconds;
    /// Since the window appeared (drives the Truth mark, which plays once).
    public float WindowSeconds = 1000f;
    /// A clock for the looping animations.
    public float Seconds;
    /// Since the "press A" arrow appeared; negative when it is not shown.
    public float PromptSeconds = -1f;
}

/// Draws the game's dialogue window from its layout: a pure function of assets, state and size.
public static class TextBoxPainter
{
    /// The part of the 3840 x 2160 canvas (y down, origin top-left) the dialogue window lives in.
    public static RectangleF WindowView(TextBoxAssets a, bool truth)
    {
        var l = a.Dialog;
        float cx = l.CanvasWidth / 2, cy = l.CanvasHeight / 2 - (l.Find("N_Pos_00")?.Y ?? -704f);
        // the talk window's body is about 2110 x 480 around (cx, cy); the name plate rises to cy - 280, the arrow hangs to cy + 330;
        // the Truth window's rim reaches a little further out
        return truth ? RectangleF.FromLTRB(cx - 1180, cy - 350, cx + 1180, cy + 350) : RectangleF.FromLTRB(cx - 1100, cy - 300, cx + 1100, cy + 340);
    }

    /// Renders to a new bitmap (the caller disposes it). <paramref name="backdrop"/> null leaves it transparent.
    public static Bitmap Render(TextBoxAssets a, TextBoxState s, int width, int height, Color? backdrop = null, RectangleF? view = null)
    {
        var bmp = new Bitmap(Math.Max(1, width), Math.Max(1, height), PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        if (backdrop is { } c) g.Clear(c);
        Draw(g, new RectangleF(0, 0, bmp.Width, bmp.Height), a, s, view);
        return bmp;
    }

    /// Draws the text box into <paramref name="dest"/>, showing <paramref name="view"/> of the canvas (default:
    /// the window's surroundings) as large as fits.
    public static void Draw(Graphics g, RectangleF dest, TextBoxAssets a, TextBoxState s, RectangleF? view = null, PictureCache? cache = null)
    {
        if (s.Phase == TextBoxPhase.Hidden || dest.Width < 2 || dest.Height < 2) return;
        var v = view ?? WindowView(a, s.Truth);
        float k = Math.Min(dest.Width / v.Width, dest.Height / v.Height);
        var world = Matrix3x2.CreateTranslation(a.Dialog.CanvasWidth / 2 - v.X, a.Dialog.CanvasHeight / 2 - v.Y) * Matrix3x2.CreateScale(k)
                    * Matrix3x2.CreateTranslation(dest.X + (dest.Width - v.Width * k) / 2, dest.Y + (dest.Height - v.Height * k) / 2);
        var state = g.Save();
        try
        {
            g.SetClip(dest, CombineMode.Intersect);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.CompositingQuality = CompositingQuality.HighSpeed;
            new Scene(a, s, cache).Draw(g, world);
        }
        finally { g.Restore(state); }
    }

    /// Composed pictures kept between frames (most panes do not change from one frame to the next). One per
    /// control; not shared between threads.
    public sealed class PictureCache
    {
        internal readonly Dictionary<(string Layout, int Pane), (float[] Signature, int[] Pixels, int Width, int Height)> Entries = [];
        public void Clear() => Entries.Clear();
    }

    /// Letters per second of the type-out: the dialogue text box's "LetterAnimOn" value.
    public static float LettersPerSecond(TextBoxAssets a) =>
        a.Dialog.Find(MessagePane)?.Text?.UserData.GetValueOrDefault("LetterAnimOn") is > 0 and var v ? v : TextBoxApprox.FallbackLettersPerSecond;

    /// Seconds an animation of the dialogue window (or of the layout <paramref name="layout"/>) lasts.
    public static float Duration(TextBoxAssets a, string animation, string? layout = null) =>
        a.Layouts.TryGetValue(layout ?? TextBoxAssets.DialogLayout, out var l) && l.Animations.TryGetValue(animation, out var an) ? an.Frames / TextBoxApprox.FramesPerSecond : 0f;

    public const string MessagePane = TextBoxMetrics.MessagePane, NamePane = "T_Name_00", PromptPane = "Pa_ABtn_00", PromptLayout = "PaABtn_00";

    [ModuleInitializer]
    internal static void RegisterFallback() => TextBoxMetrics.FallbackAdvanceHook = static c => Fallback(c).Advance / 1000f;

    // ------------------------------------------------------------------ the scene

    sealed class Scene
    {
        readonly TextBoxAssets _a;
        readonly TextBoxState _s;
        readonly TextBoxMetrics.LayoutInstance _main;
        readonly Laid? _name;
        readonly BuilColor _truthText;
        readonly PictureCache? _cache;

        public Scene(TextBoxAssets a, TextBoxState s, PictureCache? cache = null)
        {
            _a = a; _s = s; _cache = cache;
            _main = new TextBoxMetrics.LayoutInstance(a.Dialog, a);
            float fps = TextBoxApprox.FramesPerSecond;
            bool hasName = !string.IsNullOrWhiteSpace(s.Speaker);

            // the Truth window's own text colour (for {color:1})
            var probe = new TextBoxMetrics.LayoutInstance(a.Dialog, a, depth: 99);
            probe.Apply("Type", TextBoxApprox.WindowType(true, false));
            _truthText = a.Dialog.Find(MessagePane) is { } mp ? probe.S[mp.Index].Top : new BuilColor(0.64f, 0.6f, 0.88f, 1);

            _main.Apply("Type", TextBoxApprox.WindowType(s.Truth, hasName));
            _main.Apply("Loop", s.Seconds * fps);
            _main.Apply("In", s.Phase == TextBoxPhase.In ? s.PhaseSeconds * fps : float.MaxValue);
            if (s.Truth) _main.Apply("TruthMaskIn", s.WindowSeconds * fps);
            if (s.Phase == TextBoxPhase.PageOut) _main.Apply("TextOut", s.PhaseSeconds * fps);
            if (s.Phase == TextBoxPhase.Out) _main.Apply("Out", s.PhaseSeconds * fps);

            foreach (var (index, inst) in _main.Parts)
            {
                var pane = a.Dialog.Panes[index];
                float offset = 0;
                foreach (var (anim, frame) in pane.Part!.Start)
                {
                    if (inst.L.Animations.TryGetValue(anim, out var an) && an.Loop) { if (anim == "Loop") offset = frame; }
                    else inst.Apply(anim, frame);
                }
                if (pane.Name == PromptPane)
                {
                    if (s.PromptSeconds < 0) { _main.S[index].Visible = false; continue; }
                    inst.Apply("In", s.PromptSeconds * fps);
                    inst.Apply("Loop", s.PromptSeconds * fps);
                }
                else inst.Apply("Loop", offset + s.Seconds * fps);
            }

            // the name plate stretches around the name ("fit" rule: the plate starts Left before the text and ends Right after it)
            if (hasName && a.Dialog.Find(NamePane) is { Text: not null } np)
            {
                var ns = _main.S[np.Index];
                _name = Layout(a, [new TextRun(s.Speaker!.Trim())], ns.FontH, ns.CharSpace, 0, float.MaxValue);
                foreach (var p in a.Dialog.Panes)
                    if (p.Fit is { } fit && fit.Target == np.Name)
                    {
                        var st = _main.S[p.Index];
                        st.W = fit.Left + _name.Width + fit.Right;
                        st.X = ns.X - fit.Left;
                    }
            }
        }

        public void Draw(Graphics g, Matrix3x2 world) => DrawPane(g, _main, 0, world, 1f);

        void DrawPane(Graphics g, TextBoxMetrics.LayoutInstance inst, int index, Matrix3x2 parent, float parentAlpha)
        {
            var pane = inst.L.Panes[index];
            var st = inst.S[index];
            if (!st.Visible) return;
            float alpha = parentAlpha * Math.Clamp(st.Alpha, 0, 1);
            var world = Matrix3x2.CreateScale(st.Sx, st.Sy) * Matrix3x2.CreateRotation(-st.Rot) * Matrix3x2.CreateTranslation(st.X, -st.Y) * parent;
            if (alpha > 0.003f)
            {
                var rect = new RectangleF(pane.OriginX switch { 0 => 0, 2 => -st.W, _ => -st.W / 2 }, pane.OriginY switch { 0 => 0, 2 => -st.H, _ => -st.H / 2 }, st.W, st.H);
                switch (pane.Kind)
                {
                    case BuilPaneKind.Picture when pane.Material != null: DrawPicture(g, inst.L.Name, pane, st, rect, world, alpha); break;
                    case BuilPaneKind.Text when ReferenceEquals(inst, _main): DrawText(g, pane, st, rect, world, alpha); break;
                    case BuilPaneKind.Part when inst.Parts.TryGetValue(index, out var child): DrawPane(g, child, 0, world, alpha); break;
                }
            }
            for (int c = index + 1; c < pane.SubtreeEnd && c < inst.L.Panes.Count; c = Math.Max(c + 1, inst.L.Panes[c].SubtreeEnd))
                if (inst.L.Panes[c].Parent == index) DrawPane(g, inst, c, world, alpha);
        }

        // -------------------------------------------------------------- pictures

        void DrawPicture(Graphics g, string layout, BuilPane pane, TextBoxMetrics.PaneState st, RectangleF rect, Matrix3x2 world, float alpha)
        {
            var mat = pane.Material!;
            if (mat.Textures.Length == 0 || rect.Width <= 0 || rect.Height <= 0) return;
            var tex = new GameTexture[mat.Textures.Length];
            for (int i = 0; i < tex.Length; i++)
                if (!_a.Textures.TryGetValue(mat.Textures[i].Name, out tex[i]!)) return;      // a render target or a texture the archive lacks
            float lenX = new Vector2(world.M11, world.M12).Length() * rect.Width, lenY = new Vector2(world.M21, world.M22).Length() * rect.Height;
            int pw = (int)Math.Clamp(MathF.Ceiling(lenX), 1, 4096), ph = (int)Math.Clamp(MathF.Ceiling(lenY), 1, 4096);
            var clip = g.VisibleClipBounds;
            var tl = Vector2.Transform(new Vector2(rect.Left, rect.Top), world);
            var tr = Vector2.Transform(new Vector2(rect.Right, rect.Top), world);
            var bl = Vector2.Transform(new Vector2(rect.Left, rect.Bottom), world);
            var br = tr + bl - tl;
            float minX = Math.Min(Math.Min(tl.X, tr.X), Math.Min(bl.X, br.X)), maxX = Math.Max(Math.Max(tl.X, tr.X), Math.Max(bl.X, br.X));
            float minY = Math.Min(Math.Min(tl.Y, tr.Y), Math.Min(bl.Y, br.Y)), maxY = Math.Max(Math.Max(tl.Y, tr.Y), Math.Max(bl.Y, br.Y));
            if (maxX < clip.Left || minX > clip.Right || maxY < clip.Top || minY > clip.Bottom) return;

            int[] pixels;
            bool slice = pane.Fit != null;
            if (_cache == null) pixels = Compose(mat, st, tex, pw, ph, alpha, slice);
            else
            {
                // sizes in steps of 8 pixels, so that a pane that only breathes a little keeps its picture
                pw = (pw + 7) / 8 * 8; ph = (ph + 7) / 8 * 8;
                var sig = new float[11 + st.Srt.Length * 5];
                sig[0] = pw; sig[1] = ph; sig[2] = MathF.Round(alpha * 255f);
                sig[3] = st.White.R; sig[4] = st.White.G; sig[5] = st.White.B; sig[6] = st.White.A;
                sig[7] = st.Black.R; sig[8] = st.Black.G; sig[9] = st.Black.B; sig[10] = st.Black.A;
                for (int i = 0; i < st.Srt.Length; i++)
                {
                    var q = st.Srt[i];
                    sig[11 + i * 5] = q.ScaleX; sig[12 + i * 5] = q.ScaleY; sig[13 + i * 5] = q.TransX; sig[14 + i * 5] = q.TransY; sig[15 + i * 5] = q.Rotation;
                }
                var key = (layout, pane.Index);
                bool had = _cache.Entries.TryGetValue(key, out var hit);
                if (had && hit.Width == pw && hit.Height == ph && hit.Signature.AsSpan().SequenceEqual(sig)) pixels = hit.Pixels;
                else
                {
                    // a picture that changed since the last frame is being animated: half the resolution while it
                    // moves (these are soft glows and fades), the full picture again once it rests
                    bool moving = had && !hit.Signature.AsSpan().SequenceEqual(sig) && pw >= 64 && ph >= 32;
                    int cw = moving ? pw / 2 : pw, ch = moving ? ph / 2 : ph;
                    pixels = Compose(mat, st, tex, cw, ch, alpha, slice);
                    _cache.Entries[key] = (sig, pixels, cw, ch);
                    pw = cw; ph = ch;
                }
            }
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                using var bmp = new Bitmap(pw, ph, pw * 4, PixelFormat.Format32bppPArgb, handle.AddrOfPinnedObject());
                using var ia = new ImageAttributes();
                ia.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(bmp, [new PointF(tl.X, tl.Y), new PointF(tr.X, tr.Y), new PointF(bl.X, bl.Y)], new RectangleF(0, 0, pw, ph), GraphicsUnit.Pixel, ia);
            }
            finally { handle.Free(); }
        }

        static readonly byte[] SrgbLut = Enumerable.Range(0, 1025).Select(i => TextBoxApprox.ToSrgb(i / 1024f)).ToArray();

        /// The picture as premultiplied BGRA: its textures (each through its own SRT) multiplied together, coloured
        /// black + (white - black) x texture, times the corner colours and the alpha.
        static int[] Compose(BuilMaterial mat, TextBoxMetrics.PaneState st, GameTexture[] tex, int pw, int ph, float alpha, bool slice)
        {
            int n = tex.Length;
            var lw = new int[n]; var lh = new int[n]; var data = new byte[n][];
            var a11 = new float[n]; var a12 = new float[n]; var a21 = new float[n]; var a22 = new float[n]; var bx = new float[n]; var by = new float[n];
            var wrapU = new int[n]; var wrapV = new int[n];
            for (int k = 0; k < n; k++)
            {
                var srt = k < st.Srt.Length ? st.Srt[k] : new BuilTexSrt();
                float cos = MathF.Cos(srt.Rotation), sin = MathF.Sin(srt.Rotation);
                // uv' = R(rot) * S(scale) * (uv - centre) + centre + translate
                a11[k] = cos * srt.ScaleX; a12[k] = -sin * srt.ScaleY; a21[k] = sin * srt.ScaleX; a22[k] = cos * srt.ScaleY;
                bx[k] = 0.5f + srt.TransX; by[k] = 0.5f + srt.TransY;
                float perPixel = Math.Max(tex[k].Width * Math.Abs(srt.ScaleX) / pw, tex[k].Height * Math.Abs(srt.ScaleY) / ph);
                (lw[k], lh[k], data[k]) = tex[k].Level(perPixel);
                wrapU[k] = mat.Textures[k].WrapU; wrapV[k] = mat.Textures[k].WrapV;
            }
            var white = st.White; var black = st.Black;
            var corners = mat.Corners;
            bool tinted = corners.Any(c => c != BuilColor.White);
            float cap = 0, capU = TextBoxApprox.PlateCapFraction;
            if (slice) cap = Math.Min(pw / 2f, capU * ph * tex[0].Width / Math.Max(1f, tex[0].Height));
            var px = new int[pw * ph];

            void Row(int y)
            {
                float v = (y + 0.5f) / ph;
                for (int x = 0; x < pw; x++)
                {
                    float u = (x + 0.5f) / pw;
                    float u0 = u;
                    if (slice && cap > 0)
                    {
                        float fx = x + 0.5f;
                        u0 = fx < cap ? fx / cap * capU : fx > pw - cap ? 1 - (pw - fx) / cap * capU : capU + (fx - cap) / Math.Max(1e-3f, pw - 2 * cap) * (1 - 2 * capU);
                    }
                    float r = 1, gg = 1, b = 1, a = 1;
                    for (int k = 0; k < n; k++)
                    {
                        if (k > 0 && !TextBoxApprox.MultiplyTextures) break;
                        float du = (k == 0 ? u0 : u) - 0.5f, dv = v - 0.5f;
                        float tu = a11[k] * du + a12[k] * dv + bx[k], tv = a21[k] * du + a22[k] * dv + by[k];
                        Sample(data[k], lw[k], lh[k], Wrap(tu, wrapU[k]), Wrap(tv, wrapV[k]), wrapU[k] == 0, wrapV[k] == 0, out float sr, out float sg, out float sb, out float sa);
                        r *= sr; gg *= sg; b *= sb; a *= sa;
                    }
                    float cr = black.R + (white.R - black.R) * r, cg = black.G + (white.G - black.G) * gg, cb = black.B + (white.B - black.B) * b, ca = black.A + (white.A - black.A) * a;
                    if (tinted)
                    {
                        // corner colours: top-left, top-right, bottom-left, bottom-right
                        float w0 = (1 - u) * (1 - v), w1 = u * (1 - v), w2 = (1 - u) * v, w3 = u * v;
                        cr *= corners[0].R * w0 + corners[1].R * w1 + corners[2].R * w2 + corners[3].R * w3;
                        cg *= corners[0].G * w0 + corners[1].G * w1 + corners[2].G * w2 + corners[3].G * w3;
                        cb *= corners[0].B * w0 + corners[1].B * w1 + corners[2].B * w2 + corners[3].B * w3;
                        ca *= corners[0].A * w0 + corners[1].A * w1 + corners[2].A * w2 + corners[3].A * w3;
                    }
                    ca = Math.Clamp(ca * alpha, 0, 1);
                    if (ca <= 0.002f) continue;
                    int A = (int)(ca * 255f + 0.5f);
                    int R = SrgbLut[(int)(Math.Clamp(cr, 0, 1) * 1024f)] * A / 255, G = SrgbLut[(int)(Math.Clamp(cg, 0, 1) * 1024f)] * A / 255, B = SrgbLut[(int)(Math.Clamp(cb, 0, 1) * 1024f)] * A / 255;
                    px[y * pw + x] = A << 24 | R << 16 | G << 8 | B;
                }
            }
            if ((long)pw * ph > 40000) Parallel.For(0, ph, Row);
            else for (int y = 0; y < ph; y++) Row(y);
            return px;
        }

        static float Wrap(float t, int mode)
        {
            switch (mode)
            {
                case 0: t -= MathF.Floor(t); return t;
                case 1: t = MathF.Abs(t) % 2f; return t > 1 ? 2 - t : t;
                default: return t < 0 ? 0 : t > 1 ? 1 : t;
            }
        }

        static void Sample(byte[] d, int w, int h, float u, float v, bool repeatU, bool repeatV, out float r, out float g, out float b, out float a)
        {
            float fx = u * w - 0.5f, fy = v * h - 0.5f;
            int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
            float tx = fx - x0, ty = fy - y0;
            int x1 = x0 + 1, y1 = y0 + 1;
            if (repeatU) { x0 = ((x0 % w) + w) % w; x1 = ((x1 % w) + w) % w; } else { x0 = Math.Clamp(x0, 0, w - 1); x1 = Math.Clamp(x1, 0, w - 1); }
            if (repeatV) { y0 = ((y0 % h) + h) % h; y1 = ((y1 % h) + h) % h; } else { y0 = Math.Clamp(y0, 0, h - 1); y1 = Math.Clamp(y1, 0, h - 1); }
            int i00 = (y0 * w + x0) * 4, i10 = (y0 * w + x1) * 4, i01 = (y1 * w + x0) * 4, i11 = (y1 * w + x1) * 4;
            float w00 = (1 - tx) * (1 - ty) / 255f, w10 = tx * (1 - ty) / 255f, w01 = (1 - tx) * ty / 255f, w11 = tx * ty / 255f;
            r = d[i00] * w00 + d[i10] * w10 + d[i01] * w01 + d[i11] * w11;
            g = d[i00 + 1] * w00 + d[i10 + 1] * w10 + d[i01 + 1] * w01 + d[i11 + 1] * w11;
            b = d[i00 + 2] * w00 + d[i10 + 2] * w10 + d[i01 + 2] * w01 + d[i11 + 2] * w11;
            a = d[i00 + 3] * w00 + d[i10 + 3] * w10 + d[i01 + 3] * w01 + d[i11 + 3] * w11;
        }

        // -------------------------------------------------------------- text

        void DrawText(Graphics g, BuilPane pane, TextBoxMetrics.PaneState st, RectangleF rect, Matrix3x2 world, float alpha)
        {
            Laid? laid; int revealed = int.MaxValue;
            bool message = false;
            if (pane.Name == NamePane) laid = _name;
            else if (pane.Name == MessagePane && _s.Page is { } page)
            {
                laid = Layout(_a, page.Runs, st.FontH, st.CharSpace, st.LineSpace, rect.Width);
                revealed = _s.Revealed;
                message = true;
            }
            else return;
            if (laid == null || laid.Glyphs.Count == 0) return;
            // the message: its lines start at the same left edge, and the block they make sits in the middle of the
            // pane, so a line that is too long runs out on both sides (as in the game; see TextBoxApprox.CentreBlock)
            float left = rect.Left + (message && TextBoxApprox.CentreBlock ? (rect.Width - laid.Width) / 2 : 0);
            var white = pane.Material != null ? st.White : BuilColor.White;
            var normal = new BuilColor(st.Top.R * white.R, st.Top.G * white.G, st.Top.B * white.B, st.Top.A * white.A);
            float top = rect.Top + (rect.Height - laid.Height) / 2;      // centred vertically (see TextBoxApprox.LinePitch)
            var text = pane.Text!;
            var shadow = text.ShadowTop;

            if (shadow.A > 0.003f && (text.ShadowX != 0 || text.ShadowY != 0))
            {
                using var sb = new SolidBrush(ToColor(shadow, alpha * st.Top.A));
                var sw = Matrix3x2.CreateTranslation(text.ShadowX, -text.ShadowY) * world;
                foreach (var gl in laid.Glyphs) if (gl.Index < revealed) Fill(g, gl, left, top, sw, sb);
            }
            int lastColor = int.MinValue; SolidBrush? brush = null;
            try
            {
                foreach (var gl in laid.Glyphs)
                {
                    if (gl.Index >= revealed) continue;
                    // what runs out of the box is marked (the game would draw it over the window's edge)
                    int color = message && (left + gl.X < rect.Left - 0.5f || left + gl.Right > rect.Right + 0.5f) ? OverflowMark : gl.Color;
                    if (color != lastColor || brush == null)
                    {
                        brush?.Dispose();
                        brush = new SolidBrush(ToColor(color == OverflowMark ? TextBoxApprox.Overflow : color < 0 ? normal : TextBoxApprox.MarkupColor(color, normal, _truthText), alpha));
                        lastColor = color;
                    }
                    Fill(g, gl, left, top, world, brush);
                }
            }
            finally { brush?.Dispose(); }
        }

        static void Fill(Graphics g, LaidGlyph gl, float left, float top, Matrix3x2 world, Brush brush)
        {
            var src = gl.Glyph.Points;
            if (src.Length == 0) return;
            var m = Matrix3x2.CreateScale(gl.Scale) * Matrix3x2.CreateTranslation(left + gl.X, top + gl.Baseline) * world;
            var pts = new PointF[src.Length];
            for (int i = 0; i < src.Length; i++)
                pts[i] = new PointF(src[i].X * m.M11 + src[i].Y * m.M21 + m.M31, src[i].X * m.M12 + src[i].Y * m.M22 + m.M32);
            using var path = new GraphicsPath(pts, gl.Glyph.Types, FillMode.Winding);
            g.FillPath(brush, path);
        }

        static Color ToColor(BuilColor c, float alpha) =>
            Color.FromArgb((int)(Math.Clamp(c.A * alpha, 0, 1) * 255f + 0.5f), TextBoxApprox.ToSrgb(c.R), TextBoxApprox.ToSrgb(c.G), TextBoxApprox.ToSrgb(c.B));
    }

    // ------------------------------------------------------------------ text layout

    internal readonly record struct LaidGlyph(GlyphOutline Glyph, float X, float Baseline, float Scale, int Color, int Index, float Right);

    const int OverflowMark = int.MinValue + 1;

    public static TextBoxMetrics.MessageBox MessageArea(TextBoxAssets a, bool truth = false) => TextBoxMetrics.MessageArea(a, truth);

    /// How far a character the game's fonts lack moves the pen, in ems.
    public static float FallbackAdvance(char c) => TextBoxMetrics.FallbackAdvance(c);

    internal sealed class Laid
    {
        public List<LaidGlyph> Glyphs = [];
        public float Width, Height;
        public int Lines;
    }

    /// Sets runs: the written line breaks and nothing else (the game does not wrap; <paramref name="boxWidth"/> is
    /// not used to break lines, a line may come out wider), each line as tall as
    /// its largest text. Units are the text pane's own (the font size is the em height).
    internal static Laid Layout(TextBoxAssets a, IReadOnlyList<TextRun> runs, float fontSize, float charSpace, float lineSpace, float boxWidth)
    {
        var laid = new Laid();
        // characters with their style, split into lines
        var lines = new List<List<(char C, int Color, int Size, int Index)>> { new() };
        int index = 0;
        foreach (var r in runs)
            foreach (char c in r.Text)
            {
                if (c == '\n') lines.Add([]);
                else lines[^1].Add((c, r.Color, r.Size, index));
                index++;
            }
        float Advance(char c, int size)
        {
            float em = fontSize * size / 100f;
            return (a.Glyph(c) is { } g ? g.Glyph.Advance / g.Font.UnitsPerEm * em : Fallback(c).Advance / 1000f * em) + charSpace * size / 100f;
        }
        float y = 0, ascent = a.Font.Ascender / (float)Math.Max(1, a.Font.Ascender - a.Font.Descender);
        int lastSize = 100;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            int size = line.Count > 0 ? line.Max(c => c.Size) : lastSize;
            lastSize = line.Count > 0 ? line[^1].Size : lastSize;
            float h = fontSize * size / 100f, x = 0, baseline = y + h * ascent;
            foreach (var (c, color, sz, idx) in line)
            {
                float em = fontSize * sz / 100f;
                if (a.Glyph(c) is { } g)
                {
                    if (GameFontOutlines.For(g.Font).Outline(c) is { Empty: false } o)
                        laid.Glyphs.Add(new LaidGlyph(o, x, baseline, em / g.Font.UnitsPerEm, color, idx, x + Advance(c, sz) - charSpace * sz / 100f));
                }
                else { var f = Fallback(c); if (!f.Empty) laid.Glyphs.Add(new LaidGlyph(f, x, baseline, em / 1000f, color, idx, x + Advance(c, sz) - charSpace * sz / 100f)); }
                x += Advance(c, sz);
            }
            if (line.Count > 0) x -= charSpace * line[^1].Size / 100f;
            laid.Width = Math.Max(laid.Width, x);
            y += h + (i < lines.Count - 1 ? TextBoxApprox.LinePitch(h, lineSpace) - h : 0);
        }
        laid.Height = y; laid.Lines = lines.Count;
        return laid;
    }

    static readonly Dictionary<char, GlyphOutline> FallbackGlyphs = [];

    /// A character the game's fonts lack (the user typed it): drawn in a system face so that it shows at all.
    static GlyphOutline Fallback(char c)
    {
        lock (FallbackGlyphs)
        {
            if (FallbackGlyphs.TryGetValue(c, out var g)) return g;
            g = new GlyphOutline { Advance = char.IsWhiteSpace(c) || char.IsControl(c) ? 250 : 600 };
            if (!char.IsWhiteSpace(c) && !char.IsControl(c) && !char.IsSurrogate(c))
                try
                {
                    using var path = new GraphicsPath(FillMode.Winding);
                    using var family = new FontFamily("Segoe UI");
                    float ascent = 1000f * family.GetCellAscent(FontStyle.Regular) / family.GetEmHeight(FontStyle.Regular);
                    path.AddString(c.ToString(), family, 0, 1000f, new PointF(0, -ascent), StringFormat.GenericTypographic);
                    if (path.PointCount > 0)
                    {
                        g.Points = path.PathPoints; g.Types = path.PathTypes;
                        g.Advance = path.GetBounds().Right + 70;
                    }
                }
                catch (Exception) { /* no fallback face: the character is left out */ }
            return FallbackGlyphs[c] = g;
        }
    }
}
