namespace OotModStudio.Preview.Textures;

/// Host-registered image codec seam for encoded formats (PNG, JPG, BMP, GIF, TIFF) so Core stays free of
/// System.Drawing and third-party image packages. Wired on Windows by <c>Gui.WindowsImageCodec</c>.
public static class ImageCodec
{
    /// Decodes encoded image bytes into straight RGBA8 pixels (top row first), or null if unreadable.
    public static Func<byte[], (byte[] Rgba, int Width, int Height)?>? Decoder { get; set; }

    /// Encodes straight RGBA8 pixels (top row first) as a 32-bit PNG.
    public static Func<byte[], int, int, byte[]>? PngEncoder { get; set; }

    public static bool HasDecoder => Decoder != null;
    public static bool HasPngEncoder => PngEncoder != null;

    public static (byte[] Rgba, int Width, int Height)? Decode(byte[] data) =>
        (Decoder ?? throw new PlatformNotSupportedException("Image decoding requires a host-registered ImageCodec.Decoder."))(data);

    public static byte[] EncodePng(byte[] rgba, int width, int height) =>
        (PngEncoder ?? throw new PlatformNotSupportedException("PNG encoding requires a host-registered ImageCodec.PngEncoder."))(rgba, width, height);
}
