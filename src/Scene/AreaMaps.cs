using System.Drawing;
using System.Runtime.CompilerServices;
using OotModStudio.Catalog;
using OotModStudio.Mods;
using OotModStudio.Preview;
using OotModStudio.Preview.Textures;
using OotModStudio.Schedule;
using OotModStudio.Workspace;

namespace OotModStudio.Scene;

/// An area's map picture and the part of the area it shows: the game took it from straight above, <paramref name="Metres"/>
/// from its top edge to its bottom edge, with (<paramref name="X"/>, <paramref name="Z"/>) in the middle.
public sealed record AreaMap(string Area, string Picture, float X, float Z, float Metres)
{
    /// Where a point of the scene lies on the picture, in picture pixels.
    public PointF At(float x, float z, Size picture)
    {
        float s = picture.Height / Metres;
        return new(picture.Width / 2f + (x - X) * s, picture.Height / 2f + (z - Z) * s);
    }

    /// The scene point under a point of the picture.
    public (float X, float Z) From(PointF at, Size picture)
    {
        float s = Metres / picture.Height;
        return (X + (at.X - picture.Width / 2f) * s, Z + (at.Y - picture.Height / 2f) * s);
    }
}

/// The game's own area maps (what its menu and minimap show). Two files say which picture is whose:
/// MapMenuInfo lists the areas with the scenes (young, grown up) and pictures of each, and MapCaptureInfo, in the same
/// order, where the camera stood that took them. Houses, shops and dungeons have no such picture.
public static class AreaMaps
{
    const string MenuFile = "Game/MapMenuInfo/MapMenuInfo.game__ui__MapMenuInfo.bgyml", CaptureFile = "Game/MapCaptureInfo/MapCaptureInfo.game__MapCaptureInfo.bgyml";

    static readonly ConditionalWeakTable<VanillaStore, Dictionary<string, AreaMap>> _read = [];

    /// The map a scene is on; null when it has none.
    public static AreaMap? Of(Studio studio, string scene) =>
        studio.Vanilla is { } game ? _read.GetValue(game, Read).GetValueOrDefault(AreaOf(scene)) : null;

    /// "Market/Market_Child_Static" -> "Market_Child": the name the map files know a scene by.
    internal static string AreaOf(string scene)
    {
        string file = scene.Split('/')[^1];
        foreach (var end in new[] { "_Static", "_Dynamic" }) if (file.EndsWith(end, StringComparison.Ordinal)) return file[..^end.Length];
        return file;
    }

    static Dictionary<string, AreaMap> Read(VanillaStore game)
    {
        var res = new Dictionary<string, AreaMap>(StringComparer.Ordinal);
        var areas = List(game, MenuFile, "MapMenuParamArray");
        var cameras = List(game, CaptureFile, "MapCaptureParamArray");
        for (int i = 0; i < Math.Min(areas.Count, cameras.Count); i++)
        {
            float metres = Byml.Float(cameras[i].GetValueOrDefault("Height")) ?? 0;
            if (metres <= 0 || cameras[i].GetValueOrDefault("IsDungeon") is true) continue;
            var camera = cameras[i].GetValueOrDefault("CameraPos") as Dictionary<string, object?> ?? [];
            var (x, z) = (Byml.Float(camera.GetValueOrDefault("X")) ?? 0, Byml.Float(camera.GetValueOrDefault("Z")) ?? 0);
            var scenes = Names(areas[i], "BancName");
            // a picture the game doesn't have (an area only one age visits): the other age's
            var pictures = Names(areas[i], "TextureName").Select(p => "UI/CustomTex/Map/Field/" + p + ".bntx.zs").ToList();
            var there = pictures.Where(game.Exists).ToList();
            if (there.Count == 0) continue;
            string name = areas[i].GetValueOrDefault("LocationName") as string ?? scenes.FirstOrDefault() ?? "";
            for (int k = 0; k < scenes.Count; k++)
            {
                string picture = k < pictures.Count && there.Contains(pictures[k]) ? pictures[k] : there[0];
                res.TryAdd(scenes[k], new AreaMap(name, picture, x, z, metres));
                // the same place later in the story
                foreach (var other in (areas[i].GetValueOrDefault("ChangeBancInfo") as List<object?> ?? []).OfType<Dictionary<string, object?>>())
                    if (other.GetValueOrDefault("BancName") is string b && b.StartsWith(scenes[k], StringComparison.Ordinal)) res.TryAdd(b, new AreaMap(name, picture, x, z, metres));
            }
        }
        return res;
    }

    static List<string> Names(Dictionary<string, object?> of, string key) => [.. (of.GetValueOrDefault(key) as List<object?> ?? []).OfType<string>().Where(x => x.Length > 0)];

    static List<Dictionary<string, object?>> List(VanillaStore game, string file, string key) =>
        game.Read(file) is { } raw && BymlDoc.Parse(raw) is Dictionary<string, object?> doc ? [.. (doc.GetValueOrDefault(key) as List<object?> ?? []).OfType<Dictionary<string, object?>>()] : [];

    /// The picture, see-through around the area; null when it can't be read.
    public static DecodedTexture? TextureOf(Studio studio, AreaMap map)
    {
        if (studio.Vanilla?.Read(map.Picture) is not { } raw || studio.Game.Decompress(raw, map.Picture) is not { } plain) return null;
        return TextureDecoder.DecodeBntx(plain).FirstOrDefault();
    }
}
