using System.Diagnostics;
using System.IO.Compression;
using System.Text.RegularExpressions;
using OotModStudio.Restbl;
using OotModStudio.Workspace;

namespace OotModStudio.Mods;

public enum FindingLevel { Info, Warning, Problem }

/// What the inspector can repair while importing.
public enum ModFix
{
    /// zstd without the game's dictionary: recompress the way the game does.
    Recompress,
    /// A plain (uncompressed) file the game only loads as .zs, or a .zs name holding plain data: compress it.
    Compress,
    /// A model saved in Switch Toolbox's layout (renders smeared in game): rebuild it in the game's own layout.
    Relayout,
    /// zstd data under a name the game reads uncompressed (no ".zs"): store it decompressed under the same name.
    Decompress,
    /// A playable character's model or cloth not fitted to Link's motion and the player's rendering: fit it
    /// (OotModStudio.Import.Swap.PlayerFit: detail levels, legwear weights and seat, a tied ponytail and its tuft).
    PlayerFit,
    /// Leave the file out of the import.
    Skip,
}

public sealed record ModFinding(FindingLevel Level, string Text, string? File = null, ModFix? Fix = null)
{
    public string LevelText => Level switch { FindingLevel.Problem => "Problem", FindingLevel.Warning => "Warning", _ => "Info" };
}

/// One installable mod inside a package (a zip can hold several options, each with its own romfs).
public sealed class ModVariant
{
    public required string Name { get; init; }
    /// The romfs folder; empty for a code-patch-only mod.
    public required string RomfsDir { get; init; }
    public List<string> Files { get; } = [];            // romfs-relative, '/' separated
    /// exefs/ next to the romfs (code patches: .ips / .pchtxt named after the game build they patch).
    public string? ExefsDir { get; set; }
    public List<string> ExefsFiles { get; } = [];
}

/// A mod package opened for inspection: a folder, or a .zip/.7z/.rar extracted to a temporary folder.
public sealed class ModPackage : IDisposable
{
    public required string Source { get; init; }
    public required string Root { get; init; }
    public string? TempDir { get; init; }
    public List<ModVariant> Variants { get; } = [];
    /// Findings about the package as a whole (other game, code patches, layout).
    public List<ModFinding> Findings { get; } = [];
    public string SuggestedName { get; set; } = "Mod";
    public void Dispose() { if (TempDir != null) try { Directory.Delete(TempDir, true); } catch { } }
}

/// Opens mod packages from other modders and checks them against the game and the library before anything is
/// imported: right game, files the game actually loads, compression, model layout, and clashes with mods
/// already in the library.
public static class ModInspector
{
    public const string TitleId = "0400486024DEC000";
    static readonly string[] GameFolders = ["Model", "Pack", "Tex", "Sound", "Event", "UI", "Effect", "Phive", "Shader", "Bake", "TerrainArc", "System", "Logic", "Font2", "AS", "Component", "RSDB", "Mals"];
    static readonly Regex TidName = new("^[0-9A-Fa-f]{16}$", RegexOptions.Compiled);

    // ------------------------------------------------------------------ opening

    public static ModPackage Open(string source)
    {
        source = Path.GetFullPath(source);
        string root = source; string? temp = null;
        if (File.Exists(source))
        {
            temp = Path.Combine(AppPaths.Temp, "inspect_" + Guid.NewGuid().ToString("N"));
            UnpackedCopies.App.Use(temp, source);
            Directory.CreateDirectory(temp);
            // only an archive goes to the extractor: any other file is refused with what it is, not 7-Zip's error
            if (!OotModStudio.Import.FileIdentification.IsArchiveName(source) && !OotModStudio.Import.FileIdentification.IsArchiveFile(source))
            {
                try { Directory.Delete(temp, true); } catch { }
                throw new InvalidDataException($"{Path.GetFileName(source)} isn't a mod archive (.zip, .7z, .rar, .tar.gz …) or a mod folder.");
            }
            try { UnpackedCopies.App.Room(source, () => OotModStudio.Import.ModelPackage.SizeOf(source)); ExtractArchive(source, temp); }
            catch { try { Directory.Delete(temp, true); } catch { } throw; }   // no package to clean it up later
            root = temp;
        }
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(source);
        var pkg = new ModPackage { Source = source, Root = root, TempDir = temp };
        pkg.SuggestedName = NameFor(source);

        // title IDs in the folder names: a mod made for another game
        foreach (var d in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
        {
            string n = Path.GetFileName(d);
            if (TidName.IsMatch(n) && !n.Equals(TitleId, StringComparison.OrdinalIgnoreCase))
            {
                pkg.Findings.Add(new(FindingLevel.Problem, $"Made for another game: the package uses title ID {n.ToUpperInvariant()}, but this game is {TitleId}. Its files would replace things that don't exist here."));
                break;
            }
        }
        // cheats: not handled by the studio
        if (Directory.EnumerateDirectories(root, "cheats", SearchOption.AllDirectories).Any())
            pkg.Findings.Add(new(FindingLevel.Info, "Contains cheats/. The studio doesn't manage cheats, so they're left out; add them in your emulator if you want them."));

        var usedExefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, dir) in FindRomfsRoots(root))
        {
            var v = new ModVariant { Name = name, RomfsDir = dir };
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                v.Files.Add(Path.GetRelativePath(dir, f).Replace('\\', '/'));
            // exefs/ beside romfs/ belongs to the same mod
            var ex = Path.Combine(Path.GetDirectoryName(dir)!, "exefs");
            if (Path.GetFileName(dir).Equals("romfs", StringComparison.OrdinalIgnoreCase) && Directory.Exists(ex)) { AddExefs(v, ex); usedExefs.Add(Path.GetFullPath(ex)); }
            if (v.Files.Count > 0 || v.ExefsFiles.Count > 0) pkg.Variants.Add(v);
        }
        // code-patch-only mods: an exefs/ folder with no romfs/ next to it
        foreach (var ex in Directory.EnumerateDirectories(root, "exefs", SearchOption.AllDirectories))
        {
            if (usedExefs.Contains(Path.GetFullPath(ex)) || Kept(ex, root)) continue;
            var v = new ModVariant { Name = OptionName(ex, root), RomfsDir = "" };
            AddExefs(v, ex);
            if (v.ExefsFiles.Count > 0) pkg.Variants.Add(v);
        }
        if (pkg.Variants.Count == 0)
            pkg.Findings.Add(new(FindingLevel.Problem, "No game files or code patches found: there's no romfs/ or exefs/ folder, and no folder holding Model/, Pack/, Tex/ … inside."));
        else if (pkg.Variants.Count > 1)
            pkg.Findings.Add(new(FindingLevel.Info, $"The package has {pkg.Variants.Count} options ({string.Join(", ", pkg.Variants.Select(v => v.Name))}). Pick one, or import each as its own mod."));
        return pkg;
    }

    static void AddExefs(ModVariant v, string dir)
    {
        v.ExefsDir = dir;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            v.ExefsFiles.Add(Path.GetRelativePath(dir, f).Replace('\\', '/'));
    }

    // ------------------------------------------------------------------ game builds (for code patches)

    static readonly object BuildLock = new();
    static Dictionary<string, string>? _builds;
    static string? _buildsFor;

    /// Module IDs of the game's main program per version, from the dump: patch files are named after the first
    /// 20 bytes (40 hex digits) of it. "E0F3CCFA…" → "1.1.1".
    public static Dictionary<string, string> GameBuilds(Studio studio)
    {
        lock (BuildLock)
        {
            // cached per dump; an empty result (no dump set yet, or it couldn't be read) is tried again next time
            var files = GameFiles.Of(studio.Config);
            if (_builds != null && _buildsFor == files?.Stamp) return _builds;
            var res = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                // a romfs folder has no program; a dump that keeps exefs beside it does
                foreach (var v in files?.Romfs?.Versions() ?? [])
                    if (v.Exefs is { } exefs && NsoBuild(Path.Combine(exefs, "main")) is { } own) res[own] = v.VersionName;
                string? nup = files is { Romfs: null } ? files.Path : files?.Nup;
                if (nup != null && files!.Romfs?.Exefs == null)
                {
                    using var r = new Nup.NupReader(nup);
                    foreach (var p in r.Packages)
                    {
                        var main = r.GatherFiles(p.RootDir).FirstOrDefault(x => x.RelPath.Replace('\\', '/').TrimStart('/').Equals("exefs/main", StringComparison.OrdinalIgnoreCase));
                        if (main.RelPath == null) continue;
                        using var s = r.OpenFile(main.FileIndex);
                        var h = new byte[0x60]; s.ReadExactly(h);
                        if (h[0] != 'N' || h[1] != 'S' || h[2] != 'O' || h[3] != '0') continue;
                        var meta = r.GetPackageMetadata(p);
                        // the package's own version text, else: the base game is the oldest version the game data knows, an update the newest
                        string ver = meta.TryGetValue(4, out var v) && v.Length > 0 ? System.Text.Encoding.UTF8.GetString(v).TrimEnd((char)0)
                                   : studio.HasGame && studio.Game.Versions.Length > 0 ? GameData.VersionName(p.Kind == 0 ? studio.Game.Versions.Min() : studio.Game.Versions.Max())
                                   : p.KindName;
                        res[Convert.ToHexString(h, 0x40, 20)] = ver;
                    }
                }
            }
            catch { }
            if (res.Count == 0) return res;
            _buildsFor = files?.Stamp;
            return _builds = res;
        }
    }

    static string NoBuilds(Studio studio) => GameFiles.Of(studio.Config)?.Romfs != null
        ? "checking it needs the .nup, or the dump's exefs folder beside the romfs." : "set the game dump in Settings to check it matches your game.";

    /// The program part an exefs/ file replaces (main, rtld, sdk, subsdk0-9, main.npdm, or a .nso of one), or null.
    internal static string? ProgramPart(string rel)
    {
        string name = Path.GetFileName(rel).ToLowerInvariant();
        if (name.EndsWith(".nso")) name = name[..^4];
        return name is "main" or "rtld" or "sdk" or "main.npdm" || Regex.IsMatch(name, "^subsdk[0-9]$") ? name : null;
    }

    /// An NSO's build id (hex, 20 bytes at 0x40), or null when the file isn't an NSO.
    internal static string? NsoBuild(string file)
    {
        try
        {
            using var fs = File.OpenRead(file);
            var head = new byte[0x60];
            if (fs.Read(head, 0, head.Length) < head.Length || head[0] != 'N' || head[1] != 'S' || head[2] != 'O' || head[3] != '0') return null;
            return Convert.ToHexString(head, 0x40, 20);
        }
        catch { return null; }
    }

    /// The build a patch file is for: its name (IPS) or its @nsobid line (pchtxt).
    static string? PatchBuild(string file)
    {
        string stem = Path.GetFileNameWithoutExtension(file);
        if (Regex.IsMatch(stem, "^[0-9A-Fa-f]{16,64}$")) return stem.ToUpperInvariant();
        if (file.EndsWith(".pchtxt", StringComparison.OrdinalIgnoreCase))
            try
            {
                var m = Regex.Match(File.ReadAllText(file), @"@nsobid-([0-9A-Fa-f]{16,64})");
                if (m.Success) return m.Groups[1].Value.ToUpperInvariant();
            }
            catch { }
        return null;
    }

    static string NameFor(string source)
    {
        string n = File.Exists(source) ? Path.GetFileNameWithoutExtension(source) : Path.GetFileName(source.TrimEnd('\\', '/'));
        if (n.Equals("romfs", StringComparison.OrdinalIgnoreCase)) n = Path.GetFileName(Path.GetDirectoryName(source)!) ?? "Mod";
        return string.IsNullOrWhiteSpace(n) ? "Mod" : n;
    }

    static string? SevenZip()
    {
        if (OperatingSystem.IsWindows()) return Repair.ToolRepair.SevenZip();
        string[] names = ["7zz", "7z"];
        foreach (var dir in new[] { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin" })
            foreach (var name in names)
                if (Path.Combine(dir, name) is var p && IsUnixExecutable(p)) return p;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Path.IsPathFullyQualified(dir)) continue;
            foreach (var name in names)
                try { if (Path.Combine(dir, name) is var p && IsUnixExecutable(p)) return p; } catch (ArgumentException) { }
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

    /// Extracts a .zip (read here, by its bytes) or a .7z / .rar (by 7-Zip) into <paramref name="dest"/>.
    public static void ExtractArchive(string archive, string dest)
    {
        bool zip;
        archive = Untarred(archive);
        using (var f = File.OpenRead(archive)) zip = f.ReadByte() == 'P' && f.ReadByte() == 'K';
        if (!zip) { Extract7z(archive, dest); return; }
        // a zip packed in a way Windows' own reader doesn't know (LZMA, Zstandard, AES): 7-Zip reads it
        try { Containers.ZipNames.Extract(archive, dest); }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException && SevenZip() != null) { Extract7z(archive, dest); }
    }

    /// The .tar inside a .tar.gz / .tgz / .tar.xz …, unpacked once into the app's temp folder; any other archive is returned as it is.
    internal static string Untarred(string archive)
    {
        if (!Regex.IsMatch(Path.GetFileName(archive), @"\.(tar\.\w+|tgz|tbz2|txz|tzst)$", RegexOptions.IgnoreCase) || SevenZip() == null) return archive;
        var fi = new FileInfo(archive); if (!fi.Exists) return archive;
        string dir = Path.Combine(AppPaths.Temp, $"tar_{UnpackedCopies.Key(archive)[..16]}");
        // (a .gz tells its size only up to 4 GB: at least its own is needed)
        UnpackedCopies.App.Make(dir, archive, () => List7z(archive)?.Sum(e => e.Size) is > 0 and var n ? Math.Max(n, fi.Length) : null, part => Extract7z(archive, part), part => Directory.GetFiles(part) is [_]);
        return Directory.Exists(dir) && Directory.GetFiles(dir) is [var tar] ? tar : archive;
    }

    /// Reading what a .tar.gz holds unpacks it first: throws <see cref="NoRoomException"/> when it doesn't fit, which a listing
    /// that only says "can't be read" would hide. Any other trouble is left to the reading itself.
    internal static void RoomFor(string archive)
    {
        try { Untarred(archive); } catch (Exception e) when (e is not NoRoomException and (IOException or UnauthorizedAccessException or InvalidOperationException)) { }
    }

    /// The files in a .7z / .rar (7-Zip's listing): name ('/' separated) and size. Null when 7-Zip isn't installed.
    /// <param name="limit">7-Zip is stopped after this long, and the answer is null; null: as long as it takes</param>
    public static List<(string Name, long Size)>? List7z(string archive, TimeSpan? limit = null)
    {
        var exe = SevenZip();
        if (exe == null) return null;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "l", "-slt", "-ba", "-p" + NoPassword, archive }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!; using var stop = Stop(p, limit);
        string text = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) return null;
        var list = new List<(string, long)>();
        string? name = null; long size = 0; bool folder = false;
        void Flush() { if (name != null && !folder) list.Add((name.Replace('\\', '/'), size)); name = null; size = 0; folder = false; }
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("Path = ", StringComparison.Ordinal)) { Flush(); name = line[7..]; }
            else if (line.StartsWith("Size = ", StringComparison.Ordinal)) long.TryParse(line[7..], out size);
            else if (line.StartsWith("Folder = +", StringComparison.Ordinal) || line.StartsWith("Attributes = D", StringComparison.Ordinal)) folder = true;
        }
        Flush();
        return list;
    }

    /// Ends a program that takes longer than its time.
    static System.Threading.Timer? Stop(Process p, TimeSpan? limit) => limit is not { } t ? null
        : new(_ => { try { p.Kill(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } }, null, t > TimeSpan.Zero ? t : TimeSpan.Zero, Timeout.InfiniteTimeSpan);

    /// What an archive holds by its list alone: nothing is unpacked for it (a .tar.gz only names its .tar).
    internal static List<(string Name, long Size)>? ListOnly(string archive, TimeSpan limit)
    {
        using (var f = File.OpenRead(archive)) if (f.ReadByte() != 'P' || f.ReadByte() != 'K') return List7z(archive, limit);
        using var z = Containers.ZipNames.Open(archive);
        return [.. z.Entries.Where(e => !e.FullName.EndsWith('/')).Select(e => (e.FullName.Replace('\\', '/'), e.Length))];
    }

    /// Unpacks just the files of these names (as <see cref="ListOnly"/> gives them) into <paramref name="dest"/>, without their
    /// folders: no name in the archive can lead out of it.
    internal static void ExtractSome(string archive, IReadOnlyList<string> names, string dest, TimeSpan limit)
    {
        bool zip; using (var f = File.OpenRead(archive)) zip = f.ReadByte() == 'P' && f.ReadByte() == 'K';
        if (zip)
            try
            {
                using var z = Containers.ZipNames.Open(archive);
                foreach (var e in z.Entries.Where(e => names.Contains(e.FullName.Replace('\\', '/'))))
                    if (Path.GetFileName(e.FullName) is { Length: > 0 } leaf && leaf.IndexOfAny(Path.GetInvalidFileNameChars()) < 0) System.IO.Compression.ZipFileExtensions.ExtractToFile(e, Path.Combine(dest, leaf), true);
                return;
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException && SevenZip() != null) { }
        var psi = new ProcessStartInfo(SevenZip() ?? throw new InvalidOperationException("7-Zip isn't installed")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "e", "-o" + dest, "-y", "-bso0", "-bsp0", "-spd", "-p" + NoPassword, "--", archive }.Concat(names.Select(n => n.Replace('/', '\\')))) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!; using var stop = Stop(p, limit);
        string err = p.StandardError.ReadToEnd(); p.StandardOutput.ReadToEnd(); p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"7-Zip couldn't extract from {Path.GetFileName(archive)}: {err.Trim()}");
    }

    /// Given to 7-Zip so it says an archive is locked instead of waiting for someone to type.
    const string NoPassword = "-none-";

    static void Extract7z(string archive, string dest)
    {
        var exe = SevenZip() ?? throw new InvalidOperationException($"{Path.GetExtension(archive)} archives need 7-Zip (7-zip.org). Install it, or extract the archive and import the folder.");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "x", archive, "-o" + dest, "-y", "-bso0", "-bsp0", "-p" + NoPassword }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd(); p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 && err.Contains("password", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"{Path.GetFileName(archive)} is locked with a password. Unpack it with 7-Zip, then import the folder.");
        if (p.ExitCode != 0) throw new InvalidOperationException($"7-Zip couldn't extract {Path.GetFileName(archive)}: {err.Trim()}");
    }

    /// Inside what the studio keeps beside a mod of its own (earlier copies of its files, what a swap replaced): never a mod to import.
    static bool Kept(string dir, string root) =>
        Path.GetRelativePath(root, dir).Split(Path.DirectorySeparatorChar).Any(p => p.Equals(Backups.FolderName, StringComparison.OrdinalIgnoreCase) || p.Equals(OotModStudio.Import.Swap.SwapRestore.StoreFolder, StringComparison.OrdinalIgnoreCase));

    /// Every romfs root in the package, named by the folder that holds it. Recognises romfs/ folders at any depth
    /// (Atmosphere contents/&lt;tid&gt;/romfs, Eden/yuzu load/&lt;tid&gt;/&lt;mod&gt;/romfs, Ryujinx mods/contents/&lt;tid&gt;/&lt;mod&gt;/romfs)
    /// and folders that hold game folders directly (Model/, Pack/ …).
    static List<(string Name, string Dir)> FindRomfsRoots(string root)
    {
        var found = new List<(string, string)>();
        void Walk(string d, int depth)
        {
            if (Kept(d, root)) return;
            if (Path.GetFileName(d).Equals("romfs", StringComparison.OrdinalIgnoreCase)) { found.Add((OptionName(d, root), d)); return; }
            var subs = Directory.GetDirectories(d);
            if (subs.Any(s => GameFolders.Contains(Path.GetFileName(s), StringComparer.OrdinalIgnoreCase)) && !subs.Any(s => Path.GetFileName(s).Equals("romfs", StringComparison.OrdinalIgnoreCase)))
            { found.Add((OptionName(d, root, isRomfs: false), d)); return; }
            if (depth < 6) foreach (var s in subs.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) Walk(s, depth + 1);
        }
        Walk(root, 0);
        return found;
    }

    /// "Option A" for root/Option A/romfs; the package name for root/romfs or a TID folder.
    static string OptionName(string dir, string root, bool isRomfs = true)
    {
        var d = isRomfs ? Path.GetDirectoryName(dir)! : dir;
        while (d.Length > root.Length && (TidName.IsMatch(Path.GetFileName(d)) || Path.GetFileName(d).ToLowerInvariant() is "contents" or "atmosphere" or "load" or "mods"))
            d = Path.GetDirectoryName(d)!;
        return d.Length <= root.Length ? "(main)" : Path.GetFileName(d);
    }

    // ------------------------------------------------------------------ checking

    /// The clip check's findings for a variant's adult player model (check-only, kept per model file and its time).
    static List<ModFinding> ClipFindings(Studio studio, ModVariant v)
    {
        var res = new List<ModFinding>();
        foreach (var ch in OotModStudio.Import.Swap.PlayerFit.Characters(v.Files))
        {
            if (OotModStudio.Import.Swap.PlayerFit.ModelName(ch.Model) is not { } name || !name.EndsWith("_Adult", StringComparison.Ordinal)) continue;
            string full = Path.Combine(v.RomfsDir, ch.Model.Replace('/', Path.DirectorySeparatorChar));
            string key;
            try { var fi = new FileInfo(full); key = $"{full}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{(studio.HasGame ? studio.DumpKey : "")}"; } catch (IOException) { continue; }
            List<ModFinding>? found;
            lock (ClipCache) ClipCache.TryGetValue(key, out found);
            if (found == null)
            {
                found = [];
                try
                {
                    byte[]? Read(string p)
                    {
                        string f = Path.Combine(v.RomfsDir, p.Replace('/', Path.DirectorySeparatorChar));
                        if (!File.Exists(f)) return null;
                        var raw = File.ReadAllBytes(f);
                        return GameData.IsZstd(raw) ? studio.Game.Decompress(raw, p) : raw;
                    }
                    byte[]? Game(string p) => ModdedRomfs.ReadGame(studio, p)?.Plain;
                    if (Read(ch.Model) is { } model
                        && OotModStudio.Import.Fit.ClipStep.Check(model, ch.Model, "Player_Adult", p => Read(p) ?? Game(p), Game, null, hide: false, pull: false) is { } c)
                        foreach (var clip in c.Clips)
                            found.Add(new(clip.Verdict is OotModStudio.Import.Fit.ClipVerdict.TooDeep or OotModStudio.Import.Fit.ClipVerdict.LeftVisible ? FindingLevel.Warning : FindingLevel.Info,
                                          "Clipping with worn gear: " + clip.Sentence, ch.Model));
                }
                catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException or IndexOutOfRangeException or InvalidOperationException or NullReferenceException)
                { found.Add(new(FindingLevel.Info, $"The clip check couldn't run on the model ({e.Message}).", ch.Model)); }
                lock (ClipCache) { if (ClipCache.Count > 16) ClipCache.Clear(); ClipCache[key] = found; }
            }
            res.AddRange(found);
        }
        return res;
    }

    /// A player model (swap, import or package; the body and each tunic copy) without the material the game's mask code
    /// looks up (<see cref="OotModStudio.Import.Swap.SwapMaterials.PlayerHair"/>): wearing any mask crashes the game
    ///. Said with the stand-in a swap made again would name (the same rule).
    static List<ModFinding> HairFindings(Studio studio, ModVariant v)
    {
        var res = new List<ModFinding>();
        foreach (var ch in OotModStudio.Import.Swap.PlayerFit.Characters(v.Files))
            foreach (var model in new[] { ch.Model }.Concat(ch.Tunics).Distinct(StringComparer.OrdinalIgnoreCase))
                try
                {
                    string f = Path.Combine(v.RomfsDir, model.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(f)) continue;
                    var raw = File.ReadAllBytes(f);
                    var plain = GameData.IsZstd(raw) ? studio.Game.Decompress(raw, model) : raw;
                    if (HairMissing(plain, studio, model) is { } text) res.Add(new(FindingLevel.Problem, text, model));
                }
                catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException or IndexOutOfRangeException or NotSupportedException) { }
        return res;
    }

    /// The finding's words when <paramref name="plain"/> (a player model) has no Mt_Hairs, else null.
    public static string? HairMissing(byte[] plain, Studio? studio, string model)
    {
        var names = OotModStudio.Import.Swap.SwapMaterials.MaterialNames(plain);
        if (names.Contains(OotModStudio.Import.Swap.SwapMaterials.PlayerHair)) return null;
        string link = model.Contains("_Child", StringComparison.Ordinal) ? "Model/Player_Child.Player_Child.bfres.zs" : "Model/Player_Adult.Player_Adult.bfres.zs";
        var linkNames = studio != null && ModdedRomfs.ReadGame(studio, link)?.Plain is { } lp ? OotModStudio.Import.Swap.SwapMaterials.MaterialNames(lp) : [OotModStudio.Import.Swap.SwapMaterials.PlayerHair];
        var standIn = names.Contains("Mt_Hair") ? ("Mt_Hair", "Mt_Hair") : OotModStudio.Import.Swap.SwapMaterials.HairStandIn(plain, linkNames);
        return $"Wearing a mask will crash the game: this player model has no {OotModStudio.Import.Swap.SwapMaterials.PlayerHair} material, which the game looks up whenever a mask is worn."
             + (standIn is { } s ? $" Swap the character again (or rebuild the mod) and the app names its {s.From} {OotModStudio.Import.Swap.SwapMaterials.PlayerHair}." : " Rename its hair material (or a head material) to Mt_Hairs in Blender.");
    }

    static readonly Dictionary<string, List<ModFinding>> ClipCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, string?> MipCache = new(StringComparer.OrdinalIgnoreCase);

    /// Checks one variant: what the game would do with each file, what can be repaired, and where it clashes with
    /// mods already in the library.
    public static List<ModFinding> Check(Studio studio, ModVariant v)
    {
        var res = new List<ModFinding>();
        var vanilla = studio.Vanilla;
        GameData? game = null;
        try { game = studio.HasGame ? studio.Game : null; } catch { }
        string version = studio.HasGame ? studio.Version.ToString() : "111";
        string versionName = studio.HasGame ? GameData.VersionName(studio.Version) : "1.1.1";

        // whether the game loads each file: a game file, or a new one the package's own packs point at (a new model,
        // animation set, retarget skeleton, sequence or cloth file), or a texture of its own models
        var paths = ResourcePaths.ForMod(game, vanilla, v.RomfsDir, v.Files);
        // the name each file is imported under (a plain file the game only loads as .zs is compressed and renamed):
        // what the clash check below compares with other mods
        var importedAs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rel in v.Files)
        {
            string full = Path.Combine(v.RomfsDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (ModLibrary.IsIgnored(rel))
            {
                if (rel.Contains("ResourceSizeTable", StringComparison.Ordinal))
                {
                    var m = Regex.Match(rel, @"Product\.(\d+)\.");
                    bool hasCurrent = v.Files.Any(f => f.Contains($"Product.{version}.", StringComparison.Ordinal));
                    if (m.Success && m.Groups[1].Value != version && !hasCurrent)
                        res.Add(new(FindingLevel.Warning, $"Its own RESTBL is for game version {string.Join('.', m.Groups[1].Value.ToCharArray())}, not {versionName}: the mod may have been made for an older version. (The RESTBL itself is left out; the studio builds a merged one.)", rel));
                    else res.Add(new(FindingLevel.Info, "Its own RESTBL is left out; the studio builds one merged table for all mods.", rel));
                }
                continue;
            }
            var load = paths.Loads(rel);
            importedAs[load.LoadedAs] = rel;
            if (vanilla == null) continue;

            bool known = load.Reason == LoadReason.GameFile;
            switch (load.Reason)
            {
                case LoadReason.NeedsCompressing:
                    res.Add(new(FindingLevel.Problem, $"Not compressed: the game only loads {Path.GetFileName(load.LoadedAs)}. It will be compressed and renamed.", rel, ModFix.Compress));
                    continue;
                case LoadReason.Referenced:
                    res.Add(new(FindingLevel.Info, $"New file, used by {load.By}.", rel));
                    break;
                case LoadReason.OwnTexture:
                    res.Add(new(FindingLevel.Info, "New texture, used by the mod's own models.", rel));
                    break;
                case LoadReason.NotLoaded:
                    res.Add(new(FindingLevel.Warning, $"Not a game file, so the game will probably never load it.{(load.Suggestion != null ? $" Did the author mean {load.Suggestion}?" : "")}", rel, ModFix.Skip));
                    continue;
            }

            // compression
            bool zs = rel.EndsWith(".zs", StringComparison.OrdinalIgnoreCase);
            byte[]? head = null;
            try { using var fs = File.OpenRead(full); head = new byte[Math.Min(16, (int)fs.Length)]; fs.ReadExactly(head); } catch { }
            bool isZstd = head is { Length: >= 4 } && head[0] == 0x28 && head[1] == 0xB5 && head[2] == 0x2F && head[3] == 0xFD;
            if (zs && !isZstd) { res.Add(new(FindingLevel.Problem, "Named .zs but not compressed: the game can't read it as it is. It will be compressed.", rel, ModFix.Compress)); continue; }
            if (head != null && OotModStudio.Import.FileIdentification.IsZstdUnderPlainName(rel, head))
            {
                res.Add(new(FindingLevel.Problem, "zstd-compressed, but the game reads this file uncompressed (its name has no .zs). Lichii copes; Hookshot, Longshot and Ocarina Reborn crash (a compressed cloth file crashes on the first gameplay frame). It will be decompressed.", rel, ModFix.Decompress));
                continue;
            }
            if (zs && isZstd && game != null)
            {
                // the game stores textures, sound banks, .bcul and the RESTBL with no dictionary, everything else with one
                uint have = GameData.FrameDictionaryId(head), want = GameData.StoredWithoutDictionary(rel) ? 0u : game.CompressDictionaryId(rel);
                if (have != want && (want == 0 || have == 0))
                    res.Add(new(FindingLevel.Warning, want == 0
                        ? "Compressed with a dictionary, but the game stores every file of this type without one, so it may not load this one. It will be recompressed the way the game stores it (the contents stay the same)."
                        : "Compressed without the game's dictionary (Switch Toolbox does this). It will be recompressed the way the game expects.", rel, ModFix.Recompress));
            }

            // animation archives patched by an older OoT Mod Studio: their string block was stretched over new clips,
            // which the game loads but then draws every character wrong
            if (game != null && rel.StartsWith("Model/", StringComparison.OrdinalIgnoreCase) && rel.EndsWith(".anim.bfres.zs", StringComparison.OrdinalIgnoreCase) && known && isZstd)
            {
                try
                {
                    if (OotModStudio.Import.Anim.AnimArchiveWriter.NeedsRelayout(game.Decompress(File.ReadAllBytes(full), rel)))
                        res.Add(new(FindingLevel.Problem, "An animation archive laid out the way an older OoT Mod Studio wrote it, which makes every character in the game draw wrong (glowing). It will be rebuilt in the game's own layout, keeping its added animations.", rel, ModFix.Relayout));
                }
                catch { }   // an archive that can't be read is left to the game
            }

            // models saved in Switch Toolbox's layout render smeared in game
            if (game != null && rel.StartsWith("Model/", StringComparison.OrdinalIgnoreCase) && rel.Contains(".bfres") && !rel.Contains(".anim.") && known)
            {
                try
                {
                    var plain = isZstd ? game.Decompress(File.ReadAllBytes(full), rel) : File.ReadAllBytes(full);
                    bool toolbox = ToolboxRepair.IsToolboxArranged(plain);
                    if (toolbox)
                        res.Add(new(FindingLevel.Problem, ToolboxRepair.FoundLine(install: false), rel, ModFix.Relayout));
                    // what else is known to break a custom model in game (OotModStudio.Import.Write.ModelHealth)
                    byte[]? gamePlain = null;
                    try { if (studio.Vanilla?.Read(rel) is { } vr) gamePlain = game.Decompress(vr, rel); } catch { }
                    foreach (var h in OotModStudio.Import.Write.ModelHealth.Check(plain, gamePlain))
                        res.Add(new(h.Severity switch { SwapSeverity.Problem => FindingLevel.Problem, SwapSeverity.Warning => FindingLevel.Warning, _ => FindingLevel.Info },
                                    h.FixedByRebuild && !toolbox ? h.Text.Replace("Rebuilding the model in the game's layout gives them a count the game uses.", "It will be rebuilt in the game's own layout, which gives them one.") : h.Text,
                                    rel, h.FixedByRebuild && !toolbox ? ModFix.Relayout : null));
                }
                catch (Exception e) { res.Add(new(FindingLevel.Warning, $"Couldn't read the model to check it: {e.Message}", rel)); }
            }
            if (rel.EndsWith(".bfres.mc", StringComparison.OrdinalIgnoreCase) && !v.Files.Contains(rel[..^3] + ".zs"))
                res.Add(new(FindingLevel.Warning, "Only the .mc mesh file is replaced. The game loads the .bfres.zs, so this change probably won't show.", rel));
        }

        // playable characters: their models and cloth fitted for the player (PlayerFit), one finding per file it changes
        if (game != null)
            try
            {
                var fit = OotModStudio.Import.Swap.PlayerFit.ForVariant(studio, v);
                foreach (var f in fit.Files.Keys.Order(StringComparer.OrdinalIgnoreCase))
                    res.Add(new(FindingLevel.Warning, $"Not fitted for the player: {fit.Describe(f)}. It will be fitted on import.", f, ModFix.PlayerFit));
                foreach (var w in fit.Warnings) res.Add(new(FindingLevel.Info, w));
            }
            catch (Exception e) { res.Add(new(FindingLevel.Warning, $"The playable character couldn't be checked for the player fit ({e.Message}); it's imported without the fit, so it may look wrong as the player.")); }

        // textures whose smaller copies (mips) darken or lose a cut-out's coverage (Import.Write.MipCheck): how mods
        // imported before the colour fix are found. Kept per file and its time, so an unchanged texture is read once
        if (game != null)
            foreach (var rel in v.Files.Where(f => f.StartsWith("Tex/", StringComparison.OrdinalIgnoreCase) && f.EndsWith(".bntx.zs", StringComparison.OrdinalIgnoreCase)))
            {
                string full = Path.Combine(v.RomfsDir, rel.Replace('/', Path.DirectorySeparatorChar));
                string key;
                try { var fi = new FileInfo(full); if (!fi.Exists) continue; key = $"{full}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}"; } catch (IOException) { continue; }
                string? text;
                bool known;
                lock (MipCache) known = MipCache.TryGetValue(key, out text);
                if (!known)
                {
                    try
                    {
                        var raw = File.ReadAllBytes(full);
                        var plain = GameData.IsZstd(raw) ? game.Decompress(raw, rel) : raw;
                        text = OotModStudio.Import.Write.MipCheck.Check(plain, 0.5f, Path.GetFileName(rel))?.Text;   // the material's cut-off isn't to hand here: 0.5, the usual one
                    }
                    catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException or IndexOutOfRangeException or NotSupportedException) { text = null; }
                    lock (MipCache) { if (MipCache.Count > 4096) MipCache.Clear(); MipCache[key] = text; }
                }
                if (text != null) res.Add(new(FindingLevel.Warning, text, rel));
            }

        // the clip check (Import.Fit.ClipStep), check-only: the adult player's body against the worn gauntlets, boots,
        // tunics, head gear and back items, one finding per body part and piece (the import screen's sentences)
        if (game != null)
            foreach (var f in ClipFindings(studio, v)) res.Add(f);
        // a playable character whose legs show through her long skirt in Link's moves
        if (game != null)
            foreach (var f in DressFindings.For(studio, v)) res.Add(f);
        // a player model without the hair material the game's mask code looks up crashes the game under any mask
        if (game != null)
            foreach (var f in HairFindings(studio, v)) res.Add(f);

        // code patches: they only work on the exact game build they were made for
        if (v.ExefsDir != null)
        {
            var builds = GameBuilds(studio);
            string current = studio.HasGame ? GameData.VersionName(studio.Version) : "1.1.1";
            foreach (var rel in v.ExefsFiles)
            {
                string full = Path.Combine(v.ExefsDir, rel.Replace('/', Path.DirectorySeparatorChar));
                string ext = Path.GetExtension(rel).ToLowerInvariant();
                if (ext is not (".ips" or ".pchtxt"))
                {
                    // program parts an emulator loads from a mod's exefs/ in place of (or next to) the game's: main, rtld,
                    // sdk, subsdk0-9 (code plugins such as freecam's), main.npdm. They are the mod's code: never left out.
                    if (ProgramPart(rel) is { } part)
                    {
                        var nso = NsoBuild(full);
                        if (part == "main.npdm") res.Add(new(FindingLevel.Info, "The program's start-up settings, replaced. Kept: the mod's code needs it.", "exefs/" + rel));
                        else if (nso == null) res.Add(new(FindingLevel.Warning, $"Named like a program part ({part}) but isn't one (no NSO0 header); the emulator may refuse to start the game with it.", "exefs/" + rel));
                        else if (part == "main")
                        {
                            var mainHit = builds.Where(x => nso.StartsWith(x.Key, StringComparison.OrdinalIgnoreCase) || x.Key.StartsWith(nso, StringComparison.OrdinalIgnoreCase)).Select(x => (KeyValuePair<string, string>?)x).FirstOrDefault();
                            res.Add(mainHit != null
                                ? new(FindingLevel.Info, $"Replaces the game's program with a modified one made for your game's build ({mainHit.Value.Value}). Kept: this is the mod's code.", "exefs/" + rel)
                                : new(FindingLevel.Warning, builds.Count == 0 ? $"Replaces the game's program (build {nso[..8]}…); {NoBuilds(studio)}" : $"Replaces the game's program with one for a different build ({nso[..8]}…); the game may not start. Look for a version of this mod for your game.", "exefs/" + rel));
                        }
                        else res.Add(new(FindingLevel.Info, $"Adds code the game loads at start ({part}, a code plugin). Kept: this is the mod's code.", "exefs/" + rel));
                        continue;
                    }
                    res.Add(new(FindingLevel.Warning, "Not a code patch or program part; emulators will ignore it.", "exefs/" + rel, ModFix.Skip));
                    continue;
                }
                var id = PatchBuild(full);
                KeyValuePair<string, string>? hit = id == null ? null
                    : builds.Where(b => id.StartsWith(b.Key, StringComparison.OrdinalIgnoreCase) || b.Key.StartsWith(id, StringComparison.OrdinalIgnoreCase))
                            .Select(b => (KeyValuePair<string, string>?)b).FirstOrDefault();
                if (id == null) res.Add(new(FindingLevel.Warning, "Code patch without a build ID in its name; the emulator may not apply it.", "exefs/" + rel));
                else if (builds.Count == 0) res.Add(new(FindingLevel.Info, $"Code patch for build {id[..Math.Min(8, id.Length)]}…; {NoBuilds(studio)}", "exefs/" + rel));
                else if (hit?.Value == null) res.Add(new(FindingLevel.Problem, $"Code patch for a different game build ({id[..Math.Min(8, id.Length)]}…). It won't apply to your game (version {current}).", "exefs/" + rel));
                else if (hit.Value.Value != current && !System.Text.RegularExpressions.Regex.IsMatch(hit.Value.Value, $@"(^|[^0-9.]){System.Text.RegularExpressions.Regex.Escape(current)}($|[^0-9.])")) res.Add(new(FindingLevel.Problem, $"Code patch made for version {hit.Value.Value}. Your game runs {current}, so it won't apply; look for a {current} version of this mod.", "exefs/" + rel));
                else res.Add(new(FindingLevel.Info, $"Code patch for version {hit.Value.Value}: matches your game.", "exefs/" + rel));
            }
        }

        // clashes with the library (the new mod goes to the bottom of the load order, so it loses ties)
        // compared under the names they are imported as: a plain file renamed to .zs clashes with other mods' .zs copies
        var mine = importedAs;
        // a mod already in the library that is checked again is not compared with itself
        string? selfFolder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(v.RomfsDir)));
        foreach (var other in studio.Library.Mods)
        {
            if (selfFolder != null && Path.TrimEndingDirectorySeparator(Path.GetFullPath(other.Folder)).Equals(selfFolder, StringComparison.OrdinalIgnoreCase)) continue;
            var otherFiles = other.Files();
            string state = other.Enabled ? "on" : "off";
            // the player's body per age, by the install plan's rule: two mods can change it without sharing a file
            foreach (var actor in new[] { "Player_Child", "Player_Adult" })
            {
                var me = new LibraryMod { Folder = Path.Combine(studio.Library.Root, "this mod"), Info = new ModInfo { Name = "this mod" } };
                if (Deployer.BodyOf(me, mine.Keys, actor) is not { } myBody || Deployer.BodyOf(other, otherFiles.Select(f => f.RomfsPath), actor) is not { } theirs) continue;
                // the new mod goes to the bottom of the load order: the other mod's body is seen, unless only this one is a swap
                string seen = myBody.IsSwap && !theirs.IsSwap ? "this mod's (a player swap is drawn in place of Link's own body)" : $"{other.Name}'s";
                res.Add(new(other.Enabled ? FindingLevel.Warning : FindingLevel.Info, other.Enabled
                    ? $"Changes {Describe.Actor(actor)}'s body, and so does {theirs.Words} ({state}). Only one body is seen in game: {seen}. Keep one of the two on."
                    : $"Changes {Describe.Actor(actor)}'s body, and so does {theirs.Words} ({state}). If you turn both on, only one body is seen in game: {seen}."));
            }
            var shared = otherFiles.Where(f => mine.ContainsKey(f.RomfsPath)).ToList();
            if (shared.Count == 0) continue;
            int same = 0, merge = 0; var replaced = new List<string>();
            foreach (var (rp, otherFull) in shared)
            {
                string myFull = Path.Combine(v.RomfsDir, mine[rp].Replace('/', Path.DirectorySeparatorChar));
                if (SameBytes(myFull, otherFull)) same++;
                // the files the install merges with the game's own, by the plan's rule: packs (per file inside), the
                // game text (per line), game tables (per row), sound banks (per sound)
                else if (InstallPlanChecks.IsMerged(rp)) merge++;
                else replaced.Add(rp);
            }
            if (replaced.Count > 0)
                res.Add(new(other.Enabled ? FindingLevel.Warning : FindingLevel.Info, other.Enabled
                    ? $"Clashes with {other.Name} ({state}): both replace {replaced.Count} file(s), e.g. {Describe.Path(replaced[0])}. Only one can be used; {other.Name} wins unless you move this mod above it in the load order."
                    : $"Would clash with {other.Name} ({state}) if you turn it on: both replace {replaced.Count} file(s), e.g. {Describe.Path(replaced[0])}.", replaced[0]));
            if (merge > 0)
                res.Add(new(FindingLevel.Info, $"Shares {merge} file(s) the install merges (packs, game text, game tables, sound banks) with {other.Name} ({state}); both mods' changes are merged when you install, and where both change the same part, the mod higher in the load order wins it."));
            if (same > 0)
                res.Add(new(FindingLevel.Info, $"{same} file(s) are identical to {other.Name}'s copy; no clash."));
        }
        // with no game dump the file checks above are skipped: "No problems found" would be said of files never checked
        if (vanilla == null && mine.Count > 0)
            res.Insert(0, new(FindingLevel.Warning, "The game dump isn't set in Settings, so the files weren't checked against the game (names, compression, model layout). Set it, then open the mod again to check them."));
        if (!res.Any(f => f.Level != FindingLevel.Info))
            res.Insert(0, new(FindingLevel.Info, $"No problems found: {(mine.Count > 0 ? $"{mine.Count} game file(s), all loadable" : "")}{(mine.Count > 0 && v.ExefsFiles.Count > 0 ? "; " : "")}{(v.ExefsFiles.Count > 0 ? $"{v.ExefsFiles.Count} code patch file(s)" : "")}."));
        return res;
    }

    static bool SameBytes(string a, string b)
    {
        var fa = new FileInfo(a); var fb = new FileInfo(b);
        if (!fa.Exists || !fb.Exists || fa.Length != fb.Length) return false;
        return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }

    // ------------------------------------------------------------------ importing

    /// Copies the variant into a new library mod, applying the chosen fixes. Returns the mod and what was done.
    public static (LibraryMod Mod, List<string> Notes) Import(Studio studio, ModPackage pkg, ModVariant v, string name, IReadOnlyCollection<ModFinding> fixes)
    {
        var notes = new List<string>();
        var lib = studio.Library;
        // one fix per file, the strongest: a rebuild also recompresses, compressing beats recompressing, skipping is last
        // fitting for the player writes the fitted file compressed or plain as its name says, so it also covers (de)compressing
        static int Rank(ModFix f) => f switch { ModFix.Relayout => 0, ModFix.PlayerFit => 1, ModFix.Compress => 2, ModFix.Decompress => 2, ModFix.Recompress => 3, _ => 4 };
        var byFile = fixes.Where(f => f.File != null && f.Fix != null).GroupBy(f => f.File!, StringComparer.OrdinalIgnoreCase)
                          .ToDictionary(g => g.Key, g => g.Select(x => x.Fix!.Value).OrderBy(Rank).First(), StringComparer.OrdinalIgnoreCase);
        // a name already in the library gets a number: "Malon (2)"
        string unique = name;
        for (int i = 2; Directory.Exists(Path.Combine(lib.Root, ModLibrary.SafeName(unique))); i++) unique = $"{name} ({i})";
        var mod = lib.Create(unique);
        int copied = 0;
        foreach (var rel in v.Files)
        {
            if (ModLibrary.IsIgnored(rel)) continue;
            string src = Path.Combine(v.RomfsDir, rel.Replace('/', Path.DirectorySeparatorChar));
            string outRel = rel; byte[]? data = null;
            // a file with no fix ticked is copied as it is: TryGetValue's default(ModFix) is Recompress, which used to
            // recompress every .zs file of the package (the same content, other bytes; 5 minutes for 837 files)
            ModFix? fix = byFile.TryGetValue(rel, out var f0) ? f0 : null;
            try
            {
                switch (fix)
                {
                    case ModFix.Skip: notes.Add($"Left out {rel}"); continue;
                    case ModFix.Compress:
                        outRel = rel.EndsWith(".zs", StringComparison.OrdinalIgnoreCase) ? rel : rel + ".zs";
                        data = studio.Game.Compress(File.ReadAllBytes(src), outRel);
                        notes.Add($"Compressed {rel}{(outRel != rel ? $" as {Path.GetFileName(outRel)}" : "")}");
                        break;
                    case ModFix.Decompress:
                        data = studio.Game.Decompress(File.ReadAllBytes(src), rel);
                        notes.Add($"Decompressed {rel} (the game reads it uncompressed)");
                        break;
                    case ModFix.Recompress:
                        data = studio.Game.Compress(studio.Game.Decompress(File.ReadAllBytes(src), rel), rel);
                        notes.Add($"Recompressed {rel} the way the game packs it");
                        break;
                    case ModFix.PlayerFit when OotModStudio.Import.Swap.PlayerFit.ForVariant(studio, v) is var fit && fit.Files.TryGetValue(rel, out var fitted):
                    {
                        // a plain file the game only loads as .zs is compressed and renamed as Compress would
                        bool zsOut = rel.EndsWith(".zs", StringComparison.OrdinalIgnoreCase) || fixes.Any(f => f.Fix == ModFix.Compress && string.Equals(f.File, rel, StringComparison.OrdinalIgnoreCase));
                        outRel = zsOut && !rel.EndsWith(".zs", StringComparison.OrdinalIgnoreCase) ? rel + ".zs" : rel;
                        data = zsOut ? studio.Game.Compress(fitted, outRel) : fitted;
                        notes.Add($"Fitted {rel} for the player: {fit.Describe(rel)}");
                        break;
                    }
                    case ModFix.Relayout when rel.EndsWith(".anim.bfres.zs", StringComparison.OrdinalIgnoreCase):
                    {
                        var vanillaRaw = studio.Vanilla?.Read(rel) ?? throw new InvalidOperationException("no game original to rebuild on");
                        var mine = studio.Game.Decompress(File.ReadAllBytes(src), rel);
                        data = studio.Game.Compress(OotModStudio.Import.Anim.AnimArchiveWriter.Relayout(mine, studio.Game.Decompress(vanillaRaw, rel)), rel);
                        notes.Add($"Rebuilt {rel} in the game's layout (its added animations kept)");
                        break;
                    }
                    case ModFix.Relayout:
                        data = Relayout(studio, rel, File.ReadAllBytes(src), notes);
                        break;
                }
            }
            catch (Exception e) { notes.Add($"Couldn't fix {rel} ({e.Message}); copied as it was."); data = null; outRel = rel; }
            string dest = Path.Combine(mod.Romfs, outRel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (File.Exists(dest)) Backups.Save(dest);
            if (data != null) File.WriteAllBytes(dest, data); else File.Copy(src, dest, overwrite: true);
            copied++;
        }
        // the own ranges of each hair cloth fitted over the equipment, kept in the new mod (a later refit counts from them)
        try
        {
            var playerFit = OotModStudio.Import.Swap.PlayerFit.ForVariant(studio, v);
            foreach (var (clothPath, own) in playerFit.HairOwn)
                if (byFile.TryGetValue(clothPath, out var cfix) && cfix == ModFix.PlayerFit)
                    OotModStudio.Import.Swap.PlayerFinish.Keep(mod.Folder, new OotModStudio.Import.Swap.HairOverEquipment.Kept(clothPath, own, FromSwap: false));   // the package's own cloth (PlayerFinish's one rule)
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { notes.Add($"The hair's own ranges weren't kept in the mod ({e.Message})."); }
        if (v.ExefsDir != null)
            foreach (var rel in v.ExefsFiles)
            {
                if (byFile.TryGetValue("exefs/" + rel, out var fx) && fx == ModFix.Skip) { notes.Add($"Left out exefs/{rel}"); continue; }
                string dest = Path.Combine(mod.Folder, "exefs", rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(Path.Combine(v.ExefsDir, rel.Replace('/', Path.DirectorySeparatorChar)), dest, overwrite: true);
                copied++;
            }

        // the package's own description, when it ships one
        var mj = Directory.EnumerateFiles(pkg.Root, "mod.json", SearchOption.AllDirectories).FirstOrDefault();
        if (mj != null)
            try
            {
                var info = System.Text.Json.JsonSerializer.Deserialize<ModInfo>(File.ReadAllText(mj));
                if (info != null) { mod.Info.Author = info.Author; mod.Info.Version = info.Version; mod.Info.Description = info.Description; mod.Info.TargetCharacter = info.TargetCharacter; }
            }
            catch { }
        mod.Info.ImportedFrom = Path.GetFileName(pkg.Source);
        mod.Info.Imported = true;
        mod.Info.Description ??= $"Imported from {Path.GetFileName(pkg.Source)}{(v.Name != "(main)" ? $" ({v.Name})" : "")}.";
        mod.SaveInfo();
        lib.Save();
        notes.Insert(0, $"Imported {copied} file(s) into {mod.Name}.");
        return (mod, notes);
    }

    static byte[] Relayout(Studio studio, string rel, byte[] raw, List<string> notes)
    {
        if (!studio.EnsureExternalStrings()) throw new InvalidOperationException("the game dump is needed");
        var vanillaRaw = studio.Vanilla?.Read(rel) ?? throw new InvalidOperationException("no game original to rebuild on");
        bool isZstd = raw.Length > 4 && raw[0] == 0x28 && raw[1] == 0xB5;
        var foreign = isZstd ? studio.Game.Decompress(raw, rel) : raw;
        var warnings = new List<string>();
        var req = OotModStudio.Import.Write.BfresRelayout.Request(studio.Game.Decompress(vanillaRaw, rel), foreign, rel, warnings);
        var built = new OotModStudio.Import.Write.BfresBuilder().Build(req);
        foreach (var w in warnings.Concat(built.Warnings).Distinct()) notes.Add($"  {Path.GetFileName(rel)}: {w}");
        notes.Add($"Rebuilt {rel} in the game's own layout");
        return studio.Game.Compress(built.Bfres, rel);
    }
}
