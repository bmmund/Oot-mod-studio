using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;
using OotModStudio.Preview.Textures;
using OotModStudio.Workspace;

namespace OotModStudio.Import.Materials;

/// An RGBA8 image, top row first.
public sealed record RgbaImage(int W, int H, byte[] Rgba)
{
    string? _hash;
    /// Content hash (size + pixels): identical images share one texture.
    public string Hash => _hash ??= $"{W}x{H}:" + Convert.ToHexString(SHA256.HashData(Rgba))[..32];

    /// A solid image of one colour (sRGB bytes).
    public static RgbaImage Solid(byte r, byte g, byte b, byte a = 255, int size = 8)
    {
        var px = new byte[size * size * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = r; px[i + 1] = g; px[i + 2] = b; px[i + 3] = a; }
        return new RgbaImage(size, size, px);
    }

    /// The cut-off that keeps as much of the image visible as its alpha covers on average. A file drawn with soft or
    /// dithered alpha (Blender's "Dithered"/hashed eyebrows and lashes: each pixel shows with probability alpha) loses
    /// most of its strands under the game's hard 0.5 test; at this cut-off the cut-out covers the same area.
    public float CoverageCutoff()
    {
        var hist = new int[256];
        long sum = 0; int n = W * H;
        for (int i = 3; i < Rgba.Length; i += 4) { hist[Rgba[i]]++; sum += Rgba[i]; }
        if (n == 0) return 0.5f;
        long want = (long)Math.Round(sum / 255.0);        // texels a hashed draw shows on average
        long covered = 0;
        for (int a = 255; a >= 1; a--)
        {
            covered += hist[a];
            if (covered >= want) return Math.Clamp(a / 255f, 0.05f, 0.95f);
        }
        return 0.05f;
    }

    /// The cut-off whose cut-out best overlaps <paramref name="reference"/>'s (the made-from character's texture at its
    /// own cut-off), sampled on a grid; with the overlap (intersection over union, 0..1). A baked or repainted copy of a
    /// game cut-out (eyelashes, brows) keeps the game's strand coverage this way.
    public (float Cutoff, float Overlap) MatchingCutoff(RgbaImage reference, float referenceCutoff)
    {
        const int G = 128;
        var mine = new byte[G * G]; var theirs = new bool[G * G];
        int refA = (int)MathF.Round(referenceCutoff * 255);
        for (int y = 0; y < G; y++)
            for (int x = 0; x < G; x++)
            {
                mine[y * G + x] = Rgba[((y * H / G) * W + x * W / G) * 4 + 3];
                theirs[y * G + x] = reference.Rgba[((y * reference.H / G) * reference.W + x * reference.W / G) * 4 + 3] >= refA;
            }
        var ious = new List<(int A, float Iou)>();
        for (int a = 8; a <= 240; a += 4)
        {
            int inter = 0, uni = 0;
            for (int i = 0; i < mine.Length; i++) { bool m = mine[i] >= a; if (m && theirs[i]) inter++; if (m || theirs[i]) uni++; }
            ious.Add((a, uni == 0 ? 0 : inter / (float)uni));
        }
        float best = ious.Max(x => x.Iou);
        // the highest cut-off that overlaps as well: crisp strands, no faint fringe from the soft edges
        int pick = ious.Where(x => x.Iou >= best - 0.01f).Max(x => x.A);
        return (pick / 255f, best);
    }

    /// More than half of it shows nothing at all, and something in it shows clearly.
    public bool IsMostlyEmpty()
    {
        int clear = 0, shown = 0; for (int i = 3; i < Rgba.Length; i += 4) if (Rgba[i] < 5) clear++; else if (Rgba[i] >= 160) shown++;
        return clear > W * H / 2 && shown > W * H / 500;
    }

    /// True when some texels are clearly transparent (more than 0.2 % below half alpha): a cut-out image. One that is solid
    /// nowhere keeps something else in its alpha (how the skin shines, on Pokémon Masters' sheets): cut by it, the body was gone.
    public bool HasTransparency()
    {
        int solid = 0, clear = 0; for (int i = 3; i < Rgba.Length; i += 4) if (Rgba[i] >= 250) solid++; else if (Rgba[i] < 5) clear++;
        if (clear > 0 && solid < W * H / 200) return false;
        int n = 0, total = W * H;
        for (int i = 3; i < Rgba.Length; i += 4) if (Rgba[i] < 128 && ++n > total / 500) return true;
        return false;
    }
}

/// The one image decoder of the import: PNG, JPG, BMP, GIF, TIFF (via <see cref="ImageCodec"/>), TGA and DDS (read here), PSD and
/// WebP (converted to PNG by headless Blender, cached). Never throws; returns null and a reason when it can't read.
public static class ImageFiles
{
    public static readonly string[] Extensions = FileIdentification.ImageExtensions;

    public static RgbaImage? Load(string file, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(file)) { error = "file not found"; return null; }
            string ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is ".psd" or ".webp")
            {
                var png = ConvertWithBlender(file, out error);
                return png == null ? null : Decode(File.ReadAllBytes(png), out error);
            }
            return Decode(File.ReadAllBytes(file), out error, ext);
        }
        catch (Exception e) { error = e.Message; return null; }
    }

    /// Decodes image bytes (embedded textures, files). <paramref name="hintExt"/> helps formats without a magic (TGA).
    public static RgbaImage? Decode(byte[] data, out string? error, string? hintExt = null)
    {
        error = null;
        try
        {
            if (data.Length >= 4 && data[0] == 'D' && data[1] == 'D' && data[2] == 'S' && data[3] == ' ') return DecodeDds(data, out error);
            bool known = data.Length >= 4 && (data[0] == 0x89 && data[1] == 'P' || data[0] == 0xFF && data[1] == 0xD8 || data[0] == 'B' && data[1] == 'M'
                         || data[0] == 'G' && data[1] == 'I' || data[0] == 'I' && data[1] == 'I' || data[0] == 'M' && data[1] == 'M');
            if (!known && (hintExt == ".tga" || LooksLikeTga(data))) return DecodeTga(data, out error);
            if (data.Length >= 4 && data[0] == '8' && data[1] == 'B' && data[2] == 'P' && data[3] == 'S') { error = "PSD needs converting (save it as PNG, or install Blender)"; return null; }
            if (data.Length >= 12 && data[0] == 'R' && data[1] == 'I' && data[8] == 'W' && data[9] == 'E') { error = "WebP needs converting (save it as PNG, or install Blender)"; return null; }
            return DecodeHost(data, out error);
        }
        catch (Exception e) { error = e.Message; return null; }
    }

    static RgbaImage? DecodeHost(byte[] data, out string? error)
    {
        error = null;
        if (!ImageCodec.HasDecoder) { error = "no image decoder is registered on this host"; return null; }
        try
        {
            if (ImageCodec.Decode(data) is not { } d) { error = "unreadable image"; return null; }
            return new RgbaImage(d.Width, d.Height, d.Rgba);
        }
        catch (Exception e) { error = $"unreadable image ({e.Message})"; return null; }
    }

    // ------------------------------------------------------------------ TGA

    static bool LooksLikeTga(byte[] d) =>
        d.Length > 18 && d[1] <= 1 && d[2] is 1 or 2 or 3 or 9 or 10 or 11 && d[16] is 8 or 15 or 16 or 24 or 32 && BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(12)) > 0;

    /// Truevision TGA: colour-mapped, true-colour and grey, plain or RLE, 8/15/16/24/32 bits, either origin.
    public static RgbaImage? DecodeTga(byte[] d, out string? error)
    {
        error = null;
        if (d.Length < 18) { error = "TGA too short"; return null; }
        int idLen = d[0], cmapType = d[1], type = d[2];
        int cmapFirst = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(3)), cmapLen = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(5)), cmapBits = d[7];
        int w = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(12)), h = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(14));
        int bpp = d[16], desc = d[17];
        if (w == 0 || h == 0) { error = "TGA has no size"; return null; }
        bool rle = type >= 9; int kind = type & 7;   // 1 colour-mapped, 2 true colour, 3 grey
        if (kind is not (1 or 2 or 3)) { error = $"TGA type {type} not supported"; return null; }
        int pos = 18 + idLen;
        byte[][]? palette = null;
        if (cmapType == 1)
        {
            int eb = (cmapBits + 7) / 8;
            palette = new byte[cmapFirst + cmapLen][];
            for (int i = 0; i < cmapLen; i++) { palette[cmapFirst + i] = Px(d, pos, cmapBits, false); pos += eb; }
        }
        int bytesPer = (bpp + 7) / 8;
        var outp = new byte[w * h * 4];
        int count = w * h, n = 0;
        byte[] Read()
        {
            if (pos + bytesPer > d.Length) throw new InvalidDataException("TGA data ends early");
            byte[] c;
            if (kind == 1)
            {
                int idx = bytesPer == 1 ? d[pos] : BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(pos));
                c = palette != null && idx < palette.Length && palette[idx] != null ? palette[idx] : [0, 0, 0, 255];
            }
            else c = Px(d, pos, bpp, kind == 3);
            pos += bytesPer;
            return c;
        }
        void Put(byte[] c) { if (n < count) { Buffer.BlockCopy(c, 0, outp, n * 4, 4); n++; } }
        while (n < count)
        {
            if (!rle) { Put(Read()); continue; }
            int hdr = d[pos++];
            int run = (hdr & 0x7F) + 1;
            if ((hdr & 0x80) != 0) { var c = Read(); for (int i = 0; i < run; i++) Put(c); }
            else for (int i = 0; i < run; i++) Put(Read());
        }
        // TGA rows go bottom-up unless descriptor bit 5 is set; bit 4 mirrors horizontally
        bool topDown = (desc & 0x20) != 0, rightToLeft = (desc & 0x10) != 0;
        var img = new byte[outp.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int sy = topDown ? y : h - 1 - y, sx = rightToLeft ? w - 1 - x : x;
                Buffer.BlockCopy(outp, (sy * w + sx) * 4, img, (y * w + x) * 4, 4);
            }
        // 32-bit files with an all-zero alpha channel (common from old tools) are opaque
        if (bpp == 32 && (desc & 0x0F) == 0) { bool allZero = true; for (int i = 3; i < img.Length; i += 4) if (img[i] != 0) { allZero = false; break; } if (allZero) for (int i = 3; i < img.Length; i += 4) img[i] = 255; }
        return new RgbaImage(w, h, img);

        static byte[] Px(byte[] d, int p, int bits, bool grey)
        {
            switch (bits)
            {
                case 8: return grey ? [d[p], d[p], d[p], 255] : [d[p], d[p], d[p], 255];
                case 15:
                case 16:
                {
                    int v = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(p));
                    if (grey) return [d[p], d[p], d[p], d[p + 1]];   // 8-bit grey + 8-bit alpha
                    byte r = (byte)(((v >> 10) & 31) * 255 / 31), g = (byte)(((v >> 5) & 31) * 255 / 31), b = (byte)((v & 31) * 255 / 31);
                    return [r, g, b, bits == 16 && (v & 0x8000) == 0 ? (byte)255 : (byte)255];
                }
                case 24: return [d[p + 2], d[p + 1], d[p], 255];
                case 32: return [d[p + 2], d[p + 1], d[p], d[p + 3]];
                default: throw new InvalidDataException($"TGA {bits}-bit pixels not supported");
            }
        }
    }

    // ------------------------------------------------------------------ DDS

    /// DirectDraw Surface, mip 0: BC1-BC7 (DXT1/3/5, ATI1/2, DX10 headers), BC6H (HDR, clipped to 0..1), R8, R8G8 and
    /// uncompressed 8/16/24/32-bit RGB(A). The bytes are taken as they are stored: whether they are sRGB colour or linear
    /// data is the texture's use (see <see cref="DdsColourSpace"/> for what the file itself says).
    public static RgbaImage? DecodeDds(byte[] d, out string? error)
    {
        error = null;
        if (d.Length < 128 || BinaryPrimitives.ReadUInt32LittleEndian(d) != 0x20534444) { error = "not a DDS file"; return null; }
        int h = (int)U(12), w = (int)U(16);
        uint pfFlags = U(80), fourCc = U(84), rgbBits = U(88), rMask = U(92), gMask = U(96), bMask = U(100), aMask = U(104);
        int data = 128;
        CompressionFormat? bc = null;
        string cc = Encoding.ASCII.GetString(d, 84, 4);
        if ((pfFlags & 4) != 0)
        {
            switch (cc)
            {
                case "DXT1": bc = CompressionFormat.Bc1WithAlpha; break;
                case "DXT2": case "DXT3": bc = CompressionFormat.Bc2; break;
                case "DXT4": case "DXT5": bc = CompressionFormat.Bc3; break;
                case "ATI1": case "BC4U": bc = CompressionFormat.Bc4; break;
                case "ATI2": case "BC5U": bc = CompressionFormat.Bc5; break;
                case "DX10":
                {
                    if (d.Length < 148) { error = "DDS DX10 header missing"; return null; }
                    uint dxgi = U(128);
                    data = 148;
                    bc = dxgi switch
                    {
                        70 or 71 or 72 => CompressionFormat.Bc1WithAlpha, 73 or 74 or 75 => CompressionFormat.Bc2, 76 or 77 or 78 => CompressionFormat.Bc3,
                        79 or 80 or 81 => CompressionFormat.Bc4, 82 or 83 or 84 => CompressionFormat.Bc5, 97 or 98 or 99 => CompressionFormat.Bc7,
                        _ => null,
                    };
                    if (dxgi is 95 or 96)   // BC6H: HDR colour, linear light; clipped to 0..1 and stored as sRGB bytes
                    {
                        int hb = ((w + 3) / 4) * ((h + 3) / 4) * 16;
                        if (data + hb > d.Length) { error = "DDS data ends early"; return null; }
                        var hdr = new BcDecoder().DecodeRawHdr(d.AsSpan(data, hb).ToArray(), w, h, dxgi == 95 ? CompressionFormat.Bc6U : CompressionFormat.Bc6S);
                        var o6 = new byte[w * h * 4];
                        for (int i = 0; i < w * h; i++)
                        {
                            o6[i * 4] = ColourMath.SrgbByte(hdr[i].r); o6[i * 4 + 1] = ColourMath.SrgbByte(hdr[i].g); o6[i * 4 + 2] = ColourMath.SrgbByte(hdr[i].b); o6[i * 4 + 3] = 255;
                        }
                        return new RgbaImage(w, h, o6);
                    }
                    if (bc == null)
                    {
                        if (dxgi is 61) { rgbBits = 8; rMask = 0xFF; gMask = bMask = aMask = 0; pfFlags = 0x20000; break; }       // R8: grey
                        if (dxgi is 49) { rgbBits = 16; rMask = 0xFF; gMask = 0xFF00; bMask = aMask = 0; pfFlags = 0x40; break; }  // R8G8: R, G, B 0
                        if (dxgi is 28 or 29) { rgbBits = 32; rMask = 0xFF; gMask = 0xFF00; bMask = 0xFF0000; aMask = 0xFF000000; pfFlags = 0x41; break; }
                        if (dxgi is 87 or 91) { rgbBits = 32; rMask = 0xFF0000; gMask = 0xFF00; bMask = 0xFF; aMask = 0xFF000000; pfFlags = 0x41; break; }
                        error = $"DDS format DXGI {dxgi} not supported"; return null;
                    }
                    break;
                }
                default: error = $"DDS compression {cc} not supported"; return null;
            }
        }
        if (bc is { } f)
        {
            int blocks = ((w + 3) / 4) * ((h + 3) / 4) * (f is CompressionFormat.Bc1WithAlpha or CompressionFormat.Bc4 ? 8 : 16);
            if (data + blocks > d.Length) { error = "DDS data ends early"; return null; }
            var px = new BcDecoder().DecodeRaw(d.AsSpan(data, blocks).ToArray(), w, h, f);
            var rgba = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++) { rgba[i * 4] = px[i].r; rgba[i * 4 + 1] = px[i].g; rgba[i * 4 + 2] = px[i].b; rgba[i * 4 + 3] = px[i].a; }
            if (f == CompressionFormat.Bc4) for (int i = 0; i < w * h; i++) { rgba[i * 4 + 1] = rgba[i * 4 + 2] = rgba[i * 4]; rgba[i * 4 + 3] = 255; }
            return new RgbaImage(w, h, rgba);
        }
        // uncompressed: masks describe the channels
        int bytes = (int)rgbBits / 8;
        if (bytes is < 1 or > 4) { error = $"DDS {rgbBits}-bit pixels not supported"; return null; }
        if (data + w * h * bytes > d.Length) { error = "DDS data ends early"; return null; }
        bool lum = (pfFlags & 0x20000) != 0, hasAlpha = (pfFlags & 1) != 0 || (pfFlags & 2) != 0;
        var o = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            uint v = 0;
            for (int k = 0; k < bytes; k++) v |= (uint)d[data + i * bytes + k] << (8 * k);
            byte r = Ch(v, rMask), g = lum ? r : Ch(v, gMask), b = lum ? r : Ch(v, bMask);
            byte a = hasAlpha && aMask != 0 ? Ch(v, aMask) : (byte)255;
            if ((pfFlags & 2) != 0 && rMask == 0) { r = g = b = 255; }   // alpha-only
            o[i * 4] = r; o[i * 4 + 1] = g; o[i * 4 + 2] = b; o[i * 4 + 3] = a;
        }
        return new RgbaImage(w, h, o);

        uint U(int at) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(at));
        static byte Ch(uint v, uint mask)
        {
            if (mask == 0) return 0;
            int shift = System.Numerics.BitOperations.TrailingZeroCount(mask);
            uint max = mask >> shift;
            return (byte)(((v & mask) >> shift) * 255 / max);
        }
    }

    /// What a DDS file says about its own colour space: its format name, sRGB (true), linear (false) or not said
    /// (null: the old DX9 headers can't say), and how many mip levels it carries. Null when it isn't a DDS.
    public static (string Format, bool? Srgb, int Mips)? DdsColourSpace(byte[] d)
    {
        if (d.Length < 128 || BinaryPrimitives.ReadUInt32LittleEndian(d) != 0x20534444) return null;
        int mips = Math.Max(1, (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(28)));
        string cc = Encoding.ASCII.GetString(d, 84, 4);
        if ((BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(80)) & 4) == 0 || cc != "DX10" || d.Length < 148) return (cc.Trim((char)0) is { Length: > 0 } c && (BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(80)) & 4) != 0 ? c : "uncompressed", null, mips);
        uint dxgi = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(128));
        bool? srgb = dxgi switch
        {
            29 or 72 or 75 or 78 or 91 or 93 or 99 => true,
            28 or 71 or 74 or 77 or 80 or 81 or 83 or 84 or 87 or 88 or 98 or 61 or 49 or 95 or 96 => false,
            _ => null,
        };
        return ($"DXGI {dxgi}", srgb, mips);
    }

    // ------------------------------------------------------------------ PSD / WebP via Blender

    const string ConvertScript = """
        import bpy, sys
        a = sys.argv[sys.argv.index('--') + 1:]
        img = bpy.data.images.load(a[0])
        img.filepath_raw = a[1]
        img.file_format = 'PNG'
        img.save()
        print('OOT_IMAGE_OK')
        """;

    /// Converts an image Blender can read (PSD, WebP) to PNG; cached by path and modification time. Null when it can't.
    static string? ConvertWithBlender(string file, out string? error)
    {
        error = null;
        if (Source.BlendConverter.FindBlender() == null) { error = $"{Path.GetExtension(file).TrimStart('.').ToUpperInvariant()} images are converted by Blender, which wasn't found (save it as PNG instead)"; return null; }
        var fi = new FileInfo(file);
        string dir = Path.Combine(AppPaths.Local, "image_cache");
        Directory.CreateDirectory(dir);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{fi.FullName.ToLowerInvariant()}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}")))[..16];
        string png = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(file)}_{key}.png");
        if (File.Exists(png) && new FileInfo(png).Length > 0) return png;
        string script = Path.Combine(dir, "convert_image.py");
        File.WriteAllText(script, ConvertScript.Replace("\r\n", "\n"));
        try
        {
            Repair.BlenderRuns.Run(["-b", "--factory-startup", "--python", script, "--", fi.FullName, png], "OOT_IMAGE_OK", png, "Blender couldn't convert the image", TimeSpan.FromMinutes(2));
            return png;
        }
        catch (Exception e) { error = e.Message; return null; }
    }
}

/// Colour-space arithmetic for base colours: images are sRGB bytes, modelling-tool colours (Blender's Base Color,
/// glTF baseColorFactor, FBX diffuse) are linear.
public static class ColourMath
{
    public static float ToLinear(float s) => s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    public static float ToSrgb(float l) { l = Math.Clamp(l, 0, 1); return l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(l, 1 / 2.4f) - 0.055f; }
    public static byte SrgbByte(float linear) => (byte)Math.Clamp((int)MathF.Round(ToSrgb(linear) * 255), 0, 255);
    /// Linear value of every sRGB byte.
    public static readonly float[] LinearLut = Enumerable.Range(0, 256).Select(i => ToLinear(i / 255f)).ToArray();

    /// White and Blender's default grey (0.8) mean "not set" - with full alpha: a factor that makes the material
    /// see-through (alpha below 1) is set (COL-TINT: its alpha used to be ignored).
    public static bool IsUnset(System.Numerics.Vector4 c) =>
        c.W > 0.996f && MathF.Abs(c.X - c.Y) < 0.004f && MathF.Abs(c.Y - c.Z) < 0.004f && (c.X > 0.996f || MathF.Abs(c.X - 0.8f) < 0.004f);

    /// Exactly Blender's default Base Color grey (0.8, 0.8, 0.8, 1): "not set" in front of an image, but the material's
    /// real colour when it has nothing else (an untextured Blender part keeps its light grey, not the app's neutral grey).
    public static bool IsDefaultGrey(System.Numerics.Vector4 c) =>
        c.W > 0.996f && MathF.Abs(c.X - 0.8f) < 0.004f && MathF.Abs(c.Y - 0.8f) < 0.004f && MathF.Abs(c.Z - 0.8f) < 0.004f;

    /// Multiplies an sRGB image by a linear colour, in linear space (so a 50 % tint halves the light, not the bytes);
    /// alpha (linear by definition) is multiplied by the colour's alpha, as glTF's baseColorFactor does.
    public static RgbaImage Tint(RgbaImage img, System.Numerics.Vector4 linear)
    {
        var lut = LinearLut;
        var px = (byte[])img.Rgba.Clone();
        bool alpha = linear.W < 0.998f;
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = SrgbByte(lut[px[i]] * linear.X);
            px[i + 1] = SrgbByte(lut[px[i + 1]] * linear.Y);
            px[i + 2] = SrgbByte(lut[px[i + 2]] * linear.Z);
            if (alpha) px[i + 3] = (byte)Math.Clamp((int)MathF.Round(px[i + 3] * Math.Clamp(linear.W, 0, 1)), 0, 255);
        }
        return new RgbaImage(img.W, img.H, px);
    }

    /// A solid image of a linear colour.
    public static RgbaImage Solid(System.Numerics.Vector3 linear) => RgbaImage.Solid(SrgbByte(linear.X), SrgbByte(linear.Y), SrgbByte(linear.Z));

    /// A solid image of a linear colour with its alpha (0..1).
    public static RgbaImage Solid(System.Numerics.Vector4 linear) =>
        RgbaImage.Solid(SrgbByte(linear.X), SrgbByte(linear.Y), SrgbByte(linear.Z), (byte)Math.Clamp((int)MathF.Round(linear.W * 255), 0, 255));

    /// Mean absolute difference (0..255) between two images, compared at 64×64 (point-sampled): about 0 for the same
    /// picture even when one was re-compressed or saved at another size.
    public static double Difference(RgbaImage a, RgbaImage b)
    {
        const int S = 64;
        double sum = 0;
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                int ia = ((y * a.H / S) * a.W + x * a.W / S) * 4, ib = ((y * b.H / S) * b.W + x * b.W / S) * 4;
                for (int c = 0; c < 3; c++) sum += Math.Abs(a.Rgba[ia + c] - b.Rgba[ib + c]);
            }
        return sum / (S * S * 3);
    }
}
