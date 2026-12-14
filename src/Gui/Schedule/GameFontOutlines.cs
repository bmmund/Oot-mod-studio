using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using OotModStudio.Dialogue.TextBox;

namespace OotModStudio.Gui.Schedule;

/// One glyph's outline in font units (y down, origin on the baseline) and its GDI advance.
internal sealed class GlyphOutline
{
    public PointF[] Points = [];
    public byte[] Types = [];
    public float Advance;
    public bool Empty => Points.Length == 0;
}

/// Extracts vector outlines from a <see cref="GameFont"/> on Windows using GDI (which renders CFF, unlike GDI+):
/// the font is registered for this process only (AddFontMemResourceEx) and never written to disk. Lazily cached per
/// <see cref="GameFont"/> via <see cref="ConditionalWeakTable{TKey, TValue}"/>.
internal sealed class GameFontOutlines : IDisposable
{
    static readonly ConditionalWeakTable<GameFont, GameFontOutlines> Cache = new();

    public static GameFontOutlines For(GameFont font) => Cache.GetValue(font, static f => new GameFontOutlines(f));

    readonly string _name;
    readonly int _unitsPerEm;
    readonly ReadOnlyMemory<byte> _sfnt;
    readonly object _lock = new();
    readonly Dictionary<int, GlyphOutline?> _outlines = [];
    IntPtr _resource, _dc, _font, _oldFont;

    GameFontOutlines(GameFont font)
    {
        _name = font.Name;
        _unitsPerEm = font.UnitsPerEm;
        _sfnt = font.SfntBytes;
        Open();
    }

    ~GameFontOutlines() => Dispose();

    ReadOnlySpan<byte> Table(string tag)
    {
        var sfnt = _sfnt.Span;
        if (!GameFont.TryFindTableDirectory(sfnt, out int dir)) return default;
        int n = BinaryPrimitives.ReadUInt16BigEndian(sfnt[(dir + 4)..]);
        for (int i = 0; i < n; i++)
        {
            int e = dir + 12 + i * 16;
            if (Encoding.ASCII.GetString(sfnt.Slice(e, 4)) != tag) continue;
            int off = (int)BinaryPrimitives.ReadUInt32BigEndian(sfnt[(e + 8)..]);
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(sfnt[(e + 12)..]);
            return sfnt.Slice(off, len);
        }
        return default;
    }

    /// Family / full / PostScript names of the font (the names GDI may know it by), most likely first.
    List<string> FaceNames()
    {
        var names = new List<(int Rank, string Name)>();
        var t = Table("name");
        if (t.Length >= 6)
        {
            int count = BinaryPrimitives.ReadUInt16BigEndian(t[2..]), strings = BinaryPrimitives.ReadUInt16BigEndian(t[4..]);
            for (int i = 0; i < count && 6 + i * 12 + 12 <= t.Length; i++)
            {
                var r = t.Slice(6 + i * 12, 12);
                int platform = BinaryPrimitives.ReadUInt16BigEndian(r), nameId = BinaryPrimitives.ReadUInt16BigEndian(r[6..]);
                int len = BinaryPrimitives.ReadUInt16BigEndian(r[8..]), off = BinaryPrimitives.ReadUInt16BigEndian(r[10..]);
                int rank = nameId switch { 1 => 0, 16 => 1, 4 => 2, 6 => 3, _ => -1 };
                if (rank < 0 || strings + off + len > t.Length || len == 0) continue;
                var raw = t.Slice(strings + off, len);
                string s = platform is 0 or 3 ? Encoding.BigEndianUnicode.GetString(raw) : Encoding.Latin1.GetString(raw);
                if (s.Length is > 0 and < 32) names.Add((rank * 2 + (platform == 3 ? 0 : 1), s));
            }
        }
        var list = names.OrderBy(n => n.Rank).Select(n => n.Name).Distinct(StringComparer.Ordinal).ToList();
        if (!list.Contains(_name) && _name.Length < 32) list.Add(_name);
        return list;
    }

    void Open()
    {
        int len = _sfnt.Length;
        var mem = Marshal.AllocHGlobal(len);
        try
        {
            if (MemoryMarshal.TryGetArray(_sfnt, out var seg) && seg.Array != null)
                Marshal.Copy(seg.Array, seg.Offset, mem, seg.Count);
            else
            {
                var tmp = _sfnt.ToArray();
                Marshal.Copy(tmp, 0, mem, tmp.Length);
            }
            _resource = AddFontMemResourceEx(mem, (uint)len, IntPtr.Zero, out _);
        }
        finally { Marshal.FreeHGlobal(mem); }
        if (_resource == IntPtr.Zero) throw new InvalidOperationException($"Windows did not accept the game font {_name}.");
        _dc = CreateCompatibleDC(IntPtr.Zero);
        if (_dc == IntPtr.Zero) { Dispose(); throw new InvalidOperationException("No drawing context for the game font."); }
        foreach (string face in FaceNames())
        {
            // lfHeight = -unitsPerEm: one pixel per font unit, so unhinted outlines and advances are the design values
            var f = CreateFontW(-_unitsPerEm, 0, 0, 0, 400, 0, 0, 0, 1 /*DEFAULT_CHARSET*/, 0, 0, 4 /*ANTIALIASED*/, 0, face);
            if (f == IntPtr.Zero) continue;
            var old = SelectObject(_dc, f);
            if (IsOurs()) { _font = f; _oldFont = old; return; }
            SelectObject(_dc, old);
            DeleteObject(f);
        }
        Dispose();
        throw new InvalidOperationException($"Windows could not open the game font {_name}.");
    }

    /// The font selected into the DC is this file (GDI silently substitutes another face when a name is unknown).
    bool IsOurs()
    {
        var span = _sfnt.Span;
        uint size = GetFontData(_dc, 0, 0, null, 0);
        if (size != (uint)span.Length) return false;
        var head = new byte[Math.Min(256, span.Length)];
        if (GetFontData(_dc, 0, 0, head, (uint)head.Length) != (uint)head.Length) return false;
        return head.AsSpan().SequenceEqual(span[..head.Length]);
    }

    /// The vector outline of a character (BMP only); null when the font has none.
    public GlyphOutline? Outline(int codepoint)
    {
        if (codepoint is < 0 or > 0xFFFF) return null;
        lock (_lock)
        {
            if (_outlines.TryGetValue(codepoint, out var g)) return g;
            g = _dc == IntPtr.Zero ? null : Load((char)codepoint);
            _outlines[codepoint] = g;
            return g;
        }
    }

    GlyphOutline? Load(char ch)
    {
        var idx = new ushort[1];
        if (GetGlyphIndicesW(_dc, ch.ToString(), 1, idx, 1 /*GGI_MARK_NONEXISTING_GLYPHS*/) == 0xFFFFFFFF || idx[0] == 0xFFFF) return null;
        var mat = new MAT2 { eM11 = new FIXED { value = 1 }, eM22 = new FIXED { value = 1 } };
        const uint format = 3 /*GGO_BEZIER*/ | 0x0100 /*GGO_UNHINTED*/;
        uint size = GetGlyphOutlineW(_dc, ch, format, out var gm, 0, null, ref mat);
        if (size == 0xFFFFFFFF) return null;
        var glyph = new GlyphOutline { Advance = gm.gmCellIncX };
        if (size == 0) return glyph;
        var buf = new byte[size];
        if (GetGlyphOutlineW(_dc, ch, format, out gm, size, buf, ref mat) == 0xFFFFFFFF) return glyph;
        using var path = new GraphicsPath(FillMode.Winding);
        int off = 0;
        while (off + 16 <= buf.Length)
        {
            int cb = BitConverter.ToInt32(buf, off);
            if (cb < 16 || off + cb > buf.Length) break;
            int end = off + cb, p = off + 16;
            var start = Pt(buf, off + 8);
            var cur = start;
            path.StartFigure();
            while (p + 4 <= end)
            {
                int type = BitConverter.ToUInt16(buf, p), n = BitConverter.ToUInt16(buf, p + 2);
                p += 4;
                if (p + n * 8 > end) break;
                if (type == 1)
                    for (int i = 0; i < n; i++) { var q = Pt(buf, p + i * 8); path.AddLine(cur, q); cur = q; }
                else if (type == 2)
                    for (int i = 0; i + 1 < n; i++)
                    {
                        var c = Pt(buf, p + i * 8); var b = Pt(buf, p + (i + 1) * 8);
                        var e = i + 2 == n ? b : new PointF((c.X + b.X) / 2, (c.Y + b.Y) / 2);
                        path.AddBezier(cur, new PointF(cur.X + (c.X - cur.X) * 2 / 3, cur.Y + (c.Y - cur.Y) * 2 / 3), new PointF(e.X + (c.X - e.X) * 2 / 3, e.Y + (c.Y - e.Y) * 2 / 3), e);
                        cur = e;
                    }
                else if (type == 3)
                    for (int i = 0; i + 2 < n; i += 3) { var e = Pt(buf, p + (i + 2) * 8); path.AddBezier(cur, Pt(buf, p + i * 8), Pt(buf, p + (i + 1) * 8), e); cur = e; }
                p += n * 8;
            }
            path.CloseFigure();
            off = end;
        }
        if (path.PointCount > 0) { glyph.Points = path.PathPoints; glyph.Types = path.PathTypes; }
        return glyph;
    }

    // GDI outlines are y up; glyphs are kept y down
    static PointF Pt(byte[] b, int at) => new(Fixed(b, at), -Fixed(b, at + 4));
    static float Fixed(byte[] b, int at) => BitConverter.ToInt16(b, at + 2) + BitConverter.ToUInt16(b, at) / 65536f;

    public void Dispose()
    {
        lock (_lock)
        {
            if (_dc != IntPtr.Zero)
            {
                if (_font != IntPtr.Zero) { SelectObject(_dc, _oldFont); DeleteObject(_font); _font = IntPtr.Zero; }
                DeleteDC(_dc); _dc = IntPtr.Zero;
            }
            if (_resource != IntPtr.Zero) { RemoveFontMemResourceEx(_resource); _resource = IntPtr.Zero; }
        }
        GC.SuppressFinalize(this);
    }

    [StructLayout(LayoutKind.Sequential)] struct FIXED { public ushort fract; public short value; }
    [StructLayout(LayoutKind.Sequential)] struct MAT2 { public FIXED eM11, eM12, eM21, eM22; }
    [StructLayout(LayoutKind.Sequential)] struct GLYPHMETRICS { public uint gmBlackBoxX, gmBlackBoxY; public int gmptGlyphOriginX, gmptGlyphOriginY; public short gmCellIncX, gmCellIncY; }

    [DllImport("gdi32.dll")] static extern IntPtr AddFontMemResourceEx(IntPtr pbFont, uint cbFont, IntPtr pdv, out uint pcFonts);
    [DllImport("gdi32.dll")] static extern bool RemoveFontMemResourceEx(IntPtr h);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateFontW(int h, int w, int esc, int orient, int weight, uint italic, uint underline, uint strike, uint charset, uint outPrec, uint clipPrec, uint quality, uint pitch, string face);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern uint GetFontData(IntPtr hdc, uint table, uint offset, [Out] byte[]? buffer, uint cb);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern uint GetGlyphIndicesW(IntPtr hdc, string s, int c, [Out] ushort[] pgi, uint flags);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern uint GetGlyphOutlineW(IntPtr hdc, uint ch, uint format, out GLYPHMETRICS gm, uint cb, [Out] byte[]? buffer, ref MAT2 mat);
}
