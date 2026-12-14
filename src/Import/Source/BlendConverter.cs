using System.Security.Cryptography;
using System.Text;
using OotModStudio.Workspace;

namespace OotModStudio.Import.Source;

/// Reads .blend files by having Blender (headless) export them to GLB, which keeps the skeleton, skin weights,
/// material colours and packed/linked textures (FBX export drops packed images and most material colours).
/// Results are cached by the .blend's path and modification time, so an unchanged file converts once.
public static class BlendConverter
{
    /// Set from the app's settings; otherwise common install folders are searched.
    public static string? BlenderExe { get; set; }

    /// .blend, and Blender's backups of it (.blend1, .blend2, …).
    public static bool IsBlend(string file) => FileIdentification.IsBlend(file);

    public static string? FindBlender() => Candidates().FirstOrDefault();

    /// Tests: the folders looked in instead of this PC's Program Files and Steam libraries.
    internal static IReadOnlyList<string>? RootsForTests { get => Roots.Value; set => Roots.Value = value; }
    static readonly AsyncLocal<IReadOnlyList<string>?> Roots = new();

    /// Every Blender there is, the one to use first: one that stood in for a build that failed (Repair.BlenderRuns),
    /// the one set, then the newest installed.
    internal static List<string> Candidates()
    {
        var all = Installed();
        if (all.Count > 0 && Repair.BlenderRuns.StandsInFor(all[0]) is { } better) all.Insert(0, better);
        return [.. all.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// The set one, then the installed ones, newest version first (by number: 4.10 is newer than 4.9).
    internal static List<string> Installed()
    {
        if (!OperatingSystem.IsWindows() && RootsForTests == null)
        {
            var unix = new List<string>();
            if (BlenderExe != null && File.Exists(BlenderExe)) unix.Add(BlenderExe);
            if (FindBlenderUnix() is { } found) unix.Add(found);
            return [.. unix.Distinct(StringComparer.Ordinal)];
        }
        static Version VersionIn(string folder) =>
            System.Text.RegularExpressions.Regex.Match(Path.GetFileName(folder), @"\d+(\.\d+)+") is { Success: true } m && Version.TryParse(m.Value, out var v) ? v : new Version(0, 0);
        var candidates = new List<string>();
        if (BlenderExe != null) candidates.Add(BlenderExe);
        foreach (var root in RootsForTests ?? [.. new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }])
        {
            if (File.Exists(root)) { candidates.Add(root); continue; }   // tests: a program itself
            var bf = Path.Combine(root, "Blender Foundation");
            if (Directory.Exists(bf)) candidates.AddRange(Directory.EnumerateDirectories(bf).OrderByDescending(VersionIn).ThenByDescending(d => d, StringComparer.OrdinalIgnoreCase).Select(d => Path.Combine(d, "blender.exe")));
            candidates.Add(Path.Combine(root, "Steam", "steamapps", "common", "Blender", "blender.exe"));
        }
        if (RootsForTests == null) foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            candidates.Add(Path.Combine(drive.RootDirectory.FullName, "SteamLibrary", "steamapps", "common", "Blender", "blender.exe"));
            candidates.Add(Path.Combine(drive.RootDirectory.FullName, "Program Files", "Steam", "steamapps", "common", "Blender", "blender.exe"));
        }
        return [.. candidates.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    static string? FindBlenderUnix()
    {
        var candidates = new List<string>();
        if (OperatingSystem.IsMacOS())
        {
            candidates.Add("/Applications/Blender.app/Contents/MacOS/Blender");
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home) && Path.IsPathFullyQualified(home))
                candidates.Add(Path.Combine(home, "Applications", "Blender.app", "Contents/MacOS/Blender"));
            candidates.Add("/opt/homebrew/bin/blender");
            candidates.Add("/usr/local/bin/blender");
        }
        else
        {
            candidates.Add("/usr/bin/blender");
            candidates.Add("/usr/local/bin/blender");
            candidates.Add("/snap/bin/blender");
        }
        if (candidates.FirstOrDefault(IsUnixExecutable) is { } found) return found;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Path.IsPathFullyQualified(dir)) continue;
            try { if (Path.Combine(dir, "blender") is var p && IsUnixExecutable(p)) return p; } catch (ArgumentException) { }
        }
        return null;
    }

    static bool IsUnixExecutable(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path)) return false;
        try
        {
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static string CacheDir => Workspace.ImportCopies.Converted;

    /// Bumped whenever the export script changes, so cached conversions made by an older script are redone.
    const int ScriptVersion = 3;

    const string Script = """
        import bpy, sys, json
        out = sys.argv[sys.argv.index('--') + 1]
        # objects hidden in Blender (eye icon, disabled for render, or in a hidden collection): the import screen starts
        # with these left out; they're still exported so they can be ticked back on
        hidden = []
        for o in bpy.data.objects:
            if o.type != 'MESH': continue
            try: vis = o.visible_get()
            except Exception: vis = not o.hide_get()
            if not vis or o.hide_render or o.hide_viewport: hidden.append(o.name)
        with open(out + '.hidden.json', 'w', encoding='utf-8') as fh: json.dump(hidden, fh)
        # make every object visible to the exporter (hidden collections would otherwise be skipped)
        for o in bpy.data.objects:
            try: o.hide_set(False)
            except Exception: pass
        args = dict(filepath=out, export_format='GLB', export_skins=True, export_apply=True,
                    export_animations=False, export_yup=True, export_image_format='AUTO')
        # vertex colours: Blender 4.2+ only exports them when a material reads them unless asked; older versions use export_colors
        props = bpy.ops.export_scene.gltf.get_rna_type().properties.keys()
        if 'export_vertex_color' in props: args['export_vertex_color'] = 'ACTIVE'
        if 'export_all_vertex_colors' in props: args['export_all_vertex_colors'] = True
        if 'export_colors' in props: args['export_colors'] = True
        bpy.ops.export_scene.gltf(**args)
        print('OOT_EXPORT_OK')
        """;

    /// Names of the mesh objects hidden in the .blend a GLB was converted from (written next to it by the export
    /// script); empty for other files or older conversions.
    public static IReadOnlyList<string> HiddenObjects(string glb)
    {
        try
        {
            var f = glb + ".hidden.json";
            return File.Exists(f) ? System.Text.Json.JsonSerializer.Deserialize<List<string>>(File.ReadAllText(f)) ?? [] : [];
        }
        catch { return []; }
    }

    /// Converts (or reuses the cached conversion of) a .blend to a .glb and returns its path.
    public static string ToGlb(string blend, IProgress<(double frac, string step)>? progress = null)
    {
        var fi = new FileInfo(blend);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{ScriptVersion}|{fi.FullName.ToLowerInvariant()}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}")))[..16];
        Directory.CreateDirectory(CacheDir);
        string glb = Path.Combine(CacheDir, $"{Path.GetFileNameWithoutExtension(blend)}_{key}.glb");
        if (File.Exists(glb) && new FileInfo(glb).Length > 0) { progress?.Report((0.1, "using the cached Blender conversion")); return Workspace.KeptFiles.Used(glb); }
        foreach (var old in Directory.EnumerateFiles(CacheDir, Path.GetFileNameWithoutExtension(blend) + "_*.glb*")) try { File.Delete(old); } catch { }

        string script = Path.Combine(CacheDir, "export_glb.py");
        File.WriteAllText(script, Script.Replace("\r\n", "\n"));
        progress?.Report((0.05, "Blender is exporting the .blend (this takes a few seconds)"));
        Repair.BlenderRuns.Run(["-b", fi.FullName, "--python", script, "--", glb], "OOT_EXPORT_OK", glb, $"Blender couldn't export {Path.GetFileName(blend)}", TimeSpan.FromMinutes(5));
        progress?.Report((0.15, "converted"));
        return glb;
    }
}
