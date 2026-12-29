using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using OotModStudio.Preview.Textures;

namespace OotModStudio.Preview.Export;

/// What an export wrote, for logging.
public sealed record GltfExportResult(string GlbPath, string TextureFolder, int Meshes, int Bones, int Materials, int Textures, int HiddenMeshes, IReadOnlyList<string> Warnings);

/// Writes a <see cref="PreviewModel"/> as glTF 2.0 binary (.glb) for Blender: one node per bone (local TRS), one skin
/// over all bones, one mesh per shape (POSITION/NORMAL/TEXCOORD_0/JOINTS_0/WEIGHTS_0) and its textures embedded as PNG:
/// colour, normal, roughness, metal and ambient occlusion (<see cref="MaterialMaps"/>). Every texture the model uses is
/// also written as PNG, under the game's name for it, to "&lt;name&gt;_textures" next to the .glb to look at and edit.
/// Eyes are put together as the game draws them (<see cref="EyeLayers"/>): iris on the white, dark lid shadow, clear cornea.
/// Units stay in metres and Y stays up (BFRES and glTF agree), so nothing is converted.
public static class GltfExporter
{
    const int Float = 5126, UShort = 5123, UInt = 5125, ArrayBuffer = 34962, ElementArrayBuffer = 34963;
    /// How solid the clear cornea is (it only adds a shine).
    internal const float CorneaAlpha = 0.05f;
    const string HiddenSuffix = " [hidden]";

    /// <param name="maps">with the normal, roughness, metal and occlusion maps and every texture's PNG; without, only the colours</param>
    public static GltfExportResult Export(PreviewModel model, ITextureSource? textures, string glbPath, bool maps = true)
    {
        glbPath = Path.GetFullPath(glbPath);
        var warnings = new List<string>();
        var bin = new MemoryStream();
        var bufferViews = new JsonArray();
        var accessors = new JsonArray();

        int View(ReadOnlySpan<byte> data, int? target = null)
        {
            Pad(bin, 0);
            var v = new JsonObject { ["buffer"] = 0, ["byteOffset"] = bin.Position, ["byteLength"] = data.Length };
            if (target != null) v["target"] = target;
            bin.Write(data);
            bufferViews.Add(v);
            return bufferViews.Count - 1;
        }
        int Accessor(int view, int componentType, int count, string type, JsonArray? min = null, JsonArray? max = null)
        {
            var a = new JsonObject { ["bufferView"] = view, ["componentType"] = componentType, ["count"] = count, ["type"] = type };
            if (min != null) a["min"] = min;
            if (max != null) a["max"] = max;
            accessors.Add(a);
            return accessors.Count - 1;
        }

        // ---------------------------------------------------------------- skeleton
        int nb = model.Bones.Count;
        var nodes = new JsonArray();
        var sceneRoots = new JsonArray();
        var children = new List<int>[nb];
        for (int i = 0; i < nb; i++) children[i] = [];
        for (int i = 0; i < nb; i++)
        {
            int p = model.Bones[i].Parent;
            if (p >= 0 && p < nb && p != i) children[p].Add(i); else sceneRoots.Add(i);
        }
        for (int i = 0; i < nb; i++)
        {
            var b = model.Bones[i];
            var q = Quaternion.Normalize(b.Rotation);
            if (!Finite(q.X) || !Finite(q.Y) || !Finite(q.Z) || !Finite(q.W)) q = Quaternion.Identity;
            var n = new JsonObject
            {
                ["name"] = b.Name,
                ["translation"] = Arr(b.Translation.X, b.Translation.Y, b.Translation.Z),
                ["rotation"] = Arr(q.X, q.Y, q.Z, q.W),
                ["scale"] = Arr(b.Scale.X, b.Scale.Y, b.Scale.Z),
            };
            if (children[i].Count > 0) n["children"] = new JsonArray([.. children[i].Select(c => (JsonNode)c)]);
            nodes.Add(n);
        }
        int skin = -1;
        JsonArray? skins = null;
        if (nb > 0)
        {
            // System.Numerics is row-vector (v * M); glTF is column-vector stored column-major. The column-vector matrix is
            // M transposed, and storing that column by column is exactly M's row-major order (translation lands at 12..14).
            var ibm = new float[nb * 16];
            for (int i = 0; i < nb; i++)
            {
                // InverseBind is the inverse of the world built from the same local TRS, so node world * IBM = identity at bind.
                var m = model.Bones[i].InverseBind;
                float[] e = [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];
                for (int k = 0; k < 16; k++) ibm[i * 16 + k] = Finite(e[k]) ? e[k] : (k % 5 == 0 ? 1 : 0);
                ibm[i * 16 + 3] = 0; ibm[i * 16 + 7] = 0; ibm[i * 16 + 11] = 0; ibm[i * 16 + 15] = 1;
            }
            int ibmAcc = Accessor(View(Bytes(ibm)), Float, nb, "MAT4");
            var skinObj = new JsonObject { ["name"] = model.Name, ["inverseBindMatrices"] = ibmAcc, ["joints"] = new JsonArray([.. Enumerable.Range(0, nb).Select(i => (JsonNode)i)]) };
            if (sceneRoots.Count == 1) skinObj["skeleton"] = sceneRoots[0]!.GetValue<int>();
            skin = 0;
            skins = new JsonArray(skinObj);
        }

        // ---------------------------------------------------------------- images, textures, materials
        string baseName = Path.GetFileNameWithoutExtension(glbPath);
        string texDir = Path.Combine(Path.GetDirectoryName(glbPath)!, baseName + "_textures");
        var images = new JsonArray();
        var gltfTextures = new JsonArray();
        var materials = new JsonArray();
        var textureIndex = new Dictionary<string, (int Tex, bool Alpha)>(StringComparer.Ordinal);
        var failed = new HashSet<string>(StringComparer.Ordinal);
        if (textures is TextureLibrary lib)
            lib.PrefetchAsync(model.Materials.SelectMany(m => maps || EyeLayers.IsEyeName(m.Name) ? m.Textures.Values.AsEnumerable() : m.Albedo is { } a ? [a] : [])).Wait();

        int Embed(string name, byte[] png)
        {
            images.Add(new JsonObject { ["name"] = name, ["mimeType"] = "image/png", ["bufferView"] = View(png) });
            gltfTextures.Add(new JsonObject { ["sampler"] = 0, ["source"] = images.Count - 1, ["name"] = name });
            return gltfTextures.Count - 1;
        }
        // every texture's PNG, made once, side by side with the others
        var pngs = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        if (maps)
        {
            var missing = new System.Collections.Concurrent.ConcurrentBag<string>();
            var colours = model.Materials.Select(m => m.Albedo).ToHashSet();
            Parallel.ForEach(model.Materials.SelectMany(m => m.Textures.Values).Distinct(StringComparer.Ordinal), name =>
            {
                if (textures?.Get(name) is { } d) { Directory.CreateDirectory(texDir); File.WriteAllBytes(Path.Combine(texDir, SafeFile(name) + ".png"), pngs[name] = EncodePng(d)); }
                else if (!colours.Contains(name)) missing.Add(name);   // (a missing colour has its own warning below)
            });
            if (textures != null && !missing.IsEmpty) warnings.Add($"{missing.Count} map(s) the model names aren't in the mod or the game: {string.Join(", ", missing.Order(StringComparer.Ordinal))}");
        }
        byte[] PngOf(DecodedTexture d) => pngs.TryGetValue(d.Name, out var p) ? p : EncodePng(d);
        var made = new Dictionary<string, int>(StringComparer.Ordinal);   // pictures made from several maps, by what they are made of
        static (int, int, byte[]) Px(DecodedTexture d) => (d.Width, d.Height, d.Rgba);

        foreach (var mat in model.Materials)
        {
            var pbr = new JsonObject { ["metallicFactor"] = 0.0, ["roughnessFactor"] = 1.0 };
            var mo = new JsonObject { ["name"] = mat.Name, ["pbrMetallicRoughness"] = pbr, ["doubleSided"] = true };
            string? albedo = mat.Albedo;
            (int Tex, bool Alpha)? tex = null;
            // ---- eyes
            var mask = EyeLayers.IsShadowName(mat.Name) && EyeLayers.MaskTexture(mat) is { } mt ? textures?.Get(mt) : null;
            var layer = EyeLayers.Of(mat, mask);
            if (layer == EyeLayer.Shadow)
            {
                string key = mask!.Name + "_Shadow";
                if (!made.TryGetValue(key, out int at)) made[key] = at = Embed(key, EncodePng(mask with { Name = key, Rgba = EyeLayers.ShadowImage(mask.Rgba) }));
                pbr["baseColorTexture"] = new JsonObject { ["index"] = at, ["texCoord"] = 0 };
                mo["alphaMode"] = "BLEND";
                AddExtras();
                continue;
            }
            if (layer == EyeLayer.Cornea)
            {
                pbr["baseColorFactor"] = Arr(0, 0, 0, CorneaAlpha);
                pbr["roughnessFactor"] = 0.05;
                mo["alphaMode"] = "BLEND";
                AddMaps(false);
                AddExtras();
                continue;
            }
            bool eyeball = false;
            if (EyeLayers.Eyeball(mat.Name, s => mat.Textures.GetValueOrDefault(s)) is { } eye && textures?.Get(eye.Iris) is { } iris && textures.Get(eye.White) is { } white && textures.Get(eye.Mask) is { } where)
            {
                string key = $"{eye.Iris}+{eye.White}+{eye.Mask}+{mat.EyeLook}";
                if (!made.TryGetValue(key, out int at))
                {
                    var (w, h, px) = EyeLayers.ComposeEyeball(Px(iris), Px(white), Px(where), mat.EyeLook);
                    made[key] = at = Embed(eye.Iris + "_Eyeball", EncodePng(new DecodedTexture(eye.Iris + "_Eyeball", w, h, px, true, "")));
                }
                tex = (at, false);
                eyeball = true;
            }
            if (!eyeball && albedo != null && !failed.Contains(albedo))
            {
                if (textureIndex.TryGetValue(albedo, out var known)) tex = known;
                else
                {
                    var d = textures?.Get(albedo);
                    if (d == null)
                    {
                        failed.Add(albedo);
                        string why = (textures as TextureLibrary)?.GetError(albedo) ?? (textures == null ? "no texture source" : "could not be decoded");
                        warnings.Add($"material {mat.Name}: texture {albedo} unavailable ({why}); exported as flat grey");
                    }
                    else
                    {
                        byte[] png = PngOf(d);
                        if (!maps) { Directory.CreateDirectory(texDir); File.WriteAllBytes(Path.Combine(texDir, SafeFile(albedo) + ".png"), png); }
                        int at = Embed(albedo, png);
                        bool alpha = false;
                        for (int i = 3; i < d.Rgba.Length; i += 4) if (d.Rgba[i] < 255) { alpha = true; break; }
                        tex = (at, alpha);
                        textureIndex[albedo] = tex.Value;
                    }
                }
            }
            // one rule with the viewer and the import's material resolver (MaterialLook)
            var constant = MaterialLook.ConstantColour(mat, tex != null);
            if (tex == null && constant == null) warnings.Add($"material {mat.Name}: no albedo texture; exported as flat grey");
            if (tex is { } t && constant == null)
            {
                pbr["baseColorTexture"] = new JsonObject { ["index"] = t.Tex, ["texCoord"] = 0 };
                // follow the game's render state: cut-out (hair cards, lashes) = MASK, see-through = BLEND; opaque
                // materials (Zora skin) keep other data in alpha and stay OPAQUE
                var (mode, cutoff) = MaterialLook.Gltf(mat, t.Alpha);
                if (mode != "OPAQUE") mo["alphaMode"] = mode;
                if (cutoff is { } co) mo["alphaCutoff"] = co;
            }
            else if (constant is { } ca) pbr["baseColorFactor"] = Arr(ca.X, ca.Y, ca.Z, 1f);   // shader's constant / base colour
            else pbr["baseColorFactor"] = Arr(0.5f, 0.5f, 0.5f, 1f);
            AddMaps(true);
            AddExtras();

            void AddExtras()
            {
                mo["extras"] = new JsonObject { ["textures"] = new JsonObject([.. mat.Textures.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))]) };
                materials.Add(mo);
            }
            void AddMaps(bool surface)
            {
                if (!maps || textures == null) return;
                // the game's normal maps are green-up, as glTF's (measured: only so do their slopes fit together)
                if (MaterialMaps.Normal(mat) is { } nm && textures.Get(nm) is { } n)
                    mo["normalTexture"] = new JsonObject { ["index"] = textureIndex.TryGetValue(nm, out var had) ? had.Tex : (textureIndex[nm] = (Embed(nm, PngOf(n)), false)).Tex, ["texCoord"] = 0 };
                if (!surface) return;
                var ao = MaterialMaps.Occlusion(mat) is { } a ? textures.Get(a) : null;
                var rough = MaterialMaps.Roughness(mat) is { } r ? textures.Get(r) : null;
                var metal = MaterialMaps.Metal(mat) is { } m ? textures.Get(m) : null;
                if (ao == null && rough == null && metal == null) return;
                string key = $"{ao?.Name}|{rough?.Name}|{metal?.Name}";
                if (!made.TryGetValue(key, out int at))
                {
                    string name = mat.Name + "_OcclusionRoughnessMetal";
                    made[key] = at = Embed(name, EncodePng(MaterialMaps.Together(ao, rough, metal)! with { Name = name }));
                }
                if (ao != null) mo["occlusionTexture"] = new JsonObject { ["index"] = at, ["texCoord"] = 0 };
                if (rough != null || metal != null) pbr["metallicRoughnessTexture"] = new JsonObject { ["index"] = at, ["texCoord"] = 0 };
                if (metal != null) pbr["metallicFactor"] = 1.0;
            }
        }

        // ---------------------------------------------------------------- meshes
        var hiddenNames = new HashSet<string>(model.DefaultHidden, StringComparer.Ordinal);
        var boneHidden = new bool[nb];
        for (int i = 0; i < nb; i++)   // a bone is hidden when it or any ancestor is (parents precede children)
        {
            int p = model.Bones[i].Parent;
            boneHidden[i] = hiddenNames.Contains(model.Bones[i].Name) || (p >= 0 && p < i && boneHidden[p]);
        }
        var meshes = new JsonArray();
        int hiddenCount = 0;
        foreach (var m in model.Meshes)
        {
            int n = m.Positions.Length;
            var idx = new List<uint>(m.Indices.Length);
            for (int i = 0; i + 2 < m.Indices.Length; i += 3)
                if (m.Indices[i] < n && m.Indices[i + 1] < n && m.Indices[i + 2] < n) { idx.Add(m.Indices[i]); idx.Add(m.Indices[i + 1]); idx.Add(m.Indices[i + 2]); }
            if (n == 0 || idx.Count == 0) { warnings.Add($"shape {m.Name}: no triangles, skipped"); continue; }
            if (idx.Count != m.Indices.Length) warnings.Add($"shape {m.Name}: dropped {(m.Indices.Length - idx.Count) / 3} triangle(s) with out-of-range indices");

            var pos = new float[n * 3]; var nrm = new float[n * 3]; var uv = new float[n * 2];
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            for (int v = 0; v < n; v++)
            {
                var p = m.Positions[v];
                if (!Finite(p.X) || !Finite(p.Y) || !Finite(p.Z)) p = Vector3.Zero;
                pos[v * 3] = p.X; pos[v * 3 + 1] = p.Y; pos[v * 3 + 2] = p.Z;
                min = Vector3.Min(min, p); max = Vector3.Max(max, p);
                var nv = v < m.Normals.Length ? m.Normals[v] : Vector3.UnitY;
                float len = nv.Length();
                nv = Finite(len) && len > 1e-6f ? nv / len : Vector3.UnitY;
                nrm[v * 3] = nv.X; nrm[v * 3 + 1] = nv.Y; nrm[v * 3 + 2] = nv.Z;
                var t = v < m.Uv0.Length ? m.Uv0[v] : Vector2.Zero;
                // Same convention as the preview (texture row 0 sampled at v = 0), which is glTF's: no flip.
                uv[v * 2] = Finite(t.X) ? t.X : 0; uv[v * 2 + 1] = Finite(t.Y) ? t.Y : 0;
            }
            var attrs = new JsonObject
            {
                ["POSITION"] = Accessor(View(Bytes(pos), ArrayBuffer), Float, n, "VEC3", Arr(min.X, min.Y, min.Z), Arr(max.X, max.Y, max.Z)),
                ["NORMAL"] = Accessor(View(Bytes(nrm), ArrayBuffer), Float, n, "VEC3"),
                ["TEXCOORD_0"] = Accessor(View(Bytes(uv), ArrayBuffer), Float, n, "VEC2"),
            };

            var top = new HashSet<int>();
            if (nb > 0)
            {
                var joints = new ushort[n * 4]; var weights = new float[n * 4];
                var acc = new Dictionary<int, float>();
                for (int v = 0; v < n; v++)
                {
                    acc.Clear();
                    for (int k = 0; k < m.Influences; k++)
                    {
                        int bi = v * m.Influences + k;
                        if (bi >= m.Bones.Length || bi >= m.Weights.Length) break;
                        int bone = m.Bones[bi]; float w = m.Weights[bi];
                        if (bone < 0 || bone >= nb || !Finite(w) || w <= 0) continue;
                        acc[bone] = acc.GetValueOrDefault(bone) + w;
                    }
                    var best = acc.OrderByDescending(kv => kv.Value).Take(4).ToArray();
                    if (best.Length == 0)
                    {
                        int fb = m.Bones.Length > v * m.Influences ? m.Bones[v * m.Influences] : 0;
                        best = [new(fb >= 0 && fb < nb ? fb : 0, 1f)];
                    }
                    float sum = best.Sum(kv => kv.Value);
                    for (int k = 0; k < 4; k++)
                    {
                        joints[v * 4 + k] = k < best.Length ? (ushort)best[k].Key : (ushort)0;
                        weights[v * 4 + k] = k < best.Length ? best[k].Value / sum : 0;
                    }
                    // fold float rounding into the largest weight so the sum is 1 to within an ulp or two
                    weights[v * 4] += 1f - (weights[v * 4] + weights[v * 4 + 1] + weights[v * 4 + 2] + weights[v * 4 + 3]);
                    top.Add(best[0].Key);
                }
                attrs["JOINTS_0"] = Accessor(View(Bytes(joints), ArrayBuffer), UShort, n, "VEC4");
                attrs["WEIGHTS_0"] = Accessor(View(Bytes(weights), ArrayBuffer), Float, n, "VEC4");
            }
            var prim = new JsonObject { ["attributes"] = attrs, ["indices"] = Accessor(View(Bytes(idx.ToArray()), ElementArrayBuffer), UInt, idx.Count, "SCALAR"), ["mode"] = 4 };
            if (m.Material >= 0 && m.Material < materials.Count) prim["material"] = m.Material;

            // Same rule as the viewport: a shape is hidden when every bone that dominates one of its vertices is hidden.
            // Alternate-form shapes are also named after their form bone (Goron "BallBody_Body_low__Mt_Skin" is skinned
            // to Ball_1, outside the BallBody subtree), so a hidden bone's name as a prefix counts too.
            bool hidden = (top.Count > 0 && top.All(b => boneHidden[b])) || hiddenNames.Any(h => m.Name.StartsWith(h + "_", StringComparison.Ordinal));
            if (hidden) hiddenCount++;
            string name = m.Name + (hidden ? HiddenSuffix : "");
            meshes.Add(new JsonObject { ["name"] = name, ["primitives"] = new JsonArray(prim) });
            var node = new JsonObject { ["name"] = name, ["mesh"] = meshes.Count - 1 };
            if (skin >= 0) node["skin"] = skin;
            if (hidden) node["extras"] = new JsonObject { ["hiddenByDefault"] = true };
            nodes.Add(node);
            sceneRoots.Add(nodes.Count - 1);   // skinned meshes sit at the scene root, as glTF recommends
        }

        // ---------------------------------------------------------------- assemble
        Pad(bin, 0);
        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = "OoT Mod Studio" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["name"] = model.Name, ["nodes"] = sceneRoots }),
            ["nodes"] = nodes,
            ["meshes"] = meshes,
            ["materials"] = materials,
            ["accessors"] = accessors,
            ["bufferViews"] = bufferViews,
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = bin.Length }),
        };
        if (skins != null) root["skins"] = skins;
        if (images.Count > 0)
        {
            root["images"] = images;
            root["textures"] = gltfTextures;
            root["samplers"] = new JsonArray(new JsonObject { ["magFilter"] = 9729, ["minFilter"] = 9987, ["wrapS"] = 10497, ["wrapT"] = 10497 });
        }

        var json = new MemoryStream();
        json.Write(Encoding.UTF8.GetBytes(root.ToJsonString()));
        Pad(json, (byte)' ');
        Directory.CreateDirectory(Path.GetDirectoryName(glbPath)!);
        using (var f = File.Create(glbPath))
        using (var w = new BinaryWriter(f))
        {
            w.Write(0x46546C67u); w.Write(2u); w.Write((uint)(12 + 8 + json.Length + 8 + bin.Length));
            w.Write((uint)json.Length); w.Write(0x4E4F534Au); json.Position = 0; json.CopyTo(f);
            w.Write((uint)bin.Length); w.Write(0x004E4942u); bin.Position = 0; bin.CopyTo(f);
        }
        bool any = maps ? !pngs.IsEmpty : textureIndex.Count > 0;
        return new GltfExportResult(glbPath, any ? texDir : "", meshes.Count, nb, materials.Count, maps ? pngs.Count : textureIndex.Count, hiddenCount, warnings);
    }

    /// "Model/Npc_X.Npc_X.bfres.zs" -> "Npc_X" (a short name for the model and the suggested .glb file).
    public static string ModelName(string romfsPathOrFile)
    {
        string s = Path.GetFileName(romfsPathOrFile);
        int b = s.IndexOf(".bfres", StringComparison.OrdinalIgnoreCase);
        if (b > 0) s = s[..b];
        var parts = s.Split('.');
        return parts.Length == 2 && parts[0] == parts[1] ? parts[0] : s;
    }

    public static string Describe(GltfExportResult r) =>
        $"Exported {r.Meshes} mesh(es), {r.Bones} bones, {r.Materials} materials, {r.Textures} texture(s) to {r.GlbPath}" +
        (r.HiddenMeshes > 0 ? $"; {r.HiddenMeshes} mesh(es) on hidden alternate-form bones are marked [hidden]" : "") +
        (r.TextureFolder != "" ? $"; every texture as PNG (colour, normal, roughness, occlusion…) in {r.TextureFolder}" : "");

    static byte[] EncodePng(DecodedTexture d) => ImageCodec.EncodePng(d.Rgba, d.Width, d.Height);

    static string SafeFile(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => bad.Contains(c) ? '_' : c).ToArray());
    }

    static bool Finite(float f) => float.IsFinite(f);

    static JsonArray Arr(params float[] v) => new([.. v.Select(x => (JsonNode)x)]);

    static byte[] Bytes<T>(T[] data) where T : unmanaged => System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.AsSpan()).ToArray();

    static void Pad(Stream s, byte with) { while (s.Length % 4 != 0) s.WriteByte(with); s.Position = s.Length; }
}
