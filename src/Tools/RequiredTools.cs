using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using OotModStudio.Workspace;

namespace OotModStudio.Tools;

public enum RequiredTool { Toolbox, Calculator }

/// What was found for one required tool. <see cref="Folder"/>: where its libraries are read from (Switch Toolbox's Lib
/// folder; the RESTBL Calculator's assemblies, taken out of its restbl.exe). <see cref="Problem"/>: one plain line, null
/// when it is ready. <see cref="WrongBuild"/>: it is there, but not a build the app can use.
public sealed record ToolState(RequiredTool Tool, string? Path, string? Folder, string? Problem, bool WrongBuild = false)
{
    public bool Ready => Problem == null;
    /// What is wrong with the tool itself when the app uses the libraries it kept from the last build that worked
    /// (Repair.ToolRepair); null when the tool is fine, or not ready at all.
    public string? Fallback { get; init; }
    public string Name => RequiredTools.NameOf(Tool);
}

/// The two free programs the app needs and does not include: Switch Toolbox (its Syroot BFRES/BNTX libraries) and the
/// RESTBL Calculator (its size-table engine). The app is compiled against reference copies of their libraries and loads
/// the user's own copies at run time, through <see cref="AssemblyLoadContext.Default"/>'s Resolving event, which is
/// registered when this assembly is first used (before any of their types can be). Nothing here touches their types.
public static partial class RequiredTools
{
    public const string ToolboxPage = "https://github.com/KillzXGaming/Switch-Toolbox";
    public const string CalculatorPage = "https://github.com/BladesawStudios/RSTBTool";
    public const string ToolboxCredit = "made by KillzXGaming and contributors";
    public const string CalculatorCredit = "made by Mindstormman (BladesawStudios), with Lord Bubbles and dt-12345";
    public const string CalculatorExe = "restbl.exe";

    public static string NameOf(RequiredTool t) => t == RequiredTool.Toolbox ? "Switch Toolbox" : "RESTBL Calculator";

    /// Switch Toolbox's libraries the app uses (in its Lib folder, and beside Toolbox.exe in older builds).
    public static readonly string[] ToolboxDlls = ["Syroot.NintenTools.NSW.Bfres.dll", "Syroot.NintenTools.NSW.Bntx.dll", "Syroot.Maths.dll", "Syroot.BinaryData.dll"];
    /// The RESTBL Calculator's assemblies the app uses (bundled inside its restbl.exe).
    public static readonly string[] CalculatorDlls = ["RestblCalculator.Core.dll", "RstbSharp.dll", "SarcSharp.dll", "Yaz0Sharp.dll", "ZsDicSharp.dll"];

    /// Types and methods the app calls: a build without them is the wrong one.
    static readonly (string Dll, string Type, string[] Members)[] ToolboxNeeds =
    [
        ("Syroot.NintenTools.NSW.Bfres.dll", "Syroot.NintenTools.NSW.Bfres.ResFile", [".ctor"]),
        ("Syroot.NintenTools.NSW.Bfres.dll", "Syroot.NintenTools.NSW.Bfres.Helpers.VertexBufferHelper", [".ctor"]),
        ("Syroot.NintenTools.NSW.Bntx.dll", "Syroot.NintenTools.NSW.Bntx.BntxFile", [".ctor"]),
        ("Syroot.BinaryData.dll", "Syroot.BinaryData.ByteOrder", []),
        ("Syroot.Maths.dll", "Syroot.Maths.Vector4F", []),
    ];
    static readonly (string Dll, string Type, string[] Members)[] CalculatorNeeds =
    [
        ("RstbSharp.dll", "RSTBSharp.OotSizeCalculator", ["Calculate", "CanonicalName"]),
        ("RstbSharp.dll", "RSTBSharp.ResourceSizeTable", ["FromBinary", "ToBinary", "TryGetSize", "SetSize", "Remove"]),
        ("RestblCalculator.Core.dll", "RestblCalculator.Core.RestblGenerator", ["Generate", "GenerateAll", "FileVersion"]),
        ("RestblCalculator.Core.dll", "RestblCalculator.Core.Oot", [".ctor"]),
        ("RestblCalculator.Core.dll", "RestblCalculator.Core.TableData", ["Load", "Save", "Versions"]),
        ("RestblCalculator.Core.dll", "RestblCalculator.Core.Checksums", ["Load", "Save", "Find", "Hash", "Key"]),
        ("ZsDicSharp.dll", "ZsDicSharp.ZsDic", ["FromPack", "Dictionaryless", "Compress", "Decompress", "FrameDictionaryId"]),
        ("SarcSharp.dll", "SarcSharp.SarcFile", ["FromBinary", "Write"]),
    ];

    // ------------------------------------------------------------------ loading

    static readonly object Gate = new();
    static string? _toolboxFolder, _calculatorFolder;
    static bool _fromConfigTried;

    /// Hooks the loader before anything in the app can need the tools' types.
    [ModuleInitializer]
    internal static void Register()
    {
        AssemblyLoadContext.Default.Resolving += Resolve;
        if (OperatingSystem.IsWindows()) NativeLibrary.SetDllImportResolver(typeof(RequiredTools).Assembly, ResolveNative);
    }

    /// The texture swizzle library that ships beside Toolbox.exe (tegra_swizzle by ScanMountGoat). No longer required
    /// now that <see cref="Preview.Textures.TegraSwizzle"/> handles block-linear deswizzling in managed code.
    public const string SwizzleDll = "tegra_swizzle_x64.dll";

    /// Where the swizzle library is in a Toolbox folder: beside the exe, else in Lib. Null: not there.
    public static string? SwizzleIn(string? toolboxLibraries)
    {
        if (toolboxLibraries == null) return null;
        foreach (var d in new[] { Path.GetDirectoryName(toolboxLibraries.TrimEnd('\\', '/')), toolboxLibraries })
            if (d != null && File.Exists(Path.Combine(d, SwizzleDll))) return Path.Combine(d, SwizzleDll);
        return null;
    }

    static IntPtr ResolveNative(string name, Assembly assembly, DllImportSearchPath? search)
    {
        if (!OperatingSystem.IsWindows() || !name.StartsWith("tegra_swizzle", StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
        if (InUse.Toolbox == null) Resolve(AssemblyLoadContext.Default, new AssemblyName("Syroot.BinaryData"));   // sets the folders from the settings
        if (SwizzleIn(InUse.Toolbox) is not { } file) return IntPtr.Zero;
        // a copy is loaded, so the Toolbox's own file stays free to be updated or deleted while the app runs
        var bytes = File.ReadAllBytes(file);
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OotModStudio", "toolbox", Convert.ToHexString(SHA256.HashData(bytes))[..16]);
        string copy = Path.Combine(dir, SwizzleDll);
        try { if (!File.Exists(copy)) { Directory.CreateDirectory(dir); File.WriteAllBytes(copy, bytes); } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { copy = file; }
        return NativeLibrary.Load(copy);
    }

    /// Where the tools' libraries are loaded from from now on (the folders of <see cref="ToolState.Folder"/>).
    public static void Use(string? toolboxFolder, string? calculatorFolder)
    {
        lock (Gate) { _toolboxFolder = toolboxFolder ?? _toolboxFolder; _calculatorFolder = calculatorFolder ?? _calculatorFolder; }
    }

    /// The folders in use (null: not set yet).
    public static (string? Toolbox, string? Calculator) InUse { get { lock (Gate) return (_toolboxFolder, _calculatorFolder); } }

    static Assembly? Resolve(AssemblyLoadContext alc, AssemblyName name)
    {
        // RESTBL Calculator 1.0.2 is built against a ZstdSharp fork numbered 0.8.8.1 (same name and key, only the
        // compressor's matching differs): it gets the app's own copy
        if (name.Name == "ZstdSharp") return typeof(ZstdSharp.Compressor).Assembly;
        string file = name.Name + ".dll";
        bool toolbox = ToolboxDlls.Contains(file, StringComparer.OrdinalIgnoreCase), calc = !toolbox && CalculatorDlls.Contains(file, StringComparer.OrdinalIgnoreCase);
        if (!toolbox && !calc) return null;
        string? dir;
        lock (Gate)
        {
            // something needed them before the start-up check set the folders (a command, a test): the settings say where
            dir = toolbox ? _toolboxFolder : _calculatorFolder;
            if (dir == null && !_fromConfigTried)
            {
                _fromConfigTried = true;
                try
                {
                    var cfg = StudioConfig.Load();
                    var (tb, rc) = Check(cfg);
                    _toolboxFolder ??= tb.Folder; _calculatorFolder ??= rc.Folder;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
            }
            dir = toolbox ? _toolboxFolder : _calculatorFolder;
        }
        string? path = dir == null ? null : Path.Combine(dir, file);
        if (path == null || !File.Exists(path)) return null;
        // read, not mapped: the tool's files stay free to be updated or deleted while the app runs
        return alc.LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
    }

    /// A plain explanation when an error comes from a tool that is gone or is the wrong build; null for any other error.
    public static string? Explain(Exception? e)
    {
        for (var x = e; x != null; x = x.InnerException)
        {
            string text = x switch
            {
                FileNotFoundException f => f.FileName ?? f.Message,
                FileLoadException f => f.FileName ?? f.Message,
                BadImageFormatException f => f.FileName ?? f.Message,
                TypeLoadException t => t.TypeName + " " + t.Message,
                MissingMemberException m => m.Message,
                _ => "",
            };
            if (text.Length == 0) continue;
            bool tb = text.Contains("Syroot", StringComparison.OrdinalIgnoreCase);
            bool rc = !tb && (text.Contains("RstbSharp", StringComparison.OrdinalIgnoreCase) || text.Contains("RSTBSharp", StringComparison.Ordinal) || text.Contains("RestblCalculator", StringComparison.OrdinalIgnoreCase)
                              || text.Contains("SarcSharp", StringComparison.OrdinalIgnoreCase) || text.Contains("ZsDicSharp", StringComparison.OrdinalIgnoreCase) || text.Contains("Yaz0Sharp", StringComparison.OrdinalIgnoreCase));
            if (!tb && !rc) continue;
            var tool = tb ? RequiredTool.Toolbox : RequiredTool.Calculator;
            string? where = tb ? InUse.Toolbox : InUse.Calculator;
            return x is FileNotFoundException or FileLoadException
                ? $"{NameOf(tool)} can't be read{(where != null ? $" from {where}" : "")}: it was moved or deleted. Restart OoT Mod Studio to set it up again."
                : $"This {NameOf(tool)} build is missing a part the app uses ({x.Message}). Restart OoT Mod Studio to download the right build.";
        }
        return null;
    }

    // ------------------------------------------------------------------ checking

    /// Both tools as the settings give them (paths left out are looked for in the usual places and filled in).
    /// Ready ones are put to use (<see cref="Use"/>) unless <paramref name="use"/> is false. Quick: no library is loaded, only its metadata read.
    public static (ToolState Toolbox, ToolState Calculator) Check(StudioConfig cfg, string? cache = null, bool use = true)
    {
        cfg.ToolboxExe = FindToolbox(cfg.ToolboxExe) ?? cfg.ToolboxExe;
        var tb = CheckToolbox(cfg.ToolboxExe);
        string? exe = FindCalculator(cfg.RestblTool, cfg.DataRoot);
        var rc = CheckCalculator(exe, cache);
        if (rc.Ready && DataFolder(cfg.DataRoot) == null)
        {
            // known by its exe only: its own Data folder
            if (exe != null && DataFolder(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(exe))!, "Data")) is { } data) cfg.DataRoot = data;
            else rc = rc with { Problem = "The RESTBL Calculator's Data folder (with oot\\ in it) wasn't found next to it.", WrongBuild = true };
        }
        // a tool that is gone, or was updated to a build the app can't use: the libraries kept from the last good one
        if (!tb.Ready && !string.IsNullOrWhiteSpace(cfg.ToolboxExe)) tb = Kept(tb, ToolboxNeeds);
        if (!rc.Ready && DataFolder(cfg.DataRoot) != null)
            rc = Kept(rc.Path != null ? rc : rc with { Problem = $"The RESTBL Calculator (restbl.exe) isn't beside its Data folder {cfg.DataRoot} any more." }, CalculatorNeeds);
        if (use && (tb.Ready || rc.Ready)) Use(tb.Ready ? tb.Folder : null, rc.Ready ? rc.Folder : null);
        return (tb, rc);
    }

    static ToolState Kept(ToolState s, (string Dll, string Type, string[] Members)[] needs) =>
        Repair.ToolRepair.KeptLibraries(s.Tool) is { } kept && Missing(kept, needs) == null ? s with { Folder = kept, Fallback = s.Problem, Problem = null, WrongBuild = false } : s;

    /// True when both are ready (and then in use).
    public static bool Ready(StudioConfig cfg) => Check(cfg) is var (tb, rc) && tb.Ready && rc.Ready;

    /// The one line a command prints when a tool isn't ready; null when both are.
    public static string? CommandLineProblem(StudioConfig cfg)
    {
        Repair.ToolRepair.Settle(cfg);   // a tool that moved is found again first
        var (tb, rc) = Check(cfg);
        var bad = new[] { tb, rc }.Where(s => !s.Ready).ToList();
        if (bad.Count == 0) return null;
        return string.Join(" ", bad.Select(s => s.Problem)) + " Run \"OotModStudio tools install\" to download " + (bad.Count == 2 ? "both" : "it") + ", or set the path with \"OotModStudio config\".";
    }

    /// Tests: no tool is looked for beside the app or in its own Tools folder (a PC that has none there).
    internal static bool OnlySetPathsForTests { get => OnlySet.Value; set => OnlySet.Value = value; }
    static readonly AsyncLocal<bool> OnlySet = new();

    /// Toolbox.exe: the given one, else beside the app or in a SwitchToolbox folder above it.
    public static string? FindToolbox(string? hint)
    {
        if (!string.IsNullOrWhiteSpace(hint) && File.Exists(hint)) return hint;
        if (OnlySetPathsForTests) return null;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; dir != null && i < 8; i++, dir = dir.Parent)
            foreach (var cand in new[] { Path.Combine(dir.FullName, "Toolbox.exe"), Path.Combine(dir.FullName, "SwitchToolbox", "Toolbox.exe") })
                if (File.Exists(cand)) return cand;
        return File.Exists(Path.Combine(UpstreamTools.DefaultToolboxDir, "Toolbox.exe")) ? Path.Combine(UpstreamTools.DefaultToolboxDir, "Toolbox.exe") : null;
    }

    /// The folder Switch Toolbox's libraries are in: its Lib folder, else the exe's own folder. Null: neither has them.
    public static string? ToolboxLibraries(string? toolboxExe)
    {
        if (string.IsNullOrWhiteSpace(toolboxExe)) return null;
        string dir = Directory.Exists(toolboxExe) ? toolboxExe : Path.GetDirectoryName(Path.GetFullPath(toolboxExe))!;
        foreach (var d in new[] { Path.Combine(dir, "Lib"), dir })
            if (ToolboxDlls.All(f => File.Exists(Path.Combine(d, f)))) return d;
        return null;
    }

    internal static ToolState CheckToolbox(string? toolboxExe)
    {
        const RequiredTool t = RequiredTool.Toolbox;
        if (string.IsNullOrWhiteSpace(toolboxExe)) return new(t, null, null, "Switch Toolbox isn't set up.");
        if (!File.Exists(toolboxExe) && !Directory.Exists(toolboxExe)) return new(t, toolboxExe, null, $"Switch Toolbox isn't at {toolboxExe} any more.");
        if (ToolboxLibraries(toolboxExe) is not { } lib)
            return new(t, toolboxExe, null, $"The Switch Toolbox at {Path.GetDirectoryName(Path.GetFullPath(toolboxExe))} has no Syroot BFRES/BNTX libraries (Lib folder): it isn't a build the app can use.", true);
        return Missing(lib, ToolboxNeeds) is { } miss
            ? new(t, toolboxExe, lib, $"The Switch Toolbox at {Path.GetDirectoryName(Path.GetFullPath(toolboxExe))} is a build the app can't use: {miss}.", true)
            : new(t, toolboxExe, lib, null);
    }

    /// The RESTBL Calculator's Data folder (it has oot\ in it): the folder itself or its parent's Data. Null: none.
    public static string? DataFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (Directory.Exists(Path.Combine(path, "oot"))) return Path.GetFullPath(path);
            if (Directory.Exists(Path.Combine(path, "Data", "oot"))) return Path.GetFullPath(Path.Combine(path, "Data"));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { }
        return null;
    }

    /// The RESTBL Calculator a path means: restbl.exe itself, a folder with it (or with its assemblies), or such a
    /// folder's Data folder. Null: none there.
    public static string? CalculatorAt(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (File.Exists(path)) return Path.GetFileName(path).Equals(CalculatorExe, StringComparison.OrdinalIgnoreCase) ? Path.GetFullPath(path) : CalculatorAt(Path.GetDirectoryName(Path.GetFullPath(path)));
            if (!Directory.Exists(path)) return null;
            foreach (var dir in new[] { Path.GetFullPath(path), Path.GetDirectoryName(Path.GetFullPath(path).TrimEnd('\\', '/')) })
            {
                if (dir == null) continue;
                if (File.Exists(Path.Combine(dir, CalculatorExe))) return Path.Combine(dir, CalculatorExe);
                if (CalculatorDlls.All(f => File.Exists(Path.Combine(dir, f)))) return dir;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return null;
    }

    /// The set one, the one the Data folder belongs to, else one beside the app or in the app's own tools folder.
    public static string? FindCalculator(string? set, string? dataRoot)
    {
        if ((CalculatorAt(set) ?? CalculatorAt(dataRoot)) is { } known) return known;
        if (OnlySetPathsForTests) return null;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; dir != null && i < 8; i++, dir = dir.Parent)
            try
            {
                if (File.Exists(Path.Combine(dir.FullName, CalculatorExe))) return Path.Combine(dir.FullName, CalculatorExe);
                foreach (var sib in dir.EnumerateDirectories("RestblCalculator*"))
                    if (File.Exists(Path.Combine(sib.FullName, CalculatorExe))) return Path.Combine(sib.FullName, CalculatorExe);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return CalculatorAt(UpstreamTools.DefaultRestblDir);
    }

    internal static ToolState CheckCalculator(string? found, string? cache = null)
    {
        const RequiredTool t = RequiredTool.Calculator;
        if (found == null) return new(t, null, null, "The RESTBL Calculator isn't set up.");
        try
        {
            string dir = Assemblies(found, cache);
            return Missing(dir, CalculatorNeeds) is { } miss
                ? new(t, found, dir, $"The RESTBL Calculator at {found} is a build the app can't use: {miss}.", true)
                : new(t, found, dir, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException)
        {
            return new(t, found, null, $"The RESTBL Calculator at {found} can't be used: {e.Message}", true);
        }
    }

    /// The folder with its assemblies: the one given, or restbl.exe's taken out into <paramref name="cache"/>\&lt;key&gt;
    /// once (the key follows the exe's path, size and time, so a new build gets a folder of its own).
    internal static string Assemblies(string found, string? cache = null)
    {
        if (Directory.Exists(found)) return found;
        var info = new FileInfo(found);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{info.FullName.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")))[..16].ToLowerInvariant();
        string dir = Path.Combine(cache ?? Path.Combine(AppPaths.Local, "restbl"), key);
        if (CalculatorDlls.All(f => File.Exists(Path.Combine(dir, f)))) return dir;
        var bundle = SingleFileBundle.List(found);
        string tmp = dir + "." + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(tmp);
        try
        {
            foreach (var name in CalculatorDlls)
                File.WriteAllBytes(Path.Combine(tmp, name), SingleFileBundle.ReadFile(found, bundle.FirstOrDefault(e => Path.GetFileName(e.Path).Equals(name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException($"{Path.GetFileName(found)} doesn't hold {name}: it isn't the RESTBL Calculator the app knows.")));
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);   // left half done
            Directory.Move(tmp, dir);
        }
        catch { try { Directory.Delete(tmp, recursive: true); } catch (IOException) { } throw; }
        return dir;
    }

    /// The first type or member of <paramref name="needs"/> a folder's assemblies lack ("RSTBSharp.OotSizeCalculator.Calculate");
    /// null: all there. Reads metadata only.
    internal static string? Missing(string dir, (string Dll, string Type, string[] Members)[] needs)
    {
        foreach (var group in needs.GroupBy(n => n.Dll))
        {
            string file = Path.Combine(dir, group.Key);
            if (!File.Exists(file)) return group.Key + " is missing";
            try
            {
                using var pe = new PEReader(new MemoryStream(File.ReadAllBytes(file)));
                if (!pe.HasMetadata) return group.Key + " isn't a .NET library";
                var md = pe.GetMetadataReader();
                var types = new Dictionary<string, TypeDefinition>(StringComparer.Ordinal);
                foreach (var h in md.TypeDefinitions)
                {
                    var td = md.GetTypeDefinition(h);
                    string ns = md.GetString(td.Namespace), n = md.GetString(td.Name);
                    if (td.GetDeclaringType() is { IsNil: false } outer)
                    {
                        var o = md.GetTypeDefinition(outer);
                        ns = md.GetString(o.Namespace); n = md.GetString(o.Name) + "+" + n;
                    }
                    types[ns.Length == 0 ? n : ns + "." + n] = td;
                }
                foreach (var (_, type, members) in group)
                {
                    if (!types.TryGetValue(type, out var td)) return type + " is missing";
                    var names = td.GetMethods().Select(m => md.GetString(md.GetMethodDefinition(m).Name)).ToHashSet(StringComparer.Ordinal);
                    foreach (var m in members) if (!names.Contains(m)) return $"{type}.{m} is missing";
                }
            }
            catch (BadImageFormatException) { return group.Key + " isn't a .NET library"; }
        }
        return null;
    }
}
