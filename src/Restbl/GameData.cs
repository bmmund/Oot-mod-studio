using RestblCalculator.Core;
using RSTBSharp;
using OotModStudio.Containers;
using OotModStudio.Workspace;

namespace OotModStudio.Restbl;

public enum VanillaState { Vanilla, Modified, New }

/// One place that owns everything the RESTBL Calculator knows about a game: its zstd dictionaries,
/// the vanilla resource size tables per version and the vanilla file checksums. Model browsing,
/// mod checks and table generation all share this instance. The calculator is the user's own download: its
/// assemblies are loaded at run time (Tools.RequiredTools), and it works out every size and writes every table.
public sealed class GameData : IDisposable
{
    readonly Lazy<GameZstd> _zs;
    readonly Dictionary<int, ResourceSizeTable> _tables = [];
    readonly Lazy<Dictionary<ulong, ulong>> _checksums;
    readonly object _lock = new();

    public Game Game { get; }
    public string DataRoot { get; }
    public int[] Versions { get; }
    public int Latest => Versions[0];
    public RestblGenerator Generator { get; }

    public GameData(string dataRoot, string gameId = Oot.OotId) : this(dataRoot, gameId, DefaultExtraRoot) { }

    /// <paramref name="extraRoot"/>: an app-owned data folder (laid out like the Calculator's: &lt;root&gt;/oot/&lt;ver&gt;.json.zs,
    /// checksums.bin, optionally ZsDic.pack.zs) holding game versions the RESTBL Calculator doesn't ship, built by a
    /// game-update scan. Its versions are merged with the Calculator's; null (or a folder without new versions) reads
    /// the Calculator's data alone, exactly as before.
    /// <paramref name="dumpDictionaryPack"/>: reads the active dump's own Pack/ZsDic.pack.zs (null result: the dump has
    /// none). The zstd dictionaries follow <see cref="ZsDictionaries"/>: the dump's own pack, else this data folder's.
    public GameData(string dataRoot, string gameId, string? extraRoot, Func<byte[]?>? dumpDictionaryPack = null)
    {
        DataRoot = dataRoot;
        var calculator = Game.All(dataRoot).FirstOrDefault(g => g.Id == gameId) ?? throw new ArgumentException($"Unknown game {gameId}");
        CalculatorVersions = TableData.Versions(calculator.DataDir);
        Game = calculator;
        if (extraRoot != null && GameDataMerge.MergedRoot(calculator, extraRoot, CalculatorVersions) is { } merged)
        {
            Game = Game.All(merged.Root).FirstOrDefault(g => g.Id == gameId) ?? calculator;
            if (!ReferenceEquals(Game, calculator)) { ExtraRoot = extraRoot; ExtraVersions = merged.Extra; }
        }
        Versions = TableData.Versions(Game.DataDir);
        if (Versions.Length == 0) throw new FileNotFoundException($"No vanilla RESTBL data for {Game.Name} in {Game.DataDir}");
        Generator = new RestblGenerator(Game);
        _checksums = new(() => Checksums.Load(Game.DataDir));
        string pack = Path.Combine(Game.DataDir, ZsDictionaries.FileName);
        _zs = new(() => new GameZstd(ZsDictionaries.Choose(dumpDictionaryPack?.Invoke(), pack)));
    }

    public static string VersionName(int v) => RestblGenerator.VersionName(v);

    /// Where the studio keeps data it builds for game versions the RESTBL Calculator doesn't know
    /// (%LOCALAPPDATA%\OotModStudio\GameData, laid out like the Calculator's Data folder).
    public static string DefaultExtraRoot => Path.Combine(AppPaths.Local, "GameData");

    /// The versions the RESTBL Calculator's own data has (newest first).
    public int[] CalculatorVersions { get; } = [];

    /// Versions that come from the app-owned folder (<see cref="ExtraRoot"/>) rather than the Calculator (newest first).
    public int[] ExtraVersions { get; } = [];

    /// The app-owned data folder in use, or null when only the Calculator's data is read.
    public string? ExtraRoot { get; }

    /// Finds the RESTBL Calculator's Data folder: next to this exe, or in a sibling RestblCalculator-* folder.
    public static string? FindDataRoot(string? hint = null)
    {
        if (Tools.RequiredTools.DataFolder(hint) is { } given) return given;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; dir != null && i < 8; i++, dir = dir.Parent)
        {
            try
            {
                if (Tools.RequiredTools.DataFolder(Path.Combine(dir.FullName, "Data")) is { } here) return here;
                foreach (var sib in dir.EnumerateDirectories("RestblCalculator*"))
                    if (Tools.RequiredTools.DataFolder(Path.Combine(sib.FullName, "Data")) is { } d) return d;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return Tools.RequiredTools.DataFolder(Path.Combine(Tools.UpstreamTools.DefaultRestblDir, "Data"));
    }

    public byte[] Decompress(byte[] raw, string path) => _zs.Value.Decompress(raw, path);

    /// Compresses the way the game does (<see cref="GameZstd.Compress"/>): no dictionary for the types the game stores
    /// plain, else zs.zsdic for *.zs, pack.zsdic for *.pack.zs, bcett.byml.zsdic for *.bcett.byml.zs.
    /// Thread-safe without a lock: ZsDicSharp keeps one compressor per thread (with the dictionary loaded into it),
    /// so files compress at the same time, each to the bytes one thread alone gives.
    public byte[] Compress(byte[] plain, string path) => _zs.Value.Compress(plain, path);

    /// File types the game stores as plain zstd (<see cref="GameZstd.StoredWithoutDictionary"/>).
    public static bool StoredWithoutDictionary(string path) => GameZstd.StoredWithoutDictionary(path);

    /// True for a zstd frame (the start of a .zs file).
    public static bool IsZstd(ReadOnlySpan<byte> b) => b.Length >= 8 && b[0] == 0x28 && b[1] == 0xB5 && b[2] == 0x2F && b[3] == 0xFD;

    readonly Dictionary<string, uint> _ruleIds = new(StringComparer.OrdinalIgnoreCase);

    /// The dictionary <see cref="Compress"/> uses for this kind of file (learned once per file type).
    public uint CompressDictionaryId(string path)
    {
        string key = TypeKey(path);
        lock (_lock)
            if (_ruleIds.TryGetValue(key, out var id)) return id;
        uint got = FrameDictionaryId(Compress([0, 0, 0, 0, 0, 0, 0, 0], path));
        lock (_lock) _ruleIds[key] = got;
        return got;
    }

    static string TypeKey(string path)
    {
        var f = Path.GetFileName(path).ToLowerInvariant();
        var parts = f.Split('.');
        return parts.Length >= 4 && f.EndsWith(".bcett.byml.zs") ? "bcett.byml.zs" : parts.Length >= 3 ? parts[^2] + "." + parts[^1] : parts[^1];
    }

    /// A .zs file packed with a different zstd dictionary than the game uses for it (<paramref name="expected"/>: the
    /// game's own file's, else this type's rule) is repacked the right way; null when it is already right, isn't
    /// zstd, or can't be repacked to the expected dictionary.
    public byte[]? RepackIfWrongDictionary(byte[] raw, string path, uint? expected = null)
    {
        if (!path.EndsWith(".zs", StringComparison.OrdinalIgnoreCase) || !IsZstd(raw)) return null;
        uint want = expected ?? (StoredWithoutDictionary(path) ? 0 : CompressDictionaryId(path));
        if (FrameDictionaryId(raw) == want) return null;
        if (CompressDictionaryId(path) != want) return null;   // the compressor can't produce that dictionary: leave it
        return Compress(Decompress(raw, path), path);
    }

    public static uint FrameDictionaryId(ReadOnlySpan<byte> frame) => GameZstd.FrameDictionaryId(frame);

    public ResourceSizeTable Table(int version)
    {
        lock (_lock)
        {
            if (!_tables.TryGetValue(version, out var t)) _tables[version] = t = TableData.Load(Game, version);
            return t;
        }
    }

    public string CanonicalName(string romfsPath) => Game.CanonicalName(romfsPath);

    public uint? VanillaSize(string romfsPath, int version) =>
        Table(version).TryGetSize(CanonicalName(romfsPath), out var s) ? s : null;

    /// The size the game must reserve for this resource, as the RESTBL Calculator works it out.
    public uint RequiredSize(string romfsPath, byte[] plain) => OotSizeCalculator.Calculate(romfsPath, plain);

    /// The vanilla checksums the RESTBL Calculator's generator compares with (the same file it loads), for
    /// <see cref="RestblScan"/>. Read only.
    internal Dictionary<ulong, ulong> VanillaChecksums => _checksums.Value;

    /// Names the RESTBL Calculator build that works out the sizes: what was worked out with another one isn't reused.
    public static string SizesKey => "calculator-" + typeof(OotSizeCalculator).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];

    public VanillaState Compare(string romfsPath, byte[] plain, int version)
    {
        var sum = Checksums.Find(_checksums.Value, romfsPath, version, Versions);
        if (sum == null) return VanillaState.New;
        return sum == Checksums.Hash(plain) ? VanillaState.Vanilla : VanillaState.Modified;
    }

    public void Dispose() { if (_zs.IsValueCreated) _zs.Value.Dispose(); }
}

/// Lays the Calculator's data and the app-owned data side by side in one folder the RESTBL engine can read
/// (&lt;extra&gt;/.merged/&lt;game&gt;): every version table, the union of the checksums (the Calculator's win on a clash)
/// and the newest zstd dictionary pack. Rebuilt only when a source file changed.
static class GameDataMerge
{
    public sealed record Merged(string Root, int[] Extra);

    public static Merged? MergedRoot(Game calculator, string extraRoot, int[] calculatorVersions)
    {
        try
        {
            string extraDir = Path.Combine(extraRoot, calculator.Id);
            int[] extra = TableData.Versions(extraDir).Where(v => !calculatorVersions.Contains(v)).ToArray();
            if (extra.Length == 0) return null;
            string root = Path.Combine(extraRoot, ".merged");
            string dir = Path.Combine(root, calculator.Id);
            Directory.CreateDirectory(dir);
            var sources = new List<(string From, string Name)>();
            foreach (var v in calculatorVersions) sources.Add((TableData.PathFor(calculator.DataDir, v), Path.GetFileName(TableData.PathFor(calculator.DataDir, v))));
            foreach (var v in extra) sources.Add((TableData.PathFor(extraDir, v), Path.GetFileName(TableData.PathFor(extraDir, v))));
            string pack = File.Exists(Path.Combine(extraDir, "ZsDic.pack.zs")) ? Path.Combine(extraDir, "ZsDic.pack.zs") : Path.Combine(calculator.DataDir, "ZsDic.pack.zs");
            if (File.Exists(pack)) sources.Add((pack, "ZsDic.pack.zs"));
            var sums = new[] { Path.Combine(calculator.DataDir, "checksums.bin"), Path.Combine(extraDir, "checksums.bin") }.Where(File.Exists).ToList();
            string stamp = string.Join("\n", sources.Select(s => s.From).Concat(sums).Select(f => $"{f}|{new FileInfo(f).Length}|{File.GetLastWriteTimeUtc(f).Ticks}"));
            string stampFile = Path.Combine(dir, ".sources");
            if (File.Exists(stampFile) && File.ReadAllText(stampFile) == stamp) return new Merged(root, extra);

            foreach (var old in Directory.GetFiles(dir, "*.json.zs"))
                if (!sources.Any(s => s.Name.Equals(Path.GetFileName(old), StringComparison.OrdinalIgnoreCase))) File.Delete(old);
            foreach (var (from, name) in sources) CopyAtomic(from, Path.Combine(dir, name));
            var merged = new Dictionary<ulong, ulong>();
            for (int i = sums.Count - 1; i >= 0; i--)   // the app's first, then the Calculator's over it
                foreach (var (k, v) in Checksums.Load(Path.GetDirectoryName(sums[i])!)) merged[k] = v;
            string tmp = Path.Combine(dir, ".checksums-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            Checksums.Save(tmp, merged);
            File.Move(Path.Combine(tmp, "checksums.bin"), Path.Combine(dir, "checksums.bin"), overwrite: true);
            Directory.Delete(tmp, recursive: true);
            File.WriteAllText(stampFile, stamp);
            return new Merged(root, extra);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }   // the Calculator's data alone
    }

    static void CopyAtomic(string from, string to)
    {
        string tmp = to + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.Copy(from, tmp, overwrite: true);
        File.Move(tmp, to, overwrite: true);
    }
}
