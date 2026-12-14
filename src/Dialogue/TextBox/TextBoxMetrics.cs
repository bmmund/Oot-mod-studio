namespace OotModStudio.Dialogue.TextBox;

/// Pure layout metrics for the game's dialogue window, free of GDI+ / System.Drawing.
public static class TextBoxMetrics
{
    public const string MessagePane = "T_Message_00";

    /// The message text pane of the talk window as the layout has it: its size, the font's em height, and the
    /// spacing after characters and between lines.
    /// CentreX: where the pane's centre is, left (-) or right (+) of the canvas centre, with its parents' offsets
    /// added up (its own and its parents' scale and rotation are not applied: they are 1 and 0 for this pane).
    public readonly record struct MessageBox(float Width, float Height, float FontSize, float CharSpace, float LineSpace, float CentreX = 0);

    public static MessageBox MessageArea(TextBoxAssets a, bool truth = false)
    {
        var main = new LayoutInstance(a.Dialog, a, depth: 99);
        main.Apply("Type", TextBoxApprox.WindowType(truth, true));
        var pane = a.Dialog.Find(MessagePane) ?? throw new InvalidDataException("The talk window has no message text.");
        var st = main.S[pane.Index];
        float x = 0;
        for (int i = pane.Index, guard = 0; i >= 0 && i < a.Dialog.Panes.Count && guard < 64; i = a.Dialog.Panes[i].Parent, guard++) x += main.S[i].X;
        x += pane.OriginX switch { 0 => st.W / 2, 2 => -st.W / 2, _ => 0 };
        return new MessageBox(st.W, st.H, st.FontH, st.CharSpace, st.LineSpace, x);
    }

    /// Optional host hook for measuring characters absent from the game's fonts (returns ems); wired on Windows
    /// by <c>TextBoxPainter</c> to measure Segoe UI.
    internal static Func<char, float>? FallbackAdvanceHook { get; set; }

    /// How far a character the game's fonts lack moves the pen, in ems.
    public static float FallbackAdvance(char c) =>
        FallbackAdvanceHook?.Invoke(c) ?? (char.IsWhiteSpace(c) || char.IsControl(c) ? 0.25f : 0.6f);

    // ------------------------------------------------------------------ pane state

    internal sealed class PaneState
    {
        public float X, Y, Sx, Sy, Rot, W, H, Alpha;
        public bool Visible;
        public BuilColor White, Black, Top, Bottom;
        public BuilTexSrt[] Srt = [];
        public float FontW, FontH, CharSpace, LineSpace;
    }

    /// One layout with its animated values.
    internal sealed class LayoutInstance
    {
        public readonly BuilLayout L;
        public readonly PaneState[] S;
        public readonly Dictionary<int, LayoutInstance> Parts = [];

        public LayoutInstance(BuilLayout l, TextBoxAssets a, int depth = 0)
        {
            L = l;
            S = new PaneState[l.Panes.Count];
            for (int i = 0; i < S.Length; i++)
            {
                var p = l.Panes[i];
                var st = new PaneState { X = p.X, Y = p.Y, Sx = p.ScaleX, Sy = p.ScaleY, Rot = p.Rotation, W = p.Width, H = p.Height, Alpha = p.Alpha, Visible = p.Visible };
                if (p.Material is { } m)
                {
                    st.White = m.White; st.Black = m.Black;
                    st.Srt = m.Srt.Select(x => new BuilTexSrt { ScaleX = x.ScaleX, ScaleY = x.ScaleY, TransX = x.TransX, TransY = x.TransY, Rotation = x.Rotation }).ToArray();
                }
                if (p.Text is { } t) { st.FontW = t.SizeW; st.FontH = t.SizeH; st.CharSpace = t.CharSpace; st.LineSpace = t.LineSpace; st.Top = t.Top; st.Bottom = t.Bottom; }
                S[i] = st;
                if (p.Part is { } part && depth < 4 && a.Layouts.TryGetValue(part.Layout, out var pl)) Parts[i] = new LayoutInstance(pl, a, depth + 1);
            }
        }

        public void Apply(string animation, float frame)
        {
            if (!L.Animations.TryGetValue(animation, out var an)) return;
            if (an.Loop && an.Frames > 0) { frame %= an.Frames; if (frame < 0) frame += an.Frames; }
            else frame = Math.Clamp(frame, 0, an.Frames);
            foreach (var t in an.Targets)
            {
                var st = S[t.Pane];
                for (int c = 0; c < t.Offsets.Length; c++)
                {
                    float f = frame;
                    // a looping curve whose keys start before frame 0: those keys are the end of the loop
                    if (an.Loop && t.Curves[c] is { Times.Length: > 0 } cu && cu.Times[0] < 0 && f - an.Frames >= cu.Times[0]) f -= an.Frames;
                    Set(st, t, t.Offsets[c], t.Eval(c, f));
                }
            }
        }

        static void Set(PaneState st, BuilTarget t, int off, float v)
        {
            if (!t.PaneLevel)
            {
                if (t.Slot >= st.Srt.Length) return;
                var srt = st.Srt[t.Slot];
                switch (t.Property)
                {
                    case BuilProp.TexScale: if (off == 0) srt.ScaleX = v; else if (off == 4) srt.ScaleY = v; break;
                    case BuilProp.TexTranslate: if (off == 0) srt.TransX = v; else if (off == 4) srt.TransY = v; break;
                    case BuilProp.TexRotate: if (off == 0) srt.Rotation = v; break;
                }
                return;
            }
            switch (t.Property)
            {
                case BuilProp.Scale: if (off == 0) st.Sx = v; else if (off == 4) st.Sy = v; break;
                case BuilProp.Translate: if (off == 0) st.X = v; else if (off == 4) st.Y = v; break;
                case BuilProp.Rotate: if (off == 8) st.Rot = v; break;
                case BuilProp.Size: if (off == 0) st.W = v; else if (off == 4) st.H = v; break;
                case BuilProp.Visible: st.Visible = v >= 0.5f; break;
                case BuilProp.Alpha: st.Alpha = v; break;
                case BuilProp.WhiteColor: st.White = With(st.White, off, v); break;
                case BuilProp.BlackColor: st.Black = With(st.Black, off, v); break;
                case BuilProp.TextColorTop: st.Top = With(st.Top, off, v); break;
                case BuilProp.TextColorBottom: st.Bottom = With(st.Bottom, off, v); break;
                case BuilProp.FontSize: if (off == 0) st.FontW = v; else if (off == 4) st.FontH = v; break;
                case BuilProp.CharSpace: st.CharSpace = v; break;
                case BuilProp.LineSpace: st.LineSpace = v; break;
            }
        }

        static BuilColor With(BuilColor c, int off, float v) => off switch { 0 => c with { R = v }, 4 => c with { G = v }, 8 => c with { B = v }, 12 => c with { A = v }, _ => c };
    }
}
