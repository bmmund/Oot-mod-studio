using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OotModStudio.Preview;
using OotModStudio.Preview.Textures;

namespace OotModStudio.Gui;

/// Registers the Windows GDI+ (<see cref="Bitmap"/>) image decoder and PNG encoder for <see cref="ImageCodec"/>.
internal static class WindowsImageCodec
{
    [ModuleInitializer]
    internal static void Register()
    {
        ImageCodec.Decoder = Decode;
        ImageCodec.PngEncoder = EncodePng;
    }

    static (byte[] Rgba, int Width, int Height)? Decode(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var src = new Bitmap(ms);
        using var bmp = src.Clone(new Rectangle(0, 0, src.Width, src.Height), PixelFormat.Format32bppArgb);
        // (Width and Height are GDI+ calls: read once, not per pixel)
        int w = bmp.Width, h = bmp.Height;
        var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var rgba = new byte[w * h * 4];
        var row = new byte[w * 4];
        try
        {
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(bd.Scan0 + y * bd.Stride, row, 0, row.Length);
                for (int x = 0; x < w; x++)
                {
                    int o = (y * w + x) * 4;
                    rgba[o] = row[x * 4 + 2]; rgba[o + 1] = row[x * 4 + 1]; rgba[o + 2] = row[x * 4]; rgba[o + 3] = row[x * 4 + 3];   // BGRA -> RGBA
                }
            }
        }
        finally { bmp.UnlockBits(bd); }
        return (rgba, w, h);
    }

    /// Windows' PNG encoder, looked up once. Bitmap.Save(..., ImageFormat.Png) fills .NET's list of encoders on first use without
    /// a lock: of several pictures saved side by side, one could find it half filled ("Value cannot be null (encoder)").
    static readonly ImageCodecInfo PngEncoder = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Png.Guid);

    static byte[] EncodePng(byte[] rgba, int width, int height)
    {
        using var bmp = ToBitmap(rgba, width, height);
        using var ms = new MemoryStream();
        bmp.Save(ms, PngEncoder, null);
        return ms.ToArray();
    }

    /// Converts an RGBA8 texture to a 32bpp ARGB bitmap (caller disposes). Set <paramref name="opaque"/> to ignore alpha.
    internal static Bitmap ToBitmap(DecodedTexture tex, bool opaque = false) => ToBitmap(tex.Rgba, tex.Width, tex.Height, opaque);

    internal static Bitmap ToBitmap(byte[] rgba, int width, int height, bool opaque = false)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[width * 4];
            for (int y = 0; y < height; y++)
            {
                int s = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int i = s + x * 4, o = x * 4;
                    row[o] = rgba[i + 2]; row[o + 1] = rgba[i + 1]; row[o + 2] = rgba[i]; row[o + 3] = opaque ? (byte)255 : rgba[i + 3];   // RGBA -> BGRA
                }
                Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
            }
        }
        finally { bmp.UnlockBits(data); }
        return bmp;
    }
}
