using OotModStudio.Catalog;
using OotModStudio.Preview;
using OotModStudio.Preview.Textures;
using OotModStudio.Restbl;
using Syroot.NintenTools.NSW.Bntx.GFX;
using OotModStudio.Workspace;
using OotModStudio.Containers;

namespace OotModStudio.Dialogue.TextBox;

/// A UI texture: straight (not premultiplied) RGBA, colour channels in linear light, with smaller copies for
/// drawing it reduced.
public sealed class GameTexture
{
    public string Name { get; }
    public int Width { get; }
    public int Height { get; }
    /// Level 0 is the full image; each further level halves it.
    readonly List<(int W, int H, byte[] Rgba)> _levels = [];

    public GameTexture(string name, int width, int height, byte[] rgba)
    {
        Name = name; Width = width; Height = height;
        _levels.Add((width, height, rgba));
    }

    public byte[] Rgba => _levels[0].Rgba;

    /// The level to sample when one output pixel covers <paramref name="texelsPerPixel"/> texels.
    public (int W, int H, byte[] Rgba) Level(float texelsPerPixel)
    {
        int want = 0;
        while (texelsPerPixel >= 2f && want < 8) { texelsPerPixel /= 2; want++; }
        lock (_levels)
        {
            while (_levels.Count <= want)
            {
                var (w, h, src) = _levels[^1];
                if (w <= 1 && h <= 1) break;
                int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
                var dst = new byte[nw * nh * 4];
                for (int y = 0; y < nh; y++)
                    for (int x = 0; x < nw; x++)
                    {
                        int x0 = Math.Min(w - 1, x * 2), x1 = Math.Min(w - 1, x * 2 + 1), y0 = Math.Min(h - 1, y * 2), y1 = Math.Min(h - 1, y * 2 + 1);
                        int a = (y0 * w + x0) * 4, b = (y0 * w + x1) * 4, c = (y1 * w + x0) * 4, e = (y1 * w + x1) * 4, o = (y * nw + x) * 4;
                        for (int k = 0; k < 4; k++) dst[o + k] = (byte)((src[a + k] + src[b + k] + src[c + k] + src[e + k] + 2) >> 2);
                    }
                _levels.Add((nw, nh, dst));
            }
            return _levels[Math.Min(want, _levels.Count - 1)];
        }
    }
}

/// What the text box preview draws with, all read from the game: the dialogue layout and the parts it instances,
/// their textures and the dialogue font. Loading is slow the first time (the UI texture archive is 244 MB
/// unpacked); the handful of textures needed are then kept as PNG in %LOCALAPPDATA%\OotModStudio\textbox_cache.
public sealed class TextBoxAssets
{
    public const string LayoutArchive = "UI/Layout2Archive/Common.Product.100.Nin_Ounce_NVN2.blarc.zs";
    public const string TextureArchive = "UI/Layout2Archive/Common.Product.100.Nin_Ounce_NVN2.bntx.zs";
    public const string FontFolder = "Font2/Scalable/";
    public const string DialogLayout = "MessageDialog_00";
    /// The face of the layout's font "Normal" for European languages (Font2 "Normal.buif" lists Symbol first, then this).
    public const string DialogueFace = "CetraDisplayPro-Regular", SymbolFace = "Symbol";

    /// The dialogue window and every layout it instances as a part (by layout name).
    public IReadOnlyDictionary<string, BuilLayout> Layouts { get; }
    public BuilLayout Dialog => Layouts[DialogLayout];
    public IReadOnlyDictionary<string, GameTexture> Textures { get; }
    public GameFont Font { get; }
    public GameFont? Symbol { get; }
    /// Textures the layouts name that the archive does not hold (render targets such as "_CapturePane_0").
    public IReadOnlyList<string> MissingTextures { get; }

    public TextBoxAssets(IReadOnlyDictionary<string, BuilLayout> layouts, IReadOnlyDictionary<string, GameTexture> textures, GameFont font, GameFont? symbol, IReadOnlyList<string>? missing = null)
    {
        Layouts = layouts; Textures = textures; Font = font; Symbol = symbol; MissingTextures = missing ?? [];
    }

    /// The glyph of a character: the dialogue face, then the symbol face.
    public (GameGlyph Glyph, GameFont Font)? Glyph(int codepoint)
    {
        if (Symbol?.Glyph(codepoint) is { } s && codepoint >= 0x2190) return (s, Symbol);
        if (Font.Glyph(codepoint) is { } g) return (g, Font);
        if (Symbol?.Glyph(codepoint) is { } s2 && !s2.Empty) return (s2, Symbol);
        return null;
    }

    // ------------------------------------------------------------------ loading

    static readonly object CacheLock = new();
    sealed class Loaded { public string Stamp = ""; public Task<TextBoxAssets> Task = null!; }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Studio, Loaded> Loads = new();

    /// Identifies the game files the text box is read from: it changes when the game dump does (another .nup or
    /// romfs is chosen), and then the assets are read again. Opens the dump when it is not open: call it off the
    /// UI thread.
    public static string Stamp(Studio studio)
    {
        // the dump's own key first (Studio.DumpKey, as every dialogue cache keys on it), then the two archives' stamps
        try { return studio.DumpKey + "|" + Mods.ModdedRomfs.Stamp(studio, LayoutArchive, null) + "|" + Mods.ModdedRomfs.Stamp(studio, TextureArchive, null); }
        catch (ObjectDisposedException) { return "changing"; }
    }
    static readonly Dictionary<string, GameFont> Fonts = new(StringComparer.Ordinal);

    static string Key(Studio studio) => studio.DumpKey is { Length: > 0 } dump ? "v2|" + dump : "";

    /// Loads off the calling thread, once per <see cref="Studio"/> and game dump: later calls share the result (a
    /// failed load is tried again, and so is one made from a dump that has since been changed). Nothing here
    /// touches the game dump on the caller's thread.
    public static Task<TextBoxAssets> LoadAsync(Studio studio, IProgress<string>? progress = null, CancellationToken cancel = default) =>
        Task.Run(() =>
        {
            string stamp = Stamp(studio);
            Task<TextBoxAssets> task;
            lock (CacheLock)
            {
                if (Loads.TryGetValue(studio, out var have) && have.Stamp == stamp && !have.Task.IsFaulted && !have.Task.IsCanceled) task = have.Task;
                else
                {
                    task = Task.Run(() =>
                    {
                        // the dump being swapped under the reader (Studio.ResetVanilla) is a cancelled load, not a broken game
                        try { return Load(studio, progress, cancel); }
                        catch (ObjectDisposedException) { throw new OperationCanceledException("The game dump changed while the text box was read."); }
                    }, cancel);
                    Loads.AddOrUpdate(studio, new Loaded { Stamp = stamp, Task = task });
                }
            }
            return task;
        }, cancel);

    /// One <see cref="GameFont"/> per font file for the life of the process.
    static GameFont SharedFont(string face, byte[] sfnt)
    {
        string key = face + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sfnt), 0, 8);
        lock (Fonts)
        {
            if (!Fonts.TryGetValue(key, out var font)) Fonts[key] = font = new GameFont(face, sfnt);
            return font;
        }
    }

    /// Reads everything now, on this thread. Throws with a message fit to show when the dump is missing or a file
    /// cannot be decoded.
    public static TextBoxAssets Load(Studio studio, IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        var van = studio.Vanilla ?? throw new InvalidOperationException("The game dump is needed for the text box preview.");
        byte[] Plain(string path)
        {
            var raw = van.Read(path) ?? throw new FileNotFoundException($"The game dump has no {path}.");
            return GameData.IsZstd(raw) ? studio.Game.Decompress(raw, path) : raw;
        }

        progress?.Report("Reading the text box layout…");
        var archive = GameSarc.Read(Plain(LayoutArchive));
        var layouts = new Dictionary<string, BuilLayout>(StringComparer.Ordinal);
        void AddLayout(string name, int depth)
        {
            if (layouts.ContainsKey(name) || depth > 4) return;
            if (!archive.TryGetValue(name + ".buil", out var bytes))
            {
                if (depth == 0) throw new FileNotFoundException($"The layout archive has no {name}.buil.");
                return;
            }
            var l = BuilLayout.Parse(bytes);
            layouts[name] = l;
            foreach (var p in l.Panes) if (p.Part is { Layout.Length: > 0 } part && Wanted(p)) AddLayout(part.Layout, depth + 1);
        }
        AddLayout(DialogLayout, 0);
        cancel.ThrowIfCancellationRequested();

        progress?.Report("Reading the dialogue font…");
        GameFont LoadFont(string face)
        {
            string path = van.Exists($"{FontFolder}{face}.Nin_Ounce_NVN2.bfotf.zs") ? $"{FontFolder}{face}.Nin_Ounce_NVN2.bfotf.zs" : $"{FontFolder}{face}.Nin_Ounce_NVN2.bfttf.zs";
            return SharedFont(face, GameFont.Deobfuscate(Plain(path)));
        }
        var font = LoadFont(DialogueFace);
        GameFont? symbol = null;
        try { symbol = LoadFont(SymbolFace); } catch (Exception) { /* the symbol face only adds arrows and notes */ }
        cancel.ThrowIfCancellationRequested();

        var names = layouts.Values.SelectMany(l => l.TextureNames).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();
        var textures = LoadTextures(studio, names, Plain, progress, cancel, out var missing);
        return new TextBoxAssets(layouts, textures, font, symbol, missing);
    }

    /// Parts of the dialogue window the preview draws; the ocarina dialog and the choice buttons are left out.
    static bool Wanted(BuilPane p) => p.Name.StartsWith("Pa_MessageTruth", StringComparison.Ordinal) || p.Name.StartsWith("Pa_ABtn", StringComparison.Ordinal);

    static string? _cacheFolder;

    /// Where the unpacked UI textures are kept. By default %LOCALAPPDATA%\OotModStudio\textbox_cache; the
    /// environment variable OOTMODSTUDIO_TEXTBOX_CACHE names another folder, and tests set this to a temporary one.
    public static string CacheFolder
    {
        get => _cacheFolder ?? (Environment.GetEnvironmentVariable("OOTMODSTUDIO_TEXTBOX_CACHE") is { Length: > 0 } env ? env
            : Path.Combine(AppPaths.Local, "textbox_cache"));
        set => _cacheFolder = value;
    }

    static Dictionary<string, GameTexture> LoadTextures(Studio studio, List<string> names, Func<string, byte[]> plain, IProgress<string>? progress, CancellationToken cancel, out List<string> missing)
    {
        string key = Key(studio) + "|" + string.Join(",", names);
        string dir = CacheFolder, manifest = Path.Combine(dir, "manifest.txt");
        var result = new Dictionary<string, GameTexture>(StringComparer.Ordinal);
        missing = [];
        // the cache: manifest = key line, then one "name" or "!name" (not in the archive) per line
        if (ImageCodec.HasDecoder)
            try
            {
                if (File.Exists(manifest) && File.ReadAllLines(manifest) is { Length: > 0 } lines && lines[0] == key)
                {
                    foreach (string line in lines.Skip(1))
                    {
                        if (line.StartsWith('!')) { missing.Add(line[1..]); continue; }
                        result[line] = FromPng(line, Path.Combine(dir, line + ".png"));
                    }
                    if (result.Count + missing.Count == names.Count) return result;
                }
            }
            catch (Exception) { /* a damaged cache is rebuilt */ }
        result.Clear(); missing.Clear();

        progress?.Report("Unpacking the game's UI textures (first time only, this takes a while)…");
        var bntx = TextureDecoder.ParseBntx(plain(TextureArchive));
        cancel.ThrowIfCancellationRequested();
        var byName = new Dictionary<string, Syroot.NintenTools.NSW.Bntx.Texture>(StringComparer.Ordinal);
        foreach (var t in bntx.Textures) byName[t.Name ?? ""] = t;
        int n = 0;
        foreach (string name in names)
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Report($"Decoding text box textures… {++n}/{names.Count}");
            if (!byName.TryGetValue(name, out var tex)) { missing.Add(name); continue; }
            var dec = TextureDecoder.Decode(tex, out string? error) ?? throw new InvalidDataException($"The texture {name} could not be decoded: {error}");
            result[name] = FromDecoded(dec, tex);
        }
        if (ImageCodec.HasPngEncoder)
            try
            {
                Directory.CreateDirectory(dir);
                var lines = new List<string> { key };
                foreach (var (name, tex) in result) { SavePng(tex, Path.Combine(dir, name + ".png")); lines.Add(name); }
                lines.AddRange(missing.Select(m => "!" + m));
                File.WriteAllLines(manifest, lines);
            }
            catch (Exception) { /* no cache: the next start decodes again */ }
        return result;
    }

    /// Decoder output -> straight RGBA in linear light. The UI's masks are single-channel textures whose component
    /// selectors say "white, with the channel as alpha"; the decoder hands those back as opaque grey.
    static GameTexture FromDecoded(DecodedTexture dec, Syroot.NintenTools.NSW.Bntx.Texture tex)
    {
        var rgba = (byte[])dec.Rgba.Clone();
        bool alphaMask = tex.ChannelAlpha == ChannelType.Red && tex.ChannelRed == ChannelType.One && dec.Format.Contains("BC4", StringComparison.Ordinal);
        if (alphaMask)
            for (int i = 0; i < rgba.Length; i += 4) { rgba[i + 3] = rgba[i]; rgba[i] = rgba[i + 1] = rgba[i + 2] = 255; }
        else if (dec.Srgb)
            for (int i = 0; i < rgba.Length; i += 4) { rgba[i] = SrgbToLinear[rgba[i]]; rgba[i + 1] = SrgbToLinear[rgba[i + 1]]; rgba[i + 2] = SrgbToLinear[rgba[i + 2]]; }
        return new GameTexture(dec.Name, dec.Width, dec.Height, rgba);
    }

    static readonly byte[] SrgbToLinear = Enumerable.Range(0, 256).Select(i =>
    {
        float s = i / 255f;
        return (byte)((s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f)) * 255f + 0.5f);
    }).ToArray();

    static void SavePng(GameTexture tex, string path) =>
        File.WriteAllBytes(path, ImageCodec.EncodePng(tex.Rgba, tex.Width, tex.Height));

    static GameTexture FromPng(string name, string path)
    {
        var dec = ImageCodec.Decode(File.ReadAllBytes(path)) ?? throw new InvalidDataException($"Could not decode cached texture {path}.");
        return new GameTexture(name, dec.Width, dec.Height, dec.Rgba);
    }
}
