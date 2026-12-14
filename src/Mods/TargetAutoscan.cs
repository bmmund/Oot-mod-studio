using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;
using OotModStudio.Games;
using OotModStudio.Workspace;

namespace OotModStudio.Mods;

/// The look for every emulator, PC port and recompilation the studio can install mods into, run at every launch
/// once the window is idle (1.5.3): it adds their paths to the settings whenever the
/// application is opened. What it finds is added to the
/// settings switched OFF (by design): they switch on the ones they want installs to go to.
///
/// It is the studio's one target scanner (1.5.3 review 3, card 5): one drive walk (<see cref="TargetWalk"/>), one
/// cache (installs-found.json, which took over targets-scan.json and recomps.json), one look per session shared by
/// the whole window (<see cref="ScanInBackground"/>; <see cref="RecompTargets.ScanAsync"/> and
/// <see cref="RecompTargets.Cached"/> read the same look). Before, the recomps had a walk and a cache of their own,
/// run one after the other: up to about 16 s of walking on a day both were due.
///
/// What it looks for, and where:
///   - Switch emulators (Lichii, Eden, Ryujinx, yuzu, suyu, Citron, sudachi, Torzu): their user folder in %APPDATA%
///     (<see cref="DeployTarget.Detect"/>); portable copies (an exe with user\ or portable\ beside it) from their
///     uninstall entries and the drive walk.
///   - The OoT recomps (Ocarina Reborn, Hookshot, Longshot): one kind of finding, the build in use of each
///     (<see cref="RecompTargets.Current"/>), from their launchers' settings and builds lists, the uninstall entries,
///     the kept builds and the folders beside them (an update's new version folder), and the walk's folders.
///   - The other games' installs (their targets are kept in modes.json, one list per game):
///     Ship of Harkinian (Ocarina of Time N64: &lt;exe folder&gt;\mods), 2 Ship 2 Harkinian (Majora's Mask N64),
///     Zelda64Recomp (Majora's Mask N64: PlayerModelManager's models folder in %LOCALAPPDATA%\Zelda64Recompiled, or
///     beside a portable exe), ModLoader64 (both N64 games: %APPDATA%\modloader64-gui) and the 3DS emulators Citra,
///     Azahar and Lime3DS (Ocarina of Time 3D and Majora's Mask 3D: load\mods\&lt;title id&gt; per region, in %APPDATA%
///     or beside a portable exe).
///
/// Speed: a quick pass every launch reads only known places (folders in %APPDATA% / %LOCALAPPDATA%, the launchers'
/// settings files, uninstall entries in the registry, the kept results of the last walk). The drive walk (budgeted,
/// at most 8 s) runs at most once a day, or when a folder the last walk found has gone (a folder on a drive that isn't
/// plugged in now hasn't gone: it is kept, and doesn't make the look walk); "Look again" forces it. A walk the budget
/// cuts doesn't count as that day's walk: where it stopped is kept, and the next launch (or "Look again") goes on
/// from there, so a slow PC with several drives is walked whole over a few launches (SCAN-N1).
public static class TargetAutoscan
{
    /// An install target of a game other than the Switch one. <paramref name="Program"/>: the emulator or port
    /// ("Azahar"), for the message; <paramref name="Name"/>: the target's own name ("Azahar USA").
    public sealed record ModeFound(string Mode, string Program, string Name, TargetKind Kind, string Folder);

    /// What a look found, and how long its parts took. <paramref name="Recomps"/>: what the recomps' part did;
    /// <see cref="RecompBuilds"/>: the recomps' builds in use (also in <paramref name="Switch"/>).
    public sealed record Result(List<DeployTarget> Switch, List<ModeFound> Modes, TimeSpan Quick, bool Walked, TimeSpan Walk, RecompTargets.ScanInfo? Recomps)
    {
        public static Result Nothing => new([], [], TimeSpan.Zero, false, TimeSpan.Zero, null);

        /// The recomp targets found: one per recomp, the build in use.
        public List<DeployTarget> RecompBuilds { get; init; } = [];
        /// The walk's folder reads (0 when it didn't walk).
        public int Listed { get; init; }
        /// The walk went on from where an earlier one stopped (SCAN-N1) instead of starting at the first drive.
        public bool WalkResumed { get; init; }
        /// The folders the walk had not looked at when its time ran out (0: it reached the end, or didn't walk). They
        /// are kept, and the next walk goes on from them.
        public int NotLookedAt { get; init; }
        /// The walk's time ran out before it reached the end.
        public bool WalkCut => NotLookedAt > 0;

        /// "quick pass 0.04 s; drive walk 3.1 s (1,204 folder reads); recomps 0.02 s (kept places)", for the log.
        public string Timing =>
            $"quick pass {Quick.TotalSeconds:0.00} s; " +
            (Walked ? $"drive walk {Walk.TotalSeconds:0.0} s ({Listed:N0} folder reads{(WalkResumed ? ", going on from where the last walk stopped" : "")})" : "no drive walk (done less than a day ago)") +
            (Recomps is { } r ? $"; recomps {r.Took.TotalSeconds:0.00} s ({(r.Walked ? "with the walk's folders" : "kept places")})" : "");

        /// "the drive walk stopped after 8 s: 1,204 folders not looked at", for the log; null when the walk reached
        /// the end (or there was none).
        public string? WalkStopped =>
            WalkCut ? $"the drive walk stopped after {Walk.TotalSeconds:0.#} s: {NotLookedAt:N0} folder{(NotLookedAt == 1 ? "" : "s")} not looked at" : null;
    }

    /// What <see cref="Apply"/> changed: targets added (switched off) and auto-added recomp targets moved to their newer build.
    public sealed record Added(List<DeployTarget> Switch, List<ModeFound> Modes, List<DeployTarget> Moved)
    {
        /// The other games' targets the look had added that the user never ticked and whose install has gone (a
        /// portable Azahar moved elsewhere): taken out of their list (SCAN-B2).
        public List<ModesConfig.SavedTarget> Pruned { get; init; } = [];

        public bool Any => Switch.Count + Modes.Count + Moved.Count + Pruned.Count > 0;
    }

    // ------------------------------------------------------------------ test hooks

    /// Tests point the look at fake folders. Under tests the look scans and adds nothing unless all four are set.
    /// <see cref="StoreForTests"/>: the cache (installs-found.json); the caches it took over are read beside it
    /// (targets-scan.json, recomps.json). <see cref="RecompTargets.RunningForTests"/> says which recomps run.
    internal static string? AppDataForTests, LocalAppDataForTests, StoreForTests;
    internal static IEnumerable<string>? RootsForTests;
    /// Tests set the clock (null: the real time).
    internal static Func<DateTime>? NowForTests;
    /// Called on the look's own thread as it starts (tests check where and at which priority it runs, or throw).
    internal static Action? OnScanForTests;

    static bool Isolated => AppDataForTests != null && LocalAppDataForTests != null && StoreForTests != null && RootsForTests != null;
    /// Nothing real is scanned inside a test run.
    public static bool Allowed => !StudioConfig.RunningUnderTests || Isolated;

    static string AppData => AppDataForTests ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    static string LocalAppData => LocalAppDataForTests ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    /// The cache: %LOCALAPPDATA%\OotModStudio\installs-found.json.
    internal static string Store => StoreForTests ?? Path.Combine(AppPaths.Local, StoreName);
    internal const string StoreName = "installs-found.json";
    /// The two caches it took over (1.5.2 and the first 1.5.3 builds), read once when the cache isn't there yet, left as they are.
    static string OldTargetsStore => Path.Combine(Path.GetDirectoryName(Store)!, "targets-scan.json");
    static string OldRecompsStore => Path.Combine(Path.GetDirectoryName(Store)!, "recomps.json");
    static DateTime Now => NowForTests?.Invoke() ?? DateTime.UtcNow;

    /// How often the drives are walked at most when nothing the last walk found has gone.
    public static readonly TimeSpan WalkEvery = TimeSpan.FromDays(1);
    /// The walk's time budget (it keeps what it found by then).
    internal static TimeSpan WalkBudget = TimeSpan.FromSeconds(8);

    // ------------------------------------------------------------------ the window's one look per session

    static Task<Result>? _session;
    static readonly object SessionLock = new();

    /// The window's look, on a pool thread below the window's priority (the window never waits for it). The first
    /// call starts it and later calls share it, whoever asks (the startup look, Settings, the checklist, the other
    /// games' panel through <see cref="RecompTargets.ScanAsync"/>). <paramref name="force"/>: walk the drives now
    /// ("Look again"); it starts after a look that is still running, so two walks never run at once.
    public static Task<Result> ScanInBackground(bool force = false)
    {
        lock (SessionLock)
        {
            if (!force && _session is { IsFaulted: false, IsCanceled: false } shared) return shared;
            var before = _session;
            _session = before is { IsCompleted: false } ? After(before, force) : Throttle.Background(() => Scan(force));
            return _session;
        }

        static async Task<Result> After(Task before, bool force)
        {
            try { await before.ConfigureAwait(false); } catch (Exception e) when (e is not OutOfMemoryException) { }
            return await Throttle.Background(() => Scan(force)).ConfigureAwait(false);
        }
    }

    /// The session's last finished look (null while none has finished).
    public static Result? Last => _session is { IsCompletedSuccessfully: true } t ? t.Result : null;

    /// Forgets the look of this session (tests).
    internal static void ResetForTests() { lock (SessionLock) _session = null; }

    // ------------------------------------------------------------------ the look

    /// Looks for every install (see the class). <paramref name="force"/>: walk the drives now ("Look again"). Call it
    /// off the UI thread: the walk takes seconds. The window uses <see cref="ScanInBackground"/>, which shares one look.
    public static Result Scan(bool force = false)
    {
        if (!Allowed) return Result.Nothing;
        OnScanForTests?.Invoke();
        using var low = Throttle.Lowered();
        var clock = Stopwatch.StartNew();

        // quick pass: known places only
        var switchFound = DeployTarget.Detect(AppDataForTests);
        var modes = QuickModes(AppData, LocalAppData);
        List<string> uninstall = Isolated ? [] : UninstallLocations();
        var exeFolders = new List<string>(uninstall);
        var kept = Kept.Load(Store, OldTargetsStore, OldRecompsStore);
        bool gone = kept != null && kept.Places().Any(Gone);
        bool walk = force || kept == null || gone || Now - kept.WalkedUtc >= WalkEvery || kept.WalkedUtc > Now;
        if (!walk) exeFolders.AddRange(kept!.Folders);
        var quick = clock.Elapsed;

        // the drive walk, at most once a day (or when a kept folder has gone, or forced): one walk for every kind.
        // A walk the budget cut goes on from where it stopped (SCAN-N1): the folders it had not looked at are kept,
        // and the next walk that is due, or "Look again", walks those instead of starting at the first drive again.
        TargetWalk.Outcome? walked = null;
        bool resumed = false, whole = false, partial = false;
        if (walk)
        {
            var roots = (RootsForTests ?? TargetWalk.DefaultRoots()).ToList();
            var from = (kept?.Pending ?? []).Select(TargetWalk.Pending.Parse).OfType<TargetWalk.Pending>().ToList();
            resumed = from.Count > 0;
            walked = resumed ? TargetWalk.Resume(from, WalkBudget) : TargetWalk.Run(roots, WalkBudget);
            whole = walked.Complete;   // every drive has been looked at, in this walk or with the ones it went on from
            // "Look again" that finished an earlier walk's rest with time to spare starts over at the first drive, in
            // what is left of the same budget (an install made since, on a drive already walked, is found too)
            if (resumed && whole && force && WalkBudget - walked.Took is var spare && spare > TimeSpan.Zero)
            {
                var again = TargetWalk.Run(roots, spare, done: walked.Done);
                walked = new TargetWalk.Outcome([.. walked.Folders.Union(again.Folders, StringComparer.OrdinalIgnoreCase)], walked.Listings + again.Listings,
                                                walked.Took + again.Took, again.OutOfTime) { Pending = again.Pending, Resumed = true };
            }
            // not one whole walk from the first drive: what its earlier parts (and the last whole walk) found still counts
            partial = resumed || !walked.Complete;
            exeFolders.AddRange(walked.Folders);
            if (partial) exeFolders.AddRange(kept?.Folders ?? []);
        }

        // the recomps: one kind of finding. Their launchers' records and the kept builds with the folders beside them
        // (an update's new version folder, a rebuild into a new folder), and every folder the walk or the cache has.
        var rc = Stopwatch.StartNew();
        var places = new List<string>(RecompTargets.Hints(LocalAppData, registry: false));
        places.AddRange(uninstall);
        foreach (var k in kept?.Recomps ?? [])
        {
            string build = RecompTargets.BuildOf(k.Target);
            places.Add(build);
            if (Path.GetDirectoryName(build) is not { } parent || !Directory.Exists(parent)) continue;
            try { places.AddRange(Directory.EnumerateDirectories(parent)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        places.AddRange(exeFolders);
        var recomps = RecompTargets.Current(RecompTargets.FoundIn(places).Concat(LongshotProfiles.Targets(LocalAppData)));   // Longshot 4: its profiles
        var recompInfo = new RecompTargets.ScanInfo(walk, rc.Elapsed, recomps.Count);

        // kept for the next launches: the walk's folders (and those on a drive not plugged in now), the recomps'
        // builds, and where a cut walk stopped. It counts as walked (WalkedUtc) only when it reached the end: a cut
        // walk keeps the old time, so the next launch walks again, from where this one stopped. A walk that is part
        // of a longer one also keeps the folders found before it that are still there.
        if (walked != null)
        {
            var folders = walked.Folders.Concat((kept?.Folders ?? []).Where(f => Unplugged(f) || (partial && Exists(f)))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Kept.Save(Store, new Kept
            {
                WalkedUtc = whole ? Now : kept?.WalkedUtc ?? default,
                Folders = folders,
                Pending = [.. walked.Pending.Select(p => p.ToString())],
                Recomps = KeptRecomps(recomps, kept),
            });
        }
        else if (kept!.Migrated || !SamePaths(kept.Recomps.Where(k => !Unplugged(RecompTargets.BuildOf(k.Target))).Select(k => k.Path), recomps.Select(r => r.Path)))
            Kept.Save(Store, new Kept { WalkedUtc = kept.WalkedUtc, Folders = kept.Folders, Pending = kept.Pending, Recomps = KeptRecomps(recomps, kept) });   // the walk's time and where it stopped are kept

        foreach (var dir in exeFolders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (DeployTarget.DetectPortable(dir) is { } portable) switchFound.Add(portable);
            modes.AddRange(ModesAt(dir));
        }
        switchFound.AddRange(recomps);

        var sw = switchFound.Where(t => !string.IsNullOrWhiteSpace(t.Path)).DistinctBy(t => PathsEqual.Full(t.Path), PathsEqual.Comparer).ToList();
        var md = modes.DistinctBy(m => m.Mode + "|" + PathsEqual.Full(m.Folder), StringComparer.OrdinalIgnoreCase).ToList();
        return new Result(sw, md, quick, walk, walked?.Took ?? TimeSpan.Zero, recompInfo)
        {
            RecompBuilds = recomps, Listed = walked?.Listings ?? 0, WalkResumed = resumed, NotLookedAt = walked?.Pending.Count ?? 0,
        };
    }

    /// The recomps kept: the builds in use now, and kept ones on a drive that isn't plugged in now.
    static List<Kept.Recomp> KeptRecomps(List<DeployTarget> now, Kept? kept) =>
        [.. now.Select(r => new Kept.Recomp(r.Name, r.Path)),
         .. (kept?.Recomps ?? []).Where(k => Unplugged(RecompTargets.BuildOf(k.Target)) && !now.Any(n => Same(n.Path, k.Path)))];

    static bool SamePaths(IEnumerable<string> a, IEnumerable<string> b) =>
        a.Select(PathsEqual.Full).ToHashSet(PathsEqual.Comparer).SetEquals(b.Select(PathsEqual.Full));

    /// A kept folder has gone: it isn't there, and its drive is (a folder on a drive not plugged in now hasn't gone).
    static bool Gone(string dir) => !Exists(dir) && !Unplugged(dir);

    /// The folder's drive (or share) isn't there now.
    internal static bool Unplugged(string dir)
    {
        try { return Path.GetPathRoot(Path.GetFullPath(dir)) is not { Length: > 0 } root || !Directory.Exists(root); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or IOException) { return false; }
    }

    static bool Exists(string dir)
    {
        try { return Directory.Exists(dir); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { return false; }
    }

    /// The other games' installs in known places: ModLoader64 and Zelda64Recomp's user folders, the 3DS emulators'.
    static List<ModeFound> QuickModes(string appData, string local)
    {
        var res = new List<ModeFound>();
        string ml = Path.Combine(appData, "modloader64-gui");
        if (Directory.Exists(ml))
            foreach (var m in new[] { GameModes.N64Oot, GameModes.N64Mm })
                res.Add(new(m.Id, "ModLoader64", "ModLoader64 (Z64Online)", TargetKind.ModLoader64, ml));
        string recomp = Path.Combine(local, "Zelda64Recompiled");
        if (Directory.Exists(recomp))
            res.Add(new(GameModes.N64Mm.Id, "Zelda64Recomp", "Zelda64Recomp (PlayerModelManager)", TargetKind.RecompPlayerModels,
                        Path.Combine(recomp, "mod_data", "yazmt_z64_playermodelmanager", "models")));
        foreach (var n in new[] { "Citra", "Azahar", "Lime3DS", "Lime3DS-Mainline" })
        {
            string root = Path.Combine(appData, n);
            if (Directory.Exists(root)) res.AddRange(CtrTargets(n, root));
        }
        return res;
    }

    /// The 3DS targets of an emulator whose user folder is <paramref name="root"/>: one per game and region.
    static IEnumerable<ModeFound> CtrTargets(string program, string root)
    {
        foreach (var m in new[] { GameModes.Oot3d, GameModes.Mm3d }.OfType<CtrMode>())
            foreach (var (region, tid) in m.TitleIds)
                yield return new(m.Id, program, $"{program} {region}", TargetKind.CtrEmulator, Path.Combine(root, "load", "mods", tid));
    }

    static bool Has(string dir, string[] exes) => exes.Any(x => File.Exists(Path.Combine(dir, x)));

    /// The other games' targets of the install in <paramref name="dir"/> (the folder holding its exe).
    internal static IEnumerable<ModeFound> ModesAt(string dir)
    {
        if (!Directory.Exists(dir)) yield break;
        if (Has(dir, TargetWalk.ShipExes)) yield return new(GameModes.N64Oot.Id, "Ship of Harkinian", "Ship of Harkinian", TargetKind.ShipMods, Path.Combine(dir, "mods"));
        if (Has(dir, TargetWalk.TwoShipExes)) yield return new(GameModes.N64Mm.Id, "2 Ship 2 Harkinian", "2 Ship 2 Harkinian", TargetKind.ShipMods, Path.Combine(dir, "mods"));
        // an installed Zelda64Recomp keeps its mods in %LOCALAPPDATA% (the quick pass); a portable one beside its exe
        if (Has(dir, TargetWalk.RecompExes) && File.Exists(Path.Combine(dir, "portable.txt")))
            yield return new(GameModes.N64Mm.Id, "Zelda64Recomp", "Zelda64Recomp portable (PlayerModelManager)", TargetKind.RecompPlayerModels,
                             Path.Combine(dir, "mod_data", "yazmt_z64_playermodelmanager", "models"));
        // a 3DS emulator: only a portable copy (user\ beside it, or load\ there); an installed one keeps its data in %APPDATA%
        if (Has(dir, TargetWalk.CtrExes))
        {
            string user = Path.Combine(dir, "user");
            string? root = Directory.Exists(user) ? user : Directory.Exists(Path.Combine(dir, "load")) ? dir : null;
            string program = TargetWalk.CtrExes.Where(x => File.Exists(Path.Combine(dir, x))).Select(x => x.StartsWith("azahar", StringComparison.OrdinalIgnoreCase) ? "Azahar"
                                 : x.StartsWith("lime", StringComparison.OrdinalIgnoreCase) ? "Lime3DS" : "Citra").First();
            if (root != null) foreach (var t in CtrTargets(program + " (portable)", root)) yield return t;
        }
    }

    /// Where the installers say the emulators, ports and recomps are (their uninstall entries' InstallLocation): one
    /// pass over the registry for every kind.
    static List<string> UninstallLocations() => OperatingSystem.IsWindows() ? UninstallLocationsWindows() : [];

    [SupportedOSPlatform("windows")]
    static List<string> UninstallLocationsWindows()
    {
        var res = new List<string>();
        string[] names = ["Ship of Harkinian", "2 Ship", "Zelda64Recomp", "Zelda 64: Recompiled", "Azahar", "Citra", "Lime3DS",
                          .. DeployTarget.KnownEmulators.Select(e => e.Name), .. RecompTargets.Known.Select(r => r.Name)];
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var un = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                if (un == null) continue;
                foreach (var name in un.GetSubKeyNames())
                {
                    using var k = un.OpenSubKey(name);
                    if (k?.GetValue("DisplayName") is string dn && names.Any(n => dn.Contains(n, StringComparison.OrdinalIgnoreCase)) &&
                        k.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc)) res.Add(loc.Trim().Trim('"'));
                }
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return res;
    }

    // ------------------------------------------------------------------ the cache (kept between launches)

    /// installs-found.json: when the drives were last walked to the end, the folders the walk found (each holds an
    /// exe looked for), where a cut walk stopped, and the recomps' builds in use. Folders and builds on a drive not
    /// plugged in now are kept.
    internal sealed class Kept
    {
        public int Version { get; set; } = 1;
        public DateTime WalkedUtc { get; set; }
        public List<string> Folders { get; set; } = [];
        /// Where a walk cut by its budget stopped (SCAN-N1): the folders it had not looked at, each as
        /// "&lt;levels left&gt;|&lt;folder&gt;" (<see cref="TargetWalk.Pending"/>), in the order the walk goes on. Empty
        /// when the last walk reached the end.
        public List<string> Pending { get; set; } = [];
        public List<Recomp> Recomps { get; set; } = [];

        public sealed record Recomp(string Name, string Path)
        {
            internal DeployTarget Target => new() { Name = Name, Layout = TargetLayout.Custom, Path = Path };
        }

        /// Read from the old caches (not saved yet in the new one).
        [System.Text.Json.Serialization.JsonIgnore] public bool Migrated { get; set; }

        /// The places whose going makes the look walk again: the walk's folders and the recomps' build folders.
        public IEnumerable<string> Places() => Folders.Concat(Recomps.Select(r => RecompTargets.BuildOf(r.Target)));

        sealed record OldTargets(List<string>? Folders, DateTime Utc);
        sealed record OldRecomps(List<Recomp>? Found, DateTime Utc);

        /// The cache; when it isn't there yet, the two it took over (targets-scan.json: the autoscan's walk;
        /// recomps.json: the recomps' walk) merged into one, judged by the older walk (one of them missing: due now,
        /// as that look would have walked). Null when there is none. The old files are only read.
        public static Kept? Load(string store, string oldTargets, string oldRecomps)
        {
            if (Read<Kept>(store) is { } k) { k.Folders ??= []; k.Recomps ??= []; k.Pending ??= []; return k; }
            var t = Read<OldTargets>(oldTargets);
            var r = Read<OldRecomps>(oldRecomps);
            if (t == null && r == null) return null;
            return new Kept
            {
                WalkedUtc = t != null && r != null ? (t.Utc < r.Utc ? t.Utc : r.Utc) : DateTime.MinValue,
                Folders = t?.Folders ?? [],
                Recomps = [.. (r?.Found ?? []).Where(f => !string.IsNullOrWhiteSpace(f.Path))],
                Migrated = true,
            };
        }

        static T? Read<T>(string file) where T : class
        {
            try { return File.Exists(file) ? JsonSerializer.Deserialize<T>(File.ReadAllText(file)) : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return null; }
        }

        public static void Save(string store, Kept k)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(store)!);
                string tmp = store + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(k, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, store, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // ------------------------------------------------------------------ adding what was found to the settings

    /// The dismissed-list entry that keeps every build of a recomp from being added again (a removed Longshot stays
    /// removed when an update makes a new build folder).
    static string RecompKey(RecompTargets.Recomp r) => "recomp:" + r.Name;

    static bool Same(string a, string b) => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && PathsEqual.Same(a, b);

    /// Settings › Mods › Remove: the look doesn't add this target again (until "Look again").
    public static void Dismiss(StudioConfig cfg, DeployTarget removed)
    {
        if (!string.IsNullOrWhiteSpace(removed.Path) && !cfg.DismissedTargets.Any(d => Same(d, removed.Path))) cfg.DismissedTargets.Add(removed.Path);
        if (RecompTargets.RecompOf(removed) is { } r && !cfg.DismissedTargets.Contains(RecompKey(r), StringComparer.OrdinalIgnoreCase)) cfg.DismissedTargets.Add(RecompKey(r));
    }

    /// A target added by hand is no longer dismissed.
    public static void Undismiss(StudioConfig cfg, DeployTarget added)
    {
        cfg.DismissedTargets.RemoveAll(d => Same(d, added.Path));
        // a recomp: every build of it that was removed (those whose folder is still there to tell)
        if (RecompTargets.RecompOf(added) is { } r)
            cfg.DismissedTargets.RemoveAll(d => d.Equals(RecompKey(r), StringComparison.OrdinalIgnoreCase) ||
                                                (!d.StartsWith("recomp:", StringComparison.OrdinalIgnoreCase) && RecompTargets.RecompOf(new DeployTarget { Path = d }) == r));
    }

    /// Whether the user removed this target (or, for a recomp, any build of it).
    public static bool IsDismissed(StudioConfig cfg, DeployTarget t) =>
        cfg.DismissedTargets.Any(d => Same(d, t.Path)) ||
        (RecompTargets.RecompOf(t) is { } r && cfg.DismissedTargets.Contains(RecompKey(r), StringComparer.OrdinalIgnoreCase));

    /// The found installs the settings don't have yet: not the folder of a target, and (a recomp) not a recomp that
    /// has a target already, whichever build it is (its newer builds are followed by the install check, or offered
    /// as "Move to the newer build" in Settings: <see cref="NewerBuildOffer"/>). The one rule the look, Settings and
    /// the checklist's "Use X" go by (SCAN-C2).
    public static List<DeployTarget> NotCovered(IEnumerable<DeployTarget> targets, IEnumerable<DeployTarget> found)
    {
        var have = targets.Where(t => !string.IsNullOrWhiteSpace(t.Path)).ToList();
        var paths = have.Select(t => PathsEqual.Full(t.Path)).ToHashSet(PathsEqual.Comparer);
        var recomps = have.Select(RecompTargets.RecompOf).OfType<RecompTargets.Recomp>().Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return found.Where(d => !string.IsNullOrWhiteSpace(d.Path) && !paths.Contains(PathsEqual.Full(d.Path)) &&
                                !(recomps.Count > 0 && RecompTargets.RecompOf(d) is { } r && recomps.Contains(r.Name))).ToList();
    }

    /// The one way a Switch install target gets into the settings, and the one rule for whether it starts switched
    /// on (SCAN-UI3: the look added an emulator switched off while the checklist's and Settings' adds, in code of
    /// their own, added the same emulator switched on):
    ///   - a folder the studio found (<paramref name="pickedByUser"/> false: the startup look, "Look again", the
    ///     first run) is added switched OFF and marked found (<see cref="DeployTarget.AutoAdded"/>): its row says
    ///     "found on this PC", and nothing is installed there until the user switches it on;
    ///   - a folder the user picked themselves (true: "Other folder…" on the checklist, Settings › Mods' "Add …"
    ///     buttons, where they choose the folder in a folder window) is added switched ON: picking it is the user
    ///     saying "install here". A folder that is a target already is switched on and is the user's from then on
    ///     (<see cref="DeployTarget.SwitchByUser"/>), and it is no longer on the removed list.
    /// Returns the target in the settings, and whether anything changed.
    public static (DeployTarget Target, bool Changed) AddTarget(StudioConfig cfg, DeployTarget target, bool pickedByUser)
    {
        if (pickedByUser) Undismiss(cfg, target);
        if (cfg.Targets.FirstOrDefault(t => Same(t.Path, target.Path)) is { } have)
        {
            // found again: the user's target is never switched by the studio
            if (!pickedByUser || (have.Enabled && !have.AutoAdded)) return (have, false);
            have.SwitchByUser(true);
            return (have, true);
        }
        var add = pickedByUser ? target : new DeployTarget { Name = UniqueName(cfg, target.Name), Path = target.Path, Layout = target.Layout };
        add.Enabled = pickedByUser;
        add.AutoAdded = !pickedByUser;
        cfg.Targets.Add(add);
        return (add, true);
    }

    /// Adds the Switch targets found to <paramref name="cfg"/>, switched off (<see cref="AddTarget"/>'s rule).
    /// Skipped: one the settings have (<see cref="NotCovered"/>) and one the user removed (unless
    /// <paramref name="lookAgain"/>: "Look again" brings it back and forgets the removal). Targets the user has are
    /// never switched on, removed or moved here.
    public static List<DeployTarget> AddSwitch(StudioConfig cfg, IEnumerable<DeployTarget> found, bool lookAgain = false)
    {
        var added = new List<DeployTarget>();
        foreach (var d in found)
        {
            if (NotCovered(cfg.Targets, [d]).Count == 0) continue;
            if (IsDismissed(cfg, d))
            {
                if (!lookAgain) continue;
                Undismiss(cfg, d);
            }
            var (t, changed) = AddTarget(cfg, d, pickedByUser: false);
            if (changed) added.Add(t);
        }
        return added;
    }

    static string UniqueName(StudioConfig cfg, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) name = "Found folder";
        if (!cfg.Targets.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return name;
        for (int i = 2; ; i++)
            if (!cfg.Targets.Any(t => t.Name.Equals($"{name} ({i})", StringComparison.OrdinalIgnoreCase))) return $"{name} ({i})";
    }

    /// Adds what a look found to the settings, switched off (<see cref="AddSwitch"/>; the other games' targets to
    /// <paramref name="modes"/>, which has its own list per game). An auto-added recomp target the user has never
    /// switched (it is still the look's: <see cref="DeployTarget.AutoAdded"/>) follows its recomp's build in use; one
    /// the user switched on is moved by the install check instead, and one they switched off again stays where it is
    /// (Settings offers the move). The other games' auto-added targets whose install has gone, and which the user
    /// never ticked, are taken out. Saves nothing: the caller saves through the normal paths.
    public static Added Apply(Result r, StudioConfig cfg, ModesConfig? modes, bool lookAgain = false)
    {
        var moved = new List<DeployTarget>();
        foreach (var t in cfg.Targets.Where(t => t.AutoAdded && !t.Enabled).ToList())
            if (RecompTargets.NewerBuildFor(t, r.RecompBuilds) is { } now && !cfg.Targets.Any(o => Same(o.Path, now.Path)))
            {
                t.Path = now.Path;
                moved.Add(t);
            }
        var sw = AddSwitch(cfg, r.Switch, lookAgain);
        var pruned = modes != null ? PruneModes(modes, r.Modes) : [];
        var md = modes != null ? AddModes(modes, r.Modes, cfg, lookAgain) : [];
        return new Added(sw, md, moved) { Pruned = pruned };
    }

    /// Settings › Mods: the newer build a recomp target could move to, for one the user switched off themselves (the
    /// look moves only its own untouched ones, and the install check the ones that are on). Null when there is none,
    /// or that build is a target already.
    public static DeployTarget? NewerBuildOffer(StudioConfig cfg, DeployTarget t, IEnumerable<DeployTarget>? recomps)
    {
        if (t.Enabled || t.AutoAdded || recomps == null) return null;
        if (RecompTargets.NewerBuildFor(t, recomps) is not { } now || cfg.Targets.Any(o => Same(o.Path, now.Path))) return null;
        return now;
    }

    /// The other games' targets found, added to <paramref name="modes"/> (modes.json) unticked.
    static List<ModeFound> AddModes(ModesConfig modes, IEnumerable<ModeFound> found, StudioConfig cfg, bool lookAgain)
    {
        var added = new List<ModeFound>();
        foreach (var f in found)
        {
            if (GameModes.Get(f.Mode) is not { } mode || mode == GameModes.SwitchOot) continue;
            if (modes.Targets.Any(t => t.Mode.Equals(f.Mode, StringComparison.OrdinalIgnoreCase) && Same(t.Folder, f.Folder))) continue;
            if (modes.RuntimeTargets(mode).Any(t => Same(t.Folder, f.Folder))) continue;
            if (cfg.DismissedTargets.Any(d => Same(d, f.Folder)))
            {
                if (!lookAgain) continue;
                cfg.DismissedTargets.RemoveAll(d => Same(d, f.Folder));
            }
            // the game's list had nothing ticked by the user yet, so it ticked its runtime's targets by itself: those
            // the user set up (its Settings' folder, added by hand) stay ticked; the ones found now are not
            if (!modes.EnabledTargets.ContainsKey(mode.Id))
            {
                var runtime = modes.RuntimeOf(mode);
                modes.EnabledTargets[mode.Id] = modes.RuntimeTargets(mode).Concat(modes.TargetsFor(mode))
                    .Where(t => runtime.Kinds.Contains(t.Kind) && t.Found).Select(t => t.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            modes.Targets.Add(new ModesConfig.SavedTarget { Mode = mode.Id, Name = f.Name, Kind = f.Kind, Folder = f.Folder, AutoAdded = true });
            added.Add(f);
        }
        return added;
    }

    /// The other games' Settings card › Remove (SCAN-B2: these targets had no Remove; an install the look found
    /// stayed in the game's list for good). Takes a kept target (found by the look, or added by hand) out of its
    /// game's list in <paramref name="modes"/>, unticks its folder when nothing else of that game gives it, and
    /// puts the folder on the removed list in <paramref name="cfg"/>, so the look doesn't add it again ("Look
    /// again" brings it back, as for the Switch targets). Nothing in the folder is touched. False: it wasn't there.
    /// Saves nothing: the caller saves both.
    public static bool RemoveMode(ModesConfig modes, StudioConfig cfg, ModesConfig.SavedTarget target)
    {
        if (!modes.Targets.Remove(target)) return false;
        bool SameGame(string mode) => mode.Equals(target.Mode, StringComparison.OrdinalIgnoreCase);
        bool stillGiven = modes.Targets.Any(t => SameGame(t.Mode) && Same(t.Folder, target.Folder)) ||
                          (GameModes.Get(target.Mode) is { } game && modes.RuntimeTargets(game).Any(t => Same(t.Folder, target.Folder)));
        if (!stillGiven)
            foreach (var (mode, on) in modes.EnabledTargets)
                if (SameGame(mode)) on.RemoveAll(f => Same(f, target.Folder));
        if (!string.IsNullOrWhiteSpace(target.Folder) && !cfg.DismissedTargets.Any(d => Same(d, target.Folder))) cfg.DismissedTargets.Add(target.Folder);
        return true;
    }

    /// The look's own other-game targets (auto-added, never ticked) whose install is gone (its folder, on a drive that
    /// is there), and which this look didn't find again: taken out of <paramref name="modes"/>.
    static List<ModesConfig.SavedTarget> PruneModes(ModesConfig modes, IEnumerable<ModeFound> found)
    {
        var foundNow = found.ToList();
        bool Ticked(ModesConfig.SavedTarget t) => modes.EnabledTargets.GetValueOrDefault(t.Mode)?.Any(f => Same(f, t.Folder)) == true;
        var pruned = modes.Targets.Where(t => t.AutoAdded && !Ticked(t) && Gone(InstallOf(t.Kind, t.Folder)) &&
                                              !foundNow.Any(f => f.Mode.Equals(t.Mode, StringComparison.OrdinalIgnoreCase) && Same(f.Folder, t.Folder))).ToList();
        foreach (var t in pruned) modes.Targets.Remove(t);
        return pruned;
    }

    /// The install folder a target folder belongs to: the port's exe folder (&lt;it&gt;\mods), Zelda64Recomp's folder
    /// (&lt;it&gt;\mod_data\yazmt_z64_playermodelmanager\models), the 3DS emulator's user folder (&lt;it&gt;\load\mods\&lt;title id&gt;).
    internal static string InstallOf(TargetKind kind, string folder)
    {
        static string Up(string p, int n)
        {
            for (int i = 0; i < n; i++) p = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(p)) ?? p;
            return p;
        }
        return kind switch
        {
            TargetKind.ShipMods => Up(folder, 1),
            TargetKind.RecompPlayerModels or TargetKind.CtrEmulator => Up(folder, 3),
            _ => folder,
        };
    }

    /// The target the install pill suggests switching on when none is: one whose game folder is there (it has been
    /// used), Lichii first, then the other emulators in <see cref="DeployTarget.KnownEmulators"/>' order, then the rest.
    public static DeployTarget? SuggestedOff(StudioConfig cfg)
    {
        if (cfg.Targets.Any(t => t.Enabled)) return null;
        int Rank(DeployTarget t)
        {
            int i = Array.FindIndex(DeployTarget.KnownEmulators, e => t.Name.Contains(e.Name, StringComparison.OrdinalIgnoreCase));
            return i < 0 ? DeployTarget.KnownEmulators.Length : i;
        }
        bool Used(DeployTarget t) { try { return Directory.Exists(t.Path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; } }
        return cfg.Targets.Where(t => !string.IsNullOrWhiteSpace(t.Path)).OrderBy(t => Used(t) ? 0 : 1).ThenBy(Rank).FirstOrDefault();
    }
}
