using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;

namespace OotModStudio.Mods;

/// PC recompilations of the Switch 2 game that load mods the studio installs. They load
/// &lt;exe folder&gt;\mods\&lt;Mod&gt;\romfs (a Custom-layout target): Ocarina Reborn and Hookshot (a HookshotBuilder
/// build; Reborn is built on it, and both exes carry the same mod loader) read that folder, sort the mods by name and
/// let the last one win, so the studio's "~" merged/RESTBL folders win as they should. Hookshot's game runs from
/// bin\hookshot.exe; the launcher hookshot.exe sits beside image.bin, and the mods folder beside the launcher.
/// Longshot (the LongshotLauncher's builds, Hookshot's successor) has the same loader; its launcher keeps every build
/// in a version folder (…\Longshot\v3.0.0-rc.7) and makes a new one for each update.
/// Recomps are portable folders, and the places they record (Reborn's settings, its uninstall entry) go stale when
/// the folder is moved, so those are checked first and then the startup look's one drive walk (TargetAutoscan,
/// TargetWalk), whose finds and cache this class shares: here are only the recomps' own rules.
/// One target per recomp: the build in use (<see cref="Current"/>), so a rebuild or an update moves the installs to it.
public static class RecompTargets
{
    /// <paramref name="Folders"/>: the names its folder usually has (the installer's default and the like), looked for
    /// one level below the deepest scanned folders without listing everything there; a folder of that name that has no
    /// exe of its own is looked into one level (Longshot's version folders).
    /// <paramref name="IsOot"/>: for a builder that makes other games' recomps too, whether a found folder is a build of
    /// this game (null: any folder with the exe).
    /// <paramref name="VersionFile"/>: the file in a build naming its version ("version=v3.0.0-rc.7"), when it has one.
    public sealed record Recomp(string Name, string Exe, string[] Processes, string[] Folders, Func<string, bool>? IsOot = null, string? VersionFile = null);

    public static readonly Recomp[] Known =
    [
        new("Ocarina Reborn", "ocarina_reborn.exe", ["ocarina_reborn", "OcarinaReborn"], ["Ocarina Reborn", "OcarinaReborn", "Ocarina-Reborn"]),
        new("Hookshot", "hookshot.exe", ["hookshot"], ["Hookshot"], d => BuildOfOot(d, ".hookshot"), "hookshot_version.txt"),
        new("Longshot", "longshot.exe", ["longshot", "longshot-game"], ["Longshot"], d => BuildOfOot(d, ".longshot"), "longshot_version.txt"),
    ];

    /// Whether a HookshotBuilder / LongshotLauncher build (they build other games' recomps too) is of this game: the
    /// game's own &lt;prefix&gt;_exefs\main.npdm names its program ID (ACI0 block, +0x10). Only without that file, the
    /// name of the dump it was unpacked from in &lt;prefix&gt;_romfs ("unpacked by this builder: The Legend of Zelda
    /// Ocarina of TIme …"): that is the user's file name, so a renamed dump (OoT.nup) would hide a real build.
    static bool BuildOfOot(string dir, string prefix)
    {
        try
        {
            string npdm = Path.Combine(dir, prefix + "_exefs", "main.npdm");
            if (File.Exists(npdm) && new FileInfo(npdm).Length < 1 << 20)
                return ProgramId(File.ReadAllBytes(npdm)) == ulong.Parse(DeployTarget.TitleId, System.Globalization.NumberStyles.HexNumber);
            string marker = Path.Combine(dir, prefix + "_romfs");
            if (!File.Exists(marker)) return false;
            using var r = new StreamReader(marker);
            var head = new char[4096];
            return new string(head, 0, r.Read(head, 0, head.Length)).Contains("Ocarina", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// The program ID in an NPDM: 8 bytes, little-endian, 0x10 into its ACI0 block; null when there is none.
    static ulong? ProgramId(byte[] npdm)
    {
        int aci = npdm.AsSpan().IndexOf("ACI0"u8);
        return aci >= 0 && aci + 0x18 <= npdm.Length ? BitConverter.ToUInt64(npdm, aci + 0x10) : null;
    }

    // ------------------------------------------------------------------ the look: one scanner (TargetAutoscan)

    // 1.5.3 review 3 (card 5): the recomps no longer walk the drives with a cache of their own (recomps.json). The
    // startup look (TargetAutoscan) walks once for every kind of install, keeps one cache (installs-found.json, which
    // took over recomps.json and targets-scan.json), and finds the recomp builds as one kind of finding in it: the
    // places their launchers record (Hints), the kept builds and the folders beside them, and the walk's folders,
    // through the rules here (At, Current). What follows shares that look with the rest of the window.

    /// What the last look did for the recomps: walked the drives or not, and how long the recomps' part took.
    public sealed record ScanInfo(bool Walked, TimeSpan Took, int Found);

    /// The last finished look's <see cref="ScanInfo"/> (null before one has finished).
    public static ScanInfo? LastScan => TargetAutoscan.Last?.Recomps;

    /// The recomps found on this PC, the build in use of each: the window's shared look (TargetAutoscan): the first
    /// call starts it, later calls share it. While what the last drive walk found is still there and the walk is less
    /// than a day old, only known places are read and the drives are not walked.
    public static Task<List<DeployTarget>> ScanAsync() => RecompsOf(TargetAutoscan.ScanInBackground());

    /// Walks the drives again (Settings' "Look again", after a Rebuild), and keeps what it finds.
    public static Task<List<DeployTarget>> Rescan() => RecompsOf(TargetAutoscan.ScanInBackground(force: true));

    static async Task<List<DeployTarget>> RecompsOf(Task<TargetAutoscan.Result> look) => (await look.ConfigureAwait(false)).RecompBuilds;

    /// The shared look's recomps once it has finished; null while it is still running (or not started).
    public static List<DeployTarget>? Cached => TargetAutoscan.Last?.RecompBuilds;

    /// Forgets the look of this session (tests).
    internal static void ResetForTests() => TargetAutoscan.ResetForTests();

    /// A target's build folder (the folder holding its mods folder).
    internal static string BuildOf(DeployTarget t) => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(t.Path)) ?? t.Path;

    /// The build a target's game runs from: its build folder, or for a Longshot 4 profile the build it plays.
    static string PlayedBuildOf(DeployTarget t) => BuildOf(t) is var b && LongshotProfiles.IsProfileFolder(b) ? LongshotProfiles.BuildOfProfile(b) ?? b : b;

    /// The recomp a target is a mods folder of (by its name, else by the exe in its build folder); null for others.
    internal static Recomp? RecompOf(DeployTarget t) =>
        Known.FirstOrDefault(r => t.Name.Contains(r.Name, StringComparison.OrdinalIgnoreCase)) ??
        Known.FirstOrDefault(r => File.Exists(Path.Combine(BuildOf(t), r.Exe)));

    /// One target per recomp: the build in use. A build whose game is running wins (it is the one being played); else
    /// the newest version (a release above its own rc builds), and between builds of the same version the one built
    /// last (its image.bin). Targets of no known recomp are kept as they are.
    public static List<DeployTarget> Current(IEnumerable<DeployTarget> targets)
    {
        var list = targets.ToList();
        var running = new HashSet<string>(RunningBuilds(), StringComparer.OrdinalIgnoreCase);
        var res = new List<DeployTarget>();
        foreach (var g in list.GroupBy(t => RecompOf(t)?.Name ?? "\0" + t.Path, StringComparer.OrdinalIgnoreCase))
        {
            var members = g.ToList();
            if (members.Count == 1 || RecompOf(members[0]) is not { } r) { res.AddRange(members); continue; }
            var pick = members.FirstOrDefault(m => running.Contains(Path.GetFullPath(PlayedBuildOf(m))))
                       ?? members.OrderByDescending(m => BuildVersion(BuildOf(m), r), VersionComparer.Instance).ThenByDescending(m => BuiltAt(BuildOf(m))).First();
            res.Add(pick);
        }
        return res;
    }

    /// For a target saved in the settings: the build its installs belong in now, when that is another one (its folder
    /// is gone, or a newer build was found; <see cref="Current"/>); null when it is still the current build or no
    /// recomp's. <see cref="NewBuildNote"/> says so in the install check.
    public static DeployTarget? NewerBuildFor(DeployTarget saved, IEnumerable<DeployTarget> detected)
    {
        if (RecompOf(saved) is not { } r) return null;
        var other = detected.FirstOrDefault(d => RecompOf(d) == r && !d.Path.Equals(saved.Path, StringComparison.OrdinalIgnoreCase));
        if (other == null) return null;
        if (!Directory.Exists(BuildOf(saved))) return other;
        return Current([saved, other]).Single() == other ? other : null;
    }

    /// The install check's line for a target moved to a newer build (<see cref="NewerBuildFor"/>).
    public static string NewBuildNote(DeployTarget now) =>
        $"A new {RecompOf(now)?.Name ?? now.Name} build was found ({BuildOf(now)}); mods will be installed there.";

    /// Tests set the exes of the recomps "running" (null: the processes running now).
    internal static Func<IEnumerable<string>>? RunningForTests;

    /// The build folders of the recomps whose game or launcher is running.
    static IEnumerable<string> RunningBuilds()
    {
        var exes = new List<string>();
        if (RunningForTests != null) exes.AddRange(RunningForTests());
        else
            foreach (var name in Known.SelectMany(r => r.Processes))
                foreach (var p in Process.GetProcessesByName(name))
                    using (p)
                        try { if (p.MainModule?.FileName is { } f) exes.Add(f); }
                        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
        foreach (var exe in exes)
            if (Path.GetDirectoryName(exe) is { } dir) yield return Path.GetFullPath(BuildDirOf(dir));
    }

    /// The loader's rule for its folder: bin\&lt;exe&gt; uses the folder above when ..\image.bin is there.
    static string BuildDirOf(string exeDir)
    {
        string at = Path.TrimEndingDirectorySeparator(exeDir);
        return Path.GetFileName(at).Equals("bin", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(at) is { } up && File.Exists(Path.Combine(up, "image.bin")) ? up : at;
    }

    /// A build's version: its version file ("version=v3.0.0-rc.7"), else the start of its folder's name; null when neither says.
    static string? BuildVersion(string build, Recomp r)
    {
        // a Longshot 4 profile: the version of the build its profile.json names
        if (LongshotProfiles.IsProfileFolder(build)) return LongshotProfiles.BuildOfProfile(build) is { } played ? BuildVersion(played, r) : null;
        try
        {
            if (r.VersionFile != null && Path.Combine(build, r.VersionFile) is var vf && File.Exists(vf))
                foreach (var line in File.ReadLines(vf))
                    if (line.StartsWith("version=", StringComparison.OrdinalIgnoreCase)) return line[8..].Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var m = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(build), @"^v?\d+(\.\d+)*(-[0-9A-Za-z.]+)?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Value : null;
    }

    /// When a build was made: its image.bin (written by the builder), else the folder's creation time.
    static DateTime BuiltAt(string build)
    {
        if (LongshotProfiles.IsProfileFolder(build) && LongshotProfiles.BuildOfProfile(build) is { } played) build = played;
        try
        {
            string image = Path.Combine(build, "image.bin");
            return File.Exists(image) ? File.GetLastWriteTimeUtc(image) : Directory.GetCreationTimeUtc(build);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return DateTime.MinValue; }
    }

    /// Orders versions like "v3.0.0-rc.7" by semantic-version rules: numbers part by part, a pre-release ("-rc.7")
    /// below its release, pre-release parts numerically when both are numbers. No version sorts below any.
    internal sealed class VersionComparer : IComparer<string?>
    {
        public static readonly VersionComparer Instance = new();
        public int Compare(string? a, string? b)
        {
            var pa = Parse(a); var pb = Parse(b);
            if (pa == null || pb == null) return (pa == null ? 0 : 1) - (pb == null ? 0 : 1);
            var (na, ra) = pa.Value; var (nb, rb) = pb.Value;
            for (int i = 0; i < Math.Max(na.Length, nb.Length); i++)
            {
                int c = (i < na.Length ? na[i] : 0).CompareTo(i < nb.Length ? nb[i] : 0);
                if (c != 0) return c;
            }
            if (ra == null || rb == null) return (ra == null ? 1 : 0) - (rb == null ? 1 : 0);   // a release is above its pre-releases
            var xa = ra.Split('.'); var xb = rb.Split('.');
            for (int i = 0; i < Math.Min(xa.Length, xb.Length); i++)
            {
                bool da = long.TryParse(xa[i], out var la), db = long.TryParse(xb[i], out var lb);
                int c = da && db ? la.CompareTo(lb) : da ? -1 : db ? 1 : string.CompareOrdinal(xa[i], xb[i]);
                if (c != 0) return c;
            }
            return xa.Length.CompareTo(xb.Length);
        }

        static (long[] Nums, string? Pre)? Parse(string? v)
        {
            if (v == null) return null;
            var m = System.Text.RegularExpressions.Regex.Match(v.Trim(), @"^v?(\d+(?:\.\d+)*)(?:-([0-9A-Za-z.]+))?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            return (m.Groups[1].Value.Split('.').Select(long.Parse).ToArray(), m.Groups[2].Success ? m.Groups[2].Value : null);
        }
    }

    /// The version of the build a recomp target is the mods folder of ("v3.0.0-rc.7"), when its build says one.
    public static string? VersionOf(DeployTarget t) => RecompOf(t) is { } r ? BuildVersion(BuildOf(t), r) : null;

    /// The version of a build folder of <paramref name="recomp"/> ("Longshot"), when the build says one.
    public static string? VersionOfBuild(string build, string recomp) =>
        Known.FirstOrDefault(r => r.Name == recomp) is { } r ? BuildVersion(build, r) : null;

    /// Whether a build folder is a Longshot build of at least <paramref name="version"/> ("v3.2.0").
    public static bool IsLongshotAtLeast(string build, string version) =>
        File.Exists(Path.Combine(build, "longshot.exe")) && VersionOfBuild(build, "Longshot") is { } v && VersionComparer.Instance.Compare(v, version) >= 0;

    /// Whether a target is a Longshot build of at least <paramref name="version"/>.
    public static bool IsLongshotAtLeast(DeployTarget t, string version) =>
        RecompOf(t) is { Name: "Longshot" } && VersionOf(t) is { } v && VersionComparer.Instance.Compare(v, version) >= 0;

    /// Longshot 3.1 and later work out the game's size table (RESTBL) for the installed mods themselves.
    public static bool BuildsOwnSizeTable(DeployTarget t) => IsLongshotAtLeast(t, "v3.1.0");

    // ------------------------------------------------------------------ Longshot 3.2's mod list (mods.json)

    /// Longshot 3.2's list of the mods (its Insert menu's Mods tab): their order and which are switched off. A mod's
    /// id is "local/" and its folder's name under the mods folder. <paramref name="Error"/>: the file is there but is
    /// not a list (the game then loads every mod, by name).
    public sealed record ModsList(string Path, IReadOnlyList<(string Id, bool On)> Entries, string? Error = null);

    /// Where the game reads mods.json, as its builder (nx2/exefs_patches.py list_file) says: where the game last read it
    /// (its note modcache\mods_json.txt in the build, a whole path to a file that is there), else the user folder the
    /// launcher starts it with (&lt;build&gt;\user), else the build folder. Null when there is no list (every mod is on,
    /// by name). Reads only: the studio never writes mods.json.
    public static ModsList? ModsListFor(string build)
    {
        var candidates = new List<string>();
        try
        {
            string note = Path.Combine(build, "modcache", "mods_json.txt");
            if (File.Exists(note) && File.ReadLines(note).FirstOrDefault()?.Trim() is { Length: > 0 } noted && Path.IsPathFullyQualified(noted)) candidates.Add(noted);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        candidates.Add(Path.Combine(build, "user", "mods.json"));
        candidates.Add(Path.Combine(build, "mods.json"));
        foreach (var path in candidates)
        {
            try
            {
                if (!File.Exists(path)) continue;
                var bytes = File.ReadAllBytes(path);
                try { return new ModsList(path, ParseModsList(bytes)); }
                catch (Exception e) when (e is JsonException or InvalidDataException) { return new ModsList(path, [], e.Message); }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    /// mods.json's entries in order: one object, "mods" an array of objects with an "id" string and an optional
    /// "enabled" true/false (host/mods_list.c's rules, as the builder reads them).
    internal static List<(string Id, bool On)> ParseModsList(byte[] bytes)
    {
        if (bytes.Length >= 1 << 20) throw new InvalidDataException("it is too large");
        using var doc = JsonDocument.Parse(bytes);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("it is not a JSON object");
        var res = new List<(string, bool)>();
        if (!doc.RootElement.TryGetProperty("mods", out var mods)) return res;
        if (mods.ValueKind != JsonValueKind.Array) throw new InvalidDataException("\"mods\" is not an array");
        foreach (var m in mods.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("an entry of \"mods\" without an \"id\"");
            bool on = true;
            if (m.TryGetProperty("enabled", out var en))
            {
                if (en.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new InvalidDataException("a mod's \"enabled\" is not true or false");
                on = en.ValueKind == JsonValueKind.True;
            }
            res.Add((id.GetString()!, on));
        }
        return res;
    }

    /// The order the game loads <paramref name="folders"/> (mod folder names under the mods folder) in, later winning:
    /// those the list names in its order and with its switches, then the rest by name, on (host/mods.c read_state).
    public static List<(string Folder, bool On)> LoadOrder(IEnumerable<string> folders, ModsList? list)
    {
        var all = folders.Where(f => !f.StartsWith('.') && !f.StartsWith('-') && !f.StartsWith('_')).Distinct(StringComparer.Ordinal)
                         .OrderBy(f => f, AsciiNoCase.Instance).ToList();
        var res = new List<(string, bool)>();
        var placed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, on) in list?.Error == null ? list?.Entries ?? [] : [])
            if (id.StartsWith("local/", StringComparison.Ordinal) && id[6..] is var name && all.Contains(name) && placed.Add(name)) res.Add((name, on));
        res.AddRange(all.Where(f => !placed.Contains(f)).Select(f => (f, true)));
        return res;
    }

    /// _stricmp's order: bytes, A-Z as a-z.
    sealed class AsciiNoCase : IComparer<string>
    {
        public static readonly AsciiNoCase Instance = new();
        public int Compare(string? a, string? b)
        {
            var x = System.Text.Encoding.UTF8.GetBytes(a ?? ""); var y = System.Text.Encoding.UTF8.GetBytes(b ?? "");
            for (int i = 0; i < Math.Min(x.Length, y.Length); i++)
            {
                int c = Low(x[i]).CompareTo(Low(y[i]));
                if (c != 0) return c;
            }
            return x.Length.CompareTo(y.Length);
            static byte Low(byte c) => c is >= 65 and <= 90 ? (byte)(c + 32) : c;
        }
    }

    /// The install check's lines for a Longshot 3.2+ build's mod list (read only; mods.json is never written): a mod
    /// the studio installs that is switched off in the game's Mods tab, and the studio's merged folder not loading last
    /// (a mod after it overrides the merged files). <paramref name="ours"/>: the folders the install puts there;
    /// <paramref name="merged"/>: the studio's merged folder (and <paramref name="alsoLast"/>, its other own folders,
    /// which may come after it).
    public static List<string> ModsListWarnings(DeployTarget t, IReadOnlyCollection<string> ours, string merged, params string[] alsoLast)
    {
        var res = new List<string>();
        if (!IsLongshotAtLeast(t, "v3.2.0")) return res;
        string build = BuildOf(t);
        var list = ModsListFor(build);
        if (list == null) return res;
        if (list.Error != null)
        {
            res.Add($"Longshot's list of mods ({list.Path}) can't be read ({list.Error}), so the game loads every mod, in the order of their names.");
            return res;
        }
        var there = new List<string>();
        try { if (Directory.Exists(t.Path)) there.AddRange(Directory.EnumerateDirectories(t.Path).Select(d => Path.GetFileName(d)!)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var order = LoadOrder(there.Concat(ours), list);
        foreach (var (folder, on) in order.Where(o => !o.On && ours.Contains(o.Folder, StringComparer.OrdinalIgnoreCase)))
            res.Add($"“{folder}” is switched off in Longshot's Mods tab, so the game won't load it. Switch it on there (Insert menu › Mods).");
        int at = order.FindIndex(o => o.Folder.Equals(merged, StringComparison.OrdinalIgnoreCase));
        if (at >= 0 && ours.Contains(merged, StringComparer.OrdinalIgnoreCase))
        {
            var after = order.Skip(at + 1).Where(o => o.On && !alsoLast.Contains(o.Folder, StringComparer.OrdinalIgnoreCase)).Select(o => o.Folder).ToList();
            if (after.Count > 0)
                res.Add($"Longshot's Mods tab loads {string.Join(", ", after.Take(3).Select(f => $"“{f}”"))}{(after.Count > 3 ? $" and {after.Count - 3} more" : "")} after “{merged}”, " +
                        $"so {(after.Count == 1 ? "it overrides" : "they override")} the files the studio merged for your mods. Move “{merged}” to the end of the list there (Insert menu › Mods).");
        }
        return res;
    }

    /// The recomp a folder picked by hand belongs to: its build folder, its bin folder or its mods folder (null when
    /// it is none of these). Picked through "Other folder" it would otherwise become an Eden folder
    /// (<build>\load\0400486024DEC000), which the game never reads.
    public static DeployTarget? FromPicked(string picked)
    {
        if (string.IsNullOrWhiteSpace(picked)) return null;
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked));
        return Detect(roots: [], hints: [full, Path.GetDirectoryName(full) ?? full], current: false).FirstOrDefault();
    }

    /// The process names of a target that is a known recomp's mods folder (so Install can warn when it's running).
    public static string[] ProcessesFor(DeployTarget t) =>
        Known.FirstOrDefault(r => t.Name.Contains(r.Name, StringComparison.OrdinalIgnoreCase) ||
                                  File.Exists(Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(t.Path)) ?? "", r.Exe)))?.Processes ?? [];

    /// The recomp builds in <paramref name="dir"/>: the folder holds a recomp's exe (its build, or the build's bin
    /// folder: the loader's rule is that the build is the folder above when ..\image.bin is there, else it reads
    /// bin\mods), or it has a recomp's usual name without its exe and holds version folders (Longshot\v3.0.0-rc.7:
    /// one level, no deeper). A builder's build of another game is left out (<see cref="Recomp.IsOot"/>). Every build,
    /// as a target (&lt;build&gt;\mods, Custom layout); <see cref="Current"/> picks the one in use.
    internal static IEnumerable<DeployTarget> At(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) yield break;
        foreach (var r in Known)
        {
            if (File.Exists(Path.Combine(dir, r.Exe)))
            {
                if (TargetAt(dir, r) is { } t) yield return t;
                continue;
            }
            if (!r.Folders.Contains(Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)), StringComparer.OrdinalIgnoreCase)) continue;
            List<string> subs;
            try { subs = Directory.EnumerateDirectories(dir).ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }
            foreach (var sub in subs)
                if (File.Exists(Path.Combine(sub, r.Exe)) && TargetAt(sub, r) is { } t) yield return t;
        }
    }

    static DeployTarget? TargetAt(string exeDir, Recomp r)
    {
        string at = BuildDirOf(exeDir);
        if (r.IsOot != null && !r.IsOot(at)) return null;
        return new DeployTarget { Name = r.Name, Layout = TargetLayout.Custom, Path = Path.Combine(Path.GetFullPath(at), "mods") };
    }

    /// The recomp builds in <paramref name="folders"/> (<see cref="At"/>), each once.
    internal static List<DeployTarget> FoundIn(IEnumerable<string> folders)
    {
        var found = new List<DeployTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in folders.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var t in At(dir))
                if (seen.Add(t.Path)) found.Add(t);
        return found;
    }

    /// The recomps in <paramref name="hints"/> (default: the recomps' own records) and under <paramref name="roots"/>
    /// (default: the startup look's roots: every fixed drive and the user's own folders), walked with the startup
    /// look's one walk (<see cref="TargetWalk"/>, at most <paramref name="budget"/>; it keeps what it found by then).
    /// Folders are listed down to <paramref name="depth"/> levels below each root (a full walk one level deeper took 40 s
    /// on a big C: drive); below that only the usual folder names are looked for, so a recomp folder two levels below a drive root
    /// is found with depth 2. Reads only, and keeps nothing (the startup look keeps its own finds).
    /// <paramref name="current"/>: one target per recomp, the build in use (<see cref="Current"/>); false gives every
    /// build found (a folder picked by hand is that build, whatever else there is).
    public static List<DeployTarget> Detect(IEnumerable<string>? roots = null, IEnumerable<string>? hints = null, TimeSpan? budget = null, int depth = 2, bool current = true)
    {
        var folders = (hints ?? Hints()).ToList();
        var rootList = (roots ?? TargetWalk.DefaultRoots()).ToList();
        if (rootList.Count > 0) folders.AddRange(TargetWalk.Run(rootList, budget ?? TimeSpan.FromSeconds(8), depth).Folders);
        var found = FoundIn(folders);
        return current ? Current(found) : found;
    }

    /// Where the recomps say they are: Reborn's launcher settings (game_dir), HookshotBuilder's last output folder (Out)
    /// and the installers' uninstall entries.
    /// <paramref name="local"/>: %LOCALAPPDATA% (tests give a fake one); <paramref name="registry"/>: also read the
    /// uninstall entries (not under tests).
    internal static List<string> Hints(string? local = null, bool registry = true)
    {
        var hints = new List<string>();
        local ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var (file, key) in new[] { (Path.Combine(local, "Ocarina Reborn", "Config", "settings.json"), "game_dir"), (Path.Combine(local, "HookshotBuilder", "builder-settings.json"), "Out") })
        {
            try
            {
                if (!File.Exists(file)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.TryGetProperty(key, out var g) && g.ValueKind == JsonValueKind.String) hints.Add(g.GetString()!);
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        }
        // LongshotLauncher: every build it made (builds.json) and the folder it makes them in (settings.json)
        try
        {
            string home = Path.Combine(local, "LongshotLauncher");
            string builds = Path.Combine(home, "builds.json");
            if (File.Exists(builds))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(builds));
                if (doc.RootElement.TryGetProperty("builds", out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var b in list.EnumerateArray())
                        if (b.TryGetProperty("folder", out var f) && f.ValueKind == JsonValueKind.String) hints.Add(f.GetString()!);
            }
            string settings = Path.Combine(home, "settings.json");
            if (File.Exists(settings))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settings));
                if (doc.RootElement.TryGetProperty("buildsFolder", out var f) && f.ValueKind == JsonValueKind.String && f.GetString() is { } folder)
                {
                    hints.Add(folder);
                    try { hints.AddRange(Directory.EnumerateDirectories(folder)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        if (registry && OperatingSystem.IsWindows()) AddUninstallHints(hints);
        return hints;
    }

    [SupportedOSPlatform("windows")]
    static void AddUninstallHints(List<string> hints)
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var un = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                if (un == null) continue;
                foreach (var name in un.GetSubKeyNames())
                {
                    using var k = un.OpenSubKey(name);
                    if (k?.GetValue("DisplayName") is string dn && Known.Any(r => dn.Contains(r.Name, StringComparison.OrdinalIgnoreCase)) &&
                        k.GetValue("InstallLocation") is string loc) hints.Add(loc);
                }
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
    }
}
