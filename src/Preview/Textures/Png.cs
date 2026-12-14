namespace OotModStudio.Preview.Textures;

/// Debug/export helpers for decoded textures, delegating PNG encoding to <see cref="ImageCodec"/>.
public static class Png
{
    /// Encodes an RGBA8 texture as a 32-bit PNG.
    public static byte[] Encode(DecodedTexture tex) => ImageCodec.EncodePng(tex.Rgba, tex.Width, tex.Height);

    /// Saves an RGBA8 texture as a 32-bit PNG.
    public static void Save(DecodedTexture tex, string path)
    {
        var png = Encode(tex);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, png);
    }
}
