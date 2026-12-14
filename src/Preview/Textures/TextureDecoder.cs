using System.Buffers.Binary;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;
using Syroot.NintenTools.NSW.Bntx;
using Syroot.NintenTools.NSW.Bntx.GFX;

namespace OotModStudio.Preview.Textures;

/// Decodes BNTX textures (mip 0, first array layer / depth slice) to RGBA8, top row first.
/// Pipeline: Tegra/Orin block-linear deswizzle (<see cref="TegraSwizzle"/>) -> block/pixel decode.
/// The colour values are left as stored: sRGB textures keep sRGB-encoded bytes and set <see cref="DecodedTexture.Srgb"/>.
/// Channel rules: BC4 / single-channel formats -> grey RGB with A=255; BC5 -> RG with B reconstructed as a unit normal Z.
public static class TextureDecoder
{
    /// Orin (Switch 2) block-linear layout. All OoT remake BNTX files report PlatformTarget "Ounc".
    public static bool IsOrin { get; set; } = true;

    static readonly object ParseLock = new();

    /// Parses a decompressed BNTX file. Syroot is not documented as thread-safe, so parsing is serialised (it is cheap).
    public static BntxFile ParseBntx(byte[] plainBntx)
    {
        lock (ParseLock) return new BntxFile(new MemoryStream(plainBntx, writable: false));
    }

    /// True when <paramref name="data"/> starts with the "BNTX" magic.
    public static bool IsBntx(ReadOnlySpan<byte> data) => data.Length >= 4 && data[0] == 'B' && data[1] == 'N' && data[2] == 'T' && data[3] == 'X';

    /// Decodes every texture of a decompressed BNTX file. Textures that cannot be decoded are skipped.
    public static IReadOnlyList<DecodedTexture> DecodeBntx(byte[] plainBntx)
    {
        var list = new List<DecodedTexture>();
        foreach (var t in ParseBntx(plainBntx).Textures)
            if (Decode(t) is { } d) list.Add(d);
        return list;
    }

    public static DecodedTexture? Decode(Texture tex) => Decode(tex, out _);

    /// Decodes mip 0 of the first array layer. Never throws; returns null and a reason on failure.
    public static DecodedTexture? Decode(Texture tex, out string? error)
    {
        try
        {
            error = null;
            if (tex.TextureData is not { Count: > 0 } || tex.TextureData[0] is not { Count: > 0 } || tex.TextureData[0][0] is not { Length: > 0 } data)
            { error = "texture has no image data"; return null; }
            int w = (int)tex.Width, h = (int)tex.Height, depth = (int)Math.Max(1, tex.Depth);
            if (w <= 0 || h <= 0 || w > 65536 || h > 65536 || (long)w * h > 1L << 28) { error = $"bad size {w}x{h}"; return null; }
            uint fmt = (uint)tex.Format;
            if (!TryGetFormatInfo(fmt, out var fi, out error)) return null;

            int bx = (w + fi.BlockW - 1) / fi.BlockW, by = (h + fi.BlockH - 1) / fi.BlockH;
            byte[] linear;
            bool linearTile = tex.TileMode.ToString().Contains("Linear", StringComparison.OrdinalIgnoreCase);
            if (linearTile)
            {
                int row = bx * fi.Bpb;
                int pitch = tex.Pitch >= row ? (int)tex.Pitch : row;
                linear = new byte[row * by];
                for (int y = 0; y < by && y * pitch + row <= data.Length; y++) Buffer.BlockCopy(data, y * pitch, linear, y * row, row);
            }
            else
            {
                int bhLog2 = (int)Math.Min(tex.BlockHeightLog2, 5);
                linear = Deswizzle(data, bx, by, depth, 1 << bhLog2, fi.Bpb, IsOrin);
            }
            var rgba = DecodeLinear(linear, fmt, w, h, out error);
            if (rgba == null) return null;
            bool singleChannel = fi.Family == Family.Bc4 || fi.Family == Family.Plain && PlainLayout(fmt >> 8, out var fl, out _) > 0 && fl.Length == 1;
            if (ApplyChannelSelectors && !singleChannel)
                ApplySelectors(rgba, [tex.ChannelRed, tex.ChannelGreen, tex.ChannelBlue, tex.ChannelAlpha], rebuildNormalZ: (fmt & 0xFF) != 0x06);
            return new DecodedTexture(tex.Name ?? "", w, h, rgba, (fmt & 0xFF) == 0x06, FormatName(fmt));
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    /// Apply the BNTX component selectors (ChannelRed/Green/Blue/Alpha) after decoding. With this on:
    /// two-channel normal maps (ASTC "R,A,0,1", BC5 "R,G,0,1") come out as X in R, Y in G and a reconstructed Z in B;
    /// grey masks ("R,R,R,R") come out grey with A=255; "R,R,R,G" (intensity+alpha) keeps G as alpha.
    /// Single-channel formats (BC4, R8, R16...) are always grey with A=255.
    public static bool ApplyChannelSelectors { get; set; } = true;

    static void ApplySelectors(byte[] rgba, ChannelType[] sel, bool rebuildNormalZ)
    {
        if (sel[0] == ChannelType.Red && sel[1] == ChannelType.Green && sel[2] == ChannelType.Blue && sel[3] == ChannelType.Alpha) return;
        static int Src(ChannelType c) => c switch { ChannelType.Red => 0, ChannelType.Green => 1, ChannelType.Blue => 2, ChannelType.Alpha => 3, ChannelType.Zero => -1, _ => -2 };
        int r = Src(sel[0]), g = Src(sel[1]), b = Src(sel[2]), a = Src(sel[3]);
        if (r >= 0 && r == g && g == b && a == r) a = -2;          // grey mask: R,R,R,R -> opaque grey
        bool normal = rebuildNormalZ && b == -1 && r >= 0 && g >= 0 && r != g;
        Parallel.For(0, (rgba.Length / 4 + 65535) / 65536, chunk =>
        {
            int end = Math.Min(rgba.Length, (chunk + 1) * 65536 * 4);
            for (int i = chunk * 65536 * 4; i < end; i += 4)
            {
                byte s0 = rgba[i], s1 = rgba[i + 1], s2 = rgba[i + 2], s3 = rgba[i + 3];
                byte Pick(int c) => c switch { 0 => s0, 1 => s1, 2 => s2, 3 => s3, -1 => (byte)0, _ => (byte)255 };
                byte nr = Pick(r), ng = Pick(g), nb = Pick(b), na = Pick(a);
                if (normal)
                {
                    float nx = nr / 127.5f - 1f, ny = ng / 127.5f - 1f;
                    float nz = MathF.Sqrt(Math.Max(0f, 1f - nx * nx - ny * ny));
                    nb = (byte)Math.Clamp((int)MathF.Round((nz + 1f) * 127.5f), 0, 255);
                }
                rgba[i] = nr; rgba[i + 1] = ng; rgba[i + 2] = nb; rgba[i + 3] = na;
            }
        });
    }

    /// Decodes linear (already deswizzled) mip-0 block data of the given NVN surface format into RGBA8.
    /// Returns null with a reason if the format is unsupported or the data is too short.
    public static byte[]? DecodeLinear(byte[] linear, uint surfaceFormat, int width, int height, out string? error)
    {
        error = null;
        if (!TryGetFormatInfo(surfaceFormat, out var fi, out error)) return null;
        int bx = (width + fi.BlockW - 1) / fi.BlockW, by = (height + fi.BlockH - 1) / fi.BlockH;
        long need = (long)bx * by * fi.Bpb;
        if (linear.Length < need) { error = $"data too short ({linear.Length} < {need} bytes)"; return null; }
        uint type = surfaceFormat >> 8, kind = surfaceFormat & 0xFF;
        try
        {
            switch (fi.Family)
            {
                case Family.Astc: return DecodeAstc(linear, fi.BlockW, fi.BlockH, width, height);
                case Family.Bc4: return DecodeBc4(linear, width, height, kind == 0x02);
                case Family.Bc5: return DecodeBc5(linear, width, height, kind == 0x02);
                case Family.Bcn: return DecodeBcn(linear, type, kind, width, height);
                case Family.Plain: return DecodePlain(linear, type, kind, fi.Bpb, width, height);
            }
        }
        catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}"; return null; }
        error = $"unsupported format {FormatName(surfaceFormat)}";
        return null;
    }

    /// Human-readable format name (Syroot enum name where defined, otherwise hex).
    public static string FormatName(uint surfaceFormat) =>
        Enum.IsDefined(typeof(SurfaceFormat), surfaceFormat) ? ((SurfaceFormat)surfaceFormat).ToString() : $"0x{surfaceFormat:X4}";

    // ------------------------------------------------------------------ formats

    enum Family { Astc, Bc4, Bc5, Bcn, Plain }
    readonly record struct FormatInfo(Family Family, int BlockW, int BlockH, int Bpb);

    static readonly (int W, int H)[] AstcBlocks =
        [(4, 4), (5, 4), (5, 5), (6, 5), (6, 6), (8, 5), (8, 6), (8, 8), (10, 5), (10, 6), (10, 8), (10, 10), (12, 10), (12, 12)];

    static bool TryGetFormatInfo(uint fmt, out FormatInfo fi, out string? error)
    {
        error = null;
        uint type = fmt >> 8, kind = fmt & 0xFF;
        fi = default;
        if (type >= 0x2D && type <= 0x3A) { var b = AstcBlocks[type - 0x2D]; fi = new(Family.Astc, b.W, b.H, 16); return true; }
        switch (type)
        {
            case 0x1A: fi = new(Family.Bcn, 4, 4, 8); return true;   // BC1
            case 0x1B: case 0x1C: case 0x20: fi = new(Family.Bcn, 4, 4, 16); return true;   // BC2, BC3, BC7
            case 0x1F: fi = new(Family.Bcn, 4, 4, 16); return true;  // BC6H
            case 0x1D: fi = new(Family.Bc4, 4, 4, 8); return true;
            case 0x1E: fi = new(Family.Bc5, 4, 4, 16); return true;
        }
        int bpp = PlainLayout(type, out _, out _);
        if (bpp > 0) { fi = new(Family.Plain, 1, 1, bpp); return true; }
        error = $"unsupported format {FormatName(fmt)}";
        return false;
    }

    // Channel 0..3 = R,G,B,A. Each entry: (channel, bits), packed from the least-significant bit up.
    static int PlainLayout(uint type, out (int Ch, int Bits)[] fields, out bool packedFloat)
    {
        packedFloat = false;
        (int, int)[] f;
        int bytes;
        switch (type)
        {
            case 0x01: f = [(0, 4), (1, 4)]; bytes = 1; break;                       // R4G4
            case 0x02: f = [(0, 8)]; bytes = 1; break;                               // R8
            case 0x03: f = [(0, 4), (1, 4), (2, 4), (3, 4)]; bytes = 2; break;       // R4G4B4A4
            case 0x04: f = [(3, 4), (2, 4), (1, 4), (0, 4)]; bytes = 2; break;       // A4B4G4R4
            case 0x05: f = [(0, 5), (1, 5), (2, 5), (3, 1)]; bytes = 2; break;       // R5G5B5A1
            case 0x06: f = [(3, 1), (2, 5), (1, 5), (0, 5)]; bytes = 2; break;       // A1B5G5R5
            case 0x07: f = [(0, 5), (1, 6), (2, 5)]; bytes = 2; break;               // R5G6B5
            case 0x08: f = [(2, 5), (1, 6), (0, 5)]; bytes = 2; break;               // B5G6R5
            case 0x09: f = [(0, 8), (1, 8)]; bytes = 2; break;                       // R8G8
            case 0x0A: f = [(0, 16)]; bytes = 2; break;                              // R16
            case 0x0B: f = [(0, 8), (1, 8), (2, 8), (3, 8)]; bytes = 4; break;       // R8G8B8A8
            case 0x0C: f = [(2, 8), (1, 8), (0, 8), (3, 8)]; bytes = 4; break;       // B8G8R8A8
            case 0x0D: f = []; bytes = 4; packedFloat = true; break;                 // R9G9B9E5
            case 0x0E: f = [(0, 10), (1, 10), (2, 10), (3, 2)]; bytes = 4; break;    // R10G10B10A2
            case 0x0F: f = [(0, 11), (1, 11), (2, 10)]; bytes = 4; packedFloat = true; break;  // R11G11B10F
            case 0x10: f = [(2, 10), (1, 11), (0, 11)]; bytes = 4; packedFloat = true; break;  // B10G11R11F
            case 0x11: f = [(0, 16), (1, 16)]; bytes = 4; break;                     // R16G16
            case 0x12: f = [(0, 24), (1, 8)]; bytes = 4; break;                      // R24G8 (depth/stencil, shown as grey depth)
            case 0x13: f = [(0, 32)]; bytes = 4; break;                              // R32
            case 0x14: f = [(0, 16), (1, 16), (2, 16), (3, 16)]; bytes = 8; break;   // R16G16B16A16
            // 0x15 (Syroot: R32_G8_X24 / D32_FLOAT_S8X24_UINT) is used by vertex-animation data textures (*_Vpp, *_Vrp).
            // Measured at 8 bytes per pixel; decoded as four 16-bit channels (half floats when kind is FLOAT). Best guess, data only.
            case 0x15: f = [(0, 16), (1, 16), (2, 16), (3, 16)]; bytes = 8; break;
            case 0x16: f = [(0, 32), (1, 32)]; bytes = 8; break;                     // R32G32
            case 0x17: f = [(0, 32), (1, 32), (2, 32)]; bytes = 12; break;           // R32G32B32
            case 0x18: f = [(0, 32), (1, 32), (2, 32), (3, 32)]; bytes = 16; break;  // R32G32B32A32
            case 0x3B: f = [(2, 5), (1, 5), (0, 5), (3, 1)]; bytes = 2; break;       // B5G5R5A1
            default: fields = []; return 0;
        }
        fields = f;
        return bytes;
    }

    // ------------------------------------------------------------------ deswizzle

    /// Block-linear -> linear blocks (first <paramref name="depth"/> slices).
    public static byte[] Deswizzle(byte[] swizzled, int widthInBlocks, int heightInBlocks, int depth, int blockHeight, int bytesPerBlock, bool isOrin) =>
        TegraSwizzle.DeswizzleBlockLinear(swizzled, widthInBlocks, heightInBlocks, depth, blockHeight, bytesPerBlock, isOrin);

    // ------------------------------------------------------------------ ASTC

    static byte[] DecodeAstc(byte[] blocks, int bw, int bh, int w, int h)
    {
        int bx = (w + bw - 1) / bw, by = (h + bh - 1) / bh;
        var outp = new byte[w * h * 4];
        Parallel.For(0, by, () => (Blk: new byte[16], Px: new int[144]), (row, _, st) =>
        {
            for (int col = 0; col < bx; col++)
            {
                Buffer.BlockCopy(blocks, (row * bx + col) * 16, st.Blk, 0, 16);
                try { ASTCDecoder.DecompressBlock(st.Blk, st.Px, bw, bh); }
                catch { Array.Fill(st.Px, unchecked((int)0xFFFF00FF)); }   // magenta marks a block the decoder rejected
                int x0 = col * bw, y0 = row * bh;
                int cw = Math.Min(bw, w - x0), ch = Math.Min(bh, h - y0);
                for (int y = 0; y < ch; y++)
                {
                    int o = ((y0 + y) * w + x0) * 4;
                    for (int x = 0; x < cw; x++, o += 4)
                    {
                        int p = st.Px[y * bw + x];
                        outp[o] = (byte)p; outp[o + 1] = (byte)(p >> 8); outp[o + 2] = (byte)(p >> 16); outp[o + 3] = (byte)(p >> 24);
                    }
                }
            }
            return st;
        }, _ => { });
        return outp;
    }

    // ------------------------------------------------------------------ BC

    static byte[] DecodeBcn(byte[] blocks, uint type, uint kind, int w, int h)
    {
        int pw = (w + 3) & ~3, ph = (h + 3) & ~3;
        var dec = new BcDecoder();
        dec.Options.IsParallel = (long)pw * ph >= 256 * 256;
        var outp = new byte[w * h * 4];
        if (type == 0x1F)
        {
            var hdr = dec.DecodeRawHdr(blocks, pw, ph, kind == 0x0A ? CompressionFormat.Bc6U : CompressionFormat.Bc6S);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    var c = hdr[y * pw + x]; int o = (y * w + x) * 4;
                    outp[o] = F2B(c.r); outp[o + 1] = F2B(c.g); outp[o + 2] = F2B(c.b); outp[o + 3] = 255;
                }
            return outp;
        }
        var fmt = type switch { 0x1A => CompressionFormat.Bc1WithAlpha, 0x1B => CompressionFormat.Bc2, 0x1C => CompressionFormat.Bc3, _ => CompressionFormat.Bc7 };
        var px = dec.DecodeRaw(blocks, pw, ph, fmt);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var c = px[y * pw + x]; int o = (y * w + x) * 4;
                outp[o] = c.r; outp[o + 1] = c.g; outp[o + 2] = c.b; outp[o + 3] = c.a;
            }
        return outp;
    }

    /// Decodes one BC4 (BC3 alpha style) block into 16 values (0..255).
    static void Bc4Block(ReadOnlySpan<byte> b, Span<byte> vals, bool snorm)
    {
        Span<int> pal = stackalloc int[8];
        int e0, e1;
        if (snorm)
        {
            // Signed endpoints in -127..127 (-128 clamps to -127); remapped to 0..255 for display.
            int s0 = Math.Max((sbyte)b[0], (sbyte)-127), s1 = Math.Max((sbyte)b[1], (sbyte)-127);
            e0 = s0; e1 = s1;
            pal[0] = e0; pal[1] = e1;
            if (e0 > e1) for (int i = 1; i < 7; i++) pal[i + 1] = ((7 - i) * e0 + i * e1) / 7;
            else { for (int i = 1; i < 5; i++) pal[i + 1] = ((5 - i) * e0 + i * e1) / 5; pal[6] = -127; pal[7] = 127; }
            for (int i = 0; i < 8; i++) pal[i] = (int)Math.Round((pal[i] + 127) * 255.0 / 254.0);
        }
        else
        {
            e0 = b[0]; e1 = b[1];
            pal[0] = e0; pal[1] = e1;
            if (e0 > e1) for (int i = 1; i < 7; i++) pal[i + 1] = ((7 - i) * e0 + i * e1 + 3) / 7;
            else { for (int i = 1; i < 5; i++) pal[i + 1] = ((5 - i) * e0 + i * e1 + 2) / 5; pal[6] = 0; pal[7] = 255; }
        }
        ulong bits = 0;
        for (int i = 0; i < 6; i++) bits |= (ulong)b[2 + i] << (8 * i);
        for (int i = 0; i < 16; i++) vals[i] = (byte)Math.Clamp(pal[(int)((bits >> (3 * i)) & 7)], 0, 255);
    }

    static byte[] DecodeBc4(byte[] blocks, int w, int h, bool snorm)
    {
        int bx = (w + 3) / 4, by = (h + 3) / 4;
        var outp = new byte[w * h * 4];
        Parallel.For(0, by, row =>
        {
            Span<byte> v = stackalloc byte[16];
            for (int col = 0; col < bx; col++)
            {
                Bc4Block(blocks.AsSpan((row * bx + col) * 8, 8), v, snorm);
                for (int y = 0; y < 4; y++)
                {
                    int py = row * 4 + y; if (py >= h) break;
                    for (int x = 0; x < 4; x++)
                    {
                        int pxx = col * 4 + x; if (pxx >= w) break;
                        int o = (py * w + pxx) * 4; byte g = v[y * 4 + x];
                        outp[o] = g; outp[o + 1] = g; outp[o + 2] = g; outp[o + 3] = 255;
                    }
                }
            }
        });
        return outp;
    }

    static byte[] DecodeBc5(byte[] blocks, int w, int h, bool snorm)
    {
        int bx = (w + 3) / 4, by = (h + 3) / 4;
        var outp = new byte[w * h * 4];
        Parallel.For(0, by, row =>
        {
            Span<byte> r = stackalloc byte[16];
            Span<byte> g = stackalloc byte[16];
            for (int col = 0; col < bx; col++)
            {
                int off = (row * bx + col) * 16;
                Bc4Block(blocks.AsSpan(off, 8), r, snorm);
                Bc4Block(blocks.AsSpan(off + 8, 8), g, snorm);
                for (int y = 0; y < 4; y++)
                {
                    int py = row * 4 + y; if (py >= h) break;
                    for (int x = 0; x < 4; x++)
                    {
                        int pxx = col * 4 + x; if (pxx >= w) break;
                        int o = (py * w + pxx) * 4, i = y * 4 + x;
                        float nx = r[i] / 127.5f - 1f, ny = g[i] / 127.5f - 1f;
                        float nz = MathF.Sqrt(Math.Max(0f, 1f - nx * nx - ny * ny));
                        outp[o] = r[i]; outp[o + 1] = g[i]; outp[o + 2] = (byte)Math.Clamp((int)MathF.Round((nz + 1f) * 127.5f), 0, 255); outp[o + 3] = 255;
                    }
                }
            }
        });
        return outp;
    }

    // ------------------------------------------------------------------ uncompressed

    static byte[] DecodePlain(byte[] data, uint type, uint kind, int bpp, int w, int h)
    {
        PlainLayout(type, out var fields, out bool packedFloat);
        var outp = new byte[w * h * 4];
        bool single = fields.Length == 1 || type == 0x12;   // grey for single-channel / depth
        Span<float> c = stackalloc float[4];
        for (int i = 0; i < w * h; i++)
        {
            var px = data.AsSpan(i * bpp, bpp);
            c[0] = 0; c[1] = 0; c[2] = 0; c[3] = 1;
            if (type == 0x0D)
            {
                uint v = BinaryPrimitives.ReadUInt32LittleEndian(px);
                float scale = MathF.Pow(2, (int)(v >> 27) - 15 - 9);
                c[0] = (v & 0x1FF) * scale; c[1] = ((v >> 9) & 0x1FF) * scale; c[2] = ((v >> 18) & 0x1FF) * scale;
            }
            else
            {
                int bit = 0;
                foreach (var (ch, bits) in fields)
                {
                    ulong raw = ReadBits(px, bit, bits);
                    c[ch] = packedFloat ? SmallFloat((uint)raw, bits) : Channel(raw, bits, kind);
                    bit += bits;
                }
            }
            int o = i * 4;
            if (single) { byte g = F2B(c[0]); outp[o] = g; outp[o + 1] = g; outp[o + 2] = g; outp[o + 3] = 255; }
            else { outp[o] = F2B(c[0]); outp[o + 1] = F2B(c[1]); outp[o + 2] = F2B(c[2]); outp[o + 3] = F2B(c[3]); }
        }
        return outp;
    }

    static ulong ReadBits(ReadOnlySpan<byte> px, int bitOffset, int bits)
    {
        int first = bitOffset >> 3, shift = bitOffset & 7;
        ulong acc = 0;
        int nbytes = (shift + bits + 7) >> 3;
        for (int i = 0; i < nbytes && first + i < px.Length; i++) acc |= (ulong)px[first + i] << (8 * i);
        return (acc >> shift) & (bits >= 64 ? ulong.MaxValue : (1UL << bits) - 1);
    }

    /// Normalised display value of one channel. kind: 1 UNORM, 2 SNORM, 3 UINT, 4 SINT, 5 FLOAT, 6 SRGB, 0xA UFLOAT.
    static float Channel(ulong raw, int bits, uint kind)
    {
        switch (kind)
        {
            case 0x02:
            {
                long s = (long)(raw << (64 - bits)) >> (64 - bits);
                float v = Math.Max(-1f, s / (float)((1L << (bits - 1)) - 1));
                return v * 0.5f + 0.5f;   // signed data (normals) remapped to 0..1 for display
            }
            case 0x03: return raw / 255f;
            case 0x04: return ((long)(raw << (64 - bits)) >> (64 - bits)) / 255f;
            case 0x05:
            case 0x0A:
                if (bits == 16) return (float)BitConverter.UInt16BitsToHalf((ushort)raw);
                if (bits == 32) return BitConverter.UInt32BitsToSingle((uint)raw);
                return raw / (float)((1UL << bits) - 1);
            default: return raw / (float)((1UL << bits) - 1);
        }
    }

    /// Unsigned 11-bit (5e6m) / 10-bit (5e5m) float.
    static float SmallFloat(uint v, int bits)
    {
        int mbits = bits - 5;
        uint m = v & ((1u << mbits) - 1), e = v >> mbits;
        if (e == 0) return m / (float)(1 << mbits) * MathF.Pow(2, -14);
        if (e == 31) return m == 0 ? float.PositiveInfinity : 0;
        return (1 + m / (float)(1 << mbits)) * MathF.Pow(2, (int)e - 15);
    }

    static byte F2B(float f) => float.IsNaN(f) ? (byte)0 : (byte)Math.Clamp((int)MathF.Round(f * 255f), 0, 255);
}
