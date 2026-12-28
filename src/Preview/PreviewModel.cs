using System.Numerics;
using Syroot.NintenTools.NSW.Bfres;
using Syroot.NintenTools.NSW.Bfres.Helpers;

namespace OotModStudio.Preview;

// Shared contracts for the preview stack (model loader, textures, animation, catalog, renderer).
// Math is System.Numerics with row vectors: v' = v * M, local = S * R * T, world = local * parentWorld.

/// Loads BFRES through Switch Toolbox's Syroot library. OoT files keep most names in
/// Shader/ExternalBinaryString.bfres.zs, which Syroot resolves through a process-wide StringCache,
/// so every load goes through one lock with that table installed.
public static class ResLoader
{
    static readonly object Lock = new();
    static Dictionary<long, string>? _external;

    public static bool HasExternalStrings => _external != null;

    /// Installs the decompressed Shader/ExternalBinaryString.bfres (once per session).
    public static void SetExternalStrings(byte[] plainExternalStringBfres)
    {
        lock (Lock)
        {
            StringCache.Strings = new Dictionary<long, string>();
            _ = new ResFile(new MemoryStream(plainExternalStringBfres));
            _external = new Dictionary<long, string>(StringCache.Strings);
        }
    }

    public static ResFile Load(byte[] plainBfres)
    {
        lock (Lock)
        {
            StringCache.Strings = _external != null ? new Dictionary<long, string>(_external) : new Dictionary<long, string>();
            var prev = Console.Out;
            Console.SetOut(TextWriter.Null);   // Syroot prints debug lines while loading
            try { return new ResFile(new MemoryStream(plainBfres)); }
            finally { Console.SetOut(prev); }
        }
    }
}

public sealed class PreviewBone
{
    public required string Name { get; init; }
    public required int Parent { get; init; }
    public Vector3 Scale { get; init; }
    public Quaternion Rotation { get; init; }
    public Vector3 Translation { get; init; }
    public Matrix4x4 BindWorld { get; set; }
    public Matrix4x4 InverseBind { get; set; }
    /// The bone's visible flag in the file. Models with several forms (a Goron standing vs curled up) hide the
    /// alternates this way; animations switch them with visibility tracks.
    public bool Visible { get; init; } = true;
}

/// Which side of a surface the game draws (gsys_render_state_display_face). Counter-clockwise is the front.
public enum DrawnFaces { Front, Both, Back, None }

/// The settings of a game material's shader that the preview draws beside its maps, read from the file.
public sealed record PreviewShading
{
    public bool Emits { get; init; }
    /// The shader evaluates emission through a custom expression graph (ns_emission_select 200..299)
    /// rather than a flat emissive colour map (e.g. Zora skin masks _ec0 by albedo alpha and UV2 caustics).
    public bool ExpressionEmission { get; init; }
    public float EmissionStrength { get; init; } = 1;
    /// Soft skin: the shader colours its light through a skin LUT (_slt0).
    public bool Skin { get; init; }
    /// Light and shade meet at a hard edge (<see cref="Import.Materials.LightRamp.Stepped"/>).
    public bool Hard { get; init; }
    /// ns_param_color0..5.
    public Vector3?[] ParamColours { get; init; } = new Vector3?[6];
    /// Which of them colours the light that scatters in the surface, and that shines through it; -1: a texture, a LUT, unset.
    public int ScatterParam { get; init; } = -1;
    public int TransmissionParam { get; init; } = -1;
    public Vector3 Scatter => ScatterParam >= 0 && ParamColours[ScatterParam] is { } c ? c : Vector3.Zero;
    public Vector3 Transmission => TransmissionParam >= 0 && ParamColours[TransmissionParam] is { } c ? c : Vector3.Zero;
}

public sealed class PreviewMaterial
{
    public required string Name { get; init; }
    /// Sampler name (e.g. "_a0" albedo, "_n0" normal) -> texture name (romfs Tex/&lt;name&gt;.bntx.zs).
    public Dictionary<string, string> Textures { get; } = new(StringComparer.Ordinal);
    /// From the material's render info (gsys_alpha_test_enable / gsys_alpha_test_value / gsys_render_state_mode).
    /// Opaque materials such as Zora skin keep other data in the albedo's alpha, so it must not cut holes in them.
    public bool AlphaTest { get; set; }
    public float AlphaRef { get; set; } = 0.5f;
    public bool Translucent { get; set; }
    /// The sides the game draws; a file with no such setting is drawn from both.
    public DrawnFaces Faces { get; set; } = DrawnFaces.Both;
    public PreviewShading Shading { get; set; } = new();
    /// The game material an import borrows, for the rules that go by name (eyes); null: <see cref="Name"/>.
    public string? Borrowed { get; init; }
    public string RuleName => Borrowed ?? Name;
    /// Set when the shader takes the albedo from a constant (ns_albedo_select 110..115 = ns_param_color0..5) instead of a texture.
    public Vector3? ConstantAlbedo { get; set; }
    /// ns_param_color0: the material's base colour parameter, used when its albedo texture doesn't exist in the game
    /// (Young Link's hair references a Player_Child_Hairs_Alb that was never shipped).
    public Vector3? ParamColor0 { get; set; }
    /// The iris's colour and size, on an eyeball's material.
    public EyeLayers.EyeLook? EyeLook { get; set; }
    /// The material's shader reads the vertex colour attribute _c0: its shader assign maps _c0 to a buffer attribute
    /// (Mt_Face, Mt_Hairs, Mt_Boots_Far do; Mt_Glove, Mt_Inner don't). A material with no shader assign at all (a file
    /// not made from a game material) counts as reading it. What the game's shader does with the values (masks for
    /// ambient occlusion, cavity, curve fuzz… through its expression graphs) isn't known here; the preview, when asked
    /// (<see cref="Render.ModelViewport.ShowVertexColours"/>), multiplies the base colour by them.
    public bool VertexColours { get; set; }
    /// The texture the shader's albedo sampler (_a0) reads, through the shader assign's sampler map (Link's Mt_Eyeshadow
    /// maps _a0 to its "_gn3" sampler, which holds Mt_Player_Adult_Eyeshadow_Gn3); null without one. Read by the eye
    /// layers (EyeLayers) only.
    public string? AlbedoSlotTexture { get; set; }
    /// The channel the shader takes the material's alpha from when it reads it from that texture (ns_alpha_select 200,
    /// ns_alpha_channel n; the game's eye shadows use 0 = red), else null.
    public int? AlphaChannel { get; set; }
    /// The shader reads the base colour picture through the second UVs (<see cref="PreviewMesh.PictureUv"/>).
    public bool PictureOnSecondUvs { get; set; }
    /// Where the shader reads each texture; null for a material that isn't from a game file (all on the first UVs).
    public MaterialUvs? Uvs { get; set; }
    /// The rule for it, from the options ns_texture0_texcoord and ns_texcoord1_mapping (null: left at their default).
    public static bool OnSecondUvs(string? texture0Coord, string? coord1Mapping) => texture0Coord == "1" && coord1Mapping == "1";
    // (which of these is the effective base colour, and the transparency rule: MaterialLook, shared by the viewer,
    // the glTF exporter and the import's material resolver)
    public string? Albedo => Textures.TryGetValue("_a0", out var t) ? t : Textures.Values.FirstOrDefault(v => v.EndsWith("_Alb", StringComparison.Ordinal));
}

public sealed class PreviewMesh
{
    public required string Name { get; init; }
    public required int Material { get; init; }
    public required Vector3[] Positions { get; init; }   // model space, bind pose
    public required Vector3[] Normals { get; init; }     // model space, bind pose
    public required Vector2[] Uv0 { get; init; }
    /// Where the base colour picture is read, when that isn't <see cref="Uv0"/> (<see cref="PreviewMaterial.PictureOnSecondUvs"/>).
    public Vector2[]? PictureUv { get; init; }
    public required uint[] Indices { get; init; }        // LOD0 triangle list, indices into Positions
    /// Every detail level's triangle list, nearest first ([0] is <see cref="Indices"/>); empty = LOD0 only.
    public uint[][] Lods { get; init; } = [];
    /// The detail levels the file has (at least 1).
    public int LodCount => Math.Max(1, Lods.Length);
    /// The triangle list of detail level <paramref name="level"/> (0 = nearest); past the last, the last.
    public uint[] IndicesAt(int level) => Lods.Length == 0 || level <= 0 ? Indices : Lods[Math.Min(level, Lods.Length - 1)];
    /// The vertex colour attribute _c0 (RGBA 0..1, as stored) when the file has it, else null.
    public Vector4[]? Colours { get; init; }
    public required int Influences { get; init; }        // bones per vertex in Bones/Weights (>= 1)
    public required int[] Bones { get; init; }           // skeleton bone index per influence (Positions.Length * Influences)
    public required float[] Weights { get; init; }
    public bool Visible { get; set; } = true;
}

public sealed class PreviewModel
{
    public required string Name { get; init; }
    public List<PreviewBone> Bones { get; } = [];
    public List<PreviewMesh> Meshes { get; } = [];
    public List<PreviewMaterial> Materials { get; } = [];
    public Dictionary<string, int> BoneIndex { get; } = new(StringComparer.Ordinal);

    public int Bone(string name) => BoneIndex.TryGetValue(name, out var i) ? i : -1;

    /// Bones hidden by default (alternate forms, effects), as the game shows the model before any animation.
    public IEnumerable<string> DefaultHidden => HiddenFor(alternateForm: false);

    /// True when the skeleton carries two body forms the game swaps between (Gorons: NormalBody standing, BallBody curled up).
    public bool HasAlternateForm => Bone("BallBody") >= 0 && Bone("NormalBody") >= 0;

    /// Hidden bones for the standing form (default) or the alternate (curled-up) form.
    public IEnumerable<string> HiddenFor(bool alternateForm)
    {
        foreach (var b in Bones.Where(b => !b.Visible)) yield return b.Name;
        if (!HasAlternateForm) yield break;
        foreach (var n in alternateForm ? new[] { "NormalBody", "Normal" } : ["BallBody", "Ball"])
            if (Bone(n) >= 0) yield return n;
    }

    /// The bones a preview hides: <see cref="HiddenFor"/> without the ones the game's animations always show. Some
    /// characters' files have the eyeballs and teeth, the face or the whole body switched off until one plays. (What is
    /// swapped or exported still goes by the file.)
    public IEnumerable<string> PreviewHidden(bool alternateForm = false)
    {
        var hidden = HiddenFor(alternateForm);
        if (Bones.Any(b => b is { Name: "Skl_Root", Visible: false }))
            return HasAlternateForm ? (alternateForm ? ["NormalBody", "Normal"] : new[] { "BallBody", "Ball" }).Where(n => Bone(n) >= 0) : [];
        return hidden.Where(n => n != "Face_Root" && !n.StartsWith("Eyeball", StringComparison.Ordinal) && !n.StartsWith("Teeth", StringComparison.Ordinal) && !n.StartsWith("Tongue", StringComparison.Ordinal));
    }

    public static Matrix4x4 Local(Vector3 s, Quaternion r, Vector3 t) =>
        Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r) * Matrix4x4.CreateTranslation(t);

    /// World matrices for a pose (bones are stored parent-before-child).
    public Matrix4x4[] World(Pose pose)
    {
        var w = new Matrix4x4[Bones.Count];
        for (int i = 0; i < Bones.Count; i++)
        {
            var l = Local(pose.Scale[i], pose.Rotation[i], pose.Translation[i]);
            int p = Bones[i].Parent;
            w[i] = p >= 0 ? l * w[p] : l;
        }
        return w;
    }

    /// Skinning matrices (world * inverse bind) for a pose.
    public Matrix4x4[] Skin(Pose pose)
    {
        var w = World(pose);
        for (int i = 0; i < w.Length; i++) w[i] = Bones[i].InverseBind * w[i];
        return w;
    }

    public (Vector3 Min, Vector3 Max) Bounds()
    {
        var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
        // a part an import leaves out stays in the file as one empty triangle where it was (Darunia's hand, 1.8 m out)
        var drawn = Meshes.Where(m => m.Positions.Any(p => p != m.Positions[0])).ToList();
        foreach (var m in drawn.Count > 0 ? drawn : Meshes) foreach (var p in m.Positions) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
        return Meshes.All(m => m.Positions.Length == 0) ? (Vector3.Zero, Vector3.One) : (min, max);
    }
}

/// Local bone transforms, one entry per bone of the model it belongs to.
public sealed class Pose
{
    public Vector3[] Scale { get; }
    public Quaternion[] Rotation { get; }
    public Vector3[] Translation { get; }

    public Pose(int bones) { Scale = new Vector3[bones]; Rotation = new Quaternion[bones]; Translation = new Vector3[bones]; }

    public static Pose Bind(PreviewModel m)
    {
        var p = new Pose(m.Bones.Count);
        for (int i = 0; i < m.Bones.Count; i++) { p.Scale[i] = m.Bones[i].Scale; p.Rotation[i] = m.Bones[i].Rotation; p.Translation[i] = m.Bones[i].Translation; }
        return p;
    }

    public void CopyFrom(Pose o) { o.Scale.CopyTo(Scale, 0); o.Rotation.CopyTo(Rotation, 0); o.Translation.CopyTo(Translation, 0); }
}

/// A decoded texture (mip 0), RGBA8, top row first.
public sealed record DecodedTexture(string Name, int Width, int Height, byte[] Rgba, bool Srgb, string Format);

/// Supplies textures by name (romfs Tex/&lt;name&gt;.bntx.zs). Implemented by the texture module.
public interface ITextureSource
{
    DecodedTexture? Get(string textureName);
}

/// A model drawn attached to a bone of another model (equipment: sword, shield, masks, items).
public sealed class Attachment
{
    public required PreviewModel Model { get; init; }
    public required string TargetBone { get; init; }       // bone on the character, e.g. Weapon_R, Head
    public Matrix4x4 Offset { get; set; } = Matrix4x4.Identity;  // applied before the bone's world matrix
    public bool Visible { get; set; } = true;
}

public static class BfresMath
{
    /// BFRES Euler XYZ (radians): rotate about X, then Y, then Z (row vectors: Rx * Ry * Rz).
    public static Quaternion FromEulerXYZ(float x, float y, float z) =>
        Quaternion.CreateFromAxisAngle(Vector3.UnitX, x) is var qx && Quaternion.CreateFromAxisAngle(Vector3.UnitY, y) is var qy && Quaternion.CreateFromAxisAngle(Vector3.UnitZ, z) is var qz
            ? qz * qy * qx : Quaternion.Identity;
}

public static class PreviewModelLoader
{
    /// Builds a preview model from a decompressed BFRES. <see cref="PreviewMesh.Indices"/> is LOD0; every detail level is
    /// in <see cref="PreviewMesh.Lods"/>, and the vertex colours _c0 in <see cref="PreviewMesh.Colours"/>. Rigid (0/1 weight) shapes are moved into
    /// model space with their bone's bind transform, exactly like Switch Toolbox does, so every mesh skins the same way.
    public static PreviewModel Load(byte[] plainBfres, string? name = null) => FromRes(ResLoader.Load(plainBfres), name);

    public static PreviewModel FromRes(ResFile res, string? name = null) => FromRes(res, name, fullHelper: false);

    /// Tests: one parse read both ways (the fast reader and the full helper), with each one's time in ms.
    internal static (PreviewModel Fast, PreviewModel Full, double FastMs, double FullMs)? BothReaders(byte[] plainBfres, string? name = null)
    {
        var res = ResLoader.Load(plainBfres);
        if (res.Models.Count == 0) return null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var full = FromRes(res, name, fullHelper: true);
        double fullMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        var fast = FromRes(res, name, fullHelper: false);
        return (fast, full, sw.Elapsed.TotalMilliseconds, fullMs);
    }

    static PreviewShading ShadingOf(Syroot.NintenTools.NSW.Bfres.Material m, PreviewMaterial pmat)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        if (m.ShaderAssign is { } sa)
            for (int q = 0; q < sa.ShaderOptions.Count; q++)
                if (sa.ShaderOptionDict.GetKey(q) is { } k && sa.ShaderOptions[q] is { } v) options[k] = v;
        int Select(string option) => options.TryGetValue(option, out var v) && int.TryParse(v, out int n) && n is >= 110 and <= 115 ? n - 110 : -1;
        var colours = new Vector3?[6];
        float strength = 1, spread = 0;
        if (m.ShaderParamData is { } pd)
            foreach (var p in m.ShaderParams ?? [])
            {
                int at = p.DataOffset;
                if (p.Name.StartsWith("ns_param_color", StringComparison.Ordinal) && int.TryParse(p.Name.AsSpan("ns_param_color".Length), out int c) && c is >= 0 and < 6 && at + 12 <= pd.Length)
                    colours[c] = new Vector3(BitConverter.ToSingle(pd, at), BitConverter.ToSingle(pd, at + 4), BitConverter.ToSingle(pd, at + 8));
                else if (p.Name == Import.Materials.LightRamp.Hard[0].Name && at + 4 <= pd.Length) spread = BitConverter.ToSingle(pd, at);
                else if (p.Name == "ns_emission_intensity" && at + 4 <= pd.Length) strength = BitConverter.ToSingle(pd, at);
            }
        bool hard = pmat.Textures.GetValueOrDefault("_slt0")?.StartsWith("Mt_Ramp", StringComparison.Ordinal) == true && spread == Import.Materials.LightRamp.Hard[0].Value;
        return new PreviewShading
        {
            ParamColours = colours, EmissionStrength = float.IsFinite(strength) ? Math.Clamp(strength, 0, 4) : 1,
            Emits = options.GetValueOrDefault("ns_enable_emission") == "True",
            ExpressionEmission = options.GetValueOrDefault("ns_enable_expression_evaluate") == "True"
                && int.TryParse(options.GetValueOrDefault("ns_emission_select"), out int emissionSelect)
                && emissionSelect is >= 200 and <= 299,
            Hard = hard,
            Skin = options.GetValueOrDefault("ns_soft_diffuse_scatter_color_select") == "1500" && pmat.Textures.ContainsKey("_slt0"),
            ScatterParam = Select("ns_sanda_sss_scatter_color_select"), TransmissionParam = hard ? -1 : Select("ns_transmission_color_select"),
        };
    }

    /// <paramref name="fullHelper"/>: decode through Syroot's VertexBufferHelper (every attribute of the buffer) as
    /// before; the default reads only the attributes the preview uses (VertexReader), with the same values.
    internal static PreviewModel FromRes(ResFile res, string? name, bool fullHelper)
    {
        if (res.Models.Count == 0) throw new InvalidDataException("This BFRES has no model (it may be an animation or texture archive).");
        var mdl = res.Models[0];
        var pm = new PreviewModel { Name = name ?? mdl.Name ?? res.Name ?? "model" };
        var skel = mdl.Skeleton;
        bool euler = skel.FlagsRotation == SkeletonFlagsRotation.EulerXYZ;
        for (int i = 0; i < skel.Bones.Count; i++)
        {
            var b = skel.Bones[i];
            var r = b.Rotation;
            var q = euler ? BfresMath.FromEulerXYZ(r.X, r.Y, r.Z) : Quaternion.Normalize(new Quaternion(r.X, r.Y, r.Z, r.W));
            pm.Bones.Add(new PreviewBone { Name = b.Name ?? $"bone{i}", Parent = b.ParentIndex, Scale = new Vector3(b.Scale.X, b.Scale.Y, b.Scale.Z), Rotation = q, Translation = new Vector3(b.Position.X, b.Position.Y, b.Position.Z), Visible = b.Visible });
            pm.BoneIndex.TryAdd(pm.Bones[i].Name, i);
        }
        var bind = pm.World(Pose.Bind(pm));
        for (int i = 0; i < bind.Length; i++)
        {
            pm.Bones[i].BindWorld = bind[i];
            pm.Bones[i].InverseBind = Matrix4x4.Invert(bind[i], out var inv) ? inv : Matrix4x4.Identity;
        }
        var matrixToBone = skel.MatrixToBoneList?.ToArray() ?? [];

        foreach (var m in mdl.Materials)
        {
            var pmat = new PreviewMaterial { Name = m.Name ?? "material" };
            var samplerNames = m.SamplerDict is { } sd ? Enumerable.Range(0, sd.Count).Select(sd.GetKey).ToList() : [];
            for (int i = 0; i < (m.TextureRefs?.Count ?? 0); i++)
                pmat.Textures[i < samplerNames.Count ? samplerNames[i] : $"t{i}"] = m.TextureRefs![i];
            try
            {
                foreach (var ri in m.RenderInfos ?? [])
                {
                    switch (ri.Name)
                    {
                        case "gsys_alpha_test_enable": pmat.AlphaTest = ri.Type == Syroot.NintenTools.NSW.Bfres.RenderInfoType.String ? ri.GetValueStrings().FirstOrDefault() == "true" : ri.Type == Syroot.NintenTools.NSW.Bfres.RenderInfoType.Int32 && ri.GetValueInt32s().FirstOrDefault() != 0; break;
                        case "gsys_alpha_test_value": if (ri.Type == Syroot.NintenTools.NSW.Bfres.RenderInfoType.Single) pmat.AlphaRef = ri.GetValueSingles().FirstOrDefault(0.5f); else if (ri.Type == Syroot.NintenTools.NSW.Bfres.RenderInfoType.String && float.TryParse(ri.GetValueStrings().FirstOrDefault(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var av)) pmat.AlphaRef = av; break;
                        case "gsys_render_state_mode": pmat.Translucent = ri.Type == Syroot.NintenTools.NSW.Bfres.RenderInfoType.String && ri.GetValueStrings().FirstOrDefault() is "translucent" or "custom"; break;
                        case "gsys_render_state_display_face": if (ri.Type == Syroot.NintenTools.NSW.Bfres.RenderInfoType.String) pmat.Faces = ri.GetValueStrings().FirstOrDefault() switch { "front" => DrawnFaces.Front, "back" => DrawnFaces.Back, "none" => DrawnFaces.None, _ => DrawnFaces.Both }; break;
                    }
                }
            }
            catch { pmat.AlphaTest = true; }   // unreadable render info: keep the old cut-out behaviour
            try
            {
                // the cut-off the shader tests against (game files leave the render info value empty)
                var ar = m.ShaderParams?.FirstOrDefault(x => x.Name == "gsys_alpha_test_ref_value");
                if (ar != null && m.ShaderParamData is { } pda && ar.DataOffset + 4 <= pda.Length)
                {
                    float v = BitConverter.ToSingle(pda, ar.DataOffset);
                    if (float.IsFinite(v) && v > 0 && v < 1) pmat.AlphaRef = v;
                }
                var c0 = m.ShaderParams?.FirstOrDefault(x => x.Name == "ns_param_color0");
                if (c0 != null && m.ShaderParamData is { } pd0 && c0.DataOffset + 12 <= pd0.Length)
                    pmat.ParamColor0 = new Vector3(BitConverter.ToSingle(pd0, c0.DataOffset), BitConverter.ToSingle(pd0, c0.DataOffset + 4), BitConverter.ToSingle(pd0, c0.DataOffset + 8));
                if (EyeLayers.IsEyeName(pmat.Name) && m.ShaderParamData is { } pd2)
                    pmat.EyeLook = EyeLayers.EyeLook.From(n => m.ShaderParams?.FirstOrDefault(x => x.Name == n) is { } q && q.DataOffset + (n is EyeLayers.PupilParam or EyeLayers.SizeParam ? 4 : 16) is var end && end <= pd2.Length ? pd2.AsSpan(q.DataOffset, end - q.DataOffset).ToArray() : null);
                if (m.ShaderAssign is not { } sa0) pmat.VertexColours = true;
                else
                    for (int q = 0; q < sa0.AttribAssigns.Count; q++)
                        if (sa0.AttribAssignDict.GetKey(q) == "_c0" && sa0.AttribAssigns[q] is { Length: > 0 } av0 && !av0.StartsWith('<')) pmat.VertexColours = true;
                if (m.ShaderAssign is { } sx)
                {
                    // the albedo sampler's texture (sampler assign _a0 -> the material's sampler name -> its texture)
                    for (int q = 0; q < sx.SamplerAssigns.Count; q++)
                        if (sx.SamplerAssignDict.GetKey(q) == "_a0" && sx.SamplerAssigns[q] is { Length: > 0 } sn && pmat.Textures.TryGetValue(sn, out var st)) pmat.AlbedoSlotTexture = st;
                    string? alphaSel = null, alphaCh = null, coord = null, mapping = null;
                    for (int q = 0; q < sx.ShaderOptions.Count; q++)
                        switch (sx.ShaderOptionDict.GetKey(q))
                        {
                            case "ns_alpha_select": alphaSel = sx.ShaderOptions[q]; break;
                            case "ns_alpha_channel": alphaCh = sx.ShaderOptions[q]; break;
                            case "ns_texture0_texcoord": coord = sx.ShaderOptions[q]; break;
                            case "ns_texcoord1_mapping": mapping = sx.ShaderOptions[q]; break;
                        }
                    if (alphaSel == "200" && int.TryParse(alphaCh, out int ach)) pmat.AlphaChannel = ach;
                    pmat.PictureOnSecondUvs = PreviewMaterial.OnSecondUvs(coord, mapping);
                    pmat.Uvs = MaterialUvs.Read(m);
                }
                if (m.ShaderAssign is { } sa)
                    for (int q = 0; q < sa.ShaderOptions.Count; q++)
                        if (sa.ShaderOptionDict.GetKey(q) == "ns_albedo_select" && int.TryParse(sa.ShaderOptions[q], out int sel) && sel is >= 110 and <= 115)
                        {
                            string pn = $"ns_param_color{sel - 110}";
                            var sp = m.ShaderParams?.FirstOrDefault(x => x.Name == pn);
                            if (sp != null && m.ShaderParamData is { } pd && sp.DataOffset + 12 <= pd.Length)
                                pmat.ConstantAlbedo = new Vector3(BitConverter.ToSingle(pd, sp.DataOffset), BitConverter.ToSingle(pd, sp.DataOffset + 4), BitConverter.ToSingle(pd, sp.DataOffset + 8));
                        }
            }
            catch { }
            try { pmat.Shading = ShadingOf(m, pmat); }
            catch { }
            pm.Materials.Add(pmat);
        }

        foreach (var sh in mdl.Shapes)
        {
            var vb = mdl.VertexBuffers[sh.VertexBufferIndex];
            VertexBufferHelper? helper = null;   // only for formats VertexReader doesn't convert (or the reference path)
            Vector4[] Attr(string n) =>
                (fullHelper ? null : VertexReader.Read(vb, n))
                ?? ((helper ??= new VertexBufferHelper(vb, Syroot.BinaryData.ByteOrder.LittleEndian)).Attributes.FirstOrDefault(a => a.Name == n) is { } a ? a.Data.Select(v => new Vector4(v.X, v.Y, v.Z, v.W)).ToArray() : []);
            var pos = Attr("_p0"); var nrm = Attr("_n0"); var uv = Attr("_u0");
            var i0 = Attr("_i0"); var i1 = Attr("_i1"); var w0 = Attr("_w0"); var w1 = Attr("_w1");
            int n = pos.Length;
            var c0 = Attr("_c0");
            int skin = sh.VertexSkinCount;
            int infl = Math.Max(1, skin);
            var bones = new int[n * infl];
            var weights = new float[n * infl];
            var P = new Vector3[n]; var N = new Vector3[n]; var U = new Vector2[n];
            for (int v = 0; v < n; v++)
            {
                P[v] = new Vector3(pos[v].X, pos[v].Y, pos[v].Z);
                N[v] = nrm.Length > v ? Vector3.Normalize(new Vector3(nrm[v].X, nrm[v].Y, nrm[v].Z)) : Vector3.UnitY;
                U[v] = uv.Length > v ? new Vector2(uv[v].X, uv[v].Y) : Vector2.Zero;
                if (skin <= 1)
                {
                    int bone = skin == 1 && i0.Length > v ? Map((int)i0[v].X) : sh.BoneIndex;
                    bones[v] = bone; weights[v] = 1;
                    var bw = bone >= 0 && bone < bind.Length ? bind[bone] : Matrix4x4.Identity;
                    P[v] = Vector3.Transform(P[v], bw);
                    N[v] = Vector3.Normalize(Vector3.TransformNormal(N[v], bw));
                    continue;
                }
                float sum = 0;
                for (int k = 0; k < skin; k++)
                {
                    var iv = k < 4 ? i0 : i1; var wv = k < 4 ? w0 : w1;
                    float idx = iv.Length > v ? Comp(iv[v], k & 3) : 0;
                    float wgt = wv.Length > v ? Comp(wv[v], k & 3) : (k == 0 ? 1 : 0);
                    bones[v * infl + k] = Map((int)idx);
                    weights[v * infl + k] = wgt;
                    sum += wgt;
                }
                if (sum > 0) for (int k = 0; k < skin; k++) weights[v * infl + k] /= sum;
            }
            var lods = new uint[sh.Meshes.Count][];
            for (int l = 0; l < lods.Length; l++)
            {
                var ml = sh.Meshes[l];
                lods[l] = (fullHelper ? null : VertexReader.Indices(ml)) ?? ml.GetIndices().Select(x => x + ml.FirstVertex).ToArray();
            }
            var idxs = lods[0];
            Vector4[]? colours = c0.Length == n && n > 0 ? c0 : null;
            var second = sh.MaterialIndex < pm.Materials.Count && pm.Materials[sh.MaterialIndex].PictureOnSecondUvs ? Attr("_u1") : [];
            pm.Meshes.Add(new PreviewMesh { Name = sh.Name ?? "shape", Material = sh.MaterialIndex, Positions = P, Normals = N, Uv0 = U, PictureUv = second.Length == n && n > 0 ? second.Select(q => new Vector2(q.X, q.Y)).ToArray() : null, Indices = idxs, Lods = lods, Colours = colours, Influences = infl, Bones = bones, Weights = weights });
        }
        return pm;

        int Map(int matrixIndex) => matrixIndex >= 0 && matrixIndex < matrixToBone.Length ? matrixToBone[matrixIndex] : 0;
        static float Comp(Vector4 v, int c) => c switch { 0 => v.X, 1 => v.Y, 2 => v.Z, _ => v.W };
    }
}
